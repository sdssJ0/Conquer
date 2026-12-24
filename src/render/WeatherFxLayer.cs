using System;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Lightweight screen-space atmospheric weather &amp; seasonal particle overlay (Layer 5, below HUD Layer 10).
/// Ported from src/render/weather_fx_layer.gd.
/// </summary>
public partial class WeatherFxLayer : CanvasLayer
{
    public const int ParticleCount = 110;

    private Control _canvas;
    private ImageTexture _mistTex;
    private float[] _seeds = Array.Empty<float>();
    private float _timeSec;
    private WorldClock.Weather _weather = WorldClock.Weather.Clear;
    private float _autumn;
    private float _snow;
    private Color _atmoTint = Colors.White;
    private float _nightFactor;
    private Vector2 _cameraOffset;

    private static readonly Color[] LeafPalette =
    {
        new(0.62f, 0.45f, 0.21f),
        new(0.56f, 0.30f, 0.16f),
        new(0.47f, 0.20f, 0.14f),
        new(0.50f, 0.38f, 0.19f),
    };

    public WeatherFxLayer()
    {
        Name = "WeatherFxLayer";
        Layer = 5;
    }

    public override void _Ready()
    {
        BuildSeeds();
        _mistTex = BuildMistTexture();
        _canvas = new Control { Name = "WeatherCanvas", MouseFilter = Control.MouseFilterEnum.Ignore };
        _canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _canvas.Draw += OnCanvasDraw;
        AddChild(_canvas);
        Visible = false;
    }

    private void BuildSeeds()
    {
        var rng = new RandomNumberGenerator { Seed = 20261215 };
        _seeds = new float[ParticleCount * 4];
        for (int i = 0; i < _seeds.Length; i++) _seeds[i] = rng.Randf();
    }

