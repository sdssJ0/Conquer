using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

public partial class SimKernel
{
    private readonly Dictionary<Vector2I, int> _buckets = new();
    private int[] _nextSquad = Array.Empty<int>();
    private readonly List<int> _candidates = new();

    // Reuse the squad index scratch space between proximity and rally passes.
    // The first unassigned target owns nearby squads. Do not merge chains.
    private readonly List<int> _rallyGroups = new();
    private bool[] _assigned = Array.Empty<bool>();
    public int[] GroupRallies(Vector4[] points, int[] factions)
    {
        int n = points.Length;
        if (n != factions.Length) throw new ArgumentException("Rally row mismatch");
        if (_nextSquad.Length < n) Array.Resize(ref _nextSquad, n * 2);
        if (_assigned.Length < n) _assigned = new bool[n * 2];
        Array.Clear(_assigned, 0, n);
        _buckets.Clear();
        _rallyGroups.Clear();
        static Vector2I Cell(Vector4 p) => new(Mathf.FloorToInt(p.X / 5f), Mathf.FloorToInt(p.Y / 5f));
        for (int i = n - 1; i >= 0; --i)
        {
            var key = Cell(points[i]);
            _nextSquad[i] = _buckets.GetValueOrDefault(key, -1);
            _buckets[key] = i;
        }
        for (int i = 0; i < n; i++)
        {
            if (_assigned[i]) continue;
            _candidates.Clear();
            var cell = Cell(points[i]);
            var target = new Vector2(points[i].X, points[i].Y);
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            for (int j = _buckets.GetValueOrDefault(cell + new Vector2I(x,y), -1); j >= 0; j = _nextSquad[j])
            {
                if (_assigned[j] || factions[i] != factions[j]) continue;
                if (target.DistanceSquaredTo(new(points[j].X, points[j].Y)) > 25) continue;
                _assigned[j] = true;
                _candidates.Add(j);
            }
            if (_candidates.Count > 1)
            {
                float Distance(int j) => target.DistanceSquaredTo(new(points[j].Z, points[j].W));
                _candidates.Sort((a,b) => {
                    int d = Distance(a).CompareTo(Distance(b));
                    return d == 0 ? a.CompareTo(b) : d;
                });
            }
            _rallyGroups.Add(_candidates.Count);
            _rallyGroups.AddRange(_candidates);
        }
        return _rallyGroups.ToArray();
    }

    // Input rows hold position, team and flags (eligible, asleep, moving).
    // Output bits are asleep, wake/reset, melee, ranged. Keep original pair
    // order so a sleeping ally can wake another within the same tick.
    public byte[] SquadProximity(Vector4[] rows, double meleeSq, double rangedSq)
    {
        int n = rows.Length;
        var result = new byte[n];
        const int eligible = 1, asleep = 2, moving = 4;
        double side = Math.Max(20, Math.Sqrt(rangedSq)) + 0.001;
        Vector2I Bucket(Vector4 row) => new((int)Math.Floor(row.X / side), (int)Math.Floor(row.Y / side));
        bool indexed = n >= 64;
        _buckets.Clear();
        if (_nextSquad.Length < n) Array.Resize(ref _nextSquad, n * 2);
        for (int i = n - 1; i >= 0; i--)
        {
            int flags = (int)rows[i].W;
            if ((flags & asleep) != 0) result[i] = 1;
            if (!indexed || (flags & eligible) == 0) continue;
            var key = Bucket(rows[i]);
            _nextSquad[i] = _buckets.GetValueOrDefault(key, -1);
            _buckets[key] = i;
        }
        for (int i = 0; i < n; ++i)
        {
            Vector4 a = rows[i];
            if (((int)a.W & eligible) == 0) continue;
            if (indexed)
            {
                _candidates.Clear();
                var center = Bucket(a);
                for (int y = -1; y <= 1; y++)
                for (int x = -1; x <= 1; x++)
                    for (int j = _buckets.GetValueOrDefault(center + new Vector2I(x, y), -1);
                         j >= 0; j = _nextSquad[j])
                        if (j > i) _candidates.Add(j);
                _candidates.Sort();
            }
            int count = indexed ? _candidates.Count : n - i - 1;
            for (int k = 0; k < count; ++k)
            {
                int j = indexed ? _candidates[k] : i + k + 1;
                Vector4 b = rows[j];
                if (((int)b.W & eligible) == 0) continue;
                float dx = a.X - b.X, dy = a.Y - b.Y;
                float d = dx * dx + dy * dy;
                byte fa = (byte)((int)a.Z & 7);
                byte fb = (byte)((int)b.Z & 7);
                bool aHostileB = _spatialHash.IsHostile(fa, fb);
                bool bHostileA = _spatialHash.IsHostile(fb, fa);
                if (aHostileB || bHostileA)
                {
                    if (d > rangedSq) continue;
                    int flags = d <= meleeSq ? 12 : 8;
                    result[i] = (byte)((result[i] & ~1) | flags);
                    result[j] = (byte)((result[j] & ~1) | flags);
                }
                else if (fa == fb && d <= 400)
                {
                    if ((result[i] & 1) != 0 && (result[j] & 1) == 0 && ((int)b.W & moving) != 0)
                        result[i] = 2;
                    else if ((result[j] & 1) != 0 && (result[i] & 1) == 0 && ((int)a.W & moving) != 0)
                        result[j] = 2;
                }
            }
        }
        return result;
    }
}
