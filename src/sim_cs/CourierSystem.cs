using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Physical Battlefield Communications &amp; Castle Relief System:
/// 1. Besieged enemy fortresses open their gate and dispatch real physical Cavalry Distress Couriers
///    (daytime dash or nocturnal stealth slip-out). Intercepting them cancels relief &amp; shakes garrison morale!
/// 2. Neighboring allied fortresses / armies can also send autonomous relief after sustained siege.
/// 3. Player squads far from the Player Avatar (> 58m) autonomously defend themselves when attacked and
///    dispatch real physical Messenger soldiers to run back to the Player Avatar. If wiped out or the
///    messenger is killed en route, NO magical radio alert arrives!
/// </summary>
public sealed class CourierSystem
{
    public const float PlayerCommandRadiusM = 58.0f;
    public const float AutonomousDefenseRadiusM = 24.0f;
    public const float MessengerTriggerRadiusM = 30.0f;
    public const float MessengerDeliverRadiusM = 14.0f;
    public const float MessengerCooldownSec = 28.0f;

    public const float FortressSiegeDetectRadiusM = 46.0f;
    public const float CourierEscapeDistM = 165.0f;
    public const float CourierReachGoalDistM = 16.0f;
    public const float AutonomousReliefDelaySec = 42.0f;
    public const float AutonomousReliefRangeM = 260.0f;
    public const float InterceptGarrisonMoraleShock = 14.0f;

    private sealed class FortressReliefState
    {
        public float SiegeStartTime = -1.0f;
        public bool DistressDispatched;
        public bool DistressIntercepted;
        public bool ReliefDispatched;
        public bool AutonomousReliefSent;
        public int ActiveCourierSquadId = -1;
        public bool PreferNightSlip;
    }

    public sealed class CapturedDispatchEvent
    {
        public int FortressId;
        public string FortressName;
        public int EnemyFaction;
        public Vector2 InterceptPos;
        public Vector2 FortressPos;
        public int WeakestNeighborId = -1;
        public string WeakestNeighborName = string.Empty;
        public Vector2 WeakestNeighborPos = Vector2.Inf;
        public int WeakestNeighborStrength;
    }

    public readonly record struct DangerAlert(Vector2 Pos, float CreatedAt, float DurationSec, string Reason);

    public readonly List<DangerAlert> PlayerDangerAlerts = new();
    public event Action<CapturedDispatchEvent> DistressDispatchCaptured;
    public event Action<Vector2, bool> CourierAlertFired;

    private readonly Dictionary<int, FortressReliefState> _fortStates = new();
    private float _accum;
    private const float StepIntervalSec = 0.50f;

    public int TotalDistressCouriersSent { get; private set; }
    public int TotalCouriersIntercepted { get; private set; }
    public int TotalReliefArmiesSpawned { get; private set; }
    public int TotalForgedAmbushTraps { get; private set; }
    public int TotalDangerAlertsEmitted { get; private set; }
    public int TotalFriendlyMessengersSent { get; private set; }
    public int TotalFriendlyReportsDelivered { get; private set; }

    public static string StanceNameCn(DetachedStance stance) => stance switch
    {
        DetachedStance.RetreatIfOutnumbered => "遇强则撤",
        DetachedStance.SilentAmbush => "静默伏击",
        _ => "死守待援",
    };

    public void Reset()
    {
        _fortStates.Clear();
        PlayerDangerAlerts.Clear();
        _accum = 0.0f;
        TotalDistressCouriersSent = 0;
        TotalCouriersIntercepted = 0;
        TotalReliefArmiesSpawned = 0;
        TotalForgedAmbushTraps = 0;
        TotalDangerAlertsEmitted = 0;
        TotalFriendlyMessengersSent = 0;
        TotalFriendlyReportsDelivered = 0;
    }

    public void EmitDangerAlert(BattleWorld world, Vector2 pos, string reason = "险情告警", float durationSec = 6.0f)
    {
        if (world == null || !pos.IsFinite()) return;
        float now = world.SimTime;
        // Deduplicate alerts within 24m in the last 2.4s so the minimap ring stays crisp
        for (int i = 0; i < PlayerDangerAlerts.Count; i++)
        {
            var ex = PlayerDangerAlerts[i];
            if ((now - ex.CreatedAt) < 2.4f && ex.Pos.DistanceSquaredTo(pos) <= 24.0f * 24.0f)
                return;
        }
        PlayerDangerAlerts.Add(new DangerAlert(pos, now, durationSec, reason));
        TotalDangerAlertsEmitted++;
        CourierAlertFired?.Invoke(pos, true);
    }

    public bool HasRecentDangerAlert(BattleWorld world, float windowSec = 6.0f)
    {
        if (world == null || PlayerDangerAlerts.Count == 0) return false;
        float now = world.SimTime;
        for (int i = 0; i < PlayerDangerAlerts.Count; i++)
            if ((now - PlayerDangerAlerts[i].CreatedAt) <= windowSec) return true;
        return false;
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null) return;
        _accum += dt;
        if (_accum < StepIntervalSec) return;
        _accum = 0.0f;

