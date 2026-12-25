using System;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Master 5-layer battlefield view controller.
/// Mounts TerrainLayer, TerrainEcology, ForestCanopyLayer, BattlefieldEnvironment, BattleVfx, CombatVfx,
/// StructureLayer, FogOfWarLayer, TacticalOverlayLayer, EntityBatchLayer, FormationUnderlay, InteractionOverlay, WeatherFxLayer.
/// Ported from src/render/battlefield_view.gd.
/// </summary>
public partial class BattlefieldView : Node2D
{
    public SpriteRegistry SpriteRegistry { get; private set; }
    public TerrainLayer TerrainLayer { get; private set; }
    public BattleVfx BattleVfx { get; private set; }
    public CombatVfx CombatVfx { get; private set; }
    public TerrainEcology TerrainEcology { get; private set; }
    public ForestCanopyLayer ForestCanopy { get; private set; }
    public BattlefieldEnvironment Environment { get; private set; }
    public FormationUnderlay FormationUnderlay { get; private set; }
    public StructureLayer StructureLayer { get; private set; }
    public VillageRenderLayer VillageLayer { get; private set; }
    public FogOfWarLayer FogOfWarLayer { get; private set; }
    public TacticalOverlayLayer TacticalOverlayLayer { get; private set; }
    public EntityBatchLayer EntityBatchLayer { get; private set; }
    public InteractionOverlay InteractionOverlay { get; private set; }
    public WeatherFxLayer WeatherFx { get; private set; }
    public LightingProxy3D Lighting3D { get; private set; }
    public bool Lighting3DEnabled => Lighting3D != null && Lighting3D.Enabled;

    public float LastRenderSyncMs { get; private set; }
    public float LastTerrainSyncMs { get; private set; }
    public float LastStructureSyncMs { get; private set; }

    private bool _initialized;
    private BattleWorld _atmoWorld;
    private int _lastAtmoVersion = -1;

    public override void _Ready() => EnsureInitialized();

    public void Setup(BattleWorld world = null)
    {
        EnsureInitialized();
        if (world != null) Sync(world);
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;

        SpriteRegistry = new SpriteRegistry();

        TerrainLayer = new TerrainLayer(); AddChild(TerrainLayer);
        TerrainEcology = new TerrainEcology(); AddChild(TerrainEcology);
        ForestCanopy = new ForestCanopyLayer(); AddChild(ForestCanopy);
        Environment = new BattlefieldEnvironment(); AddChild(Environment);
        BattleVfx = new BattleVfx(); AddChild(BattleVfx);
        CombatVfx = new CombatVfx(); AddChild(CombatVfx);
        VillageLayer = new VillageRenderLayer(); AddChild(VillageLayer);
        StructureLayer = new StructureLayer(); AddChild(StructureLayer);
        FogOfWarLayer = new FogOfWarLayer(); AddChild(FogOfWarLayer);
        TacticalOverlayLayer = new TacticalOverlayLayer(); AddChild(TacticalOverlayLayer);

        EntityBatchLayer = new EntityBatchLayer();
        EntityBatchLayer.Setup(SpriteRegistry);
        AddChild(EntityBatchLayer);

        FormationUnderlay = new FormationUnderlay(); AddChild(FormationUnderlay);
        InteractionOverlay = new InteractionOverlay(); AddChild(InteractionOverlay);
        WeatherFx = new WeatherFxLayer(); AddChild(WeatherFx);
        Lighting3D = new LightingProxy3D(); AddChild(Lighting3D);
        SetLighting3DEnabled(true);
    }

    public void SetLighting3DEnabled(bool enabled)
    {
        EnsureInitialized();
        Lighting3D.SetEnabled(enabled);
        TerrainLayer.SetExternal3DShadows(enabled);
        ForestCanopy.SetExternal3DShadows(enabled);
        StructureLayer.SetExternal3DShadows(enabled);
        VillageLayer.SetExternal3DShadows(enabled);
        RenderingServer.GlobalShaderParameterSet("cloud_shadow_strength", enabled ? 0.0f : 0.085f);
        _lastAtmoVersion = -1; // force atmosphere refresh
    }

