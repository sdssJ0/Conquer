using System;
using System.Collections.Generic;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Plan A — 3D Lighting &amp; Shadow Proxy rendered into an orthogonal SubViewport and composited
/// back onto the 2D watercolor battlefield.
///
/// Coordinate convention (1:1 exact meters):
///   2D world (mx, my) + elevation h  &lt;==&gt;  3D world (mx, h, my)
///   +X = East (right), +Y = Up (toward camera), +Z = South (down).
///   2D clockwise angle `a` around screen normal &lt;==&gt; 3D Y rotation `-a`.
///
/// All proxy geometry uses pure matte white placeholder materials so the 3D pass computes
/// pure physical illumination, soft PCF cast shadows, and warm night/raid OmniLight3D firelight.
/// </summary>
public partial class LightingProxy3D : Node2D
{
    private const float Pxm = RenderConstants.PixelsPerMeter;
    private const float ViewportScale = 0.65f;
    private const float TerrainMarginM = 52.0f;
    private const float TerrainStepM = 2.0f;
    private const float TerrainRebuildShiftM = 16.0f;
    private const int MaxTreeProxies = 4096;
    private const int MaxSoldierProxies = 10000;
    private const int FireLightPoolSize = 12;

    public bool Enabled { get; private set; } = true;
    public float LastSyncMs { get; private set; }
    public int ActiveTreeProxies { get; private set; }
    public int ActiveSoldierProxies { get; private set; }
    public int ActiveFireLights { get; private set; }

    private SubViewport _viewport;
    private WorldEnvironment _worldEnv;
    private Godot.Environment _envResource;
    private Camera3D _camera;
    private DirectionalLight3D _sunLight;
    private MeshInstance3D _terrainMesh;
    private Node3D _fortressRoot;
    private Node3D _villageRoot;
    private MultiMeshInstance3D _treeBatch;
    private MultiMeshInstance3D _soldierBatch;
    private readonly OmniLight3D[] _fireLights = new OmniLight3D[FireLightPoolSize];

    private StandardMaterial3D _matteWhiteMat;
    private StandardMaterial3D _matteTerrainMat;

    private Sprite2D _compositeSprite;
    private ShaderMaterial _compositeMat;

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
    private float _terrainMaxY = 24.0f;
    private bool _paused;

    private readonly List<Vector4> _treeScratch = new(1024);
    private readonly List<(Vector3 Pos, Color Col, float Energy, float Range, float Priority)> _fireScratch = new(32);

