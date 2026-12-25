shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

// True 1:1 Single-Source-of-Truth Chiseled Mountain & Diorama Terrain Shader:
// - WorldGenCs builds REAL 7.8m jittered-hex piecewise-planar chiseled rock mountains directly in HeightGrid!
// - Instead of 2m square-grid dFdx/dFdy (which creates tiny 2m zig-zag sawtooth edges along diagonal rock creases),
//   this shader evaluates the EXACT SAME deterministic 7.8m jittered-hex triangle (A, B, C) as WorldGenCs and
//   computes its exact 3D plane normal from window_height_tex (the real HeightGrid)!
// - Result: Razor-sharp monumental polygonal chiseled rock planes, ZERO 2m sawtooth, ZERO grass-border seam,
//   and 100% 1:1 geometric parity with NavGrid cliff collision & soldier footing!

uniform sampler2D surface_mask_tex : filter_linear, repeat_disable; // R=rockMask, G=roadMask(legacy), B=waterDepthNorm, A=court/ford
uniform sampler2D window_height_tex : filter_linear, repeat_disable; // Exact RF HeightGrid of current window
uniform bool has_height_tex = false;
uniform vec2 window_grid_dims = vec2(128.0);
uniform float window_step = 2.0;
uniform int facet_seed = 303;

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
uniform sampler2D fog_paper   : repeat_enable, filter_linear_mipmap;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

uniform vec3 col_meadow_wet   : source_color = vec3(0.27, 0.38, 0.13);
uniform vec3 col_meadow_mid   : source_color = vec3(0.36, 0.45, 0.16);
uniform vec3 col_meadow_warm  : source_color = vec3(0.47, 0.50, 0.21);
uniform vec3 water_season_tint = vec3(1.0, 1.0, 1.0);
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform float water_time = 0.0;

const float FACET_STEP_X = 20.4;
const float FACET_STEP_Z = 20.4 * 0.8660254037844386;
const float FACET_JITTER = 0.21;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying float v_curv;
varying float v_cavity_ao;
varying vec2 v_river_info; // x = water_surface_y - world_y (>0 underwater), y = near_river_mask [0..1]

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

