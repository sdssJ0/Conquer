using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

[GlobalClass]
public partial class ForestDistribution : Resource
{
    public const float HexHeight = 0.866025403784f;
    public static readonly Vector2I[] Neighbors =
    {
        new(1, 0), new(-1, 0), new(0, 1),
        new(0, -1), new(1, -1), new(-1, 1),
    };
    public static readonly Vector2 ShadowOffset = new(0.45f, 0.52f);
    public const float HighlandTopM = 21.0f;
    public const float CellJitter = 0.26f;
    public float CELL_JITTER => CellJitter;
    public Vector2 SHADOW_OFFSET => ShadowOffset;

    [Export] public float base_canopy_radius { get; set; } = 2.7f;
    [Export] public float hex_spacing_ratio { get; set; } = 1.96f;
    [Export(PropertyHint.Range, "0.0,1.0")] public float core_keep_prob { get; set; } = 0.80f;
    [Export] public float min_dist_ratio { get; set; } = 1.12f;
    [Export] public float forest_edge_threshold { get; set; } = 0.595f;
    [Export] public float forest_core_threshold { get; set; } = 0.690f;

    private float _macroForestWavelength = 320.0f;
    [Export]
    public float macro_forest_wavelength
    {
        get => _macroForestWavelength;
        set
        {
            _macroForestWavelength = MathF.Max(value, 1.0f);
            if (_macro != null) _macro.Frequency = 1.0f / _macroForestWavelength;
        }
    }

    private float _macroWarpWavelength = 82.0f;
    [Export]
    public float macro_warp_wavelength
    {
        get => _macroWarpWavelength;
        set
        {
            _macroWarpWavelength = MathF.Max(value, 1.0f);
            if (_warpX != null)
            {
                _warpX.Frequency = 1.0f / _macroWarpWavelength;
                _warpY.Frequency = _warpX.Frequency;
            }
        }
    }

    [Export] public float macro_warp_amp { get; set; } = 30.0f;

    private float _detailEdgeWavelength = 92.0f;
    [Export]
    public float detail_edge_wavelength
    {
        get => _detailEdgeWavelength;
        set
        {
            _detailEdgeWavelength = MathF.Max(value, 1.0f);
            if (_detail != null) _detail.Frequency = 1.0f / _detailEdgeWavelength;
        }
    }

    [Export] public float contour_step { get; set; } = 2.0f;
    [Export] public float cliff_buffer_margin { get; set; } = 3.0f;
    [Export] public float min_contour_spacing { get; set; } = 10.5f;
    [Export(PropertyHint.Range, "0.0,0.18")] public float contour_nudge_max_ratio { get; set; } = 0.0f;

    private float _speciesWavelength = 270.0f;
    [Export]
    public float species_wavelength
    {
        get => _speciesWavelength;
        set
        {
            _speciesWavelength = MathF.Max(value, 1.0f);
            if (_species != null) _species.Frequency = 1.0f / _speciesWavelength;
        }
    }

    [Export] public float species_warp_amp { get; set; } = 28.0f;
    [Export] public Color grove_col_cypress_pine { get; set; } = new("#506d58");
    [Export] public Color grove_col_muted_sage { get; set; } = new("#6e8764");
    [Export] public Color grove_col_moss_khaki { get; set; } = new("#848c53");
    [Export] public Color grove_col_golden_olive { get; set; } = new("#9a8d49");
    [Export] public Color highland_col_bronze_olive { get; set; } = new("#968346");
    [Export] public Color highland_col_amber_olive { get; set; } = new("#9e7e45");
    [Export] public Color highland_col_russet_ochre { get; set; } = new("#9a6e42");

    private int _seed;
    private FastNoiseLite _warpX;
    private FastNoiseLite _warpY;
    private FastNoiseLite _macro;
    private FastNoiseLite _detail;
    private FastNoiseLite _species;
    private FastNoiseLite _speciesWarp;
    private ForestPlacerCs _csPlacer;

    public ForestDistribution()
    {
        SetSeed(0);
    }

    public ForestDistribution(int seedValue)
    {
        SetSeed(seedValue);
    }

    public void SetSeed(int seedValue)
    {
        _seed = seedValue;
        _warpX = MakeNoise(seedValue + 1151, _macroWarpWavelength);
        _warpY = MakeNoise(seedValue + 1889, _macroWarpWavelength);
        _macro = MakeNoise(seedValue + 2071, _macroForestWavelength);
        _macro.FractalType = FastNoiseLite.FractalTypeEnum.Fbm;
        _macro.FractalOctaves = 2;
        _detail = MakeNoise(seedValue + 2381, _detailEdgeWavelength);
        _species = MakeNoise(seedValue + 3127, _speciesWavelength);
        _speciesWarp = MakeNoise(seedValue + 4283, 96.0f);
    }

