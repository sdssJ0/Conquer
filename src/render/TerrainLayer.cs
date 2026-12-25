using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Layer 0 (z_index = 0): Dual-mode Terrain Cache Layer (INFINITE_STREAM + FIXED_GRID).
/// Uses native C# Task.Run background workers for chunk streaming and pooled halo textures.
/// Ported from src/render/terrain_layer.gd.
/// </summary>
public partial class TerrainLayer : Node2D
{
    public const int MaxBakesPerFrame = 2;
    public const int PreloadRingChunks = 1;
    public const int EvictRingChunks = 2;
    public const float ZoomLodOutThreshold = 0.45f;
    public const float ZoomLodInThreshold = 0.48f;
    public const int MaxPooledSlots = 48;
    public const int PaperPeriodChunks = 8;
    private const float InkSpreadMs = 440.0f;

    private static ShaderMaterial _terrainMaterialTemplate;
    private static ShaderMaterial TerrainMaterialTemplate =>
        _terrainMaterialTemplate ??= ResourceLoader.Load<ShaderMaterial>("res://assets/shaders/terrain_paper_material.tres");

    private static readonly Vector2I[] Neighbors =
    {
        Vector2I.Zero, Vector2I.Left, Vector2I.Right, Vector2I.Up, Vector2I.Down,
        new(-1, -1), new(1, 1), new(1, -1), new(-1, 1),
    };

    public sealed class HaloTextureSlot
    {
        public Image ImgA, ImgB, ImgRiver, ImgProfile;
        public ImageTexture TexA, TexB, TexRiver, TexProfile;
        public ShaderMaterial Mat;
    }

    public partial class ChunkVisualNode : Node2D
    {
        private TerrainShaderQuad _terrainQuad;
        public bool Prepared;
        public Vector4[] Props = Array.Empty<Vector4>();
        public Vector4[] Trees = Array.Empty<Vector4>();
        public Color[] TreeColors = Array.Empty<Color>();
        public long RevealStart = -1;
        public HaloTextureSlot Slot;
        public Vector2 OriginMeters;
        public Image RoadField;
        public byte[] RoadFieldR;
        public bool RoadReady;
        public List<RoadNetwork.Settlement> Stops = new();
        public int LodLevel;
        private readonly List<Roadside> _roadsideNodes = new();

        public ChunkVisualNode()
        {
            TextureFilter = TextureFilterEnum.LinearWithMipmaps;
            _terrainQuad = new TerrainShaderQuad { ZIndex = -1 };
            AddChild(_terrainQuad);
        }

        public void ApplyShaderChunk(Vector2I coord, HaloTextureSlot pSlot, int initialLod = 0)
        {
            Slot = pSlot;
            LodLevel = initialLod;
            const float pxm = RenderConstants.PixelsPerMeter;
            float chunkSizePx = TerrainField.ChunkSizeM * pxm;
            Position = new Vector2(coord.X * chunkSizePx, coord.Y * chunkSizePx);
            pSlot.Mat.SetShaderParameter("road_enabled", false);

            var originM = new Vector2(coord.X * TerrainField.ChunkSizeM, coord.Y * TerrainField.ChunkSizeM);
            OriginMeters = originM;
            pSlot.Mat.SetShaderParameter("data_tex_a", pSlot.TexA);
            pSlot.Mat.SetShaderParameter("data_tex_b", pSlot.TexB);
            pSlot.Mat.SetShaderParameter("river_hydrology_tex", pSlot.TexRiver);
            pSlot.Mat.SetShaderParameter("river_profile_tex", pSlot.TexProfile);
            pSlot.Mat.SetShaderParameter("chunk_origin_m", originM);
            var modCoord = new Vector2I(Mathf.PosMod(coord.X, PaperPeriodChunks), Mathf.PosMod(coord.Y, PaperPeriodChunks));
            pSlot.Mat.SetShaderParameter("chunk_origin_mod_m", new Vector2(modCoord.X, modCoord.Y) * TerrainField.ChunkSizeM);
            pSlot.Mat.SetShaderParameter("chunk_size_m", TerrainField.ChunkSizeM);
            pSlot.Mat.SetShaderParameter("cell_size_m", TerrainField.ChunkCellSize);
            _terrainQuad.Setup(pSlot.TexA, pSlot.Mat, chunkSizePx);
        }

