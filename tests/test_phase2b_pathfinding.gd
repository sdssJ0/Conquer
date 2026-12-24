extends SceneTree

## Headless deterministic acceptance tests for Phase 2B Terrain-Aware Grid A* Pathfinding,
## Chokepoint Slot Retraction, Living-Only Ghost Fix & Waypoint Queueing.
## Run with:
##   godot --headless --path . --script res://tests/test_phase2b_pathfinding.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const TerrainGenerator = preload("res://src/sim/terrain_generator.gd")

const TEST_SEED: int = 42
const MAP_SEED: int = 101

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 2B Pathfinding Acceptance Tests (seed=%d, map_seed=%d) ===" % [TEST_SEED, MAP_SEED])

	_run_test_1_cross_river_ford_routing()
	_run_test_2_cliff_detour_no_corner_cutting()
	_run_test_3_impassable_goal_snap_and_benchmark()
	_run_test_4_living_only_ghost_and_waypoint_queue()

	if _failures.is_empty():
		print("\n=== ALL PHASE 2B PATHFINDING TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 2B PATHFINDING TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _run_test_1_cross_river_ford_routing() -> void:
	print("\n[Test 1] Cross-River Auto Ford Routing & Chokepoint Passage (30 infantry, 900 ticks)")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	# Straight deep river at x=0, single offset ford at y=+16 (half_len=7.0m).
	world.set_terrain(TerrainGenerator.create_river_test_terrain(16.0, 7.0))

	var start_pos := Vector2(-14.0, -4.0)
	var target_pos := Vector2(14.0, -4.0)
	var sq = world.spawn_squad(0, UnitDefs.INFANTRY, 30, start_pos, 0.0, 6, 1.5, 1.5)
	world.issue_squad_move_order(sq.id, target_pos, 0.0)

	var wps: PackedVector2Array = sq.path_waypoints
	_assert_true(wps.size() >= 1, "Test 1: Expected valid river crossing path (>=1 waypoint), got %d" % wps.size())

	for _t in range(900):
		world.step(BattleWorld.FIXED_DT)

	var on_east_near_target: int = 0
	var alive_total: int = 0
	for s in world.soldiers:
		if s.alive:
			alive_total += 1
			if s.pos.x > 6.0 and s.pos.distance_to(target_pos) < 10.0:
				on_east_near_target += 1

	var ratio: float = float(on_east_near_target) / float(maxi(1, alive_total))
	_assert_true(ratio >= 0.90, "Test 1: Only %.1f%% (%d/%d) reached East bank target (need >= 90%%)" % [
		ratio * 100.0, on_east_near_target, alive_total
	])

	print("  Waypoints=%d | ArrivedEast=%d/%d (%.1f%%) | EndAnchor=%s" % [
		wps.size(), on_east_near_target, alive_total, ratio * 100.0,
		str(sq.anchor_pos.snapped(Vector2(0.1, 0.1)))
	])


func _run_test_2_cliff_detour_no_corner_cutting() -> void:
	print("\n[Test 2] Cliff Detour, Zero Diagonal Corner Cutting & 0.5m Smoothed Passability")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	world.set_terrain(TerrainGenerator.generate_river_valley_map(MAP_SEED))
	world.ensure_nav_grid_ready()

	var nav = world.nav_grid
	var terrain = world.terrain

	# Test pairs spanning SW cliff massif, NE cliff massif, and full river-valley diagonal.
	var test_pairs: Array[Array] = [
		[Vector2(-70.0, 36.0), Vector2(-32.0, 36.0)],
		[Vector2(32.0, -36.0), Vector2(70.0, -36.0)],
		[Vector2(-52.0, -30.0), Vector2(52.0, 30.0)],
	]

	var total_corner_cuts: int = 0
	var total_impassable_samples: int = 0
	var total_samples_checked: int = 0

	for pair in test_pairs:
		var start_p: Vector2 = pair[0]
		var goal_p: Vector2 = pair[1]

		var raw: PackedInt32Array = nav.find_path_raw(start_p, goal_p)
		_assert_true(raw.size() >= 2, "Test 2: Raw A* path failed for %s -> %s" % [str(start_p), str(goal_p)])

		# Verify zero diagonal corner cutting across raw grid steps.
		for i in range(raw.size() - 1):
			var a: int = raw[i]
			var b: int = raw[i + 1]
			var ax: int = a % nav.width
			var ay: int = a / nav.width
			var bx: int = b % nav.width
			var by: int = b / nav.width
			var dx: int = bx - ax
			var dy: int = by - ay
			_assert_true(absi(dx) <= 1 and absi(dy) <= 1, "Test 2: Non-adjacent raw grid step (%d,%d)->(%d,%d)" % [ax, ay, bx, by])
			if absi(dx) == 1 and absi(dy) == 1:
				if not nav.is_cell_passable(ax + dx, ay) or not nav.is_cell_passable(ax, ay + dy):
					total_corner_cuts += 1

		# Verify smoothed path sampled every 0.5m is 100% passable.
		var smoothed: PackedVector2Array = nav.find_path(start_p, goal_p)
		_assert_true(not smoothed.is_empty(), "Test 2: Smoothed path empty for %s -> %s" % [str(start_p), str(goal_p)])

		var prev: Vector2 = start_p if terrain.is_passable(start_p) else nav.index_to_world(raw[0])
		for wp in smoothed:
			var dist: float = prev.distance_to(wp)
			var steps: int = maxi(2, int(ceil(dist / 0.5)))
			for s in range(steps + 1):
				var sample_p: Vector2 = prev.lerp(wp, float(s) / float(steps))
				total_samples_checked += 1
				if not terrain.is_passable(sample_p):
					total_impassable_samples += 1
			prev = wp

	_assert_true(total_corner_cuts == 0, "Test 2: Detected %d diagonal corner-cutting steps!" % total_corner_cuts)
	_assert_true(total_impassable_samples == 0, "Test 2: Detected %d impassable 0.5m samples along smoothed paths!" % total_impassable_samples)

	print("  Checked %d routes | CornerCuts=%d | Dense 0.5m Samples=%d (Impassable=%d)" % [
		test_pairs.size(), total_corner_cuts, total_samples_checked, total_impassable_samples
	])


func _run_test_3_impassable_goal_snap_and_benchmark() -> void:
	print("\n[Test 3] Impassable Goal Snap & 50-Query A* Benchmark on River Valley")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	world.set_terrain(TerrainGenerator.generate_river_valley_map(MAP_SEED))
	world.ensure_nav_grid_ready()

	var terrain = world.terrain
	var nav = world.nav_grid

	# Find a guaranteed deep-water cell near the river center.
	var deep_goal := Vector2.ZERO
	var found_deep: bool = false
	for gy in range(terrain.height):
		for gx in range(terrain.width):
			var p: Vector2 = terrain.grid_to_world(gx, gy)
			if absf(p.y) < 10.0 and terrain.is_deep_water(p):
				deep_goal = p
				found_deep = true
				break
		if found_deep:
			break
	_assert_true(found_deep, "Test 3: Could not locate deep-water test target")

	var sq = world.spawn_squad(0, UnitDefs.INFANTRY, 15, Vector2(-28.0, 0.0), 0.0, 5, 1.5, 1.5)
	world.issue_squad_move_order(sq.id, deep_goal, 0.0)
	_assert_true(not sq.path_waypoints.is_empty(), "Test 3: Impassable deep-water goal produced empty path")
	var snapped_end: Vector2 = sq.path_waypoints[sq.path_waypoints.size() - 1]
	_assert_true(terrain.is_passable(snapped_end), "Test 3: Snapped end point %s is not passable!" % str(snapped_end))

	# Collect all passable cells to sample 50 deterministic cross-map A* queries.
	var passable_pts: Array[Vector2] = []
	for gy in range(2, terrain.height - 2):
		for gx in range(2, terrain.width - 2):
			if nav.is_cell_passable(gx, gy):
				passable_pts.append(nav.grid_to_world(gx, gy))

	var rng := RandomNumberGenerator.new()
	rng.seed = TEST_SEED
	var query_count: int = 50
	var failed_queries: int = 0

	var t0_us: int = Time.get_ticks_usec()
	for _q in range(query_count):
		var a: Vector2 = passable_pts[rng.randi_range(0, passable_pts.size() - 1)]
		var b: Vector2 = passable_pts[rng.randi_range(0, passable_pts.size() - 1)]
		var path: PackedVector2Array = nav.find_path(a, b)
		if path.is_empty() or not terrain.is_passable(path[path.size() - 1]):
			failed_queries += 1
	var total_ms: float = float(Time.get_ticks_usec() - t0_us) / 1000.0
	var avg_ms: float = total_ms / float(query_count)

	_assert_true(failed_queries == 0, "Test 3: %d of 50 random A* queries failed" % failed_queries)
	print("  DeepGoal=%s -> SnappedPassable=%s | 50 Queries: total=%.2f ms, avg=%.3f ms/query" % [
		str(deep_goal), str(snapped_end.snapped(Vector2(0.1, 0.1))), total_ms, avg_ms
	])


func _run_test_4_living_only_ghost_and_waypoint_queue() -> void:
	print("\n[Test 4] Living-Only Ghost Slot Fix & Shift+RMB Waypoint Queueing")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	world.set_terrain(TerrainGenerator.generate_river_valley_map(MAP_SEED))

	var sq = world.spawn_squad(0, UnitDefs.INFANTRY, 20, Vector2(-28.0, -16.0), 0.0, 5, 1.5, 1.5)
	# Simulate 8 fallen soldiers inside the squad.
	for i in range(8):
		var s = world.soldiers[sq.soldier_ids[i]]
		s.alive = false
		s.hp = 0.0
		s.state = BattleWorld.SoldierState.DEAD
		world.alive_count -= 1
		world.dead_count += 1
		world.blue_alive -= 1

	# Issue move order -> living formation should compact to strictly 12 survivors (no dead ghosts).
	world.issue_squad_move_order(sq.id, Vector2(-20.0, 10.0), 0.0, false, false)
	_assert_true(sq.soldier_ids.size() == 12, "Test 4: Expected soldier_ids compacted to 12, got %d" % sq.soldier_ids.size())
	_assert_true(sq.formation_slots.size() == 12, "Test 4: Expected formation_slots compacted to 12, got %d" % sq.formation_slots.size())

	# Append a second queued destination via Shift+RMB append=true.
	var len_before: int = sq.path_waypoints.size()
	world.issue_squad_move_order(sq.id, Vector2(22.0, 16.0), 0.5, false, true)
	var len_after: int = sq.path_waypoints.size()
	_assert_true(len_after > len_before, "Test 4: Appended waypoint queue did not extend path (%d -> %d)" % [len_before, len_after])
	_assert_true(sq.target_pos.distance_to(Vector2(22.0, 16.0)) < 3.0, "Test 4: Appended final target mismatch")

	print("  After 8 casualties + order: slots=%d (matches 12 alive) | Queued waypoints: %d -> %d" % [
		sq.formation_slots.size(), len_before, len_after
	])
