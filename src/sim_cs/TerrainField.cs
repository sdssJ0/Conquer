using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Pure-simulation 2D terrain data field (meters).
/// Supports FIXED_GRID (legacy/scenario finite maps) and INFINITE_STREAM (64m x 64m LRU-cached chunks).
/// Ported from src/sim/terrain_field.gd.
/// </summary>
public partial class TerrainField : RefCounted
{
    public enum Mode
    {
        FixedGrid = 0,
        InfiniteStream = 1,
    }

    public static readonly Vector2 DefaultOrigin = new(-80.0f, -55.0f);
    public const float DefaultCellSize = 2.0f;
    public const int DefaultWidth = 81;
    public const int DefaultHeight = 56;

    public const float ChunkSizeM = 64.0f;
    public const float ChunkCellSize = 2.0f;
    public const int ChunkGridN = 33;
    public const int ChunkHaloPad = 2;
    public const int ChunkHaloN = ChunkGridN + 2 * ChunkHaloPad;
    public const int MaxCachedChunks = 640;

    public const float CliffGradient = 0.85f;
    public const float CliffLineReach = 3.6f;
    public const float CliffLineHalfWidth = 0.85f;
    public const float DeepWaterDepth = 1.0f;
    public const float ShallowWaterMin = 0.05f;

    public const float RoadSpeedBonus = 1.20f;
    public const int RoadThreshold = 128;

    public sealed class FordDef
    {
        public Vector2 Center;
        public float HalfLength;
        public float HalfWidth;
        public Vector2 Tangent;
        public Vector2 Normal;
    }

    public sealed class BridgeDef
    {
        public Vector2 Center;
        public float HalfLength; // Span across river (bank to bank)
        public float HalfWidth;  // Roadway half-width
        public Vector2 Axis;     // Unit vector across the river
        public Vector2 Normal;   // Unit vector along the river
        public float DeckHeight; // Base deck elevation (plus subtle arch at center)
        public bool IsStone;
        public bool IsRoadBridge;
    }

    public sealed class TerrainChunk
    {
        public Vector2I ChunkCoord;
        public Vector2 Origin;
        public float CellSize = ChunkCellSize;
        public int GridN = ChunkGridN;
        public int HaloN = ChunkHaloN;

        public float[] HeightGrid;
        public float[] WaterDepthGrid;
        public Vector2[] WaterFlowGrid;
        public float[] ForestGrid;

        public float[] HeightHalo;
        public float[] RiverSdfHalo;
        public float[] ChannelDepthHalo;
        public float[] RiverHwHalo;
        public float[] WaterSurfaceHalo;
        public float[] FordHalo;
        public Vector2[] FlowHalo;
        public Vector2[] RiverProfileHalo;
        public float[] ForestHalo;
        public float[] CourtyardHalo;
        public Vector2[] GradHalo;
        public Vector2[] MountainHalo;
        public byte[] ReliefHalo = Array.Empty<byte>();

        public int LastAccessStamp;
        public float GenTimeMs;

        // UI sampling must not generate chunks or touch the simulation's LRU. The
        // 4 m height halo covers even the two 3.6 m cliff probes at a chunk seam.
        internal void SampleMap(Vector2 pos, out float water, out float height, out float forest, out bool cliff)
        {
            var grid = (pos - Origin) / ChunkCellSize;
            int x = Math.Clamp((int)grid.X, 0, ChunkGridN - 2);
            int y = Math.Clamp((int)grid.Y, 0, ChunkGridN - 2);
            int i = y * ChunkGridN + x;
            float tx = grid.X - x, ty = grid.Y - y;
            float Sample(float[] values) => Mathf.Lerp(
                Mathf.Lerp(values[i], values[i + 1], tx),
                Mathf.Lerp(values[i + ChunkGridN], values[i + ChunkGridN + 1], tx), ty);
            water = Sample(WaterDepthGrid);
            height = Sample(HeightGrid);
            forest = Sample(ForestGrid);
            cliff = false;
            if (water > ShallowWaterMin) return;
            var grad = HaloGradient(grid);
            float slopeSq = grad.LengthSquared();
            if (slopeSq <= CliffGradient * CliffGradient) return;
            if (slopeSq >= 1.10f * 1.10f)
            {
                cliff = true;
                return;
            }
            float slope = MathF.Sqrt(slopeSq);
            var uphill = grad / slope;
            var offset = uphill * (CliffLineReach / ChunkCellSize);
            cliff = IsCliffBend(slope, HaloGradient(grid + offset).Dot(uphill), HaloGradient(grid - offset).Dot(uphill));
        }

        private Vector2 HaloGradient(Vector2 grid)
        {
            grid += Vector2.One * ChunkHaloPad;
            int x = (int)grid.X, y = (int)grid.Y;
            int i = y * HaloN + x;
            float a = HeightHalo[i], b = HeightHalo[i + 1], c = HeightHalo[i + HaloN], d = HeightHalo[i + HaloN + 1];
            return new Vector2(Mathf.Lerp(b - a, d - c, grid.Y - y), Mathf.Lerp(c - a, d - b, grid.X - x)) / ChunkCellSize;
        }

