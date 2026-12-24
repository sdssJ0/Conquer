using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Data;

/// <summary>
/// Phase 3.8 data-driven logistics, economy, recruitment, dual-layer healing, and repair definitions.
/// Pure static data module — zero Node, Input, or rendering dependencies.
/// </summary>
public partial class LogisticsDefs : RefCounted
{
    public sealed record UnitRecruitDef(string LabelCn, float Coin, float Manpower, int RaiseCount, float RaiseTime);

    public sealed record ArchetypeProfile(
        StringName Archetype,
        string NameCn,
        string TraitCn,
        float CoinMult,
        float ManpowerMult,
        float HealMult,
        float SupplyPaddingBonus,
        IReadOnlyDictionary<StringName, float> UnitCostMult);

    public sealed record FortressProfile(
        StringName Archetype,
        int Tier,
        string NameCn,
        string TraitCn,
        float CoinMult,
        float ManpowerMult,
        float HealMult,
        float SupplyPaddingM,
        float CoinPerSec,
        float MaxManpower,
        float ManpowerPerSec,
        IReadOnlyDictionary<StringName, float> UnitCostMult);

    // Global faction economy & army cap parameters
    public const float InitialCoin = 180.0f;
    public const int BaseArmyCap = 180;
    public const int MaxArmyCap = 420;

    private static readonly int[] CapPerTier = { 0, 35, 50, 65 };
    private static readonly float[] CaptureBountyByTier = { 0f, 140.0f, 240.0f, 380.0f };

    public static readonly Dictionary<StringName, UnitRecruitDef> UnitRecruitDefs = new()
    {
        [UnitDefs.Infantry] = new("重步兵营", 4.0f, 1.0f, 25, 4.5f),
        [UnitDefs.Archer] = new("弓箭手营", 5.0f, 1.0f, 20, 5.0f),
        [UnitDefs.Spearman] = new("长枪兵营", 5.0f, 1.0f, 20, 5.0f),
        [UnitDefs.Cavalry] = new("冲击骑兵队", 11.0f, 1.5f, 15, 5.5f),
    };

    private static readonly float[] TierCoinPerSec = { 1.2f, 2.5f, 4.2f, 6.5f };
    private static readonly float[] TierMaxManpower = { 30.0f, 45.0f, 70.0f, 100.0f };
    private static readonly float[] TierManpowerPerSec = { 0.35f, 0.45f, 0.65f, 0.90f };

    public const float SupplyPaddingM = 14.0f;
    public const float CampSupplyRadiusM = 24.0f;
    public const int MaxTaskQueueSize = 3;

    public static readonly StringName ArchetypeCamp = new("camp");
    public static readonly StringName ArchetypeFordBastion = new("ford_bastion");
    public static readonly StringName ArchetypePlainsFortress = new("plains_fortress");
    public static readonly StringName ArchetypeRidgeCitadel = new("ridge_citadel");

    public static readonly Dictionary<StringName, ArchetypeProfile> ArchetypeProfiles = new()
    {
        [ArchetypeCamp] = new(ArchetypeCamp, "前线大营", "基础补给", 1.0f, 1.0f, 1.0f, 0.0f, new Dictionary<StringName, float>()),
        [ArchetypeFordBastion] = new(ArchetypeFordBastion, "渡口关城", "商税+40% · 补给圈+4m", 1.40f, 1.0f, 1.0f, 4.0f, new Dictionary<StringName, float>()),
        [ArchetypePlainsFortress] = new(ArchetypePlainsFortress, "平原重镇", "兵源+50% · 步兵-15%费", 1.0f, 1.50f, 1.0f, 0.0f, new Dictionary<StringName, float> { [UnitDefs.Infantry] = 0.85f }),
        [ArchetypeRidgeCitadel] = new(ArchetypeRidgeCitadel, "山隘堡垒", "回血+40% · 弓手-15%费", 1.0f, 1.0f, 1.40f, 0.0f, new Dictionary<StringName, float> { [UnitDefs.Archer] = 0.85f }),
    };

    // Dual-layer out-of-combat healing parameters
    public const float OutOfCombatDelay = 8.0f;
    public const float FieldEnemyClearRadius = 16.0f;
    public const float FieldHealSpeedMax = 0.25f;
    public const float FieldHealPerSec = 0.9f;
    public const float FieldHealMaxRatio = 0.60f;
    public const float GarrisonHealPerSec = 9.0f;
    public const float GarrisonHealMaxRatio = 1.00f;
    public const float GarrisonStaminaPerSec = 18.0f;
    public const int HealTickInterval = 5;

    // Fortification repair parameters
    public const float RepairCoinPerBreachedSeg = 30.0f;
    public const float RepairCoinPerDamagedSeg = 15.0f;
    public const float RepairTime = 5.0f;

    // Task kinds in Fortress.task_queue
    public static readonly StringName TaskRaiseSquad = new("raise_squad");
    public static readonly StringName TaskRepairFortress = new("repair_fortress");

    public static UnitRecruitDef GetUnitRecruitDef(StringName unitType)
    {
        if (UnitRecruitDefs.TryGetValue(unitType, out var def))
            return def;
        return UnitRecruitDefs[UnitDefs.Infantry];
    }

    public static FortressProfile GetFortressProfile(StringName archetype, int tier)
    {
        int clampedTier = Math.Clamp(tier, 0, 3);
        var archKey = ArchetypeProfiles.ContainsKey(archetype) ? archetype : ArchetypePlainsFortress;
        var baseProfile = ArchetypeProfiles[archKey];

        float baseCoin = TierCoinPerSec[clampedTier];
        float baseMaxMp = TierMaxManpower[clampedTier];
        float baseMpRegen = TierManpowerPerSec[clampedTier];

        return new FortressProfile(
            archKey,
            clampedTier,
            baseProfile.NameCn,
            baseProfile.TraitCn,
            baseProfile.CoinMult,
            baseProfile.ManpowerMult,
            baseProfile.HealMult,
            SupplyPaddingM + baseProfile.SupplyPaddingBonus,
            baseCoin * baseProfile.CoinMult,
            baseMaxMp * baseProfile.ManpowerMult,
            baseMpRegen * baseProfile.ManpowerMult,
            baseProfile.UnitCostMult);
    }

    public static float GetEffectiveUnitCoinCost(StringName archetype, StringName unitType)
    {
        var udef = GetUnitRecruitDef(unitType);
        var archKey = ArchetypeProfiles.ContainsKey(archetype) ? archetype : ArchetypePlainsFortress;
        var costMults = ArchetypeProfiles[archKey].UnitCostMult;
        float mult = costMults.TryGetValue(unitType, out float m) ? m : 1.0f;
        return udef.Coin * mult;
    }

    public static int GetCapBonusForTier(int tier)
    {
        return CapPerTier[Math.Clamp(tier, 0, 3)];
    }

    public static float GetCaptureBounty(int tier)
    {
        return CaptureBountyByTier[Math.Clamp(tier, 1, 3)];
    }
}
