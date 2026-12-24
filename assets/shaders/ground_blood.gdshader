shader_type canvas_item;
render_mode unshaded, blend_mul;

#include "res://assets/shaders/vfx_watercolor.gdshaderinc"

global uniform float sim_time;
uniform vec3 fresh_ink : source_color = vec3(0.545, 0.137, 0.125);
uniform vec3 oxidized_ink : source_color = vec3(0.369, 0.220, 0.173);
varying flat vec4 stain;
varying flat float age;
varying flat float peak;

void vertex() {
	stain = INSTANCE_CUSTOM;
	age = sim_time - stain.x;
	peak = COLOR.a;
	if (stain.y <= 0.0 || age < 0.0 || age >= stain.y) {
		VERTEX = vec2(0.0);
	} else {
		VERTEX *= mix(0.72, 1.0, smoothstep(0.0, 0.35, age));
	}
}

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float wash = pigment_wash(p, stain.z);
	float fade = smoothstep(0.62, 1.0, age / max(stain.y, 0.001));
	float r = length((p + vec2(0.14 * stain.w, 0.0)) * vec2(1.0, 1.17));
	r += (wash - 0.5) * 0.59 + fade * (0.27 + wash * 0.13);
	float blot = 1.0 - smoothstep(0.36, 0.71, r);
	float edge_ring = smoothstep(0.43, 0.61, r) * (1.0 - smoothstep(0.61, 0.74, r));
	float specks = 0.0;
	for (int i = 0; i < 5; i++) {
		float n = float(i);
		float spread = pigment_hash(vec2(n + 3.1, stain.z * 67.5));
		vec2 center = vec2(0.39 + n * 0.087, (spread - 0.5) * 0.86);
		float d = length((p - center) * vec2(0.69, 1.19));
		float drop = 1.0 - smoothstep(0.026, 0.085, d + fade * 0.055);
		specks = max(specks, drop * (0.32 + spread * 0.30));
	}
	float mask = max(blot * mix(0.50, 0.92, wash) + edge_ring * 0.12, specks * stain.w);
	mask *= 1.0 - smoothstep(0.84, 0.99, length(p));
	vec3 stain_col = mix(fresh_ink, oxidized_ink, smoothstep(3.5, 11.0, age));
	COLOR = vec4(mix(vec3(1.0), stain_col, clamp(mask * (1.0 - fade) * peak, 0.0, 1.0)), 1.0);
}
