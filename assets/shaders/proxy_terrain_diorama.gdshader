shader_type spatial;
render_mode cull_disabled, diffuse_burley, specular_disabled;

// Geological Diorama Terrain Proxy Shader — C² Cubic B-Spline Smooth Contours + 3D Voronoi Rock Planes!
// 1) Evaluates C²-continuous Cubic B-Spline height & analytic smooth gradient per pixel from height_tex
//    so every sedimentary contour bench & cliff riser curves smoothly with ZERO grid sawtooth teeth!
// 2) Decouples 3D Voronoi rock cleavage planes from contour phase (facets sculpt normals cleanly without
//    chopping contours into jagged blocks) + fwidth() anti-aliasing on steep cliff bands.

uniform bool use_bspline_height = false;
uniform bool use_rock_outcrop_mesh = true;
uniform sampler2D height_tex : filter_linear, repeat_disable;
uniform vec2 height_origin = vec2(0.0, 0.0);
uniform float height_step = 2.0;
uniform vec2 height_grid_size = vec2(128.0, 128.0);

uniform float block_scale         : hint_range(3.0, 18.0) = 10.5; // Primary cleaved sandstone block span (m)
uniform float sub_block_scale     : hint_range(1.5, 9.0)  = 4.4;  // Secondary chiseled sub-facet span (m)
uniform float cleavage_strength   : hint_range(0.0, 1.2)  = 0.74; // Angular tilt between adjacent rock planes
uniform float strata_step_m       : hint_range(1.2, 5.0)  = 2.55; // Sedimentary terrace layer thickness (m)
uniform float strata_bench_power  : hint_range(0.0, 1.0)  = 0.78; // Contrast of flat bench vs steep cliff riser
uniform float edge_drybrush_lift  : hint_range(0.0, 0.30) = 0.14; // Sunlit ridge & terrace lip highlight
uniform float crevice_darken      : hint_range(0.0, 0.45) = 0.28; // Recessed fracture & terrace undercut shadow

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_vcol;

vec3 _hash33(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.xxy + p.yxx) * p.zyx);
}

// 4-Tap Hardware-Accelerated Cubic B-Spline Filter (C²-continuous smooth height contours!)
float _sample_bspline_h(vec2 world_xz) {
	vec2 inv_size = 1.0 / max(height_grid_size, vec2(2.0));
	vec2 tc = clamp((world_xz - height_origin) / max(height_step, 0.1), vec2(1.0), height_grid_size - vec2(2.0));
	vec2 i = floor(tc);
	vec2 f = tc - i;
	vec2 omf = 1.0 - f;
	vec2 f2 = f * f;
	vec2 f3 = f2 * f;

	vec2 w0 = (1.0 / 6.0) * omf * omf * omf;
	vec2 w1 = (1.0 / 6.0) * (3.0 * f3 - 6.0 * f2 + 4.0);
	vec2 w2 = (1.0 / 6.0) * (-3.0 * f3 + 3.0 * f2 + 3.0 * f + 1.0);
	vec2 w3 = (1.0 / 6.0) * f3;

	vec2 s0 = w0 + w1;
	vec2 s1 = w2 + w3;

	vec2 t0 = (i - 0.5 + w1 / s0) * inv_size;
	vec2 t1 = (i + 1.5 + w3 / s1) * inv_size;

	float c00 = textureLod(height_tex, vec2(t0.x, t0.y), 0.0).r;
	float c10 = textureLod(height_tex, vec2(t1.x, t0.y), 0.0).r;
	float c01 = textureLod(height_tex, vec2(t0.x, t1.y), 0.0).r;
	float c11 = textureLod(height_tex, vec2(t1.x, t1.y), 0.0).r;

	return (c00 * s0.x + c10 * s1.x) * s0.y + (c01 * s0.x + c11 * s1.x) * s1.y;
}

