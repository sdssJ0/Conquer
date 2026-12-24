using System;
using Conquerer.Data;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Phase 4A Local Morale Contagion Field &amp; 4-State Hysteresis State Machine.
/// Operates directly on SimKernel SoA arrays with zero GD mirrors.
/// Ported from src/sim/morale_system.gd.
/// </summary>
public sealed class MoraleSystem
{
    public void ApplyShock(SimKernel k, int sid, float amount, float commandShockMult = 1.0f, bool gradualMode = true)
    {
        if (k == null || (uint)sid >= (uint)k.SoldierSlots || k.AliveArr[sid] == 0 || amount <= 0.0f)
            return;
        float effShock = amount * commandShockMult;
        k.MoraleArr[sid] = Math.Clamp(k.MoraleArr[sid] - effShock, 0.0f, 100.0f);
        byte st = k.MoraleStateArr[sid];
        if (gradualMode)
        {
            if (k.MoraleArr[sid] < DisciplineSystem.ShakenMorale)
                k.MoraleStateArr[sid] = MoraleDefs.Shaken;
            return;
        }
        if (st == MoraleDefs.Steady || st == MoraleDefs.Shaken)
        {
            if (k.MoraleArr[sid] < MoraleDefs.RoutEnter)
            {
                k.RoutedCountArr[sid]++;
                k.MoraleStateArr[sid] = (k.RoutedCountArr[sid] >= MoraleDefs.ShatterRoutCount || k.MoraleArr[sid] <= MoraleDefs.ShatterFloor)
                    ? (byte)MoraleDefs.Shattered : (byte)MoraleDefs.Routing;
                k.EngagedIdArr[sid] = -1;
            }
            else if (st == MoraleDefs.Steady && k.MoraleArr[sid] < MoraleDefs.ShakenEnter)
            {
                k.MoraleStateArr[sid] = MoraleDefs.Shaken;
            }
        }
        else if (st == MoraleDefs.Routing && k.MoraleArr[sid] <= MoraleDefs.ShatterFloor)
        {
            k.MoraleStateArr[sid] = MoraleDefs.Shattered;
        }
    }

    public void OnSoldierDied(BattleWorld world, int deadSid)
    {
        if (world == null || !world.MoraleEnabled) return;
        var k = world.Kernel;
        if ((uint)deadSid >= (uint)k.SoldierSlots) return;
        byte fac = k.FactionArr[deadSid];
        var pos = new Vector2(k.PosXArr[deadSid], k.PosYArr[deadSid]);
        float r = MoraleDefs.AllyDeathRadius;
        float rSq = r * r;
        var ids = k.QueryRadiusIds(pos, r);
        foreach (int oid in ids)
        {
            if (oid == deadSid || k.AliveArr[oid] == 0 || k.FactionArr[oid] != fac) continue;
            float dx = k.PosXArr[oid] - pos.X, dy = k.PosYArr[oid] - pos.Y;
            if (dx * dx + dy * dy <= rSq)
                ApplyShock(k, oid, MoraleDefs.AllyDeathShock);
        }
    }

    public void OnWallBreached(BattleWorld world, FortressSystem.WallSegment seg)
    {
        if (world == null || !world.MoraleEnabled || seg == null) return;
        var k = world.Kernel;
        int defFac = seg.Faction;
        var center = seg.Center;
        float rSq = MoraleDefs.BreachRadius * MoraleDefs.BreachRadius;
        int n = k.SoldierSlots;
        for (int i = 0; i < n; i++)
        {
            if (k.AliveArr[i] == 0 || k.FactionArr[i] != defFac) continue;
            float dx = k.PosXArr[i] - center.X, dy = k.PosYArr[i] - center.Y;
            if (dx * dx + dy * dy <= rSq)
                ApplyShock(k, i, MoraleDefs.BreachShock);
        }
    }

    public void Step(BattleWorld world, float moraleDt)
    {
        if (world == null || !world.MoraleEnabled) return;
        var k = world.Kernel;
        int n = k.SoldierSlots;
        if (n == 0) return;

        var terrain = world.Terrain;
        var fortresses = world.Fortresses;
        bool useTerrain = terrain != null && !terrain.IsFlat;
        bool hasForts = fortresses != null && !fortresses.IsEmpty();

        var facSum0 = Vector2.Zero;
        var facSum1 = Vector2.Zero;
        int facCnt0 = 0, facCnt1 = 0;

        foreach (var sq in world.Squads)
        {
            int aliveC = 0, routC = 0;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                aliveC++;
                if (k.MoraleStateArr[sid] >= MoraleDefs.Routing) routC++;
                var p = new Vector2(k.PosXArr[sid], k.PosYArr[sid]);
                if (k.FactionArr[sid] == 0) { facSum0 += p; facCnt0++; }
                else { facSum1 += p; facCnt1++; }
            }
            sq.RoutingRatio = aliveC > 0 ? (float)routC / aliveC : 0.0f;
        }
        var centroid0 = facCnt0 > 0 ? facSum0 / facCnt0 : Vector2.Zero;
        var centroid1 = facCnt1 > 0 ? facSum1 / facCnt1 : Vector2.Zero;

