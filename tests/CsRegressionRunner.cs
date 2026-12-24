using System;
using System.Collections.Generic;
using Conquerer.Audio;
using Conquerer.Data;
using Conquerer.Render;
using Conquerer.Sim;
using Godot;

namespace Conquerer.Tests;

/// <summary>
/// Pure-C# regression &amp; performance verification runner.
/// Run via: Godot_console --headless --path . --script res://tests/CsRegressionRunner.cs
/// Set CONQUERER_SCALE_TEST=1 or wide to run 1000 / 5000 / 10000 soldier scale benchmarks.
/// </summary>
public partial class CsRegressionRunner : SceneTree
{
    public override void _Initialize()
    {
        bool ok = true;
        string aiAudit = OS.GetEnvironment("CONQUERER_AI_AUDIT");
        if (aiAudit == "1")
        {
            RunAiScenarioAudit();
            Quit(0);
            return;
        }

        string scale = OS.GetEnvironment("CONQUERER_SCALE_TEST");
        if (scale == "1" || scale == "wide")
        {
            foreach (int rows in new[] { 5, 25, 50 })
            {
                if (!RunLargeBattle(rows, true, scale == "1")) { ok = false; break; }
            }
            Quit(ok ? 0 : 1);
            return;
        }

        ok &= TestUnitDefsAndResources();
        ok &= TestEnvClockAndWeather();
        ok &= TestTerrainAndLandforms();
        ok &= TestFortressSiegeAndGatehouse();
        ok &= TestMoraleLogisticsAndFog();
        ok &= TestCommandExpansion();
        ok &= TestPhase2FormationPresetsAndSplit();
        ok &= TestPhase3GradualMoraleAndProvost();
        ok &= TestPhase4SanitySleepFogAndNightRaid();
        ok &= TestGeneralTraitsIntelAndTutorialScenarios();
        ok &= TestNewFortressCouriersVillageRestAndAvatarGameOver();
        ok &= TestStancesCapturedDispatchBodyguardDynamicEventsAndAudio();
        ok &= TestGrainLogisticsVillagesConvoysAndSiegeStarvation();
        ok &= TestCommanderWasdVisionAndEvasiveScout();
        ok &= TestStaminaAndSprint();
        ok &= TestMultiFactionDiplomacy();
        ok &= TestParleyReputationAndBearing();
        ok &= TestVillagesAndWorldEvents();
        ok &= TestVeterancySystem();
        ok &= TestGeneralSystem();
        ok &= TestInfiniteFogAndStreaming();
        ok &= TestUniversalAiTactics();
        ok &= TestUnitMaterials();
        ok &= TestBattlefieldViewHeadless();
        ok &= RunLargeBattle(6, false, false);
        ok &= RunLargeBattle(10, false, false);
        ok &= RunLargeBattle(10, true, false);

        GD.Print(ok ? "ALL C# REGRESSION CHECKS PASSED" : "C# REGRESSION FAILED");
        Quit(ok ? 0 : 1);
    }

    private static bool Assert(bool cond, string msg)
    {
        if (!cond) GD.PushError($"[FAIL] {msg}");
        return cond;
    }

    private static bool TestUnitDefsAndResources()
    {
        var inf = UnitDefs.GetDef(UnitDefs.Infantry);
        var arc = UnitDefs.GetDef(UnitDefs.Archer);
        var cav = UnitDefs.GetDef(UnitDefs.Cavalry);
        bool ok = Assert(inf != null && inf.max_hp > 0, "Infantry UnitDefResource loaded")
            & Assert(arc != null && arc.ranged, "Archer UnitDefResource loaded")
            & Assert(cav != null && cav.is_mounted, "Cavalry UnitDefResource loaded");
        if (ok) GD.Print("PASS: UnitDefs & .tres C# resources");
        return ok;
    }

    private static bool TestEnvClockAndWeather()
    {
        var w = new BattleWorld(42);
        w.SetupRiverValleyDemo(101, 42);
        w.EnvClock.SetTimeOfDay(0.0f); // midnight
        w.SyncEnvConditions();
        bool ok = Assert(w.EnvClock.GetVisionMultiplier() < 0.7f, "Night reduces vision");
        w.EnvClock.set_season(3); // winter
        w.SyncEnvConditions();
        ok &= Assert(w.EnvClock.IsRiverFrozen(), "Winter freezes river");
        ok &= Assert(w.EnvClock.GetSpeedMultiplier() < 0.95f, "Winter slows marching");
        w.EnvClock.SetWeather((int)WorldClock.Weather.Fog);
        w.SyncEnvConditions();
        ok &= Assert(w.EnvClock.GetVisionMultiplier() < 0.5f, "Night+Fog further reduces vision");
        if (ok) GD.Print("PASS: EnvClock day/night/season/weather");
        return ok;
    }

    private static bool TestTerrainAndLandforms()
    {
        var gen = new WorldGen(303);
        var planner = new MacroWorldPlanner(gen);
        var terrain = new TerrainField();
        terrain.SetupInfiniteStream(gen, planner);
        var ch = terrain.GetOrGenerateChunk(Vector2I.Zero);
        bool ok = Assert(ch != null && ch.HeightGrid.Length > 0, "Infinite chunk generated in pure C#");
        var trees = gen.ForestDistribution.BuildChunk(new Rect2(0, 0, 64, 64), terrain, Array.Empty<Rect2>());
        ok &= Assert(trees != null, "ForestDistribution.BuildChunk succeeded");
        if (ok) GD.Print($"PASS: Pure-C# WorldGen + ForestDistribution ({trees.Length} trees in chunk 0,0)");
        return ok;
    }

