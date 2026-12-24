using System;
using System.Collections.Generic;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Two-pass watercolor forest canopy &amp; cast-shadow SubViewport compositor.
/// Ported from src/render/forest_canopy_layer.gd.
/// </summary>
public partial class ForestCanopyLayer : Node2D
{
    public const int Variants = 8;
    public const int BufferBorder = 32;
    public const int CapacityPerVariant = 1536;

    private readonly List<MultiMeshInstance2D> _canopies = new(Variants);
    private SubViewport _buffer;
    private Sprite2D _shade;
    private Sprite2D _canopy;
    private ShaderMaterial _shadowMaterial;
    private ShaderMaterial _foliageMaterial;
    private Transform2D _lastCanvas = Transform2D.Identity;
    private Vector2I _lastSize = Vector2I.Zero;

    private readonly Dictionary<Vector2I, Vector4[]> _visibleChunks = new();
    private readonly List<Vector2I> _layout = new();
    private Rect2I _window;
    private int _loadedCount = -1;
    private TerrainField _terrain;
    private int _terrainVersion = -1;
    private int _structureVersion = -1;
    private int _fortCount = -1;
    private readonly List<Rect2> _forts = new();
    private ForestDistribution _distribution;
    private Vector4 _fogCoverage;
    private Vector4 _hoverWindow;
    private bool _external3DShadows;
    public int TreeLayoutVersion { get; private set; }
    public Vector4 HoverWindow => _hoverWindow;
    private readonly List<Vector4> _activeTrees = new(1024);

    public ForestCanopyLayer()
    {
        Name = "ForestCanopies";
        _buffer = new SubViewport
        {
            Name = "CanopySubViewport",
            World2D = new World2D(),
            TransparentBg = true,
            UseHdr2D = true,
            Disable3D = true,
            GuiDisableInput = true,
            HandleInputLocally = false,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
        };
        AddChild(_buffer);

        _canopy = MakeComposite("ForestCanopyQuad", RenderConstants.ZTreeCanopy, false);
        _shade = MakeComposite("ForestShadowQuad", RenderConstants.ZTreeShadow, true);
        _foliageMaterial = (ShaderMaterial)_canopy.Material;
        _foliageMaterial.SetShaderParameter("fog_paper", ResourceLoader.Load<Texture2D>("res://assets/terrain/parchment_wash_tex.png"));
        _shadowMaterial = (ShaderMaterial)_shade.Material;

        var accumulation = new ShaderMaterial { Shader = ResourceLoader.Load<Shader>("res://assets/shaders/tree_canopy_pass1_accum.gdshader") };
        var quad = new QuadMesh();
        for (int v = 0; v < Variants; v++)
            _canopies.Add(MakeBatch(quad, LoadCanopy(v), accumulation));
        SetActive(false);
    }

    public override void _Ready()
    {
        _canopy.Texture = _buffer.GetTexture();
        _shade.Texture = _buffer.GetTexture();
        _foliageMaterial.SetShaderParameter("canopy_buffer", _canopy.Texture);
        _shadowMaterial.SetShaderParameter("canopy_buffer", _shade.Texture);
        RenderingServer.FramePreDraw += AlignCanvas;
    }

    public override void _ExitTree()
    {
        RenderingServer.FramePreDraw -= AlignCanvas;
    }

    private Vector2 _shadowOffset = ForestDistribution.ShadowOffset;
    public void SetLightDirection(Vector3 light)
    {
        _shadowOffset = -new Vector2(light.X, light.Y) * 0.82f;
        if (_lastSize.X > 0 && _shadowMaterial != null)
            UpdateShadowOffset(_lastCanvas);
    }

    private void UpdateShadowOffset(Transform2D canvas)
    {
        var shift = canvas.BasisXform(_shadowOffset * RenderConstants.PixelsPerMeter);
        _shadowMaterial.SetShaderParameter("shadow_uv", shift / new Vector2(_buffer.Size.X, _buffer.Size.Y));
    }