        public TerrainChunk(Vector2I coord, TerrainChunk source = null)
        {
            ChunkCoord = coord;
            Origin = new Vector2(coord.X * ChunkSizeM, coord.Y * ChunkSizeM);
            if (source != null)
            {
                HeightGrid = source.HeightGrid;
                WaterDepthGrid = source.WaterDepthGrid;
                WaterFlowGrid = source.WaterFlowGrid;
                ForestGrid = source.ForestGrid;
                HeightHalo = source.HeightHalo;
                RiverSdfHalo = source.RiverSdfHalo;
                ChannelDepthHalo = source.ChannelDepthHalo;
                RiverHwHalo = source.RiverHwHalo;
                WaterSurfaceHalo = source.WaterSurfaceHalo;
                FordHalo = source.FordHalo;
                FlowHalo = source.FlowHalo;
                RiverProfileHalo = source.RiverProfileHalo;
                ForestHalo = source.ForestHalo;
                CourtyardHalo = source.CourtyardHalo;
                GradHalo = source.GradHalo;
                MountainHalo = source.MountainHalo;
                ReliefHalo = source.ReliefHalo;
                return;
            }
            int total = GridN * GridN;
            HeightGrid = new float[total];
            WaterDepthGrid = new float[total];
            WaterFlowGrid = new Vector2[total];
            ForestGrid = new float[total];

            int hTotal = HaloN * HaloN;
            HeightHalo = new float[hTotal];
            RiverSdfHalo = new float[hTotal];
            ChannelDepthHalo = new float[hTotal];
            RiverHwHalo = new float[hTotal];
            WaterSurfaceHalo = new float[hTotal];
            FordHalo = new float[hTotal];
            FlowHalo = new Vector2[hTotal];
            RiverProfileHalo = new Vector2[hTotal];
            ForestHalo = new float[hTotal];
            CourtyardHalo = new float[hTotal];
            MountainHalo = new Vector2[hTotal];
            GradHalo = new Vector2[hTotal];
        }
    }

    public Mode FieldMode { get; set; } = Mode.FixedGrid;
    public Vector2 Origin { get; set; } = DefaultOrigin;
    public float CellSize { get; set; } = DefaultCellSize;
    public int Width { get; set; } = DefaultWidth;
    public int Height { get; set; } = DefaultHeight;
    public bool IsFlat { get; set; } = true;
    public bool RiverFrozen { get; set; }

    public float[] HeightGrid;
    public float[] WaterDepthGrid;
    public Vector2[] WaterFlowGrid;
    public float[] ForestGrid;
    public bool HasFixedForest;

    public Vector2[] RiverCenterline = Array.Empty<Vector2>();
    public float[] RiverHalfWidths = Array.Empty<float>();
    public readonly List<FordDef> Fords = new();
    public readonly List<BridgeDef> Bridges = new();
    public int BridgeVersion { get; private set; }
    private readonly HashSet<Vector2I> _bridgeBasinsSynced = new();

    public Dictionary<Vector2I, Image> RoadMasks = new();
    public int RoadRevision;
    public readonly Dictionary<Vector2I, TerrainChunk> Chunks = new();
    public int ChunkVersion;
    public WorldGen WorldGen;
    public MacroWorldPlanner MacroPlanner;
    public float LastChunkGenMs;

    private int _accessClock;
    private int _lastCx = -999999;
    private int _lastCy = -999999;
    private TerrainChunk _lastChunk;
    private float _invCellSize = 0.5f;
    private float _maxY = 55.0f;
    private Vector2[] _fixedBankSpans = Array.Empty<Vector2>();

    public TerrainField() : this(DefaultOrigin, DefaultCellSize, DefaultWidth, DefaultHeight) { }

    public TerrainField(Vector2 origin, float cellSize = DefaultCellSize, int width = DefaultWidth, int height = DefaultHeight)
    {
        Origin = origin;
        CellSize = MathF.Max(0.25f, cellSize);
        _invCellSize = 1.0f / CellSize;
        Width = Math.Max(2, width);
        Height = Math.Max(2, height);
        _maxY = Origin.Y + (Height - 1) * CellSize;

        int total = Width * Height;
        HeightGrid = new float[total];
        WaterDepthGrid = new float[total];
        WaterFlowGrid = new Vector2[total];
        ForestGrid = new float[total];
        SetFlat();
    }

    public float RoadSpeed(Vector2 pos)
    {
        if (RoadMasks.Count == 0) return 1.0f;
        var key = WorldToChunkCoord(pos);
        if (!RoadMasks.TryGetValue(key, out var mask) || mask == null) return 1.0f;
        int px = (int)MathF.Floor((pos.X - key.X * ChunkSizeM) * 2.0f) + 1;
        int py = (int)MathF.Floor((pos.Y - key.Y * ChunkSizeM) * 2.0f) + 1;
        return mask.GetPixel(px, py).R8 >= RoadThreshold ? RoadSpeedBonus : 1.0f;
    }

    public void SetFlat()
    {
        RoadMasks.Clear();
        RoadRevision++;
        FieldMode = Mode.FixedGrid;
        WorldGen = null;
        MacroPlanner = null;
        Chunks.Clear();
        _lastChunk = null;
        _lastCx = -999999;
        _lastCy = -999999;
        Array.Clear(HeightGrid);
        Array.Clear(WaterDepthGrid);
        Array.Clear(WaterFlowGrid);
        Array.Clear(ForestGrid);
        HasFixedForest = false;
        RiverCenterline = Array.Empty<Vector2>();
        RiverHalfWidths = Array.Empty<float>();
        _fixedBankSpans = Array.Empty<Vector2>();
        Fords.Clear();
        IsFlat = true;
    }

    public void SetupInfiniteStream(WorldGen worldGen, MacroWorldPlanner macroPlanner = null)
    {
        RoadMasks.Clear();
        RoadRevision++;
        Bridges.Clear();
        _bridgeBasinsSynced.Clear();
        BridgeVersion++;
        FieldMode = Mode.InfiniteStream;
        WorldGen = worldGen;
        MacroPlanner = macroPlanner;
        CellSize = ChunkCellSize;
        _invCellSize = 1.0f / ChunkCellSize;
        Chunks.Clear();
        _lastChunk = null;
        _lastCx = -999999;
        _lastCy = -999999;
        _accessClock = 0;
        _parallelWorkers = null;
        _asyncPrewarmTask = null;
        _asyncPrewarmEpoch++;
        IsFlat = false;
    }

