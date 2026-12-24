extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const FortressSystem = preload("res://src/sim/fortress_system.gd")

var failed := false

func check(ok: bool, msg: String) -> void:
	if not ok:
		push_error("FAIL: " + msg)
		failed = true

func _initialize() -> void:
	call_deferred("_run")

func _run() -> void:
	# Use the starter polygonal fortress from infinite world (same octagonal wall + gatehouse + inner ramps as screenshot!).
	var w := World.new(42)
	w.setup_infinite_world_demo(303, 42, true)
	w.ai_enabled = false
	w.fog_of_war_enabled = false

	# Find the nearest non-camp fortress with an intact gate and inner ramps.
	var fort = null
	var gate = null
	for f in w.fortresses.fortresses:
		if f.is_camp:
			continue
		for sid in f.wall_segment_ids:
			var seg = w.fortresses.wall_segments[sid]
			if seg.kind == FortressSystem.KIND_GATE and not seg.is_breached:
				fort = f
				gate = seg
				break
		if fort != null:
			break
	check(fort != null and gate != null, "Could not find a fortress with an intact gate")
	if fort == null or gate == null:
		quit(1)
		return

	# Clear existing demo squads so we test pure unobstructed wall traversal.
	w.soldiers.clear()
	w.squads.clear()
	w.squad_by_id.clear()
	w.cs_bridge.clear()
	w.ensure_nav_grid_covers_order(fort.keep_pos - Vector2(30, 30), fort.keep_pos + Vector2(30, 30))

	# 1) Intact gatehouse must be walkable on top (is_on_wall_top == true).
	check(w.fortresses.is_on_wall_top(gate.center), "Intact gatehouse center must be walkable wall-top")

	# 2) Find two intact wall/tower points on opposite sides of the intact gatehouse.
	var dir_along: Vector2 = gate.outward_normal.orthogonal()
	var side_a: Vector2 = gate.center - dir_along * (gate.half_length + 4.5)
	var side_b: Vector2 = gate.center + dir_along * (gate.half_length + 4.5)
	check(w.fortresses.is_on_wall_top(side_a) and w.fortresses.is_on_wall_top(side_b),
		"Wall/tower points flanking gate must be on wall-top")

	# Verify NavGrid connects side_a <-> side_b across the intact gatehouse on the wall-top!
	var nav_path: PackedVector2Array = w.nav_grid.find_path(side_a, side_b, false, true)
	print("1) Wall-top path across intact gatehouse: nodes=%d same_region=%s" % [
		nav_path.size(), str(w.nav_grid.are_same_region(side_a, side_b))
	])
	check(not nav_path.is_empty(), "NavGrid failed to find wall-top path across intact gatehouse!")

	# 3) Actually march 12 Blue soldiers on the wall-top across the intact gatehouse from side_a to side_b!
	var sq_blue = w.spawn_squad(0, &"infantry", 12, side_a, dir_along.angle(), 3, 1.1, 1.1)
	w.issue_squad_move_order(sq_blue.id, side_b, dir_along.angle())
	print("   Blue order: anchor=", sq_blue.anchor_pos, " target=", sq_blue.target_pos, " wps=", sq_blue.path_waypoints, " siege=", sq_blue.siege_target_wall_id, " route_failed=", sq_blue.route_failed)
	for _t in range(260):
		w.step()
	print("   Blue after 260: anchor=", sq_blue.anchor_pos, " s0=", w.soldiers[sq_blue.soldier_ids[0]].pos, " side_b=", side_b)
	var crossed_blue := 0
	for sid in sq_blue.soldier_ids:
		if w.soldiers[sid].pos.distance_to(side_b) < 7.5 and w.fortresses.is_on_wall_top(w.soldiers[sid].pos):
			crossed_blue += 1
	print("2) Blue wall-top crossing intact gatehouse: arrived=%d/12" % crossed_blue)
	check(crossed_blue >= 10, "Blue soldiers stuck crossing intact gatehouse (%d/12)" % crossed_blue)

	# 4) Clear Blue so Red isn't fighting Blue at side_b, then verify Red AI soldiers cross intact gatehouse in reverse!
	w.soldiers.clear()
	w.squads.clear()
	w.squad_by_id.clear()
	w.cs_bridge.clear()
	var sq_red = w.spawn_squad(1, &"infantry", 8, side_b, (-dir_along).angle(), 2, 1.1, 1.1)
	w.issue_squad_move_order(sq_red.id, side_a, (-dir_along).angle())
	for _t in range(260):
		w.step()
	var crossed_red := 0
	for sid in sq_red.soldier_ids:
		if w.soldiers[sid].pos.distance_to(side_a) < 7.5 and w.fortresses.is_on_wall_top(w.soldiers[sid].pos):
			crossed_red += 1
	print("3) Red wall-top crossing intact gatehouse: arrived=%d/8" % crossed_red)
	check(crossed_red >= 6, "Red soldiers stuck crossing intact gatehouse (%d/8)" % crossed_red)

	# 5) Test climbing UP an inner ramp from the courtyard onto a slanted wall and marching all the way to the gatehouse top!
	if not fort.ramp_ids.is_empty():
		w.soldiers.clear()
		w.squads.clear()
		w.squad_by_id.clear()
		w.cs_bridge.clear()
		var r = w.fortresses.ramps[fort.ramp_ids[0]]
		var r_dir: Vector2 = (r.end_pos - r.start_pos).normalized()
		var ramp_base: Vector2 = r.start_pos - r_dir * 2.5
		var sq_climb = w.spawn_squad(0, &"infantry", 12, ramp_base, r_dir.angle(), 3, 1.2, 1.2)
		w.issue_squad_move_order(sq_climb.id, side_b, dir_along.angle(), true)
		for _t in range(520):
			w.step()
		var climbed_to_gate := 0
		for sid in sq_climb.soldier_ids:
			var sp: Vector2 = w.soldiers[sid].pos
			if w.fortresses.is_on_wall_top(sp) and sp.distance_to(side_b) < 10.0:
				climbed_to_gate += 1
			else:
				print("   straggler sid=%d pos=%s on_wall=%s dist=%.1f" % [sid, str(sp), str(w.fortresses.is_on_wall_top(sp)), sp.distance_to(side_b)])
		print("4) Climb inner ramp -> slanted wall -> intact gatehouse -> far wall: arrived=%d/12" % climbed_to_gate)
		check(climbed_to_gate >= 10, "Soldiers got stuck climbing ramp or walking slanted wall to gatehouse (%d/12)" % climbed_to_gate)

	# 6) Ground-level attacker STILL cannot step through intact gate from outside ground!
	var outside_gnd: Vector2 = gate.center + gate.outward_normal * (gate.half_thickness + 2.5)
	var can_walk_through: bool = w.can_step_between(outside_gnd, gate.center, false, 0)
	print("5) Ground attacker step into intact gate blocked=%s" % str(not can_walk_through))
	check(not can_walk_through, "Ground attacker must NOT walk through an intact gate from ground level!")

	if not failed:
		print("PASS: test_wall_gatehouse_traversal")
	quit(int(failed))
