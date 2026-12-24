extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Terrain = preload("res://src/sim/terrain_generator.gd")
const View = preload("res://src/render/battlefield_view.gd")
const Atlas = preload("res://src/render/eco_atlas.gd")

var failures: int = 0


func _initialize() -> void:
	call_deferred("_run")


func _run() -> void:
	var world = World.new(42)
	world.set_terrain(Terrain.create_river_test_terrain(0.0, 9.0))
	world.fog_of_war_enabled = false
	world.ai_enabled = false
	var view = View.new()
	root.add_child(view)
	view.sync(world)
	var env = view.environment
	env.arrow_remain_probability = 1.0
	_check(Atlas.frames.size() == 8, "Only rocks, birds and smoke should be loaded")
	_check(Atlas.texture.get_height() == 1020, "The grass row must be excluded from the runtime texture")
	for frame in Atlas.frames:
		_check(Rect2(Vector2.ZERO, Atlas.texture.get_size()).encloses(frame.region), "Atlas frame outside texture")
	_check(Atlas.texture.get_image().has_mipmaps(), "The ecological sheet needs mipmaps")
	_check(env.tracks.multimesh.instance_count == 2048 and env.arrows.multimesh.instance_count == 768
		and env.birds.multimesh.instance_count == 32, "Wrong pool capacities")
	var rider = World.Soldier.new()
	for y: float in [-23.0, -6.0, 0.0, 24.0]:
		for x: float in [-4.0, -1.0, 0.0, 3.0, 5.05]:
			rider.pos = Vector2(x, y)
			world.track_vfx_requested.emit(rider, Vector2.RIGHT, 0)
			world.arrow_environment_event.emit(rider.pos, Vector2.RIGHT, true, false)
	_check(env.tracks.cursor == 0 and env.arrows.cursor == 0, "Wet cells and shoreline must reject both stamps")
	rider.pos = Vector2(14.0, 0.0)
	world.track_vfx_requested.emit(rider, Vector2.RIGHT, 0)
	world.arrow_environment_event.emit(rider.pos, Vector2.RIGHT, true, false)
	_check(env.tracks.cursor == 1 and env.arrows.cursor == 1, "Both dry stamps must be created")
	world.spawn_projectile(Vector2(18.0, 0.0), Vector2(12.0, 0.0), Vector2.LEFT * 60.0, 0, -1, 1.0, 0.1)
	world.combat_system.step_projectiles_cs(world, 0.12, world.cs_bridge.kernel)
	_check(env.arrows.cursor == 2 and world.projectiles.is_empty(),
		"The normal flight completion must stamp the dry arrow")

	world.terrain.set_forest_rect(Rect2(-28.0, -13.0, 12.0, 18.0))
	var startle := Vector2(-28.0, -3.0)
	for i in range(12):
		world.arrow_environment_event.emit(startle, Vector2.RIGHT, false, false)
	_check(env.birds.cursor >= 3 and env.birds.cursor <= 5 and env.bird_shadows.cursor == env.birds.cursor,
		"Volley should release one flock and matching shadows during cooldown")
	world.fortresses.create_rectangular_fortress(Vector2(36.0, -22.0), 24.0, 20.0, 0.0, 1, &"east")
	view.sync(world, null, null, Vector2.ZERO, Vector2(80.0, 48.0), 1.0, false, false, 0.2)
	var stamps: int = env.smoke.cursor
	_check(stamps > 0, "A visible fortress must emit smoke")
	for i in range(5):
		view.sync(world, null, null, Vector2.ZERO, Vector2(80.0, 48.0), 1.0, true, false, 0.2)
	_check(env.smoke.cursor == stamps, "No smoke should advance during paused frames")
	env.sync(world, 49.0, Rect2(-80.0, -48.0, 160.0, 96.0))
	_check(env.arrows.multimesh.visible_instance_count == 0 and env.tracks.multimesh.visible_instance_count == 0
		and env.birds.multimesh.visible_instance_count == 0, "Stamps and birds must expire")
	view.free()
	print("Battlefield environment: ", failures, " failures")
	quit(1 if failures > 0 else 0)


func _check(result: bool, detail: String) -> void:
	if not result:
		failures += 1
		printerr(detail)
