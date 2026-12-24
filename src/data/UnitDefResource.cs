using Godot;

namespace Conquerer.Data;

/// <summary>
/// Inspector-editable unit stat, kinematics, charge, and bracing definition (.tres).
/// Pure data Resource — zero Node, Input, or rendering APIs.
/// </summary>
[GlobalClass]
public partial class UnitDefResource : Resource
{
    [Export] public StringName type { get; set; } = new StringName();
    [Export] public string display_name_cn { get; set; } = string.Empty;

    [ExportGroup("Vitals & Kinematics")]
    [Export] public float max_hp { get; set; }
    [Export] public float radius { get; set; }
    [Export] public float mass { get; set; }
    [Export] public float speed { get; set; }
    [Export] public float turn_rate { get; set; }
    [Export] public float accel { get; set; }
    [Export] public float slot_spacing { get; set; }

    [ExportGroup("Vision")]
    [Export] public float vision_range { get; set; }
    [Export] public float eye_height { get; set; }

    [ExportGroup("Melee Combat")]
    [Export] public float melee_damage { get; set; }
    [Export] public float damage_vs_mounted { get; set; } = 1f;
    [Export] public bool uses_spear { get; set; }
    [Export] public float melee_range { get; set; }
    [Export] public float attack_interval { get; set; }

    [ExportGroup("Ranged Combat")]
    [Export] public bool ranged { get; set; }
    [Export] public float ranged_min { get; set; }
    [Export] public float ranged_max { get; set; }
    [Export] public float ranged_damage { get; set; }
    [Export] public float ranged_interval { get; set; }
    [Export] public float projectile_speed { get; set; }
    [Export] public float base_dispersion { get; set; }

    [ExportGroup("Cavalry & Anti-Cavalry")]
    [Export] public bool is_mounted { get; set; }
    [Export] public bool can_climb_walls { get; set; }
    [Export] public bool can_brace { get; set; }
    [Export] public bool has_shield { get; set; }
    [Export] public float brace_reflect_ratio { get; set; }
    [Export] public float charge_speed_ratio { get; set; }
    [Export] public float charge_build_dist { get; set; }
    [Export] public float charge_damage_base { get; set; }
    [Export] public float charge_knockback { get; set; }
    [Export] public float charge_morale_shock { get; set; }
    [Export] public float charge_cd { get; set; }
}
