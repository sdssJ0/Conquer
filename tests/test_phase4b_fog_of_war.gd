extends SceneTree

## Phase 4B Acceptance Tests:
## 1) Unexplored parchment & persistent chunked exploration memory + Friendly Gate Passage fix
## 2) Two-tier visibility (distance OBSCURED + forest attenuation + ranged fire exposure)
## 3) Ridge blind spot vs flat fortress occlusion vs high-mountain direct courtyard overlook
## 4) Cavalry close-range fortress recon (0% -> 40% OBSCURED -> 100% CLEAR -> freshness -> decay)
## 5) FogOfWarLayer GPU zero-leak hygiene (60 paused stationary frames) + 300-unit 5Hz benchmark

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const VisionDefs = preload("res://src/data/vision_defs.gd")
const FortressSystem = preload("res://src/sim/fortress_system.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")

var _failed: int = 0


func _init() -> void:
	print("=== Phase 4B: 2.5D Fog of War & Friendly Gate Tests ===")
	_test_direction_and_cover(false)
	_test_direction_and_cover(true)
	_run_test_1_exploration_and_friendly_gate()
	_run_test_2_two_tier_forest_and_fire()
	_run_test_3_ridge_and_mountain_overlook()
	_run_test_4_cavalry_fortress_recon()
	_run_test_5_gpu_hygiene_and_benchmark()

	print("=======================================================")
	if _failed == 0:
		print("ALL PHASE 4B TESTS PASSED!")
	else:
		print("PHASE 4B TESTS FAILED: %d failure(s)" % _failed)
	quit(1 if _failed > 0 else 0)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failed += 1
		push_error("ASSERT FAILED: " + msg)
		print("  [FAIL] " + msg)


func _test_direction_and_cover(fallback: bool) -> void:
	var w = BattleWorld.new(42)
	if fallback:
		w.cs_bridge.enabled = false
	var sq = w.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2.ZERO, 0.0, 1, 1.2, 1.2)
	var vs = w.vision_system
	w.refresh_vision()
	_assert_true(vs.get_visibility_tier_world(Vector2(20, 0)) == VisionDefs.CLEAR, "Forward sight")
	_assert_true(vs.get_visibility_tier_world(Vector2(-20, 0)) < VisionDefs.OBSCURED, "Rear blind spot")
	_assert_true(vs.get_visibility_tier_world(Vector2(-6, 0)) == VisionDefs.CLEAR, "Close rear guard")
	_assert_true(vs.get_visibility_tier_world(Vector2(0, 20)) < VisionDefs.OBSCURED, "Narrow flank")
	sq.anchor_facing = PI
	w.refresh_vision()
	_assert_true(vs.get_visibility_tier_world(Vector2(20, 0)) == VisionDefs.HIDDEN, "Remember ground after turning")
	_assert_true(vs.get_visibility_tier_world(Vector2(-20, 0)) == VisionDefs.CLEAR, "Turn with formation")
	_assert_true(vs.get_visibility_tier_world(Vector2(-34, 0)) >= VisionDefs.OBSCURED, "Open ground")
	w.terrain.set_forest_rect(Rect2(-1.5, -1.5, 3, 3), 0.95)
	w.mark_terrain_dirty()
	w.refresh_vision()
	_assert_true(vs.get_visibility_tier_world(Vector2(-34, 0)) == VisionDefs.HIDDEN, "Observer inside forest")


