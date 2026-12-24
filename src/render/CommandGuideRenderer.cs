using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Dashed ink command path and target marker renderer.
/// Ported from src/render/command_guide_renderer.gd.
/// </summary>
public static class CommandGuideRenderer
{
    public static readonly Color Ink = new("#3b2e22");
    public static readonly Color ForceMarchInk = new("#b5732a");
    public static readonly Color SprintInk = new("#d94f26");
    public static readonly Color AttackInk = new("#b83b2e");
    public static readonly Color SlotInk = new(new Color("#4a6580"), 0.45f);
    private const float Pxm = RenderConstants.PixelsPerMeter;

    public static void DrawPath(Node2D canvas, IReadOnlyList<Vector2> points, Color color,
        float zoom, Rect2 viewportPx, float motion = 0.0f)
    {
        if (points == null || points.Count < 2) return;
        float dash = 7.0f / zoom;
        float period = 12.0f / zoom;
        float offset = Mathf.PosMod(-motion / zoom, period);
        var segments = new List<Vector2>(points.Count * 8);

        for (int i = 1; i < points.Count; i++)
        {
            var from = points[i - 1] * Pxm;
            var delta = points[i] * Pxm - from;
            float length = delta.Length();
            if (length <= 0.001f) continue;
            var fit = ClipSegment(from, delta, viewportPx);
            float begin = fit.X * length;
            float end = fit.Y * length;
            float along = begin - Mathf.PosMod(begin + offset, period);
            var direction = delta / length;
            while (along < end)
            {
                float startDash = MathF.Max(begin, along);
                float endDash = MathF.Min(end, along + dash);
                if (endDash > startDash)
                {
                    segments.Add(from + direction * startDash);
                    segments.Add(from + direction * endDash);
                }
                along += period;
            }
            offset = Mathf.PosMod(offset + length, period);
        }
        if (segments.Count >= 2)
            canvas.DrawMultiline(segments.ToArray(), color, 1.8f / zoom, true);
    }

    public static void DrawTarget(Node2D canvas, Vector2 pos, Color color, float zoom,
        float pulse, bool attack, float facing, bool showFacing)
    {
        var p = pos * Pxm;
        float radius = 0.55f * Pxm * pulse;
        float width = 1.8f / zoom;
        if (attack)
        {
            var half = Vector2.One * radius * 0.60f;
            canvas.DrawLine(p - half, p + half, color, width, true);
            half.Y = -half.Y;
            canvas.DrawLine(p - half, p + half, color, width, true);
        }
        else
        {
            canvas.DrawArc(p, radius, 0.0f, Mathf.Tau, 24, color, width, true);
        }
        if (showFacing || attack)
        {
            var direction = Vector2.FromAngle(facing);
            var tip = p + direction * (radius + 10.0f / zoom);
            DrawChevron(canvas, tip, direction, color, 6.0f / zoom, width);
        }
    }

    public static void DrawChevron(Node2D canvas, Vector2 tip, Vector2 direction,
        Color color, float size, float width)
    {
        canvas.DrawPolyline(new[]
        {
            tip - direction.Rotated(0.55f) * size,
            tip,
            tip - direction.Rotated(-0.55f) * size,
        }, color, width, true);
    }

    public static Rect2 VisibleRect(Node2D canvas, Vector2 center, float zoom)
    {
        var half = canvas.GetViewportRect().Size * (0.5f / zoom) + Vector2.One * 60.0f;
        return new Rect2(center * Pxm - half, half * 2.0f);
    }

    private static Vector2 ClipSegment(Vector2 from, Vector2 delta, Rect2 bounds)
    {
        float low = 0.0f;
        float high = 1.0f;
        for (int axis = 0; axis < 2; axis++)
        {
            float d = axis == 0 ? delta.X : delta.Y;
            float f = axis == 0 ? from.X : from.Y;
            float bMin = axis == 0 ? bounds.Position.X : bounds.Position.Y;
            float bMax = axis == 0 ? bounds.End.X : bounds.End.Y;
            if (MathF.Abs(d) <= 0.0001f)
            {
                if (f < bMin || f > bMax) return new Vector2(1.0f, 0.0f);
                continue;
            }
            float a = (bMin - f) / d;
            float b = (bMax - f) / d;
            low = MathF.Max(low, MathF.Min(a, b));
            high = MathF.Min(high, MathF.Max(a, b));
        }
        return new Vector2(low, high);
    }
}
