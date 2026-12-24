using System;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Squad-level field orders: halt/stop, attack pursuit, patrol, guard, rest,
/// ranged stand-off band, and standing-order interrupt/resume lifecycle.
/// Ported &amp; expanded from src/sim/field_orders.gd.
/// </summary>
public static class FieldOrders
{
    public const float DefaultGuardRadiusM = 28.0f;
    public const float LeashReleaseMarginM = 4.0f;
    public const float PatrolArriveRadiusM = 3.5f;
    public const float GuardReturnDistM = 3.0f;
    public const float RestStaminaRegenPerSec = 18.0f;
    public const float RestHpRegenFractionPerSec = 0.015f;
    public const int AutoSentryCount = 6;
    public const int MinSquadSizeForAutoSentry = 14;
    public const float SentryPatrolDistM = 13.0f;
    public const float SkirmishThreatDistM = 12.0f;
    public const float SkirmishRetreatDistM = 10.5f;
    public const float ScoutThreatRadiusCavM = 46.0f;
    public const float ScoutThreatRadiusFootM = 36.0f;
    public const float ScoutSprintThreatDistM = 25.0f;
    public const float ScoutEvadeDistM = 34.0f;

    // A pending navigation window temporarily has no waypoints. It is still an active leg.
    internal static bool HasActiveLeg(BattleWorld world, Squad sq) =>
        sq.AttackId >= 0 || sq.ForceMarch || sq.HasLongGoal || sq.PathIndex < sq.PathWaypoints.Length
        || world.NavGrid.Planner.IsOrderDeferred(sq.Id);

    public static Vector2 VisibleCenter(BattleWorld world, int enemyId)
    {
        var enemy = world.GetSquad(enemyId);
        if (enemy == null || enemy.Faction == 0) return Vector2.Inf;
        var k = world.Kernel;
        var center = Vector2.Zero;
        int count = 0;
        foreach (int id in enemy.SoldierIds)
        {
            if (k.AliveArr[id] != 0 && (!world.FogOfWarEnabled || k.VisibilityTierArr[id] >= VisionDefs.Obscured))
            {
                center += new Vector2(k.PosXArr[id], k.PosYArr[id]);
                count++;
            }
        }
        return count > 0 ? center / count : Vector2.Inf;
    }

    public static void ClearStandingOrder(Squad sq)
    {
        if (sq == null) return;
        sq.ResumeOrderKind = OrderKind.Hold;
        sq.AutoEngaging = false;
        sq.PatrolStart = Vector2.Inf;
        sq.PatrolEnd = Vector2.Inf;
        sq.PatrolToEnd = true;
        sq.GuardAnchor = Vector2.Inf;
        sq.NextOrderScan = 0.0f;
    }

    /// <summary>
    /// Explicit player Stop (S): halts movement and cancels Patrol, Guard, Rest, Attack, and queued legs.
    /// </summary>
    public static void Stop(BattleWorld world, Squad sq)
    {
        if (sq == null) return;
        ClearStandingOrder(sq);
        Halt(world, sq, true);
        sq.HoldPosition = false;
        sq.OrderKind = OrderKind.Hold;
        sq.IdleSleep = false;
        sq.SettleChecks = 0;
    }

    public static void Halt(BattleWorld world, Squad sq, bool clearQueue = true)
    {
        bool keepColumn = sq.ColumnBlend > 0.35f && sq.AnchorTrail.Length >= 2
            && world.Terrain != null && world.Terrain.RoadSpeed(sq.AnchorPos) > 1.0f;
        if (!keepColumn)
        {
            var pos = world.GetSquadCentroid(sq.Id);
            if (world.IsPointTraversable(pos, sq.Faction)) sq.AnchorPos = pos;
            sq.AnchorTrail = new[] { sq.AnchorPos };
            sq.ColumnBlend = 0.0f;
        }
        sq.TargetPos = sq.AnchorPos;
        sq.PathWaypoints = Array.Empty<Vector2>();
        sq.PathIndex = 0;
        sq.AnchorDetour = Array.Empty<Vector2>();
        sq.AnchorDetourIndex = 0;
        sq.UseFlowMarch = false;
        sq.FlowField = null;
        sq.HasLongGoal = false;
        sq.RallyMarch = false;
        sq.ForceMarch = false;
        sq.Sprint = false;
        sq.SiegeTargetWallId = -1;
        sq.GuideEnemyId = -1;
        sq.AttackId = -1;
        sq.AttackOffset = Vector2.Zero;
        sq.OrderKind = OrderKind.Hold;
        sq.HoldPosition = true;
        sq.ColumnHold = 0.0f;
        sq.ProgressOrigin = Vector2.Inf;
        sq.Retried = false;
        sq.FinalFacing = sq.AnchorFacing;
        sq.TargetFacing = sq.AnchorFacing;
        if (clearQueue) sq.Orders.Cancel();
        world.NavGrid?.Planner?.CancelDeferredOrder(sq.Id);

        var k = world.Kernel;
        foreach (int id in sq.SoldierIds)
        {
            k.EngagedIdArr[id] = -1;
            k.DetourWaypointsArr[id] = Array.Empty<Vector2>();
            k.DetourIndexArr[id] = 0;
            k.HasDetourArr[id] = 0;
            k.RallyParkedArr[id] = 0;
            k.VelXArr[id] = 0.0f;
            k.VelYArr[id] = 0.0f;
        }
    }

