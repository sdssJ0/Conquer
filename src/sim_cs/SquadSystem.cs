using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Squad formation slot generation (single-type &amp; mixed-arms), adaptive deploy previews,
/// dynamic grouping (split / detach / merge), anchor marching, and simple AI.
/// Operates directly on SimKernel SoA arrays with zero GD mirrors.
/// Ported from src/sim/squad_system.gd.
/// </summary>
public sealed class SquadSystem
{
    public const float SquadTurnRate = 2.4f;
    public const float EngagedSpeedRatio = 0.35f;
    public const int AiDecisionsPerTick = 4;
    public const float AiUpdateInterval = 0.65f;
    public const float AiRepathMoveThreshold = 3.0f;
    public const float AiRepathMoveThresholdSq = AiRepathMoveThreshold * AiRepathMoveThreshold;
    public const float WaypointArriveRadius = 1.6f;
    public const float FinalFacingRadius = 3.0f;
    public const float CohesionLagStart = 5.5f;

    public readonly record struct DeployPreview(bool Valid, Vector2[] WorldSlots, Vector2 Center, bool IsColumn);

    private readonly Dictionary<int, float> _aiNextRepathTime = new();
    private readonly AiTactics _aiTactics = new();
    private static readonly FormationLayout Layout = new();

    public static int RecommendedCols(int count) => Layout.Columns(count);

    public static List<Vector2> GenerateGridSlots(int count, int cols, float spacingX, float spacingY) =>
        new(Layout.Slots(Math.Max(0, count), 0, cols, spacingX, spacingY));

    public static (List<Vector2> MeleeSlots, List<Vector2> RangedSlots, List<Vector2> AllSlots) GenerateMixedGridSlots(
        int meleeCount, int rangedCount, int cols, float spacingX, float spacingY)
    {
        var all = Layout.Slots(meleeCount, rangedCount, cols, spacingX, spacingY);
        var melee = new List<Vector2>(meleeCount);
        var ranged = new List<Vector2>(rangedCount);
        for (int i = 0; i < meleeCount && i < all.Length; i++) melee.Add(all[i]);
        for (int i = meleeCount; i < all.Length; i++) ranged.Add(all[i]);
        return (melee, ranged, new List<Vector2>(all));
    }

    public static List<Vector2> PreviewSlotsForSoldiers(BattleWorld world, IReadOnlyList<int> soldierIds, float spacing = 1.6f)
    {
        int meleeCount = 0, rangedCount = 0;
        var k = world.Kernel;
        int n = k.SoldierSlots;
        for (int i = 0; i < soldierIds.Count; i++)
        {
            int sid = soldierIds[i];
            if ((uint)sid >= (uint)n || k.AliveArr[sid] == 0) continue;
            if (k.IsUnitRanged(k.UnitTypeIdArr[sid])) rangedCount++; else meleeCount++;
        }
        int total = meleeCount + rangedCount;
        if (total <= 0) return new List<Vector2>();
        return GenerateMixedGridSlots(meleeCount, rangedCount, RecommendedCols(total), spacing, spacing).AllSlots;
    }

    public static bool IsOnRoadNear(TerrainField terrain, Vector2 pos)
    {
        if (terrain == null || terrain.RoadMasks.Count == 0) return false;
        if (terrain.RoadSpeed(pos) > 1.0f) return true;
        ReadOnlySpan<Vector2> offs = stackalloc Vector2[] { new(1.2f, 0f), new(-1.2f, 0f), new(0f, 1.2f), new(0f, -1.2f) };
        foreach (var off in offs)
            if (terrain.RoadSpeed(pos + off) > 1.0f) return true;
        return false;
    }

    public static DeployPreview ComputeDeployPreview(BattleWorld world, Vector2 targetPos, float facing,
        IReadOnlyList<Vector2> localSlots, float spacing, int cols, bool allowRoadColumn, Vector2[] pathHint = null)
    {
        int alive = localSlots.Count;
        if (alive == 0 || world == null)
            return new DeployPreview(false, Array.Empty<Vector2>(), targetPos, false);

        bool useEnv = world.Terrain != null && !world.Terrain.IsFlat;
        if (useEnv && !world.IsPointTraversable(targetPos, 0))
            return new DeployPreview(false, Array.Empty<Vector2>(), targetPos, false);

        if (useEnv && allowRoadColumn && alive >= 6 && cols > 2)
        {
            var axis = Vector2.FromAngle(facing);
            var wing = axis.Orthogonal() * Math.Clamp(MathF.Sqrt(alive) * spacing * 0.45f, 1.6f, 6.0f);
            bool onRoad = IsOnRoadNear(world.Terrain, targetPos);
            bool narrowWings = !world.IsPointTraversable(targetPos + wing, 0) || !world.IsPointTraversable(targetPos - wing, 0);
            if (onRoad || narrowWings)
                return BuildColumnPreview(world, targetPos, facing, alive, spacing, onRoad, pathHint);
        }

        if (!useEnv)
        {
            var flatOut = new Vector2[alive];
            for (int i = 0; i < alive; i++) flatOut[i] = targetPos + localSlots[i].Rotated(facing);
            return new DeployPreview(true, flatOut, targetPos, false);
        }

        int goodCount = 0;
        var goodSum = Vector2.Zero;
        var rawOut = new Vector2[alive];
        for (int i = 0; i < alive; i++)
        {
            var p = targetPos + localSlots[i].Rotated(facing);
            rawOut[i] = p;
            if (world.IsPointTraversable(p, 0) && world.CanStepBetween(targetPos, p, false, 0))
            {
                goodCount++;
                goodSum += p;
            }
        }
        if (goodCount == alive) return new DeployPreview(true, rawOut, targetPos, false);

        int minInitial = Math.Max(2, (int)MathF.Ceiling(alive * 0.45f));
        if (goodCount < minInitial) return new DeployPreview(false, Array.Empty<Vector2>(), targetPos, false);

        var shiftVec = (goodSum / goodCount) - targetPos;
        var bestCenter = targetPos;
        int bestGood = goodCount;
        ReadOnlySpan<float> scales = stackalloc float[] { 0.5f, 1.0f, 1.35f };
        foreach (float sc in scales)
        {
            var candC = targetPos + shiftVec * sc;
            if (!world.IsPointTraversable(candC, 0) || !world.CanStepBetween(targetPos, candC, false, 0)) continue;
            int cGood = 0;
            for (int i = 0; i < alive; i++)
            {
                var p = candC + localSlots[i].Rotated(facing);
                if (world.IsPointTraversable(p, 0) && world.CanStepBetween(candC, p, false, 0)) cGood++;
            }
            if (cGood > bestGood) { bestGood = cGood; bestCenter = candC; }
        }

        var placed = new List<Vector2>(alive);
        int missing = 0;
        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        for (int i = 0; i < alive; i++)
        {
            var off = localSlots[i];
            minX = MathF.Min(minX, off.X); maxX = MathF.Max(maxX, off.X);
            minY = MathF.Min(minY, off.Y); maxY = MathF.Max(maxY, off.Y);
            var p = bestCenter + off.Rotated(facing);
            if (world.IsPointTraversable(p, 0) && world.CanStepBetween(bestCenter, p, false, 0)) placed.Add(p);
            else missing++;
        }

        if (missing > 0)
        {
            float tightSp = MathF.Max(0.95f, spacing * 0.82f);
            float minSepSq = (tightSp * 0.80f) * (tightSp * 0.80f);
            var fwd = Vector2.FromAngle(facing);
            var right = fwd.Orthogonal();
            float searchRMin = minX - tightSp * 3.5f, searchRMax = maxX + tightSp * 0.5f;
            float searchCMin = minY - tightSp * 1.5f, searchCMax = maxY + tightSp * 1.5f;
            for (float lx = searchRMax; missing > 0 && lx >= searchRMin; lx -= tightSp)
            {
                for (float ly = searchCMin; missing > 0 && ly <= searchCMax; ly += tightSp)
                {
                    var cand = bestCenter + fwd * lx + right * ly;
                    if (!world.IsPointTraversable(cand, 0) || !world.CanStepBetween(bestCenter, cand, false, 0)) continue;
                    bool clear = true;
                    foreach (var ex in placed)
                        if (cand.DistanceSquaredTo(ex) < minSepSq) { clear = false; break; }
                    if (clear) { placed.Add(cand); missing--; }
                }
            }
        }
        if (placed.Count < Math.Max(1, (int)MathF.Ceiling(alive * 0.80f)))
            return new DeployPreview(false, Array.Empty<Vector2>(), targetPos, false);
        return new DeployPreview(true, placed.ToArray(), bestCenter, false);
    }

