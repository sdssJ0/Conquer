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
        var v3 = _game.BattlefieldView3D;
        GD.Print($"CAPTURED 25D {name} | is25D={_game.Is25DMode} trees={v3.ActiveTreeCount} pines={v3.ActivePineCount} boulders={v3.ActiveBoulderCount} shrubs={v3.ActiveShrubCount} soldiers={v3.ActiveSoldierCount} fires={v3.ActiveFireCount} syncMs={v3.LastSyncMs:F2}");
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
                    _game.World.EnvClock.SetTimeOfDay(0.02f);
                    _game.World.SyncEnvConditions();
                    break;
                case 105:
                    SaveFrame("b25d_siege_night");
                    _game.MenuOverlay.ShowMainMenu((int)Main.MapMode.InfiniteWorld);
                    _game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    break;
                case 145:
                    _game.TimeScale = 0.0f;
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
