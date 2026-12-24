shader_type canvas_item;

#include "res://assets/shaders/cloud_shadow.gdshaderinc"
#include "res://assets/shaders/paper_noise.gdshaderinc"

// Watercolor shaded relief and optical hydrology.
//   data_tex_a : R = height (m), G = river_sdf (m, [-14..+14]), BA = metric height gradient
//   data_tex_b : R = cast shadow, G = straight spine, B = convex curvature, A = spur mask
//   river_hydrology_tex : RG = channel depth and half-width (m), BA = flow direction
//   river_profile_tex : R = signed_u, G = thalweg_bias, B = forest density, A = courtyard distance

const float PAPER_PERIOD_M = 512.0;
const vec2 TO_LIGHT = normalize(vec2(-0.65, -0.75));
const float VALLEY_TINT_END_M = 4.6;
const float UPLAND_TINT_START_M = 6.3;

uniform sampler2D data_tex_a : filter_linear, repeat_disable;
uniform sampler2D road_field : filter_linear, repeat_disable;
uniform bool road_enabled = false;
uniform float road_opacity = 1.0;
uniform vec3 road_yellow : source_color = vec3(1.0, 0.904, 0.592);
uniform sampler2D data_tex_b : filter_linear, repeat_disable;
uniform sampler2D river_hydrology_tex : filter_linear, repeat_disable;
uniform sampler2D parchment_wash_tex : filter_linear_mipmap, repeat_enable;
uniform sampler2D river_profile_tex : filter_linear, repeat_disable;
uniform vec2 chunk_origin_m = vec2(0.0, 0.0);
uniform vec2 chunk_origin_mod_m = vec2(0.0, 0.0);
uniform float chunk_size_m = 64.0;
uniform float cell_size_m = 2.0;

group_uniforms Relief.Palette;
uniform vec3 col_plain_wet      : source_color = vec3(0.737, 0.788, 0.600);
uniform vec3 col_plain_meadow   : source_color = vec3(0.851, 0.851, 0.663);
uniform vec3 col_plain_warm     : source_color = vec3(0.922, 0.831, 0.600);
// --- 4 层水彩开关（调试时可逐层从 0 推到 1 独立验收） ---
uniform float wash1_strength    : hint_range(0.0, 1.2) = 1.0;  // Layer 2: 暖沙第一遍洗色
uniform float wash2_strength    : hint_range(0.0, 1.2) = 1.0;  // Layer 3a: 尘赭中调罩染
uniform float wash3_strength    : hint_range(0.0, 1.2) = 1.0;  // Layer 3b: 冷熟褐阴影罩染
uniform float ink_strength      : hint_range(0.0, 1.0) = 0.78; // Layer 4: 焦茶结构墨线（调试初期可先置 0.0 纯看水彩）
uniform float shadow_depth : hint_range(0.0, 1.0) = 0.78;
uniform float crest_light : hint_range(0.0, 1.0) = 0.85;

// --- 水彩底纸与 3 遍透明罩染乘法色（经蓝通道补偿，避免连乘发橘变铜） ---
uniform vec3 col_paper     : source_color = vec3(0.937, 0.898, 0.808); // #EFE5CE 暖米宣纸底（亮面留白即高光）
uniform vec3 glaze_sand    = vec3(0.93, 0.87, 0.77);                   // 叠加后 -> #DEC79E 哑光浅砂岩
uniform vec3 glaze_mid     = vec3(0.86, 0.81, 0.80);                   // 叠加后 -> #BFA17E 低饱和尘赭
uniform vec3 glaze_shadow  = vec3(0.73, 0.73, 0.82);                   // 叠加后 -> #8B7668 通透冷熟褐（蓝偏高去铜味）
uniform vec3 col_ink       : source_color = vec3(0.306, 0.224, 0.169); // #4E392B 焦茶细墨线

// --- 水彩水渍沉淀边、纸纹颗粒与光照口径 ---
uniform float pooling_strength  : hint_range(0.0, 0.35) = 0.14; // 洗色干湿边界极细颜料沉淀边
uniform float paper_granulation : hint_range(0.0, 0.14) = 0.055;// 纸纹颗粒（颜料越厚处越明显）
uniform float cast_retain_ratio : hint_range(0.25, 0.65) = 0.45;// 长投影内保留的折面自身起伏比例
uniform float ink_threshold     : hint_range(0.35, 0.85) = 0.44;// 墨线收细阈值（越高越细锐）

// --- 纸纹贴图区间重映射（修复浅灰纸纹均值 ~0.85 导致水晕失效的 Bug） ---
uniform float wash_tex_min : hint_range(0.0, 0.85) = 0.70;
uniform float wash_breakup : hint_range(0.0, 1.0) = 0.68;
uniform float foothill_diffusion : hint_range(0.0, 1.0) = 0.96;
uniform float foothill_bleed : hint_range(0.0, 1.0) = 0.72;
uniform float wash_tex_max : hint_range(0.15, 1.0) = 0.96;
uniform float mtn_relief_z_scale    : hint_range(0.4, 2.0) = 0.60;
global uniform vec3 battle_light_dir;
uniform bool ink_water_enabled = true;
uniform float river_direct_sun : hint_range(0.0, 1.0) = 1.0;
uniform float cliff_threshold = 0.85; // TerrainField.CLIFF_GRADIENT

group_uniforms Relief.Paper;
uniform float paper_grain_amp : hint_range(0.0, 0.12) = 0.055;
uniform float forest_floor_wash_strength : hint_range(0.0, 0.25) = 0.12;
uniform vec3 forest_floor_tint : source_color = vec3(0.76, 0.78, 0.62);
uniform vec3 forest_floor_warm_tint : source_color = vec3(0.84, 0.74, 0.60);
uniform float forest_max_slope = 0.190476;
uniform vec2 forest_density_band = vec2(0.595, 0.690);

group_uniforms Relief.Tactical;
uniform float contour_step : hint_range(1.0, 4.0) = 2.0;
uniform int debug_view : hint_range(0, 7) = 0;

group_uniforms Environment.SeasonAndTime;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform vec3 water_season_tint = vec3(1.0, 1.0, 1.0);
global uniform vec3 battle_atmo_tint;
global uniform vec3 battle_atmo_shadow_tint;
global uniform float battle_night_factor;
global uniform float battle_3d_lighting_active;

// --- 4. River bed, optical depth and surface flow ---
group_uniforms Water;
uniform vec3 water_bed_silt : source_color        = vec3(0.716, 0.758, 0.622);
uniform vec3 water_bed_gravel : source_color      = vec3(0.392, 0.455, 0.398);
uniform vec3 water_scatter_shoal : source_color   = vec3(0.345, 0.625, 0.635);
uniform vec3 water_scatter_deep : source_color    = vec3(0.185, 0.372, 0.474);
uniform vec3 water_absorption = vec3(2.20, 1.15, 0.66); // Inverse metres, red attenuates first.
uniform vec3 water_trough_tint : source_color     = vec3(0.169, 0.341, 0.447); // Blue troughs just beneath the flow crests
uniform vec3 water_crest_color : source_color     = vec3(0.953, 0.984, 0.973); // #F3FBF8 crisp ivory-aqua flow crests
uniform vec3 water_riffle_color : source_color    = vec3(0.965, 0.988, 0.980); // #F6FCFA shallow ford whitewater riffle arcs
uniform vec3 water_shore_ink_color : source_color = vec3(0.227, 0.329, 0.388); // #3A5463 crisp watercolor bank ink
uniform vec3 water_sand_rim_color : source_color  = vec3(0.918, 0.863, 0.659); // #EADCA8 bright warm-cream sand rim
uniform vec3 water_sand_outer_color : source_color= vec3(0.659, 0.616, 0.447); // #A89D72 subtle warm-earth outer rim halo
uniform vec3 water_wet_sand : source_color        = vec3(0.460, 0.423, 0.318);
uniform vec3 caustic_tint : source_color          = vec3(0.929, 0.976, 0.961); // #EDF9F5 luminous emerald-white caustic glow

uniform float water_visual_depth_pow : hint_range(1.1, 2.5) = 1.55;
uniform float water_thalweg_asym : hint_range(0.0, 0.60) = 0.42;
uniform float water_bank_shadow_strength : hint_range(0.0, 0.60) = 0.32;
uniform float water_bank_highlight_strength : hint_range(0.0, 0.50) = 0.32;// Sunlit SE inner bank luminous rim
uniform float water_flow_speed : hint_range(0.04, 0.60) = 0.22;            // Crisp visible advection rhythm (~3.5 m/s)
uniform float water_flow_drift : hint_range(4.0, 32.0) = 16.0;             // Advection travel span per phase cycle (m)
uniform float flow_streak_scale : hint_range(0.06, 0.30) = 0.13;           // Primary broad directional flow streaks
uniform float flow_streak_strength : hint_range(0.0, 0.65) = 0.62;         // Crisp paired bright/dark directional wave strength
uniform float caustic_strength : hint_range(0.0, 0.50) = 0.27;
uniform float water_caustic_scale : hint_range(0.08, 0.50) = 0.22;         // ~4.5 m per caustic cell
uniform float ford_riffle_strength : hint_range(0.0, 0.60) = 0.49;         // Shallow ford whitewater riffle arcs

group_uniforms;


// 4-Tap Hardware-Accelerated Cubic B-Spline Filter across the shared halo samples.
// Uses textureLod(..., 0.0) so discontinuous floor(tc) jumps never disturb hardware derivative units.
vec4 sample_bspline_4tap(sampler2D tex, vec2 uv, vec2 tex_size) {
	vec2 inv_size = 1.0 / tex_size;
	vec2 tc = uv * tex_size - 0.5;
	vec2 i = floor(tc);
	vec2 f = tc - i;
	vec2 omf = 1.0 - f;
	vec2 f2 = f * f;
	vec2 f3 = f2 * f;

	vec2 w0 = (1.0 / 6.0) * omf * omf * omf;
	vec2 w1 = (1.0 / 6.0) * (3.0 * f3 - 6.0 * f2 + 4.0);
	vec2 w2 = (1.0 / 6.0) * (-3.0 * f3 + 3.0 * f2 + 3.0 * f + 1.0);
	vec2 w3 = (1.0 / 6.0) * f3;

	vec2 s0 = w0 + w1;
	vec2 s1 = w2 + w3;

	vec2 t0 = (i - 0.5 + w1 / s0) * inv_size;
	vec2 t1 = (i + 1.5 + w3 / s1) * inv_size;

	vec4 c00 = textureLod(tex, vec2(t0.x, t0.y), 0.0);
	vec4 c10 = textureLod(tex, vec2(t1.x, t0.y), 0.0);
	vec4 c01 = textureLod(tex, vec2(t0.x, t1.y), 0.0);
	vec4 c11 = textureLod(tex, vec2(t1.x, t1.y), 0.0);

	return (c00 * s0.x + c10 * s1.x) * s0.y + (c01 * s0.x + c11 * s1.x) * s1.y;
}


vec2 hash22(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.xx + p3.yz) * p3.zy);
}