    private static ImageTexture BuildMistTexture()
    {
        const int sz = 64;
        var img = Image.CreateEmpty(sz, sz, false, Image.Format.Rgba8);
        float half = (sz - 1) * 0.5f;
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float r2 = dx * dx + dy * dy;
                float a = MathF.Exp(-r2 * 3.4f) * Math.Clamp(1.0f - r2, 0.0f, 1.0f);
                img.SetPixel(x, y, new Color(1.0f, 1.0f, 1.0f, a));
            }
        }
        return ImageTexture.CreateFromImage(img);
    }

    public void Sync(BattleWorld world, float clockSec, Vector2 cameraCenterM, bool isPaused)
    {
        if (world == null || world.EnvClock == null) { Visible = false; return; }
        var ec = world.EnvClock;
        _weather = (WorldClock.Weather)ec.WeatherState;
        _autumn = ec.GetAutumnFactor();
        _snow = ec.GetSnowFactor();
        bool active = _weather != WorldClock.Weather.Clear || _autumn > 0.30f || _snow > 0.30f;
        Visible = active;
        if (!active) return;

        var st = ec.SampleVisualState();
        _atmoTint = st.AtmoTint;
        _nightFactor = st.NightFactor;
        _cameraOffset = cameraCenterM * 10.0f;
        if (!isPaused)
            _timeSec = clockSec > 0.0f ? clockSec : Time.GetTicksMsec() * 0.001f;
        _canvas?.QueueRedraw();
    }

    private void OnCanvasDraw()
    {
        if (_canvas == null || !Visible) return;
        var vp = _canvas.Size;
        if (vp.X < 16.0f || vp.Y < 16.0f) return;
        float t = _timeSec, wPx = vp.X, hPx = vp.Y;

        if (_weather == WorldClock.Weather.Fog && _mistTex != null)
        {
            var mistCol = new Color(0.92f, 0.94f, 0.96f).Lerp(new Color(0.56f, 0.65f, 0.78f), _nightFactor * 0.75f)
                * _atmoTint.Lerp(Colors.White, 0.55f);
            _canvas.DrawRect(new Rect2(Vector2.Zero, vp), new Color(mistCol.R, mistCol.G, mistCol.B, 0.17f), true);
            for (int i = 0; i < 16; i++)
            {
                int b = i * 4;
                float s0 = _seeds[b], s1 = _seeds[b + 1], s2 = _seeds[b + 2];
                float speed = Mathf.Lerp(12.0f, 30.0f, s2);
                float rw = Mathf.Lerp(wPx * 0.45f, wPx * 0.82f, s0);
                float rh = rw * Mathf.Lerp(0.36f, 0.56f, s1);
                float px = Mathf.PosMod(s0 * (wPx + rw) + t * speed - _cameraOffset.X * (0.20f + 0.25f * s2), wPx + rw) - rw * 0.5f;
                float py = Mathf.PosMod(s1 * (hPx + rh * 0.5f) + MathF.Sin(t * 0.24f + s0 * Mathf.Tau) * 24.0f - _cameraOffset.Y * (0.18f + 0.20f * s2), hPx + rh * 0.5f) - rh * 0.25f;
                float alpha = Mathf.Lerp(0.20f, 0.34f, s2);
                _canvas.DrawTextureRect(_mistTex, new Rect2(px - rw * 0.5f, py - rh * 0.5f, rw, rh), false, new Color(mistCol.R, mistCol.G, mistCol.B, alpha));
            }
        }

        if (_weather == WorldClock.Weather.Rain)
        {
            var rainCol = new Color(0.32f, 0.43f, 0.54f).Lerp(new Color(0.68f, 0.78f, 0.92f), _nightFactor * 0.72f);
            const float windDx = -185.0f, fallDy = 580.0f;
            var dir = new Vector2(windDx, fallDy).Normalized();
            for (int i = 0; i < 105; i++)
            {
                int b = i * 4;
                float s0 = _seeds[b], s1 = _seeds[b + 1], s2 = _seeds[b + 2];
                float spd = Mathf.Lerp(0.80f, 1.35f, s2);
                float px = Mathf.PosMod(s0 * wPx + t * windDx * spd - _cameraOffset.X * 0.45f, wPx + 60.0f) - 30.0f;
                float py = Mathf.PosMod(s1 * hPx + t * fallDy * spd - _cameraOffset.Y * 0.45f, hPx + 60.0f) - 30.0f;
                float segLen = Mathf.Lerp(20.0f, 36.0f, s2);
                var col = new Color(rainCol.R, rainCol.G, rainCol.B, Mathf.Lerp(0.28f, 0.50f, s2));
                _canvas.DrawLine(new Vector2(px, py), new Vector2(px, py) + dir * segLen, col, Mathf.Lerp(1.15f, 1.75f, s2), true);
            }
            for (int i = 0; i < 24; i++)
            {
                int b = (80 + i) * 4;
                float s0 = _seeds[b], s1 = _seeds[b + 1], s2 = _seeds[b + 2];
                float phase = t * Mathf.Lerp(1.1f, 1.9f, s2) + s0 * 7.0f;
                float cycle = Mathf.PosMod(phase, 1.0f);
                float fl = MathF.Floor(phase);
                float px = Mathf.PosMod(s0 * wPx * 1.37f + fl * 97.0f, wPx);
                float py = Mathf.PosMod(s1 * hPx * 1.29f + fl * 53.0f, hPx);
                float rad = Mathf.Lerp(2.5f, 14.0f, cycle);
                float alpha = (1.0f - cycle) * 0.42f;
                _canvas.DrawArc(new Vector2(px, py), rad, 0.0f, Mathf.Tau, 16, new Color(rainCol.R, rainCol.G, rainCol.B, alpha), 1.25f, true);
            }
            return;
        }

        if (_snow > 0.30f)
        {
            float snowStrength = Mathf.SmoothStep(0.30f, 0.85f, _snow);
            var snowCol = new Color(0.96f, 0.97f, 0.99f) * _atmoTint.Lerp(Colors.White, 0.55f);
            int count = (int)Mathf.Lerp(35.0f, 96.0f, snowStrength);
            for (int i = 0; i < count; i++)
            {
                int b = i * 4;
                float s0 = _seeds[b], s1 = _seeds[b + 1], s2 = _seeds[b + 2], s3 = _seeds[b + 3];
                float depth = Mathf.Lerp(0.55f, 1.35f, s2);
                float px = Mathf.PosMod(s0 * wPx + t * (-28.0f * depth) + MathF.Sin(t * (1.1f + s3) + s0 * Mathf.Tau) * 18.0f - _cameraOffset.X * (0.25f * depth), wPx + 20.0f) - 10.0f;
                float py = Mathf.PosMod(s1 * hPx + t * (48.0f * depth) - _cameraOffset.Y * (0.25f * depth), hPx + 20.0f) - 10.0f;
                float r = Mathf.Lerp(1.6f, 3.8f, s2);
                float a = Mathf.Lerp(0.32f, 0.72f, s2) * snowStrength;
                _canvas.DrawCircle(new Vector2(px, py), r * 1.45f, new Color(snowCol.R, snowCol.G, snowCol.B, a * 0.28f));
                _canvas.DrawCircle(new Vector2(px, py), r, new Color(snowCol.R, snowCol.G, snowCol.B, a));
            }
        }

        if (_autumn > 0.30f)
        {
            float autStrength = Mathf.SmoothStep(0.30f, 0.85f, _autumn);
            int count = (int)Mathf.Lerp(22.0f, 56.0f, autStrength);
            var pts = new Vector2[4];
            for (int i = 0; i < count; i++)
            {
                int b = i * 4;
                float s0 = _seeds[b], s1 = _seeds[b + 1], s2 = _seeds[b + 2], s3 = _seeds[b + 3];
                float depth = Mathf.Lerp(0.65f, 1.30f, s2);
                float px = Mathf.PosMod(s0 * wPx + t * (-42.0f * depth) + MathF.Sin(t * (1.6f + s3) + s0 * Mathf.Tau) * 26.0f - _cameraOffset.X * (0.30f * depth), wPx + 24.0f) - 12.0f;
                float py = Mathf.PosMod(s1 * hPx + t * (36.0f * depth) + MathF.Cos(t * (1.3f + s2) + s1 * Mathf.Tau) * 10.0f - _cameraOffset.Y * (0.30f * depth), hPx + 24.0f) - 12.0f;
                float ang = t * Mathf.Lerp(1.2f, 2.8f, s3) + s0 * Mathf.Tau;
                float rx = Mathf.Lerp(3.5f, 6.2f, s2);
                float ry = rx * Mathf.Lerp(0.35f, 0.58f, MathF.Abs(MathF.Sin(ang * 0.7f)));
                var fwd = Vector2.FromAngle(ang);
                var side = fwd.Orthogonal();
                var c = new Vector2(px, py);
                pts[0] = c + fwd * rx; pts[1] = c + side * ry; pts[2] = c - fwd * rx; pts[3] = c - side * ry;
                var baseC = LeafPalette[i % LeafPalette.Length] * _atmoTint.Lerp(Colors.White, 0.45f);
                baseC.A = Mathf.Lerp(0.48f, 0.82f, s2) * autStrength;
                _canvas.DrawColoredPolygon(pts, baseC);
            }
        }
    }
}
