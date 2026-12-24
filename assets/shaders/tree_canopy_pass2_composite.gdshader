shader_type canvas_item;
render_mode blend_mix, unshaded;

#include "res://assets/shaders/cloud_shadow.gdshaderinc"
#include "res://assets/shaders/map_fog.gdshaderinc"
#include "res://assets/shaders/paper_noise.gdshaderinc"

uniform bool shadow_pass = false;
uniform sampler2D canopy_buffer : filter_linear, repeat_disable;
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform vec2 shadow_uv;
uniform float pixels_per_meter = 16.0;
uniform float rim_width_world : hint_range(0.08, 0.45) = 0.22;
uniform float pigment_rim_depth : hint_range(0.0, 0.65) = 0.38;
uniform float canopy_opacity : hint_range(0.75, 1.0) = 0.97;
uniform vec4 hover_window = vec4(0.0);
uniform float parchment_grain_strength : hint_range(0.0, 0.12) = 0.055;
uniform vec3 season_tree_tint = vec3(1.0, 1.0, 1.0);
uniform float season_autumn : hint_range(0.0, 1.0) = 0.0;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform vec3 atmo_tint = vec3(1.0, 1.0, 1.0);

varying vec2 world_m;

void vertex() {
	world_m = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy / 16.0;
}

float edge_weight(vec2 uv) {
	// Extend the boundary texels beyond the visible screen so panning never draws a viewport-edge rim.
	return texture(canopy_buffer, uv).a;
}

void fragment() {
	vec2 uv = UV;
	if (shadow_pass) {
		vec2 pos = uv - shadow_uv;
		if (any(lessThan(pos, vec2(0.0))) || any(greaterThan(pos, vec2(1.0)))) {
			discard;
		}
		float a = smoothstep(0.011, 0.048, edge_weight(pos));
		COLOR = vec4(0.325, 0.275, 0.196, a * 0.19);
	} else {
		vec4 buffer = texture(canopy_buffer, uv);
		float a = smoothstep(0.009, 0.033, buffer.a);
		if (a <= 0.001) {
			discard;
		}
		vec3 col = buffer.rgb / max(buffer.a, 0.0001);
		vec2 paper = mod(world_m, 512.0);
		float rim_noise = paper_noise(paper, 741.0, vec2(3.1, 5.2));
		float width = clamp(rim_width_world * pixels_per_meter, 1.15, 4.6) * mix(0.78, 1.23, rim_noise);
		vec2 px = vec2(width) / vec2(textureSize(canopy_buffer, 0));
		vec2 d = px * 0.7071;
		float boundary = min(min(edge_weight(uv + vec2(px.x, 0.0)), edge_weight(uv - vec2(px.x, 0.0))),
			min(edge_weight(uv + vec2(0.0, px.y)), edge_weight(uv - vec2(0.0, px.y))));
		boundary = min(boundary, min(min(edge_weight(uv + d), edge_weight(uv - d)),
			min(edge_weight(uv + vec2(d.x, -d.y)), edge_weight(uv + vec2(-d.x, d.y)))));
		float rim = a * (1.0 - smoothstep(0.008, 0.028, boundary));
		col *= mix(vec3(1.0), vec3(0.65, 0.61, 0.53), rim * pigment_rim_depth * (0.65 + 0.35 * rim_noise));
		float grain = paper_noise(paper, 1229.0, vec2(0.0)) * 0.65 + paper_noise(paper, 2662.0, vec2(31.4, 17.8)) * 0.35;
		col *= mix(1.0 - parchment_grain_strength, 1.0 + parchment_grain_strength * 0.65, grain);
		// Seasonal watercolor foliage transformation (muted antique Autumn ochre/sienna/russet & Winter snow-dusted crowns).
		if (season_autumn > 0.005) {
			float patch_a = paper_noise(paper, 26.0, vec2(11.3, 5.7));
			float patch_b = paper_noise(paper, 63.0, vec2(27.1, 13.4));
			float lum = dot(col, vec3(0.299, 0.587, 0.114));
			vec3 ochre_col = vec3(0.62, 0.47, 0.22) * (0.68 + 0.46 * lum);
			vec3 sienna_col = vec3(0.55, 0.30, 0.16) * (0.66 + 0.46 * lum);
			vec3 russet_col = vec3(0.45, 0.19, 0.14) * (0.68 + 0.44 * lum);
			vec3 aut = mix(ochre_col, sienna_col, smoothstep(0.28, 0.72, patch_a));
			aut = mix(aut, russet_col, smoothstep(0.62, 0.88, patch_b) * 0.72);
			// Keep ~25% darker evergreen conifers natural green for painterly variety.
			float decid = smoothstep(0.20, 0.48, patch_a * 0.7 + patch_b * 0.3);
			col = mix(col, aut, season_autumn * decid * 0.84);
		}
		if (season_snow > 0.005) {
			float frost = paper_noise(paper, 41.0, vec2(5.1, 19.3));
			float crown_cap = smoothstep(0.32, 0.78, dot(col, vec3(0.3, 0.55, 0.15)) + frost * 0.36);
			col = mix(col, vec3(0.92, 0.945, 0.975), season_snow * crown_cap * 0.68);
		}
		col *= season_tree_tint * atmo_tint;
		col *= cloud_light(world_m);
		if (fog_rect.z > 0.0) {
			vec2 fog_uv = map_fog_uv((world_m - fog_rect.xy) / fog_rect.zw, vec2(textureSize(fog_texture, 0)));
			vec4 fog = map_fog(texture(fog_texture, fog_uv).rg, world_m);
			col = mix(col, fog.rgb, fog.a);
		}
		float opacity = canopy_opacity;
		if (hover_window.z > 0.0) {
			vec2 outside = max(abs(world_m - hover_window.xy) - hover_window.zw, vec2(0.0));
			float reveal = 1.0 - smoothstep(0.0, 1.8, length(outside));
			opacity = mix(opacity, 0.30, reveal);
		}
		COLOR = vec4(clamp(col, 0.0, 1.0), a * opacity);
	}
}
