extends SceneTree

## Phase 4A Headless Acceptance Test Suite:
## 1. Cavalry inertia, charge build-up, shallow-water/uphill suppression, wall/ramp/ladder prohibition & ground_region_id fast reject
## 2. Braced infantry frontal counter-charge (Scene A) vs. rear cavalry breakthrough (Scene B)
## 3. Local morale contagion, routing non-attack/flee, hysteresis anti-chatter, 2nd-rout SHATTERED & garrison recovery
## 4. Cavalry recruitment queue, 128x128 SDF SpriteRegistry texture, 300-unit BattlefieldView zero-leak & perf telemetry

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const MoraleDefs = preload("res://src/data/morale_defs.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const TerrainGenerator = preload("res://src/sim/terrain_generator.gd")
const FortressSystem = preload("res://src/sim/fortress_system.gd")
const SpriteRegistry = preload("res://src/render/sprite_registry.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 4A Cavalry & Local Morale Contagion Tests ===")
	_test_1_cavalry_charge_terrain_and_wall_prohibition()
	_test_2_braced_counter_vs_rear_breakthrough()
	_test_3_morale_contagion_hysteresis_and_shatter_recovery()
	_test_4_cavalry_recruit_sprite_and_300_unit_perf()

	if _failures.is_empty():
		print("\n=== ALL PHASE 4A CAVALRY & MORALE TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 4A TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for f in _failures:
			print("  [FAIL] %s" % f)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		print("  [ASSERT FAILED] %s" % msg)


func _test_1_cavalry_charge_terrain_and_wall_prohibition() -> void:
	print("\n[Test 1] Cavalry Charge Build-Up, Terrain Suppression, Wall Prohibition & ground_region_id")

	# 1A: Flat straight gallop -> charge_level >= 0.85
	var w_flat = BattleWorld.new(42)
	w_flat.ai_enabled = false
	var sq_cav = w_flat.spawn_squad(0, UnitDefs.CAVALRY, 15, Vector2(-35.0, 0.0), 0.0, 5, 2.2, 2.2)
	w_flat.issue_squad_move_order(sq_cav.id, Vector2(45.0, 0.0), 0.0, true, false, false)
	var peak_charge: float = 0.0
	for _t in range(150):
		w_flat.step(BattleWorld.FIXED_DT)
		for sid in sq_cav.soldier_ids:
			peak_charge = maxf(peak_charge, w_flat.soldiers[sid].charge_level)
	print("  1A Flat Gallop PeakCharge=%.3f" % peak_charge)
	_assert_true(peak_charge >= 0.85, "Test 1A: Expected cavalry peak charge_level >= 0.85, got %.3f" % peak_charge)

	# 1B: Shallow water ford suppresses charge_level <= 0.1
	var w_water = BattleWorld.new(42)
	w_water.ai_enabled = false
	w_water.set_terrain(TerrainGenerator.generate_river_valley_map(101))
	w_water.ensure_nav_grid_ready()
	var ford_c: Vector2 = w_water.terrain.fords[0]["center"]
	var sq_w = w_water.spawn_squad(0, UnitDefs.CAVALRY, 15, ford_c, 0.0, 5, 2.2, 2.2)
	for sid in sq_w.soldier_ids:
		w_water.soldiers[sid].charge_level = 0.95
		w_water.soldiers[sid].charge_dist_accum = 12.5
	w_water.issue_squad_move_order(sq_w.id, ford_c + Vector2(20.0, 0.0), 0.0, true, false, false)
	for _t in range(15):
		w_water.step(BattleWorld.FIXED_DT)
	var max_water_chg: float = 0.0
	for sid in sq_w.soldier_ids:
		var s = w_water.soldiers[sid]
		if w_water.terrain.is_shallow_water(s.pos):
			max_water_chg = maxf(max_water_chg, s.charge_level)
	print("  1B Shallow Water MaxCharge=%.3f" % max_water_chg)
	_assert_true(max_water_chg <= 0.10, "Test 1B: Expected shallow-water charge_level <= 0.10, got %.3f" % max_water_chg)

	# 1C: Fortress wall/ramp/ladder prohibition, breached gate passability, ground_region_id fast reject & no ladder deploy
	var w_fort = BattleWorld.new(42)
	w_fort.ai_enabled = false
	var f = w_fort.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 36.0, 32.0, 0.0, 1, &"west")
	w_fort.fortresses.deploy_ladder_near_point(w_fort, Vector2(0.0, -9.0), 1)
	w_fort.mark_structure_dirty()
	w_fort.ensure_nav_grid_ready()

	var wall_top_pt := Vector2(2.0, -8.0) # West wall top
	var exterior_pt := Vector2(-4.0, -8.0)
	var ramp_pt: Vector2 = w_fort.fortresses.ramps[0].start_pos.lerp(w_fort.fortresses.ramps[0].end_pos, 0.5)
	var ladder_pt: Vector2 = w_fort.fortresses.ramps[w_fort.fortresses.ramps.size() - 1].start_pos.lerp(w_fort.fortresses.ramps[w_fort.fortresses.ramps.size() - 1].end_pos, 0.5)

	var can_wall: bool = w_fort.can_step_between(exterior_pt, wall_top_pt, true)
	var can_ramp: bool = w_fort.can_step_between(Vector2(10.0, 0.0), ramp_pt, true)
	var can_ladder: bool = w_fort.can_step_between(exterior_pt, ladder_pt, true)
	_assert_true(not can_wall, "Test 1C: Mounted cavalry must NOT step onto intact wall top")
	_assert_true(not can_ramp, "Test 1C: Mounted cavalry must NOT step onto inner stone ramp")
	_assert_true(not can_ladder, "Test 1C: Mounted cavalry must NOT step onto siege ladder")

	# Breach West gate -> mounted cavalry CAN pass through breached gate!
	var gate_seg = null
	for seg_id in f.wall_segment_ids:
		var seg = w_fort.fortresses.wall_segments[seg_id]
		if seg.kind == FortressSystem.KIND_GATE:
			gate_seg = seg
			break
	gate_seg.is_breached = true
	gate_seg.hp = 0.0
	w_fort.mark_structure_dirty()
	w_fort.ensure_nav_grid_ready()
	var can_breached_gate: bool = w_fort.can_step_between(gate_seg.center + Vector2(-2.5, 0.0), gate_seg.center, true)
	_assert_true(can_breached_gate, "Test 1C: Mounted cavalry MUST be allowed through breached gate rubble")

	# Pure mounted squad cannot deploy ladders & targeting wall top uses ground_region_id (fast, no A* flood!)
	var sq_m = w_fort.spawn_squad(0, UnitDefs.CAVALRY, 15, Vector2(-8.0, -9.0), 0.0, 5, 2.2, 2.2)
	var lid: int = w_fort.deploy_ladder_for_squad(sq_m.id)
	_assert_true(lid == -1, "Test 1C: Pure cavalry squad deploy_ladder_for_squad must return -1, got %d" % lid)

	w_fort.nav_grid.find_path(Vector2(-12.0, -8.0), wall_top_pt, true)
	var cav_nodes: int = w_fort.nav_grid.last_nodes_expanded
	print("  1C Wall/Ramp/Ladder=%s/%s/%s | BreachedGate=%s | LadderDeploy=%d | WallTargetAstarNodes=%d" % [
		can_wall, can_ramp, can_ladder, can_breached_gate, lid, cav_nodes
	])
	_assert_true(cav_nodes < 120, "Test 1C: Cavalry targeting wall top expanded %d nodes (expected < 120 via ground_region_id fast redirect)" % cav_nodes)


func _run_charge_scenario(from_rear: bool, enable_morale: bool = true) -> Dictionary:
	var w = BattleWorld.new(42)
	if enable_morale:
		w.morale_enabled = true
	w.ai_enabled = false
	# 30 Red infantry facing West (PI) at x=12.0
	var red_sq = w.spawn_squad(1, UnitDefs.INFANTRY, 30, Vector2(12.0, 0.0), PI, 6, 1.3, 1.3)
	if not from_rear:
		# Let Red infantry settle and build full brace_factor >= 0.8 before cavalry impact
		for _b in range(30):
			w.step(BattleWorld.FIXED_DT)
		for sid in red_sq.soldier_ids:
			w.soldiers[sid].brace_factor = maxf(w.soldiers[sid].brace_factor, 0.90)

	# 15 Blue shock cavalry approaching from West (frontal, facing East=0) or East (rear, facing West=PI)
	var cav_x: float = 36.0 if from_rear else -12.0
	var cav_fac: float = PI if from_rear else 0.0
	var cav_sq = w.spawn_squad(0, UnitDefs.CAVALRY, 15, Vector2(cav_x, 0.0), cav_fac, 5, 2.0, 2.0)
	# Give full running momentum & charge_level so both scenarios impact cleanly at peak charge
	var charge_vx: float = -7.0 if from_rear else 7.0
	for sid in cav_sq.soldier_ids:
		var c = w.soldiers[sid]
		c.vel = Vector2(charge_vx, 0.0)
		c.charge_level = 1.0
		c.charge_dist_accum = 13.0

	var target_pt: Vector2 = Vector2(10.0, 0.0) if from_rear else Vector2(14.0, 0.0)
	w.issue_squad_move_order(cav_sq.id, target_pt, cav_fac, false, false, false)

	for _t in range(135):
		w.step(BattleWorld.FIXED_DT)

	var cav_hp_sum: float = 0.0
	for sid in cav_sq.soldier_ids:
		if w.soldiers[sid].alive:
			cav_hp_sum += w.soldiers[sid].hp
	var red_hp_sum: float = 0.0
	var red_morale_sum: float = 0.0
	var red_alive_cnt: int = 0
	var red_routed: int = 0
	for sid in red_sq.soldier_ids:
		var rs = w.soldiers[sid]
		if rs.alive:
			red_alive_cnt += 1
			red_hp_sum += rs.hp
			red_morale_sum += rs.morale
			if rs.morale_state >= MoraleDefs.ROUTING:
				red_routed += 1
	return {
		"cav_hp": cav_hp_sum,
		"red_dmg": w.red_damage_taken,
		"red_alive": red_alive_cnt,
		"red_avg_morale": (red_morale_sum / float(red_alive_cnt)) if red_alive_cnt > 0 else 0.0,
		"red_routed": red_routed,
	}


func _test_2_braced_counter_vs_rear_breakthrough() -> void:
	print("\n[Test 2] Scene A (Frontal vs Braced Shieldwall) vs Scene B (Rear Breakthrough)")
	var sc_a: Dictionary = _run_charge_scenario(false)
	var sc_b: Dictionary = _run_charge_scenario(true)
	var muted: Dictionary = _run_charge_scenario(true, false)
	_assert_true(float(muted["red_dmg"]) > 0.0 and is_equal_approx(float(muted["red_avg_morale"]), 100.0)
		and int(muted["red_routed"]) == 0, "Default battle should resolve charge damage without morale loss or routing")
	print("  Scene A (Frontal Braced): BlueCavHP=%.1f | RedDmg=%.1f | RedAlive=%d | RedAvgMorale=%.1f | RedRouted=%d" % [
		sc_a["cav_hp"], sc_a["red_dmg"], sc_a["red_alive"], sc_a["red_avg_morale"], sc_a["red_routed"]
	])
	print("  Scene B (Rear Charge)   : BlueCavHP=%.1f | RedDmg=%.1f | RedAlive=%d | RedAvgMorale=%.1f | RedRouted=%d" % [
		sc_b["cav_hp"], sc_b["red_dmg"], sc_b["red_alive"], sc_b["red_avg_morale"], sc_b["red_routed"]
	])
	_assert_true(float(sc_a["cav_hp"]) < float(sc_b["cav_hp"]) - 60.0,
		"Test 2: Scene A braced counter should inflict significantly more damage to Blue cavalry (A=%.1f vs B=%.1f)" % [sc_a["cav_hp"], sc_b["cav_hp"]])
	_assert_true(float(sc_b["red_dmg"]) > float(sc_a["red_dmg"]) * 1.25,
		"Test 2: Scene B rear charge should deal strictly more damage to Red (B=%.1f vs A=%.1f)" % [sc_b["red_dmg"], sc_a["red_dmg"]])
	_assert_true(float(sc_b["red_avg_morale"]) < float(sc_a["red_avg_morale"]) - 8.0 or int(sc_b["red_routed"]) > int(sc_a["red_routed"]),
		"Test 2: Scene B rear charge should shatter Red morale more severely (B=%.1f/%d vs A=%.1f/%d)" % [sc_b["red_avg_morale"], sc_b["red_routed"], sc_a["red_avg_morale"], sc_a["red_routed"]])


func _test_3_morale_contagion_hysteresis_and_shatter_recovery() -> void:
	print("\n[Test 3] Local Morale Contagion, Hysteresis Anti-Chatter & SHATTERED Garrison Recovery")
	var w = BattleWorld.new(42)
	w.morale_enabled = true
	w.ai_enabled = false

	# 3A: Contagion between two adjacent Blue groups (3.5 m apart)
	var grp1 = w.spawn_squad(0, UnitDefs.INFANTRY, 10, Vector2(0.0, 0.0), 0.0, 5, 1.1, 1.1)
	var grp2 = w.spawn_squad(0, UnitDefs.INFANTRY, 10, Vector2(0.0, 3.5), 0.0, 5, 1.1, 1.1)
	# Place a small Red squad nearby at x=+15 so grp1 keeps fleeing West without rallying instantly
	w.spawn_squad(1, UnitDefs.INFANTRY, 5, Vector2(15.0, 0.0), PI, 5, 1.4, 1.4)

	for sid in grp1.soldier_ids:
		w.morale_system.apply_shock(w.soldiers[sid], 90.0) # Forces ROUTING (morale=10)
		w.soldiers[sid].last_combat_time = 0.0
	for sid in grp2.soldier_ids:
		w.soldiers[sid].last_combat_time = 0.0

	var init_m2: float = 100.0
	for _t in range(120):
		# Keep grp1 soldiers near grp2 for contagion test while allowing normal simulation
		for sid in grp1.soldier_ids:
			var s1 = w.soldiers[sid]
			if s1.alive:
				s1.morale = minf(s1.morale, 12.0)
				s1.morale_state = MoraleDefs.ROUTING
				s1.pos = Vector2(0.0, 0.0) + s1.slot_offset
		w.step(BattleWorld.FIXED_DT)

	var avg_m2: float = 0.0
	for sid in grp2.soldier_ids:
		avg_m2 += w.soldiers[sid].morale
	avg_m2 /= float(grp2.soldier_ids.size())
	print("  3A Contagion: Group2 Morale %.1f -> %.1f after 120 ticks" % [init_m2, avg_m2])
	_assert_true(avg_m2 < 85.0, "Test 3A: Expected Group 2 morale to drop significantly from contagion (< 85), got %.1f" % avg_m2)

	# 3B: Routing soldier does NOT attack, flees away from enemy, and respects hysteresis (stays ROUTING at morale=30, rallies at >=45)
	var w_h = BattleWorld.new(42)
	w_h.morale_enabled = true
	w_h.ai_enabled = false
	var sq_r = w_h.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(0.0, 0.0), 0.0, 1, 1.4, 1.4)
	var sq_e = w_h.spawn_squad(1, UnitDefs.INFANTRY, 1, Vector2(1.2, 0.0), PI, 1, 1.4, 1.4)
	var s_r = w_h.soldiers[sq_r.soldier_ids[0]]
	var s_e = w_h.soldiers[sq_e.soldier_ids[0]]
	w_h.morale_system.apply_shock(s_r, 85.0) # morale=15 -> ROUTING, routed_count=1
	_assert_true(s_r.morale_state == MoraleDefs.ROUTING and s_r.routed_count == 1, "Test 3B: Expected ROUTING & routed_count=1")

	var e_hp_before: float = s_e.hp
	var start_x: float = s_r.pos.x
	for _t in range(25):
		w_h.step(BattleWorld.FIXED_DT)
	_assert_true(is_equal_approx(s_e.hp, e_hp_before), "Test 3B: Routing soldier must NOT attack enemy (hp %.1f -> %.1f)" % [e_hp_before, s_e.hp])
	_assert_true(s_r.pos.x < start_x - 1.5, "Test 3B: Routing soldier must flee away from East enemy (x %.2f -> %.2f)" % [start_x, s_r.pos.x])

	# Hysteresis check: move enemy far away & sync spatial hash, set morale=30 (between 18 and 45) -> MUST stay ROUTING!
	s_e.pos = Vector2(90.0, 0.0)
	sq_e.anchor_pos = Vector2(90.0, 0.0)
	sq_e.target_pos = Vector2(90.0, 0.0)
	w_h._spatial_dirty = true
	w_h.spatial_hash.rebuild(w_h.soldiers)
	s_r.morale = 30.0
	s_r.last_combat_time = -50.0
	w_h.morale_system.step(w_h, 0.16)
	_assert_true(s_r.morale_state == MoraleDefs.ROUTING, "Test 3B: Hysteresis failed — soldier at morale=30 must remain ROUTING")

	# Raise morale to 46 out-of-combat -> rallies to SHAKEN!
	s_r.morale = 46.0
	w_h.morale_system.step(w_h, 0.16)
	_assert_true(s_r.morale_state == MoraleDefs.SHAKEN, "Test 3B: Soldier at morale=46 out-of-combat should rally to SHAKEN")

	# 3C: Second rout -> SHATTERED (routed_count >= 2), then rapid recovery inside friendly supply camp
	w_h.morale_system.apply_shock(s_r, 35.0) # drops to 11 -> 2nd rout -> SHATTERED!
	_assert_true(s_r.routed_count >= 2 and s_r.morale_state == MoraleDefs.SHATTERED,
		"Test 3C: Second rout must set routed_count>=2 and SHATTERED (got rc=%d, st=%d)" % [s_r.routed_count, s_r.morale_state])

	w_h.fortresses.create_supply_camp(s_r.pos, 0)
	for _k in range(30): # 30 * 5/30 = 5.0 seconds in garrison supply (+14/s = +70 morale)
		w_h.morale_system.step(w_h, BattleWorld.FIXED_DT * 5.0)
	print("  3C Shattered Garrison Recovery: Morale=%.1f State=%d (expected <= SHAKEN)" % [s_r.morale, s_r.morale_state])
	_assert_true(s_r.morale >= MoraleDefs.SHATTER_RECOVER_SUPPLY_MORALE and s_r.morale_state <= MoraleDefs.SHAKEN,
		"Test 3C: SHATTERED soldier inside friendly camp should recover to >=60 & controllable state")


