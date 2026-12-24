using System;
using System.Collections.Generic;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Swiss Relief topographic extraction &amp; hypsometric map baker for FIXED_GRID Layer 0 (TerrainLayer).
/// Ported from src/render/contour_builder.gd.
/// </summary>
public static class ContourBuilder
{
    public const float MinorIntervalM = 2.0f;
    public const float MajorIntervalM = 6.0f;
    public const float InnerRippleDepth = 1.08f;

    public static (Vector2[] Minor, Vector2[] Major) BuildContours(TerrainField terrain)
    {
        if (terrain == null || terrain.IsFlat)
            return (Array.Empty<Vector2>(), Array.Empty<Vector2>());
        return ExtractContoursFromGrid(terrain.HeightGrid, terrain.WaterDepthGrid,
            terrain.Width, terrain.Height, terrain.CellSize, terrain.Origin, Vector2.Zero);
    }

    public static Vector2[] BuildRiverBankLines(TerrainField terrain)
    {
        if (terrain == null || terrain.IsFlat) return Array.Empty<Vector2>();
        return ExtractWaterIsoline(terrain.WaterDepthGrid, terrain.Width, terrain.Height,
            terrain.CellSize, terrain.Origin, Vector2.Zero, TerrainField.ShallowWaterMin);
    }

    public static Vector2[] BuildInnerWaterRipples(TerrainField terrain)
    {
        if (terrain == null || terrain.IsFlat) return Array.Empty<Vector2>();
        return ExtractWaterIsoline(terrain.WaterDepthGrid, terrain.Width, terrain.Height,
            terrain.CellSize, terrain.Origin, Vector2.Zero, InnerRippleDepth);
    }

    public static ImageTexture BuildHypsometricTexture(TerrainField terrain)
    {
        if (terrain == null) return null;
        var wr = terrain.GetWorldRect();
        int texW = Math.Clamp((int)MathF.Round(wr.Size.X * 2.5f), 64, 512);
        int texH = Math.Clamp((int)MathF.Round(wr.Size.Y * 2.5f), 64, 384);
        byte[] csBytes = TerrainBakerCs.BakeSmoothTerrainRgba(
            terrain.HeightGrid, terrain.WaterDepthGrid, terrain.Width, terrain.Height,
            terrain.CellSize, texW, texH, Array.Empty<float>(), 1024.0f);
        var img = Image.CreateFromData(texW, texH, false, Image.Format.Rgba8, csBytes);
        img.GenerateMipmaps();
        return ImageTexture.CreateFromImage(img);
    }

    private static (Vector2[] Minor, Vector2[] Major) ExtractContoursFromGrid(
        float[] grid, float[] waterGrid, int w, int hh, float cs, Vector2 origin, Vector2 offsetPx)
    {
        var minorPts = new List<Vector2>();
        var majorPts = new List<Vector2>();

        float maxH = 0.0f;
        for (int i = 0; i < grid.Length; i++) if (grid[i] > maxH) maxH = grid[i];
        if (maxH < MinorIntervalM) return (Array.Empty<Vector2>(), Array.Empty<Vector2>());

        float ox = origin.X, oy = origin.Y;
        const float pxm = RenderConstants.PixelsPerMeter;
        float level = MinorIntervalM;

        while (level <= maxH)
        {
            bool isMajor = ((int)MathF.Round(level) % (int)MajorIntervalM) == 0;
            var outArr = isMajor ? majorPts : minorPts;

            for (int gy = 0; gy < hh - 1; gy++)
            {
                int row0 = gy * w, row1 = (gy + 1) * w;
                float y0 = oy + gy * cs, y1 = y0 + cs;

                for (int gx = 0; gx < w - 1; gx++)
                {
                    if (waterGrid[row0 + gx] > TerrainField.DeepWaterDepth
                        && waterGrid[row0 + gx + 1] > TerrainField.DeepWaterDepth
                        && waterGrid[row1 + gx] > TerrainField.DeepWaterDepth
                        && waterGrid[row1 + gx + 1] > TerrainField.DeepWaterDepth)
                        continue;

                    float v0 = grid[row0 + gx], v1 = grid[row0 + gx + 1];
                    float v2 = grid[row1 + gx + 1], v3 = grid[row1 + gx];

                    int mask = (v0 >= level ? 1 : 0) | (v1 >= level ? 2 : 0) | (v2 >= level ? 4 : 0) | (v3 >= level ? 8 : 0);
                    if (mask == 0 || mask == 15) continue;

                    float x0 = ox + gx * cs, x1 = x0 + cs;
                    var e0 = new Vector2(x0 + Interp(v0, v1, level) * cs, y0) * pxm - offsetPx;
                    var e1 = new Vector2(x1, y0 + Interp(v1, v2, level) * cs) * pxm - offsetPx;
                    var e2 = new Vector2(x1 - Interp(v2, v3, level) * cs, y1) * pxm - offsetPx;
                    var e3 = new Vector2(x0, y1 - Interp(v3, v0, level) * cs) * pxm - offsetPx;

                    EmitMarchingSquares(outArr, mask, v0, v1, v2, v3, level, e0, e1, e2, e3, true);
                }
            }
            level += MinorIntervalM;
        }
        return (SmoothSegmentsChaikin(minorPts, 2), SmoothSegmentsChaikin(majorPts, 2));
    }

