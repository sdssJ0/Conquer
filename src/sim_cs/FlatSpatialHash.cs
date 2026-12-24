using System;
using System.Runtime.CompilerServices;

namespace Conquerer.Sim;

/// <summary>
/// Zero-allocation flat-array Spatial Hash Grid (4096 buckets + SoA positions/faction/alive).
/// After Rebuild() on the main thread, all Query* methods are 100% thread-safe and lock-free
/// for Parallel.For workers using stackalloc Span&lt;int&gt; buffers.
/// </summary>
public sealed class FlatSpatialHash
{
    public const float DefaultCellSize = 3.0f;
    private const int HashSize = 4096;
    private const int HashMask = HashSize - 1;

    private readonly float _cellSize;
    private readonly float _invCellSize;

    private readonly int[] _cellHead = new int[HashSize];
    private int[] _next = Array.Empty<int>();
    private int[] _cellCx = Array.Empty<int>();
    private int[] _cellCy = Array.Empty<int>();

    public float[] PosX = Array.Empty<float>();
    public float[] PosY = Array.Empty<float>();
    public byte[] AliveMask = Array.Empty<byte>();
    public byte[] Faction = Array.Empty<byte>();
    // Bitmask per faction (0..7): bit k set => faction f is hostile to faction k.
    public byte[] HostileMask = CreateDefaultHostileMask();
    public int Count { get; private set; }

    private static byte[] CreateDefaultHostileMask()
    {
        var m = new byte[8];
        for (int f = 0; f < 8; f++) m[f] = (byte)(0xFF & ~(1 << f));
        return m;
    }

