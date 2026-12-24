using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Deterministic macro-grid fortress placement planner for infinite worlds.
/// Ported from src/sim/macro_world_planner.gd.
/// </summary>
public partial class MacroWorldPlanner : RefCounted
{
    public const float MacroCellSize = 420.0f;
    public const float InnerMarginM = 75.0f;
    public const int CandidateGridN = 7;
    public const int MaxCachedSites = 256;
    public const float MinSpacingSq = 290.0f * 290.0f;
    public const int Attempts = 4;

    public static readonly StringName ArchetypeFordBastion = new("ford_bastion");
    public static readonly StringName ArchetypeRidgeCitadel = new("ridge_citadel");
    public static readonly StringName ArchetypePlainsFortress = new("plains_fortress");

    public sealed class FortressSpec
    {
        public bool HasFortress;
        public Vector2I MacroCell;
        public Vector2 Center;
        public float Rotation;
        public float Width;
        public float Height;
        public float WallHalfThickness;
        public float BaseElevation;
        public StringName GateSide;
        public float GateHp;
        public int Tier;
        public StringName Archetype;
        public string ArchetypeCn;
        public bool HasFord;
        public Vector2 FordPos;
        public int GarrisonInf;
        public int GarrisonArc;
        public int GarrisonCav;
        public Vector2[] ApproachRoad = Array.Empty<Vector2>();
        public FortressGenerator.FortressLayout Layout;
    }

    public readonly RoadNetwork Roads = new();
    public WorldGen WorldGen { get; private set; }
    private readonly Dictionary<Vector2I, FortressSpec> _cache = new();
    private readonly LinkedList<Vector2I> _cacheLru = new();
    private readonly Dictionary<Vector2I, LinkedListNode<Vector2I>> _cacheNodes = new();
    private readonly Dictionary<Vector2I, List<FortressGenerator.SiteCandidate>> _candidates = new();
    private readonly Queue<Vector2I> _candOrder = new();
    private readonly FortressGenerator _generator;
    public readonly HashSet<Vector2I> PendingCameraSites = new();

    public MacroWorldPlanner(WorldGen worldGen = null)
    {
        WorldGen = worldGen;
        _generator = new FortressGenerator(worldGen);
    }

    public void ClearCache()
    {
        Roads.Clear();
        PendingCameraSites.Clear();
        _cache.Clear();
        _cacheLru.Clear();
        _cacheNodes.Clear();
        _candidates.Clear();
        _candOrder.Clear();
    }

    public static Vector2I WorldToMacroCell(Vector2 pos) => new(
        (int)MathF.Floor((pos.X + MacroCellSize * 0.5f) / MacroCellSize),
        (int)MathF.Floor((pos.Y + MacroCellSize * 0.5f) / MacroCellSize));

    public static Vector2 MacroCellOrigin(Vector2I cell) => new(
        cell.X * MacroCellSize - MacroCellSize * 0.5f,
        cell.Y * MacroCellSize - MacroCellSize * 0.5f);

    public List<FortressSpec> GetNearbyFortressSpecs(Vector2 pos, int cellRadius = 1, bool cachedOnly = false)
    {
        var centerCell = WorldToMacroCell(pos);
        var outList = new List<FortressSpec>();
        for (int dy = -cellRadius; dy <= cellRadius; dy++)
        {
            for (int dx = -cellRadius; dx <= cellRadius; dx++)
            {
                var cell = centerCell + new Vector2I(dx, dy);
                if (cachedOnly && !_cache.ContainsKey(cell)) continue;
                var spec = GetCellFortressSpec(cell);
                if (spec.HasFortress) outList.Add(spec);
            }
        }
        return outList;
    }

    public static Rect2 PossibleSiteArea(Vector2I cell)
    {
        if (cell == new Vector2I(1, 0))
            return new Rect2(75.0f, -155.0f, 82.0f, 310.0f);
        return new Rect2(
            MacroCellOrigin(cell) + Vector2.One * InnerMarginM,
            Vector2.One * (MacroCellSize - 2.0f * InnerMarginM));
    }

