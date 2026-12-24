using Godot;
using System;
using System.Collections.Generic;

namespace Conquerer.Render;

// Main-thread only. Godot packs each 2D transform as two padded rows,
// followed by RGBA and optionally INSTANCE_CUSTOM.
public partial class EntityBuffers : RefCounted
{
    private float[] _health = Array.Empty<float>();
    private float[] _arrows = Array.Empty<float>();

    private static void Write(float[] data, int at, Vector2 center, Vector2 size, float angle, Color color)
    {
        var (sin, cos) = angle == 0 ? (0f, 1f) : MathF.SinCos(angle);
        data[at] = cos * size.X;
        data[at + 1] = -sin * size.Y;
        data[at + 3] = center.X;
        data[at + 4] = sin * size.X;
        data[at + 5] = cos * size.Y;
        data[at + 7] = center.Y;
        data[at + 8] = color.R;
        data[at + 9] = color.G;
        data[at + 10] = color.B;
        data[at + 11] = color.A;
    }

    private readonly System.Collections.Generic.Dictionary<MultiMesh, float[]> _units = new();

#if DEBUG
    // Headless Godot has no GPU buffer readback. Only expose the submitted
    // CPU data in debug builds for checking layout and recycled instance slots.
    public float[] InspectBatch(MultiMesh mesh) => _units.TryGetValue(mesh, out var data)
        ? data : mesh.UseCustomData ? _arrows : _health;
#endif

    private readonly record struct Instance(Vector2 Position, float Facing, int Variant,
        float Ratio, Vector4 Custom, bool Resting, bool IsGeneral, bool DimmedOutOfSight, byte Rank);
    private readonly List<Instance>[] _visible = { new(), new(), new(), new() };
    public int HealthCount => _bars.Count;
    private readonly Dictionary<MultiMesh, float> _variation = new();
    private readonly List<Vector3> _bars = new();
    private readonly Dictionary<MultiMesh, Instance[]> _previous = new();
    public int SkippedResting { get; private set; }

    private static int Round(float value) => (int)MathF.Round(value, MidpointRounding.AwayFromZero);

    // Float32 INSTANCE_CUSTOM.b represents all integers through 2^24 exactly.
    // Bits 0..5: moisture (0..63), Bits 6..7: veterancy rank (0=Recruit, 1=Veteran, 2=Elite).
    // The spear batch uses bits 21..23 for lowering the pole instead of shield recoil.
    internal static int PackPose(in Sim.SimKernel.UnitView unit, in Sim.SimKernel.Visual visual, int family, int moisture, byte rank = 0)
    {
        int swing = Round((Math.Clamp(visual.Swing, -0.36f, 0.36f) + 0.36f) / 0.72f * 30);
        int bank = 15 + Round(Math.Clamp(visual.Turn * unit.Speed / 30, -1, 1) * 15);
        int equipment = visual.Shield ? 1 : 0;
        if (family == 3)
            equipment = unit.Brace >= 0.60f ? 7 : Math.Clamp((int)(unit.Brace * (7f / 0.60f)), 0, 6);
        int moist6 = Math.Clamp(moisture >> 2, 0, 63);
        int rank2 = Math.Clamp((int)rank, 0, 3);
        return moist6 | (rank2 << 6) | (Math.Min(unit.Morale, 3) << 8) | (unit.Quiet ? 1024 : 0)
            | (swing << 11) | (bank << 16) | (equipment << 21);
    }

