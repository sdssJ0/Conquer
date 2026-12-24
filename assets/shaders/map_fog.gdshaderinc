uniform sampler2D fog_paper : repeat_enable, filter_linear_mipmap;

vec4 map_fog(vec2 visibility, vec2 world_m) {
	float wash = textureLod(fog_paper, world_m / 156.0, 1.0).r - 0.885;
	float fibre = textureLod(fog_paper, world_m / 48.0, 0.0).r - 0.885;
	vec3 unexplored = vec3(0.254, 0.212, 0.172) + wash * 0.62 + fibre * 0.38;
	vec4 hidden = vec4(0.14, 0.11, 0.08, 0.54);
	vec4 obscured = vec4(0.20, 0.16, 0.12, 0.22);
	float seen = smoothstep(0.08, 0.24, visibility.g);
	float clear = smoothstep(0.34, 0.56, visibility.g);
	vec4 explored = mix(mix(hidden, obscured, seen), vec4(0.0), clear);
	// Live sight has a finer grid than the permanent exploration mask.
	float reveal = max(visibility.r, smoothstep(0.015, 0.21, visibility.g));
	return mix(vec4(unexplored, 1.0), explored, smoothstep(0.02, 0.98, reveal + (wash + fibre) * reveal * (1.0 - reveal) * 3.0));
}

vec2 map_fog_uv(vec2 uv, vec2 tex_size) {
	return clamp(uv, 0.5 / tex_size, 1.0 - 0.5 / tex_size);
}