    /// <summary>
    /// Begins a back-and-forth Patrol between the squad's current position and targetPos.
    /// Supports Shift-queueing via append=true.
    /// </summary>
    public static void StartPatrol(BattleWorld world, Squad sq, Vector2 targetPos, bool append = false, bool fromQueue = false)
    {
        if (sq == null || world.GetSquadAliveCount(sq.Id) <= 0) return;
        if (append && !fromQueue && sq.Orders.QueuePatrol(targetPos, HasActiveLeg(world, sq)))
            return;

        if (!append) sq.Orders.Cancel();
        var startPos = world.GetSquadCentroid(sq.Id);
        if (!world.IsPointTraversable(startPos, sq.Faction)) startPos = sq.AnchorPos;
        if (startPos.DistanceSquaredTo(targetPos) < 4.0f)
        {
            StartGuard(world, sq, startPos, sq.AnchorFacing, preservePending: fromQueue);
            return;
        }

        sq.PatrolStart = startPos;
        sq.PatrolEnd = targetPos;
        sq.PatrolToEnd = true;
        sq.GuardAnchor = Vector2.Inf;
        sq.GuardRadius = DefaultGuardRadiusM;
        sq.ResumeOrderKind = OrderKind.Patrol;
        sq.AutoEngaging = false;
        sq.NextOrderScan = 0.0f;
        sq.AttackId = -1;
        sq.AttackOffset = Vector2.Zero;
        sq.GuideEnemyId = -1;
        sq.HoldPosition = false;

        float facing = (targetPos - startPos).Angle();
        world.IssueSquadMoveOrder(sq.Id, targetPos, facing, false, false, false, true, false, true);
        if (sq.RouteFailed) ClearStandingOrder(sq);
        sq.IdleSleep = false;
    }

    /// <summary>
    /// Places the squad on area Guard around guardPos (defaulting to current position).
    /// Auto-engages spotted enemies within GuardRadius and returns when threat clears or leaves leash.
    /// </summary>
    public static void StartGuard(BattleWorld world, Squad sq, Vector2? guardPos = null, float? facing = null,
        bool preservePending = false)
    {
        if (sq == null || world.GetSquadAliveCount(sq.Id) <= 0) return;
        var anchor = guardPos ?? world.GetSquadCentroid(sq.Id);
        if (!world.IsPointTraversable(anchor, sq.Faction)) anchor = sq.AnchorPos;
        float face = facing ?? sq.AnchorFacing;

        ClearStandingOrder(sq);
        Halt(world, sq, !preservePending);
        sq.HoldPosition = false;
        sq.GuardAnchor = anchor;
        sq.GuardFacing = face;
        sq.GuardRadius = DefaultGuardRadiusM;
        sq.ResumeOrderKind = OrderKind.Guard;
        sq.AutoEngaging = false;
        sq.NextOrderScan = 0.0f;
        sq.OrderKind = OrderKind.Guard;
        sq.FinalFacing = face;
        sq.TargetFacing = face;
        sq.IdleSleep = false;
    }

    /// <summary>
    /// Places the squad in out-of-combat Rest: halts movement, rapidly restores stamina and slowly heals HP.
    /// Immediately interrupted if attacked, engaged, or issued a new move/attack order.
    /// </summary>
    public static void StartRest(BattleWorld world, Squad sq)
    {
        if (sq == null || world.GetSquadAliveCount(sq.Id) <= 0) return;
        ClearStandingOrder(sq);
        Halt(world, sq, true);
        sq.OrderKind = OrderKind.Rest;
        sq.HoldPosition = true;
        sq.IdleSleep = false;
        sq.SettleChecks = 0;
        var k = world.Kernel;
        sq.Orders.ReserveRestSlots(sq.SoldierIds.Count);
        sq.Orders.RestAlive = 0;
        for (int i = 0; i < sq.SoldierIds.Count; ++i)
        {
            int sid = sq.SoldierIds[i];
            sq.Orders.RestBaseline[i] = (sid, k.HpArr[sid]);
            if (k.AliveArr[sid] != 0) ++sq.Orders.RestAlive;
        }
        if (sq.Faction == FactionDefs.Player)
        {
            var restV = world.Villages?.GetFriendlyRestVillageNear(world, world.GetSquadCentroid(sq.Id));
            if (restV != null)
                world.PostTacticalNotice($"依托【{restV.NameCn}】休整：体力、心神与伤兵恢复大幅加速！");
        }
    }