func _run_test_1_exploration_and_friendly_gate() -> void:
	print("\n[Test 1] Unexplored Parchment, Persistent Exploration & Friendly Gate Passage")
	var w = BattleWorld.new(42)
	w.setup_infinite_world_demo(101, 42)
	w.refresh_vision()

	_assert_true(w.vision_system.is_explored_world(Vector2.ZERO), "Test 1: Starting camp (0,0) must be explored")
	_assert_true(not w.vision_system.is_explored_world(Vector2(180.0, 0.0)), "Test 1: 180m away must start UNEXPLORED")
	_assert_true(w.vision_system.get_visibility_tier_world(Vector2(180.0, 0.0)) == VisionDefs.UNEXPLORED, "Test 1: 180m tier must be UNEXPLORED")

	# Move a cavalry squad to a fresh region (72m east, inside active window), refresh vision, then withdraw back to (0,0)
	var scout_sq = w.spawn_squad(0, UnitDefs.CAVALRY, 6, Vector2(72.0, 0.0), 0.0, 3, 2.2, 2.2)
	w.refresh_vision()
	_assert_true(w.vision_system.is_explored_world(Vector2(72.0, 0.0)), "Test 1: Scouted region (72,0) must become explored")
	_assert_true(w.vision_system.get_visibility_tier_world(Vector2(72.0, 0.0)) == VisionDefs.CLEAR, "Test 1: Active scout pos must be CLEAR")

	for sid in scout_sq.soldier_ids:
		w.soldiers[sid].pos = Vector2(-5.0, 0.0)
	scout_sq.anchor_pos = Vector2(-5.0, 0.0)
	w.refresh_vision()
	_assert_true(w.vision_system.is_explored_world(Vector2(72.0, 0.0)), "Test 1: Scouted region must remain permanently explored after leaving")
	_assert_true(w.vision_system.get_visibility_tier_world(Vector2(72.0, 0.0)) == VisionDefs.HIDDEN,
		"Test 1: Left region must become HIDDEN, not UNEXPLORED (got %d)" % w.vision_system.get_visibility_tier_world(Vector2(72.0, 0.0)))

	# Friendly Gate Passage verification: captured player fortress gate is passable for player inf/cav, blocked for enemy
	var wf = BattleWorld.new(7)
	wf.morale_enabled = false
	var fort = wf.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 36.0, 30.0, 0.0, 1, &"west", 2.0, 600.0)
	wf.mark_structure_dirty()
	wf.ensure_nav_grid_ready()
	var gate_seg = null
	for seg_id in fort.wall_segment_ids:
		if wf.fortresses.wall_segments[seg_id].kind == FortressSystem.KIND_GATE:
			gate_seg = wf.fortresses.wall_segments[seg_id]
			break
	_assert_true(gate_seg != null, "Test 1: Gate segment must exist")
	_assert_true(wf.is_blocked_by_closed_gate(gate_seg.center, 0), "Test 1: Intact ENEMY gate must block player")

	# Capture fortress to player faction 0
	fort.owner_faction = 0
	fort.captured = true
	for seg_id in fort.wall_segment_ids:
		wf.fortresses.wall_segments[seg_id].faction = 0
	wf.mark_structure_dirty()
	wf.ensure_nav_grid_ready()

	var g_cell: Vector2i = wf.nav_grid.world_to_grid(gate_seg.center)
	_assert_true(not wf.is_blocked_by_closed_gate(gate_seg.center, 0), "Test 1: Captured FRIENDLY gate must NOT block player")
	_assert_true(wf.nav_grid.is_cell_passable(g_cell.x, g_cell.y), "Test 1: NavGrid cell on captured friendly gate must be passable")
	_assert_true(wf.can_step_between(gate_seg.center + Vector2(-2.5, 0.0), gate_seg.center, false, 0), "Test 1: Player infantry must step through friendly gate")
	_assert_true(wf.can_step_between(gate_seg.center + Vector2(-2.5, 0.0), gate_seg.center, true, 0), "Test 1: Player cavalry must ride through friendly gate")
	_assert_true(wf.is_blocked_by_closed_gate(gate_seg.center, 1), "Test 1: Player-owned intact gate must still block enemies")
	var outside: Vector2 = gate_seg.center - Vector2(3, 0)
	var inside: Vector2 = gate_seg.center + Vector2(3, 0)
	_assert_true(wf.cs_bridge.kernel.CanTraverseCorridor(outside, inside, 0), "C# friendly entry")
	_assert_true(wf.cs_bridge.kernel.CanTraverseCorridor(inside, outside, 0), "C# friendly exit")
	_assert_true(not wf.cs_bridge.kernel.CanTraverseCorridor(outside, inside, 1), "C# enemy blocked")
	wf.ai_enabled = false
	wf.fog_of_war_enabled = false
	for unit_type in [UnitDefs.INFANTRY, UnitDefs.CAVALRY]:
		var start: Vector2 = gate_seg.center + Vector2(-7, 0)
		var goal: Vector2 = gate_seg.center + Vector2(8, 0)
		var squad = wf.spawn_squad(0, unit_type, 1, start, 0)
		wf.issue_squad_move_order(squad.id, goal, 0)
		for tick in 220:
			wf.step()
		var actual: Vector2 = wf.soldiers[squad.soldier_ids[0]].pos
		_assert_true(actual.distance_to(goal) < 2.0, "Captured gate march %s ended at %s" % [unit_type, actual])
	print("  CampExplored=true | Far180m=UNEXPLORED | LeftScout90m=HIDDEN | FriendlyGatePass(Inf/Cav)=true/true | EnemyBlocked=true")


