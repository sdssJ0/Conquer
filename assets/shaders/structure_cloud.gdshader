shader_type canvas_item;

#include "res://assets/shaders/cloud_shadow.gdshaderinc"

global uniform vec3 battle_building_tint;
varying vec2 world_m;

void vertex() {
	world_m = (MODEL_MATRIX * vec4(VERTEX, 0.0, 1.0)).xy / 16.0;
}

void fragment() {
	COLOR.rgb *= battle_building_tint * cloud_light(world_m);
}
