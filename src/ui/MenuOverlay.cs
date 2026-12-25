using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Main Menu &amp; Pause Menu overlay controller (backed by scenes/ui/menu_overlay.tscn).
/// Ported from src/ui/menu_overlay.gd.
/// </summary>
public partial class MenuOverlay : CanvasLayer
{
    public event Action<int> StartCampaignRequested;
    public event Action ResumeRequested;
    public event Action RestartRequested;
    public event Action VeteranCampaignRequested;
    public event Action<int> MapModeSelected;
    public event Action ReturnToMainMenuRequested;
    public event Action QuitRequested;

    private static readonly (int Id, string Title, string Desc)[] MapOptions =
    {
        (0, "无限城池战役", "侦察敌城、夺取据点，利用营地与城池补充兵力"),
        (8, "群山关隘会战（固定图）", "切削群山 + 深水浅滩争夺 + 高地俯射与守军夺高反击"),
        (6, "教学关卡一 · 绝谷伏击", "探村庄情报 → 分兵南北崖顶 → 诱悍勇敌将入峡谷交叉火力"),
        (7, "教学关卡二 · 调虎离山", "林中藏兵 + 轻骑城下诱敌出城 → 趁虚破门夺城"),
        (5, "无限野战演练", "无城池 · 右上角免费补兵，测试四种兵种"),
        (1, "攻城山谷（固定图）", "300 兵破门架梯攻城演练"),
        (2, "河谷野战（固定图）", "240 兵渡口争夺与高地交战"),
        (3, "纯平地白盒（经典）", "240 兵基础阵型与侧翼包抄测试"),
        (4, "沙盒测试场（压测）", "大兵力千人混战 · 刁钻悬崖/窄口/攻城寻路 & 自由刷兵"),
    };

    public bool IsOpen { get; private set; }
    public bool IsMainMenu { get; private set; } = true;
    public int SelectedMapMode { get; private set; }

    private Label _titleLabel;
    private Label _subtitleLabel;
    private VBoxContainer _mapBox;
    private Button _btnPrimary;
    private Button _btnRestart;
    private Button _btnGuide;
    private PanelContainer _guidePanel;
    private Button _btnMainMenu;
    private Button _btnQuit;
    private readonly List<Button> _mapButtons = new();

    public override void _Ready()
    {
        _titleLabel = GetNode<Label>("%TitleLabel");
        _subtitleLabel = GetNode<Label>("%SubtitleLabel");
        _mapBox = GetNode<VBoxContainer>("%MapBox");
        _btnPrimary = GetNode<Button>("%BtnPrimary");
        _btnRestart = GetNode<Button>("%BtnRestart");
        _btnGuide = GetNode<Button>("%BtnGuide");
        _guidePanel = GetNode<PanelContainer>("%GuidePanel");
        _btnMainMenu = GetNode<Button>("%BtnMainMenu");
        _btnQuit = GetNode<Button>("%BtnQuit");

        foreach (var opt in MapOptions)
        {
            var mb = new Button
            {
                Text = $"{opt.Title}  —  {opt.Desc}",
                Alignment = HorizontalAlignment.Left,
                CustomMinimumSize = new Vector2(0, 34),
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            int modeId = opt.Id;
            mb.Pressed += () => OnMapOptionPressed(modeId);
            _mapBox.AddChild(mb);
            _mapButtons.Add(mb);
        }

        _btnPrimary.Pressed += OnPrimaryPressed;
        _btnRestart.Pressed += () =>
        {
            if (IsMainMenu) VeteranCampaignRequested?.Invoke();
            else RestartRequested?.Invoke();
        };
        _btnGuide.Pressed += () => _guidePanel.Visible = !_guidePanel.Visible;
        _btnMainMenu.Pressed += () => ReturnToMainMenuRequested?.Invoke();
        _btnQuit.Pressed += () => QuitRequested?.Invoke();
        RefreshMapSelectionVisuals();
    }

    public void ShowMainMenu(int currentMapMode, int veteranCount = 0)
    {
        IsMainMenu = true;
        IsOpen = true;
        SelectedMapMode = currentMapMode;
        _titleLabel.Text = "征 服 者";
        _subtitleLabel.Text = "CONQUEROR · 即时可暂停俯瞰战术沙盘";
        _btnPrimary.Text = "开始战役";
        _btnRestart.Visible = veteranCount > 0;
        _btnRestart.Text = $"携军籍出征 · 城池战役（{veteranCount} 人有经验）";
        _btnMainMenu.Visible = false;
        _guidePanel.Visible = false;
        RefreshMapSelectionVisuals();
        Visible = true;
    }

    public void ShowPauseMenu(int currentMapMode)
    {
        IsMainMenu = false;
        IsOpen = true;
        SelectedMapMode = currentMapMode;
        _titleLabel.Text = "战 役 暂 停";
        _subtitleLabel.Text = "点击下方按钮继续或切换战场";
        _btnPrimary.Text = "继续战斗";
        _btnRestart.Text = "重新开始本局";
        _btnRestart.Visible = true;
        _btnMainMenu.Visible = true;
        _guidePanel.Visible = false;
        RefreshMapSelectionVisuals();
        Visible = true;
    }

    public void CloseMenu()
    {
        IsOpen = false;
        Visible = false;
    }

    private void OnMapOptionPressed(int modeId)
    {
        SelectedMapMode = modeId;
        RefreshMapSelectionVisuals();
        if (!IsMainMenu) MapModeSelected?.Invoke(modeId);
    }

    private void OnPrimaryPressed()
    {
        if (IsMainMenu) StartCampaignRequested?.Invoke(SelectedMapMode);
        else ResumeRequested?.Invoke();
    }

    private void RefreshMapSelectionVisuals()
    {
        for (int i = 0; i < _mapButtons.Count; i++)
            _mapButtons[i].Modulate = MapOptions[i].Id == SelectedMapMode ? new Color("#FFE4A3") : Colors.White;
    }
}
