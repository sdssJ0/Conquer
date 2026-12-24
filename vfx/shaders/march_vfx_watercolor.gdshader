shader_type canvas_item;
render_mode blend_mix, unshaded;

// 全局仿真时钟：暂停时自动定格，0.5x / 2x 同步变速
global uniform float sim_time;

// COLOR: 主色调与基础透明度（陆地随海拔变色，涉水为浅青白 #EBF8F5）
// INSTANCE_CUSTOM:
//   r = spawn_sim_time
//   g = lifetime
//   b = scalar_speed (沿局部 +X 的初速度/漂移速度，以 Quad 局部单位计)
//   a = type (0.0 或 1.0) + seed * 0.95 (即 floor(a)=type, fract(a)=seed)

varying float v_u;
varying float v_type;
varying float v_seed;

float _hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float _noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	float a = _hash21(i);
	float b = _hash21(i + vec2(1.0, 0.0));
	float c = _hash21(i + vec2(0.0, 1.0));
	float d = _hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

float _fbm2(vec2 p) {
	return _noise(p) * 0.65 + _noise(p * 2.13 + vec2(7.3, 13.1)) * 0.35;
}

void vertex() {
	float spawn_t = INSTANCE_CUSTOM.r;
	float life = max(INSTANCE_CUSTOM.g, 0.001);
	float speed = INSTANCE_CUSTOM.b;
	float type_seed = max(INSTANCE_CUSTOM.a, 0.0);

	v_type = floor(type_seed);
	v_seed = fract(type_seed);

	float u = (sim_time - spawn_t) / life;
	v_u = u;

	if (u < 0.0 || u > 1.0) {
		VERTEX = vec2(0.0);
	} else if (v_type < 0.5) {
		// 陆地柔和水彩扬尘：平滑膨胀 + 指数空气阻尼沿局部 +X 滑出
		float sc = mix(0.65, 1.85, pow(u, 0.70));
		float travel = speed * life * (1.0 - exp(-2.8 * u)) / 2.8;
		VERTEX = VERTEX * sc + vec2(travel, 0.0);
	} else {
		// 浅滩涉水同心水波环：外扩半径 + 极轻下游漂移
		float sc = mix(0.45, 1.85, pow(u, 0.75));
		float drift = speed * life * u;
		VERTEX = VERTEX * sc + vec2(drift, 0.0);
	}
}

void fragment() {
	if (v_u < 0.0 || v_u > 1.0) {
		discard;
	}
	vec2 p = UV * 2.0 - 1.0; // [-1, 1]^2
	float r = length(p);
	float alpha = 0.0;

	if (v_type < 0.5) {
		// 柔和无描边水彩尘团
		float n = _fbm2(p * 2.2 + vec2(v_seed * 37.0, v_seed * 19.0) + vec2(v_u * 0.35, 0.0));
		float dist = r + (n - 0.5) * 0.42;
		float puff = 1.0 - smoothstep(0.32, 0.92, dist);
		// 轻微水彩纸纹感
		float grain = 0.92 + 0.16 * _noise(p * 7.5 + v_seed * 23.0);
		float env = smoothstep(0.0, 0.14, v_u) * pow(1.0 - v_u, 1.55);
		alpha = puff * grain * env * COLOR.a;
	} else {
		// 柔和双层同心水彩淡青白波环
		float ang = atan(p.y, p.x);
		float wobble = (_noise(vec2(ang * 2.2 + v_seed * 11.0, v_u * 2.0)) - 0.5) * 0.055;
		float rw = r + wobble;

		float r1 = mix(0.35, 0.88, pow(v_u, 0.65));
		float w1 = mix(0.085, 0.025, v_u);
		float ring1 = 1.0 - smoothstep(w1 * 0.35, w1, abs(rw - r1));

		float r2 = r1 * 0.64;
		float w2 = w1 * 0.78;
		float ring2 = (1.0 - smoothstep(w2 * 0.35, w2, abs(rw - r2))) * 0.48 * (1.0 - smoothstep(0.45, 0.90, v_u));

		float env = smoothstep(0.0, 0.10, v_u) * pow(1.0 - v_u, 1.35);
		alpha = clamp(ring1 + ring2, 0.0, 1.0) * env * COLOR.a;
	}

	if (alpha < 0.004) {
		discard;
	}
	COLOR = vec4(COLOR.rgb, alpha);
}