        public void SetRoads(Image mask, bool fade, List<RoadNetwork.Settlement> nearby, bool hide2DRoadsides = false)
        {
            Stops = nearby ?? new List<RoadNetwork.Settlement>();
            var origin = Position / RenderConstants.PixelsPerMeter;
            var chunkRect = new Rect2(origin, Vector2.One * TerrainField.ChunkSizeM);
            foreach (var stop in Stops)
            {
                if (!chunkRect.HasPoint(stop.Center)) continue;
                var landmark = new Roadside
                {
                    Position = (stop.Center - origin) * RenderConstants.PixelsPerMeter,
                    Rotation = stop.Angle,
                    Village = stop.Village,
                    ZIndex = RenderConstants.ZStructure,
                    Visible = !hide2DRoadsides,
                };
                AddChild(landmark);
                _roadsideNodes.Add(landmark);
                if (fade)
                {
                    var m = landmark.Modulate; m.A = 0.0f; landmark.Modulate = m;
                    landmark.CreateTween().TweenProperty(landmark, "modulate:a", 1.0f, 0.6);
                }
            }
            RoadReady = true;
            RoadField = mask;
            if (mask == null)
            {
                RoadFieldR = null;
                return;
            }
            // Cache flat pure-C# Red-channel byte grid ONCE on the main thread so Parallel.For terrain/road
            // mask builds are 100% thread-safe with zero Godot NativeCalls interop per pixel!
            int mw = mask.GetWidth();
            int mh = mask.GetHeight();
            int mCount = mw * mh;
            var rBuf = new byte[mCount];
            var fmt = mask.GetFormat();
            if (fmt == Image.Format.L8 || fmt == Image.Format.R8)
            {
                byte[] raw = mask.GetData();
                Buffer.BlockCopy(raw, 0, rBuf, 0, Math.Min(raw.Length, mCount));
            }
            else if (fmt == Image.Format.Rg8 || fmt == Image.Format.La8 || fmt == Image.Format.Rgb8 || fmt == Image.Format.Rgba8)
            {
                byte[] raw = mask.GetData();
                int stride = Math.Max(1, raw.Length / Math.Max(1, mCount));
                for (int i = 0; i < mCount; i++) rBuf[i] = raw[i * stride];
            }
            else
            {
                for (int y = 0; y < mh; y++)
                    for (int x = 0; x < mw; x++)
                        rBuf[y * mw + x] = (byte)Math.Clamp((int)(mask.GetPixel(x, y).R * 255.0f + 0.5f), 0, 255);
            }
            RoadFieldR = rBuf;
            Slot.Mat.SetShaderParameter("road_field", ImageTexture.CreateFromImage(mask));
            Slot.Mat.SetShaderParameter("road_enabled", true);
            Slot.Mat.SetShaderParameter("road_opacity", fade ? 0.0f : 1.0f);
            if (fade)
                CreateTween().TweenMethod(Callable.From<float>(FadeRoad), 0.0f, 1.0f, 0.55);
        }

        public void SetRoadsideVisible(bool visible)
        {
            for (int i = 0; i < _roadsideNodes.Count; i++)
                if (GodotObject.IsInstanceValid(_roadsideNodes[i])) _roadsideNodes[i].Visible = visible;
        }

        private void FadeRoad(float t)
        {
            if (IsInsideTree() && Slot != null)
                Slot.Mat.SetShaderParameter("road_opacity", t);
        }

        public bool OnRoad(Vector2 p, float clearance)
        {
            var stops = Stops;
            for (int i = 0; i < stops.Count; i++)
            {
                var stop = stops[i];
                if (p.DistanceTo(stop.Center) < stop.Radius + clearance) return true;
            }
            var rf = RoadFieldR;
            if (rf == null) return false;
            var q = (p - OriginMeters) * RoadMask.Scale + Vector2.One;
            int x = Math.Clamp((int)MathF.Floor(q.X), 0, RoadMask.Size - 1);
            int y = Math.Clamp((int)MathF.Floor(q.Y), 0, RoadMask.Size - 1);
            return rf[y * RoadMask.Size + x] * (1.0f / 255.0f) > 1.0f - MathF.Min(2.95f, clearance) / 3.0f;
        }

        public float SampleRoadField(Vector2 p)
        {
            float v = 0.0f;
            var stops = Stops;
            for (int i = 0; i < stops.Count; i++)
            {
                var stop = stops[i];
                float d = p.DistanceTo(stop.Center);
                float r = stop.Radius + 1.8f;
                if (d < r) v = MathF.Max(v, 1.0f - Mathf.SmoothStep(stop.Radius * 0.45f, r, d));
            }
            var rf = RoadFieldR;
            if (rf == null) return v;
            var q = (p - OriginMeters) * RoadMask.Scale + Vector2.One;
            float fx = Math.Clamp(q.X, 0.0f, RoadMask.Size - 1.001f);
            float fy = Math.Clamp(q.Y, 0.0f, RoadMask.Size - 1.001f);
            int x0 = (int)fx, y0 = (int)fy;
            int x1 = Math.Min(x0 + 1, RoadMask.Size - 1);
            int y1 = Math.Min(y0 + 1, RoadMask.Size - 1);
            float tx = fx - x0, ty = fy - y0;
            const float inv255 = 1.0f / 255.0f;
            int row0 = y0 * RoadMask.Size;
            int row1 = y1 * RoadMask.Size;
            float r00 = rf[row0 + x0] * inv255;
            float r10 = rf[row0 + x1] * inv255;
            float r01 = rf[row1 + x0] * inv255;
            float r11 = rf[row1 + x1] * inv255;
            float rv = Mathf.Lerp(Mathf.Lerp(r00, r10, tx), Mathf.Lerp(r01, r11, tx), ty);
            return MathF.Max(v, rv);
        }

        public bool SetLod(int newLod)
        {
            if (newLod == LodLevel) return false;
            LodLevel = newLod;
            return true;
        }

        public int EstimateDrawCalls() => Slot != null ? 1 : 0;
    }

    private partial class TerrainShaderQuad : Node2D
    {
        private ImageTexture _texA;
        private float _sizePx = 1024.0f;

        public TerrainShaderQuad()
        {
            TextureFilter = TextureFilterEnum.Linear;
            TextureRepeat = TextureRepeatEnum.Disabled;
        }

