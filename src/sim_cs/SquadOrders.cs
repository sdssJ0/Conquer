using System.Collections.Generic;
using Godot;
using OrderInfo = Godot.Collections.Dictionary;

namespace Conquerer.Sim;

// One FIFO per squad. Movement through intermediate windows retains the
// remaining legs. A replacement command cancels them explicitly.
public sealed class SquadOrders
{
    internal readonly record struct Leg(Vector2 Point, double Facing, bool Forced, bool Rally, int Enemy,
        Vector2 Offset = default, bool Patrol = false, bool ForceFormation = false, bool Sprint = false)
    {
        internal OrderInfo Describe() => Enemy >= 0
            ? new OrderInfo { ["enemy"] = Enemy, ["target"] = Point, ["offset"] = Offset }
            : Patrol
                ? new OrderInfo { ["patrol"] = true, ["target"] = Point }
                : new OrderInfo { ["target"] = Point, ["facing"] = Facing, ["force_march"] = Forced,
                    ["sprint"] = Sprint, ["rally"] = Rally, ["force_formation"] = ForceFormation };
    }

    private readonly Queue<Leg> _pending = new();
    public bool HasPending => _pending.Count > 0;
    public long Revision { get; private set; }

    // Allocated only on first rest, then reused by this squad's regeneration pass.
    internal (int Id, float Hp)[] RestBaseline = System.Array.Empty<(int, float)>();
    internal int RestAlive;

    internal void ReserveRestSlots(int count)
    {
        if (RestBaseline.Length < count) System.Array.Resize(ref RestBaseline, count);
    }

    public void Cancel()
    {
        if (!HasPending) return;
        _pending.Clear();
        Revision++;
    }

    public bool QueueMove(Vector2 point, double facing, bool forced, bool rally,
        bool attacking, bool forceMarch, bool longGoal, bool beyondWindow) =>
        QueueMove(point, facing, forced, rally, attacking || forceMarch || longGoal || beyondWindow, false);

    internal bool QueueMove(Vector2 point, double facing, bool forced, bool rally, bool busy, bool forceFormation, bool sprint = false)
    {
        if (!busy && !HasPending) return false;
        _pending.Enqueue(new(point, facing, forced, rally, -1, ForceFormation: forceFormation, Sprint: sprint));
        Revision++;
        return true;
    }

    public bool QueueAttack(int enemy, Vector2 point, bool busy, Vector2 offset)
    {
        if (!busy && !HasPending) return false;
        _pending.Enqueue(new(point, 0, false, false, enemy, offset));
        Revision++;
        return true;
    }

    public bool QueuePatrol(Vector2 point, bool busy)
    {
        if (!busy && !HasPending) return false;
        _pending.Enqueue(new(point, 0, false, false, -1, default, true));
        Revision++;
        return true;
    }

    internal Leg Dequeue()
    {
        var leg = _pending.Dequeue();
        Revision++;
        return leg;
    }

    public OrderInfo Pop() => Dequeue().Describe();

    // Read-only from the caller's perspective. No dictionary is shared
    // with the live queue, including during UI redraws.
    public Godot.Collections.Array<OrderInfo> Snapshot()
    {
        var result = new Godot.Collections.Array<OrderInfo>();
        foreach (var leg in _pending) result.Add(leg.Describe());
        return result;
    }

    public Vector2[] Targets()
    {
        Vector2[] points = new Vector2[_pending.Count];
        int i = 0;
        foreach (var leg in _pending) points[i++] = leg.Point;
        return points;
    }

    // The active envelope is shared by player orders and AI. Preserve the
    // existing stand-off ratios for the original 36 m archer.
    public Vector2 RangeBand { get; private set; }
    public void SetRangeBand(float minimum, float maximum, float heightDifference)
    {
        float effective = maximum + Mathf.Clamp(heightDifference * CombatKernelCs.RangedHeightRangeK,
            CombatKernelCs.RangedHeightRangeMin, CombatKernelCs.RangedHeightRangeMax);
        RangeBand = new(minimum, Mathf.Max(minimum, effective));
    }

    private float BandPoint(float fraction) =>
        Mathf.Clamp(RangeBand.Y * fraction, Mathf.Lerp(RangeBand.X, RangeBand.Y, 0.2f),
            Mathf.Lerp(RangeBand.X, RangeBand.Y, 0.95f));

    public float AiStandoff(float distance)
    {
        if (distance < BandPoint(11f / 36)) return BandPoint(0.5f);
        if (distance > BandPoint(28f / 36)) return BandPoint(23f / 36);
        return 0;
    }

    public int Pursuit(Vector2 target, Vector2 center, Vector2 previous, bool ranged, bool hasPath)
    {
        Vector2 delta = target - center;
        Facing = delta.Angle();
        float distance = delta.Length();
        if (distance <= (ranged ? BandPoint(0.75f) : 1.6f) &&
            (!ranged || distance >= RangeBand.X)) return 1;
        Vector2 destination = ranged ? target - Vector2.FromAngle(Facing) * BandPoint(22f / 36) : target;
        if (hasPath && target.DistanceSquaredTo(previous) < 4 &&
            (!ranged || destination.DistanceSquaredTo(Destination) < 4)) return 0;
        Destination = destination;
        return 2;
    }
    public float Facing { get; private set; }
    public Vector2 Destination { get; private set; }
}
