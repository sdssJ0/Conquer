using Godot;

namespace Conquerer.Data;

/// <summary>
/// Phase 4B: 2.5D Fog of War, optical forest attenuation, visibility tiers,
/// fuzzy contact markers, and cavalry close-range fortress recon constants.
/// Pure data module — zero Node, Input, or rendering APIs.
/// </summary>
public partial class VisionDefs : RefCounted
{
    public const int Unexplored = 0;
    public const int Hidden = 1;
    public const int Obscured = 2;
    public const int Clear = 3;

    // Clarity thresholds (0.0 .. 1.0)
    public const float ClearThreshold = 0.48f;
    public const float ObscuredThreshold = 0.12f;

    // Eye & target body heights (meters above effective surface)
    public const float EyeHeightCamp = 3.7f;
    public const float EyeHeightTower = 7.5f;
    public const float TargetBodyHeight = 1.7f;

    public const float FortressVisionRange = 78.0f;
    public const float CampVisionRange = 62.0f;

    // A forward circle offset by 44% meets the rear semicircle at sqrt(1 - 2*0.44).
    public const float ForwardOffset = 0.44f;
    public const float ForestRangeScale = 0.60f;
    public const float HeightGain = 2.4f;
    public const float HeightBonusCap = 44.0f;

    // Forest optical attenuation & concealment
    public const float ForestDensityThreshold = 0.50f;
    public const float ForestAttenuationPerMeter = 0.062f;
    public const float TargetInForestConceal = 0.22f;
    public const float ForestCanopyHeight = 4.5f;

    // Dynamic exposure modifiers
    public const float RecentFireWindow = 3.0f;
    public const float RecentFireExposure = 0.38f;
    public const float ChargeDustExposure = 0.20f;
    public const float ProximityDetectRadius = 7.0f;

    // Fuzzy contact markers & fading last-known ghosts
    public const float ContactUpdateInterval = 1.5f;
    public const float ContactJitterRadius = 2.6f;
    public const float LastKnownDuration = 6.0f;

    // Cavalry close-range fortress recon parameters
    public const float CavReconOuterMargin = 20.0f;
    public const float CavReconHoldMargin = 28.0f;
    public const float CavReconRateMoving = 19.0f;
    public const float CavReconRateIdle = 10.5f;
    public const float CavReconObscuredThreshold = 40.0f;
    public const float CavReconClearThreshold = 100.0f;
    public const float CavReconFreshDuration = 30.0f;
    public const float CavReconDecayRate = 3.5f;

    // Vision scan cadence & geometry (6 Hz simulation + 30Hz C# visual smoothing)
    public const int VisionTickInterval = 5;
    public const int RayCount = 128;
    public const float RayStepM = 2.0f;
    public const float ExploredChunkSizeM = 64.0f;
    public const int ExploredChunkCells = 16;
    public const float ExploredCellSizeM = 4.0f;

    // Enemy AI fair-vision recent-damage memory window (seconds)
    public const float AiRecentDamageMemory = 6.0f;

    public static string GetTierNameCn(int tier) => tier switch
    {
        Clear => "清晰",
        Obscured => "模糊",
        Hidden => "盲区",
        _ => "未测绘",
    };

    public static string get_tier_name_cn(int tier) => GetTierNameCn(tier);
}
