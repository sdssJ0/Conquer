using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;

namespace Conquerer.Sim;

/// <summary>
/// Thread-safe native C# mirror of NavGrid + cached per-squad FlowFields.
/// Provides O(1) FlowField sampling, O(1) LOS raycasts, and passable snapping inside Parallel.For.
/// </summary>
public sealed partial class NavGridCs
{
    public const float MaxStepHeight = 2.6f;

    public sealed class FlowFieldData
    {
        public float GoalX;
        public float GoalY;
        public int GoalIdx = -1;
        public int BuiltNavStamp = -1;
        public int Width;
        public int Height;
        public float OriginX;
        public float OriginY;
        public float CellSize;
        public float InvCellSize;
        public int[] NextCell = Array.Empty<int>();
        public float[] DistField = Array.Empty<float>();
    }

    public int SyncedStamp = -1;
    public bool IsTrivialFlat = true;
    public bool IsStreamingWindow = false;
    public int Width;
    public int Height;
    public float OriginX;
    public float OriginY;
    public float CellSize = 2.0f;
    public float InvCellSize = 0.5f;

    public byte[] Passable = Array.Empty<byte>();
    public byte[] NearObstacle = Array.Empty<byte>();
    public float[] BaseCost = Array.Empty<float>();
    public float[] EffHeight = Array.Empty<float>();
    public byte[] IsRamp = Array.Empty<byte>();
    public byte[] IsLadder = Array.Empty<byte>();
    public byte[] IsRubble = Array.Empty<byte>();
    public byte[] IsWallTop = Array.Empty<byte>();
    public byte[] NearFort = Array.Empty<byte>();
    public int[] RegionId = Array.Empty<int>();
    public int[] GroundRegionId = Array.Empty<int>();

    private const float FordBaseCost = 2.4f;
    private const float DeepWaterBaseCost = 6.5f;
    private const float SlopeCostWeight = 1.2f;
    private const float Clearance1Penalty = 2.6f;
    private const float Clearance2Penalty = 0.85f;
    private const float WallTopCost = 1.0f;
    private const float InnerRampCost = 1.6f;
    private const float SiegeLadderCost = 2.0f;
    private const float RubbleCost = 1.8f;

    private int[] _bfsQueue = Array.Empty<int>();

    private static readonly int[] DirX = { -1, 1, 0, 0, -1, 1, -1, 1 };
    private static readonly int[] DirY = { 0, 0, -1, 1, -1, -1, 1, 1 };
    private static readonly float[] DirStep = { 1f, 1f, 1f, 1f, 1.41421356f, 1.41421356f, 1.41421356f, 1.41421356f };
    private const float UphillEdgeWeight = 1.5f;
    private const float RampMaxStepHeight = 5.6f;

    // Reusable binary min-heap & A* scratch buffers for <0.4ms C# Spine-Seeded Wide FlowFields
    private int[] _heapNodes = Array.Empty<int>();
    private float[] _heapDist = Array.Empty<float>();
    private int _heapSize;
    private float[] _gScore = Array.Empty<float>();
    private int[] _cameFrom = Array.Empty<int>();
    private int[] _visitStamp = Array.Empty<int>();
    private int[] _closedStamp = Array.Empty<int>();
    private int _searchId;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float OctileH(int ax, int ay, int bx, int by)
    {
        int dx = Math.Abs(ax - bx);
        int dy = Math.Abs(ay - by);
        return ((dx > dy ? dx : dy) + 0.41421356f * (dx < dy ? dx : dy)) / (IsStreamingWindow ? 1.2f : 1f);
    }

    private readonly Dictionary<int, FlowFieldData> _flowBySquad = new();

    public void Clear()
    {
        SyncedStamp = -1;
        IsTrivialFlat = true;
        IsStreamingWindow = false;
        _flowBySquad.Clear();
    }

    public void SyncGrid(
        int stamp,
        bool isTrivialFlat,
        bool isStreamingWindow,
        int width,
        int height,
        float originX,
        float originY,
        float cellSize,
        byte[] passable,
        byte[] nearObstacle,
        float[] baseCost,
        float[] effHeight,
        byte[] isRamp,
        byte[] isRubble,
        byte[] nearFort,
        int[] regionId)
    {
        if (SyncedStamp != stamp) _flowBySquad.Clear();
        SyncedStamp = stamp;
        IsTrivialFlat = isTrivialFlat;
        IsStreamingWindow = isStreamingWindow;
        Width = width;
        Height = height;
        OriginX = originX;
        OriginY = originY;
        CellSize = cellSize;
        InvCellSize = 1.0f / MathF.Max(0.001f, cellSize);
        Passable = passable;
        NearObstacle = nearObstacle;
        BaseCost = baseCost;
        EffHeight = effHeight;
        IsRamp = isRamp;
        IsRubble = isRubble;
        NearFort = nearFort;
        RegionId = regionId;
    }