    // One order row per squad, holding the order direction in local space,
    // issue time and sleep flag. No per-soldier Godot calls for resident terrain.
    public Vector4I Prepare(Sim.SimKernel kernel, Rect2 rect, bool fog, Vector4[] orders,
        double now, float ripple, float pixels, int terrainVersion, Callable fallback)
    {
        foreach (var list in _visible) list.Clear();
        _bars.Clear();
        SkippedResting = 0;
        bool cull = rect.HasArea();
        Vector2 min = rect.Position, max = rect.End;
        for (int id = 0; id < kernel.SoldierSlots; id++)
        {
            var unit = kernel.ReadUnitView(id);
            if (!unit.Alive) continue;
            ref readonly var visual = ref kernel.VisualAt(id);
            if (fog && unit.Faction != 0 && !visual.Clear) continue;
            Vector2 p = unit.Position;
            if (cull && (p.X < min.X || p.X > max.X || p.Y < min.Y || p.Y > max.Y)) continue;
            float ratio = Math.Clamp(unit.Hp / Math.Max(1, visual.MaxHp), 0, 1);
            if (unit.Hp < visual.MaxHp) _bars.Add(new(p.X * pixels, p.Y * pixels, ratio));
            bool resting = false;
            float orderAt = -1000;
            if ((uint)unit.Squad < (uint)orders.Length)
            {
                var order = orders[unit.Squad];
                if (now - order.Z < 0.48)
                    orderAt = order.Z + Math.Clamp(0.5f - unit.Slot.Dot(new(order.X, order.Y)) / 24, 0, 1) * ripple;
                else resting = unit.Quiet && ratio >= 1 && order.W != 0;
            }
            int moisture = Round(Math.Clamp(kernel.ViewDepth(p, terrainVersion, fallback) / 0.65f, 0, 1) * 255);
            int family = visual.IsGeneral ? 2 : kernel.SpriteFamily(unit.Type);
            byte rank = (uint)id < (uint)kernel.RankArr.Length ? kernel.RankArr[id] : (byte)0;
            int pose = PackPose(unit, visual, family, moisture, rank);
            _visible[family].Add(new(p, unit.Facing, visual.Variant | (unit.Faction << 16),
                ratio, new(visual.Attack, visual.Hit, pose, orderAt), resting, visual.IsGeneral, false, rank));
        }
        return new(_visible[0].Count, _visible[1].Count, _visible[2].Count, _visible[3].Count);
    }

    public Vector4I PrepareDirect(Sim.SimKernel kernel, Rect2 rect, bool fog, Vector4[] orders,
        double now, float ripple, float pixels, int terrainVersion, Sim.TerrainField terrain, bool commanderFogDim = false)
    {
        foreach (var list in _visible) list.Clear();
        _bars.Clear();
        SkippedResting = 0;
        bool cull = rect.HasArea();
        Vector2 min = rect.Position, max = rect.End;
        bool wet = terrain != null && !terrain.IsFlat;
        for (int id = 0; id < kernel.SoldierSlots; id++)
        {
            var unit = kernel.ReadUnitView(id);
            if (!unit.Alive) continue;
            ref readonly var visual = ref kernel.VisualAt(id);
            if (fog && unit.Faction != 0 && !visual.Clear) continue;
            Vector2 p = unit.Position;
            if (cull && (p.X < min.X || p.X > max.X || p.Y < min.Y || p.Y > max.Y)) continue;
            bool dimmedOutOfSight = fog && commanderFogDim && unit.Faction == 0
                && kernel.SampleVisionClarity(p) < Data.VisionDefs.ObscuredThreshold;
            float ratio = Math.Clamp(unit.Hp / Math.Max(1, visual.MaxHp), 0, 1);
            if (unit.Hp < visual.MaxHp && !dimmedOutOfSight) _bars.Add(new(p.X * pixels, p.Y * pixels, ratio));
            bool resting = false;
            float orderAt = -1000;
            if ((uint)unit.Squad < (uint)orders.Length)
            {
                var order = orders[unit.Squad];
                if (now - order.Z < 0.48)
                    orderAt = order.Z + Math.Clamp(0.5f - unit.Slot.Dot(new(order.X, order.Y)) / 24, 0, 1) * ripple;
                else resting = unit.Quiet && ratio >= 1 && order.W != 0 && !dimmedOutOfSight;
            }
            float depth = 0f;
            if (wet)
            {
                depth = kernel.HasGroundSample(p) ? kernel.TerrainFieldInternal.GetWaterDepth(p.X, p.Y) : terrain.GetWaterDepth(p);
            }
            int moisture = Round(Math.Clamp(depth / 0.65f, 0, 1) * 255);
            int family = visual.IsGeneral ? 2 : kernel.SpriteFamily(unit.Type);
            byte rank = (uint)id < (uint)kernel.RankArr.Length ? kernel.RankArr[id] : (byte)0;
            int pose = PackPose(unit, visual, family, moisture, rank);
            _visible[family].Add(new(p, unit.Facing, visual.Variant | (unit.Faction << 16),
                ratio, new(visual.Attack, visual.Hit, pose, orderAt), resting, visual.IsGeneral, dimmedOutOfSight, rank));
        }
        return new(_visible[0].Count, _visible[1].Count, _visible[2].Count, _visible[3].Count);
    }

    private static void EnsureBounds(MultiMesh mesh, float minX, float minY, float maxX, float maxY, bool force)
    {
        var needed = new Aabb(new Vector3(minX, minY, -1f), new Vector3(MathF.Max(1f, maxX - minX), MathF.Max(1f, maxY - minY), 2f));
        var current = mesh.CustomAabb;
        if (force || !current.HasVolume() || !current.Encloses(needed))
            mesh.CustomAabb = needed;
    }

