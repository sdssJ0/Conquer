using System;
using System.Collections.Generic;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Layered, conflict-free Tactical AI for enemy (Faction 1) squads.
/// Strict priority pipeline (prevents flee/attack oscillation and stuck states):
///   L0: Committed Flee/Report &amp; Rearguard locks (with NavGrid clamping &amp; anti-stuck fallback)
///   L1: Survival &amp; Hard-Counters (universal outnumbered flee+alert, infantry rearguard split,
///       archer anti-cavalry forest/mountain evasion, archer close-melee kite, infantry anti-cavalry brace)
///   L2: Fortress Garrison defense (wall overwatch, breach plugging, interior intercept)
///   L3: Alerted Prep &amp; Multi-Variant Non-Rigid Playbooks (ForestAmbush, GorgeCrossfire,
///       HilltopCavCharge, FeignedRetreat, DoubleEnvelopment, FordCounter, Standard) with anti-cheese break
///   L4: Universal Combined Arms (high-ground archer overwatch, wide cavalry flank arcs,
///       focusing weak/exposed targets, general protection).
/// </summary>
public sealed class AiTactics
{
    // System.HashCode is randomized per process. Tactical choices must replay across runs.
    private static uint DecisionSeed(int a, int b, int c = 0, int d = 0)
    {
        unchecked
        {
            uint h = 2166136261u;
            h = (h ^ (uint)a) * 16777619u;
            h = (h ^ (uint)b) * 16777619u;
            h = (h ^ (uint)c) * 16777619u;
            h = (h ^ (uint)d) * 16777619u;
            h = (h ^ (h >> 16)) * 0x7feb352du;
            h = (h ^ (h >> 15)) * 0x846ca68bu;
            return h ^ (h >> 16);
        }
    }

    public enum Doctrine
    {
        Balanced = 0,
        Aggressive = 1,
        Defensive = 2,
    }

    public enum Playbook
    {
        Standard = 0,
        ForestAmbush = 1,
        GorgeCrossfire = 2,
        HilltopCavCharge = 3,
        FeignedRetreat = 4,
        DoubleEnvelopment = 5,
        FordCounter = 6,
    }

    public enum StrategicOp
    {
        None = 0,
        ProactiveAssault = 1,   // Coordinated offensive push (pincer when 2+ groups!)
        RouteAmbush = 2,        // Intercept & ambush along player's predicted future path
        RendezvousLinkUp = 3,   // Smaller group links up with nearby allied army first
    }

    private const float GroupClusterRadiusM = 68.0f;
    private const float StrategicSenseRadiusM = 175.0f;
    private const float StrategicLinkRadiusM = 145.0f;
    private const float AlertBroadcastRadiusM = 180.0f;
    private const float AlertWakeRadiusM = 150.0f;
    private const float AlertDurationSec = 26.0f;
    private const float OutnumberedDetectRadiusM = 54.0f;
    private const float FleeCommitSecFast = 8.5f;
    private const float FleeCommitSecSlow = 7.5f;
    private const float EvadeCommitSec = 3.5f;
    private const float ArcherCavThreatRadiusM = 46.0f;
    private const float ArcherThreatRadiusM = 18.0f;
    private const float ArcherKiteRadiusM = 12.5f;
    private const float FlankArcSideDistM = 24.0f;
    private const float FlankArcDepthM = 10.0f;

    private static readonly StringName StateGuard = new("guard");
    private static readonly StringName StateSearch = new("search");
    private static readonly StringName StateRegroup = new("regroup");
    private static readonly StringName StateVolley = new("volley");
    private static readonly StringName StateKite = new("kite");
    private static readonly StringName StateArcherEvade = new("archer_evade");
    private static readonly StringName StateBrace = new("brace");
    private static readonly StringName StateScreen = new("screen");
    private static readonly StringName StatePeel = new("peel");
    private static readonly StringName StateFlankArc = new("flank_arc");
    private static readonly StringName StateFlankCharge = new("flank_charge");
    private static readonly StringName StatePursue = new("pursue");
    private static readonly StringName StateAssault = new("assault");
    private static readonly StringName StatePlugBreach = new("plug_breach");
    private static readonly StringName StateScoutFlee = new("scout_flee");
    private static readonly StringName StateRearguard = new("rearguard_hold");
    private static readonly StringName StateAmbushWait = new("ambush_wait");
    private static readonly StringName StateHilltopStage = new("hilltop_stage");
    private static readonly StringName StateDownhillCharge = new("downhill_charge");
    private static readonly StringName StateBaitRetreat = new("bait_retreat");
    private static readonly StringName StateProactiveMarch = new("proactive_march");
    private static readonly StringName StateAmbushIntercept = new("ambush_intercept");
    private static readonly StringName StateRallyJoin = new("rally_join");

    private struct ScoutAlert
    {
        public Vector2 EnemyPos;
        public Vector2 ReporterPos;
        public float Expiry;
        public int ReporterSquadId;
        public int Faction;
    }

    private struct FleeCommit
    {
        public Vector2 UltimateGoal;
        public Vector2 ThreatOrigin;
        public Vector2 LastCheckPos;
        public float LastProgressTime;
        public float Until;
        public int TargetGroupAnchorId;
        public bool IsArcherEvade;
    }

    private sealed class TacticalGroup
    {
        public int AnchorSquadId;
        public int Faction;
        public Doctrine Doctrine;
        public GeneralSystem.GeneralTrait GroupTrait = GeneralSystem.GeneralTrait.Balanced;
        public Playbook Playbook;
        public int FlankParity;
        public readonly List<Squad> Members = new();
        public readonly List<Squad> Archers = new();
        public readonly List<Squad> Infantry = new();
        public readonly List<Squad> Cavalry = new();
        public readonly Dictionary<int, Vector2> SharedContacts = new();
        public Vector2 GroupCenter;
        public Vector2 EnemyCenter;
        public bool HasEnemy;
        public bool HasAlert;
        public Vector2 AlertEnemyPos = Vector2.Inf;
        public bool FrontlineEngaged;
        public bool AmbushSprung;
        public bool AssaultCommitted;
        public int TotalAllies;
        public int TotalVisibleEnemies;
        public int ExposedEnemyArcherId = -1;
        public Vector2 ExposedEnemyArcherPos = Vector2.Inf;
        public LandformPlanner.Site Landform;
        public Vector2 AmbushAnchor = Vector2.Inf;
        public Vector2 HilltopAnchor = Vector2.Inf;
        public StrategicOp Op = StrategicOp.None;
        public Vector2 OpGoal = Vector2.Inf;
        public Vector2 OpThreatPos = Vector2.Inf;
        public int OpFlankOffsetSign;
    }

    private readonly Dictionary<int, Doctrine> _groupDoctrines = new();
    private readonly Dictionary<int, Playbook> _groupPlaybooks = new();
    private readonly Dictionary<int, StrategicOp> _groupOps = new();
    private readonly Dictionary<int, Vector2> _groupOpGoal = new();
    private readonly Dictionary<int, Vector2> _groupOpGoalThreat = new();
    private readonly Dictionary<int, float> _groupOpGoalTime = new();
    private readonly Dictionary<int, int> _groupFlankSign = new();
    private readonly Dictionary<int, bool> _groupAmbushSprung = new();
    private readonly Dictionary<int, float> _groupAmbushStart = new();
    private readonly Dictionary<int, float> _groupContactStart = new();
    private readonly Dictionary<int, float> _flankArcStart = new();
    private readonly Dictionary<int, float> _chargeCommitUntil = new();
    private readonly Dictionary<int, float> _archerKiteUntil = new();
    private readonly Dictionary<int, float> _archerVolleyHoldUntil = new();
    private readonly Dictionary<int, float> _braceCommitUntil = new();
    private readonly Dictionary<int, float> _peelCommitUntil = new();
    private readonly Dictionary<int, float> _baitRetreatUntil = new();
    private readonly Dictionary<int, float> _evadeCooldown = new();
    private readonly Dictionary<int, FleeCommit> _fleePlans = new();
    private readonly Dictionary<int, Vector2> _aiLastCheckPos = new();
    private readonly Dictionary<int, float> _aiLastProgressTime = new();
    private readonly HashSet<int> _aiFlankFlipped = new();
    private readonly HashSet<int> _rearguardIds = new();
    private readonly HashSet<int> _hasSplitRearguard = new();
    private readonly List<ScoutAlert> _alerts = new();
    private readonly List<TacticalGroup> _groups = new();
    private readonly Dictionary<int, TacticalGroup> _squadGroup = new();

    // Approximate strategic tracking of player's main army (direction + march velocity, no direct LOS required)
    private Vector2 _lastBlueCenter = Vector2.Inf;
    private float _lastBlueSampleTime = -100.0f;
    private Vector2 _blueEstVel = Vector2.Zero;
    private Vector2 _blueApproxCenter = Vector2.Inf;
    private readonly HashSet<int> _reportedSquads = new();
    private const float IntelligenceLifetime = 10f;

    public void Reset()
    {
        _groupDoctrines.Clear();
        _groupPlaybooks.Clear();
        _groupOps.Clear();
        _groupOpGoal.Clear();
        _groupOpGoalThreat.Clear();
        _groupOpGoalTime.Clear();
        _groupFlankSign.Clear();
        _groupAmbushSprung.Clear();
        _groupAmbushStart.Clear();
        _groupContactStart.Clear();
        _flankArcStart.Clear();
        _chargeCommitUntil.Clear();
        _archerKiteUntil.Clear();
        _archerVolleyHoldUntil.Clear();
        _braceCommitUntil.Clear();
        _peelCommitUntil.Clear();
        _baitRetreatUntil.Clear();
        _evadeCooldown.Clear();
        _fleePlans.Clear();
        _aiLastCheckPos.Clear();
        _aiLastProgressTime.Clear();
        _aiFlankFlipped.Clear();
        _rearguardIds.Clear();
        _hasSplitRearguard.Clear();
        _alerts.Clear();
        _groups.Clear();
        _squadGroup.Clear();
        _lastBlueCenter = Vector2.Inf;
        _lastBlueSampleTime = -100.0f;
        _blueEstVel = Vector2.Zero;
        _blueApproxCenter = Vector2.Inf;
        _reportedSquads.Clear();
    }

    public static bool FieldGoal(BattleWorld world, Vector2 p) => FieldGoal(world, p, null, false);

    public static bool FieldGoal(BattleWorld world, Vector2 p, Vector2? fromPos, bool isMounted = false)
    {
        if (world == null) return false;
        bool fromInWindow = !world.IsInfiniteWorld || !fromPos.HasValue || world.NavGrid.IsPointInsideWindow(fromPos.Value, 2.0f);
        if (world.IsInfiniteWorld && fromInWindow && !world.NavGrid.IsPointInsideWindow(p, 5.0f))
            return false;
        if (!world.IsPointTraversable(p, 1))
            return false;
        if (isMounted && world.Fortresses != null && !world.Fortresses.IsEmpty()
            && (world.Fortresses.IsOnWallTop(p) || world.Fortresses.IsOnRamp(p, 0.35f)))
            return false;
        if (fromPos.HasValue && !world.NavGrid.IsTrivialFlat && fromInWindow
            && world.NavGrid.IsPointInsideWindow(p, 2.0f)
            && !world.NavGrid.AreSameRegion(fromPos.Value, p, isMounted))
            return false;
        return true;
    }

    /// <summary>
    /// Clamps a long-distance destination safely inside the current NavGrid window so fleeing/alerting
    /// squads never fail pathfinding at the window border and never bounce back toward enemies.
    /// If the squad itself is currently outside the NavGrid window, passes through the goal so
    /// out-of-window macro marching brings reinforcements into the active window cleanly.
    /// </summary>
    private static Vector2 ClampInsideNav(BattleWorld world, Vector2 from, Vector2 goal, bool isMounted = false)
    {
        if (!world.IsInfiniteWorld || !world.NavGrid.IsPointInsideWindow(from, 4.0f) || world.NavGrid.IsPointInsideWindow(goal, 8.0f))
            return goal;
        var rect = world.NavGrid.GetWindowRect().Grow(-10.0f);
        var clamped = new Vector2(
            Math.Clamp(goal.X, rect.Position.X, rect.End.X),
            Math.Clamp(goal.Y, rect.Position.Y, rect.End.Y));
        if (FieldGoal(world, clamped, from, isMounted)) return clamped;
        // Binary step back toward `from` if the edge cell is blocked or disconnected
        for (int i = 1; i <= 5; i++)
        {
            var probe = clamped.Lerp(from, i * 0.16f);
            if (FieldGoal(world, probe, from, isMounted)) return probe;
        }
        return Vector2.Inf;
    }

