shader_type canvas_item;
render_mode blend_mix, unshaded;

#include "res://assets/shaders/cloud_shadow.gdshaderinc"
#include "res://assets/shaders/map_fog.gdshaderinc"

uniform bool shadow_pass = false;
uniform float wind_sway_amp : hint_range(0.0, 0.08) = 0.032;
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);

varying vec2 horizon_pos;
varying vec2 texture_flags;

void vertex() {
	texture_flags = INSTANCE_CUSTOM.ba;
	vec2 root_m = INSTANCE_CUSTOM.rg;
	float phase = dot(root_m, vec2(0.11, 0.07));
	float sway = sin(sim_time * 1.65 + phase) + 0.35 * sin(sim_time * 2.9 + phase * 1.7);
	float a = sway * wind_sway_amp;
	VERTEX = mat2(vec2(cos(a), sin(a)), vec2(-sin(a), cos(a))) * VERTEX;
	VERTEX += vec2(0.017, 0.008) * sway;
	horizon_pos = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy / 16.0;
}

void fragment() {
	vec2 uv = vec2(UV.x, 1.0 - UV.y);
	vec4 leaf = texture(TEXTURE, texture_flags.x > 0.5 ? uv.yx : uv);
	if (shadow_pass) {
		COLOR = vec4(0.290, 0.231, 0.169, leaf.a * 0.22);
	} else {
		float lum = dot(leaf.rgb, vec3(0.299, 0.587, 0.114));
		vec3 tint = mix(vec3(0.96, 0.99, 0.97), vec3(1.04, 1.01, 1.00), texture_flags.y);
		vec3 col = mix(leaf.rgb, leaf.rgb * tint, smoothstep(0.32, 0.55, lum)) * cloud_light(horizon_pos);
		if (fog_rect.z > 0.0) {
			vec2 uv = (horizon_pos - fog_rect.xy) / fog_rect.zw;
			vec2 visibility = texture(fog_texture, map_fog_uv(uv, vec2(textureSize(fog_texture, 0)))).rg;
			vec4 fog = map_fog(visibility, horizon_pos);
			col = mix(col, fog.rgb, fog.a);
		}
		COLOR = vec4(col, leaf.a);
	}
}