func _run_test_2_two_tier_forest_and_fire() -> void:
	print("\n[Test 2] Two-Tier Visibility (Distance + Dense Forest + Ranged Fire Exposure)")
	var w = BattleWorld.new(42)
	w.morale_enabled = false
	var _b = w.spawn_squad(0, UnitDefs.INFANTRY, 10, Vector2(-20.0, 0.0), 0.0, 5, 1.2, 1.2)
	var r_near = w.spawn_squad(1, UnitDefs.INFANTRY, 10, Vector2(-5.0, 0.0), PI, 5, 1.2, 1.2)   # 15m -> CLEAR
	var r_mid = w.spawn_squad(1, UnitDefs.INFANTRY, 10, Vector2(16.0, 0.0), PI, 5, 1.2, 1.2)    # 36m -> OBSCURED
	var r_far = w.spawn_squad(1, UnitDefs.INFANTRY, 10, Vector2(42.0, 0.0), PI, 5, 1.2, 1.2)    # 62m -> HIDDEN
	w.refresh_vision()

	var t_near: int = w.soldiers[r_near.soldier_ids[0]].visibility_tier
	var t_mid: int = w.soldiers[r_mid.soldier_ids[0]].visibility_tier
	var t_far: int = w.soldiers[r_far.soldier_ids[0]].visibility_tier
	_assert_true(t_near == VisionDefs.CLEAR, "Test 2: 15m enemy must be CLEAR (got %d)" % t_near)
	_assert_true(t_mid == VisionDefs.OBSCURED, "Test 2: 36m enemy must be OBSCURED (got %d)" % t_mid)
	_assert_true(w.vision_system.contact_markers.has(r_mid.id), "Test 2: OBSCURED squad must generate fuzzy contact marker")
	_assert_true(t_far == VisionDefs.HIDDEN, "Test 2: 62m enemy must be HIDDEN (got %d)" % t_far)

	# Insert a 12m dense forest strip between Blue (-20,0) and a Red archer at (-2,0) (18m)
	var w2 = BattleWorld.new(42)
	w2.morale_enabled = false
	w2.spawn_squad(0, UnitDefs.INFANTRY, 8, Vector2(-20.0, 0.0), 0.0, 4, 1.2, 1.2)
	var r_arc = w2.spawn_squad(1, UnitDefs.ARCHER, 6, Vector2(-2.0, 0.0), PI, 3, 1.2, 1.2)
	w2.refresh_vision()
	_assert_true(w2.soldiers[r_arc.soldier_ids[0]].visibility_tier == VisionDefs.CLEAR, "Test 2: Open 18m archer should start CLEAR")

	w2.terrain.set_forest_rect(Rect2(-16.0, -16.0, 14.0, 32.0), 0.95)
	w2.mark_terrain_dirty()
	w2.refresh_vision()
	var t_forest: int = w2.soldiers[r_arc.soldier_ids[0]].visibility_tier
	_assert_true(t_forest <= VisionDefs.OBSCURED, "Test 2: 14m dense forest must degrade CLEAR target to OBSCURED/HIDDEN (got %d)" % t_forest)

	# Record ranged fire from forest archer -> must expose to at least OBSCURED
	var shooter = w2.soldiers[r_arc.soldier_ids[0]]
	shooter.last_ranged_fire_time = w2.sim_time
	w2.refresh_vision()
	_assert_true(shooter.visibility_tier >= VisionDefs.OBSCURED,
		"Test 2: Forest archer firing arrows must expose to >= OBSCURED (got %d)" % shooter.visibility_tier)
	print("  15m/36m/62m=%d/%d/%d | ForestDegraded=%d | FireExposed=%d" % [t_near, t_mid, t_far, t_forest, shooter.visibility_tier])