    private sealed class ParallelGenWorker
    {
        public WorldGen Gen;
        public MacroWorldPlanner Planner;
    }

    private ParallelGenWorker[] _parallelWorkers;
    private Task<TerrainChunk[]> _asyncPrewarmTask;
    private int _asyncPrewarmEpoch;

    private void EnsureParallelWorkers()
    {
        if (WorldGen == null) return;
        int n = Math.Clamp(System.Environment.ProcessorCount - 1, 2, 6);
        if (_parallelWorkers != null && _parallelWorkers.Length == n) return;
        _parallelWorkers = new ParallelGenWorker[n];
        for (int i = 0; i < n; i++)
        {
            var g = WorldGen.CopyForWorker();
            _parallelWorkers[i] = new ParallelGenWorker
            {
                Gen = g,
                Planner = MacroPlanner != null ? new MacroWorldPlanner(g) : null,
            };
        }
    }

    /// <summary>
    /// Generates a batch of missing infinite-world chunks across CPU worker threads in parallel,
    /// then installs them on the main thread via AcceptGenerated so 3D terrain &amp; minimap NEVER
    /// display unloaded rectangular chasms or missing grey squares even during instant camera jumps.
    /// </summary>
    public void PrewarmChunksParallel(IReadOnlyList<Vector2I> missingCoords)
    {
        if (FieldMode != Mode.InfiniteStream || WorldGen == null || missingCoords == null || missingCoords.Count == 0) return;
        if (missingCoords.Count == 1)
        {
            GetOrGenerateChunk(missingCoords[0]);
            return;
        }
        EnsureParallelWorkers();
        int count = missingCoords.Count;
        var built = new TerrainChunk[count];
        var workers = _parallelWorkers;
        int wCount = workers.Length;

        Parallel.For(0, wCount, wi =>
        {
            var w = workers[wi];
            for (int idx = wi; idx < count; idx += wCount)
            {
                var ch = new TerrainChunk(missingCoords[idx]);
                w.Gen.FillChunk(ch, w.Planner);
                built[idx] = ch;
            }
        });

        for (int i = 0; i < count; i++)
            if (built[i] != null) AcceptGenerated(built[i]);
    }

    /// <summary>
    /// Installs any chunks finished by the non-blocking background prewarm task onto the main thread.
    /// Returns true if one or more new chunks were installed (bumping ChunkVersion).
    /// </summary>
    public bool PumpAsyncPrewarm()
    {
        var task = _asyncPrewarmTask;
        if (task == null || !task.IsCompleted) return false;
        _asyncPrewarmTask = null;
        bool added = false;
        if (task.IsCompletedSuccessfully && task.Result != null)
        {
            var res = task.Result;
            for (int i = 0; i < res.Length; i++)
            {
                if (res[i] != null && !Chunks.ContainsKey(res[i].ChunkCoord))
                {
                    AcceptGenerated(res[i]);
                    added = true;
                }
            }
        }
        return added;
    }

    /// <summary>
    /// Schedules missing infinite-world chunks on background CPU threads without blocking the main render frame.
    /// While they compute (~1-2 frames), TrySampleRenderVertexThreadSafe seamlessly falls back to the continuous
    /// macro mountain heightfield (zero 3.2m green trenches AND zero fast-pan frame stutters!).
    /// </summary>
    public void RequestAsyncPrewarm(IReadOnlyList<Vector2I> missingCoords)
    {
        if (FieldMode != Mode.InfiniteStream || WorldGen == null || missingCoords == null || missingCoords.Count == 0) return;
        PumpAsyncPrewarm();
        if (_asyncPrewarmTask != null && !_asyncPrewarmTask.IsCompleted) return;

        EnsureParallelWorkers();
        var batch = new Vector2I[missingCoords.Count];
        for (int i = 0; i < missingCoords.Count; i++) batch[i] = missingCoords[i];
        var workers = _parallelWorkers;
        int wCount = workers.Length;

        _asyncPrewarmTask = Task.Run(() =>
        {
            var built = new TerrainChunk[batch.Length];
            Parallel.For(0, wCount, wi =>
            {
                var w = workers[wi];
                for (int idx = wi; idx < batch.Length; idx += wCount)
                {
                    var ch = new TerrainChunk(batch[idx]);
                    w.Gen.FillChunk(ch, w.Planner);
                    built[idx] = ch;
                }
            });
            return built;
        });
    }

    public static Vector2I WorldToChunkCoord(Vector2 pos) => new(
        (int)MathF.Floor(pos.X / ChunkSizeM),
        (int)MathF.Floor(pos.Y / ChunkSizeM));

    private TerrainChunk GetChunkFast(Vector2 pos)
    {
        int cx = (int)MathF.Floor(pos.X * (1.0f / ChunkSizeM));
        int cy = (int)MathF.Floor(pos.Y * (1.0f / ChunkSizeM));
        if (_lastChunk != null && cx == _lastCx && cy == _lastCy) return _lastChunk;
        var ch = GetOrGenerateChunk(new Vector2I(cx, cy));
        _lastCx = cx;
        _lastCy = cy;
        _lastChunk = ch;
        return ch;
    }

    public void TouchChunk(Vector2I coord)
    {
        if (Chunks.TryGetValue(coord, out var ch))
            ch.LastAccessStamp = _accessClock;
    }

