using Godot;

namespace Conquerer.Render;

/// <summary>
/// Centralized rendering constants: Warm Paper Wargame Palette, scale, Z-layers, and quad sizes.
/// Ported from src/render/render_constants.gd.
/// </summary>
public static class RenderConstants
{
    public const float PixelsPerMeter = 16.0f;

    public const int ZTerrain = 0;
    public const int ZGroundBlood = 1;
    public const int ZRiverBlood = 2;
    public const int ZMarchVfx = 3;
    public const int ZTreeShadow = 6;
    public const int ZStructure = 10;
    public const int ZFogOfWar = 15;
    public const int ZTacticalOverlay = 20;
    public const int ZEntityBatch = 30;
    public const int ZTreeCanopy = 34;
    public const int ZInteractionOverlay = 40;

    public static readonly Color ColorElev0M = new("#DCE2CD");
    public static readonly Color ColorElev6M = new("#E5E0C5");
    public static readonly Color ColorElev12M = new("#DFD1B4");
    public static readonly Color ColorElev18M = new("#D3BE9E");
    public static readonly Color ColorSunlitTint = new("#FFF8E6");
    public static readonly Color ColorShadowTint = new("#5D6F86");

    public const float TerrainExtentM = 200.0f;
    public static readonly Color ColorBg = new("#DCE2CD");

    public static readonly Color ColorContour = new("#9A886E");
    public static readonly Color ColorCliffHachure = new("#6E5D46");
    public static readonly Color ColorCliffTerracotta = new("#6E5D46");

    public static readonly Color ColorShoreSand = new("#D8D3BC");
    public static readonly Color ColorFordWater = new("#A6C2C4");
    public static readonly Color ColorRiverDeep = new("#6C8F9B");
    public static readonly Color ColorRiverDeepest = new("#587B88");
    public static readonly Color ColorRiverBank = new("#617B85");
    public static readonly Color ColorWaterRipple = new(new Color("#C4D9DC"), 0.58f);
    public static readonly Color ColorFordBorder = new(new Color("#EBF3F2"), 0.80f);
    public static readonly Color ColorFordChevron = new(new Color("#EBF3F2"), 0.90f);

    public static readonly Color ColorWoodlandFill = new(new Color("#6E825E"), 0.86f);
    public static readonly Color ColorWoodlandRim = new(new Color("#4B5C3F"), 0.92f);
    public static readonly Color ColorWoodlandShadow = new(0.14f, 0.18f, 0.12f, 0.18f);
    public static readonly Color ColorAncientRoad = new(new Color("#927450"), 0.125f);

    public static readonly Color ColorWallTop = new("#C7C2B8");
    public static readonly Color ColorWallInnerLine = new(new Color("#7A756C"), 0.65f);
    public static readonly Color ColorWallMasonry = new(new Color("#8F897E"), 0.50f);
    public static readonly Color ColorWallOutline = new("#464A50");
    public static readonly Color ColorWallShadow = new(0.0f, 0.0f, 0.0f, 0.16f);
    public static readonly Color ColorRoofTerracotta = new("#A67563");
    public static readonly Color ColorRoofTerracottaDark = new("#875B4B");
    public static readonly Color ColorRoofSlate = new("#7F868C");
    public static readonly Color ColorRoofSlateDark = new("#63696F");
    public static readonly Color ColorRoofRidge = new(new Color("#DFD6C7"), 0.75f);
    public static readonly Color ColorGateWood = new("#8A6046");
    public static readonly Color ColorGateIron = new("#464A50");
    public static readonly Color ColorRampStone = new("#BEB7AB");
    public static readonly Color ColorRampStep = new(new Color("#6E685F"), 0.72f);
    public static readonly Color ColorLadderWood = new("#A97C50");
    public static readonly Color ColorLadderRung = new("#6A4B2E");
    public static readonly Color ColorRubbleBreach = new("#9E9589");
    public static readonly Color ColorRubbleDark = new(new Color("#6B645B"), 0.80f);
    public static readonly Color ColorKeepRing = new(new Color("#867C6D"), 0.55f);

    public static readonly Color ColorBlue = new("#2A5C8A");
    public static readonly Color ColorBlueDark = new("#173654");
    public static readonly Color ColorRed = new("#B8423D");
    public static readonly Color ColorRedDark = new("#68221F");

    public static readonly Color ColorArrowBlue = new(new Color("#3D6E96"), 0.96f);
    public static readonly Color ColorArrowRed = new(new Color("#C4554E"), 0.96f);

    public static readonly Color ColorGhostDot = new(new Color("#3D6E96"), 0.45f);
    public static readonly Color ColorOrderLine = new(new Color("#D4962A"), 0.80f);
    public static readonly Color ColorWaypointDot = new(new Color("#D4962A"), 0.95f);
    public static readonly Color ColorPreviewDot = new(new Color("#D4962A"), 0.85f);
    public static readonly Color ColorPreviewArrow = new(new Color("#D4962A"), 0.96f);
    public static readonly Color ColorDetachDot = new(new Color("#3D6E96"), 0.88f);
    public static readonly Color ColorDetachArrow = new(new Color("#2A5C8A"), 0.96f);

    public static readonly Color ColorImpassableDot = new(new Color("#C44545"), 0.85f);
    public static readonly Color ColorImpassableArrow = new(new Color("#C44545"), 0.96f);

    public static readonly Color ColorBoxFill = new(new Color("#D4962A"), 0.14f);
    public static readonly Color ColorBoxBorder = new(new Color("#D4962A"), 0.88f);
    public static readonly Color ColorSoldierBoxFill = new(new Color("#3D6E96"), 0.16f);
    public static readonly Color ColorSoldierBoxBorder = new(new Color("#3D6E96"), 0.90f);

    public static readonly Color ColorHpBg = new(0.14f, 0.14f, 0.16f, 0.78f);
    public static readonly Color ColorHpHigh = new(new Color("#4B8F56"), 0.95f);
    public static readonly Color ColorHpMid = new(new Color("#D4962A"), 0.95f);
    public static readonly Color ColorHpLow = new(new Color("#C44545"), 0.95f);
    public const float HpBarWidthPx = 12.0f;
    public const float HpBarBgHeightPx = 2.6f;
    public const float HpBarFgHeightPx = 2.0f;
    public const float HpBarOffsetYPx = -11.5f;

    public static readonly Color ColorMoraleShakenTint = new("#C8C0B2");
    public static readonly Color ColorMoraleRoutTint = new("#EDEAE2");
    public static readonly Color ColorChargeStreak = new(new Color("#F7E6B5"), 0.86f);

    public static readonly Vector2 QuadSizeInfantry = new(20.0f, 20.0f);
    public static readonly Vector2 QuadSizeArcher = new(22.0f, 22.0f);
    public static readonly Vector2 QuadSizeCavalry = new(27.6f, 27.6f);
    public static readonly Vector2 QuadSizeDefaultUnit = new(20.0f, 20.0f);
    public static readonly Vector2 QuadSizeArrow = new(18.0f, 18.0f);
    public static readonly Vector2 QuadSizeHpBar = new(1.0f, 1.0f);
}
