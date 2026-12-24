extends SceneTree

## Headless deterministic acceptance tests for Phase 3 Thick-Walled Fortress Siege System.
## Run with:
##   godot --headless --path . --script res://tests/test_phase3_siege.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const FortressSystem = preload("res://src/sim/fortress_system.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")

const TEST_SEED: int = 42
const SIEGE_MAP_SEED: int = 202

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 3 Fortress Siege Acceptance Tests (seed=%d) ===" % TEST_SEED)

	_run_test_1_wall_isolation_high_ground_and_ramp()
	_run_test_2_gate_breach_repath_and_entry()
	_run_test_3_deploy_ladder_and_wall_assault()
	_run_test_4_keep_capture_layer1_caching_and_300_bench()

	if _failures.is_empty():
		print("\n=== ALL PHASE 3 SIEGE TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 3 SIEGE TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _run_test_1_wall_isolation_high_ground_and_ramp() -> void:
	print("\n[Test 1] Wall Height Isolation, Wall-Top Archers & Inner Ramp Ascent")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false

	# Rectangular fortress centered at (20, 0) -> West wall line at x = -1.0 (spans [-3.0..+1.0]).
	world.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	world.mark_structure_dirty()
	world.ensure_nav_grid_ready()

	var ground_pt := Vector2(-5.0, -8.8)
	var wall_pt := Vector2(-1.0, -8.8)
	_assert_true(not world.can_step_between(ground_pt, wall_pt), "Test 1: Ground -> wall top should be blocked by height step")
	var h_diff: float = world.get_effective_height(wall_pt) - world.get_effective_height(ground_pt)
	_assert_true(h_diff >= 5.0, "Test 1: Wall-top effective height diff %.2fm < 5.0m" % h_diff)

	# Blue infantry outside West-North wall (at -9m away so wall-top archers at x=-1 are >6m ranged_min!)
	# plus 5 Blue infantry directly pressed at the base of the wall (-4.0) to test melee isolation.
	var b_near = world.spawn_squad(0, UnitDefs.INFANTRY, 10, Vector2(-4.2, -8.8), 0.0, 5, 1.1, 1.1)
	world.spawn_squad(0, UnitDefs.INFANTRY, 15, Vector2(-13.0, -8.8), 0.0, 5, 1.2, 1.2)
	world.spawn_squad(1, UnitDefs.ARCHER, 15, Vector2(-1.0, -8.8), PI, 6, 1.05, 1.1)
	world.order_squad(b_near.id, Vector2(-3.2, -8.8), 0.0)

	var saw_arrows: bool = false
	for _t in range(180):
		world.step(BattleWorld.FIXED_DT)
		if not world.projectiles.is_empty():
			saw_arrows = true

	var melee_hits: int = world.front_hits + world.flank_hits + world.rear_hits
	var blue_clipped_wall: int = 0
	for sid in b_near.soldier_ids:
		if world.soldiers[sid].alive and world.is_on_wall_top(world.soldiers[sid].pos):
			blue_clipped_wall += 1

	_assert_true(melee_hits == 0, "Test 1: Expected 0 melee hits across 5.5m wall, got %d" % melee_hits)
	_assert_true(blue_clipped_wall == 0, "Test 1: %d ground infantry clipped onto wall top" % blue_clipped_wall)
	_assert_true(saw_arrows and world.blue_damage_taken > 0.0, "Test 1: Wall-top archers failed to shoot/damage ground infantry (arrows=%s, dmg=%.1f)" % [str(saw_arrows), world.blue_damage_taken])

	# Inner ramp ascent: courtyard Red infantry climb North inner stone ramp onto North wall top (y = -17.0).
	var ramp_world = BattleWorld.new(TEST_SEED)
	ramp_world.ai_enabled = false
	ramp_world.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	ramp_world.mark_structure_dirty()
	ramp_world.ensure_nav_grid_ready()

	var r_sq = ramp_world.spawn_squad(1, UnitDefs.INFANTRY, 15, Vector2(15.0, -6.5), -PI * 0.5, 5, 1.2, 1.2)
	# Order onto North wall top slightly east of ramp top so all ranks settle cleanly on the 4m-wide rampart.
	ramp_world.issue_squad_move_order(r_sq.id, Vector2(20.0, -17.0), -PI * 0.5)
	for _t in range(480):
		ramp_world.step(BattleWorld.FIXED_DT)

	var on_wall_cnt: int = 0
	for sid in r_sq.soldier_ids:
		if ramp_world.soldiers[sid].alive and ramp_world.is_on_wall_top(ramp_world.soldiers[sid].pos):
			on_wall_cnt += 1
	_assert_true(on_wall_cnt >= 12, "Test 1: Only %d/15 courtyard infantry ascended inner ramp onto wall top" % on_wall_cnt)

	print("  WallDiff=+%.1fm | MeleeAcrossWall=%d | Clipped=%d | WallArcherDmg=%.1f | RampAscended=%d/15" % [
		h_diff, melee_hits, blue_clipped_wall, world.blue_damage_taken, on_wall_cnt
	])


func _run_test_2_gate_breach_repath_and_entry() -> void:
	print("\n[Test 2] Gate Breach -> Dirty Version -> NavGrid Rebuild -> 80%+ Fortress Entry")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	var fort = world.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	world.mark_structure_dirty()
	world.ensure_nav_grid_ready()

	var gate = null
	for seg_id in fort.wall_segment_ids:
		var seg = world.fortresses.wall_segments[seg_id]
		if seg.kind == FortressSystem.KIND_GATE:
			gate = seg
			break
	_assert_true(gate != null, "Test 2: Could not locate West gate segment")

	var ver_before: int = world.structure_version
	var b_sq = world.spawn_squad(0, UnitDefs.INFANTRY, 30, Vector2(-6.5, 0.0), 0.0, 6, 1.2, 1.2)
	# Order directly against West Gate to smash it down.
	world.issue_squad_move_order(b_sq.id, gate.center, 0.0)

	var breach_tick: int = -1
	for t in range(450):
		world.step(BattleWorld.FIXED_DT)
		if gate.is_breached:
			breach_tick = t + 1
			break

	_assert_true(gate.is_breached, "Test 2: West gate did not breach within 450 ticks (remaining hp=%.1f)" % gate.hp)
	_assert_true(world.structure_version > ver_before, "Test 2: structure_version did not increment on gate breach")

	# Verify NavGrid now routes cleanly from outside through breached gate straight to Keep.
	world.ensure_nav_grid_ready()
	var path_in: PackedVector2Array = world.nav_grid.find_path(Vector2(-6.0, 0.0), fort.keep_pos)
	_assert_true(not path_in.is_empty() and path_in[path_in.size() - 1].distance_to(fort.keep_pos) < 3.0, "Test 2: NavGrid failed to route through breached gate to Keep")

	# Order squad into Keep and run 540 ticks (18 s).
	world.issue_squad_move_order(b_sq.id, fort.keep_pos, 0.0)
	for _t in range(540):
		world.step(BattleWorld.FIXED_DT)

	var inside_cnt: int = 0
	var alive_cnt: int = 0
	for sid in b_sq.soldier_ids:
		var s = world.soldiers[sid]
		if s.alive:
			alive_cnt += 1
			if fort.contains_interior(s.pos) and s.pos.x > 2.0:
				inside_cnt += 1

	var entry_ratio: float = float(inside_cnt) / float(maxi(1, alive_cnt))
	_assert_true(entry_ratio >= 0.80, "Test 2: Only %.1f%% (%d/%d) entered fortress after breach (need >= 80%%)" % [
		entry_ratio * 100.0, inside_cnt, alive_cnt
	])

	print("  GateBreachedAtTick=%d | StructVer: %d -> %d | EnteredFortress=%d/%d (%.1f%%)" % [
		breach_tick, ver_before, world.structure_version, inside_cnt, alive_cnt, entry_ratio * 100.0
	])


func _run_test_3_deploy_ladder_and_wall_assault() -> void:
	print("\n[Test 3] Outer Siege Ladder Deployment & 70%+ Wall-Top Assault")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	world.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	world.mark_structure_dirty()
	world.ensure_nav_grid_ready()

	# South wall centerline is at y = +17.0, outer face at y = +19.0.
	var b_sq = world.spawn_squad(0, UnitDefs.INFANTRY, 20, Vector2(20.0, 22.0), -PI * 0.5, 5, 1.2, 1.2)
	var ver_before: int = world.structure_version
	var ladder_id: int = world.deploy_ladder_for_squad(b_sq.id)

	_assert_true(ladder_id >= 0, "Test 3: deploy_ladder_for_squad failed to place ladder on South wall")
	_assert_true(world.structure_version == ver_before + 1, "Test 3: structure_version did not increment on ladder deploy")

	# Order squad to climb onto the South wall top (y = 17.0) and spread slightly along the rampart.
	world.issue_squad_move_order(b_sq.id, Vector2(23.0, 17.0), -PI * 0.5)
	for _t in range(600):
		world.step(BattleWorld.FIXED_DT)

	var on_wall: int = 0
	var alive_cnt: int = 0
	for sid in b_sq.soldier_ids:
		var s = world.soldiers[sid]
		if s.alive:
			alive_cnt += 1
			if world.is_on_wall_top(s.pos):
				on_wall += 1

	var climb_ratio: float = float(on_wall) / float(maxi(1, alive_cnt))
	_assert_true(climb_ratio >= 0.70, "Test 3: Only %.1f%% (%d/%d) climbed siege ladder onto wall top (need >= 70%%)" % [
		climb_ratio * 100.0, on_wall, alive_cnt
	])

	print("  LadderID=%d | StructVer: %d -> %d | ClimbedWallTop=%d/%d (%.1f%%)" % [
		ladder_id, ver_before, world.structure_version, on_wall, alive_cnt, climb_ratio * 100.0
	])


func _run_test_4_keep_capture_layer1_caching_and_300_bench() -> void:
	print("\n[Test 4] Layer 1 Zero Redundant Redraws, 300-Soldier Siege Bench & Keep Capture")

	# Part A: 300-soldier siege valley demo -> 60 frames normal combat -> Layer 1 redraw_count stays 1.
	var demo_w = BattleWorld.new(TEST_SEED)
	demo_w.setup_siege_valley_demo(SIEGE_MAP_SEED, TEST_SEED)
	_assert_true(demo_w.alive_count == 300, "Test 4A: Expected 300 soldiers in siege_valley_demo, got %d" % demo_w.alive_count)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(demo_w)

	var sel := {"selected_squad_ids": [0], "selected_soldier_ids": []}
	var total_sim_ms: float = 0.0
	var total_render_ms: float = 0.0
	var ver_start: int = demo_w.structure_version

	for _f in range(60):
		var ts0: int = Time.get_ticks_usec()
		demo_w.step(BattleWorld.FIXED_DT)
		total_sim_ms += float(Time.get_ticks_usec() - ts0) / 1000.0
		view.sync(demo_w, sel, null)
		total_render_ms += view.last_render_sync_ms

	var redraws_60: int = view.structure_layer.redraw_count
	_assert_true(demo_w.structure_version == ver_start, "Test 4A: structure_version unexpectedly changed during 60 normal frames")
	_assert_true(redraws_60 == 1, "Test 4A: Expected structure_layer.redraw_count == 1 across 60 normal frames, got %d" % redraws_60)

	# Trigger 1 structural event (dirty) and sync 10 frames -> redraw_count must become exactly 2.
	demo_w.mark_structure_dirty()
	for _f in range(10):
		view.sync(demo_w, sel, null)
	var redraws_after: int = view.structure_layer.redraw_count
	_assert_true(redraws_after == 2, "Test 4A: Expected structure_layer.redraw_count == 2 after 1 dirty event, got %d" % redraws_after)

	root.remove_child(view)
	view.free()

	# Part B: Keep capture to 100% by 25 Blue infantry with no Red defenders.
	var cap_w = BattleWorld.new(TEST_SEED)
	cap_w.ai_enabled = false
	var fort = cap_w.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
	cap_w.mark_structure_dirty()
	cap_w.spawn_squad(0, UnitDefs.INFANTRY, 25, fort.keep_pos, 0.0, 5, 1.3, 1.3)

	var capture_tick: int = -1
	for t in range(300):
		cap_w.step(BattleWorld.FIXED_DT)
		if fort.captured:
			capture_tick = t + 1
			break

	_assert_true(fort.captured, "Test 4B: Fortress Keep was not captured within 300 ticks (progress=%.1f%%)" % fort.capture_progress)
	_assert_true(fort.owner_faction == 0, "Test 4B: Expected fortress owner_faction == 0 after capture, got %d" % fort.owner_faction)

	print("  300-Soldier Siege (60f): AvgSim=%.3f ms | AvgRenderSync=%.3f ms | Layer1Redraws: 60f=%d -> dirty+10f=%d" % [
		total_sim_ms / 60.0, total_render_ms / 60.0, redraws_60, redraws_after
	])
	print("  Keep Capture: captured=%s at tick %d (%.1fs) | new_owner=%d" % [
		str(fort.captured), capture_tick, float(capture_tick) * BattleWorld.FIXED_DT, fort.owner_faction
	])
