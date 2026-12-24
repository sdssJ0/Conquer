extends SceneTree

const MainScene = preload("res://scenes/main.tscn")


func _initialize() -> void:
	call_deferred("_run")


func _run() -> void:
	var game = MainScene.instantiate()
	root.add_child(game)
	if not game.menu_overlay.is_main_menu or game.world.macro_planner != null:
		_fail("The opening menu should use the terrain preview")
		return

	game.menu_overlay.get_node("%BtnPrimary").pressed.emit()
	game.time_scale = 0.0
	var world = game.world
	if game.menu_overlay.is_open or not world.is_infinite_world or world.macro_planner == null:
		_fail("Starting the default campaign must enable the infinite-world city planner")
		return
	if not world.fog_of_war_enabled or not world._encounters_enabled:
		_fail("Starting the campaign must retain its fog and field-encounter defaults")
		return

	var hostile_city = null
	for fort in world.fortresses.fortresses:
		if fort.owner_faction != 0 and not fort.layout.is_empty():
			hostile_city = fort
			break
	if hostile_city == null or hostile_city.garrison_squad_ids.is_empty():
		_fail("The campaign must start with a generated enemy city and its garrison")
		return

	game.hud.get_node("%BtnFocusFort").pressed.emit()
	if not game.camera.get_center_meters().is_equal_approx(hostile_city.center):
		_fail("The HUD should focus the generated enemy city")
		return
	await process_frame
	await process_frame
	var structure_node = game.battlefield_view.structure_layer._fort_nodes.get(hostile_city.id)
	if structure_node == null or not structure_node.visible:
		_fail("The focused city must appear in the battlefield structure layer")
		return

	var distant: Dictionary = world.macro_planner.get_cell_fortress_spec(Vector2i(1, -2))
	if not distant.has("layout"):
		_fail("The fixed campaign seed should have a distant city for the streaming check")
		return
	var approach := Vector2(599.0, -645.0)
	if world.macro_planner.world_to_macro_cell(approach) != distant.macro_cell:
		_fail("The approach fixture must enter the same macro cell as the distant city")
		return
	game.camera.focus_on_meters(approach)
	await process_frame
	await process_frame
	if world.activated_macro_cells.has(distant.macro_cell):
		_fail("The approach fixture must begin outside the city's loading radius")
		return
	game.camera.focus_on_meters(distant.center)
	await process_frame
	await process_frame
	var distant_id: int = world.activated_macro_cells.get(distant.macro_cell, -1)
	var streamed_city = world.fortresses.get_fortress(distant_id)
	if streamed_city == null or not streamed_city.garrison_virtualized:
		_fail("Panning within the same macro cell should stream the city with a virtual garrison")
		return
	var distant_visual = game.battlefield_view.structure_layer._fort_nodes.get(distant_id)
	if distant_visual == null or not distant_visual.visible:
		_fail("The streamed city should be visible when the camera reaches it")
		return

	var southwest: Dictionary = {}
	for offset in range(1, 4):
		for x in range(1, offset + 1):
			var candidate: Dictionary = world.macro_planner.get_cell_fortress_spec(Vector2i(-x, offset))
			if candidate.has("layout") and candidate.macro_cell != hostile_city.macro_cell:
				southwest = candidate
				break
		if not southwest.is_empty():
			break
	if not southwest.has("layout"):
		_fail("The fixed campaign seed should have a city southwest of the starting camp")
		return
	game.camera.focus_on_meters(southwest.center)
	await process_frame
	await process_frame
	var southwest_id: int = world.activated_macro_cells.get(southwest.macro_cell, -1)
	var second_city = world.fortresses.get_fortress(southwest_id)
	if second_city == null or second_city.owner_faction != 1 or second_city.id in [hostile_city.id, distant_id]:
		_fail("Exploring in a different direction must reveal a distinct enemy city")
		return
	game.camera.focus_on_meters(distant.center)
	await process_frame
	await process_frame
	if world.activated_macro_cells.get(distant.macro_cell) != distant_id:
		_fail("Revisiting a city must preserve its identity")
		return

	print("Campaign menu, same-cell city streaming, and three distinct enemy cities passed")
	quit()


func _fail(message: String) -> void:
	printerr(message)
	quit(1)
