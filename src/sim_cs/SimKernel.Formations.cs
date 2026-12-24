using System;
using Godot;

namespace Conquerer.Sim;

public partial class SimKernel
{
    // One occupancy snapshot per recruitment slice. Pending script rows include
    // newly recruited soldiers that have not advanced through StepAll yet.
    private Vector2[] _recruitNeighbors = Array.Empty<Vector2>();
    private bool[] _recruitOverrides = Array.Empty<bool>();
    private int _neighborCount;
    private Vector2[] _recruitOffsets = Array.Empty<Vector2>();
    private double _clearanceSq;
    private double _reachSq;

    public void BeginRecruitProbe(Vector2 center, Vector2[] offsets, double clearance,
        int[] pendingIds, Vector2[] pendingPositions)
    {
        if (pendingIds.Length != pendingPositions.Length)
            throw new ArgumentException("Recruit position overrides must match IDs");
        int capacity = _soldierCount + pendingIds.Length;
        if (_recruitNeighbors.Length < capacity)
            Array.Resize(ref _recruitNeighbors, Math.Max(capacity, _recruitNeighbors.Length * 2));
        if (_recruitOverrides.Length < _alive.Length)
            Array.Resize(ref _recruitOverrides, _alive.Length);
        _neighborCount = 0;
        _recruitOffsets = offsets;
        _clearanceSq = clearance * clearance;
        double reach = clearance;
        foreach (var offset in offsets)
            reach = Math.Max(reach, offset.Length() + clearance);
        _reachSq = (reach + 0.001) * (reach + 0.001);
        for (int k = 0; k < pendingIds.Length; ++k)
        {
            int id = pendingIds[k];
            if ((uint)id < _soldierCount) _recruitOverrides[id] = true;
            Vector2 position = pendingPositions[k];
            if (position.IsFinite() && center.DistanceSquaredTo(position) < 3600f)
                _recruitNeighbors[_neighborCount++] = position;
        }
        for (int id = 0; id < _soldierCount; ++id)
        {
            if (_alive[id] == 0 || _recruitOverrides[id]) continue;
            Vector2 position = new(_posX[id], _posY[id]);
            if (center.DistanceSquaredTo(position) < 3600f)
                _recruitNeighbors[_neighborCount++] = position;
        }
        foreach (int id in pendingIds)
            if ((uint)id < _soldierCount) _recruitOverrides[id] = false;
    }

    public bool RecruitSiteFree(Vector2 site, Rect2 bounds)
    {
        foreach (var offset in _recruitOffsets)
            if (!bounds.HasPoint(site + offset)) return false;
        for (int i = 0; i < _neighborCount; ++i)
        {
            Vector2 neighbor = _recruitNeighbors[i];
            if (site.DistanceSquaredTo(neighbor) > _reachSq) continue;
            foreach (var offset in _recruitOffsets)
                if (neighbor.DistanceSquaredTo(site + offset) < _clearanceSq) return false;
        }
        return true;
    }

    // Called before steering only for squads without pending script edits.
    // Keep the original member order and double accumulator for unchanged pacing.
    private readonly double[] _marchStats = new double[3];

    public double[] ReadMarchStats(int[] ids, Vector2 anchor, float facing, bool includeLag)
    {
        int living = 0, engaged = 0;
        double lag = 0;
        foreach (int id in ids)
        {
            if (_alive[id] == 0) continue;
            living++;
            if (_state[id] == 2) engaged++;
            if (!includeLag) continue;
            Vector2 offset = new(_slotOffX[id], _slotOffY[id]);
            Vector2 position = new(_posX[id], _posY[id]);
            lag += Math.Min(12f, position.DistanceTo(anchor + offset.Rotated(facing)));
        }
        _marchStats[0] = living;
        _marchStats[1] = engaged;
        _marchStats[2] = lag;
        return _marchStats;
    }

    // Never write temporary column or rally positions into the persistent formation.
    private float[] _marchX = Array.Empty<float>();
    private float[] _marchY = Array.Empty<float>();
    private Vector2[] _rallyOffsets = Array.Empty<Vector2>();
    private Vector2[] _colPts = new Vector2[72];
    private float[] _colArcs = new float[72];
    private int[] _colIds = Array.Empty<int>();
    private float[] _colScores = Array.Empty<float>();
    private float[] _colSideSign = Array.Empty<float>();