    public void PrepareGroups(BattleWorld world, List<Squad> active, int[] aliveCounts, Vector2[] centroids)
    {
        _groups.Clear();
        _squadGroup.Clear();
        float now = world.SimTime;

        for (int i = _alerts.Count - 1; i >= 0; i--)
            if (_alerts[i].Expiry < now) _alerts.RemoveAt(i);

        int n = active.Count;
        if (n == 0) return;

        var visited = new bool[n];
        float clusterSq = GroupClusterRadiusM * GroupClusterRadiusM;
        var queue = new Queue<int>(n);

        for (int i = 0; i < n; i++)
        {
            if (visited[i]) continue;
            visited[i] = true;
            queue.Clear();
            queue.Enqueue(i);

            var g = new TacticalGroup { Faction = active[i].Faction };
            int minId = int.MaxValue;
            Vector2 sumPos = Vector2.Zero;

            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                var sq = active[cur];
                g.Members.Add(sq);
                _squadGroup[sq.Id] = g;
                if (sq.Id < minId) minId = sq.Id;
                var c = centroids[sq.SimIndex];
                sumPos += c;
                g.TotalAllies += aliveCounts[sq.SimIndex];

                if (sq.UnitType == UnitDefs.Archer) g.Archers.Add(sq);
                else if (sq.UnitType == UnitDefs.Cavalry) g.Cavalry.Add(sq);
                else g.Infantry.Add(sq);

                foreach (var kv in sq.AiContacts)
                    g.SharedContacts[kv.Key] = kv.Value;

                for (int j = 0; j < n; j++)
                {
                    if (visited[j]) continue;
                    if (!world.Diplomacy.IsFriendly(g.Faction, active[j].Faction)) continue;
                    if (c.DistanceSquaredTo(centroids[active[j].SimIndex]) <= clusterSq)
                    {
                        visited[j] = true;
                        queue.Enqueue(j);
                    }
                }
            }

            g.AnchorSquadId = minId;
            g.GroupCenter = sumPos / Math.Max(1, g.Members.Count);
            g.Landform = world.Terrain?.WorldGen?.LandformAt(g.GroupCenter);

            // Resolve commanding general's personality trait (controls sally-out & pursuit aggression!)
            var grpGen = world.Generals.GetNearestGeneralForFaction(g.Faction, g.GroupCenter, 75.0f);
            g.GroupTrait = grpGen != null ? grpGen.Trait : GeneralSystem.GeneralTrait.Balanced;

            // Receive incoming scout alerts within 180m from same/allied faction
            float bestAlertSq = AlertBroadcastRadiusM * AlertBroadcastRadiusM;
            for (int ai = 0; ai < _alerts.Count; ai++)
            {
                var al = _alerts[ai];
                if (!world.Diplomacy.IsFriendly(g.Faction, al.Faction)) continue;
                float dSq = g.GroupCenter.DistanceSquaredTo(al.ReporterPos);
                if (dSq <= bestAlertSq && g.TotalAllies >= 15)
                {
                    bestAlertSq = dSq;
                    g.HasAlert = true;
                    g.AlertEnemyPos = al.EnemyPos;
                }
            }

            if (g.SharedContacts.Count > 0)
            {
                Vector2 eSum = Vector2.Zero;
                float bestArcherDistSq = float.PositiveInfinity;
                foreach (var (eid, epos) in g.SharedContacts)
                {
                    eSum += epos;
                    var esq = world.GetSquad(eid);
                    if (esq != null)
                    {
                        g.TotalVisibleEnemies += world.GetSquadAliveCount(eid);
                        if (esq.UnitType == UnitDefs.Archer)
                        {
                            float dSq = g.GroupCenter.DistanceSquaredTo(epos);
                            if (dSq < bestArcherDistSq)
                            {
                                bestArcherDistSq = dSq;
                                g.ExposedEnemyArcherId = eid;
                                g.ExposedEnemyArcherPos = epos;
                            }
                        }
                    }
                }
                g.EnemyCenter = eSum / g.SharedContacts.Count;
                g.HasEnemy = true;

                // Propagate shared intel to non-fleeing members
                foreach (var sq in g.Members)
                {
                    if (sq.AiTarget >= 0 || _fleePlans.ContainsKey(sq.Id)) continue;
                    int bestId = -1;
                    float bestScore = float.PositiveInfinity;
                    var sc = centroids[sq.SimIndex];
                    foreach (var (eid, epos) in g.SharedContacts)
                    {
                        float d = sc.DistanceTo(epos);
                        var esq = world.GetSquad(eid);
                        float cost = d;
                        if (sq.UnitType == UnitDefs.Cavalry && esq != null && esq.UnitType == UnitDefs.Archer) cost -= 14.0f;
                        // Prefer focusing weakened/depleted squads
                        if (esq != null && world.GetSquadAliveCount(eid) <= 12) cost -= 6.0f;
                        if (cost < bestScore) { bestScore = cost; bestId = eid; }
                    }
                    if (bestId >= 0)
                    {
                        sq.AiTarget = bestId;
                        sq.AiLastSeen = g.SharedContacts[bestId];
                        sq.AiSeenTime = world.SimTime;
                    }
                }

                foreach (var inf in g.Infantry)
                {
                    var ic = centroids[inf.SimIndex];
                    foreach (var epos in g.SharedContacts.Values)
                    {
                        if (ic.DistanceSquaredTo(epos) <= 13.0f * 13.0f) { g.FrontlineEngaged = true; break; }
                    }
                    if (g.FrontlineEngaged) break;
                }
            }

            if (!_groupDoctrines.TryGetValue(minId, out var doc))
            {
                uint h = DecisionSeed(minId, (int)world.Rng.Seed, g.Members.Count);
                int roll = (int)(h % 20);
                doc = roll < 8 ? Doctrine.Balanced : (roll < 15 ? Doctrine.Aggressive : Doctrine.Defensive);
                if (g.Cavalry.Count > 0 && g.Infantry.Count == 0 && g.Archers.Count == 0) doc = Doctrine.Aggressive;
                else if (g.Archers.Count > g.Infantry.Count && doc == Doctrine.Aggressive) doc = Doctrine.Balanced;
                _groupDoctrines[minId] = doc;
                _groupFlankSign[minId] = ((h >> 5) & 1) == 0 ? 1 : -1;
            }
            if (g.HasEnemy && g.TotalVisibleEnemies > Math.Max(12, (int)(g.TotalAllies * 1.65f)))
                doc = Doctrine.Defensive;

            g.Doctrine = doc;
            g.FlankParity = _groupFlankSign.GetValueOrDefault(minId, 1);

            Vector2 threatRef = g.HasEnemy ? g.EnemyCenter : (g.HasAlert ? g.AlertEnemyPos : Vector2.Inf);
            if (threatRef.IsFinite() && g.Members.Count >= 2)
                SelectPlaybookForGroup(world, g, threatRef);

            // Anti-cheese ambush break: spring immediately if player gets close, shoots us, or timeout expires!
            g.AmbushSprung = _groupAmbushSprung.GetValueOrDefault(minId, false);
            if (!g.AmbushSprung && (g.HasEnemy || g.HasAlert))
            {
                if (!_groupAmbushStart.TryGetValue(minId, out float startT))
                {
                    startT = now;
                    _groupAmbushStart[minId] = now;
                }
                bool underFire = false;
                var k = world.Kernel;
                foreach (var m in g.Members)
                {
                    foreach (int sid in m.SoldierIds)
                    {
                        if (k.AliveArr[sid] != 0 && k.LastCombatTimeArr[sid] > 0.0f && now - k.LastCombatTimeArr[sid] < 1.5f)
                        { underFire = true; break; }
                    }
                    if (underFire) break;
                }
                bool closeContact = g.HasEnemy && (g.FrontlineEngaged || g.GroupCenter.DistanceSquaredTo(g.EnemyCenter) <= 25.0f * 25.0f);
                bool timedOut = g.HasEnemy && (now - startT > 14.0f);
                if (closeContact || underFire || timedOut)
                {
                    g.AmbushSprung = true;
                    _groupAmbushSprung[minId] = true;
                }
            }

            // Coordinated Assault Commit: prevent Balanced/Aggressive groups from stalling passively in `screen`
            // against a stationary player line! Commit a coordinated frontline push after 3.5s of contact.
            if (g.HasEnemy)
            {
                if (!_groupContactStart.TryGetValue(minId, out float cStart))
                {
                    cStart = now;
                    _groupContactStart[minId] = now;
                }
                bool hasParity = g.TotalAllies >= (int)(g.TotalVisibleEnemies * 0.85f);
                bool offensiveDoctrine = g.Doctrine != Doctrine.Defensive;
                if (g.FrontlineEngaged || g.AmbushSprung || (offensiveDoctrine && hasParity && now - cStart >= 3.5f))
                    g.AssaultCommitted = true;

                // AI General Warcry: trigger decisively when frontline engages or cavalry commits charge!
                if (g.FrontlineEngaged || g.AssaultCommitted)
                {
                    foreach (var m in g.Members)
                    {
                        var gen = world.Generals.GetSquadGeneral(m);
                        if (gen != null && gen.Alive && gen.Faction == m.Faction && world.Generals.CanTriggerWarcry(world, gen)
                            && m.AnchorPos.DistanceSquaredTo(g.EnemyCenter) <= 24.0f * 24.0f)
                        {
                            world.Generals.TriggerWarcry(world, gen);
                            break;
                        }
                    }
                }
            }

            _groups.Add(g);
        }

