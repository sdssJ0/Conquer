using Godot;
using System;

namespace Conquerer.Sim;

// Stateless so each background survey can rasterize its own tile safely.
public static class RoadRaster
{
    public static byte[] Rasterize(Vector2 origin, System.Collections.Generic.List<Vector2[]> routes, int size, float span, float scale)
    {
        byte[] pixels = null;
        var bounds = new Rect2(origin, Vector2.One * span).Grow(4);
        foreach (var points in routes)
        {
            for (int i = 1; i < points.Length; i++)
            {
                Vector2 a = points[i - 1], b = points[i];
                if (!bounds.Intersects(new Rect2(a, Vector2.Zero).Expand(b), true)) continue;
                pixels ??= new byte[size * size];
                a = (a - origin) * scale + Vector2.One * 0.5f;
                b = (b - origin) * scale + Vector2.One * 0.5f;
                var lo = (a.Min(b) - Vector2.One * 6).Floor().Max(Vector2.Zero);
                var hi = (a.Max(b) + Vector2.One * 6).Ceil().Min(Vector2.One * size);
                Vector2 ab = b - a;
                double inv = 1 / Math.Max(ab.LengthSquared(), 0.00001);
                for (int y = (int)lo.Y; y < hi.Y; ++y)
                for (int x = (int)lo.X; x < hi.X; ++x)
                {
                    Vector2 ap = new Vector2(x, y) - a;
                    float d = (ap - ab * (float)Math.Clamp(ap.Dot(ab) * inv, 0, 1)).Length();
                    int index = y * size + x;
                    byte value = (byte)Math.Round(255 * Math.Max(0, 1 - d / 6.0), MidpointRounding.AwayFromZero);
                    pixels[index] = Math.Max(pixels[index], value);
                }
            }
        }
        return pixels ?? Array.Empty<byte>();
    }
}
