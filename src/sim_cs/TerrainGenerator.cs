using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Deterministic tactical terrain generator for fixed-grid &amp; sandbox maps.
/// Ported from src/sim/terrain_generator.gd.
/// </summary>
public static class TerrainGenerator
{
    private readonly record struct HillDef(Vector2 Pos, float Amp, float Sx, float Sy, float Rot);

    public static TerrainField GenerateRiverValleyMap(int seedValue = 101)
    {
        var rng = new RandomNumberGenerator { Seed = (ulong)seedValue };
        var terrain = new TerrainField { IsFlat = false };

        float phase1 = rng.RandfRange(-0.6f, 0.6f);
        float phase2 = rng.RandfRange(-0.5f, 0.5f);
        float amp1 = rng.RandfRange(5.5f, 8.0f);
        float amp2 = rng.RandfRange(2.0f, 3.8f);
        float baseHalfW = rng.RandfRange(5.0f, 5.8f);

        var centerline = new List<Vector2>();
        var halfWidths = new List<float>();
        for (float sy = -58.0f; sy <= 58.1f; sy += 2.0f)
        {
            float rx = MathF.Sin(sy * 0.055f + phase1) * amp1 + MathF.Cos(sy * 0.025f + phase2) * amp2;
            float hw = baseHalfW + MathF.Sin(sy * 0.08f + phase2) * 0.65f;
            centerline.Add(new Vector2(rx, sy));
            halfWidths.Add(hw);
        }
        terrain.RiverCenterline = centerline.ToArray();
        terrain.RiverHalfWidths = halfWidths.ToArray();

        float fordNorthY = -18.0f + rng.RandfRange(-2.5f, 2.5f);
        float fordSouthY = 18.0f + rng.RandfRange(-2.5f, 2.5f);
        foreach (float fy in new[] { fordNorthY, fordSouthY })
        {
            var info = SampleRiverAtY(terrain.RiverCenterline, terrain.RiverHalfWidths, fy);
            terrain.Fords.Add(new TerrainField.FordDef
            {
                Center = info.Point,
                HalfLength = 8.5f,
                HalfWidth = info.HalfWidth,
                Tangent = info.Tangent,
                Normal = new Vector2(-info.Tangent.Y, info.Tangent.X),
            });
        }

        HillDef[] hills =
        {
            new(new Vector2(-38.0f + rng.RandfRange(-2.0f, 2.0f), -34.0f + rng.RandfRange(-2.0f, 2.0f)), 13.0f + rng.RandfRange(-0.8f, 1.2f), 14.5f, 12.0f, 0.20f),
            new(new Vector2(-52.0f + rng.RandfRange(-1.5f, 1.5f), 37.0f + rng.RandfRange(-1.5f, 1.5f)), 18.0f + rng.RandfRange(-0.5f, 1.0f), 7.2f, 11.0f, -0.30f),
            new(new Vector2(51.0f + rng.RandfRange(-1.5f, 1.5f), -37.0f + rng.RandfRange(-1.5f, 1.5f)), 17.5f + rng.RandfRange(-0.5f, 1.0f), 7.2f, 11.0f, 0.28f),
            new(new Vector2(38.0f + rng.RandfRange(-2.0f, 2.0f), 34.0f + rng.RandfRange(-2.0f, 2.0f)), 13.5f + rng.RandfRange(-0.8f, 1.2f), 14.0f, 12.0f, -0.20f),
            new(new Vector2(-24.0f + rng.RandfRange(-1.5f, 1.5f), 0.5f + rng.RandfRange(-2.0f, 2.0f)), 7.5f, 11.5f, 11.5f, 0.0f),
            new(new Vector2(24.0f + rng.RandfRange(-1.5f, 1.5f), -0.5f + rng.RandfRange(-2.0f, 2.0f)), 8.0f, 11.5f, 11.5f, 0.0f),
        };

        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;
                var rSample = ClosestOnPolyline(terrain.RiverCenterline, terrain.RiverHalfWidths, p);
                float elev = 0.0f;
                foreach (var hill in hills)
                {
                    var d = (p - hill.Pos).Rotated(-hill.Rot);
                    float ux = d.X / hill.Sx, uy = d.Y / hill.Sy;
                    elev += hill.Amp * MathF.Exp(-0.5f * (ux * ux + uy * uy));
                }
                elev *= Mathf.SmoothStep(rSample.HalfWidth * 0.85f, rSample.HalfWidth * 3.2f, rSample.Dist);
                terrain.HeightGrid[idx] = elev;

                float bankOuter = rSample.HalfWidth * 1.22f;
                if (rSample.Dist < bankOuter)
                {
                    float u = Math.Clamp(rSample.Dist / bankOuter, 0.0f, 1.0f);
                    float baseDepth = 1.65f * MathF.Pow(1.0f - u * u, 1.35f);
                    float fordBlend = 0.0f;
                    foreach (var fd in terrain.Fords)
                    {
                        float along = MathF.Abs((p - fd.Center).Dot(fd.Tangent));
                        if (along < fd.HalfLength + 4.0f)
                            fordBlend = MathF.Max(fordBlend, 1.0f - Mathf.SmoothStep(fd.HalfLength - 2.0f, fd.HalfLength + 3.5f, along));
                    }
                    float fordDepth = 0.56f * MathF.Pow(1.0f - u * u, 0.85f);
                    float finalDepth = Mathf.Lerp(baseDepth, MathF.Min(baseDepth, fordDepth), fordBlend);
                    if (finalDepth < 0.01f) finalDepth = 0.0f;
                    terrain.WaterDepthGrid[idx] = finalDepth;
                    if (finalDepth > TerrainField.ShallowWaterMin)
                        terrain.WaterFlowGrid[idx] = rSample.Tangent * (0.70f * Math.Clamp(finalDepth / 0.55f, 0.35f, 1.15f));
                    else
                        terrain.WaterFlowGrid[idx] = Vector2.Zero;
                }
                else
                {
                    terrain.WaterDepthGrid[idx] = 0.0f;
                    terrain.WaterFlowGrid[idx] = Vector2.Zero;
                }
            }
        }
        return terrain;
    }

    public static TerrainField GenerateSiegeValleyMap(int seedValue = 202)
    {
        var rng = new RandomNumberGenerator { Seed = (ulong)seedValue };
        var terrain = new TerrainField { IsFlat = false };

        float phase1 = rng.RandfRange(-0.4f, 0.4f);
        const float baseHalfW = 4.6f;
        var centerline = new List<Vector2>();
        var halfWidths = new List<float>();
        for (float sy = -58.0f; sy <= 58.1f; sy += 2.0f)
        {
            centerline.Add(new Vector2(-5.5f + MathF.Sin(sy * 0.055f + phase1) * 4.0f, sy));
            halfWidths.Add(baseHalfW);
        }
        terrain.RiverCenterline = centerline.ToArray();
        terrain.RiverHalfWidths = halfWidths.ToArray();

        foreach (float fy in new[] { -15.0f, 15.0f })
        {
            var info = SampleRiverAtY(terrain.RiverCenterline, terrain.RiverHalfWidths, fy);
            terrain.Fords.Add(new TerrainField.FordDef
            {
                Center = info.Point,
                HalfLength = 9.0f,
                HalfWidth = info.HalfWidth,
                Tangent = info.Tangent,
                Normal = new Vector2(-info.Tangent.Y, info.Tangent.X),
            });
        }

        HillDef[] hills =
        {
            new(new Vector2(-46.0f, -33.0f), 12.5f, 15.0f, 12.0f, 0.15f),
            new(new Vector2(-48.0f, 34.0f), 13.0f, 15.0f, 12.0f, -0.15f),
            new(new Vector2(-38.0f, 0.0f), 5.5f, 14.0f, 16.0f, 0.0f),
            new(new Vector2(40.0f, -45.0f), 13.5f, 16.0f, 9.5f, 0.0f),
            new(new Vector2(40.0f, 45.0f), 13.5f, 16.0f, 9.5f, 0.0f),
        };

        var fortressCenter = new Vector2(38.0f, 0.0f);
        var plateauHalf = new Vector2(24.0f, 20.0f);
        const float plateauElev = 3.0f;

        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;
                var rSample = ClosestOnPolyline(terrain.RiverCenterline, terrain.RiverHalfWidths, p);
                float elev = 0.0f;
                foreach (var hill in hills)
                {
                    var d = (p - hill.Pos).Rotated(-hill.Rot);
                    float ux = d.X / hill.Sx, uy = d.Y / hill.Sy;
                    elev += hill.Amp * MathF.Exp(-0.5f * (ux * ux + uy * uy));
                }
                elev *= Mathf.SmoothStep(rSample.HalfWidth * 0.85f, rSample.HalfWidth * 2.8f, rSample.Dist);
                var pd = (p - fortressCenter).Abs() - plateauHalf;
                float boxDist = new Vector2(MathF.Max(pd.X, 0.0f), MathF.Max(pd.Y, 0.0f)).Length();
                elev = Mathf.Lerp(elev, plateauElev, 1.0f - Mathf.SmoothStep(0.0f, 10.0f, boxDist));
                terrain.HeightGrid[idx] = elev;

                float bankOuter = rSample.HalfWidth * 1.20f;
                if (rSample.Dist < bankOuter)
                {
                    float u = Math.Clamp(rSample.Dist / bankOuter, 0.0f, 1.0f);
                    float baseDepth = 1.60f * MathF.Pow(1.0f - u * u, 1.30f);
                    float fordBlend = 0.0f;
                    foreach (var fd in terrain.Fords)
                    {
                        float along = MathF.Abs((p - fd.Center).Dot(fd.Tangent));
                        if (along < fd.HalfLength + 3.5f)
                            fordBlend = MathF.Max(fordBlend, 1.0f - Mathf.SmoothStep(fd.HalfLength - 2.0f, fd.HalfLength + 3.0f, along));
                    }
                    float fordDepth = 0.54f * MathF.Pow(1.0f - u * u, 0.85f);
                    float finalDepth = Mathf.Lerp(baseDepth, MathF.Min(baseDepth, fordDepth), fordBlend);
                    if (finalDepth < 0.01f) finalDepth = 0.0f;
                    terrain.WaterDepthGrid[idx] = finalDepth;
                    terrain.WaterFlowGrid[idx] = finalDepth > TerrainField.ShallowWaterMin ? rSample.Tangent * 0.65f : Vector2.Zero;
                }
                else
                {
                    terrain.WaterDepthGrid[idx] = 0.0f;
                    terrain.WaterFlowGrid[idx] = Vector2.Zero;
                }
            }
        }
        return terrain;
    }

    public static TerrainField CreateSlopeTestTerrain(float slopeX)
    {
        var terrain = new TerrainField { IsFlat = false };
        float spanX = (terrain.Width - 1) * terrain.CellSize;
        float baseH = slopeX >= 0.0f ? 0.0f : (-slopeX * spanX);
        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                float wx = terrain.Origin.X + gx * terrain.CellSize;
                int idx = gy * w + gx;
                terrain.HeightGrid[idx] = baseH + slopeX * (wx - terrain.Origin.X);
                terrain.WaterDepthGrid[idx] = 0.0f;
                terrain.WaterFlowGrid[idx] = Vector2.Zero;
            }
        }
        return terrain;
    }

    public static TerrainField CreateRiverTestTerrain(float fordYCenter, float fordHalfLen)
    {
        var terrain = new TerrainField { IsFlat = false };
        const float halfW = 5.0f;
        const float bankOuter = 6.0f;
        var centerline = new List<Vector2>();
        var halfWidths = new List<float>();
        for (float yCur = -56.0f; yCur <= 56.1f; yCur += 2.0f)
        {
            centerline.Add(new Vector2(0.0f, yCur));
            halfWidths.Add(halfW);
        }
        terrain.RiverCenterline = centerline.ToArray();
        terrain.RiverHalfWidths = halfWidths.ToArray();
        terrain.Fords.Add(new TerrainField.FordDef
        {
            Center = new Vector2(0.0f, fordYCenter),
            HalfLength = fordHalfLen,
            HalfWidth = halfW,
            Tangent = Vector2.Down,
            Normal = Vector2.Left,
        });

        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;
                terrain.HeightGrid[idx] = 0.0f;
                float rDist = MathF.Abs(p.X);
                if (rDist < bankOuter)
                {
                    float u = Math.Clamp(rDist / bankOuter, 0.0f, 1.0f);
                    float baseDepth = 1.65f * MathF.Pow(1.0f - u * u, 1.30f);
                    float along = MathF.Abs(p.Y - fordYCenter);
                    float fordBlend = 1.0f - Mathf.SmoothStep(fordHalfLen - 1.5f, fordHalfLen + 2.5f, along);
                    float fordDepth = 0.56f * MathF.Pow(1.0f - u * u, 0.80f);
                    float finalDepth = Mathf.Lerp(baseDepth, MathF.Min(baseDepth, fordDepth), fordBlend);
                    if (finalDepth < 0.01f) finalDepth = 0.0f;
                    terrain.WaterDepthGrid[idx] = finalDepth;
                    terrain.WaterFlowGrid[idx] = finalDepth > TerrainField.ShallowWaterMin ? new Vector2(0.0f, 0.70f) : Vector2.Zero;
                }
                else
                {
                    terrain.WaterDepthGrid[idx] = 0.0f;
                    terrain.WaterFlowGrid[idx] = Vector2.Zero;
                }
            }
        }
        return terrain;
    }

    public static TerrainField GenerateSandboxGauntletMap()
    {
        var terrain = new TerrainField { IsFlat = false };
        var centerline = new List<Vector2>();
        var halfWidths = new List<float>();
        for (float sy = -58.0f; sy <= 58.1f; sy += 2.0f)
        {
            centerline.Add(new Vector2(-2.0f + MathF.Sin(sy * 0.06f) * 3.8f, sy));
            halfWidths.Add(4.8f);
        }
        terrain.RiverCenterline = centerline.ToArray();
        terrain.RiverHalfWidths = halfWidths.ToArray();
        var fNorth = SampleRiverAtY(terrain.RiverCenterline, terrain.RiverHalfWidths, -24.0f);
        var fSouth = SampleRiverAtY(terrain.RiverCenterline, terrain.RiverHalfWidths, 20.0f);
        terrain.Fords.Add(new TerrainField.FordDef { Center = fNorth.Point, HalfLength = 5.5f, HalfWidth = fNorth.HalfWidth, Tangent = fNorth.Tangent, Normal = new Vector2(-fNorth.Tangent.Y, fNorth.Tangent.X) });
        terrain.Fords.Add(new TerrainField.FordDef { Center = fSouth.Point, HalfLength = 7.5f, HalfWidth = fSouth.HalfWidth, Tangent = fSouth.Tangent, Normal = new Vector2(-fSouth.Tangent.Y, fSouth.Tangent.X) });

        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;
                float elev = 3.0f * Mathf.SmoothStep(6.0f, 17.0f, p.X);
                float hC1 = 13.0f * (1.0f - Mathf.SmoothStep(0.0f, 4.0f, SignedBoxDist(p, new Vector2(-39.0f, -24.5f), new Vector2(3.2f, 29.0f))));
                float hC2 = 13.0f * (1.0f - Mathf.SmoothStep(0.0f, 4.0f, SignedBoxDist(p, new Vector2(-22.0f, 24.5f), new Vector2(3.2f, 29.0f))));
                float hC3 = 12.0f * (1.0f - Mathf.SmoothStep(0.0f, 4.2f, SignedBoxDist(p, new Vector2(12.0f, -39.0f), new Vector2(4.5f, 6.0f))));
                elev = MathF.Max(elev, MathF.Max(hC1, MathF.Max(hC2, hC3)));

                var rSample = ClosestOnPolyline(terrain.RiverCenterline, terrain.RiverHalfWidths, p);
                float bankOuter = rSample.HalfWidth + 2.4f;
                float depth = 0.0f;
                var flow = Vector2.Zero;
                if (rSample.Dist < bankOuter)
                {
                    float u = Math.Clamp(rSample.Dist / bankOuter, 0.0f, 1.0f);
                    float baseDepth = 1.75f * MathF.Pow(1.0f - u * u, 1.35f);
                    float fordBlend = 0.0f;
                    foreach (var fd in terrain.Fords)
                    {
                        float along = MathF.Abs((p - fd.Center).Dot(fd.Tangent));
                        fordBlend = MathF.Max(fordBlend, 1.0f - Mathf.SmoothStep(fd.HalfLength - 1.5f, fd.HalfLength + 2.4f, along));
                    }
                    float fordDepth = 0.52f * MathF.Pow(1.0f - u * u, 0.80f);
                    depth = Mathf.Lerp(baseDepth, MathF.Min(baseDepth, fordDepth), fordBlend);
                    if (depth < 0.01f) depth = 0.0f;
                    else if (depth > TerrainField.ShallowWaterMin) flow = rSample.Tangent * 0.70f;
                    elev *= Mathf.SmoothStep(rSample.HalfWidth + 1.0f, rSample.HalfWidth + 5.0f, rSample.Dist);
                }
                terrain.HeightGrid[idx] = elev;
                terrain.WaterDepthGrid[idx] = depth;
                terrain.WaterFlowGrid[idx] = flow;
            }
        }
        return terrain;
    }

    public static TerrainField GenerateSandboxChokepointMazeMap()
    {
        var terrain = new TerrainField { IsFlat = false };
        const float riverX = -12.0f, halfW = 5.0f, bankOuter = halfW + 2.4f;
        var centerline = new List<Vector2>();
        var halfWidths = new List<float>();
        for (float sy = -58.0f; sy <= 58.1f; sy += 2.0f)
        {
            centerline.Add(new Vector2(riverX, sy));
            halfWidths.Add(halfW);
        }
        terrain.RiverCenterline = centerline.ToArray();
        terrain.RiverHalfWidths = halfWidths.ToArray();
        terrain.Fords.Add(new TerrainField.FordDef { Center = new Vector2(riverX, -22.0f), HalfLength = 6.0f, HalfWidth = halfW, Tangent = Vector2.Down, Normal = Vector2.Left });
        terrain.Fords.Add(new TerrainField.FordDef { Center = new Vector2(riverX, 34.0f), HalfLength = 4.8f, HalfWidth = halfW, Tangent = Vector2.Down, Normal = Vector2.Left });

        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;
                float hW1 = 13.5f * (1.0f - Mathf.SmoothStep(0.0f, 3.8f, SignedBoxDist(p, new Vector2(10.0f, -24.0f), new Vector2(3.0f, 29.0f))));
                float hW2 = 13.5f * (1.0f - Mathf.SmoothStep(0.0f, 3.8f, SignedBoxDist(p, new Vector2(42.0f, 24.0f), new Vector2(3.0f, 29.0f))));
                float hPil = 12.5f * (1.0f - Mathf.SmoothStep(0.0f, 3.5f, SignedBoxDist(p, new Vector2(26.0f, 0.0f), new Vector2(1.8f, 3.5f))));
                float elev = MathF.Max(hW1, MathF.Max(hW2, hPil));

                float rDist = MathF.Abs(p.X - riverX);
                float depth = 0.0f;
                var flow = Vector2.Zero;
                if (rDist < bankOuter)
                {
                    float u = Math.Clamp(rDist / bankOuter, 0.0f, 1.0f);
                    float baseDepth = 1.80f * MathF.Pow(1.0f - u * u, 1.35f);
                    float fordBlend = 0.0f;
                    foreach (var fd in terrain.Fords)
                    {
                        float along = MathF.Abs(p.Y - fd.Center.Y);
                        fordBlend = MathF.Max(fordBlend, 1.0f - Mathf.SmoothStep(fd.HalfLength - 1.5f, fd.HalfLength + 2.4f, along));
                    }
                    float fordDepth = 0.54f * MathF.Pow(1.0f - u * u, 0.80f);
                    depth = Mathf.Lerp(baseDepth, MathF.Min(baseDepth, fordDepth), fordBlend);
                    if (depth < 0.01f) depth = 0.0f;
                    else if (depth > TerrainField.ShallowWaterMin) flow = new Vector2(0.0f, 0.72f);
                }
                terrain.HeightGrid[idx] = elev;
                terrain.WaterDepthGrid[idx] = depth;
                terrain.WaterFlowGrid[idx] = flow;
            }
        }
        return terrain;
    }

    public static TerrainField GenerateSandboxTwinFortMap()
    {
        var terrain = new TerrainField { IsFlat = false };
        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;
                float westPad = 2.5f * (1.0f - Mathf.SmoothStep(20.0f, 28.0f, MathF.Max(MathF.Abs(p.X + 38.0f), MathF.Abs(p.Y))));
                float eastPad = 2.5f * (1.0f - Mathf.SmoothStep(21.0f, 29.0f, MathF.Max(MathF.Abs(p.X - 38.0f), MathF.Abs(p.Y))));
                float northCliff = 12.5f * (1.0f - Mathf.SmoothStep(0.0f, 4.2f, SignedBoxDist(p, new Vector2(0.0f, -42.0f), new Vector2(10.0f, 6.0f))));
                float southCliff = 12.5f * (1.0f - Mathf.SmoothStep(0.0f, 4.2f, SignedBoxDist(p, new Vector2(0.0f, 42.0f), new Vector2(10.0f, 6.0f))));
                terrain.HeightGrid[idx] = MathF.Max(MathF.Max(westPad, eastPad), MathF.Max(northCliff, southCliff));
                terrain.WaterDepthGrid[idx] = 0.0f;
                terrain.WaterFlowGrid[idx] = Vector2.Zero;
            }
        }
        return terrain;
    }

    /// <summary>
    /// Fixed Tactical &amp; Tutorial Map 1: Canyon Ambush (绝谷伏击).
    /// Central east-west gorge flanked by steep cliff walls on both sides, with smooth western ramps
    /// leading onto forested archer plateaus on both north and south canyon rims.
    /// </summary>
    public static TerrainField GenerateCanyonAmbushMap(int seedValue = 404)
    {
        var terrain = new TerrainField { IsFlat = false, HasFixedForest = true };
        int w = terrain.Width, h = terrain.Height;
        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;
                float absY = MathF.Abs(p.Y);

                // Central flat gorge floor: |y| <= 11m
                // Steep cliff wall facing the canyon: |y| in [11, 17] for x in [-20, +26] -> gradient ~ 1.6 (real cliff!)
                // Gentle western access ramp: x in [-46, -20] lets player troops climb onto both canyon rims smoothly!
                float xPlate = Mathf.SmoothStep(-44.0f, -18.0f, p.X) * (1.0f - Mathf.SmoothStep(24.0f, 36.0f, p.X));
                float yWall = Mathf.SmoothStep(10.5f, 16.5f, absY) * (1.0f - Mathf.SmoothStep(40.0f, 50.0f, absY));
                float rimElev = 10.2f * xPlate * yWall;

                // Subtle outer hills framing the east and west exits
                float eastBack = 3.2f * MathF.Exp(-0.5f * MathF.Pow((p.X - 66.0f) / 14.0f, 2.0f) - 0.5f * MathF.Pow((absY - 34.0f) / 14.0f, 2.0f));
                terrain.HeightGrid[idx] = rimElev + eastBack;
                terrain.WaterDepthGrid[idx] = 0.0f;
                terrain.WaterFlowGrid[idx] = Vector2.Zero;

                // Forest cover along both archer cliff rims for realistic ambush concealment
                float forest = 0.0f;
                if (p.X >= -22.0f && p.X <= 22.0f && absY >= 19.0f && absY <= 34.0f)
                {
                    float fx = 1.0f - MathF.Abs(p.X) / 23.0f;
                    float fy = 1.0f - MathF.Abs(absY - 26.5f) / 8.5f;
                    forest = Math.Clamp(0.45f + 0.55f * fx * fy, 0.0f, 0.95f);
                }
                terrain.ForestGrid[idx] = forest;
            }
        }
        return terrain;
    }

    /// <summary>
    /// Fixed Tactical &amp; Tutorial Map 2: Lure Out &amp; Siege (调虎离山).
    /// East fortress on a raised plateau with a west gate, open central taunt road,
    /// and two dense flanking ambush forests where the player's siege force can lie in wait.
    /// </summary>
    public static TerrainField GenerateLureSiegeMap(int seedValue = 505)
    {
        var terrain = new TerrainField { IsFlat = false, HasFixedForest = true };
        var fortCenter = new Vector2(40.0f, 0.0f);
        var fortHalf = new Vector2(21.0f, 18.0f);
        int w = terrain.Width, h = terrain.Height;

        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * w + gx;

                // Raised fortress plateau on the east side
                var pd = (p - fortCenter).Abs() - fortHalf;
                float boxDist = new Vector2(MathF.Max(pd.X, 0.0f), MathF.Max(pd.Y, 0.0f)).Length();
                float fortPad = 3.0f * (1.0f - Mathf.SmoothStep(0.0f, 9.5f, boxDist));

                // Gentle overlook hills on the flanks
                float northHill = 5.5f * MathF.Exp(-0.5f * MathF.Pow((p.X + 8.0f) / 16.0f, 2.0f) - 0.5f * MathF.Pow((p.Y + 42.0f) / 10.0f, 2.0f));
                float southHill = 5.5f * MathF.Exp(-0.5f * MathF.Pow((p.X + 8.0f) / 16.0f, 2.0f) - 0.5f * MathF.Pow((p.Y - 42.0f) / 10.0f, 2.0f));

                terrain.HeightGrid[idx] = MathF.Max(fortPad, northHill + southHill);
                terrain.WaterDepthGrid[idx] = 0.0f;
                terrain.WaterFlowGrid[idx] = Vector2.Zero;

                // Flanking concealing woods north & south of the central approach road (great for hiding main siege force!)
                float dNorthWood = p.DistanceTo(new Vector2(-10.0f, -26.0f));
                float dSouthWood = p.DistanceTo(new Vector2(-10.0f, 26.0f));
                float fN = 1.0f - Mathf.SmoothStep(8.0f, 17.0f, dNorthWood);
                float fS = 1.0f - Mathf.SmoothStep(8.0f, 17.0f, dSouthWood);
                terrain.ForestGrid[idx] = Math.Clamp(MathF.Max(fN, fS) * 0.95f, 0.0f, 0.95f);
            }
        }
        return terrain;
    }

    private static (Vector2 Point, float HalfWidth, Vector2 Tangent) SampleRiverAtY(Vector2[] centerline, float[] halfWidths, float targetY)
    {
        int bestIdx = 0;
        float bestErr = float.PositiveInfinity;
        for (int i = 0; i < centerline.Length; i++)
        {
            float err = MathF.Abs(centerline[i].Y - targetY);
            if (err < bestErr) { bestErr = err; bestIdx = i; }
        }
        int prevIdx = Math.Max(0, bestIdx - 1);
        int nextIdx = Math.Min(centerline.Length - 1, bestIdx + 1);
        var tanV = (centerline[nextIdx] - centerline[prevIdx]).Normalized();
        if (tanV.LengthSquared() < 0.0001f) tanV = Vector2.Down;
        return (centerline[bestIdx], halfWidths[bestIdx], tanV);
    }

    private static (float Dist, float HalfWidth, Vector2 Tangent) ClosestOnPolyline(Vector2[] centerline, float[] halfWidths, Vector2 p)
    {
        float bestDistSq = float.PositiveInfinity;
        float bestHw = 5.0f;
        var bestTan = Vector2.Down;
        for (int i = 0; i < centerline.Length - 1; i++)
        {
            var a = centerline[i];
            var b = centerline[i + 1];
            var ab = b - a;
            float abLenSq = ab.LengthSquared();
            float t = Math.Clamp((p - a).Dot(ab) / MathF.Max(abLenSq, 0.00001f), 0.0f, 1.0f);
            float dSq = p.DistanceSquaredTo(a + ab * t);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestHw = Mathf.Lerp(halfWidths[i], halfWidths[i + 1], t);
                bestTan = abLenSq > 0.00001f ? ab.Normalized() : Vector2.Down;
            }
        }
        return (MathF.Sqrt(bestDistSq), bestHw, bestTan);
    }

    private static float SignedBoxDist(Vector2 p, Vector2 c, Vector2 halfExt)
    {
        float qx = MathF.Max(0.0f, MathF.Abs(p.X - c.X) - halfExt.X);
        float qy = MathF.Max(0.0f, MathF.Abs(p.Y - c.Y) - halfExt.Y);
        return MathF.Sqrt(qx * qx + qy * qy);
    }
}
