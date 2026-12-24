using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Thick-walled fortress, wall segments, ramps/ladders, and Keep capture system.
/// Pure C# simulation module (world coordinates in meters).
/// Ported from src/sim/fortress_system.gd.
/// </summary>
public sealed class FortressSystem
{
    public static readonly StringName KindWall = new("wall");
    public static readonly StringName KindGate = new("gate");
    public static readonly StringName KindTower = new("tower");

    public const float DefaultWallHalfThickness = 2.0f;
    public const float DefaultTowerHalfSize = 2.8f;
    public const float DefaultWallHeight = 5.5f;
    public const float DefaultTowerHeight = 6.2f;
    public const float DefaultGateWidth = 6.0f;

    public const float DefaultHpGate = 600.0f;
    public const float DefaultHpWall = 1400.0f;
    public const float DefaultHpTower = 1800.0f;

    public const float InnerRampHalfWidth = 2.2f;
    public const float LadderHalfWidth = 1.35f;
    public const float LadderLengthOutside = 5.6f;
    public const float LadderDeployMaxDist = 5.5f;
    public const float LadderMinSpacing = 5.0f;
    public const float RubbleExtraHeight = 0.35f;

    public sealed class FortressTask
    {
        public StringName Kind;
        public StringName UnitType;
        public int Count;
        public float CoinCost;
        public float ManpowerCost;
        public float TotalTime;
        public float RemainingTime;
    }

    public readonly record struct RepairStatus(
        bool NeedsRepair,
        int DamagedCount,
        int BreachedCount,
        int LadderCount,
        float CoinCost);

    public sealed class WallSegment
    {
        public int Id;
        public int FortressId;
        public int Faction = 1;
        public StringName Kind = KindWall;
        public Vector2 Center = Vector2.Zero;
        public float HalfLength = 5.0f;
        public float HalfThickness = 2.0f;
        public float Angle;
        private float _cosNeg = 1.0f;
        private float _sinNeg;
        private float _cosPos = 1.0f;
        private float _sinPos;
        public Vector2 OutwardNormal = Vector2.Left;
        public float BaseHeight;
        public float WallHeight = 5.5f;
        public float Hp = 1400.0f;
        public float MaxHp = 1400.0f;
        public bool IsBreached;
        public bool IsGateOpen;
        public bool GateManualHold;
        public float GateCloseAt = -1.0f;
        public bool GateNoticeSent;
        public bool LadderViable = true;
        public bool IsParapet;
        public bool IsHeavyTower;
        public float WallRunStart;
        public Vector2 WallJointStart = Vector2.Inf;
        public Vector2 WallJointEnd = Vector2.Inf;
        public float GateWingWidth;
        public Rect2 Aabb;

        public void SetAngle(float a)
        {
            Angle = a;
            (_sinPos, _cosPos) = MathF.SinCos(a);
            _cosNeg = _cosPos;
            _sinNeg = -_sinPos;
            RecomputeAabb();
        }

        public void RecomputeAabb()
        {
            float ex = MathF.Abs(_cosPos) * HalfLength + MathF.Abs(_sinPos) * HalfThickness;
            float ey = MathF.Abs(_sinPos) * HalfLength + MathF.Abs(_cosPos) * HalfThickness;
            Aabb = new Rect2(Center.X - ex, Center.Y - ey, ex * 2.0f, ey * 2.0f);
        }

        public Vector2 ToLocal(Vector2 worldPos)
        {
            float dx = worldPos.X - Center.X;
            float dy = worldPos.Y - Center.Y;
            return new Vector2(dx * _cosNeg - dy * _sinNeg, dx * _sinNeg + dy * _cosNeg);
        }

        public Vector2 ToWorld(Vector2 localPos) => new(
            Center.X + localPos.X * _cosPos - localPos.Y * _sinPos,
            Center.Y + localPos.X * _sinPos + localPos.Y * _cosPos);

        public bool ContainsPoint(Vector2 pos, float margin = 0.0f)
        {
            if (pos.X < Aabb.Position.X - margin || pos.X > Aabb.End.X + margin
                || pos.Y < Aabb.Position.Y - margin || pos.Y > Aabb.End.Y + margin)
                return false;
            float dx = pos.X - Center.X;
            float dy = pos.Y - Center.Y;
            float lx = dx * _cosNeg - dy * _sinNeg;
            float ly = dx * _sinNeg + dy * _cosNeg;
            return MathF.Abs(lx) <= HalfLength + margin && MathF.Abs(ly) <= HalfThickness + margin;
        }

        public Vector2 ClosestPointOnSurface(Vector2 pos)
        {
            var lp = ToLocal(pos);
            return ToWorld(new Vector2(Math.Clamp(lp.X, -HalfLength, HalfLength), Math.Clamp(lp.Y, -HalfThickness, HalfThickness)));
        }

        public Vector2[] GetCornersWorld() => new[]
        {
            ToWorld(new Vector2(-HalfLength, -HalfThickness)),
            ToWorld(new Vector2(HalfLength, -HalfThickness)),
            ToWorld(new Vector2(HalfLength, HalfThickness)),
            ToWorld(new Vector2(-HalfLength, HalfThickness)),
        };
    }

    public sealed class WallRamp
    {
        public int Id;
        public int FortressId;
        public int WallSegmentId = -1;
        public Vector2 StartPos = Vector2.Zero;
        public Vector2 EndPos = Vector2.Zero;
        public float HalfWidth = 2.2f;
        public bool IsLadder;
        public bool Active = true;
        public float BaseHeight;
        public float TopHeight = 5.5f;
        private Vector2 _dir = Vector2.Right;
        private float _length = 1.0f;
        private float _invLenSq = 1.0f;
        private Vector2 _ab = Vector2.Right;
        public Rect2 Aabb;

        public void RecomputeGeometry()
        {
            _ab = EndPos - StartPos;
            float lenSq = _ab.LengthSquared();
            if (lenSq > 0.00001f)
            {
                _length = MathF.Sqrt(lenSq);
                _dir = _ab / _length;
                _invLenSq = 1.0f / lenSq;
            }
            else
            {
                _length = 0.01f;
                _dir = Vector2.Right;
                _invLenSq = 10000.0f;
            }
            float minX = MathF.Min(StartPos.X, EndPos.X) - HalfWidth;
            float maxX = MathF.Max(StartPos.X, EndPos.X) + HalfWidth;
            float minY = MathF.Min(StartPos.Y, EndPos.Y) - HalfWidth;
            float maxY = MathF.Max(StartPos.Y, EndPos.Y) + HalfWidth;
            Aabb = new Rect2(minX, minY, maxX - minX, maxY - minY);
        }

        public float GetLength() => _length;
        public Vector2 GetDir() => _dir;

        public bool ContainsPoint(Vector2 pos, float widthMargin = 0.0f, float lenMargin = 0.2f)
        {
            float pad = MathF.Max(widthMargin, lenMargin);
            if (pos.X < Aabb.Position.X - pad || pos.X > Aabb.End.X + pad
                || pos.Y < Aabb.Position.Y - pad || pos.Y > Aabb.End.Y + pad)
                return false;
            float relX = pos.X - StartPos.X;
            float relY = pos.Y - StartPos.Y;
            float along = relX * _dir.X + relY * _dir.Y;
            if (along < -lenMargin || along > _length + lenMargin) return false;
            float lat = MathF.Abs(relX * (-_dir.Y) + relY * _dir.X);
            return lat <= HalfWidth + widthMargin;
        }

        public float GetRampHeight(Vector2 pos)
        {
            float t = Math.Clamp(((pos.X - StartPos.X) * _ab.X + (pos.Y - StartPos.Y) * _ab.Y) * _invLenSq, 0.0f, 1.0f);
            return Mathf.Lerp(BaseHeight, TopHeight, t);
        }

        public Vector2[] GetCornersWorld()
        {
            var perp = new Vector2(-_dir.Y, _dir.X) * HalfWidth;
            return new[] { StartPos - perp, EndPos - perp, EndPos + perp, StartPos + perp };
        }
    }

