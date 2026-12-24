extends SceneTree

const Gen = preload("res://src/sim/world_gen.gd")
const Field = preload("res://src/sim/terrain_field.gd")
const Planner = preload("res://src/sim/macro_world_planner.gd")
const Grid = preload("res://src/sim/nav_grid.gd")
const CASES := {
	Vector2i(0,1): &"switchback", Vector2i(1,-4): &"gorge", Vector2i(-5,1): &"summit",
	Vector2i(2,1): &"mesa", Vector2i(-5,-3): &"pass", Vector2i(-2,1): &"basin",
}
var failed := false


func check(ok: bool, detail: String) -> void:
	if not ok:
		failed = true
		push_error(detail)


func _initialize() -> void:
	var gen := Gen.new(303)
	var repeat := Gen.new(303)
	var field := Field.new()
	field.setup_infinite_stream(gen, Planner.new(gen))
	var cells := CASES.keys()
	cells.reverse()
	for cell in cells:
		repeat.landforms.get_site(repeat, cell)
	for cell in CASES:
		var site = gen.landforms.get_site(gen, cell)
		var other = repeat.landforms.get_site(repeat, cell)
		check(site != null and site.kind == CASES[cell], "Missing %s" % CASES[cell])
		if site == null:
			continue
		check(site.center == other.center and site.route == other.route, "Load order changed %s" % site.kind)
		check_seams(field, site.center)
		if site.kind == &"summit":
			check(field.get_height(site.center) > 20.0, "Missing peak")
			continue
		var start: Vector2 = site.anchors[0]
		var end: Vector2 = site.anchors[-1]
		var steepest := 0.0
		var depth := 0.0
		var vegetation := 0.0
		for i in range(1,site.route.size()):
			var a: Vector2 = site.route[i-1]
			var b: Vector2 = site.route[i]
			var n := ceili(a.distance_to(b))
			for j in range(n+1):
				var p := a.lerp(b, float(j)/n)
				steepest = maxf(steepest, field.get_gradient(p).length())
				depth = maxf(depth, field.get_water_depth(p))
				vegetation = maxf(vegetation, field.get_forest_density(p))
		var nav := Grid.new()
		nav.rebuild(field, PackedByteArray(), null, (site.center / 2.0).floor()*2.0 - Vector2(104,104), 105,105)
		var path := nav.find_path(start,end,false,true)
		var rise := field.get_height(end) - field.get_height(start)
		print(site.kind," gradient=",steepest," depth=",depth," forest=",vegetation," rise=",rise," nodes=",path.size())
		check(steepest < Field.CLIFF_GRADIENT and depth == 0 and vegetation < 0.05, "Obstruction on %s" % site.kind)
		check(nav.are_same_region(start,end) and not path.is_empty(), "No path through %s" % site.kind)
		if site.kind in [&"switchback", &"mesa"]:
			check(rise > 15.0, "Missing ascent on %s" % site.kind)
	quit(1 if failed else 0)


func check_seams(field: Field, center: Vector2) -> void:
	var coord := Vector2i((center / Field.CHUNK_SIZE_M).floor())
	var a = field.get_or_generate_chunk(coord)
	var side := Field.CHUNK_HALO_N
	var stride := Field.CHUNK_GRID_N - 1
	for direction in [Vector2i.RIGHT, Vector2i.DOWN]:
		var b = field.get_or_generate_chunk(coord + direction)
		for row in side:
			for offset in range(side - stride):
				var j := row * side + offset if direction == Vector2i.RIGHT else offset * side + row
				var i := j + (stride if direction == Vector2i.RIGHT else stride * side)
				if a.height_halo[i] != b.height_halo[j] or a.grad_halo[i] != b.grad_halo[j] or a.forest_halo[i] != b.forest_halo[j]:
					check(false, "Mismatched terrain seam at %s" % coord)
					return
