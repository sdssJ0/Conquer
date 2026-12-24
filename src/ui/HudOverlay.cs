using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Render;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Tactical HUD Overlay controller (backed by scenes/ui/hud_overlay.tscn).
/// Ported from src/ui/hud_overlay.gd.
/// </summary>
public partial class HudOverlay : CanvasLayer
{
    public event Action TogglePauseRequested;
    public event Action<float> SpeedSelected;
    public event Action MenuRequested;
    public event Action FocusArmyRequested;
    public event Action FocusEnemyFortRequested;
    public event Action CycleMapRequested;
    public event Action<StringName> TestReinforceRequested;
    public event Action CycleTimeRequested;
    public event Action CycleSeasonRequested;
    public event Action CycleWeatherRequested;
    public event Action ToggleLighting3DRequested;
    private Button _btnLighting3D;
    public event Action<Vector2> MinimapFocusRequested;
    public event Action<Vector2> MinimapMoveRequested;
    public event Action EventDialogOpened;
    public event Action EventDialogClosed;
    public event Action UiTickRequested;

    public bool IsEventDialogOpen => _eventDialog != null && _eventDialog.IsOpen;
    public bool IsRadialMenuOpen => _radialMenu != null && _radialMenu.IsOpen;

    private static readonly Dictionary<StringName, string> ReinforceLabels = new()
    {
        [UnitDefs.Infantry] = "补步兵",
        [UnitDefs.Archer] = "补弓兵",
        [UnitDefs.Spearman] = "补长枪兵",
        [UnitDefs.Cavalry] = "补骑兵",
    };

    private static readonly string[] BearingDirs = { "东", "东南", "南", "西南", "西", "西北", "北", "东北" };

    private CommandController _commandController;
    private MinimapControl _minimap;
    private RadialMenuControl _radialMenu;
    private InkEventDialog _eventDialog;
    private Label _reputationLabel;
    private int _lastReputationVer = -1;

    private readonly BattleNotice _notice = new();
    public void ShowRosterNotice(BattleWorld world, string text)
    {
        _notice.Refresh(world);
        _notice.Present(text, 0);
    }

    public void ToggleNoticeSound() => _notice.ToggleSound();
    private Control _root;
    private Label _topPrimaryLabel;
    private Label _topRedLabel;
    private Label _topEconLabel;
    private Label _grainLabel;
    private Label _topMetaLabel;
    private Label _topGpuLabel;

    // Bottom-Right Collapsible Leisure Affairs Folder (auto-hides during military emergencies)
    private sealed class LeisureAffairItem
    {
        public string Id;
        public string Title;
        public string Sub;
        public Action OnOpen;
    }
    private PanelContainer _leisureFolderPanel;
    private Button _leisureToggleBtn;
    private VBoxContainer _leisureBody;
    private Label _leisureSummaryLabel;
    private VBoxContainer _leisureItemsBox;
    private bool _leisureExpanded;
    private bool _leisureDirty = true;
    private readonly List<LeisureAffairItem> _leisureAffairs = new();
    private ulong _lastLeisureRefreshMs;

    private Button _btnPause;
    private Button _btnSpd05;
    private Button _btnSpd10;
    private Button _btnSpd20;
    private Button _btnMenu;
    private PanelContainer _testReinforcePanel;
    private readonly Dictionary<StringName, Button> _testReinforceButtons = new();

    private Label _selTitleLabel;
    private Button _btnToggleMode;
    private Button _btnTight;
    private Button _btnLoose;
    private Button _btnSplit;
    private Button _btnMerge;
    private Button _btnForm;
    private Button _btnLadder;
    private Button _btnPatrol;
    private Button _btnGuard;
    private Button _btnRest;
    private Button _btnStop;
    private Button _btnWarcry;
    private Button _btnSplitBrush;
    private Button _btnSplitPresetNext;
    private Button _btnCurvePaint;
    private Button _btnFormLine;
    private Button _btnFormCrane;
    private Button _btnFormWedge;
    private Button _btnFormCircle;
    private Button _btnPolicy;
    private readonly Button[] _groupBtns = new Button[4];
    private BattleWorld _boundWorld;
    private Button _btnSelectAll;
    private Button _btnFocusArmy;
    private Button _btnFocusFort;
    private Button _btnCycleMap;

    private Label _terrainTitleLabel;
    private PanelContainer _selectionCard;
    private TextureProgressBar _morale;
    private TextureProgressBar _staminaBar;
    private TextureProgressBar _sanityBar;
    private Label _moraleStateLabel;
    private Label _staminaStateLabel;
    private Label _sanityStateLabel;
    private PanelContainer _diagnostics;
    private Control _strength;
    private TextureRect _strengthBlue;
    private TextureRect _strengthRed;
    private TextureRect _strengthFrame;
    private TextureRect _armyIcon;
    private TextureRect _coinIcon;
    private TextureRect _selectionIcon;
    private TextureRect _elevationIcon;
    private Control _heightControl;

    private PanelContainer _tooltip;
    private Label _tooltipTitle;
    private Label _tooltipBody;
    private Timer _hoverTimer;
    private Control _hoverTarget;
    private Tween _tooltipMotion;
    private Tween _selectionMotion;
    private bool _hasSelection;

    private float _strengthFraction = 0.5f;
    private float _lastSpeedHighlight = -1.0f;
    private int _lastSoldierModeHighlight = -1;
    private Color _lastTerrainColor = new(0, 0, 0, 0);
    private ulong _lastTelemetryMs;
    private Label _envClockLabel;
    private string _lastClockText = string.Empty;

    public override void _Ready()
    {
        Layer = 10;
        _root = GetNode<Control>("Root");
        _root.AddChild(_notice);
        _topPrimaryLabel = GetNode<Label>("%TopPrimaryLabel");
        _topRedLabel = GetNode<Label>("%TopRedLabel");
        _topEconLabel = GetNode<Label>("%TopEconLabel");
        _topMetaLabel = GetNode<Label>("%TopMetaLabel");
        _topGpuLabel = GetNode<Label>("%TopGpuLabel");

        _btnPause = GetNode<Button>("%BtnPause");
        _btnSpd05 = GetNode<Button>("%BtnSpd05");
        _btnSpd10 = GetNode<Button>("%BtnSpd10");
        _btnSpd20 = GetNode<Button>("%BtnSpd20");
        _btnMenu = GetNode<Button>("%BtnMenu");
        _testReinforcePanel = GetNode<PanelContainer>("%TestReinforcePanel");
        _testReinforceButtons[UnitDefs.Infantry] = GetNode<Button>("%BtnTestInfantry");
        _testReinforceButtons[UnitDefs.Archer] = GetNode<Button>("%BtnTestArcher");
        _testReinforceButtons[UnitDefs.Spearman] = GetNode<Button>("%BtnTestSpear");
        _testReinforceButtons[UnitDefs.Cavalry] = GetNode<Button>("%BtnTestCavalry");

        _selTitleLabel = GetNode<Label>("%SelTitleLabel");
        _btnToggleMode = GetNode<Button>("%BtnToggleMode");
        _btnTight = GetNode<Button>("%BtnTight");
        _btnLoose = GetNode<Button>("%BtnLoose");
        _btnSplit = GetNode<Button>("%BtnSplit");
        _btnMerge = GetNode<Button>("%BtnMerge");
        _btnForm = GetNode<Button>("%BtnForm");
        _btnLadder = GetNode<Button>("%BtnLadder");
        _btnSelectAll = GetNode<Button>("%BtnSelectAll");
        _btnFocusArmy = GetNode<Button>("%BtnFocusArmy");
        _btnFocusFort = GetNode<Button>("%BtnFocusFort");
        _btnCycleMap = GetNode<Button>("%BtnCycleMap");

        _terrainTitleLabel = GetNode<Label>("%TerrainTitleLabel");
        _selectionCard = GetNode<PanelContainer>("%SelectionCard");
        _morale = GetNode<TextureProgressBar>("%Morale");
        _diagnostics = GetNode<PanelContainer>("%Diagnostics");
        _strength = GetNode<Control>("%Strength");
        _strengthBlue = GetNode<TextureRect>("%StrengthBlue");
        _strengthRed = GetNode<TextureRect>("%StrengthRed");
        _strengthFrame = GetNode<TextureRect>("%StrengthFrame");
        _armyIcon = GetNode<TextureRect>("%ArmyIcon");
        _coinIcon = GetNode<TextureRect>("%CoinIcon");
        _selectionIcon = GetNode<TextureRect>("%SelectionIcon");
        _elevationIcon = GetNode<TextureRect>("%ElevationIcon");
        _heightControl = GetNode<Control>("%Height");

        ApplyBrushSkin();

        _btnPause.Pressed += () => TogglePauseRequested?.Invoke();
        _btnSpd05.Pressed += () => SpeedSelected?.Invoke(0.5f);
        _btnSpd10.Pressed += () => SpeedSelected?.Invoke(1.0f);
        _btnSpd20.Pressed += () => SpeedSelected?.Invoke(2.0f);
        _btnMenu.Pressed += () => MenuRequested?.Invoke();
        foreach (var kv in _testReinforceButtons)
        {
            var ut = kv.Key;
            kv.Value.Pressed += () => TestReinforceRequested?.Invoke(ut);
        }

        _btnToggleMode.Pressed += () => _commandController?.ActionToggleSelectionMode();
        _btnTight.Pressed += () => _commandController?.ActionDensityTighter();
        _btnLoose.Pressed += () => _commandController?.ActionDensityLooser();
        _btnSplit.Pressed += () => _commandController?.ActionSplitSelected();
        _btnMerge.Pressed += () => _commandController?.ActionMergeSelected();
        _btnForm.Pressed += () => _commandController?.ActionFormSquadInPlace();
        _btnLadder.Pressed += () => _commandController?.ActionDeployLadders();
        _btnSelectAll.Pressed += () => _commandController?.ActionSelectAllPlayerSquads();
        _btnFocusArmy.Pressed += () => FocusArmyRequested?.Invoke();
        _btnFocusFort.Pressed += () => FocusEnemyFortRequested?.Invoke();
        _btnCycleMap.Pressed += () => CycleMapRequested?.Invoke();

        CreateStandingOrderButtons();
        CreateGrandTacticsBar();
        CreateEnvClockBar();
        CreateMinimap();
        CreateLeisureFolder();
        CreateCampaignOverlays();
    }

