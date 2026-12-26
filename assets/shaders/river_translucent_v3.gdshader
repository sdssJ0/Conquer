shader_type spatial;
// Banded water over a refracted bed. Only the water volume receives direct light.
render_mode blend_mix, depth_draw_never, cull_back;

uniform sampler2D SCREEN_TEXTURE : hint_screen_texture, filter_linear;
uniform sampler2D DEPTH_TEXTURE  : hint_depth_texture,  filter_nearest;
uniform sampler2D water_normal_a : hint_normal, filter_linear_mipmap, repeat_enable;

// World-space optical depth. XY is the first sample in metres, Z is pitch and W is range.
uniform sampler2D channel_depth_tex : filter_linear, repeat_disable;
uniform vec4 channel_grid = vec4(0.0, 0.0, 2.0, 1.85);

// --- Fog of War & Season / Atmosphere ---
uniform sampler2D fog_texture : filter_linear, repeat_disable;
uniform sampler2D fog_paper   : repeat_enable, filter_linear_mipmap;
uniform vec4 fog_rect = vec4(0.0);
uniform bool fog_enabled = false;
uniform float season_snow : hint_range(0.0, 1.0) = 0.0;
uniform float water_time = 0.0;
uniform float day_light_scale : hint_range(0.08, 1.2) = 1.0;

// Sand showing through a mint shelf, jade shallows, teal channel and slate pool.
uniform vec3 shallow_tint  : source_color = vec3(0.69, 0.81, 0.68);
uniform vec3 shelf_color   : source_color = vec3(0.35, 0.71, 0.62);
uniform vec3 mid_water_col : source_color = vec3(0.21, 0.56, 0.55);
uniform vec3 deep_scatter  : source_color = vec3(0.22, 0.42, 0.45);
uniform vec3 caustic_color   : source_color = vec3(0.76, 0.98, 0.94); // Sunlit aqua caustic web
uniform vec3 absorption_rgb  = vec3(1.22, 0.52, 0.42);                // Strong red absorption -> crystal aqua-blue depth
uniform float depth_scale    : hint_range(0.2, 3.0) = 1.15;

// --- Flow, Ripples & Refraction ---
uniform bool  use_vertex_flow  = true;
uniform vec2  default_flow_dir = vec2(0.0, 1.0);
uniform float flow_speed       : hint_range(0.0, 2.0)  = 0.44;
uniform float ripple_strength  : hint_range(0.0, 0.35) = 0.14;
uniform float refract_strength : hint_range(0.0, 0.02) = 0.0085;

// --- Stylized Hand-Painted Shore & Rock Foam ---
uniform vec3  foam_color       : source_color = vec3(0.95, 0.97, 0.96); // Clean bright Ghibli foam white
uniform float foam_depth_max   : hint_range(0.05, 0.8) = 0.09;
uniform float foam_opacity     : hint_range(0.0, 1.0)  = 0.68;
uniform float shore_fade_depth : hint_range(0.01, 0.2) = 0.045;

// --- Surface Shine & Stylized Sky Fresnel ---
uniform float water_roughness  : hint_range(0.05, 0.6) = 0.46;
uniform float water_specular   : hint_range(0.0, 1.0)  = 0.09;
uniform vec3  sky_haze_color   : source_color = vec3(0.58, 0.82, 0.92);
uniform float fresnel_boost    : hint_range(0.0, 0.6)  = 0.14;

uniform bool is_opengl_depth = false;

varying vec3 v_world_pos;
varying vec2 v_flow_dir;
varying float v_stream_slope;
varying float v_waterfall;
varying float v_splash_pool;

vec2 hash22(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.xx + p3.yz) * p3.zy);
}

