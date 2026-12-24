using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

public enum SoldierState
{
    Idle = 0,
    Moving = 1,
    Engaged = 2,
    Dead = 3,
}

public enum OrderKind
{
    Hold = 0,
    Move = 1,
    ForceMove = 2,
    AttackTarget = 3,
    Patrol = 4,
    Guard = 5,
    Rest = 6,
    Sleep = 7,
}

public enum SquadTacticalRole : byte
{
    Standard = 0,
    Skirmish = 1,   // Auto-kite ranged troops when enemies approach
    Provost = 2,    // 督战队: auto-chases & intercepts nearby fleeing deserters
    NightRaid = 3,  // AI nocturnal stealth raiders (removed from player tasks)
    Scout = 4,      // 探索探图: auto-explores fog of war while actively evading hostile enemies
}

public enum ArmyFormationPreset : byte
{
    Line = 0,       // 横阵 (步枪前排 + 弓后排 + 骑两翼)
    CraneWing = 1,  // 鹤翼阵 (中路凹阵 + 两翼前探交叉火力)
    Wedge = 2,      // 锋矢阵 (重步/骑居中突击 + 两翼掩护)
    CircleCamp = 3, // 圆阵 (360° 步枪外圈防骑/防夜袭 + 弓与将居中)
}

public enum CourierKind : byte
{
    None = 0,
    EnemyDistress = 1,  // 敌城求援骑兵信使（拦杀可断绝援军）
    FriendlyReport = 2, // 我军无主帅分队派出的实体传令兵（跑回主帅身边才送达急报）
}

public enum DetachedStance : byte
{
    HoldToDeath = 0,          // 死守待援：遇敌就地结阵迎击并派传令兵
    RetreatIfOutnumbered = 1, // 遇强则撤：敌众我寡(>=1.4x)时派传令兵并向主帅方向撤退
    SilentAmbush = 2,         // 静默伏击：保持隐蔽不主动前扑，待敌贴脸(<=11m)或开火后暴起伏击
}

public sealed class Squad
{
    public int Id;
    public int SimIndex = -1;
    public int Faction;
    public int GeneralId = -1;
    public StringName UnitType = UnitDefs.Infantry;

    public Vector2 AnchorPos = Vector2.Zero;
    public float AnchorFacing;
    public Vector2 TargetPos = Vector2.Zero;
    public float TargetFacing;
    public float FinalFacing;

    public Vector2[] PathWaypoints = Array.Empty<Vector2>();
    public int PathIndex;
    public Vector2 PathStartPos = Vector2.Inf;
    public Vector2[] AnchorDetour = Array.Empty<Vector2>();
    public int AnchorDetourIndex;
    public float AnchorBlockedTime;
    public float AnchorRepathDelay;
    public int FinalQueuedLegIndex = -1;

    public readonly SquadOrders Orders = new();
    public Vector2[] AnchorTrail = Array.Empty<Vector2>();
    public List<Vector2> FormationSlots = new();
    public List<int> SoldierIds = new();

    public int Cols = 10;
    public float Spacing = 1.6f;
    public int DensityPreset = 1;
    public bool ForceMarch;
    public bool Sprint;
    public bool KeepFormationMarch;
    public bool SettledReordered;
    public int SiegeTargetWallId = -1;

    public float GuideIssuedAt = float.NegativeInfinity;
    public float VisualOrderAt = -1000.0f;
    public Vector2 VisualOrderDir = Vector2.Right;
    public int GuideEnemyId = -1;

    public OrderKind OrderKind = OrderKind.Hold;
    public SquadTacticalRole TacticalRole = SquadTacticalRole.Standard;
    public int AttackId = -1;
    public Vector2 AttackOffset = Vector2.Zero;
    public bool HoldPosition;
    public bool Patrol;
    public Vector2 PatrolStart = Vector2.Inf;
    public Vector2 PatrolEnd = Vector2.Inf;
    public bool PatrolToEnd = true;
    public Vector2 GuardAnchor = Vector2.Inf;
    public float GuardFacing;
    public float GuardRadius = 28.0f;
    public OrderKind ResumeOrderKind = OrderKind.Hold;
    public bool AutoEngaging;
    public float NextOrderScan;
    public bool IsResting => OrderKind == OrderKind.Rest;
    public bool IsSleeping => OrderKind == OrderKind.Sleep;
    public bool IsNightRaiding => TacticalRole == SquadTacticalRole.NightRaid;
    public bool IsProvost => TacticalRole == SquadTacticalRole.Provost;
    public bool IsScouting => TacticalRole == SquadTacticalRole.Scout;
    public Vector2 ScoutHeading = Vector2.Right;
    public float ScoutEvadeUntil = -100.0f;
    public float RegroupUntil = -1.0f;
    public Vector2 LastPursuitPos = Vector2.Inf;
    public float NextPursuit;

