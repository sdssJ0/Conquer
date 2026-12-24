extends SceneTree

const BattleWorld = preload("res://src/sim/battle_world.gd")
const TerrainGenerator = preload("res://src/sim/terrain_generator.gd")
const TacticalOverlayLayer = preload("res://src/render/tactical_overlay_layer.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const WorldGen = preload("res://src/sim/world_gen.gd")

class FlatWorldGen extends "res://src/sim/world_gen.gd":
	func fill_chunk(_chunk, _macro_planner = null) -> void:
		pass

class DistantRiverWorldGen extends "res://src/sim/world_gen.gd":
	func fill_chunk(chunk, _macro_planner = null) -> void:
		for x in range(chunk.grid_n):
			var distance: float = absf(chunk.origin.x + float(x) * chunk.cell_size - 150.0)
			if distance < 8.0:
				for y in range(chunk.grid_n):
					chunk.water_depth_grid[y * chunk.grid_n + x] = 1.5 * (1.0 - distance / 8.0)

class ObstructedRiverWorldGen extends "res://src/sim/world_gen.gd":
	func fill_chunk(chunk, _macro_planner = null) -> void:
		for y in range(chunk.grid_n):
			var wy: float = chunk.origin.y + float(y) * chunk.cell_size
			for x in range(chunk.grid_n):
				var wx: float = chunk.origin.x + float(x) * chunk.cell_size
				var i: int = y * chunk.grid_n + x
				if absf(wx) <= 2.0:
					chunk.water_depth_grid[i] = 0.65
				elif wx >= 4.0 and wx <= 8.0 and absf(wy) <= 8.0:
					chunk.height_grid[i] = 7.0

var _failures: int = 0


func _initialize() -> void:
	_test_flat_ally_blocker()
	_test_two_ally_blockers()
	_test_walkable_steep_slope()
	_test_wading_against_current()
	_test_river_guide_without_connector()
	_test_streaming_riverbank_crossing()
	_test_streaming_riverbank_recovery()
	_test_streaming_crossing_with_stragglers()
	_test_rally_anchor_clears_far_bank()
	_test_allies_continue_past_shared_detour_point()
	_test_maze_order_keeps_reachable_goal()
	_test_shift_waypoints(false)
	_test_shift_waypoints(true)
	_test_nearby_destinations()
	_test_deferred_order()
	_test_long_order_guide_crosses_river()
	_test_guide_updates()
	_test_guide_tracks_lagging_soldier()
	_test_guide_tracks_formation()
	if _failures == 0:
		print("All movement and guidance regressions passed")
	quit(1 if _failures else 0)


func _test_flat_ally_blocker() -> void:
	for use_grid in [false, true]:
		var world = BattleWorld.new()
		if use_grid:
			world.set_terrain(TerrainGenerator.create_slope_test_terrain(0.0))
		world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2.ZERO, 0.0)
		var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-16.0, 0.0), 0.0)
		var soldier = world.soldiers[squad.soldier_ids[0]]
		var goal := Vector2(2.8, 0.0)
		world.issue_squad_move_order(squad.id, goal, 0.0)
		for tick in range(380):
			world.step()
		var error: float = soldier.pos.distance_to(goal)
		print("Ally blocker: flat grid=%s, final gap=%.2fm" % [use_grid, error])
		_check(error < 0.45, "The soldier must go around a blocking ally before the squad sleeps")


func _test_two_ally_blockers() -> void:
	for rally in [false, true]:
		var world = BattleWorld.new()
		for lateral in [-0.4, 0.4]:
			world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(0.0, lateral), 0.0)
		var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-12.0, 0.0), 0.0)
		var soldier = world.soldiers[squad.soldier_ids[0]]
		var goal := Vector2(18.0, 0.0)
		world.issue_squad_move_order(squad.id, goal, 0.0, false, false, rally)
		var alternating_frames: int = 0
		var previous_side: int = 0
		for tick in range(510):
			world.step()
			var side: int = soldier.ally_bypass_side
			if side != 0 and previous_side != 0 and side != previous_side:
				alternating_frames += 1
			previous_side = side
		var gap: float = soldier.pos.distance_to(goal)
		print("Two allied blockers: rally=%s, final gap=%.2fm, bypass reversals=%d" % [rally, gap, alternating_frames])
		_check(gap < 0.8, "The soldier must go around a pair of allied blockers")
		_check(alternating_frames == 0, "An active bypass must retain its original side")