// The river's existing sand gate and the forest's warm tint retain their original elevation ramps.
float bank_height(float h, vec2 paper_m) {
	float jitter = (paper_noise(paper_m, 72.0, vec2(0.0)) - 0.5) * 0.65
		+ (paper_noise(paper_m, 159.0, vec2(13.7, 7.1)) - 0.5) * 0.35;
	float level_size = max(contour_step, 0.001);
	float h_cut = h + jitter * 0.12;
	float v = h_cut / level_size;
	float fw_v = max(length(vec2(dFdx(v), dFdy(v))), 1e-4);
	float edge_aa = clamp(fw_v * 0.75, 0.01, 0.45);
	float tier = floor(v) + smoothstep(1.0 - edge_aa, 1.0, fract(v));
	float detail_lod = 1.0 - smoothstep(0.28, 0.62, fw_v) * 0.65;
	return mix(h_cut, tier * level_size, 0.92 * mix(0.55, 1.0, detail_lod));
}


float forest_warmth(float h) {
	// Red minus green of the established forest ground ramp.
	float warmth = mix(-0.035, -0.024, smoothstep(2.0, VALLEY_TINT_END_M, h));
	warmth = mix(warmth, 0.047, smoothstep(VALLEY_TINT_END_M, UPLAND_TINT_START_M, h));
	warmth = mix(warmth, 0.137, smoothstep(6.6, 10.6, h));
	warmth = mix(warmth, 0.223, smoothstep(10.6, 17.0, h));
	return clamp((warmth - 0.015) / 0.145, 0.0, 1.0);
}


// Remap the off-white scan around its measured paper tone. Each repeat
// divides the 512 m coordinate tile exactly, including at negative origins.
vec3 wash_layers(vec2 wp) {
	float broad = textureLod(parchment_wash_tex, wp * (2.0 / PAPER_PERIOD_M), 4.0).r;
	float mid = textureLod(parchment_wash_tex, (wp + vec2(83.0,-57.0)) * (5.0 / PAPER_PERIOD_M), 4.0).r;
	float fine = texture(parchment_wash_tex, wp * (9.0 / PAPER_PERIOD_M)).r;
	return clamp(0.5 + (vec3(broad, mid, fine) - 0.88) * vec3(5.5, 5.5, 8.0), vec3(0.0), vec3(1.0));
}


vec3 meadow(vec3 wash, float river_dist) {
	float patch_t = dot(wash.xy, vec2(0.72, 0.28));
	float rim = smoothstep(0.36, 0.49, patch_t) * (1.0 - smoothstep(0.49, 0.62, patch_t));
	vec3 color = mix(col_plain_wet, col_plain_meadow, smoothstep(0.36, 0.62, patch_t));
	color = mix(color, col_plain_wet, (1.0 - smoothstep(0.0, 22.0, river_dist)) * 0.55);
	return color * (1.0 - rim * 0.045);
}


// Keep the rock wash independent of meadow tint and continuous at the 512 m paper wrap.
vec3 mountain_wash(vec2 local_m) {
	vec3 periods = vec3(200.0, 95.0, 52.0);
	vec2 a = mod(chunk_origin_m, periods.x) + local_m;
	vec2 b = mod(chunk_origin_m, periods.y) + local_m + vec2(79.0, -53.0);
	vec2 p = mod(chunk_origin_m, periods.z) + local_m;
	vec3 raw = vec3(texture(parchment_wash_tex, a / periods.x).r,
		texture(parchment_wash_tex, b / periods.y).r,
		texture(parchment_wash_tex, p / periods.z).r);
	// The measured 0.8845 paper mean sits 0.0545 above the default window midpoint.
	return clamp((raw - wash_tex_min - 0.0545) / max(wash_tex_max - wash_tex_min, 0.05), 0.0, 1.0);
}

// A wide spine mask can span both slopes. Locate the turn between them
// by projecting the gradient onto the direction of steepest change.
float fold_coverage(vec2 grad, float pixel_m, vec2 uv, vec2 tex_size, float spine_hint) {
	// Take symmetric differences inside the shared halo. Screen derivatives
	// jump every two pixels and leave barbs at the ends of narrow strokes.
	vec2 step_uv = 1.0 / tex_size;
	vec2 dx = textureLod(data_tex_a, uv + vec2(step_uv.x, 0.0), 0.0).ba
		- textureLod(data_tex_a, uv - vec2(step_uv.x, 0.0), 0.0).ba;
	vec2 dy = textureLod(data_tex_a, uv + vec2(0.0, step_uv.y), 0.0).ba
		- textureLod(data_tex_a, uv - vec2(0.0, step_uv.y), 0.0).ba;
	// Principal direction of the gradient change, independent of screen rotation.
	vec2 xx = vec2(dx.x, dy.x);
	vec2 yy = vec2(dx.y, dy.y);
	float a = dot(xx, xx);
	float b = dot(xx, yy);
	float c = dot(yy, yy);
	float gap = length(vec2(a - c, 2.0 * b));
	float major = 0.5 * (a + c + gap);
	vec2 axis = a > c ? vec2(major - c, b) : vec2(b, major - a);
	axis /= max(length(axis), 1e-10);
	// Bridge Voronoi tri-junctions where eigenvalues approach equality using the analytical spine hint.
	float anisotropy = mix(gap / max(a + c, 1e-10), 1.0, smoothstep(0.55, 0.90, spine_hint) * 0.65);
	float rate = sqrt(major) * pixel_m / (2.0 * cell_size_m);
	float half_width = max(0.88, 0.27 / pixel_m);
	float distance_px = abs(dot(grad, axis)) / max(rate, 0.000001);
	return smoothstep(0.38, 0.78, anisotropy) * smoothstep(0.045, 0.13, rate / pixel_m)
		* (1.0 - smoothstep(half_width - 0.60, half_width + 0.60, distance_px));
}

vec3 paint_rock(vec3 paper, float lit, float incidence, float cast_occ, float h, float spur, float spine, float aa, float fold, vec2 wet, float slope, vec2 grad, vec2 paper_m, vec2 halo_uv, vec2 tex_size, float pixel_m) {
	float light_wash = clamp(lit + (paper.y - 0.5) * 0.06 + wet.x * 0.075 * wash_breakup, 0.0, 1.0);
	// Warm ochre-parchment base with a minimum sunlit sandstone wash so lit faces never bleach snow-white.
	vec3 rock = col_paper * mix(vec3(0.985, 0.990, 0.996), vec3(1.010, 0.992, 0.964), paper.x);
	vec3 coverage = vec3(1.0) - smoothstep(vec3(0.68, 0.34, 0.04), vec3(0.98, 0.70, 0.44), vec3(light_wash));
	coverage.x = mix(0.42, 1.0, coverage.x);
	// Partially dry each wash at a different front, keeping sunlit slopes warm and painterly.
	vec3 front = coverage + (paper.zxy - 0.5) * 0.32;
	vec3 dry = smoothstep(vec3(0.43), vec3(0.57), front);
	coverage = mix(coverage, dry, wash_breakup * 0.46);
	vec3 pigment = coverage * vec3(wash1_strength, wash2_strength, wash3_strength);
	rock *= mix(vec3(1.0), glaze_sand, pigment.x);
	rock *= mix(vec3(1.0), glaze_mid, pigment.y);
	rock *= mix(vec3(1.0), glaze_shadow, pigment.z);

	// Preserve the angle of faces turned away from the sun for deeper umber washes.
	// When 3D-to-2D mountain lighting is active, soften legacy 2D umber contrast so real 3D slopes & AO lead naturally.
	float active3d = clamp(battle_3d_lighting_active, 0.0, 1.0);
	float core = smoothstep(0.24, 0.56, spur) * smoothstep(7.0, 14.0, h);
	float tide = ((paper.z - 0.5) * 0.22 + wet.x * 0.12) * wash_breakup;
	float depth = -incidence + 0.14 * cast_occ + tide;
	float umber = 0.45 * smoothstep(-0.15, 0.18, depth) + 0.55 * smoothstep(0.12, 0.32, depth);
	rock *= mix(vec3(1.0), vec3(0.67, 0.59, 0.61), core * umber * shadow_depth * mix(1.0, 0.46, active3d) * pigment.z);

	// Warm the sunlit planes with restrained golden-parchment ridge highlights (no white blowout).
	float sunny = smoothstep(0.46, 0.79, light_wash);
	float gold = 1.0 - 0.45 * smoothstep(0.84, 1.0, lit + tide);
	rock *= mix(vec3(1.0), vec3(0.99, 0.91, 0.77), core * sunny * gold * wash1_strength);
	float crest = max(smoothstep(0.28, 0.90, spine), smoothstep(20.0, 31.0, h) * 0.65);
	float glint = smoothstep(0.86, 1.08, lit + crest * 0.24 + tide);
	rock = mix(rock, vec3(0.945, 0.892, 0.768), core * crest * glint * crest_light * 0.45);

	// Cliff color fill removed; cliffs are rendered purely as a crisp steepest-slope ink line in shade_land_relief.

	// Pigment pools softly along the edges of the underlying washes.
	vec2 edges = smoothstep(0.18, 0.50, coverage.yz) * (1.0 - smoothstep(0.50, 0.82, coverage.yz));
	float pool = dot(edges, vec2(0.45 * wash2_strength, 0.80 * wash3_strength));
	pool = clamp(pool, 0.0, 1.0) * smoothstep(0.20, 0.80, paper.x);
	rock *= mix(vec3(1.0), vec3(0.90, 0.88, 0.86), pool * pooling_strength);
	float load_factor = clamp(dot(pigment, vec3(0.35, 0.35, 0.30)), 0.0, 1.0);
	float stain = smoothstep(0.04, 0.12, abs(wet.x)) - smoothstep(0.12, 0.28, abs(wet.x));
	float bloom = smoothstep(-0.12, 0.09, wet.x) - 0.5;
	rock *= 1.0 + ((paper.z - 0.5) * 2.0 + wet.y * 1.25) * paper_granulation * (0.45 + 0.85 * load_factor);
	rock *= 1.0 + wash_breakup * load_factor * (bloom * 0.12 - stain * pooling_strength * 0.36);

	float line = smoothstep(ink_threshold - aa, ink_threshold + aa, spine + (paper.y - 0.5) * 0.045);
	line *= fold * core * mix(0.68, 1.0, smoothstep(0.20, 0.65, paper.y + tide));
	line *= mix(1.0, 0.48, smoothstep(0.68, 0.92, lit));
	return mix(rock, col_ink, line * ink_strength);
}

vec2 ink_sun() {
	return ink_water_enabled ? battle_light_dir.xy / max(length(battle_light_dir.xy), 0.001) : TO_LIGHT;
}


