using System;
using System.Collections.Generic;
using Conquerer.Audio;
using Conquerer.Data;
using Conquerer.Render;
using Conquerer.Sim;
using Conquerer.Ui;
using Godot;

namespace Conquerer;

/// <summary>
/// Code-First root scene controller (attached to scenes/main.tscn).
/// Assembles BattleWorld, BattlefieldView, CameraController, CommandController, HudOverlay,
/// FortressPanel, SandboxPanel, and MenuOverlay in pure C#.
/// Ported from src/main.gd.
/// </summary>
public partial class Main : Node2D
{
    public const int DemoSeed = 42;
    public const int RiverTerrainSeed = 101;
    public const int SiegeTerrainSeed = 202;
    public const int InfiniteWorldSeed = 303;
    public const int MaxTicksPerFrame = 2;
    public const float MaxSimBudgetPerFrameMs = 10.0f;
    public const float SpikeWarnThresholdMs = 20.0f;
    public const float PeakWindowSec = 2.0f;
    public const int DefaultMaxFps = 120;
    public const int LowPowerMaxFps = 60;
    public const bool DefaultFogOfWar = false;
    public const float CameraFortressRefreshM = 32.0f;

    private static readonly string[] TerrainDebugViews =
        { "Final", "Height", "Normal", "Slope", "Hillshade", "Cast shadow", "Straight ridge spine", "Base color" };

    public enum MapMode
    {
        InfiniteWorld = 0,
        SiegeValley = 1,
        RiverValley = 2,
        FlatSandbox = 3,
        SandboxLab = 4,
        FieldPractice = 5,
        CanyonAmbush = 6,
        LureSiege = 7,
        MountainPass = 8,
    }

    [Export] public bool InkWaterEnabled { get; set; } = true;

    public BattleWorld World { get; private set; }
    public BattlefieldView BattlefieldView { get; private set; }
    public BattlefieldView3D BattlefieldView3D { get; private set; }
    public TacticalOverlay3D TacticalOverlay3D { get; private set; }
    public CameraController Camera { get; private set; }
    public CameraController3D Camera3D { get; private set; }
    public bool Is25DMode { get; private set; } = true;
    public CommandController CommandController { get; private set; }
    public HudOverlay Hud { get; private set; }
    public FortressPanel FortressPanel { get; private set; }
    public SandboxPanel SandboxPanel { get; private set; }
    public MenuOverlay MenuOverlay { get; private set; }
    public BattleAudioEngine AudioEngine { get; private set; }

    public int CurrentMapMode = (int)MapMode.InfiniteWorld;
    public int SandboxPresetId;
    public float TimeScale;

    private float _pressureUntil;
    private readonly List<BattleWorld.RecruitSearchState> _recruitQueue = new();
    private ulong _nextSpikeWarnUsec;
    private float _lastNonzeroSpeed = 1.0f;
    private float _speedBeforeMenu = 1.0f;
    private float _speedBeforeDialog = 1.0f;
    private bool _dialogPausedSim;
    private float _accumulator;
    private float _avgTickMs;
    private float _avgRenderSyncMs;
    private float _peak2sMs;
    private readonly List<Vector2> _frameSamples = new();
    private float _wallTimeSec;
    private Vector2 _lastFortressScanCenter = Vector2.Inf;
    private float _lastFortressScanRadius;
    private int _terrainDebugView;
    private int _lastAtmoVer3D = -1;
    private BattleWorld _lastAtmoWorld3D;
    private float _nextMinimapSyncSec;
    private float _nextEncounterCamSec;

