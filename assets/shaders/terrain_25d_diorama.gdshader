shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

// Unified True-2.5D Miniature Diorama Terrain Shader:
// Renders velvety olive meadows, sandy dirt roads, fortress courtyards, animated optical rivers/fords,
// seasonal Spring/Summer/Autumn/Winter palettes, and Fog of War directly in the main 3D scene!

uniform sampler2D surface_mask_tex : filter_linear, repeat_disable; // R=rockMask, G=roadMask, B=waterDepthNorm, A=court/ford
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
varying float v_cavity_ao;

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
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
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

	// 1. Velvety olive miniature tabletop meadow grass
	float h = v_world_pos.y;
	vec3 meadow = mix(col_meadow_wet, col_meadow_mid, smoothstep(-0.5, 4.5, h + (n_macro - 0.5) * 3.0));
	meadow = mix(meadow, col_meadow_warm, smoothstep(3.5, 11.5, h + (n_macro - 0.5) * 3.5) * 0.72);
	meadow *= 0.94 + 0.12 * (n_fine * 0.55 + n_micro * 0.45);

	// Warm earthy talus skirt where sculpted 3D sandstone outcrops emerge from grass
	float talus_collar = smoothstep(0.04, 0.34, rock_mask + (n_med - 0.5) * 0.14);
	vec3 talus_col = vec3(0.56, 0.49, 0.34) * (0.94 + 0.12 * n_fine);
	vec3 col = mix(meadow, talus_col, talus_collar * 0.78);
	// Beneath solid rock cores, warm sandstone base prevents any green bleed at seams
	vec3 rock_base = vec3(0.75, 0.64, 0.47) * (0.95 + 0.10 * n_fine);
	col = mix(col, rock_base, smoothstep(0.32, 0.65, rock_mask));

	// 2. Fortress courtyard compacted earth
	float court_mask = smoothstep(0.45, 0.12, special);
	vec3 court_col = vec3(0.62, 0.54, 0.39) * (0.94 + 0.12 * n_micro);
	col = mix(col, court_col, court_mask * 0.78);

	// 3. Winding warm dirt roads with natural dusty shoulders
	float road_edge = smoothstep(0.12, 0.44, road_mask + (n_med - 0.5) * 0.18);
	float road_core = smoothstep(0.38, 0.68, road_mask + (n_fine - 0.5) * 0.12);
	vec3 dirt_shoulder = vec3(0.51, 0.42, 0.28);
	vec3 dirt_track = vec3(0.67, 0.55, 0.38) * (0.93 + 0.14 * n_micro);
	col = mix(col, dirt_shoulder, road_edge * 0.52 * (1.0 - court_mask * 0.5));
	col = mix(col, dirt_track, road_core * 0.88 * (1.0 - court_mask * 0.5));

	// 4. Winter snow cover on gentle slopes & meadows
	vec3 wn = normalize(v_world_normal);
	float roughness = 0.94;
	float specular = 0.08;
	if (season_snow > 0.01) {
		float flat_enough = smoothstep(0.72, 0.93, wn.y);
		float snow_cov = season_snow * flat_enough * smoothstep(0.18, 0.72, n_macro * 0.6 + n_med * 0.4);
		col = mix(col, vec3(0.90, 0.93, 0.96), snow_cov * 0.82 * (1.0 - road_core * 0.4));
	}

	// 5. 3D Animated Optical River & Shallow Fords
	float bank_sand = smoothstep(0.01, 0.14, water_norm) * (1.0 - smoothstep(0.14, 0.30, water_norm));
	col = mix(col, vec3(0.72, 0.64, 0.46), bank_sand * 0.72);

	float water_mask = smoothstep(0.10, 0.24, water_norm);
	if (water_mask > 0.005) {
		float ford_mask = smoothstep(0.56, 0.86, special);
		float ripple1 = _noise2(wxz * 0.55 + vec2(water_time * 0.42, -water_time * 0.28));
		float ripple2 = _noise2(wxz * 1.35 + vec2(-water_time * 0.31, water_time * 0.48));
		float wave = ripple1 * 0.6 + ripple2 * 0.4;

		vec3 shallow_col = vec3(0.32, 0.53, 0.56);
		vec3 deep_col    = vec3(0.14, 0.31, 0.42);
		vec3 ford_col    = vec3(0.48, 0.64, 0.62);
		vec3 water_col = mix(shallow_col, deep_col, smoothstep(0.18, 0.75, water_norm));
		water_col = mix(water_col, ford_col, ford_mask * 0.72);
		water_col *= (0.90 + 0.20 * wave) * water_season_tint;

		// Subtle sparkling foam streaks on current & ford shoals
		float foam = smoothstep(0.74, 0.92, wave) * (0.25 + 0.45 * ford_mask);
		water_col = mix(water_col, vec3(0.84, 0.92, 0.94), foam);

		if (season_snow > 0.35) {
			float freeze_t = smoothstep(0.35, 0.62, season_snow);
			water_col = mix(water_col, vec3(0.76, 0.85, 0.92), freeze_t * 0.78);
		}

		// Gentle animated water ripples without harsh blocky white glare!
		vec3 water_n = normalize(vec3((ripple1 - 0.5) * 0.08, 1.0, (ripple2 - 0.5) * 0.08));
		wn = normalize(mix(wn, water_n, water_mask));
		col = mix(col, water_col, water_mask);
		roughness = mix(roughness, mix(0.44, 0.55, season_snow), water_mask);
		specular = mix(specular, 0.16, water_mask);
	}

	col *= clamp(v_cavity_ao, 0.82, 1.06);

	// 6. 3D Fog of War integration (reuses existing FogOfWarLayer canopy texture!)
	if (fog_enabled && fog_rect.z > 0.0) {
		vec2 fog_uv = (wxz - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg; // r = live vision, g = explored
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
