shader_type canvas_item;

#include "res://assets/shaders/cloud_shadow.gdshaderinc"
uniform float pixels_per_meter = 16.0;
uniform float quad_width = 16.0;

global uniform vec3 battle_light_dir;
global uniform float battle_night_factor;
global uniform float battle_3d_lighting_active;
varying vec2 local_shadow;
varying vec2 unit_axis_x;
varying vec2 unit_axis_y;
uniform bool spear_batch = false;
uniform bool pigment_masks = false;
varying vec2 pole_uv;
varying flat float distant;
varying vec4 instance_tint;
varying vec3 hit_pose;
varying vec2 unit_uv;
varying vec2 world_m;
varying vec2 wear;
varying flat float vet_rank;

void vertex() {
	instance_tint = COLOR;
	float screen_width = quad_width * length((CANVAS_MATRIX * MODEL_MATRIX)[0].xy);
	distant = 1.0 - smoothstep(6.0, 15.0, screen_width);
	unit_axis_x = normalize(MODEL_MATRIX[0].xy);
	unit_axis_y = normalize(MODEL_MATRIX[1].xy);
    local_shadow = -vec2(dot(battle_light_dir.xy, unit_axis_x),
                         dot(battle_light_dir.xy, unit_axis_y)) * 0.095;
	world_m = MODEL_MATRIX[3].xy / pixels_per_meter;
	// Exact 24-bit integer from EntityBuffers. Adding 0.5 would round odd values up.
	uint packed_pose = uint(INSTANCE_CUSTOM.b);
	float brace = spear_batch ? float(packed_pose >> 21u) / 7.0 : 0.0;
	float shield = spear_batch ? 0.0 : float((packed_pose >> 21u) & 1u);
	float balance = (float((packed_pose >> 16u) & 31u) - 15.0) / 15.0;
	float swing = (float((packed_pose >> 11u) & 31u) - 15.0) * 0.024;
	float steady = float((packed_pose >> 10u) & 1u);
	float morale = float((packed_pose >> 8u) & 3u);
	float color_bits = floor(COLOR.a * 255.0 + 0.5);
	float seed = mod(color_bits, 16.0) / 15.0;
	wear = vec2(float(packed_pose & 63u) / 63.0, floor(color_bits / 16.0) / 15.0);
	vet_rank = float((packed_pose >> 6u) & 3u);
	float attack_age = max(0.0, sim_time - INSTANCE_CUSTOM.r);
	float hit_age = max(0.0, sim_time - INSTANCE_CUSTOM.g);
	float flash = max(0.0, 1.0 - hit_age / 0.09);
	float squash = 0.16 * exp(-18.0 * attack_age) - 0.18 * exp(-18.0 * hit_age);
	float lunge = 0.32 * exp(-16.0 * attack_age);
	float cap_push = 0.26 * exp(-15.0 * attack_age)
		- mix(0.14, 0.22, shield) * exp(-15.0 * hit_age);
	float cap_swing = swing * exp(-14.0 * hit_age);
	hit_pose = vec3(flash, cap_push * pixels_per_meter / quad_width, cap_swing);
	float breathe = steady * 0.022 * sin(sim_time * TAU / mix(2.4, 3.2, seed) + seed * 27.0);
	float glance_phase = mod(sim_time + seed * 11.7, mix(3.5, 6.5, seed));
	float glance = steady * 0.105 * sin(glance_phase * 5.1) * (1.0 - smoothstep(0.45, 1.2, glance_phase)) * (seed * 2.0 - 1.0);
	float tremor = step(0.5, morale) * sin(sim_time * 6.1 + seed * 33.0);
	float order_age = sim_time - INSTANCE_CUSTOM.a;
	float response = (smoothstep(0.0, 0.045, order_age) - smoothstep(0.055, 0.20, order_age));
	float turn = glance + 0.122 * tremor + balance * 0.12 + response * 0.095 * (seed * 2.0 - 1.0);
	float padding = 1.0 + min(0.5, 2.3 * (abs(hit_pose.y) + abs(cap_swing))) + 0.22 * wear.x;
	vec2 local = (UV - 0.5) * padding;
	pole_uv = vec2(0.0);
	if (spear_batch) {
		// Rotate the whole pole around the hand. Extend only the sides it reaches,
		// leaving the counter's texel density and centre unchanged.
		float angle = -0.79 * (1.0 - brace) + cap_swing * 0.45;
		vec2 axis = vec2(cos(angle), sin(angle));
		vec2 hand = vec2(mix(-0.06, 0.16, brace) + hit_pose.y * 0.65, -0.095);
		vec2 tip = hand + axis * 0.98;
		vec2 butt = hand - axis * 0.40;
		vec2 lo = min(vec2(-0.5 * padding), min(tip, butt) - 0.12);
		vec2 hi = max(vec2(0.5 * padding), max(tip, butt) + 0.12);
		local = mix(lo, hi, UV);
		vec2 rel = local - hand;
		pole_uv = vec2(dot(rel, axis), dot(rel, vec2(-axis.y, axis.x)));
		turn *= 1.0 - brace;
	}
	unit_uv = local + 0.5;
	VERTEX = local * quad_width * vec2(1.0 + squash + breathe - 0.06 * response, 1.0 - squash * 0.85 + breathe);
	VERTEX = mat2(vec2(cos(turn), sin(turn)), vec2(-sin(turn), cos(turn))) * VERTEX;
	VERTEX += vec2(lunge + response * 0.115, 0.10 * tremor + 0.10 * balance) * pixels_per_meter;
}