// Bit-exact match with WorldGenCs.FacetHash01
float _facet_hash01(int ix, int iz, int salt) {
	uint h = (uint(ix) * 374761393u) ^ (uint(iz) * 668265263u) ^ (uint(salt) * 1442695041u);
	h = (h ^ (h >> 13u)) * 1274126177u;
	h ^= h >> 16u;
	return float(h & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

// Bit-exact match with WorldGenCs.FacetLatticePos
vec2 _facet_lattice_pos(int ix, int iz) {
	float row_shift = ((iz & 1) != 0) ? (FACET_STEP_X * 0.5) : 0.0;
	float jx = (_facet_hash01(ix, iz, facet_seed ^ 101) - 0.5) * (2.0 * FACET_JITTER * FACET_STEP_X);
	float jz = (_facet_hash01(ix, iz, facet_seed ^ 211) - 0.5) * (2.0 * FACET_JITTER * FACET_STEP_Z);
	return vec2(float(ix) * FACET_STEP_X + row_shift + jx, float(iz) * FACET_STEP_Z + jz);
}

bool _try_bary(vec2 p, vec2 a, vec2 b, vec2 c, out vec3 uvw) {
	vec2 v0 = b - a;
	vec2 v1 = c - a;
	vec2 v2 = p - a;
	float denom = v0.x * v1.y - v1.x * v0.y;
	if (abs(denom) < 1e-6) {
		uvw = vec3(0.0);
		return false;
	}
	float inv = 1.0 / denom;
	float v = (v2.x * v1.y - v1.x * v2.y) * inv;
	float w = (v0.x * v2.y - v2.x * v0.y) * inv;
	float u = 1.0 - v - w;
	uvw = vec3(u, v, w);
	return (u >= -1e-4 && v >= -1e-4 && w >= -1e-4);
}

float _sample_window_h(vec2 wxz) {
	vec2 grid_p = (wxz - window_origin_xz) / max(window_step, 0.25);
	vec2 inv_dims = 1.0 / max(window_grid_dims, vec2(2.0));
	vec2 huv = clamp((grid_p + vec2(0.5)) * inv_dims, inv_dims * 0.5, vec2(1.0) - inv_dims * 0.5);
	return texture(window_height_tex, huv).r;
}

vec3 _tri_normal(vec3 p0, vec3 p1, vec3 p2) {
	vec3 n = cross(p2 - p0, p1 - p0);
	float nlen = length(n);
	n = (nlen > 1e-5) ? (n / nlen) : vec3(0.0, 1.0, 0.0);
	if (n.y < 0.0) n = -n;
	return n;
}

// Finds the exact WorldGenCs adaptive 2-level rock facet containing wxz:
// - Broad flanks with near-coplanar sub-facets automatically merge into giant ~20.4m monumental planes (zero faint internal seams!)
// - Sharp ridges & cliff breaks subdivide cleanly into crisp ~10.2m sub-facets matching HeightGrid 1:1!
bool _eval_true_rock_facet(vec2 wxz, out vec3 out_normal, out float out_min_bary, out float out_tone_rand) {
	int iz0 = int(floor(wxz.y / FACET_STEP_Z));
	int ix0 = int(floor(wxz.x / FACET_STEP_X));

	for (int dz = -1; dz <= 1; dz++) {
		int r0 = iz0 + dz;
		int r1 = r0 + 1;
		bool odd = (r0 & 1) != 0;
		for (int dx = -1; dx <= 1; dx++) {
			int c0 = ix0 + dx;
			int c1 = c0 + 1;

			vec2 a = _facet_lattice_pos(c0, r0);
			vec2 b = _facet_lattice_pos(c1, r0);
			vec2 c = _facet_lattice_pos(c0, r1);
			vec2 e = _facet_lattice_pos(c1, r1);

			vec3 uvw;
			vec2 tA, tB, tC;
			int tri_salt = 0;
			bool hit = false;

			if (!odd) {
				if (_try_bary(wxz, a, b, c, uvw)) {
					tA = a; tB = b; tC = c; tri_salt = 17; hit = true;
				} else if (_try_bary(wxz, b, e, c, uvw)) {
					tA = b; tB = e; tC = c; tri_salt = 31; hit = true;
				}
			} else {
				if (_try_bary(wxz, a, b, e, uvw)) {
					tA = a; tB = b; tC = e; tri_salt = 47; hit = true;
				} else if (_try_bary(wxz, a, e, c, uvw)) {
					tA = a; tB = e; tC = c; tri_salt = 61; hit = true;
				}
			}

			if (hit) {
				float hA = _sample_window_h(tA);
				float hB = _sample_window_h(tB);
				float hC = _sample_window_h(tC);
				vec3 pA = vec3(tA.x, hA, tA.y);
				vec3 pB = vec3(tB.x, hB, tB.y);
				vec3 pC = vec3(tC.x, hC, tC.y);
				vec3 n_macro = _tri_normal(pA, pB, pC);

				vec2 mAB = 0.5 * (tA + tB);
				vec2 mBC = 0.5 * (tB + tC);
				vec2 mCA = 0.5 * (tC + tA);
				float hMab = _sample_window_h(mAB);
				float hMbc = _sample_window_h(mBC);
				float hMca = _sample_window_h(mCA);

				float devAB = abs(hMab - 0.5 * (hA + hB));
				float devBC = abs(hMbc - 0.5 * (hB + hC));
				float devCA = abs(hMca - 0.5 * (hC + hA));
				float max_dev = max(devAB, max(devBC, devCA));

				// When midpoints stay on the macro plane (coplanar flank), keep 1 giant seamless ~20.4m rock face!
				float sub_split = smoothstep(0.28, 0.92, max_dev);
				float macro_min_bary = min(uvw.x, min(uvw.y, uvw.z));
				float macro_rand = _facet_hash01(c0 * 3 + tri_salt, r0 * 5 - tri_salt, facet_seed ^ 419);

				if (sub_split <= 0.01) {
					out_normal = n_macro;
					out_min_bary = macro_min_bary;
					out_tone_rand = macro_rand;
					return true;
				}

				vec3 pMab = vec3(mAB.x, hMab, mAB.y);
				vec3 pMbc = vec3(mBC.x, hMbc, mBC.y);
				vec3 pMca = vec3(mCA.x, hMca, mCA.y);

				vec3 n_sub;
				float sub_min_bary;
				int sub_id;
				if (uvw.x >= 0.5) {
					n_sub = _tri_normal(pA, pMab, pMca);
					sub_min_bary = min(2.0 * uvw.x - 1.0, min(2.0 * uvw.y, 2.0 * uvw.z));
					sub_id = 1;
				} else if (uvw.y >= 0.5) {
					n_sub = _tri_normal(pMab, pB, pMbc);
					sub_min_bary = min(2.0 * uvw.x, min(2.0 * uvw.y - 1.0, 2.0 * uvw.z));
					sub_id = 2;
				} else if (uvw.z >= 0.5) {
					n_sub = _tri_normal(pMca, pMbc, pC);
					sub_min_bary = min(2.0 * uvw.x, min(2.0 * uvw.y, 2.0 * uvw.z - 1.0));
					sub_id = 3;
				} else {
					n_sub = _tri_normal(pMab, pMbc, pMca);
					sub_min_bary = min(1.0 - 2.0 * uvw.z, min(1.0 - 2.0 * uvw.x, 1.0 - 2.0 * uvw.y));
					sub_id = 4;
				}

				// Further merge individual sub-triangle back into macro plane if its normal matches macro within ~8°!
				float ang_diff = 1.0 - dot(n_macro, n_sub);
				float eff_split = sub_split * smoothstep(0.008, 0.030, ang_diff);
				float sub_rand = _facet_hash01(c0 * 7 + sub_id * 13 + tri_salt, r0 * 11 - sub_id * 5, facet_seed ^ 733);

				out_normal = normalize(mix(n_macro, n_sub, eff_split));
				out_min_bary = mix(macro_min_bary, sub_min_bary, eff_split);
				out_tone_rand = mix(macro_rand, sub_rand, eff_split);
				return true;
			}
		}
	}

	out_normal = vec3(0.0, 1.0, 0.0);
	out_min_bary = 1.0;
	out_tone_rand = 0.5;
	return false;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_curv = COLOR.g;
	v_cavity_ao = COLOR.b;
	v_river_info = UV2;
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

	vec3 wn_smooth = normalize(v_world_normal);
	vec3 wn = wn_smooth;
	float roughness = 0.94;
	float specular = 0.08;

	// 1. Velvety olive miniature tabletop meadow grass
	float h = v_world_pos.y;
	vec3 meadow = mix(col_meadow_wet, col_meadow_mid, smoothstep(-0.5, 4.5, h + (n_macro - 0.5) * 3.0));
	meadow = mix(meadow, col_meadow_warm, smoothstep(3.5, 14.0, h + (n_macro - 0.5) * 3.5) * 0.72);
	meadow *= 0.94 + 0.12 * (n_fine * 0.55 + n_micro * 0.45);
	vec3 col = meadow;

	// 2. TRUE 1:1 Analytical Chiseled Sandstone & Alpine Rock (Exact 7.8m WorldGenCs planes — ZERO 2m sawtooth!)
	if (rock_mask > 0.01) {
		float talus_collar = smoothstep(0.03, 0.30, rock_mask + (n_med - 0.5) * 0.10);
		vec3 talus_col = vec3(0.50, 0.42, 0.29) * (0.93 + 0.14 * n_fine);
		col = mix(col, talus_col, talus_collar * 0.80);

		float slab_blend = smoothstep(0.18, 0.52, rock_mask + (n_med - 0.5) * 0.08);
		if (slab_blend > 0.005) {
			vec3 n_geom_w = wn_smooth;
			float min_bary = 1.0;
			float facet_rand = 0.5;
			if (has_height_tex) {
				_eval_true_rock_facet(wxz, n_geom_w, min_bary, facet_rand);
			}

			// Crisp sculpted bevel right along the 7.8m facet crease (anti-aliased carved stone edge!)
			float crease_bevel = 1.0 - smoothstep(0.0, 0.034, min_bary);
			vec3 n_carved_w = normalize(mix(n_geom_w, wn_smooth, crease_bevel * 0.32));
			wn = normalize(mix(wn_smooth, n_carved_w, slab_blend * 0.96));

			// Rich sculpted sandstone & limestone palette driven by TRUE 7.8m geometric cliff steepness:
			//   Gentle walkable benches -> warm golden-tan sandstone
			//   Steep chiseled walls -> ochre-umber limestone
			//   Sheer impassable cliffs (>48°, wn.y < 0.67) -> dramatic deep slate-umber cliff face
			float steepness = 1.0 - max(n_geom_w.y, 0.0);
			float wall_t = smoothstep(0.08, 0.34, steepness);
			float sheer_t = smoothstep(0.28, 0.48, steepness);
			vec3 rock_top   = vec3(0.76, 0.64, 0.47);
			vec3 rock_wall  = vec3(0.54, 0.43, 0.30);
			vec3 rock_sheer = vec3(0.36, 0.29, 0.22);
			vec3 rock_col = mix(rock_top, rock_wall, wall_t);
			rock_col = mix(rock_col, rock_sheer, sheer_t * 0.72);

			// Subtle per-facet natural mineral tone variation so adjacent planes separate cleanly
			rock_col *= 0.965 + 0.070 * facet_rand;

			float h_norm = clamp((h - 4.0) / 42.0, 0.0, 1.0);
			rock_col = mix(vec3(0.46, 0.39, 0.28), rock_col, smoothstep(0.0, 0.18, h_norm));
			float alpine_t = smoothstep(0.62, 0.96, h_norm);
			vec3 alpine_col = mix(vec3(0.80, 0.76, 0.69), vec3(0.45, 0.42, 0.38), wall_t);
			rock_col = mix(rock_col, alpine_col, alpine_t * 0.48);

			// Crisp mineral grain + sunlit convex ridge drybrush along 7.8m facet creases + crevice shade
			float ridge = smoothstep(0.53, 0.80, v_curv);
			float gully = 1.0 - smoothstep(0.18, 0.47, v_curv);
			rock_col *= 0.94 + 0.11 * (n_fine * 0.65 + n_micro * 0.35);
			rock_col += vec3(0.12, 0.10, 0.07) * (ridge * 0.20 + crease_bevel * ridge * 0.24);
			rock_col *= 1.0 - gully * 0.18 - crease_bevel * gully * 0.10;

			// High-altitude frost dusting only on towering horizontal shelves (>40m)
			float high_frost = smoothstep(0.82, 1.0, h_norm) * smoothstep(0.78, 0.95, n_geom_w.y) * 0.40;
			rock_col = mix(rock_col, vec3(0.88, 0.91, 0.94), high_frost);

			col = mix(col, rock_col, slab_blend);
			roughness = mix(roughness, 0.95, slab_blend);
			specular = mix(specular, 0.03, slab_blend);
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

	// 6. River V3 Riverbed Sandification + Capillary Wet Shore Band + Subtle Pebbles
	float r_near = clamp(v_river_info.y, 0.0, 1.0);
	if (r_near > 0.005 || water_norm > 0.01) {
		float w_depth = v_river_info.x; // >0 underwater, <0 dry bank above waterline
		float r_mask = max(r_near, smoothstep(0.01, 0.14, water_norm));

		// 6A. 浅滩与河床沙砾化：从岸上 0.45m 平滑过渡到水下，显露暖沙砾底色 #B8A98C (0.479, 0.397, 0.262)
		float bed_sand_mask = smoothstep(-0.45, 0.25, w_depth) * r_mask;
		vec3 river_sand_col = vec3(0.479, 0.397, 0.262) * (0.91 + 0.18 * (n_fine * 0.6 + n_micro * 0.4));

		// 细腻河卵石微理叠加在暖沙河床上（保持低饱和通透感，浅滩更暖亮）
		float bed_mask = smoothstep(-0.08, 0.22, w_depth) * r_mask;
		if (bed_mask > 0.005 && has_riverbed_tex) {
			float ford_mask = smoothstep(0.56, 0.86, special);
			vec2 bed_uv = wxz * 0.16;
			vec3 p_albedo = texture(riverbed_pebbles_tex, bed_uv).rgb;
			vec3 p_norm_ts = texture(riverbed_normal_tex, bed_uv).xyz * 2.0 - 1.0;
			vec3 p_norm_w = normalize(vec3(p_norm_ts.x, p_norm_ts.z, p_norm_ts.y));
			wn = normalize(mix(wn, normalize(wn + vec3(p_norm_w.x, 0.0, p_norm_w.z) * 0.42), bed_mask * 0.72));
			vec3 pebble_sand = mix(river_sand_col, p_albedo * vec3(0.95, 0.90, 0.78), 0.42);
			river_sand_col = mix(pebble_sand, river_sand_col * 1.08, ford_mask * 0.45);
		}
		col = mix(col, river_sand_col, bed_sand_mask * 0.76);

		// 6B. 岸边毛细湿润带：仅覆盖水线上方 0 ~ 0.35m 窄带，用 pow(albedo, 1.55) 自然压暗无硬黑边
		float wet_mask = smoothstep(-0.35, 0.05, w_depth) * r_mask;
		vec3 wet_col = pow(max(col, vec3(0.001)), vec3(1.55));
		col = mix(col, wet_col, wet_mask * 0.65);
		roughness = mix(roughness, 0.38, wet_mask * 0.75);
	}

	col *= clamp(v_cavity_ao, 0.82, 1.06);

	// 7. True 2.5D Fog of War (matches map_fog.gdshaderinc: f.r = explored, f.g = live sight!)
	vec3 fog_emission = vec3(0.0);
	if (fog_enabled) {
		vec2 f = vec2(0.0);
		if (fog_rect.z > 0.0 && fog_rect.w > 0.0) {
			vec2 fog_uv = (wxz - fog_rect.xy) / fog_rect.zw;
			if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
				f = texture(fog_texture, clamp(fog_uv, vec2(0.005), vec2(0.995))).rg;
			}
		}
		float wash = textureLod(fog_paper, wxz / 156.0, 1.0).r - 0.885;
		float fibre = textureLod(fog_paper, wxz / 48.0, 0.0).r - 0.885;
		float seen = smoothstep(0.08, 0.24, f.g);
		float clear_vis = smoothstep(0.32, 0.56, f.g);
		float raw_rev = max(f.r, smoothstep(0.015, 0.21, f.g));
		float reveal = smoothstep(0.02, 0.96, raw_rev + (wash + fibre) * raw_rev * (1.0 - raw_rev) * 2.4);

		float lum = dot(col, vec3(0.299, 0.587, 0.114));
		vec3 mem_col = mix(vec3(lum) * vec3(0.46, 0.43, 0.39), col * vec3(0.56, 0.53, 0.48), mix(0.32, 0.76, seen));
		col = mix(mem_col, col, clear_vis);

		// Unexplored ancient parchment shroud: suppress PBR lighting via ALBEDO *= reveal so cliffs/shadows never leak!
		vec3 shroud_col = vec3(0.115, 0.095, 0.076) + vec3(wash * 0.28 + fibre * 0.16);
		col *= reveal;
		fog_emission = max(shroud_col, vec3(0.03)) * (1.0 - reveal);
		specular *= reveal;
	}

	NORMAL = normalize(mat3(VIEW_MATRIX) * wn);
	ALBEDO = clamp(col, vec3(0.0), vec3(0.96));
	EMISSION = fog_emission;
	ROUGHNESS = roughness;
	SPECULAR = specular;
	METALLIC = 0.0;
}
