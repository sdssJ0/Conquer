using System;
using System.Collections.Generic;
using Godot;

namespace Conquerer.Render;

/// <summary>
/// Dual-source sprite texture registry with automatic external asset override
/// (res://assets/sprites/&lt;key&gt;.svg / .png) and startup one-time CPU SDF pre-baking fallback.
/// Ported from src/render/sprite_registry.gd.
/// </summary>
public sealed class SpriteRegistry
{
    public const int TexSize = 128;
    public const float HalfSize = 64.0f;
    public const float AaWidth = 1.5f;
    public const string ExternalDir = "res://assets/sprites/";

    public static readonly StringName KeyInfantry = new("infantry");
    public static readonly StringName KeyArcher = new("archer");
    public static readonly StringName KeyCavalry = new("cavalry");
    public static readonly StringName KeySpearman = new("spearman");
    public static readonly StringName KeyArrow = new("arrow");
    public static readonly StringName KeyHpBar = new("hp_bar");

    private readonly Dictionary<StringName, Texture2D> _cache = new();
    private readonly Dictionary<StringName, Func<Texture2D>> _proceduralBakers = new();

    public SpriteRegistry()
    {
        _proceduralBakers[KeyInfantry] = () => BakeUnit(Infantry);
        _proceduralBakers[KeySpearman] = () => BakeUnit(Spearman);
        _proceduralBakers[KeyArcher] = () => BakeUnit(Archer);
        _proceduralBakers[KeyCavalry] = () => BakeUnit(Cavalry);
        _proceduralBakers[KeyArrow] = BakeArrow;
        _proceduralBakers[KeyHpBar] = BakeHpBar;
    }

    public void RegisterProceduralBaker(StringName key, Func<Texture2D> baker)
    {
        _proceduralBakers[key] = baker;
        _cache.Remove(key);
    }

    public bool HasCached(StringName key) => _cache.ContainsKey(key);
    public void ClearCache() => _cache.Clear();

    public Texture2D GetTexture(StringName key)
    {
        if (_cache.TryGetValue(key, out var cached) && cached != null) return cached;
        var ext = TryLoadExternal(key);
        if (ext != null) { _cache[key] = ext; return ext; }
        var baked = _proceduralBakers.TryGetValue(key, out var baker) ? baker() : BakeGenericUnit();
        _cache[key] = baked;
        return baked;
    }

    private static Texture2D TryLoadExternal(StringName key)
    {
        string keyStr = key.ToString();
        string svgPath = ExternalDir + keyStr + ".svg";
        if (ResourceLoader.Exists(svgPath) && ResourceLoader.Load(svgPath) is Texture2D t1) return t1;
        string pngPath = ExternalDir + keyStr + ".png";
        if (ResourceLoader.Exists(pngPath) && ResourceLoader.Load(pngPath) is Texture2D t2) return t2;
        return null;
    }

    // Clean high-contrast geometric counter silhouettes (original readable style):
    // Pure white fill multiplied 100% by faction color + crisp dark ink outline + subtle shadow.
    private static float Cover(float d) => 1f - Mathf.SmoothStep(-1.4f, 1.4f, d);
    private static byte Channel(float weight) => (byte)Math.Clamp((int)MathF.Round(255 * weight), 0, 255);

    private static Texture2D BakeUnit(Func<Vector2, (float distance, Vector3 pigment)> paint)
    {
        var bytes = new byte[TexSize * TexSize * 4];
        var shadows = new float[TexSize * TexSize];
        for (int y = 0; y < TexSize; y++)
        for (int x = 0; x < TexSize; x++)
        {
            var p = new Vector2(x + 0.5f - HalfSize, y + 0.5f - HalfSize);
            var (d, rgb) = paint(p);
            float coverage = Cover(d);
            int texel = y * TexSize + x;
            float shadow = x >= 3 && y >= 4 ? shadows[texel - 4 * TexSize - 3] : 0;
            shadows[texel] = 0.28f * (1f - Mathf.SmoothStep(-2, 6, d));
            float alpha = coverage + (1 - coverage) * shadow;
            if (alpha < 0.002f) continue;
            var outRgb = new Vector3(0.08f, 0.07f, 0.06f).Lerp(rgb, coverage / alpha);
            int i = texel * 4;
            bytes[i] = Channel(outRgb.X);
            bytes[i + 1] = Channel(outRgb.Y);
            bytes[i + 2] = Channel(outRgb.Z);
            bytes[i + 3] = Channel(alpha);
        }
        return BytesToTexture(bytes);
    }

