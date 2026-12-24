using System;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Tests;

/// <summary>Run with Godot .NET --headless --script res://tests/LeaderRegression.cs.</summary>
public partial class LeaderRegression : SceneTree
{
    public override void _Initialize()
    {
        try
        {
            VerifyMaxHp();
            VerifyCommandTransfer();
            VerifyRecycledSlot();
            GD.Print("LEADER REGRESSION PASSED");
            Quit();
        }
        catch (Exception e)
        {
            GD.PushError(e.ToString());
            Quit(1);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Near(float actual, float expected, string label) =>
        Check(MathF.Abs(actual - expected) < 0.001f, $"{label} expected {expected}, got {actual}");

    private static void VerifyMaxHp()
    {
        var w = new BattleWorld(42) { AiEnabled = false, FogOfWarEnabled = false };
        var k = w.Kernel;
        var squad = w.SpawnSquad(0, UnitDefs.Cavalry, 1, Vector2.Zero, 0);
        var gen = w.Generals.AttachGeneralToSquad(w, squad);
        int id = gen.SoldierId;
        float commanderHp = k.GetUnitMaxHp(k.UnitTypeIdArr[id]) * GeneralSystem.GeneralMaxHpMult;
        Near(k.GetSoldierMaxHp(id), commanderHp, "Recruit commander");
        k.HpArr[id] -= 20;
        VeterancySystem.GrantXp(w, id, 100);
        Near(k.GetSoldierMaxHp(id), commanderHp * 1.12f, "Veteran commander");
        Near(k.HpArr[id], commanderHp * 1.12f - 20, "Rank protects existing wounds");
        VeterancySystem.GrantXp(w, id, 160);
        float eliteHp = commanderHp * 1.25f;
        Near(k.GetSoldierMaxHp(id), eliteHp, "Elite commander");
        VeterancySystem.RestoreSoldierVeterancy(k, id, 260, VeterancySystem.RankElite);
        Near(k.HpArr[id], eliteHp - 20, "Restoring rank twice preserves wounds");

        var other = w.SpawnSquad(0, UnitDefs.Cavalry, 1, new Vector2(10, 0), 0);
        int sid = other.SoldierIds[0];
        VeterancySystem.RestoreSoldierVeterancy(k, sid, 260, VeterancySystem.RankElite);
        w.Generals.AttachGeneralToSquad(w, other);
        Near(k.GetSoldierMaxHp(sid), eliteHp, "Restore then appoint");
        w.SandboxHealAll();
        Near(k.HpArr[id], eliteHp, "Sandbox heals wounded commander to personal cap");
        Near(k.HpArr[sid], eliteHp, "Sandbox never harms full commander");

        float fieldCap = eliteHp * LogisticsDefs.FieldHealMaxRatio;
        k.HpArr[id] = fieldCap - 0.01f;
        for (int i = 0; i < LogisticsDefs.HealTickInterval; i++) w.Logistics.Step(w, BattleWorld.FixedDt);
        Near(k.HpArr[id], fieldCap, "Field healing scales with personal cap");
        w.Fortresses.CreateSupplyCamp(Vector2.Zero);
        k.HpArr[id] = eliteHp - 0.01f;
        for (int i = 0; i < LogisticsDefs.HealTickInterval; i++) w.Logistics.Step(w, BattleWorld.FixedDt);
        Near(k.HpArr[id], eliteHp, "Garrison heals up to personal cap");
        GD.Print($"PASS leader life {commanderHp} -> {commanderHp * 1.12f} -> {eliteHp}");
    }

    private static void VerifyCommandTransfer()
    {
        var w = new BattleWorld(42) { AiEnabled = false, FogOfWarEnabled = false };
        var k = w.Kernel;
        var army = w.SpawnSquad(0, UnitDefs.Infantry, 8, Vector2.Zero, 0, 4);
        var first = w.Generals.AttachGeneralToSquad(w, army);
        Check(w.Generals.AttachGeneralToSquad(w, army) == first, "Appointment is idempotent");
        Check(w.Generals.TriggerWarcry(w, first), "Initial warcry");
        int detachedId = w.DetachSoldiersToNewSquad(new[] { first.SoldierId }, Vector2.Zero, 0, false);
        var detached = w.GetSquad(detachedId);
        Check(detachedId != army.Id && army.GeneralId < 0 && detached.GeneralId == first.Id
            && first.SquadId == detachedId, "Detached commander leaves old squad");
        Check(!w.Generals.CanTriggerWarcry(w, first), "Detach preserves cooldown");
        Check(w.MergeSquads(new[] { army.Id, detachedId }) == army.Id && w.GetSquad(detachedId) == null
            && first.SquadId == army.Id && army.GeneralId == first.Id, "Merge recovers commander");
        int[] halves = w.SplitSquadHalf(army.Id);
        int actual = k.WorldSquadIdArr[first.SoldierId];
        int other = halves[0] == actual ? halves[1] : halves[0];
        Check(first.SquadId == actual && w.GetSquad(actual).GeneralId == first.Id
            && w.GetSquad(other).GeneralId < 0, "Split follows the commander's soldier");
        var second = w.Generals.AttachGeneralToSquad(w, w.GetSquad(other));
        w.MergeSquads(new[] { other, actual });
        var combined = w.GetSquad(other);
        Check(w.Generals.GetSquadGeneral(combined) == first && first.SquadId == other && second.SquadId == other,
            "Earliest appointee leads, both generals stay bound");
        k.KillSoldierDirect(first.SoldierId, -1, 0);
        Check(!first.Alive && w.Generals.GetSquadGeneral(combined) == null, "Dead general is hidden immediately");
        for (int tick = 0; tick < 15; tick++) w.Generals.Step(w, BattleWorld.FixedDt);
        Check(first.FallenAt >= 0 && w.Generals.GetSquadGeneral(combined) == second, "Surviving general takes over");
        GD.Print("PASS leader split, detach, merge, succession");
    }

    private static void VerifyRecycledSlot()
    {
        var w = new BattleWorld(42);
        var sq = w.SpawnSquad(0, UnitDefs.Infantry, 1, Vector2.Zero, 0);
        var retired = w.Generals.AttachGeneralToSquad(w, sq);
        w.Kernel.RetireSoldiers(new[] { retired.SoldierHandle });
        w.RemoveSquad(sq);
        var fresh = w.SpawnSquad(0, UnitDefs.Infantry, 1, Vector2.Zero, 0);
        int id = fresh.SoldierIds[0];
        Check(id == retired.SoldierId && !retired.Alive && w.Generals.GetGeneralBySoldierId(id) == null
            && !w.Generals.CanTriggerWarcry(w, retired), "Recycled slots cannot inherit commander powers");
        var current = w.Generals.AttachGeneralToSquad(w, fresh);
        for (int tick = 0; tick < 15; tick++) w.Generals.Step(w, BattleWorld.FixedDt);
        Check(w.Generals.GetSquadGeneral(fresh) == current && !retired.Alive
            && retired.FallenAt < 0, "Archiving cannot trigger a death or transfer the retired general");
        GD.Print("PASS leader handle reuse");
    }
}
