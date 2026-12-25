using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Pure C# simulation world directly owning SimKernel, TerrainField, WorldGen, MacroWorldPlanner,
/// FortressSystem, NavGrid, RoadStream, SquadSystem, CombatSystem, MoraleSystem, VisionSystem,
/// LogisticsSystem, WorldClock, and FlightSystem.
/// Zero GDScript bridge, zero Soldier mirror objects, zero per-tick copy-back!
/// Ported from src/sim/battle_world.gd + src/sim/cs_sim_bridge.gd.
/// </summary>
public partial class BattleWorld : RefCounted
{
    public const float FixedDt = 1.0f / 30.0f;
    public const float InfiniteActivationRadiusM = 240.0f;
    public const float GarrisonLoadRadiusM = 165.0f;
    public const float GarrisonUnloadRadiusM = 200.0f;
    public const float SimWakeRadiusM = 190.0f;
    public const float SimSleepRadiusM = 230.0f;
    public const int InfiniteStreamTickInterval = 15;
    public const float EncounterCellM = 96.0f;
    public const float EncounterChance = 0.46f;
    public const int MaxStragglerAstarsPerTick = 6;
    public const float DetourRepathCooldownS = 1.0f;

    [Flags]
    public enum MeleeImpact
    {
        Charge = 1,
        Shield = 2,
        Heavy = 4,
    }

    public readonly record struct AttackClickPulse(Vector2 Pos, float TimeSec, bool IsSiege);

    public readonly record struct NearestFortressInfo(
        bool Found,
        bool Discovered,
        Vector2 Pos,
        float Distance,
        int Tier,
        string ArchetypeCn);

    public RandomNumberGenerator Rng { get; } = new();
    public readonly SimKernel Kernel = new();
    public readonly BattleFeedback Feedback = new();
    public readonly RoadStream RoadStream = new();
    public TerrainField Terrain { get; private set; } = new();
    public WorldGen WorldGen { get; private set; }
    public MacroWorldPlanner MacroPlanner { get; private set; }
    public bool IsInfiniteWorld { get; set; }
    public readonly Dictionary<Vector2I, int> ActivatedMacroCells = new();
    public readonly FortressSystem Fortresses = new();
    private readonly List<NavigationWindow.DeferredOrder> _orderBatch = new();
    public readonly NavGrid NavGrid = new();
    public byte[] ExtraBlocked = Array.Empty<byte>();
    public readonly SquadSystem SquadSystem = new();
    public readonly CombatSystem CombatSystem = new();
    public readonly MoraleSystem MoraleSystem = new();
    public readonly DisciplineSystem Discipline = new();
    public readonly SanitySystem Sanity = new();
    public readonly CourierSystem Couriers = new();
    public readonly GrainLogisticsSystem GrainLogistics = new();
    public readonly VisionSystem VisionSystem = new();
    public readonly LogisticsSystem Logistics = new();
    public readonly VeterancySystem Veterancy = new();
    public readonly GeneralSystem Generals = new();
    public readonly DiplomacySystem Diplomacy = new();
    public readonly ReputationSystem Reputation = new();
    public readonly VillageSystem Villages = new();
    public readonly WaystationSystem Waystations = new();
    private void OnRoadSettlementsCollected(List<RoadNetwork.Settlement> stops) => Waystations.RegisterFromStops(stops);
    public readonly WorldEventSystem WorldEvents = new();
    private int _syncedDiplomacyVer = -1;
    public readonly WorldClock EnvClock = new();
    public readonly List<AttackClickPulse> AttackClickPulses = new();
    public readonly FlightSystem Flights = new();

    public readonly List<Squad> Squads = new();
    public readonly Dictionary<int, Squad> SquadById = new();

    // C# events replacing Godot signals (zero Variant boxing)
    public Action<BattleWorld, int, Vector2> MarchVfxRequested;
    public Action<int, Vector2, int> TrackVfxRequested;
    public Action<Vector2, Vector2, bool, bool> ArrowEnvironmentEvent;
    public Action<BattleWorld, int, Vector2, bool> BleedVfxRequested;
    public Action<int, int, int> ImpactVfxRequested;
    public Action<ParleySystem.PendingPrisonerEvent> PrisonersCaptured;
    public event Action<string> TacticalNotice;

    public void PostTacticalNotice(string msg)
    {
        if (!string.IsNullOrEmpty(msg)) TacticalNotice?.Invoke(msg);
    }

    public int TickCount { get; private set; }
    public float SimTime { get; private set; }
    public int AliveCount { get; private set; }
    public int DeadCount { get; private set; }
    public int BlueAlive { get; private set; }
    public int RedAlive { get; private set; }
    public int FrontHits { get; set; }
    public int FlankHits { get; set; }
    public int RearHits { get; set; }
    public float TotalBlueDamageTaken { get; private set; }
    public float TotalRedDamageTaken { get; private set; }
    public bool AiEnabled { get; set; } = true;
    public bool MoraleEnabled { get; set; } = false;
    public bool FogOfWarEnabled { get; set; } = true;
    public bool VeterancyEnabled { get; set; } = true;
    public bool IsSandboxMode { get; set; }
    public Vector2 AvatarMoveInput { get; set; }
    public bool AvatarSprintInput { get; set; }
    private bool _wasAvatarWasdMoving;
    public int SandboxPresetId { get; set; }
    public string SandboxPresetName { get; set; } = string.Empty;
    public string ScenarioTitle { get; set; } = string.Empty;
    public string ScenarioObjective { get; set; } = string.Empty;

    public int LandformVersion { get; private set; } = 1;
    public int TerrainVersion { get; private set; } = 1;
    public int RosterVersion { get; private set; } = 1;
    public int StructureVersion { get; private set; } = 1;
    public readonly Dictionary<string, float> PerfStats = new()
    {
        ["steering_ms"] = 0f,
        ["combat_ms"] = 0f,
        ["nav_ms"] = 0f,
        ["vision_ms"] = 0f,
        ["pack_ms"] = 0f,
        ["copy_ms"] = 0f,
    };

    private int _nextSquadId = 1;
    private bool _deathDirty;
    private bool _spatialDirty = true;
    private int _streamTickCounter;
    private float _meleeBroadSq = 25.0f;
    private float _rangedBroadSq = 1600.0f;
    private readonly List<(int, bool, bool, Vector2, Vector2)> _warmSquads = new();
    private readonly List<(bool, bool, Vector2)> _prepSquads = new();
    private bool _lastEnvFrozen;
    private float _lastEnvVisionMult = 1.0f;
    private float _lastEnvSpeedMult = 1.0f;
    private int _syncedTerrainVer = -1;
    private int _syncedStructVer = -1;
    private int _syncedRoadRev = -1;
    private Rect2I _navChunkRect;
    private readonly HashSet<Vector2I> _requiredChunks = new();
    private readonly HashSet<Vector2I> _activeTerrainCenters = new();
    private Vector4[] _proximityRows = Array.Empty<Vector4>();
    private readonly List<int> _inSqInts = new();
    private float[] _inSqFloats = Array.Empty<float>();
    private byte[] _inSqBytes = Array.Empty<byte>();
    private readonly List<float> _inTrailXy = new();

    private Vector2 _nearestFortCachePos = Vector2.Inf;
    private int _nearestFortCacheVer = -1;
    private NearestFortressInfo _nearestFortCacheRes;

    public BattleWorld(int seedValue = 42)
    {
        Reset(seedValue);
    }

    public void RefreshUnitRanges()
    {
        float maxMelee = 1.65f, maxRanged = 36.0f;
        var types = UnitDefs.RegisteredTypes();
        for (int tid = 0; tid < types.Count; tid++)
        {
            var d = UnitDefs.GetDef(types[tid]);
            if (d == null) continue;
            Kernel.SetUnitStats(tid, d.radius, d.mass, d.speed, d.turn_rate, d.accel,
                d.melee_damage, d.melee_range, d.attack_interval,
                d.ranged_min, d.ranged_max, d.ranged_interval, d.brace_reflect_ratio,
                d.charge_speed_ratio, d.charge_build_dist, d.charge_damage_base,
                d.charge_knockback, d.charge_morale_shock, d.charge_cd,
                d.ranged, d.is_mounted, d.can_climb_walls, d.can_brace, d.has_shield, d.max_hp, d.damage_vs_mounted, d.uses_spear);
            Kernel.SetUnitVisionStats(tid, d.vision_range, d.eye_height);
            maxMelee = MathF.Max(maxMelee, d.melee_range);
            if (d.ranged) maxRanged = MathF.Max(maxRanged, d.ranged_max);
        }
        float meleeBroad = maxMelee + 12.0f;
        float rangedBroad = maxRanged + 16.0f;
        _meleeBroadSq = meleeBroad * meleeBroad;
        _rangedBroadSq = rangedBroad * rangedBroad;
    }

    public bool EnsureUnitType(StringName unitType)
    {
        int tid = UnitDefs.GetTypeId(unitType);
        if (tid < 0) return false;
        if (tid >= Kernel.UnitTypeCount) RefreshUnitRanges();
        return true;
    }

    public void Reset(int seedValue = 42)
    {
        Rng.Seed = (ulong)seedValue;
        Kernel.ClearAll();
        RefreshUnitRanges();
        RoadStream.Reset();
        Feedback.Reset();
        Terrain = new TerrainField();
        WorldGen = null;
        MacroPlanner = null;
        IsInfiniteWorld = false;
        ActivatedMacroCells.Clear();
        Fortresses.Clear();
        ExtraBlocked = Array.Empty<byte>();
        Squads.Clear();
        SquadById.Clear();
        Flights.Reset();
        SquadSystem.ResetAi();
        Logistics.Reset();
        VisionSystem.Reset(Kernel);
        NavGrid.Planner.Invalidate();
        Veterancy.Reset();
        Generals.Reset();
        Diplomacy.ResetDefaults();
        Reputation.Reset();
        Villages.Reset((int)Rng.Seed);
        Waystations.Reset();
        RoadStream.SettlementsCollected -= OnRoadSettlementsCollected;
        RoadStream.SettlementsCollected += OnRoadSettlementsCollected;
        WorldEvents.Reset();
        Discipline.Reset();
        Sanity.Reset();
        Couriers.Reset();
        GrainLogistics.Reset();
        _syncedDiplomacyVer = -1;
        SyncDiplomacyToKernel();
        EnvClock.Reset();
        AttackClickPulses.Clear();
        _lastEnvFrozen = false;
        _lastEnvVisionMult = 1.0f;
        _lastEnvSpeedMult = 1.0f;
        Kernel.SetEnvironmentConditions(1.0f, false, 1.0f);

        TickCount = 0;
        SimTime = 0.0f;
        AliveCount = DeadCount = BlueAlive = RedAlive = 0;
        FrontHits = FlankHits = RearHits = 0;
        TotalBlueDamageTaken = TotalRedDamageTaken = 0.0f;
        _nextSquadId = 1;
        _deathDirty = false;
        _spatialDirty = true;
        _streamTickCounter = 0;
        IsSandboxMode = false;
        AvatarMoveInput = Vector2.Zero;
        AvatarSprintInput = false;
        _wasAvatarWasdMoving = false;
        SandboxPresetId = 0;
        SandboxPresetName = string.Empty;
        ScenarioTitle = string.Empty;
        ScenarioObjective = string.Empty;
        MarkTerrainDirty();
        StructureVersion++;
        _syncedTerrainVer = -1;
        _syncedStructVer = -1;
        _syncedRoadRev = -1;
        _navChunkRect = new Rect2I();
        _activeTerrainCenters.Clear();
        _nearestFortCacheVer = -1;
        _encountersEnabled = false;
        _encounterSquads.Clear();
        _encounterCleared.Clear();
        _encounterLoadedCells.Clear();
        PendingEncounterChunks.Clear();
    }

    public void BeginPerfFrame()
    {
        PerfStats["steering_ms"] = 0f;
        PerfStats["combat_ms"] = 0f;
        PerfStats["nav_ms"] = 0f;
        PerfStats["vision_ms"] = 0f;
        PerfStats["pack_ms"] = 0f;
        PerfStats["copy_ms"] = 0f;
    }

    public void MarkTerrainDirty() { TerrainVersion++; LandformVersion++; }
    public void MarkStructureDirty() => StructureVersion++;
    public void MarkDeathDirty() => _deathDirty = true;

    public void SetTerrain(TerrainField newTerrain)
    {
        Terrain = newTerrain ?? new TerrainField();
        MarkTerrainDirty();
        DoNavGridRebuild();
    }

