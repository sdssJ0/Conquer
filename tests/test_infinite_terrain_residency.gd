extends SceneTree

## Moves the full starting army through distant checkpoints on actual generated terrain.

const BattleWorld = preload("res://src/sim/battle_world.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const CHUNK_BYTES: int = TerrainField.CHUNK_GRID_N * TerrainField.CHUNK_GRID_N * 16
const LEGS: int = 40
const LEG: Vector2 = Vector2(352.0, -192.0)

var _failures: int = 0


func _initialize() -> void:
	var campaign: bool = OS.get_cmdline_user_args().has("--campaign")
	var legs: int = 20 if campaign else LEGS
	var world = BattleWorld.new()
	world.setup_infinite_world_demo(303, 42, campaign)
	world.ai_enabled = false
	var kernel = world.cs_bridge.kernel
	if kernel == null:
		printerr("The terrain residency test requires Godot .NET")
		quit(1)
		return

	var starting_gate = null
	var starting_gate_hp: float = 0.0
	if campaign:
		for wall in world.fortresses.wall_segments:
			if wall.kind == &"gate" and wall.faction == 1:
				starting_gate = wall
				starting_gate_hp = wall.hp * 0.5
				wall.hp = starting_gate_hp
				break
		_check(starting_gate != null, "The campaign fixture needs a starting enemy gate")

	var starting_sample := Vector2(17.0, 9.0)
	var starting_height: float = kernel.SampleEffectiveHeight(starting_sample)
	var initial_static_bytes: int = OS.get_static_memory_usage()
	var peak_chunks: int = 0
	var peak_gd_chunks: int = 0
	var peak_squads: int = 0
	for i in range(1, legs + 1):
		_move_army(world, LEG)
		world.update_infinite_streaming()
		for tick in range(6):
			world.step()
		var coord: Vector2i = TerrainField.world_to_chunk_coord(world.squads[0].anchor_pos)
		_check(kernel.HasTerrainChunk(coord.x, coord.y), "Active squad has no native terrain")
		_check(kernel.GetTerrainChunkCount() <= 36, "Separated checkpoints accumulated in the C# cache")
		peak_chunks = maxi(peak_chunks, kernel.GetTerrainChunkCount())
		peak_gd_chunks = maxi(peak_gd_chunks, world.terrain.chunks.size())
		peak_squads = maxi(peak_squads, world.squads.size())
		_check(world.cs_bridge._in_sq_ints.size() == world.squads.size() * 5, # id, siege, trail start/count, attack target
			"Native input still reserves slots for retired squads")
		if i % 5 == 0:
			print("checkpoint=%d distance_m=%.0f cs_chunks=%d gd_chunks=%d squads=%d forts=%d godot_static_mib=%.1f" % [
				i, i * LEG.length(), kernel.GetTerrainChunkCount(), world.terrain.chunks.size(), world.squads.size(), world.fortresses.fortresses.size(),
				float(OS.get_static_memory_usage()) / 1048576.0,
			])

	_check(not kernel.HasTerrainChunk(0, 0), "The distant starting chunk was not evicted")
	_check(peak_gd_chunks <= TerrainField.MAX_CACHED_CHUNKS, "GDScript terrain exceeded its configured cap")

	var camera_chunk := Vector2i(800, 800)
	world.terrain.get_or_generate_chunk(camera_chunk)
	world.cs_bridge.sync_environment(world)
	_check(not kernel.HasTerrainChunk(camera_chunk.x, camera_chunk.y), "A render-only chunk was mirrored into C#")

	var straggler = world.soldiers[world.squads[0].soldier_ids[0]]
	straggler.pos += Vector2(-600.0, 0.0)
	world.cs_bridge.sync_environment(world)
	var straggler_chunk: Vector2i = TerrainField.world_to_chunk_coord(straggler.pos)
	_check(kernel.HasTerrainChunk(straggler_chunk.x, straggler_chunk.y), "Straggler outside the nav window lost its terrain")
	_check(is_equal_approx(kernel.SampleEffectiveHeight(straggler.pos), world.get_effective_height(straggler.pos)),
		"Straggler native height disagrees with generated terrain")
	straggler.pos += Vector2(600.0, 0.0)

	_move_army(world, -LEG * legs)
	world.update_infinite_streaming()
	world.cs_bridge.sync_environment(world)
	_check(kernel.HasTerrainChunk(0, 0), "Returning to the start did not reload its native terrain")
	_check(is_equal_approx(kernel.SampleEffectiveHeight(starting_sample), starting_height),
		"Regenerated terrain changed after revisiting the start")
	_check(not kernel.HasTerrainChunk(straggler_chunk.x, straggler_chunk.y), "Moved straggler left a stale native chunk")

	if starting_gate != null:
		var restored_gate = world.fortresses.get_wall(starting_gate.id)
		_check(restored_gate != null and is_equal_approx(restored_gate.hp, starting_gate_hp),
			"Returning to the starting fortress lost its gate damage")

	print("terrain_residency peak_cs_chunks=%d peak_cs_payload_kib=%.1f peak_gd_chunks=%d peak_squads=%d start_godot_static_mib=%.1f end_godot_static_mib=%.1f" % [
		peak_chunks, float(peak_chunks * CHUNK_BYTES) / 1024.0, peak_gd_chunks, peak_squads,
		float(initial_static_bytes) / 1048576.0, float(OS.get_static_memory_usage()) / 1048576.0,
	])
	if _failures == 0:
		print("Infinite terrain residency passed")
	quit(1 if _failures else 0)


func _move_army(world, offset: Vector2) -> void:
	for squad in world.squads:
		if squad.faction != 0:
			continue
		squad.anchor_pos += offset
		squad.target_pos += offset
		for sid in squad.soldier_ids:
			world.soldiers[sid].pos += offset


func _check(condition: bool, message: String) -> void:
	if not condition:
		_failures += 1
		printerr(message)
