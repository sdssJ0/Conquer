using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Field General / Commander system:
/// - Attaches a physical high-HP commander entity inside a squad with a visible banner.
/// - Projects a passive 22m command aura (+10% dmg, +8% attack rate, morale regen) via SimKernel.SetTimedScale.
/// - Provides an active Warcry skill (8s burst buff + morale/stamina surge, 25s cooldown).
/// - Triggers a local morale shock when a general falls in battle.
/// </summary>
public sealed class GeneralSystem
{
    public const float DefaultAuraRadiusM = 22.0f;
    public const float WarcryRadiusM = 26.0f;
    public const float DeathShockRadiusM = 30.0f;
    public const float DeathMoraleShock = 28.0f;
    public const float WarcryDurationSec = 8.0f;
    public const float WarcryCooldownSec = 25.0f;
    public const float GeneralMaxHpMult = 3.2f;
    public const float PlayerAvatarVisionRangeM = 64.0f;
    public const float PlayerAvatarEyeHeightM = 2.65f;
    private const int ScanIntervalTicks = 15; // 0.5s at 30 Hz

    public static readonly Vector4 GeneralSelfScale = new(1.45f, 1.35f, 1.45f, 1.15f);
    public static readonly Vector4 AvatarSelfScale = new(1.45f, 1.35f, 1.45f, 1.36f);
    public static readonly Vector4 BodyguardScale = new(1.14f, 1.08f, 1.15f, 1.32f);
    public static readonly Vector4 AuraScale = new(1.10f, 1.10f, 1.10f, 1.08f);
    public static readonly Vector4 WarcryScale = new(1.28f, 1.22f, 1.35f, 1.22f);

    public enum GeneralTrait
    {
        Cautious = 0, // 慎守·固守不出：依托险要/城防，追击半径极短 (24m)
        Balanced = 1, // 沉稳·权变合击：常规诸兵协同，适度追击 (46m)
        Reckless = 2, // 悍勇·穷追不舍：喜主动出击/出城迎战，易被诱入伏击圈 (115m)
        Cunning = 3,  // 多谋·善设伏兵：擅树林/峡谷设伏，不轻入高地火网 (36m)
    }

    public sealed class GeneralInstance
    {
        public int Id;
        public int Faction;
        public int SquadId;
        public int SoldierId;
        public long SoldierHandle;
        public string Name = "将军";
        public bool IsPlayerAvatar;
        public GeneralTrait Trait = GeneralTrait.Balanced;
        public bool IntelRevealed;
        public string CustomIntelHint = string.Empty;
        public float AuraRadius = DefaultAuraRadiusM;
        // The UI can read this before the next aura/death scan. A recycled
        // soldier slot must never briefly show the previous owner's banner.
        internal SimKernel BoundKernel;
        public bool Alive => BoundKernel != null && BoundKernel.IsCurrentSoldier(SoldierHandle)
            && BoundKernel.AliveArr[SoldierId] != 0;
        public Vector2 LastPos;
        public float WarcryReadyAt;
        public float WarcryActiveUntil = -1.0f;
        public float WarcryStartedAt = -100.0f;
        public float FallenAt = -100.0f;
    }

    public readonly List<GeneralInstance> Generals = new();
    public bool IsPlayerAvatarFallen { get; private set; }
    public event Action<GeneralInstance> PlayerAvatarFallen;
    public event Action<Vector2> WarcryTriggered;
    private readonly Dictionary<int, GeneralInstance> _byId = new();
    private int _nextId = 1;
    private int _tickAccum;

    public void Reset()
    {
        foreach (var gen in Generals) gen.BoundKernel = null;
        Generals.Clear();
        _byId.Clear();
        IsPlayerAvatarFallen = false;
        _nextId = 1;
        _tickAccum = 0;
    }

    public GeneralInstance GetPlayerAvatar()
    {
        foreach (var g in Generals)
            if (g.IsPlayerAvatar) return g;
        foreach (var g in Generals)
            if (g.Faction == FactionDefs.Player && g.Alive) return g;
        return null;
    }

    public bool TryGetPlayerAvatarPos(BattleWorld world, out Vector2 pos)
    {
        pos = Vector2.Zero;
        if (world == null) return false;
        var av = GetPlayerAvatar();
        if (av == null || !av.Alive) return false;
        var k = world.Kernel;
        if ((uint)av.SoldierId >= (uint)k.SoldierCount || k.AliveArr[av.SoldierId] == 0) return false;
        pos = new Vector2(k.PosXArr[av.SoldierId], k.PosYArr[av.SoldierId]);
        return true;
    }

