using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

public enum VillageState : byte
{
    Peaceful = 0,
    UnderRaid = 1,
    Plundered = 2,
    Razed = 3,
}

public enum VillageKind : byte
{
    Grain = 0,   // 农桑粮村（核心粮源，向城池与大军自动发运粮车）
    Pasture = 1, // 牧马草庄（低价快速募骑，骑兵休整加成）
    Smithy = 2,  // 铁匠坞（高产税银，精步/长枪募兵带经验与精甲）
    Hunter = 3,  // 山林猎村（精锐弓手募兵带经验，情报侦查范围翻倍）
}

/// <summary>
/// Streaming ancient East Asian villages with deterministic farmland/houses, live Villager squads,
/// reputation-aware recruitment, camp-follower logistics conscription, intel trading, plunder &amp; razing.
/// </summary>
public sealed class VillageSystem
{
    public const float VillageCellM = 195.0f;
    public const float VillageRadiusM = 17.5f;
    public const float VillageHallPickRadiusM = 4.6f;
    public const float VillageRestRadiusM = 26.0f;
    public const float VillageStaminaRegenMult = 1.75f;
    public const float VillageHpRegenMult = 2.20f;
    public const float VillageSanityRegenMult = 1.85f;
    public const float VillageMoraleRegenPerSec = 4.0f;

    public Village GetFriendlyRestVillageNear(BattleWorld world, Vector2 pos, float radiusM = VillageRestRadiusM)
    {
        if (world == null || Villages.Count == 0) return null;
        float rSq = radiusM * radiusM;
        Village best = null;
        float bestSq = rSq;
        for (int i = 0; i < Villages.Count; i++)
        {
            var v = Villages[i];
            if (v.State != VillageState.Peaceful) continue;
            if (EffectiveOpinion(world, v) < -10.0f) continue;
            float dSq = v.Center.DistanceSquaredTo(pos);
            if (dSq <= bestSq) { bestSq = dSq; best = v; }
        }
        return best;
    }

    public readonly record struct HouseSpec(Vector2 Offset, Vector2 Size, float Angle);
    public readonly record struct FieldSpec(Vector2 Offset, Vector2 Size, float Angle, int Tone);

    public sealed class IntelPing
    {
        public Vector2 Pos;
        public int Faction;
        public string Label;
        public float ExpiresAt;
    }

    public static string KindNameCn(VillageKind kind) => kind switch
    {
        VillageKind.Pasture => "牧马草庄",
        VillageKind.Smithy => "铁匠坞",
        VillageKind.Hunter => "山林猎村",
        _ => "农桑粮村",
    };

    public static string KindShortTagCn(VillageKind kind) => kind switch
    {
        VillageKind.Pasture => "马",
        VillageKind.Smithy => "铁",
        VillageKind.Hunter => "猎",
        _ => "粮",
    };

    public sealed class Village
    {
        public int Id;
        public string NameCn;
        public VillageKind Kind = VillageKind.Grain;
        public Vector2I Cell;
        public Vector2 Center;
        public float RadiusM = VillageRadiusM;
        public int Population;
        public int MaxPopulation;
        public float Prosperity;
        public float Opinion;
        public VillageState State;
        public bool Discovered;
        public float GrainStock = 280.0f;
        public float MaxGrain = 560.0f;
        public float GrainProdPerSec = 3.8f;
        public int AffiliatedFortressId = -1;
        public int AlignedFaction = -1;
        public float LastConvoySentAt = -1000.0f;
        public int VillagerSquadId = -1;
        public int MilitiaSquadId = -1;
        public int RaiderSquadId = -1;
        public float LastIntelTime = -999.0f;
        public float NextWanderTime;
        public string CustomIntelNote = string.Empty;
        public readonly List<HouseSpec> Houses = new();
        public readonly List<FieldSpec> Fields = new();
    }

    private static readonly string[] VillageNames =
    {
        "青溪村", "柳塘庄", "松坡集", "石桥屯", "竹林坞", "白杨镇", "槐荫村", "杏花堡",
        "清河渡", "梅岭庄", "枫叶屯", "稻香坞", "芦洲村", "古道集", "桑梓庄", "烟雨镇",
    };

    public readonly List<Village> Villages = new();
    public readonly List<IntelPing> IntelPings = new();
    private readonly Dictionary<Vector2I, Village> _byCell = new();
    private readonly HashSet<Vector2I> _checkedCells = new();
    private int _nextId = 1;
    private float _stepAccum;
    private int _seed = 303;

    public int Version { get; private set; } = 1;
    public event Action<string> NoticeRequested;