    public void UploadUnits(int type, MultiMesh mesh, Color[] colors, float pixels, float variation)
    {
        var rows = _visible[type];
        int length = mesh.InstanceCount * 16;
        bool resized = !_units.TryGetValue(mesh, out var data) || data.Length != length;
        if (resized)
        {
            _units[mesh] = data = new float[length];
            _previous[mesh] = new Instance[mesh.InstanceCount];
        }
        var prior = _previous[mesh];
        bool changed = resized;
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            float px = row.Position.X * pixels;
            float py = row.Position.Y * pixels;
            if (px < minX) minX = px;
            if (py < minY) minY = py;
            if (px > maxX) maxX = px;
            if (py > maxY) maxY = py;
            if (row.Resting && prior[index] == row && _variation.GetValueOrDefault(mesh) == variation)
            {
                SkippedResting++;
                continue;
            }
            prior[index] = row;
            changed = true;
            Vector4 custom = row.Custom;
            int variant = row.Variant;
            int faction = (variant >> 16) & 7;
            int maxTeamIdx = Math.Max(0, colors.Length - 4);
            int team = Math.Min(faction * 2, maxTeamIdx);
            Color color = colors[team].Lerp(colors[team + 1], 0.35f + 0.65f * row.Ratio);
            int morale = ((int)custom.Z >> 8) & 3;
            if (morale == 1) color = color.Lerp(colors[^2], 0.25f);
            else if (morale >= 2) color = color.Lerp(colors[^1], 0.58f);
            float value = (variant & 255) / 255f;
            float temperature = ((variant >> 8) & 255) / 255f * 0.04f - 0.02f;
            color *= 1 + (value * 2 - 1) * variation;
            color.R *= 1 + temperature;
            color.B *= 1 - temperature;
            if (row.DimmedOutOfSight)
            {
                // Dispatched friendly troops outside Commander's live vision render as muted gray explored silhouettes
                color = color.Lerp(new Color("#7E7D77"), 0.84f) * 0.78f;
            }
            color.A = (MathF.Round((1 - row.Ratio) * 15, MidpointRounding.AwayFromZero) * 16 + (variant & 15)) / 255f;
            int at = index * 16;
            float rankScale = row.Rank >= 2 ? 1.12f : (row.Rank == 1 ? 1.06f : 1.0f);
            float scale = (0.97f + 0.06f * value) * (row.IsGeneral ? 1.28f : rankScale);
            Write(data, at, new Vector2(px, py), Vector2.One * scale, row.Facing, color);
            data[at + 12] = custom.X;
            data[at + 13] = custom.Y;
            data[at + 14] = custom.Z;
            data[at + 15] = custom.W;
        }
        _variation[mesh] = variation;
        // Set VisibleInstanceCount before Buffer and maintain CustomAabb so Godot 2D
        // never frustum-culls the MultiMeshInstance2D when zooming in on large armies.
        mesh.VisibleInstanceCount = rows.Count;
        if (changed) mesh.Buffer = data;
        if (rows.Count > 0)
        {
            float pad = pixels * 3.0f;
            EnsureBounds(mesh, minX - pad, minY - pad, maxX + pad, maxY + pad, resized);
        }
    }

    // rows = pixel x, pixel y, health fraction. layout = width, bg height, fg height, y offset.
    public void UploadHealth(MultiMesh mesh, Vector4 layout, Color[] palette)
    {
        int capacity = mesh.InstanceCount;
        if (_bars.Count * 2 > capacity || palette.Length != 4)
            throw new ArgumentException("Invalid health batch");
        bool resized = _health.Length != capacity * 12;
        if (resized) _health = new float[capacity * 12];
        int at = 0;
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        foreach (Vector3 row in _bars)
        {
            Vector2 center = new(row.X, row.Y + layout.W);
            if (center.X < minX) minX = center.X;
            if (center.Y < minY) minY = center.Y;
            if (center.X > maxX) maxX = center.X;
            if (center.Y > maxY) maxY = center.Y;
            Write(_health, at, center, new(layout.X, layout.Y), 0, palette[0]);
            float width = MathF.Max(0.5f, layout.X * row.Z);
            center.X += (width - layout.X) * 0.5f;
            Write(_health, at + 12, center, new(width, layout.Z), 0,
                palette[row.Z < 0.25f ? 1 : row.Z < 0.55f ? 2 : 3]);
            at += 24;
        }
        mesh.VisibleInstanceCount = _bars.Count * 2;
        mesh.Buffer = _health;
        if (_bars.Count > 0)
        {
            float pad = MathF.Max(layout.X, MathF.Abs(layout.W)) + 16f;
            EnsureBounds(mesh, minX - pad, minY - pad, maxX + pad, maxY + pad, resized);
        }
    }

    // Each shot stores start, target and (elapsed, duration) in world units.
    private readonly List<Vector2> _shots = new();

    public int PrepareArrows(Sim.FlightSystem flights, Rect2 cull, int limit, Callable clarity, double threshold)
    {
        _shots.Clear();
        bool clip = cull.HasArea();
        var active = flights.Active;
        int count = active.Count;
        for (int i = 0; i < count && _shots.Count < limit * 3; i++)
        {
            var p = active[i];
            if (!p.active || (clip && !cull.HasPoint(p.pos))) continue;
            if (p.faction != 0 && threshold > 0 && clarity.Call(p.pos).AsDouble() < threshold &&
                clarity.Call(p.start_pos).AsDouble() < threshold) continue;
            _shots.Add(p.start_pos);
            _shots.Add(p.target_pos);
            _shots.Add(new((float)p.elapsed, (float)p.flight_time));
        }
        return _shots.Count / 3;
    }

    public int PrepareArrowsDirect(Sim.FlightSystem flights, Rect2 cull, int limit, Sim.VisionSystem vision, double threshold)
    {
        _shots.Clear();
        bool clip = cull.HasArea();
        var active = flights.Active;
        int count = active.Count;
        for (int i = 0; i < count && _shots.Count < limit * 3; i++)
        {
            var p = active[i];
            if (!p.active || (clip && !cull.HasPoint(p.pos))) continue;
            if (p.faction != 0 && threshold > 0 && vision != null
                && vision.SampleClarityWorld(p.pos) < threshold
                && vision.SampleClarityWorld(p.start_pos) < threshold) continue;
            _shots.Add(p.start_pos);
            _shots.Add(p.target_pos);
            _shots.Add(new((float)p.elapsed, (float)p.flight_time));
        }
        return _shots.Count / 3;
    }

    public void UploadArrows(MultiMesh mesh, float fraction, float pixels, float arcRatio)
    {
        var shots = _shots;
        int count = shots.Count / 3;
        int capacity = mesh.InstanceCount;
        if (count * 2 > capacity)
            throw new ArgumentException("Invalid arrow batch");
        bool resized = _arrows.Length != capacity * 16;
        if (resized) _arrows = new float[capacity * 16];
        Color shadow = new(59f / 255, 46f / 255, 34f / 255, 0.18f);
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        for (int i = 0; i < count; ++i)
        {
            Vector2 start = shots[i * 3], delta = shots[i * 3 + 1] - start;
            Vector2 timing = shots[i * 3 + 2];
            float u = Math.Clamp((timing.X + fraction) / MathF.Max(0.001f, timing.Y), 0, 1);
            float arc = Math.Clamp(arcRatio * delta.Length(), 1, 5.5f);
            Vector2 ground = (start + delta * u) * pixels;
            if (ground.X < minX) minX = ground.X;
            if (ground.Y < minY) minY = ground.Y;
            if (ground.X > maxX) maxX = ground.X;
            if (ground.Y > maxY) maxY = ground.Y;
            int a = i * 16, b = (count + i) * 16;
            Write(_arrows, a, ground, new(0.675f * pixels, 0.14f * pixels), delta.Angle(), shadow);
            ground.Y -= 3.4f * arc * u * (1 - u) * pixels;
            if (ground.Y < minY) minY = ground.Y;
            delta.Y -= 3.4f * arc * (1 - 2 * u);
            Write(_arrows, b, ground, new(1.2f * pixels, 0.15f * pixels), delta.Angle(), new(1, 1, 1, 0.92f));
            _arrows[a + 12] = _arrows[b + 12] = u;
            _arrows[a + 14] = 4;
            _arrows[b + 14] = 3;
            _arrows[a + 15] = MathF.Sin(MathF.PI * u);
            _arrows[b + 15] = 0;
        }
        mesh.VisibleInstanceCount = count * 2;
        mesh.Buffer = _arrows;
        if (count > 0)
        {
            float pad = pixels * 3.0f;
            EnsureBounds(mesh, minX - pad, minY - pad, maxX + pad, maxY + pad, resized);
        }
    }
}
