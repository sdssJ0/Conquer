using System;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Tests;

// Godot_console --headless --path . --script res://tests/OrderRegression.cs
public partial class OrderRegression : SceneTree
{
    public override void _Initialize()
    {
        try
        {
            PatrolQueue();
            TemporaryPursuit();
            DeferredLeg();
            ColdWindow();
            RestingArchers();
            GD.Print("ORDER REGRESSION PASSED");
            Quit(0);
        }
        catch (Exception ex)
        {
            GD.PushError(ex.ToString());
            Quit(1);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static BattleWorld Scenario(bool archer, float distance, out Squad player, out Squad enemy)
    {
        var w = new BattleWorld(42) { AiEnabled = false, FogOfWarEnabled = false };
        player = w.SpawnSquad(0, archer ? UnitDefs.Archer : UnitDefs.Infantry, 1, Vector2.Zero, 0, 1);
        enemy = w.SpawnSquad(1, UnitDefs.Infantry, 1, new Vector2(distance, 0), MathF.PI, 1);
        w.EnsureNavGridReady();
        return w;
    }

    private static void Until(BattleWorld w, Func<bool> done, string message)
    {
        for (int i = 0; i < 360 && !done(); ++i) w.Step();
        Check(done(), message);
    }

    private static void PatrolQueue()
    {
        var w = Scenario(false, 75, out var sq, out var enemy);
        var first = new Vector2(9, 0);
        var second = new Vector2(9, 9);
        var third = new Vector2(0, 9);
        FieldOrders.StartPatrol(w, sq, first);
        FieldOrders.StartPatrol(w, sq, second, append: true);
        w.IssueSquadMoveOrder(sq.Id, third, 0, append: true, forceFormation: true);
        FieldOrders.Attack(w, sq, enemy.Id, append: true, clickPosOpt: enemy.AnchorPos + Vector2.Up);
        Check(sq.Orders.Targets().Length == 3 && sq.PatrolEnd == first, "Shift orders changed the current patrol");
        Until(w, () => sq.PatrolEnd == second, "Patrol reversed before queued patrol");
        Check(sq.PatrolStart.DistanceTo(first) <= FieldOrders.PatrolArriveRadiusM, "Queued patrol started prematurely");
        Until(w, () => sq.OrderKind == OrderKind.Move, "Second patrol ignored queued move");
        Check(sq.ForceFormation && sq.ResumeOrderKind == OrderKind.Hold && sq.Orders.HasPending,
            "Queued move lost formation, retained patrol, or consumed the attack");
        Until(w, () => sq.AttackId == enemy.Id, "Queued attack did not start");
        Check(sq.AttackOffset.IsEqualApprox(Vector2.Up) && !sq.Orders.HasPending, "Attack offset or queue corrupted");
        w.FogOfWarEnabled = true;
        w.Kernel.VisibilityTierArr[enemy.SoldierIds[0]] = 0;
        FieldOrders.Step(w);
        Check(sq.AttackId < 0 && sq.PathWaypoints.Length == 0 && sq.OrderKind == OrderKind.Hold,
            "Manual attack continued after loss of sight");

        w.FogOfWarEnabled = false;
        FieldOrders.StartPatrol(w, sq, first);
        FieldOrders.Attack(w, sq, enemy.Id, append: true);
        Until(w, () => sq.AttackId == enemy.Id, "Patrol ignored a direct Shift attack");
    }

    private static void TemporaryPursuit()
    {
        var w = Scenario(false, 15, out var sq, out var enemy);
        var end = new Vector2(0, 10);
        FieldOrders.StartPatrol(w, sq, end);
        w.IssueSquadMoveOrder(sq.Id, new Vector2(0, 21), 0, append: true);
        w.Step();
        Check(sq.AutoEngaging && sq.AttackId == enemy.Id && sq.Orders.HasPending,
            "Patrol interception discarded queued move");
        w.FogOfWarEnabled = true;
        w.Kernel.VisibilityTierArr[enemy.SoldierIds[0]] = 0;
        FieldOrders.Step(w);
        Check(!sq.AutoEngaging && sq.AttackId < 0 && sq.OrderKind == OrderKind.Patrol
            && sq.PatrolEnd == end && sq.PatrolToEnd && sq.Orders.HasPending,
            "Lost sight of temporary target without resuming original patrol");
        w.FogOfWarEnabled = false;
        Until(w, () => sq.AutoEngaging, "Patrol did not reacquire visible contact");
        w.IssueSquadMoveOrder(sq.Id, new Vector2(-18, 0), MathF.PI, forceMarch: true);
        for (int i = 0; i < 15; ++i) w.Step();
        Check(sq.ForceMarch && sq.OrderKind == OrderKind.ForceMove && sq.AttackId < 0
            && !sq.AutoEngaging && !sq.Orders.HasPending && sq.ResumeOrderKind == OrderKind.Hold
            && w.GetSquadCentroid(sq.Id).X < 0, "Force move did not disengage and replace patrol");
        FieldOrders.StartGuard(w, sq);
        w.Step();
        Check(sq.AutoEngaging, "Guard did not engage");
        FieldOrders.Stop(w, sq);
        w.Step();
        Check(!sq.AutoEngaging && sq.OrderKind == OrderKind.Hold && sq.AttackId < 0, "Stop resumed an old guard");
    }

    private static void ColdWindow()
    {
        var w = new BattleWorld(42) { AiEnabled = false, FogOfWarEnabled = false, IsInfiniteWorld = true };
        using var stream = w.RoadStream;
        w.Terrain.SetupInfiniteStream(new WorldGen(303));
        w.EnsureNavGridReady();
        var sq = w.SpawnSquad(0, UnitDefs.Infantry, 2, new Vector2(300, 0), 0, 2);
        var planner = w.NavGrid.Planner;
        int version = w.Terrain.ChunkVersion;
        w.IssueSquadMoveOrder(sq.Id, new Vector2(315, 0), 0);
        Check(planner.IsOrderDeferred(sq.Id) && w.Terrain.ChunkVersion == version, "Cold click generated terrain");
        w.Step();
        FieldOrders.Stop(w, sq);
        Check(!planner.HasDeferredOrders, "Stop during survey");
        var goal = new Vector2(300, 8);
        w.IssueSquadMoveOrder(sq.Id, new Vector2(310, 0), 0);
        w.IssueSquadMoveOrder(sq.Id, goal, 1, true);
        for (int i = 0; i < 500 && planner.HasDeferredOrders; ++i)
        {
            System.Threading.Thread.Sleep(2);
            w.Step();
        }
        Check(!planner.HasDeferredOrders && sq.TargetPos.DistanceTo(goal) < 3 && sq.ForceMarch,
            $"Cold replacement lost or stale order applied, target={sq.TargetPos}");
        GD.Print("COLD ORDER PASSED");
    }

    private static void DeferredLeg()
    {
        var w = Scenario(false, 75, out var sq, out _);
        var planner = w.NavGrid.Planner;
        // Simulate a window request waiting for terrain on a flat world where it cannot be drained.
        planner.EnqueueDeferredOrder(sq.Id, sq.AnchorPos, new Vector2(30, 0), 0, false, false);
        sq.OrderKind = OrderKind.Move;
        FieldOrders.StartPatrol(w, sq, new Vector2(30, 20), append: true);
        w.Step();
        Check(sq.OrderKind == OrderKind.Move && sq.Orders.HasPending, "Deferred path was mistaken for an arrival");
        FieldOrders.Stop(w, sq);
        Check(!planner.IsOrderDeferred(sq.Id) && !sq.Orders.HasPending, "Stop left a deferred path or queued leg");
    }

    private static void RestingArchers()
    {
        var w = Scenario(true, 15, out var sq, out var enemy);
        var k = w.Kernel;
        int sid = sq.SoldierIds[0];
        float lastShot = k.LastRangedFireTimeArr[sid];
        FieldOrders.StartRest(w, sq);
        for (int i = 0; i < 90; ++i) w.Step();
        Check(sq.IsResting && k.LastRangedFireTimeArr[sid] == lastShot && w.Flights.Active.Count == 0,
            "Resting archer initiated fire");
        FieldOrders.Stop(w, sq);
        Until(w, () => k.LastRangedFireTimeArr[sid] > lastShot, "Archer did not shoot when released");
        lastShot = k.LastRangedFireTimeArr[sid];
        var aim = w.GetSquadCentroid(enemy.Id);
        float enemyHp = k.HpArr[enemy.SoldierIds[0]];
        w.SpawnProjectile(aim - Vector2.Right, aim, Vector2.Right * 10, 0, sid, 10, 0.1f);
        FieldOrders.StartRest(w, sq);
        for (int i = 0; i < 45; ++i) w.Step();
        Check(k.HpArr[enemy.SoldierIds[0]] < enemyHp && sq.IsResting && k.LastRangedFireTimeArr[sid] == lastShot,
            "A previous arrow landing interrupted rest");
        var target = w.GetSquadCentroid(sq.Id);
        float hp = k.HpArr[sid];
        w.SpawnProjectile(target + Vector2.Right, target, Vector2.Left * 10, 1, enemy.SoldierIds[0], 18, 0.1f);
        for (int i = 0; i < 8; ++i) w.Step();
        Check(k.HpArr[sid] < hp && !sq.IsResting && !sq.HoldPosition, "Incoming damage did not interrupt rest");
        Until(w, () => k.LastRangedFireTimeArr[sid] > lastShot, "Archer failed to resume shooting after rest");
    }
}