    public void Reset(int seed = 303)
    {
        _seed = seed;
        Villages.Clear();
        IntelPings.Clear();
        _byCell.Clear();
        _checkedCells.Clear();
        _nextId = 1;
        _stepAccum = 0.0f;
        Version++;
    }

    public float EffectiveOpinion(BattleWorld world, Village v)
    {
        if (v == null) return 0.0f;
        float alignShift = (world?.Reputation?.Alignment ?? 0.0f) * 0.35f;
        return Math.Clamp(v.Opinion + alignShift, -100.0f, 100.0f);
    }

    public Village GetVillage(int id)
    {
        for (int i = 0; i < Villages.Count; i++)
            if (Villages[i].Id == id) return Villages[i];
        return null;
    }

    /// <summary>
    /// Only matches the central Village Hall / Ancestral Hall (祠堂/村公所, ~4.6m radius)
    /// so right-clicking anywhere else inside the village issues a normal move order!
    /// </summary>
    public Village PickVillageAt(BattleWorld world, Vector2 worldPos, float extraMargin = 0.0f)
    {
        Village best = null;
        float bestSq = float.PositiveInfinity;
        bool fogOn = world != null && world.FogOfWarEnabled;
        float r = VillageHallPickRadiusM + extraMargin;
        float rSq = r * r;
        for (int i = 0; i < Villages.Count; i++)
        {
            var v = Villages[i];
            if (fogOn && !v.Discovered) continue;
            float dSq = v.Center.DistanceSquaredTo(worldPos);
            if (dSq <= rSq && dSq < bestSq)
            {
                bestSq = dSq;
                best = v;
            }
        }
        return best;
    }

