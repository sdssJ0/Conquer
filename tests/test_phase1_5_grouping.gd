extends SceneTree

## Headless deterministic acceptance tests for Phase 1.5 dynamic grouping & mixed squads.
## Run with:
##   godot --headless --path . --script res://tests/test_phase1_5_grouping.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")

const TEST_SEED: int = 42

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 1.5 Dynamic Grouping Acceptance Tests (seed=%d) ===" % TEST_SEED)

	_run_test_1_split_squad_half()
	_run_test_2_cross_squad_mixed_detach()
	_run_test_3_full_detach_and_empty_cleanup()
	_run_test_4_merge_squads_mixed()

	if _failures.is_empty():
		print("\n=== ALL PHASE 1.5 TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 1.5 TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _assert_world_invariants(world, tag: String) -> void:
	_assert_true(world.squads.size() == world.squad_by_id.size(), "%s: squads array vs squad_by_id size mismatch" % tag)

	var seen_alive: Dictionary = {}
	for sq in world.squads:
		var alive_in_sq: int = 0
		var local_seen: Dictionary = {}
		_assert_true(world.get_squad(sq.id) == sq, "%s: squad #%d missing from squad_by_id" % [tag, sq.id])
		_assert_true(sq.soldier_ids.size() == sq.formation_slots.size(), "%s: squad #%d soldier_ids/formation_slots length mismatch" % [tag, sq.id])

		for i in range(sq.soldier_ids.size()):
			var sid: int = sq.soldier_ids[i]
			_assert_true(sid >= 0 and sid < world.soldiers.size(), "%s: dangling soldier id %d in squad #%d" % [tag, sid, sq.id])
			_assert_true(not local_seen.has(sid), "%s: duplicate soldier id %d in squad #%d" % [tag, sid, sq.id])
			local_seen[sid] = true

			var s = world.soldiers[sid]
			if s.alive:
				alive_in_sq += 1
				_assert_true(not seen_alive.has(sid), "%s: soldier %d belongs to multiple squads" % [tag, sid])
				seen_alive[sid] = sq.id
				_assert_true(s.squad_id == sq.id, "%s: soldier %d squad_id=%d != %d" % [tag, sid, s.squad_id, sq.id])
				if i < sq.formation_slots.size():
					_assert_true(s.slot_offset.is_equal_approx(sq.formation_slots[i]), "%s: soldier %d slot_offset desync" % [tag, sid])

		_assert_true(alive_in_sq > 0, "%s: zombie empty squad #%d found with 0 alive soldiers" % [tag, sq.id])

	for s in world.soldiers:
		if s.alive:
			_assert_true(seen_alive.has(s.id), "%s: orphan living soldier %d has no squad" % [tag, s.id])
			_assert_true(not is_nan(s.pos.x) and not is_nan(s.pos.y) and not is_inf(s.pos.x) and not is_inf(s.pos.y), "%s: NaN/INF pos on soldier %d" % [tag, s.id])


func _run_test_1_split_squad_half() -> void:
	print("\n[Test 1] split_squad_half (40 -> 20 + 20, independent movement 120 ticks)")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false

	var sq = world.spawn_squad(0, UnitDefs.INFANTRY, 40, Vector2(0.0, 0.0), 0.0, 10, 1.6, 1.6)
	var split_ids: Array[int] = world.split_squad_half(sq.id)

	_assert_true(split_ids.size() == 2, "Test 1: Expected 2 squad IDs after split, got %d" % split_ids.size())
	var left_id: int = split_ids[0]
	var right_id: int = split_ids[1]
	_assert_true(left_id != right_id, "Test 1: Left and right squad IDs must differ")

	var left_cnt: int = world.get_squad_alive_count(left_id)
	var right_cnt: int = world.get_squad_alive_count(right_id)
	_assert_true(left_cnt == 20 and right_cnt == 20, "Test 1: Expected 20 + 20, got %d + %d" % [left_cnt, right_cnt])
	_assert_true(left_cnt + right_cnt == 40, "Test 1: Total alive != 40")

	var left_sq = world.get_squad(left_id)
	var right_sq = world.get_squad(right_id)
	# Facing East (+X), Left wing sits at -Y and Right wing sits at +Y.
	_assert_true(left_sq.anchor_pos.y < right_sq.anchor_pos.y, "Test 1: Left wing (y=%.2f) should be laterally left of Right wing (y=%.2f)" % [left_sq.anchor_pos.y, right_sq.anchor_pos.y])
	_assert_world_invariants(world, "Test 1 (post-split)")

	# Order the two squads to opposite destinations and run 120 ticks (4s).
	var left_target := Vector2(12.0, -18.0)
	var right_target := Vector2(12.0, 18.0)
	world.order_squad(left_id, left_target, 0.0)
	world.order_squad(right_id, right_target, 0.0)

	var left_start_c: Vector2 = world.get_squad_centroid(left_id)
	var right_start_c: Vector2 = world.get_squad_centroid(right_id)

	for _t in range(120):
		world.step(BattleWorld.FIXED_DT)

	var left_end_c: Vector2 = world.get_squad_centroid(left_id)
	var right_end_c: Vector2 = world.get_squad_centroid(right_id)

	_assert_world_invariants(world, "Test 1 (post-120-ticks)")
	_assert_true(left_end_c.distance_to(left_target) < left_start_c.distance_to(left_target) - 5.0, "Test 1: Left squad did not advance toward target")
	_assert_true(right_end_c.distance_to(right_target) < right_start_c.distance_to(right_target) - 5.0, "Test 1: Right squad did not advance toward target")
	_assert_true(left_end_c.distance_to(right_end_c) > 20.0, "Test 1: Split squads did not diverge cleanly")

	# Edge case: splitting a 1-soldier squad should be a no-op returning [id].
	var tiny_sq = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-30.0, 0.0), 0.0, 1, 1.6, 1.6)
	var tiny_split: Array[int] = world.split_squad_half(tiny_sq.id)
	_assert_true(tiny_split.size() == 1 and tiny_split[0] == tiny_sq.id, "Test 1: Splitting 1-man squad should return [id]")

	print("  Split IDs: %s (20 + 20) | Left centroid: %s -> %s | Right centroid: %s -> %s" % [
		str(split_ids), str(left_start_c.snapped(Vector2(0.1, 0.1))), str(left_end_c.snapped(Vector2(0.1, 0.1))),
		str(right_start_c.snapped(Vector2(0.1, 0.1))), str(right_end_c.snapped(Vector2(0.1, 0.1)))
	])


