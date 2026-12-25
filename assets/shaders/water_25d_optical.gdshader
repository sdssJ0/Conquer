shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, diffuse_burley, specular_schlick_ggx;

// Pure Physical Transparent Clear-Blue 3D River Shader (Forward+):
// - ZERO opaque blue paint, ZERO fake EMISSION glow, ZERO SCREEN_TEXTURE double-lighting!
// - Glass-clear transparency (ALPHA 0.14 shallow -> 0.42 deep) with just a subtle cool blue water tint,
//   letting real PBR riverbed pebbles, 3D river rocks & back-lit embankment shadows shine straight through!
// - 512x512 seamless organic FBM+DomainWarp normal maps driven by curved WaterFlowGrid FlowMap
// - Authentic physical DirectionalLight3D sunlight specular highlights (ROUGHNESS=0.06, SPECULAR=0.92):
//   sparkles vividly in direct sun & turns dark/glassy naturally inside cast bank/castle shadows!

uniform sampler2D depth_tex : hint_depth_texture, filter_linear_mipmap, repeat_disable;
uniform sampler2D water_normal_a : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D water_normal_b : hint_normal, filter_linear_mipmap, repeat_enable;

uniform float water_time = 0.0;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform vec3 shallow_tint    : source_color = vec3(0.36, 0.70, 0.84);
uniform vec3 deep_tint       : source_color = vec3(0.08, 0.34, 0.52);
uniform vec3 sky_reflect_col : source_color = vec3(0.55, 0.76, 0.92);
uniform vec3 foam_col        : source_color = vec3(0.92, 0.97, 0.99);
uniform vec3 ice_col         : source_color = vec3(0.76, 0.87, 0.94);

uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

varying vec3 v_world_pos;
varying vec4 v_vcol; // R=simDepthNorm, G=flowX*0.5+0.5, B=flowZ*0.5+0.5, A=fordMask

vec3 _safe_norm(vec3 v, vec3 fallback) {
	float l = length(v);
	return (l > 1e-4) ? (v / l) : fallback;
}

