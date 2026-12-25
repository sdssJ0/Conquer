using System;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// High-performance multi-threaded C# simulation kernel exposed to GDScript BattleWorld.
/// Pure data-oriented SoA computation — zero Node, Input, or rendering APIs.
/// </summary>
[GlobalClass]
public partial class SimKernel : RefCounted
{
    private readonly FlatSpatialHash _spatialHash = new(FlatSpatialHash.DefaultCellSize);
    private readonly TerrainFieldCs _terrain = new();
    private readonly FortressFieldCs _fortresses = new();
    private readonly NavGridCs _navGrid = new();
    internal NavGridCs Routes => _navGrid;
    private readonly SteeringKernelCs _steering = new();
    private readonly NavGridCs _recoveryNav = new();
    private int _recoveryTerrainVersion = -1;
    private int _recoveryStructureVersion = -1;
    private readonly CombatKernelCs _combat = new();
    private readonly VisionKernelCs _vision = new();
    private UnitSimulationStats[] _unitStats = Array.Empty<UnitSimulationStats>();
    public int UnitTypeCount => _unitStats.Length;

    internal int SpriteFamily(int type)
    {
        ref readonly var stats = ref _unitStats[type];
        return stats.IsMounted ? 2 : stats.Ranged ? 1 : stats.UsesSpear ? 3 : 0;
    }

    public void SetUnitStats(
        int typeId, float radius, float mass, float speed, float turnRate, float accel,
        float meleeDamage, float meleeRange, float attackInterval,
        float rangedMin, float rangedMax, float rangedInterval, float braceReflectRatio,
        float chargeSpeedRatio, float chargeBuildDist, float chargeDamageBase,
        float chargeKnockback, float chargeMoraleShock, float chargeCooldown,
        bool ranged, bool isMounted, bool canClimbWalls, bool canBrace, bool hasShield, float maxHp, float damageVsMounted = 1f, bool usesSpear = false)
    {
        if ((uint)typeId > byte.MaxValue || typeId > UnitTypeCount)
            throw new ArgumentOutOfRangeException(nameof(typeId));
        if (typeId == UnitTypeCount)
        {
            Array.Resize(ref _unitStats, typeId + 1);
            Array.Resize(ref _unitVisionRange, typeId + 1);
            Array.Resize(ref _unitEyeHeight, typeId + 1);
        }
        _unitStats[typeId] = new UnitSimulationStats(
            radius, mass, speed, turnRate, accel, meleeDamage, meleeRange, attackInterval,
            rangedMin, rangedMax, rangedInterval, braceReflectRatio, chargeSpeedRatio,
            chargeBuildDist, chargeDamageBase, chargeKnockback, chargeMoraleShock,
            chargeCooldown, ranged, isMounted, canClimbWalls, canBrace, hasShield, maxHp, damageVsMounted, usesSpear);
    }

    public float[] OutVisionClarity => _vision.ClarityGrid;
    public byte[] OutFogRg8 => _vision.OutFogRg8;
    public bool OutFogDirty => _vision.OutFogDirty;

    // Squad SoA cache
    private SteeringKernelCs.SquadState[] _squads = Array.Empty<SteeringKernelCs.SquadState>();
    private byte[] _squadSimActive = Array.Empty<byte>();
    private float[] _trailX = Array.Empty<float>();
    private float[] _trailY = Array.Empty<float>();

    public int[] OutNeedAstarIds { get; private set; } = Array.Empty<int>();
    public int[] OutClearDetourIds { get; private set; } = Array.Empty<int>();
    public int[] OutSiegeHitPairs { get; private set; } = Array.Empty<int>();
    public int[] OutRangedReadyIds { get; private set; } = Array.Empty<int>();
    public int[] OutMoraleShockIds { get; private set; } = Array.Empty<int>();
    public float[] OutMoraleShockAmounts { get; private set; } = Array.Empty<float>();
    public int[] OutKilledIds { get; private set; } = Array.Empty<int>();
    public int BleedEventCount => _combat.BleedEventCount;
    public Vector4[] BleedEvents => _combat.BleedEvents;
    public int ImpactEventCount => _combat.ImpactEventCount;
    public Vector3[] ImpactEvents => _combat.ImpactEvents;
    public float[] OutRangedHeights { get; private set; } = Array.Empty<float>();

    // Outputs for BuildFullFlowField
    public int[] OutFlowNextCell { get; private set; } = Array.Empty<int>();
    public float[] OutFlowDistField { get; private set; } = Array.Empty<float>();
    public int OutFlowGoalIdx { get; private set; } = -1;
    public Vector2 OutFlowGoalWorld { get; private set; } = Vector2.Zero;
    public int OutFlowNodesExpanded { get; private set; }
    public bool OutFlowRedirected { get; private set; }
    public bool OutFlowClamped { get; private set; }

    // Outputs for RebuildNavGrid
    public bool OutNavIsTrivialFlat => _navGrid.IsTrivialFlat;
    public byte[] OutNavPassable => _navGrid.Passable;
    public byte[] OutNavNearObstacle => _navGrid.NearObstacle;
    public float[] OutNavBaseCost => _navGrid.BaseCost;
    public float[] OutNavEffHeight => _navGrid.EffHeight;
    public byte[] OutNavIsRamp => _navGrid.IsRamp;
    public byte[] OutNavIsLadder => _navGrid.IsLadder;
    public byte[] OutNavIsRubble => _navGrid.IsRubble;
    public byte[] OutNavIsWallTop => _navGrid.IsWallTop;
    public byte[] OutNavNearFort => _navGrid.NearFort;
    public int[] OutNavRegionId => _navGrid.RegionId;
    public int[] OutNavGroundRegionId => _navGrid.GroundRegionId;

