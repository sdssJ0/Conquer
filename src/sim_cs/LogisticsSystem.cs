using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Unified logistics, economy, recruitment, reinforcement, repair, and dual-layer healing system.
/// Operates directly on SimKernel SoA arrays.
/// Ported from src/sim/logistics_system.gd.
/// </summary>
public sealed class LogisticsSystem
{
    public readonly record struct ActionResult(
        bool Ok,
        string Reason,
        float CoinCost = 0f,
        float ManpowerCost = 0f,
        int Count = 0,
        float Duration = 0f,
        int DeficitCount = 0);

    private readonly Dictionary<int, float> _factionCoin = new();
    private int _healTickAccum;

    public LogisticsSystem() => Reset();

    public void Reset()
    {
        _factionCoin.Clear();
        _factionCoin[0] = LogisticsDefs.InitialCoin;
        _healTickAccum = 0;
    }

    public float GetCoin(int faction = 0) => _factionCoin.GetValueOrDefault(faction, 0.0f);
    public void SetCoin(int faction, float amount) => _factionCoin[faction] = MathF.Max(0.0f, amount);
    public void AddCoin(int faction, float delta) => _factionCoin[faction] = MathF.Max(0.0f, GetCoin(faction) + delta);

    public bool TrySpendCoin(int faction, float amount)
    {
        if (amount <= 0.0f) return true;
        float cur = GetCoin(faction);
        if (cur + 0.001f < amount) return false;
        _factionCoin[faction] = MathF.Max(0.0f, cur - amount);
        return true;
    }

    public int GetArmyCap(BattleWorld world, int faction = 0)
    {
        int cap = LogisticsDefs.BaseArmyCap;
        if (faction == 0 && world?.Reputation != null)
            cap += world.Reputation.ExtraArmyCap;
        if (world?.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
                if (f.OwnerFaction == faction) cap += LogisticsDefs.GetCapBonusForTier(f.Tier);
        }
        return Math.Min(LogisticsDefs.MaxArmyCap, cap);
    }

    public int GetAliveCount(BattleWorld world, int faction = 0) =>
        world == null ? 0 : (faction == 0 ? world.BlueAlive : world.RedAlive);

    public int GetQueuedSoldierCount(BattleWorld world, int faction = 0)
    {
        if (world?.Fortresses == null) return 0;
        int queued = 0;
        foreach (var f in world.Fortresses.Fortresses)
        {
            if (f.OwnerFaction != faction) continue;
            foreach (var task in f.TaskQueue)
                if (task.Kind == LogisticsDefs.TaskRaiseSquad) queued += task.Count;
        }
        return queued;
    }

    public float GetTotalCoinIncome(BattleWorld world, int faction = 0)
    {
        float total = (faction == 0 && world?.Reputation != null) ? world.Reputation.PassiveSupplyIncomeBonus : 0.0f;
        if (world?.Fortresses == null) return total;
        foreach (var f in world.Fortresses.Fortresses)
            if (f.OwnerFaction == faction) total += f.CoinIncome;
        return total;
    }

