using System;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Direct C# SoA accessors on SimKernel so C# Sim Core systems (BattleWorld, SquadSystem,
/// MoraleSystem, LogisticsSystem, VisionSystem, CombatSystem, FieldOrders, FortressSystem)
/// operate directly on native arrays with zero GD mirror objects and zero per-tick copy-back.
/// </summary>
public partial class SimKernel
{
    private float[] _morale = Array.Empty<float>();
    private float[] _stamina = Array.Empty<float>();
    private float[] _sanity = Array.Empty<float>();
    private int[] _routedCount = Array.Empty<int>();
    private float[] _engagedSteadyTime = Array.Empty<float>();
    private float[] _trackDistance = Array.Empty<float>();
    private Vector2[][] _detourWaypoints = Array.Empty<Vector2[]>();
    private int[] _detourIndex = Array.Empty<int>();
    private int[] _worldSquadId = Array.Empty<int>();
    private float[] _xp = Array.Empty<float>();
    private byte[] _rank = Array.Empty<byte>();
    private int[] _lastKills = Array.Empty<int>();

    internal TerrainFieldCs TerrainFieldInternal => _terrain;
    internal int SoldierCount => _soldierCount;
    internal void BumpViewVersion() => ViewVersion++;
    internal FortressFieldCs FortressFieldInternal => _fortresses;
    internal NavGridCs NavGridInternal => _navGrid;
    internal VisionKernelCs VisionKernelInternal => _vision;
    internal FlatSpatialHash SpatialHashInternal => _spatialHash;

    internal float[] PosXArr => _posX;
    internal float[] PosYArr => _posY;
    internal float[] VelXArr => _velX;
    internal float[] VelYArr => _velY;
    internal float[] FacingArr => _facing;
    internal float[] HpArr => _hp;
    internal float[] AttackCdArr => _attackCd;
    internal float[] LastCombatTimeArr => _lastCombatTime;
    internal float[] LastRangedFireTimeArr => _lastRangedFireTime;
    internal byte[] VisibilityTierArr => _visibilityTier;
    internal float[] StuckTimerArr => _stuckTimer;
    internal float[] DetourCdArr => _detourCd;
    internal float[] SlotOffXArr => _slotOffX;
    internal float[] SlotOffYArr => _slotOffY;
    internal float[] DetourXArr => _detourX;
    internal float[] DetourYArr => _detourY;
    internal float[] ChargeLevelArr => _chargeLevel;
    internal float[] ChargeDistAccumArr => _chargeDistAccum;
    internal float[] ChargeImpactCdArr => _chargeImpactCd;
    internal float[] BraceFactorArr => _braceFactor;
    internal float[] KnockbackXArr => _knockbackX;
    internal float[] KnockbackYArr => _knockbackY;
    internal float[] RoutDirXArr => _routDirX;
    internal float[] RoutDirYArr => _routDirY;
    internal byte[] AliveArr => _alive;
    internal byte[] FactionArr => _faction;
    internal byte[] UnitTypeIdArr => _unitTypeId;
    internal byte[] StateArr => _state;
    internal byte[] MoraleStateArr => _moraleState;
    internal byte[] RallyParkedArr => _rallyParked;
    internal byte[] AllyBypassSideArr => _allyBypassSide;
    internal byte[] HasDetourArr => _hasDetour;
    internal int[] SquadSimIndexArr => _squadId;
    internal int[] WorldSquadIdArr => _worldSquadId;
    internal int[] EngagedIdArr => _engagedId;
    internal int[] KillsArr => _kills;
    internal long[] HandlesArr => _handles;
    internal byte[] SpottedArr => _spotted;
    internal float[] MoraleArr => _morale;
    internal float[] StaminaArr => _stamina;
    internal float[] SanityArr => _sanity;
    internal int[] RoutedCountArr => _routedCount;
    internal float[] EngagedSteadyTimeArr => _engagedSteadyTime;
    internal float[] TrackDistanceArr => _trackDistance;
    internal Vector2[][] DetourWaypointsArr => _detourWaypoints;
    internal int[] DetourIndexArr => _detourIndex;
    internal float[] XpArr => _xp;
    internal byte[] RankArr => _rank;
    internal int[] LastKillsArr => _lastKills;

    internal float GetSoldierMaxHp(int id) =>
        (uint)id < (uint)_soldierCount ? _visual[id].MaxHp : 100.0f;

