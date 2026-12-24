using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Phase 2 Grand-Tactics Formation &amp; Flexible Splitting Toolkit:
/// - Split by Unit Arm (按兵种一键拆编)
/// - Extract &amp; Deploy Sub-Squad (按需抽调指定人数/兵种直派目标点)
/// - Free Line-Width Formation Resize (按拖拽线宽动态调整列数与纵深)
/// - Freehand Curve / Ambush Killzone Deployment (沿地形弧线展开并齐向伏击中心)
/// - Classic Army Presets (横阵 / 鹤翼交叉火力 / 锋矢突击 / 圆阵防骑).
/// </summary>
public static class FormationPresets
{
    public readonly record struct CurveDeployResult(
        bool Valid,
        Vector2 Center,
        float Facing,
        List<Vector2> LocalSlots,
        Vector2[] WorldSlots);

    /// <summary>
    /// Computes column count matching a dragged frontline width in meters.
    /// </summary>
    public static int ComputeColsForLineWidth(int aliveCount, float spacing, float lineWidthM)
    {
        if (aliveCount <= 1) return 1;
        float safeSp = MathF.Max(0.85f, spacing);
        int cols = (int)MathF.Round(lineWidthM / safeSp) + 1;
        return Math.Clamp(cols, Math.Min(2, aliveCount), aliveCount);
    }

