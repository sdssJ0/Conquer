extends SceneTree

const BattleWorld = preload("res://src/sim/battle_world.gd")
const TerrainGenerator = preload("res://src/sim/terrain_generator.gd")
const BattleVFX = preload("res://src/render/battle_vfx.gd")
const CombatVFX = preload("res://src/render/combat_vfx.gd")

var _failures: int = 0


func _initialize() -> void:
	call_deferred("_run")


func _check(condition: bool, description: String) -> void:
	if not condition:
		_failures += 1
		printerr(description)


func _run() -> void:
	var world = BattleWorld.new(42)
	world.fog_of_war_enabled = false
	world.set_terrain(TerrainGenerator.create_river_test_terrain(0.0, 9.0))
	var vfx = BattleVFX.new()
	root.add_child(vfx)
	var combat = CombatVFX.new()
	root.add_child(combat)
	combat.slash_emit_prob = 1.0
	vfx.sync(world, 0.0, Rect2())
	_check(vfx.get_child_count() == 3 and vfx.ground.multimesh.instance_count == 2048
		and vfx.river.multimesh.instance_count == 480 and vfx.march.multimesh.instance_count == 1800,
		"Expected exactly three permanent fixed-size MultiMesh pools")

	var dry = BattleWorld.Soldier.new()
	dry.pos = Vector2(-12.0, 0.0)
	world.combat_system._apply_damage(world, null, dry, 10.0, Vector2.RIGHT)
	_check(vfx.ground.cursor == 0, "A light hit must leave no ground stain")
	world.combat_system._apply_damage(world, null, dry, 30.0, Vector2.RIGHT)
	_check(vfx.ground.cursor == 1, "A heavy hit should leave one ground stain")
	if DisplayServer.get_name() != "headless":
		var stain: Color = vfx.ground.multimesh.get_instance_custom_data(0)
		_check(stain.g >= 14.0 and stain.g <= 19.0, "Ground stain life is measured in simulation seconds")
	world.combat_system._apply_damage(world, null, dry, 60.0, Vector2.RIGHT)
	_check(vfx.ground.cursor >= 3, "A death should also leave directional spatter")

	var wet = BattleWorld.Soldier.new()
	wet.pos = Vector2.ZERO
	wet.type = &"cavalry"
	wet.charge_level = 1.0
	wet.march_vfx_dist = 1.7
	world.march_vfx_requested.emit(world, wet, Vector2.RIGHT)
	_check(vfx.march.cursor == 1, "Wading cavalry must emit one effect per stride")
	if DisplayServer.get_name() != "headless":
		_check(vfx.march.multimesh.get_instance_custom_data(0).a >= 1.0,
			"Water ripple must take precedence over cavalry charge dust")
	var before_ground: int = vfx.ground.cursor
	world.bleed_vfx_requested.emit(world, wet, Vector2.DOWN, true)
	var single: int = vfx._active_count
	for i in range(6):
		world.bleed_vfx_requested.emit(world, wet, Vector2.DOWN, true)
	_check(before_ground == vfx.ground.cursor and single == 3 and vfx._active_count > 7 * single,
		"Only river slots should spawn in water, and concentrated bleeding should produce more packets")
	var first_pos: Vector2 = vfx._river_pos[0]
	for i in range(1, 91):
		vfx.sync(world, i / 60.0, Rect2())
	var moved: Vector2 = vfx._river_pos[0]
	_check(moved.y > first_pos.y + 0.5, "River pigment should advect downstream")
	for i in range(15):
		vfx.sync(world, 1.5, Rect2())
	_check(vfx._river_pos[0] == moved and is_equal_approx(vfx._clock, 1.5),
		"Repeated paused frames must leave river motion and shader age frozen")
	vfx.sync(world, 26.0, Rect2())
	_check(vfx._active_count == 0 and vfx.ground.multimesh.visible_instance_count == 0
		and vfx.river.multimesh.visible_instance_count == 0 and vfx.march.multimesh.visible_instance_count == 0,
		"Expired effects must clear every batch")

	world.reset(42)
	world.fog_of_war_enabled = false
	vfx.sync(world, 0.0, Rect2())
	var blue = world.spawn_squad(0, &"infantry", 1, Vector2.ZERO, 0.0, 1, 1.5, 1.5)
	var red = world.spawn_squad(1, &"infantry", 1, Vector2(0.95, 0.0), PI, 1, 1.5, 1.5)
	_check(blue != null and red != null, "Expected melee test squads")
	combat.sync(world, 0.0, Rect2())
	combat.slash_emit_prob = 0.0
	world.soldiers[1].hp = 1.0
	for i in range(10):
		world.step()
	_check(not world.soldiers[1].alive and vfx.ground.cursor >= 2,
		"C# melee death must deliver the actual combat event to the renderer")
	_check(combat.kinetic.cursor >= 8 and world.soldiers[1].melee_hit_shield,
		"A fatal frontal hit must emit its blade and a shield burst even at zero slash probability")
	combat.slash_emit_prob = 1.0
	combat.sync(world, world.sim_time, Rect2())
	var before_charge: int = combat.kinetic.cursor
	for i in range(6):
		combat.report_charge_contact(blue.id, Vector2(i * 0.1, 0.0), Vector2.RIGHT)
	combat.sync(world, world.sim_time + 0.04, Rect2())
	_check(combat.kinetic.cursor == before_charge, "Charge should wait for the contact collection window")
	combat.sync(world, world.sim_time + 0.06, Rect2())
	_check(combat.kinetic.cursor >= before_charge + 6 and combat.kinetic.cursor <= before_charge + 8,
		"Six same-squad charges must emit two arcs and one set of radiating flecks")
	var before_slashes: int = combat.kinetic.cursor
	for i in range(4):
		var point := Vector2(11.0, -7.0)
		combat.emit_melee_slash(point, point, Vector2.RIGHT)
	_check(combat.kinetic.cursor == before_slashes + 4,
		"One 3 m cell must allow at most two blade-and-star pairs per cooldown window")
	_check(combat.kinetic.multimesh.instance_count == 2560, "Wrong kinetic pool capacity")
	_check_melee_push(&"infantry", PI, true, 1.0)
	_check_melee_push(&"infantry", 0.0, false, 2.6)
	_check_melee_push(&"archer", PI, false, 2.6)
	_check_blocked_knockback(false)
	_check_blocked_knockback(true)
	combat.free()
	vfx.free()
	_check_main_clock()
	print("Battle VFX regressions: %d failures" % _failures)
	quit(1 if _failures > 0 else 0)