func _run_test_3_ridge_and_mountain_overlook() -> void:
	print("\n[Test 3] Mountain Ridge Blind Spot vs Flat Fortress Wall vs High-Mountain Overlook")
	# 3A: High ridge (+14m) between Blue (-25,0) and Red (5,0)
	var w_ridge = BattleWorld.new(42)
	w_ridge.morale_enabled = false
	w_ridge.terrain.is_flat = false
	for gy in range(w_ridge.terrain.height):
		for gx in range(w_ridge.terrain.width):
			var p: Vector2 = w_ridge.terrain.grid_to_world(gx, gy)
			var dx: float = absf(p.x - (-10.0))
			if dx < 10.0:
				w_ridge.terrain.height_grid[gy * w_ridge.terrain.width + gx] = 14.0 * cos(dx / 10.0 * PI * 0.5)
	w_ridge.mark_terrain_dirty()
	w_ridge.spawn_squad(0, UnitDefs.INFANTRY, 8, Vector2(-25.0, 0.0), 0.0, 4, 1.2, 1.2)
	var r_behind = w_ridge.spawn_squad(1, UnitDefs.INFANTRY, 8, Vector2(5.0, 0.0), PI, 4, 1.2, 1.2)
	w_ridge.refresh_vision()
	var t_ridge: int = w_ridge.soldiers[r_behind.soldier_ids[0]].visibility_tier
	_assert_true(t_ridge == VisionDefs.HIDDEN, "Test 3A: Enemy behind +14m ridge must be HIDDEN (got %d)" % t_ridge)

	# 3B: Flat ground exterior cannot see inside intact Red fortress (wall +5.5m)
	var w_fort = BattleWorld.new(42)
	w_fort.morale_enabled = false
	var _fort = w_fort.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 36.0, 30.0, 0.0, 1, &"west", 2.0, 600.0)
	w_fort.mark_structure_dirty()
	w_fort.spawn_squad(0, UnitDefs.INFANTRY, 8, Vector2(-13.0, 0.0), 0.0, 4, 1.2, 1.2) # 15m outside West wall (x=2)
	var r_inner = w_fort.spawn_squad(1, UnitDefs.INFANTRY, 8, Vector2(20.0, 0.0), PI, 4, 1.2, 1.2)
	w_fort.refresh_vision()
	var t_flat_in: int = w_fort.soldiers[r_inner.soldier_ids[0]].visibility_tier
	_assert_true(t_flat_in == VisionDefs.HIDDEN, "Test 3B: Flat exterior Blue must NOT see inside intact fortress (got %d)" % t_flat_in)

	# 3C: High mountain (+15m above fortress base) 45m from fortress center -> direct overlook without cavalry!
	w_fort.terrain.is_flat = false
	for gy in range(w_fort.terrain.height):
		for gx in range(w_fort.terrain.width):
			var p: Vector2 = w_fort.terrain.grid_to_world(gx, gy)
			var d_mtn: float = p.distance_to(Vector2(-25.0, 0.0))
			if d_mtn < 16.0:
				w_fort.terrain.height_grid[gy * w_fort.terrain.width + gx] = 15.0 * cos(d_mtn / 16.0 * PI * 0.5)
	w_fort.mark_terrain_dirty()
	# Move Blue infantry onto mountain summit (-25, 0)
	var b_sq = w_fort.squads[0]
	for sid in b_sq.soldier_ids:
		w_fort.soldiers[sid].pos = Vector2(-25.0, 0.0)
	b_sq.anchor_pos = Vector2(-25.0, 0.0)
	w_fort.refresh_vision()
	var t_mtn_in: int = w_fort.soldiers[r_inner.soldier_ids[0]].visibility_tier
	_assert_true(t_mtn_in >= VisionDefs.OBSCURED, "Test 3C: +15m mountain summit infantry MUST directly overlook fortress interior (got %d)" % t_mtn_in)
	print("  RidgeBehind=%d(HIDDEN) | FlatExtInterior=%d(HIDDEN) | Mountain+15mInterior=%d(VISIBLE)" % [t_ridge, t_flat_in, t_mtn_in])


