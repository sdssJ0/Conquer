using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Concept-Art Aligned Infinite Terrain Generator (pure C# simulation).
/// Wraps WorldGenCs + MacroHydrology + LandformPlanner + ForestDistribution + TerrainReliefBaker.
/// </summary>
public partial class WorldGen : RefCounted
{
    public const float REps = 2.0f;
    public const float RiverSurfaceH = MacroHydrology.OutletBaseH;
    public const float RiverBankFreeboard = 0.48f;
    public const float RiverSdfClampM = 14.0f;
    public const float RiverExtrapolateM = 16.0f;
    public const float RiverAttributeLimitM = 22.0f;
    public const int SegStride = MacroHydrology.SegFlatStride;
    public const float DeepChannelDepth = 1.80f;
    public const float FordChannelDepth = 0.46f;

    public const float SpawnSafeRadius = 45.0f;
    public const float SpawnBaseHeight = 3.2f;
    public const float PlateauMarginM = 4.0f;
    public const float PlateauSkirtM = 18.0f;
    public const float PlateauRiverBufferM = 8.0f;
    public const float ForestClearExtraM = 12.0f;
    public const int MaxSampleContexts = 24;

    public readonly record struct RawSample(
        float Height,
        float WaterDepth,
        float WaterSurfaceH,
        Vector2 WaterFlow,
        float RiverDist,
        float RiverHw,
        float FordT,
        float ForestWeight);

    public readonly record struct FortressSiteEval(
        bool Valid,
        string Reason,
        float BaseElevation,
        float HeightSpan,
        float MinRiverClear,
        float Score);

    private sealed class ChunkSampleContext
    {
        public readonly float[][] Quadrants = new float[4][];
        public float[] Lakes = Array.Empty<float>();
        public readonly List<MacroWorldPlanner.FortressSpec> FortressSpecs = new();
        public WeakReference<TerrainField.TerrainChunk> SourceChunk;
    }

    public int SeedValue { get; private set; } = 303;
    public MacroHydrology Hydrology { get; private set; }
    public MountainSettings MountainSettings { get; set; }
    public readonly LandformPlanner Landforms = new();
    public ForestDistribution ForestDistribution { get; set; }

    private readonly WorldGenCs _cs = new();
    private readonly TerrainReliefBaker _reliefBaker = new();
    private readonly double[] _ptBuf = new double[12];
    private readonly Dictionary<Vector2I, ChunkSampleContext> _sampleContexts = new();
    private readonly LinkedList<Vector2I> _contextLru = new();
    private readonly Dictionary<Vector2I, LinkedListNode<Vector2I>> _contextNodes = new();
    private ulong _samplePlannerId;
    private readonly Dictionary<Vector2I, WorldGenCs.LandformSiteData?> _csLandformCache = new();

    // Keep the loaded templates alive while the native cache can still return them.
    // Worker copies must inherit the active world's tuning, including runtime edits.
    private static class Defaults
    {
        internal static readonly MountainSettings Mountain =
            ResourceLoader.Load<MountainSettings>("res://assets/data/mountain_settings.tres") ?? new MountainSettings();
        internal static readonly ForestDistribution Forest =
            ResourceLoader.Load<ForestDistribution>("res://assets/data/forest_distribution.tres") ?? new ForestDistribution();
    }

    public WorldGen(int seed = 303) : this(seed, Defaults.Mountain, Defaults.Forest) { }

    public WorldGen CopyForWorker() => new(SeedValue, MountainSettings, ForestDistribution);

    private WorldGen(int seed, MountainSettings mountain, ForestDistribution forest)
    {
        SeedValue = seed;
        MountainSettings = (MountainSettings)mountain.Duplicate();
        ForestDistribution = (ForestDistribution)forest.Duplicate();
        ForestDistribution.SetSeed(seed);
        Hydrology = new MacroHydrology(seed, SampleDrainageHeight);
        ConfigureCs();
    }

    public void ConfigureCs()
    {
        _cs.Configure(
            SeedValue,
            MountainSettings.ridge_cell_size_m,
            MountainSettings.sub_ridge_cell_size_m,
            MountainSettings.ridge_warp_amp_m,
            MountainSettings.ridge_sharpness,
            MountainSettings.sub_ridge_weight,
            MountainSettings.mountain_height_amp,
            ForestDistribution.macro_forest_wavelength,
            ForestDistribution.macro_warp_wavelength,
            ForestDistribution.macro_warp_amp,
            ForestDistribution.detail_edge_wavelength,
            ForestDistribution.MaxTreeSlope());
    }

    public float SampleDrainageHeight(Vector2 pos) => _cs.SampleDrainageHeightInternal(pos);

    public LandformPlanner.Site LandformAt(Vector2 pos) =>
        Landforms.At(SeedValue, Hydrology, SampleDrainageHeight, pos);

    public Vector3 SampleFortressTerrain(Vector2 pos)
    {
        var cc = new Vector2I((int)MathF.Floor(pos.X / MacroHydrology.CoarseCellM), (int)MathF.Floor(pos.Y / MacroHydrology.CoarseCellM));
        var segs = Hydrology.GetFlatSegmentsForChunk(cc);
        var lakes = Hydrology.GetFlatLakesForChunk(cc);
        var sites = CollectLandformSitesForPoint(pos);
        _cs.EvalNaturalPointInternal(pos.X, pos.Y, segs, lakes, sites, _ptBuf);
        return new Vector3((float)_ptBuf[0], (float)_ptBuf[1], (float)_ptBuf[8]);
    }

    public RawSample EvalRaw(Vector2 pos)
    {
        var cc = new Vector2I((int)MathF.Floor(pos.X / MacroHydrology.CoarseCellM), (int)MathF.Floor(pos.Y / MacroHydrology.CoarseCellM));
        var segs = Hydrology.GetFlatSegmentsForChunk(cc);
        var lakes = Hydrology.GetFlatLakesForChunk(cc);
        var sites = CollectLandformSitesForPoint(pos);
        _cs.EvalNaturalPointInternal(pos.X, pos.Y, segs, lakes, sites, _ptBuf);
        float h = (float)_ptBuf[0];
        float wd = (float)_ptBuf[1];
        float sh = (float)_ptBuf[2];
        float ft = (float)_ptBuf[3];
        var flow = new Vector2((float)_ptBuf[4], (float)_ptBuf[5]);
        float rdist = (float)_ptBuf[6];
        float rhw = (float)_ptBuf[7];
        float forestW = ForestDistribution.NaturalDensity(pos, h, wd, (float)_ptBuf[8]) * PathForestFactor(pos);
        return new RawSample(h, wd, sh, flow, rdist, rhw, ft, forestW);
    }

    public float EvalRawSlope(Vector2 pos)
    {
        var cc = new Vector2I((int)MathF.Floor(pos.X / MacroHydrology.CoarseCellM), (int)MathF.Floor(pos.Y / MacroHydrology.CoarseCellM));
        var segs = Hydrology.GetFlatSegmentsForChunk(cc);
        var lakes = Hydrology.GetFlatLakesForChunk(cc);
        var sites = CollectLandformSitesForPoint(pos);
        _cs.EvalNaturalPointInternal(pos.X + REps, pos.Y, segs, lakes, sites, _ptBuf); float hx1 = (float)_ptBuf[0];
        _cs.EvalNaturalPointInternal(pos.X - REps, pos.Y, segs, lakes, sites, _ptBuf); float hx0 = (float)_ptBuf[0];
        _cs.EvalNaturalPointInternal(pos.X, pos.Y + REps, segs, lakes, sites, _ptBuf); float hy1 = (float)_ptBuf[0];
        _cs.EvalNaturalPointInternal(pos.X, pos.Y - REps, segs, lakes, sites, _ptBuf); float hy0 = (float)_ptBuf[0];
        float gx = (hx1 - hx0) * (0.5f / REps);
        float gy = (hy1 - hy0) * (0.5f / REps);
        return MathF.Sqrt(gx * gx + gy * gy);
    }

    public FortressSiteEval EvaluateFortressSite(Vector2 center, float width, float height, float rot = 0.0f, float maxHSpan = 3.8f)
    {
        float hx = width * 0.5f + PlateauMarginM;
        float hy = height * 0.5f + PlateauMarginM;
        float cRot = MathF.Cos(rot);
        float sRot = MathF.Sin(rot);

        ReadOnlySpan<Vector2> offsets = stackalloc Vector2[]
        {
            Vector2.Zero,
            new(-hx, -hy), new(hx, -hy), new(-hx, hy), new(hx, hy),
            new(0f, -hy), new(0f, hy), new(-hx, 0f), new(hx, 0f),
        };

        float minH = float.PositiveInfinity;
        float maxH = float.NegativeInfinity;
        float sumH = 0.0f;
        float maxSurfH = RiverSurfaceH;
        float minRiverClear = float.PositiveInfinity;
        float minClearReq = PlateauSkirtM + PlateauRiverBufferM;

        foreach (var off in offsets)
        {
            var worldP = new Vector2(center.X + off.X * cRot - off.Y * sRot, center.Y + off.X * sRot + off.Y * cRot);
            var sample = EvalRaw(worldP);
            if (sample.WaterDepth > 0.01f)
                return new FortressSiteEval(false, "in_water", 0, 0, 0, 0);
            float clearDist = sample.RiverDist - sample.RiverHw;
            minRiverClear = MathF.Min(minRiverClear, clearDist);
            if (clearDist < minClearReq)
                return new FortressSiteEval(false, "too_close_to_river", 0, 0, 0, 0);
            minH = MathF.Min(minH, sample.Height);
            maxH = MathF.Max(maxH, sample.Height);
            sumH += sample.Height;
            maxSurfH = MathF.Max(maxSurfH, sample.WaterSurfaceH);
        }

        float hSpan = maxH - minH;
        if (hSpan > maxHSpan || (maxH - maxSurfH) > 19.5f)
            return new FortressSiteEval(false, "too_steep_or_high", 0, 0, 0, 0);

        float avgH = sumH / offsets.Length;
        float baseElev = MathF.Max(avgH, maxSurfH + 1.0f);

        float sxOut = hx + PlateauSkirtM;
        float syOut = hy + PlateauSkirtM;
        ReadOnlySpan<Vector2> skirtOffsets = stackalloc Vector2[]
        {
            new(-sxOut, 0f), new(sxOut, 0f), new(0f, -syOut), new(0f, syOut),
            new(-sxOut * 0.82f, -syOut * 0.82f), new(sxOut * 0.82f, -syOut * 0.82f),
            new(-sxOut * 0.82f, syOut * 0.82f), new(sxOut * 0.82f, syOut * 0.82f),
        };
        foreach (var soff in skirtOffsets)
        {
            var sp = new Vector2(center.X + soff.X * cRot - soff.Y * sRot, center.Y + soff.X * sRot + soff.Y * cRot);
            var sRaw = EvalRaw(sp);
            if (sRaw.WaterDepth > 0.01f)
                return new FortressSiteEval(false, "skirt_in_water", 0, 0, 0, 0);
            if (MathF.Abs(sRaw.Height - baseElev) > 3.0f)
                return new FortressSiteEval(false, "skirt_abuts_steep_slope", 0, 0, 0, 0);
        }

        float relElev = baseElev - maxSurfH;
        float flatnessScore = 1.0f - Math.Clamp(hSpan / MathF.Max(0.1f, maxHSpan), 0.0f, 1.0f);
        float elevScore = 1.0f - Math.Clamp(MathF.Abs(relElev - 3.2f) / 4.5f, 0.0f, 1.0f);
        float riverScore = 1.0f - Math.Clamp(MathF.Abs(minRiverClear - 55.0f) / 55.0f, 0.0f, 1.0f);
        float score = flatnessScore * 0.45f + elevScore * 0.30f + riverScore * 0.25f;
        return new FortressSiteEval(true, string.Empty, baseElev, hSpan, minRiverClear, score);
    }

    private ChunkSampleContext GetChunkSampleContext(Vector2I coord, MacroWorldPlanner macroPlanner)
    {
        if (_sampleContexts.TryGetValue(coord, out var cached))
        {
            if (_contextNodes.TryGetValue(coord, out var node))
            {
                _contextLru.Remove(node);
                _contextLru.AddLast(node);
            }
            return cached;
        }
        var context = new ChunkSampleContext();
        float span = MacroHydrology.CoarseCellM;
        var origin = new Vector2(coord.X * span, coord.Y * span);
        var segments = Hydrology.GetFlatSegmentsForChunk(coord);
        context.Lakes = Hydrology.GetFlatLakesForChunk(coord);
        if (segments.Length > SegStride * 6)
        {
            int qi = 0;
            ReadOnlySpan<float> offs = stackalloc float[] { 14.0f, 50.0f };
            foreach (float oy in offs)
                foreach (float ox in offs)
                    context.Quadrants[qi++] = _cs.BuildQuadrantSegments(segments, origin.X + ox, origin.Y + oy, 26.0f);
        }
        else
        {
            for (int q = 0; q < 4; q++) context.Quadrants[q] = segments;
        }

        if (macroPlanner != null)
        {
            float halfSpan = span * 0.5f;
            var center = origin + new Vector2(halfSpan, halfSpan);
            float extraPad = PlateauMarginM + PlateauSkirtM + ForestClearExtraM + halfSpan + 10.0f;
            foreach (var spec in macroPlanner.GetFortressSpecsTouching(new Rect2(origin, Vector2.One * span), 94.0f))
            {
                var c = spec.Center;
                float radius = spec.Layout != null ? spec.Layout.BoundingRadius : MathF.Max(spec.Width, spec.Height) * 0.72f;
                float pad = radius + extraPad;
                if (MathF.Abs(c.X - center.X) <= pad && MathF.Abs(c.Y - center.Y) <= pad)
                    context.FortressSpecs.Add(spec);
            }
        }
        if (_sampleContexts.Count >= MaxSampleContexts && _contextLru.First != null)
        {
            var oldest = _contextLru.First.Value;
            _contextLru.RemoveFirst();
            _contextNodes.Remove(oldest);
            _sampleContexts.Remove(oldest);
        }
        _sampleContexts[coord] = context;
        _contextNodes[coord] = _contextLru.AddLast(coord);
        return context;
    }

    private static WorldGenCs.FortressSpecData[] PackSpecs(List<MacroWorldPlanner.FortressSpec> specs)
    {
        if (specs == null || specs.Count == 0) return Array.Empty<WorldGenCs.FortressSpecData>();
        var arr = new WorldGenCs.FortressSpecData[specs.Count];
        for (int i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            bool hasLayout = spec.Layout != null;
            arr[i] = new WorldGenCs.FortressSpecData
            {
                CenterX = spec.Center.X,
                CenterY = spec.Center.Y,
                Width = spec.Width,
                Height = spec.Height,
                Rotation = spec.Rotation,
                BaseElevation = spec.BaseElevation,
                HasLayout = hasLayout,
                LayoutBounds = hasLayout ? spec.Layout.Bounds : new Rect2(),
                WallPolygon = hasLayout ? spec.Layout.WallPolygon : Array.Empty<Vector2>(),
                ApproachRoad = spec.ApproachRoad ?? Array.Empty<Vector2>(),
            };
        }
        return arr;
    }

    private WorldGenCs.LandformSiteData[] CollectLandformSitesForPoint(Vector2 pos)
    {
        var site = Landforms.At(SeedValue, Hydrology, SampleDrainageHeight, pos);
        if (site == null) return Array.Empty<WorldGenCs.LandformSiteData>();
        var cell = new Vector2I((int)MathF.Floor(pos.X / LandformPlanner.Cell), (int)MathF.Floor(pos.Y / LandformPlanner.Cell));
        return new[] { PackSite(cell, site) };
    }

    private WorldGenCs.LandformSiteData[] CollectLandformSites(float ox, float oy, float span)
    {
        int cx0 = (int)MathF.Floor((ox - 8.0f) / LandformPlanner.Cell);
        int cy0 = (int)MathF.Floor((oy - 8.0f) / LandformPlanner.Cell);
        int cx1 = (int)MathF.Floor((ox + span + 8.0f) / LandformPlanner.Cell);
        int cy1 = (int)MathF.Floor((oy + span + 8.0f) / LandformPlanner.Cell);
        var list = new List<WorldGenCs.LandformSiteData>();
        for (int cy = cy0; cy <= cy1; cy++)
        {
            for (int cx = cx0; cx <= cx1; cx++)
            {
                var cell = new Vector2I(cx, cy);
                if (_csLandformCache.TryGetValue(cell, out var cached))
                {
                    if (cached.HasValue) list.Add(cached.Value);
                    continue;
                }
                var site = Landforms.GetSite(SeedValue, Hydrology, SampleDrainageHeight, cell);
                if (site == null)
                {
                    _csLandformCache[cell] = null;
                    continue;
                }
                var packed = PackSite(cell, site);
                _csLandformCache[cell] = packed;
                list.Add(packed);
            }
        }
        return list.Count > 0 ? list.ToArray() : Array.Empty<WorldGenCs.LandformSiteData>();
    }

    private static WorldGenCs.LandformSiteData PackSite(Vector2I cell, LandformPlanner.Site site) => new()
    {
        CellX = cell.X,
        CellY = cell.Y,
        Kind = site.KindIndex,
        CenterX = site.Center.X,
        CenterY = site.Center.Y,
        AxisX = site.Axis.X,
        AxisY = site.Axis.Y,
        Phase = site.Phase,
        Relief = site.Relief,
        Stretch = site.Stretch,
        HasRoute = site.Route.Length > 0,
        Trail = site.Trail,
        TrailRows = site.TrailRows,
    };

    public void FillChunk(TerrainField.TerrainChunk chunk, MacroWorldPlanner macroPlanner = null)
    {
        int n = chunk.GridN;
        int stride = n - 1;
        int hn = chunk.HaloN;
        float cs = chunk.CellSize;
        ulong plannerId = macroPlanner != null ? macroPlanner.GetInstanceId() : 0UL;
        if (plannerId != _samplePlannerId)
        {
            _sampleContexts.Clear();
            _contextLru.Clear();
            _contextNodes.Clear();
            _samplePlannerId = plannerId;
        }
        var own = GetChunkSampleContext(chunk.ChunkCoord, macroPlanner);
        var ctxQuads = new float[36][];
        var ctxLakes = new float[9][];
        var ctxSpecs = new WorldGenCs.FortressSpecData[9][];
        for (int oyI = -1; oyI <= 1; oyI++)
        {
            for (int oxI = -1; oxI <= 1; oxI++)
            {
                int ci = (oyI + 1) * 3 + oxI + 1;
                var ctx = ci == 4 ? own : GetChunkSampleContext(chunk.ChunkCoord + new Vector2I(oxI, oyI), macroPlanner);
                for (int q = 0; q < 4; q++) ctxQuads[ci * 4 + q] = ctx.Quadrants[q];
                ctxLakes[ci] = ctx.Lakes;
                ctxSpecs[ci] = PackSpecs(ctx.FortressSpecs);
            }
        }
        var sites = CollectLandformSites(chunk.Origin.X, chunk.Origin.Y, stride * cs);
        _cs.FillChunkInternal(
            chunk.Origin, n, hn, cs, ctxQuads, ctxLakes, ctxSpecs, sites,
            out chunk.HeightGrid,
            out chunk.WaterDepthGrid,
            out chunk.WaterFlowGrid,
            out chunk.ForestGrid,
            out chunk.HeightHalo,
            out chunk.RiverSdfHalo,
            out chunk.ChannelDepthHalo,
            out chunk.RiverHwHalo,
            out chunk.WaterSurfaceHalo,
            out chunk.FordHalo,
            out chunk.FlowHalo,
            out chunk.RiverProfileHalo,
            out chunk.ForestHalo,
            out chunk.CourtyardHalo,
            out chunk.MountainHalo,
            out chunk.GradHalo);
        own.SourceChunk = new WeakReference<TerrainField.TerrainChunk>(chunk);
    }

    public byte[] BakeRelief(TerrainField.TerrainChunk chunk, MacroWorldPlanner macroPlanner)
    {
        if (chunk.ReliefHalo == null || chunk.ReliefHalo.Length == 0)
            chunk.ReliefHalo = _reliefBaker.Bake(this, chunk, macroPlanner);
        return chunk.ReliefHalo;
    }

    public float[] SampleReliefHeightTile(Vector2I coord, int side, float cellSize, MacroWorldPlanner macroPlanner)
    {
        var context = GetChunkSampleContext(coord, macroPlanner);
        if (context.SourceChunk != null && context.SourceChunk.TryGetTarget(out var donor))
        {
            var heights = new float[side * side];
            int pad = (donor.HaloN - donor.GridN) >> 1;
            for (int y = 0; y < side; y++)
                for (int x = 0; x < side; x++)
                    heights[y * side + x] = donor.HeightHalo[(y + pad) * donor.HaloN + x + pad];
            return heights;
        }
        var origin = new Vector2(coord.X * side * cellSize, coord.Y * side * cellSize);
        var sites = CollectLandformSites(origin.X, origin.Y, side * cellSize);
        return _cs.SampleReliefHeightTileInternal(origin, side, cellSize, context.Quadrants, context.Lakes, PackSpecs(context.FortressSpecs), sites);
    }

    private float PathForestFactor(Vector2 pos)
    {
        var site = LandformAt(pos);
        if (site == null || site.Route.Length == 0) return 1.0f;
        var local = site.Local(pos);
        if (MathF.Abs(local.Y) > 100.0f || MathF.Abs(local.X) > 48.0f) return 1.0f;
        return Mathf.Lerp(Mathf.SmoothStep(4.0f, 8.0f, site.RouteDistance(local)), 1.0f, Mathf.SmoothStep(93.0f, 100.0f, MathF.Abs(local.Y)));
    }
}
