shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

// Crystal-Clear Sparkling 3D Optical River Shader (Forward+):
// - Physically separates ALREADY-LIT refracted SCREEN_TEXTURE riverbed (via EMISSION, zero double-lighting!)
//   from sunlit water-volume scattering, shoreline foam & sky reflection (via ALBEDO)
// - Crisp isolated pinpoint diamond sun sparkles ("波光粼粼") with zero milky glare washout
// - Visible submerged riverbed pebbles, 3D river boulders, dancing caustics & real cast shadows

uniform sampler2D depth_tex : hint_depth_texture, filter_linear_mipmap, repeat_disable;
uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap, repeat_disable;

uniform sampler2D water_normal_a : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D water_normal_b : hint_normal, filter_linear_mipmap, repeat_enable;

uniform float water_time = 0.0;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform vec3 sun_dir_world = vec3(0.45, 0.78, 0.42);
uniform vec3 sun_glint_col : source_color = vec3(1.0, 0.96, 0.84);
uniform float sun_glint_energy = 1.0;

uniform vec3 shallow_tint : source_color = vec3(0.10, 0.48, 0.52);
uniform vec3 deep_tint    : source_color = vec3(0.03, 0.16, 0.28);
uniform vec3 sky_reflect_col : source_color = vec3(0.36, 0.60, 0.80);
uniform vec3 foam_col     : source_color = vec3(0.90, 0.96, 0.97);
uniform vec3 ice_col      : source_color = vec3(0.74, 0.86, 0.94);

uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

varying vec3 v_world_pos;
varying vec4 v_vcol; // R=simDepthNorm, G=flowX*0.5+0.5, B=flowZ*0.5+0.5, A=fordMask

vec3 _safe_norm(vec3 v, vec3 fallback) {
	float l = length(v);
	return (l > 1e-4) ? (v / l) : fallback;
}

void _sample_flow_normals(vec2 world_xz, vec2 flow, float t, out vec3 out_macro, out vec3 out_sparkle) {
	float cycle = 3.0;
	float p0 = fract(t / cycle);
	float p1 = fract(t / cycle + 0.5);
	float w = abs(2.0 * p0 - 1.0);

	vec2 dir = flow * 2.8;
	vec2 uv0a = world_xz * 0.11 - dir * p0;
	vec2 uv1a = world_xz * 0.11 - dir * p1 + vec2(0.37, 0.61);
	vec3 na0 = texture(water_normal_a, uv0a).xyz * 2.0 - 1.0;
	vec3 na1 = texture(water_normal_a, uv1a).xyz * 2.0 - 1.0;
	vec3 n_m = _safe_norm(mix(na0, na1, w), vec3(0.0, 0.0, 1.0));

	vec2 uv0b = world_xz * 0.34 - dir * 1.55 * p0 + vec2(0.04 * t, -0.03 * t);
	vec2 uv1b = world_xz * 0.34 - dir * 1.55 * p1 + vec2(0.53 - 0.03 * t, 0.29 + 0.04 * t);
	vec3 nb0 = texture(water_normal_b, uv0b).xyz * 2.0 - 1.0;
	vec3 nb1 = texture(water_normal_b, uv1b).xyz * 2.0 - 1.0;
	vec3 n_f = _safe_norm(mix(nb0, nb1, w), vec3(0.0, 0.0, 1.0));

	// High-frequency crisp capillary facets for isolated diamond sun sparkles
	vec2 uv_c = world_xz * 0.82 + vec2(-0.09 * t, 0.07 * t) - dir * 0.55 * p0;
	vec3 nc = texture(water_normal_b, uv_c).xyz * 2.0 - 1.0;

	vec3 ts_m = _safe_norm(vec3(n_m.xy * 0.58 + n_f.xy * 0.42, 1.0), vec3(0.0, 0.0, 1.0));
	vec3 ts_s = _safe_norm(vec3(n_f.xy * 0.70 + nc.xy * 0.95, 0.78), vec3(0.0, 0.0, 1.0));
	out_macro   = vec3(ts_m.x, ts_m.z, ts_m.y);
	out_sparkle = vec3(ts_s.x, ts_s.z, ts_s.y);
}

float _linear_view_depth(vec2 uv, mat4 inv_proj) {
	float d = clamp(texture(depth_tex, uv).r, 1e-5, 0.99999);
	vec4 vp = inv_proj * vec4(uv * 2.0 - 1.0, d, 1.0);
	float w = (abs(vp.w) > 1e-5) ? vp.w : 1e-5;
	return clamp(-vp.z / w, 0.0, 2000.0);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_vcol = COLOR;
}

