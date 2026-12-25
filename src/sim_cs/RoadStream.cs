using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Isolated background planner for navigation road masks, off-screen marches, and visual tiles.
/// Completed tiles enter the cache on the main thread.
/// Ported from src/sim/road_stream.gd.
/// </summary>
public sealed class RoadStream : IDisposable
{
    public readonly record struct TileData(Image Mask, List<RoadNetwork.Settlement> Settlements, List<TerrainField.BridgeDef> RoadBridges);

    private sealed class Survey
    {
        public readonly TerrainField Field = new();
        public readonly List<Vector2I> Keys = new();
        public Dictionary<Vector2I, TerrainField.TerrainChunk> GroundResult = new();
        public readonly Dictionary<Vector2I, (byte[] Pixels, List<RoadNetwork.Settlement> Stops, List<TerrainField.BridgeDef> RoadBridges)> TileResult = new();

        public Survey(TerrainField source)
        {
            var gen = source.WorldGen.CopyForWorker();
            Field.SetupInfiniteStream(gen, source.MacroPlanner != null ? new MacroWorldPlanner(gen) : null);
        }

        public void GenerateGround()
        {
            foreach (var key in Keys)
                GroundResult[key] = Field.GetOrGenerateChunk(key);
        }

        public void Bake()
        {
            foreach (var key in Keys)
            {
                var rect = new Rect2(new Vector2(key.X * TerrainField.ChunkSizeM, key.Y * TerrainField.ChunkSizeM), Vector2.One * TerrainField.ChunkSizeM);
                var mask = RoadMask.Raster(Field, key);
                var stops = Field.MacroPlanner == null
                    ? new List<RoadNetwork.Settlement>()
                    : Field.MacroPlanner.Roads.SettlementsForChunk(Field.MacroPlanner, rect);
                var bridges = Field.MacroPlanner == null
                    ? new List<TerrainField.BridgeDef>()
                    : Field.MacroPlanner.Roads.RoadBridgesForChunk(Field.MacroPlanner, rect);
                TileResult[key] = (mask, stops, bridges);
            }
        }
    }

    public readonly Dictionary<Vector2I, TileData> Tiles = new();
    public event Action<List<RoadNetwork.Settlement>> SettlementsCollected;
    private TerrainField _source;
    private Survey _ground;
    private TerrainField _groundSource;
    private Task _groundTask;
    private Survey _worker;
    private Task _task;
    private HashSet<Vector2I> _required = new();
    private HashSet<Vector2I> _published = new();
    private Rect2I _window;
    private Rect2I _prefetch;

    public void Dispose()
    {
        try { _groundTask?.Wait(); } catch { }
        try { _task?.Wait(); } catch { }
    }

    private bool Collect(TerrainField field)
    {
        if (_task != null)
        {
            if (!_task.IsCompleted) return false;
            _task.GetAwaiter().GetResult();
            _task = null;
            if (field == _source)
            {
                foreach (var (k, v) in _worker.TileResult)
                {
                    Tiles[k] = new TileData(RoadMask.Upload(v.Pixels), v.Stops, v.RoadBridges);
                    if (v.RoadBridges != null && v.RoadBridges.Count > 0)
                        field.ApplyRoadBridges(v.RoadBridges);
                    if (v.Stops != null && v.Stops.Count > 0)
                        SettlementsCollected?.Invoke(v.Stops);
                }
            }
            _worker.TileResult.Clear();
            _worker.Keys.Clear();
        }
        if (field != _source)
        {
            _source = field;
            _worker = field?.WorldGen != null ? new Survey(field) : null;
        }
        return _worker != null;
    }

    public void Reset()
    {
        _source = _groundSource = null;
        Tiles.Clear();
        _required.Clear();
        _published.Clear();
        _window = new Rect2I();
        _prefetch = new Rect2I();
    }

    private void QueueRect(Rect2I rect, int limit)
    {
        for (int y = rect.Position.Y; y < rect.End.Y; y++)
        {
            for (int x = rect.Position.X; x < rect.End.X; x++)
            {
                var key = new Vector2I(x, y);
                if (!Tiles.ContainsKey(key))
                {
                    _worker.Keys.Add(key);
                    if (_worker.Keys.Count >= limit) return;
                }
            }
        }
    }

    public void Pump(TerrainField field, Rect2I visible = default, bool startJobs = true)
    {
        if (!Collect(field) || !startJobs) return;
        foreach (var key in _required)
        {
            if (_window.HasPoint(key) && !Tiles.ContainsKey(key))
                _worker.Keys.Add(key);
        }
        if (_worker.Keys.Count == 0)
        {
            foreach (var key in _required)
            {
                if (!Tiles.ContainsKey(key))
                {
                    _worker.Keys.Add(key);
                    if (_worker.Keys.Count >= 4) break;
                }
            }
        }
        if (_worker.Keys.Count == 0 && visible.Size != Vector2I.Zero)
            QueueRect(visible, 6);
        if (_worker.Keys.Count == 0 && _prefetch.Size != Vector2I.Zero)
            QueueRect(_prefetch, 6);
        if (Tiles.Count > 384)
        {
            var toRemove = new List<Vector2I>();
            foreach (var key in Tiles.Keys)
            {
                if (!_required.Contains(key) && !visible.HasPoint(key) && !_prefetch.HasPoint(key))
                {
                    toRemove.Add(key);
                    if (Tiles.Count - toRemove.Count <= 320) break;
                }
            }
            foreach (var key in toRemove) Tiles.Remove(key);
        }
        if (_worker.Keys.Count > 0)
            _task = Task.Run(_worker.Bake);
    }