    public sealed class Fortress
    {
        public int Id;
        public int OwnerFaction = 1;
        public Vector2 Center = Vector2.Zero;
        public Vector2 OuterHalfSize = new(21.0f, 17.0f);
        public float WidthM = 42.0f;
        public float HeightM = 34.0f;
        public float BaseElevation = 3.0f;
        public StringName GateSide = new("west");
        public int Tier = 1;
        public StringName Archetype = LogisticsDefs.ArchetypePlainsFortress;
        public string ArchetypeCn = "要塞";
        public string DisplayName = string.Empty;
        public bool IsCamp;
        public Vector2I MacroCell = Vector2I.Zero;
        public Rect2 Bounds;
        public Rect2 InnerClearRect;
        public List<int> WallSegmentIds = new();
        public List<int> RampIds = new();
        public Vector2 KeepPos = Vector2.Zero;
        public float KeepRadius = 7.0f;
        public float CaptureProgress;
        public int CapturingFaction = -1;
        public bool Captured;

        public float Manpower = 22.5f;
        public float MaxManpower = 45.0f;
        public float ManpowerRegen = 0.45f;
        public float CoinIncome = 2.5f;
        public float HealMult = 1.0f;
        public float SupplyRadius = 40.0f;
        public float GrainStock = 360.0f;
        public float MaxGrain = 600.0f;
        public float GrainProdPerSec = 0.90f; // Intentionally slow: cannot sustain a full garrison alone!
        public float GrainUpkeepPerSec;
        public bool AutoSendConvoys = true;
        public float LastConvoySentAt = -1000.0f;
        public bool StarvationSallyTriggered;
        public float GrainRatio => MaxGrain > 1.0f ? Math.Clamp(GrainStock / MaxGrain, 0.0f, 1.0f) : 1.0f;
        public readonly List<FortressTask> TaskQueue = new();
        public bool BountyClaimed;

        public float IntelProgress;
        public float IntelFreshTimer;
        public bool Discovered;

        public bool GarrisonVirtualized;
        public Dictionary<string, object> VirtualGarrison;
        public readonly List<int> GarrisonSquadIds = new();
        public FortressGenerator.FortressLayout Layout;

        public bool ContainsInterior(Vector2 pos)
        {
            if (Layout != null) return Geometry2D.IsPointInPolygon(pos, Layout.WallPolygon);
            return MathF.Abs(pos.X - Center.X) <= OuterHalfSize.X && MathF.Abs(pos.Y - Center.Y) <= OuterHalfSize.Y;
        }
    }

    public readonly List<Fortress> Fortresses = new();
    public readonly List<WallSegment> WallSegments = new();
    public readonly List<WallRamp> Ramps = new();
    public Rect2 AllFortressesBounds;
    private bool _hasAllBounds;
    public int LastSampleFlags;

    public void Clear()
    {
        Fortresses.Clear();
        WallSegments.Clear();
        Ramps.Clear();
        AllFortressesBounds = new Rect2();
        _hasAllBounds = false;
    }

    public bool IsEmpty() => WallSegments.Count == 0 && Ramps.Count == 0 && Fortresses.Count == 0;

    public void RefreshFortressBounds(Fortress f, float margin = 4.0f)
    {
        if (f.IsCamp)
        {
            float r = MathF.Max(f.KeepRadius, 8.0f);
            f.Bounds = new Rect2(f.KeepPos.X - r, f.KeepPos.Y - r, r * 2.0f, r * 2.0f);
            return;
        }
        float minX = f.Center.X - f.OuterHalfSize.X;
        float maxX = f.Center.X + f.OuterHalfSize.X;
        float minY = f.Center.Y - f.OuterHalfSize.Y;
        float maxY = f.Center.Y + f.OuterHalfSize.Y;
        foreach (int segId in f.WallSegmentIds)
        {
            var seg = WallSegments[segId];
            minX = MathF.Min(minX, seg.Aabb.Position.X);
            maxX = MathF.Max(maxX, seg.Aabb.End.X);
            minY = MathF.Min(minY, seg.Aabb.Position.Y);
            maxY = MathF.Max(maxY, seg.Aabb.End.Y);
        }
        foreach (int rId in f.RampIds)
        {
            var r = Ramps[rId];
            if (!r.Active) continue;
            minX = MathF.Min(minX, r.Aabb.Position.X);
            maxX = MathF.Max(maxX, r.Aabb.End.X);
            minY = MathF.Min(minY, r.Aabb.Position.Y);
            maxY = MathF.Max(maxY, r.Aabb.End.Y);
        }
        f.Bounds = new Rect2(minX - margin, minY - margin, (maxX - minX) + margin * 2.0f, (maxY - minY) + margin * 2.0f);

        float clearHw = f.OuterHalfSize.X - (DefaultWallHalfThickness + DefaultTowerHalfSize + 0.5f);
        float clearHh = f.OuterHalfSize.Y - (DefaultWallHalfThickness + DefaultTowerHalfSize + 0.5f);
        if (clearHw > 1.0f && clearHh > 1.0f)
        {
            var cand = new Rect2(f.Center.X - clearHw, f.Center.Y - clearHh, clearHw * 2.0f, clearHh * 2.0f);
            bool clean = true;
            foreach (int segId in f.WallSegmentIds)
                if (WallSegments[segId].Aabb.Intersects(cand)) { clean = false; break; }
            f.InnerClearRect = clean ? cand : new Rect2();
        }
        else
        {
            f.InnerClearRect = new Rect2();
        }
        if (!_hasAllBounds)
        {
            AllFortressesBounds = f.Bounds;
            _hasAllBounds = true;
        }
        else
        {
            AllFortressesBounds = AllFortressesBounds.Merge(f.Bounds);
        }
    }

