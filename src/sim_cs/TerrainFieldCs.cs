using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Thread-safe native C# mirror of TerrainField (supports both FIXED_GRID and INFINITE_STREAM chunks).
/// The bridge updates the working set between simulation passes. Parallel workers only read it.
/// </summary>
public sealed class TerrainFieldCs
{
    public const float ShallowWaterMin = 0.05f;
    public const float DeepWaterDepth = 1.0f;
    public const float CliffGradient = 0.85f; // Matches TerrainField.CLIFF_GRADIENT.
    public const float CliffGradientSq = CliffGradient * CliffGradient;
    public const float CliffLineReach = 3.6f; // 1.80 * 2.0m cell size, matches shader steepest-slope line.
    public const float CliffLineHalfWidth = 0.85f; // Thin physical blocking line right on the steepest-slope ridge.
    public const float CliffNavHalfWidth = 1.48f; // NavGrid blocking margin (> sqrt(2)m) to prevent diagonal leaks & body snagging.
    public const int ChunkGridN = 33;
    public const float ChunkSizeM = 64.0f;
    public const float InvChunkSizeM = 1.0f / ChunkSizeM;

    public sealed class ChunkData
    {
        internal long Key;
        public float OriginX;
        public float OriginY;
        public byte[] RoadMask;
        public float[] HeightGrid;
        public float[] WaterDepthGrid;
        public Vector2[] WaterFlowGrid;
    }

    public bool IsFlat = true;
    public bool IsInfiniteStream = false;
    public bool RiverFrozen = false;
    public float EnvSpeedMult = 1.0f;
    public int SyncedVersion = -1;

    // FIXED_GRID buffers
    public float OriginX;
    public float OriginY;
    public float CellSize = 2.0f;
    public float InvCellSize = 0.5f;
    public int Width;
    public int Height;
    public float[] HeightGrid = Array.Empty<float>();
    public float[] WaterDepthGrid = Array.Empty<float>();
    public Vector2[] WaterFlowGrid = Array.Empty<Vector2>();

    // INFINITE_STREAM chunk dictionary (read-only during Parallel.For!)
    private readonly Dictionary<long, ChunkData> _chunks = new();
    // Most steering samples hit one of a handful of nearby 64 m chunks.
    // Only the publisher writes this table. Reads by parallel jobs are immutable.
    private readonly ChunkData[] _near = new ChunkData[16 * 16];
    private static int Slot(int x, int y) => (x & 15) | ((y & 15) << 4);
    private void ClearChunks()
    {
        Array.Clear(_near);
        _chunks.Clear();
    }
    private readonly HashSet<long> _requiredChunks = new();
    private readonly List<long> _evictedChunks = new();

    public int ChunkCount => _chunks.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ChunkKey(int cx, int cy) => ((long)cx << 32) | (uint)cy;

    public struct BridgeData
    {
        public float CenterX, CenterY;
        public float HalfLength, HalfWidth;
        public float AxisX, AxisY;
        public float NormX, NormY;
        public float DeckHeight;
        public float ArchHeight;
    }

    public BridgeData[] Bridges = Array.Empty<BridgeData>();
    public int SyncedBridgeVersion = -1;

