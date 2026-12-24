using Godot;
using System;
using System.Collections.Generic;

namespace Conquerer.Render;

public partial class FormationShadows : RefCounted
{
    private readonly List<List<Vector2>> _groups = new();
    private int[] _braced = Array.Empty<int>();
    private readonly List<(Vector2[] Edge, bool Selected)> _edges = new();
    private readonly List<Rect2> _frames = new();

    // Negative spacing excludes a formation. Zero denotes selection.
    public bool Prepare(Sim.SimKernel kernel, float[] spacing, float px, bool fog)
    {
        bool redraw = _edges.Count != 0;
        _edges.Clear();
        _frames.Clear();
        while (_groups.Count < spacing.Length) _groups.Add(new());
        if (_braced.Length < spacing.Length) Array.Resize(ref _braced, spacing.Length);
        Array.Clear(_braced);
        foreach (var group in _groups) group.Clear();
        for (int id = 0; id < kernel.SoldierSlots; ++id)
        {
            var u = kernel.ReadUnitView(id);
            if (!u.Alive || (uint)u.Squad >= (uint)spacing.Length || spacing[u.Squad] < 0) continue;
            if (fog && u.Faction != 0 && !kernel.VisualAt(id).Clear) continue;
            _groups[u.Squad].Add(u.Position * px);
            if (u.Brace >= 0.60f) _braced[u.Squad]++;
        }
        for (int i = 0; i < spacing.Length; ++i)
        {
            var points = _groups[i];
            bool selected = spacing[i] == 0;
            if (points.Count == 0 || (!selected && (points.Count < 3 ||
                (spacing[i] > 1.25f && 2 * _braced[i] < points.Count)))) continue;
            var bounds = new Rect2(points[0], Vector2.Zero);
            foreach (var p in points) bounds = bounds.Expand(p);
            // Compute the hull in local coordinates to retain precision on distant maps.
            Vector2 origin = bounds.GetCenter();
            var local = new Vector2[points.Count];
            for (int j = 0; j < local.Length; j++) local[j] = points[j] - origin;
            Vector2[] hull = local.Length >= 3 ? Geometry2D.ConvexHull(local) : Array.Empty<Vector2>();
            if (hull.Length >= 4) Array.Resize(ref hull, hull.Length - 1);
            else
            {
                bounds = bounds.Grow(px * 0.55f);
                hull = Box(bounds);
                for (int j = 0; j < hull.Length; j++) hull[j] -= origin;
            }
            if (selected) _frames.Add(bounds.Grow(px * 1.15f));
            Vector2 center = default;
            foreach (var p in hull) center += p;
            center /= hull.Length;
            for (int k = 0; k < 3; ++k)
            {
                float pad = (1.35f - k * 0.30f) * px;
                var edge = new Vector2[hull.Length];
                for (int j = 0; j < edge.Length; j++)
                    edge[j] = origin + hull[j] + (hull[j] - center).Normalized() * pad;
                // Almost collinear ranks can collapse after the translation.
                if (Geometry2D.TriangulatePolygon(edge).Length == 0)
                    edge = Box(bounds.Grow(pad));
                _edges.Add((edge, selected));
            }
        }
        return redraw || _edges.Count != 0;
    }

    private static Vector2[] Box(Rect2 rect) => new Vector2[] {
        rect.Position, new(rect.End.X, rect.Position.Y), rect.End, new(rect.Position.X, rect.End.Y)
    };

    public void DrawShadows(Node2D canvas, float px)
    {
        foreach (var (edge, selected) in _edges)
            canvas.DrawColoredPolygon(edge, new Color(0.24f, 0.18f, 0.12f, selected ? 0.055f : 0.044f));
        foreach (var bounds in _frames) DrawCorners(canvas, bounds, px);
    }

    public void DrawCorners(Node2D canvas, Rect2 bounds, float px)
    {
        for (int x = -1; x <= 1; x += 2)
        for (int y = -1; y <= 1; y += 2)
        {
            var corner = bounds.GetCenter() + bounds.Size * new Vector2(x, y) * 0.5f;
            canvas.DrawPolyline(new Vector2[] { corner - new Vector2(x, 0) * px * 0.52f,
                corner, corner - new Vector2(0, y) * px * 0.52f },
                new Color(0.26f, 0.20f, 0.14f, 0.58f), 1.35f, true);
        }
    }
}
