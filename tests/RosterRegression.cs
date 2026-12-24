using System;
using System.IO;
using Godot;
using Conquerer.Data;
using Conquerer.Sim;

namespace Conquerer.Tests;

public partial class RosterRegression : SceneTree
{
    public override void _Initialize()
    {
        string file = Path.Combine(Path.GetTempPath(), $"conquerer-{Guid.NewGuid():N}.json");
        try
        {
            var w = new BattleWorld(41);
            var blue = w.SpawnSquad(0, UnitDefs.Cavalry, 4, Vector2.Zero, 0);
            int leader = w.Generals.AttachGeneralToSquad(w, blue).SoldierId;
            var red = w.SpawnSquad(1, UnitDefs.Cavalry, 1, new Vector2(70,0), 0);
            int xp = 170;
            foreach (int id in blue.SoldierIds)
                if (leader != id) VeterancySystem.GrantXp(w, id, xp += 50);
            VeterancySystem.GrantXp(w, leader, 120);
            VeterancySystem.GrantXp(w, red.SoldierIds[0], 350);
            var roster = VeteranRoster.Capture(w);
            Check(roster.Soldiers.Length == 4 && roster.Save(file), "capture");
            var next = new BattleWorld(42);
            var start = next.SpawnSquad(0, UnitDefs.Cavalry, 2, Vector2.Zero, 0);
            int chief = next.Generals.AttachGeneralToSquad(next, start).SoldierId;
            int rider = start.SoldierIds.Find(i => i != chief);
            float hp = next.Kernel.GetSoldierMaxHp(chief);
            Check(!VeteranRoster.Capture(next).Save(file), "empty save overwrote roster");
            var loaded = VeteranRoster.Load(file);
            Check(loaded.ApplyToFreshArmy(next) == 2 && loaded.ApplyToFreshArmy(next) == 0, "duplicate or omitted restore");
            Check(next.Kernel.XpArr[chief] == 120 && next.Kernel.XpArr[rider] == 320 &&
                next.Kernel.RankArr[rider] == VeterancySystem.RankElite &&
                Math.Abs(next.Kernel.GetSoldierMaxHp(chief) - hp * 1.12f) < 0.01f, "role, priority or rank mismatch");
            File.WriteAllText(file, "{");
            Check(VeteranRoster.Load(file) == null, "corrupt file accepted");
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(roster with { Version = 2 }));
            Check(VeteranRoster.Load(file) == null, "future version accepted");
            GD.Print("ROSTER REGRESSION PASSED");
            Quit();
        }
        catch (Exception e) { GD.PushError(e.ToString()); Quit(1); }
        finally { File.Delete(file); }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
