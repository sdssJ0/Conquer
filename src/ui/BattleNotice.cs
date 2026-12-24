using Godot;
using System;
using Conquerer.Sim;

namespace Conquerer.Ui;

public partial class BattleNotice : Label
{
    private readonly AudioStreamPlayer _cue = new() { VolumeDb = -18 };
    private ulong _until;
    private BattleFeedback _source;
    private int _generation;
    public bool Muted { get; private set; }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        AnchorLeft = AnchorRight = 0.5f;
        OffsetLeft = -132;
        OffsetRight = 132;
        OffsetTop = 74;
        OffsetBottom = 108;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        ThemeTypeVariation = "InkHeading";
        AddThemeFontSizeOverride("font_size", 16);
        AddThemeColorOverride("font_color", HudInkSkin.Ivory);
        AddThemeStyleboxOverride("normal", HudInkSkin.Panel("strip_tooltip", 13, 5));
        Hide();

        // A short wooden double tap with an exponential decay, generated once.
        const int rate = 22050;
        var data = new byte[rate / 4 * 2];
        for (int i = 0; i < data.Length / 2; ++i)
        {
            double t = (double)i / rate;
            bool second = t >= 0.092;
            if (second) t -= 0.092;
            double wave = Math.Sin(Math.Tau * (second ? 587 : 440) * t) * Math.Exp(-52 * t);
            short value = (short)(wave * 24000 * Math.Min(1, t * 500));
            data[2 * i] = (byte)value;
            data[2 * i + 1] = (byte)(value >> 8);
        }
        _cue.Stream = new AudioStreamWav { Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = rate, Data = data };
        AddChild(_cue);
    }

    public void ToggleSound()
    {
        Muted = !Muted;
        if (Muted) _cue.Stop();
        Present(Muted ? "战报提示音已关闭" : "战报提示音已开启", 1);
    }

    internal void Present(string message, float pitch)
    {
        Text = message;
        _until = Time.GetTicksMsec() + 1200;
        Show();
        if (!Muted && pitch > 0)
        {
            _cue.PitchScale = pitch;
            _cue.Play();
        }
    }

    public void Refresh(BattleWorld world)
    {
        var source = world.Feedback;
        if (_source != source || _generation != source.Generation)
        {
            _source = source;
            _generation = source.Generation;
            _until = 0;
            _cue.Stop();
            Hide();
        }
        if (Time.GetTicksMsec() < _until) return;
        if (!source.TryTake(world.TickCount, out var item)) { if (Visible) Hide(); return; }
        int n = item.Count;
        switch (item.Type)
        {
            case BattleFeedback.Kind.Warcry: Present($"战吼 · 鼓舞 {n} 人", 0.72f); break;
            case BattleFeedback.Kind.LostContact: Present("失去目标 · 停止追击", 0); break;
            case BattleFeedback.Kind.Suppression: Present($"箭雨压制 · 敌军 {n} 人", 0); break;
            case BattleFeedback.Kind.Veteran: Present($"{n} 人晋升老兵", 1); break;
            case BattleFeedback.Kind.Elite: Present($"{n} 人晋升精锐", 1.25f); break;
        }
    }
}
