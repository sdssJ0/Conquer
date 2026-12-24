using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Render;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Painterly parchment-and-ink tactical minimap (bottom-right HUD).
/// - Scrolls the cached terrain raster, samples resident chunks only, then composites fog and daylight.
/// - Draws live friendly squads, generals, visible enemies, fog contact markers, fortresses, and camera frustum.
/// - Supports LMB click/drag to pan camera and RMB click to issue squad move orders directly on the minimap.
/// </summary>
public partial class MinimapControl : Control
{
    public event Action<Vector2> CameraFocusRequested;
    public event Action<Vector2> MoveOrderRequested;

    private const int TexSize = 96;
    private const float InfiniteSpanM = 360.0f;
    private const float MetersPerPixel = InfiniteSpanM / TexSize;
    private const float ReanchorSnapM = 24.0f;
    private const ulong FogRefreshIntervalMs = 220;
    private readonly record struct Ink(byte R, byte G, byte B);
    private static readonly Ink Paper = new(216, 212, 186);

    private Image _img;
    private ImageTexture _tex;
    private readonly byte[] _rgba = new byte[TexSize * TexSize * 4];
    // 0 needs sampling, 1 hidden, 2 remembered, 3 currently visible.
    private byte[] _fog = new byte[TexSize * TexSize], _fogScratch = new byte[TexSize * TexSize];
    private Ink[] _base = new Ink[TexSize * TexSize];
    private Ink[] _scratch = new Ink[TexSize * TexSize];
    // Only retain keys and road stamps for the previous footprint. Holding terrain
    // chunks here would keep evicted simulation data alive.
    private Dictionary<Vector2I, Image> _drawn = new(64), _incoming = new(64);
    private int _lastChunkVersion, _lastRoadRevision, _lastNight;
    private bool _lastWinter;
    internal int SamplesLastSync { get; private set; }
    internal Color MapPixel(int x, int y) => _img.GetPixel(x, y);

    private BattleWorld _world;
    private Vector2 _mapOriginM;
    private Vector2 _mapSizeM = Vector2.One * InfiniteSpanM;
    private Vector2 _camCenterM;
    private Vector2 _camHalfM = new(64.0f, 36.0f);
    private int _lastTerrainVer = -1;
    private int _lastVisionVer = -1;
    private bool _lastFogEnabled;
    private bool _baseBaked;
    private ulong _lastFogMs;
    private ulong _lastRedrawMs;
    private bool _lmbDragging;
    private Vector2 _orderRipplePos = Vector2.Inf;
    private float _orderRippleAge = 99.0f;

    public MinimapControl()
    {
        Name = "MinimapControl";
        CustomMinimumSize = new Vector2(188.0f, 188.0f);
        Size = new Vector2(188.0f, 188.0f);
        MouseFilter = MouseFilterEnum.Stop;
        MouseDefaultCursorShape = CursorShape.PointingHand;
    }

    public override void _Ready()
    {
        _img = Image.CreateFromData(TexSize, TexSize, false, Image.Format.Rgba8, _rgba);
        _tex = ImageTexture.CreateFromImage(_img);
    }

