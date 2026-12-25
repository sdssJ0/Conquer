shader_type spatial;
// 第三版水体：清透浅底水深渐变型（低饱和古卷青灰通透滤镜 + 真实河床透射 + 绕石微泡沫）
// 不写入 opaque 深度，自动进入透明通道并在采样前捕获已光照的河床画面与深度缓冲
render_mode blend_mix, depth_draw_never, cull_back;

// --- 屏幕与深度缓冲 ---
uniform sampler2D SCREEN_TEXTURE : hint_screen_texture, filter_linear_mipmap;
uniform sampler2D DEPTH_TEXTURE  : hint_depth_texture,  filter_nearest;
// 可选低频无接缝法线图（带 Mipmap 自动远景抗锯齿 + 降耗）
uniform sampler2D water_normal_a : hint_normal, filter_linear_mipmap, repeat_enable;
uniform bool use_normal_map = true;

// --- 战争迷雾与季节联动 ---
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform sampler2D fog_paper   : repeat_enable, filter_linear_mipmap;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform float water_time = 0.0;
uniform float day_light_scale : hint_range(0.08, 1.2) = 1.0;

// --- 水体光学参数（第三版古卷低饱和标准色值） ---
uniform vec3 shallow_tint    : source_color = vec3(0.494, 0.569, 0.518); // #7E9184 浅水灰绿调
uniform vec3 deep_scatter    : source_color = vec3(0.263, 0.353, 0.357); // #435A5B 深水青黛散射
uniform vec3 absorption_rgb  = vec3(1.15, 0.62, 0.58);                   // 比尔-朗伯消光系数 (1/m)
uniform float depth_scale    : hint_range(0.2, 3.0) = 1.18;              // 整体深度缩放：浅滩清晰见底、深槽沉稳青黛

// --- 流向与柔波参数 ---
uniform bool  use_vertex_flow  = true;
uniform vec2  default_flow_dir = vec2(0.0, 1.0);
uniform float flow_speed       : hint_range(0.0, 2.0)  = 0.32;
uniform float ripple_scale     : hint_range(0.05, 1.5) = 0.22;  // 低频宽波，避免高频碎噪点
uniform float ripple_strength  : hint_range(0.0, 0.35) = 0.11;  // 近景柔波倾角（远景自动线性衰减至 0.03）
uniform float refract_strength : hint_range(0.0, 0.02) = 0.006; // 轻微河底扭曲

// --- 浅岸与河石泡沫 ---
uniform vec3  foam_color       : source_color = vec3(0.875, 0.855, 0.796); // #DFDACB 暖米白
uniform float foam_depth_max   : hint_range(0.05, 0.8) = 0.22;             // 出现微泡沫的最大垂直水深(m)
uniform float foam_opacity     : hint_range(0.0, 1.0)  = 0.44;             // 保持克制，杜绝卡通厚白边
uniform float shore_fade_depth : hint_range(0.01, 0.2) = 0.06;             // 极浅岸线抗锯齿柔边

// --- 表面质感与雾天菲涅尔 ---
uniform float water_roughness  : hint_range(0.08, 0.6) = 0.30;
uniform float water_specular   : hint_range(0.0, 1.0)  = 0.35;
uniform vec3  sky_haze_color   : source_color = vec3(0.74, 0.73, 0.68); // 匹配古卷暖灰天空薄雾
uniform float fresnel_boost    : hint_range(0.0, 0.5)  = 0.16;

// Forward+/Mobile 保持 false；OpenGL/Compatibility 设为 true
uniform bool is_opengl_depth = false;

varying vec3 v_world_pos;
varying vec2 v_flow_dir;
varying float v_ford_mask;
varying float v_stream_slope;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float smooth_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

float wave_height(vec2 p) {
	float h = smooth_noise(p) * 0.65;
	h += smooth_noise(p * 1.93 + vec2(11.7, 5.3)) * 0.35;
	return h;
}

