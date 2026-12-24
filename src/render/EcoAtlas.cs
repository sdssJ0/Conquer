using System.Collections.Generic;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Shared ecological prop atlas (4 rocks, 3 bird frames, smoke).
/// Ported from src/render/eco_atlas.gd and assets/env/eco_props_regions.gd.
/// </summary>
public static class EcoAtlas
{
    public const string Path = "res://assets/env/eco_props_sheet.png";
    public const string ShaderPath = "res://assets/shaders/eco_atlas.gdshader";
    public const int FirstRowY = 510;

    public static readonly Rect2I[] Bounds =
    {
        new(201, 652, 287, 231),
        new(889, 673, 262, 191),
        new(1549, 659, 298, 218),
        new(2225, 670, 276, 197),
        new(178, 1104, 389, 264),
        new(857, 1139, 326, 248),
        new(1532, 1114, 335, 281),
        new(2244, 1074, 310, 328),
    };

    private static Shader _shader;
    public static Shader Shader => _shader ??= ResourceLoader.Load<Shader>(ShaderPath);

    public static Texture2D Texture { get; private set; }
    public static List<AtlasTexture> Frames { get; } = new();
    public static Vector4[] Regions { get; private set; } = System.Array.Empty<Vector4>();

    public static void Prepare()
    {
        if (Texture != null) return;
        Image source = ResourceLoader.Exists(Path)
            ? ResourceLoader.Load<Texture2D>(Path)?.GetImage()
            : Image.LoadFromFile(Path);
        if (source == null || source.IsEmpty()) return;
        if (source.IsCompressed()) source.Decompress();

        var sheet = source.GetRegion(new Rect2I(0, FirstRowY, source.GetWidth(), source.GetHeight() - FirstRowY));
        sheet.GenerateMipmaps();
        Texture = ImageTexture.CreateFromImage(sheet);
        var sheetSize = Texture.GetSize();
        var reg = new Vector4[Bounds.Length];
        Frames.Clear();
        for (int i = 0; i < Bounds.Length; i++)
        {
            var srcBox = Bounds[i];
            var box = new Rect2I(srcBox.Position - new Vector2I(0, FirstRowY), srcBox.Size);
            var frame = new AtlasTexture
            {
                Atlas = Texture,
                Region = new Rect2(box.Position, box.Size),
                FilterClip = true,
            };
            Frames.Add(frame);
            reg[i] = new Vector4(
                box.Position.X / sheetSize.X,
                box.Position.Y / sheetSize.Y,
                box.Size.X / sheetSize.X,
                box.Size.Y / sheetSize.Y);
        }
        Regions = reg;
    }

    public static void ApplyTo(MultiMeshInstance2D pool, int mode)
    {
        Prepare();
        if (Texture == null) return;
        pool.Texture = Texture;
        pool.TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmaps;
        if (pool.Material is ShaderMaterial mat)
        {
            mat.SetShaderParameter("regions", Regions);
            mat.SetShaderParameter("atlas_size", Texture.GetSize());
            mat.SetShaderParameter("effect", mode);
        }
    }
}