        public void Setup(ImageTexture texA, ShaderMaterial mat, float sizePx)
        {
            _texA = texA;
            _sizePx = sizePx;
            Material = mat;
            QueueRedraw();
        }

        public override void _Draw()
        {
            if (_texA == null) return;
            DrawTextureRect(_texA, new Rect2(0.0f, 0.0f, _sizePx, _sizePx), false);
        }
    }

    public sealed class ChunkBuildResult
    {
        public byte[] BytesA, BytesB, ProfileBytes, Relief;
        public Vector4[] Trees;
        public Color[] Colors;
        public Vector4[] Props;
    }

    private sealed class SurveyResult
    {
        public Dictionary<Vector2I, MacroWorldPlanner.FortressSpec> Sites = new();
        public List<TerrainField.TerrainChunk> Chunks = new();
    }

    private sealed class StreamWorker
    {
        public TerrainField Field = new();
        public Task ActiveTask;
        public int Epoch = -1;
        public Vector2I Coord;
        public ChunkBuildResult BuildResult;
        public SurveyResult SurveyRes;
        public int SeedValue;
        public List<Rect2> Forts = new();
        public int StructureVersion = -1;
        public List<Vector2I> Sites = new();
        public List<Vector2I> Requests = new();

        public void Configure(BattleWorld world, int version)
        {
            var source = world.Terrain.WorldGen;
            var gen = source.CopyForWorker();
            Field = new TerrainField();
            Field.SetupInfiniteStream(gen, world.MacroPlanner != null ? new MacroWorldPlanner(gen) : null);
            SeedValue = (int)world.Rng.Seed;
            SyncForts(world);
            Epoch = version;
        }

        public void SyncForts(BattleWorld world)
        {
            if (world.StructureVersion == StructureVersion) return;
            StructureVersion = world.StructureVersion;
            Forts.Clear();
            foreach (var fort in world.Fortresses.Fortresses)
                if (fort.Layout == null || fort.Layout.IsEmpty) Forts.Add(fort.Bounds);
        }

        public void RunSurvey()
        {
            var res = new SurveyResult();
            foreach (var cell in Sites)
                res.Sites[cell] = Field.MacroPlanner.GetCellFortressSpec(cell);
            foreach (var key in Requests)
                res.Chunks.Add(Field.GetOrGenerateChunk(key));
            SurveyRes = res;
        }

        public void RunBuild()
        {
            var chunk = Field.GetOrGenerateChunk(Coord);
            byte[] relief = Field.WorldGen.BakeRelief(chunk, Field.MacroPlanner);
            var rect = new Rect2(chunk.Origin, Vector2.One * TerrainField.ChunkSizeM);
            var forest = Field.WorldGen.ForestDistribution;
            var trees = forest.BuildChunk(rect, Field, Forts);
            var colors = new Color[trees.Length];
            for (int i = 0; i < trees.Length; i++)
            {
                var tr = trees[i];
                var pos = new Vector2(tr.X, tr.Y);
                int style = (int)tr.W;
                colors[i] = forest.EvalTreePigment(pos, Field.GetHeight(pos), Field.GetRiverGeometry(pos).X,
                    ((style >> 10) & 255) / 255.0f, ((style >> 5) & 31) / 31.0f);
            }
            var (ba, bb, prof) = PackHalo(chunk);
            BuildResult = new ChunkBuildResult
            {
                BytesA = ba, BytesB = bb, ProfileBytes = prof, Relief = relief,
                Trees = trees, Colors = colors,
                Props = TerrainEcology.BuildProps(Field, Coord, SeedValue),
            };
        }

        public static (byte[] BytesA, byte[] BytesB, byte[] ProfileBytes) PackHalo(TerrainField.TerrainChunk chunk)
        {
            int hn = chunk.HaloN;
            int total = hn * hn;
            var ba = new float[total * 4];
            var bb = new float[total * 4];
            var profileHalfs = new Half[total * 4];

            var hHalo = chunk.HeightHalo;
            var rsdfHalo = chunk.RiverSdfHalo;
            var grHalo = chunk.GradHalo;
            var cdHalo = chunk.ChannelDepthHalo;
            var rhwHalo = chunk.RiverHwHalo;
            var flHalo = chunk.FlowHalo;
            var profHalo = chunk.RiverProfileHalo;
            var forestHalo = chunk.ForestHalo;
            var courtHalo = chunk.CourtyardHalo;

            for (int i = 0; i < total; i++)
            {
                int o = i * 4;
                var g = grHalo[i];
                ba[o] = hHalo[i]; ba[o + 1] = rsdfHalo[i]; ba[o + 2] = g.X; ba[o + 3] = g.Y;
                var f = flHalo[i];
                bb[o] = cdHalo[i]; bb[o + 1] = rhwHalo[i]; bb[o + 2] = f.X; bb[o + 3] = f.Y;
                var p = profHalo[i];
                profileHalfs[o] = (Half)p.X; profileHalfs[o + 1] = (Half)p.Y;
                profileHalfs[o + 2] = (Half)forestHalo[i]; profileHalfs[o + 3] = (Half)courtHalo[i];
            }

            var bytesA = new byte[ba.Length * sizeof(float)];
            Buffer.BlockCopy(ba, 0, bytesA, 0, bytesA.Length);
            var bytesB = new byte[bb.Length * sizeof(float)];
            Buffer.BlockCopy(bb, 0, bytesB, 0, bytesB.Length);
            var profBytes = MemoryMarshal.AsBytes(profileHalfs.AsSpan()).ToArray();
            return (bytesA, bytesB, profBytes);
        }