func _test_walkable_steep_slope() -> void:
	var world = BattleWorld.new()
	world.set_terrain(TerrainGenerator.create_slope_test_terrain(0.848))
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-14.0, 0.0), 0.0)
	var destination := Vector2(4.0, 0.0)
	world.issue_squad_move_order(squad.id, destination, 0.0)
	for tick in range(700):
		world.step()
	var soldier = world.soldiers[squad.soldier_ids[0]]
	_check(soldier.pos.distance_to(destination) < 0.45,
		"A slope already classified as walkable must also be walkable in the native movement kernel")


func _test_wading_against_current() -> void:
	var world = BattleWorld.new()
	var terrain: TerrainField = TerrainGenerator.create_slope_test_terrain(0.8)
	terrain.water_depth_grid.fill(1.4)
	terrain.water_flow_grid.fill(Vector2.LEFT)
	world.set_terrain(terrain)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-4.0, 0.0), 0.0)
	var goal := Vector2(1.0, 0.0)
	world.issue_squad_move_order(squad.id, goal, 0.0)
	var soldier = world.soldiers[squad.soldier_ids[0]]
	for tick in range(2400):
		world.step()
		if soldier.pos.distance_to(goal) < 0.45:
			break
	_check(soldier.pos.distance_to(goal) < 0.45,
		"Current must not cancel movement on a walkable submerged incline")


func _test_river_guide_without_connector() -> void:
	var world = BattleWorld.new()
	var terrain: TerrainField = TerrainGenerator.create_river_test_terrain(0.0, 7.0)
	for y in range(terrain.height):
		for x in range(terrain.width):
			var pos: Vector2 = terrain.grid_to_world(x, y)
			if pos.x > 0.0 and absf(pos.y) > 8.0:
				terrain.height_grid[y * terrain.width + x] = 3.0
	world.set_terrain(terrain)
	var origin := Vector2(-4.0, 16.0)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, origin, 0.0)
	var ford_start := Vector2(-18.0, 0.0)
	var goal := Vector2(18.0, 0.0)
	squad.anchor_pos = Vector2(8.0, 12.0)
	squad.path_start_pos = ford_start
	squad.target_pos = goal
	squad.path_waypoints = PackedVector2Array([goal])
	_check(not world._is_open_corridor_clear(origin, goal)
		and not world._is_open_corridor_clear(origin, squad.anchor_pos),
		"The test needs a steep riverbank separating the soldier from the planned route")
	var overlay = TacticalOverlayLayer.new()
	overlay.sync(world, {"selected_squad_ids": [squad.id]})
	var guide: PackedVector2Array = overlay._order_guides[squad.id]
	_check(guide.size() >= 2 and guide[0].is_equal_approx(ford_start) and guide[-1].is_equal_approx(goal),
		"The known ford route must stay visible while a connector from the soldier is unavailable")
	overlay.free()


func _test_streaming_riverbank_crossing() -> void:
	var world = BattleWorld.new()
	var terrain := TerrainField.new()
	terrain.setup_infinite_stream(WorldGen.new(303))
	world.is_infinite_world = true
	world.set_terrain(terrain)
	var start := Vector2(-102.4979, -83.57)
	var goal := Vector2(-62.0, -70.0)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, start, 0.0)
	var soldier = world.soldiers[squad.soldier_ids[0]]
	world.issue_squad_move_order(squad.id, goal, 0.0)
	for tick in range(1500):
		world.step()
		if soldier.pos.distance_to(goal) < 0.45:
			break
	_check(soldier.pos.distance_to(goal) < 0.45,
		"The soldier must reach the destination on the generated riverbank")


func _test_streaming_riverbank_recovery() -> void:
	var world = BattleWorld.new()
	var terrain := TerrainField.new()
	terrain.setup_infinite_stream(ObstructedRiverWorldGen.new())
	world.is_infinite_world = true
	world.set_terrain(terrain)
	var start := Vector2(-8.0, 0.0)
	var goal := Vector2(16.0, 0.0)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, start, 0.0)
	var soldier = world.soldiers[squad.soldier_ids[0]]
	world.issue_squad_move_order(squad.id, goal, 0.0)
	# Simulate a soldier separated from its formation on the other side of the cliff.
	squad.anchor_pos = goal
	squad.path_index = squad.path_waypoints.size()
	squad.use_flow_march = false
	squad.flow_field = null
	_check(not world._is_open_corridor_clear(start, goal), "The recovery fixture must block the direct route")
	var received_detour: bool = false
	for tick in range(1500):
		world.step()
		received_detour = received_detour or not soldier.detour_waypoints.is_empty()
		if soldier.pos.distance_to(goal) < 0.45:
			break
	_check(received_detour and soldier.pos.distance_to(goal) < 0.45,
		"The separated soldier must route around the riverbank cliff and rejoin the formation")


