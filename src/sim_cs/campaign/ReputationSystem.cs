using System;

namespace Conquerer.Sim;

/// <summary>
/// Tracks the player's strategic reputation (Renown 0..100, Honor/Dread Alignment -100..+100)
/// and Camp Followers (随军后勤民夫) that directly boost rest recovery and army capacity.
/// </summary>
public sealed class ReputationSystem
{
    public float Renown { get; private set; } = 18.0f;       // 威望 0..100
    public float Alignment { get; private set; } = 10.0f;    // 仁义(+)/恶名(-) -100..+100
    public int CampFollowers { get; private set; } = 0;      // 随军后勤民夫

    public int Version { get; private set; } = 1;

    public float RestRegenMultiplier => 1.0f + MathF.Min(1.25f, CampFollowers * 0.04f);
    public int ExtraArmyCap => CampFollowers * 3;
    public float PassiveSupplyIncomeBonus => CampFollowers * 0.12f;

    public float Dread => MathF.Max(0.0f, -Alignment);
    public float Honor => MathF.Max(0.0f, Alignment);

    public void Reset()
    {
        Renown = 18.0f;
        Alignment = 10.0f;
        CampFollowers = 0;
        Version++;
    }

    public void AddRenown(float delta)
    {
        float next = Math.Clamp(Renown + delta, 0.0f, 100.0f);
        if (MathF.Abs(next - Renown) > 0.001f) { Renown = next; Version++; }
    }

    public void AddAlignment(float delta)
    {
        float next = Math.Clamp(Alignment + delta, -100.0f, 100.0f);
        if (MathF.Abs(next - Alignment) > 0.001f) { Alignment = next; Version++; }
    }

    public void AddCampFollowers(int delta)
    {
        int next = Math.Max(0, CampFollowers + delta);
        if (next != CampFollowers) { CampFollowers = next; Version++; }
    }

    public string GetAlignmentTitleCn()
    {
        if (Alignment >= 55.0f) return "仁德名将";
        if (Alignment >= 20.0f) return "仁义之师";
        if (Alignment > -20.0f) return "乱世义师";
        if (Alignment > -55.0f) return "枭雄悍将";
        return "嗜血恶煞";
    }

    public string GetRenownTitleCn()
    {
        if (Renown >= 75.0f) return "威震天下";
        if (Renown >= 45.0f) return "名扬一方";
        if (Renown >= 20.0f) return "初露锋芒";
        return "籍籍无名";
    }
}