        public static List<RoadNetwork.Settlement> StopsFor(TerrainField terrain, Vector2I key)
        {
            var planner = terrain.MacroPlanner;
            if (planner == null) return new List<RoadNetwork.Settlement>();
            var rect = new Rect2(new Vector2(key.X, key.Y) * TerrainField.ChunkSizeM, Vector2.One * TerrainField.ChunkSizeM);
            return planner.Roads.SettlementsForChunk(planner, rect);
        }
    }

    public bool RoadsChanged { get; private set; }
    public bool External3DShadows { get; private set; }
    public int RoadsideLayoutVersion { get; private set; }
    public bool BackgroundStreaming;
    public bool FramePressure;

    private readonly List<StreamWorker> _workers = new();
    private readonly StreamWorker _survey = new();
    private int _generation;
    private readonly Dictionary<Vector2I, ChunkBuildResult> _readyChunks = new();
    private Vector2 _lastCenter = Vector2.Inf;
    private Sprite2D _paper;
    private Image _progress;
    private ImageTexture _mask;

    public int LastTerrainVersion { get; private set; } = -1;
    public int RedrawCount { get; private set; }
    public float LastBuildMs { get; private set; }
    public int MinorContourCount { get; private set; }
    public int MajorContourCount { get; private set; }
    public int CliffHachureCount { get; private set; }

    public Dictionary<Vector2I, ChunkVisualNode> ChunkNodes { get; } = new();
    public List<Vector2I> PendingChunks { get; } = new();
    public int LastFrameBakedCount { get; private set; }
    public float LastChunkBakeMs { get; private set; }
    public int TotalBakedChunks { get; private set; }
    public int ChunkRedrawCount { get; private set; }
    public int TextureCreateCount { get; private set; }
    public int CurrentLod { get; private set; }
    public int VisibleChunkCount { get; private set; }

    private readonly List<HaloTextureSlot> _slotPool = new();
    private readonly Dictionary<StringName, Variant> _sharedUniformOverrides = new();

    private BattleWorld _world;
    private bool _isFlat = true;
    private bool _isStreamMode;
    private Rect2 _terrainRectPx;
    private ImageTexture _hypsometricTex;
    private Vector2[] _riverBanks = Array.Empty<Vector2>();
    private Vector2[] _waterRipples = Array.Empty<Vector2>();
    private readonly List<TerrainField.FordDef> _fordsCache = new();

    public TerrainLayer()
    {
        Name = "TerrainLayer";
        Material = new ShaderMaterial { Shader = ResourceLoader.Load<Shader>("res://assets/shaders/structure_cloud.gdshader") };
        ZIndex = RenderConstants.ZTerrain;
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
    }

    public override void _ExitTree()
    {
        if (_survey.ActiveTask != null) { _survey.ActiveTask.Wait(); _survey.ActiveTask = null; }
        foreach (var w in _workers) w.ActiveTask?.Wait();
        _workers.Clear();
        _generation++;
        _readyChunks.Clear();
    }

    public int GetVisibleChunkCount() => _isStreamMode ? VisibleChunkCount : 0;

    public void SetExternal3DShadows(bool external)
    {
        if (External3DShadows == external) return;
        External3DShadows = external;
        foreach (var node in ChunkNodes.Values)
            node.SetRoadsideVisible(!external);
    }

    public bool IsOnLoadedRoad(Vector2 p, float clearance)
    {
        if (ChunkNodes.Count == 0) return false;
        const float csM = TerrainField.ChunkSizeM;
        var key = new Vector2I((int)MathF.Floor(p.X / csM), (int)MathF.Floor(p.Y / csM));
        return ChunkNodes.TryGetValue(key, out var node) && node.OnRoad(p, clearance);
    }

    public float SampleLoadedRoadField(Vector2 p)
    {
        if (ChunkNodes.Count == 0) return 0.0f;
        const float csM = TerrainField.ChunkSizeM;
        var key = new Vector2I((int)MathF.Floor(p.X / csM), (int)MathF.Floor(p.Y / csM));
        return ChunkNodes.TryGetValue(key, out var node) ? node.SampleRoadField(p) : 0.0f;
    }

    public void SetTerrainShaderParam(StringName paramName, Variant value)
    {
        if (_sharedUniformOverrides.TryGetValue(paramName, out var prior) && prior.Equals(value)) return;
        _sharedUniformOverrides[paramName] = value;
        foreach (var node in ChunkNodes.Values)
            if (node.Slot?.Mat != null) node.Slot.Mat.SetShaderParameter(paramName, value);
    }