    private static Vector3 FlatCounterColor(float d, float borderPx)
    {
        var outline = new Vector3(0.14f, 0.13f, 0.12f);
        var fill = new Vector3(0.99f, 0.99f, 0.99f);
        return outline.Lerp(fill, Cover(d + borderPx));
    }

    // Infantry: Clean solid CIRCLE with crisp dark ink outline + subtle front rim highlight
    private static (float, Vector3) Infantry(Vector2 p)
    {
        float d = p.Length() - 45.0f;
        var col = FlatCounterColor(d, 7.5f);
        float frontDot = (p - new Vector2(26.0f, 0.0f)).Length() - 6.0f;
        col = col.Lerp(new Vector3(0.18f, 0.17f, 0.16f), Cover(frontDot) * 0.42f);
        return (d, col);
    }

    // Spearman: Clean DIAMOND/ROUNDED-SQUARE with crisp ink outline (plus animated spear in shader)
    private static (float, Vector3) Spearman(Vector2 p)
    {
        var q = new Vector2(MathF.Abs(p.X), MathF.Abs(p.Y)) - new Vector2(28.0f, 28.0f);
        float d = new Vector2(MathF.Max(q.X, 0.0f), MathF.Max(q.Y, 0.0f)).Length()
            + MathF.Min(MathF.Max(q.X, q.Y), 0.0f) - 10.0f;
        return (d, FlatCounterColor(d, 7.0f));
    }

    // Archer: Clean sharp FORWARD TRIANGLE / ARROWHEAD — instantly distinct from Infantry circle!
    private static (float, Vector3) Archer(Vector2 p)
    {
        float d = SdTriangle(p, new Vector2(54.0f, 0.0f), new Vector2(-44.0f, -43.0f), new Vector2(-44.0f, 43.0f)) - 3.0f;
        return (d, FlatCounterColor(d, 7.5f));
    }

    // Cavalry: Clean elongated CAPSULE/LOZENGE with crisp ink outline + subtle forward chevron
    private static (float, Vector3) Cavalry(Vector2 p)
    {
        float d = SdSegment(p, new Vector2(-28.0f, 0.0f), new Vector2(28.0f, 0.0f)) - 26.0f;
        var col = FlatCounterColor(d, 7.2f);
        var q = new Vector2(p.X, MathF.Abs(p.Y));
        float chev = SdSegment(q, new Vector2(6.0f, 15.0f), new Vector2(24.0f, 0.0f)) - 3.6f;
        col = col.Lerp(new Vector3(0.16f, 0.15f, 0.14f), Cover(chev) * 0.48f);
        return (d, col);
    }

    private static Texture2D BakeArrow()
    {
        var bytes = new byte[TexSize * TexSize * 4];
        Vector2 shaftA = new(-46.0f, 0.0f), shaftB = new(40.0f, 0.0f);
        Vector2 headTip = new(60.0f, 0.0f), headTop = new(31.0f, -13.5f), headBot = new(31.0f, 13.5f);
        Vector2 fletchA1 = new(-31.0f, 0.0f), fletchB1 = new(-55.0f, -14.0f), fletchB2 = new(-55.0f, 14.0f);

        for (int y = 0; y < TexSize; y++)
        {
            float py = y + 0.5f - HalfSize;
            if (MathF.Abs(py) > 22.0f) continue;
            int rowBase = y * TexSize * 4;
            for (int x = 0; x < TexSize; x++)
            {
                float px = x + 0.5f - HalfSize;
                if (px < -61.0f || px > 62.0f) continue;
                var p = new Vector2(px, py);

                float dShaft = SdSegment(p, shaftA, shaftB) - 3.6f;
                float dHead = SdTriangle(p, headTip, headBot, headTop);
                float dFletch = MathF.Min(SdSegment(p, fletchA1, fletchB1) - 3.4f, SdSegment(p, fletchA1, fletchB2) - 3.4f);
                float dShape = MathF.Min(MathF.Min(dShaft, dHead), dFletch);

                float alpha = 1.0f - Mathf.SmoothStep(-AaWidth, AaWidth, dShape);
                if (alpha <= 0.002f) continue;

                float headT = 1.0f - Mathf.SmoothStep(-AaWidth, AaWidth, dHead);
                float fletchT = 1.0f - Mathf.SmoothStep(-AaWidth, AaWidth, dFletch);
                float innerT = 1.0f - Mathf.SmoothStep(-AaWidth, AaWidth, dShape + 1.8f);
                float baseLum = Mathf.Lerp(0.22f, 0.88f, innerT);
                baseLum = Mathf.Lerp(baseLum, 0.24f, headT * 0.78f);
                baseLum = Mathf.Lerp(baseLum, 1.0f, fletchT * 0.85f);

                int idx = rowBase + x * 4;
                byte c = (byte)Math.Clamp((int)MathF.Round(baseLum * 255.0f), 0, 255);
                bytes[idx] = c; bytes[idx + 1] = c; bytes[idx + 2] = c;
                bytes[idx + 3] = (byte)Math.Clamp((int)MathF.Round(alpha * 255.0f), 0, 255);
            }
        }
        return BytesToTexture(bytes);
    }

