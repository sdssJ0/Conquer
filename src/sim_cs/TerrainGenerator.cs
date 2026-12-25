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
        // Central stone arch bridge between north & south shallow fords
        {
            var bInfo = SampleRiverAtY(terrain.RiverCenterline, terrain.RiverHalfWidths, 0.0f);
            terrain.AddBridge(new TerrainField.BridgeDef
            {
                Center = bInfo.Point,
                HalfLength = bInfo.HalfWidth + 5.2f,
                HalfWidth = 4.4f,
                Axis = new Vector2(-bInfo.Tangent.Y, bInfo.Tangent.X),
                Normal = bInfo.Tangent,
                DeckHeight = 0.25f,
                IsStone = true,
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
        // Grand stone arch bridge directly on the central approach highway to the west castle gate!
        {
            var bInfo = SampleRiverAtY(terrain.RiverCenterline, terrain.RiverHalfWidths, 0.0f);
            terrain.AddBridge(new TerrainField.BridgeDef
            {
                Center = bInfo.Point,
                HalfLength = bInfo.HalfWidth + 5.2f,
                HalfWidth = 4.6f,
                Axis = new Vector2(-bInfo.Tangent.Y, bInfo.Tangent.X),
                Normal = bInfo.Tangent,
                DeckHeight = 0.28f,
                IsStone = true,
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

    /// <summary>
    /// Fixed Tactical Showcase Scenario: Mountain Pass Battle (群山关隘会战).
    /// Towering 34-44m adaptive chiseled sandstone mountain walls on north &amp; south flanks,
    /// a deep impassable alpine river with 2 strategic shallow fords, walkable archery overlook ridges,
    /// and a stone valley fortress guarding the eastern pass.
    /// </summary>
    public static TerrainField GenerateMountainPassMap(int seedValue = 606)
    {
        var terrain = new TerrainField(new Vector2(-110.0f, -80.0f), 2.0f, 111, 81)
        {
            IsFlat = false,
            HasFixedForest = true,
        };

        // Deep alpine stream winding N-S across the central valley throat
        var centerline = new List<Vector2>();
        var halfWidths = new List<float>();
        for (float sy = -82.0f; sy <= 82.1f; sy += 2.0f)
        {
            float rx = -14.0f + MathF.Sin(sy * 0.045f + 0.4f) * 6.5f + MathF.Cos(sy * 0.022f) * 3.0f;
            float hw = 5.4f + MathF.Sin(sy * 0.07f) * 0.55f;
            centerline.Add(new Vector2(rx, sy));
            halfWidths.Add(hw);
        }
        terrain.RiverCenterline = centerline.ToArray();
        terrain.RiverHalfWidths = halfWidths.ToArray();

        // Two flanking shallow fords (north & south) + 1 grand central stone arch bridge on the gorge highway!
        foreach (float fy in new[] { -24.0f, 22.0f })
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
        {
            var bInfo = SampleRiverAtY(terrain.RiverCenterline, terrain.RiverHalfWidths, 2.0f);
            terrain.AddBridge(new TerrainField.BridgeDef
            {
                Center = bInfo.Point,
                HalfLength = bInfo.HalfWidth + 5.6f,
                HalfWidth = 4.6f,
                Axis = new Vector2(-bInfo.Tangent.Y, bInfo.Tangent.X),
                Normal = bInfo.Tangent,
                DeckHeight = 2.45f,
                IsStone = true,
            });
        }

        // Underlying smooth mountain massif function (then passed through the EXACT adaptive 20.4m/10.2m chiseled lattice!)
        static float RawPassHeight(Vector2 p)
        {
            // North & south monumental alpine mountain chains framing the central gorge
            float valleyHalfW = 24.0f + 5.0f * MathF.Sin(p.X * 0.032f);
            float absY = MathF.Abs(p.Y - 4.0f * MathF.Sin(p.X * 0.028f));
            float flankRise = Mathf.SmoothStep(valleyHalfW, valleyHalfW + 46.0f, absY);
            float massif = flankRise * (32.0f + 10.5f * MathF.Sin(p.X * 0.042f + (p.Y > 0 ? 1.1f : -0.7f)) * MathF.Cos(p.Y * 0.035f));

            // Dramatic north & south flanking overlook spurs (16-24m) right beside the eastern pass fortress
            float northSpur = 18.5f * MathF.Exp(-0.5f * MathF.Pow((p.X - 20.0f) / 22.0f, 2.0f) - 0.5f * MathF.Pow((p.Y + 40.0f) / 15.0f, 2.0f));
            float southSpur = 19.5f * MathF.Exp(-0.5f * MathF.Pow((p.X - 24.0f) / 24.0f, 2.0f) - 0.5f * MathF.Pow((p.Y - 42.0f) / 15.0f, 2.0f));
            // Western staging ridge behind player camp
            float westShoulder = 14.0f * MathF.Exp(-0.5f * MathF.Pow((p.X + 74.0f) / 20.0f, 2.0f) - 0.5f * MathF.Pow((p.Y - 38.0f) / 16.0f, 2.0f));

            float h = 2.6f + MathF.Max(massif, MathF.Max(northSpur, MathF.Max(southSpur, westShoulder)));

            // Carve gentle walkable flanking ridge ramps so armies can climb onto the ~16m archery shelves
            float nTrailD = MathF.Abs(p.Y + 30.0f + 6.0f * MathF.Sin((p.X + 20.0f) * 0.045f));
            float nTrailMask = (1.0f - Mathf.SmoothStep(5.5f, 13.5f, nTrailD)) * Mathf.SmoothStep(-52.0f, -24.0f, p.X) * (1.0f - Mathf.SmoothStep(24.0f, 48.0f, p.X));
            h = Mathf.Lerp(h, MathF.Min(h, 14.5f), nTrailMask * 0.72f);

            float sTrailD = MathF.Abs(p.Y - 32.0f - 5.0f * MathF.Cos((p.X + 10.0f) * 0.045f));
            float sTrailMask = (1.0f - Mathf.SmoothStep(5.5f, 13.5f, sTrailD)) * Mathf.SmoothStep(-48.0f, -18.0f, p.X) * (1.0f - Mathf.SmoothStep(28.0f, 52.0f, p.X));
            h = Mathf.Lerp(h, MathF.Min(h, 15.5f), sTrailMask * 0.72f);

            return h;
        }

        // Exact same 20.4m/10.2m adaptive chiseled facet lattice as WorldGenCs (seed = 303 matches shader default!)
        const float stepX = 20.4f;
        const float stepZ = 20.4f * 0.8660254037844386f;
        const float jitter = 0.21f;
        const int fSeed = 303;
        static float FHash(int ix, int iz, int salt)
        {
            uint h = (uint)(ix * 374761393) ^ (uint)(iz * 668265263) ^ (uint)(salt * 1442695041);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) * (1.0f / 16777216.0f);
        }
        static Vector2 FLattice(int ix, int iz)
        {
            float shift = (iz & 1) != 0 ? (stepX * 0.5f) : 0.0f;
            float jx = (FHash(ix, iz, fSeed ^ 101) - 0.5f) * (2.0f * jitter * stepX);
            float jz = (FHash(ix, iz, fSeed ^ 211) - 0.5f) * (2.0f * jitter * stepZ);
            return new Vector2(ix * stepX + shift + jx, iz * stepZ + jz);
        }
        static bool TryBary2(Vector2 p, Vector2 a, Vector2 b, Vector2 c, out float u, out float v, out float w)
        {
            Vector2 v0 = b - a, v1 = c - a, v2 = p - a;
            float den = v0.X * v1.Y - v1.X * v0.Y;
            if (MathF.Abs(den) < 1e-6f) { u = v = w = 0; return false; }
            float inv = 1.0f / den;
            v = (v2.X * v1.Y - v1.X * v2.Y) * inv;
            w = (v0.X * v2.Y - v2.X * v0.Y) * inv;
            u = 1.0f - v - w;
            return u >= -1e-4f && v >= -1e-4f && w >= -1e-4f;
        }
        static float EvalAdaptiveFaceH(Vector2 p)
        {
            float smoothH = RawPassHeight(p);
            if (smoothH <= 6.0f) return smoothH;
            float chiselW = Mathf.SmoothStep(6.2f, 11.4f, smoothH);
            int iz0 = (int)MathF.Floor(p.Y / stepZ);
            int ix0 = (int)MathF.Floor(p.X / stepX);
            for (int dz = -1; dz <= 1; dz++)
            {
                int r0 = iz0 + dz, r1 = r0 + 1;
                bool odd = (r0 & 1) != 0;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int c0 = ix0 + dx, c1 = c0 + 1;
                    var a = FLattice(c0, r0); var b = FLattice(c1, r0);
                    var c = FLattice(c0, r1); var e = FLattice(c1, r1);
                    Vector2 tA = a, tB = b, tC = c;
                    float u = 0, v = 0, w = 0;
                    bool hit = false;
                    if (!odd)
                    {
                        if (TryBary2(p, a, b, c, out u, out v, out w)) { tA = a; tB = b; tC = c; hit = true; }
                        else if (TryBary2(p, b, e, c, out u, out v, out w)) { tA = b; tB = e; tC = c; hit = true; }
                    }
                    else
                    {
                        if (TryBary2(p, a, b, e, out u, out v, out w)) { tA = a; tB = b; tC = e; hit = true; }
                        else if (TryBary2(p, a, e, c, out u, out v, out w)) { tA = a; tB = e; tC = c; hit = true; }
                    }
                    if (!hit) continue;
                    float hA = RawPassHeight(tA), hB = RawPassHeight(tB), hC = RawPassHeight(tC);
                    static float MidH(Vector2 p1, float hp1, Vector2 p2, float hp2)
                    {
                        float hLin = 0.5f * (hp1 + hp2);
                        float hDet = RawPassHeight(0.5f * (p1 + p2));
                        float dev = MathF.Abs(hDet - hLin);
                        return dev <= 0.95f ? hLin : Mathf.Lerp(hLin, hDet, Mathf.SmoothStep(0.95f, 2.55f, dev));
                    }
                    float hMab = MidH(tA, hA, tB, hB);
                    float hMbc = MidH(tB, hB, tC, hC);
                    float hMca = MidH(tC, hC, tA, hA);
                    float chH;
                    if (u >= 0.5f) chH = (2 * u - 1) * hA + (2 * v) * hMab + (2 * w) * hMca;
                    else if (v >= 0.5f) chH = (2 * u) * hMab + (2 * v - 1) * hB + (2 * w) * hMbc;
                    else if (w >= 0.5f) chH = (2 * u) * hMca + (2 * v) * hMbc + (2 * w - 1) * hC;
                    else chH = (1 - 2 * w) * hMab + (1 - 2 * u) * hMbc + (1 - 2 * v) * hMca;
                    return Mathf.Lerp(smoothH, chH, chiselW);
                }
            }
            return smoothH;
        }

        var fortCenter = new Vector2(56.0f, 0.0f);
        var fortHalf = new Vector2(22.0f, 18.0f);
        int gw = terrain.Width, gh = terrain.Height;
        for (int gy = 0; gy < gh; gy++)
        {
            for (int gx = 0; gx < gw; gx++)
            {
                var p = terrain.GridToWorld(gx, gy);
                int idx = gy * gw + gx;
                var rSample = ClosestOnPolyline(terrain.RiverCenterline, terrain.RiverHalfWidths, p);

                float elev = EvalAdaptiveFaceH(p);
                // Smooth river valley cut
                float riverClear = Mathf.SmoothStep(rSample.HalfWidth * 1.15f, rSample.HalfWidth * 3.8f, rSample.Dist);
                elev = Mathf.Lerp(2.2f, elev, riverClear);

                // Eastern stone pass fortress plateau (elevation 4.2m)
                float fDist = SignedBoxDist(p, fortCenter, fortHalf);
                float fBlend = 1.0f - Mathf.SmoothStep(0.0f, 12.0f, fDist);
                elev = Mathf.Lerp(elev, 4.2f, fBlend);

                terrain.HeightGrid[idx] = elev;

                // Deep impassable river channel with 2 shallow tactical fords (<= 0.55m)
                float bankOuter = rSample.HalfWidth * 1.20f;
                if (rSample.Dist < bankOuter)
                {
                    float u = Math.Clamp(rSample.Dist / bankOuter, 0.0f, 1.0f);
                    float baseDepth = 1.75f * MathF.Pow(1.0f - u * u, 1.30f);
                    float fordBlend = 0.0f;
                    foreach (var fd in terrain.Fords)
                    {
                        float along = MathF.Abs((p - fd.Center).Dot(fd.Tangent));
                        if (along < fd.HalfLength + 4.0f)
                            fordBlend = MathF.Max(fordBlend, 1.0f - Mathf.SmoothStep(fd.HalfLength - 2.0f, fd.HalfLength + 3.5f, along));
                    }
                    float fordDepth = 0.54f * MathF.Pow(1.0f - u * u, 0.85f);
                    float finalDepth = Mathf.Lerp(baseDepth, MathF.Min(baseDepth, fordDepth), fordBlend);
                    if (finalDepth < 0.01f) finalDepth = 0.0f;
                    terrain.WaterDepthGrid[idx] = finalDepth;
                    terrain.WaterFlowGrid[idx] = finalDepth > TerrainField.ShallowWaterMin
                        ? rSample.Tangent * (0.75f * Math.Clamp(finalDepth / 0.55f, 0.35f, 1.15f))
                        : Vector2.Zero;
                }
                else
                {
                    terrain.WaterDepthGrid[idx] = 0.0f;
                    terrain.WaterFlowGrid[idx] = Vector2.Zero;
                }

                // Pine & ambush woods along the valley shoulders
                float fN = 1.0f - Mathf.SmoothStep(7.0f, 16.0f, p.DistanceTo(new Vector2(-42.0f, -26.0f)));
                float fS = 1.0f - Mathf.SmoothStep(7.0f, 16.0f, p.DistanceTo(new Vector2(6.0f, 25.0f)));
                float fE = 1.0f - Mathf.SmoothStep(6.0f, 14.0f, p.DistanceTo(new Vector2(22.0f, -28.0f)));
                float treeClear = rSample.Dist > rSample.HalfWidth + 3.5f && fDist > 8.0f ? 1.0f : 0.0f;
                terrain.ForestGrid[idx] = Math.Clamp(MathF.Max(fN, MathF.Max(fS, fE)) * 0.92f * treeClear, 0.0f, 0.92f);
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