    public void Sync(BattleWorld world, Vector2 cameraCenterM = default, Vector2? viewHalfSizeM = null, float cameraZoom = 1.0f)
    {
        RoadsChanged = false;
        LastFrameBakedCount = 0;
        if (world == null) return;
        var half = viewHalfSizeM ?? new Vector2(96.0f, 64.0f);
        var terrain = world.Terrain;
        bool wantStream = terrain != null && terrain.FieldMode == TerrainField.Mode.InfiniteStream;

        if (wantStream)
        {
            if (!_isStreamMode || _world != world || world.LandformVersion != LastTerrainVersion)
            {
                ClearChunkNodes();
                ClearFixedCache();
                _isStreamMode = true;
                _isFlat = false;
                _world = world;
                LastTerrainVersion = world.LandformVersion;
                RedrawCount++;
                QueueRedraw();
            }
            UpdateZoomLod(cameraZoom);
            if (BackgroundStreaming) SurveyCamera(world);
            SyncStreamingChunks(world, cameraCenterM, half);
            return;
        }

        if (_isStreamMode) { ClearChunkNodes(); _isStreamMode = false; }
        if (world.LandformVersion == LastTerrainVersion) return;
        _world = world;
        LastTerrainVersion = world.LandformVersion;
        RebuildStaticCache(terrain);
        RedrawCount++;
        QueueRedraw();
    }

    private void UpdateZoomLod(float cameraZoom)
    {
        int nextLod = CurrentLod;
        if (CurrentLod == 0 && cameraZoom < ZoomLodOutThreshold) nextLod = 1;
        else if (CurrentLod == 1 && cameraZoom > ZoomLodInThreshold) nextLod = 0;
        if (nextLod == CurrentLod) return;
        CurrentLod = nextLod;
        foreach (var cnode in ChunkNodes.Values)
            if (cnode.SetLod(CurrentLod)) ChunkRedrawCount++;
    }

    private void SurveyCamera(BattleWorld world)
    {
        var planner = world.MacroPlanner;
        if (_survey.ActiveTask != null)
        {
            if (!_survey.ActiveTask.IsCompleted) return;
            try { _survey.ActiveTask.Wait(); }
            catch (Exception ex) { GD.PushError($"[TerrainLayer] Survey worker failed: {ex.InnerException?.Message ?? ex.Message}"); _survey.SurveyRes = null; }
            finally { _survey.ActiveTask = null; }
            if (_survey.Epoch == _generation && _survey.SurveyRes != null)
            {
                if (planner != null)
                    foreach (var kv in _survey.SurveyRes.Sites) planner.AcceptSite(kv.Key, kv.Value);
                foreach (var chunk in _survey.SurveyRes.Chunks) world.Terrain.AcceptGenerated(chunk);
            }
            _survey.SurveyRes = null;
        }
        _survey.Sites.Clear();
        if (planner != null)
            foreach (var cell in planner.PendingCameraSites)
                if (!planner.HasSite(cell)) _survey.Sites.Add(cell);
        _survey.Requests.Clear();
        foreach (var coord in world.PendingEncounterChunks)
            if (!world.Terrain.Chunks.ContainsKey(coord)) _survey.Requests.Add(coord);
        if (_survey.Sites.Count == 0 && _survey.Requests.Count == 0) return;
        if (_survey.Epoch != _generation) _survey.Configure(world, _generation);
        _survey.ActiveTask = Task.Run(_survey.RunSurvey);
    }

    private void ScheduleWorkers(BattleWorld world, Rect2I wanted)
    {
        if (_workers.Count == 0)
        {
            int n = Math.Clamp(OS.GetProcessorCount() - 2, 1, 3);
            for (int i = 0; i < n; i++) _workers.Add(new StreamWorker());
        }
        var busy = new HashSet<Vector2I>();
        foreach (var worker in _workers)
        {
            if (worker.ActiveTask == null) continue;
            if (!worker.ActiveTask.IsCompleted)
            {
                if (worker.Epoch == _generation) busy.Add(worker.Coord);
                continue;
            }
            try { worker.ActiveTask.Wait(); }
            catch (Exception ex) { GD.PushError($"[TerrainLayer] Chunk worker {worker.Coord} failed: {ex.InnerException?.Message ?? ex.Message}"); worker.BuildResult = null; }
            finally { worker.ActiveTask = null; }
            if (worker.Epoch == _generation && wanted.HasPoint(worker.Coord) && worker.BuildResult != null)
            {
                _readyChunks[worker.Coord] = worker.BuildResult;
                foreach (var off in Neighbors)
                {
                    var key = worker.Coord + off;
                    if (worker.Field.Chunks.TryGetValue(key, out var ch)) world.Terrain.AcceptGenerated(ch);
                }
            }
            worker.BuildResult = null;
        }
        var staleReady = new List<Vector2I>();
        foreach (var coord in _readyChunks.Keys) if (!wanted.HasPoint(coord)) staleReady.Add(coord);
        foreach (var coord in staleReady) _readyChunks.Remove(coord);

        int capacity = FramePressure ? 1 : _workers.Count;
        foreach (var worker in _workers)
        {
            if (busy.Count >= capacity) break;
            if (worker.ActiveTask != null) continue;
            foreach (var coord in PendingChunks)
            {
                if (busy.Contains(coord) || _readyChunks.ContainsKey(coord)) continue;
                if (worker.Epoch != _generation) worker.Configure(world, _generation);
                else worker.SyncForts(world);
                foreach (var off in Neighbors)
                {
                    var key = coord + off;
                    if (world.Terrain.Chunks.TryGetValue(key, out var ch)) worker.Field.AcceptGenerated(ch);
                }
                busy.Add(coord);
                worker.Coord = coord;
                worker.ActiveTask = Task.Run(worker.RunBuild);
                break;
            }
        }
    }

