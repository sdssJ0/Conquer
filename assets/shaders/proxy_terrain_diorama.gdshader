shader_type spatial;
render_mode cull_disabled, diffuse_burley, specular_disabled;

// --- 宏观平滑法线滑动窗口（由 LightingProxy3D.SyncTerrainMesh 同步） ---
uniform sampler2D window_normal_tex : filter_linear, repeat_disable;
uniform vec2 window_origin_xz = vec2(0.0);
uniform vec2 window_size_xz   = vec2(128.0);

// --- 宏观大片结构参数（决定山体大骨架与明暗大块面） ---
uniform float macro_cell_size  : hint_range(5.0, 22.0) = 11.0; // 大岩面平均跨度（米）
uniform float macro_y_scale    : hint_range(0.8, 2.5)  = 1.35; // 垂直压缩比（让峭壁自然分层不拉丝）
uniform float macro_slab_tilt  : hint_range(0.0, 0.35) = 0.16; // 相邻大岩面之间的雕塑折角幅度
uniform float macro_bevel_w    : hint_range(0.01, 0.14)= 0.045;// 大岩面交界微倒角宽度

// --- 微观小切片参数（在大面边界与陡崖处嵌入受控小切面） ---
uniform float micro_cell_size      : hint_range(1.5, 7.0)  = 3.2;  // 小切片跨度（米）
uniform float micro_y_scale        : hint_range(0.8, 2.5)  = 1.45;
uniform float micro_chisel_angle   : hint_range(0.0, 0.45) = 0.25; // 小切片相对大面的最大偏转（限幅防乱！）
uniform float edge_chip_band       : hint_range(0.08, 0.45)= 0.28; // 大面边缘碎切带宽度（越大覆盖越广）
uniform float cliff_micro_boost    : hint_range(0.0, 1.0)  = 0.72; // 极陡峭壁额外增加小切片权重
uniform float interior_micro_floor : hint_range(0.0, 0.40) = 0.10; // 大面中心保留的极轻切痕下限（0=中心纯平）

// --- 切面明度与棱线干扫润色 ---
uniform float slab_tone_var      : hint_range(0.0, 0.08) = 0.028;// 大岩面微弱明度差（强化大结构）
uniform float micro_tone_var     : hint_range(0.0, 0.06) = 0.016;// 小切片微弱明度差
uniform float edge_drybrush_lift : hint_range(0.0, 0.22) = 0.09; // 凸棱干扫高光
uniform float crevice_darken     : hint_range(0.0, 0.20) = 0.07; // 极克制的凹缝压暗

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_vcol;

// 无 sin() 精度退化的纯乘加 3D 哈希（无限大世界坐标下零抖动）
vec3 _hash33(vec3 p3) {
	p3 = fract(p3 * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yxz + 33.33);
	return fract((p3.xxy + p3.yxx) * p3.zyx);
}

// 3D Voronoi：返回特征点中心、整数块 ID 与几何均匀的到晶面精确距离 edge_dist
void _voronoi3(vec3 p, out vec3 out_center, out vec3 out_id, out float out_edge) {
	vec3 n = floor(p);
	vec3 f = fract(p);

	float d1 = 1e9;
	float d2 = 1e9;
	vec3 r1 = vec3(0.0);
	vec3 r2 = vec3(0.0);
	vec3 best_id = n;

	for (int k = -1; k <= 1; k++) {
		for (int j = -1; j <= 1; j++) {
			for (int i = -1; i <= 1; i++) {
				vec3 g = vec3(float(i), float(j), float(k));
				vec3 cid = n + g;
				// 特征点约束在 [0.16, 0.84]，杜绝针状畸形碎条
				vec3 o = vec3(0.16) + _hash33(cid) * 0.68;
				vec3 r = g + o - f;
				float d = dot(r, r);
				if (d < d1) {
					d2 = d1;
					r2 = r1;
					d1 = d;
					r1 = r;
					best_id = cid;
				} else if (d < d2) {
					d2 = d;
					r2 = r;
				}
			}
		}
	}

	out_id = best_id;
	out_center = p + r1;
	vec3 diff = r2 - r1;
	float diff_len = max(length(diff), 1e-4);
	out_edge = dot(0.5 * (r1 + r2), diff / diff_len);
}

vec3 _sample_macro_normal(vec2 wxz) {
	vec2 uv = clamp((wxz - window_origin_xz) / max(window_size_xz, vec2(1.0)), vec2(0.005), vec2(0.995));
	return normalize(texture(window_normal_tex, uv).rgb * 2.0 - 1.0);
}

