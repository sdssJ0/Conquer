using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Pure-C# Physical Grain Logistics &amp; Siege Starvation System:
/// 1. Only Grain (粮草) — stored in Villages, Fortresses, Player's physical Baggage Train, and squad personal rations.
/// 2. Fortresses self-produce strictly LESS grain than their garrison upkeep, so they depend on physical Grain Convoys
///    auto-dispatched from surrounding Grain Villages along roads.
/// 3. Convoys (both enemy &amp; friendly) are real squads that can be intercepted/captured en route!
/// 4. Starvation penalties are gentle &amp; escapable (no HP death; stamina cap 82/62 + mild SAN/morale floor 40/42)
///    so cut-off armies always have a fighting chance to break out or raid food.
/// </summary>
public sealed class GrainLogisticsSystem
{
    public const float SupplyLinkRadiusM = 285.0f;
    public const float BaggageRefillRadiusM = 22.0f;
    public const float FortressRefillRadiusM = 34.0f;
    public const float VillageRefillRadiusM = 24.0f;
    public const float ConvoyDeliverRadiusM = 16.0f;
    public const float ConvoyInterceptRadiusM = 12.5f;
    public const float ConvoyDispatchCooldownSec = 34.0f;
    public const float VillageConvoyMinGrain = 115.0f;
    public const float FortressConvoyMinGrain = 175.0f;
    public const float ConvoyLoadGrain = 110.0f;
    public const int MaxActiveConvoys = 8;

    // Gentle, escapable starvation thresholds
    public const float LowRationsThreshold = 25.0f;
    public const float LowRationsStaminaCap = 82.0f;
    public const float EmptyRationsStaminaCap = 62.0f;
    public const float StarveSanityDrainPerSec = 0.42f;
    public const float StarveSanityFloor = 40.0f;
    public const float StarveMoraleDrainPerSec = 0.32f;
    public const float StarveMoraleFloor = 42.0f;

    // Personal ration burn (~3.8 min autonomy on normal march; +35% in winter)
    public const float BaseRationDrainPerSec = 0.44f;
    public const float GarrisonGrainPerSoldierPerSec = 0.030f;

    public readonly record struct SupplyLink(Vector2 From, Vector2 To, int Faction, int VillageId, int FortressId);

    public readonly List<SupplyLink> SupplyLinks = new();
    public int PlayerBaggageSquadId { get; private set; } = -1;
    public int TotalConvoysDispatched { get; private set; }
    public int TotalConvoysDelivered { get; private set; }
    public int TotalConvoysRaidedByPlayer { get; private set; }
    public int TotalPlayerConvoysRaided { get; private set; }

    public event Action<Vector2, float> GrainSeized;

    private float _accum;
    private float _linkAccum;
    private float _lastBaggageRaidAt = -100.0f;
    private const float StepIntervalSec = 0.50f;

    public void Reset()
    {
        SupplyLinks.Clear();
        PlayerBaggageSquadId = -1;
        TotalConvoysDispatched = 0;
        TotalConvoysDelivered = 0;
        TotalConvoysRaidedByPlayer = 0;
        TotalPlayerConvoysRaided = 0;
        _accum = 0.0f;
        _linkAccum = 0.0f;
        _lastBaggageRaidAt = -100.0f;
    }

    public static float GetStaminaCap(Squad sq)
    {
        if (sq == null || sq.IsBaggageTrain || sq.IsGrainConvoy || sq.IsDeserter || sq.IsCourier)
            return 100.0f;
        if (sq.Rations <= 0.05f) return EmptyRationsStaminaCap;
        if (sq.Rations <= LowRationsThreshold) return LowRationsStaminaCap;
        return 100.0f;
    }

    public static float GetSeasonGrainMultiplier(BattleWorld world)
    {
        if (world?.EnvClock == null) return 1.0f;
        return world.EnvClock.GetSeasonIndex() switch
        {
            (int)WorldClock.Season.Autumn => 1.80f, // 秋收翻倍
            (int)WorldClock.Season.Winter => 0.0f,  // 寒冬停产（吃秋粮储备）
            _ => 1.0f,
        };
    }

    public Squad GetPlayerBaggageTrain(BattleWorld world)
    {
        if (world == null || PlayerBaggageSquadId < 0) return null;
        var sq = world.GetSquad(PlayerBaggageSquadId);
        if (sq != null && sq.IsBaggageTrain && world.GetSquadAliveCount(sq.Id) > 0) return sq;
        PlayerBaggageSquadId = -1;
        return null;
    }

