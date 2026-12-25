using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Vector4 = Godot.Vector4;
using Vector3 = Godot.Vector3;

namespace Conquerer.Sim;

/// <summary>
/// Multi-threaded target-acquisition + deterministic sequential resolution C# Combat kernel.
/// Reuses SteeringKernelCs.EffH when fortresses are present; runs Parallel.For over all ready soldiers
/// with stackalloc buffers, then applies damage/kills in strict deterministic index order 0..n-1.
/// </summary>
public sealed class CombatKernelCs
{
    public const float FlankFrontDot = 0.35f;
    public const float FlankRearDot = -0.50f;
    public const float MultFront = 1.0f;
    public const float MultFlank = 1.60f;
    public const float MultRear = 2.35f;
    public const float AttackerArcDot = 0.20f;

    public const float MeleeHeightK = 0.12f;
    public const float MeleeHeightMin = 0.75f;
    public const float MeleeHeightMax = 1.35f;
    public const float FordDefenderMult = 1.35f;
    public const float FordAttackerMult = 0.80f;

    public const float MeleeMaxHeightDiff = 2.2f;
    public const float SiegeMeleeReach = 2.2f;
    public const float ProjectileHitRadius = 0.65f;
    public const float RangedEmptyRetryCd = 0.35f;
    public const float RangedHeightRangeK = 1.8f;
    public const float RangedHeightRangeMin = -4.0f;
    public const float RangedHeightRangeMax = 14.0f;
    public const int ParallelThreshold = 128;
    private const float ShieldFrontDot = 0.26f;
    private const int ImpactCharge = 1;
    private const int ImpactShield = 2;
    private const int ImpactHeavy = 4;

    private float[] _localEffH = Array.Empty<float>();
    private int[] _meleeTarget = Array.Empty<int>();
    private float[] _meleeDmg = Array.Empty<float>();
    private byte[] _meleeKind = Array.Empty<byte>(); // 0=front, 1=flank, 2=rear
    private int[] _siegeWall = Array.Empty<int>();
    private int[] _rangedTarget = Array.Empty<int>();
    private int[] _chargeTarget = Array.Empty<int>();

    // Per-tick flat CSR index of living soldiers per squad (zero allocs, <0.005ms) for parallel ranged acquisition
    private int[] _sqStart = Array.Empty<int>();
    private int[] _sqCount = Array.Empty<int>();
    private int[] _sqCursor = Array.Empty<int>();
    private int[] _sqSoldiers = Array.Empty<int>();

    public int FrontHitsDelta;
    public int FlankHitsDelta;
    public int RearHitsDelta;
    public float BlueDamageTakenDelta;
    public float RedDamageTakenDelta;
    public int BlueDeathsDelta;
    public int RedDeathsDelta;

    public readonly List<int> SiegeHitPairs = new(32);  // [soldierId, wallSegId, ...]
    public readonly List<int> RangedReadyIds = new(64); // [shooterId, targetId, ...]
    public readonly List<int> MoraleShockIds = new(64);
    public readonly List<float> MoraleShockAmounts = new(64);
    public readonly List<int> KilledIds = new(32);
    public Vector4[] BleedEvents { get; } = new Vector4[2048];
    public int BleedEventCount { get; private set; }
    private bool _captureBleeds;
    // Visual events only. Delivered after deterministic combat writeback.
    public Vector3[] ImpactEvents { get; } = new Vector3[2048];
    public int ImpactEventCount { get; private set; }
    private bool _captureImpacts;
    public float[] LastEffH => _activeEffH;
    private float[] _activeEffH = Array.Empty<float>();

    public void EnsureCapacity(int n)
    {
        if (_meleeTarget.Length >= n) return;
        int cap = Math.Max(n, Math.Max(64, _meleeTarget.Length * 2));
        _localEffH = new float[cap];
        _meleeTarget = new int[cap];
        _meleeDmg = new float[cap];
        _meleeKind = new byte[cap];
        _siegeWall = new int[cap];
        _rangedTarget = new int[cap];
        _chargeTarget = new int[cap];
        _sqSoldiers = new int[cap];
    }