        float contRSq = MoraleDefs.RoutContagionRadius * MoraleDefs.RoutContagionRadius;
        float surrR = MoraleDefs.SurroundedRadius;
        float surrRSq = surrR * surrR;
        float simTime = world.SimTime;

        for (int i = 0; i < n; i++)
        {
            if (k.AliveArr[i] == 0) continue;
            var sq = world.GetSquad(k.WorldSquadIdArr[i]);
            if (sq != null && !sq.SimActive) continue;
            if (sq != null && sq.IdleSleep && k.MoraleArr[i] >= 99.9f && k.MoraleStateArr[i] == MoraleDefs.Steady
                && !sq.EnemyWithinMelee && !sq.EnemyWithinRanged && sq.RoutingRatio <= 0.0f)
                continue;

            var myPos = new Vector2(k.PosXArr[i], k.PosYArr[i]);
            byte myFac = k.FactionArr[i];
            var myFwd = Vector2.FromAngle(k.FacingArr[i]);
            float myTh = useTerrain ? terrain.GetHeight(myPos) : 0.0f;
            float myEffH = hasForts ? fortresses.GetEffectiveHeight(myPos, myTh) : myTh;
            bool myOnWall = hasForts && fortresses.IsOnWallTop(myPos);

            int routingAllies = 0, allies6m = 0, enemies6m = 0;
            bool hasFrontEnemy = false, hasFlankRearEnemy = false;
            var enemyThreatSum = Vector2.Zero;
            float enemyHSum = 0.0f;

            var neighbors = k.QueryRadiusIds(myPos, surrR);
            foreach (int oid in neighbors)
            {
                if (oid == i || k.AliveArr[oid] == 0) continue;
                var oPos = new Vector2(k.PosXArr[oid], k.PosYArr[oid]);
                var diff = oPos - myPos;
                float dSq = diff.LengthSquared();
                if (dSq > surrRSq) continue;
                if (k.FactionArr[oid] == myFac)
                {
                    allies6m++;
                    if (dSq <= contRSq && k.MoraleStateArr[oid] >= MoraleDefs.Routing) routingAllies++;
                }
                else if (world.Diplomacy.IsHostile(myFac, k.FactionArr[oid]))
                {
                    float oTh = useTerrain ? terrain.GetHeight(oPos) : 0.0f;
                    float oEh = hasForts ? fortresses.GetEffectiveHeight(oPos, oTh) : oTh;
                    if (hasForts && MathF.Abs(myEffH - oEh) > 2.2f) continue;
                    enemies6m++;
                    enemyThreatSum += oPos;
                    enemyHSum += oEh;
                    if (dSq > 0.0001f)
                    {
                        float dotFwd = (diff / MathF.Sqrt(dSq)).Dot(myFwd);
                        if (dotFwd > 0.35f) hasFrontEnemy = true;
                        else hasFlankRearEnemy = true;
                    }
                }
            }

            float rate = 0.0f;
            if (routingAllies > 0) rate += MathF.Max(MoraleDefs.RoutContagionCap, routingAllies * MoraleDefs.RoutContagionPerAlly);
            if (sq != null && sq.RoutingRatio >= MoraleDefs.SquadCollapseRatio) rate += MoraleDefs.SquadCollapsePenalty;
            if (hasFrontEnemy && hasFlankRearEnemy) rate += MoraleDefs.SurroundedPenalty;
            if (enemies6m >= allies6m + 3) rate += MoraleDefs.OutnumberedPenalty;
            if (myOnWall || (enemies6m > 0 && myEffH >= (enemyHSum / enemies6m) + 2.5f)) rate += MoraleDefs.WallOrHighGroundBonus;
            if (useTerrain && terrain.IsShallowWater(myPos) && (simTime - k.LastCombatTimeArr[i]) <= 4.0f) rate += MoraleDefs.ShallowWaterCombatPenalty;

            bool inSupply = IsInFriendlySupply(fortresses, myFac, myPos);
            bool noEnemy10m = enemies6m == 0 && !k.HasEnemyNear(myPos, MoraleDefs.RecoverEnemyClearRadius, myFac);

            float recoverCap = 100.0f;
            if (noEnemy10m && (simTime - k.LastCombatTimeArr[i]) > MoraleDefs.RecoverCombatCooldown)
            {
                if (inSupply) { rate += MoraleDefs.GarrisonRecoverRate; recoverCap = 100.0f; }
                else
                {
                    rate += MoraleDefs.FieldRecoverRate;
                    if (k.RoutedCountArr[i] > 0) recoverCap = MoraleDefs.FieldRecoverCapAfterRout;
                }
            }

            float nextM = k.MoraleArr[i] + rate * moraleDt;
            if (rate > 0.0f && k.MoraleArr[i] <= recoverCap) nextM = MathF.Min(nextM, recoverCap);
            k.MoraleArr[i] = Math.Clamp(nextM, 0.0f, 100.0f);

            byte st = k.MoraleStateArr[i];
            bool gradualMode = world.Discipline != null && world.Discipline.Enabled;
            if (gradualMode)
            {
                // Phase 3 gradual morale: loyal troops never lock into uncontrollable whole-squad rout;
                // DisciplineSystem detaches real physical deserters while loyal soldiers stay controllable!
                if (k.MoraleArr[i] < DisciplineSystem.ShakenMorale)
                    k.MoraleStateArr[i] = MoraleDefs.Shaken;
                else if (k.MoraleArr[i] >= MoraleDefs.ShakenExit)
                    k.MoraleStateArr[i] = MoraleDefs.Steady;
                else if (st >= MoraleDefs.Routing)
                    k.MoraleStateArr[i] = MoraleDefs.Shaken;
            }
            else if (st == MoraleDefs.Steady)
            {
                if (k.MoraleArr[i] < MoraleDefs.RoutEnter)
                {
                    k.RoutedCountArr[i]++;
                    k.MoraleStateArr[i] = (k.RoutedCountArr[i] >= MoraleDefs.ShatterRoutCount || k.MoraleArr[i] <= MoraleDefs.ShatterFloor)
                        ? (byte)MoraleDefs.Shattered : (byte)MoraleDefs.Routing;
                    k.EngagedIdArr[i] = -1;
                }
                else if (k.MoraleArr[i] < MoraleDefs.ShakenEnter) k.MoraleStateArr[i] = MoraleDefs.Shaken;
            }
            else if (st == MoraleDefs.Shaken)
            {
                if (k.MoraleArr[i] < MoraleDefs.RoutEnter)
                {
                    k.RoutedCountArr[i]++;
                    k.MoraleStateArr[i] = (k.RoutedCountArr[i] >= MoraleDefs.ShatterRoutCount || k.MoraleArr[i] <= MoraleDefs.ShatterFloor)
                        ? (byte)MoraleDefs.Shattered : (byte)MoraleDefs.Routing;
                    k.EngagedIdArr[i] = -1;
                }
                else if (k.MoraleArr[i] >= MoraleDefs.ShakenExit) k.MoraleStateArr[i] = MoraleDefs.Steady;
            }
            else if (st == MoraleDefs.Routing)
            {
                if (k.MoraleArr[i] <= MoraleDefs.ShatterFloor) k.MoraleStateArr[i] = MoraleDefs.Shattered;
                else if (k.MoraleArr[i] >= MoraleDefs.RallyExit && noEnemy10m) k.MoraleStateArr[i] = MoraleDefs.Shaken;
            }
            else
            {
                if (inSupply && k.MoraleArr[i] >= MoraleDefs.ShatterRecoverSupplyMorale)
                    k.MoraleStateArr[i] = MoraleDefs.Shaken;
                else if (noEnemy10m && k.MoraleArr[i] >= MoraleDefs.ShatterRecoverFieldMorale
                    && NearestEnemySquadDist(world, myFac, myPos) > MoraleDefs.ShatterRecoverFieldDist)
                    k.MoraleStateArr[i] = MoraleDefs.Shaken;
            }

            if (k.MoraleStateArr[i] >= MoraleDefs.Routing)
            {
                var desiredDir = Vector2.Zero;
                if (k.MoraleStateArr[i] == MoraleDefs.Shattered)
                {
                    var safeFortPos = NearestFriendlyFortPos(fortresses, myFac, myPos);
                    if (safeFortPos != Vector2.Inf) desiredDir = safeFortPos - myPos;
                }
                if (desiredDir.LengthSquared() < 0.01f)
                {
                    if (enemies6m > 0) desiredDir = myPos - (enemyThreatSum / enemies6m);
                    else if (myFac == 0 && facCnt1 > 0) desiredDir = myPos - centroid1;
                    else if (myFac != 0 && facCnt0 > 0) desiredDir = myPos - centroid0;
                }
                desiredDir = desiredDir.LengthSquared() < 0.001f
                    ? (myFac == 0 ? Vector2.Left : Vector2.Right)
                    : desiredDir.Normalized();
                var curRout = new Vector2(k.RoutDirXArr[i], k.RoutDirYArr[i]);
                var nextRout = curRout.LengthSquared() > 0.1f ? curRout.Lerp(desiredDir, 0.45f).Normalized() : desiredDir;
                k.RoutDirXArr[i] = nextRout.X;
                k.RoutDirYArr[i] = nextRout.Y;
                if (sq != null) sq.IdleSleep = false;
            }
            else
            {
                k.RoutDirXArr[i] = 0.0f;
                k.RoutDirYArr[i] = 0.0f;
                if (k.StateArr[i] == 2 && k.MoraleStateArr[i] == MoraleDefs.Steady)
                    k.EngagedSteadyTimeArr[i] += moraleDt;
            }
        }