// Separate broad planes from the small ridges. The signed divergence of the
// height gradient distinguishes convex crests from ink-collecting gullies.
// The furthest tap is 1.8 cells, inside the 2-sample streaming halo.
vec3 ink_planes(vec3 rock, vec2 grad, float slope, vec2 uv, vec2 size, vec2 wp,
		float shadow, float spine, vec2 wet, float pixel_m) {
	vec2 dx = vec2(1.8 / size.x, 0.0);
	vec2 dy = vec2(0.0, 1.8 / size.y);
	vec2 east = textureLod(data_tex_a, uv + dx, 0.0).ba;
	vec2 west = textureLod(data_tex_a, uv - dx, 0.0).ba;
	vec2 north = textureLod(data_tex_a, uv - dy, 0.0).ba;
	vec2 south = textureLod(data_tex_a, uv + dy, 0.0).ba;
	vec2 plane = mix(grad, (east + west + north + south) * 0.25, 0.68);
	float bend = west.x - east.x + north.y - south.y;
	float crest = smoothstep(0.14, 0.94, bend);
	float cleft = smoothstep(0.08, 0.86, -bend);
	vec3 normal_m = normalize(vec3(-plane, mtn_relief_z_scale * 0.78));
	vec3 key_dir = normalize(battle_light_dir);
	float wide_light = dot(normal_m, key_dir);
	float local_light = dot(normalize(vec3(-grad, mtn_relief_z_scale)), key_dir);
	float facing = mix(wide_light, local_light, 0.22) - 0.23 * shadow;
	float broken = 0.058 * wet.x + 0.018 * wet.y;
	float dark = 1.0 - smoothstep(-0.26, 0.39, facing + broken);
	float sun = smoothstep(0.40, 0.94, facing - broken);
	// A wash of bounced skylight opens exposed lee slopes, not close gullies.
	float sky = (1.0 - 0.82 * cleft) * (1.0 - shadow * 0.68);
	vec3 glaze = rock * vec3(0.77, 0.85, 0.96) + vec3(0.015, 0.033, 0.052);
	float active3d = clamp(battle_3d_lighting_active, 0.0, 1.0);
	vec3 stone = mix(rock, glaze, dark * mix(0.86, 0.36, active3d));
	stone += vec3(0.030, 0.040, 0.048) * dark * sky * (0.5 + 0.5 * normal_m.z);
	stone *= 1.0 - cleft * (0.077 + dark * 0.12 + 0.052 * shadow);
	float relief = smoothstep(0.06, 0.48, slope);
	// Retain the wash across the whole facet; reserve white for the sun-facing lip.
	float lip = smoothstep(-0.15, 0.22, local_light - wide_light + broken);
	float rim = crest * smoothstep(-0.05, 0.77, facing) * (0.37 + 0.63 * lip);
	float reserve = (0.145 * sun * relief + 0.42 * rim) * (1.0 - shadow * 0.68);
	stone = mix(stone, vec3(0.987, 0.933, 0.820), reserve * (1.0 - 0.35 * battle_night_factor));
	// Cool the turned-away shoulder as a separate wash, without drawing a contour.
	float turn = smoothstep(0.0, 0.36, wide_light - local_light);
	stone *= 1.0 - turn * (0.055 + 0.058 * crest) * relief;
	// Broken dry-brush grain only on steep facets. Integer shears keep the
	// paper tile periodic; these are not additional gameplay cliff lines.
	float detail = relief * (1.0 - smoothstep(0.20, 0.67, pixel_m));
	if (detail > 0.002) {
		float shift = 2.8 * paper_noise(wp, 62.0, vec2(8.4, 9.1)) + wet.x * 0.50;
		float slash = paper_noise(vec2(3.0 * wp.x - wp.y + shift, wp.y), 194.0, vec2(1.3));
		float back = paper_noise(vec2(2.0 * wp.x + wp.y - shift, wp.y), 226.0, vec2(3.7));
		float brush = mix(slash, back, smoothstep(-0.13, 0.13, plane.x * plane.y));
		float ink = smoothstep(0.54, 0.84, brush + 0.08 * wet.y) * detail;
		float pressure = smoothstep(0.12, 0.77, 0.48 + wet.x * 0.43 + wet.y * 0.11);
		stone *= 1.0 - ink * (0.027 + dark * 0.115 + 0.052 * max(spine, cleft)) * (0.47 + 0.72 * pressure);
	}
	return stone;
}


vec3 shade_land_relief(vec3 base, vec3 wash, vec4 baked, float exposed, float slope, vec2 grad, vec2 paper_m, vec2 halo_uv, vec2 tex_size, float incidence, float h,
		vec3 paper, float spine, float aa, float fold, vec2 wet, float pixel_m) {
	float cast_occ = smoothstep(0.16, 0.52, baked.r);
	float cast_plain = smoothstep(0.18, 0.50, baked.r);
	if (ink_water_enabled && exposed > 0.0) {
		// A broad wash rather than the projection's old hard cut on the valley floor.
		// Offsets are in terrain texels, not screen pixels; respect the two-cell halo.
		vec2 tap = vec2(1.78, 0.0) / tex_size;
		vec2 tap_y = vec2(0.0, 1.78) / tex_size;
		float diffuse_occ = (textureLod(data_tex_b, halo_uv - tap, 0.0).r
			+ textureLod(data_tex_b, halo_uv + tap, 0.0).r
			+ textureLod(data_tex_b, halo_uv - tap_y, 0.0).r
			+ textureLod(data_tex_b, halo_uv + tap_y, 0.0).r) * 0.25;
		// The baked rays are NW. Attenuate every tap when the key is off-axis.
		float aligned = mix(0.26, 1.0, smoothstep(-0.18, 0.90, dot(ink_sun(), TO_LIGHT)));
		float pooled = mix(baked.r, diffuse_occ * aligned, 0.66);
		pooled *= 1.0 + 0.09 * wet.x + 0.05 * (paper.y - 0.5);
		cast_occ = smoothstep(0.04, 0.84, mix(baked.r, pooled, 0.62));
		cast_plain = smoothstep(0.0, 0.95, pooled) * (0.90 - 0.20 * battle_night_factor);
	}
	// When Plan A 3D lighting proxy is active, attenuate legacy fixed-NW baked cast shadows
	// so mountains cast one unified rotating 3D shadow without double-shadow conflict.
	float legacy_cast_scale = mix(1.0, 0.16, clamp(battle_3d_lighting_active, 0.0, 1.0));
	cast_occ *= legacy_cast_scale;
	cast_plain *= legacy_cast_scale;
	float lit = max(incidence, 0.0) * mix(1.0, cast_retain_ratio, cast_occ);
	vec3 rock = paint_rock(paper, lit, incidence, cast_occ, h, baked.a, spine, aa, fold, wet, slope, grad, paper_m, halo_uv, tex_size, pixel_m);
	if (ink_water_enabled && baked.a > 0.08 && exposed > 0.0) {
		float body = smoothstep(0.08, 0.52, baked.a) * smoothstep(2.5, 10.0, h);
		rock = mix(rock, ink_planes(rock, grad, slope, halo_uv, tex_size, paper_m,
			cast_occ, spine, wet, pixel_m), body);
	}
	// Let dilute sandstone travel beyond the rock, with softer edges on gentle slopes.
	float skirt = exposed * smoothstep(0.015, 0.16, baked.a) * (1.0 - smoothstep(0.36, 0.64, baked.a));
	float wetness = smoothstep(-0.4, 0.4, wet.x + 0.35 - smoothstep(0.08, 0.50, slope));
	float edge = baked.a + dot(wash.xy - 0.5, vec2(0.12, 0.055))
		+ foothill_bleed * (wet.x * 0.115 + wet.y * 0.028);
	float width = mix(0.045, 0.175, wetness);
	float mountain = exposed * smoothstep(0.06, 0.16, baked.a) * smoothstep(0.34 - width, 0.34 + width, edge);
	float apron = smoothstep(0.04, 0.34, baked.a + (wash.y - 0.5) * 0.14);
	float mottling = mix(0.965, 1.035, wash.z);
	vec3 plain = mix(base, col_plain_warm, apron * 0.82) * mottling;
	vec3 sand = mix(col_paper * glaze_sand, rock, 0.34);
	float seep = edge + (paper.z - 0.5) * 0.26 + (wash.y - 0.5) * 0.23;
	float bleed = smoothstep(0.065, 0.29, seep) * mix(0.18, 0.90, wetness);
	sand *= 1.0 + (wet.y + paper.z - 0.5) * paper_granulation;
	plain = mix(plain, sand, skirt * bleed * foothill_bleed);
	vec3 land = mix(plain, rock, mountain);
	float deposit = 1.0 - smoothstep(0.0, 0.03, abs(edge - 0.32));
	land *= 1.0 - skirt * deposit * (1.0 - wetness) * pooling_strength * 0.65;
	// Diffuse only the coverage of sunlit foothills. Never carry rock pigment,
	// contour ink or shadow into the grass. Stay inside the two-cell halo.
	float diffuse = foothill_diffusion * exposed * (1.0 - cast_occ)
		* smoothstep(0.15, 0.49, incidence) * (1.0 - smoothstep(0.30, 0.66, slope))
		* (1.0 - smoothstep(0.64, 0.90, baked.a));
	if (diffuse > 0.0) {
		vec2 step_uv = vec2(1.88) / tex_size;
		vec2 diag = vec2(step_uv.x, -step_uv.y);
		float nearby = (textureLod(data_tex_b, halo_uv + step_uv, 0.0).a
			+ textureLod(data_tex_b, halo_uv - step_uv, 0.0).a
			+ textureLod(data_tex_b, halo_uv + diag, 0.0).a
			+ textureLod(data_tex_b, halo_uv - diag, 0.0).a) * 0.25;
		float front = mix(baked.a, nearby, 0.65);
		// Broken wet edges follow the same world-space paper as the rock.
		front *= 1.0 + 0.22 * wet.x + 0.30 * (wash.y - 0.5);
		float straw = smoothstep(0.0, 0.39, front);
		float stone = smoothstep(0.14, 0.76, front);
		vec3 honey = mix(col_plain_warm, col_paper, 0.36);
		vec3 dilute = mix(base, honey, straw) * mottling;
		land = mix(land, mix(dilute, rock, stone), diffuse);
	}
	float plain_cast = exposed * cast_plain * (1.0 - mountain);
	vec3 cast_tint = ink_water_enabled ? vec3(0.79, 0.83, 0.91) : vec3(0.80, 0.78, 0.79);
	vec3 shaded = land * mix(vec3(1.0), cast_tint, plain_cast * 0.78);
	// Draw the impassable cliff strictly as a crisp hand-inked line along the steepest-slope ridge
	// (aligned 1:1 with TerrainFieldCs.IsCliffLine: slope > cliff_threshold, bend > 0.12, across == 0).
	if (slope > cliff_threshold - 0.06) {
		vec2 uphill = grad / max(slope, 0.001);
		float reach = 1.80 * cell_size_m;
		vec2 offset_uv = uphill * (1.80 / tex_size);
		float above = dot(textureLod(data_tex_a, halo_uv + offset_uv, 0.0).ba, uphill);
		float below = dot(textureLod(data_tex_a, halo_uv - offset_uv, 0.0).ba, uphill);
		float bend = 2.0 * slope - above - below;
		if (bend > 0.10) {
			float across = 0.5 * reach * (below - above) / bend;
			float line_gate = smoothstep(cliff_threshold - 0.06, cliff_threshold + 0.06, slope)
				* smoothstep(0.10, 0.24, bend)
				* smoothstep(-0.45, -0.15, min(above, below));
			float jitter = wet.x * 0.07;
			float half_w = max(0.30, pixel_m * 1.25);
			float aa_w = max(0.14, pixel_m * 0.85);
			float ink_line = 1.0 - smoothstep(half_w - aa_w, half_w + aa_w, abs(across + jitter));
			float rim_hl = 1.0 - smoothstep(half_w * 0.6, half_w * 0.6 + aa_w * 1.4, abs(across - half_w * 1.55 + jitter));
			float pressure = smoothstep(0.12, 0.82, paper.y + 0.18 * wet.x);
			shaded = mix(shaded, col_paper, line_gate * rim_hl * crest_light * (0.22 + 0.45 * lit));
			shaded = mix(shaded, col_ink, line_gate * ink_line * max(ink_strength, 0.78) * (0.78 + 0.22 * pressure));
		}
	}
	return shaded;
}


