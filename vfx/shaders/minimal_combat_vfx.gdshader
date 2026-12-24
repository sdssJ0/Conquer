shader_type canvas_item;
render_mode blend_mix, unshaded;

global uniform float sim_time;

varying float v_u;
varying float v_type;
varying float v_extra;

void vertex() {
	float t0_or_u = INSTANCE_CUSTOM.r;
	float life = INSTANCE_CUSTOM.g;
	v_type = INSTANCE_CUSTOM.b;
	v_extra = INSTANCE_CUSTOM.a;

	float u = (life > 0.0001) ? ((sim_time - t0_or_u) / life) : t0_or_u;
	v_u = u;

	float u_safe = clamp(u, 0.0001, 0.9999);

	// 0: 高光感挥砍月牙（大幅度快速扫掠 + 轻微前冲扩张）
	if (u < 0.0 || u > 1.0) {
		VERTEX = vec2(0.0);
	} else if (v_type < 0.5) {
		float flip = (v_extra < 0.0) ? -1.0 : 1.0;
		float sweep_u = pow(u_safe, 0.62);
		float ang = mix(-0.55, 0.45, sweep_u) * flip;
		float ca = cos(ang);
		float sa = sin(ang);
		float scale_grow = mix(0.84, 1.14, pow(u_safe, 0.50));
		VERTEX = mat2(vec2(ca, sa), vec2(-sa, ca)) * (VERTEX * scale_grow);
		VERTEX.x += mix(-0.06, 0.24, sweep_u);
	}
	// 2: 锐利针状金属火花 / 冲锋辐射短条（高初速喷射、前段拉长后段缩成火星）
	else if (v_type > 1.5 && v_type < 2.5) {
		float travel = v_extra * (1.0 - exp(-6.4 * u_safe));
		float len_s = mix(1.30, 0.26, pow(u_safe, 0.78));
		float wid_s = mix(1.05, 0.42, u_safe);
		VERTEX.x = VERTEX.x * len_s + travel;
		VERTEX.y *= wid_s;
	}
	// 5: 接触点 4-Point 十字星芒闪光（极速弹开后干脆收束）
	else if (v_type > 4.5) {
		float pop = (u_safe < 0.24)
			? mix(0.35, 1.18, u_safe / 0.24)
			: mix(1.18, 0.20, pow(max((u_safe - 0.24) / 0.76, 0.0001), 0.85));
		float rot = v_extra + u_safe * 0.22;
		float ca = cos(rot);
		float sa = sin(rot);
		VERTEX = mat2(vec2(ca, sa), vec2(-sa, ca)) * (VERTEX * pop);
	}
}

