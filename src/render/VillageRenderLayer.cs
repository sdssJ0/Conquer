using System;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Watercolor &amp; ink-wash renderer for streaming ancient East Asian villages
/// (terraced farmland, timber-and-thatch pitched roofs, threshing square, raid fire glow, and ink nameplates).
/// </summary>
public partial class VillageRenderLayer : Node2D
{
    private const float Pxm = RenderConstants.PixelsPerMeter;

    private BattleWorld _world;
    private Rect2 _visibleAreaM;
    private float _zoom = 1.0f;
    private int _lastKey;
    private bool _wasDrawing;
    private bool _external3DShadows;

    public void SetExternal3DShadows(bool enabled)
    {
        if (_external3DShadows == enabled) return;
        _external3DShadows = enabled;
        QueueRedraw();
    }

    public VillageRenderLayer()
    {
        Name = "VillageRenderLayer";
        ZIndex = RenderConstants.ZStructure - 1;
    }

    public void Sync(BattleWorld world, Rect2 visibleAreaM, float zoom)
    {
        _world = world;
        _visibleAreaM = visibleAreaM.Grow(28.0f);
        _zoom = MathF.Max(zoom, 0.05f);

        bool hasAny = world?.Villages != null && world.Villages.Villages.Count > 0;
        if (!hasAny)
        {
            if (_wasDrawing) { _wasDrawing = false; QueueRedraw(); }
            return;
        }

        var hc = new HashCode();
        hc.Add(world.Villages.Version);
        hc.Add(world.FogOfWarEnabled);
        hc.Add((int)MathF.Round(_zoom * 40.0f));
        hc.Add((int)MathF.Floor(_visibleAreaM.Position.X * 0.2f));
        hc.Add((int)MathF.Floor(_visibleAreaM.Position.Y * 0.2f));
        bool anyRaid = false;
        foreach (var v in world.Villages.Villages)
        {
            if (v.State == VillageState.UnderRaid) anyRaid = true;
            hc.Add((int)(v.GrainStock * 0.2f));
        }
        if (anyRaid) hc.Add((int)(world.SimTime * 8.0f));

        int key = hc.ToHashCode();
        if (!_wasDrawing || key != _lastKey)
        {
            _wasDrawing = true;
            _lastKey = key;
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        if (_world?.Villages == null || _world.Villages.Villages.Count == 0) return;

        bool fogOn = _world.FogOfWarEnabled;
        var font = ThemeDB.FallbackFont;
        float invZ = 1.0f / _zoom;

        Color[] fieldTones =
        {
            new("#8E9B63", 0.52f), // rice terrace sage
            new("#B8A565", 0.50f), // golden millet
            new("#7E8D5E", 0.48f), // vegetable plot
        };

        foreach (var v in _world.Villages.Villages)
        {
            if (fogOn && !v.Discovered) continue;
            if (!_visibleAreaM.HasPoint(v.Center)) continue;

            var cPx = v.Center * Pxm;
            bool razed = v.State == VillageState.Razed;
            bool raid = v.State == VillageState.UnderRaid;
            bool plundered = v.State == VillageState.Plundered;

            // 1. Soft earthen village threshing ground
            var groundCol = razed ? new Color("#3A332C", 0.48f) : new Color("#CBB994", 0.42f);
            DrawCircle(cPx, 11.2f * Pxm, groundCol);

            // 2. Terraced watercolor farmland / pasture / clearing patches
            foreach (var f in v.Fields)
            {
                var fc = (v.Center + f.Offset) * Pxm;
                var col = razed ? new Color("#4F4538", 0.36f)
                    : v.Kind switch
                    {
                        VillageKind.Grain => (f.Tone % 2 == 0 ? new Color("#CBB05B", 0.56f) : new Color("#B9A255", 0.52f)),
                        VillageKind.Pasture => (f.Tone % 2 == 0 ? new Color("#7D9C62", 0.52f) : new Color("#6F8F57", 0.50f)),
                        VillageKind.Smithy => new Color("#8A8374", 0.42f),
                        VillageKind.Hunter => new Color("#657E59", 0.46f),
                        _ => fieldTones[f.Tone % fieldTones.Length],
                    };
                DrawRotatedRect(fc, f.Size * Pxm, f.Angle, col, new Color("#4E4432", 0.34f), 1.1f);
                // Hand-inked furrow / fence lines inside field
                var right = new Vector2(MathF.Cos(f.Angle), MathF.Sin(f.Angle));
                var down = new Vector2(-right.Y, right.X);
                float hw = f.Size.X * Pxm * 0.44f;
                float hh = f.Size.Y * Pxm * 0.42f;
                for (int r = -1; r <= 1; r++)
                {
                    var lineC = fc + down * (r * hh * 0.60f);
                    DrawLine(lineC - right * hw, lineC + right * hw, new Color("#4B402D", 0.24f), 1.0f, true);
                }
            }

            // 3. Timber & thatch pitched roof houses
            foreach (var h in v.Houses)
            {
                var hcPx = (v.Center + h.Offset) * Pxm;
                var szPx = h.Size * Pxm;
                // Soft drop shadow (suppressed when Plan A 3D lighting proxy casts real building shadows)
                if (!_external3DShadows)
                    DrawRotatedRect(hcPx + new Vector2(2.6f, 3.2f), szPx, h.Angle, new Color(0.08f, 0.06f, 0.04f, 0.30f), Colors.Transparent, 0.0f);

                var roofBase = razed ? new Color("#38312B", 0.92f)
                    : (plundered ? new Color("#7E664B", 0.94f) : new Color("#9C7B56", 0.96f));
                var roofLit = razed ? new Color("#483F36", 0.90f)
                    : (plundered ? new Color("#91775B", 0.92f) : new Color("#B49168", 0.95f));

                // Two-slope pitched roof (upper & lower halves) + ink ridge beam
                var right = new Vector2(MathF.Cos(h.Angle), MathF.Sin(h.Angle));
                var down = new Vector2(-right.Y, right.X);
                var halfW = right * (szPx.X * 0.5f);
                var halfH = down * (szPx.Y * 0.5f);
                var tl = hcPx - halfW - halfH;
                var tr = hcPx + halfW - halfH;
                var ml = hcPx - halfW;
                var mr = hcPx + halfW;
                var bl = hcPx - halfW + halfH;
                var br = hcPx + halfW + halfH;

                DrawColoredPolygon(new[] { tl, tr, mr, ml }, roofLit);
                DrawColoredPolygon(new[] { ml, mr, br, bl }, roofBase);
                DrawPolyline(new[] { tl, tr, br, bl, tl }, new Color("#2E241C", 0.85f), 1.35f, true);
                DrawLine(ml, mr, new Color("#3A2B1F", 0.92f), 1.7f, true);
            }

            // 4. Dedicated clickable Central Village Hall / Ancestral Hall (村公所/祠堂)
            var hallSz = new Vector2(5.6f, 4.0f) * Pxm;
            if (!_external3DShadows)
                DrawRotatedRect(cPx + new Vector2(3.2f, 3.8f), hallSz + new Vector2(6.0f, 6.0f), 0.0f, new Color(0.06f, 0.05f, 0.04f, 0.34f), Colors.Transparent, 0.0f);
            // Stone plinth
            DrawRotatedRect(cPx, hallSz + new Vector2(8.0f, 8.0f), 0.0f, razed ? new Color("#3A3530", 0.85f) : new Color("#A89E8B", 0.88f), new Color("#484036", 0.72f), 1.3f);
            // Category-tinted hall roof so Grain / Pasture / Smithy / Hunter are recognizable at a glance
            Color baseTop = v.Kind switch
            {
                VillageKind.Grain => new Color("#A88446", 0.96f),
                VillageKind.Pasture => new Color("#4F7A5E", 0.96f),
                VillageKind.Smithy => new Color("#5B5B66", 0.96f),
                VillageKind.Hunter => new Color("#4C6652", 0.96f),
                _ => new Color("#556A78", 0.96f),
            };
            Color baseBot = baseTop.Darkened(0.22f);
            var hRoofTop = razed ? new Color("#3B3632", 0.94f) : (raid ? new Color("#7D443B", 0.96f) : baseTop);
            var hRoofBot = razed ? new Color("#2D2926", 0.94f) : (raid ? new Color("#63332C", 0.96f) : baseBot);
            float hHw = hallSz.X * 0.5f, hHh = hallSz.Y * 0.5f;
            DrawColoredPolygon(new[] { cPx + new Vector2(-hHw, -hHh), cPx + new Vector2(hHw, -hHh), cPx + new Vector2(hHw, 0), cPx + new Vector2(-hHw, 0) }, hRoofTop);
            DrawColoredPolygon(new[] { cPx + new Vector2(-hHw, 0), cPx + new Vector2(hHw, 0), cPx + new Vector2(hHw, hHh), cPx + new Vector2(-hHw, hHh) }, hRoofBot);
            DrawPolyline(new[] { cPx + new Vector2(-hHw, -hHh), cPx + new Vector2(hHw, -hHh), cPx + new Vector2(hHw, hHh), cPx + new Vector2(-hHw, hHh), cPx + new Vector2(-hHw, -hHh) },
                new Color("#221C16", 0.92f), 1.6f, true);
            // Crisp ivory ridge beam + warm doorway lantern
            DrawLine(cPx + new Vector2(-hHw - 2.0f, 0.0f), cPx + new Vector2(hHw + 2.0f, 0.0f), new Color("#DFD5C0", 0.90f), 2.1f, true);
            if (!razed)
            {
                // 4.5 Signature category landmark right beside the Village Hall
                var lmPos = cPx + new Vector2(hHw + 3.0f * Pxm, -0.4f * Pxm);
                if (v.Kind == VillageKind.Grain)
                {
                    // Round thatched granary silo (谷仓)
                    DrawCircle(lmPos + new Vector2(2.0f, 2.5f), 2.2f * Pxm, new Color(0.06f, 0.05f, 0.04f, 0.30f));
                    DrawCircle(lmPos, 2.15f * Pxm, new Color("#C9A85C", 0.96f));
                    DrawCircle(lmPos, 1.35f * Pxm, new Color("#DFC47B", 0.92f));
                    DrawArc(lmPos, 2.15f * Pxm, 0.0f, Mathf.Tau, 18, new Color("#33281C", 0.90f), 1.4f, true);
                    DrawCircle(lmPos, 0.35f * Pxm, new Color("#4F3B24", 0.90f));
                }
                else if (v.Kind == VillageKind.Pasture)
                {
                    // Wooden horse corral paddock (马栏)
                    var penSz = new Vector2(4.2f, 3.0f) * Pxm;
                    DrawRotatedRect(lmPos, penSz, 0.0f, new Color("#6D8D53", 0.50f), new Color("#6B4E31", 0.92f), 1.8f);
                    DrawLine(lmPos + new Vector2(-penSz.X * 0.45f, 0), lmPos + new Vector2(penSz.X * 0.45f, 0), new Color("#6B4E31", 0.60f), 1.2f, true);
                }
                else if (v.Kind == VillageKind.Smithy)
                {
                    // Stone forge hearth with warm ember glow (铁匠锻炉)
                    DrawRotatedRect(lmPos, new Vector2(3.2f, 3.0f) * Pxm, 0.0f, new Color("#4D4A48", 0.95f), new Color("#221E1B", 0.92f), 1.5f);
                    DrawCircle(lmPos, 0.95f * Pxm, new Color("#F07834", 0.85f));
                    DrawCircle(lmPos, 0.48f * Pxm, new Color("#FFE08A", 0.95f));
                }
                else if (v.Kind == VillageKind.Hunter)
                {
                    // Timber lookout tower platform (山林猎哨)
                    DrawRotatedRect(lmPos, new Vector2(2.8f, 2.8f) * Pxm, 0.0f, new Color("#7D5F3F", 0.95f), new Color("#2D2117", 0.92f), 1.5f);
                    DrawLine(lmPos + new Vector2(-1.2f, -1.2f) * Pxm, lmPos + new Vector2(1.2f, 1.2f) * Pxm, new Color("#3B2A1A", 0.85f), 1.2f, true);
                    DrawLine(lmPos + new Vector2(1.2f, -1.2f) * Pxm, lmPos + new Vector2(-1.2f, 1.2f) * Pxm, new Color("#3B2A1A", 0.85f), 1.2f, true);
                }

                var lanternPos = cPx + new Vector2(0.0f, hHh + 3.5f);
                DrawCircle(lanternPos, 5.2f, new Color("#F5B84B", 0.24f));
                DrawCircle(lanternPos, 2.2f, new Color("#FFD77A", 0.95f));
                // Subtle golden interaction ring around the Village Hall only
                DrawArc(cPx, VillageSystem.VillageHallPickRadiusM * Pxm, 0.0f, Mathf.Tau, 28,
                    new Color(raid ? "#E0493B" : "#E5C675", 0.34f), 1.2f * invZ, true);
            }

            // Raid fire pulse
            if (raid)
            {
                float pulse = 0.65f + 0.35f * MathF.Sin(_world.SimTime * 6.0f + v.Id);
                DrawArc(cPx, v.RadiusM * Pxm, 0.0f, Mathf.Tau, 32, new Color("#D94A38", 0.72f * pulse), 2.4f * invZ, true);
            }

            // 5. Crisp ink nameplate banner directly above the central Village Hall
            if (font != null)
            {
                float effOp = _world.Villages.EffectiveOpinion(_world, v);
                string tag = raid ? "【遇袭】" : (razed ? "【焦土】" : (plundered ? "【劫掠】" : string.Empty));
                string title = $"[{VillageSystem.KindShortTagCn(v.Kind)}] {v.NameCn}{tag}";
                string sub = razed ? "荒废" : $"粮{(int)v.GrainStock} · 人口{v.Population} · 好感{effOp:+0;-0;0}";

                int titleSz = (int)Math.Clamp(MathF.Round(13.0f * MathF.Pow(invZ, 0.55f)), 10, 22);
                int subSz = (int)Math.Clamp(MathF.Round(10.0f * MathF.Pow(invZ, 0.55f)), 9, 17);
                var tSz = font.GetStringSize(title, HorizontalAlignment.Center, -1, titleSz);
                var sSz = font.GetStringSize(sub, HorizontalAlignment.Center, -1, subSz);
                float boxW = MathF.Max(tSz.X, sSz.X) + 14.0f * MathF.Pow(invZ, 0.5f);
                float boxH = (tSz.Y + sSz.Y + 8.0f);
                var bannerPos = cPx + new Vector2(0.0f, -(VillageSystem.VillageHallPickRadiusM * Pxm + 12.0f * invZ));
                var rect = new Rect2(bannerPos.X - boxW * 0.5f, bannerPos.Y - boxH * 0.5f, boxW, boxH);

                var borderCol = raid ? new Color("#D94A38", 0.92f)
                    : (effOp >= 25.0f ? new Color("#65B282", 0.85f)
                    : (effOp <= -15.0f ? new Color("#C45A46", 0.85f) : new Color("#C8B48B", 0.72f)));

                DrawRect(rect, new Color("#191512", 0.82f), true);
                DrawRect(rect, borderCol, false, MathF.Max(1.0f, 1.2f * invZ));
                DrawString(font, new Vector2(bannerPos.X - tSz.X * 0.5f, rect.Position.Y + tSz.Y + 1.0f), title,
                    HorizontalAlignment.Left, -1, titleSz, new Color("#F5E8CD", 0.96f));
                DrawString(font, new Vector2(bannerPos.X - sSz.X * 0.5f, rect.Position.Y + tSz.Y + sSz.Y + 2.0f), sub,
                    HorizontalAlignment.Left, -1, subSz, borderCol.Lightened(0.20f));
                // Compact golden grain bar along the bottom edge of the village nameplate
                if (!razed && v.MaxGrain > 1.0f)
                {
                    float gRatio = Math.Clamp(v.GrainStock / v.MaxGrain, 0.0f, 1.0f);
                    var gBar = new Rect2(rect.Position.X + 2.0f, rect.End.Y - 3.0f, (rect.Size.X - 4.0f) * gRatio, 2.5f);
                    DrawRect(gBar, v.Kind == VillageKind.Grain ? new Color("#E9C058", 0.94f) : new Color("#BFA568", 0.78f), true);
                }
            }
        }
    }

    private void DrawRotatedRect(Vector2 center, Vector2 size, float angle, Color fill, Color border, float borderW)
    {
        var right = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * (size.X * 0.5f);
        var down = new Vector2(-MathF.Sin(angle), MathF.Cos(angle)) * (size.Y * 0.5f);
        var pts = new[]
        {
            center - right - down,
            center + right - down,
            center + right + down,
            center - right + down,
        };
        DrawColoredPolygon(pts, fill);
        if (borderW > 0.0f && border.A > 0.01f)
            DrawPolyline(new[] { pts[0], pts[1], pts[2], pts[3], pts[0] }, border, borderW, true);
    }
}
