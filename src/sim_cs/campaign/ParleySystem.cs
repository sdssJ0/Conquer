using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

public enum PrisonerAction
{
    Release = 0,
    Recruit = 1,
    ConscriptLogistics = 2,
    Execute = 3,
    Interrogate = 4,
}

/// <summary>
/// Dynamic battlefield diplomacy, parley leverage calculation, quick gifts, truces, alliances,
/// intimidation/extortion, surrender conversion, and post-battle prisoner resolution.
/// </summary>
public static class ParleySystem
{
    public const float GiftSilverCost = 40.0f;
    public const float DefaultTruceSec = 95.0f;

    public sealed class ParleyContext
    {
        public int TargetSquadId;
        public int Faction;
        public string FactionName;
        public DiplomaticRelation Relation;
        public float Opinion;
        public int PlayerStrength;
        public int TargetStrength;
        public float PlayerAvgStamina;
        public float TargetAvgStamina;
        public bool PlayerHasHighGround;
        public bool EnemyGeneralAlive;
        public bool IsEncircled;
        public bool IsStarving;
        public bool IsNegotiatedSoftened;
        public bool CanDemandSurrender;
        public string SurrenderBlockReason = string.Empty;
        public float Leverage; // -100..+100
        public float GiftCost;
        public float TruceCost;
        public float AllyCost;
        public float ExtortYield;
        public float TruceChance;
        public float AllyChance;
        public float SurrenderChance;
        public float ExtortChance;
    }

    public readonly record struct ParleyOutcome(bool Success, string NoticeCn);

    public sealed class PendingPrisonerEvent
    {
        public int Faction;
        public StringName UnitType;
        public int Count;
        public Vector2 Pos;
    }

