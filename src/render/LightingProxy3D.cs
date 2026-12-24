using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Option A — 3D Miniature Diorama Lighting &amp; Faceted Relief Pipeline.
///
/// Shares ONE isolated World3D across three orthogonal camera cull layers (zero logic/sim changes):
///   Layer 1 (Z = 12, below units): Faceted terraced 3D terrain light/shadow/SSAO/AgX map composited
///           with full 3-temperature RGB chroma onto ink-free 2D meadow/sandstone/dirt roads/rivers.
///   Layer 2 (Z = 13, below units): 3D weathered-stone &amp; terracotta-roof fortresses and villages.
///   Layer 3 (Z = 34, above units): 3D faceted olive-green miniature tree balls (FoW &amp; hover reveal).
///   Layer 4 (ShadowsOnly):         Soldier &amp; cavalry 3D capsules casting razor-sharp shadows onto
///                                  terrain, roads, and fortress wall tops without covering 2D units.
/// </summary>
public partial class LightingProxy3D : Node2D
{
    private const float Pxm = RenderConstants.PixelsPerMeter;
    private const float TerrainMarginM = 52.0f;
    private const float TerrainStepM = 2.0f;
    private const float TerrainRebuildShiftM = 16.0f;
    private const int MaxTreeProxies = 4096;
    private const int MaxSoldierProxies = 10000;
    private const int FireLightPoolSize = 12;

    private const uint LayerTerrain = 1u << 0;
    private const uint LayerStructures = 1u << 1;
    private const uint LayerTrees = 1u << 2;
    private const uint LayerSoldiers = 1u << 3;

    [Export(PropertyHint.Range, "0.5,1.0,0.05")]
    public float ProxyResolutionScale { get; set; } = 0.85f;

    public bool Enabled { get; private set; } = true;
    public float LastSyncMs { get; private set; }
    public int ActiveTreeProxies { get; private set; }
    public int ActiveSoldierProxies { get; private set; }
    public int ActiveFireLights { get; private set; }

    // Shared World3D hosted by _terrainViewport + two transparent overlay viewports for 3D structures & 3D trees
    private SubViewport _terrainViewport;
    private SubViewport _structuresViewport;
    private SubViewport _canopyViewport;

    private WorldEnvironment _worldEnv;
    private Godot.Environment _envResource;
    private Camera3D _terrainCam;
    private Camera3D _structuresCam;
    private Camera3D _canopyCam;
    private DirectionalLight3D _sunLight;
    private DirectionalLight3D _bounceLight;

    private MeshInstance3D _terrainMesh;
    private ArrayMesh _terrainArrayMesh;
    private ShaderMaterial _terrainMat;

    private Node3D _fortressRoot;
    private Node3D _villageRoot;
    private MultiMeshInstance3D _treeBatch;
    private MultiMeshInstance3D _treeShadowBatch;
    private ShaderMaterial _canopyMat;
    private MultiMeshInstance3D _soldierBatch;
    private readonly OmniLight3D[] _fireLights = new OmniLight3D[FireLightPoolSize];

    // Diorama placeholder materials (warm weathered stone, darker parapet, terracotta roof, timber, rubble)
    private StandardMaterial3D _stoneWallMat;
    private StandardMaterial3D _stoneTrimMat;
    private StandardMaterial3D _roofTerracottaMat;
    private StandardMaterial3D _roofVillageMat;
    private StandardMaterial3D _timberMat;
    private StandardMaterial3D _rubbleMat;
    private StandardMaterial3D _matteWhiteMat;

    private Sprite2D _compositeSprite;
    private ShaderMaterial _compositeMat;
    private Sprite2D _structuresSprite;
    private Sprite2D _canopySprite;
    private ShaderMaterial _canopyOverlayMat;

    private Transform2D _lastCanvas = Transform2D.Identity;
    private Vector2I _lastFrameSize = Vector2I.Zero;
    private Vector2 _lastTerrainCenter = new(float.NaN, float.NaN);
    private float _lastTerrainHalfSpan = -1.0f;
    private TerrainField _lastTerrainRef;
    private int _lastLandformVer = -1;
    private int _lastStructureVer = -1;
    private int _lastFortCount = -1;
    private int _lastVillageVer = -1;
    private int _lastTreeVer = -1;
    private Vector4 _lastFogRect;
    private Vector4 _lastHoverWindow;
    private float _terrainMaxY = 24.0f;
    private bool _paused;

    // Zero-GC reusable terrain mesh buffers & single-channel RF heightmap texture for C² B-Spline shader sampling
    private int _bufGridN;
    private Vector3[] _verts = Array.Empty<Vector3>();
    private Vector3[] _norms = Array.Empty<Vector3>();
    private float[] _heights = Array.Empty<float>();
    private byte[] _heightBytes = Array.Empty<byte>();
    private Image _heightImg;
    private ImageTexture _heightTex;
    private float[] _rockMasks = Array.Empty<float>();
    private Color[] _colors = Array.Empty<Color>();
    private int[] _indices = Array.Empty<int>();
    private readonly List<Rect2> _fortFlatBounds = new(16);
    private readonly List<Vector2> _villageCenters = new(16);

    private readonly List<Vector4> _treeScratch = new(1024);
    private readonly List<(Vector3 Pos, Color Col, float Energy, float Range, float Priority)> _fireScratch = new(32);
    private readonly Vector4[] _firePoolUniform = new Vector4[FireLightPoolSize];

    private static readonly Color[] TreePalette =
    {
        new(0.28f, 0.41f, 0.11f), // rich diorama olive green
        new(0.23f, 0.36f, 0.09f), // deep moss green
        new(0.35f, 0.47f, 0.13f), // sunlit warm olive
        new(0.18f, 0.30f, 0.08f), // dark pine olive
        new(0.26f, 0.38f, 0.10f), // forest canopy olive
    };

