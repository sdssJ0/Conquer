shader_type spatial;
render_mode cull_back, diffuse_burley, specular_disabled;

// True-2.5D Monumental Sculpted Sandstone Monolith Shader:
// Broad, clean cream-ivory flat shelf tops + steep chiseled ochre/slate cliff walls
// matching the 2.5D miniature wargame concept art, with FoW & Winter snow caps!

uniform vec3 col_rock_top   : source_color = vec3(0.84, 0.74, 0.56); // Warm sunlit limestone/sandstone shelf
uniform vec3 col_rock_wall  : source_color = vec3(0.62, 0.51, 0.37); // Steeper chiseled cliff wall
uniform vec3 col_rock_foot  : source_color = vec3(0.50, 0.42, 0.30); // Earthy cliff base weathering
uniform float facet_var_amp : hint_range(0.0, 0.16) = 0.075;
uniform float drybrush_lift : hint_range(0.0, 0.25) = 0.12;
uniform float crevice_shade : hint_range(0.0, 0.30) = 0.14;
uniform float season_snow   : hint_range(0.0, 1.0) = 0.0;

uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_vcol; // R=facetVar, G=convexRidge, B=cavityAO, A=heightNorm

float _hash31(vec3 p) {
	p = fract(p * 0.1031);
	p += dot(p, p.yzx + 33.33);
	return fract((p.x + p.y) * p.z);
}

float _noise3(vec3 x) {
	vec3 i = floor(x);
	vec3 f = fract(x);
	f = f * f * (3.0 - 2.0 * f);
	float n000 = _hash31(i + vec3(0.0, 0.0, 0.0));
	float n100 = _hash31(i + vec3(1.0, 0.0, 0.0));
	float n010 = _hash31(i + vec3(0.0, 1.0, 0.0));
	float n110 = _hash31(i + vec3(1.0, 1.0, 0.0));
	float n001 = _hash31(i + vec3(0.0, 0.0, 1.0));
	float n101 = _hash31(i + vec3(1.0, 0.0, 1.0));
	float n011 = _hash31(i + vec3(0.0, 1.0, 1.0));
	float n111 = _hash31(i + vec3(1.0, 1.0, 1.0));
	return mix(
		mix(mix(n000, n100, f.x), mix(n010, n110, f.x), f.y),
		mix(mix(n001, n101, f.x), mix(n011, n111, f.x), f.y),
		f.z
	);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_vcol = COLOR;
}

void fragment() {
	// True crisp geometric flat normal per rock slab (minimal grain so slabs stay monumental & clean!)
	vec3 nw = normalize(v_world_normal);
	float grain = _noise3(v_world_pos * vec3(0.45, 0.85, 0.45));
	float fine  = _noise3(v_world_pos * vec3(1.65, 2.20, 1.65));

	float facet_var = v_vcol.r;
	float curv      = v_vcol.g;
	float ao        = v_vcol.b;
	float h_norm    = v_vcol.a;

	// Architectural contrast: bright warm cream shelf tops vs darker chiseled cliff walls
	float wall_t = smoothstep(0.12, 0.58, 1.0 - max(nw.y, 0.0));
	vec3 col = mix(col_rock_top, col_rock_wall, wall_t);
	// Slight earthy darkening near low mountain skirt + pale alpine limestone lift on towering 30m+ peaks
	col = mix(col_rock_foot, col, smoothstep(0.0, 0.28, h_norm));
	float alpine_t = smoothstep(0.58, 0.96, h_norm);
	vec3 alpine_top  = vec3(0.86, 0.83, 0.76);
	vec3 alpine_wall = vec3(0.55, 0.52, 0.47);
	col = mix(col, mix(alpine_top, alpine_wall, wall_t), alpine_t * 0.55);

	// Per-slab mineral tone variation + drybrush convex ridge edge + subtle recessed gully AO
	float ridge = smoothstep(0.54, 0.86, curv);
	float gully = 1.0 - smoothstep(0.16, 0.46, curv);
	col *= 1.0 + (facet_var - 0.5) * 2.0 * facet_var_amp;
	col *= 0.94 + 0.12 * (grain * 0.65 + fine * 0.35);
	col *= clamp(ao, 0.78, 1.06);
	col += vec3(0.12, 0.10, 0.07) * ridge * drybrush_lift;
	col *= 1.0 - gully * crevice_shade;

	// High-altitude frost dusting on towering peaks (>36m) + full winter snow on shelves
	float high_frost = smoothstep(0.76, 1.0, h_norm) * smoothstep(0.72, 0.92, nw.y) * 0.42;
	float snow_amt = max(season_snow * smoothstep(0.68, 0.90, nw.y) * smoothstep(0.25, 0.75, grain) * 0.84, high_frost);
	if (snow_amt > 0.01) {
		col = mix(col, vec3(0.90, 0.93, 0.96), snow_amt);
	}

	// 3D Fog of War integration
	if (fog_enabled && fog_rect.z > 0.0) {
		vec2 fog_uv = (v_world_pos.xz - fog_rect.xy) / fog_rect.zw;
		if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
			vec2 f = texture(fog_texture, fog_uv).rg;
			float explored_dim = mix(0.26, 0.62, smoothstep(0.05, 0.45, f.g));
			float vis_factor = mix(explored_dim, 1.0, smoothstep(0.15, 0.55, f.r));
			col *= mix(vec3(0.32, 0.35, 0.40), vec3(1.0), vis_factor);
		}
	}

	NORMAL = normalize(mat3(VIEW_MATRIX) * nw);
	ALBEDO = clamp(col, vec3(0.04), vec3(0.96));
	ROUGHNESS = 0.95;
	METALLIC = 0.0;
}