    public static void Attack(BattleWorld world, Squad sq, int enemyId, bool append = false, bool fromQueue = false,
        Vector2? clickPosOpt = null, Vector2 queuedOffset = default, bool autoEngage = false,
        bool forceMarch = false, bool sprint = false)
    {
        var clickPos = clickPosOpt ?? Vector2.Inf;
        var enemyCenter = VisibleCenter(world, enemyId);
        var offset = queuedOffset;
        if (clickPos.IsFinite() && enemyCenter.IsFinite())
            offset = (clickPos - enemyCenter).LimitLength(18.0f);
        if (append && !fromQueue && sq.Orders.QueueAttack(enemyId, enemyCenter + offset, HasActiveLeg(world, sq), offset))
            return;
        if (!append && !autoEngage) sq.Orders.Cancel();
        if (!autoEngage) ClearStandingOrder(sq);
        sq.RouteFailed = false;
        sq.AttackId = enemyId;
        sq.AttackOffset = offset;
        sq.ForceMarch = forceMarch;
        sq.Sprint = sprint && sq.StaminaAvg >= StaminaSystem.SprintStartMinSquad;
        sq.LastPursuitPos = Vector2.Inf;
        sq.NextPursuit = 0.0f;
        Pursue(world, sq, enemyCenter);
    }

    public static bool ConfigureRange(BattleWorld world, Squad sq, Vector2 center, Vector2 target)
    {
        var k = world.Kernel;
        float near = 0.0f;
        float far = float.PositiveInfinity;
        var types = UnitDefs.RegisteredTypes();
        foreach (int id in sq.SoldierIds)
        {
            if (k.AliveArr[id] == 0) continue;
            int tid = k.UnitTypeIdArr[id];
            if (!k.IsUnitRanged(tid)) return false;
            var stats = UnitDefs.GetDef(types[tid]);
            near = MathF.Max(near, stats.ranged_min);
            far = MathF.Min(far, stats.ranged_max);
        }
        if (!float.IsFinite(far)) return false;
        float dh = world.GetEffectiveHeight(center) - world.GetEffectiveHeight(target);
        sq.Orders.SetRangeBand(near, far, dh);
        return true;
    }

    private static void Pursue(BattleWorld world, Squad sq, Vector2 baseP)
    {
        int enemyId = sq.AttackId;
        if (baseP == Vector2.Inf)
        {
            if (sq.Faction == 0 && !sq.AutoEngaging)
                world.Feedback.Add(BattleFeedback.Kind.LostContact, world.TickCount);
            if (sq.AutoEngaging && sq.ResumeOrderKind != OrderKind.Hold)
                ResumeStandingOrder(world, sq);
            else
                Halt(world, sq, false);
            return;
        }
        if (world.SimTime < sq.NextPursuit) return;
        sq.NextPursuit = world.SimTime + 0.35f;
        var p = baseP + sq.AttackOffset;
        if (sq.AttackOffset.LengthSquared() > 0.04f && !world.IsPointTraversable(p, sq.Faction))
        {
            var enemy = world.GetSquad(enemyId);
            float bestD = float.PositiveInfinity;
            var bestPt = baseP;
            if (enemy != null)
            {
                var k = world.Kernel;
                foreach (int sid in enemy.SoldierIds)
                {
                    if (k.AliveArr[sid] != 0 && (!world.FogOfWarEnabled || k.VisibilityTierArr[sid] == VisionDefs.Clear))
                    {
                        var sp = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                        float dSq = sp.DistanceSquaredTo(p);
                        if (dSq < bestD) { bestD = dSq; bestPt = sp; }
                    }
                }
            }
            p = bestPt;
        }
        var center = world.GetSquadCentroid(sq.Id);
        bool ranged = ConfigureRange(world, sq, center, baseP);
        var offset = sq.AttackOffset;
        int action = sq.Orders.Pursuit(p, center, sq.LastPursuitPos, ranged, sq.PathIndex < sq.PathWaypoints.Length);
        if (action == 1)
        {
            if (sq.PathIndex < sq.PathWaypoints.Length || sq.HasLongGoal || world.NavGrid.Planner.IsOrderDeferred(sq.Id)
                || sq.OrderKind != OrderKind.AttackTarget)
                Halt(world, sq, false);
            sq.FinalFacing = sq.Orders.Facing;
            sq.TargetFacing = sq.FinalFacing;
        }
        else if (action == 2)
        {
            bool keepForce = sq.ForceMarch;
            bool keepSprint = sq.Sprint;
            world.IssueSquadMoveOrder(sq.Id, sq.Orders.Destination, sq.Orders.Facing, keepForce, false, !ranged, true, false, true, keepSprint);
            if (sq.RouteFailed)
            {
                if (sq.AutoEngaging && sq.ResumeOrderKind != OrderKind.Hold)
                    ResumeStandingOrder(world, sq);
                else
                    Halt(world, sq, false);
                return;
            }
            sq.LastPursuitPos = p;
        }
        sq.HoldPosition = false;
        sq.AttackOffset = offset;
        sq.AttackId = enemyId;
        sq.GuideEnemyId = enemyId;
        sq.OrderKind = OrderKind.AttackTarget;
    }