    public int OutFrontHitsDelta => _combat.FrontHitsDelta;
    public int OutFlankHitsDelta => _combat.FlankHitsDelta;
    public int OutRearHitsDelta => _combat.RearHitsDelta;
    public float OutBlueDmgDelta => _combat.BlueDamageTakenDelta;
    public float OutRedDmgDelta => _combat.RedDamageTakenDelta;
    public int OutBlueDeathsDelta => _combat.BlueDeathsDelta;
    public int OutRedDeathsDelta => _combat.RedDeathsDelta;
    public float LastSteerMs { get; private set; }
    public float LastCombatMs { get; private set; }

    public string GetEngineInfo()
        => $"SimKernel C# (.NET {System.Environment.Version}, {System.Environment.ProcessorCount} threads)";

    public void ClearAll()
    {
        _recoveryNav.Clear();
        _recoveryTerrainVersion = -1;
        _recoveryStructureVersion = -1;
        ResetSoldiers();
        _terrain.Clear();
        _fortresses.Clear();
        _navGrid.Clear();
        ResetTerrainChunkPinning();
    }

    // -------------------------------------------------------------------------
    // Environment Sync (called ONLY when dirty version changes — 0 ms on steady ticks!)
    // -------------------------------------------------------------------------

    public int GetSyncedTerrainVersion() => _terrain.SyncedVersion;
    public int GetSyncedStructureVersion() => _fortresses.SyncedVersion;
    public int GetSyncedNavStamp() => _navGrid.SyncedStamp;

    public void SyncTerrainFixed(
        int version,
        bool isFlat,
        Vector2 origin,
        float cellSize,
        int width,
        int height,
        float[] heightGrid,
        float[] waterDepthGrid,
        Vector2[] waterFlowGrid)
    {
        _terrain.SetFixedGrid(version, isFlat, origin.X, origin.Y, cellSize, width, height, heightGrid, waterDepthGrid, waterFlowGrid);
    }

    public void SyncTerrainInfiniteHeader(int version, bool isFlat)
    {
        _terrain.SetInfiniteMode(version, isFlat);
    }

