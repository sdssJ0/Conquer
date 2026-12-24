extends SceneTree

## Headless deterministic acceptance tests for Phase 3.8:
## Sustainable Campaign Logistics (Global Coin & Army Cap, Fortress Archetypes,
## Unified Recruitment/Repair Task Queue, Veteran-Preserving Reinforcement,
## Dual-Layer Out-of-Combat Healing, Layer 1/2 Zero-Leak Redraw Checks, & 300-Unit Infinite Metrics).
##
## Run with:
##   godot --headless --path . --script res://tests/test_phase3_8_logistics.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const LogisticsDefs = preload("res://src/data/logistics_defs.gd")
const FortressSystem = preload("res://src/sim/fortress_system.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")

const TEST_SEED: int = 42

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 3.8 Campaign Logistics Acceptance Tests (seed=%d) ===" % TEST_SEED)

	_run_test_1_dual_layer_healing_and_combat_lock()
	_run_test_2_archetype_economy_capture_bounty_and_army_cap()
	_run_test_3_queue_recruitment_reinforce_and_veteran_protection()
	_run_test_4_fortress_repair_ladder_cleanup_and_layer1_dirty()
	_run_test_5_infinite_300_unit_logistics_and_gpu_telemetry()

	if _failures.is_empty():
		print("\n=== ALL PHASE 3.8 LOGISTICS TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 3.8 LOGISTICS TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _run_test_1_dual_layer_healing_and_combat_lock() -> void:
	print("\n[Test 1] Dual-Layer Out-of-Combat Healing & 8s Combat Lock")
	var w = BattleWorld.new(TEST_SEED)
	w.ai_enabled = false

	# 1A. Combat lock: wounded soldier (hp=20) with last_combat_time == sim_time stays strictly at 20 for 6s (180 ticks < 8s).
	var sq_lock = w.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-60.0, 0.0), 0.0, 1, 1.5, 1.5)
	var s_lock = w.soldiers[sq_lock.soldier_ids[0]]
	s_lock.hp = 20.0
	s_lock.last_combat_time = w.sim_time
	for _t in range(180):
		w.step(BattleWorld.FIXED_DT)
	_assert_true(is_equal_approx(s_lock.hp, 20.0), "Test 1A: Combat-locked soldier healed before 8s delay (hp=%.2f)" % s_lock.hp)

	# 1B. Field stationary rest (no nearby enemy): 0.9 HP/s from 20 -> 56 at 1200 ticks (40s), then caps strictly at 60.0 (60% max_hp) by 1500 ticks (50s).
	var w_field = BattleWorld.new(TEST_SEED)
	w_field.ai_enabled = false
	var sq_f = w_field.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(0.0, 0.0), 0.0, 1, 1.5, 1.5)
	var s_f = w_field.soldiers[sq_f.soldier_ids[0]]
	s_f.hp = 20.0
	s_f.last_combat_time = -100.0
	for _t in range(1500):
		w_field.step(BattleWorld.FIXED_DT)
	_assert_true(s_f.hp >= 59.95 and s_f.hp <= 60.01, "Test 1B: Field rest HP expected 60.0 (60%% cap), got %.2f" % s_f.hp)

	# 1C. Friendly fortress supply healing: heals to 100.0 AND ridge_citadel (heal_mult=1.4) heals strictly faster than plains_fortress.
	var w_gar = BattleWorld.new(TEST_SEED)
	w_gar.ai_enabled = false
	var f_plain = w_gar.fortresses.create_rectangular_fortress(Vector2(-60.0, 0.0), 36.0, 30.0, 0.0, 0, &"west", 2.0, 600.0, 1, &"plains_fortress", "平原重镇")
	var f_ridge = w_gar.fortresses.create_rectangular_fortress(Vector2(60.0, 0.0), 36.0, 30.0, 0.0, 0, &"west", 2.0, 600.0, 1, &"ridge_citadel", "山隘堡垒")
	w_gar.mark_structure_dirty()

	var sq_p = w_gar.spawn_squad(0, UnitDefs.INFANTRY, 1, f_plain.keep_pos, 0.0, 1, 1.5, 1.5)
	var sq_r = w_gar.spawn_squad(0, UnitDefs.INFANTRY, 1, f_ridge.keep_pos, 0.0, 1, 1.5, 1.5)
	var sp = w_gar.soldiers[sq_p.soldier_ids[0]]
	var sr = w_gar.soldiers[sq_r.soldier_ids[0]]
	sp.hp = 20.0; sp.last_combat_time = -100.0
	sr.hp = 20.0; sr.last_combat_time = -100.0

	# Sample mid-recovery at 120 ticks (4.0 s): ridge_citadel must be strictly ahead of plains_fortress!
	for _t in range(120):
		w_gar.step(BattleWorld.FIXED_DT)
	var mid_plain_hp: float = sp.hp
	var mid_ridge_hp: float = sr.hp
	_assert_true(mid_ridge_hp > mid_plain_hp + 8.0, "Test 1C: ridge_citadel (%.2f) did not heal faster than plains_fortress (%.2f)" % [mid_ridge_hp, mid_plain_hp])

	# Finish remaining 330 ticks (total 450 ticks = 15s) -> both reach 100.0 full HP.
	for _t in range(330):
		w_gar.step(BattleWorld.FIXED_DT)
	_assert_true(sp.hp >= 99.9 and sr.hp >= 99.9, "Test 1C: Garrison healing did not reach 100%% (plain=%.2f, ridge=%.2f)" % [sp.hp, sr.hp])

	print("  CombatLock(6s)=%.1f | FieldRest(40s)=%.1f (cap 60.0) | Garrison@4s: plain=%.1f < ridge=%.1f -> @15s: %.1f/%.1f" % [
		s_lock.hp, s_f.hp, mid_plain_hp, mid_ridge_hp, sp.hp, sr.hp
	])