    public List<FortressSpec> GetFortressSpecsTouching(Rect2 area, float reach, bool cachedOnly = false)
    {
        if (cachedOnly) PendingCameraSites.Clear();
        var outList = new List<FortressSpec>();
        var expanded = area.Grow(reach);
        var low = WorldToMacroCell(expanded.Position);
        var high = WorldToMacroCell(expanded.End);
        for (int y = low.Y; y <= high.Y; y++)
        {
            for (int x = low.X; x <= high.X; x++)
            {
                var cell = new Vector2I(x, y);
                if (cell == Vector2I.Zero || cell == new Vector2I(1, 0) || !PossibleSiteArea(cell).Intersects(expanded))
                    continue;
                if (cachedOnly && !_cache.ContainsKey(cell))
                {
                    PendingCameraSites.Add(cell);
                    continue;
                }
                var spec = GetCellFortressSpec(cell);
                if (spec.HasFortress) outList.Add(spec);
            }
        }
        var starterCell = new Vector2I(1, 0);
        if (PossibleSiteArea(starterCell).Intersects(expanded))
        {
            if (cachedOnly && !_cache.ContainsKey(starterCell))
            {
                PendingCameraSites.Add(starterCell);
                return outList;
            }
            var starter = GetCellFortressSpec(starterCell);
            if (starter.HasFortress) outList.Add(starter);
        }
        return outList;
    }

    public FortressSpec GetCellFortressSpec(Vector2I cell)
    {
        if (_cache.TryGetValue(cell, out var cached))
        {
            if (_cacheNodes.TryGetValue(cell, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddLast(node);
            }
            return cached;
        }

        FortressSpec spec;
        if (WorldGen == null || cell == Vector2I.Zero)
            spec = new FortressSpec { HasFortress = false, MacroCell = cell };
        else if (cell == new Vector2I(1, 0))
            spec = PlanStarterOutpost(cell);
        else
            spec = PlanOrdinaryCell(cell);

        AcceptSite(cell, spec);
        return spec;
    }

    public bool HasSite(Vector2I cell) => _cache.ContainsKey(cell);

    public void AcceptSite(Vector2I cell, FortressSpec spec)
    {
        if (_cache.ContainsKey(cell)) return;
        if (_cache.Count >= MaxCachedSites && _cacheLru.First != null)
        {
            var oldest = _cacheLru.First.Value;
            _cacheLru.RemoveFirst();
            _cacheNodes.Remove(oldest);
            _cache.Remove(oldest);
        }
        _cache[cell] = spec;
        _cacheNodes[cell] = _cacheLru.AddLast(cell);
    }

    private FortressSpec PlanStarterOutpost(Vector2I cell)
    {
        var bestPos = new Vector2(118.0f, 0.0f);
        float bestScore = float.NegativeInfinity;
        float bestH = 3.5f;
        var bestFord = Vector2.Zero;
        bool bestHasFord = false;

        ReadOnlySpan<float> spanLimits = stackalloc float[] { 3.8f, 5.4f };
        foreach (float spanLimit in spanLimits)
        {
            for (int iy = 0; iy < 13; iy++)
            {
                float py = Mathf.Lerp(-110.0f, 110.0f, iy / 12.0f);
                for (int ix = 0; ix < 9; ix++)
                {
                    float px = Mathf.Lerp(78.0f, 152.0f, ix / 8.0f);
                    var p = new Vector2(px, py);
                    float dOrig = p.Length();
                    if (dOrig < 88.0f || dOrig > 156.0f) continue;
                    var site = WorldGen.EvaluateFortressSite(p, 40.0f, 32.0f, 0.0f, spanLimit);
                    if (!site.Valid) continue;

                    float score = site.Score * 40.0f - MathF.Abs(dOrig - 122.0f) * 0.20f;
                    var fordInfo = ProbeNearbyFord(p);
                    if (fordInfo.Found) score += fordInfo.Bonus * 0.65f;
                    score += HashJitter(cell, ix * 13 + iy) * 2.0f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestPos = p;
                        bestH = site.BaseElevation;
                        bestHasFord = fordInfo.Found;
                        bestFord = fordInfo.Pos;
                    }
                }
            }
            if (bestScore > float.NegativeInfinity) break;
        }

        if (bestScore == float.NegativeInfinity)
        {
            for (int iy = 0; iy < CandidateGridN; iy++)
            {
                float py = Mathf.Lerp(-150.0f, 150.0f, (float)iy / (CandidateGridN - 1));
                for (int ix = 0; ix < CandidateGridN; ix++)
                {
                    float px = Mathf.Lerp(76.0f, 155.0f, (float)ix / (CandidateGridN - 1));
                    var p = new Vector2(px, py);
                    if (p.Length() < 80.0f) continue;
                    var site = WorldGen.EvaluateFortressSite(p, 40.0f, 32.0f, 0.0f);
                    if (!site.Valid) continue;
                    float score = site.Score * 40.0f - p.Length() * 0.15f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestPos = p;
                        bestH = site.BaseElevation;
                    }
                }
            }
        }