    public void set_seed(int seedValue) => SetSeed(seedValue);

    private static FastNoiseLite MakeNoise(int seedValue, float wavelength) => new()
    {
        Seed = seedValue,
        NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
        FractalType = FastNoiseLite.FractalTypeEnum.None,
        Frequency = 1.0f / MathF.Max(wavelength, 1.0f),
    };

    public float NaturalDensity(Vector2 pos, float height, float depth, float shore)
    {
        if (depth > 0.01f || shore < 2.4f || pos.LengthSquared() < 22.0f * 22.0f)
            return 0.0f;
        var warp = new Vector2(_warpX.GetNoise2Dv(pos), _warpY.GetNoise2Dv(pos)) * macro_warp_amp;
        float raw = 0.8f * _macro.GetNoise2Dv(pos + warp) + 0.2f * _detail.GetNoise2Dv(pos + warp * 0.5f);
        float altitude = 0.026f * Mathf.SmoothStep(13.0f, HighlandTopM, height);
        return Math.Clamp(0.5f + raw * 0.70f - altitude, 0.0f, 1.0f) * Mathf.SmoothStep(2.4f, 5.0f, shore);
    }

    public float natural_density(Vector2 pos, float height, float depth, float shore) =>
        NaturalDensity(pos, height, depth, shore);

    public float MaxTreeSlope() =>
        MathF.Min(MathF.Max(0.01f, contour_step) / MathF.Max(1.0f, min_contour_spacing), TerrainFieldCs.CliffGradient * 0.52f);

    public float max_tree_slope() => MaxTreeSlope();

    public float SlopeFit(float slope)
    {
        float limit = MaxTreeSlope();
        return 1.0f - Mathf.SmoothStep(limit * 0.72f, limit, slope);
    }

    public float slope_fit(float slope) => SlopeFit(slope);

    public Color EvalTreePigment(Vector2 pos, float height, float shore, float tone, float temperature)
    {
        var warp = new Vector2(
            _speciesWarp.GetNoise2Dv(pos),
            _speciesWarp.GetNoise2Dv(pos + new Vector2(137.5f, -91.3f))) * species_warp_amp;
        float seedColor = Math.Clamp(_species.GetNoise2Dv(pos + warp) / 1.36f + 0.5f, 0.0f, 1.0f);
        var low = PlateauColor(seedColor, grove_col_cypress_pine, grove_col_muted_sage, grove_col_moss_khaki, grove_col_golden_olive);
        float moist = MathF.Exp(-MathF.Max(shore, 0.0f) / 14.0f);
        low = low.Lerp(grove_col_muted_sage, moist * 0.22f);
        var paper = SampleLandBaseColor(height);
        float landWarmth = Math.Clamp((paper.R - paper.G - 0.015f) / 0.145f, 0.0f, 1.0f);
        float heightWarmth = Mathf.SmoothStep(0.40f, 0.80f, height / HighlandTopM);
        float autumn = Mathf.SmoothStep(0.18f, 0.78f, MathF.Max(landWarmth, heightWarmth));
        var warm = PlateauColor(seedColor, highland_col_bronze_olive, highland_col_amber_olive, highland_col_russet_ochre);
        var baseCol = low.Lerp(warm, autumn).Lerp(paper, Mathf.Lerp(0.15f, 0.30f, autumn));
        float contrast = Mathf.Lerp(0.975f, 1.025f, tone);
        float micro = Mathf.Lerp(0.985f, 1.015f, temperature);
        return new Color(baseCol.R * contrast * micro, baseCol.G * contrast, baseCol.B * contrast / micro);
    }

    public Color eval_tree_pigment(Vector2 pos, float height, float shore, float tone, float temperature) =>
        EvalTreePigment(pos, height, shore, tone, temperature);

    private static Color PlateauColor(float value, params Color[] palette)
    {
        float phase = value * palette.Length - 0.5f;
        int floorIndex = (int)MathF.Floor(phase);
        int i0 = Math.Clamp(floorIndex, 0, palette.Length - 1);
        int i1 = Math.Clamp(floorIndex + 1, 0, palette.Length - 1);
        return palette[i0].Lerp(palette[i1], Mathf.SmoothStep(0.35f, 0.65f, Mathf.PosMod(phase, 1.0f)));
    }