    public void SyncTerrainBridges(TerrainField terrain)
    {
        if (terrain == null) return;
        if (_terrain.SyncedBridgeVersion == terrain.BridgeVersion) return;
        var list = terrain.Bridges;
        var arr = list.Count > 0 ? new TerrainFieldCs.BridgeData[list.Count] : Array.Empty<TerrainFieldCs.BridgeData>();
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i];
            arr[i] = new TerrainFieldCs.BridgeData
            {
                CenterX = b.Center.X,
                CenterY = b.Center.Y,
                HalfLength = b.HalfLength,
                HalfWidth = b.HalfWidth,
                AxisX = b.Axis.X,
                AxisY = b.Axis.Y,
                NormX = b.Normal.X,
                NormY = b.Normal.Y,
                DeckHeight = b.DeckHeight,
                ArchHeight = b.IsStone ? 0.58f : 0.24f,
            };
        }
        _terrain.SetBridges(terrain.BridgeVersion, arr);
    }

    public bool HasTerrainChunk(int cx, int cy) => _terrain.HasChunk(cx, cy);

    public void RetainTerrainChunks(int[] coordinates) => _terrain.RetainChunks(coordinates);

    public int GetTerrainChunkCount() => _terrain.ChunkCount;

    public void PutRoadMask(int cx, int cy, byte[] pixels)
    {
        if (_terrain.TryGetChunkByCoords(cx, cy, out var chunk))
            chunk.RoadMask = pixels.Length == 130 * 130 ? pixels : null;
    }

    public void PutTerrainChunk(
        int cx, int cy, Vector2 origin,
        float[] heightGrid, float[] waterDepthGrid, Vector2[] waterFlowGrid)
    {
        _terrain.PutChunk(cx, cy, origin.X, origin.Y, heightGrid, waterDepthGrid, waterFlowGrid);
    }

    public void SyncFortresses(
        int version,
        bool hasAllBounds,
        Rect2 allBounds,
        int fortCount,
        float[] fortFloats, // 12 floats per fort: cx,cy,ohw,ohh, bMinX,bMinY,bMaxX,bMaxY, cMinX,cMinY,cMaxX,cMaxY
        int[] fortInts,     // 8 or 10 ints per fort: id, owner, isCamp, hasClear, wStart, wCnt, rStart, rCnt [, pStart, pCnt]
        int wallCount,
        float[] wallFloats, // 15 floats per wall
        int[] wallInts,     // 5 ints per wall: id, fortId, faction, kind, isBreached
        int rampCount,
        float[] rampFloats, // 14 floats per ramp
        int[] rampInts,     // 4 ints per ramp: id, fortId, isLadder, active
        int[] fortWallIds,
        int[] fortRampIds,
        float[] polyX = null,
        float[] polyY = null)
    {
        _fortresses.SyncedVersion = version;
        _fortresses.HasAllBounds = hasAllBounds;
        _fortresses.AllMinX = allBounds.Position.X;
        _fortresses.AllMinY = allBounds.Position.Y;
        _fortresses.AllMaxX = allBounds.End.X;
        _fortresses.AllMaxY = allBounds.End.Y;

        int fortIntStride = fortCount > 0 && fortInts.Length >= fortCount * 10 ? 10 : 8;
        var forts = new FortressFieldCs.FortressData[fortCount];
        for (int i = 0; i < fortCount; i++)
        {
            int fi = i * 12;
            int ii = i * fortIntStride;
            forts[i] = new FortressFieldCs.FortressData
            {
                Id = fortInts[ii],
                OwnerFaction = (byte)fortInts[ii + 1],
                IsCamp = (byte)fortInts[ii + 2],
                HasClear = (byte)fortInts[ii + 3],
                WallStart = fortInts[ii + 4],
                WallCount = fortInts[ii + 5],
                RampStart = fortInts[ii + 6],
                RampCount = fortInts[ii + 7],
                PolyStart = fortIntStride >= 10 ? fortInts[ii + 8] : 0,
                PolyCount = fortIntStride >= 10 ? fortInts[ii + 9] : 0,
                Cx = fortFloats[fi],
                Cy = fortFloats[fi + 1],
                OuterHw = fortFloats[fi + 2],
                OuterHh = fortFloats[fi + 3],
                BoundsMinX = fortFloats[fi + 4],
                BoundsMinY = fortFloats[fi + 5],
                BoundsMaxX = fortFloats[fi + 6],
                BoundsMaxY = fortFloats[fi + 7],
                ClearMinX = fortFloats[fi + 8],
                ClearMinY = fortFloats[fi + 9],
                ClearMaxX = fortFloats[fi + 10],
                ClearMaxY = fortFloats[fi + 11],
            };
        }

        var walls = new FortressFieldCs.WallSegData[wallCount];
        for (int i = 0; i < wallCount; i++)
        {
            int fi = i * 15;
            int ii = i * 5;
            walls[i] = new FortressFieldCs.WallSegData
            {
                Id = wallInts[ii],
                FortressId = wallInts[ii + 1],
                Faction = (byte)wallInts[ii + 2],
                Kind = (byte)wallInts[ii + 3],
                IsBreached = (byte)(wallInts[ii + 4] & 1),
                IsGateOpen = (byte)((wallInts[ii + 4] & 2) != 0 ? 1 : 0),
                Cx = wallFloats[fi],
                Cy = wallFloats[fi + 1],
                HalfLen = wallFloats[fi + 2],
                HalfThick = wallFloats[fi + 3],
                Angle = wallFloats[fi + 4],
                CosPos = wallFloats[fi + 5],
                SinPos = wallFloats[fi + 6],
                CosNeg = wallFloats[fi + 7],
                SinNeg = wallFloats[fi + 8],
                BaseH = wallFloats[fi + 9],
                WallH = wallFloats[fi + 10],
                AabbMinX = wallFloats[fi + 11],
                AabbMinY = wallFloats[fi + 12],
                AabbMaxX = wallFloats[fi + 13],
                AabbMaxY = wallFloats[fi + 14],
            };
        }

        var ramps = new FortressFieldCs.RampData[rampCount];
        for (int i = 0; i < rampCount; i++)
        {
            int fi = i * 14;
            int ii = i * 4;
            ramps[i] = new FortressFieldCs.RampData
            {
                Id = rampInts[ii],
                FortressId = rampInts[ii + 1],
                IsLadder = (byte)rampInts[ii + 2],
                Active = (byte)rampInts[ii + 3],
                StartX = rampFloats[fi],
                StartY = rampFloats[fi + 1],
                EndX = rampFloats[fi + 2],
                EndY = rampFloats[fi + 3],
                DirX = rampFloats[fi + 4],
                DirY = rampFloats[fi + 5],
                Length = rampFloats[fi + 6],
                HalfWidth = rampFloats[fi + 7],
                BaseH = rampFloats[fi + 8],
                TopH = rampFloats[fi + 9],
                AabbMinX = rampFloats[fi + 10],
                AabbMinY = rampFloats[fi + 11],
                AabbMaxX = rampFloats[fi + 12],
                AabbMaxY = rampFloats[fi + 13],
            };
        }

        _fortresses.Fortresses = forts;
        _fortresses.Walls = walls;
        _fortresses.Ramps = ramps;
        _fortresses.FortWallIds = fortWallIds;
        _fortresses.FortRampIds = fortRampIds;
        _fortresses.PolyX = polyX ?? Array.Empty<float>();
        _fortresses.PolyY = polyY ?? Array.Empty<float>();
    }

    public void SyncNavGrid(
        int stamp,
        bool isTrivialFlat,
        bool isStreamingWindow,
        int width,
        int height,
        Vector2 origin,
        float cellSize,
        byte[] passable,
        byte[] nearObstacle,
        float[] baseCost,
        float[] effHeight,
        byte[] isRamp,
        byte[] isRubble,
        byte[] nearFort,
        int[] regionId)
    {
        _navGrid.SyncGrid(
            stamp, isTrivialFlat, isStreamingWindow, width, height,
            origin.X, origin.Y, cellSize,
            passable, nearObstacle, baseCost, effHeight, isRamp, isRubble, nearFort, regionId);
    }

    /// <summary>
    /// Rebuilds the NavGrid directly inside multi-threaded C# (~0.7ms on 101x101 = 10,201 cells)
    /// and keeps _navGrid immediately in sync with zero subsequent copy-back!
    /// </summary>
    public void RebuildNavGrid(
        int stamp,
        bool isStreamingWindow,
        int width,
        int height,
        Vector2 origin,
        float cellSize,
        byte[] extraBlocked)
    {
        _navGrid.RebuildGrid(
            stamp, isStreamingWindow, width, height,
            origin.X, origin.Y, cellSize,
            extraBlocked, _terrain, _fortresses);
    }

    /// <summary>
    /// Builds a full-region C# Dijkstra FlowField (&lt;0.6ms) covering 100% of the reachable map
    /// so large armies crossing rivers or besieging walls never fall outside the corridor.
    /// </summary>
    public bool BuildFullFlowField(int squadId, Vector2 startPos, Vector2 goalPos)
    {
        var ff = _navGrid.BuildFullRegionFlowField(
            squadId, startPos.X, startPos.Y, goalPos.X, goalPos.Y,
            _fortresses.HasFortresses, _terrain, _fortresses,
            out int nodesExp, out bool redirected, out bool clamped);
        OutFlowNodesExpanded = nodesExp;
        OutFlowRedirected = redirected;
        OutFlowClamped = clamped;
        if (ff == null || ff.GoalIdx == -1)
        {
            OutFlowGoalIdx = -1;
            OutFlowNextCell = Array.Empty<int>();
            OutFlowDistField = Array.Empty<float>();
            return false;
        }
        OutFlowGoalIdx = ff.GoalIdx;
        OutFlowGoalWorld = new Vector2(ff.GoalX, ff.GoalY);
        OutFlowNextCell = ff.NextCell;
        OutFlowDistField = ff.DistField;
        return true;
    }

    public bool HasValidFlowField(int squadId, int expectedStamp, int expectedGoalIdx)
        => _navGrid.HasValidFlowField(squadId, expectedStamp, expectedGoalIdx);

    public void SyncSquadFlowField(
        int squadId,
        int builtNavStamp,
        int goalIdx,
        Vector2 goalWorld,
        int width,
        int height,
        Vector2 origin,
        float cellSize,
        int[] nextCell,
        float[] distField)
    {
        _navGrid.SetSquadFlowField(
            squadId, builtNavStamp, goalIdx, goalWorld.X, goalWorld.Y,
            width, height, origin.X, origin.Y, cellSize, nextCell, distField);
    }

    public void RemoveSquadFlowField(int squadId) => _navGrid.RemoveSquadFlowField(squadId);

    public bool AliasSquadFlowField(int dstSquadId, int srcSquadId)
        => _navGrid.AliasSquadFlowField(dstSquadId, srcSquadId);

    public Vector2[] ExtractFlowPath(int ownerSquadId, Vector2 startPos)
        => _navGrid.ExtractSmoothedFlowPath(ownerSquadId, startPos.X, startPos.Y, _fortresses.HasFortresses, _terrain, _fortresses);

    public bool CanTraverseGround(Vector2 from, Vector2 to)
        => _terrain.IsGroundSegmentPassable(from.X, from.Y, to.X, to.Y);

    public bool HasGroundSample(Vector2 point) => _terrain.IsResidentAt(point.X, point.Y);

    public bool CanTraverseCorridor(Vector2 from, Vector2 to, int faction)
        => _navGrid.IsSegmentSteppable(from.X, from.Y, to.X, to.Y, _fortresses.HasFortresses, _terrain, _fortresses, faction);

    // The shared grid stores the upper walkway. Bridge the lower passage per order
    // without opening it to the other faction or connecting ground to the wall top.
    public Vector2[] FriendlyGateRoute(Vector2 start, Vector2 goal, int faction)
    {
        bool Clear(Vector2 a, Vector2 b) => _navGrid.IsSegmentSteppable(a.X, a.Y, b.X, b.Y,
            true, _terrain, _fortresses, faction, true);
        if (faction < 0 || _fortresses.IsOnWallTop(start.X, start.Y) ||
            _fortresses.IsOnWallTop(goal.X, goal.Y)) return Array.Empty<Vector2>();
        float best = float.PositiveInfinity;
        Vector2 entry = default, exit = default;
        foreach (ref readonly var gate in _fortresses.Walls.AsSpan())
        {
            if (gate.Kind != FortressFieldCs.KindGate || gate.IsBreached != 0 || gate.Faction != faction) continue;
            Vector2 center = new(gate.Cx, gate.Cy);
            Vector2 n = new(-gate.SinPos, gate.CosPos);
            float side = (start - center).Dot(n);
            if (side * (goal - center).Dot(n) >= 0) continue;
            Vector2 offset = n * (MathF.Sign(side) * (gate.HalfThick + 1.5f));
            Vector2 a = center + offset, b = center - offset;
            float length = start.DistanceTo(a) + a.DistanceTo(b) + b.DistanceTo(goal);
            if (length >= best || length > start.DistanceTo(goal) + 36f) continue;
            if (!Clear(a, b) || !Clear(start, a) || !Clear(b, goal)) continue;
            entry = a;
            exit = b;
            best = length;
        }
        if (!float.IsFinite(best)) return Array.Empty<Vector2>();
        return Clear(start, goal) ? new[] { goal } : new[] { entry, exit, goal };
    }

    public Vector2[] FindLocalRecoveryPath(Vector2 start, Vector2 goal, bool canClimb, int faction)
    {
        const int size = 65;
        if (_recoveryTerrainVersion != _terrain.SyncedVersion || _recoveryStructureVersion != _fortresses.SyncedVersion
            || !_recoveryNav.IsPointInsideWindow(start.X, start.Y, 16f))
        {
            Vector2 center = start + (goal - start).LimitLength(16f);
            Vector2 origin = (center - new Vector2(32f, 32f)).Round() + new Vector2(0.5f, 0.5f);
            _recoveryNav.RebuildGrid(0, _terrain.IsInfiniteStream, size, size, origin.X, origin.Y, 1f,
                Array.Empty<byte>(), _terrain, _fortresses);
            _recoveryTerrainVersion = _terrain.SyncedVersion;
            _recoveryStructureVersion = _fortresses.SyncedVersion;
        }
        return _recoveryNav.FindRecoveryPath(start, goal, canClimb, faction, _terrain, _fortresses);
    }

    // -------------------------------------------------------------------------
    // Phase 4B: Smooth 2.5D Fog of War C# Acceleration & RG8 Packer
    // -------------------------------------------------------------------------

    public void ClearVisionExplored() => _vision.ClearExplored();
    public void MarkVisionExploredWorld(Vector2 pos) => _vision.MarkExploredWorld(pos.X, pos.Y);
    public void MarkVisionExploredRect(float minX, float minY, float maxX, float maxY)
        => _vision.MarkExploredRect(minX, minY, maxX, maxY);
    public void MarkVisionExploredCircle(Vector2 pos, float radiusM)
        => _vision.MarkExploredCircle(pos.X, pos.Y, radiusM);
    public bool IsVisionExploredWorld(Vector2 pos) => _vision.IsExploredWorld(pos.X, pos.Y);
    public float SampleVisionExploredBilinear(Vector2 pos) => _vision.SampleExploredBilinear(pos.X, pos.Y);
    public float SampleVisionClarity(Vector2 pos) => _vision.SampleClarity(pos.X, pos.Y);

    public void SyncVisionGeometry(
        int width,
        int height,
        Vector2 origin,
        float cellSize,
        float[] effHeight,
        float[] wallBlockHeight,
        float[] forestDensity,
        float forestThreshold)
    {
        _vision.SyncGeometry(width, height, origin.X, origin.Y, cellSize, effHeight, wallBlockHeight, forestDensity, forestThreshold);
    }

    public void ComputeVisionRays(
        float[] obsX,
        float[] obsY,
        float[] obsEyeZ,
        float[] obsGroundH,
        float[] obsRange, Vector3[] shapes, float heightGain, float heightCap)
    {
        _vision.ComputeSmoothVision(obsX, obsY, obsEyeZ, obsGroundH, obsRange, shapes, heightGain, heightCap);
    }

    public void ApplyVisionInteriorFloor(float minX, float minY, float maxX, float maxY, float floorC)
        => _vision.ApplyInteriorClarityFloor(minX, minY, maxX, maxY, floorC);

    public void RebuildVisionBlur() => _vision.RebuildVisualBlur();

    public bool UpdateFogTextureBuffer(
        int fogW,
        int fogH,
        Vector2 covOrigin,
        Vector2 covSize,
        float smoothAlpha,
        bool forceSnap)
    {
        return _vision.UpdateFogTextureBuffer(fogW, fogH, covOrigin.X, covOrigin.Y, covSize.X, covSize.Y, smoothAlpha, forceSnap);
    }

    public byte[] BakeSmoothTerrainRgba(
        float[] hGrid,
        float[] wGrid,
        int gw,
        int gh,
        float cs,
        int texW,
        int texH,
        float[] treesFlat,
        float chunkSpanPx)
    {
        return TerrainBakerCs.BakeSmoothTerrainRgba(hGrid, wGrid, gw, gh, cs, texW, texH, treesFlat, chunkSpanPx);
    }

    // -------------------------------------------------------------------------
    // Main Per-Tick Multi-Threaded Simulation Step (1 single call per tick!)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs SpatialHash rebuild, multi-threaded Steering + Collision, post-move SpatialHash rebuild,
    /// and multi-threaded Combat resolution inside a single C# boundary call.
    /// </summary>
    public void StepAll(
        int n,
        float dt,
        float simTime,
        int tickCount,
        bool anyAwake,
        bool checkSimActive,
        bool captureBleeds,
        bool captureImpacts,
        // Sparse soldier edits. Unchanged rows remain in the kernel.
        float[] inSoldierFloats,  // edits * 22
        int[] inSoldierInts,      // edits * 4: squad index, engaged ID, kills, soldier ID
        byte[] inSoldierBytes,    // edits * 9: alive, faction, unitTypeId, state, rallyParked, hasDetour, moraleState, allyBypassSide, spotted
        // Packed squad inputs (indexed by squad_id up to squadCount):
        int squadCount,
        float[] inSquadFloats,    // squadCount * 9: anchors, target, final facing, rally radius, spacing, column blend
        int[] inSquadInts,        // squadCount * 5 header, then formation commands
        byte[] inSquadBytes,      // squadCount * 9: faction, simActive, idleSleep, forceMarch, melee, ranged, useFlow, rallyMarch, hasLongGoal
        float[] inTrailXY)
    {
        if (_soldierCount != n)
            throw new InvalidOperationException("Roster must be created through SpawnSoldiers before stepping");
        if (n <= 0)
        {
            LastSteerMs = 0f;
            LastCombatMs = 0f;
            OutNeedAstarIds = Array.Empty<int>();
            OutClearDetourIds = Array.Empty<int>();
            OutSiegeHitPairs = Array.Empty<int>();
            OutRangedReadyIds = Array.Empty<int>();
            PublishShotScales();
            OutRangedHeights = Array.Empty<float>();
            OutMoraleShockIds = Array.Empty<int>();
            OutMoraleShockAmounts = Array.Empty<float>();
            OutKilledIds = Array.Empty<int>();
            return;
        }


        int edits = inSoldierBytes.Length / 9;
        if (inSoldierFloats.Length != edits * 22 || inSoldierInts.Length != edits * 4 || inSoldierBytes.Length != edits * 9)
            throw new ArgumentException("Mismatched soldier edit buffers");
        for (int row = 0; row < edits; row++)
        {
            int fi = row * 22;
            int ii = row * 4;
            int bi = row * 9;
            int i = inSoldierInts[ii + 3];
            if ((uint)i >= (uint)n) throw new ArgumentOutOfRangeException(nameof(inSoldierInts));
            if (_handles[i] == 0) continue;
            if (_alive[i] != inSoldierBytes[bi] || _faction[i] != inSoldierBytes[bi + 1])
            {
                if (_alive[i] != 0) AddLiving(_faction[i], -1);
                if (inSoldierBytes[bi] != 0) AddLiving(inSoldierBytes[bi + 1], 1);
                else DeathCount++;
            }
            _visual[i].Override = false;
            _visual[i].StartFacing = inSoldierFloats[fi + 4];
            _edited[i] = true;
            _spotted[i] = inSoldierBytes[bi + 8];
            _posX[i] = inSoldierFloats[fi];
            _posY[i] = inSoldierFloats[fi + 1];
            _velX[i] = inSoldierFloats[fi + 2];
            _velY[i] = inSoldierFloats[fi + 3];
            _facing[i] = inSoldierFloats[fi + 4];
            _hp[i] = inSoldierFloats[fi + 5];
            _attackCd[i] = inSoldierFloats[fi + 6];
            _lastCombatTime[i] = inSoldierFloats[fi + 7];
            _stuckTimer[i] = inSoldierFloats[fi + 8];
            _detourCd[i] = inSoldierFloats[fi + 9];
            _slotOffX[i] = inSoldierFloats[fi + 10];
            _slotOffY[i] = inSoldierFloats[fi + 11];
            _detourX[i] = inSoldierFloats[fi + 12];
            _detourY[i] = inSoldierFloats[fi + 13];
            _chargeLevel[i] = inSoldierFloats[fi + 14];
            _chargeDistAccum[i] = inSoldierFloats[fi + 15];
            _chargeImpactCd[i] = inSoldierFloats[fi + 16];
            _braceFactor[i] = inSoldierFloats[fi + 17];
            _knockbackX[i] = inSoldierFloats[fi + 18];
            _knockbackY[i] = inSoldierFloats[fi + 19];
            _routDirX[i] = inSoldierFloats[fi + 20];
            _routDirY[i] = inSoldierFloats[fi + 21];

            _squadId[i] = inSoldierInts[ii];
            _engagedId[i] = inSoldierInts[ii + 1];
            _kills[i] = inSoldierInts[ii + 2];

            _alive[i] = inSoldierBytes[bi];
            _faction[i] = inSoldierBytes[bi + 1];
            _unitTypeId[i] = inSoldierBytes[bi + 2];
            _state[i] = inSoldierBytes[bi + 3];
            _rallyParked[i] = inSoldierBytes[bi + 4];
            _hasDetour[i] = inSoldierBytes[bi + 5];
            _moraleState[i] = inSoldierBytes[bi + 6];
            _allyBypassSide[i] = inSoldierBytes[bi + 7];
        }

        // Unpack squads
        if (_squads.Length != squadCount)
        {
            _squads = new SteeringKernelCs.SquadState[squadCount];
            _squadSimActive = new byte[_squads.Length];
        }
        for (int s = 0; s < squadCount; s++)
        {
            int fi = s * 9;
            int ii = s * 5;
            int bi = s * 9;
            _squadSimActive[s] = inSquadBytes[bi + 1];
            _squads[s] = new SteeringKernelCs.SquadState
            {
                Id = inSquadInts[ii],
                SiegeTargetWallId = inSquadInts[ii + 1],
                TrailStart = inSquadInts[ii + 2],
                TrailCount = inSquadInts[ii + 3],
                AttackTarget = inSquadInts[ii + 4],
                AnchorX = inSquadFloats[fi],
                AnchorY = inSquadFloats[fi + 1],
                AnchorFacing = inSquadFloats[fi + 2],
                TargetX = inSquadFloats[fi + 3],
                TargetY = inSquadFloats[fi + 4],
                FinalFacing = inSquadFloats[fi + 5],
                RallyParkRadius = inSquadFloats[fi + 6],
                Faction = inSquadBytes[bi],
                SimActive = inSquadBytes[bi + 1],
                IdleSleep = inSquadBytes[bi + 2],
                ForceMarch = inSquadBytes[bi + 3],
                EnemyWithinMelee = inSquadBytes[bi + 4],
                EnemyWithinRanged = inSquadBytes[bi + 5],
                UseFlowMarch = inSquadBytes[bi + 6],
                RallyMarch = inSquadBytes[bi + 7],
                HasLongGoal = (byte)(inSquadBytes[bi + 8] & 1),
                OnRoad = (byte)((inSquadBytes[bi + 8] & 2) != 0 ? 1 : 0),
            };
        }

        int trailPts = inTrailXY.Length / 2;
        if (_trailX.Length < trailPts)
        {
            _trailX = new float[Math.Max(trailPts, 32)];
            _trailY = new float[Math.Max(trailPts, 32)];
        }
        for (int t = 0; t < trailPts; t++)
        {
            _trailX[t] = inTrailXY[t * 2];
            _trailY[t] = inTrailXY[t * 2 + 1];
        }

        bool hasMarchSlots = inSquadInts.Length > squadCount * 5;
        if (anyAwake && hasMarchSlots)
            PrepareMarchSlots(n, inSquadInts, squadCount * 5, inSquadFloats);

        // 1. Pre-movement spatial hash rebuild
        _spatialHash.Rebuild(n, _posX, _posY, _alive, _faction, _squadId, _squadSimActive, checkSimActive);

        // Compute per-squad foot-pace speed cap so Cavalry & Generals merged with Infantry match infantry speed!
        for (int i = 0; i < n; i++)
        {
            if (_alive[i] == 0) continue;
            int sqi = _squadId[i];
            if ((uint)sqi >= (uint)squadCount) continue;
            ref readonly var u = ref _unitStats[_unitTypeId[i]];
            if (!u.IsMounted)
            {
                float cur = _squads[sqi].FormationSpeedCap;
                if (cur <= 0.0f || u.Speed < cur) _squads[sqi].FormationSpeedCap = u.Speed;
            }
        }

        // 2. Multi-threaded Steering & Integration
        long tSteer0 = System.Diagnostics.Stopwatch.GetTimestamp();
        bool ranSteering = false;
        if (anyAwake)
        {
            _steering.Step(
                n, dt, tickCount,
                _posX, _posY, _velX, _velY, _facing,
                _alive, _faction, _unitTypeId, _unitStats, _state, _moraleState,
                _squadId, hasMarchSlots ? _marchX : _slotOffX, hasMarchSlots ? _marchY : _slotOffY, _engagedId,
                _rallyParked, _allyBypassSide, _stuckTimer, _detourCd, _hasDetour, _detourX, _detourY,
                _chargeLevel, _chargeDistAccum, _braceFactor, _knockbackX, _knockbackY, _routDirX, _routDirY, _stamina,
                _squads, _trailX, _trailY,
                _spatialHash, _terrain, _fortresses, _navGrid);

            Array.Copy(_steering.OutPosX, _posX, n);
            Array.Copy(_steering.OutPosY, _posY, n);
            Array.Copy(_steering.OutVelX, _velX, n);
            Array.Copy(_steering.OutVelY, _velY, n);
            Array.Copy(_steering.OutFacing, _facing, n);
            Array.Copy(_steering.OutState, _state, n);
            Array.Copy(_steering.OutEngaged, _engagedId, n);
            Array.Copy(_steering.OutRallyParked, _rallyParked, n);
            Array.Copy(_steering.OutAllyBypassSide, _allyBypassSide, n);
            Array.Copy(_steering.OutStuckTimer, _stuckTimer, n);
            Array.Copy(_steering.OutDetourCd, _detourCd, n);
            Array.Copy(_steering.OutChargeLevel, _chargeLevel, n);
            Array.Copy(_steering.OutChargeDistAccum, _chargeDistAccum, n);
            Array.Copy(_steering.OutBraceFactor, _braceFactor, n);
            Array.Copy(_steering.OutKnockbackX, _knockbackX, n);
            Array.Copy(_steering.OutKnockbackY, _knockbackY, n);

            // Post-movement spatial hash rebuild inside C#
            _spatialHash.Rebuild(n, _posX, _posY, _alive, _faction, _squadId, _squadSimActive, checkSimActive);
            ranSteering = true;
        }
        long tSteer1 = System.Diagnostics.Stopwatch.GetTimestamp();
        LastSteerMs = (float)((tSteer1 - tSteer0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

        // 3. Multi-threaded Combat target selection + deterministic apply
        long tCombat0 = System.Diagnostics.Stopwatch.GetTimestamp();
        ExpireEffects(simTime);
        _combat.Step(
            n, dt, simTime,
            _posX, _posY, _velX, _velY, _facing,
            _hp, _attackCd, _lastCombatTime,
            _alive, _spotted, _faction, _unitTypeId, _unitStats, _combatScale, _state, _moraleState, _stamina,
            _chargeLevel, _chargeDistAccum, _chargeImpactCd, _braceFactor, _knockbackX, _knockbackY,
            _squadId, _engagedId, _kills,
            _squads, _spatialHash, _terrain, _fortresses,
            _steering.EffH, ranSteering && _fortresses.HasFortresses, captureBleeds, captureImpacts);
        long tCombat1 = System.Diagnostics.Stopwatch.GetTimestamp();
        LastCombatMs = (float)((tCombat1 - tCombat0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

        foreach (int id in _combat.KilledIds)
        {
            _effects.Remove(_handles[id]);
            AddLiving(_faction[id], -1);
            DeathCount++;
        }

        int astarCnt = 0;
        int clearDetourCnt = 0;
        ChangedSoldierCount = DetailCount = 0;
        if (PublishDebugSnapshots && _published.Length < n)
        {
            Array.Resize(ref _published, _handles.Length);
            Array.Resize(ref _changedIds, _handles.Length);
            Array.Resize(ref _detailChanged, _handles.Length);
        }
        float invDt = 1.0f / Math.Max(dt, 0.001f);
        for (int i = 0; i < n; i++)
        {
            if (_handles[i] == 0) continue;
            ref var visual = ref _visual[i];
            visual.Turn = visual.StartFacing == _facing[i] ? 0 : Mathf.AngleDifference(visual.StartFacing, _facing[i]) * invDt;
            visual.StartFacing = _facing[i];
            if (PublishDebugSnapshots)
            {
                var current = ReadSoldier(i);
                if (!_wasPublishing || _edited[i] || current != _published[i])
                {
                    _detailChanged[i] = !_wasPublishing || _edited[i] || DetailsDiffer(current, _published[i]);
                    _published[i] = current;
                    _changedIds[ChangedSoldierCount++] = i;
                }
            }
            _edited[i] = false;
            if (ranSteering)
            {
                if (_steering.OutNeedAstar[i] != 0) astarCnt++;
                if (_steering.OutClearDetour[i] != 0) clearDetourCnt++;
            }
        }

        if (PublishDebugSnapshots) PublishSoldiers();
        _wasPublishing = PublishDebugSnapshots;

        if (astarCnt == 0) OutNeedAstarIds = Array.Empty<int>();
        else
        {
            var arr = new int[astarCnt];
            int p = 0;
            for (int i = 0; i < n; i++) if (_steering.OutNeedAstar[i] != 0) arr[p++] = i;
            OutNeedAstarIds = arr;
        }

        if (clearDetourCnt == 0) OutClearDetourIds = Array.Empty<int>();
        else
        {
            var arr = new int[clearDetourCnt];
            int p = 0;
            for (int i = 0; i < n; i++) if (_steering.OutClearDetour[i] != 0) arr[p++] = i;
            OutClearDetourIds = arr;
        }

        OutSiegeHitPairs = _combat.SiegeHitPairs.Count == 0 ? Array.Empty<int>() : _combat.SiegeHitPairs.ToArray();
        OutRangedReadyIds = _combat.RangedReadyIds.Count == 0 ? Array.Empty<int>() : _combat.RangedReadyIds.ToArray();
        PublishShotScales();
        OutMoraleShockIds = _combat.MoraleShockIds.Count == 0 ? Array.Empty<int>() : _combat.MoraleShockIds.ToArray();
        OutMoraleShockAmounts = _combat.MoraleShockAmounts.Count == 0 ? Array.Empty<float>() : _combat.MoraleShockAmounts.ToArray();
        OutKilledIds = _combat.KilledIds.Count == 0 ? Array.Empty<int>() : _combat.KilledIds.ToArray();
        // Heights have the same order as the ready pairs, never the roster.
        if (OutRangedReadyIds.Length == 0 || (_terrain.IsFlat && !_fortresses.HasFortresses))
        {
            OutRangedHeights = Array.Empty<float>();
            return;
        }
        var heights = _combat.LastEffH;
        if (OutRangedHeights.Length != OutRangedReadyIds.Length)
            OutRangedHeights = new float[OutRangedReadyIds.Length];
        for (int j = 0; j < OutRangedReadyIds.Length; j++)
        {
            int id = OutRangedReadyIds[j];
            OutRangedHeights[j] = heights.Length >= n ? heights[id] :
                SampleEffectiveHeight(new Vector2(_posX[id], _posY[id]));
        }
    }

    /// <summary>
    /// Fast C# spatial-hash query for projectile ground impact (reuses post-move FlatSpatialHash).
    /// Returns nearest living enemy soldier index within radius, or -1.
    /// </summary>
    public void SetHostileMask(byte[] mask) => _spatialHash.SetHostileMask(mask);

    public int QueryProjectileHit(Vector2 impactPos, float radius, int shooterFaction)
    {
        Span<int> buf = stackalloc int[8];
        int cnt = _spatialHash.QueryEnemies(impactPos.X, impactPos.Y, radius, (byte)shooterFaction, buf, 8);
        int bestId = -1;
        float bestDistSq = float.PositiveInfinity;
        for (int k = 0; k < cnt; k++)
        {
            int cid = buf[k];
            if (_alive[cid] == 0) continue;
            float dx = impactPos.X - _posX[cid];
            float dy = impactPos.Y - _posY[cid];
            float dSq = dx * dx + dy * dy;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestId = cid;
            }
        }
        return bestId;
    }

    /// <summary>
    /// Fast C# spatial-hash radius query for Keep capture (reuses post-move FlatSpatialHash).
    /// </summary>
    public int[] QueryRadiusIds(Vector2 pos, float radius)
    {
        Span<int> buf = stackalloc int[256];
        int cnt = _spatialHash.QueryRadius(pos.X, pos.Y, radius, buf, 256);
        if (cnt == 0) return Array.Empty<int>();
        var res = new int[cnt];
        for (int i = 0; i < cnt; i++) res[i] = buf[i];
        return res;
    }

    /// <summary>
    /// Fast C# enemy proximity check for out-of-combat healing.
    /// </summary>
    public bool SeesRecentShot(Vector2 target, double ground, double bodyHeight, double step)
        => _vision.SeesRecentShot(target, ground, bodyHeight, step);

    public bool HasVisibleEnemyNear(Vector2 pos, float radius, int myFaction)
        => _spatialHash.HasEnemyWithin(pos.X, pos.Y, radius, (byte)myFaction, false, 0f, null, 0f, _vision);

    public bool HasEnemyNear(Vector2 pos, float radius, int myFaction)
    {
        return _spatialHash.HasEnemyWithin(pos.X, pos.Y, radius, (byte)myFaction, false, 0f, _steering.EffH, 999f);
    }

    /// <summary>
    /// Samples effective height using C# TerrainFieldCs + FortressFieldCs.
    /// </summary>
    public float SampleEffectiveHeight(Vector2 pos)
    {
        float th = _terrain.IsFlat ? 0f : _terrain.GetHeight(pos.X, pos.Y);
        return _fortresses.HasFortresses ? _fortresses.SampleEffectiveHeightAndFlags(pos.X, pos.Y, th, out _) : th;
    }
}

public readonly record struct UnitSimulationStats(
    float Radius, float Mass, float Speed, float TurnRate, float Accel,
    float MeleeDamage, float MeleeRange, float AttackInterval,
    float RangedMin, float RangedMax, float RangedInterval,
    float BraceReflectRatio, float ChargeSpeedRatio, float ChargeBuildDist,
    float ChargeDamageBase, float ChargeKnockback, float ChargeMoraleShock, float ChargeCooldown,
    bool Ranged, bool IsMounted, bool CanClimbWalls, bool CanBrace, bool HasShield, float MaxHp, float DamageVsMounted, bool UsesSpear);
