shader_type canvas_item;
render_mode blend_mul, unshaded;

global uniform float sim_time;
varying vec3 state;

void vertex() {
	// INSTANCE_CUSTOM: r = retire_time (< 0 means persistent / active in trail),
	//                  g = fade_duration, b = kind, a = seed
	float fade_t = 0.0;
	if (INSTANCE_CUSTOM.r >= 0.0) {
		fade_t = (sim_time - INSTANCE_CUSTOM.r) / max(INSTANCE_CUSTOM.g, 0.01);
		if (fade_t >= 1.0) {
			VERTEX = vec2(0.0);
		}
	}
	state = vec3(clamp(fade_t, 0.0, 1.0), INSTANCE_CUSTOM.b, INSTANCE_CUSTOM.a);
}

// Single horseshoe U-print facing +X (toe at +q.x, open heel at -q.x).
float hoof_print(vec2 p, vec2 center, vec2 scale, float scuff) {
	vec2 q = (p - center) * scale;
	float r = length(q * vec2(0.88, 1.05));
	float outer = 1.0 - smoothstep(0.72, 1.02, r);
	float inner_cut = smoothstep(0.26, 0.50, r);
	// Open heel gap at the rear (-q.x) so it reads clearly as a U-shaped hoofprint
	float heel_gap = 1.0 - smoothstep(0.18, 0.40, abs(q.y)) * (1.0 - smoothstep(-0.08, 0.22, q.x));
	float rim = outer * max(inner_cut, 0.24) * (1.0 - (1.0 - heel_gap) * 0.85);
	// Optional rear turf scuff when cavalry is charging
	float kick = scuff * (1.0 - smoothstep(0.10, 0.58, length((q - vec2(-0.85, 0.0)) * vec2(0.75, 1.35)))) * 0.48;
	return clamp(rim + kick, 0.0, 1.0);
}

// Small oval boot print for infantry march tracks.
float boot_print(vec2 p, vec2 center, vec2 scale) {
	vec2 q = (p - center) * scale;
	float d = length(q * vec2(0.75, 1.25));
	return 1.0 - smoothstep(0.55, 0.98, d);
}

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float seed = state.z;
	float grain = fract(sin(dot(floor(UV * vec2(28.0, 16.0)) + seed, vec2(17.13, 67.7))) * 3217.84);
	float jx = (fract(seed * 13.7) - 0.5) * 0.10;
	float jy = (fract(seed * 29.3) - 0.5) * 0.10;

	float mask = 0.0;
	float base_strength = 0.34;
	if (state.y > 0.5 && state.y < 1.5) {
		// kind == 1: Infantry staggered boot prints
		vec2 bs = vec2(9.0, 6.2);
		mask = max(mask, boot_print(p, vec2(-0.58 + jx, -0.40 + jy), bs));
		mask = max(mask, boot_print(p, vec2(-0.18 - jx,  0.32 - jy), bs));
		mask = max(mask, boot_print(p, vec2( 0.22 + jx, -0.26 + jy), bs));
		mask = max(mask, boot_print(p, vec2( 0.60 - jx,  0.38 - jy), bs));
		base_strength = 0.24;
	} else {
		// kind == 0 (trot) or kind == 2 (charge): distinct staggered U-shaped hoofprints
		float is_charge = step(1.5, state.y);
		vec2 hs = mix(vec2(7.6, 3.3), vec2(7.0, 3.1), is_charge);
		mask = max(mask, hoof_print(p, vec2(-0.56 + jx, -0.34 + jy), hs, is_charge));
		mask = max(mask, hoof_print(p, vec2( 0.02 - jx,  0.34 - jy), hs, is_charge));
		mask = max(mask, hoof_print(p, vec2( 0.56 + jx, -0.28 + jy), hs, is_charge));
		base_strength = mix(0.35, 0.44, is_charge);
	}

	float fade = smoothstep(0.0, 1.0, state.x);
	float strength = base_strength * mask * mix(0.76, 1.0, grain) * (1.0 - fade);
	COLOR = vec4(mix(vec3(1.0), vec3(0.38, 0.32, 0.24), strength), 1.0);
}
