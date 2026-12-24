using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// High-level navigation coordinator wrapping SimKernel's native NavGridCs, RouteSearch, and NavigationWindow.
/// Ported from src/sim/nav_grid.gd (eliminating duplicate GDScript grid builders).
/// </summary>
public sealed class NavGrid
{
    public const float MaxStepHeight = 2.6f;
    public const float RampMaxStepHeight = 5.6f;
    public const float FordBaseCost = 2.4f;
    public const int GoalSnapMaxRing = 10;
    public const int MaxExpandedNodes = 2200;

    public const int StreamWindowCells = 101;
    public const float StreamAlignM = 16.0f;
    public const float StreamRecenterDist = 48.0f;
    public const float StreamClampInset = 8.0f;

    public sealed class FlowField
    {
        public Vector2 GoalWorld = Vector2.Zero;
        public Vector2 RawGoalWorld = Vector2.Inf;
        public int GoalIdx = -1;
        public int GoalRegion;
        public int BuiltNavStamp = -1;
        public int CsOwnerSquadId = -1;
        public int Width;
        public int Height;
        public Vector2 Origin;
        public float CellSize = 2.0f;
        public float InvCellSize = 0.5f;
        public int[] NextCell = Array.Empty<int>();
        public float[] DistField = Array.Empty<float>();

        public bool IsValidFor(NavGrid nav) =>
            nav != null && BuiltNavStamp == nav.RebuildStamp && GoalIdx != -1 && NextCell.Length == nav.Width * nav.Height;

        public bool TrySampleDist(Vector2 worldPos, out float dist)
        {
            dist = float.PositiveInfinity;
            if (Width <= 0 || Height <= 0 || DistField.Length != Width * Height) return false;
            int gx = Math.Clamp((int)MathF.Floor((worldPos.X - Origin.X) * InvCellSize + 0.5f), 0, Width - 1);
            int gy = Math.Clamp((int)MathF.Floor((worldPos.Y - Origin.Y) * InvCellSize + 0.5f), 0, Height - 1);
            int idx = gy * Width + gx;
            float d = DistField[idx];
            if (!float.IsFinite(d) || d >= 1e19f) return false;
            dist = d;
            return true;
        }
    }

    public Vector2 Origin = TerrainField.DefaultOrigin;
    public float CellSize = TerrainField.DefaultCellSize;
    public int Width = TerrainField.DefaultWidth;
    public int Height = TerrainField.DefaultHeight;
    public bool IsTrivialFlat = true;

    public byte[] Passable = Array.Empty<byte>();
    public byte[] NearObstacle = Array.Empty<byte>();
    public float[] BaseCost = Array.Empty<float>();
    public float[] EffHeight = Array.Empty<float>();
    public byte[] IsRamp = Array.Empty<byte>();
    public byte[] IsLadder = Array.Empty<byte>();
    public byte[] IsRubble = Array.Empty<byte>();
    public byte[] IsWallTop = Array.Empty<byte>();
    public byte[] NearFort = Array.Empty<byte>();
    public int[] RegionId = Array.Empty<int>();
    public int[] GroundRegionId = Array.Empty<int>();

    public int BuiltTerrainVersion = -1;
    public int BuiltStructureVersion = -1;
    public int RebuildStamp;
    public int LastNodesExpanded;
    public bool LastGoalClampedToWindow;
    public bool IsStreamingWindow;
    public Vector2 WindowCenter = Vector2.Zero;
    private int _lastGoalSnappedIdx = -1;
    private bool _lastGoalRedirected;

    private TerrainField _terrainRef;
    private FortressSystem _fortressesRef;
    private SimKernel _kernelRef;
    private bool _hasFortresses;
    private float _invCellSize = 0.5f;

    private readonly RouteSearch _routes = new();
    private int _routeStamp = -1;
    public readonly NavigationWindow Planner = new();

    public NavGrid()
    {
        Planner.Configure((StreamWindowCells - 1) * TerrainField.ChunkCellSize, StreamAlignM, TerrainField.ChunkSizeM);
    }

    private void PrepareRoutes()
    {
        if (_routeStamp != RebuildStamp)
        {
            _routes.Publish(Width, Height, Passable, NearObstacle, BaseCost, EffHeight,
                IsRamp, IsLadder, IsWallTop, NearFort, RegionId, GroundRegionId, Origin, CellSize);
            _routeStamp = RebuildStamp;
        }
    }