float flow_wave_height(vec2 world_xz, vec2 dir, float t) {
	float jitter = hash21(floor(world_xz * 0.15)) * 0.35;
	float p0 = fract(t * 0.25 + jitter);
	float p1 = fract(p0 + 0.5);
	float w  = abs(2.0 * p0 - 1.0);

	// Pure world-space dual-phase advection (NEVER dot(world_xz, varying_dir) -> zero moire at any world coord!)
	vec2 base_uv = world_xz * ripple_scale;
	float h0 = wave_height(base_uv - dir * (p0 * 1.6));
	float h1 = wave_height(base_uv - dir * (p1 * 1.6) + vec2(4.1, 7.9));
	return mix(h0, h1, w);
}

vec2 sample_flow_slope_tex(vec2 world_xz, vec2 dir, float t) {
	float p0 = fract(t * 0.22);
	float p1 = fract(p0 + 0.5);
	float w  = abs(2.0 * p0 - 1.0);

	// Translation-invariant world-space dual-phase normal advection -> zero bend moire even at 10km from origin!
	vec2 base_uv = world_xz * 0.052;
	vec3 n0 = texture(water_normal_a, base_uv - dir * (p0 * 0.85)).xyz * 2.0 - 1.0;
	vec3 n1 = texture(water_normal_a, base_uv - dir * (p1 * 0.85) + vec2(0.37, 0.61)).xyz * 2.0 - 1.0;
	return mix(n0.xy, n1.xy, w);
}

vec3 reconstruct_world_pos(vec2 uv, float raw_depth, mat4 inv_proj, mat4 inv_view) {
	float d = clamp(raw_depth, 1e-6, 0.999999);
	float ndc_z = is_opengl_depth ? (d * 2.0 - 1.0) : d;
	vec4 clip_pos = vec4(uv * 2.0 - 1.0, ndc_z, 1.0);
	vec4 view_pos = inv_proj * clip_pos;
	float w = (abs(view_pos.w) > 1e-5) ? view_pos.w : 1e-5;
	view_pos.xyz /= w;
	return (inv_view * vec4(view_pos.xyz, 1.0)).xyz;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vec3 wn_geom = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_stream_slope = clamp(length(wn_geom.xz), 0.0, 0.45);
	// 顶点色约定：COLOR.gb 存储流向 (vx, vz) * 0.5 + 0.5，COLOR.a 为浅滩掩码
	vec2 raw_flow = use_vertex_flow ? (COLOR.gb * 2.0 - 1.0) : default_flow_dir;
	float fl = length(raw_flow);
	v_flow_dir = (fl > 0.05) ? (raw_flow / fl) : normalize(default_flow_dir + vec2(1e-5, 0.0));
	v_ford_mask = COLOR.a;
}