    public TerrainChunk GetOrGenerateChunk(Vector2I coord)
    {
        _accessClock++;
        if (Chunks.TryGetValue(coord, out var existing))
        {
            existing.LastAccessStamp = _accessClock;
            return existing;
        }
        ulong t0 = Time.GetTicksUsec();
        var chunk = new TerrainChunk(coord);
        WorldGen?.FillChunk(chunk, MacroPlanner);
        SyncBasinBridgesForPoint(chunk.Origin + Vector2.One * (ChunkSizeM * 0.5f));
        chunk.GenTimeMs = (Time.GetTicksUsec() - t0) / 1000.0f;
        chunk.LastAccessStamp = _accessClock;
        LastChunkGenMs = chunk.GenTimeMs;
        Chunks[coord] = chunk;
        ChunkVersion++;
        if (Chunks.Count > MaxCachedChunks) EvictLruChunk();
        return chunk;
    }

    public void AcceptGenerated(TerrainChunk source)
    {
        if (Chunks.ContainsKey(source.ChunkCoord)) return;
        var chunk = new TerrainChunk(source.ChunkCoord, source);
        SyncBasinBridgesForPoint(chunk.Origin + Vector2.One * (ChunkSizeM * 0.5f));
        _accessClock++;
        chunk.LastAccessStamp = _accessClock;
        Chunks[chunk.ChunkCoord] = chunk;
        ChunkVersion++;
        if (Chunks.Count > MaxCachedChunks) EvictLruChunk();
    }

    private const float NonRoadBridgePruneRadiusM = 110.0f;

    private void SyncBasinBridgesForPoint(Vector2 pos)
    {
        if (WorldGen?.Hydrology == null) return;
        var bc = MacroHydrology.WorldToBasinCoord(pos);
        if (!_bridgeBasinsSynced.Add(bc)) return;
        var basin = WorldGen.Hydrology.GetOrBuildBasin(bc);
        if (basin == null || basin.Bridges.Count == 0) return;

        float pruneSq = NonRoadBridgePruneRadiusM * NonRoadBridgePruneRadiusM;
        bool changed = false;
        for (int i = 0; i < basin.Bridges.Count; i++)
        {
            var nb = basin.Bridges[i];
            bool nearRoadBridge = false;
            for (int j = 0; j < Bridges.Count; j++)
            {
                if (Bridges[j].IsRoadBridge && Bridges[j].Center.DistanceSquaredTo(nb.Center) < pruneSq)
                {
                    nearRoadBridge = true;
                    break;
                }
            }
            if (!nearRoadBridge)
            {
                Bridges.Add(nb);
                changed = true;
            }
        }
        if (changed) BridgeVersion++;
    }

    /// <summary>
    /// Registers bridges wherever a road crosses a river, and automatically deletes any nearby
    /// non-road bridges (within pruneNonRoadRadiusM) so ONLY the road-connected bridge remains!
    /// </summary>
    public bool ApplyRoadBridges(IReadOnlyList<BridgeDef> roadBridges, float pruneNonRoadRadiusM = NonRoadBridgePruneRadiusM)
    {
        if (roadBridges == null || roadBridges.Count == 0) return false;
        float pruneSq = pruneNonRoadRadiusM * pruneNonRoadRadiusM;
        const float roadDedupSq = 42.0f * 42.0f;
        bool changed = false;

        for (int i = 0; i < roadBridges.Count; i++)
        {
            var rb = roadBridges[i];
            if (rb == null) continue;
            rb.IsRoadBridge = true;

            bool dupRoad = false;
            for (int j = 0; j < Bridges.Count; j++)
            {
                if (Bridges[j].IsRoadBridge && Bridges[j].Center.DistanceSquaredTo(rb.Center) < roadDedupSq)
                {
                    dupRoad = true;
                    break;
                }
            }

            // Always prune any nearby non-road bridge so no stray bridge sits next to a road bridge!
            for (int j = Bridges.Count - 1; j >= 0; j--)
            {
                if (!Bridges[j].IsRoadBridge && Bridges[j].Center.DistanceSquaredTo(rb.Center) < pruneSq)
                {
                    Bridges.RemoveAt(j);
                    changed = true;
                }
            }

            if (!dupRoad)
            {
                Bridges.Add(rb);
                changed = true;
            }
        }

        if (changed) BridgeVersion++;
        return changed;
    }

    private void EvictLruChunk()
    {
        Vector2I oldestKey = Vector2I.Zero;
        int oldestStamp = int.MaxValue;
        bool found = false;
        foreach (var (k, c) in Chunks)
        {
            if (c.LastAccessStamp < oldestStamp)
            {
                oldestStamp = c.LastAccessStamp;
                oldestKey = k;
                found = true;
            }
        }
        if (found)
        {
            if (_lastChunk == Chunks[oldestKey])
            {
                _lastChunk = null;
                _lastCx = -999999;
                _lastCy = -999999;
            }
            Chunks.Remove(oldestKey);
        }
    }

