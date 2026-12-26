using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// C# implementation of Conquerer's infinite terrain chunk generator (WorldGen + Landform profiles + Forest density).
/// Uses Godot.FastNoiseLite with identical seeds/frequencies for bit-accurate parity with world_gen.gd,
/// running 25-50x faster and supporting lock-free multi-threaded chunk generation.
/// </summary>
[GlobalClass]
public partial class WorldGenCs : RefCounted
{
    public const double REps = 2.0;
    public const double OutletBaseH = 2.0;
    public const double RiverBankFreeboard = 0.48;
    public const double RiverSdfClampM = 14.0;
    public const double RiverExtrapolateM = 16.0;
    public const double RiverAttributeLimitM = 22.0;
    public const int SegStride = MacroHydrology.SegFlatStride;
    public const int LakeStride = MacroHydrology.LakeFlatStride;
    public const int SegBiasStart = MacroHydrology.SegBiasStart;
    public const double DeepChannelDepth = 2.40;
    public const double FordChannelDepth = 0.48;

    public const double SpawnSafeRadius = 45.0;
    public const double SpawnBaseHeight = 3.2;
    public const double PlateauMarginM = 4.0;
    public const double PlateauSkirtM = 18.0;
    public const double ForestClearExtraM = 12.0;
    public const double LandformCell = 416.0;
    public const double LandformRadius = 136.0;
    public const double LandformMinOrigin = 220.0;
    public const double HighlandTopM = 21.0;

    // World-locked 2-level adaptive chiseled rock facet lattice (true underlying geometry -> collision == visual 1:1):
    // Broad flanks with similar slope/direction automatically merge into monumental ~20.4m rock faces;
    // sharp ridges, cliff lips & steep bends subdivide seamlessly into crisp ~10.2m sub-facets with zero cracks!
    private const double FacetStepX = 20.4;
    private const double FacetStepZ = 20.4 * 0.8660254037844386;
    private const double FacetJitterFrac = 0.21;
    private const int FacetCacheSize = 512;
    private int _facetEpoch = 1;

    private int _seed = 303;
    private double _ridgeCellSizeM = 148.0;
    private double _subRidgeCellSizeM = 64.0;
    private double _ridgeWarpAmpM = 9.0;
    private double _ridgeSharpness = 1.42;
    private double _subRidgeWeight = 0.22;
    private double _mountainHeightAmp = 46.0;

    private double _macroForestWavelength = 320.0;
    private double _macroWarpWavelength = 82.0;
    private double _macroWarpAmp = 30.0;
    private double _detailEdgeWavelength = 92.0;
    private double _maxTreeSlope = 2.0 / 10.5;

    private ThreadLocal<WorkerState> _workerState;

    private sealed class WorkerState
    {
        public FastNoiseLite RegionNoise;
        public FastNoiseLite ErosionNoise;
        public FastNoiseLite WarpNoise;
        public FastNoiseLite RidgeWarp;
        public FastNoiseLite GullyNoise;
        public FastNoiseLite PassNoise;
        public FastNoiseLite DetailNoise;
        public FastNoiseLite ForestWarpX;
        public FastNoiseLite ForestWarpY;
        public FastNoiseLite ForestMacro;
        public FastNoiseLite ForestDetail;

        // Per-thread RidgeCells cache
        public int RidgeOriginX = int.MaxValue;
        public int RidgeOriginY = int.MaxValue;
        public readonly double[] RidgeSitesX = new double[9];
        public readonly double[] RidgeSitesY = new double[9];
        public double RidgeToFloorX;
        public double RidgeToFloorY;

        // Per-thread river candidate scratch buffers
        public double[] CSdf = new double[64];
        public double[] CHw = new double[64];
        public double[] CSh = new double[64];
        public double[] CFt = new double[64];
        public double[] CFx = new double[64];
        public double[] CFy = new double[64];
        public double[] CQx = new double[64];
        public double[] CQy = new double[64];
        public double[] CBendBias = new double[64];
        public double[] CSlope = new double[64];

        // Per-thread point result scratch
        public readonly double[] PtBuf = new double[12];
        public readonly double[] SlopeBuf = new double[12];
        public double ProfileX, ProfileY, ProfileZ;
        public double RenderMountainX, RenderMountainY;
        public double RenderCrossX, RenderCrossY;
        public double CourtyardDist = 32.0;

        // Per-thread chiseled rock facet vertex cache (zero per-call allocation)
        public int FacetCacheStamp;
        public readonly int[] FacetStamp = new int[FacetCacheSize];
        public readonly int[] FacetKeyX = new int[FacetCacheSize];
        public readonly int[] FacetKeyZ = new int[FacetCacheSize];
        public readonly double[] FacetValH = new double[FacetCacheSize];

        public void EnsureCandCap(int need)
        {
            if (CSdf.Length >= need) return;
            int cap = CSdf.Length * 2;
            while (cap < need) cap *= 2;
            Array.Resize(ref CSdf, cap);
            Array.Resize(ref CHw, cap);
            Array.Resize(ref CSh, cap);
            Array.Resize(ref CFt, cap);
            Array.Resize(ref CFx, cap);
            Array.Resize(ref CFy, cap);
            Array.Resize(ref CQx, cap);
            Array.Resize(ref CQy, cap);
            Array.Resize(ref CBendBias, cap);
            Array.Resize(ref CSlope, cap);
        }
    }

    internal struct LandformSiteData
    {
        public int CellX;
        public int CellY;
        public int Kind; // 0=gorge, 1=summit, 2=switchback, 3=mesa, 4=pass, 5=basin
        public double CenterX;
        public double CenterY;
        public double AxisX;
        public double AxisY;
        public double Phase;
        public double Relief;
        public double Stretch;
        public bool HasRoute;
        public Vector3[] Trail;
        public int[][] TrailRows;
    }

    internal struct FortressSpecData
    {
        public double CenterX;
        public double CenterY;
        public double Width;
        public double Height;
        public double Rotation;
        public double BaseElevation;
        public bool HasLayout;
        public Rect2 LayoutBounds;
        public Vector2[] WallPolygon;
        public Vector2[] ApproachRoad;
    }

