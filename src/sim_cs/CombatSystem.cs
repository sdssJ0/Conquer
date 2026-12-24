using System;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Ranged projectile firing, arrow flight resolution via FlightSystem, and damage application.
/// Operates directly on SimKernel SoA arrays with zero GD mirrors.
/// Ported from src/sim/combat_system.gd.
/// </summary>
public sealed class CombatSystem
{
    public const float FlankFrontDot = 0.35f;
    public const float FlankRearDot = -0.50f;
    public const float MultFront = 1.0f;
    public const float MultFlank = 1.60f;
    public const float MultRear = 2.35f;

    public const float ProjectileHitRadius = 0.65f;
    public const float RangedHeightDispK = 0.03f;
    public const float RangedHeightDispMin = 0.80f;
    public const float RangedHeightDispMax = 1.15f;
    public const float RangedHeightDmgK = 0.045f;
    public const float RangedHeightDmgMin = 0.85f;
    public const float RangedHeightDmgMax = 1.35f;

    // Arrow suppression debuff applied to soldiers under arrow fire
    public static readonly Vector4 ArrowSuppressScale = new(0.82f, 0.85f, 0.75f, 0.80f);
    public const float ArrowSuppressDurationSec = 3.2f;
    public const float BlindFireDispersionMult = 2.15f;
    public const float BlindFireCdMult = 1.15f;

    public const float SiegeDamageGate = 12.0f;
    public const float SiegeDamageWall = 6.0f;

    public void FireRangedForSoldiers(BattleWorld world, int[] readyPairs, SimKernel kernel)
    {
        if (readyPairs == null || readyPairs.Length == 0) return;
        var shots = kernel.OutShotScales;
        var effH = kernel.OutRangedHeights;
        bool useHeight = effH.Length == readyPairs.Length;
        var types = UnitDefs.RegisteredTypes();
        int pIdx = 0;
        int pLen = readyPairs.Length;

        while (pIdx + 1 < pLen)
        {
            int sid = readyPairs[pIdx];
            int tid = readyPairs[pIdx + 1];
            pIdx += 2;
            if (kernel.AliveArr[sid] == 0 || kernel.AliveArr[tid] == 0) continue;
            bool blindFire = false;
            var aimPos = new Vector2(kernel.PosXArr[tid], kernel.PosYArr[tid]);
            if (world.FogOfWarEnabled)
            {
                int targetSquad = kernel.WorldSquadIdArr[tid];
                if (kernel.FactionArr[sid] == 0)
                {
                    int tier = kernel.VisibilityTierArr[tid];
                    if (tier < VisionDefs.Obscured)
                    {
                        kernel.SetAttackCooldownDirect(sid, 0.35f);
                        continue;
                    }
                    if (tier == VisionDefs.Obscured)
                    {
                        if (!world.VisionSystem.ContactMarkers.TryGetValue(targetSquad, out var marker))
                        {
                            kernel.SetAttackCooldownDirect(sid, 0.35f);
                            continue;
                        }
                        aimPos = marker.Pos;
                        blindFire = true;
                    }
                }
                else if (world.GetSquad(kernel.WorldSquadIdArr[sid])?.AiContacts.ContainsKey(targetSquad) != true)
                {
                    kernel.SetAttackCooldownDirect(sid, 0.35f);
                    continue;
                }
            }
            var def = UnitDefs.GetDef(types[kernel.UnitTypeIdArr[sid]]);
            var origin = new Vector2(kernel.PosXArr[sid], kernel.PosYArr[sid]);
            if (!blindFire)
            {
                // Aim ahead, but cap the lead so a change of direction can dodge the volley.
                float lead = MathF.Min(0.85f, origin.DistanceTo(aimPos) * 0.75f / MathF.Max(1, def.projectile_speed));
                aimPos += (new Vector2(kernel.VelXArr[tid], kernel.VelYArr[tid]) * lead).LimitLength(3.5f);
            }
            float myEffH = useHeight ? effH[pIdx - 2] : 0.0f;
            float aimH = blindFire ? world.GetEffectiveHeight(aimPos) : useHeight ? effH[pIdx - 1] : 0.0f;
            float range = def.ranged_max;
            if (useHeight) range += Math.Clamp((myEffH - aimH) * CombatKernelCs.RangedHeightRangeK,
                CombatKernelCs.RangedHeightRangeMin, CombatKernelCs.RangedHeightRangeMax);
            aimPos = origin + (aimPos - origin).LimitLength(range);
            var shot = shots[(pIdx - 2) >> 1];
            float dispMult = blindFire ? BlindFireDispersionMult : 1.0f;
            float newFacing = FireProjectile(world, kernel, sid, myEffH, aimPos, aimH, def, def.ranged_damage * shot.X, useHeight, dispMult);
            float cd = (def.ranged_interval / shot.Y) * (blindFire ? BlindFireCdMult : 1.0f);
            kernel.ApplyRangedShot(sid, newFacing, world.SimTime, cd);
        }
    }