    public void SetAtmosphere(Color treeTint, float autumn, float treeSnow, Color atmoTint)
    {
        if (_foliageMaterial == null) return;
        _foliageMaterial.SetShaderParameter("season_tree_tint", new Vector3(treeTint.R, treeTint.G, treeTint.B));
        _foliageMaterial.SetShaderParameter("season_autumn", autumn);
        _foliageMaterial.SetShaderParameter("season_snow", treeSnow);
        _foliageMaterial.SetShaderParameter("atmo_tint", new Vector3(atmoTint.R, atmoTint.G, atmoTint.B));
    }

    private Sprite2D MakeComposite(string label, int z, bool shadows)
    {
        var shader = new ShaderMaterial { Shader = ResourceLoader.Load<Shader>("res://assets/shaders/tree_canopy_pass2_composite.gdshader") };
        shader.SetShaderParameter("shadow_pass", shadows);
        var sprite = new Sprite2D
        {
            Name = label,
            ZIndex = z,
            Centered = false,
            TextureFilter = TextureFilterEnum.Linear,
            Material = shader,
        };
        AddChild(sprite);
        return sprite;
    }

    private MultiMeshInstance2D MakeBatch(QuadMesh quad, Texture2D texture, ShaderMaterial shader)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform2D,
            UseColors = true,
            UseCustomData = true,
            Mesh = quad,
            InstanceCount = CapacityPerVariant,
            VisibleInstanceCount = 0,
        };
        var instance = new MultiMeshInstance2D
        {
            Name = "WatercolorCanopy",
            Texture = texture,
            TextureFilter = TextureFilterEnum.LinearWithMipmaps,
            Material = shader,
            Multimesh = mm,
        };
        _buffer.AddChild(instance, true);
        return instance;
    }

    private bool _paused;

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (_canopy.Visible) SetActive(true);
    }

    public void SetExternal3DShadows(bool enabled)
    {
        if (_external3DShadows == enabled) return;
        _external3DShadows = enabled;
        SetActive(_activeTrees.Count > 0);
    }

    public void CopyVisibleTrees(List<Vector4> dest, int maxCount)
    {
        int n = Math.Min(_activeTrees.Count, maxCount);
        for (int i = 0; i < n; i++) dest.Add(_activeTrees[i]);
    }

    private void SetActive(bool active)
    {
        bool show2D = active && !_external3DShadows;
        _buffer.RenderTargetUpdateMode = !show2D ? SubViewport.UpdateMode.Disabled : _paused ? SubViewport.UpdateMode.Once : SubViewport.UpdateMode.Always;
        _canopy.Visible = show2D;
        _shade.Visible = show2D;
    }

    private void AlignCanvas()
    {
        if (!_canopy.Visible || !IsInsideTree()) return;
        var viewport = GetViewport();
        var frameF = viewport.GetVisibleRect().Size;
        var frame = new Vector2I((int)frameF.X, (int)frameF.Y);
        var canvas = viewport.CanvasTransform;
        if (frame.X < 1 || frame.Y < 1 || (frame == _lastSize && canvas == _lastCanvas)) return;
        if (_paused) _buffer.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        _lastSize = frame;
        _lastCanvas = canvas;
        var pad = Vector2.One * BufferBorder;
        var desiredSize = frame + new Vector2I(BufferBorder * 2, BufferBorder * 2);
        if (_buffer.Size != desiredSize) _buffer.Size = desiredSize;

        var extended = canvas;
        extended.Origin += pad;
        _buffer.CanvasTransform = extended;
        var inverse = extended.AffineInverse();
        _canopy.GlobalTransform = inverse;
        _shade.GlobalTransform = inverse;
        UpdateShadowOffset(canvas);
        _foliageMaterial.SetShaderParameter("pixels_per_meter", canvas.X.Length() * RenderConstants.PixelsPerMeter);
    }

    private static Texture2D LoadCanopy(int variant)
    {
        string path = $"res://assets/env/tree_canopy_watercolor_{variant}.png";
        if (ResourceLoader.Exists(path)) return ResourceLoader.Load<Texture2D>(path);
        var source = Image.LoadFromFile(path);
        source.GenerateMipmaps();
        return ImageTexture.CreateFromImage(source);
    }

    public void Sync(BattleWorld world, Rect2 area, Dictionary<Vector2I, TerrainLayer.ChunkVisualNode> loaded, FogOfWarLayer fog)
    {
        var field = world?.Terrain;
        int revision = world?.LandformVersion ?? -1;
        if (field != _terrain || revision != _terrainVersion)
        {
            _terrain = field;
            _terrainVersion = revision;
            _structureVersion = -1;
            ClearChunks();
            if (field != null)
            {
                if (field.WorldGen != null) _distribution = field.WorldGen.ForestDistribution;
                else
                {
                    _distribution = new ForestDistribution();
                    _distribution.set_seed((int)world.Rng.Seed);
                    _distribution.forest_edge_threshold = field.ForestThreshold();
                }
            }
        }
        if (field == null || (field.IsFlat && !field.HasFixedForest)) return;

        var fogRect = fog.CanopyCoverage();
        if (fogRect != _fogCoverage)
        {
            _fogCoverage = fogRect;
            _foliageMaterial.SetShaderParameter("fog_rect", fogRect);
            _foliageMaterial.SetShaderParameter("fog_texture", fog.CanopyTexture());
        }
        SyncFortBounds(world);

        var sampleArea = area.Grow(_distribution.base_canopy_radius * 1.9f);
        if (!world.IsInfiniteWorld)
        {
            sampleArea = sampleArea.Intersection(field.GetWorldRect());
            if (!sampleArea.HasArea()) { ClearChunks(); return; }
        }

        const float step = TerrainField.ChunkSizeM;
        var low = new Vector2I((int)MathF.Floor(sampleArea.Position.X / step), (int)MathF.Floor(sampleArea.Position.Y / step));
        var high = new Vector2I((int)MathF.Floor(sampleArea.End.X / step), (int)MathF.Floor(sampleArea.End.Y / step));
        var window = new Rect2I(low, high - low + Vector2I.One);
        if (window == _window && _loadedCount == loaded.Count) return;
        _window = window;
        _loadedCount = loaded.Count;

        var keys = new List<Vector2I>();
        for (int y = low.Y; y <= high.Y; y++)
            for (int x = low.X; x <= high.X; x++)
            {
                var key = new Vector2I(x, y);
                if (!world.IsInfiniteWorld || loaded.ContainsKey(key)) keys.Add(key);
            }
        if (ListsEqual(keys, _layout)) return;

        bool appendOnly = _layout.Count > 0 && keys.Count > _layout.Count;
        if (appendOnly)
        {
            foreach (var key in _layout)
                if (!window.HasPoint(key) || (world.IsInfiniteWorld && !loaded.ContainsKey(key))) { appendOnly = false; break; }
        }
        var previous = appendOnly ? new HashSet<Vector2I>(_layout) : null;
        _layout.Clear(); _layout.AddRange(keys);

        var stale = new List<Vector2I>();
        var keepWin = window.Grow(1);
        foreach (var k in _visibleChunks.Keys) if (!keepWin.HasPoint(k)) stale.Add(k);
        foreach (var k in stale) _visibleChunks.Remove(k);

        var count = new int[Variants];
        if (appendOnly)
            for (int i = 0; i < Variants; i++) count[i] = _canopies[i].Multimesh.VisibleInstanceCount;
        else
            _activeTrees.Clear();

        foreach (var key in keys)
        {
            if (appendOnly && previous.Contains(key)) continue;
            loaded.TryGetValue(key, out var node);
            bool prepared = node != null && node.Prepared;
            if (!_visibleChunks.TryGetValue(key, out var chunkTrees))
            {
                var rect = new Rect2(new Vector2(key.X, key.Y) * step, Vector2.One * step);
                chunkTrees = prepared ? node.Trees : _distribution.BuildChunk(rect, field, _forts);
                _visibleChunks[key] = chunkTrees;
            }
            for (int ti = 0; ti < chunkTrees.Length; ti++)
            {
                var tree = chunkTrees[ti];
                if (node != null && node.OnRoad(new Vector2(tree.X, tree.Y), 1.4f + tree.Z * 0.65f)) continue;
                _activeTrees.Add(tree);
                int style = (int)tree.W;
                int variant = (style & 3) + (((style >> 20) & 1) * 4);
                if (count[variant] < CapacityPerVariant)
                {
                    Upload(tree, variant, count[variant], prepared && ti < node.TreeColors.Length ? node.TreeColors[ti] : Colors.Transparent);
                    count[variant]++;
                }
            }
        }
        TreeLayoutVersion++;
        int total = 0;
        for (int i = 0; i < Variants; i++)
        {
            _canopies[i].Multimesh.VisibleInstanceCount = count[i];
            total += count[i];
        }
        SetActive(total > 0);
        AlignCanvas();
    }

    private void SyncFortBounds(BattleWorld world)
    {
        var fortresses = world.Fortresses.Fortresses;
        if (world.StructureVersion == _structureVersion && fortresses.Count == _fortCount) return;
        _structureVersion = world.StructureVersion;
        _fortCount = fortresses.Count;
        var bounds = new List<Rect2>();
        foreach (var fort in fortresses)
            if (fort.Layout == null || fort.Layout.IsEmpty) bounds.Add(fort.Bounds);
        bool same = bounds.Count == _forts.Count;
        if (same)
            for (int i = 0; i < bounds.Count; i++) if (bounds[i] != _forts[i]) { same = false; break; }
        if (!same)
        {
            _forts.Clear(); _forts.AddRange(bounds);
            ClearChunks();
        }
    }

    public void SyncHover(BattleWorld world, InteractionState selection, Rect2 visibleArea)
    {
        var reveal = Vector4.Zero;
        if ((_canopy.Visible || (_external3DShadows && _activeTrees.Count > 0)) && world != null && selection != null && selection.HoveredSquadId >= 0)
        {
            var sq = world.GetSquad(selection.HoveredSquadId);
            if (sq != null && sq.Faction == 0)
            {
                var k = world.Kernel;
                var bounds = new Rect2();
                bool found = false;
                var area = visibleArea.Grow(2.0f);
                foreach (int sid in sq.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    var pos = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                    if (!area.HasPoint(pos)) continue;
                    bounds = found ? bounds.Expand(pos) : new Rect2(pos, Vector2.Zero);
                    found = true;
                }
                if (found)
                {
                    bounds = bounds.Grow(1.35f);
                    var center = bounds.GetCenter();
                    reveal = new Vector4(center.X, center.Y, bounds.Size.X * 0.5f, bounds.Size.Y * 0.5f);
                }
            }
        }
        if (reveal != _hoverWindow)
        {
            _hoverWindow = reveal;
            _foliageMaterial.SetShaderParameter("hover_window", reveal);
        }
    }

    public void RoadsChanged()
    {
        _loadedCount = -1;
        _layout.Clear();
    }

    private void ClearChunks()
    {
        _visibleChunks.Clear();
        _activeTrees.Clear();
        TreeLayoutVersion++;
        _layout.Clear();
        _loadedCount = -1;
        foreach (var batch in _canopies) batch.Multimesh.VisibleInstanceCount = 0;
        SetActive(false);
    }

    private void Upload(Vector4 tree, int variant, int index, Color pigment)
    {
        var pos = new Vector2(tree.X, tree.Y);
        int style = (int)tree.W;
        var scale = Vector2.One * (2.0f * tree.Z * RenderConstants.PixelsPerMeter);
        float angle = Mathf.Lerp(-0.28f, 0.28f, ((style >> 3) & 127) / 127.0f);
        float tint = ((style >> 10) & 255) / 255.0f;
        var data = new Color(pos.X, pos.Y, (style >> 2) & 1, 0.0f);
        var foliage = _canopies[variant].Multimesh;
        foliage.SetInstanceTransform2D(index, new Transform2D(angle, scale, 0.0f, pos * RenderConstants.PixelsPerMeter));
        foliage.SetInstanceCustomData(index, data);
        foliage.SetInstanceColor(index, pigment.A > 0.0f ? pigment :
            _distribution.EvalTreePigment(pos, _terrain.GetHeight(pos), _terrain.GetRiverGeometry(pos).X,
                tint, ((style >> 5) & 31) / 31.0f));
    }

    private static bool ListsEqual(List<Vector2I> a, List<Vector2I> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
        return true;
    }
}