    public static ParleyContext Evaluate(BattleWorld world, int targetSquadId)
    {
        var sq = world?.GetSquad(targetSquadId);
        if (sq == null) return null;

        var targetPos = world.GetSquadCentroid(sq.Id);
        int fac = sq.Faction;
        var rel = world.Diplomacy.GetRelation(FactionDefs.Player, fac);
        float op = world.Diplomacy.GetOpinion(FactionDefs.Player, fac);

        int playerStr = 0, targetStr = 0;
        float pStamSum = 0.0f, tStamSum = 0.0f;
        float pMaxH = float.NegativeInfinity;
        float tH = world.GetEffectiveHeight(targetPos);
        const float localRadSq = 85.0f * 85.0f;

        foreach (var other in world.Squads)
        {
            if (!other.SimActive) continue;
            int alive = world.GetSquadAliveCount(other.Id);
            if (alive <= 0) continue;
            var pos = world.GetSquadCentroid(other.Id);
            if (pos.DistanceSquaredTo(targetPos) > localRadSq) continue;

            if (other.Faction == FactionDefs.Player || world.Diplomacy.IsAllied(FactionDefs.Player, other.Faction))
            {
                playerStr += alive;
                pStamSum += other.StaminaAvg * alive;
                pMaxH = MathF.Max(pMaxH, world.GetEffectiveHeight(pos));
            }
            else if (other.Faction == fac)
            {
                targetStr += alive;
                tStamSum += other.StaminaAvg * alive;
            }
        }
        if (targetStr <= 0) targetStr = Math.Max(1, world.GetSquadAliveCount(sq.Id));
        if (playerStr <= 0) playerStr = Math.Max(1, world.BlueAlive);

        float pStam = pStamSum > 0.0f ? pStamSum / playerStr : 100.0f;
        float tStam = tStamSum > 0.0f ? tStamSum / targetStr : sq.StaminaAvg;
        bool highGround = float.IsFinite(pMaxH) && pMaxH >= tH + 2.0f;

        float ratio = (float)playerStr / Math.Max(1, targetStr);
        float ratioScore = Math.Clamp((ratio - 1.0f) * 38.0f, -45.0f, 55.0f);
        float stamScore = Math.Clamp((pStam - tStam) * 0.25f, -15.0f, 15.0f);
        float terrainScore = highGround ? 10.0f : 0.0f;
        float repScore = (world.Reputation.Renown - 20.0f) * 0.35f;
        float dreadScore = world.Reputation.Dread * 0.25f;
        float leverage = Math.Clamp(ratioScore + stamScore + terrainScore + repScore + dreadScore, -100.0f, 100.0f);

        float truceCost = MathF.Round(Math.Clamp(60.0f - leverage * 0.45f - op * 0.35f, 15.0f, 140.0f));
        float allyCost = MathF.Round(Math.Clamp(75.0f + targetStr * 1.4f - op * 0.9f - world.Reputation.Honor * 0.45f, 30.0f, 260.0f));
        float extortYield = MathF.Round(Math.Clamp(35.0f + targetStr * 1.3f, 30.0f, 150.0f));

        float truceChance = Math.Clamp(0.45f + leverage * 0.0045f + op * 0.004f + world.Reputation.Renown * 0.002f, 0.12f, 0.96f);
        float allyChance = fac == FactionDefs.Imperial
            ? Math.Clamp(0.10f + op * 0.006f + world.Reputation.Honor * 0.004f, 0.05f, 0.85f)
            : Math.Clamp(0.38f + op * 0.006f + world.Reputation.Renown * 0.003f + world.Reputation.Honor * 0.0025f, 0.10f, 0.95f);

        // Hard tactical surrender prerequisites:
        // Requires killing/absence of enemy general, genuine encirclement/starvation, or prior diplomatic softening —
        // AND strictly blocks spam-clicking after refusal!
        bool enemyGeneralAlive = world.Generals != null
            && world.Generals.GetNearestGeneralForFaction(fac, targetPos, 95.0f) != null;

        int encircleMask = 0;
        int encirclingDirs = 0;
        var flankAngles = new List<float>(8);
        const float encRadSq = 68.0f * 68.0f;
        foreach (var other in world.Squads)
        {
            if (!other.SimActive || (other.Faction != FactionDefs.Player && !world.Diplomacy.IsAllied(FactionDefs.Player, other.Faction)))
                continue;
            if (world.GetSquadAliveCount(other.Id) < 5) continue;
            var pos = world.GetSquadCentroid(other.Id);
            if (pos.DistanceSquaredTo(targetPos) > encRadSq) continue;
            float ang = (pos - targetPos).Angle();
            flankAngles.Add(ang);
            int q = ((int)MathF.Floor((ang + MathF.PI) / (MathF.PI * 0.5f))) & 3;
            if ((encircleMask & (1 << q)) == 0) { encircleMask |= (1 << q); encirclingDirs++; }
        }
        bool widePincer = false;
        for (int a = 0; a < flankAngles.Count && !widePincer; a++)
            for (int b = a + 1; b < flankAngles.Count; b++)
                if (MathF.Abs(Mathf.AngleDifference(flankAngles[a], flankAngles[b])) >= 2.25f) { widePincer = true; break; } // >= ~129 deg pincer
        bool isEncircled = (encirclingDirs >= 3 || (encirclingDirs >= 2 && widePincer)) && ratio >= 1.40f;

        bool isStarving = sq.Rations <= 5.0f;
        if (!isStarving && world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
                if (!f.IsCamp && f.OwnerFaction == fac && f.GrainStock <= 1.0f && f.Center.DistanceSquaredTo(targetPos) <= 65.0f * 65.0f)
                { isStarving = true; break; }
        }
        bool isSoftened = rel == DiplomaticRelation.Truce || op >= 15.0f;

        // Check anti-spam refusal lock
        const float RefusalCooldownSec = 45.0f;
        int sqAliveNow = Math.Max(1, world.GetSquadAliveCount(sq.Id));
        bool canSurrender = true;
        string blockReason = string.Empty;

        if (sq.SurrenderRefuseCount >= 2)
        {
            canSurrender = false;
            blockReason = "敌军已决意死战，本战不再受降";
        }
        else if (sq.SurrenderRefuseCount == 1)
        {
            float sinceRefuse = world.SimTime - sq.SurrenderRefusedAt;
            bool heavyLossSince = sq.SurrenderRefuseAliveSnap > 0 && sqAliveNow <= (int)(sq.SurrenderRefuseAliveSnap * 0.72f);
            bool newLeverage = !enemyGeneralAlive || isEncircled || isStarving || heavyLossSince;
            if (sinceRefuse < RefusalCooldownSec)
            {
                canSurrender = false;
                blockReason = $"刚拒降，需待 {(int)MathF.Ceiling(RefusalCooldownSec - sinceRefuse)}s 后再议";
            }
            else if (!newLeverage)
            {
                canSurrender = false;
                blockReason = "此前已拒降，需斩将、合围或再重创方能重议";
            }
        }

        if (canSurrender)
        {
            bool metMajorCondition =
                (!enemyGeneralAlive && ratio >= 1.55f)
                || ((isEncircled || isStarving) && ratio >= 1.40f)
                || (isSoftened && (fac != FactionDefs.Imperial ? (ratio >= 1.45f || op >= 30.0f) : (!enemyGeneralAlive || isEncircled || op >= 40.0f)));
            if (!metMajorCondition)
            {
                canSurrender = false;
                if (enemyGeneralAlive && !isEncircled && !isStarving)
                    blockReason = "敌将尚存且未成合围（需先斩将、合围断粮或谈判软化）";
                else
                    blockReason = "兵力威压不足（需形成优势合围或谈判软化）";
            }
        }

        float surrenderChance = 0.0f;
        if (canSurrender)
        {
            float factionMod = fac == FactionDefs.Bandit ? 0.12f
                : (fac == FactionDefs.Militia ? 0.08f
                : (fac == FactionDefs.Imperial ? -0.16f : 0.0f));
            float condScore = (!enemyGeneralAlive ? 0.24f : 0.0f)
                + (isEncircled ? 0.28f : 0.0f)
                + (isStarving ? 0.22f : 0.0f)
                + (isSoftened ? 0.18f : 0.0f)
                + Math.Clamp((ratio - 1.45f) * 0.18f, -0.15f, 0.32f)
                + Math.Clamp(leverage * 0.002f, -0.10f, 0.15f)
                + factionMod;
            surrenderChance = Math.Clamp(0.08f + condScore, 0.08f, 0.88f);
        }

        float extortChance = Math.Clamp(0.25f + (ratio - 1.0f) * 0.38f + world.Reputation.Dread * 0.004f + leverage * 0.0025f, 0.05f, 0.92f);

        return new ParleyContext
        {
            TargetSquadId = targetSquadId,
            Faction = fac,
            FactionName = FactionDefs.GetNameCn(fac),
            Relation = rel,
            Opinion = op,
            PlayerStrength = playerStr,
            TargetStrength = targetStr,
            PlayerAvgStamina = pStam,
            TargetAvgStamina = tStam,
            PlayerHasHighGround = highGround,
            EnemyGeneralAlive = enemyGeneralAlive,
            IsEncircled = isEncircled,
            IsStarving = isStarving,
            IsNegotiatedSoftened = isSoftened,
            CanDemandSurrender = canSurrender,
            SurrenderBlockReason = blockReason,
            Leverage = leverage,
            GiftCost = GiftSilverCost,
            TruceCost = truceCost,
            AllyCost = allyCost,
            ExtortYield = extortYield,
            TruceChance = truceChance,
            AllyChance = allyChance,
            SurrenderChance = surrenderChance,
            ExtortChance = extortChance,
        };
    }

