using System.Collections.Generic;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Shared ink-brush UI atlas texture &amp; StyleBox factory.
/// Ported from src/ui/hud_ink_skin.gd.
/// </summary>
public static class HudInkSkin
{
    public static readonly Color Ivory = new("#f4ecd8");

    private static Texture2D _icons;
    private static Texture2D _brush;
    private static Shader _inkShader;
    private static readonly Dictionary<StringName, AtlasTexture> Textures = new();

    private static Texture2D IconsTex => _icons ??= ResourceLoader.Load<Texture2D>("res://assets/ui/ui_icons_3x5.png");
    private static Texture2D BrushTex => _brush ??= ResourceLoader.Load<Texture2D>("res://assets/ui/ui_sheet_brush.png");
    private static Shader InkShader => _inkShader ??= ResourceLoader.Load<Shader>("res://assets/shaders/ui_ink_icon.gdshader");

    public static AtlasTexture Atlas(StringName key)
    {
        if (!Textures.TryGetValue(key, out var tex))
        {
            bool isIcon = UiAtlasManifest.Icons.TryGetValue(key, out var iconRect);
            tex = new AtlasTexture
            {
                Atlas = isIcon ? IconsTex : BrushTex,
                Region = isIcon ? iconRect : UiAtlasManifest.Brush[key],
                FilterClip = true,
            };
            Textures[key] = tex;
        }
        return tex;
    }

    public static StyleBoxTexture Panel(StringName key, float horizontal = 12.0f, float vertical = 8.0f)
    {
        var style = new StyleBoxTexture
        {
            Texture = Atlas(key),
            AxisStretchHorizontal = StyleBoxTexture.AxisStretchMode.Stretch,
            TextureMarginLeft = 24.0f,
            TextureMarginRight = 24.0f,
            TextureMarginTop = 5.0f,
            TextureMarginBottom = 5.0f,
            ContentMarginLeft = horizontal,
            ContentMarginRight = horizontal,
            ContentMarginTop = vertical,
            ContentMarginBottom = vertical,
        };
        return style;
    }

    public static TextureRect Image(StringName key) => new()
    {
        Texture = Atlas(key),
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
        MouseFilter = Control.MouseFilterEnum.Ignore,
    };

    public static ShaderMaterial InkIcon(TextureRect rect)
    {
        var ink = new ShaderMaterial { Shader = InkShader };
        rect.Material = ink;
        return ink;
    }
}
