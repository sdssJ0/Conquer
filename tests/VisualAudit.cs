using Godot;
using System;
using System.Collections.Generic;
using Conquerer.Sim;

namespace Conquerer.Tests;

/// <summary>Render the actual menu and HUD at fixed camera settings. Requires a graphics device.</summary>
public partial class VisualAudit : SceneTree
{
    private Main game;
    private int frame;
    private readonly List<double> times = new();
    private readonly List<double> cpu = new();
    private readonly List<double> draws = new();
    private string output;

    public override void _Initialize()
    {
        output = OS.GetEnvironment("CONQUERER_AUDIT_PATH");
        if (string.IsNullOrEmpty(output)) output = ProjectSettings.GlobalizePath("res://.godot/game-review/");
        System.IO.Directory.CreateDirectory(output);
        GD.Seed(42);
        game = GD.Load<PackedScene>("res://scenes/main.tscn").Instantiate<Main>();
        game.RosterPath = System.IO.Path.Combine(output, "test-veterans.json");
        Root.AddChild(game);
    }

    private void Capture(string name)
    {
        var image = Root.GetTexture().GetImage();
        if (image == null || image.IsEmpty() || image.SavePng(System.IO.Path.Combine(output, name + ".png")) != Error.Ok)
            throw new InvalidOperationException("Could not capture " + name);
        times.Sort();
        draws.Sort();
        cpu.Sort();
        GD.Print($"VIEW {name} n={times.Count} interval(ms)={times[times.Count/2]:F2}/{times[(int)(times.Count*0.95)]:F2} cpuMain(ms)={cpu[cpu.Count/2]:F2}/{cpu[(int)(cpu.Count*0.95)]:F2} draws={draws[draws.Count/2]}");
        times.Clear();
        draws.Clear();
        cpu.Clear();
    }

    private void MeasureMinimap()
    {
        var terrain = game.World.Terrain;
        var half = game.Camera.GetViewHalfExtentsMeters();
        foreach (int offset in new[] { 0, 24, 48, 72, 96, 120, 144, 168, 192, 216, 240, 1200, 1200, 2400, 2400 })
        {
            int version = terrain.ChunkVersion;
            ulong start = Time.GetTicksUsec();
            game.Hud.SyncMinimap(game.World, new Vector2(offset, 0), half);
            GD.Print($"MINIMAP x={offset} ms={(Time.GetTicksUsec()-start)/1000.0:F3} chunkDelta={terrain.ChunkVersion-version}");
            if (terrain.ChunkVersion != version) throw new System.Exception("Synchronous minimap generation");
        }
    }

    public override bool _Process(double delta)
    {
        try
        {
            frame++;
            if (frame % 90 > 30)
            {
                times.Add(1000*delta);
                cpu.Add(game.World.PerfStats.GetValueOrDefault("frame_total_ms"));
                draws.Add(Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame));
            }
            switch (frame)
            {
                case 90:
                    Capture("menu");
                    game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    break;
                case 180:
                    Capture("campaign");
                    GD.Print($"START selected={game.CommandController.SelectedSquadIds.Count} firstSquad={game.World.Squads[0].Id}");
                    if (!game.CommandController.SelectedSquadIds.Contains(game.World.Squads[0].Id)) throw new System.Exception("No initial squad");
                    if (game.World.MacroPlanner == null || game.World.Fortresses.IsEmpty()) throw new Exception("Campaign missing");
                    MeasureMinimap();
                    game.TimeScale = 0;
                    game.World.FogOfWarEnabled = false;
                    game.World.RefreshVision();
                    game.Camera.Zoom = Vector2.One * 0.20f;
                    game.World.EnvClock.SetTimeOfDay(0.50f);
                    game.World.SyncEnvConditions();
                    break;
                case 270:
                    Capture("midday");
                    game.World.EnvClock.SetTimeOfDay(0.73f);
                    game.World.SyncEnvConditions();
                    break;
                case 360:
                    Capture("dusk");
                    game.World.EnvClock.SetTimeOfDay(0);
                    game.World.SyncEnvConditions();
                    break;
                case 450:
                    Capture("night");
                    game.World.EnvClock.SetTimeOfDay(0.50f);
                    game.World.SyncEnvConditions();
                    game.Camera.FocusOnMeters(new Vector2(190,120));
                    game.Camera.Zoom = Vector2.One * 0.34f;
                    break;
                case 540:
                    Capture("ridge");
                    game.MenuOverlay.ShowMainMenu((int)Main.MapMode.RiverValley);
                    game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    game.CommandController.ClearSelection();
                    game.Camera.Zoom = Vector2.One * 0.64f;
                    break;
                case 630:
                    Capture("river");
                    game.CommandController.ActionSelectAllPlayerSquads();
                    break;
                case 720:
                    Capture("selected");
                    game.CommandController.ActionGuardSelected();
                    break;
                case 810:
                    Capture("guard");
                    game.MenuOverlay.ShowMainMenu((int)Main.MapMode.FieldPractice);
                    game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    if (game.World.MacroPlanner != null || !game.World.IsInfiniteWorld) throw new Exception("Field mode");
                    game.Hud.GetNode<Button>("%BtnTestSpear").EmitSignal(BaseButton.SignalName.Pressed);
                    break;
                case 930:
                    Capture("field");
                    bool found = false;
                    foreach (var squad in game.World.Squads)
                        if (squad.Faction == 0 && squad.UnitType == Conquerer.Data.UnitDefs.Spearman && squad.SoldierIds.Count > 0) found = true;
                    if (!found) throw new Exception("Spear reinforcement failed");
                    game.MenuOverlay.ShowMainMenu((int)Main.MapMode.InfiniteWorld);
                    game.MenuOverlay.GetNode<Button>("%BtnPrimary").EmitSignal(BaseButton.SignalName.Pressed);
                    int first = game.World.Squads[0].SoldierIds[0];
                    VeterancySystem.GrantXp(game.World, first, 280);
                    game._UnhandledInput(new InputEventKey { Keycode = Key.F5, Pressed = true });
                    game.MenuOverlay.ShowPauseMenu(game.CurrentMapMode);
                    game.MenuOverlay.GetNode<Button>("%BtnMainMenu").EmitSignal(BaseButton.SignalName.Pressed);
                    var carry = game.MenuOverlay.GetNode<Button>("%BtnRestart");
                    if (!carry.Visible) throw new Exception("Roster option missing");
                    carry.EmitSignal(BaseButton.SignalName.Pressed);
                    if (game.World.Kernel.RankArr[game.World.Squads[0].SoldierIds[0]] != VeterancySystem.RankElite)
                        throw new Exception("Campaign roster not restored");
                    GD.Print("ROSTER UI PASSED");
                    GD.Print("VISUAL AUDIT COMPLETE");
                    Quit();
                    break;
            }
        }
        catch (Exception e)
        {
            GD.PushError(e.ToString());
            Quit(1);
        }
        return false;
    }
}