    private void CreateCampaignOverlays()
    {
        // Dedicated Grain label beside Silver Coins + Reputation cleanly on its own compact bottom line (never clips!)
        var econParent = _topEconLabel?.GetParent();
        if (econParent != null)
        {
            _grainLabel = new Label
            {
                Text = "粮0",
                MouseFilter = Control.MouseFilterEnum.Stop,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _grainLabel.AddThemeFontSizeOverride("font_size", 15);
            _grainLabel.AddThemeColorOverride("font_color", new Color("#E9C25C"));
            econParent.AddChild(_grainLabel);
            RegisterHint(_grainLabel, "全军存粮", "随军辎重车与己方城池总存粮；部队持续消耗粮草，需靠农桑粮村发车或购粮/劫粮补给。");
        }

        var topStack = GetNodeOrNull<VBoxContainer>("Root/TopLeftPanel/Stack");
        if (topStack != null)
        {
            _reputationLabel = new Label
            {
                Text = "威18 仁+10",
                MouseFilter = Control.MouseFilterEnum.Stop,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _reputationLabel.AddThemeFontSizeOverride("font_size", 12);
            _reputationLabel.AddThemeColorOverride("font_color", new Color("#E7D6B0"));
            topStack.AddChild(_reputationLabel);
            RegisterHint(_reputationLabel, "声望与随军后勤", "威望决定谈判话语权与募兵资格；仁义/恶名影响各方态度；后勤民夫加速休整并提升兵力上限。");
        }

        _radialMenu = new RadialMenuControl();
        _radialMenu.HoverTick += () => UiTickRequested?.Invoke();
        _root.AddChild(_radialMenu);

        _eventDialog = new InkEventDialog();
        _eventDialog.Opened += () => EventDialogOpened?.Invoke();
        _eventDialog.Closed += () => EventDialogClosed?.Invoke();
        _root.AddChild(_eventDialog);
    }

    public void CloseCampaignModals()
    {
        _radialMenu?.Close(false);
        _eventDialog?.Close();
        _leisureExpanded = false;
        if (_leisureBody != null) _leisureBody.Visible = false;
    }

    public void ClearLeisureAffairs()
    {
        _leisureAffairs.Clear();
        _leisureExpanded = false;
        _leisureDirty = true;
        _lastTelemetryMs = 0;
        if (_leisureBody != null) _leisureBody.Visible = false;
    }

    public void QueueLeisureAffair(string id, string title, string subtitle, Action onOpen)
    {
        if (string.IsNullOrEmpty(title) || onOpen == null) return;
        for (int i = 0; i < _leisureAffairs.Count; i++)
            if (_leisureAffairs[i].Id == id) return;
        if (_leisureAffairs.Count >= 6) _leisureAffairs.RemoveAt(0);
        _leisureAffairs.Add(new LeisureAffairItem { Id = id, Title = title, Sub = subtitle ?? string.Empty, OnOpen = onOpen });
        _leisureDirty = true;
    }

    private void CreateLeisureFolder()
    {
        _leisureFolderPanel = new PanelContainer
        {
            Name = "LeisureFolderPanel",
            AnchorLeft = 1.0f,
            AnchorRight = 1.0f,
            AnchorTop = 1.0f,
            AnchorBottom = 1.0f,
            OffsetLeft = -246.0f,
            OffsetRight = -14.0f,
            OffsetTop = -156.0f,
            OffsetBottom = -120.0f,
            GrowHorizontal = Control.GrowDirection.Begin,
            GrowVertical = Control.GrowDirection.Begin,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _leisureFolderPanel.AddThemeStyleboxOverride("panel", HudInkSkin.Panel(new StringName("dab_squad"), 10.0f, 8.0f));
        _root.AddChild(_leisureFolderPanel);

        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 6);
        _leisureFolderPanel.AddChild(stack);

        _leisureToggleBtn = new HudInkButton
        {
            Text = "▸ 闲暇事宜",
            CustomMinimumSize = new Vector2(204.0f, 30.0f),
            FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        _leisureToggleBtn.AddThemeFontSizeOverride("font_size", 13);
        _leisureToggleBtn.Pressed += () =>
        {
            _leisureExpanded = !_leisureExpanded;
            _leisureDirty = true;
            UiTickRequested?.Invoke();
            RefreshLeisureFolderContent(_boundWorld);
        };
        stack.AddChild(_leisureToggleBtn);
        RegisterHint(_leisureToggleBtn, "军务卷宗 · 闲暇事宜", "收纳非紧急乡野商旅、流民与后勤简报；战事紧急时自动隐藏以免遮挡视野。");

        _leisureBody = new VBoxContainer { Visible = false };
        _leisureBody.AddThemeConstantOverride("separation", 5);
        stack.AddChild(_leisureBody);

        _leisureSummaryLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(204.0f, 0.0f),
        };
        _leisureSummaryLabel.AddThemeFontSizeOverride("font_size", 12);
        _leisureSummaryLabel.AddThemeColorOverride("font_color", new Color("#DFD1B4"));
        _leisureBody.AddChild(_leisureSummaryLabel);

        _leisureItemsBox = new VBoxContainer();
        _leisureItemsBox.AddThemeConstantOverride("separation", 4);
        _leisureBody.AddChild(_leisureItemsBox);
    }

    public static bool IsPlayerInMilitaryEmergency(BattleWorld world)
    {
        if (world == null) return false;
        if (world.Couriers != null && world.Couriers.HasRecentDangerAlert(world, 6.0f)) return true;
        var k = world.Kernel;
        float now = world.SimTime;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction != FactionDefs.Player || !sq.SimActive || sq.IsDeserter || sq.IsCourier) continue;
            if (sq.EnemyWithinMelee || (now - sq.LastUnderArrowFireAt) <= 6.0f) return true;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                if (k.EngagedIdArr[sid] >= 0 || (k.LastCombatTimeArr[sid] > 0.0f && (now - k.LastCombatTimeArr[sid]) <= 6.0f))
                    return true;
            }
        }
        return false;
    }

    private void UpdateLeisureFolder(BattleWorld world)
    {
        if (_leisureFolderPanel == null || world == null) return;
        bool emergency = IsPlayerInMilitaryEmergency(world) || world.IsSandboxMode;
        if (emergency)
        {
            if (_leisureFolderPanel.Visible)
            {
                _leisureExpanded = false;
                if (_leisureBody != null) _leisureBody.Visible = false;
                _leisureFolderPanel.Visible = false;
            }
            return;
        }

        if (!_leisureFolderPanel.Visible)
        {
            _leisureFolderPanel.Visible = true;
            _leisureDirty = true;
        }

        ulong nowMs = Time.GetTicksMsec();
        if (_leisureDirty || (_leisureExpanded && nowMs - _lastLeisureRefreshMs >= 600) || nowMs - _lastLeisureRefreshMs >= 1500)
        {
            _lastLeisureRefreshMs = nowMs;
            RefreshLeisureFolderContent(world);
        }
    }

    private void RefreshLeisureFolderContent(BattleWorld world)
    {
        _leisureDirty = false;
        if (_leisureToggleBtn == null || _leisureBody == null || world == null) return;

        int pendingCnt = _leisureAffairs.Count;
        string arrow = _leisureExpanded ? "▾" : "▸";
        string cntTag = pendingCnt > 0 ? $" ({pendingCnt}件待议)" : " · 后勤简报";
        _leisureToggleBtn.Text = $"{arrow} 闲暇事宜{cntTag}";
        _leisureBody.Visible = _leisureExpanded;

        if (!_leisureExpanded) return;

        int grainVil = 0, totalVil = 0;
        if (world.Villages != null)
        {
            foreach (var v in world.Villages.Villages)
            {
                if (!v.Discovered || v.State == VillageState.Razed) continue;
                totalVil++;
                if (v.Kind == VillageKind.Grain) grainVil++;
            }
        }
        var bag = world.GrainLogistics?.GetPlayerBaggageTrain(world);
        string bagStr = bag != null ? $"随军粮车 {bag.CarriedGrain:F0}/{bag.MaxCarriedGrain:F0}" : "随军粮车已失";
        _leisureSummaryLabel.Text = $"{bagStr}\n已探村庄 {totalVil} 座（粮村 {grainVil}） · 军法：{DisciplineSystem.PolicyNameCn(world.Discipline.PlayerPolicy)}";

        foreach (Node ch in _leisureItemsBox.GetChildren()) ch.QueueFree();

        // Queued non-urgent world events (clickable when player is free)
        for (int i = 0; i < _leisureAffairs.Count; i++)
        {
            var item = _leisureAffairs[i];
            var btn = new HudInkButton
            {
                Text = $"• {item.Title}",
                CustomMinimumSize = new Vector2(204.0f, 28.0f),
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
                TooltipText = item.Sub,
            };
            btn.AddThemeFontSizeOverride("font_size", 12);
            btn.Pressed += () =>
            {
                _leisureAffairs.Remove(item);
                _leisureExpanded = false;
                _leisureDirty = true;
                RefreshLeisureFolderContent(world);
                item.OnOpen?.Invoke();
            };
            _leisureItemsBox.AddChild(btn);
        }

        // Always-available leisure quick action: Select Baggage Train
        if (bag != null)
        {
            var bagBtn = new HudInkButton
            {
                Text = "定位随军辎重粮车",
                CustomMinimumSize = new Vector2(204.0f, 26.0f),
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            bagBtn.AddThemeFontSizeOverride("font_size", 12);
            bagBtn.Pressed += () =>
            {
                _commandController?.SelectSingle(bag.Id);
                MinimapFocusRequested?.Invoke(world.GetSquadCentroid(bag.Id));
            };
            _leisureItemsBox.AddChild(bagBtn);
        }
    }

    public void OpenArmyRadialMenu(BattleWorld world, CommandController cc, int targetSquadId, Vector2 worldPos, Vector2 screenPos)
    {
        if (world == null || _radialMenu == null) return;
        var ctx = ParleySystem.Evaluate(world, targetSquadId);
        if (ctx == null) return;

        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        bool hasSelected = cc != null && cc.SelectedSquadIds.Count > 0;
        var selCopy = cc != null ? new List<int>(cc.SelectedSquadIds) : new List<int>();
        string relStr = DiplomacySystem.RelationLabelCn(ctx.Relation);

        void Notify(string msg)
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        }

        string atkSub = !hasSelected ? "需先选兵"
            : ctx.Relation == DiplomaticRelation.Hostile ? "全军接战"
            : (ctx.Relation == DiplomaticRelation.Neutral ? "宣战突袭" : "背约攻击");

        var opts = new List<RadialMenuControl.Option>(5)
        {
            new()
            {
                Id = "attack",
                Label = "进攻",
                SubLabel = atkSub,
                Accent = new Color("#C84032"),
                Enabled = hasSelected,
                Callback = () =>
                {
                    var res = ParleySystem.ExecuteAttack(world, selCopy, targetSquadId, worldPos);
                    Notify(res.NoticeCn);
                },
            },
            new()
            {
                Id = "parley",
                Label = "谈判",
                SubLabel = $"筹码 {ctx.Leverage:+0;-0;0}",
                Accent = new Color("#D4A24C"),
                Enabled = true,
                Callback = () => _eventDialog?.OpenParley(world, ctx, selCopy, worldPos, Notify),
            },
            new()
            {
                Id = "gift",
                Label = "赠银",
                SubLabel = $"{ctx.GiftCost:F0} 银",
                Accent = new Color("#C98C3E"),
                Enabled = coin >= ctx.GiftCost,
                Callback = () => Notify(ParleySystem.ExecuteGift(world, targetSquadId).NoticeCn),
            },
        };

        if (ctx.Relation == DiplomaticRelation.Hostile)
        {
            opts.Add(new RadialMenuControl.Option
            {
                Id = "truce",
                Label = "停战",
                SubLabel = $"{ctx.TruceCost:F0}银·{ctx.TruceChance * 100.0f:F0}%",
                Accent = new Color("#5CA87E"),
                Enabled = coin >= ctx.TruceCost,
                Callback = () => Notify(ParleySystem.ExecuteTruce(world, targetSquadId).NoticeCn),
            });
        }
        else if (ctx.Relation != DiplomaticRelation.Allied)
        {
            opts.Add(new RadialMenuControl.Option
            {
                Id = "ally",
                Label = "结盟",
                SubLabel = $"{ctx.AllyCost:F0}银·{ctx.AllyChance * 100.0f:F0}%",
                Accent = new Color("#4F9BC4"),
                Enabled = coin >= ctx.AllyCost,
                Callback = () => Notify(ParleySystem.ExecuteAlly(world, targetSquadId).NoticeCn),
            });
        }

        if (ctx.Relation != DiplomaticRelation.Allied)
        {
            bool preferSurrender = ctx.CanDemandSurrender && ctx.SurrenderChance >= 0.20f;
            opts.Add(preferSurrender
                ? new RadialMenuControl.Option
                {
                    Id = "surrender",
                    Label = "劝降",
                    SubLabel = $"成率 {ctx.SurrenderChance * 100.0f:F0}%",
                    Accent = new Color("#E3B448"),
                    Enabled = true,
                    Callback = () => Notify(ParleySystem.ExecuteDemandSurrender(world, targetSquadId).NoticeCn),
                }
                : new RadialMenuControl.Option
                {
                    Id = "extort",
                    Label = "勒索",
                    SubLabel = $"+{ctx.ExtortYield:F0}银·{ctx.ExtortChance * 100.0f:F0}%",
                    Accent = new Color("#C4723B"),
                    Enabled = true,
                    Callback = () => Notify(ParleySystem.ExecuteExtort(world, targetSquadId).NoticeCn),
                });
        }

        _radialMenu.Open(screenPos, ctx.FactionName, $"{relStr} · {ctx.TargetStrength}人", FactionDefs.GetColor(ctx.Faction), opts);
    }

    public void OpenPrisonerDialog(BattleWorld world, ParleySystem.PendingPrisonerEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenPrisoners(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenRefugeeDialog(BattleWorld world, WorldEventSystem.RefugeeEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenRefugeeEvent(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenCollusionDialog(BattleWorld world, CommandController cc, WorldEventSystem.ActiveCollusion c)
    {
        if (world == null || c == null || _eventDialog == null || _eventDialog.IsOpen) return;
        var selCopy = cc != null ? new List<int>(cc.SelectedSquadIds) : new List<int>();
        _eventDialog.OpenCollusionWitnessed(world, c, selCopy, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenStragglerDialog(BattleWorld world, WorldEventSystem.StragglerEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenStragglerEvent(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenWinterFamineDialog(BattleWorld world, WorldEventSystem.WinterFamineEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenWinterFamineEvent(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenCapturedDispatchDialog(BattleWorld world, CourierSystem.CapturedDispatchEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenCapturedDispatch(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenCastleTurncoatDialog(BattleWorld world, WorldEventSystem.CastleTurncoatEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenCastleTurncoat(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenFieldMerchantDialog(BattleWorld world, WorldEventSystem.FieldMerchantEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenFieldMerchant(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenCampNightDialog(BattleWorld world, WorldEventSystem.CampNightEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenCampNight(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenGeneralChallengeDialog(BattleWorld world, WorldEventSystem.GeneralChallengeEvent ev)
    {
        if (world == null || ev == null || _eventDialog == null || _eventDialog.IsOpen) return;
        _eventDialog.OpenGeneralChallenge(world, ev, msg =>
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        });
    }

    public void OpenGameOverDialog(BattleWorld world, GeneralSystem.GeneralInstance gen, Action onRestart, Action onMainMenu)
    {
        if (world == null || _eventDialog == null) return;
        _radialMenu?.Close();
        if (_eventDialog.IsOpen) _eventDialog.Close();
        _eventDialog.OpenGameOver(gen?.Name ?? "主帅", world, onRestart, onMainMenu);
    }

    public void OpenVillageRadialMenu(BattleWorld world, CommandController cc, int villageId, Vector2 worldPos, Vector2 screenPos)
    {
        if (world?.Villages == null || _radialMenu == null) return;
        var v = world.Villages.GetVillage(villageId);
        if (v == null) return;

        float effOp = world.Villages.EffectiveOpinion(world, v);
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        var selCopy = cc != null ? new List<int>(cc.SelectedSquadIds) : new List<int>();
        bool notRazed = v.State != VillageState.Razed;

        void Notify(string msg)
        {
            if (!string.IsNullOrEmpty(msg)) ShowRosterNotice(world, msg);
        }

        float intelCost = effOp >= 30.0f ? 0.0f : 25.0f;
        float logCost = effOp >= 35.0f ? 0.0f : 25.0f;
        float buyGrainQty = v.GrainStock >= 30.0f ? MathF.Min(160.0f, v.GrainStock * 0.72f) : 0.0f;
        float buyGrainCost = buyGrainQty > 0.0f
            ? MathF.Round(MathF.Max(12.0f, buyGrainQty * 0.16f * Math.Clamp(1.0f - effOp * 0.004f, 0.65f, 1.25f)))
            : 0.0f;
        string recruitPerk = v.Kind switch
        {
            VillageKind.Pasture => "牧马·骑兵-20%",
            VillageKind.Smithy => "铁匠·步兵精锻",
            VillageKind.Hunter => "猎村·弓手老练",
            _ => $"人口 {v.Population}",
        };

        var opts = new List<RadialMenuControl.Option>(6)
        {
            new()
            {
                Id = "recruit",
                Label = "募兵",
                SubLabel = !notRazed ? "已焦土" : (v.Population < 10 ? "人口不足" : (effOp < -15.0f ? "民心抵触" : recruitPerk)),
                Accent = new Color("#5CA87E"),
                Enabled = notRazed && v.Population >= 10 && effOp >= -15.0f,
                Callback = () => _eventDialog?.OpenVillageRecruit(world, v, Notify),
            },
            new()
            {
                Id = "buy_grain",
                Label = "购粮",
                SubLabel = !notRazed ? "已焦土" : (v.GrainStock < 30.0f ? $"余粮不足({(int)v.GrainStock})" : (effOp < -15.0f ? "村老拒售" : $"{buyGrainCost:F0}银 买{buyGrainQty:F0}粮")),
                Accent = new Color("#E6BC54"),
                Enabled = notRazed && v.GrainStock >= 30.0f && effOp >= -15.0f && coin >= buyGrainCost,
                Callback = () => Notify(world.Villages.BuyGrainFromVillage(world, v).NoticeCn),
            },
            new()
            {
                Id = "logistics",
                Label = "征后勤",
                SubLabel = !notRazed ? "已焦土" : (logCost <= 0.0f ? "免费 +5民夫" : $"{logCost:F0}银 +5民夫"),
                Accent = new Color("#D4A24C"),
                Enabled = notRazed && v.Population >= 6 && effOp >= -20.0f && coin >= logCost,
                Callback = () => Notify(world.Villages.ConscriptLogistics(world, v).NoticeCn),
            },
            new()
            {
                Id = "intel",
                Label = "探情报",
                SubLabel = !notRazed ? "无人" : (intelCost <= 0.0f ? "乡老免费报" : $"{intelCost:F0} 银"),
                Accent = new Color("#4F9BC4"),
                Enabled = notRazed && coin >= intelCost,
                Callback = () =>
                {
                    var res = world.Villages.GatherIntel(world, v);
                    if (res.Success && _eventDialog != null)
                        _eventDialog.OpenIntelReport($"村中探报 · {v.NameCn}", "敌将性格与战局建言", res.NoticeCn, Notify);
                    else
                        Notify(res.NoticeCn);
                },
            },
            new()
            {
                Id = "plunder",
                Label = "劫掠",
                SubLabel = v.State == VillageState.Plundered ? "已劫掠" : (!notRazed ? "已焦土" : "掠银掠粮·仁义-18"),
                Accent = new Color("#C97834"),
                Enabled = notRazed && v.State != VillageState.Plundered,
                Callback = () => Notify(world.Villages.PlunderVillage(world, v).NoticeCn),
            },
            new()
            {
                Id = "raze",
                Label = "屠村",
                SubLabel = notRazed ? "焦土断供·恶名剧增" : "已是废墟",
                Accent = new Color("#C83A2E"),
                Enabled = notRazed,
                Callback = () => Notify(world.Villages.RazeVillage(world, v, selCopy).NoticeCn),
            },
        };

        var medCol = v.State == VillageState.UnderRaid ? new Color("#D94A38")
            : (v.State == VillageState.Razed ? new Color("#7A7268") : new Color("#E0BD70"));
        string kindCn = VillageSystem.KindNameCn(v.Kind);
        string sub = v.State == VillageState.Razed ? $"{kindCn} · 已焦土"
            : (v.State == VillageState.UnderRaid ? $"遇袭! {kindCn} · 粮{(int)v.GrainStock}" : $"{kindCn} · 粮{(int)v.GrainStock} · 好感{effOp:+0;-0;0}");
        _radialMenu.Open(screenPos, v.NameCn, sub, medCol, opts);
    }

    public void OpenDeserterRadialMenu(BattleWorld world, CommandController cc, int deserterSquadId, Vector2 screenPos)
    {
        if (world == null || cc == null || _radialMenu == null) return;
        var sq = world.GetSquad(deserterSquadId);
        if (sq == null || !sq.IsDeserter) return;
        int alive = world.GetSquadAliveCount(deserterSquadId);
        if (alive <= 0) return;

        var opts = new List<RadialMenuControl.Option>(2)
        {
            new()
            {
                Id = "execute_deserter",
                Label = "追捕·正法",
                SubLabel = $"士气+{DisciplineSystem.ExecutionMoraleBoost:0} · {DisciplineSystem.ExecutionNoDesertSec:0}s禁逃 · 仁义{DisciplineSystem.ExecutionAlignmentCost:0}",
                Accent = new Color("#C83A2E"),
                Enabled = true,
                Callback = () => cc.ActionChaseDeserter(deserterSquadId, execute: true),
            },
            new()
            {
                Id = "rally_deserter",
                Label = "追捕·押回",
                SubLabel = $"押回归队 · 士气+{DisciplineSystem.RallyMoraleBoost:0}",
                Accent = new Color("#5CA87E"),
                Enabled = true,
                Callback = () => cc.ActionChaseDeserter(deserterSquadId, execute: false),
            },
        };
        _radialMenu.Open(screenPos, $"我军逃兵 ({alive}人)", "需派忠军实追擒获", new Color("#E89B3C"), opts);
    }

    public void OpenOwnSquadRadialMenu(BattleWorld world, CommandController cc, int squadId, Vector2 screenPos)
    {
        if (world == null || cc == null || _radialMenu == null) return;
        var sq = world.GetSquad(squadId);
        if (sq == null || sq.Faction != FactionDefs.Player || sq.IsDeserter) return;
        int alive = world.GetSquadAliveCount(squadId);
        if (alive <= 0) return;

        // Ensure clicked squad is selected (preserving multi-selection if already part of it)
        if (!cc.SelectedSquadIds.Contains(squadId))
            cc.SelectSingle(squadId);

        bool isArcher = sq.UnitType == UnitDefs.Archer;
        bool isMixed = sq.UnitType == UnitDefs.Mixed || cc.SelectedSquadIds.Count > 1;
        string unitCn = sq.UnitType == UnitDefs.Archer ? "弓手"
            : (sq.UnitType == UnitDefs.Cavalry ? "骑兵"
            : (sq.UnitType == UnitDefs.Spearman ? "长枪兵"
            : (sq.UnitType == UnitDefs.Mixed ? "混编军" : "步兵")));

        var opts = new List<RadialMenuControl.Option>(6)
        {
            new()
            {
                Id = "camp_sleep",
                Label = sq.IsSleeping ? "拔营苏醒" : "扎营休眠",
                SubLabel = sq.IsSleeping ? "恢复行军视野" : "视野8m · 快速回心神体力",
                Accent = new Color("#E5B24C"),
                Enabled = true,
                Callback = () => cc.ActionToggleCampSleep(),
            },
            new()
            {
                Id = "scout",
                Label = sq.IsScouting ? "停止探索" : "探索探图",
                SubLabel = sq.IsScouting ? "恢复手动指挥" : "自动开灰雾 · 遇敌疾避保实力",
                Accent = new Color("#65B8A6"),
                Enabled = !sq.IsBaggageTrain,
                Callback = () => cc.ActionToggleScout(),
            },
            new()
            {
                Id = "provost",
                Label = sq.IsProvost ? "解除督战" : "指定督战",
                SubLabel = sq.IsProvost ? "停止自动追逃" : $"46m内实追逃兵({DisciplineSystem.PolicyNameCn(world.Discipline.PlayerPolicy)})",
                Accent = new Color("#D48F3A"),
                Enabled = true,
                Callback = () => cc.ActionToggleProvost(),
            },
            isArcher
                ? new RadialMenuControl.Option
                {
                    Id = "skirmish",
                    Label = sq.TacticalRole == SquadTacticalRole.Skirmish ? "关闭游射" : "开启游射",
                    SubLabel = "遇12m敌军自动后撤",
                    Accent = new Color("#58A8C4"),
                    Enabled = true,
                    Callback = () => cc.ActionToggleSkirmish(),
                }
                : new RadialMenuControl.Option
                {
                    Id = "rest",
                    Label = sq.OrderKind == OrderKind.Rest ? "停止休整" : "原地休整",
                    SubLabel = "快速回复体力与微血",
                    Accent = new Color("#5CA87E"),
                    Enabled = true,
                    Callback = () =>
                    {
                        if (sq.OrderKind == OrderKind.Rest) cc.ActionStopSelected();
                        else cc.ActionRestSelected();
                    },
                },
            new()
            {
                Id = "guard",
                Label = sq.ResumeOrderKind == OrderKind.Guard ? "解除警戒" : "区域警戒",
                SubLabel = "28m内遇敌迎击后归位",
                Accent = new Color("#65B28C"),
                Enabled = true,
                Callback = () =>
                {
                    if (sq.ResumeOrderKind == OrderKind.Guard) cc.ActionStopSelected();
                    else cc.ActionGuardSelected();
                },
            },
            isMixed
                ? new RadialMenuControl.Option
                {
                    Id = "split_arm",
                    Label = "按兵种拆",
                    SubLabel = "拆为步/枪/弓/骑纯队",
                    Accent = new Color("#B8A582"),
                    Enabled = true,
                    Callback = () => cc.ActionSplitByArm(),
                }
                : new RadialMenuControl.Option
                {
                    Id = "split_half",
                    Label = "一分为二",
                    SubLabel = "平分为两支独立编队",
                    Accent = new Color("#B8A582"),
                    Enabled = alive >= 4,
                    Callback = () => cc.ActionSplitSelected(),
                },
        };

        string sub = $"士{sq.MoraleAvg:F0} · 气{sq.StaminaAvg:F0} · 神{sq.SanityAvg:F0}";
        _radialMenu.Open(screenPos, $"{unitCn} ({alive}人)", sub, new Color("#4F8EC4"), opts);
    }

    private void CreateMinimap()
    {
        // Positioned cleanly in the Top-Right right below the speed/menu bar
        var panel = new PanelContainer
        {
            Name = "MinimapPanel",
            AnchorLeft = 1.0f,
            AnchorRight = 1.0f,
            AnchorTop = 0.0f,
            AnchorBottom = 0.0f,
            OffsetLeft = -212.0f,
            OffsetRight = -14.0f,
            OffsetTop = 76.0f,
            OffsetBottom = 272.0f,
        };
        panel.AddThemeStyleboxOverride("panel", HudInkSkin.Panel(new StringName("dab_squad"), 6.0f, 6.0f));
        _root.AddChild(panel);

        _minimap = new MinimapControl();
        _minimap.CameraFocusRequested += pos => MinimapFocusRequested?.Invoke(pos);
        _minimap.MoveOrderRequested += pos => MinimapMoveRequested?.Invoke(pos);
        panel.AddChild(_minimap);
        RegisterHint(_minimap, "战场小地图", "左键点击/拖拽跳转镜头，右键直接指挥选中部队行军；遇险处会自动亮起扩大红圈。");
    }

    public void SyncMinimap(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfM) =>
        _minimap?.Sync(world, cameraCenterM, viewHalfM);

    private void CreateStandingOrderButtons()
    {
        var card = GetNode<PanelContainer>("%CommandCard");
        var row = card.GetNode<HBoxContainer>("Commands");
        card.GrowHorizontal = Control.GrowDirection.Both;

        HudInkButton AddCmdBtn(string text, Action onPress, string title, string body)
        {
            var b = new HudInkButton
            {
                Text = text,
                CustomMinimumSize = new Vector2(46.0f, 45.0f),
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            b.Pressed += onPress;
            row.AddChild(b);
            RegisterHint(b, title, body);
            return b;
        }

        _btnPatrol = AddCmdBtn("巡逻", () => _commandController?.ActionBeginPatrol(),
            "巡逻  [P]", "点击后左键指定终点，队伍将在起终点间往返巡逻，遇敌自动迎击（不超 28m 警戒半径）。");
        _btnGuard = AddCmdBtn("警戒", () => _commandController?.ActionGuardSelected(),
            "警戒  [H]", "以当前位置为锚点守卫，自动迎击 28m 内可见敌军，脱战或丢视野后返回原位。");
        _btnRest = AddCmdBtn("休整", () => _commandController?.ActionRestSelected(),
            "休整  [Z]", "原地脱战休息：快速回复体力并缓慢回复少量生命，遇袭或移动立即中断。");
        _btnStop = AddCmdBtn("停止", () => _commandController?.ActionStopSelected(),
            "停止  [C]", "立即停止当前行军、进攻、巡逻、警戒或休整指令。");
        _btnWarcry = AddCmdBtn("战吼", () => _commandController?.ActionTriggerGeneralWarcry(),
            "将领战吼  [K]", "8 秒内大幅提升 26m 内友军攻击/射速/冲锋伤害并恢复士气与体力（冷却 25 秒）。");
    }

    private void CreateGrandTacticsBar()
    {
        var panel = new PanelContainer
        {
            Name = "GrandTacticsBar",
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 1.0f,
            AnchorBottom = 1.0f,
            OffsetTop = -108.0f,
            OffsetBottom = -74.0f,
            GrowHorizontal = Control.GrowDirection.Both,
        };
        panel.AddThemeStyleboxOverride("panel", HudInkSkin.Panel(new StringName("bar_bottom_long"), 22.0f, 4.0f));
        _root.AddChild(panel);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 5);
        panel.AddChild(row);

        HudInkButton MakeBtn(string text, float minW, Action onPress, string title, string body)
        {
            var b = new HudInkButton
            {
                Text = text,
                CustomMinimumSize = new Vector2(minW, 26.0f),
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            b.AddThemeFontSizeOverride("font_size", 12);
            b.Pressed += onPress;
            row.AddChild(b);
            RegisterHint(b, title, body);
            return b;
        }

        _btnSplitBrush = MakeBtn("抽调15人", 72, () => _commandController?.ActionToggleSplitBrush(),
            "按需抽调分兵  [U]", "开启后右键点击/拖拽直接从选中大军抽调指定人数或兵种奔赴目标点，且保持主军选中。");
        _btnSplitPresetNext = MakeBtn("↻", 24, () => _commandController?.ActionCycleSplitBrushPreset(1),
            "切换抽调档位  [Shift+U]", "循环切换：10人 / 15人 / 25人 / 弓手×12 / 骑兵×10 / 步兵×15。");
        _btnCurvePaint = MakeBtn("画阵", 44, () => _commandController?.ActionToggleCurvePaint(),
            "弧线/埋伏圈画笔  [Y]", "左键沿山脊/林缘拖拽画出弧线，松手后再点朝向焦点，部队自动贴合地形展开警戒。");

        _btnFormLine = MakeBtn("横阵", 40, () => _commandController?.ActionApplyFormationPreset(ArmyFormationPreset.Line),
            "一键整编·横阵", "步兵居前，弓兵居后，骑兵护两翼。");
        _btnFormCrane = MakeBtn("鹤翼", 40, () => _commandController?.ActionApplyFormationPreset(ArmyFormationPreset.CraneWing),
            "一键整编·鹤翼交叉阵", "中军步兵微凹抗线，两翼弓兵前探内倾形成交叉火力，骑兵外翼包抄。");
        _btnFormWedge = MakeBtn("锋矢", 40, () => _commandController?.ActionApplyFormationPreset(ArmyFormationPreset.Wedge),
            "一键整编·锋矢阵", "骑兵/精步窄幅纵深楔形突击，两翼梯次护卫。");
        _btnFormCircle = MakeBtn("圆阵", 40, () => _commandController?.ActionApplyFormationPreset(ArmyFormationPreset.CircleCamp),
            "一键整编·圆阵", "步骑外向环形戒备防骑兵绕后，弓兵居圆心齐射。");

        _btnPolicy = MakeBtn("军法:收容", 70, () =>
        {
            if (_boundWorld?.Discipline == null) return;
            _boundWorld.Discipline.CyclePlayerPolicy();
            string pn = DisciplineSystem.PolicyNameCn(_boundWorld.Discipline.PlayerPolicy);
            ShowRosterNotice(_boundWorld, $"军法已切换为【{pn}】");
        }, "战前/战中军法策略", "怀柔放任：不追逃兵(半数化为民夫)\n督战收容：督战队追回逃兵(+8士气)\n严刑正法：督战队擒获正法(+24士气/18s禁逃/仁义-6)\n提示：右键点击己方部队可弹出轮盘设置扎营/夜袭/督战/游射。");

        string[] grpLabels = { "①", "②", "③", "④" };
        for (int gi = 0; gi < 4; gi++)
        {
            int idx = gi;
            var gb = MakeBtn(grpLabels[gi], 24, () => _commandController?.SelectControlGroup(idx),
                $"快捷编组 {idx + 1}", $"左键或 Alt+{idx + 1} 呼出编组；右键此钮或 Ctrl+{idx + 1} 将当前选中部队存为第 {idx + 1} 编组。");
            gb.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Right)
                {
                    _commandController?.AssignControlGroup(idx);
                    gb.AcceptEvent();
                }
            };
            _groupBtns[gi] = gb;
        }
    }

    private void ApplyBrushSkin()
    {
        void SkinPanel(Control node, string key, float h, float v) =>
            node.AddThemeStyleboxOverride("panel", HudInkSkin.Panel(new StringName(key), h, v));

        SkinPanel(GetNode<Control>("Root/TopLeftPanel"), "bar_top_med", 23.0f, 13.0f);
        SkinPanel(GetNode<Control>("Root/TopRightPanel"), "bar_bottom_long", 27.0f, 9.0f);
        SkinPanel(_testReinforcePanel, "bar_bottom_long", 10.0f, 6.0f);
        SkinPanel(_selectionCard, "dab_squad", 19.0f, 11.0f);
        SkinPanel(GetNode<Control>("Root/SelectionTools"), "bar_bottom_long", 17.0f, 5.0f);
        SkinPanel(GetNode<Control>("%CommandCard"), "bar_bottom_long", 52.0f, 6.0f);
        SkinPanel(GetNode<Control>("%ProbeCard"), "dab_squad", 12.0f, 8.0f);
        SkinPanel(_diagnostics, "strip_tooltip", 16.0f, 9.0f);

        void SkinIcon(TextureRect rect, string key)
        {
            rect.Texture = HudInkSkin.Atlas(new StringName(key));
            rect.StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered;
            HudInkSkin.InkIcon(rect);
        }
        SkinIcon(_armyIcon, "army_flag");
        SkinIcon(_coinIcon, "treasury_coin");
        SkinIcon(_selectionIcon, "unit_heavy");
        SkinIcon(_elevationIcon, "elevation");

        _strengthBlue.Texture = HudInkSkin.Atlas(new StringName("bar_fill_blue"));
        _strengthRed.Texture = HudInkSkin.Atlas(new StringName("bar_fill_red"));
        _strengthFrame.Texture = HudInkSkin.Atlas(new StringName("bar_frame"));
        _strengthFrame.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _strength.Resized += LayoutStrength;
        _morale.TextureProgress = HudInkSkin.Atlas(new StringName("bar_fill_blue"));
        _morale.TextureOver = HudInkSkin.Atlas(new StringName("bar_frame"));

        var selRow = _selTitleLabel.GetParent();
        _moraleStateLabel = new Label
        {
            Text = string.Empty,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _moraleStateLabel.AddThemeFontSizeOverride("font_size", 11);
        _moraleStateLabel.AddThemeColorOverride("font_color", new Color("#F0D79A"));
        selRow.AddChild(_moraleStateLabel);

        var selStack = _morale.GetParent();
        // Three explicit compact bar rows: Morale (士气), Stamina (体力), Sanity (心神)
        _morale.CustomMinimumSize = new Vector2(156.0f, 10.0f);

        var stamRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        stamRow.AddThemeConstantOverride("separation", 6);
        _staminaBar = new TextureProgressBar
        {
            Name = "StaminaBar",
            CustomMinimumSize = new Vector2(114.0f, 10.0f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            NinePatchStretch = true,
            MinValue = 0.0,
            MaxValue = 100.0,
            Value = 100.0,
            TextureProgress = HudInkSkin.Atlas(new StringName("bar_fill_blue")),
            TextureOver = HudInkSkin.Atlas(new StringName("bar_frame")),
        };
        _staminaStateLabel = new Label
        {
            Text = "气100",
            CustomMinimumSize = new Vector2(46.0f, 0.0f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _staminaStateLabel.AddThemeFontSizeOverride("font_size", 11);
        _staminaStateLabel.AddThemeColorOverride("font_color", new Color("#B8D7C8"));
        stamRow.AddChild(_staminaBar);
        stamRow.AddChild(_staminaStateLabel);
        selStack.AddChild(stamRow);

        var sanRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        sanRow.AddThemeConstantOverride("separation", 6);
        _sanityBar = new TextureProgressBar
        {
            Name = "SanityBar",
            CustomMinimumSize = new Vector2(114.0f, 10.0f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            NinePatchStretch = true,
            MinValue = 0.0,
            MaxValue = 100.0,
            Value = 100.0,
            TextureProgress = HudInkSkin.Atlas(new StringName("bar_fill_blue")),
            TextureOver = HudInkSkin.Atlas(new StringName("bar_frame")),
        };
        _sanityStateLabel = new Label
        {
            Text = "神100",
            CustomMinimumSize = new Vector2(46.0f, 0.0f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _sanityStateLabel.AddThemeFontSizeOverride("font_size", 11);
        _sanityStateLabel.AddThemeColorOverride("font_color", new Color("#C8BFE8"));
        sanRow.AddChild(_sanityBar);
        sanRow.AddChild(_sanityStateLabel);
        selStack.AddChild(sanRow);

        CreateTooltip();
        _elevationIcon.MouseFilter = Control.MouseFilterEnum.Ignore;
        VisibilityChanged += () => { if (!Visible) HideHint(); };

        RegisterHint(_btnTight, "紧密阵型  [Q]", "缩小队列间距，集中正面兵力。");
        RegisterHint(_btnLoose, "疏散阵型  [E]", "拉开士兵间距，减少拥挤。");
        RegisterHint(_btnSplit, "一分为二  [X]", "将所选编队拆成两支队伍。");
        RegisterHint(_btnMerge, "合并编队  [M]", "将多支选中的编队合成一队。");
        RegisterHint(_btnForm, "原地成队  [G]", "将选中的单兵编为新队。");
        RegisterHint(_btnLadder, "架设云梯  [L]", "在可用城墙部署云梯。");
        RegisterHint(_btnSelectAll, "全选蓝军", "选择当前玩家的全部蓝军编队。");
        RegisterHint(_btnToggleMode, "单兵微操  [Tab]", "在编队指挥与单兵选取之间切换。");
        RegisterHint(_btnFocusArmy, "居中大军", "将镜头移到蓝军所在位置。");
        RegisterHint(_btnFocusFort, "定位敌城", "将镜头移到最近的敌方城池。");
        RegisterHint(_btnCycleMap, "切换地图  [T]", "切换到下一张战斗地图。");
        RegisterHint(_btnPause, "暂停 / 继续  [空格]", "冻结或恢复战斗仿真。");
        RegisterHint(_btnSpd05, "半速  [1]", "以 0.5 倍速度运行战斗。");
        RegisterHint(_btnSpd10, "标准速度  [2]", "以正常速度运行战斗。");
        RegisterHint(_btnSpd20, "双倍速度  [3]", "以两倍速度运行战斗。");
        RegisterHint(_btnMenu, "菜单  [Esc]", "打开暂停与地图菜单。Esc 会先清除当前选择。");
        RegisterHint(_armyIcon, "双方兵力", "蓝军与红军的存活兵力。");
        RegisterHint(_coinIcon, "蓝军军费", "军费、收入与兵力上限。");
        RegisterHint(_selectionIcon, "选中部队", "");
        RegisterHint(_heightControl, "地形", "");

        foreach (var kv in _testReinforceButtons)
            RegisterHint(kv.Value, ReinforceLabels[kv.Key] + "（测试）", "在蓝军附近免费集结 24 名对应兵种。");
    }

    private void CreateEnvClockBar()
    {
        var panel = new PanelContainer
        {
            Name = "EnvClockPanel",
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0.0f,
            AnchorBottom = 0.0f,
            OffsetTop = 14.0f,
            GrowHorizontal = Control.GrowDirection.Both,
        };
        panel.AddThemeStyleboxOverride("panel", HudInkSkin.Panel(new StringName("bar_bottom_long"), 20.0f, 6.0f));
        _root.AddChild(panel);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        panel.AddChild(row);

        _envClockLabel = new Label
        {
            Text = "春 · 10:05 昼 · 晴",
            CustomMinimumSize = new Vector2(142.0f, 0.0f),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _envClockLabel.AddThemeFontSizeOverride("font_size", 15);
        _envClockLabel.AddThemeColorOverride("font_color", HudInkSkin.Ivory);
        row.AddChild(_envClockLabel);

        HudInkButton MakeClockBtn(string text, Action onPress)
        {
            var b = new HudInkButton
            {
                Text = text,
                CustomMinimumSize = new Vector2(52.0f, 32.0f),
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            b.Pressed += onPress;
            row.AddChild(b);
            return b;
        }

        var btnTime = MakeClockBtn("昼夜", () => CycleTimeRequested?.Invoke());
        var btnSeason = MakeClockBtn("季节", () => CycleSeasonRequested?.Invoke());
        var btnWeather = MakeClockBtn("天气", () => CycleWeatherRequested?.Invoke());
        _btnLighting3D = MakeClockBtn("3D光影:开", () => ToggleLighting3DRequested?.Invoke());
        _btnLighting3D.CustomMinimumSize = new Vector2(78.0f, 32.0f);

        RegisterHint(btnTime, "切换昼夜（测试）", "依次切换：晨 → 昼 → 暮 → 夜（夜晚视野缩减至 58%）。");
        RegisterHint(btnSeason, "切换季节（测试）", "依次切换：春 → 夏 → 秋（落叶）→ 冬（飘雪、行军减速、河流结冰可直穿）。");
        RegisterHint(btnWeather, "切换天气（测试）", "依次切换：晴 → 雨（视野与行军略降）→ 雾（视野缩减 30%）。");
        RegisterHint(_btnLighting3D, "切换 3D 光影代理 [F10]", "开关方案 A：后台正交 3D 简模实时计算地形/城池/树冠/士兵软阴影与夜间火把光，再水彩合成回 2D。");
    }

    public void SetLighting3DButtonState(bool enabled)
    {
        if (_btnLighting3D != null)
            _btnLighting3D.Text = enabled ? "3D光影:开" : "3D光影:关";
    }

    private void CreateTooltip()
    {
        _tooltip = new PanelContainer
        {
            Name = "InkTooltip",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            ZIndex = 20,
        };
        _tooltip.AddThemeStyleboxOverride("panel", HudInkSkin.Panel(new StringName("strip_tooltip"), 42.0f, 12.0f));
        _root.AddChild(_tooltip);

        var stack = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _tooltip.AddChild(stack);

        _tooltipTitle = new Label();
        _tooltipBody = new Label();
        foreach (var label in new[] { _tooltipTitle, _tooltipBody })
        {
            label.MouseFilter = Control.MouseFilterEnum.Ignore;
            label.CustomMinimumSize = new Vector2(236.0f, 0.0f);
            label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            stack.AddChild(label);
        }
        _tooltipTitle.AddThemeFontSizeOverride("font_size", 15);
        _tooltipTitle.ThemeTypeVariation = new StringName("InkHeading");
        _tooltipTitle.AddThemeColorOverride("font_color", HudInkSkin.Ivory);
        _tooltipBody.AddThemeFontSizeOverride("font_size", 12);
        _tooltipBody.AddThemeColorOverride("font_color", new Color("#e8d8b9"));
        _tooltip.Hide();

        _hoverTimer = new Timer { OneShot = true, WaitTime = 0.28 };
        AddChild(_hoverTimer);
        _hoverTimer.Timeout += ShowHint;
    }

    private void RegisterHint(Control control, string title, string body)
    {
        control.TooltipText = string.Empty;
        HintText(control, title, body);
        control.MouseEntered += () => QueueHint(control);
        control.MouseExited += () => { if (_hoverTarget == control) HideHint(); };
    }

    private static void HintText(Control control, string title, string body)
    {
        control.SetMeta("hint_title", title);
        control.SetMeta("hint_body", body);
    }

    private void QueueHint(Control control)
    {
        HideHint();
        _hoverTarget = control;
        _hoverTimer.Start();
    }

    private void ShowHint()
    {
        if (_hoverTarget == null || !_hoverTarget.IsVisibleInTree()) return;
        if (_commandController != null && (_commandController.IsBoxSelecting || _commandController.IsRmbDragging))
        { HideHint(); return; }
        _tooltipTitle.Text = _hoverTarget.GetMeta("hint_title").AsString();
        _tooltipBody.Text = _hoverTarget.GetMeta("hint_body").AsString();
        _tooltip.ResetSize();
        var anchor = _hoverTarget.GetGlobalRect();
        var vpSize = _root.Size;
        var minSz = _tooltip.GetCombinedMinimumSize();
        var total = new Vector2(MathF.Max(minSz.X, _tooltip.Size.X), MathF.Max(minSz.Y, _tooltip.Size.Y));
        bool below = anchor.GetCenter().Y < vpSize.Y * 0.5f;
        float atY = below ? anchor.End.Y + 10.0f : anchor.Position.Y - total.Y - 10.0f;
        _tooltip.Position = new Vector2(
            Math.Clamp(anchor.GetCenter().X - total.X * 0.5f, 8.0f, MathF.Max(8.0f, vpSize.X - total.X - 8.0f)),
            Math.Clamp(atY, 8.0f, MathF.Max(8.0f, vpSize.Y - total.Y - 8.0f)));
        var m = _tooltip.Modulate; m.A = 0.0f; _tooltip.Modulate = m;
        _tooltip.Show();
        _tooltipMotion = CreateTween();
        _tooltipMotion.TweenProperty(_tooltip, "modulate:a", 1.0f, 0.10);
    }

    private void HideHint()
    {
        _hoverTarget = null;
        _hoverTimer?.Stop();
        _tooltipMotion?.Kill();
        _tooltip?.Hide();
    }

    public override void _Input(InputEvent @event)
    {
        if (@event is InputEventMouseButton mb && mb.Pressed && _hoverTarget != null) HideHint();
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (Visible && @event is InputEventKey ke && ke.Pressed && !ke.Echo && ke.Keycode == Key.F3)
        {
            _diagnostics.Visible = !_diagnostics.Visible;
            GetViewport().SetInputAsHandled();
        }
    }

    private void LayoutStrength()
    {
        var sizePx = _strength.Size;
        var inner = new Vector2(MathF.Max(0.0f, sizePx.X - 10.0f), MathF.Max(0.0f, sizePx.Y - 6.0f));
        float blueW = MathF.Round(inner.X * _strengthFraction);
        _strengthBlue.Position = new Vector2(5.0f, 3.0f);
        _strengthBlue.Size = new Vector2(blueW, inner.Y);
        _strengthRed.Position = new Vector2(5.0f + blueW, 3.0f);
        _strengthRed.Size = new Vector2(inner.X - blueW, inner.Y);
    }

    private void ShowSelection(bool enabled)
    {
        if (_hasSelection == enabled) return;
        _hasSelection = enabled;
        _selectionMotion?.Kill();
        if (enabled && !_selectionCard.Visible)
        {
            var m = _selectionCard.Modulate; m.A = 0.0f; _selectionCard.Modulate = m;
            _selectionCard.Show();
        }
        _selectionMotion = CreateTween();
        _selectionMotion.TweenProperty(_selectionCard, "modulate:a", enabled ? 1.0f : 0.0f, 0.05);
        if (!enabled) _selectionMotion.TweenCallback(Callable.From(_selectionCard.Hide));
    }

    public void BindCommandController(CommandController ctrl) => _commandController = ctrl;

    public void SetTestReinforceVisible(bool enabled)
    {
        _testReinforcePanel.Visible = enabled;
        foreach (var kv in _testReinforceButtons)
            HintText(kv.Value, ReinforceLabels[kv.Key] + "（测试）", "在蓝军附近免费集结 24 名对应兵种。");
    }

    public void ShowTestReinforceResult(StringName unitType, int spawned)
    {
        var btn = _testReinforceButtons[unitType];
        HintText(btn, ReinforceLabels[unitType] + "（测试）",
            spawned > 0 ? $"本次补入 {spawned} 人。再次点击可继续补兵。" : "附近没有足够的集结空地。");
        QueueHint(btn);
    }

    public void UpdateStats(BattleWorld world, float timeScale, float avgTickMs, float avgRenderSyncMs,
        CommandController commandController, float peak2sMs = 0.0f, Vector2 cameraCenterM = default, TerrainLayer terrainLayer = null)
    {
        if (_topPrimaryLabel == null || world == null || commandController == null) return;
        _boundWorld = world;
        _notice.Refresh(world);
        if (_hoverTarget != null && (commandController.IsBoxSelecting || commandController.IsRmbDragging)) HideHint();

        if (!Mathf.IsEqualApprox(_lastSpeedHighlight, timeScale))
        {
            _lastSpeedHighlight = timeScale;
            SetBtnActive(_btnPause, timeScale <= 0.0f);
            SetBtnActive(_btnSpd05, Mathf.IsEqualApprox(timeScale, 0.5f));
            SetBtnActive(_btnSpd10, Mathf.IsEqualApprox(timeScale, 1.0f));
            SetBtnActive(_btnSpd20, Mathf.IsEqualApprox(timeScale, 2.0f));
        }

        if (_envClockLabel != null && world.EnvClock != null)
        {
            string clkTxt = world.EnvClock.GetClockString();
            if (clkTxt != _lastClockText) { _lastClockText = clkTxt; _envClockLabel.Text = clkTxt; }
        }

        string mapName = "纯平地";
        string objectiveStr;
        if (world.IsSandboxMode)
        {
            mapName = "沙盒测试场";
            objectiveStr = $"⚙ {world.SandboxPresetName}  |  AI: {(world.AiEnabled ? "开" : "关")}";
        }
        else if (!string.IsNullOrEmpty(world.ScenarioTitle))
        {
            mapName = world.ScenarioTitle;
            objectiveStr = world.ScenarioObjective;
        }
        else if (world.IsInfiniteWorld)
        {
            mapName = "无限沙盘";
            int totalForts = 0, capCnt = 0;
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (f.IsCamp || (world.FogOfWarEnabled && f.OwnerFaction != 0 && !f.Discovered)) continue;
                totalForts++;
                if (f.Captured || f.OwnerFaction == 0) capCnt++;
            }
            var nearest = world.GetNearestEnemyFortressInfo(cameraCenterM);
            if (nearest.Found)
            {
                objectiveStr = (nearest.Discovered || !world.FogOfWarEnabled)
                    ? $"城池 {capCnt}/{totalForts}  |  最近敌城: {BearingCn(nearest.Pos - cameraCenterM)} {nearest.Distance:F0}m [{nearest.ArchetypeCn} Lv.{nearest.Tier}]"
                    : $"城池 {capCnt}/{totalForts}  |  斥候传闻: {BearingCn(nearest.Pos - cameraCenterM)}有未探明敌城";
            }
            else objectiveStr = world.MacroPlanner == null ? "野战演练 · 自由补兵"
                : $"已占领 {capCnt} 座城池 · 继续侦察";
        }
        else if (world.Fortresses != null && !world.Fortresses.IsEmpty())
        {
            mapName = "攻城山谷";
            var f = world.Fortresses.Fortresses[0];
            if (f.Captured) objectiveStr = $"★ 破城胜利！内城已被{(f.OwnerFaction == 0 ? "蓝军" : "红军")}占领";
            else
            {
                string gateHpStr = "城门已破";
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = world.Fortresses.WallSegments[segId];
                    if (seg.Kind == FortressSystem.KindGate)
                    {
                        if (!seg.IsBreached) gateHpStr = $"城门 {seg.Hp:F0}/{seg.MaxHp:F0}";
                        break;
                    }
                }
                objectiveStr = $"{gateHpStr}  |  核心占领 {f.CaptureProgress:F0}%";
            }
        }
        else if (world.Terrain != null && !world.Terrain.IsFlat)
        {
            mapName = "河谷野战";
            objectiveStr = "渡口争夺战";
        }
        else objectiveStr = "白盒战术演练";

        SetLabelText(_topPrimaryLabel, world.BlueAlive.ToString());
        int red = world.FogOfWarEnabled ? world.VisionSystem.IdentifiedEnemies : world.RedAlive;
        string report = world.FogOfWarEnabled ? "已识别敌军" : "红军";
        SetLabelText(_topRedLabel, world.FogOfWarEnabled && red == 0 ? "?" : red.ToString());
        HintText(_armyIcon, "双方兵力", $"蓝军 {world.BlueAlive} · {report} {red}\n{objectiveStr}");
        float strength = world.BlueAlive / MathF.Max(1.0f, world.BlueAlive + red);
        if (!Mathf.IsEqualApprox(strength, _strengthFraction)) { _strengthFraction = strength; LayoutStrength(); }

        ulong nowMs = Time.GetTicksMsec();
        if (nowMs - _lastTelemetryMs >= 250)
        {
            _lastTelemetryMs = nowMs;
            if (_reputationLabel != null && world.Reputation != null && _lastReputationVer != world.Reputation.Version)
            {
                _lastReputationVer = world.Reputation.Version;
                var rep = world.Reputation;
                string alignTag = rep.Alignment >= 0.0f ? $"仁+{rep.Alignment:F0}" : $"恶{rep.Alignment:F0}";
                string folTag = rep.CampFollowers > 0 ? $" 民{rep.CampFollowers}" : string.Empty;
                SetLabelText(_reputationLabel, $"威{rep.Renown:F0} {alignTag}{folTag}");
                HintText(_reputationLabel, $"{rep.GetAlignmentTitleCn()} · {rep.GetRenownTitleCn()}",
                    $"威望 {rep.Renown:F0}/100 · 仁义/恶名 {rep.Alignment:+0;-0;0}\n随军后勤民夫：{rep.CampFollowers} 人（休整效率 {rep.RestRegenMultiplier * 100.0f:F0}% · 兵力上限 +{rep.ExtraArmyCap}）");
            }
            if (world.IsSandboxMode)
            {
                SetLabelText(_topEconLabel, "∞");
                SetLabelText(_grainLabel, "粮∞");
                HintText(_coinIcon, "沙盒压测", "沙盒无兵力与粮草上限。可在测试台切图、刷兵和切换 AI。");
            }
            else if (world.Logistics != null)
            {
                float coin = world.Logistics.GetCoin(0);
                float income = world.Logistics.GetTotalCoinIncome(world, 0);
                int cap = world.Logistics.GetArmyCap(world, 0);
                float totalGrain = world.GrainLogistics?.GetPlayerTotalGrain(world) ?? 0.0f;
                var bag = world.GrainLogistics?.GetPlayerBaggageTrain(world);
                string bagInfo = bag != null ? $"随军粮车 {bag.CarriedGrain:F0}/{bag.MaxCarriedGrain:F0}" : "随军粮车已损毁";
                SetLabelText(_topEconLabel, $"{coin:F0}银");
                SetLabelText(_grainLabel, $"粮{totalGrain:F0}");
                HintText(_coinIcon, "蓝军银两  [F 选城 · B 补员]",
                    $"银两 {coin:F0}（+{income:F1}/s） · 兵力 {world.BlueAlive} / {cap}");
                HintText(_grainLabel, "全军存粮",
                    $"总存粮 {totalGrain:F0}（{bagInfo}）· 部队行军持续耗粮，需依托农桑粮村运粮或购粮/劫粮。");
            }
            UpdateLeisureFolder(world);
            if (_diagnostics != null && _diagnostics.Visible)
            {
                double fps = Engine.GetFramesPerSecond();
                string extraChunk = (world.IsInfiniteWorld && terrainLayer != null) ? $"  ·  坐标({cameraCenterM.X:F0},{cameraCenterM.Y:F0})" : string.Empty;
                SetLabelText(_topMetaLabel, $"{mapName}  ·  战时 {world.SimTime:F1}s  ·  FPS {fps:F0}/{Engine.MaxFps}(F8)  ·  仿真 {avgTickMs + avgRenderSyncMs:F1}ms  ·  Peak(2s) {peak2sMs:F1}ms{extraChunk}");

                int dc = (int)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
                int prims = (int)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame);
                double vramMb = Performance.GetMonitor(Performance.Monitor.RenderVideoMemUsed) / (1024.0 * 1024.0);
                int visChunks = terrainLayer != null ? terrainLayer.GetVisibleChunkCount() : 0;
                int cachedChunks = terrainLayer != null ? terrainLayer.ChunkNodes.Count : 0;
                string lodStr = (world.IsInfiniteWorld && terrainLayer != null) ? $"  ·  LOD {(terrainLayer.CurrentLod == 1 ? "远景" : "细节")}" : string.Empty;
                SetLabelText(_topGpuLabel, $"GPU  DC {dc}  ·  Prims {prims}  ·  VRAM {vramMb:F1}MB  ·  Chunks {visChunks}/{cachedChunks}{lodStr}");
            }
        }

        bool showMorale = world.MoraleEnabled;
        _morale.Visible = true;
        var selSoldiers = commandController.SelectedSoldierIds;
        var selSquads = commandController.SelectedSquadIds;
        bool inSoldierMode = commandController.Mode == CommandController.SelectionMode.Soldier;
        int modeFlag = inSoldierMode ? 1 : 0;
        if (_lastSoldierModeHighlight != modeFlag)
        {
            _lastSoldierModeHighlight = modeFlag;
            HintText(_btnToggleMode, inSoldierMode ? "回编制模式  [Tab]" : "单兵微操  [Tab]", "在编队指挥与单兵选取之间切换。");
            SetBtnActive(_btnToggleMode, inSoldierMode);
        }

        ShowSelection(selSoldiers.Count > 0 || selSquads.Count > 0);
        if (selSoldiers.Count > 0)
        {
            var k = world.Kernel;
            var types = UnitDefs.RegisteredTypes();
            int infCnt = 0, arcCnt = 0, cavCnt = 0, spearCnt = 0, vetCnt = 0, eliteCnt = 0, rankSum = 0;
            float mSumS = 0.0f, stSumS = 0.0f, sanSumS = 0.0f;
            foreach (int sid in selSoldiers)
            {
                if ((uint)sid >= (uint)k.SoldierCount || k.AliveArr[sid] == 0) continue;
                mSumS += k.MoraleArr[sid];
                stSumS += k.StaminaArr[sid];
                sanSumS += k.SanityArr[sid];
                byte r = k.RankArr[sid];
                rankSum += r;
                if (r == VeterancySystem.RankVeteran) vetCnt++;
                else if (r >= VeterancySystem.RankElite) eliteCnt++;
                var ut = types[k.UnitTypeIdArr[sid]];
                if (ut == UnitDefs.Archer) arcCnt++;
                else if (ut == UnitDefs.Cavalry) cavCnt++;
                else if (ut == UnitDefs.Spearman) spearCnt++;
                else infCnt++;
            }
            int totS = infCnt + arcCnt + cavCnt + spearCnt;
            float avgMs = totS > 0 ? mSumS / totS : 100.0f;
            float avgStS = totS > 0 ? stSumS / totS : 100.0f;
            float avgSanS = totS > 0 ? sanSumS / totS : 100.0f;
            SetMorale(avgMs, showMorale);
            SetStamina(avgStS, false, false);
            SetSanity(avgSanS, false, false);
            float avgRankS = totS > 0 ? (float)rankSum / totS : 0.0f;
            var soleGen = selSoldiers.Count == 1 ? world.Generals.GetGeneralBySoldierId(selSoldiers[0]) : null;
            if (soleGen != null)
            {
                float gHp = k.HpArr[soleGen.SoldierId];
                float gMax = k.GetSoldierMaxHp(soleGen.SoldierId);
                SetLabelText(_selTitleLabel, "★");
                if (showMorale) SetMorale(avgMs);
                SetUnitEmblem(0, 0, 1);
                string genTitle = $"{soleGen.Name} ({gHp:F0}/{gMax:F0} HP · 体力 {avgStS:F0}%)";
                HintText(_selectionIcon, genTitle, $"主将骑兵 · 指挥光环 {soleGen.AuraRadius:F0}m · [K] 战吼。\n右键单独调遣，再次点击将领可选中所在编制。");
            }
            else
            {
                SetLabelText(_selTitleLabel, totS.ToString());
                if (showMorale) SetMorale(avgMs);
                SetUnitEmblem(infCnt + spearCnt, arcCnt, cavCnt);
                string vetStrS = (vetCnt > 0 || eliteCnt > 0) ? $" · 老兵{vetCnt}/精锐{eliteCnt}(均阶{avgRankS:F1})" : string.Empty;
                string soldierTitle = $"已选 {totS} 名单兵 · 体力 {avgStS:F0}% [{StaminaSystem.TierLabelCn(StaminaSystem.GetTier(avgStS))}]" + (showMorale ? $" · 士气 {avgMs:F0}" : string.Empty) + vetStrS;
                HintText(_selectionIcon, soldierTitle, $"{infCnt} 步 / {spearCnt} 枪 / {arcCnt} 弓 / {cavCnt} 骑。右键抽调行军，或点击原地成队。");
            }
        }
        else if (selSquads.Count > 0)
        {
            int totalAlive = 0, totalInf = 0, totalArc = 0, totalCav = 0, totalSpear = 0, totalVets = 0, totalElites = 0;
            float mWeighted = 0.0f, stWeighted = 0.0f, sanWeighted = 0.0f, rankWeighted = 0.0f, ratWeighted = 0.0f;
            int worstMState = MoraleDefs.Steady;
            bool anySprint = false, anyForce = false, anySleep = false, anyPanic = false;
            Squad soleBaggage = selSquads.Count == 1 ? world.GetSquad(selSquads[0]) : null;
            if (soleBaggage != null && !soleBaggage.IsBaggageTrain) soleBaggage = null;
            string densityTxt = string.Empty;
            foreach (int sqId in selSquads)
            {
                var sq = world.GetSquad(sqId);
                if (sq == null) continue;
                var comp = world.GetSquadComposition(sqId);
                int ic = comp.GetValueOrDefault(UnitDefs.Infantry, 0);
                int ac = comp.GetValueOrDefault(UnitDefs.Archer, 0);
                int cc = comp.GetValueOrDefault(UnitDefs.Cavalry, 0);
                int sc = comp.GetValueOrDefault(UnitDefs.Spearman, 0);
                totalSpear += sc;
                int sqAlive = ic + ac + cc + sc;
                totalInf += ic; totalArc += ac; totalCav += cc; totalAlive += sqAlive;
                stWeighted += sq.StaminaAvg * sqAlive;
                sanWeighted += sq.SanityAvg * sqAlive;
                ratWeighted += sq.Rations * sqAlive;
                if (sq.Sprint) anySprint = true;
                else if (sq.ForceMarch) anyForce = true;
                if (sq.IsSleeping) anySleep = true;
                if (world.SimTime < sq.CampPanicUntil) anyPanic = true;
                var vsum = VeterancySystem.GetSquadSummary(world, sq);
                totalVets += vsum.Veterans;
                totalElites += vsum.Elites;
                rankWeighted += vsum.AvgRank * vsum.Alive;
                if (showMorale) { mWeighted += sq.MoraleAvg * sqAlive; worstMState = Math.Max(worstMState, sq.DominantMoraleState); }
                if (string.IsNullOrEmpty(densityTxt))
                    densityTxt = UnitDefs.DensityLabels[Math.Clamp(sq.DensityPreset, 0, UnitDefs.DensityLabels.Length - 1)];
            }
            float avgM = totalAlive > 0 ? (showMorale ? mWeighted / totalAlive : 100.0f) : 100.0f;
            float avgSt = totalAlive > 0 ? stWeighted / totalAlive : 100.0f;
            float avgSan = totalAlive > 0 ? sanWeighted / totalAlive : 100.0f;
            float avgRat = totalAlive > 0 ? ratWeighted / totalAlive : 100.0f;
            SetMorale(avgM, showMorale);
            SetStamina(avgSt, anyForce, anySprint);
            SetSanity(avgSan, anySleep, anyPanic);
            float avgRank = totalAlive > 0 ? rankWeighted / totalAlive : 0.0f;
            if (soleBaggage != null)
            {
                SetLabelText(_selTitleLabel, $"粮{(int)soleBaggage.CarriedGrain}");
                SetUnitEmblem(totalInf + totalSpear, totalArc, totalCav);
                HintText(_selectionIcon,
                    $"随军辎重粮车 · 存粮 {soleBaggage.CarriedGrain:F0}/{soleBaggage.MaxCarriedGrain:F0}",
                    $"护粮民夫 {totalAlive} 人 · 自动向 {GrainLogisticsSystem.BaggageRefillRadiusM:F0}m 内我军补充干粮。\n靠近友好粮村或己方城池可自动装粮；切勿孤军深入，以防敌骑劫粮！");
            }
            else
            {
                SetLabelText(_selTitleLabel, totalAlive.ToString());
                string vetSuffix = (totalVets > 0 || totalElites > 0) ? $" · 老兵{totalVets}/精锐{totalElites}(均阶{avgRank:F1})" : string.Empty;
                string genSuffix = string.Empty;
                foreach (int sqId in selSquads)
                {
                    var gen = world.Generals.GetSquadGeneral(world.GetSquad(sqId));
                    if (gen != null && gen.Alive)
                    {
                        float gHp = world.Kernel.HpArr[gen.SoldierId];
                        float gMax = world.Kernel.GetSoldierMaxHp(gen.SoldierId);
                        genSuffix = $"\n★ 主将: {gen.Name} ({gHp:F0}/{gMax:F0} HP · 光环 22m)";
                        break;
                    }
                }
                string paceTag = anyPanic ? " · 营啸!" : (anySleep ? " · 扎营休眠" : (anySprint ? " · 全力冲刺" : (anyForce ? " · 强行军" : string.Empty)));
                string ratTag = avgRat <= 0.5f ? " · 断粮!" : (avgRat <= GrainLogisticsSystem.LowRationsThreshold ? $" · 缺粮({avgRat:F0}%)" : $" · 干粮{avgRat:F0}%");
                string sanTag = $" · 心神 {avgSan:F0}% [{SanitySystem.TierLabelCn(SanitySystem.GetSanityTier(avgSan))}]";
                string squadTitle = $"{selSquads.Count} 队 · 体力 {avgSt:F0}%{sanTag}{ratTag}{paceTag}" + (showMorale ? $" · 士气 {avgM:F0} [{MoraleDefs.StateLabelCn(worstMState)}]" : string.Empty);
                if (showMorale) SetMorale(avgM, true);
                SetUnitEmblem(totalInf + totalSpear, totalArc, totalCav);
                HintText(_selectionIcon, squadTitle, $"{totalInf} 步 / {totalSpear} 枪 / {totalArc} 弓 / {totalCav} 骑 · {densityTxt}{vetSuffix}{genSuffix}\n右键点击己方部队可打开扇形轮盘（扎营/探索/督战/游射/拆编）；右键拖拽拉宽阵线。");
            }
        }

        bool hasSq = selSquads.Count > 0;
        bool hasMultiSq = selSquads.Count >= 2;
        bool hasSoldiers = selSoldiers.Count > 0;
        bool hasForts = (world.Fortresses != null && !world.Fortresses.IsEmpty()) || world.IsInfiniteWorld;
        _btnTight.Disabled = !hasSq;
        _btnLoose.Disabled = !hasSq;
        _btnSplit.Disabled = !hasSq;
        _btnMerge.Disabled = !hasMultiSq;
        _btnForm.Disabled = !hasSoldiers;
        _btnLadder.Disabled = !hasSq || !hasForts;
        _btnFocusFort.Disabled = !hasForts;

        if (_btnPatrol != null)
        {
            _btnPatrol.Disabled = !hasSq;
            _btnGuard.Disabled = !hasSq;
            _btnRest.Disabled = !hasSq;
            _btnStop.Disabled = !hasSq;

            bool anyPatrol = commandController.IsPatrolTargeting;
            bool anyGuard = false;
            bool anyRest = false;
            foreach (int sqId in selSquads)
            {
                var sq = world.GetSquad(sqId);
                if (sq == null) continue;
                if (sq.ResumeOrderKind == OrderKind.Patrol) anyPatrol = true;
                else if (sq.ResumeOrderKind == OrderKind.Guard) anyGuard = true;
                else if (sq.OrderKind == OrderKind.Rest) anyRest = true;
            }
            SetBtnActive(_btnPatrol, anyPatrol);
            SetBtnActive(_btnGuard, anyGuard);
            SetBtnActive(_btnRest, anyRest);

            if (_btnSplitBrush != null)
            {
                _btnSplitBrush.Disabled = !hasSq;
                _btnSplitBrush.Text = commandController.CurrentSplitBrushLabel;
                SetBtnActive(_btnSplitBrush, commandController.IsSplitBrushActive);
                _btnCurvePaint.Disabled = !hasSq;
                SetBtnActive(_btnCurvePaint, commandController.IsCurvePaintActive);
                _btnFormLine.Disabled = !hasSq;
                _btnFormCrane.Disabled = !hasSq;
                _btnFormWedge.Disabled = !hasSq;
                _btnFormCircle.Disabled = !hasSq;
                if (_btnPolicy != null && world.Discipline != null)
                {
                    string shortPol = world.Discipline.PlayerPolicy switch
                    {
                        DisciplineSystem.DisciplinePolicy.Lenient => "怀柔",
                        DisciplineSystem.DisciplinePolicy.Execute => "正法",
                        _ => "收容",
                    };
                    _btnPolicy.Text = $"军法:{shortPol}";
                    SetBtnActive(_btnPolicy, world.Discipline.PlayerPolicy == DisciplineSystem.DisciplinePolicy.Execute);
                }
                for (int gi = 0; gi < 4; gi++)
                {
                    if (_groupBtns[gi] != null)
                        SetBtnActive(_groupBtns[gi], commandController.GetControlGroupCount(gi) > 0);
                }
            }

            if (_btnWarcry != null)
            {
                GeneralSystem.GeneralInstance activeGen = null;
                foreach (int sid in selSoldiers)
                {
                    var g = world.Generals.GetGeneralBySoldierId(sid);
                    if (g != null && g.Alive && g.Faction == 0) { activeGen = g; break; }
                }
                if (activeGen == null)
                {
                    foreach (int sqId in selSquads)
                    {
                        var g = world.Generals.GetSquadGeneral(world.GetSquad(sqId));
                        if (g != null && g.Alive && g.Faction == 0) { activeGen = g; break; }
                    }
                }
                if (activeGen == null)
                {
                    foreach (var g in world.Generals.Generals)
                        if (g.Alive && g.Faction == 0) { activeGen = g; break; }
                }
                if (activeGen == null)
                {
                    _btnWarcry.Disabled = true;
                    _btnWarcry.Text = "战吼";
                    SetBtnActive(_btnWarcry, false);
                }
                else
                {
                    bool activeBuff = world.SimTime < activeGen.WarcryActiveUntil;
                    float cdRem = MathF.Max(0.0f, activeGen.WarcryReadyAt - world.SimTime);
                    _btnWarcry.Disabled = cdRem > 0.05f;
                    _btnWarcry.Text = activeBuff ? $"燃{activeGen.WarcryActiveUntil - world.SimTime:F0}s" : (cdRem > 0.05f ? $"{cdRem:F0}s" : "战吼");
                    SetBtnActive(_btnWarcry, activeBuff);
                }
            }
        }

        var hovered = GetViewport().GuiGetHoveredControl();
        if (hovered == null || !_root.IsAncestorOf(hovered))
            UpdateTerrainProbe(world, commandController);
    }

    private void SetMorale(float value, bool active = true)
    {
        float clamped = Math.Clamp(value, 0.0f, 100.0f);
        _morale.Value = active ? clamped : 100.0f;
        var col = active
            ? new Color("#dc7262").Lerp(new Color("#f0d79a"), clamped / 100.0f)
            : new Color("#989080");
        _morale.TintProgress = col;
        if (_moraleStateLabel != null)
        {
            SetLabelText(_moraleStateLabel, active ? $"士气 {clamped:F0}" : "士气 恒稳");
            _moraleStateLabel.AddThemeColorOverride("font_color", col);
        }
    }

    private void SetStamina(float value, bool forceMarch, bool sprint)
    {
        if (_staminaBar == null) return;
        float clamped = Math.Clamp(value, 0.0f, 100.0f);
        _staminaBar.Value = clamped;
        byte tier = StaminaSystem.GetTier(clamped);
        Color col;
        if (sprint) col = new Color("#e88c38");
        else if (tier == StaminaSystem.TierFresh) col = new Color("#62b596");
        else if (tier == StaminaSystem.TierWinded) col = new Color("#d8b25c");
        else if (tier == StaminaSystem.TierTired) col = new Color("#dc7a3c");
        else col = new Color("#d1483b");
        _staminaBar.TintProgress = col;

        if (_staminaStateLabel != null)
        {
            string tag = sprint ? "冲" : (forceMarch ? "急" : "气");
            SetLabelText(_staminaStateLabel, $"{tag}{clamped:F0}");
            _staminaStateLabel.AddThemeColorOverride("font_color", col.Lightened(0.22f));
        }
    }

    private void SetSanity(float sanity, bool sleeping, bool panicked)
    {
        if (_sanityBar == null) return;
        float clamped = Math.Clamp(sanity, 0.0f, 100.0f);
        _sanityBar.Value = clamped;
        int tier = SanitySystem.GetSanityTier(clamped);
        Color col = panicked ? new Color("#E03A2E")
            : (sleeping ? new Color("#E8B95C")
            : (tier == 0 ? new Color("#7D8FE8") : (tier == 1 ? new Color("#B898E0") : (tier == 2 ? new Color("#D98258") : new Color("#D1483B")))));
        _sanityBar.TintProgress = col;

        if (_sanityStateLabel != null)
        {
            string tag = panicked ? "啸!" : (sleeping ? "眠" : "神");
            SetLabelText(_sanityStateLabel, $"{tag}{clamped:F0}");
            _sanityStateLabel.AddThemeColorOverride("font_color", col.Lightened(0.22f));
        }
    }

    private void SetUnitEmblem(int infantry, int archers, int cavalry)
    {
        string key = cavalry > Math.Max(infantry, archers) ? "unit_heavy" : (archers > infantry ? "vision_scout" : "shield_wall");
        _selectionIcon.Texture = HudInkSkin.Atlas(new StringName(key));
    }

    private void UpdateTerrainProbe(BattleWorld world, CommandController commandController)
    {
        var mouseM = commandController.GetMouseWorldMeters();
        string visSuffix = string.Empty;
        if (world.FogOfWarEnabled && world.VisionSystem != null)
        {
            if (!world.VisionSystem.IsExploredWorld(mouseM))
            {
                SetLabelText(_terrainTitleLabel, "—");
                SetTerrainProbe("未测绘区域", new Color("#D8CEBC"), $"派部队或骑兵斥候探索\n位置 ({mouseM.X:F0}, {mouseM.Y:F0})");
                return;
            }
            int tier = world.VisionSystem.GetVisibilityTierWorld(mouseM);
            visSuffix = $" · 视野: {VisionDefs.GetTierNameCn(tier)}";
        }
        SetLabelText(_terrainTitleLabel, $"{world.GetEffectiveHeight(mouseM):F1}m");

        if (world.Fortresses != null && !world.Fortresses.IsEmpty())
        {
            var sinfo = world.Fortresses.SampleStructureInfo(mouseM);
            if (sinfo.HasStructure)
            {
                float effH = world.GetEffectiveHeight(mouseM);
                if (sinfo.IsBreached)
                { SetTerrainProbe("坍塌碎石缺口", new Color("#D2C8B4"), $"可通行 · 移速 75% · 海拔 {effH:F1}m{visSuffix}"); return; }
                if (sinfo.Kind == new StringName("gate_open"))
                { SetTerrainProbe($"城门大开（耐久 {sinfo.Hp:F0}/{sinfo.MaxHp:F0}）", new Color("#7CE0A8"), $"双扇城门已敞开 · 敌我皆可直入夺城！{visSuffix}"); return; }
                if (sinfo.Kind == FortressSystem.KindGate)
                { SetTerrainProbe($"城门（耐久 {sinfo.Hp:F0}/{sinfo.MaxHp:F0}）", new Color("#E4A974"), $"己方城门可自动开启通行 · 敌门需破门或诱敌开城{visSuffix}"); return; }
                if (sinfo.Kind == FortressSystem.KindWall || sinfo.Kind == FortressSystem.KindTower)
                { SetTerrainProbe($"{(sinfo.Kind == FortressSystem.KindTower ? "角楼顶面" : "城墙顶面")}（+{sinfo.WallHeight:F1}m）", new Color("#E5DEC8"), $"耐久 {sinfo.Hp:F0}/{sinfo.MaxHp:F0} · 海拔 {effH:F1}m{visSuffix}"); return; }
                if (sinfo.Kind == new StringName("ramp"))
                { SetTerrainProbe("内侧石阶马道", new Color("#CFC8BC"), $"连接内城与墙头 · 海拔 {effH:F1}m{visSuffix}"); return; }
                if (sinfo.Kind == new StringName("ladder"))
                { SetTerrainProbe("登城云梯", new Color("#E6B882"), $"移速 45% · 海拔 {effH:F1}m{visSuffix}"); return; }
            }
        }

        if (world.Terrain == null)
        { SetTerrainProbe("平坦陆地", new Color("#D6E0CD"), $"海拔 0.0m · 坡度 0°{visSuffix}"); return; }

        var info = world.Terrain.SampleInfo(mouseM);
        string kindTxt = "开阔陆地";
        var col = new Color("#D6E0CD");
        if (info.TerrainKind == "ford") { kindTxt = "浅滩渡口（快速涉水 56%）"; col = new Color("#9ECBC7"); }
        else if (info.TerrainKind == "deep_water") { kindTxt = "深水河道（缓慢涉水 25%）"; col = new Color("#85ABC0"); }
        else if (info.TerrainKind == "cliff") { kindTxt = "陡峭悬崖（不可通行）"; col = new Color("#E5857E"); }
        SetTerrainProbe(kindTxt, col, $"海拔 {info.Height:F1}m · 坡度 {info.SlopeDeg:F0}°{visSuffix}\n位置 ({mouseM.X:F0}, {mouseM.Y:F0})");
    }

    private void SetTerrainProbe(string title, Color col, string sub)
    {
        if (_lastTerrainColor != col)
        {
            _lastTerrainColor = col;
            _terrainTitleLabel.AddThemeColorOverride("font_color", col);
        }
        HintText(_heightControl, title, sub);
    }

    private static void SetBtnActive(Button btn, bool active)
    {
        if (btn is HudInkButton inkBtn) inkBtn.SetInkActive(active);
    }

    private static void SetLabelText(Label lbl, string txt) { if (lbl != null && lbl.Text != txt) lbl.Text = txt; }

    private static string BearingCn(Vector2 delta)
    {
        if (delta.LengthSquared() < 0.01f) return "正中";
        float deg = Mathf.RadToDeg(delta.Angle());
        if (deg < 0.0f) deg += 360.0f;
        return BearingDirs[(int)MathF.Round(deg / 45.0f) % 8];
    }
}
