extends SceneTree

## Headless frame-spike & performance stress test on Phase 3 300-soldier Siege Valley.
## Run with:
##   godot --headless --path . --script res://tests/test_perf_spikes.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const FortressSystem = preload("res://src/sim/fortress_system.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")

const TEST_SEED: int = 42
const SIEGE_SEED: int = 202

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 3 Siege Performance & Frame-Spike Stress Test (600 ticks, 300 soldiers) ===")

	var world = BattleWorld.new(TEST_SEED)
	world.setup_siege_valley_demo(SIEGE_SEED, TEST_SEED)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(world)

	var fort = world.fortresses.fortresses[0]
	var gate = null
	var south_wall = null
	for seg_id in fort.wall_segment_ids:
		var seg = world.fortresses.wall_segments[seg_id]
		if seg.kind == FortressSystem.KIND_GATE:
			gate = seg
		elif seg.kind == FortressSystem.KIND_WALL and seg.outward_normal.y > 0.5:
			south_wall = seg

	var blue_squad_ids: Array[int] = []
	for sq in world.squads:
		if sq.faction == 0:
			blue_squad_ids.append(sq.id)

	var sel := {"selected_squad_ids": [0], "selected_soldier_ids": []}

	var tick_times_ms: Array[float] = []
	tick_times_ms.resize(600)

	var max_spike_ms: float = 0.0
	var max_spike_tick: int = -1
	var max_spike_breakdown: String = ""
	var total_nav_rebuild_ms: float = 0.0
	var total_nav_rebuilds: int = 0
	var unreachable_order_nodes: int = 0
	var unreachable_order_calls: int = 0
	var expected_structure_events: int = 0 # tracks explicit ladder + breach events during loop

	for t in range(1, 601):
		world.begin_perf_frame()
		var t_frame0: int = Time.get_ticks_usec()

		# Stress Event A: Ticks 10, 50, 100 -> order ALL Blue squads straight into the sealed fortress center!
		if t == 10 or t == 50 or t == 100:
			for b_id in blue_squad_ids:
				world.issue_squad_move_order(b_id, fort.keep_pos, 0.0)
			unreachable_order_nodes += int(world.perf_stats["astar_nodes_expanded"])
			unreachable_order_calls += int(world.perf_stats["astar_calls"])

		# Stress Event B: Tick 200 -> simultaneously deploy a siege ladder on South wall & breach West gate!
		if t == 200:
			# Move one infantry soldier near South wall if needed to guarantee ladder deployment test
			if south_wall != null and world.get_squad(2) != null:
				var sq2 = world.get_squad(2)
				var old_pos: Vector2 = world.soldiers[sq2.soldier_ids[0]].pos
				world.soldiers[sq2.soldier_ids[0]].pos = south_wall.center + south_wall.outward_normal * (south_wall.half_thickness + 2.0)
				var lad_id: int = world.deploy_ladder_for_squad(sq2.id)
				world.soldiers[sq2.soldier_ids[0]].pos = old_pos
				if lad_id >= 0:
					expected_structure_events += 1
			if gate != null and not gate.is_breached:
				gate.hp = 0.0
				gate.is_breached = true
				world.on_structure_breached(gate)
				expected_structure_events += 1

		world.step(BattleWorld.FIXED_DT)
		view.sync(world, sel, null)

		var frame_ms: float = float(Time.get_ticks_usec() - t_frame0) / 1000.0
		world.perf_stats["frame_total_ms"] = frame_ms
		tick_times_ms[t - 1] = frame_ms

		total_nav_rebuild_ms += float(world.perf_stats["nav_rebuild_ms"])
		total_nav_rebuilds += int(world.perf_stats["nav_rebuild_count"])

		if frame_ms > max_spike_ms:
			max_spike_ms = frame_ms
			max_spike_tick = t
			max_spike_breakdown = "nav=%.2fms[%d], astar=%.2fms[%d/%dn], steer=%.2fms, combat=%.2fms, render=%.2fms" % [
				float(world.perf_stats["nav_rebuild_ms"]),
				int(world.perf_stats["nav_rebuild_count"]),
				float(world.perf_stats["astar_ms"]),
				int(world.perf_stats["astar_calls"]),
				int(world.perf_stats["astar_nodes_expanded"]),
				float(world.perf_stats["steering_ms"]),
				float(world.perf_stats["combat_ms"]),
				float(world.perf_stats["entity_batch_ms"]),
			]

	# Compute Avg and P95
	var sum_ms: float = 0.0
	for v in tick_times_ms:
		sum_ms += v
	var avg_ms: float = sum_ms / float(tick_times_ms.size())

	var sorted_ms: Array[float] = tick_times_ms.duplicate()
	sorted_ms.sort()
	var p95_ms: float = sorted_ms[int(floorf(0.95 * float(sorted_ms.size() - 1)))]
	var avg_unreachable_nodes: float = float(unreachable_order_nodes) / float(maxi(1, unreachable_order_calls))
	var avg_nav_rebuild: float = total_nav_rebuild_ms / float(maxi(1, total_nav_rebuilds))

	var terrain_redraws: int = view.terrain_layer.redraw_count
	var structure_redraws: int = view.structure_layer.redraw_count
	var expected_structure_redraws: int = 1 + (1 if expected_structure_events > 0 else 0)
	# Note: both ladder deploy & gate breach happen on tick 200 BEFORE view.sync(), so StructureLayer redraws once for tick 200!
	# (Or if gate breached on a separate tick earlier, verify against actual structure_version changes.)

	print("  Avg Tick+Sync: %.3f ms | P95: %.3f ms | Max Spike: %.3f ms (at tick %d: %s)" % [
		avg_ms, p95_ms, max_spike_ms, max_spike_tick, max_spike_breakdown
	])
	print("  NavGrid Rebuilds: count=%d, avg=%.3f ms | Unreachable Orders: calls=%d, total_nodes=%d (avg=%.1f nodes/call)" % [
		total_nav_rebuilds, avg_nav_rebuild, unreachable_order_calls, unreachable_order_nodes, avg_unreachable_nodes
	])
	print("  Redraw Counts: terrain_layer=%d (expected 1) | structure_layer=%d (expected %d, struct_events=%d)" % [
		terrain_redraws, structure_redraws, expected_structure_redraws, expected_structure_events
	])

	_assert_true(terrain_redraws == 1, "terrain_layer leaked redraws: got %d, expected 1" % terrain_redraws)
	_assert_true(structure_redraws == expected_structure_redraws, "structure_layer redraw count mismatch: got %d, expected %d" % [structure_redraws, expected_structure_redraws])
	_assert_true(avg_unreachable_nodes < 1200.0, "Unreachable-fortress A* flooded too many nodes: avg=%.1f nodes/call (expected < 1200)" % avg_unreachable_nodes)

	root.remove_child(view)
	view.free()

	if _failures.is_empty():
		print("\n=== PERF SPIKE STRESS TEST PASSED ===")
		quit(0)
	else:
		print("\n=== PERF SPIKE STRESS TEST FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)