    private void EnsureSquadCsrCapacity(int sqLen)
    {
        if (_sqStart.Length >= sqLen) return;
        int cap = Math.Max(sqLen, Math.Max(32, _sqStart.Length * 2));
        _sqStart = new int[cap];
        _sqCount = new int[cap];
        _sqCursor = new int[cap];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsInEffectiveRanged(
        float ox, float oy, float shooterH,
        float tx, float ty, float targetH,
        float minSq, float baseMaxRange, bool useHeight)
    {
        float dx = tx - ox;
        float dy = ty - oy;
        float dSq = dx * dx + dy * dy;
        if (dSq < minSq) return false;
        if (!useHeight) return dSq <= baseMaxRange * baseMaxRange;
        float absMax = baseMaxRange + RangedHeightRangeMax;
        if (dSq > absMax * absMax) return false;
        float dh = shooterH - targetH;
        float effMax = baseMaxRange + Math.Clamp(dh * RangedHeightRangeK, RangedHeightRangeMin, RangedHeightRangeMax);
        return dSq <= effMax * effMax;
    }

    public void Step(
        int n,
        float dt,
        float simTime,
        float[] posX, float[] posY,
        float[] velX, float[] velY,
        float[] facing,
        float[] hp,
        float[] attackCd,
        float[] lastCombatTime,
        byte[] alive,
        byte[] spotted,
        byte[] faction,
        byte[] unitTypeId,
        UnitSimulationStats[] unitStats,
        Vector4[] combatScale,
        byte[] state,
        byte[] moraleState,
        float[] stamina,
        float[] chargeLevel,
        float[] chargeDistAccum,
        float[] chargeImpactCd,
        float[] braceFactor,
        float[] knockbackX, float[] knockbackY,
        int[] squadId,
        int[] engagedId,
        int[] kills,
        SteeringKernelCs.SquadState[] squads,
        FlatSpatialHash spatialHash,
        TerrainFieldCs terrain,
        FortressFieldCs fortresses,
        float[] steeringEffH,
        bool steeringHasEffH,
        bool captureBleeds,
        bool captureImpacts)
    {
        FrontHitsDelta = 0;
        FlankHitsDelta = 0;
        RearHitsDelta = 0;
        BlueDamageTakenDelta = 0f;
        RedDamageTakenDelta = 0f;
        BlueDeathsDelta = 0;
        RedDeathsDelta = 0;
        SiegeHitPairs.Clear();
        RangedReadyIds.Clear();
        MoraleShockIds.Clear();
        MoraleShockAmounts.Clear();
        KilledIds.Clear();
        BleedEventCount = 0;
        _captureBleeds = captureBleeds;
        ImpactEventCount = 0;
        _captureImpacts = captureImpacts;

        if (n <= 0) return;

        bool anyCandidate = false;
        int sqLen = squads.Length;
        for (int s = 0; s < sqLen; s++)
        {
            ref readonly var sq = ref squads[s];
            if (sq.SimActive != 0 && (sq.EnemyWithinMelee != 0 || sq.EnemyWithinRanged != 0 || sq.SiegeTargetWallId != -1))
            {
                anyCandidate = true;
                break;
            }
        }
        if (!anyCandidate) return;

        EnsureCapacity(n);
        bool useTerrain = !terrain.IsFlat;
        bool hasFortresses = fortresses.HasFortresses;
        bool useHeight = useTerrain || hasFortresses;

        float[] effH = _localEffH;
        if (useHeight)
        {
            if (hasFortresses && steeringHasEffH && steeringEffH.Length >= n)
            {
                effH = steeringEffH;
            }
            else
            {
                void ComputeHeightRange(int start, int end)
                {
                    for (int i = start; i < end; i++)
                    {
                        if (alive[i] == 0) continue;
                        int sqi = squadId[i];
                        if ((uint)sqi < (uint)sqLen)
                        {
                            ref readonly var sq = ref squads[sqi];
                            if (sq.SimActive == 0 || (sq.EnemyWithinMelee == 0 && sq.EnemyWithinRanged == 0 && sq.SiegeTargetWallId == -1))
                                continue;
                        }
                        float th = useTerrain ? terrain.GetHeight(posX[i], posY[i]) : 0.0f;
                        _localEffH[i] = hasFortresses ? fortresses.SampleEffectiveHeightAndFlags(posX[i], posY[i], th, out _) : th;
                    }
                }
                RunRange(n, ComputeHeightRange);
                effH = _localEffH;
            }
        }
        _activeEffH = effH;

        // Build per-squad living soldier CSR once per tick (<0.005ms) when any ranged squad has enemies in broadphase
        bool anyRangedBroad = false;
        for (int s = 0; s < sqLen; s++)
        {
            if (squads[s].SimActive != 0 && squads[s].IdleSleep == 0 && squads[s].EnemyWithinRanged != 0)
            {
                anyRangedBroad = true;
                break;
            }
        }
        if (anyRangedBroad && sqLen > 0)
        {
            EnsureSquadCsrCapacity(sqLen);
            Array.Clear(_sqCount, 0, sqLen);
            for (int i = 0; i < n; i++)
            {
                if (alive[i] == 0 || spotted[i] == 0) continue;
                int sqi = squadId[i];
                if ((uint)sqi < (uint)sqLen)
                    _sqCount[sqi]++;
            }
            int acc = 0;
            for (int s = 0; s < sqLen; s++)
            {
                _sqStart[s] = acc;
                _sqCursor[s] = acc;
                acc += _sqCount[s];
            }
            for (int i = 0; i < n; i++)
            {
                if (alive[i] == 0 || spotted[i] == 0) continue;
                int sqi = squadId[i];
                if ((uint)sqi < (uint)sqLen)
                    _sqSoldiers[_sqCursor[sqi]++] = i;
            }
        }
        int tickHash = (int)(simTime * 30.0f);

        // Pass 1 (Parallel.For): cooldown decrement + melee/siege/ranged target acquisition (zero shared writes!)
        void AcquireRange(int start, int end)
        {
            Span<int> buf = stackalloc int[64];
            float[] shPx = spatialHash.PosX;
            float[] shPy = spatialHash.PosY;

            for (int i = start; i < end; i++)
            {
                _meleeTarget[i] = -1;
                _siegeWall[i] = -1;
                _rangedTarget[i] = -1;
                _chargeTarget[i] = -1;

                if (alive[i] == 0) continue;
                if (chargeImpactCd[i] > 0.0f)
                    chargeImpactCd[i] = MathF.Max(0.0f, chargeImpactCd[i] - dt);

                int sqi = squadId[i];
                bool checkMelee = true;
                bool checkRanged = true;
                int prefWall = -1;
                if ((uint)sqi < (uint)sqLen)
                {
                    ref readonly var sq = ref squads[sqi];
                    if (sq.SimActive == 0 || sq.IdleSleep != 0 || (sq.EnemyWithinMelee == 0 && sq.EnemyWithinRanged == 0 && sq.SiegeTargetWallId == -1))
                        continue;
                    checkMelee = sq.EnemyWithinMelee != 0;
                    checkRanged = sq.EnemyWithinRanged != 0;
                    prefWall = sq.SiegeTargetWallId;
                }

                float cd = attackCd[i];
                if (cd > 0.0f)
                {
                    cd = MathF.Max(0.0f, cd - dt);
                    attackCd[i] = cd;
                }
                // Ground ForceMarch skips fighting to push through; explicit ForceMarch/Sprint Attack or Siege fights!
                if ((uint)sqi < (uint)sqLen && squads[sqi].ForceMarch != 0 && squads[sqi].AttackTarget < 0 && squads[sqi].SiegeTargetWallId < 0) continue;

                // Routing / Shattered soldiers cannot initiate attacks
                byte mSt = moraleState[i];
                if (mSt >= 2) continue;

                ref readonly var unit = ref unitStats[unitTypeId[i]];
                bool isRanged = unit.Ranged;
                float meleeRange = unit.MeleeRange;
                float myStamina = stamina != null && (uint)i < (uint)stamina.Length ? stamina[i] : 100.0f;
                float meleeDmgBase = unit.MeleeDamage * combatScale[i].X * StaminaSystem.MeleeDamageMultiplier(myStamina);
                float myPx = posX[i];
                float myPy = posY[i];
                float myEffH = useHeight ? effH[i] : 0.0f;
                byte myFac = faction[i];

                // 0. Cavalry Charge Impact (checked independently of normal melee cd when chargeLevel >= 0.45!)
                if (unit.IsMounted && unit.ChargeBuildDist > 0.0f && checkMelee && chargeLevel[i] >= 0.45f && chargeImpactCd[i] <= 0.0f)
                {
                    float chgRange = meleeRange + 0.35f;
                    int cCnt = spatialHash.QueryEnemies(myPx, myPy, chgRange, myFac, buf, 64);
                    int bestChgTgt = -1;
                    float bestChgDistSq = float.PositiveInfinity;
                    for (int k = 0; k < cCnt; k++)
                    {
                        int oid = buf[k];
                        if (oid == i) continue;
                        if (hasFortresses && MathF.Abs(myEffH - effH[oid]) > MeleeMaxHeightDiff)
                            continue;
                        float dx = shPx[oid] - myPx;
                        float dy = shPy[oid] - myPy;
                        float dSq = dx * dx + dy * dy;
                        if (dSq < bestChgDistSq)
                        {
                            bestChgDistSq = dSq;
                            bestChgTgt = oid;
                        }
                    }
                    if (bestChgTgt != -1)
                    {
                        _chargeTarget[i] = bestChgTgt;
                        continue;
                    }
                }

                if (cd > 0.0f) continue;

                // 1. Melee target selection
                if (checkMelee)
                {
                    int cnt = spatialHash.QueryEnemies(myPx, myPy, meleeRange, myFac, buf, 64);
                    float myFwdX = MathF.Cos(facing[i]);
                    float myFwdY = MathF.Sin(facing[i]);
                    int preferred = (uint)sqi < (uint)sqLen ? squads[sqi].AttackTarget : -1;
                    int bestTarget = -1;
                    float bestDistSq = float.PositiveInfinity;

                    for (int k = 0; k < cnt; k++)
                    {
                        int otherId = buf[k];
                        if (otherId == i) continue;
                        if (hasFortresses && MathF.Abs(myEffH - effH[otherId]) > MeleeMaxHeightDiff)
                            continue;
                        float tdx = shPx[otherId] - myPx;
                        float tdy = shPy[otherId] - myPy;
                        float dSq = tdx * tdx + tdy * tdy;
                        if (dSq > 0.00001f)
                        {
                            float invD = 1.0f / MathF.Sqrt(dSq);
                            if ((tdx * invD) * myFwdX + (tdy * invD) * myFwdY < AttackerArcDot)
                                continue;
                        }
                        int otherSquad = squadId[otherId];
                        if (preferred >= 0 && (uint)otherSquad < (uint)sqLen && squads[otherSquad].Id == preferred)
                            dSq -= meleeRange * meleeRange + 1.0f;
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestTarget = otherId;
                        }
                    }

                    if (bestTarget != -1)
                    {
                        float mult = ComputeFlankMultiplier(myPx, myPy, posX[bestTarget], posY[bestTarget], facing[bestTarget], out byte kind);
                        if (moraleState[bestTarget] >= 2)
                        {
                            mult = MultRear;
                            kind = 2;
                        }
                        float dmg = meleeDmgBase * mult;
                        if (stamina != null && (uint)bestTarget < (uint)stamina.Length)
                            dmg *= StaminaSystem.DefenseTakenMultiplier(stamina[bestTarget]);
                        if (unitStats[unitTypeId[bestTarget]].IsMounted) dmg *= unit.DamageVsMounted;
                        if (mSt == 1) dmg *= 0.85f; // SHAKEN_MELEE_MULT
                        if (useHeight)
                        {
                            float dh = myEffH - effH[bestTarget];
                            dmg *= Math.Clamp(1.0f + dh * MeleeHeightK, MeleeHeightMin, MeleeHeightMax);
                        }
                        if (useTerrain)
                        {
                            if (terrain.IsShallowWater(posX[bestTarget], posY[bestTarget]))
                                dmg *= FordDefenderMult;
                            if (terrain.IsShallowWater(myPx, myPy))
                                dmg *= FordAttackerMult;
                        }
                        _meleeTarget[i] = bestTarget;
                        _meleeDmg[i] = dmg;
                        _meleeKind[i] = kind;
                        continue;
                    }
                }

                // 1.5 Siege damage target selection
                if (hasFortresses && !isRanged && fortresses.IsNearAnyFortress(myPx, myPy, SiegeMeleeReach))
                {
                    int segId = fortresses.FindSiegeTargetNear(myPx, myPy, myFac, SiegeMeleeReach, prefWall);
                    if (segId != -1)
                    {
                        _siegeWall[i] = segId;
                        continue;
                    }
                }

                // 2. Parallel C# ranged target acquisition (eliminates O(A*N) GDScript scanning!)
                if (isRanged && checkRanged && anyRangedBroad)
                {
                    int focus = (uint)sqi < (uint)sqLen ? squads[sqi].AttackTarget : -1;
                    // -1 is free fire. No contact (-2) and a deliberate halt/rest (-3) both withhold arrows.
                    if (focus >= -1)
                    {
                        float minRangeSq = unit.RangedMin * unit.RangedMin;
                        float broadMax = unit.RangedMax + (useHeight ? RangedHeightRangeMax : 0.0f) + 25.0f;
                        float broadMaxSq = broadMax * broadMax;
                        int bestSq = -1;
                        float bestSqDistSq = float.PositiveInfinity;
                        for (int sIdx = 0; sIdx < sqLen; sIdx++)
                        {
                            int cntS = _sqCount[sIdx];
                            if (cntS <= 0 || !spatialHash.IsHostile(myFac, squads[sIdx].Faction)) continue;
                            if (focus >= 0 && squads[sIdx].Id != focus) continue;
                            float adx = squads[sIdx].AnchorX - myPx;
                            float ady = squads[sIdx].AnchorY - myPy;
                            float aDistSq = adx * adx + ady * ady;
                            if (aDistSq > broadMaxSq || aDistSq >= bestSqDistSq) continue;

                            int sBase = _sqStart[sIdx];
                            bool anyInRange = false;
                            for (int k = 0; k < cntS; k++)
                            {
                                int cid = _sqSoldiers[sBase + k];
                                if (IsInEffectiveRanged(myPx, myPy, myEffH, posX[cid], posY[cid], useHeight ? effH[cid] : 0.0f, minRangeSq, unit.RangedMax, useHeight))
                                {
                                    anyInRange = true;
                                    break;
                                }
                            }
                            if (anyInRange)
                            {
                                bestSqDistSq = aDistSq;
                                bestSq = sIdx;
                            }
                        }

                        if (bestSq != -1)
                        {
                            int sBase = _sqStart[bestSq];
                            int cntS = _sqCount[bestSq];
                            uint h = (uint)(i * 2654435761 ^ tickHash * 2246822519);
                            int picked = -1;
                            for (int attempt = 0; attempt < 6; attempt++)
                            {
                                h = h * 1664525u + 1013904223u;
                                int cid = _sqSoldiers[sBase + (int)(h % (uint)cntS)];
                                if (IsInEffectiveRanged(myPx, myPy, myEffH, posX[cid], posY[cid], useHeight ? effH[cid] : 0.0f, minRangeSq, unit.RangedMax, useHeight))
                                {
                                    picked = cid;
                                    break;
                                }
                            }
                            if (picked == -1)
                            {
                                int startOff = (int)(h % (uint)cntS);
                                for (int off = 0; off < cntS; off++)
                                {
                                    int cid = _sqSoldiers[sBase + (startOff + off) % cntS];
                                    if (IsInEffectiveRanged(myPx, myPy, myEffH, posX[cid], posY[cid], useHeight ? effH[cid] : 0.0f, minRangeSq, unit.RangedMax, useHeight))
                                    {
                                        picked = cid;
                                        break;
                                    }
                                }
                            }
                            _rangedTarget[i] = picked;
                        }
                        if (_rangedTarget[i] == -1)
                        {
                            // Retry later if no enemy is within this unit’s effective range.
                            attackCd[i] = RangedEmptyRetryCd;
                        }
                    }
                    else
                    {
                        attackCd[i] = 0.25f;
                    }
                }
            }
        }
        RunRange(n, AcquireRange);

        // Pass 2 (Deterministic Sequential Apply 0..n-1): apply charge impacts, melee damage/kills & collect siege/ranged/morale events
        Span<int> trampleBuf = stackalloc int[16];
        for (int i = 0; i < n; i++)
        {
            if (alive[i] == 0) continue; // Might have been killed earlier in this very tick!

            ref readonly var unit = ref unitStats[unitTypeId[i]];
            int chgTgt = _chargeTarget[i];
            if (chgTgt != -1)
            {
                if (alive[chgTgt] != 0)
                {
                    float cl = chargeLevel[i];
                    float cavFwdX = MathF.Cos(facing[i]);
                    float cavFwdY = MathF.Sin(facing[i]);
                    float rx = posX[i] - posX[chgTgt];
                    float ry = posY[i] - posY[chgTgt];
                    float rLenSq = rx * rx + ry * ry;
                    float dotDefFwd = 1.0f;
                    if (rLenSq > 0.00001f)
                    {
                        float invR = 1.0f / MathF.Sqrt(rLenSq);
                        dotDefFwd = (rx * invR) * MathF.Cos(facing[chgTgt]) + (ry * invR) * MathF.Sin(facing[chgTgt]);
                    }
                    ref readonly var defender = ref unitStats[unitTypeId[chgTgt]];
                    bool defBracedFront = defender.CanBrace && braceFactor[chgTgt] >= 0.60f && dotDefFwd > FlankFrontDot;
                    bool shield = dotDefFwd > ShieldFrontDot &&
                        (defender.HasShield || (defender.CanBrace && braceFactor[chgTgt] >= 0.60f));
                    RecordImpact(i, chgTgt, ImpactCharge | (shield ? ImpactShield : 0));
                    float pushSpeed = shield ? (braceFactor[chgTgt] >= 0.60f ? 0.6f : 1.0f)
                        : Math.Clamp(unit.ChargeKnockback * cl / MathF.Max(defender.Mass, 0.5f), 4.5f, 5.5f);
                    AddKnockback(chgTgt, -rx, -ry, cavFwdX, cavFwdY, pushSpeed, knockbackX, knockbackY);
                    if (defBracedFront)
                    {
                        // Branch A: Braced infantry frontal counter-charge!
                        float chipDmg = unit.ChargeDamageBase * combatScale[i].Z * cl * 0.30f;
                        ApplyDamage(i, chgTgt, chipDmg, simTime, hp, alive, state, velX, velY, engagedId, lastCombatTime, kills, faction,
                            posX, posY, unitStats[unitTypeId[chgTgt]].MaxHp);

                        float reflectDmg = unit.ChargeDamageBase * combatScale[i].Z * cl * defender.BraceReflectRatio;
                        ApplyDamage(chgTgt, i, reflectDmg, simTime, hp, alive, state, velX, velY, engagedId, lastCombatTime, kills, faction,
                            posX, posY, unitStats[unitTypeId[i]].MaxHp);
                        velX[i] *= 0.2f;
                        velY[i] *= 0.2f;
                        MoraleShockIds.Add(i);
                        MoraleShockAmounts.Add(12.0f); // BRACED_COUNTER_CAV_SHOCK
                    }
                    else
                    {
                        // Branch B: Successful cavalry charge breakthrough!
                        float flankMult = ComputeFlankMultiplier(posX[i], posY[i], posX[chgTgt], posY[chgTgt], facing[chgTgt], out byte fKind);
                        if (moraleState[chgTgt] >= 2) { flankMult = MultRear; fKind = 2; }
                        if (fKind == 2) RearHitsDelta++;
                        else if (fKind == 1) FlankHitsDelta++;
                        else FrontHitsDelta++;

                        float slopeChgMult = 1.0f;
                        if (useTerrain)
                        {
                            terrain.GetGradient(posX[i], posY[i], out float gx, out float gy);
                            float sDot = cavFwdX * gx + cavFwdY * gy;
                            float slopeDrop = MathF.Max(0.0f, -sDot) * 1.15f;
                            float elevDrop = useHeight ? MathF.Max(0.0f, effH[i] - effH[chgTgt]) * 0.12f : 0.0f;
                            slopeChgMult = Math.Clamp(1.0f + slopeDrop + elevDrop, 1.0f, 1.55f);
                        }
                        float waterMult = 1.0f;
                        if (useTerrain)
                        {
                            if (terrain.IsShallowWater(posX[chgTgt], posY[chgTgt])) waterMult *= FordDefenderMult;
                            if (terrain.IsShallowWater(posX[i], posY[i])) waterMult *= FordAttackerMult;
                        }
                        float attStamina = stamina != null && (uint)i < (uint)stamina.Length ? stamina[i] : 100.0f;
                        float defStamina = stamina != null && (uint)chgTgt < (uint)stamina.Length ? stamina[chgTgt] : 100.0f;
                        float chgStamMult = StaminaSystem.ChargeDamageMultiplier(attStamina) * StaminaSystem.DefenseTakenMultiplier(defStamina);
                        float chgDmg = unit.ChargeDamageBase * combatScale[i].Z * cl * slopeChgMult * flankMult * waterMult * chgStamMult;
                        ApplyDamage(i, chgTgt, chgDmg, simTime, hp, alive, state, velX, velY, engagedId, lastCombatTime, kills, faction,
                            posX, posY, unitStats[unitTypeId[chgTgt]].MaxHp);

                        // Flank & rear cavalry charges trample/disrupt up to 2 adjacent defenders!
                        if (fKind >= 1)
                        {
                            float trampleDmg = chgDmg * (fKind == 2 ? 0.60f : 0.45f);
                            int trampled = 0;
                            float tx0 = posX[chgTgt], ty0 = posY[chgTgt];
                            int tCnt = spatialHash.QueryEnemies(tx0, ty0, 1.85f, faction[i], trampleBuf, 16);
                            for (int k = 0; k < tCnt && trampled < 2; k++)
                            {
                                int adj = trampleBuf[k];
                                if (adj == chgTgt || alive[adj] == 0) continue;
                                float adx = posX[adj] - tx0, ady = posY[adj] - ty0;
                                if (adx * adx + ady * ady > 1.85f * 1.85f) continue;
                                ApplyDamage(i, adj, trampleDmg, simTime, hp, alive, state, velX, velY, engagedId, lastCombatTime, kills, faction,
                                    posX, posY, unitStats[unitTypeId[adj]].MaxHp);
                                knockbackX[adj] += cavFwdX * unit.ChargeKnockback * cl * 0.65f;
                                knockbackY[adj] += cavFwdY * unit.ChargeKnockback * cl * 0.65f;
                                trampled++;
                            }
                        }

                        facing[chgTgt] += ((i & 1) == 0 ? 0.42f : -0.42f);

                        if (alive[chgTgt] != 0)
                        {
                            MoraleShockIds.Add(chgTgt);
                            MoraleShockAmounts.Add(unit.ChargeMoraleShock * cl * flankMult);
                        }
                    }
                    chargeLevel[i] = 0.0f;
                    chargeDistAccum[i] = 0.0f;
                    chargeImpactCd[i] = unit.ChargeCooldown;
                    lastCombatTime[i] = simTime;
                    float atkStamRate = stamina != null && (uint)i < (uint)stamina.Length ? StaminaSystem.AttackRateMultiplier(stamina[i]) : 1.0f;
                    attackCd[i] = unit.AttackInterval / MathF.Max(0.25f, combatScale[i].W * atkStamRate);
                }
                continue;
            }

            int tgt = _meleeTarget[i];
            if (tgt != -1)
            {
                if (alive[tgt] != 0)
                {
                    byte kind = _meleeKind[i];
                    if (kind == 2) RearHitsDelta++;
                    else if (kind == 1) FlankHitsDelta++;
                    else FrontHitsDelta++;

                    float dmg = _meleeDmg[i];
                    if (dmg > 0.0f)
                    {
                        ref readonly var defender = ref unitStats[unitTypeId[tgt]];
                        float dx = posX[tgt] - posX[i], dy = posY[tgt] - posY[i];
                        float length = MathF.Sqrt(dx * dx + dy * dy);
                        bool braced = defender.CanBrace && braceFactor[tgt] >= 0.60f;
                        float fromFront = -(dx * MathF.Cos(facing[tgt]) + dy * MathF.Sin(facing[tgt]));
                        bool shield = (defender.HasShield || braced) && fromFront > ShieldFrontDot * length;
                        bool severe = dmg >= hp[tgt] || dmg >= defender.MaxHp * 0.30f;
                        float pushSpeed = shield ? (braced ? 0.6f : 1.0f) : (severe ? 5.0f : 2.6f);
                        AddKnockback(tgt, dx, dy, MathF.Cos(facing[i]), MathF.Sin(facing[i]), pushSpeed, knockbackX, knockbackY);
                        RecordImpact(i, tgt, (shield ? ImpactShield : 0) | (severe ? ImpactHeavy : 0));
                    }
                    ApplyDamage(i, tgt, dmg, simTime, hp, alive, state, velX, velY, engagedId, lastCombatTime, kills, faction,
                        posX, posY, unitStats[unitTypeId[tgt]].MaxHp);
                    if (alive[tgt] != 0)
                    {
                        MoraleShockIds.Add(tgt);
                        MoraleShockAmounts.Add(kind == 2 ? 8.5f : (kind == 1 ? 4.5f : 1.2f));
                    }
                    lastCombatTime[i] = simTime;
                    float meleeStamRate = stamina != null && (uint)i < (uint)stamina.Length ? StaminaSystem.AttackRateMultiplier(stamina[i]) : 1.0f;
                    attackCd[i] = unit.AttackInterval / MathF.Max(0.25f, combatScale[i].W * meleeStamRate);
                }
                continue;
            }

            int wallId = _siegeWall[i];
            if (wallId != -1)
            {
                SiegeHitPairs.Add(i);
                SiegeHitPairs.Add(wallId);
                lastCombatTime[i] = simTime;
                float siegeStamRate = stamina != null && (uint)i < (uint)stamina.Length ? StaminaSystem.AttackRateMultiplier(stamina[i]) : 1.0f;
                attackCd[i] = unit.AttackInterval / MathF.Max(0.25f, combatScale[i].W * siegeStamRate);
                continue;
            }

            int rTgt = _rangedTarget[i];
            if (rTgt != -1 && alive[rTgt] != 0)
            {
                RangedReadyIds.Add(i);
                RangedReadyIds.Add(rTgt);
                lastCombatTime[i] = simTime;
                float rngStamRate = stamina != null && (uint)i < (uint)stamina.Length ? StaminaSystem.AttackRateMultiplier(stamina[i]) : 1.0f;
                attackCd[i] = unit.RangedInterval / MathF.Max(0.25f, combatScale[i].W * rngStamRate);
            }
        }
    }

