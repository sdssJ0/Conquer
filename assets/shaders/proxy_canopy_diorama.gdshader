shader_type spatial;
render_mode diffuse_burley, specular_disabled;

// Faceted miniature diorama tree crowns (multi-lobe broadleaf, tiered pines & meadow shrubs)
// with gentle world-space breeze sway and seasonal Spring/Summer/Autumn/Winter palette.

uniform float facet_strength : hint_range(0.0, 1.0) = 0.76;
uniform float wind_time = 0.0;
uniform float wind_strength : hint_range(0.0, 0.35) = 0.11;
uniform vec3 season_tint = vec3(1.0, 1.0, 1.0);
uniform float season_autumn : hint_range(0.0, 1.0) = 0.0;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform float is_conifer : hint_range(0.0, 1.0) = 0.0;

varying vec3 v_local_pos;
varying vec4 v_inst_col;

void vertex() {
	v_local_pos = VERTEX;
	v_inst_col = COLOR;

	// Gentle coherent wind breeze in world XZ, anchored near base & swaying softly near crown apex.
	vec3 world_origin = (MODEL_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
	float h_weight = clamp((VERTEX.y + 0.55) * 0.65, 0.0, 1.35);
	h_weight *= h_weight;
	float phase = wind_time * 1.45 + world_origin.x * 0.14 + world_origin.z * 0.11;
	float gust = sin(phase) * 0.70 + sin(phase * 2.13 + world_origin.z * 0.09) * 0.30;
	float cross_sway = cos(phase * 0.87 - world_origin.x * 0.12) * 0.45;
	vec3 sway_world = vec3(gust, 0.0, cross_sway) * (wind_strength * h_weight);
	// Transform world sway delta back into local mesh space (handles arbitrary tree yaw/scale cleanly)
	mat3 inv_basis = inverse(mat3(MODEL_MATRIX));
	VERTEX += inv_basis * sway_world;
}

void fragment() {
	// Crisp low-poly miniature facets blended gently with spherical/conical smoothness.
	vec3 n_smooth_v = normalize(NORMAL);
	vec3 raw_flat = cross(dFdx(VERTEX), dFdy(VERTEX));
	float flat_len = length(raw_flat);
	vec3 n_flat_v = flat_len > 1e-6 ? (raw_flat / flat_len) : n_smooth_v;
	if (dot(n_flat_v, n_smooth_v) < 0.0) {
		n_flat_v = -n_flat_v;
	}
	NORMAL = normalize(mix(n_smooth_v, n_flat_v, facet_strength));

	// Crown height self-occlusion + subtle lobe-tip sunlit dapple.
	float crown_h = clamp(v_local_pos.y * 0.52 + 0.48, 0.0, 1.0);
	float lobe_rim = clamp(length(v_local_pos.xz) * 0.55, 0.0, 0.5);
	vec3 col = v_inst_col.rgb * mix(0.64, 1.09, smoothstep(0.04, 0.90, crown_h + lobe_rim * 0.16));

	if (season_autumn > 0.01 && is_conifer < 0.5) {
		float tone = v_inst_col.a; // per-tree deterministic [0..1]
		vec3 aut_ochre = vec3(0.62, 0.46, 0.19);
		vec3 aut_russet = vec3(0.52, 0.27, 0.14);
		vec3 aut = mix(aut_ochre, aut_russet, smoothstep(0.30, 0.80, tone));
		float decid = smoothstep(0.16, 0.44, tone);
		col = mix(col, aut, season_autumn * decid * 0.85);
	}
	if (season_snow > 0.01) {
		float cap = smoothstep(0.38, 0.82, crown_h);
		col = mix(col, vec3(0.90, 0.93, 0.96), season_snow * cap * mix(0.72, 0.84, is_conifer));
	}

	ALBEDO = clamp(col * season_tint, vec3(0.05), vec3(0.96));
	ROUGHNESS = 0.92;
	METALLIC = 0.0;
}
