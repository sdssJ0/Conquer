using Godot;

namespace Conquerer.Data;

/// <summary>
/// Phase 4A Local Morale Contagion Field &amp; Hysteresis State Machine constants.
/// Pure static data module — zero Node, Input, or rendering dependencies.
/// </summary>
public partial class MoraleDefs : RefCounted
{
    public const int Steady = 0;
    public const int Shaken = 1;
    public const int Routing = 2;
    public const int Shattered = 3;

    // Hysteresis thresholds
    public const float ShakenEnter = 50.0f;
    public const float ShakenExit = 56.0f;
    public const float RoutEnter = 18.0f;
    public const float RallyExit = 45.0f;
    public const int ShatterRoutCount = 2;
    public const float ShatterFloor = 3.0f;
    public const float ShatterRecoverSupplyMorale = 60.0f;
    public const float ShatterRecoverFieldDist = 65.0f;
    public const float ShatterRecoverFieldMorale = 75.0f;
    public const float FieldRecoverCapAfterRout = 80.0f;

    // Instant morale shocks
    public const float FrontHitShock = 1.2f;
    public const float FlankHitShock = 4.5f;
    public const float RearHitShock = 8.5f;
    public const float ArrowHitShock = 3.5f;
    public const float AllyDeathRadius = 4.5f;
    public const float AllyDeathShock = 5.5f;
    public const float BreachRadius = 30.0f;
    public const float BreachShock = 12.0f;
    public const float BracedCounterCavShock = 12.0f;

    // Continuous spatial field (per-second rates, settled every MoraleTickInterval ticks)
    public const int MoraleTickInterval = 5;
    public const float RoutContagionRadius = 5.5f;
    public const float RoutContagionPerAlly = -2.2f;
    public const float RoutContagionCap = -9.0f;
    public const float SquadCollapseRatio = 0.60f;
    public const float SquadCollapsePenalty = -3.5f;
    public const float SurroundedRadius = 6.0f;
    public const float SurroundedPenalty = -4.5f;
    public const float OutnumberedPenalty = -2.2f;
    public const float WallOrHighGroundBonus = 2.5f;
    public const float ShallowWaterCombatPenalty = -3.5f;
    public const float FieldRecoverRate = 3.5f;
    public const float GarrisonRecoverRate = 14.0f;
    public const float RecoverEnemyClearRadius = 10.0f;
    public const float RecoverCombatCooldown = 4.0f;

    // Gameplay modifiers
    public const float RoutSpeedMult = 1.18f;
    public const float ShakenMeleeMult = 0.85f;
    public const float ShakenDispersionMult = 1.25f;

    public static string StateLabelCn(int state) => state switch
    {
        Shaken => "动摇",
        Routing => "溃逃",
        Shattered => "溃散",
        _ => "稳固",
    };

    public static string state_label_cn(int state) => StateLabelCn(state);
}
