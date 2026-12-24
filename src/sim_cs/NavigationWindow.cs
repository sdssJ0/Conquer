using Godot;
using System;
using System.Collections.Generic;

namespace Conquerer.Sim;

// World-local publication policy. Queries select an origin only. The world
// publishes a completed terrain window before applying a late road revision.
public sealed class NavigationWindow
{
    private readonly List<Vector2> _warm = new(8);
    private Vector2 _focus;
    private bool _focused;
    private float _span, _align, _chunk;

    internal struct DeferredOrder
    {
        public int SquadId;
        public Vector2 Start;
        public Vector2 Goal;
        public float Facing;
        public bool ForceMarch;
        public bool Sprint;
        public bool RallyMode;
    }

    private readonly Dictionary<int, DeferredOrder> _deferred = new();
    private readonly List<int> _deferredQueue = new();
    private int _lastOrderRebuildTick = -1;

    public bool HasDeferredOrders => _deferred.Count > 0;
    internal int DeferredCount => _deferred.Count;
    internal bool IsOrderDeferred(int squadId) => _deferred.ContainsKey(squadId);

    public void Configure(float span, float alignment, float chunk)
    {
        _span = span;
        _align = alignment;
        _chunk = chunk;
    }

    public void Invalidate()
    {
        _warm.Clear();
        _focused = false;
        _deferred.Clear();
        _deferredQueue.Clear();
        _lastOrderRebuildTick = -1;
    }

    internal bool PublishedOrderThisTick(int tick) => _lastOrderRebuildTick == tick;

    public void NotifyOrderRebuild(int tick)
    {
        _lastOrderRebuildTick = tick;
    }

    private bool CoversOrder(Vector2 origin, Vector2 start, Vector2 goal)
    {
        bool Inside(Vector2 point, float margin) =>
            point.X >= origin.X + margin && point.X <= origin.X + _span - margin &&
            point.Y >= origin.Y + margin && point.Y <= origin.Y + _span - margin;
        return (Inside(start, 6) && Inside(goal, 6)) || Inside(start, 22);
    }

    internal bool ShouldDeferOrder(int tick, Vector2 start, Vector2 goal, Vector2 current, bool dirty, TerrainField field)
    {
        if (!dirty && CoversOrder(current, start, goal)) return false;
        if (_lastOrderRebuildTick == tick && !dirty) return true;
        if (field.WorldGen == null) return false;
        var desired = OriginForOrder(start, goal, current, dirty, field.Chunks.ContainsKey, false);
        if (!desired.IsFinite()) return false;
        var rect = GroundWindow(desired);
        for (int y = rect.Position.Y; y < rect.End.Y; ++y)
        for (int x = rect.Position.X; x < rect.End.X; ++x)
            if (!field.Chunks.ContainsKey(new(x, y))) return true;
        return false;
    }

    internal Rect2I GroundWindow(Vector2 origin)
    {
        var lo = Chunk(origin - Vector2.One * 4);
        var hi = Chunk(origin + Vector2.One * (_span + 4));
        return new Rect2I(lo, hi - lo + Vector2I.One);
    }

    public void EnqueueDeferredOrder(int squadId, Vector2 start, Vector2 goal, float facing, bool forceMarch, bool rallyMode, bool sprint = false)
    {
        if (!_deferred.ContainsKey(squadId))
            _deferredQueue.Add(squadId);
        _deferred[squadId] = new DeferredOrder
        {
            SquadId = squadId,
            Start = start,
            Goal = goal,
            Facing = facing,
            ForceMarch = forceMarch,
            Sprint = sprint,
            RallyMode = rallyMode,
        };
    }

    public void CancelDeferredOrder(int squadId)
    {
        if (_deferred.Remove(squadId)) _deferredQueue.Remove(squadId);
    }

