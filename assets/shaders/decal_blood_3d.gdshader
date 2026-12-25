shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled, unshaded;

// 3D Spatial Port of Conquerer's 2D ground_blood_multiply.gdshader & river_blood_plume.gdshader:
// - Land mode (COLOR.a < 0.5): organic FBM watercolor splatter + pigment settling outer ring + 3 directional droplets +
//   4-stage oxidation (#8B2320 fresh crimson -> #5E382C dried rust-brown) + paper-grain erosion fadeout!
// - Water mode (COLOR.a >= 0.5): curling translucent liquid blood wisps drifting downstream along river flow!
//
// INSTANCE_CUSTOM:
//   r = spawn_sim_time
//   g = lifetime (16..28s land, 7..12s river)
//   b = seed [0..1]
//   a = intensity (1.0 fatal, 0.72 heavy wound)

global uniform float sim_time;

uniform vec3 fresh_blood_color    : source_color = vec3(0.545, 0.137, 0.125); // #8B2320
uniform vec3 oxidized_blood_color : source_color = vec3(0.369, 0.220, 0.173); // #5E382C
uniform vec3 shallow_crimson      : source_color = vec3(0.580, 0.118, 0.135);
uniform vec3 dilute_rose          : source_color = vec3(0.640, 0.220, 0.245);
uniform vec3 deep_indigo_red      : source_color = vec3(0.295, 0.175, 0.275);

varying float v_age;
varying float v_u;
varying float v_seed;
varying float v_intensity;
varying float v_is_water;
varying float v_depth_norm;

float _hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.5);
	return fract(p.x * p.y);
}

float _noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(_hash21(i), _hash21(i + vec2(1.0, 0.0)), f.x),
		mix(_hash21(i + vec2(0.0, 1.0)), _hash21(i + vec2(1.0, 1.0)), f.x),
		f.y
	);
}

float _fbm2(vec2 p) {
	return _noise(p) * 0.62 + _noise(p * 2.25 + vec2(11.7, 5.3)) * 0.38;
}

void vertex() {
	float spawn_t = INSTANCE_CUSTOM.r;
	float life = max(INSTANCE_CUSTOM.g, 0.001);
	v_seed = INSTANCE_CUSTOM.b;
	v_intensity = clamp(INSTANCE_CUSTOM.a, 0.3, 1.2);
	v_is_water = COLOR.a;
	v_depth_norm = COLOR.b;

	v_age = sim_time - spawn_t;
	v_u = v_age / life;

	if (v_u < 0.0 || v_u > 1.0) {
		VERTEX = vec3(0.0);
	} else if (v_is_water < 0.5) {
		float bloom_t = clamp(v_age / 0.35, 0.0, 1.0);
		VERTEX *= mix(0.72, 1.0, 1.0 - pow(1.0 - bloom_t, 3.0));
	} else {
		// River blood plume expands softly as it disperses in water
		float spread = mix(0.65, 1.45, smoothstep(0.0, 0.85, v_u));
		VERTEX.xz *= vec2(spread * 1.35, spread * 0.92);
	}
}