vec3 debug_relief(int mode, float height, vec3 normal, float slope, float lit, vec4 baked, vec3 base) {
	if (mode == 1) {
		return vec3(clamp(height / 32.0, 0.0, 1.0));
	}
	if (mode == 2) {
		return normal * 0.5 + 0.5;
	}
	if (mode == 3) {
		return vec3(clamp(slope / cliff_threshold, 0.0, 1.0));
	}
	if (mode == 4) {
		return vec3(lit);
	}
	if (mode == 5) {
		return vec3(baked.r);
	}
	if (mode == 6) {
		return vec3(baked.g);
	}
	return base;
}


// Soft 2D Voronoi cell-edge distance (F2 - F1): values near 0 form luminous caustic web filaments.
float _voronoi_caustic_web(vec2 wp, float t) {
	float cells = round(PAPER_PERIOD_M * water_caustic_scale);
	vec2 q = wp * (cells / PAPER_PERIOD_M);
	vec2 n = floor(q);
	vec2 f = fract(q);
	float md1 = 8.0;
	float md2 = 8.0;
	for (int j = -1; j <= 1; j++) {
		for (int i = -1; i <= 1; i++) {
			vec2 g = vec2(float(i), float(j));
			vec2 o = hash22(mod(n + g, cells));
			o = 0.5 + 0.42 * sin(t * 0.65 + 6.2831 * o);
			vec2 r = g + o - f;
			float d = dot(r, r);
			if (d < md1) {
				md2 = md1;
				md1 = d;
			} else if (d < md2) {
				md2 = d;
			}
		}
	}
	float edge = sqrt(md2) - sqrt(md1);
	float core_filament = 1.0 - smoothstep(0.02, 0.16, edge);
	float soft_halo = (1.0 - smoothstep(0.0, 0.34, edge)) * 0.32;
	return clamp(core_filament + soft_halo, 0.0, 1.0);
}


// Zero-tear paired directional flow streaks projected onto local (fdir, perp) basis.
// Returns vec2(bright_crest, dark_trough): downstream-pointing crescent bow head + elongated upstream tail
// paired with a soft indigo wave trough right behind the crest for rich hand-painted depth.
vec2 _directional_flow_streaks(vec2 adv_pos, vec2 fdir, float scale, float min_w) {
	float cells = round(PAPER_PERIOD_M * scale);
	vec2 p = adv_pos * (cells / PAPER_PERIOD_M);
	vec2 n = floor(p);
	vec2 f = fract(p);
	vec2 perp = vec2(-fdir.y, fdir.x);
	float crest_acc = 0.0;
	float trough_acc = 0.0;

	for (int j = -1; j <= 1; j++) {
		for (int i = -1; i <= 1; i++) {
			vec2 g = vec2(float(i), float(j));
			vec2 h = hash22(mod(n + g, cells));
			vec2 center = g + 0.14 + 0.72 * h;
			vec2 r = f - center;

			// Project local cell offset onto (fdir, perp): along > 0 is downstream head, along < 0 is upstream tail
			float along = dot(r, fdir);
			float across = dot(r, perp);
			// Pronounced downstream bow arc (center leads downstream, flanks trail upstream -> clear flow chevron!)
			float along_arc = along + 0.42 * across * across;

			// Compact bright nose downstream (0.18), elongated tapering tail upstream (0.72), ~20% crisper stroke width
			float len_scale = (along_arc > 0.0) ? 0.18 : 0.72;
			float width_scale = max(0.048 + 0.018 * h.x, min_w);

			float d_sq = (along_arc / len_scale) * (along_arc / len_scale)
			           + (across / width_scale) * (across / width_scale);
			float streak = exp(-d_sq * 2.35);

			// Companion dark-indigo wave trough slightly upstream behind the bright crest
			float t_along = along_arc + 0.11;
			float t_len = (t_along > 0.0) ? 0.24 : 0.76;
			float t_w = width_scale * 1.45;
			float t_sq = (t_along / t_len) * (t_along / t_len)
			           + ((across + 0.04) / t_w) * ((across + 0.04) / t_w);
			float trough = exp(-t_sq * 1.95);

			float gate = smoothstep(0.24, 0.72, h.y);
			float head_boost = mix(0.68, 1.28, smoothstep(-0.42, 0.14, along_arc));
			crest_acc = max(crest_acc, streak * gate * head_boost);
			trough_acc = max(trough_acc, trough * gate * 0.85);
		}
	}
	return vec2(clamp(crest_acc, 0.0, 1.0), clamp(trough_acc, 0.0, 1.0));
}


// Lively shallow-ford whitewater riffle arcs (crescent foam crests surging over shallow stones).
float _ford_riffle_arcs(vec2 adv_pos, vec2 fdir, float scale, float min_w) {
	float cells = round(PAPER_PERIOD_M * scale);
	vec2 p = adv_pos * (cells / PAPER_PERIOD_M);
	vec2 n = floor(p);
	vec2 f = fract(p);
	vec2 perp = vec2(-fdir.y, fdir.x);
	float acc = 0.0;

	for (int j = -1; j <= 1; j++) {
		for (int i = -1; i <= 1; i++) {
			vec2 g = vec2(float(i), float(j));
			vec2 h = hash22(mod(n + g, cells) + vec2(31.1, 17.7));
			vec2 center = g + 0.18 + 0.64 * h;
			vec2 r = f - center;

			float along = dot(r, fdir);
			float across = dot(r, perp);
			// Crisp curved foam crescent spanning across the current
			float arc_curve = along + 0.65 * across * across;
			float w_along = max(0.055, min_w * 0.9);
			float w_across = 0.28 + 0.14 * h.x;
			float d_sq = (arc_curve / w_along) * (arc_curve / w_along)
			           + (across / w_across) * (across / w_across);
			float foam = exp(-d_sq * 2.6) * smoothstep(0.32, 0.78, h.y);
			acc = max(acc, foam);
		}
	}
	return clamp(acc, 0.0, 1.0);
}


float eval_asymmetric_u(float sym_u, vec2 profile) {
	float bias = clamp(profile.y * (water_thalweg_asym / 0.42), -0.48, 0.48);
	float s = clamp(profile.x, -1.0, 1.0);
	float asym_u = clamp(min((s + 1.0) / (1.0 + bias), (1.0 - s) / (1.0 - bias)), 0.0, 1.0);
	// Suppress thalweg asymmetry inside Y-junction confluences where opposing signed_u values cancel out.
	float junction_clean = 1.0 - smoothstep(0.16, 0.50, abs((1.0 - abs(s)) - sym_u));
	float bend = smoothstep(0.005, 0.04, abs(bias)) * junction_clean;
	return mix(sym_u, asym_u, bend * smoothstep(0.04, 0.22, sym_u));
}


vec3 sample_refracted_bed(vec2 bed_wp, float depth, float depth_per_px, float pixel_m, float ford_vis) {
	float silt = paper_noise(bed_wp, 93.0, vec2(12.3, 7.6));
	vec3 bed = water_bed_silt * mix(0.84, 1.05, silt);
	// Warm sandy shoal tint at shallow fords so crossings read clearly at a glance.
	bed = mix(bed, water_sand_rim_color * 0.96, ford_vis * 0.45);

	// Soft underwater terraces. The dark lip sits on the deeper side of each step.
	float level = (depth + (silt - 0.5) * 0.065) * 3.35;
	float edge = fract(level);
	float aa = clamp(depth_per_px * 3.35, 0.025, 0.25);
	float shelf = smoothstep(0.0, aa, edge) * (1.0 - smoothstep(1.0 - aa, 1.0, edge));
	float riser = smoothstep(0.0, aa, edge) * (1.0 - smoothstep(0.08, 0.32 + aa, edge));
	float terrace_vis = 1.0 - smoothstep(0.12, 0.30, depth_per_px);
	if (ink_water_enabled) {
		terrace_vis *= 0.04;
	}
	bed *= 1.0 - terrace_vis * (0.07 * shelf + 0.19 * riser * smoothstep(0.8, 1.1, level));

	// Two-layer organic pebble scatter (irregular spacing & size, no regular polka-dot grid).
	float gravel_lod = 1.0 - smoothstep(0.22, 0.48, pixel_m);
	if (!ink_water_enabled && gravel_lod > 0.001 && depth < 1.15) {
		float exposed_depth = 1.0 - smoothstep(0.58, 1.12, depth);
		float patch_mask = smoothstep(0.32, 0.72, paper_noise(bed_wp, 42.0, vec2(3.7, 19.1)));
		for (int layer = 0; layer < 2; layer++) {
			float cells = (layer == 0) ? 210.0 : 355.0;
			vec2 p = (layer == 0 ? bed_wp : (bed_wp.yx * vec2(1.0, -1.0) + vec2(37.2, 11.4))) * (cells / PAPER_PERIOD_M);
			vec2 cell_id = mod(floor(p), cells);
			vec2 random = hash22(cell_id + float(layer) * 17.3);
			vec2 local = fract(p) - mix(vec2(0.18), vec2(0.82), random);
			float ang = random.x * 6.28318;
			vec2 rot = vec2(local.x * cos(ang) - local.y * sin(ang), local.x * sin(ang) + local.y * cos(ang));
			vec2 oval = rot * vec2(1.0, mix(1.15, 1.55, random.y));
			float radius = mix(0.075, 0.20, random.x * random.y);
			float gravel_aa = clamp(pixel_m * (cells / PAPER_PERIOD_M) * 0.55, 0.02, 0.10);
			float stone = 1.0 - smoothstep(radius - gravel_aa, radius + gravel_aa, length(oval));
			float relief = clamp(0.5 + dot(local, ink_sun()) / max(radius, 0.05), 0.0, 1.0);
			vec3 stone_col = mix(water_bed_gravel, water_bed_silt * 0.85, random.y * 0.45) * mix(0.78, 1.28, relief);
			float keep = smoothstep(0.46, 0.78, hash22(cell_id + vec2(9.1, 4.3)).x) * mix(0.55, 1.0, patch_mask);
			bed = mix(bed, stone_col, stone * keep * exposed_depth * gravel_lod * (layer == 0 ? 0.58 : 0.42));
		}
	}
	return bed;
}


// Short gravity waves travel with the flow. Evaluate each phase separately
// (including the distortion), then fade it out before its coordinate reset.
// Integer Fourier modes and the wrapped coarse field meet at the paper seam.
vec2 ripple_slope(vec2 adv, vec2 dir, float fine) {
	// World-periodic domain warp breaks identical crests without exposing the
	// 64 m chunk grid. Weak or conflicting current leaves an isotropic ripple.
	vec2 q = adv * (6.2831853 / PAPER_PERIOD_M);
	float swell = paper_noise(adv, 65.0, vec2(8.7, 24.3)) - 0.5;
	float warp = paper_noise(adv, 39.0, vec2(4.4, 16.5)) - 0.5;
	float a = sin(dot(q, vec2(67.0, 81.0)) + 7.8 * swell + 6.2 * warp);
	float b = cos(dot(q, vec2(-87.0, 49.0)) - 5.6 * swell - 8.0 * warp);
	float c = sin(dot(q, vec2(106.0, 221.0)) + 2.1 * b + 4.0 * swell);
	float d = cos(dot(q, vec2(268.0, -119.0)) + 2.3 * a - 6.0 * swell + warp * 3.0);
	vec2 ripple = vec2(a - b, a + b) * mix(0.30, 0.51, warp + 0.5)
		+ vec2(c + d, c - d) * (0.21 * fine);
	return ripple - 0.38 * dir * dot(ripple, dir);
}


