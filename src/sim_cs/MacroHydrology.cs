using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// True Mountain-First Macro Hydrology Engine (pure C# simulation, zero Node/render deps).
/// - Samples the authoritative continuous mountain elevation field FIRST on a 32m overlapping watershed grid
///   (zero artificial tilted-plane or hardcoded trunk/tributary templates!).
/// - Priority-Flood seeded from all natural perimeter valley exits (zero artificial boundary walls).
/// - Sparse, grand lowland main rivers + crisp highland creeks with strict DAG downhill monotonicity
///   (water NEVER flows uphill!).
/// - Graph-level &amp; Hermite spline Y-confluence alignment guaranteeing smooth downstream merge angles
///   (25°~65°, ZERO hooked/barbed acute turns!).
/// - Natural highland tarn lakes &amp; lowland basin lakes blended seamlessly into the water SDF.
/// </summary>
public partial class MacroHydrology : RefCounted
{
    public const float BasinSizeM = 1536.0f;
    public const float CoarseCellM = 64.0f;       // Chunk bucket key size (matches TerrainField.ChunkSizeM)
    public const float HydroStepM = 32.0f;        // 2x finer hydrological resolution for true mountain valleys
    public const int CoreCells = 48;              // 48 * 32m = 1536m
    public const int HydroPad = 4;                // 128m overlapping halo on all 4 sides for seamless basin transitions
    public const int GridN = CoreCells + 1 + 2 * HydroPad; // 57x57 = 3249 cells (<0.5ms per basin)
    public const int MaxCachedBasins = 16;

    public const float OutletBaseH = 2.0f;
    // Calibrated for 32m orographic grid -> sparse, grand main rivers + clean mountain tributaries (no cluttered twigs!)
    public const float TributaryAccumThreshold = 92.0f;
    public const float TrunkAccumThreshold = 260.0f;
    public const float ValleyInfluencePadM = 116.0f;
    public const int SegFlatStride = 19;
    public const int SegBiasStart = 17;

    public const float SplineTargetSpacingM = 11.0f;
    public const float FordSpacingM = 310.0f;
    public const float FordMinDistM = 230.0f;
    public const float FordCoreHalfLenM = 7.0f;
    public const float FordRampLenM = 30.0f;
    public const float FordWidenRatio = 0.15f;

    private static readonly int[] D8Dx = { -1, 1, 0, 0, -1, 1, -1, 1 };
    private static readonly int[] D8Dy = { 0, 0, -1, 1, -1, -1, 1, 1 };
    private static readonly float[] D8Dist = { HydroStepM, HydroStepM, HydroStepM, HydroStepM, HydroStepM * 1.41421356f, HydroStepM * 1.41421356f, HydroStepM * 1.41421356f, HydroStepM * 1.41421356f };

    public sealed class LakeDef
    {
        public Vector2 Center;
        public float Radius;
        public float SurfaceH;
        public bool IsHighland;
        public bool IsTerminal;
    }

    public sealed class MacroBasin
    {
        public Vector2I Coord;
        public Vector2 Origin;
        public readonly Dictionary<Vector2I, float[]> ChunkFlatBuckets = new();
        public readonly List<Vector2> ConfluencePoints = new();
        public readonly List<Vector2> FordCenters = new();
        public readonly List<TerrainField.BridgeDef> Bridges = new();
        public readonly List<LakeDef> Lakes = new();
        public int UphillSegments;
        public int HookedConfluences;
        public float MaxConfluenceAngleDeg;
        public int LastAccessStamp;
    }

    public int SeedValue { get; private set; } = 303;
    private readonly Dictionary<Vector2I, MacroBasin> _basins = new();
    private int _accessClock;
    private Vector2I _lastBasinCoord = new(999999, 999999);
    private MacroBasin _lastBasin;
    private readonly FastNoiseLite _macroNoise;
    private readonly FastNoiseLite _detailNoise;
    private readonly FastNoiseLite _meanderNoise;
    private readonly Func<Vector2, float> _drainageSampler;

