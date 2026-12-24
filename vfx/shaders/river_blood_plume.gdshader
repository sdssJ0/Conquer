shader_type canvas_item;
render_mode blend_mix, unshaded;

uniform bool ink_water_enabled = true;

// 河中动态下游血晕（CPU 逐帧沿 flow_dir 平流与防穿岸约束，GPU 负责半透明液体扩散、涡流丝缕与水光透射）
uniform vec3 shallow_crimson : source_color = vec3(0.580, 0.118, 0.135); // #941E22 浅水初入绯红液芯
uniform vec3 dilute_rose     : source_color = vec3(0.640, 0.220, 0.245); // #A3383F 边缘稀释透光玫红
uniform vec3 deep_indigo_red : source_color = vec3(0.295, 0.175, 0.275); // #4B2D46 深水稀释紫靛红

// COLOR.a 传入该血团的动态基础浓度 intensity（低血量 ~0.48，高血量 ~0.78）
// INSTANCE_CUSTOM:
//   r = u_age (归一化存活进度 [0, 1]，由 CPU 按 sim_time 计算传入)
//   g = bank_clearance ([0, 1]，逼近河岸时柔和羽化归零防穿岸)
//   b = depth_norm ([0, 1]，当地水深归一化，越深越偏紫靛融合)
//   a = seed (0.0 ~ 1.0)

varying float v_u;
varying float v_clearance;
varying float v_depth;
varying float v_seed;

float _hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 19.19);
	return fract(p.x * p.y);
}

float _noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(_hash21(i), _hash21(i + vec2(1.0, 0.0)), f.x),
		mix(_hash21(i + vec2(0.0, 1.0)), _hash21(i + vec2(1.0, 1.0)), f.x),
		f.y
	);
}

float _fbm2(vec2 p) {
	return _noise(p) * 0.62 + _noise(p * 2.18 + vec2(9.4, 3.7)) * 0.38;
}

void vertex() {
	v_u = INSTANCE_CUSTOM.r;
	v_clearance = INSTANCE_CUSTOM.g;
	v_depth = INSTANCE_CUSTOM.b;
	v_seed = INSTANCE_CUSTOM.a;

	if (v_u < 0.0 || v_u > 1.0 || v_clearance <= 0.001) {
		VERTEX = vec2(0.0);
	}
}

