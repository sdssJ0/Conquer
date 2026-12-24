using System;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Phase 4 Psychological Readiness (SAN / 心神), Night Camp Sleep, Auto-Sentry Wakeup,
/// Camp Panic (营啸), and Fog/Night Raid First-Strike Shock.
/// Applies SAN &amp; NightRaid modifiers cleanly via SimKernel.SetTimedScale so Veterancy/General buffs stay intact.
/// </summary>
public sealed class SanitySystem
{
    // ── SAN Tiers & Combat Effectiveness Thresholds ──
    public const float SanityClearMin = 65.0f;   // >= 65 镇定: 1.00x
    public const float SanityDrowsyMin = 35.0f;  // 35..64 倦怠: 0.88x dmg, 0.92x rate
    public const float SanityFrayedMin = 15.0f;  // 15..34 焦躁: 0.74x dmg, 0.84x rate; < 15 崩溃: 0.60x dmg, 0.75x rate

    public static readonly Vector4 DrowsyCombatScale = new(0.88f, 0.88f, 0.88f, 0.92f);
    public static readonly Vector4 FrayedCombatScale = new(0.74f, 0.74f, 0.74f, 0.84f);
    public static readonly Vector4 BrokenCombatScale = new(0.60f, 0.60f, 0.60f, 0.75f);

    // ── SAN Drain & Recovery Rates (per second) ──
    public const float NightIdleSanityDrain = -0.55f;
    public const float NightActiveSanityDrain = -1.15f;
    public const float FogActiveSanityDrain = -0.55f;
    public const float ArrowSuppressionSanityDrain = -0.85f;
    public const float SleepNightSanityRegen = 2.40f;
    public const float SleepDaySanityRegen = 1.10f;
    public const float DayIdleSanityRegen = 0.35f;
    public const float SleepStaminaRegen = 8.0f;
    public const float SleepHpRegenFractionPerSec = 0.012f;

    // ── Camp Sleep, Auto-Sentry & Camp Panic (营啸) Thresholds ──
    public const float SleepVisionRangeM = 8.0f;
    public const float SentryAlertRadiusM = 24.0f;
    public const float CampPanicAmbushRadiusM = 11.0f;
    public const float CampPanicDurationSec = 8.0f;
    public const float CampPanicSanityShock = 25.0f;
    public const float CampPanicMoraleShock = 22.0f;
    public static readonly Vector4 CampPanicCombatScale = new(0.70f, 0.70f, 0.70f, 0.78f);

    // ── Fog & Night Raid (夜袭潜行) Thresholds ──
    public const float NightRaidSpeedMult = 0.78f;
    public const float NightRaidBearingMaxDistM = 24.0f;
    public const float FogBearingSenseRadiusM = 36.0f;
    public const float NightRaidAmbushTriggerDistM = 13.0f;
    public const float NightRaidFirstStrikeMoraleShock = 18.0f;
    public const float NightRaidFirstStrikeSanityShock = 14.0f;
    public const float NightRaidStrikeCooldownSec = 18.0f;
    public const float NightRaidBuffDurationSec = 4.5f;
    public static readonly Vector4 NightRaidFirstStrikeScale = new(1.35f, 1.25f, 1.35f, 1.15f);

    public int TotalCampPanicsTriggered { get; private set; }
    public int TotalNightRaidStrikes { get; private set; }
    public int TotalSentryCleanWakes { get; private set; }

    private float _accum;
    private const float StepIntervalSec = 0.50f;

    public void Reset()
    {
        TotalCampPanicsTriggered = 0;
        TotalNightRaidStrikes = 0;
        TotalSentryCleanWakes = 0;
        _accum = 0.0f;
    }

    public static byte GetSanityTier(float sanity)
    {
        if (sanity >= SanityClearMin) return 0;   // 镇定
        if (sanity >= SanityDrowsyMin) return 1;  // 倦怠
        if (sanity >= SanityFrayedMin) return 2;  // 焦躁
        return 3;                                 // 崩溃边缘
    }

    public static string TierLabelCn(int tier) => tier switch
    {
        1 => "倦怠",
        2 => "焦躁",
        3 => "崩溃",
        _ => "镇定",
    };

    public static float CombatMultiplierForSanity(float sanity) => GetSanityTier(sanity) switch
    {
        1 => DrowsyCombatScale.X,
        2 => FrayedCombatScale.X,
        3 => BrokenCombatScale.X,
        _ => 1.0f,
    };

