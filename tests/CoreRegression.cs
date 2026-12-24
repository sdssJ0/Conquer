using System;
using Conquerer.Data;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Tests;

public partial class CoreRegression : SceneTree
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void CheckChunkLookup()
    {
        var t = new TerrainFieldCs();
        t.SetInfiniteMode(1, false);
        void Put(int x, float height)
        {
            var grid = new float[TerrainFieldCs.ChunkGridN * TerrainFieldCs.ChunkGridN];
            Array.Fill(grid, height);
            t.PutChunk(x, -1, x * 64, -64, grid, new float[grid.Length], new Vector2[grid.Length]);
        }
        Put(-1, 8);
        Put(15, 17);
        Check(t.GetHeight(-8, -8) == 8 && t.GetHeight(968, -8) == 17, "Chunk slot collision");
        t.RetainChunks(new[] { -1, -1 });
        Check(!t.IsResidentAt(968, -8) && t.GetHeight(-8, -8) == 8, "Evicted chunk still resident");
        Put(-1, 12);
        Check(t.GetHeight(-8, -8) == 12, "Chunk replacement");
        t.SetInfiniteMode(2, false);
        Check(!t.IsResidentAt(-8, -8), "Previous terrain version leaked");
    }

    public override void _Initialize()
    {
        try
        {
            CheckChunkLookup();
            var generator = new WorldGen(303);
            generator.MountainSettings.ridge_warp_amp_m = 29;
            generator.ForestDistribution.macro_forest_wavelength = 222;
            generator.ConfigureCs();
            var worker = generator.CopyForWorker();
            Check(generator.SampleDrainageHeight(new Vector2(300, -500)) ==
                worker.SampleDrainageHeight(new Vector2(300, -500)), "worker tuning");
            worker.ForestDistribution.macro_forest_wavelength = 99;
            Check(generator.ForestDistribution.macro_forest_wavelength == 222, "isolated worker");
            var w = new BattleWorld(42) { AiEnabled = false, FogOfWarEnabled = false };
            Check(w.SpawnSquad(0, "missing_type", 10, Vector2.Zero, 0) == null && w.Squads.Count == 0, "unknown roster");
            var a = w.SpawnSquad(0, UnitDefs.Infantry, 1, new Vector2(-8,0), 0);
            var b = w.SpawnSquad(1, UnitDefs.Infantry, 1, Vector2.Zero, 0);
            Check(w.SpawnSingleSoldierIntoSquad(a, "missing_type", default, 0, default) == -1 &&
                w.AliveCount == 2 && a.Id == 1 && a.SoldierIds.Count == 1, "invalid reinforcement");
            w.EnsureNavGridReady();
            void Advance(int ticks) { for (int i=0; i<ticks; i++) w.Step(); }
            Advance(300);
            int sid = b.SoldierIds[0];
            var k = w.Kernel;
            float Rate() => k.CombatScale(k.HandlesArr[sid]).W;
            void Arrow()
            {
                var target = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                w.SpawnProjectile(target-Vector2.Right, target, Vector2.Right*10, 0, a.SoldierIds[0], 18, 0.1f);
                Advance(4);
                Check(Mathf.IsEqualApprox(Rate(), 0.8f), "arrow suppression at t>10");
            }
            Arrow();
            Advance(55);
            Check(w.Feedback.TryTake(w.TickCount, out var hit) && hit.Type == BattleFeedback.Kind.Suppression &&
                hit.Count == 1, "suppression report");
            Arrow();
            Advance(91);
            Check(!w.Feedback.TryTake(w.TickCount, out _), "no duplicate report on refresh");
            Check(Mathf.IsEqualApprox(Rate(), 0.8f), "refresh without stacking");
            Advance(8);
            Check(Mathf.IsEqualApprox(Rate(), 1), "suppression expiry");
            Check(k.SnapshotBytes == 0 && k.ChangedSoldierCount == 0, "unrequested copies");
            k.PublishDebugSnapshots = true;
            Advance(1);
            Check(k.ChangedSoldierCount == 2 && k.SnapshotBytes > 0, "debug initial snapshot");
            k.PublishDebugSnapshots = false;
            int v = w.TerrainVersion, land = w.LandformVersion;
            w.EnvClock.SetSeason(3);
            Advance(2);
            Check(k.SnapshotBytes == 0 && w.EnvClock.IsRiverFrozen() && w.TerrainVersion > v &&
                w.LandformVersion == land, "freeze updates passage only");
            w.MarkTerrainDirty();
            Check(w.LandformVersion > land, "actual terrain change");
            w.Feedback.Reset();
            VeterancySystem.GrantXp(w, sid, 300);
            Check(!w.Feedback.TryTake(w.TickCount + 15, out _), "enemy promotion private");
            VeterancySystem.GrantXp(w, a.SoldierIds[0], 300);
            Check(w.Feedback.TryTake(w.TickCount + 15, out var rank) && rank.Type == BattleFeedback.Kind.Elite, "promotion");
            var city = new BattleWorld(7) { AiEnabled = false, FogOfWarEnabled = false };
            city.Fortresses.CreateRectangularFortress(new Vector2(20,0),36,30,0,0,"west",2,600);
            city.MarkStructureDirty();
            city.EnsureNavGridReady();
            var outside = new Vector2(-1,0);
            var door = new Vector2(2,0);
            foreach (bool cavalry in new[] { false,true })
            {
                Check(city.CanStepBetween(outside, door, cavalry, 0) && city.CanStepBetween(door, outside, cavalry, 0), "friendly passage");
                Check(!city.CanStepBetween(outside, door, cavalry, 1), "enemy passage");
            }
            Check(city.CanStepBetween(new Vector2(2,8), door, false, 1), "gatehouse walkway");
            var horse = city.SpawnSquad(0,UnitDefs.Cavalry,1,new Vector2(-5,0),0);
            city.IssueSquadMoveOrder(horse.Id,new Vector2(10,0),0);
            for(int i=0;i<220;i++) city.Step();
            Check(city.GetSquadCentroid(horse.Id).X>8,"cavalry reached courtyard");
            GD.Print("PASS CoreRegression");
            Quit();
        }
        catch (Exception ex) { GD.PushError(ex.ToString()); Quit(1); }
    }
}
