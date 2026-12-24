shader_type canvas_item;
render_mode blend_mul, unshaded;

// 全局仿真时钟：暂停时自动定格氧化与消散
global uniform float sim_time;

uniform vec3 fresh_blood_color : source_color = vec3(0.545, 0.137, 0.125);    // #8B2320 湿润深胭脂
uniform vec3 oxidized_blood_color : source_color = vec3(0.369, 0.220, 0.173); // #5E382C 干涸铁锈褐
uniform float peak_stain_opacity : hint_range(0.3, 1.0) = 0.82;

// INSTANCE_CUSTOM:
//   r = spawn_sim_time
//   g = lifetime (默认 15.0 ~ 25.0 秒)
//   b = seed (0.0 ~ 1.0)
//   a = intensity_scale (阵亡 1.0，重伤暴击 0.75)

varying float v_age;
varying float v_u;
varying float v_seed;
varying float v_intensity;

float _hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.5);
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
	return _noise(p) * 0.62 + _noise(p * 2.25 + vec2(11.7, 5.3)) * 0.38;
}

void vertex() {
	float spawn_t = INSTANCE_CUSTOM.r;
	float life = max(INSTANCE_CUSTOM.g, 0.001);
	v_seed = INSTANCE_CUSTOM.b;
	v_intensity = clamp(INSTANCE_CUSTOM.a, 0.3, 1.2);

	v_age = sim_time - spawn_t;
	v_u = v_age / life;

	if (v_u < 0.0 || v_u > 1.0) {
		VERTEX = vec2(0.0);
	} else {
		float bloom_t = clamp(v_age / 0.35, 0.0, 1.0);
		VERTEX *= mix(0.72, 1.0, 1.0 - pow(1.0 - bloom_t, 3.0));
	}
}

void fragment() {
	if (v_u < 0.0 || v_u > 1.0) {
		discard;
	}

	vec2 p = UV * 2.0 - 1.0; // 局部 +X 为攻击/飞溅主方向
	vec2 s_off = vec2(v_seed * 41.3, v_seed * 17.9);
	float n_shape = _fbm2(p * 2.6 + s_off);
	float n_paper = _noise(p * 8.5 + s_off * 1.7);

	// 主水彩墨晕（略微偏后）
	float d_main = length((p - vec2(-0.12, 0.0)) * vec2(0.95, 1.15)) + (n_shape - 0.5) * 0.42;
	float main_mask = 1.0 - smoothstep(0.42, 0.68, d_main);
	// 水彩边缘轻微颜料沉淀圈
	float edge_ring = smoothstep(0.32, 0.52, d_main) * (1.0 - smoothstep(0.52, 0.68, d_main));

	// 沿局部 +X 攻击方向的 3 颗柔和飞溅细滴
	float drop1 = 1.0 - smoothstep(0.10, 0.17, length(p - vec2(0.52 + (v_seed - 0.5) * 0.16, 0.22 * (fract(v_seed * 7.1) - 0.5))));
	float drop2 = 1.0 - smoothstep(0.07, 0.13, length(p - vec2(0.72, 0.46 * (fract(v_seed * 13.3) - 0.5))));
	float drop3 = 1.0 - smoothstep(0.06, 0.12, length(p - vec2(0.38, -0.42 * (0.3 + 0.7 * fract(v_seed * 5.7)))));
	float mask = clamp(main_mask + (drop1 + drop2 + drop3) * 0.85, 0.0, 1.0);

	// 四阶段氧化与纸纹侵蚀自动消退
	float ox_t = smoothstep(3.5, 11.0, v_age);
	vec3 stain_col = mix(fresh_blood_color, oxidized_blood_color, ox_t);
	stain_col *= (1.0 - edge_ring * 0.18); // 颜料外缘微深

	float fade = smoothstep(0.62, 1.0, v_u);
	// 边缘纸纹侵蚀：褪色后期从外缘与纹理薄处先消失
	float erode = smoothstep(fade * 0.85, fade * 0.85 + 0.22, mask * (0.65 + 0.35 * n_paper));
	float strength = mask * erode * (1.0 - fade) * peak_stain_opacity * v_intensity;

	if (strength < 0.005) {
		discard;
	}
	// blend_mul 模式下必须向乘法单位元 vec3(1.0) 插值，严禁只降 Alpha
	COLOR = vec4(mix(vec3(1.0), stain_col, clamp(strength, 0.0, 0.95)), 1.0);
}
