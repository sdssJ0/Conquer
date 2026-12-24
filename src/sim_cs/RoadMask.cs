using System.Collections.Generic;
using Godot;

namespace Conquerer.Sim;

/// <summary>
/// Signed lateral coverage in a single channel. A one-pixel gutter on each
/// side gives neighboring chunks identical bilinear samples at the seam.
/// </summary>
public static class RoadMask
{
    public const int Size = 130;
    public const float Scale = 2.0f;
    public const float Span = 64.0f;

    public static Image Bake(TerrainField field, Vector2I coord) => Upload(Raster(field, coord));

    public static byte[] Raster(TerrainField field, Vector2I coord)
    {
        var origin = new Vector2(coord.X * Span, coord.Y * Span);
        var rect = new Rect2(origin, Vector2.One * Span);
        var routes = new List<Vector2[]>();
        if (field.MacroPlanner != null)
        {
            var network = field.MacroPlanner.Roads;
            foreach (var r in network.RoadsForChunk(field.MacroPlanner, rect))
                routes.Add(r);
            foreach (var stop in network.SettlementsForChunk(field.MacroPlanner, rect))
            {
                var end = stop.Center.MoveToward(stop.Entry, stop.Radius * 0.78f);
                routes.Add(new[] { stop.Entry, end });
            }
        }
        else if (field.WorldGen != null)
        {
            var site = field.WorldGen.LandformAt(rect.GetCenter());
            if (site != null && site.KindIndex == 2) // switchback
                routes.Add(site.Route);
        }
        return RoadRaster.Rasterize(origin, routes, Size, Span, Scale);
    }

    public static Image Upload(byte[] pixels)
    {
        if (pixels == null || pixels.Length == 0)
            return null;
        return Image.CreateFromData(Size, Size, false, Image.Format.R8, pixels);
    }
}