    public static ParleyOutcome ExecuteAttack(BattleWorld world, IReadOnlyList<int> selectedSquadIds, int targetSquadId, Vector2 clickPos)
    {
        var tgt = world?.GetSquad(targetSquadId);
        if (tgt == null) return new(false, "目标部队已不在场上");

        int fac = tgt.Faction;
        var prev = world.Diplomacy.GetRelation(FactionDefs.Player, fac);
        string note = $"全军向{FactionDefs.GetNameCn(fac)}发起进攻！";

        if (prev == DiplomaticRelation.Truce || prev == DiplomaticRelation.Allied)
        {
            world.Reputation.AddAlignment(-22.0f);
            world.Diplomacy.ModifyOpinion(FactionDefs.Player, fac, -45.0f);
            world.Diplomacy.SetRelation(FactionDefs.Player, fac, DiplomaticRelation.Hostile, world.SimTime);
            note = $"背约突袭{FactionDefs.GetNameCn(fac)}！（仁义 -22，已宣战）";
        }
        else if (prev == DiplomaticRelation.Neutral)
        {
            world.Reputation.AddAlignment(-6.0f);
            world.Diplomacy.ModifyOpinion(FactionDefs.Player, fac, -20.0f);
            world.Diplomacy.SetRelation(FactionDefs.Player, fac, DiplomaticRelation.Hostile, world.SimTime);
            note = $"向中立势力{FactionDefs.GetNameCn(fac)}宣战！（仁义 -6）";
        }
        world.SyncDiplomacyToKernel();

        if (selectedSquadIds != null)
        {
            for (int i = 0; i < selectedSquadIds.Count; i++)
            {
                var sq = world.GetSquad(selectedSquadIds[i]);
                if (sq != null && sq.Faction == FactionDefs.Player)
                    FieldOrders.Attack(world, sq, targetSquadId, false, false, clickPos);
            }
        }
        world.StampAttackPulse(clickPos, false);
        return new(true, note);
    }

