using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// C# hex-grid forest tree placement &amp; thinning for infinite streaming terrain chunks.
/// Matches forest_distribution.gd bit-for-bit (using GD.Hash on Vector3I) with zero GDScript per-tree callbacks.
/// </summary>
public sealed class ForestPlacerCs
{
    private const double HexHeight = 0.866025403784;
    private const double HighlandTopM = 21.0;
    private const double CellJitter = 0.26;
    private const float ChunkSizeM = 64.0f;
    private const int ChunkGridN = 33;
    private const int ChunkHaloPad = 2;
    private const int ChunkHaloN = 37;
    private static readonly float ShadowLen = new Vector2(0.45f, 0.52f).Length();

    private static readonly Vector2I[] Neighbors =
    {
        new(1, 0), new(-1, 0), new(0, 1),
        new(0, -1), new(1, -1), new(-1, 1),
    };

    private static readonly Vector2[] Axes =
    {
        Vector2.Right, Vector2.Down, Vector2.Left, Vector2.Up,
    };

    private sealed class ChunkData
    {
        public float OriginX;
        public float OriginY;
        public float[] Height;
        public float[] Water;
        public float[] Forest;
        public float[] RiverSdf;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Smoothstep(double e0, double e1, double x)
    {
        double t = Math.Clamp((x - e0) / (e1 - e0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long PackCoord(int cx, int cy) => ((long)cx << 32) | (uint)cy;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ChunkData GetChunk(Dictionary<long, ChunkData> map, float wx, float wy)
    {
        int cx = (int)MathF.Floor(wx / ChunkSizeM);
        int cy = (int)MathF.Floor(wy / ChunkSizeM);
        map.TryGetValue(PackCoord(cx, cy), out var c);
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SampleGrid33(float[] grid, float ox, float oy, float wx, float wy)
    {
        float fx = Math.Clamp((wx - ox) * 0.5f, 0.0f, ChunkGridN - 1);
        float fy = Math.Clamp((wy - oy) * 0.5f, 0.0f, ChunkGridN - 1);
        int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
        int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
        float tx = fx - x0;
        float ty = fy - y0;
        int r0 = y0 * ChunkGridN;
        int r1 = r0 + ChunkGridN;
        float a = grid[r0 + x0] + (grid[r0 + x0 + 1] - grid[r0 + x0]) * tx;
        float b = grid[r1 + x0] + (grid[r1 + x0 + 1] - grid[r1 + x0]) * tx;
        return a + (b - a) * ty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SampleGradSq(ChunkData c, float wx, float wy)
    {
        float fx = Math.Clamp((wx - c.OriginX) * 0.5f, 0.0f, ChunkGridN - 1);
        float fy = Math.Clamp((wy - c.OriginY) * 0.5f, 0.0f, ChunkGridN - 1);
        int x0 = Math.Min((int)MathF.Floor(fx), ChunkGridN - 2);
        int y0 = Math.Min((int)MathF.Floor(fy), ChunkGridN - 2);
        float tx = fx - x0;
        float ty = fy - y0;
        int r0 = y0 * ChunkGridN;
        int r1 = r0 + ChunkGridN;
        var hg = c.Height;
        float h00 = hg[r0 + x0];
        float h10 = hg[r0 + x0 + 1];
        float h01 = hg[r1 + x0];
        float h11 = hg[r1 + x0 + 1];
        float dhx = ((h10 - h00) * (1.0f - ty) + (h11 - h01) * ty) * 0.5f;
        float dhy = ((h01 - h00) * (1.0f - tx) + (h11 - h10) * tx) * 0.5f;
        return dhx * dhx + dhy * dhy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SampleRiverSdf(ChunkData c, float wx, float wy)
    {
        float fx = (wx - c.OriginX) * 0.5f + ChunkHaloPad;
        float fy = (wy - c.OriginY) * 0.5f + ChunkHaloPad;
        int ix = Math.Clamp((int)fx, 0, ChunkHaloN - 2);
        int iy = Math.Clamp((int)fy, 0, ChunkHaloN - 2);
        float tx = fx - ix;
        float ty = fy - iy;
        int idx = iy * ChunkHaloN + ix;
        var sdf = c.RiverSdf;
        float a = sdf[idx] + (sdf[idx + 1] - sdf[idx]) * tx;
        idx += ChunkHaloN;
        float b = sdf[idx] + (sdf[idx + 1] - sdf[idx]) * tx;
        return a + (b - a) * ty;
    }

    public Vector4[] BuildChunkInfinite(
        Rect2 rect,
        int seed,
        float baseCanopyRadius,
        float hexSpacingRatio,
        float coreKeepProb,
        float minDistRatio,
        float forestEdgeThreshold,
        float forestCoreThreshold,
        float maxTreeSlope,
        float cliffGradient,
        float cliffBufferMargin,
        float contourNudgeMaxRatio,
        Godot.Collections.Array fortresses,
        int[] chunkCoords,
        Godot.Collections.Array chunkHeights,
        Godot.Collections.Array chunkWaters,
        Godot.Collections.Array chunkForests,
        Godot.Collections.Array chunkRiverSdfs)
    {
        int chunkCnt = chunkCoords.Length / 2;
        var chunkMap = new Dictionary<long, ChunkData>(chunkCnt);
        for (int i = 0; i < chunkCnt; i++)
        {
            int cx = chunkCoords[i * 2];
            int cy = chunkCoords[i * 2 + 1];
            chunkMap[PackCoord(cx, cy)] = new ChunkData
            {
                OriginX = cx * ChunkSizeM,
                OriginY = cy * ChunkSizeM,
                Height = chunkHeights[i].AsFloat32Array(),
                Water = chunkWaters[i].AsFloat32Array(),
                Forest = chunkForests[i].AsFloat32Array(),
                RiverSdf = chunkRiverSdfs[i].AsFloat32Array(),
            };
        }

        Rect2[] fortArr = Array.Empty<Rect2>();
        if (fortresses != null && fortresses.Count > 0)
        {
            fortArr = new Rect2[fortresses.Count];
            for (int i = 0; i < fortresses.Count; i++)
                fortArr[i] = fortresses[i].AsRect2();
        }

        double step = Math.Max(1.0, baseCanopyRadius * hexSpacingRatio);
        double rowStride = step * HexHeight;
        double margin = step * (CellJitter + contourNudgeMaxRatio);
        double minRadiusSq = (baseCanopyRadius * minDistRatio) * (baseCanopyRadius * minDistRatio);
        float maxSlopeSq = maxTreeSlope * maxTreeSlope;
        float cliffLimitSq = (cliffGradient * 0.88f) * (cliffGradient * 0.88f);
        double maxKeepGate = Math.Max(0.45, coreKeepProb);

        var candidates = new Dictionary<long, Vector4>(256);
        var survivors = new Dictionary<long, bool>(256);
        var points = new List<Vector4>(128);

        Vector4 Candidate(int q, int r)
        {
            long cellKey = PackCoord(q, r);
            if (candidates.TryGetValue(cellKey, out var cached))
                return cached;

            uint key = unchecked((uint)GD.Hash(new Vector3I(q, r, seed)));
            uint style = unchecked((uint)GD.Hash(new Vector3I(r, seed ^ 14813, q))) & 0xfffffu;
            double cx = step * (q + r * 0.5);
            double cy = step * HexHeight * r;
            double ang = (key & 4095u) / 4096.0 * Math.Tau;
            double radOff = step * CellJitter * Math.Sqrt(((key >> 12) & 1023u) / 1023.0);
            float px = (float)(cx + Math.Cos(ang) * radOff);
            float py = (float)(cy + Math.Sin(ang) * radOff);

            candidates[cellKey] = Vector4.Zero;
            double keepRoll = ((key >> 22) & 1023u) / 1023.0;
            if (keepRoll > maxKeepGate)
                return Vector4.Zero;

            var c = GetChunk(chunkMap, px, py);
            if (c == null) return Vector4.Zero;

            float density = SampleGrid33(c.Forest, c.OriginX, c.OriginY, px, py);
            if (density < forestEdgeThreshold)
                return Vector4.Zero;

            double edge = Smoothstep(forestEdgeThreshold, forestCoreThreshold, density);
            float height = SampleGrid33(c.Height, c.OriginX, c.OriginY, px, py);
            double highland = Smoothstep(0.42, 0.82, height / HighlandTopM);
            double keep = Lerp(0.45, coreKeepProb, edge) * Lerp(1.0, 0.62, highland);
            if (keepRoll > keep)
                return Vector4.Zero;

            double radius = baseCanopyRadius * Lerp(0.84, 1.20, ((style >> 10) & 1023u) / 1023.0);
            radius *= Lerp(0.76, 1.04, edge) * Lerp(1.0, 0.76, highland);
            float radF = (float)radius;

            if (fortArr.Length > 0)
            {
                float grow = radF + ShadowLen;
                for (int fi = 0; fi < fortArr.Length; fi++)
                {
                    var box = fortArr[fi];
                    if (px >= box.Position.X - grow && py >= box.Position.Y - grow &&
                        px < box.End.X + grow && py < box.End.Y + grow)
                        return Vector4.Zero;
                }
            }

            if (SampleGrid33(c.Water, c.OriginX, c.OriginY, px, py) > 0.01f ||
                SampleRiverSdf(c, px, py) <= radF + 2.0f)
                return Vector4.Zero;

            if (SampleGradSq(c, px, py) >= maxSlopeSq)
                return Vector4.Zero;

            float footDist = radF + 0.9f;
            for (int ai = 0; ai < 4; ai++)
            {
                float fx = px + Axes[ai].X * footDist;
                float fy = py + Axes[ai].Y * footDist;
                var fc = GetChunk(chunkMap, fx, fy);
                if (fc != null && SampleGradSq(fc, fx, fy) >= maxSlopeSq)
                    return Vector4.Zero;
            }

            float guardR = radF + cliffBufferMargin;
            for (int gi = 0; gi < 8; gi++)
            {
                double ga = gi * Math.Tau / 8.0;
                float gx = px + (float)Math.Cos(ga) * guardR;
                float gy = py + (float)Math.Sin(ga) * guardR;
                var gc = GetChunk(chunkMap, gx, gy);
                if (gc != null && (SampleGradSq(gc, gx, gy) >= cliffLimitSq ||
                    SampleGrid33(gc.Water, gc.OriginX, gc.OriginY, gx, gy) > 0.01f))
                    return Vector4.Zero;
            }

            bool sparse = edge <= 0.55 || highland >= 0.45;
            var tree = new Vector4(px, py, radF, style | (sparse ? (1u << 20) : 0u));
            candidates[cellKey] = tree;
            return tree;
        }

        bool SurvivesThinning(int q, int r)
        {
            long cellKey = PackCoord(q, r);
            if (survivors.TryGetValue(cellKey, out bool cached))
                return cached;
            survivors[cellKey] = false;
            var tree = Candidate(q, r);
            if (tree.Z <= 0.0f) return false;
            int rank = ((int)tree.W) & 0xfffff;
            for (int ni = 0; ni < 6; ni++)
            {
                var d = Neighbors[ni];
                var other = Candidate(q + d.X, r + d.Y);
                if (other.Z <= 0.0f) continue;
                int otherRank = ((int)other.W) & 0xfffff;
                bool wins = otherRank > rank || (otherRank == rank && (d.Y > 0 || (d.Y == 0 && d.X > 0)));
                if (wins)
                {
                    double dx = tree.X - other.X;
                    double dy = tree.Y - other.Y;
                    if (dx * dx + dy * dy < minRadiusSq)
                        return false;
                }
            }
            survivors[cellKey] = true;
            return true;
        }

        int rMin = (int)Math.Floor((rect.Position.Y - margin) / rowStride);
        int rMax = (int)Math.Ceiling((rect.End.Y + margin) / rowStride);
        for (int r = rMin; r <= rMax; r++)
        {
            double offset = r * 0.5;
            int qLo = (int)Math.Floor((rect.Position.X - margin) / step - offset);
            int qHi = (int)Math.Ceiling((rect.End.X + margin) / step - offset);
            for (int q = qLo; q <= qHi; q++)
            {
                var tree = Candidate(q, r);
                if (tree.Z <= 0.0f) continue;
                if (tree.X < rect.Position.X || tree.Y < rect.Position.Y ||
                    tree.X >= rect.End.X || tree.Y >= rect.End.Y)
                    continue;
                if (!SurvivesThinning(q, r)) continue;
                for (int ni = 0; ni < 6; ni++)
                {
                    var d = Neighbors[ni];
                    if (SurvivesThinning(q + d.X, r + d.Y))
                    {
                        points.Add(tree);
                        break;
                    }
                }
            }
        }

        return points.Count == 0 ? Array.Empty<Vector4>() : points.ToArray();
    }
}