    public static Color SampleLandBaseColor(float height)
    {
        var valley = new Color(0.839f, 0.863f, 0.698f);
        var slope = new Color(0.937f, 0.890f, 0.698f);
        var high = new Color(0.898f, 0.761f, 0.490f);
        if (height < 4.6f)
            return new Color(0.761f, 0.796f, 0.620f).Lerp(valley, Mathf.SmoothStep(2.0f, 4.6f, height));
        if (height < 6.3f)
            return valley.Lerp(slope, Mathf.SmoothStep(4.6f, 6.3f, height));
        if (height < 10.6f)
            return slope.Lerp(high, Mathf.SmoothStep(6.6f, 10.6f, height));
        return high.Lerp(new Color(0.847f, 0.624f, 0.400f), Mathf.SmoothStep(10.6f, 17.0f, height));
    }

    public static Color sample_land_base_color(float height) => SampleLandBaseColor(height);

    public Vector4[] BuildChunk(Rect2 rect, TerrainField terrain, IReadOnlyList<Rect2> fortresses)
    {
        if (terrain == null) return Array.Empty<Vector4>();
        if (terrain.FieldMode == TerrainField.Mode.InfiniteStream && terrain.WorldGen != null)
        {
            _csPlacer ??= new ForestPlacerCs();
            float stepCs = MathF.Max(1.0f, base_canopy_radius * hex_spacing_ratio);
            float pad = stepCs * (1.0f + CellJitter + contour_nudge_max_ratio) + base_canopy_radius * 1.25f + cliff_buffer_margin + 4.0f;
            var lo = new Vector2I((int)MathF.Floor((rect.Position.X - pad) / TerrainFieldCs.ChunkSizeM), (int)MathF.Floor((rect.Position.Y - pad) / TerrainFieldCs.ChunkSizeM));
            var hi = new Vector2I((int)MathF.Floor((rect.End.X + pad) / TerrainFieldCs.ChunkSizeM), (int)MathF.Floor((rect.End.Y + pad) / TerrainFieldCs.ChunkSizeM));
            int count = (hi.X - lo.X + 1) * (hi.Y - lo.Y + 1);
            var cCoords = new int[count * 2];
            var cHeights = new Godot.Collections.Array();
            var cWaters = new Godot.Collections.Array();
            var cForests = new Godot.Collections.Array();
            var cSdfs = new Godot.Collections.Array();
            int idx = 0;
            for (int cy = lo.Y; cy <= hi.Y; cy++)
            {
                for (int cx = lo.X; cx <= hi.X; cx++)
                {
                    var ch = terrain.GetOrGenerateChunk(new Vector2I(cx, cy));
                    cCoords[idx++] = cx;
                    cCoords[idx++] = cy;
                    cHeights.Add(ch.HeightGrid);
                    cWaters.Add(ch.WaterDepthGrid);
                    cForests.Add(ch.ForestGrid);
                    cSdfs.Add(ch.RiverSdfHalo);
                }
            }
            var fortsUntyped = new Godot.Collections.Array();
            if (fortresses != null)
                for (int i = 0; i < fortresses.Count; i++) fortsUntyped.Add(fortresses[i]);
            return _csPlacer.BuildChunkInfinite(
                rect, _seed, base_canopy_radius, hex_spacing_ratio, core_keep_prob, min_dist_ratio,
                forest_edge_threshold, forest_core_threshold, MaxTreeSlope(), TerrainFieldCs.CliffGradient,
                cliff_buffer_margin, contour_nudge_max_ratio, fortsUntyped,
                cCoords, cHeights, cWaters, cForests, cSdfs);
        }

        // Fixed-grid fallback in pure C#
        float step = MathF.Max(1.0f, base_canopy_radius * hex_spacing_ratio);
        float rowStride = step * HexHeight;
        float margin = step * (CellJitter + contour_nudge_max_ratio);
        var points = new List<Vector4>();
        var candidates = new Dictionary<Vector2I, Vector4>();
        var survivors = new Dictionary<Vector2I, bool>();
        float minRadiusSq = MathF.Pow(base_canopy_radius * min_dist_ratio, 2.0f);

        int y0 = (int)MathF.Floor((rect.Position.Y - margin) / rowStride) - 1;
        int y1 = (int)MathF.Ceiling((rect.End.Y + margin) / rowStride) + 1;
        int x0 = (int)MathF.Floor((rect.Position.X - margin) / step) - 1;
        int x1 = (int)MathF.Ceiling((rect.End.X + margin) / step) + 1;

        for (int row = y0; row <= y1; row++)
        {
            float rowOffset = (row & 1) != 0 ? 0.5f * step : 0.0f;
            for (int col = x0; col <= x1; col++)
            {
                var cell = new Vector2I(col, row);
                var p = new Vector2(col * step + rowOffset, row * rowStride);
                p += new Vector2((CellHash01(cell, 11) - 0.5f) * 2.0f * CellJitter * step,
                                 (CellHash01(cell, 23) - 0.5f) * 2.0f * CellJitter * rowStride);
                if (!terrain.GetWorldRect().HasPoint(p)) continue;
                float dens = terrain.GetForestDensity(p);
                if (dens < forest_edge_threshold) continue;
                if (terrain.GetWaterDepth(p) > 0.05f || terrain.IsCliff(p)) continue;
                var grad = terrain.GetGradient(p);
                if (grad.Length() > MaxTreeSlope()) continue;
                if (fortresses != null)
                {
                    bool insideFort = false;
                    for (int fi = 0; fi < fortresses.Count; fi++)
                        if (fortresses[fi].Grow(base_canopy_radius * 1.1f).HasPoint(p)) { insideFort = true; break; }
                    if (insideFort) continue;
                }
                float keepProb = Mathf.Lerp(0.35f, core_keep_prob, Mathf.SmoothStep(forest_edge_threshold, forest_core_threshold, dens));
                if (CellHash01(cell, 37) > keepProb) continue;
                float radius = base_canopy_radius * Mathf.Lerp(0.76f, 1.28f, CellHash01(cell, 53));
                int style = ((int)(CellHash01(cell, 71) * 4.0f) & 3)
                    | (((CellHash01(cell, 83) > 0.5f) ? 1 : 0) << 2)
                    | (((int)(CellHash01(cell, 97) * 127.0f) & 127) << 3)
                    | (((int)(CellHash01(cell, 113) * 255.0f) & 255) << 10)
                    | (((CellHash01(cell, 131) > 0.5f) ? 1 : 0) << 20);
                candidates[cell] = new Vector4(p.X, p.Y, radius, style);
            }
        }
        foreach (var kv in candidates)
        {
            var cell = kv.Key;
            var cand = kv.Value;
            var pos = new Vector2(cand.X, cand.Y);
            if (!rect.HasPoint(pos)) continue;
            bool ok = true;
            for (int dy = -1; dy <= 1 && ok; dy++)
                for (int dx = -1; dx <= 1 && ok; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var nb = new Vector2I(cell.X + dx, cell.Y + dy);
                    if (survivors.ContainsKey(nb) && candidates.TryGetValue(nb, out var nc))
                        if (pos.DistanceSquaredTo(new Vector2(nc.X, nc.Y)) < minRadiusSq) ok = false;
                }
            if (ok) { survivors[cell] = true; points.Add(cand); }
        }
        return points.ToArray();
    }

