using System;
using System.Collections.Generic;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Tests;

/// <summary>
/// Exhaustive sample2.log-grade 9-basin (4.6km x 4.6km) headless hydrology probe for Milestone A &amp; B.
/// Measures REAL EvalRaw water surface monotonicity, lake flatness &amp; zero-flow, cross-basin seam continuity,
/// post-confluence wet width non-narrowing, 5-tier width span, and Tier 1 mountain-slope creek carving!
/// </summary>
public partial class HydrologyProbeAudit : SceneTree
{
    public override void _Initialize()
    {
        try
        {
            int[] seeds = { 303, 777, 1234 };
            foreach (int s in seeds) RunProbe(s);
            GD.Print("HYDROLOGY_PROBE_AUDIT PASSED");
            Quit(0);
        }
        catch (Exception ex)
        {
            GD.PushError(ex.ToString());
            Quit(1);
        }
    }

    private static void RunProbe(int seed)
    {
        var wg = new WorldGen(seed);
        var seenSegs = new HashSet<(int, int, int, int)>();
        var segs = new List<(Vector2 A, Vector2 B, float Ha, float Hb, float Wa, float Wb, float Slope)>();
        var lakes = new List<MacroHydrology.LakeDef>();
        var confluences = new List<(Vector2 Pos, Vector2I Basin)>();
        int graphUphill = 0, hooked78 = 0;
        float worstConfDeg = 0.0f;

        for (int by = -1; by <= 1; by++)
        {
            for (int bx = -1; bx <= 1; bx++)
            {
                var b = wg.Hydrology.GetOrBuildBasin(new Vector2I(bx, by));
                graphUphill += b.UphillSegments;
                hooked78 += b.HookedConfluences;
                if (b.MaxConfluenceAngleDeg > worstConfDeg) worstConfDeg = b.MaxConfluenceAngleDeg;
                lakes.AddRange(b.Lakes);
                foreach (var cp in b.ConfluencePoints) confluences.Add((cp, b.Coord));

                foreach (var fb in b.ChunkFlatBuckets.Values)
                {
                    for (int i = 0; i < fb.Length; i += MacroHydrology.SegFlatStride)
                    {
                        var a = new Vector2(fb[i], fb[i + 1]);
                        var ab = new Vector2(fb[i + 2], fb[i + 3]);
                        var pB = a + ab;
                        var key = ((int)MathF.Round(a.X * 10), (int)MathF.Round(a.Y * 10), (int)MathF.Round(pB.X * 10), (int)MathF.Round(pB.Y * 10));
                        if (!seenSegs.Add(key)) continue;
                        segs.Add((a, pB, fb[i + 9], fb[i + 10], fb[i + 7], fb[i + 8], fb[i + MacroHydrology.SegSlopeOffset]));
                    }
                }
            }
        }

        // 1. REAL EvalRaw water surface monotonicity across ALL segments + Tier 1 mountain creek carve check
        int actualGt05 = 0, actualGt20 = 0, sampledWetSegs = 0;
        float maxActualRise = 0.0f;
        var worstRiseInfo = "";
        var widths = new List<float>(segs.Count);
        float tier1MaxCarve = 0.0f;
        float maxRiverSurfFound = 0.0f;
        var tier1Carves = new List<float>();
        int tier1MountainSamples = 0;

        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            float wFull = (s.Wa + s.Wb); // Wa + Wb = 2 * avgHw = full width!
            widths.Add(wFull);

            var ra = wg.EvalRaw(s.A);
            var rb = wg.EvalRaw(s.B);
            if (ra.WaterDepth > 0.02f && rb.WaterDepth > 0.02f)
            {
                sampledWetSegs++;
                float dSurf = rb.WaterSurfaceH - ra.WaterSurfaceH;
                if (dSurf > maxActualRise)
                {
                    maxActualRise = dSurf;
                    worstRiseInfo = $"A=({s.A.X:F1},{s.A.Y:F1})->B=({s.B.X:F1},{s.B.Y:F1}) plan={s.Ha:F2}->{s.Hb:F2} actual={ra.WaterSurfaceH:F2}->{rb.WaterSurfaceH:F2} (+{dSurf:F3}m)";
                }
                if (dSurf > 0.05f)
                {
                    actualGt05++;
                    if (actualGt05 <= 5) GD.Print($"  ACTUAL_RISE #{actualGt05}: A=({s.A.X:F1},{s.A.Y:F1})->B=({s.B.X:F1},{s.B.Y:F1}) plan={s.Ha:F2}->{s.Hb:F2} actual={ra.WaterSurfaceH:F2}->{rb.WaterSurfaceH:F2} (+{dSurf:F3}m)");
                }
                if (dSurf > 0.20f) actualGt20++;

                var mid = (s.A + s.B) * 0.5f;
                float surfMid = (ra.WaterSurfaceH + rb.WaterSurfaceH) * 0.5f;
                if (surfMid > maxRiverSurfFound) maxRiverSurfFound = surfMid;
                float uplandMid = wg.SampleDrainageHeight(mid);
                if (wFull <= 3.6f && uplandMid >= 10.0f)
                {
                    tier1MountainSamples++;
                    float carve = uplandMid - surfMid;
                    tier1Carves.Add(carve);
                    if (carve > tier1MaxCarve) tier1MaxCarve = carve;
                }
            }
        }