    public override void _Ready()
    {
        Engine.MaxFps = DefaultMaxFps;
        World = new BattleWorld(DemoSeed);
        LoadCurrentMap(true);

        Camera = new CameraController { Name = "CameraController" };
        AddChild(Camera);
        Camera.Zoom = new Vector2(0.70f, 0.70f);

        Camera3D = new CameraController3D { Name = "CameraController3D", Terrain = World.Terrain };
        AddChild(Camera3D);

        BattlefieldView = new BattlefieldView { Name = "BattlefieldView" };
        AddChild(BattlefieldView);
        BattlefieldView.TerrainLayer.BackgroundStreaming = true;
        BattlefieldView.Setup(World);
        SetInkWater(InkWaterEnabled);

        BattlefieldView3D = new BattlefieldView3D { Name = "BattlefieldView3D" };
        AddChild(BattlefieldView3D);

        TacticalOverlay3D = new TacticalOverlay3D { Name = "TacticalOverlay3D" };
        AddChild(TacticalOverlay3D);

        CommandController = new CommandController
        {
            Name = "CommandController",
            World = World,
            Renderer = BattlefieldView,
        };
        CommandController.TogglePauseRequested += OnTogglePause;
        CommandController.SpeedSelected += OnSpeedSelected;
        CommandController.ResetRequested += OnResetBattle;
        CommandController.ToggleTerrainRequested += OnCycleMapMode;
        CommandController.OpenMenuRequested += OnTogglePauseMenu;
        CommandController.SelectNearestFortressRequested += OnSelectNearestFortress;
        CommandController.ArmyRadialRequested += OnArmyRadialRequested;
        CommandController.VillageRadialRequested += OnVillageRadialRequested;
        CommandController.DeserterRadialRequested += OnDeserterRadialRequested;
        CommandController.OwnSquadRadialRequested += OnOwnSquadRadialRequested;
        CommandController.TacticalHintRequested += msg => Hud?.ShowRosterNotice(World, msg);
        CommandController.OrderSoundRequested += (key, pos) => AudioEngine?.PlayOrderKey(key, pos);
        AddChild(CommandController);

        AudioEngine = new BattleAudioEngine { Name = "BattleAudioEngine" };
        AddChild(AudioEngine);

        Hud = ResourceLoader.Load<PackedScene>("res://scenes/ui/hud_overlay.tscn").Instantiate<HudOverlay>();
        Hud.Name = "HudOverlay";
        AddChild(Hud);
        Hud.BindCommandController(CommandController);
        Hud.TogglePauseRequested += OnTogglePause;
        Hud.SpeedSelected += OnSpeedSelected;
        Hud.MenuRequested += OnTogglePauseMenu;
        Hud.FocusArmyRequested += OnFocusArmy;
        Hud.FocusEnemyFortRequested += OnFocusEnemyFort;
        Hud.CycleMapRequested += OnCycleMapMode;
        Hud.TestReinforceRequested += OnTestReinforce;
        Hud.CycleTimeRequested += OnCycleTimePhase;
        Hud.CycleSeasonRequested += OnCycleSeason;
        Hud.CycleWeatherRequested += OnCycleWeather;
        Hud.ToggleLighting3DRequested += OnToggleLighting3D;
        Hud.SetLighting3DButtonState(BattlefieldView.Lighting3DEnabled);
        Hud.MinimapFocusRequested += pos => FocusActiveCamera(pos);
        Hud.MinimapMoveRequested += OnMinimapMoveRequested;
        Hud.EventDialogOpened += OnEventDialogOpened;
        Hud.EventDialogClosed += OnEventDialogClosed;
        Hud.UiTickRequested += () => AudioEngine?.PlayUi(BattleAudioEngine.SfxKind.UiClick, -11.0f, 0.04f);
        Hud.SetTestReinforceVisible(CurrentMapMode == (int)MapMode.FieldPractice);

        World.PrisonersCaptured += OnPrisonersCaptured;
        World.Generals.PlayerAvatarFallen += OnPlayerAvatarFallen;
        World.Generals.WarcryTriggered += pos => AudioEngine?.PlayWorld(BattleAudioEngine.SfxKind.WarcryHorn, pos, 180.0f, 0.0f, 0.03f);
        World.ImpactVfxRequested += (attSid, targetSid, flags) =>
        {
            AudioEngine?.OnCombatImpact(World, targetSid, flags);
            BattlefieldView3D?.OnCombatImpact(World, attSid, targetSid, flags);
        };
        World.BleedVfxRequested += (_, defenderSid, splatterDir, fatal) =>
            BattlefieldView3D?.AddBloodDecalForSoldier(World, defenderSid, splatterDir, fatal);
        World.ArrowEnvironmentEvent += (fromM, toM, _, _) => AudioEngine?.OnArrowEvent(fromM, toM);
        World.Fortresses.GateToggled += (pos, opened) => AudioEngine?.PlayGateToggle(pos, opened);
        World.Couriers.CourierAlertFired += (_, _) => AudioEngine?.PlayUi(BattleAudioEngine.SfxKind.CourierAlert, -5.0f, 0.04f);
        World.Couriers.DistressDispatchCaptured += OnDistressDispatchCaptured;
        World.TacticalNotice += msg => Hud?.ShowRosterNotice(World, msg);
        World.Villages.NoticeRequested += msg => Hud.ShowRosterNotice(World, msg);
        World.GrainLogistics.GrainSeized += (_, _) => AudioEngine?.PlayUi(BattleAudioEngine.SfxKind.CoinTrade, -3.5f, 0.04f);
        World.WorldEvents.NoticeRequested += msg => Hud.ShowRosterNotice(World, msg);
        World.WorldEvents.RefugeeEncountered += OnRefugeeEncountered;
        World.WorldEvents.CollusionWitnessed += OnCollusionWitnessed;
        World.WorldEvents.StragglerEncountered += OnStragglerEncountered;
        World.WorldEvents.WinterFamineEncountered += OnWinterFamineEncountered;
        World.WorldEvents.CastleTurncoatEncountered += OnCastleTurncoatEncountered;
        World.WorldEvents.FieldMerchantEncountered += OnFieldMerchantEncountered;
        World.WorldEvents.CampNightEncountered += OnCampNightEncountered;
        World.WorldEvents.GeneralChallengeEncountered += OnGeneralChallengeEncountered;

        FortressPanel = ResourceLoader.Load<PackedScene>("res://scenes/ui/fortress_panel.tscn").Instantiate<FortressPanel>();
        FortressPanel.Name = "FortressPanel";
        AddChild(FortressPanel);
        FortressPanel.Bind(World, CommandController);

        SandboxPanel = ResourceLoader.Load<PackedScene>("res://scenes/ui/sandbox_panel.tscn").Instantiate<SandboxPanel>();
        SandboxPanel.Name = "SandboxPanel";
        AddChild(SandboxPanel);
        SandboxPanel.PresetSelected += OnSandboxSelectPreset;
        SandboxPanel.SpawnRequested += OnSandboxSpawn;
        SandboxPanel.ToggleAiRequested += OnSandboxToggleAi;
        SandboxPanel.DeployLadderRequested += OnSandboxDeployLadder;
        SandboxPanel.ToggleGatesRequested += OnSandboxToggleGates;
        SandboxPanel.HealAllRequested += OnSandboxHealAll;
        SandboxPanel.ClearFactionRequested += OnSandboxClearFaction;

        MenuOverlay = ResourceLoader.Load<PackedScene>("res://scenes/ui/menu_overlay.tscn").Instantiate<MenuOverlay>();
        MenuOverlay.Name = "MenuOverlay";
        AddChild(MenuOverlay);
        MenuOverlay.StartCampaignRequested += OnStartCampaign;
        MenuOverlay.VeteranCampaignRequested += StartWithVeterans;
        MenuOverlay.ResumeRequested += OnResumeFromMenu;
        MenuOverlay.RestartRequested += OnRestartFromMenu;
        MenuOverlay.MapModeSelected += OnMenuSelectMap;
        MenuOverlay.ReturnToMainMenuRequested += OnReturnToMainMenu;
        MenuOverlay.QuitRequested += OnQuitGame;

        SelectInitialSquad();
        Set25DMode(true);
        var ist = CommandController.BuildInteractionState();
        BattlefieldView.Sync(World, ist, ist, GetActiveCameraCenterM(), GetActiveViewHalfM(), GetActiveCameraZoom(), false);
        OpenMainMenu();
    }