    public void OnFortressCaptured(BattleWorld world, FortressSystem.Fortress fortress, int newOwner)
    {
        if (fortress == null) return;
        fortress.TaskQueue.Clear();
        fortress.Manpower = MathF.Max(fortress.Manpower, fortress.MaxManpower * 0.50f);
        if (newOwner == 0 && !fortress.BountyClaimed)
        {
            AddCoin(0, LogisticsDefs.GetCaptureBounty(fortress.Tier));
            fortress.BountyClaimed = true;
        }
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null) return;
        if (world.Reputation != null && world.Reputation.PassiveSupplyIncomeBonus > 0.0f)
            AddCoin(0, world.Reputation.PassiveSupplyIncomeBonus * dt);
        if (world.Fortresses != null && world.Fortresses.Fortresses.Count > 0)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (f.OwnerFaction == 0)
                    _factionCoin[0] = GetCoin(0) + f.CoinIncome * dt;
                if (f.Manpower < f.MaxManpower)
                    f.Manpower = MathF.Min(f.MaxManpower, f.Manpower + f.ManpowerRegen * dt);
                if (f.TaskQueue.Count > 0)
                {
                    var head = f.TaskQueue[0];
                    head.RemainingTime -= dt;
                    if (head.RemainingTime <= 0.0f)
                    {
                        f.TaskQueue.RemoveAt(0);
                        CompleteFortressTask(world, f, head);
                    }
                }
            }
        }
        _healTickAccum++;
        if (_healTickAccum >= LogisticsDefs.HealTickInterval)
        {
            float healDt = dt * _healTickAccum;
            _healTickAccum = 0;
            StepDualLayerHealing(world, healDt);
        }
    }

    private static void StepDualLayerHealing(BattleWorld world, float healDt)
    {
        var k = world.Kernel;
        int n = k.SoldierSlots;
        float simTime = world.SimTime;
        var fsys = world.Fortresses;
        bool hasForts = fsys != null && fsys.Fortresses.Count > 0;
        const float fieldSpdSq = LogisticsDefs.FieldHealSpeedMax * LogisticsDefs.FieldHealSpeedMax;

        for (int i = 0; i < n; i++)
        {
            if (k.AliveArr[i] == 0) continue;
            float maxHp = k.GetSoldierMaxHp(i);
            if (k.HpArr[i] >= maxHp && k.StaminaArr[i] >= 100.0f) continue;
            if (simTime - k.LastCombatTimeArr[i] < LogisticsDefs.OutOfCombatDelay) continue;

            var pos = new Vector2(k.PosXArr[i], k.PosYArr[i]);
            byte fac = k.FactionArr[i];
            var supplyFort = hasForts ? fsys.IsPointInFriendlySupply(pos, fac) : null;
            if (supplyFort != null)
            {
                bool contested = supplyFort.CapturingFaction != -1 && supplyFort.CapturingFaction != fac && supplyFort.CaptureProgress > 0.01f;
                if (!contested)
                {
                    float maxGHp = maxHp * LogisticsDefs.GarrisonHealMaxRatio;
                    if (k.HpArr[i] < maxGHp)
                        k.HpArr[i] = MathF.Min(maxGHp, k.HpArr[i] + LogisticsDefs.GarrisonHealPerSec * supplyFort.HealMult * healDt);
                    if (k.StaminaArr[i] < 100.0f)
                        k.StaminaArr[i] = MathF.Min(100.0f, k.StaminaArr[i] + LogisticsDefs.GarrisonStaminaPerSec * healDt);
                    continue;
                }
            }

            float fieldCap = maxHp * LogisticsDefs.FieldHealMaxRatio;
            if (k.HpArr[i] >= fieldCap) continue;
            float vx = k.VelXArr[i], vy = k.VelYArr[i];
            if (vx * vx + vy * vy > fieldSpdSq || k.StateArr[i] == 2) continue;
            if (!k.HasEnemyNear(pos, LogisticsDefs.FieldEnemyClearRadius, fac))
                k.HpArr[i] = MathF.Min(fieldCap, k.HpArr[i] + LogisticsDefs.FieldHealPerSec * healDt);
        }
    }

    public ActionResult CanRaiseSquad(BattleWorld world, int fortressId, StringName unitType, int faction = 0)
    {
        var f = world?.Fortresses?.GetFortress(fortressId);
        if (f == null) return new(false, "城池不存在");
        if (f.OwnerFaction != faction) return new(false, "非己方控制城池");

        var udef = LogisticsDefs.GetUnitRecruitDef(unitType);
        float coinCost = LogisticsDefs.GetEffectiveUnitCoinCost(f.Archetype, unitType) * udef.RaiseCount;
        float mpCost = udef.Manpower * udef.RaiseCount;
        if (f.TaskQueue.Count >= LogisticsDefs.MaxTaskQueueSize)
            return new(false, $"队列已满 ({f.TaskQueue.Count}/{LogisticsDefs.MaxTaskQueueSize})", coinCost, mpCost, udef.RaiseCount, udef.RaiseTime);
        int cap = GetArmyCap(world, faction);
        int curTotal = GetAliveCount(world, faction) + GetQueuedSoldierCount(world, faction);
        if (curTotal + udef.RaiseCount > cap)
            return new(false, $"兵力已达上限 ({curTotal}+{udef.RaiseCount} > {cap})", coinCost, mpCost, udef.RaiseCount, udef.RaiseTime);
        if (GetCoin(faction) + 0.001f < coinCost)
            return new(false, $"军费不足 (需 {coinCost:0})", coinCost, mpCost, udef.RaiseCount, udef.RaiseTime);
        if (f.Manpower + 0.001f < mpCost)
            return new(false, $"本城兵源不足 (需 {mpCost:0})", coinCost, mpCost, udef.RaiseCount, udef.RaiseTime);
        return new(true, string.Empty, coinCost, mpCost, udef.RaiseCount, udef.RaiseTime);
    }

    public ActionResult QueueRaiseSquad(BattleWorld world, int fortressId, StringName unitType, int faction = 0)
    {
        var chk = CanRaiseSquad(world, fortressId, unitType, faction);
        if (!chk.Ok) return chk;
        var f = world.Fortresses.GetFortress(fortressId);
        AddCoin(faction, -chk.CoinCost);
        f.Manpower = MathF.Max(0.0f, f.Manpower - chk.ManpowerCost);
        f.TaskQueue.Add(new FortressSystem.FortressTask
        {
            Kind = LogisticsDefs.TaskRaiseSquad,
            UnitType = unitType,
            Count = chk.Count,
            CoinCost = chk.CoinCost,
            ManpowerCost = chk.ManpowerCost,
            TotalTime = chk.Duration,
            RemainingTime = chk.Duration,
        });
        return chk;
    }

    public ActionResult CanRepairFortress(BattleWorld world, int fortressId, int faction = 0)
    {
        var f = world?.Fortresses?.GetFortress(fortressId);
        if (f == null) return new(false, "城池不存在");
        if (f.OwnerFaction != faction) return new(false, "非己方控制城池");
        if (f.IsCamp) return new(false, "大营无城防可修缮");
        var status = world.Fortresses.GetRepairStatus(fortressId);
        if (!status.NeedsRepair) return new(false, "城防完好");
        foreach (var t in f.TaskQueue)
            if (t.Kind == LogisticsDefs.TaskRepairFortress) return new(false, "已在修缮队列中", status.CoinCost);
        if (f.TaskQueue.Count >= LogisticsDefs.MaxTaskQueueSize) return new(false, "队列已满", status.CoinCost);
        if (GetCoin(faction) + 0.001f < status.CoinCost) return new(false, $"军费不足 (需 {status.CoinCost:0})", status.CoinCost);
        return new(true, string.Empty, status.CoinCost, 0f, 0, LogisticsDefs.RepairTime);
    }

    public ActionResult QueueRepairFortress(BattleWorld world, int fortressId, int faction = 0)
    {
        var chk = CanRepairFortress(world, fortressId, faction);
        if (!chk.Ok) return chk;
        var f = world.Fortresses.GetFortress(fortressId);
        AddCoin(faction, -chk.CoinCost);
        f.TaskQueue.Add(new FortressSystem.FortressTask
        {
            Kind = LogisticsDefs.TaskRepairFortress,
            CoinCost = chk.CoinCost,
            TotalTime = LogisticsDefs.RepairTime,
            RemainingTime = LogisticsDefs.RepairTime,
        });
        return chk;
    }

    public ActionResult CancelLastTask(BattleWorld world, int fortressId, int faction = 0)
    {
        var f = world?.Fortresses?.GetFortress(fortressId);
        if (f == null || f.OwnerFaction != faction) return new(false, "无权操作该城池");
        if (f.TaskQueue.Count == 0) return new(false, "队列为空");
        var task = f.TaskQueue[^1];
        f.TaskQueue.RemoveAt(f.TaskQueue.Count - 1);
        if (task.CoinCost > 0.0f) AddCoin(faction, task.CoinCost);
        if (task.ManpowerCost > 0.0f) f.Manpower = MathF.Min(f.MaxManpower, f.Manpower + task.ManpowerCost);
        return new(true, string.Empty, task.CoinCost, task.ManpowerCost);
    }

    public ActionResult GetReinforceSummary(BattleWorld world, int fortressId, IReadOnlyList<int> preferredSquadIds = null, int faction = 0)
    {
        var f = world?.Fortresses?.GetFortress(fortressId);
        if (f == null || f.OwnerFaction != faction) return new(false, "非己方城池");
        var candidates = CollectReinforceCandidates(world, f, preferredSquadIds, faction);
        if (candidates.Count == 0) return new(false, "附近无残缺编制");

        int capLeft = Math.Max(0, GetArmyCap(world, faction) - GetAliveCount(world, faction) - GetQueuedSoldierCount(world, faction));
        float availCoin = GetCoin(faction), availMp = f.Manpower;
        int totalDeficit = 0, affordable = 0;
        float estCoin = 0.0f, estMp = 0.0f;

        foreach (var sq in candidates)
        {
            foreach (var (uType, need) in sq.GetReinforceDeficits(world))
            {
                if (need <= 0) continue;
                totalDeficit += need;
                float perCoin = LogisticsDefs.GetEffectiveUnitCoinCost(f.Archetype, uType);
                float perMp = LogisticsDefs.GetUnitRecruitDef(uType).Manpower;
                int byCoin = (int)MathF.Floor((availCoin + 0.001f) / MathF.Max(0.001f, perCoin));
                int byMp = (int)MathF.Floor((availMp + 0.001f) / MathF.Max(0.001f, perMp));
                int take = Math.Min(need, Math.Min(capLeft, Math.Min(byCoin, byMp)));
                if (take > 0)
                {
                    affordable += take; capLeft -= take;
                    availCoin -= take * perCoin; availMp -= take * perMp;
                    estCoin += take * perCoin; estMp += take * perMp;
                }
            }
        }
        if (affordable <= 0)
        {
            string reason = GetArmyCap(world, faction) <= GetAliveCount(world, faction) + GetQueuedSoldierCount(world, faction)
                ? "兵力已达上限" : (f.Manpower < 1.0f ? "本城兵源不足" : "军费不足");
            return new(false, reason, 0f, 0f, 0, 0f, totalDeficit);
        }
        return new(true, string.Empty, estCoin, estMp, affordable, 0f, totalDeficit);
    }

    public ActionResult ReinforceSquad(BattleWorld world, int fortressId, int squadId, int faction = 0)
    {
        var f = world?.Fortresses?.GetFortress(fortressId);
        if (f == null || f.OwnerFaction != faction) return new(false, "非己方控制城池");
        var sq = world.GetSquad(squadId);
        if (sq == null || sq.Faction != faction || world.GetSquadAliveCount(squadId) <= 0) return new(false, "编制无效");
        if (world.GetSquadCentroid(squadId).DistanceTo(f.KeepPos) > f.SupplyRadius) return new(false, "编制不在补给圈内");
        var deficits = sq.GetReinforceDeficits(world);
        if (deficits.Count == 0) return new(false, "编制已满编");

        int capLeft = Math.Max(0, GetArmyCap(world, faction) - GetAliveCount(world, faction) - GetQueuedSoldierCount(world, faction));
        if (capLeft <= 0) return new(false, "兵力已达上限");

        var plan = new Dictionary<StringName, int>();
        int totalAdd = 0;
        float totalCoin = 0f, totalMp = 0f, availCoin = GetCoin(faction), availMp = f.Manpower;
        var sortedTypes = new List<StringName>(deficits.Keys);
        sortedTypes.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
        foreach (var uType in sortedTypes)
        {
            int need = deficits[uType];
            if (need <= 0 || capLeft <= 0) continue;
            float perCoin = LogisticsDefs.GetEffectiveUnitCoinCost(f.Archetype, uType);
            float perMp = LogisticsDefs.GetUnitRecruitDef(uType).Manpower;
            int byCoin = (int)MathF.Floor((availCoin + 0.001f) / MathF.Max(0.001f, perCoin));
            int byMp = (int)MathF.Floor((availMp + 0.001f) / MathF.Max(0.001f, perMp));
            int take = Math.Min(need, Math.Min(capLeft, Math.Min(byCoin, byMp)));
            if (take > 0)
            {
                plan[uType] = take; totalAdd += take; capLeft -= take;
                availCoin -= take * perCoin; availMp -= take * perMp;
                totalCoin += take * perCoin; totalMp += take * perMp;
            }
        }
        if (totalAdd <= 0) return new(false, f.Manpower < 1.0f ? "本城兵源不足" : "军费不足");

        AddCoin(faction, -totalCoin);
        f.Manpower = MathF.Max(0.0f, f.Manpower - totalMp);

        var k = world.Kernel;
        var livingIds = new List<int>();
        var occupiedSlots = new List<Vector2>();
        int totalMelee = 0, totalRanged = 0;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] != 0)
            {
                livingIds.Add(sid);
                occupiedSlots.Add(new Vector2(k.SlotOffXArr[sid], k.SlotOffYArr[sid]));
                if (k.IsUnitRanged(k.UnitTypeIdArr[sid])) totalRanged++; else totalMelee++;
            }
            else k.WorldSquadIdArr[sid] = -1;
        }
        foreach (var (uType, cnt) in plan)
            if (UnitDefs.GetDef(uType).ranged) totalRanged += cnt; else totalMelee += cnt;

        int newTotal = livingIds.Count + totalAdd;
        int cols = Math.Max(sq.Cols, SquadSystem.RecommendedCols(newTotal));
        var candidateSlots = (totalMelee > 0 && totalRanged > 0)
            ? SquadSystem.GenerateMixedGridSlots(totalMelee, totalRanged, cols, sq.Spacing, sq.Spacing).AllSlots
            : SquadSystem.GenerateGridSlots(newTotal, cols, sq.Spacing, sq.Spacing);

        var freeSlots = new List<Vector2>();
        foreach (var cand in candidateSlots)
        {
            bool taken = false;
            foreach (var occ in occupiedSlots)
                if (cand.DistanceSquaredTo(occ) < 0.25f * 0.25f) { taken = true; break; }
            if (!taken) freeSlots.Add(cand);
        }
        while (freeSlots.Count < totalAdd)
        {
            int extraIdx = freeSlots.Count;
            int rOff = extraIdx / Math.Max(1, cols) + 2;
            int cOff = (extraIdx % Math.Max(1, cols)) - cols / 2;
            freeSlots.Add(new Vector2(-rOff * sq.Spacing, cOff * sq.Spacing));
        }

        int freeCursor = 0, spawnIdx = 0;
        foreach (var uType in sortedTypes)
        {
            if (!plan.TryGetValue(uType, out int cnt)) continue;
            for (int r = 0; r < cnt; r++)
            {
                var spawnPos = FindSafeSpawnPoint(world, f.KeepPos, spawnIdx++);
                int recruitId = world.SpawnSingleSoldierIntoSquad(sq, uType, spawnPos, sq.AnchorFacing, freeSlots[freeCursor++]);
                livingIds.Add(recruitId);
            }
        }
        sq.SoldierIds = livingIds;
        sq.Cols = cols;
        sq.FormationSlots = new List<Vector2>(livingIds.Count);
        foreach (int sid in livingIds)
            sq.FormationSlots.Add(new Vector2(k.SlotOffXArr[sid], k.SlotOffYArr[sid]));
        sq.IdleSleep = false;
        world.SquadSystem.RefreshSquadLabel(world, sq);
        return new(true, string.Empty, totalCoin, totalMp, totalAdd);
    }

    public ActionResult ReinforceNearbySquads(BattleWorld world, int fortressId, IReadOnlyList<int> preferredSquadIds = null, int faction = 0)
    {
        var f = world?.Fortresses?.GetFortress(fortressId);
        if (f == null || f.OwnerFaction != faction) return new(false, "非己方控制城池");
        var candidates = CollectReinforceCandidates(world, f, preferredSquadIds, faction);
        if (candidates.Count == 0) return new(false, "附近无残缺编制");
        int totalAdded = 0;
        float totalCoin = 0f, totalMp = 0f;
        string lastReason = string.Empty;
        foreach (var sq in candidates)
        {
            var res = ReinforceSquad(world, fortressId, sq.Id, faction);
            if (res.Ok && res.Count > 0) { totalAdded += res.Count; totalCoin += res.CoinCost; totalMp += res.ManpowerCost; }
            else lastReason = res.Reason;
        }
        return totalAdded > 0
            ? new(true, string.Empty, totalCoin, totalMp, totalAdded)
            : new(false, string.IsNullOrEmpty(lastReason) ? "资源或兵力上限不足" : lastReason);
    }

    private static List<Squad> CollectReinforceCandidates(BattleWorld world, FortressSystem.Fortress f, IReadOnlyList<int> preferredSquadIds, int faction)
    {
        var preferredHits = new List<Squad>();
        var seen = new HashSet<int>();
        if (preferredSquadIds != null)
        {
            foreach (int sqId in preferredSquadIds)
            {
                if (!seen.Add(sqId)) continue;
                var sq = world.GetSquad(sqId);
                if (sq == null || sq.Faction != faction || world.GetSquadAliveCount(sqId) <= 0) continue;
                if (world.GetSquadCentroid(sqId).DistanceTo(f.KeepPos) > f.SupplyRadius) continue;
                if (sq.GetReinforceDeficits(world).Count > 0) preferredHits.Add(sq);
            }
        }
        if (preferredHits.Count > 0) return preferredHits;
        var allHits = new List<Squad>();
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != faction || world.GetSquadAliveCount(sq.Id) <= 0) continue;
            if (world.GetSquadCentroid(sq.Id).DistanceTo(f.KeepPos) > f.SupplyRadius) continue;
            if (sq.GetReinforceDeficits(world).Count > 0) allHits.Add(sq);
        }
        return allHits;
    }

    private void CompleteFortressTask(BattleWorld world, FortressSystem.Fortress f, FortressSystem.FortressTask task)
    {
        if (task.Kind == LogisticsDefs.TaskRaiseSquad)
        {
            int capLeft = Math.Max(0, GetArmyCap(world, f.OwnerFaction) - GetAliveCount(world, f.OwnerFaction));
            int actualCnt = Math.Min(task.Count, capLeft);
            if (actualCnt < task.Count && task.Count > 0)
            {
                float refundRatio = (float)(task.Count - actualCnt) / task.Count;
                AddCoin(f.OwnerFaction, task.CoinCost * refundRatio);
                f.Manpower = MathF.Min(f.MaxManpower, f.Manpower + task.ManpowerCost * refundRatio);
            }
            if (actualCnt > 0)
            {
                var spawnCenter = FindSafeSquadSpawnCenter(world, f);
                int cols = SquadSystem.RecommendedCols(actualCnt);
                float uSp = UnitDefs.GetDef(task.UnitType).slot_spacing;
                var sq = world.SpawnSquad(f.OwnerFaction, task.UnitType, actualCnt, spawnCenter, 0.0f, cols, uSp, uSp);
                var k = world.Kernel;
                for (int i = 0; i < sq.SoldierIds.Count; i++)
                {
                    int sid = sq.SoldierIds[i];
                    var sp = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                    if (!world.IsPointTraversable(sp) || world.IsOnWallTop(sp))
                    {
                        var safe = FindSafeSpawnPoint(world, spawnCenter, i);
                        k.PosXArr[sid] = safe.X;
                        k.PosYArr[sid] = safe.Y;
                    }
                }
            }
        }
        else if (task.Kind == LogisticsDefs.TaskRepairFortress)
        {
            if (world.Fortresses.RepairFortressStructures(f.Id))
            {
                world.MarkStructureDirty();
                world.EnsureNavGridReady();
            }
        }
    }

    private static Vector2 FindSafeSquadSpawnCenter(BattleWorld world, FortressSystem.Fortress f)
    {
        ReadOnlySpan<Vector2> offsets = stackalloc Vector2[]
        {
            Vector2.Zero, new(0f, 4.5f), new(0f, -4.5f), new(-4.5f, 0f), new(4.5f, 0f), new(5f, 5f), new(-5f, -5f),
        };
        foreach (var off in offsets)
        {
            var cand = f.KeepPos + off;
            if (world.IsPointTraversable(cand) && !world.IsOnWallTop(cand)) return cand;
        }
        return f.KeepPos;
    }

    private static Vector2 FindSafeSpawnPoint(BattleWorld world, Vector2 anchor, int idx)
    {
        float ang = idx * 2.39996323f;
        for (int ring = 0; ring < 6; ring++)
        {
            float rad = 1.2f + ring * 1.4f + (idx % 3) * 0.35f;
            var cand = anchor + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * rad;
            if (world.IsPointTraversable(cand) && !world.IsOnWallTop(cand)) return cand;
            ang += 0.9f;
        }
        return anchor;
    }
}