func _run_test_2_archetype_economy_capture_bounty_and_army_cap() -> void:
	print("\n[Test 2] Archetype Economy, One-Time Capture Bounty & Army Cap Ceiling")
	var w = BattleWorld.new(TEST_SEED)
	w.ai_enabled = false

	var f_ford = w.fortresses.create_rectangular_fortress(Vector2(-80.0, 0.0), 36.0, 30.0, 0.0, 0, &"west", 2.0, 600.0, 1, &"ford_bastion", "渡口关城")
	var f_plain = w.fortresses.create_rectangular_fortress(Vector2(0.0, 0.0), 36.0, 30.0, 0.0, 0, &"west", 2.0, 600.0, 1, &"plains_fortress", "平原重镇")
	var f_enemy = w.fortresses.create_rectangular_fortress(Vector2(90.0, 0.0), 36.0, 30.0, 0.0, 1, &"west", 2.0, 600.0, 1, &"ridge_citadel", "山隘堡垒")
	w.mark_structure_dirty()

	_assert_true(f_ford.coin_income > f_plain.coin_income, "Test 2: ford_bastion coin_income (%.2f) must exceed plains_fortress (%.2f)" % [f_ford.coin_income, f_plain.coin_income])
	_assert_true(f_plain.max_manpower > f_ford.max_manpower and f_plain.manpower_regen > f_ford.manpower_regen,
		"Test 2: plains_fortress manpower stats must exceed ford_bastion")

	var cap_before: int = w.logistics.get_army_cap(w, 0)
	var coin_before: float = w.logistics.get_coin(0)
	var exp_bounty: float = LogisticsDefs.get_capture_bounty(f_enemy.tier)

	# Place 25 Blue infantry on enemy Keep to capture it cleanly.
	w.spawn_squad(0, UnitDefs.INFANTRY, 25, f_enemy.keep_pos, 0.0, 5, 1.3, 1.3)
	for _t in range(300):
		w.step(BattleWorld.FIXED_DT)
		if f_enemy.captured:
			break

	var cap_after: int = w.logistics.get_army_cap(w, 0)
	var coin_after: float = w.logistics.get_coin(0)
	_assert_true(f_enemy.captured and f_enemy.owner_faction == 0, "Test 2: Enemy Tier 1 fortress not captured")
	_assert_true(f_enemy.bounty_claimed, "Test 2: bounty_claimed not set on capture")
	_assert_true(coin_after >= coin_before + exp_bounty, "Test 2: Expected coin gain >= %.1f bounty (%.1f -> %.1f)" % [exp_bounty, coin_before, coin_after])
	_assert_true(cap_after == cap_before + LogisticsDefs.get_cap_bonus_for_tier(1),
		"Test 2: Army cap did not increase by Tier 1 bonus (%d -> %d)" % [cap_before, cap_after])

	# Repeat on_fortress_captured -> must NOT grant duplicate bounty!
	var coin_pre_dup: float = w.logistics.get_coin(0)
	w.logistics.on_fortress_captured(w, f_enemy, 0)
	_assert_true(is_equal_approx(w.logistics.get_coin(0), coin_pre_dup), "Test 2: Duplicate capture granted bounty twice!")

	# Verify MAX_ARMY_CAP hard ceiling even with 10 Tier 3 fortresses.
	for k in range(10):
		w.fortresses.create_rectangular_fortress(Vector2(200.0 + float(k) * 80.0, 0.0), 48.0, 40.0, 0.0, 0, &"west", 2.0, 1200.0, 3, &"plains_fortress", "平原重镇")
	var capped: int = w.logistics.get_army_cap(w, 0)
	_assert_true(capped == LogisticsDefs.MAX_ARMY_CAP, "Test 2: Army cap exceeded MAX_ARMY_CAP (%d vs %d)" % [capped, LogisticsDefs.MAX_ARMY_CAP])

	print("  CoinIncome(Ford=%.2f > Plain=%.2f) | Manpower(Plain=%.0f > Ford=%.0f) | Cap: %d->%d (max=%d) | Bounty=+%.0f (no-dup=true)" % [
		f_ford.coin_income, f_plain.coin_income, f_plain.max_manpower, f_ford.max_manpower, cap_before, cap_after, capped, exp_bounty
	])