    public Vector2 GetActiveCameraCenterM() =>
        Is25DMode && Camera3D != null ? Camera3D.GetCenterMeters() : Camera.GetCenterMeters();

    public Vector2 GetActiveViewHalfM() =>
        Is25DMode && Camera3D != null ? Camera3D.GetViewHalfExtentsMeters() : Camera.GetViewHalfExtentsMeters();

    public float GetActiveCameraZoom() =>
        Is25DMode && Camera3D != null ? Camera3D.GetEquivalentZoom2D() : Camera.Zoom.X;

    public void FocusActiveCamera(Vector2 targetM)
    {
        Camera?.FocusOnMeters(targetM);
        Camera3D?.FocusOnMeters(targetM);
    }

    public void Set25DMode(bool enabled)
    {
        Is25DMode = enabled;
        if (Camera3D != null)
        {
            Camera3D.Terrain = World?.Terrain;
            Camera3D.SetActive(enabled);
        }
        if (BattlefieldView3D != null)
            BattlefieldView3D.SetActive(enabled);
        if (TacticalOverlay3D != null)
            TacticalOverlay3D.SetActive(enabled);
        if (BattlefieldView != null)
        {
            BattlefieldView.Visible = !enabled;
            BattlefieldView.SetLighting3DEnabled(!enabled);
        }
        if (Camera != null)
            Camera.Enabled = !enabled;
        if (CommandController != null)
            CommandController.CustomMouseWorldMetersProvider = enabled && Camera3D != null
                ? () => Camera3D.GetMouseWorldMeters()
                : null;
        _lastAtmoVer3D = -1;
        Hud?.SetLighting3DButtonState(enabled || (BattlefieldView?.Lighting3DEnabled ?? false));
    }

    private void SelectInitialSquad()
    {
        CommandController.ClearSelection();
        foreach (var squad in World.Squads)
            if (squad.Faction == 0 && !squad.IsBaggageTrain && !squad.IsGrainConvoy && World.GetSquadAliveCount(squad.Id) > 0)
            {
                CommandController.SelectSingle(squad.Id);
                break;
            }
    }

    private void SetInkWater(bool enabled)
    {
        InkWaterEnabled = enabled;
        BattlefieldView.TerrainLayer.SetTerrainShaderParam("ink_water_enabled", enabled);
        BattlefieldView.BattleVfx.SetInkWaterEnabled(enabled);
    }

