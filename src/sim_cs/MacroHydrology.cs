using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Stage 5.0 True Mountain-First L1 Hydrology Engine (pure C# simulation, zero Node/render deps).
/// - Coupled to L0 MacroDrainageGrid for bit-exact cross-basin BoundaryPortals (0/N boundary dead-ends!).
/// - Strict DAG topology stabilization: D8 -> Y-Confluence re-routing -> Lake truncation -> FULL accumFinal recomputation -> dead downstream pruning!
/// - 5-tier tactical river hierarchy (Tier 1: 2.2~3.2m mountain creeks up to Tier 5: 22~34m grand rivers),
///   modulated by discharge, slope, and valley confinement.
/// - Tier-adaptive steep mountain slopes (up to 35% on Tier 1 creeks -> flows directly down mountain slopes
///   without bulldozing flat trenches!).
/// - Strictly monotonic downhill WaterSurfaceH across every segment AND every boundary portal.
/// - Contour-fitted mirror-flat lakes stored in dedicated ChunkLakeBuckets (0.000m internal height variance, 0 flow!).
/// </summary>
public partial class MacroHydrology : RefCounted
{
    public const float BasinSizeM = 1536.0f;
    public const float CoarseCellM = 64.0f;       // Chunk bucket key size (matches TerrainField.ChunkSizeM)
    public const float HydroStepM = 32.0f;        // 32m local hydrological resolution
    public const int CoreCells = 48;              // 48 * 32m = 1536m
    public const int GridN = CoreCells + 1;       // 49x49 = 2401 cells (boundary cells lie EXACTLY on 1536m seams!)
    public const int MaxCachedBasins = 16;

    public const float OutletBaseH = 2.0f;
    // 5-tier discharge thresholds (in 32m-cell orographic runoff units):
    //   Tier 1 Mountain Creek (2.2~3.2m):   28 .. 75
    //   Tier 2 Small Tributary (3.2~6.0m):  75 .. 190
    //   Tier 3 Medium Tributary (6~12m):   190 .. 440
    //   Tier 4 Main River (12~22m):        440 .. 980
    //   Tier 5 Grand Trunk (22~34m):       980+
    public const float MinCreekAccum = 28.0f;
    public const float TributaryAccumThreshold = MinCreekAccum;
    public const float TrunkAccumThreshold = 440.0f;
    public const float ValleyInfluencePadM = 96.0f;
    // Stride 21: pA(2), ab(2), invLsq(1), dir(2), hw(2), surf(2), ford(2), bbox(4), bias(2), chainId(1), slope(1)
    public const int SegFlatStride = 21;
    public const int SegBiasStart = 17;
    public const int SegChainIdOffset = 19;
    public const int SegSlopeOffset = 20;
    // Stride 13: cx, cy, surfH, depth, maxR, r0..r7 (8 polar contour radii every 45 deg)
    public const int LakeFlatStride = 13;

    public const float SplineTargetSpacingM = 11.0f;
    public const float FordSpacingM = 310.0f;
    public const float FordMinDistM = 230.0f;
    public const float FordCoreHalfLenM = 7.0f;
    public const float FordRampLenM = 30.0f;
    public const float FordWidenRatio = 0.18f;

    private static readonly int[] D8Dx = { -1, 1, 0, 0, -1, 1, -1, 1 };
    private static readonly int[] D8Dy = { 0, 0, -1, 1, -1, -1, 1, 1 };
    private static readonly float[] D8Dist =
    {
        HydroStepM, HydroStepM, HydroStepM, HydroStepM,
        HydroStepM * 1.41421356f, HydroStepM * 1.41421356f, HydroStepM * 1.41421356f, HydroStepM * 1.41421356f,
    };

    public sealed class LakeDef
    {
        public Vector2 Center;
        public float Radius;
        public float SurfaceH;
        public float Depth;
        public float[] Radii8 = new float[8];
        public bool IsHighland;
        public bool IsTerminal;
    }

    public sealed class MacroBasin
    {
        public Vector2I Coord;
        public Vector2 Origin;
        public readonly Dictionary<Vector2I, float[]> ChunkFlatBuckets = new();
        public readonly Dictionary<Vector2I, float[]> ChunkLakeBuckets = new();
        public readonly List<Vector2> ConfluencePoints = new();
        public readonly List<Vector2> FordCenters = new();
        public readonly List<TerrainField.BridgeDef> Bridges = new();
        public readonly List<LakeDef> Lakes = new();
        public readonly List<MacroDrainageGrid.BoundaryPortal> Portals = new();
        public int UphillSegments;
        public int HookedConfluences;
        public float MaxConfluenceAngleDeg;
        public float MinWidthM = 999.0f;
        public float MaxWidthM;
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
    private readonly MacroDrainageGrid _l0;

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
        _l0 = new MacroDrainageGrid(seed, drainageSampler, _macroNoise, _detailNoise);
    }

    public void ClearCache()
    {
        _basins.Clear();
        _l0.ClearCache();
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
        float pad = ValleyInfluencePadM + 36.0f + CoarseCellM * 0.5f;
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

    public float[] GetFlatLakesForChunk(Vector2I chunkCoord)
    {
        float cxM = (chunkCoord.X + 0.5f) * CoarseCellM;
        float cyM = (chunkCoord.Y + 0.5f) * CoarseCellM;
        float pad = 110.0f + CoarseCellM * 0.5f;
        var bMin = WorldToBasinCoord(new Vector2(cxM - pad, cyM - pad));
        var bMax = WorldToBasinCoord(new Vector2(cxM + pad, cyM + pad));

        if (bMin == bMax)
        {
            var basin = GetOrBuildBasin(bMin);
            return basin.ChunkLakeBuckets.TryGetValue(chunkCoord, out var lb) ? lb : Array.Empty<float>();
        }

        var merged = new List<float>();
        for (int by = bMin.Y; by <= bMax.Y; by++)
        {
            for (int bx = bMin.X; bx <= bMax.X; bx++)
            {
                var basin = GetOrBuildBasin(new Vector2I(bx, by));
                if (basin.ChunkLakeBuckets.TryGetValue(chunkCoord, out var lb))
                    merged.AddRange(lb);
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

        const int n = GridN; // 49x49 -> cells 0..48 lie EXACTLY on [Origin, Origin + 1536m]
        const int total = n * n;

        // ---------------------------------------------------------------------
        // 1. FETCH CANONICAL L0 CROSS-BASIN PORTALS + EVALUATE TRUE MOUNTAIN DEM
        // ---------------------------------------------------------------------
        var portals = _l0.GetBasinPortals(coord);
        basin.Portals.AddRange(portals);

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
                float baseDem = _l0.EvalMacroDem(wp, out float up);
                // On flat lowlands (up < 10m), gently guide L1 drainage along L0's strictly monotone continental
                // water surface so lowland Entry Portals NEVER get diverted sideways to a higher Exit Portal!
                float lowW = 1.0f - Mathf.SmoothStep(5.0f, 10.0f, up);
                float l0Guide = lowW > 0.01f ? _l0.SampleContinentalSurfH(wp) : baseDem;
                dem[idx] = Mathf.Lerp(baseDem, l0Guide + 1.2f, lowW * 0.55f);
                trueUpland[idx] = up;
            }
        }

        // Bind L0 Entry & Exit Portals strictly onto exact perimeter grid cells (zero seam offset!)
        var isEntryPortal = new byte[total];
        var isExitPortal = new byte[total];
        var entryAccum = new float[total];
        var exitPortalAccum = new float[total];
        var portalSurfH = new float[total];
        var portalFlowDir = new Vector2[total];
        int exitPortalCount = 0;

        for (int pi = 0; pi < portals.Count; pi++)
        {
            var pt = portals[pi];
            int gx = Math.Clamp((int)MathF.Round((pt.EdgePos.X - basin.Origin.X) / HydroStepM), 0, n - 1);
            int gy = Math.Clamp((int)MathF.Round((pt.EdgePos.Y - basin.Origin.Y) / HydroStepM), 0, n - 1);
            // Snap strictly onto the intended edge side
            if (pt.EdgeSide == 0) gx = 0;
            else if (pt.EdgeSide == 1) gx = n - 1;
            else if (pt.EdgeSide == 2) gy = 0;
            else gy = n - 1;
            int idx = gy * n + gx;

            if (pt.IsEntry)
            {
                if (isExitPortal[idx] != 0) continue; // Exit takes precedence if rare corner clash
                isEntryPortal[idx] = 1;
                entryAccum[idx] += pt.AccumL1;
                portalSurfH[idx] = pt.WaterSurfaceH;
                portalFlowDir[idx] = pt.FlowDir;
            }
            else
            {
                isEntryPortal[idx] = 0;
                entryAccum[idx] = 0.0f;
                isExitPortal[idx] = 1;
                exitPortalAccum[idx] += pt.AccumL1;
                portalSurfH[idx] = pt.WaterSurfaceH;
                portalFlowDir[idx] = pt.FlowDir;
                exitPortalCount++;
            }
        }

        // ---------------------------------------------------------------------
        // 2. PRIORITY-FLOOD SEEDED STRICTLY FROM L0 EXIT PORTALS
        //    Guarantees EVERY river reaching a 1536m boundary exits through a canonical
        //    L0 Portal shared identically with the downstream neighbor -> ZERO seam dead-ends!
        // ---------------------------------------------------------------------
        var filled = new float[total];
        var depressionDepth = new float[total];
        var visited = new byte[total];
        var heapIdx = new int[total + 8];
        var heapVal = new float[total + 8];
        int heapSz = 0;

        if (exitPortalCount > 0)
        {
            for (int idx = 0; idx < total; idx++)
            {
                if (isExitPortal[idx] == 0) continue;
                visited[idx] = 1;
                // Anchor exit portal at its L0 portal surface elevation, with tiny discharge preference so major trunks
                // drain through major Exit Portals rather than being hijacked by a tiny adjacent Tier 1 creek portal.
                float qBias = MathF.Log10(1.0f + exitPortalAccum[idx]) * 0.25f;
                filled[idx] = portalSurfH[idx] - qBias;
                heapSz = HeapPush(heapIdx, heapVal, heapSz, idx, filled[idx]);
            }
        }
        else
        {
            // Rare pure highland dome with zero L0 exit portals: seed lowest non-entry perimeter cell
            int lowestP = 0;
            float lowestH = float.PositiveInfinity;
            for (int gy = 0; gy < n; gy++)
            {
                for (int gx = 0; gx < n; gx++)
                {
                    if (gx != 0 && gx != n - 1 && gy != 0 && gy != n - 1) continue;
                    int idx = gy * n + gx;
                    if (isEntryPortal[idx] != 0) continue;
                    if (dem[idx] < lowestH) { lowestH = dem[idx]; lowestP = idx; }
                }
            }
            visited[lowestP] = 1;
            filled[lowestP] = dem[lowestP];
            isExitPortal[lowestP] = 1;
            portalSurfH[lowestP] = MathF.Max(OutletBaseH, trueUpland[lowestP] - 1.2f);
            heapSz = HeapPush(heapIdx, heapVal, heapSz, lowestP, filled[lowestP]);
        }

        var orderAsc = new int[total];
        int orderCnt = 0;
        while (heapSz > 0)
        {
            int u = heapIdx[0];
            float uH = heapVal[0];
            heapSz = HeapPop(heapIdx, heapVal, heapSz);
            orderAsc[orderCnt++] = u;

            int ux = u % n, uy = u / n;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI], ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                int v = ny * n + nx;
                if (visited[v] != 0) continue;
                visited[v] = 1;
                // Strictly keep interior creeks off non-portal perimeter edges so rivers ONLY touch 1536m borders at L0 Portals!
                bool vNonPortalEdge = (nx == 0 || nx == n - 1 || ny == 0 || ny == n - 1) && isExitPortal[v] == 0 && isEntryPortal[v] == 0;
                float edgeBias = vNonPortalEdge ? 250.0f : 0.0f;
                float minH = uH + (dI < 4 ? 0.0025f : 0.00354f);
                float vh = MathF.Max(dem[v] + edgeBias, minH);
                filled[v] = vh;
                depressionDepth[v] = MathF.Max(0.0f, vh - (dem[v] + edgeBias));
                heapSz = HeapPush(heapIdx, heapVal, heapSz, v, vh);
            }
        }

        // ---------------------------------------------------------------------
        // 3. D8 STEEPEST-DESCENT RECEIVER + INITIAL ACCUMULATION (WITH L0 ENTRY INJECTION)
        // ---------------------------------------------------------------------
        var receiver = new int[total];
        Array.Fill(receiver, -1);
        for (int u = 0; u < total; u++)
        {
            if (isExitPortal[u] != 0) continue; // Exit portals terminate inside this basin and continue in neighbor!
            int ux = u % n, uy = u / n;
            bool uOnEdge = ux == 0 || ux == n - 1 || uy == 0 || uy == n - 1;
            bool uIsEntry = isEntryPortal[u] != 0;
            // Non-portal perimeter cells NEVER participate in river drainage
            if (uOnEdge && !uIsEntry) continue;
            float uh = filled[u];
            float bestSlope = 0.0f;
            int bestV = -1;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI], ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                int v = ny * n + nx;
                bool vOnEdge = nx == 0 || nx == n - 1 || ny == 0 || ny == n - 1;
                // NO river cell may ever step onto a non-portal perimeter edge (rivers ONLY exit via canonical L0 Exit Portals!)
                if (vOnEdge && isExitPortal[v] == 0) continue;
                // Non-entry cells never flow backward into an entry portal
                if (isEntryPortal[v] != 0 && !uIsEntry) continue;
                float drop = uh - filled[v];
                if (drop > 0.0f)
                {
                    float sl = drop / D8Dist[dI];
                    if (sl > bestSlope) { bestSlope = sl; bestV = v; }
                }
            }
            // Fallback for entry portal if all strict-interior neighbors were slightly higher in filled: pick lowest interior neighbor!
            if (bestV == -1 && uIsEntry)
            {
                float lowestH = float.PositiveInfinity;
                for (int dI = 0; dI < 8; dI++)
                {
                    int nx = ux + D8Dx[dI], ny = uy + D8Dy[dI];
                    if (nx <= 0 || nx >= n - 1 || ny <= 0 || ny >= n - 1) continue;
                    int v = ny * n + nx;
                    if (filled[v] < lowestH) { lowestH = filled[v]; bestV = v; }
                }
            }
            receiver[u] = bestV;
        }

        // Guarantee EVERY Entry Portal drains strictly to a LOWER Exit Portal (never a higher neighboring exit!):
        // Process Entry Portals in ASCENDING portalSurfH order so lower portals establish valid paths first
        // and higher portals can safely join them without ever creating a cycle or uphill jump.
        var forcedTerminalLakeCells = new List<int>();
        var entryPortalList = new List<int>();
        for (int u = 0; u < total; u++)
            if (isEntryPortal[u] != 0) entryPortalList.Add(u);
        entryPortalList.Sort((a, b) => portalSurfH[a].CompareTo(portalSurfH[b]));

        var protectedPortalPath = new byte[total];
        foreach (int u in entryPortalList)
        {
            float entryH = portalSurfH[u];
            int cur = u, g = 0, exitNode = -1;
            while (cur != -1 && g++ < total)
            {
                if (isExitPortal[cur] != 0) { exitNode = cur; break; }
                cur = receiver[cur];
            }
            bool alreadyValid = (exitNode != -1 && portalSurfH[exitNode] <= entryH - 0.14f)
                             || (exitNode == -1 && cur == -1); // Already reaches an interior terminal lake!
            if (alreadyValid)
            {
                cur = u; g = 0;
                while (cur != -1 && g++ < total) { protectedPortalPath[cur] = 1; cur = receiver[cur]; }
                continue;
            }

            // Mark all cells currently draining cleanly to an Exit Portal strictly lower than entryH (and NOT via u)
            var validDrain = new byte[total];
            int validCount = 0;
            for (int v = 0; v < total; v++)
            {
                if (v == u) continue;
                int p = v, pg = 0, pExit = -1;
                bool hitsU = false;
                while (p != -1 && pg++ < total)
                {
                    if (p == u) { hitsU = true; break; }
                    if (isExitPortal[p] != 0) { pExit = p; break; }
                    p = receiver[p];
                }
                if (!hitsU && pExit != -1 && portalSurfH[pExit] <= entryH - 0.14f)
                {
                    validDrain[v] = 1;
                    validCount++;
                }
            }

            if (validCount > 0)
            {
                var dist = new float[total];
                var parent = new int[total];
                var seen = new byte[total];
                Array.Fill(dist, float.PositiveInfinity);
                Array.Fill(parent, -1);
                var pqIdx = new int[total * 2 + 8];
                var pqVal = new float[total * 2 + 8];
                int pqSz = 0;
                dist[u] = 0.0f;
                pqSz = HeapPush(pqIdx, pqVal, pqSz, u, 0.0f);

                int hitTarget = -1;
                while (pqSz > 0)
                {
                    int a = pqIdx[0];
                    float da = pqVal[0];
                    pqSz = HeapPop(pqIdx, pqVal, pqSz);
                    if (seen[a] != 0) continue;
                    seen[a] = 1;
                    if (a != u && validDrain[a] != 0) { hitTarget = a; break; }

                    int ax = a % n, ay = a / n;
                    for (int dI = 0; dI < 8; dI++)
                    {
                        int nx = ax + D8Dx[dI], ny = ay + D8Dy[dI];
                        if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                        int b = ny * n + nx;
                        if (seen[b] != 0) continue;
                        if (isEntryPortal[b] != 0) continue;
                        if (protectedPortalPath[b] != 0 && validDrain[b] == 0) continue;
                        bool bEdge = nx == 0 || nx == n - 1 || ny == 0 || ny == n - 1;
                        if (bEdge && validDrain[b] == 0) continue;
                        float elevPen = MathF.Max(0.0f, trueUpland[b] - entryH) * 2.5f;
                        float l0Pen = MathF.Max(0.0f, _l0.SampleContinentalSurfH(cellPos[b]) - entryH) * 4.0f;
                        float nd = da + D8Dist[dI] * (1.0f + elevPen * 0.06f + l0Pen * 0.08f);
                        if (nd < dist[b])
                        {
                            dist[b] = nd;
                            parent[b] = a;
                            pqSz = HeapPush(pqIdx, pqVal, pqSz, b, nd);
                        }
                    }
                }

                if (hitTarget != -1)
                {
                    int node = hitTarget;
                    int safety = 0;
                    while (node != u && parent[node] != -1 && safety++ < total)
                    {
                        int prev = parent[node];
                        receiver[prev] = node;
                        node = prev;
                    }
                    cur = u; g = 0;
                    while (cur != -1 && g++ < total) { protectedPortalPath[cur] = 1; cur = receiver[cur]; }
                    continue;
                }
            }

            // No lower Exit Portal exists in this basin -> terminate gracefully at lowest interior basin cell as a lowland lake
            int bestSink = -1;
            float bestSinkDem = float.PositiveInfinity;
            cur = u; g = 0;
            while (cur != -1 && g++ < 36)
            {
                int cx = cur % n, cy = cur / n;
                if (cx >= 4 && cx <= n - 5 && cy >= 4 && cy <= n - 5 && trueUpland[cur] < bestSinkDem)
                {
                    bestSinkDem = trueUpland[cur];
                    bestSink = cur;
                }
                cur = receiver[cur];
            }
            // Fallback for corner entry portals whose short path exits before reaching [4..n-5]: allow [1..n-2]
            if (bestSink == -1)
            {
                cur = receiver[u]; g = 0;
                while (cur != -1 && g++ < 36)
                {
                    int cx = cur % n, cy = cur / n;
                    if (cx >= 1 && cx <= n - 2 && cy >= 1 && cy <= n - 2 && trueUpland[cur] < bestSinkDem)
                    {
                        bestSinkDem = trueUpland[cur];
                        bestSink = cur;
                    }
                    cur = receiver[cur];
                }
            }
            if (bestSink != -1)
            {
                receiver[bestSink] = -1;
                forcedTerminalLakeCells.Add(bestSink);
                cur = u; g = 0;
                while (cur != -1 && g++ < total) { protectedPortalPath[cur] = 1; cur = receiver[cur]; }
            }
        }

        var localRunoff = new float[total];
        for (int u = 0; u < total; u++)
            localRunoff[u] = 1.0f + Mathf.SmoothStep(7.0f, 22.0f, trueUpland[u]) * 2.4f;

        // First accumulation pass (for topology selection & Y-merge primary stem detection)
        var accum = new float[total];
        RecomputeAccumulation(total, receiver, localRunoff, entryAccum, filled, accum);

        var isRiver = new byte[total];
        for (int u = 0; u < total; u++)
            if (accum[u] >= MinCreekAccum || isEntryPortal[u] != 0) isRiver[u] = 1;

        // Subtle organic interior jitter (+-4.2m); ZERO jitter on boundary perimeter & portal cells!
        var nodePos = new Vector2[total];
        for (int gy = 0; gy < n; gy++)
        {
            for (int gx = 0; gx < n; gx++)
            {
                int idx = gy * n + gx;
                var baseP = cellPos[idx];
                if (gx > 0 && gx < n - 1 && gy > 0 && gy < n - 1)
                {
                    int wqx = (int)MathF.Round(baseP.X / HydroStepM);
                    int wqy = (int)MathF.Round(baseP.Y / HydroStepM);
                    float jx = (HashWorldUnit(wqx, wqy, 17) - 0.5f) * 8.4f;
                    float jy = (HashWorldUnit(wqx, wqy, 31) - 0.5f) * 8.4f;
                    baseP += new Vector2(jx, jy);
                }
                nodePos[idx] = baseP;
            }
        }

        // ---------------------------------------------------------------------
        // 4. TOPOLOGY STABILIZATION PHASE:
        //    (A) Y-Confluence Graph Re-Routing (eliminates barbed >75° angles)
        //    (B) Natural Lake Detection & Safe Terminal Truncation
        //    (C) MANDATORY FULL RECOMPUTATION of accum[] & isRiver[] on the FINAL DAG!
        // ---------------------------------------------------------------------
        var inDeg = new int[total];
        var mainIncoming = new int[total];
        RebuildInDegreeAndMainStem(total, receiver, isRiver, accum, inDeg, mainIncoming);

        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0 || isEntryPortal[u] != 0 || isExitPortal[u] != 0 || protectedPortalPath[u] != 0) continue;
            int c = receiver[u];
            if (c == -1 || isRiver[c] == 0 || inDeg[c] < 2 || mainIncoming[c] == u) continue;

            var trunkDir = ComputeDownstreamDir(c, receiver, isRiver, nodePos, 3);
            if (trunkDir.LengthSquared() < 0.01f) continue;
            var inDir = nodePos[c] - nodePos[u];
            if (inDir.LengthSquared() < 1.0f) continue;
            float dot = inDir.Normalized().Dot(trunkDir);
            if (dot >= 0.34f) continue;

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
                if (candDot > bestDot && filled[u] > filled[probe] - 0.15f && !WouldCreateCycle(u, probe, receiver))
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

        // Recompute accumulation immediately after Y-merge re-routing BEFORE lake selection!
        RecomputeAccumulation(total, receiver, localRunoff, entryAccum, filled, accum);

        // Identify cells that carry cross-basin portal flow so we NEVER truncate a cross-basin river!
        var onPortalPath = new byte[total];
        for (int u = 0; u < total; u++)
        {
            if (isEntryPortal[u] == 0) continue;
            int cur = u, g = 0;
            while (cur != -1 && g++ < total)
            {
                onPortalPath[cur] = 1;
                cur = receiver[cur];
            }
        }
        // Also protect direct feeders of major Exit Portals (accum >= 80) from terminal starvation
        var feedsExitPortal = new byte[total];
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            int cur = u, g = 0;
            while (cur != -1 && g++ < total)
            {
                if (isExitPortal[cur] != 0) { feedsExitPortal[u] = 1; break; }
                cur = receiver[cur];
            }
        }

        // Select 0-2 natural lakes per basin (contour-fitted Highland Tarn & Lowland Basin Lake)
        var lakeCells = new List<(int Cell, float BaseRadius, bool IsHighland, bool IsTerminal)>();
        float coreMinX = basin.Origin.X + 145.0f;
        float coreMaxX = basin.Origin.X + BasinSizeM - 145.0f;
        float coreMinY = basin.Origin.Y + 145.0f;
        float coreMaxY = basin.Origin.Y + BasinSizeM - 145.0f;

        int bestHighCell = -1;
        float bestHighScore = 0.0f;
        int bestLowCell = -1;
        float bestLowScore = 0.0f;

        for (int gy = 4; gy < n - 4; gy++)
        {
            for (int gx = 4; gx < n - 4; gx++)
            {
                int idx = gy * n + gx;
                var wp = nodePos[idx];
                if (wp.X < coreMinX || wp.X > coreMaxX || wp.Y < coreMinY || wp.Y > coreMaxY) continue;
                if (wp.LengthSquared() < 190.0f * 190.0f) continue;

                float uh = trueUpland[idx];
                float dep = depressionDepth[idx];
                float acc = accum[idx];
                if (acc < 32.0f) continue;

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
                float bowlRelief = rimSum * 0.125f - uh;

                if (uh >= 8.5f && uh <= 28.0f && rimHigher >= 5 && (dep >= 0.12f || bowlRelief >= 2.2f))
                {
                    float score = dep * 3.0f + bowlRelief * 0.85f + MathF.Min(acc, 140.0f) * 0.015f;
                    if (score > bestHighScore) { bestHighScore = score; bestHighCell = idx; }
                }
                else if (uh < 7.8f && acc >= 95.0f && (dep >= 0.06f || (inDeg[idx] >= 2 && bowlRelief >= 0.35f)))
                {
                    float score = dep * 4.0f + MathF.Min(acc, 360.0f) * 0.012f + (inDeg[idx] >= 2 ? 1.2f : 0.0f) + bowlRelief * 0.6f;
                    if (score > bestLowScore) { bestLowScore = score; bestLowCell = idx; }
                }
            }
        }

        if (bestHighCell != -1 && bestHighScore > 2.0f)
        {
            float r = 20.0f + HashUnit(coord, bestHighCell * 13 + 5) * 10.0f;
            bool canTerm = onPortalPath[bestHighCell] == 0 && feedsExitPortal[bestHighCell] == 0 && depressionDepth[bestHighCell] >= 0.55f;
            lakeCells.Add((bestHighCell, r, true, canTerm));
        }
        if (bestLowCell != -1 && bestLowScore > 1.35f)
        {
            bool farEnough = true;
            foreach (var lc in lakeCells)
                if (nodePos[lc.Cell].DistanceSquaredTo(nodePos[bestLowCell]) < 460.0f * 460.0f) { farEnough = false; break; }
            if (farEnough)
            {
                float r = 28.0f + HashUnit(coord, bestLowCell * 19 + 11) * 12.0f;
                bool canTerm = onPortalPath[bestLowCell] == 0 && feedsExitPortal[bestLowCell] == 0 && depressionDepth[bestLowCell] >= 0.45f;
                lakeCells.Add((bestLowCell, r, false, canTerm));
            }
        }

        var isTerminalLakeCell = new byte[total];
        var isAnyLakeCell = new byte[total];
        foreach (int fc in forcedTerminalLakeCells)
        {
            bool dup = false;
            foreach (var lc in lakeCells) if (lc.Cell == fc) { dup = true; break; }
            if (!dup) lakeCells.Add((fc, 28.0f, trueUpland[fc] >= 8.5f, true));
        }
        foreach (var lc in lakeCells)
        {
            isAnyLakeCell[lc.Cell] = 1;
            if (lc.IsTerminal)
            {
                isTerminalLakeCell[lc.Cell] = 1;
                receiver[lc.Cell] = -1;
            }
        }

        // MANDATORY FINAL ACCUMULATION & RIVER MASK RECOMPUTATION AFTER ALL RE-ROUTING & LAKE TRUNCATIONS!
        RecomputeAccumulation(total, receiver, localRunoff, entryAccum, filled, accum);
        Array.Clear(isRiver);
        for (int u = 0; u < total; u++)
        {
            if (accum[u] >= MinCreekAccum || isEntryPortal[u] != 0)
                isRiver[u] = 1;
        }
        // Ensure every active river cell propagates isRiver=1 all the way to its exit/terminal lake
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            int cur = receiver[u], g = 0;
            while (cur != -1 && g++ < total)
            {
                if (isRiver[cur] == 1) break;
                isRiver[cur] = 1;
                cur = receiver[cur];
            }
        }
        // Prune enclosed mountain ridge-tunneling headwaters (where Priority-Flood had to flood >4m deep
        // to spill over a high mountain barrier -> real creeks originate on open slopes, never boring through 60m peaks!)
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0 || onPortalPath[u] != 0 || isEntryPortal[u] != 0) continue;
            if (accum[u] < 110.0f && depressionDepth[u] > 4.0f)
                isRiver[u] = 0;
        }
        // Re-propagate isRiver from active headwaters/entry portals downstream
        var activeRiver = new byte[total];
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            int cur = u, g = 0;
            while (cur != -1 && g++ < total)
            {
                if (activeRiver[cur] == 1) break;
                activeRiver[cur] = 1;
                cur = receiver[cur];
            }
        }
        Array.Copy(activeRiver, isRiver, total);
        RebuildInDegreeAndMainStem(total, receiver, isRiver, accum, inDeg, mainIncoming);

        // ---------------------------------------------------------------------
        // 5. AUTHORITATIVE MONOTONE WATER SURFACE ELEVATION (anchored to BOTH Exit & Entry L0 Portals!)
        //    - First propagate strict downstream ceiling from every Entry Portal so L1 NEVER climbs above
        //      an upstream neighbor's Exit Portal surface height (eliminates ALL cross-seam uphill jumps!).
        //    - Then climb strictly upstream from Exit Portals hugging true mountain slopes (allowing waterfalls!).
        // ---------------------------------------------------------------------
        var surfH = new float[total];
        Array.Fill(surfH, OutletBaseH);
        var outOrder = BuildDownstreamToUpstreamOrder(total, receiver, isRiver, filled);

        var surfCeiling = new float[total];
        Array.Fill(surfCeiling, float.PositiveInfinity);
        for (int u = 0; u < total; u++)
            if (isEntryPortal[u] != 0 && isRiver[u] != 0)
                surfCeiling[u] = portalSurfH[u];
        // Propagate Entry Portal ceilings strictly downstream (upstream -> downstream = reverse of outOrder)
        for (int k = outOrder.Count - 1; k >= 0; k--)
        {
            int u = outOrder[k];
            if (float.IsPositiveInfinity(surfCeiling[u])) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0) continue;
            float stepM = MathF.Max(16.0f, nodePos[u].DistanceTo(nodePos[r]));
            float minDrop = stepM * MacroDrainageGrid.TierMinSlopeL1(accum[u]);
            float childCap = surfCeiling[u] - minDrop;
            if (childCap < surfCeiling[r]) surfCeiling[r] = childCap;
        }

        // First assign Exit Portal base elevations, then climb upstream respecting surfCeiling!
        for (int k = 0; k < outOrder.Count; k++)
        {
            int u = outOrder[k];
            int r = receiver[u];
            float acc = accum[u];
            float cutDepth = MacroDrainageGrid.TierCutDepth(acc);
            float targetSurf = MathF.Max(OutletBaseH, trueUpland[u] - cutDepth);
            if (!float.IsPositiveInfinity(surfCeiling[u]))
                targetSurf = MathF.Min(targetSurf, surfCeiling[u]);

            if (isExitPortal[u] != 0)
            {
                surfH[u] = portalSurfH[u];
            }
            else if (r == -1 || isRiver[r] == 0)
            {
                surfH[u] = targetSurf;
            }
            else
            {
                float stepM = MathF.Max(16.0f, nodePos[u].DistanceTo(nodePos[r]));
                float minRise = stepM * MacroDrainageGrid.TierMinSlopeL1(acc);
                float maxRise = stepM * MacroDrainageGrid.TierMaxSlope(acc);
                float rise = Math.Clamp(targetSurf - surfH[r], minRise, maxRise);
                float h = surfH[r] + rise;
                if (!float.IsPositiveInfinity(surfCeiling[u]))
                    h = MathF.Min(h, MathF.Max(surfH[r] + 0.005f, surfCeiling[u]));
                surfH[u] = h;
            }
        }

        // Exact Entry Portal seam reconciliation:
        // Every Entry Portal is guaranteed to drain to a strictly lower Exit Portal (delta >= 0.14m) or terminal lake.
        // Using a gentle 0.0015m/cell floor (<=0.12m across 80 cells) ensures 100% strict monotonicity without
        // ever overshooting the Exit Portal elevation -> 0 graphUphill, 0.000m seam jump!
        const float minCellDrop = 0.0015f;
        for (int u = 0; u < total; u++)
        {
            if (isEntryPortal[u] == 0 || isRiver[u] == 0) continue;
            float entryCap = portalSurfH[u];
            if (surfH[u] <= entryCap + 0.005f)
            {
                int r0 = receiver[u];
                if (r0 != -1 && isRiver[r0] == 1 && entryCap >= surfH[r0] + minCellDrop)
                    surfH[u] = entryCap;
                continue;
            }
            var path = new List<int> { u };
            int cur = receiver[u], g = 0;
            while (cur != -1 && isRiver[cur] == 1 && g++ < total)
            {
                path.Add(cur);
                if (surfH[cur] < entryCap - minCellDrop * (path.Count + 2) || isExitPortal[cur] != 0) break;
                cur = receiver[cur];
            }
            int endIdx = path[^1];
            float endH = isExitPortal[endIdx] != 0
                ? surfH[endIdx]
                : MathF.Min(surfH[endIdx], MathF.Max(OutletBaseH * 0.9f, entryCap - minCellDrop * (path.Count - 1)));
            for (int pi = 0; pi < path.Count - 1; pi++)
            {
                float t = (float)pi / Math.Max(1, path.Count - 1);
                float targetH = Mathf.Lerp(entryCap, endH, t);
                if (surfH[path[pi]] > targetH) surfH[path[pi]] = targetH;
            }
            surfH[u] = entryCap;
        }
        // Final strict monotone guarantee on the DAG (upstream-to-downstream ceiling + downstream-to-upstream floor):
        for (int pass = 0; pass < 4; pass++)
        {
            for (int k = outOrder.Count - 1; k >= 0; k--)
            {
                int u = outOrder[k];
                int r = receiver[u];
                if (r == -1 || isRiver[r] == 0) continue;
                if (surfH[r] > surfH[u] - minCellDrop && isExitPortal[r] == 0)
                    surfH[r] = MathF.Max(OutletBaseH * 0.85f, surfH[u] - minCellDrop);
            }
            for (int k = 0; k < outOrder.Count; k++)
            {
                int u = outOrder[k];
                int r = receiver[u];
                if (r == -1 || isRiver[r] == 0) continue;
                if (surfH[u] < surfH[r] + minCellDrop && isEntryPortal[u] == 0)
                    surfH[u] = surfH[r] + minCellDrop;
            }
        }
        // Final exact pass: if any non-portal cell right before an Exit Portal dipped below Exit Portal, pull linearly from nearest upstream anchor
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0) continue;
            if (surfH[u] < surfH[r] + 0.0005f)
            {
                if (isEntryPortal[u] == 0) surfH[u] = surfH[r] + minCellDrop;
                else if (isExitPortal[r] == 0) surfH[r] = surfH[u] - minCellDrop;
            }
        }

        // Precompute cell half-width from FINAL accum, real slope, and valley confinement,
        // then enforce confluence non-narrowing invariant (downstream hw >= max incoming hw * 1.03)!
        var cellHw = new float[total];
        var cellSlope = new float[total];
        for (int k = outOrder.Count - 1; k >= 0; k--)
        {
            int u = outOrder[k];
            int r = receiver[u];
            float sl = 0.004f;
            if (r != -1 && isRiver[r] == 1)
            {
                float dist = MathF.Max(12.0f, nodePos[u].DistanceTo(nodePos[r]));
                sl = MathF.Max(0.001f, (surfH[u] - surfH[r]) / dist);
            }
            cellSlope[u] = sl;
            float canyonConfine = Mathf.SmoothStep(4.5f, 16.0f, MathF.Max(0.0f, trueUpland[u] - surfH[u]));
            cellHw[u] = ComputeHalfWidth(accum[u], sl, canyonConfine);
        }
        // Upstream-to-downstream pass enforcing strict non-narrowing across merges & along reaches
        for (int k = outOrder.Count - 1; k >= 0; k--)
        {
            int u = outOrder[k];
            int r = receiver[u];
            if (r != -1 && isRiver[r] == 1)
            {
                float mult = inDeg[r] >= 2 ? 1.04f : 1.0f;
                float req = MathF.Min(17.0f, cellHw[u] * mult);
                if (cellHw[r] < req) cellHw[r] = req;
            }
        }

        // Identify cells whose 32m neighbor carries a different/parallel river channel so meander & jitter
        // NEVER swing one river channel into an adjacent channel at a different elevation!
        var nearParallelChannel = new byte[total];
        for (int gy = 1; gy < n - 1; gy++)
        {
            for (int gx = 1; gx < n - 1; gx++)
            {
                int u = gy * n + gx;
                if (isRiver[u] == 0) continue;
                for (int dI = 0; dI < 8; dI++)
                {
                    int v = (gy + D8Dy[dI]) * n + (gx + D8Dx[dI]);
                    if (isRiver[v] == 0) continue;
                    if (receiver[u] == v || receiver[v] == u) continue;
                    if (MathF.Abs(surfH[u] - surfH[v]) > 0.20f || cellHw[u] + cellHw[v] > 15.0f)
                    {
                        nearParallelChannel[u] = 1;
                        nodePos[u] = cellPos[u];
                        break;
                    }
                }
            }
        }

        // Record true confluence points
        for (int u = 0; u < total; u++)
            if (isRiver[u] == 1 && inDeg[u] >= 2) basin.ConfluencePoints.Add(nodePos[u]);

        var bucketBuilders = new Dictionary<Vector2I, List<float>>();
        var lakeBucketBuilders = new Dictionary<Vector2I, List<float>>();

        // Build contour-fitted mirror-flat lakes into dedicated ChunkLakeBuckets (0.000m variance, 0 flow!)
        // Clamp each lake's polar contour away from any unrelated nearby river cell at a different elevation
        // so a lake disk NEVER overlaps and drags down an adjacent passing stream!
        foreach (var lc in lakeCells)
        {
            if (isRiver[lc.Cell] == 0) continue; // Skip lakes whose headwater was pruned (prevents ghost OutletBaseH=2.0m lakes on mountains!)
            var center = nodePos[lc.Cell];
            float lakeSurf = surfH[lc.Cell];
            float lakeDepth = lc.IsHighland ? 2.15f : 2.65f;
            var radii8 = FitLakeContourRadii(center, lc.BaseRadius, lakeSurf);
            int lcx = lc.Cell % n, lcy = lc.Cell / n;
            for (int dy = -3; dy <= 3; dy++)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    int nx = lcx + dx, ny = lcy + dy;
                    if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                    int nb = ny * n + nx;
                    if (nb == lc.Cell || isRiver[nb] == 0) continue;
                    if (MathF.Abs(surfH[nb] - lakeSurf) <= 0.35f) continue;
                    // Check if nb drains directly into lc.Cell (an inflow creek is allowed to enter the lake cleanly!)
                    int tr = receiver[nb], tg = 0;
                    bool feedsLake = false;
                    while (tr != -1 && tg++ < 4) { if (tr == lc.Cell) { feedsLake = true; break; } tr = receiver[tr]; }
                    if (feedsLake) continue;
                    var delta = nodePos[nb] - center;
                    float dist = delta.Length();
                    float maxAllowed = MathF.Max(8.0f, dist - cellHw[nb] - 10.0f);
                    float ang = MathF.Atan2(delta.Y, delta.X);
                    if (ang < 0.0f) ang += MathF.Tau;
                    int sec = ((int)MathF.Round(ang * (8.0f / MathF.Tau))) & 7;
                    radii8[sec] = MathF.Min(radii8[sec], maxAllowed);
                    radii8[(sec + 7) & 7] = MathF.Min(radii8[(sec + 7) & 7], maxAllowed + 4.0f);
                    radii8[(sec + 1) & 7] = MathF.Min(radii8[(sec + 1) & 7], maxAllowed + 4.0f);
                }
            }
            float maxR = 0.0f;
            float minR = float.PositiveInfinity;
            for (int ri = 0; ri < 8; ri++)
            {
                if (radii8[ri] > maxR) maxR = radii8[ri];
                if (radii8[ri] < minR) minR = radii8[ri];
            }
            // Also keep lake compact enough so all 8 sectors stay organic (no thin slivers pinched by nearby rivers)
            if (minR < 11.0f && !lc.IsTerminal) continue;
            for (int ri = 0; ri < 8; ri++)
                radii8[ri] = MathF.Min(radii8[ri], minR * 1.85f);
            maxR = 0.0f;
            for (int ri = 0; ri < 8; ri++) if (radii8[ri] > maxR) maxR = radii8[ri];

            var lakeDef = new LakeDef
            {
                Center = center,
                Radius = maxR,
                SurfaceH = lakeSurf,
                Depth = lakeDepth,
                Radii8 = radii8,
                IsHighland = lc.IsHighland,
                IsTerminal = lc.IsTerminal,
            };
            basin.Lakes.Add(lakeDef);
            RegisterFlatLake(lakeBucketBuilders, lakeDef);
        }

        // ---------------------------------------------------------------------
        // 6. EXTRACT CHAINS, HERMITE Y-MERGE, STRICT MONOTONICITY & BRIDGES/FORDS
        // ---------------------------------------------------------------------
        int nextChainId = 1;
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            bool isChainStart = (inDeg[u] == 0) || (inDeg[u] >= 2) || (isEntryPortal[u] != 0) || (isAnyLakeCell[u] != 0);
            if (!isChainStart) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0) continue;

            var pts = new List<Vector2>();
            var hws = new List<float>();
            var surfs = new List<float>();
            var accs = new List<float>();
            bool hasParallelNeighbor = nearParallelChannel[u] != 0;
            int curr = u;
            int endNode = u;
            int guard = 0;
            while (curr != -1 && isRiver[curr] == 1 && guard++ < total)
            {
                if (nearParallelChannel[curr] != 0) hasParallelNeighbor = true;
                pts.Add(nodePos[curr]);
                hws.Add(cellHw[curr]);
                surfs.Add(surfH[curr]);
                accs.Add(accum[curr]);
                endNode = curr;
                int nxt = receiver[curr];
                if (nxt == -1 || isRiver[nxt] == 0) break;
                curr = nxt;
                if (inDeg[curr] >= 2 || isAnyLakeCell[curr] != 0 || isExitPortal[curr] != 0)
                {
                    if (nearParallelChannel[curr] != 0) hasParallelNeighbor = true;
                    pts.Add(nodePos[curr]);
                    hws.Add(cellHw[curr]);
                    surfs.Add(surfH[curr]);
                    accs.Add(accum[curr]);
                    endNode = curr;
                    break;
                }
            }
            if (pts.Count < 2) continue;

            // Prune ultra-short interior stub twigs (< 64m), NEVER pruning cross-basin portal chains!
            float rawLen = 0.0f;
            for (int i = 1; i < pts.Count; i++) rawLen += pts[i - 1].DistanceTo(pts[i]);
            bool touchesPortal = isEntryPortal[u] != 0 || isExitPortal[endNode] != 0;
            if (!touchesPortal && inDeg[u] == 0 && rawLen < 64.0f) continue;

            bool endsAtConfluence = inDeg[endNode] >= 2 && receiver[endNode] != -1 && isRiver[receiver[endNode]] == 1;
            Vector2? mergeTrunkDir = null;
            if (endsAtConfluence)
            {
                var td = ComputeDownstreamDir(endNode, receiver, isRiver, nodePos, 3);
                if (td.LengthSquared() > 0.01f) mergeTrunkDir = td;
            }
            bool lockStart = isEntryPortal[u] != 0;
            bool lockEnd = isExitPortal[endNode] != 0;
            Vector2? startPortalDir = lockStart && portalFlowDir[u].LengthSquared() > 0.01f ? portalFlowDir[u] : null;
            Vector2? endPortalDir = lockEnd && portalFlowDir[endNode].LengthSquared() > 0.01f ? portalFlowDir[endNode] : null;

            SmoothAndMeanderChain(ref pts, ref hws, ref surfs, ref accs, mergeTrunkDir, lockStart, lockEnd, startPortalDir, endPortalDir, hasParallelNeighbor);
            int m = pts.Count;
            if (m < 2) continue;

            // Enforce EXACT start/end surface heights anchored to the strictly monotone DAG surfH[]
            // (so ALL chains meeting at any confluence or portal share the EXACT SAME elevation to the mm!)
            surfs[0] = surfH[u];
            surfs[m - 1] = surfH[endNode];
            float totalDrop = surfs[0] - surfs[m - 1];
            if (totalDrop <= 0.002f)
            {
                // Degenerate flat reach: exact linear monotone fall from surfs[0] to surfs[m-1]
                for (int i = 1; i < m - 1; i++)
                    surfs[i] = Mathf.Lerp(surfs[0], surfs[m - 1], (float)i / (m - 1));
            }
            else
            {
                float avgStepDrop = totalDrop / (m - 1);
                float floorStep = MathF.Min(0.004f, avgStepDrop * 0.5f);
                for (int i = m - 2; i >= 1; i--)
                {
                    float segDist = pts[i].DistanceTo(pts[i + 1]);
                    float minDrop = MathF.Min(MathF.Max(floorStep, segDist * MacroDrainageGrid.TierMinSlopeL1(accs[i])), avgStepDrop * 0.85f);
                    if (surfs[i] < surfs[i + 1] + minDrop)
                        surfs[i] = surfs[i + 1] + minDrop;
                }
                if (surfs[1] >= surfs[0] - floorStep * 0.5f)
                {
                    for (int i = 1; i < m - 1; i++)
                        surfs[i] = Mathf.Lerp(surfs[0], surfs[m - 1], (float)i / (m - 1));
                }
                else
                {
                    for (int i = 1; i < m - 1; i++)
                    {
                        float maxAllowed = surfs[i - 1] - floorStep * 0.5f;
                        if (surfs[i] > maxAllowed) surfs[i] = maxAllowed;
                        if (surfs[i] < surfs[m - 1] + floorStep * 0.5f * (m - 1 - i))
                            surfs[i] = Mathf.Lerp(surfs[0], surfs[m - 1], (float)i / (m - 1));
                    }
                }
            }
            // Enforce non-decreasing width downstream along chain
            for (int i = 1; i < m; i++)
                if (hws[i] < hws[i - 1] * 0.98f) hws[i] = hws[i - 1];

            // Record confluence alignment telemetry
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

            // Strategic fords ONLY on Tier 3+ rivers (Tier 1-2 are already shallowly wadeable!)
            var fordArcs = new List<float>();
            float maxAcc = accs[m - 1];
            if (totalLen >= 110.0f && maxAcc >= 190.0f)
            {
                float cursor = MathF.Min(totalLen * 0.48f, 115.0f + HashUnit(coord, ((int)pts[0].X) ^ ((int)pts[0].Y)) * 95.0f);
                while (cursor < totalLen - 42.0f)
                {
                    var fp = InterpChainPos(pts, arcLen, cursor);
                    if (!IsNearAnyLake(basin.Lakes, fp, 24.0f))
                    {
                        bool tooClose = false;
                        foreach (var existingFc in basin.FordCenters)
                            if (fp.DistanceTo(existingFc) < FordMinDistM) { tooClose = true; break; }
                        if (!tooClose)
                        {
                            fordArcs.Add(cursor);
                            basin.FordCenters.Add(fp);
                        }
                    }
                    cursor += FordSpacingM * (0.88f + 0.28f * HashUnit(coord, (int)cursor * 13));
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
                    hws[i] = MathF.Min(17.0f, hws[i] * (1.0f + FordWidenRatio * ft));
            }

            // Sparse wilderness fallback bridges ONLY on Tier 3~5 rivers (hw >= 2.8m) on gentle reaches!
            const float bridgeSpacing = 240.0f;
            const float bridgeMinFromFord = 60.0f;
            const float bridgeMinFromBridge = 155.0f;
            if (totalLen >= 120.0f && maxAcc >= 165.0f)
            {
                float bCursor = 66.0f + ((uint)GD.Hash(new Vector2I(coord.X * 19 + (int)totalLen, coord.Y * 31 + SeedValue)) % 42u);
                for (float ba = bCursor; ba < totalLen - 48.0f; ba += bridgeSpacing)
                {
                    var bp = InterpChainPos(pts, arcLen, ba);
                    if (bp.LengthSquared() < 48.0f * 48.0f) continue;
                    if (IsNearAnyLake(basin.Lakes, bp, 30.0f)) continue;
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
                    if (hw < 2.8f || hw > 17.5f) continue;
                    float reachSlope = MathF.Abs(surfs[segI] - surfs[segI + 1]) / segSpan;
                    if (reachSlope > 0.075f) continue;
                    float surf = Mathf.Lerp(surfs[segI], surfs[segI + 1], st);
                    var tan = pts[segI + 1] - pts[segI];
                    tan = tan.LengthSquared() > 0.0001f ? tan.Normalized() : Vector2.Down;
                    var crossAxis = new Vector2(-tan.Y, tan.X);

                    basin.Bridges.Add(new TerrainField.BridgeDef
                    {
                        Center = bp,
                        HalfLength = Math.Clamp(hw + 6.5f, 8.5f, 24.5f),
                        HalfWidth = hw >= 5.5f ? 5.2f : 4.4f,
                        Axis = crossAxis,
                        Normal = tan,
                        DeckHeight = surf + 0.62f,
                        IsStone = hw >= 4.2f,
                    });
                }
            }

            int chainId = nextChainId++;
            var bendBias = BuildThalwegBias(pts, arcLen, basin.ConfluencePoints);
            for (int i = 0; i < m - 1; i++)
            {
                float s0 = surfs[i];
                float s1 = surfs[i + 1];
                if (s1 > s0 + 0.001f) basin.UphillSegments++;
                s1 = MathF.Min(s0, s1);
                float segLen = MathF.Max(0.5f, pts[i].DistanceTo(pts[i + 1]));
                float slope = MathF.Max(0.001f, (s0 - s1) / segLen);
                float fullW0 = hws[i] * 2.0f;
                if (fullW0 < basin.MinWidthM) basin.MinWidthM = fullW0;
                if (fullW0 > basin.MaxWidthM) basin.MaxWidthM = fullW0;

                RegisterFlatSegment(bucketBuilders, pts[i], pts[i + 1], hws[i], hws[i + 1], s0, s1, vFord[i], vFord[i + 1], bendBias[i], bendBias[i + 1], chainId, slope);
            }
        }

        foreach (var (cc, list) in bucketBuilders)
            basin.ChunkFlatBuckets[cc] = list.ToArray();
        foreach (var (cc, list) in lakeBucketBuilders)
            basin.ChunkLakeBuckets[cc] = list.ToArray();

        return basin;
    }

    /// <summary>
    /// 5-tier hydraulic half-width (total width 2.2m .. 34.0m):
    ///   Tier 1 Mountain Creek (28..75):    2.2 ~ 3.2m
    ///   Tier 2 Small Tributary (75..190):  3.2 ~ 6.0m
    ///   Tier 3 Medium Tributary (190..440): 6.0 ~ 12.0m
    ///   Tier 4 Main River (440..980):      12.0 ~ 22.0m
    ///   Tier 5 Grand Trunk (980..2400+):   22.0 ~ 34.0m (locked at ~34m!)
    /// Modulated by local slope &amp; canyon confinement so the same discharge flows narrower &amp; deeper
    /// through mountain gorges and spreads wider &amp; gentler across plains.
    /// </summary>
    public static float ComputeHalfWidth(float accL1, float localSlope, float canyonConfine)
    {
        float baseHw;
        if (accL1 <= 95.0f)
            baseHw = Mathf.Lerp(1.42f, 1.78f, Math.Clamp((accL1 - MinCreekAccum) / (95.0f - MinCreekAccum), 0.0f, 1.0f));
        else if (accL1 <= 260.0f)
            baseHw = Mathf.Lerp(1.78f, 3.00f, (accL1 - 95.0f) / 165.0f);
        else if (accL1 <= 720.0f)
            baseHw = Mathf.Lerp(3.00f, 6.00f, (accL1 - 260.0f) / 460.0f);
        else if (accL1 <= 2200.0f)
            baseHw = Mathf.Lerp(6.00f, 11.00f, (accL1 - 720.0f) / 1480.0f);
        else
            baseHw = Mathf.Lerp(11.00f, 17.00f, Math.Clamp((accL1 - 2200.0f) / 4500.0f, 0.0f, 1.0f));

        float slopeMod = MathF.Pow(1.0f + 3.2f * MathF.Max(0.0f, localSlope), -0.18f);
        float canyonMod = Mathf.Lerp(1.0f, 0.80f, Math.Clamp(canyonConfine, 0.0f, 1.0f));
        // Floor at 1.40m half-width (~2.8m full width) so diagonal creeks ALWAYS clear the 2.0m terrain grid cleanly (zero dry beading!)
        return Math.Clamp(baseHw * slopeMod * canyonMod, 1.40f, 17.0f);
    }

    private float[] FitLakeContourRadii(Vector2 center, float baseR, float lakeSurfH)
    {
        var r8 = new float[8];
        for (int i = 0; i < 8; i++)
        {
            float ang = i * (MathF.PI * 0.25f);
            var dir = new Vector2(MathF.Cos(ang), MathF.Sin(ang));
            float bestR = baseR * 0.62f;
            float maxR = baseR * 1.32f;
            for (float d = baseR * 0.55f; d <= maxR; d += 4.5f)
            {
                float h = _drainageSampler != null ? _drainageSampler(center + dir * d) : lakeSurfH + 2.0f;
                if (h > lakeSurfH + 2.4f) break;
                bestR = d;
            }
            r8[i] = Math.Clamp(bestR, baseR * 0.55f, maxR);
        }
        // Smooth circularly so lake shoreline is graceful and organic
        var sm = new float[8];
        for (int i = 0; i < 8; i++)
            sm[i] = r8[(i + 7) & 7] * 0.25f + r8[i] * 0.50f + r8[(i + 1) & 7] * 0.25f;
        return sm;
    }

    private static void RegisterFlatLake(Dictionary<Vector2I, List<float>> buckets, LakeDef lake)
    {
        float pad = lake.Radius + 46.0f;
        int minCx = (int)MathF.Floor((lake.Center.X - pad) / CoarseCellM);
        int maxCx = (int)MathF.Floor((lake.Center.X + pad) / CoarseCellM);
        int minCy = (int)MathF.Floor((lake.Center.Y - pad) / CoarseCellM);
        int maxCy = (int)MathF.Floor((lake.Center.Y + pad) / CoarseCellM);
        for (int cy = minCy; cy <= maxCy; cy++)
        {
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                var cc = new Vector2I(cx, cy);
                if (!buckets.TryGetValue(cc, out var lb))
                {
                    lb = new List<float>(LakeFlatStride * 2);
                    buckets[cc] = lb;
                }
                lb.Add(lake.Center.X);
                lb.Add(lake.Center.Y);
                lb.Add(lake.SurfaceH);
                lb.Add(lake.Depth);
                lb.Add(lake.Radius);
                for (int i = 0; i < 8; i++) lb.Add(lake.Radii8[i]);
            }
        }
    }

    private static void RecomputeAccumulation(
        int total, int[] receiver, float[] localRunoff, float[] entryAccum, float[] filled, float[] outAccum)
    {
        var order = BuildAllDownstreamToUpstreamOrder(total, receiver, filled);
        for (int u = 0; u < total; u++)
            outAccum[u] = localRunoff[u] + entryAccum[u];
        // Propagate strictly from upstream -> downstream (reverse of downstream-to-upstream order!)
        for (int k = order.Count - 1; k >= 0; k--)
        {
            int u = order[k];
            int r = receiver[u];
            if (r != -1) outAccum[r] += outAccum[u];
        }
    }

    private static List<int> BuildAllDownstreamToUpstreamOrder(int total, int[] receiver, float[] filled)
    {
        var inDegAll = new int[total];
        for (int u = 0; u < total; u++)
        {
            int r = receiver[u];
            if (r != -1) inDegAll[r]++;
        }
        // Kahn's topological sort from upstream sources -> downstream sinks, then reverse!
        var queue = new int[total];
        int head = 0, tail = 0;
        for (int u = 0; u < total; u++)
            if (inDegAll[u] == 0) queue[tail++] = u;

        var upToDown = new List<int>(total);
        while (head < tail)
        {
            int u = queue[head++];
            upToDown.Add(u);
            int r = receiver[u];
            if (r != -1)
            {
                inDegAll[r]--;
                if (inDegAll[r] == 0) queue[tail++] = r;
            }
        }
        upToDown.Reverse();
        return upToDown;
    }

    private static void RebuildInDegreeAndMainStem(
        int total, int[] receiver, byte[] isRiver, float[] accum, int[] inDeg, int[] mainIncoming)
    {
        Array.Clear(inDeg);
        Array.Fill(mainIncoming, -1);
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0) continue;
            inDeg[r]++;
            if (mainIncoming[r] == -1 || accum[u] > accum[mainIncoming[r]])
                mainIncoming[r] = u;
        }
    }

    private static bool WouldCreateCycle(int u, int candidateReceiver, int[] receiver)
    {
        int cur = candidateReceiver, guard = 0;
        while (cur != -1 && guard++ < receiver.Length)
        {
            if (cur == u) return true;
            cur = receiver[cur];
        }
        return false;
    }

    private static List<int> BuildDownstreamToUpstreamOrder(int total, int[] receiver, byte[] isRiver, float[] filled)
    {
        var nodes = new List<int>(total / 6);
        for (int u = 0; u < total; u++)
            if (isRiver[u] == 1) nodes.Add(u);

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
        Vector2? mergeTrunkDir, bool lockStart, bool lockEnd,
        Vector2? startPortalDir = null, Vector2? endPortalDir = null, bool dampMeander = false)
    {
        if (pts.Count == 2)
        {
            pts = new List<Vector2> { pts[0], pts[0].Lerp(pts[1], 0.5f), pts[1] };
            hws = new List<float> { hws[0], Mathf.Lerp(hws[0], hws[1], 0.5f), hws[1] };
            surfs = new List<float> { surfs[0], Mathf.Lerp(surfs[0], surfs[1], 0.5f), surfs[1] };
            accs = new List<float> { accs[0], Mathf.Lerp(accs[0], accs[1], 0.5f), accs[1] };
        }

        RelaxSharpBends(pts, passes: 2);
        ChaikinPass(ref pts, ref hws, ref surfs, ref accs, 3);
        ResampleChainUniform(ref pts, ref hws, ref surfs, ref accs, SplineTargetSpacingM);

        int m = pts.Count;
        if (m >= 5 && !dampMeander)
        {
            var arc = new float[m];
            for (int i = 1; i < m; i++)
                arc[i] = arc[i - 1] + pts[i - 1].DistanceTo(pts[i]);
            float totalLen = arc[m - 1];
            if (totalLen > 45.0f)
            {
                var perturbed = new List<Vector2>(pts);
                float baseMaxAmp = Math.Clamp(totalLen * 0.055f, 3.2f, 10.5f);
                float taperStart = lockStart ? MathF.Min(60.0f, totalLen * 0.35f) : MathF.Min(42.0f, totalLen * 0.30f);
                float taperEnd = (mergeTrunkDir.HasValue || lockEnd) ? MathF.Min(72.0f, totalLen * 0.42f) : taperStart;
                float phaseS = HashWorldUnit((int)MathF.Round(pts[0].X * 0.1f), (int)MathF.Round(pts[0].Y * 0.1f), 7919) * Mathf.Tau;
                float waveK = Mathf.Tau / Math.Clamp(totalLen * 0.65f, 130.0f, 240.0f);

                for (int i = 1; i < m - 1; i++)
                {
                    var tVec = pts[i + 1] - pts[i - 1];
                    float tLen = tVec.Length();
                    if (tLen < 1e-4f) continue;
                    var nrm = new Vector2(-tVec.Y / tLen, tVec.X / tLen);
                    float env = Mathf.SmoothStep(0.0f, taperStart, arc[i])
                              * Mathf.SmoothStep(0.0f, taperEnd, totalLen - arc[i]);
                    float localH = _drainageSampler != null ? _drainageSampler(pts[i]) : 4.0f;
                    // Mountain creeks stay strictly locked to real valley slope lines; plains develop graceful river bends
                    float plainAllow = 1.0f - Mathf.SmoothStep(5.8f, 13.5f, localH) * 0.92f;
                    float nVal = _meanderNoise.GetNoise2D(pts[i].X, pts[i].Y);
                    float sVal = MathF.Sin(arc[i] * waveK + phaseS) * 0.50f + nVal * 0.65f;
                    perturbed[i] = pts[i] + nrm * (sVal * baseMaxAmp * env * plainAllow);
                }
                pts = perturbed;
                ChaikinPass(ref pts, ref hws, ref surfs, ref accs, 2);
                ResampleChainUniform(ref pts, ref hws, ref surfs, ref accs, SplineTargetSpacingM);
            }
        }

        RelaxSharpBends(pts, passes: 2);
        // On steep mountain slopes, gently pull smoothed creek interior points downhill toward the true valley thalweg
        // so spline smoothing never cuts sideways across a steep cliff spur!
        if (_drainageSampler != null && pts.Count >= 4)
        {
            for (int i = 1; i < pts.Count - 1; i++)
            {
                if (hws[i] > 2.6f) continue;
                float h0 = _drainageSampler(pts[i]);
                if (h0 < 10.0f) continue;
                var tan = pts[i + 1] - pts[i - 1];
                if (tan.LengthSquared() < 0.01f) continue;
                var nrm = new Vector2(-tan.Y, tan.X).Normalized();
                float bestOff = 0.0f, bestH = h0;
                for (float off = -8.0f; off <= 8.0f; off += 2.0f)
                {
                    if (MathF.Abs(off) < 0.5f) continue;
                    float hc = _drainageSampler(pts[i] + nrm * off);
                    if (hc < bestH - 0.35f) { bestH = hc; bestOff = off; }
                }
                if (MathF.Abs(bestOff) > 0.5f)
                    pts[i] += nrm * (bestOff * 0.65f);
            }
        }
        // Align cross-basin Entry & Exit Portal tangents cleanly with canonical L0 Portal.FlowDir FIRST
        // (exact 1.0 tangent lock on the first/last step so rivers cross every 1536m seam collinearly with ZERO kink!)
        if (startPortalDir.HasValue && pts.Count >= 3)
        {
            var p0 = pts[0];
            float d1 = p0.DistanceTo(pts[1]);
            pts[1] = p0 + startPortalDir.Value * d1;
            if (pts.Count >= 5)
            {
                float d2 = p0.DistanceTo(pts[2]);
                pts[2] = pts[2].Lerp(p0 + startPortalDir.Value * d2, 0.50f);
            }
        }
        if (endPortalDir.HasValue && pts.Count >= 3)
        {
            int last = pts.Count - 1;
            var pEnd = pts[last];
            float d1 = pEnd.DistanceTo(pts[last - 1]);
            pts[last - 1] = pEnd - endPortalDir.Value * d1;
            if (pts.Count >= 5)
            {
                float d2 = pEnd.DistanceTo(pts[last - 2]);
                pts[last - 2] = pts[last - 2].Lerp(pEnd - endPortalDir.Value * d2, 0.50f);
            }
        }
        if (mergeTrunkDir.HasValue)
        {
            if (pts.Count == 2)
            {
                pts.Insert(1, pts[0].Lerp(pts[1], 0.5f));
                hws.Insert(1, Mathf.Lerp(hws[0], hws[1], 0.5f));
                surfs.Insert(1, Mathf.Lerp(surfs[0], surfs[1], 0.5f));
                accs.Insert(1, Mathf.Lerp(accs[0], accs[1], 0.5f));
            }
            if (pts.Count >= 3)
                ApplySmoothConfluenceMerge(pts, mergeTrunkDir.Value);
        }
    }

    private static void ApplySmoothConfluenceMerge(List<Vector2> pts, Vector2 trunkDir)
    {
        int m = pts.Count;
        int spanIdx = Math.Min(3, m - 2);
        int startIdx = m - 1 - spanIdx;
        if (startIdx < 0) return;

        var pStart = pts[startIdx];
        var pEnd = pts[m - 1];
        var chord = pEnd - pStart;
        float chordLen = chord.Length();
        if (chordLen < 4.0f) return;

        var inTan = startIdx >= 1 ? (pts[startIdx] - pts[startIdx - 1]) : chord;
        inTan = inTan.LengthSquared() > 0.01f ? inTan.Normalized() : chord.Normalized();

        var chordDir = chord / chordLen;
        float cross = trunkDir.Cross(chordDir);
        float side = cross >= 0.0f ? 1.0f : -1.0f;
        var perp = new Vector2(-trunkDir.Y * side, trunkDir.X * side);
        // Target crisp ~52° downstream Y-junction so branches unite cleanly without parallel pre-merge ballooning!
        var idealEndTan = (trunkDir * 0.62f + perp * 0.785f).Normalized();

        var currentEndTan = pEnd - pts[m - 2];
        float curDot = currentEndTan.LengthSquared() > 0.01f ? currentEndTan.Normalized().Dot(trunkDir) : 0.0f;
        if (curDot >= 0.50f && curDot <= 0.78f) return;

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

    private static void RegisterFlatSegment(
        Dictionary<Vector2I, List<float>> buckets,
        Vector2 pA, Vector2 pB,
        float hw0, float hw1,
        float surf0, float surf1,
        float ford0, float ford1,
        float bias0, float bias1,
        int chainId, float slope)
    {
        float abx = pB.X - pA.X;
        float aby = pB.Y - pA.Y;
        float lsq = abx * abx + aby * aby;
        float segLen = MathF.Sqrt(lsq);
        if (segLen < 0.25f) return;
        float invLsq = 1.0f / MathF.Max(lsq, 1e-6f);
        float dirX = abx / segLen;
        float dirY = aby / segLen;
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
                fb.Add(chainId);
                fb.Add(slope);
            }
        }
    }

    private static Vector2 GridToWorld(Vector2 bOrigin, int gx, int gy) =>
        new(bOrigin.X + gx * HydroStepM, bOrigin.Y + gy * HydroStepM);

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
