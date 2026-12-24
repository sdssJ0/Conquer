extends SceneTree

const Gen = preload("res://src/sim/world_gen.gd")
const Planner = preload("res://src/sim/macro_world_planner.gd")
const Field = preload("res://src/sim/terrain_field.gd")
const Wash = preload("res://src/render/road_wash.gd")
var failed := false


func check(ok: bool, description: String) -> void:
	if not ok:
		push_error(description)
		failed = true


func _initialize() -> void:
	var gen := Gen.new(303)
	var planner := Planner.new(gen)
	var field := Field.new()
	field.setup_infinite_stream(gen,planner)
	var network = planner.roads
	var road_count := 0
	var wet_samples := 0
	var camp := false
	var gate := false
	var starter := planner.get_cell_fortress_spec(Vector2i(1,0))
	var entry: Vector2 = starter.layout.gates[0].pos
	var center := Rect2(Vector2.ZERO,Vector2.ONE*64)
	var paths := network.roads_for_chunk(planner,center)
	for line: PackedVector2Array in paths:
		if line[0] == entry:
			gate = true
		if line[0] == Vector2.ZERO or line[-1] == Vector2.ZERO:
			camp = true
	for route: PackedVector2Array in network._paths.values():
		if route.is_empty():
			continue
		road_count += 1
		for point in route:
			var s := gen.eval_raw(point)
			if s.water_depth > 0.0:
				check(s.ford_t >= 0.6 and s.water_depth < 1.0, "Road in deep water at %s" % point)
				wet_samples += 1
	check(camp and gate and wet_samples > 0, "Missing camp, starter gate or ford")
	# Cross a planning-region boundary in both load orders.
	var left := Wash.bake(field,Vector2i(-1,0))
	var right := Wash.bake(field,Vector2i(0,0))
	check(right != null and left != null,"Missing road at camp")
	if right and left:
		for y in Wash.SIZE:
			for x in 2:
				check(left.get_pixel(Wash.SIZE-2+x,y) == right.get_pixel(x,y),"Road seam")
		network.clear()
		var other := Wash.bake(field,Vector2i(0,0))
		check(other.get_data() == right.get_data(),"Load order changed the road")
	for cell in [Vector2i(1,-4), Vector2i(-5,-3)]:
		var site = gen.landforms.get_site(gen,cell)
		var joins := 0
		for anchor: Vector2 in site.anchors:
			var nearby := network.roads_for_chunk(planner,Rect2(anchor,Vector2.ONE))
			for road: PackedVector2Array in nearby:
				if road != site.route and (road[0] == anchor or road[-1] == anchor):
					joins += 1
		print(site.kind," links=",joins)
		check(joins > 0,"Isolated landmark %s" % site.kind)
	print("Camp region links=",road_count," ford samples=",wet_samples)
	quit(1 if failed else 0)
