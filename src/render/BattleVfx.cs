using System;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Three permanent GPU-instanced VFX batches (ground blood, river blood plumes, march dust/ripples).
/// Ported from src/render/battle_vfx.gd.
/// </summary>
public partial class BattleVfx : Node2D
{
    public const float Pxm = RenderConstants.PixelsPerMeter;
    public const float Shallow = TerrainField.ShallowWaterMin;
    public const int RiverCapacity = 480;
    public const int BleedHistory = 32;
    public const float FlowProbeInterval = 0.05f;
    public const float InkFlowSpeed = 0.22f * 16.0f;

    private static readonly Color DustValley = new("#D4CFAF");
    private static readonly Color DustSlope = new("#E3D4A6");
    private static readonly Color DustUpland = new("#D4B48C");
    private static readonly Color DustRoad = new("#DFC896");
    private static readonly Color DustMud = new("#7C6F5C");
    private static readonly Color DustSnow = new("#EDF4F8");
    private static readonly Color DustIce = new("#D4E6F0");
    private static readonly Color RippleInk = new("#EBF8F5");

    [Export(PropertyHint.Range, "0.0,1.0")] public float InfantryDustProbability { get; set; } = 0.35f;
    [Export] public float RippleSpeed { get; set; } = 0.60f;
    [Export] public float RiverBloodBaseSpeed { get; set; } = 5.2f;

    private bool _inkWaterEnabled = true;

    public partial class RingPool : MultiMeshInstance2D
    {
        public int Cursor;
        public float NewestExpiry = -1.0f;
        private Rect2 _bounds;

        public RingPool() { }

        public RingPool(string label, int capacity, int layer, Shader shader, QuadMesh quad)
        {
            Name = label;
            ZIndex = layer;
            Material = new ShaderMaterial { Shader = shader };
            Multimesh = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform2D,
                UseColors = true,
                UseCustomData = true,
                Mesh = quad,
                InstanceCount = capacity,
                VisibleInstanceCount = 0,
            };
        }

        public int Write(Transform2D xform, Color tint, Color data, float reach)
        {
            int slot = Cursor;
            Cursor = (Cursor + 1) % Multimesh.InstanceCount;
            Multimesh.SetInstanceTransform2D(slot, xform);
            Multimesh.SetInstanceColor(slot, tint);
            Multimesh.SetInstanceCustomData(slot, data);
            Cover(xform.Origin, reach);
            NewestExpiry = MathF.Max(NewestExpiry, data.R + data.G);
            Multimesh.VisibleInstanceCount = Math.Max(Multimesh.VisibleInstanceCount, slot + 1);
            return slot;
        }

        public void Cover(Vector2 centerPx, float reachPx)
        {
            var reach = Vector2.One * reachPx;
            var footprint = new Rect2(centerPx - reach, reach * 2.0f);
            if (_bounds.Encloses(footprint)) return;
            _bounds = _bounds.HasArea() ? _bounds.Merge(footprint) : footprint;
            Multimesh.CustomAabb = new Aabb(
                new Vector3(_bounds.Position.X, _bounds.Position.Y, -1.0f),
                new Vector3(_bounds.Size.X, _bounds.Size.Y, 2.0f));
        }