    private bool RouteEdge(int a, int b)
    {
        var originPt = IndexToWorld(a);
        var mid = (originPt + IndexToWorld(b)) * 0.5f;
        return _hasFortresses ? CanStepWorld(originPt, mid) : _terrainRef.IsPassable(mid);
    }

    private bool RecoveryEdge(int a, int b) => IsSegmentSteppable(IndexToWorld(a), IndexToWorld(b));

    public bool EnsureWindowCovers(Vector2 focusCenter, TerrainField terrain, FortressSystem fortresses, SimKernel kernel,
        byte[] extraBlocked = null, bool forceRebuild = false)
    {
        if (terrain == null || terrain.FieldMode != TerrainField.Mode.InfiniteStream) return false;
        var desired = Planner.Recenter(focusCenter, WindowCenter, StreamRecenterDist, forceRebuild || !IsStreamingWindow);
        if (!desired.IsFinite()) return false;
        Rebuild(terrain, extraBlocked, fortresses, kernel, desired, StreamWindowCells, StreamWindowCells);
        return true;
    }

    public Rect2 GetWindowRect() => new(Origin, new Vector2((Width - 1) * CellSize, (Height - 1) * CellSize));

    public bool IsPointInsideWindow(Vector2 pos, float insetM = 18.0f)
    {
        if (!IsStreamingWindow) return true;
        float minX = Origin.X + insetM, maxX = Origin.X + (Width - 1) * CellSize - insetM;
        float minY = Origin.Y + insetM, maxY = Origin.Y + (Height - 1) * CellSize - insetM;
        return pos.X >= minX && pos.X <= maxX && pos.Y >= minY && pos.Y <= maxY;
    }

    public bool RecenterWindowAround(Vector2 focusCenter, TerrainField terrain, FortressSystem fortresses, SimKernel kernel, byte[] extraBlocked = null)
    {
        if (terrain == null || terrain.FieldMode != TerrainField.Mode.InfiniteStream) return false;
        var desired = Planner.OriginFor(focusCenter);
        if (IsStreamingWindow && MathF.Abs(desired.X - Origin.X) < 0.1f && MathF.Abs(desired.Y - Origin.Y) < 0.1f) return false;
        Rebuild(terrain, extraBlocked, fortresses, kernel, desired, StreamWindowCells, StreamWindowCells);
        return true;
    }

    public void Rebuild(TerrainField terrain, byte[] extraBlocked, FortressSystem fortresses, SimKernel kernel,
        Vector2? customOrigin = null, int customW = -1, int customH = -1)
    {
        RebuildStamp++;
        _terrainRef = terrain;
        _fortressesRef = fortresses;
        _kernelRef = kernel;
        _hasFortresses = fortresses != null && !fortresses.IsEmpty();

        if (terrain == null)
        {
            IsTrivialFlat = true;
            IsStreamingWindow = false;
            return;
        }

        bool isStream = terrain.FieldMode == TerrainField.Mode.InfiniteStream;
        IsStreamingWindow = isStream;
        if (isStream)
        {
            CellSize = TerrainField.ChunkCellSize;
            Width = customW > 1 ? customW : StreamWindowCells;
            Height = customH > 1 ? customH : StreamWindowCells;
            if (customOrigin.HasValue && customOrigin.Value.IsFinite())
                Origin = customOrigin.Value;
            else
            {
                float halfSpan = (Width - 1) * CellSize * 0.5f;
                Origin = new Vector2(-halfSpan, -halfSpan);
            }
        }
        else
        {
            Origin = terrain.Origin;
            CellSize = terrain.CellSize;
            Width = terrain.Width;
            Height = terrain.Height;
        }
        _invCellSize = 1.0f / CellSize;
        WindowCenter = Origin + new Vector2((Width - 1) * CellSize * 0.5f, (Height - 1) * CellSize * 0.5f);
        if (isStream) Planner.Published(Origin);
        IsTrivialFlat = !isStream && terrain.IsFlat && !_hasFortresses && (extraBlocked == null || extraBlocked.Length == 0);

        if (kernel != null)
        {
            var navCs = kernel.NavGridInternal;
            navCs.RebuildGrid(RebuildStamp, isStream, Width, Height, Origin.X, Origin.Y, CellSize,
                extraBlocked ?? Array.Empty<byte>(), kernel.TerrainFieldInternal, kernel.FortressFieldInternal);
            Passable = navCs.Passable;
            NearObstacle = navCs.NearObstacle;
            BaseCost = navCs.BaseCost;
            EffHeight = navCs.EffHeight;
            IsRamp = navCs.IsRamp;
            IsLadder = navCs.IsLadder;
            IsRubble = navCs.IsRubble;
            IsWallTop = navCs.IsWallTop;
            NearFort = navCs.NearFort;
            RegionId = navCs.RegionId;
            GroundRegionId = navCs.GroundRegionId;
        }
    }

