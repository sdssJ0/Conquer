using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Dry ground tracks, embedded arrows, startled birds, and fortress chimney smoke.
/// Ported from src/render/battlefield_environment.gd.
/// </summary>
public partial class BattlefieldEnvironment : Node2D
{
    private const float Px = RenderConstants.PixelsPerMeter;
    private const float StampWaterDepth = 0.05f;
    private const int TrackPoolCapacity = 8192;
    private const float TrackCellSizeM = 2.0f;
    private const int MaxStampsPerCell = 6;
    private const int MaxTrailStampsMounted = 20; // ~32 m of hoofprint trail per rider
    private const int MaxTrailStampsFoot = 16;    // ~25 m of footprint trail per foot soldier
    private const float TailFadeSeconds = 3.0f;

    [Export] public Vector2 ArrowLifetime { get; set; } = new(16.0f, 24.0f);
    [Export(PropertyHint.Range, "0.0,1.0")] public float ArrowRemainProbability { get; set; } = 0.29f;

    public BattleVfx.RingPool Tracks { get; private set; }
    public BattleVfx.RingPool Arrows { get; private set; }
    public BattleVfx.RingPool Birds { get; private set; }
    public BattleVfx.RingPool BirdShadows { get; private set; }
    public BattleVfx.RingPool Smoke { get; private set; }

    private BattleWorld _world;
    private TerrainField _terrain;
    private float _clock = -1.0f;
    private Rect2 _cull;
    private readonly RandomNumberGenerator _rng = new();
    private readonly Dictionary<Vector2I, float> _birdReady = new();
    private readonly Dictionary<Vector2I, Vector2> _volleys = new();
    private readonly Dictionary<int, float> _smokeNext = new();
    private int _smokeVersion = -1;
    private int _fortCount = -1;
    private Rect2 _smokeArea;
    private readonly List<FortressSystem.Fortress> _smokeSites = new();
    private readonly List<Vector2I> _pruneCells = new();
    private readonly List<int> _pruneFortIds = new();

    // Distance-based per-soldier track trail & spatial density cap (prevents in-place circling spam)
    private readonly Dictionary<long, Queue<int>> _soldierTrails = new();
    private readonly Dictionary<Vector2I, int> _cellStampCounts = new();
    private readonly bool[] _slotActive = new bool[TrackPoolCapacity];
    private readonly Vector2I[] _slotCell = new Vector2I[TrackPoolCapacity];
    private readonly float[] _slotKind = new float[TrackPoolCapacity];
    private readonly float[] _slotSeed = new float[TrackPoolCapacity];
    private readonly long[] _slotOwner = new long[TrackPoolCapacity];

    private static readonly float[] StartleAngles = { 0.55f, -0.55f, 1.2f, -1.2f, 2.8f };

    public BattlefieldEnvironment()
    {
        EcoAtlas.Prepare();
        var quad = new QuadMesh();
        Tracks = AddPool("DryTrackMarks", TrackPoolCapacity, 0, ResourceLoader.Load<Shader>("res://assets/shaders/ground_track.gdshader"), quad);
        Arrows = AddPool("EmbeddedArrows", 768, 5, ResourceLoader.Load<Shader>("res://assets/shaders/ground_arrow.gdshader"), quad);
        Birds = AddPool("StartledBirds", 32, 39, EcoAtlas.Shader, quad);
        BirdShadows = AddPool("BirdShadows", 32, 4, EcoAtlas.Shader, quad);
        Smoke = AddPool("FortressSmoke", 128, 12, EcoAtlas.Shader, quad);
        EcoAtlas.ApplyTo(Birds, 1);
        EcoAtlas.ApplyTo(BirdShadows, 2);
        EcoAtlas.ApplyTo(Smoke, 3);
    }

    private BattleVfx.RingPool AddPool(string label, int count, int z, Shader shader, QuadMesh quad)
    {
        var pool = new BattleVfx.RingPool(label, count, z, shader, quad);
        AddChild(pool);
        return pool;
    }

