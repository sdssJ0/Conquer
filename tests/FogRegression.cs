using System;
using Conquerer.Sim;
using Conquerer.Data;
using Godot;

namespace Conquerer.Tests;
public partial class FogRegression : SceneTree
{
    public override void _Initialize()
    {
        try
        {
            CheckExploration();
            var archery = new BattleWorld(12) { FogOfWarEnabled = true };
            int blue = archery.SpawnSquad(0, UnitDefs.Archer, 1, Vector2.Zero, 0).SoldierIds[0];
            int red = archery.SpawnSquad(1, UnitDefs.Archer, 1, Vector2.Right * 16, Mathf.Pi).SoldierIds[0];
            archery.Kernel.VisibilityTierArr[red] = VisionDefs.Hidden;
            archery.CombatSystem.FireRangedForSoldiers(archery, new[] { blue, red, red, blue }, archery.Kernel);
            if (archery.Flights.Active.Count != 0 || archery.Kernel.AttackCdArr[red] <= 0 ||
                archery.Kernel.AttackCdArr[blue] <= 0) throw new InvalidOperationException("Shot without sight");
            var (north, a) = Start(-63);
            var (south, b) = Start(63);
            for (int i = 0; i < 110; i++)
            {
                north.Step();
                south.Step();
                if (a.AiContacts.Count != 0 || b.AiContacts.Count != 0 ||
                    a.AnchorPos.DistanceSquaredTo(b.AnchorPos) > 0.0001f || a.AiState != b.AiState ||
                    a.TargetPos.DistanceSquaredTo(b.TargetPos) > 0.0001f)
                    throw new InvalidOperationException($"Hidden deployment changed scouting on tick {i}");
            }
            if (north.VisionSystem.IdentifiedEnemies != 0) throw new InvalidOperationException("Hidden count");
            var w = new BattleWorld(3) { FogOfWarEnabled = true };
            w.Fortresses.CreateRectangularFortress(new Vector2(50,0), 30, 22, 0, 1, "west");
            var fort = w.Fortresses.Fortresses[0];
            fort.Discovered = false;
            if (w.GetNearestEnemyFortressInfo(Vector2.Zero).Found) throw new InvalidOperationException("Unseen fort");
            fort.Discovered = true;
            if (!w.GetNearestEnemyFortressInfo(Vector2.Zero).Found) throw new InvalidOperationException("Scouted fort");
            GD.Print("FOG REGRESSION PASSED");
            Quit();
        }
        catch (Exception ex) { GD.PushError(ex.ToString()); Quit(1); }
    }
    private static void CheckExploration()
    {
        var fog = new VisionKernelCs();
        for (int i = 0; i < 16; i++)
        {
            fog.ClearExplored();
            var pos = new Vector2(-60.13f + i * 8, -64.35f);
            var offset = Vector2.FromAngle(i * Mathf.Tau / 16) * VisionDefs.ForwardOffset;
            float scale = i % 2 == 0 ? 1 : 0.63f;
            float rear = 1 - 2 * offset.Length();
            fog.MarkOutside(pos.X, pos.Y, new Vector3(offset.X, offset.Y, scale), 58, 58 * scale, rear,
                -32, -96, 32, -32);
            for (int y = -128; y <= 0; y += 4)
            for (int x = -128; x <= 128; x += 4)
            {
                Vector2 delta = new Vector2(x, y) - pos;
                float along = MathF.Max(0, delta.Normalized().Dot(offset));
                float range = 58 * scale * (along + MathF.Sqrt(rear + along * along));
                bool expected = (x < -32 || x > 32 || y < -96 || y > -32) &&
                    (delta.Length() < 3 || 1 - delta.Length() / range >= VisionKernelCs.ObscuredThreshold);
                if (fog.IsExploredWorld(x, y) != expected)
                    throw new Exception($"Outside fog mismatch at {x},{y} angle={i}");
            }
        }
    }

    private static (BattleWorld, Squad) Start(float y)
    {
        var w = new BattleWorld(55) { AiEnabled = true, FogOfWarEnabled = true };
        w.SpawnSquad(0, UnitDefs.Infantry, 18, new Vector2(-46, y), 0);
        var red = w.SpawnSquad(1, UnitDefs.Infantry, 28, new Vector2(36, 0), Mathf.Pi);
        w.EnsureNavGridReady();
        w.RefreshVision();
        return (w, red);
    }
}