    private void PrepareMarchSlots(int n, int[] commands, int start, float[] squadData)
    {
        if (_marchX.Length < n)
        {
            _marchX = new float[_slotOffX.Length];
            _marchY = new float[_slotOffY.Length];
        }
        Array.Copy(_slotOffX, _marchX, n);
        Array.Copy(_slotOffY, _marchY, n);

        // Each group contains [squad index or -1 for a shared rally, count, ordered IDs...].
        while (start < commands.Length)
        {
            int squad = commands[start++];
            int size = commands[start++];
            var ids = commands.AsSpan(start, size);
            if (squad == -1)
                PlaceRally(ids);
            else
                PlaceColumn(ids, _squads[squad], squadData[squad * 9 + 7], squadData[squad * 9 + 8]);
            start += size;
        }
    }

    private void PlaceRally(ReadOnlySpan<int> ids)
    {
        if (_rallyOffsets.Length < ids.Length)
        {
            int first = _rallyOffsets.Length;
            Array.Resize(ref _rallyOffsets, Math.Max(ids.Length, first * 2));
            for (int rank = first; rank < _rallyOffsets.Length; rank++)
            {
                double angle = rank * 2.39996323;
                double radius = 0.55 * Math.Sqrt(rank);
                _rallyOffsets[rank] = new Vector2((float)(Math.Cos(angle) * radius), (float)(Math.Sin(angle) * radius));
            }
        }
        int index = 0;
        foreach (int id in ids)
        {
            if (_alive[id] == 0) continue;
            Vector2 slot = _rallyOffsets[index++];
            _marchX[id] = slot.X;
            _marchY[id] = slot.Y;
        }
    }

    private void PlaceColumn(ReadOnlySpan<int> ids, SteeringKernelCs.SquadState squad, float spacing, float blend)
    {
        Vector2 anchor = new(squad.AnchorX, squad.AnchorY);
        int ptCount = 0;
        _colPts[ptCount] = anchor;
        _colArcs[ptCount] = 0f;
        ptCount++;
        for (int cursor = squad.TrailStart + squad.TrailCount - 1; cursor >= squad.TrailStart; cursor--)
        {
            Vector2 pt = new(_trailX[cursor], _trailY[cursor]);
            float segLen = _colPts[ptCount - 1].DistanceTo(pt);
            if (segLen < 0.01f) continue;
            if (ptCount >= _colPts.Length)
            {
                Array.Resize(ref _colPts, _colPts.Length * 2);
                Array.Resize(ref _colArcs, _colArcs.Length * 2);
            }
            _colPts[ptCount] = pt;
            _colArcs[ptCount] = _colArcs[ptCount - 1] + segLen;
            ptCount++;
        }

        Vector2 headFwd = ptCount >= 2 ? (_colPts[0] - _colPts[1]).Normalized() : Vector2.FromAngle(squad.AnchorFacing);
        Vector2 tailBackDir = ptCount >= 2 ? (_colPts[ptCount - 1] - _colPts[ptCount - 2]).Normalized() : -headFwd;

        if (_colIds.Length < ids.Length)
        {
            int cap = Math.Max(ids.Length, _colIds.Length * 2);
            _colIds = new int[cap];
            _colScores = new float[cap];
            _colSideSign = new float[cap];
        }

        int living = 0;
        foreach (int id in ids)
        {
            if (_alive[id] == 0) continue;
            Vector2 pos = new(_posX[id], _posY[id]);

            // Project soldier onto column centerline (head ray, polyline segments, tail ray).
            Vector2 dHead = pos - _colPts[0];
            float ahead = dHead.Dot(headFwd);
            float bestArc;
            float bestDistSq;
            float bestSide;
            if (ahead > 0f)
            {
                Vector2 proj = _colPts[0] + headFwd * ahead;
                bestArc = -ahead;
                bestDistSq = pos.DistanceSquaredTo(proj);
                bestSide = dHead.Dot(headFwd.Orthogonal());
            }
            else
            {
                bestArc = 0f;
                bestDistSq = dHead.LengthSquared();
                bestSide = dHead.Dot(headFwd.Orthogonal());
            }

            for (int k = 0; k < ptCount - 1; k++)
            {
                Vector2 a = _colPts[k];
                Vector2 b = _colPts[k + 1];
                Vector2 ab = b - a;
                float lenSq = ab.LengthSquared();
                if (lenSq < 1e-6f) continue;
                float t = Math.Clamp((pos - a).Dot(ab) / lenSq, 0f, 1f);
                Vector2 proj = a + ab * t;
                float distSq = pos.DistanceSquaredTo(proj);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    float segLen = MathF.Sqrt(lenSq);
                    bestArc = _colArcs[k] + t * segLen;
                    Vector2 segFwd = -ab / segLen;
                    bestSide = (pos - proj).Dot(segFwd.Orthogonal());
                }
            }

            Vector2 dTail = pos - _colPts[ptCount - 1];
            float behind = dTail.Dot(tailBackDir);
            if (behind > 0f)
            {
                Vector2 proj = _colPts[ptCount - 1] + tailBackDir * behind;
                float distSq = pos.DistanceSquaredTo(proj);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestArc = _colArcs[ptCount - 1] + behind;
                    Vector2 tailFwd = -tailBackDir;
                    bestSide = (pos - proj).Dot(tailFwd.Orthogonal());
                }
            }