    public void Sync(
        BattleWorld world,
        InteractionState selectionState = null,
        InteractionState interactionState = null,
        Vector2 cameraCenterM = default,
        Vector2? viewHalfSizeM = null,
        float cameraZoom = 1.0f,
        bool isPaused = false,
        bool cullOffscreenUnits = false,
        float renderSimTime = -1.0f,
        bool lightMode25D = false)
    {
        EnsureInitialized();
        ulong viewStart = Time.GetTicksUsec();
        SyncAtmosphere(world);
        var half = viewHalfSizeM ?? new Vector2(96.0f, 64.0f);

        ulong tTer = Time.GetTicksUsec();
        TerrainLayer.Sync(world, cameraCenterM, half, cameraZoom);
        if (TerrainLayer.RoadsChanged)
        {
            TerrainEcology.RoadsChanged();
            ForestCanopy.RoadsChanged();
        }
        var visibleArea = new Rect2(cameraCenterM - half, half * 2.0f);
        if (!lightMode25D)
            TerrainEcology.Sync(world, visibleArea, cameraZoom, TerrainLayer.ChunkNodes);
        LastTerrainSyncMs = (Time.GetTicksUsec() - tTer) / 1000.0f;

        ulong fogStart = Time.GetTicksUsec();
        if (!lightMode25D || (world != null && world.FogOfWarEnabled))
            FogOfWarLayer.Sync(world, cameraCenterM, half, isPaused);
        ulong canopyStart = Time.GetTicksUsec();
        ForestCanopy.SetPaused(isPaused);
        ForestCanopy.Sync(world, visibleArea, TerrainLayer.ChunkNodes, FogOfWarLayer);

        if (lightMode25D)
        {
            // In 2.5D mode BattlefieldView is hidden — skip all 2D-only draw passes (EntityBatch, Structures,
            // Villages, 2D VFX, TacticalOverlay, Lighting3D) to eliminate wasted CPU spikes when panning!
            LastStructureSyncMs = 0.0f;
            LastRenderSyncMs = (Time.GetTicksUsec() - viewStart) / 1000.0f;
            if (world != null)
            {
                world.PerfStats["terrain_redraw_ms"] = LastTerrainSyncMs;
                world.PerfStats["structure_redraw_ms"] = 0.0f;
                world.PerfStats["entity_batch_ms"] = 0.0f;
                world.PerfStats["lighting3d_ms"] = 0.0f;
                world.PerfStats["fog_ms"] = (canopyStart - fogStart) * 0.001f;
                world.PerfStats["canopy_ms"] = (Time.GetTicksUsec() - canopyStart) * 0.001f;
                world.PerfStats["tactical_ms"] = 0.0f;
            }
            return;
        }

        ulong tStr = Time.GetTicksUsec();
        VillageLayer.Sync(world, visibleArea, cameraZoom);
        StructureLayer.Sync(world, cameraCenterM, half);
        LastStructureSyncMs = (Time.GetTicksUsec() - tStr) / 1000.0f;

        ForestCanopy.SyncHover(world, selectionState, visibleArea);

        ulong tacticalStart = Time.GetTicksUsec();
        TacticalOverlayLayer.Sync(world, selectionState, cameraCenterM, cameraZoom);

        ulong t0 = Time.GetTicksUsec();
        var cullRect = new Rect2();
        if (cullOffscreenUnits)
        {
            var ext = half + new Vector2(18.0f, 18.0f);
            cullRect = new Rect2(cameraCenterM - ext, ext * 2.0f);
        }
        float clock = MathF.Max(0.0f, renderSimTime);
        if (renderSimTime < 0.0f && world != null) clock = world.SimTime;

        BattleVfx.Sync(world, clock, cullRect.HasArea() ? cullRect.Grow(22.0f) : cullRect);
        Environment.Sync(world, clock, visibleArea.Grow(18.0f));
        FormationUnderlay.Sync(world, selectionState?.SelectedSquadIds, selectionState?.SelectedSoldierIds, visibleArea);
        CombatVfx.Sync(world, clock, cullRect);
        ulong batchStart = Time.GetTicksUsec();
        EntityBatchLayer.Sync(world, selectionState, isPaused, cullRect, clock);
        float batchMs = (Time.GetTicksUsec() - batchStart) / 1000.0f;

        InteractionOverlay.Sync(interactionState, world, cameraCenterM, cameraZoom);
        WeatherFx?.Sync(world, clock, cameraCenterM, isPaused);
        if (Lighting3D != null)
        {
            Lighting3D.SetPaused(isPaused);
            Lighting3D.SetHoverWindow(ForestCanopy.HoverWindow);
            Lighting3D.Sync(world, TerrainLayer, ForestCanopy, FogOfWarLayer, cameraCenterM, half, clock);
        }
        LastRenderSyncMs = (Time.GetTicksUsec() - viewStart) / 1000.0f;

        if (world != null)
        {
            world.PerfStats["terrain_redraw_ms"] = LastTerrainSyncMs;
            world.PerfStats["structure_redraw_ms"] = LastStructureSyncMs;
            world.PerfStats["entity_batch_ms"] = batchMs;
            world.PerfStats["lighting3d_ms"] = Lighting3D?.LastSyncMs ?? 0.0f;
            world.PerfStats["fog_ms"] = (canopyStart - fogStart) * 0.001f;
            world.PerfStats["canopy_ms"] = (tacticalStart - canopyStart) * 0.001f;
            world.PerfStats["tactical_ms"] = (t0 - tacticalStart) * 0.001f;
        }
    }

