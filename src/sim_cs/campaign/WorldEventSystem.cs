using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Situation-driven, multi-branch world event &amp; inter-faction politics engine.
/// Zero pure-random popups: every event arises from real battlefield facts
/// (real Bandits raiding villages, real Refugees fleeing war zones, real Imperial-Bandit
/// collusion witnessed by player sight with live coin-toss VFX, battered stragglers, winter famine).
/// </summary>
public sealed class WorldEventSystem
{
    public sealed class ActiveCollusion
    {
        public int Id;
        public int ImperialSquadId;
        public int BanditSquadId;
        public Vector2 MeetPoint;
        public bool Exchanging;
        public float ExchangeStartTime = -1.0f;
        public float ExchangeDuration = 7.0f;
        public bool WitnessedByPlayer;
        public bool DialogShown;
        public bool Completed;
        public float ExpiresAt;
    }

    public sealed class ActiveRefugeeGroup
    {
        public int Id;
        public int SquadId;
        public int SourceVillageId;
        public string SourceVillageName;
        public Vector2 Destination;
        public int Count;
        public bool Interacted;
    }

    public sealed class RefugeeEvent
    {
        public int GroupId;
        public int SquadId;
        public string SourceVillageName;
        public Vector2 Pos;
        public int Count;
    }

    public sealed class StragglerEvent
    {
        public int SquadId;
        public int Faction;
        public int Count;
        public Vector2 Pos;
    }

    public sealed class WinterFamineEvent
    {
        public int VillageId;
        public string VillageName;
        public Vector2 Pos;
    }

    public sealed class CastleTurncoatEvent
    {
        public int FortressId;
        public string FortressName;
        public int EnemyFaction;
        public string CommanderName;
        public GeneralSystem.GeneralTrait CommanderTrait;
        public bool IsCounterTrap;
        public Vector2 FortressPos;
    }

    public sealed class FieldMerchantEvent
    {
        public Vector2 Pos;
        public string NearVillageName;
        public bool ArmyTiredOrWounded;
    }

    public sealed class CampNightEvent
    {
        public int Variant; // 0=军中妖言, 1=老卒篝火夜话, 2=暗哨擒游士
        public int SquadId;
        public Vector2 Pos;
        public string AtmosphereTag;
    }

    public sealed class GeneralChallengeEvent
    {
        public int EnemyGeneralId;
        public string EnemyGeneralName;
        public GeneralSystem.GeneralTrait EnemyTrait;
        public int EnemySquadId;
        public int EnemyFaction;
        public Vector2 EnemyPos;
    }

    private sealed class PendingTurncoatGate
    {
        public int FortressId;
        public float TriggerAt;
        public bool IsTrap;
        public string FortressName;
        public int EnemyFaction;
    }

    public readonly List<ActiveCollusion> ActiveCollusions = new();
    public readonly List<ActiveRefugeeGroup> ActiveRefugees = new();
    private readonly List<PendingTurncoatGate> _pendingTurncoats = new();

    private readonly HashSet<int> _refugeeSpawnedForVillage = new();
    private readonly HashSet<int> _winterEventVillageIds = new();
    private readonly HashSet<int> _stragglerOfferedSquads = new();
    private readonly HashSet<int> _turncoatOfferedForts = new();
    private readonly HashSet<int> _challengedGeneralIds = new();
    private int _nextId = 1;
    private float _stepAccum;
    private float _nextRaidCheckTime = 18.0f;
    private float _nextCollusionCheckTime = 16.0f;
    private float _nextMerchantCheckTime = 38.0f;
    private float _nextCampNightCheckTime = 24.0f;
    private float _nextChallengeCheckTime = 22.0f;
    private bool _honorAllyFired;
    private bool _dreadPunitiveFired;

    public event Action<string> NoticeRequested;
    public event Action<RefugeeEvent> RefugeeEncountered;
    public event Action<ActiveCollusion> CollusionWitnessed;
    public event Action<StragglerEvent> StragglerEncountered;
    public event Action<WinterFamineEvent> WinterFamineEncountered;
    public event Action<CastleTurncoatEvent> CastleTurncoatEncountered;
    public event Action<FieldMerchantEvent> FieldMerchantEncountered;
    public event Action<CampNightEvent> CampNightEncountered;
    public event Action<GeneralChallengeEvent> GeneralChallengeEncountered;

    public void Reset()
    {
        ActiveCollusions.Clear();
        ActiveRefugees.Clear();
        _pendingTurncoats.Clear();
        _refugeeSpawnedForVillage.Clear();
        _winterEventVillageIds.Clear();
        _stragglerOfferedSquads.Clear();
        _turncoatOfferedForts.Clear();
        _challengedGeneralIds.Clear();
        _nextId = 1;
        _stepAccum = 0.0f;
        _nextRaidCheckTime = 18.0f;
        _nextCollusionCheckTime = 16.0f;
        _nextMerchantCheckTime = 38.0f;
        _nextCampNightCheckTime = 24.0f;
        _nextChallengeCheckTime = 22.0f;
        _honorAllyFired = false;
        _dreadPunitiveFired = false;
    }

    public static string BuildBattleAtmosphereTag(BattleWorld world)
    {
        if (world?.EnvClock == null) return "战云密布";
        string season = world.EnvClock.GetSeasonIndex() switch
        {
            0 => "春",
            1 => "夏",
            2 => "秋",
            _ => "寒冬",
        };
        string tod = world.EnvClock.IsNight() ? "深夜" : (world.EnvClock.TimeOfDay < 0.35f ? "拂晓" : (world.EnvClock.TimeOfDay > 0.72f ? "暮色" : "白昼"));
        string weather = ((WorldClock.Weather)world.EnvClock.WeatherState) switch
        {
            WorldClock.Weather.Rain => world.EnvClock.GetSeasonIndex() == (int)WorldClock.Season.Winter ? "风雪漫天" : "骤雨如注",
            WorldClock.Weather.Fog => "大雾锁野",
            _ => world.EnvClock.GetSeasonIndex() == (int)WorldClock.Season.Winter ? "朔风凛冽" : "旌旗猎猎",
        };
        string align = world.Reputation?.GetAlignmentTitleCn() ?? "无名义师";
        return $"{season}{tod} · {weather} · 世称【{align}】";
    }

    public bool IsSquadInCollusion(int squadId)
    {
        for (int i = 0; i < ActiveCollusions.Count; i++)
        {
            var c = ActiveCollusions[i];
            if (!c.Completed && (c.ImperialSquadId == squadId || c.BanditSquadId == squadId))
                return true;
        }
        return false;
    }

    public bool TryGetRefugeeBySquad(int squadId, out ActiveRefugeeGroup group)
    {
        for (int i = 0; i < ActiveRefugees.Count; i++)
        {
            if (ActiveRefugees[i].SquadId == squadId && !ActiveRefugees[i].Interacted)
            {
                group = ActiveRefugees[i];
                return true;
            }
        }
        group = null;
        return false;
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null || dt <= 0.0f || world.IsSandboxMode) return;
        _stepAccum += dt;
        if (_stepAccum < 0.55f) return;
        _stepAccum = 0.0f;