        public void ClearPool()
        {
            Multimesh.VisibleInstanceCount = 0;
            Cursor = 0;
            NewestExpiry = -1.0f;
            _bounds = new Rect2();
        }
    }

    public RingPool Ground { get; private set; }
    public RingPool River { get; private set; }
    public RingPool March { get; private set; }

    private BattleWorld _world;
    private TerrainField _terrain;
    private float _clock = -1.0f;
    private Rect2 _cullRect;
    private readonly RandomNumberGenerator _rng = new();

    private readonly Vector2[] _riverPos = new Vector2[RiverCapacity];
    private readonly Vector2[] _riverHeading = new Vector2[RiverCapacity];
    private readonly Vector2[] _riverAge = new Vector2[RiverCapacity];
    private readonly Vector3[] _riverShape = new Vector3[RiverCapacity];
    private readonly Vector3[] _riverVisual = new Vector3[RiverCapacity];
    private readonly Vector2[] _riverVelocity = new Vector2[RiverCapacity];
    private readonly Vector2[] _riverLimits = new Vector2[RiverCapacity];
    private readonly float[] _nextFlowProbe = new float[RiverCapacity];
    private readonly int[] _activeSlots = new int[RiverCapacity];
    private readonly int[] _slotIndex = new int[RiverCapacity];
    private int _activeCount;

    private readonly Vector2[] _recentPos = new Vector2[BleedHistory];
    private readonly Vector2[] _recentTimes = new Vector2[BleedHistory];
    private int _recentCursor;

    // Per-soldier march VFX state (previously stored on GD Soldier mirror)
    private float[] _marchDist = Array.Empty<float>();
    private float[] _marchStride = Array.Empty<float>();

    public BattleVfx()
    {
        Name = "BattleVFX";
        var quad = new QuadMesh { Size = new Vector2(2.0f, 2.0f) };
        Ground = new RingPool("GroundBloodPool", 2048, RenderConstants.ZGroundBlood,
            ResourceLoader.Load<Shader>("res://vfx/shaders/ground_blood_multiply.gdshader"), quad);
        River = new RingPool("RiverBloodPool", RiverCapacity, RenderConstants.ZRiverBlood,
            ResourceLoader.Load<Shader>("res://vfx/shaders/river_blood_plume.gdshader"), quad);
        March = new RingPool("MarchVFXPool", 1800, RenderConstants.ZMarchVfx,
            ResourceLoader.Load<Shader>("res://vfx/shaders/march_vfx_watercolor.gdshader"), quad);
        AddChild(Ground);
        AddChild(River);
        AddChild(March);
        Array.Fill(_slotIndex, -1);
    }

    public void SetInkWaterEnabled(bool enabled)
    {
        _inkWaterEnabled = enabled;
        (River.Material as ShaderMaterial)?.SetShaderParameter("ink_water_enabled", enabled);
        for (int i = 0; i < _activeCount; i++) _nextFlowProbe[_activeSlots[i]] = -1.0f;
    }

    public void Sync(BattleWorld world, float renderTime, Rect2 viewRect)
    {
        if (world != _world)
        {
            if (_world != null)
            {
                _world.MarchVfxRequested -= OnMarch;
                _world.BleedVfxRequested -= OnBleed;
            }
            _world = world;
            if (world != null)
            {
                world.MarchVfxRequested += OnMarch;
                world.BleedVfxRequested += OnBleed;
            }
            ClearAll();
        }
        var terrain = world?.Terrain;
        if (terrain != _terrain || renderTime < _clock)
        {
            _terrain = terrain;
            ClearAll();
        }
        _cullRect = viewRect;
        if (renderTime == _clock) return;
        float previousTime = MathF.Max(_clock, 0.0f);
        _clock = renderTime;
        RenderingServer.GlobalShaderParameterSet("sim_time", renderTime);
        if (March.Multimesh.VisibleInstanceCount > 0 && renderTime >= March.NewestExpiry) March.ClearPool();
        if (Ground.Multimesh.VisibleInstanceCount > 0 && renderTime >= Ground.NewestExpiry) Ground.ClearPool();
        if (_activeCount > 0) UpdateRiver(previousTime, renderTime);
    }

    private void ClearAll()
    {
        _clock = -1.0f;
        Ground.ClearPool();
        March.ClearPool();
        River.ClearPool();
        _activeCount = 0;
        Array.Fill(_slotIndex, -1);
        Array.Clear(_recentTimes);
        _recentCursor = 0;
        _marchDist = Array.Empty<float>();
        _marchStride = Array.Empty<float>();
        _rng.Seed = 306731;
    }

    private void EnsureMarchCapacity(int sid)
    {
        if (sid < _marchDist.Length) return;
        int oldLen = _marchDist.Length;
        int newLen = Math.Max(sid + 64, oldLen * 2);
        Array.Resize(ref _marchDist, newLen);
        Array.Resize(ref _marchStride, newLen);
        for (int i = oldLen; i < newLen; i++) _marchStride[i] = -1.0f;
    }

    private void OnMarch(BattleWorld world, int sid, Vector2 direction)
    {
        if (_terrain == null || world == null) return;
        var k = world.Kernel;
        if ((uint)sid >= (uint)k.SoldierCount || k.AliveArr[sid] == 0) return;
        EnsureMarchCapacity(sid);

        bool mounted = k.IsUnitMounted(k.UnitTypeIdArr[sid]);
        var pos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
        if ((_cullRect.HasArea() && !_cullRect.HasPoint(pos))
            || (world.FogOfWarEnabled && k.FactionArr[sid] != 0 && k.VisibilityTierArr[sid] < VisionDefs.Obscured))
        {
            _marchDist[sid] = 0.0f;
            return;
        }

        float depth = _terrain.GetWaterDepth(pos);
        bool frozenRiver = RiverIsIce();
        bool wet = depth > Shallow && !frozenRiver;
        bool onIce = depth > Shallow && frozenRiver;

        var sq = world.GetSquad(k.WorldSquadIdArr[sid]);
        bool stealth = sq != null && sq.IsNightRaiding;
        bool sprint = sq != null && sq.Sprint;
        bool forceMarch = sq != null && sq.ForceMarch;
        bool charge = mounted && (k.ChargeLevelArr[sid] >= 0.45f || sprint);
        bool fastFoot = !mounted && sprint;

        var interval = new Vector2(4.4f, 6.2f);
        if (wet)
        {
            interval = mounted
                ? (charge ? new Vector2(0.75f, 1.15f) : new Vector2(1.1f, 1.6f))
                : (sprint ? new Vector2(1.05f, 1.55f) : (forceMarch ? new Vector2(1.35f, 1.95f) : new Vector2(1.7f, 2.4f)));
        }
        else if (stealth)
        {
            interval = mounted ? new Vector2(4.2f, 6.0f) : new Vector2(7.5f, 10.5f);
        }
        else if (mounted)
        {
            interval = charge ? new Vector2(0.72f, 1.15f)
                : (forceMarch ? new Vector2(1.35f, 1.95f) : new Vector2(2.3f, 3.2f));
        }
        else
        {
            interval = fastFoot ? new Vector2(2.0f, 3.0f)
                : (forceMarch ? new Vector2(3.0f, 4.3f) : new Vector2(4.5f, 6.4f));
        }

        if (_marchStride[sid] < 0.0f) _marchStride[sid] = _rng.Randf();
        float stride = Mathf.Lerp(interval.X, interval.Y, _marchStride[sid]);
        _marchDist[sid] += 1.6f;
        if (_marchDist[sid] < stride) return;
        _marchDist[sid] = MathF.Max(0.0f, _marchDist[sid] - stride);
        _marchStride[sid] = _rng.Randf();

        float now = world.SimTime;
        if (wet)
        {
            var flow = _terrain.GetWaterFlow(pos);
            float drift = flow.IsZeroApprox() ? 0.0f : RippleSpeed;
            float rScale = stealth ? 0.65f : (charge || sprint ? 1.28f : (forceMarch ? 1.12f : 1.0f));
            float op = stealth ? 0.34f : (charge || sprint ? 0.72f : 0.56f);
            WriteMarch(pos, flow.Angle(), _rng.RandfRange(1.85f, 2.45f) * rScale / 1.63f, RippleInk, op,
                now, _rng.RandfRange(0.85f, 1.25f), drift, true);
            if ((charge || sprint) && _rng.Randf() < 0.45f)
            {
                var sprayPos = pos - direction * 0.45f + new Vector2(_rng.RandfRange(-0.35f, 0.35f), _rng.RandfRange(-0.35f, 0.35f));
                WriteMarch(sprayPos, (-direction).Angle(), _rng.RandfRange(0.75f, 1.15f), RippleInk, 0.48f,
                    now, _rng.RandfRange(0.50f, 0.75f), 0.75f, true);
            }
            return;
        }

        bool snowy = world.EnvClock != null && world.EnvClock.GetSeasonIndex() == (int)WorldClock.Season.Winter;
        bool rainy = !snowy && world.EnvClock != null && world.EnvClock.WeatherState == (int)WorldClock.Weather.Rain;
        bool onRoad = _terrain.RoadSpeed(pos) > 1.04f;
        bool inForest = _terrain.IsInForest(pos);

        float emitProb = mounted ? 0.92f : InfantryDustProbability;
        if (stealth) emitProb = mounted ? 0.24f : 0.11f;
        else if (fastFoot) emitProb = 0.78f;
        else if (forceMarch && !mounted) emitProb = 0.58f;
        else if (!mounted)
        {
            if (onRoad) emitProb = MathF.Min(0.60f, emitProb * 1.45f);
            else if (inForest) emitProb *= 0.65f;
        }
        if (rainy && !charge && !fastFoot) emitProb *= 0.72f;
        if (_rng.Randf() >= emitProb) return;

        float h = _terrain.GetHeight(pos);
        Color tint;
        if (onIce) tint = DustIce;
        else if (snowy) tint = DustSnow;
        else if (rainy) tint = DustMud;
        else
        {
            tint = DustValley.Lerp(DustSlope, Mathf.SmoothStep(3.6f, 8.0f, h));
            tint = tint.Lerp(DustUpland, Mathf.SmoothStep(8.0f, 14.0f, h));
            if (onRoad) tint = tint.Lerp(DustRoad, 0.52f);
            if (charge || fastFoot) tint = tint.Lerp(DustUpland, 0.38f);
        }

        int count = 1;
        if (!stealth)
        {
            if (charge && _rng.Randf() < 0.65f) count = 2;
            else if (fastFoot && _rng.Randf() < 0.42f) count = 2;
            else if (mounted && forceMarch && _rng.Randf() < 0.32f) count = 2;
        }

        for (int i = 0; i < count; i++)
        {
            float baseRad = mounted
                ? (charge ? _rng.RandfRange(1.25f, 1.98f) : (forceMarch ? _rng.RandfRange(0.98f, 1.45f) : _rng.RandfRange(0.78f, 1.15f)))
                : (fastFoot ? _rng.RandfRange(0.85f, 1.32f) : (forceMarch ? _rng.RandfRange(0.68f, 1.02f) : _rng.RandfRange(0.48f, 0.76f)));
            float baseOp = mounted
                ? (charge ? _rng.RandfRange(0.46f, 0.64f) : (forceMarch ? _rng.RandfRange(0.36f, 0.48f) : _rng.RandfRange(0.26f, 0.36f)))
                : (fastFoot ? _rng.RandfRange(0.32f, 0.46f) : (forceMarch ? _rng.RandfRange(0.24f, 0.35f) : _rng.RandfRange(0.15f, 0.23f)));
            float life = (charge || fastFoot)
                ? _rng.RandfRange(1.25f, 1.95f)
                : (forceMarch ? _rng.RandfRange(0.95f, 1.40f) : _rng.RandfRange(0.65f, 0.98f));
            float drift = charge ? _rng.RandfRange(1.05f, 2.05f)
                : (fastFoot ? _rng.RandfRange(0.82f, 1.45f) : (forceMarch ? _rng.RandfRange(0.62f, 1.05f) : 0.42f));

            if (stealth) { baseRad *= 0.58f; baseOp *= 0.45f; life *= 0.55f; drift *= 0.50f; }
            else if (rainy) { baseRad *= 0.78f; baseOp *= 0.90f; life *= 0.62f; drift *= 0.58f; }
            else if (onRoad) { baseRad *= 1.14f; baseOp = MathF.Min(0.72f, baseOp * 1.15f); life *= 1.15f; }

            var back = -direction.Rotated(_rng.RandfRange(-0.48f, 0.48f));
            var origin = pos + back * (0.20f + 0.48f * i);
            if (!frozenRiver && _terrain.GetWaterDepth(origin) > Shallow) origin = pos;
            WriteMarch(origin, back.Angle(), baseRad, tint, baseOp, now, life, drift, false);
        }
    }

    private void WriteMarch(Vector2 pos, float angle, float radius, Color tint, float opacity,
        float now, float life, float drift, bool wet)
    {
        tint.A = opacity;
        var xform = new Transform2D(angle, Vector2.One * radius * Pxm, 0.0f, pos * Pxm);
        March.Write(xform, tint, new Color(now, life, drift / radius, (wet ? 1.0f : 0.0f) + _rng.Randf() * 0.95f),
            (radius * 1.85f + MathF.Abs(drift) * MathF.Max(1.0f, life)) * Pxm);
    }

    private void OnBleed(BattleWorld world, int sid, Vector2 hitDir, bool killed)
    {
        if (_terrain == null || world == null) return;
        var k = world.Kernel;
        if ((uint)sid >= (uint)k.SoldierCount) return;
        var pos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
        if ((_cullRect.HasArea() && !_cullRect.HasPoint(pos))
            || (world.FogOfWarEnabled && k.FactionArr[sid] != 0 && k.VisibilityTierArr[sid] < VisionDefs.Obscured))
            return;

        var direction = hitDir.LengthSquared() > 0.0001f ? hitDir.Normalized() : Vector2.FromAngle(k.FacingArr[sid]);
        var hitOffset = pos + direction * _rng.RandfRange(0.30f, 0.60f);
        float now = world.SimTime;
        if (_terrain.GetWaterDepth(pos) > Shallow) BleedIntoRiver(pos, now, killed);
        else if (_terrain.GetWaterDepth(hitOffset) > Shallow) BleedIntoRiver(hitOffset, now, killed);
        else
        {
            float radius = killed ? _rng.RandfRange(1.10f, 1.75f) : _rng.RandfRange(0.65f, 1.05f);
            float life = killed ? _rng.RandfRange(18.0f, 25.0f) : _rng.RandfRange(14.0f, 19.0f);
            GroundStain(pos, direction, radius, now, life, killed ? 1.0f : 0.75f);
            if (killed)
            {
                int drops = _rng.RandiRange(1, 2);
                for (int i = 0; i < drops; i++)
                {
                    var forward = direction.Rotated(_rng.RandfRange(-0.46f, 0.46f));
                    var drop = pos + forward * (radius * (0.67f + i * 0.42f));
                    GroundStain(drop, forward, radius * _rng.RandfRange(0.23f, 0.38f), now,
                        MathF.Max(18.0f, life * _rng.RandfRange(0.90f, 1.0f)), 0.36f);
                }
            }
        }
    }

    private void GroundStain(Vector2 pos, Vector2 direction, float radius, float now, float life, float intensity)
    {
        if (_terrain.GetWaterDepth(pos) > Shallow) return;
        float clearance = _terrain.GetRiverGeometry(pos).X;
        radius = MathF.Min(radius, MathF.Max(0.0f, clearance - 0.22f) * 0.84f);
        if (radius < 0.08f) return;
        var xform = new Transform2D(direction.Angle(), Vector2.One * radius * Pxm, 0.0f, pos * Pxm);
        Ground.Write(xform, Colors.White, new Color(now, life, _rng.Randf(), intensity), radius * Pxm);
    }

    private bool RiverIsIce() => _inkWaterEnabled && _world?.EnvClock != null && _world.EnvClock.IsRiverFrozen();

    private void BleedIntoRiver(Vector2 pos, float now, bool killed)
    {
        if (RiverIsIce()) return;
        _recentPos[_recentCursor] = pos;
        _recentTimes[_recentCursor] = new Vector2(now, killed ? 1.0f : 0.55f);
        _recentCursor = (_recentCursor + 1) % BleedHistory;

        float density = 0.0f;
        for (int i = 0; i < BleedHistory; i++)
        {
            var ev = _recentTimes[i];
            float age = now - ev.X;
            if (ev.Y > 0.0f && age >= 0.0f && age <= 12.0f)
                density += ev.Y * MathF.Exp(-pos.DistanceSquaredTo(_recentPos[i]) / 200.0f) * MathF.Exp(-age / 7.5f);
        }
        float volume = Math.Clamp((density - 1.0f) / 4.5f, 0.0f, 1.0f);

        var geometry = _terrain.GetRiverGeometry(pos);
        var flow = _terrain.GetWaterFlow(pos);
        if (geometry.X > -0.64f)
        {
            const float e = 0.65f;
            float dx = _terrain.GetRiverGeometry(pos + new Vector2(e, 0)).X - _terrain.GetRiverGeometry(pos - new Vector2(e, 0)).X;
            float dy = _terrain.GetRiverGeometry(pos + new Vector2(0, e)).X - _terrain.GetRiverGeometry(pos - new Vector2(0, e)).X;
            var inward = -new Vector2(dx, dy).Normalized();
            var inset = pos + inward * Math.Clamp(geometry.X + 0.86f, 0.0f, 1.65f);
            if (_terrain.GetWaterDepth(inset) > Shallow) { pos = inset; flow = _terrain.GetWaterFlow(pos); }
        }
        if (flow.IsZeroApprox()) return;

        var heading = flow.Normalized();
        var cross = new Vector2(-heading.Y, heading.X);
        int count = Mathf.RoundToInt(Mathf.Lerp(3.0f, 6.0f, volume));
        for (int i = 0; i < count; i++)
        {
            float spread = Mathf.Lerp(0.25f, 0.95f, volume);
            var posI = pos + cross * _rng.RandfRange(-spread, spread);
            if (_terrain.GetRiverGeometry(posI).X >= -0.40f) posI = pos;
            float start = now + _rng.RandfRange(0.12f, 0.20f) * i;
            float life = Mathf.Lerp(5.2f, 10.8f, volume) * _rng.RandfRange(0.88f, 1.15f);
            float size = Mathf.Lerp(0.55f, 1.25f, volume) * _rng.RandfRange(0.87f, 1.13f);
            float opacity = Mathf.Lerp(0.24f, 0.44f, volume);
            float speed = RiverBloodBaseSpeed * _rng.RandfRange(0.90f, 1.10f);
            var hidden = new Transform2D(heading.Angle(), Vector2.Zero, 0.0f, posI * Pxm);
            float seed = _rng.Randf();
            int slot = River.Write(hidden, new Color(1, 1, 1, opacity), new Color(-1, 0, 0, seed), Pxm * 2.0f);
            _riverPos[slot] = posI;
            _riverHeading[slot] = heading;
            _riverAge[slot] = new Vector2(start, life);
            _riverShape[slot] = new Vector3(size, speed, volume);
            _riverVisual[slot] = new Vector3(seed, 0.0f, 0.0f);
            _nextFlowProbe[slot] = start;
            if (_slotIndex[slot] == -1)
            {
                _slotIndex[slot] = _activeCount;
                _activeSlots[_activeCount] = slot;
                _activeCount++;
            }
        }
    }

    private void UpdateRiver(float previousTime, float now)
    {
        if (RiverIsIce())
        {
            _activeCount = 0;
            Array.Fill(_slotIndex, -1);
            River.ClearPool();
            return;
        }
        int i = 0;
        while (i < _activeCount)
        {
            int slot = _activeSlots[i];
            var timing = _riverAge[slot];
            float age = now - timing.X;
            if (age >= timing.Y)
            {
                River.Multimesh.SetInstanceCustomData(slot, new Color(-1, 0, 0, 0));
                _activeCount--;
                int last = _activeSlots[_activeCount];
                _activeSlots[i] = last;
                _slotIndex[last] = i;
                _slotIndex[slot] = -1;
                continue;
            }
            if (age >= 0.0f)
            {
                float dt = MathF.Min(now - MathF.Max(previousTime, timing.X), 0.12f);
                AdvectRiverSlot(slot, age / timing.Y, dt, now);
            }
            i++;
        }
        if (_activeCount == 0) River.ClearPool();
    }

    private void AdvectRiverSlot(int slot, float u, float dt, float now)
    {
        var pos = _riverPos[slot];
        var shape = _riverShape[slot];
        var heading = _riverHeading[slot];
        var visual = _riverVisual[slot];
        float halfLen = shape.X * Mathf.Lerp(0.8f, Mathf.Lerp(2.25f, 3.4f, shape.Z), Mathf.SmoothStep(0.0f, 0.66f, u));
        float width = Mathf.Lerp(shape.X, Mathf.Lerp(1.15f, 2.95f, shape.Z), MathF.Sqrt(u)) * 0.5f;
        if (_inkWaterEnabled)
        {
            float ageS = u * _riverAge[slot].Y;
            halfLen = shape.X * (0.93f + 3.1f * (1.0f - MathF.Exp(-ageS * 0.56f)));
            width = MathF.Sqrt(0.30f * shape.X * shape.X + ageS * Mathf.Lerp(0.105f, 0.24f, shape.Z));
        }
        if (now >= _nextFlowProbe[slot] || dt > FlowProbeInterval)
        {
            var flow = _terrain.GetWaterFlow(pos);
            var bank = _terrain.GetRiverGeometry(pos);
            float probeDt = MathF.Max(FlowProbeInterval, dt);
            var velocity = Vector2.Zero;
            if (flow.LengthSquared() > 0.0001f)
            {
                float channelU = Math.Clamp(-bank.X / MathF.Max(1.2f, bank.Y), 0.0f, 1.0f);
                float speed = _inkWaterEnabled
                    ? InkFlowSpeed * (shape.Y / 5.2f) * Mathf.Lerp(0.65f, 1.15f, Mathf.SmoothStep(0.0f, 0.85f, channelU))
                    : shape.Y * Mathf.Lerp(0.62f, 1.22f, Mathf.SmoothStep(0.0f, 0.85f, channelU));
                var mid = pos + flow.Normalized() * (speed * probeDt * 0.5f);
                var middleFlow = _terrain.GetWaterFlow(mid);
                var tangent = !middleFlow.IsZeroApprox() ? middleFlow.Normalized() : flow.Normalized();
                velocity = tangent * speed;
                if (_inkWaterEnabled)
                {
                    float eddy = MathF.Sin(visual.X * Mathf.Tau + u * 8.5f) * Mathf.SmoothStep(0.9f, 2.8f, -bank.X);
                    velocity += tangent.Orthogonal() * (speed * 0.095f * eddy);
                }
                if (bank.X > -0.85f)
                {
                    var inward = RiverBankInward(pos);
                    velocity -= inward * MathF.Min(0.0f, velocity.Dot(inward));
                    velocity += inward * (1.4f * Mathf.SmoothStep(-0.45f, -0.15f, bank.X));
                }
                var next = pos + velocity * probeDt;
                if (_terrain.GetRiverGeometry(next).X < -0.26f && _terrain.GetWaterDepth(next) > Shallow)
                    tangent = velocity.Normalized();
                else
                    velocity = Vector2.Zero;
                heading = heading.Lerp(tangent, MathF.Min(1.0f, probeDt * 10.0f)).Normalized();
                _riverHeading[slot] = heading;
            }
            _riverVelocity[slot] = velocity;
            _riverLimits[slot] = RiverFootprintLimits(pos, heading, halfLen, 0.30f + velocity.Length() * probeDt);
            visual.Y = Math.Clamp(_terrain.GetWaterDepth(pos) / 1.65f, 0.0f, 1.0f);
            visual.Z = Mathf.SmoothStep(0.25f, 0.95f, -bank.X);
            _riverVisual[slot] = visual;
            _nextFlowProbe[slot] = now + FlowProbeInterval;
        }

        pos += _riverVelocity[slot] * dt;
        _riverPos[slot] = pos;
        var limits = _riverLimits[slot];
        halfLen = MathF.Min(halfLen, limits.X);
        width = MathF.Min(width, limits.Y);
        var xform = new Transform2D(heading.Angle(), new Vector2(halfLen, width) * Pxm, 0.0f, pos * Pxm);
        River.Multimesh.SetInstanceTransform2D(slot, xform);
        River.Multimesh.SetInstanceCustomData(slot, new Color(u, visual.Z, visual.Y, visual.X));
        River.Cover(xform.Origin, (halfLen + width) * Pxm);
    }

    private Vector2 RiverFootprintLimits(Vector2 pos, Vector2 heading, float halfLen, float guard)
    {
        var geometry = _terrain.GetRiverGeometry(pos);
        float clearance = MathF.Max(0.0f, -geometry.X - guard);
        float limit = MathF.Min(halfLen, clearance + geometry.Y * 0.27f);
        if (limit > clearance)
        {
            var reach = heading * limit * 0.70f;
            float lead = _terrain.GetRiverGeometry(pos + reach).X;
            float trail = _terrain.GetRiverGeometry(pos - reach).X;
            clearance = MathF.Min(clearance, MathF.Max(0.0f, -MathF.Max(lead, trail) - guard));
            limit = MathF.Min(limit, clearance + limit * 0.70f);
        }
        return new Vector2(limit, clearance * 0.80f);
    }

    private Vector2 RiverBankInward(Vector2 pos)
    {
        var dx = new Vector2(0.65f, 0.0f);
        var dy = new Vector2(0.0f, 0.65f);
        var grad = new Vector2(
            _terrain.GetRiverGeometry(pos + dx).X - _terrain.GetRiverGeometry(pos - dx).X,
            _terrain.GetRiverGeometry(pos + dy).X - _terrain.GetRiverGeometry(pos - dy).X);
        return -grad.Normalized();
    }
}
