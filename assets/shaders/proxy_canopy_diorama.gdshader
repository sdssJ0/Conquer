shader_type spatial;
render_mode diffuse_burley, specular_disabled;

uniform float facet_strength : hint_range(0.0, 1.0) = 0.72;
uniform vec3 season_tint = vec3(1.0, 1.0, 1.0);
uniform float season_autumn : hint_range(0.0, 1.0) = 0.0;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;

varying vec3 v_local_pos;
varying vec4 v_inst_col;

void vertex() {
	v_local_pos = VERTEX;
	v_inst_col = COLOR;
}

void fragment() {
	// Crisp low-poly miniature tree ball facets blended gently with spherical smoothness.
	vec3 n_smooth_v = normalize(NORMAL);
	vec3 raw_flat = cross(dFdx(VERTEX), dFdy(VERTEX));
	float flat_len = length(raw_flat);
	vec3 n_flat_v = flat_len > 1e-6 ? (raw_flat / flat_len) : n_smooth_v;
	if (dot(n_flat_v, n_smooth_v) < 0.0) {
		n_flat_v = -n_flat_v;
	}
	NORMAL = normalize(mix(n_smooth_v, n_flat_v, facet_strength));

	// Crown height self-occlusion: sunlit lush olive top, deeper moss underside.
	float crown_h = clamp(v_local_pos.y * 0.5 + 0.5, 0.0, 1.0);
	vec3 col = v_inst_col.rgb * mix(0.68, 1.06, smoothstep(0.05, 0.88, crown_h));

	if (season_autumn > 0.01) {
		float tone = v_inst_col.a; // per-tree deterministic [0..1]
		vec3 aut_ochre = vec3(0.64, 0.48, 0.20);
		vec3 aut_russet = vec3(0.54, 0.28, 0.14);
		vec3 aut = mix(aut_ochre, aut_russet, smoothstep(0.30, 0.80, tone));
		float decid = smoothstep(0.18, 0.45, tone);
		col = mix(col, aut, season_autumn * decid * 0.85);
	}
	if (season_snow > 0.01) {
		float cap = smoothstep(0.42, 0.85, crown_h);
		col = mix(col, vec3(0.90, 0.93, 0.96), season_snow * cap * 0.72);
	}

	ALBEDO = clamp(col * season_tint, vec3(0.05), vec3(0.96));
	ROUGHNESS = 0.92;
	METALLIC = 0.0;
}