func _test_streaming_crossing_with_stragglers() -> void:
	var world = BattleWorld.new()
	var terrain := TerrainField.new()
	terrain.setup_infinite_stream(WorldGen.new(303))
	world.is_infinite_world = true
	world.set_terrain(terrain)
	world.morale_enabled = false
	var goal := Vector2(68.0, -45.0)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 20, Vector2(-115.0, -85.0), 0.0, 5, 1.5, 1.5)
	world.issue_squad_move_order(squad.id, goal, 0.0)
	var overlay = TacticalOverlayLayer.new()
	var missing_guide: bool = false
	for tick in range(5900):
		if tick % 15 == 0 and squad.path_index < squad.path_waypoints.size():
			missing_guide = missing_guide or overlay._build_order_guide(world, squad).size() < 2
		world.step()
	var arrived: int = 0
	for sid in squad.soldier_ids:
		if world.soldiers[sid].pos.distance_to(goal) <= 7.0:
			arrived += 1
	overlay.free()
	_check(not missing_guide, "The planned crossing must stay visible throughout the march")
	_check(arrived == squad.soldier_ids.size(), "Every soldier must reach the destination after the river crossing (%d arrived)" % arrived)


func _test_rally_anchor_clears_far_bank() -> void:
	var world = BattleWorld.new()
	var terrain := TerrainField.new()
	terrain.setup_infinite_stream(WorldGen.new(303))
	world.is_infinite_world = true
	world.set_terrain(terrain)
	world.morale_enabled = false
	var start := Vector2(-30.0, -62.0)
	var goal := Vector2(-103.0, -81.0)
	var facing: float = (goal - start).angle()
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 32, start, facing, 5, 1.5, 1.5)
	world.issue_squad_move_order(squad.id, goal, facing, false, false, true)
	for tick in range(4600):
		world.step()
		if squad.idle_sleep:
			break
	_check(squad.anchor_pos.distance_to(goal) <= 0.35 and squad.path_index == squad.path_waypoints.size(),
		"The rally anchor must clear the steep far bank and finish the order")
	for sid in squad.soldier_ids:
		_check(world.soldiers[sid].pos.distance_to(goal) <= 7.0,
			"Rally soldier %d must finish the reverse river crossing" % sid)


func _test_allies_continue_past_shared_detour_point() -> void:
	var world = BattleWorld.new()
	world.set_terrain(TerrainGenerator.create_slope_test_terrain(0.08))
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 2, Vector2(-12.0, 0.0), 0.0)
	world.issue_squad_move_order(squad.id, Vector2(12.0, 0.0), 0.0)
	for index in range(squad.soldier_ids.size()):
		var soldier = world.soldiers[squad.soldier_ids[index]]
		soldier.pos = Vector2(0.0, -0.4 if index == 0 else 0.4)
		soldier.detour_waypoints = PackedVector2Array([Vector2.ZERO, Vector2(7.0, 0.0)])
	world.step()
	for sid in squad.soldier_ids:
		_check(world.soldiers[sid].detour_index == 1,
			"Allies approaching a common bend must continue if both paths to the next waypoint are clear")


func _test_maze_order_keeps_reachable_goal() -> void:
	var world = BattleWorld.new()
	world.setup_sandbox_mode(1)
	var squad = world.squads[0]
	var goal := Vector2(52.0, -29.0)
	_check(world.nav_grid.are_same_region(squad.anchor_pos, goal), "The maze order must have a connected destination")
	world.issue_squad_move_order(squad.id, goal, 0.0, true, false, true)
	_check(squad.target_pos.distance_to(goal) <= 0.25,
		"A reachable maze order must keep the requested destination instead of ending at the cliff")


func _test_shift_waypoints(rally: bool) -> void:
	var world = BattleWorld.new()
	world.set_terrain(TerrainGenerator.create_slope_test_terrain(0.0))
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-40.0, -20.0), 0.0)
	var soldier = world.soldiers[squad.soldier_ids[0]]
	var corner := Vector2(0.0, 22.0)
	var finish := Vector2(35.0, -20.0)
	world.issue_squad_move_order(squad.id, corner, 0.0, false, false, rally)
	world.issue_squad_move_order(squad.id, finish, 0.0, false, true, rally)
	var closest_anchor: float = INF
	var closest_soldier: float = INF
	for tick in range(1350):
		world.step()
		closest_anchor = minf(closest_anchor, squad.anchor_pos.distance_to(corner))
		closest_soldier = minf(closest_soldier, soldier.pos.distance_to(corner))
	print("Shift order: rally=%s, closest to bend=%.2fm/%.2fm" % [rally, closest_anchor, closest_soldier])
	_check(closest_anchor < 2.0 and closest_soldier < 4.0, "Both the squad and its soldier must follow the queued bend")
	_check(soldier.pos.distance_to(finish) < 1.0, "The soldier must reach the final queued waypoint")