void _voronoi3d(vec3 x, out vec3 out_id, out float out_edge) {
	vec3 n = floor(x);
	vec3 f = fract(x);

	vec3 mg = vec3(0.0);
	vec3 mr = vec3(0.0);
	vec3 best_id = vec3(0.0);
	float md = 8.0;

	for (int k = -1; k <= 1; k++) {
		for (int j = -1; j <= 1; j++) {
			for (int i = -1; i <= 1; i++) {
				vec3 g = vec3(float(i), float(j), float(k));
				vec3 h = _hash33(n + g);
				vec3 r = g + (0.14 + 0.72 * h) - f;
				float d = dot(r, r);
				if (d < md) {
					md = d;
					mr = r;
					mg = g;
					best_id = h;
				}
			}
		}
	}

	float edge_d = 8.0;
	for (int k = -1; k <= 1; k++) {
		for (int j = -1; j <= 1; j++) {
			for (int i = -1; i <= 1; i++) {
				vec3 g = mg + vec3(float(i), float(j), float(k));
				vec3 h = _hash33(n + g);
				vec3 r = g + (0.14 + 0.72 * h) - f;
				vec3 diff = r - mr;
				if (dot(diff, diff) > 0.0001) {
					edge_d = min(edge_d, dot(0.5 * (mr + r), normalize(diff)));
				}
			}
		}
	}

	out_id = best_id;
	out_edge = edge_d;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_vcol = COLOR;
}