func _run_test_4_cavalry_fortress_recon() -> void:
	print("\n[Test 4] Cavalry Close-Range Fortress Recon (0% -> 40% OBSCURED -> 100% CLEAR -> Decay)")
	var w = BattleWorld.new(42)
	w.morale_enabled = false
	var fort = w.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 36.0, 30.0, 0.0, 1, &"west", 2.0, 600.0)
	w.mark_structure_dirty()
	var r_inner = w.spawn_squad(1, UnitDefs.INFANTRY, 10, Vector2(20.0, 0.0), PI, 5, 1.2, 1.2)
	w.spawn_squad(0, UnitDefs.INFANTRY, 6, Vector2(-55.0, 0.0), 0.0, 3, 1.2, 1.2)
	w.refresh_vision()
	_assert_true(w.soldiers[r_inner.soldier_ids[0]].visibility_tier == VisionDefs.HIDDEN, "Test 4: Initial garrison must be HIDDEN")

	# Send 1 cavalry squad within 14m of West wall (x = 2.0 -> cav at x = -8.0) and patrol
	var cav = w.spawn_squad(0, UnitDefs.CAVALRY, 8, Vector2(-8.0, -8.0), PI * 0.5, 4, 2.2, 2.2)
	w.issue_squad_move_order(cav.id, Vector2(-8.0, 10.0), PI * 0.5)

	var saw_obscured: bool = false
	for _t in range(200):
		w.step(BattleWorld.FIXED_DT)
		if fort.intel_progress >= 45.0 and fort.intel_progress < 95.0:
			var tier_mid: int = w.soldiers[r_inner.soldier_ids[0]].visibility_tier
			if tier_mid == VisionDefs.OBSCURED and w.vision_system.contact_markers.has(r_inner.id):
				saw_obscured = true
				break
	_assert_true(saw_obscured, "Test 4: At 45%-95% intel, interior garrison must be OBSCURED with fuzzy contact marker (intel=%.1f)" % fort.intel_progress)
	var intel_mid: float = fort.intel_progress

	# Continue recon until 100%
	for _t in range(250):
		w.step(BattleWorld.FIXED_DT)
		if fort.intel_progress >= 100.0:
			break
	w.refresh_vision()
	var tier_full: int = w.soldiers[r_inner.soldier_ids[0]].visibility_tier
	var intel_full: float = fort.intel_progress
	var fresh_full: float = fort.intel_fresh_timer
	_assert_true(fort.intel_progress >= 100.0 and fort.intel_fresh_timer > 0.0,
		"Test 4: Recon must reach 100%% with fresh_timer > 0 (intel=%.1f, fresh=%.1f)" % [fort.intel_progress, fort.intel_fresh_timer])
	_assert_true(tier_full == VisionDefs.CLEAR, "Test 4: At 100%% intel, interior garrison must be CLEAR (got %d)" % tier_full)

	# Withdraw cavalry to 65m away and advance time past freshness (30s) + decay (>18s -> below 40%)
	for sid in cav.soldier_ids:
		w.soldiers[sid].pos = Vector2(-60.0, 0.0)
		w.soldiers[sid].vel = Vector2.ZERO
	cav.anchor_pos = Vector2(-60.0, 0.0)
	cav.target_pos = Vector2(-60.0, 0.0)
	cav.path_waypoints = PackedVector2Array()
	cav.path_index = 0
	for _s in range(260): # 260 * 0.2s = 52s (30s fresh + 22s decay * 3.5%/s = -77% -> 23% < 40%)
		w.vision_system.step(w, BattleWorld.FIXED_DT * 6.0)
	var tier_decayed: int = w.soldiers[r_inner.soldier_ids[0]].visibility_tier
	_assert_true(fort.intel_progress < VisionDefs.CAV_RECON_OBSCURED_THRESHOLD,
		"Test 4: Intel must decay below 40%% after withdrawal (got %.1f%%)" % fort.intel_progress)
	_assert_true(tier_decayed == VisionDefs.HIDDEN, "Test 4: Decayed interior garrison must return to HIDDEN (got %d)" % tier_decayed)
	print("  IntelMid=%.1f%%(OBSCURED) | IntelFull=%.1f%%(CLEAR, fresh=%.1fs) | AfterDecay=%.1f%%(tier=%d)" % [
		intel_mid, intel_full, fresh_full, fort.intel_progress, tier_decayed
	])