    private static DeployPreview BuildColumnPreview(BattleWorld world, Vector2 targetPos, float facing,
        int alive, float spacing, bool onRoad, Vector2[] pathHint)
    {
        float pitch = MathF.Max(1.45f, spacing);
        float needLen = ((alive + 1) / 2) * pitch + 2.0f;
        const float stepM = 2.0f;
        var spine = new List<Vector2> { targetPos };
        var cur = targetPos;
        var backDir = -Vector2.FromAngle(facing);
        float walked = 0.0f;

        if (pathHint != null && pathHint.Length >= 2)
        {
            for (int i = pathHint.Length - 2; i >= 0; i--)
            {
                var segPt = pathHint[i];
                float segLen = cur.DistanceTo(segPt);
                if (segLen < 0.25f) continue;
                if (!world.CanStepBetween(cur, segPt, false, 0)) break;
                backDir = (segPt - cur) / segLen;
                spine.Add(segPt);
                walked += segLen;
                cur = segPt;
                if (walked >= needLen) break;
            }
        }

        ReadOnlySpan<float> angles = stackalloc float[] { 0.0f, 0.26f, -0.26f, 0.54f, -0.54f, 0.88f, -0.88f };
        while (walked < needLen && spine.Count < 64)
        {
            var bestPt = cur + backDir * stepM;
            var bestDir = backDir;
            float bestScore = -1e9f;
            bool found = false;
            foreach (float ang in angles)
            {
                var candDir = backDir.Rotated(ang);
                var candPt = cur + candDir * stepM;
                if (!world.CanStepBetween(cur, candPt, false, 0)) continue;
                float score = -MathF.Abs(ang) * 0.45f;
                if (onRoad) score += (world.Terrain.RoadSpeed(candPt) - 1.0f) * 14.0f;
                var sideW = candDir.Orthogonal() * (pitch * 0.45f);
                if (world.IsPointTraversable(candPt + sideW, 0)) score += 0.25f;
                if (world.IsPointTraversable(candPt - sideW, 0)) score += 0.25f;
                if (score > bestScore) { bestScore = score; bestPt = candPt; bestDir = candDir; found = true; }
            }
            if (!found) break;
            spine.Add(bestPt);
            walked += cur.DistanceTo(bestPt);
            cur = bestPt;
            backDir = bestDir;
        }
        if (walked < needLen * 0.45f && spine.Count < 3)
            return new DeployPreview(false, Array.Empty<Vector2>(), targetPos, true);

        var arcs = new float[spine.Count];
        for (int k = 1; k < spine.Count; k++) arcs[k] = arcs[k - 1] + spine[k - 1].DistanceTo(spine[k]);
        var outArr = new Vector2[alive];
        int seg = 0;
        var tailBack = spine.Count >= 2 ? (spine[^1] - spine[^2]).Normalized() : -Vector2.FromAngle(facing);
        for (int rank = 0; rank < alive; rank++)
        {
            float back = (rank / 2) * pitch;
            while (seg < spine.Count - 2 && arcs[seg + 1] < back) seg++;
            Vector2 center, fwd;
            if (spine.Count >= 2 && back <= arcs[^1])
            {
                float segLen = MathF.Max(0.001f, arcs[seg + 1] - arcs[seg]);
                float frac = Math.Clamp((back - arcs[seg]) / segLen, 0.0f, 1.0f);
                center = spine[seg].Lerp(spine[seg + 1], frac);
                fwd = (spine[seg] - spine[seg + 1]) / segLen;
            }
            else
            {
                center = spine[^1] + tailBack * (back - arcs[^1]);
                fwd = -tailBack;
            }
            float wingOff = pitch * ((rank & 1) == 0 ? -0.45f : 0.45f);
            var slotW = center + fwd.Orthogonal() * wingOff;
            if (!world.CanStepBetween(center, slotW, false, 0))
            {
                float lo = 0.0f, hi = 1.0f;
                for (int b = 0; b < 5; b++)
                {
                    float mid = (lo + hi) * 0.5f;
                    if (world.CanStepBetween(center, center.Lerp(slotW, mid), false, 0)) lo = mid;
                    else hi = mid;
                }
                slotW = center.Lerp(slotW, MathF.Max(0.0f, lo - 0.06f));
            }
            outArr[rank] = slotW;
        }
        return new DeployPreview(true, outArr, targetPos, true);
    }

    public void ApplyFormationSlots(BattleWorld world, Squad squad, IReadOnlyList<Vector2> slots)
    {
        squad.FormationSlots = new List<Vector2>(slots);
        if (slots.Count == 0) return;
        var k = world.Kernel;
        int slotCount = slots.Count;
        for (int i = 0; i < squad.SoldierIds.Count; i++)
            k.SetSoldierSlotDirect(squad.SoldierIds[i], slots[i % slotCount]);
    }

    public void SyncTargetComposition(BattleWorld world, Squad squad)
    {
        if (squad == null) return;
        squad.TargetComposition.Clear();
        var k = world.Kernel;
        var types = UnitDefs.RegisteredTypes();
        foreach (int sid in squad.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            var uType = types[k.UnitTypeIdArr[sid]];
            squad.TargetComposition[uType] = squad.TargetComposition.GetValueOrDefault(uType, 0) + 1;
        }
    }