    private static Vector2 ComputeLeashCenter(Squad sq, Vector2 centroid)
    {
        if (sq.ResumeOrderKind == OrderKind.Patrol && sq.PatrolStart.IsFinite() && sq.PatrolEnd.IsFinite())
            return Geometry2D.GetClosestPointToSegment(centroid, sq.PatrolStart, sq.PatrolEnd);
        if (sq.ResumeOrderKind == OrderKind.Guard && sq.GuardAnchor.IsFinite())
            return sq.GuardAnchor;
        return centroid;
    }

    private static int FindNearestVisibleEnemyWithinLeash(BattleWorld world, Squad sq, Vector2 leashCenter, float radius)
    {
        float bestSq = radius * radius;
        int bestId = -1;
        foreach (var other in world.Squads)
        {
            if (!world.Diplomacy.IsHostile(sq.Faction, other.Faction) || !other.SimActive || world.GetSquadAliveCount(other.Id) <= 0)
                continue;
            var vis = VisibleCenter(world, other.Id);
            if (!vis.IsFinite()) continue;
            float dSq = leashCenter.DistanceSquaredTo(vis);
            if (dSq <= bestSq)
            {
                bestSq = dSq;
                bestId = other.Id;
            }
        }
        return bestId;
    }

    private static void ResumeStandingOrder(BattleWorld world, Squad sq)
    {
        sq.AutoEngaging = false;
        sq.AttackId = -1;
        sq.AttackOffset = Vector2.Zero;
        sq.GuideEnemyId = -1;
        sq.HoldPosition = false;
        sq.NextOrderScan = world.SimTime + 0.5f;

        if (sq.ResumeOrderKind == OrderKind.Patrol && sq.PatrolStart.IsFinite() && sq.PatrolEnd.IsFinite())
        {
            var dest = sq.PatrolToEnd ? sq.PatrolEnd : sq.PatrolStart;
            float face = (dest - sq.AnchorPos).LengthSquared() > 0.04f ? (dest - sq.AnchorPos).Angle() : sq.AnchorFacing;
            world.IssueSquadMoveOrder(sq.Id, dest, face, false, false, false, true, false, true);
            if (sq.RouteFailed) ClearStandingOrder(sq);
        }
        else if (sq.ResumeOrderKind == OrderKind.Guard && sq.GuardAnchor.IsFinite())
        {
            var centroid = world.GetSquadCentroid(sq.Id);
            if (centroid.DistanceTo(sq.GuardAnchor) > GuardReturnDistM)
                world.IssueSquadMoveOrder(sq.Id, sq.GuardAnchor, sq.GuardFacing, false, false, false, true, false, true);
            else
            {
                Halt(world, sq, false);
                sq.HoldPosition = false;
                sq.FinalFacing = sq.GuardFacing;
                sq.TargetFacing = sq.GuardFacing;
            }
            if (sq.RouteFailed) ClearStandingOrder(sq);
            else sq.OrderKind = OrderKind.Guard;
        }
        else
        {
            Halt(world, sq, false);
        }
    }