// Unresolved wind ripples broaden the specular lobe. Sweep two elongated
// fields past each other, keeping the local orientation free of tile seams.
float wind_facet(vec2 adv, vec2 dir, vec2 slopes) {
	vec2 q = adv + slopes * 0.39;
	float along_x = paper_noise(vec2(q.x, 3.0 * q.y + q.x), 414.0, vec2(9.2, 5.3));
	float along_y = paper_noise(vec2(3.0 * q.x - q.y, q.y), 451.0, vec2(2.7, 7.9));
	return mix(along_x, along_y, 0.5 + 0.5 * (dir.y * dir.y - dir.x * dir.x));
}


// Sample the same hydrology halo across chunk borders; never change the
// routing field that units, fords and VFX use. Smoothed flow + disagreement
// prevent nearest-branch direction flips from becoming a visual water seam.
vec3 visual_current(vec2 uv, vec2 size, vec2 center) {
	vec2 dx = vec2(1.65 / size.x, 0.0);
	vec2 dy = vec2(0.0, 1.65 / size.y);
	vec2 a = textureLod(river_hydrology_tex, uv - dx, 0.0).ba;
	vec2 b = textureLod(river_hydrology_tex, uv + dx, 0.0).ba;
	vec2 c = textureLod(river_hydrology_tex, uv - dy, 0.0).ba;
	vec2 d = textureLod(river_hydrology_tex, uv + dy, 0.0).ba;
	vec2 near = (a + b + c + d) * 0.25;
	float oppose = max(length(a-b), length(c-d));
	float cohesion = (length(a) + length(b) + length(c) + length(d)) * 0.25 - length(near);
	float mix_zone = max(smoothstep(0.17, 0.77, oppose), smoothstep(0.022, 0.19, cohesion));
	return vec3(mix(center, near, 0.65), mix_zone);
}


// An isolated breaking wavelet: independent clock and shape in each
// jittered world-space cell. No bright, synchronized belt at either bank.
float brief_breaker(vec2 wp, vec2 flow, float t, float px, float confluence) {
	const float CELLS = 147.0;
	float meters = PAPER_PERIOD_M / CELLS;
	vec2 grid = wp / meters;
	vec2 id = mod(floor(grid), CELLS);
	vec2 salt = hash22(id + vec2(17.1, 37.2));
	float period = mix(2.6, 5.4, salt.x);
	float clock = t / period + salt.y;
	float cycle = mod(floor(clock), 4093.0);
	vec2 event = hash22(id + vec2(1.7, 2.9) * cycle + vec2(33.9, 11.4));
	// Most opportunities produce no foam at all. Peak, fade and separation vary.
	if (event.x > mix(0.23, 0.47, confluence)) { return 0.0; }
	float life = fract(clock) * period / mix(0.28, 0.69, event.y);
	if (life >= 1.0) { return 0.0; }
	vec2 shape = hash22(id + vec2(48.3, 63.7) - cycle * vec2(0.81, 0.37));
	vec2 center = 0.5 + (shape - 0.5) * 0.36 + flow * (life - 0.46) * 0.16;
	vec2 d = (fract(grid) - center) * meters;
	vec2 side = vec2(-flow.y, flow.x);
	float tilt = (event.y - 0.5) * 1.22;
	vec2 nose = normalize(flow + tilt * side);
	vec2 cross_axis = vec2(-nose.y, nose.x);
	float x = dot(d, nose);
	float y = dot(d, cross_axis);
	float span = mix(0.20, 0.51, salt.y) * mix(0.70, 1.0, smoothstep(0.0, 0.64, life));
	float across = y / span;
	float fringe = 1.0 - smoothstep(0.42, 1.0, abs(across + (shape.x - 0.5) * 0.28));
	float lip = x + span * (0.37 * across * across + 0.17 * across);
	float aa = max(px * 0.65, 0.025);
	float crest = (1.0 - smoothstep(0.026, 0.064 + aa, abs(lip))) * fringe;
	// A broken lip and a little detached spray, not a regularly spaced row of dots.
	crest *= 1.0 - 0.79 * (1.0 - smoothstep(0.04, 0.23, abs(across - (shape.y - 0.5) * 0.94)));
	vec2 drop = d - nose * (0.075 + 0.22 * life) - cross_axis * ((event.y - 0.5) * span);
	float bead = (1.0 - smoothstep(0.019, 0.050 + aa, length(drop)))
		* smoothstep(0.14, 0.35, life) * (1.0 - smoothstep(0.53, 0.82, life));
	float pulse = smoothstep(0.02, 0.19, life) * (1.0 - smoothstep(0.38, 1.0, life));
	return max(crest, bead * 0.65) * pulse * mix(0.57, 1.0, shape.x);
}

// Change only the clock fed to the original specular calculation. A smooth
// world-space offset and bounded rate variation break the shared cadence.
// The derivative stays positive, so a fleck cannot reverse its own animation.
float local_glint_time(vec2 wp, float t) {
	float offset = paper_noise(wp, 87.0, vec2(46.7, 17.9)) - 0.5;
	float rate = paper_noise(wp, 133.0, vec2(13.7, 41.3)) - 0.5;
	float wide = paper_noise(wp, 49.0, vec2(9.3, 19.1)) - 0.5;
	float pitch = 0.87 + 0.55 * rate;
	return t + 3.25 * offset + 1.18 * wide
		+ 0.37 * sin(t * pitch + 6.2831853 * (offset + wide))
		+ 0.15 * sin(1.61 * t + 6.2831853 * rate);
}

float retimed_original_glint(vec2 wp, vec2 stretch, float t, float phase_warp, float drift,
		float fluid, float junction, float fine, float detail) {
	float phase0 = fract(t * water_flow_speed + phase_warp);
	float phase1 = fract(phase0 + 0.5);
	float env0 = sin(3.14159265 * phase0);
	float env1 = sin(3.14159265 * phase1);
	vec2 creep = mod(vec2(0.21, -0.17) * t, PAPER_PERIOD_M);
	vec2 adv0 = wp - stretch * phase0 * drift;
	vec2 adv1 = wp - stretch * phase1 * drift;
	vec2 n0 = ripple_slope(adv0 + creep, stretch, fine);
	vec2 n1 = ripple_slope(adv1 + creep + vec2(13.9, -21.3), stretch, fine);
	vec2 slopes = (n0 * env0 * env0 + n1 * env1 * env1) * fluid;
	if (junction > 0.002) {
		vec2 eddies = ripple_slope(wp + creep * 1.7, vec2(0.0), fine * 0.85);
		slopes = mix(slopes, eddies * fluid * 0.80, junction);
	}
	float moving_crease = paper_noise(adv0, 23.0, vec2(17.3, 9.1)) * env0
		+ paper_noise(adv1, 23.0, vec2(17.3, 9.1)) * env1;
	moving_crease /= max(env0 + env1, 0.001);
	vec3 water_normal = normalize(vec3(slopes * 0.44, 1.0));
	vec3 halfway = normalize(normalize(battle_light_dir) + vec3(0.0, 0.0, 1.0));
	float sun_lobe = pow(max(0.0, dot(water_normal, halfway)), 68.0);
	float glint = sun_lobe * smoothstep(0.24, 0.88, moving_crease) * 0.46;
	if (detail * fluid > 0.002) {
		float facet = wind_facet(adv0 + creep, stretch, slopes) * env0 * env0
			+ wind_facet(adv1 + creep + vec2(13.9, -21.3), stretch, slopes) * env1 * env1;
		if (junction > 0.002) {
			facet = mix(facet, wind_facet(wp + creep * 1.7, vec2(0.0), slopes), junction);
		}
		float reflection = dot(slopes, ink_sun());
		float fleck = smoothstep(0.735, 0.95, facet + 0.16 * reflection);
		float sunward = smoothstep(-0.17, 0.53, reflection);
		glint = max(glint, fleck * sunward * detail);
	}
	return glint;
}