    public void RefreshSquadLabel(BattleWorld world, Squad squad)
    {
        var k = world.Kernel;
        var types = UnitDefs.RegisteredTypes();
        StringName firstType = null;
        bool isMixed = false;
        foreach (int sid in squad.SoldierIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            var uType = types[k.UnitTypeIdArr[sid]];
            if (firstType == null) firstType = uType;
            else if (uType != firstType) { isMixed = true; break; }
        }
        if (isMixed) squad.UnitType = UnitDefs.Mixed;
        else if (firstType != null) squad.UnitType = firstType;
    }

    public void RebuildSquadFormation(BattleWorld world, Squad squad, IReadOnlyList<int> aliveIds)
    {
        var k = world.Kernel;
        var footMeleeIds = new List<int>();
        var mountedOrGenIds = new List<int>();
        var rangedIds = new List<int>();
        foreach (int sid in aliveIds)
        {
            if (k.AliveArr[sid] == 0) continue;
            int tid = k.UnitTypeIdArr[sid];
            if (k.IsUnitRanged(tid)) rangedIds.Add(sid);
            else if (k.IsUnitMounted(tid) || k.VisualAt(sid).IsGeneral) mountedOrGenIds.Add(sid);
            else footMeleeIds.Add(sid);
        }
        int meleeCount = footMeleeIds.Count + mountedOrGenIds.Count;
        int total = meleeCount + rangedIds.Count;
        if (total == 0) { squad.SoldierIds.Clear(); squad.FormationSlots.Clear(); return; }

        int safeCols = Math.Clamp(squad.Cols, 1, total);
        var (meleeSlots, rangedSlots, _) = GenerateMixedGridSlots(meleeCount, rangedIds.Count, safeCols, squad.Spacing, squad.Spacing);

        // When Infantry is mixed with Cavalry or a General, put foot soldiers in the FRONT ranks
        // and mounted/general riders right behind them so the General/Cavalry never rush ahead of the line!
        int[] orderedMelee;
        if (footMeleeIds.Count > 0 && mountedOrGenIds.Count > 0)
        {
            var ordFoot = OrderSoldiersForGrid(k, footMeleeIds, safeCols, squad.AnchorPos, squad.AnchorFacing);
            var ordMnt = OrderSoldiersForGrid(k, mountedOrGenIds, safeCols, squad.AnchorPos, squad.AnchorFacing);
            orderedMelee = new int[meleeCount];
            Array.Copy(ordFoot, 0, orderedMelee, 0, ordFoot.Length);
            Array.Copy(ordMnt, 0, orderedMelee, ordFoot.Length, ordMnt.Length);
        }
        else
        {
            var allMelee = footMeleeIds.Count > 0 ? footMeleeIds : mountedOrGenIds;
            orderedMelee = OrderSoldiersForGrid(k, allMelee, safeCols, squad.AnchorPos, squad.AnchorFacing);
        }
        var orderedRanged = OrderSoldiersForGrid(k, rangedIds, safeCols, squad.AnchorPos, squad.AnchorFacing);

        squad.SoldierIds = new List<int>(total);
        squad.FormationSlots = new List<Vector2>(total);
        for (int i = 0; i < orderedMelee.Length; i++)
        {
            int sid = orderedMelee[i];
            squad.SoldierIds.Add(sid);
            squad.FormationSlots.Add(meleeSlots[i]);
            k.SetSoldierSquadDirect(sid, squad.Id, squad.SimIndex);
            k.SetSoldierSlotDirect(sid, meleeSlots[i]);
        }
        for (int i = 0; i < orderedRanged.Length; i++)
        {
            int sid = orderedRanged[i];
            squad.SoldierIds.Add(sid);
            squad.FormationSlots.Add(rangedSlots[i]);
            k.SetSoldierSquadDirect(sid, squad.Id, squad.SimIndex);
            k.SetSoldierSlotDirect(sid, rangedSlots[i]);
        }
        RefreshSquadLabel(world, squad);
    }