    public void Step(BattleWorld world, float dt)
    {
        if (world == null || world.Squads.Count == 0) return;
        _accum += dt;
        if (_accum < StepIntervalSec) return;
        float stepDt = _accum;
        _accum = 0.0f;

        var k = world.Kernel;
        float now = world.SimTime;
        bool isNight = world.EnvClock != null && world.EnvClock.IsNight();
        bool isFog = world.EnvClock != null && world.EnvClock.WeatherState == (int)WorldClock.Weather.Fog;
        float restBoost = world.Reputation?.RestRegenMultiplier ?? 1.0f;

        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || FactionDefs.IsNonCombatant(sq.Faction)) continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            if (alive <= 0) continue;

            // 1. Sentry alert check -> cleanly wakes parent camp before enemy can cause Camp Panic!
            if (sq.IsSentry && sq.SentryForSquadId >= 0)
            {
                var camp = world.GetSquad(sq.SentryForSquadId);
                if (camp == null || !camp.IsSleeping || world.GetSquadAliveCount(camp.Id) <= 0)
                {
                    sq.SentryForSquadId = -1;
                }
                else if (HasHostileWithin(world, sq.Faction, world.GetSquadCentroid(sq.Id), SentryAlertRadiusM))
                {
                    FieldOrders.WakeFromSleep(world, camp, panicked: false);
                    TotalSentryCleanWakes++;
                    if (camp.Faction == FactionDefs.Player)
                        world.PostTacticalNotice("外围哨兵鸣锣示警！主营安然苏醒整备迎敌！");
                }
            }

