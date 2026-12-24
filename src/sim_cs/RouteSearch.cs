using Godot;
using System;

namespace Conquerer.Sim;

// The normal world shares the simulation grid by reference. Standalone tools
// can publish a grid once per rebuild, never once per destination.
public sealed class RouteSearch
{
    private NavGridCs _grid;
    public int Expanded { get; private set; }
    public int[] Next { get; private set; }
    public float[] Distance { get; private set; }

    private Vector2 _origin;
    private double _cell;
    public void Bind(SimKernel kernel, Vector2 origin, double cell)
    {
        _grid = kernel.Routes;
        _origin = origin;
        _cell = cell;
    }

    public void Publish(int width, int height, byte[] passable, byte[] near, float[] cost,
        float[] elevation, byte[] ramp, byte[] ladder, byte[] wall, byte[] fort, int[] regions, int[] ground, Vector2 origin, double cell)
    {
        _origin = origin;
        _cell = cell;
        _grid = new NavGridCs
        {
            Width = width, Height = height, Passable = passable, NearObstacle = near,
            BaseCost = cost, EffHeight = elevation, IsRamp = ramp, IsLadder = ladder,
            IsWallTop = wall, NearFort = fort, RegionId = regions, GroundRegionId = ground
        };
    }

    private int X(double x) => Math.Clamp((int)Math.Round((x - _origin.X) * (1 / _cell),
        MidpointRounding.AwayFromZero), 0, _grid.Width - 1);
    private int Y(double y) => Math.Clamp((int)Math.Round((y - _origin.Y) * (1 / _cell),
        MidpointRounding.AwayFromZero), 0, _grid.Height - 1);

    public int NearestRegion(int region, Vector2 goal, bool mounted)
    {
        var labels = mounted ? _grid.GroundRegionId : _grid.RegionId;
        double best = double.PositiveInfinity;
        int result = -1;
        for (int i = 0; i < labels.Length; ++i)
        {
            if (labels[i] != region) continue;
            double dx = _origin.X + (i % _grid.Width) * _cell - goal.X;
            double dy = _origin.Y + (i / _grid.Width) * _cell - goal.Y;
            double distance = dx * dx + dy * dy;
            if (distance < best) { best = distance; result = i; }
        }
        return result;
    }

    public int Snap(Vector2 point, int maxRing, bool connected, bool streaming, bool tier,
        double level, Callable segment)
    {
        int x = X(point.X), y = Y(point.Y), w = _grid.Width, h = _grid.Height;
        bool Same(int i) => !tier || Math.Abs(_grid.EffHeight[i] - level) <= 2.6;
        Vector2 Position(int cx, int cy) => new((float)(_origin.X + cx * _cell), (float)(_origin.Y + cy * _cell));
        int start = y * w + x;
        if (_grid.Passable[start] == 1 && Same(start) &&
            (!connected || !streaming || segment.Call(point, Position(x, y)).AsBool())) return start;
        int nearest = -1, same = -1;
        float best = float.PositiveInfinity, bestTier = float.PositiveInfinity;
        for (int ring = 0; ring <= maxRing; ring++)
        {
            int left = Math.Max(0, x - ring), right = Math.Min(w - 1, x + ring);
            int top = Math.Max(0, y - ring), bottom = Math.Min(h - 1, y + ring);
            for (int cy = top; cy <= bottom; cy++)
            for (int cx = left; cx <= right; cx++)
            {
                if (cy != top && cy != bottom && cx != left && cx != right) continue;
                int i = cy * w + cx;
                if (_grid.Passable[i] == 0) continue;
                Vector2 candidate = Position(cx, cy);
                if (connected && !segment.Call(point, candidate).AsBool()) continue;
                float d = point.DistanceSquaredTo(candidate);
                if (d < best || (Mathf.IsEqualApprox(d, best) && i < nearest))
                { nearest = i; best = d; }
                if (Same(i) && d < bestTier) { same = i; bestTier = d; }
            }
            if (same >= 0) return same;
        }
        return nearest;
    }