    private static int[] OrderSoldiersForGrid(SimKernel k, List<int> ids, int cols, Vector2 anchorPos, float anchorFacing)
    {
        int n = ids.Count;
        if (n <= 1) return ids.ToArray();
        var positions = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            int sid = ids[i];
            positions[i] = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
        }
        return Layout.Order(ids.ToArray(), positions, cols, anchorPos, anchorFacing);
    }

    public void SetSquadSpacing(BattleWorld world, Squad squad, float spacing)
    {
        squad.Spacing = spacing;
        var aliveIds = ExtractLivingAndDetachDead(world, squad);
        if (aliveIds.Count > 0) RebuildSquadFormation(world, squad, aliveIds);
    }

    public void CompactLivingFormation(BattleWorld world, Squad squad)
    {
        var aliveIds = ExtractLivingAndDetachDead(world, squad);
        if (aliveIds.Count == 0) return;
        squad.Cols = RecommendedCols(aliveIds.Count);
        RebuildSquadFormation(world, squad, aliveIds);
    }

    public void CycleSquadDensity(BattleWorld world, Squad squad, int deltaStep)
    {
        squad.DensityPreset = Math.Clamp(squad.DensityPreset + deltaStep, 0, UnitDefs.DensitySpacings.Length - 1);
        SetSquadSpacing(world, squad, UnitDefs.DensitySpacings[squad.DensityPreset]);
    }

    public int[] SplitSquadHalf(BattleWorld world, int squadId)
    {
        var sq = world.GetSquad(squadId);
        if (sq == null) return Array.Empty<int>();
        var aliveIds = ExtractLivingAndDetachDead(world, sq);
        if (aliveIds.Count < 2)
        {
            if (aliveIds.Count == 1) RebuildSquadFormation(world, sq, aliveIds);
            return new[] { squadId };
        }
        var k = world.Kernel;
        aliveIds.Sort((a, b) =>
        {
            float ay = k.SlotOffYArr[a], by = k.SlotOffYArr[b];
            if (!Mathf.IsEqualApprox(ay, by)) return ay.CompareTo(by);
            float ax = k.SlotOffXArr[a], bx = k.SlotOffXArr[b];
            if (!Mathf.IsEqualApprox(ax, bx)) return bx.CompareTo(ax);
            return a.CompareTo(b);
        });
        int half = aliveIds.Count / 2;
        var leftIds = aliveIds.GetRange(0, half);
        var rightIds = aliveIds.GetRange(half, aliveIds.Count - half);
        int halfCols = Math.Max(1, (int)MathF.Ceiling(sq.Cols * 0.5f));
        float facing = sq.AnchorFacing;

        var leftCentroid = ComputeCentroid(k, leftIds);
        sq.AnchorPos = leftCentroid; sq.TargetPos = leftCentroid;
        sq.AnchorFacing = facing; sq.TargetFacing = facing; sq.FinalFacing = facing;
        sq.PathWaypoints = Array.Empty<Vector2>(); sq.PathIndex = 0; sq.FinalQueuedLegIndex = -1;
        sq.Orders.Cancel(); sq.HasLongGoal = false; sq.UseFlowMarch = false; sq.FlowField = null;
        world.NavGrid?.Planner?.CancelDeferredOrder(sq.Id);
        sq.RallyMarch = false; sq.IdleSleep = false;
        sq.Cols = Math.Min(halfCols, leftIds.Count);
        RebuildSquadFormation(world, sq, leftIds);
        SyncTargetComposition(world, sq);

        var rightCentroid = ComputeCentroid(k, rightIds);
        var rightSq = world.CreateEmptySquad(sq.Faction, rightCentroid, facing, Math.Min(halfCols, rightIds.Count), sq.Spacing);
        rightSq.DensityPreset = sq.DensityPreset;
        RebuildSquadFormation(world, rightSq, rightIds);
        SyncTargetComposition(world, rightSq);
        world.Generals.RebindSquads(world);
        return new[] { sq.Id, rightSq.Id };
    }

    public int DetachSoldiersToNewSquad(BattleWorld world, IReadOnlyList<int> soldierIds, Vector2 targetPos,
        float targetFacing, bool hasMoveOrder = true, bool rallyMode = false)
    {
        var k = world.Kernel;
        int nTotal = k.SoldierSlots;
        var seen = new HashSet<int>();
        var validIds = new List<int>();
        int baseFaction = -1;
        for (int i = 0; i < soldierIds.Count; i++)
        {
            int sid = soldierIds[i];
            if ((uint)sid >= (uint)nTotal || !seen.Add(sid) || k.AliveArr[sid] == 0) continue;
            int fac = k.FactionArr[sid];
            if (baseFaction == -1) baseFaction = fac;
            else if (fac != baseFaction) continue;
            validIds.Add(sid);
        }
        if (validIds.Count == 0) return -1;

        var sourceSquadIds = new HashSet<int>();
        foreach (int sid in validIds)
        {
            int sqId = k.WorldSquadIdArr[sid];
            if (world.GetSquad(sqId) != null) sourceSquadIds.Add(sqId);
        }

        if (sourceSquadIds.Count == 1)
        {
            int onlySqId = 0;
            foreach (int id in sourceSquadIds) onlySqId = id;
            if (world.GetSquadAliveCount(onlySqId) == validIds.Count)
            {
                var onlySq = world.GetSquad(onlySqId);
                if (onlySq.SoldierIds.Count != validIds.Count)
                    RebuildSquadFormation(world, onlySq, ExtractLivingAndDetachDead(world, onlySq));
                if (hasMoveOrder) world.IssueSquadMoveOrder(onlySqId, targetPos, targetFacing, false, false, rallyMode);
                return onlySqId;
            }
        }

        float spacingSum = 0f; int spacingCnt = 0;
        foreach (int sqId in sourceSquadIds)
        {
            var src = world.GetSquad(sqId);
            if (src != null) { spacingSum += src.Spacing; spacingCnt++; }
        }
        float newSpacing = spacingCnt > 0 ? spacingSum / spacingCnt : 1.6f;

        float sumCos = 0f, sumSin = 0f;
        foreach (int sid in validIds) { sumCos += MathF.Cos(k.FacingArr[sid]); sumSin += MathF.Sin(k.FacingArr[sid]); }
        float avgFacing = (sumCos * sumCos + sumSin * sumSin) > 0.0001f ? MathF.Atan2(sumSin, sumCos) : k.FacingArr[validIds[0]];

        foreach (int sqId in sourceSquadIds)
        {
            var src = world.GetSquad(sqId);
            if (src == null) continue;
            var remainingIds = new List<int>();
            foreach (int sid in src.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) { k.WorldSquadIdArr[sid] = -1; continue; }
                if (!seen.Contains(sid)) remainingIds.Add(sid);
            }
            if (remainingIds.Count == 0)
            {
                src.GeneralId = -1;
                world.RemoveSquad(src);
            }
            else
            {
                src.AnchorPos = ComputeCentroid(k, remainingIds);
                src.Cols = Math.Clamp(src.Cols, 1, remainingIds.Count);
                RebuildSquadFormation(world, src, remainingIds);
                SyncTargetComposition(world, src);
            }
        }

        var newCentroid = ComputeCentroid(k, validIds);
        float initFacing = Mathf.Wrap(hasMoveOrder ? targetFacing : avgFacing, -MathF.PI, MathF.PI);
        var newSq = world.CreateEmptySquad(baseFaction, newCentroid, initFacing, RecommendedCols(validIds.Count), newSpacing);
        RebuildSquadFormation(world, newSq, validIds);
        SyncTargetComposition(world, newSq);
        world.Generals.RebindSquads(world);
        if (hasMoveOrder) world.IssueSquadMoveOrder(newSq.Id, targetPos, targetFacing, false, false, rallyMode);
        else { newSq.RallyMarch = false; newSq.TargetPos = newCentroid; newSq.TargetFacing = initFacing; newSq.FinalFacing = initFacing; }
        return newSq.Id;
    }

    public int MergeSquads(BattleWorld world, IReadOnlyList<int> squadIds)
    {
        var seenSq = new HashSet<int>();
        var validSquads = new List<Squad>();
        int baseFaction = -1;
        for (int i = 0; i < squadIds.Count; i++)
        {
            int sqId = squadIds[i];
            if (!seenSq.Add(sqId)) continue;
            var sq = world.GetSquad(sqId);
            if (sq == null || world.GetSquadAliveCount(sqId) <= 0) continue;
            if (baseFaction == -1) baseFaction = sq.Faction;
            else if (sq.Faction != baseFaction) continue;
            validSquads.Add(sq);
        }
        if (validSquads.Count == 0) return -1;
        if (validSquads.Count == 1) return validSquads[0].Id;

        var primary = validSquads[0];
        var k = world.Kernel;
        var mergedAliveIds = new List<int>();
        var seenSoldier = new HashSet<int>();
        foreach (var sq in validSquads)
        {
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) { k.WorldSquadIdArr[sid] = -1; continue; }
                if (seenSoldier.Add(sid)) mergedAliveIds.Add(sid);
            }
        }
        for (int i = 1; i < validSquads.Count; i++)
        {
            validSquads[i].GeneralId = -1;
            world.RemoveSquad(validSquads[i]);
        }

        var mergedCentroid = ComputeCentroid(k, mergedAliveIds);
        primary.AnchorPos = mergedCentroid; primary.TargetPos = mergedCentroid;
        primary.TargetFacing = primary.AnchorFacing; primary.FinalFacing = primary.AnchorFacing;
        primary.PathWaypoints = Array.Empty<Vector2>(); primary.PathIndex = 0;
        primary.AnchorDetour = Array.Empty<Vector2>(); primary.AnchorDetourIndex = 0;
        primary.AnchorBlockedTime = 0f; primary.AnchorRepathDelay = 0f; primary.FinalQueuedLegIndex = -1;
        primary.Orders.Cancel(); primary.HasLongGoal = false; primary.UseFlowMarch = false; primary.FlowField = null;
        world.NavGrid?.Planner?.CancelDeferredOrder(primary.Id);
        primary.RallyMarch = false; primary.IdleSleep = false;
        primary.Cols = RecommendedCols(mergedAliveIds.Count);
        RebuildSquadFormation(world, primary, mergedAliveIds);
        SyncTargetComposition(world, primary);
        world.Generals.RebindSquads(world);
        return primary.Id;
    }

    public void Step(BattleWorld world, float dt)
    {
        var k = world.Kernel;
        var terrain = world.Terrain;
        var fortresses = world.Fortresses;
        bool useTerrain = terrain != null && !terrain.IsFlat;
        bool hasFortresses = fortresses != null && !fortresses.IsEmpty();
        bool useEnv = useTerrain || hasFortresses;
        var types = UnitDefs.RegisteredTypes();

        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.IdleSleep) continue;
            int aliveInSquad = 0, engagedInSquad = 0;
            float lagSum = 0.0f;
            bool isMixed = sq.UnitType == UnitDefs.Mixed;
            float minSpeed = isMixed ? float.PositiveInfinity : UnitDefs.GetDef(sq.UnitType).speed;
            float maxSpeedInSquad = isMixed ? 0.0f : minSpeed;

            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                aliveInSquad++;
                if (isMixed)
                {
                    float spd = UnitDefs.GetDef(types[k.UnitTypeIdArr[sid]]).speed;
                    if (spd < minSpeed) minSpeed = spd;
                    if (spd > maxSpeedInSquad) maxSpeedInSquad = spd;
                }
                if (k.StateArr[sid] == 2) engagedInSquad++;
                var ws = sq.AnchorPos + new Vector2(k.SlotOffXArr[sid], k.SlotOffYArr[sid]).Rotated(sq.AnchorFacing);
                var sp = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                lagSum += MathF.Min(12.0f, sp.DistanceTo(ws));
            }
            if (aliveInSquad == 0) continue;

            bool hasPath = sq.PathWaypoints.Length > 0 && sq.PathIndex < sq.PathWaypoints.Length;
            var activeWp = sq.TargetPos;
            bool isFinalWp = true;
            if (sq.UseFlowMarch && sq.FlowField != null && sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) > 16.0f)
            {
                float anchorEffH = world.GetEffectiveHeight(sq.AnchorPos);
                if (k.NavGridInternal.SampleFlowField(sq.Id, sq.AnchorPos.X, sq.AnchorPos.Y, anchorEffH, !world.Fortresses.IsEmpty(),
                    k.TerrainFieldInternal, k.FortressFieldInternal, sq.Faction,
                    out float tx, out float ty, out _))
                {
                    bool hasDist = sq.FlowField.TrySampleDist(sq.AnchorPos, out float distVal);
                    while (sq.PathIndex < sq.PathWaypoints.Length - 1)
                    {
                        var waypoint = sq.PathWaypoints[sq.PathIndex];
                        float wpDist = float.PositiveInfinity;
                        bool wpValid = hasDist && sq.FlowField.TrySampleDist(waypoint, out wpDist);
                        if (sq.AnchorPos.DistanceSquaredTo(waypoint) > WaypointArriveRadius * WaypointArriveRadius && (!wpValid || distVal >= wpDist))
                            break;
                        sq.PathIndex++;
                    }
                    activeWp = new Vector2(tx, ty);
                    isFinalWp = false;
                    hasPath = false;
                }
            }
            if (hasPath)
            {
                activeWp = sq.PathWaypoints[sq.PathIndex];
                while (sq.PathIndex < sq.PathWaypoints.Length - 1 && sq.AnchorPos.DistanceTo(activeWp) <= WaypointArriveRadius)
                {
                    sq.PathIndex++;
                    activeWp = sq.PathWaypoints[sq.PathIndex];
                }
                isFinalWp = sq.PathIndex >= sq.PathWaypoints.Length - 1;
            }
            var plannedWp = activeWp;
            bool nativeRecovery = useTerrain && k.TerrainFieldInternal.IsResidentAt(sq.AnchorPos.X, sq.AnchorPos.Y);
            if (nativeRecovery || sq.Retried)
            {
                sq.AnchorRepathDelay = MathF.Max(0.0f, sq.AnchorRepathDelay - dt);
                while (sq.AnchorDetourIndex < sq.AnchorDetour.Length)
                {
                    int idx = sq.AnchorDetourIndex;
                    if (sq.AnchorPos.DistanceSquaredTo(sq.AnchorDetour[idx]) > 0.20f * 0.20f) break;
                    if (nativeRecovery && idx + 1 < sq.AnchorDetour.Length && !k.CanTraverseCorridor(sq.AnchorPos, sq.AnchorDetour[idx + 1], sq.Faction))
                        break;
                    sq.AnchorDetourIndex++;
                }
                if (sq.AnchorDetourIndex < sq.AnchorDetour.Length) activeWp = sq.AnchorDetour[sq.AnchorDetourIndex];
            }

            bool unlockMixedPace = isMixed && !sq.KeepFormationMarch
                && (sq.ForceMarch || sq.AttackId >= 0 || sq.SiegeTargetWallId != -1);
            float moveSpeed = unlockMixedPace && maxSpeedInSquad > 0.1f
                ? maxSpeedInSquad
                : (float.IsFinite(minSpeed) ? minSpeed : UnitDefs.GetDef(UnitDefs.Infantry).speed);
            if (sq.IsSleeping) continue;
            moveSpeed *= StaminaSystem.SpeedMultiplier(sq.StaminaAvg, sq.ForceMarch, sq.Sprint,
                sq.UnitType == UnitDefs.Cavalry || unlockMixedPace);
            if (sq.IsNightRaiding) moveSpeed *= SanitySystem.NightRaidSpeedMult;
            if (!sq.ForceMarch && engagedInSquad > 0)
                moveSpeed *= Mathf.Lerp(1.0f, EngagedSpeedRatio, Math.Clamp(((float)engagedInSquad / aliveInSquad) * 2.0f, 0.0f, 1.0f));

            var toWp = activeWp - sq.AnchorPos;
            float dist = toWp.Length();
            bool narrow = false;
            bool isAssaulting = sq.AttackId >= 0 || sq.SiegeTargetWallId != -1;
            bool nearAssaultCharge = isAssaulting && sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) <= 18.0f * 18.0f;
            bool canColumn = useEnv && aliveInSquad >= 6 && sq.Cols > 2 && (engagedInSquad == 0 || sq.ForceMarch) && !nearAssaultCharge;
            bool nearForcedDeploy = sq.ForceFormation && sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) <= 16.0f;
            if (canColumn && dist > 0.01f)
            {
                var axis = toWp / dist;
                var probe = sq.AnchorPos + axis * MathF.Min(2.5f, dist);
                var wing = axis.Orthogonal() * Math.Clamp(MathF.Sqrt(aliveInSquad) * sq.Spacing * 0.45f, 1.6f, 6.0f);
                bool wingBlocked = !world.IsPointTraversable(probe + wing, sq.Faction) || !world.IsPointTraversable(probe - wing, sq.Faction);
                bool followsRoad = !sq.KeepFormationMarch && !nearForcedDeploy && terrain.RoadSpeed(sq.AnchorPos) > 1.0f && terrain.RoadSpeed(probe) > 1.0f;
                narrow = sq.KeepFormationMarch ? wingBlocked : (followsRoad || wingBlocked);
                sq.ColumnHold = narrow ? 0.8f : MathF.Max(0.0f, sq.ColumnHold - dt);
                narrow = sq.ColumnHold > 0.0f;
            }
            else if (canColumn && !isAssaulting && sq.ColumnBlend > 0.05f)
            {
                var axis = Vector2.FromAngle(sq.AnchorFacing);
                var wing = axis.Orthogonal() * Math.Clamp(MathF.Sqrt(aliveInSquad) * sq.Spacing * 0.45f, 1.6f, 6.0f);
                bool onRoad = !sq.KeepFormationMarch && !sq.ForceFormation && IsOnRoadNear(terrain, sq.AnchorPos);
                narrow = onRoad || !world.IsPointTraversable(sq.AnchorPos + wing, sq.Faction) || !world.IsPointTraversable(sq.AnchorPos - wing, sq.Faction);
                sq.ColumnHold = 0.0f;
            }
            else sq.ColumnHold = 0.0f;
            sq.ColumnBlend = (sq.KeepFormationMarch && !narrow)
                ? 0.0f
                : Mathf.MoveToward(sq.ColumnBlend, narrow ? 1.0f : 0.0f, dt * (isAssaulting ? 3.2f : 1.6f));

            if (dist < 0.1f || sq.AnchorPos.DistanceSquaredTo(sq.ProgressOrigin) > 0.64f || (engagedInSquad > 0 && !sq.ForceMarch))
            {
                sq.ProgressOrigin = sq.AnchorPos; sq.StallTime = 0.0f; sq.Retried = false;
            }
            else if (sq.PathIndex < sq.PathWaypoints.Length && sq.SiegeTargetWallId < 0)
            {
                sq.StallTime += dt;
                if (sq.StallTime > 3.0f)
                {
                    sq.StallTime = 0.0f;
                    if (sq.Retried)
                    {
                        sq.FailedGoal = sq.TargetPos;
                        FieldOrders.Halt(world, sq, false);
                        sq.RouteFailed = true;
                        sq.GuideIssuedAt = Time.GetTicksMsec() * 0.001f;
                        continue;
                    }
                    sq.Retried = true;
                    sq.AnchorDetour = world.TimedFindPath(sq.AnchorPos, plannedWp, true);
                    sq.AnchorDetourIndex = 0;
                }
            }

            if (dist > 0.0001f)
            {
                var moveDir = toWp / dist;
                if (useEnv)
                {
                    if (useTerrain && (!hasFortresses || !fortresses.IsOnWallTop(sq.AnchorPos)))
                    {
                        var grad = terrain.GetGradient(sq.AnchorPos);
                        float sDot = moveDir.Dot(grad);
                        moveSpeed *= Math.Clamp(1.0f - 0.85f * MathF.Max(0.0f, sDot) + 0.25f * MathF.Max(0.0f, -sDot), 0.35f, 1.20f);
                        bool envFrozen = world.EnvClock != null && world.EnvClock.IsRiverFrozen();
                        float envSpd = world.EnvClock != null ? world.EnvClock.GetSpeedMultiplier() : 1.0f;
                        float roadM = 1.0f;
                        float waterD = envFrozen ? 0.0f : terrain.GetWaterDepth(sq.AnchorPos);
                        if (waterD > TerrainField.DeepWaterDepth)
                        {
                            // Match wading troop pace so squad anchor never races across deep water leaving tail stranded.
                            moveSpeed *= terrain.RoadSpeed(sq.AnchorPos) > 1.01f ? 0.46f : 0.34f;
                        }
                        else if (waterD > TerrainField.ShallowWaterMin)
                        {
                            moveSpeed *= 0.52f;
                        }
                        else if (terrain.RoadMasks.Count > 0 && engagedInSquad == 0
                            && (!hasFortresses || (fortresses.GetRampKind(sq.AnchorPos) == 0 && !fortresses.IsOnRubble(sq.AnchorPos))))
                        {
                            roadM = terrain.RoadSpeed(sq.AnchorPos);
                            moveSpeed *= roadM;
                        }
                        if (envSpd < 0.999f) moveSpeed *= roadM > 1.01f ? (0.5f + 0.5f * envSpd) : envSpd;
                    }
                    if (hasFortresses)
                    {
                        if (fortresses.GetRampKind(sq.AnchorPos) == 2) moveSpeed *= 0.45f;
                        else if (fortresses.IsOnRubble(sq.AnchorPos)) moveSpeed *= 0.75f;
                    }
                }
                if (dist > 1.0f && !sq.UseFlowMarch && !unlockMixedPace)
                {
                    float avgLag = lagSum / aliveInSquad;
                    if (avgLag > CohesionLagStart)
                        moveSpeed *= Math.Clamp(1.0f - (avgLag - CohesionLagStart) * 0.14f, 0.30f, 1.0f);
                }

                float maxStep = moveSpeed * dt;
                var stepVec = dist <= maxStep ? toWp : (moveDir * maxStep);
                var prevAnchor = sq.AnchorPos;
                var nextAnchor = sq.AnchorPos + stepVec;
                if (world.CanStepBetween(sq.AnchorPos, nextAnchor, false, sq.Faction))
                    sq.AnchorPos = nextAnchor;
                else
                {
                    var nrm = world.GetBlockingNormal(sq.AnchorPos, nextAnchor);
                    float into = stepVec.Dot(nrm);
                    var slideVec = into < 0.0f ? (stepVec - nrm * into) : stepVec;
                    var slideAnchor = sq.AnchorPos + slideVec;
                    if (slideVec.LengthSquared() > 0.000001f && world.CanStepBetween(sq.AnchorPos, slideAnchor, false, sq.Faction))
                        sq.AnchorPos = slideAnchor;
                    else if (!nativeRecovery && (sq.UseFlowMarch || sq.RallyMarch))
                    {
                        var recovery = sq.AnchorPos.Lerp(world.GetSquadCentroid(sq.Id), 0.25f);
                        if (world.IsOpenCorridorClear(sq.AnchorPos, recovery, sq.Faction)) sq.AnchorPos = recovery;
                    }
                }
                if (nativeRecovery)
                {
                    float advanced = (sq.AnchorPos - prevAnchor).Dot(moveDir);
                    sq.AnchorBlockedTime = MathF.Max(0.0f, sq.AnchorBlockedTime + (advanced < stepVec.Length() * 0.3f ? dt : -dt));
                    if (sq.AnchorBlockedTime >= 0.5f && sq.AnchorRepathDelay <= 0.0f)
                    {
                        var detourGoal = sq.UseFlowMarch ? sq.TargetPos : plannedWp;
                        var route = k.FindLocalRecoveryPath(sq.AnchorPos, detourGoal, true, sq.Faction);
                        sq.AnchorRepathDelay = 1.25f;
                        sq.AnchorBlockedTime = 0.0f;
                        if (route.Length > 0) { sq.AnchorDetour = route; sq.AnchorDetourIndex = 0; }
                    }
                }
                if (useEnv && world.IsPointTraversable(sq.AnchorPos))
                {
                    var trail = sq.AnchorTrail;
                    if (trail.Length == 0 || trail[^1].DistanceSquaredTo(sq.AnchorPos) >= 4.0f)
                    {
                        int newLen = Math.Min(trail.Length + 1, 64);
                        var nextTrail = new Vector2[newLen];
                        int srcStart = trail.Length >= 64 ? 1 : 0;
                        Array.Copy(trail, srcStart, nextTrail, 0, newLen - 1);
                        nextTrail[^1] = sq.AnchorPos;
                        sq.AnchorTrail = nextTrail;
                    }
                }
            }

            if (hasPath && isFinalWp && sq.AnchorPos.DistanceTo(plannedWp) <= 0.25f)
            {
                sq.PathIndex = sq.PathWaypoints.Length;
                // One-shot nearest-slot rebind upon arriving at destination rectangle:
                // prevents cross-formation collisions & orbiting stragglers!
                if (!sq.RallyMarch && !sq.HasLongGoal && !sq.SettledReordered && engagedInSquad == 0 && aliveInSquad >= 4 && sq.ColumnBlend < 0.35f)
                {
                    sq.SettledReordered = true;
                    sq.AnchorFacing = sq.FinalFacing;
                    var aliveIds = ExtractLivingAndDetachDead(world, sq);
                    if (aliveIds.Count > 0)
                    {
                        RebuildSquadFormation(world, sq, aliveIds);
                        foreach (int sidR in aliveIds)
                        {
                            k.AllyBypassSideArr[sidR] = 0;
                            k.HasDetourArr[sidR] = 0;
                            k.StuckTimerArr[sidR] = 0.0f;
                        }
                    }
                }
            }

            float desiredFacing = sq.FinalFacing;
            if (!sq.KeepFormationMarch && (useEnv || sq.PathWaypoints.Length > 1))
            {
                if ((!isFinalWp || dist > FinalFacingRadius) && dist > 0.35f) desiredFacing = toWp.Angle();
            }
            else desiredFacing = sq.KeepFormationMarch ? sq.FinalFacing : sq.TargetFacing;

            float angleDiff = Mathf.AngleDifference(sq.AnchorFacing, desiredFacing);
            float maxTurn = SquadTurnRate * dt;
            sq.AnchorFacing = MathF.Abs(angleDiff) <= maxTurn
                ? desiredFacing
                : Mathf.Wrap(sq.AnchorFacing + Math.Clamp(angleDiff, -maxTurn, maxTurn), -MathF.PI, MathF.PI);
        }
    }

    public void ResetAi() { _aiNextRepathTime.Clear(); _aiTactics.Reset(); }
    public void ForgetAiSquad(int id) => _aiNextRepathTime.Remove(id);

    private static void AiIssueMoveIfNeeded(BattleWorld world, Squad sq, Vector2 desiredPos, float desiredFacing)
    {
        if (world.IsInfiniteWorld && !world.NavGrid.IsPointInsideWindow(sq.AnchorPos, 22.0f)) return;
        bool hasActivePath = sq.PathWaypoints.Length > sq.PathIndex;
        bool targetMovedFar = desiredPos.DistanceSquaredTo(sq.TargetPos) > AiRepathMoveThresholdSq;
        if ((!hasActivePath && sq.AnchorPos.DistanceSquaredTo(desiredPos) > AiRepathMoveThresholdSq) || targetMovedFar)
            world.IssueSquadMoveOrder(sq.Id, desiredPos, desiredFacing);
        else
        {
            float wf = Mathf.Wrap(desiredFacing, -MathF.PI, MathF.PI);
            sq.TargetFacing = wf; sq.FinalFacing = wf;
        }
    }

    private static void ScanContacts(BattleWorld world, List<Squad> active, int[] aliveCounts, Vector2[] centroids, float[] maxEyes, float[] maxVisions)
    {
        var k = world.Kernel;
        var candSqs = new List<Squad>();
        var candCenters = new List<Vector2>();
        var candInForest = new List<byte>();
        bool fogOn = world.FogOfWarEnabled;
        foreach (var sq in world.Squads)
        {
            if (sq.SimActive && aliveCounts[sq.SimIndex] > 0)
            {
                var c = centroids[sq.SimIndex];
                candSqs.Add(sq);
                candCenters.Add(c);
                candInForest.Add((byte)(fogOn && world.Terrain.IsInForest(c) ? 1 : 0));
            }
        }
        int rCount = active.Count;
        var redCenters = new Vector2[rCount];
        var redEyes = new float[rCount];
        var redReaches = new float[rCount];
        var redFacings = new float[rCount];
        var redInForest = new byte[rCount];
        for (int ri = 0; ri < rCount; ri++)
        {
            var sq = active[ri];
            sq.AiContacts.Clear();
            var c = centroids[sq.SimIndex];
            if (sq.AiHome == Vector2.Inf) sq.AiHome = c;
            redCenters[ri] = c;
            redEyes[ri] = maxEyes[sq.SimIndex];
            redReaches[ri] = maxVisions[sq.SimIndex];
            redFacings[ri] = sq.AnchorFacing;
            redInForest[ri] = (byte)(fogOn && world.Terrain.IsInForest(c) ? 1 : 0);
        }
        var fortKeeps = new List<Vector2>();
        if (fogOn && world.Fortresses != null)
        {
            foreach (var fort in world.Fortresses.Fortresses)
                if (fort.OwnerFaction != 0 && !fort.IsCamp && !fort.GarrisonVirtualized) fortKeeps.Add(fort.KeepPos);
        }

        var pairs = k.BatchScanAiContacts(
            fogOn, redCenters, redEyes, redReaches, redFacings, redInForest,
            candCenters.ToArray(), candInForest.ToArray(), fortKeeps.ToArray(),
            VisionDefs.EyeHeightTower, VisionDefs.FortressVisionRange * world.EnvClock.GetVisionMultiplier(),
            VisionDefs.TargetBodyHeight, VisionDefs.TargetInForestConceal,
            VisionDefs.ObscuredThreshold, VisionDefs.HeightGain, VisionDefs.HeightBonusCap,
            VisionDefs.ForwardOffset, VisionDefs.ForestRangeScale, VisionDefs.RayStepM);

        for (int pi = 0; pi + 1 < pairs.Length; pi += 2)
        {
            var obsSq = active[pairs[pi]];
            var tgtSq = candSqs[pairs[pi + 1]];
            if (obsSq.Id == tgtSq.Id) continue;
            if (world.Diplomacy.IsHostile(obsSq.Faction, tgtSq.Faction))
                obsSq.AiContacts[tgtSq.Id] = candCenters[pairs[pi + 1]];
        }

        // Combat-triggered contact fallback: if an AI soldier is actively engaged in melee (e.g. inside dense forest),
        // guarantee its squad registers the hostile attacker's squad so AI never freezes while being attacked!
        for (int ri = 0; ri < rCount; ri++)
        {
            var sq = active[ri];
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                int eid = k.EngagedIdArr[sid];
                if ((uint)eid >= (uint)k.SoldierCount || k.AliveArr[eid] == 0) continue;
                if (!world.Diplomacy.IsHostile(sq.Faction, k.FactionArr[eid])) continue;
                int bSqId = k.WorldSquadIdArr[eid];
                if (bSqId >= 0 && !sq.AiContacts.ContainsKey(bSqId))
                {
                    var bSq = world.GetSquad(bSqId);
                    if (bSq != null) sq.AiContacts[bSqId] = centroids[bSq.SimIndex];
                }
            }
        }

        for (int ri = 0; ri < rCount; ri++)
        {
            var sq = active[ri];
            var center = redCenters[ri];
            if (!sq.AiContacts.ContainsKey(sq.AiTarget)) sq.AiTarget = -1;
            int previous = sq.AiTarget;
            float score = float.PositiveInfinity;
            foreach (var (id, pos) in sq.AiContacts)
            {
                float d = center.DistanceTo(pos);
                float cost = d - (id == previous ? 4.0f : 0.0f);
                var other = world.GetSquad(id);
                if (sq.UnitType == UnitDefs.Cavalry && other.UnitType == UnitDefs.Archer) cost -= 7.0f;
                else if (sq.UnitType == UnitDefs.Infantry && other.UnitType == UnitDefs.Cavalry) cost -= 4.0f;
                else if (sq.UnitType == UnitDefs.Archer && d < 11.0f) cost -= 6.0f;
                if (d < 5.0f) cost -= 12.0f;
                if (cost < score) { score = cost; sq.AiTarget = id; }
            }
            if (sq.AiTarget >= 0) { sq.AiLastSeen = sq.AiContacts[sq.AiTarget]; sq.AiSeenTime = world.SimTime; }
        }
    }

    private static bool FieldGoal(BattleWorld world, Vector2 p) =>
        (!world.IsInfiniteWorld || world.NavGrid.IsPointInsideWindow(p, 5.0f)) && world.IsPointTraversable(p, 1);

    private static void Patrol(BattleWorld world, Squad sq, float now)
    {
        if (!sq.Patrol || !FieldGoal(world, sq.AiHome)) return;
        int leg = (int)MathF.Floor(now / 12.0f) + sq.Id;
        var p = sq.AiHome + Vector2.FromAngle(leg * 2.4f) * 10.0f;
        if (!FieldGoal(world, p)) p = sq.AiHome;
        sq.AiState = new StringName("patrol");
        AiIssueMoveIfNeeded(world, sq, p, (p - sq.AnchorPos).Angle());
    }

    private static bool Regroup(BattleWorld world, Squad sq, Vector2 center, List<Squad> active, float now)
    {
        if (now < sq.RegroupUntil) return true;
        if ((sq.RegroupUntil >= 0.0f && now < sq.RegroupUntil + 8.0f) || now < 1.0f) return false;
        int allies = 0, enemies = 0;
        var rendezvous = sq.AiHome;
        float nearest = 625.0f;
        var regroupName = new StringName("regroup");
        foreach (var ally in active)
        {
            float d = center.DistanceSquaredTo(ally.AnchorPos);
            if (d <= 625.0f)
            {
                allies += world.GetSquadAliveCount(ally.Id);
                if (ally != sq && d < nearest && ally.AiState != regroupName) { rendezvous = ally.AnchorPos; nearest = d; }
            }
        }
        foreach (var (id, pos) in sq.AiContacts)
            if (center.DistanceSquaredTo(pos) < 400.0f) enemies += world.GetSquadAliveCount(id);
        if (enemies <= Math.Max(3, allies * 2)) return false;
        var away = (center - sq.AiLastSeen).Normalized();
        if ((rendezvous - center).Dot(away) < 3.0f) rendezvous = center + away * 10.0f;
        if (!FieldGoal(world, rendezvous)) return false;
        world.IssueSquadMoveOrder(sq.Id, rendezvous, (-away).Angle(), true);
        if (sq.RouteFailed) return false;
        sq.AiState = regroupName;
        sq.RegroupUntil = now + 3.5f;
        return true;
    }

    public void StepSimpleAi(BattleWorld world, float dt)
    {
        if (world.Squads.Count == 0) return;
        float now = world.SimTime;
        var k = world.Kernel;
        int sqN = world.Squads.Count;
        var anchors = new Vector2[sqN];
        for (int i = 0; i < sqN; i++) anchors[i] = world.Squads[i].AnchorPos;
        k.ComputeSquadSummaries(sqN, anchors, Array.Empty<int>(), Array.Empty<Vector2>(), Array.Empty<byte>(), Array.Empty<int>());
        var aliveCounts = k.OutSquadAliveCount;
        var centroids = k.OutSquadCentroid;
        var maxEyes = k.OutSquadMaxEye;
        var maxVisions = k.OutSquadMaxVision;

        var active = new List<Squad>();
        foreach (var sq in world.Squads)
            if (sq.Faction != 0 && !FactionDefs.IsNonCombatant(sq.Faction) && !sq.IsDeserter && !sq.IsSentry && !sq.IsCourier && !sq.IsGrainConvoy && sq.SimActive && aliveCounts[sq.SimIndex] > 0)
                active.Add(sq);
        if (active.Count == 0) return;

        if (world.TickCount == 1 || world.TickCount % VisionDefs.VisionTickInterval == 3)
            ScanContacts(world, active, aliveCounts, centroids, maxEyes, maxVisions);
        if (!world.AiEnabled) return;

        var due = new List<Squad>();
        foreach (var sq in active)
            if (sq.AiHome != Vector2.Inf && now >= _aiNextRepathTime.GetValueOrDefault(sq.Id, 0.0f)) due.Add(sq);
        if (due.Count > AiDecisionsPerTick)
        {
            due.Sort((a, b) =>
            {
                float ta = _aiNextRepathTime.GetValueOrDefault(a.Id, 0.0f);
                float tb = _aiNextRepathTime.GetValueOrDefault(b.Id, 0.0f);
                return ta == tb ? a.Id.CompareTo(b.Id) : ta.CompareTo(tb);
            });
            due.RemoveRange(AiDecisionsPerTick, due.Count - AiDecisionsPerTick);
        }

        if (due.Count == 0) return;
        _aiTactics.PrepareGroups(world, active, aliveCounts, centroids);

        foreach (var sq in due)
        {
            _aiNextRepathTime[sq.Id] = now + AiUpdateInterval + (sq.Id % 5) * 0.06f;
            var center = world.GetSquadCentroid(sq.Id);
            _aiTactics.DecideSquad(world, sq, center, active, now, AiIssueMoveIfNeeded, Patrol, Regroup);
        }
    }

    private static List<int> ExtractLivingAndDetachDead(BattleWorld world, Squad sq)
    {
        var k = world.Kernel;
        var aliveIds = new List<int>(sq.SoldierIds.Count);
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] != 0) aliveIds.Add(sid);
            else k.WorldSquadIdArr[sid] = -1;
        }
        return aliveIds;
    }

    private static Vector2 ComputeCentroid(SimKernel k, List<int> ids)
    {
        if (ids.Count == 0) return Vector2.Zero;
        var sum = Vector2.Zero;
        foreach (int sid in ids) sum += new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
        return sum / ids.Count;
    }
}