// Integer lattice keys keep shared corners identical across neighbouring noise cells.
float hash21(vec2 p) {
	uvec2 q = uvec2(ivec2(p));
	uint h = (q.x * 1597334677u) ^ (q.y * 3812015801u);
	h ^= h >> 16u;
	h *= 2246822519u;
	h ^= h >> 13u;
	return float(h >> 8u) * (1.0 / 16777216.0);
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

// Crisp cellular Voronoi edge caustic pattern (signature Zelda / Ghibli underwater light net!)
float voronoi_caustic(vec2 p) {
	vec2 n = floor(p);
	vec2 f = fract(p);
	float md1 = 8.0;
	float md2 = 8.0;
	for (int j = -1; j <= 1; j++) {
		for (int i = -1; i <= 1; i++) {
			vec2 g = vec2(float(i), float(j));
			vec2 o = hash22(n + g);
			vec2 r = g + o - f;
			float d = dot(r, r);
			if (d < md1) {
				md2 = md1;
				md1 = d;
			} else if (d < md2) {
				md2 = d;
			}
		}
	}
	float edge = sqrt(md2) - sqrt(md1);
	return 1.0 - smoothstep(0.0, 0.18, edge);
}

// Translation-invariant dual-phase normal advection (zero bend moire at any world coordinate!)
vec2 sample_flow_slope_tex(vec2 world_xz, vec2 dir, float t) {
	float p0 = fract(t * 0.26);
	float p1 = fract(p0 + 0.5);
	float w  = abs(2.0 * p0 - 1.0);
	vec2 base_uv = world_xz * 0.056;
	vec3 n0 = texture(water_normal_a, base_uv - dir * (p0 * 0.95)).xyz * 2.0 - 1.0;
	vec3 n1 = texture(water_normal_a, base_uv - dir * (p1 * 0.95) + vec2(0.37, 0.61)).xyz * 2.0 - 1.0;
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
	v_stream_slope = clamp(length(wn_geom.xz), 0.0, 0.85);
	v_waterfall = COLOR.r;
	v_splash_pool = COLOR.a;
	vec2 raw_flow = use_vertex_flow ? (COLOR.gb * 2.0 - 1.0) : default_flow_dir;
	float fl = length(raw_flow);
	v_flow_dir = (fl > 0.05) ? (raw_flow / fl) : normalize(default_flow_dir + vec2(1e-5, 0.0));
}

void fragment() {
	vec2 dir = length(v_flow_dir) > 0.001 ? normalize(v_flow_dir) : default_flow_dir;
	vec2 perp = vec2(-dir.y, dir.x);
	float freeze_t = smoothstep(0.38, 0.68, season_snow);
	float rapids_t = smoothstep(0.024, 0.10, v_stream_slope) * (1.0 - freeze_t);
	float t = water_time * flow_speed * (1.0 - 0.92 * freeze_t) * (1.0 + rapids_t * 1.10);

	float cam_dist = length(CAMERA_POSITION_WORLD - v_world_pos);
	float dist_atten = mix(1.0, 0.34, smoothstep(55.0, 220.0, cam_dist));
	float eff_ripple = ripple_strength * dist_atten * (1.0 - 0.80 * freeze_t) * (1.0 + rapids_t * 0.40);

	// 1. Sample world-locked 2.0m optical depth (R) & continuous RiverSdf (G: 0.5 = exact shoreline, >0.5 inside water!)
	//    Doing this FIRST guarantees:
	//      (a) ZERO floating water slabs poking out of steep mountain cliffs (world_sdf > 0.16m -> discard!)
	//      (b) 100% zoom-invariant river silhouette, depth bands, caustics & shoreline across 2.0m <-> 3.2m LOD switches!
	vec2 cell = (v_world_pos.xz - channel_grid.xy) / channel_grid.z;
	vec2 channel_uv = (cell + vec2(0.5)) / vec2(textureSize(channel_depth_tex, 0));
	vec2 channel_rg = texture(channel_depth_tex, channel_uv).rg;
	float channel_depth = channel_rg.r * channel_grid.w;
	float world_sdf = (0.5 - channel_rg.g) * 6.0; // <0 inside river/lake, >0 dry land/cliff
	float sdf_alpha = smoothstep(0.16, -0.26, world_sdf);
	if (sdf_alpha < 0.004) {
		discard;
	}

	// 2. World-space dual-phase stylized wave normal
	vec2 slope = sample_flow_slope_tex(v_world_pos.xz, dir, t) * eff_ripple;
	vec3 world_normal = normalize(vec3(slope.x, 1.0, slope.y));

	// 3. Reconstruct true underwater riverbed position ONLY for Depth-Guard refraction & underwater contact
	float raw_depth = texture(DEPTH_TEXTURE, SCREEN_UV).r;
	vec3 bed_world = reconstruct_world_pos(SCREEN_UV, raw_depth, INV_PROJECTION_MATRIX, INV_VIEW_MATRIX);
	float vertical_depth = max(0.0, v_world_pos.y - bed_world.y);

	// 4. Depth-Guard zero-ghost underwater refraction
	float refract_damp = smoothstep(0.0, 0.55, channel_depth) * (1.0 - freeze_t);
	vec2 refract_uv = clamp(SCREEN_UV + slope * refract_strength * refract_damp, vec2(0.001), vec2(0.999));
	float ref_raw_depth = texture(DEPTH_TEXTURE, refract_uv).r;
	vec3 ref_bed_world = reconstruct_world_pos(refract_uv, ref_raw_depth, INV_PROJECTION_MATRIX, INV_VIEW_MATRIX);

	bool ref_under = ref_bed_world.y < v_world_pos.y;
	vec2 final_uv = ref_under ? refract_uv : SCREEN_UV;
	vec3 final_bed_world = ref_under ? ref_bed_world : bed_world;

	// 5. World-space Beer-Lambert transmittance & banded depth palette (100% zoom & LOD invariant!)
	float world_ray_len = clamp(channel_depth * 1.25 + max(0.0, -world_sdf) * 0.08, 0.0, 6.0) * depth_scale;
	vec3 transmittance = exp(-absorption_rgb * world_ray_len);
	vec3 bed_lit_col = texture(SCREEN_TEXTURE, final_uv).rgb;
	float bank_noise = smooth_noise(v_world_pos.xz * 0.18);
	float depth = 0.055 + channel_depth * mix(0.96, 1.38, bank_noise);
	// Fixed transition widths in metres, independent of pixel size or zoom.
	float shelf = smoothstep(0.19, 0.28, depth);
	float channel = smoothstep(0.44, 0.56, depth);
	float pool = smoothstep(0.81, 0.95, depth);
	float basin = smoothstep(1.13, 1.27, channel_depth * 1.12);
	vec3 water_tint = mix(shallow_tint, shelf_color, shelf);
	water_tint = mix(water_tint, mid_water_col, channel);
	water_tint = mix(water_tint, deep_scatter, 0.52 * pool + 0.48 * basin);

	// Dual counter-scrolling Voronoi cellular caustics web ("网状条纹") driven by world-space depth (zero zoom shift!)
	float caustic_fade = smoothstep(0.02, 0.16, channel_depth + max(0.0, -world_sdf) * 0.25)
		* (1.0 - smoothstep(1.35, 2.85, channel_depth) * 0.68);
	float caustic_dist_fade = 1.0 - smoothstep(130.0, 260.0, cam_dist);
	// Project caustics on world XZ (with tiny gentle refraction offset) so zoom/LOD bed mesh shifts NEVER distort the caustic net!
	vec2 caustic_xz = v_world_pos.xz + slope * 0.45;
	float c1 = voronoi_caustic(caustic_xz * 0.36 - dir * (t * 0.90));
	float c2 = voronoi_caustic(caustic_xz * 0.50 - dir * (t * 0.50) + perp * (t * 0.24) + vec2(4.7, 2.3));
	float caustic_net = smoothstep(0.50, 0.90, max(c1, c2 * 0.85));
	float sun_caustic = day_light_scale * day_light_scale;
	vec3 caustic_glow = caustic_color * (caustic_net * caustic_fade * caustic_dist_fade * sun_caustic * 0.34 * (1.0 - freeze_t));

	// Let the original caustic net pass through at its original strength.
	// Keep the underlying sand and stone visible without tinting the channel brown.
	float bed_share = mix(0.46, 0.21, shelf) * (1.0 - 0.52 * channel - 0.32 * pool);
	vec3 transmitted_bed = bed_lit_col * vec3(0.84, 1.0, 0.95) * bed_share + caustic_glow * transmittance;
	float light = clamp(day_light_scale, 0.08, 1.0);
	float daylight = smoothstep(0.18, 0.95, light);
	vec3 ambient_tint = mix(vec3(0.46, 0.77, 0.98), vec3(1.0), daylight);
	vec3 body = water_tint * (1.0 - bed_share);
	vec3 out_albedo = body * 0.55;
	vec3 out_emission = transmitted_bed + body * ambient_tint * light * 0.56;

	// Low-contrast sky reflection & world-space subtle shoreline ribbon (fixed metric SDF -> ZERO zoom jitter & ZERO creek grid bars!)
	vec3 view_dir_world = normalize(CAMERA_POSITION_WORLD - v_world_pos);
	float grazing = 1.0 - clamp(dot(world_normal, view_dir_world), 0.0, 1.0);
	out_emission += sky_haze_color * light * fresnel_boost * grazing * grazing * shelf;
	float shore_noise = smooth_noise(v_world_pos.xz * 0.37 - dir * t * 0.12);
	float shore_target = -(0.22 + 0.18 * shore_noise);
	float shore_band = 1.0 - smoothstep(0.06, 0.20, abs(world_sdf - shore_target));
	// Only draw subtle shore foam contour on wider streams/lakes (never box in narrow Tier 1 mountain creeks!)
	float wide_river_allow = smoothstep(0.22, 0.55, channel_depth);
	float foam_mask = shore_band * smoothstep(0.22, 0.55, shore_noise) * foam_opacity * 0.55 * wide_river_allow * (1.0 - freeze_t);
	out_albedo = mix(out_albedo, foam_color * 0.58, foam_mask);
	out_emission = mix(out_emission, foam_color * ambient_tint * light * 0.89, foam_mask);

	// Stage 5: Steep Mountain Waterfalls (translucent aqua + crisp vertical white falling streaks)
	//          + Plunge-Pool Bottom White Splash Foam (lacy boiling whitewater spray at the foot of drops).
	// Zero impact on calm rivers or mirror-flat lakes (v_waterfall == 0 && v_splash_pool == 0).
	float waterfall_foam = 0.0;
	float splash_foam = 0.0;
	if (v_waterfall > 0.01 && freeze_t < 0.95) {
		// Project along the falling water curtain (includes -v_world_pos.y so streaks run strictly vertically down cliff drops!)
		float along_fall = dot(v_world_pos.xz, dir) - v_world_pos.y * 0.95;
		float across_fall = dot(v_world_pos.xz, perp);
		float t_fall = water_time * 2.55;
		float streak_a = smooth_noise(vec2(across_fall * 1.95, along_fall * 0.16 - t_fall));
		float streak_b = smooth_noise(vec2(across_fall * 3.85 + 3.7, along_fall * 0.28 - t_fall * 1.55));
		float rib = streak_a * 0.58 + streak_b * 0.42;
		float white_streaks = smoothstep(0.42, 0.78, rib);
		float fall_w = smoothstep(0.06, 0.55, v_waterfall) * (1.0 - freeze_t);
		// Base falling water stays vibrant aerated aqua-teal so crisp white vertical streaks stand out sharply!
		vec3 fall_base_col = mix(vec3(0.42, 0.82, 0.84), vec3(0.97, 0.99, 1.0), white_streaks);
		waterfall_foam = clamp(fall_w * (0.28 + 0.68 * white_streaks), 0.0, 0.95);

		out_albedo = mix(out_albedo, fall_base_col * 0.64, fall_w * 0.82);
		out_emission = mix(out_emission, fall_base_col * ambient_tint * light * (0.84 + 0.26 * white_streaks), fall_w * 0.88);
	}
	if (v_splash_pool > 0.01 && freeze_t < 0.95) {
		// Lively frothy white splashing foam & concentric spray rings pooling at the bottom of the waterfall
		float t_sp = water_time * 1.55;
		float sp_n1 = smooth_noise(v_world_pos.xz * 0.95 - dir * (t_sp * 0.65));
		float sp_n2 = smooth_noise(v_world_pos.xz * 2.15 + perp * (t_sp * 0.45) - dir * (t_sp * 0.95) + vec2(5.1, 9.3));
		float ring_wave = 0.5 + 0.5 * sin(v_splash_pool * 16.0 - t_sp * 4.2 + sp_n1 * 4.0);
		float lacy_foam = smoothstep(0.32, 0.74, sp_n1 * 0.46 + sp_n2 * 0.34 + ring_wave * 0.26);
		// Dense white impact core right at the waterfall foot + lacy breaking spray rings spreading outward!
		float core_splash = smoothstep(0.55, 0.95, v_splash_pool) * 0.55;
		splash_foam = clamp(max(core_splash, v_splash_pool * lacy_foam * 1.15) * (1.0 - freeze_t), 0.0, 0.96);

		vec3 splash_white = mix(vec3(0.84, 0.96, 0.97), vec3(0.98, 0.99, 1.0), lacy_foam);
		out_albedo = mix(out_albedo, splash_white * 0.72, splash_foam);
		out_emission = mix(out_emission, splash_white * ambient_tint * light * 1.08, splash_foam);
	}
	float total_foam = max(foam_mask, max(waterfall_foam, splash_foam));

	// Winter frozen stream
	if (freeze_t > 0.01) {
		vec3 ice_col = vec3(0.72, 0.84, 0.88);
		out_albedo = mix(out_albedo, ice_col, freeze_t * 0.82);
		out_emission *= (1.0 - freeze_t * 0.72);
	}

	// 9. Exact 2.5D Fog of War integration (f.r = explored, f.g = live sight)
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

	ALBEDO = clamp(out_albedo, vec3(0.0), vec3(0.98));
	EMISSION = clamp(out_emission, vec3(0.0), vec3(1.5));
	NORMAL = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);
	ROUGHNESS = mix(mix(water_roughness, 0.82, total_foam), 0.30, freeze_t);
	SPECULAR  = mix(mix(water_specular, 0.08, total_foam), 0.48, freeze_t) * fog_spec_scale;
	METALLIC  = 0.0;

	// Strictly world-space SDF shoreline alpha -> 100% zoom/LOD invariant, ZERO floating cliff slabs, ZERO grid bars!
	float base_alpha = sdf_alpha * smoothstep(0.005, 0.12, channel_depth + max(0.0, -world_sdf) * 0.45);
	float fall_alpha = sdf_alpha * max(waterfall_foam * 0.94, splash_foam * 0.90);
	ALPHA = clamp(max(base_alpha, fall_alpha), 0.0, 1.0);
}