            // 2. Sleeping camp: check enemy ambush proximity (Camp Panic!) + rapid recovery
            if (sq.IsSleeping)
            {
                var campPos = world.GetSquadCentroid(sq.Id);
                if (HasHostileWithin(world, sq.Faction, campPos, CampPanicAmbushRadiusM))
                {
                    FieldOrders.WakeFromSleep(world, sq, panicked: true);
                    TotalCampPanicsTriggered++;
                }
                else
                {
                    bool inVillage = sq.Faction == FactionDefs.Player
                        && world.Villages?.GetFriendlyRestVillageNear(world, campPos) != null;
                    float sanRate = (isNight ? SleepNightSanityRegen : SleepDaySanityRegen) * restBoost
                        * (inVillage ? VillageSystem.VillageSanityRegenMult : 1.0f);
                    float stamRate = SleepStaminaRegen * restBoost * (inVillage ? VillageSystem.VillageStaminaRegenMult : 1.0f);
                    float hpRate = SleepHpRegenFractionPerSec * restBoost * (inVillage ? VillageSystem.VillageHpRegenMult : 1.0f);
                    float sanSum = 0.0f;
                    int cnt = 0;
                    bool hpChanged = false;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        k.SanityArr[sid] = Math.Clamp(k.SanityArr[sid] + sanRate * stepDt, 0.0f, 100.0f);
                        if (k.StaminaArr[sid] < 100.0f)
                            k.StaminaArr[sid] = MathF.Min(100.0f, k.StaminaArr[sid] + stamRate * stepDt);
                        float maxHp = k.GetSoldierMaxHp(sid);
                        if (k.HpArr[sid] < maxHp)
                        {
                            k.HpArr[sid] = MathF.Min(maxHp, k.HpArr[sid] + maxHp * hpRate * stepDt);
                            hpChanged = true;
                        }
                        if (inVillage && world.MoraleEnabled && k.MoraleArr[sid] < 100.0f)
                            k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + VillageSystem.VillageMoraleRegenPerSec * stepDt);
                        sanSum += k.SanityArr[sid];
                        cnt++;
                    }
                    if (hpChanged) k.BumpViewVersion();
                    if (cnt > 0)
                    {
                        sq.SanityAvg = sanSum / cnt;
                        sq.SanityTier = GetSanityTier(sq.SanityAvg);
                    }
                    continue;
                }
            }

            // 3. Night Raid (夜袭潜行) first-strike ambush trigger during Night or Fog!
            if (sq.IsNightRaiding && (isNight || isFog) && (now - sq.LastNightRaidStrikeAt) >= NightRaidStrikeCooldownSec)
            {
                var raidPos = world.GetSquadCentroid(sq.Id);
                var victim = FindHostileSquadWithin(world, sq.Faction, raidPos, NightRaidAmbushTriggerDistM);
                if (victim != null)
                {
                    TriggerNightRaidFirstStrike(world, sq, victim, now);
                }
            }

            // 4. Compute awake SAN rate
            bool activeMoveOrFight = sq.HasLongGoal || sq.PathIndex < sq.PathWaypoints.Length
                || sq.EnemyWithinMelee || sq.AttackId >= 0 || sq.ForceMarch;
            bool underArrows = (now - sq.LastUnderArrowFireAt) <= 3.5f;

            float rate = 0.0f;
            if (isNight)
                rate += activeMoveOrFight ? NightActiveSanityDrain : NightIdleSanityDrain;
            else if (!isFog && !activeMoveOrFight && !underArrows)
                rate += DayIdleSanityRegen;

            if (isFog && activeMoveOrFight)
                rate += FogActiveSanityDrain;
            if (underArrows)
                rate += ArrowSuppressionSanityDrain;

            // Bandits are nocturnal raiders: halve night awake SAN drain
            if (sq.Faction == FactionDefs.Bandit && rate < 0.0f && isNight)
                rate *= 0.45f;

            float delta = rate * stepDt;
            float sum = 0.0f;
            int live = 0;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                if (MathF.Abs(delta) > 0.0001f)
                    k.SanityArr[sid] = Math.Clamp(k.SanityArr[sid] + delta, 0.0f, 100.0f);
                float san = k.SanityArr[sid];
                sum += san;
                live++;

                int tier = GetSanityTier(san);
                if (tier > 0)
                {
                    var scale = tier == 1 ? DrowsyCombatScale : (tier == 2 ? FrayedCombatScale : BrokenCombatScale);
                    k.SetTimedScale(k.HandlesArr[sid], "sanity", scale, now + 1.15f);
                }
            }
            if (live > 0)
            {
                sq.SanityAvg = sum / live;
                sq.SanityTier = GetSanityTier(sq.SanityAvg);
            }
        }
    }

    private void TriggerNightRaidFirstStrike(BattleWorld world, Squad raider, Squad victim, float now)
    {
        raider.LastNightRaidStrikeAt = now;
        raider.TacticalRole = SquadTacticalRole.Standard; // Breaks stealth into full shock assault!
        TotalNightRaidStrikes++;

        var k = world.Kernel;
        foreach (int sid in raider.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            k.SetTimedScale(k.HandlesArr[sid], "night_raid", NightRaidFirstStrikeScale, now + NightRaidBuffDurationSec);
        }

        if (victim.IsSleeping)
        {
            FieldOrders.WakeFromSleep(world, victim, panicked: true);
            TotalCampPanicsTriggered++;
        }

        float mSum = 0.0f, sSum = 0.0f;
        int vCnt = 0;
        foreach (int vid in victim.SoldierIds)
        {
            if (k.AliveArr[vid] == 0) continue;
            k.SanityArr[vid] = MathF.Max(0.0f, k.SanityArr[vid] - NightRaidFirstStrikeSanityShock);
            if (world.MoraleEnabled)
                world.MoraleSystem.ApplyShock(k, vid, NightRaidFirstStrikeMoraleShock);
            mSum += k.MoraleArr[vid];
            sSum += k.SanityArr[vid];
            vCnt++;
        }
        if (vCnt > 0)
        {
            victim.MoraleAvg = mSum / vCnt;
            victim.SanityAvg = sSum / vCnt;
            victim.SanityTier = GetSanityTier(victim.SanityAvg);
        }

        if (raider.Faction == FactionDefs.Player)
            world.PostTacticalNotice($"夜雾突袭得手！敌军士气 -{NightRaidFirstStrikeMoraleShock:0}，心神 -{NightRaidFirstStrikeSanityShock:0}！");
        else if (victim.Faction == FactionDefs.Player)
            world.PostTacticalNotice("黑风夜袭！我军猝不及防，士气与心神大震！");
    }

    private static bool HasHostileWithin(BattleWorld world, int myFaction, Vector2 pos, float radiusM) =>
        FindHostileSquadWithin(world, myFaction, pos, radiusM) != null;

    private static Squad FindHostileSquadWithin(BattleWorld world, int myFaction, Vector2 pos, float radiusM)
    {
        float rSq = radiusM * radiusM;
        Squad best = null;
        float bestSq = rSq;
        foreach (var other in world.Squads)
        {
            if (!other.SimActive || other.IsDeserter || FactionDefs.IsNonCombatant(other.Faction)) continue;
            if (!world.Diplomacy.IsHostile(myFaction, other.Faction) || world.GetSquadAliveCount(other.Id) <= 0) continue;
            float dSq = world.GetSquadCentroid(other.Id).DistanceSquaredTo(pos);
            if (dSq <= bestSq) { bestSq = dSq; best = other; }
        }
        return best;
    }
}
