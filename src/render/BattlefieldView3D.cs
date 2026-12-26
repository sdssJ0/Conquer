using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Stage 1 True 2.5D Single-Viewport Miniature Wargame Battlefield Renderer.
/// Renders everything natively in ONE shared Forward+ World3D with ZERO 2D/3D SubViewport lag:
///   - Velvety olive meadow terrain + dirt roads + animated optical 3D rivers + Fog of War
///   - Monumental ~7.8m world-locked jittered-hex sculpted sandstone monolith mountains
///   - Procedural masonry limestone fortresses, crenellated towers, terracotta-roof houses, villages &amp; roadsides
///   - Round sculpted broadleaf canopies, 3-tier alpine pines, dark trunks &amp; gentle wind sway
///   - Cliff-foot sandstone boulders &amp; clustered meadow shrubs
///   - 4 distinct low-poly 3D miniature wargame soldier figurines (Infantry / Archer / Cavalry+General / Spearman)
///   - 3D selection rings, RMB formation preview dots, and 3D parabolic flying arrows
/// </summary>
public partial class BattlefieldView3D : Node3D
{
    private const float TerrainMarginM = 80.0f;
    private const float TerrainStepM = 2.0f;
    private const float TerrainRebuildShiftM = 28.0f;
    private const int MaxTreeProxies = 4096;
    private const int MaxPineProxies = 2048;
    private const int MaxBoulderProxies = 768;
    private const int MaxShrubProxies = 1024;
    private const int MaxSoldierProxies = 10000;
    private const int MaxArrowProxies = 1024;
    private const int MaxMarkerProxies = 4096;
    private const int MaxBloodDecals = 1024;
    private const int MaxHoofDecals = 1536;
    private const int MaxCombatVfx = 2048;
    private const int FireLightPoolSize = 12;

    public bool Active { get; private set; } = true;
    public float LastSyncMs { get; private set; }
    public int ActiveTreeCount { get; private set; }
    public int ActivePineCount { get; private set; }
    public int ActiveBoulderCount { get; private set; }
    public int ActiveShrubCount { get; private set; }
    public int ActiveSoldierCount { get; private set; }
    public int ActiveFireCount { get; private set; }
    public int ActiveBloodCount => _bloodCount;
    public int ActiveHoofCount => _hoofCount;
    public int ActiveCombatVfxCount => _combatVfxCount;

    private WorldEnvironment _worldEnv;
    private Godot.Environment _envResource;
    private ProceduralSkyMaterial _skyMat;
    private DirectionalLight3D _sunLight;
    private DirectionalLight3D _bounceLight;
    private readonly OmniLight3D[] _fireLights = new OmniLight3D[FireLightPoolSize];

    private MeshInstance3D _terrainMesh;
    private ArrayMesh _terrainArrayMesh;
    private ShaderMaterial _terrainMat;
    private MeshInstance3D _waterMesh;
    private ArrayMesh _waterArrayMesh;
    private ShaderMaterial _waterMat;
    private ImageTexture _waterNormalTexA;
    private ImageTexture _riverbedAlbedoTex;
    private ImageTexture _riverbedNormalTex;
    private float _currentSeasonSnow;

    private Node3D _fortressRoot;
    private Node3D _bridgeRoot;
    private Node3D _villageRoot;
    private Node3D _roadsideRoot;

    private MultiMeshInstance3D _treeBatch;
    private MultiMeshInstance3D _pineBatch;
    private MultiMeshInstance3D _trunkBatch;
    private MultiMeshInstance3D _boulderBatch;
    private MultiMeshInstance3D _shrubBatch;

    private readonly MultiMeshInstance3D[] _unitBatches = new MultiMeshInstance3D[4];
    private MultiMeshInstance3D _arrowBatch;
    private MultiMeshInstance3D _selectRingBatch;
    private MultiMeshInstance3D _previewDotBatch;
    private MultiMeshInstance3D _bloodBatch;
    private MultiMeshInstance3D _hoofBatch;
    private MultiMeshInstance3D _combatVfxBatch;
    private MeshInstance3D _overlayLinesMesh;
    private ImmediateMesh _overlayLinesIm;
    private StandardMaterial3D _overlayLinesMat;

    private ShaderMaterial _stoneWallMat;
    private ShaderMaterial _stoneTrimMat;
    private ShaderMaterial _rubbleMat;
    private ShaderMaterial _boulderMat;
    private ShaderMaterial _roofTerracottaMat;
    private ShaderMaterial _roofVillageMat;
    private ShaderMaterial _canopyMat;
    private ShaderMaterial _pineCanopyMat;
    private ShaderMaterial _shrubMat;
    private ShaderMaterial _timberMat;
    private ShaderMaterial _trunkMat;
    private ShaderMaterial _bannerMat;
    private ShaderMaterial[] _bannerFactionMats;
    private ShaderMaterial _waterWellMat;
    private ShaderMaterial[] _fogMats;
    private Texture2D _fogPaperTex;
    private StandardMaterial3D _unitPawnMat;
    private StandardMaterial3D _arrowMat;
    private StandardMaterial3D _ringMat;
    private StandardMaterial3D _previewMat;

    private Vector3 _lastSunDir = Vector3.Zero;
    private Vector2 _lastTerrainCenter = new(float.NaN, float.NaN);
    private float _lastTerrainHalfSpan = -1.0f;
    private TerrainField _lastTerrainRef;
    private int _lastLandformVer = -1;
    private int _lastTerrainChunkVer = -1;
    private bool _terrainHasPendingChunks;
    private int _lastStructureVer = -1;
    private int _lastFortCount = -1;
    private readonly List<FortressSystem.Fortress> _terrainForts = new();
    private readonly Dictionary<FortressSystem.Fortress, (Node3D Root, int State)> _fortNodes = new();
    private readonly List<FortressSystem.Fortress> _retiredForts = new();
    private readonly HashSet<FortressSystem.Fortress> _visibleForts = new();
    private Vector2 _fortCamera;
    private float _fortSpan;
    private FortressSystem _lastFortSystem;
    private readonly Dictionary<TerrainField.BridgeDef, Node3D> _bridgeNodes = new();
    private readonly HashSet<TerrainField.BridgeDef> _wantedBridges = new();
    private readonly List<TerrainField.BridgeDef> _retiredBridges = new();
    private Vector2 _bridgeCenter;
    private float _bridgeSpan;
    private int _bridgeChunkVersion = -1;
    private bool _pendingBridgeHeights;
    private int _lastBridgeVer = -1;
    private TerrainField _lastBridgeTerrainRef;
    private int _lastVillageVer = -1;
    private int _lastRoadsideVer = -1;
    private int _lastWaystationVer = -1;
    private int _lastTreeVer = -1;
    private Vector4 _lastFogRect;
    private bool _lastFogEnabled;
    private int _lastFogUploadCount = -1;

    // Zero-GC reusable terrain buffers
    private int _bufGridN;
    private Vector3[] _verts = Array.Empty<Vector3>();
    private Vector3[] _norms = Array.Empty<Vector3>();
    private float[] _heights = Array.Empty<float>();
    private Color[] _colors = Array.Empty<Color>();
    private Vector2[] _uv2 = Array.Empty<Vector2>();
    private int[] _indices = Array.Empty<int>();
    private byte[] _maskBytes = Array.Empty<byte>();
    private Image _maskImg;
    private ImageTexture _maskTex;
    private ImageTexture _flatMaskTex;
    private byte[] _heightBytes = Array.Empty<byte>();
    private Image _heightImg;
    private ImageTexture _heightTex;

    // Dedicated world-locked constant-resolution (1.0m/px, 384m span) smooth road field texture -> ZERO zoom deformation!
    private const int RoadTexRes = 384;
    private const float RoadTexPixelM = 1.0f;
    private const float RoadTexSpanM = RoadTexRes * RoadTexPixelM; // 384m
    private const float RoadTexSnapM = 36.0f;
    private byte[] _roadTexBytes = new byte[RoadTexRes * RoadTexRes];
    private Image _roadTexImg;
    private ImageTexture _roadTex;
    private Vector2 _lastRoadOriginM = new(float.NaN, float.NaN);
    private TerrainField _lastRoadTerrainRef;
    private int _lastRoadChunkCount = -1;

    // Zero-GC reusable optical 3D water surface buffers
    private float[] _waterSurfY = Array.Empty<float>();
    // 512 m at the simulation's native pitch covers the entire 470 m render window.
    private const int WaterDepthSide = 256;
    private const float WaterDepthRange = 1.85f;
    private byte[] _waterDepthBytes;
    private Image _waterDepthImage;
    private ImageTexture _waterDepthTexture;
    private Vector2[] _waterFlowArr = Array.Empty<Vector2>();
    private bool[] _waterNearArr = Array.Empty<bool>();
    private float[] _waterSdfArr = Array.Empty<float>();
    private float[] _waterTerrainSlopeArr = Array.Empty<float>();
    private float[] _waterFallArr = Array.Empty<float>();
    private float[] _waterSplashArr = Array.Empty<float>();
    private readonly List<Vector3> _waterVerts = new(4096);
    private readonly List<Vector3> _waterNorms = new(4096);
    private readonly List<Color> _waterCols = new(4096);
    private readonly List<int> _waterIndices = new(16384);
    private int[] _waterRemap = Array.Empty<int>();

    private readonly List<Rect2> _fortFlatBounds = new(16);
    private readonly List<Vector2> _villageCenters = new(16);
    private readonly List<Vector4> _treeScratch = new(1024);
    private readonly List<(Vector3 Pos, Color Col, float Energy, float Range, float Priority)> _fireScratch = new(32);
    private readonly HashSet<int> _selectedSquadSet = new();
    private readonly HashSet<int> _selectedSoldierSet = new();

    // Zero-GC 3D ground blood, horseshoe/boot track & kinetic combat slash/spark VFX ring pools (exact 2D shader ports!)
    private int _bloodCursor;
    private int _bloodCount;
    private int _hoofCursor;
    private int _hoofCount;
    private int _combatVfxCursor;
    private int _combatVfxCount;
    private readonly Dictionary<int, (Vector2 LastPos, float TrailAccum, int StationaryCount, Queue<int> Slots)> _hoofTrackers = new();
    private readonly List<Vector2I> _missingTerrainChunks = new();
    private TerrainField _lastDecalTerrainRef;
    private ShaderMaterial _bloodDecalMat;
    private ShaderMaterial _trackDecalMat;
    private ShaderMaterial _combatVfxMat;

    private static readonly Color[] UnitColors = FactionDefs.BuildUnitColorPalette(
        RenderConstants.ColorMoraleShakenTint, RenderConstants.ColorMoraleRoutTint);

    private static readonly Color[] TreePalette =
    {
        new(0.28f, 0.41f, 0.11f),
        new(0.23f, 0.36f, 0.09f),
        new(0.35f, 0.47f, 0.13f),
        new(0.21f, 0.33f, 0.09f),
        new(0.26f, 0.38f, 0.10f),
    };

    private static readonly Color[] PinePalette =
    {
        new(0.14f, 0.27f, 0.11f),
        new(0.17f, 0.31f, 0.12f),
        new(0.12f, 0.23f, 0.10f),
    };

    private static readonly Color[] ShrubPalette =
    {
        new(0.30f, 0.42f, 0.12f),
        new(0.37f, 0.46f, 0.14f),
        new(0.25f, 0.37f, 0.10f),
    };

