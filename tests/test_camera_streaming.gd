extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Field = preload("res://src/sim/terrain_field.gd")
const Generator = preload("res://src/sim/world_gen.gd")
const Layer = preload("res://src/render/terrain_layer.gd")


func _initialize() -> void:
	call_deferred("_run")


func _run() -> void:
	var world := World.new(303)
	var layer := Layer.new()
	layer.background_streaming = true
	root.add_child(layer)
	var half := Vector2(40, 29)
	var center := Vector2(-465, -955)
	# Leave jobs in flight, jump twice, then replace the generator.
	world.setup_infinite_world_demo(303, 42, false, true)
	for pos in [center, -center, Vector2.ZERO]:
		layer.sync(world, pos, half)
	world.setup_infinite_world_demo(317, 42, false, true)
	var deadline := Time.get_ticks_msec() + 30000
	var saw_paper := false
	var peak_ms := 0.0
	while Time.get_ticks_msec() < deadline:
		var t := Time.get_ticks_usec()
		world.update_encounter_camera(center, true)
		layer.sync(world, center, half)
		peak_ms = maxf(peak_ms, (Time.get_ticks_usec() - t) / 1000.0)
		saw_paper = saw_paper or layer._paper.visible
		if layer.last_frame_baked_count > Layer.MAX_BAKES_PER_FRAME:
			return _fail("Upload limit exceeded")
		if layer.pending_chunks.is_empty() and not layer._paper.visible and world.pending_encounter_chunks.is_empty():
			break
		await process_frame
	if not saw_paper or layer._paper.visible or not layer.pending_chunks.is_empty() or not world.pending_encounter_chunks.is_empty():
		return _fail("The camera did not complete the ink reveal and settle")
	var reference := Field.new()
	reference.setup_infinite_stream(Generator.new(317))
	var key := Field.world_to_chunk_coord(center)
	var chunk := reference.get_or_generate_chunk(key)
	var node = layer.chunk_nodes[key]
	if not node.prepared or node.slot.img_b.get_data() != reference.world_gen.bake_relief(chunk, null):
		return _fail("Stale or non-deterministic relief after generator replacement")
	if world.terrain.chunks[key].height_grid != chunk.height_grid:
		return _fail("Background grid disagrees with simulation")
	var total := layer.total_baked_chunks
	layer.sync(world, center, half)
	if layer.total_baked_chunks != total or layer._paper.visible:
		return _fail("Stationary camera restarted loading")
	print("Camera streaming passed. Uploaded ", total, " chunks. Peak sync ms ", peak_ms)
	quit()


func _fail(message: String) -> void:
	printerr(message)
	quit(1)