        if (bestScore == float.NegativeInfinity)
            return new FortressSpec { HasFortress = false, MacroCell = cell };

        var starterFord = bestHasFord ? bestFord : Vector2.Inf;
        var starterKind = bestHasFord ? FortressGenerator.Ford : FortressGenerator.Plains;
        var irregular = _generator.Build(new FortressGenerator.SiteCandidate
        {
            Center = bestPos, Height = bestH, Kind = starterKind, Ford = starterFord, RiverTarget = starterFord,
        }, cell, HashUnit(cell, 1), true);
        if (irregular != null)
            return AsSpec(irregular, starterFord, 1);
        return FinalizeFortressSpec(cell, bestPos, bestH, bestHasFord, bestFord, 1);
    }

    private FortressSpec PlanOrdinaryCell(Vector2I cell)
    {
        var starterArea = PossibleSiteArea(new Vector2I(1, 0)).Grow(290.0f);
        foreach (var candidate in RankedCandidates(cell))
        {
            var p = candidate.Center;
            if (starterArea.HasPoint(p))
            {
                var starter = GetCellFortressSpec(new Vector2I(1, 0));
                if (starter.HasFortress && p.DistanceSquaredTo(starter.Center) < MinSpacingSq)
                    continue;
            }
            if (!OwnsSite(cell, p)) continue;
            var layout = _generator.Build(candidate, cell, HashUnit(cell, 118));
            if (layout != null)
            {
                int tier = PickFortressTier(cell, p, layout.BoundingRadius);
                return AsSpec(layout, candidate.Ford, tier);
            }
        }
        return new FortressSpec { HasFortress = false, MacroCell = cell };
    }

    private int PickFortressTier(Vector2I cell, Vector2 pos, float boundingRadius)
    {
        float dist = pos.Length();
        float roll = HashUnit(cell, 317);
        // Physical castle footprint also nudges tier so larger fortresses carry larger garrisons
        float sizeBias = Math.Clamp((boundingRadius - 21.5f) * 0.04f, -0.18f, 0.18f);
        float score = roll + sizeBias;
        if (dist < 430.0f)
            return score < 0.48f ? 1 : (score < 0.88f ? 2 : 3);
        if (dist < 760.0f)
            return score < 0.24f ? 1 : (score < 0.68f ? 2 : 3);
        return score < 0.18f ? 1 : (score < 0.54f ? 2 : 3);
    }

    private List<FortressGenerator.SiteCandidate> RankedCandidates(Vector2I cell)
    {
        if (_candidates.TryGetValue(cell, out var cached)) return cached;
        var outList = new List<FortressGenerator.SiteCandidate>();
        if (cell != Vector2I.Zero && cell != new Vector2I(1, 0) && HashUnit(cell, 991) < 0.72f)
        {
            var origin = MacroCellOrigin(cell) + Vector2.One * InnerMarginM;
            float span = MacroCellSize - 2.0f * InnerMarginM;
            for (int i = 0; i < 24; i++)
            {
                var offset = new Vector2(
                    ((i % 6) + HashUnit(cell, i * 3 + 12)) / 6.0f,
                    (MathF.Floor(i / 6.0f) + HashUnit(cell, i * 3 + 13)) / 4.0f);
                var p = origin + offset * span;
                if (p.Length() < WorldGen.SpawnSafeRadius + 75.0f || WorldGen.LandformAt(p) != null) continue;
                var site = _generator.ScoreSite(p);
                if (site != null)
                {
                    site.Score += 2.0f * HashUnit(cell, i * 3 + 14);
                    outList.Add(site);
                }
            }
            outList.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (outList.Count > Attempts) outList.RemoveRange(Attempts, outList.Count - Attempts);
        }
        if (_candidates.Count >= MaxCachedSites && _candOrder.Count > 0)
            _candidates.Remove(_candOrder.Dequeue());
        _candidates[cell] = outList;
        _candOrder.Enqueue(cell);
        return outList;
    }

    private bool OwnsSite(Vector2I cell, Vector2 p)
    {
        float priority = HashUnit(cell, 702);
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var neighbor = cell + new Vector2I(dx, dy);
                float otherPriority = HashUnit(neighbor, 702);
                if (otherPriority < priority || (otherPriority == priority && (dy < 0 || (dy == 0 && dx < 0))))
                    continue;
                if (!PossibleSiteArea(neighbor).Grow(290.0f).HasPoint(p)) continue;
                foreach (var other in RankedCandidates(neighbor))
                {
                    if (p.DistanceSquaredTo(other.Center) < MinSpacingSq) return false;
                }
            }
        }
        return true;
    }

    private FortressSpec AsSpec(FortressGenerator.FortressLayout layout, Vector2 ford, int tier)
    {
        var primary = layout.Gates[0];
        var normal = primary.OutNormal;
        var spec = FinalizeFortressSpec(layout.CellCoord, layout.Center, layout.BaseHeight,
            ford != Vector2.Inf, ford != Vector2.Inf ? ford : Vector2.Zero, tier, layout.Archetype);
        spec.Width = layout.Bounds.Size.X;
        spec.Height = layout.Bounds.Size.Y;
        spec.BaseElevation = layout.BaseHeight;
        spec.GateSide = PickGateSide(Vector2.Zero, normal);
        spec.ApproachRoad = new[] { primary.Pos + normal * 3.5f, primary.OuterPoint, primary.Pos + normal * 36.0f };
        spec.Layout = layout;
        return spec;
    }

    private (bool Found, Vector2 Pos, float Bonus) ProbeNearbyFord(Vector2 center)
    {
        float bestBonus = 0.0f;
        var bestPos = Vector2.Zero;
        bool found = false;
        ReadOnlySpan<float> radii = stackalloc float[] { 52.0f, 72.0f, 92.0f };
        foreach (float radius in radii)
        {
            for (int k = 0; k < 12; k++)
            {
                float ang = k * (Mathf.Tau / 12.0f);
                var probe = center + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * radius;
                var s = WorldGen.EvalRaw(probe);
                if (s.WaterDepth > 0.08f && s.WaterDepth <= 0.92f)
                {
                    float distErr = MathF.Abs(radius - 68.0f);
                    float bonus = Math.Clamp(40.0f - distErr * 0.85f, 14.0f, 40.0f);
                    if (bonus > bestBonus) { bestBonus = bonus; bestPos = probe; found = true; }
                }
            }
        }
        return (found, bestPos, bestBonus);
    }

    private FortressSpec FinalizeFortressSpec(Vector2I cell, Vector2 center, float rawH,
        bool hasFord, Vector2 fordPos, int tier, StringName siteKind = null)
    {
        float baseElev = Math.Clamp(Mathf.Snapped(rawH, 0.25f), WorldGen.RiverSurfaceH + 1.0f, 22.0f);
        var archetype = (siteKind != null && !siteKind.IsEmpty)
            ? siteKind
            : (hasFord ? ArchetypeFordBastion : (baseElev > 6.5f ? ArchetypeRidgeCitadel : ArchetypePlainsFortress));
        string archetypeCn = "平原重镇";
        if (archetype == ArchetypeFordBastion) archetypeCn = hasFord ? "渡口关城" : "河湾关城";
        else if (archetype == ArchetypeRidgeCitadel) archetypeCn = "山隘堡垒";

        float widthM = 34.0f, heightM = 28.0f, gateHp = 480.0f;
        int garrisonInf = 36, garrisonArc = 22, garrisonCav = 8;
        if (tier == 2) { widthM = 44.0f; heightM = 36.0f; gateHp = 850.0f; garrisonInf = 76; garrisonArc = 44; garrisonCav = 18; }
        else if (tier == 3) { widthM = 54.0f; heightM = 44.0f; gateHp = 1250.0f; garrisonInf = 118; garrisonArc = 64; garrisonCav = 28; }

        float wallHalfThick = 2.0f;
        if (archetype == ArchetypeRidgeCitadel)
        {
            wallHalfThick = 2.35f;
            garrisonArc += 12;
            garrisonInf = Math.Max(28, garrisonInf - 8);
            garrisonCav = Math.Max(6, garrisonCav - 4);
        }
        else if (archetype == ArchetypePlainsFortress)
        {
            widthM += 4.0f; heightM += 2.0f; garrisonInf += 10; garrisonCav += 4;
        }

        var focusTarget = hasFord ? fordPos : Vector2.Zero;
        var gateSide = PickGateSide(center, focusTarget);
        var approachRoad = BuildApproachRoad(center, widthM, heightM, wallHalfThick, gateSide, focusTarget, hasFord, cell);

        return new FortressSpec
        {
            HasFortress = true,
            MacroCell = cell,
            Center = center,
            Rotation = 0.0f,
            Width = widthM,
            Height = heightM,
            WallHalfThickness = wallHalfThick,
            BaseElevation = baseElev,
            GateSide = gateSide,
            GateHp = gateHp,
            Tier = tier,
            Archetype = archetype,
            ArchetypeCn = archetypeCn,
            HasFord = hasFord,
            FordPos = fordPos,
            GarrisonInf = garrisonInf,
            GarrisonArc = garrisonArc,
            GarrisonCav = garrisonCav,
            ApproachRoad = approachRoad,
        };
    }

    private static StringName PickGateSide(Vector2 center, Vector2 target)
    {
        var d = target - center;
        if (MathF.Abs(d.X) >= MathF.Abs(d.Y))
            return d.X < 0.0f ? new StringName("west") : new StringName("east");
        return d.Y < 0.0f ? new StringName("north") : new StringName("south");
    }

    private Vector2[] BuildApproachRoad(Vector2 center, float widthM, float heightM, float wallHt,
        StringName gateSide, Vector2 target, bool hasFord, Vector2I cell)
    {
        var gateOut = Vector2.Left;
        var gatePos = center;
        string gs = gateSide.ToString();
        if (gs == "west") { gateOut = Vector2.Left; gatePos = center + new Vector2(-widthM * 0.5f - wallHt - 1.5f, 0.0f); }
        else if (gs == "east") { gateOut = Vector2.Right; gatePos = center + new Vector2(widthM * 0.5f + wallHt + 1.5f, 0.0f); }
        else if (gs == "north") { gateOut = Vector2.Up; gatePos = center + new Vector2(0.0f, -heightM * 0.5f - wallHt - 1.5f); }
        else if (gs == "south") { gateOut = Vector2.Down; gatePos = center + new Vector2(0.0f, heightM * 0.5f + wallHt + 1.5f); }

        var endPt = target;
        if (!hasFord)
        {
            var toOrigin = target - gatePos;
            float dLen = toOrigin.Length();
            var dir = dLen > 1.0f ? toOrigin / dLen : gateOut;
            endPt = gatePos + dir * MathF.Min(48.0f, MathF.Max(26.0f, dLen * 0.45f));
        }

        const int steps = 6;
        var pts = new Vector2[steps + 1];
        var span = endPt - gatePos;
        var perp = span.LengthSquared() > 1.0f ? new Vector2(-span.Y, span.X).Normalized() : new Vector2(-gateOut.Y, gateOut.X);
        float bend = HashJitter(cell, 777) * 5.5f;
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            pts[i] = gatePos.Lerp(endPt, t) + perp * (MathF.Sin(t * Mathf.Pi) * bend);
        }
        return pts;
    }

    private float HashUnit(Vector2I cell, int salt)
    {
        long h = ((long)cell.X * 374761393L) ^ ((long)cell.Y * 668265263L) ^ ((long)WorldGen.SeedValue * 1442695041L) ^ ((long)salt * 2246822519L);
        h = (h ^ (h >> 13)) * 1274126177L;
        h ^= h >> 16;
        return (h & 0x7FFFFFL) / (float)0x7FFFFF;
    }

    private float HashJitter(Vector2I cell, int salt) => HashUnit(cell, salt) * 2.0f - 1.0f;
}