    /// <summary>
    /// Rebuilds a squad's grid formation to match a requested column count while preserving living membership.
    /// </summary>
    public static void ApplyCols(BattleWorld world, Squad sq, int cols)
    {
        if (world == null || sq == null) return;
        var k = world.Kernel;
        var alive = new List<int>(sq.SoldierIds.Count);
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0) alive.Add(sid);
        if (alive.Count == 0) return;
        sq.Cols = Math.Clamp(cols, 1, alive.Count);
        world.SquadSystem.RebuildSquadFormation(world, sq, alive);
    }

    /// <summary>
    /// Splits mixed or multi-squad selections into pure-arm squads (Infantry / Spearman / Archer / Cavalry).
    /// Returns the resulting squad IDs.
    /// </summary>
    public static List<int> SplitByUnitType(BattleWorld world, IReadOnlyList<int> squadIds)
    {
        var result = new List<int>();
        if (world == null || squadIds == null || squadIds.Count == 0) return result;
        var k = world.Kernel;
        var types = UnitDefs.RegisteredTypes();
        var byType = new Dictionary<StringName, List<int>>();
        var seen = new HashSet<int>();

        for (int i = 0; i < squadIds.Count; i++)
        {
            var sq = world.GetSquad(squadIds[i]);
            if (sq == null || sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0 || !seen.Add(sid)) continue;
                var ut = types[k.UnitTypeIdArr[sid]];
                if (!byType.TryGetValue(ut, out var list))
                {
                    list = new List<int>();
                    byType[ut] = list;
                }
                list.Add(sid);
            }
        }

        if (byType.Count <= 1)
        {
            foreach (int id in squadIds)
                if (world.GetSquad(id) != null && world.GetSquadAliveCount(id) > 0) result.Add(id);
            return result;
        }

        foreach (var kv in byType)
        {
            if (kv.Value.Count == 0) continue;
            int newId = world.DetachSoldiersToNewSquad(kv.Value, Vector2.Zero, 0.0f, hasMoveOrder: false);
            if (newId != -1 && !result.Contains(newId))
                result.Add(newId);
        }
        return result;
    }

    /// <summary>
    /// Extracts up to <paramref name="count"/> living soldiers (optionally filtered by <paramref name="filterUnitType"/>)
    /// closest to <paramref name="targetPos"/> from the given player squads, forms a new sub-squad,
    /// and immediately issues a move order to <paramref name="targetPos"/>.
    /// Returns the deployed sub-squad ID (or -1 if none eligible).
    /// </summary>
    public static int ExtractAndDeploySubSquad(
        BattleWorld world,
        IReadOnlyList<int> sourceSquadIds,
        int count,
        StringName filterUnitType,
        Vector2 targetPos,
        float targetFacing,
        int? forcedCols = null,
        bool forceFormation = false)
    {
        if (world == null || sourceSquadIds == null || sourceSquadIds.Count == 0 || count <= 0) return -1;
        var k = world.Kernel;
        int filterTypeId = filterUnitType != null && !filterUnitType.IsEmpty ? UnitDefs.GetTypeId(filterUnitType) : -1;

        var candidates = new List<(int Sid, float DistSq, bool IsGen)>();
        var seen = new HashSet<int>();
        for (int i = 0; i < sourceSquadIds.Count; i++)
        {
            var sq = world.GetSquad(sourceSquadIds[i]);
            if (sq == null || sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0 || !seen.Add(sid)) continue;
                if (filterTypeId >= 0 && k.UnitTypeIdArr[sid] != filterTypeId) continue;
                bool isGen = world.Generals.GetGeneralBySoldierId(sid) != null;
                float dx = k.PosXArr[sid] - targetPos.X;
                float dy = k.PosYArr[sid] - targetPos.Y;
                candidates.Add((sid, dx * dx + dy * dy, isGen));
            }
        }
        if (candidates.Count == 0) return -1;

        // Pick soldiers nearest to the destination (keeping the general with the main body unless unavoidable).
        candidates.Sort((a, b) =>
        {
            if (a.IsGen != b.IsGen) return a.IsGen ? 1 : -1;
            return a.DistSq.CompareTo(b.DistSq);
        });

        int take = Math.Min(count, candidates.Count);
        var picked = new List<int>(take);
        for (int i = 0; i < take; i++) picked.Add(candidates[i].Sid);

        int deployedId = world.DetachSoldiersToNewSquad(picked, targetPos, targetFacing, hasMoveOrder: false);
        if (deployedId == -1) return -1;

        var deployedSq = world.GetSquad(deployedId);
        if (deployedSq != null)
        {
            if (forcedCols.HasValue && forcedCols.Value > 0)
                ApplyCols(world, deployedSq, forcedCols.Value);
            world.IssueSquadMoveOrder(deployedSq.Id, targetPos, targetFacing,
                forceMarch: false, append: false, rallyMode: false, preservePending: false, forceFormation: forceFormation);
        }
        return deployedId;
    }

    /// <summary>
    /// Samples evenly spaced world &amp; local formation slots along a freehand polyline curve,
    /// avoiding impassable cliffs and orienting the formation toward <paramref name="focusPoint"/>.
    /// </summary>
    public static CurveDeployResult BuildCurveSlots(
        BattleWorld world,
        IReadOnlyList<Vector2> curvePoints,
        int count,
        float spacing,
        Vector2 focusPoint)
    {
        if (curvePoints == null || curvePoints.Count < 2 || count <= 0)
            return new CurveDeployResult(false, Vector2.Zero, 0.0f, new List<Vector2>(), Array.Empty<Vector2>());

        // Compute arc lengths
        var arcs = new float[curvePoints.Count];
        float totalLen = 0.0f;
        for (int i = 1; i < curvePoints.Count; i++)
        {
            totalLen += curvePoints[i - 1].DistanceTo(curvePoints[i]);
            arcs[i] = totalLen;
        }
        if (totalLen < 1.0f)
            return new CurveDeployResult(false, curvePoints[0], 0.0f, new List<Vector2>(), Array.Empty<Vector2>());

        float safeSp = MathF.Max(1.05f, spacing);
        int perRow = Math.Clamp((int)MathF.Floor(totalLen / safeSp) + 1, 1, count);
        int rows = (int)MathF.Ceiling((float)count / perRow);

        Vector2 SampleCurve(float s, out Vector2 tangent)
        {
            float clamped = Math.Clamp(s, 0.0f, totalLen);
            int seg = 0;
            while (seg < arcs.Length - 2 && arcs[seg + 1] < clamped) seg++;
            float segLen = MathF.Max(0.001f, arcs[seg + 1] - arcs[seg]);
            float frac = Math.Clamp((clamped - arcs[seg]) / segLen, 0.0f, 1.0f);
            tangent = (curvePoints[seg + 1] - curvePoints[seg]) / segLen;
            return curvePoints[seg].Lerp(curvePoints[seg + 1], frac);
        }

        var midPos = SampleCurve(totalLen * 0.5f, out var midTan);
        var toFocus = focusPoint - midPos;
        float facing = toFocus.LengthSquared() > 0.25f ? toFocus.Angle() : midTan.Orthogonal().Angle();
        var fwdDir = Vector2.FromAngle(facing);

        var worldSlots = new List<Vector2>(count);
        int placed = 0;
        for (int r = 0; r < rows && placed < count; r++)
        {
            int rowCnt = Math.Min(perRow, count - placed);
            for (int c = 0; c < rowCnt && placed < count; c++)
            {
                float u = rowCnt == 1 ? 0.5f : (float)c / (rowCnt - 1);
                var basePt = SampleCurve(u * totalLen, out var tan);
                var toF = focusPoint - basePt;
                var backDir = toF.LengthSquared() > 0.25f ? -toF.Normalized() : -fwdDir;
                var pt = basePt + backDir * (r * safeSp);
                if (world != null && !world.IsPointTraversable(pt, 0))
                {
                    if (world.IsPointTraversable(basePt, 0)) pt = basePt;
                }
                worldSlots.Add(pt);
                placed++;
            }
        }

        // Anchor center is centroid of valid slots
        var sum = Vector2.Zero;
        foreach (var p in worldSlots) sum += p;
        var center = sum / worldSlots.Count;
        if (world != null && !world.IsPointTraversable(center, 0))
            center = worldSlots[worldSlots.Count / 2];

        var localSlots = new List<Vector2>(worldSlots.Count);
        foreach (var p in worldSlots)
            localSlots.Add((p - center).Rotated(-facing));

        return new CurveDeployResult(true, center, facing, localSlots, worldSlots.ToArray());
    }

    /// <summary>
    /// Deploys one or more selected player squads seamlessly along a freehand ambush curve,
    /// orienting every squad toward <paramref name="focusPoint"/> and setting Guard posture.
    /// </summary>
    public static bool DeployCurveAmbush(
        BattleWorld world,
        IReadOnlyList<int> squadIds,
        IReadOnlyList<Vector2> curvePoints,
        Vector2 focusPoint)
    {
        if (world == null || squadIds == null || squadIds.Count == 0 || curvePoints == null || curvePoints.Count < 2)
            return false;

        var active = new List<Squad>();
        int totalSoldiers = 0;
        foreach (int id in squadIds)
        {
            var sq = world.GetSquad(id);
            if (sq == null || sq.Faction != FactionDefs.Player || sq.IsDeserter) continue;
            int alive = world.GetSquadAliveCount(sq.Id);
            if (alive <= 0) continue;
            active.Add(sq);
            totalSoldiers += alive;
        }
        if (active.Count == 0 || totalSoldiers == 0) return false;

        // Compute arc lengths to slice curve proportionally by squad size
        var arcs = new float[curvePoints.Count];
        float totalLen = 0.0f;
        for (int i = 1; i < curvePoints.Count; i++)
        {
            totalLen += curvePoints[i - 1].DistanceTo(curvePoints[i]);
            arcs[i] = totalLen;
        }
        if (totalLen < 1.0f) return false;

        List<Vector2> SliceCurve(float s0, float s1)
        {
            var pts = new List<Vector2>();
            const int samples = 10;
            for (int i = 0; i <= samples; i++)
            {
                float s = Mathf.Lerp(s0, s1, (float)i / samples);
                int seg = 0;
                while (seg < arcs.Length - 2 && arcs[seg + 1] < s) seg++;
                float segLen = MathF.Max(0.001f, arcs[seg + 1] - arcs[seg]);
                float frac = Math.Clamp((s - arcs[seg]) / segLen, 0.0f, 1.0f);
                pts.Add(curvePoints[seg].Lerp(curvePoints[seg + 1], frac));
            }
            return pts;
        }

        float cursor = 0.0f;
        bool anyDeployed = false;
        for (int i = 0; i < active.Count; i++)
        {
            var sq = active[i];
            int alive = world.GetSquadAliveCount(sq.Id);
            float share = (float)alive / totalSoldiers;
            float segStart = cursor;
            float segEnd = i == active.Count - 1 ? totalLen : MathF.Min(totalLen, cursor + totalLen * share);
            cursor = segEnd;

            var subCurve = active.Count == 1 ? new List<Vector2>(curvePoints) : SliceCurve(segStart, segEnd);
            var res = BuildCurveSlots(world, subCurve, alive, sq.Spacing, focusPoint);
            if (!res.Valid) continue;

            world.SquadSystem.ApplyFormationSlots(world, sq, res.LocalSlots);
            world.IssueSquadMoveOrder(sq.Id, res.Center, res.Facing,
                forceMarch: false, append: false, rallyMode: false, preservePending: false, forceFormation: true);
            sq.ResumeOrderKind = OrderKind.Guard;
            sq.GuardAnchor = res.Center;
            sq.GuardFacing = res.Facing;
            sq.GuardRadius = FieldOrders.DefaultGuardRadiusM;
            sq.OrderPreviewSlots = res.WorldSlots;
            sq.OrderPreviewValid = true;
            anyDeployed = true;
        }
        return anyDeployed;
    }

    /// <summary>
    /// Arranges selected player squads into a classic grand-tactics army preset
    /// (auto-splitting a single mixed squad by arm when appropriate so each arm takes its tactical wing).
    /// Returns the resulting squad IDs.
    /// </summary>
    public static List<int> DeployArmyPreset(
        BattleWorld world,
        IReadOnlyList<int> squadIds,
        ArmyFormationPreset preset,
        Vector2 center,
        float facing)
    {
        var ids = new List<int>();
        if (world == null || squadIds == null || squadIds.Count == 0) return ids;

        foreach (int id in squadIds)
        {
            var sq = world.GetSquad(id);
            if (sq != null && sq.Faction == FactionDefs.Player && !sq.IsDeserter && world.GetSquadAliveCount(id) > 0)
                ids.Add(id);
        }
        if (ids.Count == 0) return ids;

        // Auto-split single mixed squad so Line / CraneWing / Wedge / CircleCamp place each arm cleanly
        if (ids.Count == 1)
        {
            var sole = world.GetSquad(ids[0]);
            if (sole != null && sole.UnitType == UnitDefs.Mixed)
                ids = SplitByUnitType(world, ids);
        }

        var melee = new List<Squad>();
        var archers = new List<Squad>();
        var cavalry = new List<Squad>();
        foreach (int id in ids)
        {
            var sq = world.GetSquad(id);
            if (sq == null) continue;
            if (sq.UnitType == UnitDefs.Archer) archers.Add(sq);
            else if (sq.UnitType == UnitDefs.Cavalry) cavalry.Add(sq);
            else melee.Add(sq);
        }

        // For CraneWing with 1 large archer squad (>= 14 men), split into Left & Right crossfire wings!
        if (preset == ArmyFormationPreset.CraneWing && archers.Count == 1 && world.GetSquadAliveCount(archers[0].Id) >= 14)
        {
            var split = world.SplitSquadHalf(archers[0].Id);
            archers.Clear();
            ids.Remove(split[0]);
            foreach (int sid in split)
            {
                var asq = world.GetSquad(sid);
                if (asq != null) { archers.Add(asq); ids.Add(sid); }
            }
        }
        // For CraneWing with 1 large cavalry squad (>= 10 riders), split into Left & Right flank wings!
        if (preset == ArmyFormationPreset.CraneWing && cavalry.Count == 1 && world.GetSquadAliveCount(cavalry[0].Id) >= 10)
        {
            var split = world.SplitSquadHalf(cavalry[0].Id);
            cavalry.Clear();
            ids.Remove(split[0]);
            foreach (int sid in split)
            {
                var csq = world.GetSquad(sid);
                if (csq != null) { cavalry.Add(csq); ids.Add(sid); }
            }
        }

        var fwd = Vector2.FromAngle(facing);
        var right = fwd.Orthogonal();

        void PlaceRow(List<Squad> list, float fwdOff, float latGap, float angleOffsetSign, int? colsOverride = null)
        {
            if (list.Count == 0) return;
            float totalW = 0.0f;
            var widths = new float[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                int cnt = world.GetSquadAliveCount(list[i].Id);
                int cols = colsOverride ?? SquadSystem.RecommendedCols(cnt);
                ApplyCols(world, list[i], Math.Clamp(cols, 2, Math.Max(2, cnt)));
                widths[i] = MathF.Max(5.5f, list[i].Cols * list[i].Spacing);
                totalW += widths[i] + (i > 0 ? latGap : 0.0f);
            }
            float cur = -totalW * 0.5f;
            for (int i = 0; i < list.Count; i++)
            {
                float lat = cur + widths[i] * 0.5f;
                cur += widths[i] + latGap;
                float sideSign = list.Count == 1 ? 0.0f : (lat < 0.0f ? -1.0f : 1.0f);
                float extraFwd = preset == ArmyFormationPreset.CraneWing ? MathF.Abs(lat) * 0.32f : 0.0f;
                var dest = center + fwd * (fwdOff + extraFwd) + right * lat;
                float sqFace = Mathf.Wrap(facing + sideSign * angleOffsetSign, -MathF.PI, MathF.PI);
                if (!world.IsPointTraversable(dest, 0)) dest = center;
                world.IssueSquadMoveOrder(list[i].Id, dest, sqFace, false, false, false, false, forceFormation: true);
            }
        }

        switch (preset)
        {
            case ArmyFormationPreset.Line:
                PlaceRow(melee, 4.0f, 3.0f, 0.0f);
                PlaceRow(archers, -7.5f, 3.5f, 0.0f);
                // Cavalry on left & right wings
                for (int i = 0; i < cavalry.Count; i++)
                {
                    float side = (i % 2 == 0) ? -1.0f : 1.0f;
                    int tier = i / 2;
                    float wingLat = side * (MathF.Max(14.0f, melee.Count * 7.0f + 8.0f) + tier * 9.0f);
                    var dest = center + fwd * 1.5f + right * wingLat;
                    if (!world.IsPointTraversable(dest, 0)) dest = center;
                    world.IssueSquadMoveOrder(cavalry[i].Id, dest, facing, false, false, false, false, forceFormation: true);
                }
                break;

            case ArmyFormationPreset.CraneWing:
                // Concave center melee + forward-angled crossfire archer wings + wide cavalry pincer wings!
                PlaceRow(melee, -2.5f, 2.8f, 0.0f);
                for (int i = 0; i < archers.Count; i++)
                {
                    float side = archers.Count == 1 ? -1.0f : ((i % 2 == 0) ? -1.0f : 1.0f);
                    int tier = i / 2;
                    float wingLat = side * (13.5f + tier * 8.5f);
                    var dest = center + fwd * 7.5f + right * wingLat;
                    float crossFace = Mathf.Wrap(facing - side * 0.48f, -MathF.PI, MathF.PI);
                    if (!world.IsPointTraversable(dest, 0)) dest = center;
                    ApplyCols(world, archers[i], Math.Clamp(world.GetSquadAliveCount(archers[i].Id), 3, 10));
                    world.IssueSquadMoveOrder(archers[i].Id, dest, crossFace, false, false, false, false, forceFormation: true);
                }
                for (int i = 0; i < cavalry.Count; i++)
                {
                    float side = (i % 2 == 0) ? -1.0f : 1.0f;
                    int tier = i / 2;
                    float wingLat = side * (23.0f + tier * 9.0f);
                    var dest = center + fwd * 10.5f + right * wingLat;
                    float pinchFace = Mathf.Wrap(facing - side * 0.35f, -MathF.PI, MathF.PI);
                    if (!world.IsPointTraversable(dest, 0)) dest = center;
                    world.IssueSquadMoveOrder(cavalry[i].Id, dest, pinchFace, false, false, false, false, forceFormation: true);
                }
                break;

            case ArmyFormationPreset.Wedge:
                // Narrow deep spearhead (cavalry or first melee) + echeloned flank guards + rear archers
                var tip = cavalry.Count > 0 ? cavalry : melee;
                var guard = cavalry.Count > 0 ? melee : new List<Squad>();
                for (int i = 0; i < tip.Count; i++)
                {
                    int cnt = world.GetSquadAliveCount(tip[i].Id);
                    ApplyCols(world, tip[i], Math.Clamp((int)MathF.Sqrt(cnt * 0.7f), 2, 5));
                    float lat = (i - (tip.Count - 1) * 0.5f) * 6.5f;
                    float depth = 9.0f - MathF.Abs(lat) * 0.55f;
                    var dest = center + fwd * depth + right * lat;
                    if (!world.IsPointTraversable(dest, 0)) dest = center;
                    world.IssueSquadMoveOrder(tip[i].Id, dest, facing, false, false, false, false, forceFormation: true);
                }
                for (int i = 0; i < guard.Count; i++)
                {
                    float side = (i % 2 == 0) ? -1.0f : 1.0f;
                    int tier = i / 2;
                    var dest = center + fwd * (-1.5f - tier * 5.0f) + right * (side * (9.5f + tier * 6.5f));
                    if (!world.IsPointTraversable(dest, 0)) dest = center;
                    world.IssueSquadMoveOrder(guard[i].Id, dest, Mathf.Wrap(facing + side * 0.25f, -MathF.PI, MathF.PI), false, false, false, false, forceFormation: true);
                }
                PlaceRow(archers, -9.5f, 3.0f, 0.0f);
                break;

            case ArmyFormationPreset.CircleCamp:
                // 360° perimeter defensive ring: melee/cav form outward-facing arc segments around center, archers inside!
                var outer = new List<Squad>(melee.Count + cavalry.Count);
                outer.AddRange(melee);
                outer.AddRange(cavalry);
                if (outer.Count == 1 && world.GetSquadAliveCount(outer[0].Id) >= 12)
                {
                    // Single outer squad: build circular ring slots directly!
                    var osq = outer[0];
                    int cnt = world.GetSquadAliveCount(osq.Id);
                    float r = Math.Clamp(cnt * osq.Spacing / Mathf.Tau, 6.5f, 16.0f);
                    var ringSlots = new List<Vector2>(cnt);
                    for (int k = 0; k < cnt; k++)
                    {
                        float a = k * (Mathf.Tau / cnt);
                        ringSlots.Add(new Vector2(MathF.Cos(a), MathF.Sin(a)) * r);
                    }
                    world.SquadSystem.ApplyFormationSlots(world, osq, ringSlots);
                    world.IssueSquadMoveOrder(osq.Id, center, facing, false, false, false, false, forceFormation: true);
                }
                else
                {
                    float ringR = Math.Clamp(8.5f + outer.Count * 1.6f, 9.0f, 18.0f);
                    for (int i = 0; i < outer.Count; i++)
                    {
                        float ang = facing + i * (Mathf.Tau / Math.Max(1, outer.Count));
                        var dest = center + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * ringR;
                        if (!world.IsPointTraversable(dest, 0)) dest = center;
                        world.IssueSquadMoveOrder(outer[i].Id, dest, Mathf.Wrap(ang, -MathF.PI, MathF.PI), false, false, false, false, forceFormation: true);
                    }
                }
                for (int i = 0; i < archers.Count; i++)
                {
                    float lat = (i - (archers.Count - 1) * 0.5f) * 4.5f;
                    var dest = center + right * lat;
                    if (!world.IsPointTraversable(dest, 0)) dest = center;
                    world.IssueSquadMoveOrder(archers[i].Id, dest, facing, false, false, false, false, forceFormation: true);
                }
                break;
        }

        return ids;
    }

    public static string PresetNameCn(ArmyFormationPreset preset) => preset switch
    {
        ArmyFormationPreset.Line => "横阵",
        ArmyFormationPreset.CraneWing => "鹤翼阵",
        ArmyFormationPreset.Wedge => "锋矢阵",
        ArmyFormationPreset.CircleCamp => "圆阵",
        _ => "军阵",
    };
}
