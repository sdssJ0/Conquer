using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Deterministic road network &amp; roadside settlement planner.
/// Ported from src/sim/road_network.gd.
/// </summary>
public sealed partial class RoadNetwork
{
    public const float Reach = 540.0f;
    public const float Detour = 96.0f;
    public const float Step = 12.0f;
    public const int Limit = 192;

    public sealed class Settlement
    {
        public Vector2 Center;
        public float Angle;
        public bool Village;
        public float Radius;
        public Vector2 Junction;
        public Vector2 Entry;
    }

    private readonly Dictionary<Vector4, Vector2[]> _paths = new();
    private readonly Queue<Vector4> _pathOrder = new();
    private readonly Dictionary<Vector2I, List<Vector2[]>> _regions = new();
    private readonly Queue<Vector2I> _regionOrder = new();
    private readonly Dictionary<Vector2, Settlement> _settlements = new();
    private readonly Queue<Vector2> _settlementOrder = new();

    private sealed partial class Search : AStarGrid2D
    {
        public WorldGen Gen;
        public Vector2 Start;
        public Vector2 Along;
        public Vector2 Across;
        public readonly List<Rect2> Walls = new();
        private readonly Dictionary<Vector2I, Vector3> _samples = new();

        public Vector2 Point(Vector2I k) => Start + Along * k.X + Across * k.Y;

        private Vector3 Sample(Vector2I k)
        {
            if (_samples.TryGetValue(k, out var cached)) return cached;
            var p = Point(k);
            var s = Gen.EvalRaw(p);
            float penalty = 0.28f * s.ForestWeight + 0.016f * MathF.Abs(k.Y);
            if (s.WaterDepth > 0.0f)
            {
                if (s.FordT > 0.6f && s.WaterDepth < 1.0f)
                    penalty += 2.0f;
                else if (IsNearBasinBridge(p))
                    penalty += 0.4f;
                else if (s.RiverHw <= 9.5f)
                    penalty += 14.0f; // Allows roads to bridge moderate rivers cleanly where needed
                else
                    penalty += 1000.0f;
            }
            else if (s.RiverDist - s.RiverHw < 4.0f)
                penalty += 0.8f;
            foreach (var wall in Walls)
                if (wall.HasPoint(p)) penalty += 1000.0f;
            var v = new Vector3(s.Height, penalty, s.WaterDepth);
            _samples[k] = v;
            return v;
        }

        public override float _ComputeCost(Vector2I a, Vector2I b)
        {
            var x = Sample(a);
            var y = Sample(b);
            float dist = Point(a).DistanceTo(Point(b));
            float grade = MathF.Abs(x.X - y.X) / dist;
            return dist * (1.0f + y.Y + 12.0f * grade * grade);
        }

        public override float _EstimateCost(Vector2I a, Vector2I b) =>
            Point(a).DistanceTo(Point(b)) * 1.12f;

        private bool IsNearBasinBridge(Vector2 p)
        {
            var hydro = Gen?.Hydrology;
            if (hydro == null) return false;
            var basin = hydro.GetOrBuildBasin(MacroHydrology.WorldToBasinCoord(p));
            if (basin == null) return false;
            for (int i = 0; i < basin.Bridges.Count; i++)
            {
                var b = basin.Bridges[i];
                var d = p - b.Center;
                if (MathF.Abs(d.Dot(b.Axis)) <= b.HalfLength + 2.0f && MathF.Abs(d.Dot(b.Normal)) <= b.HalfWidth + 1.5f)
                    return true;
            }
            return false;
        }

