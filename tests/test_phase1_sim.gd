extends SceneTree

## Headless deterministic acceptance tests for Phase 1A simulation.
## Run with:
##   godot --headless --path . --script res://tests/test_phase1_sim.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")

const TEST_SEED: int = 42

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 1A Headless Simulation Acceptance Tests (seed=%d) ===" % TEST_SEED)

	_run_test_1_scale_and_stability()
	_run_test_2_density_vs_ranged()
	_run_test_3_flanking_advantage()
	_run_test_4_determinism_and_scene_compile()

	if _failures.is_empty():
		print("\n=== ALL TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _run_test_1_scale_and_stability() -> void:
	print("\n[Test 1] 500-Soldier Scale & Stability (250v250, 600 ticks)")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false

	# 5 squads x 50 infantry per side (250 Blue vs 250 Red) marching into each other.
	for i in range(5):
		var y: float = (float(i) - 2.0) * 16.0
		var blue_sq = world.spawn_squad(0, UnitDefs.INFANTRY, 50, Vector2(-12.0, y), 0.0, 10, 1.4, 1.4)
		world.order_squad(blue_sq.id, Vector2(6.0, y), 0.0)

		var red_sq = world.spawn_squad(1, UnitDefs.INFANTRY, 50, Vector2(12.0, y), PI, 10, 1.4, 1.4)
		world.order_squad(red_sq.id, Vector2(-6.0, y), PI)

	var ticks: int = 600
	var t_start_us: int = Time.get_ticks_usec()
	for _t in range(ticks):
		world.step(BattleWorld.FIXED_DT)
	var elapsed_ms: float = float(Time.get_ticks_usec() - t_start_us) / 1000.0
	var avg_tick_ms: float = elapsed_ms / float(ticks)

	# Check NaN / INF & exact conservation
	var nan_inf_count: int = 0
	var actual_alive: int = 0
	var actual_dead: int = 0
	var alive_soldiers: Array = []

	for s in world.soldiers:
		if is_nan(s.pos.x) or is_nan(s.pos.y) or is_inf(s.pos.x) or is_inf(s.pos.y) \
				or is_nan(s.vel.x) or is_nan(s.vel.y) or is_inf(s.vel.x) or is_inf(s.vel.y):
			nan_inf_count += 1
		if s.alive:
			actual_alive += 1
			alive_soldiers.append(s)
		else:
			actual_dead += 1

	# Check severe overlap pairs (center distance < 0.5 * SOLDIER_RADIUS)
	var severe_thresh: float = 0.5 * BattleWorld.SOLDIER_RADIUS
	var severe_thresh_sq: float = severe_thresh * severe_thresh
	var severe_pairs: int = 0
	var n_alive: int = alive_soldiers.size()
	for i in range(n_alive):
		var a = alive_soldiers[i]
		for j in range(i + 1, n_alive):
			var b = alive_soldiers[j]
			if a.pos.distance_squared_to(b.pos) < severe_thresh_sq:
				severe_pairs += 1

	var severe_ratio: float = float(severe_pairs) / float(maxi(1, n_alive))

	print("  Alive: %d (Blue=%d, Red=%d) | Dead: %d | Total: %d" % [
		world.alive_count, world.blue_alive, world.red_alive, world.dead_count, world.alive_count + world.dead_count
	])
	print("  NaN/INF count: %d | Severe overlap pairs (<%.3fm): %d (ratio=%.3f%%)" % [
		nan_inf_count, severe_thresh, severe_pairs, severe_ratio * 100.0
	])
	print("  Total 600 ticks: %.2f ms | Avg tick: %.3f ms" % [elapsed_ms, avg_tick_ms])

	_assert_true(nan_inf_count == 0, "Test 1: Found %d NaN/INF soldier states" % nan_inf_count)
	_assert_true(world.alive_count + world.dead_count == 500, "Test 1: World alive+dead != 500")
	_assert_true(actual_alive == world.alive_count and actual_dead == world.dead_count, "Test 1: Counter mismatch vs soldier flags")
	_assert_true(world.dead_count > 20, "Test 1: Expected >20 casualties, got %d" % world.dead_count)
	_assert_true(severe_ratio < 0.05, "Test 1: Severe overlap ratio %.3f%% >= 5%%" % (severe_ratio * 100.0))


func _run_test_2_density_vs_ranged() -> void:
	print("\n[Test 2] Formation Density vs. Ranged Hit Rate (50 archers @ 25m, 300 ticks)")

	var dense_result := _simulate_volley(1.1)
	var loose_result := _simulate_volley(3.0)

	var dense_dmg: float = dense_result["damage"]
	var loose_dmg: float = loose_result["damage"]
	var ratio: float = dense_dmg / maxf(1.0, loose_dmg)

	print("  Dense (1.1m): Damage=%.1f | Dead=%d | RemainingHP=%.1f" % [
		dense_dmg, dense_result["dead"], dense_result["remaining_hp"]
	])
	print("  Loose (3.0m): Damage=%.1f | Dead=%d | RemainingHP=%.1f" % [
		loose_dmg, loose_result["dead"], loose_result["remaining_hp"]
	])
	print("  Dense / Loose damage ratio: %.2fx (+%.1f%%)" % [ratio, (ratio - 1.0) * 100.0])

	_assert_true(dense_dmg > 0.0, "Test 2: Dense formation took zero damage")
	_assert_true(dense_dmg >= loose_dmg * 1.30, "Test 2: Dense damage (%.1f) not >= 1.30x Loose damage (%.1f)" % [dense_dmg, loose_dmg])


func _simulate_volley(target_spacing: float) -> Dictionary:
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false

	# 50 Blue archers at x=0 facing East, shooting 50 stationary Red infantry at x=25m.
	world.spawn_squad(0, UnitDefs.ARCHER, 50, Vector2(0.0, 0.0), 0.0, 10, 1.4, 1.4)
	world.spawn_squad(1, UnitDefs.INFANTRY, 50, Vector2(25.0, 0.0), PI, 10, target_spacing, target_spacing)

	for _t in range(300):
		world.step(BattleWorld.FIXED_DT)

	return {
		"damage": world.red_damage_taken,
		"dead": 50 - world.red_alive,
		"remaining_hp": world.get_faction_total_hp(1),
	}


func _run_test_3_flanking_advantage() -> void:
	print("\n[Test 3] Flanking & Rear Envelopment Advantage (360 ticks)")

	# Scenario A: 30 Blue infantry frontal clash vs 30 Red infantry holding center (0, 0).
	var world_a = BattleWorld.new(TEST_SEED)
	world_a.ai_enabled = false
	var a_blue = world_a.spawn_squad(0, UnitDefs.INFANTRY, 30, Vector2(-5.5, 0.0), 0.0, 10, 1.5, 1.5)
	world_a.spawn_squad(1, UnitDefs.INFANTRY, 30, Vector2(0.0, 0.0), PI, 10, 1.5, 1.5)
	world_a.order_squad(a_blue.id, Vector2(0.0, 0.0), 0.0)

	for _t in range(360):
		world_a.step(BattleWorld.FIXED_DT)

	var a_red_hp: float = world_a.get_faction_total_hp(1)
	var a_blue_hp: float = world_a.get_faction_total_hp(0)

	# Scenario B: 15 Blue frontal pinning + 15 Blue attacking Red directly from behind (same 5.5m approach).
	var world_b = BattleWorld.new(TEST_SEED)
	world_b.ai_enabled = false
	var b_blue_front = world_b.spawn_squad(0, UnitDefs.INFANTRY, 15, Vector2(-5.5, 0.0), 0.0, 10, 1.5, 1.5)
	var b_blue_rear = world_b.spawn_squad(0, UnitDefs.INFANTRY, 15, Vector2(5.5, 0.0), PI, 10, 1.5, 1.5)
	world_b.spawn_squad(1, UnitDefs.INFANTRY, 30, Vector2(0.0, 0.0), PI, 10, 1.5, 1.5)
	world_b.order_squad(b_blue_front.id, Vector2(0.0, 0.0), 0.0)
	world_b.order_squad(b_blue_rear.id, Vector2(0.0, 0.0), PI)

	for _t in range(360):
		world_b.step(BattleWorld.FIXED_DT)

	var b_red_hp: float = world_b.get_faction_total_hp(1)
	var b_blue_hp: float = world_b.get_faction_total_hp(0)

	print("  Scenario A (30v30 Front):        BlueHP=%.1f (alive=%d) | RedHP=%.1f (alive=%d) | Hits(F/Fl/R)=%d/%d/%d" % [
		a_blue_hp, world_a.blue_alive, a_red_hp, world_a.red_alive, world_a.front_hits, world_a.flank_hits, world_a.rear_hits
	])
	print("  Scenario B (15+15 Rear Flank):   BlueHP=%.1f (alive=%d) | RedHP=%.1f (alive=%d) | Hits(F/Fl/R)=%d/%d/%d" % [
		b_blue_hp, world_b.blue_alive, b_red_hp, world_b.red_alive, world_b.front_hits, world_b.flank_hits, world_b.rear_hits
	])

	_assert_true(b_red_hp < a_red_hp * 0.85, "Test 3: Flanked Red HP (%.1f) not significantly lower than Frontal Red HP (%.1f)" % [b_red_hp, a_red_hp])
	_assert_true(b_blue_hp > a_blue_hp, "Test 3: Flanking Blue HP (%.1f) not higher than Frontal Blue HP (%.1f)" % [b_blue_hp, a_blue_hp])


func _run_test_4_determinism_and_scene_compile() -> void:
	print("\n[Bonus] Determinism & Script Compilation Check")
	var w1 = BattleWorld.new(TEST_SEED)
	w1.setup_demo_battle(TEST_SEED)
	var w2 = BattleWorld.new(TEST_SEED)
	w2.setup_demo_battle(TEST_SEED)

	for _t in range(90):
		w1.step(BattleWorld.FIXED_DT)
		w2.step(BattleWorld.FIXED_DT)

	var deterministic: bool = (w1.blue_alive == w2.blue_alive) \
		and (w1.red_alive == w2.red_alive) \
		and is_equal_approx(w1.get_faction_total_hp(0), w2.get_faction_total_hp(0)) \
		and is_equal_approx(w1.get_faction_total_hp(1), w2.get_faction_total_hp(1))
	for i in range(w1.soldiers.size()):
		if w1.soldiers[i].pos != w2.soldiers[i].pos or w1.soldiers[i].hp != w2.soldiers[i].hp:
			deterministic = false
			break

	# Verify renderer, UI, and main scene scripts load cleanly without syntax errors.
	var main_scene = load("res://scenes/main.tscn")
	_assert_true(main_scene != null, "Bonus: Failed to load res://scenes/main.tscn")
	_assert_true(deterministic, "Bonus: Simulation was not bit-exact deterministic under seed=%d" % TEST_SEED)
	print("  Determinism: %s | main.tscn load: %s" % [str(deterministic), str(main_scene != null)])
