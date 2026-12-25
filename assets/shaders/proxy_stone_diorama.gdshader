shader_type spatial;
render_mode diffuse_burley, specular_disabled;

// Procedural miniature diorama masonry & weathered stone shader.
// World-space running-bond ashlar blocks on walls, flagstone paving on top walkways,
// mortar groove micro-normal relief, per-block value shift, and mossy earthy base AO.

uniform vec3 base_color : source_color = vec3(0.75, 0.72, 0.65);
uniform vec3 mortar_color : source_color = vec3(0.46, 0.43, 0.38);
uniform vec3 moss_color : source_color = vec3(0.36, 0.40, 0.25);
uniform float brick_scale : hint_range(0.2, 3.0) = 0.72;
uniform float mortar_strength : hint_range(0.0, 1.0) = 0.42;
uniform float mortar_bump : hint_range(0.0, 0.4) = 0.14;
uniform float moss_strength : hint_range(0.0, 0.6) = 0.22;
uniform float facet_strength : hint_range(0.0, 1.0) = 0.35;
uniform float is_boulder : hint_range(0.0, 1.0) = 0.0;
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec3 v_local_pos;
varying vec4 v_inst_col;

float _hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float _noise2(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	float a = _hash21(i);
	float b = _hash21(i + vec2(1.0, 0.0));
	float c = _hash21(i + vec2(0.0, 1.0));
	float d = _hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

void vertex() {
	v_local_pos = VERTEX;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_inst_col = COLOR;
}

void fragment() {
	vec3 n_smooth_v = normalize(NORMAL);
	vec3 raw_flat = cross(dFdx(VERTEX), dFdy(VERTEX));
	float flat_len = length(raw_flat);
	vec3 n_flat_v = flat_len > 1e-6 ? (raw_flat / flat_len) : n_smooth_v;
	if (dot(n_flat_v, n_smooth_v) < 0.0) {
		n_flat_v = -n_flat_v;
	}
	vec3 n_v = normalize(mix(n_smooth_v, n_flat_v, facet_strength));

	vec3 wn = normalize(v_world_normal);
	float top_face = smoothstep(0.62, 0.85, abs(wn.y));
	vec3 col = base_color * mix(vec3(1.0), v_inst_col.rgb, is_boulder);

	if (is_boulder > 0.5) {
		// Faceted sandstone rock boulders matching mountain cliffs
		float grain = _noise2(v_world_pos.xz * 1.45 + vec2(v_world_pos.y * 2.1, -v_world_pos.y * 1.3));
		float fine = _noise2(v_world_pos.xz * 4.2 + v_world_pos.y * 3.6);
		float strata = sin(v_world_pos.y * 3.8 + grain * 2.2) * 0.5 + 0.5;
		col *= mix(0.84, 1.12, grain * 0.65 + strata * 0.35);
		col *= mix(0.93, 1.06, fine);
		// Slight earthy base contact darkening
		float base_ao = smoothstep(-0.45, 0.25, v_local_pos.y);
		col = mix(col * 0.76, col, base_ao);
		NORMAL = n_v;
	} else {
		// World-space running-bond stone masonry on vertical walls + flagstones on horizontal tops
		vec2 wall_uv = (abs(wn.x) > abs(wn.z))
			? vec2(v_world_pos.z, v_world_pos.y)
			: vec2(v_world_pos.x, v_world_pos.y);
		vec2 top_uv = v_world_pos.xz * 0.85;

		// Wall running-bond courses
		vec2 b_uv = wall_uv * vec2(brick_scale * 0.68, brick_scale * 1.32);
		float row_id = floor(b_uv.y);
		b_uv.x += mod(row_id, 2.0) * 0.5;
		vec2 b_id = floor(b_uv);
		vec2 b_f = fract(b_uv);
		float fw_w = max(length(fwidth(b_uv)), 0.025);
		float edge_x = min(b_f.x, 1.0 - b_f.x);
		float edge_y = min(b_f.y, 1.0 - b_f.y);
		float wall_mortar = 1.0 - smoothstep(0.04, 0.04 + fw_w * 0.85, min(edge_x, edge_y));
		float wall_var = _hash21(b_id);

		// Top paving flagstones
		vec2 t_uv = top_uv * brick_scale;
		float trow_id = floor(t_uv.y);
		t_uv.x += mod(trow_id, 2.0) * 0.37;
		vec2 t_id = floor(t_uv);
		vec2 t_f = fract(t_uv);
		float fw_t = max(length(fwidth(t_uv)), 0.025);
		float t_mortar = 1.0 - smoothstep(0.045, 0.045 + fw_t * 0.85, min(min(t_f.x, 1.0 - t_f.x), min(t_f.y, 1.0 - t_f.y)));
		float top_var = _hash21(t_id + vec2(31.7, 19.3));

		float mortar = mix(wall_mortar, t_mortar, top_face);
		float bvar = mix(wall_var, top_var, top_face);

		// Subtle per-block warm/cool limestone variation + fine weathered stone speckle
		float weather = _noise2(v_world_pos.xz * 0.35 + v_world_pos.y * 0.55);
		vec3 warm_shift = mix(vec3(0.93, 0.94, 0.96), vec3(1.07, 1.03, 0.97), bvar);
		col *= warm_shift * mix(0.89, 1.08, weather);

		// Top walkway slightly sun-bleached & crisp; mortar lines recessed and darkened
		col = mix(col, col * 1.04, top_face * 0.5);
		col = mix(col, mortar_color, mortar * mortar_strength);

		// Subtle moss/dampness weathering near lower stone courses
		float damp = (1.0 - smoothstep(0.0, 2.4, max(0.0, v_local_pos.y + 1.5))) * (1.0 - top_face);
		float moss_mask = damp * smoothstep(0.45, 0.82, _noise2(v_world_pos.xz * 0.55 + vec2(7.3, -4.1)));
		col = mix(col, moss_color, moss_mask * moss_strength);

		// Subtle normal bevel near mortar grooves so oblique sunlight catches stone courses
		float groove_grad = (smoothstep(0.0, 0.14, edge_y) - smoothstep(0.86, 1.0, edge_y)) * (1.0 - top_face);
		vec3 n_world = normalize(mat3(INV_VIEW_MATRIX) * n_v);
		n_world = normalize(n_world + vec3(0.0, groove_grad * mortar_bump, 0.0));
		NORMAL = normalize(mat3(VIEW_MATRIX) * n_world);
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
	ALBEDO = out_col;
	EMISSION = fog_emission;
	ROUGHNESS = 0.93;
	METALLIC = 0.0;
}
