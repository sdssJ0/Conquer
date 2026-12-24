using Godot;

namespace Conquerer.Sim;

[GlobalClass]
public partial class MountainSettings : Resource
{
    [Export(PropertyHint.Range, "60.0,220.0")] public float ridge_cell_size_m { get; set; } = 115.0f;
    [Export(PropertyHint.Range, "25.0,110.0")] public float sub_ridge_cell_size_m { get; set; } = 54.0f;
    [Export(PropertyHint.Range, "2.5,14.0,0.1")] public float ridge_warp_amp_m { get; set; } = 7.0f;
    [Export(PropertyHint.Range, "0.6,2.5,0.01")] public float ridge_sharpness { get; set; } = 1.55f;
    [Export(PropertyHint.Range, "0.0,0.4,0.01")] public float sub_ridge_weight { get; set; } = 0.20f;
    [Export(PropertyHint.Range, "10.0,55.0")] public float mountain_height_amp { get; set; } = 29.0f;
}
