using System;
using System.Runtime.CompilerServices;

namespace Conquerer.Sim;

/// <summary>
/// Thread-safe flat-struct native C# mirror of FortressSystem (walls, gates, towers, ramps, ladders).
/// Zero heap allocations per query; synced only when world.structure_version changes.
/// </summary>
public sealed class FortressFieldCs
{
    public const byte KindWall = 0;
    public const byte KindGate = 1;
    public const byte KindTower = 2;
    public const float RubbleExtraHeight = 0.35f;

    public const byte FlagNearFort = 1;
    public const byte FlagOnWallTop = 2;
    public const byte FlagOnRubble = 4;
    public const byte FlagOnInnerRamp = 8;
    public const byte FlagOnLadder = 16;
    public const byte FlagClosedGate = 32;
    public const byte FlagFriendlyGate = 64;

    public struct WallSegData
    {
        public int Id;
        public int FortressId;
        public byte Faction;
        public byte Kind;
        public byte IsBreached;
        public byte IsGateOpen;
        public float Cx, Cy;
        public float HalfLen, HalfThick;
        public float Angle;
        public float CosPos, SinPos, CosNeg, SinNeg;
        public float BaseH, WallH;
        public float AabbMinX, AabbMinY, AabbMaxX, AabbMaxY;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsPoint(float x, float y, float margin = 0.0f)
        {
            if (x < AabbMinX - margin || x > AabbMaxX + margin || y < AabbMinY - margin || y > AabbMaxY + margin)
                return false;
            float dx = x - Cx;
            float dy = y - Cy;
            float lx = dx * CosNeg - dy * SinNeg;
            float ly = dx * SinNeg + dy * CosNeg;
            return MathF.Abs(lx) <= (HalfLen + margin) && MathF.Abs(ly) <= (HalfThick + margin);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float SurfaceDistanceSq(float x, float y)
        {
            float dx = x - Cx;
            float dy = y - Cy;
            float lx = dx * CosNeg - dy * SinNeg;
            float ly = dx * SinNeg + dy * CosNeg;
            float cx = Math.Clamp(lx, -HalfLen, HalfLen);
            float cy = Math.Clamp(ly, -HalfThick, HalfThick);
            float wx = Cx + cx * CosPos - cy * SinPos;
            float wy = Cy + cx * SinPos + cy * CosPos;
            float ddx = wx - x;
            float ddy = wy - y;
            return ddx * ddx + ddy * ddy;
        }
    }

    public struct RampData
    {
        public int Id;
        public int FortressId;
        public float StartX, StartY, EndX, EndY;
        public float DirX, DirY, Length, HalfWidth;
        public float BaseH, TopH;
        public byte IsLadder;
        public byte Active;
        public float AabbMinX, AabbMinY, AabbMaxX, AabbMaxY;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsPoint(float x, float y, float widthMargin = 0.0f, float lenMargin = 0.2f)
        {
            float pad = MathF.Max(widthMargin, lenMargin);
            if (x < AabbMinX - pad || x > AabbMaxX + pad || y < AabbMinY - pad || y > AabbMaxY + pad)
                return false;
            float rx = x - StartX;
            float ry = y - StartY;
            float along = rx * DirX + ry * DirY;
            if (along < -lenMargin || along > Length + lenMargin)
                return false;
            float perp = MathF.Abs(rx * (-DirY) + ry * DirX);
            return perp <= (HalfWidth + widthMargin);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float GetRampHeight(float x, float y)
        {
            if (Length <= 0.001f) return TopH;
            float along = (x - StartX) * DirX + (y - StartY) * DirY;
            float t = Math.Clamp(along / Length, 0.0f, 1.0f);
            return BaseH + (TopH - BaseH) * t;
        }
    }

