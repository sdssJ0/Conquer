shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

// True 3D Optical River Shader (Forward+):
// - Separate transparent water surface mesh suspended at WaterSurfaceHalo over carved 3D riverbed
// - Seamless tileable dual-scale normal maps advected along curved WaterFlowGrid (dual-phase FlowMap)
// - Physical Beer-Lambert depth absorption via DEPTH_TEXTURE (crystal-clear shallows/fords -> deep emerald-indigo)
// - Depth-gated SCREEN_TEXTURE refraction (reveals submerged pebbles, sandbars & wading legs without silhouette bleed)
// - Shoreline contact foam, rushing ford whitewater streaks, Fresnel sky reflection & winter ice freeze

uniform sampler2D depth_tex : hint_depth_texture, filter_linear_mipmap, repeat_disable;
uniform sampler2D screen_tex : hint_screen_texture, filter_linear_mipmap, repeat_disable;

uniform sampler2D water_normal_a : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D water_normal_b : hint_normal, filter_linear_mipmap, repeat_enable;

uniform float water_time = 0.0;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform vec3 shallow_tint : source_color = vec3(0.14, 0.48, 0.52);
uniform vec3 deep_tint    : source_color = vec3(0.04, 0.18, 0.30);
uniform vec3 sky_reflect_col : source_color = vec3(0.46, 0.66, 0.84);
uniform vec3 foam_col     : source_color = vec3(0.86, 0.94, 0.95);
uniform vec3 ice_col      : source_color = vec3(0.74, 0.85, 0.93);

uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

varying vec3 v_world_pos;
varying vec4 v_vcol; // R=simDepthNorm, G=flowX*0.5+0.5, B=flowZ*0.5+0.5, A=fordMask

vec3 _sample_flow_normal(vec2 world_xz, vec2 flow, float t) {
	// Dual-phase flow advection prevents UV stretching on long curved channels
	float cycle = 3.2;
	float p0 = fract(t / cycle);
	float p1 = fract(t / cycle + 0.5);
	float w = abs(2.0 * p0 - 1.0);

	vec2 dir = flow * 2.6;
	vec2 uv0a = world_xz * 0.095 - dir * p0;
	vec2 uv1a = world_xz * 0.095 - dir * p1 + vec2(0.37, 0.61);
	vec3 na0 = texture(water_normal_a, uv0a).xyz * 2.0 - 1.0;
	vec3 na1 = texture(water_normal_a, uv1a).xyz * 2.0 - 1.0;
	vec3 n_macro = normalize(mix(na0, na1, w));

	// Counter-drifting fine capillary ripples for crisp sunlit sparkle
	vec2 uv0b = world_xz * 0.24 - dir * 1.45 * p0 + vec2(0.03 * t, -0.02 * t);
	vec2 uv1b = world_xz * 0.24 - dir * 1.45 * p1 + vec2(0.53 - 0.02 * t, 0.29 + 0.03 * t);
	vec3 nb0 = texture(water_normal_b, uv0b).xyz * 2.0 - 1.0;
	vec3 nb1 = texture(water_normal_b, uv1b).xyz * 2.0 - 1.0;
	vec3 n_fine = normalize(mix(nb0, nb1, w));

	// Normal maps are tangent-space (XY tilt, Z up); convert to world-up (X, Z->Y, Y->Z)
	vec3 n_ts = normalize(vec3(n_macro.xy * 0.65 + n_fine.xy * 0.55, 1.0));
	return normalize(vec3(n_ts.x, n_ts.z, n_ts.y));
}

float _linear_view_depth(vec2 uv, mat4 inv_proj) {
	float d = texture(depth_tex, uv).r;
	vec4 vp = inv_proj * vec4(uv * 2.0 - 1.0, d, 1.0);
	return -vp.z / max(vp.w, 1e-5);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_vcol = COLOR;
}