        // Strategic awareness & multi-group proactive operations (no direct player LOS required!)
        UpdateStrategicBlueEstimate(world, aliveCounts, centroids, now);
        AssignStrategicOperations(world, now);
    }

    private void UpdateStrategicBlueEstimate(BattleWorld world, int[] aliveCounts, Vector2[] centroids, float now)
    {
        Vector2 sum = Vector2.Zero;
        int total = 0;
        if (world.FogOfWarEnabled)
        {
            // Estimates can only change when a scout, a tower or a melee contact reports.
            _reportedSquads.Clear();
            foreach (var group in _groups)
            foreach (var (id, pos) in group.SharedContacts)
                if (_reportedSquads.Add(id)) { sum += pos; total++; }
        }
        else
        {
            foreach (var sq in world.Squads)
            {
                if (sq.Faction != 0) continue;
                int a = aliveCounts[sq.SimIndex];
                if (a <= 0) continue;
                sum += centroids[sq.SimIndex] * a;
                total += a;
            }
        }
        if (total <= 0)
        {
            _blueEstVel = Vector2.Zero;
            if (!world.FogOfWarEnabled || now - _lastBlueSampleTime > IntelligenceLifetime)
                _lastBlueCenter = _blueApproxCenter = Vector2.Inf;
            return;
        }

        var curCenter = sum / total;
        if (_lastBlueCenter.IsFinite() && now > _lastBlueSampleTime + 0.15f)
        {
            float dt = MathF.Max(0.2f, now - _lastBlueSampleTime);
            var instVel = (curCenter - _lastBlueCenter) / dt;
            if (instVel.LengthSquared() < 225.0f) // ignore teleports
                _blueEstVel = _blueEstVel.Lerp(instVel, 0.35f);
            _lastBlueCenter = curCenter;
            _lastBlueSampleTime = now;
        }
        else if (!_lastBlueCenter.IsFinite())
        {
            _lastBlueCenter = curCenter;
            _lastBlueSampleTime = now;
            _blueEstVel = Vector2.Zero;
        }
        _blueApproxCenter = curCenter;
    }

    private void AssignStrategicOperations(BattleWorld world, float now)
    {
        bool scouting = !_blueApproxCenter.IsFinite();
        if ((scouting && !world.FogOfWarEnabled) || _groups.Count == 0) return;

        float senseSq = StrategicSenseRadiusM * StrategicSenseRadiusM;
        float linkSq = StrategicLinkRadiusM * StrategicLinkRadiusM;
        int assaultIndex = 0;

        for (int i = 0; i < _groups.Count; i++)
        {
            var g = _groups[i];
            if (g.HasEnemy) continue; // Already in direct tactical combat
            // Only factions hostile to the player proactively organize offensives/ambushes toward the player
            if (!world.Diplomacy.IsHostile(g.Faction, FactionDefs.Player)) continue;
            // Fortress garrisons stay on castle defense
            if (g.Members.Count > 0 && FindOwnedFortress(world, g.Members[0]) != null) continue;
            // Lone tiny patrol scouts keep patrolling/scouting unless linking up
            bool isLoneScout = g.Members.Count == 1 && g.Members[0].Patrol && g.TotalAllies <= 14;
            if (isLoneScout) continue;

            // Patrol a bounded stretch ahead of the deployment point while out of contact.
            // Never substitute the actual player position as an objective.
            if (scouting)
            {
                var lead = g.Members[0];
                var home = lead.AiHome.IsFinite() ? lead.AiHome : g.GroupCenter;
                var axis = Vector2.FromAngle(lead.AnchorFacing);
                if (g.GroupCenter.DistanceSquaredTo(home) > 52f * 52f)
                    axis = (home - g.GroupCenter).Normalized();
                g.Op = StrategicOp.ProactiveAssault;
                g.OpGoal = g.OpThreatPos = g.GroupCenter + axis * 36f;
                continue;
            }

            float dToBlueSq = g.GroupCenter.DistanceSquaredTo(_blueApproxCenter);
            if (dToBlueSq > senseSq) continue;

            // Approximate player position (slight organic fuzz so AI knows rough direction, not exact GPS)
            uint h0 = DecisionSeed(g.AnchorSquadId, (int)world.Rng.Seed);
            float fuzzAng = (h0 % 360) * (Mathf.Tau / 360.0f);
            Vector2 approxBlue = _blueApproxCenter + Vector2.FromAngle(fuzzAng) * 8.0f;
            g.OpThreatPos = approxBlue;

            // Check nearby allied red groups within 145m for coordinated link-up or multi-group pincer
            TacticalGroup bestAlly = null;
            float bestAllyDistSq = linkSq;
            int combinedRed = g.TotalAllies;
            for (int j = 0; j < _groups.Count; j++)
            {
                if (i == j) continue;
                var og = _groups[j];
                if (!world.Diplomacy.IsFriendly(g.Faction, og.Faction)) continue;
                float dSq = g.GroupCenter.DistanceSquaredTo(og.GroupCenter);
                if (dSq <= linkSq)
                {
                    combinedRed += og.TotalAllies;
                    if (og.TotalAllies >= 30 && dSq < bestAllyDistSq) { bestAllyDistSq = dSq; bestAlly = og; }
                }
            }

            // Wake dormant nearby same-faction squads so allied forces can join the coordinated op
            float wakeSq = AlertWakeRadiusM * AlertWakeRadiusM;
            foreach (var sq in world.Squads)
            {
                if (world.Diplomacy.IsFriendly(g.Faction, sq.Faction) && sq.Faction != FactionDefs.Player
                    && !sq.SimActive && sq.AnchorPos.DistanceSquaredTo(g.GroupCenter) <= wakeSq)
                    sq.SimActive = true;
            }

            // Predict player's future route (38-55m ahead of current march vector)
            Vector2 blueDir = _blueEstVel.LengthSquared() >= 0.45f
                ? _blueEstVel.Normalized()
                : (g.GroupCenter - approxBlue).Normalized();
            Vector2 predictedPathPt = approxBlue + blueDir * 44.0f;

            // Choose or retrieve non-rigid StrategicOp
            if (!_groupOps.TryGetValue(g.AnchorSquadId, out var op))
            {
                if (g.TotalAllies < 32 && bestAlly != null)
                {
                    op = StrategicOp.RendezvousLinkUp;
                }
                else
                {
                    var pool = new List<StrategicOp>(4) { StrategicOp.ProactiveAssault };
                    if (combinedRed >= 40) pool.Add(StrategicOp.ProactiveAssault);

                    // Route ambush is strongly favored when forest/hill/gorge exists near player's future path
                    var routeForest = FindNearbyForestEdge(world, predictedPathPt, approxBlue, 38.0f);
                    var routeHill = FindNearbyHilltop(world, predictedPathPt, approxBlue, 38.0f, 2.0f);
                    var routeLandform = world.Terrain?.WorldGen?.LandformAt(predictedPathPt);
                    if (routeForest.IsFinite() || routeHill.IsFinite() || routeLandform != null || g.Doctrine == Doctrine.Defensive)
                    {
                        pool.Add(StrategicOp.RouteAmbush);
                        if (_blueEstVel.LengthSquared() >= 0.64f) pool.Add(StrategicOp.RouteAmbush);
                    }
                    op = pool[(int)((h0 >> 4) % (uint)pool.Count)];
                }
                _groupOps[g.AnchorSquadId] = op;
            }

            g.Op = op;
            if (op == StrategicOp.RendezvousLinkUp && bestAlly != null)
            {
                g.OpGoal = bestAlly.GroupCenter;
            }
            else if (op == StrategicOp.RouteAmbush)
            {
                // Cache ambush goal so slight player course tweaks never cause ambushers to ping-pong between spots!
                bool hasCached = _groupOpGoal.TryGetValue(g.AnchorSquadId, out var cachedGoal)
                    && _groupOpGoalThreat.TryGetValue(g.AnchorSquadId, out var cachedThreat)
                    && _groupOpGoalTime.TryGetValue(g.AnchorSquadId, out float cachedT)
                    && (now - cachedT < 10.0f)
                    && approxBlue.DistanceSquaredTo(cachedThreat) <= 35.0f * 35.0f;
                if (hasCached)
                {
                    g.OpGoal = cachedGoal;
                }
                else
                {
                    var ambushSpot = FindNearbyForestEdge(world, predictedPathPt, approxBlue, 36.0f);
                    if (!ambushSpot.IsFinite()) ambushSpot = FindNearbyHilltop(world, predictedPathPt, approxBlue, 38.0f, 1.8f);
                    if (!ambushSpot.IsFinite()) ambushSpot = FindBestTerrainPoint(world, predictedPathPt, blueDir, 10.0f, g.GroupCenter, preferHigh: true, preferCover: true);
                    g.OpGoal = ambushSpot.IsFinite() ? ambushSpot : approxBlue;
                    _groupOpGoal[g.AnchorSquadId] = g.OpGoal;
                    _groupOpGoalThreat[g.AnchorSquadId] = approxBlue;
                    _groupOpGoalTime[g.AnchorSquadId] = now;
                }
            }
            else // ProactiveAssault (with converging pincer offset when 2+ groups attack!)
            {
                int pincerSign = assaultIndex == 0 ? 0 : ((assaultIndex & 1) == 1 ? 1 : -1);
                assaultIndex++;
                g.OpFlankOffsetSign = pincerSign;
                var toBlue = (approxBlue - g.GroupCenter).Normalized();
                var goal = pincerSign == 0
                    ? approxBlue
                    : approxBlue + toBlue.Orthogonal() * (pincerSign * 30.0f);
                g.OpGoal = goal;
            }
        }
    }

    private void SelectPlaybookForGroup(BattleWorld world, TacticalGroup g, Vector2 threatPos)
    {
        if (_groupPlaybooks.TryGetValue(g.AnchorSquadId, out var existing))
        {
            g.Playbook = existing;
            PopulatePlaybookAnchors(world, g, threatPos);
            return;
        }

        var candidates = new List<Playbook>(6) { Playbook.Standard };
        var terrain = world.Terrain;

        var forestPt = FindNearbyForestEdge(world, g.GroupCenter, threatPos, 42.0f);
        if (forestPt.IsFinite())
        {
            g.AmbushAnchor = forestPt;
            candidates.Add(Playbook.ForestAmbush);
            if (g.HasAlert) candidates.Add(Playbook.ForestAmbush);
        }

        if (g.Landform != null && (g.Landform.KindIndex == 0 || g.Landform.KindIndex == 2 || g.Landform.KindIndex == 4) && g.Archers.Count > 0)
        {
            candidates.Add(Playbook.GorgeCrossfire);
            candidates.Add(Playbook.GorgeCrossfire);
        }

        if (g.Cavalry.Count > 0)
        {
            var hillPt = FindNearbyHilltop(world, g.GroupCenter, threatPos, 44.0f, 2.2f);
            if (hillPt.IsFinite())
            {
                g.HilltopAnchor = hillPt;
                candidates.Add(Playbook.HilltopCavCharge);
                candidates.Add(Playbook.HilltopCavCharge);
            }
            if (g.Infantry.Count > 0 || g.Archers.Count > 0)
                candidates.Add(Playbook.FeignedRetreat);
        }

        if (g.Members.Count >= 3)
            candidates.Add(Playbook.DoubleEnvelopment);

        bool riverFrozen = world.EnvClock != null && world.EnvClock.IsRiverFrozen();
        if (!riverFrozen && terrain != null && HasWaterBetween(terrain, g.GroupCenter, threatPos))
        {
            candidates.Add(Playbook.FordCounter);
            candidates.Add(Playbook.FordCounter);
        }

        uint h = DecisionSeed(g.AnchorSquadId, (int)world.Rng.Seed, candidates.Count, g.HasAlert ? 97 : 13);
        var chosen = candidates[(int)(h % (uint)candidates.Count)];
        g.Playbook = chosen;
        _groupPlaybooks[g.AnchorSquadId] = chosen;
        PopulatePlaybookAnchors(world, g, threatPos);
    }

    private static void PopulatePlaybookAnchors(BattleWorld world, TacticalGroup g, Vector2 threatPos)
    {
        if (g.Playbook == Playbook.ForestAmbush && !g.AmbushAnchor.IsFinite())
            g.AmbushAnchor = FindNearbyForestEdge(world, g.GroupCenter, threatPos, 42.0f);
        if (g.Playbook == Playbook.HilltopCavCharge && !g.HilltopAnchor.IsFinite())
            g.HilltopAnchor = FindNearbyHilltop(world, g.GroupCenter, threatPos, 44.0f, 2.0f);
    }

    public void DecideSquad(
        BattleWorld world,
        Squad sq,
        Vector2 center,
        List<Squad> active,
        float now,
        Action<BattleWorld, Squad, Vector2, float> issueMove,
        Action<BattleWorld, Squad, float> patrol,
        Func<BattleWorld, Squad, Vector2, List<Squad>, float, bool> tryRegroup)
    {
        FortressSystem.Fortress fort = FindOwnedFortress(world, sq);
        var group = _squadGroup.GetValueOrDefault(sq.Id);

        // Secret diplomacy / collusion meeting override: let WorldEventSystem guide the meeting & coin exchange cleanly
        if (world.WorldEvents != null && world.WorldEvents.IsSquadInCollusion(sq.Id))
            return;

        if (sq.IsDeserter || sq.IsSentry || sq.ChaseDeserterSquadId >= 0)
            return;

        bool isNight = world.EnvClock != null && world.EnvClock.IsNight();
        bool isFog = world.EnvClock != null && world.EnvClock.WeatherState == (int)WorldClock.Weather.Fog;

        // Phase 4 Night Camp Sleep & Dawn Wake for AI armies
        if (sq.IsSleeping)
        {
            if (!isNight || sq.SanityAvg >= 92.0f || sq.AiTarget >= 0 || sq.EnemyWithinMelee || sq.EnemyWithinRanged)
                FieldOrders.WakeFromSleep(world, sq, panicked: false);
            else
                return;
        }
        else if (isNight && fort == null && sq.Faction != FactionDefs.Bandit
                 && sq.AiTarget < 0 && !sq.EnemyWithinMelee && !sq.EnemyWithinRanged
                 && sq.SanityAvg < 62.0f && (group == null || !group.HasAlert))
        {
            FieldOrders.StartCampSleep(world, sq, spawnSentry: true);
            return;
        }

        // Phase 4 Blackwind Bandits perform Night / Fog stealth raids!
        if (sq.Faction == FactionDefs.Bandit && (isNight || isFog))
        {
            if (sq.AiTarget >= 0 && sq.AiLastSeen.IsFinite() && center.DistanceTo(sq.AiLastSeen) > SanitySystem.NightRaidAmbushTriggerDistM)
                sq.TacticalRole = SquadTacticalRole.NightRaid;
        }
        else if (sq.IsNightRaiding && !isNight && !isFog)
        {
            sq.TacticalRole = SquadTacticalRole.Standard;
        }

        // =========================================================================
        // LAYER 0: Committed States (Rearguard / Flee-Report / Archer Evade)
        // Strict lock prevents flee/attack oscillation & guarantees clean delivery!
        // =========================================================================
        if (_rearguardIds.Contains(sq.Id))
        {
            ExecuteRearguard(world, sq, center, issueMove);
            return;
        }
        if (fort == null && _fleePlans.ContainsKey(sq.Id))
        {
            if (StepCommittedFlee(world, sq, group, center, now))
                return;
        }

        if (fort == null && now < sq.RegroupUntil) return;
        if (sq.AiState == StateRegroup) { FieldOrders.Halt(world, sq); sq.AiState = StateGuard; }

        // =========================================================================
        // LAYER 1: Survival & Hard-Counters (ALL unit types!)
        //   1A: Outnumbered Retreat + Alert (+ Infantry Rearguard Detachment)
        //   1B: Archer Anti-Cavalry Evasion (Forest / Mountain / Infantry Screen)
        // =========================================================================
        if (fort == null && sq.AiTarget >= 0)
        {
            if (TryOutnumberedFleeAndAlert(world, sq, group, center, now))
                return;
        }

        // Faction-specific grand strategy layer (distinct personalities instead of blind brawling!)
        if (fort == null && sq.Faction == FactionDefs.Militia)
        {
            // Militia prioritize defending nearby villages under Bandit raid, and avoid chasing far from home
            if (sq.AiTarget < 0 && world.Villages != null)
            {
                foreach (var v in world.Villages.Villages)
                {
                    if (v.State == VillageState.UnderRaid && center.DistanceSquaredTo(v.Center) <= 135.0f * 135.0f)
                    {
                        sq.AiState = StateScreen;
                        issueMove(world, sq, v.Center, (v.Center - center).Angle());
                        return;
                    }
                }
            }
            if (sq.AiHome.IsFinite() && center.DistanceSquaredTo(sq.AiHome) > 48.0f * 48.0f && sq.AiTarget >= 0)
            {
                var tPos = sq.AiContacts.GetValueOrDefault(sq.AiTarget, Vector2.Inf);
                if (tPos.IsFinite() && tPos.DistanceSquaredTo(sq.AiHome) > 54.0f * 54.0f)
                {
                    sq.AiState = StateGuard;
                    issueMove(world, sq, sq.AiHome, (tPos - sq.AiHome).Angle());
                    return;
                }
            }
        }
        else if (fort == null && sq.Faction == FactionDefs.Warlord && sq.AiTarget >= 0 && group != null)
        {
            // Warlord Opportunism ("坐山观虎斗"): if the spotted hostile target is already locked in combat with a third faction
            // and still relatively strong, hold high ground / flank at 28-38m waiting to harvest the weakened survivor!
            var tgtSq = world.GetSquad(sq.AiTarget);
            if (tgtSq != null && tgtSq.StaminaAvg >= 48.0f && world.GetSquadAliveCount(tgtSq.Id) > 8)
            {
                bool fightingThirdParty = false;
                var k = world.Kernel;
                foreach (int sid in tgtSq.SoldierIds)
                {
                    if (k.AliveArr[sid] == 0) continue;
                    int eid = k.EngagedIdArr[sid];
                    if ((uint)eid < (uint)k.SoldierCount && k.AliveArr[eid] != 0 && k.FactionArr[eid] != sq.Faction)
                    {
                        fightingThirdParty = true;
                        break;
                    }
                }
                if (fightingThirdParty && group.TotalAllies < group.TotalVisibleEnemies * 1.45f)
                {
                    var tPos = sq.AiContacts.GetValueOrDefault(sq.AiTarget, tgtSq.AnchorPos);
                    float dToTgt = center.DistanceTo(tPos);
                    if (dToTgt > 18.0f)
                    {
                        var away = (center - tPos).Normalized();
                        var perch = FindBestTerrainPoint(world, tPos + away * 30.0f, -away, 8.0f, center, preferHigh: true, preferCover: true);
                        sq.AiState = StateAmbushWait;
                        if (perch.IsFinite() && center.DistanceSquaredTo(perch) > 16.0f)
                            issueMove(world, sq, perch, (tPos - perch).Angle());
                        else
                        {
                            sq.TargetFacing = (tPos - center).Angle();
                            sq.FinalFacing = sq.TargetFacing;
                        }
                        return;
                    }
                }
            }
        }

        if (sq.AiTarget < 0)
        {
            if (fort == null && group != null && group.HasAlert && group.AlertEnemyPos.IsFinite())
            {
                ExecuteAlertedPrep(world, sq, group, center, group.AlertEnemyPos, issueMove);
                return;
            }
            if (fort == null && group != null && group.Op != StrategicOp.None && group.OpGoal.IsFinite())
            {
                ExecuteStrategicOp(world, sq, group, center, issueMove);
                return;
            }
            if (sq.AiLastSeen != Vector2.Inf && fort == null && now - sq.AiSeenTime < VisionDefs.AiRecentDamageMemory)
            {
                sq.AiState = StateSearch;
                issueMove(world, sq, sq.AiLastSeen, (sq.AiLastSeen - center).Angle());
            }
            else if (fort == null && sq.Patrol) patrol(world, sq, now);
            else if (sq.AiState != StateGuard) { sq.AiState = StateGuard; FieldOrders.Halt(world, sq); }
            return;
        }

        // General Personality Pursuit & Leash Discipline:
        // - Cautious (慎守): never chase beyond 24m from AiHome; return to hold high ground / post!
        // - Reckless (悍勇): relentlessly pursue bait/enemies up to 115m away, ignoring cautious regroup!
        var groupTrait = group?.GroupTrait ?? GeneralSystem.GeneralTrait.Balanced;
        if (fort == null && groupTrait == GeneralSystem.GeneralTrait.Cautious && sq.AiTarget >= 0 && sq.AiHome.IsFinite())
        {
            var tPos = sq.AiContacts.GetValueOrDefault(sq.AiTarget, sq.AiLastSeen);
            if (tPos.IsFinite() && tPos.DistanceSquaredTo(sq.AiHome) > 26.0f * 26.0f && center.DistanceSquaredTo(sq.AiHome) > 16.0f * 16.0f)
            {
                sq.AiState = StateGuard;
                issueMove(world, sq, sq.AiHome, (tPos - sq.AiHome).Angle());
                return;
            }
        }

        // Only run legacy per-squad regroup if the entire TacticalGroup is genuinely outnumbered
        // (Reckless generals ignore normal caution unless hopelessly outnumbered > 3.5x!)
        float regroupRatio = groupTrait == GeneralSystem.GeneralTrait.Reckless ? 3.5f : 1.60f;
        bool groupOutnumbered = group == null || group.TotalVisibleEnemies > Math.Max(12, (int)(group.TotalAllies * regroupRatio));
        if (fort == null && groupOutnumbered && tryRegroup(world, sq, center, active, now)) return;

        var target = sq.AiLastSeen;
        var delta = target - center;
        float dist = delta.Length();
        float facing = dist > 0.01f ? delta.Angle() : sq.AnchorFacing;
        bool ranged = FieldOrders.ConfigureRange(world, sq, center, target);

        // =========================================================================
        // LAYER 2: Fortress Garrison Defense
        // =========================================================================
        if (fort != null)
        {
            if (DecideFortressDefense(world, sq, fort, group, groupTrait, center, ranged, now, ref target, ref facing, issueMove))
                return;
        }

        // Universal reachability, hostile fortress siege, and anti-stuck recovery
        bool isMounted = sq.UnitType == UnitDefs.Cavalry;
        if (TryRecoverStuckOrUnreachable(world, sq, group, center, ref target, ref dist, ref facing, ranged, isMounted, now, issueMove))
            return;

        // Reckless relentless charge: when a Reckless general's melee/cav sees an enemy within 115m,
        // charge directly after the target (making canyon ambushes & lure-out-of-castle traps work!)
        if (fort == null && groupTrait == GeneralSystem.GeneralTrait.Reckless && !ranged && dist <= 115.0f)
        {
            sq.AiState = StateAssault;
            issueMove(world, sq, target, facing);
            return;
        }

        // 1B: Archer Anti-Cavalry Evasion (never trade on open flat ground with charging cavalry!)
        if (fort == null && ranged && TryArcherEvadeCavalry(world, sq, group, center, now))
            return;

        // 1D: Infantry Anti-Cavalry Brace (halt & face charging cavalry to reflect 55% charge damage!)
        if (fort == null && !ranged && sq.UnitType == UnitDefs.Infantry && TryInfantryBraceAgainstCharge(world, sq, group, center, now))
            return;

        // =========================================================================
        // LAYER 3: Multi-Variant Non-Rigid Playbooks (Forest/Gorge/Hilltop/Bait/Ford)
        // =========================================================================
        if (fort == null && group != null && group.Playbook != Playbook.Standard)
        {
            if (TryExecutePlaybook(world, sq, group, center, target, dist, facing, ranged, now, issueMove))
                return;
        }

        // =========================================================================
        // LAYER 4: Universal Combined Arms
        // =========================================================================
        if (ranged)
        {
            DecideArcher(world, sq, group, center, target, dist, facing, now, issueMove);
            return;
        }
        if (sq.UnitType == UnitDefs.Cavalry)
        {
            DecideCavalry(world, sq, group, center, target, dist, facing, now, issueMove);
            return;
        }
        DecideInfantry(world, sq, group, center, target, dist, facing, now, issueMove);
    }

    // -------------------------------------------------------------------------
    // LAYER 0 & 1A: Conflict-Free Flee + Alert + Infantry Rearguard Split
    // -------------------------------------------------------------------------
    private bool StepCommittedFlee(BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, float now)
    {
        var plan = _fleePlans[sq.Id];

        // Refresh alert & keep waking nearby main army while fleeing
        if (!plan.IsArcherEvade)
        {
            BroadcastAlertAndWakeAllies(world, plan.ThreatOrigin, center, sq.Id, now);
            // Suppress search memory while fleeing so we NEVER turn back toward the enemy!
            sq.AiLastSeen = Vector2.Inf;
            sq.AiTarget = -1;
        }

        // Check if we safely reached a larger friendly main army
        bool reachedMainArmy = false;
        if (plan.TargetGroupAnchorId >= 0)
        {
            for (int i = 0; i < _groups.Count; i++)
            {
                var og = _groups[i];
                if (og.AnchorSquadId == plan.TargetGroupAnchorId && center.DistanceTo(og.GroupCenter) <= 14.0f)
                {
                    reachedMainArmy = true;
                    break;
                }
            }
        }

        // Check nearest enemy distance
        float nearestEnemyDist = float.PositiveInfinity;
        foreach (var epos in sq.AiContacts.Values)
            nearestEnemyDist = MathF.Min(nearestEnemyDist, center.DistanceTo(epos));

        bool reachedGoal = center.DistanceTo(plan.UltimateGoal) <= 8.0f;
        bool expired = now >= plan.Until;

        // Archer evade completes cleanly once inside forest, on high ground, or timer expires
        if (plan.IsArcherEvade && (reachedGoal || expired || world.Terrain.IsInForest(center)))
        {
            _fleePlans.Remove(sq.Id);
            _evadeCooldown[sq.Id] = now + 5.0f;
            sq.ForceMarch = false;
            sq.Sprint = false;
            FieldOrders.Halt(world, sq);
            sq.AiState = StateVolley;
            return false; // immediately resume firing from safety!
        }

        // Scout/army reaches friendly main army: decelerate smoothly & catch breath beside main force
        if (!plan.IsArcherEvade && reachedMainArmy)
        {
            sq.ForceMarch = false;
            sq.Sprint = false;
            sq.TargetPos = sq.AnchorPos;
            sq.PathWaypoints = Array.Empty<Vector2>();
            sq.PathIndex = 0;
            sq.UseFlowMarch = false;
            sq.FlowField = null;
            sq.HasLongGoal = false;
            sq.AiState = StateAmbushWait;
            if (expired && sq.StaminaAvg >= 65.0f)
                _fleePlans.Remove(sq.Id);
            return true;
        }

        // Scout/army flee completes when timer expired & safely distanced (>50m);
        // if arrived at rally point early (e.g. via sprint), hold & catch breath until commit expires.
        if (!plan.IsArcherEvade && ((expired && nearestEnemyDist > 50.0f) || (reachedGoal && nearestEnemyDist > 42.0f)))
        {
            sq.ForceMarch = false;
            sq.Sprint = false;
            sq.TargetPos = sq.AnchorPos;
            sq.PathWaypoints = Array.Empty<Vector2>();
            sq.PathIndex = 0;
            sq.UseFlowMarch = false;
            sq.FlowField = null;
            sq.HasLongGoal = false;
            sq.AiState = StateAmbushWait;
            if (expired)
                _fleePlans.Remove(sq.Id);
            return true;
        }

        // If still threatened after timer expired, extend flee commit smoothly instead of turning around!
        if (!plan.IsArcherEvade && expired && nearestEnemyDist <= 50.0f)
        {
            var away = (center - plan.ThreatOrigin);
            var awayDir = away.LengthSquared() > 0.01f ? away.Normalized() : Vector2.Right;
            plan.UltimateGoal = center + awayDir * 38.0f;
            plan.Until = now + 4.5f;
        }

        // Anti-stuck check: if stuck for > 2.0s while fleeing, veer +/-50 deg to avoid obstacle/edge lock
        if (center.DistanceSquaredTo(plan.LastCheckPos) > 2.25f)
        {
            plan.LastCheckPos = center;
            plan.LastProgressTime = now;
        }
        else if (now - plan.LastProgressTime > 2.0f || sq.RouteFailed)
        {
            var away = (plan.UltimateGoal - center);
            var dir = away.LengthSquared() > 0.01f ? away.Normalized() : (center - plan.ThreatOrigin).Normalized();
            float turn = ((sq.Id + (int)now) & 1) == 0 ? 0.85f : -0.85f;
            var alt = FindBestTerrainPoint(world, center + dir.Rotated(turn) * 28.0f, dir.Rotated(turn), 8.0f, center, preferHigh: true, preferCover: true);
            if (alt.IsFinite()) plan.UltimateGoal = alt;
            plan.LastProgressTime = now;
        }

        _fleePlans[sq.Id] = plan;

        // Always clamp step inside NavGrid so pathing NEVER fails at window boundary
        bool isMountedFlee = sq.UnitType == UnitDefs.Cavalry;
        var stepGoal = ClampInsideNav(world, center, plan.UltimateGoal, isMountedFlee);
        if (!stepGoal.IsFinite())
        {
            var awayDir = (center - plan.ThreatOrigin).Normalized();
            stepGoal = FindBestTerrainPoint(world, center + awayDir * 24.0f, awayDir, 10.0f, center, preferHigh: true, preferCover: true, isMounted: isMountedFlee);
        }
        if (stepGoal.IsFinite())
        {
            sq.AiState = plan.IsArcherEvade ? StateArcherEvade : StateScoutFlee;
            bool wantSprint = nearestEnemyDist <= 34.0f && (sq.Sprint ? sq.StaminaAvg >= 12.0f : sq.StaminaAvg >= 28.0f);
            if (sq.TargetPos.DistanceSquaredTo(stepGoal) > 9.0f || sq.PathIndex >= sq.PathWaypoints.Length || !sq.ForceMarch || sq.Sprint != wantSprint)
                world.IssueSquadMoveOrder(sq.Id, stepGoal, (stepGoal - center).Angle(), forceMarch: true, sprint: wantSprint);
        }
        return true;
    }

    private bool TryOutnumberedFleeAndAlert(BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, float now)
    {
        int myAlive = world.GetSquadAliveCount(sq.Id);
        if (myAlive <= 0) return false;

        // Only small/medium detached forces flee & report; full main armies stand and execute playbooks
        int localRed = group != null ? group.TotalAllies : myAlive;
        if (localRed >= 42) return false;

        int localBlue = 0;
        Vector2 blueSum = Vector2.Zero;
        int blueCnt = 0;
        float detSq = OutnumberedDetectRadiusM * OutnumberedDetectRadiusM;
        foreach (var (eid, epos) in sq.AiContacts)
        {
            if (center.DistanceSquaredTo(epos) <= detSq)
            {
                localBlue += world.GetSquadAliveCount(eid);
                blueSum += epos;
                blueCnt++;
            }
        }
        if (blueCnt == 0 || localBlue < 20 || localBlue <= localRed * 1.50f) return false;

        Vector2 threatCenter = blueSum / blueCnt;
        BroadcastAlertAndWakeAllies(world, threatCenter, center, sq.Id, now);

        // Slow units (Infantry / Mixed) with enough soldiers detach a small Rearguard (25%-30%) to tie down pursuers!
        bool isFast = sq.UnitType == UnitDefs.Cavalry;
        if (!isFast && sq.UnitType != UnitDefs.Archer && myAlive >= 16 && !_hasSplitRearguard.Contains(sq.Id))
        {
            DetachRearguardSquad(world, sq, threatCenter);
            _hasSplitRearguard.Add(sq.Id);
        }

        // Find nearest larger allied main army (within 180m) to run to and warn
        Vector2 rallyDest = Vector2.Inf;
        int targetGroupAnchor = -1;
        float bestAllyDistSq = AlertBroadcastRadiusM * AlertBroadcastRadiusM;
        for (int i = 0; i < _groups.Count; i++)
        {
            var og = _groups[i];
            if (og == group || og.TotalAllies < 24 || !world.Diplomacy.IsFriendly(sq.Faction, og.Faction)) continue;
            float dSq = center.DistanceSquaredTo(og.GroupCenter);
            if (dSq < bestAllyDistSq)
            {
                bestAllyDistSq = dSq;
                rallyDest = og.GroupCenter;
                targetGroupAnchor = og.AnchorSquadId;
            }
        }

        var away = (center - threatCenter);
        var awayDir = away.LengthSquared() > 0.01f ? away.Normalized() : Vector2.Right;
        if (!rallyDest.IsFinite() || (rallyDest - center).Dot(awayDir) < -0.35f * center.DistanceTo(rallyDest))
        {
            targetGroupAnchor = -1;
            var rawEscape = center + awayDir * (isFast ? 48.0f : 34.0f);
            rallyDest = FindBestTerrainPoint(world, rawEscape, awayDir, 12.0f, center, preferHigh: true, preferCover: true);
            if (!rallyDest.IsFinite()) rallyDest = ClampInsideNav(world, center, rawEscape);
        }
        if (!rallyDest.IsFinite()) return false;

        float commitSec = isFast ? FleeCommitSecFast : FleeCommitSecSlow;
        _fleePlans[sq.Id] = new FleeCommit
        {
            UltimateGoal = rallyDest,
            ThreatOrigin = threatCenter,
            LastCheckPos = center,
            LastProgressTime = now,
            Until = now + commitSec,
            TargetGroupAnchorId = targetGroupAnchor,
            IsArcherEvade = false,
        };

        // Immediately clear attack memory so SteeringKernel/Search never drags them back
        sq.AiLastSeen = Vector2.Inf;
        sq.AiTarget = -1;
        sq.AiState = StateScoutFlee;

        var stepGoal = ClampInsideNav(world, center, rallyDest);
        if (stepGoal.IsFinite())
            world.IssueSquadMoveOrder(sq.Id, stepGoal, (stepGoal - center).Angle(), forceMarch: true, sprint: sq.StaminaAvg >= 28.0f);
        return true;
    }

    private void DetachRearguardSquad(BattleWorld world, Squad sq, Vector2 threatCenter)
    {
        var k = world.Kernel;
        var gen = world.Generals.GetSquadGeneral(sq);
        int genSid = (gen != null && gen.Alive) ? gen.SoldierId : -1;

        var candidates = new List<(int sid, float distSq)>(sq.SoldierIds.Count);
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] == 0 || sid == genSid) continue;
            float dSq = new Vector2(k.PosXArr[sid], k.PosYArr[sid]).DistanceSquaredTo(threatCenter);
            candidates.Add((sid, dSq));
        }
        if (candidates.Count < 10) return;
        candidates.Sort((a, b) => a.distSq.CompareTo(b.distSq));

        int rearCount = Math.Clamp((int)MathF.Round(candidates.Count * 0.28f), 5, 9);
        var rearIds = new List<int>(rearCount);
        for (int i = 0; i < rearCount; i++) rearIds.Add(candidates[i].sid);

        var facing = (threatCenter - sq.AnchorPos).Angle();
        int rgId = world.DetachSoldiersToNewSquad(rearIds, threatCenter, facing, hasMoveOrder: true, rallyMode: false);
        if (rgId >= 0 && rgId != sq.Id)
        {
            var rgSq = world.GetSquad(rgId);
            if (rgSq != null)
            {
                rgSq.AiHome = rgSq.AnchorPos;
                rgSq.SimActive = true;
                rgSq.AiState = StateRearguard;
                _rearguardIds.Add(rgId);
            }
        }
    }

    private static void ExecuteRearguard(BattleWorld world, Squad sq, Vector2 center, Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        sq.AiState = StateRearguard;
        Vector2 bestEnemy = Vector2.Inf;
        float bestScore = float.PositiveInfinity;
        foreach (var (eid, epos) in sq.AiContacts)
        {
            float d = center.DistanceTo(epos);
            var esq = world.GetSquad(eid);
            // Prioritize tying down enemy cavalry pursuing our retreating main body!
            float score = d - (esq != null && esq.UnitType == UnitDefs.Cavalry ? 10.0f : 0.0f);
            if (score < bestScore) { bestScore = score; bestEnemy = epos; }
        }
        if (!bestEnemy.IsFinite()) bestEnemy = sq.AiLastSeen;
        if (bestEnemy.IsFinite() && FieldGoal(world, bestEnemy, center, sq.UnitType == UnitDefs.Cavalry))
            issueMove(world, sq, bestEnemy, (bestEnemy - center).Angle());
    }

    private void BroadcastAlertAndWakeAllies(BattleWorld world, Vector2 enemyPos, Vector2 reporterPos, int reporterSquadId, float now)
    {
        bool updated = false;
        for (int i = 0; i < _alerts.Count; i++)
        {
            if (_alerts[i].ReporterSquadId == reporterSquadId)
            {
                _alerts[i] = new ScoutAlert
                {
                    EnemyPos = enemyPos,
                    ReporterPos = reporterPos,
                    Expiry = now + AlertDurationSec,
                    ReporterSquadId = reporterSquadId,
                    Faction = world.GetSquad(reporterSquadId)?.Faction ?? FactionDefs.Imperial,
                };
                updated = true;
                break;
            }
        }
        int repFac = world.GetSquad(reporterSquadId)?.Faction ?? FactionDefs.Imperial;
        if (!updated)
        {
            _alerts.Add(new ScoutAlert
            {
                EnemyPos = enemyPos,
                ReporterPos = reporterPos,
                Expiry = now + AlertDurationSec,
                ReporterSquadId = reporterSquadId,
                Faction = repFac,
            });
        }

        // Wake dormant nearby same-faction forces so they can actually receive the alert & organize ambush/defense
        float wakeSq = AlertWakeRadiusM * AlertWakeRadiusM;
        foreach (var other in world.Squads)
        {
            if (world.Diplomacy.IsFriendly(repFac, other.Faction) && other.Faction != FactionDefs.Player
                && !other.SimActive && other.AnchorPos.DistanceSquaredTo(reporterPos) <= wakeSq)
                other.SimActive = true;
        }
    }

    // -------------------------------------------------------------------------
    // LAYER 1B & 1D: Archer Anti-Cavalry Evasion & Infantry Anti-Cavalry Brace
    // -------------------------------------------------------------------------
    private bool TryArcherEvadeCavalry(BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, float now)
    {
        if (now < _evadeCooldown.GetValueOrDefault(sq.Id, -100.0f)) return false;

        // Find closest UNENGAGED threatening enemy cavalry within 46m
        Vector2 cavPos = Vector2.Inf;
        float cavDist = ArcherCavThreatRadiusM;
        var contacts = group != null ? group.SharedContacts : sq.AiContacts;
        var k = world.Kernel;
        foreach (var (eid, epos) in contacts)
        {
            var esq = world.GetSquad(eid);
            if (esq == null || esq.UnitType != UnitDefs.Cavalry) continue;
            float d = center.DistanceTo(epos);
            if (d >= cavDist) continue;

            // Ignore cavalry already pinned down in melee by our infantry (shoot them instead of running!)
            int aliveC = 0, engagedC = 0;
            foreach (int sid in esq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                aliveC++;
                if (k.StateArr[sid] == 2) engagedC++;
            }
            if (aliveC > 0 && engagedC * 3 >= aliveC) continue;
            bool pinnedByInf = false;
            if (group != null)
            {
                foreach (var inf in group.Infantry)
                    if (inf.AnchorPos.DistanceSquaredTo(epos) <= 7.5f * 7.5f) { pinnedByInf = true; break; }
            }
            if (pinnedByInf) continue;

            cavDist = d;
            cavPos = epos;
        }
        if (!cavPos.IsFinite()) return false;

        // Already safe inside forest or on a high hill (> 2.2m above cavalry)? Stay and shoot!
        float myH = world.Terrain.GetHeight(center);
        float cavH = world.Terrain.GetHeight(cavPos);
        if (world.Terrain.IsInForest(center) || myH >= cavH + 2.2f) return false;

        // Already screened by friendly infantry positioned between us and the cavalry? Stay and shoot!
        if (group != null)
        {
            var toCav = (cavPos - center).Normalized();
            foreach (var inf in group.Infantry)
            {
                float dInf = center.DistanceTo(inf.AnchorPos);
                if (dInf <= 14.0f && (inf.AnchorPos - center).Normalized().Dot(toCav) > 0.35f)
                    return false;
            }
        }

        // Search 40m radius for best anti-cavalry sanctuary: Forest > High Mountain > Behind Friendly Infantry
        var awayDir = (center - cavPos).Normalized();
        bool riverFrozen = world.EnvClock != null && world.EnvClock.IsRiverFrozen();
        Vector2 bestSpot = Vector2.Inf;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < 10; i++)
        {
            float ang = i * (Mathf.Tau / 10.0f);
            for (float r = 12.0f; r <= 38.0f; r += 13.0f)
            {
                var p = center + Vector2.FromAngle(ang) * r;
                if (!FieldGoal(world, p, center, isMounted: false)) continue;
                if (p.DistanceTo(cavPos) < cavDist * 0.85f) continue; // don't run toward cavalry

                float score = (p - center).Normalized().Dot(awayDir) * 2.5f - r * 0.06f;
                if (world.Terrain.IsInForest(p)) score += 9.5f;
                float dh = world.Terrain.GetHeight(p) - cavH;
                if (dh >= 2.0f) score += Math.Clamp(dh * 2.4f, 0.0f, 12.0f);
                if (!riverFrozen)
                {
                    float wd = world.Terrain.GetWaterDepth(p);
                    if (wd > TerrainField.DeepWaterDepth) score -= 24.0f;
                    else if (wd > TerrainField.ShallowWaterMin) score -= 8.0f;
                }

                if (group != null)
                {
                    foreach (var inf in group.Infantry)
                    {
                        if (p.DistanceTo(inf.AnchorPos) <= 13.0f && p.DistanceTo(cavPos) > inf.AnchorPos.DistanceTo(cavPos) + 3.0f)
                        { score += 6.5f; break; }
                    }
                }

                if (score > bestScore) { bestScore = score; bestSpot = p; }
            }
        }

        if (!bestSpot.IsFinite() || bestSpot.DistanceSquaredTo(center) < 16.0f) return false;

        _fleePlans[sq.Id] = new FleeCommit
        {
            UltimateGoal = bestSpot,
            ThreatOrigin = cavPos,
            LastCheckPos = center,
            LastProgressTime = now,
            Until = now + EvadeCommitSec,
            TargetGroupAnchorId = -1,
            IsArcherEvade = true,
        };
        sq.AiState = StateArcherEvade;
        world.IssueSquadMoveOrder(sq.Id, bestSpot, (bestSpot - center).Angle(), forceMarch: true, sprint: sq.StaminaAvg >= 25.0f);
        return true;
    }

    private bool TryInfantryBraceAgainstCharge(BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, float now)
    {
        var contacts = group != null ? group.SharedContacts : sq.AiContacts;
        var k = world.Kernel;
        bool braceLocked = now < _braceCommitUntil.GetValueOrDefault(sq.Id, -100.0f);
        Vector2 nearestCav = Vector2.Inf;
        float nearestCavDist = 23.0f;

        foreach (var (eid, epos) in contacts)
        {
            var esq = world.GetSquad(eid);
            if (esq == null || esq.UnitType != UnitDefs.Cavalry) continue;
            float d = center.DistanceTo(epos);
            if (d > 22.0f || d < 3.5f) continue;
            if (d < nearestCavDist) { nearestCavDist = d; nearestCav = epos; }

            Vector2 cavVel = Vector2.Zero;
            int cnt = 0;
            foreach (int sid in esq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                cavVel += new Vector2(k.VelXArr[sid], k.VelYArr[sid]);
                cnt++;
            }
            if (cnt == 0) continue;
            cavVel /= cnt;
            if (cavVel.LengthSquared() < 20.0f) continue;
            var toMe = (center - epos).Normalized();
            if (cavVel.Normalized().Dot(toMe) > 0.55f)
            {
                _braceCommitUntil[sq.Id] = now + 2.2f;
                if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
                float faceCav = (epos - center).Angle();
                sq.AiState = StateBrace;
                sq.TargetFacing = faceCav;
                sq.FinalFacing = faceCav;
                return true;
            }
        }

        // Hold committed brace for 2.2s while cavalry remains within 22m so slight speed dips never break brace!
        if (braceLocked && nearestCav.IsFinite())
        {
            if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
            float faceCav = (nearestCav - center).Angle();
            sq.AiState = StateBrace;
            sq.TargetFacing = faceCav;
            sq.FinalFacing = faceCav;
            return true;
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // LAYER 2, 3, 4: Alerted Prep, Playbooks, Fortress, Universal Combined Arms
    // -------------------------------------------------------------------------
    private static void ExecuteStrategicOp(
        BattleWorld world, Squad sq, TacticalGroup group, Vector2 center,
        Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        Vector2 threat = group.OpThreatPos.IsFinite() ? group.OpThreatPos : group.OpGoal;
        var toThreat = (threat - group.OpGoal);
        var faceDir = toThreat.LengthSquared() > 0.01f ? toThreat.Normalized() : (threat - center).Normalized();
        float faceAng = faceDir.Angle();
        var side = faceDir.Orthogonal() * group.FlankParity;

        // Arrange marching/ambush roles around the operational goal (Infantry front, Archers rear, Cavalry flank)
        Vector2 roleOffset = Vector2.Zero;
        if (group.Op == StrategicOp.RouteAmbush)
        {
            if (sq.UnitType == UnitDefs.Archer) roleOffset = -faceDir * 10.0f;
            else if (sq.UnitType == UnitDefs.Cavalry) roleOffset = side * 16.0f - faceDir * 4.0f;
            else
            {
                int idx = Math.Max(0, group.Infantry.IndexOf(sq));
                roleOffset = side * ((idx & 1) == 0 ? 5.0f : -5.0f);
            }
        }
        else if (group.Op == StrategicOp.ProactiveAssault)
        {
            if (sq.UnitType == UnitDefs.Archer) roleOffset = -faceDir * 14.0f;
            else if (sq.UnitType == UnitDefs.Cavalry) roleOffset = side * 18.0f;
            else
            {
                int idx = Math.Max(0, group.Infantry.IndexOf(sq));
                roleOffset = side * ((idx & 1) == 0 ? 7.0f : -7.0f);
            }
        }

        bool isMountedOp = sq.UnitType == UnitDefs.Cavalry;
        Vector2 desired = group.OpGoal + roleOffset;
        Vector2 stepGoal = ClampInsideNav(world, center, desired, isMountedOp);
        if (!stepGoal.IsFinite())
            stepGoal = FindBestTerrainPoint(world, center.MoveToward(desired, 22.0f), (desired - center).Normalized(), 8.0f, center,
                preferHigh: sq.UnitType == UnitDefs.Archer, preferCover: group.Op == StrategicOp.RouteAmbush, isMounted: isMountedOp);
        if (!stepGoal.IsFinite()) return;

        // If already in ambush position along the player's future route, wait quietly facing the approach!
        if (group.Op == StrategicOp.RouteAmbush && center.DistanceTo(stepGoal) <= 7.0f)
        {
            if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
            sq.AiState = StateAmbushIntercept;
            sq.TargetFacing = faceAng;
            sq.FinalFacing = faceAng;
            return;
        }

        sq.AiState = group.Op == StrategicOp.RendezvousLinkUp
            ? StateRallyJoin
            : (group.Op == StrategicOp.RouteAmbush ? StateAmbushIntercept : StateProactiveMarch);
        issueMove(world, sq, stepGoal, (stepGoal - center).LengthSquared() > 9.0f ? (stepGoal - center).Angle() : faceAng);
    }

    private static void ExecuteAlertedPrep(
        BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, Vector2 threatPos,
        Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        float facing = (threatPos - center).Angle();
        var toThreat = (threatPos - group.GroupCenter);
        var dir = toThreat.LengthSquared() > 0.01f ? toThreat.Normalized() : Vector2.Right;
        var side = dir.Orthogonal() * group.FlankParity;

        if (group.Playbook == Playbook.ForestAmbush && group.AmbushAnchor.IsFinite())
        {
            Vector2 hidePt = sq.UnitType == UnitDefs.Cavalry
                ? group.AmbushAnchor + side * 14.0f
                : group.AmbushAnchor - dir * (sq.UnitType == UnitDefs.Archer ? 6.0f : 1.0f);
            var pt = FindBestTerrainPoint(world, hidePt, dir, 6.0f, center, preferHigh: sq.UnitType == UnitDefs.Archer, preferCover: true);
            if (pt.IsFinite()) { sq.AiState = StateAmbushWait; issueMove(world, sq, pt, facing); return; }
        }
        else if (group.Playbook == Playbook.HilltopCavCharge && sq.UnitType == UnitDefs.Cavalry && group.HilltopAnchor.IsFinite())
        {
            sq.AiState = StateHilltopStage;
            issueMove(world, sq, group.HilltopAnchor, facing);
            return;
        }
        else if (group.Playbook == Playbook.GorgeCrossfire && group.Landform != null && sq.UnitType == UnitDefs.Archer)
        {
            var rimPt = ComputeGorgeRimPoint(world, group, sq, threatPos);
            if (rimPt.IsFinite()) { sq.AiState = StateAmbushWait; issueMove(world, sq, rimPt, facing); return; }
        }

        var prepPt = FindBestTerrainPoint(world, center, dir, 9.0f, center,
            preferHigh: sq.UnitType == UnitDefs.Archer || sq.UnitType == UnitDefs.Infantry,
            preferCover: sq.UnitType == UnitDefs.Cavalry || sq.UnitType == UnitDefs.Archer);
        if (prepPt.IsFinite() && prepPt.DistanceSquaredTo(center) > 6.0f)
        {
            sq.AiState = StateAmbushWait;
            issueMove(world, sq, prepPt, facing);
        }
        else
        {
            sq.AiState = StateGuard;
            sq.TargetFacing = facing;
            sq.FinalFacing = facing;
        }
    }

    private bool TryExecutePlaybook(
        BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, Vector2 target, float dist, float facing, bool ranged, float now,
        Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        switch (group.Playbook)
        {
            case Playbook.ForestAmbush:
                if (!group.AmbushSprung && group.AmbushAnchor.IsFinite() && dist > 22.0f)
                {
                    var dir = (target - group.AmbushAnchor).Normalized();
                    var side = dir.Orthogonal() * group.FlankParity;
                    var rawPos = sq.UnitType == UnitDefs.Cavalry
                        ? group.AmbushAnchor + side * 14.0f
                        : group.AmbushAnchor - dir * (ranged ? 6.0f : 1.0f);
                    var pt = FindBestTerrainPoint(world, rawPos, dir, 6.0f, center, preferHigh: ranged, preferCover: true);
                    if (pt.IsFinite())
                    {
                        sq.AiState = StateAmbushWait;
                        issueMove(world, sq, pt, (target - pt).Angle());
                        return true;
                    }
                }
                return false;

            case Playbook.GorgeCrossfire:
                if (group.Landform != null)
                {
                    if (ranged)
                    {
                        var rimPt = ComputeGorgeRimPoint(world, group, sq, target);
                        if (rimPt.IsFinite() && rimPt.DistanceTo(target) <= 44.0f && dist > ArcherKiteRadiusM)
                        {
                            sq.AiState = rimPt.DistanceSquaredTo(center) <= 9.0f ? StateVolley : StateScreen;
                            if (rimPt.DistanceSquaredTo(center) > 9.0f) issueMove(world, sq, rimPt, (target - rimPt).Angle());
                            else { sq.TargetFacing = facing; sq.FinalFacing = facing; }
                            return true;
                        }
                    }
                    else if (sq.UnitType == UnitDefs.Infantry && dist > 14.0f && group.Landform.Route.Length > 0)
                    {
                        var throat = group.Landform.Route[group.Landform.Route.Length / 2];
                        var hold = FindBestTerrainPoint(world, throat, (target - throat).Normalized(), 5.0f, center, preferHigh: true, preferCover: false);
                        if (hold.IsFinite())
                        {
                            sq.AiState = StateScreen;
                            issueMove(world, sq, hold, (target - hold).Angle());
                            return true;
                        }
                    }
                }
                return false;

            case Playbook.HilltopCavCharge:
                if (sq.UnitType == UnitDefs.Cavalry && group.HilltopAnchor.IsFinite())
                {
                    float hillH = world.Terrain.GetHeight(group.HilltopAnchor);
                    float targetH = world.Terrain.GetHeight(target);
                    bool readyToCharge = group.AmbushSprung || group.FrontlineEngaged || dist <= 32.0f || group.HilltopAnchor.DistanceTo(target) <= 34.0f;
                    if (!readyToCharge && center.DistanceSquaredTo(group.HilltopAnchor) > 16.0f)
                    {
                        sq.AiState = StateHilltopStage;
                        issueMove(world, sq, group.HilltopAnchor, (target - group.HilltopAnchor).Angle());
                        return true;
                    }
                    if (readyToCharge && hillH > targetH + 1.2f)
                    {
                        sq.AiState = StateDownhillCharge;
                        issueMove(world, sq, target, facing);
                        return true;
                    }
                }
                return false;

            case Playbook.FeignedRetreat:
                if (sq.UnitType == UnitDefs.Cavalry && !group.AmbushSprung && group.Cavalry.Count > 0 && group.Cavalry[0] == sq)
                {
                    bool baitLocked = now < _baitRetreatUntil.GetValueOrDefault(sq.Id, -100.0f);
                    if ((baitLocked || dist < 28.0f) && group.GroupCenter.DistanceTo(target) > 24.0f)
                    {
                        if (!baitLocked) _baitRetreatUntil[sq.Id] = now + 3.5f;
                        var pullDir = (group.GroupCenter - center).Normalized();
                        var retreatPt = FindBestTerrainPoint(world, center + pullDir * 24.0f, pullDir, 6.0f, center, preferHigh: false, preferCover: false);
                        if (retreatPt.IsFinite())
                        {
                            sq.AiState = StateBaitRetreat;
                            issueMove(world, sq, retreatPt, (target - retreatPt).Angle());
                            return true;
                        }
                    }
                }
                return false;

            case Playbook.DoubleEnvelopment:
                if (sq.UnitType == UnitDefs.Infantry && group.Infantry.Count >= 2 && dist > 15.0f && !group.AssaultCommitted)
                {
                    int idx = group.Infantry.IndexOf(sq);
                    var dir = (target - center).Normalized();
                    if (idx == 0)
                    {
                        var pocket = FindBestTerrainPoint(world, center - dir * 5.0f, dir, 4.0f, center, preferHigh: true, preferCover: false);
                        if (pocket.IsFinite()) { sq.AiState = StateScreen; issueMove(world, sq, pocket, facing); return true; }
                    }
                    else
                    {
                        int wingSign = (idx & 1) == 0 ? 1 : -1;
                        var wingPt = FindBestTerrainPoint(world, target + dir.Orthogonal() * (wingSign * 18.0f) - dir * 6.0f, dir, 6.0f, center, preferHigh: false, preferCover: false);
                        if (wingPt.IsFinite()) { sq.AiState = StateFlankArc; issueMove(world, sq, wingPt, (target - wingPt).Angle()); return true; }
                    }
                }
                return false;

            case Playbook.FordCounter:
                if (!ranged && dist > 10.0f)
                {
                    bool riverFrozen = world.EnvClock != null && world.EnvClock.IsRiverFrozen();
                    if (!riverFrozen && !world.Terrain.IsShallowWater(target) && HasWaterBetween(world.Terrain, center, target))
                    {
                        // Hold dry bank edge (both infantry AND cavalry!) instead of wading into shallow water first
                        var bankSpot = FindBestTerrainPoint(world, center, (target - center).Normalized(), 7.0f, center, preferHigh: true, preferCover: false);
                        if (bankSpot.IsFinite() && !world.Terrain.IsShallowWater(bankSpot))
                        {
                            sq.AiState = StateScreen;
                            issueMove(world, sq, bankSpot, facing);
                            return true;
                        }
                    }
                    else if (!riverFrozen && world.Terrain.IsShallowWater(target))
                    {
                        // Enemy is wading across! Slam the water's edge to exploit 1.35x FordDefenderMult!
                        sq.AiState = StateAssault;
                        issueMove(world, sq, target, facing);
                        return true;
                    }
                }
                return false;
        }
        return false;
    }

    private static Vector2 ComputeGorgeRimPoint(BattleWorld world, TacticalGroup group, Squad sq, Vector2 target)
    {
        var site = group.Landform;
        if (site == null) return Vector2.Inf;
        int arcIdx = Math.Max(0, group.Archers.IndexOf(sq));
        float sideSign = (arcIdx & 1) == 0 ? 1.0f : -1.0f;
        var localT = site.Local(target);
        float yOff = Math.Clamp(localT.Y + (group.GroupCenter.DistanceTo(site.World(new Vector2(0, 30))) < group.GroupCenter.DistanceTo(site.World(new Vector2(0, -30))) ? 18.0f : -18.0f), -65.0f, 65.0f);
        var desired = site.World(new Vector2(sideSign * 18.0f, yOff));
        return FindBestTerrainPoint(world, desired, site.Axis, 7.0f, sq.AnchorPos, preferHigh: true, preferCover: false);
    }

    private static FortressSystem.Fortress FindOwnedFortress(BattleWorld world, Squad sq)
    {
        if (world.Fortresses == null) return null;
        foreach (var f in world.Fortresses.Fortresses)
        {
            if (f.OwnerFaction == sq.Faction && (f.GarrisonSquadIds.Contains(sq.Id) || f.ContainsInterior(sq.AiHome)))
                return f;
        }
        return null;
    }

    private static FortressSystem.WallSegment FindBestFortressExit(BattleWorld world, FortressSystem.Fortress fort, Vector2 fromPos)
    {
        if (world?.Fortresses == null || fort == null) return null;
        FortressSystem.WallSegment bestOpen = null;
        float bestOpenSq = float.PositiveInfinity;
        FortressSystem.WallSegment bestGate = null;
        float bestGateSq = float.PositiveInfinity;
        foreach (int segId in fort.WallSegmentIds)
        {
            var seg = world.Fortresses.WallSegments[segId];
            float dSq = fromPos.DistanceSquaredTo(seg.Center);
            if (seg.IsBreached || (seg.Kind == FortressSystem.KindGate && seg.IsGateOpen))
            {
                if (dSq < bestOpenSq) { bestOpenSq = dSq; bestOpen = seg; }
            }
            else if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached)
            {
                if (dSq < bestGateSq) { bestGateSq = dSq; bestGate = seg; }
            }
        }
        return bestOpen ?? bestGate;
    }

    private static FortressSystem.Fortress FindFriendlyFortressContaining(BattleWorld world, int myFaction, Vector2 pos)
    {
        if (world.Fortresses == null || world.Fortresses.IsEmpty()) return null;
        foreach (var f in world.Fortresses.Fortresses)
        {
            if (f.IsCamp) continue;
            if (f.OwnerFaction != myFaction && !world.Diplomacy.IsAllied(f.OwnerFaction, myFaction)) continue;
            if (f.ContainsInterior(pos)) return f;
        }
        return null;
    }

    private static bool DecideFortressDefense(
        BattleWorld world, Squad sq, FortressSystem.Fortress fort, TacticalGroup group,
        GeneralSystem.GeneralTrait trait, Vector2 center, bool ranged, float now,
        ref Vector2 target, ref float facing, Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        bool sealedFort = true;
        FortressSystem.WallSegment breachedSeg = null;
        float bestBreachScore = float.PositiveInfinity;
        FortressSystem.WallSegment gateSeg = null;
        float bestGateScore = float.PositiveInfinity;
        foreach (int segId in fort.WallSegmentIds)
        {
            var seg = world.Fortresses.WallSegments[segId];
            float pathScore = center.DistanceTo(seg.Center) + seg.Center.DistanceTo(target);
            if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached)
            {
                // Prefer an already-open gate, otherwise the intact gate minimizing center -> gate -> target
                if (gateSeg == null || (seg.IsGateOpen && !gateSeg.IsGateOpen) || (seg.IsGateOpen == gateSeg.IsGateOpen && pathScore < bestGateScore))
                { bestGateScore = pathScore; gateSeg = seg; }
            }
            if (!seg.IsBreached) continue;
            sealedFort = false;
            if (pathScore < bestBreachScore) { bestBreachScore = pathScore; breachedSeg = seg; }
        }

        bool enemyInside = false;
        Vector2 insidePos = Vector2.Inf;
        float bestInsideSq = float.PositiveInfinity;
        bool enemyAtBreachMouth = false;
        bool defenderIsCav = sq.UnitType == UnitDefs.Cavalry;
        var contacts = group != null ? group.SharedContacts : sq.AiContacts;
        foreach (var pos in contacts.Values)
        {
            bool onWall = fort.Bounds.HasPoint(pos) && world.Fortresses.IsOnWallTop(pos);
            // Mounted defenders cannot climb stairs onto walls; only intercept enemies on the courtyard ground!
            if (defenderIsCav && onWall) continue;
            if (fort.ContainsInterior(pos) || onWall)
            {
                enemyInside = true;
                float dSq = center.DistanceSquaredTo(pos);
                if (dSq < bestInsideSq) { bestInsideSq = dSq; insidePos = pos; }
            }
            else if (breachedSeg != null && pos.DistanceSquaredTo(breachedSeg.Center) <= 13.0f * 13.0f)
            {
                enemyAtBreachMouth = true;
            }
        }

        if (ranged && world.Fortresses.IsOnWallTop(center))
        {
            if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
            sq.AiState = StateGuard;
            sq.TargetFacing = facing;
            sq.FinalFacing = facing;
            return true;
        }

        // Check whether this garrison squad is taking ranged fire over/through the wall (never sit passively and die!)
        bool underFire = false;
        var k = world.Kernel;
        foreach (int sid in sq.SoldierIds)
        {
            if (k.AliveArr[sid] != 0 && k.LastCombatTimeArr[sid] > 0.0f && now - k.LastCombatTimeArr[sid] < 4.5f)
            { underFire = true; break; }
        }

        // Detect hostile archers bombarding the valley fortress from commanding high ground (>= +4.0m above base)
        Vector2 highArcherPos = Vector2.Inf;
        float bestHighArcherSq = 66.0f * 66.0f;
        foreach (var (eid, epos) in contacts)
        {
            var esq = world.GetSquad(eid);
            if (esq == null || !UnitDefs.GetDef(esq.UnitType).ranged) continue;
            float dSq = fort.Center.DistanceSquaredTo(epos);
            if (dSq > bestHighArcherSq) continue;
            if (world.Terrain.GetHeight(epos) >= fort.BaseElevation + 4.0f)
            {
                bestHighArcherSq = dSq;
                highArcherPos = epos;
            }
        }
        bool underHighGroundArchery = highArcherPos.IsFinite() && (underFire || bestHighArcherSq <= 54.0f * 54.0f);

        // Choose the shortest fortress exit toward `target`: prefer an open breach over a faraway gate!
        FortressSystem.WallSegment exitSeg = null;
        if (breachedSeg != null && gateSeg != null)
            exitSeg = bestBreachScore <= bestGateScore + 6.0f ? breachedSeg : gateSeg;
        else
            exitSeg = breachedSeg ?? gateSeg;

        // Cautious garrison response to high-ground archery bombardment:
        // Pull exposed courtyard melee units to dead-ground cover on the far side of the Keep instead of soaking arrows!
        if (!enemyInside && !ranged && underHighGroundArchery && trait == GeneralSystem.GeneralTrait.Cautious && fort.ContainsInterior(center))
        {
            var awayDir = (fort.KeepPos - highArcherPos);
            awayDir = awayDir.LengthSquared() > 0.01f ? awayDir.Normalized() : Vector2.Right;
            var shelterPt = fort.KeepPos + awayDir * 8.5f;
            if (!fort.ContainsInterior(shelterPt)) shelterPt = fort.KeepPos + awayDir * 4.5f;
            if (fort.ContainsInterior(shelterPt) && center.DistanceSquaredTo(shelterPt) > 9.0f)
            {
                sq.AiState = StateGuard;
                issueMove(world, sq, shelterPt, (highArcherPos - shelterPt).Angle());
                return true;
            }
        }

        // Castle Sally-Out & Breach Counter-Attack ("出城迎战 / 缺口反击 / 夺高破箭"):
        // 1) Reckless commanders ALWAYS sally out when enemies approach within 66m.
        // 2) When bombarded by archers perched on commanding mountain ridges, Balanced/Reckless commanders dispatch
        //    cavalry (or a light infantry sally detachment) out the gate to contest & clear the high ground!
        // 3) When a wall/gate IS breached (!sealedFort): counter-charge OUT through the breach if under ranged fire,
        //    if enemies are standing right outside the breach mouth (<=13m), if starving, or if non-Cautious with
        //    parity/advantage — instead of freezing forever in `plug_breach` 3.5m behind the rubble getting shot!
        // 4) When sealed (sealedFort): non-Cautious commanders sally out through the gate when under fire, starving,
        //    or holding force parity/advantage against enemies right outside the walls.
        if (!enemyInside && !ranged && exitSeg != null)
        {
            bool insideCourtyard = fort.ContainsInterior(center);
            float distToExit = target.DistanceTo(exitSeg.Center);
            float distToFort = target.DistanceTo(fort.Center);
            bool nearPerimeter = distToFort <= fort.OuterHalfSize.Length() + 38.0f;
            bool recklessSally = trait == GeneralSystem.GeneralTrait.Reckless && (distToExit <= 66.0f || !insideCourtyard);
            bool highGroundSally = underHighGroundArchery && trait != GeneralSystem.GeneralTrait.Cautious
                && (defenderIsCav || group == null || group.Cavalry.Count == 0);
            bool hasCounterStrength = group == null || group.TotalAllies >= Math.Max(14, (int)(group.TotalVisibleEnemies * 0.85f));
            bool breachCounter = !sealedFort && (underFire || enemyAtBreachMouth || fort.StarvationSallyTriggered
                || (trait != GeneralSystem.GeneralTrait.Cautious && nearPerimeter && hasCounterStrength) || !insideCourtyard);
            bool sealedCounter = sealedFort && trait != GeneralSystem.GeneralTrait.Cautious
                && (fort.StarvationSallyTriggered || underFire || highGroundSally || (nearPerimeter && hasCounterStrength) || !insideCourtyard);

            if (recklessSally || highGroundSally || breachCounter || sealedCounter)
            {
                Vector2 sallyTarget = highGroundSally ? highArcherPos : target;
                bool gateJustOpened = false;
                if (exitSeg.Kind == FortressSystem.KindGate && !exitSeg.IsBreached)
                {
                    gateJustOpened = world.Fortresses.SetGateOpen(world, exitSeg, true, holdSec: 12.0f);
                    if (gateJustOpened)
                    {
                        world.EnsureNavGridReady();
                        if ((recklessSally || highGroundSally) && !exitSeg.GateNoticeSent)
                        {
                            exitSeg.GateNoticeSent = true;
                            world.PostTacticalNotice(highGroundSally
                                ? "敌城守军察觉高地箭雨压制，开城派兵出击夺高！"
                                : "敌军大开城门！守将率部出城迎战！（可诱敌远离或趁门开强攻夺城）");
                        }
                    }
                }
                sq.AiState = StateAssault;
                // Strictly route through the open breach/gate archway UNTIL both centroid and anchor are physically outside
                // (never shortcut straight toward an enemy across an intact wall segment!).
                bool stillInside = insideCourtyard || fort.ContainsInterior(sq.AnchorPos);
                if (stillInside)
                {
                    var exitPt = exitSeg.Center + exitSeg.OutwardNormal * (exitSeg.HalfThickness + 5.5f);
                    if (!world.IsPointTraversable(exitPt, sq.Faction))
                        exitPt = exitSeg.Center + exitSeg.OutwardNormal * (exitSeg.HalfThickness + 3.2f);
                    bool staleFlow = sq.FlowField != null && sq.FlowField.BuiltNavStamp != world.NavGrid.RebuildStamp;
                    if (gateJustOpened || staleFlow || fort.ContainsInterior(sq.TargetPos))
                        world.IssueSquadMoveOrder(sq.Id, exitPt, exitSeg.OutwardNormal.Angle());
                    else
                        issueMove(world, sq, exitPt, exitSeg.OutwardNormal.Angle());
                }
                else
                {
                    var attackGoal = (recklessSally || highGroundSally)
                        ? sallyTarget
                        : ComputeSpreadAttackPoint(world, sq, defenderIsCav ? group?.Cavalry : group?.Infantry, center, sallyTarget, defenderIsCav);
                    issueMove(world, sq, attackGoal, (sallyTarget - center).Angle());
                }
                return true;
            }
        }

        if (sealedFort && !enemyInside && fort.ContainsInterior(center))
        {
            if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
            sq.AiState = StateGuard;
            sq.TargetFacing = facing;
            sq.FinalFacing = facing;
            return true;
        }

        if (enemyInside)
        {
            target = insidePos;
            facing = (target - center).Angle();
            return false;
        }

        if (!sealedFort && breachedSeg != null && fort.ContainsInterior(center) && sq.UnitType != UnitDefs.Cavalry)
        {
            var plugPos = breachedSeg.Center - breachedSeg.OutwardNormal * 3.5f;
            if (FieldGoal(world, plugPos, center, isMounted: false))
            {
                sq.AiState = StatePlugBreach;
                issueMove(world, sq, plugPos, breachedSeg.OutwardNormal.Angle());
                return true;
            }
        }

        return false;
    }

    private static FortressSystem.Fortress FindHostileFortressContaining(BattleWorld world, int myFaction, Vector2 pos)
    {
        if (world.Fortresses == null || world.Fortresses.IsEmpty()) return null;
        foreach (var f in world.Fortresses.Fortresses)
        {
            if (f.IsCamp || !world.Diplomacy.IsHostile(myFaction, f.OwnerFaction)) continue;
            if (f.ContainsInterior(pos) || (f.Bounds.HasPoint(pos) && world.Fortresses.IsOnWallTop(pos)))
                return f;
        }
        return null;
    }

    private bool TryRecoverStuckOrUnreachable(
        BattleWorld world, Squad sq, TacticalGroup group, Vector2 center,
        ref Vector2 target, ref float dist, ref float facing, bool ranged, bool isMounted, float now,
        Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        // 1. Check NavGrid reachability for targets inside the active window (prevents walking endlessly into cliffs/sealed walls!)
        bool inNav = !world.NavGrid.IsTrivialFlat && world.NavGrid.IsPointInsideWindow(center, 4.0f) && world.NavGrid.IsPointInsideWindow(target, 4.0f);
        if (inNav && !world.NavGrid.AreSameRegion(center, target, isMounted))
        {
            // 1-0. Friendly squad inside a friendly fortress trying to engage an enemy outside:
            // open the nearest friendly gate / route out through the breach instead of stalling in a wall corner!
            var myFort = FindFriendlyFortressContaining(world, sq.Faction, center);
            if (myFort != null && !myFort.ContainsInterior(target) && !world.Fortresses.IsOnWallTop(center))
            {
                var exitSeg = FindBestFortressExit(world, myFort, center);
                if (exitSeg != null && !ranged)
                {
                    bool opened = false;
                    if (exitSeg.Kind == FortressSystem.KindGate && !exitSeg.IsBreached)
                    {
                        opened = world.Fortresses.SetGateOpen(world, exitSeg, true, holdSec: 12.0f);
                        if (opened) world.EnsureNavGridReady();
                    }
                    var exitPt = exitSeg.Center + exitSeg.OutwardNormal * (exitSeg.HalfThickness + 5.5f);
                    sq.AiState = StateAssault;
                    if (opened)
                        world.IssueSquadMoveOrder(sq.Id, exitPt, exitSeg.OutwardNormal.Angle());
                    else
                        issueMove(world, sq, exitPt, exitSeg.OutwardNormal.Angle());
                    return true;
                }
            }

            // 1A. Hostile fortress siege handling (breach -> deploy ladder -> bash gate / archer overwatch!)
            var hostileFort = FindHostileFortressContaining(world, sq.Faction, target);
            if (hostileFort != null)
            {
                if (ranged)
                {
                    var away = (center - hostileFort.Center);
                    var dir = away.LengthSquared() > 0.01f ? away.Normalized() : -Vector2.FromAngle(facing);
                    float wantDist = MathF.Max(hostileFort.OuterHalfSize.Length() + 10.0f, 24.0f);
                    var rawSpot = hostileFort.Center + dir * wantDist;
                    var spot = FindBestTerrainPoint(world, rawSpot, -dir, 8.0f, center, preferHigh: true, preferCover: true, isMounted: false);
                    if (spot.IsFinite() && center.DistanceSquaredTo(spot) > 16.0f)
                    {
                        sq.AiState = StateScreen;
                        issueMove(world, sq, spot, (target - spot).Angle());
                    }
                    else
                    {
                        if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
                        sq.AiState = StateVolley;
                        sq.TargetFacing = facing;
                        sq.FinalFacing = facing;
                    }
                    return true;
                }

                // Prefer any existing open breach or open gate first!
                FortressSystem.WallSegment bestEntry = null;
                float bestEntrySq = float.PositiveInfinity;
                FortressSystem.WallSegment bestGate = null;
                float bestGateSq = float.PositiveInfinity;
                FortressSystem.WallSegment bestLadderWall = null;
                float bestLadderSq = float.PositiveInfinity;
                foreach (int segId in hostileFort.WallSegmentIds)
                {
                    var seg = world.Fortresses.WallSegments[segId];
                    float dSq = center.DistanceSquaredTo(seg.Center);
                    if ((seg.IsBreached || (seg.Kind == FortressSystem.KindGate && seg.IsGateOpen)) && dSq < bestEntrySq)
                    { bestEntrySq = dSq; bestEntry = seg; }
                    else if (seg.Kind == FortressSystem.KindGate && !seg.IsBreached && dSq < bestGateSq)
                    { bestGateSq = dSq; bestGate = seg; }
                    else if (!isMounted && seg.Kind == FortressSystem.KindWall && !seg.IsBreached && seg.LadderViable && dSq < bestLadderSq)
                    { bestLadderSq = dSq; bestLadderWall = seg; }
                }

                if (bestEntry != null)
                {
                    var entryPt = bestEntry.Center;
                    sq.AiState = StateAssault;
                    issueMove(world, sq, entryPt, (hostileFort.KeepPos - entryPt).Angle());
                    return true;
                }
                if (!isMounted && bestLadderWall != null && !world.Fortresses.FortressHasLadder(hostileFort.Id))
                {
                    // Infantry deploys siege ladder if already close to wall, or marches right up to the gate/wall!
                    if (world.DeployLadderForSquad(sq.Id) >= 0)
                    {
                        sq.AiState = StateAssault;
                        issueMove(world, sq, target, facing);
                        return true;
                    }
                }
                var siegeTarget = bestGate ?? bestLadderWall;
                if (siegeTarget != null)
                {
                    if (!isMounted)
                    {
                        // Clicking directly on the gate triggers BattleWorld's siegeWallId gate-bashing cleanly!
                        sq.AiState = StateAssault;
                        world.IssueSquadMoveOrder(sq.Id, siegeTarget.Center, (-siegeTarget.OutwardNormal).Angle());
                        return true;
                    }
                }
            }

            // 1B. Try retargeting to the closest reachable enemy in shared contacts!
            var contacts = group != null ? group.SharedContacts : sq.AiContacts;
            int bestReachId = -1;
            Vector2 bestReachPos = Vector2.Inf;
            float bestReachSq = float.PositiveInfinity;
            foreach (var (eid, epos) in contacts)
            {
                if (world.IsInfiniteWorld && !world.NavGrid.IsPointInsideWindow(epos, 4.0f)) continue;
                if (!world.NavGrid.AreSameRegion(center, epos, isMounted)) continue;
                float dSq = center.DistanceSquaredTo(epos);
                if (dSq < bestReachSq) { bestReachSq = dSq; bestReachId = eid; bestReachPos = epos; }
            }
            if (bestReachId >= 0)
            {
                sq.AiTarget = bestReachId;
                target = bestReachPos;
                dist = MathF.Sqrt(bestReachSq);
                facing = dist > 0.01f ? (target - center).Angle() : sq.AnchorFacing;
            }
            else if (ranged && dist <= 40.0f)
            {
                // Archers can still shoot across cliffs/walls without trying to walk through them!
                if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
                sq.AiState = StateVolley;
                sq.TargetFacing = facing;
                sq.FinalFacing = facing;
                return true;
            }
            else
            {
                // No reachable enemy in same region: hold safely instead of thrashing failed pathfinding every 0.65s
                if (sq.RouteFailed) { FieldOrders.Halt(world, sq); sq.AiState = StateGuard; }
                return true;
            }
        }

        // 2. Universal progress tracker for non-engaged moving AI squads (recovers from RouteFailed or 2.4s snags!)
        bool isMovingOrder = sq.PathIndex < sq.PathWaypoints.Length || sq.AnchorPos.DistanceSquaredTo(sq.TargetPos) > 16.0f;
        bool anyEngaged = false;
        var k = world.Kernel;
        foreach (int sid in sq.SoldierIds)
            if (k.AliveArr[sid] != 0 && k.StateArr[sid] == 2) { anyEngaged = true; break; }

        if (!isMovingOrder || anyEngaged)
        {
            _aiLastCheckPos[sq.Id] = center;
            _aiLastProgressTime[sq.Id] = now;
            return false;
        }

        if (!_aiLastCheckPos.TryGetValue(sq.Id, out var prevPos) || center.DistanceSquaredTo(prevPos) > 1.44f)
        {
            _aiLastCheckPos[sq.Id] = center;
            _aiLastProgressTime[sq.Id] = now;
            return false;
        }

        if (sq.RouteFailed || now - _aiLastProgressTime.GetValueOrDefault(sq.Id, now) >= 2.4f)
        {
            _aiLastProgressTime[sq.Id] = now;
            // If stuck inside a friendly fortress courtyard while targeting an outside enemy, exit cleanly through the gate!
            var stuckFort = FindFriendlyFortressContaining(world, sq.Faction, center);
            if (stuckFort != null && !stuckFort.ContainsInterior(target) && !world.Fortresses.IsOnWallTop(center))
            {
                var exitSeg = FindBestFortressExit(world, stuckFort, center);
                if (exitSeg != null)
                {
                    if (exitSeg.Kind == FortressSystem.KindGate && !exitSeg.IsBreached
                        && world.Fortresses.SetGateOpen(world, exitSeg, true, holdSec: 12.0f))
                        world.EnsureNavGridReady();
                    var exitPt = exitSeg.Center + exitSeg.OutwardNormal * (exitSeg.HalfThickness + 5.5f);
                    world.IssueSquadMoveOrder(sq.Id, exitPt, exitSeg.OutwardNormal.Angle());
                    return true;
                }
            }
            if (sq.AiState == StateFlankArc)
            {
                if (!_aiFlankFlipped.Add(sq.Id)) _aiFlankFlipped.Remove(sq.Id);
                _flankArcStart.Remove(sq.Id);
                _chargeCommitUntil[sq.Id] = now + 4.0f;
                sq.AiState = StateFlankCharge;
                issueMove(world, sq, target, facing);
                return true;
            }
            var toGoal = (target - center);
            var dir = toGoal.LengthSquared() > 0.01f ? toGoal.Normalized() : Vector2.FromAngle(facing);
            ReadOnlySpan<float> angles = stackalloc float[] { 0.78f, -0.78f, 1.45f, -1.45f };
            int parity = (sq.Id + (int)now) & 1;
            for (int ai = 0; ai < angles.Length; ai++)
            {
                float ang = angles[parity == 0 ? ai : (ai ^ 1)];
                var cand = center + dir.Rotated(ang) * 16.0f;
                if (FieldGoal(world, cand, center, isMounted))
                {
                    world.IssueSquadMoveOrder(sq.Id, cand, (target - cand).Angle());
                    return true;
                }
            }
        }
        return false;
    }

    private static Vector2 ComputeSpreadAttackPoint(
        BattleWorld world, Squad sq, List<Squad> armList, Vector2 center, Vector2 target, bool isMounted)
    {
        if (armList == null || armList.Count < 2) return target;
        float dist = center.DistanceTo(target);
        if (dist <= 10.5f) return target;
        int idx = armList.IndexOf(sq);
        if (idx < 0) return target;
        var toTgt = (target - center) / dist;
        var side = toTgt.Orthogonal();
        float latOff = (idx - (armList.Count - 1) * 0.5f) * 8.5f;
        if (MathF.Abs(latOff) < 0.5f) return target;
        var cand = target + side * latOff;
        return FieldGoal(world, cand, center, isMounted) ? cand : target;
    }

    private void DecideArcher(
        BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, Vector2 target, float dist, float facing, float now,
        Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        Vector2 nearestThreat = target;
        float nearestThreatDist = dist;
        if (group != null)
        {
            foreach (var (eid, epos) in group.SharedContacts)
            {
                var esq = world.GetSquad(eid);
                if (esq == null || esq.UnitType == UnitDefs.Archer) continue;
                float d = center.DistanceTo(epos);
                if (d < nearestThreatDist) { nearestThreatDist = d; nearestThreat = epos; }
            }
        }

        // Volley-hold guarantee: after halting from a kite/move, fire at least ONE full volley (~2.8s)
        // before re-evaluating whether to keep shooting or kite again (unless melee touches us < 5.5m).
        bool holdingVolley = now < _archerVolleyHoldUntil.GetValueOrDefault(sq.Id, -100.0f) && nearestThreatDist >= 5.5f;
        bool kitingLocked = now < _archerKiteUntil.GetValueOrDefault(sq.Id, -100.0f);

        if (!holdingVolley && (nearestThreatDist < ArcherKiteRadiusM || (kitingLocked && nearestThreatDist < 17.0f)))
        {
            if (!kitingLocked) _archerKiteUntil[sq.Id] = now + 2.2f;
            var away = (center - nearestThreat);
            var awayDir = away.LengthSquared() > 0.01f ? away.Normalized() : -Vector2.FromAngle(facing);
            Vector2 bestRetreat = FindBestTerrainPoint(world, center + awayDir * 14.0f, awayDir, 6.0f, center, preferHigh: true, preferCover: true);
            if (bestRetreat.IsFinite() && bestRetreat.DistanceSquaredTo(center) > 9.0f)
            {
                sq.AiState = StateKite;
                issueMove(world, sq, bestRetreat, (nearestThreat - bestRetreat).Angle());
                return;
            }
        }

        // If we just finished kiting (or are entering volley), commit to standing & firing at least 1 full volley!
        if (kitingLocked && nearestThreatDist >= 17.0f)
        {
            _archerKiteUntil.Remove(sq.Id);
            _archerVolleyHoldUntil[sq.Id] = now + 2.8f;
            holdingVolley = true;
        }

        float curH = world.Terrain.GetHeight(center);
        float tgtH = world.Terrain.GetHeight(target);
        float highBonusM = Math.Clamp((curH - tgtH) * CombatKernelCs.RangedHeightRangeK, 0.0f, CombatKernelCs.RangedHeightRangeMax);
        float effDist = MathF.Max(0.0f, dist - highBonusM);

        float standoff = sq.Orders.AiStandoff(effDist);
        if (standoff == 0.0f || holdingVolley)
        {
            if (!holdingVolley)
            {
                var highSpot = FindBestTerrainPoint(world, center, -Vector2.FromAngle(facing), 9.0f, center, preferHigh: true, preferCover: true);
                if (highSpot.IsFinite() && (world.Terrain.GetHeight(highSpot) > curH + 1.1f || (!world.Terrain.IsInForest(center) && world.Terrain.IsInForest(highSpot)))
                    && highSpot.DistanceTo(target) <= 36.0f + highBonusM && highSpot.DistanceTo(target) >= 14.0f)
                {
                    sq.AiState = StatePursue;
                    issueMove(world, sq, highSpot, (target - highSpot).Angle());
                    return;
                }
                if (sq.AiState != StateVolley)
                    _archerVolleyHoldUntil[sq.Id] = now + 2.8f;
            }

            if (sq.PathIndex < sq.PathWaypoints.Length) FieldOrders.Halt(world, sq);
            sq.AiState = StateVolley;
            sq.TargetFacing = facing;
            sq.FinalFacing = facing;
            return;
        }

        var idealPos = target - Vector2.FromAngle(facing) * (standoff + highBonusM * 0.5f);
        var chosenPos = FindBestTerrainPoint(world, idealPos, -Vector2.FromAngle(facing), 8.0f, center, preferHigh: true, preferCover: true);
        if (!chosenPos.IsFinite()) { FieldOrders.Halt(world, sq); return; }
        sq.AiState = StatePursue;
        issueMove(world, sq, chosenPos, (target - chosenPos).Angle());
    }

    private void DecideCavalry(
        BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, Vector2 target, float dist, float facing, float now,
        Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        Vector2 primaryTarget = target;
        int primaryId = sq.AiTarget;
        if (group != null && group.ExposedEnemyArcherId >= 0 && center.DistanceTo(group.ExposedEnemyArcherPos) < dist + 28.0f)
        {
            primaryId = group.ExposedEnemyArcherId;
            primaryTarget = group.ExposedEnemyArcherPos;
            dist = center.DistanceTo(primaryTarget);
            facing = (primaryTarget - center).Angle();
        }

        var enemySq = world.GetSquad(primaryId);
        var enemyFwd = enemySq != null ? Vector2.FromAngle(enemySq.AnchorFacing) : (center - primaryTarget).Normalized();
        var toMe = (center - primaryTarget);
        var toMeDir = toMe.LengthSquared() > 0.01f ? toMe.Normalized() : Vector2.Right;

        int flankSign = group != null ? group.FlankParity : ((sq.Id & 1) == 0 ? 1 : -1);
        if (group != null && group.Cavalry.Count >= 2)
        {
            int idx = group.Cavalry.IndexOf(sq);
            if (idx >= 0) flankSign = (idx & 1) == 0 ? group.FlankParity : -group.FlankParity;
        }
        if (_aiFlankFlipped.Contains(sq.Id)) flankSign = -flankSign;

        if (group != null && group.Doctrine == Doctrine.Defensive && !group.FrontlineEngaged && !group.AssaultCommitted && dist > 22.0f && group.Infantry.Count > 0)
        {
            var enemyToGroup = (group.GroupCenter - primaryTarget).Normalized();
            var side = enemyToGroup.Orthogonal() * flankSign;
            var holdPt = FindBestTerrainPoint(world, group.GroupCenter + side * 16.0f, side, 6.0f, center, preferHigh: true, preferCover: true, isMounted: true);
            if (holdPt.IsFinite())
            {
                sq.AiState = StateScreen;
                issueMove(world, sq, holdPt, (primaryTarget - holdPt).Angle());
                return;
            }
        }

        // Timed 2-stage flanking arc with 4.5s charge commit lock (zero sawtooth oscillation!)
        float frontDot = toMeDir.Dot(enemyFwd);
        bool chargeLocked = now < _chargeCommitUntil.GetValueOrDefault(sq.Id, -100.0f);
        bool flankTimedOut = _flankArcStart.TryGetValue(sq.Id, out float arcT) && (now - arcT >= 3.8f);
        bool readyToCommit = chargeLocked || flankTimedOut || (group != null && group.FrontlineEngaged && dist <= 32.0f);
        if (!readyToCommit && frontDot > 0.15f && dist > 16.0f)
        {
            var sideAxis = enemyFwd.Orthogonal() * flankSign;
            var rawFlank = primaryTarget + sideAxis * FlankArcSideDistM - enemyFwd * FlankArcDepthM;
            var flankPt = FindBestTerrainPoint(world, rawFlank, sideAxis, 9.0f, center, preferHigh: true, preferCover: true, isMounted: true);
            if (!flankPt.IsFinite())
            {
                sideAxis = -sideAxis;
                flankPt = FindBestTerrainPoint(world, primaryTarget + sideAxis * FlankArcSideDistM - enemyFwd * FlankArcDepthM,
                    sideAxis, 9.0f, center, preferHigh: true, preferCover: true, isMounted: true);
            }
            if (flankPt.IsFinite() && center.DistanceSquaredTo(flankPt) > 100.0f)
            {
                if (!_flankArcStart.ContainsKey(sq.Id)) _flankArcStart[sq.Id] = now;
                sq.AiState = StateFlankArc;
                issueMove(world, sq, flankPt, (primaryTarget - flankPt).Angle());
                return;
            }
        }

        if (!chargeLocked) _chargeCommitUntil[sq.Id] = now + 4.5f;
        _flankArcStart.Remove(sq.Id);
        float myH = world.Terrain.GetHeight(center);
        float tgtH = world.Terrain.GetHeight(primaryTarget);
        sq.AiState = myH > tgtH + 1.5f ? StateDownhillCharge : StateFlankCharge;
        var chargeGoal = ComputeSpreadAttackPoint(world, sq, group?.Cavalry, center, primaryTarget, isMounted: true);
        issueMove(world, sq, chargeGoal, (primaryTarget - center).Angle());
    }

    private void DecideInfantry(
        BattleWorld world, Squad sq, TacticalGroup group, Vector2 center, Vector2 target, float dist, float facing, float now,
        Action<BattleWorld, Squad, Vector2, float> issueMove)
    {
        if (group != null && group.Archers.Count > 0)
        {
            bool peelLocked = now < _peelCommitUntil.GetValueOrDefault(sq.Id, -100.0f);
            float peelRadius = peelLocked ? 24.0f : ArcherThreatRadiusM;
            Vector2 peelTarget = Vector2.Inf;
            float bestThreatSq = peelRadius * peelRadius;
            foreach (var arc in group.Archers)
            {
                if (center.DistanceSquaredTo(arc.AnchorPos) > 32.0f * 32.0f) continue;
                foreach (var epos in group.SharedContacts.Values)
                {
                    float dSq = arc.AnchorPos.DistanceSquaredTo(epos);
                    if (dSq < bestThreatSq) { bestThreatSq = dSq; peelTarget = epos; }
                }
            }
            if (peelTarget.IsFinite())
            {
                if (!peelLocked) _peelCommitUntil[sq.Id] = now + 2.5f;
                sq.AiState = StatePeel;
                issueMove(world, sq, peelTarget, (peelTarget - center).Angle());
                return;
            }
        }

        // General-bearing infantry plays slightly more conservatively when outnumbered
        bool hasGeneral = sq.GeneralId > 0 && world.Generals.GetSquadGeneral(sq)?.Alive == true;
        bool defensiveBias = (group != null && group.Doctrine == Doctrine.Defensive) || (hasGeneral && group != null && group.TotalVisibleEnemies > group.TotalAllies);
        bool committedAssault = group != null && group.AssaultCommitted && !defensiveBias;

        if (!committedAssault && group != null && group.Archers.Count > 0 && (defensiveBias || group.Doctrine != Doctrine.Aggressive) && dist > 13.0f)
        {
            Squad nearestArc = null;
            float bestArcSq = 28.0f * 28.0f;
            foreach (var arc in group.Archers)
            {
                float dSq = center.DistanceSquaredTo(arc.AnchorPos);
                if (dSq < bestArcSq) { bestArcSq = dSq; nearestArc = arc; }
            }
            if (nearestArc != null && nearestArc.AnchorPos.DistanceTo(target) > 11.0f)
            {
                float screenDist = defensiveBias ? 7.5f : 10.0f;
                var rawScreen = nearestArc.AnchorPos.MoveToward(target, screenDist);
                var screenPt = FindBestTerrainPoint(world, rawScreen, (target - nearestArc.AnchorPos).Normalized(), 5.5f, center,
                    preferHigh: true, preferCover: defensiveBias);
                if (screenPt.IsFinite())
                {
                    sq.AiState = StateScreen;
                    issueMove(world, sq, screenPt, (target - screenPt).Angle());
                    return;
                }
            }
        }

        if (!committedAssault && defensiveBias && dist > 16.0f)
        {
            var holdCandidate = FindBestTerrainPoint(world, center.MoveToward(target, 4.0f), (target - center).Normalized(), 6.0f, center,
                preferHigh: true, preferCover: true);
            if (holdCandidate.IsFinite())
            {
                sq.AiState = StateScreen;
                issueMove(world, sq, holdCandidate, (target - holdCandidate).Angle());
                return;
            }
        }

        sq.AiState = committedAssault ? StateAssault : StatePursue;
        var attackGoal = ComputeSpreadAttackPoint(world, sq, group?.Infantry, center, target, isMounted: false);
        issueMove(world, sq, attackGoal, facing);
    }

    private static Vector2 FindNearbyForestEdge(BattleWorld world, Vector2 center, Vector2 threatPos, float radiusM)
    {
        if (world.Terrain == null || world.Terrain.IsFlat) return Vector2.Inf;
        var toThreat = (threatPos - center);
        var dir = toThreat.LengthSquared() > 0.01f ? toThreat.Normalized() : Vector2.Right;
        Vector2 best = Vector2.Inf;
        float bestScore = float.NegativeInfinity;
        for (int i = 0; i < 8; i++)
        {
            float ang = i * (Mathf.Tau / 8.0f);
            for (float r = 10.0f; r <= radiusM; r += 14.0f)
            {
                var p = center + Vector2.FromAngle(ang) * r;
                if (!FieldGoal(world, p, center, isMounted: false) || !world.Terrain.IsInForest(p)) continue;
                float score = (p - center).Normalized().Dot(dir) * 2.0f - r * 0.05f;
                if (score > bestScore) { bestScore = score; best = p; }
            }
        }
        return best;
    }

    private static Vector2 FindNearbyHilltop(BattleWorld world, Vector2 center, Vector2 threatPos, float radiusM, float minGainM)
    {
        if (world.Terrain == null || world.Terrain.IsFlat) return Vector2.Inf;
        float baseH = MathF.Min(world.Terrain.GetHeight(center), world.Terrain.GetHeight(threatPos));
        Vector2 best = Vector2.Inf;
        float bestH = baseH + minGainM;
        for (int i = 0; i < 8; i++)
        {
            float ang = i * (Mathf.Tau / 8.0f);
            for (float r = 12.0f; r <= radiusM; r += 14.0f)
            {
                var p = center + Vector2.FromAngle(ang) * r;
                if (!FieldGoal(world, p, center, isMounted: false)) continue;
                float h = world.Terrain.GetHeight(p);
                if (h > bestH) { bestH = h; best = p; }
            }
        }
        return best;
    }

    private static bool HasWaterBetween(TerrainField terrain, Vector2 a, Vector2 b)
    {
        for (int i = 1; i <= 4; i++)
        {
            var p = a.Lerp(b, i * 0.2f);
            if (terrain.IsShallowWater(p) || terrain.IsDeepWater(p)) return true;
        }
        return false;
    }

    private static Vector2 FindBestTerrainPoint(
        BattleWorld world, Vector2 desired, Vector2 axis, float spreadM, Vector2 refPos, bool preferHigh, bool preferCover, bool isMounted = false)
    {
        var fwd = axis.LengthSquared() > 0.001f ? axis.Normalized() : Vector2.Right;
        var right = fwd.Orthogonal();
        float refH = world.Terrain.GetHeight(refPos);
        bool riverFrozen = world.EnvClock != null && world.EnvClock.IsRiverFrozen();

        Span<Vector2> candidates = stackalloc Vector2[7];
        candidates[0] = desired;
        candidates[1] = desired + right * spreadM;
        candidates[2] = desired - right * spreadM;
        candidates[3] = desired + fwd * (spreadM * 0.6f);
        candidates[4] = desired - fwd * (spreadM * 0.6f);
        candidates[5] = desired + (right + fwd * 0.5f) * (spreadM * 0.8f);
        candidates[6] = desired + (-right + fwd * 0.5f) * (spreadM * 0.8f);

        Vector2 best = Vector2.Inf;
        float bestScore = float.NegativeInfinity;
        for (int i = 0; i < candidates.Length; i++)
        {
            var p = candidates[i];
            if (!FieldGoal(world, p, refPos, isMounted)) continue;

            float score = i == 0 ? 0.35f : 0.0f;
            float h = world.Terrain.GetHeight(p);
            if (preferHigh) score += Math.Clamp((h - refH) * 1.45f, -4.5f, 8.5f);
            else score += Math.Clamp((h - refH) * 0.30f, -1.5f, 2.5f);

            if (!riverFrozen)
            {
                float wd = world.Terrain.GetWaterDepth(p);
                if (wd > TerrainField.DeepWaterDepth)
                    score -= 34.0f;
                else if (wd > TerrainField.ShallowWaterMin)
                    score -= 18.0f;
            }

            if (preferCover && world.Terrain.IsInForest(p))
                score += 2.2f;

            if (score > bestScore)
            {
                bestScore = score;
                best = p;
            }
        }
        return best;
    }
}