    public void DoNavGridRebuild(Vector2? customOrigin = null, int customW = -1, int customH = -1)
    {
        ulong t0 = Time.GetTicksUsec();
        if (IsInfiniteWorld && Terrain.FieldMode == TerrainField.Mode.InfiniteStream)
        {
            int w = customW > 1 ? customW : NavGrid.StreamWindowCells;
            int h = customH > 1 ? customH : NavGrid.StreamWindowCells;
            var orig = customOrigin ?? new Vector2(-(w - 1) * TerrainField.ChunkCellSize * 0.5f, -(h - 1) * TerrainField.ChunkCellSize * 0.5f);
            var sqMeta = new List<(bool, bool, Vector2)>(Squads.Count);
            foreach (var sq in Squads) sqMeta.Add((sq.SimActive, sq.SoldierIds.Count > 0, sq.AnchorPos));
            RoadStream.Prepare(Terrain, orig, w, h, sqMeta, false);
            SyncTerrainChunksToKernel(orig, w, h);
        }
        else
        {
            SyncFixedTerrainToKernel();
        }
        SyncFortressesToKernel();
        SyncDiplomacyToKernel();
        NavGrid.Rebuild(Terrain, ExtraBlocked, Fortresses, Kernel, customOrigin, customW, customH);
        NavGrid.BuiltTerrainVersion = TerrainVersion;
        NavGrid.BuiltStructureVersion = StructureVersion;
        PerfStats["nav_ms"] = PerfStats.GetValueOrDefault("nav_ms") + (Time.GetTicksUsec() - t0) / 1000.0f;
    }

    private void SyncFixedTerrainToKernel()
    {
        Kernel.SyncTerrainBridges(Terrain);
        if (_syncedTerrainVer == TerrainVersion) return;
        Kernel.SyncTerrainFixed(TerrainVersion, Terrain.IsFlat, Terrain.Origin, Terrain.CellSize,
            Terrain.Width, Terrain.Height, Terrain.HeightGrid, Terrain.WaterDepthGrid, Terrain.WaterFlowGrid);
        _syncedTerrainVer = TerrainVersion;
    }

    private void SyncTerrainChunksToKernel(Vector2 navOrigin, int navW, int navH)
    {
        Kernel.SyncTerrainBridges(Terrain);
        if (_syncedTerrainVer != TerrainVersion)
        {
            Kernel.SyncTerrainInfiniteHeader(TerrainVersion, Terrain.IsFlat);
            _syncedTerrainVer = TerrainVersion;
        }
        var lo = TerrainField.WorldToChunkCoord(navOrigin - Vector2.One * 4.0f);
        var hi = TerrainField.WorldToChunkCoord(navOrigin + new Vector2(navW - 1, navH - 1) * TerrainField.ChunkCellSize + Vector2.One * 4.0f);
        _navChunkRect = new Rect2I(lo, hi - lo + Vector2I.One);
        var required = _requiredChunks;
        required.Clear();
        for (int cy = _navChunkRect.Position.Y; cy < _navChunkRect.End.Y; cy++)
            for (int cx = _navChunkRect.Position.X; cx < _navChunkRect.End.X; cx++)
                required.Add(new Vector2I(cx, cy));
        foreach (var c in _activeTerrainCenters) required.Add(c);

        Kernel.TerrainFieldInternal.RetainChunks(required);
        foreach (var coord in required)
        {
            bool added = !Kernel.HasTerrainChunk(coord.X, coord.Y);
            if (added)
            {
                var chunk = Terrain.GetOrGenerateChunk(coord);
                Kernel.PutTerrainChunk(coord.X, coord.Y, chunk.Origin, chunk.HeightGrid, chunk.WaterDepthGrid, chunk.WaterFlowGrid);
            }
            if (added || _syncedRoadRev != Terrain.RoadRevision)
            {
                Terrain.RoadMasks.TryGetValue(coord, out var mask);
                if (mask != null || !added)
                    Kernel.PutRoadMask(coord.X, coord.Y, mask != null ? mask.GetData() : Array.Empty<byte>());
            }
        }
        _syncedRoadRev = Terrain.RoadRevision;
    }

    private void SyncFortressesToKernel()
    {
        if (_syncedStructVer == StructureVersion) return;
        Fortresses.SyncToKernel(Kernel, StructureVersion);
        _syncedStructVer = StructureVersion;
    }

    private bool EnsureStreamNavCovers(Vector2 focus, bool forceRebuild)
    {
        if (!IsInfiniteWorld || Terrain.FieldMode != TerrainField.Mode.InfiniteStream) return false;
        var desired = NavGrid.Planner.Recenter(focus, NavGrid.WindowCenter, NavGrid.StreamRecenterDist, forceRebuild || !NavGrid.IsStreamingWindow);
        if (!desired.IsFinite()) return false;
        // A vision update may ask to recenter just after an order was queued.
        // Keep the valid window until new ground arrives, without competing
        // with an explicit order for the terrain worker.
        if (!forceRebuild && NavGrid.IsStreamingWindow &&
            (NavGrid.Planner.HasDeferredOrders || NavGrid.Planner.PublishedOrderThisTick(TickCount) ||
             !RoadStream.EnsureOrderGround(Terrain, NavGrid.Planner.GroundWindow(desired)))) return false;
        DoNavGridRebuild(desired, NavGrid.StreamWindowCells, NavGrid.StreamWindowCells);
        return true;
    }

    public void EnsureNavGridReady()
    {
        bool dirty = NavGrid.BuiltTerrainVersion != TerrainVersion || NavGrid.BuiltStructureVersion != StructureVersion;
        if (IsInfiniteWorld && Terrain.FieldMode == TerrainField.Mode.InfiniteStream)
            EnsureStreamNavCovers(ComputeBlueFocusCenter(), dirty);
        else if (dirty)
            DoNavGridRebuild();
    }

    public void EnsureNavGridCoversOrder(Vector2 startPos, Vector2 goalPos)
    {
        if (!IsInfiniteWorld || Terrain.FieldMode != TerrainField.Mode.InfiniteStream) { EnsureNavGridReady(); return; }
        bool dirty = NavGrid.BuiltTerrainVersion != TerrainVersion || NavGrid.BuiltStructureVersion != StructureVersion || !NavGrid.IsStreamingWindow;
        var desired = NavGrid.Planner.OriginForOrder(startPos, goalPos, NavGrid.Origin, dirty, c => Terrain.Chunks.ContainsKey(c));
        if (desired.IsFinite())
        {
            DoNavGridRebuild(desired, NavGrid.StreamWindowCells, NavGrid.StreamWindowCells);
            NavGrid.Planner.NotifyOrderRebuild(TickCount);
        }
    }

