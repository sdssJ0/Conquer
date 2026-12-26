using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Conquerer.Sim;

/// <summary>
/// Multi-threaded, bit-exact deterministic C# Steering, Separation, Engagement &amp; Collision kernel.
/// Uses Parallel.For across partitioned index ranges with zero shared mutable writes and stackalloc query buffers.
/// </summary>
public sealed class SteeringKernelCs
{
    public const float MaxRelaxStep = 0.14f;
    public const float SeparationStrength = 7.0f;

    public const float EngageDetectRadius = 3.5f;
    public const float MaxSlotLeash = 8.5f;
    public const float VisionArcDot = -0.25f;
    public const float EngagedTurnRate = 1.6f;
    public const float RearTurnRate = 1.0f;

    public const float SlopeUpK = 0.85f;
    public const float SlopeDownK = 0.25f;
    public const float SlopeMinFactor = 0.35f;
    public const float SlopeMaxFactor = 1.20f;
    public const float WaterSpeedFactor = 0.56f;      // Shallow ford wading speed (infantry)
    public const float DeepWaterSpeedFactor = 0.25f;  // Deep river wading speed (infantry)
    public const float WaterFlowDrift = 0.45f;

    public const float LadderSpeedFactor = 0.45f;
    public const float RubbleSpeedFactor = 0.75f;
    public const float MeleeHeightIsolation = 2.2f;

    public const float StuckDetourThresholdS = 1.6f;
    public const float DetourRepathCooldownS = 4.5f;
    public const int ParallelThreshold = 128;

    public struct SquadState
    {
        public int Id;
        public byte Faction;
        public byte SimActive;
        public byte IdleSleep;
        public byte ForceMarch;
        public byte EnemyWithinMelee;
        public byte EnemyWithinRanged;
        public byte UseFlowMarch;
        public byte RallyMarch;
        public byte HasLongGoal;
        public byte OnRoad;
        public int SiegeTargetWallId;
        public int AttackTarget; // -1 free fire, -2 no local contact, -3 hold position
        public float AnchorX, AnchorY, AnchorFacing;
        public float TargetX, TargetY, FinalFacing;
        public float RallyParkRadius;
        public float FormationSpeedCap; // >0 when mixed with foot soldiers so cavalry & generals match infantry pace
        public int TrailStart, TrailCount;
    }

    // Internal scratch arrays owned by the kernel (resized grow-only, zero per-tick allocations)
    public float[] EffH = Array.Empty<float>();
    public byte[] FortFlags = Array.Empty<byte>();
    public float[] RelaxX = Array.Empty<float>();
    public float[] RelaxY = Array.Empty<float>();
    public float[] SteerDirX = Array.Empty<float>();
    public float[] SteerDirY = Array.Empty<float>();
    public float[] TerrainH = Array.Empty<float>();

    // Output buffers for Pass 1 -> Pass 2 (prevents any read/write race during Parallel.For!)
    public float[] OutPosX = Array.Empty<float>();
    public float[] OutPosY = Array.Empty<float>();
    public float[] OutVelX = Array.Empty<float>();
    public float[] OutVelY = Array.Empty<float>();
    public float[] OutFacing = Array.Empty<float>();
    public byte[] OutState = Array.Empty<byte>();
    public int[] OutEngaged = Array.Empty<int>();
    public byte[] OutRallyParked = Array.Empty<byte>();
    public byte[] OutAllyBypassSide = Array.Empty<byte>();
    public float[] OutStuckTimer = Array.Empty<float>();
    public float[] OutDetourCd = Array.Empty<float>();
    public byte[] OutNeedAstar = Array.Empty<byte>();
    public byte[] OutClearDetour = Array.Empty<byte>();
    public float[] OutChargeLevel = Array.Empty<float>();
    public float[] OutChargeDistAccum = Array.Empty<float>();
    public float[] OutBraceFactor = Array.Empty<float>();
    public float[] OutKnockbackX = Array.Empty<float>();
    public float[] OutKnockbackY = Array.Empty<float>();

    public void EnsureCapacity(int n)
    {
        if (EffH.Length >= n) return;
        int cap = Math.Max(n, Math.Max(64, EffH.Length * 2));
        EffH = new float[cap];
        FortFlags = new byte[cap];
        RelaxX = new float[cap];
        RelaxY = new float[cap];
        SteerDirX = new float[cap];
        SteerDirY = new float[cap];
        TerrainH = new float[cap];
        OutPosX = new float[cap];
        OutPosY = new float[cap];
        OutVelX = new float[cap];
        OutVelY = new float[cap];
        OutFacing = new float[cap];
        OutState = new byte[cap];
        OutEngaged = new int[cap];
        OutRallyParked = new byte[cap];
        OutAllyBypassSide = new byte[cap];
        OutStuckTimer = new float[cap];
        OutDetourCd = new float[cap];
        OutNeedAstar = new byte[cap];
        OutClearDetour = new byte[cap];
        OutChargeLevel = new float[cap];
        OutChargeDistAccum = new float[cap];
        OutBraceFactor = new float[cap];
        OutKnockbackX = new float[cap];
        OutKnockbackY = new float[cap];
    }

