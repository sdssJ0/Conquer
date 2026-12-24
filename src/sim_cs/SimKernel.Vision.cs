using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

public partial class SimKernel
{
    private readonly HashSet<long> _activeTerrainChunks = new();
    private readonly HashSet<long> _scratchTerrainChunks = new();
    private Rect2I _lastNavChunkRect;
    public int[] OutActiveTerrainChunks { get; private set; } = Array.Empty<int>();

    private float[] _unitVisionRange = Array.Empty<float>();
    private float[] _unitEyeHeight = Array.Empty<float>();
    private float _envVisionMult = 1.0f;

    public void SetEnvironmentConditions(float speedMult, bool riverFrozen, float visionMult)
    {
        _terrain.EnvSpeedMult = Math.Clamp(speedMult, 0.4f, 1.5f);
        _terrain.RiverFrozen = riverFrozen;
        _envVisionMult = Math.Clamp(visionMult, 0.35f, 1.5f);
    }

    public float[] OutObsX { get; private set; } = Array.Empty<float>();
    public float[] OutObsY { get; private set; } = Array.Empty<float>();
    public float[] OutObsEyeZ { get; private set; } = Array.Empty<float>();
    public float[] OutObsGroundH { get; private set; } = Array.Empty<float>();
    public float[] OutObsRange { get; private set; } = Array.Empty<float>();
    public Vector3[] OutObsShape { get; private set; } = Array.Empty<Vector3>();

    public int[] OutEnemySquadVisInts { get; private set; } = Array.Empty<int>();
    public Vector2[] OutEnemySquadVisSums { get; private set; } = Array.Empty<Vector2>();

    public int[] OutSquadAliveCount { get; private set; } = Array.Empty<int>();
    public Vector2[] OutSquadCentroid { get; private set; } = Array.Empty<Vector2>();
    public float[] OutSquadMaxEye { get; private set; } = Array.Empty<float>();
    public float[] OutSquadMaxVision { get; private set; } = Array.Empty<float>();
    private float[] _sqSumX = Array.Empty<float>();
    private float[] _sqSumY = Array.Empty<float>();
    private readonly List<int> _aiContactPairs = new(256);

    private readonly List<int> _visChanges = new(256);
    private readonly List<float> _obsXList = new(64);
    private readonly List<float> _obsYList = new(64);
    private readonly List<float> _obsEyeZList = new(64);
    private readonly List<float> _obsGndList = new(64);
    private readonly List<float> _obsRangeList = new(64);
    private readonly List<Vector3> _obsShapeList = new(64);

    private void ResetTerrainChunkPinning()
    {
        _activeTerrainChunks.Clear();
        _scratchTerrainChunks.Clear();
        _lastNavChunkRect = new Rect2I();
        OutActiveTerrainChunks = Array.Empty<int>();
    }

    public void SetUnitVisionStats(int typeId, float visionRange, float eyeHeight)
    {
        if ((uint)typeId < (uint)_unitVisionRange.Length)
        {
            _unitVisionRange[typeId] = visionRange;
            _unitEyeHeight[typeId] = eyeHeight;
        }
    }

    public void SyncRecentFireTimes(int[] ids, float[] times)
    {
        int len = Math.Min(ids.Length, times.Length);
        for (int k = 0; k < len; k++)
        {
            int id = ids[k];
            if ((uint)id < (uint)_soldierCount)
                _lastRangedFireTime[id] = times[k];
        }
    }