func _test_nearby_destinations() -> void:
	var world = BattleWorld.new()
	world.set_terrain(TerrainGenerator.create_slope_test_terrain(0.0))
	var first = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-28.0, 5.0), 0.0)
	var second = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-29.0, 2.0), 0.0)
	var first_goal := Vector2(14.0, 4.0)
	var second_goal := Vector2(14.0, 0.0)
	world.issue_squad_move_order(first.id, first_goal, 0.0)
	world.issue_squad_move_order(second.id, second_goal, 0.0)
	_check(first.target_pos.is_equal_approx(first_goal) and second.target_pos.is_equal_approx(second_goal),
		"Nearby move orders must not inherit another squad's exact destination")


func _test_deferred_order() -> void:
	var world = BattleWorld.new()
	var terrain := TerrainField.new()
	terrain.setup_infinite_stream(FlatWorldGen.new())
	world.is_infinite_world = true
	world.set_terrain(terrain)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2.ZERO, 0.0)
	var soldier = world.soldiers[squad.soldier_ids[0]]
	var distant := Vector2(228.0, 0.0)
	var following := Vector2(228.0, 52.0)
	world.issue_squad_move_order(squad.id, distant, 0.0)
	var first_leg: PackedVector2Array = squad.path_waypoints.duplicate()
	world.issue_squad_move_order(squad.id, following, 0.0, false, true)
	_check(squad.has_long_goal and squad.long_goal_pos.is_equal_approx(distant), "Appending must preserve the active long-range destination")
	_check(squad.path_waypoints == first_leg and squad.pending_move_orders.size() == 1,
		"An order beyond the navigation window must wait for the active leg")
	var closest: float = INF
	for tick in range(3000):
		world.step()
		closest = minf(closest, soldier.pos.distance_to(distant))
		if soldier.pos.distance_to(following) < 0.5:
			break
	print("Sliding window queue: first gap=%.2fm, final gap=%.2fm" % [
		closest, soldier.pos.distance_to(following),
	])
	_check(closest < 2.0, "The soldier must reach the first order across the sliding window")
	_check(squad.pending_move_orders.is_empty() and soldier.pos.distance_to(following) < 0.5,
		"The next order must run after the first instead of being discarded")


func _test_long_order_guide_crosses_river() -> void:
	var world = BattleWorld.new()
	var terrain := TerrainField.new()
	terrain.setup_infinite_stream(DistantRiverWorldGen.new())
	world.is_infinite_world = true
	world.set_terrain(terrain)
	var start := Vector2.ZERO
	var goal := Vector2(296.0, 0.0)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, start, 0.0)
	var soldier = world.soldiers[squad.soldier_ids[0]]
	var overlay = TacticalOverlayLayer.new()
	var selection := {"selected_squad_ids": [squad.id]}
	for rally in [false, true]:
		world.issue_squad_move_order(squad.id, goal, 0.0, false, false, rally)
		var leg_end: Vector2 = squad.target_pos
		_check(squad.has_long_goal and leg_end.x < 142.0 and terrain.is_deep_water(Vector2(150.0, 0.0)),
			"The first navigation leg must end before the river, with the destination beyond it")
		overlay.sync(world, selection)
		var guide: PackedVector2Array = overlay._order_guides[squad.id]
		_check(guide.size() >= 3 and guide[0].is_equal_approx(start) and guide[-2].is_equal_approx(leg_end) and guide[-1].is_equal_approx(goal),
			"The guide must connect the soldiers and the actual far-bank destination before they move")

		# A paused formation can finish the current leg before the streaming update schedules its next one.
		squad.path_index = squad.path_waypoints.size()
		squad.anchor_pos = leg_end
		soldier.pos = leg_end
		overlay.sync(world, selection)
		_check(overlay._order_guides[squad.id] == PackedVector2Array([leg_end, goal]),
			"The pending continuation must remain visible after the active leg ends")
		squad.path_index = 0
		squad.anchor_pos = start
		soldier.pos = start
	var continued_at_leg_end: bool = true
	var saw_planned_crossing: bool = false
	for tick in range(3600):
		world.step()
		if tick % 24 == 0:
			overlay.sync(world, selection)
			var guide: PackedVector2Array = overlay._order_guides[squad.id]
			if squad.has_long_goal:
				continued_at_leg_end = continued_at_leg_end and guide.size() >= 2 and guide[-2].is_equal_approx(squad.target_pos) and guide[-1].is_equal_approx(goal)
			if soldier.pos.x < 142.0 and squad.target_pos.x > 158.0:
				saw_planned_crossing = true
			if saw_planned_crossing and soldier.pos.x > 158.0:
				break
	_check(continued_at_leg_end and saw_planned_crossing and soldier.pos.x > 158.0,
		"As the navigation window advances, the planned route must replace the preview at the crossing")
	overlay.free()


