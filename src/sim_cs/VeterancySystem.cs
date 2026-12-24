using System;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Per-soldier experience and 3-tier veterancy progression (Recruit -> Veteran -> Elite).
/// Applies long-term combat multipliers via SimKernel.SetTrainingScale so temporary buffs
/// (such as General auras/skills) remain completely independent.
/// </summary>
public sealed class VeterancySystem
{
    public const byte RankRecruit = 0;
    public const byte RankVeteran = 1;
    public const byte RankElite = 2;

    public const float XpForVeteran = 100.0f;
    public const float XpForElite = 260.0f;

    public const float XpPerKill = 45.0f;
    public const float XpPerCombatSec = 6.0f;
    private const int ScanIntervalTicks = 15; // 0.5s at 30 Hz

    // Vector4 lanes: (meleeDmg, rangedDmg, chargeDmg, attackRate)
    public static readonly Vector4[] RankTrainingScales =
    {
        Vector4.One,
        new(1.12f, 1.12f, 1.12f, 1.08f),
        new(1.25f, 1.25f, 1.25f, 1.16f),
    };

    public static readonly float[] RankMaxHpMultipliers =
    {
        1.00f,
        1.12f,
        1.25f,
    };

    public static readonly string[] RankNamesCn = { "新兵", "老兵", "精锐" };

    private int _tickAccum;

    public void Reset() => _tickAccum = 0;

    public static string GetRankNameCn(int rank) =>
        (uint)rank < (uint)RankNamesCn.Length ? RankNamesCn[rank] : RankNamesCn[0];

    public static byte RankForXp(float xp) =>
        xp >= XpForElite ? RankElite : (xp >= XpForVeteran ? RankVeteran : RankRecruit);

    public readonly record struct SquadVeterancySummary(int Alive, int Veterans, int Elites, float AvgRank);

    public static SquadVeterancySummary GetSquadSummary(BattleWorld world, Squad sq)
    {
        if (world == null || sq == null) return default;
        var k = world.Kernel;
        int alive = 0, vets = 0, elites = 0, rankSum = 0;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            alive++;
            byte r = k.RankArr[sid];
            rankSum += r;
            if (r == RankVeteran) vets++;
            else if (r >= RankElite) elites++;
        }
        return new SquadVeterancySummary(alive, vets, elites, alive > 0 ? (float)rankSum / alive : 0.0f);
    }

    public static void GrantXp(BattleWorld world, int sid, float amount)
    {
        if (world == null || amount <= 0.0f) return;
        var k = world.Kernel;
        if ((uint)sid >= (uint)k.SoldierCount || k.AliveArr[sid] == 0) return;

        float xp = k.XpArr[sid] + amount;
        k.XpArr[sid] = xp;
        byte targetRank = RankForXp(xp);
        if (targetRank > k.RankArr[sid])
        {
            ApplyRank(k, sid, targetRank);
            if (k.FactionArr[sid] == 0)
                world.Feedback.Add(targetRank == RankElite ? BattleFeedback.Kind.Elite : BattleFeedback.Kind.Veteran, world.TickCount);
        }
    }

    public static void RestoreSoldierVeterancy(SimKernel k, int sid, float xp, byte rank)
    {
        if (k == null || (uint)sid >= (uint)k.SoldierCount || k.AliveArr[sid] == 0) return;
        byte clamped = (byte)Math.Clamp((int)rank, 0, RankElite);
        k.XpArr[sid] = MathF.Max(0.0f, xp);
        ApplyRank(k, sid, clamped);
    }

    private static void ApplyRank(SimKernel k, int sid, byte newRank)
    {
        k.RankArr[sid] = newRank;
        long handle = k.HandlesArr[sid];
        k.SetTrainingScale(handle, RankTrainingScales[newRank]);
        k.RefreshSoldierMaxHp(sid);
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null || !world.VeterancyEnabled) return;
        _tickAccum++;
        if (_tickAccum < ScanIntervalTicks) return;
        float windowSec = _tickAccum * dt;
        _tickAccum = 0;

        var k = world.Kernel;
        float now = world.SimTime;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive) continue;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                float gain = 0.0f;
                int kills = k.KillsArr[sid];
                int prevKills = k.LastKillsArr[sid];
                if (kills > prevKills)
                {
                    gain += (kills - prevKills) * XpPerKill;
                    k.LastKillsArr[sid] = kills;
                }
                bool fighting = k.EngagedIdArr[sid] >= 0
                    || (k.LastCombatTimeArr[sid] > 0.0f && now - k.LastCombatTimeArr[sid] < 1.0f)
                    || (k.LastRangedFireTimeArr[sid] > 0.0f && now - k.LastRangedFireTimeArr[sid] < 1.2f);
                if (fighting)
                    gain += XpPerCombatSec * windowSec;

                if (gain > 0.0f)
                    GrantXp(world, sid, gain);
            }
        }
    }
}