    public float GetPlayerTotalGrain(BattleWorld world)
    {
        if (world == null) return 0.0f;
        float total = 0.0f;
        var bag = GetPlayerBaggageTrain(world);
        if (bag != null) total += bag.CarriedGrain;
        if (world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
                if (f.OwnerFaction == FactionDefs.Player) total += f.GrainStock;
        }
        return total;
    }

    /// <summary>
    /// Spawns the player's starting physical Baggage Train (随军辎重粮车) right behind the army.
    /// </summary>
    public Squad SpawnPlayerBaggageTrain(BattleWorld world, Vector2 pos, float facing, float initialGrain = 320.0f)
    {
        if (world == null) return null;
        var existing = GetPlayerBaggageTrain(world);
        if (existing != null) return existing;

        var sq = world.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 5, pos, facing, 3, 1.5f, 1.5f);
        if (sq == null) return null;

        sq.IsBaggageTrain = true;
        sq.MaxCarriedGrain = ComputeBaggageCapacity(world);
        sq.CarriedGrain = MathF.Min(sq.MaxCarriedGrain, initialGrain);
        sq.Rations = 100.0f;
        PlayerBaggageSquadId = sq.Id;

        var k = world.Kernel;
        var cartScale = new Vector4(0.45f, 1.0f, 1.0f, 0.76f); // Slow, light escort — must be protected!
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0) k.SetTimedScale(k.HandlesArr[sid], "baggage_cart", cartScale, 1e9);

        return sq;
    }

    public static float ComputeBaggageCapacity(BattleWorld world)
    {
        int followers = world?.Reputation?.CampFollowers ?? 0;
        return 380.0f + followers * 14.0f;
    }

    public void DeliverGrainToPlayer(BattleWorld world, Vector2 atPos, float amount)
    {
        if (world == null || amount <= 0.0f) return;
        float rem = amount;

        // 1. Top up nearby player squads' personal rations immediately
        foreach (var sq in world.Squads)
        {
            if (rem <= 0.1f) break;
            if (sq.Faction != FactionDefs.Player || sq.IsBaggageTrain || sq.IsGrainConvoy || sq.IsDeserter || sq.IsCourier) continue;
            if (world.GetSquadAliveCount(sq.Id) <= 0) continue;
            if (world.GetSquadCentroid(sq.Id).DistanceSquaredTo(atPos) > 42.0f * 42.0f) continue;
            float need = MathF.Max(0.0f, 100.0f - sq.Rations) * 0.45f;
            float give = MathF.Min(rem, need);
            if (give > 0.05f)
            {
                sq.Rations = MathF.Min(100.0f, sq.Rations + give / 0.45f);
                rem -= give;
            }
        }

        // 2. Store remainder in Player's Baggage Train
        var bag = GetPlayerBaggageTrain(world);
        if (bag != null && rem > 0.1f)
        {
            bag.MaxCarriedGrain = ComputeBaggageCapacity(world);
            float space = MathF.Max(0.0f, bag.MaxCarriedGrain - bag.CarriedGrain);
            float add = MathF.Min(rem, space);
            bag.CarriedGrain += add;
            rem -= add;
        }

        // 3. Overflow goes into nearest player fortress/camp
        if (rem > 0.1f && world.Fortresses != null)
        {
            FortressSystem.Fortress bestF = null;
            float bestSq = float.PositiveInfinity;
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (f.OwnerFaction != FactionDefs.Player) continue;
                float dSq = f.Center.DistanceSquaredTo(atPos);
                if (dSq < bestSq) { bestSq = dSq; bestF = f; }
            }
            if (bestF != null)
                bestF.GrainStock = MathF.Min(bestF.MaxGrain, bestF.GrainStock + rem);
        }
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null || dt <= 0.0f || world.IsSandboxMode) return;
        _accum += dt;
        if (_accum < StepIntervalSec) return;
        float stepDt = _accum;
        _accum = 0.0f;

        _linkAccum += stepDt;
        if (_linkAccum >= 2.0f || SupplyLinks.Count == 0)
        {
            _linkAccum = 0.0f;
            RefreshSupplyLinks(world);
        }

        float now = world.SimTime;
        StepProductionAndUpkeep(world, stepDt, now);
        StepBaggageTrainAndSquadRations(world, stepDt, now);
        StepActiveConvoys(world, now);
        StepAutoConvoyDispatch(world, now);
    }

    public void RefreshSupplyLinks(BattleWorld world)
    {
        SupplyLinks.Clear();
        if (world?.Villages == null || world.Fortresses == null) return;
        float maxSq = SupplyLinkRadiusM * SupplyLinkRadiusM;

        foreach (var v in world.Villages.Villages)
        {
            if (v.State == VillageState.Razed || v.State == VillageState.Plundered || v.Kind != VillageKind.Grain)
            {
                v.AffiliatedFortressId = -1;
                continue;
            }

            float effOp = world.Villages.EffectiveOpinion(world, v);
            FortressSystem.Fortress bestF = null;
            float bestSq = maxSq;
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (f.IsCamp && f.OwnerFaction != FactionDefs.Player) continue;
                // If player has strong village goodwill (>= 35) or explicit alignment, village won't feed a hostile fortress!
                if (f.OwnerFaction != FactionDefs.Player && (effOp >= 35.0f || v.AlignedFaction == FactionDefs.Player))
                    continue;
                if (f.OwnerFaction == FactionDefs.Player && effOp < -10.0f)
                    continue;
                float dSq = f.Center.DistanceSquaredTo(v.Center);
                if (dSq <= bestSq) { bestSq = dSq; bestF = f; }
            }

            if (bestF != null)
            {
                v.AffiliatedFortressId = bestF.Id;
                v.AlignedFaction = bestF.OwnerFaction;
                SupplyLinks.Add(new SupplyLink(v.Center, bestF.Center, bestF.OwnerFaction, v.Id, bestF.Id));
            }
            else
            {
                v.AffiliatedFortressId = -1;
                if (effOp >= 15.0f) v.AlignedFaction = FactionDefs.Player;
            }
        }
    }

    private void StepProductionAndUpkeep(BattleWorld world, float stepDt, float now)
    {
        float seasonMult = GetSeasonGrainMultiplier(world);
        bool winter = world.EnvClock != null && world.EnvClock.GetSeasonIndex() == (int)WorldClock.Season.Winter;

        // 1. Villages produce grain (Autumn 1.8x, Winter 0x)
        if (world.Villages != null)
        {
            foreach (var v in world.Villages.Villages)
            {
                if (v.State != VillageState.Peaceful) continue;
                float popScale = Math.Clamp(v.Population / 40.0f, 0.45f, 1.4f);
                v.GrainStock = MathF.Min(v.MaxGrain, v.GrainStock + v.GrainProdPerSec * popScale * seasonMult * stepDt);
            }
        }

        // 2. Fortresses produce slow internal grain (< garrison upkeep!) & feed their garrison
        if (world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                int garrisonAlive = CountFortressGarrison(world, f);
                float upkeep = garrisonAlive * GarrisonGrainPerSoldierPerSec * (winter ? 1.30f : 1.0f);
                f.GrainUpkeepPerSec = upkeep;

                float prod = f.GrainProdPerSec * seasonMult;
                f.GrainStock = Math.Clamp(f.GrainStock + (prod - upkeep) * stepDt, 0.0f, f.MaxGrain);

                // Feed garrison squads from fortress granary if stock > 0; otherwise garrison gradually feels starvation
                if (f.IsCamp || garrisonAlive <= 0) continue;
                bool starving = f.GrainStock <= 0.1f;
                bool low = f.GrainRatio < 0.20f;
                foreach (int sqId in f.GarrisonSquadIds)
                {
                    var sq = world.GetSquad(sqId);
                    if (sq == null || world.GetSquadAliveCount(sq.Id) <= 0) continue;
                    if (!starving)
                        sq.Rations = MathF.Min(100.0f, sq.Rations + (low ? 4.0f : 14.0f) * stepDt);
                    else
                        sq.Rations = MathF.Max(0.0f, sq.Rations - 2.6f * stepDt);
                }

                // Desperate Siege Starvation reaction: Reckless castle commander opens gate & sallies out when granary hits 0!
                if (starving && !f.StarvationSallyTriggered && f.OwnerFaction != FactionDefs.Player && !f.Captured)
                {
                    f.StarvationSallyTriggered = true;
                    TriggerFortressStarvationReaction(world, f);
                }
            }
        }
    }

    private void TriggerFortressStarvationReaction(BattleWorld world, FortressSystem.Fortress fort)
    {
        var gen = world.Generals.GetNearestGeneralForFaction(fort.OwnerFaction, fort.Center, 42.0f);
        var trait = gen?.Trait ?? GeneralSystem.GeneralTrait.Balanced;

        if (trait == GeneralSystem.GeneralTrait.Reckless)
        {
            FortressSystem.WallSegment gateSeg = null;
            foreach (int segId in fort.WallSegmentIds)
            {
                var seg = world.Fortresses.WallSegments[segId];
                if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached) { gateSeg = seg; break; }
            }
            if (gateSeg != null)
            {
                world.Fortresses.SetGateOpen(world, gateSeg, true, holdSec: 18.0f);
                world.EnsureNavGridReady();
            }
            var target = world.GetPlayerArmyCenter();
            foreach (int sqId in fort.GarrisonSquadIds)
            {
                var sq = world.GetSquad(sqId);
                if (sq == null || !sq.SimActive || sq.UnitType == UnitDefs.Archer || world.GetSquadAliveCount(sq.Id) <= 0) continue;
                world.IssueSquadMoveOrder(sq.Id, target, (target - sq.AnchorPos).Angle(), forceMarch: true);
            }
            world.PostTacticalNotice($"【{fort.DisplayName}】城内粮尽！悍勇守将不甘坐毙，已大开城门率部拼死突围！");
        }
        else
        {
            var k = world.Kernel;
            foreach (int sqId in fort.GarrisonSquadIds)
            {
                var sq = world.GetSquad(sqId);
                if (sq == null) continue;
                foreach (int sid in sq.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    k.SanityArr[sid] = MathF.Max(StarveSanityFloor, k.SanityArr[sid] - 14.0f);
                    if (world.MoraleEnabled)
                        k.MoraleArr[sid] = MathF.Max(28.0f, k.MoraleArr[sid] - 18.0f);
                }
            }
            world.PostTacticalNotice($"【{fort.DisplayName}】断粮绝援！守军饥疲交加、士气大跌，正宜一鼓作气破城或劝降！");
        }
    }

    private void StepBaggageTrainAndSquadRations(BattleWorld world, float stepDt, float now)
    {
        var bag = GetPlayerBaggageTrain(world);
        Vector2 bagPos = Vector2.Inf;
        if (bag != null)
        {
            bag.MaxCarriedGrain = ComputeBaggageCapacity(world);
            bagPos = world.GetSquadCentroid(bag.Id);

            // Refill Baggage Train from nearby Friendly Fortress or Peaceful Friendly Grain Village!
            if (bag.CarriedGrain < bag.MaxCarriedGrain - 1.0f)
            {
                var f = world.Fortresses?.IsPointInFriendlySupply(bagPos, FactionDefs.Player);
                if (f != null && f.GrainStock > 1.0f)
                {
                    float xfer = MathF.Min(f.GrainStock, MathF.Min(bag.MaxCarriedGrain - bag.CarriedGrain, 24.0f * stepDt));
                    f.GrainStock -= xfer;
                    bag.CarriedGrain += xfer;
                }
                var v = world.Villages?.GetFriendlyRestVillageNear(world, bagPos, VillageRefillRadiusM);
                if (v != null && v.Kind == VillageKind.Grain && v.GrainStock > 35.0f && bag.CarriedGrain < bag.MaxCarriedGrain)
                {
                    float xfer = MathF.Min(v.GrainStock - 30.0f, MathF.Min(bag.MaxCarriedGrain - bag.CarriedGrain, 16.0f * stepDt));
                    if (xfer > 0.0f) { v.GrainStock -= xfer; bag.CarriedGrain += xfer; }
                }
            }

            // Check if unguarded Baggage Train is raided by hostiles!
            if (bag.CarriedGrain > 10.0f && (now - _lastBaggageRaidAt) >= 12.0f)
            {
                bool guarded = false;
                foreach (var ally in world.Squads)
                {
                    if (ally.Id == bag.Id || ally.Faction != FactionDefs.Player || ally.IsDeserter || ally.IsGrainConvoy || ally.IsCourier) continue;
                    if (world.GetSquadAliveCount(ally.Id) >= 4 && world.GetSquadCentroid(ally.Id).DistanceSquaredTo(bagPos) <= 18.0f * 18.0f)
                    { guarded = true; break; }
                }
                if (!guarded)
                {
                    foreach (var foe in world.Squads)
                    {
                        if (!foe.SimActive || !world.Diplomacy.IsHostile(FactionDefs.Player, foe.Faction) || world.GetSquadAliveCount(foe.Id) < 3) continue;
                        if (world.GetSquadCentroid(foe.Id).DistanceSquaredTo(bagPos) <= 11.0f * 11.0f)
                        {
                            _lastBaggageRaidAt = now;
                            float lost = MathF.Round(bag.CarriedGrain * 0.35f);
                            bag.CarriedGrain = MathF.Max(0.0f, bag.CarriedGrain - lost);
                            world.Couriers?.EmitDangerAlert(world, bagPos, "辎重粮车遇袭");
                            world.PostTacticalNotice($"紧急告警！随军辎重粮车无人护卫遭敌劫烧，损失粮草 {lost:F0} 担！");
                            break;
                        }
                    }
                }
            }
        }

        bool winter = world.EnvClock != null && world.EnvClock.GetSeasonIndex() == (int)WorldClock.Season.Winter;
        float winterMult = winter ? 1.35f : 1.0f;
        var k = world.Kernel;

        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.IsBaggageTrain || sq.IsGrainConvoy || sq.IsDeserter || sq.IsCourier) continue;
            if (FactionDefs.IsNonCombatant(sq.Faction)) continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            if (alive <= 0) continue;

            // Player squads ALWAYS consume real rations first, then refill from Baggage Train / Friendly Fortress / Friendly Village!
            if (sq.Faction == FactionDefs.Player)
            {
                float postureMult = (sq.IsSleeping || sq.OrderKind == OrderKind.Rest) ? 0.65f
                    : (sq.Sprint ? 1.35f : (sq.ForceMarch ? 1.15f : 1.0f));
                float burn = BaseRationDrainPerSec * postureMult * winterMult * stepDt;
                sq.Rations = MathF.Max(0.0f, sq.Rations - burn);

                var pos = world.GetSquadCentroid(sq.Id);
                bool refilled = false;

                if (bag != null && bag.CarriedGrain > 0.05f && pos.DistanceSquaredTo(bagPos) <= BaggageRefillRadiusM * BaggageRefillRadiusM)
                {
                    float need = 100.0f - sq.Rations;
                    if (need > 0.01f)
                    {
                        float gain = MathF.Min(need, 22.0f * stepDt);
                        float grainCost = gain * MathF.Max(0.18f, alive * 0.018f);
                        float actualCost = MathF.Min(bag.CarriedGrain, grainCost);
                        if (grainCost > 0.0001f && actualCost > 0.0f)
                        {
                            bag.CarriedGrain = MathF.Max(0.0f, bag.CarriedGrain - actualCost);
                            sq.Rations = MathF.Min(100.0f, sq.Rations + gain * (actualCost / grainCost));
                            refilled = true;
                        }
                    }
                }

                if (!refilled && world.Fortresses != null)
                {
                    var ff = world.Fortresses.IsPointInFriendlySupply(pos, FactionDefs.Player);
                    if (ff != null && ff.GrainStock > 0.1f)
                    {
                        float need = 100.0f - sq.Rations;
                        float gain = MathF.Min(need, 20.0f * stepDt);
                        if (gain > 0.01f)
                        {
                            float grainCost = gain * MathF.Max(0.16f, alive * 0.016f);
                            float actualCost = MathF.Min(ff.GrainStock, grainCost);
                            if (grainCost > 0.0001f && actualCost > 0.0f)
                            {
                                ff.GrainStock = MathF.Max(0.0f, ff.GrainStock - actualCost);
                                sq.Rations = MathF.Min(100.0f, sq.Rations + gain * (actualCost / grainCost));
                                refilled = true;
                            }
                        }
                    }
                }

                if (!refilled && world.Villages != null)
                {
                    var fv = world.Villages.GetFriendlyRestVillageNear(world, pos, VillageRefillRadiusM);
                    if (fv != null && fv.GrainStock > 20.0f)
                    {
                        float need = 100.0f - sq.Rations;
                        float gain = MathF.Min(need, 14.0f * stepDt);
                        if (gain > 0.01f)
                        {
                            float grainCost = gain * MathF.Max(0.15f, alive * 0.014f);
                            float actualCost = MathF.Min(fv.GrainStock - 15.0f, grainCost);
                            if (grainCost > 0.0001f && actualCost > 0.0f)
                            {
                                fv.GrainStock = MathF.Max(15.0f, fv.GrainStock - actualCost);
                                sq.Rations = MathF.Min(100.0f, sq.Rations + gain * (actualCost / grainCost));
                            }
                        }
                    }
                }
            }

            // Gentle, escapable starvation effects (zero HP loss, safe SAN/Morale floors!)
            if (sq.Rations <= 0.05f)
            {
                float sanDelta = StarveSanityDrainPerSec * stepDt;
                float morDelta = StarveMoraleDrainPerSec * stepDt;
                foreach (int sid in sq.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    if (k.SanityArr[sid] > StarveSanityFloor)
                        k.SanityArr[sid] = MathF.Max(StarveSanityFloor, k.SanityArr[sid] - sanDelta);
                    if (world.MoraleEnabled && k.MoraleArr[sid] > StarveMoraleFloor)
                        k.MoraleArr[sid] = MathF.Max(StarveMoraleFloor, k.MoraleArr[sid] - morDelta);
                }
            }
        }
    }

    private void StepAutoConvoyDispatch(BattleWorld world, float now)
    {
        int activeConvoys = 0;
        foreach (var sq in world.Squads)
            if (sq.IsGrainConvoy && world.GetSquadAliveCount(sq.Id) > 0) activeConvoys++;
        if (activeConvoys >= MaxActiveConvoys) return;

        // 1. Grain Villages automatically dispatch physical convoys to their affiliated Fortress (or Player Baggage Train!)
        if (world.Villages != null)
        {
            var bag = GetPlayerBaggageTrain(world);
            Vector2 bagPos = bag != null ? world.GetSquadCentroid(bag.Id) : Vector2.Inf;

            foreach (var v in world.Villages.Villages)
            {
                if (activeConvoys >= MaxActiveConvoys) break;
                if (v.State != VillageState.Peaceful || v.Kind != VillageKind.Grain) continue;
                if (v.GrainStock < VillageConvoyMinGrain || (now - v.LastConvoySentAt) < ConvoyDispatchCooldownSec) continue;

                // Option A: Supply affiliated fortress if it needs grain (< 86% full)
                if (v.AffiliatedFortressId >= 0)
                {
                    var fort = world.Fortresses?.GetFortress(v.AffiliatedFortressId);
                    if (fort != null && !fort.Captured && fort.GrainRatio < 0.86f)
                    {
                        float load = MathF.Min(ConvoyLoadGrain, v.GrainStock - 40.0f);
                        if (load >= 40.0f && TrySpawnGrainConvoy(world, fort.OwnerFaction, v.Center, fort.Center, load, v.Id, fort.Id, targetBaggage: false) != null)
                        {
                            v.GrainStock -= load;
                            v.LastConvoySentAt = now;
                            activeConvoys++;
                            continue;
                        }
                    }
                }

                // Option B: Friendly Grain Village auto-dispatches directly to Player's Baggage Train if < 78% full!
                if (bag != null && bag.CarriedGrain < bag.MaxCarriedGrain * 0.78f && v.AlignedFaction == FactionDefs.Player)
                {
                    float dist = v.Center.DistanceTo(bagPos);
                    if (dist >= 28.0f && dist <= 320.0f)
                    {
                        float load = MathF.Min(ConvoyLoadGrain, v.GrainStock - 40.0f);
                        if (load >= 40.0f && TrySpawnGrainConvoy(world, FactionDefs.Player, v.Center, bagPos, load, v.Id, -1, targetBaggage: true) != null)
                        {
                            v.GrainStock -= load;
                            v.LastConvoySentAt = now;
                            activeConvoys++;
                        }
                    }
                }
            }
        }

        // 2. Player Fortresses with AutoSendConvoys ON automatically dispatch grain convoys to Player Baggage Train!
        var playerBag = GetPlayerBaggageTrain(world);
        if (playerBag != null && playerBag.CarriedGrain < playerBag.MaxCarriedGrain * 0.75f && world.Fortresses != null && activeConvoys < MaxActiveConvoys)
        {
            var bagPos = world.GetSquadCentroid(playerBag.Id);
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (activeConvoys >= MaxActiveConvoys) break;
                if (f.OwnerFaction != FactionDefs.Player || !f.AutoSendConvoys) continue;
                if (f.GrainStock < FortressConvoyMinGrain || (now - f.LastConvoySentAt) < ConvoyDispatchCooldownSec) continue;
                float dist = f.Center.DistanceTo(bagPos);
                if (dist < 38.0f || dist > 340.0f) continue;

                float load = MathF.Min(ConvoyLoadGrain, f.GrainStock - 80.0f);
                if (load >= 45.0f && TrySpawnGrainConvoy(world, FactionDefs.Player, f.KeepPos, bagPos, load, f.Id, -1, targetBaggage: true) != null)
                {
                    f.GrainStock -= load;
                    f.LastConvoySentAt = now;
                    activeConvoys++;
                }
            }
        }
    }

    public Squad TrySpawnGrainConvoy(BattleWorld world, int faction, Vector2 origin, Vector2 goal, float grainLoad,
        int sourceId, int targetFortId, bool targetBaggage)
    {
        if (world == null || grainLoad <= 1.0f) return null;
        if (world.IsInfiniteWorld && !world.NavGrid.IsPointInsideWindow(origin, 6.0f)) return null;

        var spawnPos = origin + (goal - origin).Normalized() * 5.5f;
        if (!world.IsPointTraversable(spawnPos, faction)) spawnPos = origin;
        if (!world.IsPointTraversable(spawnPos, faction)) return null;

        float face = (goal - spawnPos).Angle();
        var sq = world.SpawnSquad(faction, UnitDefs.Infantry, 5, spawnPos, face, 3, 1.5f, 1.5f);
        if (sq == null) return null;

        sq.IsGrainConvoy = true;
        sq.CarriedGrain = grainLoad;
        sq.MaxCarriedGrain = grainLoad;
        sq.ConvoySourceId = sourceId;
        sq.ConvoyTargetFortId = targetFortId;
        sq.ConvoyTargetIsBaggage = targetBaggage;
        sq.ConvoyGoalPos = goal;
        sq.SimActive = true;

        var k = world.Kernel;
        var convoyScale = new Vector4(0.65f, 1.0f, 1.0f, 0.78f);
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0) k.SetTimedScale(k.HandlesArr[sid], "grain_convoy", convoyScale, 1e9);

        var stepGoal = ClampGoalToNav(world, goal);
        world.IssueSquadMoveOrder(sq.Id, stepGoal, (stepGoal - spawnPos).Angle(), forceMarch: false, append: false, rallyMode: false);
        TotalConvoysDispatched++;
        return sq;
    }

    private void StepActiveConvoys(BattleWorld world, float now)
    {
        var bag = GetPlayerBaggageTrain(world);
        Vector2 bagPos = bag != null ? world.GetSquadCentroid(bag.Id) : Vector2.Inf;

        var snapshot = new List<Squad>(world.Squads);
        foreach (var sq in snapshot)
        {
            if (!sq.IsGrainConvoy) continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            var pos = alive > 0 ? world.GetSquadCentroid(sq.Id) : sq.AnchorPos;

            // 1. Check interception / raid capture by hostile troops!
            int hostileFaction = -1;
            int hostileCount = 0;
            foreach (var other in world.Squads)
            {
                if (other.Id == sq.Id || !other.SimActive || other.IsDeserter || other.IsGrainConvoy || other.IsBaggageTrain) continue;
                if (!world.Diplomacy.IsHostile(sq.Faction, other.Faction)) continue;
                int oc = world.GetSquadAliveCount(other.Id);
                if (oc <= 0) continue;
                if (world.GetSquadCentroid(other.Id).DistanceSquaredTo(pos) <= ConvoyInterceptRadiusM * ConvoyInterceptRadiusM)
                {
                    hostileCount += oc;
                    if (other.Faction == FactionDefs.Player || hostileFaction < 0)
                        hostileFaction = other.Faction;
                }
            }

            if (alive <= 0 || (hostileCount > 0 && (hostileCount >= Math.Max(4, (int)MathF.Ceiling(alive * 1.25f)) || alive <= 2)))
            {
                if (hostileFaction == FactionDefs.Player && sq.Faction != FactionDefs.Player && sq.CarriedGrain > 1.0f)
                {
                    float seized = sq.CarriedGrain;
                    TotalConvoysRaidedByPlayer++;
                    DeliverGrainToPlayer(world, pos, seized);
                    world.Reputation.AddRenown(2.0f);
                    GrainSeized?.Invoke(pos, seized);
                    world.PostTacticalNotice($"劫粮大捷！截获敌方运粮车，夺得粮草 {seized:F0} 担充入我军！（威望 +2）");
                }
                else if (sq.Faction == FactionDefs.Player && sq.CarriedGrain > 1.0f)
                {
                    TotalPlayerConvoysRaided++;
                    world.Couriers?.EmitDangerAlert(world, pos, "运粮车遭劫");
                    world.PostTacticalNotice($"告警！我军运粮队半路遭敌劫掠，损失粮草 {sq.CarriedGrain:F0} 担！");
                    world.Villages?.IntelPings.Add(new VillageSystem.IntelPing
                    {
                        Pos = pos,
                        Faction = hostileFaction >= 0 ? hostileFaction : FactionDefs.Bandit,
                        Label = "劫!",
                        ExpiresAt = now + 24.0f,
                    });
                }
                RetireConvoySquad(world, sq);
                continue;
            }

            // 2. Update moving destination (Player Baggage Train moves!) & check delivery arrival
            Vector2 dest = sq.ConvoyGoalPos;
            if (sq.ConvoyTargetIsBaggage && bag != null)
            {
                dest = bagPos;
                sq.ConvoyGoalPos = dest;
            }
            else if (sq.ConvoyTargetFortId >= 0)
            {
                var fort = world.Fortresses?.GetFortress(sq.ConvoyTargetFortId);
                if (fort == null || fort.OwnerFaction != sq.Faction)
                {
                    RetireConvoySquad(world, sq);
                    continue;
                }
                dest = fort.KeepPos;
                // Open fortress gate cleanly when its own grain convoy arrives outside!
                if (pos.DistanceSquaredTo(fort.Center) <= (fort.OuterHalfSize.Length() + 14.0f) * (fort.OuterHalfSize.Length() + 14.0f))
                {
                    foreach (int segId in fort.WallSegmentIds)
                    {
                        var seg = world.Fortresses.WallSegments[segId];
                        if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached && !seg.IsGateOpen)
                        {
                            if (world.Fortresses.SetGateOpen(world, seg, true, holdSec: 6.0f))
                                world.EnsureNavGridReady();
                            break;
                        }
                    }
                }
            }

            if (dest.IsFinite() && pos.DistanceTo(dest) <= ConvoyDeliverRadiusM)
            {
                TotalConvoysDelivered++;
                if (sq.ConvoyTargetIsBaggage && sq.Faction == FactionDefs.Player)
                {
                    DeliverGrainToPlayer(world, dest, sq.CarriedGrain);
                    world.PostTacticalNotice($"运粮队平安抵达！随军辎重补充粮草 +{sq.CarriedGrain:F0} 担。");
                }
                else if (sq.ConvoyTargetFortId >= 0)
                {
                    var fort = world.Fortresses?.GetFortress(sq.ConvoyTargetFortId);
                    if (fort != null)
                    {
                        fort.GrainStock = MathF.Min(fort.MaxGrain, fort.GrainStock + sq.CarriedGrain);
                        if (fort.GrainRatio > 0.25f) fort.StarvationSallyTriggered = false;
                    }
                }
                RetireConvoySquad(world, sq);
                continue;
            }

            // 3. Keep marching toward destination
            if (dest.IsFinite() && (sq.TargetPos.DistanceSquaredTo(dest) > 144.0f || (!sq.HasLongGoal && sq.PathIndex >= sq.PathWaypoints.Length)))
            {
                var stepGoal = ClampGoalToNav(world, dest);
                world.IssueSquadMoveOrder(sq.Id, stepGoal, (stepGoal - pos).Angle(), forceMarch: false, append: false, rallyMode: false);
            }
        }
    }

    private static int CountFortressGarrison(BattleWorld world, FortressSystem.Fortress fort)
    {
        if (fort.GarrisonVirtualized && fort.VirtualGarrison != null)
        {
            int tot = 0;
            if (fort.VirtualGarrison.TryGetValue("infantry", out var vi)) tot += (int)vi;
            if (fort.VirtualGarrison.TryGetValue("archer", out var va)) tot += (int)va;
            if (fort.VirtualGarrison.TryGetValue("cavalry", out var vc)) tot += (int)vc;
            return tot;
        }
        int sum = 0;
        foreach (int sqId in fort.GarrisonSquadIds)
            sum += world.GetSquadAliveCount(sqId);
        return sum;
    }

    private static void RetireConvoySquad(BattleWorld world, Squad sq)
    {
        var k = world.Kernel;
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0) k.KillSoldier(k.HandlesArr[sid]);
        world.RemoveSquad(sq);
        world.RefreshPopulation();
        world.MarkDeathDirty();
    }

    private static Vector2 ClampGoalToNav(BattleWorld world, Vector2 goal)
    {
        if (world.IsInfiniteWorld)
        {
            if (world.NavGrid.IsPointInsideWindow(goal, 8.0f)) return goal;
            var rect = world.NavGrid.GetWindowRect().Grow(-10.0f);
            return new Vector2(Math.Clamp(goal.X, rect.Position.X, rect.End.X), Math.Clamp(goal.Y, rect.Position.Y, rect.End.Y));
        }
        return goal;
    }
}