    private bool CollectGround(TerrainField field)
    {
        if (_groundTask != null)
        {
            if (!_groundTask.IsCompleted) return false;
            _groundTask.GetAwaiter().GetResult();
            _groundTask = null;
            if (field == _groundSource)
            {
                foreach (var chunk in _ground.GroundResult.Values)
                    field.AcceptGenerated(chunk);
            }
            _ground.GroundResult.Clear();
            _ground.Keys.Clear();
        }
        return true;
    }

    // Prioritize a pending command over speculative prefetch. Only publish a
    // complete window. A cancelled command can warm terrain but never move units.
    internal bool EnsureOrderGround(TerrainField field, Rect2I window)
    {
        if (field.WorldGen == null) return true;
        bool idle = CollectGround(field);
        for (int y = window.Position.Y; y < window.End.Y; ++y)
        for (int x = window.Position.X; x < window.End.X; ++x)
        {
            var key = new Vector2I(x, y);
            if (field.Chunks.ContainsKey(key)) continue;
            if (!idle) return false;
            if (field != _groundSource)
            {
                _groundSource = field;
                _ground = new Survey(field);
            }
            _ground.Keys.Add(key);
        }
        if (!idle || _ground == null || _ground.Keys.Count == 0) return true;
        _groundTask = Task.Run(_ground.GenerateGround);
        return false;
    }

    public void WarmGround(TerrainField field, int tickCount, Vector2 navOrigin, int navWidth, int navHeight, float navCellSize,
        Func<Vector2, float, bool> isInsideWindow, IReadOnlyList<(int Faction, bool SimActive, bool HasSoldiers, Vector2 AnchorPos, Vector2 TargetPos)> squads)
    {
        if (!CollectGround(field)) return;
        if (tickCount % 6 != 0 || field?.WorldGen == null) return;
        foreach (var sq in squads)
        {
            if (sq.Faction != 0 || !sq.SimActive || !sq.HasSoldiers || !isInsideWindow(sq.AnchorPos, 0.0f))
                continue;
            var delta = sq.TargetPos - sq.AnchorPos;
            if (delta.LengthSquared() < 64.0f) continue;
            var center = sq.AnchorPos + delta.LimitLength(68.0f);
            var halfSize = new Vector2(navWidth - 1, navHeight - 1) * navCellSize * 0.5f;
            var lo = TerrainField.WorldToChunkCoord(center - halfSize - Vector2.One * 20.0f);
            var hi = TerrainField.WorldToChunkCoord(center + halfSize + Vector2.One * 4.0f);
            for (int y = lo.Y; y <= hi.Y; y++)
            {
                for (int x = lo.X; x <= hi.X; x++)
                {
                    var key = new Vector2I(x, y);
                    if (field.Chunks.ContainsKey(key)) continue;
                    if (field != _groundSource)
                    {
                        _groundSource = field;
                        _ground = new Survey(field);
                    }
                    _ground.Keys.Add(key);
                    if (_ground.Keys.Count >= 2) break;
                }
                if (_ground != null && _ground.Keys.Count >= 2) break;
            }
            if (_ground != null && _ground.Keys.Count > 0)
            {
                _groundTask = Task.Run(_ground.GenerateGround);
                return;
            }
        }
    }

    public bool Prepare(TerrainField field, Vector2 origin, int width, int height,
        IReadOnlyList<(bool SimActive, bool HasSoldiers, Vector2 AnchorPos)> squads, bool startJobs = false)
    {
        var lo = TerrainField.WorldToChunkCoord(origin - Vector2.One * 4.0f);
        var hi = TerrainField.WorldToChunkCoord(origin + new Vector2(width - 1, height - 1) * TerrainField.ChunkCellSize + Vector2.One * 4.0f);
        var window = new Rect2I(lo, hi - lo + Vector2I.One);
        if (window != _window)
        {
            _window = window;
            _prefetch = window.Grow(1);
        }
        var wanted = _required;
        wanted.Clear();
        for (int y = lo.Y; y <= hi.Y; y++)
            for (int x = lo.X; x <= hi.X; x++)
                wanted.Add(new Vector2I(x, y));
        if (squads != null)
        {
            foreach (var sq in squads)
                if (sq.SimActive && sq.HasSoldiers)
                    wanted.Add(TerrainField.WorldToChunkCoord(sq.AnchorPos));
        }
        Pump(field, new Rect2I(), startJobs);
        if (_published.SetEquals(wanted)) return false;

        var masks = new Dictionary<Vector2I, Image>();
        bool hasAll = true;
        foreach (var key in wanted)
        {
            if (!Tiles.TryGetValue(key, out var tile))
            {
                hasAll = false;
                if (window.HasPoint(key)) return false;
                continue;
            }
            if (tile.Mask != null) masks[key] = tile.Mask;
        }
        _published.Clear();
        if (hasAll) _published.UnionWith(wanted);
        if (MasksEqual(masks, field.RoadMasks)) return false;

        bool refresh = false;
        foreach (var key in masks.Keys)
        {
            if (window.HasPoint(key) && !field.RoadMasks.ContainsKey(key))
            {
                refresh = true;
                break;
            }
        }
        field.RoadMasks = masks;
        field.RoadRevision++;
        return refresh;
    }

    private static bool MasksEqual(Dictionary<Vector2I, Image> a, Dictionary<Vector2I, Image> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
            if (!b.TryGetValue(k, out var bv) || bv != v) return false;
        return true;
    }
}
