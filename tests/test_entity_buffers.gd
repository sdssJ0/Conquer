extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Layer = preload("res://src/render/entity_batch_layer.gd")
const RC = preload("res://src/render/render_constants.gd")
const Registry = preload("res://src/render/sprite_registry.gd")
var failures := 0


func check(condition: bool, label: String) -> void:
	if not condition:
		failures += 1
		push_error(label)


func _initialize() -> void:
	var w := World.new(42)
	w.fog_of_war_enabled = false
	var layer := Layer.new()
	root.add_child(layer)
	var sq = w.spawn_squad(0, &"infantry", 1, Vector2(3, 4), PI / 2, 1)
	var s = w.soldiers[0]
	var px := RC.PIXELS_PER_METER
	layer.sync(w)
	var units := layer.get_batch(&"infantry").multimesh
	var data: PackedFloat32Array = layer._buffers.InspectBatch(units)
	check(is_zero_approx(data[0]) and data[1] < -0.96 and data[4] > 0.96, "rotation")
	check(data[3] == px * 3 and data[7] == px * 4, "native position")
	check(int(data[14]) & 1024 != 0, "idle pose")
	s.pos = Vector2(7, 5)
	s.hp = s.max_hp * 0.5
	s.melee_hit_shield = true
	s.melee_hit_at = 0.25
	w.spawn_projectile(Vector2.ZERO, Vector2(10, 0), Vector2.RIGHT, 0, 0, 1, 1)
	w.tick_count += 1
	layer.sync(w, null, false, Rect2(), w.sim_time + 0.5)
	data = layer._buffers.InspectBatch(units)
	check(data[3] == 7 * px and data[7] == 5 * px, "pending edit")
	check(data[13] == 0.25 and int(data[14]) & (1 << 21) != 0, "shield pose")
	var bars := layer.get_batch(Registry.KEY_HP_BAR).multimesh
	data = layer._buffers.InspectBatch(bars)
	check(bars.visible_instance_count == 2 and data[12] == data[0] * 0.5, "half health")
	check(data[3] - data[0] / 2 == data[15] - data[12] / 2, "left aligned")
	var arrows := layer.get_batch(Registry.KEY_ARROW).multimesh
	data = layer._buffers.InspectBatch(arrows)
	check(data[14] == 4 and data[30] == 3 and data[12] == 0.5, "shadow first")
	check(data[3] == 5 * px and data[19] == data[3] and data[23] < data[7], "arc midpoint")
	w.projectiles.clear()
	s.hp = s.max_hp
	sq.idle_sleep = true
	for i in 2:
		w.tick_count += 1
		layer.sync(w)
	check(layer.skipped_resting_instances == 1, "stable sleeping slot")
	check(bars.visible_instance_count == 0 and arrows.visible_instance_count == 0, "empty batches")
	w.spawn_squad(0, &"infantry", 70, Vector2(10, 10), 0, 7)
	layer.sync(w)
	data = layer._buffers.InspectBatch(units)
	check(units.visible_instance_count == 71 and data[3] == 7 * px, "growth retains sleepers")
	check(units.custom_aabb.has_volume() and units.custom_aabb.has_point(Vector3(10 * px, 10 * px, 0.0)), "custom_aabb covers grown batch")
	layer.sync(w, null, true, Rect2(100, 100, 10, 10))
	check(units.visible_instance_count == 0, "culled")
	var enemy = w.spawn_squad(1, &"archer", 1, Vector2(30, 30), 0, 1)
	layer.sync(w)
	w._archive_field_encounter(Vector2i(2, 2), enemy)
	w.spawn_squad(1, &"archer", 1, Vector2(40, 30), 0, 1)
	layer.sync(w, null, true)
	data = layer._buffers.InspectBatch(layer.get_batch(&"archer").multimesh)
	check(data[3] == 40 * px, "paused replacement in same slot")
	var archer = w.soldiers[w.squads.back().soldier_ids[0]]
	var batch: MultiMesh = layer.get_batch(&"archer").multimesh
	w.fog_of_war_enabled = true
	for tier in [1, 2, 3, 2]:
		archer.visibility_tier = tier
		layer.sync(w, null, true)
		check(batch.visible_instance_count == int(tier == 3), "paused visibility change")
	w.fog_of_war_enabled = false
	layer.sync(w, null, true)
	check(batch.visible_instance_count == 1, "fog disabled restores archer")
	print("Entity buffer failures ", failures)
	quit(1 if failures else 0)
