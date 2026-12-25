shader_type canvas_item;
render_mode blend_mix, unshaded;

#include "res://assets/shaders/map_fog.gdshaderinc"

uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform vec4 hover_window = vec4(0.0);
uniform bool apply_fog_tint = true;
uniform float hover_min_alpha = 0.28;

varying vec2 world_m;

void vertex() {
	world_m = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy / 16.0;
}

void fragment() {
	vec4 src = texture(TEXTURE, UV);
	if (src.a <= 0.015) {
		discard;
	}
	// TransparentBg + ClearColor + MSAA/Linear produces premultiplied RGB; un-premultiply cleanly
	// before applying FoW tint so tree-canopy silhouettes have zero white or dark halo fringe!
	vec3 col = clamp(src.rgb / max(src.a, 0.015), vec3(0.0), vec3(1.0));
	float alpha = src.a;

	if (apply_fog_tint && fog_rect.z > 0.0) {
		vec2 fog_uv = map_fog_uv((world_m - fog_rect.xy) / fog_rect.zw, vec2(textureSize(fog_texture, 0)));
		vec4 fog = map_fog(texture(fog_texture, fog_uv).rg, world_m);
		col = mix(col, fog.rgb, fog.a);
	}

	if (hover_window.z > 0.0) {
		vec2 outside = max(abs(world_m - hover_window.xy) - hover_window.zw, vec2(0.0));
		float reveal = 1.0 - smoothstep(0.0, 1.8, length(outside));
		alpha *= mix(1.0, hover_min_alpha, reveal);
	}

	COLOR = vec4(clamp(col, 0.0, 1.0), alpha);
}
