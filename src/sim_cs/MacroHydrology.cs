using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Macro Bounded-Basin Hydrology Engine (pure C# simulation, zero Node/render deps).
/// Deterministic 1536m x 1536m bounded hydrological basins, Priority-Flood depression filling,
/// D8 flow accumulation, 3-pass Chaikin + 11m spline resampling + smooth S-meandering,
/// power-law downstream widening, strictly monotone upstream water_surface_h, sparse strategic fords,
/// and O(1) per-TerrainChunk flat stride-19 segment buckets.
/// </summary>
public partial class MacroHydrology : RefCounted
{
    public const float BasinSizeM = 1536.0f;
    public const float CoarseCellM = 64.0f;
    public const int GridN = 25;
    public const int MaxCachedBasins = 16;

    public const float OutletBaseH = 2.0f;
    public const float TributaryAccumThreshold = 18.0f;
    public const float TrunkAccumThreshold = 55.0f;
    public const float ValleyInfluencePadM = 116.0f;
    public const int SegFlatStride = 19;
    public const int SegBiasStart = 17;

    public const float SplineTargetSpacingM = 11.0f;
    public const float FordSpacingM = 280.0f;
    public const float FordMinDistM = 220.0f;
    public const float FordCoreHalfLenM = 7.0f;
    public const float FordRampLenM = 30.0f;
    public const float FordWidenRatio = 0.15f;

    private static readonly int[] D8Dx = { -1, 1, 0, 0, -1, 1, -1, 1 };
    private static readonly int[] D8Dy = { 0, 0, -1, 1, -1, -1, 1, 1 };
    private static readonly float[] D8Dist = { 64.0f, 64.0f, 64.0f, 64.0f, 90.509668f, 90.509668f, 90.509668f, 90.509668f };

    public sealed class MacroBasin
    {
        public Vector2I Coord;
        public Vector2 Origin;
        public readonly Dictionary<Vector2I, float[]> ChunkFlatBuckets = new();
        public readonly List<Vector2> ConfluencePoints = new();
        public readonly List<Vector2> FordCenters = new();
        public readonly List<TerrainField.BridgeDef> Bridges = new();
        public int LastAccessStamp;
    }

    public int SeedValue { get; private set; } = 303;
    private readonly Dictionary<Vector2I, MacroBasin> _basins = new();
    private int _accessClock;
    private Vector2I _lastBasinCoord = new(999999, 999999);
    private MacroBasin _lastBasin;
    private readonly FastNoiseLite _macroNoise;
    private readonly FastNoiseLite _detailNoise;
    private readonly FastNoiseLite _meanderNoise;
    private readonly Func<Vector2, float> _drainageSampler;

    public MacroHydrology(int seed = 303, Func<Vector2, float> drainageSampler = null)
    {
        SeedValue = seed;
        _drainageSampler = drainageSampler;

        _macroNoise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed + 4177,
            Frequency = 0.0014f,
            FractalType = FastNoiseLite.FractalTypeEnum.Fbm,
            FractalOctaves = 2,
        };
        _detailNoise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed + 6199,
            Frequency = 0.0032f,
            FractalType = FastNoiseLite.FractalTypeEnum.None,
        };
        _meanderNoise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed + 8831,
            Frequency = 0.0048f,
            FractalType = FastNoiseLite.FractalTypeEnum.None,
        };
    }

    public void ClearCache()
    {
        _basins.Clear();
        _lastBasin = null;
        _lastBasinCoord = new Vector2I(999999, 999999);
        _accessClock = 0;
    }

    public static Vector2I WorldToBasinCoord(Vector2 pos) => new(
        (int)MathF.Floor((pos.X + BasinSizeM * 0.5f) / BasinSizeM),
        (int)MathF.Floor((pos.Y + BasinSizeM * 0.5f) / BasinSizeM));

    public static Vector2 BasinOrigin(Vector2I coord) => new(
        coord.X * BasinSizeM - BasinSizeM * 0.5f,
        coord.Y * BasinSizeM - BasinSizeM * 0.5f);

    public MacroBasin GetOrBuildBasin(Vector2I coord)
    {
        _accessClock++;
        if (_lastBasin != null && coord == _lastBasinCoord)
        {
            _lastBasin.LastAccessStamp = _accessClock;
            return _lastBasin;
        }
        if (_basins.TryGetValue(coord, out var existing))
        {
            existing.LastAccessStamp = _accessClock;
            _lastBasinCoord = coord;
            _lastBasin = existing;
            return existing;
        }
        var basin = BuildBasin(coord);
        basin.LastAccessStamp = _accessClock;
        _basins[coord] = basin;
        _lastBasinCoord = coord;
        _lastBasin = basin;
        if (_basins.Count > MaxCachedBasins)
            EvictLruBasin();
        return basin;
    }

    private void EvictLruBasin()
    {
        Vector2I oldestK = Vector2I.Zero;
        int oldestStamp = int.MaxValue;
        bool found = false;
        foreach (var (k, b) in _basins)
        {
            if (b.LastAccessStamp < oldestStamp)
            {
                oldestStamp = b.LastAccessStamp;
                oldestK = k;
                found = true;
            }
        }
        if (found)
        {
            if (_lastBasin == _basins[oldestK])
            {
                _lastBasin = null;
                _lastBasinCoord = new Vector2I(999999, 999999);
            }
            _basins.Remove(oldestK);
        }
    }

    public float[] GetFlatSegmentsForChunk(Vector2I chunkCoord)
    {
        float cxM = (chunkCoord.X + 0.5f) * CoarseCellM;
        float cyM = (chunkCoord.Y + 0.5f) * CoarseCellM;
        float pad = ValleyInfluencePadM + CoarseCellM * 0.5f;
        var bMin = WorldToBasinCoord(new Vector2(cxM - pad, cyM - pad));
        var bMax = WorldToBasinCoord(new Vector2(cxM + pad, cyM + pad));

        if (bMin == bMax)
        {
            var basin = GetOrBuildBasin(bMin);
            return basin.ChunkFlatBuckets.TryGetValue(chunkCoord, out var fb) ? fb : Array.Empty<float>();
        }

        var merged = new List<float>();
        for (int by = bMin.Y; by <= bMax.Y; by++)
        {
            for (int bx = bMin.X; bx <= bMax.X; bx++)
            {
                var basin = GetOrBuildBasin(new Vector2I(bx, by));
                if (basin.ChunkFlatBuckets.TryGetValue(chunkCoord, out var fb))
                    merged.AddRange(fb);
            }
        }
        return merged.Count > 0 ? merged.ToArray() : Array.Empty<float>();
    }

    private MacroBasin BuildBasin(Vector2I coord)
    {
        var basin = new MacroBasin
        {
            Coord = coord,
            Origin = BasinOrigin(coord),
        };

        const int n = GridN;
        const int total = n * n;
        var rng = new RandomNumberGenerator { Seed = (ulong)HashBasinSeed(coord) };

        int outletEdge = rng.RandiRange(0, 3);
        int outletIdxAlong = rng.RandiRange(8, 16);
        int oxI = n - 1;
        int oyI = outletIdxAlong;
        switch (outletEdge)
        {
            case 0: oxI = n - 1; oyI = outletIdxAlong; break;
            case 1: oxI = 0; oyI = outletIdxAlong; break;
            case 2: oxI = outletIdxAlong; oyI = n - 1; break;
            case 3: oxI = outletIdxAlong; oyI = 0; break;
        }
        if (coord == Vector2I.Zero)
        {
            oxI = n - 1;
            oyI = 14;
        }
        int outletCell = oyI * n + oxI;

        var dem = new float[total];
        var outRel = new Vector2(oxI - 12.0f, oyI - 12.0f);
        var mainDir = outRel.LengthSquared() > 0.01f ? outRel.Normalized() : Vector2.Right;
        var perpDir = new Vector2(-mainDir.Y, mainDir.X);

        float trunkLatOffset = coord == Vector2I.Zero ? 2.0f : rng.RandfRange(-2.5f, 2.5f);
        float meanderPhase = rng.RandfRange(0.0f, Mathf.Tau);
        float trib1Along = rng.RandfRange(-3.0f, 2.5f);
        float trib2Along = rng.RandfRange(-2.0f, 4.5f);
        float trib3Along = rng.RandfRange(-6.5f, -1.5f);

        for (int gy = 0; gy < n; gy++)
        {
            for (int gx = 0; gx < n; gx++)
            {
                int idx = gy * n + gx;
                var wp = GridToWorld(basin.Origin, gx, gy);
                var rel = new Vector2(gx - 12.0f, gy - 12.0f);

                float along = rel.Dot(mainDir);
                float across = rel.Dot(perpDir);
                float trunkCurve = trunkLatOffset + MathF.Sin(along * 0.34f + meanderPhase) * 2.1f;
                float dTrunk = MathF.Abs(across - trunkCurve);

                float dTrib1 = MathF.Abs((along - trib1Along) + MathF.Max(0.0f, -(across - trunkCurve)) * 0.55f);
                float dTrib2 = MathF.Abs((along - trib2Along) + MathF.Max(0.0f, (across - trunkCurve)) * 0.58f);
                float dTrib3 = MathF.Abs((along - trib3Along) + MathF.Max(0.0f, -(across - trunkCurve)) * 0.48f);

                float downhill = (12.0f - along) * 1.45f;
                float trunkV = MathF.Min(dTrunk, 10.0f) * 1.65f;
                float tribCut1 = (1.0f - Mathf.SmoothStep(0.0f, 3.4f, dTrib1)) * Mathf.SmoothStep(0.5f, 3.0f, -(across - trunkCurve)) * 6.8f;
                float tribCut2 = (1.0f - Mathf.SmoothStep(0.0f, 3.4f, dTrib2)) * Mathf.SmoothStep(0.5f, 3.0f, (across - trunkCurve)) * 6.4f;
                float tribCut3 = (1.0f - Mathf.SmoothStep(0.0f, 3.0f, dTrib3)) * Mathf.SmoothStep(0.5f, 3.0f, -(across - trunkCurve)) * 5.2f;

                float noiseVal = _macroNoise.GetNoise2D(wp.X, wp.Y) * 5.5f + _detailNoise.GetNoise2D(wp.X, wp.Y) * 2.2f;
                float mtnBias = _drainageSampler != null ? MathF.Max(0.0f, _drainageSampler(wp) - 4.0f) * 0.48f : 0.0f;
                float h = 12.0f + downhill + trunkV - MathF.Max(MathF.Max(tribCut1, tribCut2), tribCut3) + noiseVal + mtnBias;

                int edgeDist = Math.Min(Math.Min(gx, n - 1 - gx), Math.Min(gy, n - 1 - gy));
                float distToOutlet = new Vector2(gx - oxI, gy - oyI).Length();
                if (edgeDist == 0 && idx != outletCell)
                    h += 28.0f * Mathf.SmoothStep(0.8f, 2.5f, distToOutlet);
                else if (edgeDist == 1)
                    h += 9.0f * Mathf.SmoothStep(1.2f, 3.2f, distToOutlet);

                if (coord == Vector2I.Zero)
                {
                    float dCamp = new Vector2(gx - 12, gy - 12).Length();
                    if (dCamp < 2.2f)
                        h += (1.0f - Mathf.SmoothStep(0.0f, 2.2f, dCamp)) * 7.5f;
                }
                if (idx == outletCell)
                    h = 0.0f;
                dem[idx] = h;
            }
        }

        // Priority-Flood depression filling
        var filled = new float[total];
        var visited = new byte[total];
        var heapIdx = new int[total + 4];
        var heapVal = new float[total + 4];
        int heapSz = 0;

        visited[outletCell] = 1;
        filled[outletCell] = dem[outletCell];
        heapSz = HeapPush(heapIdx, heapVal, heapSz, outletCell, filled[outletCell]);

        var orderAsc = new int[total];
        int orderCnt = 0;

        while (heapSz > 0)
        {
            int u = heapIdx[0];
            float uH = heapVal[0];
            heapSz = HeapPop(heapIdx, heapVal, heapSz);
            orderAsc[orderCnt++] = u;

            int ux = u % n;
            int uy = u / n;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI];
                int ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n)
                    continue;
                int v = ny * n + nx;
                if (visited[v] != 0)
                    continue;
                visited[v] = 1;
                float minH = uH + (dI < 4 ? 0.003f : 0.00424f);
                float vh = MathF.Max(dem[v], minH);
                filled[v] = vh;
                heapSz = HeapPush(heapIdx, heapVal, heapSz, v, vh);
            }
        }

        // D8 steepest-descent receiver + flow accumulation
        var receiver = new int[total];
        Array.Fill(receiver, -1);
        for (int u = 0; u < total; u++)
        {
            if (u == outletCell) continue;
            int ux = u % n;
            int uy = u / n;
            float uh = filled[u];
            float bestSlope = 0.0f;
            int bestV = -1;
            for (int dI = 0; dI < 8; dI++)
            {
                int nx = ux + D8Dx[dI];
                int ny = uy + D8Dy[dI];
                if (nx < 0 || nx >= n || ny < 0 || ny >= n) continue;
                int v = ny * n + nx;
                float drop = uh - filled[v];
                if (drop > 0.0f)
                {
                    float sl = drop / D8Dist[dI];
                    if (sl > bestSlope)
                    {
                        bestSlope = sl;
                        bestV = v;
                    }
                }
            }
            receiver[u] = bestV;
        }

        var accum = new float[total];
        Array.Fill(accum, 1.0f);
        for (int k = orderCnt - 1; k >= 0; k--)
        {
            int u = orderAsc[k];
            int r = receiver[u];
            if (r != -1) accum[r] += accum[u];
        }

        var isRiver = new byte[total];
        var inDeg = new int[total];
        for (int u = 0; u < total; u++)
        {
            if (accum[u] >= TributaryAccumThreshold) isRiver[u] = 1;
        }
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 1)
            {
                int r = receiver[u];
                if (r != -1 && isRiver[r] == 1) inDeg[r]++;
            }
        }

        var jitterPos = new Vector2[total];
        for (int gy = 0; gy < n; gy++)
        {
            for (int gx = 0; gx < n; gx++)
            {
                int idx = gy * n + gx;
                var baseP = GridToWorld(basin.Origin, gx, gy);
                if (gx > 0 && gx < n - 1 && gy > 0 && gy < n - 1)
                {
                    float jx = (HashUnit(coord, idx * 17 + 3) - 0.5f) * 26.0f;
                    float jy = (HashUnit(coord, idx * 31 + 7) - 0.5f) * 26.0f;
                    baseP += new Vector2(jx, jy);
                }
                jitterPos[idx] = baseP;
            }
        }

        var surfH = new float[total];
        Array.Fill(surfH, OutletBaseH);
        for (int k = 0; k < orderCnt; k++)
        {
            int u = orderAsc[k];
            if (isRiver[u] == 0) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0)
            {
                surfH[u] = OutletBaseH;
            }
            else
            {
                int ux = u % n, uy = u / n;
                int rx = r % n, ry = r / n;
                float stepM = new Vector2((ux - rx) * CoarseCellM, (uy - ry) * CoarseCellM).Length();
                float accNorm = Math.Clamp((accum[u] - TributaryAccumThreshold) / 90.0f, 0.0f, 1.0f);
                float minRise = stepM * Mathf.Lerp(0.0045f, 0.0020f, accNorm);
                float nextH = surfH[r] + minRise;
                if (_drainageSampler != null)
                {
                    // Follow true mountain elevation so highland streams originate in mountains (12..28m)
                    // and carve a natural valley channel downhill into plains — NEVER bulldozing mountains to 0m!
                    float localUpland = _drainageSampler(jitterPos[u]);
                    float cutDepth = Mathf.Lerp(2.1f, 3.6f, accNorm);
                    float targetSurface = MathF.Max(OutletBaseH, localUpland - cutDepth);
                    // Cap gradient (~6.5 deg on mountain creeks, ~3.8 deg on wide rivers) for smooth downhill water
                    float maxRise = stepM * Mathf.Lerp(0.115f, 0.068f, accNorm);
                    float rise = Math.Clamp(targetSurface - surfH[r], minRise, maxRise);
                    nextH = surfH[r] + rise;
                }
                surfH[u] = nextH;
            }
        }

        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 1 && inDeg[u] >= 2)
                basin.ConfluencePoints.Add(jitterPos[u]);
        }

        var bucketBuilders = new Dictionary<Vector2I, List<float>>();
        for (int u = 0; u < total; u++)
        {
            if (isRiver[u] == 0 || (inDeg[u] != 0 && inDeg[u] < 2)) continue;
            int r = receiver[u];
            if (r == -1 || isRiver[r] == 0) continue;

            var pts = new List<Vector2>();
            var hws = new List<float>();
            var surfs = new List<float>();
            var accs = new List<float>();
            int curr = u;
            while (curr != -1 && isRiver[curr] == 1)
            {
                pts.Add(jitterPos[curr]);
                hws.Add(AccumToHalfWidth(accum[curr]));
                surfs.Add(surfH[curr]);
                accs.Add(accum[curr]);
                int nxt = receiver[curr];
                if (nxt == -1 || isRiver[nxt] == 0) break;
                curr = nxt;
                if (inDeg[curr] >= 2)
                {
                    pts.Add(jitterPos[curr]);
                    hws.Add(AccumToHalfWidth(accum[curr]));
                    surfs.Add(surfH[curr]);
                    accs.Add(accum[curr]);
                    break;
                }
            }
            if (pts.Count < 2) continue;

            SmoothAndMeanderChain(ref pts, ref hws, ref surfs, ref accs);
            int m = pts.Count;
            if (m < 2) continue;

            // Enforce strict downhill monotonicity along every smoothed chain (water NEVER flows uphill!)
            for (int i = m - 2; i >= 0; i--)
            {
                float segDist = pts[i].DistanceTo(pts[i + 1]);
                float minDrop = MathF.Max(0.015f, segDist * 0.0018f);
                if (surfs[i] < surfs[i + 1] + minDrop)
                    surfs[i] = surfs[i + 1] + minDrop;
            }

            var arcLen = new float[m];
            arcLen[0] = 0.0f;
            for (int i = 1; i < m; i++)
                arcLen[i] = arcLen[i - 1] + pts[i - 1].DistanceTo(pts[i]);
            float totalLen = arcLen[m - 1];

            var fordArcs = new List<float>();
            float maxAcc = accs[m - 1];
            if (totalLen >= 85.0f && maxAcc >= 20.0f)
            {
                var candidatesArc = new List<float>();
                if (maxAcc >= TrunkAccumThreshold && totalLen > 70.0f)
                {
                    var endP = pts[m - 1];
                    foreach (var cp in basin.ConfluencePoints)
                    {
                        if (endP.DistanceTo(cp) < 12.0f)
                        {
                            candidatesArc.Add(MathF.Max(28.0f, totalLen - 20.0f));
                            break;
                        }
                    }
                }
                float cursor = MathF.Min(totalLen * 0.48f, 100.0f + HashUnit(coord, ((int)pts[0].X) ^ ((int)pts[0].Y)) * 90.0f);
                while (cursor < totalLen - 32.0f)
                {
                    candidatesArc.Add(cursor);
                    cursor += FordSpacingM * (0.88f + 0.28f * HashUnit(coord, (int)cursor * 13));
                }
                foreach (float fa in candidatesArc)
                {
                    var fp = InterpChainPos(pts, arcLen, fa);
                    bool tooClose = false;
                    foreach (var existingFc in basin.FordCenters)
                    {
                        if (fp.DistanceTo(existingFc) < FordMinDistM)
                        {
                            tooClose = true;
                            break;
                        }
                    }
                    if (!tooClose)
                    {
                        fordArcs.Add(fa);
                        basin.FordCenters.Add(fp);
                    }
                }
            }

            var vFord = new float[m];
            float maxFordReach = FordCoreHalfLenM + FordRampLenM;
            for (int i = 0; i < m; i++)
            {
                float ft = 0.0f;
                foreach (float fa in fordArcs)
                {
                    float distF = MathF.Abs(arcLen[i] - fa);
                    if (distF < maxFordReach)
                    {
                        float wF = 1.0f - Mathf.SmoothStep(FordCoreHalfLenM, maxFordReach, distF);
                        ft = MathF.Max(ft, MathF.Pow(wF, 1.25f));
                    }
                }
                vFord[i] = ft;
                if (ft > 0.001f)
                    hws[i] *= 1.0f + FordWidenRatio * ft;
            }

            // Sparse wilderness fallback bridges (every ~190m); road crossings create dedicated road bridges
            // and automatically prune any nearby non-road bridges within 110m!
            const float bridgeSpacing = 190.0f;
            const float bridgeMinFromFord = 56.0f;
            const float bridgeMinFromBridge = 132.0f;
            if (totalLen >= 105.0f)
            {
                float bCursor = 56.0f + ((uint)GD.Hash(new Vector2I(coord.X * 19 + (int)totalLen, coord.Y * 31 + SeedValue)) % 36u);
                for (float ba = bCursor; ba < totalLen - 42.0f; ba += bridgeSpacing)
                {
                    var bp = InterpChainPos(pts, arcLen, ba);
                    // Avoid origin spawn safe camp
                    if (bp.LengthSquared() < 42.0f * 42.0f) continue;
                    bool tooClose = false;
                    foreach (var fc in basin.FordCenters)
                        if (bp.DistanceSquaredTo(fc) < bridgeMinFromFord * bridgeMinFromFord) { tooClose = true; break; }
                    if (tooClose) continue;
                    foreach (var eb in basin.Bridges)
                        if (bp.DistanceSquaredTo(eb.Center) < bridgeMinFromBridge * bridgeMinFromBridge) { tooClose = true; break; }
                    if (tooClose) continue;

                    // Interpolate river tangent, half-width, and surface height at arc length ba
                    int segI = 0;
                    while (segI < m - 2 && arcLen[segI + 1] < ba) segI++;
                    float segSpan = MathF.Max(0.001f, arcLen[segI + 1] - arcLen[segI]);
                    float st = Math.Clamp((ba - arcLen[segI]) / segSpan, 0.0f, 1.0f);
                    float hw = Mathf.Lerp(hws[segI], hws[segI + 1], st);
                    if (hw < 2.6f) continue;
                    // Skip steep mountain cascades for wilderness bridges; bridges sit on level/gentle reaches
                    float reachSlope = MathF.Abs(surfs[segI] - surfs[segI + 1]) / segSpan;
                    if (reachSlope > 0.075f) continue;
                    float surf = Mathf.Lerp(surfs[segI], surfs[segI + 1], st);
                    var tan = (pts[segI + 1] - pts[segI]);
                    tan = tan.LengthSquared() > 0.0001f ? tan.Normalized() : Vector2.Down;
                    var crossAxis = new Vector2(-tan.Y, tan.X);

                    basin.Bridges.Add(new TerrainField.BridgeDef
                    {
                        Center = bp,
                        HalfLength = hw + 6.0f,
                        HalfWidth = hw >= 4.2f ? 5.0f : 4.2f,
                        Axis = crossAxis,
                        Normal = tan,
                        DeckHeight = surf + 0.56f,
                        IsStone = hw >= 4.0f,
                    });
                }
            }

            var bendBias = BuildThalwegBias(pts, arcLen, basin.ConfluencePoints);
            for (int i = 0; i < m - 1; i++)
            {
                float s0 = surfs[i];
                float s1 = MathF.Min(s0, surfs[i + 1]);
                RegisterFlatSegment(bucketBuilders, pts[i], pts[i + 1], hws[i], hws[i + 1], s0, s1, vFord[i], vFord[i + 1], bendBias[i], bendBias[i + 1]);
            }
        }

        foreach (var (cc, list) in bucketBuilders)
            basin.ChunkFlatBuckets[cc] = list.ToArray();

        return basin;
    }

    private static float[] BuildThalwegBias(List<Vector2> pts, float[] arcLen, List<Vector2> confluences)
    {
        int count = pts.Count;
        var curvature = new float[count];
        for (int i = 1; i < count - 1; i++)
        {
            var incoming = (pts[i] - pts[i - 1]).Normalized();
            var outgoing = (pts[i + 1] - pts[i]).Normalized();
            float stepM = (arcLen[i + 1] - arcLen[i - 1]) * 0.5f;
            curvature[i] = Math.Clamp(incoming.Cross(outgoing) * 18.0f / MathF.Max(stepM, 1.0f), -1.0f, 1.0f);
        }
        var previous = new float[count];
        for (int passIndex = 0; passIndex < 2; passIndex++)
        {
            Array.Copy(curvature, previous, count);
            for (int i = 1; i < count - 1; i++)
                curvature[i] = previous[i - 1] * 0.25f + previous[i] * 0.5f + previous[i + 1] * 0.25f;
        }
        for (int i = 1; i < count - 1; i++)
        {
            float nodeDist = MathF.Min(arcLen[i], arcLen[count - 1] - arcLen[i]);
            foreach (var junction in confluences)
                nodeDist = MathF.Min(nodeDist, pts[i].DistanceTo(junction));
            curvature[i] *= -0.44f * Mathf.SmoothStep(0.0f, 15.0f, nodeDist);
        }
        return curvature;
    }

    private void SmoothAndMeanderChain(ref List<Vector2> pts, ref List<float> hws, ref List<float> surfs, ref List<float> accs)
    {
        if (pts.Count == 2)
        {
            pts = new List<Vector2> { pts[0], pts[0].Lerp(pts[1], 0.5f), pts[1] };
            hws = new List<float> { hws[0], Mathf.Lerp(hws[0], hws[1], 0.5f), hws[1] };
            surfs = new List<float> { surfs[0], Mathf.Lerp(surfs[0], surfs[1], 0.5f), surfs[1] };
            accs = new List<float> { accs[0], Mathf.Lerp(accs[0], accs[1], 0.5f), accs[1] };
        }

        ChaikinPass(ref pts, ref hws, ref surfs, ref accs, 3);
        ResampleChainUniform(ref pts, ref hws, ref surfs, ref accs, SplineTargetSpacingM);

        int m = pts.Count;
        if (m >= 4)
        {
            var arc = new float[m];
            for (int i = 1; i < m; i++)
                arc[i] = arc[i - 1] + pts[i - 1].DistanceTo(pts[i]);
            float totalLen = arc[m - 1];
            if (totalLen > 32.0f)
            {
                var perturbed = new List<Vector2>(pts);
                float maxAmp = Math.Clamp(totalLen * 0.115f, 7.5f, 24.0f);
                float taperM = MathF.Min(42.0f, totalLen * 0.32f);
                float phaseS = HashUnit(new Vector2I((int)pts[0].X, (int)pts[0].Y), 7919) * Mathf.Tau;
                float waveK = Mathf.Tau / Math.Clamp(totalLen * 0.62f, 110.0f, 210.0f);
                for (int i = 1; i < m - 1; i++)
                {
                    var tVec = pts[i + 1] - pts[i - 1];
                    float tLen = tVec.Length();
                    if (tLen < 1e-4f) continue;
                    var nrm = new Vector2(-tVec.Y / tLen, tVec.X / tLen);
                    float dEnd = MathF.Min(arc[i], totalLen - arc[i]);
                    float env = Mathf.SmoothStep(0.0f, taperM, dEnd);
                    float nVal = _meanderNoise.GetNoise2D(pts[i].X, pts[i].Y);
                    float sVal = MathF.Sin(arc[i] * waveK + phaseS) * 0.52f + nVal * 0.72f;
                    perturbed[i] = pts[i] + nrm * (sVal * maxAmp * env);
                }
                pts = perturbed;
                ChaikinPass(ref pts, ref hws, ref surfs, ref accs, 2);
                ResampleChainUniform(ref pts, ref hws, ref surfs, ref accs, SplineTargetSpacingM);
            }
        }
    }

    private static void ChaikinPass(ref List<Vector2> pts, ref List<float> hws, ref List<float> surfs, ref List<float> accs, int passes)
    {
        for (int p = 0; p < passes; p++)
        {
            int m = pts.Count;
            if (m < 3) break;
            var nPts = new List<Vector2>(m * 2) { pts[0] };
            var nHws = new List<float>(m * 2) { hws[0] };
            var nSurfs = new List<float>(m * 2) { surfs[0] };
            var nAccs = new List<float>(m * 2) { accs[0] };
            for (int i = 0; i < m - 1; i++)
            {
                var p0 = pts[i];
                var p1 = pts[i + 1];
                if (i > 0)
                {
                    nPts.Add(p0.Lerp(p1, 0.25f));
                    nHws.Add(Mathf.Lerp(hws[i], hws[i + 1], 0.25f));
                    nSurfs.Add(Mathf.Lerp(surfs[i], surfs[i + 1], 0.25f));
                    nAccs.Add(Mathf.Lerp(accs[i], accs[i + 1], 0.25f));
                }
                if (i < m - 2)
                {
                    nPts.Add(p0.Lerp(p1, 0.75f));
                    nHws.Add(Mathf.Lerp(hws[i], hws[i + 1], 0.75f));
                    nSurfs.Add(Mathf.Lerp(surfs[i], surfs[i + 1], 0.75f));
                    nAccs.Add(Mathf.Lerp(accs[i], accs[i + 1], 0.75f));
                }
            }
            nPts.Add(pts[m - 1]);
            nHws.Add(hws[m - 1]);
            nSurfs.Add(surfs[m - 1]);
            nAccs.Add(accs[m - 1]);
            pts = nPts;
            hws = nHws;
            surfs = nSurfs;
            accs = nAccs;
        }
    }

    private static void ResampleChainUniform(ref List<Vector2> pts, ref List<float> hws, ref List<float> surfs, ref List<float> accs, float targetStep)
    {
        int m = pts.Count;
        if (m < 2) return;
        var arc = new float[m];
        for (int i = 1; i < m; i++)
            arc[i] = arc[i - 1] + pts[i - 1].DistanceTo(pts[i]);
        float totalLen = arc[m - 1];
        if (totalLen < targetStep * 1.25f) return;

        int segCnt = Math.Max(2, (int)MathF.Round(totalLen / targetStep));
        float stepM = totalLen / segCnt;
        var oPts = new List<Vector2>(segCnt + 1);
        var oHws = new List<float>(segCnt + 1);
        var oSurfs = new List<float>(segCnt + 1);
        var oAccs = new List<float>(segCnt + 1);

        oPts.Add(pts[0]); oHws.Add(hws[0]); oSurfs.Add(surfs[0]); oAccs.Add(accs[0]);
        int cursor = 0;
        for (int k = 1; k < segCnt; k++)
        {
            float targetD = k * stepM;
            while (cursor < m - 2 && arc[cursor + 1] < targetD) cursor++;
            float span = MathF.Max(1e-4f, arc[cursor + 1] - arc[cursor]);
            float t = Math.Clamp((targetD - arc[cursor]) / span, 0.0f, 1.0f);
            oPts.Add(pts[cursor].Lerp(pts[cursor + 1], t));
            oHws.Add(Mathf.Lerp(hws[cursor], hws[cursor + 1], t));
            oSurfs.Add(Mathf.Lerp(surfs[cursor], surfs[cursor + 1], t));
            oAccs.Add(Mathf.Lerp(accs[cursor], accs[cursor + 1], t));
        }
        oPts.Add(pts[m - 1]); oHws.Add(hws[m - 1]); oSurfs.Add(surfs[m - 1]); oAccs.Add(accs[m - 1]);
        pts = oPts; hws = oHws; surfs = oSurfs; accs = oAccs;
    }

    private static Vector2 InterpChainPos(List<Vector2> pts, float[] arcLen, float targetArc)
    {
        int m = pts.Count;
        for (int i = 0; i < m - 1; i++)
        {
            if (targetArc >= arcLen[i] && targetArc <= arcLen[i + 1])
            {
                float span = MathF.Max(0.001f, arcLen[i + 1] - arcLen[i]);
                return pts[i].Lerp(pts[i + 1], (targetArc - arcLen[i]) / span);
            }
        }
        return pts[m - 1];
    }

    private static float AccumToHalfWidth(float acc) =>
        Math.Clamp(0.65f + 0.72f * MathF.Pow(MathF.Max(acc, 1.0f), 0.40f), 2.3f, 8.8f);

    private static void RegisterFlatSegment(
        Dictionary<Vector2I, List<float>> buckets,
        Vector2 pA, Vector2 pB,
        float hw0, float hw1,
        float surf0, float surf1,
        float ford0, float ford1,
        float bias0, float bias1)
    {
        float abx = pB.X - pA.X;
        float aby = pB.Y - pA.Y;
        float lsq = abx * abx + aby * aby;
        float segLen = MathF.Sqrt(lsq);
        if (segLen < 0.25f) return;
        float invLsq = 1.0f / MathF.Max(lsq, 1e-6f);
        float dirX = abx / segLen;
        float dirY = aby / segLen;
        float minX = MathF.Min(pA.X, pB.X);
        float maxX = MathF.Max(pA.X, pB.X);
        float minY = MathF.Min(pA.Y, pB.Y);
        float maxY = MathF.Max(pA.Y, pB.Y);

        float pad = ValleyInfluencePadM;
        int minCx = (int)MathF.Floor((minX - pad) / CoarseCellM);
        int maxCx = (int)MathF.Floor((maxX + pad) / CoarseCellM);
        int minCy = (int)MathF.Floor((minY - pad) / CoarseCellM);
        int maxCy = (int)MathF.Floor((maxY + pad) / CoarseCellM);

        for (int cy = minCy; cy <= maxCy; cy++)
        {
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                var cc = new Vector2I(cx, cy);
                if (!buckets.TryGetValue(cc, out var fb))
                {
                    fb = new List<float>(SegFlatStride * 4);
                    buckets[cc] = fb;
                }
                fb.Add(pA.X); fb.Add(pA.Y);
                fb.Add(abx); fb.Add(aby);
                fb.Add(invLsq);
                fb.Add(dirX); fb.Add(dirY);
                fb.Add(hw0); fb.Add(hw1);
                fb.Add(surf0); fb.Add(surf1);
                fb.Add(ford0); fb.Add(ford1);
                fb.Add(minX); fb.Add(maxX); fb.Add(minY); fb.Add(maxY);
                fb.Add(bias0); fb.Add(bias1);
            }
        }
    }

    private static Vector2 GridToWorld(Vector2 bOrigin, int gx, int gy) =>
        new(bOrigin.X + gx * CoarseCellM, bOrigin.Y + gy * CoarseCellM);

    private static int HeapPush(int[] hIdx, float[] hVal, int sz, int idx, float val)
    {
        int i = sz;
        hIdx[i] = idx;
        hVal[i] = val;
        sz++;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (hVal[p] <= hVal[i]) break;
            (hIdx[p], hIdx[i]) = (hIdx[i], hIdx[p]);
            (hVal[p], hVal[i]) = (hVal[i], hVal[p]);
            i = p;
        }
        return sz;
    }

    private static int HeapPop(int[] hIdx, float[] hVal, int sz)
    {
        sz--;
        if (sz <= 0) return 0;
        hIdx[0] = hIdx[sz];
        hVal[0] = hVal[sz];
        int i = 0;
        while (true)
        {
            int l = (i << 1) + 1;
            int r = l + 1;
            int smallest = i;
            if (l < sz && hVal[l] < hVal[smallest]) smallest = l;
            if (r < sz && hVal[r] < hVal[smallest]) smallest = r;
            if (smallest == i) break;
            (hIdx[i], hIdx[smallest]) = (hIdx[smallest], hIdx[i]);
            (hVal[i], hVal[smallest]) = (hVal[smallest], hVal[i]);
            i = smallest;
        }
        return sz;
    }

    private long HashBasinSeed(Vector2I coord)
    {
        long h = ((long)coord.X * 73856093L) ^ ((long)coord.Y * 19349663L) ^ ((long)SeedValue * 83492791L);
        h = (h ^ (h >> 13)) * 1274126177L;
        return (h ^ (h >> 16)) & 0x7FFFFFFFL;
    }

    private float HashUnit(Vector2I coord, int salt)
    {
        long h = ((long)coord.X * 374761393L) ^ ((long)coord.Y * 668265263L) ^ ((long)SeedValue * 1442695041L) ^ ((long)salt * 2246822519L);
        h = (h ^ (h >> 13)) * 1274126177L;
        h ^= h >> 16;
        return (h & 0x7FFFFFL) / (float)0x7FFFFF;
    }
}
