using System;
using System.Runtime.CompilerServices;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Per-soldier stamina drain, passive/terrain recovery, fatigue tiers, and sprint boost multipliers.
/// Works on SimKernel.StaminaArr [0..100] with zero per-tick allocations.
/// </summary>
public static class StaminaSystem
{
    public const byte TierFresh = 0;      // 60 - 100
    public const byte TierWinded = 1;     // 25 - 60
    public const byte TierTired = 2;      // 10 - 25
    public const byte TierExhausted = 3;  // 0 - 10

    public const float FreshMin = 60.0f;
    public const float WindedMin = 25.0f;
    public const float TiredMin = 10.0f;

    // Hysteresis thresholds to prevent sprint flicker around 0%.
    public const float SprintStartMinSquad = 20.0f;
    public const float SprintDropSquad = 8.0f;
    public const float SprintActiveMinSoldier = 6.0f;

    // Speed multipliers
    public const float ForceMarchSpeedMult = 1.10f;
    public const float SprintFootSpeedMult = 1.38f;
    public const float SprintMountedSpeedMult = 1.42f;

    // Drain & recovery rates (per second)
    public const float IdleRegenPerSec = 3.4f;
    public const float IdleWaterRegenPerSec = 1.8f;
    public const float RoadWalkRegenPerSec = 0.6f;

    public const float ForceMarchFootDrain = 1.5f;
    public const float ForceMarchMountedDrain = 1.3f;
    public const float SprintFootDrain = 4.8f;
    public const float SprintMountedDrain = 4.0f;

    public const float MeleeInfantryDrain = 2.4f;
    public const float MeleeMountedDrain = 3.0f;
    public const float MeleeRangedDrain = 3.2f;
    public const float RangedVolleyDrain = 1.2f;

    public const float ShallowWaterDrain = 3.2f;
    public const float DeepWaterDrain = 5.0f;
    public const float SnowOffroadDrain = 1.2f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte GetTier(float stamina)
    {
        if (stamina >= FreshMin) return TierFresh;
        if (stamina >= WindedMin) return TierWinded;
        if (stamina >= TiredMin) return TierTired;
        return TierExhausted;
    }

    public static string TierLabelCn(byte tier) => tier switch
    {
        TierFresh => "充沛",
        TierWinded => "喘息",
        TierTired => "疲惫",
        _ => "力竭",
    };