void fragment() {
	if (v_u < 0.0 || v_u > 1.0) {
		discard;
	}

	vec2 p = UV * 2.0 - 1.0;

	if (v_is_water >= 0.5) {
		// Translucent curling liquid plume in water (exact 2D river_blood_plume logic)
		float age = v_u;
		float tail = 1.0 - smoothstep(-0.92, 0.55, p.x);
		float seed = v_seed * 31.0;
		float drift = p.x * 2.4 - age * 2.6 + seed;
		float curl_a = _noise(vec2(drift, p.y * 2.2 + seed + 5.8)) - 0.5;
		float curl_b = _noise(vec2(drift * 1.95 + 3.7, p.y * 3.6 + seed + curl_a * 1.4)) - 0.5;
		vec2 q = vec2(
			p.x - 0.14 * curl_b * (0.4 + 0.6 * tail),
			p.y - (0.28 + tail * 0.52) * curl_a - 0.24 * curl_b
		);
		float mist = _fbm2(vec2(q.x * 2.8 - age * 2.1 + seed, q.y * 5.2 + seed * 0.7));
		float fine = _noise(vec2(q.x * 5.4 - age * 3.0 + seed, q.y * 9.5 + seed));
		float core = exp(-3.4 * (q.x - 0.20) * (q.x - 0.20) - 6.2 * q.y * q.y);
		float split = (0.10 + 0.36 * tail) * (0.50 + mist);
		float a = q.y + split + curl_b * 0.22;
		float b = q.y - split * 0.78 + curl_a * 0.26;
		float tendrils = 0.68 * exp(-30.0 * a * a) + 0.52 * exp(-64.0 * b * b);
		float veil = exp(-1.55 * q.x * q.x - 2.9 * q.y * q.y);
		float wisp_mask = smoothstep(0.12 + 0.34 * age, 0.70 + 0.26 * age, mist * 0.72 + fine * 0.28);
		float density = core * (0.46 + 0.42 * mist) * (1.0 - 0.45 * age)
			+ tendrils * (0.22 + 0.78 * tail) * wisp_mask
			+ veil * (0.20 + 0.16 * mist) * (1.0 - 0.35 * age);
		float edge = (1.0 - smoothstep(0.62, 0.99, abs(p.x))) * (1.0 - smoothstep(0.64, 0.99, abs(p.y)));
		float dilution = (1.0 - smoothstep(0.40, 1.0, age)) / (1.0 + 2.25 * age);
		float liquid_alpha = smoothstep(0.0, 0.06, age) * edge * v_intensity * dilution * clamp(pow(density, 1.08), 0.0, 0.72);
		if (liquid_alpha < 0.008) {
			discard;
		}
		float thin_edge = clamp(1.0 - density * 1.15, 0.0, 1.0);
		vec3 base_col = mix(shallow_crimson, dilute_rose, thin_edge * 0.55);
		float deep_t = clamp(0.45 * v_depth_norm + 0.48 * age + 0.15 * thin_edge, 0.0, 1.0);
		ALBEDO = mix(base_col, deep_indigo_red, deep_t);
		ALPHA = clamp(liquid_alpha, 0.0, 0.62);
	} else {
		// Land mode: exact 2D ground_blood_multiply FBM splatter + pigment edge ring + 3 droplets + oxidation + erosion fade!
		vec2 s_off = vec2(v_seed * 41.3, v_seed * 17.9);
		float n_shape = _fbm2(p * 2.6 + s_off);
		float n_paper = _noise(p * 8.5 + s_off * 1.7);

		float d_main = length((p - vec2(-0.12, 0.0)) * vec2(0.95, 1.15)) + (n_shape - 0.5) * 0.42;
		float main_mask = 1.0 - smoothstep(0.42, 0.68, d_main);
		float edge_ring = smoothstep(0.32, 0.52, d_main) * (1.0 - smoothstep(0.52, 0.68, d_main));

		float drop1 = 1.0 - smoothstep(0.10, 0.17, length(p - vec2(0.52 + (v_seed - 0.5) * 0.16, 0.22 * (fract(v_seed * 7.1) - 0.5))));
		float drop2 = 1.0 - smoothstep(0.07, 0.13, length(p - vec2(0.72, 0.46 * (fract(v_seed * 13.3) - 0.5))));
		float drop3 = 1.0 - smoothstep(0.06, 0.12, length(p - vec2(0.38, -0.42 * (0.3 + 0.7 * fract(v_seed * 5.7)))));
		float mask = clamp(main_mask + (drop1 + drop2 + drop3) * 0.85, 0.0, 1.0);

		float ox_t = smoothstep(3.5, 11.0, v_age);
		vec3 stain_col = mix(fresh_blood_color, oxidized_blood_color, ox_t);
		stain_col *= (1.0 - edge_ring * 0.24);

		float fade = smoothstep(0.62, 1.0, v_u);
		float erode = smoothstep(fade * 0.85, fade * 0.85 + 0.22, mask * (0.65 + 0.35 * n_paper));
		float strength = mask * erode * (1.0 - fade) * 0.84 * v_intensity;

		if (strength < 0.01) {
			discard;
		}
		ALBEDO = stain_col;
		ALPHA = clamp(strength, 0.0, 0.88);
	}
}