vec3 shade_river_water(
	vec2 wp, vec2 profile, float river_sdf, float fw_r, float pixel_m, float sun_align,
	float channel_depth, float river_hw, vec2 flow_dir, float time_sec,
	float clash, float direct_sun
) {
	float distance_to_bank = max(0.0, -river_sdf);
	float half_width = max(river_hw, 1.2);
	float sym_u = clamp(distance_to_bank / half_width, 0.0, 1.0);
	float u = eval_asymmetric_u(sym_u, profile);
	float core_breath = (paper_noise(wp, 16.0, vec2(0.0)) - 0.5) * (ink_water_enabled ? 0.11 : 0.24);
	float depth = max(channel_depth, 0.0) * pow(u, water_visual_depth_pow);
	depth *= 1.0 + core_breath * smoothstep(0.22, 0.84, u);
	float phys_depth = max(channel_depth, 0.0) * smoothstep(0.0, 0.38, sym_u);
	float depth_per_px = fw_r * channel_depth * water_visual_depth_pow / half_width;

	// Two overlapping surface phases remove reset jumps.
	float flow_len = length(flow_dir);
	vec2 fdir = (flow_len > 0.001) ? flow_dir / flow_len : vec2(1.0, 0.0);
	float phase_warp = 0.0;
	float junction = 0.0;
	vec2 stretch = fdir;
	if (ink_water_enabled) {
		float profile_gap = abs((1.0 - abs(clamp(profile.x, -1.0, 1.0))) - sym_u);
		junction = max(clash, smoothstep(0.12, 0.47, profile_gap))
			* smoothstep(0.075, 0.32, sym_u);
		phase_warp = (paper_noise(wp, 31.0, vec2(8.2, 7.6)) - 0.5) * 0.32;
		stretch = flow_dir / max(0.62, flow_len);
	}
	float phase0 = fract(time_sec * water_flow_speed + phase_warp);
	float phase1 = fract(phase0 + 0.5);
	float env0 = sin(3.14159265 * phase0);
	float env1 = sin(3.14159265 * phase1);
	float drift = water_flow_drift * mix(0.65, 1.15, smoothstep(0.0, 0.85, sym_u));
	vec2 creep = vec2(0.0);
	if (ink_water_enabled) {
		// Continuous slower swell means the flow doesn't repeat exactly
		// every phase cycle. Integral tile wrapping stays phase-continuous.
		creep = mod(vec2(0.21, -0.17) * time_sec, PAPER_PERIOD_M);
	}
	vec2 adv0 = wp - stretch * phase0 * drift;
	vec2 adv1 = wp - stretch * phase1 * drift;
	float fluid = ink_water_enabled ? 1.0 - smoothstep(0.35, 0.55, season_snow) : 1.0;
	float fine = 1.0 - smoothstep(0.18, 0.56, pixel_m);
	vec2 slopes = vec2(0.0);
	if (ink_water_enabled && fluid > 0.0) {
		vec2 n0 = ripple_slope(adv0 + creep, stretch, fine);
		vec2 n1 = ripple_slope(adv1 + creep + vec2(13.9, -21.3), stretch, fine);
		slopes = (n0 * env0 * env0 + n1 * env1 * env1) * fluid;
		if (junction > 0.002) {
			// Blend radiance-producing slopes, not the two branch UVs.
			// Warping coordinates to a sudden turn pinches crests into a line.
			vec2 eddies = ripple_slope(wp + creep * 1.7, vec2(0.0), fine * 0.85);
			slopes = mix(slopes, eddies * fluid * 0.80, junction);
		}
	}

	// 1. A fixed substrate viewed through a small, moving refractive offset.
	vec2 wave = wp * (6.2831853 / PAPER_PERIOD_M);
	vec2 refraction = vec2(sin(31.0 * wave.x + 53.0 * wave.y - time_sec * 0.85),
		cos(47.0 * wave.x - 37.0 * wave.y + time_sec * 0.65));
	if (ink_water_enabled) {
		refraction = slopes * 0.30;
		float bed_grain = paper_noise(wp, 123.0, vec2(24.5, 3.1)) - 0.5;
				// Tone is stationary at the riverbed. Smooth the competing branch profiles
		// locally; do not deform the actual surface wave field to fix the colour seam.
		float depth_u = mix(u, sym_u, 0.66 * junction);
		depth = max(channel_depth, 0.0) * pow(depth_u, water_visual_depth_pow);
		depth *= 1.0 + core_breath * smoothstep(0.22, 0.84, depth_u);
		depth *= 0.98 + 0.12 * bed_grain * (1.0 - smoothstep(0.48, 1.67, depth));
	}
	vec2 bed_wp = wp + refraction * (0.34 * smoothstep(0.0, 0.85, depth));
	float shelf_depth = max(0.0, depth + refraction.x * 0.022 * smoothstep(0.06, 0.55, depth));
	float ford_vis = 1.0 - smoothstep(0.58, 1.02, channel_depth);
	vec3 bed = sample_refracted_bed(bed_wp, shelf_depth, depth_per_px, pixel_m, ford_vis);

	// 2. Focused light and a broad directional shadow fall onto that same substrate.
	float bank_dir = smoothstep(0.0, 0.80, sun_align);
	float bed_shadow_width = ink_water_enabled ? clamp(half_width * 0.35 + depth * 0.46, 0.46, 2.18) : clamp(half_width * 0.67 + depth * 0.75, 0.5, 4.0);
	float bed_shadow = bank_dir * (1.0 - smoothstep(0.0, bed_shadow_width, distance_to_bank));
	float caustic_vis = smoothstep(0.08, 0.32, depth) * (1.0 - smoothstep(0.62, 1.42, depth))
		* (1.0 - smoothstep(0.32, 0.95, pixel_m));
	if (ink_water_enabled) {
		caustic_vis *= 0.34 * fluid * (1.0 - bed_shadow) * mix(0.28, 1.0, direct_sun);
	}
	if (caustic_vis * caustic_strength > 0.008) {
		float caustic = _voronoi_caustic_web(bed_wp, time_sec);
		bed = mix(bed, caustic_tint, caustic * caustic_vis * caustic_strength);
	}
	bed *= mix(vec3(1.0), ink_water_enabled ? vec3(0.77, 0.84, 0.89) : vec3(0.66, 0.73, 0.76), bed_shadow);

	// 3. Beer-Lambert RGB attenuation on the down/up path, plus in-water scattering.
	vec3 transmittance = exp(-water_absorption * (depth * 2.0));
	float ink_depth = smoothstep(0.26, 1.63, depth);
	vec3 scatter = mix(water_scatter_shoal, water_scatter_deep, ink_depth);
	if (ink_water_enabled) {
		// An ochre substrate stays legible on shoals; the central channel
		// absorbs the warm band before it reflects the overcast sky.
		transmittance = exp(-water_absorption * depth * mix(0.97, 1.74, ink_depth));
		scatter *= mix(vec3(1.02, 0.97, 0.92), vec3(0.88, 0.94, 0.98), ink_depth);
		bed *= mix(vec3(1.02, 1.01, 0.97), vec3(0.90, 0.95, 0.98), bed_shadow);
	}
	vec3 water_col = bed * transmittance + scatter * (1.0 - transmittance);

	// Water surface lighting uses the same slopes as the refracted bed.

	float moving_crease = paper_noise(adv0, 23.0, vec2(17.3, 9.1)) * env0
		+ paper_noise(adv1, 23.0, vec2(17.3, 9.1)) * env1;
	moving_crease /= max(env0 + env1, 0.001);
	float ribbon_phase = distance_to_bank * 0.61 + moving_crease * 0.57;
	float ribbon_aa = clamp(fw_r * 0.48, 0.02, 0.21);
	float ribbon = 1.0 - smoothstep(0.025, 0.080 + ribbon_aa, abs(fract(ribbon_phase) - 0.5));
	float ribbons = ribbon * smoothstep(0.38, 0.74, moving_crease)
		* smoothstep(0.08, 0.35, sym_u) * (1.0 - smoothstep(0.22, 0.90, pixel_m) * 0.65);
	if (ink_water_enabled) {
		vec3 water_normal = normalize(vec3(slopes * 0.44, 1.0));
		float shelter = smoothstep(0.06, 0.34, sym_u) * (1.0 - 0.86 * bed_shadow);
		float reflection = dot(slopes, ink_sun());
		float sky = smoothstep(-0.35, 0.68, reflection + 0.42 * (moving_crease - 0.5));
		vec3 sky_col = mix(vec3(0.47, 0.60, 0.67), vec3(0.80, 0.88, 0.91), sky);
		float fresnel = 0.021 + 0.979 * pow(max(0.0, 1.0 - water_normal.z), 5.0);
		float detail = 1.0 - smoothstep(0.15, 0.46, pixel_m);
		if (detail * fluid > 0.002) {
			float facet = wind_facet(adv0 + creep, stretch, slopes) * env0 * env0
				+ wind_facet(adv1 + creep + vec2(13.9, -21.3), stretch, slopes) * env1 * env1;
			if (junction > 0.002) {
				facet = mix(facet, wind_facet(wp + creep * 1.7, vec2(0.0), slopes), junction);
			}
			water_col *= 1.0 + (facet - 0.50) * detail * fluid * 0.095;
		}
		water_col *= 1.0 + 0.046 * reflection;
		water_col = mix(water_col, sky_col, (fresnel + sky * mix(0.041, 0.078, direct_sun)) * fluid * shelter);
		float glint = 0.0;
		if (direct_sun * fluid * shelter > 0.0001) {
			glint = retimed_original_glint(wp, stretch, local_glint_time(wp, time_sec), phase_warp,
				drift, fluid, junction, fine, detail);
		}
		water_col = mix(water_col, water_crest_color, glint * fluid * shelter * 0.68 * direct_sun);
	} else {
		water_col = mix(water_col, water_crest_color, ribbons * 0.25);
	}

	float open_water = smoothstep(0.10, 0.42, sym_u);
	if (ink_water_enabled) {
		open_water *= fluid * mix(0.06, 0.24, smoothstep(-0.42, 0.50, dot(slopes, ink_sun())))
			* (1.0 - smoothstep(0.15, 0.70, junction)) * smoothstep(0.22, 0.65, flow_len);
	}
	if (open_water * flow_streak_strength > 0.005) {
		float streak_width = clamp(pixel_m * flow_streak_scale * 0.58, 0.0, 0.15);
		vec2 streaks0 = _directional_flow_streaks(adv0, fdir, flow_streak_scale, streak_width);
		vec2 streaks1 = _directional_flow_streaks(adv1, fdir, flow_streak_scale, streak_width);
		vec2 streaks = max(streaks0 * env0, streaks1 * env1);
		float lod = mix(1.0, 0.74, smoothstep(0.25, 0.90, pixel_m));
		water_col = mix(water_col, water_trough_tint, streaks.y * open_water * lod * 0.21);
		water_col = mix(water_col, water_crest_color, streaks.x * open_water * lod * flow_streak_strength);
	}
	float riffle_mask = (1.0 - smoothstep(0.56, 0.90, phys_depth))
		* smoothstep(0.16, 0.42, sym_u) * smoothstep(0.16, 0.34, phys_depth);
	if (ink_water_enabled) {
		riffle_mask *= 0.30 * fluid * (1.0 - smoothstep(0.10, 0.68, junction))
			* smoothstep(0.20, 0.68, moving_crease) * smoothstep(0.22, 0.65, flow_len);
	}
	if (riffle_mask * ford_riffle_strength > 0.005) {
		const float RIFFLE_SCALE = 0.24;
		float width = clamp(pixel_m * RIFFLE_SCALE * 0.65, 0.0, 0.14);
		float ripple0 = _ford_riffle_arcs(adv0, fdir, RIFFLE_SCALE, width);
		float ripple1 = _ford_riffle_arcs(adv1, fdir, RIFFLE_SCALE, width);
		float foam = max(ripple0 * env0, ripple1 * env1);
		water_col = mix(water_col, water_riffle_color, foam * riffle_mask * ford_riffle_strength);
	}

		if (ink_water_enabled) {
		float shallows = (1.0 - smoothstep(0.60, 1.12, phys_depth)) * smoothstep(0.12, 0.34, phys_depth);
		float transition = smoothstep(0.15, 0.68, junction) * smoothstep(0.16, 0.42, phys_depth);
		float shoal_edge = (1.0 - smoothstep(0.34, 0.92, sym_u))
			* (1.0 - smoothstep(0.50, 1.06, phys_depth)) * smoothstep(0.15, 0.50, flow_len) * 0.46;
		float active_foam = max(max(shallows, transition), shoal_edge) * smoothstep(0.04, 0.22, sym_u)
			* (1.0 - smoothstep(0.36, 0.85, pixel_m)) * fluid;
		if (active_foam > 0.035) {
			float breaker = brief_breaker(wp, fdir, time_sec, pixel_m, junction);
			water_col = mix(water_col, water_riffle_color, breaker * active_foam * 0.66 * mix(0.7, 1.0, direct_sun));
		}
	}

	float lit_band = smoothstep(0.08, 0.36, distance_to_bank)
		* (1.0 - smoothstep(0.46, 1.30, distance_to_bank)) * smoothstep(0.0, 0.85, -sun_align);
	if (ink_water_enabled) {
		lit_band *= (0.10 + 0.31 * smoothstep(0.22, 0.75, moving_crease)) * fluid * mix(0.35, 1.0, direct_sun);
	}
	water_col = mix(water_col, water_crest_color, lit_band * water_bank_highlight_strength);

	// 5. The tighter bank shadow also attenuates surface foam and highlights.
	float surface_width = clamp(half_width * 0.33, 0.4, 1.85);
	float surface_shadow = bank_dir * (1.0 - smoothstep(0.0, surface_width, distance_to_bank));
	return water_col * mix(vec3(1.0), vec3(0.50, 0.62, 0.69), surface_shadow * water_bank_shadow_strength * (ink_water_enabled ? 0.76 : 1.0));
}