    private static Vector2[] ExtractWaterIsoline(
        float[] wgrid, int w, int hh, float cs, Vector2 origin, Vector2 offsetPx, float level)
    {
        var pts = new List<Vector2>();
        float ox = origin.X, oy = origin.Y;
        const float pxm = RenderConstants.PixelsPerMeter;

        for (int gy = 0; gy < hh - 1; gy++)
        {
            int row0 = gy * w, row1 = (gy + 1) * w;
            float y0 = oy + gy * cs, y1 = y0 + cs;
            for (int gx = 0; gx < w - 1; gx++)
            {
                float v0 = wgrid[row0 + gx], v1 = wgrid[row0 + gx + 1];
                float v2 = wgrid[row1 + gx + 1], v3 = wgrid[row1 + gx];
                int mask = (v0 >= level ? 1 : 0) | (v1 >= level ? 2 : 0) | (v2 >= level ? 4 : 0) | (v3 >= level ? 8 : 0);
                if (mask == 0 || mask == 15) continue;

                float x0 = ox + gx * cs, x1 = x0 + cs;
                var e0 = new Vector2(x0 + Interp(v0, v1, level) * cs, y0) * pxm - offsetPx;
                var e1 = new Vector2(x1, y0 + Interp(v1, v2, level) * cs) * pxm - offsetPx;
                var e2 = new Vector2(x1 - Interp(v2, v3, level) * cs, y1) * pxm - offsetPx;
                var e3 = new Vector2(x0, y1 - Interp(v3, v0, level) * cs) * pxm - offsetPx;

                EmitMarchingSquares(pts, mask, v0, v1, v2, v3, level, e0, e1, e2, e3, false);
            }
        }
        return SmoothSegmentsChaikin(pts, 2);
    }

    private static void EmitMarchingSquares(List<Vector2> outArr, int mask,
        float v0, float v1, float v2, float v3, float level,
        Vector2 e0, Vector2 e1, Vector2 e2, Vector2 e3, bool saddleCheck)
    {
        switch (mask)
        {
            case 1: case 14: outArr.Add(e3); outArr.Add(e0); break;
            case 2: case 13: outArr.Add(e0); outArr.Add(e1); break;
            case 3: case 12: outArr.Add(e3); outArr.Add(e1); break;
            case 4: case 11: outArr.Add(e1); outArr.Add(e2); break;
            case 6: case 9: outArr.Add(e0); outArr.Add(e2); break;
            case 7: case 8: outArr.Add(e2); outArr.Add(e3); break;
            case 5:
                if (saddleCheck && 0.25f * (v0 + v1 + v2 + v3) >= level)
                { outArr.Add(e3); outArr.Add(e2); outArr.Add(e0); outArr.Add(e1); }
                else
                { outArr.Add(e3); outArr.Add(e0); outArr.Add(e1); outArr.Add(e2); }
                break;
            case 10:
                if (saddleCheck && 0.25f * (v0 + v1 + v2 + v3) >= level)
                { outArr.Add(e3); outArr.Add(e0); outArr.Add(e1); outArr.Add(e2); }
                else
                { outArr.Add(e0); outArr.Add(e1); outArr.Add(e2); outArr.Add(e3); }
                break;
        }
    }