    /// <summary>
    /// Computes the set of terrain chunks outside navChunkRect needed by active squads and soldiers.
    /// Returns true only when the required chunk set or navChunkRect changed since the previous call.
    /// </summary>
    public bool UpdateActiveTerrainChunks(
        Rect2I navChunkRect,
        float chunkSizeM,
        Vector2[] activeSquadAnchors,
        byte[] squadActiveFlags,
        Vector2[] pendingPositions)
    {
        _scratchTerrainChunks.Clear();
        float invChunk = 1.0f / chunkSizeM;
        int navMinX = navChunkRect.Position.X;
        int navMinY = navChunkRect.Position.Y;
        int navEndX = navChunkRect.End.X;
        int navEndY = navChunkRect.End.Y;

        float innerMinX = navMinX * chunkSizeM + 8.0f;
        float innerMinY = navMinY * chunkSizeM + 8.0f;
        float innerMaxX = navEndX * chunkSizeM - 8.0f;
        float innerMaxY = navEndY * chunkSizeM - 8.0f;

        void PinNearby(float px, float py)
        {
            if (px >= innerMinX && px < innerMaxX && py >= innerMinY && py < innerMaxY)
                return;
            int loX = (int)MathF.Floor((px - 8.0f) * invChunk);
            int loY = (int)MathF.Floor((py - 8.0f) * invChunk);
            int hiX = (int)MathF.Floor((px + 8.0f) * invChunk);
            int hiY = (int)MathF.Floor((py + 8.0f) * invChunk);
            if (loX >= navMinX && loX < navEndX && loY >= navMinY && loY < navEndY &&
                hiX >= navMinX && hiX < navEndX && hiY >= navMinY && hiY < navEndY)
                return;
            for (int cy = loY; cy <= hiY; cy++)
                for (int cx = loX; cx <= hiX; cx++)
                    _scratchTerrainChunks.Add(((long)cx << 32) | (uint)cy);
        }

        for (int i = 0; i < activeSquadAnchors.Length; i++)
            PinNearby(activeSquadAnchors[i].X, activeSquadAnchors[i].Y);

        int sqLen = squadActiveFlags.Length;
        for (int i = 0; i < _soldierCount; i++)
        {
            if (_alive[i] == 0) continue;
            int sqIdx = _squadId[i];
            if ((uint)sqIdx < (uint)sqLen && squadActiveFlags[sqIdx] != 0)
                PinNearby(_posX[i], _posY[i]);
        }

        for (int i = 0; i < pendingPositions.Length; i++)
            PinNearby(pendingPositions[i].X, pendingPositions[i].Y);

        bool same = navChunkRect == _lastNavChunkRect &&
                    _scratchTerrainChunks.Count == _activeTerrainChunks.Count &&
                    _scratchTerrainChunks.SetEquals(_activeTerrainChunks);
        if (same) return false;

        _lastNavChunkRect = navChunkRect;
        _activeTerrainChunks.Clear();
        int[] outCoords = _scratchTerrainChunks.Count == 0 ? Array.Empty<int>() : new int[_scratchTerrainChunks.Count * 2];
        int idx = 0;
        foreach (long key in _scratchTerrainChunks)
        {
            _activeTerrainChunks.Add(key);
            outCoords[idx++] = (int)(key >> 32);
            outCoords[idx++] = unchecked((int)key);
        }
        OutActiveTerrainChunks = outCoords;
        return true;
    }

    private float SampleVisionEffHeight(float wx, float wy)
    {
        if (_vision.TrySampleEffHeight(wx, wy, out float h))
            return h;
        return SampleEffectiveHeight(new Vector2(wx, wy));
    }

    private void PushObserver(Vector2 pos, float gndH, float eyeZ, float maxR, Vector2 facing, float forwardOffset, float forestRangeScale)
    {
        Vector2 offset = facing * forwardOffset;
        float scale = 1.0f;
        if (facing != Vector2.Zero)
        {
            if (_vision.SampleForestNearest(pos.X, pos.Y) >= _vision.ForestDensityThreshold)
                scale = forestRangeScale;
        }
        _obsShapeList.Add(new Vector3(offset.X, offset.Y, scale));
        _obsXList.Add(pos.X);
        _obsYList.Add(pos.Y);
        _obsGndList.Add(gndH);
        _obsEyeZList.Add(eyeZ);
        _obsRangeList.Add(maxR);
    }

