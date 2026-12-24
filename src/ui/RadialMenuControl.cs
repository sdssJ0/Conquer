using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Ink-wash annular radial fan wheel menu (水墨扇形轮盘菜单).
/// Pops open at cursor when right-clicking non-player armies or villages,
/// showing curved fan-shaped wedges (进攻 / 谈判 / 赠银 / 停战·结盟 / 招安 etc.).
/// </summary>
public partial class RadialMenuControl : Control
{
    public sealed class Option
    {
        public string Id;
        public string Label;
        public string SubLabel;
        public Color Accent;
        public bool Enabled = true;
        public Action Callback;
    }

    public event Action Closed;
    public event Action HoverTick;

    public bool IsOpen { get; private set; }

    private const float InnerRadius = 42.0f;
    private const float OuterRadius = 114.0f;
    private const float HoverExpand = 11.0f;
    private const float GapRad = 0.042f;
    private const float AnimDuration = 0.068f;

    private Vector2 _center;
    private string _centerTitle = string.Empty;
    private string _centerSub = string.Empty;
    private Color _centerColor = new("#B85A56");
    private readonly List<Option> _options = new();
    private int _hoveredIndex = -1;
    private float _openAnim;

    public RadialMenuControl()
    {
        Name = "RadialMenuControl";
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Visible = false;
        ZIndex = 30;
    }

    public void Open(Vector2 screenPos, string centerTitle, string centerSub, Color centerColor, IReadOnlyList<Option> options)
    {
        if (options == null || options.Count == 0) return;
        _options.Clear();
        _options.AddRange(options);
        _centerTitle = centerTitle ?? string.Empty;
        _centerSub = centerSub ?? string.Empty;
        _centerColor = centerColor;

        var vpSize = GetViewportRect().Size;
        float margin = OuterRadius + HoverExpand + 14.0f;
        _center = new Vector2(
            Math.Clamp(screenPos.X, margin, MathF.Max(margin, vpSize.X - margin)),
            Math.Clamp(screenPos.Y, margin, MathF.Max(margin, vpSize.Y - margin)));

        _hoveredIndex = -1;
        _openAnim = 0.0f;
        IsOpen = true;
        Visible = true;
        UpdateHover(GetViewport().GetMousePosition());
        QueueRedraw();
    }

    public void Close(bool notify = true)
    {
        if (!IsOpen) return;
        IsOpen = false;
        Visible = false;
        _hoveredIndex = -1;
        _options.Clear();
        if (notify) Closed?.Invoke();
    }

