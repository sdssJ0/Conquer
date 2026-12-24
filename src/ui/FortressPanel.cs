using System;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Fortress / Supply Camp management panel (backed by scenes/ui/fortress_panel.tscn).
/// Ported from src/ui/fortress_panel.gd.
/// </summary>
public partial class FortressPanel : CanvasLayer
{
    private BattleWorld _world;
    private CommandController _commandController;
    private int _fortressId = -1;
    private ulong _lastRefreshMs;
    private string _lastFeedbackText = string.Empty;
    private ulong _feedbackUntilMs;

    private Label _titleLabel;
    private Button _btnClose;
    private Label _traitLabel;
    private Label _statusLabel;
    private VBoxContainer _queueBox;
    private Label _queueLabel;
    private Button _btnCancel;
    private ProgressBar _queueBar;
    private Button _btnReinforce;
    private Button _btnRepair;
    private Button _btnGateToggle;
    private Button _btnAutoConvoy;
    private Button _btnInfantry;
    private Button _btnArcher;
    private Button _btnCavalry;
    private Button _btnSpear;
    private Label _feedbackLabel;

    public override void _Ready()
    {
        _titleLabel = GetNode<Label>("%TitleLabel");
        _btnClose = GetNode<Button>("%BtnClose");
        _traitLabel = GetNode<Label>("%TraitLabel");
        _statusLabel = GetNode<Label>("%StatusLabel");
        _queueBox = GetNode<VBoxContainer>("%QueueBox");
        _queueLabel = GetNode<Label>("%QueueLabel");
        _btnCancel = GetNode<Button>("%BtnCancel");
        _queueBar = GetNode<ProgressBar>("%QueueBar");
        _btnReinforce = GetNode<Button>("%BtnReinforce");
        _btnRepair = GetNode<Button>("%BtnRepair");
        _btnInfantry = GetNode<Button>("%BtnInfantry");
        _btnArcher = GetNode<Button>("%BtnArcher");
        _btnCavalry = GetNode<Button>("%BtnCavalry");
        _btnSpear = GetNode<Button>("%BtnSpear");
        _feedbackLabel = GetNode<Label>("%FeedbackLabel");

        _btnClose.Pressed += () => _commandController?.ClearFortressSelection();
        _btnCancel.Pressed += OnCancelTask;
        _btnReinforce.Pressed += OnReinforce;
        _btnRepair.Pressed += OnRepair;
        _btnGateToggle = new Button
        {
            Name = "BtnGateToggle",
            Text = "开启城门",
            FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            Visible = false,
        };
        _btnGateToggle.Pressed += OnToggleGate;
        _btnRepair.GetParent()?.AddChild(_btnGateToggle);
        _btnAutoConvoy = new Button
        {
            Name = "BtnAutoConvoy",
            Text = "自动发粮: 开",
            FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        _btnAutoConvoy.Pressed += OnToggleAutoConvoy;
        _btnRepair.GetParent()?.AddChild(_btnAutoConvoy);
        _btnInfantry.Pressed += () => OnRaise(UnitDefs.Infantry);
        _btnArcher.Pressed += () => OnRaise(UnitDefs.Archer);
        _btnCavalry.Pressed += () => OnRaise(UnitDefs.Cavalry);
        _btnSpear.Pressed += () => OnRaise(UnitDefs.Spearman);
    }

    public void Bind(BattleWorld world, CommandController commandController)
    {
        _world = world;
        _commandController = commandController;
    }

    public void UpdatePanel(BattleWorld world, CommandController commandController, bool forceRefresh = false)
    {
        _world = world;
        _commandController = commandController;
        if (world == null || commandController == null) { Visible = false; return; }

        int fid = commandController.SelectedFortressId;
        var f = (fid >= 0 && world.Fortresses != null) ? world.Fortresses.GetFortress(fid) : null;
        if (f == null || f.OwnerFaction != 0) { Visible = false; _fortressId = -1; return; }

        bool newlyOpened = !Visible || _fortressId != fid;
        _fortressId = fid;
        if (!Visible) Visible = true;

        ulong nowMs = Time.GetTicksMsec();
        if (!newlyOpened && !forceRefresh && (nowMs - _lastRefreshMs < 200)) return;
        _lastRefreshMs = nowMs;

        var prof = LogisticsDefs.GetFortressProfile(f.Archetype, f.Tier);
        string titleStr = !string.IsNullOrEmpty(f.DisplayName) ? f.DisplayName : $"{f.ArchetypeCn} · Lv.{f.Tier}";
        SetTxt(_titleLabel, titleStr);
        SetTxt(_traitLabel, $"特性: {prof.TraitCn}  ·  补给圈 {f.SupplyRadius:F0}m");

        var repSt = world.Fortresses.GetRepairStatus(fid);
        string wallTxt = "大营(无城防)";
        if (!f.IsCamp)
            wallTxt = repSt.NeedsRepair ? $"受损({repSt.BreachedCount}破/{repSt.DamagedCount}损/{repSt.LadderCount}梯)" : "城防完好";
        string grainLine = $"城仓存粮: {f.GrainStock:F0} / {f.MaxGrain:F0} (自产 +{f.GrainProdPerSec:F1}/s · 守军耗 -{f.GrainUpkeepPerSec:F1}/s)";
        SetTxt(_statusLabel, $"本城兵源: {f.Manpower:F0} / {f.MaxManpower:F0} (+{f.ManpowerRegen:F2}/s)\n产出: +{f.CoinIncome:F1} 军费/s  ·  {wallTxt}\n{grainLine}");

        bool hasQ = f.TaskQueue.Count > 0;
        _queueBox.Visible = hasQ;
        if (hasQ)
        {
            var head = f.TaskQueue[0];
            float pct = Math.Clamp((head.TotalTime - head.RemainingTime) / MathF.Max(0.01f, head.TotalTime) * 100.0f, 0.0f, 100.0f);
            string lblCn = head.Kind == new StringName("repair") ? "修缮城防" : LogisticsDefs.GetUnitRecruitDef(head.UnitType).LabelCn;
            SetTxt(_queueLabel, $"{lblCn} {pct:F0}%  (队列 {f.TaskQueue.Count}/{LogisticsDefs.MaxTaskQueueSize})");
            _queueBar.Value = pct;
        }

        var logi = world.Logistics;
        var reinf = logi.GetReinforceSummary(world, fid);
        _btnReinforce.Disabled = !reinf.Ok;
        if (reinf.Ok)
        {
            SetTxt(_btnReinforce, $"一键补员 +{reinf.Count} ({reinf.CoinCost:F0}金)");
            _btnReinforce.TooltipText = $"即时补足附近残部 (消耗 {reinf.CoinCost:F0} 军费 / {reinf.ManpowerCost:F0} 兵源, 快捷键 B)";
        }
        else
        {
            SetTxt(_btnReinforce, "一键补员 (B)");
            _btnReinforce.TooltipText = $"不可用: {reinf.Reason}";
        }

        var infChk = logi.CanRaiseSquad(world, fid, UnitDefs.Infantry);
        _btnInfantry.Disabled = !infChk.Ok;
        SetTxt(_btnInfantry, $"步兵营×{infChk.Count} ({infChk.CoinCost:F0}金)");
        _btnInfantry.TooltipText = infChk.Ok ? $"需 {infChk.CoinCost:F0} 军费 / {infChk.ManpowerCost:F0} 兵源 / {infChk.Duration:F1}s" : $"不可用: {infChk.Reason}";

        var arcChk = logi.CanRaiseSquad(world, fid, UnitDefs.Archer);
        _btnArcher.Disabled = !arcChk.Ok;
        SetTxt(_btnArcher, $"弓兵营×{arcChk.Count} ({arcChk.CoinCost:F0}金)");
        _btnArcher.TooltipText = arcChk.Ok ? $"需 {arcChk.CoinCost:F0} 军费 / {arcChk.ManpowerCost:F0} 兵源 / {arcChk.Duration:F1}s" : $"不可用: {arcChk.Reason}";

        var cavChk = logi.CanRaiseSquad(world, fid, UnitDefs.Cavalry);
        _btnCavalry.Disabled = !cavChk.Ok;
        SetTxt(_btnCavalry, $"征召骑兵队×{cavChk.Count} ({cavChk.CoinCost:F0}金 / {cavChk.ManpowerCost:F0}源)");
        _btnCavalry.TooltipText = cavChk.Ok ? $"需 {cavChk.CoinCost:F0} 军费 / {cavChk.ManpowerCost:F1} 兵源 / {cavChk.Duration:F1}s" : $"不可用: {cavChk.Reason}";
        var spearChk = logi.CanRaiseSquad(world, fid, UnitDefs.Spearman);
        _btnSpear.Disabled = !spearChk.Ok;
        SetTxt(_btnSpear, $"征召长枪兵营×{spearChk.Count} ({spearChk.CoinCost:F0}金 / {spearChk.ManpowerCost:F0}源)");
        _btnSpear.TooltipText = spearChk.Ok ? $"需 {spearChk.CoinCost:F0} 军费 / {spearChk.ManpowerCost:F1} 兵源 / {spearChk.Duration:F1}s" : $"不可用: {spearChk.Reason}";

        _btnRepair.Visible = !f.IsCamp;
        if (!f.IsCamp)
        {
            var repChk = logi.CanRepairFortress(world, fid);
            _btnRepair.Disabled = !repChk.Ok;
            SetTxt(_btnRepair, repChk.Ok ? $"修缮城防 ({repChk.CoinCost:F0}金)" : "修缮城防");
            _btnRepair.TooltipText = repChk.Ok ? $"修复所有城墙城门并移除云梯 (耗时 {LogisticsDefs.RepairTime:F1}s)" : repChk.Reason;
        }
        if (_btnGateToggle != null)
        {
            bool hasGate = !f.IsCamp && world.Fortresses.HasIntactGate(fid);
            _btnGateToggle.Visible = hasGate;
            if (hasGate)
            {
                bool open = world.Fortresses.AreFortressGatesOpen(fid);
                SetTxt(_btnGateToggle, open ? "关闭城门（当前敞开）" : "开启城门（当前紧闭）");
                _btnGateToggle.TooltipText = open
                    ? "立即合拢并锁定本城完好城门，阻拦敌军突入。"
                    : "手动大开本城城门并保持敞开，便于己方出城突袭或诱敌深入。";
            }
        }

        if (_btnAutoConvoy != null)
        {
            SetTxt(_btnAutoConvoy, f.AutoSendConvoys ? "自动发粮: 开" : "自动发粮: 关");
            _btnAutoConvoy.TooltipText = f.AutoSendConvoys
                ? "开启时，城仓存粮充裕会自动派运粮车驰援随军辎重车（半路可能被敌劫粮）。"
                : "已暂停本城自动发粮，保留粮草供本城守军。";
        }

        if (nowMs < _feedbackUntilMs && !string.IsNullOrEmpty(_lastFeedbackText))
            SetTxt(_feedbackLabel, _lastFeedbackText);
        else
            SetTxt(_feedbackLabel, (!reinf.Ok && !infChk.Ok) ? $"提示: {infChk.Reason}" : string.Empty);
    }

    private void ShowFeedback(string msg)
    {
        _lastFeedbackText = msg;
        _feedbackUntilMs = Time.GetTicksMsec() + 3000;
        UpdatePanel(_world, _commandController, true);
    }

    private void OnReinforce()
    {
        if (_world == null || _fortressId < 0) return;
        var res = _world.Logistics.ReinforceNearbySquads(_world, _fortressId);
        ShowFeedback(res.Ok ? $"已补员 +{res.Count} 人 (花费 {res.CoinCost:F0} 军费)" : $"补员失败: {res.Reason}");
    }

    private void OnRaise(StringName unitType)
    {
        if (_world == null || _fortressId < 0) return;
        var res = _world.Logistics.QueueRaiseSquad(_world, _fortressId, unitType);
        ShowFeedback(res.Ok ? $"已加入队列: {LogisticsDefs.GetUnitRecruitDef(unitType).LabelCn}" : $"无法征召: {res.Reason}");
    }

    private void OnRepair()
    {
        if (_world == null || _fortressId < 0) return;
        var res = _world.Logistics.QueueRepairFortress(_world, _fortressId);
        ShowFeedback(res.Ok ? $"已开始修缮城防 ({res.CoinCost:F0} 军费)" : $"无法修缮: {res.Reason}");
    }

    private void OnToggleGate()
    {
        if (_world == null || _fortressId < 0) return;
        bool nowOpen = _world.Fortresses.ToggleFortressGates(_world, _fortressId);
        ShowFeedback(nowOpen ? "城门已大开并保持敞开！" : "城门已紧闭落闩！");
    }

    private void OnToggleAutoConvoy()
    {
        if (_world == null || _fortressId < 0) return;
        var f = _world.Fortresses?.GetFortress(_fortressId);
        if (f == null) return;
        f.AutoSendConvoys = !f.AutoSendConvoys;
        ShowFeedback(f.AutoSendConvoys ? "已开启自动发粮车前往前线" : "已暂停本城自动发粮");
    }

    private void OnCancelTask()
    {
        if (_world == null || _fortressId < 0) return;
        var res = _world.Logistics.CancelLastTask(_world, _fortressId);
        if (res.Ok) ShowFeedback($"已取消任务，退还 {res.CoinCost:F0} 军费 / {res.ManpowerCost:F0} 兵源");
    }

    private static void SetTxt(Label lbl, string txt) { if (lbl != null && lbl.Text != txt) lbl.Text = txt; }
    private static void SetTxt(Button btn, string txt) { if (btn != null && btn.Text != txt) btn.Text = txt; }
}
