shader_type spatial;
render_mode cull_disabled, diffuse_burley, specular_disabled;

uniform float facet_hardness      : hint_range(0.0, 1.0) = 0.90; // Crisp knife-cut rock facets (meadow stays 0.0)
uniform float micro_strata_bump   : hint_range(0.0, 0.4) = 0.14; // 3D world-space sedimentary micro-strata bump
uniform float edge_drybrush_lift  : hint_range(0.0, 0.25) = 0.11; // Miniature convex ridge drybrush lift
uniform float crevice_darken      : hint_range(0.0, 0.35) = 0.19; // Crevice & terrace-base darkening

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_vcol;

float _hash31(vec3 p) {
	p = fract(p * 0.1031);
	p += dot(p, p.yzx + 33.33);
	return fract((p.x + p.y) * p.z);
}

float _noise3(vec3 x) {
	vec3 i = floor(x);
	vec3 f = fract(x);
	f = f * f * (3.0 - 2.0 * f);
	float n000 = _hash31(i + vec3(0.0, 0.0, 0.0));
	float n100 = _hash31(i + vec3(1.0, 0.0, 0.0));
	float n010 = _hash31(i + vec3(0.0, 1.0, 0.0));
	float n110 = _hash31(i + vec3(1.0, 1.0, 0.0));
	float n001 = _hash31(i + vec3(0.0, 0.0, 1.0));
	float n101 = _hash31(i + vec3(1.0, 0.0, 1.0));
	float n011 = _hash31(i + vec3(0.0, 1.0, 1.0));
	float n111 = _hash31(i + vec3(1.0, 1.0, 1.0));
	return mix(
		mix(mix(n000, n100, f.x), mix(n010, n110, f.x), f.y),
		mix(mix(n001, n101, f.x), mix(n011, n111, f.x), f.y),
		f.z
	);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_vcol = COLOR;
}

void fragment() {
	float rock_mask = v_vcol.r;
	float curv      = v_vcol.g; // 0.5 neutral, >0.5 convex ridge, <0.5 concave crevice
	float ao        = v_vcol.b;
	float strata_f  = v_vcol.a;

	// 1. Smooth normals on meadow grass, crisp knife-cut dFdx/dFdy flat facets on rocky slopes.
	vec3 n_smooth_v = normalize(NORMAL);
	vec3 raw_flat = cross(dFdx(VERTEX), dFdy(VERTEX));
	float flat_len = length(raw_flat);
	vec3 n_flat_v = flat_len > 1e-6 ? (raw_flat / flat_len) : n_smooth_v;
	if (dot(n_flat_v, n_smooth_v) < 0.0) {
		n_flat_v = -n_flat_v;
	}
	vec3 n_mixed_v = normalize(mix(n_smooth_v, n_flat_v, rock_mask * facet_hardness));

	// 2. Subtle 3D world-space sedimentary strata micro-bump on rock faces (zero UV stretching).
	if (rock_mask > 0.02) {
		vec3 n_world = normalize(mat3(INV_VIEW_MATRIX) * n_mixed_v);
		vec3 p_s = vec3(v_world_pos.x * 0.22, v_world_pos.y * 0.78, v_world_pos.z * 0.22);
		float n0 = _noise3(p_s);
		float nx = _noise3(p_s + vec3(0.18, 0.0, 0.0)) - n0;
		float ny = _noise3(p_s + vec3(0.0, 0.18, 0.0)) - n0;
		float nz = _noise3(p_s + vec3(0.0, 0.0, 0.18)) - n0;
		vec3 bump_w = vec3(nx, ny * 1.45, nz) * micro_strata_bump * rock_mask;
		n_world = normalize(n_world - bump_w);
		n_mixed_v = normalize(mat3(VIEW_MATRIX) * n_world);
	}

	NORMAL = n_mixed_v;

	// 3. Neutral-white lighting proxy albedo (<= 1.0 physical cap for clean AgX tonemapping)
	//    with miniature drybrush ridge lift and terrace-crevice darkening.
	float drybrush = smoothstep(0.54, 0.86, curv) * rock_mask;
	float ledge_rim = smoothstep(0.76, 0.96, strata_f) * rock_mask * 0.48;
	float crevice = (1.0 - smoothstep(0.15, 0.46, curv)) * rock_mask;

	float base_val = ao * 0.92;
	base_val += (drybrush + ledge_rim) * edge_drybrush_lift;
	base_val -= crevice * crevice_darken;

	ALBEDO = vec3(clamp(base_val, 0.56, 0.99));
	ROUGHNESS = 0.96;
	METALLIC = 0.0;
}
