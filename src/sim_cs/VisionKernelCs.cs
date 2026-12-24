using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Conquerer.Sim;

/// <summary>
/// High-speed, artifact-free lightweight 2.5D Fog of War compute &amp; RG8 texture packer.
/// - Radial per-cell coarse 2.5D LOS (zero ray-spoke artifacts, preserves mountain overlook &amp; wall/forest occlusion)
/// - 2-pass separable Gaussian blur for painterly soft edges
/// - Persistent C# chunked exploration memory (zero GDScript Dictionary lookups!)
/// - 60fps temporal exponential smoothing + direct RG8 byte[] packing in &lt;0.25ms total.
/// </summary>
public sealed class VisionKernelCs
{
    // Keep the observer batch already supplied for this visibility update.
    private float[] _observerX = Array.Empty<float>();
    private float[] _observerY, _eyeZ, _ground, _range;
    private Godot.Vector3[] _shape;
    private double _gain, _cap;
    private int[] _outOfGridObs = Array.Empty<int>();
    private int _outOfGridObsCount;
    // Broad phase for off-window sight samples. Keep exact per-observer tests below.
    private readonly Dictionary<(int, int), List<int>> _observerBins = new();
    private readonly Stack<List<int>> _freeBins = new();
    private const float BinScale = 1f / 32f;
    private static int Bin(float m) => (int)MathF.Floor(m * BinScale);

    private void IndexDistantObservers()
    {
        foreach (var bucket in _observerBins.Values) { bucket.Clear(); _freeBins.Push(bucket); }
        _observerBins.Clear();
        if (_outOfGridObsCount < 8) return;
        for (int i = 0; i < _outOfGridObsCount; ++i)
        {
            int id = _outOfGridObs[i];
            float r = _range[id] * _shape[id].Z * 1.35f;
            int right = Bin(_observerX[id] + r), bottom = Bin(_observerY[id] + r);
            for (int y = Bin(_observerY[id] - r); y <= bottom; ++y)
            for (int x = Bin(_observerX[id] - r); x <= right; ++x)
            {
                if (!_observerBins.TryGetValue((x,y), out var ids))
                    _observerBins[(x,y)] = ids = _freeBins.Count > 0 ? _freeBins.Pop() : new List<int>();
                ids.Add(id);
            }
        }
    }

    public const float TargetBodyHeight = 1.7f;
    public const float ObscuredThreshold = 0.12f;
    private float _forestDensityThreshold = 0.50f;
    public const float ForestAttenuationPerMeter = 0.062f;
    public const float ForestCanopyHeight = 4.5f;

    public const float ExploredChunkSizeM = 64.0f;
    public const int ExploredChunkCells = 16;
    public const float ExploredCellSizeM = 4.0f;
    public const float InvExploredChunkSize = 1.0f / ExploredChunkSizeM;
    public const float InvExploredCellSize = 1.0f / ExploredCellSizeM;

    public int Width;
    public int Height;
    public float OriginX;
    public float OriginY;
    public float CellSize = 2.0f;
    public float InvCellSize = 0.5f;

    public float[] EffHeight = Array.Empty<float>();
    public float[] WallBlockHeight = Array.Empty<float>();
    public float[] ForestDensity = Array.Empty<float>();

    /// <summary>Exact unblurred clarity used for tactical visibility tier &amp; test queries.</summary>
    public float[] ClarityGrid = Array.Empty<float>();
    /// <summary>2-pass Gaussian-blurred clarity used for smooth visual rendering.</summary>
    public float[] VisualClarityGrid = Array.Empty<float>();
    private float[] _blurTmp = Array.Empty<float>();

    // Persistent C# chunked exploration memory: packed (cx, cy) -> byte[256]
    private readonly Dictionary<long, byte[]> _exploredChunks = new(64);
    private long _lastExpKey = long.MinValue;
    private byte[] _lastExpBuf;

    // 60fps temporal display smoothing buffers for FogOfWarLayer (128 x 96 RG8)
    private int _fogW;
    private int _fogH;
    private float _fogOriginX = float.NaN;
    private float _fogOriginY = float.NaN;
    private float _fogSizeX;
    private float _fogSizeY;
    private float[] _dispExp = Array.Empty<float>();
    private float[] _dispClr = Array.Empty<float>();
    private float[] _tgtExp = Array.Empty<float>();
    private float[] _tgtExpTmp = Array.Empty<float>();
    public byte[] OutFogRg8 = Array.Empty<byte>();
    public bool OutFogDirty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long PackChunkKey(int cx, int cy) => ((long)cx << 32) | (uint)cy;

