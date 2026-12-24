shader_type canvas_item;
render_mode unshaded;

#include "res://assets/shaders/cloud_shadow.gdshaderinc"

uniform vec4 regions[8];
uniform vec2 atlas_size;
uniform int effect;
varying flat int frame_index;
varying vec4 tint;
varying vec2 location_m;
const float BIRD_ART_HEADING[3] = float[3](-0.975, -0.768, -0.750);

void vertex() {
	tint = COLOR;
	location_m = MODEL_MATRIX[3].xy / 16.0;
	frame_index = int(INSTANCE_CUSTOM.r + 0.5);
	if (effect != 0) {
		frame_index = 4;
		float age = sim_time - INSTANCE_CUSTOM.r;
		float u = age / max(INSTANCE_CUSTOM.g, 0.01);
		float t = clamp(u, 0.0, 1.0);
		if (u < 0.0 || u > 1.0) {
			VERTEX = vec2(0.0);
		} else if (effect == 3) {
			frame_index = 7;
			vec2 drift = (cloud_wind_mps * 0.39 - vec2(0.0, 1.8)) * age * 16.0;
			VERTEX = (VERTEX - vec2(-0.36, 0.44)) * mix(0.43, 1.20, t)
				+ drift / vec2(length(MODEL_MATRIX[0].xy), length(MODEL_MATRIX[1].xy));
			tint.a *= smoothstep(0.0, 0.18, t) * (1.0 - smoothstep(0.36, 1.0, t));
		} else {
			float seed = INSTANCE_CUSTOM.a;
			int beat = int(mod(floor(age * mix(8.0, 10.0, seed)), 4.0));
			frame_index = 4 + (beat == 3 ? 1 : beat);
			if (t > 0.48 && mod(age + seed * 2.0, 1.8) < 0.6) {
				frame_index = 6;
			}
			float lift = 1.0 - exp(-4.8 * t);
			mat2 flight_basis = mat2(MODEL_MATRIX[0].xy, MODEL_MATRIX[1].xy);
			mat2 to_local = inverse(flight_basis);
			float scale_px = length(MODEL_MATRIX[0].xy);
			float life = INSTANCE_CUSTOM.g;
			float climb = 4.8 * exp(-4.8 * t) / life;
			vec2 travel = vec2(age * (2.0 + 3.0 * t), (sin(t * 3.2 + seed) - sin(seed)) * 1.1);
			vec2 velocity = vec2(2.0 + 6.0 * t, cos(t * 3.2 + seed) * 3.52 / life);
			// Match the bird's head to the tangent of its visible path, including its climb.
			velocity += to_local * vec2(0.0, -3.8 * climb * scale_px);
			if (dot(velocity, velocity) < 0.0001) {
				velocity = vec2(1.0, 0.0);
			}
			float angle = atan(velocity.y, velocity.x) - BIRD_ART_HEADING[frame_index - 4];
			mat2 turn = mat2(vec2(cos(angle), sin(angle)), vec2(-sin(angle), cos(angle)));
			vec2 pixel_size = regions[frame_index].zw * atlas_size;
			vec2 shape = pixel_size / max(pixel_size.x, pixel_size.y);
			VERTEX = turn * (VERTEX * shape) * mix(0.78, 1.02, lift)
				+ travel * (16.0 / scale_px);
			vec2 screen_offset = effect == 2 ? vec2(3.5, 4.2) : vec2(0.0, -3.8);
			vec2 m = screen_offset * (16.0 * lift);
			VERTEX += to_local * m;
			tint.a *= smoothstep(0.0, 0.06, t) * (1.0 - smoothstep(0.70, 1.0, t));
		}
	}
}

void fragment() {
	vec4 region = regions[frame_index];
	vec2 uv = UV;
	if (effect == 1 || effect == 2) {
		// QuadMesh has +Y up; this atlas was painted with +Y down.
		uv.y = 1.0 - uv.y;
	}
	vec4 sprite = texture(TEXTURE, region.xy + uv * region.zw);
	vec3 ink = effect == 2 ? vec3(0.19, 0.15, 0.11) : sprite.rgb * tint.rgb;
	COLOR = vec4(ink * cloud_light(location_m), sprite.a * tint.a);
}
