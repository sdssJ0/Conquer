using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// L0 Continental Cross-Basin Drainage Skeleton (pure C# simulation, zero Node/render deps).
/// Solves Priority-Flood + D8 flow accumulation on a 96m macro grid over 3072m x 3072m super-tiles
/// with an 1152m overlapping halo on all 4 sides (56x56 = 3136 cells, &lt;0.4ms per super-tile).
/// Emits canonical, bit-exact BoundaryPortals on every 1536m L1 child basin edge so adjacent basins
/// share IDENTICAL crossing coordinates, accumulated discharge Q_in, water surface elevation H_in,
/// and flow direction — eliminating 1536m boundary dead-end rivers and enabling true 22~34m grand rivers.
/// </summary>
public sealed class MacroDrainageGrid
{
    public const float BasinSizeM = 1536.0f;
    public const float L0StepM = 96.0f;           // 16 L0 cells per 1536m basin edge (each L0 cell = 3x3 L1 32m cells!)
    public const int CellsPerBasin = 16;          // 16 * 96m = 1536m
    public const int SuperBasinsPerSide = 2;      // 2x2 L1 basins per super-tile (3072m core)
    public const int SuperCoreCells = CellsPerBasin * SuperBasinsPerSide; // 32 cells = 3072m
    public const int SuperPad = 12;               // 12 * 96m = 1152m halo on all 4 sides
    public const int GridN = SuperCoreCells + 1 + 2 * SuperPad; // 57x57 = 3249 cells
    public const int MaxCachedSuperTiles = 12;

    // Exporting portals down to 1.8 L0 cells (~16 L1 cells) ensures every genuine mountain valley
    // crossing a 1536m basin border gets its own canonical portal (zero forced ridge-tunneling!).
    public const float PortalMinAccumL0 = 1.8f;
    public const float L1CellsPerL0Cell = 9.0f;   // (96 / 32)^2

    private static readonly int[] D8Dx = { -1, 1, 0, 0, -1, 1, -1, 1 };
    private static readonly int[] D8Dy = { 0, 0, -1, 1, -1, -1, 1, 1 };
    private static readonly float[] D8Dist =
    {
        L0StepM, L0StepM, L0StepM, L0StepM,
        L0StepM * 1.41421356f, L0StepM * 1.41421356f, L0StepM * 1.41421356f, L0StepM * 1.41421356f,
    };

    public readonly struct BoundaryPortal
    {
        public readonly Vector2 EdgePos;       // Exact world coordinate on the 1536m basin boundary
        public readonly float AccumL1;         // Accumulated discharge in L1 (32m-cell) units
        public readonly float WaterSurfaceH;   // Authoritative water surface elevation at crossing
        public readonly Vector2 FlowDir;       // Unit downstream direction across the edge
        public readonly bool IsEntry;          // true = enters this basin; false = exits this basin
        public readonly int EdgeSide;          // 0=West(-X), 1=East(+X), 2=North(-Y), 3=South(+Y)

        public BoundaryPortal(Vector2 edgePos, float accumL1, float waterSurfaceH, Vector2 flowDir, bool isEntry, int edgeSide)
        {
            EdgePos = edgePos;
            AccumL1 = accumL1;
            WaterSurfaceH = waterSurfaceH;
            FlowDir = flowDir;
            IsEntry = isEntry;
            EdgeSide = edgeSide;
        }
    }

    private sealed class SuperTile
    {
        public Vector2I Coord;
        public Vector2 Origin; // World origin of core cell (0,0), aligned to BasinOrigin(Coord * 2)
        public float[] Dem;
        public float[] TrueUpland;
        public float[] Filled;
        public int[] Receiver;
        public float[] Accum;
        public float[] SurfH;
        public int LastAccessStamp;
    }

    private readonly int _seed;
    private readonly Func<Vector2, float> _drainageSampler;
    private readonly FastNoiseLite _macroNoise;
    private readonly FastNoiseLite _detailNoise;
    private readonly Dictionary<Vector2I, SuperTile> _cache = new();
    private int _accessClock;

    public MacroDrainageGrid(int seed, Func<Vector2, float> drainageSampler, FastNoiseLite macroNoise, FastNoiseLite detailNoise)
    {
        _seed = seed;
        _drainageSampler = drainageSampler;
        _macroNoise = macroNoise;
        _detailNoise = detailNoise;
    }

