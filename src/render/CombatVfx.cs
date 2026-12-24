using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// GPU-instanced kinetic melee slashes, shield sparks, and cavalry charge bursts.
/// Ported from src/render/combat_vfx.gd.
/// </summary>
public partial class CombatVfx : Node2D
{
    private const float Pxm = RenderConstants.PixelsPerMeter;
    private const int Buckets = 1024;
    private static readonly Color ChargeInk = new("#f7f0db");
    private static readonly Color BladeInk = new(1.0f, 0.96f, 0.85f);
    private static readonly Color GoldLow = new("#de5b18");
    private static readonly Color GoldHigh = new("#ff8a1f");

    [Export(PropertyHint.Range, "0.0,1.0")] public float SlashEmitProb { get; set; } = 0.62f;
    [Export] public float SlashGridCell { get; set; } = 3.0f;
    [Export] public float SlashGridCooldown { get; set; } = 0.055f;
    [Export] public float ShieldGridCell { get; set; } = 3.0f;
    [Export] public float ShieldGridCooldown { get; set; } = 0.065f;
    [Export(PropertyHint.Range, "1,16")] public int ShieldSparkCountMin { get; set; } = 6;
    [Export(PropertyHint.Range, "1,16")] public int ShieldSparkCountMax { get; set; } = 9;
    [Export] public float ChargeCollectTime { get; set; } = 0.05f;
    [Export] public float ChargeCooldown { get; set; } = 0.65f;

    private sealed class ChargeBurst
    {
        public Vector2 CenterSum;
        public Vector2 DirectionSum;
        public int Contacts;
        public float Due;
        public float Expires;
    }

    public BattleVfx.RingPool Kinetic { get; private set; }
    private BattleWorld _world;
    private TerrainField _terrain;
    private float _clock = -1.0f;
    private Rect2 _cull;
    private readonly RandomNumberGenerator _rng = new();
    private readonly Vector4[] _slashWindows = new Vector4[Buckets];
    private readonly Vector4[] _sparkWindows = new Vector4[Buckets];
    private readonly Dictionary<int, ChargeBurst> _charges = new();
    private readonly List<int> _expiredKeys = new();

    public CombatVfx()
    {
        Name = "CombatVFX";
        var quad = new QuadMesh { Size = Vector2.One };
        Kinetic = new BattleVfx.RingPool("KineticVFXPool", 2560, RenderConstants.ZEntityBatch + 5,
            ResourceLoader.Load<Shader>("res://vfx/shaders/minimal_combat_vfx.gdshader"), quad);
        AddChild(Kinetic);
    }

    public void Sync(BattleWorld world, float now, Rect2 cull)
    {
        if (world != _world)
        {
            if (_world != null) _world.ImpactVfxRequested -= OnImpact;
            _world = world;
            if (world != null) world.ImpactVfxRequested += OnImpact;
            ResetState();
        }
        var terrain = world?.Terrain;
        if (terrain != _terrain || now < _clock)
        {
            _terrain = terrain;
            ResetState();
        }
        _cull = cull;
        if (now == _clock) return;
        _clock = now;
        if (now >= Kinetic.NewestExpiry && Kinetic.Multimesh.VisibleInstanceCount > 0)
            Kinetic.ClearPool();
        if (_charges.Count == 0) return;

        _expiredKeys.Clear();
        foreach (var kv in _charges)
        {
            var burst = kv.Value;
            if (burst.Contacts > 0 && now >= burst.Due)
            {
                EmitChargeBurst(burst);
                burst.Contacts = 0;
            }
            if (now >= burst.Expires) _expiredKeys.Add(kv.Key);
        }
        for (int i = 0; i < _expiredKeys.Count; i++) _charges.Remove(_expiredKeys[i]);
    }

    private void ResetState()
    {
        _clock = -1.0f;
        Kinetic.ClearPool();
        Array.Clear(_slashWindows);
        Array.Clear(_sparkWindows);
        _charges.Clear();
        _rng.Seed = 70319;
    }

    private void OnImpact(int attackerId, int defenderId, int flags)
    {
        if (_world == null) return;
        var k = _world.Kernel;
        if ((uint)attackerId >= (uint)k.SoldierCount || (uint)defenderId >= (uint)k.SoldierCount) return;
        var aPos = new Vector2(k.PosXArr[attackerId], k.PosYArr[attackerId]);
        var dPos = new Vector2(k.PosXArr[defenderId], k.PosYArr[defenderId]);
        var direction = (dPos - aPos).Normalized();
        if (direction.IsZeroApprox()) direction = Vector2.FromAngle(k.FacingArr[attackerId]);
        var point = (aPos + dPos) * 0.5f;
        if (_cull.HasArea() && !_cull.HasPoint(point)) return;
        if (_world.FogOfWarEnabled && k.FactionArr[attackerId] != 0 && k.FactionArr[defenderId] != 0
            && k.VisibilityTierArr[attackerId] != VisionDefs.Clear && k.VisibilityTierArr[defenderId] != VisionDefs.Clear)
            return;

        bool shield = (flags & (int)BattleWorld.MeleeImpact.Shield) != 0;
        var clash = dPos + Vector2.FromAngle(k.FacingArr[defenderId]) * 0.38f;
        if ((flags & (int)BattleWorld.MeleeImpact.Charge) != 0)
            ReportChargeContact(k.WorldSquadIdArr[attackerId], point, direction);
        else
            EmitMeleeSlash(aPos, shield ? clash : point, direction, (flags & (int)BattleWorld.MeleeImpact.Heavy) != 0, !shield);
        if (shield) EmitShieldClash(clash, direction);
    }

