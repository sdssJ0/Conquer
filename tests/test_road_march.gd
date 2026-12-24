extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Gen = preload("res://src/sim/world_gen.gd")
const Planner = preload("res://src/sim/macro_world_planner.gd")
var failed := false


func check(ok: bool, message: String) -> void:
	if not ok:
		failed = true
		push_error(message)


func march(paved: bool) -> Vector2:
	var world := World.new(42)
	world.terrain.setup_infinite_stream(Gen.new(303))
	world.is_infinite_world = true
	world.ai_enabled = false
	world.fog_of_war_enabled = false
	var squad = world.spawn_squad(1,&"infantry",1,Vector2(4,8),0,1)
	var field = world.terrain
	var start := Vector2(4,8)
	world.ensure_nav_grid_ready()
	var nav = world.nav_grid
	var before: float = nav._sample_nav_cost(start)
	if paved:
		var mask := Image.create(130,130,false,Image.FORMAT_R8)
		mask.fill_rect(Rect2i(0,14,130,6),Color.WHITE)
		field.road_masks[Vector2i.ZERO] = mask
		field.road_revision += 1
		nav.built_terrain_version = -1
		world.ensure_nav_grid_ready()
		check(field.road_speed(start) > 1.19 and field.road_speed(Vector2(4,12)) == 1.0, "Road bounds")
		check(nav._sample_nav_cost(start) < before*0.86, "Native road cost")
	world.issue_squad_move_order(squad.id,Vector2(52,8),0.0)
	for i in 90:
		world.step()
	if paved:
		var scout = world.spawn_squad(1,&"infantry",1,Vector2(4,10),0,1)
		world.issue_squad_move_order(scout.id,Vector2(52,10),0.0)
		var path = scout.path_waypoints
		print("Parallel detour: ",path)
		var follows := false
		for p in path:
			if p.y < 9.0:
				follows = true
		check(follows, "Route did not use parallel road")
	return Vector2(squad.anchor_pos.x-4.0,world.soldiers[0].pos.x-4.0)


func _initialize() -> void:
	var grass := march(false)
	var road := march(true)
	print("Anchor and soldier distances: ", grass, " vs ", road)
	check(road.x > grass.x*1.10 and road.y > grass.y*1.10 and grass.y>0.1,"March bonus")
	var gen := Gen.new(303)
	var planner := Planner.new(gen)
	var stops := {}
	for pos in [Vector2.ZERO,Vector2(-80,135),Vector2(250,620)]:
		var rect := Rect2(pos-Vector2.ONE*96,Vector2.ONE*192)
		for stop in planner.roads.settlements_for_chunk(planner,rect):
			print("Village=",stop.village," center=",stop.center)
			stops[stop.village] = true
			check(gen.eval_raw(stop.center).water_depth == 0.0, "Flooded settlement")
	check(stops.size()==2,"Expected both village and post house")
	quit(1 if failed else 0)
