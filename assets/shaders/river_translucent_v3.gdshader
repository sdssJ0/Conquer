shader_type spatial;
// Style B: Zelda / Ghibli Stylized Clear-Stream Water (Diorama-Tuned)
// - Luminous shallow aqua -> deep cerulean-teal with soft stylized cel-stepped depth bands
// - Dual counter-scrolling Voronoi cellular caustics dancing on the shallow riverbed & submerged rocks
// - Crisp hand-painted noise-clipped shoreline, boulder & bridge-pier foam rings + mountain-stream rapids
// - Crisp stylized Fresnel sky reflection & sparkling sunlight wave glints
// - Full Depth-Guard refraction, EMISSION/ALBEDO split (zero riverbed double-lighting), winter freeze & 2.5D FoW!
render_mode blend_mix, depth_draw_never, cull_back;

uniform sampler2D SCREEN_TEXTURE : hint_screen_texture, filter_linear_mipmap;
uniform sampler2D DEPTH_TEXTURE  : hint_depth_texture,  filter_nearest;
uniform sampler2D water_normal_a : hint_normal, filter_linear_mipmap, repeat_enable;
uniform bool use_normal_map = true;

// --- Fog of War & Season / Atmosphere ---
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform sampler2D fog_paper   : repeat_enable, filter_linear_mipmap;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform float water_time = 0.0;
uniform float day_light_scale : hint_range(0.08, 1.2) = 1.0;

// --- Style B Zelda / Ghibli Water Palette ---
uniform vec3 shallow_tint    : source_color = vec3(0.36, 0.78, 0.73); // Luminous clear aqua #5CC7BA
uniform vec3 mid_water_col   : source_color = vec3(0.18, 0.56, 0.64); // Vivid Ghibli river teal #2E8FA3
uniform vec3 deep_scatter    : source_color = vec3(0.09, 0.36, 0.48); // Rich deep cerulean #175C7A
uniform vec3 caustic_color   : source_color = vec3(0.76, 0.98, 0.94); // Sunlit aqua caustic web
uniform vec3 absorption_rgb  = vec3(1.22, 0.52, 0.42);                // Strong red absorption -> crystal aqua-blue depth
uniform float depth_scale    : hint_range(0.2, 3.0) = 1.15;

// --- Flow, Ripples & Refraction ---
uniform bool  use_vertex_flow  = true;
uniform vec2  default_flow_dir = vec2(0.0, 1.0);
uniform float flow_speed       : hint_range(0.0, 2.0)  = 0.44;
uniform float ripple_scale     : hint_range(0.05, 1.5) = 0.28;
uniform float ripple_strength  : hint_range(0.0, 0.35) = 0.14;
uniform float refract_strength : hint_range(0.0, 0.02) = 0.0085;

// --- Stylized Hand-Painted Shore & Rock Foam ---
uniform vec3  foam_color       : source_color = vec3(0.95, 0.97, 0.96); // Clean bright Ghibli foam white
uniform float foam_depth_max   : hint_range(0.05, 0.8) = 0.22;
uniform float foam_opacity     : hint_range(0.0, 1.0)  = 0.74;
uniform float shore_fade_depth : hint_range(0.01, 0.2) = 0.045;

// --- Surface Shine & Stylized Sky Fresnel ---
uniform float water_roughness  : hint_range(0.05, 0.6) = 0.13;
uniform float water_specular   : hint_range(0.0, 1.0)  = 0.65;
uniform vec3  sky_haze_color   : source_color = vec3(0.58, 0.82, 0.92);
uniform float fresnel_boost    : hint_range(0.0, 0.6)  = 0.30;

uniform bool is_opengl_depth = false;

varying vec3 v_world_pos;
varying vec2 v_flow_dir;
varying float v_ford_mask;
varying float v_stream_slope;

vec2 hash22(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.xx + p3.yz) * p3.zy);
}

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float smooth_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

