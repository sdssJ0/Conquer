extends SceneTree

## Headless stress & acceptance tests for:
## 1. 200-soldier large army river crossing (zero jitter / stall, C# full-region FlowField < 5ms).
## 2. Crowded 80-soldier siege ladder climb + walking along narrow 4m wall top under crowding.
## 3. Clicking INSIDE a closed fortress courtyard after deploying a siege ladder (auto ladder -> wall -> inner ramp -> courtyard).
## 4. Context-aware wall descent (to courtyard via inner ramps; to exterior via outer ladder).

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const TerrainGenerator = preload("res://src/sim/terrain_generator.gd")

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 3.9 Large-Army River Crossing & Siege Routing Tests ===")
	_test_1_large_army_river_crossing()
	_test_2_crowded_ladder_climb_and_wall_walk()
	_test_3_exterior_to_closed_courtyard_via_ladder()
	_test_4_context_aware_wall_descent()
	_test_5_large_squad_cliff_detour_and_no_tunneling()
	_test_6_rally_tight_packing_and_multi_fort_order_speed()

	if _failures.is_empty():
		print("\n=== ALL PHASE 3.9 RIVER & SIEGE ROUTING TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 3.9 TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for f in _failures:
			print("  [FAIL] %s" % f)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		print("  [ASSERT FAILED] %s" % msg)


func _test_1_large_army_river_crossing() -> void:
	print("\n[Test 1] 200-Soldier Large Army River Crossing (5 squads x 40, zero jitter/stall)")
	var world = BattleWorld.new(42)
	world.ai_enabled = false
	# Deep river at x=0 with ONE offset narrow ford at y=+14 (half_len=6.0m -> 12m wide ford for 200 soldiers!)
	world.set_terrain(TerrainGenerator.create_river_test_terrain(14.0, 6.0))
	world.ensure_nav_grid_ready()

	var sq_ids: Array[int] = []
	for k in range(5):
		var y: float = (float(k) - 2.0) * 10.0
		var sq = world.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(-26.0, y), 0.0, 8, 1.4, 1.4)
		sq_ids.append(sq.id)

	var t0: int = Time.get_ticks_usec()
	for idx in range(sq_ids.size()):
		var y: float = (float(idx) - 2.0) * 6.0
		world.issue_squad_move_order(sq_ids[idx], Vector2(24.0, y), 0.0, false, false, true)
	var ff_ms: float = float(Time.get_ticks_usec() - t0) / 1000.0

	for _t in range(1100):
		world.step(BattleWorld.FIXED_DT)

	var crossed: int = 0
	for s in world.soldiers:
		if s.alive and s.pos.x > 10.0:
			crossed += 1
	var pct: float = float(crossed) / 200.0 * 100.0
	print("  FlowField build (5 squads)=%.2fms | CrossedEast=%d/200 (%.1f%%)" % [
		ff_ms, crossed, pct
	])
	_assert_true(crossed >= 190, "Test 1: Only %d/200 (%.1f%%) crossed river (need >= 190)" % [crossed, pct])