    public Vector4[] build_chunk(Rect2 rect, GodotObject terrain, Godot.Collections.Array<Rect2> fortresses)
    {
        int mode = terrain.Get("mode").AsInt32();
        var worldGenObj = terrain.Get("world_gen");
        if (mode == 1 && worldGenObj.VariantType != Variant.Type.Nil)
        {
            _csPlacer ??= new ForestPlacerCs();
            float stepCs = MathF.Max(1.0f, base_canopy_radius * hex_spacing_ratio);
            float pad = stepCs * (1.0f + CellJitter + contour_nudge_max_ratio) + base_canopy_radius * 1.25f + cliff_buffer_margin + 4.0f;
            var lo = new Vector2I((int)MathF.Floor((rect.Position.X - pad) / TerrainFieldCs.ChunkSizeM), (int)MathF.Floor((rect.Position.Y - pad) / TerrainFieldCs.ChunkSizeM));
            var hi = new Vector2I((int)MathF.Floor((rect.End.X + pad) / TerrainFieldCs.ChunkSizeM), (int)MathF.Floor((rect.End.Y + pad) / TerrainFieldCs.ChunkSizeM));
            int count = (hi.X - lo.X + 1) * (hi.Y - lo.Y + 1);
            var cCoords = new int[count * 2];
            var cHeights = new Godot.Collections.Array();
            var cWaters = new Godot.Collections.Array();
            var cForests = new Godot.Collections.Array();
            var cSdfs = new Godot.Collections.Array();
            int idx = 0;
            for (int cy = lo.Y; cy <= hi.Y; cy++)
            {
                for (int cx = lo.X; cx <= hi.X; cx++)
                {
                    var ch = terrain.Call("get_or_generate_chunk", new Vector2I(cx, cy)).AsGodotObject();
                    cCoords[idx++] = cx;
                    cCoords[idx++] = cy;
                    cHeights.Add(ch.Get("height_grid"));
                    cWaters.Add(ch.Get("water_depth_grid"));
                    cForests.Add(ch.Get("forest_grid"));
                    cSdfs.Add(ch.Get("river_sdf_halo"));
                }
            }
            var fortsUntyped = new Godot.Collections.Array();
            for (int i = 0; i < fortresses.Count; i++) fortsUntyped.Add(fortresses[i]);
            return _csPlacer.BuildChunkInfinite(
                rect, _seed, base_canopy_radius, hex_spacing_ratio, core_keep_prob, min_dist_ratio,
                forest_edge_threshold, forest_core_threshold, MaxTreeSlope(), TerrainFieldCs.CliffGradient,
                cliff_buffer_margin, contour_nudge_max_ratio, fortsUntyped,
                cCoords, cHeights, cWaters, cForests, cSdfs);
        }

        return BuildChunkFixedGd(rect, terrain, fortresses);
    }

