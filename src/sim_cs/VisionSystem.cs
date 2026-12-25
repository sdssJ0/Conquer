using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// 2.5D Fog of War, persistent chunked exploration memory, elevation + forest optical attenuation,
/// cavalry close-range fortress recon, per-enemy visibility tiers, fuzzy contact markers,
/// and fading last-known ghosts. Delegates raycasting &amp; classification directly to SimKernel.
/// Ported from src/sim/vision_system.gd.
/// </summary>
public sealed class VisionSystem
{
    public sealed class ContactMarker
    {
        public int SquadId;
        public Vector2 Pos;
        public float Radius;
        public string SizeLabel;
        public bool HasDust;
        public float LastRefreshTime;
    }

    public sealed class LastKnownMarker
    {
        public int SquadId;
        public Vector2 Pos;
        public float RemainingTime;
        public string SizeLabel;
    }

    public Vector2 Origin = new(-80.0f, -55.0f);
    public float CellSize = 2.0f;
    private float _invCellSize = 0.5f;
    public int Width;
    public int Height;

    public float[] EffHeightBuf = Array.Empty<float>();
    public float[] WallBlockBuf = Array.Empty<float>();
    public float[] ForestBuf = Array.Empty<float>();
    public float[] ClarityGrid = Array.Empty<float>();

    public int VisionVersion;
    public int IdentifiedEnemies { get; private set; }
    public float LastUpdateMs;

    public sealed class BearingIndicator
    {
        public int SquadId;
        public int Faction;
        public bool IsHostile;
        public Vector2 OriginPos;
        public float OriginRadiusM;
        public float Angle;
        public float DistanceM;
        public float Strength;
    }

    public readonly Dictionary<int, ContactMarker> ContactMarkers = new();
    public readonly List<LastKnownMarker> LastKnownMarkers = new();
    public readonly List<BearingIndicator> BearingIndicators = new();

    private Vector2 _geomOrigin = Vector2.Inf;
    private int _geomW = -1;
    private int _geomH = -1;
    private int _geomTerrainVer = -1;
    private int _geomStructVer = -1;
    private int _csGeomSyncedVer = -1;
    private int _geomVer;
    private float _forestThreshold = VisionDefs.ForestDensityThreshold;
    private SimKernel _kernel;

    private readonly Dictionary<int, bool> _prevSquadVisible = new();
    private readonly Dictionary<int, Vector2> _prevSquadPos = new();
    private readonly Dictionary<int, string> _prevSquadLabel = new();

    private readonly List<float> _obsX = new();
    private readonly List<float> _obsY = new();
    private readonly List<float> _obsEyeZ = new();
    private readonly List<float> _obsGndH = new();
    private readonly List<float> _obsRange = new();
    private readonly List<Vector3> _obsShape = new();

    public void Reset(SimKernel kernel = null)
    {
        if (kernel != null) _kernel = kernel;
        _kernel?.ClearVisionExplored();
        IdentifiedEnemies = 0;
        ContactMarkers.Clear();
        LastKnownMarkers.Clear();
        BearingIndicators.Clear();
        _prevSquadVisible.Clear();
        _prevSquadPos.Clear();
        _prevSquadLabel.Clear();
        _geomOrigin = Vector2.Inf;
        _geomW = -1;
        _geomH = -1;
        _geomTerrainVer = -1;
        _geomStructVer = -1;
        _csGeomSyncedVer = -1;
        _geomVer = 0;
        VisionVersion++;
        LastUpdateMs = 0.0f;
    }

    public void MarkExploredWorld(Vector2 pos) => _kernel?.MarkVisionExploredWorld(pos);
    public void MarkExploredRect(float minX, float minY, float maxX, float maxY) => _kernel?.MarkVisionExploredRect(minX, minY, maxX, maxY);
    public bool IsExploredWorld(Vector2 pos) => _kernel != null && _kernel.IsVisionExploredWorld(pos);
    public float SampleExploredBilinear(Vector2 pos) => _kernel != null ? _kernel.SampleVisionExploredBilinear(pos) : 0.0f;