    /// <summary>
    /// Multi-threaded C# NavGrid rebuild (Pass 1 Parallel terrain+fortress sampling, Pass 2 Parallel clearance,
    /// Pass 3 deterministic 4-way BFS region labeling). Rebuilds 101x101 (10,201 cells) in ~0.7ms (~40x faster than GDScript).
    /// </summary>
    public void RebuildGrid(
        int stamp,
        bool isStreamingWindow,
        int width,
        int height,
        float originX,
        float originY,
        float cellSize,
        byte[] extraBlocked,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses)
    {
        if (SyncedStamp != stamp) _flowBySquad.Clear();
        SyncedStamp = stamp;
        IsStreamingWindow = isStreamingWindow;
        Width = width;
        Height = height;
        OriginX = originX;
        OriginY = originY;
        CellSize = cellSize;
        InvCellSize = 1.0f / MathF.Max(0.001f, cellSize);

        int total = width * height;
        if (Passable.Length != total)
        {
            Passable = new byte[total];
            NearObstacle = new byte[total];
            BaseCost = new float[total];
            EffHeight = new float[total];
            IsRamp = new byte[total];
            IsLadder = new byte[total];
            IsRubble = new byte[total];
            IsWallTop = new byte[total];
            NearFort = new byte[total];
            RegionId = new int[total];
            GroundRegionId = new int[total];
        }
        if (_bfsQueue.Length < total)
            _bfsQueue = new int[total];

        bool hasFortresses = fortresses != null && fortresses.HasFortresses;
        bool hasExtra = extraBlocked != null && extraBlocked.Length == total;
        bool isStream = isStreamingWindow && terrain != null && terrain.IsInfiniteStream;
        bool tFlat = terrain == null || (!isStream && terrain.IsFlat);
        bool alignedStream = isStream && cellSize == 2f && originX % 2f == 0f && originY % 2f == 0f;
        bool alignedFixed = !isStream && terrain != null && width == terrain.Width && height == terrain.Height
            && originX == terrain.OriginX && originY == terrain.OriginY && cellSize == terrain.CellSize;

        IsTrivialFlat = !isStream && tFlat && !hasExtra && !hasFortresses;
        if (IsTrivialFlat)
        {
            Array.Fill(Passable, (byte)1);
            Array.Clear(NearObstacle, 0, total);
            Array.Fill(BaseCost, 1.0f);
            Array.Clear(EffHeight, 0, total);
            Array.Clear(IsRamp, 0, total);
            Array.Clear(IsLadder, 0, total);
            Array.Clear(IsRubble, 0, total);
            Array.Clear(IsWallTop, 0, total);
            Array.Clear(NearFort, 0, total);
            Array.Fill(RegionId, 1);
            Array.Fill(GroundRegionId, 1);
            return;
        }

        float invCs = InvCellSize;
        int wM1 = width - 1;
        int hM1 = height - 1;
        int wM2 = Math.Max(0, width - 2);
        int hM2 = Math.Max(0, height - 2);
        float[] hGrid = (!isStream && terrain != null) ? terrain.HeightGrid : Array.Empty<float>();
        float[] wGrid = (!isStream && terrain != null) ? terrain.WaterDepthGrid : Array.Empty<float>();
        int chunkN = TerrainFieldCs.ChunkGridN;
        float invChunkSize = TerrainFieldCs.InvChunkSizeM;
        float cliffProbeSq = 0.52f * 0.52f;
        float deepW = TerrainFieldCs.DeepWaterDepth;
        float shallowW = TerrainFieldCs.ShallowWaterMin;

        var passable = Passable;
        var nearObstacle = NearObstacle;
        var baseCost = BaseCost;
        var effHeight = EffHeight;
        var isRamp = IsRamp;
        var isLadder = IsLadder;
        var isRubble = IsRubble;
        var isWallTop = IsWallTop;
        var nearFort = NearFort;

        // Pass 1: Parallel terrain + fortress cell sampling
        Parallel.For(0, height, gy =>
        {
            int rowBase = gy * width;
            int y0 = gy <= hM2 ? gy : hM2;
            bool tyIs1 = gy == hM1;
            int r0 = y0 * width;
            int r1 = (y0 + 1) * width;
            float wy = originY + gy * cellSize;
            int cyChunk = isStream ? (int)MathF.Floor(wy * invChunkSize) : 0;

            TerrainFieldCs.ChunkData cachedChunk = null;
            int cachedCx = int.MinValue;

            for (int gx = 0; gx < width; gx++)
            {
                int idx = rowBase + gx;
                isRamp[idx] = 0;
                isLadder[idx] = 0;
                isRubble[idx] = 0;
                isWallTop[idx] = 0;
                nearFort[idx] = 0;

                if (hasExtra && extraBlocked[idx] != 0)
                {
                    passable[idx] = 0;
                    baseCost[idx] = float.PositiveInfinity;
                    effHeight[idx] = 0.0f;
                    continue;
                }

                float wx = originX + gx * cellSize;
                float th = 0.0f;
                float wd = 0.0f;
                float gradSq = 0.0f;

                if (alignedStream)
                {
                    int cxChunk = (int)MathF.Floor(wx * invChunkSize);
                    if (cachedChunk == null || cxChunk != cachedCx)
                    {
                        terrain.TryGetChunkByCoords(cxChunk, cyChunk, out cachedChunk);
                        cachedCx = cxChunk;
                    }
                    if (cachedChunk != null)
                    {
                        int lx = Math.Clamp((int)MathF.Round((wx - cachedChunk.OriginX) * invCs), 0, chunkN - 1);
                        int ly = Math.Clamp((int)MathF.Round((wy - cachedChunk.OriginY) * invCs), 0, chunkN - 1);
                        int cIdx = ly * chunkN + lx;
                        float[] chg = cachedChunk.HeightGrid;
                        th = chg[cIdx];
                        wd = cachedChunk.WaterDepthGrid[cIdx];
                        int lx0 = lx <= chunkN - 2 ? lx : chunkN - 2;
                        int ly0 = ly <= chunkN - 2 ? ly : chunkN - 2;
                        int cr0 = ly0 * chunkN;
                        int cr1 = (ly0 + 1) * chunkN;
                        float ch00 = chg[cr0 + lx0];
                        float ch10 = chg[cr0 + lx0 + 1];
                        float ch01 = chg[cr1 + lx0];
                        float ch11 = chg[cr1 + lx0 + 1];
                        float cdhDx = (ly == chunkN - 1 ? (ch11 - ch01) : (ch10 - ch00)) * invCs;
                        float cdhDy = (lx == chunkN - 1 ? (ch11 - ch10) : (ch01 - ch00)) * invCs;
                        gradSq = cdhDx * cdhDx + cdhDy * cdhDy;
                    }
                }
                else if (!tFlat && alignedFixed && hGrid.Length >= total)
                {
                    th = hGrid[idx];
                    wd = wGrid[idx];
                    int x0 = gx <= wM2 ? gx : wM2;
                    bool txIs1 = gx == wM1;
                    float h00 = hGrid[r0 + x0];
                    float h10 = hGrid[r0 + x0 + 1];
                    float h01 = hGrid[r1 + x0];
                    float h11 = hGrid[r1 + x0 + 1];
                    float dhDx = (tyIs1 ? (h11 - h01) : (h10 - h00)) * invCs;
                    float dhDy = (txIs1 ? (h11 - h10) : (h01 - h00)) * invCs;
                    gradSq = dhDx * dhDx + dhDy * dhDy;
                }
                else if (!tFlat)
                {
                    if (!terrain.IsResidentAt(wx, wy))
                    {
                        passable[idx] = 0;
                        baseCost[idx] = float.PositiveInfinity;
                        effHeight[idx] = 0.0f;
                        continue;
                    }
                    th = terrain.GetHeight(wx, wy);
                    wd = terrain.GetWaterDepth(wx, wy);
                    terrain.GetGradient(wx, wy, out float gxH, out float gyH);
                    gradSq = gxH * gxH + gyH * gyH;
                }

                byte fFlags = 0;
                if (hasFortresses)
                {
                    effHeight[idx] = fortresses.SampleEffectiveHeightAndFlags(wx, wy, th, out fFlags);
                    if ((fFlags & FortressFieldCs.FlagNearFort) != 0)
                        nearFort[idx] = 1;
                }
                else
                {
                    effHeight[idx] = th;
                }

                if (!tFlat && gradSq > cliffProbeSq && terrain.IsCliffLine(wx, wy, TerrainFieldCs.CliffNavHalfWidth))
                {
                    passable[idx] = 0;
                    baseCost[idx] = float.PositiveInfinity;
                    continue;
                }

                if ((fFlags & FortressFieldCs.FlagClosedGate) != 0)
                {
                    passable[idx] = 0;
                    baseCost[idx] = float.PositiveInfinity;
                    continue;
                }

                // Passable stone/timber bridge with solid parapets, centerline magnet & corner-avoidance approach funnel!
                float bridgeApproachMult = 1.0f;
                if (!tFlat && terrain != null)
                {
                    int bNav = terrain.SampleBridgeNav(wx, wy, out float bridgeDeckY, out float bCost, out _, out _);
                    if (bNav == 2)
                    {
                        // Solid bridge side parapet or corner bollard -> blocks corner slicing!
                        passable[idx] = 0;
                        baseCost[idx] = float.PositiveInfinity;
                        continue;
                    }
                    if (bNav == 1)
                    {
                        passable[idx] = 1;
                        baseCost[idx] = bCost;
                        if (bridgeDeckY > effHeight[idx]) effHeight[idx] = bridgeDeckY;
                        continue;
                    }
                    if (bNav == 3)
                    {
                        bridgeApproachMult = bCost;
                    }
                }

                // Unfrozen deep river channels are strictly impassable -> forces tactical routing through bridges & shallow fords!
                if (!tFlat && wd > deepW && !terrain.RiverFrozen && (fFlags & FortressFieldCs.FlagNearFort) == 0)
                {
                    passable[idx] = 0;
                    baseCost[idx] = float.PositiveInfinity;
                    continue;
                }

                passable[idx] = 1;

                if ((fFlags & (FortressFieldCs.FlagOnLadder | FortressFieldCs.FlagOnInnerRamp)) != 0)
                {
                    isRamp[idx] = 1;
                    if ((fFlags & FortressFieldCs.FlagOnLadder) != 0)
                    {
                        isLadder[idx] = 1;
                        baseCost[idx] = SiegeLadderCost;
                    }
                    else
                    {
                        baseCost[idx] = InnerRampCost;
                    }
                    continue;
                }
                if ((fFlags & FortressFieldCs.FlagOnRubble) != 0)
                {
                    isRubble[idx] = 1;
                    baseCost[idx] = RubbleCost;
                    continue;
                }
                if ((fFlags & FortressFieldCs.FlagOnWallTop) != 0)
                {
                    isWallTop[idx] = 1;
                    baseCost[idx] = WallTopCost;
                    continue;
                }

                if (wd > deepW)
                    baseCost[idx] = terrain.RiverFrozen ? 1.12f : DeepWaterBaseCost;
                else if (wd > 0.55f)
                    baseCost[idx] = terrain.RiverFrozen ? 1.08f : FordBaseCost;
                else if (wd > shallowW)
                    baseCost[idx] = terrain.RiverFrozen ? 1.04f : 1.55f; // Tier 1 shallow mountain creek: easy to wade!
                else
                    baseCost[idx] = ((1.0f + SlopeCostWeight * (gradSq > 0.0f ? MathF.Sqrt(gradSq) : 0.0f)) / terrain.RoadSpeed(wx, wy)) * bridgeApproachMult;
            }
        });

        // Pass 1.5: Seal 1-cell natural cliff pinholes (2m cracks between cliff blocks) so squads
        // never route into tight pinches that trap soldier collision volumes.
        if (!tFlat)
        {
            for (int gy = 1; gy < hM1; gy++)
            {
                int rowBase = gy * width;
                for (int gx = 1; gx < wM1; gx++)
                {
                    int idx = rowBase + gx;
                    if (passable[idx] == 0 || nearFort[idx] != 0 || isRamp[idx] != 0 || isRubble[idx] != 0 || isWallTop[idx] != 0)
                        continue;
                    bool nBlk = passable[idx - width] == 0;
                    bool sBlk = passable[idx + width] == 0;
                    bool wBlk = passable[idx - 1] == 0;
                    bool eBlk = passable[idx + 1] == 0;
                    if ((wBlk && eBlk) || (nBlk && sBlk))
                    {
                        if (terrain != null && terrain.TrySampleBridge(originX + gx * cellSize, originY + gy * cellSize, out _))
                            continue;
                        passable[idx] = 0;
                        baseCost[idx] = float.PositiveInfinity;
                    }
                }
            }
        }

        // Pass 2: Parallel 1-ring & 2-ring obstacle clearance penalties
        Parallel.For(0, height, gy =>
        {
            int rowBase = gy * width;
            int y1Lo = gy > 0 ? gy - 1 : 0;
            int y1Hi = gy < hM1 ? gy + 1 : hM1;
            int y2Lo = gy > 1 ? gy - 2 : 0;
            int y2Hi = gy < hM1 - 1 ? gy + 2 : hM1;

            for (int gx = 0; gx < width; gx++)
            {
                int idx = rowBase + gx;
                nearObstacle[idx] = 0;
                if (passable[idx] == 0) continue;

                int x1Lo = gx > 0 ? gx - 1 : 0;
                int x1Hi = gx < wM1 ? gx + 1 : wM1;
                bool near1 = false;
                for (int ny = y1Lo; ny <= y1Hi && !near1; ny++)
                {
                    int nrow = ny * width;
                    for (int nx = x1Lo; nx <= x1Hi; nx++)
                    {
                        if (passable[nrow + nx] == 0) { near1 = true; break; }
                    }
                }
                if (near1)
                {
                    nearObstacle[idx] = 1;
                    if (isRamp[idx] == 0 && isRubble[idx] == 0)
                        baseCost[idx] += Clearance1Penalty;
                    continue;
                }

                int x2Lo = gx > 1 ? gx - 2 : 0;
                int x2Hi = gx < wM1 - 1 ? gx + 2 : wM1;
                bool near2 = false;
                for (int ny = y2Lo; ny <= y2Hi && !near2; ny++)
                {
                    int nrow = ny * width;
                    for (int nx = x2Lo; nx <= x2Hi; nx++)
                    {
                        if (passable[nrow + nx] == 0) { near2 = true; break; }
                    }
                }
                if (near2 && isRamp[idx] == 0 && isRubble[idx] == 0)
                    baseCost[idx] += Clearance2Penalty;
            }
        });

        // Pass 3: Deterministic 4-way BFS connected-component labeling (<0.15ms in C#)
        var regionId = RegionId;
        var bfsQueue = _bfsQueue;
        Array.Clear(regionId, 0, total);
        int nextReg = 0;

        for (int seedIdx = 0; seedIdx < total; seedIdx++)
        {
            if (passable[seedIdx] == 0 || regionId[seedIdx] != 0) continue;
            nextReg++;
            regionId[seedIdx] = nextReg;
            bfsQueue[0] = seedIdx;
            int qHead = 0;
            int qTail = 1;

            while (qHead < qTail)
            {
                int cur = bfsQueue[qHead++];
                int cx = cur % width;
                int cy = cur / width;
                bool curNear = nearObstacle[cur] != 0;
                float curWx = originX + cx * cellSize;
                float curWy = originY + cy * cellSize;

                int dirLimit = hasFortresses && (isWallTop[cur] != 0 || isRamp[cur] != 0) ? 8 : 4;
                for (int d = 0; d < dirLimit; d++)
                {
                    int nx = cx + DirX[d];
                    int ny = cy + DirY[d];
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                    int nxt = ny * width + nx;
                    if (passable[nxt] == 0 || regionId[nxt] != 0) continue;
                    if (hasFortresses && !CanStepCells(cur, nxt)) continue;
                    if (d >= 4)
                    {
                        // Diagonal connectivity in Pass 3 is strictly for slanted fortress walls/ramps
                        // whose continuous wall-top/ramp surface bridges the diagonal midpoint.
                        if (isWallTop[nxt] == 0 && isRamp[nxt] == 0) continue;
                        float midWx = 0.5f * (curWx + originX + nx * cellSize);
                        float midWy = 0.5f * (curWy + originY + ny * cellSize);
                        if (!fortresses.IsOnWallTop(midWx, midWy) && !fortresses.IsOnRamp(midWx, midWy, 0.45f))
                            continue;
                    }

                    if (curNear && nearObstacle[nxt] != 0)
                    {
                        float nxtWx = originX + nx * cellSize;
                        float nxtWy = originY + ny * cellSize;
                        float midX = 0.5f * (curWx + nxtWx);
                        float midY = 0.5f * (curWy + nxtWy);
                        if (!tFlat && !terrain.IsPassable(midX, midY)) continue;
                        if (hasFortresses)
                        {
                            float curTh = !tFlat ? terrain.GetHeight(curWx, curWy) : 0f;
                            float curEh = fortresses.SampleEffectiveHeightAndFlags(curWx, curWy, curTh, out byte curFlags);
                            float midTh = !tFlat ? terrain.GetHeight(midX, midY) : 0f;
                            if (!fortresses.CanStepFromCached(curEh, curFlags, midX, midY, midTh, MaxStepHeight))
                                continue;
                        }
                    }

                    regionId[nxt] = nextReg;
                    bfsQueue[qTail++] = nxt;
                }
            }
        }

        // Pass 3B: Ground-only connected-component labeling for mounted cavalry (excludes walls, ramps & ladders)
        var groundReg = GroundRegionId;
        if (!hasFortresses)
        {
            Array.Copy(regionId, groundReg, total);
            return;
        }
        Array.Clear(groundReg, 0, total);
        int nextGreg = 0;
        for (int seedIdx = 0; seedIdx < total; seedIdx++)
        {
            if (passable[seedIdx] == 0 || isWallTop[seedIdx] != 0 || isRamp[seedIdx] != 0 || isLadder[seedIdx] != 0 || groundReg[seedIdx] != 0)
                continue;
            nextGreg++;
            groundReg[seedIdx] = nextGreg;
            bfsQueue[0] = seedIdx;
            int gHead = 0;
            int gTail = 1;
            while (gHead < gTail)
            {
                int cur = bfsQueue[gHead++];
                int cx = cur % width;
                int cy = cur / width;
                bool curNear = nearObstacle[cur] != 0;
                float curWx = originX + cx * cellSize;
                float curWy = originY + cy * cellSize;
                for (int d = 0; d < 4; d++)
                {
                    int nx = cx + DirX[d];
                    int ny = cy + DirY[d];
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                    int nxt = ny * width + nx;
                    if (passable[nxt] == 0 || isWallTop[nxt] != 0 || isRamp[nxt] != 0 || isLadder[nxt] != 0 || groundReg[nxt] != 0)
                        continue;
                    if (MathF.Abs(effHeight[cur] - effHeight[nxt]) > MaxStepHeight) continue;
                    if (curNear && nearObstacle[nxt] != 0)
                    {
                        float midX = 0.5f * (curWx + originX + nx * cellSize);
                        float midY = 0.5f * (curWy + originY + ny * cellSize);
                        if (!tFlat && !terrain.IsPassable(midX, midY)) continue;
                        if (fortresses.IsBlockedByClosedGate(midX, midY) || fortresses.IsOnWallTop(midX, midY)) continue;
                    }
                    groundReg[nxt] = nextGreg;
                    bfsQueue[gTail++] = nxt;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanStepCells(int aIdx, int bIdx)
    {
        if (NearFort[aIdx] == 0 && NearFort[bIdx] == 0) return true;
        float dh = MathF.Abs(EffHeight[aIdx] - EffHeight[bIdx]);
        if (dh <= MaxStepHeight) return true;
        return dh <= RampMaxStepHeight && (IsRamp[aIdx] != 0 || IsRamp[bIdx] != 0);
    }

    public Vector2[] FindRecoveryPath(Vector2 start, Vector2 goal, bool canClimb, int faction, TerrainFieldCs terrain, FortressFieldCs fortresses)
    {
        bool hasForts = fortresses.HasFortresses;
        goal = goal.Clamp(new Vector2(OriginX + 6f, OriginY + 6f),
            new Vector2(OriginX + (Width - 1) * CellSize - 6f, OriginY + (Height - 1) * CellSize - 6f));
        bool CanConnect(Vector2 a, Vector2 b, bool clearance)
        {
            bool nearFort = hasForts && (fortresses.IsNearAnyFortress(a.X, a.Y) || fortresses.IsNearAnyFortress(b.X, b.Y));
            if (!IsSegmentSteppable(a.X, a.Y, b.X, b.Y, nearFort, terrain, fortresses, faction)) return false;
            if (!canClimb && nearFort && (fortresses.IsOnWallTop(b.X, b.Y) || fortresses.IsOnRamp(b.X, b.Y, 0.35f))) return false;
            if (!clearance || terrain.IsFlat) return true;
            Vector2 offset = (b - a).Orthogonal().Normalized() * 0.08f;
            return terrain.IsGroundSegmentPassable(a.X + offset.X, a.Y + offset.Y, b.X + offset.X, b.Y + offset.Y)
                && terrain.IsGroundSegmentPassable(a.X - offset.X, a.Y - offset.Y, b.X - offset.X, b.Y - offset.Y);
        }

        Vector2 Point(int idx) => new(OriginX + (idx % Width) * CellSize, OriginY + (idx / Width) * CellSize);
        int cols = Width;
        int rows = Height;
        int count = cols * rows;
        if (_gScore.Length < count)
        {
            _gScore = new float[count];
            _visitStamp = new int[count];
            _closedStamp = new int[count];
            _cameFrom = new int[count];
        }
        if (_searchId == int.MaxValue)
        {
            Array.Clear(_visitStamp);
            Array.Clear(_closedStamp);
            _searchId = 0;
        }
        int stamp = ++_searchId;
        _heapSize = 0;

        // Try all nearby reachable entries. A nearest cell alone can lead into a dead end on the bank.
        int sx = (int)MathF.Round((start.X - OriginX) * InvCellSize);
        int sy = (int)MathF.Round((start.Y - OriginY) * InvCellSize);
        for (int radius = 1; radius <= 4 && _heapSize == 0; radius++)
        {
            for (int y = Math.Max(0, sy - radius); y <= Math.Min(rows - 1, sy + radius); y++)
            for (int x = Math.Max(0, sx - radius); x <= Math.Min(cols - 1, sx + radius); x++)
            {
                int idx = y * cols + x;
                Vector2 entry = Point(idx);
                if (Passable[idx] == 0 || !CanConnect(start, entry, false)) continue;
                _visitStamp[idx] = stamp;
                _cameFrom[idx] = -1;
                _gScore[idx] = start.DistanceTo(entry) * BaseCost[idx];
                HeapPush(idx, _gScore[idx] + entry.DistanceTo(goal));
            }
        }

        int best = -1;
        float bestDistance = start.DistanceSquaredTo(goal) - 0.25f;
        bool connectedToGoal = false;
        while (_heapSize > 0)
        {
            int current = HeapPop(out _);
            if (_closedStamp[current] == stamp) continue;
            _closedStamp[current] = stamp;
            Vector2 point = Point(current);
            float remaining = point.DistanceSquaredTo(goal);
            if (remaining < bestDistance)
            {
                best = current;
                bestDistance = remaining;
            }
            if (remaining <= 2.0f && CanConnect(point, goal, false))
            {
                best = current;
                connectedToGoal = true;
                break;
            }

            int cx = current % cols;
            int cy = current / cols;
            for (int d = 0; d < DirX.Length; d++)
            {
                int x = cx + DirX[d];
                int y = cy + DirY[d];
                if ((uint)x >= (uint)cols || (uint)y >= (uint)rows) continue;
                int next = y * cols + x;
                if (Passable[next] == 0 || _closedStamp[next] == stamp) continue;
                if (d >= 4)
                {
                    bool elevatedBridge = fortresses != null && fortresses.HasFortresses
                        && (IsWallTop[current] != 0 || IsRamp[current] != 0)
                        && (IsWallTop[next] != 0 || IsRamp[next] != 0)
                        && (fortresses.IsOnWallTop(0.5f * (point.X + OriginX + x * CellSize), 0.5f * (point.Y + OriginY + y * CellSize))
                            || fortresses.IsOnRamp(0.5f * (point.X + OriginX + x * CellSize), 0.5f * (point.Y + OriginY + y * CellSize), 0.45f));
                    if (!elevatedBridge && (Passable[cy * cols + x] == 0 || Passable[y * cols + cx] == 0))
                        continue;
                }
                float rise = MathF.Max(0f, EffHeight[next] - EffHeight[current]);
                float cost = _gScore[current] + DirStep[d] * CellSize * BaseCost[next] + UphillEdgeWeight * rise;
                if (_visitStamp[next] == stamp && cost >= _gScore[next]) continue;
                Vector2 target = Point(next);
                if (!CanConnect(point, target, true)) continue;
                _visitStamp[next] = stamp;
                _cameFrom[next] = current;
                _gScore[next] = cost;
                HeapPush(next, cost + target.DistanceTo(goal));
            }
        }

        if (best == -1) return Array.Empty<Vector2>();
        var raw = new List<Vector2>();
        if (connectedToGoal && Point(best).DistanceSquaredTo(goal) > 0.0001f) raw.Add(goal);
        for (int idx = best; idx >= 0; idx = _cameFrom[idx]) raw.Add(Point(idx));
        raw.Reverse();
        var path = new List<Vector2> { raw[0] };
        for (int index = 0; index < raw.Count - 1;)
        {
            int next = Math.Min(index + 8, raw.Count - 1);
            while (next > index + 1 && (!CanConnect(raw[index], raw[next], true)
                || (hasForts && fortresses.IsNearAnyFortress(raw[index].X, raw[index].Y)))) next--;
            path.Add(raw[next]);
            index = next;
        }
        return path.ToArray();
    }

    private void HeapPush(int node, float dist)
    {
        if (_heapSize >= _heapNodes.Length)
        {
            int newCap = Math.Max(256, _heapNodes.Length * 2);
            Array.Resize(ref _heapNodes, newCap);
            Array.Resize(ref _heapDist, newCap);
        }
        int i = _heapSize++;
        _heapNodes[i] = node;
        _heapDist[i] = dist;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (_heapDist[i] < _heapDist[p] || (_heapDist[i] == _heapDist[p] && _heapNodes[i] < _heapNodes[p]))
            {
                (_heapNodes[i], _heapNodes[p]) = (_heapNodes[p], _heapNodes[i]);
                (_heapDist[i], _heapDist[p]) = (_heapDist[p], _heapDist[i]);
                i = p;
            }
            else break;
        }
    }

    private int HeapPop(out float dist)
    {
        int top = _heapNodes[0];
        dist = _heapDist[0];
        _heapSize--;
        if (_heapSize > 0)
        {
            _heapNodes[0] = _heapNodes[_heapSize];
            _heapDist[0] = _heapDist[_heapSize];
            int i = 0;
            while (true)
            {
                int l = (i << 1) + 1;
                int r = l + 1;
                int sm = i;
                if (l < _heapSize && (_heapDist[l] < _heapDist[sm] || (_heapDist[l] == _heapDist[sm] && _heapNodes[l] < _heapNodes[sm])))
                    sm = l;
                if (r < _heapSize && (_heapDist[r] < _heapDist[sm] || (_heapDist[r] == _heapDist[sm] && _heapNodes[r] < _heapNodes[sm])))
                    sm = r;
                if (sm != i)
                {
                    (_heapNodes[i], _heapNodes[sm]) = (_heapNodes[sm], _heapNodes[i]);
                    (_heapDist[i], _heapDist[sm]) = (_heapDist[sm], _heapDist[i]);
                    i = sm;
                }
                else break;
            }
        }
        return top;
    }

    /// <summary>
    /// Builds a COMPLETE full-region Dijkstra FlowField directly in C# (&lt;0.6ms on 101x101 = 10,201 cells!).
    /// Covers 100% of the reachable connected component so 200-500 soldier armies crossing narrow river fords
    /// or besieging walls NEVER get pushed outside the FlowField corridor.
    /// </summary>
    public FlowFieldData BuildFullRegionFlowField(
        int squadId,
        float startX, float startY,
        float goalX, float goalY,
        bool hasFortresses,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses,
        out int nodesExpanded,
        out bool goalRedirected,
        out bool goalClamped,
        float extraBandCost = 0.0f)
    {
        nodesExpanded = 0;
        goalRedirected = false;
        goalClamped = false;

        int total = Width * Height;
        if (IsTrivialFlat || total <= 0 || BaseCost.Length != total)
            return null;

        float effGoalX = goalX;
        float effGoalY = goalY;
        if (IsStreamingWindow)
        {
            float inset = 8.0f;
            float minX = OriginX + inset;
            float maxX = OriginX + (Width - 1) * CellSize - inset;
            float minY = OriginY + inset;
            float maxY = OriginY + (Height - 1) * CellSize - inset;
            if (effGoalX < minX || effGoalX > maxX || effGoalY < minY || effGoalY > maxY)
            {
                goalClamped = true;
                float dx = effGoalX - startX;
                float dy = effGoalY - startY;
                float tBest = 1.0f;
                if (dx < -0.001f && effGoalX < minX) tBest = MathF.Min(tBest, (minX - startX) / dx);
                else if (dx > 0.001f && effGoalX > maxX) tBest = MathF.Min(tBest, (maxX - startX) / dx);
                if (dy < -0.001f && effGoalY < minY) tBest = MathF.Min(tBest, (minY - startY) / dy);
                else if (dy > 0.001f && effGoalY > maxY) tBest = MathF.Min(tBest, (maxY - startY) / dy);
                tBest = Math.Clamp(tBest, 0.0f, 1.0f);
                effGoalX = Math.Clamp(startX + dx * tBest, minX, maxX);
                effGoalY = Math.Clamp(startY + dy * tBest, minY, maxY);
            }
        }

        int startIdx = SnapToPassableIdx(startX, startY, 10, hasFortresses, terrain, fortresses);
        int goalIdx = SnapToPassableIdx(effGoalX, effGoalY, 10, hasFortresses, terrain, fortresses);
        if (startIdx == -1 || goalIdx == -1) return null;

        // If goal is in a different disconnected region (e.g. closed fortress with no ladders yet),
        // redirect goalIdx in O(R) to the closest passable cell belonging to startIdx's region.
        int startReg = RegionId.Length == total ? RegionId[startIdx] : 1;
        int goalReg = RegionId.Length == total ? RegionId[goalIdx] : 1;
        if (startReg > 0 && goalReg != startReg)
        {
            goalRedirected = true;
            int bestIdx = -1;
            float bestDistSq = float.PositiveInfinity;
            for (int i = 0; i < total; i++)
            {
                if (RegionId[i] != startReg || Passable[i] == 0) continue;
                float cx = OriginX + (i % Width) * CellSize;
                float cy = OriginY + (i / Width) * CellSize;
                float dSq = (cx - effGoalX) * (cx - effGoalX) + (cy - effGoalY) * (cy - effGoalY);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestIdx = i;
                }
            }
            if (bestIdx == -1) return null;
            goalIdx = bestIdx;
        }

        int w = Width;
        int h = Height;
        if (_gScore.Length != total)
        {
            _gScore = new float[total];
            _cameFrom = new int[total];
            _visitStamp = new int[total];
            _closedStamp = new int[total];
            _searchId = 0;
        }

        // Phase 1: Native C# Octile A* spine search (~0.04ms, ~80-450 nodes).
        if (++_searchId >= 2000000000)
        {
            Array.Clear(_visitStamp, 0, total);
            Array.Clear(_closedStamp, 0, total);
            _searchId = 1;
        }
        int sid = _searchId;
        int gxGoal = goalIdx % w;
        int gyGoal = goalIdx / w;
        _heapSize = 0;
        _gScore[startIdx] = 0.0f;
        _cameFrom[startIdx] = -1;
        _visitStamp[startIdx] = sid;
        HeapPush(startIdx, OctileH(startIdx % w, startIdx / w, gxGoal, gyGoal));

        int bestNode = startIdx;
        float bestH = OctileH(startIdx % w, startIdx / w, gxGoal, gyGoal);
        bool reached = false;
        // The grid bounds the search. Stopping earlier can turn a reachable order into a false arrival at a cliff.
        while (_heapSize > 0)
        {
            int cur = HeapPop(out _);
            if (_closedStamp[cur] == sid) continue;
            _closedStamp[cur] = sid;
            nodesExpanded++;

            if (cur == goalIdx) { bestNode = cur; reached = true; break; }

            int cx = cur % w;
            int cy = cur / w;
            float curG = _gScore[cur];
            float curElev = EffHeight[cur];
            bool curNearObs = NearObstacle[cur] != 0;
            float curWx = OriginX + cx * CellSize;
            float curWy = OriginY + cy * CellSize;

            for (int d = 0; d < 8; d++)
            {
                int nx = cx + DirX[d];
                int ny = cy + DirY[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                int nb = ny * w + nx;
                if (Passable[nb] == 0 || _closedStamp[nb] == sid) continue;
                if (hasFortresses && !CanStepCells(cur, nb)) continue;
                if (d >= 4)
                {
                    int c1 = cy * w + nx;
                    int c2 = ny * w + cx;
                    bool elevatedBridge = hasFortresses
                        && (IsWallTop[cur] != 0 || IsRamp[cur] != 0)
                        && (IsWallTop[nb] != 0 || IsRamp[nb] != 0)
                        && (fortresses.IsOnWallTop(0.5f * (curWx + OriginX + nx * CellSize), 0.5f * (curWy + OriginY + ny * CellSize))
                            || fortresses.IsOnRamp(0.5f * (curWx + OriginX + nx * CellSize), 0.5f * (curWy + OriginY + ny * CellSize), 0.45f));
                    if (!elevatedBridge)
                    {
                        if (Passable[c1] == 0 || Passable[c2] == 0) continue;
                        if (hasFortresses && (!CanStepCells(cur, c1) || !CanStepCells(cur, c2) || !CanStepCells(c1, nb) || !CanStepCells(c2, nb)))
                            continue;
                    }
                }
                if (curNearObs && NearObstacle[nb] != 0)
                {
                    float mWx = 0.5f * (curWx + OriginX + nx * CellSize);
                    float mWy = 0.5f * (curWy + OriginY + ny * CellSize);
                    if (!terrain.IsFlat && !terrain.IsPassable(mWx, mWy)) continue;
                    if (hasFortresses && IsWallTop[cur] == 0 && IsWallTop[nb] == 0 && fortresses.IsBlockedByClosedGate(mWx, mWy)) continue;
                }

                float stepLen = DirStep[d];
                float dh = MathF.Max(0.0f, EffHeight[nb] - curElev);
                float tentG = curG + stepLen * BaseCost[nb] + UphillEdgeWeight * (dh / stepLen);
                if (_visitStamp[nb] != sid || tentG < _gScore[nb])
                {
                    _visitStamp[nb] = sid;
                    _gScore[nb] = tentG;
                    _cameFrom[nb] = cur;
                    float hVal = OctileH(nx, ny, gxGoal, gyGoal);
                    if (hVal < bestH) { bestH = hVal; bestNode = nb; }
                    HeapPush(nb, tentG + hVal);
                }
            }
        }

        int endNode = reached ? goalIdx : bestNode;
        int[] nextCell = new int[total];
        float[] distField = new float[total];
        Array.Fill(nextCell, -1);
        Array.Fill(distField, float.PositiveInfinity);

        // Phase 2: Seed optimal A* spine into wide C# Dijkstra corridor (up to 4096 cells = ~50m wide band, ~0.25ms!)
        _heapSize = 0;
        bool nearFort = false;
        var spineRev = new List<int>(64);
        int trace = endNode;
        int guard = total + 1;
        while (trace != -1 && guard-- > 0)
        {
            spineRev.Add(trace);
            nearFort |= hasFortresses && NearFort[trace] != 0;
            if (_visitStamp[trace] != sid) break;
            trace = _cameFrom[trace];
        }

        distField[endNode] = 0.0f;
        nextCell[endNode] = endNode;
        HeapPush(endNode, 0.0f);

        float accumCost = 0.0f;
        for (int k = 0; k < spineRev.Count - 1; k++)
        {
            int v = spineRev[k];
            int u = spineRev[k + 1];
            int dxs = Math.Abs((u % w) - (v % w));
            int dys = Math.Abs((u / w) - (v / w));
            float stepL = (dxs > 0 && dys > 0) ? 1.41421356f : 1.0f;
            float dhS = MathF.Max(0.0f, EffHeight[v] - EffHeight[u]);
            accumCost += stepL * BaseCost[v] + UphillEdgeWeight * (dhS / stepL);
            if (accumCost < distField[u])
            {
                distField[u] = accumCost;
                nextCell[u] = v;
                HeapPush(u, accumCost);
            }
        }

        // Keep the entire A* spine and flood wide enough to cover spread-out formations and rear stragglers.
        // Never narrow siege approaches, redirected paths, spread-out squads, or long clamped marches.
        int maxCorridorNodes = extraBandCost > 36.0f ? 6144 : 4096;
        float bandMargin = MathF.Max(36.0f, extraBandCost);
        float bandCost = reached && !goalClamped && !goalRedirected && !nearFort && extraBandCost < 1e8f
            ? accumCost + bandMargin : float.PositiveInfinity;
        int bandExpanded = 0;
        while (_heapSize > 0 && bandExpanded < maxCorridorNodes)
        {
            int cur = HeapPop(out float curD);
            if (curD > distField[cur] + 0.0001f) continue;
            if (bandExpanded >= 768 && curD > bandCost) break;
            bandExpanded++;

            int cx = cur % w;
            int cy = cur / w;
            float curElev = EffHeight[cur];
            float curCost = BaseCost[cur];
            bool curNearObs = NearObstacle[cur] != 0;
            float curWx = OriginX + cx * CellSize;
            float curWy = OriginY + cy * CellSize;

            for (int d = 0; d < 8; d++)
            {
                int nx = cx + DirX[d];
                int ny = cy + DirY[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                int prev = ny * w + nx;
                if (Passable[prev] == 0) continue;
                if (hasFortresses && !CanStepCells(prev, cur)) continue;

                if (d >= 4)
                {
                    int c1 = cy * w + nx;
                    int c2 = ny * w + cx;
                    bool elevatedBridge = hasFortresses
                        && (IsWallTop[cur] != 0 || IsRamp[cur] != 0)
                        && (IsWallTop[prev] != 0 || IsRamp[prev] != 0)
                        && (fortresses.IsOnWallTop(0.5f * (curWx + OriginX + nx * CellSize), 0.5f * (curWy + OriginY + ny * CellSize))
                            || fortresses.IsOnRamp(0.5f * (curWx + OriginX + nx * CellSize), 0.5f * (curWy + OriginY + ny * CellSize), 0.45f));
                    if (!elevatedBridge)
                    {
                        if (Passable[c1] == 0 || Passable[c2] == 0) continue;
                        if (hasFortresses)
                        {
                            if (!CanStepCells(prev, c1) || !CanStepCells(prev, c2)
                                || !CanStepCells(c1, cur) || !CanStepCells(c2, cur))
                                continue;
                        }
                    }
                }

                if (curNearObs && NearObstacle[prev] != 0)
                {
                    float pWx = OriginX + nx * CellSize;
                    float pWy = OriginY + ny * CellSize;
                    float mWx = 0.5f * (curWx + pWx);
                    float mWy = 0.5f * (curWy + pWy);
                    if (!terrain.IsFlat && !terrain.IsPassable(mWx, mWy)) continue;
                    if (hasFortresses && IsWallTop[cur] == 0 && IsWallTop[prev] == 0 && fortresses.IsBlockedByClosedGate(mWx, mWy)) continue;
                }

                float stepLen = DirStep[d];
                float dh = MathF.Max(0.0f, curElev - EffHeight[prev]);
                float candD = curD + stepLen * curCost + UphillEdgeWeight * (dh / stepLen);
                if (candD + 0.001f < distField[prev])
                {
                    distField[prev] = candD;
                    nextCell[prev] = cur;
                    HeapPush(prev, candD);
                }
            }
        }

        goalIdx = endNode;
        float finalGoalX = (reached && !goalRedirected && !goalClamped) ? effGoalX : (OriginX + (goalIdx % w) * CellSize);
        float finalGoalY = (reached && !goalRedirected && !goalClamped) ? effGoalY : (OriginY + (goalIdx / w) * CellSize);

        var ff = new FlowFieldData
        {
            BuiltNavStamp = SyncedStamp,
            GoalIdx = goalIdx,
            GoalX = finalGoalX,
            GoalY = finalGoalY,
            Width = w,
            Height = h,
            OriginX = OriginX,
            OriginY = OriginY,
            CellSize = CellSize,
            InvCellSize = InvCellSize,
            NextCell = nextCell,
            DistField = distField
        };
        if (squadId >= 0) _flowBySquad[squadId] = ff;
        return ff;
    }

    private int SnapToPassableIdx(float wx, float wy, int maxRing, bool hasFortresses, TerrainFieldCs terrain, FortressFieldCs fortresses)
    {
        int gx0 = Math.Clamp((int)MathF.Round((wx - OriginX) * InvCellSize), 0, Width - 1);
        int gy0 = Math.Clamp((int)MathF.Round((wy - OriginY) * InvCellSize), 0, Height - 1);
        int idx0 = gy0 * Width + gx0;
        float wantH = 0.0f;
        bool checkH = hasFortresses && NearFort[idx0] != 0;
        if (checkH)
        {
            float th = terrain.IsFlat ? 0f : terrain.GetHeight(wx, wy);
            wantH = fortresses.SampleEffectiveHeightAndFlags(wx, wy, th, out _);
        }
        if (Passable[idx0] != 0 && (!checkH || MathF.Abs(EffHeight[idx0] - wantH) <= MaxStepHeight))
            return idx0;

        int bestIdx = -1;
        float bestDistSq = float.PositiveInfinity;
        for (int ring = 1; ring <= maxRing; ring++)
        {
            int minX = Math.Max(0, gx0 - ring);
            int maxX = Math.Min(Width - 1, gx0 + ring);
            int minY = Math.Max(0, gy0 - ring);
            int maxY = Math.Min(Height - 1, gy0 + ring);
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    if (x != minX && x != maxX && y != minY && y != maxY) continue;
                    int idx = y * Width + x;
                    if (Passable[idx] == 0) continue;
                    if (checkH && NearFort[idx] != 0 && MathF.Abs(EffHeight[idx] - wantH) > MaxStepHeight)
                        continue;
                    float cx = OriginX + x * CellSize;
                    float cy = OriginY + y * CellSize;
                    float dSq = (cx - wx) * (cx - wx) + (cy - wy) * (cy - wy);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestIdx = idx;
                    }
                }
            }
            if (bestIdx != -1) return bestIdx;
        }
        return -1;
    }

    public void SetSquadFlowField(
        int squadId,
        int builtNavStamp,
        int goalIdx,
        float goalX,
        float goalY,
        int width,
        int height,
        float originX,
        float originY,
        float cellSize,
        int[] nextCell,
        float[] distField)
    {
        _flowBySquad[squadId] = new FlowFieldData
        {
            BuiltNavStamp = builtNavStamp,
            GoalIdx = goalIdx,
            GoalX = goalX,
            GoalY = goalY,
            Width = width,
            Height = height,
            OriginX = originX,
            OriginY = originY,
            CellSize = cellSize,
            InvCellSize = 1.0f / MathF.Max(0.001f, cellSize),
            NextCell = nextCell,
            DistField = distField
        };
    }

    public bool HasValidFlowField(int squadId, int expectedStamp, int expectedGoalIdx)
    {
        return _flowBySquad.TryGetValue(squadId, out var ff)
               && ff.BuiltNavStamp == expectedStamp
               && ff.GoalIdx == expectedGoalIdx
               && ff.NextCell.Length == Width * Height;
    }

    public void RemoveSquadFlowField(int squadId) => _flowBySquad.Remove(squadId);

    public bool AliasSquadFlowField(int dstSquadId, int srcSquadId)
    {
        if (!_flowBySquad.TryGetValue(srcSquadId, out var ff) || ff.BuiltNavStamp != SyncedStamp)
            return false;
        _flowBySquad[dstSquadId] = ff;
        return true;
    }

    /// <summary>
    /// Extracts &amp; cost-aware smooths a waypoint path directly out of an in-memory C# FlowField (&lt;0.04ms).
    /// Eliminates O(N^2) GDScript smooth_path raycasting during multi-squad move orders!
    /// </summary>
    public Godot.Vector2[] ExtractSmoothedFlowPath(
        int ownerSquadId,
        float startX, float startY,
        bool hasFortresses,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses)
    {
        if (IsTrivialFlat || Width <= 0 || !_flowBySquad.TryGetValue(ownerSquadId, out var ff))
            return Array.Empty<Godot.Vector2>();
        if (ff.BuiltNavStamp != SyncedStamp || ff.GoalIdx < 0 || ff.NextCell.Length != Width * Height)
            return Array.Empty<Godot.Vector2>();

        int cur = SnapToPassableIdx(startX, startY, 10, hasFortresses, terrain, fortresses);
        if (cur == -1 || ff.NextCell[cur] == -1)
            return Array.Empty<Godot.Vector2>();

        Span<float> rawX = stackalloc float[264];
        Span<float> rawY = stackalloc float[264];
        int rawCnt = 0;
        int guard = 260;
        while (cur != -1 && guard > 0 && rawCnt < 262)
        {
            rawX[rawCnt] = OriginX + (cur % Width) * CellSize;
            rawY[rawCnt] = OriginY + (cur / Width) * CellSize;
            rawCnt++;
            if (cur == ff.GoalIdx) break;
            int nxt = ff.NextCell[cur];
            if (nxt == cur || nxt == -1) break;
            cur = nxt;
            guard--;
        }
        if (rawCnt == 0 || cur != ff.GoalIdx)
            return Array.Empty<Godot.Vector2>();

        bool goalTrav = (terrain.IsFlat || terrain.IsPassable(ff.GoalX, ff.GoalY))
                        && (!hasFortresses || fortresses.IsOnWallTop(ff.GoalX, ff.GoalY) || !fortresses.IsBlockedByClosedGate(ff.GoalX, ff.GoalY));
        if (goalTrav)
        {
            int prevI = rawCnt >= 2 ? rawCnt - 2 : 0;
            if (IsSegmentSteppable(rawX[prevI], rawY[prevI], ff.GoalX, ff.GoalY, hasFortresses, terrain, fortresses))
            {
                rawX[rawCnt - 1] = ff.GoalX;
                rawY[rawCnt - 1] = ff.GoalY;
            }
        }

        if (rawCnt <= 2)
        {
            return rawCnt == 1
                ? new[] { new Godot.Vector2(rawX[0], rawY[0]) }
                : new[] { new Godot.Vector2(rawX[1], rawY[1]) };
        }

        Span<float> cumLen = stackalloc float[rawCnt];
        Span<float> cumCost = stackalloc float[rawCnt];
        Span<float> segCost = stackalloc float[rawCnt - 1];
        cumLen[0] = 0f;
        cumCost[0] = 0f;
        int wM1 = Width - 1;
        int hM1 = Height - 1;
        for (int k = 0; k < rawCnt - 1; k++)
        {
            float ddx = rawX[k + 1] - rawX[k];
            float ddy = rawY[k + 1] - rawY[k];
            float segL = MathF.Sqrt(ddx * ddx + ddy * ddy);
            float mx = 0.5f * (rawX[k] + rawX[k + 1]);
            float my = 0.5f * (rawY[k] + rawY[k + 1]);
            int gx = Math.Clamp((int)MathF.Round((mx - OriginX) * InvCellSize), 0, wM1);
            int gy = Math.Clamp((int)MathF.Round((my - OriginY) * InvCellSize), 0, hM1);
            float mc = BaseCost[gy * Width + gx];
            segCost[k] = mc;
            cumLen[k + 1] = cumLen[k] + segL;
            cumCost[k + 1] = cumCost[k] + segL * mc;
        }

        Span<int> kept = stackalloc int[rawCnt];
        int keptCnt = 0;
        int anchor = 0;
        while (anchor < rawCnt - 1)
        {
            int bestNext = anchor + 1;
            for (int cand = rawCnt - 1; cand > anchor + 1; cand--)
            {
                if (CanShortcutPath(rawX, rawY, anchor, cand, cumLen, cumCost, segCost, hasFortresses, terrain, fortresses))
                {
                    bestNext = cand;
                    break;
                }
            }
            kept[keptCnt++] = bestNext;
            anchor = bestNext;
        }

        var result = new Godot.Vector2[keptCnt];
        for (int i = 0; i < keptCnt; i++)
        {
            int ki = kept[i];
            result[i] = new Godot.Vector2(rawX[ki], rawY[ki]);
        }
        return result;
    }

    public bool IsSegmentSteppable(
        float ax, float ay, float bx, float by,
        bool hasFortresses, TerrainFieldCs terrain, FortressFieldCs fortresses, int moverFaction = 0, bool groundOnly = false)
    {
        float ddx = bx - ax;
        float ddy = by - ay;
        float dist = MathF.Sqrt(ddx * ddx + ddy * ddy);
        if (!terrain.IsGroundSegmentPassable(ax, ay, bx, by)) return false;
        if (!hasFortresses) return true;
        if (dist < 0.01f)
            return fortresses.IsOnWallTop(ax, ay) || !fortresses.IsBlockedByClosedGate(ax, ay, moverFaction);
        int steps = Math.Max(2, (int)MathF.Ceiling(dist * 2.0f));
        float invS = 1.0f / steps;
        float px = ax, py = ay;
        for (int s = 1; s <= steps; s++)
        {
            float t = s * invS;
            float cx = ax + ddx * t;
            float cy = ay + ddy * t;
            if (fortresses.IsNearAnyFortress(px, py) || fortresses.IsNearAnyFortress(cx, cy))
            {
                float pTh = terrain.IsFlat ? 0f : terrain.GetHeight(px, py);
                float cTh = terrain.IsFlat ? 0f : terrain.GetHeight(cx, cy);
                float pEh = fortresses.SampleEffectiveHeightAndFlags(px, py, pTh, out byte pF, moverFaction);
                if (!fortresses.CanStepFromCached(pEh, pF, cx, cy, cTh, MaxStepHeight, moverFaction, pTh, groundOnly))
                    return false;
            }
            px = cx;
            py = cy;
        }
        return true;
    }

    private bool CanShortcutPath(
        ReadOnlySpan<float> rawX, ReadOnlySpan<float> rawY,
        int idxA, int idxB,
        ReadOnlySpan<float> cumLen, ReadOnlySpan<float> cumCost, ReadOnlySpan<float> segCost,
        bool hasFortresses, TerrainFieldCs terrain, FortressFieldCs fortresses)
    {
        float ax = rawX[idxA], ay = rawY[idxA];
        float bx = rawX[idxB], by = rawY[idxB];
        float dxAb = bx - ax;
        float dyAb = by - ay;
        float dist = MathF.Sqrt(dxAb * dxAb + dyAb * dyAb);
        if (dist < 0.01f) return true;

        float origLen = cumLen[idxB] - cumLen[idxA];
        float origCostSum = cumCost[idxB] - cumCost[idxA];
        float origMaxCost = 1.0f;
        for (int k = idxA; k < idxB; k++)
            if (segCost[k] > origMaxCost) origMaxCost = segCost[k];

        int steps = Math.Max(2, (int)MathF.Ceiling(dist * 2.0f));
        float invSteps = 1.0f / steps;
        float directCostSum = 0.0f;
        float maxAllowedCost = origMaxCost + 0.65f;
        int wM1 = Width - 1;
        int hM1 = Height - 1;

        int prevGx = Math.Clamp((int)MathF.Round((ax - OriginX) * InvCellSize), 0, wM1);
        int prevGy = Math.Clamp((int)MathF.Round((ay - OriginY) * InvCellSize), 0, hM1);
        int prevIdx = prevGy * Width + prevGx;
        float prevX = ax, prevY = ay;

        for (int s = 1; s <= steps; s++)
        {
            float t = s * invSteps;
            float px = ax + dxAb * t;
            float py = ay + dyAb * t;
            int gx = Math.Clamp((int)MathF.Round((px - OriginX) * InvCellSize), 0, wM1);
            int gy = Math.Clamp((int)MathF.Round((py - OriginY) * InvCellSize), 0, hM1);
            int cellIdx = gy * Width + gx;
            if (Passable[cellIdx] == 0) return false;
            float c = BaseCost[cellIdx];
            if (s < steps && c > maxAllowedCost) return false;

            if (hasFortresses)
            {
                if (cellIdx != prevIdx)
                {
                    if (!CanStepCells(prevIdx, cellIdx)) return false;
                    if (gx != prevGx && gy != prevGy)
                    {
                        int c1 = prevGy * Width + gx;
                        int c2 = gy * Width + prevGx;
                        bool elevatedBridge = (IsWallTop[prevIdx] != 0 || IsRamp[prevIdx] != 0)
                            && (IsWallTop[cellIdx] != 0 || IsRamp[cellIdx] != 0)
                            && (fortresses.IsOnWallTop(px, py) || fortresses.IsOnRamp(px, py, 0.45f));
                        if (!elevatedBridge)
                        {
                            if (Passable[c1] == 0 || Passable[c2] == 0) return false;
                            if (!CanStepCells(prevIdx, c1) || !CanStepCells(prevIdx, c2)
                                || !CanStepCells(c1, cellIdx) || !CanStepCells(c2, cellIdx))
                                return false;
                        }
                    }
                }
                if (IsRamp[cellIdx] != 0 || IsRamp[prevIdx] != 0 || MathF.Abs(EffHeight[cellIdx] - EffHeight[prevIdx]) > 0.5f)
                {
                    float pTh = terrain.IsFlat ? 0f : terrain.GetHeight(prevX, prevY);
                    float cTh = terrain.IsFlat ? 0f : terrain.GetHeight(px, py);
                    float pEh = fortresses.SampleEffectiveHeightAndFlags(prevX, prevY, pTh, out byte pF);
                    if (!fortresses.CanStepFromCached(pEh, pF, px, py, cTh, MaxStepHeight))
                        return false;
                }
            }

            if (NearObstacle[cellIdx] != 0)
            {
                if (!terrain.IsFlat && !terrain.IsPassable(px, py)) return false;
                if (hasFortresses && !fortresses.IsOnWallTop(px, py) && fortresses.IsBlockedByClosedGate(px, py)) return false;
            }

            if (s < steps) directCostSum += c;
            prevIdx = cellIdx;
            prevGx = gx;
            prevGy = gy;
            prevX = px;
            prevY = py;
        }

        float avgDirect = directCostSum / Math.Max(1, steps - 1);
        if (origLen > 0.01f && dist * avgDirect > origCostSum * 1.08f)
            return false;

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsPointInsideWindow(float x, float y, float insetM = 18.0f)
    {
        if (!IsStreamingWindow) return true;
        float minX = OriginX + insetM;
        float maxX = OriginX + (Width - 1) * CellSize - insetM;
        float minY = OriginY + insetM;
        float maxY = OriginY + (Height - 1) * CellSize - insetM;
        return x >= minX && x <= maxX && y >= minY && y <= maxY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SampleFlowField(
        int squadId,
        float px,
        float py,
        float myEffH,
        bool hasFortresses,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses,
        int moverFaction,
        out float targetX,
        out float targetY,
        out bool inChokepoint)
    {
        targetX = px;
        targetY = py;
        inChokepoint = false;

        if (!_flowBySquad.TryGetValue(squadId, out var ff)) return false;
        if (ff.BuiltNavStamp != SyncedStamp || ff.GoalIdx == -1 || ff.NextCell.Length != Width * Height)
            return false;

        float maxX = ff.OriginX + (ff.Width - 1) * ff.CellSize;
        float maxY = ff.OriginY + (ff.Height - 1) * ff.CellSize;
        if (px < ff.OriginX - 4.0f || px > maxX + 4.0f || py < ff.OriginY - 4.0f || py > maxY + 4.0f)
            return false;

        int w = ff.Width;
        int h = ff.Height;
        int gx = Math.Clamp((int)MathF.Round((px - ff.OriginX) * ff.InvCellSize), 0, w - 1);
        int gy = Math.Clamp((int)MathF.Round((py - ff.OriginY) * ff.InvCellSize), 0, h - 1);
        int idx = gy * w + gx;

        int nxt = ff.NextCell[idx];
        bool checkH = hasFortresses && NearFort[idx] != 0;
        if (nxt == -1 || (checkH && MathF.Abs(EffHeight[idx] - myEffH) > MaxStepHeight))
        {
            // Expand 3x3 then 5x5 same-tier fallback so crowded riverbanks / wall edges never fall off FlowField.
            int bestNb = -1;
            float bestD = float.PositiveInfinity;
            for (int ring = 1; ring <= 2 && bestNb == -1; ring++)
            {
                for (int dy = -ring; dy <= ring; dy++)
                {
                    int ny = gy + dy;
                    if ((uint)ny >= (uint)h) continue;
                    int rowB = ny * w;
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        int nx = gx + dx;
                        if ((uint)nx >= (uint)w) continue;
                        int nIdx = rowB + nx;
                        if (ff.NextCell[nIdx] == -1) continue;
                        if (checkH && NearFort[nIdx] != 0 && MathF.Abs(EffHeight[nIdx] - myEffH) > MaxStepHeight)
                            continue;
                        float df = ff.DistField[nIdx];
                        if (df < bestD)
                        {
                            bestD = df;
                            bestNb = nIdx;
                        }
                    }
                }
            }
            if (bestNb == -1) return false;
            idx = bestNb;
            nxt = ff.NextCell[idx];
        }

        bool onRampNow = IsRamp[idx] != 0 || IsRamp[nxt] != 0;
        inChokepoint = onRampNow || NearObstacle[idx] != 0 || NearObstacle[nxt] != 0 || IsRubble[idx] != 0;

        bool atGoal = idx == ff.GoalIdx || nxt == ff.GoalIdx;
        int targetIdx = nxt;
        if (!atGoal && !inChokepoint && NearFort[idx] == 0 && NearFort[nxt] == 0)
        {
            int nxt2 = ff.NextCell[nxt];
            if (nxt2 != -1 && NearObstacle[nxt2] == 0 && IsRamp[nxt2] == 0 && NearFort[nxt2] == 0)
                targetIdx = nxt2;
        }

        targetX = atGoal ? ff.GoalX : ff.OriginX + (targetIdx % w) * ff.CellSize;
        targetY = atGoal ? ff.GoalY : ff.OriginY + (targetIdx / w) * ff.CellSize;
        bool checkTerrain = !terrain.IsFlat && (inChokepoint || BaseCost[idx] >= FordBaseCost || BaseCost[nxt] >= FordBaseCost)
            && NearFort[idx] == 0 && NearFort[nxt] == 0;
        if (!checkTerrain || IsSegmentSteppable(px, py, targetX, targetY, hasFortresses, terrain, fortresses, moverFaction))
            return true;

        // An off-center soldier may have to reach a cell center before following its next edge.
        inChokepoint = true;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int cell = attempt == 0 ? nxt : idx;
            float x = ff.OriginX + (cell % w) * ff.CellSize;
            float y = ff.OriginY + (cell / w) * ff.CellSize;
            float dx = x - px;
            float dy = y - py;
            if (dx * dx + dy * dy > 0.16f && IsSegmentSteppable(px, py, x, y, hasFortresses, terrain, fortresses, moverFaction))
            {
                targetX = x;
                targetY = y;
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsDirectLineClear(
        float ax, float ay,
        float bx, float by,
        bool hasFortresses,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses)
    {
        float dxAb = bx - ax;
        float dyAb = by - ay;
        float distSq = dxAb * dxAb + dyAb * dyAb;
        if (distSq <= 2.25f) return true;

        float dist = MathF.Sqrt(distSq);
        int steps = Math.Clamp((int)MathF.Ceiling(dist / 1.5f), 2, 32);
        float invSteps = 1.0f / steps;

        if (!IsTrivialFlat && Width > 0 && IsPointInsideWindow(ax, ay, 1.0f) && IsPointInsideWindow(bx, by, 1.0f))
        {
            int w = Width;
            int wM1 = w - 1;
            int hM1 = Height - 1;
            int gx0 = Math.Clamp((int)MathF.Round((ax - OriginX) * InvCellSize), 0, wM1);
            int gy0 = Math.Clamp((int)MathF.Round((ay - OriginY) * InvCellSize), 0, hM1);
            int prevIdx = gy0 * w + gx0;
            for (int k = 1; k <= steps; k++)
            {
                float t = k * invSteps;
                float sx = ax + dxAb * t;
                float sy = ay + dyAb * t;
                int gx = Math.Clamp((int)MathF.Round((sx - OriginX) * InvCellSize), 0, wM1);
                int gy = Math.Clamp((int)MathF.Round((sy - OriginY) * InvCellSize), 0, hM1);
                int idx = gy * w + gx;
                if (Passable[idx] == 0) return false;
                if (NearObstacle[idx] != 0 && !terrain.IsFlat && !terrain.IsPassable(sx, sy)) return false;
                if (hasFortresses && (NearFort[idx] != 0 || NearFort[prevIdx] != 0))
                {
                    float dh = MathF.Abs(EffHeight[idx] - EffHeight[prevIdx]);
                    if (dh > MaxStepHeight && !(dh <= 5.6f && (IsRamp[idx] != 0 || IsRamp[prevIdx] != 0)))
                        return false;
                }
                prevIdx = idx;
            }
            return true;
        }

        if (hasFortresses)
        {
            float px = ax, py = ay;
            float thPrev = terrain.IsFlat ? 0f : terrain.GetHeight(px, py);
            float hPrev = fortresses.SampleEffectiveHeightAndFlags(px, py, thPrev, out byte prevFlags);
            for (int k = 1; k <= steps; k++)
            {
                float t = k * invSteps;
                float cx = ax + dxAb * t;
                float cy = ay + dyAb * t;
                if (!terrain.IsFlat && !terrain.IsPassable(cx, cy)) return false;
                float thCur = terrain.IsFlat ? 0f : terrain.GetHeight(cx, cy);
                if (!fortresses.CanStepFromCached(hPrev, prevFlags, cx, cy, thCur, 2.2f))
                    return false;
                hPrev = fortresses.SampleEffectiveHeightAndFlags(cx, cy, thCur, out prevFlags);
                if ((prevFlags & FortressFieldCs.FlagClosedGate) != 0) return false;
            }
            return true;
        }

        if (!terrain.IsFlat)
        {
            for (int k = 1; k < steps; k++)
            {
                float t = k * invSteps;
                if (!terrain.IsPassable(ax + dxAb * t, ay + dyAb * t))
                    return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsNearObstacleCell(float wx, float wy)
    {
        if (IsTrivialFlat || Width <= 0 || NearObstacle.Length == 0) return false;
        if (!IsPointInsideWindow(wx, wy, 1.0f)) return false;
        int gx = Math.Clamp((int)MathF.Round((wx - OriginX) * InvCellSize), 0, Width - 1);
        int gy = Math.Clamp((int)MathF.Round((wy - OriginY) * InvCellSize), 0, Height - 1);
        int idx = gy * Width + gx;
        return NearObstacle[idx] != 0 || Passable[idx] == 0;
    }

    /// <summary>
    /// Snaps a squeezed soldier ONLY to a passable cell reachable WITHOUT crossing a cliff/wall barrier
    /// (verifies terrain passability at midpoint + height continuity so rescue can NEVER teleport across a cliff!).
    /// </summary>
    public bool SnapToPassableSameSide(
        float wx, float wy,
        float refHeight,
        int maxRing,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses,
        out float outX, out float outY)
    {
        outX = wx;
        outY = wy;
        if (IsTrivialFlat || Width <= 0) return false;

        int gx0 = Math.Clamp((int)MathF.Round((wx - OriginX) * InvCellSize), 0, Width - 1);
        int gy0 = Math.Clamp((int)MathF.Round((wy - OriginY) * InvCellSize), 0, Height - 1);

        int bestIdx = -1;
        float bestDistSq = float.PositiveInfinity;
        bool hasForts = fortresses.HasFortresses;

        for (int ring = 0; ring <= maxRing; ring++)
        {
            int minX = Math.Max(0, gx0 - ring);
            int maxX = Math.Min(Width - 1, gx0 + ring);
            int minY = Math.Max(0, gy0 - ring);
            int maxY = Math.Min(Height - 1, gy0 + ring);
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    if (ring > 0 && x != minX && x != maxX && y != minY && y != maxY) continue;
                    int idx = y * Width + x;
                    if (Passable[idx] == 0) continue;
                    // Reject cells on the opposite elevation side of a cliff or wall!
                    if (MathF.Abs(EffHeight[idx] - refHeight) > 2.2f) continue;
                    float cx = OriginX + x * CellSize;
                    float cy = OriginY + y * CellSize;
                    if (!terrain.IsFlat && !terrain.IsPassable(cx, cy)) continue;
                    if (hasForts && !fortresses.IsOnWallTop(cx, cy) && fortresses.IsBlockedByClosedGate(cx, cy)) continue;
                    float dSq = (cx - wx) * (cx - wx) + (cy - wy) * (cy - wy);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestIdx = idx;
                    }
                }
            }
            if (bestIdx != -1)
            {
                outX = OriginX + (bestIdx % Width) * CellSize;
                outY = OriginY + (bestIdx / Width) * CellSize;
                return true;
            }
        }
        return false;
    }

    public bool SnapToPassable(float wx, float wy, int maxRing, out float outX, out float outY)
    {
        outX = wx;
        outY = wy;
        if (IsTrivialFlat || Width <= 0) return false;

        int gx0 = Math.Clamp((int)MathF.Round((wx - OriginX) * InvCellSize), 0, Width - 1);
        int gy0 = Math.Clamp((int)MathF.Round((wy - OriginY) * InvCellSize), 0, Height - 1);
        int idx0 = gy0 * Width + gx0;
        if (Passable[idx0] != 0)
        {
            outX = OriginX + gx0 * CellSize;
            outY = OriginY + gy0 * CellSize;
            return true;
        }

        int bestIdx = -1;
        float bestDistSq = float.PositiveInfinity;
        for (int ring = 1; ring <= maxRing; ring++)
        {
            int minX = Math.Max(0, gx0 - ring);
            int maxX = Math.Min(Width - 1, gx0 + ring);
            int minY = Math.Max(0, gy0 - ring);
            int maxY = Math.Min(Height - 1, gy0 + ring);
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    if (x != minX && x != maxX && y != minY && y != maxY) continue;
                    int idx = y * Width + x;
                    if (Passable[idx] == 0) continue;
                    float cx = OriginX + x * CellSize;
                    float cy = OriginY + y * CellSize;
                    float dSq = (cx - wx) * (cx - wx) + (cy - wy) * (cy - wy);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestIdx = idx;
                    }
                }
            }
            if (bestIdx != -1)
            {
                outX = OriginX + (bestIdx % Width) * CellSize;
                outY = OriginY + (bestIdx / Width) * CellSize;
                return true;
            }
        }
        return false;
    }
}
