using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Sandbox Control Panel (backed by scenes/ui/sandbox_panel.tscn).
/// Ported from src/ui/sandbox_panel.gd.
/// </summary>
public partial class SandboxPanel : CanvasLayer
{
    public event Action<int> PresetSelected;
    public event Action<int, StringName, int> SpawnRequested;
    public event Action ToggleAiRequested;
    public event Action DeployLadderRequested;
    public event Action ToggleGatesRequested;
    public event Action HealAllRequested;
    public event Action<int> ClearFactionRequested;

    private static readonly (int Id, string Label, string Tip)[] PresetButtons =
    {
        (0, "综合刁钻场", "S形双悬崖 + 双浅滩深河 + 云梯攻城一站式寻路测试"),
        (1, "窄口悬崖阵", "500蓝军起点 · 单窄渡口 + 之字双绝壁大兵力瓶颈测试"),
        (2, "双城攻防", "双堡垒对峙 · 城门/云梯/破口多路寻路与城墙交战"),
        (3, "千人平地战", "500蓝 vs 500红 · 千人级大混战 C# 并行性能压测"),
    };

    private VBoxContainer _bodyBox;
    private Button _btnCollapse;
    private Label _statusLabel;
    private GridContainer _presetGrid;
    private Button _btnAi;
    private Label _feedbackLabel;

    private readonly List<Button> _presetBtns = new();
    private bool _collapsed;
    private int _lastPresetHighlight = -1;
    private int _lastAiState = -1;
    private ulong _lastRefreshMs;
    private ulong _feedbackUntilMs;

    public override void _Ready()
    {
        _bodyBox = GetNode<VBoxContainer>("%BodyBox");
        _btnCollapse = GetNode<Button>("%BtnCollapse");
        _statusLabel = GetNode<Label>("%StatusLabel");
        _presetGrid = GetNode<GridContainer>("%PresetGrid");
        _btnAi = GetNode<Button>("%BtnAi");
        _feedbackLabel = GetNode<Label>("%FeedbackLabel");

        _btnCollapse.Pressed += () =>
        {
            _collapsed = !_collapsed;
            _bodyBox.Visible = !_collapsed;
            _btnCollapse.Text = _collapsed ? "展开" : "收起";
        };

        foreach (var p in PresetButtons)
        {
            int pid = p.Id;
            var pb = new Button
            {
                Text = p.Label,
                TooltipText = p.Tip,
                CustomMinimumSize = new Vector2(144, 26),
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            pb.Pressed += () => PresetSelected?.Invoke(pid);
            _presetGrid.AddChild(pb);
            _presetBtns.Add(pb);
        }

        GetNode<Button>("%BtnBlueSpear").Pressed += () => SpawnRequested?.Invoke(0, UnitDefs.Spearman, 50);
        GetNode<Button>("%BtnRedSpear").Pressed += () => SpawnRequested?.Invoke(1, UnitDefs.Spearman, 50);
        GetNode<Button>("%BtnBlueCav").Pressed += () => SpawnRequested?.Invoke(0, UnitDefs.Cavalry, 50);
        GetNode<Button>("%BtnRedCav").Pressed += () => SpawnRequested?.Invoke(1, UnitDefs.Cavalry, 50);
        GetNode<Button>("%BtnBlueInf50").Pressed += () => SpawnRequested?.Invoke(0, UnitDefs.Infantry, 50);
        GetNode<Button>("%BtnBlueInf100").Pressed += () => SpawnRequested?.Invoke(0, UnitDefs.Infantry, 100);
        GetNode<Button>("%BtnBlueArc50").Pressed += () => SpawnRequested?.Invoke(0, UnitDefs.Archer, 50);
        GetNode<Button>("%BtnRedInf50").Pressed += () => SpawnRequested?.Invoke(1, UnitDefs.Infantry, 50);
        GetNode<Button>("%BtnRedInf100").Pressed += () => SpawnRequested?.Invoke(1, UnitDefs.Infantry, 100);
        GetNode<Button>("%BtnRedArc50").Pressed += () => SpawnRequested?.Invoke(1, UnitDefs.Archer, 50);

        _btnAi.Pressed += () => ToggleAiRequested?.Invoke();
        GetNode<Button>("%BtnLadder").Pressed += () => DeployLadderRequested?.Invoke();
        GetNode<Button>("%BtnGate").Pressed += () => ToggleGatesRequested?.Invoke();
        GetNode<Button>("%BtnHeal").Pressed += () => HealAllRequested?.Invoke();
        GetNode<Button>("%BtnClearRed").Pressed += () => ClearFactionRequested?.Invoke(1);
        GetNode<Button>("%BtnClearAll").Pressed += () => ClearFactionRequested?.Invoke(-1);
    }

    public void ShowFeedback(string msg)
    {
        if (_feedbackLabel == null) return;
        _feedbackLabel.Text = msg;
        _feedbackLabel.Visible = true;
        _feedbackUntilMs = Time.GetTicksMsec() + 2600;
    }

    public void UpdatePanel(BattleWorld world, bool force = false)
    {
        if (world == null || !world.IsSandboxMode) { Visible = false; return; }
        if (!Visible) { Visible = true; force = true; }

        ulong nowMs = Time.GetTicksMsec();
        if (_feedbackLabel.Visible && nowMs > _feedbackUntilMs) _feedbackLabel.Visible = false;

        if (_lastPresetHighlight != world.SandboxPresetId)
        {
            _lastPresetHighlight = world.SandboxPresetId;
            for (int i = 0; i < _presetBtns.Count; i++)
                _presetBtns[i].Modulate = PresetButtons[i].Id == world.SandboxPresetId ? new Color("#FFE4A3") : Colors.White;
        }

        int aiInt = world.AiEnabled ? 1 : 0;
        if (_lastAiState != aiInt)
        {
            _lastAiState = aiInt;
            _btnAi.Text = world.AiEnabled ? "AI: 开" : "AI: 关";
            _btnAi.Modulate = world.AiEnabled ? new Color("#FFE4A3") : Colors.White;
        }

        if (!force && nowMs - _lastRefreshMs < 250) return;
        _lastRefreshMs = nowMs;

        int activeSq = 0;
        foreach (var sq in world.Squads)
            if (world.GetSquadAliveCount(sq.Id) > 0) activeSq++;
        string txt = $"总兵力: {world.AliveCount} (蓝{world.BlueAlive}/红{world.RedAlive}) · {activeSq}编队";
        if (_statusLabel.Text != txt) _statusLabel.Text = txt;
    }
}