        private Vector2 Obstruction(Vector2[] line)
        {
            float prev = Gen.SampleFortressTerrain(line[0]).X;
            for (int i = 1; i < line.Length; i++)
            {
                var a = line[i - 1];
                var b = line[i];
                int n = Math.Max(1, (int)MathF.Ceiling(a.DistanceTo(b) / 2.0f));
                float ds = a.DistanceTo(b) / n;
                for (int j = 1; j <= n; j++)
                {
                    var p = a.Lerp(b, (float)j / n);
                    foreach (var wall in Walls)
                        if (wall.HasPoint(p)) return p;
                    var s = Gen.SampleFortressTerrain(p);
                    if (s.Y > 0.0f)
                    {
                        var raw = Gen.EvalRaw(p);
                        if (!(raw.FordT >= 0.6f && s.Y < 1.0f) && !IsNearBasinBridge(p) && raw.RiverHw > 9.5f)
                            return p;
                    }
                    else if (MathF.Abs(s.X - prev) > ds * 0.76f || (s.X > 5.0f && Gen.EvalRawSlope(p) > 0.79f))
                    {
                        return p;
                    }
                    prev = s.X;
                }
            }
            return Vector2.Inf;
        }

        private Vector2[] Curve(Vector2[] line, Vector2 entry, Vector2 exitDir)
        {
            var result = new List<Vector2>(line.Length * 4) { line[0] };
            float phase = Mathf.PosMod(Start.X * 0.17f + Start.Y * 0.31f, Mathf.Tau);
            var acrossDir = Across.Normalized();
            var lastPt = line[^1];
            for (int i = 1; i < line.Length; i++)
            {
                var a = line[i - 1];
                var b = line[i];
                var u = (b - line[Math.Max(i - 2, 0)]) * 0.5f;
                var v = (line[Math.Min(i + 1, line.Length - 1)] - a) * 0.5f;
                if (i == 1 && entry != Vector2.Zero) u = entry * a.DistanceTo(b);
                if (i == line.Length - 1 && exitDir != Vector2.Zero) v = -exitDir * a.DistanceTo(b);
                for (int k = 1; k < 5; k++)
                {
                    float t = k * 0.25f;
                    var p = a.Lerp(b, t * t * (3.0f - 2.0f * t)) + (u * (1.0f - t) - v * t) * t * (1.0f - t);
                    float distance = p.DistanceTo(Start);
                    float fade = Mathf.SmoothStep(0.0f, 26.0f, MathF.Min(distance, p.DistanceTo(lastPt)));
                    float bend = 3.6f * MathF.Sin(distance * 0.047f + phase) + 1.25f * MathF.Sin(distance * 0.091f - phase);
                    result.Add(p + acrossDir * (bend * fade));
                }
            }
            return result.ToArray();
        }

