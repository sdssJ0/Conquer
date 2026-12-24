shader_type canvas_item;
render_mode unshaded;

#include "res://assets/shaders/paper_noise.gdshaderinc"
uniform vec2 paper_origin;
uniform sampler2D grain_tex : repeat_enable, filter_linear_mipmap;

void fragment() {
	// One texel per chunk. Limit the interpolated front to the local
	// readiness so a missing neighbour never shows the viewport clear color.
	vec2 cell = UV / TEXTURE_PIXEL_SIZE;
	vec2 p = paper_origin + cell * 64.0;
	// Include diagonal neighbours at concave corners. A single bilinear
	// sample there can report 75% coverage even over an empty cell.
	vec2 d = TEXTURE_PIXEL_SIZE * 0.22;
	float nearby = min(min(texture(TEXTURE, UV + d).r, texture(TEXTURE, UV - d).r),
		min(texture(TEXTURE, UV + vec2(d.x, -d.y)).r, texture(TEXTURE, UV + vec2(-d.x, d.y)).r));
	float wet = paper_noise(p, 31.0, vec2(3.7, 2.9)) * 0.55
		+ paper_noise(p, 86.0, vec2(7.4, 5.1)) * 0.30
		+ paper_noise(p, 227.0, vec2(1.1, 6.7)) * 0.15;
	float grain = texture(grain_tex, p / 256.0).r - 0.8845;
	float front = nearby - 0.61 - wet * 0.275 - clamp(grain, -0.09, 0.09) * 0.40;
	float dry = smoothstep(-0.065, 0.055, front);
	vec3 paper = vec3(0.926, 0.875, 0.741) * (1.0 + grain * 0.55 + (wet - 0.5) * 0.045);
	paper *= 1.0 - 0.115 * (1.0 - smoothstep(0.0, 0.045, abs(front + 0.025)));
	COLOR = vec4(paper, 1.0 - dry);
}