    public override void _ExitTree() => World?.RoadStream.Dispose();

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventKey kev && kev.Pressed && !kev.Echo)
        {
            if (kev.Keycode == Key.F5 && Hud.Visible && !MenuOverlay.IsOpen)
            {
                if (CurrentMapMode != (int)MapMode.InfiniteWorld)
                    Hud.ShowRosterNotice(World, "仅城池战役可记录军籍");
                else
                {
                    var roster = VeteranRoster.Capture(World);
                    Hud.ShowRosterNotice(World, roster.Soldiers.Length == 0 ? "暂无经验，原军籍保留"
                        : roster.Save(RosterPath) ? $"军籍已更新 · {roster.Soldiers.Length} 人" : "军籍保存失败");
                }
                GetViewport().SetInputAsHandled();
            }
            else if (kev.Keycode == Key.F9 && Hud.Visible)
            {
                bool muted = AudioEngine != null && AudioEngine.ToggleMute();
                Hud.ToggleNoticeSound();
                Hud.ShowRosterNotice(World, muted ? "战场音效已静音 [F9]" : "战场音效已开启 [F9]");
                GetViewport().SetInputAsHandled();
            }
            else if (kev.Keycode == Key.F6)
            {
                SetInkWater(!InkWaterEnabled);
                GD.Print("F6: ", InkWaterEnabled ? "山水增强" : "原版画面");
                GetViewport().SetInputAsHandled();
            }
            else if (kev.Keycode == Key.F10 && Hud.Visible)
            {
                OnToggleLighting3D();
                GetViewport().SetInputAsHandled();
            }
            else if (kev.Keycode == Key.F11 && Hud.Visible)
            {
                var curCenter = GetActiveCameraCenterM();
                Set25DMode(!Is25DMode);
                FocusActiveCamera(curCenter);
                Hud.ShowRosterNotice(World, Is25DMode
                    ? "已切换至真 2.5D 立体战场（Q/E 或 Alt+中键旋转镜头）[F11]"
                    : "已切换回 2D 正俯视战场 [F11]");
                GetViewport().SetInputAsHandled();
            }
            else if (kev.Keycode == Key.F8)
            {
                Engine.MaxFps = Engine.MaxFps != LowPowerMaxFps ? LowPowerMaxFps : DefaultMaxFps;
                GetViewport().SetInputAsHandled();
            }
            else if (kev.Keycode == Key.F7 && World != null && World.IsInfiniteWorld)
            {
                _terrainDebugView = (_terrainDebugView + 1) % TerrainDebugViews.Length;
                BattlefieldView.TerrainLayer.SetTerrainShaderParam("debug_view", _terrainDebugView);
                GD.Print("Terrain debug: ", TerrainDebugViews[_terrainDebugView]);
                GetViewport().SetInputAsHandled();
            }
            else if (kev.Keycode == Key.V && World != null)
            {
                World.FogOfWarEnabled = !World.FogOfWarEnabled;
                World.RefreshVision();
                GetViewport().SetInputAsHandled();
            }
        }
    }

    private void LoadCurrentMap(bool menuPreview = false)
    {
        _pressureUntil = 0.0f;
        _recruitQueue.Clear();
        _lastFortressScanCenter = Vector2.Inf;
        _lastFortressScanRadius = 0.0f;
        switch ((MapMode)CurrentMapMode)
        {
            case MapMode.InfiniteWorld:
            case MapMode.FieldPractice:
                bool cities = CurrentMapMode == (int)MapMode.InfiniteWorld && !menuPreview;
                World.SetupInfiniteWorldDemo(InfiniteWorldSeed, (int)GD.Randi(), cities, true);
                break;
            case MapMode.SiegeValley:
                World.SetupSiegeValleyDemo(SiegeTerrainSeed, DemoSeed);
                break;
            case MapMode.RiverValley:
                World.SetupRiverValleyDemo(RiverTerrainSeed, DemoSeed);
                break;
            case MapMode.SandboxLab:
                World.SetupSandboxMode(SandboxPresetId, DemoSeed);
                break;
            case MapMode.CanyonAmbush:
                World.SetupCanyonAmbushScenario(DemoSeed);
                break;
            case MapMode.LureSiege:
                World.SetupLureSiegeScenario(DemoSeed);
                break;
            case MapMode.MountainPass:
                World.SetupMountainPassScenario(DemoSeed);
                break;
            default:
                World.SetupDemoBattle(DemoSeed);
                break;
        }
        bool scenarioFog = CurrentMapMode is (int)MapMode.CanyonAmbush or (int)MapMode.LureSiege or (int)MapMode.MountainPass;
        World.FogOfWarEnabled = DefaultFogOfWar && !menuPreview && (World.IsInfiniteWorld || scenarioFog);
        World.RefreshVision();
        Hud?.SetTestReinforceVisible(CurrentMapMode == (int)MapMode.FieldPractice);
        BattlefieldView?.BattleVfx.Sync(World, World.SimTime, new Rect2());
        if (!menuPreview && !string.IsNullOrEmpty(World.ScenarioObjective))
            Hud?.ShowRosterNotice(World, World.ScenarioObjective);
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        ulong frameT0 = Time.GetTicksUsec();
        _wallTimeSec += dt;
        if (World.PerfStats.GetValueOrDefault("frame_total_ms") > SpikeWarnThresholdMs || _recruitQueue.Count > 1)
            _pressureUntil = _wallTimeSec + 0.45f;
        BattlefieldView.TerrainLayer.FramePressure = _wallTimeSec < _pressureUntil;
        World.BeginPerfFrame();
        if (_recruitQueue.Count > 0) ProcessRecruit();
        float recruitMs = (Time.GetTicksUsec() - frameT0) / 1000.0f;
        World.PerfStats["recruit_ms"] = recruitMs;

        Camera.CommanderLockEnabled = false;
        World.AvatarMoveInput = Vector2.Zero;
        World.AvatarSprintInput = false;

        if (TimeScale > 0.0f)
        {
            _accumulator += MathF.Min(dt, 0.05f) * TimeScale;
            float maxBacklog = BattleWorld.FixedDt * MaxTicksPerFrame;
            if (_accumulator > maxBacklog) _accumulator = maxBacklog;
            int steps = 0;
            float simSpentMs = recruitMs;
            while (_accumulator >= BattleWorld.FixedDt && steps < MaxTicksPerFrame)
            {
                if (steps > 0 && simSpentMs >= MaxSimBudgetPerFrameMs) break;
                ulong t0 = Time.GetTicksUsec();
                World.Step(BattleWorld.FixedDt);
                float tickMs = (Time.GetTicksUsec() - t0) / 1000.0f;
                simSpentMs += tickMs;
                _avgTickMs = _avgTickMs <= 0.0f ? tickMs : Mathf.Lerp(_avgTickMs, tickMs, 0.15f);
                _accumulator -= BattleWorld.FixedDt;
                steps++;
            }
        }

        if (Camera3D != null) Camera3D.Terrain = World.Terrain;
        var camCenterM = GetActiveCameraCenterM();
        var viewHalfM = GetActiveViewHalfM();
        float activeZoom = GetActiveCameraZoom();
        AudioEngine?.UpdateListener(World, camCenterM, activeZoom, TimeScale > 0.0f && !MenuOverlay.IsOpen, dt);

        if (World.IsInfiniteWorld && _wallTimeSec >= _nextEncounterCamSec)
        {
            _nextEncounterCamSec = _wallTimeSec + 0.20f;
            World.UpdateEncounterCamera(camCenterM, true);
        }
        if (World.IsInfiniteWorld && World.MacroPlanner != null)
        {
            float scanRadius = MathF.Max(BattleWorld.InfiniteActivationRadiusM, viewHalfM.Length() + 56.0f + CameraFortressRefreshM);
            if (_lastFortressScanCenter.DistanceSquaredTo(camCenterM) >= CameraFortressRefreshM * CameraFortressRefreshM
                || scanRadius > _lastFortressScanRadius || World.MacroPlanner.PendingCameraSites.Count > 0)
            {
                _lastFortressScanCenter = camCenterM;
                _lastFortressScanRadius = scanRadius;
                World.StreamCameraFortresses(camCenterM, scanRadius, true);
            }
        }

        CommandController.PruneInvalidSelections();
        float renderSimTime = World.SimTime + MathF.Min(_accumulator, BattleWorld.FixedDt);
        var ist = CommandController.BuildInteractionState();
        // Keep 2.5D tilted perspective frustum pre-streamed (1.48x with FoW for fog margin, 1.38x without FoW)
        // — 2D drawing itself is skipped in lightMode25D so expanding TerrainLayer preload adds zero draw cost!
        var viewHalfFor2D = Is25DMode ? viewHalfM * (World.FogOfWarEnabled ? 1.48f : 1.38f) : viewHalfM;
        BattlefieldView.Sync(World, ist, ist, camCenterM, viewHalfFor2D, activeZoom, TimeScale <= 0.0f, true, renderSimTime, lightMode25D: Is25DMode);
        if (Is25DMode && BattlefieldView3D != null)
        {
            if (World.EnvClock != null && (World != _lastAtmoWorld3D || World.EnvClock.Version != _lastAtmoVer3D))
            {
                _lastAtmoWorld3D = World;
                _lastAtmoVer3D = World.EnvClock.Version;
                BattlefieldView3D.SyncAtmosphere(World.EnvClock.SampleVisualState(), (WorldClock.Weather)World.EnvClock.WeatherState, World.EnvClock.TimeOfDay);
            }
            BattlefieldView3D.Sync(World, BattlefieldView.TerrainLayer, BattlefieldView.ForestCanopy, BattlefieldView.FogOfWarLayer, ist, camCenterM, viewHalfM, renderSimTime);
            TacticalOverlay3D?.Sync(World, Camera3D, ist, renderSimTime);
        }
        float rMs = BattlefieldView.LastRenderSyncMs;
        _avgRenderSyncMs = _avgRenderSyncMs <= 0.0f ? rMs : Mathf.Lerp(_avgRenderSyncMs, rMs, 0.15f);

        ulong hudStart = Time.GetTicksUsec();
        Hud.UpdateStats(World, TimeScale, _avgTickMs, _avgRenderSyncMs, CommandController, _peak2sMs, camCenterM, BattlefieldView.TerrainLayer);
        ulong mapStart = Time.GetTicksUsec();
        if (Hud.Visible && _wallTimeSec >= _nextMinimapSyncSec)
        {
            _nextMinimapSyncSec = _wallTimeSec + 0.05f; // ~20Hz smooth minimap sync (saves 80% minimap CPU at 120fps)
            Hud.SyncMinimap(World, camCenterM, viewHalfM);
        }
        World.PerfStats["minimap_ms"] = (Time.GetTicksUsec() - mapStart) * 0.001f;
        if (FortressPanel != null && Hud.Visible) FortressPanel.UpdatePanel(World, CommandController);
        if (SandboxPanel != null && Hud.Visible) SandboxPanel.UpdatePanel(World);
        World.PerfStats["hud_ms"] = (Time.GetTicksUsec() - hudStart) * 0.001f - World.PerfStats["minimap_ms"];
        World.PerfStats["interval_ms"] = dt * 1000.0f;

        float frameTotalMs = (Time.GetTicksUsec() - frameT0) / 1000.0f;
        World.PerfStats["frame_total_ms"] = frameTotalMs;
        RecordFramePeak(frameTotalMs);

        if (frameTotalMs > SpikeWarnThresholdMs && frameT0 >= _nextSpikeWarnUsec)
        {
            _nextSpikeWarnUsec = frameT0 + 1_000_000;
            var ps = World.PerfStats;
            GD.PushWarning($"[PerfSpike] tick={World.TickCount} total={frameTotalMs:F1}ms | nav={ps.GetValueOrDefault("nav_ms"):F1}ms steer={ps.GetValueOrDefault("steering_ms"):F1}ms combat={ps.GetValueOrDefault("combat_ms"):F1}ms | L0={ps.GetValueOrDefault("terrain_redraw_ms"):F1}ms L1={ps.GetValueOrDefault("structure_redraw_ms"):F1}ms batch={ps.GetValueOrDefault("entity_batch_ms"):F1}ms minimap={ps["minimap_ms"]:F1}ms hud={ps["hud_ms"]:F1}ms");
        }
    }

    private void RecordFramePeak(float frameMs)
    {
        _frameSamples.Add(new Vector2(_wallTimeSec, frameMs));
        float cutoff = _wallTimeSec - PeakWindowSec;
        while (_frameSamples.Count > 0 && _frameSamples[0].X < cutoff) _frameSamples.RemoveAt(0);
        float peak = 0.0f;
        for (int i = 0; i < _frameSamples.Count; i++) if (_frameSamples[i].Y > peak) peak = _frameSamples[i].Y;
        _peak2sMs = peak;
    }

    private void OnCycleTimePhase()
    {
        if (World?.EnvClock == null) return;
        World.EnvClock.CycleTimePhase();
        World.SyncEnvConditions();
    }

    private void OnCycleSeason()
    {
        if (World?.EnvClock == null) return;
        World.EnvClock.CycleSeason();
        World.SyncEnvConditions();
    }

    private void OnCycleWeather()
    {
        if (World?.EnvClock == null) return;
        World.EnvClock.CycleWeather();
        World.SyncEnvConditions();
    }

    private void OnToggleLighting3D()
    {
        if (Is25DMode)
        {
            var curCenter = GetActiveCameraCenterM();
            Set25DMode(false);
            FocusActiveCamera(curCenter);
            Hud?.ShowRosterNotice(World, "已切换回 2D 俯视战场（按 F11 可重新开启 2.5D 立体战场）");
            return;
        }
        if (BattlefieldView == null) return;
        bool next = !BattlefieldView.Lighting3DEnabled;
        BattlefieldView.SetLighting3DEnabled(next);
        Hud?.SetLighting3DButtonState(next);
        Hud?.ShowRosterNotice(World, next ? "3D 光影代理已开启（方案 A）[F10]" : "已切换回旧版 2D 阴影 [F10]");
    }

    private void OnMinimapMoveRequested(Vector2 worldPos)
    {
        if (World == null || CommandController == null) return;
        CommandController.PruneInvalidSelections();
        var sel = CommandController.SelectedSquadIds;
        if (sel.Count == 0) return;
        for (int i = 0; i < sel.Count; i++)
        {
            var sq = World.GetSquad(sel[i]);
            if (sq == null) continue;
            float facing = (worldPos - sq.AnchorPos).LengthSquared() > 1.0f ? (worldPos - sq.AnchorPos).Angle() : sq.AnchorFacing;
            var offset = sel.Count > 1 ? new Vector2(((i % 3) - 1) * 10.0f, (i / 3) * 10.0f) : Vector2.Zero;
            World.IssueSquadMoveOrder(sq.Id, worldPos + offset, facing);
        }
    }

    private void OnTogglePause()
    {
        if ((Hud != null && Hud.IsEventDialogOpen) || (MenuOverlay != null && MenuOverlay.IsOpen)) return;
        Camera.CommanderLockEnabled = false;
        World.AvatarMoveInput = Vector2.Zero;
        World.AvatarSprintInput = false;

        if (TimeScale > 0.0f) { _lastNonzeroSpeed = TimeScale; TimeScale = 0.0f; }
        else TimeScale = _lastNonzeroSpeed;
    }

    private void OnSpeedSelected(float speed)
    {
        if ((Hud != null && Hud.IsEventDialogOpen) || (MenuOverlay != null && MenuOverlay.IsOpen)) return;
        TimeScale = speed;
        if (speed > 0.0f) _lastNonzeroSpeed = speed;
    }

    private void OnCycleMapMode()
    {
        CurrentMapMode = (CurrentMapMode + 1) % Enum.GetValues<MapMode>().Length;
        OnResetBattle();
    }

    internal string RosterPath { get; set; } = ProjectSettings.GlobalizePath("user://veterans.json");
    private VeteranRoster _savedRoster;

    private void StartWithVeterans()
    {
        if (_savedRoster == null || !MenuOverlay.IsOpen || !MenuOverlay.IsMainMenu) return;
        OnStartCampaign((int)MapMode.InfiniteWorld);
        int restored = _savedRoster.ApplyToFreshArmy(World);
        Hud.ShowRosterNotice(World, $"经验继承 · {restored} / {_savedRoster.Soldiers.Length} 人");
    }

    private void OpenMainMenu()
    {
        _dialogPausedSim = false;
        Hud?.CloseCampaignModals();
        Hud?.ClearLeisureAffairs();
        TimeScale = 0.0f;
        CommandController.InputBlocked = true;
        CommandController.CancelPointerGestures();
        Camera.InputBlocked = true;
        if (Camera3D != null) Camera3D.InputBlocked = true;
        Hud.Visible = false;
        if (FortressPanel != null) FortressPanel.Visible = false;
        if (SandboxPanel != null) SandboxPanel.Visible = false;
        _savedRoster = VeteranRoster.Load(RosterPath);
        MenuOverlay.ShowMainMenu(CurrentMapMode, _savedRoster?.Soldiers.Length ?? 0);
    }

    private void OnArmyRadialRequested(int targetSquadId, Vector2 worldPos, Vector2 screenPos)
    {
        if (MenuOverlay.IsOpen || Hud.IsEventDialogOpen) return;
        Hud.OpenArmyRadialMenu(World, CommandController, targetSquadId, worldPos, screenPos);
    }

    private void OnVillageRadialRequested(int villageId, Vector2 worldPos, Vector2 screenPos)
    {
        if (MenuOverlay.IsOpen || Hud.IsEventDialogOpen) return;
        Hud.OpenVillageRadialMenu(World, CommandController, villageId, worldPos, screenPos);
    }

    private void OnDeserterRadialRequested(int deserterSquadId, Vector2 worldPos, Vector2 screenPos)
    {
        if (MenuOverlay.IsOpen || Hud.IsEventDialogOpen) return;
        Hud.OpenDeserterRadialMenu(World, CommandController, deserterSquadId, screenPos);
    }

    private void OnOwnSquadRadialRequested(int squadId, Vector2 worldPos, Vector2 screenPos)
    {
        if (MenuOverlay.IsOpen || Hud.IsEventDialogOpen) return;
        Hud.OpenOwnSquadRadialMenu(World, CommandController, squadId, screenPos);
    }

    private void OnPrisonersCaptured(ParleySystem.PendingPrisonerEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.OpenPrisonerDialog(World, ev);
    }

    private void OnRefugeeEncountered(WorldEventSystem.RefugeeEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.QueueLeisureAffair($"refugee_{ev.SquadId}", "路遇逃难流民", "可收容为后勤民夫或赈济得仁义", () => Hud.OpenRefugeeDialog(World, ev));
        if (!HudOverlay.IsPlayerInMilitaryEmergency(World))
            Hud.ShowRosterNotice(World, "右下【闲暇事宜】收到新简报：路遇逃难流民（闲暇时可点开处置）");
    }

    private void OnCollusionWitnessed(WorldEventSystem.ActiveCollusion c)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.OpenCollusionDialog(World, CommandController, c);
    }

    private void OnStragglerEncountered(WorldEventSystem.StragglerEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.OpenStragglerDialog(World, ev);
    }

    private void OnWinterFamineEncountered(WorldEventSystem.WinterFamineEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.OpenWinterFamineDialog(World, ev);
    }

    private void OnDistressDispatchCaptured(CourierSystem.CapturedDispatchEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.OpenCapturedDispatchDialog(World, ev);
    }

    private void OnCastleTurncoatEncountered(WorldEventSystem.CastleTurncoatEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.OpenCastleTurncoatDialog(World, ev);
    }

    private void OnFieldMerchantEncountered(WorldEventSystem.FieldMerchantEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.QueueLeisureAffair($"merchant_{ev.NearVillageName}", $"行商犒军 · {ev.NearVillageName}", "可购置酒肉犒军或采办军备", () => Hud.OpenFieldMerchantDialog(World, ev));
        if (!HudOverlay.IsPlayerInMilitaryEmergency(World))
            Hud.ShowRosterNotice(World, "右下【闲暇事宜】收到新简报：行商求见犒军（闲暇时可点开处置）");
    }

    private void OnCampNightEncountered(WorldEventSystem.CampNightEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.QueueLeisureAffair($"campnight_{(int)World.SimTime}", "夜营军务杂报", "营中闲暇事宜，战歇时可点开批阅", () => Hud.OpenCampNightDialog(World, ev));
        if (!HudOverlay.IsPlayerInMilitaryEmergency(World))
            Hud.ShowRosterNotice(World, "右下【闲暇事宜】收到新简报：夜营军务杂报（闲暇时可点开处置）");
    }

    private void OnGeneralChallengeEncountered(WorldEventSystem.GeneralChallengeEvent ev)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        Hud.OpenGeneralChallengeDialog(World, ev);
    }

    private void OnPlayerAvatarFallen(GeneralSystem.GeneralInstance gen)
    {
        if (MenuOverlay.IsOpen || World.IsSandboxMode) return;
        AudioEngine?.PlayUi(BattleAudioEngine.SfxKind.GameOverGong, -2.0f, 0.0f, basePitch: 0.84f);
        Hud.OpenGameOverDialog(World, gen, OnRestartFromMenu, OnReturnToMainMenu);
    }

    private void OnEventDialogOpened()
    {
        if (World != null && !World.Generals.IsPlayerAvatarFallen)
            AudioEngine?.PlayUi(BattleAudioEngine.SfxKind.EventScroll, -3.0f, 0.03f);
        if (!_dialogPausedSim)
        {
            _speedBeforeDialog = TimeScale;
            _dialogPausedSim = true;
            TimeScale = 0.0f;
        }
        CommandController.InputBlocked = true;
        CommandController.CancelPointerGestures();
    }

    private void OnEventDialogClosed()
    {
        if (_dialogPausedSim)
        {
            _dialogPausedSim = false;
            if (!MenuOverlay.IsOpen && !World.Generals.IsPlayerAvatarFallen) TimeScale = _speedBeforeDialog;
        }
        if (!MenuOverlay.IsOpen && !World.Generals.IsPlayerAvatarFallen) CommandController.InputBlocked = false;
    }

    private void OnTogglePauseMenu()
    {
        if (World != null && World.Generals.IsPlayerAvatarFallen) return;
        if (Hud.IsEventDialogOpen || Hud.IsRadialMenuOpen)
        {
            Hud.CloseCampaignModals();
            return;
        }
        if (MenuOverlay.IsOpen) { if (!MenuOverlay.IsMainMenu) OnResumeFromMenu(); }
        else
        {
            _speedBeforeMenu = TimeScale;
            TimeScale = 0.0f;
            CommandController.InputBlocked = true;
            CommandController.CancelPointerGestures();
            Camera.InputBlocked = true;
            if (Camera3D != null) Camera3D.InputBlocked = true;
            MenuOverlay.ShowPauseMenu(CurrentMapMode);
        }
    }

    private void OnStartCampaign(int chosenMode)
    {
        CurrentMapMode = chosenMode;
        OnResetBattle();
        MenuOverlay.CloseMenu();
        Hud.Visible = true;
        CommandController.InputBlocked = false;
        Camera.InputBlocked = false;
        if (Camera3D != null) Camera3D.InputBlocked = false;
        TimeScale = 1.0f;
        _lastNonzeroSpeed = 1.0f;
    }

    private void OnResumeFromMenu()
    {
        MenuOverlay.CloseMenu();
        Hud.Visible = true;
        CommandController.InputBlocked = false;
        Camera.InputBlocked = false;
        if (Camera3D != null) Camera3D.InputBlocked = false;
        TimeScale = _speedBeforeMenu;
    }

    private void OnRestartFromMenu()
    {
        OnResetBattle();
        MenuOverlay.CloseMenu();
        Hud.Visible = true;
        CommandController.InputBlocked = false;
        Camera.InputBlocked = false;
        if (Camera3D != null) Camera3D.InputBlocked = false;
        TimeScale = 1.0f;
        _lastNonzeroSpeed = 1.0f;
    }

    private void OnMenuSelectMap(int chosenMode)
    {
        CurrentMapMode = chosenMode;
        OnResetBattle();
        MenuOverlay.CloseMenu();
        Hud.Visible = true;
        CommandController.InputBlocked = false;
        Camera.InputBlocked = false;
        if (Camera3D != null) Camera3D.InputBlocked = false;
        TimeScale = 1.0f;
        _lastNonzeroSpeed = 1.0f;
    }

    private void OnReturnToMainMenu() => OpenMainMenu();
    private void OnQuitGame() => GetTree().Quit();

    private void OnTestReinforce(StringName unitType)
    {
        if (CurrentMapMode != (int)MapMode.FieldPractice) return;
        _recruitQueue.Add(new BattleWorld.RecruitSearchState { Camera = Camera.GetCenterMeters(), UnitType = unitType });
    }

    private void ProcessRecruit()
    {
        var req = _recruitQueue[0];
        var sq = World.SpawnTestReinforcements(req.Camera, req.UnitType, req, 1600);
        if (req.Pending) return;
        _recruitQueue.RemoveAt(0);
        if (sq == null) { Hud.ShowTestReinforceResult(req.UnitType, 0); return; }
        CommandController.Mode = CommandController.SelectionMode.Squad;
        CommandController.SelectSingle(sq.Id);
        Hud.ShowTestReinforceResult(req.UnitType, sq.SoldierIds.Count);
    }

    private void OnFocusArmy()
    {
        var sumPos = Vector2.Zero;
        int cnt = 0;
        foreach (var sq in World.Squads)
            if (sq.Faction == 0 && World.GetSquadAliveCount(sq.Id) > 0) { sumPos += sq.AnchorPos; cnt++; }
        if (cnt > 0) FocusActiveCamera(sumPos / cnt);
    }

    private void OnFocusEnemyFort()
    {
        var info = World.GetNearestEnemyFortressInfo(GetActiveCameraCenterM());
        if (info.Found && info.Discovered) FocusActiveCamera(info.Pos);
    }

    private void OnSelectNearestFortress()
    {
        int fid = CommandController.ActionSelectNearestFriendlyFortress(GetActiveCameraCenterM());
        if (fid != -1 && FortressPanel != null) FortressPanel.UpdatePanel(World, CommandController, true);
    }

    private void OnResetBattle()
    {
        _dialogPausedSim = false;
        Hud?.CloseCampaignModals();
        Hud?.ClearLeisureAffairs();
        _accumulator = 0.0f;
        _avgTickMs = 0.0f;
        _avgRenderSyncMs = 0.0f;
        _peak2sMs = 0.0f;
        _frameSamples.Clear();
        LoadCurrentMap();
        BattlefieldView3D?.ClearDecals();
        CommandController.ClearSelection();
        CommandController.Mode = CommandController.SelectionMode.Squad;
        if (CurrentMapMode == (int)MapMode.SandboxLab) CommandController.ActionSelectAllPlayerSquads();
        else SelectInitialSquad();
        Camera.Position = Vector2.Zero;
        Camera.Zoom = CurrentMapMode == (int)MapMode.SandboxLab ? new Vector2(0.56f, 0.56f)
            : CurrentMapMode == (int)MapMode.FlatSandbox ? new Vector2(0.78f, 0.78f)
            : new Vector2(0.70f, 0.70f);
        if (Camera3D != null)
        {
            Camera3D.Terrain = World.Terrain;
            Camera3D.FocusOnMeters(Vector2.Zero);
            Camera3D.SetDistanceImmediate(94.0f);
            Camera3D.SetYawImmediate(0.0f);
        }
        SandboxPanel?.UpdatePanel(World, true);
    }

    private void OnSandboxSelectPreset(int presetId)
    {
        SandboxPresetId = Math.Clamp(presetId, 0, 3);
        CurrentMapMode = (int)MapMode.SandboxLab;
        OnResetBattle();
        SandboxPanel?.ShowFeedback($"已切换至: {World.SandboxPresetName}");
    }

    private void OnSandboxSpawn(int faction, StringName unitType, int count)
    {
        if (!World.IsSandboxMode) return;
        var sq = World.SandboxSpawnSquadNear(faction, unitType, count, Camera.GetCenterMeters());
        if (sq != null && faction == 0) CommandController.SelectSingle(sq.Id);
        if (SandboxPanel != null)
        {
            string sideCn = faction == 0 ? "蓝军" : "红军";
            string typeCn = UnitDefs.GetDef(unitType).display_name_cn;
            SandboxPanel.ShowFeedback($"已生成 {sideCn} {count} 名{typeCn} (全场 {World.AliveCount} 人)");
            SandboxPanel.UpdatePanel(World, true);
        }
    }

    private void OnSandboxToggleAi()
    {
        World.AiEnabled = !World.AiEnabled;
        if (SandboxPanel != null)
        {
            SandboxPanel.ShowFeedback($"红军 AI 已{(World.AiEnabled ? "开启" : "关闭")}");
            SandboxPanel.UpdatePanel(World, true);
        }
    }

    private void OnSandboxDeployLadder()
    {
        int lid = World.SandboxDeployLadderNear(Camera.GetCenterMeters());
        SandboxPanel?.ShowFeedback(lid >= 0 ? $"已在最近完好城墙架设云梯 #{lid}" : "当前地图无可用城墙或云梯位置已满");
    }

    private void OnSandboxToggleGates()
    {
        if (World.Fortresses.IsEmpty()) { SandboxPanel?.ShowFeedback("当前预设没有城门"); return; }
        bool breached = World.SandboxToggleGatesBreach();
        SandboxPanel?.ShowFeedback($"城门已{(breached ? "炸开为破口" : "修复关闭")}（寻路网格已同步重算）");
    }

    private void OnSandboxHealAll()
    {
        World.SandboxHealAll();
        SandboxPanel?.ShowFeedback($"全场 {World.AliveCount} 名士兵已恢复满血与体力");
    }

    private void OnSandboxClearFaction(int targetFaction)
    {
        World.SandboxClearFaction(targetFaction);
        CommandController.PruneInvalidSelections();
        if (SandboxPanel != null)
        {
            SandboxPanel.ShowFeedback($"已清空{(targetFaction == 1 ? "红军单位" : "全场全部单位")}");
            SandboxPanel.UpdatePanel(World, true);
        }
    }
}