    private Vector4[] BuildChunkFixedGd(Rect2 rect, GodotObject terrain, Godot.Collections.Array<Rect2> fortresses)
    {
        float step = MathF.Max(1.0f, base_canopy_radius * hex_spacing_ratio);
        float rowStride = step * HexHeight;
        float margin = step * (CellJitter + contour_nudge_max_ratio);
        var points = new List<Vector4>();
        var candidates = new Dictionary<Vector2I, Vector4>();
        var survivors = new Dictionary<Vector2I, bool>();
        float minRadiusSq = MathF.Pow(base_canopy_radius * min_dist_ratio, 2.0f);
        int mode = terrain.Get("mode").AsInt32();
        var worldRect = mode == 0 ? terrain.Call("get_world_rect").AsRect2() : new Rect2();

        int rLo = (int)MathF.Floor((rect.Position.Y - margin) / rowStride);
        int rHi = (int)MathF.Ceiling((rect.End.Y + margin) / rowStride);
        for (int r = rLo; r <= rHi; r++)
        {
            float offset = r * 0.5f;
            int qLo = (int)MathF.Floor((rect.Position.X - margin) / step - offset);
            int qHi = (int)MathF.Ceiling((rect.End.X + margin) / step - offset);
            for (int q = qLo; q <= qHi; q++)
            {
                var cell = new Vector2I(q, r);
                var tree = CandidateGd(cell, step, terrain, mode, worldRect, fortresses, candidates);
                var pos = new Vector2(tree.X, tree.Y);
                if (tree.Z <= 0.0f || !rect.HasPoint(pos))
                    continue;
                if (!SurvivesThinningGd(cell, step, minRadiusSq, terrain, mode, worldRect, fortresses, candidates, survivors))
                    continue;
                foreach (var delta in Neighbors)
                {
                    if (SurvivesThinningGd(cell + delta, step, minRadiusSq, terrain, mode, worldRect, fortresses, candidates, survivors))
                    {
                        points.Add(tree);
                        break;
                    }
                }
            }
        }
        return points.ToArray();
    }

    private bool SurvivesThinningGd(Vector2I cell, float step, float minRadiusSq, GodotObject terrain, int mode, Rect2 worldRect,
        Godot.Collections.Array<Rect2> fortresses, Dictionary<Vector2I, Vector4> candidates, Dictionary<Vector2I, bool> survivors)
    {
        if (survivors.TryGetValue(cell, out bool cached))
            return cached;
        survivors[cell] = false;
        var tree = CandidateGd(cell, step, terrain, mode, worldRect, fortresses, candidates);
        if (tree.Z <= 0.0f)
            return false;
        var pos = new Vector2(tree.X, tree.Y);
        int rank = ((int)tree.W) & 0xfffff;
        foreach (var delta in Neighbors)
        {
            var other = CandidateGd(cell + delta, step, terrain, mode, worldRect, fortresses, candidates);
            int otherRank = ((int)other.W) & 0xfffff;
            bool wins = otherRank > rank || (otherRank == rank && (delta.Y > 0 || (delta.Y == 0 && delta.X > 0)));
            if (other.Z > 0.0f && wins && pos.DistanceSquaredTo(new Vector2(other.X, other.Y)) < minRadiusSq)
                return false;
        }
        survivors[cell] = true;
        return true;
    }