    private void SyncAtmosphere(BattleWorld world)
    {
        if (world?.EnvClock == null) return;
        int ver = world.EnvClock.Version;
        if (world == _atmoWorld && ver == _lastAtmoVersion) return;
        _atmoWorld = world;
        _lastAtmoVersion = ver;

        var st = world.EnvClock.SampleVisualState();
        TerrainLayer.SetTerrainShaderParam("col_plain_wet", st.PlainWet);
        TerrainLayer.SetTerrainShaderParam("col_plain_meadow", st.PlainMeadow);
        TerrainLayer.SetTerrainShaderParam("col_plain_warm", st.PlainWarm);
        TerrainLayer.SetTerrainShaderParam("season_snow", st.Snow);
        TerrainLayer.SetTerrainShaderParam("water_season_tint", new Vector3(st.WaterTint.R, st.WaterTint.G, st.WaterTint.B));
        RenderingServer.GlobalShaderParameterSet("battle_atmo_tint", new Vector3(st.AtmoTint.R, st.AtmoTint.G, st.AtmoTint.B));
        RenderingServer.GlobalShaderParameterSet("battle_atmo_shadow_tint", new Vector3(st.AtmoShadow.R, st.AtmoShadow.G, st.AtmoShadow.B));
        RenderingServer.GlobalShaderParameterSet("battle_night_factor", st.NightFactor);
        RenderingServer.GlobalShaderParameterSet("battle_light_dir", st.LightDir);

        float sunStrength = (WorldClock.Weather)world.EnvClock.WeatherState switch
        {
            WorldClock.Weather.Rain => 0.12f,
            WorldClock.Weather.Fog => 0.04f,
            _ => 1.0f,
        };
        TerrainLayer.SetTerrainShaderParam("river_direct_sun", sunStrength);

        ForestCanopy.SetAtmosphere(st.TreeTint, st.Autumn, st.TreeSnow, st.AtmoTint);

        ForestCanopy.SetLightDirection(st.LightDir);
        Lighting3D?.SyncAtmosphere(st, (WorldClock.Weather)world.EnvClock.WeatherState, world.EnvClock.TimeOfDay);
        RenderingServer.GlobalShaderParameterSet("battle_building_tint", new Vector3(st.WorldMod.R, st.WorldMod.G, st.WorldMod.B));
        // Alpha bits hold actor state. Keep faction colours distinct under moonlight.
        EntityBatchLayer.Modulate = st.WorldMod.Lerp(Colors.White, 0.84f * st.NightFactor);
        StructureLayer.Modulate = Colors.White;
        TerrainEcology.Modulate = st.WorldMod;
        BattleVfx.Modulate = st.WorldMod;
        CombatVfx.Modulate = st.WorldMod;
    }
}
