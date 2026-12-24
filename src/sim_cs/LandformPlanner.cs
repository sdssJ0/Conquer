using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Seeded mountain landmarks (gorge, summit, switchback, mesa, pass, basin).
/// Local x crosses the route and y follows it.
/// </summary>
public partial class LandformPlanner : RefCounted
{
    public const float Cell = 416.0f;
    public const float Radius = 136.0f;
    public const float MinOriginDist = 220.0f;
    public static readonly StringName[] Kinds =
    {
        new("gorge"), new("summit"), new("switchback"), new("mesa"), new("pass"), new("basin"),
    };
    public const int CacheSize = 96;

    public sealed class Site
    {
        public StringName Kind;
        public int KindIndex;
        public Vector2 Center;
        public Vector2 Axis;
        public float Phase;
        public float Relief;
        public float Stretch;
        public Vector2[] Route = Array.Empty<Vector2>();
        public Vector2[] Anchors = Array.Empty<Vector2>();
        public Vector3[] Trail = Array.Empty<Vector3>();
        public int[][] TrailRows = Array.Empty<int[]>();

        public Vector2 Local(Vector2 p)
        {
            var d = p - Center;
            return new Vector2(Axis.Orthogonal().Dot(d), Axis.Dot(d));
        }

        public Vector2 World(Vector2 p) => Center + Axis * p.Y + Axis.Orthogonal() * p.X;

        public float Channel(float y) =>
            7.5f * MathF.Sin(0.042f * y + Phase) + 2.1f * MathF.Sin(0.089f * y - Phase);

        public void Prepare()
        {
            if (KindIndex == 1) // summit
                return;
            var routeList = new List<Vector2>();
            if (KindIndex == 2) // switchback
            {
                Vector2[] knots =
                {
                    new(-13, -86), new(-29, -65), new(37, -45), new(-35, -20),
                    new(31, 5), new(-30, 29), new(16, 47), new(4, 62),
                };
                for (int i = 1; i < knots.Length - 1; i++)
                    knots[i].X += 5.0f * MathF.Sin(Phase + i * 2.3f);
                routeList.Add(knots[0]);
                for (int i = 1; i < knots.Length - 1; i++)
                {
                    var a = knots[i].MoveToward(knots[i - 1], 13.0f);
                    var b = knots[i].MoveToward(knots[i + 1], 13.0f);
                    for (int j = 0; j < 5; j++)
                    {
                        float t = j / 4.0f;
                        routeList.Add(a.Lerp(knots[i], t).Lerp(knots[i].Lerp(b, t), t));
                    }
                }
                routeList.Add(knots[^1]);
                float length = 0.0f;
                Trail = new Vector3[routeList.Count];
                for (int i = 0; i < routeList.Count; i++)
                {
                    if (i > 0) length += routeList[i].DistanceTo(routeList[i - 1]);
                    Trail[i] = new Vector3(routeList[i].X, routeList[i].Y, length);
                }
                for (int i = 0; i < Trail.Length; i++)
                {
                    Trail[i] = new Vector3(Trail[i].X, Trail[i].Y, Trail[i].Z / length);
                    routeList[i] = World(routeList[i]);
                }
                TrailRows = new int[28][];
                for (int row = 0; row < 28; row++)
                {
                    float y = row * 8.0f - 112.0f;
                    var indices = new List<int>();
                    for (int i = 1; i < Trail.Length; i++)
                    {
                        if (Trail[i].Y >= y - 10.0f && Trail[i - 1].Y <= y + 18.0f)
                            indices.Add(i);
                    }
                    TrailRows[row] = indices.ToArray();
                }
            }
            else
            {
                int end = KindIndex == 3 ? 0 : 90; // mesa ends at 0
                for (int y = -90; y <= end; y += 3)
                    routeList.Add(World(new Vector2(Channel(y), y)));
            }
            Route = routeList.ToArray();
            Anchors = new[] { Route[0], Route[^1] };
        }

        public Vector2 TrailSample(Vector2 p)
        {
            int row = (int)MathF.Floor((p.Y + 112.0f) / 8.0f);
            if (row < 0 || row >= TrailRows.Length)
                return new Vector2(10.0f, 0.0f);
            float best = 100.0f;
            float grade = 0.0f;
            foreach (int i in TrailRows[row])
            {
                var a = Trail[i - 1];
                var b = Trail[i];
                var ab = new Vector2(b.X - a.X, b.Y - a.Y);
                var ap = p - new Vector2(a.X, a.Y);
                float t = Math.Clamp(ap.Dot(ab) / ab.LengthSquared(), 0.0f, 1.0f);
                float dist = (ap - t * ab).LengthSquared();
                if (dist < best)
                {
                    best = dist;
                    grade = Mathf.Lerp(a.Z, b.Z, t);
                }
            }
            return new Vector2(MathF.Sqrt(best), grade);
        }

        public float RouteDistance(Vector2 p)
        {
            if (KindIndex == 1) return float.PositiveInfinity;
            if (KindIndex == 2) return TrailSample(p).X;
            if (KindIndex == 3 && p.Y > 0.0f) return p.DistanceTo(new Vector2(Channel(0), 0));
            return MathF.Abs(p.X - Channel(p.Y));
        }
    }