    // The FIFO remains live during a survey. Replacing or cancelling an order
    // changes what will actually run, even when its terrain is already in flight.
    internal Vector2 NextWindow(Vector2 current, TerrainField field, Func<int, Vector2?> liveAnchor = null)
    {
        while (_deferredQueue.Count > 0)
        {
            int headId = _deferredQueue[0];
            if (!_deferred.TryGetValue(headId, out var first))
            {
                _deferredQueue.RemoveAt(0);
                continue;
            }
            if (liveAnchor != null)
            {
                var curPos = liveAnchor(headId);
                if (!curPos.HasValue)
                {
                    _deferred.Remove(headId);
                    _deferredQueue.RemoveAt(0);
                    continue;
                }
                first.Start = curPos.Value;
                _deferred[headId] = first;
            }
            var origin = OriginForOrder(first.Start, first.Goal, current, false, field.Chunks.ContainsKey, false);
            return origin.IsFinite() ? origin : current;
        }
        return current;
    }

    internal void DrainWindowBatch(Vector2 origin, List<DeferredOrder> batch)
    {
        batch.Clear();
        int kept = 0;
        for (int i = 0; i < _deferredQueue.Count; ++i)
        {
            int id = _deferredQueue[i];
            var order = _deferred[id];
            if (i == 0 || CoversOrder(origin, order.Start, order.Goal))
            {
                batch.Add(order);
                _deferred.Remove(id);
            }
            else _deferredQueue[kept++] = id;
        }
        _deferredQueue.RemoveRange(kept, _deferredQueue.Count - kept);
    }

    public void Published(Vector2 origin)
    {
        _warm.Remove(origin);
        if (_warm.Count == 8) _warm.RemoveAt(7);
        _warm.Insert(0, origin);
    }

    public Vector2 Focus(Vector3[] anchors)
    {
        Vector2 all = default, moving = default, near = default;
        int count = 0, nearby = 0;
        foreach (var anchor in anchors)
        {
            Vector2 p = new(anchor.X, anchor.Y);
            all += p;
            if (anchor.Z == 0) continue;
            moving += p;
            count++;
            if (_focused && p.DistanceSquaredTo(_focus) <= 105 * 105)
            {
                near += p;
                nearby++;
            }
        }
        if (count == 0) return _focused ? _focus : all / Math.Max(1, anchors.Length);
        _focused = true;
        return _focus = nearby > 0 ? near / nearby : moving / count;
    }

    public Vector2 OriginFor(Vector2 center)
    {
        float Aligned(float v) => (float)(Math.Floor((v - _span * 0.5) / _align) * _align);
        return new(Aligned(center.X), Aligned(center.Y));
    }

    public Vector2 Recenter(Vector2 focus, Vector2 current, float radius, bool dirty)
    {
        if (!dirty && Math.Abs((double)focus.X - current.X) <= radius &&
            Math.Abs((double)focus.Y - current.Y) <= radius) return Vector2.Inf;
        return OriginFor(focus);
    }

    private Vector2I Chunk(Vector2 p) => new((int)Math.Floor(p.X / (double)_chunk), (int)Math.Floor(p.Y / (double)_chunk));

    public Vector2 OriginForOrder(Vector2 start, Vector2 goal, Vector2 current, bool dirty,
        Func<Vector2I, bool> isResident = null, bool commitFocus = true)
    {
        Vector2 focus = start + (goal - start).LimitLength(44);
        if (commitFocus)
        {
            _focus = focus;
            _focused = true;
        }
        if (!dirty && CoversOrder(current, start, goal)) return Vector2.Inf;
        Vector2 preferred = OriginFor(focus), best = preferred, span = Vector2.One * _span;
        bool local = new Rect2(preferred, span).Grow(-4).HasPoint(goal);
        int missing = int.MaxValue;
        for (int i = -1; i < _warm.Count; ++i)
        {
            var origin = i < 0 ? preferred : _warm[i];
            var bounds = new Rect2(origin, span);
            if (!bounds.Grow(-36).HasPoint(start) || (local && !bounds.Grow(-4).HasPoint(goal))) continue;
            var lo = Chunk(origin - Vector2.One * 4);
            var hi = Chunk(origin + span + Vector2.One * 4);
            int cold = 0;
            for (int y = lo.Y; y <= hi.Y && cold < missing; ++y)
            for (int x = lo.X; x <= hi.X; ++x)
                if (isResident == null || !isResident(new Vector2I(x, y))) cold++;
            if (cold >= missing) continue;
            best = origin;
            missing = cold;
            if (cold == 0) break;
        }
        return !dirty && best == current ? Vector2.Inf : best;
    }
}