    public static ParleyOutcome ExecuteGift(BattleWorld world, int targetSquadId)
    {
        var tgt = world?.GetSquad(targetSquadId);
        if (tgt == null) return new(false, "目标部队已不在场上");
        int fac = tgt.Faction;
        if (!TrySpendCoin(world, GiftSilverCost))
            return new(false, $"军费不足（需 {GiftSilverCost:F0} 银）");

        world.Diplomacy.ModifyOpinion(FactionDefs.Player, fac, 22.0f);
        float newOp = world.Diplomacy.GetOpinion(FactionDefs.Player, fac);
        var rel = world.Diplomacy.GetRelation(FactionDefs.Player, fac);
        string name = FactionDefs.GetNameCn(fac);

        if (rel == DiplomaticRelation.Hostile && newOp >= -15.0f)
        {
            world.Diplomacy.SetRelation(FactionDefs.Player, fac, DiplomaticRelation.Truce, world.SimTime, DefaultTruceSec);
            HaltMutualCombat(world, FactionDefs.Player, fac);
            return new(true, $"赠银 {GiftSilverCost:F0} 示好，{name}暂缓兵锋（停战 {DefaultTruceSec:F0}s）");
        }
        if ((rel == DiplomaticRelation.Neutral || rel == DiplomaticRelation.Truce) && newOp >= 48.0f)
        {
            world.Diplomacy.SetRelation(FactionDefs.Player, fac, DiplomaticRelation.Allied, world.SimTime);
            return new(true, $"礼重情深！{name}欣然结盟，愿并肩作战！");
        }
        return new(true, $"赠银 {GiftSilverCost:F0} 予{name}，好感提升至 {newOp:+0;-0;0}");
    }

    public static ParleyOutcome ExecuteTruce(BattleWorld world, int targetSquadId)
    {
        var ctx = Evaluate(world, targetSquadId);
        if (ctx == null) return new(false, "目标部队已不在场上");
        if (ctx.Relation == DiplomaticRelation.Allied || ctx.Relation == DiplomaticRelation.Truce)
            return new(false, $"{ctx.FactionName}当前已非敌对状态");
        if (!TrySpendCoin(world, ctx.TruceCost))
            return new(false, $"军费不足（议和需 {ctx.TruceCost:F0} 银）");

        if (world.Rng.Randf() <= ctx.TruceChance)
        {
            world.Diplomacy.SetRelation(FactionDefs.Player, ctx.Faction, DiplomaticRelation.Truce, world.SimTime, DefaultTruceSec);
            world.Diplomacy.ModifyOpinion(FactionDefs.Player, ctx.Faction, 10.0f);
            HaltMutualCombat(world, FactionDefs.Player, ctx.Faction);
            return new(true, $"与{ctx.FactionName}达成停战借道协定（{DefaultTruceSec:F0}s）！");
        }
        world.Diplomacy.ModifyOpinion(FactionDefs.Player, ctx.Faction, -5.0f);
        return new(false, $"{ctx.FactionName}拒绝停战，谈判破裂！");
    }

    public static ParleyOutcome ExecuteAlly(BattleWorld world, int targetSquadId)
    {
        var ctx = Evaluate(world, targetSquadId);
        if (ctx == null) return new(false, "目标部队已不在场上");
        if (ctx.Relation == DiplomaticRelation.Allied)
            return new(false, $"{ctx.FactionName}已是同盟军");
        if (!TrySpendCoin(world, ctx.AllyCost))
            return new(false, $"军费不足（雇佣结盟需 {ctx.AllyCost:F0} 银）");

        if (world.Rng.Randf() <= ctx.AllyChance)
        {
            world.Diplomacy.SetRelation(FactionDefs.Player, ctx.Faction, DiplomaticRelation.Allied, world.SimTime);
            world.Diplomacy.ModifyOpinion(FactionDefs.Player, ctx.Faction, 20.0f);
            world.Reputation.AddRenown(3.0f);
            HaltMutualCombat(world, FactionDefs.Player, ctx.Faction);
            return new(true, $"{ctx.FactionName}接受聘约，正式结盟协同作战！（威望 +3）");
        }
        return new(false, $"{ctx.FactionName}嫌筹码不足，拒绝结盟！");
    }

