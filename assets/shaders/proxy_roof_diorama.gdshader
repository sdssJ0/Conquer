shader_type spatial;
render_mode diffuse_burley, specular_disabled;

// Procedural terracotta / clay roof tile shader for miniature diorama roofs.
// Uses local roof coordinates so rotated houses always align ribs cleanly down-slope,
// with ridge beam cap highlight, overlapping tile courses, and subtle per-tile shade variance.

uniform vec3 base_color : source_color = vec3(0.75, 0.36, 0.22);
uniform vec3 ridge_color : source_color = vec3(0.86, 0.66, 0.48);
uniform vec3 dark_tile_color : source_color = vec3(0.46, 0.20, 0.12);
uniform float tile_freq_x : hint_range(0.5, 6.0) = 2.15;
uniform float tile_freq_slope : hint_range(0.5, 5.0) = 1.45;
uniform float rib_bump : hint_range(0.0, 0.45) = 0.20;
uniform float tile_variation : hint_range(0.0, 0.5) = 0.22;
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

varying vec3 v_local_pos;
varying vec3 v_local_normal;
varying vec3 v_world_pos;

float _hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.12);
	return fract(p.x * p.y);
}

void vertex() {
	v_local_pos = VERTEX;
	v_local_normal = normalize(NORMAL);
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	vec3 ln = normalize(v_local_normal);
	// Roof slopes have strong Y component; gables are vertical along X
	float is_slope = smoothstep(0.28, 0.55, abs(ln.y));

	vec3 col = base_color;
	vec3 n_v = normalize(NORMAL);

	if (is_slope > 0.05) {
		float slope_u = v_local_pos.x * tile_freq_x;
		float slope_v = abs(v_local_pos.z) * tile_freq_slope;

		// Curved pantile ribs running down the roof slope
		float rib_phase = fract(slope_u);
		float rib_wave = sin(rib_phase * 6.2831853);
		float rib_crest = 0.5 + 0.5 * cos(rib_phase * 6.2831853);

		// Horizontal overlapping clay courses with AA shadow lip
		float course_f = fract(slope_v);
		float fw_v = max(fwidth(slope_v), 0.04);
		float course_lip = 1.0 - smoothstep(0.05, 0.05 + fw_v * 1.1, course_f);

		// Per-tile terracotta warmth/kiln variation (deterministic per roof world position + tile cell)
		vec2 seed_off = floor(v_world_pos.xz * 0.12);
		float tv = _hash21(floor(vec2(slope_u, slope_v)) + seed_off);
		vec3 tile_col = mix(base_color * (1.0 - tile_variation), base_color * (1.0 + tile_variation * 0.85), tv);

		// Shaded troughs between ribs & under course lips
		tile_col = mix(dark_tile_color, tile_col, 0.42 + 0.58 * rib_crest);
		tile_col = mix(tile_col, dark_tile_color, course_lip * 0.45);

		// Warm limestone/terracotta ridge cap beam right along the roof apex (z == 0)
		float fw_z = max(fwidth(v_local_pos.z), 0.04);
		float ridge_mask = 1.0 - smoothstep(0.14, 0.14 + fw_z * 1.4, abs(v_local_pos.z));
		tile_col = mix(tile_col, ridge_color, ridge_mask * 0.82);

		// Subtle eave darkening at the lowest outer edge
		float eave_ao = smoothstep(0.15, 0.85, abs(v_local_pos.z) * 0.42);
		tile_col *= mix(1.04, 0.90, eave_ao * 0.45);

		col = mix(col * 0.85, tile_col, is_slope);

		// Perturb normal subtly across pantile ribs so sunlight glints across curved tiles
		vec3 tangent_v = normalize(cross(n_v, vec3(0.0, 0.0, 1.0) + vec3(0.001)));
		n_v = normalize(n_v + tangent_v * (rib_wave * rib_bump * is_slope * (1.0 - ridge_mask)));
	} else {
		// Gable end: warm shadowed timber/plaster triangle under eaves
		col = mix(base_color * 0.68, ridge_color * 0.78, 0.55);
	}

	vec3 out_col = clamp(col, vec3(0.06), vec3(0.96));
	vec3 fog_emission = vec3(0.0);
	if (fog_enabled) {
		vec2 f = vec2(0.0);
		if (fog_rect.z > 0.0 && fog_rect.w > 0.0) {
			vec2 fog_uv = (v_world_pos.xz - fog_rect.xy) / fog_rect.zw;
			if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
				f = texture(fog_texture, clamp(fog_uv, vec2(0.005), vec2(0.995))).rg;
			}
		}
		float seen = smoothstep(0.08, 0.24, f.g);
		float clear_vis = smoothstep(0.32, 0.56, f.g);
		float reveal = smoothstep(0.02, 0.96, max(f.r, smoothstep(0.015, 0.21, f.g)));
		float lum = dot(out_col, vec3(0.299, 0.587, 0.114));
		vec3 mem_col = mix(vec3(lum) * vec3(0.46, 0.43, 0.39), out_col * vec3(0.56, 0.53, 0.48), mix(0.32, 0.76, seen));
		out_col = mix(mem_col, out_col, clear_vis) * reveal;
		fog_emission = vec3(0.115, 0.095, 0.076) * (1.0 - reveal);
	}
	NORMAL = n_v;
	ALBEDO = out_col;
	EMISSION = fog_emission;
	ROUGHNESS = 0.88;
	METALLIC = 0.0;
}