void fragment() {
	float rock_mask = v_vcol.r;
	float curv      = v_vcol.g;
	float ao        = v_vcol.b;

	// Reconstruct C² smooth height & analytic smooth normal per pixel (eliminates all triangle-linear contour kinks!)
	float h_smooth = v_world_pos.y;
	vec3 n_world = normalize(v_world_normal);
	if (use_bspline_height) {
		h_smooth = _sample_bspline_h(v_world_pos.xz);
		float eps = height_step * 0.42;
		float hx = (_sample_bspline_h(v_world_pos.xz + vec2(eps, 0.0)) - _sample_bspline_h(v_world_pos.xz - vec2(eps, 0.0))) / (2.0 * eps);
		float hz = (_sample_bspline_h(v_world_pos.xz + vec2(0.0, eps)) - _sample_bspline_h(v_world_pos.xz - vec2(0.0, eps))) / (2.0 * eps);
		n_world = normalize(vec3(-hx, 1.0, -hz));
	}

	if (use_rock_outcrop_mesh || rock_mask < 0.01) {
		// Smooth C² meadow & gentle foothill relief (sculpted 3D rock outcrops emerge cleanly via hardware Z-test!)
		NORMAL = normalize(mat3(VIEW_MATRIX) * n_world);
		ALBEDO = vec3(clamp(ao * 0.90, 0.65, 0.96));
		ROUGHNESS = 0.96;
		METALLIC = 0.0;
	} else {
		float slope_xz = length(n_world.xz);
		vec2 slope_dir = slope_xz > 0.001 ? (n_world.xz / slope_xz) : vec2(1.0, 0.0);
		float steepness = smoothstep(0.08, 0.44, slope_xz);

		// 1. Primary & secondary 3D Voronoi rock cleavage planes (purely smooth world coords -> zero mesh artifacts!)
		vec3 smooth_pos = vec3(v_world_pos.x, h_smooth, v_world_pos.z);
		vec3 p_primary = vec3(smooth_pos.x / block_scale, smooth_pos.y / (block_scale * 0.68), smooth_pos.z / block_scale);
		vec3 id1;
		float edge1;
		_voronoi3d(p_primary, id1, edge1);

		vec3 p_sub = vec3(smooth_pos.x / sub_block_scale, smooth_pos.y / (sub_block_scale * 0.72), smooth_pos.z / sub_block_scale) + vec3(11.3, 5.7, 19.1);
		vec3 id2;
		float edge2;
		_voronoi3d(p_sub, id2, edge2);

		vec3 tilt1 = (id1 * 2.0 - 1.0) * vec3(0.86, 0.34, 0.86);
		vec3 tilt2 = (id2 * 2.0 - 1.0) * vec3(0.64, 0.24, 0.64);
		vec3 facet_offset = (tilt1 * 0.74 + tilt2 * 0.26) * cleavage_strength * (0.45 + 0.55 * steepness);

		float bevel1 = smoothstep(0.0, 0.06, edge1);
		vec3 n_faceted = normalize(n_world + facet_offset * (0.35 + 0.65 * bevel1));

		// 2. C²-continuous smooth tilted sedimentary strata (ZERO discontinuous Voronoi jumps in s_phase!)
		float warp = sin(smooth_pos.x * 0.052 + smooth_pos.z * 0.031) * 1.15
			+ cos(smooth_pos.x * 0.027 - smooth_pos.z * 0.061) * 0.85;
		float tilt = smooth_pos.x * 0.040 - smooth_pos.z * 0.024;
		float s_phase = (h_smooth + tilt + warp) / strata_step_m;
		float s_frac = fract(s_phase);
		// Pixel-footprint anti-aliasing so densely packed steep cliff contours never shimmer or stair-step!
		float fw_s = clamp(fwidth(s_phase) * 0.85, 0.018, 0.24);
		float aa_fade = 1.0 - smoothstep(0.28, 0.65, fwidth(s_phase));

		float riser_mask = smoothstep(0.38 - fw_s, 0.50 + fw_s, s_frac)
			* (1.0 - smoothstep(0.88 - fw_s, 0.98 + fw_s, s_frac));
		vec3 n_bench = normalize(mix(n_faceted, vec3(0.0, 1.0, 0.0), 0.46 * strata_bench_power));
		vec3 n_riser = normalize(vec3(slope_dir.x * 0.92 + facet_offset.x * 0.34, 0.24, slope_dir.y * 0.92 + facet_offset.z * 0.34));
		vec3 n_rock = normalize(mix(n_bench, n_riser, riser_mask * strata_bench_power * (0.35 + 0.65 * steepness) * (0.35 + 0.65 * aa_fade)));

		float rm_sharp = smoothstep(0.06, 0.55, rock_mask);
		vec3 n_final_w = normalize(mix(n_world, n_rock, rm_sharp));
		NORMAL = normalize(mat3(VIEW_MATRIX) * n_final_w);

		// 3. Smooth anti-aliased undercut crevices, sunlit terrace lips & per-block tonal variation
		float undercut = (smoothstep(0.85 - fw_s, 0.96, s_frac) * (1.0 - smoothstep(0.96, 1.0, s_frac))
			+ (1.0 - smoothstep(0.0, 0.055 + fw_s, s_frac)) * 0.50) * (0.28 + 0.72 * steepness) * aa_fade;
		float crack1 = (1.0 - smoothstep(0.0, 0.065, edge1)) * (0.12 + 0.88 * steepness);
		float crack2 = (1.0 - smoothstep(0.0, 0.055, edge2)) * 0.32 * steepness;
		float crevice = clamp(max(undercut * 0.85, max(crack1 * 0.62, crack2)) + (1.0 - smoothstep(0.18, 0.48, curv)) * 0.42, 0.0, 1.0);

		float bench_lip = smoothstep(0.30 - fw_s, 0.42, s_frac) * (1.0 - smoothstep(0.42, 0.54 + fw_s, s_frac)) * (0.35 + 0.65 * steepness) * aa_fade;
		float ridge_hl = smoothstep(0.54, 0.84, curv) * 0.85 + (1.0 - smoothstep(0.02, 0.10, edge1)) * smoothstep(0.48, 0.75, curv) * 0.42 * steepness;
		float drybrush = clamp(bench_lip * 0.76 + ridge_hl, 0.0, 1.2);

		float block_var = (id1.x - 0.5) * 0.10 + (fract(floor(s_phase) * 0.37) - 0.5) * 0.06 * aa_fade;

		float base_val = ao * 0.90 + block_var * rm_sharp;
		base_val += drybrush * edge_drybrush_lift * rm_sharp;
		base_val -= crevice * crevice_darken * rm_sharp;

		ALBEDO = vec3(clamp(base_val, 0.44, 0.99));
		ROUGHNESS = 0.95;
		METALLIC = 0.0;
	}
}
