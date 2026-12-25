using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Scenario setups, Sandbox presets, infinite world streaming, fortress garrison virtualization,
/// and field encounter streaming for BattleWorld.
/// </summary>
public partial class BattleWorld
{
    private bool _encountersEnabled;
    private int _encounterSeed;
    private bool _deferCameraCells;
    private Vector2I _encounterCameraCell = new(999999, 999999);
    private readonly RandomNumberGenerator _encounterRng = new();
    private readonly Dictionary<Vector2I, List<Squad>> _encounterSquads = new();
    private readonly Dictionary<Vector2I, bool> _encounterCleared = new();
    private HashSet<Vector2I> _encounterLoadedCells = new();
    public readonly HashSet<Vector2I> PendingEncounterChunks = new();

    public void SetupDemoBattle(int seedValue = 42)
    {
        Reset(seedValue);
        AiEnabled = true;
        SpawnSquad(0, UnitDefs.Infantry, 45, new Vector2(-27.5f, -10.5f), 0.0f, 9, 1.6f, 1.6f);
        SpawnSquad(0, UnitDefs.Infantry, 45, new Vector2(-27.5f, 10.5f), 0.0f, 9, 1.6f, 1.6f);
        SpawnSquad(0, UnitDefs.Archer, 30, new Vector2(-40.0f, 0.0f), 0.0f, 10, 1.6f, 1.6f);

        SpawnSquad(1, UnitDefs.Infantry, 45, new Vector2(27.5f, -10.5f), MathF.PI, 9, 1.6f, 1.6f);
        SpawnSquad(1, UnitDefs.Infantry, 45, new Vector2(27.5f, 10.5f), MathF.PI, 9, 1.6f, 1.6f);
        SpawnSquad(1, UnitDefs.Archer, 30, new Vector2(40.0f, 0.0f), MathF.PI, 10, 1.6f, 1.6f);
        AssignDefaultGenerals();
    }

    public void SetupRiverValleyDemo(int terrainSeed = 101, int battleSeed = 42)
    {
        Reset(battleSeed);
        SetTerrain(TerrainGenerator.GenerateRiverValleyMap(terrainSeed));
        AiEnabled = true;
        float northY = Terrain.Fords.Count >= 2 ? Terrain.Fords[0].Center.Y : -18.0f;
        float southY = Terrain.Fords.Count >= 2 ? Terrain.Fords[1].Center.Y : 18.0f;

        SpawnSquad(0, UnitDefs.Infantry, 45, new Vector2(-28.0f, northY), 0.0f, 9, 1.6f, 1.6f);
        SpawnSquad(0, UnitDefs.Infantry, 45, new Vector2(-28.0f, southY), 0.0f, 9, 1.6f, 1.6f);
        SpawnSquad(0, UnitDefs.Archer, 30, new Vector2(-36.0f, 0.0f), 0.0f, 10, 1.6f, 1.6f);

        SpawnSquad(1, UnitDefs.Infantry, 45, new Vector2(28.0f, northY), MathF.PI, 9, 1.6f, 1.6f);
        SpawnSquad(1, UnitDefs.Infantry, 45, new Vector2(28.0f, southY), MathF.PI, 9, 1.6f, 1.6f);
        SpawnSquad(1, UnitDefs.Archer, 30, new Vector2(36.0f, 0.0f), MathF.PI, 10, 1.6f, 1.6f);
        SpawnSquad(1, UnitDefs.Cavalry, 15, new Vector2(30.0f, 2.0f), MathF.PI, 5, 2.0f, 2.0f);
        AssignDefaultGenerals();
    }

