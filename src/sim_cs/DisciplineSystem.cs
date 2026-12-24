using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Phase 3 Gradual Morale Collapse, Real Physical Deserters, Surrender &amp; Provost Discipline.
/// Instead of an entire squad instantaneously becoming uncontrollable, low morale gradually detaches
/// physical fleeing deserter sub-squads while loyal soldiers remain 100% controllable.
/// Deserters must be physically caught (<= CaptureRadiusM) by manual pursuit or an assigned Provost squad.
/// </summary>
public sealed class DisciplineSystem
{
    public enum DisciplinePolicy
    {
        Lenient = 0, // 怀柔放任：不自动追捕逃兵；脱逃士兵部分流回营地随军
        Rally = 1,   // 督战收容：督战队自动追捕逃兵并押回归队（+8 士气）
        Execute = 2, // 严刑正法：督战队自动追捕并就地正法（+24 士气、18s 禁逃、仁义 -6）
    }

    public readonly record struct DisciplinePulse(Vector2 Pos, float TimeSec, bool IsExecute);

    // ── Morale & Desertion Thresholds (reported verbatim to the player) ──
    public const float ShakenMorale = 55.0f;
    public const float DesertionMorale = 38.0f;
    public const float CollapseMorale = 15.0f;
    public const float CasualtyRatioThreshold = 0.25f;
    public const float CasualtyPressurePer10Pct = -0.65f;
    public const float ArrowSuppressionMoraleDrain = -1.60f;
    public const float LowSanityMoraleDrain = -1.20f;
    public const float LowStaminaMoraleDrain = -0.80f;

    public const float DesertionIntervalSec = 3.2f;
    public const float CollapseDesertionIntervalSec = 1.8f;
    public const int MinSquadAliveForDesertion = 4;
    public const float SurrenderEnemyRadiusM = 14.0f;
    public const float SurrenderOutnumberRatio = 2.0f;

    // ── Physical Chase, Capture, Rally & Execution Thresholds ──
    public const float CaptureRadiusM = 5.5f;
    public const float ProvostSenseRadiusM = 46.0f;
    public const float ExecutionMoraleRadiusM = 48.0f;
    public const float ExecutionMoraleBoost = 24.0f;
    public const float ExecutionNoDesertSec = 18.0f;
    public const float ExecutionAlignmentCost = -6.0f;
    public const float ExecutionRenownGain = 1.5f;
    public const float ExecutionSanityShock = -5.0f;
    public const float RallyMoraleRadiusM = 36.0f;
    public const float RallyMoraleBoost = 8.0f;
    public const float EscapeDespawnDistM = 115.0f;

    public DisciplinePolicy PlayerPolicy { get; set; } = DisciplinePolicy.Rally;
    public bool Enabled { get; set; } = true;
    public int TotalDesertersSpawned { get; private set; }
    public int TotalDesertersRallied { get; private set; }
    public int TotalDesertersExecuted { get; private set; }
    public int TotalSurrendered { get; private set; }
    public readonly List<DisciplinePulse> Pulses = new();

    private float _accum;
    private const float StepIntervalSec = 0.35f;

    public void Reset()
    {
        PlayerPolicy = DisciplinePolicy.Rally;
        Enabled = true;
        TotalDesertersSpawned = 0;
        TotalDesertersRallied = 0;
        TotalDesertersExecuted = 0;
        TotalSurrendered = 0;
        Pulses.Clear();
        _accum = 0.0f;
    }

    public static string PolicyNameCn(DisciplinePolicy p) => p switch
    {
        DisciplinePolicy.Lenient => "怀柔放任",
        DisciplinePolicy.Execute => "严刑正法",
        _ => "督战收容",
    };

    public void CyclePlayerPolicy()
    {
        PlayerPolicy = (DisciplinePolicy)(((int)PlayerPolicy + 1) % 3);
    }

