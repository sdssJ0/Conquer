shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_disabled, unshaded;

// 3D Spatial Port of Conquerer's 2D minimal_combat_vfx.gdshader:
//   type 0: Three-layer glowing melee slash crescent (white-hot edge + golden sweep + bronze rim)
//   type 1: Cavalry charge shockwave arc
//   type 2: Needle-sharp metallic shield-clash sparks / charge streaks
//   type 5: 4-point contact impact starburst flash
//
// INSTANCE_CUSTOM: r = spawn_sim_time, g = lifetime, b = type (0/1/2/5), a = extra (flip / travel / rot)

global uniform float sim_time;

varying float v_u;
varying float v_type;
varying float v_extra;
varying vec4 v_col;

void vertex() {
	float t0 = INSTANCE_CUSTOM.r;
	float life = max(INSTANCE_CUSTOM.g, 0.0001);
	v_type = INSTANCE_CUSTOM.b;
	v_extra = INSTANCE_CUSTOM.a;
	v_col = COLOR;

	float u = (sim_time - t0) / life;
	v_u = u;
	float u_safe = clamp(u, 0.0001, 0.9999);

	if (u < 0.0 || u > 1.0) {
		VERTEX = vec3(0.0);
	} else if (v_type < 0.5) {
		// 0: Melee slash crescent sweep in XZ plane (+X = attack direction)
		float flip = (v_extra < 0.0) ? -1.0 : 1.0;
		float sweep_u = pow(u_safe, 0.62);
		float ang = mix(-0.55, 0.45, sweep_u) * flip;
		float ca = cos(ang);
		float sa = sin(ang);
		float scale_grow = mix(0.84, 1.16, pow(u_safe, 0.50));
		vec2 xz = VERTEX.xz * scale_grow;
		VERTEX.x = ca * xz.x - sa * xz.y + mix(-0.06, 0.26, sweep_u);
		VERTEX.z = sa * xz.x + ca * xz.y;
	} else if (v_type > 1.5 && v_type < 2.5) {
		// 2: Shield clash sparks / charge streaks shooting forward along +X
		float travel = v_extra * (1.0 - exp(-6.4 * u_safe));
		float len_s = mix(1.30, 0.26, pow(u_safe, 0.78));
		float wid_s = mix(1.05, 0.42, u_safe);
		VERTEX.x = VERTEX.x * len_s + travel;
		VERTEX.z *= wid_s;
	} else if (v_type > 4.5) {
		// 5: 4-point starburst flash pop
		float pop = (u_safe < 0.24)
			? mix(0.35, 1.22, u_safe / 0.24)
			: mix(1.22, 0.20, pow(max((u_safe - 0.24) / 0.76, 0.0001), 0.85));
		float rot = v_extra + u_safe * 0.22;
		float ca = cos(rot);
		float sa = sin(rot);
		vec2 xz = VERTEX.xz * pop;
		VERTEX.x = ca * xz.x - sa * xz.y;
		VERTEX.z = sa * xz.x + ca * xz.y;
	}
}