    public bool AreSameRegion(Vector2 a, Vector2 b)
    {
        if (IsTrivialFlat) return true;
        int ia = SnapToPassable(a, 6);
        int ib = SnapToPassable(b, 6);
        if (ia == -1 || ib == -1) return false;
        int ra = RegionId[ia], rb = RegionId[ib];
        return ra != 0 && ra == rb;
    }

    public Vector2I WorldToGrid(Vector2 pos) => new(
        Math.Clamp((int)MathF.Round((pos.X - Origin.X) * _invCellSize), 0, Width - 1),
        Math.Clamp((int)MathF.Round((pos.Y - Origin.Y) * _invCellSize), 0, Height - 1));

    public Vector2 GridToWorld(int gx, int gy) => new(Origin.X + gx * CellSize, Origin.Y + gy * CellSize);
    public Vector2 IndexToWorld(int idx) => GridToWorld(idx % Width, idx / Width);

    public bool IsCellPassable(int gx, int gy) =>
        (uint)gx < (uint)Width && (uint)gy < (uint)Height && Passable[gy * Width + gx] == 1;

    public int SnapToPassable(Vector2 worldPos, int maxRing = GoalSnapMaxRing, bool requireConnection = false)
    {
        PrepareRoutes();
        bool tier = _hasFortresses && _fortressesRef.IsNearAnyFortress(worldPos);
        return _routes.Snap(worldPos, maxRing, requireConnection, IsStreamingWindow, tier,
            tier ? GetWorldEffHeight(worldPos) : 0.0f, Callable.From<Vector2, Vector2, bool>(IsSegmentSteppable));
    }

