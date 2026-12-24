float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}


// Wrap the lattice corners as well as their coordinates so the noise joins at the 512 m repeat.
float paper_noise(vec2 world_pos, float cells, vec2 seed) {
	vec2 p = world_pos * (cells / 512.0) + seed;
	vec2 f = fract(p);
	vec2 a = mod(floor(p), cells);
	vec2 b = mod(a + 1.0, cells);
	vec2 w = f * f * (3.0 - 2.0 * f);
	return mix(mix(hash21(a), hash21(vec2(b.x, a.y)), w.x),
		mix(hash21(vec2(a.x, b.y)), hash21(b), w.x), w.y);
}