    public void StepProjectiles(BattleWorld world, float dt, SimKernel kernel)
    {
        if (world.Flights.Active.Count == 0) return;
        bool captureEnv = world.ArrowEnvironmentEvent != null;
        bool captureBleed = world.BleedVfxRequested != null;
        int hitCount = world.Flights.AdvanceAndResolve(kernel, dt, ProjectileHitRadius, world.SimTime, captureEnv, captureBleed);

        if (captureEnv)
        {
            var envPos = world.Flights.OutEnvPos;
            var envDir = world.Flights.OutEnvDir;
            var envShield = world.Flights.OutEnvShield;
            for (int ei = 0; ei < envPos.Length; ei++)
                world.ArrowEnvironmentEvent?.Invoke(envPos[ei], envDir[ei], true, envShield[ei] != 0);
        }

        if (world.Flights.OutBlueDmgDelta > 0.0f) world.RecordDamage(0, world.Flights.OutBlueDmgDelta);
        if (world.Flights.OutRedDmgDelta > 0.0f) world.RecordDamage(1, world.Flights.OutRedDmgDelta);

        if (hitCount > 0)
        {
            var victims = world.Flights.OutHitVictims;
            var flags = world.Flights.OutHitFlags;
            var dirs = world.Flights.OutHitDirs;
            bool moraleOn = world.MoraleEnabled && world.MoraleSystem != null;
            for (int i = 0; i < hitCount; i++)
            {
                int vid = victims[i];
                byte fl = flags[i];
                bool died = (fl & 1) != 0;
                int victimSqId = kernel.WorldSquadIdArr[vid];
                var victimSq = victimSqId >= 0 ? world.GetSquad(victimSqId) : null;
                if (victimSq != null) victimSq.LastUnderArrowFireAt = world.SimTime;
                if ((fl & 2) != 0)
                    world.BleedVfxRequested?.Invoke(world, vid, dirs[i], died);
                if (died)
                {
                    world.MarkDeathDirty();
                    if (moraleOn) world.MoraleSystem.OnSoldierDied(world, vid);
                }
                else
                {
                    // Arrow suppression: soldiers under arrow fire suffer reduced damage and attack rate
                    long handle = kernel.HandlesArr[vid];
                    bool report = kernel.FactionArr[vid] == 1 &&
                        (!world.FogOfWarEnabled || kernel.VisibilityTierArr[vid] == VisionDefs.Clear) &&
                        !kernel.HasTimedScale(handle, "arrow_suppress", world.SimTime);
                    if (kernel.SetTimedScale(handle, "arrow_suppress", ArrowSuppressScale, world.SimTime + ArrowSuppressDurationSec) && report)
                        world.Feedback.Add(BattleFeedback.Kind.Suppression, world.TickCount);
                    if (moraleOn)
                        world.MoraleSystem.ApplyShock(kernel, vid, MoraleDefs.ArrowHitShock);
                }
            }
        }
        if (world.Flights.OutDeathCount > 0)
            world.RefreshPopulation();
    }

    private static float FireProjectile(BattleWorld world, SimKernel k, int sid, float shooterH,
        Vector2 aimPos, float aimH, UnitDefResource def, float damage, bool useHeight, float extraDispMult = 1.0f)
    {
        var shooterPos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
        float dist = shooterPos.DistanceTo(aimPos);
        float sigma = def.base_dispersion * (0.35f + dist / 25.0f) * Mathf.Lerp(0.23f, 1.0f, Mathf.SmoothStep(3.0f, 12.0f, dist)) * extraDispMult;
        if (k.MoraleStateArr[sid] == MoraleDefs.Shaken)
            sigma *= MoraleDefs.ShakenDispersionMult;
        if (useHeight)
        {
            float dh = shooterH - aimH;
            sigma *= Math.Clamp(1.0f - dh * RangedHeightDispK, RangedHeightDispMin, RangedHeightDispMax);
            damage *= Math.Clamp(1.0f + dh * RangedHeightDmgK, RangedHeightDmgMin, RangedHeightDmgMax);
        }
        float maxScatter = sigma * 2.5f;
        float scatterX = Math.Clamp(world.Rng.Randfn(0.0f, sigma), -maxScatter, maxScatter);
        float scatterY = Math.Clamp(world.Rng.Randfn(0.0f, sigma), -maxScatter, maxScatter);
        var impactPos = aimPos + new Vector2(scatterX, scatterY);
        float flightDist = shooterPos.DistanceTo(impactPos);
        float flightTime = MathF.Max(0.1f, flightDist / def.projectile_speed);
        var vel = (impactPos - shooterPos) / flightTime;
        float outFacing = flightDist > 0.01f ? (impactPos - shooterPos).Angle() : k.FacingArr[sid];
        world.SpawnProjectile(shooterPos, impactPos, vel, k.FactionArr[sid], sid, damage, flightTime);
        return outFacing;
    }

    public static float ComputeFlankMultiplier(Vector2 attackerPos, Vector2 defenderPos, float defenderFacing)
    {
        var toAttacker = attackerPos - defenderPos;
        if (toAttacker.LengthSquared() <= 0.00001f) return MultFront;
        float d = toAttacker.Normalized().Dot(Vector2.FromAngle(defenderFacing));
        if (d > FlankFrontDot) return MultFront;
        return d >= FlankRearDot ? MultFlank : MultRear;
    }
}