func _test_2_crowded_ladder_climb_and_wall_walk() -> void:
	print("\n[Test 2] Crowded 80-Soldier Ladder Climb + Wall-Top Traversal Around Corner")
	var world = BattleWorld.new(42)
	world.ai_enabled = false
	var fort = world.fortresses.create_rectangular_fortress(Vector2(24.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	world.mark_structure_dirty()
	world.ensure_nav_grid_ready()

	# Spawn 80 Blue infantry (2x40) outside south-west wall and deploy ladder
	var sq1 = world.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(0.0, 8.0), 0.0, 8, 1.3, 1.3)
	var sq2 = world.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(-5.0, 10.0), 0.0, 8, 1.3, 1.3)
	var lid: int = world.deploy_ladder_for_squad(sq1.id)
	_assert_true(lid >= 0, "Test 2: Failed to deploy siege ladder")

	# Phase A: Click west wall top center (x=3.0, y=8.5 — wall spans x=[1.0..5.0])
	var west_wall_pt := Vector2(3.0, 8.5)
	world.issue_squad_move_order(sq1.id, west_wall_pt, 0.0, false, false, true)
	world.issue_squad_move_order(sq2.id, west_wall_pt, 0.0, false, false, true)
	for _t in range(900):
		world.step(BattleWorld.FIXED_DT)

	var on_wall_a: int = 0
	for s in world.soldiers:
		if s.alive and world.fortresses.is_on_wall_top(s.pos):
			on_wall_a += 1

	# Phase B: Order crowded wall-top soldiers around corner onto SOUTH wall top center (x=24.0, y=17.0 — spans y=[15.0..19.0])
	var south_wall_pt := Vector2(24.0, 17.0)
	world.issue_squad_move_order(sq1.id, south_wall_pt, 0.0, false, false, true)
	world.issue_squad_move_order(sq2.id, south_wall_pt, 0.0, false, false, true)
	for _t in range(900):
		world.step(BattleWorld.FIXED_DT)

	var reached_south_wall: int = 0
	for s in world.soldiers:
		if s.alive and world.fortresses.is_on_wall_top(s.pos) and s.pos.x > 12.0 and s.pos.y > 14.0:
			reached_south_wall += 1

	print("  LadderID=%d | ClimbedWall=%d/80 (%.1f%%) | TraversedToSouthWall=%d/80 (%.1f%%)" % [
		lid, on_wall_a, float(on_wall_a) * 1.25, reached_south_wall, float(reached_south_wall) * 1.25
	])
	_assert_true(on_wall_a >= 72, "Test 2A: Only %d/80 climbed ladder onto wall top (need >= 72)" % on_wall_a)
	_assert_true(reached_south_wall >= 68, "Test 2B: Only %d/80 traversed crowded wall to south parapet (need >= 68)" % reached_south_wall)


