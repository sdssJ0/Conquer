extends SceneTree

# Run the actual HUD signals while the campaign keeps simulating and rendering.
func _initialize() -> void:
	call_deferred("_run")


func _run() -> void:
	var game = load("res://scenes/main.tscn").instantiate()
	root.add_child(game)
	game.menu_overlay.get_node("%BtnPrimary").pressed.emit()
	game.time_scale = 1.0
	var buttons: Dictionary = game.hud._test_reinforce_buttons
	var types := buttons.keys()
	var initial: int = game.world.blue_alive
	var tick: int = game.world.tick_count
	var peak := 0
	var frames: Array[float] = []
	var peak_search := 0.0
	var nav_origin: Vector2 = game.world.nav_grid.origin
	if types.size() != 3:
		quit(1)
		return
	for i in 45:
		var t := Time.get_ticks_usec()
		buttons[types[i % types.size()]].pressed.emit()
		peak = maxi(peak, Time.get_ticks_usec() - t)
		await process_frame
		frames.append(game.world.perf_stats.frame_total_ms)
		peak_search = maxf(peak_search,game.world.perf_stats.recruit_ms)
	for i in 600:
		if i >= 20 and game._recruit_queue.is_empty():
			break
		await process_frame
		frames.append(game.world.perf_stats.frame_total_ms)
		peak_search = maxf(peak_search,game.world.perf_stats.recruit_ms)
	frames.sort()
	print("Queue remaining ",game._recruit_queue.size()," frames ",frames.size()," frame median/p95/max ms ",frames[frames.size()/2]," / ",frames[int(frames.size()*0.95)]," / ",frames[-1]," peak recruit slice ",peak_search)
	if not game._recruit_queue.is_empty():
		quit(1)
		return
	print("Recruit burst 45, peak button ms ", peak / 1000.0, ", army ", game.world.blue_alive, ", ticks advanced ", game.world.tick_count - tick)
	if game.world.nav_grid.origin != nav_origin:
		printerr("AI shifted the idle player navigation window")
		quit(1)
		return
	quit(int(game.world.blue_alive <= initial or game.world.tick_count <= tick))