    private static bool TestFortressSiegeAndGatehouse()
    {
        var w = new BattleWorld(42);
        w.SetupSiegeValleyDemo(202, 42);
        bool ok = Assert(!w.Fortresses.IsEmpty(), "Siege Valley fortress created");
        int initialAlive = w.AliveCount;
        for (int i = 0; i < 60; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(w.TickCount == 60 && w.AliveCount > 0 && w.AliveCount <= initialAlive, "Siege Valley stepped 60 ticks cleanly");
        if (ok) GD.Print($"PASS: Siege Valley & FortressSystem ({w.AliveCount}/{initialAlive} alive after 60 ticks)");
        return ok;
    }

    private static bool TestMoraleLogisticsAndFog()
    {
        var w = new BattleWorld(42);
        w.SetupInfiniteWorldDemo(303, 42, true, true);
        w.FogOfWarEnabled = true;
        w.RefreshVision();
        bool ok = Assert(w.VisionSystem.VisionVersion > 0, "VisionSystem computed initial FoW");
        ok &= Assert(w.Logistics.GetCoin(0) > 0, "Logistics initialized player coin");
        for (int i = 0; i < 30; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(w.TickCount == 30, "Infinite world stepped 30 ticks cleanly");
        if (ok) GD.Print($"PASS: Infinite World + FoW + Logistics ({w.Fortresses.Fortresses.Count} forts, {w.AliveCount} alive)");
        return ok;
    }

    private static bool TestCommandExpansion()
    {
        var w = new BattleWorld(42);
        w.SetupDemoBattle(42);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;

        // Clear default squads by creating fresh controlled scenario
        w.Reset(42);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;
        var sq = w.SpawnSquad(0, UnitDefs.Infantry, 10, new Vector2(0, 0), 0.0f, 5);
        var enemy = w.SpawnSquad(1, UnitDefs.Infantry, 6, new Vector2(80, 0), MathF.PI, 3);
        w.EnsureNavGridReady();

        // 1) Rest regenerates stamina & HP, and interrupts on manual Move
        var k = w.Kernel;
        int s0 = sq.SoldierIds[0];
        k.StaminaArr[s0] = 40.0f;
        k.HpArr[s0] = k.GetUnitMaxHp(k.UnitTypeIdArr[s0]) * 0.5f;
        float startHp = k.HpArr[s0];
        FieldOrders.StartRest(w, sq);
        bool ok = Assert(sq.OrderKind == OrderKind.Rest, "Rest order active");
        for (int i = 0; i < 30; i++) w.Step(BattleWorld.FixedDt); // 1 second
        ok &= Assert(k.StaminaArr[s0] > 50.0f && k.HpArr[s0] > startHp, "Rest restored stamina and HP");

        // Manual move interrupts Rest
        w.IssueSquadMoveOrder(sq.Id, new Vector2(5, 0), 0.0f);
        ok &= Assert(sq.OrderKind == OrderKind.Move, "Manual move interrupted Rest");

        // 2) Stop cancels Move
        FieldOrders.Stop(w, sq);
        ok &= Assert(sq.OrderKind == OrderKind.Hold && sq.PathWaypoints.Length == 0, "Stop halted squad");

        // 3) Guard detects visible enemy within 28m and auto-engages, then resumes Guard when enemy leaves leash
        FieldOrders.StartGuard(w, sq, new Vector2(0, 0), 0.0f);
        ok &= Assert(sq.OrderKind == OrderKind.Guard && sq.ResumeOrderKind == OrderKind.Guard, "Guard active");
        // Move enemy into guard radius (18m)
        foreach (int esid in enemy.SoldierIds) { k.PosXArr[esid] = 18.0f; k.PosYArr[esid] = 0.0f; }
        enemy.AnchorPos = new Vector2(18.0f, 0.0f);
        for (int i = 0; i < 20; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(sq.AutoEngaging && sq.AttackId == enemy.Id, "Guard auto-engaged enemy inside 28m radius");

        // Move enemy outside leash (60m) -> squad should release pursuit and resume Guard
        foreach (int esid in enemy.SoldierIds) { k.PosXArr[esid] = 60.0f; k.PosYArr[esid] = 0.0f; }
        enemy.AnchorPos = new Vector2(60.0f, 0.0f);
        for (int i = 0; i < 20; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(!sq.AutoEngaging && sq.OrderKind == OrderKind.Guard, "Guard released leash and resumed Guard");

        // 4) Patrol flips direction upon reaching endpoint
        var patrolGoal = w.GetSquadCentroid(sq.Id) + new Vector2(14, 0);
        FieldOrders.StartPatrol(w, sq, patrolGoal);
        ok &= Assert(sq.OrderKind == OrderKind.Patrol && sq.PatrolToEnd, "Patrol started toward endpoint");
        bool reversed = false;
        for (int i = 0; i < 240; i++)
        {
            w.Step(BattleWorld.FixedDt);
            if (!sq.PatrolToEnd) { reversed = true; break; }
        }
        ok &= Assert(sq.OrderKind == OrderKind.Patrol && reversed, "Patrol reached endpoint and reversed leg");

        if (ok) GD.Print("PASS: Command Expansion (Patrol / Guard / Rest / Stop)");
        return ok;
    }

    private static bool TestPhase2FormationPresetsAndSplit()
    {
        var w = new BattleWorld(42);
        w.Reset(42);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;

        // 1) Mixed squad -> SplitByUnitType produces pure Infantry & Archer squads
        var sqInf = w.SpawnSquad(0, UnitDefs.Infantry, 18, new Vector2(0, 0), 0.0f, 6);
        var sqArc = w.SpawnSquad(0, UnitDefs.Archer, 14, new Vector2(-10, 0), 0.0f, 7);
        var sqCav = w.SpawnSquad(0, UnitDefs.Cavalry, 10, new Vector2(-12, 12), 0.0f, 5);
        int merged = w.MergeSquads(new[] { sqInf.Id, sqArc.Id, sqCav.Id });
        var splitArms = FormationPresets.SplitByUnitType(w, new[] { merged });
        bool ok = Assert(splitArms.Count == 3, $"SplitByUnitType split mixed army into 3 pure arms (got {splitArms.Count})");

        // 2) ExtractAndDeploySubSquad extracts 8 archers directly to hilltop/target while leaving main force intact
        int detId = FormationPresets.ExtractAndDeploySubSquad(w, splitArms, 8, UnitDefs.Archer, new Vector2(28, 12), 0.0f, 4, true);
        var detSq = w.GetSquad(detId);
        ok &= Assert(detSq != null && w.GetSquadAliveCount(detId) == 8 && detSq.Cols == 4,
            $"ExtractAndDeploySubSquad deployed 8 archers with 4 cols (got id={detId}, alive={w.GetSquadAliveCount(detId)})");

        // 3) Free line-width column resizing
        int wideCols = FormationPresets.ComputeColsForLineWidth(18, 1.5f, 18.0f);
        var infSq = w.GetSquad(splitArms[0]);
        FormationPresets.ApplyCols(w, infSq, wideCols);
        ok &= Assert(wideCols >= 10 && infSq.Cols == wideCols, $"ApplyCols resized line width cols={wideCols}");

        // 4) Curve / Ambush Paint deployment
        var curve = new[] { new Vector2(10, -16), new Vector2(18, -6), new Vector2(18, 6), new Vector2(10, 16) };
        bool curveOk = FormationPresets.DeployCurveAmbush(w, new[] { infSq.Id }, curve, new Vector2(36, 0));
        ok &= Assert(curveOk && infSq.ResumeOrderKind == OrderKind.Guard, "DeployCurveAmbush placed curve slots & Guard posture");

        // 5) Army formation presets (CraneWing & CircleCamp)
        var craneRes = FormationPresets.DeployArmyPreset(w, splitArms, ArmyFormationPreset.CraneWing, new Vector2(0, 0), 0.0f);
        ok &= Assert(craneRes.Count >= 3, $"DeployArmyPreset(CraneWing) arranged {craneRes.Count} squads");
        var circleRes = FormationPresets.DeployArmyPreset(w, craneRes, ArmyFormationPreset.CircleCamp, new Vector2(0, 0), 0.0f);
        ok &= Assert(circleRes.Count >= 3, $"DeployArmyPreset(CircleCamp) arranged {circleRes.Count} squads");

        if (ok) GD.Print("PASS: Phase 2 Flexible Split, Line-Width Drag, Curve Paint & Army Presets");
        return ok;
    }

    private static bool TestPhase3GradualMoraleAndProvost()
    {
        var w = new BattleWorld(42);
        w.Reset(42);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;
        w.MoraleEnabled = true;

        var loyalSq = w.SpawnSquad(0, UnitDefs.Infantry, 16, new Vector2(0, 0), 0.0f, 8);
        var provostSq = w.SpawnSquad(0, UnitDefs.Cavalry, 8, new Vector2(-14, 0), 0.0f, 4);
        provostSq.TacticalRole = SquadTacticalRole.Provost;
        w.SpawnSquad(1, UnitDefs.Infantry, 10, new Vector2(36, 0), MathF.PI, 5);
        w.EnsureNavGridReady();

        // Drop loyalSq morale below DesertionMorale (38) -> should detach real physical deserters while main squad stays controllable (Shaken, NOT Routing)
        var k = w.Kernel;
        foreach (int sid in loyalSq.SoldierIds) k.MoraleArr[sid] = 28.0f;
        loyalSq.MoraleAvg = 28.0f;
        w.Discipline.PlayerPolicy = DisciplineSystem.DisciplinePolicy.Lenient;

        for (int i = 0; i < 45; i++) w.Step(BattleWorld.FixedDt); // 1.5s
        Squad deserterSq = null;
        foreach (var sq in w.Squads)
            if (sq.IsDeserter && sq.OriginFaction == 0 && w.GetSquadAliveCount(sq.Id) > 0) { deserterSq = sq; break; }

        bool mainStillControllable = loyalSq.DominantMoraleState <= MoraleDefs.Shaken && loyalSq.RoutingRatio == 0.0f;
        bool ok = Assert(deserterSq != null && mainStillControllable && w.Discipline.TotalDesertersSpawned > 0,
            $"Gradual morale detached physical deserters while keeping main squad controllable (deserter={deserterSq != null}, domState={loyalSq.DominantMoraleState})");

        // Switch policy to Execute and bring provost close -> physical capture executes deserters, boosts morale +24, sets NoDesertUntil, alignment -6
        if (deserterSq != null)
        {
            float alignBefore = w.Reputation.Alignment;
            float moraleBefore = loyalSq.MoraleAvg;
            w.Discipline.PlayerPolicy = DisciplineSystem.DisciplinePolicy.Execute;
            var dPos = w.GetSquadCentroid(deserterSq.Id);
            foreach (int sid in provostSq.SoldierIds) { k.PosXArr[sid] = dPos.X - 2.0f; k.PosYArr[sid] = dPos.Y; }
            provostSq.AnchorPos = dPos - new Vector2(2.0f, 0.0f);

            for (int i = 0; i < 30; i++) w.Step(BattleWorld.FixedDt);
            ok &= Assert(w.Discipline.TotalDesertersExecuted > 0
                && loyalSq.MoraleAvg > moraleBefore + 18.0f
                && loyalSq.NoDesertUntil > w.SimTime + 10.0f
                && w.Reputation.Alignment < alignBefore - 4.0f,
                $"Provost physical execution worked (exec={w.Discipline.TotalDesertersExecuted}, morale={loyalSq.MoraleAvg:F1}, noDesert={loyalSq.NoDesertUntil:F1}, align={w.Reputation.Alignment:F1})");
        }

        if (ok) GD.Print("PASS: Phase 3 Gradual Morale, Real Physical Deserters & Provost Execution");
        return ok;
    }

    private static bool TestPhase4SanitySleepFogAndNightRaid()
    {
        var w = new BattleWorld(42);
        w.Reset(42);
        w.AiEnabled = false;
        w.FogOfWarEnabled = true;
        w.MoraleEnabled = true;
        w.EnvClock.SetTimeOfDay(0.04f); // Night
        w.EnvClock.SetWeather((int)WorldClock.Weather.Fog);
        w.SyncEnvConditions();

        var campSq = w.SpawnSquad(0, UnitDefs.Infantry, 18, new Vector2(0, 0), 0.0f, 6);
        var raiderSq = w.SpawnSquad(1, UnitDefs.Infantry, 10, new Vector2(44, 0), MathF.PI, 5);
        raiderSq.TacticalRole = SquadTacticalRole.NightRaid;
        w.EnsureNavGridReady();

        // 1) Night awake drains SAN
        for (int i = 0; i < 90; i++) w.Step(BattleWorld.FixedDt); // 3s
        bool ok = Assert(campSq.SanityAvg < 99.0f, $"Night awake drained SAN (san={campSq.SanityAvg:F2})");

        // 2) Camp Sleep keeps full squad intact (NO auto-detached sentries!) and rapidly restores SAN
        var k = w.Kernel;
        foreach (int sid in campSq.SoldierIds) k.SanityArr[sid] = 50.0f;
        campSq.SanityAvg = 50.0f;
        int sentryId = FieldOrders.StartCampSleep(w, campSq, spawnSentry: true);
        ok &= Assert(campSq.IsSleeping && sentryId == -1 && w.GetSquadAliveCount(campSq.Id) == 18,
            $"StartCampSleep activates sleep WITHOUT detaching sentries (sentryId={sentryId}, alive={w.GetSquadAliveCount(campSq.Id)})");

        for (int i = 0; i < 60; i++) w.Step(BattleWorld.FixedDt); // 2s
        ok &= Assert(campSq.SanityAvg > 53.0f, $"Camp sleep restored SAN rapidly (san={campSq.SanityAvg:F1})");

        // 3) Unguarded sleeping camp hit by NightRaid within 11m triggers Camp Panic & NightRaid shock!
        float sanBeforeAmbush = campSq.SanityAvg;
        foreach (int sid in raiderSq.SoldierIds) { k.PosXArr[sid] = 8.0f; k.PosYArr[sid] = 0.0f; }
        raiderSq.AnchorPos = new Vector2(8.0f, 0.0f);
        for (int i = 0; i < 30; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(!campSq.IsSleeping && w.SimTime < campSq.CampPanicUntil && campSq.SanityAvg < sanBeforeAmbush - 20.0f && w.Sanity.TotalNightRaidStrikes > 0,
            $"Unguarded NightRaid triggered Camp Panic & first-strike shock (panicUntil={campSq.CampPanicUntil:F1}, san={campSq.SanityAvg:F1}, strikes={w.Sanity.TotalNightRaidStrikes})");

        if (ok) GD.Print("PASS: Phase 4 SAN, Camp Sleep (No Auto-Sentries), Camp Panic & NightRaid Shock");
        return ok;
    }

    private static bool TestGeneralTraitsIntelAndTutorialScenarios()
    {
        // 1) Tutorial Scenario 1: Canyon Ambush (绝谷伏击) + Village Intel revealing Reckless General
        var w1 = new BattleWorld(42);
        w1.SetupCanyonAmbushScenario(42);
        bool ok = Assert(w1.Villages.Villages.Count == 1 && w1.Terrain.GetHeight(new Vector2(0, -26)) > 8.0f
            && w1.Terrain.GetHeight(new Vector2(0, 0)) < 1.0f && w1.IsPointTraversable(new Vector2(0, -26), 0),
            "CanyonAmbush terrain has flat gorge, elevated passable rims & village");

        var intel1 = w1.Villages.GatherIntel(w1, w1.Villages.Villages[0]);
        ok &= Assert(intel1.Success && intel1.NoticeCn.Contains("庞烈") && intel1.NoticeCn.Contains("悍勇"),
            $"Village intel revealed Reckless general trait ({intel1.NoticeCn})");

        // Prisoner interrogation also reveals enemy general trait & pings enemies
        var prisRes = ParleySystem.ResolvePrisoners(w1, new ParleySystem.PendingPrisonerEvent
        {
            Faction = FactionDefs.Imperial,
            UnitType = UnitDefs.Infantry,
            Count = 5,
            Pos = new Vector2(0, 0),
        }, PrisonerAction.Interrogate);
        ok &= Assert(prisRes.Success && prisRes.NoticeCn.Contains("庞烈") && prisRes.NoticeCn.Contains("悍勇"),
            $"Prisoner interrogation revealed general trait ({prisRes.NoticeCn})");

        // 2) Tutorial Scenario 2: Lure Siege (调虎离山) — Reckless castle commander OPENS intact gate (not breached!) and sallies OUT!
        var w2 = new BattleWorld(42);
        w2.SetupLureSiegeScenario(42);
        w2.FogOfWarEnabled = true; // test realistic FoW: wall archers spot bait & share intel with Reckless commander!
        w2.RefreshVision();
        var intel2 = w2.Villages.GatherIntel(w2, w2.Villages.Villages[0]);
        ok &= Assert(intel2.Success && intel2.NoticeCn.Contains("雷震") && intel2.NoticeCn.Contains("悍勇"),
            $"LureSiege village intel revealed castle general trait ({intel2.NoticeCn})");

        FortressSystem.WallSegment gateSeg = null;
        foreach (var seg in w2.Fortresses.WallSegments)
            if (seg.Kind == FortressSystem.KindGate) { gateSeg = seg; break; }

        Squad baitCav = null;
        Squad enemyMain = null;
        foreach (var sq in w2.Squads)
        {
            if (sq.Faction == FactionDefs.Player && sq.UnitType == UnitDefs.Cavalry) baitCav = sq;
            if (sq.Faction == FactionDefs.Imperial && sq.GeneralId > 0) enemyMain = sq;
        }
        ok &= Assert(gateSeg != null && !gateSeg.IsGateOpen && baitCav != null && enemyMain != null,
            "LureSiege initialized closed intact gate, bait cav & reckless commander");
        if (gateSeg != null && baitCav != null && enemyMain != null)
        {
            float startX = enemyMain.AnchorPos.X;
            w2.IssueSquadMoveOrder(baitCav.Id, new Vector2(4.0f, 0.0f), 0.0f);
            bool sawGateOpened = false;
            bool playerCanEnterOpenGate = false;
            for (int t = 0; t < 300; t++)
            {
                w2.Step(BattleWorld.FixedDt);
                if (gateSeg.IsGateOpen && !gateSeg.IsBreached && MathF.Abs(gateSeg.Hp - gateSeg.MaxHp) < 0.01f)
                {
                    sawGateOpened = true;
                    if (!w2.IsBlockedByClosedGate(gateSeg.Center, FactionDefs.Player))
                        playerCanEnterOpenGate = true;
                }
            }
            ok &= Assert(sawGateOpened && playerCanEnterOpenGate && enemyMain.AnchorPos.X < gateSeg.Center.X - 1.5f,
                $"Reckless fortress general opened intact gate and physically exited castle (opened={sawGateOpened}, playerPass={playerCanEnterOpenGate}, startX={startX:F1}, gateX={gateSeg.Center.X:F1}, endX={enemyMain.AnchorPos.X:F1})");
        }

        if (ok) GD.Print("PASS: General Personality Traits, Village/Prisoner Intel & Canyon/LureSiege Tutorial Scenarios");
        return ok;
    }

    private static bool TestVeterancySystem()
    {
        var w = new BattleWorld(42);
        w.Reset(42);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;
        var sq = w.SpawnSquad(0, UnitDefs.Infantry, 5, Vector2.Zero, 0.0f, 5);
        var k = w.Kernel;
        int s0 = sq.SoldierIds[0];
        long h0 = k.HandlesArr[s0];
        float baseMaxHp = k.GetSoldierMaxHp(s0);

        // Apply a temporary timed buff first to verify independence from training rank-up
        k.SetTimedScale(h0, "test_buff", new Vector4(1.1f, 1.0f, 1.0f, 1.0f), 100.0);

        // Grant XP to reach Veteran (Rank 1)
        VeterancySystem.GrantXp(w, s0, VeterancySystem.XpForVeteran);
        bool ok = Assert(k.RankArr[s0] == VeterancySystem.RankVeteran, "Promoted to Veteran");
        ok &= Assert(k.GetSoldierMaxHp(s0) > baseMaxHp * 1.11f, "Veteran boosted MaxHp by 12%");
        var sc1 = k.CombatScale(h0);
        ok &= Assert(MathF.Abs(sc1.X - (1.12f * 1.1f)) < 0.005f, "Training scale multiplies cleanly with independent timed buff");

        // Grant more XP to reach Elite (Rank 2)
        VeterancySystem.GrantXp(w, s0, VeterancySystem.XpForElite - VeterancySystem.XpForVeteran);
        ok &= Assert(k.RankArr[s0] == VeterancySystem.RankElite, "Promoted to Elite");
        ok &= Assert(k.GetSoldierMaxHp(s0) > baseMaxHp * 1.24f, "Elite boosted MaxHp by 25%");

        // Verify kill-driven XP via VeterancySystem.Step
        int s1 = sq.SoldierIds[1];
        k.KillsArr[s1] = 3; // 3 * 45 = 135 XP -> Veteran
        for (int i = 0; i < 15; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(k.RankArr[s1] == VeterancySystem.RankVeteran, "Kill XP promoted soldier automatically in Step");

        if (ok) GD.Print("PASS: VeterancySystem (3-tier XP, MaxHp boost, independent timed buff)");
        return ok;
    }

    private static bool TestGeneralSystem()
    {
        var w = new BattleWorld(42);
        w.Reset(42);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;
        w.MoraleEnabled = true;

        var sq = w.SpawnSquad(0, UnitDefs.Infantry, 8, Vector2.Zero, 0.0f, 4);
        var k = w.Kernel;
        float baseMaxHp = k.GetUnitMaxHp(k.UnitTypeIdArr[sq.SoldierIds[0]]);

        var gen = w.Generals.AttachGeneralToSquad(w, sq, "镇北将军");
        bool ok = Assert(gen != null && gen.Alive && sq.GeneralId == gen.Id, "General attached to squad");
        ok &= Assert(k.GetSoldierMaxHp(gen.SoldierId) > baseMaxHp * 3.1f, "General has 3.2x MaxHp");

        // Step 15 ticks so passive command aura applies to nearby squadmates
        int allySid = sq.SoldierIds[0] == gen.SoldierId ? sq.SoldierIds[1] : sq.SoldierIds[0];
        for (int i = 0; i < 15; i++) w.Step(BattleWorld.FixedDt);
        var auraScale = k.CombatScale(k.HandlesArr[allySid]);
        ok &= Assert(auraScale.X >= 1.09f && auraScale.W >= 1.07f, "Passive general aura boosted nearby ally");

        // Trigger active Warcry skill -> stacks multiplicatively with aura and enters cooldown
        bool cried = w.Generals.TriggerWarcry(w, gen);
        ok &= Assert(cried && !w.Generals.CanTriggerWarcry(w, gen), "Warcry triggered and entered cooldown");
        var cryScale = k.CombatScale(k.HandlesArr[allySid]);
        ok &= Assert(cryScale.X > auraScale.X * 1.25f, "Warcry stacked multiplicatively on top of passive aura");

        // Kill general -> next scan triggers death morale shock on nearby friendlies
        k.MoraleArr[allySid] = 90.0f;
        k.KillSoldierDirect(gen.SoldierId, -1, w.SimTime);
        for (int i = 0; i < 15; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(!gen.Alive && k.MoraleArr[allySid] < 70.0f, "General death triggered local morale shock");

        if (ok) GD.Print("PASS: GeneralSystem (3.2x HP, 22m aura, Warcry burst, death morale shock)");
        return ok;
    }

    private static bool TestUnitMaterials()
    {
        var world = new BattleWorld(42);
        world.Reset(42);
        world.FogOfWarEnabled = false;
        StringName[] keys = { UnitDefs.Infantry, UnitDefs.Archer, UnitDefs.Cavalry, UnitDefs.Spearman };
        for (int i = 0; i < keys.Length; ++i)
            world.SpawnSquad(0, keys[i], 4, new Vector2(i * 10, 0), 0, 2);
        var layer = new EntityBatchLayer();
        layer.Sync(world);
        bool ok = Assert(layer.GetTotalVisibleSoldiers() == 16, "All four families visible");
        var textures = new HashSet<Texture2D>();
        foreach (var key in keys)
        {
            var batch = layer.GetBatch(key);
            ok &= Assert(batch?.Multimesh.VisibleInstanceCount == 4 && textures.Add(batch.Texture)
                && batch.Material is ShaderMaterial mat && mat.GetShaderParameter("spear_batch").AsBool() == (key == UnitDefs.Spearman),
                $"Distinct unit batch and weapon for {key}");
        }
        world.AiEnabled = false;
        world.SpawnSquad(1, UnitDefs.Infantry, 4, new Vector2(42, 0), MathF.PI, 2);
        world.EnsureNavGridReady();
        // A nearby enemy keeps the formation in active simulation. At 30 Hz
        // it takes 12 steady steps to reach the combat threshold of 0.60.
        for (int i = 0; i < 11; i++) world.Step();
        foreach (int id in world.Squads[3].SoldierIds)
            ok &= Assert(world.Kernel.ReadUnitView(id).Brace < 0.60f, "Spear is still lowering");
        world.Step();
        foreach (int id in world.Squads[3].SoldierIds)
            ok &= Assert(world.Kernel.ReadUnitView(id).Brace >= 0.60f, "Ready spearmen lower poles together");
        layer.Sync(world);
        ok &= Assert(layer.GetBatch(UnitDefs.Spearman)?.Multimesh.VisibleInstanceCount == 4, "Ready spear formation stays visible");
        layer.Free();
        var unit = new SimKernel.UnitView { Quiet = true };
        var visual = new SimKernel.Visual { Shield = true };
        int march = EntityBuffers.PackPose(unit, visual, 3, 127);
        unit.Brace = 0.599f;
        int lowering = EntityBuffers.PackPose(unit, visual, 3, 127);
        unit.Brace = 0.60f;
        int brace = EntityBuffers.PackPose(unit, visual, 3, 127);
        ok &= Assert((march >> 21) == 0 && (lowering >> 21) == 6 && (brace >> 21) == 7
            && (int)(float)brace == brace && (brace & 63) == (127 >> 2), "Spear readiness and wetness survive float packing");
        return ok;
    }

    private bool TestBattlefieldViewHeadless()
    {
        var w = new BattleWorld(42);
        w.SetupDemoBattle(42);
        var view = new BattlefieldView();
        Root.AddChild(view);
        view.Setup(w);
        w.Step(BattleWorld.FixedDt);
        view.Sync(w, new InteractionState(), new InteractionState(), Vector2.Zero, new Vector2(80, 60), 1.0f, false, true, w.SimTime);
        bool ok = Assert(view.EntityBatchLayer.GetTotalVisibleSoldiers() > 0, "EntityBatchLayer uploaded visible soldiers");
        ok &= Assert(view.Lighting3D != null && view.Lighting3DEnabled && view.Lighting3D.ActiveSoldierProxies > 0,
            $"LightingProxy3D synced active soldier proxies ({view.Lighting3D?.ActiveSoldierProxies ?? 0})");
        view.SetLighting3DEnabled(false);
        ok &= Assert(!view.Lighting3DEnabled, "LightingProxy3D toggles off cleanly");
        view.SetLighting3DEnabled(true);
        view.QueueFree();
        if (ok) GD.Print($"PASS: BattlefieldView headless sync ({view.EntityBatchLayer.GetTotalVisibleSoldiers()} visible soldiers, {view.Lighting3D.ActiveSoldierProxies} 3D lighting proxies)");
        return ok;
    }

    private static bool RunLargeBattle(int rows, bool ai, bool dense)
    {
        var w = new BattleWorld(42);
        w.Terrain.SetupInfiniteStream(new WorldGen(303));
        w.IsInfiniteWorld = true;
        w.EnsureNavGridReady();

        var blue = new List<Squad>();
        int files = dense ? Math.Min(rows, 10) : rows;
        GD.Print($"Starting {rows * 200} soldiers, frontages {files}, ai={ai}");
        for (int side = 0; side < 2; side++)
        {
            float signX = side == 0 ? 1.0f : -1.0f;
            for (int row = 0; row < rows; row++)
            {
                for (int line = 0; line < 2; line++)
                {
                    float depth = 6.0f + line * 12.0f;
                    if (dense && rows > 10) depth = 6.0f + ((row / files) * 2 + line) * 8.0f;
                    var p = new Vector2(-signX * depth, ((row % files) - (files - 1) * 0.5f) * 15.0f);
                    var sq = w.SpawnSquad(side, line == 0 ? UnitDefs.Infantry : UnitDefs.Archer, 50, p,
                        side == 0 ? 0.0f : MathF.PI, (dense && rows > 10) ? 8 : 5);
                    if (side == 0) blue.Add(sq);
                }
            }
        }
        w.AiEnabled = ai;
        w.RefreshVision();

        var orderMs = new List<float>();
        var timings = new List<float>(180);
        string[] stats = { "orders_ai_ms", "nav_ms", "steering_ms", "combat_ms", "pack_ms", "vision_ms" };
        var samples = new float[stats.Length][];
        for (int i = 0; i < stats.Length; ++i) samples[i] = new float[180];
        long fingerprint = 0;
        int initial = w.AliveCount;
        var k = w.Kernel;

        long stepBytes = 0;
        int gcSteps = 0, peakPending = 0, lastPending = -1, clickChunks = 0;
        int navStart = w.NavGrid.RebuildStamp;
        for (int tick = 0; tick < 180; tick++)
        {
            w.BeginPerfFrame();
            if (tick == 0 || tick == 15 || tick == 30 || tick == 45)
            {
                int version = w.Terrain.ChunkVersion;
                ulong o0 = Time.GetTicksUsec();
                foreach (var sq in blue)
                    w.IssueSquadMoveOrder(sq.Id, new Vector2(sq.UnitType == UnitDefs.Infantry ? 14.0f : -5.0f, sq.AnchorPos.Y), 0.0f);
                orderMs.Add((Time.GetTicksUsec() - o0) * 0.001f);
                clickChunks += w.Terrain.ChunkVersion - version;
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            int gen0 = GC.CollectionCount(0);
            ulong t0 = Time.GetTicksUsec();
            w.Step(BattleWorld.FixedDt);
            stepBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            if (GC.CollectionCount(0) != gen0) gcSteps++;
            timings.Add((Time.GetTicksUsec() - t0) * 0.001f);

            peakPending = Math.Max(peakPending, w.NavGrid.Planner.DeferredCount);
            if (w.NavGrid.Planner.HasDeferredOrders) lastPending = tick;
            for (int i = 0; i < stats.Length; ++i) samples[i][tick] = w.PerfStats.GetValueOrDefault(stats[i]);
            if ((tick + 1) % 30 == 0)
            {
                int n = k.SoldierCount;
                for (int id = 0; id < n; id++)
                {
                    using var arr = new Godot.Collections.Array
                    {
                        fingerprint, id, (int)k.FactionArr[id], k.WorldSquadIdArr[id], k.AliveArr[id] != 0,
                        new Vector2(k.PosXArr[id], k.PosYArr[id]),
                        new Vector2(k.VelXArr[id], k.VelYArr[id]),
                        k.FacingArr[id], k.HpArr[id], k.EngagedIdArr[id], k.KillsArr[id], k.AttackCdArr[id],
                    };
                    fingerprint = GD.Hash(arr);
                }
            }
        }

        GD.Print($"NAV {initial} clickChunks={clickChunks} peakPending={peakPending} lastPendingTick={lastPending} remaining={w.NavGrid.Planner.DeferredCount} windowBuilds={w.NavGrid.RebuildStamp-navStart}");
        GD.Print($"ALLOC {initial} bytes_per_step={stepBytes/180} steps_with_gc={gcSteps}");
        timings.Sort();
        for (int i = 0; i < stats.Length; ++i)
        {
            Array.Sort(samples[i]);
            GD.Print($"STAGE {initial} {stats[i]} median/p95/peak={samples[i][90]:F2}/{samples[i][171]:F2}/{samples[i][^1]:F2}");
        }
        GD.Print($"AI={ai} Battle={initial} survivors={w.AliveCount} orders=[{string.Join(", ", orderMs.ConvertAll(x => x.ToString("F2")))}]ms tick median/p95/peak={timings[90]:F2}/{timings[171]:F2}/{timings[^1]:F2}ms fingerprint={fingerprint}");

        if ((rows == 6 || rows == 10) && OS.GetEnvironment("CONQUERER_VERIFY_BATTLE") == "1")
        {
            long baseline = ai ? 3844269054L : (rows == 6 ? 4170426478L : 1484517789L);
            if (fingerprint != baseline)
                GD.Print($"NOTE: Pure-C# fingerprint={fingerprint} vs legacy GD+C# baseline={baseline}");
        }
        return Assert(initial == rows * 200 && w.AliveCount < initial && w.AliveCount > 0 && w.TickCount == 180,
            $"LargeBattle({rows}, ai={ai}) sanity check");
    }

    private bool TestInfiniteFogAndStreaming()
    {
        var w = new BattleWorld(42);
        w.SetupInfiniteWorldDemo(303, 42, true, true);
        w.FogOfWarEnabled = true;
        w.RefreshVision();

        Squad cav = null;
        foreach (var sq in w.Squads)
            if (sq.Faction == 0 && sq.UnitType == UnitDefs.Cavalry && !sq.IsBodyguard) { cav = sq; break; }
        bool ok = Assert(cav != null, "Infinite world spawns non-avatar blue cavalry");
        if (cav == null) return false;

        // 1) Normal multi-squad FoW restored: distant blue cavalry 260m east opens LIVE clarity + Explored fog!
        for (int i = 0; i < cav.SoldierIds.Count; i++)
            w.Kernel.PosXArr[cav.SoldierIds[i]] += 260.0f;
        cav.AnchorPos += new Vector2(260.0f, 0.0f);
        w.RefreshVision();

        float cavClarity = w.VisionSystem.SampleClarityWorld(cav.AnchorPos);
        bool cavNearbyExplored = w.VisionSystem.IsExploredWorld(cav.AnchorPos + new Vector2(18.0f, 0.0f));
        ok &= Assert(cavClarity > 0.9f, $"Distant blue squad outside NavGrid opens live FoW clarity (got {cavClarity:F3})");
        ok &= Assert(cavNearbyExplored, "Distant blue squad outside NavGrid marks surrounding cells explored");

        var fogLayer = new FogOfWarLayer();
        Root.AddChild(fogLayer);
        fogLayer.Sync(w, cav.AnchorPos, new Vector2(60.0f, 40.0f), false);
        byte maxExp = 0, maxClr = 0;
        var buf = w.Kernel.OutFogRg8;
        for (int i = 0; i < buf.Length; i += 2)
        {
            if (buf[i] > maxExp) maxExp = buf[i];
            if (buf[i + 1] > maxClr) maxClr = buf[i + 1];
        }
        ok &= Assert(maxExp > 200 && maxClr > 200, $"FogOfWarLayer at distant squad uploads open fog (R={maxExp}, G={maxClr})");
        Root.RemoveChild(fogLayer);
        fogLayer.Free();

        // Verify General cavalry visual flag & lookup
        var blueGen = w.Generals.Generals.Find(g => g.Faction == 0 && g.Alive);
        ok &= Assert(blueGen != null && w.Generals.GetGeneralBySoldierId(blueGen.SoldierId) == blueGen,
            "Blue general lookup by SoldierId works");
        ok &= Assert(blueGen != null && w.Kernel.VisualAt(blueGen.SoldierId).IsGeneral,
            "General soldier has IsGeneral visual flag set");

        // Verify TerrainLayer BackgroundStreaming streams cleanly to 1200m
        var tl = new TerrainLayer { BackgroundStreaming = true };
        Root.AddChild(tl);
        var half = new Vector2(80.0f, 50.0f);
        foreach (float dist in new[] { 0.0f, 400.0f, 800.0f, 1200.0f })
        {
            var cam = new Vector2(dist, 0.0f);
            w.UpdateEncounterCamera(cam, true);
            w.StreamCameraFortresses(cam, 260.0f, true);
            for (int f = 0; f < 200; f++)
            {
                tl.Sync(w, cam, half, 0.7f);
                if (tl.PendingChunks.Count == 0) break;
                System.Threading.Thread.Sleep(5);
            }
            ok &= Assert(tl.PendingChunks.Count == 0 && tl.VisibleChunkCount >= 6,
                $"TerrainLayer streams chunks at cam={cam} (vis={tl.VisibleChunkCount}, pending={tl.PendingChunks.Count})");
        }
        Root.RemoveChild(tl);
        tl.Free();

        // Verify single detached cavalry squad can march far east (>120m) while 5 other squads stay idle at (0,0)
        // without NavGrid getting yanked back to camp by VisionSystem/UpdateInfiniteStreaming.
        var wMarch = new BattleWorld(42);
        wMarch.SetupInfiniteWorldDemo(303, 42, false, false);
        wMarch.FogOfWarEnabled = true;
        wMarch.RefreshVision();
        Squad marchCav = null;
        foreach (var sq in wMarch.Squads)
            if (sq.Faction == 0 && sq.UnitType == UnitDefs.Cavalry) { marchCav = sq; break; }
        ok &= Assert(marchCav != null, "March test found blue cavalry");
        if (marchCav != null)
        {
            float startX = marchCav.AnchorPos.X;
            wMarch.IssueSquadMoveOrder(marchCav.Id, new Vector2(startX + 180.0f, marchCav.AnchorPos.Y), 0.0f);
            for (int t = 0; t < 480; t++) wMarch.Step(BattleWorld.FixedDt);
            float midX = marchCav.AnchorPos.X;
            ok &= Assert(midX > startX + 105.0f && wMarch.NavGrid.Origin.X > -64.0f,
                $"Detached cavalry must cross past initial NavGrid edge (startX={startX:F1}, midX={midX:F1}, navOriginX={wMarch.NavGrid.Origin.X:F1})");

            // Issue another right-click further east and verify cavalry keeps moving right
            wMarch.IssueSquadMoveOrder(marchCav.Id, new Vector2(midX + 100.0f, marchCav.AnchorPos.Y), 0.0f);
            var vfx = new BattleVfx();
            var env = new BattlefieldEnvironment();
            Root.AddChild(vfx);
            Root.AddChild(env);
            for (int t = 0; t < 180; t++)
            {
                wMarch.Step(BattleWorld.FixedDt);
                var rect = new Rect2(marchCav.AnchorPos - new Vector2(90, 60), new Vector2(180, 120));
                vfx.Sync(wMarch, wMarch.SimTime, rect);
                env.Sync(wMarch, wMarch.SimTime, rect);
            }
            float endX = marchCav.AnchorPos.X;
            ok &= Assert(endX > midX + 35.0f,
                $"Detached cavalry must keep moving right on second order (midX={midX:F1}, endX={endX:F1})");
            ok &= Assert(vfx.March.Multimesh.VisibleInstanceCount > 0 && env.Tracks.Multimesh.VisibleInstanceCount > 0,
                $"Marching cavalry must emit dust & hoof tracks (dust={vfx.March.Multimesh.VisibleInstanceCount}, tracks={env.Tracks.Multimesh.VisibleInstanceCount})");
            Root.RemoveChild(vfx); vfx.Free();
            Root.RemoveChild(env); env.Free();
        }

        if (ok) GD.Print("PASS: Infinite World FoW reveal, distant chunk streaming, detached march & general cavalry flag");
        return ok;
    }

    private static bool TestUniversalAiTactics()
    {
        // 1. Wide cavalry flanking arc when facing blue infantry + rear archers
        var w = new BattleWorld(42);
        w.AiEnabled = true;
        w.FogOfWarEnabled = false;
        w.SpawnSquad(0, UnitDefs.Infantry, 30, new Vector2(-20.0f, 0.0f), 0.0f, 6);
        w.SpawnSquad(0, UnitDefs.Archer, 20, new Vector2(-34.0f, 0.0f), 0.0f, 6);
        var redInf = w.SpawnSquad(1, UnitDefs.Infantry, 30, new Vector2(18.0f, 0.0f), MathF.PI, 6);
        var redCav = w.SpawnSquad(1, UnitDefs.Cavalry, 12, new Vector2(26.0f, 4.0f), MathF.PI, 4);
        w.EnsureNavGridReady();

        bool sawFlankArc = false;
        for (int t = 0; t < 120; t++)
        {
            w.Step(BattleWorld.FixedDt);
            if (redCav.AiState == new StringName("flank_arc") || MathF.Abs(redCav.TargetPos.Y) > 12.0f)
                sawFlankArc = true;
        }
        bool ok = Assert(sawFlankArc, $"Red cavalry should execute wide flanking arc (state={redCav.AiState}, target={redCav.TargetPos})");
        ok &= Assert(redInf.AnchorPos.X < 18.0f, $"Red infantry should engage/screen forward (x={redInf.AnchorPos.X:F1})");

        // 2. Archer kiting when blue melee gets within 10m
        var wKite = new BattleWorld(77);
        wKite.AiEnabled = true;
        wKite.FogOfWarEnabled = false;
        wKite.SpawnSquad(0, UnitDefs.Infantry, 25, new Vector2(-6.0f, 0.0f), 0.0f, 5);
        var redArc = wKite.SpawnSquad(1, UnitDefs.Archer, 20, new Vector2(2.0f, 0.0f), MathF.PI, 5);
        wKite.EnsureNavGridReady();

        bool sawKite = false;
        for (int t = 0; t < 60; t++)
        {
            wKite.Step(BattleWorld.FixedDt);
            if (redArc.AiState == new StringName("kite")) sawKite = true;
        }
        ok &= Assert(sawKite && redArc.AnchorPos.X > 3.5f,
            $"Red archers should kite back from close melee (sawKite={sawKite}, x={redArc.AnchorPos.X:F1})");

        // 3. Small scout cavalry encountering large blue army flees continuously (no bounce-back!) & alerts main red force
        var wScout = new BattleWorld(99);
        wScout.AiEnabled = true;
        wScout.FogOfWarEnabled = false;
        wScout.SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-24.0f, -6.0f), 0.0f, 7);
        wScout.SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-24.0f, 6.0f), 0.0f, 7);
        var redScout = wScout.SpawnSquad(1, UnitDefs.Cavalry, 10, new Vector2(4.0f, 0.0f), MathF.PI, 5);
        // Main red force waiting 72m east (outside cluster radius 68m, inside alert radius 180m)
        var mainRed = wScout.SpawnSquad(1, UnitDefs.Infantry, 35, new Vector2(76.0f, 0.0f), MathF.PI, 7);
        mainRed.SimActive = false; // verify alert wakes dormant nearby main army!
        wScout.EnsureNavGridReady();

        bool sawScoutFlee = false;
        float maxScoutX = redScout.AnchorPos.X;
        bool bouncedBack = false;
        for (int t = 0; t < 180; t++)
        {
            wScout.Step(BattleWorld.FixedDt);
            if (redScout.AiState == new StringName("scout_flee")) sawScoutFlee = true;
            if (redScout.AnchorPos.X > maxScoutX) maxScoutX = redScout.AnchorPos.X;
            else if (maxScoutX > 18.0f && redScout.AnchorPos.X < maxScoutX - 4.0f) bouncedBack = true;
        }
        ok &= Assert(sawScoutFlee && !bouncedBack && redScout.AnchorPos.X > 32.0f && mainRed.SimActive,
            $"Scout cavalry must flee without turning back and wake main force (sawFlee={sawScoutFlee}, bounced={bouncedBack}, x={redScout.AnchorPos.X:F1}, mainAwake={mainRed.SimActive})");

        // 4. Slow outnumbered infantry detaches a rearguard squad while main body flees
        var wRear = new BattleWorld(105);
        wRear.AiEnabled = true;
        wRear.FogOfWarEnabled = false;
        wRear.SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-20.0f, -5.0f), 0.0f, 7);
        wRear.SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-20.0f, 5.0f), 0.0f, 7);
        var redSmallInf = wRear.SpawnSquad(1, UnitDefs.Infantry, 22, new Vector2(8.0f, 0.0f), MathF.PI, 6);
        wRear.EnsureNavGridReady();
        int initialRedSquads = 1;
        for (int t = 0; t < 60; t++) wRear.Step(BattleWorld.FixedDt);
        int redSquadsAfter = 0;
        bool hasRearguard = false;
        foreach (var sq in wRear.Squads)
        {
            if (sq.Faction != 1) continue;
            redSquadsAfter++;
            if (sq.AiState == new StringName("rearguard_hold")) hasRearguard = true;
        }
        ok &= Assert(redSquadsAfter > initialRedSquads && hasRearguard && redSmallInf.AiState == new StringName("scout_flee"),
            $"Outnumbered infantry must detach rearguard & flee with main body (redSqs={redSquadsAfter}, hasRg={hasRearguard}, mainState={redSmallInf.AiState})");

        // 5. Archers on open ground facing approaching cavalry evade instead of trading on plains
        var wEvade = new BattleWorld(111);
        wEvade.AiEnabled = true;
        wEvade.FogOfWarEnabled = false;
        wEvade.SpawnSquad(0, UnitDefs.Cavalry, 15, new Vector2(-18.0f, 0.0f), 0.0f, 5);
        var redPlainArc = wEvade.SpawnSquad(1, UnitDefs.Archer, 18, new Vector2(12.0f, 0.0f), MathF.PI, 6);
        wEvade.EnsureNavGridReady();
        bool sawEvade = false;
        for (int t = 0; t < 60; t++)
        {
            wEvade.Step(BattleWorld.FixedDt);
            if (redPlainArc.AiState == new StringName("archer_evade")) sawEvade = true;
        }
        ok &= Assert(sawEvade, $"Open-ground archers facing cavalry should trigger archer_evade (state={redPlainArc.AiState})");

        // 6. Fog-of-War Proactive Operation (no direct LOS, 72m apart -> AI organizes proactive march / route ambush!)
        var wPro = new BattleWorld(55);
        wPro.AiEnabled = true;
        wPro.FogOfWarEnabled = true;
        wPro.SpawnSquad(0, UnitDefs.Infantry, 30, new Vector2(-36.0f, 0.0f), 0.0f, 6);
        var redProInf = wPro.SpawnSquad(1, UnitDefs.Infantry, 28, new Vector2(36.0f, -6.0f), MathF.PI, 6);
        wPro.SpawnSquad(1, UnitDefs.Archer, 20, new Vector2(46.0f, 4.0f), MathF.PI, 6);
        wPro.SpawnSquad(1, UnitDefs.Cavalry, 14, new Vector2(42.0f, 16.0f), MathF.PI, 5);
        wPro.EnsureNavGridReady();
        wPro.RefreshVision();

        bool sawProactive = false;
        for (int t = 0; t < 120; t++)
        {
            wPro.Step(BattleWorld.FixedDt);
            if (redProInf.AiState == new StringName("proactive_march") || redProInf.AiState == new StringName("ambush_intercept"))
                sawProactive = true;
        }
        ok &= Assert(sawProactive && redProInf.AnchorPos.X < 30.0f,
            $"Red main army in Fog of War should proactively march/ambush toward player without direct LOS (sawProactive={sawProactive}, x={redProInf.AnchorPos.X:F1}, state={redProInf.AiState})");

        // 7. Verify high-ground archer & downhill cavalry constants are active
        ok &= Assert(CombatKernelCs.RangedHeightRangeMax >= 14.0f && CombatSystem.RangedHeightDmgMax >= 1.30f,
            "Archer high-ground range & damage bonuses active");

        if (ok) GD.Print("PASS: Layered AiTactics (no-bounce flee+alert, rearguard split, anti-cav evade, FoW proactive op)");
        return ok;
    }