    private float[] _length = Array.Empty<float>(), _cost = Array.Empty<float>(), _step = Array.Empty<float>();
    public Vector2[] Smooth(Vector2[] points, bool mounted, bool forts, bool verify, bool streaming,
        Callable segment, Callable step, Callable passable)
    {
        int n = points.Length;
        if (n <= 2) return points;
        if (_length.Length < n)
        {
            _length = new float[n];
            _cost = new float[n];
            _step = new float[n];
        }
        int width = _grid.Width;
        for (int i = 1; i < n; ++i)
        {
            Vector2 mid = (points[i - 1] + points[i]) * 0.5f;
            double distance = points[i - 1].DistanceTo(points[i]);
            float cost = _grid.BaseCost[Y(mid.Y) * width + X(mid.X)];
            _step[i - 1] = cost;
            _length[i] = (float)(_length[i - 1] + distance);
            _cost[i] = (float)(_cost[i - 1] + distance * cost);
        }
        int anchor = 0, count = 1;
        while (anchor < n - 1)
        {
            int candidate = n - 1;
            while (candidate > anchor + 1 && !Shortcut(anchor, candidate)) candidate--;
            points[count++] = points[candidate];
            anchor = candidate;
        }
        Array.Resize(ref points, count);
        return points;

        bool Shortcut(int from, int to)
        {
            Vector2 a = points[from], b = points[to];
            if (verify && streaming && !segment.Call(a, b).AsBool()) return false;
            double distance = a.DistanceTo(b);
            if (distance < 0.01) return true;
            double max = 1;
            for (int k = from; k < to; k++) max = Math.Max(max, _step[k]);
            int steps = Math.Max(2, (int)Math.Ceiling(distance / 0.5));
            int oldX = X(a.X), oldY = Y(a.Y), old = oldY * width + oldX;
            Vector2 previous = a;
            double sum = 0, inv = 1.0 / steps;
            for (int i = 1; i <= steps; i++)
            {
                double t = i * inv;
                double px = a.X + ((double)b.X - a.X) * t, py = a.Y + ((double)b.Y - a.Y) * t;
                int x = X(px), y = Y(py), cell = y * width + x;
                if (!_grid.CanEnter(cell, mounted)) return false;
                double cost = _grid.BaseCost[cell];
                if (i < steps && cost > max + 0.65) return false;
                Vector2 current = new((float)px, (float)py);
                if (forts)
                {
                    if (cell != old && !_grid.LegalEdge(old, cell, false, true, x != oldX && y != oldY)) return false;
                    if ((_grid.IsRamp[cell] != 0 || _grid.IsRamp[old] != 0 ||
                        Math.Abs((double)_grid.EffHeight[cell] - _grid.EffHeight[old]) > 0.5) &&
                        !step.Call(previous, current).AsBool()) return false;
                }
                if ((verify || _grid.NearObstacle[cell] != 0) && !passable.Call(current).AsBool()) return false;
                if (i < steps) sum += cost;
                previous = current;
                old = cell;
                oldX = x;
                oldY = y;
            }
            return (double)_length[to] - _length[from] <= 0.01 ||
                distance * (sum / (steps - 1)) <= ((double)_cost[to] - _cost[from]) * 1.08;
        }
    }

    public int[] Search(int start, int goal, bool mounted, bool forts, bool exact,
        int limit, double speed, Callable edge)
    {
        var result = _grid.SearchRoute(start, goal, mounted, forts, exact, limit, speed, edge, out int expanded);
        Expanded = expanded;
        return result;
    }

    public void BuildBand(int[] spine, int limit, bool forts, Callable edge)
    {
        _grid.BuildBand(spine, limit, forts, edge, out var next, out var distance);
        Next = next;
        Distance = distance;
    }
}

public sealed partial class NavGridCs
{
    private const double Diagonal = 1.41421356;

    internal bool CanEnter(int index, bool mounted) => Passable[index] != 0 &&
        (!mounted || (IsWallTop[index] == 0 && IsRamp[index] == 0 && IsLadder[index] == 0));

    internal bool LegalEdge(int a, int b, bool mounted, bool forts, bool diagonal)
    {
        if (forts && !CanStepCells(a, b)) return false;
        if (!diagonal) return true;
        int first = a / Width * Width + b % Width, second = b / Width * Width + a % Width;
        if (Passable[first] == 0 || Passable[second] == 0) return false;
        if (mounted && (IsWallTop[first] != 0 || IsRamp[first] != 0 ||
                        IsWallTop[second] != 0 || IsRamp[second] != 0)) return false;
        return !forts || (CanStepCells(a, first) && CanStepCells(a, second) &&
                          CanStepCells(first, b) && CanStepCells(second, b));
    }