void fragment() {
	if (v_u < 0.0 || v_u > 1.0) {
		discard;
	}
	vec2 p = UV * 2.0 - 1.0;
	float u_safe = clamp(v_u, 0.0001, 0.9999);
	float alpha = 0.0;
	vec3 col = v_col.rgb;

	if (v_type < 0.5) {
		// 0: Three-layer glowing melee slash crescent
		float flip = (v_extra < 0.0) ? -1.0 : 1.0;
		vec2 q = p - vec2(-0.22, 0.0);
		float d_out = length(q) - 0.86;
		float r_in = mix(0.82, 1.11, pow(u_safe, 0.85));
		float d_in = length(p - vec2(-0.48, 0.0)) - r_in;
		float d = max(d_out, -d_in);
		float fw = max(fwidth(d), 0.016);

		float ang = atan(q.y, q.x) * flip;
		float sweep_front = smoothstep(-1.15, 0.75, ang);
		float body_mask = 1.0 - smoothstep(-fw * 0.5, fw, d);
		float edge_core = (1.0 - smoothstep(0.0, 0.13, -d_out)) * body_mask;
		float core_w = clamp(
			edge_core * (0.55 + 0.45 * sweep_front) + smoothstep(0.55, 0.95, sweep_front) * 0.35 * body_mask,
			0.0, 1.0
		);
		float rim_band = (1.0 - smoothstep(0.0, 0.065 + fw, abs(d))) * (1.0 - body_mask * 0.85);
		float soft_glow = exp(-max(d, 0.0) * 10.5) * 0.32;

		vec3 col_rim  = vec3(0.66, 0.37, 0.12);
		vec3 col_gold = vec3(1.00, 0.88, 0.55);
		vec3 col_core = vec3(1.00, 0.99, 0.96);

		vec3 blade_col = mix(col_gold, col_core, core_w);
		float env = smoothstep(0.0, 0.12, u_safe) * (1.0 - smoothstep(0.32, 1.0, u_safe));
		float a_body = body_mask * (0.45 + 0.55 * sweep_front) * 0.96;
		float a_rim  = rim_band * (0.35 + 0.65 * sweep_front) * 0.62;
		float a_glow = soft_glow * (0.40 + 0.60 * sweep_front) * (1.0 - smoothstep(0.80, 1.0, max(abs(p.x), abs(p.y))));

		alpha = clamp(max(a_body, max(a_rim, a_glow)), 0.0, 1.0) * env * v_col.a;
		col = mix(col_rim, blade_col, clamp(a_body / max(a_body + a_rim * 0.85, 0.0001), 0.0, 1.0));
	} else if (v_type < 1.5) {
		// 1: Cavalry charge forward shockwave half-arc
		vec2 q = p - vec2(-0.25, 0.0);
		float r = length(q);
		float ang = abs(atan(q.y, q.x));
		float ang_taper = 1.0 - smoothstep(0.55, 1.25, ang);
		float target_r = mix(0.30, 0.94, pow(u_safe, 0.62));
		float half_w = mix(0.085, 0.018, u_safe) * ang_taper;
		float d = abs(r - target_r) - half_w;
		float fw = max(fwidth(d), 0.018);
		float shape = (1.0 - smoothstep(-fw * 0.5, fw, d)) * step(0.01, ang_taper);
		float env = smoothstep(0.0, 0.12, u_safe) * pow(1.0 - u_safe, 1.25);
		alpha = shape * env * v_col.a;
	} else if (v_type < 2.5) {
		// 2: Shield clash sparks / kinetic needles
		float d = abs(p.x) / 0.92 + abs(p.y) / 0.18 - 1.0;
		float fw = max(fwidth(d), 0.02);
		float shape = 1.0 - smoothstep(-fw * 0.5, fw, d);
		float rim = (1.0 - smoothstep(0.0, 0.18 + fw, max(d, 0.0))) * 0.45;
		float tip_t = smoothstep(-0.35, 0.55, p.x);
		vec3 hot_core = vec3(1.00, 0.98, 0.90);
		col = mix(v_col.rgb * 0.78, mix(v_col.rgb, hot_core, tip_t * 0.82 * shape), shape);
		float env = 1.0 - smoothstep(0.38, 1.0, u_safe);
		alpha = max(shape, rim) * env * v_col.a;
	} else {
		// 5: 4-point impact starburst flash
		vec2 ap = max(abs(p), vec2(0.0001));
		float star_d = (pow(ap.x, 0.56) + pow(ap.y, 0.56)) - 0.92;
		float core_d = length(p) - 0.22;
		float d = min(star_d, core_d);
		float fw = max(fwidth(d), 0.022);
		float star_mask = 1.0 - smoothstep(-fw, fw, d);
		float glow = exp(-length(p) * 4.5) * 0.68;
		vec3 hot_white = vec3(1.00, 0.99, 0.95);
		float white_t = clamp(star_mask * 0.85 + (1.0 - smoothstep(0.0, 0.28, length(p))), 0.0, 1.0);
		col = mix(v_col.rgb, hot_white, white_t);
		float env = smoothstep(0.0, 0.12, u_safe) * pow(max(1.0 - u_safe, 0.0001), 1.35);
		alpha = clamp(max(star_mask, glow), 0.0, 1.0) * env * v_col.a;
	}

	if (alpha < 0.008) {
		discard;
	}
	ALBEDO = col;
	ALPHA = clamp(alpha, 0.0, 1.0);
}