    public void SetHostileMask(byte[] mask)
    {
        if (mask == null || mask.Length < 8) return;
        for (int i = 0; i < 8; i++) HostileMask[i] = mask[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsHostile(byte attackerFaction, byte targetFaction) =>
        (HostileMask[attackerFaction & 7] & (1 << (targetFaction & 7))) != 0;

    public FlatSpatialHash(float cellSize = DefaultCellSize)
    {
        _cellSize = MathF.Max(0.5f, cellSize);
        _invCellSize = 1.0f / _cellSize;
        Array.Fill(_cellHead, -1);
    }

    public void Clear()
    {
        Count = 0;
        Array.Fill(_cellHead, -1);
    }

    public void Invalidate(int id)
    {
        if ((uint)id < (uint)Count) AliveMask[id] = 0;
    }

    public void EnsureCapacity(int n)
    {
        if (_next.Length >= n) return;
        int cap = Math.Max(n, Math.Max(64, _next.Length * 2));
        _next = new int[cap];
        _cellCx = new int[cap];
        _cellCy = new int[cap];
        PosX = new float[cap];
        PosY = new float[cap];
        AliveMask = new byte[cap];
        Faction = new byte[cap];
    }

    /// <summary>
    /// Rebuilds the spatial hash in O(N) directly from SoA arrays (zero allocations).
    /// Only living soldiers whose squad is sim_active are inserted.
    /// </summary>
    public void Rebuild(
        int n,
        float[] posX,
        float[] posY,
        byte[] alive,
        byte[] faction,
        int[] squadId,
        byte[] squadSimActive,
        bool checkSimActive)
    {
        Array.Fill(_cellHead, -1);
        Count = n;
        if (n <= 0) return;

        EnsureCapacity(n);
        float inv = _invCellSize;
        int sqLen = squadSimActive.Length;

        for (int i = 0; i < n; i++)
        {
            if (alive[i] == 0)
            {
                AliveMask[i] = 0;
                continue;
            }
            if (checkSimActive)
            {
                int sid = squadId[i];
                if ((uint)sid < (uint)sqLen && squadSimActive[sid] == 0)
                {
                    AliveMask[i] = 0;
                    continue;
                }
            }

            AliveMask[i] = 1;
            Faction[i] = faction[i];
            float px = posX[i];
            float py = posY[i];
            PosX[i] = px;
            PosY[i] = py;

            int cx = (int)MathF.Floor(px * inv);
            int cy = (int)MathF.Floor(py * inv);
            _cellCx[i] = cx;
            _cellCy[i] = cy;

            int h = ((cx * 73856093) ^ (cy * 19349663)) & HashMask;
            _next[i] = _cellHead[h];
            _cellHead[h] = i;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int QueryRadius(float px, float py, float radius, Span<int> dst, int maxResults)
    {
        if (Count == 0) return 0;
        float inv = _invCellSize;
        int minCx = (int)MathF.Floor((px - radius) * inv);
        int maxCx = (int)MathF.Floor((px + radius) * inv);
        int minCy = (int)MathF.Floor((py - radius) * inv);
        int maxCy = (int)MathF.Floor((py + radius) * inv);
        float rSq = radius * radius;
        int cap = maxResults > 0 ? Math.Min(maxResults, dst.Length) : dst.Length;
        int count = 0;

        for (int cy = minCy; cy <= maxCy; cy++)
        {
            int cyH = cy * 19349663;
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                int h = ((cx * 73856093) ^ cyH) & HashMask;
                int idx = _cellHead[h];
                while (idx != -1)
                {
                    if (_cellCx[idx] == cx && _cellCy[idx] == cy && AliveMask[idx] != 0)
                    {
                        float dx = PosX[idx] - px;
                        float dy = PosY[idx] - py;
                        if (dx * dx + dy * dy <= rSq)
                        {
                            dst[count++] = idx;
                            if (count >= cap) return count;
                        }
                    }
                    idx = _next[idx];
                }
            }
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int QueryEnemies(float px, float py, float radius, byte myFaction, Span<int> dst, int maxResults)
    {
        if (Count == 0) return 0;
        float inv = _invCellSize;
        int minCx = (int)MathF.Floor((px - radius) * inv);
        int maxCx = (int)MathF.Floor((px + radius) * inv);
        int minCy = (int)MathF.Floor((py - radius) * inv);
        int maxCy = (int)MathF.Floor((py + radius) * inv);
        float rSq = radius * radius;
        int cap = maxResults > 0 ? Math.Min(maxResults, dst.Length) : dst.Length;
        int count = 0;
        byte myMask = HostileMask[myFaction & 7];

        for (int cy = minCy; cy <= maxCy; cy++)
        {
            int cyH = cy * 19349663;
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                int h = ((cx * 73856093) ^ cyH) & HashMask;
                int idx = _cellHead[h];
                while (idx != -1)
                {
                    if ((myMask & (1 << (Faction[idx] & 7))) != 0 && AliveMask[idx] != 0 && _cellCx[idx] == cx && _cellCy[idx] == cy)
                    {
                        float dx = PosX[idx] - px;
                        float dy = PosY[idx] - py;
                        if (dx * dx + dy * dy <= rSq)
                        {
                            dst[count++] = idx;
                            if (count >= cap) return count;
                        }
                    }
                    idx = _next[idx];
                }
            }
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasEnemyWithin(
        float px,
        float py,
        float radius,
        byte myFaction,
        bool checkHeight,
        float myEffH,
        float[] effH,
        float maxHeightDiff,
        VisionKernelCs sight = null)
    {
        if (Count == 0) return false;
        float inv = _invCellSize;
        int minCx = (int)MathF.Floor((px - radius) * inv);
        int maxCx = (int)MathF.Floor((px + radius) * inv);
        int minCy = (int)MathF.Floor((py - radius) * inv);
        int maxCy = (int)MathF.Floor((py + radius) * inv);
        float rSq = radius * radius;
        byte myMask = HostileMask[myFaction & 7];

        for (int cy = minCy; cy <= maxCy; cy++)
        {
            int cyH = cy * 19349663;
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                int h = ((cx * 73856093) ^ cyH) & HashMask;
                int idx = _cellHead[h];
                while (idx != -1)
                {
                    if ((myMask & (1 << (Faction[idx] & 7))) != 0 && AliveMask[idx] != 0 && _cellCx[idx] == cx && _cellCy[idx] == cy)
                    {
                        float dx = PosX[idx] - px;
                        float dy = PosY[idx] - py;
                        // A blocked candidate must still advance to the next bucket entry.
                        if (dx * dx + dy * dy <= rSq &&
                            (!checkHeight || MathF.Abs(myEffH - effH[idx]) <= maxHeightDiff) &&
                            (sight == null || sight.CloseSightClear(px, py, PosX[idx], PosY[idx])))
                            return true;
                    }
                    idx = _next[idx];
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Uncapped, zero-allocation native C# enemy engagement scanner.
    /// Guarantees the TRUE closest aware enemy and closest frontal enemy are always found,
    /// even when 50+ enemies stand inside the 6.0 m detection radius (no top-left cell truncation!).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void FindEngagementTargets(
        float px,
        float py,
        float radius,
        byte myFaction,
        float myFwdX,
        float myFwdY,
        float visionArcDot,
        float rearContactSq,
        float frontCheckRangeSq,
        bool checkHeight,
        float myEffH,
        float[] effH,
        float maxHeightDiff,
        int focus, int[] squadIndices, SteeringKernelCs.SquadState[] squads,
        out int nearestEnemyId,
        out float nearestEnemyDistSq,
        out int frontEnemyId,
        out float frontEnemyDistSq)
    {
        nearestEnemyId = -1;
        nearestEnemyDistSq = float.PositiveInfinity;
        frontEnemyId = -1;
        frontEnemyDistSq = float.PositiveInfinity;
        if (Count == 0) return;

        float inv = _invCellSize;
        int minCx = (int)MathF.Floor((px - radius) * inv);
        int maxCx = (int)MathF.Floor((px + radius) * inv);
        int minCy = (int)MathF.Floor((py - radius) * inv);
        int maxCy = (int)MathF.Floor((py + radius) * inv);
        float rSq = radius * radius;
        byte myMask = HostileMask[myFaction & 7];

        for (int cy = minCy; cy <= maxCy; cy++)
        {
            int cyH = cy * 19349663;
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                int h = ((cx * 73856093) ^ cyH) & HashMask;
                int idx = _cellHead[h];
                while (idx != -1)
                {
                    if ((myMask & (1 << (Faction[idx] & 7))) != 0 && AliveMask[idx] != 0 && _cellCx[idx] == cx && _cellCy[idx] == cy)
                    {
                        float edx = PosX[idx] - px;
                        float edy = PosY[idx] - py;
                        float distSq = edx * edx + edy * edy;
                        int other = squadIndices[idx];
                        if (distSq <= rSq && (focus < 0 || ((uint)other < (uint)squads.Length && squads[other].Id == focus)))
                        {
                            if (!checkHeight || MathF.Abs(myEffH - effH[idx]) <= maxHeightDiff)
                            {
                                float dotFwd = 1.0f;
                                if (distSq > 0.00001f)
                                {
                                    float invEd = 1.0f / MathF.Sqrt(distSq);
                                    dotFwd = (edx * invEd) * myFwdX + (edy * invEd) * myFwdY;
                                }
                                if ((dotFwd >= visionArcDot || distSq <= rearContactSq) && distSq < nearestEnemyDistSq)
                                {
                                    nearestEnemyDistSq = distSq;
                                    nearestEnemyId = idx;
                                }
                                if (distSq <= frontCheckRangeSq && dotFwd > 0.2f && distSq < frontEnemyDistSq)
                                {
                                    frontEnemyDistSq = distSq;
                                    frontEnemyId = idx;
                                }
                            }
                        }
                    }
                    idx = _next[idx];
                }
            }
        }
    }
}