        float now = world.SimTime;
        var playerCenter = world.GetPlayerArmyCenter();
        bool hasPlayer = world.BlueAlive > 0;

        // 1. Update active Imperial-Bandit collusions (approach -> coin exchange -> witness check -> ally!)
        StepCollusions(world, now);

        // 2. Spawn REAL refugees whenever a village has suffered raid / plunder / raze!
        StepWarRefugees(world, now, hasPlayer);

        // 2b. Execute delayed Turncoat inside-gate betrayal timers (works on all siege maps too!)
        StepPendingTurncoats(world, now);

        // 2c. Organic siege turncoat & camp night & general challenge checks (not limited to infinite world only!)
        if (hasPlayer && world.AiEnabled && !IsPlayerInActiveMelee(world))
        {
            CheckCastleTurncoatEncounters(world, now);
            if (now >= _nextCampNightCheckTime)
            {
                _nextCampNightCheckTime = now + 42.0f;
                CheckCampNightEncounters(world, now);
            }
            if (now >= _nextChallengeCheckTime)
            {
                _nextChallengeCheckTime = now + 36.0f;
                CheckGeneralChallengeEncounters(world, now);
            }
        }

        if (!world.IsInfiniteWorld || !world.AiEnabled || !hasPlayer) return;

        // 3. Initiate organic Imperial-Bandit secret collusion when both real forces exist nearby
        if (now >= _nextCollusionCheckTime && ActiveCollusions.Count == 0)
        {
            _nextCollusionCheckTime = now + 45.0f;
            TryStartImperialBanditCollusion(world, playerCenter, now);
        }

        // 4. Organic Bandit raid using an EXISTING Bandit squad near a Peaceful village
        if (now >= _nextRaidCheckTime)
        {
            _nextRaidCheckTime = now + 40.0f;
            TryOrganicBanditRaid(world, playerCenter, now);
        }

        // 5. Situation-driven proximity checks (only when player is out of active melee!)
        if (!IsPlayerInActiveMelee(world))
        {
            CheckStragglerEncounters(world);
            CheckWinterFamineEncounters(world);
            if (now >= _nextMerchantCheckTime)
            {
                _nextMerchantCheckTime = now + 58.0f;
                CheckFieldMerchantEncounters(world, playerCenter);
            }
        }