    /// <summary>
    /// Collects Blue squad observers (centroid + up to 2 smoothly gliding flank viewpoints) directly from C# soldier arrays.
    /// </summary>
    public void CollectBlueSquadObservers(
        int[] squadOffsets,
        int[] soldierIds,
        float[] squadFacings,
        int[] pendingIds,
        Vector2[] pendingPos,
        byte[] pendingAlive,
        float forwardOffset,
        float forestRangeScale)
    {
        _obsXList.Clear();
        _obsYList.Clear();
        _obsEyeZList.Clear();
        _obsGndList.Clear();
        _obsRangeList.Clear();
        _obsShapeList.Clear();

        // Temporarily apply pending position/alive overrides if any (usually 0-35 items).
        float[] savedX = null, savedY = null;
        byte[] savedAlive = null;
        int pLen = pendingIds.Length;
        if (pLen > 0)
        {
            savedX = new float[pLen];
            savedY = new float[pLen];
            savedAlive = new byte[pLen];
            for (int k = 0; k < pLen; k++)
            {
                int id = pendingIds[k];
                if ((uint)id >= (uint)_soldierCount) continue;
                savedX[k] = _posX[id];
                savedY[k] = _posY[id];
                savedAlive[k] = _alive[id];
                _posX[id] = pendingPos[k].X;
                _posY[id] = pendingPos[k].Y;
                _alive[id] = pendingAlive[k];
            }
        }

        int squadCount = squadFacings.Length;
        for (int sq = 0; sq < squadCount; sq++)
        {
            int start = squadOffsets[sq];
            int end = squadOffsets[sq + 1];
            int aliveCnt = 0;
            float sumX = 0f, sumY = 0f;
            float maxR = 0f, bestEyeH = 0f;

            for (int k = start; k < end; k++)
            {
                int sid = soldierIds[k];
                if ((uint)sid >= (uint)_soldierCount || _alive[sid] == 0) continue;
                aliveCnt++;
                sumX += _posX[sid];
                sumY += _posY[sid];
                int t = _unitTypeId[sid];
                if (_unitVisionRange[t] > maxR) maxR = _unitVisionRange[t];
                if (_unitEyeHeight[t] > bestEyeH) bestEyeH = _unitEyeHeight[t];
            }
            if (aliveCnt <= 0) continue;

            Vector2 centroid = new(sumX / aliveCnt, sumY / aliveCnt);
            float gndH = SampleVisionEffHeight(centroid.X, centroid.Y);
            Vector2 facing = Vector2.FromAngle(squadFacings[sq]);
            float effMaxR = maxR * _envVisionMult;
            PushObserver(centroid, gndH, gndH + bestEyeH, effMaxR, facing, forwardOffset, forestRangeScale);

            if (aliveCnt >= 4)
            {
                Vector2 farAPos = centroid;
                float farASq = 0f;
                for (int k = start; k < end; k++)
                {
                    int sid = soldierIds[k];
                    if ((uint)sid >= (uint)_soldierCount || _alive[sid] == 0) continue;
                    float dx = _posX[sid] - centroid.X;
                    float dy = _posY[sid] - centroid.Y;
                    float dsq = dx * dx + dy * dy;
                    if (dsq > farASq)
                    {
                        farASq = dsq;
                        farAPos = new Vector2(_posX[sid], _posY[sid]);
                    }
                }
                if (farASq > 36.0f)
                {
                    Vector2 farBPos = centroid;
                    float farBSq = 0f;
                    for (int k = start; k < end; k++)
                    {
                        int sid = soldierIds[k];
                        if ((uint)sid >= (uint)_soldierCount || _alive[sid] == 0) continue;
                        float dx = _posX[sid] - farAPos.X;
                        float dy = _posY[sid] - farAPos.Y;
                        float dsq = dx * dx + dy * dy;
                        if (dsq > farBSq)
                        {
                            farBSq = dsq;
                            farBPos = new Vector2(_posX[sid], _posY[sid]);
                        }
                    }
                    float spanM = MathF.Sqrt(farBSq);
                    if (spanM > 12.0f)
                    {
                        float flankT = Math.Clamp((spanM - 12.0f) / 10.0f, 0.0f, 1.0f);
                        flankT = flankT * flankT * (3.0f - 2.0f * flankT);
                        Vector2 ptA = centroid.Lerp(farAPos, flankT);
                        Vector2 ptB = centroid.Lerp(farBPos, flankT);
                        float ha = SampleVisionEffHeight(ptA.X, ptA.Y);
                        float hb = SampleVisionEffHeight(ptB.X, ptB.Y);
                        PushObserver(ptA, ha, ha + bestEyeH, effMaxR, facing, forwardOffset, forestRangeScale);
                        PushObserver(ptB, hb, hb + bestEyeH, effMaxR, facing, forwardOffset, forestRangeScale);
                    }
                }
            }
        }

        if (pLen > 0)
        {
            for (int k = 0; k < pLen; k++)
            {
                int id = pendingIds[k];
                if ((uint)id >= (uint)_soldierCount) continue;
                _posX[id] = savedX[k];
                _posY[id] = savedY[k];
                _alive[id] = savedAlive[k];
            }
        }

        OutObsX = _obsXList.ToArray();
        OutObsY = _obsYList.ToArray();
        OutObsEyeZ = _obsEyeZList.ToArray();
        OutObsGroundH = _obsGndList.ToArray();
        OutObsRange = _obsRangeList.ToArray();
        OutObsShape = _obsShapeList.ToArray();
    }

