using Godot;
using System;
using System.IO;
using Conquerer.Data;
using Conquerer.Sim;

namespace Conquerer.Tests;

/// <summary>
/// Captures D3D12 real-GPU screenshots of the Stage 1 True 2.5D Battlefield prototype
/// across SiegeValley (Day / Dusk / Night) and InfiniteWorld Mountains (Day / Orbited Dusk).
/// </summary>
public partial class Battlefield25DAudit : SceneTree
{
    private Main _game;
    private int _frame;
    private string _outDir;
    private double _panSyncSum;
    private double _panSyncMax;
    private int _panSamples;

    private byte[] _depthReference;
    private Vector2 _depthCenter;
    private Vector2 _wfTargetPos;
    private Vector2 _grandTargetPos;

    // Compare the same 128 m square in world space, independent of perspective,
    // lighting, animated caustics and the placement of the sliding texture window.
    private void CheckWaterDepth(bool capture)
    {
        var mesh = _game.BattlefieldView3D.GetNode<MeshInstance3D>("OpticalWater25DMesh");
        var mat = (ShaderMaterial)mesh.MaterialOverride;
        var grid = mat.GetShaderParameter("channel_grid").AsVector4();
        var texture = mat.GetShaderParameter("channel_depth_tex").As<Texture2D>();
        if (!mesh.Visible || texture == null || grid.Z != TerrainField.ChunkCellSize)
            throw new InvalidOperationException("Missing world-space water depth");
        if (capture) _depthCenter = _game.Camera3D.FocusMeters;
        var center = (Vector2I)((_depthCenter - new Vector2(grid.X, grid.Y)) / grid.Z).Floor();
        using var image = texture.GetImage();
        using var region = image.GetRegion(new Rect2I(center - new Vector2I(32, 32), new Vector2I(64, 64)));
        byte[] values = region.GetData();
        if (capture)
        {
            if (!Array.Exists(values, v => v > 0)) throw new InvalidOperationException("Empty water sample");
            _depthReference = values;
        }
        else if (!values.AsSpan().SequenceEqual(_depthReference))
            throw new InvalidOperationException("Water depth changed with camera zoom or pan");
        var terrain = _game.BattlefieldView3D.GetNode<MeshInstance3D>("Terrain25DMesh");
        var step = ((ShaderMaterial)terrain.MaterialOverride).GetShaderParameter("window_step").AsSingle();
        GD.Print($"WATER_ZOOM samples={values.Length} step={step:F1} origin=({grid.X},{grid.Y}) reference={capture}");
    }

    public override void _Initialize()
    {
        _outDir = OS.GetEnvironment("LIGHTING_AUDIT_DIR");
        if (string.IsNullOrEmpty(_outDir))
            _outDir = ProjectSettings.GlobalizePath("res://.godot/audit-25d/");
        Directory.CreateDirectory(_outDir);

        GD.Seed(42);
        _game = GD.Load<PackedScene>("res://scenes/main.tscn").Instantiate<Main>();
        _game.RosterPath = Path.Combine(_outDir, "tmp-roster.json");
        Root.AddChild(_game);
    }

    private void SaveFrame(string name)
    {
        var img = Root.GetTexture().GetImage();
        if (img == null || img.IsEmpty()) throw new InvalidOperationException("Empty framebuffer: " + name);
        string p = Path.Combine(_outDir, name + ".png");
        if (img.SavePng(p) != Error.Ok) throw new InvalidOperationException("Failed to save: " + p);
        // Verify non-black framebuffer (guards against evening/night NaN black-screen regressions!)
        double lumSum = 0.0;
        int samples = 0;
        for (int y = img.GetHeight() / 6; y < img.GetHeight() * 5 / 6; y += 32)
        {
            for (int x = img.GetWidth() / 6; x < img.GetWidth() * 5 / 6; x += 32)
            {
                var c = img.GetPixel(x, y);
                lumSum += c.R * 0.299 + c.G * 0.587 + c.B * 0.114;
                samples++;
            }
        }
        double avgLum = samples > 0 ? lumSum / samples : 0.0;
        if (avgLum < 0.06) throw new InvalidOperationException($"BLACK SCREEN DETECTED in {name}: avgLum={avgLum:F4}");
        var v3 = _game.BattlefieldView3D;
        GD.Print($"CAPTURED 25D {name} | avgLum={avgLum:F3} is25D={_game.Is25DMode} trees={v3.ActiveTreeCount} pines={v3.ActivePineCount} boulders={v3.ActiveBoulderCount} shrubs={v3.ActiveShrubCount} soldiers={v3.ActiveSoldierCount} blood={v3.ActiveBloodCount} hoof={v3.ActiveHoofCount} vfx={v3.ActiveCombatVfxCount} fires={v3.ActiveFireCount} syncMs={v3.LastSyncMs:F2}");
    }