func _test_guide_updates() -> void:
	var world = BattleWorld.new()
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2.ZERO, 0.0)
	var overlay = TacticalOverlayLayer.new()
	var selection := {"selected_squad_ids": [squad.id]}
	var finish := Vector2(20.0, 0.0)
	squad.target_pos = finish
	squad.path_waypoints = PackedVector2Array([Vector2(10.0, 8.0), finish])
	overlay.sync(world, selection)
	var before: int = overlay.redraw_count
	squad.path_waypoints = PackedVector2Array([Vector2(10.0, -8.0), finish])
	overlay.sync(world, selection)
	_check(overlay.redraw_count == before + 1, "Changing an intermediate waypoint must redraw the line")
	overlay.sync(world, selection)
	_check(overlay.redraw_count == before + 1, "The settled guide must not redraw again")
	overlay.free()


func _test_guide_tracks_lagging_soldier() -> void:
	var world = BattleWorld.new()
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2(-0.5, 0.0), 0.0)
	var soldier = world.soldiers[squad.soldier_ids[0]]
	var overlay = TacticalOverlayLayer.new()
	var selection := {"selected_squad_ids": [squad.id]}
	var goal := Vector2(18.0, 0.0)
	squad.target_pos = goal
	squad.anchor_pos = Vector2(11.5, 0.0)
	squad.path_waypoints = PackedVector2Array([goal])
	overlay.sync(world, selection)
	var guide: PackedVector2Array = overlay._order_guides[squad.id]
	_check(guide.size() >= 2 and guide[0].is_equal_approx(soldier.pos) and guide[-1].is_equal_approx(goal),
		"The order guide must run from the actual soldier position to the destination")

	squad.anchor_pos = goal
	squad.path_index = squad.path_waypoints.size()
	overlay.sync(world, selection)
	guide = overlay._order_guides[squad.id]
	_check(guide.size() >= 2 and guide[0].is_equal_approx(soldier.pos),
		"Anchor arrival must not hide the route while the soldier is still behind")
	var before: int = overlay.redraw_count
	soldier.pos = Vector2(4.0, 0.0)
	overlay.sync(world, selection)
	guide = overlay._order_guides[squad.id]
	_check(guide.size() >= 2 and guide[0].is_equal_approx(soldier.pos) and overlay.redraw_count == before + 1,
		"Soldier movement must update the guide with the anchor already stationary")

	soldier.pos = goal
	overlay.sync(world, selection)
	guide = overlay._order_guides[squad.id]
	_check(guide.is_empty(), "The guide must disappear after the soldier actually arrives")
	overlay.free()


func _test_guide_tracks_formation() -> void:
	var world = BattleWorld.new()
	var goal := Vector2(20.0, 0.0)
	var squad = world.spawn_squad(0, UnitDefs.INFANTRY, 5, Vector2.ZERO, 0.0)
	var overlay = TacticalOverlayLayer.new()
	var selection := {"selected_squad_ids": [squad.id]}
	squad.anchor_pos = Vector2(8.0, 0.0)
	squad.target_pos = goal
	squad.path_waypoints = PackedVector2Array([goal])
	overlay.sync(world, selection)
	var guide: PackedVector2Array = overlay._order_guides[squad.id]
	_check(guide.size() >= 2 and guide[0].is_equal_approx(world.get_squad_centroid(squad.id)),
		"A marching formation guide must begin at the center of its living soldiers")

	squad.anchor_pos = goal
	squad.path_index = squad.path_waypoints.size()
	for sid in squad.soldier_ids:
		var soldier = world.soldiers[sid]
		soldier.pos = goal + soldier.slot_offset
	var straggler = world.soldiers[squad.soldier_ids[2]]
	straggler.pos -= Vector2(4.0, 0.0)
	overlay.sync(world, selection)
	guide = overlay._order_guides[squad.id]
	_check(guide.size() >= 2 and guide[0].is_equal_approx(straggler.pos) and guide[-1].is_equal_approx(goal),
		"The guide must show the remaining soldier when the rest of the formation has arrived")
	overlay.free()


func _check(condition: bool, message: String) -> void:
	if not condition:
		_failures += 1
		printerr(message)