vec3 _tangent_tilt(vec3 base_n, vec3 rand_vec) {
	vec3 t = rand_vec - base_n * dot(rand_vec, base_n);
	float l = length(t);
	return (l > 1e-4) ? (t / l) : vec3(0.0);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_vcol = COLOR;
}

void fragment() {
	float rock_mask = v_vcol.r;
	float curv      = v_vcol.g; // 0.5 中性，>0.5 凸棱，<0.5 凹缝
	float ao        = v_vcol.b;

	vec3 n_smooth_w = normalize(v_world_normal);
	vec3 n_final_w  = n_smooth_w;
	float base_val  = ao;

	// 仅在山岩区计算双尺度 3D Voronoi（平原零开销）
	if (rock_mask > 0.01) {
		// --------------------------------------------------------
		// 1. 宏观大岩面（Macro Slabs）：奠定整座山的清晰大明暗结构
		// --------------------------------------------------------
		vec3 p_macro = vec3(v_world_pos.x, v_world_pos.y * macro_y_scale, v_world_pos.z) / macro_cell_size;
		vec3 c_macro, id_macro;
		float edge_macro;
		_voronoi3(p_macro, c_macro, id_macro, edge_macro);

		vec2 c_macro_xz = c_macro.xz * macro_cell_size;
		vec3 n_macro = _sample_macro_normal(c_macro_xz);
		vec3 h_macro = _hash33(id_macro + vec3(3.1, 7.7, 11.3)) * 2.0 - 1.0;
		n_macro = normalize(n_macro + _tangent_tilt(n_macro, h_macro) * macro_slab_tilt);

		// --------------------------------------------------------
		// 2. 微观小切片（Micro Chiseled Cuts）：围绕大面受控偏转
		// --------------------------------------------------------
		// 水平旋转 29° 错开与大网格的对齐
		vec2 rot_xz = vec2(
			v_world_pos.x * 0.8746 - v_world_pos.z * 0.4848,
			v_world_pos.x * 0.4848 + v_world_pos.z * 0.8746
		);
		vec3 p_micro = vec3(rot_xz.x, v_world_pos.y * micro_y_scale, rot_xz.y) / micro_cell_size;
		vec3 c_micro, id_micro;
		float edge_micro;
		_voronoi3(p_micro, c_micro, id_micro, edge_micro);

		vec3 h_micro = _hash33(id_micro + vec3(19.7, 43.1, 7.3)) * 2.0 - 1.0;
		// 小切片法线锚定在 n_macro 上做限幅偏转（绝不反相破坏大块明暗）
		vec3 n_micro = normalize(n_macro + _tangent_tilt(n_macro, h_micro) * micro_chisel_angle);

		// --------------------------------------------------------
		// 3. 疏密聚集控制：大面中心安静，棱边与极陡峭壁嵌小切片
		// --------------------------------------------------------
		float edge_chip  = 1.0 - smoothstep(0.04, edge_chip_band, edge_macro);
		float steep_drop = smoothstep(0.42, 0.76, 1.0 - n_smooth_w.y);
		float micro_w    = clamp(max(edge_chip, steep_drop * cliff_micro_boost), interior_micro_floor, 1.0);

		vec3 n_faceted_w = normalize(mix(n_macro, n_micro, micro_w));

		// 大岩面交界处做极窄微倒角（消除 1px 锯齿并带出石雕打磨质感）
		float bevel_t = 1.0 - smoothstep(0.0, macro_bevel_w, edge_macro);
		n_faceted_w = normalize(mix(n_faceted_w, n_smooth_w, bevel_t * 0.55));

		// 平原平滑 -> 山岩层级切面自然过渡
		n_final_w = normalize(mix(n_smooth_w, n_faceted_w, rock_mask));

		// --------------------------------------------------------
		// 4. 极克制的块面明度分离 + 凸棱干扫高光
		// --------------------------------------------------------
		float macro_tone = h_macro.x * slab_tone_var;
		float micro_tone = h_micro.y * micro_tone_var * micro_w;
		float rim_highlight = bevel_t * smoothstep(0.50, 0.78, curv) * edge_drybrush_lift;
		float crevice = (1.0 - smoothstep(0.18, 0.46, curv)) * crevice_darken;

		base_val += (macro_tone + micro_tone + rim_highlight - crevice) * rock_mask;
	}

	NORMAL = normalize(mat3(VIEW_MATRIX) * n_final_w);
	ALBEDO = vec3(clamp(base_val, 0.72, 1.10));
	ROUGHNESS = 0.95;
	METALLIC = 0.0;
}
