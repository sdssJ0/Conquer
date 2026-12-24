using System.Collections.Generic;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Modular fortress sprite sheet slicer (towers, gatehouse, stairs, roofs).
/// Ported from src/render/fortress_kit.gd.
/// </summary>
public static class FortressKit
{
    public const string Path = "res://assets/fortress/fortress_modular_kit.png";
    public static readonly string[] Names =
    {
        "tower_std", "tower_heavy", "gatehouse", "wall_stairs",
        "roof_barracks", "roof_cottage", "roof_hall", "roof_storehouse",
    };

    private static readonly Dictionary<string, AtlasTexture> Modules = new();

    public static AtlasTexture GetModule(int index)
    {
        if (Modules.Count == 0) LoadModules();
        if ((uint)index >= (uint)Names.Length) return null;
        return Modules.TryGetValue(Names[index], out var tex) ? tex : null;
    }

    private static void LoadModules()
    {
        Texture2D imported = ResourceLoader.Exists(Path) ? ResourceLoader.Load<Texture2D>(Path) : null;
        Image image = imported != null ? imported.GetImage() : Image.LoadFromFile(Path);
        if (image == null || image.IsEmpty()) return;
        if (!image.HasMipmaps())
        {
            image.GenerateMipmaps();
            imported = ImageTexture.CreateFromImage(image);
        }
        var tile = new Vector2I(image.GetWidth() >> 2, image.GetHeight() >> 1);
        for (int i = 0; i < Names.Length; i++)
        {
            var origin = new Vector2I(i % 4, i >> 2) * tile;
            var slot = new Rect2I(origin, tile);
            var lo = slot.End;
            var hi = origin;
            for (int y = origin.Y; y < slot.End.Y; y++)
            {
                for (int x = origin.X; x < slot.End.X; x++)
                {
                    if (image.GetPixel(x, y).A > 15.0f / 255.0f)
                    {
                        lo = new Vector2I(System.Math.Min(lo.X, x), System.Math.Min(lo.Y, y));
                        hi = new Vector2I(System.Math.Max(hi.X, x + 1), System.Math.Max(hi.Y, y + 1));
                    }
                }
            }
            if (lo.X < hi.X && lo.Y < hi.Y)
            {
                var region = new Rect2I(lo, hi - lo).Grow(4).Intersection(slot);
                var module = new AtlasTexture
                {
                    Atlas = imported,
                    Region = new Rect2(region.Position, region.Size),
                    FilterClip = true,
                };
                Modules[Names[i]] = module;
            }
        }
    }
}
