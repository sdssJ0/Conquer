extends SceneTree

## Headless deterministic acceptance tests for Phase 2A Terrain System.
## Run with:
##   godot --headless --path . --script res://tests/test_phase2_terrain.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const TerrainGenerator = preload("res://src/sim/terrain_generator.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")

const TEST_SEED: int = 42
const MAP_SEED: int = 101

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 2A Terrain Acceptance Tests (seed=%d, map_seed=%d) ===" % [TEST_SEED, MAP_SEED])

	_run_test_1_generation_and_queries()
	_run_test_2_slope_speed_and_water_blocking()
	_run_test_3_terrain_combat_advantages()
	_run_test_4_marching_squares_and_layer0_caching()

	if _failures.is_empty():
		print("\n=== ALL PHASE 2A TERRAIN TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 2A TERRAIN TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _run_test_1_generation_and_queries() -> void:
	print("\n[Test 1] Deterministic Generation, 4 Terrain Kinds & Slope Gradient Query")
	var t1: TerrainField = TerrainGenerator.generate_river_valley_map(MAP_SEED)
	var t2: TerrainField = TerrainGenerator.generate_river_valley_map(MAP_SEED)

	var h_match: bool = (t1.height_grid.size() == t2.height_grid.size())
	var w_match: bool = (t1.water_depth_grid.size() == t2.water_depth_grid.size())
	if h_match:
		for i in range(t1.height_grid.size()):
			if t1.height_grid[i] != t2.height_grid[i]:
				h_match = false
				break
	if w_match:
		for i in range(t1.water_depth_grid.size()):
			if t1.water_depth_grid[i] != t2.water_depth_grid[i]:
				w_match = false
				break

	_assert_true(h_match and w_match, "Test 1: Same-seed river_valley_map generation was not bit-exact deterministic")

	# Verify all 4 terrain kinds exist across the generated map.
	var kind_counts := {"land": 0, "ford": 0, "deep_water": 0, "cliff": 0}
	for gy in range(t1.height - 1):
		for gx in range(t1.width - 1):
			var p: Vector2 = t1.origin + Vector2((float(gx) + 0.5) * t1.cell_size, (float(gy) + 0.5) * t1.cell_size)
			var k: String = t1.sample_info(p)["terrain_kind"]
			kind_counts[k] = int(kind_counts.get(k, 0)) + 1

	_assert_true(kind_counts["land"] > 0, "Test 1: Generated map missing land")
	_assert_true(kind_counts["ford"] > 0, "Test 1: Generated map missing ford")
	_assert_true(kind_counts["deep_water"] > 0, "Test 1: Generated map missing deep_water")
	_assert_true(kind_counts["cliff"] > 0, "Test 1: Generated map missing cliff")

	# Verify all initial soldiers in river_valley_demo spawn on passable terrain.
	var demo_world = BattleWorld.new(TEST_SEED)
	demo_world.setup_river_valley_demo(MAP_SEED, TEST_SEED)
	var bad_spawns: int = 0
	for s in demo_world.soldiers:
		if not demo_world.terrain.is_passable(s.pos):
			bad_spawns += 1
	_assert_true(bad_spawns == 0, "Test 1: %d demo soldiers spawned on impassable terrain" % bad_spawns)

	# Verify uniform slope test terrain gradient query.
	var slope_t: TerrainField = TerrainGenerator.create_slope_test_terrain(0.5)
	var max_grad_err: float = 0.0
	for pt in [Vector2(-40.0, -20.0), Vector2(0.0, 0.0), Vector2(35.0, 25.0)]:
		var g: Vector2 = slope_t.get_gradient(pt)
		max_grad_err = maxf(max_grad_err, g.distance_to(Vector2(0.5, 0.0)))
	_assert_true(max_grad_err < 0.01, "Test 1: Slope gradient error %.5f >= 0.01" % max_grad_err)

	print("  Deterministic=%s | Cells: land=%d, ford=%d, deep=%d, cliff=%d | Fords=%d | MaxGradErr=%.5f" % [
		str(h_match and w_match), kind_counts["land"], kind_counts["ford"], kind_counts["deep_water"],
		kind_counts["cliff"], t1.fords.size(), max_grad_err
	])


func _run_test_2_slope_speed_and_water_blocking() -> void:
	print("\n[Test 2] Uphill/Flat/Downhill Speeds, Deep-Water Hard Blocking & Ford Slowdown")

	# Part A: Uphill vs Flat vs Downhill displacement over 150 ticks (5 s) on slope_x = 0.5
	var uphill_dist: float = _measure_march_distance(TerrainGenerator.create_slope_test_terrain(0.5), Vector2(-20.0, 0.0), Vector2(40.0, 0.0), 150)
	var flat_dist: float = _measure_march_distance(TerrainField.new(), Vector2(-20.0, 0.0), Vector2(40.0, 0.0), 150)
	var downhill_dist: float = _measure_march_distance(TerrainGenerator.create_slope_test_terrain(0.5), Vector2(20.0, 0.0), Vector2(-40.0, 0.0), 150)

	_assert_true(uphill_dist < flat_dist - 1.5, "Test 2A: Uphill (%.2f) not clearly slower than Flat (%.2f)" % [uphill_dist, flat_dist])
	_assert_true(flat_dist < downhill_dist - 0.5, "Test 2A: Downhill (%.2f) not clearly faster than Flat (%.2f)" % [downhill_dist, flat_dist])

	# Part B: Deep-water wading — 30 infantry march directly across deep river (ford far away at y=+35).
	# Rivers are fordable everywhere; deep water is passable but much slower than shallow fords.
	var deep_world = BattleWorld.new(TEST_SEED)
	deep_world.ai_enabled = false
	deep_world.set_terrain(TerrainGenerator.create_river_test_terrain(35.0, 6.0))
	var sq_deep = deep_world.spawn_squad(0, UnitDefs.INFANTRY, 30, Vector2(-9.0, 0.0), 0.0, 6, 1.4, 1.4)
	deep_world.order_squad(sq_deep.id, Vector2(18.0, 0.0), 0.0)

	var saw_deep_wading: bool = false
	for _t in range(150):
		deep_world.step(BattleWorld.FIXED_DT)
		for s in deep_world.soldiers:
			if s.alive and deep_world.terrain.is_deep_water(s.pos):
				saw_deep_wading = true
	var deep_150_dist: float = deep_world.get_squad_centroid(sq_deep.id).x - (-9.0)
	_assert_true(saw_deep_wading, "Test 2B: Soldiers could not enter deep river water (expected passable everywhere)")

	# Part C: Ford wading — 30 infantry cross shallow ford at y=0, faster than deep water & slower than flat land.
	var ford_world = BattleWorld.new(TEST_SEED)
	ford_world.ai_enabled = false
	ford_world.set_terrain(TerrainGenerator.create_river_test_terrain(0.0, 10.0))
	var sq_ford = ford_world.spawn_squad(0, UnitDefs.INFANTRY, 30, Vector2(-9.0, 0.0), 0.0, 6, 1.4, 1.4)
	ford_world.order_squad(sq_ford.id, Vector2(18.0, 0.0), 0.0)

	var saw_wading: bool = false
	for _t in range(150):
		ford_world.step(BattleWorld.FIXED_DT)
		for s in ford_world.soldiers:
			if s.alive and ford_world.terrain.is_shallow_water(s.pos):
				saw_wading = true
	var ford_150_dist: float = ford_world.get_squad_centroid(sq_ford.id).x - (-9.0)

	# Continue 120 more ticks to verify full crossing onto the far bank.
	for _t in range(120):
		ford_world.step(BattleWorld.FIXED_DT)
	var ford_final_x: float = ford_world.get_squad_centroid(sq_ford.id).x

	_assert_true(saw_wading, "Test 2C: Soldiers never entered shallow ford water")
	_assert_true(deep_150_dist < ford_150_dist - 1.0, "Test 2B/C: Deep water (%.2fm) not clearly slower than shallow ford (%.2fm)" % [deep_150_dist, ford_150_dist])
	_assert_true(ford_150_dist < flat_dist * 0.90, "Test 2C: Ford march (%.2fm) not clearly slower than flat (%.2fm)" % [ford_150_dist, flat_dist])
	_assert_true(ford_final_x > 4.0, "Test 2C: Squad did not finish crossing ford to East bank (end_x=%.2f)" % ford_final_x)

	print("  150-tick dist: Uphill=%.2fm < Flat=%.2fm < Downhill=%.2fm | DeepWater=%.2fm < Ford=%.2fm, EndX=%.2fm" % [
		uphill_dist, flat_dist, downhill_dist, deep_150_dist, ford_150_dist, ford_final_x
	])


func _measure_march_distance(terrain: TerrainField, start_pos: Vector2, target_pos: Vector2, ticks: int) -> float:
	var w = BattleWorld.new(TEST_SEED)
	w.ai_enabled = false
	w.set_terrain(terrain)
	var facing: float = (target_pos - start_pos).angle()
	var sq = w.spawn_squad(0, UnitDefs.INFANTRY, 15, start_pos, facing, 5, 1.5, 1.5)
	w.order_squad(sq.id, target_pos, facing)
	for _t in range(ticks):
		w.step(BattleWorld.FIXED_DT)
	return w.get_squad_centroid(sq.id).distance_to(start_pos)


func _run_test_3_terrain_combat_advantages() -> void:
	print("\n[Test 3] High-Ground Melee, Ford Ambush ('半渡而击') & High-Ground Archer Range")

	# Part A: High-ground melee advantage on steep passable slope (slope_x = 0.78 -> Blue higher on +X).
	var hg_world = BattleWorld.new(TEST_SEED)
	hg_world.ai_enabled = false
	hg_world.set_terrain(TerrainGenerator.create_slope_test_terrain(0.78))
	var hg_blue = hg_world.spawn_squad(0, UnitDefs.INFANTRY, 20, Vector2(3.2, 0.0), PI, 10, 1.4, 1.4)
	var hg_red = hg_world.spawn_squad(1, UnitDefs.INFANTRY, 20, Vector2(-3.2, 0.0), 0.0, 10, 1.4, 1.4)
	hg_world.order_squad(hg_blue.id, Vector2(1.2, 0.0), PI)
	hg_world.order_squad(hg_red.id, Vector2(-1.2, 0.0), 0.0)
	for _t in range(300):
		hg_world.step(BattleWorld.FIXED_DT)
	var hg_blue_hp: float = hg_world.get_faction_total_hp(0)
	var hg_red_hp: float = hg_world.get_faction_total_hp(1)
	_assert_true(hg_blue_hp > hg_red_hp * 1.15, "Test 3A: High-ground Blue HP (%.1f) not significantly > Low-ground Red HP (%.1f)" % [hg_blue_hp, hg_red_hp])

	# Part B: Ford combat ("半渡而击") — Blue defends dry West bank (x < -5.8) while Red wades out of shallow ford.
	var ford_c = BattleWorld.new(TEST_SEED)
	ford_c.ai_enabled = false
	ford_c.set_terrain(TerrainGenerator.create_river_test_terrain(0.0, 20.0))
	var f_blue = ford_c.spawn_squad(0, UnitDefs.INFANTRY, 20, Vector2(-7.2, 0.0), 0.0, 10, 1.4, 1.4)
	var f_red = ford_c.spawn_squad(1, UnitDefs.INFANTRY, 20, Vector2(-4.2, 0.0), PI, 10, 1.4, 1.4)
	ford_c.order_squad(f_blue.id, Vector2(-7.2, 0.0), 0.0)
	ford_c.order_squad(f_red.id, Vector2(-6.0, 0.0), PI)
	for _t in range(300):
		ford_c.step(BattleWorld.FIXED_DT)
	var f_blue_hp: float = ford_c.get_faction_total_hp(0)
	var f_red_hp: float = ford_c.get_faction_total_hp(1)
	_assert_true(f_blue_hp > f_red_hp * 1.35, "Test 3B: Dry-bank Blue HP (%.1f) not significantly > Wading Red HP (%.1f)" % [f_blue_hp, f_red_hp])

	# Part C: High-ground archers hit targets beyond flat 36m max range (at 39.5m).
	# Slope -0.25 -> at x=-40 H=30m, at x=-0.5 H=20.1m (dh = +9.9m -> eff_max = 46m).
	var arc_high = BattleWorld.new(TEST_SEED)
	arc_high.ai_enabled = false
	arc_high.set_terrain(TerrainGenerator.create_slope_test_terrain(-0.25))
	arc_high.spawn_squad(0, UnitDefs.ARCHER, 30, Vector2(-40.0, 0.0), 0.0, 10, 1.2, 1.2)
	arc_high.spawn_squad(1, UnitDefs.INFANTRY, 30, Vector2(-0.5, 0.0), PI, 10, 1.1, 1.1)

	var arc_flat = BattleWorld.new(TEST_SEED)
	arc_flat.ai_enabled = false
	arc_flat.spawn_squad(0, UnitDefs.ARCHER, 30, Vector2(-40.0, 0.0), 0.0, 10, 1.2, 1.2)
	arc_flat.spawn_squad(1, UnitDefs.INFANTRY, 30, Vector2(-0.5, 0.0), PI, 10, 1.1, 1.1)

	var high_saw_arrows: bool = false
	var flat_saw_arrows: bool = false
	for _t in range(240):
		arc_high.step(BattleWorld.FIXED_DT)
		arc_flat.step(BattleWorld.FIXED_DT)
		var kernel = arc_high.cs_bridge.kernel
		var ready: PackedInt32Array = kernel.OutRangedReadyIds
		var heights: PackedFloat32Array = kernel.OutRangedHeights
		_assert_true(heights.size() == ready.size(), "Only ready pairs should publish heights")
		for i in range(0, heights.size(), 2):
			_assert_true(heights[i] > heights[i + 1], "Ready pair must retain height order")
		_assert_true(arc_flat.cs_bridge.kernel.OutRangedHeights.is_empty(), "Flat field should omit heights")
		if not arc_high.projectiles.is_empty():
			high_saw_arrows = true
		if not arc_flat.projectiles.is_empty():
			flat_saw_arrows = true

	_assert_true(high_saw_arrows and arc_high.red_damage_taken > 0.0, "Test 3C: High-ground archers failed to hit target at 39.5m (dmg=%.1f)" % arc_high.red_damage_taken)
	_assert_true(not flat_saw_arrows and arc_flat.red_damage_taken == 0.0, "Test 3C: Flat-ground archers should not reach 39.5m (dmg=%.1f)" % arc_flat.red_damage_taken)

	print("  High-Ground Melee: Blue(High)=%.1f vs Red(Low)=%.1f" % [hg_blue_hp, hg_red_hp])
	print("  Ford Ambush:       Blue(Bank)=%.1f vs Red(Ford)=%.1f" % [f_blue_hp, f_red_hp])
	print("  Archer @ 39.5m:    HighGroundDmg=%.1f (arrows=%s) vs FlatDmg=%.1f (arrows=%s)" % [
		arc_high.red_damage_taken, str(high_saw_arrows), arc_flat.red_damage_taken, str(flat_saw_arrows)
	])


func _run_test_4_marching_squares_and_layer0_caching() -> void:
	print("\n[Test 4] Marching Squares Contours & Layer 0 Zero Redundant Redraws")
	var world = BattleWorld.new(TEST_SEED)
	world.setup_river_valley_demo(MAP_SEED, TEST_SEED)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(world)

	for _f in range(60):
		view.sync(world, null, null)

	var minor_cnt: int = view.terrain_layer.minor_contour_count
	var major_cnt: int = view.terrain_layer.major_contour_count
	var cliff_cnt: int = view.terrain_layer.cliff_hachure_count
	var redraws_60: int = view.terrain_layer.redraw_count
	var build_ms: float = view.terrain_layer.last_build_ms

	_assert_true(minor_cnt > 0, "Test 4: Expected minor contour segments > 0, got %d" % minor_cnt)
	_assert_true(major_cnt > 0, "Test 4: Expected major contour segments > 0, got %d" % major_cnt)
	_assert_true(cliff_cnt == 0, "Test 4: Cliff crosses/hachures should be removed (smooth terracotta shading used instead), got %d" % cliff_cnt)
	_assert_true(redraws_60 == 1, "Test 4: Expected terrain_layer.redraw_count == 1 after 60 frames, got %d" % redraws_60)

	world.mark_terrain_dirty()
	for _f in range(10):
		view.sync(world, null, null)

	var redraws_after: int = view.terrain_layer.redraw_count
	_assert_true(redraws_after == 2, "Test 4: Expected terrain_layer.redraw_count == 2 after 1 dirty mark, got %d" % redraws_after)

	print("  Contours: minor=%d, major=%d, cliff_hachures=%d | One-shot build: %.2f ms | Redraws: 60f=%d -> dirty+10f=%d" % [
		minor_cnt, major_cnt, cliff_cnt, build_ms, redraws_60, redraws_after
	])

	root.remove_child(view)
	view.free()