        // 6. Reputation consequences (Honor -> Militia allies; Dread -> Imperial punitive force)
        CheckReputationConsequences(world, playerCenter, now);
    }

    private void StepCollusions(BattleWorld world, float now)
    {
        var k = world.Kernel;
        for (int i = ActiveCollusions.Count - 1; i >= 0; i--)
        {
            var c = ActiveCollusions[i];
            var impSq = world.GetSquad(c.ImperialSquadId);
            var banSq = world.GetSquad(c.BanditSquadId);
            if (impSq == null || banSq == null || world.GetSquadAliveCount(impSq.Id) <= 0 || world.GetSquadAliveCount(banSq.Id) <= 0 || now >= c.ExpiresAt)
            {
                ActiveCollusions.RemoveAt(i);
                continue;
            }

            var impPos = world.GetSquadCentroid(impSq.Id);
            var banPos = world.GetSquadCentroid(banSq.Id);
            float distSq = impPos.DistanceSquaredTo(banPos);

            if (!c.Exchanging)
            {
                // Guide both squads smoothly toward the secret meeting spot
                var dir = (banPos - impPos).LengthSquared() > 0.01f ? (banPos - impPos).Normalized() : Vector2.Right;
                var impGoal = c.MeetPoint - dir * 5.0f;
                var banGoal = c.MeetPoint + dir * 5.0f;
                if (impSq.TargetPos.DistanceSquaredTo(impGoal) > 9.0f)
                    world.IssueSquadMoveOrder(impSq.Id, impGoal, dir.Angle(), forceMarch: true);
                if (banSq.TargetPos.DistanceSquaredTo(banGoal) > 9.0f)
                    world.IssueSquadMoveOrder(banSq.Id, banGoal, (-dir).Angle(), forceMarch: true);

                if (distSq <= 22.0f * 22.0f)
                {
                    c.Exchanging = true;
                    c.ExchangeStartTime = now;
                    FieldOrders.Halt(world, impSq, true);
                    FieldOrders.Halt(world, banSq, true);
                    impSq.FinalFacing = (banPos - impPos).Angle();
                    banSq.FinalFacing = (impPos - banPos).Angle();
                }
            }
            else
            {
                // Check if player currently sees either squad during the coin exchange!
                bool visible = !world.FogOfWarEnabled || IsSquadVisibleToPlayer(world, impSq) || IsSquadVisibleToPlayer(world, banSq);
                if (visible)
                {
                    if (!c.WitnessedByPlayer)
                    {
                        c.WitnessedByPlayer = true;
                        NoticeRequested?.Invoke("斥候急报！目击大周官军与黑风山贼暗中交易银两、官匪勾结！");
                    }
                    if (!c.DialogShown && now - c.ExchangeStartTime >= 1.4f && !IsPlayerInActiveMelee(world))
                    {
                        c.DialogShown = true;
                        CollusionWitnessed?.Invoke(c);
                    }
                }

                if (now - c.ExchangeStartTime >= c.ExchangeDuration)
                {
                    c.Completed = true;
                    // Deal finalized: Imperial & Bandit become temporary Allies against Player!
                    world.Diplomacy.SetRelation(FactionDefs.Imperial, FactionDefs.Bandit, DiplomaticRelation.Allied, now);
                    world.SyncDiplomacyToKernel();
                    ActiveCollusions.RemoveAt(i);
                }
            }
        }
    }

    public bool TryStartImperialBanditCollusion(BattleWorld world, Vector2 refPos, float now)
    {
        if (world.Diplomacy.IsAllied(FactionDefs.Imperial, FactionDefs.Bandit)) return false;

        Squad bestImp = null, bestBan = null;
        float bestPairSq = 165.0f * 165.0f;
        foreach (var imp in world.Squads)
        {
            if (imp.Faction != FactionDefs.Imperial || !imp.SimActive || world.GetSquadAliveCount(imp.Id) < 8) continue;
            if (imp.AnchorPos.DistanceSquaredTo(refPos) > 190.0f * 190.0f) continue;
            foreach (var ban in world.Squads)
            {
                if (ban.Faction != FactionDefs.Bandit || !ban.SimActive || world.GetSquadAliveCount(ban.Id) < 8) continue;
                float dSq = imp.AnchorPos.DistanceSquaredTo(ban.AnchorPos);
                if (dSq < bestPairSq && dSq > 25.0f)
                {
                    bestPairSq = dSq;
                    bestImp = imp;
                    bestBan = ban;
                }
            }
        }
        if (bestImp == null || bestBan == null) return false;

        var mid = (world.GetSquadCentroid(bestImp.Id) + world.GetSquadCentroid(bestBan.Id)) * 0.5f;
        if (!world.IsPointTraversable(mid, FactionDefs.Imperial)) mid = world.GetSquadCentroid(bestImp.Id);

        // Temporarily cease fire between Imperial and Bandit so they can meet peacefully
        world.Diplomacy.SetRelation(FactionDefs.Imperial, FactionDefs.Bandit, DiplomaticRelation.Truce, now, 110.0f);
        world.SyncDiplomacyToKernel();

        ActiveCollusions.Add(new ActiveCollusion
        {
            Id = _nextId++,
            ImperialSquadId = bestImp.Id,
            BanditSquadId = bestBan.Id,
            MeetPoint = mid,
            Exchanging = false,
            ExpiresAt = now + 38.0f,
        });
        return true;
    }

    private void StepWarRefugees(BattleWorld world, float now, bool hasPlayer)
    {
        // Spawn physical fleeing refugee squad from any village that suffered raid/plunder/raze!
        foreach (var v in world.Villages.Villages)
        {
            if (v.State == VillageState.Peaceful) continue;
            if (_refugeeSpawnedForVillage.Contains(v.Id)) continue;
            _refugeeSpawnedForVillage.Add(v.Id);

            // Pick destination: nearest Peaceful village or away from village center
            Vector2 dest = v.Center + new Vector2(-42.0f, 18.0f);
            float bestSafeSq = float.PositiveInfinity;
            foreach (var safe in world.Villages.Villages)
            {
                if (safe.Id == v.Id || safe.State != VillageState.Peaceful) continue;
                float dSq = safe.Center.DistanceSquaredTo(v.Center);
                if (dSq < bestSafeSq) { bestSafeSq = dSq; dest = safe.Center; }
            }

            var spawnPos = FindOpenNear(world, v.Center, 16.0f, 24.0f);
            int cnt = world.Rng.RandiRange(6, 9);
            var rSq = world.SpawnSquad(FactionDefs.Villager, UnitDefs.Infantry, cnt, spawnPos, (dest - spawnPos).Angle(), 3, 1.8f, 1.8f);
            if (rSq != null)
            {
                rSq.SimActive = true;
                world.IssueSquadMoveOrder(rSq.Id, dest, (dest - spawnPos).Angle());
                ActiveRefugees.Add(new ActiveRefugeeGroup
                {
                    Id = _nextId++,
                    SquadId = rSq.Id,
                    SourceVillageId = v.Id,
                    SourceVillageName = v.NameCn,
                    Destination = dest,
                    Count = cnt,
                });
                NoticeRequested?.Invoke($"【{v.NameCn}】遭难后，一队流民正沿路逃难（派部队靠近即可施救或收留）");
            }
        }

        // Update physical refugee squads & check real player proximity trigger
        bool playerInMelee = hasPlayer && IsPlayerInActiveMelee(world);
        for (int i = ActiveRefugees.Count - 1; i >= 0; i--)
        {
            var g = ActiveRefugees[i];
            var sq = world.GetSquad(g.SquadId);
            if (sq == null || world.GetSquadAliveCount(sq.Id) <= 0)
            {
                ActiveRefugees.RemoveAt(i);
                continue;
            }
            if (g.Interacted) continue;

            var pos = world.GetSquadCentroid(sq.Id);
            // Keep walking toward destination
            if (sq.PathIndex >= sq.PathWaypoints.Length && pos.DistanceSquaredTo(g.Destination) > 100.0f
                && (!world.IsInfiniteWorld || world.NavGrid.IsPointInsideWindow(g.Destination, 6.0f)))
            {
                world.IssueSquadMoveOrder(sq.Id, g.Destination, (g.Destination - pos).Angle());
            }

            // Trigger ONLY when player troops physically approach within 24m (and are not in melee!)
            if (hasPlayer && !playerInMelee && IsAnyPlayerSquadNear(world, pos, 24.0f))
            {
                g.Interacted = true;
                FieldOrders.Halt(world, sq, true);
                RefugeeEncountered?.Invoke(new RefugeeEvent
                {
                    GroupId = g.Id,
                    SquadId = sq.Id,
                    SourceVillageName = g.SourceVillageName,
                    Pos = pos,
                    Count = world.GetSquadAliveCount(sq.Id),
                });
            }
        }
    }

    private void TryOrganicBanditRaid(BattleWorld world, Vector2 playerCenter, float now)
    {
        // Use an EXISTING nearby Bandit squad to raid a Peaceful village (no fake pop-in spawning!)
        foreach (var v in world.Villages.Villages)
        {
            if (v.State != VillageState.Peaceful) continue;
            if (v.Center.DistanceSquaredTo(playerCenter) > 220.0f * 220.0f) continue;

            Squad closestBandit = null;
            float bestSq = 145.0f * 145.0f;
            foreach (var sq in world.Squads)
            {
                if (sq.Faction != FactionDefs.Bandit || !sq.SimActive || IsSquadInCollusion(sq.Id)) continue;
                if (world.GetSquadAliveCount(sq.Id) < 8) continue;
                if (sq.AiContacts.Count > 0) continue; // busy fighting
                float dSq = sq.AnchorPos.DistanceSquaredTo(v.Center);
                if (dSq < bestSq) { bestSq = dSq; closestBandit = sq; }
            }
            if (closestBandit == null) continue;

            v.State = VillageState.UnderRaid;
            v.RaiderSquadId = closestBandit.Id;
            v.Discovered = true;
            closestBandit.AiHome = v.Center;
            world.IssueSquadMoveOrder(closestBandit.Id, v.Center, (v.Center - closestBandit.AnchorPos).Angle());
            world.Villages.IntelPings.Add(new VillageSystem.IntelPing
            {
                Pos = v.Center,
                Faction = FactionDefs.Bandit,
                Label = "急",
                ExpiresAt = now + 45.0f,
            });
            NoticeRequested?.Invoke($"狼烟告警！附近黑风山贼正扑向【{v.NameCn}】劫掠，驰援解围可得民心与威望！");
            return;
        }
    }

    private void CheckStragglerEncounters(BattleWorld world)
    {
        if (StragglerEncountered == null) return;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction == FactionDefs.Player || FactionDefs.IsNonCombatant(sq.Faction) || !sq.SimActive) continue;
            if (_stragglerOfferedSquads.Contains(sq.Id)) continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            if (alive <= 0 || alive > 5) continue;
            if (sq.StaminaAvg > 62.0f) continue; // only exhausted/battered survivors beg for mercy

            var pos = world.GetSquadCentroid(sq.Id);
            if (IsAnyPlayerSquadNear(world, pos, 22.0f))
            {
                _stragglerOfferedSquads.Add(sq.Id);
                StragglerEncountered.Invoke(new StragglerEvent
                {
                    SquadId = sq.Id,
                    Faction = sq.Faction,
                    Count = alive,
                    Pos = pos,
                });
                return;
            }
        }
    }

    private void CheckWinterFamineEncounters(BattleWorld world)
    {
        if (WinterFamineEncountered == null || world.EnvClock == null) return;
        if (world.EnvClock.GetSeasonIndex() != (int)WorldClock.Season.Winter) return;

        foreach (var v in world.Villages.Villages)
        {
            if (v.State != VillageState.Peaceful || _winterEventVillageIds.Contains(v.Id)) continue;
            if (IsAnyPlayerSquadNear(world, v.Center, 26.0f))
            {
                _winterEventVillageIds.Add(v.Id);
                WinterFamineEncountered.Invoke(new WinterFamineEvent
                {
                    VillageId = v.Id,
                    VillageName = v.NameCn,
                    Pos = v.Center,
                });
                return;
            }
        }
    }

    private void CheckReputationConsequences(BattleWorld world, Vector2 playerCenter, float now)
    {
        if (!_honorAllyFired && world.Reputation.Alignment >= 42.0f && world.Reputation.Renown >= 28.0f)
        {
            _honorAllyFired = true;
            world.Diplomacy.SetRelation(FactionDefs.Player, FactionDefs.Militia, DiplomaticRelation.Allied, now);
            var sp = FindOpenNear(world, playerCenter, 22.0f, 34.0f);
            world.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 14, sp, 0.0f, 5);
            NoticeRequested?.Invoke("仁名远播！河谷乡勇正式结盟，并有 14 名义士主动投效麾下！");
        }
        else if (!_dreadPunitiveFired && world.Reputation.Alignment <= -35.0f)
        {
            _dreadPunitiveFired = true;
            var sp = FindOpenNear(world, playerCenter, 72.0f, 92.0f);
            var sq = world.SpawnSquad(FactionDefs.Imperial, UnitDefs.Cavalry, 18, sp, (playerCenter - sp).Angle(), 6);
            if (sq != null)
            {
                sq.SimActive = true;
                world.Generals.AttachGeneralToSquad(world, sq, "讨逆校尉");
            }
            world.Villages.IntelPings.Add(new VillageSystem.IntelPing
            {
                Pos = sp,
                Faction = FactionDefs.Imperial,
                Label = "讨",
                ExpiresAt = now + 35.0f,
            });
            NoticeRequested?.Invoke("恶名震动州郡！大周官军派出精锐讨逆轻骑正在赶来清剿！");
        }
    }

    public static ParleySystem.ParleyOutcome ResolveCollusionAction(BattleWorld world, ActiveCollusion c, int branch, IReadOnlyList<int> selectedSquadIds)
    {
        if (world == null || c == null) return new(false, string.Empty);
        var impSq = world.GetSquad(c.ImperialSquadId);
        var banSq = world.GetSquad(c.BanditSquadId);

        switch (branch)
        {
            case 0: // 趁交易松懈发起突袭！
            {
                c.Completed = true;
                world.WorldEvents.ActiveCollusions.Remove(c);
                var k = world.Kernel;
                if (impSq != null)
                    foreach (int sid in impSq.SoldierIds) if (k.AliveArr[sid] != 0) k.StaminaArr[sid] = MathF.Max(15.0f, k.StaminaArr[sid] - 28.0f);
                if (banSq != null)
                    foreach (int sid in banSq.SoldierIds) if (k.AliveArr[sid] != 0) k.StaminaArr[sid] = MathF.Max(15.0f, k.StaminaArr[sid] - 28.0f);
                int tgtId = impSq != null ? impSq.Id : (banSq?.Id ?? -1);
                if (tgtId >= 0) ParleySystem.ExecuteAttack(world, selectedSquadIds, tgtId, c.MeetPoint);
                return new(true, "趁官匪密谈松懈发起突袭！敌军惊慌失措、体力骤降！");
            }

            case 1: // 传告乡里·揭发官匪勾结丑闻！
            {
                c.Completed = true;
                world.WorldEvents.ActiveCollusions.Remove(c);
                world.Reputation.AddAlignment(15.0f);
                world.Reputation.AddRenown(6.0f);
                world.Diplomacy.SetRelation(FactionDefs.Player, FactionDefs.Militia, DiplomaticRelation.Allied, world.SimTime);
                world.Diplomacy.ModifyOpinion(FactionDefs.Player, FactionDefs.Militia, 35.0f);
                foreach (var v in world.Villages.Villages)
                    if (v.Center.DistanceSquaredTo(c.MeetPoint) <= 280.0f * 280.0f)
                        v.Opinion = Math.Clamp(v.Opinion + 25.0f, -100.0f, 100.0f);
                return new(true, "揭发官匪勾结丑闻！周边村落民心归附（好感 +25），河谷乡勇愤而与我军结盟！");
            }

            case 2: // 重金反策反山贼背刺官军 (65银)
            {
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 65.0f)))
                    return new(false, "军费不足（反策反需 65 银）");
                c.Completed = true;
                world.WorldEvents.ActiveCollusions.Remove(c);
                world.Diplomacy.SetRelation(FactionDefs.Player, FactionDefs.Bandit, DiplomaticRelation.Allied, world.SimTime);
                world.Diplomacy.SetRelation(FactionDefs.Bandit, FactionDefs.Imperial, DiplomaticRelation.Hostile, world.SimTime);
                world.SyncDiplomacyToKernel();
                if (banSq != null && impSq != null)
                    FieldOrders.Attack(world, banSq, impSq.Id, false, false, world.GetSquadCentroid(impSq.Id));
                world.Reputation.AddRenown(4.0f);
                return new(true, "高价反买黑风山贼！山贼当场反戈一击、与我军结盟夹击大周官军！");
            }

            default:
                return new(true, "按兵不动，继续暗中观察官匪动向");
        }
    }

    public static ParleySystem.ParleyOutcome ResolveRefugees(BattleWorld world, RefugeeEvent ev, int choiceIndex)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var sq = world.GetSquad(ev.SquadId);
        void DespawnRefugeeEntity()
        {
            if (sq == null) return;
            foreach (int sid in sq.SoldierIds)
                if (world.Kernel.AliveArr[sid] != 0) world.Kernel.KillSoldier(world.Kernel.HandlesArr[sid]);
            world.CleanupEmptySquads();
        }

        switch (choiceIndex)
        {
            case 0: // Shelter into logistics
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 20.0f)))
                    return new(false, "军费不足（需 20 银安置流民）");
                DespawnRefugeeEntity();
                world.Reputation.AddCampFollowers(ev.Count);
                world.Reputation.AddAlignment(8.0f);
                return new(true, $"收留【{ev.SourceVillageName}】逃难流民 {ev.Count} 人入后勤（仁义 +8，民夫共 {world.Reputation.CampFollowers} 人）");

            case 1: // Recruit into soldiers
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 25.0f)))
                    return new(false, "军费不足（需 25 银置办兵甲）");
                DespawnRefugeeEntity();
                world.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, Math.Max(6, ev.Count + 2), ev.Pos, 0.0f, 4);
                world.Reputation.AddAlignment(3.0f);
                return new(true, $"发甲整编流民为新步兵队！（花费 25 银）");

            case 2: // Give food & send away peacefully (+ intel)
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 15.0f)))
                    return new(false, "军费不足（需 15 银施粮）");
                world.Reputation.AddAlignment(12.0f);
                world.Reputation.AddRenown(2.0f);
                return new(true, $"施粮相助流民继续南逃，乡里传颂仁义！（仁义 +12，威望 +2）");

            default:
                world.Reputation.AddAlignment(-8.0f);
                return new(true, "冷眼驱离流民队伍（仁义 -8）");
        }
    }

    public static ParleySystem.ParleyOutcome ResolveStragglers(BattleWorld world, StragglerEvent ev, int choiceIndex)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var sq = world.GetSquad(ev.SquadId);
        string facName = FactionDefs.GetNameCn(ev.Faction);

        switch (choiceIndex)
        {
            case 0: // Accept surrender into Player army (with gritty reputation twist!)
                if (sq != null) ParleySystem.ConvertSquadToFaction(world, sq, FactionDefs.Player);
                world.Reputation.AddRenown(3.0f);
                world.Reputation.AddAlignment(4.0f);
                if (world.Reputation.Alignment >= 25.0f)
                {
                    // Grateful veterans share real enemy intel!
                    foreach (var esq in world.Squads)
                    {
                        if (esq.Faction == ev.Faction && esq.SimActive && world.GetSquadAliveCount(esq.Id) >= 8)
                        {
                            world.Villages?.IntelPings.Add(new VillageSystem.IntelPing
                            {
                                Pos = world.GetSquadCentroid(esq.Id),
                                Faction = ev.Faction,
                                Label = "报",
                                ExpiresAt = world.SimTime + 35.0f,
                            });
                            break;
                        }
                    }
                    return new(true, $"闻主公仁名，{ev.Count} 名{facName}降卒心悦诚服入列，并主动献上原部大营方位！（威望+3，仁义+4）");
                }
                if (world.Reputation.Alignment <= -25.0f && sq != null)
                {
                    // Fearful captives drop morale slightly unless watched closely
                    var k = world.Kernel;
                    foreach (int sid in sq.SoldierIds)
                        if (k.AliveArr[sid] != 0) k.MoraleArr[sid] = MathF.Min(k.MoraleArr[sid], 48.0f);
                    return new(true, $"慑于主公凶名，{ev.Count} 名{facName}残兵战战兢兢入列，军心尚不稳，宜派督战防其夜遁！");
                }
                return new(true, $"收编 {ev.Count} 名{facName}溃散残兵入列！（威望 +3，仁义 +4）");

            case 1: // Disarm & release for honor + faction opinion
                if (sq != null)
                {
                    foreach (int sid in sq.SoldierIds)
                        if (world.Kernel.AliveArr[sid] != 0) world.Kernel.KillSoldier(world.Kernel.HandlesArr[sid]);
                    world.CleanupEmptySquads();
                }
                world.Reputation.AddAlignment(10.0f);
                world.Diplomacy.ModifyOpinion(FactionDefs.Player, ev.Faction, 14.0f);
                return new(true, $"缴械放归 {ev.Count} 名{facName}残兵（仁义 +10，对方好感 +14）");

            default:
                world.Reputation.AddAlignment(-8.0f);
                return new(true, $"拒绝受降，命部队继续围剿{facName}残兵！");
        }
    }

    public static ParleySystem.ParleyOutcome ResolveWinterFamine(BattleWorld world, WinterFamineEvent ev, int choiceIndex)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var v = world.Villages.GetVillage(ev.VillageId);
        if (v == null) return new(false, string.Empty);

        switch (choiceIndex)
        {
            case 0: // Generous winter relief (35 silver -> +35 opinion, +14 honor, +5 free followers)
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 35.0f)))
                    return new(false, "军费不足（赈灾需 35 银）");
                v.Opinion = Math.Clamp(v.Opinion + 35.0f, -100.0f, 100.0f);
                world.Reputation.AddAlignment(14.0f);
                world.Reputation.AddRenown(4.0f);
                world.Reputation.AddCampFollowers(5);
                return new(true, $"寒冬赈济【{v.NameCn}】！乡民感激涕零，5 名青壮主动随军任民夫（好感 +35，仁义 +14）");

            case 1: // Trade food for loyal militia (30 silver -> 10 soldiers)
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 30.0f)))
                    return new(false, "军费不足（以粮募兵需 30 银）");
                v.Opinion = Math.Clamp(v.Opinion + 12.0f, -100.0f, 100.0f);
                world.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 10, v.Center + new Vector2(12, 0), 0.0f, 5);
                return new(true, $"以粮代饷，于【{v.NameCn}】募得 10 名感恩乡勇！");

            default:
                return new(true, $"军中亦缺冬粮，婉拒了【{v.NameCn}】乡老的恳求");
        }
    }

    private void StepPendingTurncoats(BattleWorld world, float now)
    {
        for (int i = _pendingTurncoats.Count - 1; i >= 0; i--)
        {
            var pt = _pendingTurncoats[i];
            if (now < pt.TriggerAt) continue;
            _pendingTurncoats.RemoveAt(i);

            var fort = world.Fortresses?.GetFortress(pt.FortressId);
            if (fort == null || fort.Captured) continue;
            FortressSystem.WallSegment gateSeg = null;
            foreach (int segId in fort.WallSegmentIds)
            {
                var seg = world.Fortresses.WallSegments[segId];
                if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached) { gateSeg = seg; break; }
            }
            if (gateSeg == null) continue;

            world.Fortresses.SetGateOpen(world, gateSeg, true, holdSec: 20.0f);
            world.EnsureNavGridReady();

            if (pt.IsTrap)
            {
                // Counter-intelligence ambush! Enemy opens gate and sallies out aggressively
                var ambushPos = gateSeg.Center + gateSeg.OutwardNormal * (gateSeg.HalfThickness + 4.5f);
                if (world.IsPointTraversable(ambushPos, pt.EnemyFaction))
                {
                    var ambSq = world.SpawnSquad(pt.EnemyFaction, UnitDefs.Infantry, 18, ambushPos, gateSeg.OutwardNormal.Angle(), 6, 1.4f, 1.4f);
                    if (ambSq != null)
                    {
                        ambSq.SimActive = true;
                        var pPos = world.GetPlayerArmyCenter();
                        world.IssueSquadMoveOrder(ambSq.Id, pPos, (pPos - ambushPos).Angle(), forceMarch: true);
                    }
                }
                NoticeRequested?.Invoke($"中计！【{pt.FortressName}】内应竟是敌将反间计，城门大开却有伏兵杀出！");
            }
            else
            {
                // Genuine betrayal: gate opens wide & garrison panics!
                var k = world.Kernel;
                foreach (int sqId in fort.GarrisonSquadIds)
                {
                    var gsq = world.GetSquad(sqId);
                    if (gsq == null) continue;
                    foreach (int sid in gsq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        k.SanityArr[sid] = MathF.Max(15.0f, k.SanityArr[sid] - 12.0f);
                        if (world.MoraleEnabled) world.MoraleSystem.ApplyShock(k, sid, 16.0f);
                    }
                }
                NoticeRequested?.Invoke($"火把为号！细作已从城内拉开【{pt.FortressName}】城门，守军大乱，速速杀入夺城！");
            }
        }
    }

    private void CheckCastleTurncoatEncounters(BattleWorld world, float now)
    {
        if (CastleTurncoatEncountered == null || world.Fortresses == null || world.Fortresses.IsEmpty()) return;
        bool nightOrFog = world.EnvClock != null && (world.EnvClock.IsNight() || world.EnvClock.WeatherState == (int)WorldClock.Weather.Fog);
        if (!nightOrFog) return;

        foreach (var f in world.Fortresses.Fortresses)
        {
            if (f.IsCamp || f.Captured || f.OwnerFaction == FactionDefs.Player) continue;
            if (_turncoatOfferedForts.Contains(f.Id)) continue;
            if (!world.Fortresses.HasIntactGate(f.Id) || world.Fortresses.AreFortressGatesOpen(f.Id)) continue;
            if (!IsAnyPlayerSquadNear(world, f.Center, 54.0f)) continue;

            _turncoatOfferedForts.Add(f.Id);
            var gen = world.Generals.GetNearestGeneralForFaction(f.OwnerFaction, f.Center, 42.0f);
            var trait = gen?.Trait ?? GeneralSystem.GeneralTrait.Balanced;
            bool isTrap = trait == GeneralSystem.GeneralTrait.Cunning && world.Rng.Randf() < 0.60f;
            CastleTurncoatEncountered.Invoke(new CastleTurncoatEvent
            {
                FortressId = f.Id,
                FortressName = f.DisplayName,
                EnemyFaction = f.OwnerFaction,
                CommanderName = gen?.Name ?? "守城校尉",
                CommanderTrait = trait,
                IsCounterTrap = isTrap,
                FortressPos = f.Center,
            });
            return;
        }
    }

    public ParleySystem.ParleyOutcome ResolveCastleTurncoat(BattleWorld world, CastleTurncoatEvent ev, int branch)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var fort = world.Fortresses?.GetFortress(ev.FortressId);
        switch (branch)
        {
            case 0: // 重金买通（45银）或仁义感召 → 11 秒后城内开城门！
            {
                float cost = world.Reputation.Alignment >= 25.0f ? 25.0f : 45.0f;
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, cost)))
                    return new(false, $"军费不足（买通内应需 {cost:F0} 银）");
                _pendingTurncoats.Add(new PendingTurncoatGate
                {
                    FortressId = ev.FortressId,
                    TriggerAt = world.SimTime + 11.0f,
                    IsTrap = ev.IsCounterTrap,
                    FortressName = ev.FortressName,
                    EnemyFaction = ev.EnemyFaction,
                });
                return new(true, $"与细作定下火把密约（花费 {cost:F0} 银）！约 11 秒后【{ev.FortressName}】城门将从内开启，请速调大军城外潜伏！");
            }
            case 1: // 当场扣押审问 → 识破反间计并暴露守将性格与虚实
            {
                if (fort != null) { fort.Discovered = true; fort.IntelProgress = 100.0f; fort.IntelFreshTimer = 90.0f; }
                string traitCn = GeneralSystem.TraitNameCn(ev.CommanderTrait);
                string trapMsg = ev.IsCounterTrap ? "更审出此人乃敌将派来的反间诱饵，幸未中计！" : "并供出城内换防破绽！";
                return new(true, $"扣押审问细作：探明【{ev.FortressName}】守将【{ev.CommanderName}】性格为【{traitCn}】，{trapMsg}");
            }
            default: // 斩杀示众
                world.Reputation.AddRenown(3.0f);
                world.Reputation.AddAlignment(-4.0f);
                return new(true, "斩杀城中细作悬首营前以肃军纪（威望 +3，仁义 -4）");
        }
    }

    private void CheckFieldMerchantEncounters(BattleWorld world, Vector2 playerCenter)
    {
        if (FieldMerchantEncountered == null) return;
        // Trigger organically when near a peaceful village with coin OR tired troops
        VillageSystem.Village nearV = null;
        foreach (var v in world.Villages.Villages)
        {
            if (v.State == VillageState.Peaceful && v.Center.DistanceSquaredTo(playerCenter) <= 58.0f * 58.0f)
            { nearV = v; break; }
        }
        if (nearV == null) return;

        bool tired = false;
        foreach (var sq in world.Squads)
            if (sq.Faction == FactionDefs.Player && sq.SimActive && (sq.StaminaAvg < 76.0f || sq.SanityAvg < 80.0f))
            { tired = true; break; }
        float coin = world.IsSandboxMode ? 999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        if (!tired && coin < 45.0f) return;

        FieldMerchantEncountered.Invoke(new FieldMerchantEvent
        {
            Pos = playerCenter,
            NearVillageName = nearV.NameCn,
            ArmyTiredOrWounded = tired,
        });
    }

    public static ParleySystem.ParleyOutcome ResolveFieldMerchant(BattleWorld world, FieldMerchantEvent ev, int branch)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var k = world.Kernel;
        switch (branch)
        {
            case 0: // 购热食烈酒犒军 (30银)
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 30.0f)))
                    return new(false, "军费不足（犒军需 30 银）");
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        k.StaminaArr[sid] = MathF.Min(100.0f, k.StaminaArr[sid] + 32.0f);
                        k.SanityArr[sid] = MathF.Min(100.0f, k.SanityArr[sid] + 28.0f);
                        k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 14.0f);
                    }
                }
                return new(true, "购得热食烈酒犒赏三军！全军体力 +32、心神 +28、士气 +14，士气大振！");

            case 1: // 收购百炼精甲强弓 (55银 -> 全军主力 +75 XP)
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 55.0f)))
                    return new(false, "军费不足（购置军械需 55 银）");
                Squad bestSq = null;
                int bestAlive = 0;
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction != FactionDefs.Player || sq.IsDeserter || sq.IsCourier) continue;
                    int a = world.GetSquadAliveCount(sq.Id);
                    if (a > bestAlive) { bestAlive = a; bestSq = sq; }
                }
                if (bestSq != null)
                {
                    foreach (int sid in bestSq.SoldierIds)
                        if (k.AliveArr[sid] != 0) VeterancySystem.GrantXp(world, sid, 75);
                }
                return new(true, $"斥资 55 银换装精良兵甲！主力部队获 +75 战历经验，大批士卒晋升老兵！");

            case 2: // 买断商路四方密报 (25银)
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 25.0f)))
                    return new(false, "军费不足（买报需 25 银）");
                int marks = 0;
                foreach (var f in world.Fortresses.Fortresses)
                {
                    if (f.OwnerFaction != FactionDefs.Player && !f.Captured && f.Center.DistanceTo(ev.Pos) <= 260.0f)
                    {
                        f.Discovered = true;
                        f.IntelProgress = 100.0f;
                        f.IntelFreshTimer = 65.0f;
                        world.Villages?.IntelPings.Add(new VillageSystem.IntelPing { Pos = f.Center, Faction = f.OwnerFaction, Label = "城", ExpiresAt = world.SimTime + 40.0f });
                        marks++;
                    }
                }
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction != FactionDefs.Player && !FactionDefs.IsNonCombatant(sq.Faction) && sq.SimActive
                        && world.GetSquadAliveCount(sq.Id) >= 8 && world.GetSquadCentroid(sq.Id).DistanceTo(ev.Pos) <= 200.0f && marks < 6)
                    {
                        world.Villages?.IntelPings.Add(new VillageSystem.IntelPing { Pos = world.GetSquadCentroid(sq.Id), Faction = sq.Faction, Label = "商", ExpiresAt = world.SimTime + 35.0f });
                        marks++;
                    }
                }
                return new(true, $"买断行商情报！已于小地图标出周边 {Math.Max(1, marks)} 处敌城与敌军动向！");

            case 3: // 强征军粮（恶名路线）
                world.Logistics?.AddCoin(FactionDefs.Player, 70.0f);
                world.Reputation.AddCampFollowers(4);
                world.Reputation.AddAlignment(-12.0f);
                foreach (var v in world.Villages.Villages)
                    if (v.Center.DistanceTo(ev.Pos) <= 120.0f) v.Opinion = Math.Clamp(v.Opinion - 22.0f, -100.0f, 100.0f);
                return new(true, "强征游商车队财货与民夫（+70 银、+4 民夫，仁义 -12，周边村落好感暴跌）！");

            default:
                return new(true, "放行游商车队继续前行。");
        }
    }

    private void CheckCampNightEncounters(BattleWorld world, float now)
    {
        if (CampNightEncountered == null) return;
        bool isNight = world.EnvClock != null && world.EnvClock.IsNight();
        Squad target = null;
        int variant = 0;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != FactionDefs.Player || sq.IsDeserter || sq.IsCourier || !sq.SimActive) continue;
            if (world.GetSquadAliveCount(sq.Id) < 6) continue;
            if (sq.IsSleeping || (isNight && sq.SanityAvg < 80.0f))
            {
                target = sq;
                if (sq.SanityAvg < 72.0f) variant = 0;
                else if (world.Reputation.Alignment <= -15.0f) variant = 2;
                else variant = (int)(GD.Hash(new Vector2I(sq.Id, (int)now)) % 3u);
                break;
            }
        }
        if (target == null) return;

        CampNightEncountered.Invoke(new CampNightEvent
        {
            Variant = variant,
            SquadId = target.Id,
            Pos = world.GetSquadCentroid(target.Id),
            AtmosphereTag = BuildBattleAtmosphereTag(world),
        });
    }

    public static ParleySystem.ParleyOutcome ResolveCampNight(BattleWorld world, CampNightEvent ev, int branch)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var k = world.Kernel;
        if (ev.Variant == 0)
        {
            // 军中妖言与夜惊
            if (branch == 0)
            {
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        k.SanityArr[sid] = MathF.Min(100.0f, k.SanityArr[sid] + 22.0f);
                        k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 10.0f);
                    }
                }
                var av = world.Generals.GetPlayerAvatar();
                var avSq = av != null ? world.GetSquad(av.SquadId) : null;
                if (avSq != null)
                    foreach (int sid in avSq.SoldierIds) if (k.AliveArr[sid] != 0) k.StaminaArr[sid] = MathF.Max(20.0f, k.StaminaArr[sid] - 12.0f);
                world.Reputation.AddAlignment(4.0f);
                return new(true, "主帅亲提灯笼巡营安抚，谣言顿消！全军心神 +22、士气 +10（亲卫微疲）。");
            }
            if (branch == 1)
            {
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
                    foreach (int sid in sq.SoldierIds)
                        if (k.AliveArr[sid] != 0) k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 14.0f);
                }
                world.Reputation.AddAlignment(-4.0f);
                return new(true, "严令军中禁声、斩断妖言！全军士气 +14，仁义 -4。");
            }
            if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 15.0f)))
                return new(false, "军费不足（煮姜汤需 15 银）");
            foreach (var sq in world.Squads)
            {
                if (sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
                foreach (int sid in sq.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    k.SanityArr[sid] = MathF.Min(100.0f, k.SanityArr[sid] + 30.0f);
                    k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 12.0f);
                }
            }
            return new(true, "营中燃火煮姜汤驱寒压惊！全军心神 +30、士气 +12（花费 15 银）。");
        }
        if (ev.Variant == 1)
        {
            // 老卒篝火夜话
            if (branch == 0)
            {
                if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 18.0f)))
                    return new(false, "军费不足（赐酒封赏需 18 银）");
                var sq = world.GetSquad(ev.SquadId);
                if (sq != null)
                {
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        VeterancySystem.GrantXp(world, sid, 45);
                        k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 15.0f);
                    }
                }
                return new(true, "赐酒老卒、传扬百战军功！营中士卒斗志昂扬（经验 +45，士气 +15）。");
            }
            foreach (var g in world.Generals.Generals)
                if (g.Faction == FactionDefs.Player && g.Alive) g.WarcryReadyAt = world.SimTime;
            var sq2 = world.GetSquad(ev.SquadId);
            if (sq2 != null)
                foreach (int sid in sq2.SoldierIds) if (k.AliveArr[sid] != 0) k.SanityArr[sid] = MathF.Min(100.0f, k.SanityArr[sid] + 14.0f);
            return new(true, "借夜话顺势沙盘推演！全军心神 +14，主帅【战吼】冷却立即就绪！");
        }
        // Variant 2: 暗哨擒获可疑游士
        if (branch == 0)
        {
            if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, 20.0f)))
                return new(false, "军费不足（礼聘游士需 20 银）");
            string genIntel = "未在近处发现敌方主将。";
            foreach (var g in world.Generals.Generals)
            {
                if (g.Alive && g.Faction != FactionDefs.Player && world.Diplomacy.IsHostile(FactionDefs.Player, g.Faction))
                {
                    world.Villages?.IntelPings.Add(new VillageSystem.IntelPing { Pos = g.LastPos, Faction = g.Faction, Label = "将", ExpiresAt = world.SimTime + 45.0f });
                    genIntel = $"探知敌将【{g.Name}】性格为【{GeneralSystem.TraitNameCn(g.Trait)}】，已标其方位！";
                    break;
                }
            }
            world.Reputation.AddRenown(2.0f);
            return new(true, $"以礼礼聘游士充任向导：{genIntel}");
        }
        if (branch == 1)
        {
            world.Reputation.AddAlignment(-6.0f);
            foreach (var g in world.Generals.Generals)
            {
                if (g.Alive && g.Faction != FactionDefs.Player && world.Diplomacy.IsHostile(FactionDefs.Player, g.Faction))
                {
                    world.Villages?.IntelPings.Add(new VillageSystem.IntelPing { Pos = g.LastPos, Faction = g.Faction, Label = "将", ExpiresAt = world.SimTime + 35.0f });
                    return new(true, $"严刑拷问得知敌将【{g.Name}】性情【{GeneralSystem.TraitNameCn(g.Trait)}】！（仁义 -6）");
                }
            }
            return new(true, "严刑拷问后仅获零星军情（仁义 -6）。");
        }
        world.Reputation.AddAlignment(6.0f);
        return new(true, "礼遣游士离营，仁名远扬（仁义 +6）。");
    }

    private void CheckGeneralChallengeEncounters(BattleWorld world, float now)
    {
        if (GeneralChallengeEncountered == null) return;
        var avatar = world.Generals.GetPlayerAvatar();
        if (avatar == null || !avatar.Alive) return;

        foreach (var g in world.Generals.Generals)
        {
            if (!g.Alive || g.Faction == FactionDefs.Player) continue;
            if (!world.Diplomacy.IsHostile(FactionDefs.Player, g.Faction)) continue;
            if (_challengedGeneralIds.Contains(g.Id)) continue;
            var sq = world.GetSquad(g.SquadId);
            if (sq == null || !sq.SimActive || world.GetSquadAliveCount(sq.Id) < 12) continue;

            float d = g.LastPos.DistanceTo(avatar.LastPos);
            if (d < 26.0f || d > 78.0f) continue;

            _challengedGeneralIds.Add(g.Id);
            GeneralChallengeEncountered.Invoke(new GeneralChallengeEvent
            {
                EnemyGeneralId = g.Id,
                EnemyGeneralName = g.Name,
                EnemyTrait = g.Trait,
                EnemySquadId = sq.Id,
                EnemyFaction = g.Faction,
                EnemyPos = g.LastPos,
            });
            return;
        }
    }

    public static ParleySystem.ParleyOutcome ResolveGeneralChallenge(BattleWorld world, GeneralChallengeEvent ev, int branch)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var k = world.Kernel;
        var eSq = world.GetSquad(ev.EnemySquadId);
        var pCenter = world.GetPlayerArmyCenter();

        switch (branch)
        {
            case 0: // 欣然应战 · 鸣鼓对冲
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        k.SetTimedScale(k.HandlesArr[sid], "duel_fervor", new Vector4(1.16f, 1.12f, 1.20f, 1.10f), world.SimTime + 15.0f);
                        k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 15.0f);
                    }
                }
                if (eSq != null && world.GetSquadAliveCount(eSq.Id) > 0)
                    world.IssueSquadMoveOrder(eSq.Id, pCenter, (pCenter - eSq.AnchorPos).Angle(), forceMarch: true);
                world.Reputation.AddRenown(4.0f);
                return new(true, $"鸣鼓应战【{ev.EnemyGeneralName}】！我军全军激昂 15 秒（攻+16%/士气+15），敌将亲率本阵压来！");

            case 1: // 佯诺拖延 · 暗布两翼
                if (eSq != null)
                {
                    foreach (int sid in eSq.SoldierIds)
                        if (k.AliveArr[sid] != 0) k.SetTimedScale(k.HandlesArr[sid], "parley_delay", new Vector4(1.0f, 1.0f, 1.0f, 0.55f), world.SimTime + 6.5f);
                }
                world.Reputation.AddAlignment(-5.0f);
                return new(true, $"遣使虚与委蛇，令【{ev.EnemyGeneralName}】部阵脚迟疑 6.5 秒！速调两翼弓骑合围！（仁义 -5）");

            default: // 高挂免战 · 蓄锐待时
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        k.StaminaArr[sid] = MathF.Min(100.0f, k.StaminaArr[sid] + 20.0f);
                        k.SanityArr[sid] = MathF.Min(100.0f, k.SanityArr[sid] + 16.0f);
                        k.MoraleArr[sid] = MathF.Max(15.0f, k.MoraleArr[sid] - 5.0f);
                    }
                }
                if (ev.EnemyTrait == GeneralSystem.GeneralTrait.Reckless && eSq != null)
                {
                    world.IssueSquadMoveOrder(eSq.Id, pCenter, (pCenter - eSq.AnchorPos).Angle(), forceMarch: true, sprint: true);
                    return new(true, $"高挂免战牌蓄锐（体力+20、心神+16），【{ev.EnemyGeneralName}】暴怒失智、孤军疾冲而来！");
                }
                return new(true, "稳守营寨蓄锐待时（全军体力 +20、心神 +16，士气 -5）。");
        }
    }

    private static bool IsSquadVisibleToPlayer(BattleWorld world, Squad sq)
    {
        var k = world.Kernel;
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0 && k.VisibilityTierArr[sid] >= VisionDefs.Obscured) return true;
        return false;
    }

    private static bool IsPlayerInActiveMelee(BattleWorld world)
    {
        var k = world.Kernel;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != FactionDefs.Player || !sq.SimActive) continue;
            foreach (int sid in sq.SoldierIds)
                if (k.AliveArr[sid] != 0 && (k.StateArr[sid] == 2 || k.EngagedIdArr[sid] >= 0)) return true;
        }
        return false;
    }

    private static bool IsAnyPlayerSquadNear(BattleWorld world, Vector2 targetPos, float radiusM)
    {
        float rSq = radiusM * radiusM;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != FactionDefs.Player || world.GetSquadAliveCount(sq.Id) <= 0) continue;
            if (world.GetSquadCentroid(sq.Id).DistanceSquaredTo(targetPos) <= rSq) return true;
        }
        return false;
    }

    private static Vector2 FindOpenNear(BattleWorld world, Vector2 center, float minR, float maxR)
    {
        for (int i = 0; i < 12; i++)
        {
            float ang = world.Rng.Randf() * Mathf.Tau;
            float r = world.Rng.RandfRange(minR, maxR);
            var p = center + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * r;
            if (world.IsPointTraversable(p, 0) && (world.Terrain == null || world.Terrain.GetWaterDepth(p) <= TerrainField.ShallowWaterMin))
                return p;
        }
        return center;
    }
}