    public float SampleClarityWorld(Vector2 pos)
    {
        if (_kernel != null) return _kernel.SampleVisionClarity(pos);
        if (Width <= 0 || Height <= 0 || ClarityGrid.Length == 0) return 0.0f;
        float fx = (pos.X - Origin.X) * _invCellSize;
        float fy = (pos.Y - Origin.Y) * _invCellSize;
        if (fx < 0.0f || fy < 0.0f || fx > Width - 1 || fy > Height - 1) return 0.0f;
        int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
        int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
        float tx = fx - x0, ty = fy - y0;
        int r0 = y0 * Width, r1 = (y0 + 1) * Width;
        float a0 = ClarityGrid[r0 + x0] + (ClarityGrid[r0 + x0 + 1] - ClarityGrid[r0 + x0]) * tx;
        float a1 = ClarityGrid[r1 + x0] + (ClarityGrid[r1 + x0 + 1] - ClarityGrid[r1 + x0]) * tx;
        return a0 + (a1 - a0) * ty;
    }

    public int GetVisibilityTierWorld(Vector2 pos)
    {
        float c = SampleClarityWorld(pos);
        if (c >= VisionDefs.ClearThreshold) return VisionDefs.Clear;
        if (c >= VisionDefs.ObscuredThreshold) return VisionDefs.Obscured;
        return IsExploredWorld(pos) ? VisionDefs.Hidden : VisionDefs.Unexplored;
    }

    private void EnsureGeometryCache(BattleWorld world)
    {
        world.EnsureNavGridReady();
        var ng = world.NavGrid;
        var targetOrigin = ng.Origin;
        int targetW = ng.Width;
        int targetH = ng.Height;
        float targetCs = ng.CellSize;
        if (targetW <= 1 || targetH <= 1) return;

        bool terrainChanged = _geomW != targetW || _geomH != targetH
            || !_geomOrigin.IsEqualApprox(targetOrigin)
            || _geomTerrainVer != world.TerrainVersion
            || CellSize != targetCs;
        if (!terrainChanged && _geomStructVer == world.StructureVersion) return;

        Origin = targetOrigin;
        Width = targetW;
        Height = targetH;
        CellSize = targetCs;
        _invCellSize = 1.0f / MathF.Max(0.001f, CellSize);
        _geomOrigin = targetOrigin;
        _geomW = targetW;
        _geomH = targetH;
        _geomTerrainVer = world.TerrainVersion;
        _geomStructVer = world.StructureVersion;

        int total = Width * Height;
        if (EffHeightBuf.Length != total)
        {
            EffHeightBuf = new float[total];
            WallBlockBuf = new float[total];
            ForestBuf = new float[total];
            ClarityGrid = new float[total];
        }

        if (ng.EffHeight.Length == total)
            Array.Copy(ng.EffHeight, EffHeightBuf, total);
        else
            Array.Clear(EffHeightBuf);
        Array.Copy(EffHeightBuf, WallBlockBuf, total);

        var forts = world.Fortresses;
        if (forts != null && !forts.IsEmpty())
        {
            foreach (var seg in forts.WallSegments)
            {
                if (seg.IsBreached || seg.IsGateOpen || seg.Kind != FortressSystem.KindGate) continue;
                float topH = seg.BaseHeight + seg.WallHeight;
                int gxMin = Math.Clamp((int)MathF.Floor((seg.Aabb.Position.X - Origin.X) * _invCellSize) - 1, 0, Width - 1);
                int gxMax = Math.Clamp((int)MathF.Ceiling((seg.Aabb.End.X - Origin.X) * _invCellSize) + 1, 0, Width - 1);
                int gyMin = Math.Clamp((int)MathF.Floor((seg.Aabb.Position.Y - Origin.Y) * _invCellSize) - 1, 0, Height - 1);
                int gyMax = Math.Clamp((int)MathF.Ceiling((seg.Aabb.End.Y - Origin.Y) * _invCellSize) + 1, 0, Height - 1);
                for (int gy = gyMin; gy <= gyMax; gy++)
                {
                    float wy = Origin.Y + gy * CellSize;
                    int row = gy * Width;
                    for (int gx = gxMin; gx <= gxMax; gx++)
                    {
                        float wx = Origin.X + gx * CellSize;
                        if (seg.ContainsPoint(new Vector2(wx, wy), 0.35f) && topH > WallBlockBuf[row + gx])
                            WallBlockBuf[row + gx] = topH;
                    }
                }
            }
        }

        _geomVer++;
        if (!terrainChanged) return;
        var terrain = world.Terrain;
        bool hasForest = terrain.FieldMode == TerrainField.Mode.InfiniteStream || terrain.HasFixedForest;
        if (!hasForest)
            Array.Clear(ForestBuf);
        else
        {
            for (int gy = 0; gy < Height; gy++)
            {
                float wy = Origin.Y + gy * CellSize;
                int row = gy * Width;
                for (int gx = 0; gx < Width; gx++)
                    ForestBuf[row + gx] = terrain.GetForestDensity(new Vector2(Origin.X + gx * CellSize, wy));
            }
        }
    }

