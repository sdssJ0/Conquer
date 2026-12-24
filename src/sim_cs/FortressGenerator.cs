using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Procedural terrain-conforming irregular fortress layout generator.
/// Ported from world/fortress_generator.gd.
/// </summary>
public sealed class FortressGenerator
{
    public const int Size = 64;
    public const float Step = 2.0f;
    public const int Half = 32;
    public const float Cliff = TerrainFieldCs.CliffGradient;

    public static readonly StringName Plains = new("plains_fortress");
    public static readonly StringName Ford = new("ford_bastion");
    public static readonly StringName Citadel = new("ridge_citadel");

    public sealed class SiteCandidate
    {
        public Vector2 Center;
        public float Height;
        public float Score;
        public StringName Kind;
        public Vector2 Ford;
        public Vector2 RiverTarget;
    }

    public sealed class WallSide
    {
        public Vector2 A;
        public Vector2 B;
        public Vector2 Mid;
        public Vector2 Dir;
        public Vector2 OutNormal;
        public Vector2 InNormal;
        public float Length;
        public float Width;
        public StringName Kind;
        public bool LadderViable;
    }

    public sealed class TowerSpec
    {
        public Vector2 Pos;
        public float Radius;
        public bool IsHeavy;
    }

    public sealed class GateSpec
    {
        public Vector2 Pos;
        public Vector2 OutNormal;
        public float Width;
        public Vector2 InnerPoint;
        public Vector2 OuterPoint;
        public int SegmentIndex;
    }

    public sealed class StairSpec
    {
        public Vector2 Pos;
        public float Angle;
        public Vector2 WallPoint;
        public Vector2 GroundPoint;
        public float HalfWidth;
        public int SegmentIndex;
    }

    public sealed class BuildingSpec
    {
        public Vector2 Pos;
        public float Angle;
        public int VariantIdx;
        public Vector2 Size;
        public bool HasChimney;
        public Vector2 SmokePos;
    }

    public sealed class FortressLayout
    {
        public Vector2I CellCoord;
        public StringName Archetype;
        public Vector2 Center;
        public float BaseHeight;
        public float BoundingRadius;
        public Rect2 Bounds;
        public Vector2[] WallPolygon = Array.Empty<Vector2>();
        public List<WallSide> WallSegments = new();
        public List<TowerSpec> Towers = new();
        public List<GateSpec> Gates = new();
        public List<StairSpec> Stairs = new();
        public List<BuildingSpec> Buildings = new();
        public Vector2 CourtyardCenter;
        public Vector2[] CourtyardPolygon = Array.Empty<Vector2>();
        public Vector2[] OuterStagingPoints = Array.Empty<Vector2>();
        public bool IsEmpty => WallSegments.Count == 0 && Buildings.Count == 0 && Towers.Count == 0;
    }

    private readonly WorldGen _terrain;

    public FortressGenerator(WorldGen source)
    {
        _terrain = source;
    }

    public SiteCandidate ScoreSite(Vector2 p)
    {
        var sample = _terrain.SampleFortressTerrain(p);
        if (sample.Y > 0.01f || sample.Z < 14.0f || _terrain.EvalRawSlope(p) >= Cliff * 0.55f)
            return null;
        var ford = Vector2.Inf;
        var riverTarget = Vector2.Inf;
        var referenceFlow = Vector2.Zero;
        float bend = 0.0f;
        int steep = 0;
        int gentle = 0;
        float low = sample.X;

        for (int k = 0; k < 12; k++)
        {
            var axis = Vector2.FromAngle(k * Mathf.Tau / 12.0f);
            var near = p + axis * 25.0f;
            var far = p + axis * 48.0f;
            var a = _terrain.SampleFortressTerrain(near);
            var b = _terrain.SampleFortressTerrain(far);
            low = MathF.Min(low, b.X);
            float slope = MathF.Max(_terrain.EvalRawSlope(near), _terrain.EvalRawSlope(far));
            if (slope >= Cliff * 0.72f) steep++;
            if (slope < Cliff * 0.45f && a.Z > 6.0f && b.Z > 6.0f) gentle++;

            for (int probeIndex = 0; probeIndex < 2; probeIndex++)
            {
                var site = probeIndex == 0 ? near : far;
                float depth = probeIndex == 0 ? a.Y : b.Y;
                if (depth <= 0.05f) continue;
                if (ford == Vector2.Inf && depth <= 0.55f) ford = site;
                var flow = _terrain.EvalRaw(site).WaterFlow;
                if (flow.LengthSquared() <= 0.001f) continue;
                flow = flow.Normalized();
                if (referenceFlow == Vector2.Zero)
                    referenceFlow = flow;
                else
                    bend = MathF.Max(bend, MathF.Abs(referenceFlow.AngleTo(flow)));
                if (riverTarget == Vector2.Inf || p.DistanceSquaredTo(site) < p.DistanceSquaredTo(riverTarget))
                    riverTarget = site;
            }
        }

        var kind = Plains;
        float score = gentle * 3.0f;
        if (sample.X >= 7.0f && sample.X - low > 3.5f && steep >= 3 && steep <= 7)
        {
            kind = Citadel;
            score = 33.0f + steep + MathF.Min(sample.X - low, 12.0f);
        }
        else if (ford != Vector2.Inf)
        {
            kind = Ford;
            score = 29.0f + gentle * 1.55f;
        }
        else if (bend >= 0.58f && gentle >= 5)
        {
            kind = Ford;
            score = 25.0f + gentle * 1.35f;
        }
        return new SiteCandidate
        {
            Center = p,
            Height = sample.X,
            Score = score,
            Kind = kind,
            Ford = ford,
            RiverTarget = ford != Vector2.Inf ? ford : riverTarget,
        };
    }

