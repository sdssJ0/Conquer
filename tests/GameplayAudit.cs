using Godot;
using System;
using Conquerer.Data;
using Conquerer.Sim;

namespace Conquerer.Tests;

/// <summary>Observational balance probe, no target win rates. Run as a headless SceneTree.</summary>
public partial class GameplayAudit : SceneTree
{
    public override void _Initialize()
    {
        try
        {
            var world = new BattleWorld(42);
            var unit = world.SpawnSquad(0, UnitDefs.Cavalry, 1, Vector2.Zero, 0);
            var general = world.Generals.AttachGeneralToSquad(world, unit);
            int id = general.SoldierId;
            foreach (float gain in new[] { 0f, 100f, 160f })
            {
                VeterancySystem.GrantXp(world, id, gain);
                GD.Print($"GENERAL rank={world.Kernel.RankArr[id]} hp={world.Kernel.HpArr[id]}/{world.Kernel.GetSoldierMaxHp(id)}");
            }

            TimedHit(world);
            foreach (bool forced in new[] { false, true }) Withdraw(world, forced);
            foreach (int seed in new[] { 42, 101, 303 })
            foreach (bool swap in new[] { false, true })
            foreach (bool support in new[] { false, true })
                Screen(world, seed, swap, support);
            GD.Print("MATCH mode,meters,seed,swapped,a,b,nA,nB,aliveA,aliveB,firstDeathTick,endTick,veteransA,veteransB,shots,damagingHits");
            StringName[] types = { UnitDefs.Infantry, UnitDefs.Archer, UnitDefs.Cavalry };
            foreach (bool budget in new[] { false, true })
            foreach (int distance in new[] { 12, 32 })
            for (int a = 0; a < types.Length; a++)
            for (int b = a + 1; b < types.Length; b++)
            foreach (int seed in new[] { 42, 101, 303 })
            foreach (bool swap in new[] { false, true })
                Match(world, types[a], types[b], budget, distance, seed, swap);
            GD.Print("GAMEPLAY AUDIT COMPLETE");
            Quit();
        }
        catch (Exception e)
        {
            GD.PushError(e.ToString());
            Quit(1);
        }
    }

    private static void TimedHit(BattleWorld w)
    {
        w.Reset(42);
        w.AiEnabled = w.FogOfWarEnabled = false;
        var a = w.SpawnSquad(0, UnitDefs.Infantry, 1, new Vector2(-8,0), 0);
        var b = w.SpawnSquad(1, UnitDefs.Infantry, 1, Vector2.Zero, 0);
        w.EnsureNavGridReady();
        for (int i = 0; i < 300; i++) w.Step();
        var k = w.Kernel;
        int sid = b.SoldierIds[0];
        var target = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
        w.SpawnProjectile(target - Vector2.Right, target, Vector2.Right * 10, 0, a.SoldierIds[0], 18, 0.1f);
        for (int i = 0; i < 110; i++)
        {
            w.Step();
            if (i < 6 || i == 30 || i == 109)
                GD.Print($"ARROW t={w.SimTime:F3} hp={k.HpArr[sid]} attackRate={k.CombatScale(k.HandlesArr[sid]).W}");
        }
    }

    private static void Withdraw(BattleWorld w, bool forced)
    {
        w.Reset(42);
        w.AiEnabled = w.FogOfWarEnabled = false;
        var a = w.SpawnSquad(0, UnitDefs.Infantry, 18, new Vector2(-2,0), 0, 6);
        w.SpawnSquad(1, UnitDefs.Infantry, 18, new Vector2(2,0), MathF.PI, 6);
        w.EnsureNavGridReady();
        for (int i = 0; i < 45; i++) w.Step();
        var k = w.Kernel;
        int contact = a.SoldierIds.FindAll(id => k.EngagedIdArr[id] >= 0).Count;
        float x = w.GetSquadCentroid(a.Id).X;
        w.IssueSquadMoveOrder(a.Id, new Vector2(-18, 0), MathF.PI, forced);
        for (int i = 1; i <= 180; i++)
        {
            w.Step();
            if (i == 15 || i == 60 || i == 180)
                GD.Print($"WITHDRAW forced={forced} initialContact={contact} tick={i} retreat={x-w.GetSquadCentroid(a.Id).X:F2} alive={w.BlueAlive} engaged={a.SoldierIds.FindAll(id => k.EngagedIdArr[id] >= 0).Count}");
        }
    }