            // Soldiers already aligned on the centerline and farther forward take front ranks;
            // off-column wing soldiers slot smoothly into openings behind them without pulling anyone back.
            float latDist = MathF.Sqrt(bestDistSq);
            _colIds[living] = id;
            _colScores[living] = bestArc + latDist * 0.85f;
            _colSideSign[living] = bestSide;
            living++;
        }

        if (living == 0) return;

        // Sort living members by ascending progress score (deterministic tie-break by id).
        for (int i = 1; i < living; i++)
        {
            int curId = _colIds[i];
            float curScore = _colScores[i];
            float curSide = _colSideSign[i];
            int j = i - 1;
            while (j >= 0 && (_colScores[j] > curScore || (_colScores[j] == curScore && _colIds[j] > curId)))
            {
                _colIds[j + 1] = _colIds[j];
                _colScores[j + 1] = _colScores[j];
                _colSideSign[j + 1] = _colSideSign[j];
                j--;
            }
            _colIds[j + 1] = curId;
            _colScores[j + 1] = curScore;
            _colSideSign[j + 1] = curSide;
        }

        // Match each 2-abreast pair to their current left/right lane to prevent lane-crossing jitter.
        for (int p = 0; p + 1 < living; p += 2)
        {
            if (_colSideSign[p] > _colSideSign[p + 1])
            {
                (_colIds[p], _colIds[p + 1]) = (_colIds[p + 1], _colIds[p]);
                (_colScores[p], _colScores[p + 1]) = (_colScores[p + 1], _colScores[p]);
                (_colSideSign[p], _colSideSign[p + 1]) = (_colSideSign[p + 1], _colSideSign[p]);
            }
        }

        double pitch = Math.Max(1.45, spacing);
        float dxT = squad.TargetX - squad.AnchorX;
        float dyT = squad.TargetY - squad.AnchorY;
        bool isMoving = (dxT * dxT + dyT * dyT) > 1.0f;

        int seg = 0;
        for (int rank = 0; rank < living; rank++)
        {
            int id = _colIds[rank];
            float back = (float)((rank / 2) * pitch);
            while (seg < ptCount - 2 && _colArcs[seg + 1] < back)
                seg++;

            Vector2 center;
            Vector2 slotFwd;
            if (ptCount >= 2 && back <= _colArcs[ptCount - 1])
            {
                float segStart = _colArcs[seg];
                float segEnd = _colArcs[seg + 1];
                float segLen = Math.Max(0.001f, segEnd - segStart);
                float frac = Math.Clamp((back - segStart) / segLen, 0f, 1f);
                center = _colPts[seg].Lerp(_colPts[seg + 1], frac);
                slotFwd = (_colPts[seg] - _colPts[seg + 1]) / segLen;
            }
            else
            {
                float extra = back - _colArcs[ptCount - 1];
                center = _colPts[ptCount - 1] + tailBackDir * extra;
                slotFwd = -tailBackDir;
            }

            float wing = (float)(pitch * ((rank & 1) == 0 ? -0.45 : 0.45));
            Vector2 target = center + slotFwd.Orthogonal() * wing;

            // Forward-only queueing: while advancing, never pull a soldier backward to reach a slot;
            // hold longitudinally and merge laterally into openings as the column moves past.
            if (isMoving)
            {
                Vector2 pos = new(_posX[id], _posY[id]);
                float along = (target - pos).Dot(slotFwd);
                if (along < -0.35f)
                    target -= slotFwd * along;
            }

            Vector2 local = (target - anchor).Rotated(-squad.AnchorFacing);
            Vector2 slot = new Vector2(_slotOffX[id], _slotOffY[id]).Lerp(local, blend);
            _marchX[id] = slot.X;
            _marchY[id] = slot.Y;
        }
    }
}