    public MacroHydrology(int seed = 303, Func<Vector2, float> drainageSampler = null)
    {
        SeedValue = seed;
        _drainageSampler = drainageSampler;

        _macroNoise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed + 4177,
            Frequency = 0.00095f,
            FractalType = FastNoiseLite.FractalTypeEnum.Fbm,
            FractalOctaves = 2,
        };
        _detailNoise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed + 6199,
            Frequency = 0.0024f,
            FractalType = FastNoiseLite.FractalTypeEnum.None,
        };
        _meanderNoise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed + 8831,
            Frequency = 0.0042f,
            FractalType = FastNoiseLite.FractalTypeEnum.None,
        };
    }

    public void ClearCache()
    {
        _basins.Clear();
        _lastBasin = null;
        _lastBasinCoord = new Vector2I(999999, 999999);
        _accessClock = 0;
    }

    public static Vector2I WorldToBasinCoord(Vector2 pos) => new(
        (int)MathF.Floor((pos.X + BasinSizeM * 0.5f) / BasinSizeM),
        (int)MathF.Floor((pos.Y + BasinSizeM * 0.5f) / BasinSizeM));

    public static Vector2 BasinOrigin(Vector2I coord) => new(
        coord.X * BasinSizeM - BasinSizeM * 0.5f,
        coord.Y * BasinSizeM - BasinSizeM * 0.5f);

    public MacroBasin GetOrBuildBasin(Vector2I coord)
    {
        _accessClock++;
        if (_lastBasin != null && coord == _lastBasinCoord)
        {
            _lastBasin.LastAccessStamp = _accessClock;
            return _lastBasin;
        }
        if (_basins.TryGetValue(coord, out var existing))
        {
            existing.LastAccessStamp = _accessClock;
            _lastBasinCoord = coord;
            _lastBasin = existing;
            return existing;
        }
        var basin = BuildBasin(coord);
        basin.LastAccessStamp = _accessClock;
        _basins[coord] = basin;
        _lastBasinCoord = coord;
        _lastBasin = basin;
        if (_basins.Count > MaxCachedBasins)
            EvictLruBasin();
        return basin;
    }

    private void EvictLruBasin()
    {
        Vector2I oldestK = Vector2I.Zero;
        int oldestStamp = int.MaxValue;
        bool found = false;
        foreach (var (k, b) in _basins)
        {
            if (b.LastAccessStamp < oldestStamp)
            {
                oldestStamp = b.LastAccessStamp;
                oldestK = k;
                found = true;
            }
        }
        if (found)
        {
            if (_lastBasin == _basins[oldestK])
            {
                _lastBasin = null;
                _lastBasinCoord = new Vector2I(999999, 999999);
            }
            _basins.Remove(oldestK);
        }
    }

    public float[] GetFlatSegmentsForChunk(Vector2I chunkCoord)
    {
        float cxM = (chunkCoord.X + 0.5f) * CoarseCellM;
        float cyM = (chunkCoord.Y + 0.5f) * CoarseCellM;
        float pad = ValleyInfluencePadM + 52.0f + CoarseCellM * 0.5f;
        var bMin = WorldToBasinCoord(new Vector2(cxM - pad, cyM - pad));
        var bMax = WorldToBasinCoord(new Vector2(cxM + pad, cyM + pad));

        if (bMin == bMax)
        {
            var basin = GetOrBuildBasin(bMin);
            return basin.ChunkFlatBuckets.TryGetValue(chunkCoord, out var fb) ? fb : Array.Empty<float>();
        }

        var merged = new List<float>();
        for (int by = bMin.Y; by <= bMax.Y; by++)
        {
            for (int bx = bMin.X; bx <= bMax.X; bx++)
            {
                var basin = GetOrBuildBasin(new Vector2I(bx, by));
                if (basin.ChunkFlatBuckets.TryGetValue(chunkCoord, out var fb))
                    merged.AddRange(fb);
            }
        }
        return merged.Count > 0 ? merged.ToArray() : Array.Empty<float>();
    }

    private MacroBasin BuildBasin(Vector2I coord)
    {
        var basin = new MacroBasin
        {
            Coord = coord,
            Origin = BasinOrigin(coord),
        };

        const int n = GridN;
        const int total = n * n;

        // ---------------------------------------------------------------------
        // 1. TRUE MOUNTAIN-FIRST DEM:
        //    Sample the authoritative continuous mountain field FIRST!
        //    Zero artificial tilted-plane, zero hardcoded trunk/tributary cuts, zero perimeter walls.
        // ---------------------------------------------------------------------
        var trueUpland = new float[total];
        var dem = new float[total];
        var cellPos = new Vector2[total];
        for (int gy = 0; gy < n; gy++)
        {
            for (int gx = 0; gx < n; gx++)
            {
                int idx = gy * n + gx;
                var wp = GridToWorld(basin.Origin, gx, gy);
                cellPos[idx] = wp;

                float upland = _drainageSampler != null ? _drainageSampler(wp) : 3.2f;
                trueUpland[idx] = upland;

                // On flat open plains ONLY (upland < 10m), add a subtle long-wavelength drainage relief
                // so lowland rivers form coherent sweeping valleys instead of flat-grid noise zigzags.
                // Inside mountains (upland >= 10m), plainWeight == 0 -> 100% pure mountain topography!
                float plainWeight = 1.0f - Mathf.SmoothStep(5.0f, 10.5f, upland);
                float plainRelief = (_macroNoise.GetNoise2D(wp.X, wp.Y) * 1.45f + _detailNoise.GetNoise2D(wp.X, wp.Y) * 0.35f) * plainWeight;
                float h = upland + plainRelief;

                // Gently keep the player's starting camp around (0, 0) slightly above nearby channels
                float dOriginSq = wp.LengthSquared();
                if (dOriginSq < 82.0f * 82.0f)
                {
                    float dOrigin = MathF.Sqrt(dOriginSq);
                    h += (1.0f - Mathf.SmoothStep(24.0f, 82.0f, dOrigin)) * 1.85f;
                }
                dem[idx] = h;
            }
        }

        // ---------------------------------------------------------------------
        // 2. NATURAL PRIORITY-FLOOD (seeded from ALL real perimeter valley exits!)
        // ---------------------------------------------------------------------
        var filled = new float[total];
        var depressionDepth = new float[total];
        var visited = new byte[total];
        var heapIdx = new int[total + 8];
        var heapVal = new float[total + 8];
        int heapSz = 0;

        for (int gy = 0; gy < n; gy++)
        {
            for (int gx = 0; gx < n; gx++)
            {
                if (gx != 0 && gx != n - 1 && gy != 0 && gy != n - 1) continue;
                int idx = gy * n + gx;
                visited[idx] = 1;
                filled[idx] = dem[idx];
                heapSz = HeapPush(heapIdx, heapVal, heapSz, idx, filled[idx]);
            }
        }

        var orderAsc = new int[total];
        int orderCnt = 0;
        while (heapSz > 0)
        {
            int u = heapIdx[0];
            float uH = heapVal[0];
            heapSz = HeapPop(heapIdx, heapVal, heapSz);
            orderAsc[orderCnt++] = u;

            int ux = u % n;
            int uy = u / n;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI];
                int ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                int v = ny * n + nx;
                if (visited[v] != 0) continue;
                visited[v] = 1;
                float minH = uH + (dI < 4 ? 0.0025f : 0.00354f);
                float vh = MathF.Max(dem[v], minH);
                filled[v] = vh;
                depressionDepth[v] = MathF.Max(0.0f, vh - dem[v]);
                heapSz = HeapPush(heapIdx, heapVal, heapSz, v, vh);
            }
        }

        // ---------------------------------------------------------------------
        // 3. D8 STEEPEST-DESCENT RECEIVER + FLOW ACCUMULATION
        // ---------------------------------------------------------------------
        var receiver = new int[total];
        Array.Fill(receiver, -1);
        for (int u = 0; u < total; u++)
        {
            int ux = u % n;
            int uy = u / n;
            if (ux == 0 || ux == n - 1 || uy == 0 || uy == n - 1) continue;
            float uh = filled[u];
            float bestSlope = 0.0f;
            int bestV = -1;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI];
                int ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                int v = ny * n + nx;
                float drop = uh - filled[v];
                if (drop > 0.0f)
                {
                    float sl = drop / D8Dist[dI];
                    if (sl > bestSlope)
                    {
                        bestSlope = sl;
                        bestV = v;
                    }
                }
            }
            receiver[u] = bestV;
        }

        // Orographic precipitation / alpine snowmelt: high mountains generate up to 3.4x runoff per cell
        // so crisp highland creeks originate naturally in mountain valleys (10..24m) and flow downhill
        // into sparse, grand lowland rivers without turning flat plains into cluttered spiderwebs!
        var accum = new float[total];
        for (int u = 0; u < total; u++)
            accum[u] = 1.0f + Mathf.SmoothStep(7.0f, 22.0f, trueUpland[u]) * 2.4f;
        for (int k = orderCnt - 1; k >= 0; k--)
        {
            int u = orderAsc[k];
            int r = receiver[u];
            if (r != -1) accum[r] += accum[u];
        }

        var isRiver = new byte[total];
        for (int u = 0; u < total; u++)
        {
            if (accum[u] >= TributaryAccumThreshold) isRiver[u] = 1;
        }

        // Compute organic micro-jittered positions (gentle +-4.5m so we never distort valley paths or angles!)
        var nodePos = new Vector2[total];
        for (int gy = 0; gy < n; gy++)
        {
            for (int gx = 0; gx < n; gx++)
            {
                int idx = gy * n + gx;
                var baseP = cellPos[idx];
                if (gx > HydroPad && gx < n - 1 - HydroPad && gy > HydroPad && gy < n - 1 - HydroPad)
                {
                    // Use global quantized world coordinates for jitter hash so adjacent basins agree 100% on seam nodes!
                    int wqx = (int)MathF.Round(baseP.X / HydroStepM);
                    int wqy = (int)MathF.Round(baseP.Y / HydroStepM);
                    float jx = (HashWorldUnit(wqx, wqy, 17) - 0.5f) * 9.0f;
                    float jy = (HashWorldUnit(wqx, wqy, 31) - 0.5f) * 9.0f;
                    baseP += new Vector2(jx, jy);
                }
                nodePos[idx] = baseP;
            }
        }

        // ---------------------------------------------------------------------
        // 4. GRAPH-LEVEL CONFLUENCE RE-ROUTING:
        //    Eliminate barbed / backwards (> 75°) D8 confluences BEFORE spline extraction!
        // ---------------------------------------------------------------------
        var inDeg = new int[total];
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 1)
            {
                int r = receiver[u];
                if (r != -1 && isRiver[r] == 1) inDeg[r]++;
            }
        }

        // Re-route any incoming tributary whose D8 segment opposes the downstream trunk direction
        var mainIncoming = new int[total];
        Array.Fill(mainIncoming, -1);
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0) continue;
            if (mainIncoming[r] == -1 || accum[u] > accum[mainIncoming[r]])
                mainIncoming[r] = u;
        }

        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            int c = receiver[u];
            if (c == -1 || isRiver[c] == 0 || inDeg[c] < 2) continue;
            if (mainIncoming[c] == u) continue; // Keep primary main stem intact

            var trunkDir = ComputeDownstreamDir(c, receiver, isRiver, nodePos, 3);
            if (trunkDir.LengthSquared() < 0.01f) continue;

            var inDir = nodePos[c] - nodePos[u];
            if (inDir.LengthSquared() < 1.0f) continue;
            float dot = inDir.Normalized().Dot(trunkDir);
            if (dot >= 0.34f) continue; // Already a natural <= 70° downstream Y-merge

            // Walk 1..3 cells further downstream along the trunk until the tributary meets at a smooth downstream Y angle!
            int bestTarget = c;
            float bestDot = dot;
            int probe = c;
            for (int step = 0; step < 3; step++)
            {
                int nxt = receiver[probe];
                if (nxt == -1 || isRiver[nxt] == 0) break;
                probe = nxt;
                var dVec = nodePos[probe] - nodePos[u];
                if (dVec.LengthSquared() > 165.0f * 165.0f) break;
                var outD = ComputeDownstreamDir(probe, receiver, isRiver, nodePos, 2);
                if (outD.LengthSquared() < 0.01f) outD = trunkDir;
                float candDot = dVec.Normalized().Dot(outD);
                if (candDot > bestDot && filled[u] > filled[probe] - 0.15f)
                {
                    bestDot = candDot;
                    bestTarget = probe;
                    if (bestDot >= 0.55f) break;
                }
            }
            if (bestTarget != c)
            {
                inDeg[c]--;
                receiver[u] = bestTarget;
                inDeg[bestTarget]++;
            }
        }

        // ---------------------------------------------------------------------
        // 5. NATURAL HIGHLAND TARN & LOWLAND BASIN LAKES:
        //    Select 1-2 genuine topographic bowls/depressions per 1536m basin!
        //    Terminal endorheic basins absorb inflowing creeks directly into the lake.
        // ---------------------------------------------------------------------
        var lakeCells = new List<(int Cell, float Radius, bool IsHighland, bool IsTerminal)>();
        float coreMinX = basin.Origin.X + 115.0f;
        float coreMaxX = basin.Origin.X + BasinSizeM - 115.0f;
        float coreMinY = basin.Origin.Y + 115.0f;
        float coreMaxY = basin.Origin.Y + BasinSizeM - 115.0f;

        // Candidate 1: Highland Tarn Lake (Alpine bowl surrounded by higher mountains)
        int bestHighCell = -1;
        float bestHighScore = 0.0f;
        // Candidate 2: Lowland Basin Lake (Broad depression / natural river basin)
        int bestLowCell = -1;
        float bestLowScore = 0.0f;

        for (int gy = HydroPad + 3; gy < n - HydroPad - 3; gy++)
        {
            for (int gx = HydroPad + 3; gx < n - HydroPad - 3; gx++)
            {
                int idx = gy * n + gx;
                var wp = nodePos[idx];
                if (wp.X < coreMinX || wp.X > coreMaxX || wp.Y < coreMinY || wp.Y > coreMaxY) continue;
                if (wp.LengthSquared() < 185.0f * 185.0f) continue; // Keep origin camp clear

                float uh = trueUpland[idx];
                float dep = depressionDepth[idx];
                float acc = accum[idx];
                if (acc < 26.0f) continue;

                // Measure surrounding rim relief (8 neighbors at 2-cell radius = 64m)
                float rimSum = 0.0f;
                int rimHigher = 0;
                for (int dI = 0; dI < 8; dI++)
                {
                    int rx = gx + D8Dx[dI] * 2;
                    int ry = gy + D8Dy[dI] * 2;
                    float rh = trueUpland[ry * n + rx];
                    rimSum += rh;
                    if (rh > uh + 1.4f) rimHigher++;
                }
                float rimMean = rimSum * 0.125f;
                float bowlRelief = rimMean - uh;

                if (uh >= 8.5f && uh <= 28.0f && rimHigher >= 5 && (dep >= 0.12f || bowlRelief >= 2.2f))
                {
                    float score = dep * 3.0f + bowlRelief * 0.85f + MathF.Min(acc, 140.0f) * 0.015f;
                    if (score > bestHighScore)
                    {
                        bestHighScore = score;
                        bestHighCell = idx;
                    }
                }
                else if (uh < 7.8f && acc >= 85.0f && (dep >= 0.06f || (inDeg[idx] >= 2 && bowlRelief >= 0.35f)))
                {
                    float score = dep * 4.0f + MathF.Min(acc, 360.0f) * 0.012f + (inDeg[idx] >= 2 ? 1.2f : 0.0f) + bowlRelief * 0.6f;
                    if (score > bestLowScore)
                    {
                        bestLowScore = score;
                        bestLowCell = idx;
                    }
                }
            }
        }

        if (bestHighCell != -1 && bestHighScore > 2.0f)
        {
            float r = 22.0f + HashUnit(coord, bestHighCell * 13 + 5) * 11.0f;
            bool isTerm = depressionDepth[bestHighCell] >= 0.55f && accum[bestHighCell] < TrunkAccumThreshold;
            lakeCells.Add((bestHighCell, r, true, isTerm));
        }
        if (bestLowCell != -1 && bestLowScore > 1.35f)
        {
            bool farEnough = true;
            foreach (var lc in lakeCells)
                if (nodePos[lc.Cell].DistanceSquaredTo(nodePos[bestLowCell]) < 460.0f * 460.0f) { farEnough = false; break; }
            if (farEnough)
            {
                float r = 30.0f + HashUnit(coord, bestLowCell * 19 + 11) * 14.0f;
                bool isTerm = depressionDepth[bestLowCell] >= 0.45f && accum[bestLowCell] < TrunkAccumThreshold * 1.6f;
                lakeCells.Add((bestLowCell, r, false, isTerm));
            }
        }

        // If a lake is an endorheic terminal basin, terminate outflow at that lake cell
        var isTerminalLakeCell = new byte[total];
        foreach (var lc in lakeCells)
        {
            if (lc.IsTerminal)
            {
                isTerminalLakeCell[lc.Cell] = 1;
                int oldR = receiver[lc.Cell];
                if (oldR != -1 && isRiver[oldR] == 1) inDeg[oldR] = Math.Max(0, inDeg[oldR] - 1);
                receiver[lc.Cell] = -1;
            }
        }

        // ---------------------------------------------------------------------
        // 6. GLOBAL TOPOLOGICAL STRICT DOWNHILL WATER SURFACE ELEVATION:
        //    Walk the river DAG from lowest outlets upward (topo order) so EVERY
        //    edge strictly decreases downstream & matches true valley ground height!
        // ---------------------------------------------------------------------
        var surfH = new float[total];
        Array.Fill(surfH, OutletBaseH);
        // Compute topological order over the final (possibly re-routed) receiver pointers
        var outOrder = BuildDownstreamToUpstreamOrder(total, receiver, isRiver, filled);
        for (int k = 0; k < outOrder.Count; k++)
        {
            int u = outOrder[k];
            int r = receiver[u];
            float localUpland = trueUpland[u];
            float accNorm = Math.Clamp((accum[u] - TributaryAccumThreshold) / 220.0f, 0.0f, 1.0f);
            float cutDepth = Mathf.Lerp(1.65f, 2.75f, accNorm);
            float targetSurf = MathF.Max(OutletBaseH, localUpland - cutDepth);

            if (r == -1 || isRiver[r] == 0)
            {
                surfH[u] = targetSurf;
            }
            else
            {
                float stepM = MathF.Max(16.0f, nodePos[u].DistanceTo(nodePos[r]));
                float minRise = stepM * Mathf.Lerp(0.0040f, 0.0018f, accNorm);
                float maxRise = stepM * Mathf.Lerp(0.110f, 0.055f, accNorm);
                float rise = Math.Clamp(targetSurf - surfH[r], minRise, maxRise);
                surfH[u] = surfH[r] + rise;
            }
        }

        // Record true confluence points for bank shaping & audits
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 1 && inDeg[u] >= 2)
                basin.ConfluencePoints.Add(nodePos[u]);
        }

        var bucketBuilders = new Dictionary<Vector2I, List<float>>();

        // Register natural lakes into basin & SDF buckets (3-4 organic overlapping smooth lobes at exact mirror-flat SurfaceH!)
        foreach (var lc in lakeCells)
        {
            var center = nodePos[lc.Cell];
            float lakeSurf = surfH[lc.Cell];
            var lakeDef = new LakeDef
            {
                Center = center,
                Radius = lc.Radius,
                SurfaceH = lakeSurf,
                IsHighland = lc.IsHighland,
                IsTerminal = lc.IsTerminal,
            };
            basin.Lakes.Add(lakeDef);
            RegisterOrganicLake(bucketBuilders, coord, lc.Cell, center, lc.Radius, lakeSurf);
        }

        // ---------------------------------------------------------------------
        // 7. EXTRACT CHAINS, HERMITE Y-MERGE SMOOTHING, STRICT MONOTONICITY & BRIDGES/FORDS
        // ---------------------------------------------------------------------
        float bMinX = basin.Origin.X, bMaxX = basin.Origin.X + BasinSizeM;
        float bMinY = basin.Origin.Y, bMaxY = basin.Origin.Y + BasinSizeM;

        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0 || (inDeg[u] != 0 && inDeg[u] < 2)) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0) continue;

            var pts = new List<Vector2>();
            var hws = new List<float>();
            var surfs = new List<float>();
            var accs = new List<float>();
            int curr = u;
            int endNode = u;
            int guard = 0;
            while (curr != -1 && isRiver[curr] == 1 && guard++ < total)
            {
                pts.Add(nodePos[curr]);
                hws.Add(AccumToHalfWidth(accum[curr]));
                surfs.Add(surfH[curr]);
                accs.Add(accum[curr]);
                endNode = curr;
                int nxt = receiver[curr];
                if (nxt == -1 || isRiver[nxt] == 0) break;
                curr = nxt;
                if (inDeg[curr] >= 2 || isTerminalLakeCell[curr] != 0)
                {
                    pts.Add(nodePos[curr]);
                    hws.Add(AccumToHalfWidth(accum[curr]));
                    surfs.Add(surfH[curr]);
                    accs.Add(accum[curr]);
                    endNode = curr;
                    break;
                }
            }
            if (pts.Count < 2) continue;

            // Prune tiny noisy stub creeks (< 88m)
            float rawLen = 0.0f;
            for (int i = 1; i < pts.Count; i++) rawLen += pts[i - 1].DistanceTo(pts[i]);
            if (inDeg[u] == 0 && rawLen < 88.0f) continue;

            // Check if this chain merges into a downstream confluence so we enforce a clean Y-junction tangent!
            bool endsAtConfluence = inDeg[endNode] >= 2 && receiver[endNode] != -1 && isRiver[receiver[endNode]] == 1;
            Vector2? mergeTrunkDir = null;
            if (endsAtConfluence)
            {
                var td = ComputeDownstreamDir(endNode, receiver, isRiver, nodePos, 3);
                if (td.LengthSquared() > 0.01f) mergeTrunkDir = td;
            }

            SmoothAndMeanderChain(ref pts, ref hws, ref surfs, ref accs, mergeTrunkDir);
            int m = pts.Count;
            if (m < 2) continue;

            // Enforce strict downhill monotonicity anchored to the exact endNode surfH (ZERO uphill reversals!)
            surfs[m - 1] = surfH[endNode];
            for (int i = m - 2; i >= 0; i--)
            {
                float segDist = pts[i].DistanceTo(pts[i + 1]);
                float minDrop = MathF.Max(0.012f, segDist * 0.0018f);
                if (surfs[i] < surfs[i + 1] + minDrop)
                    surfs[i] = surfs[i + 1] + minDrop;
            }

            // Record confluence alignment telemetry for audit verification
            if (mergeTrunkDir.HasValue && m >= 2)
            {
                var endSeg = pts[m - 1] - pts[m - 2];
                if (endSeg.LengthSquared() > 0.01f)
                {
                    float dot = Math.Clamp(endSeg.Normalized().Dot(mergeTrunkDir.Value), -1.0f, 1.0f);
                    float angDeg = MathF.Acos(dot) * (180.0f / MathF.PI);
                    if (angDeg > basin.MaxConfluenceAngleDeg) basin.MaxConfluenceAngleDeg = angDeg;
                    if (angDeg > 78.0f) basin.HookedConfluences++;
                }
            }

            var arcLen = new float[m];
            arcLen[0] = 0.0f;
            for (int i = 1; i < m; i++)
                arcLen[i] = arcLen[i - 1] + pts[i - 1].DistanceTo(pts[i]);
            float totalLen = arcLen[m - 1];

            // Sparse strategic fords (never inside lakes!)
            var fordArcs = new List<float>();
            float maxAcc = accs[m - 1];
            if (totalLen >= 100.0f && maxAcc >= TributaryAccumThreshold)
            {
                var candidatesArc = new List<float>();
                float cursor = MathF.Min(totalLen * 0.48f, 115.0f + HashUnit(coord, ((int)pts[0].X) ^ ((int)pts[0].Y)) * 95.0f);
                while (cursor < totalLen - 38.0f)
                {
                    candidatesArc.Add(cursor);
                    cursor += FordSpacingM * (0.88f + 0.28f * HashUnit(coord, (int)cursor * 13));
                }
                foreach (float fa in candidatesArc)
                {
                    var fp = InterpChainPos(pts, arcLen, fa);
                    if (fp.X < bMinX || fp.X >= bMaxX || fp.Y < bMinY || fp.Y >= bMaxY) continue;
                    if (IsNearAnyLake(basin.Lakes, fp, 24.0f)) continue;
                    bool tooClose = false;
                    foreach (var existingFc in basin.FordCenters)
                    {
                        if (fp.DistanceTo(existingFc) < FordMinDistM) { tooClose = true; break; }
                    }
                    if (!tooClose)
                    {
                        fordArcs.Add(fa);
                        basin.FordCenters.Add(fp);
                    }
                }
            }

            var vFord = new float[m];
            float maxFordReach = FordCoreHalfLenM + FordRampLenM;
            for (int i = 0; i < m; i++)
            {
                float ft = 0.0f;
                foreach (float fa in fordArcs)
                {
                    float distF = MathF.Abs(arcLen[i] - fa);
                    if (distF < maxFordReach)
                    {
                        float wF = 1.0f - Mathf.SmoothStep(FordCoreHalfLenM, maxFordReach, distF);
                        ft = MathF.Max(ft, MathF.Pow(wF, 1.25f));
                    }
                }
                vFord[i] = ft;
                if (ft > 0.001f)
                    hws[i] *= 1.0f + FordWidenRatio * ft;
            }

            // Sparse wilderness fallback bridges (core basin only, away from lakes & steep cascades)
            const float bridgeSpacing = 215.0f;
            const float bridgeMinFromFord = 58.0f;
            const float bridgeMinFromBridge = 140.0f;
            if (totalLen >= 110.0f)
            {
                float bCursor = 62.0f + ((uint)GD.Hash(new Vector2I(coord.X * 19 + (int)totalLen, coord.Y * 31 + SeedValue)) % 40u);
                for (float ba = bCursor; ba < totalLen - 45.0f; ba += bridgeSpacing)
                {
                    var bp = InterpChainPos(pts, arcLen, ba);
                    if (bp.X < bMinX || bp.X >= bMaxX || bp.Y < bMinY || bp.Y >= bMaxY) continue;
                    if (bp.LengthSquared() < 46.0f * 46.0f) continue;
                    if (IsNearAnyLake(basin.Lakes, bp, 28.0f)) continue;
                    bool tooClose = false;
                    foreach (var fc in basin.FordCenters)
                        if (bp.DistanceSquaredTo(fc) < bridgeMinFromFord * bridgeMinFromFord) { tooClose = true; break; }
                    if (tooClose) continue;
                    foreach (var eb in basin.Bridges)
                        if (bp.DistanceSquaredTo(eb.Center) < bridgeMinFromBridge * bridgeMinFromBridge) { tooClose = true; break; }
                    if (tooClose) continue;

                    int segI = 0;
                    while (segI < m - 2 && arcLen[segI + 1] < ba) segI++;
                    float segSpan = MathF.Max(0.001f, arcLen[segI + 1] - arcLen[segI]);
                    float st = Math.Clamp((ba - arcLen[segI]) / segSpan, 0.0f, 1.0f);
                    float hw = Mathf.Lerp(hws[segI], hws[segI + 1], st);
                    if (hw < 2.6f || hw > 11.5f) continue;
                    float reachSlope = MathF.Abs(surfs[segI] - surfs[segI + 1]) / segSpan;
                    if (reachSlope > 0.075f) continue;
                    float surf = Mathf.Lerp(surfs[segI], surfs[segI + 1], st);
                    var tan = pts[segI + 1] - pts[segI];
                    tan = tan.LengthSquared() > 0.0001f ? tan.Normalized() : Vector2.Down;
                    var crossAxis = new Vector2(-tan.Y, tan.X);

                    basin.Bridges.Add(new TerrainField.BridgeDef
                    {
                        Center = bp,
                        HalfLength = hw + 6.0f,
                        HalfWidth = hw >= 4.2f ? 5.0f : 4.2f,
                        Axis = crossAxis,
                        Normal = tan,
                        DeckHeight = surf + 0.56f,
                        IsStone = hw >= 4.0f,
                    });
                }
            }

            var bendBias = BuildThalwegBias(pts, arcLen, basin.ConfluencePoints);
            for (int i = 0; i < m - 1; i++)
            {
                // Partition ownership strictly by segment midpoint so overlapping basin halos emit ZERO duplicate segments!
                var mid = (pts[i] + pts[i + 1]) * 0.5f;
                if (mid.X < bMinX || mid.X >= bMaxX || mid.Y < bMinY || mid.Y >= bMaxY) continue;

                float s0 = surfs[i];
                float s1 = surfs[i + 1];
                if (s1 > s0 + 0.001f) basin.UphillSegments++;
                s1 = MathF.Min(s0, s1);
                RegisterFlatSegment(bucketBuilders, pts[i], pts[i + 1], hws[i], hws[i + 1], s0, s1, vFord[i], vFord[i + 1], bendBias[i], bendBias[i + 1]);
            }
        }

        foreach (var (cc, list) in bucketBuilders)
            basin.ChunkFlatBuckets[cc] = list.ToArray();

        return basin;
    }

    private static List<int> BuildDownstreamToUpstreamOrder(int total, int[] receiver, byte[] isRiver, float[] filled)
    {
        var nodes = new List<int>(total / 6);
        for (int u = 0; u < total; u++)
            if (isRiver[u] == 1) nodes.Add(u);

        // Sort lowest filled elevation first, then run topological fixup for any re-routed edges
        nodes.Sort((a, b) => filled[a].CompareTo(filled[b]));
        var inStack = new byte[total];
        var done = new byte[total];
        var order = new List<int>(nodes.Count);

        void Visit(int u)
        {
            if (done[u] != 0 || inStack[u] != 0) return;
            inStack[u] = 1;
            int r = receiver[u];
            if (r != -1 && isRiver[r] == 1) Visit(r);
            inStack[u] = 0;
            done[u] = 1;
            order.Add(u);
        }

        for (int i = 0; i < nodes.Count; i++)
            Visit(nodes[i]);
        return order;
    }

    private static Vector2 ComputeDownstreamDir(int startCell, int[] receiver, byte[] isRiver, Vector2[] nodePos, int lookAhead)
    {
        int curr = startCell;
        for (int s = 0; s < lookAhead; s++)
        {
            int nxt = receiver[curr];
            if (nxt == -1 || isRiver[nxt] == 0) break;
            curr = nxt;
        }
        var d = nodePos[curr] - nodePos[startCell];
        return d.LengthSquared() > 0.01f ? d.Normalized() : Vector2.Zero;
    }

    private static bool IsNearAnyLake(List<LakeDef> lakes, Vector2 p, float extraPad)
    {
        for (int i = 0; i < lakes.Count; i++)
        {
            float r = lakes[i].Radius + extraPad;
            if (p.DistanceSquaredTo(lakes[i].Center) < r * r) return true;
        }
        return false;
    }

    /// <summary>
    /// Emits 3-4 overlapping organic smooth lobes at mirror-flat lakeSurfH into the river SDF bucket
    /// so highland tarns and lowland basin lakes seamlessly blend with inflow streams &amp; B-style water optics.
    /// </summary>
    private void RegisterOrganicLake(
        Dictionary<Vector2I, List<float>> buckets,
        Vector2I coord, int salt, Vector2 center, float baseRadius, float lakeSurfH)
    {
        float mainAng = HashUnit(coord, salt * 37 + 1) * Mathf.Tau;
        var axis = new Vector2(MathF.Cos(mainAng), MathF.Sin(mainAng));
        var perp = new Vector2(-axis.Y, axis.X);

        // Core elongated lake body
        var p0 = center - axis * (baseRadius * 0.48f);
        var p1 = center + axis * (baseRadius * 0.52f);
        RegisterFlatSegment(buckets, p0, p1, baseRadius * 0.86f, baseRadius * 0.78f, lakeSurfH, lakeSurfH, 0.0f, 0.0f, 0.0f, 0.0f, zeroFlow: true);

        // Two natural coves / lobes offset organically to avoid looking like a geometric circle
        float sideA = (HashUnit(coord, salt * 53 + 7) - 0.5f) * 2.0f;
        var c1a = center + axis * (baseRadius * 0.15f) + perp * (baseRadius * 0.36f * MathF.Sign(sideA == 0 ? 1 : sideA));
        var c1b = c1a + axis * (baseRadius * 0.42f) + perp * (baseRadius * 0.16f * MathF.Sign(sideA == 0 ? 1 : sideA));
        RegisterFlatSegment(buckets, c1a, c1b, baseRadius * 0.64f, baseRadius * 0.52f, lakeSurfH, lakeSurfH, 0.0f, 0.0f, 0.0f, 0.0f, zeroFlow: true);

        var c2a = center - axis * (baseRadius * 0.22f) - perp * (baseRadius * 0.28f * MathF.Sign(sideA == 0 ? 1 : sideA));
        var c2b = c2a - axis * (baseRadius * 0.36f);
        RegisterFlatSegment(buckets, c2a, c2b, baseRadius * 0.58f, baseRadius * 0.48f, lakeSurfH, lakeSurfH, 0.0f, 0.0f, 0.0f, 0.0f, zeroFlow: true);
    }

    private static float[] BuildThalwegBias(List<Vector2> pts, float[] arcLen, List<Vector2> confluences)
    {
        int count = pts.Count;
        var curvature = new float[count];
        for (int i = 1; i < count - 1; i++)
        {
            var incoming = (pts[i] - pts[i - 1]).Normalized();
            var outgoing = (pts[i + 1] - pts[i]).Normalized();
            float stepM = (arcLen[i + 1] - arcLen[i - 1]) * 0.5f;
            curvature[i] = Math.Clamp(incoming.Cross(outgoing) * 18.0f / MathF.Max(stepM, 1.0f), -1.0f, 1.0f);
        }
        var previous = new float[count];
        for (int passIndex = 0; passIndex < 2; passIndex++)
        {
            Array.Copy(curvature, previous, count);
            for (int i = 1; i < count - 1; i++)
                curvature[i] = previous[i - 1] * 0.25f + previous[i] * 0.5f + previous[i + 1] * 0.25f;
        }
        for (int i = 1; i < count - 1; i++)
        {
            float nodeDist = MathF.Min(arcLen[i], arcLen[count - 1] - arcLen[i]);
            foreach (var junction in confluences)
                nodeDist = MathF.Min(nodeDist, pts[i].DistanceTo(junction));
            curvature[i] *= -0.44f * Mathf.SmoothStep(0.0f, 15.0f, nodeDist);
        }
        return curvature;
    }

    private void SmoothAndMeanderChain(
        ref List<Vector2> pts, ref List<float> hws, ref List<float> surfs, ref List<float> accs,
        Vector2? mergeTrunkDir)
    {
        if (pts.Count == 2)
        {
            pts = new List<Vector2> { pts[0], pts[0].Lerp(pts[1], 0.5f), pts[1] };
            hws = new List<float> { hws[0], Mathf.Lerp(hws[0], hws[1], 0.5f), hws[1] };
            surfs = new List<float> { surfs[0], Mathf.Lerp(surfs[0], surfs[1], 0.5f), surfs[1] };
            accs = new List<float> { accs[0], Mathf.Lerp(accs[0], accs[1], 0.5f), accs[1] };
        }

        // Pre-relax any sharp 90° D8 grid kinks before Chaikin
        RelaxSharpBends(pts, passes: 2);
        ChaikinPass(ref pts, ref hws, ref surfs, ref accs, 3);
        ResampleChainUniform(ref pts, ref hws, ref surfs, ref accs, SplineTargetSpacingM);

        int m = pts.Count;
        if (m >= 5)
        {
            var arc = new float[m];
            for (int i = 1; i < m; i++)
                arc[i] = arc[i - 1] + pts[i - 1].DistanceTo(pts[i]);
            float totalLen = arc[m - 1];
            if (totalLen > 40.0f)
            {
                var perturbed = new List<Vector2>(pts);
                float baseMaxAmp = Math.Clamp(totalLen * 0.085f, 5.5f, 18.0f);
                float taperStart = MathF.Min(45.0f, totalLen * 0.30f);
                float taperEnd = mergeTrunkDir.HasValue ? MathF.Min(72.0f, totalLen * 0.42f) : taperStart;
                float phaseS = HashWorldUnit((int)MathF.Round(pts[0].X * 0.1f), (int)MathF.Round(pts[0].Y * 0.1f), 7919) * Mathf.Tau;
                float waveK = Mathf.Tau / Math.Clamp(totalLen * 0.65f, 125.0f, 230.0f);

                for (int i = 1; i < m - 1; i++)
                {
                    var tVec = pts[i + 1] - pts[i - 1];
                    float tLen = tVec.Length();
                    if (tLen < 1e-4f) continue;
                    var nrm = new Vector2(-tVec.Y / tLen, tVec.X / tLen);
                    float env = Mathf.SmoothStep(0.0f, taperStart, arc[i])
                              * Mathf.SmoothStep(0.0f, taperEnd, totalLen - arc[i]);
                    // Mountain-adaptive meander: rivers hug true valley bottoms tightly in mountains
                    // and sweep into wide graceful curves ONLY out on alluvial plains!
                    float localH = _drainageSampler != null ? _drainageSampler(pts[i]) : 4.0f;
                    float plainAllow = 1.0f - Mathf.SmoothStep(6.0f, 14.5f, localH) * 0.88f;
                    float nVal = _meanderNoise.GetNoise2D(pts[i].X, pts[i].Y);
                    float sVal = MathF.Sin(arc[i] * waveK + phaseS) * 0.50f + nVal * 0.65f;
                    perturbed[i] = pts[i] + nrm * (sVal * baseMaxAmp * env * plainAllow);
                }
                pts = perturbed;
                ChaikinPass(ref pts, ref hws, ref surfs, ref accs, 2);
                ResampleChainUniform(ref pts, ref hws, ref surfs, ref accs, SplineTargetSpacingM);
            }
        }

        // Final gentle bend relaxation on interior vertices BEFORE confluence Y-merge so we never undo the tangent!
        RelaxSharpBends(pts, passes: 2);

        // Hermite Y-Junction Confluence Alignment:
        // Guarantee the final ~45-65m entering a confluence aligns smoothly with the downstream trunk (22°~58° Y-merge, NEVER hooked!)
        if (mergeTrunkDir.HasValue && pts.Count >= 3)
        {
            ApplySmoothConfluenceMerge(pts, mergeTrunkDir.Value);
        }
    }

    private static void ApplySmoothConfluenceMerge(List<Vector2> pts, Vector2 trunkDir)
    {
        int m = pts.Count;
        int spanIdx = Math.Min(5, m - 2); // ~55m approach zone
        int startIdx = m - 1 - spanIdx;
        if (startIdx < 0) return;

        var pStart = pts[startIdx];
        var pEnd = pts[m - 1];
        var chord = pEnd - pStart;
        float chordLen = chord.Length();
        if (chordLen < 4.0f) return;

        var inTan = startIdx >= 1 ? (pts[startIdx] - pts[startIdx - 1]) : chord;
        inTan = inTan.LengthSquared() > 0.01f ? inTan.Normalized() : chord.Normalized();

        // Compute ideal downstream-aligned merge tangent (32° off trunkDir on the tributary's approach side -> natural Y-junction!)
        var chordDir = chord / chordLen;
        float cross = trunkDir.Cross(chordDir);
        float side = cross >= 0.0f ? 1.0f : -1.0f;
        var perp = new Vector2(-trunkDir.Y * side, trunkDir.X * side);
        var idealEndTan = (trunkDir * 0.85f + perp * 0.53f).Normalized();

        // Always enforce smooth Y-alignment whenever natural incoming tangent exceeds ~50° (dot < 0.64)
        var currentEndTan = pEnd - pts[m - 2];
        float curDot = currentEndTan.LengthSquared() > 0.01f ? currentEndTan.Normalized().Dot(trunkDir) : 0.0f;
        if (curDot >= 0.64f) return;

        var m0 = inTan * (chordLen * 0.82f);
        var m1 = idealEndTan * (chordLen * 0.96f);

        for (int k = 1; k < spanIdx; k++)
        {
            float t = (float)k / spanIdx;
            float t2 = t * t;
            float t3 = t2 * t;
            float h00 = 2.0f * t3 - 3.0f * t2 + 1.0f;
            float h10 = t3 - 2.0f * t2 + t;
            float h01 = -2.0f * t3 + 3.0f * t2;
            float h11 = t3 - t2;
            pts[startIdx + k] = h00 * pStart + h10 * m0 + h01 * pEnd + h11 * m1;
        }
        // Final safety clamp on penultimate vertex so even very short chains strictly meet trunk at <= 58°!
        var finalSeg = pEnd - pts[m - 2];
        float finalLen = finalSeg.Length();
        if (finalLen > 0.1f && (finalSeg / finalLen).Dot(trunkDir) < 0.55f)
            pts[m - 2] = pEnd - idealEndTan * finalLen;
    }

    private static void RelaxSharpBends(List<Vector2> pts, int passes)
    {
        int m = pts.Count;
        if (m < 4) return;
        for (int pass = 0; pass < passes; pass++)
        {
            for (int i = 1; i < m - 1; i++)
            {
                var v0 = pts[i] - pts[i - 1];
                var v1 = pts[i + 1] - pts[i];
                float l0 = v0.Length(), l1 = v1.Length();
                if (l0 < 0.1f || l1 < 0.1f) continue;
                float dot = (v0 / l0).Dot(v1 / l1);
                // Relax any bend sharper than ~35° (dot < 0.82), strongly smoothing acute kinks!
                if (dot < 0.82f)
                {
                    float w = Mathf.Lerp(0.18f, 0.45f, Mathf.SmoothStep(0.82f, 0.10f, dot));
                    var mid = (pts[i - 1] + pts[i + 1]) * 0.5f;
                    pts[i] = pts[i].Lerp(mid, w);
                }
            }
        }
    }

    private static void ChaikinPass(ref List<Vector2> pts, ref List<float> hws, ref List<float> surfs, ref List<float> accs, int passes)
    {
        for (int p = 0; p < passes; p++)
        {
            int m = pts.Count;
            if (m < 3) break;
            var nPts = new List<Vector2>(m * 2) { pts[0] };
            var nHws = new List<float>(m * 2) { hws[0] };
            var nSurfs = new List<float>(m * 2) { surfs[0] };
            var nAccs = new List<float>(m * 2) { accs[0] };
            for (int i = 0; i < m - 1; i++)
            {
                var p0 = pts[i];
                var p1 = pts[i + 1];
                if (i > 0)
                {
                    nPts.Add(p0.Lerp(p1, 0.25f));
                    nHws.Add(Mathf.Lerp(hws[i], hws[i + 1], 0.25f));
                    nSurfs.Add(Mathf.Lerp(surfs[i], surfs[i + 1], 0.25f));
                    nAccs.Add(Mathf.Lerp(accs[i], accs[i + 1], 0.25f));
                }
                if (i < m - 2)
                {
                    nPts.Add(p0.Lerp(p1, 0.75f));
                    nHws.Add(Mathf.Lerp(hws[i], hws[i + 1], 0.75f));
                    nSurfs.Add(Mathf.Lerp(surfs[i], surfs[i + 1], 0.75f));
                    nAccs.Add(Mathf.Lerp(accs[i], accs[i + 1], 0.75f));
                }
            }
            nPts.Add(pts[m - 1]);
            nHws.Add(hws[m - 1]);
            nSurfs.Add(surfs[m - 1]);
            nAccs.Add(accs[m - 1]);
            pts = nPts;
            hws = nHws;
            surfs = nSurfs;
            accs = nAccs;
        }
    }

    private static void ResampleChainUniform(ref List<Vector2> pts, ref List<float> hws, ref List<float> surfs, ref List<float> accs, float targetStep)
    {
        int m = pts.Count;
        if (m < 2) return;
        var arc = new float[m];
        for (int i = 1; i < m; i++)
            arc[i] = arc[i - 1] + pts[i - 1].DistanceTo(pts[i]);
        float totalLen = arc[m - 1];
        if (totalLen < targetStep * 1.25f) return;

        int segCnt = Math.Max(2, (int)MathF.Round(totalLen / targetStep));
        float stepM = totalLen / segCnt;
        var oPts = new List<Vector2>(segCnt + 1);
        var oHws = new List<float>(segCnt + 1);
        var oSurfs = new List<float>(segCnt + 1);
        var oAccs = new List<float>(segCnt + 1);

        oPts.Add(pts[0]); oHws.Add(hws[0]); oSurfs.Add(surfs[0]); oAccs.Add(accs[0]);
        int cursor = 0;
        for (int k = 1; k < segCnt; k++)
        {
            float targetD = k * stepM;
            while (cursor < m - 2 && arc[cursor + 1] < targetD) cursor++;
            float span = MathF.Max(1e-4f, arc[cursor + 1] - arc[cursor]);
            float t = Math.Clamp((targetD - arc[cursor]) / span, 0.0f, 1.0f);
            oPts.Add(pts[cursor].Lerp(pts[cursor + 1], t));
            oHws.Add(Mathf.Lerp(hws[cursor], hws[cursor + 1], t));
            oSurfs.Add(Mathf.Lerp(surfs[cursor], surfs[cursor + 1], t));
            oAccs.Add(Mathf.Lerp(accs[cursor], accs[cursor + 1], t));
        }
        oPts.Add(pts[m - 1]); oHws.Add(hws[m - 1]); oSurfs.Add(surfs[m - 1]); oAccs.Add(accs[m - 1]);
        pts = oPts; hws = oHws; surfs = oSurfs; accs = oAccs;
    }

    private static Vector2 InterpChainPos(List<Vector2> pts, float[] arcLen, float targetArc)
    {
        int m = pts.Count;
        for (int i = 0; i < m - 1; i++)
        {
            if (targetArc >= arcLen[i] && targetArc <= arcLen[i + 1])
            {
                float span = MathF.Max(0.001f, arcLen[i + 1] - arcLen[i]);
                return pts[i].Lerp(pts[i + 1], (targetArc - arcLen[i]) / span);
            }
        }
        return pts[m - 1];
    }

    // Calibrated for 32m grid (accum ~58 mountain creek -> 2.4m half-width; accum ~600+ grand river -> 9.4m half-width)
    private static float AccumToHalfWidth(float acc) =>
        Math.Clamp(0.65f + 0.44f * MathF.Pow(MathF.Max(acc, 1.0f), 0.43f), 2.3f, 9.4f);

    private static void RegisterFlatSegment(
        Dictionary<Vector2I, List<float>> buckets,
        Vector2 pA, Vector2 pB,
        float hw0, float hw1,
        float surf0, float surf1,
        float ford0, float ford1,
        float bias0, float bias1,
        bool zeroFlow = false)
    {
        float abx = pB.X - pA.X;
        float aby = pB.Y - pA.Y;
        float lsq = abx * abx + aby * aby;
        float segLen = MathF.Sqrt(lsq);
        if (segLen < 0.25f) return;
        float invLsq = 1.0f / MathF.Max(lsq, 1e-6f);
        float dirX = zeroFlow ? 0.0f : (abx / segLen);
        float dirY = zeroFlow ? 0.0f : (aby / segLen);
        float minX = MathF.Min(pA.X, pB.X);
        float maxX = MathF.Max(pA.X, pB.X);
        float minY = MathF.Min(pA.Y, pB.Y);
        float maxY = MathF.Max(pA.Y, pB.Y);

        float pad = ValleyInfluencePadM + MathF.Max(hw0, hw1);
        int minCx = (int)MathF.Floor((minX - pad) / CoarseCellM);
        int maxCx = (int)MathF.Floor((maxX + pad) / CoarseCellM);
        int minCy = (int)MathF.Floor((minY - pad) / CoarseCellM);
        int maxCy = (int)MathF.Floor((maxY + pad) / CoarseCellM);

        for (int cy = minCy; cy <= maxCy; cy++)
        {
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                var cc = new Vector2I(cx, cy);
                if (!buckets.TryGetValue(cc, out var fb))
                {
                    fb = new List<float>(SegFlatStride * 4);
                    buckets[cc] = fb;
                }
                fb.Add(pA.X); fb.Add(pA.Y);
                fb.Add(abx); fb.Add(aby);
                fb.Add(invLsq);
                fb.Add(dirX); fb.Add(dirY);
                fb.Add(hw0); fb.Add(hw1);
                fb.Add(surf0); fb.Add(surf1);
                fb.Add(ford0); fb.Add(ford1);
                fb.Add(minX); fb.Add(maxX); fb.Add(minY); fb.Add(maxY);
                fb.Add(bias0); fb.Add(bias1);
            }
        }
    }

    private static Vector2 GridToWorld(Vector2 bOrigin, int gx, int gy) =>
        new(bOrigin.X + (gx - HydroPad) * HydroStepM, bOrigin.Y + (gy - HydroPad) * HydroStepM);

    private static int HeapPush(int[] hIdx, float[] hVal, int sz, int idx, float val)
    {
        int i = sz;
        hIdx[i] = idx;
        hVal[i] = val;
        sz++;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (hVal[p] <= hVal[i]) break;
            (hIdx[p], hIdx[i]) = (hIdx[i], hIdx[p]);
            (hVal[p], hVal[i]) = (hVal[i], hVal[p]);
            i = p;
        }
        return sz;
    }

    private static int HeapPop(int[] hIdx, float[] hVal, int sz)
    {
        sz--;
        if (sz <= 0) return 0;
        hIdx[0] = hIdx[sz];
        hVal[0] = hVal[sz];
        int i = 0;
        while (true)
        {
            int l = (i << 1) + 1;
            int r = l + 1;
            int smallest = i;
            if (l < sz && hVal[l] < hVal[smallest]) smallest = l;
            if (r < sz && hVal[r] < hVal[smallest]) smallest = r;
            if (smallest == i) break;
            (hIdx[i], hIdx[smallest]) = (hIdx[smallest], hIdx[i]);
            (hVal[i], hVal[smallest]) = (hVal[smallest], hVal[i]);
            i = smallest;
        }
        return sz;
    }

    private float HashUnit(Vector2I coord, int salt)
    {
        long h = ((long)coord.X * 374761393L) ^ ((long)coord.Y * 668265263L) ^ ((long)SeedValue * 1442695041L) ^ ((long)salt * 2246822519L);
        h = (h ^ (h >> 13)) * 1274126177L;
        h ^= h >> 16;
        return (h & 0x7FFFFFL) / (float)0x7FFFFF;
    }

    private float HashWorldUnit(int wx, int wy, int salt)
    {
        long h = ((long)wx * 374761393L) ^ ((long)wy * 668265263L) ^ ((long)SeedValue * 1442695041L) ^ ((long)salt * 2246822519L);
        h = (h ^ (h >> 13)) * 1274126177L;
        h ^= h >> 16;
        return (h & 0x7FFFFFL) / (float)0x7FFFFF;
    }
}