    private void RecordImpact(int attacker, int defender, int kind)
    {
        if (_captureImpacts && ImpactEventCount < ImpactEvents.Length)
            ImpactEvents[ImpactEventCount++] = new Vector3(attacker, defender, kind);
    }

    private static void AddKnockback(int defender, float dx, float dy, float fallbackX, float fallbackY,
        float speed, float[] knockbackX, float[] knockbackY)
    {
        float lenSq = dx * dx + dy * dy;
        float inv = lenSq > 0.00001f ? 1.0f / MathF.Sqrt(lenSq) : 0.0f;
        float x = knockbackX[defender] + speed * (inv > 0.0f ? dx * inv : fallbackX);
        float y = knockbackY[defender] + speed * (inv > 0.0f ? dy * inv : fallbackY);
        float totalSq = x * x + y * y;
        float scale = totalSq > 36.0f ? 6.0f / MathF.Sqrt(totalSq) : 1.0f;
        knockbackX[defender] = x * scale;
        knockbackY[defender] = y * scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyDamage(
        int attackerId,
        int defenderId,
        float amount,
        float simTime,
        float[] hp,
        byte[] alive,
        byte[] state,
        float[] velX,
        float[] velY,
        int[] engagedId,
        float[] lastCombatTime,
        int[] kills,
        byte[] faction,
        float[] posX, float[] posY,
        float maxHp)
    {
        if (alive[defenderId] == 0 || amount <= 0.0f) return;
        float curHp = hp[defenderId];
        float actual = MathF.Min(curHp, amount);
        float nextHp = MathF.Max(0.0f, curHp - amount);
        if (_captureBleeds && (nextHp <= 0.0f || actual >= maxHp * 0.28f || (curHp > maxHp * 0.45f && nextHp <= maxHp * 0.45f)) && BleedEventCount < BleedEvents.Length)
        {
            BleedEvents[BleedEventCount++] = new Vector4(defenderId,
                posX[defenderId] - posX[attackerId], posY[defenderId] - posY[attackerId],
                nextHp <= 0.0f ? 1.0f : 0.0f);
        }
        hp[defenderId] = nextHp;
        lastCombatTime[defenderId] = simTime;
        if (attackerId >= 0) lastCombatTime[attackerId] = simTime;

        if (faction[defenderId] == 0) BlueDamageTakenDelta += actual;
        else RedDamageTakenDelta += actual;

        if (nextHp <= 0.0f)
        {
            alive[defenderId] = 0;
            state[defenderId] = 3; // DEAD
            velX[defenderId] = 0.0f;
            velY[defenderId] = 0.0f;
            engagedId[defenderId] = -1;
            if (faction[defenderId] == 0) BlueDeathsDelta++;
            else RedDeathsDelta++;
            if (attackerId >= 0) kills[attackerId]++;
            KilledIds.Add(defenderId);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeFlankMultiplier(float ax, float ay, float dx, float dy, float defFacing, out byte kind)
    {
        float rx = ax - dx;
        float ry = ay - dy;
        float lenSq = rx * rx + ry * ry;
        if (lenSq <= 0.00001f) { kind = 0; return MultFront; }
        float inv = 1.0f / MathF.Sqrt(lenSq);
        float d = (rx * inv) * MathF.Cos(defFacing) + (ry * inv) * MathF.Sin(defFacing);
        if (d > FlankFrontDot) { kind = 0; return MultFront; }
        if (d >= FlankRearDot) { kind = 1; return MultFlank; }
        kind = 2;
        return MultRear;
    }

    private static void RunRange(int n, Action<int, int> body)
    {
        BattleRanges.Run(n, ParallelThreshold, body);
    }
}