    /// <summary>
    /// Classifies visibility tier for all living soldiers in C# and returns only [id, tier, ...] pairs that changed.
    /// Also computes per-enemy-squad vision summary into OutEnemySquadVisInts / OutEnemySquadVisSums.
    /// </summary>
    public int[] ClassifyEnemyVisibility(
        bool fogOn,
        float simTime,
        int[] pendingIds,
        Vector2[] pendingPos,
        float[] pendingCharge,
        byte[] pendingAlive,
        float[] fortIntel, // [minX, minY, maxX, maxY, intelProgress, intelFreshTimer] per eligible enemy fort
        int[] enemySquadOffsets,
        int[] enemySoldierIds,
        float clearThreshold,
        float obscuredThreshold,
        float forestConceal,
        float recentFireWindow,
        float recentFireExposure,
        float chargeDustExposure,
        float proximityRadius,
        float bodyHeight,
        float rayStep,
        float reconClearThreshold,
        float reconObscuredThreshold)
    {
        _visChanges.Clear();

        float[] savedX = null, savedY = null, savedCharge = null;
        byte[] savedAlive = null;
        int pLen = pendingIds.Length;
        if (pLen > 0)
        {
            savedX = new float[pLen];
            savedY = new float[pLen];
            savedCharge = new float[pLen];
            savedAlive = new byte[pLen];
            for (int k = 0; k < pLen; k++)
            {
                int id = pendingIds[k];
                if ((uint)id >= (uint)_soldierCount) continue;
                savedX[k] = _posX[id];
                savedY[k] = _posY[id];
                savedCharge[k] = _chargeLevel[id];
                savedAlive[k] = _alive[id];
                _posX[id] = pendingPos[k].X;
                _posY[id] = pendingPos[k].Y;
                _chargeLevel[id] = pendingCharge[k];
                _alive[id] = pendingAlive[k];
            }
        }

        int fortCount = fortIntel.Length / 6;
        float forestThresh = _vision.ForestDensityThreshold;

        for (int i = 0; i < _soldierCount; i++)
        {
            if (_alive[i] == 0) continue;
            byte tier;
            if (!fogOn || _faction[i] == 0)
            {
                tier = 3; // CLEAR
            }
            else
            {
                float px = _posX[i];
                float py = _posY[i];
                float c = _vision.SampleClarity(px, py);
                bool baseUnblocked = c > 0.02f;

                float fDens = _vision.SampleForestNearest(px, py);
                if (fDens >= forestThresh)
                    c = MathF.Max(0.0f, c - forestConceal);

                if ((simTime - _lastRangedFireTime[i]) <= recentFireWindow)
                {
                    bool exposedOk = baseUnblocked;
                    if (!exposedOk)
                    {
                        float ground = SampleVisionEffHeight(px, py);
                        exposedOk = _vision.SeesRecentShot(new Vector2(px, py), ground, bodyHeight, rayStep);
                    }
                    if (exposedOk)
                        c = MathF.Max(c + recentFireExposure, obscuredThreshold + 0.08f);
                }

                if (_chargeLevel[i] >= 0.75f && c > 0.05f)
                    c = MathF.Min(1.0f, c + chargeDustExposure);

                if (c < clearThreshold)
                {
                    if (_spatialHash.HasEnemyWithin(px, py, proximityRadius, _faction[i], false, 0f, null, 0f, _vision))
                        c = MathF.Max(c, 0.85f);
                }

                for (int fi = 0; fi < fortCount; fi++)
                {
                    int b = fi * 6;
                    if (px >= fortIntel[b] && px <= fortIntel[b + 2] &&
                        py >= fortIntel[b + 1] && py <= fortIntel[b + 3])
                    {
                        float prog = fortIntel[b + 4];
                        float fresh = fortIntel[b + 5];
                        if (prog >= reconClearThreshold || fresh > 0.0f)
                            c = MathF.Max(c, 0.75f);
                        else if (prog >= reconObscuredThreshold)
                            c = MathF.Max(c, 0.28f);
                        break;
                    }
                }

                if (c >= clearThreshold) tier = 3; // CLEAR
                else if (c >= obscuredThreshold) tier = 2; // OBSCURED
                else tier = 1; // HIDDEN
            }

            if (_visibilityTier[i] != tier)
            {
                _visibilityTier[i] = tier;
                _visChanges.Add(i);
                _visChanges.Add(tier);
            }
        }

        // Aggregate per-enemy-squad vision summary in C# (eliminates GDScript per-soldier loop!)
        int esqCount = enemySquadOffsets.Length > 0 ? enemySquadOffsets.Length - 1 : 0;
        if (OutEnemySquadVisInts.Length != esqCount * 4)
            OutEnemySquadVisInts = new int[esqCount * 4];
        if (OutEnemySquadVisSums.Length != esqCount * 2)
            OutEnemySquadVisSums = new Vector2[esqCount * 2];

        for (int sq = 0; sq < esqCount; sq++)
        {
            int start = enemySquadOffsets[sq];
            int end = enemySquadOffsets[sq + 1];
            int aliveCnt = 0, clearCnt = 0, obsCnt = 0, hasDust = 0;
            float obsSumX = 0f, obsSumY = 0f, allSumX = 0f, allSumY = 0f;
            for (int k = start; k < end; k++)
            {
                int sid = enemySoldierIds[k];
                if ((uint)sid >= (uint)_soldierCount || _alive[sid] == 0) continue;
                aliveCnt++;
                float px = _posX[sid];
                float py = _posY[sid];
                byte t = _visibilityTier[sid];
                if (t >= 2) { allSumX += px; allSumY += py; }
                if (t == 3) clearCnt++;
                else if (t == 2)
                {
                    obsCnt++;
                    obsSumX += px;
                    obsSumY += py;
                    if (_chargeLevel[sid] >= 0.75f || _unitStats[_unitTypeId[sid]].IsMounted)
                        hasDust = 1;
                }
            }
            int ii = sq * 4;
            OutEnemySquadVisInts[ii] = aliveCnt;
            OutEnemySquadVisInts[ii + 1] = clearCnt;
            OutEnemySquadVisInts[ii + 2] = obsCnt;
            OutEnemySquadVisInts[ii + 3] = hasDust;
            int vi = sq * 2;
            OutEnemySquadVisSums[vi] = new Vector2(obsSumX, obsSumY);
            OutEnemySquadVisSums[vi + 1] = new Vector2(allSumX, allSumY);
        }

        if (pLen > 0)
        {
            for (int k = 0; k < pLen; k++)
            {
                int id = pendingIds[k];
                if ((uint)id >= (uint)_soldierCount) continue;
                _posX[id] = savedX[k];
                _posY[id] = savedY[k];
                _chargeLevel[id] = savedCharge[k];
                _alive[id] = savedAlive[k];
            }
        }

        return _visChanges.Count == 0 ? Array.Empty<int>() : _visChanges.ToArray();
    }