func _run_test_2_cross_squad_mixed_detach() -> void:
	print("\n[Test 2] detach_soldiers_to_new_squad (10 inf + 5 arc cross-squad mixed detach, 180 ticks)")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false

	var inf_sq = world.spawn_squad(0, UnitDefs.INFANTRY, 30, Vector2(-4.0, -5.0), 0.0, 10, 1.6, 1.6)
	var arc_sq = world.spawn_squad(0, UnitDefs.ARCHER, 20, Vector2(-10.0, 5.0), 0.0, 10, 1.6, 1.6)
	# Stationary Red enemy squad at x = +12m so archers immediately fire while infantry advance into melee.
	world.spawn_squad(1, UnitDefs.INFANTRY, 20, Vector2(12.0, 0.0), PI, 10, 1.3, 1.3)

	var detach_ids := PackedInt32Array()
	for i in range(10):
		detach_ids.append(inf_sq.soldier_ids[i])
	for i in range(5):
		detach_ids.append(arc_sq.soldier_ids[i])

	var new_sq_id: int = world.detach_soldiers_to_new_squad(detach_ids, Vector2(9.5, 0.0), 0.0, true)
	_assert_true(new_sq_id != -1 and new_sq_id != inf_sq.id and new_sq_id != arc_sq.id, "Test 2: Expected valid new mixed squad ID")

	var new_sq = world.get_squad(new_sq_id)
	var comp: Dictionary = world.get_squad_composition(new_sq_id)
	var new_inf: int = int(comp.get(UnitDefs.INFANTRY, 0))
	var new_arc: int = int(comp.get(UnitDefs.ARCHER, 0))
	var rem_inf: int = world.get_squad_alive_count(inf_sq.id)
	var rem_arc: int = world.get_squad_alive_count(arc_sq.id)

	_assert_true(new_inf == 10 and new_arc == 5, "Test 2: New squad expected 10 inf + 5 arc, got %d + %d" % [new_inf, new_arc])
	_assert_true(new_sq.unit_type == UnitDefs.MIXED, "Test 2: Mixed squad label should be &'mixed', got %s" % String(new_sq.unit_type))
	_assert_true(rem_inf == 20 and rem_arc == 15, "Test 2: Remaining squads expected 20 & 15, got %d & %d" % [rem_inf, rem_arc])
	_assert_true(world.blue_alive == 50, "Test 2: Blue soldier count not conserved (%d != 50)" % world.blue_alive)
	_assert_world_invariants(world, "Test 2 (post-detach)")

	# Run 180 ticks (6 seconds) and verify mixed squad's infantry engage in melee while archers fire projectiles.
	var start_x: float = world.get_squad_centroid(new_sq_id).x
	var saw_mixed_archer_shot: bool = false
	var saw_mixed_infantry_engaged: bool = false
	for _t in range(180):
		world.step(BattleWorld.FIXED_DT)
		for p in world.projectiles:
			if p.active and p.shooter_id >= 0 and world.soldiers[p.shooter_id].squad_id == new_sq_id:
				saw_mixed_archer_shot = true
		for sid in new_sq.soldier_ids:
			var s = world.soldiers[sid]
			if s.alive and s.type == UnitDefs.INFANTRY and s.state == BattleWorld.SoldierState.ENGAGED:
				saw_mixed_infantry_engaged = true

	var end_x: float = world.get_squad_centroid(new_sq_id).x
	_assert_true(end_x > start_x + 8.0, "Test 2: Mixed squad did not advance toward target (start_x=%.2f -> end_x=%.2f)" % [start_x, end_x])
	_assert_true(saw_mixed_archer_shot, "Test 2: Archers in mixed squad did not fire projectiles")
	_assert_true(saw_mixed_infantry_engaged, "Test 2: Infantry in mixed squad did not engage in melee")
	_assert_true(world.red_damage_taken > 0.0, "Test 2: Mixed squad dealt zero damage to enemy")
	_assert_world_invariants(world, "Test 2 (post-180-ticks)")

	print("  New Mixed Squad #%d: %d inf + %d arc | Remaining: inf=%d, arc=%d | X: %.1f -> %.1f | ArcherShot=%s | InfEngaged=%s | RedDmg=%.1f" % [
		new_sq_id, new_inf, new_arc, rem_inf, rem_arc, start_x, end_x,
		str(saw_mixed_archer_shot), str(saw_mixed_infantry_engaged), world.red_damage_taken
	])