    private void ScheduleRoads(BattleWorld world, Rect2I window)
    {
        var stream = world.RoadStream;
        stream.Pump(world.Terrain, window);
        int uploads = 0;
        foreach (var kv in ChunkNodes)
        {
            var node = kv.Value;
            if (node.RoadReady || !window.HasPoint(kv.Key) || !stream.Tiles.TryGetValue(kv.Key, out var data)) continue;
            node.SetRoads(data.Mask, true, data.Settlements, External3DShadows);
            if (data.Mask != null || data.Settlements.Count > 0)
            {
                RoadsChanged = true;
                RoadsideLayoutVersion++;
                uploads++;
                if (uploads >= MaxBakesPerFrame) break;
            }
        }
    }

    private void UpdateInk(Rect2I window)
    {
        long now = (long)Time.GetTicksMsec();
        var dims = window.Size + new Vector2I(2, 2);
        if (_paper == null)
        {
            var ink = new ShaderMaterial { Shader = ResourceLoader.Load<Shader>("res://assets/shaders/stream_ink.gdshader") };
            ink.SetShaderParameter("grain_tex", ResourceLoader.Load<Texture2D>("res://assets/terrain/parchment_wash_tex.png"));
            _paper = new Sprite2D
            {
                Name = "InkReveal",
                Centered = false,
                ZIndex = RenderConstants.ZTreeCanopy + 1,
                TextureFilter = TextureFilterEnum.Linear,
                TextureRepeat = TextureRepeatEnum.Disabled,
                Scale = Vector2.One * TerrainField.ChunkSizeM * RenderConstants.PixelsPerMeter,
                Material = ink,
            };
            AddChild(_paper);
        }
        if (_progress == null || _progress.GetSize() != dims)
        {
            _progress = Image.CreateEmpty(dims.X, dims.Y, false, Image.Format.R8);
            _mask = ImageTexture.CreateFromImage(_progress);
            _paper.Texture = _mask;
        }
        var origin = window.Position - Vector2I.One;
        bool active = false;
        _progress.Fill(Colors.White);
        for (int y = window.Position.Y; y < window.End.Y; y++)
        {
            for (int x = window.Position.X; x < window.End.X; x++)
            {
                var c = new Vector2I(x, y);
                float age = 0.0f;
                if (ChunkNodes.TryGetValue(c, out var node))
                {
                    if (node.RevealStart < 0) node.RevealStart = now;
                    age = MathF.Min(1.0f, (now - node.RevealStart) / InkSpreadMs);
                }
                if (age < 1.0f)
                {
                    active = true;
                    float v = 1.0f - MathF.Pow(1.0f - age, 3.0f);
                    _progress.SetPixel(x - origin.X, y - origin.Y, new Color(v, 0, 0));
                }
            }
        }
        _paper.Visible = active;
        if (active)
        {
            _mask.Update(_progress);
            _paper.Position = new Vector2(origin.X, origin.Y) * _paper.Scale;
            var offset = new Vector2(Mathf.PosMod(origin.X, 8), Mathf.PosMod(origin.Y, 8)) * TerrainField.ChunkSizeM;
            (_paper.Material as ShaderMaterial)?.SetShaderParameter("paper_origin", offset);
        }
    }

    private void SyncStreamingChunks(BattleWorld world, Vector2 cameraCenterM, Vector2 viewHalfSizeM)
    {
        var terrain = world.Terrain;
        const float csM = TerrainField.ChunkSizeM;
        int visMinX = (int)MathF.Floor((cameraCenterM.X - viewHalfSizeM.X) / csM);
        int visMaxX = (int)MathF.Floor((cameraCenterM.X + viewHalfSizeM.X) / csM);
        int visMinY = (int)MathF.Floor((cameraCenterM.Y - viewHalfSizeM.Y) / csM);
        int visMaxY = (int)MathF.Floor((cameraCenterM.Y + viewHalfSizeM.Y) / csM);
        int minCx = visMinX - PreloadRingChunks, maxCx = visMaxX + PreloadRingChunks;
        int minCy = visMinY - PreloadRingChunks, maxCy = visMaxY + PreloadRingChunks;

        PendingChunks.Clear();
        for (int cy = minCy; cy <= maxCy; cy++)
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                var coord = new Vector2I(cx, cy);
                if (!ChunkNodes.ContainsKey(coord)) PendingChunks.Add(coord);
                else terrain?.TouchChunk(coord);
            }

        var visibleRect = new Rect2I(visMinX, visMinY, visMaxX - visMinX + 1, visMaxY - visMinY + 1);
        var motion = _lastCenter.IsFinite() ? cameraCenterM - _lastCenter : Vector2.Zero;
        _lastCenter = cameraCenterM;
        var focus = cameraCenterM + (motion * 10.0f).LimitLength(csM);

