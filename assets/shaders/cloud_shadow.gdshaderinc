global uniform float sim_time;

global uniform float cloud_shadow_strength;
global uniform vec2 cloud_wind_mps;

float cloud_hash(vec2 cell) {
	vec3 p = fract(vec3(mod(cell, 128.0).xyx) * 0.1031);
	p += dot(p, p.yzx + 33.33);
	return fract((p.x + p.y) * p.z);
}

float cloud_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	return mix(mix(cloud_hash(i), cloud_hash(i + vec2(1.0, 0.0)), u.x),
		mix(cloud_hash(i + vec2(0.0, 1.0)), cloud_hash(i + vec2(1.0, 1.0)), u.x), u.y);
}

float cloud_light(vec2 world_m) {
	vec2 p = (world_m - cloud_wind_mps * sim_time) * 0.0085;
	float cloud = 0.68 * cloud_noise(p) + 0.32 * cloud_noise(p * 2.1 + vec2(13.4, 7.2));
	return 1.0 - cloud_shadow_strength * smoothstep(0.54, 0.80, cloud);
}