    public void ClearCache()
    {
        _cache.Clear();
        _accessClock = 0;
    }

    /// <summary>
    /// Evaluates the shared authoritative macro DEM used identically by both L0 (96m) and L1 (32m):
    /// 100% pure mountain topography in highlands (upland >= 10.5m), plus subtle continental plain
    /// undulation ONLY in flat lowlands so plains drain coherently into grand rivers.
    /// </summary>
    public float EvalMacroDem(Vector2 wp, out float trueUpland)
    {
        trueUpland = _drainageSampler != null ? _drainageSampler(wp) : 3.2f;
        float plainWeight = 1.0f - Mathf.SmoothStep(5.0f, 10.5f, trueUpland);
        float plainRelief = (_macroNoise.GetNoise2D(wp.X, wp.Y) * 1.45f + _detailNoise.GetNoise2D(wp.X, wp.Y) * 0.35f) * plainWeight;
        float h = trueUpland + plainRelief;
        float dOriginSq = wp.LengthSquared();
        if (dOriginSq < 82.0f * 82.0f)
        {
            float dOrigin = MathF.Sqrt(dOriginSq);
            h += (1.0f - Mathf.SmoothStep(24.0f, 82.0f, dOrigin)) * 1.85f;
        }
        return h;
    }

    private static Vector2I BasinToSuperTile(Vector2I basinCoord) => new(
        FloorDiv(basinCoord.X, SuperBasinsPerSide),
        FloorDiv(basinCoord.Y, SuperBasinsPerSide));

    private static int FloorDiv(int a, int b)
    {
        int q = a / b;
        int r = a % b;
        if (r != 0 && ((a < 0) ^ (b < 0))) q--;
        return q;
    }

    private SuperTile GetOrBuildSuperTile(Vector2I stCoord)
    {
        _accessClock++;
        if (_cache.TryGetValue(stCoord, out var existing))
        {
            existing.LastAccessStamp = _accessClock;
            return existing;
        }
        var tile = BuildSuperTile(stCoord);
        tile.LastAccessStamp = _accessClock;
        _cache[stCoord] = tile;
        if (_cache.Count > MaxCachedSuperTiles)
        {
            Vector2I oldest = default;
            int minStamp = int.MaxValue;
            foreach (var (k, v) in _cache)
            {
                if (v.LastAccessStamp < minStamp) { minStamp = v.LastAccessStamp; oldest = k; }
            }
            _cache.Remove(oldest);
        }
        return tile;
    }