    private static void StepRest(BattleWorld world, Squad sq, float dt)
    {
        var k = world.Kernel;
        // LastCombatTime also advances when an arrow fired before resting hits its target.
        // Only incoming damage, a casualty or actual engagement should interrupt recovery.
        var orders = sq.Orders;
        orders.ReserveRestSlots(sq.SoldierIds.Count);
        bool interrupted = false;
        int alive = 0;
        for (int i = 0; i < sq.SoldierIds.Count; ++i)
        {
            int sid = sq.SoldierIds[i];
            if (k.AliveArr[sid] == 0) continue;
            ++alive;
            var prev = orders.RestBaseline[i];
            if (k.EngagedIdArr[sid] >= 0 || (prev.Id == sid && k.HpArr[sid] < prev.Hp))
            {
                interrupted = true;
                break;
            }
        }
        if (interrupted || alive < orders.RestAlive)
        {
            sq.OrderKind = OrderKind.Hold;
            sq.HoldPosition = false;
            sq.IdleSleep = false;
            return;
        }

        sq.IdleSleep = false;
        orders.RestAlive = alive;
        bool hpChanged = false;
        float restBoost = world.Reputation?.RestRegenMultiplier ?? 1.0f;
        bool inFriendlyVillage = world.Villages?.GetFriendlyRestVillageNear(world, world.GetSquadCentroid(sq.Id)) != null;
        float stamMult = restBoost * (inFriendlyVillage ? VillageSystem.VillageStaminaRegenMult : 1.0f);
        float hpMult = restBoost * (inFriendlyVillage ? VillageSystem.VillageHpRegenMult : 1.0f);
        for (int i = 0; i < sq.SoldierIds.Count; ++i)
        {
            int sid = sq.SoldierIds[i];
            if (k.AliveArr[sid] == 0) continue;
            if (k.StaminaArr[sid] < 100.0f)
                k.StaminaArr[sid] = MathF.Min(100.0f, k.StaminaArr[sid] + RestStaminaRegenPerSec * stamMult * dt);
            float maxHp = k.GetSoldierMaxHp(sid);
            if (k.HpArr[sid] < maxHp)
            {
                k.HpArr[sid] = MathF.Min(maxHp, k.HpArr[sid] + maxHp * RestHpRegenFractionPerSec * hpMult * dt);
                hpChanged = true;
            }
            if (inFriendlyVillage)
            {
                if (k.SanityArr[sid] < 100.0f)
                    k.SanityArr[sid] = MathF.Min(100.0f, k.SanityArr[sid] + 1.6f * dt);
                if (world.MoraleEnabled && k.MoraleArr[sid] < 100.0f)
                    k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + VillageSystem.VillageMoraleRegenPerSec * dt);
            }
            orders.RestBaseline[i] = (sid, k.HpArr[sid]);
        }
        if (hpChanged) k.BumpViewVersion();
    }

    /// <summary>
    /// Places a squad into Camp Sleep (扎营休眠): halts movement, shrinks vision to 8m,
    /// rapidly restores SAN/Stamina/HP, and optionally detaches a 6-man awake sentry patrol.
    /// Returns the spawned sentry squad ID or -1 if none spawned.
    /// </summary>
    public static int StartCampSleep(BattleWorld world, Squad sq, bool spawnSentry = true)
    {
        if (world == null || sq == null || sq.IsDeserter) return -1;
        int alive = world.GetSquadAliveCount(sq.Id);
        if (alive <= 0) return -1;
        if (sq.OrderKind == OrderKind.Sleep) return -1;

        ClearStandingOrder(sq);
        Halt(world, sq, true);
        if (sq.TacticalRole == SquadTacticalRole.NightRaid || sq.TacticalRole == SquadTacticalRole.Scout)
            sq.TacticalRole = SquadTacticalRole.Standard;
        sq.OrderKind = OrderKind.Sleep;
        sq.HoldPosition = true;
        sq.IdleSleep = false;
        sq.SettleChecks = 0;

        int sentrySquadId = -1;
        if (spawnSentry && !sq.IsSentry && alive >= MinSquadSizeForAutoSentry)
        {
            var k = world.Kernel;
            var picked = new System.Collections.Generic.List<int>(AutoSentryCount);
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                if (world.Generals.GetGeneralBySoldierId(sid) != null) continue;
                picked.Add(sid);
                if (picked.Count >= AutoSentryCount) break;
            }
            if (picked.Count >= 4)
            {
                var fwd = Vector2.FromAngle(sq.AnchorFacing);
                var campPos = sq.AnchorPos;
                var sentryPt = campPos + fwd * SentryPatrolDistM;
                if (!world.IsPointTraversable(sentryPt, sq.Faction))
                    sentryPt = campPos + fwd.Orthogonal() * 9.0f;
                if (!world.IsPointTraversable(sentryPt, sq.Faction))
                    sentryPt = campPos;

                sentrySquadId = world.DetachSoldiersToNewSquad(picked, sentryPt, sq.AnchorFacing, false);
                var sentrySq = world.GetSquad(sentrySquadId);
                if (sentrySq != null)
                {
                    sentrySq.SentryForSquadId = sq.Id;
                    StartPatrol(world, sentrySq, sentryPt, false);
                }
            }
        }

        // Snapshot baseline after optional sentry detachment
        var kernel = world.Kernel;
        sq.Orders.ReserveRestSlots(sq.SoldierIds.Count);
        sq.Orders.RestAlive = 0;
        for (int i = 0; i < sq.SoldierIds.Count; ++i)
        {
            int sid = sq.SoldierIds[i];
            sq.Orders.RestBaseline[i] = (sid, kernel.HpArr[sid]);
            if (kernel.AliveArr[sid] != 0) ++sq.Orders.RestAlive;
        }
        return sentrySquadId;
    }

    /// <summary>
    /// Wakes a sleeping camp squad. If panicked (night/fog ambush before sentry warning),
    /// inflicts Camp Panic (营啸): -25 SAN, -22 Morale, and 8s combat disorder!
    /// </summary>
    public static void WakeFromSleep(BattleWorld world, Squad sq, bool panicked)
    {
        if (world == null || sq == null || sq.OrderKind != OrderKind.Sleep) return;
        sq.OrderKind = OrderKind.Hold;
        sq.HoldPosition = false;
        sq.IdleSleep = false;
        sq.SettleChecks = 0;

        if (panicked)
        {
            sq.CampPanicUntil = world.SimTime + SanitySystem.CampPanicDurationSec;
            var k = world.Kernel;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                k.SanityArr[sid] = MathF.Max(0.0f, k.SanityArr[sid] - SanitySystem.CampPanicSanityShock);
                if (world.MoraleEnabled)
                    world.MoraleSystem.ApplyShock(k, sid, SanitySystem.CampPanicMoraleShock);
                k.SetTimedScale(k.HandlesArr[sid], "camp_panic", SanitySystem.CampPanicCombatScale, sq.CampPanicUntil);
            }
            if (sq.Faction == FactionDefs.Player)
                world.PostTacticalNotice("敌军劫营！我军未及防备，突发营啸！");
        }
    }

    private static void StepSleepInterruptCheck(BattleWorld world, Squad sq)
    {
        var k = world.Kernel;
        var orders = sq.Orders;
        orders.ReserveRestSlots(sq.SoldierIds.Count);
        bool damaged = false;
        int alive = 0;
        for (int i = 0; i < sq.SoldierIds.Count; ++i)
        {
            int sid = sq.SoldierIds[i];
            if (k.AliveArr[sid] == 0) continue;
            ++alive;
            var prev = orders.RestBaseline[i];
            if (k.EngagedIdArr[sid] >= 0 || (prev.Id == sid && k.HpArr[sid] < prev.Hp - 0.01f))
            {
                damaged = true;
                break;
            }
        }
        if (damaged || alive < orders.RestAlive)
        {
            WakeFromSleep(world, sq, panicked: true);
            return;
        }
        orders.RestAlive = alive;
        for (int i = 0; i < sq.SoldierIds.Count; ++i)
        {
            int sid = sq.SoldierIds[i];
            orders.RestBaseline[i] = (sid, k.HpArr[sid]);
        }
    }

    private static void StepPlayerSkirmish(BattleWorld world, Squad sq)
    {
        if (sq.UnitType != UnitDefs.Archer || sq.ForceMarch || sq.AttackId >= 0) return;
        if (world.SimTime < sq.NextOrderScan) return;
        sq.NextOrderScan = world.SimTime + 0.65f;

        var myPos = world.GetSquadCentroid(sq.Id);
        float bestSq = SkirmishThreatDistM * SkirmishThreatDistM;
        Vector2 threatPos = Vector2.Inf;
        foreach (var other in world.Squads)
        {
            if (!other.SimActive || !world.Diplomacy.IsHostile(sq.Faction, other.Faction) || world.GetSquadAliveCount(other.Id) <= 0)
                continue;
            var vis = VisibleCenter(world, other.Id);
            if (!vis.IsFinite()) continue;
            float dSq = myPos.DistanceSquaredTo(vis);
            if (dSq < bestSq) { bestSq = dSq; threatPos = vis; }
        }
        if (!threatPos.IsFinite()) return;

        var away = myPos - threatPos;
        if (away.LengthSquared() < 0.01f) away = -Vector2.FromAngle(sq.AnchorFacing);
        else away = away.Normalized();
        var retreat = myPos + away * SkirmishRetreatDistM;
        if (!world.IsPointTraversable(retreat, sq.Faction))
        {
            retreat = myPos + away.Rotated(0.65f) * (SkirmishRetreatDistM * 0.8f);
            if (!world.IsPointTraversable(retreat, sq.Faction))
                retreat = myPos + away.Rotated(-0.65f) * (SkirmishRetreatDistM * 0.8f);
        }
        if (world.IsPointTraversable(retreat, sq.Faction))
        {
            float faceEnemy = (threatPos - retreat).Angle();
            world.IssueSquadMoveOrder(sq.Id, retreat, faceEnemy, false, false, false, true, false, true);
        }
    }

    private static void StepPlayerScout(BattleWorld world, Squad sq)
    {
        if (sq.IsDeserter || sq.IsCourier || sq.IsBaggageTrain || sq.IsGrainConvoy || sq.IsSleeping || sq.OrderKind == OrderKind.Rest)
            return;
        if (world.SimTime < sq.NextOrderScan) return;
        sq.NextOrderScan = world.SimTime + 0.30f;

        var myPos = world.GetSquadCentroid(sq.Id);
        bool isCav = sq.UnitType == UnitDefs.Cavalry;
        float threatRadius = isCav ? ScoutThreatRadiusCavM : ScoutThreatRadiusFootM;
        float threatRadiusSq = threatRadius * threatRadius;

        // 1. High-priority evasion: detect any hostile enemy nearby & break away cleanly to preserve strength!
        Vector2 repulse = Vector2.Zero;
        float closestSq = float.PositiveInfinity;
        bool underFire = (world.SimTime - sq.LastUnderArrowFireAt) <= 2.5f;
        bool anyEngaged = false;
        var k = world.Kernel;
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0 && k.EngagedIdArr[sid] >= 0) { anyEngaged = true; break; }

        foreach (var other in world.Squads)
        {
            if (other.Id == sq.Id || !other.SimActive || other.IsDeserter) continue;
            if (!world.Diplomacy.IsHostile(sq.Faction, other.Faction) || world.GetSquadAliveCount(other.Id) <= 0) continue;
            var op = world.GetSquadCentroid(other.Id);
            float dSq = myPos.DistanceSquaredTo(op);
            if (dSq > threatRadiusSq) continue;
            if (dSq < closestSq) closestSq = dSq;
            var diff = myPos - op;
            float d = MathF.Max(1.0f, diff.Length());
            repulse += (diff / d) * (threatRadius / d);
        }

        if (repulse.LengthSquared() > 0.0001f || anyEngaged || underFire)
        {
            sq.AttackId = -1;
            sq.ScoutEvadeUntil = world.SimTime + 3.0f;
            var away = repulse.LengthSquared() > 0.0001f ? repulse.Normalized() : -Vector2.FromAngle(sq.AnchorFacing);

            // Slight bias toward friendly Commander when escaping so scouts don't run into deep enemy rear
            if (world.Generals.TryGetPlayerAvatarPos(world, out var avPos) && avPos.DistanceSquaredTo(myPos) > 100.0f)
            {
                var toHome = (avPos - myPos).Normalized();
                if (toHome.Dot(away) > -0.35f) away = (away * 0.80f + toHome * 0.20f).Normalized();
            }

            float[] angles = { 0.0f, 0.52f, -0.52f, 1.05f, -1.05f, 1.65f, -1.65f };
            Vector2 bestEsc = Vector2.Inf;
            float bestEscScore = float.NegativeInfinity;
            foreach (float ang in angles)
            {
                var dir = away.Rotated(ang);
                var cand = myPos + dir * ScoutEvadeDistM;
                if (world.IsInfiniteWorld && !world.NavGrid.IsPointInsideWindow(cand, 6.0f))
                    cand = myPos + dir * 20.0f;
                if (!world.IsPointTraversable(cand, sq.Faction)) continue;
                float waterPen = (world.Terrain != null && !world.Terrain.IsFlat && world.Terrain.GetWaterDepth(cand) > TerrainField.ShallowWaterMin) ? -40.0f : 0.0f;
                float score = dir.Dot(away) * 30.0f + waterPen;
                if (score > bestEscScore) { bestEscScore = score; bestEsc = cand; }
            }

            if (bestEsc.IsFinite())
            {
                sq.ScoutHeading = (bestEsc - myPos).Normalized();
                bool closeDanger = anyEngaged || underFire || closestSq <= ScoutSprintThreatDistM * ScoutSprintThreatDistM;
                bool wantSprint = closeDanger && sq.StaminaAvg >= StaminaSystem.SprintStartMinSquad;
                world.IssueSquadMoveOrder(sq.Id, bestEsc, sq.ScoutHeading.Angle(), forceMarch: true, sprint: wantSprint);
                foreach (int sid in sq.SoldierIds)
                    if (k.AliveArr[sid] != 0) k.EngagedIdArr[sid] = -1;
            }
            return;
        }

        // 2. Safe to explore: if idle / arrived / failed route, pick best unexplored frontier!
        bool arrived = !sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length;
        bool needNewLeg = arrived || sq.RouteFailed || sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) <= 25.0f;
        if (!needNewLeg || world.SimTime < sq.ScoutEvadeUntil) return;

        if (sq.ScoutHeading.LengthSquared() < 0.01f)
            sq.ScoutHeading = Vector2.FromAngle(sq.AnchorFacing);
        else
            sq.ScoutHeading = sq.ScoutHeading.Normalized();

        var vs = world.VisionSystem;
        float[] radii = { 34.0f, 62.0f, 92.0f };
        Vector2 bestGoal = Vector2.Inf;
        float bestScore = float.NegativeInfinity;

        for (int ri = 0; ri < radii.Length; ri++)
        {
            float r = radii[ri];
            for (int i = 0; i < 12; i++)
            {
                float ang = i * (Mathf.Tau / 12.0f) + (sq.Id * 0.37f);
                var dir = new Vector2(MathF.Cos(ang), MathF.Sin(ang));
                var cand = myPos + dir * r;
                if (world.IsInfiniteWorld && !world.NavGrid.IsPointInsideWindow(cand, 8.0f)) continue;
                if (!world.IsPointTraversable(cand, sq.Faction)) continue;

                float score = dir.Dot(sq.ScoutHeading) * 14.0f - ri * 6.0f;
                if (vs != null)
                {
                    if (!vs.IsExploredWorld(cand)) score += 100.0f;
                    // Reward large dark frontiers nearby
                    if (!vs.IsExploredWorld(cand + dir * 18.0f)) score += 28.0f;
                    if (!vs.IsExploredWorld(cand + dir.Orthogonal() * 16.0f)) score += 14.0f;
                }
                if (world.Terrain != null && !world.Terrain.IsFlat)
                {
                    if (world.Terrain.GetWaterDepth(cand) > TerrainField.ShallowWaterMin) score -= 45.0f;
                    if (world.Terrain.RoadSpeed(cand) > 1.04f) score += 10.0f;
                }

                // Strongly avoid heading near any hostile squad
                foreach (var other in world.Squads)
                {
                    if (!other.SimActive || !world.Diplomacy.IsHostile(sq.Faction, other.Faction) || world.GetSquadAliveCount(other.Id) <= 0) continue;
                    if (cand.DistanceSquaredTo(other.AnchorPos) < 52.0f * 52.0f) { score -= 140.0f; break; }
                }

                if (score > bestScore) { bestScore = score; bestGoal = cand; }
            }
        }

        if (bestGoal.IsFinite())
        {
            sq.ScoutHeading = (bestGoal - myPos).Normalized();
            // Cruise at normal pace so stamina stays high for sudden sprint evasion!
            world.IssueSquadMoveOrder(sq.Id, bestGoal, sq.ScoutHeading.Angle(), forceMarch: false, sprint: false);
        }
    }

    public static void Step(BattleWorld world, float dt = BattleWorld.FixedDt)
    {
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive) continue;

            if (sq.OrderKind == OrderKind.Sleep)
            {
                StepSleepInterruptCheck(world, sq);
                continue;
            }

            if (sq.Faction == 0 && sq.OrderKind == OrderKind.Rest)
            {
                StepRest(world, sq, dt);
                continue;
            }

            if (sq.Faction == 0 && sq.TacticalRole == SquadTacticalRole.Scout)
            {
                StepPlayerScout(world, sq);
                continue;
            }

            if (sq.Faction == 0 && sq.TacticalRole == SquadTacticalRole.Skirmish)
                StepPlayerSkirmish(world, sq);

            if (sq.Faction == 0 && sq.AttackId >= 0)
            {
                var enemyPos = VisibleCenter(world, sq.AttackId);
                if (sq.AutoEngaging && sq.ResumeOrderKind != OrderKind.Hold)
                {
                    var centroid = world.GetSquadCentroid(sq.Id);
                    var leashCenter = ComputeLeashCenter(sq, centroid);
                    float maxLeash = sq.GuardRadius + LeashReleaseMarginM;
                    if (!enemyPos.IsFinite()
                        || leashCenter.DistanceSquaredTo(enemyPos) > maxLeash * maxLeash
                        || leashCenter.DistanceSquaredTo(centroid) > maxLeash * maxLeash)
                    {
                        ResumeStandingOrder(world, sq);
                        continue;
                    }
                }
                Pursue(world, sq, enemyPos);
                continue;
            }

            if (world.NavGrid.Planner.HasDeferredOrders && world.NavGrid.Planner.IsOrderDeferred(sq.Id)) continue;

            if (sq.Faction == 0 && (sq.OrderKind == OrderKind.Patrol || sq.OrderKind == OrderKind.Guard))
            {
                // Let BattleWorld consume the next explicit leg before scanning or turning back.
                bool arrived = !sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length;
                if (arrived && sq.Orders.HasPending) continue;
                if (!arrived && world.SimTime < sq.NextOrderScan) continue;
                var centroid = world.GetSquadCentroid(sq.Id);

                if (world.SimTime >= sq.NextOrderScan)
                {
                    sq.NextOrderScan = world.SimTime + 0.35f;
                    var leashCenter = ComputeLeashCenter(sq, centroid);
                    int threatId = FindNearestVisibleEnemyWithinLeash(world, sq, leashCenter, sq.GuardRadius);
                    if (threatId >= 0)
                    {
                        sq.AutoEngaging = true;
                        Attack(world, sq, threatId, false, false, null, default, true);
                        continue;
                    }
                }

                if (sq.OrderKind == OrderKind.Patrol && sq.PatrolStart.IsFinite() && sq.PatrolEnd.IsFinite())
                {
                    var legGoal = sq.PatrolToEnd ? sq.PatrolEnd : sq.PatrolStart;
                    if (arrived && centroid.DistanceTo(legGoal) <= PatrolArriveRadiusM)
                    {
                        sq.PatrolToEnd = !sq.PatrolToEnd;
                        var nextGoal = sq.PatrolToEnd ? sq.PatrolEnd : sq.PatrolStart;
                        float face = (nextGoal - centroid).LengthSquared() > 0.04f ? (nextGoal - centroid).Angle() : sq.AnchorFacing;
                        world.IssueSquadMoveOrder(sq.Id, nextGoal, face, false, false, false, true, false, true);
                        if (sq.RouteFailed) ClearStandingOrder(sq);
                    }
                }
                else if (sq.OrderKind == OrderKind.Guard && sq.GuardAnchor.IsFinite())
                {
                    if (arrived && centroid.DistanceTo(sq.GuardAnchor) > GuardReturnDistM)
                    {
                        world.IssueSquadMoveOrder(sq.Id, sq.GuardAnchor, sq.GuardFacing, false, false, false, true, false, true);
                        if (sq.RouteFailed) ClearStandingOrder(sq);
                    }
                }
                continue;
            }

            if (sq.OrderKind == OrderKind.Move && !sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length)
                sq.OrderKind = OrderKind.Hold;
            else if (sq.ForceMarch && !sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length)
            {
                float radius = MathF.Max(2.0f, sq.RallyMarch ? sq.RallyParkRadius * 0.75f : 2.0f);
                if (world.GetSquadCentroid(sq.Id).DistanceTo(sq.TargetPos) <= radius)
                {
                    sq.ForceMarch = false;
                    sq.Sprint = false;
                    sq.OrderKind = OrderKind.Hold;
                }
            }
        }
    }
}