    public LightingProxy3D()
    {
        Name = "LightingProxy3D";

        _matteWhiteMat = MakeMatte(Colors.White, 0.95f);
        _stoneWallMat = MakeMatte(new Color(0.75f, 0.72f, 0.65f), 0.92f);      // warm grey limestone
        _stoneTrimMat = MakeMatte(new Color(0.64f, 0.60f, 0.53f), 0.94f);      // darker masonry battlements & plinth
        _roofTerracottaMat = MakeMatte(new Color(0.74f, 0.36f, 0.23f), 0.88f); // diorama terracotta tiles
        _roofVillageMat = MakeMatte(new Color(0.67f, 0.45f, 0.29f), 0.92f);    // warm ochre thatch/clay roofs
        _timberMat = MakeMatte(new Color(0.47f, 0.32f, 0.20f), 0.90f);         // timber gates & ladders
        _rubbleMat = MakeMatte(new Color(0.56f, 0.52f, 0.46f), 0.96f);         // breached wall stone rubble

        _terrainMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_terrain_diorama.gdshader"),
        };
        _canopyMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_canopy_diorama.gdshader"),
        };

        // Explicit shared World3D so all 3 orthogonal viewports share one Environment (AgX+SSAO),
        // one DirectionalLight3D sun/bounce rig, and zero duplicated geometry!
        var sharedWorld = new World3D();

        // 1. Primary 3D Terrain Lighting Viewport (Layer 1: terrain + shadows cast by forts, trees & soldiers)
        _terrainViewport = new SubViewport
        {
            Name = "LightProxySubViewport",
            World3D = sharedWorld,
            TransparentBg = false,
            UseHdr2D = false,
            Disable3D = false,
            GuiDisableInput = true,
            HandleInputLocally = false,
            Msaa3D = Viewport.Msaa.Msaa2X,
            PositionalShadowAtlasSize = 1024,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            Size = new Vector2I(960, 540),
        };
        AddChild(_terrainViewport);

        // 2. Transparent 3D Fortresses & Villages Viewport (shares World3D, Layer 2, Z = 13 below soldiers)
        _structuresViewport = new SubViewport
        {
            Name = "DioramaStructuresViewport",
            World3D = sharedWorld,
            TransparentBg = true,
            UseHdr2D = false,
            Disable3D = false,
            GuiDisableInput = true,
            HandleInputLocally = false,
            Msaa3D = Viewport.Msaa.Msaa2X,
            PositionalShadowAtlasSize = 512,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            Size = new Vector2I(960, 540),
        };
        AddChild(_structuresViewport);

        // 3. Transparent 3D Faceted Olive-Green Tree Balls Viewport (shares World3D, Layer 3, Z = 34 above soldiers)
        _canopyViewport = new SubViewport
        {
            Name = "DioramaCanopyViewport",
            World3D = sharedWorld,
            TransparentBg = true,
            UseHdr2D = false,
            Disable3D = false,
            GuiDisableInput = true,
            HandleInputLocally = false,
            Msaa3D = Viewport.Msaa.Msaa2X,
            PositionalShadowAtlasSize = 512,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            Size = new Vector2I(960, 540),
        };
        AddChild(_canopyViewport);

        // Environment: AgX tonemap + crisp tight SSAO + deep cool cobalt ambient skylight (6:1 dynamic range with sun!)
        _envResource = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.68f, 0.67f, 0.64f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.40f, 0.54f, 0.78f),
            AmbientLightEnergy = 0.28f,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapExposure = 1.0f,
            SsaoEnabled = true,
            SsaoRadius = 1.35f,
            SsaoIntensity = 1.75f,
            SsaoPower = 1.85f,
            SsaoDetail = 0.72f,
            SsaoHorizon = 0.06f,
            SsaoSharpness = 0.88f,
        };
        _worldEnv = new WorldEnvironment { Name = "ProxyEnv", Environment = _envResource };
        _terrainViewport.AddChild(_worldEnv);

        _terrainCam = MakeOrthoCam("ProxyTerrainCam", LayerTerrain);
        _terrainViewport.AddChild(_terrainCam);

        _structuresCam = MakeOrthoCam("ProxyStructuresCam", LayerStructures);
        _structuresViewport.AddChild(_structuresCam);

        _canopyCam = MakeOrthoCam("ProxyCanopyCam", LayerTrees);
        _canopyViewport.AddChild(_canopyCam);

        // Key Sun / Moon Light (must set Layers across all 3 camera cull masks so Structures & Trees receive sunlight!)
        _sunLight = new DirectionalLight3D
        {
            Name = "ProxySunLight",
            Layers = LayerTerrain | LayerStructures | LayerTrees,
            LightColor = new Color(1.0f, 0.91f, 0.74f),
            LightEnergy = 2.15f,
            LightCullMask = 0xFFFFFFFFu,
            ShadowEnabled = true,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Orthogonal,
            DirectionalShadowMaxDistance = 240.0f,
            ShadowBias = 0.025f,
            ShadowNormalBias = 0.38f,
            ShadowBlur = 0.95f,
            ShadowOpacity = 0.94f,
        };
        _terrainViewport.AddChild(_sunLight);

        // Shadowless Warm-Ochre Bounce Fill (horizontal opposite of sun at 24° elevation)
        _bounceLight = new DirectionalLight3D
        {
            Name = "ProxyBounceLight",
            Layers = LayerTerrain | LayerStructures | LayerTrees,
            LightColor = new Color(0.96f, 0.70f, 0.42f),
            LightEnergy = 0.20f,
            LightCullMask = 0xFFFFFFFFu,
            ShadowEnabled = false,
        };
        _terrainViewport.AddChild(_bounceLight);

        _terrainArrayMesh = new ArrayMesh();
        _terrainMesh = new MeshInstance3D
        {
            Name = "TerrainHeightProxy",
            Mesh = _terrainArrayMesh,
            MaterialOverride = _terrainMat,
            Layers = LayerTerrain,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        _terrainViewport.AddChild(_terrainMesh);

        _fortressRoot = new Node3D { Name = "FortressProxies" };
        _terrainViewport.AddChild(_fortressRoot);

        _villageRoot = new Node3D { Name = "VillageProxies" };
        _terrainViewport.AddChild(_villageRoot);

        // Faceted low-poly olive-green miniature tree balls (Layer 3)
        var treeSphere = new SphereMesh
        {
            Radius = 1.0f,
            Height = 2.0f,
            RadialSegments = 8,
            Rings = 5,
            Material = _canopyMat,
        };
        var treeMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = treeSphere,
            InstanceCount = MaxTreeProxies,
            VisibleInstanceCount = 0,
        };
        _treeBatch = new MultiMeshInstance3D
        {
            Name = "TreeCanopyProxies",
            Multimesh = treeMm,
            Layers = LayerTrees,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        _terrainViewport.AddChild(_treeBatch);

        // Zero-copy shadow twin sharing the exact same MultiMesh so tree balls cast crisp 3D shadows
        // onto Terrain (Layer 1) and Fortresses (Layer 2) while rendering colored spheres only on Layer 3!
        _treeShadowBatch = new MultiMeshInstance3D
        {
            Name = "TreeCanopyShadowCasters",
            Multimesh = treeMm,
            Layers = LayerTerrain | LayerStructures,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
        };
        _terrainViewport.AddChild(_treeShadowBatch);

        // ShadowsOnly soldier & cavalry capsules: cast razor-sharp 3D long shadows onto grass, roads & wall tops!
        var soldierCapsule = new CapsuleMesh
        {
            Radius = 0.42f,
            Height = 1.75f,
            RadialSegments = 6,
            Rings = 2,
            Material = _matteWhiteMat,
        };
        var soldierMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = soldierCapsule,
            InstanceCount = MaxSoldierProxies,
            VisibleInstanceCount = 0,
        };
        _soldierBatch = new MultiMeshInstance3D
        {
            Name = "SoldierProxies",
            Multimesh = soldierMm,
            Layers = LayerTerrain | LayerStructures,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
        };
        _terrainViewport.AddChild(_soldierBatch);

        for (int i = 0; i < FireLightPoolSize; i++)
        {
            var omni = new OmniLight3D
            {
                Name = $"FireLight_{i}",
                Layers = LayerTerrain | LayerStructures | LayerTrees,
                Visible = false,
                LightColor = new Color(1.0f, 0.48f, 0.14f),
                LightEnergy = 3.0f,
                OmniRange = 28.0f,
                OmniAttenuation = 1.15f,
                ShadowEnabled = false,
            };
            _terrainViewport.AddChild(omni);
            _fireLights[i] = omni;
        }

        // 2D Composite Layer 1 (Z = 12): Chromatic 3D terrain light/shadow/SSAO/faceted sandstone over 2D ground
        _compositeMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/lighting_3d_composite.gdshader"),
        };
        _compositeSprite = new Sprite2D
        {
            Name = "Lighting3DComposite",
            ZIndex = RenderConstants.ZStructure + 2, // 12: above terrain/roads/rivers/blood/tracks, below FoW(15) & units(30)
            Centered = false,
            TextureFilter = TextureFilterEnum.Linear,
            Material = _compositeMat,
            Visible = Enabled,
        };
        AddChild(_compositeSprite);

        // 2D Composite Layer 2 (Z = 13): 3D stone fortresses & terracotta-roof villages (below FoW(15) & units(30))
        _structuresSprite = new Sprite2D
        {
            Name = "DioramaStructuresSprite",
            ZIndex = RenderConstants.ZStructure + 3, // 13: units on walls (Z=30) stand cleanly on top!
            Centered = false,
            TextureFilter = TextureFilterEnum.Linear,
            Visible = Enabled,
        };
        AddChild(_structuresSprite);

        // 2D Composite Layer 3 (Z = 34): 3D faceted olive-green tree balls (above units(30), with FoW & hover reveal!)
        _canopyOverlayMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/diorama_overlay_fow.gdshader"),
        };
        _canopyOverlayMat.SetShaderParameter("fog_paper", ResourceLoader.Load<Texture2D>("res://assets/terrain/parchment_wash_tex.png"));
        _canopySprite = new Sprite2D
        {
            Name = "DioramaCanopySprite",
            ZIndex = RenderConstants.ZTreeCanopy, // 34
            Centered = false,
            TextureFilter = TextureFilterEnum.Linear,
            Material = _canopyOverlayMat,
            Visible = Enabled,
        };
        AddChild(_canopySprite);
    }

    private static StandardMaterial3D MakeMatte(Color albedo, float roughness) => new()
    {
        AlbedoColor = albedo,
        Roughness = roughness,
        Metallic = 0.0f,
        SpecularMode = BaseMaterial3D.SpecularModeEnum.Disabled,
    };

    private static Camera3D MakeOrthoCam(string name, uint cullMask) => new()
    {
        Name = name,
        Projection = Camera3D.ProjectionType.Orthogonal,
        KeepAspect = Camera3D.KeepAspectEnum.Height,
        Size = 96.0f,
        Near = 1.0f,
        Far = 420.0f,
        Position = new Vector3(0.0f, 150.0f, 0.0f),
        Rotation = new Vector3(-MathF.PI * 0.5f, 0.0f, 0.0f),
        CullMask = cullMask,
        Current = true,
    };

    public override void _Ready()
    {
        var terrainTex = _terrainViewport.GetTexture();
        _compositeSprite.Texture = terrainTex;
        _compositeMat.SetShaderParameter("light_proxy_tex", terrainTex);

        _structuresSprite.Texture = _structuresViewport.GetTexture();
        _canopySprite.Texture = _canopyViewport.GetTexture();

        RenderingServer.FramePreDraw += AlignCameras;
        ApplyEnabledState();
    }

    public override void _ExitTree()
    {
        RenderingServer.FramePreDraw -= AlignCameras;
    }

    public void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;
        Enabled = enabled;
        ApplyEnabledState();
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        ApplyEnabledState();
    }

    private void ApplyEnabledState()
    {
        if (_compositeSprite != null) _compositeSprite.Visible = Enabled;
        if (_structuresSprite != null) _structuresSprite.Visible = Enabled;
        if (_canopySprite != null) _canopySprite.Visible = Enabled;

        var mode = !Enabled
            ? SubViewport.UpdateMode.Disabled
            : (_paused ? SubViewport.UpdateMode.Once : SubViewport.UpdateMode.Always);
        if (_terrainViewport != null) _terrainViewport.RenderTargetUpdateMode = mode;
        if (_structuresViewport != null) _structuresViewport.RenderTargetUpdateMode = mode;
        if (_canopyViewport != null) _canopyViewport.RenderTargetUpdateMode = mode;

        RenderingServer.GlobalShaderParameterSet("battle_3d_lighting_active", Enabled ? 1.0f : 0.0f);
    }

    public void SetHoverWindow(Vector4 hoverWindow)
    {
        if (hoverWindow == _lastHoverWindow) return;
        _lastHoverWindow = hoverWindow;
        _canopyOverlayMat?.SetShaderParameter("hover_window", hoverWindow);
    }

    public void SyncAtmosphere(WorldClock.VisualState st, WorldClock.Weather weather)
    {
        if (_sunLight == null || _bounceLight == null || _envResource == null || _compositeMat == null) return;

        float night = st.NightFactor;
        var ld = st.LightDir;
        float elev = Math.Clamp(ld.Z * Mathf.Lerp(0.86f, 1.05f, night), 0.24f, 0.85f);
        var toLight = new Vector3(ld.X, elev, ld.Y).Normalized();
        _sunLight.LookAtFromPosition(toLight * 120.0f, Vector3.Zero, Vector3.Up);

        // Bounce fill: strictly horizontal opposite of sun at ~24 deg elevation (sin(24°) ≈ 0.407)
        var horizOpp = new Vector3(-ld.X, 0.0f, -ld.Y);
        if (horizOpp.LengthSquared() < 1e-4f) horizOpp = new Vector3(1.0f, 0.0f, 0.0f);
        horizOpp = horizOpp.Normalized();
        var toBounce = (horizOpp * 0.9135f + Vector3.Up * 0.4067f).Normalized();
        _bounceLight.LookAtFromPosition(toBounce * 120.0f, Vector3.Zero, Vector3.Up);

        float weatherSoften = weather switch
        {
            WorldClock.Weather.Rain => 0.62f,
            WorldClock.Weather.Fog => 0.82f,
            _ => 0.0f,
        };

        // 1. Warm sunlight (day) -> golden sunset (dusk) -> cool silver moonlight (night)
        // High dynamic contrast under AgX so sunlit sandstone gleams warm ivory while back cliffs drop deep cobalt!
        float lowSun = Math.Clamp(1.0f - ld.Z * 1.55f, 0.0f, 0.75f);
        var daySunCol = new Color(1.0f, 0.91f, 0.74f).Lerp(new Color(1.0f, 0.74f, 0.46f), lowSun);
        var moonCol = new Color(0.64f, 0.78f, 1.0f);
        var sunCol = daySunCol.Lerp(moonCol, night);
        float sunEnergy = Mathf.Lerp(2.15f, 0.74f, night) * Mathf.Lerp(1.0f, 0.34f, weatherSoften);

        _sunLight.LightColor = sunCol;
        _sunLight.LightEnergy = sunEnergy;
        _sunLight.ShadowBlur = Mathf.Lerp(0.95f, 2.40f, weatherSoften);
        _sunLight.ShadowOpacity = Mathf.Lerp(0.95f, 0.54f, weatherSoften);

        // 2. Shadowless warm ochre bounce light for sculpted leeward rock facets
        var bounceCol = new Color(0.96f, 0.70f, 0.42f);
        float bounceEnergy = 0.20f * (1.0f - night) * (1.0f - 0.50f * weatherSoften);
        _bounceLight.LightColor = bounceCol;
        _bounceLight.LightEnergy = bounceEnergy;

        // 3. Deep cool cobalt ambient skylight (keeps shadows crisp & richly shaded under AgX!)
        var dayAmb = new Color(0.40f, 0.54f, 0.78f);
        var nightAmb = new Color(0.20f, 0.30f, 0.50f);
        var ambCol = dayAmb.Lerp(nightAmb, night);
        float ambEnergy = Mathf.Lerp(0.28f, 0.52f, weatherSoften) * Mathf.Lerp(1.0f, 0.70f, night);
        _envResource.AmbientLightColor = ambCol;
        _envResource.AmbientLightEnergy = ambEnergy;

        // 4. Calibrate neutral_rgb under AgX tonemapping so flat sunlit meadow maps cleanly to ~1.0
        const float flatAlbedo = 0.88f;
        float sunNdotL = MathF.Max(0.22f, toLight.Y);
        float bounceNdotL = toBounce.Y;
        float linR = (ambCol.R * ambEnergy + sunCol.R * sunEnergy * sunNdotL + bounceCol.R * bounceEnergy * bounceNdotL) * flatAlbedo;
        float linG = (ambCol.G * ambEnergy + sunCol.G * sunEnergy * sunNdotL + bounceCol.G * bounceEnergy * bounceNdotL) * flatAlbedo;
        float linB = (ambCol.B * ambEnergy + sunCol.B * sunEnergy * sunNdotL + bounceCol.B * bounceEnergy * bounceNdotL) * flatAlbedo;

        static float AgxApprox(float x)
        {
            float v = MathF.Max(0.0f, x);
            float tm = v / (v + 0.56f);
            return MathF.Pow(Math.Clamp(tm * 1.15f, 0.04f, 0.98f), 1.0f / 2.2f);
        }
        _compositeMat.SetShaderParameter("neutral_rgb", new Vector3(AgxApprox(linR), AgxApprox(linG), AgxApprox(linB)));
        _compositeMat.SetShaderParameter("night_factor", night);
        _compositeMat.SetShaderParameter("weather_soften", weatherSoften);

        // Seasonal foliage tint on 3D faceted tree balls
        _canopyMat?.SetShaderParameter("season_tint", new Vector3(st.TreeTint.R, st.TreeTint.G, st.TreeTint.B));
        _canopyMat?.SetShaderParameter("season_autumn", st.Autumn);
        _canopyMat?.SetShaderParameter("season_snow", st.TreeSnow);
    }

    public void Sync(
        BattleWorld world,
        ForestCanopyLayer forestCanopy,
        FogOfWarLayer fogLayer,
        Vector2 cameraCenterM,
        Vector2 viewHalfSizeM,
        float clockSec)
    {
        if (!Enabled || world == null) return;
        ulong t0 = Time.GetTicksUsec();

        if (fogLayer != null)
        {
            var fogRect = fogLayer.CanopyCoverage();
            if (fogRect != _lastFogRect)
            {
                _lastFogRect = fogRect;
                var fogTex = fogLayer.CanopyTexture();
                _compositeMat.SetShaderParameter("fog_rect", fogRect);
                _compositeMat.SetShaderParameter("fog_texture", fogTex);
                _canopyOverlayMat.SetShaderParameter("fog_rect", fogRect);
                _canopyOverlayMat.SetShaderParameter("fog_texture", fogTex);
            }
        }

        SyncTerrainMesh(world, cameraCenterM, viewHalfSizeM);
        SyncFortresses(world);
        SyncVillages(world);
        SyncTrees(world, forestCanopy);
        SyncSoldiers(world, cameraCenterM, viewHalfSizeM);
        SyncFireLights(world, cameraCenterM, viewHalfSizeM, clockSec);

        if (_paused)
        {
            if (_terrainViewport != null) _terrainViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            if (_structuresViewport != null) _structuresViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            if (_canopyViewport != null) _canopyViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        }

        LastSyncMs = (Time.GetTicksUsec() - t0) * 0.001f;
    }

    private void AlignCameras()
    {
        if (!Enabled || !IsInsideTree() || _terrainViewport == null || _terrainCam == null || _compositeSprite == null)
            return;

        var vp = GetViewport();
        if (vp == null) return;
        var frameF = vp.GetVisibleRect().Size;
        var frame = new Vector2I((int)frameF.X, (int)frameF.Y);
        var canvas = vp.CanvasTransform;
        if (frame.X < 4 || frame.Y < 4) return;
        if (frame == _lastFrameSize && canvas == _lastCanvas) return;

        _lastFrameSize = frame;
        _lastCanvas = canvas;
        if (_paused)
        {
            _terrainViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            _structuresViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            _canopyViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        }

        float scale = Math.Clamp(ProxyResolutionScale, 0.5f, 1.0f);
        int subW = Math.Max(128, (int)MathF.Round(frame.X * scale));
        int subH = Math.Max(72, (int)MathF.Round(frame.Y * scale));
        var desiredSize = new Vector2I(subW, subH);
        if (_terrainViewport.Size != desiredSize) _terrainViewport.Size = desiredSize;
        if (_structuresViewport.Size != desiredSize) _structuresViewport.Size = desiredSize;
        if (_canopyViewport.Size != desiredSize) _canopyViewport.Size = desiredSize;

        float zoom = MathF.Max(0.02f, canvas.X.Length());
        var invCanvas = canvas.AffineInverse();
        var centerPx = invCanvas * (frameF * 0.5f);
        var centerM = centerPx / Pxm;
        float visHeightM = frameF.Y / (zoom * Pxm);
        float visWidthM = frameF.X / (zoom * Pxm);

        var camPos = new Vector3(centerM.X, _terrainMaxY + 140.0f, centerM.Y);
        float camFar = _terrainMaxY + 260.0f;
        foreach (var cam in new[] { _terrainCam, _structuresCam, _canopyCam })
        {
            if (cam == null) continue;
            cam.Size = visHeightM;
            cam.Position = camPos;
            cam.Far = camFar;
        }

        // Zoom-adaptive tight SSAO radius so wall roots, rock ledges & tree crevices stay crisp at every zoom level
        if (_envResource != null)
            _envResource.SsaoRadius = Math.Clamp(visHeightM * 0.017f, 0.95f, 2.25f);

        if (_sunLight != null)
        {
            float span = MathF.Max(visWidthM, visHeightM);
            _sunLight.DirectionalShadowMaxDistance = Math.Clamp(span * 1.65f + 60.0f, 110.0f, 440.0f);
        }

        var xform = invCanvas * Transform2D.Identity.Scaled(new Vector2(frameF.X / subW, frameF.Y / subH));
        _compositeSprite.GlobalTransform = xform;
        _structuresSprite.GlobalTransform = xform;
        _canopySprite.GlobalTransform = xform;
    }

    private static float Hash2D(int gx, int gz, int salt)
    {
        unchecked
        {
            uint h = (uint)(gx * 374761393 + gz * 668265263 + salt * 1442695041);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFFu) * (1.0f / 65535.0f);
        }
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-5f, e1 - e0), 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    private void EnsureTerrainBuffers(int gridN)
    {
        if (_bufGridN == gridN) return;
        _bufGridN = gridN;
        int vCount = gridN * gridN;
        int qCount = (gridN - 1) * (gridN - 1);
        _verts = new Vector3[vCount];
        _norms = new Vector3[vCount];
        _heights = new float[vCount];
        _heightBytes = new byte[vCount * sizeof(float)];
        _heightImg = Image.CreateEmpty(gridN, gridN, false, Image.Format.Rf);
        _heightTex = ImageTexture.CreateFromImage(_heightImg);
        _rockMasks = new float[vCount];
        _colors = new Color[vCount];
        _indices = new int[qCount * 6];
    }

    private void SyncTerrainMesh(BattleWorld world, Vector2 centerM, Vector2 halfSizeM)
    {
        var terrain = world.Terrain;
        if (terrain == null) return;

        float neededHalf = MathF.Max(halfSizeM.X, halfSizeM.Y) + TerrainMarginM;
        bool terrainChanged = terrain != _lastTerrainRef || world.LandformVersion != _lastLandformVer
            || world.StructureVersion != _lastStructureVer;
        bool movedFar = float.IsNaN(_lastTerrainCenter.X)
            || centerM.DistanceSquaredTo(_lastTerrainCenter) > TerrainRebuildShiftM * TerrainRebuildShiftM
            || MathF.Abs(neededHalf - _lastTerrainHalfSpan) > 22.0f;

        if (!terrainChanged && !movedFar) return;

        _lastTerrainRef = terrain;
        _lastLandformVer = world.LandformVersion;
        _lastTerrainCenter = centerM;
        _lastTerrainHalfSpan = neededHalf;

        if (terrain.IsFlat)
        {
            _terrainMaxY = 4.0f;
            float s = MathF.Max(neededHalf * 2.4f, 400.0f);
            var plane = new PlaneMesh { Size = new Vector2(s, s), SubdivideWidth = 1, SubdivideDepth = 1 };
            _terrainMesh.Mesh = plane;
            _terrainMesh.Position = new Vector3(centerM.X, 0.0f, centerM.Y);
            _terrainMat?.SetShaderParameter("use_bspline_height", false);
            return;
        }

        // Cache fortress & village flattening regions (smooth radial/box falloff -> zero hard square cutouts!)
        _fortFlatBounds.Clear();
        _villageCenters.Clear();
        if (world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
                _fortFlatBounds.Add(f.Bounds.Grow(4.0f));
        }
        if (world.Villages != null)
        {
            foreach (var v in world.Villages.Villages)
                _villageCenters.Add(v.Center);
        }

        // Align strictly to native 2.0m TerrainField lattice (3.0m far out) with PURE SMOOTH vertex heights!
        // Eliminates 100% of ┐└┐└ grid sawtooth cast shadows; C² Cubic B-Spline height texture in the shader
        // carves mathematically smooth geological contour benches & risers per pixel!
        float step = neededHalf > 165.0f ? 3.0f : TerrainStepM;
        int baseGx = (int)MathF.Floor((centerM.X - neededHalf) / step);
        int baseGz = (int)MathF.Floor((centerM.Y - neededHalf) / step);
        int cols = Math.Clamp((int)MathF.Ceiling((neededHalf * 2.0f) / step) + 1, 8, 176);
        int rows = cols;

        EnsureTerrainBuffers(cols);

        float maxY = 4.0f;
        int vi = 0;

        for (int rz = 0; rz < rows; rz++)
        {
            int gz = baseGz + rz;
            float wz = gz * step;
            for (int cx = 0; cx < cols; cx++)
            {
                int gx = baseGx + cx;
                float wx = gx * step;

                var p = new Vector2(wx, wz);
                float h = terrain.GetHeight(p);
                var g = terrain.GetGradient(p);
                float slope = g.Length();

                // Crisp organic rock outcrop mask matching terrain_cartographic.gdshader
                float edgeWarp = MathF.Sin(wx * 0.075f + wz * 0.045f) * 0.06f + MathF.Cos(wx * 0.042f - wz * 0.088f) * 0.05f;
                float slopeRock = SmoothStep(0.17f, 0.40f, slope + edgeWarp) * SmoothStep(4.2f, 8.2f, h);
                float peakRock = SmoothStep(12.0f, 17.5f, h + edgeWarp * 14.0f) * 0.92f;
                float rockMask = MathF.Max(slopeRock, peakRock);
                if (rockMask > 0.001f)
                {
                    if (terrain.GetWaterDepth(p) > 0.01f) rockMask = 0.0f;
                    else
                    {
                        for (int fi = 0; fi < _fortFlatBounds.Count; fi++)
                        {
                            var b = _fortFlatBounds[fi];
                            float dx = MathF.Max(MathF.Max(b.Position.X - p.X, 0.0f), p.X - b.End.X);
                            float dy = MathF.Max(MathF.Max(b.Position.Y - p.Y, 0.0f), p.Y - b.End.Y);
                            float d = MathF.Sqrt(dx * dx + dy * dy);
                            if (d < 10.0f) rockMask *= SmoothStep(1.5f, 10.0f, d);
                        }
                        for (int vi2 = 0; vi2 < _villageCenters.Count; vi2++)
                        {
                            float d = p.DistanceTo(_villageCenters[vi2]);
                            if (d < 24.0f) rockMask *= SmoothStep(12.0f, 24.0f, d);
                        }
                    }
                }

                if (h > maxY) maxY = h;
                _heights[vi] = h;
                _rockMasks[vi] = rockMask;
                _verts[vi] = new Vector3(wx, h, wz);
                _norms[vi] = new Vector3(-g.X, 1.0f, -g.Y).Normalized();
                _colors[vi] = new Color(rockMask, 0.5f, 0.96f, 0.0f);
                vi++;
            }
        }
        _terrainMaxY = maxY;

        // Upload zero-GC RF heightmap texture to proxy_terrain_diorama.gdshader for C² Cubic B-Spline contours!
        Buffer.BlockCopy(_heights, 0, _heightBytes, 0, _heightBytes.Length);
        _heightImg.SetData(cols, rows, false, Image.Format.Rf, _heightBytes);
        _heightTex.Update(_heightImg);
        if (_terrainMat != null)
        {
            _terrainMat.SetShaderParameter("use_bspline_height", true);
            _terrainMat.SetShaderParameter("height_tex", _heightTex);
            _terrainMat.SetShaderParameter("height_origin", new Vector2(baseGx * step, baseGz * step));
            _terrainMat.SetShaderParameter("height_step", step);
            _terrainMat.SetShaderParameter("height_grid_size", new Vector2(cols, rows));
        }

        // Pass 2: Pack geometric diorama features into vertex COLOR (R=rockMask, G=curvature, B=cavityAO, A=strataPhase)
        for (int rz = 0; rz < rows; rz++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int idx = rz * cols + cx;
                float hC = _heights[idx];
                float hL = _heights[rz * cols + Math.Max(0, cx - 1)];
                float hR = _heights[rz * cols + Math.Min(cols - 1, cx + 1)];
                float hU = _heights[Math.Max(0, rz - 1) * cols + cx];
                float hD = _heights[Math.Min(rows - 1, rz + 1) * cols + cx];
                float laplacian = hC - 0.25f * (hL + hR + hU + hD);

                float rm = _rockMasks[idx];
                float curvNorm = Math.Clamp(0.5f + laplacian * 0.22f, 0.0f, 1.0f);
                float ao = Math.Clamp(0.96f + laplacian * 0.14f, 0.76f, 1.04f);
                _colors[idx] = new Color(rm, curvNorm, ao, _colors[idx].A);
            }
        }

        // Pass 3: Adaptive diagonal flip (samples cell center on rocky cells only -> zero cliff checkerboarding & fast!)
        int ii = 0;
        for (int rz = 0; rz < rows - 1; rz++)
        {
            int row0 = rz * cols;
            int row1 = (rz + 1) * cols;
            for (int cx = 0; cx < cols - 1; cx++)
            {
                int i00 = row0 + cx;
                int i10 = i00 + 1;
                int i01 = row1 + cx;
                int i11 = i01 + 1;

                float y00 = _heights[i00], y10 = _heights[i10], y01 = _heights[i01], y11 = _heights[i11];
                bool flip;
                if (_rockMasks[i00] > 0.05f || _rockMasks[i10] > 0.05f || _rockMasks[i01] > 0.05f || _rockMasks[i11] > 0.05f)
                {
                    float midX = 0.25f * (_verts[i00].X + _verts[i10].X + _verts[i01].X + _verts[i11].X);
                    float midZ = 0.25f * (_verts[i00].Z + _verts[i10].Z + _verts[i01].Z + _verts[i11].Z);
                    float yc = terrain.GetHeight(new Vector2(midX, midZ));
                    float e0 = MathF.Abs(0.5f * (y00 + y11) - yc);
                    float e1 = MathF.Abs(0.5f * (y10 + y01) - yc);
                    flip = e1 < e0;
                }
                else
                {
                    flip = MathF.Abs(y10 - y01) < MathF.Abs(y00 - y11);
                }

                if (!flip)
                {
                    _indices[ii++] = i00; _indices[ii++] = i10; _indices[ii++] = i11;
                    _indices[ii++] = i00; _indices[ii++] = i11; _indices[ii++] = i01;
                }
                else
                {
                    _indices[ii++] = i00; _indices[ii++] = i10; _indices[ii++] = i01;
                    _indices[ii++] = i10; _indices[ii++] = i11; _indices[ii++] = i01;
                }
            }
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = _verts;
        arrays[(int)Mesh.ArrayType.Normal] = _norms;
        arrays[(int)Mesh.ArrayType.Color] = _colors;
        arrays[(int)Mesh.ArrayType.Index] = _indices;

        _terrainArrayMesh.ClearSurfaces();
        _terrainArrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        _terrainMesh.Mesh = _terrainArrayMesh;
        _terrainMesh.Position = Vector3.Zero;
    }

    private void SyncFortresses(BattleWorld world)
    {
        var fsys = world.Fortresses;
        if (fsys == null) return;
        if (world.StructureVersion == _lastStructureVer && fsys.Fortresses.Count == _lastFortCount) return;

        _lastStructureVer = world.StructureVersion;
        _lastFortCount = fsys.Fortresses.Count;

        foreach (Node ch in _fortressRoot.GetChildren()) ch.QueueFree();

        var terrain = world.Terrain;
        foreach (var fort in fsys.Fortresses)
        {
            float keepBaseY = terrain != null ? terrain.GetHeight(fort.KeepPos) : 0.0f;
            if (fort.IsCamp)
            {
                AddPitchedHouseProxy(_fortressRoot, new Vector3(fort.KeepPos.X, keepBaseY, fort.KeepPos.Y),
                    4.6f, 1.4f, 1.8f, 4.2f, 0.0f, _stoneWallMat, _roofVillageMat);
                continue;
            }

            // Stepped stone keep plinth
            AddBoxProxy(_fortressRoot, new Vector3(fort.KeepPos.X, keepBaseY + 0.55f, fort.KeepPos.Y),
                new Vector3(5.6f, 1.1f, 5.6f), 0.0f, _stoneTrimMat);
            AddBoxProxy(_fortressRoot, new Vector3(fort.KeepPos.X, keepBaseY + 1.25f, fort.KeepPos.Y),
                new Vector3(3.8f, 0.45f, 3.8f), 0.0f, _stoneWallMat);

            // Courtyard diorama houses with warm limestone walls & terracotta pitched roofs!
            if (fort.Layout != null && !fort.Layout.IsEmpty && fort.Layout.Buildings != null)
            {
                foreach (var b in fort.Layout.Buildings)
                {
                    float by = terrain != null ? terrain.GetHeight(b.Pos) : keepBaseY;
                    AddPitchedHouseProxy(_fortressRoot, new Vector3(b.Pos.X, by, b.Pos.Y),
                        b.Size.X, 2.3f, 2.1f, b.Size.Y, -b.Angle, _stoneWallMat, _roofTerracottaMat);
                }
            }

            // Inner stone ramps & siege ladders
            foreach (int rId in fort.RampIds)
            {
                var r = fsys.Ramps[rId];
                if (!r.Active) continue;
                var mid = (r.StartPos + r.EndPos) * 0.5f;
                float len = MathF.Max(2.0f, r.GetLength());
                float ang = r.GetDir().Angle();
                float h0 = terrain != null ? terrain.GetHeight(r.StartPos) : keepBaseY;
                float h1 = h0 + (r.IsLadder ? 4.8f : 4.2f);
                AddSlopedRampProxy(_fortressRoot, r.StartPos, r.EndPos, h0, h1, r.HalfWidth * 2.0f,
                    r.IsLadder ? _timberMat : _stoneTrimMat);
            }

            foreach (int segId in fort.WallSegmentIds)
            {
                var seg = fsys.WallSegments[segId];
                float baseY = seg.BaseHeight;
                float h = MathF.Max(2.5f, seg.WallHeight);

                if (seg.IsBreached)
                {
                    // Low breached stone rubble pile
                    AddBoxProxy(_fortressRoot, new Vector3(seg.Center.X, baseY + 0.55f, seg.Center.Y),
                        new Vector3(seg.HalfLength * 1.85f, 1.1f, seg.HalfThickness * 2.2f), -seg.Angle, _rubbleMat);
                    continue;
                }

                if (seg.Kind == FortressSystem.KindTower)
                {
                    float r = MathF.Max(seg.HalfThickness, seg.HalfLength) * 1.12f;
                    float th = h + 1.3f;
                    AddCrenellatedTowerProxy(_fortressRoot, new Vector3(seg.Center.X, baseY, seg.Center.Y), r, th);
                }
                else if (seg.Kind == FortressSystem.KindGate)
                {
                    float gateH = h + 1.4f;
                    float wingW = MathF.Max(2.2f, seg.GateWingWidth);
                    var tangent = Vector2.FromAngle(seg.Angle);
                    var leftP = seg.Center - tangent * (seg.HalfLength + wingW * 0.5f);
                    var rightP = seg.Center + tangent * (seg.HalfLength + wingW * 0.5f);
                    float thick = seg.HalfThickness * 2.2f;
                    AddBoxProxy(_fortressRoot, new Vector3(leftP.X, baseY + gateH * 0.5f, leftP.Y),
                        new Vector3(wingW, gateH, thick), -seg.Angle, _stoneWallMat);
                    AddBoxProxy(_fortressRoot, new Vector3(rightP.X, baseY + gateH * 0.5f, rightP.Y),
                        new Vector3(wingW, gateH, thick), -seg.Angle, _stoneWallMat);

                    // Top walkway / lintel over the gate passage
                    float lintelH = 2.0f;
                    AddBoxProxy(_fortressRoot, new Vector3(seg.Center.X, baseY + h - lintelH * 0.5f, seg.Center.Y),
                        new Vector3(seg.HalfLength * 2.0f, lintelH, seg.HalfThickness * 2.0f), -seg.Angle, _stoneTrimMat);

                    if (!seg.IsGateOpen)
                    {
                        AddBoxProxy(_fortressRoot, new Vector3(seg.Center.X, baseY + (h - lintelH) * 0.5f, seg.Center.Y),
                            new Vector3(seg.HalfLength * 1.92f, MathF.Max(1.0f, h - lintelH), seg.HalfThickness * 0.85f), -seg.Angle, _timberMat);
                    }
                    else
                    {
                        // Swung-open inward timber double gate doors!
                        var inward = -seg.OutwardNormal * (seg.HalfThickness * 0.85f);
                        var dL = seg.Center - tangent * (seg.HalfLength - 0.45f) + inward;
                        var dR = seg.Center + tangent * (seg.HalfLength - 0.45f) + inward;
                        AddBoxProxy(_fortressRoot, new Vector3(dL.X, baseY + 1.8f, dL.Y),
                            new Vector3(0.45f, 3.6f, seg.HalfThickness * 1.5f), -seg.Angle, _timberMat);
                        AddBoxProxy(_fortressRoot, new Vector3(dR.X, baseY + 1.8f, dR.Y),
                            new Vector3(0.45f, 3.6f, seg.HalfThickness * 1.5f), -seg.Angle, _timberMat);
                    }
                }
                else
                {
                    AddCrenellatedWallProxy(_fortressRoot, seg, baseY, h);
                }
            }
        }
    }

    private void SyncVillages(BattleWorld world)
    {
        var vsys = world.Villages;
        if (vsys == null) return;
        if (vsys.Version == _lastVillageVer) return;
        _lastVillageVer = vsys.Version;

        foreach (Node ch in _villageRoot.GetChildren()) ch.QueueFree();

        var terrain = world.Terrain;
        foreach (var v in vsys.Villages)
        {
            if (v.State == VillageState.Razed) continue;
            float hallY = terrain != null ? terrain.GetHeight(v.Center) : 0.0f;
            AddPitchedHouseProxy(_villageRoot, new Vector3(v.Center.X, hallY, v.Center.Y),
                5.8f, 2.2f, 2.2f, 4.2f, 0.0f, _stoneWallMat, _roofTerracottaMat);

            foreach (var h in v.Houses)
            {
                var p = v.Center + h.Offset;
                float hy = terrain != null ? terrain.GetHeight(p) : hallY;
                AddPitchedHouseProxy(_villageRoot, new Vector3(p.X, hy, p.Y),
                    h.Size.X, 1.55f, 1.55f, h.Size.Y, -h.Angle, _stoneWallMat, _roofVillageMat);
            }
        }
    }

    private void SyncTrees(BattleWorld world, ForestCanopyLayer forestCanopy)
    {
        if (forestCanopy == null) return;
        if (forestCanopy.TreeLayoutVersion == _lastTreeVer) return;
        _lastTreeVer = forestCanopy.TreeLayoutVersion;

        _treeScratch.Clear();
        forestCanopy.CopyVisibleTrees(_treeScratch, MaxTreeProxies);
        var terrain = world.Terrain;
        var mm = _treeBatch.Multimesh;
        int n = Math.Min(_treeScratch.Count, MaxTreeProxies);

        for (int i = 0; i < n; i++)
        {
            var t = _treeScratch[i];
            float h = terrain != null ? terrain.GetHeight(new Vector2(t.X, t.Y)) : 0.0f;
            float r = MathF.Max(1.0f, t.Z);
            int style = (int)t.W;
            float toneSeed = ((style >> 10) & 255) / 255.0f;
            float rotY = ((style >> 3) & 127) * (MathF.Tau / 127.0f);
            float crownH = r * Mathf.Lerp(0.76f, 0.96f, toneSeed);
            float centerY = h + r * 0.92f;
            var basis = new Basis(Vector3.Up, rotY) * Basis.FromScale(new Vector3(r * 0.90f, crownH, r * 0.90f));
            mm.SetInstanceTransform(i, new Transform3D(basis, new Vector3(t.X, centerY, t.Y)));

            var baseCol = TreePalette[(style & 7) % TreePalette.Length];
            float shadeVar = 0.88f + 0.24f * toneSeed;
            mm.SetInstanceColor(i, new Color(baseCol.R * shadeVar, baseCol.G * shadeVar, baseCol.B * shadeVar, toneSeed));
        }
        mm.VisibleInstanceCount = n;
        ActiveTreeProxies = n;
    }

    private void SyncSoldiers(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfSizeM)
    {
        var k = world.Kernel;
        var terrain = world.Terrain;
        var forts = world.Fortresses;
        bool hasForts = forts != null && !forts.IsEmpty();
        bool fogOn = world.FogOfWarEnabled;

        var cull = new Rect2(cameraCenterM - viewHalfSizeM, viewHalfSizeM * 2.0f).Grow(18.0f);
        var mm = _soldierBatch.Multimesh;
        int count = 0;
        int slots = k.SoldierSlots;

        for (int sid = 0; sid < slots && count < MaxSoldierProxies; sid++)
        {
            if (k.AliveArr[sid] == 0) continue;
            if (fogOn && k.FactionArr[sid] != 0 && !k.VisualAt(sid).Clear) continue;

            float sx = k.PosXArr[sid];
            float sy = k.PosYArr[sid];
            if (sx < cull.Position.X || sx > cull.End.X || sy < cull.Position.Y || sy > cull.End.Y) continue;

            float baseY = terrain != null ? terrain.GetHeight(new Vector2(sx, sy)) : 0.0f;
            if (hasForts)
                baseY = forts.SampleEffectiveHeightAndFlags(new Vector2(sx, sy), baseY, k.FactionArr[sid]);

            bool mounted = k.IsUnitMounted(k.UnitTypeIdArr[sid]) || k.VisualAt(sid).IsGeneral;
            float facing = k.FacingArr[sid];
            Basis basis;
            float lift;
            if (mounted)
            {
                basis = new Basis(Vector3.Up, -facing) * Basis.FromScale(new Vector3(1.55f, 1.40f, 1.05f));
                lift = 1.25f;
            }
            else
            {
                basis = Basis.FromScale(new Vector3(0.95f, 1.05f, 0.95f));
                lift = 0.88f;
            }
            mm.SetInstanceTransform(count, new Transform3D(basis, new Vector3(sx, baseY + lift, sy)));
            count++;
        }

        mm.VisibleInstanceCount = count;
        ActiveSoldierProxies = count;
    }

    private void SyncFireLights(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfSizeM, float clockSec)
    {
        float night = world.EnvClock?.GetNightFactor() ?? 0.0f;
        var cull = new Rect2(cameraCenterM - viewHalfSizeM, viewHalfSizeM * 2.0f).Grow(34.0f);
        var terrain = world.Terrain;
        bool fogOn = world.FogOfWarEnabled;

        _fireScratch.Clear();

        if (world.Villages != null)
        {
            foreach (var v in world.Villages.Villages)
            {
                if (fogOn && !v.Discovered) continue;
                if (!cull.HasPoint(v.Center)) continue;
                float h = terrain != null ? terrain.GetHeight(v.Center) : 0.0f;
                if (v.State == VillageState.UnderRaid)
                {
                    float flick = 0.88f + 0.20f * MathF.Sin(clockSec * 11.3f + v.Id * 2.7f);
                    _fireScratch.Add((new Vector3(v.Center.X, h + 5.5f, v.Center.Y),
                        new Color(1.0f, 0.42f, 0.12f), 4.6f * flick, 34.0f, 100.0f));
                }
                else if (v.State != VillageState.Razed && night > 0.12f)
                {
                    float flick = 0.94f + 0.08f * MathF.Sin(clockSec * 5.2f + v.Id * 1.9f);
                    _fireScratch.Add((new Vector3(v.Center.X, h + 5.2f, v.Center.Y),
                        new Color(1.0f, 0.56f, 0.18f), 2.8f * night * flick, 26.0f, 40.0f));
                }
            }
        }

        if (night > 0.12f && world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (!cull.HasPoint(f.KeepPos)) continue;
                float h = terrain != null ? terrain.GetHeight(f.KeepPos) : 0.0f;
                float flick = 0.94f + 0.07f * MathF.Sin(clockSec * 6.4f + f.Id * 3.1f);
                _fireScratch.Add((new Vector3(f.KeepPos.X, h + 6.2f, f.KeepPos.Y),
                    new Color(1.0f, 0.54f, 0.18f), 3.4f * night * flick, 30.0f, 70.0f));
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = world.Fortresses.WallSegments[segId];
                    if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached && cull.HasPoint(seg.Center))
                    {
                        _fireScratch.Add((new Vector3(seg.Center.X, seg.BaseHeight + seg.WallHeight + 2.8f, seg.Center.Y),
                            new Color(1.0f, 0.54f, 0.18f), 2.8f * night * flick, 24.0f, 68.0f));
                        break;
                    }
                }
            }
        }

        if (night > 0.15f)
        {
            foreach (var sq in world.Squads)
            {
                if (!sq.SimActive) continue;
                if (fogOn && sq.Faction != FactionDefs.Player) continue;
                bool isCampFire = sq.IsSleeping;
                bool isPlayerCommander = sq.Faction == FactionDefs.Player && sq.GeneralId >= 0;
                if (!isCampFire && !isPlayerCommander) continue;

                var c = world.GetSquadCentroid(sq.Id);
                if (!cull.HasPoint(c)) continue;
                float h = terrain != null ? terrain.GetHeight(c) : 0.0f;
                float flick = 0.92f + 0.10f * MathF.Sin(clockSec * 7.8f + sq.Id * 1.7f);
                _fireScratch.Add((new Vector3(c.X, h + 4.8f, c.Y),
                    isCampFire ? new Color(1.0f, 0.50f, 0.14f) : new Color(1.0f, 0.58f, 0.22f),
                    (isCampFire ? 3.2f : 2.4f) * night * flick,
                    isCampFire ? 26.0f : 20.0f,
                    isCampFire ? 65.0f : 55.0f));
            }
        }

        if (_fireScratch.Count > FireLightPoolSize)
            _fireScratch.Sort((a, b) => b.Priority.CompareTo(a.Priority));

        int active = Math.Min(_fireScratch.Count, FireLightPoolSize);
        for (int i = 0; i < FireLightPoolSize; i++)
        {
            var light = _fireLights[i];
            if (i < active)
            {
                var src = _fireScratch[i];
                light.Visible = true;
                light.Position = src.Pos;
                light.LightColor = src.Col;
                light.LightEnergy = src.Energy;
                light.OmniRange = src.Range;
                _firePoolUniform[i] = new Vector4(src.Pos.X, src.Pos.Z, src.Range * 0.72f, Math.Clamp(src.Energy * 0.26f, 0.15f, 1.2f));
            }
            else
            {
                light.Visible = false;
                _firePoolUniform[i] = Vector4.Zero;
            }
        }
        ActiveFireLights = active;
        _compositeMat?.SetShaderParameter("fire_count", active);
        _compositeMat?.SetShaderParameter("fire_pools", _firePoolUniform);
    }

    /// <summary>
    /// Registers a colored 3D structure mesh on LayerStructures plus a zero-copy ShadowsOnly twin on LayerTerrain
    /// so walls, battlements, towers &amp; pitched roofs cast razor-sharp 3D shadows onto terrain &amp; roads.
    /// </summary>
    private static void AddStructureMeshWithShadow(Node3D parent, Mesh mesh, Vector3 pos, float rotY)
    {
        var rot = new Vector3(0.0f, rotY, 0.0f);
        parent.AddChild(new MeshInstance3D
        {
            Mesh = mesh,
            Position = pos,
            Rotation = rot,
            Layers = LayerStructures,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        });
        parent.AddChild(new MeshInstance3D
        {
            Mesh = mesh,
            Position = pos,
            Rotation = rot,
            Layers = LayerTerrain,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
        });
    }

    private void AddBoxProxy(Node3D parent, Vector3 pos, Vector3 size, float rotY, Material mat)
    {
        var box = new BoxMesh { Size = size, Material = mat };
        AddStructureMeshWithShadow(parent, box, pos, rotY);
    }

    private void AddSlopedRampProxy(Node3D parent, Vector2 startM, Vector2 endM, float y0, float y1, float width, Material mat)
    {
        var dir = endM - startM;
        float len = dir.Length();
        if (len < 0.2f) return;
        var right = new Vector2(-dir.Y, dir.X) / len * (width * 0.5f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(mat);

        Vector3 sL = new(startM.X - right.X, y0, startM.Y - right.Y);
        Vector3 sR = new(startM.X + right.X, y0, startM.Y + right.Y);
        Vector3 eL = new(endM.X - right.X, y1, endM.Y - right.Y);
        Vector3 eR = new(endM.X + right.X, y1, endM.Y + right.Y);
        Vector3 bL = new(endM.X - right.X, y0, endM.Y - right.Y);
        Vector3 bR = new(endM.X + right.X, y0, endM.Y + right.Y);

        void Q(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            var n = (c - a).Cross(b - a).Normalized();
            st.SetNormal(n);
            st.AddVertex(a); st.AddVertex(b); st.AddVertex(c);
            st.AddVertex(a); st.AddVertex(c); st.AddVertex(d);
        }
        void T(Vector3 a, Vector3 b, Vector3 c)
        {
            var n = (c - a).Cross(b - a).Normalized();
            st.SetNormal(n);
            st.AddVertex(a); st.AddVertex(b); st.AddVertex(c);
        }

        Q(sL, sR, eR, eL); // top slope
        Q(eL, eR, bR, bL); // back wall
        T(sL, eL, bL);     // side
        T(sR, bR, eR);     // side

        AddStructureMeshWithShadow(parent, st.Commit(), Vector3.Zero, 0.0f);
    }

    private void AddPitchedHouseProxy(Node3D parent, Vector3 baseCenter, float lengthX, float wallH, float ridgeH, float widthZ, float rotY,
        Material wallMat, Material roofMat)
    {
        float hx = lengthX * 0.5f;
        float hz = widthZ * 0.5f;
        float topY = wallH + ridgeH;

        // 1. Stone / timber lower walls
        AddBoxProxy(parent, baseCenter + new Vector3(0.0f, wallH * 0.5f, 0.0f),
            new Vector3(lengthX * 0.96f, wallH, widthZ * 0.96f), rotY, wallMat);

        // 2. Dual-slope pitched terracotta/thatch roof with slight eaves overhang
        float rx = hx + 0.18f;
        float rz = hz + 0.18f;
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(roofMat);

        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            var n = (c - a).Cross(b - a).Normalized();
            st.SetNormal(n);
            st.AddVertex(a); st.AddVertex(b); st.AddVertex(c);
            st.AddVertex(a); st.AddVertex(c); st.AddVertex(d);
        }
        void Tri(Vector3 a, Vector3 b, Vector3 c)
        {
            var n = (c - a).Cross(b - a).Normalized();
            st.SetNormal(n);
            st.AddVertex(a); st.AddVertex(b); st.AddVertex(c);
        }

        Vector3 e00 = new(-rx, wallH, -rz), e10 = new(rx, wallH, -rz), e11 = new(rx, wallH, rz), e01 = new(-rx, wallH, rz);
        Vector3 r0 = new(-rx, topY, 0.0f), r1 = new(rx, topY, 0.0f);

        Quad(e00, e10, r1, r0); // North roof slope
        Quad(r0, r1, e11, e01); // South roof slope
        Tri(e10, e11, r1);      // East gable
        Tri(e01, e00, r0);      // West gable

        AddStructureMeshWithShadow(parent, st.Commit(), baseCenter, rotY);
    }

    private void AddCrenellatedWallProxy(Node3D parent, FortressSystem.WallSegment seg, float baseY, float h)
    {
        float fullLen = seg.HalfLength * 2.0f;
        float fullThick = seg.HalfThickness * 2.0f;

        AddBoxProxy(parent, new Vector3(seg.Center.X, baseY + h * 0.5f, seg.Center.Y),
            new Vector3(fullLen, h, fullThick), -seg.Angle, _stoneWallMat);

        const float merlonPitch = 2.35f;
        const float merlonW = 1.15f;
        const float merlonH = 1.15f;
        const float merlonThick = 0.72f;
        int count = Math.Max(2, (int)MathF.Floor((fullLen - 0.6f) / merlonPitch));
        var tangent = Vector2.FromAngle(seg.Angle);
        var outEdge = seg.OutwardNormal * (seg.HalfThickness - merlonThick * 0.5f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(_stoneTrimMat);

        for (int i = 0; i < count; i++)
        {
            float t = (i + 0.5f) / count - 0.5f;
            float along = t * (fullLen - 0.8f);
            var mp = seg.Center + tangent * along + outEdge;
            AppendRotatedBox(st, new Vector3(mp.X, baseY + h + merlonH * 0.5f, mp.Y),
                new Vector3(merlonW, merlonH, merlonThick), -seg.Angle);
        }

        AddStructureMeshWithShadow(parent, st.Commit(), Vector3.Zero, 0.0f);
    }

    private void AddCrenellatedTowerProxy(Node3D parent, Vector3 baseCenter, float r, float th)
    {
        var cyl = new CylinderMesh
        {
            TopRadius = r,
            BottomRadius = r * 1.05f,
            Height = th,
            RadialSegments = 14,
            Material = _stoneWallMat,
        };
        AddStructureMeshWithShadow(parent, cyl, new Vector3(baseCenter.X, baseCenter.Y + th * 0.5f, baseCenter.Z), 0.0f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(_stoneTrimMat);
        const int merlons = 8;
        float rimR = MathF.Max(0.8f, r - 0.36f);
        float mW = MathF.Max(0.85f, r * 0.38f);
        const float mH = 1.05f;
        const float mD = 0.68f;
        for (int i = 0; i < merlons; i++)
        {
            float a = i * (MathF.Tau / merlons);
            float cx = baseCenter.X + MathF.Cos(a) * rimR;
            float cz = baseCenter.Z + MathF.Sin(a) * rimR;
            AppendRotatedBox(st, new Vector3(cx, baseCenter.Y + th + mH * 0.5f, cz),
                new Vector3(mD, mH, mW), -a);
        }
        AddStructureMeshWithShadow(parent, st.Commit(), Vector3.Zero, 0.0f);
    }

    private static void AppendRotatedBox(SurfaceTool st, Vector3 center, Vector3 size, float rotY)
    {
        float hx = size.X * 0.5f, hy = size.Y * 0.5f, hz = size.Z * 0.5f;
        var b = new Basis(Vector3.Up, rotY);
        Vector3 P(float x, float y, float z) => center + b * new Vector3(x, y, z);

        Vector3 v000 = P(-hx, -hy, -hz), v100 = P(hx, -hy, -hz), v101 = P(hx, -hy, hz), v001 = P(-hx, -hy, hz);
        Vector3 v010 = P(-hx, hy, -hz), v110 = P(hx, hy, -hz), v111 = P(hx, hy, hz), v011 = P(-hx, hy, hz);

        void Q(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
        {
            var n = (p2 - p0).Cross(p1 - p0).Normalized();
            st.SetNormal(n);
            st.AddVertex(p0); st.AddVertex(p1); st.AddVertex(p2);
            st.AddVertex(p0); st.AddVertex(p2); st.AddVertex(p3);
        }
        Q(v010, v110, v111, v011);
        Q(v000, v100, v110, v010);
        Q(v101, v001, v011, v111);
        Q(v100, v101, v111, v110);
        Q(v001, v000, v010, v011);
    }
}