// Translucent liquid dispersion: advected curl warp + silky curling filaments + water-surface shimmer.
vec4 suspended_ink(vec2 p, float strength) {
	float age = v_u;
	float tail = 1.0 - smoothstep(-0.92, 0.55, p.x);
	float seed = v_seed * 31.0;

	// Two-stage fluid curl advection (stretches smoothly along +X flow and curls into liquid eddies)
	float drift = p.x * 2.4 - age * 2.6 + seed;
	float curl_a = _noise(vec2(drift, p.y * 2.2 + seed + 5.8)) - 0.5;
	float curl_b = _noise(vec2(drift * 1.95 + 3.7, p.y * 3.6 + seed + curl_a * 1.4)) - 0.5;
	vec2 q = vec2(
		p.x - 0.14 * curl_b * (0.4 + 0.6 * tail),
		p.y - (0.28 + tail * 0.52) * curl_a - 0.24 * curl_b
	);

	float mist = _fbm2(vec2(q.x * 2.8 - age * 2.1 + seed, q.y * 5.2 + seed * 0.7));
	float fine = _noise(vec2(q.x * 5.4 - age * 3.0 + seed, q.y * 9.5 + seed));

	// Soft translucent liquid core (no opaque blob) + twin sinuous tendrils + delicate diffuse veil
	float core = exp(-3.4 * (q.x - 0.20) * (q.x - 0.20) - 6.2 * q.y * q.y);
	float split = (0.10 + 0.36 * tail) * (0.50 + mist);
	float a = q.y + split + curl_b * 0.22;
	float b = q.y - split * 0.78 + curl_a * 0.26;
	float tendrils = 0.68 * exp(-30.0 * a * a) + 0.52 * exp(-64.0 * b * b);
	float veil = exp(-1.55 * q.x * q.x - 2.9 * q.y * q.y);

	// Progressive liquid diffusion: breaks into misty wisps as it drifts downstream
	float wisp_mask = smoothstep(0.12 + 0.34 * age, 0.70 + 0.26 * age, mist * 0.72 + fine * 0.28);
	float density = core * (0.46 + 0.42 * mist) * (1.0 - 0.45 * age)
		+ tendrils * (0.22 + 0.78 * tail) * wisp_mask
		+ veil * (0.20 + 0.16 * mist) * (1.0 - 0.35 * age);

	float edge = (1.0 - smoothstep(0.62, 0.99, abs(p.x))) * (1.0 - smoothstep(0.64, 0.99, abs(p.y)));
	float dilution = (1.0 - smoothstep(0.40, 1.0, age)) / (1.0 + 2.35 * age);

	// Soft translucent liquid alpha (clamped gently so river ripples & bed always breathe through)
	float liquid_alpha = smoothstep(0.0, 0.06, age) * edge * v_clearance * strength * dilution * clamp(pow(density, 1.10), 0.0, 0.82);

	// Subsurface liquid color: richer crimson at dense core, translucent rose-red at thin edges, indigo-red in deep water
	float thin_edge = clamp(1.0 - density * 1.15, 0.0, 1.0);
	vec3 base_col = mix(shallow_crimson, dilute_rose, thin_edge * 0.55);
	float deep_t = clamp(0.45 * v_depth + 0.48 * age + 0.15 * thin_edge, 0.0, 1.0);
	vec3 col = mix(base_col, deep_indigo_red, deep_t);

	// Subtle water surface caustic shimmer so the blood feels submerged inside moving liquid
	float shimmer = 0.92 + 0.14 * smoothstep(0.45, 0.88, fine) * (1.0 - 0.4 * v_depth);
	return vec4(col * shimmer, liquid_alpha);
}


void fragment() {
	if (v_u < 0.0 || v_u > 1.0 || v_clearance <= 0.001) {
		discard;
	}

	vec2 p = UV * 2.0 - 1.0; // +X 沿水流方向（头），-X 为上游尾，Y 为跨河方向
	if (ink_water_enabled) {
		COLOR = suspended_ink(p, COLOR.a);
	} else {
		// 沿流向拉伸的 2 层 FBM 生成羽化水彩丝缕
		vec2 flow_uv = vec2(p.x * 1.4 - v_u * 1.2, p.y * 3.8);
		float filament = _fbm2(flow_uv + vec2(v_seed * 29.0, v_seed * 13.0));
		float fine_wisp = _noise(vec2(p.x * 2.8 - v_u * 1.8, p.y * 6.5) + v_seed * 47.0);

		// 头部略收束、尾部拖散的柔和椭圆包络
		float y_scale = mix(1.25, 0.90, clamp((p.x + 1.0) * 0.5, 0.0, 1.0));
		float r_ell = length(vec2(p.x, p.y * y_scale));
		float body = 1.0 - smoothstep(0.18, 0.96, r_ell + (filament - 0.5) * 0.35);

		// 噪点撕裂溶解（拒绝均匀透明椭圆）：随寿命抬高裁剪下限，水流将血带撕成缕缕淡丝
		float thread_density = body * (0.45 + 0.55 * (filament * 0.65 + fine_wisp * 0.35));
		float erosion = smoothstep(0.18, 1.0, v_u) * 0.72;
		float dissolved = smoothstep(erosion, erosion + 0.28, thread_density);

		float entry_fade = smoothstep(0.0, 0.12, v_u);
		float tail_fade = 1.0 - smoothstep(0.68, 1.0, v_u);
		float alpha = dissolved * entry_fade * tail_fade * v_clearance * COLOR.a;

		if (alpha < 0.005) {
			discard;
		}

		// 水深与稀释融色：初入浅滩呈深绯红，漂入深潭与消散后期融向深水紫靛红
		float tint_t = clamp(v_depth * 0.55 + v_u * 0.55, 0.0, 1.0);
		vec3 col = mix(shallow_crimson, deep_indigo_red, tint_t);
		COLOR = vec4(col, alpha);
	}
}
