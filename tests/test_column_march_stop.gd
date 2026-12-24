extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Gen = preload("res://src/sim/world_gen.gd")
const Controller = preload("res://src/ui/command_controller.gd")

var failed := false

func check(ok: bool, message: String) -> void:
	if not ok:
		push_error("FAIL: " + message)
		failed = true

func _initialize() -> void:
	call_deferred("_run")

func _make_road_world():
	var w := World.new(42)
	w.terrain.setup_infinite_stream(Gen.new(303))
	w.is_infinite_world = true
	w.ai_enabled = false
	w.fog_of_war_enabled = false
	var sq = w.spawn_squad(0, &"infantry", 20, Vector2(8, 8), 0.0, 5)
	w.ensure_nav_grid_ready()
	var mask := Image.create(130, 130, false, Image.FORMAT_R8)
	# Straight paved road along y = 7..10 (pixel rows 14..19 at 0.5m/px)
	mask.fill_rect(Rect2i(0, 14, 130, 6), Color.WHITE)
	w.terrain.road_masks[Vector2i.ZERO] = mask
	w.terrain.road_revision += 1
	w.nav_grid.built_terrain_version = -1
	w.ensure_nav_grid_ready()
	return [w, sq]

func _run() -> void:
	# 1) Road march: no backward steps while queueing into column, and stopping on the road preserves column.
	var pair = _make_road_world()
	var w: World = pair[0]
	var sq = pair[1]
	var start_x: Dictionary = {}
	var prev_x: Dictionary = {}
	var max_backtrack := 0.0
	for sid in sq.soldier_ids:
		start_x[sid] = w.soldiers[sid].pos.x
		prev_x[sid] = w.soldiers[sid].pos.x

	w.issue_squad_move_order(sq.id, Vector2(46, 8), 0.0)
	for tick in 480:
		w.step()
		if tick < 260:
			for sid in sq.soldier_ids:
				var sx: float = w.soldiers[sid].pos.x
				var back_delta: float = prev_x[sid] - sx
				if back_delta > max_backtrack:
					max_backtrack = back_delta
				prev_x[sid] = sx

	print("1) Road stop: anchor=", sq.anchor_pos, " column_blend=", sq.column_blend, " max_tick_backtrack=", max_backtrack)
	check(sq.column_blend > 0.95, "Expected column_blend > 0.95 when stopped on road, got %.2f" % sq.column_blend)
	check(sq.anchor_pos.distance_to(Vector2(46, 8)) < 1.0, "Front anchor did not reach road target")
	# Allow tiny collision separation (< 0.15m/tick), disallow deliberate backward marching.
	check(max_backtrack < 0.20, "Detected backward movement while queueing into road column: %.3fm/tick" % max_backtrack)

	# Verify column geometry on stop: front rank near x=46, soldiers stretched behind along road (not clumped).
	var min_x := INF
	var max_x := -INF
	var max_lat := 0.0
	for sid in sq.soldier_ids:
		var p: Vector2 = w.soldiers[sid].pos
		min_x = minf(min_x, p.x)
		max_x = maxf(max_x, p.x)
		max_lat = maxf(max_lat, absf(p.y - 8.0))
	var col_len: float = max_x - min_x
	print("   Stopped column span: x=[%.2f..%.2f] len=%.2fm max_lat=%.2fm" % [min_x, max_x, col_len, max_lat])
	check(absf(max_x - 46.0) < 2.0, "Front rank should stop near target x=46, got max_x=%.2f" % max_x)
	check(col_len > 8.0, "Stopped column collapsed/clumped! len=%.2fm" % col_len)
	check(max_lat < 2.2, "Stopped column spread off the road! max_lat=%.2fm" % max_lat)

	# 2) Reverse order on stopped road column: former rear becomes the new head without crossing.
	var rear_sid := -1
	var rear_x := INF
	var front_sid := -1
	var front_x := -INF
	for sid in sq.soldier_ids:
		var px: float = w.soldiers[sid].pos.x
		if px < rear_x:
			rear_x = px
			rear_sid = sid
		if px > front_x:
			front_x = px
			front_sid = sid

	w.issue_squad_move_order(sq.id, Vector2(12, 8), PI)
	print("2) After reverse order: anchor=", sq.anchor_pos, " (former rear_x=%.2f, front_x=%.2f)" % [rear_x, front_x])
	check(sq.anchor_pos.x < front_x - 4.0, "Reverse order did not flip anchor to former tail (anchor.x=%.2f vs front_x=%.2f)" % [sq.anchor_pos.x, front_x])
	check(sq.column_blend > 0.95, "Reverse order lost column_blend")

	for tick in 180:
		w.step()
	var new_rear_pos_x: float = w.soldiers[rear_sid].pos.x
	var new_front_pos_x: float = w.soldiers[front_sid].pos.x
	print("   After 180 ticks West: former_rear_x=%.2f former_front_x=%.2f" % [new_rear_pos_x, new_front_pos_x])
	check(new_rear_pos_x < new_front_pos_x - 3.0, "Former rear did not stay ahead of former front during reversal!")

	# 3) Single-click RMB keeps formation (no rally_march sunflower clumping).
	var w2 := World.new(7)
	w2.ai_enabled = false
	w2.fog_of_war_enabled = false
	var sq2 = w2.spawn_squad(0, &"infantry", 16, Vector2(0, 0), 0.0, 4)
	var ctrl := Controller.new()
	ctrl.world = w2
	ctrl._issue_click(sq2, {"target_facing": 0.0}, Vector2(18, 0))
	check(not sq2.rally_march, "Single-click RMB must not enable rally_march clumping")
	ctrl.free()

	# 4) Adaptive RMB preview:
	#    4A) Single-click on road -> road-hugging column in BOTH live preview AND committed sq.order_preview_slots.
	var ctrl_road := Controller.new()
	ctrl_road.world = w
	var base_slots: Array[Vector2] = ctrl_road._get_squad_preview_slots(sq)
	var road_preview: Array[Vector2] = ctrl_road._build_adaptive_preview_world_slots(sq, Vector2(36, 8), 0.0, base_slots, true)
	var p_min_x := INF
	var p_max_x := -INF
	var p_max_lat := 0.0
	for pt in road_preview:
		p_min_x = minf(p_min_x, pt.x)
		p_max_x = maxf(p_max_x, pt.x)
		p_max_lat = maxf(p_max_lat, absf(pt.y - 8.0))
	print("4A) Single-click road preview: count=%d span=[%.2f..%.2f] len=%.2fm max_lat=%.2fm" % [
		road_preview.size(), p_min_x, p_max_x, p_max_x - p_min_x, p_max_lat
	])
	check(road_preview.size() == base_slots.size(), "Preview slot count mismatch")
	check((p_max_x - p_min_x) > 10.0 and p_max_lat < 1.5, "Single-click road preview did not form a road column!")

	# Committed single-click order ghost (drawn by TacticalOverlayLayer) must ALSO be a road column.
	w.issue_squad_move_order(sq.id, Vector2(36, 8), 0.0, false, false, false, false, false)
	var c_min_x := INF
	var c_max_x := -INF
	var c_max_lat := 0.0
	for pt in sq.order_preview_slots:
		c_min_x = minf(c_min_x, pt.x)
		c_max_x = maxf(c_max_x, pt.x)
		c_max_lat = maxf(c_max_lat, absf(pt.y - 8.0))
	print("4B) Committed click road ghost: valid=%s count=%d len=%.2fm max_lat=%.2fm" % [
		str(sq.order_preview_valid), sq.order_preview_slots.size(), c_max_x - c_min_x, c_max_lat
	])
	check(sq.order_preview_valid and (c_max_x - c_min_x) > 10.0 and c_max_lat < 1.5, "Committed road click ghost was not a road column!")

	#    4C) Drag RMB on road (force_formation=true) -> keeps dragged rectangular formation (not road column).
	var drag_preview: Array[Vector2] = ctrl_road._build_adaptive_preview_world_slots(sq, Vector2(36, 8), 0.0, base_slots, false)
	var d_max_lat := 0.0
	for pt in drag_preview:
		d_max_lat = maxf(d_max_lat, absf(pt.y - 8.0))
	print("4C) Drag RMB road preview: count=%d max_lat=%.2fm" % [drag_preview.size(), d_max_lat])
	check(drag_preview.size() == base_slots.size() and d_max_lat > 2.0, "Drag RMB on road should keep rectangular formation!")
	w.issue_squad_move_order(sq.id, Vector2(36, 8), 0.0, false, false, false, false, true)
	for tick in 240:
		w.step()
	check(sq.column_blend == 0.0, "Drag RMB (force_formation=true) on road should deploy into rectangle on arrival, got column_blend=%.2f" % sq.column_blend)
	ctrl_road.free()

	if not failed:
		print("PASS: test_column_march_stop")
	quit(int(failed))