    public void Step(BattleWorld world, float dt)
    {
        if (!Enabled || world == null || !world.MoraleEnabled) return;
        _accum += dt;
        if (_accum < StepIntervalSec) return;
        float stepDt = _accum;
        _accum = 0.0f;

        float now = world.SimTime;
        // Prune expired visual pulses
        for (int i = Pulses.Count - 1; i >= 0; i--)
            if (now - Pulses[i].TimeSec > 2.2f) Pulses.RemoveAt(i);

        // Snapshot squads list since detaching deserters appends new squads
        var snapshot = new List<Squad>(world.Squads);
        foreach (var sq in snapshot)
        {
            if (sq == null || !sq.SimActive || FactionDefs.IsNonCombatant(sq.Faction)) continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            if (alive <= 0) continue;

            if (sq.IsDeserter)
            {
                StepDeserterSquad(world, sq, alive, now);
                continue;
            }

            // Track peak strength for casualty ratio calculation
            if (alive > sq.PeakLivingCount) sq.PeakLivingCount = alive;

            // Apply gradual morale pressures (casualty ratio, arrow suppression, low SAN, low stamina)
            ApplyContinuousMoralePressures(world, sq, alive, stepDt, now);

            // Check deserter detachment or surrounded surrender (Loyal Bodyguards, Baggage Train & Convoys never desert!)
            if (!sq.IsBodyguard && !sq.IsBaggageTrain && !sq.IsGrainConvoy && sq.MoraleAvg < DesertionMorale && now >= sq.NoDesertUntil)
                TryDesertOrSurrender(world, sq, alive, now);

            // Handle manual or automatic Provost chase & physical interception
            StepChaserAndProvost(world, sq, now);
        }
    }

