extends SceneTree

const Forest = preload("res://src/sim_cs/ForestDistribution.cs")
const Terrain = preload("res://src/sim/terrain_field.gd")
const WorldGen = preload("res://src/sim/world_gen.gd")


class DenseForest extends Terrain:
	func _init() -> void:
		mode = Mode.INFINITE_STREAM

	func get_forest_density(_pos: Vector2) -> float:
		return 0.85

	func get_river_geometry(_pos: Vector2) -> Vector2:
		return Vector2(30.0, 0.0)


func _initialize() -> void:
	var forest := Forest.new()
	forest.set_seed(303)
	var flat := DenseForest.new()
	var left := Rect2(-64.0, -32.0, 64.0, 64.0)
	var right := Rect2(0.0, -32.0, 64.0, 64.0)
	var bounds: Array[Rect2] = []
	var all: PackedVector4Array = forest.build_chunk(left.merge(right), flat, bounds)
	var split: PackedVector4Array = forest.build_chunk(right, flat, bounds) + forest.build_chunk(left, flat, bounds)
	var unique: Dictionary = {}
	for tree in all:
		unique[tree] = true
	for tree in split:
		unique.erase(tree)
	if not unique.is_empty() or all.size() != split.size():
		printerr("Dividing a forest across chunk boundaries must produce the same crowns")
		quit(1)
		return

	var min_sq: float = pow(forest.base_canopy_radius * forest.min_dist_ratio, 2.0)
	for a in all.size():
		for b in range(a + 1, all.size()):
			var dx: float = all[a].x - all[b].x
			var dy: float = all[a].y - all[b].y
			if dx * dx + dy * dy < min_sq - 0.001:
				printerr("Neighboring crowns are too close")
				quit(2)
				return
	var cover: float = _coverage(all)
	print("Dense woodland coverage (crown radii): ", cover)
	if cover < 0.65 or cover > 0.75:
		quit(3)
		return

	var terrain := Terrain.new()
	terrain.setup_infinite_stream(WorldGen.new(303))
	var sample := Rect2(7 * 64.0, -9 * 64.0, 6 * 64.0, 4 * 64.0)
	var trees: PackedVector4Array = forest.build_chunk(sample, terrain, bounds)
	var neighbor_max: float = forest.base_canopy_radius * forest.hex_spacing_ratio * (1.0 + 2.0 * (forest.CELL_JITTER + forest.contour_nudge_max_ratio))
	var interior: Rect2 = sample.grow(-neighbor_max)
	for tree in trees:
		var point := Vector2(tree.x, tree.y)
		if (not terrain.is_in_forest(point) or terrain.get_water_depth(point) > 0.01
				or terrain.get_river_geometry(point).x < tree.z + 2.0
				or terrain.get_gradient(point).length() >= forest.max_tree_slope()):
			printerr("Generated tree crossed the shoreline or cliff guard")
			quit(4)
			return
		for i in range(8):
			var guard: Vector2 = point + Vector2.from_angle(i * TAU / 8.0) * (tree.z + forest.cliff_buffer_margin)
			if terrain.get_gradient(guard).length() >= Terrain.CLIFF_GRADIENT * 0.88:
				printerr("Generated crown approached a cliff closer than its guard ring")
				quit(4)
				return
		for axis: Vector2 in [Vector2.RIGHT, Vector2.DOWN, Vector2.LEFT, Vector2.UP]:
			if terrain.get_gradient(point + axis * (tree.z + 0.9)).length() >= forest.max_tree_slope():
				printerr("Generated crown covers a tight contour footprint")
				quit(4)
				return
		if interior.has_point(point) and not _has_tree_neighbor(tree, trees, neighbor_max):
			printerr("Generated an isolated tree without a nearby crown")
			quit(4)
			return
	print("Forest regression: ", trees.size(), " terrain-checked trees, split and combined lists match")
	quit(0 if not trees.is_empty() else 5)


func _has_tree_neighbor(tree: Vector4, trees: PackedVector4Array, max_range: float) -> bool:
	var point := Vector2(tree.x, tree.y)
	for other in trees:
		if other != tree and point.distance_squared_to(Vector2(other.x, other.y)) <= max_range * max_range:
			return true
	return false


func _coverage(trees: PackedVector4Array) -> float:
	const SIZE := Vector2i(256, 128)
	var pixels := PackedByteArray()
	pixels.resize(SIZE.x * SIZE.y)
	for tree in trees:
		var p := Vector2(tree.x + 64.0, tree.y + 32.0) * 2.0
		var r: float = tree.z * 2.0
		for y in range(maxi(0, floori(p.y - r)), mini(SIZE.y, ceili(p.y + r))):
			for x in range(maxi(0, floori(p.x - r)), mini(SIZE.x, ceili(p.x + r))):
				if p.distance_squared_to(Vector2(x + 0.5, y + 0.5)) < r * r:
					pixels[y * SIZE.x + x] = 1
	return float(pixels.count(1)) / pixels.size()