func _run_test_3_full_detach_and_empty_cleanup() -> void:
	print("\n[Test 3] Full-Squad Detach Optimization & Empty-Squad Cleanup")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false

	var sq_a = world.spawn_squad(0, UnitDefs.INFANTRY, 15, Vector2(0.0, 0.0), 0.0, 5, 1.6, 1.6)
	var sq_c = world.spawn_squad(0, UnitDefs.ARCHER, 10, Vector2(-10.0, 0.0), 0.0, 5, 1.6, 1.6)
	var squad_count_before: int = world.squads.size()

	# Part A: Detaching all 15 living soldiers of sq_a must reuse sq_a (no extra or empty squad).
	var all_a := PackedInt32Array(sq_a.soldier_ids)
	var reused_id: int = world.detach_soldiers_to_new_squad(all_a, Vector2(15.0, 5.0), 0.5, true)
	_assert_true(reused_id == sq_a.id, "Test 3A: Full-squad detach should reuse sq_a (#%d), got #%d" % [sq_a.id, reused_id])
	_assert_true(world.squads.size() == squad_count_before, "Test 3A: Squad count changed (%d -> %d)" % [squad_count_before, world.squads.size()])
	_assert_true(sq_a.target_pos.is_equal_approx(Vector2(15.0, 5.0)), "Test 3A: Reused squad did not receive move order")
	_assert_world_invariants(world, "Test 3A")

	# Part B: Empty sq_a across two detaches (first 8 out, then remaining 7 combined with 3 from sq_c).
	var first_half := PackedInt32Array()
	for i in range(8):
		first_half.append(sq_a.soldier_ids[i])
	var sq_b_id: int = world.detach_soldiers_to_new_squad(first_half, Vector2(5.0, 10.0), 0.0, true)
	_assert_true(sq_b_id != -1 and world.get_squad_alive_count(sq_a.id) == 7, "Test 3B: Expected 7 left in sq_a after first detach")
	_assert_world_invariants(world, "Test 3B (after first detach)")

	var second_batch := PackedInt32Array()
	for sid in sq_a.soldier_ids:
		second_batch.append(sid)
	for i in range(3):
		second_batch.append(sq_c.soldier_ids[i])
	var sq_d_id: int = world.detach_soldiers_to_new_squad(second_batch, Vector2(5.0, -10.0), 0.0, true)

	_assert_true(sq_d_id != -1, "Test 3B: Second detach failed")
	_assert_true(world.get_squad(sq_a.id) == null, "Test 3B: Emptied squad #%d was not cleaned up!" % sq_a.id)
	_assert_true(world.get_squad_alive_count(sq_d_id) == 10, "Test 3B: Expected 10 in new squad #%d" % sq_d_id)
	_assert_true(world.get_squad_alive_count(sq_c.id) == 7, "Test 3B: Expected 7 remaining in sq_c")
	_assert_world_invariants(world, "Test 3B (after emptying sq_a)")

	print("  Full detach reused #%d (squads=%d) | After 2-step empty: old #%d cleaned=%s | Active squads=%d" % [
		reused_id, squad_count_before, sq_a.id, str(world.get_squad(sq_a.id) == null), world.squads.size()
	])