    public BattlefieldView3D()
    {
        Name = "BattlefieldView3D";

        _unitPawnMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.72f,
            Metallic = 0.08f,
        };
        _arrowMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        _ringMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = false,
        };
        _previewMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = true,
        };

        var stoneShader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_stone_diorama.gdshader");
        var roofShader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_roof_diorama.gdshader");
        var canopyShader = ResourceLoader.Load<Shader>("res://assets/shaders/proxy_canopy_diorama.gdshader");
        _fogPaperTex = ResourceLoader.Load<Texture2D>("res://assets/terrain/parchment_wash_tex.png");

        _stoneWallMat = MakeStoneShaderMat(stoneShader, new Color(0.67f, 0.63f, 0.55f), new Color(0.40f, 0.37f, 0.31f), 0.78f, 0.48f, 0.24f, false);
        _stoneTrimMat = MakeStoneShaderMat(stoneShader, new Color(0.56f, 0.52f, 0.45f), new Color(0.33f, 0.30f, 0.25f), 0.90f, 0.52f, 0.28f, false);
        _rubbleMat = MakeStoneShaderMat(stoneShader, new Color(0.49f, 0.45f, 0.39f), new Color(0.28f, 0.25f, 0.21f), 1.15f, 0.55f, 0.35f, false);
        _boulderMat = MakeStoneShaderMat(stoneShader, new Color(0.62f, 0.52f, 0.37f), new Color(0.40f, 0.33f, 0.23f), 0.70f, 0.0f, 0.0f, true);
        // Timber, tree trunks, banners & wells also use our FoW-aware diorama shader so ZERO props ever glow through unexplored fog!
        _timberMat = MakeStoneShaderMat(stoneShader, new Color(0.45f, 0.30f, 0.18f), new Color(0.28f, 0.18f, 0.10f), 1.40f, 0.12f, 0.0f, false);
        _trunkMat = MakeStoneShaderMat(stoneShader, new Color(0.34f, 0.23f, 0.14f), new Color(0.22f, 0.14f, 0.08f), 1.60f, 0.0f, 0.0f, false);
        // Neutral ivory-grey banner + per-faction capturable waystation banners (all FoW-aware!)
        _bannerMat = MakeStoneShaderMat(stoneShader, new Color(0.84f, 0.81f, 0.74f), new Color(0.58f, 0.55f, 0.48f), 1.00f, 0.0f, 0.0f, false);
        _bannerFactionMats = new ShaderMaterial[FactionDefs.MaxFactions];
        for (int fi = 0; fi < FactionDefs.MaxFactions; fi++)
        {
            var fc = FactionDefs.GetColor(fi);
            _bannerFactionMats[fi] = MakeStoneShaderMat(stoneShader, fc, fc * 0.65f, 1.00f, 0.0f, 0.0f, false);
        }
        _waterWellMat = MakeStoneShaderMat(stoneShader, new Color(0.24f, 0.44f, 0.48f), new Color(0.18f, 0.34f, 0.38f), 1.00f, 0.0f, 0.0f, false);

        _roofTerracottaMat = MakeRoofShaderMat(roofShader, new Color(0.62f, 0.26f, 0.14f), new Color(0.74f, 0.52f, 0.35f), new Color(0.38f, 0.15f, 0.08f), 2.15f, 1.45f);
        _roofVillageMat = MakeRoofShaderMat(roofShader, new Color(0.58f, 0.38f, 0.21f), new Color(0.72f, 0.57f, 0.38f), new Color(0.36f, 0.22f, 0.12f), 1.85f, 1.25f);

        _terrainMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/terrain_25d_diorama.gdshader"),
        };
        var flatImg = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 0, 0, 0, 128 });
        _flatMaskTex = ImageTexture.CreateFromImage(flatImg);
        _terrainMat.SetShaderParameter("surface_mask_tex", _flatMaskTex);

        _waterNormalTexA = GenerateOrganicWaterNormalTex(512, 41, 0.018f, 5.2f);
        (_riverbedAlbedoTex, _riverbedNormalTex) = GenerateRiverbedPebblesPbr(512, 703);

        _terrainMat.SetShaderParameter("riverbed_pebbles_tex", _riverbedAlbedoTex);
        _terrainMat.SetShaderParameter("riverbed_normal_tex", _riverbedNormalTex);
        _terrainMat.SetShaderParameter("has_riverbed_tex", true);

        _waterMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/river_translucent_v3.gdshader"),
        };
        _waterMat.SetShaderParameter("water_normal_a", _waterNormalTexA);

        _canopyMat = new ShaderMaterial { Shader = canopyShader };
        _canopyMat.SetShaderParameter("facet_strength", 0.76f);
        _canopyMat.SetShaderParameter("wind_strength", 0.10f);
        _canopyMat.SetShaderParameter("is_conifer", 0.0f);

        _pineCanopyMat = new ShaderMaterial { Shader = canopyShader };
        _pineCanopyMat.SetShaderParameter("facet_strength", 0.84f);
        _pineCanopyMat.SetShaderParameter("wind_strength", 0.07f);
        _pineCanopyMat.SetShaderParameter("is_conifer", 1.0f);

        _shrubMat = new ShaderMaterial { Shader = canopyShader };
        _shrubMat.SetShaderParameter("facet_strength", 0.72f);
        _shrubMat.SetShaderParameter("wind_strength", 0.03f);
        _shrubMat.SetShaderParameter("is_conifer", 0.0f);

        var fogMatList = new List<ShaderMaterial>
        {
            _terrainMat, _waterMat,
            _canopyMat, _pineCanopyMat, _shrubMat,
            _stoneWallMat, _stoneTrimMat, _rubbleMat, _boulderMat,
            _timberMat, _trunkMat, _bannerMat, _waterWellMat,
            _roofTerracottaMat, _roofVillageMat,
        };
        fogMatList.AddRange(_bannerFactionMats);
        _fogMats = fogMatList.ToArray();
        if (_fogPaperTex != null)
        {
            _terrainMat.SetShaderParameter("fog_paper", _fogPaperTex);
            _waterMat.SetShaderParameter("fog_paper", _fogPaperTex);
        }

        // Sky + AgX + crisp tight SSAO + subtle atmospheric depth haze
        _skyMat = new ProceduralSkyMaterial
        {
            SkyTopColor = new Color(0.38f, 0.56f, 0.82f),
            SkyHorizonColor = new Color(0.76f, 0.81f, 0.82f),
            GroundBottomColor = new Color(0.34f, 0.38f, 0.24f),
            GroundHorizonColor = new Color(0.66f, 0.70f, 0.62f),
        };
        _envResource = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = _skyMat },
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.44f, 0.58f, 0.80f),
            AmbientLightEnergy = 0.38f,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapExposure = 1.0f,
            SsaoEnabled = true,
            SsaoRadius = 1.25f,
            SsaoIntensity = 1.25f,
            SsaoPower = 1.65f,
            SsaoDetail = 0.65f,
            SsaoHorizon = 0.07f,
            SsaoSharpness = 0.86f,
            FogEnabled = true,
            FogMode = Godot.Environment.FogModeEnum.Depth,
            FogLightColor = new Color(0.76f, 0.80f, 0.76f),
            FogLightEnergy = 0.85f,
            FogDepthBegin = 215.0f,
            FogDepthEnd = 620.0f,
            FogDepthCurve = 1.15f,
        };
        _worldEnv = new WorldEnvironment { Name = "WorldEnv25D", Environment = _envResource };
        AddChild(_worldEnv);

        // PSSM 4-split perspective directional sunlight: razor-sharp close to camera + wide valley reach!
        _sunLight = new DirectionalLight3D
        {
            Name = "SunLight25D",
            LightColor = new Color(1.0f, 0.92f, 0.78f),
            LightEnergy = 1.85f,
            ShadowEnabled = true,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits,
            DirectionalShadowMaxDistance = 460.0f,
            DirectionalShadowSplit1 = 0.12f,
            DirectionalShadowSplit2 = 0.28f,
            DirectionalShadowSplit3 = 0.56f,
            DirectionalShadowBlendSplits = true,
            ShadowBias = 0.018f,
            ShadowNormalBias = 0.28f,
            ShadowBlur = 1.10f,
            ShadowOpacity = 0.94f,
        };
        AddChild(_sunLight);

        // Warm ochre shadowless bounce fill for sculpted leeward cliff faces
        _bounceLight = new DirectionalLight3D
        {
            Name = "BounceLight25D",
            LightColor = new Color(0.96f, 0.72f, 0.46f),
            LightEnergy = 0.24f,
            ShadowEnabled = false,
        };
        AddChild(_bounceLight);

        for (int i = 0; i < FireLightPoolSize; i++)
        {
            var omni = new OmniLight3D
            {
                Name = $"Fire25D_{i}",
                Visible = false,
                LightColor = new Color(1.0f, 0.50f, 0.16f),
                LightEnergy = 4.2f,
                OmniRange = 28.0f,
                OmniAttenuation = 1.15f,
                ShadowEnabled = false,
            };
            AddChild(omni);
            _fireLights[i] = omni;
        }

        _terrainArrayMesh = new ArrayMesh();
        _terrainMesh = new MeshInstance3D
        {
            Name = "Terrain25DMesh",
            Mesh = _terrainArrayMesh,
            MaterialOverride = _terrainMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        AddChild(_terrainMesh);

        _waterArrayMesh = new ArrayMesh();
        _waterMesh = new MeshInstance3D
        {
            Name = "OpticalWater25DMesh",
            Mesh = _waterArrayMesh,
            MaterialOverride = _waterMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_waterMesh);

        _fortressRoot = new Node3D { Name = "Fortresses25D" };
        AddChild(_fortressRoot);
        _bridgeRoot = new Node3D { Name = "Bridges25D" };
        AddChild(_bridgeRoot);
        _villageRoot = new Node3D { Name = "Villages25D" };
        AddChild(_villageRoot);
        _roadsideRoot = new Node3D { Name = "Roadsides25D" };
        AddChild(_roadsideRoot);

        // Foliage & micro-prop MultiMeshes (single scene -> no shadow twins needed!)
        _treeBatch = CreateBatch("BroadleafTrees25D", BuildBroadleafCrownMesh(_canopyMat), MaxTreeProxies, true);
        _pineBatch = CreateBatch("AlpinePines25D", BuildPineCrownMesh(_pineCanopyMat), MaxPineProxies, true);
        _trunkBatch = CreateBatch("TreeTrunks25D", new CylinderMesh { TopRadius = 0.13f, BottomRadius = 0.22f, Height = 1.0f, RadialSegments = 6, Material = _trunkMat }, MaxTreeProxies, false);
        _boulderBatch = CreateBatch("Boulders25D", BuildBoulderMesh(_boulderMat), MaxBoulderProxies, true);
        _shrubBatch = CreateBatch("Shrubs25D", BuildShrubMesh(_shrubMat), MaxShrubProxies, true);

        // 4 distinct miniature wargame 3D unit figurines!
        Mesh[] unitMeshes =
        {
            BuildInfantryPawnMesh(_unitPawnMat),
            BuildArcherPawnMesh(_unitPawnMat),
            BuildCavalryPawnMesh(_unitPawnMat),
            BuildSpearmanPawnMesh(_unitPawnMat),
        };
        int[] unitCaps = { MaxSoldierProxies, MaxSoldierProxies, MaxSoldierProxies / 2, MaxSoldierProxies };
        string[] unitNames = { "Units25D_Infantry", "Units25D_Archer", "Units25D_Cavalry", "Units25D_Spearman" };
        for (int u = 0; u < 4; u++)
            _unitBatches[u] = CreateBatch(unitNames[u], unitMeshes[u], unitCaps[u], true);

        // 3D Parabolic arrows, golden selection rings & formation preview dots
        var arrowMesh = new BoxMesh { Size = new Vector3(1.05f, 0.09f, 0.09f), Material = _arrowMat };
        _arrowBatch = CreateBatch("Arrows25D", arrowMesh, MaxArrowProxies, true, castShadow: false);

        var ringMesh = BuildRingMesh(_ringMat, 0.58f, 0.44f, 12);
        _selectRingBatch = CreateBatch("SelectionRings25D", ringMesh, MaxMarkerProxies, true, castShadow: false);

        var dotMesh = BuildPreviewGhostMesh(_previewMat);
        _previewDotBatch = CreateBatch("PreviewDots25D", dotMesh, MaxMarkerProxies, true, castShadow: false);

        // 2D-grade 3D Ground Blood Splatter/River Plumes, Horseshoe/Boot Tracks & Kinetic Melee Slash/Spark VFX pools!
        _bloodDecalMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/decal_blood_3d.gdshader"),
            RenderPriority = 2,
        };
        var bloodPlane = new PlaneMesh { Size = new Vector2(2.0f, 2.0f), Material = _bloodDecalMat };
        _bloodBatch = CreateBatch("BloodDecals25D", bloodPlane, MaxBloodDecals, true, castShadow: false, useCustomData: true);

        _trackDecalMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/decal_track_3d.gdshader"),
            RenderPriority = 1,
        };
        var trackPlane = new PlaneMesh { Size = new Vector2(2.0f, 2.0f), Material = _trackDecalMat };
        _hoofBatch = CreateBatch("HoofDecals25D", trackPlane, MaxHoofDecals, true, castShadow: false, useCustomData: true);

        _combatVfxMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/combat_vfx_3d.gdshader"),
            RenderPriority = 8,
        };
        var vfxPlane = new PlaneMesh { Size = new Vector2(1.0f, 1.0f), Material = _combatVfxMat };
        _combatVfxBatch = CreateBatch("CombatVfx25D", vfxPlane, MaxCombatVfx, true, castShadow: false, useCustomData: true);

        _overlayLinesIm = new ImmediateMesh();
        _overlayLinesMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = true,
        };
        _overlayLinesMesh = new MeshInstance3D
        {
            Name = "OverlayLines25D",
            Mesh = _overlayLinesIm,
            MaterialOverride = _overlayLinesMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_overlayLinesMesh);

        _roadTexImg = Image.CreateEmpty(RoadTexRes, RoadTexRes, false, Image.Format.L8);
        _roadTex = ImageTexture.CreateFromImage(_roadTexImg);
        _terrainMat.SetShaderParameter("road_mask_tex", _roadTex);
        _terrainMat.SetShaderParameter("road_size_xz", new Vector2(RoadTexSpanM, RoadTexSpanM));
        _terrainMat.SetShaderParameter("has_road_tex", false);
    }

    public override void _Ready()
    {
        var vp = GetViewport();
        if (vp != null)
        {
            // Avoid D3D12 MSAA + DEPTH_TEXTURE/SCREEN_TEXTURE resolve flicker on transparent water!
            vp.Msaa3D = Viewport.Msaa.Disabled;
            vp.ScreenSpaceAA = Viewport.ScreenSpaceAAEnum.Fxaa;
        }
    }

    public void SetActive(bool active)
    {
        Active = active;
        Visible = active;
        if (_worldEnv != null) _worldEnv.Environment = active ? _envResource : null;
    }

    private MultiMeshInstance3D CreateBatch(string name, Mesh mesh, int capacity, bool useColors, bool castShadow = true, bool useCustomData = false)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = useColors,
            UseCustomData = useCustomData,
            Mesh = mesh,
            InstanceCount = capacity,
            VisibleInstanceCount = 0,
        };
        var batch = new MultiMeshInstance3D
        {
            Name = name,
            Multimesh = mm,
            CustomAabb = new Aabb(new Vector3(-1e5f, -500.0f, -1e5f), new Vector3(2e5f, 1000.0f, 2e5f)),
            CastShadow = castShadow
                ? GeometryInstance3D.ShadowCastingSetting.On
                : GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(batch);
        return batch;
    }

    public void SyncAtmosphere(WorldClock.VisualState st, WorldClock.Weather weather, float timeOfDay)
    {
        if (_sunLight == null || _bounceLight == null || _envResource == null) return;

        float night = st.NightFactor;
        var ld = st.LightDir;

        // Tilted 2.5D solar elevation: 46–54° crisp sculptural daytime sun (short soldier shadows + bold cliff relief!),
        // dipping to 18–25° golden dusk/dawn, and 44° cool silver moonlight.
        float t = Mathf.PosMod(timeOfDay, 1.0f);
        float dayU = Math.Clamp((t - 0.22f) / 0.56f, 0.0f, 1.0f);
        // CRITICAL: Clamp Sin >= 0! In IEEE-754 float32, MathF.Sin(1.0f * MathF.PI) == -8.74e-8f,
        // and MathF.Pow(negative, 0.85f) produces NaN -> poisoning sun/sky/fog into a pitch-black screen from 18:43 to 23:59!
        float sunArc = MathF.Max(0.0f, MathF.Sin(dayU * MathF.PI));
        float dayElevDeg = Mathf.Lerp(17.0f, 54.0f, MathF.Pow(sunArc, 0.85f));
        float elevDeg = Mathf.Lerp(dayElevDeg, 44.0f, night);
        float elevRad = elevDeg * (MathF.PI / 180.0f);

        var horiz = new Vector2(ld.X, ld.Y);
        if (!float.IsFinite(horiz.X) || !float.IsFinite(horiz.Y) || horiz.LengthSquared() < 1e-4f)
            horiz = new Vector2(-0.55f, -0.83f);
        horiz = horiz.Normalized();
        float cosE = MathF.Cos(elevRad);
        float sinE = MathF.Sin(elevRad);
        var toLight = new Vector3(horiz.X * cosE, sinE, horiz.Y * cosE).Normalized();
        var toBounce = new Vector3(-horiz.X * 0.9135f, 0.4067f, -horiz.Y * 0.9135f).Normalized();

        if (float.IsFinite(toLight.X) && float.IsFinite(toLight.Y) && float.IsFinite(toLight.Z)
            && (_lastSunDir == Vector3.Zero || toLight.AngleTo(_lastSunDir) >= 0.012f))
        {
            _lastSunDir = toLight;
            _sunLight.LookAtFromPosition(toLight * 180.0f, Vector3.Zero, Vector3.Up);
            _bounceLight.LookAtFromPosition(toBounce * 180.0f, Vector3.Zero, Vector3.Up);
        }

        float weatherSoften = weather switch
        {
            WorldClock.Weather.Rain => 0.60f,
            WorldClock.Weather.Fog => 0.82f,
            _ => 0.0f,
        };

        float lowSun = 1.0f - SmoothStep(20.0f, 40.0f, dayElevDeg);
        var daySunCol = new Color(1.0f, 0.93f, 0.80f).Lerp(new Color(1.0f, 0.70f, 0.40f), lowSun * 0.85f);
        var moonCol = new Color(0.62f, 0.76f, 1.0f);
        _sunLight.LightColor = daySunCol.Lerp(moonCol, night);
        _sunLight.LightEnergy = Mathf.Lerp(1.88f, 0.72f, night) * Mathf.Lerp(1.0f, 0.42f, weatherSoften);
        _sunLight.ShadowBlur = Mathf.Lerp(1.15f, 2.35f, weatherSoften);
        _sunLight.ShadowOpacity = Mathf.Lerp(0.92f, 0.50f, weatherSoften) * Mathf.Lerp(1.0f, 0.76f, night);

        _bounceLight.LightColor = new Color(0.96f, 0.72f, 0.45f);
        _bounceLight.LightEnergy = 0.24f * (1.0f - night) * (1.0f - 0.50f * weatherSoften);

        var dayAmb = new Color(0.44f, 0.58f, 0.80f);
        var nightAmb = new Color(0.20f, 0.30f, 0.50f);
        _envResource.AmbientLightColor = dayAmb.Lerp(nightAmb, night);
        _envResource.AmbientLightEnergy = Mathf.Lerp(0.36f, 0.54f, weatherSoften) * Mathf.Lerp(1.0f, 0.68f, night);

        // Sky & depth fog follow time of day and weather cleanly!
        var dayFog = new Color(0.76f, 0.80f, 0.76f).Lerp(new Color(0.84f, 0.68f, 0.52f), lowSun * 0.65f);
        var nightFog = new Color(0.11f, 0.16f, 0.26f);
        var fogCol = dayFog.Lerp(nightFog, night);
        if (weather == WorldClock.Weather.Fog) fogCol = fogCol.Lerp(new Color(0.76f, 0.79f, 0.80f), 0.55f);
        else if (weather == WorldClock.Weather.Rain) fogCol = fogCol.Lerp(new Color(0.46f, 0.52f, 0.60f), 0.45f);

        _envResource.FogLightColor = fogCol;
        _envResource.FogDepthBegin = weather == WorldClock.Weather.Fog ? 85.0f : 215.0f;
        _envResource.FogDepthEnd = weather == WorldClock.Weather.Fog ? 240.0f : 620.0f;
        _skyMat.SkyHorizonColor = fogCol;
        _skyMat.SkyTopColor = new Color(0.36f, 0.55f, 0.82f).Lerp(new Color(0.06f, 0.10f, 0.20f), night);

        // Rich velvety olive-green diorama meadow modulated subtly by season (Spring/Summer/Autumn/Winter)
        var wetCol = new Color(0.27f, 0.38f, 0.13f).Lerp(new Color(0.44f, 0.38f, 0.19f), st.Autumn * 0.72f);
        var midCol = new Color(0.36f, 0.45f, 0.16f).Lerp(new Color(0.52f, 0.43f, 0.21f), st.Autumn * 0.72f);
        var warmCol = new Color(0.47f, 0.50f, 0.21f).Lerp(new Color(0.58f, 0.45f, 0.22f), st.Autumn * 0.72f);
        _terrainMat?.SetShaderParameter("col_meadow_wet", new Vector3(wetCol.R, wetCol.G, wetCol.B));
        _terrainMat?.SetShaderParameter("col_meadow_mid", new Vector3(midCol.R, midCol.G, midCol.B));
        _terrainMat?.SetShaderParameter("col_meadow_warm", new Vector3(warmCol.R, warmCol.G, warmCol.B));
        _terrainMat?.SetShaderParameter("season_snow", st.Snow);
        _currentSeasonSnow = st.Snow;

        // Keep the water fill consistent with the scene lights and weather.
        if (_waterMat != null)
        {
            var hazeCol = new Color(0.56f, 0.84f, 0.94f)
                .Lerp(new Color(0.92f, 0.72f, 0.54f), lowSun * 0.60f)
                .Lerp(new Color(0.18f, 0.28f, 0.42f), night);
            if (weather == WorldClock.Weather.Rain || weather == WorldClock.Weather.Fog)
                hazeCol = hazeCol.Lerp(new Color(0.58f, 0.68f, 0.72f), 0.50f);
            float dayScale = Mathf.Lerp(1.0f - lowSun * 0.24f, 0.19f, night) * (1.0f - 0.26f * weatherSoften);
            _waterMat.SetShaderParameter("sky_haze_color", new Vector3(hazeCol.R, hazeCol.G, hazeCol.B));
            _waterMat.SetShaderParameter("day_light_scale", dayScale);
            _waterMat.SetShaderParameter("season_snow", st.Snow);
        }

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
        InteractionState interactionState,
        Vector2 cameraCenterM,
        Vector2 viewHalfSizeM,
        float clockSec)
    {
        if (!Active || world == null) return;
        ulong t0 = Time.GetTicksUsec();

        RenderingServer.GlobalShaderParameterSet("sim_time", clockSec);
        _waterMat?.SetShaderParameter("water_time", clockSec);
        _canopyMat?.SetShaderParameter("wind_time", clockSec);
        _pineCanopyMat?.SetShaderParameter("wind_time", clockSec);
        _shrubMat?.SetShaderParameter("wind_time", clockSec);

        if (fogLayer != null)
        {
            var fogRect = fogLayer.CanopyCoverage();
            bool fogOn = world.FogOfWarEnabled;
            int uploadCnt = fogLayer.TextureUploadCount;
            if (fogRect != _lastFogRect || fogOn != _lastFogEnabled || uploadCnt != _lastFogUploadCount)
            {
                _lastFogRect = fogRect;
                _lastFogEnabled = fogOn;
                _lastFogUploadCount = uploadCnt;
                var fogTex = fogLayer.CanopyTexture();
                if (_fogMats != null)
                {
                    for (int i = 0; i < _fogMats.Length; i++)
                    {
                        var fm = _fogMats[i];
                        if (fm == null) continue;
                        fm.SetShaderParameter("fog_rect", fogRect);
                        fm.SetShaderParameter("fog_texture", fogTex);
                        fm.SetShaderParameter("fog_enabled", fogOn);
                    }
                }
            }
        }

        bool terrainRebuilt = SyncTerrainAndRocks(world, terrainLayer, cameraCenterM, viewHalfSizeM);
        if (!terrainRebuilt || terrainLayer?.RoadsChanged == true)
            SyncRoadMaskTexture(world, terrainLayer, cameraCenterM);
        SyncFortresses(world, cameraCenterM, viewHalfSizeM);
        SyncBridges(world, cameraCenterM, viewHalfSizeM);
        SyncVillages(world);
        SyncRoadsides(world, terrainLayer);
        SyncTrees(world, forestCanopy);
        SyncSoldiers(world, interactionState, cameraCenterM, viewHalfSizeM);
        SyncGroundDecals(world);
        SyncArrows(world, cameraCenterM, viewHalfSizeM, clockSec);
        SyncPreviewMarkers(world, interactionState, viewHalfSizeM);
        SyncFireLights(world, cameraCenterM, viewHalfSizeM, clockSec);

        LastSyncMs = (Time.GetTicksUsec() - t0) * 0.001f;
    }

    /// <summary>
    /// Maintains a world-anchored constant-resolution (0.75m/px, 384m x 384m) smooth road distance-field texture
    /// completely independent of camera zoom — eliminates road stair-stepping &amp; zoom deformation!
    /// </summary>
    public void ClearDecals()
    {
        _bloodCursor = 0;
        _bloodCount = 0;
        _hoofCursor = 0;
        _hoofCount = 0;
        _combatVfxCursor = 0;
        _combatVfxCount = 0;
        _hoofTrackers.Clear();
        if (_bloodBatch?.Multimesh != null) _bloodBatch.Multimesh.VisibleInstanceCount = 0;
        if (_hoofBatch?.Multimesh != null) _hoofBatch.Multimesh.VisibleInstanceCount = 0;
        if (_combatVfxBatch?.Multimesh != null) _combatVfxBatch.Multimesh.VisibleInstanceCount = 0;
    }

    private static float DecalHash01(int a, int b, int c)
    {
        uint h = (uint)(a * 374761393) ^ (uint)(b * 668265263) ^ (uint)(c * 1442695041);
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return (h & 0x00FFFFFFu) * (1.0f / 16777216.0f);
    }

    public void AddBloodDecalForSoldier(BattleWorld world, int defenderSid, Vector2 splatterDir, bool fatal)
    {
        if (!Active || world?.Kernel == null) return;
        var k = world.Kernel;
        if ((uint)defenderSid >= (uint)k.SoldierSlots) return;
        if (world.FogOfWarEnabled && k.FactionArr[defenderSid] != 0 && k.VisibilityTierArr[defenderSid] < 2)
            return;
        var posM = new Vector2(k.PosXArr[defenderSid], k.PosYArr[defenderSid]);
        AddBloodDecal(world, posM, fatal, splatterDir);
    }

    public void AddBloodDecal(BattleWorld world, Vector2 posM, bool fatal, Vector2? splatterDir = null)
    {
        if (!Active || _bloodBatch?.Multimesh == null || world?.Terrain == null) return;
        var terrain = world.Terrain;
        if (terrain != _lastDecalTerrainRef)
        {
            ClearDecals();
            _lastDecalTerrainRef = terrain;
        }
        float h = terrain.GetViewHeight(posM);
        bool onBridge = terrain.TryGetBridgeDeckHeight(posM, out float bridgeDeckY) && bridgeDeckY > h;
        if (onBridge) h = bridgeDeckY;
        if (world.Fortresses != null && !world.Fortresses.IsEmpty())
            h = MathF.Max(h, world.Fortresses.GetEffectiveHeight(posM, h));
        float wd = onBridge ? 0.0f : terrain.GetWaterDepth(posM);
        bool inWater = wd > TerrainField.ShallowWaterMin && !terrain.RiverFrozen;

        var g = onBridge ? Vector2.Zero : terrain.GetGradient(posM);
        var up = new Vector3(-g.X, 1.0f, -g.Y).Normalized();
        float yaw;
        if (splatterDir.HasValue && splatterDir.Value.LengthSquared() > 0.0001f)
            yaw = MathF.Atan2(splatterDir.Value.Y, splatterDir.Value.X) + (DecalHash01(_bloodCursor, 5, 19) - 0.5f) * 0.45f;
        else
            yaw = DecalHash01((int)(posM.X * 19.0f) + _bloodCursor, (int)(posM.Y * 23.0f), 911) * MathF.Tau;
        var fwd = new Vector3(MathF.Cos(yaw), 0.0f, MathF.Sin(yaw));
        var right = fwd.Cross(up);
        if (right.LengthSquared() < 0.001f) right = Vector3.Right;
        else right = right.Normalized();
        fwd = up.Cross(right).Normalized();

        float rBase = fatal
            ? (1.10f + DecalHash01(_bloodCursor, 3, 41) * 0.58f)
            : (0.62f + DecalHash01(_bloodCursor, 7, 41) * 0.34f);
        if (inWater) rBase *= 1.48f;
        float elong = inWater ? 1.40f : (1.05f + DecalHash01(_bloodCursor, 11, 41) * 0.34f);
        if (inWater)
        {
            var flow = terrain.GetWaterFlow(posM);
            if (flow.LengthSquared() > 0.001f)
            {
                fwd = new Vector3(flow.X, 0.0f, flow.Y).Normalized();
                right = fwd.Cross(Vector3.Up).Normalized();
                up = Vector3.Up;
            }
        }
        var basis = new Basis(fwd * (rBase * elong), up, right * rBase);
        float y = inWater ? (terrain.GetWaterSurfaceHeight(posM) - 0.14f) : (h + 0.075f);
        if (inWater && terrain.FieldMode == TerrainField.Mode.FixedGrid)
            y = h - 0.72f;

        float seed = DecalHash01(_bloodCursor, (int)(posM.X * 13.0f), 719);
        float life = inWater ? (9.0f + seed * 4.5f) : (fatal ? (26.0f + seed * 12.0f) : (16.0f + seed * 7.0f));
        float intensity = fatal ? 1.05f : 0.78f;
        float dNorm = Math.Clamp(wd / 1.8f, 0.0f, 1.0f);

        int slot = _bloodCursor;
        _bloodCursor = (_bloodCursor + 1) % MaxBloodDecals;
        _bloodCount = Math.Min(MaxBloodDecals, _bloodCount + 1);
        var mm = _bloodBatch.Multimesh;
        mm.SetInstanceTransform(slot, new Transform3D(basis, new Vector3(posM.X, y, posM.Y)));
        mm.SetInstanceColor(slot, new Color(1.0f, 1.0f, dNorm, inWater ? 1.0f : 0.0f));
        mm.SetInstanceCustomData(slot, new Color(world.SimTime, life, seed, intensity));
        mm.VisibleInstanceCount = _bloodCount;
    }

    public void OnCombatImpact(BattleWorld world, int attSid, int defSid, int flags)
    {
        if (!Active || _combatVfxBatch?.Multimesh == null || world?.Kernel == null) return;
        var k = world.Kernel;
        if ((uint)attSid >= (uint)k.SoldierSlots || (uint)defSid >= (uint)k.SoldierSlots) return;
        if (world.FogOfWarEnabled && k.FactionArr[attSid] != 0 && k.FactionArr[defSid] != 0
            && k.VisibilityTierArr[attSid] < 2 && k.VisibilityTierArr[defSid] < 2)
            return;

        var aPos = new Vector2(k.PosXArr[attSid], k.PosYArr[attSid]);
        var dPos = new Vector2(k.PosXArr[defSid], k.PosYArr[defSid]);
        var dir = dPos - aPos;
        dir = dir.LengthSquared() > 1e-4f ? dir.Normalized() : Vector2.FromAngle(k.FacingArr[attSid]);
        var mid = (aPos + dPos) * 0.5f;

        var terrain = world.Terrain;
        if (terrain != null && terrain != _lastDecalTerrainRef)
        {
            ClearDecals();
            _lastDecalTerrainRef = terrain;
        }
        float h = terrain != null ? terrain.GetViewHeight(mid) : 0.0f;
        if (terrain != null && terrain.TryGetBridgeDeckHeight(mid, out float by)) h = MathF.Max(h, by);
        if (world.Fortresses != null && !world.Fortresses.IsEmpty())
            h = MathF.Max(h, world.Fortresses.GetEffectiveHeight(mid, h));

        float now = world.SimTime;
        bool shield = (flags & (int)BattleWorld.MeleeImpact.Shield) != 0;
        bool charge = (flags & (int)BattleWorld.MeleeImpact.Charge) != 0;
        bool heavy = (flags & (int)BattleWorld.MeleeImpact.Heavy) != 0;
        float h0 = DecalHash01(attSid, defSid, world.TickCount);
        float yaw = MathF.Atan2(dir.Y, dir.X);

        if (charge)
        {
            // Bold cavalry charge shockwave arc + kinetic forward streaks!
            float diam = 3.2f + h0 * 1.1f;
            StampCombatVfx3D(mid + dir * 0.25f, h + 0.92f, yaw, diam, diam, new Color(0.97f, 0.94f, 0.86f, 0.90f), now, 0.22f, 1.0f, 0.0f);
            for (int i = 0; i < 4; i++)
            {
                float r1 = DecalHash01(attSid + i * 17, defSid, world.TickCount + 3);
                float a = yaw + (r1 - 0.5f) * 1.75f;
                var sp = mid + new Vector2(MathF.Cos(a), MathF.Sin(a)) * 0.45f;
                StampCombatVfx3D(sp, h + 0.88f, a, 0.85f, 0.30f, new Color(1.0f, 0.93f, 0.78f, 0.88f), now, 0.18f, 2.0f, 1.35f + r1 * 0.9f);
            }
            return;
        }

        // Melee slash crescent arc (white-hot edge + golden sweep + bronze rim)
        if (heavy || h0 < 0.78f)
        {
            float diam = (heavy ? 2.45f : 1.95f) + h0 * 0.45f;
            float flip = DecalHash01(attSid, defSid, world.TickCount + 11) < 0.5f ? -1.0f : 1.0f;
            StampCombatVfx3D(aPos + dir * 0.52f, h + 0.86f, yaw, diam, diam, new Color(1.0f, 0.96f, 0.86f, 0.96f), now, heavy ? 0.19f : 0.15f, 0.0f, flip);
            if (!shield)
            {
                StampCombatVfx3D(mid, h + 0.92f, 0.0f, 0.85f, 0.85f, new Color(0.98f, 0.76f, 0.28f, 0.92f), now, 0.11f, 5.0f, h0 * MathF.Tau);
            }
        }

        if (shield)
        {
            var clash = dPos + Vector2.FromAngle(k.FacingArr[defSid]) * 0.35f;
            StampCombatVfx3D(clash, h + 0.92f, 0.0f, 1.35f, 1.35f, new Color(0.96f, 0.64f, 0.20f, 0.98f), now, 0.12f, 5.0f, h0 * MathF.Tau);
            float baseAng = MathF.Atan2(-dir.Y, -dir.X);
            for (int i = 0; i < 5; i++)
            {
                float r1 = DecalHash01(defSid + i * 29, attSid, world.TickCount + 7);
                float side = (i & 1) == 0 ? 1.0f : -1.0f;
                float a = baseAng + side * (0.45f + r1 * 1.10f);
                var col = new Color(0.87f, 0.36f, 0.10f, 0.96f).Lerp(new Color(1.0f, 0.62f, 0.16f, 0.96f), r1);
                StampCombatVfx3D(clash, h + 0.90f, a, 0.95f + r1 * 0.35f, 0.30f, col, now, 0.18f + r1 * 0.07f, 2.0f, 2.0f + r1 * 1.4f);
            }
        }
    }

    private void StampCombatVfx3D(Vector2 posM, float y, float yaw, float scaleX, float scaleZ, Color col, float now, float life, float kind, float extra)
    {
        var mm = _combatVfxBatch.Multimesh;
        int slot = _combatVfxCursor;
        _combatVfxCursor = (_combatVfxCursor + 1) % MaxCombatVfx;
        _combatVfxCount = Math.Min(MaxCombatVfx, _combatVfxCount + 1);
        var fwd = new Vector3(MathF.Cos(yaw), 0.0f, MathF.Sin(yaw));
        var right = new Vector3(-MathF.Sin(yaw), 0.0f, MathF.Cos(yaw));
        var basis = new Basis(fwd * scaleX, Vector3.Up, right * scaleZ);
        mm.SetInstanceTransform(slot, new Transform3D(basis, new Vector3(posM.X, y, posM.Y)));
        mm.SetInstanceColor(slot, col);
        mm.SetInstanceCustomData(slot, new Color(now, life, kind, extra));
        mm.VisibleInstanceCount = _combatVfxCount;
    }

    private void SyncGroundDecals(BattleWorld world)
    {
        var terrain = world.Terrain;
        if (terrain == null || _hoofBatch?.Multimesh == null) return;
        if (terrain != _lastDecalTerrainRef)
        {
            ClearDecals();
            _lastDecalTerrainRef = terrain;
        }
        var k = world.Kernel;
        var mm = _hoofBatch.Multimesh;
        bool hasForts = world.Fortresses != null && !world.Fortresses.IsEmpty();
        float simTime = world.SimTime;
        const int maxActiveTrailSlots = 12; // ~26-34m persistent trail behind each moving unit, then smoothly retires from tail!

        foreach (var sq in world.Squads)
        {
            if (!sq.SimActive || sq.IdleSleep || sq.SoldierIds.Count == 0) continue;
            bool isCav = sq.UnitType == UnitDefs.Cavalry;
            int stride = isCav ? 2 : 5;
            for (int si = 0; si < sq.SoldierIds.Count; si += stride)
            {
                int sid = sq.SoldierIds[si];
                if (k.AliveArr[sid] == 0) continue;
                float vx = k.VelXArr[sid], vy = k.VelYArr[sid];
                if (vx * vx + vy * vy < 0.65f) continue;

                var pos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                if (terrain.GetWaterDepth(pos) > TerrainField.ShallowWaterMin && !terrain.RiverFrozen) continue;
                if (hasForts && world.Fortresses.IsOnWallTop(pos)) continue;

                float minStep = isCav ? 2.2f : 2.9f;
                Queue<int> qSlots;
                if (_hoofTrackers.TryGetValue(sid, out var tr))
                {
                    float moved = pos.DistanceTo(tr.LastPos);
                    if (moved < minStep) continue;
                    bool circling = tr.TrailAccum > 26.0f && pos.DistanceSquaredTo(sq.AnchorPos) < 16.0f;
                    int statCount = circling ? tr.StationaryCount + 1 : 0;
                    if (statCount > 6) continue;
                    qSlots = tr.Slots;
                    _hoofTrackers[sid] = (pos, MathF.Min(tr.TrailAccum + moved, 60.0f), statCount, qSlots);
                }
                else
                {
                    qSlots = new Queue<int>(maxActiveTrailSlots + 2);
                    _hoofTrackers[sid] = (pos, 0.0f, 0, qSlots);
                }

                float h = terrain.GetViewHeight(pos);
                var g = terrain.GetGradient(pos);
                var up = new Vector3(-g.X, 1.0f, -g.Y).Normalized();
                float ang = MathF.Atan2(vy, vx);
                var fwd = new Vector3(MathF.Cos(ang), 0.0f, MathF.Sin(ang));
                var right = fwd.Cross(up);
                if (right.LengthSquared() < 0.001f) right = Vector3.Right;
                else right = right.Normalized();
                fwd = up.Cross(right).Normalized();

                bool isCharge = isCav && (k.ChargeLevelArr[sid] >= 0.45f || sq.Sprint);
                float kind = isCav ? (isCharge ? 2.0f : 0.0f) : 1.0f;
                float lenX = isCav ? 1.15f : 0.95f;
                float widZ = isCav ? 0.62f : 0.52f;
                // Plane UV +X maps along local +X = forward motion vector so horseshoe toes point forward!
                var basis = new Basis(fwd * lenX, up, right * widZ);
                var col = _currentSeasonSnow > 0.35f
                    ? new Color(0.56f, 0.60f, 0.66f, 1.0f)
                    : new Color(0.28f, 0.22f, 0.15f, 1.0f);

                int slot = _hoofCursor;
                _hoofCursor = (_hoofCursor + 1) % MaxHoofDecals;
                _hoofCount = Math.Min(MaxHoofDecals, _hoofCount + 1);
                float seed = DecalHash01(sid, slot, 577);
                mm.SetInstanceTransform(slot, new Transform3D(basis, new Vector3(pos.X, h + 0.055f, pos.Y)));
                mm.SetInstanceColor(slot, col);
                // retire_time = -1.0 means stay persistent until pushed off the tail of this soldier's trail!
                mm.SetInstanceCustomData(slot, new Color(-1.0f, 4.5f, kind, seed));

                qSlots.Enqueue(slot);
                while (qSlots.Count > maxActiveTrailSlots)
                {
                    int oldSlot = qSlots.Dequeue();
                    var prevCustom = mm.GetInstanceCustomData(oldSlot);
                    if (prevCustom.R < 0.0f)
                        mm.SetInstanceCustomData(oldSlot, new Color(simTime, 4.5f, prevCustom.B, prevCustom.A));
                }
            }
        }
        mm.VisibleInstanceCount = _hoofCount;
    }

    private void SyncRoadMaskTexture(BattleWorld world, TerrainLayer terrainLayer, Vector2 centerM)
    {
        var terrain = world.Terrain;
        if (terrain == null || terrain.IsFlat || terrainLayer == null || terrainLayer.ChunkNodes.Count == 0)
        {
            _terrainMat?.SetShaderParameter("has_road_tex", false);
            return;
        }

        float snapX = MathF.Floor((centerM.X - RoadTexSpanM * 0.5f) / RoadTexSnapM) * RoadTexSnapM;
        float snapZ = MathF.Floor((centerM.Y - RoadTexSpanM * 0.5f) / RoadTexSnapM) * RoadTexSnapM;
        var origin = new Vector2(snapX, snapZ);

        int chunkCount = terrainLayer.ChunkNodes.Count;
        bool dirty = terrain != _lastRoadTerrainRef
            || terrainLayer.RoadsChanged
            || chunkCount != _lastRoadChunkCount
            || float.IsNaN(_lastRoadOriginM.X)
            || origin.DistanceSquaredTo(_lastRoadOriginM) >= RoadTexSnapM * RoadTexSnapM * 0.5f;
        if (!dirty) return;

        _lastRoadTerrainRef = terrain;
        _lastRoadChunkCount = chunkCount;
        _lastRoadOriginM = origin;

        Parallel.For(0, RoadTexRes, rz =>
        {
            float wz = origin.Y + (rz + 0.5f) * RoadTexPixelM;
            int off = rz * RoadTexRes;
            for (int cx = 0; cx < RoadTexRes; cx++)
            {
                float wx = origin.X + (cx + 0.5f) * RoadTexPixelM;
                float rv = terrainLayer.SampleLoadedRoadField(new Vector2(wx, wz));
                _roadTexBytes[off + cx] = ToByte(rv);
            }
        });
        _roadTexImg.SetData(RoadTexRes, RoadTexRes, false, Image.Format.L8, _roadTexBytes);
        _roadTex.Update(_roadTexImg);
        _terrainMat.SetShaderParameter("road_origin_xz", origin);
        _terrainMat.SetShaderParameter("road_size_xz", new Vector2(RoadTexSpanM, RoadTexSpanM));
        _terrainMat.SetShaderParameter("has_road_tex", true);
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
        _colors = new Color[vCount];
        _uv2 = new Vector2[vCount];
        _indices = new int[qCount * 6];
        _maskBytes = new byte[vCount * 4];
        _maskImg = Image.CreateEmpty(gridN, gridN, false, Image.Format.Rgba8);
        _maskTex = ImageTexture.CreateFromImage(_maskImg);
        _heightBytes = new byte[vCount * sizeof(float)];
        _heightImg = Image.CreateEmpty(gridN, gridN, false, Image.Format.Rf);
        _heightTex = ImageTexture.CreateFromImage(_heightImg);
        _waterSurfY = new float[vCount];
        _waterFlowArr = new Vector2[vCount];
        _waterNearArr = new bool[vCount];
        _waterSdfArr = new float[vCount];
        _waterTerrainSlopeArr = new float[vCount];
        _waterFallArr = new float[vCount];
        _waterSplashArr = new float[vCount];
        _waterRemap = new int[vCount];
    }

    private bool SyncTerrainAndRocks(BattleWorld world, TerrainLayer terrainLayer, Vector2 centerM, Vector2 halfSizeM)
    {
        var terrain = world.Terrain;
        if (terrain == null) return false;
        terrain.PumpAsyncPrewarm();

        float neededHalf = MathF.Min(235.0f, MathF.Max(halfSizeM.X, halfSizeM.Y) + TerrainMarginM);
        bool firstInit = terrain != _lastTerrainRef || float.IsNaN(_lastTerrainCenter.X);
        bool chunkArrived = _terrainHasPendingChunks && terrain.ChunkVersion != _lastTerrainChunkVer;
        bool terrainChanged = firstInit || chunkArrived || world.LandformVersion != _lastLandformVer
            || world.StructureVersion != _lastStructureVer || (terrainLayer != null && terrainLayer.RoadsChanged);
        bool movedFar = firstInit
            || centerM.DistanceSquaredTo(_lastTerrainCenter) > TerrainRebuildShiftM * TerrainRebuildShiftM
            || MathF.Abs(neededHalf - _lastTerrainHalfSpan) > 28.0f;

        if (!terrainChanged && !movedFar) return false;

        _lastTerrainRef = terrain;
        _lastLandformVer = world.LandformVersion;
        _lastTerrainChunkVer = terrain.ChunkVersion;
        _lastTerrainCenter = centerM;
        _lastTerrainHalfSpan = neededHalf;

        if (terrain.IsFlat)
        {
            float s = MathF.Max(neededHalf * 2.6f, 520.0f);
            _terrainMesh.Mesh = new PlaneMesh { Size = new Vector2(s, s), SubdivideWidth = 1, SubdivideDepth = 1 };
            _terrainMesh.Position = new Vector3(centerM.X, 0.0f, centerM.Y);
            _terrainMat?.SetShaderParameter("surface_mask_tex", _flatMaskTex);
            _terrainMat?.SetShaderParameter("window_origin_xz", centerM - Vector2.One * (s * 0.5f));
            _terrainMat?.SetShaderParameter("window_size_xz", Vector2.One * s);
            _waterMesh.Visible = false;
            _boulderBatch.Multimesh.VisibleInstanceCount = 0;
            _shrubBatch.Multimesh.VisibleInstanceCount = 0;
            ActiveBoulderCount = 0;
            ActiveShrubCount = 0;
            _terrainHasPendingChunks = false;
            return true;
        }

        _fortFlatBounds.Clear();
        _terrainForts.Clear();
        _villageCenters.Clear();
        // Filter once before parallel sampling, not once per vertex across the whole world.
        float extent = neededHalf + 36;
        var meshBounds = new Rect2(centerM - Vector2.One * extent, Vector2.One * (2 * extent));
        if (world.Fortresses != null)
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (!meshBounds.Intersects(f.Bounds)) continue;
                _terrainForts.Add(f);
                _fortFlatBounds.Add(f.Bounds.Grow(4.0f));
            }
        if (world.Villages != null)
            foreach (var v in world.Villages.Villages)
                if (meshBounds.HasPoint(v.Center)) _villageCenters.Add(v.Center);

        float step = neededHalf > 165.0f ? 3.2f : TerrainStepM;
        int baseGx = (int)MathF.Floor((centerM.X - neededHalf) / step);
        int baseGz = (int)MathF.Floor((centerM.Y - neededHalf) / step);
        int cols = Math.Clamp((int)MathF.Ceiling((neededHalf * 2.0f) / step) + 1, 8, 160);
        int rows = cols;
        EnsureTerrainBuffers(cols);

        // Keep initial load crisp synchronously, and during live camera panning stream any missing outer chunks
        // asynchronously in the background (1-2 frame continuous macro-mountain fallback -> zero green trenches AND zero pan stutter!).
        if (terrain.FieldMode == TerrainField.Mode.InfiniteStream)
        {
            var loC = TerrainField.WorldToChunkCoord(new Vector2(baseGx * step, baseGz * step));
            var hiC = TerrainField.WorldToChunkCoord(new Vector2((baseGx + cols - 1) * step, (baseGz + rows - 1) * step));
            _missingTerrainChunks.Clear();
            for (int cy = loC.Y; cy <= hiC.Y; cy++)
                for (int cx = loC.X; cx <= hiC.X; cx++)
                {
                    var cc = new Vector2I(cx, cy);
                    if (!terrain.Chunks.ContainsKey(cc)) _missingTerrainChunks.Add(cc);
                }
            if (_missingTerrainChunks.Count > 0)
            {
                if (firstInit)
                {
                    terrain.PrewarmChunksParallel(_missingTerrainChunks);
                    _lastTerrainChunkVer = terrain.ChunkVersion;
                }
                else
                {
                    terrain.RequestAsyncPrewarm(_missingTerrainChunks);
                }
            }
        }

        bool isFixedGrid = terrain.FieldMode == TerrainField.Mode.FixedGrid;
        var fortsList = _terrainForts;
        int anyWaterFlag = 0;
        int missingChunkFlag = 0;

        Parallel.For(0, rows, rz =>
        {
            int gz = baseGz + rz;
            float wz = gz * step;
            int rowBase = rz * cols;
            bool rowWater = false;
            bool rowMissing = false;
            for (int cx = 0; cx < cols; cx++)
            {
                int vi = rowBase + cx;
                int mOff = vi * 4;
                int gx = baseGx + cx;
                float wx = gx * step;
                var p = new Vector2(wx, wz);

                if (!terrain.TrySampleRenderVertexThreadSafe(p, out float h, out var g, out float waterDepth, out float riverSdf, out float surfSample, out var waterFlow))
                    rowMissing = true;
                float slope = g.Length();

                float waterNorm = waterDepth > 0.005f
                    ? Math.Clamp(0.18f + waterDepth * 0.45f, 0.18f, 1.0f)
                    : Math.Clamp((2.0f - riverSdf) * 0.08f, 0.0f, 0.15f);

                bool isFord = waterDepth > TerrainField.ShallowWaterMin && (terrain.RiverFrozen || waterDepth <= TerrainField.DeepWaterDepth);
                // Keep water mesh tightly bounded around the real channel (<=1.9m margin) so mountain cliff
                // drop-offs outside a hillside creek never spawn stray water quads in mid-air!
                bool nearWater = waterDepth > 0.005f || riverSdf < 1.9f;
                if (nearWater) rowWater = true;

                float bedCarve = 0.0f;
                float surfY;
                if (isFixedGrid)
                {
                    if (waterDepth > 0.005f)
                    {
                        float subDepth = isFord
                            ? Math.Clamp(0.24f + waterDepth * 0.55f, 0.26f, 0.54f)
                            : Math.Clamp(0.52f + waterDepth * 1.15f, 0.80f, 2.55f);
                        bedCarve = 0.78f + subDepth;
                    }
                    else if (riverSdf < 2.8f)
                    {
                        bedCarve = (1.0f - SmoothStep(0.0f, 2.8f, riverSdf)) * 0.78f;
                    }
                    surfY = h - 0.78f;
                }
                else
                {
                    // Stage 5.0 1:1 alignment: 3D water sits on authoritative WaterSurfaceH.
                    // Ensure wet creek beds stay cleanly below surfY even at coarse 3.2m zoom-out LOD or steep slopes
                    // so terrain triangles never poke through narrow streams!
                    surfY = surfSample;
                    if (waterDepth > 0.01f)
                    {
                        float minClear = (step > 2.2f ? 0.42f : 0.26f) + SmoothStep(0.25f, 0.75f, slope) * 0.22f;
                        float desiredBed = surfY - MathF.Max(waterDepth, minClear);
                        if (h > desiredBed) bedCarve = h - desiredBed;
                    }
                }

                _waterSurfY[vi] = surfY;
                _waterFlowArr[vi] = nearWater ? waterFlow : Vector2.Zero;
                _waterNearArr[vi] = nearWater;
                _waterSdfArr[vi] = riverSdf;
                _waterTerrainSlopeArr[vi] = slope;

                bool inCourt = false;
                if (fortsList.Count != 0)
                {
                    for (int fi = 0; fi < fortsList.Count; fi++)
                    {
                        var fort = fortsList[fi];
                        if (!fort.IsCamp && fort.Bounds.HasPoint(p) && fort.ContainsInterior(p))
                        {
                            inCourt = true;
                            break;
                        }
                    }
                }

                float roadMask = 0.0f;
                if (terrainLayer != null && waterDepth < 0.05f && !inCourt)
                {
                    if (terrainLayer.IsOnLoadedRoad(p, 0.25f)) roadMask = 1.0f;
                    else if (terrainLayer.IsOnLoadedRoad(p, 1.35f)) roadMask = 0.45f;
                }

                float rockMask = EvalRockMaskFast(terrainLayer, p, h, slope, waterDepth, riverSdf);
                float baseMeshY = h - bedCarve;

                _heights[vi] = baseMeshY;
                _verts[vi] = new Vector3(wx, baseMeshY, wz);
                _norms[vi] = new Vector3(-g.X, 1.0f, -g.Y).Normalized();
                _colors[vi] = new Color(rockMask, 0.5f, 0.96f, 1.0f);
                float nearRiverMask = waterDepth > 0.005f ? 1.0f : (1.0f - SmoothStep(1.2f, 4.2f, MathF.Max(0.0f, riverSdf)));
                _uv2[vi] = new Vector2(surfY - baseMeshY, nearRiverMask);

                _maskBytes[mOff] = ToByte(rockMask);
                _maskBytes[mOff + 1] = ToByte(roadMask);
                _maskBytes[mOff + 2] = ToByte(waterNorm);
                _maskBytes[mOff + 3] = ToByte(inCourt ? 0.0f : (isFord ? 1.0f : 0.5f));
            }
            if (rowWater) System.Threading.Interlocked.Exchange(ref anyWaterFlag, 1);
            if (rowMissing) System.Threading.Interlocked.Exchange(ref missingChunkFlag, 1);
        });
        bool anyWater = anyWaterFlag != 0;
        _terrainHasPendingChunks = missingChunkFlag != 0;

        // Recompute carved riverbank normals so recessed FixedGrid/stream channels shade with true 3D bank relief
        if (anyWater)
        {
            float inv2Step = 0.5f / step;
            for (int rz = 1; rz < rows - 1; rz++)
            {
                int row = rz * cols;
                for (int cx = 1; cx < cols - 1; cx++)
                {
                    int idx = row + cx;
                    if (!_waterNearArr[idx]) continue;
                    float dx = (_heights[idx + 1] - _heights[idx - 1]) * inv2Step;
                    float dz = (_heights[idx + cols] - _heights[idx - cols]) * inv2Step;
                    _norms[idx] = new Vector3(-dx, 1.0f, -dz).Normalized();
                }
            }
        }

        _maskImg.SetData(cols, rows, false, Image.Format.Rgba8, _maskBytes);
        _maskTex.Update(_maskImg);
        Buffer.BlockCopy(_heights, 0, _heightBytes, 0, cols * rows * sizeof(float));
        _heightImg.SetData(cols, rows, false, Image.Format.Rf, _heightBytes);
        _heightTex.Update(_heightImg);
        _terrainMat.SetShaderParameter("surface_mask_tex", _maskTex);
        _terrainMat.SetShaderParameter("window_height_tex", _heightTex);
        _terrainMat.SetShaderParameter("has_height_tex", true);
        _terrainMat.SetShaderParameter("window_origin_xz", new Vector2(baseGx * step, baseGz * step));
        _terrainMat.SetShaderParameter("window_size_xz", new Vector2((cols - 1) * step, (rows - 1) * step));
        _terrainMat.SetShaderParameter("window_grid_dims", new Vector2(cols, rows));
        _terrainMat.SetShaderParameter("window_step", step);
        _terrainMat.SetShaderParameter("facet_seed", terrain.WorldGen?.SeedValue ?? 303);

        // Cavity AO + convex ridge curvature pass (packed into Color.G = curvature, Color.B = cavity AO)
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
                float lap = hC - 0.25f * (hL + hR + hU + hD);
                float curv = Math.Clamp(0.5f + lap * 0.24f, 0.0f, 1.0f);
                float ao = Math.Clamp(0.96f + lap * 0.14f, 0.80f, 1.05f);
                _colors[idx] = new Color(_colors[idx].R, curv, ao, 1.0f);
            }
        }

        int ii = 0;
        for (int rz = 0; rz < rows - 1; rz++)
        {
            int row0 = rz * cols;
            int row1 = (rz + 1) * cols;
            for (int cx = 0; cx < cols - 1; cx++)
            {
                int i00 = row0 + cx, i10 = i00 + 1, i01 = row1 + cx, i11 = i01 + 1;
                // On any quad touching a river/creek, ALWAYS split along the LOWER diagonal (channel thalweg)
                // so diagonal streams NEVER get bridged bank-to-bank by high dry-bank triangles ("ice-cube tray dams")!
                bool touchesWater = _waterNearArr[i00] || _waterNearArr[i10] || _waterNearArr[i01] || _waterNearArr[i11];
                bool flip = touchesWater
                    ? (_heights[i10] + _heights[i01]) < (_heights[i00] + _heights[i11])
                    : MathF.Abs(_heights[i10] - _heights[i01]) < MathF.Abs(_heights[i00] - _heights[i11]);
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
        arrays[(int)Mesh.ArrayType.TexUV2] = _uv2;
        arrays[(int)Mesh.ArrayType.Index] = _indices;

        var freshTerrainMesh = new ArrayMesh();
        freshTerrainMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        _terrainArrayMesh = freshTerrainMesh;
        _terrainMesh.Mesh = _terrainArrayMesh;
        _terrainMesh.Position = Vector3.Zero;

        // Separate transparent 3D optical river surface mesh suspended over carved riverbed!
        if (anyWater) SyncWaterDepthMap(terrain, centerM);
        SyncOpticalWaterMesh(anyWater, cols, rows, step);

        SyncMicroProps(terrain, terrainLayer, centerM, MathF.Min(neededHalf, 165.0f));
        return true;
    }

    // Sample optical depth on the world grid, never on the camera-dependent triangles.
    // This runs only on terrain rebuilds. A missing chunk stays dry until async prewarm
    // installs it and triggers the next mesh update.
    private void SyncWaterDepthMap(TerrainField terrain, Vector2 center)
    {
        bool streamed = terrain.FieldMode == TerrainField.Mode.InfiniteStream;
        int width = streamed ? WaterDepthSide : terrain.Width;
        int height = streamed ? WaterDepthSide : terrain.Height;
        float cell = streamed ? TerrainField.ChunkCellSize : terrain.CellSize;
        Vector2 origin = streamed ? ((center / cell).Floor() - Vector2.One * (WaterDepthSide / 2)) * cell
                                  : terrain.Origin;

        if (_waterDepthImage == null || _waterDepthImage.GetWidth() != width || _waterDepthImage.GetHeight() != height)
        {
            // Rg8: R = world-space optical depth, G = world-space continuous RiverSdf (0.5 = exact shoreline!)
            // Locks BOTH river depth bands AND river silhouette/shoreline strictly to the 2.0m world grid
            // so zooming/panning NEVER changes river width, pattern, or pokes floating slabs out of cliffs!
            _waterDepthBytes = new byte[width * height * 2];
            _waterDepthImage = Image.CreateEmpty(width, height, false, Image.Format.Rg8);
            _waterDepthTexture = ImageTexture.CreateFromImage(_waterDepthImage);
            _waterMat.SetShaderParameter("channel_depth_tex", _waterDepthTexture);
        }

        if (streamed)
        {
            Array.Clear(_waterDepthBytes);
            const int stride = TerrainField.ChunkGridN - 1; // adjacent chunks share the last row and column
            var first = TerrainField.WorldToChunkCoord(origin);
            var last = TerrainField.WorldToChunkCoord(origin + Vector2.One * ((WaterDepthSide - 1) * cell));
            for (int cz = first.Y; cz <= last.Y; cz++)
            for (int cx = first.X; cx <= last.X; cx++)
            {
                if (!terrain.Chunks.TryGetValue(new Vector2I(cx, cz), out var chunk)) continue;
                var offset = (Vector2I)((chunk.Origin - origin) / cell);
                int left = Math.Max(0, -offset.X), right = Math.Min(stride, width - offset.X);
                int bottom = Math.Min(stride, height - offset.Y);
                for (int z = Math.Max(0, -offset.Y); z < bottom; z++)
                {
                    int dstRow = (offset.Y + z) * width + offset.X;
                    int row = z * TerrainField.ChunkGridN;
                    int halo = (z + TerrainField.ChunkHaloPad) * chunk.HaloN + TerrainField.ChunkHaloPad;
                    for (int x = left; x < right; x++)
                    {
                        float sdf = chunk.RiverSdfHalo[halo + x];
                        // Widen only the optical shelf, keeping the actual depth for navigation.
                        float depth = MathF.Min(chunk.WaterDepthGrid[row + x], MathF.Max(0.0f, -sdf * 0.086f));
                        int bOff = (dstRow + x) * 2;
                        _waterDepthBytes[bOff] = ToByte(depth / WaterDepthRange);
                        // Pack -sdf / 6.0 + 0.5 -> 0.5 is EXACT shoreline (sdf==0), >0.5 inside river, <0.5 dry land/cliff!
                        _waterDepthBytes[bOff + 1] = ToByte(Math.Clamp(-sdf * (1.0f / 6.0f) + 0.5f, 0.0f, 1.0f));
                    }
                }
            }
        }
        else
        {
            for (int i = 0; i < width * height; i++)
            {
                float wd = terrain.WaterDepthGrid[i];
                int bOff = i * 2;
                _waterDepthBytes[bOff] = ToByte(wd / WaterDepthRange);
                _waterDepthBytes[bOff + 1] = ToByte(wd > 0.01f ? Math.Clamp(0.55f + wd * 0.42f, 0.55f, 1.0f) : 0.25f);
            }
        }

        _waterDepthImage.SetData(width, height, false, Image.Format.Rg8, _waterDepthBytes);
        _waterDepthTexture.Update(_waterDepthImage);
        _waterMat.SetShaderParameter("channel_grid", new Vector4(origin.X, origin.Y, cell, WaterDepthRange));
    }

    private void SyncOpticalWaterMesh(bool anyWater, int cols, int rows, float step)
    {
        if (!anyWater)
        {
            _waterMesh.Visible = false;
            return;
        }

        _waterVerts.Clear();
        _waterNorms.Clear();
        _waterCols.Clear();
        _waterIndices.Clear();
        int totalVerts = cols * rows;
        Array.Fill(_waterRemap, -1, 0, totalVerts);
        Array.Clear(_waterFallArr, 0, totalVerts);
        Array.Clear(_waterSplashArr, 0, totalVerts);

        // Pass 1: Compute true surface drop slope -> waterfall mask (0 on calm rivers/lakes, 0.2..1.0 on steep cascades!)
        bool anyWaterfall = false;
        for (int rz = 0; rz < rows; rz++)
        {
            int rowBase = rz * cols;
            for (int cx = 0; cx < cols; cx++)
            {
                int idx = rowBase + cx;
                if (!_waterNearArr[idx]) continue;
                float sy = _waterSurfY[idx];
                float syL = cx > 0 && _waterNearArr[idx - 1] ? _waterSurfY[idx - 1] : sy;
                float syR = cx < cols - 1 && _waterNearArr[idx + 1] ? _waterSurfY[idx + 1] : sy;
                float syU = rz > 0 && _waterNearArr[idx - cols] ? _waterSurfY[idx - cols] : sy;
                float syD = rz < rows - 1 && _waterNearArr[idx + cols] ? _waterSurfY[idx + cols] : sy;
                float spanX = (cx > 0 && _waterNearArr[idx - 1] ? 1.0f : 0.0f) + (cx < cols - 1 && _waterNearArr[idx + 1] ? 1.0f : 0.0f);
                float spanZ = (rz > 0 && _waterNearArr[idx - cols] ? 1.0f : 0.0f) + (rz < rows - 1 && _waterNearArr[idx + cols] ? 1.0f : 0.0f);
                float gX = spanX > 0.5f ? (syR - syL) / (spanX * step) : 0.0f;
                float gZ = spanZ > 0.5f ? (syD - syU) / (spanZ * step) : 0.0f;
                float rawSlope = MathF.Sqrt(gX * gX + gZ * gZ);
                // Check 3x3 neighborhood for active river flow (so bank vertices of a waterfall keep full fallT while still lakes remain 0!)
                bool hasFlow = _waterFlowArr[idx].LengthSquared() > 0.01f;
                if (!hasFlow)
                {
                    int fz0 = Math.Max(0, rz - 1), fz1 = Math.Min(rows - 1, rz + 1);
                    int fx0 = Math.Max(0, cx - 1), fx1 = Math.Min(cols - 1, cx + 1);
                    for (int nz = fz0; nz <= fz1 && !hasFlow; nz++)
                        for (int nx = fx0; nx <= fx1; nx++)
                            if (_waterFlowArr[nz * cols + nx].LengthSquared() > 0.01f) { hasFlow = true; break; }
                }
                float fallT = hasFlow ? SmoothStep(0.14f, 0.36f, rawSlope) : 0.0f;
                _waterFallArr[idx] = fallT;
                if (fallT > 0.15f) anyWaterfall = true;
            }
        }

        // Pass 2: Detect waterfall plunge pools (bottom of steep drops) for lively white splashing foam!
        if (anyWaterfall)
        {
            for (int rz = 0; rz < rows; rz++)
            {
                int rowBase = rz * cols;
                for (int cx = 0; cx < cols; cx++)
                {
                    int idx = rowBase + cx;
                    if (!_waterNearArr[idx]) continue;
                    float sy = _waterSurfY[idx];
                    float myFall = _waterFallArr[idx];
                    float bestSplash = 0.0f;
                    int rMinZ = Math.Max(0, rz - 3), rMaxZ = Math.Min(rows - 1, rz + 3);
                    int rMinX = Math.Max(0, cx - 3), rMaxX = Math.Min(cols - 1, cx + 3);
                    for (int nz = rMinZ; nz <= rMaxZ; nz++)
                    {
                        int nRow = nz * cols;
                        for (int nx = rMinX; nx <= rMaxX; nx++)
                        {
                            int nIdx = nRow + nx;
                            float nbFall = _waterFallArr[nIdx];
                            if (nbFall < 0.20f) continue;
                            float dropH = _waterSurfY[nIdx] - sy;
                            if (dropH < 0.28f) continue;
                            float distM = MathF.Sqrt((nx - cx) * (nx - cx) + (nz - rz) * (nz - rz)) * step;
                            float distW = 1.0f - SmoothStep(step * 0.7f, step * 3.4f, distM);
                            float dropW = SmoothStep(0.28f, 1.35f, dropH);
                            float landingW = 1.0f - myFall * 0.45f;
                            float s = nbFall * dropW * distW * landingW;
                            if (s > bestSplash) bestSplash = s;
                        }
                    }
                    _waterSplashArr[idx] = Math.Clamp(bestSplash * 1.45f, 0.0f, 1.0f);
                }
            }
        }

        int GetOrAddWaterVert(int gridIdx)
        {
            int mapped = _waterRemap[gridIdx];
            if (mapped >= 0) return mapped;
            mapped = _waterVerts.Count;
            _waterRemap[gridIdx] = mapped;

            var tv = _verts[gridIdx];
            float fallT = _waterFallArr[gridIdx];
            float splashT = _waterSplashArr[gridIdx];
            float tSlope = _waterTerrainSlopeArr[gridIdx];
            // Lift steep falling waterfall sheets & mountainside creek surfaces slightly above diagonal rock triangles
            // (world-space RiverSdf in fragment shader strictly clips every pixel outside the real channel!)
            float slopeLift = _waterSdfArr[gridIdx] < 1.2f ? SmoothStep(0.28f, 0.72f, tSlope) * 0.14f : 0.0f;
            float sy = _waterSurfY[gridIdx] + fallT * 0.30f + splashT * 0.08f + slopeLift;
            _waterVerts.Add(new Vector3(tv.X, sy, tv.Z));
            // Use the current grid spacing so changing LOD keeps the same flow slope.
            int gx = gridIdx % cols;
            int gz = gridIdx / cols;
            float syL = gx > 0 && _waterNearArr[gridIdx - 1] ? _waterSurfY[gridIdx - 1] : sy;
            float syR = gx < cols - 1 && _waterNearArr[gridIdx + 1] ? _waterSurfY[gridIdx + 1] : sy;
            float syU = gz > 0 && _waterNearArr[gridIdx - cols] ? _waterSurfY[gridIdx - cols] : sy;
            float syD = gz < rows - 1 && _waterNearArr[gridIdx + cols] ? _waterSurfY[gridIdx + cols] : sy;
            float spanX = (gx > 0 && _waterNearArr[gridIdx - 1] ? 1.0f : 0.0f) + (gx < cols - 1 && _waterNearArr[gridIdx + 1] ? 1.0f : 0.0f);
            float spanZ = (gz > 0 && _waterNearArr[gridIdx - cols] ? 1.0f : 0.0f) + (gz < rows - 1 && _waterNearArr[gridIdx + cols] ? 1.0f : 0.0f);
            float gX = spanX > 0.5f ? (syR - syL) / (spanX * step) : 0.0f;
            float gZ = spanZ > 0.5f ? (syD - syU) / (spanZ * step) : 0.0f;
            float nClamp = fallT > 0.05f ? 0.85f : 0.35f;
            _waterNorms.Add(new Vector3(-Math.Clamp(gX, -nClamp, nClamp), 1.0f, -Math.Clamp(gZ, -nClamp, nClamp)).Normalized());
            // Normalize Manning flow vector before packing direction into COLOR.gb (zero clipping on fast rapids!)
            var fl = _waterFlowArr[gridIdx];
            float flLen = fl.Length();
            Vector2 flDir = flLen > 0.01f ? (fl / flLen) : Vector2.Zero;
            // On steep bank vertices with zero direct flow, borrow direction from water surface downhill gradient!
            if (flLen <= 0.01f && (fallT > 0.05f || splashT > 0.05f))
            {
                var gradDown = new Vector2(-gX, -gZ);
                if (gradDown.LengthSquared() > 0.0001f) flDir = gradDown.Normalized();
            }
            float fx = Math.Clamp(flDir.X * 0.5f + 0.5f, 0.0f, 1.0f);
            float fz = Math.Clamp(flDir.Y * 0.5f + 0.5f, 0.0f, 1.0f);
            _waterCols.Add(new Color(fallT, fx, fz, splashT));
            return mapped;
        }

        for (int rz = 0; rz < rows - 1; rz++)
        {
            int row0 = rz * cols;
            int row1 = (rz + 1) * cols;
            for (int cx = 0; cx < cols - 1; cx++)
            {
                int i00 = row0 + cx, i10 = i00 + 1, i01 = row1 + cx, i11 = i01 + 1;
                if (!_waterNearArr[i00] && !_waterNearArr[i10] && !_waterNearArr[i01] && !_waterNearArr[i11]) continue;

                int w00 = GetOrAddWaterVert(i00);
                int w10 = GetOrAddWaterVert(i10);
                int w01 = GetOrAddWaterVert(i01);
                int w11 = GetOrAddWaterVert(i11);
                _waterIndices.Add(w00); _waterIndices.Add(w10); _waterIndices.Add(w11);
                _waterIndices.Add(w00); _waterIndices.Add(w11); _waterIndices.Add(w01);
            }
        }

        if (_waterIndices.Count == 0)
        {
            _waterMesh.Visible = false;
            return;
        }

        var wArrays = new Godot.Collections.Array();
        wArrays.Resize((int)Mesh.ArrayType.Max);
        wArrays[(int)Mesh.ArrayType.Vertex] = _waterVerts.ToArray();
        wArrays[(int)Mesh.ArrayType.Normal] = _waterNorms.ToArray();
        wArrays[(int)Mesh.ArrayType.Color] = _waterCols.ToArray();
        wArrays[(int)Mesh.ArrayType.Index] = _waterIndices.ToArray();

        var freshWaterMesh = new ArrayMesh();
        freshWaterMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, wArrays);
        _waterArrayMesh = freshWaterMesh;
        _waterMesh.Mesh = _waterArrayMesh;
        _waterMesh.Visible = true;
    }

    private float EvalRockMaskFast(TerrainLayer terrainLayer, Vector2 p, float h, float slope, float waterDepth, float riverSdf)
    {
        float edgeWarp = MathF.Sin(p.X * 0.068f + p.Y * 0.042f) * 0.055f + MathF.Cos(p.X * 0.039f - p.Y * 0.082f) * 0.045f;
        float slopeRock = SmoothStep(0.20f, 0.44f, slope + edgeWarp) * SmoothStep(4.5f, 8.8f, h);
        float peakRock = SmoothStep(12.5f, 18.0f, h + edgeWarp * 12.0f) * 0.92f;
        float rockMask = MathF.Max(slopeRock, peakRock);
        if (rockMask <= 0.001f) return 0.0f;
        if (waterDepth > 0.01f || riverSdf < 2.2f) return 0.0f;
        if (terrainLayer != null && terrainLayer.IsOnLoadedRoad(p, 2.4f)) return 0.0f;

        for (int fi = 0; fi < _fortFlatBounds.Count; fi++)
        {
            var b = _fortFlatBounds[fi];
            float dx = MathF.Max(MathF.Max(b.Position.X - p.X, 0.0f), p.X - b.End.X);
            float dy = MathF.Max(MathF.Max(b.Position.Y - p.Y, 0.0f), p.Y - b.End.Y);
            float d = MathF.Sqrt(dx * dx + dy * dy);
            if (d < 11.0f) rockMask *= SmoothStep(2.0f, 11.0f, d);
        }
        for (int vi2 = 0; vi2 < _villageCenters.Count; vi2++)
        {
            float d = p.DistanceTo(_villageCenters[vi2]);
            if (d < 26.0f) rockMask *= SmoothStep(13.0f, 26.0f, d);
        }
        return rockMask;
    }

    private bool IsBlockedForMicroPropFast(TerrainLayer terrainLayer, Vector2 p, float roadClearance)
    {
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

        const float bCell = 6.8f;
        int bx0 = (int)MathF.Floor((centerM.X - halfSpanM) / bCell);
        int bx1 = (int)MathF.Ceiling((centerM.X + halfSpanM) / bCell);
        int bz0 = (int)MathF.Floor((centerM.Y - halfSpanM) / bCell);
        int bz1 = (int)MathF.Ceiling((centerM.Y + halfSpanM) / bCell);

        for (int gz = bz0; gz <= bz1 && bCount < MaxBoulderProxies; gz++)
        {
            for (int gx = bx0; gx <= bx1 && bCount < MaxBoulderProxies; gx++)
            {
                float chance = Hash2D(gx, gz, 71);
                if (chance > 0.40f) continue;
                var p = new Vector2(
                    (gx + 0.5f) * bCell + (Hash2D(gx, gz, 13) - 0.5f) * (bCell * 0.78f),
                    (gz + 0.5f) * bCell + (Hash2D(gx, gz, 29) - 0.5f) * (bCell * 0.78f));
                if (!terrain.TrySampleRenderVertexThreadSafe(p, out float h, out var gB, out float wdB, out float rSdfB, out _, out _)) continue;
                float slope = gB.Length();
                // Keep land boulders strictly on steeper non-walkable crag margins so armies never march through them!
                bool cliffSkirt = (slope >= 0.48f && slope <= 0.82f && h >= 5.5f);
                if (!cliffSkirt || wdB > 0.01f || rSdfB < 2.2f || IsBlockedForMicroPropFast(terrainLayer, p, 2.2f)) continue;

                float rScale = Mathf.Lerp(0.55f, 1.48f, MathF.Pow(Hash2D(gx, gz, 43), 1.45f));
                float sx = rScale * Mathf.Lerp(0.85f, 1.32f, Hash2D(gx, gz, 53));
                float sz = rScale * Mathf.Lerp(0.82f, 1.26f, Hash2D(gx, gz, 61));
                float sy = rScale * Mathf.Lerp(0.55f, 0.92f, Hash2D(gx, gz, 67));
                var basis = new Basis(Vector3.Up, Hash2D(gx, gz, 79) * MathF.Tau)
                    * new Basis(Vector3.Right, (Hash2D(gx, gz, 83) - 0.5f) * 0.25f)
                    * Basis.FromScale(new Vector3(sx, sy, sz));
                bMm.SetInstanceTransform(bCount, new Transform3D(basis, new Vector3(p.X, h + sy * 0.26f, p.Y)));
                float tint = Mathf.Lerp(0.86f, 1.08f, Hash2D(gx, gz, 97));
                bMm.SetInstanceColor(bCount, new Color(tint, tint * 0.97f, tint * 0.92f, 1.0f));
                bCount++;
            }
        }

        // River V3 Sculpted Half-Submerged Low-Poly Faceted River Boulders (along banks & bends; skips fords & bridges!):
        // Because these sit in the opaque pass, river_translucent_v3.gdshader automatically wraps them in
        // Beer-Lambert submerged celadon fade + warm #DFDACB contact foam right at the waterline!
        bool isFixedMap = terrain.FieldMode == TerrainField.Mode.FixedGrid;
        const float rCell = 5.6f;
        int rx0 = (int)MathF.Floor((centerM.X - halfSpanM) / rCell);
        int rx1 = (int)MathF.Ceiling((centerM.X + halfSpanM) / rCell);
        int rz0 = (int)MathF.Floor((centerM.Y - halfSpanM) / rCell);
        int rz1 = (int)MathF.Ceiling((centerM.Y + halfSpanM) / rCell);
        for (int gz = rz0; gz <= rz1 && bCount < MaxBoulderProxies; gz++)
        {
            for (int gx = rx0; gx <= rx1 && bCount < MaxBoulderProxies; gx++)
            {
                if (Hash2D(gx, gz, 311) > 0.46f) continue;
                var p = new Vector2(
                    (gx + 0.5f) * rCell + (Hash2D(gx, gz, 313) - 0.5f) * (rCell * 0.80f),
                    (gz + 0.5f) * rCell + (Hash2D(gx, gz, 317) - 0.5f) * (rCell * 0.80f));
                if (!terrain.TrySampleRenderVertexThreadSafe(p, out float h, out _, out float wd, out float rDist, out float wsH, out _)) continue;
                if (terrain.TryGetBridgeDeckHeight(p, out _)) continue;
                bool isFordHere = wd > TerrainField.ShallowWaterMin && (terrain.RiverFrozen || wd <= TerrainField.DeepWaterDepth);
                bool isBankOrEdge = (wd > 0.04f && !isFordHere && wd < 1.25f) || (rDist >= -0.2f && rDist <= 1.6f);
                if (!isBankOrEdge) continue;

                float surfYHere = isFixedMap ? (h - 0.78f) : (wsH - 0.28f);
                float bedY = isFixedMap
                    ? h - (wd > 0.005f ? (0.78f + Math.Clamp(0.52f + wd * 1.15f, 0.80f, 2.55f)) : (1.0f - SmoothStep(0.0f, 2.8f, MathF.Max(0.0f, rDist))) * 0.78f)
                    : h - ((rDist < 2.6f ? (1.0f - SmoothStep(0.0f, 2.6f, MathF.Max(0.0f, rDist))) * 0.42f : 0.0f) + wd * 0.42f);

                bool halfSubmerged = Hash2D(gx, gz, 323) < 0.58f;
                float rScale = halfSubmerged
                    ? Mathf.Lerp(0.72f, 1.38f, Hash2D(gx, gz, 331))
                    : Mathf.Lerp(0.38f, 0.84f, Hash2D(gx, gz, 331));
                float sx = rScale * Mathf.Lerp(0.92f, 1.48f, Hash2D(gx, gz, 337));
                float sz = rScale * Mathf.Lerp(0.85f, 1.36f, Hash2D(gx, gz, 347));
                float sy = rScale * (halfSubmerged ? Mathf.Lerp(0.68f, 1.05f, Hash2D(gx, gz, 349)) : Mathf.Lerp(0.36f, 0.60f, Hash2D(gx, gz, 349)));
                float placeY = halfSubmerged ? (surfYHere - sy * 0.14f) : (bedY + sy * 0.28f);
                var basis = new Basis(Vector3.Up, Hash2D(gx, gz, 353) * MathF.Tau) * Basis.FromScale(new Vector3(sx, sy, sz));
                bMm.SetInstanceTransform(bCount, new Transform3D(basis, new Vector3(p.X, placeY, p.Y)));
                float wetShade = wd > 0.04f ? 0.72f : 0.84f;
                float tint = Mathf.Lerp(0.86f, 1.06f, Hash2D(gx, gz, 359)) * wetShade;
                bMm.SetInstanceColor(bCount, new Color(tint * 0.94f, tint * 0.93f, tint * 0.84f, 1.0f));
                bCount++;
            }
        }

        const float sCell = 9.5f;
        int sx0 = (int)MathF.Floor((centerM.X - halfSpanM) / sCell);
        int sx1 = (int)MathF.Ceiling((centerM.X + halfSpanM) / sCell);
        int sz0 = (int)MathF.Floor((centerM.Y - halfSpanM) / sCell);
        int sz1 = (int)MathF.Ceiling((centerM.Y + halfSpanM) / sCell);

        for (int gz = sz0; gz <= sz1 && sCount < MaxShrubProxies; gz++)
        {
            for (int gx = sx0; gx <= sx1 && sCount < MaxShrubProxies; gx++)
            {
                if (Hash2D(gx, gz, 113) > 0.22f) continue;
                var baseP = new Vector2(
                    (gx + 0.5f) * sCell + (Hash2D(gx, gz, 127) - 0.5f) * (sCell * 0.78f),
                    (gz + 0.5f) * sCell + (Hash2D(gx, gz, 131) - 0.5f) * (sCell * 0.78f));

                int clusterN = Hash2D(gx, gz, 163) < 0.45f ? 2 : 1;
                for (int k = 0; k < clusterN && sCount < MaxShrubProxies; k++)
                {
                    var p = k == 0 ? baseP : baseP + new Vector2(Hash2D(gx, gz, 173) - 0.5f, Hash2D(gx, gz, 179) - 0.5f) * 2.2f;
                    if (!terrain.TrySampleRenderVertexThreadSafe(p, out float h, out var gS, out float wdS, out float rSdfS, out _, out _)) continue;
                    float slope = gS.Length();
                    if (h < 0.45f || h > 10.5f || slope > 0.21f || wdS > 0.01f || rSdfS < 2.2f || IsBlockedForMicroPropFast(terrainLayer, p, 2.0f)) continue;

                    float rad = Mathf.Lerp(0.38f, 0.78f, Hash2D(gx + k * 7, gz, 137)) * (k == 0 ? 1.0f : 0.72f);
                    float tall = rad * Mathf.Lerp(0.55f, 0.80f, Hash2D(gx + k * 7, gz, 139));
                    var basis = new Basis(Vector3.Up, Hash2D(gx + k * 7, gz, 149) * MathF.Tau) * Basis.FromScale(new Vector3(rad, tall, rad));
                    sMm.SetInstanceTransform(sCount, new Transform3D(basis, new Vector3(p.X, h + tall * 0.30f, p.Y)));
                    float tone = Hash2D(gx + k * 7, gz, 151);
                    var col = ShrubPalette[(int)(tone * ShrubPalette.Length) % ShrubPalette.Length];
                    float v = 0.82f + 0.20f * Hash2D(gx + k * 7, gz, 157);
                    sMm.SetInstanceColor(sCount, new Color(col.R * v, col.G * v, col.B * v, tone));
                    sCount++;
                }
            }
        }

        bMm.VisibleInstanceCount = bCount;
        sMm.VisibleInstanceCount = sCount;
        ActiveBoulderCount = bCount;
        ActiveShrubCount = sCount;
    }

    private void SyncFortresses(BattleWorld world, Vector2 center, Vector2 halfSize)
    {
        var fsys = world.Fortresses;
        if (fsys == null) return;
        float span = MathF.Max(halfSize.X, halfSize.Y);
        bool infinite = world.Terrain?.FieldMode == TerrainField.Mode.InfiniteStream;
        if (fsys == _lastFortSystem && world.StructureVersion == _lastStructureVer && fsys.Fortresses.Count == _lastFortCount
            && (!infinite || (center.DistanceSquaredTo(_fortCamera) < 16 * 16 && MathF.Abs(span - _fortSpan) < 12)))
            return;
        _lastFortSystem = fsys;
        _lastStructureVer = world.StructureVersion;
        _lastFortCount = fsys.Fortresses.Count;
        _fortCamera = center;
        _fortSpan = span;
        float radius = span * 1.38f + 48;
        var view = new Rect2(center - Vector2.One * radius, Vector2.One * (2 * radius));
        _visibleForts.Clear();
        foreach (var fort in fsys.Fortresses)
        {
            if (infinite && !view.Intersects(fort.Bounds)) continue;
            _visibleForts.Add(fort);
            // Streaming a new city must not rebuild the walls of existing cities.
            var state = new HashCode();
            state.Add(fort.Layout);
            state.Add(fort.KeepPos);
            state.Add(fort.IsCamp);
            foreach (int id in fort.WallSegmentIds)
            {
                var wall = fsys.WallSegments[id];
                state.Add(wall);
                state.Add(wall.IsBreached);
                state.Add(wall.IsGateOpen);
                state.Add(wall.WallHeight);
                state.Add(wall.BaseHeight);
            }
            foreach (int id in fort.RampIds)
            {
                var ramp = fsys.Ramps[id];
                state.Add(ramp);
                state.Add(ramp.Active);
                state.Add(ramp.StartPos);
                state.Add(ramp.EndPos);
                state.Add(ramp.TopHeight);
                state.Add(ramp.BaseHeight);
                state.Add(ramp.HalfWidth);
                state.Add(ramp.IsLadder);
            }
            int stamp = state.ToHashCode();
            if (_fortNodes.TryGetValue(fort, out var old))
            {
                if (old.State == stamp) continue;
                old.Root.QueueFree();
            }
            var node = new Node3D();
            _fortressRoot.AddChild(node);
            BuildFortress(node, world.Terrain, fsys, fort);
            _fortNodes[fort] = (node, stamp);
        }
        _retiredForts.Clear();
        foreach (var (fort, entry) in _fortNodes)
        {
            if (_visibleForts.Contains(fort)) continue;
            entry.Root.QueueFree();
            _retiredForts.Add(fort);
        }
        foreach (var fort in _retiredForts) _fortNodes.Remove(fort);
    }

    private void BuildFortress(Node3D root, TerrainField terrain, FortressSystem fsys, FortressSystem.Fortress fort)
    {
        float keepBaseY = terrain != null ? terrain.GetViewHeight(fort.KeepPos) : 0.0f;
        if (fort.IsCamp)
        {
            AddPitchedHouse(root, new Vector3(fort.KeepPos.X, keepBaseY, fort.KeepPos.Y),
                4.6f, 1.4f, 1.8f, 4.2f, 0.0f, _stoneWallMat, _roofVillageMat, false);
            return;
        }

        AddBox(root, new Vector3(fort.KeepPos.X, keepBaseY + 0.55f, fort.KeepPos.Y), new Vector3(5.8f, 1.1f, 5.8f), 0.0f, _stoneTrimMat);
        AddBox(root, new Vector3(fort.KeepPos.X, keepBaseY + 1.32f, fort.KeepPos.Y), new Vector3(3.8f, 0.52f, 3.8f), 0.0f, _stoneWallMat);

        if (fort.Layout != null && !fort.Layout.IsEmpty && fort.Layout.Buildings != null)
        {
            foreach (var b in fort.Layout.Buildings)
            {
                float by = terrain != null ? terrain.GetViewHeight(b.Pos) : keepBaseY;
                AddPitchedHouse(root, new Vector3(b.Pos.X, by, b.Pos.Y),
                    b.Size.X, 2.5f, 2.1f, b.Size.Y, -b.Angle, _stoneWallMat, _roofTerracottaMat, b.Size.X >= 3.8f);
            }
        }

        foreach (int rId in fort.RampIds)
        {
            var r = fsys.Ramps[rId];
            if (!r.Active) continue;
            // Match exact simulation ramp heights (r.BaseHeight -> r.TopHeight) so soldiers climbing never float/sink!
            float h0 = r.BaseHeight > 0.01f ? r.BaseHeight : (terrain != null ? terrain.GetViewHeight(r.StartPos) : keepBaseY);
            float h1 = r.TopHeight > h0 + 0.5f ? r.TopHeight : (h0 + 5.5f);
            AddSlopedRamp(root, r.StartPos, r.EndPos, h0, h1, r.HalfWidth * 2.0f, r.IsLadder ? _timberMat : _stoneTrimMat);
        }

        foreach (int segId in fort.WallSegmentIds)
        {
            var seg = fsys.WallSegments[segId];
            float baseY = seg.BaseHeight;
            float h = MathF.Max(2.5f, seg.WallHeight);

            if (seg.IsBreached)
            {
                AddBox(root, new Vector3(seg.Center.X, baseY + 0.55f, seg.Center.Y),
                    new Vector3(seg.HalfLength * 1.85f, 1.1f, seg.HalfThickness * 2.2f), -seg.Angle, _rubbleMat);
                continue;
            }

            if (seg.Kind == FortressSystem.KindTower)
            {
                float r = MathF.Max(seg.HalfThickness, seg.HalfLength) * 1.12f;
                AddCrenellatedTower(root, new Vector3(seg.Center.X, baseY, seg.Center.Y), r, h + 1.4f);
            }
            else if (seg.Kind == FortressSystem.KindGate)
            {
                float gateH = h + 1.6f;
                float wingW = MathF.Max(2.35f, seg.GateWingWidth);
                var tangent = Vector2.FromAngle(seg.Angle);
                var leftP = seg.Center - tangent * (seg.HalfLength + wingW * 0.5f);
                var rightP = seg.Center + tangent * (seg.HalfLength + wingW * 0.5f);
                float thick = seg.HalfThickness * 2.25f;

                AddBox(root, new Vector3(leftP.X, baseY + gateH * 0.5f, leftP.Y), new Vector3(wingW, gateH, thick), -seg.Angle, _stoneWallMat);
                AddBox(root, new Vector3(rightP.X, baseY + gateH * 0.5f, rightP.Y), new Vector3(wingW, gateH, thick), -seg.Angle, _stoneWallMat);
                var wingOut = seg.OutwardNormal * (thick * 0.5f - 0.32f);
                AddBox(root, new Vector3(leftP.X + wingOut.X, baseY + gateH + 0.52f, leftP.Y + wingOut.Y), new Vector3(wingW * 0.96f, 1.04f, 0.64f), -seg.Angle, _stoneTrimMat);
                AddBox(root, new Vector3(rightP.X + wingOut.X, baseY + gateH + 0.52f, rightP.Y + wingOut.Y), new Vector3(wingW * 0.96f, 1.04f, 0.64f), -seg.Angle, _stoneTrimMat);

                float lintelH = 2.0f;
                AddBox(root, new Vector3(seg.Center.X, baseY + h - lintelH * 0.5f, seg.Center.Y),
                    new Vector3(seg.HalfLength * 2.0f, lintelH, seg.HalfThickness * 2.0f), -seg.Angle, _stoneTrimMat);
                var outLip = seg.Center + seg.OutwardNormal * (seg.HalfThickness - 0.32f);
                AddBox(root, new Vector3(outLip.X, baseY + h + 0.45f, outLip.Y),
                    new Vector3(seg.HalfLength * 1.95f, 0.9f, 0.62f), -seg.Angle, _stoneTrimMat);

                if (!seg.IsGateOpen)
                {
                    AddBox(root, new Vector3(seg.Center.X, baseY + (h - lintelH) * 0.5f, seg.Center.Y),
                        new Vector3(seg.HalfLength * 1.92f, MathF.Max(1.0f, h - lintelH), seg.HalfThickness * 0.85f), -seg.Angle, _timberMat);
                }
                else
                {
                    var inward = -seg.OutwardNormal * (seg.HalfThickness * 0.85f);
                    var dL = seg.Center - tangent * (seg.HalfLength - 0.45f) + inward;
                    var dR = seg.Center + tangent * (seg.HalfLength - 0.45f) + inward;
                    AddBox(root, new Vector3(dL.X, baseY + 1.8f, dL.Y), new Vector3(0.45f, 3.6f, seg.HalfThickness * 1.5f), -seg.Angle, _timberMat);
                    AddBox(root, new Vector3(dR.X, baseY + 1.8f, dR.Y), new Vector3(0.45f, 3.6f, seg.HalfThickness * 1.5f), -seg.Angle, _timberMat);
                }
            }
            else
            {
                AddCrenellatedWall(root, seg, baseY, h);
            }
        }
    }

    private void SyncBridges(BattleWorld world, Vector2 center, Vector2 halfSize)
    {
        var terrain = world.Terrain;
        if (terrain == null || _bridgeRoot == null) return;
        float span = MathF.Max(halfSize.X, halfSize.Y);
        bool infinite = terrain.FieldMode == TerrainField.Mode.InfiniteStream;
        if (terrain == _lastBridgeTerrainRef && terrain.BridgeVersion == _lastBridgeVer
            && (!_pendingBridgeHeights || _bridgeChunkVersion == terrain.ChunkVersion)
            && (!infinite || (center.DistanceSquaredTo(_bridgeCenter) < 16 * 16 && MathF.Abs(span - _bridgeSpan) < 12)))
            return;

        _lastBridgeTerrainRef = terrain;
        _lastBridgeVer = terrain.BridgeVersion;
        _bridgeCenter = center;
        _bridgeSpan = span;
        _bridgeChunkVersion = terrain.ChunkVersion;
        _pendingBridgeHeights = false;
        _wantedBridges.Clear();
        foreach (var b in terrain.Bridges)
        {
            // Basin discovery can register crossings kilometres beyond the current ground mesh.
            var offset = (b.Center - center).Abs();
            float limit = span * 1.38f + 48 + b.HalfLength + b.HalfWidth;
            if (infinite && MathF.Max(offset.X, offset.Y) > limit) continue;
            _wantedBridges.Add(b);
            if (_bridgeNodes.ContainsKey(b)) continue;
            var reach = b.Axis * (b.HalfLength + 2.2f);
            if (!terrain.TryGetLoadedHeight(b.Center - reach, out float startY)
                || !terrain.TryGetLoadedHeight(b.Center + reach, out float endY))
            {
                _pendingBridgeHeights = true;
                continue;
            }
            var node = new Node3D();
            _bridgeRoot.AddChild(node);
            BuildBridge(node, b, startY, endY);
            _bridgeNodes.Add(b, node);
        }
        _retiredBridges.Clear();
        foreach (var (bridge, node) in _bridgeNodes)
        {
            if (_wantedBridges.Contains(bridge)) continue;
            node.QueueFree();
            _retiredBridges.Add(bridge);
        }
        foreach (var bridge in _retiredBridges) _bridgeNodes.Remove(bridge);
    }

    private void BuildBridge(Node3D root, TerrainField.BridgeDef b, float startY, float endY)
    {
        ReadOnlySpan<float> pierFracs = stackalloc float[] { -0.88f, -0.36f, 0.36f, 0.88f };
        float rotY = -MathF.Atan2(b.Axis.Y, b.Axis.X);
        float fullLen = b.HalfLength * 2.0f;
        float fullW = b.HalfWidth * 2.0f;
        float archH = b.IsStone ? 0.58f : 0.24f;
        Material deckMat = b.IsStone ? _stoneWallMat : _timberMat;
        Material trimMat = b.IsStone ? _stoneTrimMat : _trunkMat;

        // Arched 7-segment roadway deck + side parapets / timber guardrails
        const int segs = 7;
        float segLen = fullLen / segs;
        for (int s = 0; s < segs; s++)
        {
            float u = ((s + 0.5f) / segs) * 2.0f - 1.0f;
            float along = u * b.HalfLength;
            float archY = b.DeckHeight + archH * MathF.Max(0.0f, 1.0f - u * u);
            var segCenter = b.Center + b.Axis * along;

            float slabThick = b.IsStone ? 0.56f : 0.30f;
            AddBox(root, new Vector3(segCenter.X, archY - slabThick * 0.5f, segCenter.Y),
                new Vector3(segLen + 0.14f, slabThick, fullW), rotY, deckMat);

            float railH = b.IsStone ? 0.72f : 0.52f;
            float railThick = b.IsStone ? 0.46f : 0.22f;
            float sideOff = b.HalfWidth - railThick * 0.5f;
            var sideL = segCenter - b.Normal * sideOff;
            var sideR = segCenter + b.Normal * sideOff;
            AddBox(root, new Vector3(sideL.X, archY + railH * 0.5f, sideL.Y),
                new Vector3(segLen + 0.08f, railH, railThick), rotY, trimMat);
            AddBox(root, new Vector3(sideR.X, archY + railH * 0.5f, sideR.Y),
                new Vector3(segLen + 0.08f, railH, railThick), rotY, trimMat);
        }

        // Gentle sloped earth/stone approach ramps at both bridge ends so roadway melts seamlessly into banks
        for (int endSign = -1; endSign <= 1; endSign += 2)
        {
            var pInner = b.Center + b.Axis * (endSign * (b.HalfLength - 0.2f));
            var pOuter = b.Center + b.Axis * (endSign * (b.HalfLength + 2.2f));
            float groundY = endSign < 0 ? startY : endY;
            AddSlopedRamp(root, pOuter, pInner, MathF.Min(groundY - 0.12f, b.DeckHeight - 0.32f), b.DeckHeight, fullW, deckMat);
        }

        // Solid bank abutments + submerged stone piers / timber pilings extending deep into the riverbed
        // (sitting in the opaque pass -> River V3 DEPTH_TEXTURE automatically wraps piers in subtle foam & depth fade!)
        for (int pi = 0; pi < pierFracs.Length; pi++)
        {
            float pf = pierFracs[pi];
            float along = pf * b.HalfLength;
            float archY = b.DeckHeight + archH * MathF.Max(0.0f, 1.0f - pf * pf);
            var pPos = b.Center + b.Axis * along;
            bool isEnd = MathF.Abs(pf) > 0.7f;
            float pierH = 3.8f;
            if (b.IsStone)
            {
                float px = isEnd ? 2.2f : 1.35f;
                float pz = isEnd ? (fullW + 0.65f) : (fullW + 0.90f);
                AddBox(root, new Vector3(pPos.X, archY - 0.42f - pierH * 0.5f, pPos.Y),
                    new Vector3(px, pierH, pz), rotY, _stoneTrimMat);
                if (isEnd)
                {
                    float bOff = b.HalfWidth + 0.15f;
                    var bL = pPos - b.Normal * bOff;
                    var bR = pPos + b.Normal * bOff;
                    AddBox(root, new Vector3(bL.X, archY + 0.55f, bL.Y), new Vector3(0.85f, 1.15f, 0.85f), rotY, _stoneTrimMat);
                    AddBox(root, new Vector3(bR.X, archY + 0.55f, bR.Y), new Vector3(0.85f, 1.15f, 0.85f), rotY, _stoneTrimMat);
                }
            }
            else
            {
                float pOff = b.HalfWidth - 0.55f;
                var pL = pPos - b.Normal * pOff;
                var pR = pPos + b.Normal * pOff;
                AddBox(root, new Vector3(pL.X, archY - 0.20f - pierH * 0.5f, pL.Y), new Vector3(0.45f, pierH, 0.45f), rotY, _trunkMat);
                AddBox(root, new Vector3(pR.X, archY - 0.20f - pierH * 0.5f, pR.Y), new Vector3(0.45f, pierH, 0.45f), rotY, _trunkMat);
            }
        }
    }

    private void SyncVillages(BattleWorld world)
    {
        var vsys = world.Villages;
        if (vsys == null || vsys.Version == _lastVillageVer) return;
        _lastVillageVer = vsys.Version;
        foreach (Node ch in _villageRoot.GetChildren()) ch.QueueFree();

        var terrain = world.Terrain;
        foreach (var v in vsys.Villages)
        {
            if (v.State == VillageState.Razed) continue;
            float hallY = terrain != null ? terrain.GetViewHeight(v.Center) : 0.0f;
            AddPitchedHouse(_villageRoot, new Vector3(v.Center.X, hallY, v.Center.Y),
                5.8f, 2.3f, 2.2f, 4.2f, 0.0f, _stoneWallMat, _roofTerracottaMat, true);
            foreach (var h in v.Houses)
            {
                var p = v.Center + h.Offset;
                float hy = terrain != null ? terrain.GetViewHeight(p) : hallY;
                AddPitchedHouse(_villageRoot, new Vector3(p.X, hy, p.Y),
                    h.Size.X, 1.65f, 1.55f, h.Size.Y, -h.Angle, _stoneWallMat, _roofVillageMat, h.Size.X >= 3.9f);
            }
        }
    }

    private void SyncRoadsides(BattleWorld world, TerrainLayer terrainLayer)
    {
        if (terrainLayer == null) return;
        int wsVer = world.Waystations?.Version ?? 0;
        if (terrainLayer.RoadsideLayoutVersion == _lastRoadsideVer && wsVer == _lastWaystationVer) return;
        _lastRoadsideVer = terrainLayer.RoadsideLayoutVersion;
        _lastWaystationVer = wsVer;
        foreach (Node ch in _roadsideRoot.GetChildren()) ch.QueueFree();

        var terrain = world.Terrain;
        foreach (var kv in terrainLayer.ChunkNodes)
        {
            var chunkNode = kv.Value;
            if (chunkNode.Stops == null || chunkNode.Stops.Count == 0) continue;
            world.Waystations?.RegisterFromStops(chunkNode.Stops);
            var origin = chunkNode.Position / RenderConstants.PixelsPerMeter;
            var chunkRect = new Rect2(origin, Vector2.One * TerrainField.ChunkSizeM);

            foreach (var stop in chunkNode.Stops)
            {
                if (!chunkRect.HasPoint(stop.Center)) continue;
                float cy = terrain != null ? terrain.GetViewHeight(stop.Center) : 0.0f;
                float cosA = MathF.Cos(stop.Angle), sinA = MathF.Sin(stop.Angle);
                Vector2 ToWorld(Vector2 local) => stop.Center + new Vector2(local.X * cosA - local.Y * sinA, local.X * sinA + local.Y * cosA);

                if (stop.Village)
                {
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
                        float wy = terrain != null ? terrain.GetViewHeight(wp) : cy;
                        AddPitchedHouse(_roadsideRoot, new Vector3(wp.X, wy, wp.Y),
                            c.Size.X, 1.65f, 1.55f, c.Size.Y, -(stop.Angle + c.Yaw),
                            _stoneWallMat, c.Terracotta ? _roofTerracottaMat : _roofVillageMat, c.Terracotta);
                    }
                    AddMesh(_roadsideRoot, new CylinderMesh { TopRadius = 1.05f, BottomRadius = 1.15f, Height = 0.85f, RadialSegments = 10, Material = _stoneTrimMat }, new Vector3(stop.Center.X, cy + 0.42f, stop.Center.Y), 0.0f);
                    AddMesh(_roadsideRoot, new CylinderMesh { TopRadius = 0.68f, BottomRadius = 0.68f, Height = 0.12f, RadialSegments = 10, Material = _waterWellMat }, new Vector3(stop.Center.X, cy + 0.82f, stop.Center.Y), 0.0f);
                }
                else
                {
                    int owner = world.Waystations != null ? world.Waystations.GetOwnerAt(stop.Center) : -1;
                    Material flagMat = (owner >= 0 && owner < _bannerFactionMats.Length) ? _bannerFactionMats[owner] : _bannerMat;
                    var wp = ToWorld(new Vector2(1.25f, 0.0f));
                    float wy = terrain != null ? terrain.GetViewHeight(wp) : cy;
                    AddPitchedHouse(_roadsideRoot, new Vector3(wp.X, wy, wp.Y), 6.0f, 1.9f, 1.75f, 5.0f, -stop.Angle, _stoneWallMat, _roofTerracottaMat, true);
                    var postP = ToWorld(new Vector2(-3.9f, -1.6f));
                    float py = terrain != null ? terrain.GetViewHeight(postP) : cy;
                    float poleH = owner >= 0 ? 4.4f : 3.4f;
                    AddMesh(_roadsideRoot, new CylinderMesh { TopRadius = 0.13f, BottomRadius = 0.18f, Height = poleH, RadialSegments = 6, Material = _timberMat }, new Vector3(postP.X, py + poleH * 0.5f, postP.Y), 0.0f);
                    AddBox(_roadsideRoot, new Vector3(postP.X + 0.85f, py + poleH - 0.55f, postP.Y), new Vector3(1.65f, 0.92f, 0.14f), -stop.Angle, flagMat);
                }
            }
        }
        _lastWaystationVer = world.Waystations?.Version ?? wsVer;
    }

    private void SyncTrees(BattleWorld world, ForestCanopyLayer forestCanopy)
    {
        if (forestCanopy == null || forestCanopy.TreeLayoutVersion == _lastTreeVer) return;
        _lastTreeVer = forestCanopy.TreeLayoutVersion;

        _treeScratch.Clear();
        forestCanopy.CopyVisibleTrees(_treeScratch, MaxTreeProxies);
        var terrain = world.Terrain;
        var broadMm = _treeBatch.Multimesh;
        var pineMm = _pineBatch.Multimesh;
        var trunkMm = _trunkBatch.Multimesh;

        int broadCount = 0, pineCount = 0, trunkCount = 0;
        int n = Math.Min(_treeScratch.Count, MaxTreeProxies);

        for (int i = 0; i < n; i++)
        {
            var t = _treeScratch[i];
            var p2 = new Vector2(t.X, t.Y);
            float h = 0;
            Vector2 gradient = Vector2.Zero;
            terrain?.TrySampleRenderVertexThreadSafe(p2, out h, out gradient, out _, out _, out _, out _);
            float slope = gradient.Length();
            float r = MathF.Max(1.0f, t.Z);
            int style = (int)t.W;
            float toneSeed = ((style >> 10) & 255) / 255.0f;
            float rotY = ((style >> 3) & 127) * (MathF.Tau / 127.0f);

            bool isPine = (h > 9.0f || slope > 0.14f || ((style & 7) == 3 && toneSeed > 0.35f)) && pineCount < MaxPineProxies;

            if (trunkCount < MaxTreeProxies)
            {
                float trunkH = r * (isPine ? 1.25f : 1.40f) + 0.40f;
                float trunkRad = Math.Clamp(r * 0.42f, 0.65f, 1.35f);
                // Plant roots 0.35m below center height so tree trunks never float on hill slopes!
                trunkMm.SetInstanceTransform(trunkCount, new Transform3D(Basis.FromScale(new Vector3(trunkRad, trunkH, trunkRad)), new Vector3(t.X, h - 0.35f + trunkH * 0.5f, t.Y)));
                trunkCount++;
            }

            if (isPine)
            {
                float crownH = r * Mathf.Lerp(1.35f, 1.85f, toneSeed);
                float radXZ = r * Mathf.Lerp(0.78f, 0.94f, 1.0f - toneSeed);
                var basis = new Basis(Vector3.Up, rotY) * Basis.FromScale(new Vector3(radXZ, crownH, radXZ));
                pineMm.SetInstanceTransform(pineCount, new Transform3D(basis, new Vector3(t.X, h + r * 0.72f, t.Y)));
                var c = PinePalette[(style & 7) % PinePalette.Length];
                float v = 0.88f + 0.24f * toneSeed;
                pineMm.SetInstanceColor(pineCount, new Color(c.R * v, c.G * v, c.B * v, toneSeed));
                pineCount++;
            }
            else if (broadCount < MaxTreeProxies)
            {
                float crownH = r * Mathf.Lerp(0.86f, 1.12f, toneSeed);
                float radXZ = r * Mathf.Lerp(0.86f, 1.00f, toneSeed);
                var basis = new Basis(Vector3.Up, rotY) * Basis.FromScale(new Vector3(radXZ, crownH, radXZ));
                broadMm.SetInstanceTransform(broadCount, new Transform3D(basis, new Vector3(t.X, h + r * 1.18f, t.Y)));
                var c = TreePalette[(style & 7) % TreePalette.Length];
                float v = 0.88f + 0.24f * toneSeed;
                broadMm.SetInstanceColor(broadCount, new Color(c.R * v, c.G * v, c.B * v, toneSeed));
                broadCount++;
            }
        }

        broadMm.VisibleInstanceCount = broadCount;
        pineMm.VisibleInstanceCount = pineCount;
        trunkMm.VisibleInstanceCount = trunkCount;
        ActiveTreeCount = broadCount;
        ActivePineCount = pineCount;
    }

    private void SyncSoldiers(BattleWorld world, InteractionState interaction, Vector2 cameraCenterM, Vector2 viewHalfSizeM)
    {
        var k = world.Kernel;
        var terrain = world.Terrain;
        var forts = world.Fortresses;
        bool hasForts = forts != null && !forts.IsEmpty();
        bool fogOn = world.FogOfWarEnabled;

        _selectedSquadSet.Clear();
        _selectedSoldierSet.Clear();
        if (interaction?.SelectedSquadIds != null)
            foreach (int id in interaction.SelectedSquadIds) _selectedSquadSet.Add(id);
        if (interaction?.SelectedSoldierIds != null)
            foreach (int id in interaction.SelectedSoldierIds) _selectedSoldierSet.Add(id);

        var cull = new Rect2(cameraCenterM - viewHalfSizeM, viewHalfSizeM * 2.0f).Grow(30.0f);
        Span<int> counts = stackalloc int[4];
        int ringCount = 0;
        var ringMm = _selectRingBatch.Multimesh;
        int slots = k.SoldierSlots;
        int maxTeamIdx = Math.Max(0, UnitColors.Length - 4);
        float simTime = world.SimTime;

        for (int sid = 0; sid < slots; sid++)
        {
            if (k.AliveArr[sid] == 0) continue;
            ref readonly var visual = ref k.VisualAt(sid);
            int faction = k.FactionArr[sid];
            if (fogOn && faction != 0 && k.VisibilityTierArr[sid] < 2) continue;

            float sx = k.PosXArr[sid];
            float sy = k.PosYArr[sid];
            if (sx < cull.Position.X || sx > cull.End.X || sy < cull.Position.Y || sy > cull.End.Y) continue;

            int family = visual.IsGeneral ? 2 : k.SpriteFamily(k.UnitTypeIdArr[sid]);
            if ((uint)family >= 4u) family = 0;
            var mm = _unitBatches[family].Multimesh;
            int idx = counts[family];
            if (idx >= mm.InstanceCount) continue;

            var sp = new Vector2(sx, sy);
            float baseY = terrain != null ? terrain.GetViewHeight(sp) : 0.0f;
            float effY = baseY;
            bool onFortressElev = false;
            if (terrain != null && terrain.TryGetBridgeDeckHeight(sp, out float bridgeDeckY) && bridgeDeckY > effY)
            {
                effY = bridgeDeckY;
                onFortressElev = true;
            }
            if (hasForts)
            {
                float fEff = forts.SampleEffectiveHeightAndFlags(sp, baseY, faction);
                if (fEff > effY)
                {
                    effY = fEff;
                    onFortressElev = MathF.Abs(fEff - baseY) >= 0.05f;
                }
            }
            if (terrain != null && !terrain.IsFlat && !onFortressElev)
            {
                float wd = terrain.GetWaterDepth(sp);
                if (wd > TerrainField.ShallowWaterMin)
                {
                    if (_currentSeasonSnow > 0.45f)
                        effY = terrain.FieldMode == TerrainField.Mode.FixedGrid ? (baseY - 0.72f) : (terrain.GetWaterSurfaceHeight(sp) - 0.16f);
                    else if (terrain.FieldMode == TerrainField.Mode.FixedGrid)
                        effY -= MathF.Min(1.38f, 0.96f + wd * 0.48f);
                    else
                        effY -= 0.42f + wd * 0.24f;
                }
            }
            baseY = effY;

            byte rank = (uint)sid < (uint)k.RankArr.Length ? k.RankArr[sid] : (byte)0;
            float scale = visual.IsGeneral ? 1.32f : (rank >= 2 ? 1.12f : (rank == 1 ? 1.06f : 1.0f));
            float facing = k.FacingArr[sid];

            // Kinetic melee lunge, hit recoil/flash & physical knockback stagger so every clash feels weighty!
            float atkAge = simTime - visual.Attack;
            float lunge = (atkAge >= 0.0f && atkAge < 0.22f) ? MathF.Sin((atkAge / 0.22f) * MathF.PI) : 0.0f;
            float hitAge = simTime - visual.Hit;
            float hitWave = (hitAge >= 0.0f && hitAge < 0.24f) ? MathF.Sin((hitAge / 0.24f) * MathF.PI) : 0.0f;
            float hitFlash = (hitAge >= 0.0f && hitAge < 0.14f) ? (1.0f - hitAge / 0.14f) : 0.0f;
            float kbx = k.KnockbackXArr[sid], kby = k.KnockbackYArr[sid];
            float kbSpeed = MathF.Sqrt(kbx * kbx + kby * kby);
            float stagger = Math.Clamp(kbSpeed * 0.18f + hitWave * 0.34f, 0.0f, 0.65f);

            float cosF = MathF.Cos(facing), sinF = MathF.Sin(facing);
            float dispX = cosF * (lunge * 0.34f - hitWave * 0.22f);
            float dispZ = sinF * (lunge * 0.34f - hitWave * 0.22f);
            float hopY = lunge * 0.12f + hitWave * 0.16f + MathF.Min(kbSpeed * 0.045f, 0.22f);

            Basis basis;
            if (family == 2 && terrain != null && !terrain.IsFlat && !onFortressElev)
            {
                // Align elongated horizontal cavalry capsule to terrain slope so front/back never clip or float on hills!
                var gSlope = terrain.GetGradient(sp);
                var upN = new Vector3(-Math.Clamp(gSlope.X, -0.72f, 0.72f), 1.0f, -Math.Clamp(gSlope.Y, -0.72f, 0.72f)).Normalized();
                var fwdH = new Vector3(cosF, 0.0f, sinF);
                var fwdS = (fwdH - upN * fwdH.Dot(upN));
                fwdS = fwdS.LengthSquared() > 1e-4f ? fwdS.Normalized() : Vector3.Right;
                var rightS = upN.Cross(fwdS).Normalized();
                basis = new Basis(fwdS, upN, -rightS) * Basis.FromScale(new Vector3(scale, scale, scale));
            }
            else
            {
                basis = new Basis(Vector3.Up, -facing + visual.Swing * hitWave * 0.55f);
                if (stagger > 0.02f)
                {
                    // Lean backward along knockback vector (or away from facing) during stagger!
                    Vector3 pushDir = kbSpeed > 0.25f
                        ? new Vector3(kbx / kbSpeed, 0.0f, kby / kbSpeed)
                        : new Vector3(-cosF, 0.0f, -sinF);
                    var tiltAxis = Vector3.Up.Cross(pushDir);
                    if (tiltAxis.LengthSquared() > 1e-4f)
                        basis = new Basis(tiltAxis.Normalized(), stagger * 0.58f) * basis;
                }
                else if (lunge > 0.02f)
                {
                    var tiltAxis = new Vector3(-sinF, 0.0f, cosF);
                    basis = new Basis(tiltAxis, -lunge * 0.24f) * basis;
                }
                basis *= Basis.FromScale(new Vector3(scale, scale * (1.0f - hitWave * 0.10f), scale));
            }
            mm.SetInstanceTransform(idx, new Transform3D(basis, new Vector3(sx + dispX, baseY + hopY, sy + dispZ)));

            int team = Math.Min(faction * 2, maxTeamIdx);
            float hpRatio = Math.Clamp(k.HpArr[sid] / MathF.Max(1.0f, visual.MaxHp), 0.0f, 1.0f);
            var col = UnitColors[team].Lerp(UnitColors[team + 1], 0.35f + 0.65f * hpRatio);
            if (visual.IsGeneral) col = col.Lerp(new Color(1.0f, 0.85f, 0.35f), 0.32f);
            else if (rank >= 2) col = col.Lerp(new Color(1.0f, 0.88f, 0.48f), 0.22f);
            if (hitFlash > 0.01f)
                col = col.Lerp(visual.Shield ? new Color(1.0f, 0.84f, 0.42f) : new Color(1.0f, 0.96f, 0.92f), hitFlash * 0.68f);
            mm.SetInstanceColor(idx, col);
            counts[family] = idx + 1;

            // Golden selection ring on ground beneath selected squads/soldiers
            int sqId = k.WorldSquadIdArr[sid];
            if (ringCount < MaxMarkerProxies && (_selectedSquadSet.Contains(sqId) || _selectedSoldierSet.Contains(sid)))
            {
                float rScale = visual.IsGeneral ? 1.55f : (family == 2 ? 1.35f : 1.0f);
                ringMm.SetInstanceTransform(ringCount, new Transform3D(Basis.FromScale(new Vector3(rScale, 1.0f, rScale)), new Vector3(sx, baseY + 0.08f, sy)));
                ringMm.SetInstanceColor(ringCount, new Color(0.96f, 0.78f, 0.24f, 0.82f));
                ringCount++;
            }
        }

        int total = 0;
        for (int f = 0; f < 4; f++)
        {
            _unitBatches[f].Multimesh.VisibleInstanceCount = counts[f];
            total += counts[f];
        }
        ringMm.VisibleInstanceCount = ringCount;
        ActiveSoldierCount = total;
    }

    private void SyncArrows(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfSizeM, float clockSec)
    {
        var flights = world.Flights?.Active;
        var mm = _arrowBatch.Multimesh;
        if (flights == null || flights.Count == 0)
        {
            mm.VisibleInstanceCount = 0;
            return;
        }
        var terrain = world.Terrain;
        bool fogOn = world.FogOfWarEnabled && world.VisionSystem != null;
        var cull = new Rect2(cameraCenterM - viewHalfSizeM, viewHalfSizeM * 2.0f).Grow(30.0f);
        int count = 0;
        for (int i = 0; i < flights.Count && count < MaxArrowProxies; i++)
        {
            var f = flights[i];
            if (!f.active) continue;
            float dur = MathF.Max(0.05f, (float)f.flight_time);
            float u = Math.Clamp((float)f.elapsed / dur, 0.0f, 1.0f);
            var pos2 = f.start_pos.Lerp(f.target_pos, u);
            if (!cull.HasPoint(pos2)) continue;
            if (fogOn && f.faction != 0 && world.VisionSystem.SampleClarityWorld(pos2) < 0.20f) continue;

            float y0 = terrain != null ? terrain.GetViewHeight(f.start_pos) + 1.1f : 1.1f;
            float y1 = terrain != null ? terrain.GetViewHeight(f.target_pos) + 0.9f : 0.9f;
            float dist = f.start_pos.DistanceTo(f.target_pos);
            float peak = MathF.Max(1.6f, dist * 0.16f);
            float y = Mathf.Lerp(y0, y1, u) + 4.0f * peak * u * (1.0f - u);

            var dir2 = (f.target_pos - f.start_pos).Normalized();
            float dyDu = (y1 - y0) + 4.0f * peak * (1.0f - 2.0f * u);
            var vel = new Vector3(dir2.X * MathF.Max(1.0f, dist), dyDu, dir2.Y * MathF.Max(1.0f, dist)).Normalized();
            var right = vel.Cross(Vector3.Up);
            if (right.LengthSquared() < 1e-4f) right = Vector3.Right;
            right = right.Normalized();
            var up = right.Cross(vel).Normalized();
            var basis = new Basis(vel, up, right);
            mm.SetInstanceTransform(count, new Transform3D(basis, new Vector3(pos2.X, y, pos2.Y)));
            mm.SetInstanceColor(count, f.faction == 0 ? new Color(0.85f, 0.92f, 1.0f) : new Color(1.0f, 0.72f, 0.56f));
            count++;
        }
        mm.VisibleInstanceCount = count;
    }

    private void SyncPreviewMarkers(BattleWorld world, InteractionState interaction, Vector2 viewHalfSizeM)
    {
        var mm = _previewDotBatch.Multimesh;
        var terrain = world.Terrain;
        // Scale ribbon thickness gently with zoom so guide lines stay crisp & unmistakable at every distance!
        // Guide lines, waypoints, chevrons & box-select frame are now rendered razor-sharp in TacticalOverlay3D
        // (matching 2D CommandGuideRenderer dashed-ink aesthetic!); here we keep ONLY terrain-draped 3D formation ghosts!
        _overlayLinesIm.ClearSurfaces();
        _overlayLinesMesh.Visible = false;

        bool hasPreview = interaction?.PreviewOrders != null && interaction.PreviewOrders.Count > 0;
        if (!hasPreview)
        {
            mm.VisibleInstanceCount = 0;
            return;
        }

        float zoomScale = Math.Clamp(MathF.Max(viewHalfSizeM.X, viewHalfSizeM.Y) / 72.0f, 0.72f, 2.25f);
        float SampleOverlayY(Vector2 p)
        {
            float h = terrain != null ? terrain.GetViewHeight(p) : 0.0f;
            if (terrain != null && terrain.TryGetBridgeDeckHeight(p, out float by)) h = MathF.Max(h, by);
            return h + 0.26f;
        }

        int count = 0;
        float ghostScale = Math.Clamp(zoomScale * 0.86f, 0.80f, 1.40f);
        var ghostBasis = Basis.FromScale(new Vector3(ghostScale, 1.0f, ghostScale));
        foreach (var item in interaction.PreviewOrders)
        {
            var col = !item.PreviewValid
                ? new Color(1.0f, 0.30f, 0.24f, 0.96f)
                : (item.Mode == "detach" ? new Color(0.36f, 0.84f, 1.0f, 0.96f) : new Color(0.95f, 0.86f, 0.48f, 0.94f));

            if (item.WorldSlots != null && item.WorldSlots.Length > 0)
            {
                for (int i = 0; i < item.WorldSlots.Length && count < MaxMarkerProxies; i++)
                {
                    var p = item.WorldSlots[i];
                    mm.SetInstanceTransform(count, new Transform3D(ghostBasis, new Vector3(p.X, SampleOverlayY(p), p.Y)));
                    mm.SetInstanceColor(count, col);
                    count++;
                }
            }
            else if (item.LocalSlots != null && item.LocalSlots.Length > 0)
            {
                float c = MathF.Cos(item.TargetFacing), s = MathF.Sin(item.TargetFacing);
                for (int i = 0; i < item.LocalSlots.Length && count < MaxMarkerProxies; i++)
                {
                    var l = item.LocalSlots[i];
                    var p = item.TargetPos + new Vector2(l.X * c - l.Y * s, l.X * s + l.Y * c);
                    mm.SetInstanceTransform(count, new Transform3D(ghostBasis, new Vector3(p.X, SampleOverlayY(p), p.Y)));
                    mm.SetInstanceColor(count, col);
                    count++;
                }
            }
        }
        mm.VisibleInstanceCount = count;
    }

    private void SyncFireLights(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfSizeM, float clockSec)
    {
        float night = world.EnvClock?.GetNightFactor() ?? 0.0f;
        var cull = new Rect2(cameraCenterM - viewHalfSizeM, viewHalfSizeM * 2.0f).Grow(40.0f);
        var terrain = world.Terrain;
        bool fogOn = world.FogOfWarEnabled;
        _fireScratch.Clear();

        if (world.Villages != null)
        {
            foreach (var v in world.Villages.Villages)
            {
                if ((fogOn && !v.Discovered) || !cull.HasPoint(v.Center)) continue;
                float h = terrain != null ? terrain.GetViewHeight(v.Center) : 0.0f;
                if (v.State == VillageState.UnderRaid)
                {
                    float fl = 0.88f + 0.20f * MathF.Sin(clockSec * 11.3f + v.Id * 2.7f);
                    _fireScratch.Add((new Vector3(v.Center.X, h + 4.8f, v.Center.Y), new Color(1.0f, 0.42f, 0.12f), 6.5f * fl, 34.0f, 100.0f));
                }
                else if (v.State != VillageState.Razed && night > 0.12f)
                {
                    float fl = 0.94f + 0.08f * MathF.Sin(clockSec * 5.2f + v.Id * 1.9f);
                    _fireScratch.Add((new Vector3(v.Center.X, h + 4.5f, v.Center.Y), new Color(1.0f, 0.56f, 0.18f), 3.8f * night * fl, 26.0f, 40.0f));
                }
            }
        }

        if (night > 0.12f && world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (!cull.HasPoint(f.KeepPos)) continue;
                float h = terrain != null ? terrain.GetViewHeight(f.KeepPos) : 0.0f;
                float fl = 0.94f + 0.07f * MathF.Sin(clockSec * 6.4f + f.Id * 3.1f);
                _fireScratch.Add((new Vector3(f.KeepPos.X, h + 5.8f, f.KeepPos.Y), new Color(1.0f, 0.54f, 0.18f), 4.6f * night * fl, 32.0f, 70.0f));
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = world.Fortresses.WallSegments[segId];
                    if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached && cull.HasPoint(seg.Center))
                    {
                        _fireScratch.Add((new Vector3(seg.Center.X, seg.BaseHeight + seg.WallHeight + 2.5f, seg.Center.Y), new Color(1.0f, 0.54f, 0.18f), 3.8f * night * fl, 26.0f, 68.0f));
                        break;
                    }
                }
            }
        }

        if (night > 0.15f)
        {
            foreach (var sq in world.Squads)
            {
                if (!sq.SimActive || (fogOn && sq.Faction != FactionDefs.Player)) continue;
                bool camp = sq.IsSleeping;
                bool cmd = sq.Faction == FactionDefs.Player && sq.GeneralId >= 0;
                if (!camp && !cmd) continue;
                var c = world.GetSquadCentroid(sq.Id);
                if (!cull.HasPoint(c)) continue;
                float h = terrain != null ? terrain.GetViewHeight(c) : 0.0f;
                float fl = 0.92f + 0.10f * MathF.Sin(clockSec * 7.8f + sq.Id * 1.7f);
                _fireScratch.Add((new Vector3(c.X, h + 3.8f, c.Y), new Color(1.0f, 0.52f, 0.16f), (camp ? 4.4f : 3.2f) * night * fl, camp ? 26.0f : 20.0f, camp ? 65.0f : 55.0f));
            }
        }

        if (_fireScratch.Count > FireLightPoolSize) _fireScratch.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        int active = Math.Min(_fireScratch.Count, FireLightPoolSize);
        for (int i = 0; i < FireLightPoolSize; i++)
        {
            var l = _fireLights[i];
            if (i < active)
            {
                var s = _fireScratch[i];
                l.Visible = true; l.Position = s.Pos; l.LightColor = s.Col; l.LightEnergy = s.Energy; l.OmniRange = s.Range;
            }
            else l.Visible = false;
        }
        ActiveFireCount = active;
    }

    // -------------------------------------------------------------------------
    // Procedural Low-Poly Miniature Figurines, Trees, Boulders & Structures
    // -------------------------------------------------------------------------

    private static StandardMaterial3D MakeMatte(Color albedo, float roughness) => new()
    {
        AlbedoColor = albedo,
        Roughness = roughness,
        Metallic = 0.0f,
        SpecularMode = BaseMaterial3D.SpecularModeEnum.Disabled,
    };

    private static ShaderMaterial MakeStoneShaderMat(Shader shader, Color baseCol, Color mortarCol, float brickScale, float mortarStr, float mossStr, bool isBoulder)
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

    private static ShaderMaterial MakeRoofShaderMat(Shader shader, Color baseCol, Color ridgeCol, Color darkCol, float freqX, float freqSlope)
    {
        var mat = new ShaderMaterial { Shader = shader };
        mat.SetShaderParameter("base_color", new Vector3(baseCol.R, baseCol.G, baseCol.B));
        mat.SetShaderParameter("ridge_color", new Vector3(ridgeCol.R, ridgeCol.G, ridgeCol.B));
        mat.SetShaderParameter("dark_tile_color", new Vector3(darkCol.R, darkCol.G, darkCol.B));
        mat.SetShaderParameter("tile_freq_x", freqX);
        mat.SetShaderParameter("tile_freq_slope", freqSlope);
        return mat;
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255.0f), 0, 255);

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

    private static void AddOutwardTri(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 refCenter, bool flat = false)
    {
        var n = (c - a).Cross(b - a);
        if (n.Dot((a + b + c) * (1.0f / 3.0f) - refCenter) < 0.0f) { (b, c) = (c, b); n = -n; }
        var fn = n.LengthSquared() > 1e-10f ? n.Normalized() : Vector3.Up;
        if (flat) { st.SetNormal(fn); st.AddVertex(a); st.SetNormal(fn); st.AddVertex(b); st.SetNormal(fn); st.AddVertex(c); }
        else
        {
            st.SetNormal((a - refCenter).Normalized()); st.AddVertex(a);
            st.SetNormal((b - refCenter).Normalized()); st.AddVertex(b);
            st.SetNormal((c - refCenter).Normalized()); st.AddVertex(c);
        }
    }

    private static void AppendLobe(SurfaceTool st, Vector3 center, Vector3 radii, int segs, int rings, float deform = 0.0f, int seed = 0)
    {
        Vector3 Pt(int r, int s)
        {
            float phi = MathF.PI * r / rings, theta = MathF.Tau * s / segs, sp = MathF.Sin(phi);
            var dir = new Vector3(sp * MathF.Cos(theta), MathF.Cos(phi), sp * MathF.Sin(theta));
            float j = deform > 0.0f ? 1.0f + (Hash2D(s % segs + seed * 17, r + seed * 31, seed + 5) - 0.5f) * 2.0f * deform : 1.0f;
            return center + new Vector3(dir.X * radii.X, dir.Y * radii.Y, dir.Z * radii.Z) * j;
        }
        for (int r = 0; r < rings; r++)
            for (int s = 0; s < segs; s++)
            {
                var p00 = Pt(r, s); var p10 = Pt(r, s + 1); var p01 = Pt(r + 1, s); var p11 = Pt(r + 1, s + 1);
                if (r > 0) AddOutwardTri(st, p00, p10, p11, center);
                if (r < rings - 1) AddOutwardTri(st, p00, p11, p01, center);
            }
    }

    private static void AppendPrismBox(SurfaceTool st, Vector3 center, Vector3 size, float rotY = 0.0f)
    {
        float hx = size.X * 0.5f, hy = size.Y * 0.5f, hz = size.Z * 0.5f;
        var b = rotY == 0.0f ? Basis.Identity : new Basis(Vector3.Up, rotY);
        Vector3 P(float x, float y, float z) => center + b * new Vector3(x, y, z);
        Vector3 v000 = P(-hx, -hy, -hz), v100 = P(hx, -hy, -hz), v101 = P(hx, -hy, hz), v001 = P(-hx, -hy, hz);
        Vector3 v010 = P(-hx, hy, -hz), v110 = P(hx, hy, -hz), v111 = P(hx, hy, hz), v011 = P(-hx, hy, hz);
        void Q(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
        {
            var n = (p2 - p0).Cross(p1 - p0).Normalized();
            st.SetNormal(n); st.AddVertex(p0); st.AddVertex(p1); st.AddVertex(p2); st.AddVertex(p0); st.AddVertex(p2); st.AddVertex(p3);
        }
        Q(v010, v110, v111, v011); Q(v000, v001, v101, v100);
        Q(v000, v100, v110, v010); Q(v101, v001, v011, v111);
        Q(v100, v101, v111, v110); Q(v001, v000, v010, v011);
    }

    // Clean iconic geometric tabletop wargame tokens:
    //   Infantry = Sphere (球) | Archer = Triangular Pyramid (三棱锥) | Cavalry/General = Horizontal Capsule (胶囊型)
    private static ArrayMesh BuildInfantryPawnMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        AppendLobe(st, new Vector3(0.0f, 0.42f, 0.0f), new Vector3(0.42f, 0.42f, 0.42f), 12, 7);
        return st.Commit();
    }

    private static ArrayMesh BuildArcherPawnMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        // Upright crisp triangular pyramid (三棱锥) with front vertex pointing along +X facing!
        const float r = 0.48f;
        const float h = 1.06f;
        var apex = new Vector3(0.0f, h, 0.0f);
        var v0 = new Vector3(r, 0.0f, 0.0f);
        var v1 = new Vector3(-0.5f * r, 0.0f, 0.8660254f * r);
        var v2 = new Vector3(-0.5f * r, 0.0f, -0.8660254f * r);
        var center = new Vector3(0.0f, h * 0.25f, 0.0f);
        AddOutwardTri(st, v0, v1, apex, center, flat: true);
        AddOutwardTri(st, v1, v2, apex, center, flat: true);
        AddOutwardTri(st, v2, v0, apex, center, flat: true);
        AddOutwardTri(st, v0, v2, v1, center, flat: true);
        return st.Commit();
    }

    private static ArrayMesh BuildSpearmanPawnMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        AppendLobe(st, new Vector3(0.0f, 0.44f, 0.0f), new Vector3(0.44f, 0.44f, 0.44f), 12, 7);
        return st.Commit();
    }

    private static ArrayMesh BuildCavalryPawnMesh(Material mat)
    {
        // Smooth horizontal capsule (胶囊型) aligned along +X facing direction!
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        const float rad = 0.34f;
        const float halfCyl = 0.38f; // total length = 2*halfCyl + 2*rad = 1.44m
        const float cy = rad;
        const int segs = 12;
        const int capRings = 5;
        var refCenter = new Vector3(0.0f, cy, 0.0f);

        // Middle horizontal cylinder along X
        for (int s = 0; s < segs; s++)
        {
            float a0 = MathF.Tau * s / segs, a1 = MathF.Tau * (s + 1) / segs;
            var d0 = new Vector3(0.0f, MathF.Cos(a0), MathF.Sin(a0));
            var d1 = new Vector3(0.0f, MathF.Cos(a1), MathF.Sin(a1));
            var p00 = new Vector3(-halfCyl, cy, 0.0f) + d0 * rad;
            var p10 = new Vector3(halfCyl, cy, 0.0f) + d0 * rad;
            var p01 = new Vector3(-halfCyl, cy, 0.0f) + d1 * rad;
            var p11 = new Vector3(halfCyl, cy, 0.0f) + d1 * rad;
            AddOutwardTri(st, p00, p10, p11, refCenter);
            AddOutwardTri(st, p00, p11, p01, refCenter);
        }

        // Front (+X) & Rear (-X) hemispherical end-caps
        for (int side = -1; side <= 1; side += 2)
        {
            var capCenter = new Vector3(side * halfCyl, cy, 0.0f);
            Vector3 CapPt(int r, int s)
            {
                float phi = (MathF.PI * 0.5f) * r / capRings; // 0 = equator, pi/2 = tip
                float theta = MathF.Tau * s / segs;
                float ringR = MathF.Cos(phi) * rad;
                float xOff = side * MathF.Sin(phi) * rad;
                return capCenter + new Vector3(xOff, MathF.Cos(theta) * ringR, MathF.Sin(theta) * ringR);
            }
            for (int r = 0; r < capRings; r++)
            {
                for (int s = 0; s < segs; s++)
                {
                    var q00 = CapPt(r, s);
                    var q10 = CapPt(r, s + 1);
                    var q01 = CapPt(r + 1, s);
                    var q11 = CapPt(r + 1, s + 1);
                    AddOutwardTri(st, q00, q10, q11, capCenter);
                    if (r < capRings - 1) AddOutwardTri(st, q00, q11, q01, capCenter);
                }
            }
        }
        return st.Commit();
    }

    private static ArrayMesh BuildRingMesh(Material mat, float outerR, float innerR, int segs)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat); st.SetNormal(Vector3.Up);
        for (int i = 0; i < segs; i++)
        {
            float a0 = MathF.Tau * i / segs, a1 = MathF.Tau * (i + 1) / segs;
            Vector3 o0 = new(MathF.Cos(a0) * outerR, 0, MathF.Sin(a0) * outerR), o1 = new(MathF.Cos(a1) * outerR, 0, MathF.Sin(a1) * outerR);
            Vector3 i0 = new(MathF.Cos(a0) * innerR, 0, MathF.Sin(a0) * innerR), i1 = new(MathF.Cos(a1) * innerR, 0, MathF.Sin(a1) * innerR);
            st.AddVertex(i0); st.AddVertex(o1); st.AddVertex(o0);
            st.AddVertex(i0); st.AddVertex(i1); st.AddVertex(o1);
        }
        return st.Commit();
    }

    /// <summary>
    /// High-contrast glowing 3D destination ghost marker: outer crisp ring + luminous center beacon dome
    /// so every single formation slot stands out unmistakably on bright sandstone, green grass, snow &amp; night!
    /// </summary>
    private static ArrayMesh BuildPreviewGhostMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat); st.SetNormal(Vector3.Up);
        const int segs = 12;
        const float outerR = 0.54f;
        const float innerR = 0.36f;
        const float coreR = 0.24f;
        for (int i = 0; i < segs; i++)
        {
            float a0 = MathF.Tau * i / segs, a1 = MathF.Tau * (i + 1) / segs;
            Vector3 o0 = new(MathF.Cos(a0) * outerR, 0.04f, MathF.Sin(a0) * outerR);
            Vector3 o1 = new(MathF.Cos(a1) * outerR, 0.04f, MathF.Sin(a1) * outerR);
            Vector3 i0 = new(MathF.Cos(a0) * innerR, 0.04f, MathF.Sin(a0) * innerR);
            Vector3 i1 = new(MathF.Cos(a1) * innerR, 0.04f, MathF.Sin(a1) * innerR);
            st.AddVertex(i0); st.AddVertex(o1); st.AddVertex(o0);
            st.AddVertex(i0); st.AddVertex(i1); st.AddVertex(o1);

            // Raised glowing center puck for clear 3D readability from 52° oblique camera
            Vector3 cTop = new(0.0f, 0.22f, 0.0f);
            Vector3 c0 = new(MathF.Cos(a0) * coreR, 0.06f, MathF.Sin(a0) * coreR);
            Vector3 c1 = new(MathF.Cos(a1) * coreR, 0.06f, MathF.Sin(a1) * coreR);
            st.AddVertex(c0); st.AddVertex(c1); st.AddVertex(cTop);
        }
        return st.Commit();
    }

    private static ArrayMesh BuildBroadleafCrownMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        AppendLobe(st, new Vector3(0.0f, 0.14f, 0.0f), new Vector3(0.86f, 0.78f, 0.86f), 9, 5, 0.05f, 1);
        for (int i = 0; i < 5; i++)
        {
            float ang = i * (MathF.Tau / 5.0f) + 0.22f;
            float rOff = 0.24f + (i % 2) * 0.04f;
            float lobeR = 0.50f + (i % 3) * 0.03f;
            float yOff = -0.04f + (i % 3) * 0.08f;
            AppendLobe(st, new Vector3(MathF.Cos(ang) * rOff, yOff, MathF.Sin(ang) * rOff), new Vector3(lobeR, lobeR * 0.90f, lobeR), 6, 4, 0.05f, 2 + i);
        }
        AppendLobe(st, new Vector3(0.03f, 0.42f, -0.03f), new Vector3(0.48f, 0.36f, 0.48f), 7, 3, 0.04f, 9);
        return st.Commit();
    }

    private static ArrayMesh BuildPineCrownMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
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
            var refC = new Vector3(0.0f, (tier.BaseY + tier.TopY) * 0.5f, 0.0f);
            for (int i = 0; i < segs; i++)
            {
                float a0 = tier.Twist + MathF.Tau * i / segs, a1 = tier.Twist + MathF.Tau * (i + 1) / segs;
                var b0 = new Vector3(MathF.Cos(a0) * tier.BaseR, tier.BaseY, MathF.Sin(a0) * tier.BaseR);
                var b1 = new Vector3(MathF.Cos(a1) * tier.BaseR, tier.BaseY, MathF.Sin(a1) * tier.BaseR);
                AddOutwardTri(st, b0, b1, apex, refC, flat: true);
                AddOutwardTri(st, baseCenter, b1, b0, refC, flat: true);
            }
        }
        return st.Commit();
    }

    private static ArrayMesh BuildBoulderMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        AppendLobe(st, Vector3.Zero, new Vector3(1.0f, 0.85f, 0.92f), 6, 4, 0.24f, 11);
        return st.Commit();
    }

    private static ArrayMesh BuildShrubMesh(Material mat)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        AppendLobe(st, new Vector3(-0.22f, 0.04f, -0.10f), new Vector3(0.76f, 0.56f, 0.72f), 6, 3, 0.12f, 21);
        AppendLobe(st, new Vector3(0.32f, -0.02f, 0.18f), new Vector3(0.58f, 0.44f, 0.56f), 5, 3, 0.12f, 22);
        return st.Commit();
    }

    private static void AddMesh(Node3D parent, Mesh mesh, Vector3 pos, float rotY) =>
        parent.AddChild(new MeshInstance3D { Mesh = mesh, Position = pos, Rotation = new Vector3(0.0f, rotY, 0.0f) });

    private static void AddBox(Node3D parent, Vector3 pos, Vector3 size, float rotY, Material mat) =>
        AddMesh(parent, new BoxMesh { Size = size, Material = mat }, pos, rotY);

    private static void AddSlopedRamp(Node3D parent, Vector2 startM, Vector2 endM, float y0, float y1, float width, Material mat)
    {
        var dir = endM - startM;
        float len = dir.Length();
        if (len < 0.2f) return;
        var right = new Vector2(-dir.Y, dir.X) / len * (width * 0.5f);
        var st = new SurfaceTool(); st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(mat);
        Vector3 sL = new(startM.X - right.X, y0, startM.Y - right.Y), sR = new(startM.X + right.X, y0, startM.Y + right.Y);
        Vector3 eL = new(endM.X - right.X, y1, endM.Y - right.Y), eR = new(endM.X + right.X, y1, endM.Y + right.Y);
        Vector3 bL = new(endM.X - right.X, y0, endM.Y - right.Y), bR = new(endM.X + right.X, y0, endM.Y + right.Y);
        void Q(Vector3 a, Vector3 b, Vector3 c, Vector3 d) { var n = (c - a).Cross(b - a).Normalized(); st.SetNormal(n); st.AddVertex(a); st.AddVertex(b); st.AddVertex(c); st.AddVertex(a); st.AddVertex(c); st.AddVertex(d); }
        void T(Vector3 a, Vector3 b, Vector3 c) { var n = (c - a).Cross(b - a).Normalized(); st.SetNormal(n); st.AddVertex(a); st.AddVertex(b); st.AddVertex(c); }
        Q(sL, sR, eR, eL); Q(eL, eR, bR, bL); T(sL, eL, bL); T(sR, bR, eR);
        AddMesh(parent, st.Commit(), Vector3.Zero, 0.0f);
    }

    private void AddPitchedHouse(Node3D parent, Vector3 baseCenter, float lengthX, float wallH, float ridgeH, float widthZ, float rotY, Material wallMat, Material roofMat, bool addChimney)
    {
        // Underground stone foundation skirt (-1.8m) prevents downhill corners from ever floating on sloped terrain!
        const float skirt = 1.8f;
        AddBox(parent, baseCenter + new Vector3(0.0f, 0.22f - skirt * 0.5f, 0.0f), new Vector3(lengthX * 1.04f, 0.44f + skirt, widthZ * 1.04f), rotY, _stoneTrimMat);
        AddBox(parent, baseCenter + new Vector3(0.0f, wallH * 0.5f, 0.0f), new Vector3(lengthX * 0.96f, wallH, widthZ * 0.96f), rotY, wallMat);

        float rx = (lengthX + 0.38f) * 0.5f, rz = (widthZ + 0.38f) * 0.5f;
        var st = new SurfaceTool(); st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(roofMat);
        void Q(Vector3 a, Vector3 b, Vector3 c, Vector3 d) { var n = (c - a).Cross(b - a).Normalized(); st.SetNormal(n); st.AddVertex(a); st.AddVertex(b); st.AddVertex(c); st.AddVertex(a); st.AddVertex(c); st.AddVertex(d); }
        void T(Vector3 a, Vector3 b, Vector3 c) { var n = (c - a).Cross(b - a).Normalized(); st.SetNormal(n); st.AddVertex(a); st.AddVertex(b); st.AddVertex(c); }
        Vector3 e00 = new(-rx, 0, -rz), e10 = new(rx, 0, -rz), e11 = new(rx, 0, rz), e01 = new(-rx, 0, rz), r0 = new(-rx, ridgeH, 0), r1 = new(rx, ridgeH, 0);
        Q(e00, e10, r1, r0); Q(r0, r1, e11, e01); T(e10, e11, r1); T(e01, e00, r0);
        AddMesh(parent, st.Commit(), baseCenter + new Vector3(0.0f, wallH, 0.0f), rotY);

        if (addChimney)
        {
            var off = new Basis(Vector3.Up, rotY) * new Vector3(lengthX * 0.24f, wallH + ridgeH * 0.72f, -widthZ * 0.16f);
            AddBox(parent, baseCenter + off, new Vector3(0.58f, 1.05f, 0.58f), rotY, _stoneTrimMat);
        }
    }

    private void AddCrenellatedWall(Node3D parent, FortressSystem.WallSegment seg, float baseY, float h)
    {
        const float skirt = 1.8f;
        float fullLen = seg.HalfLength * 2.0f, fullThick = seg.HalfThickness * 2.0f;
        AddBox(parent, new Vector3(seg.Center.X, baseY + (h - skirt) * 0.5f, seg.Center.Y), new Vector3(fullLen, h + skirt, fullThick), -seg.Angle, _stoneWallMat);
        var inEdge = seg.Center - seg.OutwardNormal * (seg.HalfThickness - 0.24f);
        AddBox(parent, new Vector3(inEdge.X, baseY + h + 0.24f, inEdge.Y), new Vector3(fullLen, 0.48f, 0.46f), -seg.Angle, _stoneTrimMat);

        int count = Math.Max(2, (int)MathF.Floor((fullLen - 0.6f) / 2.35f));
        var tangent = Vector2.FromAngle(seg.Angle);
        var outEdge = seg.OutwardNormal * (seg.HalfThickness - 0.36f);
        var st = new SurfaceTool(); st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(_stoneTrimMat);
        for (int i = 0; i < count; i++)
        {
            float along = ((i + 0.5f) / count - 0.5f) * (fullLen - 0.8f);
            var mp = seg.Center + tangent * along + outEdge;
            AppendPrismBox(st, new Vector3(mp.X, baseY + h + 0.58f, mp.Y), new Vector3(1.15f, 1.15f, 0.72f), -seg.Angle);
        }
        AddMesh(parent, st.Commit(), Vector3.Zero, 0.0f);
    }

    private void AddCrenellatedTower(Node3D parent, Vector3 baseCenter, float r, float th)
    {
        const float skirt = 1.8f;
        AddMesh(parent, new CylinderMesh { TopRadius = r, BottomRadius = r * 1.08f, Height = th + skirt, RadialSegments = 14, Material = _stoneWallMat },
            new Vector3(baseCenter.X, baseCenter.Y + (th - skirt) * 0.5f, baseCenter.Z), 0.0f);
        AddMesh(parent, new CylinderMesh { TopRadius = r * 1.06f, BottomRadius = r * 1.02f, Height = 0.48f, RadialSegments = 14, Material = _stoneTrimMat },
            new Vector3(baseCenter.X, baseCenter.Y + th - 0.18f, baseCenter.Z), 0.0f);

        var st = new SurfaceTool(); st.Begin(Mesh.PrimitiveType.Triangles); st.SetMaterial(_stoneTrimMat);
        float rimR = MathF.Max(0.8f, r - 0.34f), mW = MathF.Max(0.85f, r * 0.38f);
        for (int i = 0; i < 8; i++)
        {
            float a = i * (MathF.Tau / 8.0f);
            AppendPrismBox(st, new Vector3(baseCenter.X + MathF.Cos(a) * rimR, baseCenter.Y + th + 0.52f, baseCenter.Z + MathF.Sin(a) * rimR),
                new Vector3(0.68f, 1.05f, mW), -a);
        }
        AddMesh(parent, st.Commit(), Vector3.Zero, 0.0f);
    }

    /// <summary>
    /// Generates an organic, seamlessly tileable 512x512 water ripple Normal Map using Godot's native
    /// toroidal FastNoiseLite (SimplexSmooth FBM + DomainWarp) + C++ Sobel BumpMapToNormalMap.
    /// Produces fluid wind-blown ripples & crisp sunlight specular glints with zero repetitive sine bands!
    /// </summary>
    private static ImageTexture GenerateOrganicWaterNormalTex(int size, int seed, float freq, float bumpStrength)
    {
        var fn = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed,
            Frequency = freq,
            FractalType = FastNoiseLite.FractalTypeEnum.Fbm,
            FractalOctaves = 5,
            FractalLacunarity = 2.08f,
            FractalGain = 0.52f,
            DomainWarpEnabled = true,
            DomainWarpType = FastNoiseLite.DomainWarpTypeEnum.SimplexReduced,
            DomainWarpAmplitude = 18.0f,
            DomainWarpFrequency = freq * 1.4f,
        };
        var img = fn.GetSeamlessImage(size, size, false, false, 0.22f);
        img.BumpMapToNormalMap(bumpStrength);
        img.GenerateMipmaps();
        return ImageTexture.CreateFromImage(img);
    }

    /// <summary>
    /// Generates a seamlessly tileable 512x512 PBR Riverbed Pebbles &amp; Stream Sand Albedo + Normal Map pair
    /// using multi-scale Cellular Voronoi stone silhouettes, per-stone natural mineral colors, sand fill &amp; Sobel normal map.
    /// </summary>
    private static (ImageTexture Albedo, ImageTexture Normal) GenerateRiverbedPebblesPbr(int size, int seed)
    {
        var stoneLarge = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.Cellular,
            Seed = seed,
            Frequency = 0.042f,
            CellularDistanceFunction = FastNoiseLite.CellularDistanceFunctionEnum.Euclidean,
            CellularReturnType = FastNoiseLite.CellularReturnTypeEnum.Distance2Sub,
            CellularJitter = 0.92f,
        };
        var stoneLargeId = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.Cellular,
            Seed = seed,
            Frequency = 0.042f,
            CellularDistanceFunction = FastNoiseLite.CellularDistanceFunctionEnum.Euclidean,
            CellularReturnType = FastNoiseLite.CellularReturnTypeEnum.CellValue,
            CellularJitter = 0.92f,
        };
        var stoneSmall = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.Cellular,
            Seed = seed + 37,
            Frequency = 0.095f,
            CellularDistanceFunction = FastNoiseLite.CellularDistanceFunctionEnum.Euclidean,
            CellularReturnType = FastNoiseLite.CellularReturnTypeEnum.Distance2Sub,
            CellularJitter = 0.95f,
        };
        var sandNoise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed + 83,
            Frequency = 0.065f,
            FractalType = FastNoiseLite.FractalTypeEnum.Fbm,
            FractalOctaves = 3,
        };

        var lgEdge = stoneLarge.GetSeamlessImage(size, size, false, false, 0.20f);
        var lgVal = stoneLargeId.GetSeamlessImage(size, size, false, false, 0.20f);
        var smEdge = stoneSmall.GetSeamlessImage(size, size, false, false, 0.20f);
        var sandImg = sandNoise.GetSeamlessImage(size, size, false, false, 0.20f);

        byte[] eL = lgEdge.GetData();
        byte[] vL = lgVal.GetData();
        byte[] eS = smEdge.GetData();
        byte[] sD = sandImg.GetData();

        byte[] albedoBytes = new byte[size * size * 3];
        byte[] heightBytes = new byte[size * size];

        Color[] stonePalette =
        {
            new(0.48f, 0.45f, 0.40f), // warm river slate
            new(0.64f, 0.56f, 0.43f), // golden sandstone cobble
            new(0.36f, 0.37f, 0.35f), // dark wet basalt pebble
            new(0.72f, 0.67f, 0.56f), // pale limestone pebble
            new(0.54f, 0.46f, 0.35f), // ochre river stone
            new(0.42f, 0.44f, 0.40f), // mossy grey cobble
        };

        int pxCount = size * size;
        int aOff = 0;
        for (int i = 0; i < pxCount; i++)
        {
            float dL = eL[i] * (1.0f / 255.0f);
            float idL = vL[i] * (1.0f / 255.0f);
            float dS = eS[i] * (1.0f / 255.0f);
            float sn = sD[i] * (1.0f / 255.0f);

            // Rounded river cobbles emerging from fine sandy silt crevices
            float mL = SmoothStep(0.06f, 0.34f, dL);
            float domeL = MathF.Sqrt(Math.Clamp(mL, 0.0f, 1.0f));
            float mS = SmoothStep(0.08f, 0.38f, dS);
            float domeS = MathF.Sqrt(Math.Clamp(mS, 0.0f, 1.0f));

            float useLarge = SmoothStep(0.32f, 0.56f, idL);
            float stoneH = MathF.Max(domeL * useLarge * 0.95f, domeS * 0.62f);
            float hVal = Math.Clamp(0.14f * sn + stoneH * 0.86f, 0.0f, 1.0f);
            heightBytes[i] = ToByte(hVal);

            // Sand between pebbles vs per-stone mineral tint + crevice AO
            var sandCol = new Color(0.62f, 0.54f, 0.39f) * (0.86f + 0.28f * sn);
            int pIdx = Math.Clamp((int)(idL * stonePalette.Length), 0, stonePalette.Length - 1);
            var stCol = stonePalette[pIdx] * (0.82f + 0.30f * (0.5f * sn + 0.5f * stoneH));
            float stoneMask = SmoothStep(0.14f, 0.40f, stoneH);
            var finalCol = sandCol.Lerp(stCol, stoneMask);
            float creviceAo = Mathf.Lerp(0.62f, 1.05f, SmoothStep(0.05f, 0.45f, stoneH));

            albedoBytes[aOff++] = ToByte(Math.Clamp(finalCol.R * creviceAo, 0.0f, 1.0f));
            albedoBytes[aOff++] = ToByte(Math.Clamp(finalCol.G * creviceAo, 0.0f, 1.0f));
            albedoBytes[aOff++] = ToByte(Math.Clamp(finalCol.B * creviceAo, 0.0f, 1.0f));
        }

        var albImg = Image.CreateFromData(size, size, false, Image.Format.Rgb8, albedoBytes);
        albImg.GenerateMipmaps();
        var nrmImg = Image.CreateFromData(size, size, false, Image.Format.L8, heightBytes);
        nrmImg.BumpMapToNormalMap(7.0f);
        nrmImg.GenerateMipmaps();
        return (ImageTexture.CreateFromImage(albImg), ImageTexture.CreateFromImage(nrmImg));
    }
}