        if (PendingChunks.Count > 0)
        {
            PendingChunks.Sort((a, b) =>
            {
                bool va = visibleRect.HasPoint(a), vb = visibleRect.HasPoint(b);
                if (va != vb) return va ? -1 : 1;
                var ca = new Vector2((a.X + 0.5f) * csM, (a.Y + 0.5f) * csM);
                var cb = new Vector2((b.X + 0.5f) * csM, (b.Y + 0.5f) * csM);
                return ca.DistanceSquaredTo(focus).CompareTo(cb.DistanceSquaredTo(focus));
            });

            if (BackgroundStreaming) ScheduleWorkers(world, visibleRect.Grow(PreloadRingChunks));
            ulong tBatch0 = Time.GetTicksUsec();
            int bakeCap = FramePressure ? 1 : MaxBakesPerFrame;

            foreach (var coord in PendingChunks)
            {
                if (LastFrameBakedCount >= bakeCap) break;
                if (BackgroundStreaming && !_readyChunks.ContainsKey(coord)) continue;
                if (BackgroundStreaming && LastFrameBakedCount > 0 && Time.GetTicksUsec() - tBatch0 > 1600) break;

                ulong tOne0 = Time.GetTicksUsec();
                _readyChunks.Remove(coord, out var data);

                byte[] relief, bytesA, bytesB, profBytes;
                if (BackgroundStreaming)
                {
                    relief = data.Relief; bytesA = data.BytesA; bytesB = data.BytesB; profBytes = data.ProfileBytes;
                }
                else
                {
                    var chunk = terrain.GetOrGenerateChunk(coord);
                    relief = terrain.WorldGen.BakeRelief(chunk, world.MacroPlanner);
                    (bytesA, bytesB, profBytes) = StreamWorker.PackHalo(chunk);
                }

                var slot = AcquireAndUploadHaloSlot(TerrainField.ChunkHaloN, relief, bytesA, bytesB, profBytes);
                var forest = terrain.WorldGen.ForestDistribution;
                slot.Mat.SetShaderParameter("contour_step", forest.contour_step);
                slot.Mat.SetShaderParameter("forest_max_slope", forest.MaxTreeSlope());
                slot.Mat.SetShaderParameter("forest_density_band", new Vector2(forest.forest_edge_threshold, forest.forest_core_threshold));
                Image mask = BackgroundStreaming ? null : RoadMask.Bake(terrain, coord);
                LastChunkBakeMs = (Time.GetTicksUsec() - tOne0) / 1000.0f;

                var node = new ChunkVisualNode { Name = $"Chunk_{coord.X}_{coord.Y}" };
                AddChild(node);
                if (BackgroundStreaming)
                {
                    node.Prepared = true;
                    node.Trees = data.Trees;
                    node.TreeColors = data.Colors;
                    node.Props = data.Props;
                }
                node.ApplyShaderChunk(coord, slot, CurrentLod);
                if (!BackgroundStreaming)
                {
                    node.SetRoads(mask, false, StreamWorker.StopsFor(terrain, coord), External3DShadows);
                    RoadsideLayoutVersion++;
                }

                ChunkNodes[coord] = node;
                LastFrameBakedCount++;
                TotalBakedChunks++;
                ChunkRedrawCount++;
            }
            LastBuildMs = (Time.GetTicksUsec() - tBatch0) / 1000.0f;
        }

        int evMinX = visMinX - EvictRingChunks, evMaxX = visMaxX + EvictRingChunks;
        int evMinY = visMinY - EvictRingChunks, evMaxY = visMaxY + EvictRingChunks;
        var toRemove = new List<Vector2I>();
        int visCnt = 0;
        foreach (var kv in ChunkNodes)
        {
            var c = kv.Key;
            if (c.X < evMinX || c.X > evMaxX || c.Y < evMinY || c.Y > evMaxY) toRemove.Add(c);
            else
            {
                bool isVis = c.X >= visMinX && c.X <= visMaxX && c.Y >= visMinY && c.Y <= visMaxY;
                kv.Value.Visible = isVis;
                if (isVis) visCnt++;
            }
        }
        VisibleChunkCount = visCnt;
        if (BackgroundStreaming) { UpdateInk(visibleRect); ScheduleRoads(world, visibleRect); }

