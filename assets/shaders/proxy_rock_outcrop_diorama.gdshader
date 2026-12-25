shader_type spatial;
render_mode cull_back, diffuse_burley, specular_disabled;

// True 3D Sculpted Low-Poly Faceted Rock Outcrop Shader (LayerTerrain).
// Renders on top of the smooth grass terrain mesh via hardware depth-test + SSAO:
//   - Hard geometric flat facet normals per irregular jittered-hex rock polygon (4-6m span)
//   - Bold warm-sunlit vs cool-cobalt-shadowed planar rock faces matching miniature concept art
//   - Subtle tactile stone micro-grain, per-facet tone variance, ridge drybrush & crevice depth

uniform float facet_var_amp     : hint_range(0.0, 0.25) = 0.11;
uniform float drybrush_lift     : hint_range(0.0, 0.35) = 0.20;
uniform float crevice_darken    : hint_range(0.0, 0.45) = 0.24;
uniform float riser_shade       : hint_range(0.0, 0.45) = 0.24;
uniform float micro_grain_amp   : hint_range(0.0, 0.12) = 0.04;
uniform float micro_bump_amp    : hint_range(0.0, 0.18) = 0.035;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_vcol; // R=facetVar [0..1], G=convexRidge [0..1], B=cavityAO, A=rockStrength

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
	// Crisp true geometric flat normal per rock polygon (with minimal grain so big planes read cleanly!)
	vec3 n_w = normalize(v_world_normal);
	vec3 p_grain = v_world_pos * vec3(0.55, 0.95, 0.55);
	float g0 = _noise3(p_grain);
	float gx = _noise3(p_grain + vec3(0.25, 0.0, 0.0)) - g0;
	float gy = _noise3(p_grain + vec3(0.0, 0.25, 0.0)) - g0;
	float gz = _noise3(p_grain + vec3(0.0, 0.0, 0.25)) - g0;
	n_w = normalize(n_w - vec3(gx, gy * 1.2, gz) * micro_bump_amp);
	NORMAL = normalize(mat3(VIEW_MATRIX) * n_w);

	float facet_var = v_vcol.r; // [0..1] per-triangle tone shift
	float curv      = v_vcol.g; // >0.5 convex ridge/shelf lip, <0.5 concave gully/riser foot
	float ao        = v_vcol.b;

	float ridge = smoothstep(0.52, 0.84, curv);
	float gully = 1.0 - smoothstep(0.18, 0.48, curv);
	// Crisp sculptural separation between flat sunlit rock shelves (n_w.y ~ 1) and steep chiseled cliff walls!
	float steep_face = smoothstep(0.16, 0.62, 1.0 - max(n_w.y, 0.0));

	float val = ao * 0.94;
	val += (facet_var - 0.5) * 2.0 * facet_var_amp;
	val += ridge * drybrush_lift;
	val -= gully * crevice_darken;
	val -= steep_face * riser_shade;
	val += (g0 - 0.5) * 2.0 * micro_grain_amp;

	ALBEDO = vec3(clamp(val, 0.44, 1.08));
	ROUGHNESS = 0.96;
	METALLIC = 0.0;
}