func _run_test_5_gpu_hygiene_and_benchmark() -> void:
	print("\n[Test 5] FogOfWarLayer GPU Zero-Leak Hygiene (60 Paused Frames) & 300-Unit Benchmark")
	var w = BattleWorld.new(42)
	w.setup_infinite_world_demo(101, 42)
	w.refresh_vision()

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(w)
	var sel := {"selected_squad_ids": [0], "selected_soldier_ids": [], "selected_fortress_id": -1}
	view.sync(w, sel, null, Vector2.ZERO, Vector2(64.0, 42.0), 0.85, true)

	var fog_u0: int = view.fog_of_war_layer.texture_upload_count
	var ter_r0: int = view.terrain_layer.redraw_count
	var str_r0: int = view.structure_layer.redraw_count
	for _f in range(60):
		view.sync(w, sel, null, Vector2.ZERO, Vector2(64.0, 42.0), 0.85, true)

	var fog_du: int = view.fog_of_war_layer.texture_upload_count - fog_u0
	var ter_dr: int = view.terrain_layer.redraw_count - ter_r0
	var str_dr: int = view.structure_layer.redraw_count - str_r0
	_assert_true(fog_du == 0, "Test 5: FogOfWarLayer leaked %d texture uploads during 60 paused frames" % fog_du)
	_assert_true(ter_dr == 0, "Test 5: TerrainLayer leaked %d redraws during 60 paused frames" % ter_dr)
	_assert_true(str_dr == 0, "Test 5: StructureLayer leaked %d redraws during 60 paused frames" % str_dr)
	view.queue_free()

	# 300-unit active battlefield benchmark
	var wb = BattleWorld.new(99)
	wb.setup_siege_valley_demo(104729, 99)
	# Pad to ~300 total living units
	wb.spawn_squad(0, UnitDefs.INFANTRY, 50, Vector2(-38.0, 12.0), 0.0, 10, 1.5, 1.5)
	wb.spawn_squad(0, UnitDefs.CAVALRY, 20, Vector2(-35.0, -18.0), 0.0, 5, 2.2, 2.2)
	wb.spawn_squad(1, UnitDefs.INFANTRY, 50, Vector2(18.0, 10.0), PI, 10, 1.5, 1.5)
	wb.refresh_vision()

	var vision_ms_sum: float = 0.0
	var vision_cnt: int = 0
	var t_start: int = Time.get_ticks_usec()
	for t in range(120):
		wb.step(BattleWorld.FIXED_DT)
		if (t + 1) % VisionDefs.VISION_TICK_INTERVAL == 0:
			vision_ms_sum += wb.vision_system.last_update_ms
			vision_cnt += 1
	var avg_tick_ms: float = float(Time.get_ticks_usec() - t_start) / 1000.0 / 120.0
	var avg_vis_ms: float = vision_ms_sum / float(maxi(1, vision_cnt))
	print("  Paused60f: FogUploads=%d TerrainRedraws=%d StructRedraws=%d | 300-unit(%d alive): AvgVision5Hz=%.3fms AvgTick=%.3fms" % [
		fog_du, ter_dr, str_dr, wb.alive_count, avg_vis_ms, avg_tick_ms
	])
