using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Layer 2 (z_index = 20): Low-geometry tactical overlay layer.
/// Draws selected squad order guides, ghost dots, siege durability bars, keep capture rings,
/// fog contact markers, infinite compass, morale badges, and attack click pulses.
/// Ported from src/render/tactical_overlay_layer.gd.
/// </summary>
public partial class TacticalOverlayLayer : Node2D
{
    [Export] public float GuideHoldSeconds { get; set; } = 1.5f;
    [Export] public float GuideFadeSeconds { get; set; } = 0.4f;

    public int RedrawCount { get; private set; }

    private BattleWorld _world;
    private readonly List<Vector2> _failures = new();
    private readonly List<Vector4> _archerCenters = new();
    private readonly List<int> _selectedSquadIds = new();
    private readonly List<int> _selectedSoldierIds = new();
    private readonly Dictionary<int, Vector2[]> _orderGuides = new();
    private int _selectedFortressId = -1;
    private bool _wasDrawing;
    private Vector2 _cameraCenterM;
    private BattleWorld.NearestFortressInfo _compassInfo;
    private int _lastVisualKey;
    private bool _hasDrawnKey;
    private readonly Dictionary<int, Vector2> _guideSelection = new();
    private readonly Dictionary<int, float> _guideAlpha = new();
    private float _guideNow;
    private float _guideZoom = 1.0f;
    private int _previousTick = -1;
    private TerrainField _guideTerrain;

    public TacticalOverlayLayer()
    {
        Name = "TacticalOverlayLayer";
        ZIndex = RenderConstants.ZTacticalOverlay;
    }

    public void Sync(BattleWorld world, InteractionState selection = null, Vector2 cameraCenterM = default, float zoom = 1.0f)
    {
        var terrain = world?.Terrain;
        int tick = world?.TickCount ?? -1;
        if (_world != world || terrain != _guideTerrain || tick < _previousTick)
            _guideSelection.Clear();
        _guideTerrain = terrain;
        _previousTick = tick;
        _world = world;
        _cameraCenterM = cameraCenterM;
        _selectedSquadIds.Clear();
        _selectedSoldierIds.Clear();
        _archerCenters.Clear();
        _failures.Clear();
        _orderGuides.Clear();
        _guideAlpha.Clear();
        _guideNow = Time.GetTicksMsec() * 0.001f;
        _guideZoom = MathF.Max(zoom, 0.01f);
        _selectedFortressId = -1;
        _compassInfo = default;

        if (world != null && selection != null)
        {
            if (selection.SelectedSquadIds != null)
            {
                for (int i = 0; i < selection.SelectedSquadIds.Count; i++)
                {
                    int sqId = selection.SelectedSquadIds[i];
                    var sq = world.GetSquad(sqId);
                    if (sq != null && world.GetSquadAliveCount(sqId) > 0)
                    {
                        _selectedSquadIds.Add(sqId);
                        _orderGuides[sqId] = BuildOrderGuide(world, sq);
                        AddRangeCenter(sq.SoldierIds);
                        if (sq.RouteFailed && _guideNow - sq.GuideIssuedAt < 1.2f)
                            _failures.Add(sq.FailedGoal);
                    }
                }
            }
            if (_selectedSquadIds.Count == 0 && selection.SelectedSoldierIds != null && selection.SelectedSoldierIds.Count > 0)
            {
                _selectedSoldierIds.AddRange(selection.SelectedSoldierIds);
                AddRangeCenter(selection.SelectedSoldierIds);
            }
            _selectedFortressId = selection.SelectedFortressId;
        }
        UpdateGuideVisibility(world);

        if (world != null && world.IsInfiniteWorld)
            _compassInfo = world.GetNearestEnemyFortressInfo(cameraCenterM);

        bool hasSiege = HasDynamicSiegeOverlays(world);
        bool hasFort = world?.Fortresses != null && world.Fortresses.Fortresses.Count > 0;
        bool hasCompass = _compassInfo.Found && _compassInfo.Distance > 48.0f;
        bool hasMorale = HasMoraleOverlays(world);
        bool hasStamina = HasStaminaOverlays(world);
        bool hasFogMarkers = HasFogContactOverlays(world);
        bool hasAttackPulses = HasActiveAttackPulses(world);
        bool hasStandingOrders = HasStandingOrderOverlays(world);
        bool hasGenerals = world != null && world.Generals.Generals.Count > 0;
        bool hasCollusions = world?.WorldEvents != null && world.WorldEvents.ActiveCollusions.Count > 0;
        bool hasPhase34 = HasDisciplineOrSanityOverlays(world);

        bool shouldDraw = _archerCenters.Count > 0 || _guideAlpha.Count > 0 || _selectedSquadIds.Count > 0
            || hasSiege || hasFort || hasCompass || hasMorale || hasStamina || hasFogMarkers || hasAttackPulses || hasStandingOrders || hasGenerals || hasCollusions || hasPhase34;
        if (shouldDraw)
        {
            int visKey = ComputeVisualKey(world, hasSiege, hasFort, hasCompass, hasMorale, hasStamina, hasFogMarkers, cameraCenterM);
            if (hasAttackPulses || hasCollusions || hasPhase34) visKey = HashCode.Combine(visKey, (int)(_guideNow * 15.0f));
            if (!_wasDrawing || !_hasDrawnKey || visKey != _lastVisualKey)
            {
                _wasDrawing = true;
                _hasDrawnKey = true;
                _lastVisualKey = visKey;
                RedrawCount++;
                QueueRedraw();
            }
        }
        else if (_wasDrawing)
        {
            _wasDrawing = false;
            _hasDrawnKey = false;
            RedrawCount++;
            QueueRedraw();
        }
    }

    private static bool HasMoraleOverlays(BattleWorld world)
    {
        if (world == null || !world.MoraleEnabled) return false;
        foreach (var sq in world.Squads)
            if (sq.SimActive && (sq.DominantMoraleState > 0 || sq.RoutingRatio > 0.0f || sq.EnemyWithinMelee)) return true;
        return false;
    }