    private static void ApplyContinuousMoralePressures(BattleWorld world, Squad sq, int alive, float stepDt, float now)
    {
        float drainRate = 0.0f;

        if (sq.PeakLivingCount >= 6)
        {
            float lossRatio = 1.0f - (float)alive / sq.PeakLivingCount;
            if (lossRatio > CasualtyRatioThreshold)
                drainRate += ((lossRatio - CasualtyRatioThreshold) / 0.10f) * CasualtyPressurePer10Pct;
        }

        if (now - sq.LastUnderArrowFireAt <= 3.5f)
            drainRate += ArrowSuppressionMoraleDrain;

        if (sq.SanityAvg < SanitySystem.SanityFrayedMin)
            drainRate += LowSanityMoraleDrain;

        if (sq.StaminaAvg < 20.0f)
            drainRate += LowStaminaMoraleDrain;

        if (drainRate >= -0.001f) return;
        if (sq.IsBodyguard) drainRate *= 0.45f; // Royal bodyguards are fiercely loyal & resilient

        var k = world.Kernel;
        float delta = drainRate * stepDt;
        float sum = 0.0f;
        int cnt = 0;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            k.MoraleArr[sid] = Math.Clamp(k.MoraleArr[sid] + delta, 0.0f, 100.0f);
            if (k.MoraleArr[sid] < ShakenMorale && k.MoraleStateArr[sid] == MoraleDefs.Steady)
                k.MoraleStateArr[sid] = MoraleDefs.Shaken;
            sum += k.MoraleArr[sid];
            cnt++;
        }
        if (cnt > 0) sq.MoraleAvg = sum / cnt;
    }

    private void TryDesertOrSurrender(BattleWorld world, Squad sq, int alive, float now)
    {
        // Check surrender under collapse + encirclement
        if (sq.MoraleAvg < CollapseMorale)
        {
            int nearbyHostiles = CountHostilesNear(world, sq.Faction, sq.AnchorPos, SurrenderEnemyRadiusM);
            if (nearbyHostiles >= Math.Max(6, (int)MathF.Ceiling(alive * SurrenderOutnumberRatio)))
            {
                TriggerSquadSurrender(world, sq, alive);
                return;
            }
        }

        if (alive < MinSquadAliveForDesertion) return;
        if (now < sq.NextDesertCheckAt) return;

        bool collapsing = sq.MoraleAvg < CollapseMorale;
        sq.NextDesertCheckAt = now + (collapsing ? CollapseDesertionIntervalSec : DesertionIntervalSec);

        int detachCount = collapsing ? Math.Min(3, alive - 2) : Math.Min(2, alive - 3);
        if (detachCount <= 0) return;

        var k = world.Kernel;
        var candidates = new List<(int Sid, float Score)>();
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            if (world.Generals.GetGeneralBySoldierId(sid) != null) continue; // Generals never desert
            float hpRatio = k.HpArr[sid] / MathF.Max(1.0f, k.GetSoldierMaxHp(sid));
            // Lower rank, lower morale, and wounded soldiers desert first
            float score = k.MoraleArr[sid] + k.RankArr[sid] * 14.0f + hpRatio * 18.0f;
            candidates.Add((sid, score));
        }
        if (candidates.Count < detachCount) return;
        candidates.Sort((a, b) => a.Score.CompareTo(b.Score));

        var deserterSids = new List<int>(detachCount);
        for (int i = 0; i < detachCount; i++) deserterSids.Add(candidates[i].Sid);

        // Compute flee direction away from nearest hostile
        var squadPos = world.GetSquadCentroid(sq.Id);
        var fleeDir = ComputeFleeDirection(world, sq.Faction, squadPos);
        var fleeGoal = squadPos + fleeDir * 48.0f;
        if (!world.IsPointTraversable(fleeGoal, sq.Faction))
            fleeGoal = squadPos + fleeDir * 22.0f;

        // Try to join an existing nearby same-origin deserter band first to keep squad count tidy!
        Squad existingDeserter = FindNearbyDeserterBand(world, sq.Faction, squadPos, 16.0f);
        int desId = world.DetachSoldiersToNewSquad(deserterSids, fleeGoal, fleeDir.Angle(), hasMoveOrder: false);
        var desSq = world.GetSquad(desId);
        if (desSq == null) return;

        desSq.IsDeserter = true;
        desSq.OriginFaction = sq.Faction;
        desSq.OriginSquadId = sq.Id;
        desSq.TacticalRole = SquadTacticalRole.Standard;
        desSq.PeakLivingCount = detachCount;

        if (existingDeserter != null && existingDeserter.Id != desSq.Id)
        {
            int mergedId = world.MergeSquads(new[] { existingDeserter.Id, desSq.Id });
            var merged = world.GetSquad(mergedId);
            if (merged != null)
            {
                merged.IsDeserter = true;
                merged.OriginFaction = sq.Faction;
                merged.OriginSquadId = sq.Id;
                desSq = merged;
            }
        }

        // Order deserter band to sprint/force-march away
        world.IssueSquadMoveOrder(desSq.Id, fleeGoal, fleeDir.Angle(), forceMarch: true, append: false, rallyMode: true, sprint: true);
        TotalDesertersSpawned += detachCount;

        if (sq.Faction == FactionDefs.Player)
            world.PostTacticalNotice($"部众士气低落，{detachCount} 名士兵脱队溃逃！（可右键追捕或指定督战队）");
    }

    private void TriggerSquadSurrender(BattleWorld world, Squad sq, int alive)
    {
        var k = world.Kernel;
        int fac = sq.Faction;
        var pos = world.GetSquadCentroid(sq.Id);

        if (fac == FactionDefs.Player)
        {
            // Player's encircled collapsed squad surrenders to enemy
            foreach (int sid in sq.SoldierIds)
                if (k.AliveArr[sid] != 0) k.KillSoldier(k.HandlesArr[sid]);
            world.PostTacticalNotice($"被围困的 {alive} 名我军士气崩溃，被迫放下兵器投降！");
        }
        else
        {
            // Enemy squad surrenders to player — emit prisoner capture event if player is nearby!
            foreach (int sid in sq.SoldierIds)
                if (k.AliveArr[sid] != 0) k.KillSoldier(k.HandlesArr[sid]);
            world.PrisonersCaptured?.Invoke(new ParleySystem.PendingPrisonerEvent
            {
                Faction = fac,
                UnitType = sq.UnitType == UnitDefs.Mixed ? UnitDefs.Infantry : sq.UnitType,
                Count = alive,
                Pos = pos,
            });
            world.PostTacticalNotice($"敌军 {alive} 人士气彻底崩溃，缴械投降！");
        }
        TotalSurrendered += alive;
        world.RefreshPopulation();
        world.MarkDeathDirty();
    }

    private void StepDeserterSquad(BattleWorld world, Squad desSq, int alive, float now)
    {
        var pos = world.GetSquadCentroid(desSq.Id);
        float nearestHostileDist = NearestHostileDist(world, desSq.OriginFaction, pos);

        // If escaped far beyond battlefield, despawn deserters
        if (nearestHostileDist > EscapeDespawnDistM)
        {
            var k = world.Kernel;
            foreach (int sid in desSq.SoldierIds)
                if (k.AliveArr[sid] != 0) k.KillSoldier(k.HandlesArr[sid]);
            if (desSq.OriginFaction == FactionDefs.Player && PlayerPolicy == DisciplinePolicy.Lenient)
            {
                int followers = Math.Max(1, alive / 2);
                world.Reputation.AddCampFollowers(followers);
                world.PostTacticalNotice($"脱逃士兵已远遁，因怀柔宽待，{followers} 人流散后归入随军民夫。");
            }
            world.RefreshPopulation();
            world.MarkDeathDirty();
            return;
        }

        // Keep fleeing if stalled or reached previous leg
        bool needMove = !desSq.HasLongGoal && desSq.PathIndex >= desSq.PathWaypoints.Length;
        if (needMove)
        {
            var fleeDir = ComputeFleeDirection(world, desSq.OriginFaction, pos);
            var goal = pos + fleeDir * 36.0f;
            if (!world.IsPointTraversable(goal, desSq.OriginFaction))
                goal = pos + fleeDir.Rotated(0.55f) * 20.0f;
            if (world.IsPointTraversable(goal, desSq.OriginFaction))
                world.IssueSquadMoveOrder(desSq.Id, goal, fleeDir.Angle(), forceMarch: true, append: false, rallyMode: true, sprint: desSq.StaminaAvg > 25.0f);
        }
    }

    private void StepChaserAndProvost(BattleWorld world, Squad sq, float now)
    {
        if (sq.IsSleeping) return;

        // 1. Check active manual chase target
        if (sq.ChaseDeserterSquadId >= 0)
        {
            var target = world.GetSquad(sq.ChaseDeserterSquadId);
            if (target == null || !target.IsDeserter || world.GetSquadAliveCount(target.Id) <= 0)
            {
                sq.ChaseDeserterSquadId = -1;
            }
            else
            {
                var myPos = world.GetSquadCentroid(sq.Id);
                var desPos = world.GetSquadCentroid(target.Id);
                if (myPos.DistanceTo(desPos) <= CaptureRadiusM)
                {
                    ResolveDeserterCapture(world, sq, target, sq.ChaseDeserterExecute);
                    sq.ChaseDeserterSquadId = -1;
                    return;
                }
                // Refresh pursuit goal if deserter moved
                if (sq.TargetPos.DistanceSquaredTo(desPos) > 12.0f || (!sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length))
                    world.IssueSquadMoveOrder(sq.Id, desPos, (desPos - myPos).Angle(), forceMarch: true, append: false, rallyMode: true);
                return;
            }
        }

        // 2. Automatic Provost interception
        bool isAutoProvost = false;
        bool executeMode = false;
        if (sq.Faction == FactionDefs.Player)
        {
            if (sq.IsProvost && PlayerPolicy != DisciplinePolicy.Lenient)
            {
                isAutoProvost = true;
                executeMode = PlayerPolicy == DisciplinePolicy.Execute;
            }
        }
        else if ((sq.Faction == FactionDefs.Imperial || sq.Faction == FactionDefs.Warlord)
                 && sq.AttackId < 0 && !sq.EnemyWithinMelee)
        {
            isAutoProvost = true;
            executeMode = sq.Faction == FactionDefs.Imperial;
        }

        if (!isAutoProvost) return;

        var bestDes = FindNearbyDeserterBand(world, sq.Faction, world.GetSquadCentroid(sq.Id), ProvostSenseRadiusM);
        if (bestDes == null) return;

        var provPos = world.GetSquadCentroid(sq.Id);
        var dPos = world.GetSquadCentroid(bestDes.Id);
        if (provPos.DistanceTo(dPos) <= CaptureRadiusM)
        {
            ResolveDeserterCapture(world, sq, bestDes, executeMode);
            return;
        }
        sq.ChaseDeserterSquadId = bestDes.Id;
        sq.ChaseDeserterExecute = executeMode;
        world.IssueSquadMoveOrder(sq.Id, dPos, (dPos - provPos).Angle(), forceMarch: true, append: false, rallyMode: true);
    }

    /// <summary>
    /// Resolves physical capture of a fleeing deserter squad once a loyal squad closes within CaptureRadiusM.
    /// </summary>
    public void ResolveDeserterCapture(BattleWorld world, Squad captor, Squad deserter, bool execute)
    {
        if (world == null || captor == null || deserter == null || !deserter.IsDeserter) return;
        int desAlive = world.GetSquadAliveCount(deserter.Id);
        if (desAlive <= 0) return;

        var k = world.Kernel;
        var pos = world.GetSquadCentroid(deserter.Id);
        float now = world.SimTime;

        if (execute)
        {
            // Execute deserters on the spot with blood VFX!
            foreach (int sid in deserter.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                world.BleedVfxRequested?.Invoke(world, sid, Vector2.Right, true);
                k.KillSoldier(k.HandlesArr[sid]);
            }
            TotalDesertersExecuted += desAlive;
            Pulses.Add(new DisciplinePulse(pos, now, IsExecute: true));

            // Extreme morale stabilization + 18s anti-desertion window across nearby friendly squads
            float rSq = ExecutionMoraleRadiusM * ExecutionMoraleRadiusM;
            foreach (var ally in world.Squads)
            {
                if (ally.Faction != captor.Faction || ally.IsDeserter || world.GetSquadAliveCount(ally.Id) <= 0) continue;
                if (world.GetSquadCentroid(ally.Id).DistanceSquaredTo(pos) > rSq) continue;
                ally.NoDesertUntil = MathF.Max(ally.NoDesertUntil, now + ExecutionNoDesertSec);
                float mSum = 0.0f;
                int mCnt = 0;
                foreach (int sid in ally.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    k.MoraleArr[sid] = Math.Clamp(k.MoraleArr[sid] + ExecutionMoraleBoost, 0.0f, 100.0f);
                    k.SanityArr[sid] = Math.Clamp(k.SanityArr[sid] + ExecutionSanityShock, 0.0f, 100.0f);
                    if (k.MoraleArr[sid] >= MoraleDefs.ShakenExit)
                        k.MoraleStateArr[sid] = MoraleDefs.Steady;
                    mSum += k.MoraleArr[sid];
                    mCnt++;
                }
                if (mCnt > 0) ally.MoraleAvg = mSum / mCnt;
            }

            if (captor.Faction == FactionDefs.Player)
            {
                world.Reputation.AddAlignment(ExecutionAlignmentCost);
                world.Reputation.AddRenown(ExecutionRenownGain);
                world.PostTacticalNotice($"已将 {desAlive} 名逃兵就地正法！周边友军士气 +{ExecutionMoraleBoost:0}，{ExecutionNoDesertSec:0}秒内无人敢逃（仁义 {ExecutionAlignmentCost:0}）");
            }
            world.RefreshPopulation();
            world.MarkDeathDirty();
        }
        else
        {
            // Rally & reintegrate caught deserters back into origin or captor squad
            deserter.IsDeserter = false;
            foreach (int sid in deserter.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                k.MoraleArr[sid] = Math.Clamp(MathF.Max(k.MoraleArr[sid], 48.0f) + RallyMoraleBoost, 0.0f, 100.0f);
                k.MoraleStateArr[sid] = MoraleDefs.Shaken;
            }
            var targetJoin = world.GetSquad(deserter.OriginSquadId);
            if (targetJoin == null || targetJoin.IsDeserter || world.GetSquadAliveCount(targetJoin.Id) <= 0
                || world.GetSquadCentroid(targetJoin.Id).DistanceTo(pos) > 45.0f)
                targetJoin = captor;

            if (targetJoin != null && targetJoin.Id != deserter.Id)
                world.MergeSquads(new[] { targetJoin.Id, deserter.Id });

            TotalDesertersRallied += desAlive;
            Pulses.Add(new DisciplinePulse(pos, now, IsExecute: false));

            float rSq = RallyMoraleRadiusM * RallyMoraleRadiusM;
            foreach (var ally in world.Squads)
            {
                if (ally.Faction != captor.Faction || ally.IsDeserter || world.GetSquadAliveCount(ally.Id) <= 0) continue;
                if (world.GetSquadCentroid(ally.Id).DistanceSquaredTo(pos) > rSq) continue;
                float mSum = 0.0f;
                int mCnt = 0;
                foreach (int sid in ally.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    k.MoraleArr[sid] = Math.Clamp(k.MoraleArr[sid] + RallyMoraleBoost, 0.0f, 100.0f);
                    mSum += k.MoraleArr[sid];
                    mCnt++;
                }
                if (mCnt > 0) ally.MoraleAvg = mSum / mCnt;
            }

            if (captor.Faction == FactionDefs.Player)
                world.PostTacticalNotice($"已追回 {desAlive} 名逃兵并收容归队，周边士气 +{RallyMoraleBoost:0}");
        }
    }

    private static Squad FindNearbyDeserterBand(BattleWorld world, int originFaction, Vector2 pos, float maxDistM)
    {
        float bestSq = maxDistM * maxDistM;
        Squad best = null;
        foreach (var sq in world.Squads)
        {
            if (!sq.IsDeserter || sq.OriginFaction != originFaction || world.GetSquadAliveCount(sq.Id) <= 0) continue;
            float dSq = world.GetSquadCentroid(sq.Id).DistanceSquaredTo(pos);
            if (dSq < bestSq) { bestSq = dSq; best = sq; }
        }
        return best;
    }

    private static int CountHostilesNear(BattleWorld world, int faction, Vector2 pos, float radiusM)
    {
        float rSq = radiusM * radiusM;
        int count = 0;
        var k = world.Kernel;
        int n = k.SoldierSlots;
        for (int i = 0; i < n; i++)
        {
            if (k.AliveArr[i] == 0 || !world.Diplomacy.IsHostile(faction, k.FactionArr[i])) continue;
            float dx = k.PosXArr[i] - pos.X, dy = k.PosYArr[i] - pos.Y;
            if (dx * dx + dy * dy <= rSq) count++;
        }
        return count;
    }

    private static float NearestHostileDist(BattleWorld world, int faction, Vector2 pos)
    {
        float bestSq = float.PositiveInfinity;
        foreach (var sq in world.Squads)
        {
            if (sq.IsDeserter || !world.Diplomacy.IsHostile(faction, sq.Faction) || world.GetSquadAliveCount(sq.Id) <= 0)
                continue;
            float dSq = world.GetSquadCentroid(sq.Id).DistanceSquaredTo(pos);
            if (dSq < bestSq) bestSq = dSq;
        }
        return float.IsFinite(bestSq) ? MathF.Sqrt(bestSq) : 999.0f;
    }

    private static Vector2 ComputeFleeDirection(BattleWorld world, int faction, Vector2 pos)
    {
        var awaySum = Vector2.Zero;
        foreach (var sq in world.Squads)
        {
            if (sq.IsDeserter || !world.Diplomacy.IsHostile(faction, sq.Faction) || world.GetSquadAliveCount(sq.Id) <= 0)
                continue;
            var diff = pos - world.GetSquadCentroid(sq.Id);
            float d = diff.Length();
            if (d > 0.1f && d < 90.0f)
                awaySum += (diff / d) * (1.0f / MathF.Max(8.0f, d));
        }
        if (awaySum.LengthSquared() > 0.0001f) return awaySum.Normalized();
        return faction == FactionDefs.Player ? Vector2.Left : Vector2.Right;
    }
}