    public void Sync(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfM)
    {
        if (world == null || _img == null) return;
        SamplesLastSync = 0;
        bool changedWorld = world != _world;
        _world = world;
        _camCenterM = cameraCenterM;
        _camHalfM = viewHalfM;

        Vector2 desiredOrigin;
        Vector2 desiredSize;
        if (world.IsInfiniteWorld)
        {
            desiredSize = new Vector2(InfiniteSpanM, InfiniteSpanM);
            float sx = MathF.Floor((cameraCenterM.X - InfiniteSpanM * 0.5f) / ReanchorSnapM) * ReanchorSnapM;
            float sy = MathF.Floor((cameraCenterM.Y - InfiniteSpanM * 0.5f) / ReanchorSnapM) * ReanchorSnapM;
            // Keep the existing 24 m trigger while aligning samples to whole texels.
            desiredOrigin = (new Vector2(sx, sy) / MetersPerPixel).Round() * MetersPerPixel;
        }
        else
        {
            var wr = world.Terrain != null ? world.Terrain.GetWorldRect() : new Rect2(-80, -55, 160, 110);
            float span = MathF.Max(wr.Size.X, wr.Size.Y);
            desiredSize = new Vector2(span, span);
            desiredOrigin = wr.GetCenter() - desiredSize * 0.5f;
        }

        var terrain = world.Terrain;
        bool winter = world.EnvClock?.IsRiverFrozen() == true;
        int night = Mathf.RoundToInt((world.EnvClock?.GetNightFactor() ?? 0f) * 16);
        bool reset = changedWorld || !_baseBaked || _lastTerrainVer != world.TerrainVersion ||
            _mapSizeM != desiredSize || _lastWinter != winter;
        bool moved = _mapOriginM != desiredOrigin;
        var shift = (Vector2I)((desiredOrigin - _mapOriginM) / MetersPerPixel).Round();
        _mapOriginM = desiredOrigin;
        _mapSizeM = desiredSize;
        bool update = reset || moved;
        int revision = terrain?.RoadRevision ?? 0;
        int version = terrain?.ChunkVersion ?? 0;
        if (terrain?.FieldMode == TerrainField.Mode.InfiniteStream)
        {
            if (update || _lastChunkVersion != version || _lastRoadRevision != revision)
                update |= UpdateResidentTiles(terrain, reset, shift, winter);
        }
        else if (update || _lastRoadRevision != revision)
        {
            _drawn.Clear();
            BakeFixedTerrain(terrain, winter);
            update = true;
        }
        _lastTerrainVer = world.TerrainVersion;
        _lastChunkVersion = version;
        _lastRoadRevision = revision;
        _lastWinter = winter;
        _baseBaked = true;
        ulong nowMs = Time.GetTicksMsec();
        int visVer = world.VisionSystem?.VisionVersion ?? 0;
        bool fogChanged = world.FogOfWarEnabled && visVer != _lastVisionVer;
        if (update || _lastNight != night || _lastFogEnabled != world.FogOfWarEnabled ||
            (fogChanged && nowMs - _lastFogMs >= FogRefreshIntervalMs))
        {
            _lastNight = night;
            if (reset || fogChanged || !_lastFogEnabled || !world.IsInfiniteWorld ||
                Math.Abs(shift.X) >= TexSize || Math.Abs(shift.Y) >= TexSize)
                Array.Clear(_fog);
            else if (moved)
            {
                Array.Clear(_fogScratch);
                int width = TexSize - Math.Abs(shift.X), left = Math.Max(0, -shift.X);
                for (int y = Math.Max(0, -shift.Y); y < TexSize - Math.Max(0, shift.Y); ++y)
                    Array.Copy(_fog, (y + shift.Y) * TexSize + left + shift.X, _fogScratch, y * TexSize + left, width);
                (_fog, _fogScratch) = (_fogScratch, _fog);
            }
            CompositeFogAndUpload(world);
            _lastFogMs = nowMs;
            update = true;
        }

        if (update || nowMs - _lastRedrawMs >= 80)
        {
            _lastRedrawMs = nowMs;
            QueueRedraw();
        }
    }

