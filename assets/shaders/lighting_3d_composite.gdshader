shader_type canvas_item;
render_mode blend_mix, unshaded;

// Chromatic 3-temperature 3D Diorama Lighting Composite (AgX-calibrated + decoupled fire pools).
// Preserves full 3D RGB light chroma (warm sunlit facets, cool cobalt cast shadows, warm ochre bounce,
// tight SSAO crevices) without smearing crisp knife-cut rock facets.

uniform sampler2D screen_tex : hint_screen_texture, filter_linear;
uniform sampler2D light_proxy_tex : filter_linear, repeat_disable;
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);

uniform vec3 neutral_rgb = vec3(0.68, 0.67, 0.64);
uniform float light_contrast : hint_range(0.5, 1.8) = 1.22;
uniform float night_factor : hint_range(0.0, 1.0) = 0.0;
uniform float weather_soften : hint_range(0.0, 1.0) = 0.0;
uniform float fire_glow_boost : hint_range(0.0, 2.0) = 0.85;

uniform int fire_count = 0;
uniform vec4 fire_pools[12]; // xy = world_m, z = radius_m, w = intensity

varying vec2 world_m;

void vertex() {
	world_m = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy / 16.0;
}

void fragment() {
	vec3 base = texture(screen_tex, SCREEN_UV).rgb;
	vec3 light_rgb = texture(light_proxy_tex, clamp(UV, vec2(0.0005), vec2(0.9995))).rgb;

	// Respect Fog of War: keep completely unexplored parchment untouched.
	float fog_allow = 1.0;
	if (fog_rect.z > 0.0) {
		vec2 fog_uv = (world_m - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg;
			fog_allow = smoothstep(0.04, 0.26, max(f.r, f.g));
		}
	}

	// Decoupled smooth radial firelight pools (campfires, fortress torches, village hearths, raid fires).
	// Never confused with warm sunlit sandstone or warm ochre bounce light!
	float fire_halo = 0.0;
	for (int i = 0; i < 12; i++) {
		if (i >= fire_count) break;
		vec4 fp = fire_pools[i];
		float dist = length(world_m - fp.xy);
		float falloff = 1.0 - smoothstep(0.0, max(fp.z, 1.0), dist);
		fire_halo += falloff * falloff * fp.w;
	}
	fire_halo = clamp(fire_halo, 0.0, 1.35) * fog_allow;

	// Chromatic light ratio preserving 3D warm sunlight, cool cobalt cast shadows, warm ochre bounce & SSAO.
	vec3 ratio = light_rgb / max(neutral_rgb, vec3(0.06));
	// Gentle contrast shaping around 1.0 so sunlit rock ridges glow crisply and cobalt shadows stay rich.
	ratio = pow(max(ratio, vec3(0.04)), vec3(light_contrast));
	ratio = clamp(ratio, vec3(0.24, 0.28, 0.36), vec3(1.42, 1.38, 1.32));

	// Inside campfire/torchlight pools, soften harsh directional shadow drop-off so pools feel warm & open.
	float shadow_lift = clamp(fire_halo * 0.55, 0.0, 0.55);
	ratio = mix(ratio, max(ratio, vec3(0.88, 0.78, 0.64)), shadow_lift);

	// Apply night cool atmospheric attenuation cleanly on top of 3D moonlight ratio.
	vec3 night_mod = mix(vec3(1.0), vec3(0.62, 0.70, 0.88), night_factor * 0.72);
	vec3 eff_ratio = mix(vec3(1.0), ratio * night_mod, fog_allow);

	vec3 col = base * eff_ratio;

	// Warm glowing amber pool from campfires / castle torches / raided villages.
	col += (base * vec3(0.95, 0.56, 0.20) + vec3(0.11, 0.055, 0.014)) * fire_halo * fire_glow_boost * mix(0.55, 1.15, night_factor);

	COLOR = vec4(clamp(col, 0.0, 1.0), 1.0);
}