    public void EmitMeleeSlash(Vector2 pos, Vector2 hitPos, Vector2 direction, bool forceEmit = false, bool contactStar = true)
    {
        if (!forceEmit && (_rng.Randf() >= SlashEmitProb || !AllowCell(hitPos, _slashWindows, SlashGridCell, SlashGridCooldown)))
            return;
        float diameter = _rng.RandfRange(1.75f, 2.25f);
        Stamp(pos + direction * 0.58f, direction.Angle(), Vector2.One * diameter, BladeInk, 0.95f,
            _world.SimTime, _rng.RandfRange(0.13f, 0.16f), 0.0f, _rng.Randf() < 0.5f ? -1.0f : 1.0f);
        if (contactStar)
            Stamp(hitPos, 0.0f, Vector2.One * _rng.RandfRange(0.62f, 0.80f), new Color("#f5b841"), 0.92f,
                _world.SimTime, 0.09f, 5.0f, _rng.Randf() * Mathf.Tau);
    }

    public void EmitShieldClash(Vector2 pos, Vector2 attackDir)
    {
        if (!AllowCell(pos, _sparkWindows, ShieldGridCell, ShieldGridCooldown)) return;
        Stamp(pos, 0.0f, Vector2.One * _rng.RandfRange(1.25f, 1.55f), new Color("#f29b2e"), 0.98f,
            _world.SimTime, 0.10f, 5.0f, _rng.Randf() * Mathf.Tau);
        var normal = -attackDir;
        int sparks = _rng.RandiRange(ShieldSparkCountMin, Math.Max(ShieldSparkCountMin, ShieldSparkCountMax));
        for (int i = 0; i < sparks; i++)
        {
            float side = (i & 1) == 0 ? 1.0f : -1.0f;
            float facing = normal.Angle() + side * _rng.RandfRange(0.45f, 1.55f);
            var size = new Vector2(_rng.RandfRange(0.78f, 1.18f), _rng.RandfRange(0.24f, 0.34f));
            float travel = _rng.RandfRange(2.0f, 3.6f);
            Stamp(pos, facing, size, GoldLow.Lerp(GoldHigh, _rng.Randf()), 0.96f, _world.SimTime,
                _rng.RandfRange(0.16f, 0.24f), 2.0f, travel / size.X);
        }
    }

    public void ReportChargeContact(int squadId, Vector2 pos, Vector2 direction)
    {
        float now = _world.SimTime;
        if (!_charges.TryGetValue(squadId, out var burst))
        {
            burst = new ChargeBurst { Due = now + ChargeCollectTime, Expires = now + ChargeCollectTime + ChargeCooldown };
            _charges[squadId] = burst;
        }
        else if (now > burst.Due || burst.Contacts == 0) return;

        burst.CenterSum += pos;
        burst.DirectionSum += direction;
        burst.Contacts++;
    }

    private void EmitChargeBurst(ChargeBurst burst)
    {
        var positionM = burst.CenterSum / burst.Contacts;
        float heading = burst.DirectionSum.Angle();
        float diameter = Math.Clamp(2.1f + 0.25f * burst.Contacts, 2.2f, 4.2f);
        Stamp(positionM, heading, Vector2.One * diameter, ChargeInk, 0.78f, burst.Due, 0.20f, 1.0f, 0.0f);
        if (burst.Contacts >= 6)
            Stamp(positionM, heading, Vector2.One * diameter * 0.78f, ChargeInk, 0.51f, burst.Due + 0.028f, 0.18f, 1.0f, 0.0f);
        int debris = _rng.RandiRange(4, 6);
        for (int i = 0; i < debris; i++)
        {
            float angle = heading + _rng.RandfRange(-0.96f, 0.96f);
            Stamp(positionM + Vector2.FromAngle(angle) * 0.48f, angle, new Vector2(0.65f, 0.26f),
                ChargeInk, 0.82f, burst.Due, _rng.RandfRange(0.14f, 0.21f), 2.0f, _rng.RandfRange(0.24f, 0.42f) / 0.65f);
        }
    }

    private bool AllowCell(Vector2 pos, Vector4[] windows, float cellSize, float cooldown)
    {
        float cs = MathF.Max(0.1f, cellSize);
        int cx = (int)MathF.Floor(pos.X / cs);
        int cy = (int)MathF.Floor(pos.Y / cs);
        int index = ((cx * 73856093) ^ (cy * 19349663)) & (Buckets - 1);
        float now = _world.SimTime;
        int available = -1;
        for (int offset = 0; offset < 4; offset++)
        {
            int slot = (index + offset) & (Buckets - 1);
            var entry = windows[slot];
            if (now >= entry.Z)
            {
                if (available == -1) available = slot;
            }
            else if ((int)entry.X == cx && (int)entry.Y == cy)
            {
                if (entry.W >= 2.0f) return false;
                entry.W += 1.0f;
                windows[slot] = entry;
                return true;
            }
        }
        if (available == -1) return false;
        windows[available] = new Vector4(cx, cy, now + cooldown, 1.0f);
        return true;
    }

    private void Stamp(Vector2 pos, float angle, Vector2 diameter, Color tint, float opacity,
        float now, float life, float kind, float extra)
    {
        tint.A = opacity;
        var xform = new Transform2D(angle, diameter * Pxm, 0.0f, pos * Pxm);
        float reach = kind == 2.0f ? diameter.Length() + extra * diameter.X : diameter.Length();
        Kinetic.Write(xform, tint, new Color(now, life, kind, extra), reach * Pxm);
    }
}