    private static Texture2D BakeHpBar()
    {
        var bytes = new byte[TexSize * TexSize * 4];
        Array.Fill(bytes, (byte)255);
        return BytesToTexture(bytes);
    }

    private static Texture2D BakeGenericUnit()
    {
        var bytes = new byte[TexSize * TexSize * 4];
        for (int y = 0; y < TexSize; y++)
        {
            float py = y + 0.5f - HalfSize;
            float py2 = py * py;
            if (py2 > 52.0f * 52.0f) continue;
            int rowBase = y * TexSize * 4;
            for (int x = 0; x < TexSize; x++)
            {
                float px = x + 0.5f - HalfSize;
                float r2 = px * px + py2;
                if (r2 > 52.0f * 52.0f) continue;
                float r = MathF.Sqrt(r2);
                float alpha = 1.0f - Mathf.SmoothStep(-AaWidth, AaWidth, r - 46.0f);
                if (alpha <= 0.002f) continue;
                float fillT = 1.0f - Mathf.SmoothStep(-AaWidth, AaWidth, r - 41.0f);
                float lum = Mathf.Lerp(0.14f, 0.96f, fillT);
                int idx = rowBase + x * 4;
                byte c = (byte)Math.Clamp((int)MathF.Round(lum * 255.0f), 0, 255);
                bytes[idx] = c; bytes[idx + 1] = c; bytes[idx + 2] = c;
                bytes[idx + 3] = (byte)Math.Clamp((int)MathF.Round(alpha * 255.0f), 0, 255);
            }
        }
        return BytesToTexture(bytes);
    }

    private static ImageTexture BytesToTexture(byte[] bytes)
    {
        var img = Image.CreateFromData(TexSize, TexSize, false, Image.Format.Rgba8, bytes);
        img.GenerateMipmaps();
        return ImageTexture.CreateFromImage(img);
    }

    private static float SdSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var pa = p - a;
        var ba = b - a;
        float denom = MathF.Max(ba.Dot(ba), 0.00001f);
        float h = Math.Clamp(pa.Dot(ba) / denom, 0.0f, 1.0f);
        return (pa - ba * h).Length();
    }

    private static float SdConvexQuad(Vector2 p, Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        float dist = MathF.Min(MathF.Min(SdSegment(p, a, b), SdSegment(p, b, c)), MathF.Min(SdSegment(p, c, d), SdSegment(p, d, a)));
        float s0 = (b - a).Cross(p - a), s1 = (c - b).Cross(p - b), s2 = (d - c).Cross(p - c), s3 = (a - d).Cross(p - d);
        bool inside = (s0 >= 0.0f && s1 >= 0.0f && s2 >= 0.0f && s3 >= 0.0f) || (s0 <= 0.0f && s1 <= 0.0f && s2 <= 0.0f && s3 <= 0.0f);
        return inside ? -dist : dist;
    }

    private static float SdTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        float dist = MathF.Min(MathF.Min(SdSegment(p, a, b), SdSegment(p, b, c)), SdSegment(p, c, a));
        float s0 = (b - a).Cross(p - a), s1 = (c - b).Cross(p - b), s2 = (a - c).Cross(p - c);
        bool inside = (s0 >= 0.0f && s1 >= 0.0f && s2 >= 0.0f) || (s0 <= 0.0f && s1 <= 0.0f && s2 <= 0.0f);
        return inside ? -dist : dist;
    }
}
