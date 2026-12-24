using System;
using Conquerer.Data;

namespace Conquerer.Sim;

public enum DiplomaticRelation : byte
{
    Allied = 0,
    Neutral = 1,
    Truce = 2,
    Hostile = 3,
}

/// <summary>
/// 8-faction symmetric diplomacy &amp; opinion matrix with lock-free bitmasks for hot-path combat kernels.
/// Supports Allied / Neutral / timed Truce / Hostile transitions and fires OnRelationChanged for UI &amp; AI.
/// </summary>
public sealed class DiplomacySystem
{
    private const int N = FactionDefs.MaxFactions;

    private readonly DiplomaticRelation[,] _relations = new DiplomaticRelation[N, N];
    private readonly float[,] _opinion = new float[N, N];
    private readonly float[,] _truceUntil = new float[N, N];

    public byte[] HostileMask { get; } = new byte[N];
    public byte[] AllyMask { get; } = new byte[N];
    public int Version { get; private set; } = 1;

    public event Action<int, int, DiplomaticRelation> RelationChanged;

    public DiplomacySystem()
    {
        ResetDefaults();
    }

    /// <summary>
    /// Default chaotic-era East Asian sandbox relations:
    /// - Player(0) starts Hostile to Imperial(1) &amp; Bandit(3), Neutral to Warlord(2), Militia(4), Villager(5).
    /// - Imperial(1), Warlord(2), and Bandit(3) are mutually Hostile.
    /// - Bandit(3) raids Militia(4) and Villager(5) (villagers stay non-aggressive unless forced).
    /// </summary>
    public void ResetDefaults()
    {
        for (int a = 0; a < N; a++)
        {
            for (int b = 0; b < N; b++)
            {
                _relations[a, b] = a == b ? DiplomaticRelation.Allied : DiplomaticRelation.Neutral;
                _opinion[a, b] = a == b ? 100.0f : 0.0f;
                _truceUntil[a, b] = -1.0f;
            }
        }

        // Player starting diplomacy
        SetPairRaw(FactionDefs.Player, FactionDefs.Imperial, DiplomaticRelation.Hostile, -45.0f);
        SetPairRaw(FactionDefs.Player, FactionDefs.Warlord, DiplomaticRelation.Neutral, 0.0f);
        SetPairRaw(FactionDefs.Player, FactionDefs.Bandit, DiplomaticRelation.Hostile, -60.0f);
        SetPairRaw(FactionDefs.Player, FactionDefs.Militia, DiplomaticRelation.Neutral, 20.0f);
        SetPairRaw(FactionDefs.Player, FactionDefs.Villager, DiplomaticRelation.Neutral, 15.0f);

        // Inter-faction sandbox conflicts
        SetPairRaw(FactionDefs.Imperial, FactionDefs.Warlord, DiplomaticRelation.Hostile, -40.0f);
        SetPairRaw(FactionDefs.Imperial, FactionDefs.Bandit, DiplomaticRelation.Hostile, -70.0f);
        SetPairRaw(FactionDefs.Imperial, FactionDefs.Militia, DiplomaticRelation.Neutral, 5.0f);
        SetPairRaw(FactionDefs.Warlord, FactionDefs.Bandit, DiplomaticRelation.Hostile, -50.0f);
        SetPairRaw(FactionDefs.Bandit, FactionDefs.Militia, DiplomaticRelation.Hostile, -80.0f);
        SetPairRaw(FactionDefs.Bandit, FactionDefs.Villager, DiplomaticRelation.Hostile, -80.0f);

        RebuildMasks();
    }

    private void SetPairRaw(int a, int b, DiplomaticRelation rel, float op)
    {
        _relations[a, b] = _relations[b, a] = rel;
        _opinion[a, b] = _opinion[b, a] = Math.Clamp(op, -100.0f, 100.0f);
        _truceUntil[a, b] = _truceUntil[b, a] = -1.0f;
    }

