extends SceneTree

const Nav = preload("res://src/sim/nav_grid.gd")
const Generator = preload("res://src/sim/terrain_generator.gd")

func _initialize() -> void:
	var nav := Nav.new()
	var rng := RandomNumberGenerator.new()
	rng.seed = 54321
	var paths := 0
	var smooth := 0
	var smooth_us := 0
	var bands := 0
	var expanded := 0
	var micros := 0
	for terrain in [Generator.create_river_test_terrain(3.0, 6.0), Generator.create_slope_test_terrain(0.32)]:
		var blocked := PackedByteArray()
		blocked.resize(terrain.width * terrain.height)
		for i in blocked.size():
			blocked[i] = int(rng.randf() < 0.075)
		nav.rebuild(terrain, blocked)
		var start := Time.get_ticks_usec()
		for i in 48:
			var a := Vector2(rng.randf_range(-76, -10), rng.randf_range(-51, 51))
			var b := Vector2(rng.randf_range(10, 76), rng.randf_range(-51, 51))
			var raw := nav.find_path_raw(a, b, i % 2 == 0, i % 16 == 0)
			paths = hash([paths, raw, nav.last_nodes_expanded])
			expanded += nav.last_nodes_expanded
			var t := Time.get_ticks_usec()
			var points := PackedVector2Array()
			for idx in raw:
				points.append(nav.index_to_world(idx))
			smooth = hash([smooth, nav.smooth_path(points, terrain, i % 2 == 0, i % 16 == 0)])
			smooth_us += Time.get_ticks_usec() - t
			if i % 8 == 0:
				var flow := nav.build_flow_field(b, [a], 500)
				bands = hash([bands, flow.next_cell, flow.dist_field])
		micros += Time.get_ticks_usec() - start
	print("Paths ", paths, " bands ", bands, " expanded ", expanded, " ms ", (micros - smooth_us) / 1000.0, " smoothed ", smooth, " ms ", smooth_us / 1000.0)
	# Reference from the original GD implementation before replacing the search.
	quit(0 if paths == 1179440847 and bands == 1062855197 and smooth == 549075416 and expanded == 178550 else 1)