    /// <summary>
    /// Exact 2.5D point-to-point LOS evaluator in C# (replaces GDScript ray-march in VisionSystem &amp; AI contact scans).
    /// </summary>
    public float EvaluatePointLos(
        Vector2 fromPos,
        float fromEyeH,
        Vector2 toPos,
        float toBodyH,
        float maxRange,
        Vector2 facing,
        bool fromInForest,
        float heightGain,
        float heightCap,
        float forwardOffset,
        float forestRangeScale,
        float rayStep)
    {
        Vector2 delta = toPos - fromPos;
        float dist = delta.Length();
        if (dist < 0.01f) return 1.0f;

        float fromGnd = SampleVisionEffHeight(fromPos.X, fromPos.Y);
        float toGnd = SampleVisionEffHeight(toPos.X, toPos.Y);
        float dhAdv = fromGnd - toGnd;
        float heightBonus = Math.Clamp(dhAdv * heightGain, 0.0f, heightCap);
        float effRange = maxRange + heightBonus;

        if (facing != Vector2.Zero)
        {
            Vector2 offset = facing.Normalized() * forwardOffset;
            float along = MathF.Max(0.0f, (delta / dist).Dot(offset));
            float dirFactor = along + MathF.Sqrt(MathF.Max(0.0f, 1.0f - 2.0f * offset.Length() + along * along));
            effRange *= dirFactor;
            if (fromInForest)
                effRange *= forestRangeScale;
        }
        if (dist > effRange) return 0.0f;

        float eyeZ = fromGnd + fromEyeH;
        float targetZ = toGnd + toBodyH;
        float targetSlope = (targetZ - eyeZ) / dist;

        Vector2 dir = delta / dist;
        float s = rayStep;
        float maxSlope = float.NegativeInfinity;
        float forestAccum = 0.0f;

        int w = _vision.Width;
        int h = _vision.Height;
        float ox = _vision.OriginX;
        float oy = _vision.OriginY;
        float invCs = _vision.InvCellSize;
        var effBuf = _vision.EffHeight;
        var wallBuf = _vision.WallBlockHeight;
        var forestBuf = _vision.ForestDensity;
        float forestThresh = _vision.ForestDensityThreshold;

        while (s < dist - 0.5f)
        {
            float px = fromPos.X + dir.X * s;
            float py = fromPos.Y + dir.Y * s;
            int gx = (int)MathF.Floor((px - ox) * invCs + 0.5f);
            int gy = (int)MathF.Floor((py - oy) * invCs + 0.5f);
            float hCell, bCell, fCell;
            if ((uint)gx < (uint)w && (uint)gy < (uint)h)
            {
                int idx = gy * w + gx;
                hCell = effBuf[idx];
                bCell = wallBuf[idx];
                fCell = forestBuf[idx];
            }
            else
            {
                hCell = SampleEffectiveHeight(new Vector2(px, py));
                bCell = hCell;
                fCell = 0.0f;
            }

            float blockSlope = (bCell - eyeZ) / s;
            if (blockSlope > maxSlope)
            {
                maxSlope = blockSlope;
                if (maxSlope > targetSlope)
                    return 0.0f;
            }

            float rayZ = eyeZ + MathF.Max(maxSlope, targetSlope) * s;
            if (rayZ <= hCell + VisionKernelCs.ForestCanopyHeight && fCell >= forestThresh)
                forestAccum += rayStep * VisionKernelCs.ForestAttenuationPerMeter * fCell;

            s += rayStep;
        }

        if (targetSlope < maxSlope) return 0.0f;
        return Math.Clamp(1.0f - dist / effRange - forestAccum, 0.0f, 1.0f);
    }

