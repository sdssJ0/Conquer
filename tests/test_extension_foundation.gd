extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Units = preload("res://src/data/unit_defs.gd")
const Layer = preload("res://src/render/entity_batch_layer.gd")
var failed := false

func check(ok: bool, label: String) -> void:
	if not ok:
		push_error(label)
		failed = true

func _initialize() -> void:
	var w = World.new()
	w.fog_of_war_enabled = false
	w.ai_enabled = false
	var short = Units.get_def(Units.ARCHER).duplicate()
	short.type = &"test_short"
	short.ranged_max = 12.0
	short.max_hp = 88.0
	short.ranged_damage = 11.0
	short.ranged_interval = 2.0
	check(Units.register_unit_resource(short), "register after world creation")
	check(Units.get_type_id(short.type) == 3 and Units.get_type_id(&"missing") == -1, "stable IDs")
	check(w.spawn_squad(0, &"unknown", 1, Vector2.ZERO, 0) == null and w.squads.is_empty(), "unknown type")
	var a = w.spawn_squad(0, short.type, 1, Vector2.ZERO, 0)
	var b = w.spawn_squad(1, Units.INFANTRY, 1, Vector2(24,0), PI)
	var s = w.soldiers[0]
	var kernel = w.cs_bridge.kernel
	var handle: int = s.native_handle
	check(kernel.UnitTypeCount == 4 and s.hp == 88, "native fourth type")
	check(kernel.SetTrainingScale(handle, Vector4(1,1.5,1,2)), "training")
	check(kernel.SetTimedScale(handle, "weather", Vector4(1,3,1,1), 10), "weather")
	check(kernel.SetTimedScale(handle, "weather", Vector4(1,2,1,1), 10), "refresh")
	check(kernel.SetTimedScale(handle, "leader", Vector4(1,2,1,1), 0.05), "stack")
	check(kernel.CombatScale(handle).y == 6, "unique sources")
	check(not kernel.SetTrainingScale(handle, Vector4.ZERO), "reject zero rate")
	w.Orders.attack(w,a,b.id)
	for i in 180:
		w.step()
		if not w.projectiles.is_empty():
			break
	check(s.pos.x > 10 and not w.projectiles.is_empty(), "short range approach")
	if not w.projectiles.is_empty():
		check(w.projectiles[0].damage == 33 and s.attack_cd == 1, "expiry and fire")
	check(kernel.RemoveTimedScale(handle,"weather") and kernel.CombatScale(handle).y == 1.5, "remove")
	check(kernel.CombatScale(w.soldiers[1].native_handle) == Vector4.ONE, "isolated")
	var layer := Layer.new()
	root.add_child(layer)
	layer.sync(w)
	check(layer.get_batch(Units.ARCHER).multimesh.visible_instance_count == 1, "ranged sprite")
	w.refresh_vision()
	w.reset()
	w.spawn_squad(0, short.type, 1, Vector2.ZERO, 0)
	check(not kernel.SetTrainingScale(handle,Vector4.ONE) and kernel.CombatScale(w.soldiers[0].native_handle) == Vector4.ONE, "reset")
	var q = World.new()
	q.fog_of_war_enabled = false
	q.ai_enabled = false
	var team = q.spawn_squad(0,Units.INFANTRY,1,Vector2.ZERO,0)
	var enemy = q.spawn_squad(1,Units.INFANTRY,1,Vector2(25,0),PI)
	q.issue_squad_move_order(team.id,Vector2(4,0),0)
	q.Orders.attack(q,team,enemy.id,true,false,Vector2(25,4))
	q.soldiers[1].pos = Vector2(28,1)
	enemy.anchor_pos = Vector2(28,1)
	enemy.target_pos = enemy.anchor_pos
	for i in 160:
		q.step()
		if team.attack_id == enemy.id:
			break
	check(team.attack_id == enemy.id and team.attack_offset == Vector2(0,4) and team.target_pos.distance_to(Vector2(28,5)) < 0.2, "queued moving flank")
	var duel = World.new()
	duel.fog_of_war_enabled = false
	duel.ai_enabled = false
	var attacker = duel.spawn_squad(0,Units.INFANTRY,1,Vector2.ZERO,0)
	duel.spawn_squad(1,Units.INFANTRY,1,Vector2(1,0),PI)
	var front = duel.soldiers[attacker.soldier_ids[0]]
	front.attack_cd = 0.0
	var opponent = duel.soldiers[1]
	var previous: float = opponent.hp
	var base = Units.get_def(Units.INFANTRY)
	duel.cs_bridge.kernel.SetTrainingScale(front.native_handle,Vector4(1.5,1,1,2))
	duel.step()
	check(is_equal_approx(previous - opponent.hp, base.melee_damage * 1.5), "melee scaling")
	check(is_equal_approx(front.attack_cd,base.attack_interval / 2.0), "melee cooldown")
	print("Extension foundation failed=",failed)
	quit(int(failed))
