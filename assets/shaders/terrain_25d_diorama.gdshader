shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

// Unified Single-Truth True-2.5D Miniature Diorama Terrain Shader:
// Renders olive meadows, world-locked blended dirt roads, fortress courtyards, deeply carved PBR pebble riverbeds,
// AND monumental world-space 3D Voronoi sculpted sandstone/alpine rock slabs directly on the EXACT simulation
// heightfield Y = terrain.GetHeight(p) — eliminating 100% of floating-rock-shell soldier/tree/building clipping!

uniform sampler2D surface_mask_tex : filter_linear, repeat_disable; // R=rockMask, G=roadMask(legacy), B=waterDepthNorm, A=court/ford
uniform sampler2D road_mask_tex    : filter_linear, repeat_disable; // World-locked 0.75m/px smooth road field
uniform vec2 road_origin_xz = vec2(0.0);
uniform vec2 road_size_xz   = vec2(384.0);
uniform bool has_road_tex   = false;
uniform sampler2D riverbed_pebbles_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D riverbed_normal_tex  : hint_normal, filter_linear_mipmap, repeat_enable;
uniform bool has_riverbed_tex = false;
uniform vec2 window_origin_xz = vec2(0.0);
uniform vec2 window_size_xz   = vec2(256.0);

uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

uniform vec3 col_meadow_wet   : source_color = vec3(0.27, 0.38, 0.13);
uniform vec3 col_meadow_mid   : source_color = vec3(0.36, 0.45, 0.16);
uniform vec3 col_meadow_warm  : source_color = vec3(0.47, 0.50, 0.21);
uniform vec3 water_season_tint = vec3(1.0, 1.0, 1.0);
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform float water_time = 0.0;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying float v_curv;
varying float v_cavity_ao;

float _hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