func _run_test_3_queue_recruitment_reinforce_and_veteran_protection() -> void:
	print("\n[Test 3] Unified Queue Recruitment, One-Click Reinforcement & Veteran Slot Protection")
	var w = BattleWorld.new(TEST_SEED)
	w.ai_enabled = false

	var fort = w.fortresses.create_rectangular_fortress(Vector2(0.0, 0.0), 42.0, 34.0, 0.0, 0, &"west", 2.0, 600.0, 2, &"plains_fortress", "平原重镇")
	w.mark_structure_dirty()
	w.ensure_nav_grid_ready()
	w.logistics.set_coin(0, 500.0)
	fort.manpower = fort.max_manpower

	# 3A. Queue an infantry company (25 men) and run until completion.
	var squads_before: int = w.squads.size()
	var coin_0: float = w.logistics.get_coin(0)
	var mp_0: float = fort.manpower
	var q_res: Dictionary = w.logistics.queue_raise_squad(w, fort.id, UnitDefs.INFANTRY)
	_assert_true(bool(q_res["ok"]), "Test 3A: queue_raise_squad failed: %s" % String(q_res.get("reason", "")))
	_assert_true(w.logistics.get_coin(0) < coin_0 and fort.manpower < mp_0, "Test 3A: Resources not deducted on queue")

	for _t in range(200): # 6.6s > 4.5s raise_time
		w.step(BattleWorld.FIXED_DT)
		if fort.task_queue.is_empty():
			break

	_assert_true(fort.task_queue.is_empty(), "Test 3A: Recruitment task did not complete in 200 ticks")
	_assert_true(w.squads.size() == squads_before + 1, "Test 3A: Expected new squad spawned (%d -> %d)" % [squads_before, w.squads.size()])
	var raised_sq = w.squads[w.squads.size() - 1]
	_assert_true(w.get_squad_alive_count(raised_sq.id) == 25, "Test 3A: Raised infantry squad count expected 25, got %d" % w.get_squad_alive_count(raised_sq.id))
	var bad_spawn: int = 0
	for sid in raised_sq.soldier_ids:
		if not w.is_point_traversable(w.soldiers[sid].pos) or w.is_on_wall_top(w.soldiers[sid].pos):
			bad_spawn += 1
	_assert_true(bad_spawn == 0, "Test 3A: %d raised soldiers spawned on wall/impassable cell" % bad_spawn)

	# 3B. Verify army_cap enforcement rejects raising beyond cap.
	var cap_now: int = w.logistics.get_army_cap(w, 0)
	var fill_needed: int = maxi(0, cap_now - w.blue_alive - 10)
	if fill_needed > 0:
		w.spawn_squad(0, UnitDefs.INFANTRY, fill_needed, Vector2(-50.0, 0.0), 0.0, 10, 1.5, 1.5)
	var over_res: Dictionary = w.logistics.queue_raise_squad(w, fort.id, UnitDefs.INFANTRY)
	_assert_true(not bool(over_res["ok"]), "Test 3B: Expected army_cap rejection when raising 25 with only 10 cap left")

	# 3C. Veteran-preserving one-click reinforcement (30 -> 18 survivors with 5 marked veterans -> back to 30!).
	var w_r = BattleWorld.new(TEST_SEED)
	w_r.ai_enabled = false
	var fort_r = w_r.fortresses.create_rectangular_fortress(Vector2(0.0, 0.0), 42.0, 34.0, 0.0, 0, &"west", 2.0, 600.0, 2, &"plains_fortress", "平原重镇")
	w_r.mark_structure_dirty()
	w_r.logistics.set_coin(0, 400.0)
	fort_r.manpower = 60.0

	var sq_vet = w_r.spawn_squad(0, UnitDefs.INFANTRY, 30, fort_r.keep_pos + Vector2(0.0, 6.0), 0.0, 6, 1.5, 1.5)
	# Kill 12 soldiers and stamp 5 surviving veterans with veterancy=2, kills=7
	for k in range(12):
		var victim = w_r.soldiers[sq_vet.soldier_ids[k]]
		victim.alive = false
		victim.state = 3
		w_r.alive_count -= 1
		w_r.blue_alive -= 1
		w_r.dead_count += 1
	var vet_ids: Array[int] = []
	var vet_slots: Dictionary = {}
	for k in range(12, 17):
		var vs = w_r.soldiers[sq_vet.soldier_ids[k]]
		vs.veterancy = 2
		vs.kills = 7
		vet_ids.append(vs.id)
		vet_slots[vs.id] = vs.slot_offset

	var reinf_res: Dictionary = w_r.logistics.reinforce_nearby_squads(w_r, fort_r.id)
	_assert_true(bool(reinf_res["ok"]) and int(reinf_res["added_count"]) == 12,
		"Test 3C: Expected +12 reinforced soldiers, got %s" % str(reinf_res))
	_assert_true(w_r.get_squad_alive_count(sq_vet.id) == 30, "Test 3C: Squad alive count after reinforce expected 30, got %d" % w_r.get_squad_alive_count(sq_vet.id))

	var vets_intact: bool = true
	for vid in vet_ids:
		var vs = w_r.soldiers[vid]
		if not vs.alive or vs.squad_id != sq_vet.id or vs.veterancy != 2 or vs.kills != 7 or not sq_vet.soldier_ids.has(vid):
			vets_intact = false
		if vs.slot_offset.distance_to(vet_slots[vid]) > 0.001:
			vets_intact = false
	var bi_consistent: bool = true
	for sid in sq_vet.soldier_ids:
		if not w_r.soldiers[sid].alive or w_r.soldiers[sid].squad_id != sq_vet.id:
			bi_consistent = false
	_assert_true(vets_intact, "Test 3C: One or more veterans lost ID/veterancy/kills/slot_offset during reinforce!")
	_assert_true(bi_consistent, "Test 3C: squad_id <-> soldier_ids bidirectional consistency broken!")

	print("  Raised=25 (bad_spawn=%d) | OverCapRejected=%s | Reinforced=18->%d (+%d) | VeteransIntact=%s | Consistent=%s" % [
		bad_spawn, str(not bool(over_res["ok"])), w_r.get_squad_alive_count(sq_vet.id), int(reinf_res["added_count"]),
		str(vets_intact), str(bi_consistent)
	])