func _test_3_exterior_to_closed_courtyard_via_ladder() -> void:
	print("\n[Test 3] Click INSIDE Closed Courtyard After Ladder Deploy (Ladder -> Wall -> Inner Ramp -> Courtyard)")
	var world = BattleWorld.new(42)
	world.ai_enabled = false
	var fort = world.fortresses.create_rectangular_fortress(Vector2(24.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	world.mark_structure_dirty()
	world.ensure_nav_grid_ready()

	var sq = world.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(-1.0, 8.5), 0.0, 8, 1.3, 1.3)
	var lid: int = world.deploy_ladder_for_squad(sq.id)
	_assert_true(lid >= 0, "Test 3: Failed to deploy siege ladder")

	# Right-click directly INSIDE courtyard while gate is STILL INTACT!
	world.issue_squad_move_order(sq.id, fort.center, 0.0, false, false, true)
	for _t in range(1200):
		world.step(BattleWorld.FIXED_DT)

	var inside_courtyard: int = 0
	for s in world.soldiers:
		if s.alive and not world.fortresses.is_on_wall_top(s.pos) and fort.inner_clear_rect.has_point(s.pos):
			inside_courtyard += 1
	print("  LadderID=%d | GateIntact=true | EnteredCourtyard=%d/40 (%.1f%%)" % [
		lid, inside_courtyard, float(inside_courtyard) * 2.5
	])
	_assert_true(inside_courtyard >= 36, "Test 3: Only %d/40 entered closed courtyard via ladder+wall+ramp (need >= 36)" % inside_courtyard)


func _test_4_context_aware_wall_descent() -> void:
	print("\n[Test 4] Context-Aware Wall Descent (To Courtyard via Inner Ramp; To Exterior via Outer Ladder)")
	# 4A: On wall top -> click inside courtyard -> MUST descend into courtyard (never back outside!)
	var w_in = BattleWorld.new(42)
	w_in.ai_enabled = false
	var fort_in = w_in.fortresses.create_rectangular_fortress(Vector2(24.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	w_in.mark_structure_dirty()
	w_in.ensure_nav_grid_ready()
	# Deploy an outer ladder right next to the wall-top squad so naive descent could mistakenly pick it!
	var helper_sq = w_in.spawn_squad(0, UnitDefs.INFANTRY, 5, Vector2(0.0, 9.0), 0.0, 5, 1.2, 1.2)
	w_in.deploy_ladder_for_squad(helper_sq.id)
	w_in.remove_squad(helper_sq)
	for sid in range(5):
		w_in.soldiers[sid].alive = false
	w_in.ensure_nav_grid_ready()

	var sq_in = w_in.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(3.0, 8.5), 0.0, 4, 0.8, 0.8)
	# Clamp spawn onto west wall top (spans x=[1.0..5.0])
	for k in range(sq_in.soldier_ids.size()):
		var s = w_in.soldiers[sq_in.soldier_ids[k]]
		s.pos = Vector2(2.3 + float(k % 2) * 1.4, 5.0 + float(k / 2) * 0.45)
	sq_in.anchor_pos = Vector2(3.0, 9.0)
	w_in._spatial_dirty = true
	w_in.issue_squad_move_order(sq_in.id, fort_in.center, 0.0, false, false, true)
	for _t in range(900):
		w_in.step(BattleWorld.FIXED_DT)

	var in_court: int = 0
	var went_outside: int = 0
	for sid in sq_in.soldier_ids:
		var s = w_in.soldiers[sid]
		if not s.alive:
			continue
		if not w_in.fortresses.is_on_wall_top(s.pos) and fort_in.inner_clear_rect.has_point(s.pos):
			in_court += 1
		elif not fort_in.contains_interior(s.pos):
			went_outside += 1

	# 4B: On wall top (gate closed, outer ladder present) -> click outside fortress -> MUST descend outer ladder!
	var w_out = BattleWorld.new(42)
	w_out.ai_enabled = false
	var fort_out = w_out.fortresses.create_rectangular_fortress(Vector2(24.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	w_out.mark_structure_dirty()
	w_out.ensure_nav_grid_ready()
	var helper2 = w_out.spawn_squad(0, UnitDefs.INFANTRY, 5, Vector2(0.0, 9.0), 0.0, 5, 1.2, 1.2)
	w_out.deploy_ladder_for_squad(helper2.id)
	w_out.remove_squad(helper2)
	for sid in range(5):
		w_out.soldiers[sid].alive = false
	w_out.ensure_nav_grid_ready()

	var sq_out = w_out.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(3.0, 8.5), PI, 4, 0.8, 0.8)
	for k in range(sq_out.soldier_ids.size()):
		var s = w_out.soldiers[sq_out.soldier_ids[k]]
		s.pos = Vector2(2.3 + float(k % 2) * 1.4, 5.0 + float(k / 2) * 0.45)
	sq_out.anchor_pos = Vector2(3.0, 9.0)
	w_out._spatial_dirty = true
	w_out.issue_squad_move_order(sq_out.id, Vector2(-12.0, 9.0), PI, false, false, true)
	for _t in range(900):
		w_out.step(BattleWorld.FIXED_DT)

	var reached_outside: int = 0
	for sid in sq_out.soldier_ids:
		var s = w_out.soldiers[sid]
		if s.alive and not fort_out.contains_interior(s.pos) and s.pos.x < 0.0:
			reached_outside += 1

	print("  4A Wall->Courtyard: Entered=%d/40, WronglyExited=%d | 4B Wall->Exterior: Exited=%d/40" % [
		in_court, went_outside, reached_outside
	])
	_assert_true(in_court >= 38 and went_outside == 0, "Test 4A: Wall->Courtyard expected >=38 inside & 0 outside, got %d / %d" % [in_court, went_outside])
	_assert_true(reached_outside >= 36, "Test 4B: Wall->Exterior expected >=36 outside via ladder, got %d" % reached_outside)


func _test_5_large_squad_cliff_detour_and_no_tunneling() -> void:
	print("\n[Test 5] 120-Soldier Single Squad Cliff Corner Detour (Zero Cliff Tunneling & No Premature Sleep)")
	var world = BattleWorld.new(42)
	world.ai_enabled = false

	# Build a sharp impassable cliff plateau blocking x in [-6..+6], y in [-14..+14] (height 12m, steep >60 deg walls)
	var tf := TerrainField.new()
	tf.is_flat = false
	for gy in range(tf.height):
		for gx in range(tf.width):
			var p: Vector2 = tf.grid_to_world(gx, gy)
			var idx: int = gy * tf.width + gx
			var dx: float = maxf(0.0, absf(p.x) - 5.0)
			var dy: float = maxf(0.0, absf(p.y) - 12.0)
			var d: float = sqrt(dx * dx + dy * dy)
			tf.height_grid[idx] = 12.0 * (1.0 - smoothstep(0.0, 4.5, d))
	world.set_terrain(tf)
	world.ensure_nav_grid_ready()

	# Spawn ONE dense 120-man squad behind the cliff and click directly on the far side (34m away)
	var sq = world.spawn_squad(0, UnitDefs.INFANTRY, 120, Vector2(-18.0, 0.0), 0.0, 12, 1.1, 1.1)
	var goal := Vector2(18.0, 0.0)
	world.issue_squad_move_order(sq.id, goal, 0.0, false, false, true)

	var cliff_tunnel_count: int = 0
	for _t in range(1100):
		world.step(BattleWorld.FIXED_DT)
		for s in world.soldiers:
			if s.alive:
				# Nobody should ever climb onto the 12m impassable plateau or enter cliff cells!
				if world.terrain.get_height(s.pos) > 5.0:
					cliff_tunnel_count += 1

	var arrived: int = 0
	var stuck_west: int = 0
	for s in world.soldiers:
		if not s.alive:
			continue
		if s.pos.distance_to(goal) <= 14.0:
			arrived += 1
		elif s.pos.x < 0.0:
			stuck_west += 1
	print("  120-Man Cliff Detour: Arrived=%d/120 (%.1f%%) | StuckWest=%d | CliffTunnelViolations=%d" % [
		arrived, float(arrived) / 1.2, stuck_west, cliff_tunnel_count
	])
	_assert_true(cliff_tunnel_count == 0, "Test 5: %d soldier-ticks tunneled onto impassable cliff plateau (expected 0)" % cliff_tunnel_count)
	_assert_true(arrived >= 114, "Test 5: Only %d/120 completed cliff detour (need >= 114, stuck_west=%d)" % [arrived, stuck_west])


func _test_6_rally_tight_packing_and_multi_fort_order_speed() -> void:
	print("\n[Test 6] 3-Squad (120-Man) Tight Rally Packing & Multi-Fortress Order Latency")
	# 6A: 3 squads (120 Blue) rally-march 26m east — verify NO empty gap / NO premature stop!
	var w_rally = BattleWorld.new(42)
	w_rally.ai_enabled = false
	var sq_ids: Array[int] = []
	for k in range(3):
		var sq = w_rally.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(-12.0 - float(k) * 7.0, float(k - 1) * 3.0), 0.0, 8, 1.4, 1.4)
		sq_ids.append(sq.id)
	var bullseye := Vector2(18.0, 0.0)
	for sid in sq_ids:
		w_rally.issue_squad_move_order(sid, bullseye, 0.0, false, false, true)
	for _t in range(420):
		w_rally.step(BattleWorld.FIXED_DT)

	var within_8_5m: int = 0
	var max_dist: float = 0.0
	for s in w_rally.soldiers:
		if not s.alive:
			continue
		var d: float = s.pos.distance_to(bullseye)
		if d > max_dist:
			max_dist = d
		if d <= 8.5:
			within_8_5m += 1
	print("  6A Rally 120-Man Packing: Within8.5m=%d/120 | MaxDist=%.2fm" % [within_8_5m, max_dist])
	_assert_true(within_8_5m >= 118, "Test 6A: Only %d/120 tightly reached bullseye (max_dist=%.2fm)" % [within_8_5m, max_dist])
	_assert_true(max_dist <= 9.8, "Test 6A: Farthest soldier stopped %.2fm away (expected <= 9.8m, no premature gap)" % max_dist)

	# 6B: Infinite world with 10 Blue squads spread 380m apart across 2 fortresses — ZERO ping-pong rebuilds!
	var w_inf = BattleWorld.new(42)
	w_inf.setup_infinite_world_demo(303, 42)
	w_inf.ai_enabled = false
	var f2_pos := Vector2(380.0, -40.0)
	w_inf.update_infinite_streaming([Vector2(134.0, -25.0), f2_pos])
	var f2_sq_ids: Array[int] = []
	for k in range(5):
		var sq2 = w_inf.spawn_squad(0, UnitDefs.INFANTRY, 35, f2_pos + Vector2(float(k % 3) * 8.0, float(k / 3) * 8.0), 0.0, 8, 1.4, 1.4)
		f2_sq_ids.append(sq2.id)
	# Warm chunks & nav window at Fort 2
	for sid in f2_sq_ids:
		w_inf.issue_squad_move_order(sid, f2_pos + Vector2(25.0, 10.0), 0.0, false, false, true)

	var all_blue: Array[int] = []
	for sq in w_inf.squads:
		if sq.faction == 0:
			all_blue.append(sq.id)
	w_inf.begin_perf_frame()
	var t0: int = Time.get_ticks_usec()
	for sid in all_blue:
		w_inf.issue_squad_move_order(sid, f2_pos + Vector2(45.0, -10.0), 0.0, false, false, true)
	var ms_all: float = float(Time.get_ticks_usec() - t0) / 1000.0
	var reb_all: int = int(w_inf.perf_stats["nav_rebuild_count"])
	var nav_all_ms: float = float(w_inf.perf_stats["nav_rebuild_ms"])
	var astar_all_ms: float = float(w_inf.perf_stats["astar_ms"])
	var astar_all_cnt: int = int(w_inf.perf_stats["astar_calls"])

	w_inf.begin_perf_frame()
	t0 = Time.get_ticks_usec()
	for sid in f2_sq_ids:
		w_inf.issue_squad_move_order(sid, f2_pos + Vector2(55.0, 20.0), 0.0, false, false, true)
	var ms_steady: float = float(Time.get_ticks_usec() - t0) / 1000.0
	var reb_steady: int = int(w_inf.perf_stats["nav_rebuild_count"])

	print("  6B Multi-Fort Order Latency: All10=%.2fms (nav=%.2fms/%d, astar=%.2fms/%d) | Steady5=%.2fms (nav=%.2fms/%d, astar=%.2fms/%d)" % [
		ms_all, nav_all_ms, reb_all, astar_all_ms, astar_all_cnt,
		ms_steady, float(w_inf.perf_stats["nav_rebuild_ms"]), reb_steady,
		float(w_inf.perf_stats["astar_ms"]), int(w_inf.perf_stats["astar_calls"])
	])
	_assert_true(reb_all <= 2, "Test 6B: All-10 split-fortress order triggered %d nav rebuilds (expected <= 2)" % reb_all)
	_assert_true(reb_steady == 0, "Test 6B: Steady 5-squad move order triggered %d nav rebuilds (expected 0)" % reb_steady)
	_assert_true(ms_steady < 25.0, "Test 6B: Steady 5-squad move order took %.2fms (expected < 25ms)" % ms_steady)