// Crisp cellular Voronoi edge caustic pattern (signature Zelda / Ghibli underwater light net!)
float voronoi_caustic(vec2 p) {
	vec2 n = floor(p);
	vec2 f = fract(p);
	float md1 = 8.0;
	float md2 = 8.0;
	for (int j = -1; j <= 1; j++) {
		for (int i = -1; i <= 1; i++) {
			vec2 g = vec2(float(i), float(j));
			vec2 o = hash22(n + g);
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
	return 1.0 - smoothstep(0.0, 0.18, edge);
}

// Translation-invariant dual-phase normal advection (zero bend moire at any world coordinate!)
vec2 sample_flow_slope_tex(vec2 world_xz, vec2 dir, float t) {
	float p0 = fract(t * 0.26);
	float p1 = fract(p0 + 0.5);
	float w  = abs(2.0 * p0 - 1.0);
	vec2 base_uv = world_xz * 0.056;
	vec3 n0 = texture(water_normal_a, base_uv - dir * (p0 * 0.95)).xyz * 2.0 - 1.0;
	vec3 n1 = texture(water_normal_a, base_uv - dir * (p1 * 0.95) + vec2(0.37, 0.61)).xyz * 2.0 - 1.0;
	return mix(n0.xy, n1.xy, w);
}

vec3 reconstruct_world_pos(vec2 uv, float raw_depth, mat4 inv_proj, mat4 inv_view) {
	float d = clamp(raw_depth, 1e-6, 0.999999);
	float ndc_z = is_opengl_depth ? (d * 2.0 - 1.0) : d;
	vec4 clip_pos = vec4(uv * 2.0 - 1.0, ndc_z, 1.0);
	vec4 view_pos = inv_proj * clip_pos;
	float w = (abs(view_pos.w) > 1e-5) ? view_pos.w : 1e-5;
	view_pos.xyz /= w;
	return (inv_view * vec4(view_pos.xyz, 1.0)).xyz;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vec3 wn_geom = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_stream_slope = clamp(length(wn_geom.xz), 0.0, 0.45);
	vec2 raw_flow = use_vertex_flow ? (COLOR.gb * 2.0 - 1.0) : default_flow_dir;
	float fl = length(raw_flow);
	v_flow_dir = (fl > 0.05) ? (raw_flow / fl) : normalize(default_flow_dir + vec2(1e-5, 0.0));
	v_ford_mask = COLOR.a;
}

void fragment() {
	vec2 dir = normalize(v_flow_dir);
	vec2 perp = vec2(-dir.y, dir.x);
	float freeze_t = smoothstep(0.38, 0.68, season_snow);
	float rapids_t = smoothstep(0.024, 0.10, v_stream_slope) * (1.0 - freeze_t);
	float t = water_time * flow_speed * (1.0 - 0.92 * freeze_t) * (1.0 + rapids_t * 1.10);

	float cam_dist = length(CAMERA_POSITION_WORLD - v_world_pos);
	float dist_atten = mix(1.0, 0.34, smoothstep(55.0, 220.0, cam_dist));
	float eff_ripple = ripple_strength * dist_atten * (1.0 - 0.80 * freeze_t) * (1.0 + rapids_t * 0.40);

	// 1. World-space dual-phase stylized wave normal
	vec2 slope = sample_flow_slope_tex(v_world_pos.xz, dir, t) * eff_ripple;
	vec3 world_normal = normalize(vec3(slope.x, 1.0, slope.y));

	// 2. Reconstruct true underwater riverbed / boulder / pier world position
	float raw_depth = texture(DEPTH_TEXTURE, SCREEN_UV).r;
	vec3 bed_world = reconstruct_world_pos(SCREEN_UV, raw_depth, INV_PROJECTION_MATRIX, INV_VIEW_MATRIX);
	float vertical_depth = max(0.0, v_world_pos.y - bed_world.y);

	// 3. Depth-Guard zero-ghost underwater refraction
	float refract_damp = smoothstep(0.0, 0.55, vertical_depth) * (1.0 - freeze_t);
	vec2 refract_uv = clamp(SCREEN_UV + slope * refract_strength * refract_damp, vec2(0.001), vec2(0.999));
	float ref_raw_depth = texture(DEPTH_TEXTURE, refract_uv).r;
	vec3 ref_bed_world = reconstruct_world_pos(refract_uv, ref_raw_depth, INV_PROJECTION_MATRIX, INV_VIEW_MATRIX);

	bool ref_under = ref_bed_world.y < v_world_pos.y;
	vec2 final_uv = ref_under ? refract_uv : SCREEN_UV;
	vec3 final_bed_world = ref_under ? ref_bed_world : bed_world;

	// 4. Ray path length + vertical water depth
	float ray_len = clamp(length(v_world_pos - final_bed_world), 0.0, 12.0) * depth_scale;
	float final_vdepth = max(0.0, v_world_pos.y - final_bed_world.y);

	// 5. Stylized Zelda / Ghibli Depth Color Bands + Beer-Lambert Clear Transmittance
	vec3 transmittance = exp(-absorption_rgb * ray_len);
	vec3 bed_lit_col = texture(SCREEN_TEXTURE, final_uv).rgb;

	// Softly quantized 3-band stylized water depth tone (shallow aqua -> mid teal -> deep cerulean)
	float band_mid  = smoothstep(0.32, 0.52, final_vdepth);
	float band_deep = smoothstep(1.05, 1.48, final_vdepth);
	vec3 water_tint = mix(shallow_tint, mid_water_col, band_mid);
	water_tint = mix(water_tint, deep_scatter, band_deep);

	// Dual counter-scrolling Voronoi cellular caustics dancing on shallow bed, stones & bridge piers!
	float caustic_fade = smoothstep(0.05, 0.24, final_vdepth) * (1.0 - smoothstep(0.90, 2.05, final_vdepth));
	float caustic_dist_fade = 1.0 - smoothstep(130.0, 260.0, cam_dist);
	float c1 = voronoi_caustic(final_bed_world.xz * 0.36 - dir * (t * 0.90));
	float c2 = voronoi_caustic(final_bed_world.xz * 0.50 - dir * (t * 0.50) + perp * (t * 0.24) + vec2(4.7, 2.3));
	float caustic_net = smoothstep(0.50, 0.90, max(c1, c2 * 0.85));
	float sun_caustic = day_light_scale * day_light_scale;
	vec3 caustic_glow = caustic_color * (caustic_net * caustic_fade * caustic_dist_fade * sun_caustic * 0.32 * (1.0 - freeze_t));

	vec3 tinted_bed = bed_lit_col * mix(vec3(1.0), shallow_tint * 1.48, smoothstep(0.04, 0.72, final_vdepth) * 0.42);
	vec3 transmitted_bed = (tinted_bed + caustic_glow) * transmittance;

	// 6. Crisp Stylized Hand-Painted Shore, Boulder, Pier & Rapids Foam (noise-clipped anime edge!)
	float f_noise_a = smooth_noise(v_world_pos.xz * 1.15 - dir * (t * 1.45));
	float f_noise_b = smooth_noise(v_world_pos.xz * 2.35 - dir * (t * 2.10) + vec2(5.1, 3.7));
	float f_noise = f_noise_a * 0.65 + f_noise_b * 0.35;

	// Animated shoreline contour wave ring (signature Zelda/Ghibli moving shore band)
	float shore_zone = 1.0 - smoothstep(0.01, foam_depth_max, final_vdepth);
	float edge_contact = 1.0 - smoothstep(0.01, 0.055, final_vdepth);
	float ring_wave = 0.5 + 0.5 * sin(final_vdepth * 24.0 - water_time * 2.8 + f_noise_a * 2.8);
	float stylized_shore = smoothstep(0.50, 0.62, shore_zone * (0.46 + 0.54 * ring_wave) + (f_noise - 0.5) * 0.40);
	float contact_rim = smoothstep(0.42, 0.62, edge_contact + (f_noise - 0.5) * 0.26);
	// Suppress broad shore wash slightly on narrow steep mountain streams so turquoise water shines between foam streaks
	float shore_atten = 1.0 - rapids_t * 0.45;

	// Translation-invariant flowing whitewater wisps on steep downhill mountain rapids (zero bend-arc distortion!)
	float rp0 = fract(t * 0.52);
	float rp1 = fract(rp0 + 0.5);
	float rw  = abs(2.0 * rp0 - 1.0);
	float rf0 = smooth_noise(v_world_pos.xz * 0.82 - dir * (rp0 * 2.6));
	float rf1 = smooth_noise(v_world_pos.xz * 0.82 - dir * (rp1 * 2.6) + vec2(9.3, 4.7));
	float rapid_n = mix(rf0, rf1, rw);
	float rapid_foam = rapids_t * smoothstep(0.62, 0.78, rapid_n) * 0.48;
	float ford_foam = v_ford_mask * smoothstep(0.68, 0.80, f_noise) * 0.20;

	float foam_mask = clamp(max(max(stylized_shore * foam_opacity * shore_atten, contact_rim * 0.72 * shore_atten), max(rapid_foam, ford_foam)), 0.0, 0.78);
	foam_mask *= smoothstep(0.0, 0.025, vertical_depth) * (1.0 - freeze_t * 0.78);

	// 7. Crisp Stylized Two-Tone Sky Fresnel Reflection & Sunlit Wave-Crest Sparkles
	vec3 view_dir_world = normalize(CAMERA_POSITION_WORLD - v_world_pos);
	float ndotv = clamp(dot(world_normal, view_dir_world), 0.0, 1.0);
	float raw_fres = pow(max(1.0 - ndotv, 1e-4), 2.5);
	// Softly stepped anime sky sheen band
	float fresnel = mix(raw_fres, smoothstep(0.18, 0.42, raw_fres), 0.45) * fresnel_boost * smoothstep(0.04, 0.35, final_vdepth);

	// Subtle crisp stylized wave-crest glint
	float glint_n = smooth_noise(v_world_pos.xz * 1.45 - dir * (t * 2.2) + slope * 4.5);
	float wave_glint = smoothstep(0.79, 0.88, glint_n) * dist_atten * day_light_scale * 0.28 * (1.0 - foam_mask) * (1.0 - freeze_t);

	// 8. Energy-Conserving Channel Split:
	//    Transmitted riverbed + caustics + stylized sky gleam -> EMISSION (prevents riverbed double-shadowing!)
	//    Water volume teal color + crisp white foam -> ALBEDO (receives true 3D sunlight, bridge & cliff shadows!)
	vec3 water_body_weight = (vec3(1.0) - transmittance) * (1.0 - foam_mask);
	vec3 out_albedo = water_tint * water_body_weight + foam_color * foam_mask;
	vec3 out_emission = transmitted_bed * (1.0 - foam_mask) * (1.0 - fresnel * 0.72)
	                  + (sky_haze_color * day_light_scale) * fresnel * (1.0 - foam_mask)
	                  + vec3(0.95, 0.98, 1.0) * wave_glint;

	// Winter frozen stream
	if (freeze_t > 0.01) {
		vec3 ice_col = vec3(0.72, 0.84, 0.88);
		out_albedo = mix(out_albedo, ice_col, freeze_t * 0.82);
		out_emission *= (1.0 - freeze_t * 0.72);
	}

	// 9. Exact 2.5D Fog of War integration (f.r = explored, f.g = live sight)
	float fog_spec_scale = 1.0;
	if (fog_enabled) {
		vec2 f = vec2(0.0);
		if (fog_rect.z > 0.0 && fog_rect.w > 0.0) {
			vec2 fog_uv = (v_world_pos.xz - fog_rect.xy) / fog_rect.zw;
			if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
				f = texture(fog_texture, clamp(fog_uv, vec2(0.005), vec2(0.995))).rg;
			}
		}
		float wash = textureLod(fog_paper, v_world_pos.xz / 156.0, 1.0).r - 0.885;
		float fibre = textureLod(fog_paper, v_world_pos.xz / 48.0, 0.0).r - 0.885;
		float seen = smoothstep(0.08, 0.24, f.g);
		float clear_vis = smoothstep(0.32, 0.56, f.g);
		float raw_rev = max(f.r, smoothstep(0.015, 0.21, f.g));
		float reveal = smoothstep(0.02, 0.96, raw_rev + (wash + fibre) * raw_rev * (1.0 - raw_rev) * 2.4);

		float dim = mix(mix(0.42, 0.68, seen), 1.0, clear_vis);
		vec3 shroud_col = max(vec3(0.115, 0.095, 0.076) + vec3(wash * 0.28 + fibre * 0.16), vec3(0.03));
		out_albedo *= dim * reveal;
		out_emission = out_emission * (dim * reveal) + shroud_col * (1.0 - reveal);
		fog_spec_scale = reveal * clear_vis;
	}

	ALBEDO = clamp(out_albedo, vec3(0.0), vec3(0.98));
	EMISSION = clamp(out_emission, vec3(0.0), vec3(1.5));
	NORMAL = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);
	ROUGHNESS = mix(mix(water_roughness, 0.82, foam_mask), 0.30, freeze_t);
	SPECULAR  = mix(mix(water_specular, 0.08, foam_mask), 0.48, freeze_t) * fog_spec_scale;
	METALLIC  = 0.0;

	ALPHA = smoothstep(0.0, shore_fade_depth, vertical_depth);
}
