float pigment_hash(vec2 p) {
	vec3 q = fract(vec3(p.xyx) * 0.1031);
	q += dot(q, q.yzx + 33.33);
	return fract((q.x + q.y) * q.z);
}


float pigment_noise(vec2 p) {
	vec2 cell = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	return mix(mix(pigment_hash(cell), pigment_hash(cell + vec2(1.0, 0.0)), f.x),
		mix(pigment_hash(cell + vec2(0.0, 1.0)), pigment_hash(cell + 1.0), f.x), f.y);
}


float pigment_wash(vec2 p, float seed) {
	vec2 offset = vec2(seed * 67.3, seed * 131.7);
	return pigment_noise(p * 3.5 + offset) * 0.69
		+ pigment_noise(p * 8.0 - offset.yx) * 0.31;
}