    /// <summary>
    /// Computes per-squad alive count, centroid, max eye height, and max vision range in a single O(N) C# pass.
    /// </summary>
    public void ComputeSquadSummaries(
        int squadCount,
        Vector2[] squadAnchors,
        int[] pendingIds,
        Vector2[] pendingPos,
        byte[] pendingAlive,
        int[] pendingSquadIdx)
    {
        if (OutSquadAliveCount.Length != squadCount)
        {
            OutSquadAliveCount = new int[squadCount];
            OutSquadCentroid = new Vector2[squadCount];
            OutSquadMaxEye = new float[squadCount];
            OutSquadMaxVision = new float[squadCount];
            _sqSumX = new float[squadCount];
            _sqSumY = new float[squadCount];
        }
        else
        {
            Array.Clear(OutSquadAliveCount, 0, squadCount);
            Array.Clear(OutSquadMaxEye, 0, squadCount);
            Array.Clear(OutSquadMaxVision, 0, squadCount);
            Array.Clear(_sqSumX, 0, squadCount);
            Array.Clear(_sqSumY, 0, squadCount);
        }

        float[] savedX = null, savedY = null;
        byte[] savedAlive = null;
        int[] savedSq = null;
        int pLen = pendingIds.Length;
        if (pLen > 0)
        {
            savedX = new float[pLen];
            savedY = new float[pLen];
            savedAlive = new byte[pLen];
            savedSq = new int[pLen];
            for (int k = 0; k < pLen; k++)
            {
                int id = pendingIds[k];
                if ((uint)id >= (uint)_soldierCount) continue;
                savedX[k] = _posX[id];
                savedY[k] = _posY[id];
                savedAlive[k] = _alive[id];
                savedSq[k] = _squadId[id];
                _posX[id] = pendingPos[k].X;
                _posY[id] = pendingPos[k].Y;
                _alive[id] = pendingAlive[k];
                _squadId[id] = pendingSquadIdx[k];
            }
        }

        for (int i = 0; i < _soldierCount; i++)
        {
            if (_alive[i] == 0) continue;
            int sq = _squadId[i];
            if ((uint)sq >= (uint)squadCount) continue;
            OutSquadAliveCount[sq]++;
            _sqSumX[sq] += _posX[i];
            _sqSumY[sq] += _posY[i];
            int t = _unitTypeId[i];
            if (_unitEyeHeight[t] > OutSquadMaxEye[sq]) OutSquadMaxEye[sq] = _unitEyeHeight[t];
            if (_unitVisionRange[t] * _envVisionMult > OutSquadMaxVision[sq]) OutSquadMaxVision[sq] = _unitVisionRange[t] * _envVisionMult;
        }

        for (int sq = 0; sq < squadCount; sq++)
        {
            int c = OutSquadAliveCount[sq];
            OutSquadCentroid[sq] = c > 0 ? new Vector2(_sqSumX[sq] / c, _sqSumY[sq] / c) : squadAnchors[sq];
        }

        if (pLen > 0)
        {
            for (int k = 0; k < pLen; k++)
            {
                int id = pendingIds[k];
                if ((uint)id >= (uint)_soldierCount) continue;
                _posX[id] = savedX[k];
                _posY[id] = savedY[k];
                _alive[id] = savedAlive[k];
                _squadId[id] = savedSq[k];
            }
        }
    }