        foreach (var sq in world.Squads)
        {
            int aliveC = 0, cSteady = 0, cShaken = 0, cRout = 0, cShat = 0;
            float mSum = 0.0f;
            foreach (int sid in sq.SoldierIds)
            {
                if (k.AliveArr[sid] == 0) continue;
                aliveC++;
                mSum += k.MoraleArr[sid];
                switch (k.MoraleStateArr[sid])
                {
                    case MoraleDefs.Steady: cSteady++; break;
                    case MoraleDefs.Shaken: cShaken++; break;
                    case MoraleDefs.Routing: cRout++; break;
                    case MoraleDefs.Shattered: cShat++; break;
                }
            }
            if (aliveC > 0)
            {
                sq.MoraleAvg = mSum / aliveC;
                sq.RoutingRatio = (float)(cRout + cShat) / aliveC;
                if (cShat >= cRout && cShat >= cShaken && cShat >= cSteady) sq.DominantMoraleState = MoraleDefs.Shattered;
                else if (cRout >= cShaken && cRout >= cSteady) sq.DominantMoraleState = MoraleDefs.Routing;
                else if (cShaken >= cSteady) sq.DominantMoraleState = MoraleDefs.Shaken;
                else sq.DominantMoraleState = MoraleDefs.Steady;
            }
            else
            {
                sq.MoraleAvg = 0.0f;
                sq.RoutingRatio = 0.0f;
                sq.DominantMoraleState = MoraleDefs.Steady;
            }
        }
    }

    private static bool IsInFriendlySupply(FortressSystem fortresses, int fac, Vector2 pos)
    {
        if (fortresses == null || fortresses.Fortresses.Count == 0) return false;
        foreach (var f in fortresses.Fortresses)
            if (f.OwnerFaction == fac && pos.DistanceSquaredTo(f.KeepPos) <= f.SupplyRadius * f.SupplyRadius)
                return true;
        return false;
    }

    private static Vector2 NearestFriendlyFortPos(FortressSystem fortresses, int fac, Vector2 pos)
    {
        if (fortresses == null || fortresses.Fortresses.Count == 0) return Vector2.Inf;
        var bestP = Vector2.Inf;
        float bestDSq = float.PositiveInfinity;
        foreach (var f in fortresses.Fortresses)
        {
            if (f.OwnerFaction != fac) continue;
            float dSq = pos.DistanceSquaredTo(f.KeepPos);
            if (dSq < bestDSq) { bestDSq = dSq; bestP = f.KeepPos; }
        }
        return bestP;
    }

    private static float NearestEnemySquadDist(BattleWorld world, int myFac, Vector2 pos)
    {
        float bestSq = float.PositiveInfinity;
        foreach (var sq in world.Squads)
        {
            if (sq.Faction == myFac || world.GetSquadAliveCount(sq.Id) <= 0) continue;
            float dSq = pos.DistanceSquaredTo(sq.AnchorPos);
            if (dSq < bestSq) bestSq = dSq;
        }
        return float.IsFinite(bestSq) ? MathF.Sqrt(bestSq) : 999.0f;
    }
}