    public void Step(
        int n,
        float dt,
        int tickCount,
        // Soldier read-only input SoA
        float[] posX, float[] posY,
        float[] velX, float[] velY,
        float[] facing,
        byte[] alive,
        byte[] faction,
        byte[] unitTypeId,
        UnitSimulationStats[] unitStats,
        byte[] state,
        byte[] moraleState,
        int[] squadId,
        float[] slotOffX, float[] slotOffY,
        int[] engagedId,
        byte[] rallyParked,
        byte[] allyBypassSide,
        float[] stuckTimer,
        float[] detourCd,
        byte[] hasDetour,
        float[] detourX, float[] detourY,
        float[] chargeLevel,
        float[] chargeDistAccum,
        float[] braceFactor,
        float[] knockbackX, float[] knockbackY,
        float[] routDirX, float[] routDirY,
        float[] stamina,
        // Squad lookup indexed by squad_id
        SquadState[] squads,
        float[] trailX, float[] trailY,
        // Spatial & environment read-only structures
        FlatSpatialHash spatialHash,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses,
        NavGridCs navGrid)
    {
        if (n <= 0) return;
        EnsureCapacity(n);

        bool useTerrain = !terrain.IsFlat;
        bool hasFortresses = fortresses.HasFortresses;
        bool useEnv = useTerrain || hasFortresses;
        bool hasNav = !navGrid.IsTrivialFlat && navGrid.Width > 0;
        float maxRadius = 0.0f;
        foreach (var stats in unitStats)
            maxRadius = MathF.Max(maxRadius, stats.Radius);
        int sqLen = squads.Length;

        // Pass 0: Pre-sample terrain height & fortress effective height + bitmask flags for awake soldiers (Parallel.For)
        if (hasFortresses || useTerrain)
        {
            void PreSampleRange(int start, int end)
            {
                for (int i = start; i < end; i++)
                {
                    RelaxX[i] = 0f;
                    RelaxY[i] = 0f;
                    if (alive[i] == 0) continue;
                    int sqi = squadId[i];
                    if ((uint)sqi < (uint)sqLen)
                    {
                        ref readonly var sq = ref squads[sqi];
                        if (sq.SimActive == 0 || sq.IdleSleep != 0) continue;
                    }
                    float th = useTerrain ? terrain.GetHeight(posX[i], posY[i]) : 0.0f;
                    TerrainH[i] = th;
                    if (hasFortresses)
                    {
                        EffH[i] = fortresses.SampleEffectiveHeightAndFlags(posX[i], posY[i], th, out byte fl, faction[i]);
                        FortFlags[i] = fl;
                    }
                    else
                    {
                        EffH[i] = th;
                        FortFlags[i] = 0;
                    }
                }
            }
            RunRange(n, PreSampleRange);
        }
        else
        {
            Array.Clear(RelaxX, 0, n);
            Array.Clear(RelaxY, 0, n);
        }

        float knockbackDecay = MathF.Exp(-12.0f * dt);
        float knockbackTravel = (1.0f - knockbackDecay) / 12.0f;

        // Pass 1: Steering, soft-body separation, engagement & facing update (Parallel.For)
        void SteerRange(int start, int end)
        {
            Span<int> sepBuf = stackalloc int[24];
            float[] shPx = spatialHash.PosX;
            float[] shPy = spatialHash.PosY;
            byte[] shFac = spatialHash.Faction;
            byte[] shAlive = spatialHash.AliveMask;

            for (int i = start; i < end; i++)
            {
                OutPosX[i] = posX[i];
                OutPosY[i] = posY[i];
                OutVelX[i] = velX[i];
                OutVelY[i] = velY[i];
                OutFacing[i] = facing[i];
                OutState[i] = state[i];
                OutEngaged[i] = engagedId[i];
                OutRallyParked[i] = rallyParked[i];
                OutAllyBypassSide[i] = 0;
                OutStuckTimer[i] = stuckTimer[i];
                OutDetourCd[i] = detourCd[i];
                OutNeedAstar[i] = 0;
                OutClearDetour[i] = 0;
                OutChargeLevel[i] = chargeLevel[i];
                OutChargeDistAccum[i] = chargeDistAccum[i];
                OutBraceFactor[i] = braceFactor[i];
                OutKnockbackX[i] = knockbackX[i];
                OutKnockbackY[i] = knockbackY[i];

                if (alive[i] == 0) continue;
                int sqi = squadId[i];
                if ((uint)sqi >= (uint)sqLen) continue;
                ref readonly var sq = ref squads[sqi];
                if (sq.SimActive == 0 || sq.IdleSleep != 0) continue;

                ref readonly var unit = ref unitStats[unitTypeId[i]];
                bool isMounted = unit.IsMounted;
                bool isMeleeUnit = !unit.Ranged;
                bool canBrace = unit.CanBrace;
                float myRadius = unit.Radius;
                float myMass = unit.Mass;
                float myStamina = stamina != null && (uint)i < (uint)stamina.Length ? stamina[i] : 100.0f;
                bool sqForce = sq.ForceMarch >= 1;
                bool sqSprint = sq.ForceMarch >= 2;
                byte mState = moraleState[i];
                bool isRouting = mState >= 2;
                // Only match cavalry/general pace to infantry during calm normal marches;
                // Attacking, besieging, or double/triple-RMB ForceMarch/Sprint immediately releases full speed!
                bool paceMatchedToFoot = sq.FormationSpeedCap > 0.0f && !isRouting
                    && !sqForce && sq.AttackTarget < 0 && sq.SiegeTargetWallId < 0;
                float effectiveBaseSpeed = paceMatchedToFoot
                    ? MathF.Min(unit.Speed, sq.FormationSpeedCap * 1.05f)
                    : unit.Speed;
                float maxSpeed = effectiveBaseSpeed * StaminaSystem.SpeedMultiplier(myStamina, sqForce, sqSprint, isMounted && !paceMatchedToFoot);
                float meleeRange = unit.MeleeRange;
                float frontCheckRangeSq = (meleeRange + 0.65f) * (meleeRange + 0.65f);
                float engageHoldDistSq = (meleeRange * 0.82f) * (meleeRange * 0.82f);

                bool useFlow = sq.UseFlowMarch != 0 && hasNav;
                bool isRally = sq.RallyMarch != 0;
                float parkR = isRally ? sq.RallyParkRadius : 0.0f;

                float sPx = posX[i];
                float sPy = posY[i];
                float sVx = velX[i];
                float sVy = velY[i];
                float sFacing = facing[i];
                byte sFac = faction[i];
                byte sState = state[i];
                bool sParked = rallyParked[i] != 0;
                float sStuck = stuckTimer[i];
                float sDetourCd = detourCd[i];

                // Compute desired world_slot (for rally mode, slotOffX/Y carries the non-overlapping sunflower disc offset!)
                float slotX, slotY;
                bool rallySlotRetracted = false;
                if (isRally)
                {
                    if (hasFortresses && fortresses.IsOnWallTop(sq.TargetX, sq.TargetY))
                    {
                        // Target is on a narrow fortress wall top: keep every rally slot strictly on the wall top!
                        slotX = sq.TargetX;
                        slotY = sq.TargetY;
                        rallySlotRetracted = true;
                    }
                    else
                    {
                        slotX = sq.TargetX + slotOffX[i];
                        slotY = sq.TargetY + slotOffY[i];
                        if (useEnv)
                        {
                            bool needFortRetract = false;
                            if (hasFortresses && (fortresses.IsNearAnyFortress(slotX, slotY) || fortresses.IsNearAnyFortress(sq.TargetX, sq.TargetY)))
                            {
                                if (hasNav && navGrid.IsPointInsideWindow(slotX, slotY, 2.0f) && navGrid.IsPointInsideWindow(sq.TargetX, sq.TargetY, 2.0f))
                                {
                                    int gOx = Math.Clamp((int)MathF.Round((sq.TargetX - navGrid.OriginX) * navGrid.InvCellSize), 0, navGrid.Width - 1);
                                    int gOy = Math.Clamp((int)MathF.Round((sq.TargetY - navGrid.OriginY) * navGrid.InvCellSize), 0, navGrid.Height - 1);
                                    int gSx = Math.Clamp((int)MathF.Round((slotX - navGrid.OriginX) * navGrid.InvCellSize), 0, navGrid.Width - 1);
                                    int gSy = Math.Clamp((int)MathF.Round((slotY - navGrid.OriginY) * navGrid.InvCellSize), 0, navGrid.Height - 1);
                                    int idxO = gOy * navGrid.Width + gOx;
                                    int idxS = gSy * navGrid.Width + gSx;
                                    if (navGrid.Passable[idxS] == 0 || MathF.Abs(navGrid.EffHeight[idxO] - navGrid.EffHeight[idxS]) > 2.2f)
                                        needFortRetract = true;
                                }
                                else
                                {
                                    needFortRetract = true;
                                }
                            }

                            bool slotBad = (useTerrain && !terrain.IsPassable(slotX, slotY))
                                           || (hasFortresses && !fortresses.IsOnWallTop(slotX, slotY) && fortresses.IsBlockedByClosedGate(slotX, slotY, faction[i]));
                            if (!slotBad && needFortRetract)
                                slotBad = !navGrid.IsDirectLineClear(sq.TargetX, sq.TargetY, slotX, slotY, hasFortresses, terrain, fortresses);

                            if (slotBad)
                            {
                                rallySlotRetracted = true;
                                float lo = 0.0f, hi = 1.0f;
                                for (int b = 0; b < 6; b++)
                                {
                                    float mid = (lo + hi) * 0.5f;
                                    float mx = sq.TargetX + (slotX - sq.TargetX) * mid;
                                    float my = sq.TargetY + (slotY - sq.TargetY) * mid;
                                    bool mOk = (!useTerrain || terrain.IsPassable(mx, my))
                                               && (!hasFortresses || fortresses.IsOnWallTop(mx, my) || !fortresses.IsBlockedByClosedGate(mx, my, faction[i]));
                                    if (mOk && needFortRetract)
                                        mOk = navGrid.IsDirectLineClear(sq.TargetX, sq.TargetY, mx, my, hasFortresses, terrain, fortresses);
                                    if (mOk) lo = mid; else hi = mid;
                                }
                                slotX = sq.TargetX + (slotX - sq.TargetX) * lo;
                                slotY = sq.TargetY + (slotY - sq.TargetY) * lo;
                            }
                        }
                    }
                }
                else
                {
                    float origX = useFlow ? sq.TargetX : sq.AnchorX;
                    float origY = useFlow ? sq.TargetY : sq.AnchorY;
                    float sf = useFlow ? sq.FinalFacing : sq.AnchorFacing;
                    float cSf = MathF.Cos(sf);
                    float sSf = MathF.Sin(sf);
                    float ox = slotOffX[i];
                    float oy = slotOffY[i];
                    slotX = origX + (ox * cSf - oy * sSf);
                    slotY = origY + (ox * sSf + oy * cSf);

                    if (useEnv)
                    {
                        bool bothOnWall = hasFortresses && fortresses.IsOnWallTop(origX, origY) && fortresses.IsOnWallTop(slotX, slotY);
                        bool needFortRetract = false;
                        if (!bothOnWall && hasFortresses && (fortresses.IsNearAnyFortress(slotX, slotY) || fortresses.IsNearAnyFortress(origX, origY)))
                        {
                            if (hasNav && navGrid.IsPointInsideWindow(slotX, slotY, 2.0f) && navGrid.IsPointInsideWindow(origX, origY, 2.0f))
                            {
                                int gOx = Math.Clamp((int)MathF.Round((origX - navGrid.OriginX) * navGrid.InvCellSize), 0, navGrid.Width - 1);
                                int gOy = Math.Clamp((int)MathF.Round((origY - navGrid.OriginY) * navGrid.InvCellSize), 0, navGrid.Height - 1);
                                int gSx = Math.Clamp((int)MathF.Round((slotX - navGrid.OriginX) * navGrid.InvCellSize), 0, navGrid.Width - 1);
                                int gSy = Math.Clamp((int)MathF.Round((slotY - navGrid.OriginY) * navGrid.InvCellSize), 0, navGrid.Height - 1);
                                int idxO = gOy * navGrid.Width + gOx;
                                int idxS = gSy * navGrid.Width + gSx;
                                if (navGrid.Passable[idxS] == 0 || MathF.Abs(navGrid.EffHeight[idxO] - navGrid.EffHeight[idxS]) > 2.2f)
                                    needFortRetract = true;
                            }
                            else
                            {
                                needFortRetract = true;
                            }
                        }

                        bool slotBad = !bothOnWall && (
                                       (useTerrain && !terrain.IsPassable(slotX, slotY))
                                       || (hasFortresses && !fortresses.IsOnWallTop(slotX, slotY) && fortresses.IsBlockedByClosedGate(slotX, slotY, faction[i])));
                        if (!slotBad && !bothOnWall && useTerrain)
                            slotBad = !terrain.IsGroundSegmentPassable(origX, origY, slotX, slotY, false);
                        if (!slotBad && needFortRetract)
                            slotBad = !navGrid.IsDirectLineClear(origX, origY, slotX, slotY, hasFortresses, terrain, fortresses);

                        if (slotBad)
                        {
                            float lo = 0.0f, hi = 1.0f;
                            for (int b = 0; b < 6; b++)
                            {
                                float mid = (lo + hi) * 0.5f;
                                float mx = origX + (slotX - origX) * mid;
                                float my = origY + (slotY - origY) * mid;
                                bool mOk = (!useTerrain || terrain.IsGroundSegmentPassable(origX, origY, mx, my, false))
                                           && (!hasFortresses || fortresses.IsOnWallTop(mx, my) || !fortresses.IsBlockedByClosedGate(mx, my, faction[i]));
                                if (mOk && needFortRetract)
                                    mOk = navGrid.IsDirectLineClear(origX, origY, mx, my, hasFortresses, terrain, fortresses);
                                if (mOk) lo = mid; else hi = mid;
                            }
                            // Leave a small clearance margin before the cliff line so soldiers never press into it.
                            lo = MathF.Max(0.0f, lo - 0.06f);
                            slotX = origX + (slotX - origX) * lo;
                            slotY = origY + (slotY - origY) * lo;
                        }
                    }
                }

                float toSlotX = slotX - sPx;
                float toSlotY = slotY - sPy;
                float distToSlot = MathF.Sqrt(toSlotX * toSlotX + toSlotY * toSlotY);
                float myEffH = hasFortresses ? EffH[i] : 0.0f;
                byte myFlags = hasFortresses ? FortFlags[i] : (byte)0;
                bool myNearFort = (myFlags & FortressFieldCs.FlagNearFort) != 0;
                bool myOnWall = (myFlags & FortressFieldCs.FlagOnWallTop) != 0;
                bool myOnRampOrLadder = (myFlags & (FortressFieldCs.FlagOnInnerRamp | FortressFieldCs.FlagOnLadder)) != 0;
                bool myInWater = useTerrain && terrain.GetWaterDepth(sPx, sPy) > 0.05f;
                bool myNearObstacle = hasNav && navGrid.IsNearObstacleCell(sPx, sPy);

                float steerX = slotX;
                float steerY = slotY;
                bool inChokepoint = myOnWall || myOnRampOrLadder || myInWater || myNearObstacle;
                bool usingFlowNow = false;
                bool usedRampFunnel = false;

                // Destination-aware fixed-rail siege routing:
                // 1) Tier mismatch (ground <-> wall top): climb outer ladder / inner ramp UP, or descend via
                //    inner stone ramp (when targeting courtyard) / shortest ladder-or-breach (when targeting exterior).
                // 2) Exterior ground targeting INSIDE courtyard: if siege ladder is the only or shorter route (A1),
                //    immediately funnel onto the ladder fixed rail -> wall -> inner stone ramp -> courtyard!
                bool slotOnWall = hasFortresses && fortresses.IsOnWallTop(slotX, slotY);
                int myInsideFortId = hasFortresses ? fortresses.GetFortressContainingInterior(sPx, sPy) : -1;
                int destFortId = hasFortresses ? fortresses.GetFortressContainingInterior(sq.TargetX, sq.TargetY) : -1;
                if (destFortId == -1 && hasFortresses && slotOnWall)
                    destFortId = fortresses.GetFortressNearPoint(slotX, slotY, 2.0f);

                bool wantSiegeLadderClimb = false;
                if (hasFortresses && unit.CanClimbWalls && !myOnWall && !slotOnWall && destFortId != -1 && myInsideFortId != destFortId)
                {
                    wantSiegeLadderClimb = fortresses.ShouldClimbLadderIntoCourtyard(sPx, sPy, sq.TargetX, sq.TargetY, destFortId);
                }

                if (hasFortresses && unit.CanClimbWalls && (myOnWall != slotOnWall || wantSiegeLadderClimb))
                {
                    bool climbUp = wantSiegeLadderClimb || slotOnWall;
                    if (fortresses.FindReachableRampFunnel(
                            sPx, sPy, climbUp, sq.TargetX, sq.TargetY, destFortId,
                            out bool onRamp, out float rtx, out float rty, out float distEntry))
                    {
                        float engageRailDist = wantSiegeLadderClimb ? 14.0f : (myOnWall ? 8.5f : 12.0f);
                        bool railLosOk = onRamp || !useFlow
                            || (distEntry <= engageRailDist && navGrid.IsDirectLineClear(sPx, sPy, rtx, rty, hasFortresses, terrain, fortresses));
                        if (railLosOk)
                        {
                            steerX = rtx;
                            steerY = rty;
                            inChokepoint = true;
                            usedRampFunnel = true;
                        }
                    }
                }

                bool sameTierDest = !hasFortresses || (myOnWall == slotOnWall && !wantSiegeLadderClimb);
                bool inRallyZone = false;
                if (sDetourCd > 0.0f) sDetourCd = MathF.Max(0.0f, sDetourCd - dt);
                if (useFlow && !usedRampFunnel && hasDetour[i] == 0 && sStuck < 0.85f)
                {
                    float nearR = myOnWall ? 4.0f : (isRally ? MathF.Max(parkR, 8.5f) : 13.5f);
                    float dxT = sPx - sq.TargetX;
                    float dyT = sPy - sq.TargetY;
                    float distToTargetSq = dxT * dxT + dyT * dyT;
                    bool nearDest = (distToTargetSq <= nearR * nearR) || (!isRally && !myOnWall && distToSlot <= 10.5f);
                    // Never drop FlowField mid-river, mid-ladder, or while stuck on a corner so soldiers self-heal smoothly!
                    bool safeToDropFlow = (!myInWater && !myOnRampOrLadder && sStuck < 0.45f) || distToSlot <= 2.4f;
                    bool directToSlotClear = navGrid.IsDirectLineClear(sPx, sPy, slotX, slotY, hasFortresses, terrain, fortresses);
                    bool wallCornerSlotNeedAstar = myOnWall && slotOnWall && distToSlot > 2.2f && distToTargetSq <= 36.0f && !directToSlotClear;
                    bool wallDirectToSlot = myOnWall && slotOnWall && !isRally && safeToDropFlow && directToSlotClear;
                    bool readyToReform = wallDirectToSlot || (sameTierDest && nearDest && safeToDropFlow && directToSlotClear);
                    if (readyToReform)
                    {
                        inRallyZone = isRally && (distToSlot <= parkR + 1.2f);
                    }
                    else if (!wallCornerSlotNeedAstar && navGrid.SampleFlowField(sq.Id, sPx, sPy, myEffH, hasFortresses, terrain, fortresses, sFac, out float fx, out float fy, out bool ffChoke))
                    {
                        steerX = fx;
                        steerY = fy;
                        if (ffChoke) inChokepoint = true;
                        usingFlowNow = true;
                        float fdx = fx - sPx;
                        float fdy = fy - sPy;
                        float fDist = MathF.Sqrt(fdx * fdx + fdy * fdy);
                        float fwdFlowSpd = fDist > 0.05f ? (sVx * fdx + sVy * fdy) / fDist : 0.0f;
                        // Decay stuck timer when moving smoothly along FlowField; accumulate if stalled by a sub-grid obstacle!
                        if (fwdFlowSpd > 0.55f)
                            sStuck = MathF.Max(0.0f, sStuck - dt * 1.5f);
                        else if (sState != 2 && !sParked && !myOnRampOrLadder && distToSlot > 2.2f && fDist > 0.6f && fwdFlowSpd < 0.25f)
                        {
                            sStuck += dt * 0.9f;
                            if (sStuck >= 0.85f && sDetourCd <= 0.0f && hasNav)
                                OutNeedAstar[i] = 1;
                        }
                    }
                }
                else if (isRally && !usedRampFunnel && sameTierDest && !myInWater && !myOnRampOrLadder && sStuck < 0.45f && distToSlot <= parkR + 1.2f)
                {
                    inRallyZone = navGrid.IsDirectLineClear(sPx, sPy, slotX, slotY, hasFortresses, terrain, fortresses);
                }

                // Fallback straggler obstacle routing (skipped for engaged melee fighters, parked rally units, and flow marchers)
                if (useEnv && sState != 2 && !usedRampFunnel && !usingFlowNow && !sParked && !inRallyZone)
                {
                    bool directBlocked = distToSlot > 2.6f && !navGrid.IsDirectLineClear(sPx, sPy, slotX, slotY, hasFortresses, terrain, fortresses);

                    if (hasDetour[i] != 0)
                    {
                        if (!directBlocked && distToSlot < 6.0f)
                        {
                            OutClearDetour[i] = 1;
                        }
                        else
                        {
                            steerX = detourX[i];
                            steerY = detourY[i];
                        }
                    }
                    else if (directBlocked)
                    {
                        bool foundTrail = false;
                        for (int ti = sq.TrailStart + sq.TrailCount - 1; ti >= sq.TrailStart; ti--)
                        {
                            float bpx = trailX[ti];
                            float bpy = trailY[ti];
                            float dbsq = (bpx - sPx) * (bpx - sPx) + (bpy - sPy) * (bpy - sPy);
                            if (dbsq < 1.8f * 1.8f) continue;
                            if (navGrid.IsDirectLineClear(sPx, sPy, bpx, bpy, hasFortresses, terrain, fortresses))
                            {
                                steerX = bpx;
                                steerY = bpy;
                                foundTrail = true;
                                break;
                            }
                        }
                        if (!foundTrail)
                        {
                            if (navGrid.IsDirectLineClear(sPx, sPy, sq.AnchorX, sq.AnchorY, hasFortresses, terrain, fortresses))
                            {
                                steerX = sq.AnchorX;
                                steerY = sq.AnchorY;
                            }
                            else if (distToSlot > 6.0f)
                            {
                                sStuck += dt * 3.0f;
                            }
                        }
                    }

                    float ancDistSq = (sq.AnchorX - sq.TargetX) * (sq.AnchorX - sq.TargetX) + (sq.AnchorY - sq.TargetY) * (sq.AnchorY - sq.TargetY);
                    bool sqStatHere = sq.HasLongGoal == 0 && ancDistSq < 1.5f;
                    bool allowAstar = !sameTierDest || directBlocked || distToSlot > (sqStatHere ? 6.0f : 4.5f)
                        || (useFlow && sStuck >= 0.85f);
                    if (distToSlot > 2.2f && allowAstar)
                    {
                        bool followingDetour = hasDetour[i] != 0 && OutClearDetour[i] == 0;
                        float progressX = followingDetour ? steerX - sPx : toSlotX;
                        float progressY = followingDetour ? steerY - sPy : toSlotY;
                        float progressDistance = MathF.Max(0.01f, MathF.Sqrt(progressX * progressX + progressY * progressY));
                        float forwardSpeed = (sVx * progressX + sVy * progressY) / progressDistance;
                        bool makingProgress = followingDetour ? forwardSpeed > 0.25f : !directBlocked && forwardSpeed > 0.75f;
                        if (makingProgress)
                            sStuck = MathF.Max(0.0f, sStuck - dt * 1.5f);
                        else if (followingDetour || directBlocked || sVx * sVx + sVy * sVy < 0.42f)
                            sStuck += dt * (directBlocked ? 2.2f : 1.2f);

                        if (sStuck >= 0.85f && sDetourCd <= 0.0f && hasNav)
                            OutNeedAstar[i] = 1;
                    }
                    else
                    {
                        sStuck = MathF.Max(0.0f, sStuck - dt * 2.0f);
                    }
                }
                else if (sParked || inRallyZone)
                {
                    if (hasDetour[i] != 0) OutClearDetour[i] = 1;
                    sStuck = 0.0f;
                }

                float toSteerX = steerX - sPx;
                float toSteerY = steerY - sPy;
                float distToSteer = MathF.Sqrt(toSteerX * toSteerX + toSteerY * toSteerY);
                float myFwdX = MathF.Cos(sFacing);
                float myFwdY = MathF.Sin(sFacing);
                float marchDirX = distToSteer > 0.01f ? toSteerX / distToSteer : myFwdX;
                float marchDirY = distToSteer > 0.01f ? toSteerY / distToSteer : myFwdY;
                SteerDirX[i] = marchDirX;
                SteerDirY[i] = marchDirY;

                // Close-range mass & radius weighted soft-body separation + 2.2m brace ally check.
                // Same-faction soldiers pass cleanly through each other while moving, reforming, or traversing
                // stairs/walls/gates (zero jams!), and restore smooth same-tier separation once settled or engaged.
                float queryR = MathF.Max(myRadius + maxRadius, canBrace ? 2.25f : (isMounted ? 1.85f : 1.55f));
                int sepCount = spatialHash.QueryRadius(sPx, sPy, queryR, sepBuf, 24);
                float sepX = 0f, sepY = 0f;
                float relX = 0f, relY = 0f;
                float queueYieldMult = 1.0f;
                bool blockedByParkedAlly = false;
                bool hasParkedAllyAhead = false;
                bool hasNearbyAllyForBrace = false;
                bool myOnBridge = useTerrain && terrain.TrySampleBridge(sPx, sPy, out _);
                bool inNarrowCorridor = myOnWall || myOnRampOrLadder || myInWater || myOnBridge || inChokepoint;
                float anchorRemSq = (sq.AnchorX - sq.TargetX) * (sq.AnchorX - sq.TargetX) + (sq.AnchorY - sq.TargetY) * (sq.AnchorY - sq.TargetY);
                bool settlingFormation = !isRally && sq.HasLongGoal == 0 && sq.AttackTarget < 0 && sq.SiegeTargetWallId < 0
                    && !usingFlowNow && !usedRampFunnel && sq.ForceMarch == 0 && anchorRemSq <= 1.0f;
                bool reformingOverlap = !isRally && sq.AttackTarget < 0 && sq.SiegeTargetWallId < 0
                    && anchorRemSq <= 4.0f && distToSlot > 0.72f;
                bool allowPartialOverlap = sState != 2 && !sParked && !inRallyZone
                    && (inNarrowCorridor || usedRampFunnel || reformingOverlap);
                byte previousBypassSide = allyBypassSide[i];
                bool slowForwardProgress = sVx * marchDirX + sVy * marchDirY < maxSpeed * 0.65f;
                bool canBypassAlly = !allowPartialOverlap && !settlingFormation && !inNarrowCorridor && !usingFlowNow && !usedRampFunnel
                    && !isRouting && !sParked && sState != 2 && distToSteer > 1.45f
                    && (previousBypassSide != 0 || slowForwardProgress);
                byte bypassSide = 0;
                float nearestBlocker = float.PositiveInfinity;
                float allySepScale = inNarrowCorridor ? 0.36f : (settlingFormation ? 0.52f : 0.78f);
                float allyRelaxScale = inNarrowCorridor ? 0.20f : (settlingFormation ? 0.24f : 0.32f);

                for (int k = 0; k < sepCount; k++)
                {
                    int otherId = sepBuf[k];
                    if (otherId == i) continue;
                    if (hasFortresses && MathF.Abs(myEffH - EffH[otherId]) > MeleeHeightIsolation) continue;
                    float dx = sPx - shPx[otherId];
                    float dy = sPy - shPy[otherId];
                    float distSq = dx * dx + dy * dy;
                    bool isAlly = shFac[otherId] == sFac;

                    if (canBrace && isAlly && distSq <= 2.2f * 2.2f)
                        hasNearbyAllyForBrace = true;

                    byte oUt = unitTypeId[otherId];
                    float fullMinSep = myRadius + unitStats[oUt].Radius;

                    // Open ground & normal road march keep FULL ally spacing (no overlap!).
                    // Only in narrow corridors (bridges/gates/walls/fords/passes), active formation reforming,
                    // faster mounted units overtaking slower foot soldiers during ForceMarch/Sprint/Attack,
                    // or two different friendly squads crossing paths do we allow CONTROLLED PARTIAL OVERLAP
                    // (~56% min radius kept solid -> soldiers always expose half their silhouette so army strength stays readable!).
                    bool crossingOtherSquad = isAlly && sState != 2 && !sParked && squadId[otherId] != squadId[i]
                        && (velX[otherId] * marchDirX + velY[otherId] * marchDirY < maxSpeed * 0.30f);
                    bool speedClassOvertake = isAlly && sState != 2 && !sParked
                        && (sq.ForceMarch != 0 || sq.AttackTarget >= 0)
                        && (isMounted != unitStats[oUt].IsMounted);
                    bool partialOverlapHere = isAlly && (allowPartialOverlap || crossingOtherSquad || speedClassOvertake);
                    float minSep = partialOverlapHere ? (fullMinSep * 0.56f) : fullMinSep;
                    float minSepSq = minSep * minSep;
                    if (canBypassAlly && isAlly && !partialOverlapHere && distSq > 0.00001f && distSq < nearestBlocker)
                    {
                        float ahead = -dx * marchDirX - dy * marchDirY;
                        float lateral = dx * marchDirY - dy * marchDirX;
                        float extraClearance = previousBypassSide == 0 ? 0.05f : 0.12f;
                        if (ahead > 0.0f && ahead < minSep + 0.45f && MathF.Abs(lateral) < minSep + extraClearance)
                        {
                            nearestBlocker = distSq;
                            // A different neighbor becoming closest must not reverse an active bypass.
                            bypassSide = previousBypassSide;
                            if (bypassSide == 0)
                            {
                                bool turnLeft = MathF.Abs(lateral) < 0.05f ? (i & 1) == 0 : lateral < 0.0f;
                                bypassSide = turnLeft ? (byte)1 : (byte)2;
                            }
                        }
                    }
                    if (distSq < minSepSq)
                    {
                        float pushX, pushY, dist;
                        if (distSq < 0.00001f)
                        {
                            float ang = ((i * 73 + otherId * 19) % 360) * (MathF.PI / 180.0f);
                            pushX = MathF.Cos(ang);
                            pushY = MathF.Sin(ang);
                            dist = 0.0f;
                        }
                        else
                        {
                            dist = MathF.Sqrt(distSq);
                            float invD = 1.0f / dist;
                            pushX = dx * invD;
                            pushY = dy * invD;
                        }
                        float oMass = unitStats[oUt].Mass;
                        float massPushMult = (oMass / (myMass + oMass)) * 2.0f;
                        float ov = (minSep - dist) / minSep;
                        float sepW = (isAlly ? (partialOverlapHere ? 0.46f : allySepScale) : 1.0f) * massPushMult;
                        if (isAlly && myInWater && useTerrain && terrain.GetWaterDepth(shPx[otherId], shPy[otherId]) <= 0.05f)
                            sepW *= 0.35f;
                        // During partial-overlap crossing, bias push slightly sideways so crossing units slip past without deadlocking
                        if (partialOverlapHere)
                        {
                            float sideSign = ((i ^ otherId) & 1) == 0 ? 1.0f : -1.0f;
                            pushX = pushX * 0.72f + (-marchDirY * sideSign) * 0.28f;
                            pushY = pushY * 0.72f + (marchDirX * sideSign) * 0.28f;
                        }
                        sepX += pushX * (ov * sepW);
                        sepY += pushY * (ov * sepW);
                        float relD = minSep * 0.92f;
                        if (dist < relD)
                        {
                            float rs = (relD - dist) * (isAlly ? (partialOverlapHere ? 0.24f : allyRelaxScale) : 0.36f) * massPushMult;
                            if (isAlly && myInWater && useTerrain && terrain.GetWaterDepth(shPx[otherId], shPy[otherId]) <= 0.05f)
                                rs *= 0.35f;
                            relX += pushX * rs;
                            relY += pushY * rs;
                        }
                    }

                    if (inRallyZone && isAlly && distSq > 0.001f)
                    {
                        if (rallyParked[otherId] != 0 && distSq < 1.55f * 1.55f)
                        {
                            float invDp = 1.0f / MathF.Sqrt(distSq);
                            float aheadDot = ((-dx) * invDp) * marchDirX + ((-dy) * invDp) * marchDirY;
                            if (aheadDot > 0.30f)
                            {
                                hasParkedAllyAhead = true;
                                if (distSq < 1.35f * 1.35f && aheadDot > 0.45f)
                                    blockedByParkedAlly = true;
                            }
                        }
                    }
                }

                float relLenSq = relX * relX + relY * relY;
                if (relLenSq > MaxRelaxStep * MaxRelaxStep)
                {
                    float scale = MaxRelaxStep / MathF.Sqrt(relLenSq);
                    relX *= scale;
                    relY *= scale;
                }
                RelaxX[i] = relX;
                RelaxY[i] = relY;

                // Enemy tracking for melee engagement & facing lock (exact uncapped native C# scan!)
                int nearestEnemyId = -1;
                float nearestEnemyDistSq = float.PositiveInfinity;
                int frontEnemyId = -1;
                float frontEnemyDistSq = float.PositiveInfinity;

                bool canAutoEngage = sq.ForceMarch == 0 || sq.AttackTarget >= 0;
                if (canAutoEngage && sq.EnemyWithinMelee != 0 && !isRouting && sq.AttackTarget >= -1)
                {
                    float rearContactSq = (meleeRange + 0.1f) * (meleeRange + 0.1f);
                    float enemyR = (isMeleeUnit && canAutoEngage) ? MathF.Max(isMounted ? 5.2f : EngageDetectRadius, meleeRange + 0.65f) : MathF.Max(1.55f, meleeRange + 0.65f);
                    spatialHash.FindEngagementTargets(
                        sPx, sPy, enemyR, sFac,
                        myFwdX, myFwdY, VisionArcDot, rearContactSq, frontCheckRangeSq,
                        hasFortresses, myEffH, EffH, MeleeHeightIsolation,
                        sq.AttackTarget, squadId, squads,
                        out nearestEnemyId, out nearestEnemyDistSq, out frontEnemyId, out frontEnemyDistSq);
                }

                // Dynamic rally parking:
                // - On open ground (non-retracted sunflower slot): walk right into own collision-free slot (<=0.75m),
                //   only yielding to parked allies within 2.0m of own slot — NEVER freezes 10m away in an open field!
                // - On cramped ledges/walls (retracted slot): pack tightly against parked allies within parkR.
                bool isParkedNow = false;
                if (isRally && sq.HasLongGoal == 0)
                {
                    if (inRallyZone)
                    {
                        float maxBlockParkDist = rallySlotRetracted ? parkR : 2.1f;
                        if (sParked)
                        {
                            if (distToSlot <= 0.95f || (hasParkedAllyAhead && distToSlot <= maxBlockParkDist + 0.8f))
                                isParkedNow = true;
                            else
                                sParked = false;
                        }
                        else if (distToSlot <= 0.70f || (blockedByParkedAlly && distToSlot <= maxBlockParkDist))
                        {
                            sParked = true;
                            isParkedNow = true;
                        }
                        else sParked = false;
                    }
                    else sParked = false;
                }
                else sParked = false;

                float desVx = 0f, desVy = 0f;
                int newEngagedId = -1;
                byte newState;
                if (isRouting)
                {
                    // Routing / Shattered soldiers abandon formation slots & flee along routDir at 1.18x speed!
                    isParkedNow = false;
                    sParked = false;
                    float rdx = routDirX[i];
                    float rdy = routDirY[i];
                    float rLenSq = rdx * rdx + rdy * rdy;
                    if (rLenSq < 0.001f) { rdx = sFac == 0 ? -1.0f : 1.0f; rdy = 0.0f; }
                    else { float invR = 1.0f / MathF.Sqrt(rLenSq); rdx *= invR; rdy *= invR; }
                    float routSpd = maxSpeed * 1.18f;
                    desVx = rdx * routSpd;
                    desVy = rdy * routSpd;
                    newState = 1;
                }
                else
                {
                    float steerTolerance = hasDetour[i] != 0 && OutClearDetour[i] == 0 ? 0.025f : (settlingFormation ? 0.22f : 0.08f);
                    bool settledByCrowd = settlingFormation && sStuck >= 1.15f && distToSlot <= 2.2f;
                    if (!isParkedNow && !settledByCrowd && distToSteer > steerTolerance)
                    {
                        // Hustle into formation slots noticeably faster when reforming/stretching/rotating in place
                        bool reformingFormation = !isRally && !usingFlowNow && sq.HasLongGoal == 0 && sq.ForceMarch == 0 && distToSlot > 0.55f;
                        float slotCapSpeed = reformingFormation ? maxSpeed * 1.30f : maxSpeed;
                        float arriveGain = reformingFormation ? 5.4f : 4.2f;
                        float seekSpd = (usingFlowNow || usedRampFunnel || (isRally && distToSteer > 1.8f))
                            ? maxSpeed
                            : MathF.Min(slotCapSpeed, distToSteer * arriveGain);
                        float scale = (seekSpd * queueYieldMult) / distToSteer;
                        desVx = toSteerX * scale;
                        desVy = toSteerY * scale;
                        if (bypassSide != 0 && slowForwardProgress)
                        {
                            float side = bypassSide == 1 ? 1.0f : -1.0f;
                            desVx = seekSpd * (marchDirX * 0.35f - marchDirY * side);
                            desVy = seekSpd * (marchDirY * 0.35f + marchDirX * side);
                        }
                    }
                    else if (hasFortresses && !usedRampFunnel && !usingFlowNow && fortresses.GetWallMouthClearanceNudge(sPx, sPy, i, myOnWall, out float mnx, out float mny))
                    {
                        desVx = mnx * (maxSpeed * 0.55f);
                        desVy = mny * (maxSpeed * 0.55f);
                        isParkedNow = false;
                    }

                    if (isMeleeUnit && canAutoEngage && sq.EnemyWithinMelee != 0 && nearestEnemyId != -1)
                    {
                        int chosenId = frontEnemyId != -1 ? frontEnemyId : nearestEnemyId;
                        float chosenDistSq = frontEnemyId != -1 ? frontEnemyDistSq : nearestEnemyDistSq;
                        // Never lock onto or try to melee-chase an enemy across a solid stone fortress wall!
                        bool blockedByWall = false;
                        if (hasFortresses && myNearFort && !myOnWall)
                        {
                            float exW = shPx[chosenId];
                            float eyW = shPy[chosenId];
                            if (fortresses.IsOnWallTop(0.5f * (sPx + exW), 0.5f * (sPy + eyW))
                                || fortresses.IsOnWallTop(sPx + (exW - sPx) * 0.33f, sPy + (eyW - sPy) * 0.33f)
                                || fortresses.IsOnWallTop(sPx + (exW - sPx) * 0.67f, sPy + (eyW - sPy) * 0.67f))
                                blockedByWall = true;
                        }
                        bool withinLeash = !blockedByWall && (distToSlot <= MaxSlotLeash || chosenDistSq <= 6.25f);
                        if (withinLeash)
                        {
                            newEngagedId = chosenId;
                            if (chosenDistSq <= engageHoldDistSq && (!isMounted || chargeLevel[i] < 0.45f))
                            {
                                desVx = 0f;
                                desVy = 0f;
                                newState = 2;
                            }
                            else
                            {
                                float ex = shPx[chosenId] - sPx;
                                float ey = shPy[chosenId] - sPy;
                                float de = MathF.Sqrt(ex * ex + ey * ey);
                                if (de > 0.001f)
                                {
                                    float invDe = maxSpeed / de;
                                    desVx = ex * invDe;
                                    desVy = ey * invDe;
                                }
                                float engLim = meleeRange + 0.45f;
                                newState = chosenDistSq <= engLim * engLim ? (byte)2 : (byte)1;
                            }
                        }
                        else
                        {
                            newState = distToSlot > 0.25f ? (byte)1 : (byte)0;
                        }
                    }
                    else
                    {
                        float nearLim = meleeRange + 0.25f;
                        if (nearestEnemyId != -1 && nearestEnemyDistSq <= nearLim * nearLim)
                        {
                            newEngagedId = frontEnemyId != -1 ? frontEnemyId : nearestEnemyId;
                            newState = 2;
                        }
                        else
                        {
                            newState = isParkedNow ? (byte)0 : (distToSlot > 0.25f ? (byte)1 : (byte)0);
                        }
                    }

                    if (newEngagedId != -1)
                    {
                        isParkedNow = false;
                        sParked = false;
                    }
                }

                // Terrain & fortress speed modifiers
                float terrainMult = 1.0f;
                float driftX = 0f, driftY = 0f;
                bool inShallowWater = false;
                bool breaksCavalryChargeWater = false;
                float slopeDot = 0.0f;
                float slopeSqNow = 0.0f;
                if (useEnv)
                {
                    if (useTerrain)
                    {
                        float desLenSq = desVx * desVx + desVy * desVy;
                        if (desLenSq > 0.0001f && !myOnWall)
                        {
                            float invDl = 1.0f / MathF.Sqrt(desLenSq);
                            terrain.GetGradient(sPx, sPy, out float gx, out float gy);
                            slopeSqNow = gx * gx + gy * gy;
                            slopeDot = (desVx * invDl) * gx + (desVy * invDl) * gy;
                            // Realistic alpine climb drag: steep rocky slopes heavily slow climbs, especially for mounted cavalry!
                            float upDragK = isMounted ? (SlopeUpK * 1.42f) : (SlopeUpK * 1.18f);
                            float steepExtra = slopeDot > 0.28f ? (slopeDot - 0.28f) * (isMounted ? 0.55f : 0.30f) : 0.0f;
                            float minSlope = isMounted ? 0.30f : 0.40f;
                            float slopeFactor = Math.Clamp(
                                1.0f - upDragK * MathF.Max(0f, slopeDot) - steepExtra + SlopeDownK * MathF.Max(0f, -slopeDot),
                                minSlope, SlopeMaxFactor);
                            // Horses cannot sprint at full gallop up steep rocky mountain slopes (> ~19°)
                            if (isMounted && sqSprint && slopeDot > 0.34f)
                                slopeFactor *= 0.78f;
                            if (isMounted && slopeDot < -0.04f && chargeLevel[i] >= 0.20f)
                            {
                                float cavDownSurge = Math.Clamp(1.0f + (-slopeDot) * (0.50f + 0.38f * chargeLevel[i]), 1.0f, 1.38f);
                                slopeFactor *= cavDownSurge;
                            }
                            terrainMult *= slopeFactor;
                        }
                        bool onBridge = terrain.TrySampleBridge(sPx, sPy, out _);
                        float wd = onBridge ? 0.0f : terrain.GetWaterDepth(sPx, sPy);
                        float roadMult = onBridge ? 1.18f : 1.0f;
                        if (!onBridge && terrain.IsInfiniteStream && (wd <= 0.05f || terrain.RiverFrozen) && !myOnWall && newEngagedId < 0 && !isRouting &&
                            (myFlags & (FortressFieldCs.FlagOnLadder | FortressFieldCs.FlagOnRubble | FortressFieldCs.FlagOnInnerRamp)) == 0)
                        {
                            roadMult = terrain.RoadSpeed(sPx, sPy);
                            if (roadMult <= 1.01f && sq.OnRoad != 0)
                            {
                                float adx = sPx - sq.AnchorX;
                                float ady = sPy - sq.AnchorY;
                                if (adx * adx + ady * ady <= 14.0f * 14.0f)
                                    roadMult = 1.20f;
                            }
                        }
                        if (roadMult > 1.001f) terrainMult *= roadMult;
                        // Seasonal snow/rain drag (softer on paved roads so roads stay valuable in winter).
                        if (terrain.EnvSpeedMult < 0.999f)
                            terrainMult *= roadMult > 1.01f ? (0.5f + 0.5f * terrain.EnvSpeedMult) : terrain.EnvSpeedMult;
                        if (wd > 0.05f)
                        {
                            if (terrain.RiverFrozen)
                            {
                                // Frozen winter river: walkable solid ice (no wading penalty or flow drift!).
                                terrainMult *= 0.95f;
                            }
                            else
                            {
                                inShallowWater = true;
                                // Stage 4: 5-Tier Tactical Wading Physics
                                //   Tier 1 Mountain Creek (wd <= 0.55m): light slowdown (0.82x foot / 0.76x cav), does NOT kill cavalry charge!
                                //   Tier 2 Small Tributary (0.55..0.82m): moderate wading (0.64x foot / 0.48x cav), BREAKS cavalry charge!
                                //   Tier 3 Medium Stream / Ford (0.82..1.0m): heavy wading (0.50x foot / 0.36x cav), breaks charge!
                                //   Tier 4/5 Deep River & Lakes (> 1.0m): impassable in NavGrid; emergency wading (0.25x / 0.22x).
                                bool isDeep = wd > 1.0f;
                                bool isCreek = wd <= 0.55f;
                                bool isMidStream = !isCreek && !isDeep && wd > 0.82f;
                                breaksCavalryChargeWater = !isCreek;
                                if (isDeep)
                                    terrainMult *= isMounted ? 0.22f : DeepWaterSpeedFactor;
                                else if (isCreek)
                                    terrainMult *= isMounted ? 0.76f : 0.82f;
                                else if (isMidStream)
                                    terrainMult *= isMounted ? 0.36f : 0.50f;
                                else
                                    terrainMult *= isMounted ? 0.48f : 0.64f;
                                // Never stack steep riverbank slope penalty on top of deep-water wading to near-zero speed.
                                float minWaterMult = isDeep ? (isMounted ? 0.20f : 0.24f) : (isCreek ? 0.58f : (isMounted ? 0.34f : 0.40f));
                                if (terrainMult < minWaterMult) terrainMult = minWaterMult;
                                terrain.GetWaterFlow(sPx, sPy, out float wfx, out float wfy);
                                // Flow vector magnitude encodes real Manning slope-driven velocity (0 in lakes, strong in steep rapids!)
                                float driftScale = (usingFlowNow || hasDetour[i] != 0 || isRally)
                                    ? (WaterFlowDrift * 0.25f)
                                    : (isDeep ? WaterFlowDrift * 1.15f : (isCreek ? WaterFlowDrift * 0.55f : WaterFlowDrift));
                                driftX = wfx * driftScale;
                                driftY = wfy * driftScale;
                            }
                        }
                    }
                    if (myNearFort)
                    {
                        if ((myFlags & FortressFieldCs.FlagOnLadder) != 0)
                            terrainMult *= LadderSpeedFactor;
                        else if ((myFlags & FortressFieldCs.FlagOnRubble) != 0)
                            terrainMult *= RubbleSpeedFactor;
                    }
                    desVx *= terrainMult;
                    desVy *= terrainMult;
                }

                // Cavalry inertia: attenuate forward speed when turning sharply (> 45 deg)
                if (isMounted)
                {
                    float dLenSq = desVx * desVx + desVy * desVy;
                    if (dLenSq > 0.04f)
                    {
                        float invD = 1.0f / MathF.Sqrt(dLenSq);
                        float cosTurn = (desVx * invD) * myFwdX + (desVy * invD) * myFwdY;
                        if (cosTurn < 0.707f)
                        {
                            float turnSlow = Math.Clamp(0.35f + 0.65f * MathF.Max(0f, cosTurn), 0.35f, 1.0f);
                            desVx *= turnSlow;
                            desVy *= turnSlow;
                        }
                    }
                }

                // A steep submerged bank can reduce wading speed below the current.
                // Keep enough forward speed to reach the next waypoint while still drifting.
                float swimIntentSq = desVx * desVx + desVy * desVy;
                float driftLenSq = driftX * driftX + driftY * driftY;
                float maxDriftSq = swimIntentSq * (0.65f * 0.65f);
                if (swimIntentSq > 0.000001f && driftLenSq > maxDriftSq)
                {
                    float scale = MathF.Sqrt(maxDriftSq / driftLenSq);
                    driftX *= scale;
                    driftY *= scale;
                }

                float sepStr = isParkedNow ? SeparationStrength * 0.28f : (inChokepoint ? SeparationStrength * 0.45f : SeparationStrength);
                float sepVx = sepX * sepStr;
                float sepVy = sepY * sepStr;
                float maxSepV = maxSpeed * (isParkedNow ? 0.35f : (inChokepoint ? 0.75f : 1.4f));
                float sepVLenSq = sepVx * sepVx + sepVy * sepVy;
                if (sepVLenSq > maxSepV * maxSepV)
                {
                    float sc = maxSepV / MathF.Sqrt(sepVLenSq);
                    sepVx *= sc;
                    sepVy *= sc;
                }

                float tgtVx = desVx + sepVx + driftX;
                float tgtVy = desVy + sepVy + driftY;
                float speedCap = inShallowWater
                    ? maxSpeed * (breaksCavalryChargeWater ? (isMounted ? 0.50f : 0.72f) : (isMounted ? 0.80f : 0.86f))
                    : maxSpeed * MathF.Max(1.0f, terrainMult) * 1.25f;
                float tgtLenSq = tgtVx * tgtVx + tgtVy * tgtVy;
                if (tgtLenSq > speedCap * speedCap)
                {
                    float sc = speedCap / MathF.Sqrt(tgtLenSq);
                    tgtVx *= sc;
                    tgtVy *= sc;
                }

                float accelAlpha = Math.Clamp(unit.Accel * dt, 0.0f, 1.0f);
                float newVx = sVx + (tgtVx - sVx) * accelAlpha;
                float newVy = sVy + (tgtVy - sVy) * accelAlpha;

                // Finite angular turn rate
                float targetFacing = sq.AnchorFacing;
                float turnRate = unit.TurnRate;
                if (isRouting)
                {
                    if (newVx * newVx + newVy * newVy > 0.04f)
                        targetFacing = MathF.Atan2(newVy, newVx);
                }
                else if (newEngagedId != -1)
                {
                    float tx = shPx[newEngagedId] - sPx;
                    float ty = shPy[newEngagedId] - sPy;
                    float tLenSq = tx * tx + ty * ty;
                    if (tLenSq > 0.0001f)
                    {
                        float invT = 1.0f / MathF.Sqrt(tLenSq);
                        float dtx = tx * invT;
                        float dty = ty * invT;
                        targetFacing = MathF.Atan2(dty, dtx);
                        turnRate = isMounted ? unit.TurnRate : MathF.Min(unit.TurnRate, (dtx * myFwdX + dty * myFwdY) < -0.25f ? RearTurnRate : EngagedTurnRate);
                    }
                    else turnRate = isMounted ? unit.TurnRate : MathF.Min(unit.TurnRate, EngagedTurnRate);
                }
                else if (newVx * newVx + newVy * newVy > 0.36f && distToSlot > 0.7f && !isParkedNow)
                {
                    targetFacing = MathF.Atan2(newVy, newVx);
                }
                else if (isParkedNow)
                {
                    targetFacing = sq.FinalFacing;
                }

                float angDiff = AngleDifference(sFacing, targetFacing);
                float maxStep = turnRate * dt;
                float newFacing = WrapAngle(sFacing + Math.Clamp(angDiff, -maxStep, maxStep));

                // Cavalry charge build-up & terrain suppression
                float nextChg = 0.0f;
                float nextChgDist = 0.0f;
                if (isMounted && unit.ChargeBuildDist > 0.0f && !isRouting)
                {
                    bool onRubble = myNearFort && (myFlags & FortressFieldCs.FlagOnRubble) != 0;
                    // Prohibit cavalry charges in Tier 2+ rivers (wd > 0.55m), rubble, uphill (> ~8°), or steep crags (> ~24°)
                    // Shallow Tier 1 mountain creeks (wd <= 0.55m) only slightly slow cavalry without killing momentum!
                    if (breaksCavalryChargeWater || onRubble || slopeDot > 0.14f || slopeSqNow > 0.44f * 0.44f)
                    {
                        nextChg = 0.0f;
                        nextChgDist = 0.0f;
                    }
                    else
                    {
                        float spd = MathF.Sqrt(newVx * newVx + newVy * newVy);
                        float nfX = MathF.Cos(newFacing);
                        float nfY = MathF.Sin(newFacing);
                        float align = spd > 0.01f ? ((newVx * nfX + newVy * nfY) / spd) : 0.0f;
                        if (spd >= maxSpeed * unit.ChargeSpeedRatio && align > 0.80f)
                        {
                            float downBonus = slopeDot < -0.05f ? 1.25f : 1.0f;
                            float sprintBonus = (sqSprint && myStamina > StaminaSystem.SprintActiveMinSoldier) ? 1.25f : 1.0f;
                            nextChgDist = MathF.Min(unit.ChargeBuildDist, chargeDistAccum[i] + spd * dt * downBonus * sprintBonus);
                            nextChg = Math.Clamp(nextChgDist / unit.ChargeBuildDist, 0.0f, 1.0f);
                        }
                        else
                        {
                            nextChg = MathF.Max(0.0f, chargeLevel[i] - dt * 1.4f);
                            nextChgDist = nextChg * unit.ChargeBuildDist;
                        }
                    }
                }

                // Infantry anti-cavalry bracing (stationary STEADY infantry with >=1 ally within 2.2m, not in water)
                float nextBrace = 0.0f;
                if (canBrace)
                {
                    float spdSqNow = newVx * newVx + newVy * newVy;
                    if (mState == 0 && !inShallowWater && spdSqNow < 0.45f * 0.45f && hasNearbyAllyForBrace)
                        nextBrace = MathF.Min(1.0f, braceFactor[i] + dt * 1.5f);
                    else
                        nextBrace = MathF.Max(0.0f, braceFactor[i] - dt * 3.0f);
                }

                // Knockback exponential decay
                float nextKbX = knockbackX[i] * knockbackDecay;
                float nextKbY = knockbackY[i] * knockbackDecay;
                if (nextKbX * nextKbX + nextKbY * nextKbY < 0.0025f) { nextKbX = 0f; nextKbY = 0f; }

                OutVelX[i] = newVx;
                OutVelY[i] = newVy;
                OutFacing[i] = newFacing;
                OutState[i] = newState;
                OutEngaged[i] = newEngagedId;
                OutRallyParked[i] = sParked ? (byte)1 : (byte)0;
                OutAllyBypassSide[i] = isParkedNow || newEngagedId != -1 ? (byte)0 : bypassSide;
                OutStuckTimer[i] = sStuck;
                OutDetourCd[i] = sDetourCd;
                OutChargeLevel[i] = nextChg;
                OutChargeDistAccum[i] = nextChgDist;
                OutBraceFactor[i] = nextBrace;
                OutKnockbackX[i] = nextKbX;
                OutKnockbackY[i] = nextKbY;
            }
        }
        RunRange(n, SteerRange);

        // Pass 2: Integration + terrain/wall/gate hard blocking, tangent slide & rescue (Parallel.For)
        void IntegrateRange(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (alive[i] == 0) continue;
                int sqi = squadId[i];
                if ((uint)sqi < (uint)sqLen)
                {
                    ref readonly var sq = ref squads[sqi];
                    if (sq.SimActive == 0 || sq.IdleSleep != 0) continue;
                }

                float vx = OutVelX[i];
                float vy = OutVelY[i];
                float px = posX[i];
                float py = posY[i];
                float relXStep = RelaxX[i];
                float relYStep = RelaxY[i];
                bool canClimbWalls = unitStats[unitTypeId[i]].CanClimbWalls;
                int myFaction = faction[i];

                // Never let allied collision-box relaxation shove a soldier into an impassable cliff, deep water, or wall!
                if (useEnv && (relXStep * relXStep + relYStep * relYStep) > 0.000001f)
                {
                    if (!CheckStepFast(px, py, px + relXStep, py + relYStep, i, canClimbWalls, myFaction, useTerrain, hasFortresses, terrain, fortresses))
                    {
                        relXStep = 0.0f;
                        relYStep = 0.0f;
                    }
                }

                float walkX = vx * dt + relXStep;
                float walkY = vy * dt + relYStep;
                float stepX = walkX + knockbackX[i] * knockbackTravel;
                float stepY = walkY + knockbackY[i] * knockbackTravel;
                // Deep rivers remain traversable at wading speed. A melee impulse alone
                // cannot shove a unit across the deep-water boundary.
                bool protectBank = useTerrain && (knockbackX[i] != 0f || knockbackY[i] != 0f)
                    && !IsDeepWater(terrain, px, py) && !IsDeepWater(terrain, px + walkX, py + walkY);
                if (protectBank && IsDeepWater(terrain, px + stepX, py + stepY))
                {
                    stepX = walkX;
                    stepY = walkY;
                }

                if (!useEnv)
                {
                    OutPosX[i] = px + stepX;
                    OutPosY[i] = py + stepY;
                    continue;
                }

                float stepLenSq = stepX * stepX + stepY * stepY;
                if (stepLenSq < 0.0000001f) continue;

                float nx = px + stepX;
                float ny = py + stepY;
                bool stepOk = CheckStepFast(px, py, nx, ny, i, canClimbWalls, myFaction, useTerrain, hasFortresses, terrain, fortresses);
                if (stepOk)
                {
                    OutPosX[i] = nx;
                    OutPosY[i] = ny;
                    continue;
                }

                GetBlockingNormal(px, py, nx, ny, useTerrain, hasFortresses, terrain, fortresses, out float nrmX, out float nrmY);
                float into = stepX * nrmX + stepY * nrmY;
                float slideX = into < 0.0f ? stepX - nrmX * into : stepX;
                float slideY = into < 0.0f ? stepY - nrmY * into : stepY;
                // Choose tangent slide smoothly aligned with the soldier's own FlowField/steer direction (prevents corner flip-flop!).
                if (slideX * slideX + slideY * slideY < stepLenSq * 0.20f && stepLenSq > 0.00001f)
                {
                    float tangX = -nrmY;
                    float tangY = nrmX;
                    float gdX = SteerDirX[i];
                    float gdY = SteerDirY[i];
                    float td = tangX * gdX + tangY * gdY;
                    if (td < -0.05f || (MathF.Abs(td) <= 0.05f && (i & 1) == 1))
                    {
                        tangX = -tangX;
                        tangY = -tangY;
                    }
                    float mag = MathF.Sqrt(stepLenSq) * 0.88f;
                    slideX = tangX * mag;
                    slideY = tangY * mag;
                }

                float sx = px + slideX;
                float sy = py + slideY;
                if ((!protectBank || !IsDeepWater(terrain, sx, sy))
                    && CheckStepFast(px, py, sx, sy, i, canClimbWalls, myFaction, useTerrain, hasFortresses, terrain, fortresses))
                {
                    px = sx;
                    py = sy;
                }
                else
                {
                    // Try opposite tangent once in case primary tangent hit an adjacent concave corner face.
                    float sx2 = px - slideX;
                    float sy2 = py - slideY;
                    if ((!protectBank || !IsDeepWater(terrain, sx2, sy2))
                        && CheckStepFast(px, py, sx2, sy2, i, canClimbWalls, myFaction, useTerrain, hasFortresses, terrain, fortresses))
                    {
                        px = sx2;
                        py = sy2;
                    }
                }

                float vInto = vx * nrmX + vy * nrmY;
                if (vInto < 0.0f)
                {
                    vx -= nrmX * vInto;
                    vy -= nrmY * vInto;
                }

                // Safety rescue ONLY back onto the SAME elevation side (never teleport across a thin cliff or wall!).
                bool curValid = (!useTerrain || terrain.IsPassable(px, py))
                                && (!hasFortresses || (FortFlags[i] & FortressFieldCs.FlagClosedGate) == 0);
                if (!curValid)
                {
                    float refH = hasFortresses ? EffH[i] : TerrainH[i];
                    GetBlockingNormal(px, py, px, py, useTerrain, hasFortresses, terrain, fortresses, out float rnx, out float rny);
                    bool rescued = false;
                    float testX = px;
                    float testY = py;
                    for (int k = 0; k < 6; k++)
                    {
                        testX += rnx * 0.30f;
                        testY += rny * 0.30f;
                        bool nowOk = (!useTerrain || terrain.IsPassable(testX, testY))
                                     && (!hasFortresses || fortresses.IsOnWallTop(testX, testY) || !fortresses.IsBlockedByClosedGate(testX, testY, faction[i]));
                        if (nowOk)
                        {
                            float candH = useTerrain ? terrain.GetHeight(testX, testY) : 0.0f;
                            if (MathF.Abs(candH - refH) <= 1.6f)
                            {
                                px = testX;
                                py = testY;
                                rescued = true;
                                break;
                            }
                        }
                    }
                    if (!rescued && hasNav && navGrid.SnapToPassableSameSide(px, py, refH, 8, terrain, fortresses, out float safeX, out float safeY))
                    {
                        px = safeX;
                        py = safeY;
                    }
                    float rvInto = vx * rnx + vy * rny;
                    if (rvInto < 0.0f)
                    {
                        vx -= rnx * rvInto;
                        vy -= rny * rvInto;
                    }
                }

                if (hasNav && OutState[i] == 1 && OutRallyParked[i] == 0 && OutEngaged[i] == -1)
                {
                    float forwardStep = (px - posX[i]) * SteerDirX[i] + (py - posY[i]) * SteerDirY[i];
                    if (forwardStep < dt * 0.25f)
                    {
                        // A brief advance before the next collision does not make up for a slide back from the bank.
                        OutStuckTimer[i] = MathF.Max(stuckTimer[i], OutStuckTimer[i]) + dt * 8.0f;
                        if (OutStuckTimer[i] >= 0.85f && OutDetourCd[i] <= 0.0f)
                            OutNeedAstar[i] = 1;
                    }
                }

                OutPosX[i] = px;
                OutPosY[i] = py;
                OutVelX[i] = vx;
                OutVelY[i] = vy;
            }
        }
        RunRange(n, IntegrateRange);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDeepWater(TerrainFieldCs terrain, float x, float y)
        => terrain.GetWaterDepth(x, y) > TerrainFieldCs.DeepWaterDepth;

