using System;
using Godot;

namespace Conquerer.Sim;

public partial class SimKernel
{
    private byte[] _spotted = Array.Empty<byte>();
    // Native renderers read the simulation arrays. Pack legacy rows only for diagnostics.
    public bool PublishDebugSnapshots { get; set; }
    private bool _wasPublishing;
    private bool[] _detailChanged = Array.Empty<bool>();
    private bool[] _edited = Array.Empty<bool>();
    private int[] _changedIds = Array.Empty<int>();
    private SoldierSnapshot[] _published = Array.Empty<SoldierSnapshot>();

    // Compare exactly, including timers and state-only changes on stationary units.
    private readonly record struct SoldierSnapshot(
        float posX, float posY, float velX, float velY,
        float facing, float hp, float attackCd, float lastCombatTime,
        float stuckTimer, float detourCd, float chargeLevel, float chargeDistAccum,
        float chargeImpactCd, float braceFactor, float knockbackX, float knockbackY,
        int engagedId, int kills, byte alive, byte state,
        byte rallyParked, byte allyBypassSide);

    private SoldierSnapshot ReadSoldier(int i) => new(
        _posX[i], _posY[i], _velX[i], _velY[i],
        _facing[i], _hp[i], _attackCd[i], _lastCombatTime[i],
        _stuckTimer[i], _detourCd[i], _chargeLevel[i], _chargeDistAccum[i],
        _chargeImpactCd[i], _braceFactor[i], _knockbackX[i], _knockbackY[i],
        _engagedId[i], _kills[i], _alive[i], _state[i],
        _rallyParked[i], _allyBypassSide[i]);

    private static bool DetailsDiffer(in SoldierSnapshot a, in SoldierSnapshot b) =>
        a.hp != b.hp || a.lastCombatTime != b.lastCombatTime ||
        a.stuckTimer != b.stuckTimer || a.detourCd != b.detourCd ||
        a.chargeLevel != b.chargeLevel || a.chargeDistAccum != b.chargeDistAccum ||
        a.chargeImpactCd != b.chargeImpactCd || a.braceFactor != b.braceFactor ||
        a.knockbackX != b.knockbackX || a.knockbackY != b.knockbackY ||
        a.engagedId != b.engagedId || a.kills != b.kills || a.alive != b.alive ||
        a.state != b.state || a.rallyParked != b.rallyParked || a.allyBypassSide != b.allyBypassSide;

    public Vector2[] OutMotion { get; private set; } = Array.Empty<Vector2>();
    public int ChangedSoldierCount { get; private set; }
    public float[] OutPackedFloats { get; private set; } = Array.Empty<float>();
    public int[] OutPackedInts { get; private set; } = Array.Empty<int>();
    public byte[] OutPackedBytes { get; private set; } = Array.Empty<byte>();

    // A negative motion ID (~id) consumes the next compact detail record.
    // Keep roster order unchanged so presentation events stay deterministic.
    public int[] OutMotionIds { get; private set; } = Array.Empty<int>();
    public int DetailCount { get; private set; }
    public int SnapshotBytes => ChangedSoldierCount == 0 ? 0 :
        OutMotionIds.Length * 28 + OutPackedBytes.Length * 13;

    private static int CapacityFor(int count, int old)
    {
        if (old >= count && old <= count + Math.Max(32, count / 3)) return old;
        if (count == 0) return 0;
        return (count + Math.Min(256, count / 8) + 15) & ~15;
    }

    private void PublishSoldiers()
    {
        DetailCount = 0;
        if (ChangedSoldierCount == 0) return;
        for (int row = 0; row < ChangedSoldierCount; row++)
            if (_detailChanged[_changedIds[row]]) DetailCount++;
        int capacity = CapacityFor(ChangedSoldierCount, OutMotionIds.Length);
        if (capacity != OutMotionIds.Length)
        {
            OutMotion = new Vector2[capacity * 3];
            OutMotionIds = new int[capacity];
        }
        int details = CapacityFor(DetailCount, OutPackedBytes.Length / 4);
        if (details != OutPackedBytes.Length / 4)
        {
            OutPackedFloats = new float[details * 10];
            OutPackedInts = new int[details * 2];
            OutPackedBytes = new byte[details * 4];
        }
        int detail = 0;
        for (int row = 0; row < ChangedSoldierCount; row++)
        {
            int i = _changedIds[row];
            int offset = row * 3;
            OutMotion[offset] = new Vector2(_posX[i], _posY[i]);
            OutMotion[offset + 1] = new Vector2(_velX[i], _velY[i]);
            OutMotion[offset + 2] = new Vector2(_facing[i], _attackCd[i]);
            OutMotionIds[row] = _detailChanged[i] ? ~i : i;
            if (!_detailChanged[i]) continue;
            int ii = detail * 2, bi = detail * 4, fi = detail * 10;
            detail++;
            OutPackedBytes[bi] = _alive[i];
            OutPackedFloats[fi] = _hp[i];
            OutPackedFloats[fi + 1] = _lastCombatTime[i];
            OutPackedFloats[fi + 2] = _stuckTimer[i];
            OutPackedFloats[fi + 3] = _detourCd[i];
            OutPackedFloats[fi + 4] = _chargeLevel[i];
            OutPackedFloats[fi + 5] = _chargeDistAccum[i];
            OutPackedFloats[fi + 6] = _chargeImpactCd[i];
            OutPackedFloats[fi + 7] = _braceFactor[i];
            OutPackedFloats[fi + 8] = _knockbackX[i];
            OutPackedFloats[fi + 9] = _knockbackY[i];

            OutPackedInts[ii] = _engagedId[i];
            OutPackedInts[ii + 1] = _kills[i];
            OutPackedBytes[bi + 1] = _state[i];
            OutPackedBytes[bi + 2] = _rallyParked[i];
            OutPackedBytes[bi + 3] = _allyBypassSide[i];
        }
    }
}
