extends SceneTree

const WorldGen = preload("res://src/sim/world_gen.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const MacroWorldPlanner = preload("res://src/sim/macro_world_planner.gd")
const NavGrid = preload("res://src/sim/nav_grid.gd")

var failed := false

func check(ok: bool, msg: String) -> void:
	if not ok:
		push_error("FAIL: " + msg)
		failed = true

func _initialize() -> void:
	call_deferred("_run")

func _run() -> void:
	# 1) Verify shader resource loads cleanly.
	var sh := load("res://assets/shaders/terrain_cartographic.gdshader")
	check(sh != null and sh is Shader, "terrain_cartographic.gdshader failed to load")

	var gen := WorldGen.new(303)
	var planner := MacroWorldPlanner.new(gen)
	var field := TerrainField.new()
	field.setup_infinite_stream(gen, planner)

	# 2) Verify strategic landform coverage across a 5x5 cell grid around origin.
	var site_count := 0
	var kinds := {}
	var nearest_dist := INF
	for cy in range(-2, 3):
		for cx in range(-2, 3):
			var site = gen.landforms.get_site(gen, Vector2i(cx, cy))
			if site != null:
				site_count += 1
				kinds[site.kind] = int(kinds.get(site.kind, 0)) + 1
				nearest_dist = minf(nearest_dist, site.center.length())
	print("Strategic landforms in 5x5 grid: count=%d/25 kinds=%s nearest=%.1fm" % [site_count, str(kinds), nearest_dist])
	check(site_count >= 8, "Expected >=8 strategic landforms in 5x5 grid, got %d" % site_count)
	check(kinds.size() >= 4, "Expected >=4 distinct landform kinds, got %d" % kinds.size())

	# 3) Verify natural mountains have BOTH real cliffs (scarp) AND walkable ascents (dip-slope/saddle).
	var cliff_samples := 0
	var high_walkable_samples := 0
	var best_peak := Vector2.ZERO
	var best_h := 0.0
	for gy in range(-220, 221, 4):
		for gx in range(-220, 221, 4):
			var p := Vector2(gx, gy)
			if p.length() < 90.0:
				continue
			var h: float = field.get_height(p)
			if field.is_cliff(p):
				cliff_samples += 1
			elif h > 12.0:
				high_walkable_samples += 1
				if h > best_h:
					best_h = h
					best_peak = p
	print("Natural mountain scan ([-220..220]): cliffs=%d high_walkable(>12m)=%d peak=%.1fm at %s" % [
		cliff_samples, high_walkable_samples, best_h, str(best_peak)
	])
	check(cliff_samples > 10, "Expected real impassable cliff faces on scarp slopes, got %d" % cliff_samples)
	check(high_walkable_samples > 20, "Expected walkable highland slopes (>12m), got %d" % high_walkable_samples)

	# Verify NavGrid can actually path from low ground (0, 0) up to the highest walkable mountain peak!
	if best_h > 12.0:
		var origin := ((best_peak * 0.5) / 2.0).floor() * 2.0 - Vector2(128, 128)
		var nav := NavGrid.new()
		nav.rebuild(field, PackedByteArray(), null, origin, 129, 129)
		var start := Vector2(0.0, 0.0)
		if not nav.is_point_inside_window(start, 4.0):
			start = origin + Vector2(16, 16)
		var path := nav.find_path(start, best_peak, false, true)
		print("Ascent path from %s to peak %s (h=%.1fm): reachable=%s nodes=%d" % [
			str(start), str(best_peak), best_h, str(not path.is_empty()), path.size()
		])
		check(not path.is_empty(), "Highest walkable peak should be reachable from low ground!")

	if not failed:
		print("PASS: test_cliff_walkability")
	quit(int(failed))