    public GeneralInstance GetGeneral(int id) => _byId.GetValueOrDefault(id);

    public GeneralInstance GetSquadGeneral(Squad sq)
    {
        if (sq == null || sq.GeneralId <= 0) return null;
        var gen = GetGeneral(sq.GeneralId);
        return gen != null && gen.Alive && gen.SquadId == sq.Id ? gen : null;
    }

    public GeneralInstance GetGeneralBySoldierId(int soldierId)
    {
        foreach (var g in Generals)
            if (g.SoldierId == soldierId && g.Alive) return g;
        return null;
    }

    // Run after the formation transaction has assigned all soldiers. Multiple
    // generals retain their personal cooldowns and auras. The earliest appointed
    // living general leads the squad, with succession on death or detachment.
    internal void RebindSquads(BattleWorld world)
    {
        foreach (var gen in Generals)
        {
            if (gen.BoundKernel == null) continue;
            var old = world.GetSquad(gen.SquadId);
            if (old?.GeneralId == gen.Id) old.GeneralId = -1;
        }
        foreach (var gen in Generals)
        {
            if (!gen.Alive) continue;
            gen.SquadId = world.Kernel.WorldSquadIdArr[gen.SoldierId];
            var sq = world.GetSquad(gen.SquadId);
            if (sq != null && (sq.GeneralId < 0 || gen.Id < sq.GeneralId))
                sq.GeneralId = gen.Id;
        }
    }

    public static string TraitNameCn(GeneralTrait trait) => trait switch
    {
        GeneralTrait.Cautious => "慎守·固守不出",
        GeneralTrait.Reckless => "悍勇·穷追不舍",
        GeneralTrait.Cunning => "多谋·善设伏兵",
        _ => "沉稳·权变合击",
    };

    public static string TraitTacticalAdviceCn(GeneralTrait trait) => trait switch
    {
        GeneralTrait.Cautious => "此将极善固守城关险要，不轻易追出，宜用远程压制、夜袭或强攻破口。",
        GeneralTrait.Reckless => "此将悍勇轻躁、最喜穷追不舍！若以轻骑/小队诱敌，极易将其引入峡谷火网或调离城门！",
        GeneralTrait.Cunning => "此将老谋深算、好设伏兵且见势即退，切忌孤军直入林谷，宜先派斥候探路。",
        _ => "此将进退有度、注重诸兵协同，宜先打乱其侧翼骑兵再合围中军。",
    };

    public GeneralInstance GetNearestGeneralForFaction(int faction, Vector2 pos, float maxDistM = 120.0f)
    {
        float bestSq = maxDistM * maxDistM;
        GeneralInstance best = null;
        foreach (var g in Generals)
        {
            if (!g.Alive || g.Faction != faction) continue;
            float dSq = g.LastPos.DistanceSquaredTo(pos);
            if (dSq <= bestSq) { bestSq = dSq; best = g; }
        }
        return best;
    }