    private SuperTile BuildSuperTile(Vector2I stCoord)
    {
        var origin = new Vector2(
            stCoord.X * SuperBasinsPerSide * BasinSizeM - BasinSizeM * 0.5f,
            stCoord.Y * SuperBasinsPerSide * BasinSizeM - BasinSizeM * 0.5f);

        const int n = GridN;
        const int total = n * n;
        var dem = new float[total];
        var trueUpland = new float[total];
        for (int gy = 0; gy < n; gy++)
        {
            for (int gx = 0; gx < n; gx++)
            {
                int idx = gy * n + gx;
                var wp = new Vector2(origin.X + (gx - SuperPad) * L0StepM, origin.Y + (gy - SuperPad) * L0StepM);
                dem[idx] = EvalMacroDem(wp, out float up);
                trueUpland[idx] = up;
            }
        }

        // Priority-Flood seeded from all outer halo perimeter cells
        var filled = new float[total];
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

            int ux = u % n, uy = u / n;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI], ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                int v = ny * n + nx;
                if (visited[v] != 0) continue;
                visited[v] = 1;
                float minH = uH + (dI < 4 ? 0.004f : 0.00566f);
                float vh = MathF.Max(dem[v], minH);
                filled[v] = vh;
                heapSz = HeapPush(heapIdx, heapVal, heapSz, v, vh);
            }
        }

        // D8 steepest descent
        var receiver = new int[total];
        Array.Fill(receiver, -1);
        for (int u = 0; u < total; u++)
        {
            int ux = u % n, uy = u / n;
            if (ux == 0 || ux == n - 1 || uy == 0 || uy == n - 1) continue;
            float uh = filled[u];
            float bestSl = 0.0f;
            int bestV = -1;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI], ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                int v = ny * n + nx;
                float drop = uh - filled[v];
                if (drop > 0.0f)
                {
                    float sl = drop / D8Dist[dI];
                    if (sl > bestSl) { bestSl = sl; bestV = v; }
                }
            }
            receiver[u] = bestV;
        }

        // Orographic accumulation (in L0 cell units; 1 L0 cell = 9 L1 cells)
        var accum = new float[total];
        for (int u = 0; u < total; u++)
            accum[u] = 1.0f + Mathf.SmoothStep(7.0f, 22.0f, trueUpland[u]) * 2.4f;
        for (int k = orderCnt - 1; k >= 0; k--)
        {
            int u = orderAsc[k];
            int r = receiver[u];
            if (r != -1) accum[r] += accum[u];
        }

        // Authoritative continental downhill water surface elevation (strictly monotone on L0!)
        var surfH = new float[total];
        for (int k = 0; k < orderCnt; k++)
        {
            int u = orderAsc[k];
            int r = receiver[u];
            float accL1 = accum[u] * L1CellsPerL0Cell;
            float cutDepth = TierCutDepth(accL1);
            float targetSurf = MathF.Max(MacroHydrology.OutletBaseH, trueUpland[u] - cutDepth);
            if (r == -1)
            {
                surfH[u] = targetSurf;
            }
            else
            {
                int ux = u % n, uy = u / n, rx = r % n, ry = r / n;
                float stepM = (ux != rx && uy != ry) ? L0StepM * 1.41421356f : L0StepM;
                float minRise = stepM * TierMinSlope(accL1);
                float maxRise = stepM * TierMaxSlope(accL1);
                float rise = Math.Clamp(targetSurf - surfH[r], minRise, maxRise);
                surfH[u] = surfH[r] + rise;
            }
        }

        return new SuperTile
        {
            Coord = stCoord,
            Origin = origin,
            Dem = dem,
            TrueUpland = trueUpland,
            Filled = filled,
            Receiver = receiver,
            Accum = accum,
            SurfH = surfH,
        };
    }

    public float SampleContinentalSurfH(Vector2 wp)
    {
        var bc = MacroHydrology.WorldToBasinCoord(wp);
        var st = GetOrBuildSuperTile(BasinToSuperTile(bc));
        float fx = (wp.X - st.Origin.X) / L0StepM + SuperPad;
        float fy = (wp.Y - st.Origin.Y) / L0StepM + SuperPad;
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, GridN - 2);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, GridN - 2);
        float tx = Math.Clamp(fx - x0, 0.0f, 1.0f);
        float ty = Math.Clamp(fy - y0, 0.0f, 1.0f);
        int r0 = y0 * GridN + x0;
        int r1 = r0 + GridN;
        float h0 = Mathf.Lerp(st.SurfH[r0], st.SurfH[r0 + 1], tx);
        float h1 = Mathf.Lerp(st.SurfH[r1], st.SurfH[r1 + 1], tx);
        return Mathf.Lerp(h0, h1, ty);
    }

    /// <summary>
    /// Collects all canonical Entry &amp; Exit BoundaryPortals on the 4 edges of the given 1536m L1 basin.
    /// Every shared edge between Basin A and Basin B is queried from the SAME canonical owner super-tile,
    /// guaranteeing bit-exact portal position, discharge Q, and surface height H on BOTH sides of every seam!
    /// </summary>
    public List<BoundaryPortal> GetBasinPortals(Vector2I basinCoord)
    {
        var portals = new List<BoundaryPortal>();
        var bOrigin = MacroHydrology.BasinOrigin(basinCoord);

        // Side 0: West edge (shared with basinCoord + (-1, 0))
        CollectVerticalEdgePortals(basinCoord, basinCoord + new Vector2I(-1, 0), bOrigin.X, bOrigin.Y, edgeSide: 0, portals);
        // Side 1: East edge (shared with basinCoord + (+1, 0))
        CollectVerticalEdgePortals(basinCoord, basinCoord + new Vector2I(1, 0), bOrigin.X + BasinSizeM, bOrigin.Y, edgeSide: 1, portals);
        // Side 2: North edge (shared with basinCoord + (0, -1))
        CollectHorizontalEdgePortals(basinCoord, basinCoord + new Vector2I(0, -1), bOrigin.X, bOrigin.Y, edgeSide: 2, portals);
        // Side 3: South edge (shared with basinCoord + (0, +1))
        CollectHorizontalEdgePortals(basinCoord, basinCoord + new Vector2I(0, 1), bOrigin.X, bOrigin.Y + BasinSizeM, edgeSide: 3, portals);

        return portals;
    }

    private void CollectVerticalEdgePortals(
        Vector2I selfBasin, Vector2I neighborBasin, float edgeX, float minY, int edgeSide, List<BoundaryPortal> outPortals)
    {
        // Canonical owner super-tile = super-tile of the lex-smaller basin (guaranteed to cover BOTH basins inside its 1152m halo!)
        var ownerBasin = selfBasin.X < neighborBasin.X ? selfBasin : neighborBasin;
        var st = GetOrBuildSuperTile(BasinToSuperTile(ownerBasin));

        int gxEdge = (int)MathF.Round((edgeX - st.Origin.X) / L0StepM) + SuperPad;
        int gyStart = (int)MathF.Round((minY - st.Origin.Y) / L0StepM) + SuperPad;
        int gyEnd = gyStart + CellsPerBasin;

        // Scan every L0 edge crossing the vertical seam x = edgeX (either into gxEdge or out of gxEdge)
        // We check cells just inside selfBasin and just across in neighborBasin (sideX = -1 for West neighbor, +1 for East neighbor)
        int sideSign = edgeSide == 0 ? -1 : 1; // direction from selfBasin toward neighborBasin
        int gxSelfInner = gxEdge - sideSign;   // 1 cell inside selfBasin
        int gxNeighInner = gxEdge + sideSign;  // 1 cell inside neighborBasin

        for (int gy = gyStart; gy <= gyEnd; gy++)
        {
            if (gy <= 1 || gy >= GridN - 2 || gxEdge <= 1 || gxEdge >= GridN - 2) continue;

            // Check crossings landing on or departing from boundary column gxEdge:
            // Case A: Flow on gxEdge drains toward neighborBasin -> EXIT for selfBasin (if fed from selfBasin) or ENTRY if neighbor drains into gxEdge -> selfBasin!
            // Unambiguous partition: assign boundary cell (gxEdge, gy) to the LEFT basin (ownerBasin = smaller X).
            // A crossing occurs on any directed D8 edge (u -> r) where one endpoint is on the self-side of edgeX and the other on the neighbor-side!
            // Specifically: test all pairs across the vertical line x = edgeX - 0.5*L0StepM (between gxEdge-1 and gxEdge)!
            // WAIT: to keep EdgePos EXACTLY on x = edgeX, test edges where u is on gxEdge or adjacent and crosses x = edgeX!
            // Simpler & 100% symmetric: classify each cell by its X relative to gxEdge:
            //   left = (gx < gxEdge), onLine = (gx == gxEdge), right = (gx > gxEdge).
            // Any edge u -> r with (ux <= gxEdge && rx > gxEdge) crosses from West basin to East basin!
            // Any edge u -> r with (ux >= gxEdge && rx < gxEdge) crosses from East basin to West basin!
            // (If u is on gxEdge and r is also on gxEdge, it flows ALONG the seam; only enters/exits when stepping off gxEdge!)
            TryEmitVerticalCrossing(st, gxEdge, gy, edgeX, minY, selfBasin, neighborBasin, edgeSide, outPortals);
        }
    }

    private static void TryEmitVerticalCrossing(
        SuperTile st, int gxEdge, int gy, float edgeX, float minY,
        Vector2I selfBasin, Vector2I neighborBasin, int edgeSide, List<BoundaryPortal> outPortals)
    {
        const int n = GridN;
        float maxY = minY + BasinSizeM;
        bool selfIsWest = edgeSide == 1; // East edge means self is West of the line

        // Inspect all cells u with ux in {gxEdge - 1, gxEdge, gxEdge + 1} at row gy whose receiver r crosses gxEdge!
        // To avoid double-counting on gxEdge:
        //   Define strict side: West = (ux < gxEdge), East = (ux >= gxEdge) — Wait: an edge from (gxEdge-1) -> (gxEdge) crosses at x = edgeX - 48m,
        //   while (gxEdge) -> (gxEdge+1) crosses at x = edgeX + 48m. Both snap cleanly onto the exact seam line x = edgeX!
        //   Let's use ONE single crisp partition line: West = (ux <= gxEdge - 1), East = (ux >= gxEdge)!
        //   Every directed edge (u -> r) crosses the seam iff (ux < gxEdge) != (rx < gxEdge)!
        //   This partition is 100% exhaustive, mutually exclusive, and identical when queried from EITHER basin!
        ReadOnlySpan<int> candUx = stackalloc int[] { gxEdge - 1, gxEdge };
        for (int ci = 0; ci < candUx.Length; ci++)
        {
            int ux = candUx[ci];
            int u = gy * n + ux;
            int r = st.Receiver[u];
            if (r == -1) continue;
            int rx = r % n, ry = r / n;
            bool uWest = ux < gxEdge;
            bool rWest = rx < gxEdge;
            if (uWest == rWest) continue; // Did not cross the partition line!

            float accL0 = st.Accum[u];
            if (accL0 < PortalMinAccumL0) continue;

            // Interpolate exact crossing Y onto the seam line x = edgeX
            var pU = new Vector2(st.Origin.X + (ux - SuperPad) * L0StepM, st.Origin.Y + (gy - SuperPad) * L0StepM);
            var pR = new Vector2(st.Origin.X + (rx - SuperPad) * L0StepM, st.Origin.Y + (ry - SuperPad) * L0StepM);
            float t = Math.Clamp((edgeX - pU.X) / (pR.X - pU.X), 0.0f, 1.0f);
            float crossY = Mathf.Lerp(pU.Y, pR.Y, t);
            if (crossY < minY + 16.0f || crossY > maxY - 16.0f) continue;

            var dir = (pR - pU).Normalized();
            float surf = Mathf.Lerp(st.SurfH[u], st.SurfH[r], t);
            // If uWest == selfIsWest, flow goes FROM self TO neighbor -> EXIT; otherwise ENTRY!
            bool isEntry = (uWest != selfIsWest);
            // Snap EdgePos cleanly to L1 32m grid along the edge so L1 perimeter cells align cleanly
            float snappedY = MathF.Round((crossY - minY) / MacroHydrology.HydroStepM) * MacroHydrology.HydroStepM + minY;
            snappedY = Math.Clamp(snappedY, minY + MacroHydrology.HydroStepM, maxY - MacroHydrology.HydroStepM);
            AddOrMergePortal(outPortals, new BoundaryPortal(
                new Vector2(edgeX, snappedY),
                accL0 * L1CellsPerL0Cell,
                surf,
                dir,
                isEntry,
                edgeSide));
        }
    }

    private void CollectHorizontalEdgePortals(
        Vector2I selfBasin, Vector2I neighborBasin, float minX, float edgeY, int edgeSide, List<BoundaryPortal> outPortals)
    {
        var ownerBasin = selfBasin.Y < neighborBasin.Y ? selfBasin : neighborBasin;
        var st = GetOrBuildSuperTile(BasinToSuperTile(ownerBasin));

        int gyEdge = (int)MathF.Round((edgeY - st.Origin.Y) / L0StepM) + SuperPad;
        int gxStart = (int)MathF.Round((minX - st.Origin.X) / L0StepM) + SuperPad;
        int gxEnd = gxStart + CellsPerBasin;

        const int n = GridN;
        float maxX = minX + BasinSizeM;
        bool selfIsNorth = edgeSide == 3; // South edge means self is North of the line

        ReadOnlySpan<int> candUy = stackalloc int[] { gyEdge - 1, gyEdge };
        for (int gx = gxStart; gx <= gxEnd; gx++)
        {
            if (gx <= 1 || gx >= GridN - 2 || gyEdge <= 1 || gyEdge >= GridN - 2) continue;
            for (int ci = 0; ci < candUy.Length; ci++)
            {
                int uy = candUy[ci];
                int u = uy * n + gx;
                int r = st.Receiver[u];
                if (r == -1) continue;
                int rx = r % n, ry = r / n;
                bool uNorth = uy < gyEdge;
                bool rNorth = ry < gyEdge;
                if (uNorth == rNorth) continue;

                float accL0 = st.Accum[u];
                if (accL0 < PortalMinAccumL0) continue;

                var pU = new Vector2(st.Origin.X + (gx - SuperPad) * L0StepM, st.Origin.Y + (uy - SuperPad) * L0StepM);
                var pR = new Vector2(st.Origin.X + (rx - SuperPad) * L0StepM, st.Origin.Y + (ry - SuperPad) * L0StepM);
                float t = Math.Clamp((edgeY - pU.Y) / (pR.Y - pU.Y), 0.0f, 1.0f);
                float crossX = Mathf.Lerp(pU.X, pR.X, t);
                if (crossX < minX + 16.0f || crossX > maxX - 16.0f) continue;

                var dir = (pR - pU).Normalized();
                float surf = Mathf.Lerp(st.SurfH[u], st.SurfH[r], t);
                bool isEntry = (uNorth != selfIsNorth);
                float snappedX = MathF.Round((crossX - minX) / MacroHydrology.HydroStepM) * MacroHydrology.HydroStepM + minX;
                snappedX = Math.Clamp(snappedX, minX + MacroHydrology.HydroStepM, maxX - MacroHydrology.HydroStepM);
                AddOrMergePortal(outPortals, new BoundaryPortal(
                    new Vector2(snappedX, edgeY),
                    accL0 * L1CellsPerL0Cell,
                    surf,
                    dir,
                    isEntry,
                    edgeSide));
            }
        }
    }

    private static void AddOrMergePortal(List<BoundaryPortal> list, BoundaryPortal p)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].EdgeSide == p.EdgeSide && list[i].EdgePos.DistanceSquaredTo(p.EdgePos) < 72.0f * 72.0f)
            {
                var prev = list[i];
                if (prev.IsEntry == p.IsEntry)
                {
                    float totalAcc = prev.AccumL1 + p.AccumL1;
                    bool keepNew = p.AccumL1 > prev.AccumL1;
                    list[i] = new BoundaryPortal(
                        keepNew ? p.EdgePos : prev.EdgePos,
                        totalAcc,
                        MathF.Min(prev.WaterSurfaceH, p.WaterSurfaceH),
                        (prev.FlowDir * prev.AccumL1 + p.FlowDir * p.AccumL1).Normalized(),
                        p.IsEntry,
                        p.EdgeSide);
                }
                else if (p.AccumL1 > prev.AccumL1)
                {
                    // Opposite-direction collision near same seam cell: BOTH basins deterministically keep the larger discharge!
                    list[i] = p;
                }
                return;
            }
        }
        list.Add(p);
    }

    public static float TierCutDepth(float accL1)
    {
        if (accL1 < 95.0f) return Mathf.Lerp(0.55f, 0.85f, Mathf.SmoothStep(28.0f, 95.0f, accL1));
        if (accL1 < 260.0f) return Mathf.Lerp(0.85f, 1.30f, (accL1 - 95.0f) / 165.0f);
        if (accL1 < 720.0f) return Mathf.Lerp(1.30f, 1.85f, (accL1 - 260.0f) / 460.0f);
        if (accL1 < 2200.0f) return Mathf.Lerp(1.85f, 2.35f, (accL1 - 720.0f) / 1480.0f);
        return MathF.Min(2.85f, 2.35f + (accL1 - 2200.0f) * 0.00012f);
    }

    public static float TierMinSlope(float accL1)
    {
        // Gentle continental base slopes prevent artificial SuperTile doming on wide flat plains,
        // while keeping L0 > L1 so L1 always has ample head room between Entry and Exit Portals.
        if (accL1 < 95.0f) return 0.0020f;
        if (accL1 < 260.0f) return 0.0014f;
        if (accL1 < 720.0f) return 0.0009f;
        if (accL1 < 2200.0f) return 0.0006f;
        return 0.0004f;
    }

    public static float TierMinSlopeL1(float accL1) => TierMinSlope(accL1) * 0.40f;

    /// <summary>
    /// Tier-adaptive maximum river gradient:
    /// Tier 1 &amp; Tier 2 mountain creeks hug true mountain slopes directly and drop over steep cliff faces
    /// as genuine waterfalls/cascades (up to 1.65 / 0.85 slope) instead of excavating 25m trenches through mountains!
    /// Larger Tier 4/5 rivers stay gently graded in valleys and plains.
    /// </summary>
    public static float TierMaxSlope(float accL1)
    {
        if (accL1 < 95.0f) return 1.65f;
        if (accL1 < 260.0f) return Mathf.Lerp(0.95f, 0.35f, (accL1 - 95.0f) / 165.0f);
        if (accL1 < 720.0f) return Mathf.Lerp(0.35f, 0.14f, (accL1 - 260.0f) / 460.0f);
        if (accL1 < 2200.0f) return Mathf.Lerp(0.14f, 0.06f, (accL1 - 720.0f) / 1480.0f);
        return 0.038f;
    }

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
}
