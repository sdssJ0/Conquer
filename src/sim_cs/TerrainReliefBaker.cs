using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Bakes the 37x37 RGBA8 terrain relief texture (data_tex_b):
///   R = cast shadow (18 ray-march steps toward the sun, ~45 m reach)
///   G = analytical straight ridge
///   B = multi-scale convex ridge curvature (2 m + 4 m taps), normalized to [0, 1]
///   A = mountain spur envelope
/// </summary>
public sealed class TerrainReliefBaker
{
    public static readonly Vector2 SunXy = new(-0.55f, -0.65f);
    public static readonly float SunTanElev = 0.52f / MathF.Sqrt(0.55f * 0.55f + 0.65f * 0.65f);
    public const float RayStepM = 2.5f;
    public const int RaySteps = 18;
    public const float RidgeMinCurvature = 0.009f;
    public const float RidgeHalfCurvature = 0.036f;
    public const int MaxHeightTiles = 48;

    private readonly Dictionary<Vector2I, float[]> _heights = new();
    private readonly LinkedList<Vector2I> _lru = new();
    private readonly Dictionary<Vector2I, LinkedListNode<Vector2I>> _lruNodes = new();
    private ulong _plannerId = ulong.MaxValue;

    public byte[] Bake(WorldGen source, TerrainField.TerrainChunk chunk, MacroWorldPlanner planner)
    {
        ulong plannerId = planner != null ? planner.GetInstanceId() : 0UL;
        if (plannerId != _plannerId)
        {
            _heights.Clear();
            _lru.Clear();
            _lruNodes.Clear();
            _plannerId = plannerId;
        }

        int halo = chunk.HaloN;
        int side = chunk.GridN - 1;
        int haloPad = (halo - chunk.GridN) >> 1;
        float cellSize = chunk.CellSize;
        var haloStart = chunk.ChunkCoord * side - Vector2I.One * haloPad;

        var steps = new Vector2[RaySteps];
        var rayCellStep = SunXy.Normalized() * (RayStepM / cellSize);
        for (int i = 0; i < RaySteps; i++)
            steps[i] = rayCellStep * (i + 1);
        var rayEnd = new Vector2I((int)MathF.Floor(steps[RaySteps - 1].X), (int)MathF.Floor(steps[RaySteps - 1].Y));

        var nearPadding = new Vector2I(Math.Min(rayEnd.X, -2), Math.Min(rayEnd.Y, -2));
        var patchStart = haloStart + nearPadding;
        var patchSize = new Vector2I(halo + 2 - nearPadding.X, halo + 2 - nearPadding.Y);
        var grid = HeightPatch(source, planner, patchStart, patchSize, side, cellSize);
        int width = patchSize.X;
        int centerOffset = -nearPadding.Y * width - nearPadding.X;

        var rayIndex = new int[RaySteps];
        var rayUv = new Vector2[RaySteps];
        var rayHeight = new float[RaySteps];
        for (int i = 0; i < RaySteps; i++)
        {
            float fx = MathF.Floor(steps[i].X);
            float fy = MathF.Floor(steps[i].Y);
            rayIndex[i] = (int)fy * width + (int)fx;
            rayUv[i] = new Vector2(steps[i].X - fx, steps[i].Y - fy);
            rayHeight[i] = (i + 1) * RayStepM * SunTanElev * 0.75f;
        }

        var packed = new byte[halo * halo * 4];
        float cs2 = cellSize * cellSize;
        float invCs2 = 1.0f / cs2;
        float inv4Cs2 = 0.25f * invCs2;

        for (int y = 0; y < halo; y++)
        {
            for (int x = 0; x < halo; x++)
            {
                int center = centerOffset + y * width + x;
                float h = grid[center];
                float occlusion = 0.0f;
                for (int tap = 0; tap < RaySteps; tap++)
                {
                    int i = center + rayIndex[tap];
                    var uv = rayUv[tap];
                    float a0 = grid[i] + (grid[i + 1] - grid[i]) * uv.X;
                    float a1 = grid[i + width] + (grid[i + width + 1] - grid[i + width]) * uv.X;
                    float height = a0 + (a1 - a0) * uv.Y;
                    occlusion = MathF.Max(occlusion, (height - h - rayHeight[tap]) / 2.8f);
                    if (occlusion >= 1.0f) break;
                }

                float k2 = (AxisSum(grid, center, width, 1) - 4.0f * h) * invCs2;
                float k4 = (AxisSum(grid, center, width, 2) - 4.0f * h) * inv4Cs2;
                float curvature = k2 + (k4 - k2) * 0.60f;
                float convexity = MathF.Max(0.0f, -curvature);
                convexity = MathF.Max(0.0f, convexity - RidgeMinCurvature);

                int byteIdx = (y * halo + x) * 4;
                var mountain = chunk.MountainHalo[y * halo + x];
                packed[byteIdx] = Unorm(occlusion);
                packed[byteIdx + 1] = Unorm(mountain.X);
                packed[byteIdx + 2] = Unorm(convexity / (convexity + RidgeHalfCurvature));
                packed[byteIdx + 3] = Unorm(mountain.Y);
            }
        }
        return packed;
    }

    private float[] HeightPatch(WorldGen source, MacroWorldPlanner planner, Vector2I origin, Vector2I size, int side, float cellSize)
    {
        var grid = new float[size.X * size.Y];
        var area = new Rect2I(origin, size);
        int loX = (int)MathF.Floor((float)area.Position.X / side);
        int loY = (int)MathF.Floor((float)area.Position.Y / side);
        int hiX = (int)MathF.Floor((float)(area.End.X - 1) / side);
        int hiY = (int)MathF.Floor((float)(area.End.Y - 1) / side);

        for (int ty = loY; ty <= hiY; ty++)
        {
            for (int tx = loX; tx <= hiX; tx++)
            {
                var key = new Vector2I(tx, ty);
                var tileStart = key * side;
                var overlap = area.Intersection(new Rect2I(tileStart, new Vector2I(side, side)));
                if (!_heights.TryGetValue(key, out var values))
                {
                    values = source.SampleReliefHeightTile(key, side, cellSize, planner);
                    if (_heights.Count >= MaxHeightTiles && _lru.First != null)
                    {
                        var oldest = _lru.First.Value;
                        _lru.RemoveFirst();
                        _lruNodes.Remove(oldest);
                        _heights.Remove(oldest);
                    }
                    _heights[key] = values;
                    _lruNodes[key] = _lru.AddLast(key);
                }
                else
                {
                    if (_lruNodes.TryGetValue(key, out var node))
                    {
                        _lru.Remove(node);
                        _lru.AddLast(node);
                    }
                }
                for (int y = overlap.Position.Y; y < overlap.End.Y; y++)
                {
                    int dest = (y - origin.Y) * size.X - origin.X;
                    int src = (y - tileStart.Y) * side - tileStart.X;
                    for (int x = overlap.Position.X; x < overlap.End.X; x++)
                        grid[dest + x] = values[src + x];
                }
            }
        }
        return grid;
    }

    private static float AxisSum(float[] grid, int center, int width, int radius) =>
        grid[center - radius] + grid[center + radius] + grid[center - radius * width] + grid[center + radius * width];

    private static byte Unorm(float value) =>
        (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0.0f, 1.0f) * 255.0f), 0, 255);
}