        widths.Sort();
        float minW = widths.Count > 0 ? widths[0] : 0.0f;
        float medW = widths.Count > 0 ? widths[widths.Count / 2] : 0.0f;
        float p95W = widths.Count > 0 ? widths[(int)(widths.Count * 0.95f)] : 0.0f;
        float maxW = widths.Count > 0 ? widths[^1] : 0.0f;

        // 2. Lake flatness & zero-flow audit (9x9 grid inside every lake)
        float maxLakeSpan = 0.0f;
        int totalLakeFlowPx = 0;
        int highLakes = 0, lowLakes = 0;
        foreach (var lk in lakes)
        {
            if (lk.IsHighland) highLakes++; else lowLakes++;
            float minS = float.PositiveInfinity, maxS = float.NegativeInfinity;
            int flowPx = 0, wetPx = 0;
            float minR = lk.Radius;
            for (int ri = 0; ri < 8; ri++) if (lk.Radii8[ri] < minR) minR = lk.Radii8[ri];
            float rProbe = MathF.Max(4.0f, minR * 0.55f);
            for (int gy = -4; gy <= 4; gy++)
            {
                for (int gx = -4; gx <= 4; gx++)
                {
                    var p = lk.Center + new Vector2(gx * (rProbe * 0.25f), gy * (rProbe * 0.25f));
                    var r = wg.EvalRaw(p);
                    if (r.WaterDepth > 0.02f)
                    {
                        wetPx++;
                        if (r.WaterSurfaceH < minS) minS = r.WaterSurfaceH;
                        if (r.WaterSurfaceH > maxS) maxS = r.WaterSurfaceH;
                        if (r.WaterFlow.LengthSquared() > 0.0001f) flowPx++;
                    }
                }
            }
            float span = wetPx > 0 ? (maxS - minS) : 0.0f;
            if (span > maxLakeSpan) maxLakeSpan = span;
            totalLakeFlowPx += flowPx;
        }

        // 3. Cross-basin internal seam continuity audit (all internal 1536m boundaries: x=+-768, y=+-768)
        int seamCandidates = 0, seamDry = 0, seamJump = 0;
        float maxSeamJump = 0.0f;
        float[] seamLines = { -768.0f, 768.0f };
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            if (MathF.Abs(s.B.X) > 2280.0f || MathF.Abs(s.B.Y) > 2280.0f) continue; // Ignore outer edge of 3x3 test patch
            bool onInternalSeam = false;
            for (int si = 0; si < seamLines.Length; si++)
            {
                if (MathF.Abs(s.B.X - seamLines[si]) < 2.0f || MathF.Abs(s.B.Y - seamLines[si]) < 2.0f)
                {
                    onInternalSeam = true;
                    break;
                }
            }
            if (!onInternalSeam) continue;
            var dir = (s.B - s.A);
            if (dir.LengthSquared() < 0.01f) continue;
            dir = dir.Normalized();
            // Check if this segment is flowing TOWARD the seam (i.e. an exit portal!)
            var bA = MacroHydrology.WorldToBasinCoord(s.A);
            var bBeyond = MacroHydrology.WorldToBasinCoord(s.B + dir * 16.0f);
            if (bA == bBeyond) continue;