    /// <summary>
    /// Evaluates all Red-squad &amp; Red-fortress LOS observations against Blue squads plus 40m one-hop radio relays.
    /// Returns flat [redLocalIdx, blueLocalIdx, ...] contact pairs.
    /// </summary>
    public int[] BatchScanAiContacts(
        bool fogOn,
        Vector2[] redCenters,
        float[] redEyes,
        float[] redReaches,
        float[] redFacings,
        byte[] redInForest,
        Vector2[] blueCenters,
        byte[] blueInForest,
        Vector2[] fortKeeps,
        float towerEye,
        float fortRange,
        float targetBodyHeight,
        float forestConceal,
        float obscuredThreshold,
        float heightGain,
        float heightCap,
        float forwardOffset,
        float forestRangeScale,
        float rayStep)
    {
        int rCount = redCenters.Length;
        int bCount = blueCenters.Length;
        if (rCount == 0 || bCount == 0) return Array.Empty<int>();

        if (!fogOn)
        {
            var all = new int[rCount * bCount * 2];
            int p = 0;
            for (int r = 0; r < rCount; r++)
                for (int b = 0; b < bCount; b++)
                {
                    all[p++] = r;
                    all[p++] = b;
                }
            return all;
        }

        int fCount = fortKeeps.Length;
        int totalObs = rCount + fCount;
        // Bitset or flat bool matrix: directSeen[obs * bCount + b]
        bool[] directSeen = new bool[totalObs * bCount];
        bool[] obsHasAny = new bool[totalObs];

        for (int r = 0; r < rCount; r++)
        {
            Vector2 pos = redCenters[r];
            float eye = redEyes[r];
            float reach = redReaches[r];
            float limitSq = (reach + heightCap) * (reach + heightCap);
            Vector2 facing = Vector2.FromAngle(redFacings[r]);
            bool inForest = redInForest[r] != 0;
            int row = r * bCount;
            for (int b = 0; b < bCount; b++)
            {
                Vector2 bp = blueCenters[b];
                float dSq = pos.DistanceSquaredTo(bp);
                if (dSq > limitSq) continue;
                // Guaranteed close-range detection (<= 18m centroid-to-centroid = face-to-face contact,
                // prevents AI in forests from freezing while enemies stand right in front of them!)
                if (dSq <= 18.0f * 18.0f && (!_fortresses.HasFortresses || _vision.CloseSightClear(pos.X, pos.Y, bp.X, bp.Y)))
                {
                    directSeen[row + b] = true;
                    obsHasAny[r] = true;
                    continue;
                }
                float clarity = EvaluatePointLos(
                    pos, eye, bp, targetBodyHeight, reach, facing, inForest,
                    heightGain, heightCap, forwardOffset, forestRangeScale, rayStep);
                if (blueInForest[b] != 0) clarity -= forestConceal;
                if (clarity >= obscuredThreshold)
                {
                    directSeen[row + b] = true;
                    obsHasAny[r] = true;
                }
            }
        }

        float fortLimitSq = (fortRange + heightCap) * (fortRange + heightCap);
        for (int f = 0; f < fCount; f++)
        {
            Vector2 pos = fortKeeps[f];
            int obsIdx = rCount + f;
            int row = obsIdx * bCount;
            for (int b = 0; b < bCount; b++)
            {
                Vector2 bp = blueCenters[b];
                if (pos.DistanceSquaredTo(bp) > fortLimitSq) continue;
                float clarity = EvaluatePointLos(
                    pos, towerEye, bp, targetBodyHeight, fortRange, Vector2.Zero, false,
                    heightGain, heightCap, forwardOffset, forestRangeScale, rayStep);
                if (blueInForest[b] != 0) clarity -= forestConceal;
                if (clarity >= obscuredThreshold)
                {
                    directSeen[row + b] = true;
                    obsHasAny[obsIdx] = true;
                }
            }
        }

        _aiContactPairs.Clear();
        bool[] merged = new bool[bCount];
        for (int r = 0; r < rCount; r++)
        {
            Array.Clear(merged, 0, bCount);
            Vector2 pos = redCenters[r];
            int selfRow = r * bCount;
            if (obsHasAny[r])
            {
                for (int b = 0; b < bCount; b++)
                    if (directSeen[selfRow + b]) merged[b] = true;
            }
            for (int other = 0; other < rCount; other++)
            {
                if (other == r || !obsHasAny[other]) continue;
                if (pos.DistanceSquaredTo(redCenters[other]) <= 1600.0f)
                {
                    int oRow = other * bCount;
                    for (int b = 0; b < bCount; b++)
                        if (directSeen[oRow + b]) merged[b] = true;
                }
            }
            for (int f = 0; f < fCount; f++)
            {
                int obsIdx = rCount + f;
                if (!obsHasAny[obsIdx]) continue;
                if (pos.DistanceSquaredTo(fortKeeps[f]) <= 1600.0f)
                {
                    int fRow = obsIdx * bCount;
                    for (int b = 0; b < bCount; b++)
                        if (directSeen[fRow + b]) merged[b] = true;
                }
            }
            for (int b = 0; b < bCount; b++)
            {
                if (merged[b])
                {
                    _aiContactPairs.Add(r);
                    _aiContactPairs.Add(b);
                }
            }
        }

        return _aiContactPairs.Count == 0 ? Array.Empty<int>() : _aiContactPairs.ToArray();
    }
}
