using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

// One persistent roster per SimKernel. Slot indices are for tight loops. A retained
// reference must include the generation so recycling cannot redirect an event.
public partial class SimKernel
{
    // Persistent soldier SoA buffers inside C# (grow-only, zero per-tick allocations)
    private int _soldierCount;
    private float[] _posX = Array.Empty<float>();
    private float[] _posY = Array.Empty<float>();
    private float[] _velX = Array.Empty<float>();
    private float[] _velY = Array.Empty<float>();
    private float[] _facing = Array.Empty<float>();
    private float[] _hp = Array.Empty<float>();
    private float[] _attackCd = Array.Empty<float>();
    private float[] _lastCombatTime = Array.Empty<float>();
    private float[] _lastRangedFireTime = Array.Empty<float>();
    private byte[] _visibilityTier = Array.Empty<byte>();
    private float[] _stuckTimer = Array.Empty<float>();
    private float[] _detourCd = Array.Empty<float>();
    private float[] _slotOffX = Array.Empty<float>();
    private float[] _slotOffY = Array.Empty<float>();
    private float[] _detourX = Array.Empty<float>();
    private float[] _detourY = Array.Empty<float>();
    private float[] _chargeLevel = Array.Empty<float>();
    private float[] _chargeDistAccum = Array.Empty<float>();
    private float[] _chargeImpactCd = Array.Empty<float>();
    private float[] _braceFactor = Array.Empty<float>();
    private float[] _knockbackX = Array.Empty<float>();
    private float[] _knockbackY = Array.Empty<float>();
    private float[] _routDirX = Array.Empty<float>();
    private float[] _routDirY = Array.Empty<float>();
    private byte[] _alive = Array.Empty<byte>();
    private byte[] _faction = Array.Empty<byte>();
    private byte[] _unitTypeId = Array.Empty<byte>();
    private byte[] _state = Array.Empty<byte>();
    private byte[] _moraleState = Array.Empty<byte>();
    private byte[] _rallyParked = Array.Empty<byte>();
    private byte[] _allyBypassSide = Array.Empty<byte>();
    private byte[] _hasDetour = Array.Empty<byte>();
    private int[] _squadId = Array.Empty<int>();
    private int[] _engagedId = Array.Empty<int>();
    private int[] _kills = Array.Empty<int>();

    private readonly Stack<int> _freeSlots = new();
    private long[] _handles = Array.Empty<long>();
    private uint _generation;
    public int BlueLiving { get; private set; }
    public int RedLiving { get; private set; }
    public int DeathCount { get; private set; }
    public int SoldierSlots => _soldierCount;
    public Vector3I Population => new(BlueLiving, RedLiving, DeathCount);

    private void ResetSoldiers()
    {
        // Retain the generation across map changes.
        _effects.Clear();
        _nextExpiry = double.PositiveInfinity;
        Array.Clear(_handles, 0, _soldierCount);
        _freeSlots.Clear();
        _spatialHash.Clear();
        BlueLiving = RedLiving = DeathCount = 0;
        _soldierCount = 0;
        ChangedSoldierCount = DetailCount = 0;
        Array.Clear(_edited);
        _wasPublishing = false;
        Array.Clear(_published);
        Array.Clear(_alive);
        Array.Clear(_spotted);
        Array.Clear(_visibilityTier);
    }

    private void AddLiving(byte faction, int delta)
    {
        if (faction == 0) BlueLiving += delta;
        else RedLiving += delta;
    }

    public bool IsCurrentSoldier(long handle)
    {
        int id = unchecked((int)handle);
        return handle != 0 && (uint)id < (uint)_soldierCount && _handles[id] == handle;
    }