func _run_test_4_fortress_repair_ladder_cleanup_and_layer1_dirty() -> void:
	print("\n[Test 4] Fortress Repair, Ladder Cleanup, NavGrid Restore & Layer 1 Exact Dirty Redraw")
	var w = BattleWorld.new(TEST_SEED)
	w.ai_enabled = false
	var fort = w.fortresses.create_rectangular_fortress(Vector2(20.0, 0.0), 42.0, 34.0, 0.0, 1, &"west", 2.0, 600.0, 1, &"ford_bastion", "渡口关城")
	w.mark_structure_dirty()
	w.ensure_nav_grid_ready()

	# Deploy 1 siege ladder on South wall & breach West gate.
	var b_sq = w.spawn_squad(0, UnitDefs.INFANTRY, 15, Vector2(20.0, 22.0), -PI * 0.5, 5, 1.2, 1.2)
	var lad_id: int = w.deploy_ladder_for_squad(b_sq.id)
	_assert_true(lad_id >= 0 and w.fortresses.fortress_has_ladder(fort.id), "Test 4: Failed to deploy test siege ladder")

	var gate = null
	for seg_id in fort.wall_segment_ids:
		if w.fortresses.wall_segments[seg_id].kind == FortressSystem.KIND_GATE:
			gate = w.fortresses.wall_segments[seg_id]
			break
	gate.hp = 0.0
	gate.is_breached = true
	w.on_structure_breached(gate)
	_assert_true(not w.is_blocked_by_closed_gate(gate.center), "Test 4: Breached gate should be passable before repair")

	# Capture fortress to player faction 0.
	fort.captured = true
	fort.owner_faction = 0
	for seg_id in fort.wall_segment_ids:
		w.fortresses.wall_segments[seg_id].faction = 0
	w.logistics.on_fortress_captured(w, fort, 0)
	w.mark_structure_dirty()
	w.ensure_nav_grid_ready()

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(w)
	var sel := {"selected_squad_ids": [], "selected_soldier_ids": [], "selected_fortress_id": fort.id}
	view.sync(w, sel, null)

	var redraws_start: int = view.structure_layer.redraw_count
	var struct_ver_start: int = w.structure_version

	var rep_q: Dictionary = w.logistics.queue_repair_fortress(w, fort.id)
	_assert_true(bool(rep_q["ok"]), "Test 4: queue_repair_fortress failed: %s" % String(rep_q.get("reason", "")))

	# Run 120 ticks (4.0s < 5.0s REPAIR_TIME) -> Layer 1 redraw_count MUST remain strictly unchanged!
	for _t in range(120):
		w.step(BattleWorld.FIXED_DT)
		view.sync(w, sel, null)
	_assert_true(view.structure_layer.redraw_count == redraws_start,
		"Test 4: Layer 1 redrew prematurely during repair (%d -> %d)" % [redraws_start, view.structure_layer.redraw_count])

	# Finish remaining 45 ticks (total 5.5s > 5.0s) -> repair completes with exact +1 structure_version & +1 redraw!
	for _t in range(45):
		w.step(BattleWorld.FIXED_DT)
		view.sync(w, sel, null)

	_assert_true(not gate.is_breached and is_equal_approx(gate.hp, gate.max_hp), "Test 4: Gate not restored to intact full HP")
	_assert_true(not w.fortresses.fortress_has_ladder(fort.id), "Test 4: Enemy siege ladder was not cleaned up on repair")
	_assert_true(w.structure_version == struct_ver_start + 1, "Test 4: structure_version expected %d, got %d" % [struct_ver_start + 1, w.structure_version])
	_assert_true(view.structure_layer.redraw_count == redraws_start + 1, "Test 4: Layer 1 redraw expected +1 (%d -> %d)" % [redraws_start, view.structure_layer.redraw_count])
	var g_cell: Vector2i = w.nav_grid.world_to_grid(gate.center)
	_assert_true(w.nav_grid.is_cell_passable(g_cell.x, g_cell.y) and not w.is_blocked_by_closed_gate(gate.center, 0),
		"Test 4: Repaired player-owned gate MUST be passable for friendly player troops")
	_assert_true(w.is_blocked_by_closed_gate(gate.center, 1),
		"Test 4: Repaired player-owned gate MUST still block enemy faction troops")

	# Stationary 30 paused frames after repair -> ZERO extra redraws on Layer 1 & Layer 2!
	var s_idle0: int = view.structure_layer.redraw_count
	var t_idle0: int = view.tactical_overlay_layer.redraw_count
	for _f in range(30):
		view.sync(w, sel, null, Vector2(20.0, 0.0), Vector2(64.0, 42.0), 0.70, true)
	_assert_true(view.structure_layer.redraw_count == s_idle0, "Test 4: Layer 1 leaked redraws in 30 idle frames")
	_assert_true(view.tactical_overlay_layer.redraw_count == t_idle0, "Test 4: Layer 2 leaked redraws in 30 idle frames")

	print("  GateRestored=%s | LadderCleaned=%s | StructVer: %d->%d | Layer1Redraw: %d->%d | Idle30f(L1=%d, L2=%d)" % [
		str(not gate.is_breached), str(not w.fortresses.fortress_has_ladder(fort.id)),
		struct_ver_start, w.structure_version, redraws_start, view.structure_layer.redraw_count,
		view.structure_layer.redraw_count - s_idle0, view.tactical_overlay_layer.redraw_count - t_idle0
	])

	root.remove_child(view)
	view.free()