vec3 composite_river(
	vec3 land_col, vec2 wp, vec2 halo_uv, vec2 tex_size, float river_sdf, float fw_r,
	float pixel_m, float sand_visibility, float sun_align, float channel_depth,
	float river_hw, vec2 flow_dir, float time_sec, float cloud
) {
	// Organic noise-modulated sand bank width (avoids ruler-straight uniform ribbon).
	float sand_var = (paper_noise(wp, 36.0, vec2(4.1, 9.7)) - 0.5) * 1.15;
	float sdf_sand = river_sdf + sand_var * smoothstep(0.15, 0.90, river_sdf);
	float sand_rim = (1.0 - smoothstep(0.85, 2.75, sdf_sand)) * smoothstep(-0.3 * fw_r, 0.6 * fw_r, river_sdf);
	float sand_outer_halo = smoothstep(1.75, 2.35, sdf_sand) * (1.0 - smoothstep(2.45, 3.25, sdf_sand));
	float damp = 1.0 - smoothstep(0.05, 0.85, river_sdf);
	float silt = 0.0;
	if (ink_water_enabled && abs(river_sdf) < 5.0) {
		silt = paper_noise(wp, 137.0, vec2(0.3, 5.2));
		sand_rim *= mix(0.50, 1.0, smoothstep(0.25, 0.84, silt + sand_var * 0.86));
		sand_outer_halo *= 0.32;
		damp *= 0.74 + silt * 0.45;
	}
	vec3 sand = mix(water_sand_rim_color, water_wet_sand, damp * 0.66);
	vec3 col = mix(land_col, water_sand_outer_color, sand_outer_halo * sand_visibility * 0.26);
	col = mix(col, sand, sand_rim * sand_visibility * 0.80);

	float water_mask = 1.0 - smoothstep(-0.75 * fw_r, 0.75 * fw_r, river_sdf);
	if (water_mask > 0.001) {
		vec2 profile = sample_bspline_4tap(river_profile_tex, halo_uv, tex_size).rg;
		float eff_time = ink_water_enabled ? time_sec : time_sec * (1.0 - smoothstep(0.45, 0.85, season_snow));
		vec3 current = vec3(flow_dir, 0.0);
		float direct_sun = 0.0;
		if (ink_water_enabled) {
			current = visual_current(halo_uv, tex_size, flow_dir);
			direct_sun = river_direct_sun * (1.0 - smoothstep(0.04, 0.66, battle_night_factor)) * cloud;
		}
		vec3 water_col = shade_river_water(wp, profile, river_sdf, fw_r, pixel_m, sun_align,
			channel_depth, river_hw, current.xy, eff_time, current.z, direct_sun);
		water_col *= water_season_tint;
		// Frozen winter river: translucent pale slate-ice sheet with delicate frosted glaze & ice seams.
		if (season_snow > 0.35) {
			float freeze_t = smoothstep(0.35, ink_water_enabled ? 0.55 : 0.80, season_snow);
			float frost_var = paper_noise(wp, 24.0, vec2(6.3, 14.1));
			float crack_n = abs(paper_noise(wp, 14.0, vec2(19.7, 3.4)) - 0.5);
			float crack_line = 1.0 - smoothstep(0.015, 0.048, crack_n);
			vec3 ice_sheet = mix(vec3(0.73, 0.82, 0.89), vec3(0.87, 0.92, 0.96), smoothstep(0.25, 0.80, frost_var));
			ice_sheet = mix(ice_sheet, vec3(0.95, 0.97, 0.99), crack_line * 0.55);
			float bank_frost = smoothstep(-3.6, -0.1, river_sdf);
			water_col = mix(water_col, ice_sheet, freeze_t * (0.64 + 0.24 * bank_frost));
		}
		col = mix(col, water_col, water_mask);
	}
	float shore_ink = 1.0 - smoothstep(0.45 * fw_r, 1.55 * fw_r, abs(river_sdf));
	if (ink_water_enabled) {
		shore_ink *= 0.18 + 0.43 * smoothstep(0.19, 0.86, silt + 0.31 * sun_align);
	}
	return mix(col, water_shore_ink_color, shore_ink * 0.85);
}


