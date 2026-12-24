extends SceneTree

const Camera = preload("res://src/ui/camera_controller.gd")

func _initialize() -> void:
	call_deferred("_run")

func _run() -> void:
	var cam := Camera.new()
	root.add_child(cam)
	cam.zoom = Vector2.ONE * cam.MIN_ZOOM
	var click := InputEventMouseButton.new()
	click.button_index = MOUSE_BUTTON_MIDDLE
	click.pressed = true
	cam._unhandled_input(click)
	var motion := InputEventMouseMotion.new()
	for i in 5:
		motion.position += Vector2(200,300)
		cam._unhandled_input(motion)
	cam._process(1.0/60.0)
	var start := cam.get_center_meters()
	cam._process(1.0/60.0)
	var ok := is_equal_approx(start.length(),cam.max_pan_mps/60.0) and cam.get_center_meters() == start
	cam.focus_on_meters(Vector2(400,-350))
	ok = ok and cam.get_center_meters() == Vector2(400,-350)
	print("Camera pan m/s ",start.length()*60.0," no drift and focus ",ok)
	quit(int(not ok))