    private Vector2 ComputeBlueFocusCenter()
    {
        var anchors = new List<Vector3>(Squads.Count);
        foreach (var sq in Squads)
        {
            if (sq.Faction != 0 || GetSquadAliveCount(sq.Id) <= 0) continue;
            bool moving = sq.HasLongGoal || sq.PathIndex < sq.PathWaypoints.Length
                || sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) > 1.0f;
            anchors.Add(new Vector3(sq.AnchorPos.X, sq.AnchorPos.Y, moving ? 1.0f : 0.0f));
        }
        return anchors.Count > 0 ? NavGrid.Planner.Focus(anchors.ToArray()) : Vector2.Zero;
    }

    private Vector2[] GateRoute(Vector2 origin, Vector2 goal, int faction) =>
        (!Fortresses.IsEmpty() && !NavGrid.IsTrivialFlat) ? Kernel.FriendlyGateRoute(origin, goal, faction) : Array.Empty<Vector2>();

    public Vector2[] TimedFindPath(Vector2 startWorld, Vector2 goalWorld, bool isMounted = false)
    {
        ulong t0 = Time.GetTicksUsec();
        var pts = NavGrid.FindPath(startWorld, goalWorld, isMounted);
        PerfStats["nav_ms"] = PerfStats.GetValueOrDefault("nav_ms") + (Time.GetTicksUsec() - t0) / 1000.0f;
        return pts;
    }

    public float GetEffectiveHeight(Vector2 pos)
    {
        float th = Terrain.GetHeight(pos);
        return Fortresses.IsEmpty() ? th : Fortresses.GetEffectiveHeight(pos, th);
    }

    public bool IsBlockedByClosedGate(Vector2 pos, int moverFaction = 0) =>
        !Fortresses.IsEmpty() && Fortresses.IsBlockedByClosedGate(pos, moverFaction);

    public bool IsOnWallTop(Vector2 pos) => !Fortresses.IsEmpty() && Fortresses.IsOnWallTop(pos);

    public (bool OnRamp, bool IsLadder, int RampId) IsOnRampOrLadder(Vector2 pos) =>
        Fortresses.IsEmpty() ? (false, false, -1) : Fortresses.IsOnRampOrLadder(pos);

    public bool IsPointTraversable(Vector2 pos, int moverFaction = 0)
    {
        if (!Terrain.IsPassable(pos)) return false;
        if (!Fortresses.IsEmpty() && Fortresses.IsBlockedByClosedGate(pos, moverFaction)) return false;
        return true;
    }

    public bool CanStepBetween(Vector2 a, Vector2 b, bool isMounted = false, int moverFaction = 0)
    {
        if (!Terrain.IsPassable(a) || !Terrain.IsPassable(b)) return false;
        if (Terrain.FieldMode == TerrainField.Mode.InfiniteStream && Kernel.TerrainFieldInternal.IsResidentAt(a.X, a.Y))
        {
            if (!Kernel.TerrainFieldInternal.IsGroundSegmentPassable(a.X, a.Y, b.X, b.Y)) return false;
        }
        if (Fortresses.IsEmpty()) return true;
        if (!Fortresses.IsNearAnyFortress(a) && !Fortresses.IsNearAnyFortress(b)) return true;
        bool topA = Fortresses.IsOnWallTop(a), topB = Fortresses.IsOnWallTop(b);
        bool gateA = topA && Fortresses.IsFriendlyGate(a, moverFaction);
        bool gateB = topB && Fortresses.IsFriendlyGate(b, moverFaction);
        if (isMounted && (Fortresses.IsOnRamp(b, 0.35f) || (topB && !gateB) || (topA && !gateA))) return false;
        float groundA = Terrain.GetHeight(a), groundB = Terrain.GetHeight(b);
        // The gatehouse is both a walkway and a faction-specific ground passage.
        if ((gateA || gateB) && (!topA || gateA) && (!topB || gateB))
            return MathF.Abs(groundA - groundB) <= NavGrid.MaxStepHeight;
        if (topA != topB && (Fortresses.IsBlockedByClosedGate(a, moverFaction) ||
                            Fortresses.IsBlockedByClosedGate(b, moverFaction))) return false;
        float dh = MathF.Abs(Fortresses.GetEffectiveHeight(a, groundA) - Fortresses.GetEffectiveHeight(b, groundB));
        if (dh <= NavGrid.MaxStepHeight) return true;
        return !isMounted && dh <= NavGrid.RampMaxStepHeight && (Fortresses.IsOnRamp(a, 0.35f) || Fortresses.IsOnRamp(b, 0.35f));
    }

    public Vector2 GetBlockingNormal(Vector2 fromPos, Vector2 blockedPos)
    {
        if (!Fortresses.IsEmpty() && (Fortresses.IsNearAnyFortress(fromPos) || Fortresses.IsNearAnyFortress(blockedPos)))
            return Fortresses.GetWallBlockingNormal(fromPos, blockedPos);
        return Terrain.GetImpassableNormal(blockedPos);
    }

    public int DeployLadderForSquad(int squadId)
    {
        if (Fortresses.IsEmpty()) return -1;
        int lid = Fortresses.DeployLadderForSquad(this, squadId);
        if (lid >= 0) EnsureNavGridReady();
        return lid;
    }

    public void OnStructureBreached(FortressSystem.WallSegment seg)
    {
        if (seg == null) return;
        MarkStructureDirty();
        if (MoraleEnabled) MoraleSystem.OnWallBreached(this, seg);
        EnsureNavGridReady();
    }

    public Squad GetSquad(int squadId) => SquadById.TryGetValue(squadId, out var sq) ? sq : null;

    public Squad CreateEmptySquad(int faction, Vector2 origin, float facing, int cols = 10, float spacing = 1.6f)
    {
        var sq = new Squad
        {
            Id = _nextSquadId++,
            SimIndex = Squads.Count,
            Faction = faction,
            AnchorPos = origin,
            AnchorFacing = facing,
            TargetPos = origin,
            TargetFacing = facing,
            FinalFacing = facing,
            Cols = Math.Max(1, cols),
            Spacing = spacing,
            DensityPreset = NearestDensityPreset(spacing),
            AnchorTrail = new[] { origin },
        };
        Squads.Add(sq);
        SquadById[sq.Id] = sq;
        return sq;
    }

    public void RemoveSquad(Squad sq)
    {
        if (sq == null || !SquadById.ContainsKey(sq.Id)) return;
        Kernel.NavGridInternal.RemoveSquadFlowField(sq.Id);
        NavGrid.Planner.CancelDeferredOrder(sq.Id);
        SquadSystem.ForgetAiSquad(sq.Id);
        SquadById.Remove(sq.Id);
        int idx = sq.SimIndex;
        if (idx >= 0 && idx < Squads.Count && Squads[idx] == sq)
        {
            int lastIdx = Squads.Count - 1;
            if (idx != lastIdx)
            {
                var moved = Squads[lastIdx];
                Squads[idx] = moved;
                moved.SimIndex = idx;
                foreach (int sid in moved.SoldierIds) Kernel.SquadSimIndexArr[sid] = idx;
            }
            Squads.RemoveAt(lastIdx);
        }
        sq.SimIndex = -1;
    }

    public Vector2 GetPlayerArmyCenter()
    {
        var sum = Vector2.Zero;
        int cnt = 0;
        foreach (var sq in Squads)
        {
            if (sq.Faction != FactionDefs.Player) continue;
            int a = GetSquadAliveCount(sq.Id);
            if (a <= 0) continue;
            sum += GetSquadCentroid(sq.Id) * a;
            cnt += a;
        }
        return cnt > 0 ? sum / cnt : Vector2.Zero;
    }

    public void CleanupEmptySquads()
    {
        for (int i = Squads.Count - 1; i >= 0; i--)
        {
            var sq = Squads[i];
            if (GetSquadAliveCount(sq.Id) <= 0)
            {
                if (sq.Faction != FactionDefs.Player && Diplomacy.IsHostile(FactionDefs.Player, sq.Faction)
                    && sq.SoldierIds.Count >= 8 && PrisonersCaptured != null)
                {
                    // Award victory renown and offer post-battle prisoner handling if player troops are nearby
                    bool playerNear = false;
                    foreach (var psq in Squads)
                    {
                        if (psq.Faction == FactionDefs.Player && GetSquadAliveCount(psq.Id) > 0
                            && psq.AnchorPos.DistanceSquaredTo(sq.AnchorPos) <= 48.0f * 48.0f)
                        {
                            playerNear = true;
                            break;
                        }
                    }
                    if (playerNear)
                    {
                        Reputation.AddRenown(Math.Clamp(sq.SoldierIds.Count * 0.14f, 1.5f, 5.0f));
                        int capCount = Math.Clamp(sq.SoldierIds.Count / 4, 2, 10);
                        PrisonersCaptured.Invoke(new ParleySystem.PendingPrisonerEvent
                        {
                            Faction = sq.Faction,
                            UnitType = sq.UnitType == UnitDefs.Mixed ? UnitDefs.Infantry : sq.UnitType,
                            Count = capCount,
                            Pos = sq.AnchorPos,
                        });
                    }
                }
                foreach (int sid in sq.SoldierIds) Kernel.WorldSquadIdArr[sid] = -1;
                RemoveSquad(sq);
            }
        }
    }

    public Squad SpawnSquad(int faction, StringName unitType, int count, Vector2 origin, float facing,
        int cols = 10, float spacingX = 1.6f, float spacingY = 1.6f)
    {
        if (count <= 0 || !EnsureUnitType(unitType)) return null;
        var sq = CreateEmptySquad(faction, origin, facing, cols, spacingX);
        sq.UnitType = unitType;
        var slots = SquadSystem.GenerateGridSlots(count, cols, spacingX, spacingY);
        sq.FormationSlots = slots;
        SpawnRoster(sq, unitType, count, origin, facing, slots.ToArray(), false);
        sq.PeakLivingCount = count;
        SquadSystem.SyncTargetComposition(this, sq);
        return sq;
    }

    public int SpawnSingleSoldierIntoSquad(Squad sq, StringName unitType, Vector2 worldPos, float facing, Vector2 slotOffset)
    {
        if (sq == null || GetSquad(sq.Id) != sq || !EnsureUnitType(unitType)) return -1;
        return SpawnRoster(sq, unitType, 1, worldPos, facing, new[] { slotOffset }, true)[0];
    }

    public void RefreshPopulation()
    {
        var pop = Kernel.Population;
        BlueAlive = pop.X;
        RedAlive = pop.Y;
        AliveCount = BlueAlive + RedAlive;
        DeadCount = pop.Z;
    }

    private int[] SpawnRoster(Squad sq, StringName unitType, int count, Vector2 origin, float facing, Vector2[] slots, bool reinforcement)
    {
        int typeId = UnitDefs.GetTypeId(unitType);
        var def = UnitDefs.GetDef(unitType);
        var cooldowns = new float[count];
        for (int i = 0; i < count; i++)
            cooldowns[i] = Rng.RandfRange(0.0f, def.ranged ? def.ranged_interval * 0.5f : def.attack_interval * 0.5f);
        bool spotted = sq.Faction == 0 || !FogOfWarEnabled;
        long[] handles = Kernel.SpawnSoldiers(sq.Faction, sq.SimIndex, typeId, origin, facing, slots, cooldowns, spotted, reinforcement);
        var ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            int sid = unchecked((int)handles[i]);
            ids[i] = sid;
            Kernel.WorldSquadIdArr[sid] = sq.Id;
            if (!reinforcement) sq.SoldierIds.Add(sid);
        }
        RefreshPopulation();
        RosterVersion++;
        _spatialDirty = true;
        return ids;
    }

    private void RetireRoster(IReadOnlyList<int> ids)
    {
        var handles = new long[ids.Count];
        for (int i = 0; i < ids.Count; i++) handles[i] = Kernel.HandlesArr[ids[i]];
        Kernel.RetireSoldiers(handles);
        RefreshPopulation();
        RosterVersion++;
    }

    public void SetSquadFormationSlots(int squadId, IReadOnlyList<Vector2> slots)
    {
        var sq = GetSquad(squadId);
        if (sq != null) SquadSystem.ApplyFormationSlots(this, sq, slots);
    }

    public void StampVisualOrder(Squad squad)
    {
        if (squad == null) return;
        squad.VisualOrderAt = SimTime;
        var d = squad.TargetPos - squad.AnchorPos;
        squad.VisualOrderDir = d.LengthSquared() > 0.04f ? d.Normalized() : Vector2.FromAngle(squad.FinalFacing);
    }

    public void StampAttackPulse(Vector2 pos, bool isSiege = false)
    {
        float now = Time.GetTicksMsec() * 0.001f;
        AttackClickPulses.Add(new AttackClickPulse(pos, now, isSiege));
        while (AttackClickPulses.Count > 12) AttackClickPulses.RemoveAt(0);
    }

    public void IssueSquadMoveOrder(int squadId, Vector2 targetPos, float targetFacing,
        bool forceMarch = false, bool append = false, bool rallyMode = false,
        bool preservePending = false, bool forceFormation = false, bool preserveStandingOrder = false,
        bool sprint = false, bool fromDeferred = false, bool keepFormationMarch = false,
        Vector2[] customWallSlots = null)
    {
        var sq = GetSquad(squadId);
        if (sq == null) return;
        int aliveCnt = GetSquadAliveCount(squadId);
        if (aliveCnt <= 0) return;
        if (sq.IsSleeping) FieldOrders.WakeFromSleep(this, sq, panicked: false);
        if (sprint)
        {
            forceMarch = true;
            if (!StaminaSystem.CanStartSprint(sq) && !sq.Sprint)
                sprint = false;
        }
        bool hasPath = sq.PathIndex < sq.PathWaypoints.Length;
        if (append)
        {
            // Only concatenate compatible ordinary waypoints. A patrol endpoint or a change
            // in movement mode must complete before the next leg replaces the active order.
            bool separateLeg = sq.AttackId >= 0 || sq.ForceMarch || sq.HasLongGoal
                || NavGrid.Planner.IsOrderDeferred(sq.Id)
                || (hasPath && (sq.ResumeOrderKind != OrderKind.Hold || forceMarch || sprint
                    || rallyMode != sq.RallyMarch || forceFormation != sq.ForceFormation
                    || (IsInfiniteWorld && !NavGrid.IsPointInsideWindow(targetPos, 4.0f))));
            if (sq.Orders.QueueMove(targetPos, targetFacing, forceMarch, rallyMode, separateLeg, forceFormation, sprint))
                return;
            append = hasPath;
        }
        if (aliveCnt < sq.SoldierIds.Count) SquadSystem.CompactLivingFormation(this, sq);

        var sqCentroid = sq.RallyMarch ? GetSquadCentroid(squadId) : sq.AnchorPos;
        if (sq.RallyMarch && sq.AnchorPos.DistanceSquaredTo(sqCentroid) > 25.0f && IsPointTraversable(sqCentroid))
            sq.AnchorPos = sqCentroid;

        sq.RouteFailed = false;
        if (!append && !preservePending)
        {
            if (!preserveStandingOrder) FieldOrders.ClearStandingOrder(sq);
            sq.ProgressOrigin = Vector2.Inf;
            sq.Retried = false;
            sq.AttackId = -1;
            sq.AttackOffset = Vector2.Zero;
            sq.GuideEnemyId = -1;
        }

        // A new path can also be an internal continuation of a patrol, guard or pursuit.
        var marchKind = forceMarch ? OrderKind.ForceMove
            : sq.AttackId >= 0 ? OrderKind.AttackTarget
            : sq.ResumeOrderKind is OrderKind.Patrol or OrderKind.Guard ? sq.ResumeOrderKind : OrderKind.Move;
        sq.HoldPosition = false;
        if (IsInfiniteWorld && sq.Faction != 0)
        {
            if (!NavGrid.IsPointInsideWindow(sq.AnchorPos, 2.0f))
            {
                if (TryIssueOutOfWindowAiStep(sq, targetPos, targetFacing, forceMarch, sprint, marchKind, preservePending))
                    return;
                FieldOrders.Halt(this, sq, false);
                return;
            }
            if (NavGrid.BuiltTerrainVersion != TerrainVersion || NavGrid.BuiltStructureVersion != StructureVersion) EnsureNavGridReady();
        }
        else
        {
            if (IsInfiniteWorld && Terrain.FieldMode == TerrainField.Mode.InfiniteStream && !append && !fromDeferred)
            {
                bool dirty = NavGrid.BuiltTerrainVersion != TerrainVersion || NavGrid.BuiltStructureVersion != StructureVersion || !NavGrid.IsStreamingWindow;
                if (NavGrid.Planner.ShouldDeferOrder(TickCount, sq.AnchorPos, targetPos, NavGrid.Origin, dirty, Terrain))
                {
                    if (!preservePending) sq.Orders.Cancel();
                    float wfDef = Mathf.Wrap(targetFacing, -MathF.PI, MathF.PI);
                    sq.PathWaypoints = Array.Empty<Vector2>(); sq.PathIndex = 0; sq.FinalQueuedLegIndex = -1;
                    sq.AnchorDetour = Array.Empty<Vector2>(); sq.AnchorDetourIndex = 0;
                    sq.UseFlowMarch = false; sq.FlowField = null; sq.HasLongGoal = false;
                    sq.TargetPos = sq.AnchorPos;
                    sq.RallyMarch = rallyMode; sq.ForceMarch = forceMarch; sq.Sprint = sprint;
                    sq.FinalFacing = wfDef; sq.TargetFacing = wfDef;
                    sq.OrderKind = marchKind;
                    sq.ForceFormation = forceFormation;
                    sq.IdleSleep = false; sq.SettleChecks = 0;
                    foreach (int sidDef in sq.SoldierIds) Kernel.BeginMarchDirect(sidDef, forceMarch);
                    NavGrid.Planner.EnqueueDeferredOrder(sq.Id, sq.AnchorPos, targetPos, wfDef, forceMarch, rallyMode, sprint);
                    return;
                }
            }
            NavGrid.Planner.CancelDeferredOrder(sq.Id);
            EnsureNavGridCoversOrder(sq.AnchorPos, targetPos);
        }

        bool groundOnly = true;
        foreach (int sid in sq.SoldierIds)
            if (Kernel.AliveArr[sid] != 0 && Kernel.CanUnitClimbWalls(Kernel.UnitTypeIdArr[sid])) { groundOnly = false; break; }

        var effectiveTarget = targetPos;
        int siegeWallId = -1;
        if (!Fortresses.IsEmpty())
        {
            var hitSeg = Fortresses.GetWallAtPoint(targetPos, 0.6f);
            if (hitSeg != null && !hitSeg.IsBreached && !hitSeg.IsGateOpen && hitSeg.Faction != sq.Faction)
            {
                if (hitSeg.Kind == FortressSystem.KindGate && !IsOnWallTop(sq.AnchorPos))
                {
                    siegeWallId = hitSeg.Id;
                    effectiveTarget = hitSeg.ClosestPointOnSurface(targetPos) + hitSeg.OutwardNormal * 1.4f;
                    rallyMode = true;
                }
                else if (!IsOnWallTop(sq.AnchorPos))
                {
                    bool canClimbWall = !groundOnly && (NavGrid.AreSameRegion(sq.AnchorPos, targetPos) || Fortresses.FortressHasLadder(hitSeg.FortressId));
                    if (!canClimbWall)
                    {
                        siegeWallId = hitSeg.Id;
                        effectiveTarget = hitSeg.ClosestPointOnSurface(targetPos) + hitSeg.OutwardNormal * 1.4f;
                        rallyMode = true;
                    }
                }
            }
        }

        float wrappedFacing = Mathf.Wrap(targetFacing, -MathF.PI, MathF.PI);
        Vector2[] appliedWallSlots = null;
        bool destOnWall = !Fortresses.IsEmpty() && !rallyMode && siegeWallId < 0 && !groundOnly && IsOnWallTop(effectiveTarget);
        if (destOnWall)
        {
            if (customWallSlots != null && customWallSlots.Length > 0)
            {
                appliedWallSlots = customWallSlots;
                SquadSystem.ApplyWallFormationSlots(this, sq, appliedWallSlots, effectiveTarget, wrappedFacing);
            }
            else
            {
                var wallPrev = SquadSystem.BuildWallDeployPreview(this, effectiveTarget, wrappedFacing, aliveCnt, sq.Spacing);
                if (wallPrev.Valid && wallPrev.WorldSlots.Length > 0)
                {
                    effectiveTarget = wallPrev.Center;
                    if (float.IsFinite(wallPrev.AdaptedFacing))
                        wrappedFacing = Mathf.Wrap(wallPrev.AdaptedFacing, -MathF.PI, MathF.PI);
                    appliedWallSlots = wallPrev.WorldSlots;
                    SquadSystem.ApplyWallFormationSlots(this, sq, appliedWallSlots, effectiveTarget, wrappedFacing);
                }
            }
            forceFormation = true;
        }
        else if (sq.UsingWallFormation && !append)
        {
            sq.UsingWallFormation = false;
            var liveIds = new List<int>(sq.SoldierIds.Count);
            foreach (int sidW in sq.SoldierIds)
                if (Kernel.AliveArr[sidW] != 0) liveIds.Add(sidW);
            if (liveIds.Count > 0)
                SquadSystem.RebuildSquadFormation(this, sq, liveIds);
        }
        if (append && sq.PathWaypoints.Length > sq.PathIndex)
        {
            var tailOrigin = sq.PathWaypoints[^1];
            var extraPts = (!Fortresses.IsEmpty() && siegeWallId < 0) ? GateRoute(tailOrigin, effectiveTarget, sq.Faction) : Array.Empty<Vector2>();
            if (extraPts.Length == 0) extraPts = TimedFindPath(tailOrigin, effectiveTarget, groundOnly);
            if (extraPts.Length == 0)
            {
                sq.RouteFailed = true; sq.FailedGoal = targetPos; sq.GuideIssuedAt = Time.GetTicksMsec() * 0.001f;
                return;
            }
            var combined = new Vector2[sq.PathWaypoints.Length + extraPts.Length];
            Array.Copy(sq.PathWaypoints, 0, combined, 0, sq.PathWaypoints.Length);
            Array.Copy(extraPts, 0, combined, sq.PathWaypoints.Length, extraPts.Length);
            sq.FinalQueuedLegIndex = sq.PathWaypoints.Length;
            sq.PathWaypoints = combined;
            sq.TargetPos = combined[^1];
            sq.RallyMarch = rallyMode; sq.SiegeTargetWallId = siegeWallId;
            sq.FinalFacing = wrappedFacing; sq.TargetFacing = wrappedFacing; sq.ForceMarch = forceMarch; sq.Sprint = sprint;
            foreach (int sidA in sq.SoldierIds)
            {
                if (Kernel.AliveArr[sidA] != 0) { Kernel.RallyParkedArr[sidA] = 0; Kernel.AllyBypassSideArr[sidA] = 0; }
            }
            sq.UseFlowMarch = false; sq.FlowField = null;
            return;
        }

        bool keepColumnTrail = PrepareColumnForNewOrder(sq, effectiveTarget);
        float flowDistThresh = rallyMode ? 8.0f : 14.0f;
        bool nearFortOrder = !Fortresses.IsEmpty() && (Fortresses.IsNearAnyFortress(sq.AnchorPos, 6.0f) || Fortresses.IsNearAnyFortress(effectiveTarget, 6.0f));
        if (nearFortOrder && siegeWallId < 0 && !destOnWall && !IsOnWallTop(sq.AnchorPos) && !IsOnWallTop(effectiveTarget))
        {
            // Automatically open the nearest intact friendly gate whenever a friendly ground squad
            // crosses its own fortress perimeter and the NavGrid is currently disconnected (prevents
            // FlowField region-redirect from dumping squads into the nearest inner wall corner!).
            foreach (var f in Fortresses.Fortresses)
            {
                if (f.IsCamp) continue;
                if (f.OwnerFaction != sq.Faction && !Diplomacy.IsAllied(f.OwnerFaction, sq.Faction)) continue;
                bool startIn = f.ContainsInterior(sq.AnchorPos);
                bool goalIn = f.ContainsInterior(effectiveTarget);
                if (startIn == goalIn) continue;
                if (!NavGrid.IsTrivialFlat && NavGrid.IsPointInsideWindow(sq.AnchorPos, 4.0f) && NavGrid.IsPointInsideWindow(effectiveTarget, 4.0f)
                    && NavGrid.AreSameRegion(sq.AnchorPos, effectiveTarget, groundOnly))
                    break;
                FortressSystem.WallSegment bestGate = null;
                float bestGateSq = float.PositiveInfinity;
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = Fortresses.WallSegments[segId];
                    if (seg.Kind != FortressSystem.KindGate || seg.IsBreached) continue;
                    if (seg.Faction != sq.Faction && !Diplomacy.IsAllied(seg.Faction, sq.Faction)) continue;
                    float dSq = sq.AnchorPos.DistanceSquaredTo(seg.Center);
                    if (dSq < bestGateSq) { bestGateSq = dSq; bestGate = seg; }
                }
                if (bestGate != null)
                {
                    if (Fortresses.SetGateOpen(this, bestGate, true, holdSec: 12.0f))
                        EnsureNavGridReady();
                }
                break;
            }
        }
        bool nearObsOrder = false;
        if (keepFormationMarch) forceFormation = true;
        sq.KeepFormationMarch = keepFormationMarch;
        sq.SettledReordered = false;
        if (!NavGrid.IsTrivialFlat && NavGrid.NearObstacle.Length == NavGrid.Width * NavGrid.Height)
        {
            var gS = NavGrid.WorldToGrid(sq.AnchorPos);
            var gT = NavGrid.WorldToGrid(effectiveTarget);
            nearObsOrder = NavGrid.NearObstacle[gS.Y * NavGrid.Width + gS.X] != 0 || NavGrid.NearObstacle[gT.Y * NavGrid.Width + gT.X] != 0;
        }
        bool openForRigidMarch = keepFormationMarch && !nearFortOrder && !nearObsOrder && siegeWallId < 0
            && IsOpenCorridorClear(sq.AnchorPos, effectiveTarget, sq.Faction);
        bool wantFlow = !openForRigidMarch && !NavGrid.IsTrivialFlat && !(groundOnly && nearFortOrder) && (
            sq.AnchorPos.DistanceTo(effectiveTarget) > flowDistThresh || nearFortOrder || nearObsOrder
            || (!Fortresses.IsEmpty() && IsOnWallTop(sq.AnchorPos) != IsOnWallTop(effectiveTarget))
            || !IsOpenCorridorClear(sq.AnchorPos, effectiveTarget));

        NavGrid.FlowField activeFf = null;
        var pts = (nearFortOrder && siegeWallId < 0) ? GateRoute(sq.AnchorPos, effectiveTarget, sq.Faction) : Array.Empty<Vector2>();
        // A short straight open march needs neither an A* search nor two window-sized
        // flow buffers. Preserve cost-aware routes on roads, slopes, water and at forts.
        if (pts.Length == 0 && !nearFortOrder && !nearObsOrder && !rallyMode &&
            siegeWallId < 0 && DirectMarchClear(sq, effectiveTarget))
        {
            NavGrid.LastGoalClampedToWindow = false;
            NavGrid.LastNodesExpanded = 0;
            pts = new[] { effectiveTarget };
        }
        if (wantFlow && pts.Length == 0)
        {
            activeFf = BuildSquadFlowField(sq, effectiveTarget);
            if (activeFf != null && activeFf.GoalIdx != -1)
            {
                if (activeFf.CsOwnerSquadId >= 0)
                {
                    Kernel.NavGridInternal.AliasSquadFlowField(sq.Id, activeFf.CsOwnerSquadId);
                    pts = Kernel.ExtractFlowPath(activeFf.CsOwnerSquadId, sq.AnchorPos);
                }
            }
        }
        if (pts.Length == 0) { pts = TimedFindPath(sq.AnchorPos, effectiveTarget, groundOnly); activeFf = null; }

        if (pts.Length == 0)
        {
            if ((!NavGrid.IsStreamingWindow || NavGrid.IsPointInsideWindow(effectiveTarget, 0.0f)) && IsOpenCorridorClear(sq.AnchorPos, effectiveTarget, sq.Faction))
                pts = new[] { effectiveTarget };
            else
            {
                FieldOrders.Halt(this, sq, !preservePending);
                sq.RouteFailed = true; sq.FailedGoal = targetPos; sq.GuideIssuedAt = Time.GetTicksMsec() * 0.001f;
                return;
            }
        }
        else if (IsInfiniteWorld && pts.Length == 1 && pts[0].DistanceSquaredTo(sq.AnchorPos) < 4.0f
            && !NavGrid.IsPointInsideWindow(effectiveTarget, 12.0f)
            && effectiveTarget.DistanceSquaredTo(sq.AnchorPos) > 36.0f && IsPointTraversable(effectiveTarget))
        {
            var legPt = sq.AnchorPos + (effectiveTarget - sq.AnchorPos).Normalized() * MathF.Min(48.0f, sq.AnchorPos.DistanceTo(effectiveTarget));
            if (IsOpenCorridorClear(sq.AnchorPos, legPt, sq.Faction)) { pts = new[] { legPt }; activeFf = null; }
        }

        if (!preservePending) sq.Orders.Cancel();
        sq.PathStartPos = sq.AnchorPos;
        sq.PathWaypoints = pts;
        sq.AnchorDetour = Array.Empty<Vector2>(); sq.AnchorDetourIndex = 0;
        sq.AnchorBlockedTime = 0.0f; sq.AnchorRepathDelay = 0.0f;
        sq.RallyMarch = rallyMode; sq.SiegeTargetWallId = siegeWallId;
        sq.PathIndex = 0; sq.FinalQueuedLegIndex = -1;
        if (!keepColumnTrail) sq.AnchorTrail = new[] { sq.AnchorPos };
        sq.TargetPos = pts[^1];
        sq.FinalFacing = wrappedFacing; sq.TargetFacing = wrappedFacing;
        sq.ForceMarch = forceMarch; sq.Sprint = sprint; sq.ForceFormation = forceFormation;
        sq.OrderKind = marchKind;
        sq.IdleSleep = false; sq.SettleChecks = 0;

        if (appliedWallSlots != null && appliedWallSlots.Length > 0)
        {
            sq.OrderPreviewValid = true;
            sq.OrderPreviewSlots = appliedWallSlots;
        }
        else if (sq.Faction == 0 && !rallyMode && siegeWallId == -1)
        {
            var livingLocal = new List<Vector2>(sq.SoldierIds.Count);
            foreach (int sidP in sq.SoldierIds)
                if (Kernel.AliveArr[sidP] != 0) livingLocal.Add(new Vector2(Kernel.SlotOffXArr[sidP], Kernel.SlotOffYArr[sidP]));
            var destP = (IsInfiniteWorld && (NavGrid.LastGoalClampedToWindow || sq.TargetPos.DistanceSquaredTo(effectiveTarget) > 144.0f)) ? effectiveTarget : sq.TargetPos;
            var prev = SquadSystem.ComputeDeployPreview(this, destP, wrappedFacing, livingLocal, sq.Spacing, sq.Cols, !forceFormation, pts);
            sq.OrderPreviewValid = prev.Valid;
            sq.OrderPreviewSlots = prev.WorldSlots;
        }
        else { sq.OrderPreviewValid = true; sq.OrderPreviewSlots = Array.Empty<Vector2>(); }

        foreach (int sid in sq.SoldierIds) Kernel.BeginMarchDirect(sid, forceMarch);
        if (IsInfiniteWorld && (NavGrid.LastGoalClampedToWindow || sq.TargetPos.DistanceSquaredTo(effectiveTarget) > 144.0f))
        { sq.HasLongGoal = true; sq.LongGoalPos = effectiveTarget; }
        else sq.HasLongGoal = false;

        sq.FlowField = activeFf;
        sq.UseFlowMarch = activeFf != null;
    }

    private bool TryIssueOutOfWindowAiStep(Squad sq, Vector2 targetPos, float targetFacing,
        bool forceMarch, bool sprint, OrderKind marchKind, bool preservePending)
    {
        if (sq == null || sq.AnchorPos.DistanceSquaredTo(NavGrid.WindowCenter) > SimSleepRadiusM * SimSleepRadiusM)
            return false;
        var toGoal = targetPos - sq.AnchorPos;
        float dist = toGoal.Length();
        if (dist < 1.0f) return false;
        var baseDir = toGoal / dist;
        float stepLen = MathF.Min(36.0f, dist);

        ReadOnlySpan<float> probeAngles = stackalloc float[] { 0.0f, 0.52f, -0.52f, 1.05f, -1.05f, 1.57f, -1.57f };
        Vector2 chosen = Vector2.Inf;
        foreach (float ang in probeAngles)
        {
            var dir = baseDir.Rotated(ang);
            var mid = sq.AnchorPos + dir * (stepLen * 0.5f);
            var end = sq.AnchorPos + dir * stepLen;
            if (IsPointTraversable(mid, sq.Faction) && IsPointTraversable(end, sq.Faction))
            {
                chosen = end;
                break;
            }
        }
        if (!chosen.IsFinite()) return false;

        if (!preservePending) sq.Orders.Cancel();
        float wf = Mathf.Wrap(targetFacing, -MathF.PI, MathF.PI);
        sq.PathStartPos = sq.AnchorPos;
        sq.PathWaypoints = new[] { chosen };
        sq.PathIndex = 0;
        sq.FinalQueuedLegIndex = -1;
        sq.AnchorDetour = Array.Empty<Vector2>();
        sq.AnchorDetourIndex = 0;
        sq.AnchorBlockedTime = 0.0f;
        sq.AnchorRepathDelay = 0.0f;
        sq.AnchorTrail = new[] { sq.AnchorPos };
        sq.TargetPos = chosen;
        sq.FinalFacing = wf;
        sq.TargetFacing = wf;
        sq.ForceMarch = forceMarch;
        sq.Sprint = sprint;
        sq.OrderKind = marchKind;
        sq.RallyMarch = false;
        sq.HasLongGoal = false;
        sq.UseFlowMarch = false;
        sq.FlowField = null;
        sq.RouteFailed = false;
        sq.IdleSleep = false;
        sq.SettleChecks = 0;
        foreach (int sid in sq.SoldierIds) Kernel.BeginMarchDirect(sid, forceMarch);
        return true;
    }

    private bool DirectMarchClear(Squad sq, Vector2 target)
    {
        var start = sq.AnchorPos;
        float distance = start.DistanceTo(target);
        if (!IsInfiniteWorld || !NavGrid.IsStreamingWindow || distance > 28f ||
            !NavGrid.IsPointInsideWindow(start, 9) || !NavGrid.IsPointInsideWindow(target, 9) ||
            !IsOpenCorridorClear(start, target, sq.Faction)) return false;

        // If any living soldier is far from AnchorPos (split/straggling squad), never skip FlowField!
        float maxSpreadSq = 0.0f;
        var farthestPos = start;
        var k = Kernel;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            float dx = k.PosXArr[sid] - start.X;
            float dy = k.PosYArr[sid] - start.Y;
            float dSq = dx * dx + dy * dy;
            if (dSq > maxSpreadSq) { maxSpreadSq = dSq; farthestPos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]); }
        }
        if (maxSpreadSq > 14.0f * 14.0f) return false;
        if (maxSpreadSq > 64.0f && !IsOpenCorridorClear(farthestPos, target, sq.Faction)) return false;

        int steps = Math.Max(1, (int)MathF.Ceiling(distance * 2f / NavGrid.CellSize));
        for (int i = 0; i <= steps; ++i)
        {
            var g = NavGrid.WorldToGrid(start.Lerp(target, (float)i / steps));
            int idx = g.Y * NavGrid.Width + g.X;
            if ((uint)idx >= NavGrid.BaseCost.Length || NavGrid.NearObstacle[idx] != 0 ||
                NavGrid.NearFort[idx] != 0 || NavGrid.Passable[idx] == 0 || MathF.Abs(NavGrid.BaseCost[idx] - 1f) > 0.1f) return false;
        }
        return true;
    }

    private bool PrepareColumnForNewOrder(Squad sq, Vector2 effectiveTarget)
    {
        if (sq.ColumnBlend <= 0.35f || sq.AnchorTrail.Length < 2) return false;
        var toGoal = effectiveTarget - sq.AnchorPos;
        float goalDist = toGoal.Length();
        if (goalDist < 1.0f) return true;
        var newDir = toGoal / goalDist;
        var colFwd = Vector2.FromAngle(sq.AnchorFacing);
        for (int i = sq.AnchorTrail.Length - 1; i >= 0; i--)
        {
            var d = sq.AnchorPos - sq.AnchorTrail[i];
            if (d.LengthSquared() >= 0.25f) { colFwd = d.Normalized(); break; }
        }
        if (colFwd.Dot(newDir) < -0.35f)
        {
            int aliveCnt = GetSquadAliveCount(sq.Id);
            float pitch = MathF.Max(1.45f, sq.Spacing);
            float occLen = MathF.Min(goalDist, MathF.Max(2.0f, Math.Max(1, aliveCnt / 2) * pitch));
            var segPts = new List<Vector2> { sq.AnchorPos };
            float walked = 0.0f;
            var head = sq.AnchorPos;
            var newHead = sq.AnchorPos;
            for (int i = sq.AnchorTrail.Length - 1; i >= 0; i--)
            {
                var pt = sq.AnchorTrail[i];
                float segLen = head.DistanceTo(pt);
                if (segLen < 0.01f) continue;
                if (walked + segLen >= occLen)
                {
                    newHead = head.Lerp(pt, Math.Clamp((occLen - walked) / segLen, 0.0f, 1.0f));
                    segPts.Add(newHead);
                    break;
                }
                walked += segLen; head = pt; newHead = pt; segPts.Add(pt);
            }
            if (segPts.Count >= 2 && IsPointTraversable(newHead, sq.Faction))
            {
                sq.AnchorPos = newHead;
                sq.AnchorTrail = segPts.ToArray();
                sq.AnchorFacing = (-colFwd).Angle();
                sq.ColumnBlend = 1.0f;
                sq.ColumnHold = 0.8f;
            }
        }
        else if (sq.AnchorTrail[^1].DistanceSquaredTo(sq.AnchorPos) > 0.25f)
        {
            int len = Math.Min(sq.AnchorTrail.Length + 1, 64);
            var next = new Vector2[len];
            Array.Copy(sq.AnchorTrail, sq.AnchorTrail.Length >= 64 ? 1 : 0, next, 0, len - 1);
            next[^1] = sq.AnchorPos;
            sq.AnchorTrail = next;
        }
        return true;
    }

    public void SyncEnvConditions()
    {
        float spd = EnvClock.GetSpeedMultiplier();
        bool frz = EnvClock.IsRiverFrozen();
        float vis = EnvClock.GetVisionMultiplier();
        bool frozenChanged = frz != _lastEnvFrozen;
        bool visChanged = MathF.Abs(vis - _lastEnvVisionMult) > 0.015f;
        bool spdChanged = MathF.Abs(spd - _lastEnvSpeedMult) > 0.005f;
        if (!(frozenChanged || visChanged || spdChanged)) return;
        _lastEnvFrozen = frz; _lastEnvVisionMult = vis; _lastEnvSpeedMult = spd;
        if (Terrain != null) Terrain.RiverFrozen = frz;
        Kernel.SetEnvironmentConditions(spd, frz, vis);
        if (frozenChanged) { TerrainVersion++; StructureVersion++; }
        if (visChanged && FogOfWarEnabled) RefreshVision();
    }

    private NavGrid.FlowField FindReusableFlowField(Squad sq, Vector2 goalPos, Vector2 farthestSoldier, bool spreadWide)
    {
        if (NavGrid.IsTrivialFlat) return null;
        int goalSnapped = NavGrid.SnapToPassable(goalPos, NavGrid.GoalSnapMaxRing);
        int goalReg = goalSnapped != -1 ? NavGrid.RegionId[goalSnapped] : 0;
        int mySnapped = NavGrid.SnapToPassable(sq.AnchorPos, NavGrid.GoalSnapMaxRing);
        if (mySnapped == -1) return null;
        int farSnapped = spreadWide ? NavGrid.SnapToPassable(farthestSoldier, NavGrid.GoalSnapMaxRing) : mySnapped;
        foreach (var other in Squads)
        {
            if (!other.UseFlowMarch || other.FlowField == null || other.HasLongGoal) continue;
            var off = other.FlowField;
            if (!off.IsValidFor(NavGrid) || off.GoalRegion != goalReg || !off.RawGoalWorld.IsEqualApprox(goalPos) || off.NextCell[mySnapped] == -1)
                continue;
            if (spreadWide && (farSnapped == -1 || off.NextCell[farSnapped] == -1))
                continue;
            if (off.CsOwnerSquadId >= 0 && !Kernel.HasValidFlowField(off.CsOwnerSquadId, off.BuiltNavStamp, off.GoalIdx))
                continue;
            NavGrid.LastGoalClampedToWindow = false;
            NavGrid.LastNodesExpanded = 0;
            return off;
        }
        return null;
    }

    public NavGrid.FlowField BuildSquadFlowField(Squad sq, Vector2 goalPos)
    {
        // Measure spread so FlowField covers EVERY living soldier, including rear/split stragglers!
        float maxSpreadSq = 0.0f;
        var farthestPos = sq.AnchorPos;
        var k = Kernel;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            float dx = k.PosXArr[sid] - sq.AnchorPos.X;
            float dy = k.PosYArr[sid] - sq.AnchorPos.Y;
            float dSq = dx * dx + dy * dy;
            if (dSq > maxSpreadSq) { maxSpreadSq = dSq; farthestPos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]); }
        }
        float maxSpread = MathF.Sqrt(maxSpreadSq);
        bool spreadWide = maxSpread > 12.0f;

        var reused = FindReusableFlowField(sq, goalPos, farthestPos, spreadWide);
        if (reused != null) return reused;

        // If AnchorPos is already near goalPos while stragglers are far away, seed the A* spine from the farthest straggler!
        var seedStart = (spreadWide && sq.AnchorPos.DistanceSquaredTo(goalPos) < 25.0f && NavGrid.IsPointInsideWindow(farthestPos, 4.0f))
            ? farthestPos : sq.AnchorPos;
        float extraBandCost = spreadWide ? 1e9f : MathF.Max(36.0f, maxSpread * 2.5f);

        ulong t0 = Time.GetTicksUsec();
        var data = Kernel.NavGridInternal.BuildFullRegionFlowField(sq.Id, seedStart.X, seedStart.Y, goalPos.X, goalPos.Y,
            !Fortresses.IsEmpty(), Kernel.TerrainFieldInternal, Kernel.FortressFieldInternal,
            out int nodesExp, out _, out bool clamped, extraBandCost);
        PerfStats["nav_ms"] = PerfStats.GetValueOrDefault("nav_ms") + (Time.GetTicksUsec() - t0) / 1000.0f;
        NavGrid.LastNodesExpanded = nodesExp;
        NavGrid.LastGoalClampedToWindow = clamped;
        if (data == null || data.GoalIdx == -1) return null;
        return new NavGrid.FlowField
        {
            GoalWorld = new Vector2(data.GoalX, data.GoalY),
            RawGoalWorld = goalPos,
            GoalIdx = data.GoalIdx,
            GoalRegion = NavGrid.RegionId[data.GoalIdx],
            BuiltNavStamp = NavGrid.RebuildStamp,
            CsOwnerSquadId = sq.Id,
            Width = data.Width,
            Height = data.Height,
            Origin = new Vector2(data.OriginX, data.OriginY),
            CellSize = data.CellSize,
            InvCellSize = data.InvCellSize,
            NextCell = data.NextCell,
            DistField = data.DistField,
        };
    }

    public bool IsOpenCorridorClear(Vector2 a, Vector2 b, int moverFaction = 0)
    {
        if (NavGrid.IsTrivialFlat) return true;
        return Kernel.CanTraverseCorridor(a, b, moverFaction);
    }

    public void OrderSquad(int squadId, Vector2 targetPos, float targetFacing, bool forceMarch = false) =>
        IssueSquadMoveOrder(squadId, targetPos, targetFacing, forceMarch);

    public void CycleSquadDensity(int squadId, int deltaStep)
    {
        var sq = GetSquad(squadId);
        if (sq == null) return;
        SquadSystem.CycleSquadDensity(this, sq, deltaStep);
        sq.IdleSleep = false;
        sq.SettleChecks = 0;
    }

    public int[] SplitSquadHalf(int squadId) => SquadSystem.SplitSquadHalf(this, squadId);

    public int DetachSoldiersToNewSquad(IReadOnlyList<int> soldierIds, Vector2 targetPos, float targetFacing,
        bool hasMoveOrder = true, bool rallyMode = false) =>
        SquadSystem.DetachSoldiersToNewSquad(this, soldierIds, targetPos, targetFacing, hasMoveOrder, rallyMode);

    public int MergeSquads(IReadOnlyList<int> squadIds) => SquadSystem.MergeSquads(this, squadIds);

    public void SpawnProjectile(Vector2 startPos, Vector2 targetPos, Vector2 vel, int faction, int shooterId, float damage, float flightTime)
    {
        long handle = (uint)shooterId < (uint)Kernel.HandlesArr.Length ? Kernel.HandlesArr[shooterId] : 0L;
        Flights.Spawn(startPos, targetPos, vel, faction, shooterId, handle, damage, flightTime);
        if (ArrowEnvironmentEvent != null && vel.LengthSquared() > 0.0001f)
            ArrowEnvironmentEvent.Invoke(startPos, vel.Normalized(), false, false);
    }

    public void RecordDamage(int victimFaction, float amount)
    {
        if (victimFaction == 0) TotalBlueDamageTaken += amount;
        else TotalRedDamageTaken += amount;
    }

    public float GetFactionTotalHp(int faction)
    {
        float sum = 0f;
        int n = Kernel.SoldierSlots;
        for (int i = 0; i < n; i++)
            if (Kernel.AliveArr[i] != 0 && Kernel.FactionArr[i] == faction) sum += Kernel.HpArr[i];
        return sum;
    }

    public int GetSquadAliveCount(int squadId)
    {
        var sq = GetSquad(squadId);
        if (sq == null) return 0;
        int c = 0;
        foreach (int sid in sq.SoldierIds)
            if (Kernel.AliveArr[sid] != 0) c++;
        return c;
    }

    public Dictionary<StringName, int> GetSquadComposition(int squadId)
    {
        var comp = new Dictionary<StringName, int>();
        var sq = GetSquad(squadId);
        if (sq == null) return comp;
        var types = UnitDefs.RegisteredTypes();
        foreach (int sid in sq.SoldierIds)
        {
            if (Kernel.AliveArr[sid] == 0) continue;
            var uType = types[Kernel.UnitTypeIdArr[sid]];
            comp[uType] = comp.GetValueOrDefault(uType, 0) + 1;
        }
        return comp;
    }

    public Vector2 GetSquadCentroid(int squadId)
    {
        var sq = GetSquad(squadId);
        if (sq == null) return Vector2.Zero;
        var sum = Vector2.Zero;
        int cnt = 0;
        foreach (int sid in sq.SoldierIds)
        {
            if (Kernel.AliveArr[sid] != 0)
            {
                sum += new Vector2(Kernel.PosXArr[sid], Kernel.PosYArr[sid]);
                cnt++;
            }
        }
        return cnt > 0 ? sum / cnt : sq.AnchorPos;
    }

    public void Step(float dt = FixedDt)
    {
        TickCount++;
        SimTime += dt;
        Diplomacy.Step(SimTime);
        SyncDiplomacyToKernel();
        EnvClock.Step(dt);
        SyncEnvConditions();

        if (IsInfiniteWorld && WorldGen != null && Terrain.WorldGen == WorldGen && NavGrid.IsStreamingWindow)
        {
            var warmSquads = _warmSquads;
            var prepSquads = _prepSquads;
            warmSquads.Clear();
            prepSquads.Clear();
            foreach (var sq in Squads)
            {
                warmSquads.Add((sq.Faction, sq.SimActive, sq.SoldierIds.Count > 0, sq.AnchorPos, sq.TargetPos));
                prepSquads.Add((sq.SimActive, sq.SoldierIds.Count > 0, sq.AnchorPos));
            }
            if (!NavGrid.Planner.HasDeferredOrders)
                RoadStream.WarmGround(Terrain, TickCount, NavGrid.Origin, NavGrid.Width, NavGrid.Height, NavGrid.CellSize,
                    NavGrid.IsPointInsideWindow, warmSquads);
            if (RoadStream.Prepare(Terrain, NavGrid.Origin, NavGrid.Width, NavGrid.Height, prepSquads, true))
                DoNavGridRebuild(NavGrid.Origin, NavGrid.Width, NavGrid.Height);
            else if (Terrain != null && Kernel.TerrainFieldInternal.SyncedBridgeVersion != Terrain.BridgeVersion)
                DoNavGridRebuild(NavGrid.Origin, NavGrid.Width, NavGrid.Height);
        }

        if (IsInfiniteWorld && NavGrid.Planner.HasDeferredOrders)
        {
            var planner = NavGrid.Planner;
            var origin = planner.NextWindow(NavGrid.Origin, Terrain, id =>
            {
                var s = GetSquad(id);
                return s != null && GetSquadAliveCount(id) > 0 ? s.AnchorPos : null;
            });
            if (planner.HasDeferredOrders && RoadStream.EnsureOrderGround(Terrain, planner.GroundWindow(origin)))
            {
                if (!NavGrid.IsStreamingWindow || !origin.IsEqualApprox(NavGrid.Origin)
                    || NavGrid.BuiltTerrainVersion != TerrainVersion || NavGrid.BuiltStructureVersion != StructureVersion)
                    DoNavGridRebuild(origin, NavGrid.StreamWindowCells, NavGrid.StreamWindowCells);
                planner.DrainWindowBatch(origin, _orderBatch);
                foreach (var order in _orderBatch)
                {
                    var sq = GetSquad(order.SquadId);
                    if (sq == null) continue;
                    IssueSquadMoveOrder(sq.Id, order.Goal, order.Facing, order.ForceMarch, false,
                        order.RallyMode, true, sq.ForceFormation, false, order.Sprint, fromDeferred: true);
                }
                planner.NotifyOrderRebuild(TickCount);
            }
        }

        ulong aiStarted = Time.GetTicksUsec();
        FieldOrders.Step(this, dt);
        if (AiEnabled || FogOfWarEnabled) SquadSystem.StepSimpleAi(this, dt);

        foreach (var sq in Squads)
        {
            if (!sq.SimActive || !sq.Orders.HasPending || FieldOrders.HasActiveLeg(this, sq))
                continue;
            var order = sq.Orders.Dequeue();
            if (order.Enemy >= 0)
                FieldOrders.Attack(this, sq, order.Enemy, true, true, Vector2.Inf, order.Offset);
            else if (order.Patrol)
                FieldOrders.StartPatrol(this, sq, order.Point, true, true);
            else
            {
                FieldOrders.ClearStandingOrder(sq);
                IssueSquadMoveOrder(sq.Id, order.Point, (float)order.Facing, order.Forced, false, order.Rally, true, order.ForceFormation, false, order.Sprint);
            }
        }

        PerfStats["orders_ai_ms"] = (Time.GetTicksUsec() - aiStarted) * 0.001f;
        StepPlayerAvatarDirectControl(dt);
        bool anyAwake = UpdateSquadBroadphaseAndIdle();
        if (anyAwake)
        {
            SquadSystem.Step(this, dt);
            StepKernelDirect(dt, true);
            _spatialDirty = false;
        }
        else if (_spatialDirty)
        {
            StepKernelDirect(dt, false);
            _spatialDirty = false;
        }
        else if (Flights.Active.Count > 0)
        {
            CombatSystem.StepProjectiles(this, dt, Kernel);
        }

        if (!Fortresses.IsEmpty())
        {
            ulong tCap = Time.GetTicksUsec();
            Fortresses.StepGates(this, dt);
            Fortresses.StepCapture(this, dt);
            if (NavGrid.BuiltStructureVersion != StructureVersion) EnsureNavGridReady();
            PerfStats["combat_ms"] = PerfStats.GetValueOrDefault("combat_ms") + (Time.GetTicksUsec() - tCap) / 1000.0f;
        }

        if (MoraleEnabled && (TickCount % MoraleDefs.MoraleTickInterval == 0))
            MoraleSystem.Step(this, FixedDt * MoraleDefs.MoraleTickInterval);

        if (TickCount == 1 || (TickCount % VisionDefs.VisionTickInterval == 0))
        {
            ulong visionStarted = Time.GetTicksUsec();
            VisionSystem.Step(this, FixedDt * VisionDefs.VisionTickInterval);
            PerfStats["vision_ms"] = (Time.GetTicksUsec() - visionStarted) * 0.001f;
        }

        if (VeterancyEnabled) Veterancy.Step(this, dt);
        StaminaSystem.Step(this, dt);
        Sanity.Step(this, dt);
        Discipline.Step(this, dt);
        Couriers.Step(this, dt);
        GrainLogistics.Step(this, dt);
        Generals.Step(this, dt);
        Logistics.Step(this, dt);
        Villages.Step(this, dt);
        Waystations.Step(this, dt);
        WorldEvents.Step(this, dt);

        if (_deathDirty)
        {
            CleanupEmptySquads();
            _deathDirty = false;
        }

        if (IsInfiniteWorld)
        {
            _streamTickCounter++;
            if (_streamTickCounter >= InfiniteStreamTickInterval)
            {
                _streamTickCounter = 0;
                UpdateInfiniteStreaming();
            }
        }
    }

    public void StepPlayerAvatarDirectControl(float dt)
    {
        if (IsSandboxMode) { _wasAvatarWasdMoving = false; return; }
        var av = Generals.GetPlayerAvatar();
        if (av == null || !av.Alive) { _wasAvatarWasdMoving = false; return; }
        var sq = GetSquad(av.SquadId);
        if (sq == null || GetSquadAliveCount(sq.Id) <= 0) { _wasAvatarWasdMoving = false; return; }

        bool hasInput = AvatarMoveInput.LengthSquared() > 0.01f;
        if (!hasInput)
        {
            if (_wasAvatarWasdMoving)
            {
                _wasAvatarWasdMoving = false;
                FieldOrders.Halt(this, sq, clearQueue: true);
            }
            return;
        }

        _wasAvatarWasdMoving = true;
        if (sq.IsSleeping) FieldOrders.WakeFromSleep(this, sq, panicked: false);
        if (sq.OrderKind == OrderKind.Rest || sq.ResumeOrderKind != OrderKind.Hold) FieldOrders.ClearStandingOrder(sq);

        var dir = AvatarMoveInput.Normalized();
        float face = dir.Angle();
        var k = Kernel;
        var avPos = new Vector2(k.PosXArr[av.SoldierId], k.PosYArr[av.SoldierId]);

        // Smooth responsive direct step along WASD direction with terrain/cliff/wall sliding
        float baseSpd = 10.8f;
        if (sq.UnitType != UnitDefs.Cavalry && !sq.IsBodyguard)
            baseSpd = UnitDefs.GetDef(sq.UnitType).speed * 1.36f;
        bool wantSprint = AvatarSprintInput && sq.StaminaAvg >= StaminaSystem.SprintStartMinSquad;
        float stepDist = baseSpd * (wantSprint ? 1.24f : 1.0f) * dt;
        var stepVec = dir * stepDist;
        var candAnchor = sq.AnchorPos.DistanceSquaredTo(avPos) > 16.0f ? avPos : sq.AnchorPos;
        var nextAnchor = candAnchor + stepVec;
        if (CanStepBetween(candAnchor, nextAnchor, false, sq.Faction))
        {
            sq.AnchorPos = nextAnchor;
        }
        else
        {
            var nrm = GetBlockingNormal(candAnchor, nextAnchor);
            float into = stepVec.Dot(nrm);
            var slideVec = into < 0.0f ? (stepVec - nrm * into) : stepVec;
            var slideAnchor = candAnchor + slideVec;
            if (slideVec.LengthSquared() > 0.0001f && CanStepBetween(candAnchor, slideAnchor, false, sq.Faction))
                sq.AnchorPos = slideAnchor;
        }

        var leadTarget = sq.AnchorPos + dir * 8.0f;
        if (!IsPointTraversable(leadTarget, sq.Faction)) leadTarget = sq.AnchorPos;
        sq.TargetPos = leadTarget;
        sq.PathWaypoints = new[] { leadTarget };
        sq.PathIndex = 0;
        sq.AnchorDetour = Array.Empty<Vector2>();
        sq.AnchorDetourIndex = 0;
        sq.HasLongGoal = false;
        sq.UseFlowMarch = false;
        sq.FlowField = null;
        sq.Orders.Cancel();
        sq.AttackId = -1;
        sq.SiegeTargetWallId = -1;
        sq.HoldPosition = false;
        sq.ForceMarch = wantSprint;
        sq.Sprint = wantSprint;
        sq.OrderKind = wantSprint ? OrderKind.ForceMove : OrderKind.Move;
        sq.AnchorFacing = face;
        sq.TargetFacing = face;
        sq.FinalFacing = face;
        sq.IdleSleep = false;
        sq.SimActive = true;
        sq.SettleChecks = 0;
        sq.AnchorTrail = new[] { sq.AnchorPos };
        sq.ColumnBlend = 0.0f;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            if (k.EngagedIdArr[sid] >= 0) k.EngagedIdArr[sid] = -1;
            k.RallyParkedArr[sid] = 0;
        }
    }

    private void StepMarchAndTrackVfx(float dt)
    {
        var marchCb = MarchVfxRequested;
        var trackCb = TrackVfxRequested;
        var k = Kernel;
        var alive = k.AliveArr;
        var velX = k.VelXArr;
        var velY = k.VelYArr;
        var trackDist = k.TrackDistanceArr;
        var unitTypes = k.UnitTypeIdArr;
        var chargeArr = k.ChargeLevelArr;
        int tickMod = TickCount & 3;

        foreach (var sq in Squads)
        {
            if (!sq.SimActive || sq.IdleSleep) continue;
            var sids = sq.SoldierIds;
            for (int i = 0; i < sids.Count; i++)
            {
                int sid = sids[i];
                if (alive[sid] == 0) continue;
                float vx = velX[sid], vy = velY[sid];
                float speedSq = vx * vx + vy * vy;
                if (speedSq < 0.36f) continue;
                float speed = MathF.Sqrt(speedSq);
                float dist = trackDist[sid] + speed * dt;
                float stepDist = sq.Sprint ? 0.95f : 1.6f;
                if (dist < stepDist)
                {
                    trackDist[sid] = dist;
                    continue;
                }
                trackDist[sid] = dist - stepDist;
                var dir = new Vector2(vx / speed, vy / speed);
                marchCb?.Invoke(this, sid, dir);
                if (trackCb != null)
                {
                    if (k.IsUnitMounted(unitTypes[sid]))
                    {
                        bool charging = chargeArr[sid] >= 0.50f;
                        trackCb.Invoke(sid, dir, charging ? 2 : 3);
                    }
                    else if ((sid & 3) == tickMod)
                    {
                        trackCb.Invoke(sid, dir, 1);
                    }
                }
            }
        }
    }

    private bool UsesRallySlots(Squad sq) =>
        sq.RallyMarch && (!sq.UseFlowMarch || sq.FlowField != null) && sq.ColumnBlend <= 0.0f && sq.PathIndex >= sq.FinalQueuedLegIndex;

    private void StepKernelDirect(float dt, bool anyAwake)
    {
        int n = Kernel.SoldierSlots;
        if (n == 0) return;

        ulong tPack = Time.GetTicksUsec();
        if (IsInfiniteWorld && Terrain.FieldMode == TerrainField.Mode.InfiniteStream)
        {
            _activeTerrainCenters.Clear();
            foreach (var sq in Squads)
            {
                if (!sq.SimActive || sq.SoldierIds.Count == 0) continue;
                _activeTerrainCenters.Add(TerrainField.WorldToChunkCoord(sq.AnchorPos));
                if (!sq.IdleSleep)
                {
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (Kernel.AliveArr[sid] != 0)
                            _activeTerrainCenters.Add(TerrainField.WorldToChunkCoord(new Vector2(Kernel.PosXArr[sid], Kernel.PosYArr[sid])));
                    }
                }
            }
            SyncTerrainChunksToKernel(NavGrid.Origin, NavGrid.Width, NavGrid.Height);
        }
        else SyncFixedTerrainToKernel();
        SyncFortressesToKernel();
        SyncDiplomacyToKernel();

        // Advance active per-soldier detours directly on SimKernel arrays (zero staging!)
        for (int i = 0; i < n; i++)
        {
            if (Kernel.AliveArr[i] == 0) { Kernel.HasDetourArr[i] = 0; continue; }
            var wps = Kernel.DetourWaypointsArr[i];
            int di = Kernel.DetourIndexArr[i];
            if (wps != null && di < wps.Length)
            {
                var pos = new Vector2(Kernel.PosXArr[i], Kernel.PosYArr[i]);
                bool nativeDetour = Kernel.TerrainFieldInternal.IsResidentAt(pos.X, pos.Y);
                while (di < wps.Length)
                {
                    int nextIdx = di + 1;
                    bool hasNext = nextIdx < wps.Length;
                    float rad = nativeDetour ? (hasNext ? 0.9f : 0.55f) : 0.35f;
                    if (pos.DistanceSquaredTo(wps[di]) > rad * rad) break;
                    if (hasNext)
                    {
                        var nextPt = wps[nextIdx];
                        bool clear = nativeDetour ? Kernel.CanTraverseCorridor(pos, nextPt, Kernel.FactionArr[i]) : NavGrid.IsSegmentSteppable(pos, nextPt);
                        if (!clear) break;
                    }
                    di++;
                }
                Kernel.DetourIndexArr[i] = di;
                if (di < wps.Length)
                {
                    Kernel.HasDetourArr[i] = 1;
                    Kernel.DetourXArr[i] = wps[di].X;
                    Kernel.DetourYArr[i] = wps[di].Y;
                }
                else Kernel.HasDetourArr[i] = 0;
            }
            else Kernel.HasDetourArr[i] = 0;
        }

        int squadCount = Squads.Count;
        _inSqInts.Clear();
        for (int i = 0; i < squadCount * 5; i++) _inSqInts.Add(0);
        foreach (var sq in Squads)
        {
            if (sq.SimActive && sq.ColumnBlend > 0.0f)
            {
                _inSqInts.Add(sq.SimIndex);
                _inSqInts.Add(sq.SoldierIds.Count);
                _inSqInts.AddRange(sq.SoldierIds);
            }
        }
        var rallySquads = new List<Squad>();
        var rallyPoints = new List<Vector4>();
        var teams = new List<int>();
        foreach (var sq in Squads)
        {
            if (sq.SimActive && UsesRallySlots(sq))
            {
                rallySquads.Add(sq);
                rallyPoints.Add(new Vector4(sq.TargetPos.X, sq.TargetPos.Y, sq.AnchorPos.X, sq.AnchorPos.Y));
                teams.Add(sq.Faction);
            }
        }
        if (rallySquads.Count > 0)
        {
            int[] groups = Kernel.GroupRallies(rallyPoints.ToArray(), teams.ToArray());
            int cursor = 0;
            while (cursor < groups.Length)
            {
                int end = cursor + 1 + groups[cursor];
                cursor++;
                int crowd = 0;
                for (int gi = cursor; gi < end; gi++) crowd += rallySquads[groups[gi]].SoldierIds.Count;
                float radiusM = Math.Clamp(MathF.Sqrt(Math.Max(1, crowd)) * 0.95f + 1.2f, 2.2f, 11.5f);
                _inSqInts.Add(-1);
                _inSqInts.Add(crowd);
                for (int gi = cursor; gi < end; gi++)
                {
                    var gsq = rallySquads[groups[gi]];
                    gsq.RallyParkRadius = radiusM;
                    _inSqInts.AddRange(gsq.SoldierIds);
                }
                cursor = end;
            }
        }

        if (_inSqFloats.Length != squadCount * 9)
        {
            _inSqFloats = new float[squadCount * 9];
            _inSqBytes = new byte[squadCount * 9];
        }
        _inTrailXy.Clear();
        for (int sIdx = 0; sIdx < squadCount; sIdx++)
        {
            var sq = Squads[sIdx];
            int trStart = _inTrailXy.Count / 2;
            int trCnt = sq.AnchorTrail.Length;
            foreach (var tp in sq.AnchorTrail) { _inTrailXy.Add(tp.X); _inTrailXy.Add(tp.Y); }

            int fi = sIdx * 9;
            _inSqFloats[fi] = sq.AnchorPos.X;
            _inSqFloats[fi + 1] = sq.AnchorPos.Y;
            _inSqFloats[fi + 2] = sq.AnchorFacing;
            _inSqFloats[fi + 3] = sq.TargetPos.X;
            _inSqFloats[fi + 4] = sq.TargetPos.Y;
            _inSqFloats[fi + 5] = sq.FinalFacing;
            _inSqFloats[fi + 6] = UsesRallySlots(sq) ? sq.RallyParkRadius : 0.0f;
            _inSqFloats[fi + 7] = sq.Spacing;
            _inSqFloats[fi + 8] = sq.ColumnBlend;

            int ii = sIdx * 5;
            _inSqInts[ii] = sq.Id;
            _inSqInts[ii + 1] = sq.SiegeTargetWallId;
            _inSqInts[ii + 2] = trStart;
            _inSqInts[ii + 3] = trCnt;
            int target = sq.HoldPosition ? -3 : sq.AttackId;
            if (sq.Faction != 0 && FogOfWarEnabled) target = sq.AiTarget >= 0 ? sq.AiTarget : -2;
            _inSqInts[ii + 4] = target;

            int bi = sIdx * 9;
            _inSqBytes[bi] = (byte)sq.Faction;
            _inSqBytes[bi + 1] = (byte)(sq.SimActive ? 1 : 0);
            _inSqBytes[bi + 2] = (byte)(sq.IdleSleep ? 1 : 0);
            _inSqBytes[bi + 3] = (byte)(sq.Sprint ? 2 : (sq.ForceMarch ? 1 : 0));
            _inSqBytes[bi + 4] = (byte)(sq.EnemyWithinMelee ? 1 : 0);
            _inSqBytes[bi + 5] = (byte)(sq.EnemyWithinRanged ? 1 : 0);
            _inSqBytes[bi + 6] = (byte)(sq.UseFlowMarch && sq.FlowField != null && sq.FlowField.IsValidFor(NavGrid) ? 1 : 0);
            _inSqBytes[bi + 7] = (byte)(UsesRallySlots(sq) ? 1 : 0);
            bool sqOnRoad = Terrain != null && Terrain.RoadMasks.Count > 0 && Terrain.RoadSpeed(sq.AnchorPos) > 1.01f;
            _inSqBytes[bi + 8] = (byte)((sq.HasLongGoal ? 1 : 0) | (sqOnRoad ? 2 : 0));
        }

        bool captureBleeds = BleedVfxRequested != null;
        bool captureImpacts = ImpactVfxRequested != null;
        ulong tNative = Time.GetTicksUsec();
        Kernel.StepAll(n, dt, SimTime, TickCount, anyAwake, IsInfiniteWorld, captureBleeds, captureImpacts,
            Array.Empty<float>(), Array.Empty<int>(), Array.Empty<byte>(),
            squadCount, _inSqFloats, _inSqInts.ToArray(), _inSqBytes, _inTrailXy.ToArray());

        PerfStats["steering_ms"] = PerfStats.GetValueOrDefault("steering_ms") + Kernel.LastSteerMs;
        PerfStats["combat_ms"] = PerfStats.GetValueOrDefault("combat_ms") + Kernel.LastCombatMs;
        PerfStats["pack_ms"] = (tNative - tPack) * 0.001f;
        PerfStats["copy_ms"] = 0.0f; // ZERO copy-back!

        if (anyAwake && (MarchVfxRequested != null || TrackVfxRequested != null))
            StepMarchAndTrackVfx(dt);

        if (captureBleeds && Kernel.BleedEventCount > 0)
        {
            var events = Kernel.BleedEvents;
            for (int i = 0; i < Kernel.BleedEventCount; i++)
            {
                var ev = events[i];
                BleedVfxRequested?.Invoke(this, (int)ev.X, new Vector2(ev.Y, ev.Z), ev.W > 0.5f);
            }
        }
        if (captureImpacts && Kernel.ImpactEventCount > 0)
        {
            var impacts = Kernel.ImpactEvents;
            for (int i = 0; i < Kernel.ImpactEventCount; i++)
            {
                var imp = impacts[i];
                int att = (int)imp.X, def = (int)imp.Y, fl = (int)imp.Z;
                bool shield = (fl & (int)MeleeImpact.Shield) != 0;
                float swing = (GD.Hash(new Vector3I(att, def, TickCount)) & 1023) / 1023.0f;
                float capSwing = shield ? Mathf.Lerp(-0.08f, 0.08f, swing) : Mathf.Lerp(0.24f, 0.36f, Mathf.PosMod(swing * 2.0f, 1.0f)) * (swing < 0.5f ? -1.0f : 1.0f);
                Kernel.MarkSoldierMeleeVfx(att, SimTime, -1000f, 0f, false);
                Kernel.MarkSoldierMeleeVfx(def, -1000f, SimTime, capSwing, shield);
                ImpactVfxRequested?.Invoke(att, def, fl);
            }
        }

        FrontHits += Kernel.OutFrontHitsDelta;
        FlankHits += Kernel.OutFlankHitsDelta;
        RearHits += Kernel.OutRearHitsDelta;
        if (Kernel.OutBlueDmgDelta > 0.0f) RecordDamage(0, Kernel.OutBlueDmgDelta);
        if (Kernel.OutRedDmgDelta > 0.0f) RecordDamage(1, Kernel.OutRedDmgDelta);
        if (Kernel.OutBlueDeathsDelta > 0 || Kernel.OutRedDeathsDelta > 0)
        {
            RefreshPopulation();
            _deathDirty = true;
        }

        if (MoraleEnabled)
        {
            var sIds = Kernel.OutMoraleShockIds;
            var sAmts = Kernel.OutMoraleShockAmounts;
            for (int si = 0; si < sIds.Length; si++) MoraleSystem.ApplyShock(Kernel, sIds[si], sAmts[si]);
            foreach (int kid in Kernel.OutKilledIds) MoraleSystem.OnSoldierDied(this, kid);
        }

        foreach (int sid in Kernel.OutClearDetourIds)
        {
            Kernel.DetourWaypointsArr[sid] = Array.Empty<Vector2>();
            Kernel.DetourIndexArr[sid] = 0;
        }

        var needAstar = Kernel.OutNeedAstarIds;
        if (needAstar.Length > 0)
        {
            int used = 0;
            foreach (int sid in needAstar)
            {
                if (used >= MaxStragglerAstarsPerTick) break;
                if (Kernel.AliveArr[sid] == 0) continue;
                var sq = GetSquad(Kernel.WorldSquadIdArr[sid]);
                if (sq == null) continue;
                var sPos = new Vector2(Kernel.PosXArr[sid], Kernel.PosYArr[sid]);
                var ownSlot = (sq.UseFlowMarch ? sq.TargetPos : sq.AnchorPos) + new Vector2(Kernel.SlotOffXArr[sid], Kernel.SlotOffYArr[sid]).Rotated(sq.UseFlowMarch ? sq.FinalFacing : sq.AnchorFacing);
                bool preferOwnSlot = !sq.RallyMarch && IsPointTraversable(ownSlot, sq.Faction)
                    && (sq.UsingWallFormation || sPos.DistanceSquaredTo(sq.TargetPos) <= 144.0f);
                var goalPt = preferOwnSlot ? ownSlot : (IsPointTraversable(sq.TargetPos, sq.Faction) ? sq.TargetPos : ownSlot);
                bool insideNav = !NavGrid.IsStreamingWindow || (NavGrid.IsPointInsideWindow(sPos, 4.0f) && NavGrid.IsPointInsideWindow(goalPt, 4.0f));
                Kernel.StuckTimerArr[sid] = 0.0f;
                used++;
                if (insideNav && !sq.UseFlowMarch && !NavGrid.IsTrivialFlat && sq.FinalQueuedLegIndex < 0)
                {
                    var ff = BuildSquadFlowField(sq, sq.TargetPos);
                    if (ff != null && ff.GoalIdx != -1) { sq.FlowField = ff; sq.UseFlowMarch = true; }
                }
                var detourGoal = sq.FinalQueuedLegIndex >= 0 ? sq.AnchorPos : goalPt;
                bool canClimb = Kernel.CanUnitClimbWalls(Kernel.UnitTypeIdArr[sid]);
                var route = Kernel.TerrainFieldInternal.IsResidentAt(sPos.X, sPos.Y)
                    ? Kernel.FindLocalRecoveryPath(sPos, detourGoal, canClimb, Kernel.FactionArr[sid])
                    : NavGrid.FindPath(sPos, detourGoal, !canClimb, true);
                Kernel.DetourCdArr[sid] = route.Length > 0 ? DetourRepathCooldownS : 1.25f;
                if (route.Length > 0) { Kernel.DetourWaypointsArr[sid] = route; Kernel.DetourIndexArr[sid] = 0; }
            }
        }

        var siegePairs = Kernel.OutSiegeHitPairs;
        for (int pi = 0; pi + 1 < siegePairs.Length; pi += 2)
        {
            int sid = siegePairs[pi];
            var seg = Fortresses.GetWall(siegePairs[pi + 1]);
            if (seg == null || seg.IsBreached || Kernel.AliveArr[sid] == 0) continue;
            float dmg = seg.Kind == FortressSystem.KindGate ? CombatSystem.SiegeDamageGate : CombatSystem.SiegeDamageWall;
            seg.Hp = MathF.Max(0.0f, seg.Hp - dmg);
            if (seg.Hp <= 0.0f) { seg.IsBreached = true; OnStructureBreached(seg); }
        }

        CombatSystem.FireRangedForSoldiers(this, Kernel.OutRangedReadyIds, Kernel);
        CombatSystem.StepProjectiles(this, dt, Kernel);
    }

    private bool UpdateSquadBroadphaseAndIdle()
    {
        int nSq = Squads.Count;
        if (_proximityRows.Length != nSq) _proximityRows = new Vector4[nSq];
        for (int i = 0; i < nSq; i++)
        {
            var sq = Squads[i];
            bool active = sq.SimActive && sq.SoldierIds.Count > 0;
            bool moving = sq.HasLongGoal || sq.PathIndex < sq.PathWaypoints.Length || sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) > 0.36f;
            int flags = (active ? 1 : 0) | ((sq.IdleSleep || !sq.SimActive ? 1 : 0) << 1) | ((moving ? 1 : 0) << 2);
            _proximityRows[i] = new Vector4(sq.AnchorPos.X, sq.AnchorPos.Y, sq.Faction, flags);
        }
        byte[] nearby = Kernel.SquadProximity(_proximityRows, _meleeBroadSq, _rangedBroadSq);
        for (int i = 0; i < nSq; i++)
        {
            var sq = Squads[i];
            sq.EnemyWithinMelee = (nearby[i] & 4) != 0;
            sq.EnemyWithinRanged = (nearby[i] & 8) != 0;
            sq.IdleSleep = (nearby[i] & 1) != 0;
            if ((nearby[i] & 2) != 0) sq.SettleChecks = 0;
        }

        bool checkSleep = TickCount % 12 == 0;
        bool anyAwake = false;
        var k = Kernel;
        bool hasForts = !Fortresses.IsEmpty();
        bool useT = Terrain != null && !Terrain.IsFlat;

        for (int i = 0; i < nSq; i++)
        {
            var sq = Squads[i];
            if (!sq.SimActive) continue;
            if (sq.EnemyWithinMelee || sq.EnemyWithinRanged || sq.SiegeTargetWallId != -1
                || sq.HasLongGoal || sq.PathIndex < sq.PathWaypoints.Length
                || sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) > 0.36f)
            {
                sq.IdleSleep = false; sq.SettleChecks = 0; sq.IdleTime = 0.0f;
                anyAwake = true;
                continue;
            }
            sq.IdleTime += FixedDt;
            if (!sq.IdleSleep && checkSleep)
            {
                bool allSettled = true, hasAlive = false, hasStraggler = false, hasFarStraggler = false;
                int aliveCnt = 0, progressCnt = 0;
                var sumPos = Vector2.Zero;
                var orig = sq.TargetPos;
                float rallySettleR = sq.RallyParkRadius + 1.0f;
                bool targetOnWall = hasForts && Fortresses.IsOnWallTop(orig);
                int targetFortId = -1;
                if (hasForts)
                {
                    foreach (var ft in Fortresses.Fortresses)
                        if (!ft.IsCamp && ft.ContainsInterior(orig)) { targetFortId = ft.Id; break; }
                }
                foreach (int sid in sq.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    hasAlive = true; aliveCnt++;
                    var sp = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                    sumPos += sp;
                    float spdSq = k.VelXArr[sid] * k.VelXArr[sid] + k.VelYArr[sid] * k.VelYArr[sid];
                    if (spdSq > 0.03f || k.StateArr[sid] == 2) allSettled = false;
                    if (k.KnockbackXArr[sid] * k.KnockbackXArr[sid] + k.KnockbackYArr[sid] * k.KnockbackYArr[sid] > 0.0025f) { allSettled = false; progressCnt++; }
                    if (k.DetourWaypointsArr[sid] != null && k.DetourIndexArr[sid] < k.DetourWaypointsArr[sid].Length) { allSettled = false; hasStraggler = true; }
                    if (useT && Terrain.GetWaterDepth(sp) > TerrainField.ShallowWaterMin) { allSettled = false; progressCnt++; }
                    if (hasForts)
                    {
                        bool sOnWall = Fortresses.IsOnWallTop(sp);
                        if (targetOnWall != sOnWall || Fortresses.GetRampKind(sp) != 0) { allSettled = false; progressCnt++; }
                        else if (targetFortId != -1 && sq.IdleTime < 18.0f)
                        {
                            var tf = Fortresses.GetFortress(targetFortId);
                            if (tf != null && !tf.ContainsInterior(sp)) { allSettled = false; progressCnt++; }
                        }
                    }
                    if (sq.RallyMarch)
                    {
                        float dOrigSq = sp.DistanceSquaredTo(orig);
                        if (k.RallyParkedArr[sid] == 0)
                        {
                            allSettled = false;
                            if (dOrigSq > (rallySettleR + 2.0f) * (rallySettleR + 2.0f)) hasFarStraggler = true;
                            if (dOrigSq > rallySettleR * rallySettleR && IsOpenCorridorClear(sp, orig, sq.Faction))
                                hasStraggler = true;
                        }
                        if (spdSq > 0.06f && dOrigSq > 4.0f) progressCnt++;
                    }
                    else
                    {
                        var slotW = orig + new Vector2(k.SlotOffXArr[sid], k.SlotOffYArr[sid]).Rotated(sq.FinalFacing);
                        float dSlSq = (slotW - sp).LengthSquared();
                        bool slotTrav = IsPointTraversable(slotW, sq.Faction);
                        if (dSlSq > 0.45f * 0.45f && slotTrav)
                        {
                            allSettled = false;
                            if (dSlSq > 16.0f) hasFarStraggler = true;
                            if (dSlSq > 1.0f && IsOpenCorridorClear(sp, slotW, sq.Faction)) hasStraggler = true;
                        }
                        else if (!slotTrav && sp.DistanceSquaredTo(orig) > 64.0f)
                        {
                            allSettled = false;
                            hasFarStraggler = true;
                        }
                        if (dSlSq > 4.0f && spdSq > 0.06f) progressCnt++;
                    }
                }
                if (hasFarStraggler && !sq.UseFlowMarch && !NavGrid.IsTrivialFlat && !sq.HasLongGoal
                    && sq.FinalQueuedLegIndex < 0 && sq.IdleTime >= 0.8f && NavGrid.IsPointInsideWindow(orig, 4.0f))
                {
                    var ff = BuildSquadFlowField(sq, orig);
                    if (ff != null && ff.GoalIdx != -1) { sq.FlowField = ff; sq.UseFlowMarch = true; }
                }
                var centroid = aliveCnt > 0 ? sumPos / aliveCnt : orig;
                float driftSq = centroid.DistanceSquaredTo(sq.PrevCentroid);
                sq.PrevCentroid = centroid;
                bool nearTarget = centroid.DistanceSquaredTo(orig) <= 81.0f || sq.IdleTime >= 26.0f;
                bool allowSettleWithFar = !hasFarStraggler || (sq.IdleTime >= 26.0f && progressCnt == 0 && driftSq < 0.04f);
                int needChecks = hasFarStraggler ? 5 : 2;
                if (hasAlive && allSettled) { sq.IdleSleep = true; sq.UseFlowMarch = false; sq.FlowField = null; }
                else if (hasAlive && !hasStraggler && allowSettleWithFar && nearTarget && sq.IdleTime >= 1.6f && progressCnt == 0 && driftSq < 0.25f)
                {
                    sq.SettleChecks++;
                    if (sq.SettleChecks >= needChecks)
                    {
                        foreach (int sid in sq.SoldierIds)
                        {
                            if (k.AliveArr[sid] != 0) { k.VelXArr[sid] = 0f; k.VelYArr[sid] = 0f; k.StateArr[sid] = 0; }
                        }
                        sq.IdleSleep = true; sq.UseFlowMarch = false; sq.FlowField = null;
                    }
                }
                else sq.SettleChecks = 0;
            }
            if (!sq.IdleSleep) anyAwake = true;
        }
        return anyAwake;
    }

    public void RefreshVision() => VisionSystem.Step(this, 0.0f);

    public void SyncDiplomacyToKernel()
    {
        if (_syncedDiplomacyVer == Diplomacy.Version) return;
        Kernel.SetHostileMask(Diplomacy.HostileMask);
        _syncedDiplomacyVer = Diplomacy.Version;
        // Wake idle squads so newly hostile or newly peaceful factions immediately react
        foreach (var sq in Squads)
        {
            if (sq.SimActive) { sq.IdleSleep = false; sq.SettleChecks = 0; }
        }
    }

    private static int NearestDensityPreset(float spacing)
    {
        int bestIdx = 1;
        float bestErr = float.PositiveInfinity;
        for (int i = 0; i < UnitDefs.DensitySpacings.Length; i++)
        {
            float err = MathF.Abs(UnitDefs.DensitySpacings[i] - spacing);
            if (err < bestErr) { bestErr = err; bestIdx = i; }
        }
        return bestIdx;
    }
}