    private int RedirectUnreachableGoal(int startReg, Vector2 goalWorld, bool isMounted = false)
    {
        var regArr = (isMounted && GroundRegionId.Length == Width * Height) ? GroundRegionId : RegionId;
        if (_hasFortresses && _fortressesRef != null)
        {
            foreach (var f in _fortressesRef.Fortresses)
            {
                if (!f.Bounds.HasPoint(goalWorld)) continue;
                int bestGateIdx = -1;
                float bestGateSq = float.PositiveInfinity;
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = _fortressesRef.WallSegments[segId];
                    if (seg.Kind != FortressSystem.KindGate) continue;
                    var outerPt = seg.Center + seg.OutwardNormal * (seg.HalfThickness + 2.2f);
                    int gIdx = SnapToPassable(outerPt, 6);
                    if (gIdx != -1 && regArr[gIdx] == startReg)
                    {
                        float dSq = IndexToWorld(gIdx).DistanceSquaredTo(goalWorld);
                        if (dSq < bestGateSq) { bestGateSq = dSq; bestGateIdx = gIdx; }
                    }
                }
                if (bestGateIdx != -1) return bestGateIdx;
            }
        }
        PrepareRoutes();
        return _routes.NearestRegion(startReg, goalWorld, isMounted);
    }

    public int[] FindPathRaw(Vector2 startWorld, Vector2 goalWorld, bool isMounted = false, bool requireConnectedStart = false)
    {
        LastNodesExpanded = 0;
        LastGoalClampedToWindow = false;
        _lastGoalSnappedIdx = -1;
        _lastGoalRedirected = false;
        if (_terrainRef == null || Width <= 0 || Height <= 0) return Array.Empty<int>();

        var effectiveGoal = goalWorld;
        if (IsStreamingWindow)
        {
            var clamped = ClampGoalToWindow(startWorld, goalWorld);
            if (clamped != goalWorld) { effectiveGoal = clamped; LastGoalClampedToWindow = true; }
        }

        int startIdx = SnapToPassable(startWorld, GoalSnapMaxRing, requireConnectedStart);
        if (startIdx == -1) startIdx = SnapToPassable(startWorld, 24, requireConnectedStart);
        int goalIdx = SnapToPassable(effectiveGoal, GoalSnapMaxRing);
        if (goalIdx == -1) goalIdx = SnapToPassable(effectiveGoal, 24);
        _lastGoalSnappedIdx = goalIdx;
        if (startIdx == -1 || goalIdx == -1) return Array.Empty<int>();
        if (startIdx == goalIdx) return new[] { startIdx };

        var regArr = (isMounted && GroundRegionId.Length == Width * Height) ? GroundRegionId : RegionId;
        int startReg = regArr[startIdx];
        if (isMounted && startReg == 0)
        {
            startIdx = RedirectUnreachableGoal(1, startWorld, true);
            if (startIdx == -1) return Array.Empty<int>();
            startReg = regArr[startIdx];
        }
        if (startReg != 0 && startReg != regArr[goalIdx])
        {
            int redirIdx = RedirectUnreachableGoal(startReg, effectiveGoal, isMounted);
            if (redirIdx == -1) return new[] { startIdx };
            goalIdx = redirIdx;
            _lastGoalRedirected = true;
            if (startIdx == goalIdx) return new[] { startIdx };
        }

        PrepareRoutes();
        var path = _routes.Search(startIdx, goalIdx, isMounted, _hasFortresses, requireConnectedStart, MaxExpandedNodes,
            IsStreamingWindow ? TerrainField.RoadSpeedBonus : 1.0f,
            Callable.From<int, int, bool>(requireConnectedStart ? RecoveryEdge : RouteEdge));
        LastNodesExpanded = _routes.Expanded;
        return path;
    }

    public Vector2[] FindPath(Vector2 startWorld, Vector2 goalWorld, bool isMounted = false, bool requireConnectedStart = false)
    {
        if (IsTrivialFlat) return new[] { goalWorld };
        var rawCells = FindPathRaw(startWorld, goalWorld, isMounted, requireConnectedStart);
        if (rawCells.Length == 0) return Array.Empty<Vector2>();

        var rawPoints = new List<Vector2>(rawCells.Length + 1);
        for (int i = 0; i < rawCells.Length; i++) rawPoints.Add(IndexToWorld(rawCells[i]));

        if (!requireConnectedStart && IsPointTraversable(startWorld) && IsSegmentSteppable(startWorld, rawPoints[0]))
            rawPoints[0] = startWorld;

        bool reachedGoal = !_lastGoalRedirected && !LastGoalClampedToWindow && rawCells[^1] == _lastGoalSnappedIdx;
        if (reachedGoal && IsPointTraversable(goalWorld))
        {
            if (requireConnectedStart && IsStreamingWindow)
            {
                if (IsSegmentSteppable(rawPoints[^1], goalWorld) && !rawPoints[^1].IsEqualApprox(goalWorld))
                    rawPoints.Add(goalWorld);
            }
            else
            {
                var prevPt = rawPoints.Count >= 2 ? rawPoints[^2] : rawPoints[0];
                if (IsSegmentSteppable(prevPt, goalWorld)) rawPoints[^1] = goalWorld;
            }
        }

        var smoothed = SmoothPath(rawPoints.ToArray(), _terrainRef, isMounted, requireConnectedStart);
        if (requireConnectedStart && (IsStreamingWindow || (smoothed.Length > 0 && startWorld.DistanceSquaredTo(smoothed[0]) > 0.04f)))
            return smoothed;
        if (smoothed.Length <= 1) return smoothed;
        var outArr = new Vector2[smoothed.Length - 1];
        Array.Copy(smoothed, 1, outArr, 0, outArr.Length);
        return outArr;
    }

    private Vector2 ClampGoalToWindow(Vector2 startWorld, Vector2 goalWorld)
    {
        float minX = Origin.X + StreamClampInset, maxX = Origin.X + (Width - 1) * CellSize - StreamClampInset;
        float minY = Origin.Y + StreamClampInset, maxY = Origin.Y + (Height - 1) * CellSize - StreamClampInset;
        if (goalWorld.X >= minX && goalWorld.X <= maxX && goalWorld.Y >= minY && goalWorld.Y <= maxY) return goalWorld;

        var s = new Vector2(Math.Clamp(startWorld.X, minX, maxX), Math.Clamp(startWorld.Y, minY, maxY));
        var d = goalWorld - s;
        float tBest = 1.0f;
        if (d.X > 0.0001f) tBest = MathF.Min(tBest, (maxX - s.X) / d.X);
        else if (d.X < -0.0001f) tBest = MathF.Min(tBest, (minX - s.X) / d.X);
        if (d.Y > 0.0001f) tBest = MathF.Min(tBest, (maxY - s.Y) / d.Y);
        else if (d.Y < -0.0001f) tBest = MathF.Min(tBest, (minY - s.Y) / d.Y);
        var hit = s + d * Math.Clamp(tBest, 0.0f, 1.0f);

        int sIdx = SnapToPassable(startWorld, GoalSnapMaxRing);
        int sReg = sIdx != -1 ? RegionId[sIdx] : 0;
        var hitG = WorldToGrid(hit);
        int hitIdx = hitG.Y * Width + hitG.X;
        if (Passable[hitIdx] == 1 && (sReg == 0 || RegionId[hitIdx] == sReg)) return hit;

        var dir = d.LengthSquared() > 0.001f ? d.Normalized() : Vector2.Right;
        var perp = new Vector2(-dir.Y, dir.X);
        ReadOnlySpan<float> lats = stackalloc float[] { 6f, 12f, 18f, 26f, 34f, 44f };
        ReadOnlySpan<float> signs = stackalloc float[] { -1f, 1f };
        foreach (float lat in lats)
        {
            foreach (float sgn in signs)
            {
                var cand = new Vector2(Math.Clamp(hit.X + perp.X * (lat * sgn), minX, maxX),
                    Math.Clamp(hit.Y + perp.Y * (lat * sgn), minY, maxY));
                var cg = WorldToGrid(cand);
                int cIdx = cg.Y * Width + cg.X;
                if (Passable[cIdx] == 1 && (sReg == 0 || RegionId[cIdx] == sReg)) return cand;
            }
        }
        return hit;
    }

    public Vector2[] SmoothPath(Vector2[] rawPoints, TerrainField terrain, bool isMounted = false, bool verifySubgrid = false)
    {
        if (rawPoints.Length <= 2 || terrain == null) return rawPoints;
        PrepareRoutes();
        return _routes.Smooth(rawPoints, isMounted, _hasFortresses, verifySubgrid, IsStreamingWindow,
            Callable.From<Vector2, Vector2, bool>(IsSegmentSteppable),
            Callable.From<Vector2, Vector2, bool>(CanStepWorld),
            Callable.From<Vector2, bool>(_hasFortresses ? IsPointTraversable : terrain.IsPassable));
    }

    private bool IsPointTraversable(Vector2 p) =>
        _terrainRef.IsPassable(p) && (!_hasFortresses || !_fortressesRef.IsBlockedByClosedGate(p));

    private float GetWorldEffHeight(Vector2 p)
    {
        float th = _terrainRef.GetHeight(p);
        return _hasFortresses ? _fortressesRef.GetEffectiveHeight(p, th) : th;
    }

    private bool CanStepWorld(Vector2 a, Vector2 b)
    {
        if (!IsPointTraversable(a) || !IsPointTraversable(b)) return false;
        if (!_hasFortresses) return true;
        if (!_fortressesRef.IsNearAnyFortress(a) && !_fortressesRef.IsNearAnyFortress(b)) return true;
        float ha = _fortressesRef.GetEffectiveHeight(a, _terrainRef.GetHeight(a));
        float hb = _fortressesRef.GetEffectiveHeight(b, _terrainRef.GetHeight(b));
        float dh = MathF.Abs(ha - hb);
        if (dh <= MaxStepHeight) return true;
        return dh <= RampMaxStepHeight && (_fortressesRef.IsOnRamp(a, 0.25f) || _fortressesRef.IsOnRamp(b, 0.25f));
    }

    public bool IsSegmentSteppable(Vector2 a, Vector2 b)
    {
        if (IsStreamingWindow && _kernelRef != null)
        {
            if (!_kernelRef.TerrainFieldInternal.IsGroundSegmentPassable(a.X, a.Y, b.X, b.Y)) return false;
            if (!_hasFortresses) return true;
        }
        float dist = a.DistanceTo(b);
        if (dist < 0.01f) return IsPointTraversable(a);
        int steps = Math.Max(2, (int)MathF.Ceiling(dist / 0.5f));
        var prevP = a;
        for (int s = 1; s <= steps; s++)
        {
            var currP = a.Lerp(b, (float)s / steps);
            if (!CanStepWorld(prevP, currP)) return false;
            prevP = currP;
        }
        return true;
    }
}