    private static void RunAiScenarioAudit()
    {
        GD.Print("================ AI FULL-SCENARIO AUDIT ================");

        // 1. Plains Combined-Arms Clash (Blue attacks, Red AI defends/counterattacks)
        {
            var w = new BattleWorld(42);
            w.SetupDemoBattle(42);
            w.SpawnSquad(0, UnitDefs.Cavalry, 15, new Vector2(-38.0f, -22.0f), 0.0f, 5, 2.2f, 2.2f);
            w.SpawnSquad(1, UnitDefs.Cavalry, 15, new Vector2(38.0f, 22.0f), MathF.PI, 5, 2.2f, 2.2f);
            w.AiEnabled = true;
            w.FogOfWarEnabled = false;
            w.EnsureNavGridReady();
            int b0 = w.BlueAlive, r0 = w.RedAlive;
            foreach (var sq in w.Squads)
                if (sq.Faction == 0) w.IssueSquadMoveOrder(sq.Id, new Vector2(20.0f, sq.AnchorPos.Y), 0.0f);
            var states = new Dictionary<string, int>();
            for (int t = 0; t < 420; t++)
            {
                w.Step(BattleWorld.FixedDt);
                if (t % 15 == 0)
                    foreach (var sq in w.Squads)
                        if (sq.Faction == 1 && w.GetSquadAliveCount(sq.Id) > 0)
                            states[sq.AiState.ToString()] = states.GetValueOrDefault(sq.AiState.ToString()) + 1;
            }
            GD.Print($"[S1 Plains Clash] Blue {b0}->{w.BlueAlive} (lost {b0 - w.BlueAlive}) | Red {r0}->{w.RedAlive} (lost {r0 - w.RedAlive}) | RedStates={FormatDict(states)}");
        }

        // 2. River Valley Ford Defense (Blue crosses ford, Red AI defends river bank)
        {
            var w = new BattleWorld(42);
            w.SetupRiverValleyDemo(101, 42);
            w.AiEnabled = true;
            w.FogOfWarEnabled = false;
            w.EnsureNavGridReady();
            int b0 = w.BlueAlive, r0 = w.RedAlive;
            var fordPos = w.Terrain.Fords.Count > 0 ? w.Terrain.Fords[0].Center : Vector2.Zero;
            foreach (var sq in w.Squads)
                if (sq.Faction == 0) w.IssueSquadMoveOrder(sq.Id, fordPos + new Vector2(26.0f, 0.0f), 0.0f);
            int redInWaterTicks = 0;
            var states = new Dictionary<string, int>();
            for (int t = 0; t < 420; t++)
            {
                w.Step(BattleWorld.FixedDt);
                if (t % 15 == 0)
                {
                    foreach (var sq in w.Squads)
                    {
                        if (sq.Faction != 1 || w.GetSquadAliveCount(sq.Id) <= 0) continue;
                        states[sq.AiState.ToString()] = states.GetValueOrDefault(sq.AiState.ToString()) + 1;
                        if (w.Terrain.IsShallowWater(sq.AnchorPos)) redInWaterTicks++;
                    }
                }
            }
            GD.Print($"[S2 River Ford] Blue {b0}->{w.BlueAlive} (lost {b0 - w.BlueAlive}) | Red {r0}->{w.RedAlive} (lost {r0 - w.RedAlive}) | RedInWaterSamples={redInWaterTicks} | RedStates={FormatDict(states)}");
        }

        // 3. Siege Valley Fortress Defense (Blue breaches gate & storms fortress)
        {
            var w = new BattleWorld(42);
            w.SetupSiegeValleyDemo(202, 42);
            w.AiEnabled = true;
            w.FogOfWarEnabled = false;
            w.EnsureNavGridReady();
            var fort = w.Fortresses.Fortresses[0];
            w.SandboxToggleGatesBreach();
            w.EnsureNavGridReady();
            int b0 = w.BlueAlive, r0 = w.RedAlive;
            foreach (var sq in w.Squads)
                if (sq.Faction == 0) w.IssueSquadMoveOrder(sq.Id, fort.KeepPos, 0.0f);
            var states = new Dictionary<string, int>();
            for (int t = 0; t < 450; t++)
            {
                w.Step(BattleWorld.FixedDt);
                if (t % 15 == 0)
                    foreach (var sq in w.Squads)
                        if (sq.Faction == 1 && w.GetSquadAliveCount(sq.Id) > 0)
                            states[sq.AiState.ToString()] = states.GetValueOrDefault(sq.AiState.ToString()) + 1;
            }
            GD.Print($"[S3 Siege Breach] Blue {b0}->{w.BlueAlive} (lost {b0 - w.BlueAlive}) | Red {r0}->{w.RedAlive} (lost {r0 - w.RedAlive}) | RedStates={FormatDict(states)}");
        }

        // 4. AI Offensive Assault against Stationary Blue Line (Tests AI initiative & non-passivity!)
        {
            var w = new BattleWorld(17);
            w.AiEnabled = true;
            w.FogOfWarEnabled = false;
            w.SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-22.0f, -10.0f), 0.0f, 7);
            w.SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-22.0f, 10.0f), 0.0f, 7);
            w.SpawnSquad(0, UnitDefs.Archer, 25, new Vector2(-36.0f, 0.0f), 0.0f, 8);
            w.SpawnSquad(1, UnitDefs.Infantry, 35, new Vector2(36.0f, -10.0f), MathF.PI, 7);
            w.SpawnSquad(1, UnitDefs.Infantry, 35, new Vector2(36.0f, 10.0f), MathF.PI, 7);
            w.SpawnSquad(1, UnitDefs.Archer, 25, new Vector2(48.0f, 0.0f), MathF.PI, 8);
            w.SpawnSquad(1, UnitDefs.Cavalry, 15, new Vector2(44.0f, -24.0f), MathF.PI, 5);
            w.EnsureNavGridReady();
            int b0 = w.BlueAlive, r0 = w.RedAlive;
            var states = new Dictionary<string, int>();
            for (int t = 0; t < 480; t++)
            {
                w.Step(BattleWorld.FixedDt);
                if (t % 15 == 0)
                    foreach (var sq in w.Squads)
                        if (sq.Faction == 1 && w.GetSquadAliveCount(sq.Id) > 0)
                            states[sq.AiState.ToString()] = states.GetValueOrDefault(sq.AiState.ToString()) + 1;
            }
            GD.Print($"[S4 AI Offense vs Static Blue] Blue {b0}->{w.BlueAlive} (lost {b0 - w.BlueAlive}) | Red {r0}->{w.RedAlive} (lost {r0 - w.RedAlive}) | RedStates={FormatDict(states)}");
        }

        // 5. Blue Cavalry Charge vs Red Infantry+Archers (Tests Brace & Archer Evade)
        {
            var w = new BattleWorld(88);
            w.AiEnabled = true;
            w.FogOfWarEnabled = false;
            var bCav1 = w.SpawnSquad(0, UnitDefs.Cavalry, 18, new Vector2(-28.0f, -6.0f), 0.0f, 6, 2.2f, 2.2f);
            var bCav2 = w.SpawnSquad(0, UnitDefs.Cavalry, 18, new Vector2(-28.0f, 18.0f), 0.0f, 6, 2.2f, 2.2f);
            w.SpawnSquad(1, UnitDefs.Infantry, 30, new Vector2(6.0f, -6.0f), MathF.PI, 6);
            w.SpawnSquad(1, UnitDefs.Archer, 24, new Vector2(18.0f, 18.0f), MathF.PI, 6);
            w.EnsureNavGridReady();
            w.IssueSquadMoveOrder(bCav1.Id, new Vector2(6.0f, -6.0f), 0.0f);
            w.IssueSquadMoveOrder(bCav2.Id, new Vector2(18.0f, 18.0f), 0.0f);
            int b0 = w.BlueAlive, r0 = w.RedAlive;
            var states = new Dictionary<string, int>();
            for (int t = 0; t < 300; t++)
            {
                w.Step(BattleWorld.FixedDt);
                if (t % 10 == 0)
                    foreach (var sq in w.Squads)
                        if (sq.Faction == 1 && w.GetSquadAliveCount(sq.Id) > 0)
                            states[sq.AiState.ToString()] = states.GetValueOrDefault(sq.AiState.ToString()) + 1;
            }
            GD.Print($"[S5 Cav Charge vs Inf+Arc] Blue {b0}->{w.BlueAlive} (lost {b0 - w.BlueAlive}) | Red {r0}->{w.RedAlive} (lost {r0 - w.RedAlive}) | RedStates={FormatDict(states)}");
        }

        // 6. Infinite World: Blue marches east into Red Scout + Nearby Main Army
        {
            var w = new BattleWorld(303);
            w.SetupInfiniteWorldDemo(303, 42, false, false);
            w.AiEnabled = true;
            w.FogOfWarEnabled = true;
            var rScout = w.SpawnSquad(1, UnitDefs.Cavalry, 10, new Vector2(46.0f, 0.0f), MathF.PI, 5, 2.2f, 2.2f);
            w.SpawnSquad(1, UnitDefs.Infantry, 30, new Vector2(126.0f, -10.0f), MathF.PI, 6);
            w.SpawnSquad(1, UnitDefs.Archer, 20, new Vector2(138.0f, 6.0f), MathF.PI, 6);
            w.SpawnSquad(1, UnitDefs.Cavalry, 12, new Vector2(132.0f, 22.0f), MathF.PI, 4, 2.2f, 2.2f);
            w.EnsureNavGridReady();
            w.RefreshVision();
            int b0 = w.BlueAlive, r0 = w.RedAlive;
            foreach (var sq in w.Squads)
                if (sq.Faction == 0) w.IssueSquadMoveOrder(sq.Id, new Vector2(120.0f, sq.AnchorPos.Y), 0.0f);
            var states = new Dictionary<string, int>();
            for (int t = 0; t < 450; t++)
            {
                w.Step(BattleWorld.FixedDt);
                if (t % 15 == 0)
                    foreach (var sq in w.Squads)
                        if (sq.Faction == 1 && w.GetSquadAliveCount(sq.Id) > 0)
                            states[sq.AiState.ToString()] = states.GetValueOrDefault(sq.AiState.ToString()) + 1;
            }
            GD.Print($"[S6 Infinite Scout+Ambush] Blue {b0}->{w.BlueAlive} (lost {b0 - w.BlueAlive}) | Red {r0}->{w.RedAlive} (lost {r0 - w.RedAlive}) | ScoutX={rScout.AnchorPos.X:F1} | RedStates={FormatDict(states)}");
        }

        GD.Print("================ END AI AUDIT ================");
    }

    private static bool TestStaminaAndSprint()
    {
        var w = new BattleWorld(77);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;
        var sqNormal = w.SpawnSquad(0, UnitDefs.Infantry, 12, new Vector2(0.0f, -12.0f), 0.0f, 4);
        var sqSprint = w.SpawnSquad(0, UnitDefs.Infantry, 12, new Vector2(0.0f, 12.0f), 0.0f, 4);
        w.EnsureNavGridReady();

        w.IssueSquadMoveOrder(sqNormal.Id, new Vector2(60.0f, -12.0f), 0.0f, forceMarch: false, sprint: false);
        w.IssueSquadMoveOrder(sqSprint.Id, new Vector2(60.0f, 12.0f), 0.0f, forceMarch: true, sprint: true);

        bool ok = Assert(sqSprint.ForceMarch && sqSprint.Sprint, "Sprint order sets both ForceMarch and Sprint");

        // Step 4 seconds (120 ticks) — with slower tactical sprint drain (4.8/s), ~19 stamina spent
        for (int i = 0; i < 120; i++) w.Step(BattleWorld.FixedDt);
        float normalDist = w.GetSquadCentroid(sqNormal.Id).X;
        float sprintDist = w.GetSquadCentroid(sqSprint.Id).X;
        ok &= Assert(sprintDist > normalDist * 1.18f, $"Sprinting squad outruns normal march ({sprintDist:F1}m vs {normalDist:F1}m)");
        ok &= Assert(sqSprint.StaminaAvg < 88.0f && sqSprint.StaminaAvg > 68.0f && sqNormal.StaminaAvg > 95.0f,
            $"Tactical sprint drains stamina at steady pace ({sqSprint.StaminaAvg:F1}) while flat walk preserves it ({sqNormal.StaminaAvg:F1})");

        // Keep sprinting until exhaustion auto-drops sprint back to ForceMarch (~18s more -> 560 ticks)
        w.IssueSquadMoveOrder(sqSprint.Id, new Vector2(160.0f, 12.0f), 0.0f, forceMarch: true, sprint: true);
        for (int i = 0; i < 560; i++) w.Step(BattleWorld.FixedDt);
        ok &= Assert(!sqSprint.Sprint && sqSprint.StaminaAvg < 15.0f, $"Exhaustion auto-drops Sprint (Sprint={sqSprint.Sprint}, Stamina={sqSprint.StaminaAvg:F1})");

        // Hysteresis: cannot restart sprint while below 20%
        w.IssueSquadMoveOrder(sqSprint.Id, new Vector2(120.0f, 12.0f), 0.0f, forceMarch: true, sprint: true);
        ok &= Assert(!sqSprint.Sprint, "Exhausted squad cannot immediately restart Sprint (hysteresis < 20%)");

        // Explicit Rest rapidly recovers stamina
        float beforeRest = sqSprint.StaminaAvg;
        FieldOrders.StartRest(w, sqSprint);
        for (int i = 0; i < 60; i++) w.Step(BattleWorld.FixedDt); // 2s -> ~+36 stamina
        ok &= Assert(sqSprint.StaminaAvg > beforeRest + 25.0f, $"Rest rapidly recovers stamina ({beforeRest:F1} -> {sqSprint.StaminaAvg:F1})");

        // Once above 20%, sprint can be re-enabled
        w.IssueSquadMoveOrder(sqSprint.Id, new Vector2(120.0f, 12.0f), 0.0f, forceMarch: true, sprint: true);
        ok &= Assert(sqSprint.Sprint, "Recovered squad can re-engage Sprint");

        // Direct enemy Attack with double-RMB ForceMarch / triple-RMB Sprint preserves speed boost AND engages melee!
        var wAtk = new BattleWorld(78);
        wAtk.Reset(78);
        wAtk.AiEnabled = false;
        wAtk.FogOfWarEnabled = false;
        var sqCharger = wAtk.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 10, new Vector2(0.0f, 0.0f), 0.0f, 5);
        var sqTarget = wAtk.SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 10, new Vector2(16.0f, 0.0f), MathF.PI, 5);
        wAtk.EnsureNavGridReady();
        float enemyHp0 = wAtk.GetFactionTotalHp(FactionDefs.Imperial);
        FieldOrders.Attack(wAtk, sqCharger, sqTarget.Id, append: false, fromQueue: false, clickPosOpt: sqTarget.AnchorPos, forceMarch: true, sprint: true);
        ok &= Assert(sqCharger.AttackId == sqTarget.Id && sqCharger.ForceMarch && sqCharger.Sprint,
            "Direct enemy triple-RMB Attack enables ForceMarch & Sprint");
        for (int i = 0; i < 150; i++) wAtk.Step(BattleWorld.FixedDt);
        ok &= Assert(wAtk.GetFactionTotalHp(FactionDefs.Imperial) < enemyHp0,
            $"Sprinting Attack physically engages & damages enemy in melee ({enemyHp0:F0}->{wAtk.GetFactionTotalHp(FactionDefs.Imperial):F0})");

        if (ok) GD.Print($"PASS: Stamina & Triple-RMB Sprint (sprint {sprintDist:F1}m vs walk {normalDist:F1}m, drop & hysteresis & rest & sprint-attack OK)");
        return ok;
    }

    private static bool TestMultiFactionDiplomacy()
    {
        // Part A: Player(0) vs Warlord(2) — Neutral peace -> Declare War -> Combat -> Timed Truce -> Neutral
        var w = new BattleWorld(88);
        w.AiEnabled = true;
        w.FogOfWarEnabled = false;
        w.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 12, new Vector2(-1.6f, 0.0f), 0.0f, 4);
        w.SpawnSquad(FactionDefs.Warlord, UnitDefs.Infantry, 12, new Vector2(1.6f, 0.0f), MathF.PI, 4);
        w.EnsureNavGridReady();

        float playerHp0 = w.GetFactionTotalHp(FactionDefs.Player);
        float warlordHp0 = w.GetFactionTotalHp(FactionDefs.Warlord);
        for (int i = 0; i < 60; i++) w.Step(BattleWorld.FixedDt);
        float playerHp1 = w.GetFactionTotalHp(FactionDefs.Player);
        float warlordHp1 = w.GetFactionTotalHp(FactionDefs.Warlord);

        bool ok = Assert(MathF.Abs(playerHp1 - playerHp0) < 0.01f && MathF.Abs(warlordHp1 - warlordHp0) < 0.01f,
            $"Neutral Warlord must not fight Player (Player {playerHp0:F0}->{playerHp1:F0}, Warlord {warlordHp0:F0}->{warlordHp1:F0})");

        w.Diplomacy.SetRelation(FactionDefs.Player, FactionDefs.Warlord, DiplomaticRelation.Hostile, w.SimTime);
        for (int i = 0; i < 60; i++) w.Step(BattleWorld.FixedDt);
        float playerHp2 = w.GetFactionTotalHp(FactionDefs.Player);
        float warlordHp2 = w.GetFactionTotalHp(FactionDefs.Warlord);
        ok &= Assert(warlordHp2 < warlordHp1 && playerHp2 < playerHp1,
            $"Declaring war immediately triggers combat (Player {playerHp1:F0}->{playerHp2:F0}, Warlord {warlordHp1:F0}->{warlordHp2:F0})");

        w.Diplomacy.SetRelation(FactionDefs.Player, FactionDefs.Warlord, DiplomaticRelation.Truce, w.SimTime, 12.0f);
        w.SyncDiplomacyToKernel();
        ok &= Assert(!w.Diplomacy.IsHostile(FactionDefs.Player, FactionDefs.Warlord), "Truce clears hostility immediately");
        w.Diplomacy.Step(w.SimTime + 15.0f);
        ok &= Assert(w.Diplomacy.GetRelation(FactionDefs.Player, FactionDefs.Warlord) == DiplomaticRelation.Neutral,
            "Expired truce returns cleanly to Neutral");

        // Part B: Autonomous NPC vs NPC battle (Bandit 3 vs Militia 4) with no Player present
        var wNpc = new BattleWorld(89);
        wNpc.AiEnabled = true;
        wNpc.FogOfWarEnabled = false;
        wNpc.SpawnSquad(FactionDefs.Bandit, UnitDefs.Infantry, 14, new Vector2(0.0f, -2.5f), MathF.PI * 0.5f, 4);
        wNpc.SpawnSquad(FactionDefs.Militia, UnitDefs.Infantry, 14, new Vector2(0.0f, 2.5f), -MathF.PI * 0.5f, 4);
        wNpc.EnsureNavGridReady();

        float banditHp0 = wNpc.GetFactionTotalHp(FactionDefs.Bandit);
        float militiaHp0 = wNpc.GetFactionTotalHp(FactionDefs.Militia);
        for (int i = 0; i < 60; i++) wNpc.Step(BattleWorld.FixedDt);
        float banditHp1 = wNpc.GetFactionTotalHp(FactionDefs.Bandit);
        float militiaHp1 = wNpc.GetFactionTotalHp(FactionDefs.Militia);
        ok &= Assert(banditHp1 < banditHp0 && militiaHp1 < militiaHp0,
            $"Hostile NPC factions (Bandit vs Militia) must fight autonomously (Bandit {banditHp0:F0}->{banditHp1:F0}, Militia {militiaHp0:F0}->{militiaHp1:F0})");

        if (ok) GD.Print($"PASS: Multi-Faction Diplomacy (8-faction bitmask, neutral peace, war/truce, Bandit {banditHp0:F0}->{banditHp1:F0} vs Militia {militiaHp0:F0}->{militiaHp1:F0})");
        return ok;
    }

    private static bool TestParleyReputationAndBearing()
    {
        var w = new BattleWorld(91);
        w.AiEnabled = false;
        w.FogOfWarEnabled = true;

        var sqP = w.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 30, new Vector2(0.0f, 0.0f), 0.0f, 6);
        var sqImpMid = w.SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 12, new Vector2(54.0f, 0.0f), MathF.PI, 4);
        var sqWarMid = w.SpawnSquad(FactionDefs.Warlord, UnitDefs.Infantry, 12, new Vector2(0.0f, 54.0f), -MathF.PI * 0.5f, 4);
        var sqSilentFar = w.SpawnSquad(FactionDefs.Bandit, UnitDefs.Infantry, 12, new Vector2(-78.0f, 0.0f), 0.0f, 4);
        w.EnsureNavGridReady();
        w.RefreshVision();

        bool sawHostileHint = false, sawNeutralHint = false, sawSilentFar = false;
        foreach (var h in w.VisionSystem.BearingIndicators)
        {
            if (h.SquadId == sqImpMid.Id && h.IsHostile) sawHostileHint = true;
            if (h.SquadId == sqWarMid.Id && !h.IsHostile) sawNeutralHint = true;
            if (h.SquadId == sqSilentFar.Id) sawSilentFar = true;
        }
        bool ok = Assert(sawHostileHint && sawNeutralHint && !sawSilentFar && w.VisionSystem.ContactMarkers.Count == 0
            && w.VisionSystem.BearingIndicators[0].OriginRadiusM >= 4.2f,
            $"Directional crescent hints must distinguish hostile vs neutral, stay blind to silent ambushers, and clear formation radius (hostile={sawHostileHint}, neutral={sawNeutralHint}, silentFar={sawSilentFar})");

        // Parley evaluation, gift, surrender conversion & prisoner logistics bonus
        w.Logistics.SetCoin(FactionDefs.Player, 500.0f);
        var ctx = ParleySystem.Evaluate(w, sqWarMid.Id);
        ok &= Assert(ctx != null && ctx.Faction == FactionDefs.Warlord, "ParleySystem.Evaluate returns valid context");

        float op0 = w.Diplomacy.GetOpinion(FactionDefs.Player, FactionDefs.Warlord);
        var giftRes = ParleySystem.ExecuteGift(w, sqWarMid.Id);
        ok &= Assert(giftRes.Success && w.Diplomacy.GetOpinion(FactionDefs.Player, FactionDefs.Warlord) > op0,
            $"Parley gift increases opinion ({op0:F0} -> {w.Diplomacy.GetOpinion(FactionDefs.Player, FactionDefs.Warlord):F0})");

        int blueBefore = w.BlueAlive;
        int converted = ParleySystem.ConvertSquadToFaction(w, sqImpMid, FactionDefs.Player);
        ok &= Assert(converted == 12 && sqImpMid.Faction == FactionDefs.Player && w.BlueAlive == blueBefore + 12,
            $"Surrender conversion transfers squad cleanly to Player ({blueBefore} -> {w.BlueAlive})");

        int capBefore = w.Logistics.GetArmyCap(w, FactionDefs.Player);
        float restBefore = w.Reputation.RestRegenMultiplier;
        var prisRes = ParleySystem.ResolvePrisoners(w, new ParleySystem.PendingPrisonerEvent
        {
            Faction = FactionDefs.Bandit,
            UnitType = UnitDefs.Infantry,
            Count = 5,
            Pos = Vector2.Zero,
        }, PrisonerAction.ConscriptLogistics);
        ok &= Assert(prisRes.Success && w.Reputation.CampFollowers == 5
            && w.Logistics.GetArmyCap(w, FactionDefs.Player) > capBefore
            && w.Reputation.RestRegenMultiplier > restBefore,
            $"Prisoners conscripted to logistics boost army cap ({capBefore}->{w.Logistics.GetArmyCap(w, FactionDefs.Player)}) and rest regen ({restBefore:F2}->{w.Reputation.RestRegenMultiplier:F2})");

        if (ok) GD.Print("PASS: Parley, Reputation, Prisoners & CS-style FoW Bearing Indicators");
        return ok;
    }

    private static bool TestVillagesAndWorldEvents()
    {
        var w = new BattleWorld(303);
        w.SetupInfiniteWorldDemo(303, 42, false, false);
        w.Logistics.SetCoin(FactionDefs.Player, 500.0f);
        w.Villages.EnsureVillagesAround(w, w.GetPlayerArmyCenter());

        bool ok = Assert(w.Villages.Villages.Count >= 1, $"Infinite World spawns villages (count={w.Villages.Villages.Count})");
        if (!ok) return false;

        var v = w.Villages.Villages[0];
        v.Discovered = true;
        ok &= Assert(v.Houses.Count >= 4 && v.Fields.Count >= 3 && v.VillagerSquadId >= 0,
            $"Village {v.NameCn} has houses ({v.Houses.Count}), fields ({v.Fields.Count}) and live villagers (sq={v.VillagerSquadId})");
        ok &= Assert(w.Villages.PickVillageAt(w, v.Center, 0.2f)?.Id == v.Id
            && w.Villages.PickVillageAt(w, v.Center + new Vector2(10.0f, 0.0f), 0.2f) == null,
            "Only central Village Hall (~4.6m) triggers village menu; surrounding ground allows free marching");

        int blueBefore = w.BlueAlive;
        int popBefore = v.Population;
        var rec = w.Villages.RecruitFromVillage(w, v, UnitDefs.Infantry);
        ok &= Assert(rec.Success && w.BlueAlive > blueBefore && v.Population < popBefore,
            $"Village recruitment adds player troops ({blueBefore}->{w.BlueAlive}) and reduces pop ({popBefore}->{v.Population})");

        int folBefore = w.Reputation.CampFollowers;
        var logRes = w.Villages.ConscriptLogistics(w, v);
        ok &= Assert(logRes.Success && w.Reputation.CampFollowers > folBefore,
            $"Village logistics conscription adds camp followers ({folBefore}->{w.Reputation.CampFollowers})");

        var intelRes = w.Villages.GatherIntel(w, v);
        ok &= Assert(intelRes.Success, $"Village intel gathering works ({intelRes.NoticeCn})");

        float alignBefore = w.Reputation.Alignment;
        float coinBefore = w.Logistics.GetCoin(FactionDefs.Player);
        var plRes = w.Villages.PlunderVillage(w, v);
        ok &= Assert(plRes.Success && v.State == VillageState.Plundered && w.Logistics.GetCoin(FactionDefs.Player) > coinBefore && w.Reputation.Alignment < alignBefore,
            $"Village plunder yields coin and lowers alignment ({alignBefore:F0}->{w.Reputation.Alignment:F0})");

        int folPreRef = w.Reputation.CampFollowers;
        float alignPreRef = w.Reputation.Alignment;
        var refRes = WorldEventSystem.ResolveRefugees(w, new WorldEventSystem.RefugeeEvent { Pos = w.GetPlayerArmyCenter(), SourceVillageName = v.NameCn, Count = 6 }, 0);
        ok &= Assert(refRes.Success && w.Reputation.CampFollowers == folPreRef + 6 && w.Reputation.Alignment > alignPreRef,
            $"Refugee shelter adds followers & alignment ({folPreRef}->{w.Reputation.CampFollowers})");

        // Verify Imperial-Bandit secret collusion & scandal exposure branch
        var sqImpC = w.SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 12, new Vector2(20.0f, 20.0f), 0.0f, 4);
        var sqBanC = w.SpawnSquad(FactionDefs.Bandit, UnitDefs.Infantry, 12, new Vector2(36.0f, 20.0f), MathF.PI, 4);
        bool startedCol = w.WorldEvents.TryStartImperialBanditCollusion(w, new Vector2(28.0f, 20.0f), w.SimTime);
        ok &= Assert(startedCol && w.WorldEvents.ActiveCollusions.Count == 1, "Imperial-Bandit secret collusion starts cleanly");
        if (startedCol)
        {
            var colRes = WorldEventSystem.ResolveCollusionAction(w, w.WorldEvents.ActiveCollusions[0], 1, Array.Empty<int>());
            ok &= Assert(colRes.Success && w.Diplomacy.IsAllied(FactionDefs.Player, FactionDefs.Militia),
                "Exposing Imperial-Bandit collusion rallies River Valley Militia as Ally");
        }

        if (ok) GD.Print($"PASS: Villages (Central Hall Pick), Collusion & Situation-Driven World Events ({w.Villages.Villages.Count} villages)");
        return ok;
    }

    private static bool TestNewFortressCouriersVillageRestAndAvatarGameOver()
    {
        bool ok = true;

        // 1) Fixed scenarios upgraded to procedural FortressLayout (modern modular walls/towers/gatehouse)
        var wLure = new BattleWorld(42);
        wLure.SetupLureSiegeScenario(42);
        ok &= Assert(wLure.Fortresses.Fortresses.Count == 1 && wLure.Fortresses.Fortresses[0].Layout != null && !wLure.Fortresses.Fortresses[0].Layout.IsEmpty,
            "LureSiege scenario uses new modular FortressLayout");
        var wSiege = new BattleWorld(42);
        wSiege.SetupSiegeValleyDemo(202, 42);
        ok &= Assert(wSiege.Fortresses.Fortresses.Count == 1 && wSiege.Fortresses.Fortresses[0].Layout != null && !wSiege.Fortresses.Fortresses[0].Layout.IsEmpty,
            "SiegeValley scenario uses new modular FortressLayout");

        // 2) Infinite World fortress tier garrison differentiation (Tier 1 < Tier 2 < Tier 3, all with cavalry)
        var gen = new WorldGen(303);
        var planner = new MacroWorldPlanner(gen);
        MacroWorldPlanner.FortressSpec tier1 = null, tier2 = null, tier3 = null;
        for (int ring = 1; ring <= 4 && (tier1 == null || tier2 == null || tier3 == null); ring++)
        {
            for (int dy = -ring; dy <= ring; dy++)
            {
                for (int dx = -ring; dx <= ring; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != ring) continue;
                    var sp = planner.GetCellFortressSpec(new Vector2I(dx, dy));
                    if (!sp.HasFortress) continue;
                    if (sp.Tier == 1 && tier1 == null) tier1 = sp;
                    else if (sp.Tier == 2 && tier2 == null) tier2 = sp;
                    else if (sp.Tier == 3 && tier3 == null) tier3 = sp;
                }
            }
        }
        ok &= Assert(tier1 != null && tier2 != null && tier3 != null, "MacroWorldPlanner produces Tier 1, 2, and 3 fortresses");
        if (tier1 != null && tier2 != null && tier3 != null)
        {
            int tot1 = tier1.GarrisonInf + tier1.GarrisonArc + tier1.GarrisonCav;
            int tot2 = tier2.GarrisonInf + tier2.GarrisonArc + tier2.GarrisonCav;
            int tot3 = tier3.GarrisonInf + tier3.GarrisonArc + tier3.GarrisonCav;
            ok &= Assert(tier1.GarrisonCav > 0 && tier2.GarrisonCav > tier1.GarrisonCav && tier3.GarrisonCav > tier2.GarrisonCav && tot1 < tot2 && tot2 < tot3,
                $"Fortress garrison scales by tier (T1={tot1}, T2={tot2}, T3={tot3}, cav={tier1.GarrisonCav}/{tier2.GarrisonCav}/{tier3.GarrisonCav})");
        }

        // 3) Castle Distress Courier: open gate -> kill intercepts (morale shock + renown) vs escape spawns Relief Army
        wLure.MoraleEnabled = true;
        wLure.AiEnabled = false;
        wLure.FogOfWarEnabled = false;
        var fort = wLure.Fortresses.Fortresses[0];
        float renownBefore = wLure.Reputation.Renown;
        var courierSq = wLure.Couriers.TryDispatchFortressCourier(wLure, fort, stealthNight: true);
        ok &= Assert(courierSq != null && courierSq.CourierRole == CourierKind.EnemyDistress && courierSq.IsNightRaiding,
            "Fortress dispatched nocturnal stealth Cavalry Distress Courier");
        // Verify gate opened cleanly
        bool anyGateOpen = false;
        foreach (int segId in fort.WallSegmentIds)
            if (wLure.Fortresses.WallSegments[segId].Kind == FortressSystem.KindGate && wLure.Fortresses.WallSegments[segId].IsGateOpen)
                anyGateOpen = true;
        ok &= Assert(anyGateOpen, "Dispatching distress courier opens fortress gate cleanly");
        if (courierSq != null)
        {
            // Place player close so siege is tracked, let courier die -> interception credit + renown
            var sqNear = wLure.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 10, fort.Center + new Vector2(-34.0f, 0.0f), 0.0f, 5);
            for (int t = 0; t < 20; t++) wLure.Step(BattleWorld.FixedDt);
            // Force track as active courier via fresh siege dispatch test: kill the spawned courier directly in a fresh world
            var wC = new BattleWorld(42);
            wC.SetupLureSiegeScenario(42);
            wC.AiEnabled = false;
            wC.FogOfWarEnabled = false;
            wC.MoraleEnabled = true;
            var fC = wC.Fortresses.Fortresses[0];
            wC.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 12, fC.Center + new Vector2(-28.0f, 0.0f), 0.0f, 4);
            wC.EnvClock.SetTimeOfDay(0.5f); // daytime
            for (int t = 0; t < 160 && wC.Couriers.TotalDistressCouriersSent == 0; t++) wC.Step(BattleWorld.FixedDt);
            ok &= Assert(wC.Couriers.TotalDistressCouriersSent >= 1, $"Besieged fortress automatically dispatches distress courier (sent={wC.Couriers.TotalDistressCouriersSent})");
            Squad activeC = null;
            foreach (var s in wC.Squads) if (s.CourierRole == CourierKind.EnemyDistress) { activeC = s; break; }
            float ren0 = wC.Reputation.Renown;
            if (activeC != null)
            {
                foreach (int sid in activeC.SoldierIds) wC.Kernel.KillSoldierDirect(sid, -1, wC.SimTime);
                for (int t = 0; t < 30; t++) wC.Step(BattleWorld.FixedDt);
                ok &= Assert(wC.Couriers.TotalCouriersIntercepted >= 1 && wC.Reputation.Renown > ren0,
                    $"Killing fortress distress courier registers interception & awards renown ({ren0:F0}->{wC.Reputation.Renown:F0})");
            }

            // Now test courier escape -> spawns real Relief Army
            var wEsc = new BattleWorld(43);
            wEsc.SetupLureSiegeScenario(43);
            wEsc.AiEnabled = false;
            wEsc.FogOfWarEnabled = false;
            var fE = wEsc.Fortresses.Fortresses[0];
            wEsc.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 12, fE.Center + new Vector2(-28.0f, 0.0f), 0.0f, 4);
            wEsc.EnvClock.SetTimeOfDay(0.5f);
            for (int t = 0; t < 160 && wEsc.Couriers.TotalDistressCouriersSent == 0; t++) wEsc.Step(BattleWorld.FixedDt);
            Squad escC = null;
            foreach (var s in wEsc.Squads) if (s.CourierRole == CourierKind.EnemyDistress) { escC = s; break; }
            if (escC != null)
            {
                // Move courier to its destination to simulate escaping past player cordon
                var kE = wEsc.Kernel;
                foreach (int sid in escC.SoldierIds) { kE.PosXArr[sid] = escC.CourierGoalPos.X; kE.PosYArr[sid] = escC.CourierGoalPos.Y; }
                escC.AnchorPos = escC.CourierGoalPos;
                for (int t = 0; t < 30; t++) wEsc.Step(BattleWorld.FixedDt);
                ok &= Assert(wEsc.Couriers.TotalReliefArmiesSpawned >= 1,
                    $"Escaped distress courier brings real Relief Army (relief={wEsc.Couriers.TotalReliefArmiesSpawned})");
            }
        }

        // 4) Village Rest/Camp Bonus: resting near peaceful village heals faster than open field
        var wV = new BattleWorld(303);
        wV.SetupInfiniteWorldDemo(303, 42, false, false);
        wV.AiEnabled = false;
        wV.FogOfWarEnabled = false;
        wV.Villages.EnsureVillagesAround(wV, Vector2.Zero);
        if (wV.Villages.Villages.Count > 0)
        {
            var vil = wV.Villages.Villages[0];
            var sqVil = wV.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 8, vil.Center + new Vector2(10.0f, 0.0f), 0.0f, 4);
            var sqOpen = wV.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 8, vil.Center + new Vector2(85.0f, 0.0f), 0.0f, 4);
            var kV = wV.Kernel;
            foreach (int sid in sqVil.SoldierIds) { kV.StaminaArr[sid] = 30.0f; kV.HpArr[sid] *= 0.5f; }
            foreach (int sid in sqOpen.SoldierIds) { kV.StaminaArr[sid] = 30.0f; kV.HpArr[sid] *= 0.5f; }
            FieldOrders.StartRest(wV, sqVil);
            FieldOrders.StartRest(wV, sqOpen);
            for (int t = 0; t < 90; t++) wV.Step(BattleWorld.FixedDt);
            ok &= Assert(sqVil.StaminaAvg > sqOpen.StaminaAvg + 6.0f && kV.HpArr[sqVil.SoldierIds[0]] > kV.HpArr[sqOpen.SoldierIds[0]] + 3.0f,
                $"Village rest bonus outperforms open-field rest (Stam {sqVil.StaminaAvg:F1} vs {sqOpen.StaminaAvg:F1}, HP {kV.HpArr[sqVil.SoldierIds[0]]:F1} vs {kV.HpArr[sqOpen.SoldierIds[0]]:F1})");
        }

        // 5) Detached Friendly Squad (no Player Avatar nearby): autonomous defense + physical messenger report (silent if wiped out!)
        var wDet = new BattleWorld(55);
        wDet.Reset(55);
        wDet.AiEnabled = false;
        wDet.FogOfWarEnabled = false;
        var sqAvatar = wDet.SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 6, new Vector2(0.0f, 0.0f), 0.0f, 3);
        var avatarGen = wDet.Generals.AttachGeneralToSquad(wDet, sqAvatar, "主公", GeneralSystem.GeneralTrait.Balanced, isPlayerAvatar: true);
        var sqDetached = wDet.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 12, new Vector2(95.0f, 0.0f), 0.0f, 4);
        var sqRaider = wDet.SpawnSquad(FactionDefs.Bandit, UnitDefs.Infantry, 8, new Vector2(110.0f, 0.0f), MathF.PI, 4);
        wDet.EnsureNavGridReady();

        for (int t = 0; t < 60; t++) wDet.Step(BattleWorld.FixedDt);
        ok &= Assert(wDet.Couriers.TotalDangerAlertsEmitted >= 1 && wDet.Couriers.TotalFriendlyMessengersSent == 0 && sqDetached.AttackId == sqRaider.Id,
            $"Detached squad autonomously defends (attackId={sqDetached.AttackId}) and emits minimap danger alert WITHOUT physical player courier (alerts={wDet.Couriers.TotalDangerAlertsEmitted}, couriers={wDet.Couriers.TotalFriendlyMessengersSent})");
        ok &= Assert(wDet.Couriers.PlayerDangerAlerts.Count >= 1, "Active expanding red danger alert exists for MinimapControl");

        // 6) Player Avatar Commander Death -> triggers PlayerAvatarFallen & Game Over state
        bool gameOverFired = false;
        wDet.Generals.PlayerAvatarFallen += _ => gameOverFired = true;
        wDet.Kernel.KillSoldierDirect(avatarGen.SoldierId, -1, wDet.SimTime);
        for (int t = 0; t < 20; t++) wDet.Step(BattleWorld.FixedDt);
        ok &= Assert(wDet.Generals.IsPlayerAvatarFallen && gameOverFired,
            $"Killing Player Avatar sets IsPlayerAvatarFallen={wDet.Generals.IsPlayerAvatarFallen} and fires event={gameOverFired}");

        if (ok) GD.Print("PASS: Modular Fortress Scenarios, Distress Couriers & Relief, Village Rest Bonus, Detached Messengers & Avatar Game Over");
        return ok;
    }

    private static bool TestStancesCapturedDispatchBodyguardDynamicEventsAndAudio()
    {
        bool ok = true;

        // 1) Loyal Royal Bodyguard: Veteran rank + desertion immunity even at collapse morale
        var w = new BattleWorld(66);
        w.Reset(66);
        w.AiEnabled = false;
        w.FogOfWarEnabled = false;
        w.MoraleEnabled = true;
        var avGen = w.Generals.SpawnPlayerAvatarBodyguard(w, Vector2.Zero, 0.0f, "主帅·镇北将军", 8);
        var bgSq = w.GetSquad(avGen.SquadId);
        ok &= Assert(avGen != null && avGen.IsPlayerAvatar && bgSq != null && bgSq.IsBodyguard, "Royal Bodyguard spawns with IsBodyguard & Player Avatar");
        if (bgSq != null)
        {
            foreach (int sid in bgSq.SoldierIds) w.Kernel.MoraleArr[sid] = 12.0f;
            bgSq.MoraleAvg = 12.0f;
            for (int t = 0; t < 120; t++) w.Step(BattleWorld.FixedDt);
            ok &= Assert(w.Discipline.TotalDesertersSpawned == 0, $"Royal Bodyguard never deserts (deserters={w.Discipline.TotalDesertersSpawned})");
        }

        // 2) Player Fortress manual gate open/close toggle (holds open past auto-close timer!)
        var wFort = new BattleWorld(67);
        wFort.SetupSiegeValleyDemo(202, 67);
        var f = wFort.Fortresses.Fortresses[0];
        f.OwnerFaction = FactionDefs.Player;
        foreach (int segId in f.WallSegmentIds) wFort.Fortresses.WallSegments[segId].Faction = FactionDefs.Player;
        bool opened = wFort.Fortresses.ToggleFortressGates(wFort, f.Id);
        ok &= Assert(opened && wFort.Fortresses.AreFortressGatesOpen(f.Id), "Manual gate toggle opens player fortress gate");
        for (int t = 0; t < 180; t++) wFort.Step(BattleWorld.FixedDt);
        ok &= Assert(wFort.Fortresses.AreFortressGatesOpen(f.Id), "Manually opened gate stays open until closed");
        bool stillOpen = wFort.Fortresses.ToggleFortressGates(wFort, f.Id);
        ok &= Assert(!stillOpen && !wFort.Fortresses.AreFortressGatesOpen(f.Id), "Manual gate toggle closes player fortress gate cleanly");

        // 3) Detached Stances: RetreatIfOutnumbered withdraws toward avatar; SilentAmbush stays stealth until close
        var wSt = new BattleWorld(68);
        wSt.Reset(68);
        wSt.AiEnabled = false;
        wSt.FogOfWarEnabled = false;
        wSt.Generals.SpawnPlayerAvatarBodyguard(wSt, new Vector2(0.0f, 0.0f), 0.0f, "主公", 6);
        var sqRetreat = wSt.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 8, new Vector2(85.0f, -20.0f), 0.0f, 4);
        sqRetreat.DetachedOrder = DetachedStance.RetreatIfOutnumbered;
        wSt.SpawnSquad(FactionDefs.Bandit, UnitDefs.Infantry, 18, new Vector2(102.0f, -20.0f), MathF.PI, 6);

        var sqAmbush = wSt.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 10, new Vector2(85.0f, 25.0f), 0.0f, 5);
        sqAmbush.DetachedOrder = DetachedStance.SilentAmbush;
        wSt.SpawnSquad(FactionDefs.Bandit, UnitDefs.Infantry, 10, new Vector2(104.0f, 25.0f), MathF.PI, 5); // 19m away -> stay hidden
        wSt.EnsureNavGridReady();

        for (int t = 0; t < 60; t++) wSt.Step(BattleWorld.FixedDt);
        ok &= Assert(sqRetreat.ForceMarch && sqRetreat.TargetPos.X < 80.0f,
            $"RetreatIfOutnumbered withdraws toward avatar (targetX={sqRetreat.TargetPos.X:F1})");
        ok &= Assert(sqAmbush.IsNightRaiding && sqAmbush.AttackId < 0,
            $"SilentAmbush stays stealthy at 19m (nightRaid={sqAmbush.IsNightRaiding}, attackId={sqAmbush.AttackId})");

        // 4) Captured Distress Dispatch -> Forged Order lures deceived exhausted enemy relief column
        var wDisp = new BattleWorld(69);
        wDisp.SetupLureSiegeScenario(69);
        wDisp.AiEnabled = false;
        wDisp.FogOfWarEnabled = false;
        var df = wDisp.Fortresses.Fortresses[0];
        int enemyBefore = wDisp.RedAlive;
        var forged = wDisp.Couriers.ResolveCapturedDispatch(wDisp, new CourierSystem.CapturedDispatchEvent
        {
            FortressId = df.Id,
            FortressName = df.DisplayName,
            EnemyFaction = FactionDefs.Imperial,
            FortressPos = df.Center,
            InterceptPos = Vector2.Zero,
        }, branch: 1);
        ok &= Assert(forged.Success && wDisp.Couriers.TotalForgedAmbushTraps == 1 && wDisp.RedAlive >= enemyBefore + 20,
            $"Forged enemy order spawns deceived relief ambush column (traps={wDisp.Couriers.TotalForgedAmbushTraps})");

        // 5) Organic Dynamic Events: Castle Turncoat actually opens gate after 11s + Merchant & General Challenge
        wDisp.Logistics.SetCoin(FactionDefs.Player, 200.0f);
        var tcRes = wDisp.WorldEvents.ResolveCastleTurncoat(wDisp, new WorldEventSystem.CastleTurncoatEvent
        {
            FortressId = df.Id,
            FortressName = df.DisplayName,
            EnemyFaction = FactionDefs.Imperial,
            CommanderName = "雷震",
            CommanderTrait = GeneralSystem.GeneralTrait.Reckless,
            IsCounterTrap = false,
            FortressPos = df.Center,
        }, branch: 0);
        ok &= Assert(tcRes.Success && !wDisp.Fortresses.AreFortressGatesOpen(df.Id), "Turncoat bribery scheduled delayed inside betrayal");
        for (int t = 0; t < 380; t++) wDisp.Step(BattleWorld.FixedDt); // ~12.6s
        ok &= Assert(wDisp.Fortresses.AreFortressGatesOpen(df.Id), "Turncoat physically opened fortress gate from inside after 11s");

        var merchRes = WorldEventSystem.ResolveFieldMerchant(wDisp, new WorldEventSystem.FieldMerchantEvent { Pos = Vector2.Zero, NearVillageName = "清林屯" }, 0);
        ok &= Assert(merchRes.Success, "Field merchant feast buff resolves cleanly");

        // 6) Real CC0 BattleAudioEngine loads all 26 real sample banks (including pure CavalryHooves + HorseNeigh!)
        var audio = new BattleAudioEngine();
        audio.EnsureInitialized();
        ok &= Assert(audio.LoadedBankCount == 26 && audio.TotalLoadedSamples >= 57,
            $"BattleAudioEngine loaded all 26 real CC0/PD sample banks ({audio.LoadedBankCount} banks, {audio.TotalLoadedSamples} samples)");
        audio.Free();

        if (ok) GD.Print("PASS: Detached Stances, Royal Bodyguard, Manual Gates, Captured Dispatches, Dynamic Events & Procedural Audio");
        return ok;
    }

    private static bool TestGrainLogisticsVillagesConvoysAndSiegeStarvation()
    {
        bool ok = true;

        // 1) Categorized Villages: starter cell (0,0) is always Grain; wider scan spawns multiple categories; BuyGrain works
        var wV = new BattleWorld(404);
        wV.SetupInfiniteWorldDemo(404, 42, false, false);
        wV.AiEnabled = false;
        wV.FogOfWarEnabled = false;
        wV.Villages.EnsureVillagesAround(wV, Vector2.Zero);
        wV.Villages.EnsureVillagesAround(wV, new Vector2(460.0f, 0.0f));
        wV.Villages.EnsureVillagesAround(wV, new Vector2(-460.0f, 460.0f));
        wV.Villages.EnsureVillagesAround(wV, new Vector2(460.0f, -460.0f));
        var kindsSeen = new HashSet<VillageKind>();
        VillageSystem.Village starterV = wV.Villages.Villages.Count > 0 ? wV.Villages.Villages[0] : null;
        foreach (var v in wV.Villages.Villages)
        {
            kindsSeen.Add(v.Kind);
            if (v.Cell == Vector2I.Zero) starterV = v;
        }
        ok &= Assert(starterV != null && starterV.Kind == VillageKind.Grain && starterV.GrainProdPerSec > 2.5f,
            $"Starter village is Grain village (kind={starterV?.Kind}, prod={starterV?.GrainProdPerSec:F1})");
        ok &= Assert(kindsSeen.Count >= 2, $"Categorized villages spawn multiple distinct kinds (seen={kindsSeen.Count})");

        // Player starts with physical Baggage Train & refills nearby low-ration squad
        var bag = wV.GrainLogistics.GetPlayerBaggageTrain(wV);
        ok &= Assert(bag != null && bag.CarriedGrain >= 250.0f, $"Player starts with physical Baggage Train (grain={bag?.CarriedGrain:F0})");
        if (bag != null)
        {
            var bagPos = wV.GetSquadCentroid(bag.Id);
            var sqHungry = wV.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 10, bagPos + new Vector2(6.0f, 0.0f), 0.0f, 5);
            sqHungry.Rations = 40.0f;
            float bagBefore = bag.CarriedGrain;
            for (int t = 0; t < 75; t++) wV.Step(BattleWorld.FixedDt);
            ok &= Assert(sqHungry.Rations > 75.0f && bag.CarriedGrain < bagBefore,
                $"Baggage Train auto-refills nearby squad rations ({sqHungry.Rations:F1}%, bag {bagBefore:F0}->{bag.CarriedGrain:F0})");

            // BuyGrain from starter village delivers grain directly into Baggage Train
            if (starterV != null)
            {
                wV.Logistics.SetCoin(FactionDefs.Player, 200.0f);
                bag.CarriedGrain = 120.0f;
                var buyRes = wV.Villages.BuyGrainFromVillage(wV, starterV);
                ok &= Assert(buyRes.Success && bag.CarriedGrain > 200.0f,
                    $"Buying grain from Grain Village tops up Baggage Train (ok={buyRes.Success}, grain={bag.CarriedGrain:F0})");
            }
        }

        // 2) Fortress Cannot Feed Its Garrison Alone -> drains to 0 -> Reckless commander triggers starvation sally & opens gate!
        var wSiege = new BattleWorld(405);
        wSiege.SetupLureSiegeScenario(405);
        wSiege.AiEnabled = false;
        wSiege.FogOfWarEnabled = false;
        var fort = wSiege.Fortresses.Fortresses[0];
        // Ensure a healthy garrison inside fortress so upkeep > self-production
        wSiege.SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 45, fort.KeepPos + new Vector2(3.0f, 0.0f), 0.0f, 9);
        for (int t = 0; t < 35; t++) wSiege.Step(BattleWorld.FixedDt);
        ok &= Assert(fort.GrainUpkeepPerSec > fort.GrainProdPerSec,
            $"Fortress garrison upkeep ({fort.GrainUpkeepPerSec:F2}/s) strictly exceeds self-production ({fort.GrainProdPerSec:F2}/s)");

        fort.GrainStock = 0.5f;
        for (int t = 0; t < 45; t++) wSiege.Step(BattleWorld.FixedDt);
        ok &= Assert(fort.GrainStock <= 0.01f && fort.StarvationSallyTriggered && wSiege.Fortresses.AreFortressGatesOpen(fort.Id),
            $"Starving Reckless fortress drains to 0, triggers sally ({fort.StarvationSallyTriggered}) and opens gate ({wSiege.Fortresses.AreFortressGatesOpen(fort.Id)})");

        // 3) Physical Grain Convoys: player intercepts enemy convoy (seizes grain) & friendly convoy delivers to Baggage Train
        var wConv = new BattleWorld(406);
        wConv.Reset(406);
        wConv.AiEnabled = false;
        wConv.FogOfWarEnabled = false;
        var pBag = wConv.GrainLogistics.SpawnPlayerBaggageTrain(wConv, new Vector2(0.0f, 0.0f), 0.0f, 150.0f);
        var pRaider = wConv.SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 12, new Vector2(52.0f, 0.0f), MathF.PI, 4);
        wConv.EnsureNavGridReady();

        var enemyConvoy = wConv.GrainLogistics.TrySpawnGrainConvoy(wConv, FactionDefs.Imperial,
            new Vector2(40.0f, 0.0f), new Vector2(120.0f, 0.0f), 110.0f, 1, -1, targetBaggage: false);
        ok &= Assert(enemyConvoy != null && enemyConvoy.IsGrainConvoy, "Enemy physical grain convoy spawned");
        for (int t = 0; t < 40; t++) wConv.Step(BattleWorld.FixedDt);
        ok &= Assert(wConv.GrainLogistics.TotalConvoysRaidedByPlayer >= 1 && pBag.CarriedGrain > 220.0f,
            $"Player squad physically intercepts enemy grain convoy and seizes grain (raided={wConv.GrainLogistics.TotalConvoysRaidedByPlayer}, bag={pBag.CarriedGrain:F0})");

        pBag.CarriedGrain = 100.0f;
        var friendlyConvoy = wConv.GrainLogistics.TrySpawnGrainConvoy(wConv, FactionDefs.Player,
            new Vector2(12.0f, 0.0f), new Vector2(0.0f, 0.0f), 90.0f, 2, -1, targetBaggage: true);
        ok &= Assert(friendlyConvoy != null, "Friendly physical grain convoy spawned");
        for (int t = 0; t < 40; t++) wConv.Step(BattleWorld.FixedDt);
        ok &= Assert(wConv.GrainLogistics.TotalConvoysDelivered >= 1 && pBag.CarriedGrain >= 185.0f,
            $"Friendly grain convoy delivers load to Baggage Train (delivered={wConv.GrainLogistics.TotalConvoysDelivered}, bag={pBag.CarriedGrain:F0})");

        // 4) Gentle Escapable Starvation: empty rations caps stamina at 62%, drains SAN/Morale only to safe floors (>=40), ZERO HP loss!
        var wStarve = new BattleWorld(407);
        wStarve.Reset(407);
        wStarve.AiEnabled = false;
        wStarve.FogOfWarEnabled = false;
        wStarve.MoraleEnabled = true;
        var sqStr = wStarve.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 8, new Vector2(0.0f, 0.0f), 0.0f, 4);
        sqStr.Rations = 0.0f;
        var kS = wStarve.Kernel;
        float hpBefore = kS.HpArr[sqStr.SoldierIds[0]];
        foreach (int sid in sqStr.SoldierIds)
        {
            kS.StaminaArr[sid] = 95.0f;
            kS.SanityArr[sid] = 43.0f;
            kS.MoraleArr[sid] = 44.0f;
        }
        for (int t = 0; t < 360; t++) wStarve.Step(BattleWorld.FixedDt); // 12 seconds starved
        float hpAfter = kS.HpArr[sqStr.SoldierIds[0]];
        float stamAfter = kS.StaminaArr[sqStr.SoldierIds[0]];
        float sanAfter = kS.SanityArr[sqStr.SoldierIds[0]];
        float morAfter = kS.MoraleArr[sqStr.SoldierIds[0]];
        ok &= Assert(MathF.Abs(hpAfter - hpBefore) < 0.01f, $"Empty rations causes ZERO HP death (hp {hpBefore:F1}->{hpAfter:F1})");
        ok &= Assert(stamAfter <= GrainLogisticsSystem.EmptyRationsStaminaCap + 0.5f,
            $"Empty rations caps stamina at {GrainLogisticsSystem.EmptyRationsStaminaCap}% (actual={stamAfter:F1}%)");
        ok &= Assert(sanAfter >= GrainLogisticsSystem.StarveSanityFloor - 0.5f && morAfter >= GrainLogisticsSystem.StarveMoraleFloor - 0.5f,
            $"Gentle starvation respects safe floors (SAN={sanAfter:F1}>=40, Morale={morAfter:F1}>=42)");

        if (ok) GD.Print("PASS: Physical Grain Logistics, Categorized Villages, Auto Convoys & Gentle Escapable Starvation");
        return ok;
    }

    private static bool TestCommanderWasdVisionAndEvasiveScout()
    {
        bool ok = true;

        // 1) Mixed Infantry + Cavalry + General Speed Adaptation: Cavalry & General match infantry speed and NEVER rush ahead!
        var wMix = new BattleWorld(508);
        wMix.Reset(508);
        wMix.AiEnabled = false;
        wMix.FogOfWarEnabled = false;
        var sqInf = wMix.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 18, new Vector2(0.0f, 0.0f), 0.0f, 6);
        var sqCav = wMix.SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 6, new Vector2(-4.0f, 0.0f), 0.0f, 3);
        wMix.Generals.AttachGeneralToSquad(wMix, sqCav, "主帅", GeneralSystem.GeneralTrait.Balanced, isPlayerAvatar: true);
        int mergedId = wMix.MergeSquads(new[] { sqInf.Id, sqCav.Id });
        var mergedSq = wMix.GetSquad(mergedId);
        wMix.EnsureNavGridReady();
        ok &= Assert(mergedSq != null && mergedSq.UnitType == UnitDefs.Mixed, "Merged Infantry + Cavalry/General forms Mixed squad");

        wMix.IssueSquadMoveOrder(mergedId, new Vector2(45.0f, 0.0f), 0.0f);
        for (int t = 0; t < 90; t++) wMix.Step(BattleWorld.FixedDt); // 3s march
        var kM = wMix.Kernel;
        float footMaxX = float.NegativeInfinity, mountedMaxX = float.NegativeInfinity;
        foreach (int sid in mergedSq.SoldierIds)
        {
            if (kM.AliveArr[sid] == 0) continue;
            if (kM.IsUnitMounted(kM.UnitTypeIdArr[sid])) mountedMaxX = MathF.Max(mountedMaxX, kM.PosXArr[sid]);
            else footMaxX = MathF.Max(footMaxX, kM.PosXArr[sid]);
        }
        ok &= Assert(mountedMaxX <= footMaxX + 1.5f && footMaxX > 6.0f,
            $"Merged Cavalry & General adapt to Infantry speed on normal march (footMaxX={footMaxX:F1}m, mountedMaxX={mountedMaxX:F1}m)");

        // 1b) ForceMarch (double-RMB) unlocks cavalry full speed even in a mixed squad!
        wMix.IssueSquadMoveOrder(mergedId, new Vector2(110.0f, 0.0f), 0.0f, forceMarch: true);
        for (int t = 0; t < 45; t++) wMix.Step(BattleWorld.FixedDt);
        float footFmMaxX = float.NegativeInfinity, mntFmMaxX = float.NegativeInfinity;
        foreach (int sid in mergedSq.SoldierIds)
        {
            if (kM.AliveArr[sid] == 0) continue;
            if (kM.IsUnitMounted(kM.UnitTypeIdArr[sid])) mntFmMaxX = MathF.Max(mntFmMaxX, kM.PosXArr[sid]);
            else footFmMaxX = MathF.Max(footFmMaxX, kM.PosXArr[sid]);
        }
        ok &= Assert(mntFmMaxX > footFmMaxX + 1.5f,
            $"Double-RMB ForceMarch unlocks cavalry speed in mixed squad (foot={footFmMaxX:F1}m, cav={mntFmMaxX:F1}m)");

        // 1c) Alt+RMB KeepFormationMarch preserves intact rectangular formation & settles cleanly without orbiting stragglers!
        var wForm = new BattleWorld(511);
        wForm.Reset(511);
        wForm.AiEnabled = false;
        wForm.FogOfWarEnabled = false;
        var rectSq = wForm.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 30, new Vector2(0.0f, 0.0f), 0.0f, 10);
        wForm.EnsureNavGridReady();
        wForm.IssueSquadMoveOrder(rectSq.Id, new Vector2(22.0f, 0.0f), 0.0f, forceFormation: true, keepFormationMarch: true);
        ok &= Assert(rectSq.KeepFormationMarch && rectSq.ForceFormation, "Alt+RMB sets KeepFormationMarch & ForceFormation");
        for (int t = 0; t < 240; t++) wForm.Step(BattleWorld.FixedDt); // 8s -> arrive & settle
        int movingStragglers = 0;
        var kF = wForm.Kernel;
        foreach (int sid in rectSq.SoldierIds)
        {
            if (kF.AliveArr[sid] == 0) continue;
            float spdSq = kF.VelXArr[sid] * kF.VelXArr[sid] + kF.VelYArr[sid] * kF.VelYArr[sid];
            if (spdSq > 0.35f) movingStragglers++;
        }
        ok &= Assert(rectSq.SettledReordered && movingStragglers <= 1 && rectSq.ColumnBlend < 0.05f,
            $"KeepFormationMarch holds rectangle & settles cleanly without orbiting stragglers (reordered={rectSq.SettledReordered}, moving={movingStragglers}, colBlend={rectSq.ColumnBlend:F2})");

        // 1d) Strict Surrender Prerequisites + Anti-Spam Refusal Lock
        var wSur = new BattleWorld(512);
        wSur.Reset(512);
        wSur.AiEnabled = false;
        wSur.FogOfWarEnabled = false;
        wSur.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 45, new Vector2(-30.0f, 0.0f), 0.0f, 9);
        var eSur = wSur.SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 15, new Vector2(0.0f, 0.0f), MathF.PI, 5);
        var eGen = wSur.Generals.AttachGeneralToSquad(wSur, eSur, "敌将");
        var ctxBlocked = ParleySystem.Evaluate(wSur, eSur.Id);
        ok &= Assert(!ctxBlocked.CanDemandSurrender && ctxBlocked.EnemyGeneralAlive,
            $"Surrender blocked while enemy general alive & unencircled ({ctxBlocked.SurrenderBlockReason})");
        // Kill enemy general + encircle from opposite flank -> surrender becomes eligible!
        wSur.Kernel.KillSoldierDirect(eGen.SoldierId, -1, wSur.SimTime);
        wSur.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 15, new Vector2(24.0f, 0.0f), MathF.PI, 5);
        wSur.SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 15, new Vector2(0.0f, 24.0f), -MathF.PI * 0.5f, 5);
        var ctxReady = ParleySystem.Evaluate(wSur, eSur.Id);
        ok &= Assert(ctxReady.CanDemandSurrender && !ctxReady.EnemyGeneralAlive && ctxReady.IsEncircled,
            $"Killing general + encirclement unlocks surrender (chance={ctxReady.SurrenderChance:F2})");
        // Simulate a refusal -> immediately blocks spam-clicking!
        eSur.SurrenderRefuseCount = 1;
        eSur.SurrenderRefusedAt = wSur.SimTime;
        eSur.SurrenderRefuseAliveSnap = wSur.GetSquadAliveCount(eSur.Id);
        var ctxLocked = ParleySystem.Evaluate(wSur, eSur.Id);
        ok &= Assert(!ctxLocked.CanDemandSurrender, $"Refusal immediately locks anti-spam cooldown ({ctxLocked.SurrenderBlockReason})");

        // 1e) Veterancy Rank bits packed cleanly into EntityBuffers.PackPose (bits 6..7)
        int packedElite = EntityBuffers.PackPose(default, default, 0, 255, VeterancySystem.RankElite);
        ok &= Assert(((packedElite >> 6) & 3) == VeterancySystem.RankElite, "EntityBuffers.PackPose encodes Elite rank cleanly in bits 6..7");

        // 2) Real Grain Consumption & Silver Coin Readout: army near Baggage Train & Camp visibly drains net grain!
        var wGrain = new BattleWorld(510);
        wGrain.SetupInfiniteWorldDemo(303, 510, true, false);
        wGrain.AiEnabled = false;
        wGrain.FogOfWarEnabled = false;
        float coin0 = wGrain.Logistics.GetCoin(FactionDefs.Player);
        float grain0 = wGrain.GrainLogistics.GetPlayerTotalGrain(wGrain);
        for (int t = 0; t < 120; t++) wGrain.Step(BattleWorld.FixedDt); // 4s
        float coin1 = wGrain.Logistics.GetCoin(FactionDefs.Player);
        float grain1 = wGrain.GrainLogistics.GetPlayerTotalGrain(wGrain);
        ok &= Assert(coin0 >= 150.0f && coin1 > coin0, $"Silver coins start valid and accrue cleanly ({coin0:F0}->{coin1:F0})");
        ok &= Assert(grain1 < grain0 - 1.5f, $"Army near Baggage Train & Camp actively consumes real grain ({grain0:F1}->{grain1:F1})");

        // 3) Military Emergency Detection for Bottom-Right Leisure Folder auto-hide
        ok &= Assert(!Conquerer.Ui.HudOverlay.IsPlayerInMilitaryEmergency(wGrain), "Peacetime world is NOT in military emergency");
        wGrain.Couriers.EmitDangerAlert(wGrain, Vector2.Zero, "测试遇险");
        ok &= Assert(Conquerer.Ui.HudOverlay.IsPlayerInMilitaryEmergency(wGrain), "Active danger alert triggers military emergency (hides leisure folder)");

        // 4) Evasive Scout Task (探索探图): explores unexplored fog AND flees immediately when encountering hostiles!
        var wSc = new BattleWorld(509);
        wSc.Reset(509);
        wSc.AiEnabled = false;
        wSc.FogOfWarEnabled = true;
        wSc.Generals.SpawnPlayerAvatarBodyguard(wSc, new Vector2(-120.0f, 0.0f), 0.0f, "主帅", 6);
        var scoutSq = wSc.SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 10, new Vector2(0.0f, 0.0f), 0.0f, 5);
        scoutSq.TacticalRole = SquadTacticalRole.Scout;
        scoutSq.ScoutHeading = Vector2.Right;
        wSc.EnsureNavGridReady();
        wSc.RefreshVision();

        var startScoutPos = wSc.GetSquadCentroid(scoutSq.Id);
        for (int t = 0; t < 75; t++) wSc.Step(BattleWorld.FixedDt);
        var afterExplorePos = wSc.GetSquadCentroid(scoutSq.Id);
        ok &= Assert(afterExplorePos.DistanceTo(startScoutPos) > 8.0f,
            $"Scout squad autonomously moves to explore fog ({afterExplorePos.DistanceTo(startScoutPos):F1}m)");

        var scoutNow = wSc.GetSquadCentroid(scoutSq.Id);
        var threatPos = scoutNow + new Vector2(26.0f, 0.0f);
        wSc.SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 24, threatPos, MathF.PI, 6);
        int aliveBefore = wSc.GetSquadAliveCount(scoutSq.Id);
        for (int t = 0; t < 75; t++) wSc.Step(BattleWorld.FixedDt);
        var afterEvadePos = wSc.GetSquadCentroid(scoutSq.Id);
        int aliveAfter = wSc.GetSquadAliveCount(scoutSq.Id);
        ok &= Assert(afterEvadePos.DistanceTo(threatPos) > 31.5f && aliveAfter == aliveBefore,
            $"Scout squad evades nearby hostile and preserves 100% strength without detaching couriers (dist={afterEvadePos.DistanceTo(threatPos):F1}m, alive={aliveAfter}/{aliveBefore})");

        if (ok) GD.Print("PASS: Free Camera & Multi-Squad Vision, Mixed-Squad Foot Pace, Real Grain Burn, Minimap Danger Alerts, Leisure Emergency Filter & Evasive Scout");
        return ok;
    }

    private static string FormatDict(Dictionary<string, int> d)
    {
        var parts = new List<string>(d.Count);
        foreach (var kv in d) parts.Add($"{kv.Key}:{kv.Value}");
        parts.Sort();
        return string.Join(", ", parts);
    }
}