    public void SetupSiegeValleyDemo(int terrainSeed = 202, int battleSeed = 42)
    {
        Reset(battleSeed);
        SetTerrain(TerrainGenerator.GenerateSiegeValleyMap(terrainSeed));
        var siegeLayout = FortressGenerator.BuildFixedScenarioLayout(new Vector2(38.0f, 0.0f), 42.0f, 34.0f, 3.0f, new StringName("west"), terrainSeed);
        var siegeSpec = new MacroWorldPlanner.FortressSpec
        {
            HasFortress = true,
            Center = new Vector2(38.0f, 0.0f),
            Width = 42.0f,
            Height = 34.0f,
            BaseElevation = 3.0f,
            GateSide = new StringName("west"),
            GateHp = FortressSystem.DefaultHpGate,
            Tier = 2,
            Archetype = MacroWorldPlanner.ArchetypePlainsFortress,
            ArchetypeCn = "山谷关城",
            Layout = siegeLayout,
        };
        var fort = Fortresses.CreateGeneratedFortress(siegeSpec, 1);
        MarkStructureDirty();
        EnsureNavGridReady();
        AiEnabled = true;

        SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-30.0f, -15.0f), 0.0f, 7, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-27.0f, 0.0f), 0.0f, 7, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Infantry, 35, new Vector2(-30.0f, 15.0f), 0.0f, 7, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Archer, 25, new Vector2(-42.0f, -9.0f), 0.0f, 8, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Archer, 25, new Vector2(-42.0f, 9.0f), 0.0f, 8, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Cavalry, 15, new Vector2(-48.0f, -24.0f), 0.0f, 5, 2.2f, 2.2f);
        GrainLogistics.SpawnPlayerBaggageTrain(this, new Vector2(-54.0f, 0.0f), 0.0f, 340.0f);

        var gate = siegeLayout.Gates[0];
        var gateEdge = siegeLayout.WallSegments[gate.SegmentIndex];
        fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Archer, 25, gateEdge.A.Lerp(gate.Pos, 0.25f), MathF.PI, 8, 1.05f, 1.15f).Id);
        fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Archer, 25, gateEdge.B.Lerp(gate.Pos, 0.25f), MathF.PI, 8, 1.05f, 1.15f).Id);
        fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Infantry, 40, gate.InnerPoint, MathF.PI, 8, 1.4f, 1.4f).Id);
        fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Infantry, 40, fort.KeepPos + new Vector2(3.0f, 0.0f), MathF.PI, 8, 1.5f, 1.5f).Id);
        AssignDefaultGenerals("镇北将军", "守城将领");
    }

    /// <summary>
    /// Fixed Tactical Tutorial Scenario 1: Canyon Ambush (绝谷伏击).
    /// Teaches: Village Intel -> Splitting/Deploying Archers onto Canyon Rims -> Baiting a Reckless General into Crossfire.
    /// </summary>
    public void SetupCanyonAmbushScenario(int battleSeed = 42)
    {
        Reset(battleSeed);
        SetTerrain(TerrainGenerator.GenerateCanyonAmbushMap(404));
        EnsureNavGridReady();
        AiEnabled = true;
        MoraleEnabled = true;
        ScenarioTitle = "教学关卡一 · 绝谷伏击";
        ScenarioObjective = "先右键【谷口庄】探听敌将性格，再用[U]抽调或[Y]画阵将弓兵送上南北崖顶，以轻骑诱敌入谷伏击！";

        // Player force at western canyon mouth (+ dedicated loyal Royal Bodyguard escort behind front line)
        SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 28, new Vector2(-42.0f, 0.0f), 0.0f, 7, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Archer, 30, new Vector2(-50.0f, -6.0f), 0.0f, 10, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 12, new Vector2(-32.0f, 8.0f), 0.0f, 4, 2.0f, 2.0f);
        Generals.SpawnPlayerAvatarBodyguard(this, new Vector2(-56.0f, 6.0f), 0.0f, "主帅·镇北将军", 8);
        GrainLogistics.SpawnPlayerBaggageTrain(this, new Vector2(-60.0f, -4.0f), 0.0f, 320.0f);

        // Enemy force in eastern valley led by a Reckless general who chases bait straight into the canyon!
        var eMain = SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 36, new Vector2(46.0f, 0.0f), MathF.PI, 8, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 24, new Vector2(54.0f, -8.0f), MathF.PI, 6, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Imperial, UnitDefs.Cavalry, 16, new Vector2(52.0f, 10.0f), MathF.PI, 4, 2.0f, 2.0f);
        Generals.AttachGeneralToSquad(this, eMain, "烈虎将·庞烈", GeneralSystem.GeneralTrait.Reckless,
            "庞烈生性暴躁、见轻骑挑衅必倾巢穷追入谷！切莫在谷口硬拼，将弓手分派南北悬崖树林再诱其深入！");

        // Friendly border village near player camp offering free intel & tactical tutorial guidance
        Villages.SpawnScenarioVillage(this, "谷口庄", new Vector2(-56.0f, -30.0f), 42.0f,
            "【战术指引】① 选中弓兵后按 [U]（或拖拽拉线）分别派驻南北崖顶林地；② 派轻骑入谷吸引庞烈视线后向西回撤；③ 敌军踏入峡谷即遭双面箭雨与士气溃散，可右键逃兵或指定督战队体验军法！");
    }

    /// <summary>
    /// Fixed Tactical Tutorial Scenario 2: Lure Out &amp; Siege (调虎离山).
    /// Teaches: Village Intel -> Hiding Main Army in Flanking Woods / Night Raid -> Baiting Reckless Garrison Out of Castle Gate -> Storming Empty Keep.
    /// </summary>
    public void SetupLureSiegeScenario(int battleSeed = 42)
    {
        Reset(battleSeed);
        SetTerrain(TerrainGenerator.GenerateLureSiegeMap(505));
        var lureLayout = FortressGenerator.BuildFixedScenarioLayout(new Vector2(40.0f, 0.0f), 40.0f, 34.0f, 3.0f, new StringName("west"), 505);
        var lureSpec = new MacroWorldPlanner.FortressSpec
        {
            HasFortress = true,
            Center = new Vector2(40.0f, 0.0f),
            Width = 40.0f,
            Height = 34.0f,
            BaseElevation = 3.0f,
            GateSide = new StringName("west"),
            GateHp = 260.0f,
            Tier = 2,
            Archetype = MacroWorldPlanner.ArchetypePlainsFortress,
            ArchetypeCn = "黑水关",
            Layout = lureLayout,
        };
        var fort = Fortresses.CreateGeneratedFortress(lureSpec, FactionDefs.Imperial);
        MarkStructureDirty();
        EnsureNavGridReady();
        AiEnabled = true;
        MoraleEnabled = true;
        ScenarioTitle = "教学关卡二 · 调虎离山";
        ScenarioObjective = "先右键【清林屯】探听守将虚实；将主力隐蔽于两侧树林，派轻骑城下挑衅引敌开城追出，再率大军直扑空城！";

        // Player force on the west (+ dedicated loyal Royal Bodyguard escort behind front line so bait cav doesn't risk avatar!)
        SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 34, new Vector2(-42.0f, -14.0f), 0.0f, 7, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 34, new Vector2(-42.0f, 14.0f), 0.0f, 7, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Archer, 24, new Vector2(-50.0f, 0.0f), 0.0f, 8, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 12, new Vector2(-28.0f, 0.0f), 0.0f, 4, 2.0f, 2.0f);
        Generals.SpawnPlayerAvatarBodyguard(this, new Vector2(-57.0f, -8.0f), 0.0f, "主帅·镇北将军", 8);
        GrainLogistics.SpawnPlayerBaggageTrain(this, new Vector2(-61.0f, 6.0f), 0.0f, 340.0f);

        // Enemy fortress garrison inside new polygonal citadel, led by a Reckless general who opens the gate and sallies out!
        var gate = lureLayout.Gates[0];
        var gateEdge = lureLayout.WallSegments[gate.SegmentIndex];
        fort.GarrisonSquadIds.Add(SpawnSquad(FactionDefs.Imperial, UnitDefs.Archer, 16, gateEdge.A.Lerp(gate.Pos, 0.25f), MathF.PI, 8, 1.05f, 1.15f).Id);
        fort.GarrisonSquadIds.Add(SpawnSquad(FactionDefs.Imperial, UnitDefs.Archer, 16, gateEdge.B.Lerp(gate.Pos, 0.25f), MathF.PI, 8, 1.05f, 1.15f).Id);
        var eSallyInf = SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 36, gate.InnerPoint, MathF.PI, 8, 1.45f, 1.45f);
        var eSallyCav = SpawnSquad(FactionDefs.Imperial, UnitDefs.Cavalry, 14, gate.InnerPoint + new Vector2(5.5f, 5.0f), MathF.PI, 4, 2.0f, 2.0f);
        var eKeepGuard = SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 18, fort.KeepPos + new Vector2(4.0f, 0.0f), MathF.PI, 6, 1.5f, 1.5f);
        fort.GarrisonSquadIds.Add(eSallyInf.Id);
        fort.GarrisonSquadIds.Add(eSallyCav.Id);
        fort.GarrisonSquadIds.Add(eKeepGuard.Id);
        Generals.AttachGeneralToSquad(this, eSallyInf, "铁面守将·雷震", GeneralSystem.GeneralTrait.Reckless,
            "守将雷震悍勇好胜！若有小股轻骑至西门外挑衅，必大开城门率步骑精锐追出，城门与中枢登时虚弱！");

        // Friendly village outside offering intel & tutorial steps
        Villages.SpawnScenarioVillage(this, "清林屯", new Vector2(-56.0f, 30.0f), 42.0f,
            "【战术指引】① 将主力隐蔽于两侧树林避开敌军视野；② 派轻骑驰至西门外引出雷震开城追击；③ 林中大军趁门大开直入夺城，或拦截敌方求援骑兵！");
    }

    /// <summary>
    /// Fixed Alpine Tactical Scenario: Mountain Pass Battle (群山关隘会战).
    /// Showcases true multi-scale chiseled mountain ridges, deep-water ford chokepoints,
    /// steep-slope stamina/cavalry mechanics, and fortress high-ground counter-sallies.
    /// </summary>
    public void SetupMountainPassScenario(int battleSeed = 42)
    {
        Reset(battleSeed);
        SetTerrain(TerrainGenerator.GenerateMountainPassMap(606));
        var passLayout = FortressGenerator.BuildFixedScenarioLayout(new Vector2(56.0f, 0.0f), 40.0f, 32.0f, 4.2f, new StringName("west"), 606);
        var passSpec = new MacroWorldPlanner.FortressSpec
        {
            HasFortress = true,
            Center = new Vector2(56.0f, 0.0f),
            Width = 40.0f,
            Height = 32.0f,
            BaseElevation = 4.2f,
            GateSide = new StringName("west"),
            GateHp = FortressSystem.DefaultHpGate,
            Tier = 2,
            Archetype = MacroWorldPlanner.ArchetypePlainsFortress,
            ArchetypeCn = "铁壁关",
            Layout = passLayout,
        };
        var fort = Fortresses.CreateGeneratedFortress(passSpec, FactionDefs.Imperial);
        MarkStructureDirty();
        EnsureNavGridReady();
        AiEnabled = true;
        MoraleEnabled = true;
        ScenarioTitle = "群山关隘会战 · 铁壁关";
        ScenarioObjective = "深水河道不可强渡！争夺两处浅滩并沿山梁小道夺取南北高地俯射铁壁关，谨防守军开城派骑兵出击夺高！";

        // Player combined-arms force on the western valley bank
        SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 36, new Vector2(-46.0f, 4.0f), 0.0f, 9, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Infantry, 32, new Vector2(-48.0f, -18.0f), 0.0f, 8, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Archer, 28, new Vector2(-58.0f, -8.0f), 0.0f, 8, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Archer, 24, new Vector2(-58.0f, 14.0f), 0.0f, 8, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Player, UnitDefs.Cavalry, 16, new Vector2(-62.0f, -26.0f), 0.0f, 4, 2.0f, 2.0f);
        Generals.SpawnPlayerAvatarBodyguard(this, new Vector2(-68.0f, 2.0f), 0.0f, "主帅·镇北将军", 8);
        GrainLogistics.SpawnPlayerBaggageTrain(this, new Vector2(-74.0f, -4.0f), 0.0f, 380.0f);

        // Enemy ford vanguard holding the eastern bank of the shallow crossing
        SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 34, new Vector2(8.0f, 4.0f), MathF.PI, 8, 1.5f, 1.5f);
        SpawnSquad(FactionDefs.Imperial, UnitDefs.Archer, 22, new Vector2(16.0f, -12.0f), MathF.PI, 8, 1.5f, 1.5f);

        // Enemy alpine fortress garrison (Balanced commander -> opens gate to counter high-ground archers!)
        var gate = passLayout.Gates[0];
        var gateEdge = passLayout.WallSegments[gate.SegmentIndex];
        fort.GarrisonSquadIds.Add(SpawnSquad(FactionDefs.Imperial, UnitDefs.Archer, 20, gateEdge.A.Lerp(gate.Pos, 0.25f), MathF.PI, 8, 1.05f, 1.15f).Id);
        fort.GarrisonSquadIds.Add(SpawnSquad(FactionDefs.Imperial, UnitDefs.Archer, 20, gateEdge.B.Lerp(gate.Pos, 0.25f), MathF.PI, 8, 1.05f, 1.15f).Id);
        var eGuardInf = SpawnSquad(FactionDefs.Imperial, UnitDefs.Infantry, 36, gate.InnerPoint, MathF.PI, 8, 1.45f, 1.45f);
        var eSallyCav = SpawnSquad(FactionDefs.Imperial, UnitDefs.Cavalry, 16, fort.KeepPos + new Vector2(4.0f, -5.0f), MathF.PI, 4, 2.0f, 2.0f);
        fort.GarrisonSquadIds.Add(eGuardInf.Id);
        fort.GarrisonSquadIds.Add(eSallyCav.Id);
        Generals.AttachGeneralToSquad(this, eGuardInf, "铁关守将·严岳", GeneralSystem.GeneralTrait.Balanced,
            "严岳善守关隘且极重制高点：若被高地弓箭压制，必遣精骑出城争夺山梁！");

        Villages.SpawnScenarioVillage(this, "关西驿", new Vector2(-72.0f, 24.0f), 45.0f,
            "【关隘军情】深水激流不可渡，唯中北两处浅滩可通；骑兵切忌逆陡坡强冲，先控南北山梁再夹击铁壁关！");
    }

    public void SetupInfiniteWorldDemo(int worldSeed = 303, int battleSeed = 42, bool spawnFortresses = true, bool fieldEncounters = false)
    {
        Reset(battleSeed);
        WorldGen = new WorldGen(worldSeed);
        MacroPlanner = spawnFortresses ? new MacroWorldPlanner(WorldGen) : null;
        Terrain.SetupInfiniteStream(WorldGen, MacroPlanner);
        IsInfiniteWorld = true;
        _encountersEnabled = fieldEncounters;
        _encounterSeed = battleSeed;
        AiEnabled = spawnFortresses || fieldEncounters;
        MoraleEnabled = true;
        MarkTerrainDirty();

        float faceAng = 0.0f;
        if (spawnFortresses && MacroPlanner != null)
        {
            var starterSpec = MacroPlanner.GetCellFortressSpec(new Vector2I(1, 0));
            if (starterSpec.HasFortress && starterSpec.Center.LengthSquared() > 1.0f)
                faceAng = starterSpec.Center.Angle();
            Fortresses.CreateSupplyCamp(Vector2.Zero, 0);
        }

        var fwd = Vector2.FromAngle(faceAng);
        var right = new Vector2(-fwd.Y, fwd.X);
        SpawnSquad(0, UnitDefs.Infantry, 35, fwd * 4.0f - right * 14.0f, faceAng, 7, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Infantry, 35, fwd * 7.0f, faceAng, 7, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Infantry, 35, fwd * 4.0f + right * 14.0f, faceAng, 7, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Archer, 25, -fwd * 9.0f - right * 9.0f, faceAng, 8, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Archer, 25, -fwd * 9.0f + right * 9.0f, faceAng, 8, 1.5f, 1.5f);
        SpawnSquad(0, UnitDefs.Cavalry, 15, -fwd * 14.0f + right * 18.0f, faceAng, 5, 2.2f, 2.2f);
        Generals.SpawnPlayerAvatarBodyguard(this, -fwd * 16.0f - right * 2.0f, faceAng, "主帅·镇北将军", 8);
        GrainLogistics.SpawnPlayerBaggageTrain(this, -fwd * 20.0f + right * 5.0f, faceAng, 360.0f);

        UpdateInfiniteStreaming(new[] { Vector2.Zero });
        AssignDefaultGenerals("镇北将军", "守城将领");
    }

    public void AssignDefaultGenerals(string blueName = "镇北将军", string redName = "敌军主帅")
    {
        bool hasBlue = false, hasRed = false;
        foreach (var g in Generals.Generals)
        {
            if (g.Alive && g.Faction == 0) hasBlue = true;
            if (g.Alive && g.Faction != 0) hasRed = true;
        }
        if (!hasBlue)
        {
            foreach (var sq in Squads)
                if (sq.Faction == 0 && sq.SoldierIds.Count > 0) { Generals.AttachGeneralToSquad(this, sq, blueName, isPlayerAvatar: true); break; }
        }
        if (!hasRed)
        {
            foreach (var sq in Squads)
                if (sq.Faction != 0 && sq.SoldierIds.Count > 0) { Generals.AttachGeneralToSquad(this, sq, redName); break; }
        }
    }

    public static Vector2I EncounterCellAt(Vector2 pos) => new(
        (int)MathF.Floor(pos.X / EncounterCellM),
        (int)MathF.Floor(pos.Y / EncounterCellM));

    public void UpdateEncounterCamera(Vector2 pos, bool deferRemote = false)
    {
        if (!_encountersEnabled) return;
        _deferCameraCells = deferRemote;
        var cell = EncounterCellAt(pos);
        bool retry = false;
        foreach (var key in PendingEncounterChunks)
            if (Terrain.Chunks.ContainsKey(key)) { retry = true; break; }
        if (cell != _encounterCameraCell || retry || (!deferRemote && PendingEncounterChunks.Count > 0))
        {
            _encounterCameraCell = cell;
            StreamFieldEncounters();
        }
    }

    private void StreamFieldEncounters()
    {
        var navRect = NavGrid.GetWindowRect();
        var armyCell = EncounterCellAt(navRect.GetCenter());
        var wanted = new HashSet<Vector2I>();
        ReadOnlySpan<Vector2I> centers = stackalloc Vector2I[] { armyCell, _encounterCameraCell };
        foreach (var c in centers)
            for (int y = -1; y <= 1; y++)
                for (int x = -1; x <= 1; x++)
                    wanted.Add(c + new Vector2I(x, y));

        var toArchive = new List<(Vector2I, List<Squad>)>();
        foreach (var (cell, squads) in _encounterSquads)
        {
            bool anyAlive = false;
            bool anyInNav = false;
            foreach (var sq in squads)
            {
                if (GetSquad(sq.Id) != null && GetSquadAliveCount(sq.Id) > 0)
                {
                    anyAlive = true;
                    if (navRect.HasPoint(sq.AnchorPos)) anyInNav = true;
                }
            }
            if (!anyAlive || (!wanted.Contains(cell) && !anyInNav))
            { toArchive.Add((cell, squads)); continue; }
            foreach (var sq in squads)
            {
                if (GetSquad(sq.Id) == null || GetSquadAliveCount(sq.Id) <= 0) continue;
                bool canMarch = NavGrid.IsPointInsideWindow(sq.AnchorPos, 10.0f);
                if (sq.SimActive != canMarch)
                {
                    sq.SimActive = canMarch;
                    sq.IdleSleep = !canMarch;
                    _spatialDirty = true;
                }
            }
        }
        foreach (var (cell, squads) in toArchive) ArchiveFieldEncounter(cell, squads);

        PendingEncounterChunks.Clear();
        var deferred = new List<Vector2I>();
        foreach (var cell in wanted)
        {
            if (_encounterSquads.ContainsKey(cell) || _encounterLoadedCells.Contains(cell)) continue;
            var delta = cell - armyCell;
            bool remote = _deferCameraCells && Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y)) > 1;
            if (!LoadFieldEncounter(cell, remote)) deferred.Add(cell);
        }
        foreach (var cell in deferred) wanted.Remove(cell);
        _encounterLoadedCells = wanted;
    }

    private bool LoadFieldEncounter(Vector2I cell, bool deferRemote)
    {
        if (_encounterCleared.GetValueOrDefault(cell, false)) return true;
        // Keep immediate player spawn area clear of enemy spawns
        if (cell.X >= -1 && cell.X <= 0 && cell.Y >= -1 && cell.Y <= 0) return true;

        _encounterRng.Seed = (ulong)GD.Hash(new Vector3I(_encounterSeed, cell.X, cell.Y));
        bool forcedStarterScout = (cell == new Vector2I(1, 0));
        bool forcedStarterArmy = (cell == new Vector2I(2, 0) || cell == new Vector2I(1, 1) || cell == new Vector2I(0, 1));
        if (!forcedStarterScout && !forcedStarterArmy && _encounterRng.Randf() >= EncounterChance) return true;

        // Assign ancient chaotic-era faction per sector:
        // Imperial (Red), Warlord (Purple, neutral to player), Bandit (Ochre, hostile raiders), Militia (Green, friendly-neutral)
        int encFaction;
        if (cell == new Vector2I(1, 0) || cell == new Vector2I(2, 0)) encFaction = FactionDefs.Imperial;
        else if (cell == new Vector2I(1, 1)) encFaction = FactionDefs.Bandit;
        else if (cell == new Vector2I(0, 1)) encFaction = FactionDefs.Warlord;
        else
        {
            float fRoll = _encounterRng.Randf();
            encFaction = fRoll < 0.38f ? FactionDefs.Imperial
                : (fRoll < 0.64f ? FactionDefs.Bandit
                : (fRoll < 0.86f ? FactionDefs.Warlord : FactionDefs.Militia));
        }

        // Choose army archetype (0=Combined-Arms Main Army, 1=Crossfire Ambush Group, 2=Heavy Cav Wing, 3=Scout Cav Band)
        int archetype;
        if (forcedStarterScout) archetype = 3;
        else if (cell == new Vector2I(2, 0)) archetype = 0;
        else if (cell == new Vector2I(1, 1)) archetype = 1;
        else if (cell == new Vector2I(0, 1)) archetype = 2;
        else
        {
            float roll = _encounterRng.Randf();
            archetype = roll < 0.36f ? 0 : (roll < 0.62f ? 1 : (roll < 0.82f ? 2 : 3));
        }

        // Build multi-squad formation template: (unitType, count, localOffsetM)
        var template = new List<(StringName Type, int Count, Vector2 Offset)>(4);
        switch (archetype)
        {
            case 0: // Combined-Arms Main Army (~95 soldiers + General)
                template.Add((UnitDefs.Infantry, 28, new Vector2(6.0f, -10.0f)));
                template.Add((UnitDefs.Infantry, 28, new Vector2(6.0f, 10.0f)));
                template.Add((UnitDefs.Archer, 24, new Vector2(-10.0f, 0.0f)));
                template.Add((UnitDefs.Cavalry, 15, new Vector2(-4.0f, 20.0f)));
                break;
            case 1: // Crossfire Ambush Battlegroup (~76 soldiers)
                template.Add((UnitDefs.Infantry, 26, new Vector2(6.0f, 0.0f)));
                template.Add((UnitDefs.Archer, 18, new Vector2(-8.0f, -13.0f)));
                template.Add((UnitDefs.Archer, 18, new Vector2(-8.0f, 13.0f)));
                template.Add((UnitDefs.Cavalry, 14, new Vector2(-14.0f, -20.0f)));
                break;
            case 2: // Heavy Cavalry Strike Wing (~56 soldiers)
                template.Add((UnitDefs.Cavalry, 16, new Vector2(4.0f, -13.0f)));
                template.Add((UnitDefs.Cavalry, 16, new Vector2(4.0f, 13.0f)));
                template.Add((UnitDefs.Infantry, 24, new Vector2(-8.0f, 0.0f)));
                break;
            default: // Fast Scout Cavalry Band (11 riders -> flees & alerts nearby main armies!)
                template.Add((UnitDefs.Cavalry, 11, Vector2.Zero));
                break;
        }

        float facing = (Vector2.Zero - new Vector2((cell.X + 0.5f) * EncounterCellM, (cell.Y + 0.5f) * EncounterCellM)).Angle();
        var area = new Rect2(new Vector2(cell.X * EncounterCellM, cell.Y * EncounterCellM), Vector2.One * EncounterCellM).Grow(-12.0f);
        var probeStats = UnitDefs.GetDef(template[0].Type);
        var probeSlots = SquadSystem.GenerateGridSlots(template[0].Count, 6, probeStats.slot_spacing, probeStats.slot_spacing);

        for (int attempt = 0; attempt < 12; attempt++)
        {
            var anchor = area.Position + new Vector2(_encounterRng.Randf(), _encounterRng.Randf()) * area.Size;
            if (anchor.LengthSquared() < 68.0f * 68.0f) continue;

            if (deferRemote)
            {
                bool missing = false;
                foreach (var entry in template)
                {
                    var sp = anchor + entry.Offset.Rotated(facing);
                    var coord = TerrainField.WorldToChunkCoord(sp);
                    if (!Terrain.Chunks.ContainsKey(coord)) { PendingEncounterChunks.Add(coord); missing = true; }
                }
                if (missing) return false;
            }

            if (!IsTestFormationClear(encFaction, anchor, facing, probeStats.radius + 1.15f, probeSlots, area.Grow(6.0f))) continue;

            var spawned = new List<Squad>(template.Count);
            foreach (var entry in template)
            {
                var st = UnitDefs.GetDef(entry.Type);
                var subPos = anchor + entry.Offset.Rotated(facing);
                if (!IsPointTraversable(subPos, encFaction) || Terrain.IsShallowWater(subPos))
                {
                    // Fallback closer to anchor if flank offset hit cliff/water
                    subPos = anchor.Lerp(subPos, 0.35f);
                    if (!IsPointTraversable(subPos, encFaction)) subPos = anchor;
                }
                int cols = entry.Type == UnitDefs.Cavalry ? 5 : 6;
                var sq = SpawnSquad(encFaction, entry.Type, entry.Count, subPos, facing, cols, st.slot_spacing, st.slot_spacing);
                sq.SimActive = NavGrid.IsPointInsideWindow(subPos, 10.0f);
                sq.IdleSleep = !sq.SimActive;
                sq.Patrol = archetype == 3; // Scout bands patrol; main armies hold/react tactically
                spawned.Add(sq);
            }

            // Attach a faction general to main armies & strike wings!
            if ((archetype == 0 || archetype == 2) && spawned.Count > 0)
                Generals.AttachGeneralToSquad(this, spawned[0], FactionDefs.GetGeneralTitleCn(encFaction));

            _encounterSquads[cell] = spawned;
            return true;
        }
        return true;
    }

    private void ArchiveFieldEncounter(Vector2I cell, List<Squad> squads)
    {
        bool anyAlive = false;
        foreach (var squad in squads)
        {
            foreach (int sid in squad.SoldierIds)
            {
                if (Kernel.AliveArr[sid] != 0) anyAlive = true;
                Kernel.WorldSquadIdArr[sid] = -1;
                Kernel.EngagedIdArr[sid] = -1;
            }
            RetireRoster(squad.SoldierIds);
            if (GetSquad(squad.Id) != null) RemoveSquad(squad);
        }
        if (!anyAlive) _encounterCleared[cell] = true;
        _encounterSquads.Remove(cell);
        _spatialDirty = true;
    }

    private bool IsTestFormationClear(int faction, Vector2 candidate, float facing, float clearance, List<Vector2> slots, Rect2 bounds)
    {
        float reach = 0f;
        foreach (var off in slots) reach = MathF.Max(reach, off.Length());
        reach += clearance;
        var neighbors = new List<Vector2>();
        int n = Kernel.SoldierSlots;
        float reachSq = reach * reach;
        for (int i = 0; i < n; i++)
        {
            if (Kernel.AliveArr[i] == 0) continue;
            var p = new Vector2(Kernel.PosXArr[i], Kernel.PosYArr[i]);
            if (p.DistanceSquaredTo(candidate) <= reachSq) neighbors.Add(p);
        }
        float clearSq = clearance * clearance;
        foreach (var off in slots)
        {
            var p = candidate + off.Rotated(facing);
            if (!bounds.HasPoint(p) || !IsPointTraversable(p, faction)
                || Terrain.GetWaterDepth(p) > TerrainField.ShallowWaterMin
                || Fortresses.IsOnWallTop(p) || Fortresses.IsOnRamp(p, 0.35f))
                return false;
            foreach (var other in neighbors)
                if (p.DistanceSquaredTo(other) < clearSq) return false;
        }
        return true;
    }

    public void SetupSandboxMode(int presetId = 0, int battleSeed = 42)
    {
        Reset(battleSeed);
        IsSandboxMode = true;
        SandboxPresetId = Math.Clamp(presetId, 0, 3);
        switch (SandboxPresetId)
        {
            case 0:
                SandboxPresetName = "综合刁钻寻路场";
                SetTerrain(TerrainGenerator.GenerateSandboxGauntletMap());
                Fortresses.CreateRectangularFortress(new Vector2(42.0f, 0.0f), 38.0f, 34.0f, 3.0f, 1, new StringName("west"));
                Fortresses.DeployLadderNearPoint(this, new Vector2(20.0f, -10.0f), 1);
                MarkStructureDirty(); EnsureNavGridReady(); AiEnabled = false;
                SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-64.0f, -22.0f), 0.0f, 10, 1.4f, 1.4f);
                SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-64.0f, -7.0f), 0.0f, 10, 1.4f, 1.4f);
                SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-64.0f, 8.0f), 0.0f, 10, 1.4f, 1.4f);
                SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-64.0f, 23.0f), 0.0f, 10, 1.4f, 1.4f);
                SpawnSquad(0, UnitDefs.Archer, 40, new Vector2(-73.0f, 0.0f), 0.0f, 8, 1.4f, 1.4f);
                SpawnSquad(1, UnitDefs.Archer, 25, new Vector2(23.0f, -9.0f), MathF.PI, 9, 1.05f, 1.15f);
                SpawnSquad(1, UnitDefs.Archer, 25, new Vector2(23.0f, 9.0f), MathF.PI, 9, 1.05f, 1.15f);
                SpawnSquad(1, UnitDefs.Infantry, 35, new Vector2(36.0f, 0.0f), MathF.PI, 7, 1.4f, 1.4f);
                SpawnSquad(1, UnitDefs.Infantry, 35, new Vector2(48.0f, 0.0f), MathF.PI, 7, 1.4f, 1.4f);
                break;
            case 1:
                SandboxPresetName = "千人窄口悬崖迷宫";
                SetTerrain(TerrainGenerator.GenerateSandboxChokepointMazeMap());
                EnsureNavGridReady(); AiEnabled = false;
                for (int row = 0; row < 5; row++)
                {
                    float sy = -34.0f + row * 17.0f;
                    SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-46.0f, sy), 0.0f, 10, 1.35f, 1.35f);
                    SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-62.0f, sy), 0.0f, 10, 1.35f, 1.35f);
                }
                SpawnSquad(1, UnitDefs.Infantry, 50, new Vector2(64.0f, -14.0f), MathF.PI, 10, 1.4f, 1.4f);
                SpawnSquad(1, UnitDefs.Infantry, 50, new Vector2(64.0f, 14.0f), MathF.PI, 10, 1.4f, 1.4f);
                break;
            case 2:
                SandboxPresetName = "双城大规模攻防";
                SetTerrain(TerrainGenerator.GenerateSandboxTwinFortMap());
                Fortresses.CreateRectangularFortress(new Vector2(-38.0f, 0.0f), 32.0f, 30.0f, 2.5f, 0, new StringName("east"));
                var eastF = Fortresses.CreateRectangularFortress(new Vector2(38.0f, 0.0f), 34.0f, 32.0f, 2.5f, 1, new StringName("west"));
                Fortresses.DeployLadderNearPoint(this, new Vector2(18.0f, -9.0f), 1);
                foreach (int segId in eastF.WallSegmentIds)
                {
                    var seg = Fortresses.WallSegments[segId];
                    if (seg.Kind == FortressSystem.KindWall && seg.Center.Y > 12.0f) { seg.IsBreached = true; seg.Hp = 0f; break; }
                }
                MarkStructureDirty(); EnsureNavGridReady(); AiEnabled = true;
                SpawnSquad(0, UnitDefs.Infantry, 60, new Vector2(-12.0f, -14.0f), 0.0f, 10, 1.35f, 1.35f);
                SpawnSquad(0, UnitDefs.Infantry, 60, new Vector2(-12.0f, 0.0f), 0.0f, 10, 1.35f, 1.35f);
                SpawnSquad(0, UnitDefs.Infantry, 60, new Vector2(-12.0f, 14.0f), 0.0f, 10, 1.35f, 1.35f);
                SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-34.0f, 0.0f), 0.0f, 10, 1.4f, 1.4f);
                SpawnSquad(0, UnitDefs.Archer, 45, new Vector2(-22.0f, -9.0f), 0.0f, 9, 1.15f, 1.15f);
                SpawnSquad(0, UnitDefs.Archer, 45, new Vector2(-22.0f, 9.0f), 0.0f, 9, 1.15f, 1.15f);
                SpawnSquad(1, UnitDefs.Archer, 35, new Vector2(21.0f, -9.0f), MathF.PI, 9, 1.05f, 1.15f);
                SpawnSquad(1, UnitDefs.Archer, 35, new Vector2(21.0f, 9.0f), MathF.PI, 9, 1.05f, 1.15f);
                SpawnSquad(1, UnitDefs.Infantry, 60, new Vector2(30.0f, 0.0f), MathF.PI, 10, 1.35f, 1.35f);
                SpawnSquad(1, UnitDefs.Infantry, 60, new Vector2(44.0f, 0.0f), MathF.PI, 10, 1.35f, 1.35f);
                SpawnSquad(1, UnitDefs.Infantry, 50, new Vector2(12.0f, 14.0f), MathF.PI, 10, 1.35f, 1.35f);
                break;
            default:
                SandboxPresetName = "千人平地大混战";
                AiEnabled = true; EnsureNavGridReady();
                for (int row = 0; row < 4; row++)
                {
                    float sy = -30.0f + row * 20.0f;
                    SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-24.0f, sy), 0.0f, 10, 1.4f, 1.4f);
                    SpawnSquad(0, UnitDefs.Infantry, 50, new Vector2(-38.0f, sy), 0.0f, 10, 1.4f, 1.4f);
                    SpawnSquad(1, UnitDefs.Infantry, 50, new Vector2(24.0f, sy), MathF.PI, 10, 1.4f, 1.4f);
                    SpawnSquad(1, UnitDefs.Infantry, 50, new Vector2(38.0f, sy), MathF.PI, 10, 1.4f, 1.4f);
                }
                SpawnSquad(0, UnitDefs.Archer, 50, new Vector2(-54.0f, -16.0f), 0.0f, 10, 1.4f, 1.4f);
                SpawnSquad(0, UnitDefs.Archer, 50, new Vector2(-54.0f, 16.0f), 0.0f, 10, 1.4f, 1.4f);
                SpawnSquad(1, UnitDefs.Archer, 50, new Vector2(54.0f, -16.0f), MathF.PI, 10, 1.4f, 1.4f);
                SpawnSquad(1, UnitDefs.Archer, 50, new Vector2(54.0f, 16.0f), MathF.PI, 10, 1.4f, 1.4f);
                break;
        }
        Logistics.AddCoin(0, 99999.0f);
        AssignDefaultGenerals();
    }

    public Squad SandboxSpawnSquadNear(int faction, StringName unitType, int count, Vector2 nearPos)
    {
        var spawnPos = nearPos;
        if (!IsPointTraversable(spawnPos))
        {
            int snapped = NavGrid.SnapToPassable(spawnPos, 14);
            spawnPos = snapped != -1 ? NavGrid.IndexToWorld(snapped) : (faction == 0 ? new Vector2(-50f, 0f) : new Vector2(50f, 0f));
        }
        int cols = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(count * 1.6f)), 6, 16);
        var sq = SpawnSquad(faction, unitType, count, spawnPos, faction == 0 ? 0.0f : MathF.PI, cols, 1.35f, 1.35f);
        sq.IdleSleep = false; sq.SettleChecks = 0;
        return sq;
    }

    public int SandboxDeployLadderNear(Vector2 nearPos)
    {
        if (Fortresses.IsEmpty()) return -1;
        int lid = Fortresses.DeployLadderNearPoint(this, nearPos, -1);
        if (lid >= 0) EnsureNavGridReady();
        return lid;
    }

    public bool SandboxToggleGatesBreach()
    {
        if (Fortresses.IsEmpty()) return false;
        bool anyIntact = false;
        foreach (var seg in Fortresses.WallSegments)
            if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached) { anyIntact = true; break; }
        bool changed = false;
        foreach (var seg in Fortresses.WallSegments)
        {
            if (seg.Kind == FortressSystem.KindGate)
            { seg.IsBreached = anyIntact; seg.Hp = anyIntact ? 0.0f : seg.MaxHp; changed = true; }
        }
        if (changed) { MarkStructureDirty(); EnsureNavGridReady(); }
        return anyIntact;
    }

    public void SandboxHealAll()
    {
        int n = Kernel.SoldierSlots;
        for (int i = 0; i < n; i++)
        {
            if (Kernel.AliveArr[i] != 0)
            {
                Kernel.HpArr[i] = Kernel.GetSoldierMaxHp(i);
                Kernel.StaminaArr[i] = 100.0f;
            }
        }
    }

    public void SandboxClearFaction(int targetFaction = 1)
    {
        int n = Kernel.SoldierSlots;
        for (int i = 0; i < n; i++)
        {
            if (Kernel.AliveArr[i] != 0 && (targetFaction == -1 || Kernel.FactionArr[i] == targetFaction))
                Kernel.KillSoldier(Kernel.HandlesArr[i]);
        }
        RefreshPopulation();
        _deathDirty = true;
        _spatialDirty = true;
    }

    public int UpdateInfiniteStreaming(IReadOnlyList<Vector2> focusPoints = null)
    {
        if (!IsInfiniteWorld) return 0;
        var blueAnchors = LivingBlueAnchors();
        var combined = new List<Vector2>();
        if (focusPoints != null) combined.AddRange(focusPoints);
        combined.AddRange(blueAnchors);
        if (combined.Count == 0) combined.Add(Vector2.Zero);

        int newlyActivated = ActivateFortresses(combined, InfiniteActivationRadiusM, blueAnchors);
        if (MacroPlanner != null) UpdateSquadDormancy();

        var navFocus = blueAnchors.Count > 0 ? ComputeBlueFocusCenter() : combined[0];
        bool dirty = NavGrid.BuiltTerrainVersion != TerrainVersion || NavGrid.BuiltStructureVersion != StructureVersion;
        bool rebuilt = EnsureStreamNavCovers(navFocus, dirty);
        if (_encountersEnabled) StreamFieldEncounters();
        Villages.EnsureVillagesAround(this, navFocus);

        foreach (var sq in Squads)
        {
            if (!sq.HasLongGoal || GetSquadAliveCount(sq.Id) <= 0) continue;
            if (sq.AnchorPos.DistanceSquaredTo(sq.LongGoalPos) <= 16.0f) { sq.HasLongGoal = false; continue; }
            bool nearLegEnd = sq.PathIndex >= sq.PathWaypoints.Length
                || sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) <= 22.0f * 22.0f
                || !NavGrid.IsPointInsideWindow(sq.AnchorPos, 26.0f);
            if (rebuilt || nearLegEnd)
                IssueSquadMoveOrder(sq.Id, sq.LongGoalPos, sq.FinalFacing, sq.ForceMarch, false, sq.RallyMarch, true, sq.ForceFormation, false, sq.Sprint);
        }
        return newlyActivated;
    }

    public void StreamCameraFortresses(Vector2 center, float radius, bool deferRemote = false)
    {
        if (!IsInfiniteWorld || MacroPlanner == null) return;
        ActivateFortresses(new[] { center }, radius, LivingBlueAnchors(), deferRemote);
    }

    private List<Vector2> LivingBlueAnchors()
    {
        var anchors = new List<Vector2>();
        foreach (var sq in Squads)
            if (sq.Faction == 0 && GetSquadAliveCount(sq.Id) > 0) anchors.Add(sq.AnchorPos);
        return anchors;
    }

    private int ActivateFortresses(IReadOnlyList<Vector2> focusPoints, float radius, List<Vector2> blueAnchors, bool deferRemote = false)
    {
        if (MacroPlanner == null) return 0;
        int newlyActivated = 0;
        bool affectsNav = false;
        var navRect = NavGrid.IsStreamingWindow ? NavGrid.GetWindowRect() : new Rect2();
        float radiusSq = radius * radius;
        foreach (var focus in focusPoints)
        {
            foreach (var spec in MacroPlanner.GetFortressSpecsTouching(new Rect2(focus, Vector2.Zero), radius, deferRemote))
            {
                if (ActivatedMacroCells.ContainsKey(spec.MacroCell) || focus.DistanceSquaredTo(spec.Center) > radiusSq) continue;
                var fort = spec.Layout != null
                    ? Fortresses.CreateGeneratedFortress(spec)
                    : Fortresses.CreateRectangularFortress(spec.Center, spec.Width, spec.Height, spec.BaseElevation, 1,
                        spec.GateSide, spec.WallHalfThickness, spec.GateHp, spec.Tier, spec.Archetype, spec.ArchetypeCn, spec.MacroCell);
                ActivatedMacroCells[spec.MacroCell] = fort.Id;
                bool nearBlue = false;
                foreach (var anchor in blueAnchors)
                    if (anchor.DistanceSquaredTo(spec.Center) <= GarrisonLoadRadiusM * GarrisonLoadRadiusM) { nearBlue = true; break; }
                int cavCount = spec.GarrisonCav > 0 ? spec.GarrisonCav : (spec.Tier >= 2 ? 16 : 8);
                if (nearBlue) SpawnFortressGarrison(fort, spec.GarrisonInf, spec.GarrisonArc, cavCount);
                else
                {
                    fort.GarrisonVirtualized = true;
                    fort.VirtualGarrison = new Dictionary<string, object>
                    {
                        ["infantry"] = spec.GarrisonInf,
                        ["archer"] = spec.GarrisonArc,
                        ["cavalry"] = cavCount,
                    };
                }
                newlyActivated++;
                affectsNav = affectsNav || !NavGrid.IsStreamingWindow || navRect.Intersects(fort.Bounds);
            }
        }
        if (newlyActivated > 0)
        {
            MarkStructureDirty();
            if (!affectsNav && NavGrid.BuiltStructureVersion == StructureVersion - 1)
                NavGrid.BuiltStructureVersion = StructureVersion;
        }
        return newlyActivated;
    }

    private void SpawnFortressGarrison(FortressSystem.Fortress fort, int totalInf, int totalArc, int totalCav)
    {
        var c = fort.Center;
        float hw = fort.WidthM * 0.5f, hh = fort.HeightM * 0.5f;
        int halfArc = Math.Max(8, totalArc / 2), remArc = Math.Max(8, totalArc - halfArc);
        int halfInf = Math.Max(16, totalInf / 2), remInf = Math.Max(16, totalInf - halfInf);
        var outDir = Vector2.Left;
        var wallPosA = c + new Vector2(-hw, -hh * 0.52f);
        var wallPosB = c + new Vector2(-hw, hh * 0.52f);
        var gateGuardPos = c + new Vector2(-hw + 8.5f, 0.0f);
        float faceOut = MathF.PI;
        var exteriorCav = Vector2.Inf;

        string gs = fort.GateSide.ToString();
        if (gs == "east") { outDir = Vector2.Right; faceOut = 0.0f; wallPosA = c + new Vector2(hw, -hh * 0.52f); wallPosB = c + new Vector2(hw, hh * 0.52f); gateGuardPos = c + new Vector2(hw - 8.5f, 0.0f); }
        else if (gs == "north") { outDir = Vector2.Up; faceOut = -MathF.PI * 0.5f; wallPosA = c + new Vector2(-hw * 0.52f, -hh); wallPosB = c + new Vector2(hw * 0.52f, -hh); gateGuardPos = c + new Vector2(0.0f, -hh + 8.5f); }
        else if (gs == "south") { outDir = Vector2.Down; faceOut = MathF.PI * 0.5f; wallPosA = c + new Vector2(-hw * 0.52f, hh); wallPosB = c + new Vector2(hw * 0.52f, hh); gateGuardPos = c + new Vector2(0.0f, hh - 8.5f); }

        if (fort.Layout != null)
        {
            var gate = fort.Layout.Gates[0];
            var edge = fort.Layout.WallSegments[gate.SegmentIndex];
            outDir = gate.OutNormal; faceOut = outDir.Angle();
            gateGuardPos = gate.InnerPoint;
            wallPosA = edge.A.Lerp(gate.Pos, 0.25f);
            wallPosB = edge.B.Lerp(gate.Pos, 0.25f);
            exteriorCav = gate.OuterPoint;
        }

        fort.GarrisonSquadIds.Clear();
        if (totalArc > 0)
        {
            if (totalArc >= 16)
            {
                fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Archer, halfArc, wallPosA, faceOut, Math.Min(8, halfArc), 1.0f, 1.05f).Id);
                fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Archer, remArc, wallPosB, faceOut, Math.Min(8, remArc), 1.0f, 1.05f).Id);
            }
            else fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Archer, totalArc, wallPosA, faceOut, Math.Min(8, totalArc), 1.0f, 1.05f).Id);
        }
        if (totalInf > 0)
        {
            Squad leadInf;
            if (totalInf >= 20)
            {
                leadInf = SpawnSquad(1, UnitDefs.Infantry, halfInf, gateGuardPos, faceOut, 8, 1.35f, 1.35f);
                fort.GarrisonSquadIds.Add(leadInf.Id);
                fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Infantry, remInf, fort.KeepPos - outDir * 2.0f, faceOut, 8, 1.4f, 1.4f).Id);
            }
            else
            {
                leadInf = SpawnSquad(1, UnitDefs.Infantry, totalInf, fort.KeepPos - outDir * 2.0f, faceOut, 8, 1.4f, 1.4f);
                fort.GarrisonSquadIds.Add(leadInf.Id);
            }
            if (leadInf != null)
                Generals.AttachGeneralToSquad(this, leadInf, $"{fort.ArchetypeCn}守将");
        }
        if (totalCav > 0)
        {
            // Keep garrison cavalry inside courtyard near gate so they can sally OR ride out as distress couriers!
            var cavPos = fort.Layout != null ? gateGuardPos + (fort.KeepPos - gateGuardPos) * 0.45f : fort.KeepPos;
            if (!IsPointTraversable(cavPos, 1)) cavPos = exteriorCav != Vector2.Inf ? exteriorCav : c + outDir * (MathF.Max(hw, hh) + 14.0f);
            if (IsPointTraversable(cavPos, 1))
                fort.GarrisonSquadIds.Add(SpawnSquad(1, UnitDefs.Cavalry, totalCav, cavPos, faceOut, 5, 2.2f, 2.2f).Id);
        }
        fort.GarrisonVirtualized = false;
    }

    private void UpdateSquadDormancy()
    {
        var blueAnchors = new List<Vector2>();
        foreach (var sq in Squads)
        {
            if (sq.Faction == 0)
            {
                sq.SimActive = true;
                if (GetSquadAliveCount(sq.Id) > 0) blueAnchors.Add(sq.AnchorPos);
            }
        }
        if (blueAnchors.Count == 0) return;

        float loadSq = GarrisonLoadRadiusM * GarrisonLoadRadiusM;
        float unloadSq = GarrisonUnloadRadiusM * GarrisonUnloadRadiusM;
        int arcTypeId = UnitDefs.GetTypeId(UnitDefs.Archer);
        int cavTypeId = UnitDefs.GetTypeId(UnitDefs.Cavalry);

        foreach (var f in Fortresses.Fortresses)
        {
            if (f.IsCamp || f.OwnerFaction == 0 || f.Captured) continue;
            float minFSq = float.PositiveInfinity;
            foreach (var bp in blueAnchors) minFSq = MathF.Min(minFSq, f.Center.DistanceSquaredTo(bp));

            if (!f.GarrisonVirtualized && minFSq > unloadSq && f.GarrisonSquadIds.Count > 0)
            {
                int vInf = 0, vArc = 0, vCav = 0;
                foreach (int gSqId in f.GarrisonSquadIds)
                {
                    var gsq = GetSquad(gSqId);
                    if (gsq == null) continue;
                    foreach (int sid in gsq.SoldierIds)
                    {
                        if (Kernel.AliveArr[sid] == 0) continue;
                        int tid = Kernel.UnitTypeIdArr[sid];
                        if (tid == arcTypeId) vArc++;
                        else if (tid == cavTypeId) vCav++;
                        else vInf++;
                        Kernel.WorldSquadIdArr[sid] = -1;
                        Kernel.EngagedIdArr[sid] = -1;
                    }
                    RetireRoster(gsq.SoldierIds);
                    gsq.SoldierIds.Clear();
                    RemoveSquad(gsq);
                }
                f.GarrisonSquadIds.Clear();
                f.GarrisonVirtualized = true;
                f.VirtualGarrison = new Dictionary<string, object> { ["infantry"] = vInf, ["archer"] = vArc, ["cavalry"] = vCav };
                _spatialDirty = true;
            }
            else if (f.GarrisonVirtualized && minFSq <= loadSq)
            {
                int vInf = f.VirtualGarrison != null && f.VirtualGarrison.TryGetValue("infantry", out var vi) ? (int)vi : 0;
                int vArc = f.VirtualGarrison != null && f.VirtualGarrison.TryGetValue("archer", out var va) ? (int)va : 0;
                int vCav = f.VirtualGarrison != null && f.VirtualGarrison.TryGetValue("cavalry", out var vc) ? (int)vc : 0;
                if (vInf + vArc + vCav > 0) SpawnFortressGarrison(f, vInf, vArc, vCav);
                else f.GarrisonVirtualized = false;
                _spatialDirty = true;
            }
        }

        float wakeSq = SimWakeRadiusM * SimWakeRadiusM;
        float sleepSq = SimSleepRadiusM * SimSleepRadiusM;
        bool anyWoke = false;
        foreach (var sq in Squads)
        {
            if (sq.Faction == 0) continue;
            float minDSq = float.PositiveInfinity;
            foreach (var bp in blueAnchors) minDSq = MathF.Min(minDSq, sq.AnchorPos.DistanceSquaredTo(bp));
            if (sq.SimActive && minDSq > sleepSq) sq.SimActive = false;
            else if (!sq.SimActive && minDSq <= wakeSq) { sq.SimActive = true; anyWoke = true; }
        }
        if (anyWoke) _spatialDirty = true;
    }

    public NearestFortressInfo GetNearestEnemyFortressInfo(Vector2 refPos)
    {
        if (!FogOfWarEnabled && _nearestFortCacheVer == StructureVersion && _nearestFortCachePos.DistanceSquaredTo(refPos) <= 64.0f)
            return _nearestFortCacheRes;

        bool bestFound = false, bestDiscovered = false;
        float bestDistSq = float.PositiveInfinity;
        var bestPos = Vector2.Zero;
        int bestTier = 1;
        string bestName = string.Empty;
        var capturedCells = new HashSet<Vector2I>();

        foreach (var f in Fortresses.Fortresses)
        {
            if (f.OwnerFaction == 0 || f.Captured) { capturedCells.Add(f.MacroCell); continue; }
            if (FogOfWarEnabled && !f.Discovered) continue;
            float dSq = refPos.DistanceSquaredTo(f.Center);
            if (dSq < bestDistSq)
            { bestDistSq = dSq; bestPos = f.Center; bestTier = f.Tier; bestName = f.ArchetypeCn; bestFound = true; bestDiscovered = true; }
        }
        if (!bestFound && !FogOfWarEnabled)
        {
            foreach (var f in Fortresses.Fortresses)
            {
                if (f.OwnerFaction == 0 || f.Captured) continue;
                float dSq = refPos.DistanceSquaredTo(f.Center);
                if (dSq < bestDistSq)
                { bestDistSq = dSq; bestPos = f.Center; bestTier = f.Tier; bestName = f.ArchetypeCn; bestFound = true; bestDiscovered = !FogOfWarEnabled || f.Discovered; }
            }
            if (IsInfiniteWorld && MacroPlanner != null)
            {
                foreach (var spec in MacroPlanner.GetNearbyFortressSpecs(refPos, 2, true))
                {
                    if (capturedCells.Contains(spec.MacroCell)) continue;
                    float dSq = refPos.DistanceSquaredTo(spec.Center);
                    if (dSq < bestDistSq)
                    { bestDistSq = dSq; bestPos = spec.Center; bestTier = spec.Tier; bestName = spec.ArchetypeCn; bestFound = true; bestDiscovered = !FogOfWarEnabled; }
                }
            }
        }
        _nearestFortCachePos = refPos;
        _nearestFortCacheVer = FogOfWarEnabled ? -1 : StructureVersion;
        _nearestFortCacheRes = bestFound
            ? new NearestFortressInfo(true, bestDiscovered, bestPos, MathF.Sqrt(bestDistSq), bestTier, bestName)
            : new NearestFortressInfo(false, false, Vector2.Zero, 0f, 1, string.Empty);
        return _nearestFortCacheRes;
    }

    public sealed class RecruitSearchState
    {
        public Vector2 Camera;
        public StringName UnitType;
        public bool HasOrigin;
        public Vector2 Origin;
        public Rect2 Window;
        public int Cursor;
        public bool Pending;
    }

    public Squad SpawnTestReinforcements(Vector2 cameraPos, StringName unitType, RecruitSearchState search = null, ulong budgetUsec = 0)
    {
        search ??= new RecruitSearchState { Camera = cameraPos, UnitType = unitType };
        search.Pending = false;
        if (!EnsureUnitType(unitType)) return null;
        var bounds = NavGrid.GetWindowRect();
        const int count = 24;
        var near = bounds.GetCenter();
        if (!search.HasOrigin || search.Window != bounds)
        {
            float nearestSq = float.PositiveInfinity;
            foreach (var sq in Squads)
            {
                if (sq.Faction != 0 || !bounds.HasPoint(sq.AnchorPos)) continue;
                float dSq = cameraPos.DistanceSquaredTo(sq.AnchorPos);
                if (dSq < nearestSq && GetSquadAliveCount(sq.Id) > 0)
                {
                    nearestSq = dSq;
                    near = sq.AnchorPos;
                }
            }
            search.Origin = near;
            search.Window = bounds;
            search.HasOrigin = true;
            search.Cursor = 0;
        }
        near = search.Origin;
        float facing = (cameraPos - near).Angle();
        var pos = FindTestFormationSite(unitType, count, near, facing + MathF.PI, search, budgetUsec);
        if (!pos.IsFinite()) return null;
        var recruited = SpawnSquad(0, unitType, count, pos, facing, 6);
        recruited.IdleSleep = true;
        return recruited;
    }

    private Vector2 FindTestFormationSite(StringName unitType, int count, Vector2 near, float angle, RecruitSearchState search, ulong budgetUsec)
    {
        ulong deadline = Time.GetTicksUsec() + budgetUsec;
        var stats = UnitDefs.GetDef(unitType);
        var slots = SquadSystem.GenerateGridSlots(count, 6, stats.slot_spacing, stats.slot_spacing);
        float facing = angle + MathF.PI;
        float clearance = stats.radius + 1.15f;
        var bounds = NavGrid.GetWindowRect().Grow(-1.0f);
        var rotated = new Vector2[slots.Count];
        for (int s = 0; s < slots.Count; s++) rotated[s] = slots[s].Rotated(facing);

        Kernel.BeginRecruitProbe(near, rotated, clearance, Array.Empty<int>(), Array.Empty<Vector2>());
        int first = search.Cursor;
        for (int index = first; index < 48; index++)
        {
            if (budgetUsec > 0 && index > first && Time.GetTicksUsec() >= deadline)
            {
                search.Cursor = index;
                search.Pending = true;
                return Vector2.Inf;
            }
            float radius = 9.0f + 15.0f * MathF.Floor(index / 16.0f);
            int i = index % 16;
            int turn = (i + 1) / 2;
            float sweep = turn * (MathF.PI / 8.0f) * ((i & 1) == 0 ? -1.0f : 1.0f);
            var candidate = near + Vector2.FromAngle(angle + sweep) * radius;
            if (!bounds.HasPoint(candidate) || !NavGrid.AreSameRegion(near, candidate)) continue;
            if (Kernel.RecruitSiteFree(candidate, bounds) && RecruitGroundClear(candidate, rotated))
                return candidate;
        }
        return Vector2.Inf;
    }

    private bool RecruitGroundClear(Vector2 site, Vector2[] offsets)
    {
        foreach (var off in offsets)
        {
            var p = site + off;
            if (!IsPointTraversable(p) || Terrain.GetWaterDepth(p) > TerrainField.ShallowWaterMin
                || Fortresses.IsOnWallTop(p) || Fortresses.IsOnRamp(p, 0.35f))
                return false;
        }
        return true;
    }
}