void fragment() {
	vec2 sample_uv = unit_uv;
	if (abs(hit_pose.y) + abs(hit_pose.z) > 0.001) {
		// Keep the rear of the baked counter anchored while its front flexes.
		float front = smoothstep(0.48, 0.82, unit_uv.x);
		vec2 pivot = vec2(0.61, 0.5);
		vec2 q = unit_uv - pivot;
		float angle = -hit_pose.z * front;
		float c = cos(angle);
		float s = sin(angle);
		sample_uv = pivot + mat2(vec2(c, s), vec2(-s, c)) * q;
		sample_uv.x -= hit_pose.y * front;
	}
	float inside = float(all(greaterThanEqual(sample_uv, vec2(0.0))) && all(lessThanEqual(sample_uv, vec2(1.0))));
	vec4 ink = texture(TEXTURE, sample_uv);
	ink.a *= inside;
	// Preserve a readable silhouette when a mip averages edges with the paper.
	ink.a = mix(ink.a, smoothstep(0.13, 0.79, ink.a), distant * 0.84);
	float coverage = smoothstep(0.22, 0.70, ink.a);
	float rim = smoothstep(0.28, 0.50, length(unit_uv - 0.5));
	vec3 paper = ink.rgb * instance_tint.rgb;
	if (pigment_masks) {
		paper = ink.r * instance_tint.rgb + ink.g * vec3(0.96, 0.72, 0.36) + ink.b * vec3(1.0, 0.94, 0.78);
	}
	paper = mix(paper, vec3(0.26, 0.52, 0.60), wear.x * rim * 0.24);
	float abrasions = cloud_noise(unit_uv * 15.0 + world_m * 0.2);
	paper *= 1.0 - 0.14 * smoothstep(0.35, 0.94, wear.y) * rim * mix(0.32, 1.0, abrasions);
	vec3 tint = mix(paper, vec3(1.0, 0.976, 0.922),
		hit_pose.x * coverage * 0.85);
	// Clear Veteran (Rank 1: bright silver-gold rim) & Elite (Rank 2: rich imperial gold rim + crest) markers
	if (vet_rank > 0.5) {
		float edge_band = smoothstep(0.22, 0.44, length(unit_uv - 0.5)) * coverage;
		if (vet_rank > 1.5) {
			vec3 elite_gold = vec3(1.0, 0.84, 0.28);
			tint = mix(tint, elite_gold, edge_band * 0.72);
			float crest = 1.0 - smoothstep(0.06, 0.13, length(unit_uv - vec2(0.44, 0.50)));
			tint = mix(tint, vec3(1.0, 0.90, 0.44), crest * coverage * 0.82);
		} else {
			vec3 vet_silver_gold = vec3(0.95, 0.88, 0.66);
			tint = mix(tint, vet_silver_gold, edge_band * 0.54);
		}
	}
	float final_alpha = ink.a;
	if (wear.x > 0.045) {
		vec2 shadow_uv = vec2(0.5) + (unit_uv - vec2(0.5) - local_shadow * wear.x) / (1.0 + 0.15 * wear.x);
		float sole = texture(TEXTURE, clamp(shadow_uv, vec2(0.0), vec2(1.0))).a * 0.34 * wear.x * (1.0 - coverage);
		float total = max(final_alpha, sole);
		tint = mix(vec3(0.15, 0.27, 0.36), tint, final_alpha / max(total, 0.001));
		final_alpha = total;
	}
	if (spear_batch) {
		float aa = clamp(fwidth(pole_uv.y) * 0.55, 0.003, 0.11);
		float shaft = max(abs(pole_uv.x - 0.19) - 0.59, abs(pole_uv.y) - 0.034);
		float blade = abs(pole_uv.x - 0.84) * 0.56 + abs(pole_uv.y) - 0.078;
		float mask = 1.0 - smoothstep(-aa, aa, min(shaft, blade));
		vec3 walnut = vec3(0.20, 0.115, 0.065);
		vec3 wood = mix(walnut, vec3(0.70, 0.44, 0.21), 0.68 * (1.0 - smoothstep(-aa, aa, abs(pole_uv.y + 0.008) - 0.012)));
		float collar = 1.0 - smoothstep(-aa, aa, abs(pole_uv.x - 0.68) - 0.026);
		wood = mix(wood, vec3(0.98, 0.73, 0.33), collar);
		float grip = length(pole_uv);
		float grip_mask = 1.0 - smoothstep(0.045 - aa, 0.045 + aa, grip);
		vec3 binding = mix(vec3(0.86, 0.64, 0.34), walnut, smoothstep(0.023 - aa, 0.023 + aa, grip));
		wood = mix(wood, binding, grip_mask);
		mask = max(mask, grip_mask);
		vec3 steel = mix(vec3(0.70, 0.61, 0.46), vec3(1.0, 0.96, 0.80), 1.0 - smoothstep(-aa, aa, pole_uv.y));
		vec3 weapon = mix(wood, mix(walnut, steel, 1.0 - smoothstep(-aa, aa, blade + 0.023)), step(blade, shaft));
		final_alpha += mask * (1.0 - final_alpha);
		tint = mix(tint, weapon, mask / max(final_alpha, 0.001));
	}
	// Procedural 3D top-down normal shading (helmet dome + armor/horse relief catching sun/moonlight!)
	if (battle_3d_lighting_active > 0.5 && coverage > 0.05) {
		vec2 qn = (unit_uv - 0.5) * 2.15;
		float r2 = dot(qn, qn);
		float nz = sqrt(max(0.14, 1.0 - min(0.86, r2)));
		// Subtle micro-relief from ink luminance slope so shield rims, helmets & horse backs pop cleanly.
		float ink_lum = dot(ink.rgb, vec3(0.299, 0.587, 0.114));
		vec2 bump = vec2(dFdx(ink_lum), dFdy(ink_lum)) * 2.2;
		vec3 n_local = normalize(vec3(qn.x * 0.82 - bump.x, qn.y * 0.82 - bump.y, nz));
		vec2 n_world_xy = unit_axis_x * n_local.x + unit_axis_y * n_local.y;
		vec3 n_world = normalize(vec3(n_world_xy, n_local.z));
		vec3 l_dir = normalize(vec3(battle_light_dir.xy, max(0.28, battle_light_dir.z)));
		float ndotl = dot(n_world, l_dir);
		// Warm sunlit highlight on helmet/shield/horse crest + cool slate wrap on shadow side
		float lit_fac = smoothstep(-0.35, 0.85, ndotl);
		vec3 shade_col = mix(vec3(0.72, 0.77, 0.88), vec3(1.13, 1.09, 1.01), lit_fac);
		// Subtle directional armor/helmet specular glint
		vec3 half_v = normalize(l_dir + vec3(0.0, 0.0, 1.0));
		float spec = pow(max(dot(n_world, half_v), 0.0), 12.0) * (1.0 - battle_night_factor * 0.65) * (1.0 - distant * 0.7);
		tint = tint * mix(vec3(1.0), shade_col, coverage * 0.82) + vec3(0.18, 0.16, 0.12) * spec * coverage;
	}
    vec3 rim_light = instance_tint.r > instance_tint.b ? vec3(0.92, 0.44, 0.28) : vec3(0.38, 0.72, 0.96);
    tint = mix(tint, rim_light, battle_night_factor * coverage * (0.18 + 0.24 * rim + 0.32 * distant));
    COLOR = vec4(tint * cloud_light(world_m), final_alpha);
}
