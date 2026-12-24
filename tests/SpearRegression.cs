using System;
using Godot;
using Conquerer.Sim;
using Conquerer.Data;

namespace Conquerer.Tests;

public partial class SpearRegression : SceneTree
{
    public override void _Initialize()
    {
        try
        {
            float infantry = Strike(UnitDefs.Infantry);
            float cavalry = Strike(UnitDefs.Cavalry);
            GD.Print($"SPEAR front infantry={infantry:F2} cavalry={cavalry:F2}");
            float high = Strike(UnitDefs.Infantry, -0.32f);
            float low = Strike(UnitDefs.Infantry, 0.32f);
            GD.Print($"SPEAR high={high:F2} low={low:F2}");
            if (high <= infantry || low >= infantry) throw new InvalidOperationException("Slope advantage");
            if (infantry <= 0 || cavalry < infantry * 1.5f)
                throw new InvalidOperationException("Mounted damage bonus absent");
            GD.Print("SPEAR REGRESSION PASSED");
            Quit();
        }
        catch (Exception e) { GD.PushError(e.ToString()); Quit(1); }
    }

    private static float Strike(StringName type, float slope = 0)
    {
        var world = new BattleWorld(97) { FogOfWarEnabled = false, AiEnabled = false };
        if (slope != 0)
        {
            var terrain = world.Terrain;
            terrain.IsFlat = false;
            for (int i = 0; i < terrain.HeightGrid.Length; ++i)
                terrain.HeightGrid[i] = 5 + slope * (terrain.Origin.X + i % terrain.Width * terrain.CellSize);
            world.MarkTerrainDirty();
        }
        var squad = world.SpawnSquad(0, UnitDefs.Spearman, 1, Vector2.Zero, 0);
        if (world.GetSquadComposition(squad.Id)[UnitDefs.Spearman] != 1) throw new InvalidOperationException("Spear count");
        var enemy = world.SpawnSquad(1, type, 1, new Vector2(1.65f, 0), Mathf.Pi);
        int id = enemy.SoldierIds[0];
        float start = world.Kernel.HpArr[id];
        world.EnsureNavGridReady();
        for (int t = 0; t < 90 && world.Kernel.HpArr[id] == start; ++t) world.Step();
        return start - world.Kernel.HpArr[id];
    }
}
