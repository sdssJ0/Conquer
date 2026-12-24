shader_type canvas_item;
render_mode blend_mul, unshaded;

varying vec2 world_m;

void vertex() {
	world_m = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy / 16.0;
}

void fragment() {
	float edge = abs(UV.y * 2.0 - 1.0);
	float grain = sin(world_m.x * 3.6 + sin(world_m.y * 7.3)) * 0.10;
	float fibers = 0.91 + 0.09 * sin(world_m.x * 6.7 + world_m.y * 9.1);
	float wash = (1.0 - smoothstep(0.48, 1.0, edge + grain)) * fibers;
	COLOR = vec4(mix(vec3(1.0), vec3(0.59, 0.46, 0.31), COLOR.a * wash), 1.0);
}
