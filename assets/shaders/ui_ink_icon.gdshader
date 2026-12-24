shader_type canvas_item;
render_mode unshaded;

uniform vec4 ink_color : source_color = vec4(0.957, 0.925, 0.847, 1.0);
uniform float jitter_amp : hint_range(0.0, 2.0) = 0.0;
varying vec4 tint;

void vertex() {
	tint = COLOR;
	if (jitter_amp > 0.01) {
		float t = mod(floor(TIME * 8.0), 512.0);
		vec2 jitter = fract(sin(t * vec2(12.9898, 78.2330)) * 43758.5453) - 0.5;
		VERTEX += jitter * jitter_amp;
	}
}

void fragment() {
	COLOR = vec4(ink_color.rgb, texture(TEXTURE, UV).a * ink_color.a) * tint;
}
