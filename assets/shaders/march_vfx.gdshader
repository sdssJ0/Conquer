shader_type canvas_item;
render_mode unshaded, blend_mix;

#include "res://assets/shaders/vfx_watercolor.gdshaderinc"

global uniform float sim_time;
varying vec4 ink;
varying float age_fraction;
varying flat float seed;
varying flat float ripple;

void vertex() {
	// Instance X follows velocity, with its length giving the base radius in pixels.
	float life = INSTANCE_CUSTOM.y;
	float u = (sim_time - INSTANCE_CUSTOM.x) / max(life, 0.001);
	float drift = INSTANCE_CUSTOM.w;
	ripple = drift < 0.0 ? 1.0 : 0.0;
	ink = COLOR;
	seed = INSTANCE_CUSTOM.z;
	age_fraction = clamp(u, 0.0, 1.0);
	if (life <= 0.0 || u < 0.0 || u >= 1.0) {
		VERTEX = vec2(0.0);
	} else if (ripple > 0.5) {
		VERTEX *= mix(0.23, 1.0, pow(u, 0.75));
		VERTEX.x += -drift * u;
	} else {
		VERTEX *= mix(0.65, 1.85, pow(u, 0.7));
		VERTEX.x += drift * life * (1.0 - exp(-2.8 * u)) / 2.8;
	}
}

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float u = age_fraction;
	float alpha;
	if (ripple > 0.5) {
		float angle = atan(p.y, p.x);
		float r = length(p) + 0.025 * sin(angle * 5.0 + seed * 19.0 + u * 2.0);
		float width = mix(0.12, 0.023, u);
		float aa = max(fwidth(r) * 0.65, 0.012);
		float main_ring = 1.0 - smoothstep(width * 0.35, width + aa, abs(r - 0.85));
		float echo = 1.0 - smoothstep(width * 0.28, width * 0.76 + aa, abs(r - 0.65));
		float broken_wash = 0.69 + 0.31 * sin(angle * 3.0 - seed * 12.0 + u);
		alpha = (main_ring + echo * 0.38) * broken_wash * smoothstep(0.0, 0.10, u) * pow(1.0 - u, 1.34);
		alpha *= 1.0 - smoothstep(0.91, 1.0, length(p));
	} else {
		float wash = pigment_wash(p, seed);
		float r = length(p) + (wash - 0.5) * mix(0.59, 0.40, u);
		float body = 1.0 - smoothstep(0.22, 0.89, r);
		float fiber = pigment_noise(vec2(p.x * 22.0, p.y * 56.0) + seed * 23.0);
		alpha = body * mix(0.54, 1.22, wash) * mix(0.91, 1.06, fiber)
			* smoothstep(0.0, 0.14, u) * pow(1.0 - u, 1.55);
	}
	COLOR = vec4(ink.rgb, clamp(alpha * ink.a, 0.0, 1.0));
}
