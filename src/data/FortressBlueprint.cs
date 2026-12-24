using Godot;

namespace Conquerer.Data;

/// <summary>
/// Inspector-editable modular polygon fortress blueprint (.tres).
/// Supports arbitrary closed polygons (rectangles, hexagons, octagons, citadels)
/// assembled automatically from the modular textures in res://assets/textures/fortress/.
/// Pure data Resource — zero Node, Input, or rendering APIs.
/// </summary>
[GlobalClass]
public partial class FortressBlueprint : Resource
{
    [Export] public StringName blueprint_id { get; set; } = new("rect_outpost");
    [Export] public string display_name_cn { get; set; } = "方城要塞";
    [Export] public StringName archetype { get; set; } = new("plains_fortress");
    [Export] public int tier { get; set; } = 1;

    [ExportGroup("Polygon Perimeter (Local Meters, Clockwise)")]
    [Export]
    public Vector2[] vertices { get; set; } =
    {
        new(-21.0f, -17.0f),
        new(21.0f, -17.0f),
        new(21.0f, 17.0f),
        new(-21.0f, 17.0f),
    };

    [Export] public int gate_edge_index { get; set; } = 3;
    [Export] public int[] ramp_edge_indices { get; set; } = { 0, 2 };

    [ExportGroup("Dimensions & Durability")]
    [Export] public float wall_half_thickness { get; set; } = 2.0f;
    [Export] public float wall_height { get; set; } = 5.5f;
    [Export] public float tower_height { get; set; } = 6.2f;
    [Export] public float gate_width { get; set; } = 6.0f;
    [Export] public float gate_hp { get; set; } = 600.0f;
    [Export] public bool use_octagonal_towers { get; set; } = false;
    [Export] public Vector2 keep_offset { get; set; } = Vector2.Zero;
    [Export] public float keep_radius { get; set; } = 7.0f;
}
