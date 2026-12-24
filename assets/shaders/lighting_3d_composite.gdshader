shader_type canvas_item;
render_mode blend_mix, unshaded;

#include "res://assets/shaders/paper_noise.gdshaderinc"

uniform sampler2D screen_tex : hint_screen_texture, filter_linear;
uniform sampler2D light_proxy_tex : filter_linear, repeat_disable;
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);

uniform float shadow_strength : hint_range(0.0, 1.5) = 0.88;
uniform float warm_lift : hint_range(0.0, 0.5) = 0.16;
uniform float fire_boost : hint_range(0.0, 2.5) = 1.28;
uniform float paper_softness : hint_range(0.0, 3.0) = 1.25;
uniform float neutral_lit : hint_range(0.2, 1.0) = 0.72;
uniform float night_factor : hint_range(0.0, 1.0) = 0.0;
uniform float weather_soften : hint_range(0.0, 1.0) = 0.0;

uniform vec3 shadow_pigment = vec3(0.46, 0.54, 0.70);
uniform vec3 sun_pigment = vec3(1.07, 1.02, 0.92);

varying vec2 world_m;

void vertex() {
	world_m = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy / 16.0;
}

void fragment() {
	vec3 base = texture(screen_tex, SCREEN_UV).rgb;
	vec2 tex_px = 1.0 / max(vec2(textureSize(light_proxy_tex, 0)), vec2(1.0));

	// Watercolor organic edge jitter so 3D proxy shadow rims soften like wet pigment on paper.
	vec2 paper_m = mod(world_m, 512.0);
	float grain_a = paper_noise(paper_m, 920.0, vec2(4.1, 11.7)) - 0.5;
	float grain_b = paper_noise(paper_m, 1740.0, vec2(19.3, 6.2)) - 0.5;
	float rad = paper_softness * (1.0 + weather_soften * 0.9);
	vec2 jitter = vec2(grain_a, grain_b) * tex_px * (0.85 * rad);

	vec2 uv0 = clamp(UV + jitter, vec2(0.001), vec2(0.999));
	vec2 d1 = vec2(tex_px.x, tex_px.y) * rad;
	vec2 d2 = vec2(tex_px.x, -tex_px.y) * rad;

	vec3 c0 = texture(light_proxy_tex, uv0).rgb;
	vec3 c1 = texture(light_proxy_tex, clamp(uv0 + d1, vec2(0.001), vec2(0.999))).rgb;
	vec3 c2 = texture(light_proxy_tex, clamp(uv0 - d1, vec2(0.001), vec2(0.999))).rgb;
	vec3 c3 = texture(light_proxy_tex, clamp(uv0 + d2, vec2(0.001), vec2(0.999))).rgb;
	vec3 c4 = texture(light_proxy_tex, clamp(uv0 - d2, vec2(0.001), vec2(0.999))).rgb;
	vec3 light_rgb = c0 * 0.36 + (c1 + c2 + c3 + c4) * 0.16;

	// Respect Fog of War: don't project unseen enemy shadows/torches through completely unexplored parchment.
	float fog_allow = 1.0;
	if (fog_rect.z > 0.0) {
		vec2 fog_uv = (world_m - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg;
			// Explored terrain still receives terrain/building light, unexplored parchment stays clean.
			fog_allow = smoothstep(0.04, 0.28, max(f.r, f.g));
		}
	}

	float luma = dot(light_rgb, vec3(0.299, 0.587, 0.114));

	// 1. Directional 3D shadow & back-slope watercolor cool glaze.
	float shade_raw = clamp((neutral_lit - luma) / max(neutral_lit, 0.05), 0.0, 1.0);
	// Slight pigment granulation inside shadow washes.
	float shade = clamp(shade_raw * (0.94 + 0.12 * (grain_a + 0.5)), 0.0, 1.0);
	float eff_shadow = shadow_strength * mix(1.0, 0.52, weather_soften) * fog_allow;
	vec3 col = base * mix(vec3(1.0), shadow_pigment, shade * eff_shadow);

	// 2. Sunlit slope / crown warm rice-paper highlight lift.
	float sunlit = smoothstep(neutral_lit, neutral_lit + 0.24, luma) * (1.0 - night_factor * 0.72) * (1.0 - weather_soften * 0.75) * fog_allow;
	col = mix(col, col * sun_pigment + vec3(0.028, 0.020, 0.006), sunlit * warm_lift);

	// 3. Warm 3D point lights (campfires, fortress torches, village hearths, raid fires).
	// At night ambient/moonlight is cool blue (R < B), so any warm amber OmniLight3D pushes R > B cleanly.
	float warm_ref = mix(light_rgb.b * 1.10, light_rgb.b * 0.88, night_factor);
	float warmth = max(0.0, light_rgb.r - warm_ref) * smoothstep(0.05, 0.32, light_rgb.r);
	float fire_intensity = clamp(warmth * fire_boost * mix(0.75, 1.85, night_factor), 0.0, 1.35) * fog_allow;
	col += base * vec3(1.25, 0.74, 0.28) * fire_intensity + vec3(0.18, 0.095, 0.022) * fire_intensity;

	COLOR = vec4(clamp(col, 0.0, 1.0), 1.0);
}