    private bool HasStaminaOverlays(BattleWorld world)
    {
        if (world == null) return false;
        if (_selectedSquadIds.Count > 0) return true;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive) continue;
            if (sq.Sprint || (sq.Faction == 0 && (sq.StaminaTier >= StaminaSystem.TierTired || (sq.OrderKind == OrderKind.Rest && sq.StaminaAvg < 99.5f))))
                return true;
        }
        return false;
    }

    private static bool HasStandingOrderOverlays(BattleWorld world)
    {
        if (world == null) return false;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.Faction != 0) continue;
            if (sq.OrderKind == OrderKind.Rest || sq.ResumeOrderKind == OrderKind.Patrol || sq.ResumeOrderKind == OrderKind.Guard)
                return true;
            if (VeterancySystem.GetSquadSummary(world, sq).AvgRank >= 0.30f)
                return true;
        }
        return false;
    }

    private static bool HasDisciplineOrSanityOverlays(BattleWorld world)
    {
        if (world == null) return false;
        if (world.Discipline != null && world.Discipline.Pulses.Count > 0) return true;
        if (world.GrainLogistics != null && world.GrainLogistics.SupplyLinks.Count > 0) return true;
        if (world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
                if (!f.IsCamp && f.GrainStock <= 0.1f) return true;
        }
        float now = world.SimTime;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive) continue;
            if (sq.IsDeserter || sq.IsCourier || sq.IsBaggageTrain || sq.IsGrainConvoy || sq.IsScouting || sq.Rations <= GrainLogisticsSystem.LowRationsThreshold
                || sq.IsBodyguard || sq.DetachedOrder != DetachedStance.HoldToDeath || sq.IsSleeping || sq.IsSentry || sq.IsProvost || sq.IsNightRaiding || now < sq.CampPanicUntil)
                return true;
        }
        return false;
    }

    private static bool HasFogContactOverlays(BattleWorld world) =>
        world != null && world.FogOfWarEnabled && world.VisionSystem != null
        && world.VisionSystem.BearingIndicators.Count > 0;

    private bool HasActiveAttackPulses(BattleWorld world)
    {
        if (world == null || world.AttackClickPulses.Count == 0) return false;
        for (int i = world.AttackClickPulses.Count - 1; i >= 0; i--)
            if (_guideNow - world.AttackClickPulses[i].TimeSec >= 0.65f)
                world.AttackClickPulses.RemoveAt(i);
        return world.AttackClickPulses.Count > 0;
    }

    private static bool HasDynamicSiegeOverlays(BattleWorld world)
    {
        if (world?.Fortresses == null || world.Fortresses.IsEmpty()) return false;
        foreach (var seg in world.Fortresses.WallSegments)
            if (!seg.IsBreached && seg.Hp < seg.MaxHp) return true;
        foreach (var f in world.Fortresses.Fortresses)
            if (f.CaptureProgress > 0.0f) return true;
        return false;
    }

    private int ComputeVisualKey(BattleWorld world, bool hasSiege, bool hasForts, bool hasCompass, bool hasMc, bool hasStamina, bool hasFog, Vector2 camM)
    {
        var hc = new HashCode();
        if (world != null)
        {
            int vVer = (hasFog && world.FogOfWarEnabled && world.VisionSystem != null) ? world.VisionSystem.VisionVersion : -1;
            hc.Add(world.StructureVersion); hc.Add(world.FogOfWarEnabled); hc.Add(vVer);
            hc.Add(hasSiege); hc.Add(hasForts); hc.Add(hasCompass); hc.Add(hasMc); hc.Add(hasStamina); hc.Add(hasFog); hc.Add(_selectedFortressId);
            if (hasStamina)
            {
                foreach (var sq in world.Squads)
                {
                    if (!sq.SimActive) continue;
                    bool showS = _selectedSquadIds.Contains(sq.Id) || sq.Sprint
                        || (sq.Faction == 0 && (sq.StaminaTier >= StaminaSystem.TierTired || (sq.OrderKind == OrderKind.Rest && sq.StaminaAvg < 99.5f)));
                    if (showS)
                    {
                        hc.Add(sq.Id); hc.Add(sq.Sprint); hc.Add(sq.StaminaTier);
                        hc.Add((int)MathF.Round(sq.StaminaAvg * 0.5f));
                        hc.Add((int)MathF.Round(sq.AnchorPos.X * 2.0f));
                        hc.Add((int)MathF.Round(sq.AnchorPos.Y * 2.0f));
                    }
                }
            }
            if (hasMc)
            {
                foreach (var sq in world.Squads)
                {
                    if (!sq.SimActive) continue;
                    if (sq.DominantMoraleState > 0 || sq.RoutingRatio > 0.0f || sq.EnemyWithinMelee)
                    {
                        hc.Add(sq.Id); hc.Add(sq.DominantMoraleState);
                        hc.Add((int)MathF.Round(sq.MoraleAvg * 0.5f));
                        hc.Add((int)MathF.Round(sq.AnchorPos.X * 2.0f));
                        hc.Add((int)MathF.Round(sq.AnchorPos.Y * 2.0f));
                    }
                }
            }
            if (hasSiege && world.Fortresses != null)
            {
                foreach (var seg in world.Fortresses.WallSegments)
                    if (!seg.IsBreached && seg.Hp < seg.MaxHp) { hc.Add(seg.Id); hc.Add((int)MathF.Round(seg.Hp * 0.5f)); }
            }
        }
        if (hasCompass)
        {
            hc.Add((int)MathF.Round(camM.X * 4.0f)); hc.Add((int)MathF.Round(camM.Y * 4.0f));
            hc.Add((int)MathF.Round(_compassInfo.Pos.X)); hc.Add((int)MathF.Round(_compassInfo.Pos.Y));
        }
        if (hasForts && world?.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                int qLen = f.TaskQueue.Count;
                int qPct = qLen > 0 ? (int)MathF.Round((f.TaskQueue[0].TotalTime - f.TaskQueue[0].RemainingTime) / MathF.Max(0.01f, f.TaskQueue[0].TotalTime) * 50.0f) : 0;
                hc.Add(f.Id); hc.Add(f.OwnerFaction); hc.Add(f.Discovered);
                hc.Add((int)MathF.Round(f.CaptureProgress * 2.0f));
                hc.Add((int)MathF.Round(f.IntelProgress)); hc.Add((int)MathF.Round(f.IntelFreshTimer));
                hc.Add(qLen); hc.Add(qPct);
            }
        }
        foreach (int id in _selectedSquadIds)
        {
            hc.Add(id);
            var ssq = world?.GetSquad(id);
            if (ssq != null) { hc.Add((int)ssq.OrderKind); hc.Add((int)ssq.ResumeOrderKind); hc.Add(ssq.AutoEngaging); }
        }
        foreach (int sid in _selectedSoldierIds) hc.Add(sid);
        if (world != null)
        {
            foreach (var sq in world.Squads)
                if (sq.SimActive && sq.Faction == 0 && sq.OrderKind == OrderKind.Rest) hc.Add(sq.Id);
            foreach (var g in world.Generals.Generals)
            {
                hc.Add(g.Id); hc.Add(g.Alive);
                hc.Add((int)MathF.Round(g.LastPos.X * 2.0f)); hc.Add((int)MathF.Round(g.LastPos.Y * 2.0f));
                if (world.SimTime < g.WarcryActiveUntil) hc.Add((int)(world.SimTime * 20.0f));
            }
        }
        foreach (var f in _failures) hc.Add(f);
        foreach (var a in _archerCenters) hc.Add(a);
        if (_archerCenters.Count > 0) hc.Add(_guideZoom);
        if (hasFog && world?.VisionSystem != null)
        {
            hc.Add((int)MathF.Round(_guideZoom * 100.0f));
            hc.Add(world.VisionSystem.BearingIndicators.Count);
        }
        if (_guideAlpha.Count > 0 && world != null)
        {
            hc.Add(_guideZoom); hc.Add(camM);
            foreach (var kv in _guideAlpha)
            {
                var sq = world.GetSquad(kv.Key);
                if (sq == null) continue;
                hc.Add(sq.Id);
                hc.Add(sq.HasLongGoal ? sq.LongGoalPos : sq.TargetPos);
                hc.Add((int)MathF.Round(sq.FinalFacing * 100.0f));
                hc.Add(sq.PathIndex); hc.Add(sq.PathWaypoints.Length);
                hc.Add((int)MathF.Round(sq.AnchorPos.X * 8.0f));
                hc.Add((int)MathF.Round(sq.AnchorPos.Y * 8.0f));
                if (_orderGuides.TryGetValue(sq.Id, out var gPath) && gPath.Length > 0)
                {
                    hc.Add(gPath.Length);
                    hc.Add((int)MathF.Round(gPath[0].X * 8.0f));
                    hc.Add((int)MathF.Round(gPath[0].Y * 8.0f));
                }
                hc.Add(HasOrderPreview(sq)); hc.Add(sq.Orders.Revision);
                hc.Add((int)MathF.Round(sq.Spacing * 20.0f));
                hc.Add(sq.SoldierIds.Count); hc.Add(sq.RallyMarch);
                hc.Add(sq.ForceMarch); hc.Add(sq.Sprint);
                if (sq.Sprint || sq.ForceMarch) hc.Add((int)(_guideNow * 24.0f));
                hc.Add((int)MathF.Round(kv.Value * 100.0f));
                hc.Add((int)MathF.Round(ConfirmationScale(sq) * 100.0f));
                hc.Add(VisibleEnemyCenter(sq));
            }
        }
        return hc.ToHashCode();
    }

    private void UpdateGuideVisibility(BattleWorld world)
    {
        foreach (int id in _selectedSquadIds)
            if (!_guideSelection.TryGetValue(id, out var t) || t.Y >= 0.0f)
                _guideSelection[id] = new Vector2(_guideNow, -1.0f);

        var toErase = new List<int>();
        foreach (var kv in new List<KeyValuePair<int, Vector2>>(_guideSelection))
        {
            int id = kv.Key;
            var timing = kv.Value;
            var sq = world?.GetSquad(id);
            if (sq == null) { toErase.Add(id); continue; }
            if (timing.Y < 0.0f && !_selectedSquadIds.Contains(id))
            {
                timing.Y = _guideNow;
                _guideSelection[id] = timing;
            }
            if (timing.Y >= 0.0f && _guideNow - timing.Y >= 0.25f) { toErase.Add(id); continue; }

            if (!_orderGuides.ContainsKey(id)) _orderGuides[id] = BuildOrderGuide(world, sq);
            var guidePath = _orderGuides[id];
            bool hasActiveGuide = guidePath.Length >= 2 || sq.Orders.HasPending
                || (sq.HasLongGoal && sq.AnchorPos.DistanceSquaredTo(sq.LongGoalPos) > 1.5f);

            float alpha;
            float tickTime = timing.Y < 0.0f ? _guideNow : timing.Y;
            if (hasActiveGuide)
            {
                // Stay visible while selected until the squad arrives at its destination;
                // only ease from 1.0 -> 0.88 after issuance, and fade in when freshly selecting a moving squad.
                if (!float.IsFinite(sq.GuideIssuedAt)) alpha = 0.88f;
                else if (sq.GuideIssuedAt >= timing.X - 0.16f)
                {
                    float age = MathF.Max(0.0f, tickTime - sq.GuideIssuedAt);
                    alpha = Mathf.Lerp(1.0f, 0.88f, Mathf.SmoothStep(0.0f, 0.35f, age));
                }
                else alpha = 0.88f * Mathf.SmoothStep(0.0f, 0.12f, tickTime - timing.X);
            }
            else if (float.IsFinite(sq.GuideIssuedAt) && _guideNow - sq.GuideIssuedAt < 0.35f)
            {
                float age = MathF.Max(0.0f, tickTime - sq.GuideIssuedAt);
                alpha = 1.0f - Mathf.SmoothStep(0.10f, 0.35f, age);
            }
            else
            {
                alpha = 0.0f;
            }

            if (timing.Y >= 0.0f) alpha *= 1.0f - Mathf.SmoothStep(0.0f, 0.25f, _guideNow - timing.Y);
            if (alpha <= 0.001f) continue;

            _guideAlpha[id] = alpha;
        }
        foreach (int id in toErase) _guideSelection.Remove(id);
    }

    private float ConfirmationScale(Squad sq) =>
        float.IsFinite(sq.GuideIssuedAt) ? Mathf.Lerp(1.35f, 1.0f, Mathf.SmoothStep(0.0f, 0.16f, _guideNow - sq.GuideIssuedAt)) : 1.0f;

    private Vector2 VisibleEnemyCenter(Squad sq)
    {
        var c = FieldOrders.VisibleCenter(_world, sq.GuideEnemyId);
        return !c.IsFinite() ? Vector2.Inf : c + sq.AttackOffset;
    }

    private static bool HasOrderPreview(Squad sq) => sq.HasLongGoal && !sq.TargetPos.IsEqualApprox(sq.LongGoalPos);

    private static Vector2[] BuildOrderGuide(BattleWorld world, Squad sq)
    {
        var pts = BuildPlannedGuide(world, sq);
        if (HasOrderPreview(sq))
        {
            var list = new List<Vector2>(pts.Length + 2);
            list.AddRange(pts);
            if (list.Count == 0) list.Add(sq.TargetPos);
            list.Add(sq.LongGoalPos);
            return list.ToArray();
        }
        return pts;
    }

    private static Vector2[] BuildPlannedGuide(BattleWorld world, Squad sq)
    {
        if (sq.IdleSleep && !sq.HasLongGoal && !sq.Orders.HasPending) return Array.Empty<Vector2>();
        var waypoints = sq.PathWaypoints;
        if (waypoints == null || waypoints.Length == 0) return Array.Empty<Vector2>();

        int nextIndex = sq.PathIndex;
        var laggingPos = Vector2.Inf;
        if (nextIndex >= waypoints.Length)
        {
            float largestGapSq = 1.0f;
            float rallyR = sq.RallyParkRadius + 1.0f;
            var k = world.Kernel;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                var sp = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                var dest = sq.TargetPos;
                if (sq.RallyMarch)
                {
                    if (k.RallyParkedArr[sid] != 0 || sp.DistanceSquaredTo(dest) <= rallyR * rallyR) continue;
                }
                else dest += new Vector2(k.SlotOffXArr[sid], k.SlotOffYArr[sid]).Rotated(sq.FinalFacing);
                float gapSq = sp.DistanceSquaredTo(dest);
                if (gapSq <= largestGapSq || (!sq.RallyMarch && !world.IsPointTraversable(dest, sq.Faction))) continue;
                largestGapSq = gapSq;
                laggingPos = sp;
            }
            if (!laggingPos.IsFinite()) return Array.Empty<Vector2>();
            nextIndex = waypoints.Length - 1;
        }

        var origin = world.GetSquadCentroid(sq.Id);
        if (laggingPos.IsFinite() && origin.DistanceSquaredTo(sq.TargetPos) <= 1.0f) origin = laggingPos;
        var firstWp = waypoints[nextIndex];
        var anchor = sq.AnchorPos;
        var points = new List<Vector2> { origin };
        var join = Geometry2D.GetClosestPointToSegment(origin, anchor, firstWp);
        if (world.IsOpenCorridorClear(origin, join, sq.Faction))
        {
            if (origin.DistanceSquaredTo(join) > 0.01f && join.DistanceSquaredTo(firstWp) > 0.01f) points.Add(join);
        }
        else if (!world.IsOpenCorridorClear(origin, firstWp, sq.Faction))
        {
            if (world.IsOpenCorridorClear(origin, anchor, sq.Faction)) points.Add(anchor);
            else
            {
                var trail = sq.AnchorTrail;
                int joinIdx = -1;
                var nextPt = anchor;
                for (int i = trail.Length - 1; i >= 0; i--)
                {
                    if (!world.IsOpenCorridorClear(trail[i], nextPt, sq.Faction)) break;
                    if (world.IsOpenCorridorClear(origin, trail[i], sq.Faction)) { joinIdx = i; break; }
                    nextPt = trail[i];
                }
                if (joinIdx < 0)
                {
                    var planned = new List<Vector2>();
                    var routeStart = nextIndex > 0 ? waypoints[nextIndex - 1] : sq.PathStartPos;
                    if (routeStart.IsFinite() && world.IsOpenCorridorClear(routeStart, firstWp, sq.Faction))
                        planned.Add(routeStart);
                    for (int i = nextIndex; i < waypoints.Length; i++) planned.Add(waypoints[i]);
                    return planned.ToArray();
                }
                for (int i = joinIdx; i < trail.Length; i++) points.Add(trail[i]);
                points.Add(anchor);
            }
        }
        for (int i = nextIndex; i < waypoints.Length; i++) points.Add(waypoints[i]);
        return points.ToArray();
    }

    private void AddRangeCenter(IReadOnlyList<int> ids)
    {
        var k = _world.Kernel;
        var types = UnitDefs.RegisteredTypes();
        var groups = new Dictionary<int, Vector3>();
        for (int i = 0; i < ids.Count; i++)
        {
            int id = ids[i];
            if ((uint)id >= (uint)k.SoldierCount || k.AliveArr[id] == 0 || k.FactionArr[id] != 0) continue;
            int tid = k.UnitTypeIdArr[id];
            if (!k.IsUnitRanged(tid)) continue;
            var sum = groups.GetValueOrDefault(tid, Vector3.Zero);
            groups[tid] = sum + new Vector3(k.PosXArr[id], k.PosYArr[id], 1.0f);
        }
        foreach (var kv in groups)
        {
            var stats = UnitDefs.GetDef(types[kv.Key]);
            var sum = kv.Value;
            var pos = (new Vector2(sum.X, sum.Y) / sum.Z).Snapped(new Vector2(0.12f, 0.12f));
            _archerCenters.Add(new Vector4(pos.X, pos.Y, stats.ranged_min, stats.ranged_max));
        }
    }

    private void DrawRanges(float pxm)
    {
        if (_archerCenters.Count == 0) return;
        float width = 1.45f / _guideZoom;
        foreach (var pos in _archerCenters)
        {
            var center = new Vector2(pos.X, pos.Y) * pxm;
            float radius = pos.W * pxm;
            DrawCircle(center, radius, new Color(new Color("#437A93"), 0.075f));
            DrawArc(center, radius, 0, Mathf.Tau, 128, new Color(new Color("#FFF3CE"), 0.58f), width * 2.4f, true);
            DrawDashedRing(center, radius, 48, 0.77f, 5, new Color(new Color("#244C61"), 0.88f), width);
            DrawArc(center, pos.Z * pxm, 0, Mathf.Tau, 32, new Color(new Color("#934B35"), 0.65f), width, true);
        }
    }

    public override void _Draw()
    {
        if (_world == null) return;
        const float pxm = RenderConstants.PixelsPerMeter;
        DrawRanges(pxm);
        foreach (var p in _failures)
        {
            var v1 = new Vector2(8, 8) / _guideZoom;
            var v2 = new Vector2(-8, 8) / _guideZoom;
            DrawLine(p * pxm - v1, p * pxm + v1, new Color("#AA3926"), 3.0f / _guideZoom, true);
            DrawLine(p * pxm - v2, p * pxm + v2, new Color("#AA3926"), 3.0f / _guideZoom, true);
        }
        DrawSiegeBarsAndCapture(pxm);
        DrawFogContactAndGhostMarkers(pxm);
        DrawInfiniteCompass(pxm);
        DrawAttackClickPulses(pxm);
        DrawStandingOrderOverlays(pxm);
        DrawGeneralOverlays(pxm);
        DrawDisciplineAndSanityOverlays(pxm);
        DrawGrainLogisticsOverlays(pxm);
        DrawCollusionCoinExchange(pxm);
        if (_world.MoraleEnabled) DrawMoraleBadges(pxm);
        DrawStaminaBars(pxm);

        var k = _world.Kernel;
        var clip = CommandGuideRenderer.VisibleRect(this, _cameraCenterM, _guideZoom);
        var drawnRallies = new List<Vector2>();
        foreach (var kv in _guideAlpha)
        {
            int id = kv.Key;
            var sq = _world.GetSquad(id);
            if (sq == null) continue;
            var destination = sq.HasLongGoal ? sq.LongGoalPos : sq.TargetPos;
            var enemyPos = VisibleEnemyCenter(sq);
            bool attack = enemyPos.IsFinite() || sq.SiegeTargetWallId != -1;
            float alpha = kv.Value;
            var baseCol = attack ? CommandGuideRenderer.AttackInk
                : (sq.Sprint ? CommandGuideRenderer.SprintInk
                : (sq.ForceMarch ? CommandGuideRenderer.ForceMarchInk : CommandGuideRenderer.Ink));
            var color = new Color(baseCol, alpha);
            float motion = sq.Sprint ? _guideNow * 42.0f : (sq.ForceMarch ? _guideNow * 18.0f : 0.0f);
            var path = _orderGuides[id];
            if (HasOrderPreview(sq) && path.Length > 1)
            {
                var head = new Vector2[path.Length - 1];
                Array.Copy(path, head, head.Length);
                CommandGuideRenderer.DrawPath(this, head, color, _guideZoom, clip, motion);
                CommandGuideRenderer.DrawPath(this, new[] { path[^2], path[^1] }, new Color(color, alpha * 0.56f), _guideZoom, clip, motion);
            }
            else CommandGuideRenderer.DrawPath(this, path, color, _guideZoom, clip, motion);

            if (enemyPos.IsFinite())
            {
                CommandGuideRenderer.DrawPath(this, new[] { destination, enemyPos }, new Color(color, alpha * 0.58f), _guideZoom, clip);
                destination = enemyPos;
            }
            foreach (var pending in sq.Orders.Targets())
                CommandGuideRenderer.DrawTarget(this, pending, new Color(color, alpha * 0.46f), _guideZoom, 0.72f, false, 0.0f, false);

            if (sq.RallyMarch && !attack)
            {
                bool dup = false;
                foreach (var earlier in drawnRallies) if (earlier.DistanceSquaredTo(destination) < 2.25f) { dup = true; break; }
                if (dup) continue;
                drawnRallies.Add(destination);
            }
            float facing = attack ? (destination - sq.AnchorPos).Angle() : sq.FinalFacing;
            CommandGuideRenderer.DrawTarget(this, destination, color, _guideZoom, ConfirmationScale(sq), attack, facing, !sq.RallyMarch);
            if (sq.RallyMarch || attack || path.Length <= 1 || !sq.OrderPreviewValid) continue;

            int liveCount = _world.GetSquadAliveCount(id);
            var targetPx = destination * pxm;
            if (_guideAlpha.Count <= 4 && liveCount <= 80)
            {
                var slotCol = new Color(CommandGuideRenderer.SlotInk, CommandGuideRenderer.SlotInk.A * alpha);
                if (sq.OrderPreviewSlots != null && sq.OrderPreviewSlots.Length > 0)
                {
                    foreach (var slotW in sq.OrderPreviewSlots)
                        DrawCircle(slotW * pxm, 0.34f * pxm, slotCol, true, -1.0f, true);
                }
                else
                {
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        var slot = targetPx + new Vector2(k.SlotOffXArr[sid], k.SlotOffYArr[sid]).Rotated(facing) * pxm;
                        DrawCircle(slot, 0.34f * pxm, slotCol, true, -1.0f, true);
                    }
                }
            }
            else DrawFormationFootprint(sq, k, targetPx, facing, pxm, alpha);
        }
    }

    private void DrawAttackClickPulses(float pxm)
    {
        if (_world == null || _world.AttackClickPulses.Count == 0) return;
        float invZ = 1.0f / _guideZoom;
        var crimson = new Color("#C42E22");
        var bright = new Color("#F4624B");
        var ivory = new Color("#FFF3DC");
        Vector2[] dirs = { new(1, 1), new(-1, 1), new(-1, -1), new(1, -1) };

        foreach (var p in _world.AttackClickPulses)
        {
            float age = _guideNow - p.TimeSec;
            if (age < 0.0f || age >= 0.65f) continue;
            float t = age / 0.65f;
            float easeOut = 1.0f - MathF.Pow(1.0f - t, 3.0f);
            float fade = 1.0f - Mathf.SmoothStep(0.45f, 1.0f, t);
            var posPx = p.Pos * pxm;

            float r1 = Mathf.Lerp(6.0f, p.IsSiege ? 34.0f : 28.0f, easeOut) * invZ;
            float r2 = Mathf.Lerp(2.0f, p.IsSiege ? 20.0f : 16.0f, easeOut) * invZ;
            DrawArc(posPx, r1, 0.0f, Mathf.Tau, 36, new Color(crimson, 0.85f * fade), 2.8f * invZ, true);
            DrawArc(posPx, r2, 0.0f, Mathf.Tau, 28, new Color(bright, 0.72f * fade), 1.8f * invZ, true);

            float snap = Mathf.Lerp(15.0f, 4.5f, Mathf.SmoothStep(0.0f, 0.32f, t)) * invZ;
            float arm = (p.IsSiege ? 9.0f : 7.5f) * invZ;
            foreach (var d in dirs)
            {
                var n = d.Normalized();
                var a = posPx + n * snap;
                var b = posPx + n * (snap + arm);
                DrawLine(a, b, new Color(ivory, 0.65f * fade), 4.2f * invZ, true);
                DrawLine(a, b, new Color(crimson, 0.96f * fade), 2.4f * invZ, true);
            }
            DrawCircle(posPx, 3.2f * invZ * (1.0f - t * 0.4f), new Color(bright, 0.92f * fade));
        }
    }

    private void DrawMoraleBadges(float pxm)
    {
        var k = _world.Kernel;
        bool fogOn = _world.FogOfWarEnabled;
        foreach (var sq in _world.Squads)
        {
            bool showM = _selectedSquadIds.Contains(sq.Id) || sq.DominantMoraleState > 0 || sq.RoutingRatio > 0.0f || sq.EnemyWithinMelee;
            if (!showM) continue;
            int aliveC = 0;
            var cSum = Vector2.Zero;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                if (fogOn && k.FactionArr[sid] != 0 && k.VisibilityTierArr[sid] != VisionDefs.Clear) continue;
                aliveC++;
                cSum += new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
            }
            if (aliveC <= 0) continue;
            var centerPx = (cSum / aliveC) * pxm + new Vector2(0.0f, -24.0f);
            float mRatio = Math.Clamp(sq.MoraleAvg / 100.0f, 0.0f, 1.0f);
            const float bw = 28.0f, bh = 4.0f;
            var tl = new Vector2(centerPx.X - bw * 0.5f, centerPx.Y);
            var borderCol = sq.DominantMoraleState == 1 ? new Color(new Color("#D4962A"), 0.95f) : new Color(0.15f, 0.16f, 0.19f, 0.85f);
            DrawRect(new Rect2(tl - Vector2.One, new Vector2(bw + 2.0f, bh + 2.0f)), borderCol, true);
            var fillCol = sq.DominantMoraleState >= 2 ? new Color(new Color("#EDEAE2"), 0.95f)
                : sq.DominantMoraleState == 1 ? new Color(new Color("#D4962A"), 0.95f)
                : new Color(new Color("#5CA87E"), 0.92f);
            DrawRect(new Rect2(tl, new Vector2(bw * mRatio, bh)), fillCol, true);
        }
    }

    private void DrawStaminaBars(float pxm)
    {
        var k = _world.Kernel;
        bool fogOn = _world.FogOfWarEnabled;
        float invZ = 1.0f / _guideZoom;
        foreach (var sq in _world.Squads)
        {
            if (!sq.SimActive) continue;
            bool selected = _selectedSquadIds.Contains(sq.Id);
            bool showS = selected || sq.Sprint
                || (sq.Faction == 0 && (sq.StaminaTier >= StaminaSystem.TierTired || (sq.OrderKind == OrderKind.Rest && sq.StaminaAvg < 99.5f)));
            if (!showS) continue;

            int aliveC = 0;
            var cSum = Vector2.Zero;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                if (fogOn && k.FactionArr[sid] != 0 && k.VisibilityTierArr[sid] != VisionDefs.Clear) continue;
                aliveC++;
                cSum += new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
            }
            if (aliveC <= 0) continue;

            float yOff = _world.MoraleEnabled ? -18.5f : -22.0f;
            var centerPx = (cSum / aliveC) * pxm + new Vector2(0.0f, yOff * invZ);
            float ratio = Math.Clamp(sq.StaminaAvg / 100.0f, 0.0f, 1.0f);
            float bw = 30.0f * invZ;
            float bh = 3.6f * invZ;
            float pad = 1.0f * invZ;
            var tl = new Vector2(centerPx.X - bw * 0.5f, centerPx.Y);

            var borderCol = sq.Sprint
                ? new Color(new Color("#F0A842"), 0.96f)
                : new Color(0.16f, 0.14f, 0.12f, 0.82f);
            DrawRect(new Rect2(tl - new Vector2(pad, pad), new Vector2(bw + pad * 2.0f, bh + pad * 2.0f)), borderCol, true);
            DrawRect(new Rect2(tl, new Vector2(bw, bh)), new Color(0.11f, 0.10f, 0.09f, 0.72f), true);

            Color fillCol;
            if (sq.Sprint) fillCol = new Color("#E88C38");
            else if (sq.StaminaTier == StaminaSystem.TierFresh) fillCol = new Color("#5FA68E");
            else if (sq.StaminaTier == StaminaSystem.TierWinded) fillCol = new Color("#C9A44C");
            else if (sq.StaminaTier == StaminaSystem.TierTired) fillCol = new Color("#D27232");
            else fillCol = new Color("#B83B2E");
            if (ratio > 0.005f)
                DrawRect(new Rect2(tl, new Vector2(bw * ratio, bh)), new Color(fillCol, 0.94f), true);
        }
    }

    private void DrawFormationFootprint(Squad sq, SimKernel k, Vector2 targetPx, float facing, float pxm, float alpha)
    {
        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        bool anyAlive = false;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            anyAlive = true;
            float ox = k.SlotOffXArr[sid], oy = k.SlotOffYArr[sid];
            if (ox < minX) minX = ox; if (ox > maxX) maxX = ox;
            if (oy < minY) minY = oy; if (oy > maxY) maxY = oy;
        }
        if (!anyAlive) return;
        const float pad = 0.65f;
        var c0 = targetPx + new Vector2(minX - pad, minY - pad).Rotated(facing) * pxm;
        var c1 = targetPx + new Vector2(maxX + pad, minY - pad).Rotated(facing) * pxm;
        var c2 = targetPx + new Vector2(maxX + pad, maxY + pad).Rotated(facing) * pxm;
        var c3 = targetPx + new Vector2(minX - pad, maxY + pad).Rotated(facing) * pxm;
        DrawColoredPolygon(new[] { c0, c1, c2, c3 }, new Color(CommandGuideRenderer.SlotInk, 0.16f * alpha));
        DrawPolyline(new[] { c0, c1, c2, c3, c0 }, new Color(CommandGuideRenderer.SlotInk, 0.65f * alpha), 1.6f / _guideZoom, true);
    }

    private void DrawInfiniteCompass(float pxm)
    {
        if (!_compassInfo.Found || _compassInfo.Distance <= 48.0f) return;
        var dir = (_compassInfo.Pos - _cameraCenterM).Normalized();
        var basePx = (_cameraCenterM + dir * 24.0f) * pxm;
        var tipPx = (_cameraCenterM + dir * 31.0f) * pxm;
        DrawCircle(basePx, 4.0f, new Color(new Color("#B8423D"), 0.72f));
        DrawArrow(basePx, tipPx, new Color(new Color("#D4962A"), 0.78f), 2.4f);
    }

    private void DrawSiegeBarsAndCapture(float pxm)
    {
        var fsys = _world.Fortresses;
        if (fsys == null || fsys.IsEmpty()) return;

        foreach (var seg in fsys.WallSegments)
        {
            if (seg.IsBreached || seg.Hp >= seg.MaxHp || seg.Hp <= 0.0f) continue;
            if (_world.FogOfWarEnabled && seg.Faction != 0 && _world.VisionSystem.GetVisibilityTierWorld(seg.Center) != VisionDefs.Clear) continue;
            float ratio = Math.Clamp(seg.Hp / MathF.Max(1.0f, seg.MaxHp), 0.0f, 1.0f);
            var cPx = seg.Center * pxm + new Vector2(0.0f, -18.0f);
            const float barW = 42.0f, barH = 5.0f;
            var tl = new Vector2(cPx.X - barW * 0.5f, cPx.Y - barH * 0.5f);
            DrawRect(new Rect2(tl - Vector2.One, new Vector2(barW + 2.0f, barH + 2.0f)), RenderConstants.ColorHpBg, true);
            DrawRect(new Rect2(tl, new Vector2(barW * ratio, barH)), ratio > 0.35f ? RenderConstants.ColorHpMid : RenderConstants.ColorHpLow, true);
        }

        bool fogOn = _world.FogOfWarEnabled;
        var font = ThemeDB.FallbackFont;
        foreach (var f in fsys.Fortresses)
        {
            if (fogOn && f.OwnerFaction != 0 && !f.Discovered) continue;
            var kPx = f.KeepPos * pxm;
            float rPx = f.KeepRadius * pxm;
            if (f.Id == _selectedFortressId && f.OwnerFaction == 0)
            {
                float supRPx = f.SupplyRadius * pxm;
                const int segCnt = 48;
                float segAng = Mathf.Tau / segCnt;
                var supCol = new Color(new Color("#5EA38C"), 0.62f);
                for (int k = 0; k < segCnt; k += 2)
                    DrawArc(kPx, supRPx, k * segAng, (k + 0.72f) * segAng, 4, supCol, 2.2f, true);
                DrawArc(kPx, rPx + 2.5f, 0.0f, Mathf.Tau, 32, RenderConstants.ColorOrderLine, 2.4f, true);
            }
            if (f.CaptureProgress > 0.0f && !f.Captured)
            {
                float sweep = Mathf.Tau * Math.Clamp(f.CaptureProgress / 100.0f, 0.0f, 1.0f);
                var arcCol = f.CapturingFaction == 0 ? RenderConstants.ColorBlue : RenderConstants.ColorOrderLine;
                DrawArc(kPx, rPx + 3.0f, -MathF.PI * 0.5f, -MathF.PI * 0.5f + sweep, 40, arcCol, 4.2f, true);
            }
            if (fogOn && f.OwnerFaction != 0 && !f.IsCamp && (f.IntelProgress > 0.5f || f.IntelFreshTimer > 0.0f))
            {
                var reconPos = kPx + new Vector2(22.0f, -18.0f);
                const float reconR = 11.0f;
                DrawCircle(reconPos, reconR, new Color(0.11f, 0.14f, 0.18f, 0.78f));
                float pct = Math.Clamp(f.IntelProgress / 100.0f, 0.0f, 1.0f);
                var ringCol = f.IntelFreshTimer > 0.0f ? new Color(new Color("#5EC6B8"), 0.95f) : new Color(new Color("#E2B64D"), 0.95f);
                DrawArc(reconPos, reconR, -MathF.PI * 0.5f, -MathF.PI * 0.5f + Mathf.Tau * pct, 24, ringCol, 2.6f, true);
                if (font != null)
                {
                    string rTxt = f.IntelFreshTimer > 0.0f ? $"情报有效 {f.IntelFreshTimer:F0}s" : $"侦查 {f.IntelProgress:F0}%";
                    DrawString(font, reconPos + new Vector2(14.0f, 4.0f), rTxt, HorizontalAlignment.Left, -1, 11, ringCol);
                }
            }
            if (f.OwnerFaction == 0 && f.TaskQueue.Count > 0)
            {
                var head = f.TaskQueue[0];
                float qRatio = Math.Clamp((head.TotalTime - head.RemainingTime) / MathF.Max(0.01f, head.TotalTime), 0.0f, 1.0f);
                const float qbW = 46.0f, qbH = 5.5f;
                var qTl = kPx + new Vector2(-qbW * 0.5f, -34.0f);
                DrawRect(new Rect2(qTl - Vector2.One, new Vector2(qbW + 2.0f, qbH + 2.0f)), new Color(0.10f, 0.12f, 0.16f, 0.85f), true);
                DrawRect(new Rect2(qTl, new Vector2(qbW * qRatio, qbH)), RenderConstants.ColorOrderLine, true);
                for (int qi = 0; qi < f.TaskQueue.Count; qi++)
                    DrawCircle(qTl + new Vector2(4.0f + qi * 8.0f, -4.0f), 2.4f, RenderConstants.ColorOrderLine);
            }
        }
    }

    private void DrawFogContactAndGhostMarkers(float pxm)
    {
        if (_world == null || !_world.FogOfWarEnabled || _world.VisionSystem == null) return;
        var hints = _world.VisionSystem.BearingIndicators;
        if (hints.Count == 0) return;

        // Smooth zoom-adaptive scale: crisp & readable when zoomed out, sleek & compact when zoomed in.
        float invZ = 1.0f / _guideZoom;
        float uiScale = Math.Clamp(MathF.Pow(invZ, 0.80f), 0.55f, 2.85f);

        foreach (var h in hints)
        {
            var originPx = h.OriginPos * pxm;
            var mainCol = h.IsHostile ? new Color("#D93B30") : new Color("#E2DDD2");
            var coreCol = h.IsHostile ? new Color("#FF6A5C") : new Color("#F7F4EC");
            float alpha = Math.Clamp(h.Strength * 0.90f, 0.40f, 0.90f);

            // Always sit cleanly OUTSIDE the squad's actual formation footprint at every zoom level!
            float ringR = h.OriginRadiusM * pxm + 14.0f * uiScale;
            float halfSpan = 0.46f; // ~26 deg each side
            float coreThick = 4.6f * uiScale;
            float featherPad = 4.8f * uiScale;
            const int segs = 16;

            // GPU per-vertex alpha-feathered crescent: 3 smoothly blended radial ribbons (outer blur -> bright core -> inner blur)
            DrawFeatheredCrescentRibbon(originPx, h.Angle, ringR, halfSpan, coreThick * 0.45f, coreThick * 0.45f + featherPad, segs, mainCol, 0.56f * alpha, 0.0f);
            DrawFeatheredCrescentRibbon(originPx, h.Angle, ringR, halfSpan, -coreThick * 0.45f - featherPad, -coreThick * 0.45f, segs, mainCol, 0.0f, 0.56f * alpha);
            DrawFeatheredCrescentRibbon(originPx, h.Angle, ringR, halfSpan * 0.94f, -coreThick * 0.46f, coreThick * 0.46f, segs, coreCol, 0.78f * alpha, 0.78f * alpha);

            // Small outward triangle with soft feathered halo (no hard border!)
            var fwd = new Vector2(MathF.Cos(h.Angle), MathF.Sin(h.Angle));
            var side = new Vector2(-fwd.Y, fwd.X);
            float triBaseR = ringR + coreThick * 0.72f + 1.5f * uiScale;
            float triTipR = triBaseR + 8.5f * uiScale;
            float triHalfW = 5.4f * uiScale;

            // Soft blurred outer triangle glow
            var triGlow = new[]
            {
                originPx + fwd * (triTipR + 3.2f * uiScale),
                originPx + fwd * (triBaseR - 1.6f * uiScale) + side * (triHalfW + 3.2f * uiScale),
                originPx + fwd * (triBaseR - 1.6f * uiScale) - side * (triHalfW + 3.2f * uiScale),
            };
            DrawPolygon(triGlow, new[]
            {
                new Color(mainCol, 0.04f * alpha),
                new Color(mainCol, 0.16f * alpha),
                new Color(mainCol, 0.16f * alpha),
            });

            // Mid feathered triangle
            var triMid = new[]
            {
                originPx + fwd * (triTipR + 1.2f * uiScale),
                originPx + fwd * (triBaseR - 0.6f * uiScale) + side * (triHalfW + 1.2f * uiScale),
                originPx + fwd * (triBaseR - 0.6f * uiScale) - side * (triHalfW + 1.2f * uiScale),
            };
            DrawPolygon(triMid, new[]
            {
                new Color(mainCol, 0.42f * alpha),
                new Color(mainCol, 0.30f * alpha),
                new Color(mainCol, 0.30f * alpha),
            });

            // Bright soft-base core triangle
            var triCore = new[]
            {
                originPx + fwd * triTipR,
                originPx + fwd * triBaseR + side * (triHalfW * 0.72f),
                originPx + fwd * triBaseR - side * (triHalfW * 0.72f),
            };
            DrawPolygon(triCore, new[]
            {
                new Color(coreCol, 0.92f * alpha),
                new Color(mainCol, 0.68f * alpha),
                new Color(mainCol, 0.68f * alpha),
            });
        }
    }

    private void DrawFeatheredCrescentRibbon(Vector2 center, float baseAngle, float ringR, float halfSpan, float innerOffset, float outerOffset,
        int segs, Color baseColor, float innerAlpha, float outerAlpha)
    {
        for (int i = 0; i < segs; i++)
        {
            float t0 = (float)i / segs;
            float t1 = (float)(i + 1) / segs;
            float a0 = baseAngle + Mathf.Lerp(-halfSpan, halfSpan, t0);
            float a1 = baseAngle + Mathf.Lerp(-halfSpan, halfSpan, t1);
            // Smooth moon-tip taper to 0 at both ends (no sharp cutoffs!)
            float w0 = MathF.Pow(MathF.Sin(t0 * MathF.PI), 0.80f);
            float w1 = MathF.Pow(MathF.Sin(t1 * MathF.PI), 0.80f);
            float aFade0 = MathF.Sin(t0 * MathF.PI);
            float aFade1 = MathF.Sin(t1 * MathF.PI);

            var d0 = new Vector2(MathF.Cos(a0), MathF.Sin(a0));
            var d1 = new Vector2(MathF.Cos(a1), MathF.Sin(a1));

            float rIn0 = ringR + innerOffset * w0;
            float rOut0 = ringR + outerOffset * w0;
            float rIn1 = ringR + innerOffset * w1;
            float rOut1 = ringR + outerOffset * w1;

            bool tipStart = i == 0 || MathF.Abs(rOut0 - rIn0) < 0.15f;
            bool tipEnd = i == segs - 1 || MathF.Abs(rOut1 - rIn1) < 0.15f;
            if (tipStart && tipEnd) continue;

            if (tipStart)
            {
                var pTip = center + d0 * ((rIn0 + rOut0) * 0.5f);
                var p1Out = center + d1 * rOut1;
                var p1In = center + d1 * rIn1;
                if ((p1Out - p1In).LengthSquared() < 0.04f) continue;
                DrawPolygon(
                    new[] { pTip, p1Out, p1In },
                    new[]
                    {
                        new Color(baseColor, (innerAlpha + outerAlpha) * 0.5f * aFade0),
                        new Color(baseColor, outerAlpha * aFade1),
                        new Color(baseColor, innerAlpha * aFade1),
                    });
            }
            else if (tipEnd)
            {
                var p0In = center + d0 * rIn0;
                var p0Out = center + d0 * rOut0;
                var pTip = center + d1 * ((rIn1 + rOut1) * 0.5f);
                if ((p0Out - p0In).LengthSquared() < 0.04f) continue;
                DrawPolygon(
                    new[] { p0In, p0Out, pTip },
                    new[]
                    {
                        new Color(baseColor, innerAlpha * aFade0),
                        new Color(baseColor, outerAlpha * aFade0),
                        new Color(baseColor, (innerAlpha + outerAlpha) * 0.5f * aFade1),
                    });
            }
            else
            {
                var quad = new[]
                {
                    center + d0 * rIn0,
                    center + d0 * rOut0,
                    center + d1 * rOut1,
                    center + d1 * rIn1,
                };
                var cols = new[]
                {
                    new Color(baseColor, innerAlpha * aFade0),
                    new Color(baseColor, outerAlpha * aFade0),
                    new Color(baseColor, outerAlpha * aFade1),
                    new Color(baseColor, innerAlpha * aFade1),
                };
                DrawPolygon(quad, cols);
            }
        }
    }

    private void DrawCollusionCoinExchange(float pxm)
    {
        if (_world?.WorldEvents == null || _world.WorldEvents.ActiveCollusions.Count == 0) return;
        bool fogOn = _world.FogOfWarEnabled;
        var k = _world.Kernel;
        var font = ThemeDB.FallbackFont;
        float invZ = 1.0f / _guideZoom;
        float uiScale = Math.Clamp(MathF.Pow(invZ, 0.72f), 0.65f, 2.2f);

        foreach (var c in _world.WorldEvents.ActiveCollusions)
        {
            if (!c.Exchanging) continue;
            var impSq = _world.GetSquad(c.ImperialSquadId);
            var banSq = _world.GetSquad(c.BanditSquadId);
            if (impSq == null || banSq == null) continue;

            if (fogOn)
            {
                bool vis = false;
                foreach (int sid in impSq.SoldierIds)
                    if (k.AliveArr[sid] != 0 && k.VisibilityTierArr[sid] >= VisionDefs.Obscured) { vis = true; break; }
                if (!vis)
                    foreach (int sid in banSq.SoldierIds)
                        if (k.AliveArr[sid] != 0 && k.VisibilityTierArr[sid] >= VisionDefs.Obscured) { vis = true; break; }
                if (!vis) continue;
            }

            var pA = _world.GetSquadCentroid(impSq.Id) * pxm + new Vector2(0.0f, -14.0f * uiScale);
            var pB = _world.GetSquadCentroid(banSq.Id) * pxm + new Vector2(0.0f, -14.0f * uiScale);
            float archH = Math.Clamp(pA.DistanceTo(pB) * 0.28f, 18.0f * uiScale, 52.0f * uiScale);

            // Soft golden trade arc trail
            var mid = (pA + pB) * 0.5f + new Vector2(0.0f, -archH);
            DrawLine(pA, mid, new Color("#E8B948", 0.28f), 1.6f * uiScale, true);
            DrawLine(mid, pB, new Color("#E8B948", 0.28f), 1.6f * uiScale, true);

            // 5 ancient square-hole golden coins popping & arcing from Imperial officer to Bandit leader!
            const int coinCount = 5;
            for (int ci = 0; ci < coinCount; ci++)
            {
                float t = Mathf.PosMod(_guideNow * 0.95f + ci / (float)coinCount, 1.0f);
                float omt = 1.0f - t;
                var pos = omt * omt * pA + 2.0f * omt * t * mid + t * t * pB;
                float coinR = 5.2f * uiScale * (0.85f + 0.25f * MathF.Sin(t * MathF.PI));
                float alpha = MathF.Sin(t * MathF.PI);

                // Warm gold glow + coin disc + ancient square center hole
                DrawCircle(pos, coinR * 1.55f, new Color("#FFD76A", 0.26f * alpha));
                DrawCircle(pos, coinR, new Color("#E8B339", 0.96f * alpha));
                DrawArc(pos, coinR, 0.0f, Mathf.Tau, 14, new Color("#7A4F10", 0.90f * alpha), 1.2f * uiScale, true);
                float hole = coinR * 0.36f;
                DrawRect(new Rect2(pos - new Vector2(hole, hole), new Vector2(hole * 2.0f, hole * 2.0f)),
                    new Color("#4A2F08", 0.92f * alpha), true);
            }

            if (font != null)
            {
                string tag = "【官匪勾结 · 钱银交易】";
                int sz = (int)Math.Clamp(MathF.Round(12.0f * uiScale), 10, 20);
                var ts = font.GetStringSize(tag, HorizontalAlignment.Center, -1, sz);
                var tp = mid + new Vector2(0.0f, -14.0f * uiScale);
                DrawRect(new Rect2(tp.X - ts.X * 0.5f - 6.0f, tp.Y - ts.Y - 2.0f, ts.X + 12.0f, ts.Y + 6.0f),
                    new Color("#1C1510", 0.84f), true);
                DrawString(font, new Vector2(tp.X - ts.X * 0.5f, tp.Y), tag,
                    HorizontalAlignment.Left, -1, sz, new Color("#F7CE68", 0.98f));
            }
        }
    }

    private void DrawDisciplineAndSanityOverlays(float pxm)
    {
        if (_world == null) return;
        float invZ = 1.0f / _guideZoom;
        var font = ThemeDB.FallbackFont;
        float now = _world.SimTime;
        bool fogOn = _world.FogOfWarEnabled;
        var k = _world.Kernel;

        foreach (var sq in _world.Squads)
        {
            if (!sq.SimActive || _world.GetSquadAliveCount(sq.Id) <= 0) continue;
            bool isPlayer = sq.Faction == FactionDefs.Player || (sq.IsDeserter && sq.OriginFaction == FactionDefs.Player);
            if (!isPlayer && fogOn)
            {
                bool anyVis = false;
                foreach (int sid in sq.SoldierIds)
                    if (k.AliveArr[sid] != 0 && k.VisibilityTierArr[sid] >= VisionDefs.Obscured) { anyVis = true; break; }
                if (!anyVis) continue;
            }

            var c = _world.GetSquadCentroid(sq.Id) * pxm;

            if (sq.IsCourier)
            {
                float pulse = 0.72f + 0.28f * MathF.Sin(_guideNow * 8.0f);
                if (sq.CourierRole == CourierKind.EnemyDistress)
                {
                    var cCol = new Color("#FF5B3B", 0.96f * pulse);
                    DrawArc(c, 15.0f * invZ, 0.0f, Mathf.Tau, 24, cCol, 2.4f * invZ, true);
                    DrawArc(c, 21.0f * invZ, 0.0f, Mathf.Tau, 24, new Color("#F5C856", 0.72f * pulse), 1.4f * invZ, true);
                    if (font != null)
                        DrawString(font, c + new Vector2(-24.0f, -24.0f) * invZ, "求援信使!", HorizontalAlignment.Left, -1, 12, new Color("#FFD76A", 0.98f));
                }
                else
                {
                    var cCol = new Color("#65D2E8", 0.94f * pulse);
                    DrawArc(c, 13.0f * invZ, 0.0f, Mathf.Tau, 20, cCol, 2.0f * invZ, true);
                    if (font != null)
                        DrawString(font, c + new Vector2(-16.0f, -20.0f) * invZ, "传令兵", HorizontalAlignment.Left, -1, 11, new Color("#C8F4FF", 0.96f));
                }
                continue;
            }

            if (sq.IsDeserter)
            {
                float pulse = 0.72f + 0.28f * MathF.Sin(_guideNow * 6.5f);
                var dCol = sq.OriginFaction == FactionDefs.Player ? new Color("#E89B3C", 0.92f * pulse) : new Color("#D45A4A", 0.85f * pulse);
                DrawArc(c, 13.0f * invZ, 0.0f, Mathf.Tau, 20, dCol, 2.0f * invZ, true);
                if (font != null)
                {
                    string tag = sq.OriginFaction == FactionDefs.Player ? "逃兵(右键追捕)" : "逃兵";
                    DrawString(font, c + new Vector2(-22.0f, -18.0f) * invZ, tag, HorizontalAlignment.Left, -1, 11, dCol);
                }
                continue;
            }

            if (sq.IsSleeping)
            {
                float glow = 0.75f + 0.25f * MathF.Sin(_guideNow * 2.2f);
                DrawCircle(c, 10.0f * invZ, new Color("#E59B3E", 0.24f * glow));
                if (isPlayer)
                    DrawDashedRing(c, SanitySystem.SleepVisionRangeM * pxm, 16, 0.35f, 2, new Color("#E8B95C", 0.42f), 1.4f * invZ);
                if (font != null)
                    DrawString(font, c + new Vector2(-18.0f, -18.0f) * invZ, "扎营休眠", HorizontalAlignment.Left, -1, 11, new Color("#F5D88B", 0.94f));
            }

            if (now < sq.CampPanicUntil)
            {
                float pulse = 0.65f + 0.35f * MathF.Sin(_guideNow * 10.0f);
                DrawArc(c, 18.0f * invZ, 0.0f, Mathf.Tau, 24, new Color("#E03A2E", 0.95f * pulse), 2.6f * invZ, true);
                if (font != null)
                    DrawString(font, c + new Vector2(-14.0f, -24.0f) * invZ, "营啸!", HorizontalAlignment.Left, -1, 13, new Color("#FF6A5C", 0.98f));
            }

            if (isPlayer && sq.IsScouting)
            {
                bool evading = now < sq.ScoutEvadeUntil;
                var scCol = evading ? new Color("#F0B654", 0.94f) : new Color("#6FD4BC", 0.88f);
                DrawDashedRing(c, 15.0f * invZ, 12, 0.40f, 2, new Color(scCol, 0.72f), 1.6f * invZ);
                if (font != null)
                    DrawString(font, c + new Vector2(-12.0f, -20.0f) * invZ, evading ? "避敌!" : "探索", HorizontalAlignment.Left, -1, 11, scCol);
            }
            else if (isPlayer && sq.IsProvost)
            {
                if (font != null)
                    DrawString(font, c + new Vector2(-8.0f, -22.0f) * invZ, "督", HorizontalAlignment.Left, -1, 12, new Color("#E8B948", 0.95f));
            }
            else if (isPlayer && sq.IsSentry)
            {
                if (font != null)
                    DrawString(font, c + new Vector2(-8.0f, -20.0f) * invZ, "哨", HorizontalAlignment.Left, -1, 11, new Color("#7CD4B8", 0.95f));
            }
            else if (isPlayer && sq.TacticalRole == SquadTacticalRole.Skirmish)
            {
                if (font != null)
                    DrawString(font, c + new Vector2(-10.0f, -20.0f) * invZ, "游射", HorizontalAlignment.Left, -1, 10, new Color("#9AD0E0", 0.88f));
            }
            else if (isPlayer && sq.IsBodyguard)
            {
                if (font != null)
                    DrawString(font, c + new Vector2(-10.0f, 18.0f) * invZ, "亲卫", HorizontalAlignment.Left, -1, 10, new Color("#F5D76E", 0.90f));
            }
            else if (isPlayer && sq.DetachedOrder != DetachedStance.HoldToDeath)
            {
                if (font != null)
                {
                    string stTag = sq.DetachedOrder == DetachedStance.RetreatIfOutnumbered ? "令·撤" : "令·伏";
                    DrawString(font, c + new Vector2(-12.0f, -20.0f) * invZ, stTag, HorizontalAlignment.Left, -1, 10, new Color("#A8D8B9", 0.90f));
                }
            }
        }

        if (_world.Discipline != null && _world.Discipline.Pulses.Count > 0)
        {
            foreach (var p in _world.Discipline.Pulses)
            {
                float age = now - p.TimeSec;
                if (age < 0.0f || age > 2.0f) continue;
                float a = 1.0f - age * 0.5f;
                var posPx = p.Pos * pxm;
                float rPx = Mathf.Lerp(3.0f, p.IsExecute ? 22.0f : 14.0f, age * 0.5f) * pxm;
                var col = p.IsExecute ? new Color("#D9382C", 0.85f * a) : new Color("#5EC698", 0.85f * a);
                DrawArc(posPx, rPx, 0.0f, Mathf.Tau, 32, col, 2.4f * invZ, true);
                if (font != null)
                    DrawString(font, posPx + new Vector2(-16.0f, -14.0f - age * 8.0f) * invZ,
                        p.IsExecute ? "军法正法!" : "收容归队", HorizontalAlignment.Left, -1, 12, col);
            }
        }
    }

    private void DrawGrainLogisticsOverlays(float pxm)
    {
        if (_world?.GrainLogistics == null) return;
        float invZ = 1.0f / _guideZoom;
        var font = ThemeDB.FallbackFont;
        bool fogOn = _world.FogOfWarEnabled;
        var k = _world.Kernel;
        var clip = CommandGuideRenderer.VisibleRect(this, _cameraCenterM, _guideZoom);

        // 1. Subtle dashed supply links connecting discovered Grain Villages -> Fortresses
        foreach (var link in _world.GrainLogistics.SupplyLinks)
        {
            if (!clip.HasPoint(link.From) && !clip.HasPoint(link.To)) continue;
            if (fogOn)
            {
                var v = _world.Villages?.GetVillage(link.VillageId);
                var f = _world.Fortresses?.GetFortress(link.FortressId);
                bool visV = v != null && v.Discovered;
                bool visF = f != null && (f.OwnerFaction == FactionDefs.Player || f.Discovered);
                if (!visV && !visF) continue;
            }
            var a = link.From * pxm;
            var b = link.To * pxm;
            var dir = b - a;
            float len = dir.Length();
            if (len < 8.0f) continue;
            var u = dir / len;
            bool hostile = _world.Diplomacy.IsHostile(FactionDefs.Player, link.Faction);
            var lineCol = hostile ? new Color("#C86B48", 0.34f)
                : (link.Faction == FactionDefs.Player ? new Color("#E8C460", 0.42f) : new Color("#CBB57C", 0.30f));
            float dash = 14.0f * invZ;
            float gap = 12.0f * invZ;
            float phase = (_world.SimTime * 22.0f * invZ) % (dash + gap);
            for (float d = phase; d < len; d += dash + gap)
            {
                float d2 = MathF.Min(len, d + dash);
                DrawLine(a + u * d, a + u * d2, lineCol, 1.5f * invZ, true);
            }
        }

        // 2. Starving Fortresses warning badge
        if (_world.Fortresses != null)
        {
            foreach (var f in _world.Fortresses.Fortresses)
            {
                if (f.IsCamp || f.GrainStock > 0.1f) continue;
                if (fogOn && f.OwnerFaction != FactionDefs.Player && !f.Discovered) continue;
                if (!clip.HasPoint(f.KeepPos)) continue;
                var kp = f.KeepPos * pxm + new Vector2(0.0f, -26.0f * invZ);
                float pulse = 0.72f + 0.28f * MathF.Sin(_world.SimTime * 5.0f + f.Id);
                if (font != null)
                    DrawString(font, kp + new Vector2(-24.0f * invZ, 0.0f), "城中断粮!", HorizontalAlignment.Left, -1, 12, new Color("#F06A42", pulse));
            }
        }

        // 3. Baggage Train, Grain Convoys, and Starving Combat Squads
        foreach (var sq in _world.Squads)
        {
            if (!sq.SimActive || _world.GetSquadAliveCount(sq.Id) <= 0) continue;

            if (sq.IsBaggageTrain || sq.IsGrainConvoy)
            {
                if (fogOn && sq.Faction != FactionDefs.Player && !_world.Diplomacy.IsAllied(FactionDefs.Player, sq.Faction))
                {
                    bool anyVis = false;
                    foreach (int sid in sq.SoldierIds)
                        if (k.AliveArr[sid] != 0 && k.VisibilityTierArr[sid] >= VisionDefs.Obscured) { anyVis = true; break; }
                    if (!anyVis) continue;
                }
                var cM = _world.GetSquadCentroid(sq.Id);
                if (!clip.HasPoint(cM)) continue;
                var cPx = cM * pxm;

                // Show auto-refill aura ring when player Baggage Train is selected
                if (sq.IsBaggageTrain && _selectedSquadIds.Contains(sq.Id))
                {
                    DrawDashedRing(cPx, GrainLogisticsSystem.BaggageRefillRadiusM * pxm, 24, 0.34f, 2,
                        new Color("#ECC458", 0.50f), 1.6f * invZ);
                }

                // Crisp faction-colored rectangle for unmistakable Baggage Train / Grain Convoy identification
                bool cmdFogOnly = fogOn && _world.VisionSystem != null && _world.VisionSystem.IsCommanderVisionOnly(_world);
                bool outOfCmdSight = cmdFogOnly && sq.Faction == FactionDefs.Player
                    && _world.VisionSystem.SampleClarityWorld(cM) < VisionDefs.ObscuredThreshold;
                float rectW = (sq.IsBaggageTrain ? 26.0f : 22.0f) * invZ;
                float rectH = (sq.IsBaggageTrain ? 14.0f : 12.0f) * invZ;
                bool hostileConvoy = sq.IsGrainConvoy && _world.Diplomacy.IsHostile(FactionDefs.Player, sq.Faction);
                var facCol = outOfCmdSight ? new Color("#8A8982", 0.88f) : FactionDefs.GetMinimapColor(sq.Faction);
                var cartRect = new Rect2(cPx + new Vector2(-rectW * 0.5f, -rectH * 0.5f), new Vector2(rectW, rectH));
                DrawRect(cartRect, facCol, true);
                DrawRect(cartRect, new Color("#1A140F", 0.95f), false, 1.8f * invZ);
                DrawRect(cartRect.Grow(-2.0f * invZ), new Color("#F7E9C4", outOfCmdSight ? 0.42f : 0.78f), false, 1.0f * invZ);

                // Compact grain fill bar & label above the faction-colored rectangle
                float barW = 34.0f * invZ;
                float barH = 4.0f * invZ;
                var barPos = cPx + new Vector2(-barW * 0.5f, -rectH * 0.5f - 8.5f * invZ);
                float ratio = Math.Clamp(sq.CarriedGrain / MathF.Max(1.0f, sq.MaxCarriedGrain), 0.0f, 1.0f);
                var barCol = outOfCmdSight ? new Color("#A6A49B", 0.80f) : facCol.Lightened(0.18f);
                DrawRect(new Rect2(barPos, new Vector2(barW, barH)), new Color("#191410", 0.85f), true);
                DrawRect(new Rect2(barPos, new Vector2(barW * ratio, barH)), barCol, true);
                DrawRect(new Rect2(barPos, new Vector2(barW, barH)), new Color("#C8B48B", 0.65f), false, 0.9f * invZ);

                if (font != null)
                {
                    string lbl = sq.IsBaggageTrain
                        ? $"辎重粮车 {(int)sq.CarriedGrain}"
                        : (hostileConvoy ? $"敌军运粮! {(int)sq.CarriedGrain}" : $"运粮车队 {(int)sq.CarriedGrain}");
                    DrawString(font, barPos + new Vector2(-8.0f * invZ, -3.5f * invZ), lbl,
                        HorizontalAlignment.Left, -1, 11, barCol.Lightened(0.16f));
                }
                continue;
            }

            // Starving combat squad indicator (player always shown; enemy only if visible)
            if (sq.Rations <= GrainLogisticsSystem.LowRationsThreshold && !sq.IsDeserter && !sq.IsCourier)
            {
                if (sq.Faction != FactionDefs.Player)
                {
                    if (fogOn)
                    {
                        bool anyVis = false;
                        foreach (int sid in sq.SoldierIds)
                            if (k.AliveArr[sid] != 0 && k.VisibilityTierArr[sid] == VisionDefs.Clear) { anyVis = true; break; }
                        if (!anyVis) continue;
                    }
                }
                var cM = _world.GetSquadCentroid(sq.Id);
                if (!clip.HasPoint(cM)) continue;
                var cPx = cM * pxm;
                bool empty = sq.Rations <= 0.05f;
                var warnCol = empty ? new Color("#E65C3B", 0.95f) : new Color("#E5A946", 0.90f);
                if (font != null)
                    DrawString(font, cPx + new Vector2(-12.0f * invZ, -26.0f * invZ), empty ? "断粮!" : "缺粮",
                        HorizontalAlignment.Left, -1, 11, warnCol);
            }
        }
    }

    private void DrawArrow(Vector2 fromPx, Vector2 toPx, Color col, float width)
    {
        DrawLine(fromPx, toPx, col, width, true);
        var dir = (toPx - fromPx).Normalized();
        if (dir.LengthSquared() < 0.001f) return;
        DrawLine(toPx, toPx - dir.Rotated(0.55f) * 9.0f, col, width, true);
        DrawLine(toPx, toPx - dir.Rotated(-0.55f) * 9.0f, col, width, true);
    }

    private void DrawStandingOrderOverlays(float pxm)
    {
        if (_world == null) return;
        float invZ = 1.0f / _guideZoom;
        var font = ThemeDB.FallbackFont;
        var clip = CommandGuideRenderer.VisibleRect(this, _cameraCenterM, _guideZoom);

        foreach (var sq in _world.Squads)
        {
            if (!sq.SimActive || sq.Faction != 0 || _world.GetSquadAliveCount(sq.Id) <= 0) continue;
            bool isSelected = _selectedSquadIds.Contains(sq.Id);

            if (sq.OrderKind == OrderKind.Rest)
            {
                var c = _world.GetSquadCentroid(sq.Id) * pxm;
                float pulse = 0.85f + 0.15f * MathF.Sin(_guideNow * 2.5f);
                var restCol = new Color(new Color("#6FA88E"), 0.78f * pulse);
                DrawArc(c, 16.0f * invZ, 0.0f, Mathf.Tau, 24, restCol, 1.8f * invZ, true);
                if (font != null)
                    DrawString(font, c + new Vector2(-12.0f, -20.0f) * invZ, "休整", HorizontalAlignment.Left, -1, 11, new Color("#EBF5EE", 0.92f));
            }

            // Always-visible Veteran / Elite emblem above player squads (clear even when unselected!)
            var vsum = VeterancySystem.GetSquadSummary(_world, sq);
            if (!sq.IsBaggageTrain && !sq.IsGrainConvoy && (vsum.Elites > 0 || vsum.Veterans > 0) && vsum.AvgRank >= 0.30f)
            {
                var vCenter = _world.GetSquadCentroid(sq.Id) * pxm + new Vector2(0.0f, -26.0f * invZ);
                bool eliteTier = vsum.AvgRank >= 1.25f || (vsum.Elites * 2 >= vsum.Alive);
                int chevrons = eliteTier ? 2 : 1;
                var badgeCol = eliteTier ? new Color("#FFD24C", 0.98f) : new Color("#E6D49C", 0.95f);
                var outlineCol = new Color("#261B0E", 0.92f);
                for (int ci = 0; ci < chevrons; ci++)
                {
                    var tip = vCenter + new Vector2(0.0f, -ci * 5.2f * invZ);
                    CommandGuideRenderer.DrawChevron(this, tip, Vector2.Up, outlineCol, 7.2f * invZ, 3.4f * invZ);
                    CommandGuideRenderer.DrawChevron(this, tip, Vector2.Up, badgeCol, 6.4f * invZ, 2.0f * invZ);
                }
                if (eliteTier)
                {
                    var dTip = vCenter + new Vector2(0.0f, -11.5f * invZ);
                    DrawCircle(dTip, 2.4f * invZ, outlineCol);
                    DrawCircle(dTip, 1.6f * invZ, new Color("#FFF0A6", 0.98f));
                }
            }

            if (!isSelected) continue;

            if (sq.ResumeOrderKind == OrderKind.Patrol && sq.PatrolStart.IsFinite() && sq.PatrolEnd.IsFinite())
            {
                var pCol = new Color(new Color("#5EA38C"), 0.85f);
                CommandGuideRenderer.DrawPath(this, new[] { sq.PatrolStart, sq.PatrolEnd }, pCol, _guideZoom, clip);
                DrawArc(sq.PatrolStart * pxm, 0.55f * pxm, 0.0f, Mathf.Tau, 20, pCol, 1.8f * invZ, true);
                DrawArc(sq.PatrolEnd * pxm, 0.55f * pxm, 0.0f, Mathf.Tau, 20, pCol, 1.8f * invZ, true);
            }
            else if (sq.ResumeOrderKind == OrderKind.Guard && sq.GuardAnchor.IsFinite())
            {
                var gPx = sq.GuardAnchor * pxm;
                float rPx = sq.GuardRadius * pxm;
                var gCol = new Color(new Color("#5EA38C"), 0.55f);
                DrawDashedRing(gPx, rPx, 18, 0.325f, 2, gCol, 1.6f * invZ);
                DrawArc(gPx, 0.65f * pxm, 0.0f, Mathf.Tau, 20, new Color(new Color("#5EA38C"), 0.88f), 2.0f * invZ, true);
            }
        }
    }

    private void DrawGeneralOverlays(float pxm)
    {
        if (_world == null || _world.Generals.Generals.Count == 0) return;
        var k = _world.Kernel;
        float invZ = 1.0f / _guideZoom;
        var font = ThemeDB.FallbackFont;
        float now = _world.SimTime;

        foreach (var gen in _world.Generals.Generals)
        {
            if (!gen.Alive)
            {
                float fallAge = now - gen.FallenAt;
                if (fallAge >= 0.0f && fallAge < 3.5f && font != null)
                {
                    float a = 1.0f - Mathf.SmoothStep(2.0f, 3.5f, fallAge);
                    var fp = gen.LastPos * pxm + new Vector2(-24.0f, -22.0f - fallAge * 6.0f) * invZ;
                    DrawString(font, fp, $"{gen.Name} 阵亡!", HorizontalAlignment.Left, -1, 13, new Color(new Color("#E04A3B"), a));
                }
                continue;
            }

            if ((uint)gen.SoldierId >= (uint)k.SoldierCount || k.AliveArr[gen.SoldierId] == 0) continue;
            if (_world.FogOfWarEnabled && gen.Faction != 0 && k.VisibilityTierArr[gen.SoldierId] != VisionDefs.Clear) continue;

            var posM = new Vector2(k.PosXArr[gen.SoldierId], k.PosYArr[gen.SoldierId]);
            var pPx = posM * pxm;
            bool isIndivSelected = gen.Faction == 0 && _selectedSoldierIds.Contains(gen.SoldierId);
            bool isSelected = isIndivSelected || (gen.Faction == 0 && _selectedSquadIds.Contains(gen.SquadId));
            var gold = new Color("#F2C75C", 0.96f);

            // Command aura ring when selected (either general individually or general's squad)
            if (isSelected)
            {
                float auraPx = gen.AuraRadius * pxm;
                var auraCol = new Color(gold, 0.45f);
                DrawDashedRing(pPx, auraPx, 20, 0.31f, 2, auraCol, 1.8f * invZ);
            }

            // Player Avatar Commander distinct golden-jade badge & crown halo
            if (gen.IsPlayerAvatar)
            {
                float avatarPulse = 0.88f + 0.12f * MathF.Sin(now * 3.5f);
                DrawArc(pPx, 1.45f * pxm, 0.0f, Mathf.Tau, 28, new Color("#F5D76E", 0.94f * avatarPulse), 2.2f * invZ, true);
                DrawArc(pPx, 1.85f * pxm, 0.0f, Mathf.Tau, 28, new Color("#58C4A8", 0.72f * avatarPulse), 1.4f * invZ, true);
                if (font != null)
                    DrawString(font, pPx + new Vector2(-12.0f, -22.0f) * invZ, "主帅", HorizontalAlignment.Left, -1, 12, new Color("#FFF0B8", 0.98f));
            }
            // Crisp gold ring around the general when individually selected
            if (isIndivSelected)
                DrawArc(pPx, 1.25f * pxm, 0.0f, Mathf.Tau, 28, gold, 2.2f * invZ, true);

            // Warcry active shockwave & glow
            if (now < gen.WarcryActiveUntil)
            {
                float waveAge = now - gen.WarcryStartedAt;
                if (waveAge < 1.0f)
                {
                    float rWave = Mathf.Lerp(2.0f, GeneralSystem.WarcryRadiusM, 1.0f - MathF.Pow(1.0f - waveAge, 3.0f)) * pxm;
                    DrawArc(pPx, rWave, 0.0f, Mathf.Tau, 48, new Color(gold, (1.0f - waveAge) * 0.85f), 3.0f * invZ, true);
                }
                float pulse = 0.85f + 0.15f * MathF.Sin(now * 6.0f);
                DrawArc(pPx, 12.0f * invZ * pulse, 0.0f, Mathf.Tau, 24, new Color(gold, 0.82f), 2.2f * invZ, true);
            }
        }
    }

    // Only the three fixed ring styles are cached. World positions and zoom never enter the key.
    private readonly Dictionary<(int, float, int), (Vector2[] Unit, Vector2[] Points)> _rings = new();
    private void DrawDashedRing(Vector2 center, float radius, int count, float duty, int steps, Color color, float width)
    {
        var key = (count, duty, steps);
        if (!_rings.TryGetValue(key, out var ring))
        {
            int length = count * steps * 2;
            ring = (new Vector2[length], new Vector2[length]);
            for (int i = 0; i < length; ++i)
            {
                int dash = i / (2 * steps);
                int point = (i / 2) % steps + i % 2;
                ring.Unit[i] = Vector2.FromAngle(Mathf.Tau * (dash + duty * point / steps) / count);
            }
            _rings.Add(key, ring);
        }
        for (int i = 0; i < ring.Points.Length; ++i)
            ring.Points[i] = center + ring.Unit[i] * radius;
        DrawMultiline(ring.Points, color, width, true);
    }
}