    public static bool CanStartSprint(Squad sq) =>
        sq != null && sq.StaminaAvg >= SprintStartMinSquad;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FatigueSpeedMultiplier(float stamina)
    {
        if (stamina >= FreshMin) return 1.00f;
        if (stamina >= WindedMin) return 0.95f;
        if (stamina >= TiredMin) return 0.85f;
        return 0.70f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SpeedMultiplier(float stamina, bool forceMarch, bool sprint, bool isMounted)
    {
        float mult = FatigueSpeedMultiplier(stamina);
        if (sprint && stamina > SprintActiveMinSoldier)
            mult *= isMounted ? SprintMountedSpeedMult : SprintFootSpeedMult;
        else if (forceMarch)
            mult *= ForceMarchSpeedMult;
        return mult;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float MeleeDamageMultiplier(float stamina)
    {
        if (stamina >= FreshMin) return 1.00f;
        if (stamina >= WindedMin) return 0.96f;
        if (stamina >= TiredMin) return 0.85f;
        return 0.75f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float AttackRateMultiplier(float stamina)
    {
        if (stamina >= FreshMin) return 1.00f;
        if (stamina >= WindedMin) return 0.96f;
        if (stamina >= TiredMin) return 0.86f;
        return 0.76f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ChargeDamageMultiplier(float stamina)
    {
        if (stamina >= FreshMin) return 1.00f;
        if (stamina >= WindedMin) return 0.90f;
        if (stamina >= TiredMin) return 0.72f;
        return 0.50f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DefenseTakenMultiplier(float stamina)
    {
        if (stamina >= FreshMin) return 1.00f;
        if (stamina >= WindedMin) return 1.04f;
        if (stamina >= TiredMin) return 1.14f;
        return 1.25f;
    }

    public static void Step(BattleWorld world, float dt)
    {
        if (world == null || dt <= 0.0f) return;
        var k = world.Kernel;
        var alive = k.AliveArr;
        var stamina = k.StaminaArr;
        var state = k.StateArr;
        var engaged = k.EngagedIdArr;
        var velX = k.VelXArr;
        var velY = k.VelYArr;
        var posX = k.PosXArr;
        var posY = k.PosYArr;
        var lastFire = k.LastRangedFireTimeArr;
        var unitTypes = k.UnitTypeIdArr;
        var terrain = k.TerrainFieldInternal;
        var fortresses = k.FortressFieldInternal;
        bool useTerrain = terrain != null && !terrain.IsFlat;
        bool hasFortresses = fortresses != null && fortresses.HasFortresses;
        bool snowOffroad = useTerrain && terrain.EnvSpeedMult < 0.95f;
        bool riverFrozen = useTerrain && terrain.RiverFrozen;
        float simTime = world.SimTime;

        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive) continue;
            var sids = sq.SoldierIds;
            int cnt = sids.Count;
            if (cnt == 0) continue;

            // Squads in explicit Rest already receive +18/s in FieldOrders.StepRest; just refresh summary.
            bool isResting = sq.OrderKind == OrderKind.Rest;
            bool isSprint = sq.Sprint;
            bool isForce = sq.ForceMarch;
            bool isSleep = sq.IdleSleep;
            float stamCap = GrainLogisticsSystem.GetStaminaCap(sq);

            float sum = 0.0f;
            int liveCount = 0;

            for (int i = 0; i < cnt; i++)
            {
                int sid = sids[i];
                if (alive[sid] == 0) continue;
                liveCount++;

                float st = stamina[sid];
                if (!isResting)
                {
                    int utId = unitTypes[sid];
                    bool isMounted = k.IsUnitMounted(utId);
                    bool isRanged = k.IsUnitRanged(utId);
                    bool inMelee = state[sid] == 2 || engaged[sid] >= 0;
                    bool firing = isRanged && (simTime - lastFire[sid]) <= 1.2f;
                    float vx = velX[sid], vy = velY[sid];
                    float spdSq = vx * vx + vy * vy;
                    bool moving = !isSleep && spdSq > 0.25f;

                    float delta;
                    if (isSprint && moving && st > SprintActiveMinSoldier)
                    {
                        delta = -(isMounted ? SprintMountedDrain : SprintFootDrain);
                    }
                    else if (inMelee)
                    {
                        delta = -(isMounted ? MeleeMountedDrain : (isRanged ? MeleeRangedDrain : MeleeInfantryDrain));
                    }
                    else if (isForce && moving)
                    {
                        delta = -(isMounted ? ForceMarchMountedDrain : ForceMarchFootDrain);
                    }
                    else if (firing)
                    {
                        delta = -RangedVolleyDrain;
                    }
                    else if (moving)
                    {
                        delta = 0.0f;
                        if (useTerrain && terrain.IsInfiniteStream)
                        {
                            float road = terrain.RoadSpeed(posX[sid], posY[sid]);
                            if (road > 1.01f) delta = RoadWalkRegenPerSec;
                        }
                    }
                    else
                    {
                        delta = IdleRegenPerSec;
                    }

                    // Terrain harshness modifiers (uphill, unfrozen wading, winter snow off-road)
                    if (useTerrain)
                    {
                        float px = posX[sid], py = posY[sid];
                        bool onWall = hasFortresses && fortresses.IsOnWallTop(px, py);
                        if (!onWall)
                        {
                            bool onBridge = terrain.TrySampleBridge(px, py, out _);
                            float wd = (riverFrozen || onBridge) ? 0.0f : terrain.GetWaterDepth(px, py);
                            if (wd > 0.05f)
                            {
                                if (moving)
                                    delta -= wd > 1.0f ? DeepWaterDrain : ShallowWaterDrain;
                                else if (delta > 0.0f)
                                    delta = MathF.Min(delta, IdleWaterRegenPerSec);
                            }
                            else if (moving)
                            {
                                terrain.GetGradient(px, py, out float gx, out float gy);
                                float invSpd = 1.0f / MathF.Sqrt(spdSq);
                                float slopeDot = (vx * invSpd) * gx + (vy * invSpd) * gy;
                                if (slopeDot > 0.14f)
                                {
                                    float steepExtra = slopeDot > 0.30f ? (slopeDot - 0.30f) * (isMounted ? 8.0f : 5.2f) : 0.0f;
                                    float climbDrain = (slopeDot - 0.10f) * (isMounted ? 8.8f : 6.2f) + steepExtra;
                                    delta -= MathF.Min(isMounted ? 7.6f : 5.4f, climbDrain);
                                }
                                if (snowOffroad && (!terrain.IsInfiniteStream || terrain.RoadSpeed(px, py) <= 1.01f))
                                    delta -= SnowOffroadDrain;
                            }
                        }
                    }

                    st = Math.Clamp(st + delta * dt, 0.0f, stamCap);
                    stamina[sid] = st;
                }
                else if (st > stamCap)
                {
                    st = stamCap;
                    stamina[sid] = st;
                }

                sum += st;
            }

            if (liveCount > 0)
            {
                sq.StaminaAvg = sum / liveCount;
                sq.StaminaTier = GetTier(sq.StaminaAvg);
                if (sq.Sprint && sq.StaminaAvg < SprintDropSquad)
                    sq.Sprint = false;
            }
            else
            {
                sq.StaminaAvg = 0.0f;
                sq.StaminaTier = TierExhausted;
                sq.Sprint = false;
            }
        }
    }
}