func _run_test_5_infinite_300_unit_logistics_and_gpu_telemetry() -> void:
	print("\n[Test 5] Infinite Mode Camp Startup + 300-Soldier Sim & GPU Telemetry Check")
	var w = BattleWorld.new(TEST_SEED)
	w.setup_infinite_world_demo(303, TEST_SEED)

	var camp = w.fortresses.get_fortress(0)
	_assert_true(camp != null and camp.is_camp and camp.owner_faction == 0, "Test 5: Infinite demo missing Tier 0 player supply camp at origin")

	# Top up to exact 300 soldiers for benchmark
	if w.alive_count < 300:
		w.spawn_squad(1, UnitDefs.INFANTRY, 300 - w.alive_count, Vector2(85.0, 10.0), PI, 8, 1.5, 1.5)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(w)
	var sel := {"selected_squad_ids": [], "selected_soldier_ids": [], "selected_fortress_id": camp.id}
	for _w in range(25):
		view.sync(w, sel, null, Vector2.ZERO, Vector2(64.0, 42.0), 0.70, false, true)

	var sim_sum: float = 0.0
	var render_sum: float = 0.0
	for _t in range(90):
		var t0: int = Time.get_ticks_usec()
		w.step(BattleWorld.FIXED_DT)
		sim_sum += float(Time.get_ticks_usec() - t0) / 1000.0
		var r0: int = Time.get_ticks_usec()
		view.sync(w, sel, null, Vector2.ZERO, Vector2(64.0, 42.0), 0.70, false, true)
		render_sum += float(Time.get_ticks_usec() - r0) / 1000.0

	var dc: int = int(Performance.get_monitor(Performance.RENDER_TOTAL_DRAW_CALLS_IN_FRAME))
	var prims: int = int(Performance.get_monitor(Performance.RENDER_TOTAL_PRIMITIVES_IN_FRAME))
	var vram_mb: float = float(Performance.get_monitor(Performance.RENDER_VIDEO_MEM_USED)) / (1024.0 * 1024.0)
	print("  Camp=(%s, supply=%.0fm) | Coin=%.1f (+%.1f/s) | Cap=%d | 300-Unit AvgSim=%.3fms AvgRender=%.3fms | Chunks=%d/%d | DC=%d Prims=%d VRAM=%.1fMB" % [
		camp.display_name, camp.supply_radius, w.logistics.get_coin(0), w.logistics.get_total_coin_income(w, 0),
		w.logistics.get_army_cap(w, 0), sim_sum / 90.0, render_sum / 90.0,
		view.terrain_layer.get_visible_chunk_count(), view.terrain_layer.chunk_nodes.size(),
		dc, prims, vram_mb
	])

	root.remove_child(view)
	view.free()