void fragment() {
	vec2 flow = (v_vcol.gb * 2.0 - 1.0);
	float flow_speed = length(flow);
	if (flow_speed < 0.05) {
		flow = vec2(0.0, 0.42);
		flow_speed = 0.42;
	}
	float ford_mask = clamp(v_vcol.a, 0.0, 1.0);
	float freeze_t = smoothstep(0.38, 0.68, season_snow);

	// 1. Safe optical depth along camera ray (NaN-proof)
	float water_view_z = max(-VERTEX.z, 0.05);
	float bg_view_z = _linear_view_depth(SCREEN_UV, INV_PROJECTION_MATRIX);
	float optical_thickness = clamp(bg_view_z - water_view_z, 0.0, 16.0);

	float edge_alpha = smoothstep(0.02, 0.18, optical_thickness);
	if (edge_alpha < 0.005) {
		discard;
	}

	// 2. Dual-layer normal maps for refraction + pinpoint diamond sparkles
	vec3 n_macro_w, n_sparkle_w;
	_sample_flow_normals(v_world_pos.xz, flow, water_time * (1.0 - 0.92 * freeze_t), n_macro_w, n_sparkle_w);
	float ripple_amt = mix(0.24 + 0.12 * ford_mask, 0.06, freeze_t);
	vec3 n_surf_w = _safe_norm(mix(vec3(0.0, 1.0, 0.0), n_macro_w, ripple_amt), vec3(0.0, 1.0, 0.0));

	// 3. Depth-gated underwater refraction of ALREADY-LIT riverbed, stones & shadows
	vec2 refr_off = n_surf_w.xz * (0.020 * clamp(optical_thickness * 0.75, 0.0, 1.0)) * (1.0 - freeze_t);
	vec2 refr_uv = clamp(SCREEN_UV + refr_off, vec2(0.002), vec2(0.998));
	float refr_bg_z = _linear_view_depth(refr_uv, INV_PROJECTION_MATRIX);
	float refr_thickness = refr_bg_z - water_view_z;
	vec2 final_uv = (refr_thickness > 0.03) ? refr_uv : SCREEN_UV;
	float eff_depth = clamp((refr_thickness > 0.03) ? refr_thickness : optical_thickness, 0.0, 14.0);
	vec3 under_lit = clamp(texture(screen_tex, final_uv).rgb, vec3(0.0), vec3(1.5));

	// 4. Physical Beer-Lambert Absorption on ALREADY-LIT riverbed (ZERO double-lighting!)
	//    Shallow water & fords transmit 72-86% crystal-clear pebbles/boulders; deep pool absorbs to rich emerald-blue
	float depth_blend = 1.0 - exp(-eff_depth * 0.65);
	vec3 beer_tint = exp(-eff_depth * vec3(1.05, 0.34, 0.20));
	float transmit = mix(0.84, 0.34, smoothstep(0.04, 0.88, depth_blend));
	transmit = mix(transmit, 0.84, ford_mask * 0.50) * (1.0 - freeze_t * 0.68);
	vec3 transmitted_bed = under_lit * beer_tint * transmit;

	// Dancing bright sun-caustic ribbons directly over the submerged riverbed
	vec2 c_uv1 = v_world_pos.xz * 0.36 - flow * (water_time * 0.44);
	vec2 c_uv2 = v_world_pos.xz * 0.48 + flow.yx * (water_time * 0.30);
	float c1 = texture(water_normal_a, c_uv1).r;
	float c2 = texture(water_normal_b, c_uv2).g;
	float caustic_net = smoothstep(0.62, 0.90, 1.0 - abs(c1 - c2) * 2.1);
	float caustic_vis = (1.0 - smoothstep(0.25, 2.6, eff_depth)) * (1.0 - freeze_t) * clamp(sun_glint_energy, 0.12, 1.15);
	transmitted_bed += vec3(0.12, 0.20, 0.19) * caustic_net * caustic_vis * (0.45 + 0.55 * ford_mask);

	// 5. Lit water-volume body color + Fresnel sky sheen + lacy shoreline/ford foam (placed in ALBEDO -> receives 3D shadows!)
	vec3 view_n = _safe_norm(mat3(VIEW_MATRIX) * n_surf_w, vec3(0.0, 0.0, 1.0));
	vec3 view_w = _safe_norm(mat3(INV_VIEW_MATRIX) * VIEW, vec3(0.0, 1.0, 0.0));
	float ndotv = clamp(dot(n_surf_w, view_w), 0.0, 1.0);
	float fresnel = mix(0.04, 0.34, pow(max(1.0 - ndotv, 1e-4), 4.2));

	vec3 body_col = mix(shallow_tint, deep_tint, smoothstep(0.06, 0.84, depth_blend));
	body_col = mix(body_col, sky_reflect_col, fresnel * (1.0 - 0.35 * freeze_t));

	float foam_tex = texture(water_normal_b, v_world_pos.xz * 0.36 - flow * (water_time * 0.48)).r;
	float shore_line = (1.0 - smoothstep(0.02, 0.22, eff_depth)) * smoothstep(0.42, 0.74, foam_tex);
	float ford_riffle = ford_mask * smoothstep(0.58, 0.85, foam_tex) * (0.50 + 0.42 * clamp(flow_speed, 0.0, 1.0));
	float foam_mask = clamp(shore_line * 0.76 + ford_riffle * 0.54, 0.0, 0.82) * (1.0 - freeze_t * 0.72);

	vec3 lit_surface = body_col * (1.0 - transmit * 0.78);
	lit_surface = mix(lit_surface, foam_col, foam_mask);

	// 6. Crisp Isolated Pinpoint Sun Sparkles ("波光粼粼" — twinkling tiny diamond glints, NEVER a white glare sheet!)
	vec3 sun_w = _safe_norm(sun_dir_world, vec3(0.4, 0.8, 0.4));
	vec3 half_w = _safe_norm(sun_w + view_w, vec3(0.0, 1.0, 0.0));
	float ndh_spark = clamp(dot(n_sparkle_w, half_w), 0.0, 1.0);
	float sparkle_cell1 = texture(water_normal_b, v_world_pos.xz * 0.92 - flow * (water_time * 0.70)).r;
	float sparkle_cell2 = texture(water_normal_a, v_world_pos.xz * 1.35 + flow.yx * (water_time * 0.45)).g;
	float sparkle_gate = smoothstep(0.60, 0.84, sparkle_cell1 * 0.55 + sparkle_cell2 * 0.45);
	float diamond_glint = pow(max(ndh_spark, 1e-4), 190.0) * sparkle_gate * 3.2 * sun_glint_energy * (1.0 - freeze_t * 0.85);
	// Secondary gentle cross-wave twinkle so sparkles appear across the entire sunlit river, not just one narrow spot
	float wave_crest = smoothstep(0.68, 0.92, n_sparkle_w.x * 0.5 + n_sparkle_w.z * 0.5 + 0.5) * sparkle_gate;
	float micro_twinkle = wave_crest * 0.55 * sun_glint_energy * (1.0 - freeze_t * 0.85);

	// 7. Winter translucent river ice
	if (freeze_t > 0.01) {
		float crack = smoothstep(0.68, 0.86, abs(n_macro_w.x - n_macro_w.z) * 1.8 + foam_tex * 0.5);
		vec3 frozen_surf = mix(ice_col * 0.85, ice_col * 1.12, 0.45 + 0.40 * crack);
		lit_surface = mix(lit_surface, frozen_surf, freeze_t);
	}

	// 8. 3D Fog of War integration
	float fow_vis = 1.0;
	if (fog_enabled && fog_rect.z > 0.0) {
		vec2 fog_uv = (v_world_pos.xz - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg;
			float explored_dim = mix(0.26, 0.62, smoothstep(0.05, 0.45, f.g));
			fow_vis = mix(explored_dim, 1.0, smoothstep(0.15, 0.55, f.r));
			lit_surface *= mix(vec3(0.32, 0.35, 0.40), vec3(1.0), fow_vis);
			transmitted_bed *= mix(vec3(0.32, 0.35, 0.40), vec3(1.0), fow_vis);
		}
	}

	NORMAL = view_n;
	ALBEDO = clamp(lit_surface, vec3(0.01), vec3(0.95));
	EMISSION = clamp(transmitted_bed * (1.0 - foam_mask * 0.72) + sun_glint_col * clamp(diamond_glint + micro_twinkle, 0.0, 2.2) * fow_vis * (1.0 - foam_mask * 0.6), vec3(0.0), vec3(2.4));
	ROUGHNESS = mix(mix(0.36, 0.58, foam_mask), 0.24, freeze_t);
	SPECULAR = mix(mix(0.12, 0.06, foam_mask), 0.32, freeze_t);
	METALLIC = 0.0;
	ALPHA = clamp(edge_alpha * mix(0.96, 0.98, freeze_t), 0.0, 1.0);
}