    public FortressLayout Build(SiteCandidate site, Vector2I cell, float jitter, bool starter = false)
    {
        var center = site.Center;
        var kind = site.Kind;
        float height = site.Height;
        var samples = new Vector3[Size * Size];
        float radius = kind == Citadel ? 44.0f : (kind == Ford ? 46.0f : Mathf.Lerp(42.0f, 50.0f, jitter));
        if (starter) radius = 27.0f;
        int extent = (int)MathF.Ceiling(radius * 1.08f / Step) + 2;
        for (int y = Half - extent; y <= Half + extent; y++)
            for (int x = Half - extent; x <= Half + extent; x++)
                samples[y * Size + x] = _terrain.SampleFortressTerrain(WorldPoint(x, y, center));

        var mask = new byte[Size * Size];
        float hLimit = _terrain.ForestDistribution.contour_step * (kind == Citadel ? 1.65f : 1.25f);
        int lobes = 6 + (int)(jitter * 2.99f);
        for (int y = Half - extent + 1; y < Half + extent; y++)
        {
            for (int x = Half - extent + 1; x < Half + extent; x++)
            {
                int i = y * Size + x;
                var point = WorldPoint(x, y, center) - center;
                float envelope = radius;
                if (kind == Plains)
                    envelope *= 1.0f + 0.08f * MathF.Cos(point.Angle() * lobes + jitter * Mathf.Tau);
                var s = samples[i];
                if (s.Z < 6.0f || s.Y > 0.01f || MathF.Abs(s.X - height) > hLimit || point.LengthSquared() > envelope * envelope)
                    continue;
                var grad = new Vector2(samples[i + 1].X - samples[i - 1].X, samples[i + Size].X - samples[i - Size].X) / (2.0f * Step);
                mask[i] = (byte)(grad.Length() < Cliff * 0.62f ? 1 : 0);
            }
        }
        mask = Connected(mask);
        var allowed = mask;
        const int kernel = 2;
        mask = Morph(Morph(mask, kernel, true), kernel, false);
        mask = Morph(Morph(mask, kernel, false), kernel, true);
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0 && (samples[i].Z < 6.0f || samples[i].Y > 0.01f))
                mask[i] = 0;
        }
        mask = Connected(mask);
        var poly = Regularize(Outline(mask, center), center, allowed, samples);
        if (poly.Length < 4 || Area(poly) < 1100.0f || !Geometry2D.IsPointInPolygon(center, poly))
            return null;
        for (int i = 0; i < poly.Length; i++)
        {
            if (!SafeEdge(poly[i], poly[(i + 1) % poly.Length], center, allowed, samples))
                return null;
        }
        for (int y = Half - extent + 1; y < Half + extent; y++)
        {
            for (int x = Half - extent + 1; x < Half + extent; x++)
            {
                int i = y * Size + x;
                if (mask[i] == 0 && Geometry2D.IsPointInPolygon(WorldPoint(x, y, center), poly))
                {
                    var s = samples[i];
                    var g = new Vector2(samples[i + 1].X - samples[i - 1].X, samples[i + Size].X - samples[i - Size].X) / (2.0f * Step);
                    if (s.Z < 5.5f || s.Y > 0.01f || g.Length() >= Cliff * 0.72f)
                        return null;
                }
            }
        }
        var gateTarget = kind == Ford ? (site.RiverTarget != Vector2.Zero ? site.RiverTarget : site.Ford) : Vector2.Inf;
        return Assemble(poly, center, cell, height, kind, gateTarget, jitter, starter);
    }

    private static Vector2 WorldPoint(int x, int y, Vector2 center) =>
        center + new Vector2(x - Half, y - Half) * Step;

    private static byte[] Connected(byte[] source)
    {
        var result = new byte[source.Length];
        int seed = Half * Size + Half;
        if (source[seed] == 0) return result;
        var queue = new int[source.Length];
        int head = 0, tail = 0;
        queue[tail++] = seed;
        result[seed] = 1;
        while (head < tail)
        {
            int i = queue[head++];
            int n0 = i + 1; if (source[n0] != 0 && result[n0] == 0) { result[n0] = 1; queue[tail++] = n0; }
            int n1 = i - 1; if (source[n1] != 0 && result[n1] == 0) { result[n1] = 1; queue[tail++] = n1; }
            int n2 = i + Size; if (source[n2] != 0 && result[n2] == 0) { result[n2] = 1; queue[tail++] = n2; }
            int n3 = i - Size; if (source[n3] != 0 && result[n3] == 0) { result[n3] = 1; queue[tail++] = n3; }
        }
        return result;
    }

    private static byte[] Morph(byte[] source, int radius, bool dilate)
    {
        var input = source;
        ReadOnlySpan<int> strides = stackalloc int[] { 1, Size };
        foreach (int stride in strides)
        {
            var output = new byte[Size * Size];
            for (int y = radius; y < Size - radius; y++)
            {
                for (int x = radius; x < Size - radius; x++)
                {
                    int i = y * Size + x;
                    bool val = !dilate;
                    for (int offset = -radius; offset <= radius; offset++)
                    {
                        if ((input[i + offset * stride] != 0) == dilate)
                        {
                            val = dilate;
                            break;
                        }
                    }
                    output[i] = (byte)(val ? 1 : 0);
                }
            }
            input = output;
        }
        return input;
    }

    private static float Area(IReadOnlyList<Vector2> poly)
    {
        if (poly.Count == 0) return 0.0f;
        float a = 0.0f;
        var p0 = poly[0];
        for (int i = 0; i < poly.Count; i++)
            a += (poly[i] - p0).Cross(poly[(i + 1) % poly.Count] - p0);
        return a * 0.5f;
    }

    private static List<Vector2> Outline(byte[] mask, Vector2 center)
    {
        var bitmap = new Bitmap();
        bitmap.Create(new Vector2I(Size, Size));
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                bitmap.SetBit(x, y, mask[y * Size + x] != 0);
        var best = Array.Empty<Vector2>();
        foreach (var contour in bitmap.OpaqueToPolygons(new Rect2I(0, 0, Size, Size), 1.6f))
        {
            if (MathF.Abs(Area(contour)) > MathF.Abs(Area(best)))
                best = contour;
        }
        var list = new List<Vector2>(best);
        if (Area(list) < 0.0f) list.Reverse();
        var shift = Vector2.One * (Half + 0.5f);
        for (int i = 0; i < list.Count; i++)
            list[i] = center + (list[i] - shift) * Step;
        return list;
    }

    private static Vector2[] Regularize(List<Vector2> poly, Vector2 center, byte[] allowed, Vector3[] samples)
    {
        for (int roundIndex = 0; roundIndex < 3; roundIndex++)
        {
            int i = 0;
            while (i < poly.Count && poly.Count > 4)
            {
                int j = (i + 1) % poly.Count;
                var a = poly[i];
                var b = poly[j];
                if (a.DistanceTo(b) < 10.5f)
                {
                    var mid = a.Lerp(b, 0.5f);
                    var prev = poly[Mathf.PosMod(i - 1, poly.Count)];
                    var after = poly[(j + 1) % poly.Count];
                    if (SafeEdge(prev, mid, center, allowed, samples) && SafeEdge(mid, after, center, allowed, samples))
                    {
                        poly[i] = mid;
                        poly.RemoveAt(j);
                        continue;
                    }
                }
                i++;
            }
            if (roundIndex == 0)
            {
                for (int k = 0; k < poly.Count; k++)
                {
                    var prev = poly[Mathf.PosMod(k - 1, poly.Count)];
                    var next = poly[(k + 1) % poly.Count];
                    var point = poly[k];
                    if (MathF.Abs((prev - point).AngleTo(next - point)) < Mathf.DegToRad(85.0f))
                    {
                        var nudged = point.MoveToward((prev + next) * 0.5f, 2.6f);
                        if (SafeEdge(prev, nudged, center, allowed, samples) && SafeEdge(nudged, next, center, allowed, samples))
                            poly[k] = nudged;
                    }
                }
            }
        }
        var result = new List<Vector2>();
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            int count = Math.Max(1, (int)MathF.Ceiling(a.DistanceTo(b) / 22.0f));
            for (int j = 0; j < count; j++)
                result.Add(a.Lerp(b, (float)j / count));
        }
        var arr = result.ToArray();
        return Geometry2D.TriangulatePolygon(arr).Length > 0 ? arr : Array.Empty<Vector2>();
    }

    private static bool SafeEdge(Vector2 a, Vector2 b, Vector2 center, byte[] allowed, Vector3[] samples)
    {
        int steps = Math.Max(1, (int)MathF.Ceiling(a.DistanceTo(b) / Step));
        for (int j = 0; j <= steps; j++)
        {
            var p = (a.Lerp(b, (float)j / steps) - center) / Step + Vector2.One * Half;
            int x = Math.Clamp((int)MathF.Round(p.X), 1, Size - 2);
            int y = Math.Clamp((int)MathF.Round(p.Y), 1, Size - 2);
            int i = y * Size + x;
            if (allowed[i] != 0) continue;
            var v = samples[i];
            var g = new Vector2(samples[i + 1].X - samples[i - 1].X, samples[i + Size].X - samples[i - Size].X) / (2.0f * Step);
            if (v.Z < 5.5f || v.Y > 0.01f || g.Length() >= Cliff * 0.78f)
                return false;
        }
        return true;
    }

    public static Vector2 EdgeOutwardNormal(Vector2 a, Vector2 b, Vector2[] polygon)
    {
        var tangent = (b - a).Normalized();
        var candidate = new Vector2(tangent.Y, -tangent.X);
        var mid = (a + b) * 0.5f;
        ReadOnlySpan<float> dists = stackalloc float[] { 0.25f, 0.10f, 0.025f };
        foreach (float distance in dists)
        {
            bool plusInside = Geometry2D.IsPointInPolygon(mid + candidate * distance, polygon);
            bool minusInside = Geometry2D.IsPointInPolygon(mid - candidate * distance, polygon);
            if (plusInside != minusInside)
                return plusInside ? -candidate : candidate;
        }
        return Vector2.Zero;
    }

    private FortressLayout Assemble(Vector2[] poly, Vector2 center, Vector2I cell, float height,
        StringName kind, Vector2 ford, float jitter, bool starter)
    {
        var sides = new List<WallSide>(poly.Length);
        float perimeter = 0.0f;
        float ladderLength = 0.0f;
        var options = new List<(int Edge, float Score)>();
        var bounds = new Rect2(center, Vector2.Zero);
        float radius = 0.0f;
        ReadOnlySpan<float> parapetDists = stackalloc float[] { 4.0f, 10.0f, 18.0f };

        for (int i = 0; i < poly.Length; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Length];
            var delta = b - a;
            var tangent = delta.Normalized();
            var normal = EdgeOutwardNormal(a, b, poly);
            if (normal.IsZeroApprox()) return null;
            var mid = (a + b) * 0.5f;
            float span = delta.Length();
            bounds = bounds.Expand(a);
            radius = MathF.Max(radius, center.DistanceTo(a));
            bool parapet = false;
            foreach (float d in parapetDists)
            {
                var p = mid + normal * d;
                if (_terrain.SampleFortressTerrain(p).Z < 4.5f || _terrain.EvalRawSlope(p) >= Cliff * 0.72f)
                {
                    parapet = true;
                    break;
                }
            }
            var side = new WallSide
            {
                A = a, B = b, Mid = mid, Dir = tangent,
                OutNormal = normal, InNormal = -normal,
                Length = span, Width = parapet ? 2.5f : 4.2f,
                Kind = parapet ? new StringName("CLIFF_PARAPET") : new StringName("MAIN_WALL"),
                LadderViable = !parapet,
            };
            sides.Add(side);
            perimeter += span;
            if (!parapet)
            {
                ladderLength += span;
                if (span >= 13.0f)
                {
                    float quality = GateScore(mid, normal);
                    if (quality > float.NegativeInfinity)
                    {
                        if (ford != Vector2.Inf)
                            quality += 1.4f * normal.Dot((ford - mid).Normalized());
                        options.Add((i, quality));
                    }
                }
            }
        }
        if (options.Count == 0 || ladderLength < perimeter * 0.25f) return null;
        options.Sort((a, b) => b.Score.CompareTo(a.Score));

        var gates = new List<GateSpec>();
        var staging = new List<Vector2>();
        int target = (kind == Citadel || starter) ? 1 : (kind == Ford ? 1 + (jitter > 0.40f ? 1 : 0) : 2 + (jitter > 0.58f ? 1 : 0));
        foreach (var cand in options)
        {
            var side = sides[cand.Edge];
            var normal = side.OutNormal;
            var mid = side.Mid;
            bool separated = true;
            foreach (var gate in gates)
            {
                if (MathF.Abs((mid - center).AngleTo(gate.Pos - center)) < Mathf.DegToRad(85.0f))
                    separated = false;
            }
            if (!separated) continue;
            var inner = mid + side.InNormal * 8.0f;
            if (!Geometry2D.IsPointInPolygon(inner, poly)) continue;
            var outer = mid + normal * 26.0f;
            gates.Add(new GateSpec
            {
                Pos = mid, OutNormal = normal, Width = 6.0f,
                InnerPoint = inner, OuterPoint = outer, SegmentIndex = cand.Edge,
            });
            staging.Add(outer);
            side.Kind = new StringName("GATE_EDGE");
            side.LadderViable = false;
            ladderLength -= side.Length;
            if (gates.Count == target) break;
        }
        int minGates = (kind == Plains && !starter) ? 2 : 1;
        if (gates.Count < minGates || ladderLength < perimeter * 0.25f) return null;

        var towers = new List<TowerSpec>(sides.Count);
        var stairs = new List<StairSpec>();
        var mainWallName = new StringName("MAIN_WALL");
        var parapetName = new StringName("CLIFF_PARAPET");
        for (int i = 0; i < sides.Count; i++)
        {
            var side = sides[i];
            var prev = sides[Mathf.PosMod(i - 1, sides.Count)];
            float turn = MathF.Abs(prev.Dir.AngleTo(side.Dir));
            bool heavy = turn > 1.12f || (side.Kind == parapetName) != (prev.Kind == parapetName);
            towers.Add(new TowerSpec { Pos = side.A, Radius = 0.74f * MathF.Max(side.Width, prev.Width), IsHeavy = heavy });
            if (side.Kind != mainWallName || side.Length < 10.0f || (i % 3 != 0 && stairs.Count > 0)) continue;
            var step = PlaceStair(side, poly, gates);
            if (step != null)
            {
                step.SegmentIndex = i;
                stairs.Add(step);
            }
        }
        if (stairs.Count == 0) return null;
        var courtyard = CourtyardPolygon(poly, center, radius);
        if (courtyard.Length == 0) return null;
        var buildings = PlaceBuildings(poly, courtyard, sides, gates, stairs, jitter, starter);
        if (buildings.Count < 3 && !starter) return null;

        return new FortressLayout
        {
            CellCoord = cell,
            Archetype = kind,
            Center = center,
            BaseHeight = height,
            BoundingRadius = radius,
            Bounds = bounds,
            WallPolygon = poly,
            WallSegments = sides,
            Towers = towers,
            Gates = gates,
            Stairs = stairs,
            Buildings = buildings,
            CourtyardCenter = center,
            CourtyardPolygon = courtyard,
            OuterStagingPoints = staging.ToArray(),
        };
    }

    private static StairSpec PlaceStair(WallSide side, Vector2[] polygon, List<GateSpec> gates)
    {
        var inward = side.InNormal;
        var tangent = side.Dir;
        float halfWall = side.Width * 0.5f;
        const float halfStairWidth = 2.2f;
        ReadOnlySpan<float> shifts = stackalloc float[] { 0.0f, -0.20f, 0.20f };
        foreach (float shift in shifts)
        {
            var anchor = side.Mid + tangent * (side.Length * shift);
            var wall = anchor + inward * (halfWall - 0.85f);
            var ground = anchor + inward * (halfWall + 6.6f);
            if (!ClearOfGates(wall, gates, 8.0f) || !ClearOfGates(ground, gates, 8.0f)) continue;
            Vector2[] footprint =
            {
                wall - tangent * halfStairWidth,
                wall + tangent * halfStairWidth,
                ground + tangent * halfStairWidth,
                ground - tangent * halfStairWidth,
            };
            if (Geometry2D.ClipPolygons(footprint, polygon).Count == 0)
            {
                return new StairSpec
                {
                    Pos = ground.Lerp(wall, 0.5f),
                    Angle = (-inward).Angle(),
                    WallPoint = wall,
                    GroundPoint = ground,
                    HalfWidth = halfStairWidth,
                };
            }
        }
        return null;
    }

    private float GateScore(Vector2 mid, Vector2 normal)
    {
        float worst = 0.0f;
        ReadOnlySpan<float> angles = stackalloc float[] { -0.384f, 0.0f, 0.384f };
        ReadOnlySpan<float> dists = stackalloc float[] { 4f, 8f, 12f, 16f, 21f, 26f, 31f, 36f };
        foreach (float t in angles)
        {
            var dir = normal.Rotated(t);
            foreach (float dist in dists)
            {
                var p = mid + dir * dist;
                var s = _terrain.SampleFortressTerrain(p);
                float slope = _terrain.EvalRawSlope(p);
                if (s.Y > 0.05f || s.Z < 2.0f || slope >= Cliff * 0.65f)
                    return float.NegativeInfinity;
                worst = MathF.Max(worst, slope);
            }
        }
        return 1.0f - worst;
    }

    private static bool ClearOfGates(Vector2 p, List<GateSpec> gates, float spacing)
    {
        float sq = spacing * spacing;
        foreach (var g in gates)
            if (p.DistanceSquaredTo(g.Pos) < sq) return false;
        return true;
    }

    private static bool ClearOfStairs(Vector2 p, List<StairSpec> stairs, float spacing)
    {
        float sq = spacing * spacing;
        foreach (var s in stairs)
            if (p.DistanceSquaredTo(s.Pos) < sq) return false;
        return true;
    }

    private static Vector2[] CourtyardPolygon(Vector2[] poly, Vector2 center, float radius)
    {
        float totalArea = Area(poly);
        float reserved = totalArea * 0.655f;
        float lo = 0.0f;
        float hi = radius;
        var best = poly;
        for (int i = 0; i < 9; i++)
        {
            float middle = (lo + hi) * 0.5f;
            Vector2[] valid = Array.Empty<Vector2>();
            foreach (var inset in Geometry2D.OffsetPolygon(poly, -middle))
            {
                if (MathF.Abs(Area(inset)) >= reserved && Geometry2D.IsPointInPolygon(center, inset))
                {
                    valid = inset;
                    break;
                }
            }
            if (valid.Length == 0) hi = middle;
            else { lo = middle; best = valid; }
        }
        return MathF.Abs(Area(best)) <= totalArea * 0.75f ? best : Array.Empty<Vector2>();
    }

    private static List<BuildingSpec> PlaceBuildings(Vector2[] poly, Vector2[] courtyard, List<WallSide> sides,
        List<GateSpec> gates, List<StairSpec> stairs, float jitter, bool starter)
    {
        var outList = new List<BuildingSpec>();
        if (Geometry2D.OffsetPolygon(poly, -8.5f).Count == 0) return outList;
        int target = 3 + (int)(jitter * 3.99f);
        Vector2[] sizes = { new(8.6f, 4.3f), new(5.3f, 5.3f), new(7.7f, 6.4f), new(6.8f, 4.2f) };
        float[] scales = starter ? new[] { 0.67f, 0.53f } : new[] { 0.84f, 0.70f, 0.56f };
        var gateEdgeName = new StringName("GATE_EDGE");
        foreach (float scale in scales)
        {
            for (int shift = 0; shift < sides.Count; shift++)
            {
                int i = Mathf.PosMod(shift + (int)(jitter * sides.Count), sides.Count);
                var edge = sides[i];
                if (edge.Kind == gateEdgeName || edge.Length < 7.5f) continue;
                int variant = outList.Count == 0 ? 3 : Mathf.PosMod(i + (int)(jitter * 19.0f), 4);
                var b = FitBuilding(poly, courtyard, edge, variant, sizes[variant] * scale, gates, stairs, outList);
                if (b != null) outList.Add(b);
                if (outList.Count == target) return outList;
            }
        }
        return outList;
    }

    private static BuildingSpec FitBuilding(Vector2[] poly, Vector2[] courtyard, WallSide edge,
        int variant, Vector2 size, List<GateSpec> gates, List<StairSpec> stairs, List<BuildingSpec> placed)
    {
        float angle = edge.Dir.Angle();
        float depth = edge.Width * 0.5f + 0.25f + size.Y * 0.5f;
        ReadOnlySpan<float> offsets = stackalloc float[] { 0.0f, -0.28f, 0.28f };
        foreach (float offset in offsets)
        {
            var p = edge.Mid + edge.Dir * (edge.Length * offset) + edge.InNormal * depth;
            if (!ClearOfGates(p, gates, 9.0f) || !ClearOfStairs(p, stairs, 6.0f)) continue;
            bool separated = true;
            foreach (var b in placed)
            {
                float minDist = (size.Length() + b.Size.Length()) * 0.5f + 3.0f;
                if (p.DistanceSquaredTo(b.Pos) < minDist * minDist) { separated = false; break; }
            }
            if (!separated) continue;
            Vector2[] footprint =
            {
                p + (new Vector2(-1, -1) * size * 0.5f).Rotated(angle),
                p + (new Vector2(1, -1) * size * 0.5f).Rotated(angle),
                p + (new Vector2(1, 1) * size * 0.5f).Rotated(angle),
                p + (new Vector2(-1, 1) * size * 0.5f).Rotated(angle),
            };
            if (Geometry2D.IntersectPolygons(footprint, courtyard).Count == 0 && Geometry2D.ClipPolygons(footprint, poly).Count == 0)
            {
                return new BuildingSpec
                {
                    Pos = p, Angle = angle, VariantIdx = variant, Size = size,
                    HasChimney = variant == 3,
                    SmokePos = p + (size * new Vector2(-0.28f, -0.25f)).Rotated(angle),
                };
            }
        }
        return null;
    }

    /// <summary>
    /// Builds a complete modern FortressLayout (polygonal curtain walls, modular round towers,
    /// wide gatehouse, stone stairs, and courtyard buildings) for fixed scenarios &amp; tutorials
    /// so fixed maps share the exact same architecture and FortressKit visuals as Infinite World.
    /// </summary>
    public static FortressLayout BuildFixedScenarioLayout(
        Vector2 center,
        float widthM = 40.0f,
        float heightM = 34.0f,
        float baseElevation = 3.0f,
        StringName gateSide = null,
        int seed = 101)
    {
        gateSide ??= new StringName("west");
        string gs = gateSide.ToString();
        float hw = MathF.Max(14.0f, widthM * 0.5f);
        float hh = MathF.Max(13.0f, heightM * 0.5f);
        float chamferX = MathF.Min(5.2f, hw * 0.28f);
        float chamferY = MathF.Min(5.0f, hh * 0.30f);

        Vector2[] poly =
        {
            center + new Vector2(-hw + chamferX, -hh),         // 0: NW-top
            center + new Vector2(hw - chamferX, -hh),          // 1: NE-top
            center + new Vector2(hw, -hh + chamferY),          // 2: NE-side
            center + new Vector2(hw, hh - chamferY),           // 3: SE-side
            center + new Vector2(hw - chamferX, hh),           // 4: SE-bot
            center + new Vector2(-hw + chamferX, hh),          // 5: SW-bot
            center + new Vector2(-hw, hh - chamferY),          // 6: SW-side
            center + new Vector2(-hw, -hh + chamferY),         // 7: NW-side
        };
        int gateEdgeIdx = gs switch
        {
            "east" => 2,
            "north" => 0,
            "south" => 4,
            _ => 6,
        };

        var layout = new FortressLayout
        {
            CellCoord = Vector2I.Zero,
            Archetype = Plains,
            Center = center,
            BaseHeight = baseElevation,
            WallPolygon = poly,
            CourtyardCenter = center + (gs == "west" ? new Vector2(2.5f, 0.0f) : (gs == "east" ? new Vector2(-2.5f, 0.0f) : Vector2.Zero)),
        };

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        var courtyardPoly = new Vector2[poly.Length];
        for (int i = 0; i < poly.Length; i++)
        {
            var p = poly[i];
            minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X);
            minY = MathF.Min(minY, p.Y); maxY = MathF.Max(maxY, p.Y);
            courtyardPoly[i] = center + (p - center) * 0.78f;

            bool heavyCorner = i == gateEdgeIdx || i == (gateEdgeIdx + 1) % poly.Length;
            layout.Towers.Add(new TowerSpec
            {
                Pos = p,
                Radius = heavyCorner ? 3.4f : 2.8f,
                IsHeavy = heavyCorner,
            });
        }
        layout.CourtyardPolygon = courtyardPoly;
        layout.Bounds = new Rect2(minX - 4.0f, minY - 4.0f, (maxX - minX) + 8.0f, (maxY - minY) + 8.0f);
        layout.BoundingRadius = MathF.Sqrt(hw * hw + hh * hh) + 4.0f;

        var wallStd = new StringName("WALL");
        for (int i = 0; i < poly.Length; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Length];
            var diff = b - a;
            float len = diff.Length();
            var dir = diff / MathF.Max(0.001f, len);
            var mid = (a + b) * 0.5f;
            var outN = new Vector2(dir.Y, -dir.X);
            if (outN.Dot(mid - center) < 0.0f) outN = -outN;
            var inN = -outN;

            layout.WallSegments.Add(new WallSide
            {
                A = a,
                B = b,
                Mid = mid,
                Dir = dir,
                OutNormal = outN,
                InNormal = inN,
                Length = len,
                Width = 3.2f,
                Kind = wallStd,
                LadderViable = i != gateEdgeIdx && len >= 9.0f,
            });

            if (i == gateEdgeIdx)
            {
                float gateW = Math.Clamp(len * 0.42f, 6.2f, 7.6f);
                layout.Gates.Add(new GateSpec
                {
                    Pos = mid,
                    OutNormal = outN,
                    Width = gateW,
                    InnerPoint = mid + inN * 8.5f,
                    OuterPoint = mid + outN * 9.5f,
                    SegmentIndex = i,
                });
            }
        }

        int[] stairEdges = gs is "west" or "east" ? new[] { 0, 4 } : new[] { 2, 6 };
        foreach (int sIdx in stairEdges)
        {
            var edge = layout.WallSegments[sIdx];
            var wallPt = edge.Mid + edge.InNormal * 1.15f;
            var gndPt = edge.Mid + edge.InNormal * 7.6f;
            layout.Stairs.Add(new StairSpec
            {
                Pos = (wallPt + gndPt) * 0.5f,
                Angle = (wallPt - gndPt).Angle(),
                WallPoint = wallPt,
                GroundPoint = gndPt,
                HalfWidth = 2.1f,
                SegmentIndex = sIdx,
            });
        }

        Vector2 backDir = gs switch
        {
            "east" => Vector2.Left,
            "north" => Vector2.Down,
            "south" => Vector2.Up,
            _ => Vector2.Right,
        };
        var sideDir = new Vector2(-backDir.Y, backDir.X);
        layout.Buildings.Add(new BuildingSpec
        {
            Pos = center + backDir * (hw * 0.48f) - sideDir * (hh * 0.42f),
            Angle = backDir.Angle(),
            VariantIdx = 0,
            Size = new Vector2(5.6f, 3.8f),
        });
        layout.Buildings.Add(new BuildingSpec
        {
            Pos = center + backDir * (hw * 0.48f) + sideDir * (hh * 0.42f),
            Angle = backDir.Angle(),
            VariantIdx = 1,
            Size = new Vector2(4.6f, 4.4f),
        });
        layout.Buildings.Add(new BuildingSpec
        {
            Pos = center - backDir * (hw * 0.10f) - sideDir * (hh * 0.50f),
            Angle = sideDir.Angle(),
            VariantIdx = 2,
            Size = new Vector2(4.8f, 4.2f),
        });
        layout.Buildings.Add(new BuildingSpec
        {
            Pos = center - backDir * (hw * 0.10f) + sideDir * (hh * 0.50f),
            Angle = (-sideDir).Angle(),
            VariantIdx = 3,
            Size = new Vector2(4.8f, 3.6f),
        });

        return layout;
    }
}
