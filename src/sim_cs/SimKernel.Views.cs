using Godot;
using System;

namespace Conquerer.Sim;

public partial class SimKernel
{
    // Only temporary script edits have a pose override. The next committed
    // simulation edit clears it. Presentation timestamps survive that commit.
    internal struct UnitView
    {
        internal Vector2 Position, Slot;
        internal float Facing, Hp, Speed, Brace;
        internal int Squad, Type, Faction, Morale;
        internal bool Alive, Quiet;
    }

    internal struct Visual
    {
        internal bool Clear, Shield, Override, IsGeneral;
        internal float MaxHp, StartFacing, Turn, Attack, Hit, Swing;
        internal int Variant;
        internal UnitView Edit;
    }

    private Visual[] _visual = Array.Empty<Visual>();
    public long ViewVersion { get; private set; }

    // Invoked only for external edits. A previously archived actor must never
    // change a fresh occupant, even if both use the same array index.
    public void UpdateView(long handle, bool clear, float maxHp, Vector4 effects,
        bool pending, Vector4 pose, Vector4 slotSpeed, Vector4I identity, bool alive, bool quiet)
    {
        if (!IsCurrentSoldier(handle)) return;
        ref Visual v = ref _visual[(int)(uint)handle];
        v.Clear = clear;
        v.MaxHp = maxHp;
        v.Attack = effects.X;
        v.Hit = effects.Y;
        v.Swing = effects.Z;
        v.Shield = effects.W != 0;
        v.Override = pending;
        if (pending)
        {
            v.Edit = new UnitView
            {
                Position = new(pose.X, pose.Y), Facing = pose.Z, Hp = pose.W,
                Slot = new(slotSpeed.X, slotSpeed.Y), Speed = slotSpeed.Z, Brace = slotSpeed.W,
                Squad = identity.X, Type = identity.Y, Faction = identity.Z,
                Morale = identity.W, Alive = alive, Quiet = quiet
            };
        }
        ViewVersion++;
    }

    internal ref readonly Visual VisualAt(int id) => ref _visual[id];

    internal UnitView ReadUnitView(int id)
    {
        if (_handles[id] == 0) return default;
        if (_visual[id].Override) return _visual[id].Edit;
        if (_alive[id] == 0) return default;
        float speedSq = _velX[id] * _velX[id] + _velY[id] * _velY[id];
        return new UnitView
        {
            Position = new(_posX[id], _posY[id]), Facing = _facing[id], Brace = _braceFactor[id], Hp = _hp[id],
            Slot = new(_slotOffX[id], _slotOffY[id]), Speed = _unitStats[_unitTypeId[id]].IsMounted ? MathF.Sqrt(speedSq) : 0,
            Squad = _squadId[id], Type = _unitTypeId[id], Faction = _faction[id],
            Morale = _moraleState[id], Alive = true,
            Quiet = _state[id] == 0 && speedSq < 0.01f && _engagedId[id] < 0
        };
    }

    internal float ViewDepth(Vector2 p, int version, Callable fallback)
    {
        if (version == -1) return 0;
        if (_terrain.SyncedVersion == version && _terrain.IsResidentAt(p.X, p.Y))
            return _terrain.GetWaterDepth(p.X, p.Y);
        return fallback.Call(p).AsSingle();
    }
}