    private static FastNoiseLite MakeNoise(int seed, float freq, int octaves, float lacunarity = 2.05f, float gain = 0.48f)
    {
        var fn = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed,
            Frequency = freq
        };
        if (octaves > 1)
        {
            fn.FractalType = FastNoiseLite.FractalTypeEnum.Fbm;
            fn.FractalOctaves = octaves;
            fn.FractalLacunarity = lacunarity;
            fn.FractalGain = gain;
        }
        else
        {
            fn.FractalType = FastNoiseLite.FractalTypeEnum.None;
        }
        return fn;
    }

    private WorkerState CreateWorkerState()
    {
        return new WorkerState
        {
            // Macro geographic province noise (~1250m wavelength) separates wide river plains from continuous mountain ranges
            RegionNoise = MakeNoise(_seed + 53, 0.00078f, 2, 2.0f, 0.45f),
            ErosionNoise = MakeNoise(_seed + 101, 0.0021f, 2, 2.05f, 0.48f),
            WarpNoise = MakeNoise(_seed + 269, 0.0058f, 2, 2.05f, 0.48f),
            RidgeWarp = MakeNoise(_seed + 827, 0.012f, 1),
            GullyNoise = MakeNoise(_seed + 941, 0.022f, 2, 2.05f, 0.48f),
            PassNoise = MakeNoise(_seed + 733, 0.0028f, 1),
            DetailNoise = MakeNoise(_seed + 521, 0.0110f, 1),
            ForestWarpX = MakeNoise(_seed + 1151, (float)(1.0 / _macroWarpWavelength), 1),
            ForestWarpY = MakeNoise(_seed + 1889, (float)(1.0 / _macroWarpWavelength), 1),
            ForestMacro = MakeNoise(_seed + 2071, (float)(1.0 / _macroForestWavelength), 2, 2.0f, 0.5f),
            ForestDetail = MakeNoise(_seed + 2381, (float)(1.0 / _detailEdgeWavelength), 1),
        };
    }

    public void Configure(
        int seed,
        double ridgeCellSizeM, double subRidgeCellSizeM, double ridgeWarpAmpM,
        double ridgeSharpness, double subRidgeWeight, double mountainHeightAmp,
        double macroForestWavelength, double macroWarpWavelength, double macroWarpAmp,
        double detailEdgeWavelength, double maxTreeSlope)
    {
        _seed = seed;
        _ridgeCellSizeM = ridgeCellSizeM;
        _subRidgeCellSizeM = subRidgeCellSizeM;
        _ridgeWarpAmpM = ridgeWarpAmpM;
        _ridgeSharpness = ridgeSharpness;
        _subRidgeWeight = subRidgeWeight;
        _mountainHeightAmp = mountainHeightAmp;
        _macroForestWavelength = Math.Max(1.0, macroForestWavelength);
        _macroWarpWavelength = Math.Max(1.0, macroWarpWavelength);
        _macroWarpAmp = macroWarpAmp;
        _detailEdgeWavelength = Math.Max(1.0, detailEdgeWavelength);
        _maxTreeSlope = maxTreeSlope;
        _workerState?.Dispose();
        _workerState = new ThreadLocal<WorkerState>(CreateWorkerState);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Smoothstep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SMin(double a, double b, double k)
    {
        if (k <= 0.0001) return Math.Min(a, b);
        double h = Math.Max(k - Math.Abs(a - b), 0.0) / k;
        return Math.Min(a, b) - h * h * k * 0.25;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double EvalUProfileDepth(double riverSdf, double riverHw, double channelDepth)
    {
        if (riverSdf >= 0.0) return 0.0;
        // Cap shoreline shelf width at 14m so wide lakes (hw 22..44m) have a crisp translucent beach shelf
        // dropping cleanly into a deep azure impassable lake basin!
        double shelfScale = Math.Clamp(riverHw, 1.2, 14.0);
        double u = Math.Clamp(-riverSdf / shelfScale, 0.0, 1.0);
        return channelDepth * Smoothstep(0.0, 0.38, u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double StrataStep(double h, double centerH, double halfW, double jump)
    {
        double t = Math.Clamp((h - centerH + halfW) / (2.0 * halfW), 0.0, 1.0);
        double s = t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
        return jump * s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashCell2D(int ix, int iy, int salt, out double ox, out double oy)
    {
        long a = ((long)ix * 374761393L + (long)iy * 668265263L + (long)salt * 1442695041L) & 0x7fffffffL;
        long b = ((long)ix * 668265263L + (long)iy * 1442695041L + (long)salt * 374761393L) & 0x7fffffffL;
        a = ((a ^ (a >> 13)) * 1274126177L) & 0x7fffffffL;
        b = ((b ^ (b >> 13)) * 1274126177L) & 0x7fffffffL;
        ox = ((a ^ (a >> 16)) & 65535L) * (0.64 / 65535.0) + 0.18;
        oy = ((b ^ (b >> 16)) & 65535L) * (0.64 / 65535.0) + 0.18;
    }

    private static void RidgeDistances(WorkerState st, double x, double y, int salt, out double f1, out double f2, out double f3)
    {
        int cx = (int)Math.Floor(x);
        int cy = (int)Math.Floor(y);
        if (cx != st.RidgeOriginX || cy != st.RidgeOriginY)
        {
            st.RidgeOriginX = cx;
            st.RidgeOriginY = cy;
            int idx = 0;
            for (int j = -1; j <= 1; j++)
            {
                for (int i = -1; i <= 1; i++)
                {
                    HashCell2D(cx + i, cy + j, salt, out double hx, out double hy);
                    st.RidgeSitesX[idx] = i + hx;
                    st.RidgeSitesY[idx] = j + hy;
                    idx++;
                }
            }
        }
        double lx = x - cx;
        double ly = y - cy;
        double a = 99.0, b = 99.0, c = 99.0;
        for (int k = 0; k < 9; k++)
        {
            double dx = st.RidgeSitesX[k] - lx;
            double dy = st.RidgeSitesY[k] - ly;
            double d = dx * dx + dy * dy;
            if (d < a)
            {
                c = b; b = a; a = d;
                st.RidgeToFloorX = dx;
                st.RidgeToFloorY = dy;
            }
            else if (d < b)
            {
                c = b; b = d;
            }
            else if (d < c)
            {
                c = d;
            }
        }
        double bound = 1.18 + Math.Min(Math.Min(lx, 1.0 - lx), Math.Min(ly, 1.0 - ly));
        if (c > bound * bound)
        {
            for (int j = -2; j <= 2; j++)
            {
                for (int i = -2; i <= 2; i++)
                {
                    if (Math.Max(Math.Abs(i), Math.Abs(j)) != 2) continue;
                    HashCell2D(cx + i, cy + j, salt, out double hx, out double hy);
                    double dx = (i + hx) - lx;
                    double dy = (j + hy) - ly;
                    double d = dx * dx + dy * dy;
                    if (d < b) { c = b; b = d; }
                    else if (d < c) { c = d; }
                }
            }
        }
        f1 = Math.Sqrt(a);
        f2 = Math.Sqrt(b);
        f3 = Math.Sqrt(c);
    }

    private void RidgeProfile(WorkerState st, double x, double y, double baseM, double basin,
        double steepSide, double cliffSide, double regN, double warpX, double warpY,
        out double outH, out double outCrest, out double outSpur)
    {
        double bend = st.RidgeWarp.GetNoise2D((float)x, (float)y);
        double crossBend = st.RidgeWarp.GetNoise2D((float)(x + 5221.4), (float)(y - 2978.6));
        double u = x + bend * _ridgeWarpAmpM + warpX * 9.0;
        double v = y + crossBend * _ridgeWarpAmpM + warpY * 9.0;
        RidgeDistances(st, u / _ridgeCellSizeM, v / _ridgeCellSizeM, _seed + 7732, out double fx, out double fy, out double fz);
        double edge = fy - fx;
        double sharpness = _ridgeSharpness * Lerp(0.70, 0.95, steepSide);
        double ridge = Math.Pow(Math.Max(0.0, 1.0 - edge * sharpness), 1.35);
        double spur = Math.Pow(Smoothstep(0.28, 0.78, baseM + (ridge - 0.32) * 0.26), 1.22) * basin;
        if (spur <= 0.0)
        {
            outH = 0.0; outCrest = 0.0; outSpur = 0.0;
            return;
        }
        double junction = Math.Max(0.0, 1.0 - (fz - fx) * 1.38);
        double summit = Math.Pow(junction, 1.58);
        double saddle = Smoothstep(0.23, 0.76, fz - fy);
        double prominence = Smoothstep(-0.55, 0.60, bend * 0.50 + crossBend * 0.35 + regN);
        double backbone = ridge * (0.60 - 0.24 * saddle + 0.09 * prominence);
        double crown = summit * (0.32 + 0.16 * prominence);

        double theta = Math.Atan2(st.RidgeToFloorY, st.RidgeToFloorX);
        int folds = Math.Clamp((int)Math.Round(Math.Tau * 0.52 * _ridgeCellSizeM / _subRidgeCellSizeM), 4, 14);
        double channel = st.GullyNoise.GetNoise2D((float)u, (float)v);
        double phase = theta * folds + 1.85 * channel + 2.7 * fx + 1.15 * Math.Sin(3.0 * theta + 0.9);
        double rib = 1.0 - Math.Abs(Math.Sin(phase * 0.5));
        double branch = 1.0 - Math.Abs(Math.Sin(phase + 1.2 * channel + fx * 3.5));
        double flank = Smoothstep(0.0, 0.22, edge) * Smoothstep(0.08, 0.36, fx) * Smoothstep(0.0, 0.32, ridge);
        double ribs = (rib * (0.72 + 0.28 * branch) - 0.32) * _subRidgeWeight * flank;
        double relief = Lerp(0.80, 1.06, steepSide);
        // Macro alpine province multiplier: foothills stay ~0.82x while deep mountain chains soar up to ~1.28x (38-55m peaks)
        double provinceBoost = Lerp(0.76, 1.28, Smoothstep(-0.18, 0.52, regN));
        double height = Math.Max(0.0, backbone + crown + ribs) * _mountainHeightAmp * spur * relief * provinceBoost;

        // Structural scarp vs dip-slope asymmetry: concentrate cliffs on the scarp flank while
        // keeping the opposite dip-slope, ridge crest (edge->0), and saddles as continuous walkable routes.
        // Fade at edge->0 and fx->0 so the Voronoi site switch at the watershed stays C1-continuous.
        double strikeAngle = regN * 2.2 + 0.65;
        double scarpFace = Smoothstep(-0.08, 0.42, Math.Cos(theta - strikeAngle))
            * Smoothstep(0.0, 0.22, edge) * Smoothstep(0.08, 0.30, fx);
        double saddleClear = 1.0 - 0.85 * saddle;
        double scarpStrength = scarpFace * saddleClear * Lerp(0.55, 1.0, cliffSide);
        double bandStrength = scarpStrength * Smoothstep(0.18, 0.48, spur);
        if (bandStrength > 0.001 && height > 4.0)
        {
            double band1H = 9.5 + regN * 2.4;
            double band2H = 21.0 + regN * 2.6;
            double lower = StrataStep(height, band1H, 1.45, 3.40 * bandStrength);
            double upper = StrataStep(height, band2H, 1.35, 3.00 * bandStrength * Smoothstep(0.25, 0.72, scarpStrength));
            height += lower + upper;
        }

        double mainLine = (1.0 - Smoothstep(0.015, 0.115, edge)) * (1.0 - 0.68 * saddle);
        double subLine = Smoothstep(0.60, 0.98, rib) * flank * 0.74;
        outH = height;
        outCrest = Math.Max(mainLine, subLine) * Smoothstep(0.22, 0.55, spur);
        outSpur = spur;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double PlainHeight(WorkerState st, double wx, double wy)
        => 3.10 + (0.5 + 0.5 * st.DetailNoise.GetNoise2D((float)wx, (float)wy)) * 1.65;

    private double BaseUpland(WorkerState st, double wx, double wy)
    {
        double spawnDistSq = wx * wx + wy * wy;
        double spawnBasin = 1.0;
        if (spawnDistSq < 152.0 * 152.0)
            spawnBasin = Smoothstep(72.0, 148.0, Math.Sqrt(spawnDistSq));

        double regN = st.RegionNoise.GetNoise2D((float)wx, (float)wy);
        double passN = st.PassNoise.GetNoise2D((float)wx, (float)wy);
        double steepSide = Smoothstep(-0.22, 0.16, passN);
        double cliffSide = Smoothstep(-0.05, 0.24, passN);

        double warpAmp = Lerp(24.0, 34.0, steepSide);
        double warpX = st.WarpNoise.GetNoise2D((float)wx, (float)wy);
        double warpY = st.WarpNoise.GetNoise2D((float)(wx + 241.0), (float)(wy - 173.0));
        double wxW = wx + warpX * warpAmp;
        double wyW = wy + warpY * warpAmp;

        // Macro province partitioning:
        //   regN < -0.10 -> open fertile plains & river basins (wide maneuvering, villages & fortresses)
        //   -0.10..0.22  -> wooded foothills & tactical ridge passes
        //   regN >  0.22 -> sweeping continuous mountain ranges (linked massifs with towering peaks & passes)
        double mountainProvince = Smoothstep(-0.18, 0.46, regN);
        double eRaw = Math.Clamp(
            0.34 + 0.56 * st.ErosionNoise.GetNoise2D((float)wxW, (float)wyW) + 0.46 * mountainProvince,
            0.0, 1.0);
        double eLo = Lerp(0.46, 0.26, mountainProvince);
        double eHi = Lerp(0.94, 0.72, mountainProvince);
        double massif = Smoothstep(eLo, eHi, eRaw) * spawnBasin;
        // Continuous highland plateau bench inside deep mountain provinces so ridges connect into sweeping ranges
        double rangeBench = Smoothstep(0.42, 0.88, mountainProvince) * Smoothstep(0.28, 0.74, eRaw) * spawnBasin * 6.5;

        st.ProfileX = 0.0; st.ProfileY = 0.0; st.ProfileZ = 0.0;
        double lift = rangeBench;
        if (massif > 0.08)
        {
            RidgeProfile(st, wx, wy, massif, spawnBasin, steepSide, cliffSide, regN, warpX, warpY,
                out st.ProfileX, out st.ProfileY, out st.ProfileZ);
            lift = st.ProfileX + rangeBench;
            st.ProfileX = lift;
        }
        return PlainHeight(st, wx, wy) + lift;
    }

    private static int FindLandformSite(LandformSiteData[] sites, double wx, double wy)
    {
        if (sites.Length == 0 || wx * wx + wy * wy < (LandformMinOrigin - LandformRadius) * (LandformMinOrigin - LandformRadius))
            return -1;
        int cellX = (int)Math.Floor(wx / LandformCell);
        int cellY = (int)Math.Floor(wy / LandformCell);
        for (int i = 0; i < sites.Length; i++)
        {
            ref readonly var s = ref sites[i];
            if (s.CellX == cellX && s.CellY == cellY)
            {
                double dx = wx - s.CenterX;
                double dy = wy - s.CenterY;
                if (dx * dx + dy * dy < LandformRadius * LandformRadius)
                    return i;
                return -1;
            }
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SiteLocal(in LandformSiteData s, double wx, double wy, out double lx, out double ly)
    {
        double dx = wx - s.CenterX;
        double dy = wy - s.CenterY;
        // axis.orthogonal() in Godot 2D is (axis.y, -axis.x)
        lx = s.AxisY * dx - s.AxisX * dy;
        ly = s.AxisX * dx + s.AxisY * dy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SiteChannel(in LandformSiteData s, double y)
        => 7.5 * Math.Sin(0.042 * y + s.Phase) + 2.1 * Math.Sin(0.089 * y - s.Phase);

    private static void SiteTrailSample(in LandformSiteData s, double px, double py, out double outDist, out double outGrade)
    {
        int row = (int)Math.Floor((py + 112.0) / 8.0);
        if (s.TrailRows == null || row < 0 || row >= s.TrailRows.Length)
        {
            outDist = 10.0; outGrade = 0.0;
            return;
        }
        double best = 100.0;
        double grade = 0.0;
        int[] indices = s.TrailRows[row];
        for (int k = 0; k < indices.Length; k++)
        {
            int idx = indices[k];
            Vector3 a = s.Trail[idx - 1];
            Vector3 b = s.Trail[idx];
            double abx = b.X - a.X;
            double aby = b.Y - a.Y;
            double apx = px - a.X;
            double apy = py - a.Y;
            double t = Math.Clamp((apx * abx + apy * aby) / (abx * abx + aby * aby), 0.0, 1.0);
            double rx = apx - t * abx;
            double ry = apy - t * aby;
            double distSq = rx * rx + ry * ry;
            if (distSq < best)
            {
                best = distSq;
                grade = Lerp(a.Z, b.Z, t);
            }
        }
        outDist = Math.Sqrt(best);
        outGrade = grade;
    }

    private static double SiteRouteDistance(in LandformSiteData s, double lx, double ly)
    {
        if (s.Kind == 1) return double.PositiveInfinity; // summit
        if (s.Kind == 2) // switchback
        {
            SiteTrailSample(in s, lx, ly, out double d, out _);
            return d;
        }
        if (s.Kind == 3 && ly > 0.0) // mesa
        {
            double cx = SiteChannel(in s, 0.0);
            double dx = lx - cx;
            return Math.Sqrt(dx * dx + ly * ly);
        }
        return Math.Abs(lx - SiteChannel(in s, ly));
    }

    private static void SiteProfile(in LandformSiteData s, double x, double y, double radius, double grain,
        out double outLift, out double outCrest, out double outEdge)
    {
        double ch = SiteChannel(in s, y);
        double d = Math.Abs(x - ch);
        double grainM = grain * 5.0;
        double edge = 1.0 - Smoothstep(94.0, LandformRadius, radius);
        double lift = 0.0;
        double crest = 0.0;
        double angle = Math.Atan2(y, x);
        double radial = Math.Sqrt((x * s.Stretch) * (x * s.Stretch) + y * y) + grainM;

        switch (s.Kind)
        {
            case 0: // gorge
            {
                double gap = 6.0 + 1.6 * Math.Sin(y * 0.072 + s.Phase) + 0.045 * Math.Abs(y);
                double wall = Smoothstep(gap, gap + 10.0 + grainM * 0.5, d);
                double diff = x - ch;
                double bank = diff > 0.0 ? 1.0 : (diff < 0.0 ? -1.0 : 0.0);
                double lip = d - gap - 16.0 - grainM - 4.5 * Math.Sin(0.058 * y + s.Phase + bank);
                double shoulder = 1.0 - Smoothstep(0.0, 57.0 + 12.0 * bank, Math.Abs(lip));
                double ends = 1.0 - Smoothstep(47.0, 104.0, Math.Abs(y + 12.0 * bank) + grainM);
                lift = wall * ends * shoulder * (0.76 + grain * 0.27 + 0.12 * Math.Sin(0.074 * y + bank * s.Phase));
                crest = ends * (1.0 - Smoothstep(0.0, 4.0, Math.Abs(lip)));
                break;
            }
            case 1: // summit
            {
                double lobes = 3.0 * angle + s.Phase + 0.017 * radius + grain * 0.55;
                double rib = 1.0 - Math.Abs(Math.Sin(lobes * 0.5));
                double spur = rib * (0.76 + 0.24 * Math.Sin(angle + s.Phase));
                double r = radial - radius * (0.33 * spur + 0.09 * Math.Cos(5.0 * angle + s.Phase));
                lift = Math.Pow(Math.Max(0.0, 1.0 - Math.Max(0.0, r) / 78.0), 1.75) * 1.64;
                crest = Smoothstep(0.70, 0.99, rib) * Smoothstep(0.10, 0.55, lift);
                break;
            }
            case 2: // switchback
            {
                double slope = Smoothstep(-85.0, 59.0, y + grainM);
                double ledges = 0.0;
                for (int i = 0; i < 4; i++)
                {
                    double dy = y + 45.0 - 24.7 * i + 1.7 * Math.Sin(s.Phase + x * 0.075 + i) + grainM * 0.5;
                    ledges += 0.21 * Smoothstep(-1.7, 1.7, dy);
                }
                ledges += 0.16 * slope;
                slope = Lerp(slope, ledges, 0.85 * (1.0 - Smoothstep(18.0, 43.0, Math.Abs(x))));
                double side = 1.0 - Smoothstep(22.0, 80.0, Math.Abs(x + grainM + 9.0 * Math.Sin(s.Phase + y * 0.055)));
                double back = 1.0 - Smoothstep(64.0, 99.0, y + grainM + 0.011 * x * x);
                lift = slope * side * back * (1.0 + grain * 0.15);
                if (Math.Abs(x) < 54.0)
                {
                    SiteTrailSample(in s, x, y, out double rDist, out double rGrade);
                    double track = 1.0 - Smoothstep(4.0, 7.5, rDist);
                    lift = Lerp(lift, rGrade, track);
                }
                break;
            }
            case 3: // mesa
            {
                double rim = radial + 6.0 * Math.Sin(3.0 * angle + s.Phase) + 3.0 * Math.Sin(5.0 * angle - s.Phase);
                double cap = 1.0 - Smoothstep(39.0, 52.0, rim);
                lift = cap * 0.63 + 0.37 * (1.0 - Smoothstep(40.0, 89.0, rim));
                double entry = (1.0 - Smoothstep(6.0, 22.0, d)) * (1.0 - Smoothstep(-25.0, -13.0, y));
                lift = Lerp(lift, Smoothstep(-88.0, -14.0, y), entry);
                crest = (1.0 - entry) * (1.0 - Smoothstep(0.0, 4.0, Math.Abs(rim - 39.0)));
                break;
            }
            case 4: // pass
            {
                double ridge = y - 11.0 * Math.Sin(x * 0.046 + s.Phase) - grainM;
                double flank = Math.Max(0.0, 1.0 - Math.Abs(ridge) / 67.0);
                double cols = Smoothstep(5.5, 38.0, d);
                lift = Lerp(0.26 * (1.0 - Smoothstep(0.0, 83.0, Math.Abs(y))),
                    flank * (1.08 + grain * 0.30 + 0.14 * Math.Sin(x * 0.085)), cols);
                crest = cols * (1.0 - Smoothstep(0.0, 5.0, Math.Abs(ridge)));
                break;
            }
            case 5: // basin
            {
                double rim = radial - 61.0 + 7.0 * Math.Sin(3.0 * angle + s.Phase) + 4.0 * Math.Cos(5.0 * angle);
                double rimMask = Smoothstep(5.0, 21.0, d);
                lift = (1.0 - Smoothstep(0.0, 31.0, Math.Abs(rim))) * rimMask * (0.75 + 0.15 * Math.Sin(4.0 * angle) + grain * 0.30);
                crest = rimMask * (1.0 - Smoothstep(0.0, 4.0, Math.Abs(rim)));
                break;
            }
        }

        double core = radial;
        if (s.Kind == 5) core -= 39.0;
        else if (s.Kind == 2) core = Math.Max(Math.Abs(x) + grainM - 12.0, Math.Abs(y) - 62.0);
        else if (s.Kind != 1) core = Math.Min(radial, d + grainM);
        edge *= 1.0 - Smoothstep(30.0, 85.0, core) * (1.0 - Smoothstep(0.0, 0.68, lift));
        outLift = Math.Max(0.0, lift) * s.Relief;
        outCrest = crest;
        outEdge = edge;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double FacetHash01(int ix, int iz, int salt)
    {
        uint h = (uint)(ix * 374761393) ^ (uint)(iz * 668265263) ^ (uint)(salt * 1442695041);
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return (h & 0x00FFFFFFu) * (1.0 / 16777216.0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FacetLatticePos(int ix, int iz, out double wx, out double wz)
    {
        double rowShift = (iz & 1) != 0 ? (FacetStepX * 0.5) : 0.0;
        double jx = (FacetHash01(ix, iz, _seed ^ 101) - 0.5) * (2.0 * FacetJitterFrac * FacetStepX);
        double jz = (FacetHash01(ix, iz, _seed ^ 211) - 0.5) * (2.0 * FacetJitterFrac * FacetStepZ);
        wx = ix * FacetStepX + rowShift + jx;
        wz = iz * FacetStepZ + jz;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryBarycentric(
        double px, double pz,
        double ax, double az,
        double bx, double bz,
        double cx, double cz,
        out double u, out double v, out double w)
    {
        double v0x = bx - ax, v0z = bz - az;
        double v1x = cx - ax, v1z = cz - az;
        double v2x = px - ax, v2z = pz - az;
        double denom = v0x * v1z - v1x * v0z;
        if (Math.Abs(denom) < 1e-9)
        {
            u = v = w = 0.0;
            return false;
        }
        double inv = 1.0 / denom;
        v = (v2x * v1z - v1x * v2z) * inv;
        w = (v0x * v2z - v2x * v0z) * inv;
        u = 1.0 - v - w;
        return u >= -1e-4 && v >= -1e-4 && w >= -1e-4;
    }

    // Keyed on doubled lattice coords: macro vertices use (2*ix, 2*iz), edge midpoints use (ixA+ixB, izA+izB)
    private double EvalChiselVertexHeight(WorkerState st, int keyX, int keyZ, double vx, double vz, LandformSiteData[] sites)
    {
        int slot = ((keyX * 73856093) ^ (keyZ * 19349663)) & (FacetCacheSize - 1);
        int stamp = st.FacetCacheStamp;
        if (stamp != 0 && st.FacetStamp[slot] == stamp && st.FacetKeyX[slot] == keyX && st.FacetKeyZ[slot] == keyZ)
            return st.FacetValH[slot];

        double rawH = SampleUpland(st, vx, vz, sites);
        double outH = rawH;
        if (rawH > 6.0)
        {
            double rockW = Smoothstep(6.0, 11.2, rawH);
            // Grand geological strata shelves + subtle crag breaks (replaces concentric contour rings)
            double warp = Math.Sin(vx * 0.032 + vz * 0.021) * 1.65 + Math.Cos(vx * 0.019 - vz * 0.037) * 1.15;
            double tilt = vx * 0.030 - vz * 0.020;
            const double strataStep = 6.2;
            double phase = (rawH + tilt + warp) / strataStep;
            double floorP = Math.Floor(phase);
            double fracP = phase - floorP;
            double bench = Smoothstep(0.18, 0.82, fracP);
            bench = bench * bench * (0.35 + 0.65 * bench);
            double tieredH = (floorP + bench) * strataStep - tilt - warp;
            double cragOffset = (FacetHash01(keyX, keyZ, _seed ^ 307) - 0.5) * 0.72;
            double delta = Math.Clamp((tieredH - rawH) + cragOffset, -1.15, 1.25);
            outH = rawH + delta * rockW;
        }

        if (stamp != 0)
        {
            st.FacetStamp[slot] = stamp;
            st.FacetKeyX[slot] = keyX;
            st.FacetKeyZ[slot] = keyZ;
            st.FacetValH[slot] = outH;
        }
        return outH;
    }

    // Shared edge midpoint height: when sub-facets have similar direction (|hDetail - hLinear| <= 0.95m),
    // snaps cleanly onto the macro plane so all 4 sub-triangles merge into ONE giant ~20.4m rock face!
    // Where ridges/cliffs bend sharply (deviation > 0.95m), subdivides cleanly into crisp ~10.2m sub-facets with zero cracks!
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double EvalAdaptiveEdgeMidHeight(
        WorkerState st,
        int ixP, int izP, double px, double pz, double hP,
        int ixQ, int izQ, double qx, double qz, double hQ,
        LandformSiteData[] sites)
    {
        double hLinear = 0.5 * (hP + hQ);
        double mx = 0.5 * (px + qx);
        double mz = 0.5 * (pz + qz);
        double hDetail = EvalChiselVertexHeight(st, ixP + ixQ, izP + izQ, mx, mz, sites);
        double dev = Math.Abs(hDetail - hLinear);
        if (dev <= 0.95) return hLinear;
        double splitW = Smoothstep(0.95, 2.55, dev);
        return Lerp(hLinear, hDetail, splitW);
    }

    private double EvalAdaptiveTriHeight(
        WorkerState st,
        double u, double v, double w,
        int ixA, int izA, double ax, double az,
        int ixB, int izB, double bx, double bz,
        int ixC, int izC, double cx, double cz,
        LandformSiteData[] sites)
    {
        double hA = EvalChiselVertexHeight(st, ixA * 2, izA * 2, ax, az, sites);
        double hB = EvalChiselVertexHeight(st, ixB * 2, izB * 2, bx, bz, sites);
        double hC = EvalChiselVertexHeight(st, ixC * 2, izC * 2, cx, cz, sites);

        double hMab = EvalAdaptiveEdgeMidHeight(st, ixA, izA, ax, az, hA, ixB, izB, bx, bz, hB, sites);
        double hMbc = EvalAdaptiveEdgeMidHeight(st, ixB, izB, bx, bz, hB, ixC, izC, cx, cz, hC, sites);
        double hMca = EvalAdaptiveEdgeMidHeight(st, ixC, izC, cx, cz, hC, ixA, izA, ax, az, hA, sites);

        // Exact 1-to-4 midpoint sub-triangle barycentric evaluation (zero T-junctions, 100% C0 continuous!)
        if (u >= 0.5)
        {
            double su = 2.0 * u - 1.0, sv = 2.0 * v, sw = 2.0 * w;
            return su * hA + sv * hMab + sw * hMca;
        }
        if (v >= 0.5)
        {
            double su = 2.0 * u, sv = 2.0 * v - 1.0, sw = 2.0 * w;
            return su * hMab + sv * hB + sw * hMbc;
        }
        if (w >= 0.5)
        {
            double su = 2.0 * u, sv = 2.0 * v, sw = 2.0 * w - 1.0;
            return su * hMca + sv * hMbc + sw * hC;
        }
        // Center sub-triangle (Mab, Mbc, Mca)
        double cu = 1.0 - 2.0 * w;
        double cv = 1.0 - 2.0 * u;
        double cw = 1.0 - 2.0 * v;
        return cu * hMab + cv * hMbc + cw * hMca;
    }

    private double SampleChiseledUpland(WorkerState st, double wx, double wz, LandformSiteData[] sites)
    {
        double savedPX = st.ProfileX, savedPY = st.ProfileY, savedPZ = st.ProfileZ;
        int iz0 = (int)Math.Floor(wz / FacetStepZ);
        int ix0 = (int)Math.Floor(wx / FacetStepX);

        double bestErr = double.PositiveInfinity;
        double bestH = 0.0;

        for (int dz = -1; dz <= 1; dz++)
        {
            int r0 = iz0 + dz;
            int r1 = r0 + 1;
            bool odd = (r0 & 1) != 0;
            for (int dx = -1; dx <= 1; dx++)
            {
                int c0 = ix0 + dx;
                int c1 = c0 + 1;

                FacetLatticePos(c0, r0, out double ax, out double az);
                FacetLatticePos(c1, r0, out double bx, out double bz);
                FacetLatticePos(c0, r1, out double cx, out double cz);
                FacetLatticePos(c1, r1, out double ex, out double ez);

                // Consistent hex triangulation diagonal based on row parity
                if (!odd)
                {
                    if (TryBarycentric(wx, wz, ax, az, bx, bz, cx, cz, out double u, out double v, out double w))
                    {
                        double h = EvalAdaptiveTriHeight(st, u, v, w, c0, r0, ax, az, c1, r0, bx, bz, c0, r1, cx, cz, sites);
                        st.ProfileX = savedPX; st.ProfileY = savedPY; st.ProfileZ = savedPZ;
                        return h;
                    }
                    if (TryBarycentric(wx, wz, bx, bz, ex, ez, cx, cz, out u, out v, out w))
                    {
                        double h = EvalAdaptiveTriHeight(st, u, v, w, c1, r0, bx, bz, c1, r1, ex, ez, c0, r1, cx, cz, sites);
                        st.ProfileX = savedPX; st.ProfileY = savedPY; st.ProfileZ = savedPZ;
                        return h;
                    }
                }
                else
                {
                    if (TryBarycentric(wx, wz, ax, az, bx, bz, ex, ez, out double u, out double v, out double w))
                    {
                        double h = EvalAdaptiveTriHeight(st, u, v, w, c0, r0, ax, az, c1, r0, bx, bz, c1, r1, ex, ez, sites);
                        st.ProfileX = savedPX; st.ProfileY = savedPY; st.ProfileZ = savedPZ;
                        return h;
                    }
                    if (TryBarycentric(wx, wz, ax, az, ex, ez, cx, cz, out u, out v, out w))
                    {
                        double h = EvalAdaptiveTriHeight(st, u, v, w, c0, r0, ax, az, c1, r1, ex, ez, c0, r1, cx, cz, sites);
                        st.ProfileX = savedPX; st.ProfileY = savedPY; st.ProfileZ = savedPZ;
                        return h;
                    }
                }

                // Fallback nearest vertex in case of extreme numerical boundary
                double dA = (wx - ax) * (wx - ax) + (wz - az) * (wz - az);
                if (dA < bestErr)
                {
                    bestErr = dA;
                    bestH = EvalChiselVertexHeight(st, c0 * 2, r0 * 2, ax, az, sites);
                }
            }
        }

        st.ProfileX = savedPX; st.ProfileY = savedPY; st.ProfileZ = savedPZ;
        return bestH;
    }

    private double SampleUpland(WorkerState st, double wx, double wy, LandformSiteData[] sites)
    {
        double native = BaseUpland(st, wx, wy);
        int siteIdx = FindLandformSite(sites, wx, wy);
        if (siteIdx < 0)
            return native;
        ref readonly var site = ref sites[siteIdx];
        SiteLocal(in site, wx, wy, out double lx, out double ly);
        double radius = Math.Sqrt(lx * lx + ly * ly);
        double grain = st.GullyNoise.GetNoise2D((float)wx, (float)wy);
        SiteProfile(in site, lx, ly, radius, grain, out double featX, out double featY, out double featZ);
        if (featZ <= 0.0001) return native;

        double plainH = PlainHeight(st, wx, wy);
        double floorH = native - st.ProfileX;
        double ch = SiteChannel(in site, ly);
        double d = Math.Abs(lx - ch);
        double resultH;

        // Geomorphological integration: gorges, passes & basins CARVE naturally into the existing
        // mountain range rather than stamping standalone circular blobs onto flat plains!
        if (site.Kind == 0) // Mountain Gorge (embedded inside deep mountains)
        {
            double gap = 7.5 + 1.8 * Math.Sin(ly * 0.062 + site.Phase) + 0.035 * Math.Abs(ly);
            double ends = 1.0 - Smoothstep(58.0, 114.0, Math.Abs(ly) + grain * 5.0);
            double floorCut = (1.0 - Smoothstep(gap, gap + 14.0, d)) * ends;
            double gorgeFloorH = plainH + 2.4 + 0.8 * (0.5 + 0.5 * grain);
            // Outer shoulders merge smoothly into surrounding mountain massif (never dropping below native!)
            double rimH = Math.Max(native, plainH + featX);
            resultH = Lerp(native, Lerp(rimH, Math.Min(native, gorgeFloorH), floorCut), featZ);
        }
        else if (site.Kind == 4) // Mountain Pass (saddle cut through mountain ridge)
        {
            double ends = 1.0 - Smoothstep(56.0, 108.0, Math.Abs(ly) + grain * 4.5);
            double saddleCut = (1.0 - Smoothstep(8.0, 26.0, d)) * ends;
            double passFloorH = plainH + 4.8 * (1.0 - Smoothstep(0.0, 82.0, Math.Abs(ly))) + 1.2;
            double buttressH = Math.Max(native, plainH + featX);
            resultH = Lerp(native, Lerp(buttressH, Math.Min(native, passFloorH), saddleCut), featZ);
        }
        else if (site.Kind == 5) // Enclosed Mountain Basin (sheltered valley + 2 entry gaps)
        {
            double bowl = 1.0 - Smoothstep(36.0, 56.0, radius + grain * 5.0);
            double entryCut = (1.0 - Smoothstep(7.5, 20.0, d)) * (1.0 - Smoothstep(68.0, 112.0, Math.Abs(ly)));
            double interiorCut = Math.Max(bowl, entryCut);
            double basinFloorH = plainH + 1.6 + 0.5 * (0.5 + 0.5 * grain);
            double rimH = Math.Max(native, plainH + featX);
            resultH = Lerp(native, Lerp(rimH, Math.Min(native, basinFloorH), interiorCut), featZ);
        }
        else if (site.Kind == 3) // Foothill Tactical Single-Ramp Mesa (3 cliff sides + 1 smooth ramp)
        {
            double rampCut = (1.0 - Smoothstep(6.5, 22.0, d)) * (1.0 - Smoothstep(-22.0, -8.0, ly));
            double mesaH = plainH + featX;
            double blended = rampCut > 0.05 ? Lerp(Math.Max(native, mesaH), mesaH, rampCut) : Math.Max(native, mesaH);
            resultH = Lerp(native, blended, featZ);
        }
        else // Alpine Summit: seamlessly adds prominent peak onto native mountain
        {
            resultH = Lerp(native, Math.Max(native, floorH + featX), featZ);
        }

        double lift = Math.Max(0.0, resultH - floorH);
        double exposed = Smoothstep(0.6, 6.5, lift);
        st.ProfileX = lift;
        st.ProfileY = Lerp(st.ProfileY, featY * exposed, featZ);
        st.ProfileZ = Lerp(st.ProfileZ, exposed, featZ);
        return resultH;
    }

    private static double EvalLakeSdf(float[] flatLakes, double wx, double wy,
        out double outSurfH, out double outDepth, out double outMaxR)
    {
        outSurfH = OutletBaseH;
        outDepth = 2.2;
        outMaxR = 24.0;
        if (flatLakes == null || flatLakes.Length < LakeStride) return 999.0;

        double bestSdf = 999.0;
        for (int i = 0; i < flatLakes.Length; i += LakeStride)
        {
            double cx = flatLakes[i];
            double cy = flatLakes[i + 1];
            double maxR = flatLakes[i + 4];
            double dx = wx - cx;
            double dy = wy - cy;
            double bound = maxR + 40.0;
            if (Math.Abs(dx) > bound || Math.Abs(dy) > bound) continue;

            double dist = Math.Sqrt(dx * dx + dy * dy);
            double ang = Math.Atan2(dy, dx);
            if (ang < 0.0) ang += Math.Tau;
            double secF = ang * (8.0 / Math.Tau);
            int s0 = ((int)Math.Floor(secF)) & 7;
            int s1 = (s0 + 1) & 7;
            double t = secF - Math.Floor(secF);
            // Smoothstep interpolation between 8 polar contour radii for organic natural shoreline
            double st = t * t * (3.0 - 2.0 * t);
            double rTheta = flatLakes[i + 5 + s0] * (1.0 - st) + flatLakes[i + 5 + s1] * st;
            double sdf = dist - rTheta;
            if (sdf < bestSdf)
            {
                bestSdf = sdf;
                outSurfH = flatLakes[i + 2];
                outDepth = flatLakes[i + 3];
                outMaxR = maxR;
            }
        }
        return bestSdf;
    }

    private void EvalNaturalInto(WorkerState st, double wx, double wy, float[] flatSegs, float[] flatLakes, LandformSiteData[] sites,
        bool renderProfile, double[] outBuf)
    {
        double riverDist = 999.0;
        double riverHw = 3.0;
        double minSdf = 999.0;
        double mergedSdf = 999.0;
        double rawSurfH = OutletBaseH;
        double fx = 0.0, fy = 0.0;
        double fordT = 0.0;
        double dominantSlope = 0.004;
        double vExpSum = 0.0, valleyWidthSum = 0.0, valleySurfaceSum = 0.0;
        if (renderProfile) { st.RenderCrossX = 0.0; st.RenderCrossY = 0.0; }

        int flen = flatSegs != null ? flatSegs.Length : 0;
        if (flen > 0)
        {
            int candCnt = 0;
            double margin = 128.0;
            for (int i = 0; i < flen; i += SegStride)
            {
                if (wx < flatSegs[i + 13] - margin || wx > flatSegs[i + 14] + margin ||
                    wy < flatSegs[i + 15] - margin || wy > flatSegs[i + 16] + margin)
                    continue;

                double ax = flatSegs[i];
                double ay = flatSegs[i + 1];
                double abx = flatSegs[i + 2];
                double aby = flatSegs[i + 3];
                double t = Math.Clamp(((wx - ax) * abx + (wy - ay) * aby) * flatSegs[i + 4], 0.0, 1.0);
                double qx = ax + abx * t;
                double qy = ay + aby * t;
                double dx = wx - qx;
                double dy = wy - qy;
                double dSq = dx * dx + dy * dy;
                if (dSq > margin * margin) continue;

                double d = Math.Sqrt(dSq);
                double hw = flatSegs[i + 7] + (flatSegs[i + 8] - flatSegs[i + 7]) * t;
                double edgeD = d - hw;

                if (edgeD < minSdf || edgeD < 78.0)
                {
                    double sh = flatSegs[i + 9] + (flatSegs[i + 10] - flatSegs[i + 9]) * t;
                    double ft = flatSegs[i + 11] + (flatSegs[i + 12] - flatSegs[i + 11]) * t;
                    if (edgeD < minSdf)
                    {
                        minSdf = edgeD;
                        riverDist = d;
                        margin = Math.Min(Math.Max(minSdf + hw + 26.0, 88.0), 128.0);
                    }
                    if (edgeD < 78.0)
                    {
                        double effD = Math.Max(0.0, edgeD + Math.Min(hw, 12.0));
                        double vw = (1.0 - Smoothstep(62.0, 88.0, effD)) * Math.Exp(-effD * (1.0 / 16.0));
                        vExpSum += vw;
                        valleyWidthSum += Math.Min(hw, 17.0) * vw;
                        valleySurfaceSum += sh * vw;
                    }
                    if (edgeD < 34.0)
                    {
                        st.EnsureCandCap(candCnt + 1);
                        st.CSdf[candCnt] = edgeD;
                        st.CHw[candCnt] = hw;
                        st.CSh[candCnt] = sh;
                        st.CFt[candCnt] = ft;
                        st.CFx[candCnt] = flatSegs[i + 5];
                        st.CFy[candCnt] = flatSegs[i + 6];
                        st.CQx[candCnt] = qx;
                        st.CQy[candCnt] = qy;
                        st.CSlope[candCnt] = flatSegs[i + MacroHydrology.SegSlopeOffset];
                        st.CBendBias[candCnt] = Lerp(flatSegs[i + SegBiasStart], flatSegs[i + SegBiasStart + 1], t);
                        candCnt++;
                    }
                }
            }

            // Hard union min(edgeD) for rivers: completely eliminates premature pre-confluence ponding / ballooning!
            mergedSdf = minSdf;
            if (candCnt > 0 && minSdf < RiverAttributeLimitM)
            {
                double wSum = 0.0, hwSum = 0.0, fordSum = 0.0, surfSum = 0.0, fxSum = 0.0, fySum = 0.0, slopeSum = 0.0;
                double signedUSum = 0.0, biasSum = 0.0;
                // Ultra-crisp softmax temperature (0.30m) so every river segment preserves its EXACT monotone
                // planned water surface elevation & flow direction with zero cross-bleed from nearby streams!
                const double invBlendTemp = 1.0 / 0.30;

                for (int k = 0; k < candCnt; k++)
                {
                    double sSdf = st.CSdf[k];
                    double delta = Math.Max(0.0, sSdf - minSdf);
                    if (delta > 10.0) continue;
                    double w = Math.Exp(-delta * invBlendTemp);
                    wSum += w;
                    hwSum += st.CHw[k] * w;
                    fordSum += st.CFt[k] * w;
                    surfSum += st.CSh[k] * w;
                    fxSum += st.CFx[k] * w;
                    fySum += st.CFy[k] * w;
                    slopeSum += st.CSlope[k] * w;
                    double signedDist = (wy - st.CQy[k]) * st.CFx[k] - (wx - st.CQx[k]) * st.CFy[k];
                    signedUSum += Math.Clamp(signedDist / Math.Max(st.CHw[k], 1.1), -1.2, 1.2) * w;
                    biasSum += st.CBendBias[k] * w;
                }

                if (wSum > 1e-6)
                {
                    double invW = 1.0 / wSum;
                    riverHw = hwSum * invW;
                    fordT = Math.Clamp(fordSum * invW, 0.0, 1.0);
                    rawSurfH = surfSum * invW;
                    dominantSlope = slopeSum * invW;
                    double shoreFade = 1.0 - Smoothstep(14.0, RiverExtrapolateM, mergedSdf);
                    double fordFade = 1.0 - Smoothstep(0.65, 0.95, fordT);
                    st.RenderCrossX = signedUSum * invW * shoreFade;
                    st.RenderCrossY = biasSum * invW * fordFade * shoreFade;
                    double fl = Math.Sqrt(fxSum * fxSum + fySum * fySum);
                    if (fl > 0.001)
                    {
                        fx = fxSum / fl;
                        fy = fySum / fl;
                    }
                }
            }
        }

        // Evaluate dedicated mirror-flat lakes (0.000m internal surface variance, 0.0 flow inside lake!)
        double lakeSdf = EvalLakeSdf(flatLakes, wx, wy, out double lakeSurfH, out double lakeDepth, out double lakeMaxR);
        bool inLake = lakeSdf < 0.0;
        double effectiveSdf = mergedSdf;
        if (lakeSdf < effectiveSdf)
            effectiveSdf = lakeSdf;

        double riverSdf = Math.Clamp(effectiveSdf, -RiverSdfClampM, RiverSdfClampM);
        riverDist = Math.Max(0.0, effectiveSdf + (lakeSdf < mergedSdf ? lakeMaxR : riverHw));

        // 5-tier hydraulic channel depth (Tier 1 creek: 0.44..0.58m -> Tier 5 grand river: 2.2..2.85m)
        double tierDepth;
        if (riverHw <= 1.80)
            tierDepth = Lerp(0.44, 0.56, Smoothstep(1.40, 1.80, riverHw));
        else if (riverHw <= 3.0)
            tierDepth = Lerp(0.56, 0.92, (riverHw - 1.80) / 1.20);
        else if (riverHw <= 6.0)
            tierDepth = Lerp(0.95, 1.48, (riverHw - 3.0) / 3.0);
        else if (riverHw <= 11.0)
            tierDepth = Lerp(1.50, 2.20, (riverHw - 6.0) / 5.0);
        else
            tierDepth = Lerp(2.20, 2.85, Math.Clamp((riverHw - 11.0) / 6.0, 0.0, 1.0));

        double poolVar = st.DetailNoise.GetNoise2D((float)(wx * 0.45), (float)(wy * 0.45)) * 0.10;
        double channelDepth = Math.Clamp(Lerp(tierDepth + poolVar, FordChannelDepth, fordT), 0.28, 3.0);

        bool extrapValid = effectiveSdf < RiverExtrapolateM;
        double haloFx = (extrapValid && !inLake) ? fx : 0.0;
        double haloFy = (extrapValid && !inLake) ? fy : 0.0;
        double haloHw = extrapValid ? (lakeSdf < mergedSdf ? lakeMaxR : riverHw) : 3.0;
        double haloCd = extrapValid ? (inLake ? lakeDepth : channelDepth) : 1.20;

        double valleyBlend = Smoothstep(RiverSdfClampM, RiverAttributeLimitM, Math.Min(minSdf, lakeSdf));
        double valleyHw = lakeSdf < mergedSdf ? Math.Min(lakeMaxR, 14.0) : riverHw;
        double valleySurface = lakeSdf < mergedSdf ? lakeSurfH : rawSurfH;
        if (lakeSdf >= mergedSdf && valleyBlend > 0.0 && vExpSum > 1e-6)
        {
            valleyHw = Lerp(riverHw, valleyWidthSum / vExpSum, valleyBlend);
            valleySurface = Lerp(rawSurfH, valleySurfaceSum / vExpSum, valleyBlend);
        }

        // Authoritative terrain baseline: attenuate strategic LandformSite near rivers/lakes so landforms
        // NEVER undercut planned water elevations!
        double baseUplandH = BaseUpland(st, wx, wy);
        double smoothUplandH = baseUplandH;
        if (sites != null && sites.Length > 0)
        {
            double landformClear = Smoothstep(valleyHw + 4.0, valleyHw + 24.0, Math.Max(0.0, effectiveSdf + valleyHw));
            if (landformClear > 0.001)
            {
                double lfH = SampleUpland(st, wx, wy, sites);
                smoothUplandH = Lerp(baseUplandH, lfH, landformClear);
            }
        }

        // AUTHORITATIVE WATER SURFACE ELEVATION (Stage 1 P0 core invariant):
        //   - Inside lakes: EXACT flat lakeSurfH (0.000m variance!)
        //   - Inside rivers & immediate banks (effectiveSdf <= 3.5): EXACT monotone planned valleySurface
        //     (NEVER clamped downward by smoothUplandH -> ZERO uphill reversals!)
        //   - Far outside valleys: smoothly fade toward OutletBaseH (dry land only).
        double surfH;
        if (inLake)
        {
            surfH = lakeSurfH;
        }
        else if (effectiveSdf <= 3.5)
        {
            surfH = valleySurface;
        }
        else
        {
            double farFade = Smoothstep(18.0, 56.0, effectiveSdf);
            surfH = Lerp(valleySurface, Math.Min(valleySurface, Math.Max(OutletBaseH, smoothUplandH - RiverBankFreeboard)), farFade);
        }

        // TIER-ADAPTIVE MOUNTAIN-HUGGING VALLEY CARVING (eliminates 40m flat bulldozer trenches!):
        //   - Tier 1 mountain creeks (hw 1.1..1.6m): tiny 0.55m shoulder + 2.8..4.5m V-notch -> flows directly
        //     down steep mountain slopes without flattening the mountainside!
        //   - Tier 2..3 canyon streams (hw 1.6..6m): crisp rocky canyon walls (4..11m)
        //   - Tier 4..5 grand rivers (hw 6..17m): natural alluvial valleys (11..24m) on plains
        double mtnAboveRiver = Math.Max(0.0, smoothUplandH - surfH);
        double isMountainReach = Smoothstep(2.5, 11.0, mtnAboveRiver);
        double tierFrac = Smoothstep(1.25, 10.5, valleyHw);

        double shoulderM = Lerp(1.25, Lerp(4.8, 2.0, isMountainReach), tierFrac);
        double valleyCarveSpan = Lerp(
            Lerp(4.2, 4.4, isMountainReach),     // Tier 1 creek: crisp 4.2~4.4m V-notch (clean 2-cell bank transition, zero cliff clipping!)
            Lerp(22.0, 10.5, isMountainReach),   // Tier 5 grand river: 10.5m gorge / 22m alluvial valley
            tierFrac);
        if (lakeSdf < mergedSdf)
        {
            shoulderM = 1.4;
            valleyCarveSpan = Lerp(10.0, 5.5, isMountainReach);
        }

        double bankEdgeT = Smoothstep(0.0, Math.Max(0.8, shoulderM + valleyCarveSpan), Math.Max(0.0, effectiveSdf));
        double chiselClear = Smoothstep(0.2, 2.4, effectiveSdf);

        // Preserve razor-sharp chiseled rock facets right up to mountain creek & canyon banks!
        double uplandH = smoothUplandH;
        if (smoothUplandH > 6.0 && chiselClear > 0.001)
        {
            double chiselW = Smoothstep(6.2, 11.4, smoothUplandH) * chiselClear;
            if (chiselW > 0.001)
            {
                int routeSiteIdx = FindLandformSite(sites, wx, wy);
                if (routeSiteIdx >= 0 && sites[routeSiteIdx].HasRoute)
                {
                    ref readonly var rsite = ref sites[routeSiteIdx];
                    SiteLocal(in rsite, wx, wy, out double rlx, out double rly);
                    if (Math.Abs(rly) <= 102.0 && Math.Abs(rlx) <= 50.0)
                    {
                        double rd = SiteRouteDistance(in rsite, rlx, rly);
                        double passKeep = Lerp(Smoothstep(4.5, 11.5, rd), 1.0, Smoothstep(92.0, 102.0, Math.Abs(rly)));
                        chiselW *= passKeep;
                    }
                }
                if (chiselW > 0.001)
                {
                    double chiseledH = SampleChiseledUpland(st, wx, wy, sites);
                    uplandH = Lerp(smoothUplandH, chiseledH, chiselW);
                }
            }
        }

        if (renderProfile)
        {
            st.RenderMountainX = st.ProfileY * bankEdgeT;
            st.RenderMountainY = st.ProfileZ * bankEdgeT;
        }

        // River carves terrain (NEVER terrain overriding water!):
        //   - On banks (effectiveSdf >= 0): smooth rise from surfH -> bankH -> uplandH (gently raising any tiny dip
        //     right next to the waterline to bankH so water never spills over low noise dimples!)
        //   - Inside water (effectiveSdf < 0): carvedH = surfH - waterDepth strictly!
        double bankH = surfH + RiverBankFreeboard;
        double carvedH;
        double waterDepth = 0.0;
        if (effectiveSdf >= 0.0)
        {
            double shoreT = Smoothstep(0.0, Math.Max(0.65, shoulderM), effectiveSdf);
            double raisedUpland = Math.Max(bankH, uplandH);
            double naturalBlend = Smoothstep(shoulderM * 0.5, shoulderM + valleyCarveSpan, effectiveSdf);
            double targetLandH = Lerp(bankH, raisedUpland, naturalBlend);
            // Smoothly return to exact un-raised uplandH beyond the immediate levee zone
            double leveeFade = Smoothstep(shoulderM + 3.5, shoulderM + valleyCarveSpan + 6.0, effectiveSdf);
            targetLandH = Lerp(targetLandH, uplandH, leveeFade);
            carvedH = Lerp(surfH, targetLandH, shoreT);
            fx = 0.0; fy = 0.0;
        }
        else if (inLake)
        {
            double lDepth = EvalUProfileDepth(lakeSdf, Math.Min(lakeMaxR, 12.0), lakeDepth);
            double rDepth = mergedSdf < 0.0 ? EvalUProfileDepth(mergedSdf, riverHw, channelDepth) : 0.0;
            waterDepth = Math.Max(lDepth, rDepth);
            carvedH = lakeSurfH - waterDepth;
            fx = 0.0; fy = 0.0; // Strictly calm still water inside lakes!
        }
        else
        {
            // Stage 5 asymmetric river bend cross-section on Tier 3~5 bends:
            // Outer bend scours deeper & steeper; inner bend forms a translucent shallow sandbar/shoal!
            double bendStrength = Smoothstep(3.2, 7.5, riverHw) * (1.0 - Smoothstep(0.45, 0.85, fordT));
            double asym = Math.Clamp(st.RenderCrossX * st.RenderCrossY * 1.45, -0.42, 0.42) * bendStrength;
            double asymDepth = Math.Clamp(channelDepth * (1.0 + asym * (asym >= 0.0 ? 0.55 : 0.92)), 0.28, 3.05);
            waterDepth = EvalUProfileDepth(mergedSdf, riverHw, asymDepth);
            carvedH = surfH - waterDepth;

            // Stage 4 unified Manning-approximated flow speed (magnitude stored in WaterFlow):
            // Calm plain rivers ~0.70, brisk streams ~1.05, steep mountain waterfalls/rapids up to ~2.5!
            if (waterDepth > 0.01 && (fx * fx + fy * fy) > 1e-6)
            {
                double speedNorm = Math.Clamp(
                    0.45 + Math.Sqrt(Math.Max(0.001, dominantSlope) * 100.0) * Math.Pow(Math.Max(0.25, waterDepth), 0.35) * 0.55,
                    0.35, 2.50);
                fx *= speedNorm;
                fy *= speedNorm;
            }
        }

        double spawnDistSq = wx * wx + wy * wy;
        if (spawnDistSq < (SpawnSafeRadius + 14.0) * (SpawnSafeRadius + 14.0))
        {
            double spawnDist = Math.Sqrt(spawnDistSq);
            double safeT = 1.0 - Smoothstep(26.0, SpawnSafeRadius, spawnDist);
            if (safeT > 0.0)
            {
                double targetCampH = Math.Max(SpawnBaseHeight, surfH + RiverBankFreeboard + 0.5);
                carvedH = Lerp(carvedH, targetCampH, safeT);
            }
            double dryT = 1.0 - Smoothstep(32.0, SpawnSafeRadius + 8.0, spawnDist);
            if (dryT > 0.0)
            {
                waterDepth *= (1.0 - dryT);
                riverSdf = Lerp(riverSdf, Math.Max(riverSdf, 8.0), dryT);
                if (dryT > 0.5)
                {
                    riverDist = Math.Max(riverDist, 24.0);
                    if (waterDepth <= 0.01)
                        carvedH = Math.Max(carvedH, surfH + RiverBankFreeboard);
                }
            }
        }

        if (waterDepth <= 0.01)
        {
            waterDepth = 0.0;
            fx = 0.0; fy = 0.0;
        }

        outBuf[0] = Math.Max(0.0, carvedH);
        outBuf[1] = waterDepth;
        outBuf[2] = surfH;
        outBuf[3] = fordT;
        outBuf[4] = fx;
        outBuf[5] = fy;
        outBuf[6] = riverDist;
        outBuf[7] = haloHw;
        outBuf[8] = riverSdf;
        outBuf[9] = haloFx;
        outBuf[10] = haloFy;
        outBuf[11] = haloCd;
    }

    private static double DistSqToSegment(double px, double py, Vector2 a, Vector2 b)
    {
        double abx = b.X - a.X;
        double aby = b.Y - a.Y;
        double lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-12)
        {
            double dx0 = px - a.X, dy0 = py - a.Y;
            return dx0 * dx0 + dy0 * dy0;
        }
        double t = Math.Clamp(((px - a.X) * abx + (py - a.Y) * aby) / lenSq, 0.0, 1.0);
        double dx = px - (a.X + abx * t);
        double dy = py - (a.Y + aby * t);
        return dx * dx + dy * dy;
    }

    private static bool PointInPolygon(double px, double py, Vector2[] poly)
    {
        bool inside = false;
        int n = poly.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = poly[i].X, yi = poly[i].Y;
            double xj = poly[j].X, yj = poly[j].Y;
            bool intersect = ((yi > py) != (yj > py)) &&
                             (px < (xj - xi) * (py - yi) / (yj - yi) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }

    private static double LayoutDistance(double px, double py, in FortressSpecData spec)
    {
        Rect2 expanded = spec.LayoutBounds.Grow(32.0f);
        if (px < expanded.Position.X || py < expanded.Position.Y || px > expanded.End.X || py > expanded.End.Y)
            return 32.0;
        var poly = spec.WallPolygon;
        int n = poly.Length;
        double nearest = 32.0 * 32.0;
        for (int i = 0; i < n; i++)
        {
            double dSq = DistSqToSegment(px, py, poly[i], poly[(i + 1) % n]);
            if (dSq < nearest) nearest = dSq;
        }
        bool inside = px >= spec.LayoutBounds.Position.X && py >= spec.LayoutBounds.Position.Y &&
                      px <= spec.LayoutBounds.End.X && py <= spec.LayoutBounds.End.Y &&
                      PointInPolygon(px, py, poly);
        return Math.Sqrt(nearest) * (inside ? -1.0 : 1.0);
    }

    private static double PlateauSignedDist(double px, double py, in FortressSpecData spec)
    {
        double rx = px - spec.CenterX;
        double ry = py - spec.CenterY;
        if (spec.Rotation != 0.0)
        {
            double c = Math.Cos(-spec.Rotation);
            double s = Math.Sin(-spec.Rotation);
            double nx = rx * c - ry * s;
            double ny = rx * s + ry * c;
            rx = nx; ry = ny;
        }
        double hx = spec.Width * 0.5 + PlateauMarginM;
        double hy = spec.Height * 0.5 + PlateauMarginM;
        double dx = Math.Max(0.0, Math.Abs(rx) - hx);
        double dy = Math.Max(0.0, Math.Abs(ry) - hy);
        if (dx == 0.0 && dy == 0.0) return 0.0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double PlateauBlendFactor(double px, double py, in FortressSpecData spec)
    {
        double dist = PlateauSignedDist(px, py, in spec);
        if (dist <= 0.0) return 1.0;
        if (dist >= PlateauSkirtM) return 0.0;
        return 1.0 - Smoothstep(0.0, PlateauSkirtM, dist);
    }

    private static double ForestClearFactor(double px, double py, in FortressSpecData spec)
    {
        double dist = spec.HasLayout ? double.PositiveInfinity : PlateauSignedDist(px, py, in spec);
        const double inner = PlateauSkirtM + ForestClearExtraM * 0.5;
        const double outer = PlateauSkirtM + ForestClearExtraM;
        if (dist <= inner) return 1.0;
        var road = spec.ApproachRoad;
        if (road != null && road.Length >= 2)
        {
            Vector2 r0 = road[0], rLast = road[road.Length - 1];
            double minX = Math.Min(r0.X, rLast.X) - 12.0;
            double maxX = Math.Max(r0.X, rLast.X) + 12.0;
            double minY = Math.Min(r0.Y, rLast.Y) - 12.0;
            double maxY = Math.Max(r0.Y, rLast.Y) + 12.0;
            if (px >= minX && px <= maxX && py >= minY && py <= maxY)
            {
                for (int i = 1; i < road.Length; i++)
                {
                    if (DistSqToSegment(px, py, road[i - 1], road[i]) < 5.6 * 5.6)
                        return 1.0;
                }
            }
        }
        if (dist >= outer) return 0.0;
        return 1.0 - Smoothstep(inner, outer, dist);
    }

    private double EvalRawSlope(WorkerState st, double wx, double wy, float[] segs, float[] lakes, LandformSiteData[] sites)
    {
        EvalNaturalInto(st, wx + REps, wy, segs, lakes, sites, false, st.SlopeBuf); double hx1 = st.SlopeBuf[0];
        EvalNaturalInto(st, wx - REps, wy, segs, lakes, sites, false, st.SlopeBuf); double hx0 = st.SlopeBuf[0];
        EvalNaturalInto(st, wx, wy + REps, segs, lakes, sites, false, st.SlopeBuf); double hy1 = st.SlopeBuf[0];
        EvalNaturalInto(st, wx, wy - REps, segs, lakes, sites, false, st.SlopeBuf); double hy0 = st.SlopeBuf[0];
        double gx = (hx1 - hx0) * (0.5 / REps);
        double gy = (hy1 - hy0) * (0.5 / REps);
        return Math.Sqrt(gx * gx + gy * gy);
    }

    private double EvalChunkHeight(WorkerState st, double wx, double wy, float[] segs, float[] lakes,
        FortressSpecData[] specs, LandformSiteData[] sites, bool renderProfile)
    {
        EvalNaturalInto(st, wx, wy, segs, lakes, sites, renderProfile, st.PtBuf);
        st.CourtyardDist = 32.0;
        double h = st.PtBuf[0];
        if (specs != null && specs.Length > 0)
        {
            double maxBlend = 0.0, weight = 0.0, heightSum = 0.0;
            for (int i = 0; i < specs.Length; i++)
            {
                ref readonly var spec = ref specs[i];
                double blend = 0.0;
                if (spec.HasLayout)
                {
                    double distance = LayoutDistance(wx, wy, in spec);
                    if (distance < st.CourtyardDist) st.CourtyardDist = distance;
                    if (distance < 9.5 && st.PtBuf[8] >= 4.5 && st.PtBuf[1] <= 0.01)
                    {
                        blend = 1.0 - Smoothstep(-1.5, 9.5, distance);
                        if (distance > 0.0 && Math.Abs(h - spec.BaseElevation) > 1.25)
                        {
                            double savedProfileX = st.ProfileX, savedProfileY = st.ProfileY, savedProfileZ = st.ProfileZ;
                            double slope = EvalRawSlope(st, wx, wy, segs, lakes, sites);
                            st.ProfileX = savedProfileX; st.ProfileY = savedProfileY; st.ProfileZ = savedProfileZ;
                            blend *= 1.0 - Smoothstep(0.56, 0.79, slope);
                        }
                    }
                }
                else
                {
                    blend = PlateauBlendFactor(wx, wy, in spec);
                }
                if (blend > 0.0)
                {
                    if (blend > maxBlend) maxBlend = blend;
                    weight += blend;
                    heightSum += blend * spec.BaseElevation;
                }
            }
            if (maxBlend > 0.0)
            {
                h = Lerp(h, heightSum / weight, maxBlend);
                if (renderProfile)
                {
                    st.RenderMountainX *= (1.0 - maxBlend);
                    st.RenderMountainY *= (1.0 - maxBlend);
                }
            }
        }
        if (renderProfile)
        {
            double s = Smoothstep(0.0, 9.5, st.CourtyardDist);
            st.RenderMountainX *= s;
            st.RenderMountainY *= s;
        }
        return Math.Max(0.0, h);
    }

    private double SampleForest(WorkerState st, double wx, double wy, double height, double depth, double shore,
        FortressSpecData[] specs, LandformSiteData[] sites)
    {
        if (st.CourtyardDist <= 22.0) return 0.0;
        if (depth > 0.01 || shore < 2.4 || wx * wx + wy * wy < 22.0 * 22.0) return 0.0;
        double warpX = st.ForestWarpX.GetNoise2D((float)wx, (float)wy) * _macroWarpAmp;
        double warpY = st.ForestWarpY.GetNoise2D((float)wx, (float)wy) * _macroWarpAmp;
        double raw = 0.8 * st.ForestMacro.GetNoise2D((float)(wx + warpX), (float)(wy + warpY)) +
                     0.2 * st.ForestDetail.GetNoise2D((float)(wx + warpX * 0.5), (float)(wy + warpY * 0.5));
        double altitude = 0.024 * Smoothstep(14.5, HighlandTopM + 6.0, height);
        // Tactical ambush woods: naturally cluster along foothill flanks (4.5..13.5m) & defilade hill shoulders
        // while keeping open plains readable for cavalry maneuvers and bare rock cliffs crisp!
        double foothillBoost = Smoothstep(4.2, 6.8, height) * (1.0 - Smoothstep(11.5, 16.5, height)) * 0.16;
        double density = Math.Clamp(0.46 + raw * 0.72 + foothillBoost - altitude, 0.0, 1.0) * Smoothstep(2.4, 5.0, shore);
        if (density <= 0.0) return 0.0;

        int siteIdx = FindLandformSite(sites, wx, wy);
        if (siteIdx >= 0 && sites[siteIdx].HasRoute)
        {
            ref readonly var site = ref sites[siteIdx];
            SiteLocal(in site, wx, wy, out double lx, out double ly);
            if (Math.Abs(ly) <= 100.0 && Math.Abs(lx) <= 48.0)
            {
                double rd = SiteRouteDistance(in site, lx, ly);
                double pf = Lerp(Smoothstep(4.0, 8.0, rd), 1.0, Smoothstep(93.0, 100.0, Math.Abs(ly)));
                density *= pf;
            }
        }
        if (specs != null)
        {
            for (int i = 0; i < specs.Length; i++)
                density *= 1.0 - ForestClearFactor(wx, wy, in specs[i]);
        }
        return density;
    }

    private double SlopeFit(double slope)
        => 1.0 - Smoothstep(_maxTreeSlope * 0.72, _maxTreeSlope, slope);

    /// <summary>
    /// Lossless 2x2 sub-quadrant river segment pruner + proximity sorter in C#.
    /// </summary>
    public float[] BuildQuadrantSegments(float[] flatSegs, float qcx, float qcy, float qHalfDiag)
    {
        int total = flatSegs.Length;
        if (total <= SegStride * 6) return flatSegs;
        int nSegs = total / SegStride;
        double[] dists = new double[nSegs];
        double minD = 1e9;
        for (int s = 0; s < nSegs; s++)
        {
            int i = s * SegStride;
            double ax = flatSegs[i];
            double ay = flatSegs[i + 1];
            double abx = flatSegs[i + 2];
            double aby = flatSegs[i + 3];
            double t = Math.Clamp(((qcx - ax) * abx + (qcy - ay) * aby) * flatSegs[i + 4], 0.0, 1.0);
            double dx = qcx - (ax + abx * t);
            double dy = qcy - (ay + aby * t);
            double d = Math.Sqrt(dx * dx + dy * dy);
            dists[s] = d;
            if (d < minD) minD = d;
        }
        double cutoff = Math.Min(Math.Max(minD + qHalfDiag * 2.0 + 9.5, 96.0 + qHalfDiag), 116.0 + qHalfDiag);
        var kept = new List<int>(nSegs);
        for (int s = 0; s < nSegs; s++)
            if (dists[s] <= cutoff) kept.Add(s);
        if (kept.Count == 0) return Array.Empty<float>();
        kept.Sort((a, b) => dists[a].CompareTo(dists[b]));
        var result = new float[kept.Count * SegStride];
        for (int k = 0; k < kept.Count; k++)
            Array.Copy(flatSegs, kept[k] * SegStride, result, k * SegStride, SegStride);
        return result;
    }

    private static LandformSiteData[] UnpackLandforms(Godot.Collections.Array siteDicts)
    {
        if (siteDicts == null || siteDicts.Count == 0) return Array.Empty<LandformSiteData>();
        var arr = new LandformSiteData[siteDicts.Count];
        for (int i = 0; i < siteDicts.Count; i++)
        {
            var d = siteDicts[i].AsGodotDictionary();
            Vector2I cell = d["cell"].AsVector2I();
            Vector2 center = d["center"].AsVector2();
            Vector2 axis = d["axis"].AsVector2();
            var trail = d.ContainsKey("trail") ? d["trail"].AsVector3Array() : Array.Empty<Vector3>();
            int[][] trailRows = null;
            if (d.ContainsKey("trail_rows"))
            {
                var rowsArr = d["trail_rows"].AsGodotArray();
                trailRows = new int[rowsArr.Count][];
                for (int r = 0; r < rowsArr.Count; r++)
                    trailRows[r] = rowsArr[r].AsInt32Array();
            }
            arr[i] = new LandformSiteData
            {
                CellX = cell.X,
                CellY = cell.Y,
                Kind = d["kind"].AsInt32(),
                CenterX = center.X,
                CenterY = center.Y,
                AxisX = axis.X,
                AxisY = axis.Y,
                Phase = d["phase"].AsDouble(),
                Relief = d["relief"].AsDouble(),
                Stretch = d["stretch"].AsDouble(),
                HasRoute = d["has_route"].AsBool(),
                Trail = trail,
                TrailRows = trailRows,
            };
        }
        return arr;
    }

    private static FortressSpecData[][] UnpackContextSpecs(Godot.Collections.Array ctxSpecsArr)
    {
        var result = new FortressSpecData[9][];
        for (int c = 0; c < 9; c++)
        {
            if (ctxSpecsArr == null || c >= ctxSpecsArr.Count)
            {
                result[c] = Array.Empty<FortressSpecData>();
                continue;
            }
            var list = ctxSpecsArr[c].AsGodotArray();
            if (list == null || list.Count == 0)
            {
                result[c] = Array.Empty<FortressSpecData>();
                continue;
            }
            var arr = new FortressSpecData[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                var d = list[i].AsGodotDictionary();
                Vector2 center = d["center"].AsVector2();
                bool hasLayout = d["has_layout"].AsBool();
                arr[i] = new FortressSpecData
                {
                    CenterX = center.X,
                    CenterY = center.Y,
                    Width = d["width"].AsDouble(),
                    Height = d["height"].AsDouble(),
                    Rotation = d["rotation"].AsDouble(),
                    BaseElevation = d["base_elevation"].AsDouble(),
                    HasLayout = hasLayout,
                    LayoutBounds = hasLayout ? d["layout_bounds"].AsRect2() : new Rect2(),
                    WallPolygon = hasLayout ? d["wall_polygon"].AsVector2Array() : Array.Empty<Vector2>(),
                    ApproachRoad = d["approach_road"].AsVector2Array(),
                };
            }
            result[c] = arr;
        }
        return result;
    }

    /// <summary>
    /// Thread-safe C# chunk filler (~1ms vs ~25ms in GDScript).
    /// Returns a fresh Dictionary of packed arrays so concurrent WorkerThreadPool jobs never race.
    /// </summary>
    public Godot.Collections.Dictionary FillChunk(
        Vector2 origin,
        int gridN,
        int haloN,
        float cellSize,
        Godot.Collections.Array ctxQuads,
        Godot.Collections.Array ctxSpecs,
        Godot.Collections.Array landformSites)
    {
        int n = gridN;
        int stride = n - 1;
        int hn = haloN;
        int haloPad = (hn - n) >> 1;
        int innerStart = haloPad + 1;
        int extN = hn + 2;
        double cs = cellSize;
        double ox = origin.X;
        double oy = origin.Y;

        int simTotal = n * n;
        int haloTotal = hn * hn;
        var hgrid = new float[simTotal];
        var wgrid = new float[simTotal];
        var fgrid = new Vector2[simTotal];
        var vegGrid = new float[simTotal];

        var hHalo = new float[haloTotal];
        var rsdfHalo = new float[haloTotal];
        var cdHalo = new float[haloTotal];
        var rhwHalo = new float[haloTotal];
        var wsHalo = new float[haloTotal];
        var ftHalo = new float[haloTotal];
        var flHalo = new Vector2[haloTotal];
        var profileHalo = new Vector2[haloTotal];
        var forestHalo = new float[haloTotal];
        var courtyardHalo = new float[haloTotal];
        var mountainHalo = new Vector2[haloTotal];
        var grHalo = new Vector2[haloTotal];

        var quads = new float[36][];
        for (int q = 0; q < 36; q++)
            quads[q] = q < ctxQuads.Count ? ctxQuads[q].AsFloat32Array() : Array.Empty<float>();
        var specsByCtx = UnpackContextSpecs(ctxSpecs);
        var sites = UnpackLandforms(landformSites);
        var extHBuf = new float[extN * extN];

        // Parallelize across rows of the 39x39 grid using thread-local FastNoiseLite & scratch buffers!
        int facetEpoch = Interlocked.Increment(ref _facetEpoch);
        if (facetEpoch == 0) facetEpoch = Interlocked.Increment(ref _facetEpoch);
        Parallel.For(0, extN, ey =>
        {
            var st = _workerState.Value;
            st.FacetCacheStamp = facetEpoch;
            int sy = ey - innerStart;
            double wy = oy + sy * cs;
            int ownerY = sy < 0 ? -1 : (sy >= stride ? 1 : 0);
            int sourceRow = sy > (stride >> 1) ? 2 : 0;
            int renderRow = (sy - ownerY * stride) > (stride >> 1) ? 2 : 0;

            for (int ex = 0; ex < extN; ex++)
            {
                int sx = ex - innerStart;
                double wx = ox + sx * cs;
                int ownerX = sx < 0 ? -1 : (sx >= stride ? 1 : 0);
                int ownerIndex = (ownerY + 1) * 3 + ownerX + 1;
                bool inHalo = ex >= 1 && ex <= hn && ey >= 1 && ey <= hn;
                bool inSim = sx >= 0 && sx < n && sy >= 0 && sy < n;

                int ctxIdx = ownerIndex;
                int quadrant = (ownerIndex == 4 && inSim)
                    ? (sourceRow + (sx > (stride >> 1) ? 1 : 0))
                    : (renderRow + ((sx - ownerX * stride) > (stride >> 1) ? 1 : 0));
                float[] segs = quads[ctxIdx * 4 + quadrant];
                FortressSpecData[] specs = specsByCtx[ctxIdx];

                double h = EvalChunkHeight(st, wx, wy, segs, null, specs, sites, inHalo);
                float hf = (float)h;
                extHBuf[ey * extN + ex] = hf;

                if (inSim)
                {
                    int idx = sy * n + sx;
                    double wd = st.PtBuf[1];
                    hgrid[idx] = hf;
                    wgrid[idx] = (float)wd;
                    fgrid[idx] = new Vector2((float)st.PtBuf[4], (float)st.PtBuf[5]);
                    vegGrid[idx] = (float)SampleForest(st, wx, wy, h, wd, st.PtBuf[8], specs, sites);
                }

                if (inHalo)
                {
                    int i = (ey - 1) * hn + ex - 1;
                    hHalo[i] = hf;
                    rsdfHalo[i] = (float)st.PtBuf[8];
                    cdHalo[i] = (float)st.PtBuf[11];
                    rhwHalo[i] = (float)st.PtBuf[7];
                    wsHalo[i] = (float)st.PtBuf[2];
                    ftHalo[i] = (float)st.PtBuf[3];
                    flHalo[i] = new Vector2((float)st.PtBuf[9], (float)st.PtBuf[10]);
                    profileHalo[i] = new Vector2((float)st.RenderCrossX, (float)st.RenderCrossY);
                    courtyardHalo[i] = (float)st.CourtyardDist;
                    mountainHalo[i] = new Vector2((float)st.RenderMountainX, (float)st.RenderMountainY);
                    if (inSim)
                        forestHalo[i] = vegGrid[sy * n + sx];
                    else
                        forestHalo[i] = (float)SampleForest(st, wx, wy, h, st.PtBuf[1], st.PtBuf[8], specs, sites);
                }
            }
        });

        double inv2Cs = 1.0 / (2.0 * cs);
        double inv8Cs = 1.0 / (8.0 * cs);
        for (int hy = 0; hy < hn; hy++)
        {
            int y = hy - haloPad;
            for (int hx = 0; hx < hn; hx++)
            {
                int x = hx - haloPad;
                int center = (hy + 1) * extN + hx + 1;
                grHalo[hy * hn + hx] = new Vector2(
                    (float)((extHBuf[center + 1] - extHBuf[center - 1]) * inv2Cs),
                    (float)((extHBuf[center + extN] - extHBuf[center - extN]) * inv2Cs));
                if (x < 0 || x >= n || y < 0 || y >= n) continue;
                int idx = y * n + x;
                if (vegGrid[idx] > 0.0f)
                {
                    int up = center - extN;
                    int down = center + extN;
                    double gx = ((extHBuf[up + 1] + 2.0 * extHBuf[center + 1] + extHBuf[down + 1]) -
                                 (extHBuf[up - 1] + 2.0 * extHBuf[center - 1] + extHBuf[down - 1])) * inv8Cs;
                    double gy = ((extHBuf[down - 1] + 2.0 * extHBuf[down] + extHBuf[down + 1]) -
                                 (extHBuf[up - 1] + 2.0 * extHBuf[up] + extHBuf[up + 1])) * inv8Cs;
                    vegGrid[idx] = (float)(vegGrid[idx] * SlopeFit(Math.Sqrt(gx * gx + gy * gy)));
                }
            }
        }

        return new Godot.Collections.Dictionary
        {
            ["height_grid"] = hgrid,
            ["water_depth_grid"] = wgrid,
            ["water_flow_grid"] = fgrid,
            ["forest_grid"] = vegGrid,
            ["height_halo"] = hHalo,
            ["river_sdf_halo"] = rsdfHalo,
            ["channel_depth_halo"] = cdHalo,
            ["river_hw_halo"] = rhwHalo,
            ["water_surface_halo"] = wsHalo,
            ["ford_halo"] = ftHalo,
            ["flow_halo"] = flHalo,
            ["river_profile_halo"] = profileHalo,
            ["forest_halo"] = forestHalo,
            ["courtyard_halo"] = courtyardHalo,
            ["mountain_halo"] = mountainHalo,
            ["grad_halo"] = grHalo,
        };
    }

    /// <summary>
    /// Thread-safe relief height tile sampler matching FillChunk bit-for-bit.
    /// </summary>
    public float[] SampleReliefHeightTile(
        Vector2 origin,
        int side,
        float cellSize,
        Godot.Collections.Array ownQuads,
        Godot.Collections.Array ownSpecs,
        Godot.Collections.Array landformSites)
    {
        var heights = new float[side * side];
        var quads = new float[4][];
        for (int q = 0; q < 4; q++)
            quads[q] = q < ownQuads.Count ? ownQuads[q].AsFloat32Array() : Array.Empty<float>();
        var specsWrapper = new Godot.Collections.Array { ownSpecs };
        var specs = UnpackContextSpecs(specsWrapper)[0];
        var sites = UnpackLandforms(landformSites);
        double ox = origin.X, oy = origin.Y, cs = cellSize;

        int facetEpoch = Interlocked.Increment(ref _facetEpoch);
        if (facetEpoch == 0) facetEpoch = Interlocked.Increment(ref _facetEpoch);
        Parallel.For(0, side, y =>
        {
            var st = _workerState.Value;
            st.FacetCacheStamp = facetEpoch;
            int quadRow = y > (side >> 1) ? 2 : 0;
            double wy = oy + y * cs;
            int row = y * side;
            for (int x = 0; x < side; x++)
            {
                int quad = quadRow + (x > (side >> 1) ? 1 : 0);
                heights[row + x] = (float)EvalChunkHeight(st, ox + x * cs, wy, quads[quad], null, specs, sites, false);
            }
        });
        return heights;
    }

    internal float SampleDrainageHeightInternal(Vector2 pos) =>
        (float)BaseUpland(_workerState.Value, pos.X, pos.Y);

    internal float SampleUplandInternal(Vector2 pos, LandformSiteData[] sites) =>
        (float)SampleUpland(_workerState.Value, pos.X, pos.Y, sites);

    internal void EvalNaturalPointInternal(double wx, double wy, float[] flatSegs, float[] flatLakes, LandformSiteData[] sites, double[] outBuf)
    {
        var st = _workerState.Value;
        int facetEpoch = Interlocked.Increment(ref _facetEpoch);
        if (facetEpoch == 0) facetEpoch = Interlocked.Increment(ref _facetEpoch);
        st.FacetCacheStamp = facetEpoch;
        EvalNaturalInto(st, wx, wy, flatSegs, flatLakes, sites, false, outBuf);
    }

    internal float[] SampleReliefHeightTileInternal(
        Vector2 origin,
        int side,
        float cellSize,
        float[][] quads,
        float[] lakes,
        FortressSpecData[] specs,
        LandformSiteData[] sites)
    {
        var heights = new float[side * side];
        double ox = origin.X, oy = origin.Y, cs = cellSize;
        int facetEpoch = Interlocked.Increment(ref _facetEpoch);
        if (facetEpoch == 0) facetEpoch = Interlocked.Increment(ref _facetEpoch);
        Parallel.For(0, side, y =>
        {
            var st = _workerState.Value;
            st.FacetCacheStamp = facetEpoch;
            int quadRow = y > (side >> 1) ? 2 : 0;
            double wy = oy + y * cs;
            int row = y * side;
            for (int x = 0; x < side; x++)
            {
                int quad = quadRow + (x > (side >> 1) ? 1 : 0);
                heights[row + x] = (float)EvalChunkHeight(st, ox + x * cs, wy, quads[quad], lakes, specs, sites, false);
            }
        });
        return heights;
    }

    internal void FillChunkInternal(
        Vector2 origin,
        int gridN,
        int haloN,
        float cellSize,
        float[][] quads,
        float[][] lakesByCtx,
        FortressSpecData[][] specsByCtx,
        LandformSiteData[] sites,
        out float[] hgrid,
        out float[] wgrid,
        out Vector2[] fgrid,
        out float[] vegGrid,
        out float[] hHalo,
        out float[] rsdfHalo,
        out float[] cdHalo,
        out float[] rhwHalo,
        out float[] wsHalo,
        out float[] ftHalo,
        out Vector2[] flHalo,
        out Vector2[] profileHalo,
        out float[] forestHalo,
        out float[] courtyardHalo,
        out Vector2[] mountainHalo,
        out Vector2[] grHalo)
    {
        int n = gridN;
        int stride = n - 1;
        int hn = haloN;
        int haloPad = (hn - n) >> 1;
        int innerStart = haloPad + 1;
        int extN = hn + 2;
        double cs = cellSize;
        double ox = origin.X;
        double oy = origin.Y;

        int simTotal = n * n;
        int haloTotal = hn * hn;
        hgrid = new float[simTotal];
        wgrid = new float[simTotal];
        fgrid = new Vector2[simTotal];
        vegGrid = new float[simTotal];

        hHalo = new float[haloTotal];
        rsdfHalo = new float[haloTotal];
        cdHalo = new float[haloTotal];
        rhwHalo = new float[haloTotal];
        wsHalo = new float[haloTotal];
        ftHalo = new float[haloTotal];
        flHalo = new Vector2[haloTotal];
        profileHalo = new Vector2[haloTotal];
        forestHalo = new float[haloTotal];
        courtyardHalo = new float[haloTotal];
        mountainHalo = new Vector2[haloTotal];
        grHalo = new Vector2[haloTotal];

        var extHBuf = new float[extN * extN];

        var hgridLocal = hgrid;
        var wgridLocal = wgrid;
        var fgridLocal = fgrid;
        var vegGridLocal = vegGrid;
        var hHaloLocal = hHalo;
        var rsdfHaloLocal = rsdfHalo;
        var cdHaloLocal = cdHalo;
        var rhwHaloLocal = rhwHalo;
        var wsHaloLocal = wsHalo;
        var ftHaloLocal = ftHalo;
        var flHaloLocal = flHalo;
        var profileHaloLocal = profileHalo;
        var forestHaloLocal = forestHalo;
        var courtyardHaloLocal = courtyardHalo;
        var mountainHaloLocal = mountainHalo;

        int facetEpoch = Interlocked.Increment(ref _facetEpoch);
        if (facetEpoch == 0) facetEpoch = Interlocked.Increment(ref _facetEpoch);
        Parallel.For(0, extN, ey =>
        {
            var st = _workerState.Value;
            st.FacetCacheStamp = facetEpoch;
            int sy = ey - innerStart;
            double wy = oy + sy * cs;
            int ownerY = sy < 0 ? -1 : (sy >= stride ? 1 : 0);
            int sourceRow = sy > (stride >> 1) ? 2 : 0;
            int extRow = ey * extN;

            for (int ex = 0; ex < extN; ex++)
            {
                int sx = ex - innerStart;
                double wx = ox + sx * cs;
                int ownerX = sx < 0 ? -1 : (sx >= stride ? 1 : 0);
                int ctxIdx = (ownerY + 1) * 3 + ownerX + 1;
                int localX = sx - ownerX * stride;
                int localY = sy - ownerY * stride;
                int quadIdx = (ownerX == 0 && ownerY == 0)
                    ? sourceRow + (sx > (stride >> 1) ? 1 : 0)
                    : (localY > (stride >> 1) ? 2 : 0) + (localX > (stride >> 1) ? 1 : 0);
                float[] segs = quads[ctxIdx * 4 + quadIdx];
                float[] lakes = lakesByCtx[ctxIdx];
                FortressSpecData[] specs = specsByCtx[ctxIdx];

                bool inHalo = ex >= 1 && ex <= hn && ey >= 1 && ey <= hn;
                double hVal = EvalChunkHeight(st, wx, wy, segs, lakes, specs, sites, inHalo);
                extHBuf[extRow + ex] = (float)hVal;
                if (!inHalo) continue;

                int hx = ex - 1;
                int hy = ey - 1;
                int hIdx = hy * hn + hx;
                double wdVal = st.PtBuf[1];
                double rsdfVal = st.PtBuf[8];
                double forestW = SampleForest(st, wx, wy, hVal, wdVal, rsdfVal, specs, sites);

                hHaloLocal[hIdx] = (float)hVal;
                rsdfHaloLocal[hIdx] = (float)rsdfVal;
                cdHaloLocal[hIdx] = (float)st.PtBuf[11];
                rhwHaloLocal[hIdx] = (float)st.PtBuf[7];
                wsHaloLocal[hIdx] = (float)st.PtBuf[2];
                ftHaloLocal[hIdx] = (float)st.PtBuf[3];
                flHaloLocal[hIdx] = new Vector2((float)st.PtBuf[9], (float)st.PtBuf[10]);
                profileHaloLocal[hIdx] = new Vector2((float)st.RenderCrossX, (float)st.RenderCrossY);
                forestHaloLocal[hIdx] = (float)forestW;
                courtyardHaloLocal[hIdx] = (float)st.CourtyardDist;
                mountainHaloLocal[hIdx] = new Vector2((float)st.RenderMountainX, (float)st.RenderMountainY);

                if (sx >= 0 && sx < n && sy >= 0 && sy < n)
                {
                    int idx = sy * n + sx;
                    hgridLocal[idx] = (float)hVal;
                    wgridLocal[idx] = (float)wdVal;
                    fgridLocal[idx] = new Vector2((float)st.PtBuf[4], (float)st.PtBuf[5]);
                    vegGridLocal[idx] = (float)forestW;
                }
            }
        });

        float inv8Cs = (float)(1.0 / (8.0 * cs));
        for (int hy = 0; hy < hn; hy++)
        {
            int hRow = hy * hn;
            int eRow = (hy + 1) * extN;
            for (int hx = 0; hx < hn; hx++)
            {
                int c = eRow + hx + 1;
                int up = c - extN;
                int down = c + extN;
                float gx = ((extHBuf[up + 1] + 2.0f * extHBuf[c + 1] + extHBuf[down + 1]) -
                            (extHBuf[up - 1] + 2.0f * extHBuf[c - 1] + extHBuf[down - 1])) * inv8Cs;
                float gy = ((extHBuf[down - 1] + 2.0f * extHBuf[down] + extHBuf[down + 1]) -
                            (extHBuf[up - 1] + 2.0f * extHBuf[up] + extHBuf[up + 1])) * inv8Cs;
                grHalo[hRow + hx] = new Vector2(gx, gy);
            }
        }
    }
}