    // The campaign RNG still supplies cooldowns in its original order.
    public long[] SpawnSoldiers(int faction, int squadIndex, int unitType, Vector2 origin,
        float facing, Vector2[] slots, float[] cooldowns, bool spotted, bool reinforcement)
    {
        if ((uint)unitType >= _unitStats.Length || (uint)faction >= Data.FactionDefs.MaxFactions || squadIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(unitType));
        int count = cooldowns.Length;
        int added = reinforcement ? count : Math.Max(0, count - _freeSlots.Count);
        EnsureSoldierCapacity(checked(_soldierCount + added));
        long[] result = new long[count];
        for (int row = 0; row < count; row++)
        {
            // Single reinforcements keep append order for the existing formation logic.
            int i = !reinforcement && _freeSlots.Count > 0 ? _freeSlots.Pop() : _soldierCount++;
            long handle = ((long)checked(++_generation) << 32) | (uint)i;
            _combatScale[i] = Vector4.One;
            result[row] = _handles[i] = handle;
            Vector2 offset = slots.Length == 0 ? Vector2.Zero : slots[row % slots.Length];
            Vector2 pos = reinforcement ? origin : origin + offset.Rotated(facing);
            _posX[i] = pos.X;
            _posY[i] = pos.Y;
            _slotOffX[i] = offset.X;
            _slotOffY[i] = offset.Y;
            _facing[i] = facing;
            _attackCd[i] = cooldowns[row];
            _hp[i] = _unitStats[unitType].MaxHp;
            _lastCombatTime[i] = -999;
            _lastRangedFireTime[i] = -999;
            _visibilityTier[i] = spotted ? (byte)3 : (byte)1;
            _faction[i] = (byte)faction;
            _unitTypeId[i] = (byte)unitType;
            _squadId[i] = squadIndex;
            _alive[i] = 1;
            _spotted[i] = spotted ? (byte)1 : (byte)0;
            _engagedId[i] = -1;
            _kills[i] = 0;
            _velX[i] = _velY[i] = _stuckTimer[i] = _detourCd[i] = _detourX[i] = _detourY[i] = 0;
            _chargeLevel[i] = _chargeDistAccum[i] = _chargeImpactCd[i] = _braceFactor[i] = 0;
            _knockbackX[i] = _knockbackY[i] = _routDirX[i] = _routDirY[i] = 0;
            _state[i] = _moraleState[i] = _rallyParked[i] = _allyBypassSide[i] = _hasDetour[i] = 0;
            _morale[i] = 100.0f;
            _stamina[i] = 100.0f;
            _sanity[i] = 100.0f;
            _routedCount[i] = 0;
            _xp[i] = 0.0f;
            _rank[i] = 0;
            _lastKills[i] = 0;
            _engagedSteadyTime[i] = 0.0f;
            _trackDistance[i] = 0.0f;
            _detourWaypoints[i] = Array.Empty<Vector2>();
            _detourIndex[i] = 0;
            _worldSquadId[i] = -1;
            _edited[i] = true;

            _visual[i] = new Visual
            {
                Clear = spotted, StartFacing = facing, MaxHp = _hp[i], Variant = (int)(GD.Hash(i) & 65535),
                Attack = -1000, Hit = -1000
            };
        }
        AddLiving((byte)faction, count);
        return result;
    }

    public void CommitProjectileDeaths(long[] handles)
    {
        foreach (long handle in handles) KillSoldier(handle);
    }