    public float GetForestWeight(Vector2 pos)
    {
        if (FieldMode == Mode.InfiniteStream)
        {
            if (IsFlat) return 0.0f;
            var chunk = GetChunkFast(pos);
            float fx = Math.Clamp((pos.X - chunk.Origin.X) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((pos.Y - chunk.Origin.Y) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * ChunkGridN, r1 = (y0 + 1) * ChunkGridN;
            var fg = chunk.ForestGrid;
            float a0 = fg[r0 + x0] + (fg[r0 + x0 + 1] - fg[r0 + x0]) * tx;
            float a1 = fg[r1 + x0] + (fg[r1 + x0 + 1] - fg[r1 + x0]) * tx;
            return a0 + (a1 - a0) * ty;
        }
        if (!HasFixedForest || ForestGrid.Length != Width * Height) return 0.0f;
        {
            float fx = Math.Clamp((pos.X - Origin.X) * _invCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((pos.Y - Origin.Y) * _invCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * Width, r1 = (y0 + 1) * Width;
            float b0 = ForestGrid[r0 + x0] + (ForestGrid[r0 + x0 + 1] - ForestGrid[r0 + x0]) * tx;
            float b1 = ForestGrid[r1 + x0] + (ForestGrid[r1 + x0 + 1] - ForestGrid[r1 + x0]) * tx;
            return b0 + (b1 - b0) * ty;
        }
    }

    public float GetForestDensity(Vector2 pos) => GetForestWeight(pos);
    public float ForestThreshold() => WorldGen != null ? WorldGen.ForestDistribution.forest_edge_threshold : VisionDefs.ForestDensityThreshold;
    public bool IsInForest(Vector2 pos) => GetForestDensity(pos) >= ForestThreshold();

    public void SetForestRect(Rect2 rect, float density = 0.85f)
    {
        if (FieldMode != Mode.FixedGrid) return;
        if (ForestGrid.Length != Width * Height) ForestGrid = new float[Width * Height];
        float d = Math.Clamp(density, 0.0f, 1.0f);
        for (int gy = 0; gy < Height; gy++)
        {
            float wy = Origin.Y + gy * CellSize;
            if (wy < rect.Position.Y || wy > rect.End.Y) continue;
            int row = gy * Width;
            for (int gx = 0; gx < Width; gx++)
            {
                float wx = Origin.X + gx * CellSize;
                if (wx >= rect.Position.X && wx <= rect.End.X)
                    ForestGrid[row + gx] = MathF.Max(ForestGrid[row + gx], d);
            }
        }
        if (d > 0.0f) HasFixedForest = true;
    }

    public Rect2 GetWorldRect() => new(Origin, new Vector2((Width - 1) * CellSize, (Height - 1) * CellSize));
    public int GridIndex(int gx, int gy) => gy * Width + gx;
    public Vector2 GridToWorld(int gx, int gy) => new(Origin.X + gx * CellSize, Origin.Y + gy * CellSize);

    public float GetHeight(Vector2 pos)
    {
        if (IsFlat) return 0.0f;
        if (FieldMode == Mode.InfiniteStream)
        {
            var chunk = GetChunkFast(pos);
            float fx = Math.Clamp((pos.X - chunk.Origin.X) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((pos.Y - chunk.Origin.Y) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * ChunkGridN, r1 = (y0 + 1) * ChunkGridN;
            var hg = chunk.HeightGrid;
            float hx0 = hg[r0 + x0] + (hg[r0 + x0 + 1] - hg[r0 + x0]) * tx;
            float hx1 = hg[r1 + x0] + (hg[r1 + x0 + 1] - hg[r1 + x0]) * tx;
            return hx0 + (hx1 - hx0) * ty;
        }
        {
            float fx = Math.Clamp((pos.X - Origin.X) * _invCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((pos.Y - Origin.Y) * _invCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * Width, r1 = (y0 + 1) * Width;
            float hx0 = HeightGrid[r0 + x0] + (HeightGrid[r0 + x0 + 1] - HeightGrid[r0 + x0]) * tx;
            float hx1 = HeightGrid[r1 + x0] + (HeightGrid[r1 + x0 + 1] - HeightGrid[r1 + x0]) * tx;
            return hx0 + (hx1 - hx0) * ty;
        }
    }

    public Vector2 GetGradient(Vector2 pos)
    {
        if (IsFlat) return Vector2.Zero;
        if (FieldMode == Mode.InfiniteStream)
        {
            var chunk = GetChunkFast(pos);
            float fx = Math.Clamp((pos.X - chunk.Origin.X) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((pos.Y - chunk.Origin.Y) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * ChunkGridN, r1 = (y0 + 1) * ChunkGridN;
            var hg = chunk.HeightGrid;
            float h00 = hg[r0 + x0], h10 = hg[r0 + x0 + 1], h01 = hg[r1 + x0], h11 = hg[r1 + x0 + 1];
            return new Vector2(
                ((h10 - h00) * (1.0f - ty) + (h11 - h01) * ty) * 0.5f,
                ((h01 - h00) * (1.0f - tx) + (h11 - h10) * tx) * 0.5f);
        }
        {
            float fx = Math.Clamp((pos.X - Origin.X) * _invCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((pos.Y - Origin.Y) * _invCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * Width, r1 = (y0 + 1) * Width;
            float h00 = HeightGrid[r0 + x0], h10 = HeightGrid[r0 + x0 + 1], h01 = HeightGrid[r1 + x0], h11 = HeightGrid[r1 + x0 + 1];
            return new Vector2(
                ((h10 - h00) * (1.0f - ty) + (h11 - h01) * ty) * _invCellSize,
                ((h01 - h00) * (1.0f - tx) + (h11 - h10) * tx) * _invCellSize);
        }
    }

    public float GetWaterDepth(Vector2 pos)
    {
        if (IsFlat) return 0.0f;
        if (FieldMode == Mode.InfiniteStream)
        {
            var chunk = GetChunkFast(pos);
            float fx = Math.Clamp((pos.X - chunk.Origin.X) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((pos.Y - chunk.Origin.Y) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * ChunkGridN, r1 = (y0 + 1) * ChunkGridN;
            var wg = chunk.WaterDepthGrid;
            float dx0 = wg[r0 + x0] + (wg[r0 + x0 + 1] - wg[r0 + x0]) * tx;
            float dx1 = wg[r1 + x0] + (wg[r1 + x0 + 1] - wg[r1 + x0]) * tx;
            return dx0 + (dx1 - dx0) * ty;
        }
        {
            float fx = Math.Clamp((pos.X - Origin.X) * _invCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((pos.Y - Origin.Y) * _invCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * Width, r1 = (y0 + 1) * Width;
            float dx0 = WaterDepthGrid[r0 + x0] + (WaterDepthGrid[r0 + x0 + 1] - WaterDepthGrid[r0 + x0]) * tx;
            float dx1 = WaterDepthGrid[r1 + x0] + (WaterDepthGrid[r1 + x0 + 1] - WaterDepthGrid[r1 + x0]) * tx;
            return dx0 + (dx1 - dx0) * ty;
        }
    }

    public float GetWaterSurfaceHeight(Vector2 pos)
    {
        if (IsFlat) return 0.0f;
        if (FieldMode == Mode.InfiniteStream)
        {
            var chunk = GetChunkFast(pos);
            var f = (pos - chunk.Origin) / ChunkCellSize + Vector2.One * ChunkHaloPad;
            int ix = Math.Clamp((int)f.X, 0, chunk.HaloN - 2);
            int iy = Math.Clamp((int)f.Y, 0, chunk.HaloN - 2);
            float tx = f.X - ix, ty = f.Y - iy;
            int r0 = iy * chunk.HaloN + ix;
            int r1 = r0 + chunk.HaloN;
            var ws = chunk.WaterSurfaceHalo;
            float s0 = ws[r0] + (ws[r0 + 1] - ws[r0]) * tx;
            float s1 = ws[r1] + (ws[r1 + 1] - ws[r1]) * tx;
            return s0 + (s1 - s0) * ty;
        }
        return GetHeight(pos);
    }

    /// <summary>
    /// Thread-safe, zero-allocation single-lookup sampler for 3D terrain mesh generation (Parallel.For safe!).
    /// Never cold-generates uncached infinite chunks on the main thread; returns false if chunk is not yet resident.
    /// </summary>
    public bool TrySampleRenderVertexThreadSafe(
        Vector2 pos,
        out float height,
        out Vector2 grad,
        out float waterDepth,
        out float riverSdf,
        out float waterSurfaceH,
        out Vector2 waterFlow)
    {
        if (IsFlat)
        {
            height = 0.0f; grad = Vector2.Zero; waterDepth = 0.0f;
            riverSdf = 999.0f; waterSurfaceH = 0.0f; waterFlow = Vector2.Zero;
            return true;
        }
        if (FieldMode == Mode.InfiniteStream)
        {
            var cc = WorldToChunkCoord(pos);
            if (!Chunks.TryGetValue(cc, out var chunk))
            {
                // Seamless continuous macro-mountain fallback while background chunk workers finish (~1-2 frames):
                // matches surrounding mountain elevation & slope with ZERO vertical 3.2m trenches and ZERO main-thread stall!
                if (WorldGen != null)
                {
                    float h0 = WorldGen.SampleDrainageHeight(pos);
                    float hx = WorldGen.SampleDrainageHeight(pos + new Vector2(2.0f, 0.0f));
                    float hz = WorldGen.SampleDrainageHeight(pos + new Vector2(0.0f, 2.0f));
                    height = h0;
                    grad = new Vector2((hx - h0) * 0.5f, (hz - h0) * 0.5f);
                    waterSurfaceH = h0;
                }
                else
                {
                    height = 3.2f; grad = Vector2.Zero; waterSurfaceH = 2.0f;
                }
                waterDepth = 0.0f;
                riverSdf = 999.0f;
                waterFlow = Vector2.Zero;
                return false;
            }
            // Keep visible chunks hot in LRU so EvictLruChunk() never evicts onscreen terrain!
            chunk.LastAccessStamp = _accessClock;
            float fx = Math.Clamp((pos.X - chunk.Origin.X) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((pos.Y - chunk.Origin.Y) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * ChunkGridN, r1 = (y0 + 1) * ChunkGridN;

            var hg = chunk.HeightGrid;
            float h00 = hg[r0 + x0], h10 = hg[r0 + x0 + 1], h01 = hg[r1 + x0], h11 = hg[r1 + x0 + 1];
            height = (h00 + (h10 - h00) * tx) + ((h01 + (h11 - h01) * tx) - (h00 + (h10 - h00) * tx)) * ty;
            grad = new Vector2(
                ((h10 - h00) * (1.0f - ty) + (h11 - h01) * ty) * 0.5f,
                ((h01 - h00) * (1.0f - tx) + (h11 - h10) * tx) * 0.5f);

            var wg = chunk.WaterDepthGrid;
            float d0 = wg[r0 + x0] + (wg[r0 + x0 + 1] - wg[r0 + x0]) * tx;
            float d1 = wg[r1 + x0] + (wg[r1 + x0 + 1] - wg[r1 + x0]) * tx;
            waterDepth = d0 + (d1 - d0) * ty;

            var fg = chunk.WaterFlowGrid;
            waterFlow = fg[r0 + x0].Lerp(fg[r0 + x0 + 1], tx).Lerp(fg[r1 + x0].Lerp(fg[r1 + x0 + 1], tx), ty);

            float hfx = fx + ChunkHaloPad, hfy = fy + ChunkHaloPad;
            int ix = Math.Clamp((int)hfx, 0, chunk.HaloN - 2);
            int iy = Math.Clamp((int)hfy, 0, chunk.HaloN - 2);
            float htx = hfx - ix, hty = hfy - iy;
            int hr0 = iy * chunk.HaloN + ix, hr1 = hr0 + chunk.HaloN;
            var rs = chunk.RiverSdfHalo;
            float s0 = rs[hr0] + (rs[hr0 + 1] - rs[hr0]) * htx;
            float s1 = rs[hr1] + (rs[hr1 + 1] - rs[hr1]) * htx;
            riverSdf = s0 + (s1 - s0) * hty;

            var ws = chunk.WaterSurfaceHalo;
            float w0 = ws[hr0] + (ws[hr0 + 1] - ws[hr0]) * htx;
            float w1 = ws[hr1] + (ws[hr1 + 1] - ws[hr1]) * htx;
            waterSurfaceH = w0 + (w1 - w0) * hty;
            return true;
        }
        else
        {
            height = GetHeight(pos);
            grad = GetGradient(pos);
            waterDepth = GetWaterDepth(pos);
            riverSdf = GetRiverGeometry(pos).X;
            waterSurfaceH = height;
            waterFlow = GetWaterFlow(pos);
            return true;
        }
    }

    public Vector2 GetWaterFlow(Vector2 pos)
    {
        if (IsFlat) return Vector2.Zero;
        if (FieldMode == Mode.InfiniteStream)
        {
            var chunk = GetChunkFast(pos);
            float fx = Math.Clamp((pos.X - chunk.Origin.X) * 0.5f, 0.0f, ChunkGridN - 1);
            float fy = Math.Clamp((pos.Y - chunk.Origin.Y) * 0.5f, 0.0f, ChunkGridN - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * ChunkGridN, r1 = (y0 + 1) * ChunkGridN;
            var fg = chunk.WaterFlowGrid;
            return fg[r0 + x0].Lerp(fg[r0 + x0 + 1], tx).Lerp(fg[r1 + x0].Lerp(fg[r1 + x0 + 1], tx), ty);
        }
        {
            float fx = Math.Clamp((pos.X - Origin.X) * _invCellSize, 0.0f, Width - 1);
            float fy = Math.Clamp((pos.Y - Origin.Y) * _invCellSize, 0.0f, Height - 1);
            int x0 = Math.Min((int)MathF.Floor(fx), Width - 2);
            int y0 = Math.Min((int)MathF.Floor(fy), Height - 2);
            float tx = fx - x0, ty = fy - y0;
            int r0 = y0 * Width, r1 = (y0 + 1) * Width;
            return WaterFlowGrid[r0 + x0].Lerp(WaterFlowGrid[r0 + x0 + 1], tx)
                .Lerp(WaterFlowGrid[r1 + x0].Lerp(WaterFlowGrid[r1 + x0 + 1], tx), ty);
        }
    }

    public Vector2 GetRiverGeometry(Vector2 pos)
    {
        if (IsFlat) return new Vector2(14.0f, 0.0f);
        if (FieldMode == Mode.InfiniteStream)
        {
            var chunk = GetChunkFast(pos);
            var f = (pos - chunk.Origin) / ChunkCellSize + Vector2.One * ChunkHaloPad;
            int ix = (int)f.X;
            int iy = (int)f.Y;
            int idx = iy * chunk.HaloN + ix;
            var a = new Vector2(chunk.RiverSdfHalo[idx], chunk.RiverHwHalo[idx]);
            var b = new Vector2(chunk.RiverSdfHalo[idx + 1], chunk.RiverHwHalo[idx + 1]);
            idx += chunk.HaloN;
            var c = new Vector2(chunk.RiverSdfHalo[idx], chunk.RiverHwHalo[idx]);
            var d = new Vector2(chunk.RiverSdfHalo[idx + 1], chunk.RiverHwHalo[idx + 1]);
            return a.Lerp(b, f.X - ix).Lerp(c.Lerp(d, f.X - ix), f.Y - iy);
        }
        if (pos.Y < Origin.Y || pos.Y > _maxY) return new Vector2(14.0f, 0.0f);
        if (_fixedBankSpans.Length == 0) CacheFixedBankSpans();
        float row = (pos.Y - Origin.Y) * _invCellSize;
        int y = Math.Min((int)row, Height - 2);
        var lo = _fixedBankSpans[y];
        var hi = _fixedBankSpans[y + 1];
        if (lo == Vector2.Inf || hi == Vector2.Inf) return new Vector2(14.0f, 0.0f);
        var banks = lo.Lerp(hi, row - y);
        return new Vector2(MathF.Max(banks.X - pos.X, pos.X - banks.Y), (banks.Y - banks.X) * 0.5f);
    }

    private void CacheFixedBankSpans()
    {
        _fixedBankSpans = new Vector2[Height];
        Array.Fill(_fixedBankSpans, Vector2.Inf);
        for (int y = 0; y < Height; y++)
        {
            int start = y * Width;
            int left = 0;
            while (left < Width && WaterDepthGrid[start + left] <= ShallowWaterMin) left++;
            if (left == Width) continue;
            int right = Width - 1;
            while (WaterDepthGrid[start + right] <= ShallowWaterMin) right--;
            float first = left;
            if (left > 0)
                first -= Mathf.InverseLerp(WaterDepthGrid[start + left], WaterDepthGrid[start + left - 1], ShallowWaterMin);
            float last = right;
            if (right < Width - 1)
                last += Mathf.InverseLerp(WaterDepthGrid[start + right], WaterDepthGrid[start + right + 1], ShallowWaterMin);
            _fixedBankSpans[y] = new Vector2(first, last) * CellSize + Vector2.One * Origin.X;
        }
    }

    public bool IsCliff(Vector2 pos)
    {
        if (IsFlat || GetWaterDepth(pos) > ShallowWaterMin) return false;
        var grad = GetGradient(pos);
        float slopeSq = grad.LengthSquared();
        if (slopeSq <= CliffGradient * CliffGradient) return false;
        // True sheer chiseled cliff walls (> ~48°, slope > 1.10) are solid impassable collision volumes even when planar!
        if (slopeSq >= 1.10f * 1.10f) return true;
        float slope = MathF.Sqrt(slopeSq);
        var uphill = grad / slope;
        float above = GetGradient(pos + uphill * CliffLineReach).Dot(uphill);
        float below = GetGradient(pos - uphill * CliffLineReach).Dot(uphill);
        return IsCliffBend(slope, above, below);
    }

    private static bool IsCliffBend(float slope, float above, float below)
    {
        float bend = 2.0f * slope - above - below;
        if (bend <= 0.12f || MathF.Min(above, below) <= -0.45f) return false;
        float across = 0.5f * CliffLineReach * (below - above) / bend;
        return MathF.Abs(across) <= CliffLineHalfWidth;
    }

    public bool IsDeepWater(Vector2 pos) => !IsFlat && !RiverFrozen && GetWaterDepth(pos) > DeepWaterDepth;
    public bool IsShallowWater(Vector2 pos)
    {
        if (IsFlat) return false;
        float d = GetWaterDepth(pos);
        return d > ShallowWaterMin && (RiverFrozen || d <= DeepWaterDepth);
    }
    public void AddBridge(BridgeDef bridge)
    {
        if (bridge == null) return;
        Bridges.Add(bridge);
        BridgeVersion++;
    }

    public bool TryGetBridgeDeckHeight(Vector2 pos, out float deckY)
    {
        for (int i = 0; i < Bridges.Count; i++)
        {
            var b = Bridges[i];
            float dx = pos.X - b.Center.X;
            float dy = pos.Y - b.Center.Y;
            float along = dx * b.Axis.X + dy * b.Axis.Y;
            if (MathF.Abs(along) > b.HalfLength) continue;
            float across = dx * b.Normal.X + dy * b.Normal.Y;
            if (MathF.Abs(across) > b.HalfWidth) continue;
            float u = along / MathF.Max(1.0f, b.HalfLength);
            float arch = (b.IsStone ? 0.58f : 0.24f) * MathF.Max(0.0f, 1.0f - u * u);
            deckY = b.DeckHeight + arch;
            return true;
        }
        deckY = 0.0f;
        return false;
    }

    public bool IsBridgeParapet(Vector2 pos, out Vector2 pushDir)
    {
        for (int i = 0; i < Bridges.Count; i++)
        {
            var b = Bridges[i];
            float dx = pos.X - b.Center.X;
            float dy = pos.Y - b.Center.Y;
            float along = dx * b.Axis.X + dy * b.Axis.Y;
            float absAlong = MathF.Abs(along);
            if (absAlong > b.HalfLength + 0.95f) continue;
            float across = dx * b.Normal.X + dy * b.Normal.Y;
            float absAcross = MathF.Abs(across);
            float clearHalfW = MathF.Max(1.6f, b.HalfWidth - TerrainFieldCs.BridgeParapetInset);
            if (absAcross >= clearHalfW && absAcross <= b.HalfWidth + 0.90f)
            {
                float signAcross = across >= 0.0f ? 1.0f : -1.0f;
                if (absAlong <= b.HalfLength - 0.45f)
                {
                    pushDir = b.Normal * (absAcross < b.HalfWidth ? -signAcross : signAcross);
                }
                else
                {
                    float endSign = along >= 0.0f ? 1.0f : -1.0f;
                    pushDir = (b.Axis * (endSign * 0.65f) - b.Normal * (signAcross * 0.76f)).Normalized();
                }
                return true;
            }
        }
        pushDir = Vector2.Zero;
        return false;
    }

    public bool IsPassable(Vector2 pos)
    {
        if (IsFlat) return true;
        if (IsBridgeParapet(pos, out _)) return false;
        if (TryGetBridgeDeckHeight(pos, out _)) return true;
        return !IsDeepWater(pos) && !IsCliff(pos);
    }

    public Vector2 GetImpassableNormal(Vector2 pos)
    {
        if (IsFlat) return Vector2.Zero;
        if (IsBridgeParapet(pos, out var bridgePush)) return bridgePush;
        if (IsDeepWater(pos))
        {
            float dx = GetWaterDepth(pos + new Vector2(1.5f, 0.0f)) - GetWaterDepth(pos - new Vector2(1.5f, 0.0f));
            float dy = GetWaterDepth(pos + new Vector2(0.0f, 1.5f)) - GetWaterDepth(pos - new Vector2(0.0f, 1.5f));
            var outBank = new Vector2(-dx, -dy);
            if (outBank.LengthSquared() > 0.0001f) return outBank.Normalized();
        }
        var hGrad = GetGradient(pos);
        float gSq = hGrad.LengthSquared();
        if (gSq > 0.0001f)
        {
            float slope = MathF.Sqrt(gSq);
            var uphill = hGrad / slope;
            if (slope > 0.45f)
            {
                float above = GetGradient(pos + uphill * CliffLineReach).Dot(uphill);
                float below = GetGradient(pos - uphill * CliffLineReach).Dot(uphill);
                float bend = 2.0f * slope - above - below;
                if (bend > 0.12f && MathF.Min(above, below) > -0.45f)
                {
                    float across = 0.5f * CliffLineReach * (below - above) / bend;
                    return across > 0.0f ? uphill : -uphill;
                }
            }
            var downhill = -uphill;
            bool downhillOk = IsPassable(pos + downhill * 1.5f);
            bool uphillOk = IsPassable(pos - downhill * 1.5f);
            if (uphillOk && !downhillOk) return -downhill;
            return downhill;
        }
        ReadOnlySpan<float> rings = stackalloc float[] { 1.5f, 3.0f, 6.0f };
        foreach (float ring in rings)
        {
            for (int k = 0; k < 8; k++)
            {
                var dir = Vector2.FromAngle(k * (Mathf.Tau / 8.0f));
                if (IsPassable(pos + dir * ring)) return dir;
            }
        }
        return Vector2.Left;
    }

    public (float Height, float SlopeDeg, float WaterDepth, string TerrainKind) SampleInfo(Vector2 pos)
    {
        float h = GetHeight(pos);
        float gradLen = GetGradient(pos).Length();
        float slopeDeg = Mathf.RadToDeg(MathF.Atan(gradLen));
        float wd = GetWaterDepth(pos);
        string kind = "land";
        if (wd > DeepWaterDepth) kind = "deep_water";
        else if (IsCliff(pos)) kind = "cliff";
        else if (wd > ShallowWaterMin) kind = "ford";
        return (h, slopeDeg, wd, kind);
    }
}
