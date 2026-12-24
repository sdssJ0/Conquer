extends SceneTree
const World = preload("res://src/sim/battle_world.gd")
const Controller = preload("res://src/ui/command_controller.gd")
const Units = preload("res://src/data/unit_defs.gd")
var errors := 0

func check(condition: bool, label: String):
	if not condition:
		printerr("FAIL ", label)
		errors += 1

func _initialize():
	var w = World.new()
	var controller = Controller.new()
	controller.world = w
	var a = w.spawn_squad(0, Units.INFANTRY, 1, Vector2.ZERO, 0)
	var b = w.spawn_squad(1, Units.INFANTRY, 1, Vector2(15,0), PI)
	w.refresh_vision()
	controller._issue_click(a, {"guide_enemy_id": b.id, "target_facing": 0.0}, b.anchor_pos)
	check(a.attack_id == b.id, "lock")
	w.soldiers[1].pos.x = 21
	b.anchor_pos.x = 21
	w.sim_time += 0.4
	w.Orders.step(w)
	check(a.target_pos.x > 19, "pursuit")
	w.soldiers[1].visibility_tier = 1
	w.Orders.step(w)
	check(a.attack_id == -1 and a.path_waypoints.is_empty() and a.target_pos == a.anchor_pos, "stop")
	w.fog_of_war_enabled = false
	w.soldiers[1].pos.x = 1
	b.anchor_pos.x = 1
	b.target_pos.x = 1
	for i in 2:
		controller._issue_click(a, {"target_facing": PI}, Vector2(-12,0))
	check(a.force_march, "force move")
	for i in 25:
		w.step()
	check(w.soldiers[0].pos.x < -1 and w.soldiers[0].engaged_target_id == -1, "leave melee")
	var other = w.spawn_squad(0, Units.INFANTRY, 12, Vector2(0,8), 0)
	var goals = controller._rally_goals([a.id, other.id], {"target_pos":Vector2(15,0), "target_facing":0.0})
	check(goals[a.id].distance_to(goals[other.id]) >= 6, "distinct arrival slots")
	for i in 180:
		w.step()
	check(not a.force_march, "force move finishes")
	controller.free()
	for distance in [2.0, 5.0, 23.0, 40.0]:
		var sim = World.new()
		sim.fog_of_war_enabled = false
		sim.spawn_squad(0, Units.ARCHER, 1, Vector2.ZERO, 0)
		sim.spawn_squad(1, Units.INFANTRY, 1, Vector2(distance,0), PI)
		sim.soldiers[0].attack_cd = 0.0
		sim.step()
		check((sim.soldiers[0].last_ranged_fire_time >= 0) == (distance < 36), "range " + str(distance))
		if distance <= 5:
			var hp = sim.soldiers[1].hp
			for i in 8:
				sim.step()
			check(sim.soldiers[1].hp < hp, "near impact " + str(distance))
	var test = World.new()
	test.spawn_squad(0, Units.ARCHER, 1, Vector2.ZERO, 0)
	test.spawn_squad(1, Units.INFANTRY, 1, Vector2(6,0), 0)
	test.spawn_squad(1, Units.INFANTRY, 1, Vector2(21,0), 0)
	test.refresh_vision()
	test.soldiers[1].visibility_tier = 0
	test.soldiers[0].attack_cd = 0.0
	test.step()
	check(not test.projectiles.is_empty() and test.projectiles[0].target_pos.x > 15, "skip hidden nearest")
	var overlay = preload("res://src/render/tactical_overlay_layer.gd").new()
	overlay.sync(test, {"selected_squad_ids":[0]})
	check(overlay._archer_centers.size() == 1, "selected archer range")
	overlay.sync(test, {"selected_squad_ids":[]})
	check(overlay._archer_centers.is_empty(), "clear range on deselect")
	overlay.free()
	var queued = World.new()
	queued.fog_of_war_enabled = false
	var player = queued.spawn_squad(0, Units.INFANTRY, 1, Vector2.ZERO, 0)
	var target = queued.spawn_squad(1, Units.INFANTRY, 1, Vector2(18,0), PI)
	queued.Orders.attack(queued, player, target.id)
	queued.issue_squad_move_order(player.id, Vector2(-10,0), PI, false, true, true)
	check(player.attack_id == target.id and player.pending_move_orders.size() == 1, "shift behind attack")
	queued.soldiers[1].alive = false
	queued.step()
	check(player.attack_id < 0 and player.target_pos.x < -8, "resume shift after target dies")
	var red = World.new()
	red.ai_enabled = true
	red.spawn_squad(0, Units.INFANTRY, 1, Vector2(20,0), PI)
	var scout = red.spawn_squad(1, Units.ARCHER, 1, Vector2.ZERO, 0)
	var remote = red.spawn_squad(1, Units.ARCHER, 1, Vector2(-52,0), PI)
	red.step()
	check(scout.ai_target == 0 and remote.ai_target == -1, "local sight")
	red.soldiers[0].pos = Vector2(-30,0)
	red.squad_system._scan_contacts(red, [scout,remote])
	check(scout.ai_target == -1 and scout.ai_last_seen.x > 15, "no live hidden position")
	var field = World.new()
	field.ai_enabled = true
	field.fog_of_war_enabled = false
	var guard = field.spawn_squad(1, Units.INFANTRY, 1, Vector2.ZERO, 0)
	guard.patrol = true
	field.step()
	check(guard.ai_state == &"patrol", "patrol")
	field.spawn_squad(0, Units.INFANTRY, 9, Vector2(12,0), PI)
	field.sim_time = 10
	field.tick_count = 12
	field.step()
	check(guard.ai_state == &"regroup" and guard.force_march, "regroup when outnumbered")
	print("Field orders failures ", errors)
	quit(int(errors > 0))