    // Phase 3: Gradual morale, physical deserters & provost chase
    public int PeakLivingCount;
    public float SurrenderRefusedAt = -1000.0f;
    public int SurrenderRefuseCount;
    public int SurrenderRefuseAliveSnap;
    public bool IsDeserter;
    public int OriginFaction = -1;
    public int OriginSquadId = -1;
    public float NextDesertCheckAt;
    public float NoDesertUntil;
    public float LastUnderArrowFireAt = -1000.0f;
    public int ChaseDeserterSquadId = -1;
    public bool ChaseDeserterExecute;

    // Phase 4: SAN (心神), night sleep camp, sentries & camp panic
    public float SanityAvg = 100.0f;
    public byte SanityTier;
    public float CampPanicUntil;
    public int SentryForSquadId = -1;
    public bool IsSentry => SentryForSquadId >= 0;
    public float LastNightRaidStrikeAt = -1000.0f;

    // Physical Couriers & Detached Autonomous Squads
    public CourierKind CourierRole = CourierKind.None;
    public bool IsCourier => CourierRole != CourierKind.None;
    public int CourierSourceId = -1;
    public Vector2 CourierGoalPos = Vector2.Inf;
    public Vector2 CourierAlertPos = Vector2.Inf;
    public float LastMessengerSentAt = -1000.0f;
    public DetachedStance DetachedOrder = DetachedStance.HoldToDeath;
    public bool IsBodyguard;

    // Grain Logistics: Personal Rations, Player Baggage Train & Physical Grain Convoys
    public float Rations = 100.0f; // 0..100 personal rations (~4 min autonomy)
    public bool IsBaggageTrain;
    public bool IsGrainConvoy;
    public float CarriedGrain;
    public float MaxCarriedGrain;
    public int ConvoySourceId = -1;
    public int ConvoyTargetFortId = -1;
    public bool ConvoyTargetIsBaggage;
    public Vector2 ConvoyGoalPos = Vector2.Inf;

    public bool RouteFailed;
    public Vector2 FailedGoal = Vector2.Inf;
    public Vector2 ProgressOrigin = Vector2.Inf;
    public float StallTime;
    public bool Retried;
    public float LastGroundClick = -1000.0f;
    public int GroundClickStreak;
    public float StaminaAvg = 100.0f;
    public byte StaminaTier;

    public int AiTarget = -1;
    public readonly Dictionary<int, Vector2> AiContacts = new();
    public Vector2 AiHome = Vector2.Inf;
    public Vector2 AiLastSeen = Vector2.Inf;
    public float AiSeenTime = -1000.0f;
    public StringName AiState = new("guard");

    public float ColumnBlend;
    public float ColumnHold;
    public bool ForceFormation;
    public Vector2[] OrderPreviewSlots = Array.Empty<Vector2>();
    public bool OrderPreviewValid = true;
    public bool HasLongGoal;
    public Vector2 LongGoalPos = Vector2.Zero;

    public bool UseFlowMarch;
    public NavGrid.FlowField FlowField;
    public bool RallyMarch;
    public float RallyParkRadius = 2.2f;

    public bool SimActive = true;
    public bool IdleSleep;
    public int SettleChecks;
    public float IdleTime;
    public Vector2 PrevCentroid = Vector2.Zero;
    public bool EnemyWithinMelee = true;
    public bool EnemyWithinRanged = true;

    public readonly Dictionary<StringName, int> TargetComposition = new();
    public float MoraleAvg = 100.0f;
    public float RoutingRatio;
    public int DominantMoraleState = MoraleDefs.Steady;

    public Dictionary<StringName, int> GetReinforceDeficits(BattleWorld world)
    {
        var deficits = new Dictionary<StringName, int>();
        if (TargetComposition.Count == 0 || world == null) return deficits;
        var aliveComp = world.GetSquadComposition(Id);
        foreach (var (uType, want) in TargetComposition)
        {
            int have = aliveComp.GetValueOrDefault(uType, 0);
            if (want > have) deficits[uType] = want - have;
        }
        return deficits;
    }
}