    public LightingProxy3D()
    {
        Name = "LightingProxy3D";

        _matteWhiteMat = new StandardMaterial3D
        {
            AlbedoColor = Colors.White,
            Roughness = 1.0f,
            Metallic = 0.0f,
            SpecularMode = BaseMaterial3D.SpecularModeEnum.Disabled,
        };
        _matteTerrainMat = new StandardMaterial3D
        {
            AlbedoColor = Colors.White,
            Roughness = 1.0f,
            Metallic = 0.0f,
            SpecularMode = BaseMaterial3D.SpecularModeEnum.Disabled,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            VertexColorUseAsAlbedo = true,
        };

        _viewport = new SubViewport
        {
            Name = "LightProxySubViewport",
            OwnWorld3D = true,
            TransparentBg = false,
            UseHdr2D = false,
            Disable3D = false,
            GuiDisableInput = true,
            HandleInputLocally = false,
            Msaa3D = Viewport.Msaa.Msaa2X,
            PositionalShadowAtlasSize = 1024,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            Size = new Vector2I(640, 360),
        };
        AddChild(_viewport);

        _envResource = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.72f, 0.72f, 0.72f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.56f, 0.62f, 0.74f),
            AmbientLightEnergy = 0.55f,
            TonemapMode = Godot.Environment.ToneMapper.Linear,
        };
        _worldEnv = new WorldEnvironment { Name = "ProxyEnv", Environment = _envResource };
        _viewport.AddChild(_worldEnv);

        _camera = new Camera3D
        {
            Name = "ProxyOrthoCam",
            Projection = Camera3D.ProjectionType.Orthogonal,
            KeepAspect = Camera3D.KeepAspectEnum.Height,
            Size = 96.0f,
            Near = 1.0f,
            Far = 420.0f,
            Position = new Vector3(0.0f, 150.0f, 0.0f),
            Rotation = new Vector3(-MathF.PI * 0.5f, 0.0f, 0.0f),
            Current = true,
        };
        _viewport.AddChild(_camera);

        _sunLight = new DirectionalLight3D
        {
            Name = "ProxySunLight",
            LightColor = new Color(1.0f, 0.96f, 0.88f),
            LightEnergy = 0.88f,
            ShadowEnabled = true,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Orthogonal,
            DirectionalShadowMaxDistance = 240.0f,
            ShadowBias = 0.05f,
            ShadowNormalBias = 1.25f,
            ShadowBlur = 2.0f,
            ShadowOpacity = 0.88f,
        };
        _viewport.AddChild(_sunLight);

        _terrainMesh = new MeshInstance3D
        {
            Name = "TerrainHeightProxy",
            MaterialOverride = _matteTerrainMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        _viewport.AddChild(_terrainMesh);

        _fortressRoot = new Node3D { Name = "FortressProxies" };
        _viewport.AddChild(_fortressRoot);

        _villageRoot = new Node3D { Name = "VillageProxies" };
        _viewport.AddChild(_villageRoot);

        var treeSphere = new SphereMesh
        {
            Radius = 1.0f,
            Height = 2.0f,
            RadialSegments = 10,
            Rings = 6,
            Material = _matteWhiteMat,
        };
        var treeMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = treeSphere,
            InstanceCount = MaxTreeProxies,
            VisibleInstanceCount = 0,
        };
        _treeBatch = new MultiMeshInstance3D
        {
            Name = "TreeCanopyProxies",
            Multimesh = treeMm,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        _viewport.AddChild(_treeBatch);

        var soldierCapsule = new CapsuleMesh
        {
            Radius = 0.44f,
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
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        _viewport.AddChild(_soldierBatch);

        for (int i = 0; i < FireLightPoolSize; i++)
        {
            var omni = new OmniLight3D
            {
                Name = $"FireLight_{i}",
                Visible = false,
                LightColor = new Color(1.0f, 0.42f, 0.06f),
                LightEnergy = 3.2f,
                OmniRange = 28.0f,
                OmniAttenuation = 1.15f,
                // Keep campfires & building lights as smooth radial glow pools (no spiky soldier-beam streaks!)
                ShadowEnabled = false,
            };
            _viewport.AddChild(omni);
            _fireLights[i] = omni;
        }

        _compositeMat = new ShaderMaterial
        {
            Shader = ResourceLoader.Load<Shader>("res://assets/shaders/lighting_3d_composite.gdshader"),
        };
        _compositeSprite = new Sprite2D
        {
            Name = "Lighting3DComposite",
            ZIndex = RenderConstants.ZTreeCanopy + 1,
            Centered = false,
            TextureFilter = TextureFilterEnum.Linear,
            Material = _compositeMat,
            Visible = Enabled,
        };
        AddChild(_compositeSprite);
    }

    public override void _Ready()
    {
        var tex = _viewport.GetTexture();
        _compositeSprite.Texture = tex;
        _compositeMat.SetShaderParameter("light_proxy_tex", tex);
        RenderingServer.FramePreDraw += AlignCamera;
        ApplyEnabledState();
    }

    public override void _ExitTree()
    {
        RenderingServer.FramePreDraw -= AlignCamera;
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
        if (_viewport != null)
        {
            _viewport.RenderTargetUpdateMode = !Enabled
                ? SubViewport.UpdateMode.Disabled
                : (_paused ? SubViewport.UpdateMode.Once : SubViewport.UpdateMode.Always);
        }
        RenderingServer.GlobalShaderParameterSet("battle_3d_lighting_active", Enabled ? 1.0f : 0.0f);
    }

    public void SyncAtmosphere(WorldClock.VisualState st, WorldClock.Weather weather)
    {
        if (_sunLight == null || _envResource == null || _compositeMat == null) return;

        // Map WorldClock LightDir (x=East, y=South, z=Up) into 3D (x=East, y=Up, z=South).
        // Slightly lower sun elevation at dawn/dusk for richer dramatic shadows.
        float night = st.NightFactor;
        var ld = st.LightDir;
        float elev = Math.Clamp(ld.Z * Mathf.Lerp(0.88f, 1.08f, night), 0.22f, 0.85f);
        var toLight = new Vector3(ld.X, elev, ld.Y).Normalized();
        _sunLight.LookAtFromPosition(toLight * 120.0f, Vector3.Zero, Vector3.Up);

        float weatherSoften = weather switch
        {
            WorldClock.Weather.Rain => 0.62f,
            WorldClock.Weather.Fog => 0.82f,
            _ => 0.0f,
        };

        // Sun / moon directional color & energy + cool ambient sky fill.
        var dayCol = new Color(1.0f, 0.96f, 0.88f).Lerp(new Color(1.0f, 0.78f, 0.56f), Math.Clamp(1.0f - ld.Z * 1.6f, 0.0f, 0.7f));
        var moonCol = new Color(0.68f, 0.80f, 1.0f);
        _sunLight.LightColor = dayCol.Lerp(moonCol, night);

        float baseSunEnergy = Mathf.Lerp(0.92f, 0.42f, night) * Mathf.Lerp(1.0f, 0.30f, weatherSoften);
        _sunLight.LightEnergy = baseSunEnergy;
        _sunLight.ShadowBlur = Mathf.Lerp(1.8f, 3.6f, weatherSoften);
        _sunLight.ShadowOpacity = Mathf.Lerp(0.90f, 0.48f, weatherSoften);

        var dayAmb = new Color(0.58f, 0.65f, 0.78f);
        var nightAmb = new Color(0.32f, 0.40f, 0.58f);
        _envResource.AmbientLightColor = dayAmb.Lerp(nightAmb, night);
        _envResource.AmbientLightEnergy = Mathf.Lerp(0.46f, 0.68f, weatherSoften) * Mathf.Lerp(1.0f, 0.72f, night);

        // Calibrate neutral_lit so flat sunlit terrain maps near 1.0 (zero muddy darkening!).
        float expectedLit = Math.Clamp(_envResource.AmbientLightEnergy * 0.62f + baseSunEnergy * MathF.Max(0.20f, toLight.Y), 0.24f, 0.92f);
        _compositeMat.SetShaderParameter("neutral_lit", expectedLit);
        _compositeMat.SetShaderParameter("night_factor", night);
        _compositeMat.SetShaderParameter("weather_soften", weatherSoften);
        _compositeMat.SetShaderParameter("shadow_pigment", new Vector3(
            Mathf.Lerp(0.47f, 0.34f, night),
            Mathf.Lerp(0.55f, 0.42f, night),
            Mathf.Lerp(0.71f, 0.62f, night)));
        _compositeMat.SetShaderParameter("sun_pigment", new Vector3(
            Mathf.Lerp(1.07f, 0.94f, night),
            Mathf.Lerp(1.02f, 0.98f, night),
            Mathf.Lerp(0.92f, 1.08f, night)));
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
                _compositeMat.SetShaderParameter("fog_rect", fogRect);
                _compositeMat.SetShaderParameter("fog_texture", fogLayer.CanopyTexture());
            }
        }

        SyncTerrainMesh(world, cameraCenterM, viewHalfSizeM);
        SyncFortresses(world);
        SyncVillages(world);
        SyncTrees(world, forestCanopy);
        SyncSoldiers(world, cameraCenterM, viewHalfSizeM);
        SyncFireLights(world, cameraCenterM, viewHalfSizeM, clockSec);

        if (_paused && _viewport != null)
            _viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;

        LastSyncMs = (Time.GetTicksUsec() - t0) * 0.001f;
    }

    private void AlignCamera()
    {
        if (!Enabled || !IsInsideTree() || _viewport == null || _camera == null || _compositeSprite == null)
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
        if (_paused) _viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;

        int subW = Math.Max(128, (int)MathF.Round(frame.X * ViewportScale));
        int subH = Math.Max(72, (int)MathF.Round(frame.Y * ViewportScale));
        var desiredSize = new Vector2I(subW, subH);
        if (_viewport.Size != desiredSize)
            _viewport.Size = desiredSize;

        float zoom = MathF.Max(0.02f, canvas.X.Length());
        var invCanvas = canvas.AffineInverse();
        var centerPx = invCanvas * (frameF * 0.5f);
        var centerM = centerPx / Pxm;
        float visHeightM = frameF.Y / (zoom * Pxm);
        float visWidthM = frameF.X / (zoom * Pxm);

        _camera.Size = visHeightM;
        _camera.Position = new Vector3(centerM.X, _terrainMaxY + 140.0f, centerM.Y);
        _camera.Far = _terrainMaxY + 260.0f;

        // Keep Orthogonal DirectionalLight3D shadow frustum tight to the current camera span.
        if (_sunLight != null)
        {
            float span = MathF.Max(visWidthM, visHeightM);
            _sunLight.DirectionalShadowMaxDistance = Math.Clamp(span * 1.65f + 60.0f, 110.0f, 440.0f);
        }

        // Exact pixel-to-screen mapping back onto the 2D battlefield canvas.
        var spriteScale = new Vector2(frameF.X / subW, frameF.Y / subH);
        _compositeSprite.GlobalTransform = invCanvas * Transform2D.Identity.Scaled(spriteScale);
    }

    private void SyncTerrainMesh(BattleWorld world, Vector2 centerM, Vector2 halfSizeM)
    {
        var terrain = world.Terrain;
        if (terrain == null) return;

        float neededHalf = MathF.Max(halfSizeM.X, halfSizeM.Y) + TerrainMarginM;
        bool terrainChanged = terrain != _lastTerrainRef || world.LandformVersion != _lastLandformVer;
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
            return;
        }

        // Snap origin to step grid to minimize shadow shimmer while panning.
        float step = neededHalf > 160.0f ? 3.5f : TerrainStepM;
        float minX = MathF.Floor((centerM.X - neededHalf) / step) * step;
        float minZ = MathF.Floor((centerM.Y - neededHalf) / step) * step;
        int cols = Math.Clamp((int)MathF.Ceiling((neededHalf * 2.0f) / step) + 1, 8, 160);
        int rows = cols;

        int vCount = cols * rows;
        var verts = new Vector3[vCount];
        var norms = new Vector3[vCount];
        var heights = new float[vCount];
        var colors = new Color[vCount];
        float maxY = 4.0f;

        int vi = 0;
        for (int rz = 0; rz < rows; rz++)
        {
            float wz = minZ + rz * step;
            for (int cx = 0; cx < cols; cx++)
            {
                float wx = minX + cx * step;
                float h = terrain.GetHeight(new Vector2(wx, wz));
                if (h > maxY) maxY = h;
                var g = terrain.GetGradient(new Vector2(wx, wz));
                heights[vi] = h;
                verts[vi] = new Vector3(wx, h, wz);
                norms[vi] = new Vector3(-g.X, 1.0f, -g.Y).Normalized();
                vi++;
            }
        }
        _terrainMaxY = maxY;

        // Compute 3D mountain curvature AO (valleys deepen naturally, ridges lift cleanly)
        // Stored as neutral grayscale vertex albedo so it enriches 3D-to-2D mountain relief without distorting firelight chroma.
        for (int rz = 0; rz < rows; rz++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int idx = rz * cols + cx;
                float hC = heights[idx];
                float hL = heights[rz * cols + Math.Max(0, cx - 1)];
                float hR = heights[rz * cols + Math.Min(cols - 1, cx + 1)];
                float hU = heights[Math.Max(0, rz - 1) * cols + cx];
                float hD = heights[Math.Min(rows - 1, rz + 1) * cols + cx];
                float laplacian = hC - 0.25f * (hL + hR + hU + hD); // >0 ridge, <0 valley
                float ao = Math.Clamp(0.98f + laplacian * 0.14f, 0.78f, 1.08f);
                colors[idx] = new Color(ao, ao, ao, 1.0f);
            }
        }

        int qCount = (cols - 1) * (rows - 1);
        var indices = new int[qCount * 6];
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
                indices[ii++] = i00; indices[ii++] = i10; indices[ii++] = i11;
                indices[ii++] = i00; indices[ii++] = i11; indices[ii++] = i01;
            }
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.Normal] = norms;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        _terrainMesh.Mesh = mesh;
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
                // Field camp pitched command tent placeholder
                AddPitchedHouseProxy(_fortressRoot, new Vector3(fort.KeepPos.X, keepBaseY, fort.KeepPos.Y),
                    4.6f, 1.4f, 1.8f, 4.2f, 0.0f);
                continue;
            }

            // Keep / Citadel center stepped stone plinth (matches 2D keep_plinth.png so garrison stands on top cleanly)
            AddBoxProxy(_fortressRoot, new Vector3(fort.KeepPos.X, keepBaseY + 0.7f, fort.KeepPos.Y),
                new Vector3(5.6f, 1.4f, 5.6f), 0.0f);

            // Courtyard layout buildings with dual-slope pitched roofs (sunlit & shaded roof planes!)
            if (fort.Layout != null && !fort.Layout.IsEmpty && fort.Layout.Buildings != null)
            {
                foreach (var b in fort.Layout.Buildings)
                {
                    float by = terrain != null ? terrain.GetHeight(b.Pos) : keepBaseY;
                    AddPitchedHouseProxy(_fortressRoot, new Vector3(b.Pos.X, by, b.Pos.Y),
                        b.Size.X, 2.4f, 2.0f, b.Size.Y, -b.Angle);
                }
            }

            foreach (int segId in fort.WallSegmentIds)
            {
                var seg = fsys.WallSegments[segId];
                if (seg.IsBreached) continue;
                float baseY = seg.BaseHeight;
                float h = MathF.Max(2.5f, seg.WallHeight);

                if (seg.Kind == FortressSystem.KindTower)
                {
                    float r = MathF.Max(seg.HalfThickness, seg.HalfLength) * 1.12f;
                    float th = h + 1.3f;
                    AddCrenellatedTowerProxy(_fortressRoot, new Vector3(seg.Center.X, baseY, seg.Center.Y), r, th);
                }
                else if (seg.Kind == FortressSystem.KindGate)
                {
                    // Gatehouse towers flanking the passage + bridge lintel + battlements; door slab only when closed.
                    float gateH = h + 1.4f;
                    float wingW = MathF.Max(2.2f, seg.GateWingWidth);
                    var tangent = Vector2.FromAngle(seg.Angle);
                    var leftP = seg.Center - tangent * (seg.HalfLength + wingW * 0.5f);
                    var rightP = seg.Center + tangent * (seg.HalfLength + wingW * 0.5f);
                    float thick = seg.HalfThickness * 2.2f;
                    AddBoxProxy(_fortressRoot, new Vector3(leftP.X, baseY + gateH * 0.5f, leftP.Y),
                        new Vector3(wingW, gateH, thick), -seg.Angle);
                    AddBoxProxy(_fortressRoot, new Vector3(rightP.X, baseY + gateH * 0.5f, rightP.Y),
                        new Vector3(wingW, gateH, thick), -seg.Angle);

                    // Top walkway / lintel over the gate passage
                    float lintelH = 2.0f;
                    AddBoxProxy(_fortressRoot, new Vector3(seg.Center.X, baseY + h - lintelH * 0.5f, seg.Center.Y),
                        new Vector3(seg.HalfLength * 2.0f, lintelH, seg.HalfThickness * 2.0f), -seg.Angle);

                    if (!seg.IsGateOpen)
                    {
                        AddBoxProxy(_fortressRoot, new Vector3(seg.Center.X, baseY + (h - lintelH) * 0.5f, seg.Center.Y),
                            new Vector3(seg.HalfLength * 1.92f, MathF.Max(1.0f, h - lintelH), seg.HalfThickness * 0.85f), -seg.Angle);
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
                5.8f, 2.2f, 2.1f, 4.2f, 0.0f);

            foreach (var h in v.Houses)
            {
                var p = v.Center + h.Offset;
                float hy = terrain != null ? terrain.GetHeight(p) : hallY;
                AddPitchedHouseProxy(_villageRoot, new Vector3(p.X, hy, p.Y),
                    h.Size.X, 1.55f, 1.55f, h.Size.Y, -h.Angle);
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
            float crownH = r * 0.78f;
            float centerY = h + r * 1.15f;
            var basis = Basis.Identity.Scaled(new Vector3(r * 0.92f, crownH, r * 0.92f));
            mm.SetInstanceTransform(i, new Transform3D(basis, new Vector3(t.X, centerY, t.Y)));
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

        var cull = new Rect2(cameraCenterM - viewHalfSizeM, viewHalfSizeM * 2.0f).Grow(16.0f);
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
                basis = new Basis(Vector3.Up, -facing) * Basis.FromScale(new Vector3(1.55f, 1.38f, 1.05f));
                lift = 1.25f;
            }
            else
            {
                basis = Basis.Identity.Scaled(new Vector3(0.95f, 1.0f, 0.95f));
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

        // 1. Raided villages burn brightly even in daylight; peaceful villages glow warmly at dusk/night.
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
                        new Color(1.0f, 0.34f, 0.05f), 4.6f * flick, 38.0f, 100.0f));
                }
                else if (v.State != VillageState.Razed && night > 0.12f)
                {
                    float flick = 0.94f + 0.08f * MathF.Sin(clockSec * 5.2f + v.Id * 1.9f);
                    _fireScratch.Add((new Vector3(v.Center.X, h + 5.2f, v.Center.Y),
                        new Color(1.0f, 0.44f, 0.08f), 2.9f * night * flick, 30.0f, 40.0f));
                }
            }
        }

        // 2. Fortress keeps, gatehouses & camps glow warmly as soft pools at dusk/night.
        if (night > 0.12f && world.Fortresses != null)
        {
            foreach (var f in world.Fortresses.Fortresses)
            {
                if (!cull.HasPoint(f.KeepPos)) continue;
                float h = terrain != null ? terrain.GetHeight(f.KeepPos) : 0.0f;
                float flick = 0.94f + 0.07f * MathF.Sin(clockSec * 6.4f + f.Id * 3.1f);
                _fireScratch.Add((new Vector3(f.KeepPos.X, h + 6.5f, f.KeepPos.Y),
                    new Color(1.0f, 0.42f, 0.07f), 3.4f * night * flick, 36.0f, 70.0f));
                foreach (int segId in f.WallSegmentIds)
                {
                    var seg = world.Fortresses.WallSegments[segId];
                    if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached && cull.HasPoint(seg.Center))
                    {
                        _fireScratch.Add((new Vector3(seg.Center.X, seg.BaseHeight + seg.WallHeight + 2.8f, seg.Center.Y),
                            new Color(1.0f, 0.42f, 0.07f), 2.8f * night * flick, 28.0f, 68.0f));
                        break;
                    }
                }
            }
        }

        // 3. Sleeping camps & player general personal torchlight as smooth halo pools at night.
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
                    isCampFire ? new Color(1.0f, 0.40f, 0.06f) : new Color(1.0f, 0.46f, 0.10f),
                    (isCampFire ? 3.2f : 2.4f) * night * flick,
                    isCampFire ? 30.0f : 24.0f,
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
            }
            else
            {
                light.Visible = false;
            }
        }
        ActiveFireLights = active;
    }

    private void AddBoxProxy(Node3D parent, Vector3 pos, Vector3 size, float rotY)
    {
        var box = new BoxMesh { Size = size, Material = _matteWhiteMat };
        var node = new MeshInstance3D
        {
            Mesh = box,
            Position = pos,
            Rotation = new Vector3(0.0f, rotY, 0.0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        parent.AddChild(node);
    }

    /// <summary>
    /// Dual-slope pitched gable roof house proxy (ridge along local X) so opposite roof planes
    /// catch sunlight &amp; cool shade naturally as the sun moves.
    /// </summary>
    private void AddPitchedHouseProxy(Node3D parent, Vector3 baseCenter, float lengthX, float wallH, float ridgeH, float widthZ, float rotY)
    {
        float hx = lengthX * 0.5f;
        float hz = widthZ * 0.5f;
        float topY = wallH + ridgeH;

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(_matteWhiteMat);

        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            // Godot uses clockwise front-face winding, so outward normal is (c - a) x (b - a).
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

        // Base & eave corners
        Vector3 b00 = new(-hx, 0, -hz), b10 = new(hx, 0, -hz), b11 = new(hx, 0, hz), b01 = new(-hx, 0, hz);
        Vector3 e00 = new(-hx, wallH, -hz), e10 = new(hx, wallH, -hz), e11 = new(hx, wallH, hz), e01 = new(-hx, wallH, hz);
        Vector3 r0 = new(-hx, topY, 0), r1 = new(hx, topY, 0);

        // 4 vertical walls (outward normals)
        Quad(b00, b10, e10, e00); // -Z (North)
        Quad(b11, b01, e01, e11); // +Z (South)
        Quad(b10, b11, e11, e10); // +X (East)
        Quad(b01, b00, e00, e01); // -X (West)

        // Two pitched roof slopes (distinct upward-tilted normals!)
        Quad(e00, e10, r1, r0);   // North slope (-Z, +Y)
        Quad(r0, r1, e11, e01);   // South slope (+Z, +Y)

        // Two gable end triangles
        Tri(e10, e11, r1);
        Tri(e01, e00, r0);

        var node = new MeshInstance3D
        {
            Mesh = st.Commit(),
            Position = baseCenter,
            Rotation = new Vector3(0.0f, rotY, 0.0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        };
        parent.AddChild(node);
    }

    /// <summary>
    /// Castle wall proxy with crenellated outer parapet merlons (垛口) merged into a single mesh.
    /// </summary>
    private void AddCrenellatedWallProxy(Node3D parent, FortressSystem.WallSegment seg, float baseY, float h)
    {
        float fullLen = seg.HalfLength * 2.0f;
        float fullThick = seg.HalfThickness * 2.0f;

        // Main wall curtain body
        AddBoxProxy(parent, new Vector3(seg.Center.X, baseY + h * 0.5f, seg.Center.Y),
            new Vector3(fullLen, h, fullThick), -seg.Angle);

        // Outer parapet crenellations (merlons) along outward face
        const float merlonPitch = 2.35f;
        const float merlonW = 1.15f;
        const float merlonH = 1.15f;
        const float merlonThick = 0.72f;
        int count = Math.Max(2, (int)MathF.Floor((fullLen - 0.6f) / merlonPitch));
        var tangent = Vector2.FromAngle(seg.Angle);
        var outEdge = seg.OutwardNormal * (seg.HalfThickness - merlonThick * 0.5f);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(_matteWhiteMat);

        for (int i = 0; i < count; i++)
        {
            float t = (i + 0.5f) / count - 0.5f;
            float along = t * (fullLen - 0.8f);
            var mp = seg.Center + tangent * along + outEdge;
            AppendRotatedBox(st, new Vector3(mp.X, baseY + h + merlonH * 0.5f, mp.Y),
                new Vector3(merlonW, merlonH, merlonThick), -seg.Angle);
        }

        parent.AddChild(new MeshInstance3D
        {
            Mesh = st.Commit(),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        });
    }

    /// <summary>
    /// Cylindrical corner tower with an 8-merlon battlement crown ring.
    /// </summary>
    private void AddCrenellatedTowerProxy(Node3D parent, Vector3 baseCenter, float r, float th)
    {
        var cyl = new CylinderMesh
        {
            TopRadius = r,
            BottomRadius = r * 1.04f,
            Height = th,
            RadialSegments = 14,
            Material = _matteWhiteMat,
        };
        parent.AddChild(new MeshInstance3D
        {
            Mesh = cyl,
            Position = new Vector3(baseCenter.X, baseCenter.Y + th * 0.5f, baseCenter.Z),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        });

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.SetMaterial(_matteWhiteMat);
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
        parent.AddChild(new MeshInstance3D
        {
            Mesh = st.Commit(),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
        });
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
        Q(v010, v110, v111, v011); // +Y top
        Q(v000, v100, v110, v010); // -Z
        Q(v101, v001, v011, v111); // +Z
        Q(v100, v101, v111, v110); // +X
        Q(v001, v000, v010, v011); // -X
    }
}