        if (toRemove.Count > 0) RoadsideLayoutVersion++;
        foreach (var c in toRemove)
        {
            var node = ChunkNodes[c];
            ChunkNodes.Remove(c);
            if (node.Slot != null && _slotPool.Count < MaxPooledSlots)
            {
                _slotPool.Add(node.Slot);
                node.Slot = null;
            }
            RemoveChild(node);
            node.Free();
        }
    }

    private HaloTextureSlot AcquireAndUploadHaloSlot(int hn, byte[] relief, byte[] bytesA, byte[] bytesB, byte[] profileBytes)
    {
        HaloTextureSlot slot;
        if (_slotPool.Count > 0)
        {
            slot = _slotPool[^1];
            _slotPool.RemoveAt(_slotPool.Count - 1);
            slot.ImgA.SetData(hn, hn, false, Image.Format.Rgbaf, bytesA);
            slot.ImgB.SetData(hn, hn, false, Image.Format.Rgba8, relief);
            slot.ImgRiver.SetData(hn, hn, false, Image.Format.Rgbaf, bytesB);
            slot.ImgProfile.SetData(hn, hn, false, Image.Format.Rgbah, profileBytes);
            slot.TexA.Update(slot.ImgA);
            slot.TexB.Update(slot.ImgB);
            slot.TexRiver.Update(slot.ImgRiver);
            slot.TexProfile.Update(slot.ImgProfile);
        }
        else
        {
            slot = new HaloTextureSlot
            {
                ImgA = Image.CreateFromData(hn, hn, false, Image.Format.Rgbaf, bytesA),
                ImgB = Image.CreateFromData(hn, hn, false, Image.Format.Rgba8, relief),
                ImgRiver = Image.CreateFromData(hn, hn, false, Image.Format.Rgbaf, bytesB),
                ImgProfile = Image.CreateFromData(hn, hn, false, Image.Format.Rgbah, profileBytes),
            };
            slot.TexA = ImageTexture.CreateFromImage(slot.ImgA);
            slot.TexB = ImageTexture.CreateFromImage(slot.ImgB);
            slot.TexRiver = ImageTexture.CreateFromImage(slot.ImgRiver);
            slot.TexProfile = ImageTexture.CreateFromImage(slot.ImgProfile);
            slot.Mat = (ShaderMaterial)TerrainMaterialTemplate.Duplicate();
            TextureCreateCount++;
        }
        foreach (var kv in _sharedUniformOverrides)
            slot.Mat.SetShaderParameter(kv.Key, kv.Value);
        return slot;
    }

    private void ClearChunkNodes()
    {
        _generation++;
        _readyChunks.Clear();
        _lastCenter = Vector2.Inf;
        _paper?.Hide();
        foreach (var node in ChunkNodes.Values)
        {
            if (node.Slot != null && _slotPool.Count < MaxPooledSlots)
            {
                _slotPool.Add(node.Slot);
                node.Slot = null;
            }
            RemoveChild(node);
            node.Free();
        }
        ChunkNodes.Clear();
        PendingChunks.Clear();
        LastFrameBakedCount = 0;
        VisibleChunkCount = 0;
    }

    private void ClearFixedCache()
    {
        _hypsometricTex = null;
        _riverBanks = Array.Empty<Vector2>();
        _waterRipples = Array.Empty<Vector2>();
        _fordsCache.Clear();
        MinorContourCount = 0;
        MajorContourCount = 0;
        CliffHachureCount = 0;
    }

    private void RebuildStaticCache(TerrainField terrain)
    {
        ulong t0 = Time.GetTicksUsec();
        ClearFixedCache();
        if (terrain == null || terrain.IsFlat)
        {
            _isFlat = true;
            LastBuildMs = (Time.GetTicksUsec() - t0) / 1000.0f;
            return;
        }
        _isFlat = false;
        const float pxm = RenderConstants.PixelsPerMeter;
        var wr = terrain.GetWorldRect();
        _terrainRectPx = new Rect2(wr.Position * pxm, wr.Size * pxm);
        _hypsometricTex = ContourBuilder.BuildHypsometricTexture(terrain);
        if (_hypsometricTex != null) TextureCreateCount++;
        var (minor, major) = ContourBuilder.BuildContours(terrain);
        _riverBanks = ContourBuilder.BuildRiverBankLines(terrain);
        _waterRipples = ContourBuilder.BuildInnerWaterRipples(terrain);
        _fordsCache.AddRange(terrain.Fords);
        MinorContourCount = minor.Length / 2;
        MajorContourCount = major.Length / 2;
        CliffHachureCount = 0;
        LastBuildMs = (Time.GetTicksUsec() - t0) / 1000.0f;
    }

    public override void _Draw()
    {
        if (_isStreamMode) return;
        const float pxm = RenderConstants.PixelsPerMeter;
        float extentPx = RenderConstants.TerrainExtentM * pxm;
        DrawRect(new Rect2(-extentPx, -extentPx, extentPx * 2.0f, extentPx * 2.0f), RenderConstants.ColorBg, true);
        if (!_isFlat && _hypsometricTex != null) DrawTextureRect(_hypsometricTex, _terrainRectPx, false);
        if (_isFlat) return;
        if (_riverBanks.Length >= 2) DrawMultiline(_riverBanks, RenderConstants.ColorRiverBank, 2.2f, true);
        if (_waterRipples.Length >= 2) DrawMultiline(_waterRipples, RenderConstants.ColorWaterRipple, 1.0f, true);
        DrawFordMarkers(pxm);
    }

    private void DrawFordMarkers(float pxm)
    {
        foreach (var fd in _fordsCache)
        {
            for (int si = -1; si <= 1; si += 2)
            {
                var edgeMid = fd.Center + fd.Tangent * (si * fd.HalfLength * 0.88f);
                var pLeft = (edgeMid - fd.Normal * (fd.HalfWidth * 1.05f)) * pxm;
                var pRight = (edgeMid + fd.Normal * (fd.HalfWidth * 1.05f)) * pxm;
                DrawDashedLine(pLeft, pRight, RenderConstants.ColorFordBorder, 2.0f, 8.0f);
            }
            for (int ai = -1; ai <= 1; ai++)
            {
                float along = ai * 4.5f;
                var tipPx = (fd.Center + fd.Tangent * (along + 1.2f)) * pxm;
                var baseM = fd.Center + fd.Tangent * (along - 0.6f);
                DrawLine((baseM - fd.Normal * 1.6f) * pxm, tipPx, RenderConstants.ColorFordChevron, 1.8f, true);
                DrawLine((baseM + fd.Normal * 1.6f) * pxm, tipPx, RenderConstants.ColorFordChevron, 1.8f, true);
            }
        }
    }
}