void fragment() {
	vec2 dir = normalize(v_flow_dir);
	float freeze_t = smoothstep(0.38, 0.68, season_snow);
	float rapids_t = smoothstep(0.025, 0.105, v_stream_slope) * (1.0 - freeze_t);
	float t = water_time * flow_speed * (1.0 - 0.92 * freeze_t) * (1.0 + rapids_t * 1.15);

	// 远景自动衰减波纹倾角（从 0.11 线性衰减至 0.03），杜绝 2.5D 高俯视远景细碎高光噪点
	float cam_dist = length(CAMERA_POSITION_WORLD - v_world_pos);
	float dist_atten = mix(1.0, 0.28, smoothstep(55.0, 210.0, cam_dist));
	float eff_ripple = ripple_strength * dist_atten * (1.0 - 0.80 * freeze_t) * (1.0 + rapids_t * 0.45);

	// 1. 低频水面斜率（柔和宽广静谧水波，避免斑驳碎闪）
	vec2 slope;
	if (use_normal_map) {
		slope = sample_flow_slope_tex(v_world_pos.xz, dir, t) * (eff_ripple * 0.95);
	} else {
		float eps = 0.22;
		float h_c = flow_wave_height(v_world_pos.xz, dir, t);
		float h_x = flow_wave_height(v_world_pos.xz + vec2(eps, 0.0), dir, t);
		float h_z = flow_wave_height(v_world_pos.xz + vec2(0.0, eps), dir, t);
		slope = vec2(h_c - h_x, h_c - h_z) / eps * eff_ripple;
	}
	vec3 world_normal = normalize(vec3(slope.x, 1.0, slope.y));

	// 2. 重建未偏移处的真实水下河床/河石/桥墩世界坐标
	float raw_depth = texture(DEPTH_TEXTURE, SCREEN_UV).r;
	vec3 bed_world = reconstruct_world_pos(SCREEN_UV, raw_depth, INV_PROJECTION_MATRIX, INV_VIEW_MATRIX);
	float vertical_depth = max(0.0, v_world_pos.y - bed_world.y);

	// 3. 零鬼影水下折射（Depth Guard：偏移点若高于水面则立刻回退原始 UV）
	float refract_damp = smoothstep(0.0, 0.65, vertical_depth) * (1.0 - freeze_t);
	vec2 refract_uv = clamp(SCREEN_UV + slope * refract_strength * refract_damp, vec2(0.001), vec2(0.999));
	float ref_raw_depth = texture(DEPTH_TEXTURE, refract_uv).r;
	vec3 ref_bed_world = reconstruct_world_pos(refract_uv, ref_raw_depth, INV_PROJECTION_MATRIX, INV_VIEW_MATRIX);

	bool ref_under = ref_bed_world.y < v_world_pos.y;
	vec2 final_uv = ref_under ? refract_uv : SCREEN_UV;
	vec3 final_bed_world = ref_under ? ref_bed_world : bed_world;

	// 4. 拆分两个物理深度量：光线水下斜距 L_ray vs 垂直水深 d_vert
	float ray_len = clamp(length(v_world_pos - final_bed_world), 0.0, 12.0) * depth_scale;
	float final_vdepth = max(0.0, v_world_pos.y - final_bed_world.y);

	// 5. 比尔-朗伯连续深度透射与浅水灰绿微染（#7E9184 -> #435A5B）
	vec3 transmittance = exp(-absorption_rgb * ray_len);
	vec3 bed_lit_col = texture(SCREEN_TEXTURE, final_uv).rgb;

	vec3 tinted_bed = bed_lit_col * mix(vec3(1.0), shallow_tint * 1.42, smoothstep(0.05, 0.90, final_vdepth) * 0.45);
	vec3 transmitted_bed = tinted_bed * transmittance;

	// 6. 克制的浅岸、河石与桥墩绕流暖米白泡沫（#DFDACB，基于真实垂直水深 d_vert）
	float foam_noise = smooth_noise(v_world_pos.xz * 1.45 - dir * t * 1.2);
	float ripple_lap = sin(final_vdepth * 22.0 - water_time * 1.6) * 0.025;
	float depth_foam_zone = 1.0 - smoothstep(0.02, foam_depth_max, final_vdepth + ripple_lap);
	float foam_mask = smoothstep(0.32, 0.68, depth_foam_zone + (foam_noise - 0.5) * 0.45);
	// 浅滩处保留极轻水流涟漪感 + 山溪急流段顺流白沫（世界空间平移无弯曲莫尔条纹）
	float ford_rip = v_ford_mask * smoothstep(0.64, 0.88, foam_noise) * 0.11;
	float rp0 = fract(t * 0.45);
	float rp1 = fract(rp0 + 0.5);
	float rw  = abs(2.0 * rp0 - 1.0);
	float rf0 = smooth_noise(v_world_pos.xz * 0.72 - dir * (rp0 * 2.6));
	float rf1 = smooth_noise(v_world_pos.xz * 0.72 - dir * (rp1 * 2.6) + vec2(9.3, 4.7));
	float rapid_streak = mix(rf0, rf1, rw);
	float rapid_foam = rapids_t * smoothstep(0.54, 0.86, rapid_streak) * 0.34;
	foam_mask = clamp(foam_mask * foam_opacity + ford_rip + rapid_foam, 0.0, 0.60) * smoothstep(0.0, 0.03, vertical_depth) * (1.0 - freeze_t * 0.75);

	// 7. 温和的古卷雾天菲涅尔补光（随昼夜明暗衰减，杜绝夜间自发光穿帮）
	vec3 view_dir_world = normalize(CAMERA_POSITION_WORLD - v_world_pos);
	float ndotv = clamp(dot(world_normal, view_dir_world), 0.0, 1.0);
	float fresnel = pow(max(1.0 - ndotv, 1e-4), 3.2) * fresnel_boost * smoothstep(0.05, 0.5, final_vdepth);

	// 8. 通道分离输出（彻底防止河底二次打光！）：
	//    河底透射 + 薄雾菲涅尔进 EMISSION；水体青黛散射 + 泡沫进 ALBEDO（接收真实阳光与山体/桥体阴影）
	vec3 water_body_weight = (vec3(1.0) - transmittance) * (1.0 - foam_mask);
	vec3 out_albedo = deep_scatter * water_body_weight + foam_color * foam_mask;
	vec3 out_emission = transmitted_bed * (1.0 - foam_mask) * (1.0 - fresnel)
	                  + (sky_haze_color * day_light_scale) * fresnel * (1.0 - foam_mask);

	// 冬季冰封：过渡为半透霜白冰面（可通行）
	if (freeze_t > 0.01) {
		vec3 ice_col = vec3(0.68, 0.75, 0.78);
		out_albedo = mix(out_albedo, ice_col, freeze_t * 0.80);
		out_emission *= (1.0 - freeze_t * 0.75);
	}

	// 战争迷雾联动（严格对齐 map_fog.gdshaderinc：f.r = 永久探索，f.g = 实时视野；未探索区无缝沉入古卷迷雾）
	float fog_spec_scale = 1.0;
	if (fog_enabled) {
		vec2 f = vec2(0.0);
		if (fog_rect.z > 0.0 && fog_rect.w > 0.0) {
			vec2 fog_uv = (v_world_pos.xz - fog_rect.xy) / fog_rect.zw;
			if (all(greaterThanEqual(fog_uv, vec2(0.0))) && all(lessThanEqual(fog_uv, vec2(1.0)))) {
				f = texture(fog_texture, clamp(fog_uv, vec2(0.005), vec2(0.995))).rg;
			}
		}
		float wash = textureLod(fog_paper, v_world_pos.xz / 156.0, 1.0).r - 0.885;
		float fibre = textureLod(fog_paper, v_world_pos.xz / 48.0, 0.0).r - 0.885;
		float seen = smoothstep(0.08, 0.24, f.g);
		float clear_vis = smoothstep(0.32, 0.56, f.g);
		float raw_rev = max(f.r, smoothstep(0.015, 0.21, f.g));
		float reveal = smoothstep(0.02, 0.96, raw_rev + (wash + fibre) * raw_rev * (1.0 - raw_rev) * 2.4);

		float dim = mix(mix(0.42, 0.68, seen), 1.0, clear_vis);
		vec3 shroud_col = max(vec3(0.115, 0.095, 0.076) + vec3(wash * 0.28 + fibre * 0.16), vec3(0.03));
		out_albedo *= dim * reveal;
		out_emission = out_emission * (dim * reveal) + shroud_col * (1.0 - reveal);
		fog_spec_scale = reveal * clear_vis;
	}

	ALBEDO = clamp(out_albedo, vec3(0.0), vec3(0.95));
	EMISSION = clamp(out_emission, vec3(0.0), vec3(1.4));
	NORMAL = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);
	ROUGHNESS = mix(mix(water_roughness, 0.85, foam_mask), 0.36, freeze_t);
	SPECULAR  = mix(mix(water_specular, 0.05, foam_mask), 0.42, freeze_t) * fog_spec_scale;
	METALLIC  = 0.0;

	// 极浅水线柔边淡出，消除水面网格与岸坡交界处的像素锯齿
	ALPHA = smoothstep(0.0, shore_fade_depth, vertical_depth);
}