    private static Vector2[] SmoothSegmentsChaikin(List<Vector2> segs, int iterations = 2)
    {
        int segCount = segs.Count >> 1;
        if (segCount <= 1) return segs.ToArray();

        var adj = new Dictionary<Vector2I, List<int>>(segCount);
        for (int sIdx = 0; sIdx < segCount; sIdx++)
        {
            var a = segs[sIdx * 2];
            var b = segs[sIdx * 2 + 1];
            var ka = new Vector2I((int)MathF.Round(a.X * 4.0f), (int)MathF.Round(a.Y * 4.0f));
            var kb = new Vector2I((int)MathF.Round(b.X * 4.0f), (int)MathF.Round(b.Y * 4.0f));
            if (ka == kb) continue;
            if (!adj.TryGetValue(ka, out var la)) adj[ka] = la = new List<int>(2);
            la.Add(sIdx);
            if (!adj.TryGetValue(kb, out var lb)) adj[kb] = lb = new List<int>(2);
            lb.Add(sIdx);
        }

        var used = new byte[segCount];
        var outPts = new List<Vector2>(segs.Count * 2);

        for (int startS = 0; startS < segCount; startS++)
        {
            if (used[startS] != 0) continue;
            used[startS] = 1;
            var pA = segs[startS * 2];
            var pB = segs[startS * 2 + 1];
            var chain = new List<Vector2> { pA, pB };

            var curPt = pB;
            while (true)
            {
                var k = new Vector2I((int)MathF.Round(curPt.X * 4.0f), (int)MathF.Round(curPt.Y * 4.0f));
                if (!adj.TryGetValue(k, out var inc)) break;
                int nextS = -1;
                foreach (int cand in inc) if (used[cand] == 0) { nextS = cand; break; }
                if (nextS == -1) break;
                used[nextS] = 1;
                var na = segs[nextS * 2]; var nb = segs[nextS * 2 + 1];
                var ka2 = new Vector2I((int)MathF.Round(na.X * 4.0f), (int)MathF.Round(na.Y * 4.0f));
                curPt = ka2 == k ? nb : na;
                chain.Add(curPt);
            }

            var headPt = pA;
            var revPrefix = new List<Vector2>();
            while (true)
            {
                var k = new Vector2I((int)MathF.Round(headPt.X * 4.0f), (int)MathF.Round(headPt.Y * 4.0f));
                if (!adj.TryGetValue(k, out var inc)) break;
                int prevS = -1;
                foreach (int cand in inc) if (used[cand] == 0) { prevS = cand; break; }
                if (prevS == -1) break;
                used[prevS] = 1;
                var na = segs[prevS * 2]; var nb = segs[prevS * 2 + 1];
                var ka2 = new Vector2I((int)MathF.Round(na.X * 4.0f), (int)MathF.Round(na.Y * 4.0f));
                headPt = ka2 == k ? nb : na;
                revPrefix.Add(headPt);
            }

            if (revPrefix.Count > 0)
            {
                revPrefix.Reverse();
                revPrefix.AddRange(chain);
                chain = revPrefix;
            }

            bool isClosed = chain.Count >= 4 && chain[0].DistanceSquaredTo(chain[^1]) < 0.25f;
            if (isClosed) chain.RemoveAt(chain.Count - 1);

            for (int it = 0; it < iterations; it++)
            {
                int n = chain.Count;
                if (n < 3) break;
                var nxt = new List<Vector2>(n * 2);
                if (isClosed)
                {
                    for (int i = 0; i < n; i++)
                    {
                        var p0 = chain[i]; var p1 = chain[(i + 1) % n];
                        nxt.Add(p0 * 0.75f + p1 * 0.25f);
                        nxt.Add(p0 * 0.25f + p1 * 0.75f);
                    }
                }
                else
                {
                    nxt.Add(chain[0]);
                    for (int i = 0; i < n - 1; i++)
                    {
                        var p0 = chain[i]; var p1 = chain[i + 1];
                        if (i > 0) nxt.Add(p0 * 0.75f + p1 * 0.25f);
                        if (i < n - 2) nxt.Add(p0 * 0.25f + p1 * 0.75f);
                    }
                    nxt.Add(chain[n - 1]);
                }
                chain = nxt;
            }

            int cn = chain.Count;
            if (isClosed)
            {
                for (int i = 0; i < cn; i++) { outPts.Add(chain[i]); outPts.Add(chain[(i + 1) % cn]); }
            }
            else
            {
                for (int i = 0; i < cn - 1; i++) { outPts.Add(chain[i]); outPts.Add(chain[i + 1]); }
            }
        }
        return outPts.ToArray();
    }

    private static float Interp(float va, float vb, float level)
    {
        float denom = vb - va;
        if (MathF.Abs(denom) < 0.00001f) return 0.5f;
        return Math.Clamp((level - va) / denom, 0.0f, 1.0f);
    }
}