        float now = world.SimTime;
        for (int i = PlayerDangerAlerts.Count - 1; i >= 0; i--)
            if (now >= PlayerDangerAlerts[i].CreatedAt + PlayerDangerAlerts[i].DurationSec)
                PlayerDangerAlerts.RemoveAt(i);

        StepActiveCouriers(world, now);
        StepFortressSiegeRelief(world, now);
        StepDetachedFriendlySquads(world, now);
    }

    private void StepActiveCouriers(BattleWorld world, float now)
    {
        var avatar = world.Generals.GetPlayerAvatar();
        bool avatarAlive = avatar != null && avatar.Alive;
        Vector2 avatarPos = avatarAlive ? avatar.LastPos : Vector2.Inf;

        var snapshot = new List<Squad>(world.Squads);
        foreach (var sq in snapshot)
        {
            if (!sq.IsCourier || !sq.SimActive) continue;
            int alive = world.GetSquadAliveCount(sq.Id);

            if (sq.CourierRole == CourierKind.EnemyDistress)
            {
                var fort = world.Fortresses.GetFortress(sq.CourierSourceId);
                if (alive <= 0) continue; // handled in fortress check
                var curPos = world.GetSquadCentroid(sq.Id);

                bool reachedGoal = sq.CourierGoalPos.IsFinite() && curPos.DistanceTo(sq.CourierGoalPos) <= CourierReachGoalDistM;
                bool escapedFar = fort != null && curPos.DistanceTo(fort.Center) >= CourierEscapeDistM;
                if (reachedGoal || escapedFar)
                {
                    // Courier escaped & delivered distress call -> spawn real Relief Army!
                    if (fort != null && !fort.Captured && _fortStates.TryGetValue(fort.Id, out var st) && !st.ReliefDispatched)
                    {
                        st.ReliefDispatched = true;
                        st.ActiveCourierSquadId = -1;
                        SpawnReliefArmyForFortress(world, fort, sq.CourierGoalPos.IsFinite() ? sq.CourierGoalPos : curPos, fromCourier: true);
                    }
                    // Retire courier cleanly
                    RetireCourierSquad(world, sq);
                    continue;
                }

                // Keep sprinting toward escape/neighbor goal
                if (!sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length && sq.CourierGoalPos.IsFinite())
                {
                    var stepGoal = ClampGoalToNav(world, curPos, sq.CourierGoalPos);
                    world.IssueSquadMoveOrder(sq.Id, stepGoal, (stepGoal - curPos).Angle(),
                        forceMarch: true, append: false, rallyMode: true, sprint: sq.StaminaAvg >= 18.0f);
                }
            }
            else if (sq.CourierRole == CourierKind.FriendlyReport)
            {
                if (alive <= 0) continue; // Killed en route -> silent! No radio report!
                if (!avatarAlive) continue;

                var curPos = world.GetSquadCentroid(sq.Id);
                if (curPos.DistanceTo(avatarPos) <= MessengerDeliverRadiusM)
                {
                    // Physically reached Player Avatar -> deliver urgent battle report!
                    TotalFriendlyReportsDelivered++;
                    var alertPos = sq.CourierAlertPos.IsFinite() ? sq.CourierAlertPos : curPos;
                    string dirCn = BearingText(alertPos - avatarPos);
                    float distM = alertPos.DistanceTo(avatarPos);
                    CourierAlertFired?.Invoke(avatarPos, false);
                    world.PostTacticalNotice($"传令兵急报：{dirCn}约 {distM:F0}m 外派分队遭敌袭击！已于小地图标示方位！");
                    world.Villages?.IntelPings.Add(new VillageSystem.IntelPing
                    {
                        Pos = alertPos,
                        Faction = FactionDefs.Imperial,
                        Label = "急报!",
                        ExpiresAt = now + 26.0f,
                    });

                    // Rejoin avatar's squad cleanly
                    sq.CourierRole = CourierKind.None;
                    var avSq = world.GetSquad(avatar.SquadId);
                    if (avSq != null && avSq.Id != sq.Id && world.GetSquadAliveCount(avSq.Id) > 0)
                        world.MergeSquads(new[] { avSq.Id, sq.Id });
                    continue;
                }

                // Continuously home in on moving Player Avatar
                if (sq.TargetPos.DistanceSquaredTo(avatarPos) > 100.0f || (!sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length))
                {
                    var stepGoal = ClampGoalToNav(world, curPos, avatarPos);
                    world.IssueSquadMoveOrder(sq.Id, stepGoal, (stepGoal - curPos).Angle(),
                        forceMarch: true, append: false, rallyMode: true, sprint: sq.StaminaAvg >= 15.0f);
                }
            }
        }
    }

    private void StepFortressSiegeRelief(BattleWorld world, float now)
    {
        if (world.Fortresses == null || world.Fortresses.IsEmpty()) return;
        bool isNight = world.EnvClock != null && world.EnvClock.IsNight();

        foreach (var fort in world.Fortresses.Fortresses)
        {
            if (fort.IsCamp || fort.Captured || fort.OwnerFaction == FactionDefs.Player) continue;
            if (!_fortStates.TryGetValue(fort.Id, out var st))
            {
                st = new FortressReliefState
                {
                    // Roughly 40% of castles prefer slipping their distress courier out under night cover!
                    PreferNightSlip = (GD.Hash(new Vector2I(fort.Id * 31 + 7, fort.Tier)) & 7) < 3,
                };
                _fortStates[fort.Id] = st;
            }

            // Check if an active distress courier was intercepted/killed by player!
            if (st.ActiveCourierSquadId >= 0)
            {
                var csq = world.GetSquad(st.ActiveCourierSquadId);
                if (csq == null || world.GetSquadAliveCount(csq.Id) <= 0)
                {
                    st.ActiveCourierSquadId = -1;
                    if (!st.ReliefDispatched)
                    {
                        st.DistressIntercepted = true;
                        TotalCouriersIntercepted++;
                        world.Reputation.AddRenown(4.0f);
                        ApplyGarrisonMoraleShock(world, fort, InterceptGarrisonMoraleShock);
                        var interceptPos = csq != null ? csq.AnchorPos : fort.Center;
                        CourierAlertFired?.Invoke(interceptPos, true);
                        world.PostTacticalNotice($"截杀【{fort.DisplayName}】求援骑兵！缴获加密军令，敌城外援断绝、守军士气大跌（威望 +4）！");

                        var weakest = FindWeakestNeighborFortress(world, fort);
                        DistressDispatchCaptured?.Invoke(new CapturedDispatchEvent
                        {
                            FortressId = fort.Id,
                            FortressName = fort.DisplayName,
                            EnemyFaction = fort.OwnerFaction,
                            InterceptPos = interceptPos,
                            FortressPos = fort.Center,
                            WeakestNeighborId = weakest.Fort?.Id ?? -1,
                            WeakestNeighborName = weakest.Fort?.DisplayName ?? string.Empty,
                            WeakestNeighborPos = weakest.Fort?.Center ?? Vector2.Inf,
                            WeakestNeighborStrength = weakest.Strength,
                        });
                    }
                }
            }

            // Detect active siege (damaged wall/gate OR hostile army close to castle)
            bool underSiege = IsFortressUnderSiege(world, fort);
            if (!underSiege) continue;

            if (st.SiegeStartTime < 0.0f) st.SiegeStartTime = now;
            float siegeDuration = now - st.SiegeStartTime;

            // 1. Dispatch physical Cavalry Distress Courier out through the fortress gate!
            if (!st.DistressDispatched)
            {
                bool shouldLaunchNow = !st.PreferNightSlip || isNight || siegeDuration >= 18.0f;
                if (shouldLaunchNow && siegeDuration >= 3.0f)
                {
                    var courierSq = TryDispatchFortressCourier(world, fort, isNight);
                    if (courierSq != null)
                    {
                        st.DistressDispatched = true;
                        st.ActiveCourierSquadId = courierSq.Id;
                        TotalDistressCouriersSent++;
                    }
                }
            }

            // 2. Autonomous relief from neighboring fortress / rear garrison after prolonged siege (even without courier!)
            if (!st.AutonomousReliefSent && !st.ReliefDispatched && world.IsInfiniteWorld && siegeDuration >= AutonomousReliefDelaySec)
            {
                var helperOrigin = FindAutonomousReliefOrigin(world, fort);
                if (helperOrigin.IsFinite())
                {
                    st.AutonomousReliefSent = true;
                    SpawnReliefArmyForFortress(world, fort, helperOrigin, fromCourier: false);
                }
            }
        }
    }

    public Squad TryDispatchFortressCourier(BattleWorld world, FortressSystem.Fortress fort, bool stealthNight)
    {
        if (world == null || fort == null) return null;
        FortressSystem.WallSegment gateSeg = null;
        foreach (int segId in fort.WallSegmentIds)
        {
            var seg = world.Fortresses.WallSegments[segId];
            if (seg.Kind == FortressSystem.KindGate) { gateSeg = seg; break; }
        }
        if (gateSeg == null) return null;

        // Open intact gate so the courier riders physically exit through the gate!
        if (!gateSeg.IsBreached)
        {
            if (world.Fortresses.SetGateOpen(world, gateSeg, true, holdSec: 6.5f))
                world.EnsureNavGridReady();
        }

        // Choose escape destination: nearest other allied fortress, or rear open terrain away from attackers
        Vector2 escapeGoal = FindCourierDestination(world, fort, gateSeg);
        Vector2 spawnPos = gateSeg.Center - gateSeg.OutwardNormal * (gateSeg.HalfThickness + 3.2f);
        if (!world.IsPointTraversable(spawnPos, fort.OwnerFaction))
            spawnPos = fort.KeepPos;

        var courierSq = world.SpawnSquad(fort.OwnerFaction, UnitDefs.Cavalry, 4, spawnPos, gateSeg.OutwardNormal.Angle(), 2, 1.8f, 1.8f);
        if (courierSq == null) return null;

        courierSq.CourierRole = CourierKind.EnemyDistress;
        courierSq.CourierSourceId = fort.Id;
        courierSq.CourierGoalPos = escapeGoal;
        courierSq.SimActive = true;
        if (stealthNight) courierSq.TacticalRole = SquadTacticalRole.NightRaid;

        var exitPt = gateSeg.Center + gateSeg.OutwardNormal * (gateSeg.HalfThickness + 10.0f);
        var firstGoal = world.IsPointTraversable(exitPt, fort.OwnerFaction) ? exitPt : ClampGoalToNav(world, spawnPos, escapeGoal);
        world.IssueSquadMoveOrder(courierSq.Id, firstGoal, (firstGoal - spawnPos).Angle(),
            forceMarch: true, append: false, rallyMode: true, sprint: !stealthNight);
        return courierSq;
    }

    private void SpawnReliefArmyForFortress(BattleWorld world, FortressSystem.Fortress fort, Vector2 originPos, bool fromCourier)
    {
        int infCnt = fort.Tier >= 3 ? 40 : (fort.Tier == 2 ? 28 : 18);
        int cavCnt = fort.Tier >= 3 ? 20 : (fort.Tier == 2 ? 14 : 10);
        if (!fromCourier)
        {
            infCnt = Math.Max(12, infCnt * 2 / 3);
            cavCnt = Math.Max(8, cavCnt * 2 / 3);
        }

        // Spawn inside current nav window edge in direction of originPos so they march cleanly into battle
        var dirFromFort = (originPos - fort.Center);
        dirFromFort = dirFromFort.LengthSquared() > 1.0f ? dirFromFort.Normalized() : Vector2.Right;
        var spawnCenter = ClampGoalToNav(world, fort.Center, fort.Center + dirFromFort * 92.0f);
        if (!world.IsPointTraversable(spawnCenter, fort.OwnerFaction))
            spawnCenter = fort.Center + dirFromFort * 56.0f;
        if (!world.IsPointTraversable(spawnCenter, fort.OwnerFaction)) return;

        float faceFort = (fort.Center - spawnCenter).Angle();
        var rInf = world.SpawnSquad(fort.OwnerFaction, UnitDefs.Infantry, infCnt, spawnCenter, faceFort, 6, 1.5f, 1.5f);
        var rCav = world.SpawnSquad(fort.OwnerFaction, UnitDefs.Cavalry, cavCnt, spawnCenter + dirFromFort.Orthogonal() * 9.0f, faceFort, 4, 2.0f, 2.0f);
        if (rInf != null)
        {
            rInf.SimActive = true;
            world.IssueSquadMoveOrder(rInf.Id, fort.Center, faceFort, forceMarch: true);
        }
        if (rCav != null)
        {
            rCav.SimActive = true;
            world.IssueSquadMoveOrder(rCav.Id, fort.Center, faceFort, forceMarch: true);
        }
        TotalReliefArmiesSpawned++;

        string reason = fromCourier ? "敌军求援信使突围成功" : "邻近敌军自发前来解围";
        CourierAlertFired?.Invoke(spawnCenter, true);
        world.PostTacticalNotice($"{reason}！约 {infCnt + cavCnt} 名敌方援军正驰援【{fort.DisplayName}】！");
    }

    public ParleySystem.ParleyOutcome ResolveCapturedDispatch(BattleWorld world, CapturedDispatchEvent ev, int branch)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        var fort = world.Fortresses.GetFortress(ev.FortressId);
        float now = world.SimTime;

        switch (branch)
        {
            case 0: // 破译布防密信 · 侦知周边敌城虚实
            {
                if (fort != null) ApplyGarrisonMoraleShock(world, fort, 6.0f);
                var targetFort = ev.WeakestNeighborId >= 0 ? world.Fortresses.GetFortress(ev.WeakestNeighborId) : fort;
                if (targetFort != null)
                {
                    targetFort.Discovered = true;
                    targetFort.IntelProgress = 100.0f;
                    targetFort.IntelFreshTimer = MathF.Max(targetFort.IntelFreshTimer, 90.0f);
                    world.Villages?.IntelPings.Add(new VillageSystem.IntelPing
                    {
                        Pos = targetFort.Center,
                        Faction = ev.EnemyFaction,
                        Label = "虚",
                        ExpiresAt = now + 50.0f,
                    });
                }
                // Also mark nearest enemy field forces
                int pinged = 0;
                foreach (var sq in world.Squads)
                {
                    if (sq.Faction == ev.EnemyFaction && sq.SimActive && world.GetSquadAliveCount(sq.Id) >= 6 && pinged < 3)
                    {
                        world.Villages?.IntelPings.Add(new VillageSystem.IntelPing
                        {
                            Pos = world.GetSquadCentroid(sq.Id),
                            Faction = ev.EnemyFaction,
                            Label = "敌",
                            ExpiresAt = now + 35.0f,
                        });
                        pinged++;
                    }
                }
                string extra = !string.IsNullOrEmpty(ev.WeakestNeighborName)
                    ? $"探明邻城【{ev.WeakestNeighborName}】防务空虚（守军约 {ev.WeakestNeighborStrength} 人），已标于小地图！"
                    : $"已破译【{ev.FortressName}】城防弱点并标出附近敌军动向！";
                return new(true, $"破译敌军密信：{extra}");
            }

            case 1: // 伪造敌将手令 · 诱敌援军孤军入瓮！
            {
                var avatar = world.Generals.GetPlayerAvatar();
                var ambushCenter = (avatar != null && avatar.Alive) ? avatar.LastPos : world.GetPlayerArmyCenter();
                var fromDir = (ev.FortressPos - ambushCenter);
                fromDir = fromDir.LengthSquared() > 1.0f ? fromDir.Normalized() : Vector2.Right;
                var spawnOrigin = ClampGoalToNav(world, ambushCenter, ambushCenter + fromDir * 72.0f);
                if (!world.IsPointTraversable(spawnOrigin, ev.EnemyFaction))
                    spawnOrigin = ClampGoalToNav(world, ambushCenter, ambushCenter - fromDir * 60.0f);
                var lureTarget = ClampGoalToNav(world, spawnOrigin, ambushCenter + fromDir * 22.0f);
                float face = (lureTarget - spawnOrigin).Angle();

                var decoyInf = world.SpawnSquad(ev.EnemyFaction, UnitDefs.Infantry, 16, spawnOrigin, face, 4, 1.5f, 1.5f);
                var decoyCav = world.SpawnSquad(ev.EnemyFaction, UnitDefs.Cavalry, 8, spawnOrigin + fromDir.Orthogonal() * 7.0f, face, 4, 2.0f, 2.0f);
                var k = world.Kernel;
                void ApplyDeceivedDebuff(Squad sq)
                {
                    if (sq == null) return;
                    sq.SimActive = true;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        k.StaminaArr[sid] = MathF.Max(22.0f, k.StaminaArr[sid] - 32.0f);
                        k.SanityArr[sid] = MathF.Max(30.0f, k.SanityArr[sid] - 25.0f);
                        if (world.MoraleEnabled) world.MoraleSystem.ApplyShock(k, sid, 15.0f);
                    }
                    world.IssueSquadMoveOrder(sq.Id, lureTarget, face, forceMarch: true);
                }
                ApplyDeceivedDebuff(decoyInf);
                ApplyDeceivedDebuff(decoyCav);
                TotalForgedAmbushTraps++;
                world.Reputation.AddRenown(3.0f);
                world.Villages?.IntelPings.Add(new VillageSystem.IntelPing
                {
                    Pos = spawnOrigin,
                    Faction = ev.EnemyFaction,
                    Label = "诱",
                    ExpiresAt = now + 35.0f,
                });
                return new(true, $"伪造【{ev.FortressName}】将令成功！24 名敌方援军中计急行、正疲惫踏入我军伏击圈！（体力-32%，心神-25，士气-15）");
            }

            default: // 悬首城下 · 攻心瓦解守军
            {
                if (fort != null)
                {
                    ApplyGarrisonMoraleShock(world, fort, 18.0f);
                    var k = world.Kernel;
                    foreach (int sqId in fort.GarrisonSquadIds)
                    {
                        var gsq = world.GetSquad(sqId);
                        if (gsq == null) continue;
                        foreach (int sid in gsq.SoldierIds)
                            if (k.AliveArr[sid] != 0) k.SanityArr[sid] = MathF.Max(15.0f, k.SanityArr[sid] - 14.0f);
                    }
                }
                world.Reputation.AddRenown(5.0f);
                world.Reputation.AddAlignment(-6.0f);
                return new(true, $"悬信使首级于【{ev.FortressName}】城下！守军肝胆俱裂（士气-18、心神-14，威望+5，仁义-6）！");
            }
        }
    }

    private static (FortressSystem.Fortress Fort, int Strength) FindWeakestNeighborFortress(BattleWorld world, FortressSystem.Fortress exclude)
    {
        FortressSystem.Fortress best = null;
        int bestStr = int.MaxValue;
        foreach (var f in world.Fortresses.Fortresses)
        {
            if (f.Id == exclude.Id || f.IsCamp || f.Captured || f.OwnerFaction != exclude.OwnerFaction) continue;
            int str = 0;
            if (f.GarrisonVirtualized && f.VirtualGarrison != null)
            {
                if (f.VirtualGarrison.TryGetValue("infantry", out var vi)) str += (int)vi;
                if (f.VirtualGarrison.TryGetValue("archer", out var va)) str += (int)va;
                if (f.VirtualGarrison.TryGetValue("cavalry", out var vc)) str += (int)vc;
            }
            else
            {
                foreach (int sqId in f.GarrisonSquadIds) str += world.GetSquadAliveCount(sqId);
            }
            if (str < bestStr) { bestStr = str; best = f; }
        }
        return (best, best != null ? bestStr : 0);
    }

    private void StepDetachedFriendlySquads(BattleWorld world, float now)
    {
        var avatar = world.Generals.GetPlayerAvatar();
        Vector2 avatarPos = (avatar != null && avatar.Alive) ? avatar.LastPos : Vector2.Zero;
        float cmdSq = PlayerCommandRadiusM * PlayerCommandRadiusM;

        var snapshot = new List<Squad>(world.Squads);
        var k = world.Kernel;

        foreach (var sq in snapshot)
        {
            if (sq.Faction != FactionDefs.Player || !sq.SimActive || sq.IsDeserter || sq.IsCourier || sq.IsSleeping || sq.IsBaggageTrain || sq.IsGrainConvoy)
                continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            if (alive <= 0) continue;

            var sqPos = world.GetSquadCentroid(sq.Id);

            // Check for nearby hostile threat or active combat (emit expanding red minimap alert on ANY player crisis!)
            Squad nearestThreat = FindNearestHostileSquad(world, FactionDefs.Player, sqPos, MessengerTriggerRadiusM, out float threatDist);
            bool inCombat = (now - sq.LastUnderArrowFireAt) <= 3.0f;
            if (!inCombat)
            {
                foreach (int sid in sq.SoldierIds)
                {
                    if (k.AliveArr[sid] != 0 && (k.EngagedIdArr[sid] >= 0 || (now - k.LastCombatTimeArr[sid]) <= 2.5f))
                    { inCombat = true; break; }
                }
            }

            if ((inCombat || (nearestThreat != null && threatDist <= AutonomousDefenseRadiusM)) && (now - sq.LastMessengerSentAt) >= 6.5f)
            {
                sq.LastMessengerSentAt = now;
                EmitDangerAlert(world, sqPos, inCombat ? "部队交战遇险" : "发现近敌险情");
            }

            // Scouting squads evade enemies automatically via FieldOrders.StepPlayerScout — never force them into combat!
            if (sq.IsScouting) continue;

            // Squads within Player Avatar command aura stay under direct player orders (no autonomous override)
            if (avatar != null && avatar.Alive && (sq.Id == avatar.SquadId || sqPos.DistanceSquaredTo(avatarPos) <= cmdSq))
                continue;

            // 1. Detached Stance Execution (临行军令：死守待援 / 遇强则撤 / 静默伏击)
            if (sq.DetachedOrder == DetachedStance.SilentAmbush)
            {
                // Stay stealthy & hold fire until hostile steps into point-blank ambush range (<= 11.5m) or hits us!
                if (!inCombat && (nearestThreat == null || threatDist > 11.5f))
                {
                    if (sq.TacticalRole != SquadTacticalRole.NightRaid)
                        sq.TacticalRole = SquadTacticalRole.NightRaid;
                }
                else if (nearestThreat != null && (threatDist <= 11.5f || inCombat))
                {
                    if (sq.TacticalRole == SquadTacticalRole.NightRaid)
                        sq.TacticalRole = SquadTacticalRole.Standard;
                    var threatPos = world.GetSquadCentroid(nearestThreat.Id);
                    if (sq.AttackId < 0)
                    {
                        foreach (int esid in nearestThreat.SoldierIds)
                        {
                            if (k.AliveArr[esid] == 0) continue;
                            k.SanityArr[esid] = MathF.Max(15.0f, k.SanityArr[esid] - 10.0f);
                            if (world.MoraleEnabled) world.MoraleSystem.ApplyShock(k, esid, 14.0f);
                        }
                        FieldOrders.Attack(world, sq, nearestThreat.Id, false, false, threatPos, default, autoEngage: true);
                    }
                    EmitDangerAlert(world, sqPos, "伏击队暴起交锋");
                }
                continue;
            }

            if (sq.DetachedOrder == DetachedStance.RetreatIfOutnumbered && nearestThreat != null && threatDist <= MessengerTriggerRadiusM)
            {
                int hostileStrength = CountHostilesNear(world, FactionDefs.Player, sqPos, MessengerTriggerRadiusM);
                if (hostileStrength >= Math.Max(alive + 2, (int)MathF.Ceiling(alive * 1.4f)))
                {
                    EmitDangerAlert(world, sqPos, "敌众我寡·分队撤退");
                    var toAvatar = (avatarPos - sqPos);
                    var dir = toAvatar.LengthSquared() > 1.0f ? toAvatar.Normalized() : Vector2.Left;
                    var retreatGoal = ClampGoalToNav(world, sqPos, sqPos + dir * 32.0f);
                    if (!sq.ForceMarch || sq.TargetPos.DistanceSquaredTo(retreatGoal) > 64.0f)
                        world.IssueSquadMoveOrder(sq.Id, retreatGoal, dir.Angle(), forceMarch: true, append: false, rallyMode: true, sprint: sq.StaminaAvg >= 35.0f);
                    continue;
                }
            }

            // Default (HoldToDeath) OR outnumbered threshold not met: active self-defense within 24m!
            if (nearestThreat != null && threatDist <= AutonomousDefenseRadiusM && !sq.ForceMarch)
            {
                var threatPos = world.GetSquadCentroid(nearestThreat.Id);
                if (sq.UnitType == UnitDefs.Archer && threatDist <= 11.5f)
                {
                    var away = (sqPos - threatPos).Normalized();
                    var fallback = sqPos + away * 9.5f;
                    if (world.IsPointTraversable(fallback, FactionDefs.Player))
                        world.IssueSquadMoveOrder(sq.Id, fallback, (threatPos - fallback).Angle(), false, false, false, true, false, true);
                }
                else if (sq.AttackId < 0 && sq.OrderKind == OrderKind.Hold)
                {
                    sq.GuardAnchor = sqPos;
                    sq.GuardRadius = AutonomousDefenseRadiusM + 4.0f;
                    sq.ResumeOrderKind = OrderKind.Guard;
                    sq.AutoEngaging = true;
                    FieldOrders.Attack(world, sq, nearestThreat.Id, false, false, threatPos, default, autoEngage: true);
                }
            }
        }
    }

    private void DispatchFriendlyMessenger(BattleWorld world, Squad sourceSq, Vector2 sourcePos, Vector2 avatarPos)
    {
        var k = world.Kernel;
        int take = (!sourceSq.IsScouting && world.GetSquadAliveCount(sourceSq.Id) >= 8) ? 2 : 1;
        var picked = new List<int>(take);
        // Prefer mounted soldier if mixed, and never pick a general
        foreach (int sid in sourceSq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            if (world.Generals.GetGeneralBySoldierId(sid) != null) continue;
            if (k.IsUnitMounted(k.UnitTypeIdArr[sid]))
            {
                picked.Add(sid);
                if (picked.Count >= take) break;
            }
        }
        if (picked.Count < take)
        {
            foreach (int sid in sourceSq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0 || picked.Contains(sid)) continue;
                if (world.Generals.GetGeneralBySoldierId(sid) != null) continue;
                picked.Add(sid);
                if (picked.Count >= take) break;
            }
        }
        if (picked.Count == 0) return;

        var stepGoal = ClampGoalToNav(world, sourcePos, avatarPos);
        int msgId = world.DetachSoldiersToNewSquad(picked, stepGoal, (stepGoal - sourcePos).Angle(), hasMoveOrder: false);
        var msgSq = world.GetSquad(msgId);
        if (msgSq == null) return;

        msgSq.CourierRole = CourierKind.FriendlyReport;
        msgSq.CourierSourceId = sourceSq.Id;
        msgSq.CourierGoalPos = avatarPos;
        msgSq.CourierAlertPos = sourcePos;
        msgSq.SimActive = true;
        TotalFriendlyMessengersSent++;

        world.IssueSquadMoveOrder(msgSq.Id, stepGoal, (stepGoal - sourcePos).Angle(),
            forceMarch: true, append: false, rallyMode: true, sprint: true);
    }

    private static bool IsFortressUnderSiege(BattleWorld world, FortressSystem.Fortress fort)
    {
        foreach (int segId in fort.WallSegmentIds)
        {
            var seg = world.Fortresses.WallSegments[segId];
            if (seg.IsBreached || seg.Hp < seg.MaxHp - 5.0f) return true;
        }
        float rSq = FortressSiegeDetectRadiusM * FortressSiegeDetectRadiusM;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.IsDeserter || world.GetSquadAliveCount(sq.Id) <= 0) continue;
            if (!world.Diplomacy.IsHostile(fort.OwnerFaction, sq.Faction)) continue;
            if (world.GetSquadCentroid(sq.Id).DistanceSquaredTo(fort.Center) <= rSq)
                return true;
        }
        return false;
    }

    private static Vector2 FindCourierDestination(BattleWorld world, FortressSystem.Fortress fort, FortressSystem.WallSegment gateSeg)
    {
        // Nearest neighboring friendly fortress first
        Vector2 best = Vector2.Inf;
        float bestSq = 480.0f * 480.0f;
        foreach (var other in world.Fortresses.Fortresses)
        {
            if (other.Id == fort.Id || other.IsCamp || other.Captured || other.OwnerFaction != fort.OwnerFaction) continue;
            float dSq = other.Center.DistanceSquaredTo(fort.Center);
            if (dSq < bestSq) { bestSq = dSq; best = other.Center; }
        }
        if (best.IsFinite()) return best;

        // Otherwise ride out the gate and swing around toward the rear flank away from attacking army
        var playerCenter = world.GetPlayerArmyCenter();
        var away = (fort.Center - playerCenter);
        var dir = away.LengthSquared() > 1.0f ? away.Normalized() : gateSeg.OutwardNormal;
        // Swing perpendicular to the gate if away points back into the castle
        if (dir.Dot(gateSeg.OutwardNormal) < -0.2f)
            dir = gateSeg.OutwardNormal.Orthogonal();
        return fort.Center + dir * 180.0f;
    }

    private static Vector2 FindAutonomousReliefOrigin(BattleWorld world, FortressSystem.Fortress besieged)
    {
        float bestSq = AutonomousReliefRangeM * AutonomousReliefRangeM;
        Vector2 best = Vector2.Inf;
        foreach (var other in world.Fortresses.Fortresses)
        {
            if (other.Id == besieged.Id || other.IsCamp || other.Captured || other.OwnerFaction != besieged.OwnerFaction) continue;
            float dSq = other.Center.DistanceSquaredTo(besieged.Center);
            if (dSq <= bestSq) { bestSq = dSq; best = other.Center; }
        }
        if (best.IsFinite()) return best;

        // Or nearby friendly field army outside the fortress
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != besieged.OwnerFaction || sq.IsDeserter || sq.IsCourier || world.GetSquadAliveCount(sq.Id) < 12) continue;
            if (besieged.GarrisonSquadIds.Contains(sq.Id)) continue;
            float dSq = sq.AnchorPos.DistanceSquaredTo(besieged.Center);
            if (dSq >= 55.0f * 55.0f && dSq <= bestSq) { bestSq = dSq; best = sq.AnchorPos; }
        }
        return best;
    }

    private static void ApplyGarrisonMoraleShock(BattleWorld world, FortressSystem.Fortress fort, float shock)
    {
        if (!world.MoraleEnabled) return;
        var k = world.Kernel;
        foreach (int sqId in fort.GarrisonSquadIds)
        {
            var sq = world.GetSquad(sqId);
            if (sq == null) continue;
            foreach (int sid in sq.SoldierIds)
                if (k.AliveArr[sid] != 0) world.MoraleSystem.ApplyShock(k, sid, shock);
        }
    }

    private static Squad FindNearestHostileSquad(BattleWorld world, int myFaction, Vector2 pos, float maxDistM, out float distOut)
    {
        float bestSq = maxDistM * maxDistM;
        Squad best = null;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.IsDeserter || FactionDefs.IsNonCombatant(sq.Faction)) continue;
            if (!world.Diplomacy.IsHostile(myFaction, sq.Faction) || world.GetSquadAliveCount(sq.Id) <= 0) continue;
            float dSq = world.GetSquadCentroid(sq.Id).DistanceSquaredTo(pos);
            if (dSq <= bestSq) { bestSq = dSq; best = sq; }
        }
        distOut = best != null ? MathF.Sqrt(bestSq) : float.PositiveInfinity;
        return best;
    }

    private static int CountHostilesNear(BattleWorld world, int myFaction, Vector2 pos, float radiusM)
    {
        float rSq = radiusM * radiusM;
        int total = 0;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.IsDeserter || FactionDefs.IsNonCombatant(sq.Faction)) continue;
            if (!world.Diplomacy.IsHostile(myFaction, sq.Faction)) continue;
            int cnt = world.GetSquadAliveCount(sq.Id);
            if (cnt <= 0) continue;
            if (world.GetSquadCentroid(sq.Id).DistanceSquaredTo(pos) <= rSq)
                total += cnt;
        }
        return total;
    }

    private static void RetireCourierSquad(BattleWorld world, Squad sq)
    {
        var k = world.Kernel;
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0) k.KillSoldier(k.HandlesArr[sid]);
        world.RemoveSquad(sq);
        world.RefreshPopulation();
        world.MarkDeathDirty();
    }

    private static Vector2 ClampGoalToNav(BattleWorld world, Vector2 from, Vector2 goal)
    {
        if (world.IsInfiniteWorld)
        {
            if (world.NavGrid.IsPointInsideWindow(goal, 8.0f)) return goal;
            var rect = world.NavGrid.GetWindowRect().Grow(-10.0f);
            return new Vector2(Math.Clamp(goal.X, rect.Position.X, rect.End.X), Math.Clamp(goal.Y, rect.Position.Y, rect.End.Y));
        }
        if (world.Terrain != null)
        {
            var minB = world.Terrain.Origin + new Vector2(6.0f, 6.0f);
            var maxB = world.Terrain.Origin + new Vector2((world.Terrain.Width - 1) * world.Terrain.CellSize - 6.0f,
                (world.Terrain.Height - 1) * world.Terrain.CellSize - 6.0f);
            return new Vector2(Math.Clamp(goal.X, minB.X, maxB.X), Math.Clamp(goal.Y, minB.Y, maxB.Y));
        }
        return goal;
    }

    private static string BearingText(Vector2 delta)
    {
        string[] dirs = { "东", "东南", "南", "西南", "西", "西北", "北", "东北" };
        float deg = Mathf.RadToDeg(delta.Angle());
        if (deg < 0.0f) deg += 360.0f;
        return dirs[(int)MathF.Round(deg / 45.0f) % 8];
    }
}