void fragment() {
	float sim_depth_norm = v_vcol.r;
	vec2 flow = (v_vcol.gb * 2.0 - 1.0);
	float flow_speed = length(flow);
	if (flow_speed < 0.05) {
		flow = vec2(0.0, 0.35);
		flow_speed = 0.35;
	}
	float ford_mask = v_vcol.a;
	float freeze_t = smoothstep(0.38, 0.68, season_snow);

	// 1. Real optical depth from scene DEPTH_TEXTURE (distance along view ray from water surface to riverbed)
	float water_view_z = -VERTEX.z;
	float bg_view_z = _linear_view_depth(SCREEN_UV, INV_PROJECTION_MATRIX);
	float optical_thickness = max(0.0, bg_view_z - water_view_z);

	// Soft feather where water sheet meets carved bank dirt (eliminates hard polygon seams!)
	float edge_alpha = smoothstep(0.015, 0.16, optical_thickness);
	if (edge_alpha < 0.004) {
		discard;
	}

	// 2. Animated flow-aligned 3D water normal from tileable normal maps
	vec3 nw = _sample_flow_normal(v_world_pos.xz, flow, water_time * (1.0 - 0.92 * freeze_t));
	float ripple_scale = mix(0.20 + 0.09 * ford_mask, 0.06, freeze_t);
	vec3 n_surf_w = normalize(mix(vec3(0.0, 1.0, 0.0), nw, ripple_scale));

	// 3. Depth-gated underwater refraction (never pulls above-water banks or soldiers into river!)
	vec2 refr_off = n_surf_w.xz * (0.012 * clamp(optical_thickness * 0.85, 0.0, 1.0)) * (1.0 - freeze_t);
	vec2 refr_uv = clamp(SCREEN_UV + refr_off, vec2(0.002), vec2(0.998));
	float refr_bg_z = _linear_view_depth(refr_uv, INV_PROJECTION_MATRIX);
	float refr_thickness = refr_bg_z - water_view_z;
	vec2 final_uv = (refr_thickness > 0.02) ? refr_uv : SCREEN_UV;
	float eff_depth = (refr_thickness > 0.02) ? refr_thickness : optical_thickness;
	vec3 under_col = texture(screen_tex, final_uv).rgb;

	// 4. Physical Beer-Lambert optical absorption (red fades fast -> luminous emerald-teal -> deep sapphire)
	float depth_blend = 1.0 - exp(-eff_depth * 1.15);
	vec3 absorb = exp(-eff_depth * vec3(2.35, 0.72, 0.44));
	vec3 body_col = mix(shallow_tint, deep_tint, smoothstep(0.06, 0.78, depth_blend));
	// Shallow fords stay luminous clear jade-turquoise so crossings read vividly over wet pebbles!
	vec3 ford_col = mix(shallow_tint * vec3(1.18, 1.16, 1.04), vec3(0.30, 0.62, 0.60), 0.35);
	body_col = mix(body_col, ford_col, ford_mask * 0.62);
	vec3 refracted_bed = under_col * mix(vec3(0.82, 0.94, 0.95), absorb, 0.85 * (1.0 - ford_mask * 0.25));
	float clarity = mix(0.56, 0.12, smoothstep(0.04, 0.78, depth_blend));
	clarity = mix(clarity, 0.50, ford_mask * 0.45);
	vec3 water_col = mix(body_col, refracted_bed, clarity);

	// Subtle underwater caustic shimmer on shallow riverbeds & fords
	float caustic = smoothstep(0.58, 0.92, nw.x * 0.5 + nw.z * 0.5 + 0.5)
		* (1.0 - smoothstep(0.22, 1.65, eff_depth)) * (1.0 - freeze_t);
	water_col += vec3(0.11, 0.16, 0.15) * caustic * (0.40 + 0.55 * ford_mask);

	// 5. Fresnel sky reflection (grazing angle reflects current sky; steep view sees clearly into water)
	vec3 view_n = normalize(mat3(VIEW_MATRIX) * n_surf_w);
	float ndotv = clamp(dot(view_n, normalize(VIEW)), 0.0, 1.0);
	float fresnel = mix(0.04, 0.44, pow(1.0 - ndotv, 3.8));
	water_col = mix(water_col, sky_reflect_col, fresnel * (1.0 - 0.35 * freeze_t));

	// 6. Contact shoreline foam & rushing ford riffles
	float foam_noise = texture(water_normal_b, v_world_pos.xz * 0.30 - flow * (water_time * 0.40)).r;
	float shore_foam = (1.0 - smoothstep(0.015, 0.19, eff_depth)) * smoothstep(0.42, 0.76, foam_noise);
	float ford_riffle = ford_mask * smoothstep(0.62, 0.88, foam_noise) * (0.48 + 0.42 * clamp(flow_speed, 0.0, 1.0));
	float foam_mask = clamp(shore_foam * 0.72 + ford_riffle * 0.52, 0.0, 0.80) * (1.0 - freeze_t * 0.7);
	water_col = mix(water_col, foam_col, foam_mask);

	// 7. Winter translucent river ice (soldiers march cleanly over frozen channels)
	if (freeze_t > 0.01) {
		float crack = smoothstep(0.68, 0.86, abs(nw.x - nw.z) * 1.8 + foam_noise * 0.5);
		vec3 frozen = mix(water_col * 0.55 + ice_col * 0.55, ice_col * 1.08, 0.55 + 0.35 * crack);
		water_col = mix(water_col, frozen, freeze_t);
	}

	// 8. 3D Fog of War integration
	if (fog_enabled && fog_rect.z > 0.0) {
		vec2 fog_uv = (v_world_pos.xz - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg;
			float explored_dim = mix(0.26, 0.62, smoothstep(0.05, 0.45, f.g));
			float vis_factor = mix(explored_dim, 1.0, smoothstep(0.15, 0.55, f.r));
			water_col *= mix(vec3(0.32, 0.35, 0.40), vec3(1.0), vis_factor);
		}
	}

	NORMAL = view_n;
	ALBEDO = clamp(water_col, vec3(0.02), vec3(0.95));
	ROUGHNESS = mix(mix(0.21, 0.48, foam_mask), 0.24, freeze_t);
	SPECULAR = mix(mix(0.34, 0.14, foam_mask), 0.44, freeze_t);
	METALLIC = 0.0;
	ALPHA = clamp(edge_alpha * mix(0.95, 0.98, freeze_t), 0.0, 1.0);
}