    public static ParleyOutcome ExecuteDemandSurrender(BattleWorld world, int targetSquadId)
    {
        var ctx = Evaluate(world, targetSquadId);
        var sq = world?.GetSquad(targetSquadId);
        if (ctx == null || sq == null) return new(false, "目标部队已不在场上");
        if (!ctx.CanDemandSurrender)
            return new(false, $"无法劝降：{ctx.SurrenderBlockReason}");

        if (world.Rng.Randf() <= ctx.SurrenderChance)
        {
            int converted = ConvertSquadToFaction(world, sq, FactionDefs.Player);
            world.Reputation.AddRenown(5.0f);
            world.Reputation.AddAlignment(4.0f);
            return new(true, $"不战而屈人之兵！{converted} 名{ctx.FactionName}降卒归顺我军！（威望 +5）");
        }

        // Stamp refusal lock on target AND all neighboring same-faction squads (blocks spam-clicking across nearby squads!)
        var tgtPos = world.GetSquadCentroid(sq.Id);
        const float stampRadSq = 72.0f * 72.0f;
        foreach (var other in world.Squads)
        {
            if (other.Faction != sq.Faction || !other.SimActive) continue;
            if (other.Id == sq.Id || world.GetSquadCentroid(other.Id).DistanceSquaredTo(tgtPos) <= stampRadSq)
            {
                other.SurrenderRefuseCount++;
                other.SurrenderRefusedAt = world.SimTime;
                other.SurrenderRefuseAliveSnap = world.GetSquadAliveCount(other.Id);
            }
        }
        world.Diplomacy.SetRelation(FactionDefs.Player, ctx.Faction, DiplomaticRelation.Hostile, world.SimTime);
        world.Diplomacy.ModifyOpinion(FactionDefs.Player, ctx.Faction, -18.0f);
        string lockHint = sq.SurrenderRefuseCount >= 2 ? "（敌军已决意死战，不再受降）" : "（45s内拒降锁，需斩将或合围重创再议）";
        return new(false, $"{ctx.FactionName}宁死不降，拔刃相向！{lockHint}");
    }

    public static ParleyOutcome ExecuteExtort(BattleWorld world, int targetSquadId)
    {
        var ctx = Evaluate(world, targetSquadId);
        if (ctx == null) return new(false, "目标部队已不在场上");

        world.Reputation.AddAlignment(-10.0f);
        world.Diplomacy.ModifyOpinion(FactionDefs.Player, ctx.Faction, -18.0f);

        if (world.Rng.Randf() <= ctx.ExtortChance)
        {
            world.Logistics?.AddCoin(FactionDefs.Player, ctx.ExtortYield);
            world.Diplomacy.SetRelation(FactionDefs.Player, ctx.Faction, DiplomaticRelation.Truce, world.SimTime, 60.0f);
            HaltMutualCombat(world, FactionDefs.Player, ctx.Faction);
            return new(true, $"震慑成功！勒索{ctx.FactionName}缴银 {ctx.ExtortYield:F0}（仁义 -10，停战 60s）");
        }
        world.Diplomacy.SetRelation(FactionDefs.Player, ctx.Faction, DiplomaticRelation.Hostile, world.SimTime);
        return new(false, $"{ctx.FactionName}怒不可遏，拒绝交钱并宣战！");
    }

    public static ParleyOutcome ResolvePrisoners(BattleWorld world, PendingPrisonerEvent ev, PrisonerAction action)
    {
        if (world == null || ev == null) return new(false, string.Empty);
        string facName = FactionDefs.GetNameCn(ev.Faction);
        switch (action)
        {
            case PrisonerAction.Release:
                world.Reputation.AddAlignment(10.0f);
                world.Reputation.AddRenown(2.0f);
                world.Diplomacy.ModifyOpinion(FactionDefs.Player, ev.Faction, 15.0f);
                return new(true, $"释放 {ev.Count} 名{facName}降卒（仁义 +10，威望 +2，好感 +15）");

            case PrisonerAction.Recruit:
            {
                var ut = ev.UnitType == default ? UnitDefs.Infantry : ev.UnitType;
                var pos = world.IsPointTraversable(ev.Pos, 0) ? ev.Pos : world.GetPlayerArmyCenter();
                var sq = world.SpawnSquad(FactionDefs.Player, ut, ev.Count, pos, 0.0f, Math.Min(6, ev.Count));
                var k = world.Kernel;
                foreach (int sid in sq.SoldierIds)
                {
                    k.HpArr[sid] = k.GetSoldierMaxHp(sid) * 0.78f;
                    k.StaminaArr[sid] = 65.0f;
                }
                k.BumpViewVersion();
                world.Reputation.AddAlignment(-2.0f);
                return new(true, $"收编 {ev.Count} 名降卒入列！");
            }

            case PrisonerAction.ConscriptLogistics:
                world.Reputation.AddCampFollowers(ev.Count);
                world.Reputation.AddAlignment(-4.0f);
                return new(true, $"{ev.Count} 名降卒编入随军后勤民夫（休整与补给提升，现共 {world.Reputation.CampFollowers} 人）");

            case PrisonerAction.Execute:
                world.Reputation.AddRenown(6.0f);
                world.Reputation.AddAlignment(-16.0f);
                world.Diplomacy.ModifyOpinion(FactionDefs.Player, ev.Faction, -25.0f);
                return new(true, $"斩杀降卒立威！（威望 +6，恶名大增）");

            case PrisonerAction.Interrogate:
                world.Reputation.AddAlignment(-2.0f);
                return new(true, BuildPrisonerIntelReport(world, ev));

            default:
                return new(false, string.Empty);
        }
    }

