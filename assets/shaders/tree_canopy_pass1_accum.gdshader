shader_type canvas_item;
render_mode blend_add, unshaded;

global uniform float sim_time;
uniform float wind_sway_amp : hint_range(0.0, 0.06) = 0.026;
uniform float blend_edge_softness : hint_range(0.04, 0.16) = 0.095;
// The RenderingDevice canvas backend multiplies both RGB and alpha by SRC_ALPHA.
uniform bool alpha_uses_src_alpha = true;
varying float diagonal_flip;
varying vec3 pigment;

void vertex() {
	pigment = COLOR.rgb;
	diagonal_flip = INSTANCE_CUSTOM.b;
	float phase = dot(INSTANCE_CUSTOM.rg, vec2(0.11, 0.07));
	float sway = sin(sim_time * 1.55 + phase) + 0.32 * sin(sim_time * 2.7 + phase * 1.6);
	float a = sway * wind_sway_amp;
	VERTEX = mat2(vec2(cos(a), sin(a)), vec2(-sin(a), cos(a))) * VERTEX;
	VERTEX += vec2(0.022, 0.011) * sway;
}

void fragment() {
	vec2 uv = vec2(UV.x, 1.0 - UV.y);
	uv = diagonal_flip > 0.5 ? uv.yx : uv;
	vec4 src = texture(TEXTURE, uv);
	if (src.a <= 0.03) {
		discard;
	}
	vec2 x = vec2(blend_edge_softness, 0.0);
	vec2 y = x.yx;
	vec2 d = (x + y) * 0.42;
	vec4 inner = vec4(texture(TEXTURE, uv + d).a, texture(TEXTURE, uv - d).a,
		texture(TEXTURE, uv + vec2(d.x, -d.y)).a, texture(TEXTURE, uv + vec2(-d.x, d.y)).a);
	float outer = 0.25 * (texture(TEXTURE, uv + x).a + texture(TEXTURE, uv - x).a
		+ texture(TEXTURE, uv + y).a + texture(TEXTURE, uv - y).a);
	float lum = dot(src.rgb, vec3(0.299, 0.587, 0.114));
	// Remove paper-edge ink before blending. A bright neutral wash replaces the narrow dark rim.
	float edge = 1.0 - smoothstep(0.22, 0.92, min(min(inner.x, inner.y), min(inner.z, inner.w)));
	lum = mix(lum, max(lum, 0.82), edge);
	float shade = clamp(lum / 0.88, 0.65, 1.12);
	vec3 wash = pigment * mix(vec3(0.78, 0.80, 0.76), vec3(1.09, 1.08, 1.03), smoothstep(0.65, 1.10, shade));
	float profile = smoothstep(0.05, 0.76, src.a)
		* (0.12 + 0.34 * dot(inner, vec4(0.25)) + 0.54 * outer);
	float weight = 0.25 * profile * profile;
	if (alpha_uses_src_alpha) {
		float amplitude = sqrt(weight);
		COLOR = vec4(wash * amplitude, amplitude);
	} else {
		COLOR = vec4(wash, weight);
	}
}