    private readonly Dictionary<Vector2I, Site> _cache = new();
    private readonly Queue<Vector2I> _cacheOrder = new();
    private Vector2I _lastCell = new(int.MaxValue, int.MaxValue);
    private Site _last;

    public void Clear()
    {
        _cache.Clear();
        _cacheOrder.Clear();
        _lastCell = new Vector2I(int.MaxValue, int.MaxValue);
        _last = null;
    }

    public Site At(int seedValue, MacroHydrology hydro, Func<Vector2, float> drainageSampler, Vector2 pos)
    {
        float minDist = MinOriginDist - Radius;
        if (pos.LengthSquared() < minDist * minDist)
            return null;
        var cell = new Vector2I((int)MathF.Floor(pos.X / Cell), (int)MathF.Floor(pos.Y / Cell));
        if (cell != _lastCell)
        {
            _last = GetSite(seedValue, hydro, drainageSampler, cell);
            _lastCell = cell;
        }
        if (_last != null && _last.Center.DistanceSquaredTo(pos) < Radius * Radius)
            return _last;
        return null;
    }

    public Site GetSite(int seedValue, MacroHydrology hydro, Func<Vector2, float> drainageSampler, Vector2I cell)
    {
        if (_cache.TryGetValue(cell, out var cached))
            return cached;
        if (_cache.Count >= CacheSize && _cacheOrder.Count > 0)
        {
            var oldest = _cacheOrder.Dequeue();
            _cache.Remove(oldest);
        }
        var site = Plan(seedValue, hydro, drainageSampler, cell);
        _cache[cell] = site;
        _cacheOrder.Enqueue(cell);
        return site;
    }

    private static Site Plan(int seedValue, MacroHydrology hydro, Func<Vector2, float> drainageSampler, Vector2I cell)
    {
        var rng = new RandomNumberGenerator { Seed = (ulong)GD.Hash(new Vector3I(cell.X, cell.Y, seedValue)) };
        int kindIdx = rng.RandiRange(0, Kinds.Length - 1);
        var place = new Site
        {
            KindIndex = kindIdx,
            Kind = Kinds[kindIdx],
            Phase = rng.RandfRange(0.0f, Mathf.Tau),
            Relief = rng.RandfRange(23.0f, 31.0f),
            Stretch = rng.RandfRange(0.86f, 1.14f),
        };
        float best = 0.0f;
        for (int i = 0; i < 5; i++)
        {
            var center = (new Vector2(cell.X + 0.5f, cell.Y + 0.5f)) * Cell + new Vector2(rng.RandfRange(-65f, 65f), rng.RandfRange(-65f, 65f));
            if (center.Length() < MinOriginDist) continue;
            var axis = Vector2.FromAngle(rng.RandfRange(0.0f, Mathf.Tau));
            var across = axis.Orthogonal() * 43.0f;
            float support = drainageSampler(center) * 0.5f + 0.25f * (drainageSampler(center - across) + drainageSampler(center + across));
            if (support < 7.0f || support <= best) continue;
            if (!IsDry(hydro, center, 26.0f)) continue;
            best = support;
            place.Center = center;
            place.Axis = axis;
        }
        if (best == 0.0f)
        {
            for (int i = 0; i < 7; i++)
            {
                var center = (new Vector2(cell.X + 0.5f, cell.Y + 0.5f)) * Cell + new Vector2(rng.RandfRange(-68f, 68f), rng.RandfRange(-68f, 68f));
                if (center.Length() < MinOriginDist) continue;
                var axis = Vector2.FromAngle(rng.RandfRange(0.0f, Mathf.Tau));
                var across = axis.Orthogonal() * 43.0f;
                float support = drainageSampler(center) * 0.5f + 0.25f * (drainageSampler(center - across) + drainageSampler(center + across));
                if (support < 4.2f || support <= best) continue;
                if (!IsDry(hydro, center, 14.0f)) continue;
                best = support;
                place.Center = center;
                place.Axis = axis;
            }
        }
        if (best == 0.0f) return null;
        place.Prepare();
        return place;
    }

    private static bool IsDry(MacroHydrology hydro, Vector2 center, float bankMargin)
    {
        var cell = new Vector2I((int)MathF.Floor(center.X / MacroHydrology.CoarseCellM), (int)MathF.Floor(center.Y / MacroHydrology.CoarseCellM));
        ReadOnlySpan<int> offsets = stackalloc int[] { -1, 1 };
        foreach (int dx in offsets)
        {
            foreach (int dy in offsets)
            {
                if (!ClearBucket(hydro.GetFlatSegmentsForChunk(cell + new Vector2I(dx, dy)), center, bankMargin))
                    return false;
            }
        }
        return true;
    }

    private static bool ClearBucket(float[] segs, Vector2 center, float bankMargin)
    {
        for (int i = 0; i < segs.Length; i += MacroHydrology.SegFlatStride)
        {
            var a = new Vector2(segs[i], segs[i + 1]);
            var b = a + new Vector2(segs[i + 2], segs[i + 3]);
            var closest = Geometry2D.GetClosestPointToSegment(center, a, b);
            float gap = center.DistanceTo(closest);
            if (gap < Radius + bankMargin + MathF.Max(segs[i + 7], segs[i + 8]))
                return false;
        }
        return true;
    }
}