    public static string BuildPrisonerIntelReport(BattleWorld world, PendingPrisonerEvent ev)
    {
        if (world == null || ev == null) return string.Empty;
        string facName = FactionDefs.GetNameCn(ev.Faction);
        var gen = world.Generals.GetNearestGeneralForFaction(ev.Faction, ev.Pos, 320.0f);
        int pinged = 0;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != ev.Faction || world.GetSquadAliveCount(sq.Id) <= 0) continue;
            if (sq.AnchorPos.DistanceSquaredTo(ev.Pos) > 280.0f * 280.0f) continue;
            world.VisionSystem?.MarkExploredRect(sq.AnchorPos.X - 18.0f, sq.AnchorPos.Y - 18.0f, sq.AnchorPos.X + 18.0f, sq.AnchorPos.Y + 18.0f);
            world.Villages?.IntelPings.Add(new VillageSystem.IntelPing
            {
                Pos = sq.AnchorPos,
                Faction = sq.Faction,
                Label = FactionDefs.GetShortTagCn(sq.Faction),
                ExpiresAt = world.SimTime + 36.0f,
            });
            pinged++;
        }

        if (gen != null)
        {
            gen.IntelRevealed = true;
            string traitCn = GeneralSystem.TraitNameCn(gen.Trait);
            string advice = !string.IsNullOrEmpty(gen.CustomIntelHint)
                ? gen.CustomIntelHint
                : GeneralSystem.TraitTacticalAdviceCn(gen.Trait);
            return $"审问{facName}降卒得密报：主将【{gen.Name}】性格【{traitCn}】！\n{advice}（已标出周边 {pinged} 处敌军动向）";
        }
        return $"审问{facName}降卒：已探明周边 {pinged} 支敌军方位并标于小地图！";
    }

    public static int ConvertSquadToFaction(BattleWorld world, Squad sq, int newFaction)
    {
        if (world == null || sq == null) return 0;
        var k = world.Kernel;
        int converted = 0;
        sq.Faction = newFaction;
        sq.AiTarget = -1;
        sq.AiContacts.Clear();
        sq.AiLastSeen = Vector2.Inf;
        sq.Patrol = false;
        sq.ForceMarch = false;
        sq.Sprint = false;
        FieldOrders.Halt(world, sq, true);
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            k.SetSoldierFactionDirect(sid, (byte)newFaction, newFaction == 0 || !world.FogOfWarEnabled);
            converted++;
        }
        world.RefreshPopulation();
        world.SyncDiplomacyToKernel();
        return converted;
    }

    private static bool TrySpendCoin(BattleWorld world, float amount)
    {
        if (world.IsSandboxMode) return true;
        return world.Logistics != null && world.Logistics.TrySpendCoin(FactionDefs.Player, amount);
    }

    private static void HaltMutualCombat(BattleWorld world, int facA, int facB)
    {
        world.SyncDiplomacyToKernel();
        var k = world.Kernel;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != facA && sq.Faction != facB) continue;
            if (sq.AttackId >= 0)
            {
                var tgt = world.GetSquad(sq.AttackId);
                if (tgt != null && (tgt.Faction == facA || tgt.Faction == facB))
                    FieldOrders.Halt(world, sq, false);
            }
            sq.AiTarget = -1;
            sq.AiContacts.Clear();
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                int eid = k.EngagedIdArr[sid];
                if ((uint)eid < (uint)k.SoldierCount && (k.FactionArr[eid] == facA || k.FactionArr[eid] == facB))
                    k.EngagedIdArr[sid] = -1;
            }
        }
    }
}