    private Vector4 CandidateGd(Vector2I cell, float step, GodotObject terrain, int mode, Rect2 worldRect,
        Godot.Collections.Array<Rect2> fortresses, Dictionary<Vector2I, Vector4> cache)
    {
        if (cache.TryGetValue(cell, out var cached))
            return cached;
        long key = GD.Hash(new Vector3I(cell.X, cell.Y, _seed));
        int style = (int)(GD.Hash(new Vector3I(cell.Y, _seed ^ 14813, cell.X)) & 0xfffff);
        var center = new Vector2(step * (cell.X + cell.Y * 0.5f), step * HexHeight * cell.Y);
        var offset = Vector2.FromAngle(((key & 4095) / 4096.0f) * Mathf.Tau);
        offset *= step * CellJitter * MathF.Sqrt(((key >> 12) & 1023) / 1023.0f);
        var p = center + offset;
        cache[cell] = Vector4.Zero;

        float keepRoll = ((key >> 22) & 1023) / 1023.0f;
        if (keepRoll > MathF.Max(0.45f, core_keep_prob))
            return Vector4.Zero;
        if (mode == 0 && !worldRect.HasPoint(p))
            return Vector4.Zero;
        float density = terrain.Call("get_forest_density", p).AsSingle();
        if (density < forest_edge_threshold)
            return Vector4.Zero;
        float edge = Mathf.SmoothStep(forest_edge_threshold, forest_core_threshold, density);
        float height = terrain.Call("get_height", p).AsSingle();
        float highland = Mathf.SmoothStep(0.42f, 0.82f, height / HighlandTopM);
        float keep = Mathf.Lerp(0.45f, core_keep_prob, edge) * Mathf.Lerp(1.0f, 0.62f, highland);
        if (keepRoll > keep)
            return Vector4.Zero;
        float radius = base_canopy_radius * Mathf.Lerp(0.84f, 1.20f, ((style >> 10) & 1023) / 1023.0f);
        radius *= Mathf.Lerp(0.76f, 1.04f, edge) * Mathf.Lerp(1.0f, 0.76f, highland);
        float shadowLen = ShadowOffset.Length();
        for (int i = 0; i < fortresses.Count; i++)
        {
            if (fortresses[i].Grow(radius + shadowLen).HasPoint(p))
                return Vector4.Zero;
        }
        if (terrain.Call("get_water_depth", p).AsSingle() > 0.01f || terrain.Call("get_river_geometry", p).AsVector2().X <= radius + 2.0f)
            return Vector4.Zero;
        float maxSlope = MaxTreeSlope();
        float maxSlopeSq = maxSlope * maxSlope;
        if (terrain.Call("get_gradient", p).AsVector2().LengthSquared() >= maxSlopeSq)
            return Vector4.Zero;
        ReadOnlySpan<Vector2> axes = stackalloc Vector2[] { Vector2.Right, Vector2.Down, Vector2.Left, Vector2.Up };
        for (int i = 0; i < axes.Length; i++)
        {
            var foot = p + axes[i] * (radius + 0.9f);
            if (terrain.Call("get_gradient", foot).AsVector2().LengthSquared() >= maxSlopeSq)
                return Vector4.Zero;
        }
        float cliffLimitSq = MathF.Pow(TerrainFieldCs.CliffGradient * 0.88f, 2.0f);
        float guardR = radius + cliff_buffer_margin;
        for (int i = 0; i < 8; i++)
        {
            var probe = p + Vector2.FromAngle(i * Mathf.Tau / 8.0f) * guardR;
            if (terrain.Call("get_gradient", probe).AsVector2().LengthSquared() >= cliffLimitSq
                || terrain.Call("get_water_depth", probe).AsSingle() > 0.01f)
                return Vector4.Zero;
        }
        bool sparse = edge <= 0.55f || highland >= 0.45f;
        var tree = new Vector4(p.X, p.Y, radius, style | ((sparse ? 1 : 0) << 20));
        cache[cell] = tree;
        return tree;
    }

    private float CellHash01(Vector2I cell, int salt)
    {
        uint h = (uint)(cell.X * 374761393) ^ (uint)(cell.Y * 668265263) ^ (uint)((_seed + salt) * 1274126177);
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return (h & 0x00FFFFFFu) / 16777215.0f;
    }
}
