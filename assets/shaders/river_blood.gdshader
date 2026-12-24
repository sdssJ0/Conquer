shader_type canvas_item;
render_mode unshaded, blend_mix;

#include "res://assets/shaders/vfx_watercolor.gdshaderinc"

global uniform float sim_time;
uniform vec3 fresh_ink : source_color = vec3(0.48, 0.105, 0.14);
uniform vec3 diluted_ink : source_color = vec3(0.41, 0.21, 0.26);
varying flat float age_fraction;
varying flat float seed;
varying flat float concentration;
varying flat float opacity;

void vertex() {
	vec4 data = INSTANCE_CUSTOM;
	float u = (sim_time - data.x) / max(data.y, 0.001);
	age_fraction = clamp(u, 0.0, 1.0);
	seed = data.z;
	concentration = data.w;
	opacity = COLOR.a;
	if (data.y <= 0.0 || u < 0.0 || u >= 1.0) {
		VERTEX = vec2(0.0);
	}
}

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float u = age_fraction;
	float wash = pigment_wash(p + vec2(u * 0.66, u * 0.16), seed);
	float curl = sin(p.x * 5.2 - u * 4.3 + seed * 13.0) * mix(0.12, 0.21, u);
	float across = p.y + curl + (wash - 0.5) * 0.36;
	float along = 1.0 - smoothstep(0.28, 0.99, abs(p.x));
	float plume = 1.0 - smoothstep(0.14, 0.76, abs(across));
	float filaments = 1.0 - smoothstep(0.04, 0.21, abs(abs(across) - 0.24));
	float threads = max(plume * mix(0.44, 0.83, wash), filaments * 0.62);
	float dilution = smoothstep(0.0, 0.036, u) * pow(1.0 - u, mix(2.12, 1.42, concentration));
	float edge = 1.0 - smoothstep(0.79, 1.0, abs(p.y));
	COLOR = vec4(mix(fresh_ink, diluted_ink, smoothstep(0.07, 0.87, u)),
		threads * along * edge * dilution * opacity);
}