    public struct FortressData
    {
        public int Id;
        public byte OwnerFaction;
        public byte IsCamp;
        public byte HasClear;
        public float Cx, Cy, OuterHw, OuterHh;
        public float BoundsMinX, BoundsMinY, BoundsMaxX, BoundsMaxY;
        public float ClearMinX, ClearMinY, ClearMaxX, ClearMaxY;
        public int WallStart, WallCount;
        public int RampStart, RampCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsBounds(float x, float y, float pad = 0.0f)
            => x >= BoundsMinX - pad && x <= BoundsMaxX + pad && y >= BoundsMinY - pad && y <= BoundsMaxY + pad;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsClear(float x, float y)
            => HasClear != 0 && x >= ClearMinX && x <= ClearMaxX && y >= ClearMinY && y <= ClearMaxY;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsInterior(float x, float y)
            => MathF.Abs(x - Cx) <= OuterHw && MathF.Abs(y - Cy) <= OuterHh;
    }

    public int SyncedVersion = -1;
    public bool HasFortresses => Fortresses.Length > 0 || Walls.Length > 0 || Ramps.Length > 0;
    public bool HasAllBounds;
    public float AllMinX, AllMinY, AllMaxX, AllMaxY;

    public FortressData[] Fortresses = Array.Empty<FortressData>();
    public WallSegData[] Walls = Array.Empty<WallSegData>();
    public RampData[] Ramps = Array.Empty<RampData>();
    public int[] FortWallIds = Array.Empty<int>();
    public int[] FortRampIds = Array.Empty<int>();