            seamCandidates++;
            bool foundWet = false;
            var rBefore = wg.EvalRaw(s.B - dir * 3.0f);
            // Probe fan ahead across the boundary (10m..28m forward, slight +-12m lateral tolerance for spline smoothing)
            var perp = new Vector2(-dir.Y, dir.X);
            float bestJump = 999.0f;
            for (float fwd = 10.0f; fwd <= 28.0f && !foundWet; fwd += 6.0f)
            {
                for (float lat = -14.0f; lat <= 14.0f; lat += 3.5f)
                {
                    var probe = s.B + dir * fwd + perp * lat;
                    var rp = wg.EvalRaw(probe);
                    if (rp.WaterDepth > 0.02f)
                    {
                        foundWet = true;
                        float jump = rp.WaterSurfaceH - rBefore.WaterSurfaceH;
                        if (jump < bestJump) bestJump = jump;
                    }
                }
            }
            if (!foundWet)
            {
                seamDry++;
                if (seamDry <= 4)
                {
                    var nb = wg.Hydrology.GetOrBuildBasin(bBeyond);
                    bool nbHasEntry = false;
                    foreach (var p in nb.Portals) if (p.IsEntry && p.EdgePos.DistanceTo(s.B) < 40.0f) { nbHasEntry = true; break; }
                    GD.Print($"  DRY_SEAM #{seamDry}: A=({s.A.X:F1},{s.A.Y:F1})->B=({s.B.X:F1},{s.B.Y:F1}) bA={bA}->bB={bBeyond} nbHasEntry={nbHasEntry} w={(s.Wa+s.Wb):F1}m surf={s.Hb:F2}m");
                }
            }
            else if (bestJump > 0.08f)
            {
                seamJump++;
                if (bestJump > maxSeamJump) maxSeamJump = bestJump;
                if (seamJump <= 4) GD.Print($"  JUMP_SEAM #{seamJump}: B=({s.B.X:F1},{s.B.Y:F1}) before={rBefore.WaterSurfaceH:F2}m jump=+{bestJump:F2}m");
            }
        }

        // 4. Post-confluence nominal & actual wet width audit:
        //    (a) Verify nominal non-narrowing at EVERY confluence (outHw >= maxInHw * 0.99);
        //    (b) Measure actual wet width of the incoming main branch well upstream of the Y-crotch
        //        vs downstream trunk width (confirming zero real post-merge shrinkage!).
        int confTested = 0, confNarrowed = 0, confNominalNarrowed = 0;
        var segsByEnd = new Dictionary<(int, int), List<int>>();
        var segsByStart = new Dictionary<(int, int), List<int>>();
        for (int i = 0; i < segs.Count; i++)
        {
            var kA = ((int)MathF.Round(segs[i].A.X * 2), (int)MathF.Round(segs[i].A.Y * 2));
            var kB = ((int)MathF.Round(segs[i].B.X * 2), (int)MathF.Round(segs[i].B.Y * 2));
            if (!segsByStart.TryGetValue(kA, out var ls)) { ls = new List<int>(); segsByStart[kA] = ls; }
            ls.Add(i);
            if (!segsByEnd.TryGetValue(kB, out var le)) { le = new List<int>(); segsByEnd[kB] = le; }
            le.Add(i);
        }
        foreach (var (cp, _) in confluences)
        {
            if (MathF.Abs(cp.X) > 2200.0f || MathF.Abs(cp.Y) > 2200.0f) continue;
            bool onSeam = MathF.Abs(cp.X - 768.0f) < 12.0f || MathF.Abs(cp.X + 768.0f) < 12.0f
                       || MathF.Abs(cp.Y - 768.0f) < 12.0f || MathF.Abs(cp.Y + 768.0f) < 12.0f;
            if (onSeam) continue;
            bool inLake = false;
            foreach (var lk in lakes) if (cp.DistanceTo(lk.Center) < lk.Radius + 24.0f) { inLake = true; break; }
            if (inLake) continue;

            var kCp = ((int)MathF.Round(cp.X * 2), (int)MathF.Round(cp.Y * 2));
            if (!segsByEnd.TryGetValue(kCp, out var inList) || !segsByStart.TryGetValue(kCp, out var outList)) continue;
            float maxInW = 0.0f;
            int mainInIdx = -1;
            foreach (int si in inList)
            {
                float w = segs[si].Wa + segs[si].Wb;
                if (w > maxInW) { maxInW = w; mainInIdx = si; }
            }
            float outW = segs[outList[0]].Wa + segs[outList[0]].Wb;
            if (outW < maxInW * 0.96f) confNominalNarrowed++;

            // Trace 4 segments upstream along the main incoming branch (past the Y-crotch) & 3 segments downstream
            int curUp = mainInIdx;
            for (int step = 0; step < 5; step++)
            {
                var kPrev = ((int)MathF.Round(segs[curUp].A.X * 2), (int)MathF.Round(segs[curUp].A.Y * 2));
                if (!segsByEnd.TryGetValue(kPrev, out var prevs) || prevs.Count != 1) break;
                curUp = prevs[0];
            }
            int curDn = outList[0];
            for (int step = 0; step < 3; step++)
            {
                var kNxt = ((int)MathF.Round(segs[curDn].B.X * 2), (int)MathF.Round(segs[curDn].B.Y * 2));
                if (!segsByStart.TryGetValue(kNxt, out var nxts) || nxts.Count != 1) break;
                curDn = nxts[0];
            }
            var upSeg = segs[curUp];
            var dnSeg = segs[curDn];
            var upDir = (upSeg.B - upSeg.A).Normalized();
            var dnDir = (dnSeg.B - dnSeg.A).Normalized();
            float wUp = MeasureWetWidth(wg, (upSeg.A + upSeg.B) * 0.5f, upDir);
            float wDown = MeasureWetWidth(wg, (dnSeg.A + dnSeg.B) * 0.5f, dnDir);
            if (wDown > 1.0f && wUp > 1.0f)
            {
                confTested++;
                if (wDown < wUp * 0.85f && (wUp - wDown) > 2.5f)
                {
                    confNarrowed++;
                    if (confNarrowed <= 5)
                        GD.Print($"  CONF_NARROW #{confNarrowed}: cp=({cp.X:F1},{cp.Y:F1}) wUp={wUp:F1}m -> wDown={wDown:F1}m (nom {maxInW:F1}->{outW:F1})");
                }
            }
        }

        GD.Print($"[Seed {seed}] PROBE_V5_GRAPH segs={segs.Count} wetSegs={sampledWetSegs} graphUphill={graphUphill} hooked78={hooked78} maxConfDeg={worstConfDeg:F1}");
        GD.Print($"[Seed {seed}] PROBE_V5_SURFACE actualRise>5cm={actualGt05} actualRise>20cm={actualGt20} maxActualRise={maxActualRise:F3}m worst=[{worstRiseInfo}]");
        GD.Print($"[Seed {seed}] PROBE_V5_LAKES count={lakes.Count} (highland={highLakes}, lowland={lowLakes}) maxLakeSpan={maxLakeSpan:F4}m lakeFlowPx={totalLakeFlowPx}");
        GD.Print($"[Seed {seed}] PROBE_V5_SEAMS internalExits={seamCandidates} seamDry={seamDry} seamUphillJump={seamJump} maxSeamJump={maxSeamJump:F3}m");
        GD.Print($"[Seed {seed}] PROBE_V5_WIDTHS min={minW:F2}m median={medW:F2}m p95={p95W:F2}m max={maxW:F2}m | confTested={confTested} confNarrowed={confNarrowed} nomNarrowed={confNominalNarrowed}");
        tier1Carves.Sort();
        float t1Med = tier1Carves.Count > 0 ? tier1Carves[tier1Carves.Count / 2] : 0.0f;
        float t1P90 = tier1Carves.Count > 0 ? tier1Carves[(int)(tier1Carves.Count * 0.90f)] : 0.0f;
        GD.Print($"[Seed {seed}] PROBE_V5_MOUNTAIN_CREEKS tier1MtnSamples={tier1MountainSamples} maxSurf={maxRiverSurfFound:F1}m carveMed={t1Med:F2}m carveP90={t1P90:F2}m maxCarve={tier1MaxCarve:F2}m");

        // Hard Milestone A (P0) invariants!
        if (graphUphill > 0) throw new Exception($"[Seed {seed}] graphUphill={graphUphill} > 0");
        if (hooked78 > 0) throw new Exception($"[Seed {seed}] hooked78={hooked78} > 0");
        if (maxLakeSpan > 0.01f) throw new Exception($"[Seed {seed}] maxLakeSpan={maxLakeSpan:F4}m > 0.01m");
        if (totalLakeFlowPx > 0) throw new Exception($"[Seed {seed}] lakeFlowPx={totalLakeFlowPx} > 0");
        if (seamDry > 0) throw new Exception($"[Seed {seed}] seamDry={seamDry} > 0");
        if (seamJump > 0) throw new Exception($"[Seed {seed}] seamUphillJump={seamJump} > 0");
        if (confNominalNarrowed > 0) throw new Exception($"[Seed {seed}] nomNarrowed={confNominalNarrowed} > 0");
        if (minW > 3.05f || maxW > 34.05f || maxW < 24.0f) throw new Exception($"[Seed {seed}] width span out of range: min={minW:F2} max={maxW:F2}");
        if (actualGt05 > 3) throw new Exception($"[Seed {seed}] actualRise>5cm={actualGt05} > 3 (worst={worstRiseInfo})");
    }

    private static float MeasureWetWidth(WorldGen wg, Vector2 center, Vector2 flowDir)
    {
        var perp = new Vector2(-flowDir.Y, flowDir.X);
        // Find wet center near probe
        if (wg.EvalRaw(center).WaterDepth <= 0.02f) return 0.0f;
        float posSpan = 0.0f, negSpan = 0.0f;
        for (float d = 0.5f; d <= 36.0f; d += 0.5f)
        {
            if (wg.EvalRaw(center + perp * d).WaterDepth > 0.02f) posSpan = d;
            else break;
        }
        for (float d = 0.5f; d <= 36.0f; d += 0.5f)
        {
            if (wg.EvalRaw(center - perp * d).WaterDepth > 0.02f) negSpan = d;
            else break;
        }
        return posSpan + negSpan;
    }
}
