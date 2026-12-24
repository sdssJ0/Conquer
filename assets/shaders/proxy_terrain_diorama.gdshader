shader_type spatial;
render_mode cull_disabled, diffuse_burley, specular_disabled;

// Geological Diorama Terrain Proxy Shader (Zero grid-triangle ▲▼ artifacts!)
// Replaces coarse per-triangle dFdx/dFdy flat normals with resolution-independent
// 3D world-space Voronoi rock cleavage planes + sharp tilted sedimentary strata benches & risers.

uniform float block_scale         : hint_range(3.0, 18.0) = 10.5; // Primary cleaved sandstone block span (m)
uniform float sub_block_scale     : hint_range(1.5, 9.0)  = 4.4;  // Secondary chiseled sub-facet span (m)
uniform float cleavage_strength   : hint_range(0.0, 1.2)  = 0.78; // Angular tilt between adjacent rock planes
uniform float strata_step_m       : hint_range(1.2, 5.0)  = 2.55; // Sedimentary terrace layer thickness (m)
uniform float strata_bench_power  : hint_range(0.0, 1.0)  = 0.76; // Sharpness of flat bench vs steep cliff riser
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

// 3D Voronoi returning:
//   out_id   : winning cell hash [0..1]^3 (constant across each rock facet!)
//   out_edge : exact distance to nearest neighboring facet plane (0 at fracture seam)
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

	// Second pass: true Euclidean distance to the planar bisector (sharp crisp rock crease lines!)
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
	float curv      = v_vcol.g; // 0.5 neutral, >0.5 convex ridge, <0.5 concave valley
	float ao        = v_vcol.b;

	vec3 n_world = normalize(v_world_normal);

	// Flat/gentle meadow grass stays completely silky smooth (zero triangle artifacts!).
	if (rock_mask < 0.01) {
		NORMAL = normalize(mat3(VIEW_MATRIX) * n_world);
		ALBEDO = vec3(clamp(ao * 0.90, 0.65, 0.96));
		ROUGHNESS = 0.96;
		METALLIC = 0.0;
	} else {
		float slope_xz = length(n_world.xz);
		vec2 slope_dir = slope_xz > 0.001 ? (n_world.xz / slope_xz) : vec2(1.0, 0.0);

		// 1. Primary & secondary 3D geological Voronoi rock cleavage planes (completely independent of mesh triangles!)
		vec3 p_primary = vec3(v_world_pos.x / block_scale, v_world_pos.y / (block_scale * 0.68), v_world_pos.z / block_scale);
		vec3 id1;
		float edge1;
		_voronoi3d(p_primary, id1, edge1);

		vec3 p_sub = vec3(v_world_pos.x / sub_block_scale, v_world_pos.y / (sub_block_scale * 0.72), v_world_pos.z / sub_block_scale) + vec3(11.3, 5.7, 19.1);
		vec3 id2;
		float edge2;
		_voronoi3d(p_sub, id2, edge2);

		// Quantized planar facet tilt per Voronoi rock block (broad 8-12m crisp sandstone planes!)
		float steepness = smoothstep(0.08, 0.44, slope_xz);
		vec3 tilt1 = (id1 * 2.0 - 1.0) * vec3(0.90, 0.36, 0.90);
		vec3 tilt2 = (id2 * 2.0 - 1.0) * vec3(0.68, 0.26, 0.68);
		vec3 facet_offset = (tilt1 * 0.74 + tilt2 * 0.26) * cleavage_strength * (0.48 + 0.52 * steepness);

		// Soft micro-bevel right on fracture edges so facets look like chiseled stone, not aliased noise
		float bevel1 = smoothstep(0.0, 0.055, edge1);
		vec3 n_faceted = normalize(n_world + facet_offset * (0.35 + 0.65 * bevel1));

		// 2. Analytic tilted & warped sedimentary rock strata (flat sunlit bench top + steep vertical cliff riser!)
		float warp = sin(v_world_pos.x * 0.052 + v_world_pos.z * 0.031) * 1.15
			+ cos(v_world_pos.x * 0.027 - v_world_pos.z * 0.061) * 0.85
			+ (id1.y - 0.5) * 0.45 * steepness;
		float tilt = v_world_pos.x * 0.040 - v_world_pos.z * 0.024;
		float s_phase = (v_world_pos.y + tilt + warp) / strata_step_m;
		float s_frac = fract(s_phase);

		// Bench top [0.0..0.44] bends normal upward toward +Y; riser [0.44..0.92] bends steeply outward along slope_dir!
		float riser_mask = smoothstep(0.36, 0.52, s_frac) * (1.0 - smoothstep(0.88, 0.98, s_frac));
		vec3 n_bench = normalize(mix(n_faceted, vec3(0.0, 1.0, 0.0), 0.48 * strata_bench_power));
		vec3 n_riser = normalize(vec3(slope_dir.x * 0.92 + facet_offset.x * 0.40, 0.22, slope_dir.y * 0.92 + facet_offset.z * 0.40));
		vec3 n_rock = normalize(mix(n_bench, n_riser, riser_mask * strata_bench_power * (0.35 + 0.65 * steepness)));

		// Blend cleanly from smooth meadow normal to chiseled rock normal using sharp geological rock_mask
		float rm_sharp = smoothstep(0.06, 0.55, rock_mask);
		vec3 n_final_w = normalize(mix(n_world, n_rock, rm_sharp));
		NORMAL = normalize(mat3(VIEW_MATRIX) * n_final_w);

		// 3. Sculptural miniature surface details:
		//    - Recessed dark undercut seam at the foot of each terrace riser; Voronoi cracks concentrated on cliffs (no flat honeycomb!)
		float undercut = (smoothstep(0.84, 0.96, s_frac) * (1.0 - smoothstep(0.96, 1.0, s_frac)) + (1.0 - smoothstep(0.0, 0.055, s_frac)) * 0.55) * (0.28 + 0.72 * steepness);
		float crack1 = (1.0 - smoothstep(0.0, 0.065, edge1)) * (0.14 + 0.86 * steepness);
		float crack2 = (1.0 - smoothstep(0.0, 0.055, edge2)) * 0.35 * steepness;
		float crevice = clamp(max(undercut * 0.88, max(crack1 * 0.68, crack2)) + (1.0 - smoothstep(0.18, 0.48, curv)) * 0.42, 0.0, 1.0);

		float bench_lip = smoothstep(0.28, 0.42, s_frac) * (1.0 - smoothstep(0.42, 0.54, s_frac)) * (0.35 + 0.65 * steepness);
		float ridge_hl = smoothstep(0.54, 0.84, curv) * 0.85 + (1.0 - smoothstep(0.02, 0.10, edge1)) * smoothstep(0.48, 0.75, curv) * 0.45 * steepness;
		float drybrush = clamp(bench_lip * 0.78 + ridge_hl, 0.0, 1.2);

		// Per-block & per-layer subtle neutral luminance variation (no chroma distortion so 3-temp lighting stays pure!)
		float block_var = (id1.x - 0.5) * 0.11 + (fract(floor(s_phase) * 0.37) - 0.5) * 0.07;

		float base_val = ao * 0.90 + block_var * rm_sharp;
		base_val += drybrush * edge_drybrush_lift * rm_sharp;
		base_val -= crevice * crevice_darken * rm_sharp;

		ALBEDO = vec3(clamp(base_val, 0.44, 0.99));
		ROUGHNESS = 0.95;
		METALLIC = 0.0;
	}
}