    public void Step(BattleWorld world, float visionDt)
    {
        ulong t0Us = Time.GetTicksUsec();
        EnsureGeometryCache(world);
        float threshold = world.Terrain.ForestThreshold();
        if (threshold != _forestThreshold)
        {
            _forestThreshold = threshold;
            _csGeomSyncedVer = -1;
        }
        if (Width <= 1 || Height <= 1) return;

        var kernel = world.Kernel;
        _kernel = kernel;
        if (_csGeomSyncedVer != _geomVer)
        {
            kernel.SyncVisionGeometry(Width, Height, Origin, CellSize, EffHeightBuf, WallBlockBuf, ForestBuf, _forestThreshold);
            _csGeomSyncedVer = _geomVer;
        }

        CollectObservers(world, kernel);
        kernel.ComputeVisionRays(_obsX.ToArray(), _obsY.ToArray(), _obsEyeZ.ToArray(), _obsGndH.ToArray(), _obsRange.ToArray(), _obsShape.ToArray(),
            VisionDefs.HeightGain, VisionDefs.HeightBonusCap);

        StepFortressRecon(world, kernel, visionDt);
        kernel.RebuildVisionBlur();
        ClarityGrid = kernel.OutVisionClarity;

        UpdateEnemyVisibilityAndMarkers(world, kernel, visionDt);

        VisionVersion++;
        LastUpdateMs = (Time.GetTicksUsec() - t0Us) / 1000.0f;
        world.PerfStats["vision_ms"] = LastUpdateMs;
    }

    private float SampleBufEffHeight(Vector2 pos, BattleWorld world)
    {
        if (Width <= 1 || Height <= 1 || EffHeightBuf.Length == 0) return world.GetEffectiveHeight(pos);
        float fx = (pos.X - Origin.X) * _invCellSize;
        float fy = (pos.Y - Origin.Y) * _invCellSize;
        if (fx >= 0.0f && fy >= 0.0f && fx <= Width - 1 && fy <= Height - 1)
        {
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * Width, r1 = (y0 + 1) * Width;
            float a0 = EffHeightBuf[r0 + x0] + (EffHeightBuf[r0 + x0 + 1] - EffHeightBuf[r0 + x0]) * tx;
            float a1 = EffHeightBuf[r1 + x0] + (EffHeightBuf[r1 + x0 + 1] - EffHeightBuf[r1 + x0]) * tx;
            return a0 + (a1 - a0) * ty;
        }
        return world.GetEffectiveHeight(pos);
    }

    public bool IsCommanderVisionOnly(BattleWorld world) => false;