    public void Sync(BattleWorld world, float now, Rect2 area)
    {
        if (world != _world)
        {
            if (_world != null)
            {
                _world.TrackVfxRequested -= OnTrack;
                _world.ArrowEnvironmentEvent -= OnArrow;
                _world.ImpactVfxRequested -= OnImpact;
            }
            _world = world;
            if (world != null)
            {
                world.TrackVfxRequested += OnTrack;
                world.ArrowEnvironmentEvent += OnArrow;
                world.ImpactVfxRequested += OnImpact;
            }
            ResetState();
        }
        var terrain = world?.Terrain;
        if (terrain != _terrain || now < _clock)
        {
            _terrain = terrain;
            ResetState();
        }
        _cull = area;
        if (world == null || terrain == null || now == _clock) return;

        float previous = _clock;
        _clock = now;
        ClearIfExpired(Arrows, now);
        ClearIfExpired(Birds, now);
        ClearIfExpired(BirdShadows, now);
        ClearIfExpired(Smoke, now);

        var forts = world.Fortresses.Fortresses;
        if (world.StructureVersion != _smokeVersion || forts.Count != _fortCount || !_smokeArea.Encloses(area))
        {
            _smokeVersion = world.StructureVersion;
            _fortCount = forts.Count;
            _smokeArea = area.Grow(12.0f);
            _smokeSites.Clear();
            foreach (var fort in forts)
                if (!fort.IsCamp && _smokeArea.Intersects(fort.Bounds)) _smokeSites.Add(fort);
            _pruneFortIds.Clear();
            foreach (var id in _smokeNext.Keys)
            {
                var fort = world.Fortresses.GetFortress(id);
                if (fort == null || !_smokeArea.Intersects(fort.Bounds)) _pruneFortIds.Add(id);
            }
            foreach (int id in _pruneFortIds) _smokeNext.Remove(id);
        }

        foreach (var fort in _smokeSites)
            if (now >= _smokeNext.GetValueOrDefault(fort.Id, -1.0f)) EmitSmoke(fort, now);

        if ((int)MathF.Floor(previous * 0.5f) != (int)MathF.Floor(now * 0.5f))
        {
            _pruneCells.Clear();
            foreach (var kv in _birdReady) if (kv.Value < now) _pruneCells.Add(kv.Key);
            foreach (var c in _pruneCells) _birdReady.Remove(c);

            _pruneCells.Clear();
            foreach (var kv in _volleys) if (kv.Value.X + 0.55f < now) _pruneCells.Add(kv.Key);
            foreach (var c in _pruneCells) _volleys.Remove(c);
        }
    }

    private static void ClearIfExpired(BattleVfx.RingPool pool, float now)
    {
        if (now >= pool.NewestExpiry && pool.Multimesh.VisibleInstanceCount > 0)
            pool.ClearPool();
    }

    private void ResetState()
    {
        _clock = -1.0f;
        Tracks.ClearPool(); Arrows.ClearPool(); Birds.ClearPool(); BirdShadows.ClearPool(); Smoke.ClearPool();
        _birdReady.Clear(); _volleys.Clear(); _smokeNext.Clear(); _smokeSites.Clear();
        _soldierTrails.Clear(); _cellStampCounts.Clear();
        Array.Clear(_slotActive);
        _smokeVersion = -1; _fortCount = -1;
        _rng.Seed = 214927;
    }

    private void EmitSmoke(FortressSystem.Fortress fort, float now)
    {
        var points = new List<Vector2>(2);
        if (fort.Layout == null || fort.Layout.IsEmpty)
        {
            points.Add(fort.KeepPos + new Vector2(-1.15f, -1.15f));
            if (((fort.Id * 31 + fort.OwnerFaction) & 1) == 0)
                points.Add(fort.KeepPos + new Vector2(0.90f, -0.30f));
        }
        else
        {
            foreach (var b in fort.Layout.Buildings)
            {
                if (b.HasChimney)
                {
                    points.Add(b.SmokePos);
                    if (points.Count == 2) break;
                }
            }
        }
        for (int i = 0; i < points.Count; i++)
        {
            var size = new Vector2(3.6f, 4.0f) * _rng.RandfRange(0.87f, 1.09f);
            Write(Smoke, points[i], Vector2.Right, size, new Color(0.78f, 0.74f, 0.69f, _rng.RandfRange(0.24f, 0.32f)),
                new Color(now + i * 0.75f, _rng.RandfRange(4.5f, 6.0f), 0, 0), 12.0f);
        }
        _smokeNext[fort.Id] = now + _rng.RandfRange(1.6f, 2.2f);
    }