void fragment() {
	if (v_u < 0.0 || v_u > 1.0) {
		discard;
	}
	vec2 p = UV * 2.0 - 1.0; // [-1, 1]^2，默认朝向 +X
	float u_safe = clamp(v_u, 0.0001, 0.9999);
	float alpha = 0.0;
	vec3 col = COLOR.rgb;

	// 0: 高光感三层挥砍月牙（白炽前刃核 + 日光金扫掠体 + 极薄暖古铜对比衬边）
	if (v_type < 0.5) {
		float flip = (v_extra < 0.0) ? -1.0 : 1.0;
		vec2 q = p - vec2(-0.22, 0.0);
		float d_out = length(q) - 0.86;
		float r_in = mix(0.82, 1.11, pow(u_safe, 0.85));
		float d_in = length(p - vec2(-0.48, 0.0)) - r_in;
		float d = max(d_out, -d_in);
		float fw = max(fwidth(d), 0.014);

		// 沿挥砍扫掠方向做刀尖最亮、刀尾渐隐的动态梯度
		float ang = atan(q.y, q.x) * flip;
		float sweep_front = smoothstep(-1.15, 0.75, ang);
		float body_mask = 1.0 - smoothstep(-fw * 0.5, fw, d);

		// 外切割前缘白炽刃核
		float edge_core = (1.0 - smoothstep(0.0, 0.13, -d_out)) * body_mask;
		float core_w = clamp(
			edge_core * (0.55 + 0.45 * sweep_front) + smoothstep(0.55, 0.95, sweep_front) * 0.35 * body_mask,
			0.0, 1.0
		);

		// 极薄暖古铜对比衬边 + 柔和金光微晕（确保白炽刀光在亮羊皮纸上极醒目）
		float rim_band = (1.0 - smoothstep(0.0, 0.065 + fw, abs(d))) * (1.0 - body_mask * 0.85);
		float soft_glow = exp(-max(d, 0.0) * 10.5) * 0.28;

		vec3 col_rim  = vec3(0.66, 0.37, 0.12); // #A85E1F 暖古铜衬边
		vec3 col_gold = vec3(1.00, 0.88, 0.55); // #FFE08C 日光金主光体
		vec3 col_core = vec3(1.00, 0.99, 0.96); // #FFFDF5 白炽刃核

		vec3 blade_col = mix(col_gold, col_core, core_w);
		float env = smoothstep(0.0, 0.12, u_safe) * (1.0 - smoothstep(0.32, 1.0, u_safe));
		float a_body = body_mask * (0.45 + 0.55 * sweep_front) * 0.95;
		float a_rim  = rim_band * (0.35 + 0.65 * sweep_front) * 0.58;
		float a_glow = soft_glow * (0.40 + 0.60 * sweep_front) * (1.0 - smoothstep(0.80, 1.0, max(abs(p.x), abs(p.y))));

		alpha = clamp(max(a_body, max(a_rim, a_glow)), 0.0, 1.0) * env * COLOR.a;
		col = mix(col_rim, blade_col, clamp(a_body / max(a_body + a_rim * 0.85, 0.0001), 0.0, 1.0));
	}
	// 1: 编队冲锋前向细半弧（保持不变）
	else if (v_type < 1.5) {
		vec2 q = p - vec2(-0.25, 0.0);
		float r = length(q);
		float ang = abs(atan(q.y, q.x));
		float ang_taper = 1.0 - smoothstep(0.55, 1.25, ang);
		float target_r = mix(0.30, 0.94, pow(v_u, 0.62));
		float half_w = mix(0.080, 0.016, v_u) * ang_taper;
		float d = abs(r - target_r) - half_w;
		float fw = max(fwidth(d), 0.015);
		float shape = (1.0 - smoothstep(-fw * 0.5, fw, d)) * step(0.01, ang_taper);
		float env = smoothstep(0.0, 0.12, v_u) * pow(1.0 - v_u, 1.25);
		alpha = shape * env * COLOR.a;
	}
	// 2: 锐利针状金属火花（兼容冲锋短条：头部白炽金核 + 尾端 COLOR.rgb 高对比色）
	else if (v_type < 2.5) {
		float d = abs(p.x) / 0.92 + abs(p.y) / 0.17 - 1.0;
		float fw = max(fwidth(d), 0.018);
		float shape = 1.0 - smoothstep(-fw * 0.5, fw, d);
		float rim = (1.0 - smoothstep(0.0, 0.18 + fw, max(d, 0.0))) * 0.42;

		float tip_t = smoothstep(-0.35, 0.55, p.x);
		vec3 hot_core = vec3(1.00, 0.98, 0.90);
		vec3 spark_col = mix(COLOR.rgb, hot_core, tip_t * 0.82 * shape);
		vec3 halo_col = COLOR.rgb * 0.78;

		float env = 1.0 - smoothstep(0.38, 1.0, u_safe);
		col = mix(halo_col, spark_col, shape);
		alpha = max(shape, rim) * env * COLOR.a;
	}
	// 3: 渐变细针箭矢（严格保持原样）
	else if (v_type < 3.5) {
		float t = clamp((p.x + 0.95) / 1.85, 0.0, 1.0);
		float half_w = mix(0.04, 0.24, smoothstep(0.0, 0.82, t)) * (1.0 - smoothstep(0.84, 1.0, t));
		float d = abs(p.y) - half_w;
		float fw = max(fwidth(d), 0.015);
		float mask = (1.0 - smoothstep(-fw * 0.5, fw, d)) * step(-0.95, p.x) * step(p.x, 0.90);
		vec3 head_col = vec3(0.231, 0.180, 0.133);
		vec3 tail_col = vec3(0.969, 0.945, 0.871);
		col = mix(tail_col, head_col, smoothstep(0.55, 0.88, t));
		alpha = mask * pow(t, 1.30) * COLOR.a;
	}
	// 4: 地面极淡短细箭影（严格保持原样）
	else if (v_type < 4.5) {
		float d = length(vec2(p.x * 1.15, p.y * 4.2)) - 0.85;
		float fw = max(fwidth(d), 0.03);
		float shape = 1.0 - smoothstep(-fw, fw, d);
		float height_fade = 1.0 - 0.38 * clamp(v_extra, 0.0, 1.0);
		alpha = shape * height_fade * COLOR.a;
	}
	// 5: 接触点 4-Point 锐利十字撞击星芒闪光（白炽核 + 暖金辉光）
	else {
		vec2 ap = max(abs(p), vec2(0.0001));
		float star_d = (pow(ap.x, 0.56) + pow(ap.y, 0.56)) - 0.92;
		float core_d = length(p) - 0.20;
		float d = min(star_d, core_d);
		float fw = max(fwidth(d), 0.02);

		float star_mask = 1.0 - smoothstep(-fw, fw, d);
		float glow = exp(-length(p) * 4.8) * 0.65;

		vec3 hot_white = vec3(1.00, 0.99, 0.95);
		float white_t = clamp(star_mask * 0.85 + (1.0 - smoothstep(0.0, 0.28, length(p))), 0.0, 1.0);
		col = mix(COLOR.rgb, hot_white, white_t);
		float env = smoothstep(0.0, 0.12, u_safe) * pow(max(1.0 - u_safe, 0.0001), 1.35);
		alpha = clamp(max(star_mask, glow), 0.0, 1.0) * env * COLOR.a;
	}

	if (alpha < 0.005) {
		discard;
	}
	COLOR = vec4(col, alpha);
}