func _test_4_cavalry_recruit_sprite_and_300_unit_perf() -> void:
	print("\n[Test 4] Cavalry Recruitment, 128x128 SDF Sprite & 300-Unit Render Zero-Leak Benchmark")

	# 4A: SpriteRegistry pre-baked 128x128 cavalry texture
	var reg := SpriteRegistry.new()
	var cav_tex: Texture2D = reg.get_texture(UnitDefs.CAVALRY)
	_assert_true(cav_tex != null and cav_tex.get_width() == 128 and cav_tex.get_height() == 128,
		"Test 4A: Expected 128x128 non-null cavalry texture from SpriteRegistry")

	# 4B: Recruit 15-man cavalry squad from friendly fortress queue
	var w_rec = BattleWorld.new(42)
	w_rec.ai_enabled = false
	var camp = w_rec.fortresses.create_supply_camp(Vector2.ZERO, 0)
	camp.manpower = 40.0
	w_rec.logistics.add_coin(0, 500.0)
	var q_res: Dictionary = w_rec.logistics.queue_raise_squad(w_rec, camp.id, UnitDefs.CAVALRY)
	_assert_true(bool(q_res.get("ok", false)), "Test 4B: queue_raise_squad(cavalry) failed: %s" % str(q_res))
	for _t in range(200): # 6.67s > 5.5s raise_time
		w_rec.step(BattleWorld.FIXED_DT)
	var cav_count: int = 0
	for s in w_rec.soldiers:
		if s.alive and s.type == UnitDefs.CAVALRY:
			cav_count += 1
	print("  4B Cavalry Recruitment: Spawned=%d (expected 15)" % cav_count)
	_assert_true(cav_count == 15, "Test 4B: Expected 15 recruited cavalry, got %d" % cav_count)

	# 4C: 300-unit mixed battle + BattlefieldView perf & stationary zero-leak check
	var w300 = BattleWorld.new(42)
	w300.setup_siege_valley_demo(202, 42)
	var view := BattlefieldView.new()
	root.add_child(view)
	view.setup(w300)

	var sim_sum_ms: float = 0.0
	var ren_sum_ms: float = 0.0
	var active_frames: int = 60
	for _f in range(active_frames):
		var ts0: int = Time.get_ticks_usec()
		w300.step(BattleWorld.FIXED_DT)
		sim_sum_ms += float(Time.get_ticks_usec() - ts0) / 1000.0
		view.sync(w300, null, null, Vector2.ZERO, Vector2(55.0, 35.0), 0.70, false, true)
		ren_sum_ms += view.last_render_sync_ms

	# Stationary paused 60-frame zero-leak check
	view.sync(w300, null, null, Vector2.ZERO, Vector2(55.0, 35.0), 0.70, true, true)
	var l0_before: int = view.terrain_layer.redraw_count
	var l1_before: int = view.structure_layer.redraw_count
	var l2_before: int = view.tactical_overlay_layer.redraw_count
	var l3_uploads_before: int = view.entity_batch_layer.upload_count
	for _p in range(60):
		view.sync(w300, null, null, Vector2.ZERO, Vector2(55.0, 35.0), 0.70, true, true)
	var l0_delta: int = view.terrain_layer.redraw_count - l0_before
	var l1_delta: int = view.structure_layer.redraw_count - l1_before
	var l2_delta: int = view.tactical_overlay_layer.redraw_count - l2_before
	var l3_delta: int = view.entity_batch_layer.upload_count - l3_uploads_before

	print("  4C 300-Unit Telemetry: AvgSim=%.2fms | AvgRenderSync=%.2fms | Paused60F Deltas(L0=%d, L1=%d, L2=%d, L3_Uploads=%d)" % [
		sim_sum_ms / float(active_frames), ren_sum_ms / float(active_frames), l0_delta, l1_delta, l2_delta, l3_delta
	])
	_assert_true(l0_delta == 0 and l1_delta == 0 and l2_delta == 0 and l3_delta == 0,
		"Test 4C: Stationary paused leak detected (L0=%d, L1=%d, L2=%d, L3=%d)" % [l0_delta, l1_delta, l2_delta, l3_delta])
	view.queue_free()