    private void OnTrack(int sid, Vector2 direction, int kind)
    {
        if (_terrain == null || _world == null) return;
        var k = _world.Kernel;
        if ((uint)sid >= (uint)k.SoldierCount) return;
        var pos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
        if (!_cull.HasPoint(pos)) return;
        if (kind >= 2) Startle(pos, direction);
        if (kind == 3) kind = 0;

        // Spatial density cap: if this 2m x 2m patch is already saturated (e.g. army circling in place),
        // skip emitting a new stamp so we neither overdraw nor push out the soldier's existing approach trail.
        var cell = new Vector2I((int)MathF.Floor(pos.X / TrackCellSizeM), (int)MathF.Floor(pos.Y / TrackCellSizeM));
        if (_cellStampCounts.GetValueOrDefault(cell, 0) >= MaxStampsPerCell) return;

        var size = kind == 1 ? new Vector2(2.6f, 1.45f) : kind == 2 ? new Vector2(2.05f, 0.92f) : new Vector2(1.85f, 0.80f);
        var safe = DrySize(pos, direction, size, 0.65f, 0.85f);
        if (safe == Vector2.Zero) return;

        // Release old cell count if the global ring pool is about to overwrite an active slot.
        int nextSlot = Tracks.Cursor;
        if (_slotActive[nextSlot])
            DecrementCellCount(_slotCell[nextSlot]);

        float seed = _rng.Randf();
        long handle = k.HandlesArr[sid];
        // retire_time = -1.0 means persistent until pushed past the soldier's trail distance.
        int slot = Write(Tracks, pos, direction, safe, Colors.White, new Color(-1.0f, TailFadeSeconds, kind, seed), safe.Length());
        _slotActive[slot] = true;
        _slotCell[slot] = cell;
        _slotKind[slot] = kind;
        _slotSeed[slot] = seed;
        _slotOwner[slot] = handle;
        _cellStampCounts[cell] = _cellStampCounts.GetValueOrDefault(cell, 0) + 1;

        if (!_soldierTrails.TryGetValue(handle, out var trail))
        {
            trail = new Queue<int>(MaxTrailStampsMounted + 2);
            _soldierTrails[handle] = trail;
        }
        trail.Enqueue(slot);

        int maxTrail = kind == 1 ? MaxTrailStampsFoot : MaxTrailStampsMounted;
        while (trail.Count > maxTrail)
        {
            int tailSlot = trail.Dequeue();
            if (!_slotActive[tailSlot] || _slotOwner[tailSlot] != handle) continue;
            _slotActive[tailSlot] = false;
            DecrementCellCount(_slotCell[tailSlot]);
            Tracks.Multimesh.SetInstanceCustomData(tailSlot,
                new Color(_world.SimTime, TailFadeSeconds, _slotKind[tailSlot], _slotSeed[tailSlot]));
        }
    }

    private void DecrementCellCount(Vector2I cell)
    {
        if (_cellStampCounts.TryGetValue(cell, out int cnt))
        {
            if (cnt <= 1) _cellStampCounts.Remove(cell);
            else _cellStampCounts[cell] = cnt - 1;
        }
    }

    private void OnArrow(Vector2 pos, Vector2 direction, bool landed, bool shield)
    {
        if (_terrain == null || _world == null || !_cull.HasPoint(pos) || direction.IsZeroApprox()) return;
        if (!landed)
        {
            var cell = new Vector2I((int)MathF.Floor(pos.X / 16.0f), (int)MathF.Floor(pos.Y / 16.0f));
            var counter = _volleys.GetValueOrDefault(cell, new Vector2(-1000.0f, 0.0f));
            if (_world.SimTime - counter.X > 0.5f) counter = new Vector2(_world.SimTime, 0.0f);
            counter.Y += 1.0f;
            _volleys[cell] = counter;
            if (counter.Y == 6.0f) Startle(pos, direction);
            return;
        }
        float prob = MathF.Min(1.0f, ArrowRemainProbability * (shield ? 1.38f : 1.0f));
        if (_rng.Randf() >= prob) return;
        var size = new Vector2(_rng.RandfRange(1.15f, 1.45f), 0.84f);
        var safe = DrySize(pos, direction, size, 0.35f, 0.45f);
        if (safe == Vector2.Zero) return;
        var shadow = new Vector2(0.64f, 0.77f).Rotated(-direction.Angle());
        Write(Arrows, pos, direction, safe, Colors.White,
            new Color(_world.SimTime, _rng.RandfRange(ArrowLifetime.X, ArrowLifetime.Y), shadow.X, shadow.Y), safe.Length());
    }