    public void EnsureVillagesAround(BattleWorld world, Vector2 focusCenter)
    {
        if (world == null || !world.IsInfiniteWorld) return;
        var centerCell = new Vector2I(
            (int)MathF.Floor(focusCenter.X / VillageCellM),
            (int)MathF.Floor(focusCenter.Y / VillageCellM));

        int spawnedThisCall = 0;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                var cell = new Vector2I(centerCell.X + dx, centerCell.Y + dy);
                if (_checkedCells.Contains(cell)) continue;
                bool isStarterCell = cell == new Vector2I(0, 0);
                // Never stall the main thread by synchronously cold-generating terrain chunks for distant village cells!
                if (!isStarterCell && !IsCellGroundResident(world, cell)) continue;
                _checkedCells.Add(cell);
                if (TrySpawnVillageInCell(world, cell, requireResident: !isStarterCell))
                {
                    spawnedThisCall++;
                    if (!isStarterCell && spawnedThisCall >= 1) return;
                }
            }
        }
    }

    private static bool IsCellGroundResident(BattleWorld world, Vector2I cell)
    {
        if (world.Terrain == null || world.Terrain.FieldMode != TerrainField.Mode.InfiniteStream) return true;
        var center = new Vector2((cell.X + 0.5f) * VillageCellM, (cell.Y + 0.5f) * VillageCellM);
        return world.Terrain.Chunks.ContainsKey(TerrainField.WorldToChunkCoord(center));
    }

    private bool TrySpawnVillageInCell(BattleWorld world, Vector2I cell, bool requireResident)
    {
        var rng = new RandomNumberGenerator { Seed = (ulong)GD.Hash(new Vector3I(_seed + 917, cell.X, cell.Y)) };
        bool isStarterCell = cell == new Vector2I(0, 0) || cell == new Vector2I(-1, 0);
        if (!isStarterCell && rng.Randf() > 0.62f) return false;

        var area = new Rect2(new Vector2(cell.X * VillageCellM, cell.Y * VillageCellM), Vector2.One * VillageCellM).Grow(-26.0f);
        var playerPos = world.GetPlayerArmyCenter();

        for (int attempt = 0; attempt < 26; attempt++)
        {
            Vector2 cand;
            if (cell == new Vector2I(0, 0) && attempt < 6)
            {
                // Place starter village comfortably within sight/short march (~72-95m NW/SW of player)
                float ang = rng.RandfRange(MathF.PI * 0.60f, MathF.PI * 1.40f);
                cand = playerPos + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * rng.RandfRange(64.0f, 92.0f);
            }
            else
            {
                cand = area.Position + new Vector2(rng.Randf(), rng.Randf()) * area.Size;
            }

            if (cand.DistanceSquaredTo(playerPos) < 48.0f * 48.0f) continue;
            if (!IsClearVillageSite(world, cand, requireResident)) continue;

            // Keep distance from other villages & fortresses
            bool tooClose = false;
            foreach (var ex in Villages)
                if (ex.Center.DistanceSquaredTo(cand) < 105.0f * 105.0f) { tooClose = true; break; }
            if (!tooClose && world.Fortresses != null)
            {
                foreach (var f in world.Fortresses.Fortresses)
                    if (f.Center.DistanceSquaredTo(cand) < 70.0f * 70.0f) { tooClose = true; break; }
            }
            if (tooClose) continue;

            var v = CreateVillage(world, cell, cand, rng);
            Villages.Add(v);
            _byCell[cell] = v;
            Version++;
            return true;
        }
        return false;
    }

    private static bool IsClearVillageSite(BattleWorld world, Vector2 p, bool requireResident)
    {
        if (world.Terrain == null) return true;
        bool checkRes = requireResident && world.Terrain.FieldMode == TerrainField.Mode.InfiniteStream;
        if (checkRes && !world.Terrain.Chunks.ContainsKey(TerrainField.WorldToChunkCoord(p))) return false;
        if (world.Terrain.GetWaterDepth(p) > TerrainField.ShallowWaterMin) return false;
        if (world.Terrain.IsCliff(p)) return false;
        if (world.Terrain.GetGradient(p).Length() > 0.33f) return false;
        // Sample 4 cardinal offsets at 11m
        Vector2[] offsets = { new(11, 0), new(-11, 0), new(0, 11), new(0, -11) };
        for (int i = 0; i < offsets.Length; i++)
        {
            var q = p + offsets[i];
            if (checkRes && !world.Terrain.Chunks.ContainsKey(TerrainField.WorldToChunkCoord(q))) return false;
            if (world.Terrain.GetWaterDepth(q) > TerrainField.ShallowWaterMin || world.Terrain.IsCliff(q))
                return false;
        }
        return true;
    }

    private Village CreateVillage(BattleWorld world, Vector2I cell, Vector2 center, RandomNumberGenerator rng)
    {
        int id = _nextId++;
        int nameIdx = (int)((uint)GD.Hash(new Vector3I(_seed, cell.X * 31 + id, cell.Y * 17)) % (uint)VillageNames.Length);
        int pop = rng.RandiRange(28, 56);

        // First village spawned or starter cell (0,0) is always a Grain Village so the player immediately has a grain lifeline nearby;
        // other cells roll weighted categories: 46% Grain, 20% Pasture, 19% Smithy, 15% Hunter.
        VillageKind kind = VillageKind.Grain;
        if (cell != new Vector2I(0, 0) && Villages.Count > 0)
        {
            float roll = rng.Randf();
            if (world.Terrain != null && world.Terrain.IsInForest(center) && roll > 0.35f)
                kind = VillageKind.Hunter;
            else if (Villages.Count == 1 && roll < 0.46f)
                kind = roll < 0.18f ? VillageKind.Pasture : (roll < 0.34f ? VillageKind.Smithy : VillageKind.Hunter);
            else if (roll < 0.46f) kind = VillageKind.Grain;
            else if (roll < 0.66f) kind = VillageKind.Pasture;
            else if (roll < 0.85f) kind = VillageKind.Smithy;
            else kind = VillageKind.Hunter;
        }

        float maxGrain = kind == VillageKind.Grain ? 560.0f : (kind == VillageKind.Hunter ? 160.0f : 140.0f);
        float initGrain = kind == VillageKind.Grain ? 320.0f : maxGrain * 0.55f;
        float grainProd = kind == VillageKind.Grain ? 3.8f : (kind == VillageKind.Hunter ? 0.65f : 0.50f);

        var v = new Village
        {
            Id = id,
            NameCn = VillageNames[nameIdx],
            Kind = kind,
            Cell = cell,
            Center = center,
            Population = pop,
            MaxPopulation = pop + 10,
            Prosperity = rng.RandfRange(45.0f, 88.0f),
            Opinion = rng.RandfRange(5.0f, 22.0f),
            State = VillageState.Peaceful,
            Discovered = !world.FogOfWarEnabled || (world.VisionSystem != null && world.VisionSystem.IsExploredWorld(center)),
            GrainStock = initGrain,
            MaxGrain = maxGrain,
            GrainProdPerSec = grainProd,
            NextWanderTime = world.SimTime + rng.RandfRange(2.0f, 5.0f),
        };

        // Deterministic terraced farmland / pasture patches around village perimeter
        int fieldCnt = kind == VillageKind.Grain ? rng.RandiRange(4, 6) : rng.RandiRange(2, 3);
        for (int i = 0; i < fieldCnt; i++)
        {
            float ang = i * (Mathf.Tau / fieldCnt) + rng.RandfRange(-0.25f, 0.25f);
            float dist = rng.RandfRange(10.5f, 15.0f);
            v.Fields.Add(new FieldSpec(
                new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * dist,
                new Vector2(rng.RandfRange(6.5f, 10.0f), rng.RandfRange(4.2f, 6.8f)),
                ang + MathF.PI * 0.5f + rng.RandfRange(-0.2f, 0.2f),
                i % 3));
        }

        // Deterministic cluster of 5-7 timber & thatch houses around the central Village Hall
        int houseCnt = rng.RandiRange(5, 7);
        for (int i = 0; i < houseCnt; i++)
        {
            float ang = i * (Mathf.Tau / houseCnt) + rng.RandfRange(-0.22f, 0.22f);
            float dist = rng.RandfRange(7.4f, 11.2f);
            v.Houses.Add(new HouseSpec(
                new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * dist,
                new Vector2(rng.RandfRange(3.2f, 4.4f), rng.RandfRange(2.1f, 2.9f)),
                ang + MathF.PI * 0.5f + rng.RandfRange(-0.18f, 0.18f)));
        }

        // Spawn live Villager squad wandering in the village!
        var vSq = world.SpawnSquad(FactionDefs.Villager, UnitDefs.Infantry, rng.RandiRange(6, 9), center, rng.Randf() * Mathf.Tau, 3, 2.2f, 2.2f);
        if (vSq != null)
        {
            v.VillagerSquadId = vSq.Id;
            vSq.SimActive = true;
            var k = world.Kernel;
            foreach (int sid in vSq.SoldierIds)
                k.HpArr[sid] = MathF.Min(k.HpArr[sid], 42.0f); // villagers are fragile civilians
        }

        // Prosperous villages also maintain a small local Militia guard
        if (v.Prosperity >= 64.0f)
        {
            var mPos = center + new Vector2(11.5f, 4.5f);
            if (world.IsPointTraversable(mPos, FactionDefs.Militia))
            {
                var mSq = world.SpawnSquad(FactionDefs.Militia, UnitDefs.Infantry, 8, mPos, 0.0f, 4, 1.6f, 1.6f);
                if (mSq != null)
                {
                    v.MilitiaSquadId = mSq.Id;
                    mSq.Patrol = true;
                    mSq.AiHome = center;
                    mSq.SimActive = world.NavGrid.IsPointInsideWindow(mPos, 10.0f);
                }
            }
        }

        return v;
    }

    public void Step(BattleWorld world, float dt)
    {
        if (world == null || dt <= 0.0f) return;

        // Expire old intel pings
        for (int i = IntelPings.Count - 1; i >= 0; i--)
            if (world.SimTime >= IntelPings[i].ExpiresAt) IntelPings.RemoveAt(i);

        _stepAccum += dt;
        if (_stepAccum < 0.65f) return;
        float stepDt = _stepAccum;
        _stepAccum = 0.0f;

        bool fogOn = world.FogOfWarEnabled;
        for (int i = 0; i < Villages.Count; i++)
        {
            var v = Villages[i];

            // Discovery check
            if (!v.Discovered && (!fogOn || (world.VisionSystem != null && world.VisionSystem.IsExploredWorld(v.Center))))
            {
                v.Discovered = true;
                Version++;
            }

            // Check raid resolution (if player or militia wiped out the bandit raiders!)
            if (v.State == VillageState.UnderRaid && v.RaiderSquadId >= 0)
            {
                var raider = world.GetSquad(v.RaiderSquadId);
                if (raider == null || world.GetSquadAliveCount(raider.Id) <= 0)
                {
                    v.State = VillageState.Peaceful;
                    v.RaiderSquadId = -1;
                    v.Opinion = Math.Clamp(v.Opinion + 32.0f, -100.0f, 100.0f);
                    world.Reputation.AddAlignment(12.0f);
                    world.Reputation.AddRenown(5.0f);
                    Version++;
                    NoticeRequested?.Invoke($"{v.NameCn}之围已解！乡民感恩戴德（好感 +32，仁义 +12，威望 +5）");
                }
            }

            // Live Villager wandering & panic fleeing behavior
            if (v.VillagerSquadId >= 0)
            {
                var vSq = world.GetSquad(v.VillagerSquadId);
                if (vSq == null || world.GetSquadAliveCount(vSq.Id) <= 0)
                {
                    v.VillagerSquadId = -1;
                    if (v.State != VillageState.Razed)
                    {
                        v.Population = Math.Max(0, v.Population - 10);
                        Version++;
                    }
                }
                else if (vSq.SimActive && (!world.IsInfiniteWorld || world.NavGrid.IsPointInsideWindow(vSq.AnchorPos, 8.0f)))
                {
                    // Check for nearby hostile threat (Bandits or hostile Player)
                    Vector2 threatPos = Vector2.Inf;
                    float nearestSq = 28.0f * 28.0f;
                    foreach (var sq in world.Squads)
                    {
                        if (!sq.SimActive || sq.Id == vSq.Id) continue;
                        if (!world.Diplomacy.IsHostile(sq.Faction, FactionDefs.Villager)) continue;
                        if (world.GetSquadAliveCount(sq.Id) <= 0) continue;
                        float dSq = vSq.AnchorPos.DistanceSquaredTo(sq.AnchorPos);
                        if (dSq < nearestSq) { nearestSq = dSq; threatPos = sq.AnchorPos; }
                    }

                    if (threatPos.IsFinite())
                    {
                        var away = (vSq.AnchorPos - threatPos);
                        var dir = away.LengthSquared() > 0.01f ? away.Normalized() : Vector2.Right;
                        var fleeGoal = vSq.AnchorPos + dir * 24.0f;
                        if (world.IsPointTraversable(fleeGoal, FactionDefs.Villager))
                            world.IssueSquadMoveOrder(vSq.Id, fleeGoal, dir.Angle(), forceMarch: true, sprint: vSq.StaminaAvg >= 25.0f);
                    }
                    else if (world.SimTime >= v.NextWanderTime && vSq.PathIndex >= vSq.PathWaypoints.Length)
                    {
                        v.NextWanderTime = world.SimTime + 4.5f + (v.Id % 4) * 1.1f;
                        float ang = ((int)(world.SimTime * 10.0f) + v.Id * 37) * 0.71f;
                        var pt = v.Center + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * 7.5f;
                        if (world.IsPointTraversable(pt, FactionDefs.Villager))
                            world.IssueSquadMoveOrder(vSq.Id, pt, ang);
                    }
                }
            }

            // Gradual peaceful population recovery
            if (v.State == VillageState.Peaceful && v.Population < v.MaxPopulation)
            {
                if (world.TickCount % 180 == 0) v.Population++;
            }
        }
    }

    public ParleySystem.ParleyOutcome RecruitFromVillage(BattleWorld world, Village v, StringName unitType = null)
    {
        if (world == null || v == null) return new(false, "村庄无效");
        if (v.State == VillageState.Razed) return new(false, $"{v.NameCn}已成焦土，无人可募");
        if (v.Population < 10) return new(false, $"{v.NameCn}青壮不足（现有人口 {v.Population}）");

        float effOp = EffectiveOpinion(world, v);
        if (effOp < -15.0f)
            return new(false, $"{v.NameCn}对义师心怀戒惧（综合好感 {effOp:F0}），乡民紧闭村门拒绝应募");

        unitType ??= UnitDefs.Infantry;
        float cavReqRenown = v.Kind == VillageKind.Pasture ? 10.0f : 30.0f;
        if (unitType == UnitDefs.Cavalry && world.Reputation.Renown < cavReqRenown)
            return new(false, $"威望不足 {cavReqRenown:F0}，乡野豪侠暂不愿投效骑兵");

        int count = unitType == UnitDefs.Cavalry ? 8 : 14;
        count = Math.Min(count, Math.Max(6, v.Population - 4));
        float discount = Math.Clamp(1.0f - effOp * 0.005f, 0.55f, 1.25f);
        if (v.Kind == VillageKind.Pasture && unitType == UnitDefs.Cavalry) discount *= 0.80f;
        else if (v.Kind == VillageKind.Smithy && unitType == UnitDefs.Infantry) discount *= 0.85f;
        else if (v.Kind == VillageKind.Hunter && unitType == UnitDefs.Archer) discount *= 0.85f;
        float baseUnitCost = unitType == UnitDefs.Cavalry ? 7.5f : (unitType == UnitDefs.Archer ? 4.8f : 3.6f);
        float coinCost = MathF.Round(count * baseUnitCost * discount);

        if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, coinCost)))
            return new(false, $"军费不足（募兵 {count} 人需 {coinCost:F0} 银）");

        var spawnPos = FindVillageSpawnSpot(world, v.Center);
        var sq = world.SpawnSquad(FactionDefs.Player, unitType, count, spawnPos, 0.0f, Math.Min(6, count));
        if (sq == null) return new(false, "附近地势狭窄，无法展开新军");

        // Specialty villages grant extra training experience to their signature arm!
        int bonusXp = (v.Kind == VillageKind.Hunter && unitType == UnitDefs.Archer) ? 45
            : ((v.Kind == VillageKind.Smithy && unitType == UnitDefs.Infantry) ? 35 : 0);
        if (bonusXp > 0)
        {
            foreach (int sid in sq.SoldierIds)
                if (world.Kernel.AliveArr[sid] != 0) VeterancySystem.GrantXp(world, sid, bonusXp);
        }

        v.Population = Math.Max(4, v.Population - count);
        v.Opinion = Math.Clamp(v.Opinion + 4.0f, -100.0f, 100.0f);
        Version++;
        string typeCn = unitType == UnitDefs.Archer ? "乡勇弓手" : (unitType == UnitDefs.Cavalry ? "乡豪轻骑" : "乡勇步兵");
        string xpNote = bonusXp > 0 ? $"（{KindNameCn(v.Kind)}精训 +{bonusXp} 经验）" : string.Empty;
        return new(true, $"于{v.NameCn}招募 {count} 名{typeCn}入伍{xpNote}！（花费 {coinCost:F0} 银）");
    }

    public ParleySystem.ParleyOutcome BuyGrainFromVillage(BattleWorld world, Village v)
    {
        if (world == null || v == null) return new(false, "村庄无效");
        if (v.State == VillageState.Razed) return new(false, $"{v.NameCn}已成焦土，无粮可购");
        float effOp = EffectiveOpinion(world, v);
        if (effOp < -15.0f) return new(false, $"{v.NameCn}民心抵触，不愿售粮");
        if (v.GrainStock < 30.0f) return new(false, $"{v.NameCn}余粮见底（仅存 {v.GrainStock:F0} 担）");

        float take = MathF.Min(160.0f, v.GrainStock * 0.72f);
        float price = MathF.Round(MathF.Max(12.0f, take * 0.16f * Math.Clamp(1.0f - effOp * 0.004f, 0.65f, 1.25f)));
        if (!world.IsSandboxMode && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, price)))
            return new(false, $"军费不足（购粮 {take:F0} 担需 {price:F0} 银）");

        v.GrainStock = MathF.Max(0.0f, v.GrainStock - take);
        v.Opinion = Math.Clamp(v.Opinion + 6.0f, -100.0f, 100.0f);
        v.AlignedFaction = FactionDefs.Player;
        world.GrainLogistics?.DeliverGrainToPlayer(world, v.Center, take);
        Version++;
        return new(true, $"于【{v.NameCn}】购得粮草 {take:F0} 担入辎重车（花费 {price:F0} 银，好感 +6）！");
    }

    public ParleySystem.ParleyOutcome ConscriptLogistics(BattleWorld world, Village v)
    {
        if (world == null || v == null) return new(false, "村庄无效");
        if (v.State == VillageState.Razed) return new(false, $"{v.NameCn}已成焦土");
        if (v.Population < 6) return new(false, $"{v.NameCn}人手不足");

        float effOp = EffectiveOpinion(world, v);
        if (effOp < -20.0f)
            return new(false, $"{v.NameCn}民心抵触，拒绝出役民夫");

        int count = Math.Min(5, v.Population - 2);
        float cost = effOp >= 35.0f ? 0.0f : 25.0f;
        if (!world.IsSandboxMode && cost > 0.0f && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, cost)))
            return new(false, $"军费不足（需安家银 {cost:F0}）");

        v.Population -= count;
        world.Reputation.AddCampFollowers(count);
        v.Opinion = Math.Clamp(v.Opinion + 2.0f, -100.0f, 100.0f);
        Version++;
        string costNote = cost <= 0.0f ? "乡民感念仁德免费随军" : $"赐安家银 {cost:F0}";
        return new(true, $"{v.NameCn}征得 {count} 名后勤民夫（{costNote} · 现共 {world.Reputation.CampFollowers} 人，休整与补给提升）");
    }

    public Village SpawnScenarioVillage(BattleWorld world, string nameCn, Vector2 center, float opinion = 38.0f, string customIntelNote = "")
    {
        if (world == null) return null;
        var rng = new RandomNumberGenerator { Seed = (ulong)GD.Hash(new Vector3I(_seed + 313, (int)center.X, (int)center.Y)) };
        var cell = new Vector2I((int)MathF.Floor(center.X / VillageCellM), (int)MathF.Floor(center.Y / VillageCellM));
        var v = CreateVillage(world, cell, center, rng);
        if (!string.IsNullOrEmpty(nameCn)) v.NameCn = nameCn;
        v.Opinion = opinion;
        v.Discovered = true;
        v.CustomIntelNote = customIntelNote ?? string.Empty;
        // Scenario villages stay peaceful & uncluttered (no random militia stealing focus)
        if (v.MilitiaSquadId >= 0)
        {
            var msq = world.GetSquad(v.MilitiaSquadId);
            if (msq != null)
            {
                foreach (int sid in msq.SoldierIds) world.Kernel.KillSoldier(world.Kernel.HandlesArr[sid]);
                world.RemoveSquad(msq);
                world.RefreshPopulation();
            }
            v.MilitiaSquadId = -1;
        }
        Villages.Add(v);
        _byCell[cell] = v;
        Version++;
        return v;
    }

    public ParleySystem.ParleyOutcome GatherIntel(BattleWorld world, Village v)
    {
        if (world == null || v == null) return new(false, "村庄无效");
        if (v.State == VillageState.Razed) return new(false, $"{v.NameCn}荒无人烟，无处打听消息");

        float effOp = EffectiveOpinion(world, v);
        float cost = effOp >= 30.0f ? 0.0f : 25.0f;
        if (!world.IsSandboxMode && cost > 0.0f && (world.Logistics == null || !world.Logistics.TrySpendCoin(FactionDefs.Player, cost)))
            return new(false, $"军费不足（打听军情需 {cost:F0} 银）");

        int foundCount = 0;
        string nearestSummary = string.Empty;
        float intelRange = v.Kind == VillageKind.Hunter ? 480.0f : 280.0f;
        float nearestSq = intelRange * intelRange;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction == FactionDefs.Player || sq.Faction == FactionDefs.Villager) continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            if (alive <= 0) continue;
            float dSq = sq.AnchorPos.DistanceSquaredTo(v.Center);
            if (dSq > intelRange * intelRange) continue;

            foundCount++;
            world.VisionSystem?.MarkExploredRect(sq.AnchorPos.X - 18.0f, sq.AnchorPos.Y - 18.0f, sq.AnchorPos.X + 18.0f, sq.AnchorPos.Y + 18.0f);
            IntelPings.Add(new IntelPing
            {
                Pos = sq.AnchorPos,
                Faction = sq.Faction,
                Label = FactionDefs.GetShortTagCn(sq.Faction),
                ExpiresAt = world.SimTime + 38.0f,
            });
            if (dSq < nearestSq)
            {
                nearestSq = dSq;
                float dist = MathF.Sqrt(dSq);
                nearestSummary = $"{FactionDefs.GetNameCn(sq.Faction)}（约 {dist:F0}m）";
            }
        }

        // Reveal nearest enemy general's personality trait & tactical weakness!
        GeneralSystem.GeneralInstance bestGen = null;
        float bestGenSq = 280.0f * 280.0f;
        foreach (var g in world.Generals.Generals)
        {
            if (!g.Alive || g.Faction == FactionDefs.Player) continue;
            float dSq = g.LastPos.DistanceSquaredTo(v.Center);
            if (dSq <= bestGenSq) { bestGenSq = dSq; bestGen = g; }
        }

        v.LastIntelTime = world.SimTime;
        var lines = new List<string>();
        if (foundCount > 0)
            lines.Add($"{v.NameCn}乡老密报：方圆 280m 内探得 {foundCount} 处敌军动向（最近：{nearestSummary}），已标记于小地图。");
        else
            lines.Add($"{v.NameCn}乡老回报：方圆 280m 内暂未见成股军马动向。");

        if (bestGen != null)
        {
            bestGen.IntelRevealed = true;
            string facCn = FactionDefs.GetNameCn(bestGen.Faction);
            string traitCn = GeneralSystem.TraitNameCn(bestGen.Trait);
            string advice = !string.IsNullOrEmpty(bestGen.CustomIntelHint)
                ? bestGen.CustomIntelHint
                : GeneralSystem.TraitTacticalAdviceCn(bestGen.Trait);
            lines.Add($"敌将情报：{facCn}主将【{bestGen.Name}】性情【{traitCn}】。");
            lines.Add($"乡老建言：{advice}");
        }
        if (!string.IsNullOrEmpty(v.CustomIntelNote))
            lines.Add(v.CustomIntelNote);

        return new(true, string.Join("\n", lines));
    }

    public ParleySystem.ParleyOutcome PlunderVillage(BattleWorld world, Village v)
    {
        if (world == null || v == null) return new(false, "村庄无效");
        if (v.State == VillageState.Razed) return new(false, $"{v.NameCn}早已被焚毁，一无所获");
        if (v.State == VillageState.Plundered) return new(false, $"{v.NameCn}近日已遭洗劫，暂无余粮");

        float loot = MathF.Round(85.0f + v.Prosperity * 0.75f);
        float seizedGrain = MathF.Round(v.GrainStock * 0.85f);
        v.GrainStock = MathF.Max(0.0f, v.GrainStock - seizedGrain);
        world.Logistics?.AddCoin(FactionDefs.Player, loot);
        if (seizedGrain > 1.0f) world.GrainLogistics?.DeliverGrainToPlayer(world, v.Center, seizedGrain);
        v.State = VillageState.Plundered;
        v.AlignedFaction = -1;
        v.AffiliatedFortressId = -1;
        v.Prosperity = MathF.Max(10.0f, v.Prosperity * 0.45f);
        v.Opinion = Math.Clamp(v.Opinion - 55.0f, -100.0f, 100.0f);
        world.Reputation.AddAlignment(-18.0f);
        world.Diplomacy.ModifyOpinion(FactionDefs.Player, FactionDefs.Militia, -20.0f);
        world.Diplomacy.ModifyOpinion(FactionDefs.Player, FactionDefs.Imperial, -15.0f);

        int impressed = Math.Min(6, Math.Max(0, v.Population - 4));
        if (impressed >= 4)
        {
            v.Population -= impressed;
            var sp = FindVillageSpawnSpot(world, v.Center);
            world.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, impressed, sp, 0.0f, 3);
        }
        Version++;
        string grainNote = seizedGrain > 1.0f ? $"、抢粮 {seizedGrain:F0} 担" : string.Empty;
        return new(true, $"强征劫掠{v.NameCn}！夺银 {loot:F0}{grainNote}、强抓壮丁 {impressed} 人（仁义 -18，断其供粮）");
    }

    public ParleySystem.ParleyOutcome RazeVillage(BattleWorld world, Village v, IReadOnlyList<int> selectedSquadIds)
    {
        if (world == null || v == null) return new(false, "村庄无效");
        if (v.State == VillageState.Razed) return new(false, $"{v.NameCn}已是断壁残垣");

        float loot = MathF.Round(120.0f + v.Prosperity * 0.9f);
        float seizedGrain = MathF.Round(v.GrainStock * 0.50f);
        v.GrainStock = 0.0f;
        world.Logistics?.AddCoin(FactionDefs.Player, loot);
        if (seizedGrain > 1.0f) world.GrainLogistics?.DeliverGrainToPlayer(world, v.Center, seizedGrain);
        v.State = VillageState.Razed;
        v.AlignedFaction = -1;
        v.AffiliatedFortressId = -1;
        v.Prosperity = 0.0f;
        v.Opinion = -100.0f;
        v.Population = Math.Min(4, v.Population);

        world.Reputation.AddAlignment(-34.0f);
        world.Reputation.AddRenown(6.0f);
        world.Diplomacy.SetRelation(FactionDefs.Player, FactionDefs.Villager, DiplomaticRelation.Hostile, world.SimTime);
        world.Diplomacy.SetRelation(FactionDefs.Player, FactionDefs.Militia, DiplomaticRelation.Hostile, world.SimTime);
        world.Diplomacy.ModifyOpinion(FactionDefs.Player, FactionDefs.Imperial, -30.0f);
        world.SyncDiplomacyToKernel();

        // If live villagers exist and player has squads selected, send them in to attack!
        if (v.VillagerSquadId >= 0 && selectedSquadIds != null)
        {
            for (int i = 0; i < selectedSquadIds.Count; i++)
            {
                var sq = world.GetSquad(selectedSquadIds[i]);
                if (sq != null && sq.Faction == FactionDefs.Player)
                    FieldOrders.Attack(world, sq, v.VillagerSquadId, false, false, v.Center);
            }
        }
        world.StampAttackPulse(v.Center, true);
        Version++;
        return new(true, $"焦土屠戮{v.NameCn}！掠银 {loot:F0}（威望 +6，恶名剧增，乡勇与官军震怒！）");
    }

    private static Vector2 FindVillageSpawnSpot(BattleWorld world, Vector2 center)
    {
        for (int i = 0; i < 8; i++)
        {
            float ang = i * (Mathf.Tau / 8.0f);
            var p = center + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * 14.5f;
            if (world.IsPointTraversable(p, FactionDefs.Player) && (world.Terrain == null || world.Terrain.GetWaterDepth(p) <= TerrainField.ShallowWaterMin))
                return p;
        }
        return center;
    }
}
