shader_type canvas_item;
render_mode blend_mix, unshaded;

global uniform float sim_time;
varying vec2 age_life;
varying vec2 shadow_dir;

void vertex() {
	age_life = vec2(sim_time - INSTANCE_CUSTOM.r, INSTANCE_CUSTOM.g);
	shadow_dir = INSTANCE_CUSTOM.ba;
	if (age_life.x < 0.0 || age_life.x > age_life.y) {
		VERTEX = vec2(0.0);
	}
}

float segment_distance(vec2 p, vec2 a, vec2 b) {
	vec2 ab = b - a;
	return length(p - a - ab * clamp(dot(p - a, ab) / dot(ab, ab), 0.0, 1.0));
}

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float wobble = 0.052 * sin(age_life.x * 180.0) * exp(-age_life.x * 47.0);
	vec2 tip = vec2(0.56, -0.08);
	vec2 tail = vec2(-0.63, -0.29 + wobble);
	float shaft = segment_distance(p, tip, tail);
	float shadow = segment_distance(p, tip, tail + shadow_dir * 0.30);
	float aa = max(fwidth(shaft), 0.015);
	float ink = 1.0 - smoothstep(0.035 - aa * 0.45, 0.035 + aa * 0.45, shaft);
	float cast = 1.0 - smoothstep(0.024 - aa * 0.45, 0.024 + aa * 0.45, shadow);
	float fade = 1.0 - smoothstep(age_life.y - 3.0, age_life.y, age_life.x);
	COLOR = vec4(vec3(0.231, 0.180, 0.133), max(ink * 0.84, cast * 0.22) * fade);
}
