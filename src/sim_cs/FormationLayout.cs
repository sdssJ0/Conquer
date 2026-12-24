using Godot;
using System;

namespace Conquerer.Sim;

// Local X advances toward the front. The last rank of each group is
// independently centered, including partially filled mixed formations.
public sealed class FormationLayout
{
    public int Columns(int count) => count <= 1 ? 1 : Math.Min(count, (int)Math.Ceiling(Math.Sqrt(count * 2.0)));

    private readonly record struct Member(int Id, Vector2 Local);
    private static readonly System.Collections.Generic.IComparer<Member> Depth =
        System.Collections.Generic.Comparer<Member>.Create((a, b) =>
            Mathf.IsEqualApprox(a.Local.X, b.Local.X) ? a.Id.CompareTo(b.Id) : b.Local.X.CompareTo(a.Local.X));
    private static readonly System.Collections.Generic.IComparer<Member> Across =
        System.Collections.Generic.Comparer<Member>.Create((a, b) =>
            Mathf.IsEqualApprox(a.Local.Y, b.Local.Y) ? a.Id.CompareTo(b.Id) : a.Local.Y.CompareTo(b.Local.Y));

    public int[] Order(int[] ids, Vector2[] positions, int columns, Vector2 anchor, float facing)
    {
        int count = ids.Length;
        columns = Math.Max(1, columns);
        var members = new Member[count];
        for (int i = 0; i < count; ++i)
            members[i] = new(ids[i], (positions[i] - anchor).Rotated(-facing));
        Array.Sort(members, Depth);
        for (int i = 0; i < count; i += columns)
            Array.Sort(members, i, Math.Min(columns, count - i), Across);
        for (int i = 0; i < count; ++i) ids[i] = members[i].Id;
        return ids;
    }

    public Vector2[] Slots(int front, int rear, int columns, double across, double depth)
    {
        columns = Math.Max(1, columns);
        int Rows(int n) => n == 0 ? 0 : 1 + (n - 1) / columns;
        int frontRows = Rows(front), rows = frontRows + Rows(rear);
        var result = new Vector2[front + rear];
        void Fill(int offset, int count, int first)
        {
            for (int i = 0; i < count; i++)
            {
                int row = i / columns;
                int size = Math.Min(columns, count - row * columns);
                result[offset + i] = new(
                    (float)(((rows - 1) * 0.5 - (first + row)) * depth),
                    (float)((i % columns - (size - 1) * 0.5) * across));
            }
        }
        Fill(0, front, 0);
        Fill(front, rear, frontRows);
        return result;
    }
}