func _run_test_4_merge_squads_mixed() -> void:
	print("\n[Test 4] merge_squads (Infantry 20 + Archer 15 -> Mixed 35, melee strictly ahead of ranged)")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false

	var inf_sq = world.spawn_squad(0, UnitDefs.INFANTRY, 20, Vector2(0.0, -4.0), 0.0, 10, 1.6, 1.6)
	var arc_sq = world.spawn_squad(0, UnitDefs.ARCHER, 15, Vector2(-6.0, 4.0), 0.0, 5, 1.6, 1.6)
	var old_arc_id: int = arc_sq.id

	var merged_id: int = world.merge_squads(PackedInt32Array([inf_sq.id, arc_sq.id]))
	_assert_true(merged_id == inf_sq.id, "Test 4: Merged squad should keep first valid ID #%d, got #%d" % [inf_sq.id, merged_id])
	_assert_true(world.get_squad(old_arc_id) == null, "Test 4: Secondary squad #%d was not removed" % old_arc_id)
	_assert_true(world.squads.size() == 1, "Test 4: Expected 1 squad after merge, got %d" % world.squads.size())
	_assert_true(world.get_squad_alive_count(merged_id) == 35, "Test 4: Expected 35 alive in merged squad")

	var merged_sq = world.get_squad(merged_id)
	_assert_true(merged_sq.unit_type == UnitDefs.MIXED, "Test 4: Merged squad unit_type should be &'mixed'")
	_assert_world_invariants(world, "Test 4 (post-merge)")

	# Verify melee slots are strictly ahead (+local_x) of ranged slots in local coordinates.
	var min_melee_x: float = INF
	var max_ranged_x: float = -INF
	for sid in merged_sq.soldier_ids:
		var s = world.soldiers[sid]
		if UnitDefs.get_def(s.type).ranged:
			if s.slot_offset.x > max_ranged_x:
				max_ranged_x = s.slot_offset.x
		else:
			if s.slot_offset.x < min_melee_x:
				min_melee_x = s.slot_offset.x

	_assert_true(min_melee_x > max_ranged_x, "Test 4: Melee min local_x (%.2f) must be > Ranged max local_x (%.2f)" % [min_melee_x, max_ranged_x])

	# Simulate 120 ticks to confirm stability and smooth formation settling.
	world.order_squad(merged_id, Vector2(10.0, 0.0), 0.0)
	for _t in range(120):
		world.step(BattleWorld.FIXED_DT)

	_assert_true(world.get_squad_alive_count(merged_id) == 35, "Test 4: Unexpected casualties in peaceful march")
	_assert_world_invariants(world, "Test 4 (post-120-ticks)")

	print("  Merged #%d (%d soldiers, type=%s) | min_melee_x=%.2f > max_ranged_x=%.2f | Active squads=%d" % [
		merged_id, world.get_squad_alive_count(merged_id), String(merged_sq.unit_type),
		min_melee_x, max_ranged_x, world.squads.size()
	])
