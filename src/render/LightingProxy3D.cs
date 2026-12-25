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
///   Layer 1 (Z = 12, below units): C² B-Spline faceted terraced 3D terrain light/shadow/SSAO/AgX map
///           composited with full 3-temperature RGB chroma onto ink-free 2D meadow/sandstone/roads/rivers.
///   Layer 2 (Z = 13, below units): 3D procedural masonry fortresses, terracotta villages, 3D roadside
///           settlements, tree trunks, sandstone boulders, and meadow grass shrubs.
///   Layer 3 (Z = 34, above units): 3D multi-lobe olive broadleaf trees &amp; conical mountain pines
///           with gentle breeze sway (FoW &amp; hover reveal).
///   Layer 4 (ShadowsOnly):         Compact soldier &amp; cavalry 3D capsules casting crisp shadows onto
///                                  terrain, roads, and fortress wall tops without covering 2D units.
/// </summary>
public partial class LightingProxy3D : Node2D
{
    private const float Pxm = RenderConstants.PixelsPerMeter;
    private const float TerrainMarginM = 52.0f;
    private const float TerrainStepM = 2.0f;
    private const float TerrainRebuildShiftM = 16.0f;
    private const int MaxTreeProxies = 4096;
    private const int MaxPineProxies = 2048;
    private const int MaxBoulderProxies = 768;
    private const int MaxShrubProxies = 1024;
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
    public int ActivePineProxies { get; private set; }
    public int ActiveBoulderProxies { get; private set; }
    public int ActiveShrubProxies { get; private set; }
    public int ActiveSoldierProxies { get; private set; }
    public int ActiveFireLights { get; private set; }

    // Shared World3D hosted by _terrainViewport + two transparent overlay viewports for 3D structures & 3D trees
    private SubViewport _terrainViewport;
    private SubViewport _structuresViewport;
    private SubViewport _canopyViewport;

    private WorldEnvironment _worldEnv;
    private Godot.Environment _envResource;
    private Godot.Environment _overlayEnv;
    private Camera3D _terrainCam;
    private Camera3D _structuresCam;
    private Camera3D _canopyCam;
    private DirectionalLight3D _sunLight;
    private DirectionalLight3D _bounceLight;

    private MeshInstance3D _terrainMesh;
    private ArrayMesh _terrainArrayMesh;
    private ShaderMaterial _terrainMat;
    private MeshInstance3D _rockOutcropMesh;
    private ArrayMesh _rockOutcropArrayMesh;
    private ShaderMaterial _rockOutcropMat;

    private Node3D _fortressRoot;
    private Node3D _villageRoot;
    private Node3D _roadsideRoot;

    // Foliage batches (Detail 3: multi-lobe broadleaf + conical alpine pines + timber trunks)
    private MultiMeshInstance3D _treeBatch;
    private MultiMeshInstance3D _treeShadowBatch;
    private MultiMeshInstance3D _pineBatch;
    private MultiMeshInstance3D _pineShadowBatch;
    private MultiMeshInstance3D _trunkBatch;
    private MultiMeshInstance3D _trunkShadowBatch;
    private ShaderMaterial _canopyMat;
    private ShaderMaterial _pineCanopyMat;

    // Ground micro-props (Detail 1: cliff-foot boulders & meadow grass shrubs)
    private MultiMeshInstance3D _boulderBatch;
    private MultiMeshInstance3D _boulderShadowBatch;
    private MultiMeshInstance3D _shrubBatch;
    private MultiMeshInstance3D _shrubShadowBatch;
    private ShaderMaterial _boulderMat;
    private ShaderMaterial _shrubMat;

    private readonly MultiMeshInstance3D[] _soldierBatches = new MultiMeshInstance3D[4]; // 0=Infantry, 1=Archer, 2=Cavalry/Gen, 3=Spearman
    private readonly OmniLight3D[] _fireLights = new OmniLight3D[FireLightPoolSize];

    // Procedural architectural materials (Detail 2: masonry stone, terracotta tiles, timber, rubble)
    private ShaderMaterial _stoneWallMat;
    private ShaderMaterial _stoneTrimMat;
    private ShaderMaterial _rubbleMat;
    private ShaderMaterial _roofTerracottaMat;
    private ShaderMaterial _roofVillageMat;
    private StandardMaterial3D _timberMat;
    private StandardMaterial3D _trunkMat;
    private StandardMaterial3D _bannerMat;
    private StandardMaterial3D _waterWellMat;
    private StandardMaterial3D _matteWhiteMat;

    private Sprite2D _compositeSprite;
    private ShaderMaterial _compositeMat;
    private Sprite2D _structuresSprite;
    private Sprite2D _canopySprite;
    private ShaderMaterial _canopyOverlayMat;

    private Transform2D _lastCanvas = Transform2D.Identity;
    private Vector2I _lastFrameSize = Vector2I.Zero;
    private Vector3 _lastSunDir = Vector3.Zero;
    private int _shadowDistTier = 1; // 0=150m, 1=250m, 2=390m (hysteresis quantized -> zero zoom shimmer)
    private Vector2 _lastTerrainCenter = new(float.NaN, float.NaN);
    private float _lastTerrainHalfSpan = -1.0f;
    private TerrainField _lastTerrainRef;
    private int _lastLandformVer = -1;
    private int _lastStructureVer = -1;
    private int _lastFortCount = -1;
    private int _lastVillageVer = -1;
    private int _lastRoadsideVer = -1;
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

    // Zero-GC reusable jittered-hex sculpted rock outcrop buffers
    private int _hexBufCols, _hexBufRows;
    private Vector3[] _hexVerts = Array.Empty<Vector3>();
    private float[] _hexRawH = Array.Empty<float>();
    private float[] _hexRock = Array.Empty<float>();
    private float[] _hexCurv = Array.Empty<float>();
    private float[] _hexAo = Array.Empty<float>();
    private readonly List<Vector3> _rockTriVerts = new(12288);
    private readonly List<Vector3> _rockTriNorms = new(12288);
    private readonly List<Color> _rockTriCols = new(12288);

    private readonly List<Vector4> _treeScratch = new(1024);
    private readonly List<(Vector3 Pos, Color Col, float Energy, float Range, float Priority)> _fireScratch = new(32);
    private readonly Vector4[] _firePoolUniform = new Vector4[FireLightPoolSize];

    private static readonly Color[] TreePalette =
    {
        new(0.28f, 0.41f, 0.11f), // rich diorama olive green
        new(0.23f, 0.36f, 0.09f), // deep moss green
        new(0.35f, 0.47f, 0.13f), // sunlit warm olive
        new(0.21f, 0.33f, 0.09f), // shaded forest olive
        new(0.26f, 0.38f, 0.10f), // forest canopy olive
    };

    private static readonly Color[] PinePalette =
    {
        new(0.14f, 0.27f, 0.11f), // alpine spruce green
        new(0.17f, 0.31f, 0.12f), // sunlit highland pine
        new(0.12f, 0.23f, 0.10f), // deep shadow conifer
    };

    private static readonly Color[] ShrubPalette =
    {
        new(0.30f, 0.42f, 0.12f),
        new(0.37f, 0.46f, 0.14f),
        new(0.25f, 0.37f, 0.10f),
    };

    public LightingProxy3D()
    {
        Name = "LightingProxy3D";

        _matteWhiteMat = MakeMatte(Colors.White, 0.95f);
        _timberMat = MakeMatte(new Color(0.45f, 0.30f, 0.18f), 0.90f);
        _trunkMat = MakeMatte(new Color(0.34f, 0.23f, 0.14f), 0.94f);
        _bannerMat = MakeMatte(new Color(0.76f, 0.25f, 0.17f), 0.86f);
        _waterWellMat = MakeMatte(new Color(0.24f, 0.44f, 0.48f), 0.72f);

        var stoneShader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_stone_diorama.gdshader");
        var roofShader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_roof_diorama.gdshader");
        var canopyShader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_canopy_diorama.gdshader");

        _stoneWallMat = MakeStoneShaderMat(stoneShader, new Color(0.67f, 0.63f, 0.55f), new Color(0.40f, 0.37f, 0.31f), 0.78f, 0.48f, 0.24f, false);
        _stoneTrimMat = MakeStoneShaderMat(stoneShader, new Color(0.56f, 0.52f, 0.45f), new Color(0.33f, 0.30f, 0.25f), 0.90f, 0.52f, 0.28f, false);
        _rubbleMat = MakeStoneShaderMat(stoneShader, new Color(0.49f, 0.45f, 0.39f), new Color(0.28f, 0.25f, 0.21f), 1.15f, 0.55f, 0.35f, false);
        _boulderMat = MakeStoneShaderMat(stoneShader, new Color(0.53f, 0.42f, 0.28f), new Color(0.35f, 0.28f, 0.19f), 0.70f, 0.0f, 0.0f, true);

        _roofTerracottaMat = MakeRoofShaderMat(roofShader, new Color(0.58f, 0.24f, 0.13f), new Color(0.70f, 0.48f, 0.32f), new Color(0.36f, 0.14f, 0.08f), 2.15f, 1.45f);
        _roofVillageMat = MakeRoofShaderMat(roofShader, new Color(0.54f, 0.35f, 0.19f), new Color(0.68f, 0.54f, 0.36f), new Color(0.34f, 0.21f, 0.11f), 1.85f, 1.25f);

        _terrainMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_terrain_diorama.gdshader"),
        };
        _terrainMat.SetShaderParameter("use_rock_outcrop_mesh", true);