func _check_melee_push(unit_type: StringName, facing: float, shield: bool, speed: float) -> void:
	var world = BattleWorld.new(42)
	world.ai_enabled = false
	world.fog_of_war_enabled = false
	world.spawn_squad(0, &"infantry", 1, Vector2.ZERO, 0.0)
	world.spawn_squad(1, unit_type, 1, Vector2(0.95, 0.0), facing)
	var target = world.soldiers[1]
	target.attack_cd = 10.0
	var combat = CombatVFX.new()
	root.add_child(combat)
	combat.slash_emit_prob = 1.0
	combat.sync(world, 0.0, Rect2())
	world.step()
	_check(target.melee_hit_at == world.sim_time and target.melee_hit_shield == shield,
		"Wrong shield classification for %s facing %.2f" % [unit_type, facing])
	_check(is_equal_approx(target.knockback_vel.length(), speed),
		"Wrong initial melee knockback for %s facing %.2f" % [unit_type, facing])
	if shield:
		_check(combat.kinetic.cursor >= 8 and combat.kinetic.cursor <= 11,
			"A frontal shield must emit one blade, one large star and 6–9 needles")
	else:
		_check(combat.kinetic.cursor == 2, "An open hit must emit only one blade and one contact star")
	combat.free()


func _check_blocked_knockback(at_wall: bool) -> void:
	var world = BattleWorld.new(42)
	world.ai_enabled = false
	var start := Vector2(-5.8, 24.0)
	if at_wall:
		world.fortresses.create_rectangular_fortress(Vector2(24.0, 0.0), 42.0, 34.0, 0.0, 1, &"west")
		start = Vector2(-1.0, 8.0)
	else:
		world.set_terrain(TerrainGenerator.create_river_test_terrain(0.0, 9.0))
	# Place the target one short step from the water depth threshold or wall footprint.
	var boundary_found: bool = false
	for i in range(300):
		var next: Vector2 = start + Vector2(0.02, 0.0)
		if world.fortresses.is_on_wall_top(next) if at_wall else world.terrain.is_deep_water(next):
			boundary_found = true
			break
		start = next
	_check(boundary_found, "Knockback fixture must reach the wall or deep-water boundary")
	if not boundary_found:
		return
	world.spawn_squad(0, &"archer", 1, start, 0.0)
	var soldier = world.soldiers[0]
	soldier.knockback_vel = Vector2(6.0, 0.0)
	for i in range(12):
		world.step()
		var blocked: bool = world.fortresses.is_on_wall_top(soldier.pos) if at_wall else (
			world.terrain.is_deep_water(soldier.pos))
		_check(not blocked, "Knockback must stay outside the %s" % ("wall" if at_wall else "deep water"))
	_check(soldier.knockback_vel.length() < 0.2, "Blocked knockback must dissipate instead of accumulating")


func _check_main_clock() -> void:
	var main = preload("res://scenes/main.tscn").instantiate()
	main.map_mode = main.MapMode.FLAT_SANDBOX
	root.add_child(main)
	main.set_process(false)
	main.world.ai_enabled = false
	for scale_value: float in [0.5, 1.0, 2.0, 0.0, 1.0]:
		main._on_speed_selected(scale_value)
		var before: float = main.battlefield_view.battle_vfx._clock
		for i in range(19):
			main._process(1.0 / 120.0)
		var elapsed: float = main.battlefield_view.battle_vfx._clock - before
		_check(absf(elapsed - 19.0 * scale_value / 120.0) < 0.0001,
			"Main scene VFX clock drifted at %.1fx (%.5fs elapsed)" % [scale_value, elapsed])
	main.free()