    // Keep the 12-man screen and attacking line identical, swap six reserve soldiers.
    private static void Screen(BattleWorld w, int seed, bool swap, bool support)
    {
        w.Reset(seed);
        w.AiEnabled = w.FogOfWarEnabled = w.MoraleEnabled = false;
        int side = swap ? 1 : 0;
        int sign = swap ? -1 : 1;
        float facing = swap ? MathF.PI : 0;
        var line = w.SpawnSquad(side, UnitDefs.Infantry, 12, new Vector2(-8 * sign, 0), facing, 6);
        var reserve = w.SpawnSquad(side, support ? UnitDefs.Archer : UnitDefs.Infantry, 6, new Vector2(-14 * sign, 0), facing, 6);
        var attack = w.SpawnSquad(1-side, UnitDefs.Infantry, 18, new Vector2(16 * sign, 0), MathF.PI-facing, 6);
        w.EnsureNavGridReady();
        w.RefreshVision();
        w.IssueSquadMoveOrder(attack.Id, reserve.AnchorPos, MathF.PI-facing);
        if (!support) w.IssueSquadMoveOrder(reserve.Id, line.AnchorPos, facing);
        for (int tick = 0; tick < 1350 && w.BlueAlive > 0 && w.RedAlive > 0; tick++) w.Step();
        int front = w.GetSquadAliveCount(line.Id), rear = w.GetSquadAliveCount(reserve.Id);
        GD.Print($"SUPPORT seed={seed} swap={swap} archers={support} own={front+rear} enemy={w.GetSquadAliveCount(attack.Id)} ticks={w.TickCount}");
    }

    // Fixed front, both melee lines push through the center. Archers fire from spawn.
    // Currency mode ignores manpower, city discounts and indivisible batches.
    private static void Match(BattleWorld w, StringName a, StringName b, bool budget, int distance, int seed, bool swap)
    {
        w.Reset(seed);
        w.AiEnabled = w.FogOfWarEnabled = w.MoraleEnabled = false;
        w.VeterancyEnabled = true;
        int Count(StringName type) => budget ? (int)(110 / LogisticsDefs.UnitRecruitDefs[type].Coin) : 18;
        Squad Add(int side, StringName type)
        {
            float spacing = UnitDefs.GetDef(type).slot_spacing;
            return w.SpawnSquad(side, type, Count(type), new Vector2((side - 0.5f) * distance, 0),
                side == 0 ? 0 : MathF.PI, 6, spacing, spacing);
        }
        var left = Add(0, swap ? b : a);
        var right = Add(1, swap ? a : b);
        w.EnsureNavGridReady();
        w.RefreshVision();
        foreach (var sq in new[] { left, right })
            if (sq.UnitType != UnitDefs.Archer)
                w.IssueSquadMoveOrder(sq.Id, -sq.AnchorPos, sq.Faction == 0 ? 0 : MathF.PI);

        int first = -1, shots = 0, hits = 0;
        w.ArrowEnvironmentEvent = (_, _, impact, _) => { if (!impact) shots++; };
        for (int tick = 1; tick <= 1350; tick++)
        {
            bool inFlight = w.Flights.Active.Count > 0;
            int before = shots;
            w.Step();
            if (inFlight || shots != before) hits += w.Flights.OutHitVictims.Length;
            if (w.DeadCount > 0 && first < 0) first = tick;
            if (w.BlueAlive == 0 || w.RedAlive == 0) break;
        }
        var x = VeterancySystem.GetSquadSummary(w, swap ? right : left);
        var y = VeterancySystem.GetSquadSummary(w, swap ? left : right);
        w.ArrowEnvironmentEvent = null;
        GD.Print($"MATCH {(budget ? "coin" : "equal")},{distance},{seed},{swap},{a},{b},{Count(a)},{Count(b)},{x.Alive},{y.Alive},{first},{w.TickCount},{x.Veterans+x.Elites},{y.Veterans+y.Elites},{shots},{hits}");
    }
}