    // Preserve the original double expressions, float score storage and
    // heap ordering by (score, cell). Tied costs affect the entire simulation.
    internal int[] SearchRoute(int start, int goal, bool mounted, bool forts, bool exact,
        int limit, double speed, Callable edge, out int expanded)
    {
        int count = Width * Height;
        if (_gScore.Length < count)
        {
            _gScore = new float[count];
            _cameFrom = new int[count];
            _visitStamp = new int[count];
            _closedStamp = new int[count];
        }
        if (_searchId >= 1999999999)
        {
            Array.Clear(_visitStamp);
            Array.Clear(_closedStamp);
            _searchId = 0;
        }
        int stamp = ++_searchId;
        int gx = goal % Width, gy = goal / Width;
        double Estimate(int x, int y)
        {
            int dx = Math.Abs(gx - x), dy = Math.Abs(gy - y);
            return (Math.Max(dx, dy) + 0.41421356 * Math.Min(dx, dy)) / speed;
        }
        _heapSize = 0;
        _visitStamp[start] = stamp;
        _gScore[start] = 0;
        _cameFrom[start] = -1;
        int best = start;
        double bestH = Estimate(start % Width, start / Width);
        HeapPush(start, (float)bestH);
        expanded = 0;
        while (_heapSize > 0)
        {
            int cur = HeapPop(out _);
            if (_closedStamp[cur] == stamp) continue;
            _closedStamp[cur] = stamp;
            expanded++;
            if (cur == goal) { best = cur; break; }
            if (expanded >= limit) break;
            int x = cur % Width, y = cur / Width;
            double h = Estimate(x, y);
            if (h < bestH || (Math.Abs(h - bestH) < 1e-5 * Math.Max(1, h) && cur < best))
            {
                best = cur;
                bestH = h;
            }
            for (int d = 0; d < 8; d++)
            {
                int nx = x + DirX[d], ny = y + DirY[d];
                if ((uint)nx >= Width || (uint)ny >= Height) continue;
                int next = ny * Width + nx;
                if (_closedStamp[next] == stamp || !CanEnter(next, mounted) ||
                    !LegalEdge(cur, next, mounted, forts, d >= 4)) continue;
                double step = d >= 4 ? Diagonal : 1;
                double rise = Math.Max(0, (double)EffHeight[next] - EffHeight[cur]);
                double cost = _gScore[cur] + (step * BaseCost[next] + UphillEdgeWeight * (rise / step));
                if (_visitStamp[next] == stamp && cost >= _gScore[next]) continue;
                if ((exact || (NearObstacle[cur] != 0 && NearObstacle[next] != 0)) &&
                    !edge.Call(cur, next).AsBool()) continue;
                _visitStamp[next] = stamp;
                _gScore[next] = (float)cost;
                _cameFrom[next] = cur;
                HeapPush(next, (float)(cost + Estimate(nx, ny)));
            }
        }
        int length = 0;
        for (int i = best; i >= 0; i = _cameFrom[i]) length++;
        var path = new int[length];
        for (int i = best; i >= 0; i = _cameFrom[i]) path[--length] = i;
        return path;
    }

    internal void BuildBand(int[] spine, int limit, bool forts, Callable edge, out int[] next, out float[] distance)
    {
        int total = Width * Height;
        next = new int[total];
        distance = new float[total];
        Array.Fill(next, -1);
        Array.Fill(distance, float.PositiveInfinity);
        if (_bfsQueue.Length < total) _bfsQueue = new int[total];
        int head = 0, tail = 0;
        double cost = 0;
        for (int k = spine.Length - 1; k >= 0; --k)
        {
            int a = spine[k], b = k + 1 < spine.Length ? spine[k + 1] : a;
            if (a != b)
            {
                double step = a % Width != b % Width && a / Width != b / Width ? Diagonal : 1;
                cost += step * BaseCost[b] + UphillEdgeWeight * (Math.Max(0, (double)EffHeight[b] - EffHeight[a]) / step);
            }
            next[a] = b;
            distance[a] = (float)cost;
            _bfsQueue[tail++] = a;
        }
        while (head < tail && head < limit)
        {
            int cur = _bfsQueue[head++];
            int x = cur % Width, y = cur / Width;
            for (int d = 0; d < 8; d++)
            {
                int nx = x + DirX[d], ny = y + DirY[d];
                if ((uint)nx >= Width || (uint)ny >= Height) continue;
                int prev = ny * Width + nx;
                if (Passable[prev] == 0 || !LegalEdge(prev, cur, false, forts, d >= 4)) continue;
                double step = d >= 4 ? Diagonal : 1;
                double rise = Math.Max(0, (double)EffHeight[cur] - EffHeight[prev]);
                double candidate = distance[cur] + step * BaseCost[cur] + UphillEdgeWeight * (rise / step);
                if (candidate + 0.05 >= distance[prev]) continue;
                if (NearObstacle[cur] != 0 && NearObstacle[prev] != 0 && !edge.Call(prev, cur).AsBool()) continue;
                if (next[prev] < 0) _bfsQueue[tail++] = prev;
                next[prev] = cur;
                distance[prev] = (float)candidate;
            }
        }
    }
}
