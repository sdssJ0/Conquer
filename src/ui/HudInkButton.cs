using System;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Ink-brush HUD icon button with hover gold ring, active red ring, and subtle scale tween.
/// Ported from src/ui/hud_ink_button.gd.
/// </summary>
public partial class HudInkButton : Button
{
    // Keep snake_case exports matching scenes/ui/hud_overlay.tscn
    [Export] public StringName symbol { get; set; } = new();
    [Export] public float icon_size { get; set; } = 24.0f;
    [Export] public bool show_dab { get; set; }

    private Control _art;
    private TextureRect _icon;
    private TextureRect _hoverRing;
    private TextureRect _activeRing;
    private ShaderMaterial _ink;
    private Tween _motion;
    private int _drawMode = -1;
    private bool _active;

    public override void _Ready()
    {
        var empty = new StyleBoxEmpty();
        AddThemeStyleboxOverride("normal", empty);
        AddThemeStyleboxOverride("hover", empty);
        AddThemeStyleboxOverride("pressed", empty);
        AddThemeStyleboxOverride("hover_pressed", empty);
        AddThemeStyleboxOverride("disabled", empty);
        AddThemeStyleboxOverride("focus", empty);

        AddThemeColorOverride("font_color", HudInkSkin.Ivory);
        AddThemeColorOverride("font_hover_color", HudInkSkin.Ivory);
        AddThemeColorOverride("font_pressed_color", HudInkSkin.Ivory);

        _art = new Control { MouseFilter = MouseFilterEnum.Ignore };
        AddChild(_art);
        _art.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        if (show_dab)
            AddLayer(new StringName("dab_btn"), MathF.Min(CustomMinimumSize.X, CustomMinimumSize.Y) + 4.0f);
        _hoverRing = AddLayer(new StringName("ring_hover_gold"), icon_size + 15.0f);
        var hm = _hoverRing.Modulate; hm.A = 0.80f; _hoverRing.Modulate = hm;
        _activeRing = AddLayer(new StringName("ring_active_red"), icon_size + 18.0f);

        if (symbol != null && !symbol.IsEmpty)
        {
            _icon = AddLayer(symbol, icon_size);
            _ink = HudInkSkin.InkIcon(_icon);
            _icon.MoveToFront();
        }
        _hoverRing.Hide();
        _activeRing.Hide();
        Resized += () => { if (_art != null) _art.PivotOffset = Size * 0.5f; };
        _art.PivotOffset = Size * 0.5f;
    }

    public void SetInkActive(bool active)
    {
        _active = active;
        QueueRedraw();
    }

    public void set_ink_active(bool active) => SetInkActive(active);

    private TextureRect AddLayer(StringName key, float diameter)
    {
        var layer = HudInkSkin.Image(key);
        _art.AddChild(layer);
        layer.SetAnchorsAndOffsetsPreset(LayoutPreset.Center);
        layer.Position = (_art.Size - Vector2.One * diameter) * 0.5f;
        layer.Size = Vector2.One * diameter;
        return layer;
    }

    public override void _Notification(int what)
    {
        if (what != NotificationDraw || _art == null) return;
        var mode = GetDrawMode();
        bool hovered = mode == DrawMode.Hover || mode == DrawMode.HoverPressed;
        bool pressed = mode == DrawMode.Pressed || mode == DrawMode.HoverPressed;
        _hoverRing.Visible = hovered && !pressed;
        _activeRing.Visible = !Disabled && (_active || pressed);
        var am = _art.Modulate; am.A = Disabled ? 0.35f : 1.0f; _art.Modulate = am;

        int modeInt = (int)mode;
        if (modeInt == _drawMode) return;
        _drawMode = modeInt;
        _ink?.SetShaderParameter("jitter_amp", (hovered && !pressed) ? 0.8f : 0.0f);
        _motion?.Kill();
        _motion = CreateTween();
        float factor = pressed ? 0.93f : (hovered ? 1.07f : 1.0f);
        _motion.TweenProperty(_art, "scale", Vector2.One * factor, 0.045).SetTrans(Tween.TransitionType.Quad);
    }
}