    private bool CheckStepFast(
        float ax, float ay, float bx, float by, int i, bool canClimbWalls, int moverFaction,
        bool useTerrain, bool hasFortresses,
        TerrainFieldCs terrain, FortressFieldCs fortresses)
    {
        if (useTerrain && !terrain.IsGroundSegmentPassable(ax, ay, bx, by, false)) return false;
        if (!hasFortresses) return true;
        byte aFlags = FortFlags[i];
        if ((aFlags & FortressFieldCs.FlagNearFort) == 0 && !fortresses.IsNearAnyFortress(bx, by)) return true;
        float thBf = useTerrain ? terrain.GetHeight(bx, by) : 0.0f;
        return fortresses.CanStepFromCached(EffH[i], aFlags, bx, by, thBf, 2.2f, moverFaction, TerrainH[i], !canClimbWalls);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetBlockingNormal(
        float fx, float fy, float bx, float by,
        bool useTerrain, bool hasFortresses,
        TerrainFieldCs terrain, FortressFieldCs fortresses,
        out float nx, out float ny)
    {
        if (useTerrain && !terrain.IsPassable(bx, by))
        {
            terrain.GetImpassableNormal(bx, by, out nx, out ny);
            return;
        }
        if (hasFortresses)
        {
            fortresses.GetWallBlockingNormal(fx, fy, bx, by, out nx, out ny);
            return;
        }
        float dx = fx - bx;
        float dy = fy - by;
        float lenSq = dx * dx + dy * dy;
        if (lenSq > 0.0001f)
        {
            float inv = 1.0f / MathF.Sqrt(lenSq);
            nx = dx * inv;
            ny = dy * inv;
        }
        else { nx = -1.0f; ny = 0.0f; }
    }

    private static void RunRange(int n, Action<int, int> body)
    {
        BattleRanges.Run(n, ParallelThreshold, body);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AngleDifference(float from, float to)
    {
        float diff = (to - from + MathF.PI) % MathF.Tau;
        if (diff < 0.0f) diff += MathF.Tau;
        return diff - MathF.PI;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float WrapAngle(float a)
    {
        float r = (a + MathF.PI) % MathF.Tau;
        if (r < 0.0f) r += MathF.Tau;
        return r - MathF.PI;
    }
}