    public override void _Process(double delta)
    {
        if (!IsOpen) return;
        if (_openAnim < 1.0f)
        {
            _openAnim = MathF.Min(1.0f, _openAnim + (float)delta / AnimDuration);
            QueueRedraw();
        }
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!IsOpen) return;
        if (@event is InputEventMouseMotion mm)
        {
            int prev = _hoveredIndex;
            UpdateHover(mm.Position);
            if (_hoveredIndex != prev)
            {
                if (_hoveredIndex >= 0 && _options[_hoveredIndex].Enabled) HoverTick?.Invoke();
                QueueRedraw();
            }
            AcceptEvent();
            return;
        }
        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.Left || mb.ButtonIndex == MouseButton.Right)
            {
                UpdateHover(mb.Position);
                if (_hoveredIndex >= 0 && _hoveredIndex < _options.Count)
                {
                    var opt = _options[_hoveredIndex];
                    if (opt.Enabled)
                    {
                        var cb = opt.Callback;
                        Close(true);
                        cb?.Invoke();
                        AcceptEvent();
                        return;
                    }
                }
                Close(true);
                AcceptEvent();
            }
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!IsOpen) return;
        if (@event is InputEventKey key && key.Pressed && !key.Echo)
        {
            if (key.Keycode == Key.Escape)
            {
                Close(true);
                GetViewport().SetInputAsHandled();
                return;
            }
            // Quick-pick radial option via number keys 1..8
            int numIdx = key.Keycode switch
            {
                Key.Key1 => 0, Key.Key2 => 1, Key.Key3 => 2, Key.Key4 => 3,
                Key.Key5 => 4, Key.Key6 => 5, Key.Key7 => 6, Key.Key8 => 7,
                _ => -1,
            };
            if (numIdx >= 0 && numIdx < _options.Count && _options[numIdx].Enabled)
            {
                var cb = _options[numIdx].Callback;
                Close(true);
                cb?.Invoke();
                GetViewport().SetInputAsHandled();
            }
        }
    }

    private void UpdateHover(Vector2 mousePos)
    {
        var delta = mousePos - _center;
        float dist = delta.Length();
        // Unlimited outer reach: once past inner deadzone, flicking cursor anywhere outward stays locked on sector!
        if (dist < InnerRadius * 0.78f || _options.Count == 0)
        {
            _hoveredIndex = -1;
            return;
        }
        float step = Mathf.Tau / _options.Count;
        // Sector 0 centered at top (-PI/2)
        float start0 = -MathF.PI * 0.5f - step * 0.5f;
        float rel = Mathf.PosMod(delta.Angle() - start0, Mathf.Tau);
        int idx = Math.Clamp((int)MathF.Floor(rel / step), 0, _options.Count - 1);
        _hoveredIndex = idx;
    }

    public override void _Draw()
    {
        if (!IsOpen || _options.Count == 0) return;

        float ease = 1.0f - MathF.Pow(1.0f - _openAnim, 3.0f);
        float scale = Mathf.Lerp(0.72f, 1.0f, ease);
        float alpha = ease;
        float rIn = InnerRadius * scale;
        float rOutBase = OuterRadius * scale;

        var font = ThemeDB.FallbackFont;
        int n = _options.Count;
        float step = Mathf.Tau / n;
        float start0 = -MathF.PI * 0.5f - step * 0.5f;

        // Subtle soft shadow behind entire wheel
        DrawCircle(_center + new Vector2(0, 3), rOutBase + 6.0f, new Color(0.04f, 0.03f, 0.02f, 0.24f * alpha));

        for (int i = 0; i < n; i++)
        {
            var opt = _options[i];
            bool hovered = i == _hoveredIndex && opt.Enabled;
            float a0 = start0 + i * step + GapRad * 0.5f;
            float a1 = start0 + (i + 1) * step - GapRad * 0.5f;
            float rOut = rOutBase + (hovered ? HoverExpand * scale : 0.0f);

            var fillCol = !opt.Enabled
                ? new Color(0.14f, 0.13f, 0.12f, 0.65f * alpha)
                : hovered
                    ? new Color(opt.Accent.Darkened(0.22f), 0.94f * alpha)
                    : new Color(0.12f, 0.10f, 0.09f, 0.86f * alpha);

            var poly = BuildAnnularSector(_center, rIn, rOut, a0, a1, 18);
            DrawColoredPolygon(poly, fillCol);

            // Inner colored ink rim along each sector so each action type is immediately readable
            var rimPoly = BuildAnnularSector(_center, rIn, rIn + 4.5f * scale, a0, a1, 14);
            DrawColoredPolygon(rimPoly, new Color(opt.Enabled ? opt.Accent : new Color("#55504A"), (hovered ? 1.0f : 0.85f) * alpha));

            // Crisp parchment/gold border around wedge
            var borderCol = hovered
                ? new Color("#F5E7C8", 0.96f * alpha)
                : new Color("#B8A88C", 0.42f * alpha);
            DrawPolyline(CloseLoop(poly), borderCol, hovered ? 2.0f : 1.15f, true);

            // Label & sub-label centered along the wedge bisector
            if (font != null)
            {
                float midA = (a0 + a1) * 0.5f;
                float textR = (rIn + rOut) * 0.52f;
                var tc = _center + new Vector2(MathF.Cos(midA), MathF.Sin(midA)) * textR;

                var mainCol = opt.Enabled
                    ? (hovered ? new Color("#FFF8EA", alpha) : new Color("#EFE4CE", 0.96f * alpha))
                    : new Color("#8A8276", 0.72f * alpha);

                bool hasSub = !string.IsNullOrEmpty(opt.SubLabel);
                const int mainSize = 15;
                const int subSize = 11;
                var mSize = font.GetStringSize(opt.Label, HorizontalAlignment.Center, -1, mainSize);
                float yBase = hasSub ? tc.Y - 1.0f : tc.Y + mSize.Y * 0.30f;
                DrawString(font, new Vector2(tc.X - mSize.X * 0.5f, yBase), opt.Label, HorizontalAlignment.Left, -1, mainSize, mainCol);

                if (hasSub)
                {
                    var sSize = font.GetStringSize(opt.SubLabel, HorizontalAlignment.Center, -1, subSize);
                    var subCol = opt.Enabled
                        ? (hovered ? new Color("#FCE8C0", 0.95f * alpha) : new Color(opt.Accent.Lightened(0.32f), 0.92f * alpha))
                        : new Color("#7A7268", 0.65f * alpha);
                    DrawString(font, new Vector2(tc.X - sSize.X * 0.5f, yBase + 14.0f), opt.SubLabel, HorizontalAlignment.Left, -1, subSize, subCol);
                }
            }
        }

        // Center ink seal medallion
        float medR = MathF.Max(8.0f, rIn - 4.0f);
        DrawCircle(_center, medR, new Color(0.11f, 0.09f, 0.08f, 0.94f * alpha));
        DrawArc(_center, medR, 0.0f, Mathf.Tau, 32, new Color(_centerColor, 0.95f * alpha), 2.4f, true);

        if (font != null)
        {
            const int titleSz = 12;
            const int subSz = 10;
            var tSz = font.GetStringSize(_centerTitle, HorizontalAlignment.Center, -1, titleSz);
            DrawString(font, new Vector2(_center.X - tSz.X * 0.5f, _center.Y - 1.0f), _centerTitle,
                HorizontalAlignment.Left, -1, titleSz, new Color("#F4E9D2", alpha));
            if (!string.IsNullOrEmpty(_centerSub))
            {
                var sSz = font.GetStringSize(_centerSub, HorizontalAlignment.Center, -1, subSz);
                DrawString(font, new Vector2(_center.X - sSz.X * 0.5f, _center.Y + 13.0f), _centerSub,
                    HorizontalAlignment.Left, -1, subSz, new Color(_centerColor.Lightened(0.30f), 0.95f * alpha));
            }
        }
    }

    private static Vector2[] BuildAnnularSector(Vector2 c, float rIn, float rOut, float a0, float a1, int segs)
    {
        var pts = new Vector2[(segs + 1) * 2];
        for (int i = 0; i <= segs; i++)
        {
            float a = Mathf.Lerp(a0, a1, (float)i / segs);
            var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
            pts[i] = c + dir * rOut;
            pts[pts.Length - 1 - i] = c + dir * rIn;
        }
        return pts;
    }

    private static Vector2[] CloseLoop(Vector2[] poly)
    {
        var loop = new Vector2[poly.Length + 1];
        Array.Copy(poly, loop, poly.Length);
        loop[^1] = poly[0];
        return loop;
    }
}