    /// <summary>
    /// Applies ranged shot state directly to C# persistent arrays without requiring a next-tick GD upload.
    /// </summary>
    public void ApplyRangedShot(int id, float facing, float simTime, float attackCd)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        _facing[id] = facing;
        _lastCombatTime[id] = simTime;
        _lastRangedFireTime[id] = simTime;
        _attackCd[id] = attackCd;
        _edited[id] = true;
    }

    public void SetAttackCooldownDirect(int id, float attackCd)
    {
        if ((uint)id >= (uint)_soldierCount) return;
        _attackCd[id] = attackCd;
        _edited[id] = true;
    }

    internal float ApplyProjectileDamageInternal(int shooterId, long shooterHandle, int victimId, float damage, float simTime,
        out float actualDamage, out bool died, out int validShooterId, out float victimMaxHp, out byte victimFaction,
        out bool shieldHit, Vector2 dir)
    {
        actualDamage = 0f;
        died = false;
        validShooterId = -1;
        victimMaxHp = 0f;
        victimFaction = 0;
        shieldHit = false;
        if ((uint)victimId >= (uint)_soldierCount) return 0f;

        victimFaction = _faction[victimId];
        victimMaxHp = _unitStats[_unitTypeId[victimId]].MaxHp;
        float facing = _facing[victimId];
        bool hasShield = _unitStats[_unitTypeId[victimId]].HasShield || _braceFactor[victimId] >= 0.60f;
        shieldHit = hasShield && (dir.X * MathF.Cos(facing) + dir.Y * MathF.Sin(facing)) < -0.26f;

        if (_alive[victimId] == 0 || damage <= 0f) return 0f;

        if ((uint)shooterId < (uint)_soldierCount && shooterHandle != 0 && _handles[shooterId] == shooterHandle)
            validShooterId = shooterId;

        actualDamage = MathF.Min(_hp[victimId], damage);
        _hp[victimId] = MathF.Max(0f, _hp[victimId] - damage);
        _lastCombatTime[victimId] = simTime;
        _edited[victimId] = true;
        if (validShooterId >= 0)
        {
            _lastCombatTime[validShooterId] = simTime;
            _edited[validShooterId] = true;
        }

        if (_hp[victimId] <= 0f)
        {
            died = true;
            _effects.Remove(_handles[victimId]);
            _alive[victimId] = 0;
            _visual[victimId].Override = false;
            _hp[victimId] = 0f;
            _velX[victimId] = 0f;
            _velY[victimId] = 0f;
            _engagedId[victimId] = -1;
            _state[victimId] = 3;
            AddLiving(victimFaction, -1);
            DeathCount++;
            if (validShooterId >= 0)
                _kills[validShooterId]++;
        }
        return _hp[victimId];
    }

    internal void InvalidateSpatialHashIds(ReadOnlySpan<int> ids)
    {
        for (int i = 0; i < ids.Length; i++)
            _spatialHash.Invalidate(ids[i]);
    }

    public bool KillSoldier(long handle)
    {
        if (!IsCurrentSoldier(handle)) return false;
        int id = unchecked((int)handle);
        if (_alive[id] == 0) return false;
        _effects.Remove(handle);
        _alive[id] = 0;
        _visual[id].Override = false;
        _spatialHash.Invalidate(id);
        _hp[id] = _velX[id] = _velY[id] = 0;
        _engagedId[id] = -1;
        _state[id] = 3;
        _edited[id] = true;
        AddLiving(_faction[id], -1);
        DeathCount++;
        return true;
    }

    // Streaming a formation out does not count as combat loss.
    public int[] RetireSoldiers(long[] handles)
    {
        foreach (long handle in handles)
        {
            if (!IsCurrentSoldier(handle)) continue;
            int id = unchecked((int)handle);
            if (_alive[id] != 0) AddLiving(_faction[id], -1);
            _alive[id] = 0;
            _visual[id].Override = false;
            _effects.Remove(handle);
            _handles[id] = 0;
            _spatialHash.Invalidate(id);
            _squadId[id] = _engagedId[id] = -1;
            _freeSlots.Push(id);
        }
        List<int> detached = null;
        // Detach combat targets before a subsequent spawn can reuse the slot.
        for (int i = 0; i < _soldierCount; i++)
        {
            int target = _engagedId[i];
            if ((uint)target < (uint)_soldierCount && _handles[target] == 0)
            {
                _engagedId[i] = -1;
                (detached ??= new()).Add(i);
            }
        }
        return detached?.ToArray() ?? Array.Empty<int>();
    }

    private void EnsureSoldierCapacity(int n)
    {
        if (_posX.Length >= n) return;
        int cap = Math.Max(n, Math.Max(64, _posX.Length * 2));
        Array.Resize(ref _visual, cap);
        Array.Resize(ref _handles, cap);
        Array.Resize(ref _posX, cap);
        Array.Resize(ref _posY, cap);
        Array.Resize(ref _velX, cap);
        Array.Resize(ref _velY, cap);
        Array.Resize(ref _facing, cap);
        Array.Resize(ref _hp, cap);
        Array.Resize(ref _attackCd, cap);
        Array.Resize(ref _lastCombatTime, cap);
        Array.Resize(ref _lastRangedFireTime, cap);
        Array.Resize(ref _visibilityTier, cap);
        Array.Resize(ref _stuckTimer, cap);
        Array.Resize(ref _detourCd, cap);
        Array.Resize(ref _slotOffX, cap);
        Array.Resize(ref _slotOffY, cap);
        Array.Resize(ref _detourX, cap);
        Array.Resize(ref _detourY, cap);
        Array.Resize(ref _chargeLevel, cap);
        Array.Resize(ref _chargeDistAccum, cap);
        Array.Resize(ref _chargeImpactCd, cap);
        Array.Resize(ref _braceFactor, cap);
        Array.Resize(ref _knockbackX, cap);
        Array.Resize(ref _knockbackY, cap);
        Array.Resize(ref _routDirX, cap);
        Array.Resize(ref _routDirY, cap);
        Array.Resize(ref _alive, cap);
        Array.Resize(ref _faction, cap);
        Array.Resize(ref _combatScale, cap);
        Array.Resize(ref _unitTypeId, cap);
        Array.Resize(ref _state, cap);
        Array.Resize(ref _moraleState, cap);
        Array.Resize(ref _rallyParked, cap);
        Array.Resize(ref _allyBypassSide, cap);
        Array.Resize(ref _hasDetour, cap);
        Array.Resize(ref _squadId, cap);
        Array.Resize(ref _engagedId, cap);
        Array.Resize(ref _kills, cap);
        Array.Resize(ref _spotted, cap);
        Array.Resize(ref _edited, cap);
        Array.Resize(ref _morale, cap);
        Array.Resize(ref _stamina, cap);
        Array.Resize(ref _sanity, cap);
        Array.Resize(ref _routedCount, cap);
        Array.Resize(ref _engagedSteadyTime, cap);
        Array.Resize(ref _trackDistance, cap);
        Array.Resize(ref _detourWaypoints, cap);
        Array.Resize(ref _detourIndex, cap);
        Array.Resize(ref _worldSquadId, cap);
        Array.Resize(ref _xp, cap);
        Array.Resize(ref _rank, cap);
        Array.Resize(ref _lastKills, cap);
    }
}
