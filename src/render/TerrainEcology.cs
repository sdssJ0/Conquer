using System;
using System.Collections.Generic;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Decorative mountain scree / ecological props renderer.
/// Ported from src/render/terrain_ecology.gd.
/// </summary>
public partial class TerrainEcology : Node2D
{
    private const float Px = RenderConstants.PixelsPerMeter;
    public const int Capacity = 2048;
    public static readonly bool ShowMountainScree = false;

    private BattleVfx.RingPool _props;
    private readonly Dictionary<Vector2I, Vector4[]> _cache = new();
    private readonly List<Vector2I> _visible = new();
    private TerrainField _terrain;
    private int _terrainVersion = -1;
    private Rect2I _lastChunkWindow;
    private int _lastLoadedCount = -1;

    public TerrainEcology()
    {
        EcoAtlas.Prepare();
        var quad = new QuadMesh();
        _props = new BattleVfx.RingPool("MountainScree", Capacity, 0, EcoAtlas.Shader, quad);
        EcoAtlas.ApplyTo(_props, 0);
        AddChild(_props);
    }

    public void RoadsChanged()
    {
        _lastLoadedCount = -1;
        _visible.Clear();
    }

    public void Sync(BattleWorld world, Rect2 rect, float zoom, Dictionary<Vector2I, TerrainLayer.ChunkVisualNode> loadedChunks)
    {
        if (!ShowMountainScree) { _props.Hide(); return; }
        var terrain = world?.Terrain;
        int terrainVer = world?.LandformVersion ?? -1;
        if (terrain != _terrain || terrainVer != _terrainVersion)
        {
            _terrain = terrain; _terrainVersion = terrainVer;
            _cache.Clear(); _visible.Clear(); _lastLoadedCount = -1;
            _props.Multimesh.VisibleInstanceCount = 0;
        }
        if (terrain == null || terrain.IsFlat || zoom < 0.23f) { _props.Hide(); return; }
        _props.Show();

        const float cs = TerrainField.ChunkSizeM;
        var lo = new Vector2I((int)MathF.Floor(rect.Position.X / cs), (int)MathF.Floor(rect.Position.Y / cs));
        var hi = new Vector2I((int)MathF.Floor(rect.End.X / cs), (int)MathF.Floor(rect.End.Y / cs));
        var window = new Rect2I(lo, hi - lo + Vector2I.One);
        if (window == _lastChunkWindow && loadedChunks.Count == _lastLoadedCount) return;
        _lastChunkWindow = window; _lastLoadedCount = loadedChunks.Count;

        var keys = new List<Vector2I>();
        for (int y = lo.Y; y <= hi.Y; y++)
            for (int x = lo.X; x <= hi.X; x++)
            {
                var coord = new Vector2I(x, y);
                if (!world.IsInfiniteWorld || loadedChunks.ContainsKey(coord)) keys.Add(coord);
            }
        if (keys.Count == _visible.Count)
        {
            bool same = true;
            for (int i = 0; i < keys.Count; i++) if (keys[i] != _visible[i]) { same = false; break; }
            if (same) return;
        }
        _visible.Clear(); _visible.AddRange(keys);

        var stale = new List<Vector2I>();
        foreach (var c in _cache.Keys)
            if (c.X < lo.X - 1 || c.X > hi.X + 1 || c.Y < lo.Y - 1 || c.Y > hi.Y + 1) stale.Add(c);
        foreach (var c in stale) _cache.Remove(c);

        int count = 0;
        var mm = _props.Multimesh;
        foreach (var coord in keys)
        {
            loadedChunks.TryGetValue(coord, out var tile);
            if (!_cache.ContainsKey(coord))
                _cache[coord] = (tile != null && tile.Prepared) ? tile.Props : BuildProps(_terrain, coord, (int)world.Rng.Seed);
            foreach (var def in _cache[coord])
            {
                var p = new Vector2(def.X, def.Y);
                if (tile != null && tile.OnRoad(p, 2.0f)) continue;
                int kind = (int)def.Z;
                float angle = Mathf.PosMod(def.X * 2.863f + def.Y * 1.949f, Mathf.Tau);
                float aspect = EcoAtlas.Frames[kind].Region.Size.Aspect();
                var size = new Vector2(MathF.Min(aspect, 1.0f), MathF.Min(1.0f / aspect, 1.0f)) * def.W;
                mm.SetInstanceTransform2D(count, new Transform2D(angle, size * Px, 0.0f, p * Px));
                mm.SetInstanceColor(count, new Color(0.93f, 0.89f, 0.81f, 0.88f));
                mm.SetInstanceCustomData(count, new Color(kind, 0, 0, 0));
                count++;
                if (count == Capacity) break;
            }
            if (count == Capacity) break;
        }
        mm.VisibleInstanceCount = count;
    }

    public static Vector4[] BuildProps(TerrainField field, Vector2I coord, int seedValue)
    {
        if (!ShowMountainScree) return Array.Empty<Vector4>();
        var result = new List<Vector4>();
        var rng = new RandomNumberGenerator { Seed = (ulong)HashCode.Combine(coord.X, coord.Y, seedValue) };
        const float cs = TerrainField.ChunkSizeM;
        var origin = new Vector2(coord.X, coord.Y) * cs;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                var p = origin + (new Vector2(x, y) + new Vector2(rng.Randf(), rng.Randf())) * (cs / 8.0f);
                var grad = field.GetGradient(p);
                float slope = grad.Length();
                if (slope <= 0.22f || slope >= TerrainField.CliffGradient || field.GetHeight(p) < 5.5f) continue;
                if (field.GetRiverGeometry(p).X < 1.9f || field.GetWaterDepth(p) > 0.05f) continue;
                var dir = grad.Normalized();
                if (field.GetGradient(p + dir * 1.6f).Length() >= 0.72f || field.GetGradient(p + dir * 3.2f).Length() >= 0.72f)
                    result.Add(new Vector4(p.X, p.Y, rng.RandiRange(0, 3), rng.RandfRange(0.95f, 1.65f)));
            }
        }
        return result.ToArray();
    }
}
