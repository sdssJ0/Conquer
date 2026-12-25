using Godot;
using System;
using System.IO;
using Conquerer.Sim;

namespace Conquerer.Tests;

/// <summary>
/// Captures side-by-side GPU screenshots for Plan A (3D Lighting Proxy) vs legacy 2D shadows
/// across Afternoon, Dusk, and Night with fortresses, hills, trees, and soldiers.
/// </summary>
public partial class Lighting3DAudit : SceneTree
{
    private Main _game;
    private int _frame;
    private string _outDir;

    public override void _Initialize()
    {
        _outDir = OS.GetEnvironment("LIGHTING_AUDIT_DIR");
        if (string.IsNullOrEmpty(_outDir))
            _outDir = ProjectSettings.GlobalizePath("res://.godot/lighting-audit/");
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
        var l3 = _game.BattlefieldView.Lighting3D;
        GD.Print($"CAPTURED {name} | enabled={_game.BattlefieldView.Lighting3DEnabled} trees={l3.ActiveTreeProxies} pines={l3.ActivePineProxies} boulders={l3.ActiveBoulderProxies} shrubs={l3.ActiveShrubProxies} soldiers={l3.ActiveSoldierProxies} fires={l3.ActiveFireLights} syncMs={l3.LastSyncMs:F2}");
    }

    private void SaveRawProxy(string name)
    {
        var vp = _game.BattlefieldView.Lighting3D.GetNodeOrNull<SubViewport>("LightProxySubViewport");
        var img = vp?.GetTexture()?.GetImage();
        if (img != null && !img.IsEmpty())
            img.SavePng(Path.Combine(_outDir, name + ".png"));
    }

    public override bool _Process(double delta)
    {
        try
        {
            _frame++;
            switch (_frame)
            {
                case 20:
                    // Launch SiegeValley (fortress walls, towers, mountains, forests, armies!)
                    _game.MenuOverlay.ShowMainMenu((int)Main.MapMode.SiegeValley);
                    _game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    break;
                case 40:
                    _game.TimeScale = 0.0f;
                    _game.World.FogOfWarEnabled = false;
                    _game.World.RefreshVision();
                    // Focus between player army, forest edge, and enemy fortress
                    var fortPos = _game.World.Fortresses.Fortresses.Count > 0
                        ? _game.World.Fortresses.Fortresses[0].KeepPos
                        : Vector2.Zero;
                    _game.Camera.FocusOnMeters(fortPos + new Vector2(-18.0f, 6.0f));
                    _game.Camera.Zoom = Vector2.One * 0.62f;
                    _game.World.EnvClock.SetTimeOfDay(0.42f);
                    _game.World.SyncEnvConditions();
                    _game.BattlefieldView.SetLighting3DEnabled(false);
                    _game.Hud.SetLighting3DButtonState(false);
                    break;
                case 58:
                    SaveFrame("lighting3d_off_day");
                    _game.BattlefieldView.SetLighting3DEnabled(true);
                    _game.Hud.SetLighting3DButtonState(true);
                    break;
                case 76:
                    SaveFrame("lighting3d_on_day");
                    SaveRawProxy("lighting3d_raw_day");
                    _game.World.EnvClock.SetTimeOfDay(0.74f); // golden low dusk sun!
                    _game.World.SyncEnvConditions();
                    break;
                case 94:
                    SaveFrame("lighting3d_on_dusk");
                    SaveRawProxy("lighting3d_raw_dusk");
                    _game.World.EnvClock.SetTimeOfDay(0.02f); // midnight moonlight + castle/camp firelight!
                    _game.World.SyncEnvConditions();
                    break;
                case 112:
                    SaveFrame("lighting3d_on_night");
                    SaveRawProxy("lighting3d_raw_night");
                    // Also test Infinite World (mountains + dense forest canopies + villages!)
                    _game.MenuOverlay.ShowMainMenu((int)Main.MapMode.InfiniteWorld);
                    _game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    break;
                case 145:
                    _game.TimeScale = 0.0f;
                    _game.World.FogOfWarEnabled = false;
                    _game.World.RefreshVision();
                    _game.Camera.Zoom = Vector2.One * 0.48f;
                    _game.World.EnvClock.SetTimeOfDay(0.72f);
                    _game.World.SyncEnvConditions();
                    break;
                case 175:
                    SaveFrame("lighting3d_infinite_dusk");
                    SaveRawProxy("lighting3d_raw_infinite");
                    // Also inspect dramatic mountain ridges, forest balls & fortress in daytime Diorama sun (matching concept art!)
                    _game.Camera.FocusOnMeters(new Vector2(190.0f, 120.0f));
                    _game.Camera.Zoom = Vector2.One * 0.42f;
                    _game.World.EnvClock.SetTimeOfDay(0.44f);
                    _game.World.SyncEnvConditions();
                    break;
                case 245:
                    SaveFrame("lighting3d_mountain_day");
                    SaveRawProxy("lighting3d_raw_mountain");
                    _game.World.EnvClock.SetTimeOfDay(0.73f);
                    _game.World.SyncEnvConditions();
                    break;
                case 265:
                    SaveFrame("lighting3d_mountain_dusk");
                    GD.Print("LIGHTING3D AUDIT PASSED");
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