        _rockOutcropMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_rock_outcrop_diorama.gdshader"),
        };

        _canopyMat = new ShaderMaterial { Shader = canopyShader };
        _canopyMat.SetShaderParameter("facet_strength", 0.76f);
        _canopyMat.SetShaderParameter("wind_strength", 0.11f);
        _canopyMat.SetShaderParameter("is_conifer", 0.0f);

        _pineCanopyMat = new ShaderMaterial { Shader = canopyShader };
        _pineCanopyMat.SetShaderParameter("facet_strength", 0.84f);
        _pineCanopyMat.SetShaderParameter("wind_strength", 0.08f);
        _pineCanopyMat.SetShaderParameter("is_conifer", 1.0f);

        _shrubMat = new ShaderMaterial { Shader = canopyShader };
        _shrubMat.SetShaderParameter("facet_strength", 0.72f);
        _shrubMat.SetShaderParameter("wind_strength", 0.035f);
        _shrubMat.SetShaderParameter("is_conifer", 0.0f);

        // Explicit shared World3D so all 3 orthogonal viewports share one Environment (AgX+SSAO),
        // one DirectionalLight3D sun/bounce rig, and zero duplicated geometry!
        var sharedWorld = new World3D();

        // 1. Primary 3D Terrain Lighting Viewport (Layer 1: terrain + shadows cast by forts, trees, props & soldiers)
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

        // 2. Transparent 3D Structures, Boulders, Shrubs & Tree Trunks Viewport (shares World3D, Layer 2, Z = 13 below units)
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

        // 3. Transparent 3D Multi-Lobe Broadleaf & Alpine Pine Canopies Viewport (shares World3D, Layer 3, Z = 34 above units)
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

        // Environment: AgX tonemap + crisp tight SSAO + deep cool cobalt ambient skylight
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

        // Dedicated transparent-camera Environment for Structures & Canopies:
        // BGMode.ClearColor (0,0,0,0) + SsaoEnabled = false eliminates 100% of white background bleed
        // and SSAO far-plane depth-jump halos around roof & tree-canopy silhouettes!
        _overlayEnv = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.ClearColor,
            BackgroundColor = new Color(0.0f, 0.0f, 0.0f, 0.0f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.40f, 0.54f, 0.78f),
            AmbientLightEnergy = 0.28f,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapExposure = 1.0f,
            SsaoEnabled = false,
        };

        _terrainCam = MakeOrthoCam("ProxyTerrainCam", LayerTerrain);
        _terrainViewport.AddChild(_terrainCam);

        _structuresCam = MakeOrthoCam("ProxyStructuresCam", LayerStructures);
        _structuresCam.Environment = _overlayEnv;
        _structuresViewport.AddChild(_structuresCam);

        _canopyCam = MakeOrthoCam("ProxyCanopyCam", LayerTrees);
        _canopyCam.Environment = _overlayEnv;
        _canopyViewport.AddChild(_canopyCam);

        // Key Sun / Moon Light (Layers across all 3 camera cull masks so Structures & Trees receive sunlight!)
        _sunLight = new DirectionalLight3D
        {
            Name = "ProxySunLight",
            Layers = LayerTerrain | LayerStructures | LayerTrees,
            LightColor = new Color(1.0f, 0.91f, 0.74f),
            LightEnergy = 2.05f,
            LightCullMask = 0xFFFFFFFFu,
            ShadowEnabled = true,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Orthogonal,
            DirectionalShadowMaxDistance = 250.0f,
            ShadowBias = 0.028f,
            ShadowNormalBias = 0.42f,
            ShadowBlur = 1.25f,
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

        // True 3D sculpted low-poly faceted rock outcrops (world-locked jittered hex triangulation on LayerTerrain)
        _rockOutcropArrayMesh = new ArrayMesh();
        _rockOutcropMesh = new MeshInstance3D
        {
            Name = "RockOutcropReliefProxy",
            Mesh = _rockOutcropArrayMesh,
            MaterialOverride = _rockOutcropMat,
            Layers = LayerTerrain,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
            Visible = false,
        };
        _terrainViewport.AddChild(_rockOutcropMesh);

        _fortressRoot = new Node3D { Name = "FortressProxies" };
        _terrainViewport.AddChild(_fortressRoot);

        _villageRoot = new Node3D { Name = "VillageProxies" };
        _terrainViewport.AddChild(_villageRoot);

        _roadsideRoot = new Node3D { Name = "RoadsideProxies" };
        _terrainViewport.AddChild(_roadsideRoot);

        // Detail 3A: Multi-lobe organic faceted broadleaf tree crowns (Layer 3 + ShadowsOnly twin on Layer 1|2)
        var broadleafMesh = BuildBroadleafCrownMesh(_canopyMat);
        (_treeBatch, _treeShadowBatch) = CreateShadowPairedBatch(
            "TreeCanopyProxies", "TreeCanopyShadowCasters",
            broadleafMesh, MaxTreeProxies, useColors: true,
            visualLayers: LayerTrees, shadowLayers: LayerTerrain | LayerStructures);

        // Detail 3B: Tiered conical mountain pine/conifer trees (Layer 3 + ShadowsOnly twin on Layer 1|2)
        var pineMesh = BuildPineCrownMesh(_pineCanopyMat);
        (_pineBatch, _pineShadowBatch) = CreateShadowPairedBatch(
            "PineCanopyProxies", "PineCanopyShadowCasters",
            pineMesh, MaxPineProxies, useColors: true,
            visualLayers: LayerTrees, shadowLayers: LayerTerrain | LayerStructures);

        // Detail 3C: Dark timber trunks peeking under crowns (Layer 2 below units + ShadowsOnly twin on Layer 1)
        var trunkMesh = new CylinderMesh
        {
            TopRadius = 0.13f,
            BottomRadius = 0.22f,
            Height = 1.0f,
            RadialSegments = 6,
            Material = _trunkMat,
        };
        (_trunkBatch, _trunkShadowBatch) = CreateShadowPairedBatch(
            "TreeTrunkProxies", "TreeTrunkShadowCasters",
            trunkMesh, MaxTreeProxies, useColors: false,
            visualLayers: LayerStructures, shadowLayers: LayerTerrain);

        // Detail 1A: Faceted sandstone boulders / talus chunks along cliff bases (Layer 2 + ShadowsOnly on Layer 1)
        var boulderMesh = BuildBoulderMesh(_boulderMat);
        (_boulderBatch, _boulderShadowBatch) = CreateShadowPairedBatch(
            "BoulderProxies", "BoulderShadowCasters",
            boulderMesh, MaxBoulderProxies, useColors: true,
            visualLayers: LayerStructures, shadowLayers: LayerTerrain);

        // Detail 1B: Low faceted olive grass tufts / meadow shrubs (Layer 2 + ShadowsOnly on Layer 1)
        var shrubMesh = BuildShrubMesh(_shrubMat);
        (_shrubBatch, _shrubShadowBatch) = CreateShadowPairedBatch(
            "ShrubProxies", "ShrubShadowCasters",
            shrubMesh, MaxShrubProxies, useColors: true,
            visualLayers: LayerStructures, shadowLayers: LayerTerrain);

        // Shape-matched ShadowsOnly unit proxies (1:1 silhouette & world scale with 2D unit counters!):
        //   0 = Infantry (0.86m circle cylinder), 1 = Archer (sharp forward triangle prism),
        //   2 = Cavalry/General (1.45x0.69m stadium lozenge), 3 = Spearman (0.74m square box).
        Mesh[] unitMeshes =
        {
            new CylinderMesh { TopRadius = 0.43f, BottomRadius = 0.43f, Height = 0.78f, RadialSegments = 10, Material = _matteWhiteMat },
            BuildArcherShadowMesh(_matteWhiteMat, 0.78f),
            BuildCavalryShadowMesh(_matteWhiteMat, 1.06f),
            new BoxMesh { Size = new Vector3(0.74f, 0.78f, 0.74f), Material = _matteWhiteMat },
        };
        int[] unitCaps = { MaxSoldierProxies, MaxSoldierProxies, MaxSoldierProxies / 2, MaxSoldierProxies };
        string[] unitNames = { "SoldierShadow_Infantry", "SoldierShadow_Archer", "SoldierShadow_Cavalry", "SoldierShadow_Spearman" };
        for (int u = 0; u < 4; u++)
        {
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                Mesh = unitMeshes[u],
                InstanceCount = unitCaps[u],
                VisibleInstanceCount = 0,
            };
            var batch = new MultiMeshInstance3D
            {
                Name = unitNames[u],
                Multimesh = mm,
                Layers = LayerTerrain | LayerStructures,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
            };
            _terrainViewport.AddChild(batch);
            _soldierBatches[u] = batch;
        }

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
            Centered = true,
            TextureFilter = TextureFilterEnum.Linear,
            Material = _compositeMat,
            Visible = Enabled,
        };
        AddChild(_compositeSprite);

        // 2D Composite Layer 2 (Z = 13): 3D masonry fortresses, villages, roadsides, boulders & shrubs (below units)
        // PremultAlpha matches TransparentBg + ClearColor + MSAA/Linear output -> zero white or dark edge fringe!
        _structuresSprite = new Sprite2D
        {
            Name = "DioramaStructuresSprite",
            ZIndex = RenderConstants.ZStructure + 3, // 13: units on walls (Z=30) stand cleanly on top!
            Centered = true,
            TextureFilter = TextureFilterEnum.Linear,
            Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha },
            Visible = Enabled,
        };
        AddChild(_structuresSprite);

        // 2D Composite Layer 3 (Z = 34): 3D multi-lobe broadleaf & pine canopies (above units(30), with FoW & hover reveal!)
        _canopyOverlayMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/diorama_overlay_fow.gdshader"),
        };
        _canopyOverlayMat.SetShaderParameter("fog_paper", ResourceLoader.Load<Texture2D>("res://assets/terrain/parchment_wash_tex.png"));
        _canopySprite = new Sprite2D
        {
            Name = "DioramaCanopySprite",
            ZIndex = RenderConstants.ZTreeCanopy, // 34
            Centered = true,
            TextureFilter = TextureFilterEnum.Linear,
            Material = _canopyOverlayMat,
            Visible = Enabled,
        };
        AddChild(_canopySprite);
    }

    private (MultiMeshInstance3D Visual, MultiMeshInstance3D Shadow) CreateShadowPairedBatch(
        string visualName, string shadowName, Mesh mesh, int capacity, bool useColors, uint visualLayers, uint shadowLayers)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = useColors,
            Mesh = mesh,
            InstanceCount = capacity,
            VisibleInstanceCount = 0,
        };
        var visual = new MultiMeshInstance3D
        {
            Name = visualName,
            Multimesh = mm,
            Layers = visualLayers,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        _terrainViewport.AddChild(visual);

        var shadow = new MultiMeshInstance3D
        {
            Name = shadowName,
            Multimesh = mm,
            Layers = shadowLayers,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
        };
        _terrainViewport.AddChild(shadow);
        return (visual, shadow);
    }

    private static StandardMaterial3D MakeMatte(Color albedo, float roughness) => new()
    {
        AlbedoColor = albedo,
        Roughness = roughness,
        Metallic = 0.0f,
        SpecularMode = BaseMaterial3D.SpecularModeEnum.Disabled,
    };

    private static ShaderMaterial MakeStoneShaderMat(
        Shader shader, Color baseCol, Color mortarCol, float brickScale, float mortarStr, float mossStr, bool isBoulder)
    {
        var mat = new ShaderMaterial { Shader = shader };
        mat.SetShaderParameter("base_color", new Vector3(baseCol.R, baseCol.G, baseCol.B));
        mat.SetShaderParameter("mortar_color", new Vector3(mortarCol.R, mortarCol.G, mortarCol.B));
        mat.SetShaderParameter("brick_scale", brickScale);
        mat.SetShaderParameter("mortar_strength", mortarStr);
        mat.SetShaderParameter("moss_strength", mossStr);
        mat.SetShaderParameter("facet_strength", isBoulder ? 0.92f : 0.30f);
        mat.SetShaderParameter("is_boulder", isBoulder ? 1.0f : 0.0f);
        return mat;
    }

    private static ShaderMaterial MakeRoofShaderMat(
        Shader shader, Color baseCol, Color ridgeCol, Color darkCol, float freqX, float freqSlope)
    {
        var mat = new ShaderMaterial { Shader = shader };
        mat.SetShaderParameter("base_color", new Vector3(baseCol.R, baseCol.G, baseCol.B));
        mat.SetShaderParameter("ridge_color", new Vector3(ridgeCol.R, ridgeCol.G, ridgeCol.B));
        mat.SetShaderParameter("dark_tile_color", new Vector3(darkCol.R, darkCol.G, darkCol.B));
        mat.SetShaderParameter("tile_freq_x", freqX);
        mat.SetShaderParameter("tile_freq_slope", freqSlope);
        return mat;
    }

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

    public void SyncAtmosphere(WorldClock.VisualState st, WorldClock.Weather weather, float timeOfDay = 0.45f)
    {
        if (_sunLight == null || _bounceLight == null || _envResource == null || _compositeMat == null) return;

        float night = st.NightFactor;
        var ld = st.LightDir;

        // True solar elevation arc: high midday sun (~68-75° -> short, tight overhead daytime shadows!),
        // dipping dramatically to ~20-28° at Dawn/Dusk (5x-7x longer golden shadows!), and ~48° moonlight.
        float t = Mathf.PosMod(timeOfDay, 1.0f);
        float dayU = Math.Clamp((t - 0.22f) / 0.56f, 0.0f, 1.0f);
        // Clamp Sin >= 0: in float32, MathF.Sin(MathF.PI) == -8.74e-8f, and Pow(neg, 1.15f) == NaN!
        float sunArc = MathF.Max(0.0f, MathF.Sin(dayU * MathF.PI));
        float dayElevDeg = Mathf.Lerp(15.0f, 75.0f, MathF.Pow(sunArc, 1.15f));
        float elevDeg = Mathf.Lerp(dayElevDeg, 48.0f, night);
        float elevRad = elevDeg * (MathF.PI / 180.0f);

        var horiz = new Vector2(ld.X, ld.Y);
        if (horiz.LengthSquared() < 1e-4f) horiz = new Vector2(-0.55f, -0.83f);
        horiz = horiz.Normalized();
        float cosE = MathF.Cos(elevRad);
        float sinE = MathF.Sin(elevRad);
        var toLight = new Vector3(horiz.X * cosE, sinE, horiz.Y * cosE).Normalized();

        // Bounce fill: strictly horizontal opposite of sun at 24° elevation (sin(24°) ≈ 0.407)
        var toBounce = new Vector3(-horiz.X * 0.9135f, 0.4067f, -horiz.Y * 0.9135f).Normalized();

        // Quantize directional light rotation (~0.7° step) so shadow-map texels stay rock-solid
        // instead of crawling every simulation tick during normal 1x play!
        if (_lastSunDir == Vector3.Zero || toLight.AngleTo(_lastSunDir) >= 0.012f)
        {
            _lastSunDir = toLight;
            _sunLight.LookAtFromPosition(toLight * 120.0f, Vector3.Zero, Vector3.Up);
            _bounceLight.LookAtFromPosition(toBounce * 120.0f, Vector3.Zero, Vector3.Up);
        }

        float weatherSoften = weather switch
        {
            WorldClock.Weather.Rain => 0.62f,
            WorldClock.Weather.Fog => 0.82f,
            _ => 0.0f,
        };

        // 1. Warm sunlight (day) -> golden sunset (low sun < 42°) -> cool silver moonlight (night)
        float lowSun = 1.0f - SmoothStep(22.0f, 44.0f, dayElevDeg);
        var daySunCol = new Color(1.0f, 0.92f, 0.77f).Lerp(new Color(1.0f, 0.72f, 0.44f), lowSun * 0.85f);
        var moonCol = new Color(0.64f, 0.78f, 1.0f);
        var sunCol = daySunCol.Lerp(moonCol, night);
        // Slightly lower energy when sun is near zenith so AgX highlights stay rich and sculptural
        float zenithComp = Mathf.Lerp(1.08f, 0.94f, SmoothStep(28.0f, 58.0f, dayElevDeg));
        float sunEnergy = Mathf.Lerp(2.05f * zenithComp, 0.76f, night) * Mathf.Lerp(1.0f, 0.34f, weatherSoften);

        _sunLight.LightColor = sunCol;
        _sunLight.LightEnergy = sunEnergy;
        _sunLight.ShadowBlur = Mathf.Lerp(1.25f, 2.45f, weatherSoften);
        _sunLight.ShadowOpacity = Mathf.Lerp(0.95f, 0.54f, weatherSoften) * Mathf.Lerp(1.0f, 0.78f, night);

        // 2. Shadowless warm ochre bounce light for sculpted leeward rock facets
        var bounceCol = new Color(0.96f, 0.70f, 0.42f);
        float bounceEnergy = 0.20f * (1.0f - night) * (1.0f - 0.50f * weatherSoften);
        _bounceLight.LightColor = bounceCol;
        _bounceLight.LightEnergy = bounceEnergy;

        // 3. Deep cool cobalt ambient skylight (synced to both terrain and transparent overlay environments)
        var dayAmb = new Color(0.40f, 0.54f, 0.78f);
        var nightAmb = new Color(0.20f, 0.30f, 0.50f);
        var ambCol = dayAmb.Lerp(nightAmb, night);
        float ambEnergy = Mathf.Lerp(0.28f, 0.52f, weatherSoften) * Mathf.Lerp(1.0f, 0.70f, night);
        _envResource.AmbientLightColor = ambCol;
        _envResource.AmbientLightEnergy = ambEnergy;
        if (_overlayEnv != null)
        {
            _overlayEnv.AmbientLightColor = ambCol;
            _overlayEnv.AmbientLightEnergy = ambEnergy;
        }

        // 4. Calibrate neutral_rgb under AgX tonemapping so flat sunlit meadow maps cleanly to ~1.0
        const float flatAlbedo = 0.88f;
        float sunNdotL = MathF.Max(0.22f, _lastSunDir.Y);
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

        // Seasonal foliage tint across broadleaf, pine & meadow shrub shaders
        var sTint = new Vector3(st.TreeTint.R, st.TreeTint.G, st.TreeTint.B);
        foreach (var mat in new[] { _canopyMat, _pineCanopyMat, _shrubMat })
        {
            if (mat == null) continue;
            mat.SetShaderParameter("season_tint", sTint);
            mat.SetShaderParameter("season_autumn", st.Autumn);
            mat.SetShaderParameter("season_snow", st.TreeSnow);
        }
    }

    public void Sync(
        BattleWorld world,
        TerrainLayer terrainLayer,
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

        // Drive gentle wind sway from simulation clock (automatically freezes when paused!)
        _canopyMat?.SetShaderParameter("wind_time", clockSec);
        _pineCanopyMat?.SetShaderParameter("wind_time", clockSec);
        _shrubMat?.SetShaderParameter("wind_time", clockSec);

        SyncTerrainMesh(world, terrainLayer, cameraCenterM, viewHalfSizeM);
        SyncFortresses(world);
        SyncVillages(world);
        SyncRoadsides(world, terrainLayer);
        SyncTrees(world, forestCanopy);
        SyncSoldiers(world, cameraCenterM, viewHalfSizeM);
        SyncFireLights(world, cameraCenterM, viewHalfSizeM, clockSec);
        AlignCameras();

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

        // Pad SubViewport by +2px so snapping the 3D camera to exact world-texel increments never exposes
        // a sub-pixel gap at viewport borders, eliminating shadow & MSAA crawl during camera panning!
        float scale = Math.Clamp(ProxyResolutionScale, 0.5f, 1.0f);
        int subW = Math.Max(128, (int)MathF.Round(frame.X * scale) + 2);
        int subH = Math.Max(72, (int)MathF.Round(frame.Y * scale) + 2);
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

        float pixM = 1.0f / (zoom * Pxm * scale);
        float camSize = subH * pixM;
        var snappedCenterM = new Vector2(
            MathF.Round(centerM.X / pixM) * pixM,
            MathF.Round(centerM.Y / pixM) * pixM);

        var camPos = new Vector3(snappedCenterM.X, _terrainMaxY + 140.0f, snappedCenterM.Y);
        float camFar = _terrainMaxY + 260.0f;
        foreach (var cam in new[] { _terrainCam, _structuresCam, _canopyCam })
        {
            if (cam == null) continue;
            cam.Size = camSize;
            cam.Position = camPos;
            cam.Far = camFar;
        }

        // Zoom-adaptive tight SSAO radius so wall roots, rock ledges & tree crevices stay crisp at every zoom level
        if (_envResource != null)
            _envResource.SsaoRadius = Math.Clamp(visHeightM * 0.017f, 0.95f, 2.25f);

        // Quantize DirectionalShadowMaxDistance into 3 hysteresis tiers so zooming never shimmers shadow texels!
        if (_sunLight != null)
        {
            float span = MathF.Max(visWidthM, visHeightM);
            if (_shadowDistTier == 0 && span > 106.0f) _shadowDistTier = 1;
            else if (_shadowDistTier == 1 && span < 84.0f) _shadowDistTier = 0;
            else if (_shadowDistTier == 1 && span > 188.0f) _shadowDistTier = 2;
            else if (_shadowDistTier == 2 && span < 164.0f) _shadowDistTier = 1;
            _sunLight.DirectionalShadowMaxDistance = _shadowDistTier switch
            {
                0 => 150.0f,
                1 => 250.0f,
                _ => 390.0f,
            };
        }

        // Exact isotropic transform anchored at snappedCenterM -> 0.000px drift against 2D units/roads/rivers!
        float spriteScale = pixM * Pxm;
        var xform = new Transform2D(0.0f, new Vector2(spriteScale, spriteScale), 0.0f, snappedCenterM * Pxm);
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

    private void SyncTerrainMesh(BattleWorld world, TerrainLayer terrainLayer, Vector2 centerM, Vector2 halfSizeM)
    {
        var terrain = world.Terrain;
        if (terrain == null) return;

        float neededHalf = MathF.Max(halfSizeM.X, halfSizeM.Y) + TerrainMarginM;
        bool terrainChanged = terrain != _lastTerrainRef || world.LandformVersion != _lastLandformVer
            || world.StructureVersion != _lastStructureVer || (terrainLayer != null && terrainLayer.RoadsChanged);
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
            if (_rockOutcropMesh != null) _rockOutcropMesh.Visible = false;
            _boulderBatch.Multimesh.VisibleInstanceCount = 0;
            _shrubBatch.Multimesh.VisibleInstanceCount = 0;
            ActiveBoulderProxies = 0;
            ActiveShrubProxies = 0;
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

        // Pass 3: Adaptive diagonal flip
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

        // Build world-locked jittered-hex true 3D sculpted faceted rock outcrops emerging cleanly from smooth grass!
        SyncRockOutcropMesh(terrain, terrainLayer, centerM, neededHalf);

        // Detail 1: Scatter deterministic cliff-foot sandstone boulders & meadow shrubs in the same window!
        SyncMicroProps(terrain, terrainLayer, centerM, MathF.Min(neededHalf, 155.0f));
    }

    private float EvalRockMaskAt(TerrainField terrain, TerrainLayer terrainLayer, Vector2 p, float h, float slope)
    {
        float edgeWarp = MathF.Sin(p.X * 0.075f + p.Y * 0.045f) * 0.06f + MathF.Cos(p.X * 0.042f - p.Y * 0.088f) * 0.05f;
        float slopeRock = SmoothStep(0.17f, 0.40f, slope + edgeWarp) * SmoothStep(4.2f, 8.2f, h);
        float peakRock = SmoothStep(12.0f, 17.5f, h + edgeWarp * 14.0f) * 0.92f;
        float rockMask = MathF.Max(slopeRock, peakRock);
        if (rockMask <= 0.001f) return 0.0f;
        if (terrain.GetWaterDepth(p) > 0.01f || terrain.GetRiverGeometry(p).X < 2.2f) return 0.0f;
        if (terrainLayer != null && terrainLayer.IsOnLoadedRoad(p, 2.2f)) return 0.0f;

        for (int fi = 0; fi < _fortFlatBounds.Count; fi++)
        {
            var b = _fortFlatBounds[fi];
            float dx = MathF.Max(MathF.Max(b.Position.X - p.X, 0.0f), p.X - b.End.X);
            float dy = MathF.Max(MathF.Max(b.Position.Y - p.Y, 0.0f), p.Y - b.End.Y);
            float d = MathF.Sqrt(dx * dx + dy * dy);
            if (d < 10.0f) rockMask *= SmoothStep(1.8f, 10.0f, d);
        }
        for (int vi2 = 0; vi2 < _villageCenters.Count; vi2++)
        {
            float d = p.DistanceTo(_villageCenters[vi2]);
            if (d < 24.0f) rockMask *= SmoothStep(12.0f, 24.0f, d);
        }
        return rockMask;
    }

    private void SyncRockOutcropMesh(TerrainField terrain, TerrainLayer terrainLayer, Vector2 centerM, float neededHalf)
    {
        if (_rockOutcropMesh == null) return;

        // World-locked equilateral hexagonal lattice (~5.2m bold rock slabs -> zero 0°/90° square grid sawteeth!)
        const float stepX = 5.2f;
        const float stepZ = 5.2f * 0.8660254f; // ~4.503m
        int baseGx = (int)MathF.Floor((centerM.X - neededHalf) / stepX) - 1;
        int baseGz = (int)MathF.Floor((centerM.Y - neededHalf) / stepZ) - 1;
        int cols = Math.Clamp((int)MathF.Ceiling((neededHalf * 2.0f) / stepX) + 3, 6, 78);
        int rows = Math.Clamp((int)MathF.Ceiling((neededHalf * 2.0f) / stepZ) + 3, 6, 88);
        int total = cols * rows;

        if (_hexBufCols != cols || _hexBufRows != rows)
        {
            _hexBufCols = cols;
            _hexBufRows = rows;
            _hexVerts = new Vector3[total];
            _hexRawH = new float[total];
            _hexRock = new float[total];
            _hexCurv = new float[total];
            _hexAo = new float[total];
        }

        // Pass 1: Sample world-locked jittered hex vertices & sculpted terraced cliff heights
        bool anyRock = false;
        int idx = 0;
        for (int rz = 0; rz < rows; rz++)
        {
            int gz = baseGz + rz;
            float rowShift = (gz & 1) != 0 ? 0.5f * stepX : 0.0f;
            float baseZ = gz * stepZ;
            for (int cx = 0; cx < cols; cx++)
            {
                int gx = baseGx + cx;
                float jx = (Hash2D(gx, gz, 211) - 0.5f) * (stepX * 0.62f);
                float jz = (Hash2D(gx, gz, 223) - 0.5f) * (stepZ * 0.62f);
                float wx = gx * stepX + rowShift + jx;
                float wz = baseZ + jz;

                var p = new Vector2(wx, wz);
                float h = terrain.GetHeight(p);
                var g = terrain.GetGradient(p);
                float slope = g.Length();
                float rm = EvalRockMaskAt(terrain, terrainLayer, p, h, slope);
                if (rm > 0.14f) anyRock = true;

                // Stepped geological strata with bold coherent polygonal benches & chiseled cliff risers!
                float visualY;
                if (rm > 0.06f)
                {
                    float warp = MathF.Sin(wx * 0.042f + wz * 0.026f) * 1.05f + MathF.Cos(wx * 0.022f - wz * 0.052f) * 0.78f;
                    float tilt = wx * 0.032f - wz * 0.018f;
                    const float strataStep = 3.10f;
                    float phase = (h + tilt + warp) / strataStep;
                    float floorP = MathF.Floor(phase);
                    float fracP = phase - floorP;
                    // Sharp geological bench + steep chiseled riser (coherent stepped ledges like concept art!)
                    float stair = SmoothStep(0.32f, 0.74f, fracP);
                    stair = stair * stair * (3.0f - 2.0f * stair);
                    float hTerraced = (floorP + stair) * strataStep - tilt - warp;

                    float cliffness = SmoothStep(0.16f, 0.42f, slope);
                    float maxDelta = Mathf.Lerp(0.55f, 1.48f, cliffness);
                    float terraceDelta = Math.Clamp(hTerraced - h, -maxDelta, maxDelta);
                    // Restrained crystalline facet shift so benches read as broad rock slabs, not spiky crumpled paper
                    float crystalJitter = (Hash2D(gx, gz, 239) - 0.50f) * Mathf.Lerp(0.14f, 0.34f, cliffness);
                    float proudLift = Mathf.Lerp(0.24f, 0.56f, cliffness);

                    float emerge = SmoothStep(0.12f, 0.34f, rm);
                    visualY = Mathf.Lerp(h - 1.65f, h + proudLift + terraceDelta + crystalJitter, emerge);
                    if (visualY > _terrainMaxY) _terrainMaxY = visualY;
                }
                else
                {
                    visualY = h - 1.65f;
                }

                _hexVerts[idx] = new Vector3(wx, visualY, wz);
                _hexRawH[idx] = h;
                _hexRock[idx] = rm;
                idx++;
            }
        }

        if (!anyRock)
        {
            _rockOutcropMesh.Visible = false;
            return;
        }

        // Pass 2: Compute discrete hex-neighborhood ridge curvature & cavity AO
        for (int rz = 0; rz < rows; rz++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int i = rz * cols + cx;
                float hc = _hexVerts[i].Y;
                float hL = _hexVerts[rz * cols + Math.Max(0, cx - 1)].Y;
                float hR = _hexVerts[rz * cols + Math.Min(cols - 1, cx + 1)].Y;
                float hU = _hexVerts[Math.Max(0, rz - 1) * cols + cx].Y;
                float hD = _hexVerts[Math.Min(rows - 1, rz + 1) * cols + cx].Y;
                float lap = hc - 0.25f * (hL + hR + hU + hD);
                _hexCurv[i] = Math.Clamp(0.5f + lap * 0.24f, 0.0f, 1.0f);
                _hexAo[i] = Math.Clamp(0.96f + lap * 0.14f, 0.72f, 1.06f);
            }
        }

        // Pass 3: Emit flat-shaded irregular equilateral triangles ONLY where rocky outcrop exists
        _rockTriVerts.Clear();
        _rockTriNorms.Clear();
        _rockTriCols.Clear();

        void EmitFacet(int i0, int i1, int i2, int gx, int gz, int subTri)
        {
            float r0 = _hexRock[i0], r1 = _hexRock[i1], r2 = _hexRock[i2];
            if (r0 <= 0.14f && r1 <= 0.14f && r2 <= 0.14f) return;

            var a = _hexVerts[i0];
            var b = _hexVerts[i1];
            var c = _hexVerts[i2];
            // Godot front-face CW normal
            var n = (c - a).Cross(b - a);
            if (n.LengthSquared() < 1e-8f) return;
            if (n.Y < 0.0f)
            {
                (b, c) = (c, b);
                (i1, i2) = (i2, i1);
                n = -n;
            }
            n = n.Normalized();

            float fVar = Hash2D(gx * 2 + subTri, gz, 257);
            var col0 = new Color(fVar, _hexCurv[i0], _hexAo[i0], 1.0f);
            var col1 = new Color(fVar, _hexCurv[i1], _hexAo[i1], 1.0f);
            var col2 = new Color(fVar, _hexCurv[i2], _hexAo[i2], 1.0f);

            _rockTriVerts.Add(a); _rockTriVerts.Add(b); _rockTriVerts.Add(c);
            _rockTriNorms.Add(n); _rockTriNorms.Add(n); _rockTriNorms.Add(n);
            _rockTriCols.Add(col0); _rockTriCols.Add(col1); _rockTriCols.Add(col2);
        }

        for (int rz = 0; rz < rows - 1; rz++)
        {
            int gz = baseGz + rz;
            bool odd = (gz & 1) != 0;
            int row0 = rz * cols;
            int row1 = (rz + 1) * cols;
            for (int cx = 0; cx < cols - 1; cx++)
            {
                int gx = baseGx + cx;
                int i00 = row0 + cx;
                int i10 = i00 + 1;
                int i01 = row1 + cx;
                int i11 = i01 + 1;

                if (!odd)
                {
                    EmitFacet(i00, i10, i01, gx, gz, 0);
                    EmitFacet(i10, i11, i01, gx, gz, 1);
                }
                else
                {
                    EmitFacet(i00, i11, i01, gx, gz, 0);
                    EmitFacet(i00, i10, i11, gx, gz, 1);
                }
            }
        }

        if (_rockTriVerts.Count == 0)
        {
            _rockOutcropMesh.Visible = false;
            return;
        }

        var rArrays = new Godot.Collections.Array();
        rArrays.Resize((int)Mesh.ArrayType.Max);
        rArrays[(int)Mesh.ArrayType.Vertex] = _rockTriVerts.ToArray();
        rArrays[(int)Mesh.ArrayType.Normal] = _rockTriNorms.ToArray();
        rArrays[(int)Mesh.ArrayType.Color] = _rockTriCols.ToArray();

        _rockOutcropArrayMesh.ClearSurfaces();
        _rockOutcropArrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, rArrays);
        _rockOutcropMesh.Mesh = _rockOutcropArrayMesh;
        _rockOutcropMesh.Visible = true;
    }

    private bool IsBlockedForMicroProp(TerrainField terrain, TerrainLayer terrainLayer, Vector2 p, float roadClearance)
    {
        if (terrain.GetWaterDepth(p) > 0.01f || terrain.GetRiverGeometry(p).X < 2.2f) return true;
        if (terrainLayer != null && terrainLayer.IsOnLoadedRoad(p, roadClearance)) return true;
        for (int fi = 0; fi < _fortFlatBounds.Count; fi++)
            if (_fortFlatBounds[fi].Grow(2.5f).HasPoint(p)) return true;
        for (int vi = 0; vi < _villageCenters.Count; vi++)
            if (p.DistanceSquaredTo(_villageCenters[vi]) < 15.0f * 15.0f) return true;
        return false;
    }

    private void SyncMicroProps(TerrainField terrain, TerrainLayer terrainLayer, Vector2 centerM, float halfSpanM)
    {
        var bMm = _boulderBatch.Multimesh;
        var sMm = _shrubBatch.Multimesh;
        int bCount = 0;
        int sCount = 0;

        // 1. Cliff-foot talus & rocky slope boulders (world-locked 6.5m deterministic lattice)
        const float bCell = 6.5f;
        int bx0 = (int)MathF.Floor((centerM.X - halfSpanM) / bCell);
        int bx1 = (int)MathF.Ceiling((centerM.X + halfSpanM) / bCell);
        int bz0 = (int)MathF.Floor((centerM.Y - halfSpanM) / bCell);
        int bz1 = (int)MathF.Ceiling((centerM.Y + halfSpanM) / bCell);

        for (int gz = bz0; gz <= bz1 && bCount < MaxBoulderProxies; gz++)
        {
            for (int gx = bx0; gx <= bx1 && bCount < MaxBoulderProxies; gx++)
            {
                float chance = Hash2D(gx, gz, 71);
                if (chance > 0.42f) continue;

                float jx = (Hash2D(gx, gz, 13) - 0.5f) * (bCell * 0.78f);
                float jz = (Hash2D(gx, gz, 29) - 0.5f) * (bCell * 0.78f);
                var p = new Vector2((gx + 0.5f) * bCell + jx, (gz + 0.5f) * bCell + jz);

                var g = terrain.GetGradient(p);
                float slope = g.Length();
                float h = terrain.GetHeight(p);

                // Concentrate boulders naturally along rocky cliff bases & scree aprons (not flat hilltops)
                bool cliffSkirt = (slope >= 0.19f && slope <= 0.48f && h >= 3.2f && h <= 14.5f)
                    || (slope >= 0.14f && slope < 0.19f && h >= 4.2f && h <= 10.5f && chance < 0.16f);
                if (!cliffSkirt) continue;
                if (IsBlockedForMicroProp(terrain, terrainLayer, p, 2.2f)) continue;

                float rScale = Mathf.Lerp(0.40f, 1.12f, MathF.Pow(Hash2D(gx, gz, 43), 1.55f));
                float sx = rScale * Mathf.Lerp(0.85f, 1.35f, Hash2D(gx, gz, 53));
                float sz = rScale * Mathf.Lerp(0.82f, 1.28f, Hash2D(gx, gz, 61));
                float sy = rScale * Mathf.Lerp(0.40f, 0.72f, Hash2D(gx, gz, 67));
                float yaw = Hash2D(gx, gz, 79) * MathF.Tau;
                float tiltX = (Hash2D(gx, gz, 83) - 0.5f) * 0.26f;
                float tiltZ = (Hash2D(gx, gz, 89) - 0.5f) * 0.26f;

                var basis = new Basis(Vector3.Up, yaw)
                    * new Basis(Vector3.Right, tiltX)
                    * new Basis(Vector3.Forward, tiltZ)
                    * Basis.FromScale(new Vector3(sx, sy, sz));
                // Embed slightly into ground so boulders sit firmly on angled slopes
                bMm.SetInstanceTransform(bCount, new Transform3D(basis, new Vector3(p.X, h + sy * 0.20f, p.Y)));

                float tint = Mathf.Lerp(0.82f, 1.06f, Hash2D(gx, gz, 97));
                bMm.SetInstanceColor(bCount, new Color(tint, tint * 0.96f, tint * 0.90f, 1.0f));
                bCount++;
            }
        }

        // 2. Meadow grass tufts & low foothill shrubs (organic clustered pockets on a 9.5m lattice)
        const float sCell = 9.5f;
        int sx0 = (int)MathF.Floor((centerM.X - halfSpanM) / sCell);
        int sx1 = (int)MathF.Ceiling((centerM.X + halfSpanM) / sCell);
        int sz0 = (int)MathF.Floor((centerM.Y - halfSpanM) / sCell);
        int sz1 = (int)MathF.Ceiling((centerM.Y + halfSpanM) / sCell);

        for (int gz = sz0; gz <= sz1 && sCount < MaxShrubProxies; gz++)
        {
            for (int gx = sx0; gx <= sx1 && sCount < MaxShrubProxies; gx++)
            {
                float chance = Hash2D(gx, gz, 113);
                if (chance > 0.22f) continue;

                float jx = (Hash2D(gx, gz, 127) - 0.5f) * (sCell * 0.78f);
                float jz = (Hash2D(gx, gz, 131) - 0.5f) * (sCell * 0.78f);
                var baseP = new Vector2((gx + 0.5f) * sCell + jx, (gz + 0.5f) * sCell + jz);

                int clusterN = Hash2D(gx, gz, 163) < 0.45f ? 2 : 1;
                for (int k = 0; k < clusterN && sCount < MaxShrubProxies; k++)
                {
                    var p = k == 0
                        ? baseP
                        : baseP + new Vector2(Hash2D(gx, gz, 173) - 0.5f, Hash2D(gx, gz, 179) - 0.5f) * 2.2f;
                    float h = terrain.GetHeight(p);
                    float slope = terrain.GetGradient(p).Length();
                    if (h < 0.45f || h > 10.5f || slope > 0.21f) continue;
                    if (IsBlockedForMicroProp(terrain, terrainLayer, p, 2.0f)) continue;

                    float rad = Mathf.Lerp(0.36f, 0.76f, Hash2D(gx + k * 7, gz, 137)) * (k == 0 ? 1.0f : 0.72f);
                    float tall = rad * Mathf.Lerp(0.52f, 0.76f, Hash2D(gx + k * 7, gz, 139));
                    float yaw = Hash2D(gx + k * 7, gz, 149) * MathF.Tau;
                    var basis = new Basis(Vector3.Up, yaw) * Basis.FromScale(new Vector3(rad, tall, rad));
                    sMm.SetInstanceTransform(sCount, new Transform3D(basis, new Vector3(p.X, h + tall * 0.30f, p.Y)));

                    float tone = Hash2D(gx + k * 7, gz, 151);
                    var col = ShrubPalette[(int)(tone * ShrubPalette.Length) % ShrubPalette.Length];
                    float v = 0.80f + 0.20f * Hash2D(gx + k * 7, gz, 157);
                    sMm.SetInstanceColor(sCount, new Color(col.R * v, col.G * v, col.B * v, tone));
                    sCount++;
                }
            }
        }

        bMm.VisibleInstanceCount = bCount;
        sMm.VisibleInstanceCount = sCount;
        ActiveBoulderProxies = bCount;
        ActiveShrubProxies = sCount;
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
                    4.6f, 1.4f, 1.8f, 4.2f, 0.0f, _stoneWallMat, _roofVillageMat, addChimney: false);
                continue;
            }

            // Stepped stone keep plinth + central command banner pole
            AddBoxProxy(_fortressRoot, new Vector3(fort.KeepPos.X, keepBaseY + 0.55f, fort.KeepPos.Y),
                new Vector3(5.8f, 1.1f, 5.8f), 0.0f, _stoneTrimMat);
            AddBoxProxy(_fortressRoot, new Vector3(fort.KeepPos.X, keepBaseY + 1.32f, fort.KeepPos.Y),
                new Vector3(3.8f, 0.52f, 3.8f), 0.0f, _stoneWallMat);

            // Courtyard diorama houses with procedural limestone masonry & terracotta tile roofs!
            if (fort.Layout != null && !fort.Layout.IsEmpty && fort.Layout.Buildings != null)
            {
                foreach (var b in fort.Layout.Buildings)
                {
                    float by = terrain != null ? terrain.GetHeight(b.Pos) : keepBaseY;
                    AddPitchedHouseProxy(_fortressRoot, new Vector3(b.Pos.X, by, b.Pos.Y),
                        b.Size.X, 2.3f, 2.1f, b.Size.Y, -b.Angle, _stoneWallMat, _roofTerracottaMat,
                        addChimney: b.Size.X >= 3.8f);
                }
            }

            // Inner stone ramps & siege ladders
            foreach (int rId in fort.RampIds)
            {
                var r = fsys.Ramps[rId];
                if (!r.Active) continue;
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
                    float gateH = h + 1.55f;
                    float wingW = MathF.Max(2.35f, seg.GateWingWidth);
                    var tangent = Vector2.FromAngle(seg.Angle);
                    var leftP = seg.Center - tangent * (seg.HalfLength + wingW * 0.5f);
                    var rightP = seg.Center + tangent * (seg.HalfLength + wingW * 0.5f);
                    float thick = seg.HalfThickness * 2.25f;

                    // Gatehouse flanking stone bastions with flat walkable flagstone tops + outer stone crenellations
                    AddBoxProxy(_fortressRoot, new Vector3(leftP.X, baseY + gateH * 0.5f, leftP.Y),
                        new Vector3(wingW, gateH, thick), -seg.Angle, _stoneWallMat);
                    AddBoxProxy(_fortressRoot, new Vector3(rightP.X, baseY + gateH * 0.5f, rightP.Y),
                        new Vector3(wingW, gateH, thick), -seg.Angle, _stoneWallMat);
                    var wingOut = seg.OutwardNormal * (thick * 0.5f - 0.32f);
                    AddBoxProxy(_fortressRoot, new Vector3(leftP.X + wingOut.X, baseY + gateH + 0.52f, leftP.Y + wingOut.Y),
                        new Vector3(wingW * 0.96f, 1.04f, 0.64f), -seg.Angle, _stoneTrimMat);
                    AddBoxProxy(_fortressRoot, new Vector3(rightP.X + wingOut.X, baseY + gateH + 0.52f, rightP.Y + wingOut.Y),
                        new Vector3(wingW * 0.96f, 1.04f, 0.64f), -seg.Angle, _stoneTrimMat);

                    // Top walkway / lintel over the gate passage + outer battlement lip
                    float lintelH = 2.0f;
                    AddBoxProxy(_fortressRoot, new Vector3(seg.Center.X, baseY + h - lintelH * 0.5f, seg.Center.Y),
                        new Vector3(seg.HalfLength * 2.0f, lintelH, seg.HalfThickness * 2.0f), -seg.Angle, _stoneTrimMat);
                    var outLip = seg.Center + seg.OutwardNormal * (seg.HalfThickness - 0.32f);
                    AddBoxProxy(_fortressRoot, new Vector3(outLip.X, baseY + h + 0.45f, outLip.Y),
                        new Vector3(seg.HalfLength * 1.95f, 0.9f, 0.62f), -seg.Angle, _stoneTrimMat);

                    if (!seg.IsGateOpen)
                    {
                        AddBoxProxy(_fortressRoot, new Vector3(seg.Center.X, baseY + (h - lintelH) * 0.5f, seg.Center.Y),
                            new Vector3(seg.HalfLength * 1.92f, MathF.Max(1.0f, h - lintelH), seg.HalfThickness * 0.85f), -seg.Angle, _timberMat);
                    }
                    else
                    {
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
                5.8f, 2.2f, 2.2f, 4.2f, 0.0f, _stoneWallMat, _roofTerracottaMat, addChimney: true);

            foreach (var h in v.Houses)
            {
                var p = v.Center + h.Offset;
                float hy = terrain != null ? terrain.GetHeight(p) : hallY;
                AddPitchedHouseProxy(_villageRoot, new Vector3(p.X, hy, p.Y),
                    h.Size.X, 1.55f, 1.55f, h.Size.Y, -h.Angle, _stoneWallMat, _roofVillageMat,
                    addChimney: h.Size.X >= 3.9f);
            }
        }
    }

    private void SyncRoadsides(BattleWorld world, TerrainLayer terrainLayer)
    {
        if (terrainLayer == null) return;
        if (terrainLayer.RoadsideLayoutVersion == _lastRoadsideVer) return;
        _lastRoadsideVer = terrainLayer.RoadsideLayoutVersion;

        foreach (Node ch in _roadsideRoot.GetChildren()) ch.QueueFree();

        var terrain = world.Terrain;
        foreach (var kv in terrainLayer.ChunkNodes)
        {
            var chunkNode = kv.Value;
            if (chunkNode.Stops == null || chunkNode.Stops.Count == 0) continue;
            var origin = chunkNode.Position / Pxm;
            var chunkRect = new Rect2(origin, Vector2.One * TerrainField.ChunkSizeM);

            foreach (var stop in chunkNode.Stops)
            {
                if (!chunkRect.HasPoint(stop.Center)) continue;
                float cy = terrain != null ? terrain.GetHeight(stop.Center) : 0.0f;
                float cosA = MathF.Cos(stop.Angle);
                float sinA = MathF.Sin(stop.Angle);
                Vector2 ToWorld(Vector2 local) => stop.Center + new Vector2(local.X * cosA - local.Y * sinA, local.X * sinA + local.Y * cosA);

                if (stop.Village)
                {
                    // 4 miniature terracotta/clay cottages clustered around a stone village well
                    (Vector2 Off, Vector2 Size, float Yaw, bool Terracotta)[] cottages =
                    {
                        (new(4.8f, -1.0f), new(6.4f, 4.1f), 1.48f, true),
                        (new(-3.9f, -4.4f), new(4.4f, 4.2f), -0.16f, false),
                        (new(0.2f, 5.1f), new(5.4f, 3.8f), 0.12f, false),
                        (new(-5.7f, 2.9f), new(3.6f, 3.4f), -0.12f, false),
                    };
                    foreach (var c in cottages)
                    {
                        var wp = ToWorld(c.Off);
                        float wy = terrain != null ? terrain.GetHeight(wp) : cy;
                        AddPitchedHouseProxy(_roadsideRoot, new Vector3(wp.X, wy, wp.Y),
                            c.Size.X, 1.55f, 1.55f, c.Size.Y, -(stop.Angle + c.Yaw),
                            _stoneWallMat, c.Terracotta ? _roofTerracottaMat : _roofVillageMat,
                            addChimney: c.Terracotta);
                    }
                    // Central circular stone well
                    var wellRim = new CylinderMesh { TopRadius = 1.05f, BottomRadius = 1.15f, Height = 0.85f, RadialSegments = 10, Material = _stoneTrimMat };
                    AddStructureMeshWithShadow(_roadsideRoot, wellRim, new Vector3(stop.Center.X, cy + 0.42f, stop.Center.Y), 0.0f);
                    var wellWater = new CylinderMesh { TopRadius = 0.68f, BottomRadius = 0.68f, Height = 0.12f, RadialSegments = 10, Material = _waterWellMat };
                    AddStructureMeshWithShadow(_roadsideRoot, wellWater, new Vector3(stop.Center.X, cy + 0.82f, stop.Center.Y), 0.0f);
                }
                else
                {
                    // Roadside waystation tavern + crimson banner post
                    var wp = ToWorld(new Vector2(1.25f, 0.0f));
                    float wy = terrain != null ? terrain.GetHeight(wp) : cy;
                    AddPitchedHouseProxy(_roadsideRoot, new Vector3(wp.X, wy, wp.Y),
                        6.0f, 1.85f, 1.75f, 5.0f, -stop.Angle, _stoneWallMat, _roofTerracottaMat, addChimney: true);

                    var postP = ToWorld(new Vector2(-3.9f, -1.6f));
                    float py = terrain != null ? terrain.GetHeight(postP) : cy;
                    var pole = new CylinderMesh { TopRadius = 0.12f, BottomRadius = 0.16f, Height = 3.2f, RadialSegments = 6, Material = _timberMat };
                    AddStructureMeshWithShadow(_roadsideRoot, pole, new Vector3(postP.X, py + 1.6f, postP.Y), 0.0f);
                    AddBoxProxy(_roadsideRoot, new Vector3(postP.X + 0.65f, py + 2.65f, postP.Y),
                        new Vector3(1.3f, 0.72f, 0.12f), -stop.Angle, _bannerMat);
                }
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
        var broadMm = _treeBatch.Multimesh;
        var pineMm = _pineBatch.Multimesh;
        var trunkMm = _trunkBatch.Multimesh;

        int broadCount = 0;
        int pineCount = 0;
        int trunkCount = 0;
        int n = Math.Min(_treeScratch.Count, MaxTreeProxies);

        for (int i = 0; i < n; i++)
        {
            var t = _treeScratch[i];
            var p2 = new Vector2(t.X, t.Y);
            float h = terrain != null ? terrain.GetHeight(p2) : 0.0f;
            float slope = terrain != null ? terrain.GetGradient(p2).Length() : 0.0f;
            float r = MathF.Max(1.0f, t.Z);
            int style = (int)t.W;
            float toneSeed = ((style >> 10) & 255) / 255.0f;
            float rotY = ((style >> 3) & 127) * (MathF.Tau / 127.0f);

            // Highland slopes & selected alpine pockets use tiered conical pine conifers; valleys use multi-lobe olive broadleafs!
            bool isPine = (h > 9.2f || slope > 0.14f || ((style & 7) == 3 && toneSeed > 0.35f)) && pineCount < MaxPineProxies;

            // Dark timber trunk anchored to ground beneath every tree
            if (trunkCount < MaxTreeProxies)
            {
                float trunkH = r * (isPine ? 1.15f : 1.05f);
                float trunkRad = Math.Clamp(r * 0.42f, 0.65f, 1.35f);
                var tBasis = Basis.FromScale(new Vector3(trunkRad, trunkH, trunkRad));
                trunkMm.SetInstanceTransform(trunkCount, new Transform3D(tBasis, new Vector3(t.X, h + trunkH * 0.45f, t.Y)));
                trunkCount++;
            }

            if (isPine)
            {
                float crownH = r * Mathf.Lerp(1.25f, 1.65f, toneSeed);
                float radXZ = r * Mathf.Lerp(0.76f, 0.92f, 1.0f - toneSeed);
                var basis = new Basis(Vector3.Up, rotY) * Basis.FromScale(new Vector3(radXZ, crownH, radXZ));
                pineMm.SetInstanceTransform(pineCount, new Transform3D(basis, new Vector3(t.X, h + r * 0.62f, t.Y)));

                var baseCol = PinePalette[(style & 7) % PinePalette.Length];
                float shadeVar = 0.88f + 0.24f * toneSeed;
                pineMm.SetInstanceColor(pineCount, new Color(baseCol.R * shadeVar, baseCol.G * shadeVar, baseCol.B * shadeVar, toneSeed));
                pineCount++;
            }
            else if (broadCount < MaxTreeProxies)
            {
                float crownH = r * Mathf.Lerp(0.78f, 1.02f, toneSeed);
                float radXZ = r * Mathf.Lerp(0.84f, 0.98f, toneSeed);
                var basis = new Basis(Vector3.Up, rotY) * Basis.FromScale(new Vector3(radXZ, crownH, radXZ));
                broadMm.SetInstanceTransform(broadCount, new Transform3D(basis, new Vector3(t.X, h + r * 0.92f, t.Y)));

                var baseCol = TreePalette[(style & 7) % TreePalette.Length];
                float shadeVar = 0.88f + 0.24f * toneSeed;
                broadMm.SetInstanceColor(broadCount, new Color(baseCol.R * shadeVar, baseCol.G * shadeVar, baseCol.B * shadeVar, toneSeed));
                broadCount++;
            }
        }

        broadMm.VisibleInstanceCount = broadCount;
        pineMm.VisibleInstanceCount = pineCount;
        trunkMm.VisibleInstanceCount = trunkCount;
        ActiveTreeProxies = broadCount;
        ActivePineProxies = pineCount;
    }

    private void SyncSoldiers(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfSizeM)
    {
        var k = world.Kernel;
        var terrain = world.Terrain;
        var forts = world.Fortresses;
        bool hasForts = forts != null && !forts.IsEmpty();
        bool fogOn = world.FogOfWarEnabled;

        var cull = new Rect2(cameraCenterM - viewHalfSizeM, viewHalfSizeM * 2.0f).Grow(18.0f);
        Span<int> counts = stackalloc int[4];
        int slots = k.SoldierSlots;

        for (int sid = 0; sid < slots; sid++)
        {
            if (k.AliveArr[sid] == 0) continue;
            ref readonly var visual = ref k.VisualAt(sid);
            if (fogOn && k.FactionArr[sid] != 0 && !visual.Clear) continue;

            float sx = k.PosXArr[sid];
            float sy = k.PosYArr[sid];
            if (sx < cull.Position.X || sx > cull.End.X || sy < cull.Position.Y || sy > cull.End.Y) continue;

            int family = visual.IsGeneral ? 2 : k.SpriteFamily(k.UnitTypeIdArr[sid]);
            if ((uint)family >= 4u) family = 0;
            var mm = _soldierBatches[family].Multimesh;
            int idx = counts[family];
            if (idx >= mm.InstanceCount) continue;

            float baseY = terrain != null ? terrain.GetHeight(new Vector2(sx, sy)) : 0.0f;
            if (hasForts)
                baseY = forts.SampleEffectiveHeightAndFlags(new Vector2(sx, sy), baseY, k.FactionArr[sid]);

            byte rank = (uint)sid < (uint)k.RankArr.Length ? k.RankArr[sid] : (byte)0;
            float rankScale = rank >= 2 ? 1.12f : (rank == 1 ? 1.06f : 1.0f);
            float scale = visual.IsGeneral ? 1.28f : rankScale;
            float facing = k.FacingArr[sid];

            // Infantry (0) & Spearman (3) use centered Cylinder/Box (lift = halfH * scale);
            // Archer (1) & Cavalry (2) extruded prisms sit with bottom at y=0 (lift = 0).
            Basis basis = family == 0
                ? Basis.FromScale(new Vector3(scale, scale, scale))
                : new Basis(Vector3.Up, -facing) * Basis.FromScale(new Vector3(scale, scale, scale));
            float lift = (family == 0 || family == 3) ? 0.39f * scale : 0.0f;

            mm.SetInstanceTransform(idx, new Transform3D(basis, new Vector3(sx, baseY + lift, sy)));
            counts[family] = idx + 1;
        }

        int total = 0;
        for (int f = 0; f < 4; f++)
        {
            _soldierBatches[f].Multimesh.VisibleInstanceCount = counts[f];
            total += counts[f];
        }
        ActiveSoldierProxies = total;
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

    // -------------------------------------------------------------------------
    // Procedural Low-Poly Diorama Mesh Builders (guaranteed outward CW winding)
    // -------------------------------------------------------------------------

    private static void AddOutwardTri(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 outwardRefCenter, bool flatNormal = false)
    {
        var n = (c - a).Cross(b - a);
        var triCenter = (a + b + c) * (1.0f / 3.0f);
        if (n.Dot(triCenter - outwardRefCenter) < 0.0f)
        {
            (b, c) = (c, b);
            n = -n;
        }
        var fn = n.LengthSquared() > 1e-10f ? n.Normalized() : Vector3.Up;
        if (flatNormal)
        {
            st.SetNormal(fn); st.AddVertex(a);
            st.SetNormal(fn); st.AddVertex(b);
            st.SetNormal(fn); st.AddVertex(c);
        }
        else
        {
            st.SetNormal((a - outwardRefCenter).Normalized()); st.AddVertex(a);
            st.SetNormal((b - outwardRefCenter).Normalized()); st.AddVertex(b);
            st.SetNormal((c - outwardRefCenter).Normalized()); st.AddVertex(c);
        }
    }

    private static void AppendUVSphereLobe(SurfaceTool st, Vector3 center, Vector3 radii, int segs, int rings, float deformAmp = 0.0f, int seed = 0)
    {
        Vector3 Pt(int r, int s)
        {
            float phi = MathF.PI * r / rings;
            float theta = MathF.Tau * s / segs;
            float sp = MathF.Sin(phi);
            var dir = new Vector3(sp * MathF.Cos(theta), MathF.Cos(phi), sp * MathF.Sin(theta));
            float j = 1.0f;
            if (deformAmp > 0.0f)
            {
                float h = Hash2D(s % segs + seed * 17, r + seed * 31, seed + 5);
                j = 1.0f + (h - 0.5f) * 2.0f * deformAmp;
            }
            return center + new Vector3(dir.X * radii.X, dir.Y * radii.Y, dir.Z * radii.Z) * j;
        }

        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segs; s++)
            {
                var p00 = Pt(r, s);
                var p10 = Pt(r, s + 1);
                var p01 = Pt(r + 1, s);
                var p11 = Pt(r + 1, s + 1);
                if (r > 0) AddOutwardTri(st, p00, p10, p11, center);
                if (r < rings - 1) AddOutwardTri(st, p00, p11, p01, center);
            }
        }
    }

    /// <summary>Extruded 2D convex polygon prism (bottom y=0, top y=height) for exact 1:1 unit shadows.</summary>
    private static ArrayMesh BuildExtrudedPolygonShadowMesh(Material mat, Vector2[] pts, float height)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(mat);

        int n = pts.Length;
        Vector2 centroid2 = Vector2.Zero;
        for (int i = 0; i < n; i++) centroid2 += pts[i];
        centroid2 /= n;
        var centerRef = new Vector3(centroid2.X, height * 0.5f, centroid2.Y);
        var topC = new Vector3(centroid2.X, height, centroid2.Y);
        var botC = new Vector3(centroid2.X, 0.0f, centroid2.Y);

        for (int i = 0; i < n; i++)
        {
            var p0 = pts[i];
            var p1 = pts[(i + 1) % n];
            var b0 = new Vector3(p0.X, 0.0f, p0.Y);
            var b1 = new Vector3(p1.X, 0.0f, p1.Y);
            var t0 = new Vector3(p0.X, height, p0.Y);
            var t1 = new Vector3(p1.X, height, p1.Y);
            AddOutwardTri(st, topC, t0, t1, centerRef, flatNormal: true);
            AddOutwardTri(st, botC, b1, b0, centerRef, flatNormal: true);
            AddOutwardTri(st, b0, b1, t1, centerRef, flatNormal: true);
            AddOutwardTri(st, b0, t1, t0, centerRef, flatNormal: true);
        }
        return st.Commit();
    }

    /// <summary>Exact forward-pointing triangular prism matching SpriteRegistry.Archer (22px quad).</summary>
    private static ArrayMesh BuildArcherShadowMesh(Material mat, float height)
    {
        Vector2[] tri =
        {
            new(0.60f, 0.0f),
            new(-0.49f, -0.48f),
            new(-0.49f, 0.48f),
        };
        return BuildExtrudedPolygonShadowMesh(mat, tri, height);
    }

    /// <summary>Exact elongated stadium/lozenge prism matching SpriteRegistry.Cavalry (27.6px quad).</summary>
    private static ArrayMesh BuildCavalryShadowMesh(Material mat, float height)
    {
        const float halfSeg = 0.378f;
        const float rad = 0.345f;
        const int arcPts = 6;
        var pts = new Vector2[arcPts * 2];
        for (int i = 0; i < arcPts; i++)
        {
            float a = -MathF.PI * 0.5f + MathF.PI * i / (arcPts - 1);
            pts[i] = new Vector2(halfSeg + MathF.Cos(a) * rad, MathF.Sin(a) * rad);
        }
        for (int i = 0; i < arcPts; i++)
        {
            float a = MathF.PI * 0.5f + MathF.PI * i / (arcPts - 1);
            pts[arcPts + i] = new Vector2(-halfSeg + MathF.Cos(a) * rad, MathF.Sin(a) * rad);
        }
        return BuildExtrudedPolygonShadowMesh(mat, pts, height);
    }

    /// <summary>
    /// Predominantly circular sculpted broadleaf canopy with 5 evenly distributed subtle foliage puffs
    /// around 360° (organic miniature variety without elongated croissant/peanut distortion).
    /// </summary>
    private static ArrayMesh BuildBroadleafCrownMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(mat);
        // Round faceted main dome
        AppendUVSphereLobe(st, new Vector3(0.0f, 0.14f, 0.0f), new Vector3(0.86f, 0.78f, 0.86f), 9, 5, 0.05f, 1);
        // 5 compact foliage puffs evenly spaced around 360° -> keeps silhouette ~95% round with natural organic scallops
        for (int i = 0; i < 5; i++)
        {
            float ang = i * (MathF.Tau / 5.0f) + 0.22f;
            float rOff = 0.24f + (i % 2) * 0.04f;
            float lobeR = 0.50f + (i % 3) * 0.03f;
            float yOff = -0.04f + (i % 3) * 0.08f;
            var c = new Vector3(MathF.Cos(ang) * rOff, yOff, MathF.Sin(ang) * rOff);
            AppendUVSphereLobe(st, c, new Vector3(lobeR, lobeR * 0.90f, lobeR), 6, 4, 0.05f, 2 + i);
        }
        // Subtle rounded top accent puff
        AppendUVSphereLobe(st, new Vector3(0.03f, 0.42f, -0.03f), new Vector3(0.48f, 0.36f, 0.48f), 7, 3, 0.04f, 9);
        return st.Commit();
    }

    /// <summary>3-tier stacked faceted alpine pine/conifer crown.</summary>
    private static ArrayMesh BuildPineCrownMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(mat);

        const int segs = 7;
        (float BaseY, float TopY, float BaseR, float Twist)[] tiers =
        {
            (-0.15f, 0.65f, 0.96f, 0.00f),
            (0.28f,  1.06f, 0.76f, 0.38f),
            (0.68f,  1.42f, 0.52f, 0.75f),
        };
        foreach (var tier in tiers)
        {
            var apex = new Vector3(0.0f, tier.TopY, 0.0f);
            var baseCenter = new Vector3(0.0f, tier.BaseY, 0.0f);
            var refCenter = new Vector3(0.0f, (tier.BaseY + tier.TopY) * 0.5f, 0.0f);
            for (int i = 0; i < segs; i++)
            {
                float a0 = tier.Twist + MathF.Tau * i / segs;
                float a1 = tier.Twist + MathF.Tau * (i + 1) / segs;
                var b0 = new Vector3(MathF.Cos(a0) * tier.BaseR, tier.BaseY, MathF.Sin(a0) * tier.BaseR);
                var b1 = new Vector3(MathF.Cos(a1) * tier.BaseR, tier.BaseY, MathF.Sin(a1) * tier.BaseR);
                AddOutwardTri(st, b0, b1, apex, refCenter, flatNormal: true);
                AddOutwardTri(st, baseCenter, b1, b0, refCenter, flatNormal: true);
            }
        }
        return st.Commit();
    }

    /// <summary>Sculpted low-poly faceted sandstone rock boulder chunk.</summary>
    private static ArrayMesh BuildBoulderMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(mat);
        AppendUVSphereLobe(st, Vector3.Zero, new Vector3(1.0f, 0.85f, 0.92f), 6, 4, 0.24f, 11);
        return st.Commit();
    }

    /// <summary>Compact dual-lobe low olive meadow shrub/grass tuft.</summary>
    private static ArrayMesh BuildShrubMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(mat);
        AppendUVSphereLobe(st, new Vector3(-0.22f, 0.04f, -0.10f), new Vector3(0.76f, 0.56f, 0.72f), 6, 3, 0.12f, 21);
        AppendUVSphereLobe(st, new Vector3(0.32f, -0.02f, 0.18f), new Vector3(0.58f, 0.44f, 0.56f), 5, 3, 0.12f, 22);
        return st.Commit();
    }

    // -------------------------------------------------------------------------
    // Architectural Structure Builders (LayerStructures + ShadowsOnly Twin)
    // -------------------------------------------------------------------------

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

        Q(sL, sR, eR, eL);
        Q(eL, eR, bR, bL);
        T(sL, eL, bL);
        T(sR, bR, eR);

        AddStructureMeshWithShadow(parent, st.Commit(), Vector3.Zero, 0.0f);
    }

    private void AddPitchedRoofCap(Node3D parent, Vector3 eaveCenter, float lengthX, float ridgeH, float widthZ, float rotY, Material roofMat)
    {
        float rx = lengthX * 0.5f;
        float rz = widthZ * 0.5f;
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

        Vector3 e00 = new(-rx, 0.0f, -rz), e10 = new(rx, 0.0f, -rz), e11 = new(rx, 0.0f, rz), e01 = new(-rx, 0.0f, rz);
        Vector3 r0 = new(-rx, ridgeH, 0.0f), r1 = new(rx, ridgeH, 0.0f);

        Quad(e00, e10, r1, r0);
        Quad(r0, r1, e11, e01);
        Tri(e10, e11, r1);
        Tri(e01, e00, r0);

        AddStructureMeshWithShadow(parent, st.Commit(), eaveCenter, rotY);
    }

    private void AddPitchedHouseProxy(Node3D parent, Vector3 baseCenter, float lengthX, float wallH, float ridgeH, float widthZ, float rotY,
        Material wallMat, Material roofMat, bool addChimney = true)
    {
        // 1. Slightly wider stone foundation footing + procedural masonry walls
        AddBoxProxy(parent, baseCenter + new Vector3(0.0f, 0.22f, 0.0f),
            new Vector3(lengthX * 1.02f, 0.44f, widthZ * 1.02f), rotY, _stoneTrimMat);
        AddBoxProxy(parent, baseCenter + new Vector3(0.0f, wallH * 0.5f, 0.0f),
            new Vector3(lengthX * 0.96f, wallH, widthZ * 0.96f), rotY, wallMat);

        // 2. Dual-slope ribbed terracotta/clay tile roof with eaves overhang
        AddPitchedRoofCap(parent, baseCenter + new Vector3(0.0f, wallH, 0.0f),
            lengthX + 0.38f, ridgeH, widthZ + 0.38f, rotY, roofMat);

        // 3. Miniature stone chimney accent on larger houses
        if (addChimney)
        {
            var localOff = new Basis(Vector3.Up, rotY) * new Vector3(lengthX * 0.24f, wallH + ridgeH * 0.72f, -widthZ * 0.16f);
            AddBoxProxy(parent, baseCenter + localOff, new Vector3(0.58f, 1.05f, 0.58f), rotY, _stoneTrimMat);
        }
    }

    private void AddCrenellatedWallProxy(Node3D parent, FortressSystem.WallSegment seg, float baseY, float h)
    {
        float fullLen = seg.HalfLength * 2.0f;
        float fullThick = seg.HalfThickness * 2.0f;

        AddBoxProxy(parent, new Vector3(seg.Center.X, baseY + h * 0.5f, seg.Center.Y),
            new Vector3(fullLen, h, fullThick), -seg.Angle, _stoneWallMat);

        // Inner low parapet safety curb along courtyard edge of the wall walkway
        var inEdge = seg.Center - seg.OutwardNormal * (seg.HalfThickness - 0.24f);
        AddBoxProxy(parent, new Vector3(inEdge.X, baseY + h + 0.24f, inEdge.Y),
            new Vector3(fullLen, 0.48f, 0.46f), -seg.Angle, _stoneTrimMat);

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
            BottomRadius = r * 1.07f,
            Height = th,
            RadialSegments = 14,
            Material = _stoneWallMat,
        };
        AddStructureMeshWithShadow(parent, cyl, new Vector3(baseCenter.X, baseCenter.Y + th * 0.5f, baseCenter.Z), 0.0f);

        // Stone cornice ring near top of tower for authentic miniature relief
        var cornice = new CylinderMesh
        {
            TopRadius = r * 1.06f,
            BottomRadius = r * 1.02f,
            Height = 0.48f,
            RadialSegments = 14,
            Material = _stoneTrimMat,
        };
        AddStructureMeshWithShadow(parent, cornice, new Vector3(baseCenter.X, baseCenter.Y + th - 0.18f, baseCenter.Z), 0.0f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(_stoneTrimMat);
        const int merlons = 8;
        float rimR = MathF.Max(0.8f, r - 0.34f);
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