    private Vector2 DrySize(Vector2 pos, Vector2 direction, Vector2 size, float margin, float probe)
    {
        var right = new Vector2(-direction.Y, direction.X);
        if (IsWetOrNearBank(pos, margin) || IsWetOrNearBank(pos + direction * probe, margin)
            || IsWetOrNearBank(pos - direction * probe, margin)
            || IsWetOrNearBank(pos + right * probe, margin) || IsWetOrNearBank(pos - right * probe, margin))
            return Vector2.Zero;

        float radius = _terrain.GetRiverGeometry(pos).X - 0.35f;
        if (radius < 0.45f) return Vector2.Zero;
        float limit = radius * 1.4f;
        var safe = new Vector2(MathF.Min(size.X, limit), MathF.Min(size.Y, limit));
        for (int xi = -1; xi <= 1; xi += 2)
        {
            for (int yi = -1; yi <= 1; yi += 2)
            {
                var corner = pos + direction * (xi * 0.5f * safe.X) + right * (yi * 0.5f * safe.Y);
                if (_terrain.GetWaterDepth(corner) > StampWaterDepth || _terrain.GetRiverGeometry(corner).X < 0.35f)
                    return Vector2.Zero;
            }
        }
        return safe;
    }

    private bool IsWetOrNearBank(Vector2 p, float margin) =>
        _terrain.GetWaterDepth(p) > StampWaterDepth || _terrain.GetRiverGeometry(p).X < margin;

    private void OnImpact(int attackerId, int defenderId, int flags)
    {
        if (_world == null) return;
        var k = _world.Kernel;
        if ((uint)attackerId >= (uint)k.SoldierCount || (uint)defenderId >= (uint)k.SoldierCount) return;
        var aPos = new Vector2(k.PosXArr[attackerId], k.PosYArr[attackerId]);
        var dPos = new Vector2(k.PosXArr[defenderId], k.PosYArr[defenderId]);
        var direction = (dPos - aPos).Normalized();
        if ((flags & (int)BattleWorld.MeleeImpact.Charge) != 0) OnTrack(attackerId, direction, 2);
        else if ((flags & (int)BattleWorld.MeleeImpact.Heavy) != 0) Startle(dPos, direction);
    }

    private void Startle(Vector2 pos, Vector2 direction)
    {
        if (_terrain == null || _world == null || !_cull.HasPoint(pos)) return;
        if (_world.FogOfWarEnabled && _world.VisionSystem != null
            && _world.VisionSystem.SampleClarityWorld(pos) < VisionDefs.ObscuredThreshold)
            return;
        var cell = new Vector2I((int)MathF.Floor(pos.X / 32.0f), (int)MathF.Floor(pos.Y / 32.0f));
        float now = _world.SimTime;
        if (_birdReady.GetValueOrDefault(cell, -1.0f) > now) return;

        var origin = Vector2.Inf;
        foreach (float angle in StartleAngles)
        {
            var p = pos + direction.Rotated(angle) * 5.5f;
            float rx = _terrain.GetRiverGeometry(p).X;
            if (_terrain.IsInForest(p) || _terrain.IsCliff(p) || (rx >= 1.7f && rx <= 7.5f))
            { origin = p; break; }
        }
        if (!origin.IsFinite()) return;

        _birdReady[cell] = now + _rng.RandfRange(18.0f, 25.0f);
        var escape = (origin - pos).Normalized();
        int count = _rng.RandiRange(3, 5);
        for (int i = 0; i < count; i++)
        {
            var p = origin + escape.Rotated((i & 1) == 0 ? MathF.PI * 0.70f : -MathF.PI * 0.70f) * i * 0.85f;
            var dir = escape.Rotated(_rng.RandfRange(-0.13f, 0.13f));
            var size = Vector2.One * _rng.RandfRange(1.24f, 1.60f);
            var data = new Color(now + i * 0.10f, _rng.RandfRange(5.0f, 8.0f), 0, _rng.Randf());
            Write(Birds, p, dir, size, new Color(0.82f, 0.75f, 0.65f, 1.0f), data, 63.0f);
            Write(BirdShadows, p, dir, size * 0.84f, new Color(1.0f, 1.0f, 1.0f, 0.14f), data, 63.0f);
        }
    }

    private static int Write(BattleVfx.RingPool pool, Vector2 pos, Vector2 dir, Vector2 size, Color tint, Color data, float reach) =>
        pool.Write(new Transform2D(dir.Angle(), size * Px, 0.0f, pos * Px), tint, data, reach * Px);
}