    private void CollectObservers(BattleWorld world, SimKernel kernel)
    {
        float envVisMult = world.EnvClock != null ? world.EnvClock.GetVisionMultiplier() : 1.0f;

        // Commander-centric FoW: ONLY the living Player Avatar opens live Clear vision!
        // Dispatched player squads outside the Commander's sight mark gray Explored terrain only (no live vision).
        if (IsCommanderVisionOnly(world))
        {
            _obsX.Clear(); _obsY.Clear(); _obsEyeZ.Clear(); _obsGndH.Clear(); _obsRange.Clear(); _obsShape.Clear();
            var av = world.Generals.GetPlayerAvatar();
            if (av != null && av.Alive && world.Generals.TryGetPlayerAvatarPos(world, out var avPos))
            {
                var avSq = world.GetSquad(av.SquadId);
                float gndH = SampleBufEffHeight(avPos, world);
                bool avSleeping = avSq != null && avSq.IsSleeping;
                float avRange = avSleeping ? SanitySystem.SleepVisionRangeM : GeneralSystem.PlayerAvatarVisionRangeM * envVisMult;
                float avEye = avSleeping ? 1.4f : GeneralSystem.PlayerAvatarEyeHeightM;
                var avFace = avSleeping ? Vector2.Zero : Vector2.FromAngle(kernel.FacingArr[av.SoldierId]);
                PushObserver(avPos, gndH, gndH + avEye, avRange, avFace);
            }

            // Dispatched player/allied squads continuously reveal gray Explored fog around themselves (Clarity = 0!)
            foreach (var sq in world.Squads)
            {
                if (sq.Faction != 0 && !world.Diplomacy.IsAllied(0, sq.Faction)) continue;
                if (av != null && sq.Id == av.SquadId) continue;
                if (world.GetSquadAliveCount(sq.Id) <= 0) continue;

                var c = world.GetSquadCentroid(sq.Id);
                float baseR = sq.IsSleeping ? SanitySystem.SleepVisionRangeM
                    : (sq.IsScouting ? (sq.UnitType == UnitDefs.Cavalry ? 32.0f : 24.0f)
                    : (sq.UnitType == UnitDefs.Cavalry || sq.IsCourier ? 26.0f : 18.0f));
                if (world.Terrain != null && !world.Terrain.IsFlat && world.Terrain.IsInForest(c))
                    baseR *= VisionDefs.ForestRangeScale;
                float expR = MathF.Max(8.0f, baseR * envVisMult);
                kernel.MarkVisionExploredCircle(c, expR);
            }

            if (world.Fortresses != null)
            {
                foreach (var f in world.Fortresses.Fortresses)
                {
                    if (f.OwnerFaction != 0) continue;
                    f.Discovered = true;
                    kernel.MarkVisionExploredCircle(f.KeepPos, f.IsCamp ? 24.0f : 34.0f);
                }
            }
            if (world.Waystations != null)
            {
                foreach (var ws in world.Waystations.Stations)
                {
                    if (ws.OwnerFaction != 0) continue;
                    float wh = SampleBufEffHeight(ws.Center, world);
                    PushObserver(ws.Center, wh, wh + VisionDefs.EyeHeightTower * 0.85f, WaystationSystem.VisionRangeM * envVisMult);
                }
            }
            return;
        }

        var sqOffsets = new List<int> { 0 };
        var sqSids = new List<int>();
        var sqFacings = new List<float>();
        var sleepingCamps = new List<Squad>();
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != 0 && !world.Diplomacy.IsAllied(0, sq.Faction)) continue;
            if (sq.IsSleeping)
            {
                sleepingCamps.Add(sq);
                continue;
            }
            sqFacings.Add(sq.AnchorFacing);
            sqSids.AddRange(sq.SoldierIds);
            sqOffsets.Add(sqSids.Count);
        }
        kernel.CollectBlueSquadObservers(
            sqOffsets.ToArray(), sqSids.ToArray(), sqFacings.ToArray(),
            Array.Empty<int>(), Array.Empty<Vector2>(), Array.Empty<byte>(),
            VisionDefs.ForwardOffset, VisionDefs.ForestRangeScale);

        _obsX.Clear(); _obsX.AddRange(kernel.OutObsX);
        _obsY.Clear(); _obsY.AddRange(kernel.OutObsY);
        _obsEyeZ.Clear(); _obsEyeZ.AddRange(kernel.OutObsEyeZ);
        _obsGndH.Clear(); _obsGndH.AddRange(kernel.OutObsGroundH);
        _obsRange.Clear(); _obsRange.AddRange(kernel.OutObsRange);
        _obsShape.Clear(); _obsShape.AddRange(kernel.OutObsShape);

        // Sleeping camps only retain a tight 8m close-perimeter vision circle!
        foreach (var sleepSq in sleepingCamps)
        {
            if (world.GetSquadAliveCount(sleepSq.Id) <= 0) continue;
            var sc = world.GetSquadCentroid(sleepSq.Id);
            float sh = SampleBufEffHeight(sc, world);
            PushObserver(sc, sh, sh + 1.4f, SanitySystem.SleepVisionRangeM);
        }

        if (world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (f.OwnerFaction != 0) continue;
                f.Discovered = true;
                if (f.IsCamp)
                {
                    float ch = SampleBufEffHeight(f.KeepPos, world);
                    PushObserver(f.KeepPos, ch, ch + VisionDefs.EyeHeightCamp, VisionDefs.CampVisionRange * envVisMult);
                }
                else
                {
                    float kh = SampleBufEffHeight(f.KeepPos, world);
                    PushObserver(f.KeepPos, kh, kh + VisionDefs.EyeHeightTower, VisionDefs.FortressVisionRange * envVisMult);
                    foreach (int segId in f.WallSegmentIds)
                    {
                        var seg = world.Fortresses.WallSegments[segId];
                        if (seg.Kind == FortressSystem.KindTower && !seg.IsBreached)
                        {
                            float th = seg.BaseHeight + seg.WallHeight;
                            PushObserver(seg.Center, th, th + VisionDefs.EyeHeightTower, VisionDefs.FortressVisionRange * envVisMult);
                        }
                    }
                }
            }
        }

        if (world.Waystations != null)
        {
            foreach (var ws in world.Waystations.Stations)
            {
                if (ws.OwnerFaction != 0 && (world.Diplomacy == null || !world.Diplomacy.IsAllied(0, ws.OwnerFaction)))
                    continue;
                float wh = SampleBufEffHeight(ws.Center, world);
                PushObserver(ws.Center, wh, wh + VisionDefs.EyeHeightTower * 0.85f, WaystationSystem.VisionRangeM * envVisMult);
            }
        }
    }

    private void PushObserver(Vector2 pos, float gndH, float eyeZ, float maxR, Vector2 facing = default)
    {
        var offset = facing * VisionDefs.ForwardOffset;
        float scale = 1.0f;
        if (facing != Vector2.Zero)
        {
            int cx = (int)MathF.Round((pos.X - Origin.X) * _invCellSize);
            int cy = (int)MathF.Round((pos.Y - Origin.Y) * _invCellSize);
            if ((uint)cx < (uint)Width && (uint)cy < (uint)Height && ForestBuf[cy * Width + cx] >= _forestThreshold)
                scale = VisionDefs.ForestRangeScale;
        }
        _obsShape.Add(new Vector3(offset.X, offset.Y, scale));
        _obsX.Add(pos.X);
        _obsY.Add(pos.Y);
        _obsGndH.Add(gndH);
        _obsEyeZ.Add(eyeZ);
        _obsRange.Add(maxR);
    }

    public float EvaluatePointLos(BattleWorld world, Vector2 fromPos, float fromEyeH, Vector2 toPos, float toBodyH,
        float maxRange, Vector2 facing = default, bool geometryReady = false)
    {
        if (!geometryReady) EnsureGeometryCache(world);
        _kernel ??= world.Kernel;
        if (_csGeomSyncedVer != _geomVer)
        {
            _kernel.SyncVisionGeometry(Width, Height, Origin, CellSize, EffHeightBuf, WallBlockBuf, ForestBuf, _forestThreshold);
            _csGeomSyncedVer = _geomVer;
        }
        bool fromInForest = facing != Vector2.Zero && world.Terrain.IsInForest(fromPos);
        return _kernel.EvaluatePointLos(
            fromPos, fromEyeH, toPos, toBodyH, maxRange, facing, fromInForest,
            VisionDefs.HeightGain, VisionDefs.HeightBonusCap,
            VisionDefs.ForwardOffset, VisionDefs.ForestRangeScale, VisionDefs.RayStepM);
    }

    private void StepFortressRecon(BattleWorld world, SimKernel k, float visionDt)
    {
        if (world.Fortresses == null || world.Fortresses.Fortresses.Count == 0) return;
        int cavTypeId = UnitDefs.GetTypeId(UnitDefs.Cavalry);
        int n = k.SoldierSlots;

        foreach (var f in world.Fortresses.Fortresses)
        {
            if (f.OwnerFaction == 0) { f.Discovered = true; continue; }
            if (f.IsCamp)
            {
                if (!f.Discovered && IsExploredWorld(f.KeepPos)) f.Discovered = true;
                continue;
            }
            if (!f.Discovered)
            {
                if (IsExploredWorld(f.Center)) f.Discovered = true;
                else
                {
                    foreach (int segId in f.WallSegmentIds)
                        if (IsExploredWorld(world.Fortresses.WallSegments[segId].Center)) { f.Discovered = true; break; }
                }
            }

            float outerHw = f.OuterHalfSize.X + VisionDefs.CavReconOuterMargin;
            float outerHh = f.OuterHalfSize.Y + VisionDefs.CavReconOuterMargin;
            float holdHw = f.OuterHalfSize.X + VisionDefs.CavReconHoldMargin;
            float holdHh = f.OuterHalfSize.Y + VisionDefs.CavReconHoldMargin;
            int reconCav = 0, movingCav = 0, holdCav = 0;

            for (int i = 0; i < n; i++)
            {
                if (k.AliveArr[i] == 0 || k.FactionArr[i] != 0 || k.UnitTypeIdArr[i] != cavTypeId) continue;
                if (k.MoraleStateArr[i] >= MoraleDefs.Routing) continue;
                float dx = MathF.Abs(k.PosXArr[i] - f.Center.X);
                float dy = MathF.Abs(k.PosYArr[i] - f.Center.Y);
                if (dx <= holdHw && dy <= holdHh)
                {
                    holdCav++;
                    if (dx <= outerHw && dy <= outerHh)
                    {
                        reconCav++;
                        float vx = k.VelXArr[i], vy = k.VelYArr[i];
                        if (vx * vx + vy * vy > 2.25f) movingCav++;
                    }
                }
            }

            if (reconCav > 0)
            {
                float baseRate = movingCav > 0 ? VisionDefs.CavReconRateMoving : VisionDefs.CavReconRateIdle;
                float coopMult = MathF.Min(1.5f, 1.0f + 0.08f * (reconCav - 1));
                f.IntelProgress = MathF.Min(100.0f, f.IntelProgress + baseRate * coopMult * visionDt);
                if (f.IntelProgress >= VisionDefs.CavReconClearThreshold)
                    f.IntelFreshTimer = VisionDefs.CavReconFreshDuration;
                if (f.IntelProgress >= VisionDefs.CavReconObscuredThreshold)
                {
                    f.Discovered = true;
                    MarkExploredRect(f.Center.X - f.OuterHalfSize.X, f.Center.Y - f.OuterHalfSize.Y,
                        f.Center.X + f.OuterHalfSize.X, f.Center.Y + f.OuterHalfSize.Y);
                }
            }
            else if (holdCav == 0)
            {
                if (f.IntelFreshTimer > 0.0f) f.IntelFreshTimer = MathF.Max(0.0f, f.IntelFreshTimer - visionDt);
                else if (f.IntelProgress > 0.0f) f.IntelProgress = MathF.Max(0.0f, f.IntelProgress - VisionDefs.CavReconDecayRate * visionDt);
            }

            float floorC = 0.0f;
            if (f.IntelProgress >= VisionDefs.CavReconClearThreshold || f.IntelFreshTimer > 0.0f) floorC = 0.72f;
            else if (f.IntelProgress >= VisionDefs.CavReconObscuredThreshold) floorC = 0.25f;
            bool allowLiveInterior = !IsCommanderVisionOnly(world)
                || (world.Generals.TryGetPlayerAvatarPos(world, out var avP) && avP.DistanceSquaredTo(f.Center) <= 88.0f * 88.0f);
            if (floorC > 0.0f && allowLiveInterior)
                k.ApplyVisionInteriorFloor(f.Center.X - f.OuterHalfSize.X, f.Center.Y - f.OuterHalfSize.Y,
                    f.Center.X + f.OuterHalfSize.X, f.Center.Y + f.OuterHalfSize.Y, floorC);
        }
    }

    private void UpdateEnemyVisibilityAndMarkers(BattleWorld world, SimKernel k, float visionDt)
    {
        float simTime = world.SimTime;
        bool fogOn = world.FogOfWarEnabled;
        var fortIntel = new List<float>();
        if (world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (f.OwnerFaction != 0 && !f.IsCamp && (f.IntelProgress >= VisionDefs.CavReconObscuredThreshold || f.IntelFreshTimer > 0.0f))
                {
                    var r = (f.InnerClearRect.Size.X > 0.0f && f.InnerClearRect.Size.Y > 0.0f)
                        ? f.InnerClearRect
                        : new Rect2(f.Center - f.OuterHalfSize, f.OuterHalfSize * 2.0f);
                    fortIntel.Add(r.Position.X); fortIntel.Add(r.Position.Y);
                    fortIntel.Add(r.End.X); fortIntel.Add(r.End.Y);
                    fortIntel.Add(f.IntelProgress); fortIntel.Add(f.IntelFreshTimer);
                }
            }
        }
        var esqOffsets = new List<int> { 0 };
        var esqSids = new List<int>();
        foreach (var sq in world.Squads)
        {
            if (sq.Faction == 0) continue;
            esqSids.AddRange(sq.SoldierIds);
            esqOffsets.Add(esqSids.Count);
        }

        int[] changes = k.ClassifyEnemyVisibility(
            fogOn, simTime,
            Array.Empty<int>(), Array.Empty<Vector2>(), Array.Empty<float>(), Array.Empty<byte>(),
            fortIntel.ToArray(), esqOffsets.ToArray(), esqSids.ToArray(),
            VisionDefs.ClearThreshold, VisionDefs.ObscuredThreshold,
            VisionDefs.TargetInForestConceal, VisionDefs.RecentFireWindow,
            VisionDefs.RecentFireExposure, VisionDefs.ChargeDustExposure,
            VisionDefs.ProximityDetectRadius, VisionDefs.TargetBodyHeight,
            VisionDefs.RayStepM, VisionDefs.CavReconClearThreshold,
            VisionDefs.CavReconObscuredThreshold);

        for (int ci = 0; ci + 1 < changes.Length; ci += 2)
            k.SetSoldierVisibilityDirect(changes[ci], (byte)changes[ci + 1], fogOn);

        var csSqInts = k.OutEnemySquadVisInts;
        var csSqSums = k.OutEnemySquadVisSums;

        LastKnownMarkers.Clear();
        ContactMarkers.Clear();
        BearingIndicators.Clear();

        // Collect observer anchors for directional crescent hints:
        // In Commander-Only FoW, ONLY the Commander senses unseen nearby threats (distant squads rely on couriers!)
        var friendlyAnchors = new List<(Vector2 Pos, float OuterRadiusM)>(8);
        if (IsCommanderVisionOnly(world) && world.Generals.TryGetPlayerAvatarPos(world, out var cmdPos))
        {
            friendlyAnchors.Add((cmdPos, 6.0f));
        }
        else
        {
            foreach (var fsq in world.Squads)
            {
                if ((fsq.Faction == 0 || world.Diplomacy.IsAllied(0, fsq.Faction)) && world.GetSquadAliveCount(fsq.Id) > 0)
                {
                    var c = world.GetSquadCentroid(fsq.Id);
                    float maxDistSq = 4.0f;
                    foreach (int sid in fsq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        float dx = k.PosXArr[sid] - c.X;
                        float dy = k.PosYArr[sid] - c.Y;
                        float dSq = dx * dx + dy * dy;
                        if (dSq > maxDistSq) maxDistSq = dSq;
                    }
                    friendlyAnchors.Add((c, Math.Clamp(MathF.Sqrt(maxDistSq) + 2.4f, 4.2f, 22.0f)));
                }
            }
        }

        bool isFog = world.EnvClock != null && world.EnvClock.WeatherState == (int)WorldClock.Weather.Fog;
        bool isNight = world.EnvClock != null && world.EnvClock.IsNight();
        float senseRadiusM = isFog ? SanitySystem.FogBearingSenseRadiusM : 92.0f;
        float senseRadiusSq = senseRadiusM * senseRadiusM;
        float silentOpenDistM = isFog ? 18.0f : 62.0f;

        IdentifiedEnemies = 0;
        int esqIdx = 0;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction == 0) continue;
            int ii = esqIdx * 4;
            int aliveCnt = csSqInts[ii];
            int clearCnt = csSqInts[ii + 1];
            int obsCnt = csSqInts[ii + 2];
            int vi = esqIdx * 2;
            var allSum = csSqSums[vi + 1];
            esqIdx++;

            // Allied factions are always clearly visible to the player
            if (world.Diplomacy.IsAllied(0, sq.Faction))
            {
                foreach (int sid in sq.SoldierIds)
                    if (k.AliveArr[sid] != 0) k.SetSoldierVisibilityDirect(sid, VisionDefs.Clear, fogOn);
                continue;
            }

            if (aliveCnt <= 0) continue;

            int visibleCnt = clearCnt + obsCnt;
            if (world.Diplomacy.IsHostile(0, sq.Faction))
                IdentifiedEnemies += visibleCnt;

            // Unseen (hidden in fog / behind hills / in dense forest) nearby squads:
            // emit a directional crescent+triangle bearing hint around the nearest friendly squad's perimeter!
            if (fogOn && visibleCnt == 0 && friendlyAnchors.Count > 0)
            {
                var sqPos = sq.AnchorPos;
                float bestSq = senseRadiusSq;
                var bestOrigin = Vector2.Zero;
                float bestRadiusM = 5.0f;
                bool foundOrigin = false;
                for (int fi = 0; fi < friendlyAnchors.Count; fi++)
                {
                    float dSq = friendlyAnchors[fi].Pos.DistanceSquaredTo(sqPos);
                    if (dSq < bestSq)
                    {
                        bestSq = dSq;
                        bestOrigin = friendlyAnchors[fi].Pos;
                        bestRadiusM = friendlyAnchors[fi].OuterRadiusM;
                        foundOrigin = true;
                    }
                }
                if (foundOrigin && bestSq > 9.0f)
                {
                    float dist = MathF.Sqrt(bestSq);
                    // Physically realistic ambush concealment:
                    // Troops lying in wait inside a forest or behind a mountain/hill ridge blind-spot
                    // do NOT emit a bearing indicator unless they fire, fight, or gallop loudly!
                    bool inForest = world.Terrain != null && !world.Terrain.IsFlat && world.Terrain.IsInForest(sqPos);
                    bool recentlyFired = false;
                    bool activelyFighting = false;
                    float spdSqSum = 0.0f;
                    int liveProbe = 0;
                    foreach (int sid in sq.SoldierIds)
                    {
                        if (k.AliveArr[sid] == 0) continue;
                        liveProbe++;
                        if (simTime - k.LastRangedFireTimeArr[sid] <= 2.4f) recentlyFired = true;
                        if (k.EngagedIdArr[sid] >= 0) activelyFighting = true;
                        spdSqSum += k.VelXArr[sid] * k.VelXArr[sid] + k.VelYArr[sid] * k.VelYArr[sid];
                    }
                    float avgSpdSq = liveProbe > 0 ? spdSqSum / liveProbe : 0.0f;
                    bool movingFast = avgSpdSq > 14.0f || sq.Sprint; // cavalry gallop / sprint dust
                    bool movingAny = avgSpdSq > 0.65f;

                    // 1. Forest ambush stealth: silent/slow troops in forest cannot be detected by bearing!
                    if (inForest && !recentlyFired && !activelyFighting && !movingFast)
                        continue;

                    // 2. Mountain/ridge blind-spot stealth: terrain ridge blocking LoS hides quiet ambushers!
                    bool ridgeBlocked = IsTerrainRidgeBlocking(world, bestOrigin, sqPos);
                    if (ridgeBlocked && !recentlyFired && !activelyFighting && !(movingFast && dist <= 42.0f))
                        continue;

                    // 2.5 Night Raid stealth in Night or Fog suppresses bearing cues beyond 24m!
                    if (sq.IsNightRaiding && (isNight || isFog) && !recentlyFired && !activelyFighting && dist > SanitySystem.NightRaidBearingMaxDistM)
                        continue;

                    // 3. Even on open ground, completely stationary silent troops beyond silentOpenDistM don't broadcast noise/dust
                    if (!movingAny && !recentlyFired && !activelyFighting && dist > silentOpenDistM)
                        continue;

                    float angle = (sqPos - bestOrigin).Angle();
                    bool hostile = world.Diplomacy.IsHostile(0, sq.Faction);
                    float proximity = 1.0f - Math.Clamp((dist - 18.0f) / (senseRadiusM - 18.0f), 0.0f, 1.0f);
                    float sizeFactor = Math.Clamp(aliveCnt / 30.0f, 0.35f, 1.0f);
                    float strength = Math.Clamp(0.42f + 0.43f * proximity + 0.15f * sizeFactor, 0.40f, 1.0f);

                    // De-clutter: if another unseen squad is already hinted in almost the exact same direction around this army, keep the closer/hostile one
                    bool merged = false;
                    for (int bi = 0; bi < BearingIndicators.Count; bi++)
                    {
                        var ex = BearingIndicators[bi];
                        if (ex.OriginPos.DistanceSquaredTo(bestOrigin) <= 16.0f && MathF.Abs(Mathf.AngleDifference(ex.Angle, angle)) <= 0.30f)
                        {
                            if ((hostile && !ex.IsHostile) || (hostile == ex.IsHostile && dist < ex.DistanceM))
                            {
                                ex.SquadId = sq.Id;
                                ex.Faction = sq.Faction;
                                ex.IsHostile = hostile;
                                ex.Angle = angle;
                                ex.DistanceM = dist;
                                ex.Strength = MathF.Max(ex.Strength, strength);
                            }
                            merged = true;
                            break;
                        }
                    }
                    if (!merged)
                    {
                        BearingIndicators.Add(new BearingIndicator
                        {
                            SquadId = sq.Id,
                            Faction = sq.Faction,
                            IsHostile = hostile,
                            OriginPos = bestOrigin,
                            OriginRadiusM = bestRadiusM,
                            Angle = angle,
                            DistanceM = dist,
                            Strength = strength,
                        });
                    }
                }
            }
        }
    }

    private static bool IsTerrainRidgeBlocking(BattleWorld world, Vector2 from, Vector2 to)
    {
        if (world?.Terrain == null || world.Terrain.IsFlat) return false;
        float h0 = world.GetEffectiveHeight(from) + 1.8f;
        float h1 = world.GetEffectiveHeight(to) + 1.8f;
        const int samples = 6;
        for (int i = 1; i < samples; i++)
        {
            float t = (float)i / samples;
            var p = from.Lerp(to, t);
            float rayH = Mathf.Lerp(h0, h1, t);
            if (world.GetEffectiveHeight(p) > rayH + 2.2f)
                return true;
        }
        return false;
    }

    private static string SizeLabelForCount(int cnt) => cnt <= 18 ? "小队" : (cnt <= 45 ? "中队" : "大股");
}