vec3 _sample_organic_normal(vec2 world_xz, vec2 flow, float t) {
	// Dual-phase flow advection along curved WaterFlowGrid with organic FBM normal maps
	float cycle = 3.6;
	float p0 = fract(t / cycle);
	float p1 = fract(t / cycle + 0.5);
	float w = abs(2.0 * p0 - 1.0);

	vec2 dir = flow * 2.4;
	vec2 uv0a = world_xz * 0.085 - dir * p0;
	vec2 uv1a = world_xz * 0.085 - dir * p1 + vec2(0.37, 0.61);
	vec3 na0 = texture(water_normal_a, uv0a).xyz * 2.0 - 1.0;
	vec3 na1 = texture(water_normal_a, uv1a).xyz * 2.0 - 1.0;
	vec3 n_swell = _safe_norm(mix(na0, na1, w), vec3(0.0, 0.0, 1.0));

	// Counter-drifting fine capillary ripples catch crisp dancing sunlight specular glints
	vec2 uv0b = world_xz * 0.24 - dir * 1.45 * p0 + vec2(0.03 * t, -0.025 * t);
	vec2 uv1b = world_xz * 0.24 - dir * 1.45 * p1 + vec2(0.53 - 0.025 * t, 0.29 + 0.03 * t);
	vec3 nb0 = texture(water_normal_b, uv0b).xyz * 2.0 - 1.0;
	vec3 nb1 = texture(water_normal_b, uv1b).xyz * 2.0 - 1.0;
	vec3 n_cap = _safe_norm(mix(nb0, nb1, w), vec3(0.0, 0.0, 1.0));

	vec3 ts = _safe_norm(vec3(n_swell.xy * 0.55 + n_cap.xy * 0.65, 1.0), vec3(0.0, 0.0, 1.0));
	return vec3(ts.x, ts.z, ts.y);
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
		flow = vec2(0.0, 0.45);
		flow_speed = 0.45;
	}
	float ford_mask = clamp(v_vcol.a, 0.0, 1.0);
	float freeze_t = smoothstep(0.38, 0.68, season_snow);

	// 1. Real optical water thickness from DEPTH_TEXTURE (NaN-proof)
	float water_view_z = max(-VERTEX.z, 0.05);
	float bg_view_z = _linear_view_depth(SCREEN_UV, INV_PROJECTION_MATRIX);
	float thickness = clamp(bg_view_z - water_view_z, 0.0, 14.0);

	float shore_feather = smoothstep(0.015, 0.16, thickness);
	if (shore_feather < 0.004) {
		discard;
	}

	// 2. Organic flowing ripple normal (fluid enough to look natural, crisp enough for sparkling sunlight highlights!)
	vec3 n_raw_w = _sample_organic_normal(v_world_pos.xz, flow, water_time * (1.0 - 0.92 * freeze_t));
	float ripple_amt = mix(0.46 + 0.14 * ford_mask, 0.07, freeze_t);
	vec3 n_surf_w = _safe_norm(mix(vec3(0.0, 1.0, 0.0), n_raw_w, ripple_amt), vec3(0.0, 1.0, 0.0));
	vec3 view_n = _safe_norm(mat3(VIEW_MATRIX) * n_surf_w, vec3(0.0, 0.0, 1.0));
	vec3 view_w = _safe_norm(mat3(INV_VIEW_MATRIX) * VIEW, vec3(0.0, 1.0, 0.0));

	// 3. Transparent crystal-clear pale-blue tint + subtle Fresnel sky reflection
	float depth_t = 1.0 - exp(-thickness * 0.60);
	float ndotv = clamp(dot(n_surf_w, view_w), 0.0, 1.0);
	float fresnel = pow(max(1.0 - ndotv, 1e-4), 3.4);

	vec3 water_tint = mix(shallow_tint, deep_tint, smoothstep(0.05, 0.85, depth_t));
	water_tint = mix(water_tint, sky_reflect_col, clamp(fresnel * 0.58, 0.0, 0.48));

	// Crystal-clear transparency so submerged PBR riverbed pebbles & back-lit embankment shadows shine straight through!
	float base_alpha = mix(0.18, 0.48, smoothstep(0.04, 0.86, depth_t));
	base_alpha = mix(base_alpha, 0.18, ford_mask * 0.55);
	base_alpha = clamp(base_alpha + fresnel * 0.22, 0.12, 0.62);

	// 4. Delicate contact shoreline foam & subtle ford riffles
	float foam_tex = texture(water_normal_b, v_world_pos.xz * 0.30 - flow * (water_time * 0.42)).r;
	float shore_foam = (1.0 - smoothstep(0.015, 0.20, thickness)) * smoothstep(0.46, 0.78, foam_tex);
	float ford_foam  = ford_mask * smoothstep(0.64, 0.88, foam_tex) * (0.45 + 0.40 * clamp(flow_speed, 0.0, 1.0));
	float foam_mask  = clamp(shore_foam * 0.68 + ford_foam * 0.45, 0.0, 0.72) * (1.0 - freeze_t * 0.75);

	vec3 col = mix(water_tint, foam_col, foam_mask);
	float alpha = mix(base_alpha, 0.76, foam_mask) * shore_feather;

	// 5. Winter translucent river ice
	if (freeze_t > 0.01) {
		float crack = smoothstep(0.66, 0.86, abs(n_raw_w.x - n_raw_w.z) * 1.8 + foam_tex * 0.45);
		col = mix(col, mix(ice_col, ice_col * 1.15, crack), freeze_t);
		alpha = mix(alpha, 0.78 * shore_feather, freeze_t);
	}

	// 6. 3D Fog of War integration
	if (fog_enabled && fog_rect.z > 0.0) {
		vec2 fog_uv = (v_world_pos.xz - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg;
			float explored_dim = mix(0.26, 0.62, smoothstep(0.05, 0.45, f.g));
			float vis = mix(explored_dim, 1.0, smoothstep(0.15, 0.55, f.r));
			col *= mix(vec3(0.32, 0.35, 0.40), vec3(1.0), vis);
		}
	}

	// Pure physical PBR surface + glossy Clearcoat: vivid dancing sunlight specular glints on sunlit ripples,
	// while automatically turning dark & quiet inside shadows cast by riverbanks & castles!
	NORMAL = view_n;
	ALBEDO = clamp(col, vec3(0.02), vec3(0.95));
	ROUGHNESS = mix(mix(0.05, 0.45, foam_mask), 0.20, freeze_t);
	SPECULAR = mix(mix(0.96, 0.18, foam_mask), 0.56, freeze_t);
	CLEARCOAT = mix(1.0 - foam_mask, 0.35, freeze_t);
	CLEARCOAT_ROUGHNESS = mix(0.04, 0.18, freeze_t);
	METALLIC = 0.0;
	ALPHA = clamp(alpha, 0.0, 0.96);
}
