shader_type canvas_item;
render_mode blend_mix, unshaded;

global uniform vec3 battle_light_dir;
global uniform vec3 battle_building_tint;
uniform bool shadow_pass = false;
uniform vec3 stone : source_color = vec3(0.839, 0.773, 0.651);
uniform vec3 parapet_top : source_color = vec3(0.890, 0.827, 0.710);
uniform vec3 ink : source_color = vec3(0.247, 0.180, 0.129);
uniform float outline_width_m : hint_range(0.10, 0.32) = 0.21;
uniform float merlon_pitch_m : hint_range(1.6, 3.4) = 2.55;

varying flat vec4 segment;

void vertex() {
	if (shadow_pass) {
		VERTEX += -battle_light_dir.xy * 16.0;
	}
	segment = COLOR;
}

void fragment() {
	float width = max(segment.a * 6.0, 1.2);
	vec2 normal = normalize(segment.rg * 2.0 - 1.0);
	float x_m = UV.x;
	float y_m = UV.y * width;
	float edge = width - mix(0.58, 0.41, segment.b);
	float tooth = abs(mod(x_m, merlon_pitch_m) - merlon_pitch_m * 0.5) - merlon_pitch_m * 0.28;
	float outer = min(y_m - edge, max(tooth, y_m - width));
	float sdf = max(-y_m, outer);
	float aa = clamp(fwidth(sdf), 0.025, 0.26);
	float alpha = 1.0 - smoothstep(-aa * 0.5, aa, sdf);
	if (alpha < 0.005) {
		discard;
	}
	if (shadow_pass) {
		COLOR = vec4(0.290, 0.231, 0.169, 0.22 * alpha);
	} else {
		float band_edge = edge - 0.55;
		float band = smoothstep(band_edge - aa * 0.5, band_edge + aa * 0.5, y_m);
		float sun = dot(normal, battle_light_dir.xy);
		vec3 col = mix(stone * (1.0 - sun * 0.036), parapet_top * (1.0 + sun * 0.045), band);
		float lip = 1.0 - smoothstep(0.07, 0.075 + aa, abs(y_m - band_edge));
		float outline = 1.0 - smoothstep(max(0.0, outline_width_m - aa), outline_width_m + aa, -sdf);
		COLOR = vec4(mix(col, ink, max(outline, lip * 0.72)) * battle_building_tint, alpha);
	}
}