    public void Clear()
    {
        SyncedVersion = -1;
        HasAllBounds = false;
        Fortresses = Array.Empty<FortressData>();
        Walls = Array.Empty<WallSegData>();
        Ramps = Array.Empty<RampData>();
        FortWallIds = Array.Empty<int>();
        FortRampIds = Array.Empty<int>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsNearAnyFortress(float x, float y, float pad = 0.0f)
    {
        if (!HasAllBounds) return false;
        if (x < AllMinX - pad || x > AllMaxX + pad || y < AllMinY - pad || y > AllMaxY + pad)
            return false;
        for (int i = 0; i < Fortresses.Length; i++)
        {
            ref readonly var f = ref Fortresses[i];
            if (f.IsCamp == 0 && f.ContainsBounds(x, y, pad))
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SampleEffectiveHeightAndFlags(float x, float y, float terrainH, out byte flags, int moverFaction = 0)
    {
        flags = 0;
        if (!HasAllBounds || x < AllMinX || x > AllMaxX || y < AllMinY || y > AllMaxY)
            return terrainH;

        float bestH = terrainH;
        bool onIntactWall = false;
        bool onRubble = false;

        for (int fi = 0; fi < Fortresses.Length; fi++)
        {
            ref readonly var f = ref Fortresses[fi];
            if (f.IsCamp != 0 || !f.ContainsBounds(x, y))
                continue;
            flags |= FlagNearFort;

            if (!f.ContainsClear(x, y))
            {
                int wEnd = f.WallStart + f.WallCount;
                for (int wi = f.WallStart; wi < wEnd; wi++)
                {
                    ref readonly var seg = ref Walls[FortWallIds[wi]];
                    if (!seg.ContainsPoint(x, y)) continue;
                    if (seg.IsBreached != 0)
                    {
                        onRubble = true;
                        flags |= FlagOnRubble;
                    }
                    else if (seg.Kind == KindGate && seg.IsGateOpen != 0)
                    {
                        // Intact gate swung wide open: ground-level passable archway for all factions!
                        continue;
                    }
                    else
                    {
                        // Both intact walls/towers AND intact gatehouses have a walkable wall-top bridge.
                        // Ground-level attackers are blocked from entering an intact gate by the 5m height step.
                        if (seg.Kind == KindGate && moverFaction >= 0 && seg.Faction == moverFaction)
                        {
                            if (!onIntactWall) flags |= FlagFriendlyGate;
                        }
                        else flags &= unchecked((byte)~FlagFriendlyGate);
                        float topH = seg.BaseH + seg.WallH;
                        if (!onIntactWall || topH > bestH)
                        {
                            bestH = topH;
                            onIntactWall = true;
                        }
                        flags |= FlagOnWallTop;
                    }
                }
            }

            int rEnd = f.RampStart + f.RampCount;
            for (int ri = f.RampStart; ri < rEnd; ri++)
            {
                ref readonly var r = ref Ramps[FortRampIds[ri]];
                if (r.Active != 0 && r.ContainsPoint(x, y, 0.35f))
                {
                    flags |= r.IsLadder != 0 ? FlagOnLadder : FlagOnInnerRamp;
                    if (!onIntactWall && r.ContainsPoint(x, y))
                        return r.GetRampHeight(x, y);
                }
            }

            if (onIntactWall)
                return bestH;
        }

        return onRubble ? terrainH + RubbleExtraHeight : terrainH;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanStepFromCached(float ha, byte aFlags, float bx, float by, float terrainB, float maxStepH, int moverFaction = 0, float terrainA = float.NaN, bool mounted = false)
    {
        if ((aFlags & FlagClosedGate) != 0) return false;
        float hb = SampleEffectiveHeightAndFlags(bx, by, terrainB, out byte bFlags, moverFaction);
        if ((bFlags & FlagClosedGate) != 0) return false;
        // Keep the bridge in the shared wall graph. Only a faction-aware ground probe
        // can use the lower passage, and only where no tower overlaps the gate.
        if (mounted && (bFlags & (FlagOnInnerRamp | FlagOnLadder)) != 0) return false;
        if (!float.IsNaN(terrainA) && ((aFlags | bFlags) & FlagFriendlyGate) != 0
            && ((aFlags & FlagOnWallTop) == 0 || (aFlags & FlagFriendlyGate) != 0)
            && ((bFlags & FlagOnWallTop) == 0 || (bFlags & FlagFriendlyGate) != 0))
            return MathF.Abs(terrainA - terrainB) <= maxStepH;
        if (mounted && (bFlags & FlagOnWallTop) != 0) return false;
        float dh = MathF.Abs(ha - hb);
        if (dh <= maxStepH) return true;
        if (!mounted && dh <= 5.6f && (((aFlags & (FlagOnInnerRamp | FlagOnLadder)) != 0) || ((bFlags & (FlagOnInnerRamp | FlagOnLadder)) != 0)))
            return true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsOnRamp(float x, float y, float widthMargin = 0.35f)
    {
        if (!HasAllBounds || x < AllMinX - widthMargin || x > AllMaxX + widthMargin || y < AllMinY - widthMargin || y > AllMaxY + widthMargin)
            return false;
        for (int i = 0; i < Ramps.Length; i++)
        {
            if (Ramps[i].Active != 0 && Ramps[i].ContainsPoint(x, y, widthMargin))
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsOnWallTop(float x, float y)
    {
        if (!HasAllBounds || x < AllMinX || x > AllMaxX || y < AllMinY || y > AllMaxY)
            return false;
        for (int fi = 0; fi < Fortresses.Length; fi++)
        {
            ref readonly var f = ref Fortresses[fi];
            if (f.IsCamp != 0 || !f.ContainsBounds(x, y) || f.ContainsClear(x, y))
                continue;
            int wEnd = f.WallStart + f.WallCount;
            for (int wi = f.WallStart; wi < wEnd; wi++)
            {
                ref readonly var seg = ref Walls[FortWallIds[wi]];
                if (seg.IsBreached == 0 && seg.ContainsPoint(x, y))
                    return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBlockedByClosedGate(float x, float y, int moverFaction = 0)
    {
        if (!HasAllBounds || x < AllMinX || x > AllMaxX || y < AllMinY || y > AllMaxY)
            return false;
        for (int fi = 0; fi < Fortresses.Length; fi++)
        {
            ref readonly var f = ref Fortresses[fi];
            if (f.IsCamp != 0 || !f.ContainsBounds(x, y) || f.ContainsClear(x, y))
                continue;
            int wEnd = f.WallStart + f.WallCount;
            for (int wi = f.WallStart; wi < wEnd; wi++)
            {
                ref readonly var seg = ref Walls[FortWallIds[wi]];
                if (seg.Kind == KindGate && seg.IsBreached == 0 && (moverFaction < 0 || seg.Faction != moverFaction) && seg.ContainsPoint(x, y))
                    return true;
            }
        }
        return false;
    }

    public void GetWallBlockingNormal(float fx, float fy, float bx, float by, out float nx, out float ny)
    {
        int foundIdx = -1;
        for (int fi = 0; fi < Fortresses.Length; fi++)
        {
            ref readonly var f = ref Fortresses[fi];
            if (f.IsCamp != 0) continue;
            if (!f.ContainsBounds(bx, by) && !f.ContainsBounds(fx, fy)) continue;

            int wEnd = f.WallStart + f.WallCount;
            for (int wi = f.WallStart; wi < wEnd; wi++)
            {
                int segIdx = FortWallIds[wi];
                ref readonly var s = ref Walls[segIdx];
                if (s.IsBreached == 0 && s.ContainsPoint(bx, by, 0.25f))
                {
                    foundIdx = segIdx;
                    break;
                }
            }
            if (foundIdx != -1) break;
            for (int wi = f.WallStart; wi < wEnd; wi++)
            {
                int segIdx = FortWallIds[wi];
                ref readonly var s = ref Walls[segIdx];
                if (s.IsBreached == 0 && s.Kind != KindGate && s.ContainsPoint(fx, fy, 0.25f))
                {
                    foundIdx = segIdx;
                    break;
                }
            }
            if (foundIdx != -1) break;
        }

        if (foundIdx == -1)
        {
            float ddx = fx - bx;
            float ddy = fy - by;
            float lenSq = ddx * ddx + ddy * ddy;
            if (lenSq > 0.0001f)
            {
                float inv = 1.0f / MathF.Sqrt(lenSq);
                nx = ddx * inv;
                ny = ddy * inv;
            }
            else
            {
                nx = -1.0f;
                ny = 0.0f;
            }
            return;
        }

        ref readonly var seg = ref Walls[foundIdx];
        float rx = fx - seg.Cx;
        float ry = fy - seg.Cy;
        float lx = rx * seg.CosNeg - ry * seg.SinNeg;
        float ly = rx * seg.SinNeg + ry * seg.CosNeg;
        float lnx, lny;

        if (!seg.ContainsPoint(fx, fy))
        {
            // Smooth rounded-corner normal: vector from closest point on OBB to from_pos.
            // On flat faces this is the exact face normal; on every 90-deg corner it forms a smooth circular arc
            // so soldiers glide cleanly around bastions, wall ends, and ramp mouths without corner oscillation!
            float clx = Math.Clamp(lx, -seg.HalfLen, seg.HalfLen);
            float cly = Math.Clamp(ly, -seg.HalfThick, seg.HalfThick);
            float dxC = lx - clx;
            float dyC = ly - cly;
            float lenSqC = dxC * dxC + dyC * dyC;
            if (lenSqC > 0.00001f)
            {
                float invC = 1.0f / MathF.Sqrt(lenSqC);
                lnx = dxC * invC;
                lny = dyC * invC;
            }
            else if (MathF.Abs(lx) - seg.HalfLen > MathF.Abs(ly) - seg.HalfThick)
            {
                lnx = lx >= 0.0f ? 1.0f : -1.0f;
                lny = 0.0f;
            }
            else
            {
                lnx = 0.0f;
                lny = ly >= 0.0f ? 1.0f : -1.0f;
            }
        }
        else
        {
            float dx = seg.HalfLen - MathF.Abs(lx);
            float dy = seg.HalfThick - MathF.Abs(ly);
            if (dx < dy)
            {
                lnx = lx >= 0.0f ? -1.0f : 1.0f;
                lny = 0.0f;
            }
            else
            {
                lnx = 0.0f;
                lny = ly >= 0.0f ? -1.0f : 1.0f;
            }
        }

        nx = lnx * seg.CosPos - lny * seg.SinPos;
        ny = lnx * seg.SinPos + lny * seg.CosPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetFortressContainingInterior(float x, float y)
    {
        if (!HasAllBounds || x < AllMinX || x > AllMaxX || y < AllMinY || y > AllMaxY)
            return -1;
        for (int i = 0; i < Fortresses.Length; i++)
        {
            ref readonly var f = ref Fortresses[i];
            if (f.IsCamp == 0 && f.ContainsInterior(x, y))
                return f.Id;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetFortressNearPoint(float x, float y, float pad = 2.0f)
    {
        if (!HasAllBounds || x < AllMinX - pad || x > AllMaxX + pad || y < AllMinY - pad || y > AllMaxY + pad)
            return -1;
        for (int i = 0; i < Fortresses.Length; i++)
        {
            ref readonly var f = ref Fortresses[i];
            if (f.IsCamp == 0 && f.ContainsBounds(x, y, pad))
                return f.Id;
        }
        return -1;
    }

    public bool FortressHasBreach(int fortressId)
    {
        for (int fi = 0; fi < Fortresses.Length; fi++)
        {
            ref readonly var f = ref Fortresses[fi];
            if (f.Id != fortressId || f.IsCamp != 0) continue;
            int wEnd = f.WallStart + f.WallCount;
            for (int wi = f.WallStart; wi < wEnd; wi++)
            {
                if (Walls[FortWallIds[wi]].IsBreached != 0)
                    return true;
            }
            return false;
        }
        return false;
    }

    /// <summary>
    /// Decides by shortest distance (A1) whether an exterior soldier targeting inside destFortId
    /// should climb a deployed siege ladder (and cross wall -> inner stone ramp) vs. walk through a breach.
    /// Returns true if a siege ladder is the ONLY route or strictly shorter than the nearest breach.
    /// </summary>
    public bool ShouldClimbLadderIntoCourtyard(float px, float py, float destX, float destY, int destFortId)
    {
        if (destFortId < 0) return false;

        // Shortest route via an active exterior siege ladder on destFortId
        float bestLadderTotal = float.PositiveInfinity;
        for (int i = 0; i < Ramps.Length; i++)
        {
            ref readonly var r = ref Ramps[i];
            if (r.Active == 0 || r.IsLadder == 0 || r.FortressId != destFortId) continue;
            float dToBase = MathF.Sqrt((px - r.StartX) * (px - r.StartX) + (py - r.StartY) * (py - r.StartY));
            float dFromTop = MathF.Sqrt((destX - r.EndX) * (destX - r.EndX) + (destY - r.EndY) * (destY - r.EndY));
            float total = dToBase + r.Length * 1.4f + dFromTop + 5.0f;
            if (total < bestLadderTotal) bestLadderTotal = total;
        }
        if (float.IsPositiveInfinity(bestLadderTotal)) return false;

        // Shortest route via any open breach/gate on destFortId
        float bestBreachTotal = float.PositiveInfinity;
        for (int fi = 0; fi < Fortresses.Length; fi++)
        {
            ref readonly var f = ref Fortresses[fi];
            if (f.Id != destFortId || f.IsCamp != 0) continue;
            int wEnd = f.WallStart + f.WallCount;
            for (int wi = f.WallStart; wi < wEnd; wi++)
            {
                ref readonly var seg = ref Walls[FortWallIds[wi]];
                if (seg.IsBreached == 0) continue;
                float d1 = MathF.Sqrt((px - seg.Cx) * (px - seg.Cx) + (py - seg.Cy) * (py - seg.Cy));
                float d2 = MathF.Sqrt((destX - seg.Cx) * (destX - seg.Cx) + (destY - seg.Cy) * (destY - seg.Cy));
                float total = d1 + d2;
                if (total < bestBreachTotal) bestBreachTotal = total;
            }
            break;
        }

        // If no breach exists, ladder is the ONLY way in; otherwise pick strictly shorter route!
        return bestLadderTotal < bestBreachTotal;
    }

    /// <summary>
    /// If a soldier is parked right on top of a ladder/ramp wall-top mouth, returns a gentle tangent nudge
    /// along the wall walkway so arrivals automatically clear the mouth for soldiers climbing behind them.
    /// </summary>
    public bool GetWallMouthClearanceNudge(float px, float py, int soldierIdx, out float nx, out float ny)
    {
        nx = 0f;
        ny = 0f;
        for (int i = 0; i < Ramps.Length; i++)
        {
            ref readonly var r = ref Ramps[i];
            if (r.Active == 0) continue;
            float dx = px - r.EndX;
            float dy = py - r.EndY;
            if (dx * dx + dy * dy <= 2.4f * 2.4f)
            {
                // Perpendicular to ramp direction runs directly along the wall top!
                float tangX = -r.DirY;
                float tangY = r.DirX;
                float side = (dx * tangX + dy * tangY) >= 0.0f ? 1.0f : -1.0f;
                if (MathF.Abs(dx * tangX + dy * tangY) < 0.25f)
                    side = (soldierIdx & 1) == 0 ? 1.0f : -1.0f;
                nx = tangX * side;
                ny = tangY * side;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Destination-aware fixed-rail ramp/ladder funneling:
    /// - Climbing UP from exterior: ONLY outer siege ladders.
    /// - Climbing UP from courtyard: ONLY inner stone ramps of that fortress.
    /// - Descending DOWN to courtyard: ONLY inner stone ramps of that fortress.
    /// - Descending DOWN to exterior: compares outer siege ladder vs inner ramp+breach by shortest distance (A1).
    /// </summary>
    public bool FindReachableRampFunnel(
        float px,
        float py,
        bool climbingUp,
        float destX,
        float destY,
        int destFortId,
        out bool onRamp,
        out float tx,
        out float ty,
        out float distToEntry)
    {
        int insideFortId = GetFortressContainingInterior(px, py);
        int myNearFortId = insideFortId != -1 ? insideFortId : GetFortressNearPoint(px, py, 2.5f);
        bool descendingToCourtyard = !climbingUp && myNearFortId != -1 && destFortId == myNearFortId;
        bool descendingToExterior = !climbingUp && myNearFortId != -1 && destFortId != myNearFortId;
        bool hasBreachForExit = descendingToExterior && FortressHasBreach(myNearFortId);

        for (int i = 0; i < Ramps.Length; i++)
        {
            ref readonly var r = ref Ramps[i];
            if (r.Active == 0 || !r.ContainsPoint(px, py, 0.45f, 0.4f)) continue;

            // If climbing up and already standing cleanly on the wall top, release the ramp rail
            // so FlowField steers immediately along the wall top instead of pushing past the outer parapet.
            if (climbingUp && IsOnWallTop(px, py))
            {
                onRamp = false;
                tx = 0f;
                ty = 0f;
                distToEntry = float.PositiveInfinity;
                return false;
            }

            // CRITICAL: If soldier just crested an outer siege ladder onto the wall while targeting the courtyard,
            // finish driving FORWARD onto the wall centerline — NEVER reverse back down the ladder or overshoot the wall!
            if (descendingToCourtyard && r.IsLadder != 0)
            {
                float along = Math.Clamp((px - r.StartX) * r.DirX + (py - r.StartY) * r.DirY, 0.0f, r.Length);
                if (along < r.Length - 0.15f)
                {
                    float pushOut = r.Length + 0.35f;
                    tx = r.StartX + r.DirX * pushOut;
                    ty = r.StartY + r.DirY * pushOut;
                    onRamp = true;
                    distToEntry = 0.0f;
                    return true;
                }
                continue;
            }
            if (descendingToExterior && !hasBreachForExit && r.IsLadder == 0) continue;
            if (climbingUp && insideFortId != -1 && r.IsLadder != 0) continue;

            float al = Math.Clamp((px - r.StartX) * r.DirX + (py - r.StartY) * r.DirY, 0.0f, r.Length);
            float targetAlong = climbingUp ? MathF.Min(r.Length + 0.35f, al + 2.6f) : MathF.Max(-2.6f, al - 2.8f);
            tx = r.StartX + r.DirX * targetAlong;
            ty = r.StartY + r.DirY * targetAlong;
            onRamp = true;
            distToEntry = 0.0f;
            return true;
        }

        int bestIdx = -1;
        float bestScore = 90.0f;
        float bestEntryDist = float.PositiveInfinity;
        for (int i = 0; i < Ramps.Length; i++)
        {
            ref readonly var r = ref Ramps[i];
            if (r.Active == 0) continue;
            if (climbingUp)
            {
                if (insideFortId == -1)
                {
                    if (r.IsLadder == 0) continue;
                    if (destFortId != -1 && r.FortressId != destFortId) continue;
                }
                else
                {
                    if (r.IsLadder != 0 || r.FortressId != insideFortId) continue;
                }
            }
            else
            {
                if (myNearFortId != -1 && r.FortressId != myNearFortId) continue;
                if (descendingToCourtyard && r.IsLadder != 0) continue;
                if (descendingToExterior && !hasBreachForExit && r.IsLadder == 0) continue;
            }

            float ex = climbingUp ? r.StartX : r.EndX;
            float ey = climbingUp ? r.StartY : r.EndY;
            float ox = climbingUp ? r.EndX : r.StartX;
            float oy = climbingUp ? r.EndY : r.StartY;
            float dEntry = MathF.Sqrt((px - ex) * (px - ex) + (py - ey) * (py - ey));
            if (dEntry > 65.0f) continue;

            // Score by total travel distance (to entry + ramp + from exit to destination) for true shortest-path selection!
            float dExitToDest = MathF.Sqrt((destX - ox) * (destX - ox) + (destY - oy) * (destY - oy));
            float score = dEntry + r.Length + dExitToDest * 0.45f;
            if (descendingToExterior && r.IsLadder == 0)
                score += 12.0f; // Extra detour cost to cross courtyard to breach when descending to exterior

            if (score < bestScore)
            {
                bestScore = score;
                bestEntryDist = dEntry;
                bestIdx = i;
            }
        }

        if (bestIdx == -1)
        {
            onRamp = false;
            tx = 0f;
            ty = 0f;
            distToEntry = float.PositiveInfinity;
            return false;
        }

        ref readonly var best = ref Ramps[bestIdx];
        distToEntry = bestEntryDist;
        onRamp = false;
        if (climbingUp)
        {
            float latErr = MathF.Abs((px - best.StartX) * (-best.DirY) + (py - best.StartY) * best.DirX);
            if (distToEntry > 2.0f && latErr > best.HalfWidth * 0.78f)
            {
                // Clean queue staging point right in front of the ladder/ramp mouth
                tx = best.StartX - best.DirX * 1.5f;
                ty = best.StartY - best.DirY * 1.5f;
            }
            else
            {
                tx = best.StartX + (best.EndX - best.StartX) * 0.30f;
                ty = best.StartY + (best.EndY - best.StartY) * 0.30f;
            }
        }
        else
        {
            float latErr = MathF.Abs((px - best.EndX) * (-best.DirY) + (py - best.EndY) * best.DirX);
            if (distToEntry > 2.2f && latErr > best.HalfWidth * 0.85f)
            {
                tx = best.EndX + best.DirX * 0.6f;
                ty = best.EndY + best.DirY * 0.6f;
            }
            else
            {
                // Drive straight onto the top of the ramp/ladder heading downward
                tx = best.EndX + (best.StartX - best.EndX) * 0.30f;
                ty = best.EndY + (best.StartY - best.EndY) * 0.30f;
            }
        }
        return true;
    }

    public int FindSiegeTargetNear(float px, float py, byte attackerFaction, float maxDist, int prefWallId)
    {
        if (!IsNearAnyFortress(px, py, maxDist)) return -1;
        float maxDistSq = maxDist * maxDist;

        if (prefWallId >= 0 && prefWallId < Walls.Length)
        {
            ref readonly var pSeg = ref Walls[prefWallId];
            if (pSeg.IsBreached == 0 && pSeg.IsGateOpen == 0 && pSeg.Faction != attackerFaction && pSeg.SurfaceDistanceSq(px, py) <= maxDistSq)
                return prefWallId;
        }

        int bestGate = -1;
        float bestGateDistSq = maxDistSq;
        for (int fi = 0; fi < Fortresses.Length; fi++)
        {
            ref readonly var f = ref Fortresses[fi];
            if (f.IsCamp != 0 || !f.ContainsBounds(px, py, maxDist)) continue;
            int wEnd = f.WallStart + f.WallCount;
            for (int wi = f.WallStart; wi < wEnd; wi++)
            {
                int segIdx = FortWallIds[wi];
                ref readonly var seg = ref Walls[segIdx];
                if (seg.IsBreached != 0 || seg.IsGateOpen != 0 || seg.Faction == attackerFaction) continue;
                if (seg.Kind != KindGate) continue;
                float dSq = seg.SurfaceDistanceSq(px, py);
                if (dSq <= bestGateDistSq)
                {
                    bestGateDistSq = dSq;
                    bestGate = segIdx;
                }
            }
        }
        return bestGate;
    }
}