    public override bool _Process(double delta)
    {
        try
        {
            _frame++;
            switch (_frame)
            {
                case 20:
                    _game.MenuOverlay.ShowMainMenu((int)Main.MapMode.SiegeValley);
                    _game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    break;
                case 40:
                    _game.TimeScale = 0.0f;
                    _game.World.FogOfWarEnabled = false;
                    _game.World.RefreshVision();
                    var fortPos = _game.World.Fortresses.Fortresses.Count > 0
                        ? _game.World.Fortresses.Fortresses[0].KeepPos
                        : Vector2.Zero;
                    _game.Camera3D.FocusOnMeters(fortPos + new Vector2(-26.0f, 2.0f));
                    _game.Camera3D.SetDistanceImmediate(86.0f);
                    _game.Camera3D.SetYawImmediate(-0.26f); // classic ~15° isometric 3/4 view showing river, troops & castle!
                    // Issue a move order to selected player squad so the bold 3D ribbon guide line is verified in capture!
                    if (_game.CommandController.SelectedSquadIds.Count > 0)
                        _game.World.IssueSquadMoveOrder(_game.CommandController.SelectedSquadIds[0], fortPos + new Vector2(-18.0f, 4.0f), 0.0f);
                    _game.World.EnvClock.SetTimeOfDay(0.44f);
                    _game.World.SyncEnvConditions();
                    break;
                case 65:
                    SaveFrame("b25d_siege_day");
                    _game.World.EnvClock.SetTimeOfDay(0.74f);
                    _game.World.SyncEnvConditions();
                    break;
                case 85:
                    SaveFrame("b25d_siege_dusk");
                    // Test 21:07 (t=0.88 -> dayU==1.0f), the EXACT evening/night window that previously caused NaN black screen!
                    _game.World.EnvClock.SetTimeOfDay(0.88f);
                    _game.World.SyncEnvConditions();
                    break;
                case 105:
                    SaveFrame("b25d_siege_night");
                    _game.MenuOverlay.ShowMainMenu((int)Main.MapMode.InfiniteWorld);
                    _game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    break;
                case 145:
                    _game.TimeScale = 0.0f;
                    _game.World.FogOfWarEnabled = true;
                    _game.World.RefreshVision();
                    _game.Camera3D.FocusOnMeters(new Vector2(0.0f, 0.0f));
                    _game.Camera3D.SetDistanceImmediate(108.0f);
                    _game.Camera3D.SetYawImmediate(-0.20f);
                    // Issue a VERY FAR offscreen move order (260m away!) to verify far guide line never clips out!
                    if (_game.CommandController.SelectedSquadIds.Count > 0)
                        _game.World.IssueSquadMoveOrder(_game.CommandController.SelectedSquadIds[0], new Vector2(260.0f, -140.0f), 0.0f);
                    _game.World.EnvClock.SetTimeOfDay(0.44f); // Daytime WITH Fog of War ON!
                    _game.World.SyncEnvConditions();
                    break;
                case 172:
                    SaveFrame("b25d_infinite_day_fow");
                    _game.World.EnvClock.SetTimeOfDay(0.86f); // 20:38 evening/night WITH Fog of War ON!
                    _game.World.SyncEnvConditions();
                    break;
                case 194:
                    SaveFrame("b25d_infinite_night_fow");
                    _game.World.FogOfWarEnabled = false;
                    _game.World.RefreshVision();
                    _game.Camera3D.FocusOnMeters(new Vector2(30.0f, 120.0f));
                    _game.Camera3D.SetDistanceImmediate(116.0f);
                    _game.Camera3D.SetYawImmediate(-0.35f);
                    _game.World.EnvClock.SetTimeOfDay(0.44f);
                    _game.World.SyncEnvConditions();
                    _panSyncSum = 0.0;
                    _panSyncMax = 0.0;
                    _panSamples = 0;
                    break;
                case int pf when pf >= 196 && pf <= 215:
                    // Continuous smooth camera pan (160m across infinite terrain with FoW OFF) to measure real sync perf!
                    _game.Camera3D.FocusOnMeters(new Vector2(30.0f + (pf - 195) * 8.0f, 120.0f));
                    double sm = _game.BattlefieldView3D.LastSyncMs;
                    _panSyncSum += sm;
                    if (sm > _panSyncMax) _panSyncMax = sm;
                    _panSamples++;
                    if (pf == 215)
                        GD.Print($"PAN_PERF_AUDIT (FoW=OFF, 160m pan) frames={_panSamples} avgSyncMs={(_panSyncSum / Math.Max(1, _panSamples)):F2} maxSyncMs={_panSyncMax:F2}");
                    break;
                case 225:
                    SaveFrame("b25d_mountain_day");
                    _game.Camera3D.SetYawImmediate(0.42f); // verify Q/E rotation from another angle!
                    _game.World.EnvClock.SetTimeOfDay(0.73f);
                    _game.World.SyncEnvConditions();
                    break;
                case 248:
                    SaveFrame("b25d_mountain_dusk");
                    // Audit strategic landforms & downhill mountain rivers across a 1600m x 1600m macro region:
                    //   1) ZERO legacy switchback hills (KindIndex == 2)
                    //   2) Every gorge (KindIndex == 0) is genuinely embedded in deep mountains
                    //   3) Rivers originate at high mountain elevations (> 8m) and flow downhill without flattening peaks to 0m!
                    var wg = _game.World.Terrain.WorldGen;
                    int lfTotal = 0, lfSwitchback = 0, lfGorges = 0, lfPlainsGorges = 0;
                    for (int cy = -2; cy <= 2; cy++)
                    {
                        for (int cx = -2; cx <= 2; cx++)
                        {
                            var site = wg.Landforms.GetSite(wg.SeedValue, wg.Hydrology, wg.SampleDrainageHeight, new Vector2I(cx, cy));
                            if (site == null) continue;
                            lfTotal++;
                            if (site.KindIndex == 2) lfSwitchback++;
                            if (site.KindIndex == 0)
                            {
                                lfGorges++;
                                float sup = wg.SampleDrainageHeight(site.Center);
                                if (sup < 10.0f) lfPlainsGorges++;
                            }
                        }
                    }
                    float minH = float.PositiveInfinity, maxH = float.NegativeInfinity;
                    float maxRiverSurfH = 0.0f;
                    var bestPeak = new Vector2(360.0f, -240.0f);
                    var bestHighRiver = Vector2.Zero;
                    for (float y = -600.0f; y <= 600.0f; y += 24.0f)
                    {
                        for (float x = -600.0f; x <= 600.0f; x += 24.0f)
                        {
                            var p = new Vector2(x, y);
                            var raw = wg.EvalRaw(p);
                            if (raw.Height < minH) minH = raw.Height;
                            if (raw.Height > maxH) { maxH = raw.Height; bestPeak = p; }
                            if (raw.WaterDepth > 0.12f && raw.WaterSurfaceH > maxRiverSurfH)
                            {
                                maxRiverSurfH = raw.WaterSurfaceH;
                                bestHighRiver = p;
                            }
                        }
                    }
                    GD.Print($"MACRO_TERRAIN_SCAN 1200m: minH={minH:F1}m maxH={maxH:F1}m maxRiverSurf={maxRiverSurfH:F1}m peakPos=({bestPeak.X:F0},{bestPeak.Y:F0}) highRiver=({bestHighRiver.X:F0},{bestHighRiver.Y:F0}) | landforms={lfTotal} switchback={lfSwitchback} gorges={lfGorges} plainsGorges={lfPlainsGorges}");
                    if (lfSwitchback > 0) throw new InvalidOperationException($"Legacy switchback hill still spawned: {lfSwitchback}");
                    if (lfPlainsGorges > 0) throw new InvalidOperationException($"Plains gorge leaked outside mountains: {lfPlainsGorges}");
                    if (maxRiverSurfH < 7.0f) throw new InvalidOperationException($"Mountain rivers still flattened to lowlands: maxRiverSurfH={maxRiverSurfH:F1}m");

                    // Audit True Mountain-First Hydrology across 9 basins (4.6km x 4.6km):
                    //   1) ZERO uphill river segments
                    //   2) ZERO hooked/barbed acute-angle confluences (> 78 deg)
                    //   3) Natural Highland Tarn & Lowland Basin Lakes present
                    int totUphill = 0, totHooked = 0, totLakes = 0, totHighLakes = 0, totLowLakes = 0, totConfs = 0;
                    float worstConfDeg = 0.0f;
                    MacroHydrology.LakeDef sampleLake = null;
                    Vector2? sampleConf = null;
                    for (int by = -1; by <= 1; by++)
                    {
                        for (int bx = -1; bx <= 1; bx++)
                        {
                            var b = wg.Hydrology.GetOrBuildBasin(new Vector2I(bx, by));
                            totUphill += b.UphillSegments;
                            totHooked += b.HookedConfluences;
                            if (b.MaxConfluenceAngleDeg > worstConfDeg) worstConfDeg = b.MaxConfluenceAngleDeg;
                            totLakes += b.Lakes.Count;
                            totConfs += b.ConfluencePoints.Count;
                            foreach (var lk in b.Lakes)
                            {
                                if (lk.IsHighland) totHighLakes++; else totLowLakes++;
                                if (sampleLake == null || (bx == 0 && by == 0)) sampleLake = lk;
                            }
                            if (sampleConf == null && b.ConfluencePoints.Count > 0 && bx == 0 && by == 0)
                                sampleConf = b.ConfluencePoints[0];
                        }
                    }
                    GD.Print($"HYDROLOGY_AUDIT 9-basins: uphill={totUphill} hookedConfs={totHooked} maxConfAngle={worstConfDeg:F1}deg confluences={totConfs} lakes={totLakes} (highland={totHighLakes}, lowland={totLowLakes})");
                    if (totUphill > 0) throw new InvalidOperationException($"Uphill river segments detected: {totUphill}");
                    if (totHooked > 0) throw new InvalidOperationException($"Hooked/barbed confluences detected: {totHooked} (maxAngle={worstConfDeg:F1}deg)");
                    if (totLakes == 0) throw new InvalidOperationException("No natural highland or lowland lakes generated across 9 basins!");

                    // Focus on a real Lake if available, else highest mountain river!
                    if (sampleLake != null)
                    {
                        _game.Camera3D.FocusOnMeters(sampleLake.Center);
                        _game.Camera3D.SetDistanceImmediate(158.0f);
                        _game.Camera3D.SetYawImmediate(-0.38f);
                    }
                    else
                    {
                        _game.Camera3D.FocusOnMeters(bestHighRiver);
                        _game.Camera3D.SetDistanceImmediate(155.0f);
                        _game.Camera3D.SetYawImmediate(-0.42f);
                    }
                    _game.World.EnvClock.SetTimeOfDay(0.42f);
                    _game.World.SyncEnvConditions();
                    break;
                case 285:
                    SaveFrame("b25d_lake_vista");
                    CheckWaterDepth(true);
                    _game.Camera3D.SetDistanceImmediate(90.0f);
                    break;
                case 291:
                    SaveFrame("b25d_lake_close");
                    CheckWaterDepth(false);
                    _game.Camera3D.FocusOnMeters(_depthCenter + new Vector2(34, -12));
                    _game.Camera3D.SetDistanceImmediate(240.0f);
                    break;
                case 297:
                    CheckWaterDepth(false);
                    // Next inspect a real Y-Confluence in basin (0,0) (or high mountain river valley)
                    var b0 = _game.World.Terrain.WorldGen.Hydrology.GetOrBuildBasin(Vector2I.Zero);
                    if (b0.ConfluencePoints.Count > 0)
                    {
                        _game.Camera3D.FocusOnMeters(b0.ConfluencePoints[0]);
                        _game.Camera3D.SetDistanceImmediate(150.0f);
                        _game.Camera3D.SetYawImmediate(-0.28f);
                    }
                    else
                    {
                        _game.Camera3D.FocusOnMeters(new Vector2(-180.0f, 160.0f));
                        _game.Camera3D.SetDistanceImmediate(155.0f);
                        _game.Camera3D.SetYawImmediate(-0.38f);
                    }
                    break;
                case 317:
                    SaveFrame("b25d_mountain_river_canyon");
                    CheckWaterDepth(true);
                    _game.Camera3D.SetDistanceImmediate(92.0f);
                    break;
                case 323:
                    CheckWaterDepth(false);
                    SaveFrame("b25d_river_close");
                    // Also check road bridges & deduplication near origin basin!
                    var bridges = _game.World.Terrain.Bridges;
                    int roadBr = 0, wildBr = 0;
                    TerrainField.BridgeDef sampleRoadBr = null;
                    for (int i = 0; i < bridges.Count; i++)
                    {
                        if (bridges[i].IsRoadBridge)
                        {
                            roadBr++;
                            sampleRoadBr ??= bridges[i];
                            for (int j = 0; j < bridges.Count; j++)
                            {
                                if (!bridges[j].IsRoadBridge && bridges[i].Center.DistanceTo(bridges[j].Center) < 70.0f)
                                    throw new InvalidOperationException($"Unpruned non-road bridge within 70m of road bridge! dist={bridges[i].Center.DistanceTo(bridges[j].Center):F1}m");
                            }
                        }
                        else wildBr++;
                    }
                    GD.Print($"BRIDGE_SYNC_AUDIT total={bridges.Count} roadBridges={roadBr} wildBridges={wildBr}");
                    if (sampleRoadBr != null)
                    {
                        _game.Camera3D.FocusOnMeters(sampleRoadBr.Center);
                        _game.Camera3D.SetDistanceImmediate(98.0f);
                        _game.Camera3D.SetYawImmediate(-0.28f);
                    }
                    else
                    {
                        _game.Camera3D.FocusOnMeters(new Vector2(-472.0f, -440.0f));
                        _game.Camera3D.SetDistanceImmediate(225.0f);
                        _game.Camera3D.SetYawImmediate(-0.48f);
                    }
                    break;
                case 340:
                    SaveFrame("b25d_road_bridge_or_range");
                    // Stage 5 Milestone B capture #1: steepest real mountain waterfall + bottom plunge-pool white splash foam!
                    {
                        var wgWf = _game.World.Terrain.WorldGen;
                        Vector2 bestWfPos = Vector2.Zero;
                        Vector2 bestWfDir = Vector2.Down;
                        float bestWfScore = 0.0f;
                        float bestWfSlope = 0.0f;
                        float bestWfSurf = 0.0f;
                        Vector2 bestGrandPos = Vector2.Zero;
                        float bestGrandW = 0.0f;
                        for (int by = -1; by <= 1; by++)
                        {
                            for (int bx = -1; bx <= 1; bx++)
                            {
                                var b = wgWf.Hydrology.GetOrBuildBasin(new Vector2I(bx, by));
                                foreach (var fb in b.ChunkFlatBuckets.Values)
                                {
                                    for (int i = 0; i < fb.Length; i += MacroHydrology.SegFlatStride)
                                    {
                                        float sl = fb[i + MacroHydrology.SegSlopeOffset];
                                        float sa = fb[i + 9];
                                        float sb = fb[i + 10];
                                        float drop = sa - sb;
                                        float wFull = fb[i + 7] + fb[i + 8];
                                        var pEnd = new Vector2(fb[i] + fb[i + 2], fb[i + 1] + fb[i + 3]);
                                        var fdir = new Vector2(fb[i + 5], fb[i + 6]);
                                        // Favor tall visible waterfalls (large drop + good width, flowing southward/frontward toward camera)
                                        if (sl >= 0.35f && drop >= 3.5f && sa >= 10.0f)
                                        {
                                            float score = drop * wFull * (fdir.Y > 0.15f ? 1.8f : 1.0f);
                                            if (score > bestWfScore)
                                            {
                                                bestWfScore = score;
                                                bestWfSlope = sl;
                                                bestWfSurf = sa;
                                                bestWfPos = pEnd; // Frame the landing pool & rising waterfall behind it!
                                                bestWfDir = fdir.LengthSquared() > 0.01f ? fdir.Normalized() : Vector2.Down;
                                            }
                                        }
                                        if (wFull > bestGrandW && MathF.Abs(pEnd.X) < 1600.0f && MathF.Abs(pEnd.Y) < 1600.0f)
                                        {
                                            bestGrandW = wFull;
                                            bestGrandPos = pEnd;
                                        }
                                    }
                                }
                            }
                        }
                        GD.Print($"WATERFALL_AND_GRAND_AUDIT bestWaterfallSlope={bestWfSlope:F2} surf={bestWfSurf:F1}m pos=({bestWfPos.X:F0},{bestWfPos.Y:F0}) dir=({bestWfDir.X:F2},{bestWfDir.Y:F2}) | grandRiverW={bestGrandW:F1}m pos=({bestGrandPos.X:F0},{bestGrandPos.Y:F0})");
                        _wfTargetPos = bestWfPos;
                        _grandTargetPos = bestGrandPos;
                        _game.Camera3D.FocusOnMeters(_wfTargetPos);
                        _game.Camera3D.SetDistanceImmediate(64.0f);
                        // Orient camera directly facing the waterfall front so the cliff face never blocks the drop!
                        float faceYaw = MathF.Atan2(bestWfDir.X, bestWfDir.Y);
                        _game.Camera3D.SetYawImmediate(faceYaw);
                        _game.TimeScale = 1.0f; // Animate waterfall streaks & plunge-pool splash foam!
                    }
                    break;
                case 365:
                    SaveFrame("b25d_waterfall_splash");
                    _game.Camera3D.FocusOnMeters(_grandTargetPos);
                    _game.Camera3D.SetDistanceImmediate(142.0f);
                    _game.Camera3D.SetYawImmediate(-0.26f);
                    break;
                case 390:
                    SaveFrame("b25d_grand_river");
                    // Also capture close-up of the diagonal Tier 1 creek joining the grand river (verifies zero grid boxes & zero zoom morphing!)
                    _game.Camera3D.FocusOnMeters(_grandTargetPos + new Vector2(-36.0f, 12.0f));
                    _game.Camera3D.SetDistanceImmediate(74.0f);
                    break;
                case 405:
                    SaveFrame("b25d_creek_closeup");
                    // Also capture a high-altitude hillside mountain creek (verifies zero cliff clipping / zero floating water slabs!)
                    {
                        var wgMtn = _game.World.Terrain.WorldGen;
                        var mtnCreekPos = _wfTargetPos;
                        float bestScore = 0.0f;
                        var b00 = wgMtn.Hydrology.GetOrBuildBasin(Vector2I.Zero);
                        foreach (var fb in b00.ChunkFlatBuckets.Values)
                        {
                            for (int i = 0; i < fb.Length; i += MacroHydrology.SegFlatStride)
                            {
                                float sa = fb[i + 9];
                                float wFull = fb[i + 7] + fb[i + 8];
                                if (sa >= 16.0f && wFull <= 6.5f)
                                {
                                    var mid = new Vector2(fb[i] + fb[i + 2] * 0.5f, fb[i + 1] + fb[i + 3] * 0.5f);
                                    float gLen = wgMtn.EvalRawSlope(mid + new Vector2(4.0f, 0.0f));
                                    float sc = sa + gLen * 20.0f;
                                    if (sc > bestScore) { bestScore = sc; mtnCreekPos = mid; }
                                }
                            }
                        }
                        _game.Camera3D.FocusOnMeters(mtnCreekPos);
                        _game.Camera3D.SetDistanceImmediate(88.0f);
                        _game.Camera3D.SetYawImmediate(-0.32f);
                    }
                    break;
                case 420:
                    SaveFrame("b25d_hillside_creek");
                    _game.TimeScale = 0.0f;
                    // Audit Capturable Roadside Flag Waystations: starts neutral -> captured by arriving player squad -> grants live vision under FoW!
                    if (_game.World.Waystations.Stations.Count > 0)
                    {
                        var ws = _game.World.Waystations.Stations[0];
                        int initialOwner = ws.OwnerFaction;
                        var capturer = _game.World.SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 6, ws.Center + new Vector2(2.5f, 0.0f), 0.0f);
                        for (int st = 0; st < 8; st++)
                            _game.World.Waystations.Step(_game.World, 0.25f);
                        int afterPlayerOwner = ws.OwnerFaction;
                        // Move capturer soldiers 400m away and enable FoW to verify waystation ITSELF provides permanent live vision!
                        foreach (int sid in capturer.SoldierIds)
                        {
                            _game.World.Kernel.PosXArr[sid] += 400.0f;
                            _game.World.Kernel.PosYArr[sid] += 400.0f;
                        }
                        capturer.AnchorPos += new Vector2(400.0f, 400.0f);
                        _game.World.FogOfWarEnabled = true;
                        _game.Camera3D.FocusOnMeters(ws.Center);
                        _game.World.RefreshVision();
                        float wsClarity = _game.World.VisionSystem.SampleClarityWorld(ws.Center);
                        _game.World.FogOfWarEnabled = false;
                        GD.Print($"WAYSTATION_AUDIT count={_game.World.Waystations.Stations.Count} initialOwner={initialOwner} afterCapture={afterPlayerOwner} liveVisionClarity={wsClarity:F2}");
                        if (afterPlayerOwner != FactionDefs.Player)
                            throw new InvalidOperationException($"Waystation failed to capture: owner={afterPlayerOwner}");
                        if (wsClarity < 0.70f)
                            throw new InvalidOperationException($"Captured waystation failed to provide live vision: clarity={wsClarity:F2}");
                    }
                    else
                    {
                        GD.Print("WAYSTATION_AUDIT count=0 (no roadside stops streamed in current sample radius)");
                    }
                    _game.CurrentMapMode = (int)Main.MapMode.MountainPass;
                    _game.Call("OnResetBattle");
                    _game.TimeScale = 0.0f;
                    _game.Set25DMode(true);
                    _game.World.FogOfWarEnabled = false;
                    _game.World.EnvClock.SetTimeOfDay(0.42f);
                    _game.World.SyncEnvConditions();
                    // Verify diagonal-to-diagonal A* bridge routing turns smoothly into the bridge center!
                    if (_game.World.Terrain.Bridges.Count > 0)
                    {
                        var br = _game.World.Terrain.Bridges[0];
                        var diagStart = br.Center - br.Axis * (br.HalfLength + 12.0f) - br.Normal * 14.0f;
                        var diagGoal = br.Center + br.Axis * (br.HalfLength + 12.0f) + br.Normal * 14.0f;
                        var bridgePath = _game.World.NavGrid.FindPath(diagStart, diagGoal);
                        float maxMidAcross = 0.0f;
                        int onBridgeSamples = 0;
                        for (int wi = 0; wi < bridgePath.Length - 1; wi++)
                        {
                            var a = bridgePath[wi];
                            var b = bridgePath[wi + 1];
                            int steps = Math.Max(2, (int)MathF.Ceiling(a.DistanceTo(b)));
                            for (int si = 0; si <= steps; si++)
                            {
                                var wp = a.Lerp(b, (float)si / steps);
                                float al = (wp - br.Center).Dot(br.Axis);
                                float ac = MathF.Abs((wp - br.Center).Dot(br.Normal));
                                if (MathF.Abs(al) <= br.HalfLength - 0.5f)
                                {
                                    onBridgeSamples++;
                                    if (ac > maxMidAcross) maxMidAcross = ac;
                                }
                            }
                        }
                        GD.Print($"BRIDGE_PATH_AUDIT waypoints={bridgePath.Length} onBridgeSamples={onBridgeSamples} maxAcross={maxMidAcross:F2}m (clearHalfW={br.HalfWidth - TerrainFieldCs.BridgeParapetInset:F2}m) pts=[{string.Join(" -> ", Array.ConvertAll(bridgePath, p => $"({p.X:F1},{p.Y:F1})"))}]");
                        if (onBridgeSamples == 0 || maxMidAcross > br.HalfWidth - TerrainFieldCs.BridgeParapetInset)
                            throw new InvalidOperationException($"Bridge path cut corner or missed deck: onBridge={onBridgeSamples} maxAcross={maxMidAcross:F2}");
                        // Also show a diagonal bridge-crossing guide line on screen for visual inspection!
                        if (_game.CommandController.SelectedSquadIds.Count > 0)
                            _game.World.IssueSquadMoveOrder(_game.CommandController.SelectedSquadIds[0], diagGoal, 0.0f);
                    }
                    _game.Camera3D.FocusOnMeters(new Vector2(-4.0f, 0.0f));
                    _game.Camera3D.SetDistanceImmediate(185.0f);
                    _game.Camera3D.SetYawImmediate(-0.22f);
                    break;
                case 445:
                    SaveFrame("b25d_mountain_pass");
                    // Live melee + cavalry charge clash closeup to verify blood splatters, hoofprints, slash arcs & knockback!
                    var clashOrigin = new Vector2(-28.0f, 2.0f);
                    var pSq = _game.World.SpawnSquad(0, UnitDefs.Infantry, 36, clashOrigin + new Vector2(-3.5f, 0.0f), 0.0f);
                    var pCav = _game.World.SpawnSquad(0, UnitDefs.Cavalry, 12, clashOrigin + new Vector2(-12.0f, -6.0f), 0.35f);
                    var eSq = _game.World.SpawnSquad(1, UnitDefs.Infantry, 36, clashOrigin + new Vector2(3.5f, 0.0f), MathF.PI);
                    _game.World.IssueSquadMoveOrder(pSq.Id, clashOrigin + new Vector2(4.0f, 0.0f), 0.0f);
                    _game.World.IssueSquadMoveOrder(pCav.Id, clashOrigin + new Vector2(3.5f, 0.0f), 0.25f, false, true);
                    _game.World.IssueSquadMoveOrder(eSq.Id, clashOrigin + new Vector2(-4.0f, 0.0f), MathF.PI);
                    _game.Camera3D.FocusOnMeters(clashOrigin);
                    _game.Camera3D.SetDistanceImmediate(46.0f);
                    _game.Camera3D.SetYawImmediate(-0.18f);
                    _game.TimeScale = 1.5f;
                    break;
                case 630:
                    // Capture while live melee is raging (freeze only AFTER capture so slashes/sparks are mid-swing!)
                    SaveFrame("b25d_combat_blood_vfx");
                    _game.TimeScale = 0.0f;
                    if (_game.BattlefieldView3D.ActiveBloodCount == 0 || _game.BattlefieldView3D.ActiveCombatVfxCount == 0)
                        throw new InvalidOperationException($"Missing combat VFX/blood: blood={_game.BattlefieldView3D.ActiveBloodCount} vfx={_game.BattlefieldView3D.ActiveCombatVfxCount}");
                    GD.Print("BATTLEFIELD 2.5D AUDIT PASSED");
                    Quit(0);
                    return true;
            }
        }
        catch (Exception ex)
        {
            GD.PushError(ex.ToString());
            Quit(1);
            return true;
        }
        return false;
    }
}