    public GeneralInstance SpawnPlayerAvatarBodyguard(BattleWorld world, Vector2 pos, float facing, string name = "主帅·镇北将军", int guardCount = 8)
    {
        if (world == null) return null;
        var sq = world.SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, Math.Max(4, guardCount), pos, facing, 4, 1.9f, 1.9f);
        if (sq == null) return null;
        sq.IsBodyguard = true;
        var k = world.Kernel;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            VeterancySystem.GrantXp(world, sid, VeterancySystem.XpForVeteran);
            k.SetTimedScale(k.HandlesArr[sid], "royal_bodyguard", BodyguardScale, 1e9);
        }
        return AttachGeneralToSquad(world, sq, name, GeneralTrait.Balanced, isPlayerAvatar: true);
    }

    public GeneralInstance AttachGeneralToSquad(BattleWorld world, Squad sq, string name = null, GeneralTrait? trait = null, string customIntelHint = "", bool isPlayerAvatar = false)
    {
        if (world == null || sq == null || sq.SoldierIds.Count == 0 || world.GetSquad(sq.Id) != sq) return null;
        var k = world.Kernel;
        var current = GetSquadGeneral(sq);
        if (current != null)
        {
            if (trait.HasValue) current.Trait = trait.Value;
            if (!string.IsNullOrEmpty(customIntelHint)) current.CustomIntelHint = customIntelHint;
            if (isPlayerAvatar) current.IsPlayerAvatar = true;
            return current;
        }
        // A second commander may already be in line before the death scan.
        if (sq.GeneralId > 0)
        {
            RebindSquads(world);
            current = GetSquadGeneral(sq);
            if (current != null)
            {
                if (trait.HasValue) current.Trait = trait.Value;
                if (!string.IsNullOrEmpty(customIntelHint)) current.CustomIntelHint = customIntelHint;
                if (isPlayerAvatar) current.IsPlayerAvatar = true;
                return current;
            }
        }
        var centroid = world.GetSquadCentroid(sq.Id);
        int bestSid = -1;
        float bestDistSq = float.PositiveInfinity;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            float dSq = new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(centroid);
            if (dSq < bestDistSq) { bestDistSq = dSq; bestSid = sid; }
        }
        if (bestSid < 0) return null;

        long handle = k.HandlesArr[bestSid];
        k.SetSoldierGeneralFlag(bestSid, true);

        bool autoAvatar = isPlayerAvatar;
        if (!autoAvatar && sq.Faction == FactionDefs.Player)
        {
            bool hasAvatar = false;
            foreach (var ex in Generals) if (ex.IsPlayerAvatar) { hasAvatar = true; break; }
            if (!hasAvatar) autoAvatar = true;
        }
        k.SetTimedScale(handle, "general_self", autoAvatar ? AvatarSelfScale : GeneralSelfScale, 1e9);

        GeneralTrait resolvedTrait = trait ?? RollDefaultTrait(sq.Faction, sq.Id);
        var gen = new GeneralInstance
        {
            Id = _nextId++,
            Faction = sq.Faction,
            SquadId = sq.Id,
            SoldierId = bestSid,
            SoldierHandle = handle,
            Name = !string.IsNullOrEmpty(name) ? name : (sq.Faction == 0 ? "主帅·镇北将军" : "敌军主帅"),
            IsPlayerAvatar = autoAvatar,
            Trait = resolvedTrait,
            CustomIntelHint = customIntelHint ?? string.Empty,
            AuraRadius = DefaultAuraRadiusM,
            BoundKernel = k,
            LastPos = new Vector2(k.PosXArr[bestSid], k.PosYArr[bestSid]),
            WarcryReadyAt = 0.0f,
            WarcryActiveUntil = -1.0f,
        };
        Generals.Add(gen);
        _byId[gen.Id] = gen;
        sq.GeneralId = gen.Id;
        return gen;
    }

    private static GeneralTrait RollDefaultTrait(int faction, int salt)
    {
        uint h = (uint)GD.Hash(new Vector2I(faction * 37 + 13, salt * 19 + 7)) % 100u;
        return faction switch
        {
            FactionDefs.Bandit => h < 52u ? GeneralTrait.Reckless : (h < 88u ? GeneralTrait.Cunning : GeneralTrait.Balanced),
            FactionDefs.Warlord => h < 45u ? GeneralTrait.Cunning : (h < 78u ? GeneralTrait.Balanced : GeneralTrait.Cautious),
            FactionDefs.Militia => h < 65u ? GeneralTrait.Cautious : GeneralTrait.Balanced,
            _ => h < 34u ? GeneralTrait.Reckless : (h < 68u ? GeneralTrait.Balanced : (h < 88u ? GeneralTrait.Cautious : GeneralTrait.Cunning)),
        };
    }

    public bool CanTriggerWarcry(BattleWorld world, GeneralInstance gen) =>
        world != null && gen != null && gen.BoundKernel == world.Kernel && gen.Alive
        && world.SimTime >= gen.WarcryReadyAt;

    public bool TriggerWarcry(BattleWorld world, GeneralInstance gen)
    {
        if (!CanTriggerWarcry(world, gen)) return false;
        var k = world.Kernel;
        float now = world.SimTime;
        gen.LastPos = new Vector2(k.PosXArr[gen.SoldierId], k.PosYArr[gen.SoldierId]);
        gen.WarcryStartedAt = now;
        gen.WarcryActiveUntil = now + WarcryDurationSec;
        gen.WarcryReadyAt = now + WarcryCooldownSec;

        int affected = 0;
        float rSq = WarcryRadiusM * WarcryRadiusM;
        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.Faction != gen.Faction) continue;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                var pos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                if (pos.DistanceSquaredTo(gen.LastPos) > rSq) continue;
                if (k.SetTimedScale(k.HandlesArr[sid], "general_warcry", WarcryScale, now + WarcryDurationSec)) affected++;
                k.StaminaArr[sid] = MathF.Min(100.0f, k.StaminaArr[sid] + 25.0f);
                if (world.MoraleEnabled)
                    k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 18.0f);
            }
        }
        if (gen.Faction == 0) world.Feedback.Add(BattleFeedback.Kind.Warcry, world.TickCount, affected);
        WarcryTriggered?.Invoke(gen.LastPos);
        return true;
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null || Generals.Count == 0) return;
        _tickAccum++;
        if (_tickAccum < ScanIntervalTicks) return;
        float windowSec = _tickAccum * dt;
        _tickAccum = 0;

        var k = world.Kernel;
        float now = world.SimTime;

        bool needsRebind = false;
        for (int gi = 0; gi < Generals.Count; gi++)
        {
            var gen = Generals[gi];
            if (!k.IsCurrentSoldier(gen.SoldierHandle))
            {
                // A streamed-out encounter is not a battlefield death.
                var previous = world.GetSquad(gen.SquadId);
                if (previous?.GeneralId == gen.Id) previous.GeneralId = -1;
                gen.BoundKernel = null;
                _byId.Remove(gen.Id);
                Generals.RemoveAt(gi--);
                needsRebind = true;
                continue;
            }
            if (gen.BoundKernel == null) continue;

            int gSid = gen.SoldierId;
            if (k.AliveArr[gSid] == 0)
            {
                HandleGeneralFallen(world, gen);
                needsRebind = true;
                continue;
            }

            gen.LastPos = new Vector2(k.PosXArr[gSid], k.PosYArr[gSid]);
            float auraSq = gen.AuraRadius * gen.AuraRadius;
            bool enemyNearby = false;
            const float aiWarcryRangeSq = 16.0f * 16.0f;

            foreach (var sq in world.Squads)
            {
                if (!sq.SimActive) continue;
                if (sq.Faction == gen.Faction)
                {
                    if (sq.AnchorPos.DistanceSquaredTo(gen.LastPos) > (gen.AuraRadius + 24.0f) * (gen.AuraRadius + 24.0f))
                        continue;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        if (new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(gen.LastPos) > auraSq)
                            continue;
                        k.SetTimedScale(k.HandlesArr[sid], "general_aura", AuraScale, now + 0.80);
                        if (world.MoraleEnabled && k.MoraleArr[sid] < 100.0f)
                            k.MoraleArr[sid] = MathF.Min(100.0f, k.MoraleArr[sid] + 3.0f * windowSec);
                    }
                }
                else if (gen.Faction != 0 && world.AiEnabled && !enemyNearby && CanTriggerWarcry(world, gen))
                {
                    if (sq.AnchorPos.DistanceSquaredTo(gen.LastPos) <= aiWarcryRangeSq)
                        enemyNearby = true;
                }
            }

            if (enemyNearby)
                TriggerWarcry(world, gen);
        }
        if (needsRebind) RebindSquads(world);
    }

    private void HandleGeneralFallen(BattleWorld world, GeneralInstance gen)
    {
        gen.BoundKernel = null;
        gen.FallenAt = world.SimTime;
        var sq = world.GetSquad(gen.SquadId);
        if (sq != null && sq.GeneralId == gen.Id) sq.GeneralId = -1;

        if (gen.IsPlayerAvatar && !IsPlayerAvatarFallen)
        {
            IsPlayerAvatarFallen = true;
            world.PostTacticalNotice($"主帅【{gen.Name}】战死沙场！三军无主，此战已败！");
            PlayerAvatarFallen?.Invoke(gen);
        }

        if (!world.MoraleEnabled) return;
        var k = world.Kernel;
        float rSq = DeathShockRadiusM * DeathShockRadiusM;
        foreach (var allySq in world.Squads)
        {
            if (!allySq.SimActive || allySq.Faction != gen.Faction) continue;
            foreach (int sid in allySq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                if (new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(gen.LastPos) <= rSq)
                    world.MoraleSystem.ApplyShock(k, sid, DeathMoraleShock);
            }
        }
    }
}