    private bool UpdateResidentTiles(TerrainField terrain, bool reset, Vector2I shift, bool winter)
    {
        if (reset || Math.Abs(shift.X) >= TexSize || Math.Abs(shift.Y) >= TexSize)
        {
            _drawn.Clear();
            Array.Fill(_base, Paper);
        }
        else if (shift != Vector2I.Zero)
        {
            Array.Fill(_scratch, Paper);
            int width = TexSize - Math.Abs(shift.X);
            int left = Math.Max(0, -shift.X);
            for (int y = Math.Max(0, -shift.Y); y < TexSize - Math.Max(0, shift.Y); y++)
                Array.Copy(_base, (y + shift.Y) * TexSize + left + shift.X, _scratch, y * TexSize + left, width);
            (_base, _scratch) = (_scratch, _base);
        }

        // Each pixel belongs to exactly one chunk, including west/south of the origin.
        static int Edge(int c, float origin) =>
            Math.Clamp((int)MathF.Ceiling((c * TerrainField.ChunkSizeM - origin) / MetersPerPixel - 0.5f), 0, TexSize);
        var lo = TerrainField.WorldToChunkCoord(_mapOriginM);
        var hi = TerrainField.WorldToChunkCoord(_mapOriginM + _mapSizeM);
        bool dirty = false;
        float threshold = terrain.ForestThreshold();
        for (int cy = lo.Y; cy <= hi.Y; cy++)
        for (int cx = lo.X; cx <= hi.X; cx++)
        {
            var key = new Vector2I(cx, cy);
            bool cached = _drawn.TryGetValue(key, out var lastMask);
            bool resident = terrain.Chunks.TryGetValue(key, out var chunk);
            if (!cached && !resident) continue;
            terrain.RoadMasks.TryGetValue(key, out var road);
            if (resident) _incoming.Add(key, road);
            bool reuse = cached && resident && lastMask == road;
            if (reuse && shift == Vector2I.Zero) continue;

            int left = Edge(cx, _mapOriginM.X), right = Edge(cx + 1, _mapOriginM.X);
            int top = Edge(cy, _mapOriginM.Y), bottom = Edge(cy + 1, _mapOriginM.Y);
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                if (reuse && (uint)(x + shift.X) < TexSize && (uint)(y + shift.Y) < TexSize) continue;
                int index = y * TexSize + x;
                dirty = true;
                if (!resident)
                {
                    _base[index] = Paper;
                    continue;
                }
                var pos = _mapOriginM + new Vector2(x + 0.5f, y + 0.5f) * MetersPerPixel;
                chunk.SampleMap(pos, out float water, out float h, out float forest, out bool cliff);
                _base[index] = TerrainInk(water, h, cliff, forest >= threshold,
                    road != null && terrain.RoadSpeed(pos) > 1.02f, winter);
                SamplesLastSync++;
            }
        }
        (_drawn, _incoming) = (_incoming, _drawn);
        _incoming.Clear();
        return dirty;
    }

    private void BakeFixedTerrain(TerrainField terrain, bool winter)
    {
        if (terrain == null || terrain.IsFlat)
        {
            Array.Fill(_base, Paper);
            return;
        }
        for (int y = 0; y < TexSize; y++)
        for (int x = 0; x < TexSize; x++)
        {
            var pos = _mapOriginM + new Vector2(x + 0.5f, y + 0.5f) * (_mapSizeM / TexSize);
            _base[y * TexSize + x] = TerrainInk(terrain.GetWaterDepth(pos), terrain.GetHeight(pos),
                terrain.IsCliff(pos), terrain.IsInForest(pos), terrain.RoadSpeed(pos) > 1.02f, winter);
            SamplesLastSync++;
        }
    }

    private static Ink TerrainInk(float water, float h, bool cliff, bool forest, bool road, bool winter)
    {
        if (water > TerrainField.ShallowWaterMin)
        {
            if (winter) return new Ink(188, 208, 214);
            return water > TerrainField.DeepWaterDepth * 0.65f ? new Ink(92, 132, 148) : new Ink(146, 182, 186);
        }
        if (cliff) return new Ink(98, 82, 64);
        float t = Math.Clamp((h - 2.0f) / 18.0f, 0.0f, 1.0f);
        byte r = (byte)Mathf.Lerp(214, 152, t);
        byte g = (byte)Mathf.Lerp(212, 134, t);
        byte b = (byte)Mathf.Lerp(182, 108, t);
        if (forest) return new Ink((byte)(r * 0.68f + 36), (byte)(g * 0.78f + 32), (byte)(b * 0.62f + 22));
        if (road) return new Ink((byte)(r + 24), (byte)(g + 16), (byte)(b - 10));
        return new Ink(r, g, b);
    }

    private void CompositeFogAndUpload(BattleWorld world)
    {
        bool fogOn = world.FogOfWarEnabled && world.VisionSystem != null;
        _lastFogEnabled = fogOn;
        _lastVisionVer = world.VisionSystem?.VisionVersion ?? 0;

        float stepX = _mapSizeM.X / TexSize;
        float stepY = _mapSizeM.Y / TexSize;
        var vs = world.VisionSystem;
        float night = _lastNight / 16.0f;
        float red = 1.0f - 0.38f * night, green = 1.0f - 0.28f * night, blue = 1.0f - 0.14f * night;

        for (int py = 0; py < TexSize; py++)
        {
            float wy = _mapOriginM.Y + (py + 0.5f) * stepY;
            for (int px = 0; px < TexSize; px++)
            {
                int idx = py * TexSize + px;
                int oi = idx * 4;
                Ink ink = _base[idx];
                byte r = (byte)(ink.R * red), g = (byte)(ink.G * green), b = (byte)(ink.B * blue);

                if (fogOn)
                {
                    if (_fog[idx] == 0)
                    {
                        var wp = new Vector2(_mapOriginM.X + (px + 0.5f) * stepX, wy);
                        _fog[idx] = vs.SampleClarityWorld(wp) >= 0.14f ? (byte)3 :
                            vs.IsExploredWorld(wp) ? (byte)2 : (byte)1;
                    }
                    if (_fog[idx] < 3)
                    {
                        if (_fog[idx] == 2)
                        {
                            // Explored but not currently visible: dim sepia wash
                            r = (byte)(r * 0.56f);
                            g = (byte)(g * 0.54f);
                            b = (byte)(b * 0.50f);
                        }
                        else
                        {
                            // Unexplored parchment fog
                            r = 62; g = 52; b = 43;
                        }
                    }
                }

                _rgba[oi] = r;
                _rgba[oi + 1] = g;
                _rgba[oi + 2] = b;
                _rgba[oi + 3] = 242;
            }
        }

        _img.SetData(TexSize, TexSize, false, Image.Format.Rgba8, _rgba);
        _tex.Update(_img);
    }

    private Vector2 WorldToLocal(Vector2 worldPos)
    {
        float u = (worldPos.X - _mapOriginM.X) / MathF.Max(1.0f, _mapSizeM.X);
        float v = (worldPos.Y - _mapOriginM.Y) / MathF.Max(1.0f, _mapSizeM.Y);
        return new Vector2(u * Size.X, v * Size.Y);
    }

    private Vector2 LocalToWorld(Vector2 localPos)
    {
        float u = Math.Clamp(localPos.X / MathF.Max(1.0f, Size.X), 0.0f, 1.0f);
        float v = Math.Clamp(localPos.Y / MathF.Max(1.0f, Size.Y), 0.0f, 1.0f);
        return _mapOriginM + new Vector2(u * _mapSizeM.X, v * _mapSizeM.Y);
    }

    public override void _Process(double delta)
    {
        bool needRedraw = false;
        if (_orderRippleAge < 0.55f)
        {
            _orderRippleAge += (float)delta;
            needRedraw = true;
        }
        if (_world?.Couriers != null && _world.Couriers.PlayerDangerAlerts.Count > 0)
            needRedraw = true;
        if (needRedraw) QueueRedraw();
    }

    public override void _Input(InputEvent @event)
    {
        if (_lmbDragging && @event is InputEventMouseButton mb && !mb.Pressed && mb.ButtonIndex == MouseButton.Left)
            _lmbDragging = false;
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (_world == null) return;
        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                _lmbDragging = mb.Pressed;
                if (mb.Pressed) CameraFocusRequested?.Invoke(LocalToWorld(mb.Position));
                AcceptEvent();
            }
            else if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
            {
                var wp = LocalToWorld(mb.Position);
                _orderRipplePos = wp;
                _orderRippleAge = 0.0f;
                MoveOrderRequested?.Invoke(wp);
                QueueRedraw();
                AcceptEvent();
            }
        }
        else if (@event is InputEventMouseMotion mm && _lmbDragging)
        {
            CameraFocusRequested?.Invoke(LocalToWorld(mm.Position));
            AcceptEvent();
        }
    }

    internal static bool TrySquadMarker(BattleWorld world, Squad sq, out Vector2 center, out int alive)
    {
        if (sq.Faction == 0 || world.Diplomacy.IsAllied(0, sq.Faction) || !world.FogOfWarEnabled)
        {
            center = sq.AnchorPos;
            alive = world.GetSquadAliveCount(sq.Id);
            return alive > 0;
        }

        // Never reveal the hidden formation anchor or use concealed troops in marker sizing.
        var k = world.Kernel;
        center = Vector2.Zero;
        alive = 0;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0 || k.VisibilityTierArr[sid] < VisionDefs.Obscured) continue;
            center += new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
            alive++;
        }
        if (alive == 0) return false;
        center /= alive;
        return true;
    }

    public override void _Draw()
    {
        var rect = new Rect2(Vector2.Zero, Size);
        if (_tex != null) DrawTextureRect(_tex, rect, false);

        if (_world != null)
        {
            bool fogOn = _world.FogOfWarEnabled;
            var k = _world.Kernel;

            // 1. Fortresses & Camps
            if (_world.Fortresses != null)
            {
                foreach (var f in _world.Fortresses.Fortresses)
                {
                    if (fogOn && f.OwnerFaction != 0 && !f.Discovered) continue;
                    var fp = WorldToLocal(f.Center);
                    if (!rect.HasPoint(fp)) continue;
                    var col = FactionDefs.GetMinimapColor(f.OwnerFaction);
                    float hs = f.IsCamp ? 3.5f : 5.0f;
                    DrawRect(new Rect2(fp - new Vector2(hs, hs), new Vector2(hs * 2, hs * 2)), col, true);
                    DrawRect(new Rect2(fp - new Vector2(hs, hs), new Vector2(hs * 2, hs * 2)), new Color("#F2E5C6"), false, 1.2f);
                }
            }

            // 1.5 Villages & Village Intel Pings
            if (_world.Villages != null)
            {
                foreach (var v in _world.Villages.Villages)
                {
                    if (fogOn && !v.Discovered) continue;
                    var vp = WorldToLocal(v.Center);
                    if (!rect.HasPoint(vp)) continue;
                    var vCol = v.State == VillageState.UnderRaid ? new Color("#E0493B")
                        : (v.State == VillageState.Razed ? new Color("#6B645A")
                        : v.Kind switch
                        {
                            VillageKind.Grain => new Color("#ECC75E"),
                            VillageKind.Pasture => new Color("#7EBC78"),
                            VillageKind.Smithy => new Color("#9AA3B0"),
                            VillageKind.Hunter => new Color("#5E9E8C"),
                            _ => new Color("#E4C375"),
                        });
                    DrawCircle(vp, 3.6f, vCol);
                    DrawArc(vp, 3.6f, 0.0f, Mathf.Tau, 12, new Color("#231D17"), 1.0f, true);
                    if (v.State == VillageState.UnderRaid)
                        DrawArc(vp, 6.5f, 0.0f, Mathf.Tau, 16, new Color("#E0493B", 0.85f), 1.4f, true);
                }
                foreach (var ping in _world.Villages.IntelPings)
                {
                    var pp = WorldToLocal(ping.Pos);
                    if (!rect.HasPoint(pp)) continue;
                    var pCol = FactionDefs.GetMinimapColor(ping.Faction);
                    DrawArc(pp, 5.5f, 0.0f, Mathf.Tau, 14, new Color(pCol, 0.90f), 1.5f, true);
                    DrawCircle(pp, 2.2f, pCol);
                }
            }
            if (_world.WorldEvents != null)
            {
                foreach (var rg in _world.WorldEvents.ActiveRefugees)
                {
                    if (rg.Interacted) continue;
                    var rSq = _world.GetSquad(rg.SquadId);
                    if (rSq == null) continue;
                    var rp = WorldToLocal(_world.GetSquadCentroid(rSq.Id));
                    if (!rect.HasPoint(rp)) continue;
                    DrawArc(rp, 5.0f, 0.0f, Mathf.Tau, 12, new Color("#EFE8D5", 0.92f), 1.4f, true);
                }
            }

            // 2. Fog contact markers (legacy / directional backup)
            if (fogOn && _world.VisionSystem != null)
            {
                foreach (var cm in _world.VisionSystem.ContactMarkers.Values)
                {
                    var cp = WorldToLocal(cm.Pos);
                    if (!rect.HasPoint(cp)) continue;
                    DrawCircle(cp, 4.0f, new Color("#E09B3D", 0.72f));
                }
            }

            // 3. Squads (Blue in Commander sight; Out-of-sight dispatched blue squads in gray; Grain Carts as faction-colored rectangles)
            bool cmdFogOnly = fogOn && _world.VisionSystem != null && _world.VisionSystem.IsCommanderVisionOnly(_world);
            foreach (var sq in _world.Squads)
            {
                if (!TrySquadMarker(_world, sq, out var center, out int alive)) continue;
                var sp = WorldToLocal(center);
                if (!rect.HasPoint(sp)) continue;
                bool outOfCmdSight = cmdFogOnly && sq.Faction == 0
                    && _world.VisionSystem.SampleClarityWorld(center) < VisionDefs.ObscuredThreshold;
                if (sq.IsBaggageTrain || sq.IsGrainConvoy)
                {
                    var cFill = outOfCmdSight ? new Color("#8A8982") : FactionDefs.GetMinimapColor(sq.Faction);
                    var cRim = new Color("#F5E2A8");
                    DrawRect(new Rect2(sp - new Vector2(4.0f, 2.8f), new Vector2(8.0f, 5.6f)), cFill, true);
                    DrawRect(new Rect2(sp - new Vector2(4.0f, 2.8f), new Vector2(8.0f, 5.6f)), cRim, false, 1.3f);
                    continue;
                }
                float r = Math.Clamp(2.2f + alive * 0.045f, 2.5f, 4.6f);
                var col = outOfCmdSight ? new Color("#8E8D86") : FactionDefs.GetMinimapColor(sq.Faction);
                DrawCircle(sp, r, col);
                DrawArc(sp, r, 0.0f, Mathf.Tau, 12, new Color(0.10f, 0.08f, 0.06f, 0.85f), 1.0f, true);
            }

            // 4. Living Generals (gold-rimmed star/diamond)
            foreach (var gen in _world.Generals.Generals)
            {
                if (!gen.Alive) continue;
                if (gen.Faction != 0 && fogOn && k.VisibilityTierArr[gen.SoldierId] != VisionDefs.Clear) continue;
                var gp = WorldToLocal(new Vector2(k.PosXArr[gen.SoldierId], k.PosYArr[gen.SoldierId]));
                if (!rect.HasPoint(gp)) continue;
                var diamond = new[]
                {
                    gp + new Vector2(0, -4.5f),
                    gp + new Vector2(4.5f, 0),
                    gp + new Vector2(0, 4.5f),
                    gp + new Vector2(-4.5f, 0),
                };
                DrawColoredPolygon(diamond, new Color("#F5CE5B"));
                DrawPolyline(new[] { diamond[0], diamond[1], diamond[2], diamond[3], diamond[0] }, new Color("#2A1D12"), 1.1f, true);
            }

            // 5. Camera Viewport Frame
            var camMin = WorldToLocal(_camCenterM - _camHalfM);
            var camMax = WorldToLocal(_camCenterM + _camHalfM);
            var camRect = new Rect2(camMin, camMax - camMin).Intersection(rect);
            if (camRect.HasArea())
                DrawRect(camRect, new Color("#F7ECD0", 0.92f), false, 1.5f);

            // 6. Instant RMB Order Ripple feedback
            if (_orderRippleAge < 0.55f && _orderRipplePos.IsFinite())
            {
                var rp = WorldToLocal(_orderRipplePos);
                if (rect.HasPoint(rp))
                {
                    float t = _orderRippleAge / 0.55f;
                    float rad = Mathf.Lerp(2.5f, 16.0f, 1.0f - MathF.Pow(1.0f - t, 3.0f));
                    DrawArc(rp, rad, 0.0f, Mathf.Tau, 20, new Color("#F4D47A", (1.0f - t) * 0.92f), 1.8f, true);
                }
            }

            // 7. Auto Expanding Red Danger Alert Rings (遇险自动从小扩大红圈)
            if (_world.Couriers != null && _world.Couriers.PlayerDangerAlerts.Count > 0)
            {
                float simNow = _world.SimTime;
                foreach (var alert in _world.Couriers.PlayerDangerAlerts)
                {
                    var ap = WorldToLocal(alert.Pos);
                    if (!rect.HasPoint(ap)) continue;
                    float age = MathF.Max(0.0f, simNow - alert.CreatedAt);
                    float lifeFade = 1.0f - Math.Clamp((age - alert.DurationSec * 0.72f) / MathF.Max(0.2f, alert.DurationSec * 0.28f), 0.0f, 1.0f);
                    // Two staggered smooth expanding crimson rings (small -> large)
                    for (int wave = 0; wave < 2; wave++)
                    {
                        float phase = ((age * 0.95f) + wave * 0.5f) % 1.0f;
                        float rad = Mathf.Lerp(2.2f, 20.0f, 1.0f - MathF.Pow(1.0f - phase, 2.2f));
                        float alpha = (1.0f - phase) * 0.95f * lifeFade;
                        DrawArc(ap, rad, 0.0f, Mathf.Tau, 26, new Color("#FF3328", alpha), 2.1f, true);
                    }
                    DrawCircle(ap, 2.4f, new Color("#FF4436", 0.95f * lifeFade));
                }
            }
        }

        // Ink frame border
        DrawRect(rect, new Color("#2D2118", 0.95f), false, 2.5f);
        DrawRect(rect.Grow(-2.5f), new Color("#B89C72", 0.65f), false, 1.0f);
    }
}
