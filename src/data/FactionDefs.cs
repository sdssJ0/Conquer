using Godot;

namespace Conquerer.Data;

/// <summary>
/// Multi-faction definitions (ancient East Asian chaotic-era setting) and color palettes.
/// Supports up to 8 simultaneous factions (0..7) mapped directly into bitmasks and GPU color tables.
/// </summary>
public static class FactionDefs
{
    public const int MaxFactions = 8;

    public const int Player = 0;    // 义师（玩家青蓝军）
    public const int Imperial = 1;  // 大周官军（朱红）
    public const int Warlord = 2;   // 北境豪强（玄紫）
    public const int Bandit = 3;    // 黑风山贼（赭黄）
    public const int Militia = 4;   // 河谷乡勇（苍绿）
    public const int Villager = 5;  // 乡民流民（素麻灰）

    public readonly record struct FactionSpec(
        int Id,
        string NameCn,
        string ShortTagCn,
        string GeneralTitleCn,
        Color LightColor,
        Color DarkColor,
        Color MinimapColor,
        bool IsNonCombatant);

    public static readonly FactionSpec[] Specs =
    {
        new(Player,   "义师",     "己", "主将",     new Color("#2E72BD"), new Color("#1D4B82"), new Color("#3688E0"), false),
        new(Imperial, "大周官军", "周", "官军校尉", new Color("#D63B32"), new Color("#8C1F1A"), new Color("#E04038"), false),
        new(Warlord,  "北境豪强", "北", "豪强都尉", new Color("#8E42CC"), new Color("#552080"), new Color("#A04EE0"), false),
        new(Bandit,   "黑风山贼", "匪", "黑风头领", new Color("#E89020"), new Color("#99580A"), new Color("#F09B24"), false),
        new(Militia,  "河谷乡勇", "勇", "乡勇团练", new Color("#2EA45A"), new Color("#186334"), new Color("#34B865"), false),
        new(Villager, "乡民流民", "民", "村老",     new Color("#DED9CE"), new Color("#8F8A7E"), new Color("#E6E1D5"), true),
        new(6,        "南疆部族", "南", "部族首领", new Color("#24A3A6"), new Color("#126063"), new Color("#2ABAC0"), false),
        new(7,        "流亡残部", "残", "残军偏将", new Color("#9E6846"), new Color("#613B24"), new Color("#B07652"), false),
    };

    public static FactionSpec Get(int faction) =>
        (uint)faction < (uint)Specs.Length ? Specs[faction] : Specs[Imperial];

    public static string GetNameCn(int faction) => Get(faction).NameCn;
    public static string GetShortTagCn(int faction) => Get(faction).ShortTagCn;
    public static string GetGeneralTitleCn(int faction) => Get(faction).GeneralTitleCn;
    public static Color GetColor(int faction) => Get(faction).LightColor;
    public static Color GetDarkColor(int faction) => Get(faction).DarkColor;
    public static Color GetMinimapColor(int faction) => Get(faction).MinimapColor;
    public static bool IsNonCombatant(int faction) => Get(faction).IsNonCombatant;

    /// <summary>
    /// Builds the flat GPU palette for EntityBuffers: [faction*2 = Dark, faction*2+1 = Light] for 0..7,
    /// followed by [MaxFactions*2 = ShakenTint, MaxFactions*2+1 = RoutTint].
    /// </summary>
    public static Color[] BuildUnitColorPalette(Color shakenTint, Color routTint)
    {
        var arr = new Color[MaxFactions * 2 + 2];
        for (int f = 0; f < MaxFactions; f++)
        {
            arr[f * 2] = Specs[f].DarkColor;
            arr[f * 2 + 1] = Specs[f].LightColor;
        }
        arr[MaxFactions * 2] = shakenTint;
        arr[MaxFactions * 2 + 1] = routTint;
        return arr;
    }
}