vec3 _hash33(vec3 p3) {
	p3 = fract(p3 * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yxz + 33.33);
	return fract((p3.xxy + p3.yxx) * p3.zyx);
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

// World-space 3D Voronoi for calm ~8.8m architectural rock slabs directly on the exact terrain mesh
void _voronoi3(vec3 p, out vec3 out_id, out float out_edge) {
	vec3 n = floor(p);
	vec3 f = fract(p);
	float d1 = 1e9;
	float d2 = 1e9;
	vec3 r1 = vec3(0.0);
	vec3 r2 = vec3(0.0);
	vec3 best_id = n;

	for (int k = -1; k <= 1; k++) {
		for (int j = -1; j <= 1; j++) {
			for (int i = -1; i <= 1; i++) {
				vec3 g = vec3(float(i), float(j), float(k));
				vec3 cid = n + g;
				vec3 o = vec3(0.18) + _hash33(cid) * 0.64;
				vec3 r = g + o - f;
				float d = dot(r, r);
				if (d < d1) {
					d2 = d1; r2 = r1;
					d1 = d; r1 = r;
					best_id = cid;
				} else if (d < d2) {
					d2 = d; r2 = r;
				}
			}
		}
	}
	out_id = best_id;
	vec3 diff = r2 - r1;
	float dl = max(length(diff), 1e-4);
	out_edge = dot(0.5 * (r1 + r2), diff / dl);
}

vec3 _tangent_tilt(vec3 base_n, vec3 rand_v) {
	vec3 t = rand_v - base_n * dot(rand_v, base_n);
	float l = length(t);
	return (l > 1e-4) ? (t / l) : vec3(0.0);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_curv = COLOR.g;
	v_cavity_ao = COLOR.b;
}

void fragment() {
	vec2 wxz = v_world_pos.xz;
	vec2 uv = clamp((wxz - window_origin_xz) / max(window_size_xz, vec2(1.0)), vec2(0.002), vec2(0.998));
	vec4 sm = texture(surface_mask_tex, uv);

	float rock_mask  = sm.r;
	float road_mask  = sm.g;
	float water_norm = sm.b; // 0 = dry land, >0.08 = river/shallow
	float special    = sm.a; // <0.45 = courtyard earth, >0.55 = shallow ford

	float n_macro = _noise2(wxz * 0.032);
	float n_med   = _noise2(wxz * 0.14);
	float n_fine  = _noise2(wxz * 0.62);
	float n_micro = _noise2(wxz * 2.10);

	vec3 wn = normalize(v_world_normal);
	float roughness = 0.94;
	float specular = 0.08;

	// 1. Velvety olive miniature tabletop meadow grass
	float h = v_world_pos.y;
	vec3 meadow = mix(col_meadow_wet, col_meadow_mid, smoothstep(-0.5, 4.5, h + (n_macro - 0.5) * 3.0));
	meadow = mix(meadow, col_meadow_warm, smoothstep(3.5, 14.0, h + (n_macro - 0.5) * 3.5) * 0.72);
	meadow *= 0.94 + 0.12 * (n_fine * 0.55 + n_micro * 0.45);
	vec3 col = meadow;

	// 2. Unified Exact-Height Sculpted Sandstone & Alpine Mountain Rock Slabs (ZERO floating mesh clipping!)
	if (rock_mask > 0.01) {
		float talus_collar = smoothstep(0.03, 0.30, rock_mask + (n_med - 0.5) * 0.12);
		vec3 talus_col = vec3(0.55, 0.47, 0.33) * (0.93 + 0.14 * n_fine);
		col = mix(col, talus_col, talus_collar * 0.80);

		float slab_blend = smoothstep(0.16, 0.52, rock_mask + (n_med - 0.5) * 0.10);
		if (slab_blend > 0.005) {
			// Domain-warped anisotropic geological strata slabs (elongated horizontal sandstone ledges, zero honeycomb look!)
			float w_x = (_noise2(wxz * 0.055 + vec2(3.1, 7.4)) - 0.5) * 5.2;
			float w_z = (_noise2(wxz * 0.055 + vec2(-8.2, 4.9)) - 0.5) * 5.2;
			float tilt_y = wxz.x * 0.055 - wxz.y * 0.035 + (_noise2(wxz * 0.04) - 0.5) * 2.2;
			vec3 p_slab = vec3((v_world_pos.x + w_x) * 0.62, (v_world_pos.y + tilt_y) * 1.85, (v_world_pos.z + w_z) * 0.62) / 8.2;
			vec3 id_slab;
			float edge_slab;
			_voronoi3(p_slab, id_slab, edge_slab);

			vec3 h_rand = _hash33(id_slab + vec3(5.3, 11.7, 17.1)) * 2.0 - 1.0;
			// Chiseled slab normal anchored strictly to real mountain slope normal (bold light/shadow planes!)
			vec3 n_slab = normalize(wn + _tangent_tilt(wn, h_rand) * 0.24);
			// Crisp sedimentary strata shelf normal modulation
			float strata_wave = sin((h + tilt_y) * 1.35 + n_macro * 2.6);
			n_slab = normalize(n_slab + vec3(0.0, strata_wave * 0.14, 0.0));
			float bevel_t = 1.0 - smoothstep(0.0, 0.055, edge_slab);
			n_slab = normalize(mix(n_slab, wn, bevel_t * 0.65));
			wn = normalize(mix(wn, n_slab, slab_blend));

			// Architectural sandstone palette: warm cream shelf tops vs darker chiseled cliff walls + alpine peaks (>28m)
			float wall_t = smoothstep(0.14, 0.56, 1.0 - max(n_slab.y, 0.0));
			vec3 rock_top  = vec3(0.83, 0.72, 0.53);
			vec3 rock_wall = vec3(0.56, 0.45, 0.31);
			vec3 rock_col  = mix(rock_top, rock_wall, wall_t);

			float h_norm = clamp((h - 4.0) / 38.0, 0.0, 1.0);
			rock_col = mix(vec3(0.50, 0.42, 0.30), rock_col, smoothstep(0.0, 0.24, h_norm));
			float alpine_t = smoothstep(0.56, 0.94, h_norm);
			vec3 alpine_col = mix(vec3(0.85, 0.82, 0.75), vec3(0.52, 0.49, 0.44), wall_t);
			rock_col = mix(rock_col, alpine_col, alpine_t * 0.56);

			// Subtle mineral block variation, strata banding, convex ridge drybrush & crevice shade
			float strata = strata_wave * 0.5 + 0.5;
			float ridge = smoothstep(0.54, 0.84, v_curv);
			float gully = 1.0 - smoothstep(0.16, 0.46, v_curv);
			rock_col *= 1.0 + h_rand.x * 0.055;
			rock_col *= 0.93 + 0.12 * (n_fine * 0.65 + n_micro * 0.35);
			rock_col *= 0.94 + 0.10 * strata;
			rock_col += vec3(0.10, 0.08, 0.05) * (ridge * 0.16 + bevel_t * 0.06);
			rock_col *= 1.0 - gully * 0.16;

			// High-altitude frost dusting on towering peaks (>36m)
			float high_frost = smoothstep(0.76, 1.0, h_norm) * smoothstep(0.70, 0.90, n_slab.y) * 0.44;
			rock_col = mix(rock_col, vec3(0.90, 0.93, 0.96), high_frost);

			col = mix(col, rock_col, slab_blend);
			roughness = mix(roughness, 0.96, slab_blend);
			specular = mix(specular, 0.02, slab_blend);
		}
	}

	// 3. Fortress courtyard compacted earth
	float court_mask = smoothstep(0.45, 0.12, special);
	vec3 court_col = vec3(0.62, 0.54, 0.39) * (0.94 + 0.12 * n_micro);
	col = mix(col, court_col, court_mask * 0.78);

	// 4. World-Locked High-Res Blended Ancient Dirt Roads (ZERO zoom deformation + seamless grass verge!)
	float road_val = road_mask;
	if (has_road_tex && road_size_xz.x > 1.0) {
		vec2 ruv = (wxz - road_origin_xz) / road_size_xz;
		if (all(greaterThanEqual(ruv, vec2(0.002))) && all(lessThanEqual(ruv, vec2(0.998)))) {
			road_val = texture(road_mask_tex, ruv).r;
		}
	}
	float road_dry = 1.0 - smoothstep(0.06, 0.22, water_norm);
	float road_noise = (n_med - 0.5) * 0.14 + (n_fine - 0.5) * 0.08;
	float verge_mask = smoothstep(0.18, 0.52, road_val + road_noise) * road_dry * (1.0 - court_mask * 0.65);
	float track_mask = smoothstep(0.46, 0.78, road_val + road_noise * 0.65) * road_dry * (1.0 - court_mask * 0.65);
	float rut_band = smoothstep(0.56, 0.72, road_val) * (1.0 - smoothstep(0.80, 0.96, road_val));
	float pebble_grit = _noise2(wxz * 3.2) * 0.55 + n_micro * 0.45;
	vec3 verge_col = mix(meadow * 0.94, vec3(0.50, 0.45, 0.27), 0.65) * (0.94 + 0.12 * n_fine);
	vec3 track_col = vec3(0.64, 0.54, 0.37) * (0.90 + 0.18 * pebble_grit);
	track_col = mix(track_col, vec3(0.54, 0.44, 0.29), rut_band * 0.32);
	col = mix(col, verge_col, verge_mask * 0.72);
	col = mix(col, track_col, track_mask * 0.86);
	float road_core = track_mask;

	// 5. Winter snow cover on gentle slopes & flat rock ledges
	if (season_snow > 0.01) {
		float flat_enough = smoothstep(0.70, 0.92, wn.y);
		float snow_cov = season_snow * flat_enough * smoothstep(0.18, 0.72, n_macro * 0.6 + n_med * 0.4);
		col = mix(col, vec3(0.90, 0.93, 0.96), snow_cov * 0.82 * (1.0 - road_core * 0.4));
	}

	// 6. Deeply Carved 3D Embankment & Real PBR Riverbed Pebbles Texture
	float bank_steep = smoothstep(0.12, 0.45, 1.0 - max(wn.y, 0.0));
	float bank_zone  = smoothstep(0.01, 0.14, water_norm) * (1.0 - smoothstep(0.18, 0.42, water_norm));
	float wet_rim    = smoothstep(0.06, 0.18, water_norm) * (1.0 - smoothstep(0.24, 0.45, water_norm));
	vec3 bank_earth  = mix(vec3(0.56, 0.47, 0.32), vec3(0.42, 0.35, 0.25), bank_steep) * (0.90 + 0.20 * n_fine);
	col = mix(col, bank_earth, clamp(bank_zone * 0.92 + bank_steep * smoothstep(0.005, 0.08, water_norm) * 0.70, 0.0, 0.95));
	col *= 1.0 - wet_rim * 0.26;

	float bed_mask = smoothstep(0.10, 0.24, water_norm);
	if (bed_mask > 0.005) {
		float ford_mask = smoothstep(0.56, 0.86, special);
		vec3 bed_col;
		if (has_riverbed_tex) {
			vec2 bed_uv = wxz * 0.16;
			vec3 p_albedo = texture(riverbed_pebbles_tex, bed_uv).rgb;
			vec3 p_norm_ts = texture(riverbed_normal_tex, bed_uv).xyz * 2.0 - 1.0;
			vec3 p_norm_w = normalize(vec3(p_norm_ts.x, p_norm_ts.z, p_norm_ts.y));
			wn = normalize(mix(wn, normalize(wn + vec3(p_norm_w.x, 0.0, p_norm_w.z) * 0.55), bed_mask * 0.85));

			float depth_dark = mix(0.84, 0.50, smoothstep(0.18, 0.85, water_norm));
			bed_col = p_albedo * mix(depth_dark, 0.94, ford_mask * 0.65);
			bed_col *= mix(vec3(1.0), vec3(0.86, 0.94, 0.96), smoothstep(0.22, 0.82, water_norm) * 0.45);
		} else {
			float stones_lg = _noise2(wxz * 0.95);
			float stones_md = _noise2(wxz * 2.25 + vec2(4.7, -2.3));
			float stone_pop = smoothstep(0.56, 0.78, stones_lg * 0.65 + stones_md * 0.35);
			vec3 shallow_bed = mix(vec3(0.68, 0.60, 0.43), vec3(0.46, 0.43, 0.37), stone_pop * 0.70);
			vec3 deep_bed    = mix(vec3(0.26, 0.31, 0.26), vec3(0.38, 0.40, 0.34), stone_pop * 0.65);
			bed_col = mix(shallow_bed, deep_bed, smoothstep(0.18, 0.82, water_norm));
		}
		col = mix(col, bed_col, bed_mask);
		roughness = mix(roughness, 0.78, bed_mask);
	}

	col *= clamp(v_cavity_ao, 0.82, 1.06);

	// 7. 3D Fog of War integration
	if (fog_enabled && fog_rect.z > 0.0) {
		vec2 fog_uv = (wxz - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg;
			float explored_dim = mix(0.26, 0.62, smoothstep(0.05, 0.45, f.g));
			float vis_factor = mix(explored_dim, 1.0, smoothstep(0.15, 0.55, f.r));
			vec3 fog_tint = mix(vec3(0.32, 0.35, 0.40), vec3(1.0), vis_factor);
			col *= fog_tint;
		}
	}

	NORMAL = normalize(mat3(VIEW_MATRIX) * wn);
	ALBEDO = clamp(col, vec3(0.03), vec3(0.96));
	ROUGHNESS = roughness;
	SPECULAR = specular;
	METALLIC = 0.0;
}