    private void RebuildMasks()
    {
        for (int a = 0; a < N; a++)
        {
            byte h = 0;
            byte al = (byte)(1 << a);
            bool nonCombatant = FactionDefs.IsNonCombatant(a);
            for (int b = 0; b < N; b++)
            {
                if (a == b) continue;
                var rel = _relations[a, b];
                if (rel == DiplomaticRelation.Hostile && !nonCombatant)
                    h |= (byte)(1 << b);
                else if (rel == DiplomaticRelation.Allied)
                    al |= (byte)(1 << b);
            }
            HostileMask[a] = h;
            AllyMask[a] = al;
        }
        Version++;
    }

    public DiplomaticRelation GetRelation(int a, int b)
    {
        if ((uint)a >= N || (uint)b >= N) return DiplomaticRelation.Neutral;
        return _relations[a, b];
    }

    public float GetOpinion(int a, int b)
    {
        if ((uint)a >= N || (uint)b >= N) return 0.0f;
        return _opinion[a, b];
    }

    public float GetTruceRemaining(int a, int b, float simTime)
    {
        if ((uint)a >= N || (uint)b >= N || _relations[a, b] != DiplomaticRelation.Truce) return 0.0f;
        return MathF.Max(0.0f, _truceUntil[a, b] - simTime);
    }

    public bool IsHostile(int attacker, int target)
    {
        if ((uint)attacker >= N || (uint)target >= N) return false;
        return (HostileMask[attacker] & (1 << target)) != 0;
    }

    public bool AreMutuallyHostileOrThreatening(int a, int b)
    {
        if ((uint)a >= N || (uint)b >= N) return false;
        return ((HostileMask[a] & (1 << b)) | (HostileMask[b] & (1 << a))) != 0;
    }

    public bool IsAllied(int a, int b)
    {
        if ((uint)a >= N || (uint)b >= N) return false;
        return (AllyMask[a] & (1 << b)) != 0;
    }

    public bool IsFriendly(int a, int b) => a == b || IsAllied(a, b);

    public void SetRelation(int a, int b, DiplomaticRelation rel, float simTime = 0.0f, float truceDurationSec = 90.0f)
    {
        if ((uint)a >= N || (uint)b >= N || a == b) return;
        bool changed = _relations[a, b] != rel;
        _relations[a, b] = _relations[b, a] = rel;
        if (rel == DiplomaticRelation.Truce)
            _truceUntil[a, b] = _truceUntil[b, a] = simTime + MathF.Max(10.0f, truceDurationSec);
        else
            _truceUntil[a, b] = _truceUntil[b, a] = -1.0f;

        if (changed)
        {
            RebuildMasks();
            RelationChanged?.Invoke(a, b, rel);
        }
    }

    public void ModifyOpinion(int a, int b, float delta)
    {
        if ((uint)a >= N || (uint)b >= N || a == b) return;
        float next = Math.Clamp(_opinion[a, b] + delta, -100.0f, 100.0f);
        _opinion[a, b] = _opinion[b, a] = next;
    }

    public void Step(float simTime)
    {
        bool dirty = false;
        for (int a = 0; a < N; a++)
        {
            for (int b = a + 1; b < N; b++)
            {
                if (_relations[a, b] == DiplomaticRelation.Truce && _truceUntil[a, b] >= 0.0f && simTime >= _truceUntil[a, b])
                {
                    _relations[a, b] = _relations[b, a] = DiplomaticRelation.Neutral;
                    _truceUntil[a, b] = _truceUntil[b, a] = -1.0f;
                    dirty = true;
                    RelationChanged?.Invoke(a, b, DiplomaticRelation.Neutral);
                }
            }
        }
        if (dirty) RebuildMasks();
    }

    public static string RelationLabelCn(DiplomaticRelation rel) => rel switch
    {
        DiplomaticRelation.Allied => "同盟",
        DiplomaticRelation.Neutral => "中立",
        DiplomaticRelation.Truce => "停战",
        _ => "敌对",
    };
}