    // Derive the cap from the original definition every time. Appointment and
    // promotion commute, and restoring the same rank cannot stack bonuses.
    internal void RefreshSoldierMaxHp(int id)
    {
        if ((uint)id >= (uint)_soldierCount || _alive[id] == 0) return;
        float newMaxHp = GetUnitMaxHp(_unitTypeId[id]) * VeterancySystem.RankMaxHpMultipliers[_rank[id]];
        if (_visual[id].IsGeneral) newMaxHp *= GeneralSystem.GeneralMaxHpMult;
        float oldMax = _visual[id].MaxHp;
        _visual[id].MaxHp = newMaxHp;
        if (newMaxHp > oldMax)
            _hp[id] = MathF.Min(newMaxHp, _hp[id] + (newMaxHp - oldMax));
        else if (_hp[id] > newMaxHp)
            _hp[id] = newMaxHp;
        ViewVersion++;
    }

    internal void SetSoldierGeneralFlag(int id, bool isGeneral)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        _visual[id].IsGeneral = isGeneral;
        RefreshSoldierMaxHp(id);
    }

    internal float GetUnitMaxHp(int typeId) =>
        (uint)typeId < (uint)_unitStats.Length ? _unitStats[typeId].MaxHp : 100.0f;

    internal float GetUnitRadius(int typeId) =>
        (uint)typeId < (uint)_unitStats.Length ? _unitStats[typeId].Radius : 0.45f;

    internal bool IsUnitRanged(int typeId) =>
        (uint)typeId < (uint)_unitStats.Length && _unitStats[typeId].Ranged;

    internal bool IsUnitMounted(int typeId) =>
        (uint)typeId < (uint)_unitStats.Length && _unitStats[typeId].IsMounted;

    internal bool CanUnitClimbWalls(int typeId) =>
        (uint)typeId < (uint)_unitStats.Length && _unitStats[typeId].CanClimbWalls;

    internal void SetSoldierSquadDirect(int id, int worldSquadId, int squadSimIndex)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        _worldSquadId[id] = worldSquadId;
        _squadId[id] = squadSimIndex;
    }

    internal void SetSoldierSlotDirect(int id, Vector2 slot)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        _slotOffX[id] = slot.X;
        _slotOffY[id] = slot.Y;
    }

    internal void SetSoldierVisibilityDirect(int id, byte tier, bool fogEnabled)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        _visibilityTier[id] = tier;
        _spotted[id] = (_faction[id] == 0 || !fogEnabled || tier >= 2) ? (byte)1 : (byte)0;
        _visual[id].Clear = tier >= 2;
    }

    internal void SetSoldierFactionDirect(int id, byte newFaction, bool clearVisible)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        byte oldFac = _faction[id];
        if (oldFac != newFaction)
        {
            if (_alive[id] != 0)
            {
                AddLiving(oldFac, -1);
                AddLiving(newFaction, 1);
            }
            _faction[id] = newFaction;
        }
        _spotted[id] = clearVisible ? (byte)1 : _spotted[id];
        _visual[id].Clear = clearVisible || _visual[id].Clear;
        _engagedId[id] = -1;
        ViewVersion++;
    }

    internal void BeginMarchDirect(int id, bool forceMarch)
    {
        if ((uint)id >= (uint)_soldierCount || _alive[id] == 0) return;
        if (forceMarch)
        {
            _engagedId[id] = -1;
            _state[id] = 1; // MOVING
        }
        _detourWaypoints[id] = Array.Empty<Vector2>();
        _detourIndex[id] = 0;
        _hasDetour[id] = 0;
        _detourX[id] = 0f;
        _detourY[id] = 0f;
        _stuckTimer[id] = 0f;
        _detourCd[id] = 0f;
        _rallyParked[id] = 0;
        _allyBypassSide[id] = 0;
    }

    internal void MarkSoldierMeleeVfx(int id, float attackAt, float hitAt, float capSwing, bool hitShield)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        _visual[id].Attack = attackAt;
        _visual[id].Hit = hitAt;
        _visual[id].Swing = capSwing;
        _visual[id].Shield = hitShield;
    }

    internal void KillSoldierDirect(int id, int killerId, float simTime)
    {
        if ((uint)id >= (uint)_soldierCount || _alive[id] == 0) return;
        _hp[id] = 0f;
        _alive[id] = 0;
        _state[id] = 3; // DEAD
        _velX[id] = 0f;
        _velY[id] = 0f;
        _engagedId[id] = -1;
        _lastCombatTime[id] = simTime;
        AddLiving(_faction[id], -1);
        DeathCount++;
        if ((uint)killerId < (uint)_soldierCount)
        {
            _kills[killerId]++;
            _lastCombatTime[killerId] = simTime;
        }
    }
}
