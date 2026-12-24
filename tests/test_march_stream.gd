extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Gen = preload("res://src/sim/world_gen.gd")
var failed := false

func check(ok: bool, message: String) -> void:
	if not ok:
		push_error(message)
		failed = true

func _initialize() -> void:
	call_deferred("_run")

func _run() -> void:
	var w := World.new(42)
	w.terrain.setup_infinite_stream(Gen.new(303))
	w.is_infinite_world = true
	w.fog_of_war_enabled = false
	var sq = w.spawn_squad(0,&"infantry",12,Vector2(5,8),0,6)
	w.ensure_nav_grid_ready()
	var mask := Image.create(130,130,false,Image.FORMAT_R8)
	mask.fill_rect(Rect2i(0,14,130,6),Color.WHITE)
	w.terrain.road_masks[Vector2i.ZERO] = mask
	w.terrain.road_revision += 1
	w.nav_grid.built_terrain_version = -1
	w.ensure_nav_grid_ready()
	var original: Vector2 = w.soldiers[0].slot_offset
	w.issue_squad_move_order(sq.id,Vector2(44,8),0.0)
	for i in 100:
		w.step()
	check(sq.column_blend > 0.95,"Road did not narrow the formation")
	var width := 0.0
	for s in w.soldiers:
		width = maxf(width,absf(s.pos.y-8.0))
	print("Road half-width ",width)
	check(width < 2.4,"Soldiers did not converge onto the road")
	for i in 420:
		w.step()
	check(sq.column_blend > 0.95 and sq.anchor_pos.distance_to(Vector2(44,8)) < 1.0,"Stopped on road should keep column at destination")
	check(w.soldiers[0].slot_offset == original,"March overwrote formation")
	# Moving off the road onto open ground must deploy back to the rectangular formation.
	w.issue_squad_move_order(sq.id,Vector2(44,24),0.0)
	for i in 300:
		w.step()
	check(sq.column_blend == 0.0 and sq.anchor_pos.distance_to(Vector2(44,24)) < 1.0,"Failed to deploy on open-ground arrival")
	check(w.soldiers[0].slot_offset == original,"Open-ground deploy overwrote formation")
	# No camera or renderer. The simulation alone must acquire real roads.
	w.setup_infinite_world_demo(303,42,true)
	w.ai_enabled = false
	var stamp: int = w.nav_grid.rebuild_stamp
	var deadline := Time.get_ticks_msec()+45000
	while w.terrain.road_masks.is_empty() and Time.get_ticks_msec() < deadline:
		w.road_stream.update(w)
		await create_timer(0.03).timeout
	check(not w.terrain.road_masks.is_empty(),"No headless campaign roads")
	for i in 10:
		w.road_stream.update(w)
	check(w.nav_grid.rebuild_stamp == stamp+1,"Expected one cost refresh")
	print("Headless road tiles ",w.terrain.road_masks.size()," nav updates ",w.nav_grid.rebuild_stamp-stamp)
	quit(int(failed))