        public Vector2[] Solve(Vector2 a, Vector2 b, Vector2 entry, Vector2 exitDir)
        {
            Start = a;
            int count = Math.Max(1, (int)MathF.Round(a.DistanceTo(b) / Step));
            Along = (b - a) / count;
            Across = Along.Normalized().Orthogonal() * Step;
            var goal = new Vector2I(count, 0);
            Region = new Rect2I(-3, -8, count + 7, 17);
            DiagonalMode = DiagonalModeEnum.OnlyIfNoObstacles;
            Update();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var ids = GetIdPath(Vector2I.Zero, goal);
                if (ids.Count == 0) break;
                var line = new Vector2[ids.Count];
                for (int i = 0; i < ids.Count; i++) line[i] = Point(ids[i]);
                line[^1] = b;
                var old = new Vector2[line.Length];
                for (int pass = 0; pass < 3; pass++)
                {
                    Array.Copy(line, old, line.Length);
                    for (int i = 1; i < line.Length - 1; i++)
                        line[i] = old[i] * 0.5f + (old[i - 1] + old[i + 1]) * 0.25f;
                }
                var curved = Curve(line, entry, exitDir);
                if (Obstruction(curved) == Vector2.Inf) return curved;
                var hit = Obstruction(line);
                if (hit == Vector2.Inf) return line;
                float near = float.PositiveInfinity;
                int blocked = -1;
                for (int i = 1; i < ids.Count - 1; i++)
                {
                    float d = Point(ids[i]).DistanceSquaredTo(hit);
                    if (d < near) { near = d; blocked = i; }
                }
                if (blocked < 0) break;
                SetPointSolid(ids[blocked]);
            }
            return Array.Empty<Vector2>();
        }
    }

    public void Clear()
    {
        _paths.Clear(); _pathOrder.Clear();
        _regions.Clear(); _regionOrder.Clear();
        _settlements.Clear(); _settlementOrder.Clear();
    }

    private Vector2[] Connect(MacroWorldPlanner planner, Vector2 a, Vector2 b, Dictionary<Vector2, Vector2> directions)
    {
        var key = new Vector4(a.X, a.Y, b.X, b.Y);
        if (_paths.TryGetValue(key, out var cached)) return cached;
        var search = new Search { Gen = planner.WorldGen };
        foreach (var fort in planner.GetFortressSpecsTouching(new Rect2(a, Vector2.Zero).Expand(b), Detour + 120.0f))
        {
            if (fort.Layout != null)
                search.Walls.Add(fort.Layout.Bounds.Grow(1.0f));
            else
            {
                var size = new Vector2(fort.Width, fort.Height);
                search.Walls.Add(new Rect2(fort.Center - size * 0.5f, size));
            }
        }
        if (_paths.Count >= Limit && _pathOrder.Count > 0)
            _paths.Remove(_pathOrder.Dequeue());
        directions.TryGetValue(a, out var dirA);
        directions.TryGetValue(b, out var dirB);
        var solved = search.Solve(a, b, dirA, dirB);
        _paths[key] = solved;
        _pathOrder.Enqueue(key);
        return solved;
    }

    private (Dictionary<Vector2, Vector2> Nodes, List<Vector2[]> Routes, Dictionary<Vector2, Vector2> Directions) Collect(MacroWorldPlanner planner, Rect2 area)
    {
        var gen = planner.WorldGen;
        var nodes = new Dictionary<Vector2, Vector2>();
        if (area.HasPoint(Vector2.Zero)) nodes[Vector2.Zero] = Vector2.Zero;
        var routes = new List<Vector2[]>();
        var directions = new Dictionary<Vector2, Vector2>();

        foreach (var fort in planner.GetFortressSpecsTouching(area, 96.0f))
        {
            var road = fort.ApproachRoad;
            var gate = fort.Layout != null ? fort.Layout.Gates[0].Pos : road[0];
            var exitPoint = gate.MoveToward(road[^1], 17.0f);
            nodes[exitPoint] = fort.Center;
            directions[exitPoint] = gate.DirectionTo(exitPoint);
            routes.Add(new[] { gate, exitPoint });
        }

        int loX = (int)MathF.Floor(area.Position.X / LandformPlanner.Cell);
        int loY = (int)MathF.Floor(area.Position.Y / LandformPlanner.Cell);
        int hiX = (int)MathF.Floor(area.End.X / LandformPlanner.Cell);
        int hiY = (int)MathF.Floor(area.End.Y / LandformPlanner.Cell);
        for (int x = loX; x <= hiX; x++)
        {
            for (int y = loY; y <= hiY; y++)
            {
                var site = gen.Landforms.GetSite(gen.SeedValue, gen.Hydrology, gen.SampleDrainageHeight, new Vector2I(x, y));
                if (site == null || site.Route.Length == 0) continue;
                routes.Add(site.Route);
                nodes[site.Anchors[0]] = site.Center;
                directions[site.Anchors[0]] = site.Route[1].DirectionTo(site.Route[0]);
                if (site.KindIndex == 4 || site.KindIndex == 0 || site.KindIndex == 5) // pass, gorge, basin
                {
                    nodes[site.Anchors[1]] = site.Center;
                    directions[site.Anchors[1]] = site.Route[^2].DirectionTo(site.Route[^1]);
                }
            }
        }

        var bLo = MacroHydrology.WorldToBasinCoord(area.Position);
        var bHi = MacroHydrology.WorldToBasinCoord(area.End);
        for (int x = bLo.X; x <= bHi.X; x++)
        {
            for (int y = bLo.Y; y <= bHi.Y; y++)
            {
                var basin = gen.Hydrology.GetOrBuildBasin(new Vector2I(x, y));
                foreach (var ford in basin.FordCenters)
                {
                    if (area.HasPoint(ford))
                    {
                        var s = gen.EvalRaw(ford);
                        if (s.FordT > 0.65f && s.WaterDepth < 1.0f)
                            nodes[ford] = ford;
                    }
                }
                foreach (var br in basin.Bridges)
                {
                    if (area.HasPoint(br.Center))
                        nodes[br.Center] = br.Center;
                }
            }
        }
        return (nodes, routes, directions);
    }

    public List<Vector2[]> RoadsForChunk(MacroWorldPlanner planner, Rect2 rect)
    {
        var c = rect.GetCenter();
        var key = new Vector2I((int)MathF.Floor(c.X / 192.0f), (int)MathF.Floor(c.Y / 192.0f));
        if (_regions.TryGetValue(key, out var cached)) return cached;

        var zone = new Rect2(new Vector2(key.X * 192.0f, key.Y * 192.0f), Vector2.One * 192.0f);
        var zoneCenter = zone.GetCenter();
        var (nodes, routes, directions) = Collect(planner, zone.Grow(Reach + Detour + 48.0f));
        var points = new List<Vector2>(nodes.Keys);
        points.Sort((u, v) =>
        {
            int cx = u.X.CompareTo(v.X);
            return cx != 0 ? cx : u.Y.CompareTo(v.Y);
        });

        for (int i = 0; i < points.Count; i++)
        {
            var a = points[i];
            for (int j = i + 1; j < points.Count; j++)
            {
                var b = points[j];
                if (nodes[a] == nodes[b] || a.DistanceTo(b) > Reach) continue;
                var closest = Geometry2D.GetClosestPointToSegment(zoneCenter, a, b);
                if (closest.DistanceTo(zoneCenter) > 136.0f + Detour + 24.0f) continue;
                bool blocked = false;
                for (int k = 0; k < points.Count; k++)
                {
                    var pt = points[k];
                    if ((a - pt).Dot(b - pt) < 0.0f) { blocked = true; break; }
                }
                if (!blocked)
                {
                    var route = Connect(planner, a, b, directions);
                    if (route.Length > 0) routes.Add(route);
                }
            }
        }
        if (_regions.Count >= 48 && _regionOrder.Count > 0)
            _regions.Remove(_regionOrder.Dequeue());
        _regions[key] = routes;
        _regionOrder.Enqueue(key);
        return routes;
    }

    /// <summary>
    /// Scans all generated road polylines touching this chunk and produces a bridge wherever
    /// a road crosses a river so every river-meeting road has a seamless passable bridge.
    /// </summary>
    public List<TerrainField.BridgeDef> RoadBridgesForChunk(MacroWorldPlanner planner, Rect2 rect)
    {
        var result = new List<TerrainField.BridgeDef>();
        var gen = planner?.WorldGen;
        if (gen == null) return result;
        var routes = RoadsForChunk(planner, rect);
        if (routes == null || routes.Count == 0) return result;

        var scanArea = rect.Grow(20.0f);
        foreach (var line in routes)
        {
            if (line == null || line.Length < 2) continue;
            bool inWater = false;
            var enterPos = Vector2.Zero;
            var exitPos = Vector2.Zero;
            var centerSum = Vector2.Zero;
            var flowSum = Vector2.Zero;
            int wetCount = 0;
            float maxHw = 0.0f;
            float maxDepth = 0.0f;
            float maxSurf = 0.0f;
            float minSurf = float.PositiveInfinity;

            void FlushCrossing()
            {
                if (!inWater || wetCount == 0) return;
                var mid = centerSum / wetCount;
                inWater = false;
                wetCount = 0;
                if (!scanArea.HasPoint(mid)) return;

                // Dedup against bridges already emitted for this chunk
                for (int k = 0; k < result.Count; k++)
                    if (result[k].Center.DistanceSquaredTo(mid) < 42.0f * 42.0f) return;

                var roadSpan = exitPos - enterPos;
                float crossSpan = roadSpan.Length();
                float dropSlope = (maxSurf - minSurf) / MathF.Max(2.0f, crossSpan);
                // Stage 6 Tiered Bridge Calibration:
                // - Never bridge wide mirror-flat lakes (zero flow + wide span) or steep waterfalls (slope > 0.14)
                // - Skip heavy bridges over tiny shallow Tier 1 mountain creeks (hw < 1.70m, depth < 0.56m -> wade directly!)
                // - Support Tier 2~3 timber bridges and Tier 4~5 grand stone bridges up to 34m wide (hw <= 17.5m)!
                bool isLake = (flowSum.LengthSquared() < 0.02f && crossSpan > 20.0f) || maxHw > 17.8f;
                if (isLake || crossSpan > 46.0f || dropSlope > 0.14f) return;
                if (maxHw < 1.70f && maxDepth < 0.56f) return;
                var roadDir = crossSpan > 0.5f ? (roadSpan / crossSpan) : Vector2.Right;

                Vector2 axis;
                if (flowSum.LengthSquared() > 0.01f)
                {
                    var riverTan = flowSum.Normalized();
                    var perp = new Vector2(-riverTan.Y, riverTan.X);
                    if (perp.Dot(roadDir) < 0.0f) perp = -perp;
                    // Blend perpendicular-to-river with road direction so bridge aligns cleanly to both road & banks!
                    axis = (perp * 0.72f + roadDir * 0.28f).Normalized();
                }
                else
                {
                    axis = roadDir;
                }
                var normal = new Vector2(-axis.Y, axis.X);
                bool isStone = maxHw >= 4.2f;
                result.Add(new TerrainField.BridgeDef
                {
                    Center = mid,
                    HalfLength = Math.Clamp(MathF.Max(maxHw + 6.5f, crossSpan * 0.5f + 5.0f), 8.0f, 25.5f),
                    HalfWidth = isStone ? 5.2f : 4.2f,
                    Axis = axis,
                    Normal = normal,
                    DeckHeight = maxSurf + 0.62f,
                    IsStone = isStone,
                    IsRoadBridge = true,
                });
            }

            for (int i = 1; i < line.Length; i++)
            {
                var a = line[i - 1];
                var b = line[i];
                var segBox = new Rect2(a, Vector2.Zero).Expand(b);
                if (!scanArea.Grow(28.0f).Intersects(segBox))
                {
                    FlushCrossing();
                    continue;
                }
                float segLen = a.DistanceTo(b);
                int steps = Math.Max(1, (int)MathF.Ceiling(segLen / 2.0f));
                for (int s = 0; s <= steps; s++)
                {
                    if (i > 1 && s == 0) continue;
                    var p = a.Lerp(b, (float)s / steps);
                    var raw = gen.EvalRaw(p);
                    bool wet = raw.WaterDepth > 0.05f || (raw.RiverDist - raw.RiverHw) <= 0.25f;
                    if (wet)
                    {
                        if (!inWater)
                        {
                            inWater = true;
                            enterPos = p;
                            exitPos = p;
                            centerSum = Vector2.Zero;
                            flowSum = Vector2.Zero;
                            wetCount = 0;
                            maxHw = 0.0f;
                            maxDepth = 0.0f;
                            maxSurf = 0.0f;
                            minSurf = float.PositiveInfinity;
                        }
                        exitPos = p;
                        centerSum += p;
                        flowSum += raw.WaterFlow;
                        wetCount++;
                        if (raw.RiverHw > maxHw) maxHw = raw.RiverHw;
                        if (raw.WaterDepth > maxDepth) maxDepth = raw.WaterDepth;
                        if (raw.WaterSurfaceH > maxSurf) maxSurf = raw.WaterSurfaceH;
                        if (raw.WaterSurfaceH < minSurf) minSurf = raw.WaterSurfaceH;
                    }
                    else if (inWater)
                    {
                        FlushCrossing();
                    }
                }
            }
            FlushCrossing();
        }
        return result;
    }

    public List<Settlement> SettlementsForChunk(MacroWorldPlanner planner, Rect2 rect)
    {
        var routes = RoadsForChunk(planner, rect);
        var junctions = new Dictionary<Vector2, int>();
        var result = new List<Settlement>();
        var padded = rect.Grow(56.0f);
        foreach (var line in routes)
        {
            if (line.Length == 0) continue;
            var p0 = line[0];
            if (padded.HasPoint(p0) && p0.Length() > 32.0f)
                junctions[p0] = junctions.GetValueOrDefault(p0) + 1;
            var p1 = line[^1];
            if (padded.HasPoint(p1) && p1.Length() > 32.0f)
                junctions[p1] = junctions.GetValueOrDefault(p1) + 1;
        }
        var grown = rect.Grow(32.0f);
        foreach (var (p, deg) in junctions)
        {
            if (deg < 2) continue;
            if (!_settlements.TryGetValue(p, out var stop))
            {
                if (_settlements.Count >= Limit && _settlementOrder.Count > 0)
                    _settlements.Remove(_settlementOrder.Dequeue());
                stop = PlaceSettlement(planner, p, deg, routes);
                _settlements[p] = stop;
                _settlementOrder.Enqueue(p);
            }
            if (stop != null && grown.HasPoint(stop.Center))
                result.Add(stop);
        }
        return result;
    }

    private Settlement PlaceSettlement(MacroWorldPlanner planner, Vector2 junction, int degree, List<Vector2[]> routes)
    {
        var gen = planner.WorldGen;
        float phase = (GD.Hash(new Vector3I((int)MathF.Round(junction.X), (int)MathF.Round(junction.Y), gen.SeedValue)) % 1024) * Mathf.Tau / 1024.0f;
        var forts = planner.GetFortressSpecsTouching(new Rect2(junction, Vector2.Zero), 125.0f);
        bool waterside = gen.EvalRaw(junction).WaterDepth > 0.0f;

        ReadOnlySpan<bool> modes = stackalloc bool[] { true, false };
        foreach (bool village in modes)
        {
            if (village && (degree < 3 || waterside)) continue;
            float radius = village ? 10.5f : 6.5f;
            for (int i = 0; i < 36; i++)
            {
                float angle = phase + (i % 12) * Mathf.Tau / 12.0f;
                var axis = Vector2.FromAngle(angle);
                var center = junction + axis * (radius + 5.0f + MathF.Floor(i / 12.0f) * 9.0f);
                bool clear = true;
                foreach (var fort in forts)
                {
                    var bounds = fort.Layout != null
                        ? fort.Layout.Bounds
                        : new Rect2(fort.Center - new Vector2(fort.Width, fort.Height) * 0.5f, new Vector2(fort.Width, fort.Height));
                    if (bounds.Grow(radius + 7.0f).HasPoint(center)) { clear = false; break; }
                }
                if (!clear || center.Length() < radius + 22.0f) continue;
                var sample = gen.EvalRaw(center);
                if (sample.RiverDist - sample.RiverHw < radius + 2.0f || sample.ForestWeight > 0.56f) continue;
                for (int j = 0; j < 8; j++)
                {
                    var p = center + Vector2.FromAngle(j * Mathf.Tau / 8.0f) * radius;
                    var s = gen.SampleFortressTerrain(p);
                    if (s.Z < 1.5f || MathF.Abs(s.X - sample.Height) > radius * 0.19f || gen.EvalRawSlope(p) > 0.38f)
                    { clear = false; break; }
                }
                if (!clear) continue;

                float nearest = 29.0f;
                var entry = Vector2.Inf;
                foreach (var route in routes)
                {
                    for (int j = 1; j < route.Length; j++)
                    {
                        var q = Geometry2D.GetClosestPointToSegment(center, route[j - 1], route[j]);
                        float d = center.DistanceTo(q);
                        if (d < radius + 1.8f) { clear = false; break; }
                        if (d < nearest && gen.SampleFortressTerrain(q).Z > 1.0f) { entry = q; nearest = d; }
                    }
                    if (!clear) break;
                }
                if (!clear || !entry.IsFinite()) continue;
                for (int j = 1; j <= (int)MathF.Ceiling(nearest); j++)
                {
                    var q = center.MoveToward(entry, j);
                    if (gen.SampleFortressTerrain(q).Z < 0.6f || gen.EvalRawSlope(q) > 0.55f)
                    { clear = false; break; }
                }
                if (clear)
                {
                    return new Settlement
                    {
                        Center = center,
                        Angle = (center - entry).Angle(),
                        Village = village,
                        Radius = radius,
                        Junction = junction,
                        Entry = entry,
                    };
                }
            }
        }
        return null;
    }
}
