using Godot;

namespace Conquerer.Render;

/// <summary>
/// Roadside hamlet/waystation landmark drawn next to road junctions.
/// Ported from src/render/roadside.gd.
/// </summary>
public partial class Roadside : Node2D
{
    private const float Px = RenderConstants.PixelsPerMeter;
    public bool Village;

    public override void _Draw()
    {
        float radius = Village ? 9.5f : 5.8f;
        for (int layer = 0; layer < 3; layer++)
            DrawCircle(Vector2.Zero, (radius - layer * 0.9f) * Px, new Color(0.85f, 0.72f, 0.47f, 0.14f));
        DrawLine(Vector2.Left * radius * Px, Vector2.Zero, new Color(0.99f, 0.88f, 0.60f, 0.67f), 1.45f * Px, true);

        if (Village)
        {
            DrawRoof(4, new Vector2(4.8f, -1.0f), new Vector2(6.8f, 4.3f), 1.48f);
            DrawRoof(5, new Vector2(-3.9f, -4.4f), new Vector2(4.6f, 4.6f), -0.16f);
            DrawRoof(7, new Vector2(0.2f, 5.1f), new Vector2(5.6f, 3.9f), 0.12f);
            DrawRoof(5, new Vector2(-5.7f, 2.9f), new Vector2(3.6f, 3.6f), -0.12f);
            DrawSetTransform(Vector2.Zero);
            DrawCircle(Vector2.Zero, 1.08f * Px, new Color("#825e41"));
            DrawCircle(Vector2.Zero, 0.84f * Px, new Color("#e9cb96"));
            DrawCircle(Vector2.Zero, 0.55f * Px, new Color("#557575"));
        }
        else
        {
            DrawRoof(6, new Vector2(1.25f, 0.0f), new Vector2(6.5f, 6.0f), 0.0f);
            DrawSetTransform(Vector2.Zero);
            var post = new Vector2(-3.9f, -1.6f) * Px;
            DrawLine(post, post + Vector2.Down * 2.1f * Px, new Color("#603e2c"), 0.33f * Px, true);
            DrawColoredPolygon(new[] { post, post + new Vector2(2.1f, 0.6f) * Px, post + Vector2.Down * 1.3f * Px }, new Color("#bd4e33"));
        }
    }

    private void DrawRoof(int index, Vector2 pos, Vector2 size, float yaw)
    {
        var texture = FortressKit.GetModule(index);
        if (texture == null) return;
        DrawSetTransform(pos * Px, yaw);
        var rect = new Rect2(-size * 0.5f * Px, size * Px);
        var shade = rect;
        shade.Position += new Vector2(0.55f, 0.78f).Rotated(-GlobalRotation - yaw) * Px;
        DrawTextureRect(texture, shade, false, new Color(0.3f, 0.19f, 0.10f, 0.25f));
        DrawTextureRect(texture, rect, false);
    }
}
