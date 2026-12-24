using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Unified ancient ink-wash council / event dialog (统一水墨议事弹窗).
/// Reused across Battlefield Parley (谈判), Post-Battle Prisoner Handling (战俘处置),
/// and upcoming Village / Dynamic World Events.
/// </summary>
public partial class InkEventDialog : Control
{
    public sealed class Choice
    {
        public string Label;
        public string SubText;
        public Color Accent = new("#D4A24C");
        public bool Enabled = true;
        public Action OnSelected;
    }

    public event Action Opened;
    public event Action Closed;

    public bool IsOpen { get; private set; }
    private bool _allowEscClose = true;

    private ColorRect _backdrop;
    private PanelContainer _card;
    private Label _titleLabel;
    private Label _subtitleLabel;
    private Label _bodyLabel;
    private VBoxContainer _choicesBox;

    public InkEventDialog()
    {
        Name = "InkEventDialog";
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Visible = false;
        ZIndex = 40;
    }

    public override void _Ready()
    {
        _backdrop = new ColorRect
        {
            Color = new Color(0.05f, 0.04f, 0.03f, 0.42f),
            MouseFilter = MouseFilterEnum.Stop,
        };
        _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_backdrop);

        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        _card = new PanelContainer
        {
            CustomMinimumSize = new Vector2(430.0f, 0.0f),
            MouseFilter = MouseFilterEnum.Stop,
        };
        var sb = new StyleBoxFlat
        {
            BgColor = new Color("#1B1714", 0.95f),
            BorderColor = new Color("#C8B48B", 0.72f),
            BorderWidthLeft = 2,
            BorderWidthRight = 2,
            BorderWidthTop = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
            ContentMarginLeft = 22,
            ContentMarginRight = 22,
            ContentMarginTop = 18,
            ContentMarginBottom = 18,
        };
        _card.AddThemeStyleboxOverride("panel", sb);
        center.AddChild(_card);

        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 10);
        _card.AddChild(stack);

        _titleLabel = new Label { HorizontalAlignment = HorizontalAlignment.Center };
        _titleLabel.AddThemeFontSizeOverride("font_size", 20);
        _titleLabel.AddThemeColorOverride("font_color", new Color("#F3E6C8"));
        stack.AddChild(_titleLabel);

        _subtitleLabel = new Label { HorizontalAlignment = HorizontalAlignment.Center };
        _subtitleLabel.AddThemeFontSizeOverride("font_size", 13);
        _subtitleLabel.AddThemeColorOverride("font_color", new Color("#C9B48B"));
        stack.AddChild(_subtitleLabel);

        var sep = new ColorRect { CustomMinimumSize = new Vector2(0.0f, 1.0f), Color = new Color("#A69270", 0.38f) };
        stack.AddChild(sep);

        _bodyLabel = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        _bodyLabel.AddThemeFontSizeOverride("font_size", 14);
        _bodyLabel.AddThemeColorOverride("font_color", new Color("#E4DAC4"));
        stack.AddChild(_bodyLabel);

        _choicesBox = new VBoxContainer();
        _choicesBox.AddThemeConstantOverride("separation", 7);
        stack.AddChild(_choicesBox);
    }

    public void OpenCustom(string title, string subtitle, string body, IReadOnlyList<Choice> choices, bool allowEscClose = true)
    {
        if (_card == null) return;
        _allowEscClose = allowEscClose;
        _titleLabel.Text = title ?? string.Empty;
        _subtitleLabel.Text = subtitle ?? string.Empty;
        _subtitleLabel.Visible = !string.IsNullOrEmpty(subtitle);
        _bodyLabel.Text = body ?? string.Empty;

        foreach (Node child in _choicesBox.GetChildren())
            child.QueueFree();

        foreach (var ch in choices)
        {
            var btn = new Button
            {
                CustomMinimumSize = new Vector2(380.0f, 40.0f),
                Disabled = !ch.Enabled,
                FocusMode = FocusModeEnum.None,
                MouseDefaultCursorShape = ch.Enabled ? CursorShape.PointingHand : CursorShape.Arrow,
                Alignment = HorizontalAlignment.Left,
                Text = string.IsNullOrEmpty(ch.SubText) ? $"  {ch.Label}" : $"  {ch.Label}    [{ch.SubText}]",
            };
            btn.AddThemeFontSizeOverride("font_size", 14);
            btn.AddThemeColorOverride("font_color", ch.Enabled ? new Color("#F5EAD2") : new Color("#8A8276"));
            btn.AddThemeColorOverride("font_hover_color", new Color("#FFFBF0"));

            var normal = new StyleBoxFlat
            {
                BgColor = new Color(0.16f, 0.13f, 0.11f, 0.92f),
                BorderColor = new Color(ch.Enabled ? ch.Accent : new Color("#554F47"), 0.72f),
                BorderWidthLeft = 4,
                BorderWidthRight = 1,
                BorderWidthTop = 1,
                BorderWidthBottom = 1,
                CornerRadiusTopLeft = 3,
                CornerRadiusTopRight = 3,
                CornerRadiusBottomLeft = 3,
                CornerRadiusBottomRight = 3,
                ContentMarginLeft = 10,
                ContentMarginRight = 10,
            };
            var hover = (StyleBoxFlat)normal.Duplicate();
            hover.BgColor = new Color(ch.Accent.Darkened(0.45f), 0.94f);
            hover.BorderColor = new Color(ch.Accent.Lightened(0.20f), 0.95f);

            btn.AddThemeStyleboxOverride("normal", normal);
            btn.AddThemeStyleboxOverride("hover", hover);
            btn.AddThemeStyleboxOverride("pressed", hover);
            btn.AddThemeStyleboxOverride("disabled", normal);

            var cb = ch.OnSelected;
            btn.Pressed += () =>
            {
                Close();
                cb?.Invoke();
            };
            _choicesBox.AddChild(btn);
        }

        if (!IsOpen)
        {
            IsOpen = true;
            Visible = true;
            Opened?.Invoke();
        }
    }

    public void OpenParley(BattleWorld world, ParleySystem.ParleyContext ctx, IReadOnlyList<int> selectedSquadIds, Vector2 clickPos, Action<string> onNotice)
    {
        if (world == null || ctx == null) return;
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        string relStr = DiplomacySystem.RelationLabelCn(ctx.Relation);
        string terrainNote = ctx.PlayerHasHighGround ? " · 我军占高地优势" : string.Empty;
        string body =
            $"附近兵力对比：我军 {ctx.PlayerStrength} 人（体力 {ctx.PlayerAvgStamina:F0}%）  vs  对方 {ctx.TargetStrength} 人（体力 {ctx.TargetAvgStamina:F0}%）{terrainNote}\n" +
            $"当前关系：{relStr}（好感 {ctx.Opinion:+0;-0;0}） · 阵前筹码：{ctx.Leverage:+0;-0;0} · 威望 {world.Reputation.Renown:F0}（{world.Reputation.GetAlignmentTitleCn()}）";

        var choices = new List<Choice>();
        if (ctx.Relation == DiplomaticRelation.Hostile || ctx.Relation == DiplomaticRelation.Neutral)
        {
            choices.Add(new Choice
            {
                Label = "议和停战 / 借道通行",
                SubText = $"{ctx.TruceCost:F0} 银 · 成率 {ctx.TruceChance * 100.0f:F0}%",
                Accent = new Color("#5CA87E"),
                Enabled = coin >= ctx.TruceCost,
                OnSelected = () => onNotice?.Invoke(ParleySystem.ExecuteTruce(world, ctx.TargetSquadId).NoticeCn),
            });
        }
        if (ctx.Relation != DiplomaticRelation.Allied)
        {
            choices.Add(new Choice
            {
                Label = "重金雇佣 / 结盟共战",
                SubText = $"{ctx.AllyCost:F0} 银 · 成率 {ctx.AllyChance * 100.0f:F0}%",
                Accent = new Color("#4F9BC4"),
                Enabled = coin >= ctx.AllyCost,
                OnSelected = () => onNotice?.Invoke(ParleySystem.ExecuteAlly(world, ctx.TargetSquadId).NoticeCn),
            });
        }
        choices.Add(new Choice
        {
            Label = "赠银示好",
            SubText = $"{ctx.GiftCost:F0} 银 · 好感 +22",
            Accent = new Color("#D4A24C"),
            Enabled = coin >= ctx.GiftCost,
            OnSelected = () => onNotice?.Invoke(ParleySystem.ExecuteGift(world, ctx.TargetSquadId).NoticeCn),
        });
        if (ctx.Relation != DiplomaticRelation.Allied)
        {
            string surSub = ctx.CanDemandSurrender
                ? $"成率 {ctx.SurrenderChance * 100.0f:F0}% · 满足{(ctx.IsEncircled ? "合围" : (!ctx.EnemyGeneralAlive ? "无主帅" : (ctx.IsStarving ? "断粮" : "谈判软化")))}"
                : ctx.SurrenderBlockReason;
            choices.Add(new Choice
            {
                Label = "阵前劝降 / 招安收编",
                SubText = surSub,
                Accent = new Color("#E5B84B"),
                Enabled = ctx.CanDemandSurrender,
                OnSelected = () => onNotice?.Invoke(ParleySystem.ExecuteDemandSurrender(world, ctx.TargetSquadId).NoticeCn),
            });
            choices.Add(new Choice
            {
                Label = "勒索买路钱（恶名）",
                SubText = $"得 {ctx.ExtortYield:F0} 银 · 成率 {ctx.ExtortChance * 100.0f:F0}% · 仁义 -10",
                Accent = new Color("#C4723B"),
                OnSelected = () => onNotice?.Invoke(ParleySystem.ExecuteExtort(world, ctx.TargetSquadId).NoticeCn),
            });
        }
        choices.Add(new Choice
        {
            Label = ctx.Relation == DiplomaticRelation.Hostile ? "谈崩！全军进攻" : "翻脸宣战！发起突袭",
            SubText = ctx.Relation == DiplomaticRelation.Truce || ctx.Relation == DiplomaticRelation.Allied ? "背约 仁义 -22" : "立即接战",
            Accent = new Color("#C84032"),
            OnSelected = () => onNotice?.Invoke(ParleySystem.ExecuteAttack(world, selectedSquadIds, ctx.TargetSquadId, clickPos).NoticeCn),
        });
        choices.Add(new Choice
        {
            Label = "暂且退下",
            SubText = "Esc",
            Accent = new Color("#7A7268"),
            OnSelected = () => { },
        });

        OpenCustom($"阵前议事 · {ctx.FactionName}", $"对方军力约 {ctx.TargetStrength} 人 · {relStr}", body, choices);
    }

    public void OpenPrisoners(BattleWorld world, ParleySystem.PendingPrisonerEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        string facName = FactionDefs.GetNameCn(ev.Faction);
        string body = $"此战大胜！我军阵前生擒 {ev.Count} 名{facName}溃兵，军前请示如何发落：";
        var choices = new List<Choice>
        {
            new()
            {
                Label = "审问军情（探知敌将性格与布防）",
                SubText = "仁义 -2 · 揭露敌将激进程度并标出敌军方位",
                Accent = new Color("#58A8C4"),
                OnSelected = () =>
                {
                    var res = ParleySystem.ResolvePrisoners(world, ev, PrisonerAction.Interrogate);
                    OpenIntelReport("审问降卒 · 敌情密报", $"{facName}战俘供词", res.NoticeCn, onNotice);
                },
            },
            new()
            {
                Label = "释放归乡",
                SubText = "仁义 +10 · 威望 +2 · 好感 +15",
                Accent = new Color("#5CA87E"),
                OnSelected = () => onNotice?.Invoke(ParleySystem.ResolvePrisoners(world, ev, PrisonerAction.Release).NoticeCn),
            },
            new()
            {
                Label = "收编入伍（直接补兵）",
                SubText = $"+{ev.Count} 名战兵 · 仁义 -2",
                Accent = new Color("#4F8EC4"),
                OnSelected = () => onNotice?.Invoke(ParleySystem.ResolvePrisoners(world, ev, PrisonerAction.Recruit).NoticeCn),
            },
            new()
            {
                Label = "充作随军后勤民夫",
                SubText = $"+{ev.Count} 民夫 · 提升休整/补给/兵力上限 · 仁义 -4",
                Accent = new Color("#D4A24C"),
                OnSelected = () => onNotice?.Invoke(ParleySystem.ResolvePrisoners(world, ev, PrisonerAction.ConscriptLogistics).NoticeCn),
            },
            new()
            {
                Label = "斩首立威（恶名）",
                SubText = "威望 +6 · 仁义 -16 · 震慑群敌",
                Accent = new Color("#C84032"),
                OnSelected = () => onNotice?.Invoke(ParleySystem.ResolvePrisoners(world, ev, PrisonerAction.Execute).NoticeCn),
            },
        };
        OpenCustom($"阵前受降 · {facName}", $"俘获降卒 {ev.Count} 人", body, choices);
    }

    public void OpenIntelReport(string title, string subtitle, string body, Action<string> onNotice = null)
    {
        var choices = new List<Choice>
        {
            new()
            {
                Label = "已知晓，即刻布阵应对",
                SubText = "Esc / 关闭",
                Accent = new Color("#D4A24C"),
                OnSelected = () =>
                {
                    if (!string.IsNullOrEmpty(body))
                        onNotice?.Invoke(body.Split('\n')[0]);
                },
            },
        };
        OpenCustom(title, subtitle, body, choices);
    }

    public void OpenVillageRecruit(BattleWorld world, VillageSystem.Village v, Action<string> onNotice)
    {
        if (world == null || v == null) return;
        float effOp = world.Villages.EffectiveOpinion(world, v);
        float discount = Math.Clamp(1.0f - effOp * 0.005f, 0.55f, 1.25f);
        int footCnt = Math.Min(14, Math.Max(6, v.Population - 4));
        int cavCnt = Math.Min(8, Math.Max(6, v.Population - 4));
        float infCost = MathF.Round(footCnt * 3.6f * discount);
        float arcCost = MathF.Round(footCnt * 4.8f * discount);
        float cavCost = MathF.Round(cavCnt * 7.5f * discount);
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        bool canRecruit = v.State != VillageState.Razed && v.Population >= 10 && effOp >= -15.0f;

        string body = $"【{v.NameCn}】现有人口 {v.Population} · 综合好感 {effOp:+0;-0;0} · 威望 {world.Reputation.Renown:F0}\n" +
            (canRecruit ? "乡中青壮愿投义师，请选择编练兵种：" : "民心抵触或青壮不足，暂无法和平募兵。");

        var choices = new List<Choice>
        {
            new()
            {
                Label = $"招募乡勇步兵（{footCnt} 人）",
                SubText = $"{infCost:F0} 银",
                Accent = new Color("#5CA87E"),
                Enabled = canRecruit && coin >= infCost,
                OnSelected = () => onNotice?.Invoke(world.Villages.RecruitFromVillage(world, v, UnitDefs.Infantry).NoticeCn),
            },
            new()
            {
                Label = $"招募乡勇弓手（{footCnt} 人）",
                SubText = $"{arcCost:F0} 银",
                Accent = new Color("#4F9BC4"),
                Enabled = canRecruit && coin >= arcCost,
                OnSelected = () => onNotice?.Invoke(world.Villages.RecruitFromVillage(world, v, UnitDefs.Archer).NoticeCn),
            },
            new()
            {
                Label = $"招募乡豪轻骑（{cavCnt} 人）",
                SubText = world.Reputation.Renown >= 30.0f ? $"{cavCost:F0} 银" : "需威望 ≥ 30",
                Accent = new Color("#E3B448"),
                Enabled = canRecruit && world.Reputation.Renown >= 30.0f && coin >= cavCost,
                OnSelected = () => onNotice?.Invoke(world.Villages.RecruitFromVillage(world, v, UnitDefs.Cavalry).NoticeCn),
            },
            new()
            {
                Label = "暂不招募",
                SubText = "Esc",
                Accent = new Color("#7A7268"),
                OnSelected = () => { },
            },
        };
        OpenCustom($"乡里募兵 · {v.NameCn}", $"人口 {v.Population} · 好感 {effOp:+0;-0;0}", body, choices);
    }

    public void OpenRefugeeEvent(BattleWorld world, WorldEventSystem.RefugeeEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        string atmo = WorldEventSystem.BuildBattleAtmosphereTag(world);
        string body = $"{atmo}\n行军古道上遇到一队逃离【{ev.SourceVillageName}】战火的流民（约 {ev.Count} 余青壮老弱），见我军旗号纷纷跪道哀告。军前请示处置：";
        var choices = new List<Choice>
        {
            new()
            {
                Label = "收留编入随军后勤民夫",
                SubText = $"20 银 · +{ev.Count} 民夫 · 仁义 +8",
                Accent = new Color("#5CA87E"),
                Enabled = coin >= 20.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveRefugees(world, ev, 0).NoticeCn),
            },
            new()
            {
                Label = "发放兵甲收编步兵",
                SubText = $"25 银 · +{ev.Count + 2} 步兵 · 仁义 +3",
                Accent = new Color("#4F8EC4"),
                Enabled = coin >= 25.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveRefugees(world, ev, 1).NoticeCn),
            },
            new()
            {
                Label = "赠银施粮放行",
                SubText = "15 银 · 仁义 +12 · 威望 +2",
                Accent = new Color("#D4A24C"),
                Enabled = coin >= 15.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveRefugees(world, ev, 2).NoticeCn),
            },
            new()
            {
                Label = "冷眼驱离",
                SubText = "无消耗 · 仁义 -8",
                Accent = new Color("#C45A46"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveRefugees(world, ev, 3).NoticeCn),
            },
        };
        OpenCustom("古道遇流民", $"流民 {ev.Count} 人", body, choices);
    }

    public void OpenCollusionWitnessed(BattleWorld world, WorldEventSystem.ActiveCollusion c, IReadOnlyList<int> selectedSquadIds, Action<string> onNotice)
    {
        if (world == null || c == null) return;
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        string body =
            "斥候亲眼目击：大周官军校尉正在与黑风山贼头领密会交接银两，企图暗中勾结夹击我军！\n" +
            "军机稍纵即逝，请主公定夺：";
        var choices = new List<Choice>
        {
            new()
            {
                Label = "趁其交易松懈，全军突袭！",
                SubText = "敌军措手不及，体力骤降 -28%",
                Accent = new Color("#C84032"),
                Enabled = selectedSquadIds != null && selectedSquadIds.Count > 0,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCollusionAction(world, c, 0, selectedSquadIds).NoticeCn),
            },
            new()
            {
                Label = "传告四乡，当众揭发官匪勾结！",
                SubText = "仁义 +15 · 威望 +6 · 周边村落与河谷乡勇倒向我军",
                Accent = new Color("#5CA87E"),
                OnSelected = () =>
                {
                    var res = WorldEventSystem.ResolveCollusionAction(world, c, 1, selectedSquadIds);
                    // Multi-branch follow-up step!
                    OpenCustom("丑闻传遍四乡 · 后续抉择", "民心激愤，乡勇来应",
                        res.NoticeCn + "\n四乡青壮与河谷乡勇群情激奋，已聚集于军前，主公意下如何？",
                        new List<Choice>
                        {
                            new()
                            {
                                Label = "号召乡里青壮助战（免费编练 10 名义士）",
                                SubText = "+10 义师步兵",
                                Accent = new Color("#4F9BC4"),
                                OnSelected = () =>
                                {
                                    world.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 10, world.GetPlayerArmyCenter() + new Vector2(8, 0), 0.0f, 5);
                                    onNotice?.Invoke("十名四乡义士愤然投军，愿随主公讨伐贪官污吏！");
                                },
                            },
                            new()
                            {
                                Label = "恳请四乡资助军饷（筹银 75）",
                                SubText = "+75 银 · 仁义 -3",
                                Accent = new Color("#D4A24C"),
                                OnSelected = () =>
                                {
                                    world.Logistics?.AddCoin(FactionDefs.Player, 75.0f);
                                    world.Reputation.AddAlignment(-3.0f);
                                    onNotice?.Invoke("乡绅与村民共筹军费 75 银相助义师！");
                                },
                            },
                        });
                },
            },
            new()
            {
                Label = "重金反策反山贼，当场背刺官军！",
                SubText = "65 银 · 黑风山贼立即倒戈与我结盟",
                Accent = new Color("#E3B448"),
                Enabled = coin >= 65.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCollusionAction(world, c, 2, selectedSquadIds).NoticeCn),
            },
            new()
            {
                Label = "按兵不动，暗中观望",
                SubText = "暂不介入",
                Accent = new Color("#7A7268"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCollusionAction(world, c, 3, selectedSquadIds).NoticeCn),
            },
        };
        OpenCustom("目击密约 · 官匪勾结", "两军正在交接银两", body, choices);
    }

    public void OpenStragglerEvent(BattleWorld world, WorldEventSystem.StragglerEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        string facName = FactionDefs.GetNameCn(ev.Faction);
        string body = $"前方遭遇 {ev.Count} 名激战后溃散疲惫的{facName}残兵，见我军旌旗蔽日，纷纷弃械乞降：";
        var choices = new List<Choice>
        {
            new()
            {
                Label = "准降收编入伍",
                SubText = $"+{ev.Count} 战兵 · 威望 +3 · 仁义 +4",
                Accent = new Color("#4F8EC4"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveStragglers(world, ev, 0).NoticeCn),
            },
            new()
            {
                Label = "缴械放归乡里",
                SubText = $"仁义 +10 · {facName}好感 +14",
                Accent = new Color("#5CA87E"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveStragglers(world, ev, 1).NoticeCn),
            },
            new()
            {
                Label = "不予受降，继续围剿",
                SubText = "仁义 -8",
                Accent = new Color("#C84032"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveStragglers(world, ev, 2).NoticeCn),
            },
        };
        OpenCustom($"残兵乞降 · {facName}", $"疲惫残部 {ev.Count} 人", body, choices);
    }

    public void OpenWinterFamineEvent(BattleWorld world, WorldEventSystem.WinterFamineEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        string body = $"隆冬岁寒，大军行经【{ev.VillageName}】，村老携乡民跪道泣诉冬粮断绝、老幼受冻：";
        var choices = new List<Choice>
        {
            new()
            {
                Label = "开囊赈灾，赠银买粮",
                SubText = "35 银 · 好感 +35 · 仁义 +14 · 免费获 5 名后勤民夫",
                Accent = new Color("#5CA87E"),
                Enabled = coin >= 35.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveWinterFamine(world, ev, 0).NoticeCn),
            },
            new()
            {
                Label = "以粮代饷，招募忠心乡勇",
                SubText = "30 银 · 直接得 10 名步兵 · 好感 +12",
                Accent = new Color("#4F9BC4"),
                Enabled = coin >= 30.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveWinterFamine(world, ev, 1).NoticeCn),
            },
            new()
            {
                Label = "军中亦缺冬粮，婉言谢绝",
                SubText = "无消耗",
                Accent = new Color("#7A7268"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveWinterFamine(world, ev, 2).NoticeCn),
            },
        };
        OpenCustom($"寒冬求赈 · {ev.VillageName}", "冬季村落事件", body, choices);
    }

    public void OpenCapturedDispatch(BattleWorld world, CourierSystem.CapturedDispatchEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        string atmo = WorldEventSystem.BuildBattleAtmosphereTag(world);
        string neighborLine = !string.IsNullOrEmpty(ev.WeakestNeighborName)
            ? $"信中提及邻城【{ev.WeakestNeighborName}】（约 {ev.WeakestNeighborStrength} 名守军）防务相对单薄。"
            : "信中绘有城防兵力配置与附近游骑暗桩。";
        string body = $"{atmo}\n我军成功截杀【{ev.FortressName}】突围求援骑兵，从其怀中搜出火漆密封的加密军令！{neighborLine}\n军机难得，主公欲如何利用此密信？";

        var choices = new List<Choice>
        {
            new()
            {
                Label = "破译布防密信（查明周边虚实）",
                SubText = "标出最空虚敌城与附近敌军 · 守军士气再 -6",
                Accent = new Color("#58A8C4"),
                OnSelected = () => onNotice?.Invoke(world.Couriers.ResolveCapturedDispatch(world, ev, 0).NoticeCn),
            },
            new()
            {
                Label = "伪造敌将手令（诱敌援军入伏击圈！）",
                SubText = "诱来 24 名疲惫中计援军（体力-32%/心神-25/士气-15）· 威望+3",
                Accent = new Color("#E3B448"),
                OnSelected = () => onNotice?.Invoke(world.Couriers.ResolveCapturedDispatch(world, ev, 1).NoticeCn),
            },
            new()
            {
                Label = "悬首城下示威（攻心瓦解守军）",
                SubText = "被围守军士气 -18 / 心神 -14 · 威望 +5 · 仁义 -6",
                Accent = new Color("#C84032"),
                OnSelected = () => onNotice?.Invoke(world.Couriers.ResolveCapturedDispatch(world, ev, 2).NoticeCn),
            },
        };
        OpenCustom($"截获密信 · {ev.FortressName}", "敌军求援信使已伏诛", body, choices);
    }

    public void OpenCastleTurncoat(BattleWorld world, WorldEventSystem.CastleTurncoatEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        float cost = world.Reputation.Alignment >= 25.0f ? 25.0f : 45.0f;
        string atmo = WorldEventSystem.BuildBattleAtmosphereTag(world);
        string body = $"{atmo}\n夜雾沉沉，【{ev.FortressName}】城墙暗角缒下一名军需小校求见主公，声称怨恨守将【{ev.CommanderName}】克扣军饷，愿为内应从城内偷偷拉开城门！\n（注：若敌将老谋深算，亦有可能是反间诱饵）";
        var choices = new List<Choice>
        {
            new()
            {
                Label = world.Reputation.Alignment >= 25.0f ? "以仁义感召并赏银定约（11秒后开城门）" : "重金买通，约定举火开门（11秒后开城门）",
                SubText = $"{cost:F0} 银 · 城门从内敞开（留神反间）",
                Accent = new Color("#E3B448"),
                Enabled = coin >= cost,
                OnSelected = () => onNotice?.Invoke(world.WorldEvents.ResolveCastleTurncoat(world, ev, 0).NoticeCn),
            },
            new()
            {
                Label = "当场扣押细作，严加盘问虚实",
                SubText = "识破真伪 + 揭露敌将性格与城防",
                Accent = new Color("#58A8C4"),
                OnSelected = () => onNotice?.Invoke(world.WorldEvents.ResolveCastleTurncoat(world, ev, 1).NoticeCn),
            },
            new()
            {
                Label = "不信叛徒，当众斩首以正军风",
                SubText = "威望 +3 · 仁义 -4",
                Accent = new Color("#C84032"),
                OnSelected = () => onNotice?.Invoke(world.WorldEvents.ResolveCastleTurncoat(world, ev, 2).NoticeCn),
            },
        };
        OpenCustom($"夜半细作 · {ev.FortressName}", "城内密使求见", body, choices);
    }

    public void OpenFieldMerchant(BattleWorld world, WorldEventSystem.FieldMerchantEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        string atmo = WorldEventSystem.BuildBattleAtmosphereTag(world);
        string mood = ev.ArmyTiredOrWounded ? "见我军将士征尘满面、颇有疲态，掌柜满面堆笑掀开油布：" : "见我军旗帜鲜明、军资充裕，掌柜忙不迭上前行礼：";
        string body = $"{atmo}\n一支行经【{ev.NearVillageName}】官道的乱世军需商队靠近我军大营，{mood}“将军可是要购置热食美酒、百炼兵甲，还是打探四方军情？”";
        var choices = new List<Choice>
        {
            new()
            {
                Label = "购热食烈酒犒赏三军",
                SubText = "30 银 · 全军体力+32 / 心神+28 / 士气+14",
                Accent = new Color("#5CA87E"),
                Enabled = coin >= 30.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveFieldMerchant(world, ev, 0).NoticeCn),
            },
            new()
            {
                Label = "高价收购百炼精甲强弓",
                SubText = "55 银 · 主力部队集体 +75 战历经验晋升老兵",
                Accent = new Color("#4F9BC4"),
                Enabled = coin >= 55.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveFieldMerchant(world, ev, 1).NoticeCn),
            },
            new()
            {
                Label = "买断商路四方密报",
                SubText = "25 银 · 小地图标出 260m 内敌城与敌军",
                Accent = new Color("#D4A24C"),
                Enabled = coin >= 25.0f,
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveFieldMerchant(world, ev, 2).NoticeCn),
            },
            new()
            {
                Label = "军情紧急，强征商队粮饷民夫（恶名）",
                SubText = "+70 银 / +4 民夫 · 仁义 -12 · 村落好感暴跌",
                Accent = new Color("#C84032"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveFieldMerchant(world, ev, 3).NoticeCn),
            },
            new()
            {
                Label = "暂无需采购，放其通行",
                SubText = "Esc",
                Accent = new Color("#7A7268"),
                OnSelected = () => { },
            },
        };
        OpenCustom("乱世行商 · 战地暗市", $"官道商队 · 近【{ev.NearVillageName}】", body, choices);
    }

    public void OpenCampNight(BattleWorld world, WorldEventSystem.CampNightEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        float coin = world.IsSandboxMode ? 9999.0f : (world.Logistics?.GetCoin(FactionDefs.Player) ?? 0.0f);
        if (ev.Variant == 0)
        {
            string body = $"{ev.AtmosphereTag}\n夜深营静，连番苦战令新卒神经紧绷，几个营帐悄然流传起“荒野鬼火索命”的妖言，士卒辗转难眠！";
            var choices = new List<Choice>
            {
                new() { Label = "主帅亲提灯笼巡营，与士卒同宿", SubText = "全军心神+22 / 士气+10 / 仁义+4（亲卫微疲）", Accent = new Color("#5CA87E"), OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 0).NoticeCn) },
                new() { Label = "严令军中噤声，造谣者立斩", SubText = "全军士气+14 · 仁义-4", Accent = new Color("#C84032"), OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 1).NoticeCn) },
                new() { Label = "生火熬煮姜汤热粥压惊", SubText = "15 银 · 全军心神+30 / 士气+12", Accent = new Color("#D4A24C"), Enabled = coin >= 15.0f, OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 2).NoticeCn) },
            };
            OpenCustom("中军夜话 · 营中妖言", "夜间军心暗流", body, choices);
        }
        else if (ev.Variant == 1)
        {
            string body = $"{ev.AtmosphereTag}\n篝火旁，几名满身旧伤的老卒正给新兵讲述当年破阵斩将的旧事，营中气氛渐渐炽热起来：";
            var choices = new List<Choice>
            {
                new() { Label = "赐酒赏银，表扬老卒战功", SubText = "18 银 · 该部 +45 经验 / 士气+15", Accent = new Color("#E3B448"), Enabled = coin >= 18.0f, OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 0).NoticeCn) },
                new() { Label = "顺势围炉推演明日战法", SubText = "心神+14 · 主帅【战吼】冷却立即刷新", Accent = new Color("#4F9BC4"), OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 1).NoticeCn) },
            };
            OpenCustom("中军夜话 · 老卒论兵", "篝火聚义", body, choices);
        }
        else
        {
            string body = $"{ev.AtmosphereTag}\n外围暗哨押来一名在林边窥探营盘的落魄游士，其行囊里夹着半卷周边山川图与敌营旗号草图：";
            var choices = new List<Choice>
            {
                new() { Label = "松绑赐座，重金礼聘为随军向导", SubText = "20 银 · 揭露敌将性格与实时方位 · 威望+2", Accent = new Color("#5CA87E"), Enabled = coin >= 20.0f, OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 0).NoticeCn) },
                new() { Label = "严刑拷问其背后主使", SubText = "强取敌将情报 · 仁义-6", Accent = new Color("#C84032"), OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 1).NoticeCn) },
                new() { Label = "留图放人，不杀无辜文士", SubText = "仁义+6", Accent = new Color("#7A7268"), OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveCampNight(world, ev, 2).NoticeCn) },
            };
            OpenCustom("中军夜话 · 暗哨获士", "营外偶获游士", body, choices);
        }
    }

    public void OpenGeneralChallenge(BattleWorld world, WorldEventSystem.GeneralChallengeEvent ev, Action<string> onNotice)
    {
        if (world == null || ev == null) return;
        string atmo = WorldEventSystem.BuildBattleAtmosphereTag(world);
        string facName = FactionDefs.GetNameCn(ev.EnemyFaction);
        string taunt = ev.EnemyTrait switch
        {
            GeneralSystem.GeneralTrait.Reckless => $"“听说对面来的是什么【{world.Reputation.GetAlignmentTitleCn()}】？可敢出阵与某【{ev.EnemyGeneralName}】决一死战，莫做缩头乌龟！”",
            GeneralSystem.GeneralTrait.Cunning => $"“久闻足下大名，然兵凶战危，山谷多险。若愿阵前堂堂一战，某【{ev.EnemyGeneralName}】当扫榻相迎。”",
            GeneralSystem.GeneralTrait.Cautious => $"“此乃{facName}防区，尔等速速退兵！若敢进犯半步，必叫尔等有来无回！”",
            _ => $"“两军既已相遇，何必藏头露尾？【{ev.EnemyGeneralName}】在此候教！”",
        };
        string body = $"{atmo}\n阵前驰来一骑{facName}信使，高声宣读敌将【{ev.EnemyGeneralName}】亲笔战书：\n{taunt}";
        var choices = new List<Choice>
        {
            new()
            {
                Label = "欣然应战！鸣鼓催阵正面决胜",
                SubText = "全军15s激昂(攻+16%/士气+15) · 威望+4 · 敌将亲率本阵压上",
                Accent = new Color("#E3B448"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveGeneralChallenge(world, ev, 0).NoticeCn),
            },
            new()
            {
                Label = "遣使虚与委蛇，暗调两翼合围",
                SubText = "敌将部阵迟疑减速 6.5s · 仁义 -5",
                Accent = new Color("#58A8C4"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveGeneralChallenge(world, ev, 1).NoticeCn),
            },
            new()
            {
                Label = "高挂免战牌，稳守蓄锐待时",
                SubText = "全军体力+20 / 心神+16 · 士气-5（悍勇敌将将怒而强攻！）",
                Accent = new Color("#5CA87E"),
                OnSelected = () => onNotice?.Invoke(WorldEventSystem.ResolveGeneralChallenge(world, ev, 2).NoticeCn),
            },
        };
        OpenCustom($"阵前战书 · {ev.EnemyGeneralName}", $"{facName}主将叫阵", body, choices);
    }

    public void OpenGameOver(string generalName, BattleWorld world, Action onRestart, Action onMainMenu)
    {
        int mins = world != null ? (int)(world.SimTime / 60.0f) : 0;
        int secs = world != null ? (int)(world.SimTime % 60.0f) : 0;
        int killed = world?.DeadCount ?? 0;
        int intercepted = world?.Couriers?.TotalCouriersIntercepted ?? 0;
        string body =
            $"主帅【{generalName}】已在乱军之中力战阵亡，中军帅旗倾倒，全军失去统御！\n\n" +
            $"本局历时：{mins:D2}:{secs:D2}  ·  战场阵亡总数：{killed} 人\n" +
            $"威望：{world?.Reputation?.Renown ?? 0.0f:F0}  ·  截杀敌方求援信使：{intercepted} 骑";

        var choices = new List<Choice>
        {
            new()
            {
                Label = "重整旗鼓 · 重新开始本局",
                SubText = "重置当前战场",
                Accent = new Color("#D4A24C"),
                OnSelected = onRestart,
            },
            new()
            {
                Label = "暂退沙场 · 返回主菜单",
                SubText = "切换模式或关卡",
                Accent = new Color("#7A7268"),
                OnSelected = onMainMenu,
            },
        };
        OpenCustom("主帅阵亡 · 战役失败", "帅旗倾倒，大势已去", body, choices, allowEscClose: false);
    }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        _allowEscClose = true;
        Visible = false;
        Closed?.Invoke();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!IsOpen || !_allowEscClose) return;
        if (@event is InputEventKey key && key.Pressed && !key.Echo && key.Keycode == Key.Escape)
        {
            Close();
            GetViewport().SetInputAsHandled();
        }
    }
}
