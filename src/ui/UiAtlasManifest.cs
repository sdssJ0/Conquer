using System.Collections.Generic;
using Godot;

namespace Conquerer.Ui;

/// <summary>
/// Alpha-derived atlas regions, with 4 px transparent padding.
/// Ported from src/ui/ui_atlas_manifest.gd.
/// </summary>
public static class UiAtlasManifest
{
    public static readonly Dictionary<StringName, Rect2> Icons = new()
    {
        [new StringName("tight_formation")] = new Rect2(137, 121, 270, 269),
        [new StringName("loose_formation")] = new Rect2(653, 106, 326, 299),
        [new StringName("split_squad")] = new Rect2(1194, 136, 332, 239),
        [new StringName("merge_squad")] = new Rect2(1740, 127, 327, 257),
        [new StringName("shield_wall")] = new Rect2(2262, 182, 371, 147),
        [new StringName("siege_ladder")] = new Rect2(188, 595, 168, 341),
        [new StringName("unit_heavy")] = new Rect2(639, 618, 354, 294),
        [new StringName("army_flag")] = new Rect2(1250, 615, 220, 300),
        [new StringName("treasury_coin")] = new Rect2(1753, 614, 302, 302),
        [new StringName("pause")] = new Rect2(2341, 641, 213, 248),
        [new StringName("menu")] = new Rect2(133, 1169, 278, 212),
        [new StringName("focus_camera")] = new Rect2(653, 1112, 326, 327),
        [new StringName("vision_scout")] = new Rect2(1184, 1177, 352, 197),
        [new StringName("map_toggle")] = new Rect2(1742, 1131, 324, 288),
        [new StringName("elevation")] = new Rect2(2275, 1130, 346, 291),
    };

    public static readonly Dictionary<StringName, Rect2> Brush = new()
    {
        [new StringName("bar_bottom_long")] = new Rect2(80, 68, 2594, 400),
        [new StringName("bar_top_med")] = new Rect2(133, 510, 1223, 293),
        [new StringName("strip_tooltip")] = new Rect2(1427, 557, 1167, 172),
        [new StringName("dab_squad")] = new Rect2(126, 868, 684, 356),
        [new StringName("dab_btn")] = new Rect2(898, 868, 387, 350),
        [new StringName("ring_active_red")] = new Rect2(1503, 772, 432, 492),
        [new StringName("ring_hover_gold")] = new Rect2(2106, 790, 428, 440),
        [new StringName("bar_frame")] = new Rect2(144, 1290, 1131, 170),
        [new StringName("bar_fill_blue")] = new Rect2(1462, 1297, 511, 156),
        [new StringName("bar_fill_red")] = new Rect2(2067, 1297, 510, 156),
    };
}