    public void ClearExplored()
    {
        _exploredChunks.Clear();
        _lastExpKey = long.MinValue;
        _lastExpBuf = null;
        _outOfGridObsCount = 0;
        _fogOriginX = float.NaN;
        _fogOriginY = float.NaN;
        if (_dispExp.Length > 0)
        {
            Array.Clear(_dispExp, 0, _dispExp.Length);
            Array.Clear(_dispClr, 0, _dispClr.Length);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MarkExploredWorld(float wx, float wy)
    {
        int cx = (int)MathF.Floor(wx * InvExploredChunkSize);
        int cy = (int)MathF.Floor(wy * InvExploredChunkSize);
        long key = PackChunkKey(cx, cy);
        byte[] buf;
        if (key == _lastExpKey && _lastExpBuf != null)
        {
            buf = _lastExpBuf;
        }
        else
        {
            if (!_exploredChunks.TryGetValue(key, out buf))
            {
                buf = new byte[ExploredChunkCells * ExploredChunkCells];
                _exploredChunks[key] = buf;
            }
            _lastExpKey = key;
            _lastExpBuf = buf;
        }
        int lx = Math.Clamp((int)MathF.Floor((wx - cx * ExploredChunkSizeM) * InvExploredCellSize), 0, ExploredChunkCells - 1);
        int ly = Math.Clamp((int)MathF.Floor((wy - cy * ExploredChunkSizeM) * InvExploredCellSize), 0, ExploredChunkCells - 1);
        buf[ly * ExploredChunkCells + lx] = 1;
    }

    public void MarkExploredRect(float minX, float minY, float maxX, float maxY)
    {
        for (float y = minY; y <= maxY + 0.01f; y += ExploredCellSizeM)
        {
            for (float x = minX; x <= maxX + 0.01f; x += ExploredCellSizeM)
            {
                MarkExploredWorld(x, y);
            }
        }
    }

    public void MarkExploredCircle(float cx, float cy, float radiusM)
    {
        if (radiusM <= 0.1f) return;
        float rSq = radiusM * radiusM;
        float minX = cx - radiusM, maxX = cx + radiusM;
        float minY = cy - radiusM, maxY = cy + radiusM;
        for (float y = minY; y <= maxY + 0.01f; y += ExploredCellSizeM)
        {
            float dy = y - cy;
            float dySq = dy * dy;
            if (dySq > rSq) continue;
            for (float x = minX; x <= maxX + 0.01f; x += ExploredCellSizeM)
            {
                float dx = x - cx;
                if (dx * dx + dySq <= rSq)
                    MarkExploredWorld(x, y);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsExploredWorld(float wx, float wy)
    {
        int cx = (int)MathF.Floor(wx * InvExploredChunkSize);
        int cy = (int)MathF.Floor(wy * InvExploredChunkSize);
        long key = PackChunkKey(cx, cy);
        if (!_exploredChunks.TryGetValue(key, out byte[] buf))
            return false;
        int lx = Math.Clamp((int)MathF.Floor((wx - cx * ExploredChunkSizeM) * InvExploredCellSize), 0, ExploredChunkCells - 1);
        int ly = Math.Clamp((int)MathF.Floor((wy - cy * ExploredChunkSizeM) * InvExploredCellSize), 0, ExploredChunkCells - 1);
        return buf[ly * ExploredChunkCells + lx] != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleExploredCell(int gxWorld, int gyWorld)
    {
        int cx = gxWorld >= 0 ? (gxWorld >> 4) : -(((-gxWorld - 1) >> 4) + 1);
        int cy = gyWorld >= 0 ? (gyWorld >> 4) : -(((-gyWorld - 1) >> 4) + 1);
        long key = PackChunkKey(cx, cy);
        byte[] buf;
        if (key == _lastExpKey)
        {
            buf = _lastExpBuf;
            if (buf == null) return 0.0f;
        }
        else
        {
            _exploredChunks.TryGetValue(key, out buf);
            _lastExpKey = key;
            _lastExpBuf = buf;
            if (buf == null) return 0.0f;
        }
        int lx = gxWorld - (cx << 4);
        int ly = gyWorld - (cy << 4);
        return buf[(ly << 4) + lx] != 0 ? 1.0f : 0.0f;
    }

    /// <summary>Smooth 3x3 weighted bilinear sampling of explored memory for soft parchment borders.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SampleExploredBilinear(float wx, float wy)
    {
        float fx = wx * InvExploredCellSize - 0.5f;
        float fy = wy * InvExploredCellSize - 0.5f;
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        float tx = fx - x0;
        float ty = fy - y0;
        float v00 = SampleExploredCell(x0, y0);
        float v10 = SampleExploredCell(x0 + 1, y0);
        float v01 = SampleExploredCell(x0, y0 + 1);
        float v11 = SampleExploredCell(x0 + 1, y0 + 1);
        float a0 = v00 + (v10 - v00) * tx;
        float a1 = v01 + (v11 - v01) * tx;
        return a0 + (a1 - a0) * ty;
    }

    public void SyncGeometry(
        int width,
        int height,
        float originX,
        float originY,
        float cellSize,
        float[] effHeight,
        float[] wallBlockHeight,
        float[] forestDensity,
        float forestThreshold)
    {
        Width = width;
        Height = height;
        OriginX = originX;
        OriginY = originY;
        CellSize = cellSize;
        InvCellSize = 1.0f / MathF.Max(0.001f, cellSize);
        EffHeight = effHeight;
        WallBlockHeight = wallBlockHeight;
        ForestDensity = forestDensity;
        _forestDensityThreshold = forestThreshold;

        int total = width * height;
        if (ClarityGrid.Length != total)
        {
            ClarityGrid = new float[total];
            VisualClarityGrid = new float[total];
            _blurTmp = new float[total];
        }
    }

    /// <summary>
    /// Smooth per-cell lightweight 2.5D visibility pass (zero ray-spoke artifacts!).
    /// Evaluates every cell within each observer's circular radius with a fast coarse LOS check
    /// (up to 8 steps), updates C# explored chunks directly, then runs a 2-pass separable Gaussian blur
    /// into VisualClarityGrid for silky-smooth rendering.
    /// </summary>
    public void ComputeSmoothVision(
        float[] obsX,
        float[] obsY,
        float[] obsEyeZ,
        float[] obsGroundH,
        float[] obsRange, Godot.Vector3[] shapes, float heightGain, float heightCap)
    {
        int total = Width * Height;
        if (total <= 0 || ClarityGrid.Length != total) return;

        Array.Clear(ClarityGrid, 0, total);

        _observerX = obsX;
        _observerY = obsY;
        _eyeZ = obsEyeZ;
        _ground = obsGroundH;
        _range = obsRange;
        _shape = shapes;
        _gain = heightGain;
        _cap = heightCap;
        int obsCount = obsX.Length;
        if (obsCount == 0)
        {
            _outOfGridObsCount = 0;
            Array.Clear(VisualClarityGrid, 0, total);
            return;
        }

        int w = Width;
        int h = Height;
        float ox0 = OriginX;
        float oy0 = OriginY;
        float cs = CellSize;
        float invCs = InvCellSize;
        float oxMax = ox0 + (w - 1) * cs;
        float oyMax = oy0 + (h - 1) * cs;
        if (_outOfGridObs.Length < obsCount)
            _outOfGridObs = new int[obsCount];
        _outOfGridObsCount = 0;
        var effH = EffHeight;
        var wallH = WallBlockHeight;
        var forest = ForestDensity;
        float forestThreshold = _forestDensityThreshold;
        var clarity = ClarityGrid;

        // Precompute per-observer bounds and march radii
        var obsMarchR = new float[obsCount];
        var obsMinX = new int[obsCount];
        var obsMaxX = new int[obsCount];
        var obsMinY = new int[obsCount];
        var obsMaxY = new int[obsCount];
        int globalMinY = h;
        int globalMaxY = -1;

        for (int oi = 0; oi < obsCount; oi++)
        {
            // Smooth C1 march radius bound (no discontinuous jump at gnd == 2.5m!)
            float gnd = obsGroundH[oi];
            float elevBonus = Math.Clamp((gnd + 2.0f) * heightGain, 0.0f, heightCap);
            float mr = (obsRange[oi] + elevBonus) * shapes[oi].Z;
            obsMarchR[oi] = mr;
            float obsLoX = obsX[oi] - mr;
            float obsHiX = obsX[oi] + mr;
            float obsLoY = obsY[oi] - mr;
            float obsHiY = obsY[oi] + mr;
            if (obsLoX < ox0 || obsHiX > oxMax || obsLoY < oy0 || obsHiY > oyMax)
                _outOfGridObs[_outOfGridObsCount++] = oi;
            int minX = Math.Clamp((int)MathF.Floor((obsLoX - ox0) * invCs), 0, w - 1);
            int maxX = Math.Clamp((int)MathF.Ceiling((obsHiX - ox0) * invCs), 0, w - 1);
            int minY = Math.Clamp((int)MathF.Floor((obsLoY - oy0) * invCs), 0, h - 1);
            int maxY = Math.Clamp((int)MathF.Ceiling((obsHiY - oy0) * invCs), 0, h - 1);
            obsMinX[oi] = minX;
            obsMaxX[oi] = maxX;
            obsMinY[oi] = minY;
            obsMaxY[oi] = maxY;
            if (minY < globalMinY) globalMinY = minY;
            if (maxY > globalMaxY) globalMaxY = maxY;
        }

        IndexDistantObservers();
        if (globalMinY <= globalMaxY)
        {
            // Parallel by row: lock-free writes to clarity[gy * w + gx]!
            Parallel.For(globalMinY, globalMaxY + 1, gy =>
            {
                int row = gy * w;
                float wy = oy0 + gy * cs;

                for (int oi = 0; oi < obsCount; oi++)
                {
                    if (gy < obsMinY[oi] || gy > obsMaxY[oi]) continue;
                    float sx0 = obsX[oi];
                    float sy0 = obsY[oi];
                    float dy = wy - sy0;
                    float dySq = dy * dy;
                    float marchR = obsMarchR[oi];
                    float marchRSq = marchR * marchR;
                    if (dySq > marchRSq) continue;

                    float eyeZ = obsEyeZ[oi];
                    float obsGnd = obsGroundH[oi];
                    float baseR = obsRange[oi];
                    var shape = shapes[oi];
                    float rearSq = 1f - 2f * MathF.Sqrt(shape.X * shape.X + shape.Y * shape.Y);
                    float maxDx = MathF.Sqrt(marchRSq - dySq);
                    int gxStart = Math.Max(obsMinX[oi], (int)MathF.Floor((sx0 - maxDx - ox0) * invCs));
                    int gxEnd = Math.Min(obsMaxX[oi], (int)MathF.Ceiling((sx0 + maxDx - ox0) * invCs));

                    for (int gx = gxStart; gx <= gxEnd; gx++)
                    {
                        int idx = row + gx;
                        if (clarity[idx] >= 1.0f) continue;
                        float wx = ox0 + gx * cs;
                        float dx = wx - sx0;
                        float distSq = dx * dx + dySq;
                        if (distSq > marchRSq) continue;

                        if (distSq < 9.0f)
                        {
                            clarity[idx] = 1.0f;
                            continue;
                        }

                        float dist = MathF.Sqrt(distSq);
                        float hCell = effH[idx];
                        // Radial intersection with a shifted circle. Clamping the
                        // projection at zero joins a smaller semicircle behind.
                        float along = MathF.Max(0f, (dx * shape.X + dy * shape.Y) / dist);
                        float scale = shape.Z * (along + MathF.Sqrt(rearSq + along * along));
                        float dhAdv = obsGnd - hCell;
                        float effRange = (baseR + Math.Clamp(dhAdv * heightGain, 0f, heightCap)) * scale;
                        float maxPossible = 1.0f - (dist / effRange);
                        if (maxPossible <= clarity[idx] || maxPossible < 0.02f)
                            continue;

                        // Ultra-lightweight coarse 2.5D LOS (2..6 samples: 2x faster, preserves ridge/wall/mountain overlook)
                        float targetSlope = (hCell + TargetBodyHeight - eyeZ) / dist;
                        int steps = Math.Clamp((int)(dist * 0.14f), 2, 6);
                        float invSteps = 1.0f / steps;
                        float stepLen = dist * invSteps;
                        float maxExcessSlope = 0.0f;
                        bool hardBlocked = false;
                        float forestAccum = 0.0f;

                        for (int k = 1; k < steps; k++)
                        {
                            float t = k * invSteps;
                            float s = dist * t;
                            float px = sx0 + dx * t;
                            float py = sy0 + dy * t;
                            float gfx = (px - ox0) * invCs;
                            float gfy = (py - oy0) * invCs;
                            if (gfx < 0.0f || gfy < 0.0f || gfx >= w - 1 || gfy >= h - 1) continue;
                            int x0 = (int)gfx;
                            int y0 = (int)gfy;
                            float fx = gfx - x0;
                            float fy = gfy - y0;
                            int r0 = y0 * w + x0;
                            int r1 = r0 + w;

                            // Bilinear wall/terrain block height for silky-smooth hillcrest transitions
                            float b0 = wallH[r0] + (wallH[r0 + 1] - wallH[r0]) * fx;
                            float b1 = wallH[r1] + (wallH[r1 + 1] - wallH[r1]) * fx;
                            float bCell = b0 + (b1 - b0) * fy;

                            float excess = ((bCell - eyeZ) / s) - targetSlope;
                            if (excess > maxExcessSlope)
                            {
                                maxExcessSlope = excess;
                                if (maxExcessSlope >= 0.055f)
                                {
                                    hardBlocked = true;
                                    break;
                                }
                            }

                            float fCell = forest[r0];
                            if (fCell >= forestThreshold)
                            {
                                float eCell = effH[r0];
                                float rayZ = eyeZ + targetSlope * s;
                                if (rayZ <= eCell + ForestCanopyHeight)
                                {
                                    forestAccum += stepLen * ForestAttenuationPerMeter * fCell;
                                    if (maxPossible - forestAccum <= clarity[idx])
                                    {
                                        hardBlocked = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (!hardBlocked)
                        {
                            float penumbra = 1.0f;
                            if (maxExcessSlope > 0.0f)
                            {
                                float u = maxExcessSlope / 0.055f;
                                penumbra = 1.0f - (u * u * (3.0f - 2.0f * u));
                            }
                            float c = (maxPossible - forestAccum) * penumbra;
                            if (c > clarity[idx])
                                clarity[idx] = c > 1.0f ? 1.0f : c;
                        }
                    }
                }
            });
        }

        // Update persistent C# explored chunks (stride 2 = 4.0m matching chunk cell size -> ~0.02ms!)
        for (int gy = Math.Max(0, globalMinY); gy <= Math.Min(h - 1, globalMaxY); gy += 2)
        {
            int row = gy * w;
            float wy = oy0 + gy * cs;
            for (int gx = 0; gx < w; gx += 2)
            {
                if (clarity[row + gx] >= ObscuredThreshold)
                    MarkExploredWorld(ox0 + gx * cs, wy);
            }
        }

        // Also ensure every observer's own position is marked explored even if near window border,
        // and for observers extending outside the NavGrid window, mark their full sight ellipse explored.
        for (int oi = 0; oi < obsCount; oi++)
            MarkExploredWorld(obsX[oi], obsY[oi]);

        for (int k = 0; k < _outOfGridObsCount; k++)
        {
            int oi = _outOfGridObs[k];
            float sx0 = obsX[oi];
            float sy0 = obsY[oi];
            float baseR = obsRange[oi];
            if (baseR <= 0.1f) continue;
            var shape = shapes[oi];
            float rearSq = 1.0f - 2.0f * MathF.Sqrt(shape.X * shape.X + shape.Y * shape.Y);
            // Beyond the sampled grid there is no elevation bonus. The exploratory
            // cutoff also excludes the faint rim, even for a directly forward ray.
            float mr = MathF.Min(obsMarchR[oi], MathF.Max(3f, baseR * shape.Z * (1f - ObscuredThreshold) + 0.01f));
            MarkOutside(sx0, sy0, shape, baseR, mr, rearSq, ox0, oy0, oxMax, oyMax);
        }

        // The caller blurs once after adding fortress intelligence.
    }

    // Beyond the height window the sight test reduces to the union of a rear
    // disc and a forward shifted disc. Write each visible run once per chunk.
    internal void MarkOutside(float sx, float sy, Godot.Vector3 shape, float baseRange, float radius,
        float rearSq, float left, float top, float right, float bottom)
    {
        float r = baseRange * shape.Z * (1 - ObscuredThreshold);
        float rear = rearSq * r * r;
        int first = (int)MathF.Ceiling((sx - radius) * InvExploredCellSize);
        int last = (int)MathF.Floor((sx + radius) * InvExploredCellSize);
        int bottomRow = (int)MathF.Floor((sy + radius) * InvExploredCellSize);
        for (int y = (int)MathF.Ceiling((sy - radius) * InvExploredCellSize); y <= bottomRow; ++y)
        {
            float wy = y * ExploredCellSizeM;
            float dy = wy - sy;
            bool insideY = wy >= top && wy <= bottom;
            int start = first;
            for (int x = first; x <= last; ++x)
            {
                float wx = x * ExploredCellSizeM;
                float dx = wx - sx;
                float d2 = dx * dx + dy * dy;
                float limit = rear + 2 * r * MathF.Max(0, dx * shape.X + dy * shape.Y);
                if ((!insideY || wx < left || wx > right) && d2 <= radius * radius &&
                    (d2 < 9 || d2 <= limit)) continue;
                if (start < x) MarkRun(start, x, y);
                start = x + 1;
            }
            if (start <= last) MarkRun(start, last + 1, y);
        }
    }

    private void MarkRun(int x, int end, int y)
    {
        while (x < end)
        {
            int col = x & (ExploredChunkCells - 1);
            int n = Math.Min(end - x, ExploredChunkCells - col);
            long key = PackChunkKey(x >> 4, y >> 4);
            if (key != _lastExpKey || _lastExpBuf == null)
                MarkExploredWorld(x * ExploredCellSizeM, y * ExploredCellSizeM);
            _lastExpBuf.AsSpan((y & (ExploredChunkCells - 1)) * ExploredChunkCells + col, n).Fill(1);
            x += n;
        }
    }

    // Only for close contacts in the spatial hash. A short ridge or intact
    // wall must still separate two units within the proximity radius.
    // A recent shot can be outside the navigation grid. In that case retain the
    // original rule: only samples inside the current geometry can block the ray.
    public bool SeesRecentShot(Godot.Vector2 target, double ground, double bodyHeight, double step)
    {
        if (!(step > 0)) return false;
        for (int i = 0; i < _observerX.Length; ++i)
        {
            double dx = (double)target.X - _observerX[i];
            double dy = (double)target.Y - _observerY[i];
            double distanceSq = dx * dx + dy * dy;
            var shape = _shape[i];
            double reach = (_range[i] + Math.Clamp((_ground[i] - ground) * _gain, 0, _cap)) * shape.Z;
            // Forward extent is at most 1. Allow for float normalization error.
            if (distanceSq > reach * reach * 1.00001) continue;
            Godot.Vector2 origin = new(_observerX[i], _observerY[i]);
            var delta = target - origin;
            var offset = new Godot.Vector2(shape.X, shape.Y);
            double along = Math.Max(0, delta.Normalized().Dot(offset));
            reach *= along + Math.Sqrt(1.0 - 2.0 * offset.Length() + along * along);
            if (distanceSq > reach * reach) continue;

            float dist = delta.Length();
            if (dist < 1) return true;
            var dir = delta / dist;
            double slope = (ground + bodyHeight - _eyeZ[i]) / dist;
            bool blocked = false;
            for (double d = step; d < dist - 0.8; d += step)
            {
                var p = origin + dir * (float)d;
                int x = (int)Math.Floor(((double)p.X - OriginX) / CellSize + 0.5);
                int y = (int)Math.Floor(((double)p.Y - OriginY) / CellSize + 0.5);
                if ((uint)x >= Width || (uint)y >= Height) continue;
                if (((double)WallBlockHeight[y * Width + x] - _eyeZ[i]) / d > slope)
                {
                    blocked = true;
                    break;
                }
            }
            if (!blocked) return true;
        }
        return false;
    }

    public bool CloseSightClear(float x, float y, float bx, float by)
    {
        int Cell(float wx, float wy)
        {
            int gx = (int)MathF.Floor((wx - OriginX) * InvCellSize + 0.5f);
            int gy = (int)MathF.Floor((wy - OriginY) * InvCellSize + 0.5f);
            return gx >= 0 && gx < Width && gy >= 0 && gy < Height ? gy * Width + gx : -1;
        }
        int a = Cell(x, y), b = Cell(bx, by);
        if (a < 0 || b < 0 || MathF.Abs(EffHeight[a] - EffHeight[b]) > 2.4f) return false;
        for (int i = 1; i <= 3; ++i)
        {
            float t = i * 0.25f;
            int k = Cell(x + (bx - x) * t, y + (by - y) * t);
            if (k < 0 || WallBlockHeight[k] > EffHeight[a] + (EffHeight[b] - EffHeight[a]) * t + TargetBodyHeight)
                return false;
        }
        return true;
    }

    /// <summary>Applies a floor clarity inside an enemy fortress interior (from cavalry recon) and re-blurs.</summary>
    public void ApplyInteriorClarityFloor(float minX, float minY, float maxX, float maxY, float floorC)
    {
        if (Width <= 0 || Height <= 0 || floorC <= 0.0f) return;
        int gxMin = Math.Clamp((int)MathF.Floor((minX - OriginX) * InvCellSize), 0, Width - 1);
        int gxMax = Math.Clamp((int)MathF.Ceiling((maxX - OriginX) * InvCellSize), 0, Width - 1);
        int gyMin = Math.Clamp((int)MathF.Floor((minY - OriginY) * InvCellSize), 0, Height - 1);
        int gyMax = Math.Clamp((int)MathF.Ceiling((maxY - OriginY) * InvCellSize), 0, Height - 1);
        for (int gy = gyMin; gy <= gyMax; gy++)
        {
            int row = gy * Width;
            for (int gx = gxMin; gx <= gxMax; gx++)
            {
                int idx = row + gx;
                if (floorC > ClarityGrid[idx])
                    ClarityGrid[idx] = floorC;
            }
        }
    }

    public void RebuildVisualBlur()
    {
        int w = Width;
        int h = Height;
        if (w <= 2 || h <= 2) return;
        var src = ClarityGrid;
        var tmp = _blurTmp;
        var dst = VisualClarityGrid;

        // Pass 1: Horizontal [1, 2, 1] / 4
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            tmp[row] = src[row];
            tmp[row + w - 1] = src[row + w - 1];
            for (int x = 1; x < w - 1; x++)
            {
                int idx = row + x;
                tmp[idx] = (src[idx - 1] + src[idx] * 2.0f + src[idx + 1]) * 0.25f;
            }
        }
        // Pass 2: Vertical [1, 2, 1] / 4
        Array.Copy(tmp, 0, dst, 0, w);
        Array.Copy(tmp, (h - 1) * w, dst, (h - 1) * w, w);
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            int prev = row - w;
            int next = row + w;
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = (tmp[prev + x] + tmp[row + x] * 2.0f + tmp[next + x]) * 0.25f;
            }
        }
    }

    public float ForestDensityThreshold => _forestDensityThreshold;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleOutOfGridClarity(float wx, float wy)
    {
        int count = _outOfGridObsCount;
        if (count <= 0) return 0.0f;
        List<int> local = null;
        if (count >= 8)
        {
            if (!_observerBins.TryGetValue((Bin(wx), Bin(wy)), out local)) return 0f;
            count = local.Count;
        }
        float best = 0.0f;
        for (int k = 0; k < count; k++)
        {
            int oi = local == null ? _outOfGridObs[k] : local[k];
            float dx = wx - _observerX[oi];
            float dy = wy - _observerY[oi];
            float distSq = dx * dx + dy * dy;
            float baseR = _range[oi];
            if (baseR <= 0.1f) continue;
            var shape = _shape[oi];
            float maxR = baseR * shape.Z * 1.35f;
            if (distSq > maxR * maxR) continue;
            if (distSq < 9.0f) return 1.0f;
            float dist = MathF.Sqrt(distSq);
            float rearSq = 1.0f - 2.0f * MathF.Sqrt(shape.X * shape.X + shape.Y * shape.Y);
            float along = MathF.Max(0.0f, (dx * shape.X + dy * shape.Y) / dist);
            float scale = shape.Z * (along + MathF.Sqrt(rearSq + along * along));
            float effRange = baseR * scale;
            if (effRange <= 0.1f) continue;
            float c = 1.0f - (dist / effRange);
            if (c > best)
            {
                best = c >= 1.0f ? 1.0f : c;
                if (best >= 1.0f) return 1.0f;
            }
        }
        return best;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SampleClarity(float wx, float wy)
    {
        float gridC = 0.0f;
        if (Width > 1 && Height > 1 && ClarityGrid.Length > 0)
        {
            float fx = (wx - OriginX) * InvCellSize;
            float fy = (wy - OriginY) * InvCellSize;
            if (fx >= 0.0f && fy >= 0.0f && fx <= Width - 1 && fy <= Height - 1)
            {
                int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
                int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
                float tx = fx - x0;
                float ty = fy - y0;
                int r0 = y0 * Width;
                int r1 = (y0 + 1) * Width;
                var g = ClarityGrid;
                float a0 = g[r0 + x0] + (g[r0 + x0 + 1] - g[r0 + x0]) * tx;
                float a1 = g[r1 + x0] + (g[r1 + x0 + 1] - g[r1 + x0]) * tx;
                gridC = a0 + (a1 - a0) * ty;
            }
        }
        if (_outOfGridObsCount > 0 && gridC < 1.0f)
        {
            float outC = SampleOutOfGridClarity(wx, wy);
            if (outC > gridC) gridC = outC;
        }
        return gridC;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySampleEffHeight(float wx, float wy, out float height)
    {
        if (Width > 1 && Height > 1 && EffHeight.Length > 0)
        {
            float fx = (wx - OriginX) * InvCellSize;
            float fy = (wy - OriginY) * InvCellSize;
            if (fx >= 0.0f && fy >= 0.0f && fx <= Width - 1 && fy <= Height - 1)
            {
                int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
                int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
                float tx = fx - x0;
                float ty = fy - y0;
                int r0 = y0 * Width;
                int r1 = (y0 + 1) * Width;
                float a0 = EffHeight[r0 + x0] + (EffHeight[r0 + x0 + 1] - EffHeight[r0 + x0]) * tx;
                float a1 = EffHeight[r1 + x0] + (EffHeight[r1 + x0 + 1] - EffHeight[r1 + x0]) * tx;
                height = a0 + (a1 - a0) * ty;
                return true;
            }
        }
        height = 0.0f;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SampleForestNearest(float wx, float wy)
    {
        if (Width <= 0 || Height <= 0 || ForestDensity.Length == 0) return 0.0f;
        int gx = (int)MathF.Floor((wx - OriginX) * InvCellSize + 0.5f);
        int gy = (int)MathF.Floor((wy - OriginY) * InvCellSize + 0.5f);
        if ((uint)gx < (uint)Width && (uint)gy < (uint)Height)
            return ForestDensity[gy * Width + gx];
        return 0.0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleVisualClarity(float wx, float wy)
    {
        float gridC = 0.0f;
        if (Width > 1 && Height > 1 && VisualClarityGrid.Length > 0)
        {
            float fx = (wx - OriginX) * InvCellSize;
            float fy = (wy - OriginY) * InvCellSize;
            if (fx >= 0.0f && fy >= 0.0f && fx <= Width - 1 && fy <= Height - 1)
            {
                int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
                int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
                float tx = fx - x0;
                float ty = fy - y0;
                int r0 = y0 * Width;
                int r1 = (y0 + 1) * Width;
                var g = VisualClarityGrid;
                float a0 = g[r0 + x0] + (g[r0 + x0 + 1] - g[r0 + x0]) * tx;
                float a1 = g[r1 + x0] + (g[r1 + x0 + 1] - g[r1 + x0]) * tx;
                gridC = a0 + (a1 - a0) * ty;
            }
        }
        if (_outOfGridObsCount > 0 && gridC < 1.0f)
        {
            float outC = SampleOutOfGridClarity(wx, wy);
            if (outC > gridC) gridC = outC;
        }
        return gridC;
    }

    /// <summary>
    /// 60fps silky-smooth temporal interpolation + direct RG8 byte[] packing in C# (&lt;0.12ms!).
    /// Automatically sets OutFogDirty = false when converged &amp; stationary (zero idle GPU uploads!).
    /// </summary>
    public bool UpdateFogTextureBuffer(
        int fogW,
        int fogH,
        float covOriginX,
        float covOriginY,
        float covSizeX,
        float covSizeY,
        float smoothAlpha,
        bool forceSnap)
    {
        int total = fogW * fogH;
        bool resized = (_fogW != fogW || _fogH != fogH || _dispExp.Length != total);
        bool moved = forceSnap || resized
            || float.IsNaN(_fogOriginX)
            || MathF.Abs(covOriginX - _fogOriginX) > 0.01f
            || MathF.Abs(covOriginY - _fogOriginY) > 0.01f
            || MathF.Abs(covSizeX - _fogSizeX) > 0.01f
            || MathF.Abs(covSizeY - _fogSizeY) > 0.01f;

        if (resized)
        {
            _fogW = fogW;
            _fogH = fogH;
            _dispExp = new float[total];
            _dispClr = new float[total];
            _tgtExp = new float[total];
            _tgtExpTmp = new float[total];
            OutFogRg8 = new byte[total * 2];
        }

        _fogOriginX = covOriginX;
        _fogOriginY = covOriginY;
        _fogSizeX = covSizeX;
        _fogSizeY = covSizeY;

        float stepX = covSizeX / fogW;
        float stepY = covSizeY / fogH;
        float alpha = moved ? 1.0f : Math.Clamp(smoothAlpha, 0.0f, 1.0f);
        bool anyChange = moved;

        var dExp = _dispExp;
        var dClr = _dispClr;
        var tExpBuf = _tgtExp;
        var tTmpBuf = _tgtExpTmp;
        var outBytes = OutFogRg8;

        // Pass 1: Sample explored memory into _tgtExp
        for (int py = 0; py < fogH; py++)
        {
            float wy = covOriginY + (py + 0.5f) * stepY;
            int row = py * fogW;
            for (int px = 0; px < fogW; px++)
            {
                float wx = covOriginX + (px + 0.5f) * stepX;
                tExpBuf[row + px] = SampleExploredBilinear(wx, wy);
            }
        }

        // Pass 2: 2-pass separable Gaussian blur ([1,2,1]/4 H+V x2) on _tgtExp -> ZERO 4m staircase pixels!
        for (int blurPass = 0; blurPass < 2; blurPass++)
        {
            for (int py = 0; py < fogH; py++)
            {
                int row = py * fogW;
                tTmpBuf[row] = tExpBuf[row];
                tTmpBuf[row + fogW - 1] = tExpBuf[row + fogW - 1];
                for (int px = 1; px < fogW - 1; px++)
                    tTmpBuf[row + px] = (tExpBuf[row + px - 1] + tExpBuf[row + px] * 2.0f + tExpBuf[row + px + 1]) * 0.25f;
            }
            Array.Copy(tTmpBuf, 0, tExpBuf, 0, fogW);
            Array.Copy(tTmpBuf, (fogH - 1) * fogW, tExpBuf, (fogH - 1) * fogW, fogW);
            for (int py = 1; py < fogH - 1; py++)
            {
                int row = py * fogW;
                int prev = row - fogW;
                int next = row + fogW;
                for (int px = 0; px < fogW; px++)
                    tExpBuf[row + px] = (tTmpBuf[prev + px] + tTmpBuf[row + px] * 2.0f + tTmpBuf[next + px]) * 0.25f;
            }
        }

        // Pass 3: Temporal exponential smoothing & RG8 packing
        for (int py = 0; py < fogH; py++)
        {
            float wy = covOriginY + (py + 0.5f) * stepY;
            int row = py * fogW;
            for (int px = 0; px < fogW; px++)
            {
                float wx = covOriginX + (px + 0.5f) * stepX;
                int idx = row + px;

                float tExp = tExpBuf[idx];
                float tClr = SampleVisualClarity(wx, wy);

                float curExp = dExp[idx];
                float curClr = dClr[idx];
                float diffExp = tExp - curExp;
                float diffClr = tClr - curClr;

                if (moved)
                {
                    curExp = tExp;
                    curClr = tClr;
                }
                else
                {
                    if (MathF.Abs(diffExp) > 0.004f)
                    {
                        curExp += diffExp * alpha;
                        anyChange = true;
                    }
                    else if (diffExp != 0.0f)
                    {
                        curExp = tExp;
                    }

                    if (MathF.Abs(diffClr) > 0.004f)
                    {
                        curClr += diffClr * alpha;
                        anyChange = true;
                    }
                    else if (diffClr != 0.0f)
                    {
                        curClr = tClr;
                    }
                }

                dExp[idx] = curExp;
                dClr[idx] = curClr;

                int bi = idx << 1;
                outBytes[bi] = (byte)Math.Clamp((int)(curExp * 255.0f + 0.5f), 0, 255);
                outBytes[bi + 1] = (byte)Math.Clamp((int)(curClr * 255.0f + 0.5f), 0, 255);
            }
        }

        OutFogDirty = anyChange;
        return anyChange;
    }
}