    public void SetBridges(int version, BridgeData[] bridges)
    {
        SyncedBridgeVersion = version;
        Bridges = bridges ?? Array.Empty<BridgeData>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySampleBridge(float x, float y, out float deckY)
    {
        var arr = Bridges;
        for (int i = 0; i < arr.Length; i++)
        {
            ref readonly var b = ref arr[i];
            float dx = x - b.CenterX;
            float dy = y - b.CenterY;
            float along = dx * b.AxisX + dy * b.AxisY;
            if (MathF.Abs(along) > b.HalfLength) continue;
            float across = dx * b.NormX + dy * b.NormY;
            if (MathF.Abs(across) > b.HalfWidth) continue;
            float u = along / MathF.Max(1.0f, b.HalfLength);
            deckY = b.DeckHeight + b.ArchHeight * MathF.Max(0.0f, 1.0f - u * u);
            return true;
        }
        deckY = 0.0f;
        return false;
    }

    public const float BridgeParapetInset = 0.82f;

    /// <summary>
    /// Classifies bridge geometry for both physical collision and NavGrid routing:
    /// - Parapet walls &amp; corner bollards block side clipping;
    /// - Clear center deck lane has low cost (0.60) rising toward edges (1.85);
    /// - Bridge-mouth approach funnel guides A*/FlowField to curve smoothly into the center before entering!
    /// Returns: 0 = not near bridge, 1 = clear bridge deck, 2 = solid parapet/corner bollard, 3 = mouth approach zone.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SampleBridgeNav(float x, float y, out float deckY, out float costMult, out float pushX, out float pushY)
    {
        deckY = 0.0f;
        costMult = 1.0f;
        pushX = 0.0f;
        pushY = 0.0f;
        var arr = Bridges;
        for (int i = 0; i < arr.Length; i++)
        {
            ref readonly var b = ref arr[i];
            float dx = x - b.CenterX;
            float dy = y - b.CenterY;
            float along = dx * b.AxisX + dy * b.AxisY;
            float absAlong = MathF.Abs(along);
            if (absAlong > b.HalfLength + 6.5f) continue;

            float across = dx * b.NormX + dy * b.NormY;
            float absAcross = MathF.Abs(across);
            if (absAcross > b.HalfWidth + 3.6f) continue;

            float clearHalfW = MathF.Max(1.6f, b.HalfWidth - BridgeParapetInset);
            float signAcross = across >= 0.0f ? 1.0f : -1.0f;

            // 1. Solid side parapets + 4 bridge-end stone corner bollards
            if (absAlong <= b.HalfLength + 0.95f && absAcross >= clearHalfW && absAcross <= b.HalfWidth + 0.90f)
            {
                // Push inward if inside bridge span, or smoothly toward the centerline approach if near the corner!
                if (absAlong <= b.HalfLength - 0.45f)
                {
                    float dir = absAcross < b.HalfWidth ? -signAcross : signAcross;
                    pushX = b.NormX * dir;
                    pushY = b.NormY * dir;
                }
                else
                {
                    float endSign = along >= 0.0f ? 1.0f : -1.0f;
                    float px = b.AxisX * endSign * 0.65f - b.NormX * signAcross * 0.76f;
                    float py = b.AxisY * endSign * 0.65f - b.NormY * signAcross * 0.76f;
                    float inv = 1.0f / MathF.Sqrt(px * px + py * py);
                    pushX = px * inv;
                    pushY = py * inv;
                }
                return 2;
            }

            // 2. Clear drivable bridge deck with strong centerline preference
            if (absAlong <= b.HalfLength && absAcross < clearHalfW)
            {
                float u = along / MathF.Max(1.0f, b.HalfLength);
                deckY = b.DeckHeight + b.ArchHeight * MathF.Max(0.0f, 1.0f - u * u);
                float edgeT = Math.Clamp((absAcross - 1.2f) / MathF.Max(0.5f, clearHalfW - 1.2f), 0.0f, 1.0f);
                costMult = 0.60f + edgeT * edgeT * 1.35f;
                return 1;
            }

            // 3. Bridge mouth approach funnel: invite centerline entry & heavily penalize corner cutting!
            if (absAlong > b.HalfLength - 0.45f && absAlong <= b.HalfLength + 6.5f)
            {
                if (absAcross <= clearHalfW - 0.5f)
                    costMult = 0.72f;
                else if (absAcross >= clearHalfW - 0.35f && absAcross <= b.HalfWidth + 3.4f)
                    costMult = 6.2f;
                else
                    continue;
                return 3;
            }
        }
        return 0;
    }

    public void Clear()
    {
        IsFlat = true;
        IsInfiniteStream = false;
        SyncedVersion = -1;
        SyncedBridgeVersion = -1;
        Bridges = Array.Empty<BridgeData>();
        ClearChunks();
    }

    public void SetFixedGrid(
        int version,
        bool isFlat,
        float originX,
        float originY,
        float cellSize,
        int width,
        int height,
        float[] heightGrid,
        float[] waterDepthGrid,
        Vector2[] waterFlowGrid)
    {
        SyncedVersion = version;
        IsFlat = isFlat;
        IsInfiniteStream = false;
        OriginX = originX;
        OriginY = originY;
        CellSize = cellSize;
        InvCellSize = 1.0f / MathF.Max(0.001f, cellSize);
        Width = width;
        Height = height;
        HeightGrid = heightGrid;
        WaterDepthGrid = waterDepthGrid;
        WaterFlowGrid = waterFlowGrid;
        ClearChunks();
    }

    public void SetInfiniteMode(int version, bool isFlat)
    {
        if (!IsInfiniteStream || SyncedVersion != version)
        {
            ClearChunks();
        }
        SyncedVersion = version;
        IsFlat = isFlat;
        IsInfiniteStream = true;
    }

    public bool HasChunk(int cx, int cy) => _chunks.ContainsKey(ChunkKey(cx, cy));

    public void RetainChunks(int[] coordinates)
    {
        _requiredChunks.Clear();
        for (int i = 0; i < coordinates.Length; i += 2)
            _requiredChunks.Add(ChunkKey(coordinates[i], coordinates[i + 1]));

        EvictOutsideRequired();
    }

    internal void RetainChunks(HashSet<Vector2I> coordinates)
    {
        _requiredChunks.Clear();
        foreach (var c in coordinates) _requiredChunks.Add(ChunkKey(c.X, c.Y));
        EvictOutsideRequired();
    }

    private void EvictOutsideRequired()
    {
        _evictedChunks.Clear();
        foreach (long key in _chunks.Keys)
        {
            if (!_requiredChunks.Contains(key))
                _evictedChunks.Add(key);
        }
        foreach (long key in _evictedChunks)
        {
            _chunks.Remove(key);
            int slot = Slot((int)(key >> 32), (int)key);
            if (_near[slot]?.Key == key) _near[slot] = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetChunkByCoords(int cx, int cy, out ChunkData chunk)
    {
        long key = ChunkKey(cx, cy);
        chunk = _near[Slot(cx, cy)];
        if (chunk != null && chunk.Key == key) return true;
        return _chunks.TryGetValue(key, out chunk);
    }

    // Same coverage threshold and speed as TerrainField.road_speed.
    public float RoadSpeed(float x, float y)
    {
        if (!IsInfiniteStream || !TryGetChunkByCoords((int)MathF.Floor(x * InvChunkSizeM),
            (int)MathF.Floor(y * InvChunkSizeM), out var chunk) || chunk.RoadMask == null)
            return 1f;
        int u = (int)((x - chunk.OriginX) * 2f) + 1;
        int v = (int)((y - chunk.OriginY) * 2f) + 1;
        return chunk.RoadMask[v * 130 + u] >= 128 ? 1.2f : 1f;
    }

    public void PutChunk(
        int cx,
        int cy,
        float originX,
        float originY,
        float[] heightGrid,
        float[] waterDepthGrid,
        Vector2[] waterFlowGrid)
    {
        long key = ChunkKey(cx, cy);
        _near[Slot(cx, cy)] = _chunks[key] = new ChunkData
        {
            Key = key,
            OriginX = originX,
            OriginY = originY,
            HeightGrid = heightGrid,
            WaterDepthGrid = waterDepthGrid,
            WaterFlowGrid = waterFlowGrid
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetChunk(float x, float y, out ChunkData chunk)
    {
        int cx = (int)MathF.Floor(x * InvChunkSizeM);
        int cy = (int)MathF.Floor(y * InvChunkSizeM);
        return TryGetChunkByCoords(cx, cy, out chunk);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float GetHeight(float x, float y)
    {
        if (IsFlat) return 0.0f;
        if (IsInfiniteStream)
        {
            if (!TryGetChunk(x, y, out var ch)) return 0.0f;
            float fx = Math.Clamp((x - ch.OriginX) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((y - ch.OriginY) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * ChunkGridN;
            int r1 = (y0 + 1) * ChunkGridN;
            float[] hg = ch.HeightGrid;
            float hx0 = hg[r0 + x0] + (hg[r0 + x0 + 1] - hg[r0 + x0]) * tx;
            float hx1 = hg[r1 + x0] + (hg[r1 + x0 + 1] - hg[r1 + x0]) * tx;
            return hx0 + (hx1 - hx0) * ty;
        }
        else
        {
            float fx = Math.Clamp((x - OriginX) * InvCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((y - OriginY) * InvCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * Width;
            int r1 = (y0 + 1) * Width;
            float hx0 = HeightGrid[r0 + x0] + (HeightGrid[r0 + x0 + 1] - HeightGrid[r0 + x0]) * tx;
            float hx1 = HeightGrid[r1 + x0] + (HeightGrid[r1 + x0 + 1] - HeightGrid[r1 + x0]) * tx;
            return hx0 + (hx1 - hx0) * ty;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void GetGradient(float x, float y, out float gx, out float gy)
    {
        if (IsFlat) { gx = 0f; gy = 0f; return; }
        if (IsInfiniteStream)
        {
            if (!TryGetChunk(x, y, out var ch)) { gx = 0f; gy = 0f; return; }
            float fx = Math.Clamp((x - ch.OriginX) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((y - ch.OriginY) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * ChunkGridN;
            int r1 = (y0 + 1) * ChunkGridN;
            float[] hg = ch.HeightGrid;
            float h00 = hg[r0 + x0];
            float h10 = hg[r0 + x0 + 1];
            float h01 = hg[r1 + x0];
            float h11 = hg[r1 + x0 + 1];
            gx = ((h10 - h00) * (1.0f - ty) + (h11 - h01) * ty) * 0.5f;
            gy = ((h01 - h00) * (1.0f - tx) + (h11 - h10) * tx) * 0.5f;
        }
        else
        {
            float fx = Math.Clamp((x - OriginX) * InvCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((y - OriginY) * InvCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * Width;
            int r1 = (y0 + 1) * Width;
            float h00 = HeightGrid[r0 + x0];
            float h10 = HeightGrid[r0 + x0 + 1];
            float h01 = HeightGrid[r1 + x0];
            float h11 = HeightGrid[r1 + x0 + 1];
            gx = ((h10 - h00) * (1.0f - ty) + (h11 - h01) * ty) * InvCellSize;
            gy = ((h01 - h00) * (1.0f - tx) + (h11 - h10) * tx) * InvCellSize;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float GetWaterDepth(float x, float y)
    {
        if (IsFlat) return 0.0f;
        if (IsInfiniteStream)
        {
            if (!TryGetChunk(x, y, out var ch)) return 0.0f;
            float fx = Math.Clamp((x - ch.OriginX) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((y - ch.OriginY) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * ChunkGridN;
            int r1 = (y0 + 1) * ChunkGridN;
            float[] wg = ch.WaterDepthGrid;
            float dx0 = wg[r0 + x0] + (wg[r0 + x0 + 1] - wg[r0 + x0]) * tx;
            float dx1 = wg[r1 + x0] + (wg[r1 + x0 + 1] - wg[r1 + x0]) * tx;
            return dx0 + (dx1 - dx0) * ty;
        }
        else
        {
            float fx = Math.Clamp((x - OriginX) * InvCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((y - OriginY) * InvCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * Width;
            int r1 = (y0 + 1) * Width;
            float dx0 = WaterDepthGrid[r0 + x0] + (WaterDepthGrid[r0 + x0 + 1] - WaterDepthGrid[r0 + x0]) * tx;
            float dx1 = WaterDepthGrid[r1 + x0] + (WaterDepthGrid[r1 + x0 + 1] - WaterDepthGrid[r1 + x0]) * tx;
            return dx0 + (dx1 - dx0) * ty;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void GetWaterFlow(float x, float y, out float flowX, out float flowY)
    {
        if (IsFlat) { flowX = 0f; flowY = 0f; return; }
        if (IsInfiniteStream)
        {
            if (!TryGetChunk(x, y, out var ch)) { flowX = 0f; flowY = 0f; return; }
            float fx = Math.Clamp((x - ch.OriginX) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((y - ch.OriginY) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * ChunkGridN;
            int r1 = (y0 + 1) * ChunkGridN;
            Vector2[] fg = ch.WaterFlowGrid;
            Vector2 ux0 = fg[r0 + x0].Lerp(fg[r0 + x0 + 1], tx);
            Vector2 ux1 = fg[r1 + x0].Lerp(fg[r1 + x0 + 1], tx);
            Vector2 u = ux0.Lerp(ux1, ty);
            flowX = u.X;
            flowY = u.Y;
        }
        else
        {
            float fx = Math.Clamp((x - OriginX) * InvCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((y - OriginY) * InvCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0;
            float ty = fy - y0;
            int r0 = y0 * Width;
            int r1 = (y0 + 1) * Width;
            Vector2 ux0 = WaterFlowGrid[r0 + x0].Lerp(WaterFlowGrid[r0 + x0 + 1], tx);
            Vector2 ux1 = WaterFlowGrid[r1 + x0].Lerp(WaterFlowGrid[r1 + x0 + 1], tx);
            Vector2 u = ux0.Lerp(ux1, ty);
            flowX = u.X;
            flowY = u.Y;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsShallowWater(float x, float y)
    {
        if (IsFlat) return false;
        float d = GetWaterDepth(x, y);
        return d > ShallowWaterMin && d <= DeepWaterDepth;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySampleCliffLine(float x, float y, out float across, out float ux, out float uy, float minSlopeSq = CliffGradientSq)
    {
        across = 0f;
        ux = 0f;
        uy = 0f;
        if (IsFlat || GetWaterDepth(x, y) > ShallowWaterMin) return false;
        GetGradient(x, y, out float gx, out float gy);
        float slopeSq = gx * gx + gy * gy;
        if (slopeSq <= minSlopeSq) return false;
        float slope = MathF.Sqrt(slopeSq);
        float invSlope = 1.0f / slope;
        ux = gx * invSlope;
        uy = gy * invSlope;
        // True sheer planar chiseled cliff walls (> ~48°, slope >= 1.10) are solid impassable rock collision faces!
        if (slopeSq >= 1.10f * 1.10f)
        {
            across = 0.0f;
            return true;
        }
        GetGradient(x + ux * CliffLineReach, y + uy * CliffLineReach, out float gax, out float gay);
        GetGradient(x - ux * CliffLineReach, y - uy * CliffLineReach, out float gbx, out float gby);
        float above = gax * ux + gay * uy;
        float below = gbx * ux + gby * uy;
        float bend = 2.0f * slope - above - below;
        if (bend <= 0.12f || MathF.Min(above, below) <= -0.45f)
            return false;
        across = 0.5f * CliffLineReach * (below - above) / bend;
        // When probing with a wider NavGrid clearance band, verify the projected line peak itself exceeds CliffGradient.
        if (slopeSq <= CliffGradientSq)
        {
            GetGradient(x - ux * across, y - uy * across, out float px, out float py);
            if (px * px + py * py <= CliffGradientSq)
                return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCliffLine(float x, float y, float halfWidth = CliffLineHalfWidth)
    {
        float minSlopeSq = halfWidth > CliffLineHalfWidth ? (0.52f * 0.52f) : CliffGradientSq;
        return TrySampleCliffLine(x, y, out float across, out _, out _, minSlopeSq)
            && MathF.Abs(across) <= halfWidth;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsPassable(float x, float y)
    {
        if (IsFlat) return true;
        // Bridges span safely across deep rivers, while solid side parapets & corner bollards prevent side/corner clipping!
        int bNav = SampleBridgeNav(x, y, out _, out _, out _, out _);
        if (bNav == 2) return false;
        if (bNav == 1) return true;
        // Deep rivers block passage unless frozen in winter -> armies must contest bridges & shallow fords!
        if (!RiverFrozen && GetWaterDepth(x, y) > DeepWaterDepth) return false;
        return !IsCliffLine(x, y, CliffLineHalfWidth);
    }

    public bool IsResidentAt(float x, float y) => !IsInfiniteStream || TryGetChunk(x, y, out _);

    public bool IsGroundSegmentPassable(float ax, float ay, float bx, float by, bool requireStart = true)
    {
        if (IsFlat) return true;
        if (!IsResidentAt(ax, ay) || !IsResidentAt(bx, by)
            || (requireStart && !IsPassable(ax, ay)) || !IsPassable(bx, by))
            return false;

        // The gradient is affine within a height cell. Test the two sides of each seam,
        // where the gradient can change abruptly between otherwise passable endpoints.
        float cell = IsInfiniteStream ? 2.0f : CellSize;
        return AreSeamsPassable(ax, ay, bx, by, IsInfiniteStream ? 0f : OriginX, cell, true)
            && AreSeamsPassable(ax, ay, bx, by, IsInfiniteStream ? 0f : OriginY, cell, false);
    }

    private bool AreSeamsPassable(float ax, float ay, float bx, float by, float origin, float cell, bool alongX)
    {
        double a = alongX ? ax : ay;
        double b = alongX ? bx : by;
        if (a == b) return true;
        int first = (int)Math.Ceiling((Math.Min(a, b) - origin) / cell);
        int last = (int)Math.Floor((Math.Max(a, b) - origin) / cell);
        if (!IsInfiniteStream)
        {
            first = Math.Max(1, first);
            last = Math.Min((alongX ? Width : Height) - 2, last);
        }
        for (int i = first; i <= last; i++)
        {
            float edge = origin + i * cell;
            double t = (edge - a) / (b - a);
            float across = alongX ? (float)(ay + (by - ay) * t) : (float)(ax + (bx - ax) * t);
            float low = MathF.BitDecrement(edge);
            float high = MathF.BitIncrement(edge);
            // A sample at zero needs a finite nudge to survive conversion to a cell coordinate.
            low = MathF.Min(low, edge - 0.001f);
            high = MathF.Max(high, edge + 0.001f);
            if (t > 0.0 && !(alongX ? IsPassable(b > a ? low : high, across) : IsPassable(across, b > a ? low : high))) return false;
            if (t < 1.0 && !(alongX ? IsPassable(b > a ? high : low, across) : IsPassable(across, b > a ? high : low))) return false;
        }
        return true;
    }

    public void GetImpassableNormal(float x, float y, out float nx, out float ny)
    {
        if (IsFlat) { nx = 0f; ny = 0f; return; }

        // Push cleanly off bridge side parapets & corner bollards toward the bridge centerline/mouth!
        if (SampleBridgeNav(x, y, out _, out _, out float bpx, out float bpy) == 2)
        {
            nx = bpx;
            ny = bpy;
            return;
        }

        // Push smoothly back toward shallow bank if touching an unfrozen deep river channel
        if (!RiverFrozen && GetWaterDepth(x, y) > DeepWaterDepth)
        {
            float wDx = GetWaterDepth(x + 1.5f, y) - GetWaterDepth(x - 1.5f, y);
            float wDy = GetWaterDepth(x, y + 1.5f) - GetWaterDepth(x, y - 1.5f);
            float wSq = wDx * wDx + wDy * wDy;
            if (wSq > 0.0001f)
            {
                float invW = -1.0f / MathF.Sqrt(wSq);
                nx = wDx * invW;
                ny = wDy * invW;
                return;
            }
        }

        // On a thin cliff line, push strictly outward toward whichever side of the line (uphill vs downhill)
        // the point lies on (across > 0 is uphill, across <= 0 is downhill).
        if (TrySampleCliffLine(x, y, out float across, out float ux, out float uy, 0.45f * 0.45f))
        {
            if (across > 0.0f) { nx = ux; ny = uy; }
            else { nx = -ux; ny = -uy; }
            return;
        }

        GetGradient(x, y, out float gx, out float gy);
        float gLenSq = gx * gx + gy * gy;
        if (gLenSq > 0.0001f)
        {
            float inv = -1.0f / MathF.Sqrt(gLenSq);
            float dx = gx * inv;
            float dy = gy * inv;
            bool downOk = IsPassable(x + dx * 1.5f, y + dy * 1.5f);
            bool upOk = IsPassable(x - dx * 1.5f, y - dy * 1.5f);
            if (upOk && !downOk)
            {
                nx = -dx;
                ny = -dy;
            }
            else
            {
                nx = dx;
                ny = dy;
            }
            return;
        }

        ReadOnlySpan<float> rings = stackalloc float[] { 1.5f, 3.0f, 6.0f };
        for (int ri = 0; ri < rings.Length; ri++)
        {
            float r = rings[ri];
            for (int k = 0; k < 8; k++)
            {
                float ang = k * (MathF.Tau / 8.0f);
                float cx = MathF.Cos(ang);
                float cy = MathF.Sin(ang);
                if (IsPassable(x + cx * r, y + cy * r))
                {
                    nx = cx;
                    ny = cy;
                    return;
                }
            }
        }
        nx = -1.0f;
        ny = 0.0f;
    }
}
