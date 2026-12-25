using Godot;
using System;
using System.IO;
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
        GD.Print($"CAPTURED 25D {name} | avgLum={avgLum:F3} is25D={_game.Is25DMode} trees={v3.ActiveTreeCount} pines={v3.ActivePineCount} boulders={v3.ActiveBoulderCount} shrubs={v3.ActiveShrubCount} soldiers={v3.ActiveSoldierCount} fires={v3.ActiveFireCount} syncMs={v3.LastSyncMs:F2}");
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
                    _game.Camera3D.SetDistanceImmediate(96.0f);
                    _game.Camera3D.SetYawImmediate(-0.20f);
                    _game.World.EnvClock.SetTimeOfDay(0.86f); // 20:38 evening/night WITH Fog of War ON!
                    _game.World.SyncEnvConditions();
                    break;
                case 178:
                    SaveFrame("b25d_infinite_night_fow");
                    _game.World.FogOfWarEnabled = false;
                    _game.World.RefreshVision();
                    _game.Camera3D.FocusOnMeters(new Vector2(190.0f, 120.0f));
                    _game.Camera3D.SetDistanceImmediate(116.0f);
                    _game.Camera3D.SetYawImmediate(-0.35f);
                    _game.World.EnvClock.SetTimeOfDay(0.44f);
                    _game.World.SyncEnvConditions();
                    break;
                case 215:
                    SaveFrame("b25d_mountain_day");
                    _game.Camera3D.SetYawImmediate(0.42f); // verify Q/E rotation from another angle!
                    _game.World.EnvClock.SetTimeOfDay(0.73f);
                    _game.World.SyncEnvConditions();
                    break;
                case 238:
                    SaveFrame("b25d_mountain_dusk");
                    // Scan a 1200m x 1200m macro region to verify plains + towering continuous mountain range provinces
                    float minH = float.PositiveInfinity, maxH = float.NegativeInfinity;
                    var bestPeak = new Vector2(360.0f, -240.0f);
                    for (float y = -600.0f; y <= 600.0f; y += 32.0f)
                    {
                        for (float x = -600.0f; x <= 600.0f; x += 32.0f)
                        {
                            float hh = _game.World.Terrain.GetHeight(new Vector2(x, y));
                            if (hh < minH) minH = hh;
                            if (hh > maxH) { maxH = hh; bestPeak = new Vector2(x, y); }
                        }
                    }
                    GD.Print($"MACRO_TERRAIN_SCAN 1200m: minH={minH:F1}m maxH={maxH:F1}m peakPos=({bestPeak.X:F0},{bestPeak.Y:F0})");
                    _game.Camera3D.FocusOnMeters(bestPeak);
                    _game.Camera3D.SetDistanceImmediate(225.0f);
                    _game.Camera3D.SetYawImmediate(-0.48f);
                    _game.World.EnvClock.SetTimeOfDay(0.42f);
                    _game.World.SyncEnvConditions();
                    break;
                case 278:
                    SaveFrame("b25d_range_panorama");
                    _game.CurrentMapMode = (int)Main.MapMode.MountainPass;
                    _game.Call("OnResetBattle");
                    _game.TimeScale = 0.0f;
                    _game.Set25DMode(true);
                    _game.World.FogOfWarEnabled = false;
                    _game.World.EnvClock.SetTimeOfDay(0.42f);
                    _game.World.SyncEnvConditions();
                    _game.Camera3D.FocusOnMeters(new Vector2(-4.0f, 0.0f));
                    _game.Camera3D.SetDistanceImmediate(185.0f);
                    _game.Camera3D.SetYawImmediate(-0.22f);
                    break;
                case 302:
                    SaveFrame("b25d_mountain_pass");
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