    public bool IsNearAnyFortress(Vector2 pos, float pad = 0.0f)
    {
        if (!_hasAllBounds) return false;
        if (pad <= 0.0f)
        {
            if (!AllFortressesBounds.HasPoint(pos)) return false;
            foreach (var f in Fortresses)
                if (!f.IsCamp && f.Bounds.HasPoint(pos)) return true;
            return false;
        }
        var ab = AllFortressesBounds;
        if (pos.X < ab.Position.X - pad || pos.X > ab.End.X + pad || pos.Y < ab.Position.Y - pad || pos.Y > ab.End.Y + pad)
            return false;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp) continue;
            var b = f.Bounds;
            if (pos.X >= b.Position.X - pad && pos.X <= b.End.X + pad && pos.Y >= b.Position.Y - pad && pos.Y <= b.End.Y + pad)
                return true;
        }
        return false;
    }

    public Fortress GetFortress(int id) => (uint)id < (uint)Fortresses.Count ? Fortresses[id] : null;
    public WallSegment GetWall(int id) => (uint)id < (uint)WallSegments.Count ? WallSegments[id] : null;
    public WallRamp GetRamp(int id) => (uint)id < (uint)Ramps.Count ? Ramps[id] : null;

    public Fortress CreateRectangularFortress(
        Vector2 center, float width = 42.0f, float height = 34.0f, float baseElevation = 3.0f,
        int ownerFaction = 1, StringName gateSide = null, float wallHalfThick = DefaultWallHalfThickness,
        float gateHp = DefaultHpGate, int tier = 1, StringName archetype = null, string archetypeCn = "要塞",
        Vector2I macroCell = default)
    {
        gateSide ??= new StringName("west");
        archetype ??= LogisticsDefs.ArchetypePlainsFortress;
        var f = new Fortress
        {
            Id = Fortresses.Count,
            OwnerFaction = ownerFaction,
            Center = center,
            WidthM = width,
            HeightM = height,
            BaseElevation = baseElevation,
            GateSide = gateSide,
            Tier = tier,
            Archetype = archetype,
            ArchetypeCn = archetypeCn,
            IsCamp = false,
            MacroCell = macroCell,
        };
        float hw = width * 0.5f, hh = height * 0.5f;
        f.OuterHalfSize = new Vector2(hw + wallHalfThick, hh + wallHalfThick);
        ApplyLogisticsProfile(f, false);
        if (!string.IsNullOrEmpty(archetypeCn) && archetypeCn != "要塞")
            f.DisplayName = $"{archetypeCn} Lv.{f.Tier}";
        else
        {
            var prof = LogisticsDefs.GetFortressProfile(f.Archetype, f.Tier);
            f.ArchetypeCn = prof.NameCn;
            f.DisplayName = $"{f.ArchetypeCn} Lv.{f.Tier}";
        }
        if (ownerFaction == 0) { f.Captured = true; f.BountyClaimed = true; }
        string gs = gateSide.ToString();
        f.KeepPos = gs switch
        {
            "west" => center + new Vector2(2.0f, 0.0f),
            "east" => center + new Vector2(-2.0f, 0.0f),
            "north" => center + new Vector2(0.0f, 2.0f),
            "south" => center + new Vector2(0.0f, -2.0f),
            _ => center,
        };
        f.KeepRadius = 7.0f;
        Fortresses.Add(f);

        float towerHalf = MathF.Max(DefaultTowerHalfSize, wallHalfThick + 0.8f);
        Vector2[] towerOffsets = { new(-hw, -hh), new(hw, -hh), new(hw, hh), new(-hw, hh) };
        foreach (var off in towerOffsets)
        {
            var tSeg = AddSegment(f.Id, ownerFaction, KindTower, center + off, towerHalf, towerHalf, 0.0f,
                off.Normalized(), baseElevation, DefaultTowerHeight, DefaultHpTower);
            f.WallSegmentIds.Add(tSeg.Id);
        }

        float towerInset = towerHalf - 0.25f;
        var westIds = BuildWallSide(f.Id, ownerFaction, new Vector2(center.X - hw, center.Y - hh + towerInset),
            new Vector2(center.X - hw, center.Y + hh - towerInset), Vector2.Left, baseElevation, gs == "west", wallHalfThick, gateHp);
        f.WallSegmentIds.AddRange(westIds);
        int westSegId = westIds.Count > 0 ? westIds[0] : -1;

        var eastIds = BuildWallSide(f.Id, ownerFaction, new Vector2(center.X + hw, center.Y - hh + towerInset),
            new Vector2(center.X + hw, center.Y + hh - towerInset), Vector2.Right, baseElevation, gs == "east", wallHalfThick, gateHp);
        f.WallSegmentIds.AddRange(eastIds);
        int eastSegId = eastIds.Count > 0 ? eastIds[0] : -1;

        var northIds = BuildWallSide(f.Id, ownerFaction, new Vector2(center.X - hw + towerInset, center.Y - hh),
            new Vector2(center.X + hw - towerInset, center.Y - hh), Vector2.Up, baseElevation, gs == "north", wallHalfThick, gateHp);
        f.WallSegmentIds.AddRange(northIds);
        int northSegId = northIds.Count > 0 ? northIds[0] : -1;

        var southIds = BuildWallSide(f.Id, ownerFaction, new Vector2(center.X - hw + towerInset, center.Y + hh),
            new Vector2(center.X + hw - towerInset, center.Y + hh), Vector2.Down, baseElevation, gs == "south", wallHalfThick, gateHp);
        f.WallSegmentIds.AddRange(southIds);
        int southSegId = southIds.Count > 0 ? southIds[0] : -1;

        if (gs == "west" || gs == "east")
        {
            float rampX = center.X + (gs == "west" ? -5.0f : 5.0f);
            f.RampIds.Add(AddRamp(f.Id, northSegId, new Vector2(rampX, center.Y - hh + wallHalfThick + 6.2f),
                new Vector2(rampX, center.Y - hh + wallHalfThick - 0.4f), InnerRampHalfWidth, false, baseElevation, baseElevation + DefaultWallHeight).Id);
            f.RampIds.Add(AddRamp(f.Id, southSegId, new Vector2(rampX, center.Y + hh - wallHalfThick - 6.2f),
                new Vector2(rampX, center.Y + hh - wallHalfThick + 0.4f), InnerRampHalfWidth, false, baseElevation, baseElevation + DefaultWallHeight).Id);
        }
        else
        {
            float rampY = center.Y + (gs == "north" ? -4.0f : 4.0f);
            f.RampIds.Add(AddRamp(f.Id, westSegId, new Vector2(center.X - hw + wallHalfThick + 6.2f, rampY),
                new Vector2(center.X - hw + wallHalfThick - 0.4f, rampY), InnerRampHalfWidth, false, baseElevation, baseElevation + DefaultWallHeight).Id);
            f.RampIds.Add(AddRamp(f.Id, eastSegId, new Vector2(center.X + hw - wallHalfThick - 6.2f, rampY),
                new Vector2(center.X + hw - wallHalfThick + 0.4f, rampY), InnerRampHalfWidth, false, baseElevation, baseElevation + DefaultWallHeight).Id);
        }
        RefreshFortressBounds(f);
        return f;
    }

    public Fortress CreateSupplyCamp(Vector2 center, int ownerFaction = 0)
    {
        var f = new Fortress
        {
            Id = Fortresses.Count,
            OwnerFaction = ownerFaction,
            Center = center,
            WidthM = 16.0f,
            HeightM = 16.0f,
            OuterHalfSize = new Vector2(8.0f, 8.0f),
            BaseElevation = 0.0f,
            GateSide = new StringName("east"),
            Tier = 0,
            Archetype = LogisticsDefs.ArchetypeCamp,
            ArchetypeCn = "前线大营",
            DisplayName = "前线大营",
            IsCamp = true,
            KeepPos = center,
            KeepRadius = 6.0f,
            Captured = true,
            BountyClaimed = true,
        };
        ApplyLogisticsProfile(f, true);
        f.Manpower = f.MaxManpower * 0.70f;
        Fortresses.Add(f);
        RefreshFortressBounds(f);
        return f;
    }

    private static void ApplyLogisticsProfile(Fortress f, bool isCampFlag)
    {
        var prof = LogisticsDefs.GetFortressProfile(f.Archetype, f.Tier);
        f.MaxManpower = prof.MaxManpower;
        f.ManpowerRegen = prof.ManpowerPerSec;
        f.CoinIncome = prof.CoinPerSec;
        f.HealMult = prof.HealMult;
        f.Manpower = f.MaxManpower * 0.50f;
        f.SupplyRadius = isCampFlag ? LogisticsDefs.CampSupplyRadiusM : f.OuterHalfSize.Length() + prof.SupplyPaddingM;
        if (isCampFlag)
        {
            f.MaxGrain = 460.0f;
            f.GrainStock = 320.0f;
            f.GrainProdPerSec = 0.30f;
        }
        else if (f.Tier >= 3)
        {
            f.MaxGrain = 1280.0f;
            f.GrainStock = 660.0f;
            f.GrainProdPerSec = 1.55f;
        }
        else if (f.Tier == 2)
        {
            f.MaxGrain = 860.0f;
            f.GrainStock = 460.0f;
            f.GrainProdPerSec = 1.15f;
        }
        else
        {
            f.MaxGrain = 520.0f;
            f.GrainStock = 290.0f;
            f.GrainProdPerSec = 0.78f;
        }
        f.AutoSendConvoys = true;
        f.StarvationSallyTriggered = false;
    }

    public Fortress IsPointInFriendlySupply(Vector2 pos, int faction)
    {
        Fortress bestF = null;
        float bestHeal = -1.0f;
        foreach (var f in Fortresses)
        {
            if (f.OwnerFaction != faction) continue;
            float r = f.SupplyRadius;
            if (pos.DistanceSquaredTo(f.KeepPos) <= r * r && f.HealMult > bestHeal)
            {
                bestHeal = f.HealMult;
                bestF = f;
            }
        }
        return bestF;
    }

    public Fortress GetFortressAtPoint(Vector2 pos, float extraMargin = 3.5f)
    {
        Fortress bestF = null;
        float bestDSq = float.PositiveInfinity;
        foreach (var f in Fortresses)
        {
            bool hit = false;
            float kR = f.KeepRadius + extraMargin;
            if (pos.DistanceSquaredTo(f.KeepPos) <= kR * kR) hit = true;
            else if (f.Layout != null && f.Bounds.Grow(extraMargin).HasPoint(pos))
            {
                hit = f.ContainsInterior(pos);
                if (!hit)
                {
                    foreach (int id in f.WallSegmentIds)
                        if (WallSegments[id].ContainsPoint(pos, extraMargin)) { hit = true; break; }
                }
            }
            else if (!f.IsCamp && f.Layout == null)
            {
                if (MathF.Abs(pos.X - f.Center.X) <= f.OuterHalfSize.X + extraMargin
                    && MathF.Abs(pos.Y - f.Center.Y) <= f.OuterHalfSize.Y + extraMargin)
                    hit = true;
            }
            if (hit)
            {
                float dSq = pos.DistanceSquaredTo(f.KeepPos);
                if (dSq < bestDSq) { bestDSq = dSq; bestF = f; }
            }
        }
        return bestF;
    }

    public RepairStatus GetRepairStatus(int fortressId)
    {
        var f = GetFortress(fortressId);
        if (f == null || f.IsCamp) return new RepairStatus(false, 0, 0, 0, 0.0f);
        int damagedCnt = 0, breachedCnt = 0, ladderCnt = 0;
        foreach (int segId in f.WallSegmentIds)
        {
            var seg = WallSegments[segId];
            if (seg.IsBreached) breachedCnt++;
            else if (seg.Hp < seg.MaxHp - 0.5f) damagedCnt++;
        }
        foreach (int rId in f.RampIds)
        {
            var r = Ramps[rId];
            if (r.Active && r.IsLadder) ladderCnt++;
        }
        float cost = breachedCnt * LogisticsDefs.RepairCoinPerBreachedSeg + damagedCnt * LogisticsDefs.RepairCoinPerDamagedSeg;
        return new RepairStatus(breachedCnt > 0 || damagedCnt > 0 || ladderCnt > 0, damagedCnt, breachedCnt, ladderCnt, cost);
    }

    public bool RepairFortressStructures(int fortressId)
    {
        var f = GetFortress(fortressId);
        if (f == null || f.IsCamp) return false;
        bool changed = false;
        foreach (int segId in f.WallSegmentIds)
        {
            var seg = WallSegments[segId];
            if (seg.IsBreached || seg.Hp < seg.MaxHp)
            {
                seg.IsBreached = false;
                seg.Hp = seg.MaxHp;
                changed = true;
            }
        }
        var keptRamps = new List<int>(f.RampIds.Count);
        foreach (int rId in f.RampIds)
        {
            var r = Ramps[rId];
            if (r.Active && r.IsLadder) { r.Active = false; changed = true; }
            else if (r.Active) keptRamps.Add(rId);
        }
        if (keptRamps.Count != f.RampIds.Count) { f.RampIds = keptRamps; changed = true; }
        if (changed) RefreshFortressBounds(f);
        return changed;
    }

    private List<int> BuildWallSide(int fortressId, int faction, Vector2 pStart, Vector2 pEnd,
        Vector2 outwardNormal, float baseElevation, bool hasGate, float wallHalfThick, float gateHp)
    {
        var ids = new List<int>();
        var spanVec = pEnd - pStart;
        float totalLen = spanVec.Length();
        var dir = spanVec / MathF.Max(totalLen, 0.001f);
        float ang = dir.Angle();

        if (!hasGate || totalLen <= DefaultGateWidth + 4.0f)
        {
            ids.Add(AddSegment(fortressId, faction, KindWall, 0.5f * (pStart + pEnd),
                totalLen * 0.5f, wallHalfThick, ang, outwardNormal, baseElevation, DefaultWallHeight, DefaultHpWall).Id);
            return ids;
        }
        float halfGate = DefaultGateWidth * 0.5f;
        float sideLen = (totalLen - DefaultGateWidth) * 0.5f;
        var midPt = 0.5f * (pStart + pEnd);
        ids.Add(AddSegment(fortressId, faction, KindWall, pStart + dir * (sideLen * 0.5f),
            sideLen * 0.5f, wallHalfThick, ang, outwardNormal, baseElevation, DefaultWallHeight, DefaultHpWall).Id);
        ids.Add(AddSegment(fortressId, faction, KindGate, midPt,
            halfGate, wallHalfThick, ang, outwardNormal, baseElevation, DefaultWallHeight, gateHp).Id);
        ids.Add(AddSegment(fortressId, faction, KindWall, pEnd - dir * (sideLen * 0.5f),
            sideLen * 0.5f, wallHalfThick, ang, outwardNormal, baseElevation, DefaultWallHeight, DefaultHpWall).Id);
        return ids;
    }

    private WallSegment AddSegment(int fortressId, int faction, StringName kind, Vector2 center,
        float halfLen, float halfThick, float angle, Vector2 outwardNormal, float baseH, float wallH, float maxHp)
    {
        var seg = new WallSegment
        {
            Id = WallSegments.Count,
            FortressId = fortressId,
            Faction = faction,
            Kind = kind,
            Center = center,
            HalfLength = halfLen,
            HalfThickness = halfThick,
            OutwardNormal = outwardNormal.Normalized(),
            BaseHeight = baseH,
            WallHeight = wallH,
            Hp = maxHp,
            MaxHp = maxHp,
        };
        seg.SetAngle(angle);
        WallSegments.Add(seg);
        return seg;
    }

    private WallRamp AddRamp(int fortressId, int wallSegId, Vector2 startPos, Vector2 endPos,
        float halfW, bool isLadder, float baseH, float topH)
    {
        var r = new WallRamp
        {
            Id = Ramps.Count,
            FortressId = fortressId,
            WallSegmentId = wallSegId,
            StartPos = startPos,
            EndPos = endPos,
            HalfWidth = halfW,
            IsLadder = isLadder,
            BaseHeight = baseH,
            TopHeight = topH,
        };
        r.RecomputeGeometry();
        Ramps.Add(r);
        return r;
    }

    public Fortress CreateGeneratedFortress(MacroWorldPlanner.FortressSpec spec, int faction = 1)
    {
        var layout = spec.Layout;
        var f = new Fortress
        {
            Id = Fortresses.Count,
            Layout = layout,
            Center = layout.Center,
            KeepPos = layout.CourtyardCenter,
            OwnerFaction = faction,
            BaseElevation = layout.BaseHeight,
            WidthM = layout.Bounds.Size.X,
            HeightM = layout.Bounds.Size.Y,
            OuterHalfSize = layout.Bounds.Size * 0.5f,
            GateSide = spec.GateSide,
            MacroCell = layout.CellCoord,
            Tier = spec.Tier,
            Archetype = spec.Archetype,
            ArchetypeCn = spec.ArchetypeCn,
            DisplayName = $"{spec.ArchetypeCn} Lv.{spec.Tier}",
        };
        ApplyLogisticsProfile(f, false);
        Fortresses.Add(f);

        var gates = new Dictionary<int, FortressGenerator.GateSpec>();
        foreach (var g in layout.Gates) gates[g.SegmentIndex] = g;
        var stairs = new Dictionary<int, FortressGenerator.StairSpec>();
        foreach (var s in layout.Stairs) stairs[s.SegmentIndex] = s;

        float run = 0.0f;
        var parapetName = new StringName("CLIFF_PARAPET");
        for (int i = 0; i < layout.WallSegments.Count; i++)
        {
            var edge = layout.WallSegments[i];
            float halfW = edge.Width * 0.5f;
            if (gates.TryGetValue(i, out var gateSpec))
            {
                float gap = gateSpec.Width;
                float side = (edge.Length - gap) * 0.5f;
                for (int si = 0; si < 2; si++)
                {
                    float signVal = si == 0 ? -1.0f : 1.0f;
                    var flank = AddSegment(f.Id, faction, KindWall, edge.Mid + edge.Dir * (signVal * (gap + side) * 0.5f),
                        side * 0.5f, halfW, edge.Dir.Angle(), edge.OutNormal, f.BaseElevation, DefaultWallHeight, DefaultHpWall);
                    flank.WallRunStart = run + (signVal > 0.0f ? side + gap : 0.0f);
                    flank.LadderViable = false;
                    if (signVal < 0.0f) flank.WallJointStart = edge.A;
                    else flank.WallJointEnd = edge.B;
                    f.WallSegmentIds.Add(flank.Id);
                }
                var gate = AddSegment(f.Id, faction, KindGate, edge.Mid, gap * 0.5f, halfW,
                    edge.Dir.Angle(), edge.OutNormal, f.BaseElevation, DefaultWallHeight, spec.GateHp);
                gate.GateWingWidth = MathF.Min(3.2f, side * 0.70f);
                f.WallSegmentIds.Add(gate.Id);
            }
            else
            {
                var wall = AddSegment(f.Id, faction, KindWall, edge.Mid, edge.Length * 0.5f, halfW,
                    edge.Dir.Angle(), edge.OutNormal, f.BaseElevation, DefaultWallHeight, DefaultHpWall);
                wall.LadderViable = edge.LadderViable;
                wall.IsParapet = edge.Kind == parapetName;
                wall.WallRunStart = run;
                wall.WallJointStart = edge.A;
                wall.WallJointEnd = edge.B;
                f.WallSegmentIds.Add(wall.Id);
                if (stairs.TryGetValue(i, out var step))
                {
                    var ramp = AddRamp(f.Id, wall.Id, step.GroundPoint, step.WallPoint, step.HalfWidth,
                        false, f.BaseElevation, f.BaseElevation + wall.WallHeight);
                    f.RampIds.Add(ramp.Id);
                }
            }
            run += edge.Length;
        }
        foreach (var tower in layout.Towers)
        {
            float halfW = tower.Radius * 0.707107f;
            var seg = AddSegment(f.Id, faction, KindTower, tower.Pos, halfW, halfW, 0.0f,
                (tower.Pos - f.Center).Normalized(), f.BaseElevation, DefaultWallHeight, DefaultHpTower);
            seg.IsHeavyTower = tower.IsHeavy;
            f.WallSegmentIds.Add(seg.Id);
        }
        RefreshFortressBounds(f);
        return f;
    }

    public Fortress CreateFortressFromBlueprint(FortressBlueprint bp, Vector2 center, float baseElevation, int faction = 1, Vector2I macroCell = default)
    {
        var verts = bp.vertices;
        int n = verts.Length;
        if (n < 3) return CreateRectangularFortress(center, 42.0f, 34.0f, baseElevation, faction);
        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        foreach (var v in verts)
        {
            minX = MathF.Min(minX, v.X); maxX = MathF.Max(maxX, v.X);
            minY = MathF.Min(minY, v.Y); maxY = MathF.Max(maxY, v.Y);
        }
        var f = new Fortress
        {
            Id = Fortresses.Count,
            OwnerFaction = faction,
            Center = center,
            WidthM = maxX - minX,
            HeightM = maxY - minY,
            BaseElevation = baseElevation,
            Tier = bp.tier,
            Archetype = bp.archetype,
            ArchetypeCn = bp.display_name_cn,
            DisplayName = $"{bp.display_name_cn} Lv.{bp.tier}",
            MacroCell = macroCell,
            KeepPos = center + bp.keep_offset,
            KeepRadius = bp.keep_radius,
        };
        f.OuterHalfSize = new Vector2(f.WidthM * 0.5f, f.HeightM * 0.5f);
        var prof = LogisticsDefs.GetFortressProfile(f.Archetype, f.Tier);
        f.CoinIncome = prof.CoinPerSec;
        f.MaxManpower = prof.MaxManpower;
        f.Manpower = f.MaxManpower * 0.5f;
        f.ManpowerRegen = prof.ManpowerPerSec;
        f.HealMult = prof.HealMult;
        f.SupplyRadius = MathF.Max(f.OuterHalfSize.X, f.OuterHalfSize.Y) + prof.SupplyPaddingM;
        Fortresses.Add(f);

        float ht = bp.wall_half_thickness, wh = bp.wall_height, th = bp.tower_height, gw = bp.gate_width, gHp = bp.gate_hp;
        const float towerHsize = DefaultTowerHalfSize;
        int gateEdge = Mathf.PosMod(bp.gate_edge_index, n);

        for (int i = 0; i < n; i++)
            f.WallSegmentIds.Add(AddSegment(f.Id, faction, KindTower, center + verts[i], towerHsize, towerHsize, 0.0f, verts[i].Normalized(), baseElevation, th, DefaultHpTower).Id);

        for (int i = 0; i < n; i++)
        {
            var va = center + verts[i];
            var vb = center + verts[(i + 1) % n];
            var edge = vb - va;
            float edgeLen = edge.Length();
            if (edgeLen < 2.0f) continue;
            var dir = edge / edgeLen;
            var mid = 0.5f * (va + vb);
            var candNrm = new Vector2(dir.Y, -dir.X);
            if (candNrm.Dot(mid - center) < 0.0f) candNrm = -candNrm;
            float edgeAngle = dir.Angle();
            float span = MathF.Max(2.0f, edgeLen - towerHsize * 1.4f);
            if (i == gateEdge && span > gw + 2.0f)
            {
                float sideLen = MathF.Max(1.5f, (span - gw) * 0.5f);
                float halfG = gw * 0.5f;
                f.WallSegmentIds.Add(AddSegment(f.Id, faction, KindWall, mid - dir * (halfG + sideLen * 0.5f), sideLen * 0.5f, ht, edgeAngle, candNrm, baseElevation, wh, DefaultHpWall).Id);
                f.WallSegmentIds.Add(AddSegment(f.Id, faction, KindGate, mid, halfG, ht, edgeAngle, candNrm, baseElevation, wh, gHp).Id);
                f.WallSegmentIds.Add(AddSegment(f.Id, faction, KindWall, mid + dir * (halfG + sideLen * 0.5f), sideLen * 0.5f, ht, edgeAngle, candNrm, baseElevation, wh, DefaultHpWall).Id);
            }
            else
            {
                var wSeg = AddSegment(f.Id, faction, KindWall, mid, span * 0.5f, ht, edgeAngle, candNrm, baseElevation, wh, DefaultHpWall);
                f.WallSegmentIds.Add(wSeg.Id);
                if (Array.IndexOf(bp.ramp_edge_indices, i) >= 0)
                {
                    var rampEnd = mid - candNrm * (ht - 0.5f);
                    var rampStart = mid - candNrm * (ht + 6.5f);
                    f.RampIds.Add(AddRamp(f.Id, wSeg.Id, rampStart, rampEnd, InnerRampHalfWidth, false, baseElevation, baseElevation + wh).Id);
                }
            }
        }
        RefreshFortressBounds(f);
        return f;
    }

    public float SampleEffectiveHeightAndFlags(Vector2 pos, float terrainHeight, int moverFaction = 0)
    {
        LastSampleFlags = 0;
        if (!_hasAllBounds || !AllFortressesBounds.HasPoint(pos)) return terrainHeight;
        int flags = 0;
        float bestH = terrainHeight;
        bool onIntactWall = false, onRubble = false;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp || !f.Bounds.HasPoint(pos)) continue;
            flags |= 1;
            if (!f.InnerClearRect.HasPoint(pos))
            {
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = WallSegments[segId];
                    if (!seg.ContainsPoint(pos)) continue;
                    if (seg.IsBreached) { onRubble = true; flags |= 4; }
                    else if (seg.Kind == KindGate && seg.IsGateOpen) { continue; }
                    else
                    {
                        float topH = seg.BaseHeight + seg.WallHeight;
                        if (!onIntactWall || topH > bestH) { bestH = topH; onIntactWall = true; }
                        flags |= 2;
                    }
                }
            }
            foreach (int rId in f.RampIds)
            {
                var r = Ramps[rId];
                if (r.Active && r.ContainsPoint(pos, 0.35f))
                {
                    flags |= r.IsLadder ? 16 : 8;
                    if (!onIntactWall && r.ContainsPoint(pos))
                    {
                        LastSampleFlags = flags;
                        return r.GetRampHeight(pos);
                    }
                }
            }
            if (onIntactWall) { LastSampleFlags = flags; return bestH; }
        }
        LastSampleFlags = flags;
        return onRubble ? terrainHeight + RubbleExtraHeight : terrainHeight;
    }

    public bool CanStepFromCached(float ha, int aFlags, Vector2 b, float terrainB, float maxStepH, int moverFaction = 0)
    {
        if ((aFlags & 32) != 0) return false;
        float hb = SampleEffectiveHeightAndFlags(b, terrainB, moverFaction);
        int bFlags = LastSampleFlags;
        if ((bFlags & 32) != 0) return false;
        float dh = MathF.Abs(ha - hb);
        if (dh <= maxStepH) return true;
        return dh <= 5.6f && (((aFlags & 24) != 0) || ((bFlags & 24) != 0));
    }

    public float GetEffectiveHeight(Vector2 pos, float terrainHeight)
    {
        if (Fortresses.Count == 0) return terrainHeight;
        float bestH = terrainHeight;
        bool onIntactWall = false, onRubble = false;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp || !f.Bounds.HasPoint(pos)) continue;
            if (!f.InnerClearRect.HasPoint(pos))
            {
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = WallSegments[segId];
                    if (!seg.ContainsPoint(pos)) continue;
                    if (seg.IsBreached) onRubble = true;
                    else if (seg.Kind == KindGate && seg.IsGateOpen) continue;
                    else
                    {
                        float topH = seg.BaseHeight + seg.WallHeight;
                        if (!onIntactWall || topH > bestH) { bestH = topH; onIntactWall = true; }
                    }
                }
                if (onIntactWall) return bestH;
            }
            foreach (int rId in f.RampIds)
            {
                var r = Ramps[rId];
                if (r.Active && r.ContainsPoint(pos)) return r.GetRampHeight(pos);
            }
        }
        return onRubble ? terrainHeight + RubbleExtraHeight : terrainHeight;
    }

    public bool IsFriendlyGate(Vector2 pos, int moverFaction)
    {
        if (moverFaction < 0) return false;
        bool found = false;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp || !f.Bounds.HasPoint(pos)) continue;
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = WallSegments[segId];
                if (seg.IsBreached || !seg.ContainsPoint(pos)) continue;
                if (seg.Kind != KindGate || seg.Faction != moverFaction) return false;
                found = true;
            }
        }
        return found;
    }

    public bool IsBlockedByClosedGate(Vector2 pos, int moverFaction = 0)
    {
        if (!_hasAllBounds || !AllFortressesBounds.HasPoint(pos)) return false;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp || !f.Bounds.HasPoint(pos) || f.InnerClearRect.HasPoint(pos)) continue;
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = WallSegments[segId];
                if (seg.Kind == KindGate && !seg.IsBreached && !seg.IsGateOpen && (moverFaction < 0 || seg.Faction != moverFaction) && seg.ContainsPoint(pos))
                    return true;
            }
        }
        return false;
    }

    public bool IsOnWallTop(Vector2 pos)
    {
        if (!_hasAllBounds || !AllFortressesBounds.HasPoint(pos)) return false;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp || !f.Bounds.HasPoint(pos) || f.InnerClearRect.HasPoint(pos)) continue;
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = WallSegments[segId];
                if (!seg.IsBreached && !(seg.Kind == KindGate && seg.IsGateOpen) && seg.ContainsPoint(pos)) return true;
            }
        }
        return false;
    }

    public bool IsOnRubble(Vector2 pos)
    {
        if (!_hasAllBounds || !AllFortressesBounds.HasPoint(pos)) return false;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp || !f.Bounds.HasPoint(pos) || f.InnerClearRect.HasPoint(pos)) continue;
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = WallSegments[segId];
                if (seg.IsBreached && seg.ContainsPoint(pos)) return true;
            }
        }
        return false;
    }

    public int GetRampKind(Vector2 pos, float widthMargin = 0.0f)
    {
        foreach (var f in Fortresses)
        {
            if (!f.Bounds.HasPoint(pos)) continue;
            foreach (int rId in f.RampIds)
            {
                var r = Ramps[rId];
                if (r.Active && r.ContainsPoint(pos, widthMargin)) return r.IsLadder ? 2 : 1;
            }
        }
        return 0;
    }

    public (bool OnRamp, bool IsLadder, int RampId) IsOnRampOrLadder(Vector2 pos, float widthMargin = 0.0f)
    {
        foreach (var f in Fortresses)
        {
            if (!f.Bounds.HasPoint(pos)) continue;
            foreach (int rId in f.RampIds)
            {
                var r = Ramps[rId];
                if (r.Active && r.ContainsPoint(pos, widthMargin)) return (true, r.IsLadder, r.Id);
            }
        }
        return (false, false, -1);
    }

    public bool IsOnRamp(Vector2 pos, float widthMargin = 0.0f) => GetRampKind(pos, widthMargin) != 0;

    public WallSegment GetWallAtPoint(Vector2 pos, float margin = 0.0f)
    {
        foreach (var f in Fortresses)
        {
            if (!f.Bounds.HasPoint(pos)) continue;
            foreach (int segId in f.WallSegmentIds)
                if (WallSegments[segId].ContainsPoint(pos, margin)) return WallSegments[segId];
        }
        return null;
    }

    public Vector2 GetWallBlockingNormal(Vector2 fromPos, Vector2 blockedPos, int moverFaction = 0)
    {
        WallSegment seg = null;
        foreach (var f in Fortresses)
        {
            if (f.IsCamp || (!f.Bounds.HasPoint(blockedPos) && !f.Bounds.HasPoint(fromPos))) continue;
            foreach (int segId in f.WallSegmentIds)
            {
                var s = WallSegments[segId];
                if (!s.IsBreached && s.ContainsPoint(blockedPos, 0.25f))
                {
                    if (s.Kind == KindGate && moverFaction >= 0 && s.Faction == moverFaction) continue;
                    seg = s; break;
                }
            }
            if (seg != null) break;
            foreach (int segId in f.WallSegmentIds)
            {
                var s = WallSegments[segId];
                if (!s.IsBreached && s.Kind != KindGate && s.ContainsPoint(fromPos, 0.25f)) { seg = s; break; }
            }
            if (seg != null) break;
        }
        if (seg == null)
        {
            var diff = fromPos - blockedPos;
            return diff.LengthSquared() > 0.0001f ? diff.Normalized() : Vector2.Left;
        }
        var lp = seg.ToLocal(fromPos);
        if (!seg.ContainsPoint(fromPos))
        {
            var localNrm = (MathF.Abs(lp.X) - seg.HalfLength > MathF.Abs(lp.Y) - seg.HalfThickness)
                ? new Vector2(lp.X >= 0.0f ? 1.0f : -1.0f, 0.0f)
                : new Vector2(0.0f, lp.Y >= 0.0f ? 1.0f : -1.0f);
            return localNrm.Rotated(seg.Angle).Normalized();
        }
        float dx = seg.HalfLength - MathF.Abs(lp.X);
        float dy = seg.HalfThickness - MathF.Abs(lp.Y);
        var inwardNrm = dx < dy
            ? new Vector2(lp.X >= 0.0f ? -1.0f : 1.0f, 0.0f)
            : new Vector2(0.0f, lp.Y >= 0.0f ? -1.0f : 1.0f);
        return inwardNrm.Rotated(seg.Angle).Normalized();
    }

    public WallSegment FindSiegeTargetNear(Vector2 pos, int attackerFaction, float maxDist, int preferredWallId = -1)
    {
        if (!IsNearAnyFortress(pos, maxDist)) return null;
        float maxDistSq = maxDist * maxDist;
        WallSegment bestGate = null;
        float bestGateSq = maxDistSq;
        foreach (var f in Fortresses)
        {
            var b = f.Bounds;
            if (pos.X < b.Position.X - maxDist || pos.X > b.End.X + maxDist || pos.Y < b.Position.Y - maxDist || pos.Y > b.End.Y + maxDist) continue;
            foreach (int segId in f.WallSegmentIds)
            {
                var seg = WallSegments[segId];
                if (seg.IsBreached || seg.IsGateOpen || seg.Faction == attackerFaction || seg.Kind != KindGate) continue;
                if (pos.X < seg.Aabb.Position.X - maxDist || pos.X > seg.Aabb.End.X + maxDist || pos.Y < seg.Aabb.Position.Y - maxDist || pos.Y > seg.Aabb.End.Y + maxDist) continue;
                float dSq = seg.ClosestPointOnSurface(pos).DistanceSquaredTo(pos);
                if (dSq <= bestGateSq) { bestGateSq = dSq; bestGate = seg; }
            }
        }
        if (bestGate != null) return bestGate;
        if ((uint)preferredWallId < (uint)WallSegments.Count)
        {
            var pref = WallSegments[preferredWallId];
            if (!pref.IsBreached && pref.Faction != attackerFaction && !pref.ContainsPoint(pos)
                && pref.ClosestPointOnSurface(pos).DistanceSquaredTo(pos) <= maxDistSq)
                return pref;
        }
        return null;
    }

    public int DeployLadderForSquad(BattleWorld world, int squadId)
    {
        var sq = world.GetSquad(squadId);
        if (sq == null) return -1;
        var k = world.Kernel;
        WallSegment bestSeg = null;
        var bestSoldierPos = Vector2.Zero;
        float bestDistSq = LadderDeployMaxDist * LadderDeployMaxDist;

        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0 || k.IsUnitRanged(k.UnitTypeIdArr[sid])) continue;
            var sPos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
            foreach (var seg in WallSegments)
            {
                if (seg.IsBreached || seg.Kind != KindWall || !seg.LadderViable || seg.Faction == sq.Faction) continue;
                if ((sPos - seg.Center).Dot(seg.OutwardNormal) <= 0.0f) continue;
                float dSq = seg.ClosestPointOnSurface(sPos).DistanceSquaredTo(sPos);
                if (dSq <= bestDistSq) { bestDistSq = dSq; bestSeg = seg; bestSoldierPos = sPos; }
            }
        }
        if (bestSeg == null) return -1;
        return ErectLadderOnSegment(world, bestSeg, bestSoldierPos);
    }

    public int DeployLadderNearPoint(BattleWorld world, Vector2 worldPos, int targetFaction = -1)
    {
        WallSegment bestSeg = null;
        float bestDistSq = float.PositiveInfinity;
        foreach (var seg in WallSegments)
        {
            if (seg.IsBreached || seg.Kind != KindWall || !seg.LadderViable) continue;
            if (targetFaction != -1 && seg.Faction != targetFaction) continue;
            var lp = seg.ToLocal(worldPos);
            float safeMargin = MathF.Min(2.2f, seg.HalfLength * 0.45f);
            float clampedX = Math.Clamp(lp.X, -seg.HalfLength + safeMargin, seg.HalfLength - safeMargin);
            var anchorChk = seg.ToWorld(new Vector2(clampedX, 0.0f));
            bool tooClose = false;
            foreach (var r in Ramps)
                if (r.Active && r.IsLadder && r.EndPos.DistanceTo(anchorChk) < LadderMinSpacing) { tooClose = true; break; }
            if (tooClose) continue;
            float dSq = seg.ClosestPointOnSurface(worldPos).DistanceSquaredTo(worldPos);
            if (dSq < bestDistSq) { bestDistSq = dSq; bestSeg = seg; }
        }
        if (bestSeg == null) return -1;
        return ErectLadderOnSegment(world, bestSeg, worldPos);
    }

    private int ErectLadderOnSegment(BattleWorld world, WallSegment seg, Vector2 refPos)
    {
        var lp = seg.ToLocal(refPos);
        float safeMargin = MathF.Min(2.2f, seg.HalfLength * 0.45f);
        float clampedX = Math.Clamp(lp.X, -seg.HalfLength + safeMargin, seg.HalfLength - safeMargin);
        var anchorOnWall = seg.ToWorld(new Vector2(clampedX, 0.0f));
        foreach (var r in Ramps)
            if (r.Active && r.IsLadder && r.EndPos.DistanceTo(anchorOnWall) < LadderMinSpacing) return -1;

        var outN = seg.OutwardNormal;
        var endTop = anchorOnWall + outN * (seg.HalfThickness - 0.65f);
        var startGround = anchorOnWall + outN * (seg.HalfThickness + LadderLengthOutside);
        float groundH = world.Terrain.GetHeight(startGround);
        var ladder = AddRamp(seg.FortressId, seg.Id, startGround, endTop, LadderHalfWidth, true, groundH, seg.BaseHeight + seg.WallHeight);
        if ((uint)seg.FortressId < (uint)Fortresses.Count)
        {
            var targetF = Fortresses[seg.FortressId];
            targetF.RampIds.Add(ladder.Id);
            RefreshFortressBounds(targetF);
        }
        world.MarkStructureDirty();
        return ladder.Id;
    }

    public void StepCapture(BattleWorld world, float dt)
    {
        if (Fortresses.Count == 0) return;
        var k = world.Kernel;
        foreach (var f in Fortresses)
        {
            if (f.Captured) continue;
            var ids = k.QueryRadiusIds(f.KeepPos, f.KeepRadius);
            int ownerCnt = 0, attackerCnt = 0, attackerFaction = -1;
            foreach (int sid in ids)
            {
                if (k.AliveArr[sid] == 0) continue;
                int fac = k.FactionArr[sid];
                if (fac == f.OwnerFaction) ownerCnt++;
                else { attackerCnt++; attackerFaction = fac; }
            }
            if (attackerCnt > ownerCnt)
            {
                float rate = MathF.Min(20.0f, 6.0f + 0.6f * (attackerCnt - ownerCnt));
                f.CaptureProgress = MathF.Min(100.0f, f.CaptureProgress + rate * dt);
                f.CapturingFaction = attackerFaction;
                if (f.CaptureProgress >= 100.0f)
                {
                    f.Captured = true;
                    f.OwnerFaction = attackerFaction;
                    foreach (int segId in f.WallSegmentIds) WallSegments[segId].Faction = attackerFaction;
                    world.MarkStructureDirty();
                    world.Logistics?.OnFortressCaptured(world, f, attackerFaction);
                }
            }
            else if (ownerCnt > attackerCnt && f.CaptureProgress > 0.0f)
            {
                f.CaptureProgress = MathF.Max(0.0f, f.CaptureProgress - 4.0f * dt);
                if (f.CaptureProgress <= 0.0f) f.CapturingFaction = -1;
            }
        }
    }

    public event Action<Vector2, bool> GateToggled;

    /// <summary>
    /// Opens or closes an intact gatehouse without damaging/breaching it.
    /// Opening marks structures dirty so NavGrid, Kernel, Vision, and StructureLayer immediately expose the open passage.
    /// </summary>
    public bool SetGateOpen(BattleWorld world, WallSegment seg, bool open, float holdSec = 4.0f, bool manualHold = false)
    {
        if (world == null || seg == null || seg.Kind != KindGate || seg.IsBreached) return false;
        if (open)
        {
            if (manualHold) seg.GateManualHold = true;
            seg.GateCloseAt = MathF.Max(seg.GateCloseAt, world.SimTime + holdSec);
            if (!seg.IsGateOpen)
            {
                seg.IsGateOpen = true;
                world.MarkStructureDirty();
                GateToggled?.Invoke(seg.Center, true);
                return true;
            }
            return false;
        }
        seg.GateManualHold = false;
        if (seg.IsGateOpen)
        {
            seg.IsGateOpen = false;
            seg.GateCloseAt = -1.0f;
            seg.GateNoticeSent = false;
            world.MarkStructureDirty();
            GateToggled?.Invoke(seg.Center, false);
            return true;
        }
        return false;
    }

    public bool HasIntactGate(int fortressId)
    {
        var f = GetFortress(fortressId);
        if (f == null || f.IsCamp) return false;
        foreach (int segId in f.WallSegmentIds)
        {
            var seg = WallSegments[segId];
            if (seg.Kind == KindGate && !seg.IsBreached) return true;
        }
        return false;
    }

    public bool AreFortressGatesOpen(int fortressId)
    {
        var f = GetFortress(fortressId);
        if (f == null || f.IsCamp) return false;
        foreach (int segId in f.WallSegmentIds)
        {
            var seg = WallSegments[segId];
            if (seg.Kind == KindGate && !seg.IsBreached && seg.IsGateOpen) return true;
        }
        return false;
    }

    public bool ToggleFortressGates(BattleWorld world, int fortressId)
    {
        var f = GetFortress(fortressId);
        if (world == null || f == null || f.IsCamp) return false;
        bool targetOpen = !AreFortressGatesOpen(fortressId);
        bool anyChanged = false;
        foreach (int segId in f.WallSegmentIds)
        {
            var seg = WallSegments[segId];
            if (seg.Kind != KindGate || seg.IsBreached) continue;
            if (SetGateOpen(world, seg, targetOpen, holdSec: 99999.0f, manualHold: targetOpen))
                anyChanged = true;
        }
        if (anyChanged) world.EnsureNavGridReady();
        return targetOpen;
    }

    private float _gateStepAccum;

    /// <summary>
    /// Automatically opens friendly gates when defenders march/sally across them, keeps open gates
    /// jammed while enemy attackers physically occupy the archway (<= 5.5m), and closes them once clear.
    /// </summary>
    public void StepGates(BattleWorld world, float dt)
    {
        if (world == null || WallSegments.Count == 0) return;
        _gateStepAccum += dt;
        if (_gateStepAccum < 0.25f) return;
        _gateStepAccum = 0.0f;

        float now = world.SimTime;
        var k = world.Kernel;

        foreach (var seg in WallSegments)
        {
            if (seg.Kind != KindGate) continue;
            if (seg.IsBreached)
            {
                if (seg.IsGateOpen) { seg.IsGateOpen = false; world.MarkStructureDirty(); }
                continue;
            }

            // 1. Friendly ground squads marching through or right inside the gate open / hold it open
            bool friendlyPassing = false;
            foreach (var sq in world.Squads)
            {
                if (!sq.SimActive || sq.IsDeserter || world.GetSquadAliveCount(sq.Id) <= 0) continue;
                if (sq.Faction != seg.Faction && !world.Diplomacy.IsAllied(seg.Faction, sq.Faction)) continue;
                var sqPos = world.GetSquadCentroid(sq.Id);
                float dSq = sqPos.DistanceSquaredTo(seg.Center);
                if (dSq > 16.0f * 16.0f) continue;
                if (IsOnWallTop(sqPos)) continue;

                bool hasMoveGoal = sq.HasLongGoal || sq.PathIndex < sq.PathWaypoints.Length || sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) > 2.0f;
                if (!hasMoveGoal) continue;

                var goal = sq.HasLongGoal ? sq.LongGoalPos : sq.TargetPos;
                float sideCur = (sqPos - seg.Center).Dot(seg.OutwardNormal);
                float sideGoal = (goal - seg.Center).Dot(seg.OutwardNormal);
                if (sideCur * sideGoal <= 0.0f || dSq <= 7.0f * 7.0f)
                {
                    friendlyPassing = true;
                    break;
                }
            }

            if (friendlyPassing)
            {
                SetGateOpen(world, seg, true, holdSec: 3.5f);
                continue;
            }

            // 2. If already open, hostile ground soldiers physically inside the archway jam the gate open!
            if (seg.IsGateOpen)
            {
                bool jammedByEnemy = false;
                var nearIds = k.QueryRadiusIds(seg.Center, 5.8f);
                foreach (int sid in nearIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    int fac = k.FactionArr[sid];
                    if (fac == seg.Faction || world.Diplomacy.IsAllied(seg.Faction, fac)) continue;
                    var sp = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                    if (sp.DistanceSquaredTo(seg.Center) <= 5.5f * 5.5f && !IsOnWallTop(sp))
                    {
                        jammedByEnemy = true;
                        break;
                    }
                }
                if (jammedByEnemy || seg.GateManualHold)
                {
                    seg.GateCloseAt = MathF.Max(seg.GateCloseAt, now + 1.2f);
                }
                else if (now >= seg.GateCloseAt)
                {
                    SetGateOpen(world, seg, false);
                }
            }
        }
    }

    public WallRamp GetNearestLadder(Vector2 pos, float maxDist = 65.0f)
    {
        WallRamp bestR = null;
        float bestSq = maxDist * maxDist;
        foreach (var r in Ramps)
        {
            if (!r.Active || !r.IsLadder) continue;
            float dSq = pos.DistanceSquaredTo(r.StartPos);
            if (dSq < bestSq) { bestSq = dSq; bestR = r; }
        }
        return bestR;
    }

    public bool FortressHasLadder(int fortressId)
    {
        if ((uint)fortressId >= (uint)Fortresses.Count) return false;
        foreach (int rId in Fortresses[fortressId].RampIds)
            if (Ramps[rId].Active && Ramps[rId].IsLadder) return true;
        return false;
    }

    public (bool HasStructure, StringName Kind, bool IsBreached, float Hp, float MaxHp, float WallHeight, float EffectiveHeight) SampleStructureInfo(Vector2 pos)
    {
        foreach (var seg in WallSegments)
        {
            if (seg.ContainsPoint(pos))
            {
                if (seg.Kind == KindGate && !seg.IsBreached && seg.IsGateOpen)
                    return (true, new StringName("gate_open"), false, seg.Hp, seg.MaxHp, 0.0f, seg.BaseHeight);
                return (true, seg.Kind, seg.IsBreached, seg.Hp, seg.MaxHp, seg.WallHeight,
                    seg.IsBreached ? seg.BaseHeight + RubbleExtraHeight : seg.BaseHeight + seg.WallHeight);
            }
        }
        foreach (var r in Ramps)
        {
            if (r.Active && r.ContainsPoint(pos))
                return (true, r.IsLadder ? new StringName("ladder") : new StringName("ramp"), false, 0f, 0f, r.TopHeight - r.BaseHeight, r.GetRampHeight(pos));
        }
        return (false, new StringName(), false, 0f, 0f, 0f, 0f);
    }

    /// <summary>
    /// Syncs current fortresses, wall segments, and ramps directly into SimKernel's FortressFieldCs.
    /// </summary>
    public void SyncToKernel(SimKernel kernel, int structureVersion)
    {
        int fortCnt = Fortresses.Count;
        int wallCnt = WallSegments.Count;
        int rampCnt = Ramps.Count;

        var fortFloats = new float[fortCnt * 12];
        var fortInts = new int[fortCnt * 8];
        var fortWallIds = new List<int>(wallCnt);
        var fortRampIds = new List<int>(rampCnt);

        for (int i = 0; i < fortCnt; i++)
        {
            var f = Fortresses[i];
            int wStart = fortWallIds.Count;
            fortWallIds.AddRange(f.WallSegmentIds);
            int rStart = fortRampIds.Count;
            fortRampIds.AddRange(f.RampIds);

            int hasClear = (f.InnerClearRect.Size.X > 0.0f && f.InnerClearRect.Size.Y > 0.0f) ? 1 : 0;
            int fi = i * 12;
            fortFloats[fi] = f.Center.X;
            fortFloats[fi + 1] = f.Center.Y;
            fortFloats[fi + 2] = f.OuterHalfSize.X;
            fortFloats[fi + 3] = f.OuterHalfSize.Y;
            fortFloats[fi + 4] = f.Bounds.Position.X;
            fortFloats[fi + 5] = f.Bounds.Position.Y;
            fortFloats[fi + 6] = f.Bounds.End.X;
            fortFloats[fi + 7] = f.Bounds.End.Y;
            fortFloats[fi + 8] = f.InnerClearRect.Position.X;
            fortFloats[fi + 9] = f.InnerClearRect.Position.Y;
            fortFloats[fi + 10] = f.InnerClearRect.End.X;
            fortFloats[fi + 11] = f.InnerClearRect.End.Y;

            int ii = i * 8;
            fortInts[ii] = f.Id;
            fortInts[ii + 1] = f.OwnerFaction;
            fortInts[ii + 2] = f.IsCamp ? 1 : 0;
            fortInts[ii + 3] = hasClear;
            fortInts[ii + 4] = wStart;
            fortInts[ii + 5] = f.WallSegmentIds.Count;
            fortInts[ii + 6] = rStart;
            fortInts[ii + 7] = f.RampIds.Count;
        }

        var wallFloats = new float[wallCnt * 15];
        var wallInts = new int[wallCnt * 5];
        for (int i = 0; i < wallCnt; i++)
        {
            var seg = WallSegments[i];
            var (sinP, cosP) = MathF.SinCos(seg.Angle);
            int fi = i * 15;
            wallFloats[fi] = seg.Center.X;
            wallFloats[fi + 1] = seg.Center.Y;
            wallFloats[fi + 2] = seg.HalfLength;
            wallFloats[fi + 3] = seg.HalfThickness;
            wallFloats[fi + 4] = seg.Angle;
            wallFloats[fi + 5] = cosP;
            wallFloats[fi + 6] = sinP;
            wallFloats[fi + 7] = cosP;
            wallFloats[fi + 8] = -sinP;
            wallFloats[fi + 9] = seg.BaseHeight;
            wallFloats[fi + 10] = seg.WallHeight;
            wallFloats[fi + 11] = seg.Aabb.Position.X;
            wallFloats[fi + 12] = seg.Aabb.Position.Y;
            wallFloats[fi + 13] = seg.Aabb.End.X;
            wallFloats[fi + 14] = seg.Aabb.End.Y;

            int ii = i * 5;
            wallInts[ii] = seg.Id;
            wallInts[ii + 1] = seg.FortressId;
            wallInts[ii + 2] = seg.Faction;
            wallInts[ii + 3] = seg.Kind == KindGate ? 1 : (seg.Kind == KindTower ? 2 : 0);
            wallInts[ii + 4] = (seg.IsBreached ? 1 : 0) | (seg.IsGateOpen ? 2 : 0);
        }

        var rampFloats = new float[rampCnt * 14];
        var rampInts = new int[rampCnt * 4];
        for (int i = 0; i < rampCnt; i++)
        {
            var r = Ramps[i];
            var d = r.GetDir();
            int fi = i * 14;
            rampFloats[fi] = r.StartPos.X;
            rampFloats[fi + 1] = r.StartPos.Y;
            rampFloats[fi + 2] = r.EndPos.X;
            rampFloats[fi + 3] = r.EndPos.Y;
            rampFloats[fi + 4] = d.X;
            rampFloats[fi + 5] = d.Y;
            rampFloats[fi + 6] = r.GetLength();
            rampFloats[fi + 7] = r.HalfWidth;
            rampFloats[fi + 8] = r.BaseHeight;
            rampFloats[fi + 9] = r.TopHeight;
            rampFloats[fi + 10] = r.Aabb.Position.X;
            rampFloats[fi + 11] = r.Aabb.Position.Y;
            rampFloats[fi + 12] = r.Aabb.End.X;
            rampFloats[fi + 13] = r.Aabb.End.Y;

            int ii = i * 4;
            rampInts[ii] = r.Id;
            rampInts[ii + 1] = r.FortressId;
            rampInts[ii + 2] = r.IsLadder ? 1 : 0;
            rampInts[ii + 3] = r.Active ? 1 : 0;
        }

        kernel.SyncFortresses(
            structureVersion, _hasAllBounds, AllFortressesBounds,
            fortCnt, fortFloats, fortInts,
            wallCnt, wallFloats, wallInts,
            rampCnt, rampFloats, rampInts,
            fortWallIds.ToArray(), fortRampIds.ToArray());
    }
}