void fragment() {
	vec2 local_m = UV * chunk_size_m;
	// Fold the origin before adding the sub-texel displacement, even at distant chunk coordinates.
	vec2 paper_m = chunk_origin_mod_m + local_m;
	vec2 tex_size = vec2(textureSize(data_tex_a, 0));
	vec2 interior_center = (tex_size - chunk_size_m / cell_size_m) * 0.5;
	vec2 halo_uv = (interior_center + local_m / cell_size_m) / tex_size;
	vec2 world_dx = dFdx(local_m);
	vec2 world_dy = dFdy(local_m);
	float pixel_m = max(length(vec2(length(world_dx), length(world_dy))) * 0.70710678, 1e-4);

	vec4 da = sample_bspline_4tap(data_tex_a, halo_uv, tex_size);
	vec4 db = sample_bspline_4tap(river_hydrology_tex, halo_uv, tex_size);

	float h = da.r;
	float river_sdf = da.g;
	vec2 grad = da.ba;
	float slope = length(grad);

	float channel_depth = db.r;
	float river_hw = db.g;
	vec2 flow_dir = db.ba;

	// Pixel-exact Euclidean anti-aliased water / shoreline mask (matched to composite_river's 0.75 * fw_r).
	vec2 sdf_grad = vec2(dFdx(river_sdf), dFdy(river_sdf));
	float fw_r = max(length(sdf_grad), 1e-4);
	float water_mask = 1.0 - smoothstep(-0.75 * fw_r, 0.75 * fw_r, river_sdf);
	float land_mask = 1.0 - water_mask;

	// Compute the established sand visibility from height before branching on land.
	float h_bank = bank_height(h, paper_m);
	float green_bank = 1.0 - smoothstep(VALLEY_TINT_END_M, mix(VALLEY_TINT_END_M, UPLAND_TINT_START_M, 0.5), h_bank);
	float sand_visibility = green_bank * (1.0 - smoothstep(0.15, 0.34, slope));
	vec3 col = col_plain_meadow;
	vec4 baked = texture(data_tex_b, halo_uv);
	vec3 wash = wash_layers(paper_m);
	vec3 base = meadow(wash, river_sdf);
	vec3 normal = normalize(vec3(-grad, mtn_relief_z_scale));
	float incidence = dot(normal, normalize(battle_light_dir));
	float ndl_raw = clamp(incidence, 0.0, 1.0);
	if (ink_water_enabled && debug_view == 0) {
		// The original baked occlusion faces NW. Retain contact wash at dusk
		// without projecting that old, long shadow against the moving sun.
		baked.r *= mix(0.26, 1.0, smoothstep(-0.18, 0.90, dot(ink_sun(), TO_LIGHT)));
	}
	if (debug_view > 0) {
		COLOR = vec4(debug_relief(debug_view, h, normal, slope, ndl_raw, baked, base), 1.0);
	} else {
		if (battle_3d_lighting_active > 0.5) {
			// --- DIORAMA MODE (Concept Art): Silence all watercolor washes, ink lines & stains ---
			// Clean olive-meadow grass + warm buff sandstone rock base + warm dirt roads + clear miniature river.
			// All 3D sculpted facets, terraced strata, cool cobalt shadows, warm ochre bounce & SSAO come from LightingProxy3D.
			vec2 surface = texture(river_profile_tex, halo_uv).ba;
			float courtyard_distance = surface.y;
			float court = (1.0 - smoothstep(-1.3, 0.25, courtyard_distance)) * land_mask;
			float exposed = (1.0 - court) * smoothstep(0.55, 3.2, river_sdf);

			// 1. Clean olive-meadow base (matches concept art #8E984B ~ #78823C) + subtle micro-grass grain
			float n_macro = paper_noise(paper_m, 34.0, vec2(2.3, 7.1));
			float n_med = paper_noise(paper_m, 118.0, vec2(15.7, 4.9));
			float n_micro = paper_noise(paper_m, 680.0, vec2(9.1, 21.3));
			float n_fine = paper_noise(paper_m, 1650.0, vec2(33.4, 12.6));
			vec3 grass_dark = mix(vec3(0.47, 0.52, 0.24), col_plain_wet * vec3(0.80, 0.84, 0.58), 0.30);
			vec3 grass_mid = mix(vec3(0.58, 0.62, 0.31), col_plain_meadow * vec3(0.82, 0.86, 0.60), 0.28);
			vec3 grass_dry = mix(vec3(0.70, 0.69, 0.38), col_plain_warm * vec3(0.88, 0.88, 0.64), 0.26);
			vec3 meadow_col = mix(grass_dark, grass_mid, smoothstep(0.18, 0.78, n_macro * 0.70 + n_med * 0.30));
			meadow_col = mix(meadow_col, grass_dry, smoothstep(0.52, 0.92, n_macro * 0.55 + (1.0 - n_med) * 0.45) * 0.48);
			float forest_bed = smoothstep(forest_density_band.x, forest_density_band.y, surface.x) * (1.0 - smoothstep(0.16, 0.26, slope));
			meadow_col = mix(meadow_col, vec3(0.46, 0.49, 0.25), forest_bed * 0.24);

			// 2. Crisp warm sandstone outcrop albedo with sedimentary strata color bands & dusty talus foot
			//    (Matches LightingProxy3D rockMask; eliminates pale snow/clay wash!)
			vec2 wp_exact = chunk_origin_m + local_m;
			float edge_warp = sin(wp_exact.x * 0.075 + wp_exact.y * 0.045) * 0.06 + cos(wp_exact.x * 0.042 - wp_exact.y * 0.088) * 0.05;
			float slope_rock = smoothstep(0.17, 0.40, slope + edge_warp) * smoothstep(4.2, 8.2, h);
			float peak_rock = smoothstep(12.0, 17.5, h + edge_warp * 14.0) * 0.92;
			float rock_raw = exposed * max(slope_rock, peak_rock);
			float rock_mask = smoothstep(0.18, 0.62, rock_raw + (n_med - 0.5) * 0.16);
			// Warm earthy talus collar where sandstone meets olive meadow
			float talus_ring = smoothstep(0.05, 0.24, rock_raw) * (1.0 - rock_mask);
			meadow_col = mix(meadow_col, vec3(0.54, 0.48, 0.31), talus_ring * 0.65);

			// Tilted sedimentary color layers (cream buff, golden sandstone, warm ochre-tan seams) with fwidth AA
			float s_warp = sin(wp_exact.x * 0.052 + wp_exact.y * 0.031) * 1.15 + cos(wp_exact.x * 0.027 - wp_exact.y * 0.061) * 0.85;
			float s_tilt = wp_exact.x * 0.040 - wp_exact.y * 0.024;
			float strata_p = (h + s_tilt + s_warp) / 2.55;
			float strata_f = fract(strata_p);
			float strata_aa = 1.0 - smoothstep(0.28, 0.65, fwidth(strata_p));
			float layer_id = fract(floor(strata_p) * 0.37);
			vec3 rock_cream = vec3(0.91, 0.80, 0.60);
			vec3 rock_gold = vec3(0.81, 0.67, 0.46);
			vec3 rock_ochre = vec3(0.69, 0.54, 0.36);
			vec3 rock_band = mix(rock_gold, rock_cream, smoothstep(0.15, 0.78, layer_id * 0.65 + (1.0 - strata_f) * 0.35 * strata_aa));
			rock_band = mix(rock_band, rock_ochre, smoothstep(0.58, 0.95, strata_f) * 0.44 * strata_aa);
			col = mix(meadow_col, rock_band, rock_mask);

			// Crisp miniature tactile micro-grain (sand/grass flock)
			float grain_amp = mix(0.068, 0.042, rock_mask);
			col *= 1.0 + ((n_micro - 0.5) * 0.75 + (n_fine - 0.5) * 0.55) * grain_amp;

			// 3. Fortress courtyard compacted earth
			col = mix(col, vec3(0.66, 0.58, 0.42), court * 0.65);

			// 4. Warm dirt roads with natural feathered edges
			if (road_enabled) {
				float path = texture(road_field, (local_m * 2.0 + 1.0) / 130.0).r;
				float d = (1.0 - path) * 3.0 + (n_med - 0.5) * 0.42 + (n_micro - 0.5) * 0.16;
				float blur = max(0.34, pixel_m * 0.65);
				float fill = 1.0 - smoothstep(1.16 - blur, 1.16 + blur, d);
				float rim = 1.0 - smoothstep(1.56 - blur, 1.56 + blur, d);
				float visible = road_opacity * smoothstep(-0.2, 1.2, river_sdf) * (1.0 - court * 0.5);
				vec3 dirt_edge = vec3(0.55, 0.45, 0.30);
				vec3 dirt_fill = vec3(0.69, 0.57, 0.40) * (0.95 + 0.10 * n_micro);
				col = mix(col, dirt_edge, max(0.0, rim - fill) * visible * 0.55);
				col = mix(col, dirt_fill, fill * visible * 0.88);
			}

			// 5. Winter snow support in Diorama mode (clings to flat meadow, lets rock facets breathe)
			if (season_snow > 0.005) {
				float snow_slope = 1.0 - smoothstep(0.35, 0.72, slope);
				float snow_cov = season_snow * snow_slope * smoothstep(0.18, 0.72, n_macro * 0.65 + n_med * 0.35 + smoothstep(6.0, 16.0, h) * 0.22);
				col = mix(col, vec3(0.92, 0.94, 0.96), snow_cov * 0.82);
			}

			// 6. Clean miniature river without heavy ink outline
			vec2 water_wp = mod(paper_m, PAPER_PERIOD_M);
			float sun_align = 0.0;
			if (river_sdf < 4.0) {
				vec2 s_uv = 1.0 / tex_size;
				vec2 sdf_w = vec2(
					textureLod(data_tex_a, halo_uv + vec2(s_uv.x, 0.0), 0.0).g - textureLod(data_tex_a, halo_uv - vec2(s_uv.x, 0.0), 0.0).g,
					textureLod(data_tex_a, halo_uv + vec2(0.0, s_uv.y), 0.0).g - textureLod(data_tex_a, halo_uv - vec2(0.0, s_uv.y), 0.0).g
				);
				float sdf_w_len = length(sdf_w);
				if (sdf_w_len > 1e-4) sun_align = dot(sdf_w / sdf_w_len, normalize(battle_light_dir.xy));
			}
			float sand_rim = (1.0 - smoothstep(0.65, 2.35, river_sdf)) * smoothstep(-0.3 * fw_r, 0.6 * fw_r, river_sdf);
			col = mix(col, vec3(0.76, 0.68, 0.49), sand_rim * sand_visibility * 0.72);
			if (water_mask > 0.001) {
				vec2 profile = sample_bspline_4tap(river_profile_tex, halo_uv, tex_size).rg;
				vec3 water_col = shade_river_water(water_wp, profile, river_sdf, fw_r, pixel_m, sun_align,
					channel_depth, river_hw, flow_dir, sim_time, 0.0, river_direct_sun * (1.0 - battle_night_factor));
				water_col *= water_season_tint;
				if (season_snow > 0.35) {
					float freeze_t = smoothstep(0.35, 0.60, season_snow);
					water_col = mix(water_col, vec3(0.82, 0.89, 0.94), freeze_t * 0.74);
				}
				col = mix(col, water_col, water_mask);
			}
			COLOR = vec4(clamp(col, 0.0, 1.0), 1.0);
		} else {
		float spine = max(baked.g, baked.b * 0.65);
		float aa = max(fwidth(spine), 0.015);
		float fold = 0.0;
		if (h > 7.0 && baked.a > 0.24 && spine + 0.05 + aa > ink_threshold && ink_strength > 0.0) {
			fold = fold_coverage(grad, pixel_m, halo_uv, tex_size, baked.g);
		}
		vec3 paper = mountain_wash(local_m);
		// Fine fibres need a larger world footprint than the blurred wash texture.
		float grain = texture(parchment_wash_tex, paper_m / PAPER_PERIOD_M).r
			- textureLod(parchment_wash_tex, paper_m / PAPER_PERIOD_M, 3.0).r;
		vec2 wet = vec2(clamp(dot(paper - 0.5, vec3(1.2, 1.9, 0.85)), -1.0, 1.0),
			clamp(grain * 19.0, -1.0, 1.0));
		if (land_mask > 0.001) {
			vec2 surface = texture(river_profile_tex, halo_uv).ba;
			float courtyard_distance = surface.y;
			float court = (1.0 - smoothstep(-1.3, 0.25, courtyard_distance)) * land_mask;
			float exposed = (1.0 - court) * smoothstep(0.55, 3.2, river_sdf);
			col = shade_land_relief(base, wash, baked, exposed, slope, grad, paper_m, halo_uv, tex_size, incidence, h, paper, spine, aa, fold, wet, pixel_m);

			if (river_sdf > 0.0 && forest_floor_wash_strength > 0.001) {
				float slope_fit = 1.0 - smoothstep(forest_max_slope * 0.72, forest_max_slope, slope);
				float shade = smoothstep(forest_density_band.x, forest_density_band.y, surface.x * slope_fit)
					* slope_fit * smoothstep(2.4, 5.0, river_sdf);
				vec3 floor_tint = mix(forest_floor_tint, forest_floor_warm_tint, smoothstep(0.18, 0.78, forest_warmth(h)));
				float mottling = paper_noise(paper_m, 44.0, vec2(7.2, 4.1));
				col *= mix(vec3(1.0), floor_tint,
					clamp(shade * mix(0.82, 1.12, mottling) * forest_floor_wash_strength, 0.0, 1.0));
			}

			if (road_enabled) {
				float path = texture(road_field, (local_m * 2.0 + 1.0) / 130.0).r;
				float d = (1.0 - path) * 3.0 + wet.x * 0.28 + wet.y * 0.09 + (wash.y - 0.5) * 0.38;
				float blur = max(0.36, pixel_m * 0.65);
				float fill = 1.0 - smoothstep(1.16 - blur, 1.16 + blur, d);
				float rim = 1.0 - smoothstep(1.53 - blur, 1.53 + blur, d);
				float visible = road_opacity * smoothstep(-0.2, 1.2, river_sdf) * (1.0 - court);
				col *= 1.0 - 0.15 * max(0.0,rim - fill) * visible;
				vec3 pale = road_yellow * (0.98 + 0.045 * wet.x + 0.035 * wet.y - 0.15 * baked.r);
				col = mix(col, pale, fill * visible * (0.81 + wet.x * 0.09));
			}
			float contact = 1.0 - smoothstep(0.2, 3.2, abs(courtyard_distance));
			col = mix(col, vec3(0.847, 0.788, 0.659), court * 0.42);
			col *= 1.0 - court * contact * 0.13;
			if (season_snow > 0.005) {
				// Painterly watercolor winter snow wash: clings to meadows & gentle slopes while letting
				// steep rock, dark cliff ink lines, and worn roads breathe through naturally.
				float snow_slope = 1.0 - smoothstep(0.42, 0.88, slope);
				float snow_noise = clamp(wash.x * 0.55 + paper.x * 0.45 + wet.x * 0.14, 0.0, 1.0);
				float snow_cov = season_snow * snow_slope * smoothstep(0.18, 0.72, snow_noise + smoothstep(6.0, 16.0, h) * 0.25);
				snow_cov *= (1.0 - court * 0.45);
				vec3 snow_lit = vec3(0.945, 0.955, 0.972);
				vec3 snow_shd = vec3(0.765, 0.808, 0.870);
				vec3 snow_col = mix(snow_shd, snow_lit, clamp(ndl_raw * 0.78 + 0.22 - baked.r * 0.30, 0.0, 1.0));
				col = mix(col, snow_col, snow_cov * 0.76);
			}
			if (paper_grain_amp > 0.0005) {
				float coarse_vis = 1.0 - smoothstep(0.27, 0.55, pixel_m);
				float fine_vis = 1.0 - smoothstep(0.13, 0.32, pixel_m);
				float fiber = 0.0;
				if (coarse_vis > 0.001) {
					fiber += (paper_noise(paper_m, 1229.0, vec2(0.0)) - 0.5) * coarse_vis * 0.77;
				}
				if (fine_vis > 0.001) {
					fiber += (paper_noise(paper_m, 2662.0, vec2(31.4, 17.8)) - 0.5) * fine_vis * 0.67;
				}
				col *= 1.0 + fiber * paper_grain_amp;
			}
		}

		// Smooth halo-space SDF normal (eliminates 2x2 pixel screen-derivative banding and Y-junction seams).
		float sun_align = 0.0;
		if (river_sdf < 4.0) {
			vec2 s_uv = 1.0 / tex_size;
			vec2 sdf_w = vec2(
				textureLod(data_tex_a, halo_uv + vec2(s_uv.x, 0.0), 0.0).g - textureLod(data_tex_a, halo_uv - vec2(s_uv.x, 0.0), 0.0).g,
				textureLod(data_tex_a, halo_uv + vec2(0.0, s_uv.y), 0.0).g - textureLod(data_tex_a, halo_uv - vec2(0.0, s_uv.y), 0.0).g
			);
			float sdf_w_len = length(sdf_w);
			if (sdf_w_len > 1e-4) {
				sun_align = dot(sdf_w / sdf_w_len, ink_sun());
			}
		}
		vec2 water_wp = mod(paper_m, PAPER_PERIOD_M);
		float cloud = cloud_light(chunk_origin_m + local_m);
		col = composite_river(col, water_wp, halo_uv, tex_size, river_sdf, fw_r, pixel_m,
			sand_visibility, sun_align, channel_depth, river_hw, flow_dir, ink_water_enabled ? sim_time : TIME, cloud);

		// Day / Dawn / Dusk / Night watercolor atmospheric glaze + subtle cool moonlight highlights.
		float light_balance = clamp(ndl_raw * 0.72 + 0.28 - baked.r * 0.28, 0.0, 1.0);
		vec3 atmo_glaze = mix(battle_atmo_shadow_tint, battle_atmo_tint, light_balance);
		col *= atmo_glaze;
		if (battle_night_factor > 0.01) {
			float moon_glint = (smoothstep(0.60, 0.95, ndl_raw) * (1.0 - baked.r * 0.5) * land_mask + water_mask * 0.35) * battle_night_factor;
			col += vec3(0.055, 0.082, 0.135) * moon_glint;
		}

		COLOR = vec4(clamp(col * cloud, 0.0, 1.0), 1.0);
		}
	}
}
