extends SceneTree

## Headless deterministic acceptance tests for Phase 3.5:
## Infinite Streaming World (WorldGen + MacroWorldPlanner + Chunked TerrainField +
## Sliding-Window NavGrid + Budgeted Swiss Relief TerrainLayer + Upgraded SpriteRegistry).
##
## Run with:
##   godot --headless --path . --script res://tests/test_phase3_5_infinite.gd

const WorldGen = preload("res://src/sim/world_gen.gd")
const MacroHydrology = preload("res://src/sim/macro_hydrology.gd")
const MacroWorldPlanner = preload("res://src/sim/macro_world_planner.gd")
const TerrainField = preload("res://src/sim/terrain_field.gd")
const BattleWorld = preload("res://src/sim/battle_world.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")
const SpriteRegistry = preload("res://src/render/sprite_registry.gd")

const WORLD_SEED: int = 303
const BATTLE_SEED: int = 42

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Phase 3.5 Infinite Streaming World & Swiss Relief Tests (seed=%d) ===" % WORLD_SEED)

	_run_test_1_stateless_terrain_and_chunk_continuity()
	_run_test_2_macro_fortress_suitability_and_spacing()
	_run_test_3_sliding_window_astar_and_lazy_streaming()
	_run_test_4_budgeted_chunk_baking_swiss_textures_and_300_bench()

	if _failures.is_empty():
		print("\n=== ALL PHASE 3.5 INFINITE WORLD TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== PHASE 3.5 INFINITE WORLD TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _run_test_1_stateless_terrain_and_chunk_continuity() -> void:
	print("\n[Test 1] Stateless WorldGen Determinism, Cross-Chunk Continuity & 4 Terrain Types")
	var wg_a = WorldGen.new(WORLD_SEED)
	var wg_b = WorldGen.new(WORLD_SEED)
	var planner_a = MacroWorldPlanner.new(wg_a)
	var planner_b = MacroWorldPlanner.new(wg_b)

	var tf_a = TerrainField.new()
	var tf_b = TerrainField.new()
	tf_a.setup_infinite_stream(wg_a, planner_a)
	tf_b.setup_infinite_stream(wg_b, planner_b)

	# 1A. Determinism across [-400, 400] random chunks
	var rng := RandomNumberGenerator.new()
	rng.seed = 777
	var max_det_err: float = 0.0
	var sim_gen_sum_ms: float = 0.0
	var sim_gen_cnt: int = 0
	for _i in range(16):
		var c := Vector2i(rng.randi_range(-6, 6), rng.randi_range(-6, 6))
		var ch_a = tf_a.get_or_generate_chunk(c)
		var ch_b = tf_b.get_or_generate_chunk(c)
		sim_gen_sum_ms += ch_a.gen_time_ms
		sim_gen_cnt += 1
		for k in range(ch_a.height_grid.size()):
			max_det_err = maxf(max_det_err, absf(ch_a.height_grid[k] - ch_b.height_grid[k]))
			max_det_err = maxf(max_det_err, absf(ch_a.water_depth_grid[k] - ch_b.water_depth_grid[k]))
	_assert_true(max_det_err < 0.00001, "Test 1A: Determinism mismatch across two WorldGen instances: err=%.6f" % max_det_err)

	# 1B. Cross-chunk seam continuity at x = 64.0 +/- 0.01 and y = -64.0 +/- 0.01
	var max_seam_h_diff: float = 0.0
	var max_seam_w_diff: float = 0.0
	for s in range(-20, 21):
		var y_val: float = float(s) * 8.0
		var h_l: float = tf_a.get_height(Vector2(63.99, y_val))
		var h_r: float = tf_a.get_height(Vector2(64.01, y_val))
		var w_l: float = tf_a.get_water_depth(Vector2(63.99, y_val))
		var w_r: float = tf_a.get_water_depth(Vector2(64.01, y_val))
		max_seam_h_diff = maxf(max_seam_h_diff, absf(h_l - h_r))
		max_seam_w_diff = maxf(max_seam_w_diff, absf(w_l - w_r))

		var x_val: float = float(s) * 8.0
		var h_u: float = tf_a.get_height(Vector2(x_val, -64.01))
		var h_d: float = tf_a.get_height(Vector2(x_val, -63.99))
		var w_u: float = tf_a.get_water_depth(Vector2(x_val, -64.01))
		var w_d: float = tf_a.get_water_depth(Vector2(x_val, -63.99))
		max_seam_h_diff = maxf(max_seam_h_diff, absf(h_u - h_d))
		max_seam_w_diff = maxf(max_seam_w_diff, absf(w_u - w_d))

	_assert_true(max_seam_h_diff < 0.08, "Test 1B: Cross-chunk height seam jump too large: %.4fm" % max_seam_h_diff)
	_assert_true(max_seam_w_diff < 0.05, "Test 1B: Cross-chunk water depth seam jump too large: %.4f" % max_seam_w_diff)
	_check_render_halo_overlap(tf_a)
	_check_relief_halo_overlap(tf_a, wg_a, planner_a)
	_check_visual_river_profile(tf_a)
	_check_river_valley_transition(wg_a)
	_check_ridge_profiles()
	_check_upland_headwaters(wg_a)

	# 1C. Survey [-300, 300] to confirm all 4 terrain classes exist (plains, highlands, deep river, shallow ford)
	var plains_cnt: int = 0
	var highland_cnt: int = 0
	var deep_cnt: int = 0
	var ford_cnt: int = 0
	for sy in range(-300, 301, 6):
		for sx in range(-300, 301, 6):
			var p := Vector2(float(sx), float(sy))
			var wd: float = tf_a.get_water_depth(p)
			var h: float = tf_a.get_height(p)
			if wd > TerrainField.DEEP_WATER_DEPTH:
				deep_cnt += 1
			elif wd > TerrainField.SHALLOW_WATER_MIN:
				ford_cnt += 1
			elif h >= 10.0:
				highland_cnt += 1
			else:
				plains_cnt += 1

	_assert_true(plains_cnt > 1000, "Test 1C: Insufficient plains samples (%d)" % plains_cnt)
	_assert_true(highland_cnt > 100, "Test 1C: Insufficient highland/mountain samples (%d)" % highland_cnt)
	_assert_true(deep_cnt > 50, "Test 1C: Insufficient deep river samples (%d)" % deep_cnt)
	_assert_true(ford_cnt > 20, "Test 1C: Insufficient shallow ford samples (%d)" % ford_cnt)

	print("  DetErr=%.6f | SeamMaxDiff(H=%.4fm, W=%.4f) | AvgChunkSimGen=%.3f ms" % [
		max_det_err, max_seam_h_diff, max_seam_w_diff, sim_gen_sum_ms / float(maxi(1, sim_gen_cnt))
	])
	print("  Biome Survey [-300..300]: plains=%d, highlands=%d, deep_river=%d, fords=%d" % [
		plains_cnt, highland_cnt, deep_cnt, ford_cnt
	])


func _check_ridge_profiles() -> void:
	# Walk the same sites in opposite orders. Nearest-basin cache changes must
	# neither turn a spur into a seam nor move an analytical crest.
	for seed_id in [303, 991, 2026]:
		var gen := WorldGen.new(seed_id)
		var samples := PackedVector2Array()
		var points := PackedVector2Array()
		var peak := 0.0
		var worst_step := 0.0
		for y in range(-960, 961, 37):
			for x in range(-960, 961, 37):
				var p := Vector2(x, y)
				var profile := gen.sample_mountain_profile(p)
				if profile.x <= 0.0:
					continue
				samples.append(profile)
				points.append(p)
				peak = maxf(peak, profile.x)
				var neighbour := gen.sample_mountain_profile(p + Vector2(0.04, -0.03))
				worst_step = maxf(worst_step, absf(neighbour.x - profile.x))
		var repeat := WorldGen.new(seed_id)
		for i in range(points.size() - 1, -1, -1):
			if not repeat.sample_mountain_profile(points[i]).is_equal_approx(samples[i]):
				_assert_true(false, "Ridge depends on sample order at %s" % points[i])
				break
		_assert_true(peak > 20.0 and worst_step < 0.35, "Missing summits or discontinuous slopes on seed %d" % seed_id)
		print("  Ridge seed %d: peak uplift=%.2fm, max step=%.3fm per 5cm" % [seed_id, peak, worst_step])


func _check_upland_headwaters(world_gen) -> void:
	for source in [Vector2(650.476, 519.259), Vector2(-381.229, -180.738)]:
		var river: Dictionary = world_gen.eval_raw(source)
		var shoulder: Vector2 = source + Vector2(0.0, 20.0)
		var slope: Dictionary = world_gen.eval_raw(shoulder)
		var uncut_height: float = world_gen.sample_upland_height(shoulder)
		_assert_true(float(river["water_depth"]) > 0.05 and float(river["water_surface_h"]) > 8.0,
			"An upland headwater must retain flowing water above the lowland elevation band")
		_assert_true(absf(float(slope["height"]) - uncut_height) < 0.15
			and float(slope["height"]) > float(river["water_surface_h"]) + 1.0,
			"The headwater should be incised inside the mountain, leaving its outer slope intact")


func _check_river_valley_transition(world_gen) -> void:
	# Two headwater slopes used to jump over 10 m at the 22 m channel attribute cutoff.
	var largest_step: float = 0.0
	for edge in [Vector2(625.63, 523.03), Vector2(-406.22, -179.23)]:
		var prev_height: float = world_gen.eval_raw(edge - Vector2(1.0, 0.0))["height"]
		for i in range(1, 41):
			var position: Vector2 = edge + Vector2(float(i) * 0.05 - 1.0, 0.0)
			var height: float = world_gen.eval_raw(position)["height"]
			largest_step = maxf(largest_step, absf(height - prev_height))
			prev_height = height
	_assert_true(largest_step < 0.25,
		"Test 1B: Headwater valley must transition continuously when leaving the channel (%.3f m per 5 cm)" % largest_step)
	print("  Headwater transition max step=%.3fm per 5cm" % largest_step)


func _check_visual_river_profile(terrain: TerrainField) -> void:
	var turn: Array[Vector2] = [Vector2(-40.0, 0.0), Vector2(-20.0, 0.0), Vector2.ZERO,
		Vector2(14.14, 14.14), Vector2(14.14, 34.14)]
	var arcs := PackedFloat32Array([0.0, 20.0, 40.0, 60.0, 80.0])
	var bias: PackedFloat32Array = MacroHydrology._build_thalweg_bias(turn, arcs, [])
	var junction_bias: PackedFloat32Array = MacroHydrology._build_thalweg_bias(turn, arcs, [Vector2.ZERO])
	_assert_true(bias[2] < -0.1 and junction_bias[2] == 0.0,
		"Visual thalweg must move to the outside of a bend and be centered at a junction")

	var ford_samples: int = 0
	var largest_bend: float = 0.0
	var basin = terrain.world_gen.hydrology.get_or_build_basin(Vector2i.ZERO)
	for center: Vector2 in basin.ford_centers:
		var coord: Vector2i = Vector2i((center / TerrainField.CHUNK_SIZE_M).floor())
		var chunk = terrain.get_or_generate_chunk(coord)
		var pad: int = (chunk.halo_n - chunk.grid_n) / 2
		for y in range(1, chunk.grid_n - 1):
			for x in range(1, chunk.grid_n - 1):
				var hidx: int = (y + pad) * chunk.halo_n + x + pad
				var profile: Vector2 = chunk.river_profile_halo[hidx]
				largest_bend = maxf(largest_bend, absf(profile.y))
				if chunk.ford_halo[hidx] >= 0.985 and chunk.river_sdf_halo[hidx] < -0.7 * chunk.river_hw_halo[hidx]:
					var depth: float = chunk.water_depth_grid[y * chunk.grid_n + x]
					_assert_true(depth >= 0.42 and depth <= 0.52 and absf(profile.y) < 0.00001,
						"Ford core must keep its wading depth and a centered visual profile")
					ford_samples += 1
	_assert_true(ford_samples > 0 and largest_bend > 0.05, "Expected sampled ford cores and nonzero visual bend bias")
	print("  Ford core samples=%d | Largest sampled bend bias=%.3f" % [ford_samples, largest_bend])


func _check_render_halo_overlap(terrain: TerrainField) -> void:
	var n: int = TerrainField.CHUNK_GRID_N
	var hn: int = TerrainField.CHUNK_HALO_N
	var stride: int = n - 1
	var overlap: int = hn - stride
	var max_height_error: float = 0.0
	var max_water_error: float = 0.0
	var max_sdf_error: float = 0.0
	var max_gradient_error: float = 0.0
	var max_water_render_error: float = 0.0
	var max_forest_error: float = 0.0
	var wet_samples: int = 0
	# Includes horizontal and vertical seams around a river junction in the reference seed.
	for cy in range(3, 6):
		for cx in range(1, 4):
			var coord := Vector2i(cx, cy)
			var a = terrain.get_or_generate_chunk(coord)
			for direction in [Vector2i.RIGHT, Vector2i.DOWN]:
				var b = terrain.get_or_generate_chunk(coord + direction)
				var horizontal: bool = direction == Vector2i.RIGHT
				for offset in range(overlap):
					for cross in range(hn):
						var i: int = cross * hn + stride + offset if horizontal else (stride + offset) * hn + cross
						var j: int = cross * hn + offset if horizontal else offset * hn + cross
						max_height_error = maxf(max_height_error, absf(a.height_halo[i] - b.height_halo[j]))
						max_sdf_error = maxf(max_sdf_error, absf(a.river_sdf_halo[i] - b.river_sdf_halo[j]))
						max_gradient_error = maxf(max_gradient_error, a.grad_halo[i].distance_to(b.grad_halo[j]))
						max_water_render_error = maxf(max_water_render_error, absf(a.channel_depth_halo[i] - b.channel_depth_halo[j]))
						max_water_render_error = maxf(max_water_render_error, absf(a.river_hw_halo[i] - b.river_hw_halo[j]))
						max_water_render_error = maxf(max_water_render_error, a.flow_halo[i].distance_to(b.flow_halo[j]))
						max_water_render_error = maxf(max_water_render_error, a.river_profile_halo[i].distance_to(b.river_profile_halo[j]))
						max_forest_error = maxf(max_forest_error, absf(a.forest_halo[i] - b.forest_halo[j]))
				for cross in range(n):
					var i: int = cross * n + stride if horizontal else stride * n + cross
					var j: int = cross * n if horizontal else cross
					max_water_error = maxf(max_water_error, absf(a.water_depth_grid[i] - b.water_depth_grid[j]))
					if a.water_depth_grid[i] > TerrainField.SHALLOW_WATER_MIN:
						wet_samples += 1
	_assert_true(overlap == 5 and wet_samples > 0, "Test 1B: Expected five shared halo samples and at least one wet seam")
	_assert_true(maxf(max_height_error, maxf(max_sdf_error, maxf(max_gradient_error, max_water_render_error))) < 0.000001,
		"Test 1B: Render halo mismatch (height=%.6f, water channels=%.6f, SDF=%.6f, gradient=%.6f)" % [
			max_height_error, max_water_render_error, max_sdf_error, max_gradient_error])
	_assert_true(max_water_error < 0.002, "Test 1B: Existing simulation water depth seam tolerance exceeded")
	_assert_true(max_forest_error < 0.000001, "Test 1B: Forest wash must share exact halo samples (max %.6f)" % max_forest_error)
	print("  Halo edge max differences H=%.6f SDF=%.6f Grad=%.6f water_channels=%.6f sim_W=%.6f wet_samples=%d" % [
		max_height_error, max_sdf_error, max_gradient_error, max_water_render_error, max_water_error, wet_samples])


func _check_relief_halo_overlap(terrain: TerrainField, generator: WorldGen, planner: MacroWorldPlanner) -> void:
	# The up-sun flank in this chunk contains both cast shadows and ridge creases.
	var coord := Vector2i(9, -7)
	var stride: int = TerrainField.CHUNK_GRID_N - 1
	var halo: int = TerrainField.CHUNK_HALO_N
	var a: PackedByteArray = generator.bake_relief(terrain.get_or_generate_chunk(coord), planner)
	var b: PackedByteArray = generator.bake_relief(terrain.get_or_generate_chunk(coord + Vector2i.RIGHT), planner)
	var below: PackedByteArray = generator.bake_relief(terrain.get_or_generate_chunk(coord + Vector2i.DOWN), planner)
	var mismatches: int = 0
	for row in range(halo):
		var row_start: int = row * halo * 4
		for channel in range((halo - stride) * 4):
			mismatches += int(a[row_start + stride * 4 + channel] != b[row_start + channel])
	for byte in range((halo - stride) * halo * 4):
		mismatches += int(a[stride * halo * 4 + byte] != below[byte])
	_assert_true(mismatches == 0, "Test 1B: Baked relief halo differs in %d bytes across the mountain seam" % mismatches)
	var populated_channels := Vector4i.ZERO
	for base in range(0, a.size(), 4):
		populated_channels.x += int(a[base] > 0)
		populated_channels.y += int(a[base + 1] > 0)
		populated_channels.z += int(a[base + 2] > 0)
		populated_channels.w += int(a[base + 3] > 0)
	_assert_true(populated_channels.x > 0 and populated_channels.z > 0,
		"Test 1B: The mountain must bake cast shadows and ridge curvature")
	_assert_true(populated_channels.y > 0 and populated_channels.w > 0,
		"Test 1B: Relief G and A must contain the analytical crest and spur mask")
	print("  Baked relief seam mismatches=%d | Nonzero samples (shadow, spine, curvature, spur)=%s" % [mismatches, populated_channels])


func _run_test_2_macro_fortress_suitability_and_spacing() -> void:
	print("\n[Test 2] MacroWorldPlanner Geographic Suitability, Spacing, Plateaus & Tier Scaling")
	var concave := PackedVector2Array([Vector2(0, 0), Vector2(14, 0), Vector2(14, 12),
		Vector2(8, 12), Vector2(8, 4), Vector2(0, 4)])
	for winding in range(2):
		for i in range(concave.size()):
			var a: Vector2 = concave[i]
			var b: Vector2 = concave[(i + 1) % concave.size()]
			var n: Vector2 = MacroWorldPlanner.Generator.edge_outward_normal(a, b, concave)
			var center: Vector2 = (a + b) * 0.5
			_assert_true(not Geometry2D.is_point_in_polygon(center + n * 0.25, concave)
				and Geometry2D.is_point_in_polygon(center - n * 0.25, concave),
				"Test 2: Concave wall normal must point outward with either winding")
		concave.reverse()
	var wg = WorldGen.new(WORLD_SEED)
	var planner = MacroWorldPlanner.new(wg)
	var tf = TerrainField.new()
	tf.setup_infinite_stream(wg, planner)

	var specs: Array = []
	for my in range(-2, 3):
		for mx in range(-2, 3):
			var sp: Dictionary = planner.get_cell_fortress_spec(Vector2i(mx, my))
			if sp.get("has_fortress", false):
				specs.append(sp)

	_assert_true(specs.size() >= 8, "Test 2: Expected >= 8 fortresses in 5x5 macro grid, got %d" % specs.size())

	var starter: Dictionary = planner.get_cell_fortress_spec(Vector2i(1, 0))
	_assert_true(starter.get("has_fortress", false) and int(starter.get("tier", 0)) == 1,
		"Test 2: Expected Tier 1 starter outpost in macro cell (1, 0)")
	if starter.has("layout"):
		var sandbox := BattleWorld.new(BATTLE_SEED)
		sandbox.set_terrain(tf)
		var fort = sandbox.fortresses.create_generated_fortress(starter)
		var gate_pos: Vector2 = starter.layout.gates[0].pos
		_assert_true(sandbox.fortresses.is_blocked_by_closed_gate(gate_pos, 0)
			and not sandbox.fortresses.is_blocked_by_closed_gate(gate_pos, 1),
			"Test 2: Generated gate should respect faction")
		var gate = sandbox.fortresses.get_wall_at_point(gate_pos)
		if gate != null:
			gate.is_breached = true
		_assert_true(gate != null and not sandbox.fortresses.is_blocked_by_closed_gate(gate_pos, 0),
			"Test 2: Generated gate should open after being breached")
		for id in fort.ramp_ids:
			var ramp = sandbox.fortresses.ramps[id]
			_assert_true(sandbox.fortresses.get_ramp_kind(ramp.start_pos.lerp(ramp.end_pos, 0.5)) == 1,
				"Test 2: Generated stair should appear in the navigation field")

	# Pairwise spacing uses the deterministic macro rule.
	var min_pair_dist: float = INF
	for i in range(specs.size()):
		for j in range(i + 1, specs.size()):
			var d: float = (specs[i]["center"] as Vector2).distance_to(specs[j]["center"] as Vector2)
			if d < min_pair_dist:
				min_pair_dist = d
	_assert_true(min_pair_dist >= 290.0, "Test 2: Two fortresses too close: %.2fm (need >= 290m)" % min_pair_dist)

	# No fortress center on deep water/cliff + plateau flatness inside fortress footprint + tier increases with distance
	var bad_site_cnt: int = 0
	var max_plateau_stddev: float = 0.0
	var near_tier_min: int = 99
	var far_tier_max: int = 0
	var archetypes: Dictionary = {}

	for sp in specs:
		var c: Vector2 = sp["center"]
		var raw: Dictionary = wg.eval_raw(c)
		var slope: float = wg.eval_raw_slope(c)
		if float(raw["water_depth"]) > TerrainField.DEEP_WATER_DEPTH or slope > TerrainField.CLIFF_GRADIENT:
			bad_site_cnt += 1

		# An irregular site's bounding rectangle can include exterior hillsides.
		var layout: Dictionary = sp.get("layout", {})
		if not layout.is_empty():
			archetypes[layout.archetype] = true
			_assert_true(not layout.gates.is_empty() and not layout.stairs.is_empty(), "Test 2: Fortress needs an entrance and stair")
			for stair in layout.stairs:
				var side: Dictionary = layout.wall_segments[stair.segment_index]
				var ascent: Vector2 = (stair.wall_point - stair.ground_point).normalized()
				_assert_true(ascent.dot(side.out_normal) > 0.9999
					and Vector2.from_angle(stair.angle).dot(ascent) > 0.9999
					and absf((stair.wall_point - side.mid).dot(side.in_normal) - (float(side.width) * 0.5 - 0.85)) < 0.001,
					"Test 2: Stair must rise squarely into the wall with its landing on the wall top")
			for gate in layout.gates:
				_assert_true(Geometry2D.is_point_in_polygon(gate.inner_point, layout.wall_polygon)
					and tf.get_water_depth(gate.outer_point) <= 0.05, "Test 2: Gate must join dry staging and courtyard")
			var reserved: float = _polygon_area(layout.courtyard_polygon) / _polygon_area(layout.wall_polygon)
			_assert_true(reserved >= 0.65 and reserved <= 0.75, "Test 2: Unexpected courtyard reserve %.3f" % reserved)
			_assert_true(tf.get_forest_density(c) == 0.0, "Test 2: Fortress courtyard should be clear of forest")
		var hw: float = float(sp["width"]) * 0.45
		var hh: float = float(sp["height"]) * 0.45
		var hs: Array[float] = []
		var mean_h: float = 0.0
		for iy in range(-2, 3):
			for ix in range(-2, 3):
				var p := c + Vector2(float(ix) * hw * 0.5, float(iy) * hh * 0.5)
				if not layout.is_empty() and not Geometry2D.is_point_in_polygon(p, layout.courtyard_polygon):
					continue
				var h: float = tf.get_height(p)
				hs.append(h)
				mean_h += h
		mean_h /= float(hs.size())
		var var_sum: float = 0.0
		for hv in hs:
			var d: float = hv - mean_h
			var_sum += d * d
		var stddev: float = sqrt(var_sum / float(hs.size()))
		max_plateau_stddev = maxf(max_plateau_stddev, stddev)

		var dist_origin: float = c.length()
		var t_val: int = int(sp["tier"])
		if dist_origin < 220.0:
			near_tier_min = mini(near_tier_min, t_val)
		if dist_origin > 450.0:
			far_tier_max = maxi(far_tier_max, t_val)

	_assert_true(bad_site_cnt == 0, "Test 2: %d fortress centers fell on deep water or cliff" % bad_site_cnt)
	_assert_true(max_plateau_stddev < 0.05, "Test 2: Fortress interior plateau not flat enough: max stddev=%.4fm" % max_plateau_stddev)
	_assert_true(far_tier_max > near_tier_min, "Test 2: Distant fortresses did not scale higher tier (near=%d, far=%d)" % [near_tier_min, far_tier_max])
	_assert_true(archetypes.size() == 3, "Test 2: Expected all three terrain archetypes for seed 303")
	planner.clear_cache()
	var again: Dictionary = planner.get_cell_fortress_spec(Vector2i(1, -2))
	for spec in specs:
		if spec.macro_cell == Vector2i(1, -2):
			_assert_true(again.get("layout", {}) == spec.get("layout", {}), "Test 2: Castle plan changed after cache eviction")

	print("  Fortresses(5x5)=%d | Starter=%s @ %.1fm | MinSpacing=%.1fm | MaxPlateauStdDev=%.4fm | Tiers(near=%d, far=%d)" % [
		specs.size(), String(starter["archetype_cn"]), (starter["center"] as Vector2).length(),
		min_pair_dist, max_plateau_stddev, near_tier_min, far_tier_max
	])


static func _polygon_area(points: PackedVector2Array) -> float:
	var twice: float = 0.0
	for i in range(points.size()):
		twice += (points[i] - points[0]).cross(points[(i + 1) % points.size()] - points[0])
	return absf(twice) * 0.5


func _run_test_3_sliding_window_astar_and_lazy_streaming() -> void:
	print("\n[Test 3] Lazy Fortress Activation, Sliding-Window A* Long March (150m+) & Spike Guard")
	var world = BattleWorld.new(BATTLE_SEED)
	world.setup_infinite_world_demo(WORLD_SEED, BATTLE_SEED)
	world.ai_enabled = false

	var init_forts: int = world.fortresses.fortresses.size()
	var init_red: int = world.red_alive
	_assert_true(init_forts >= 1, "Test 3: Expected >= 1 nearby fortress activated on startup, got %d" % init_forts)
	_assert_true(init_red >= 60, "Test 3: Expected nearby fortress Red garrison spawned, got %d" % init_red)

	# Pick a passable long-range destination ~155 m West-Southwest (away from starter outpost walls so squad marches cleanly)
	var far_goal := Vector2(-155.0, 20.0)
	for dy in range(-20, 21, 4):
		var cand := Vector2(-155.0, float(dy))
		if world.terrain.is_passable(cand):
			far_goal = cand
			break

	var sq0 = world.get_squad(0)
	var init_win_center: Vector2 = world.nav_grid.window_center
	world.issue_squad_move_order(sq0.id, far_goal, PI)
	_assert_true(not sq0.path_waypoints.is_empty(), "Test 3: Initial clamped A* path was empty")

	# Verify every waypoint on initial path is passable
	var illegal_wp: int = 0
	for wp in sq0.path_waypoints:
		if not world.is_point_traversable(wp):
			illegal_wp += 1
	_assert_true(illegal_wp == 0, "Test 3: Initial path had %d impassable waypoints" % illegal_wp)

	# Move all Blue squads toward far_goal so Blue centroid slides the NavGrid window cleanly
	for sq in world.squads:
		if sq.faction == 0:
			world.issue_squad_move_order(sq.id, far_goal, PI)

	var max_astar_nodes: int = 0
	var window_shifted: bool = false
	for _t in range(900):
		world.begin_perf_frame()
		world.step(BattleWorld.FIXED_DT)
		var nodes: int = int(world.perf_stats["astar_nodes_expanded"])
		if nodes > max_astar_nodes:
			max_astar_nodes = nodes
		if world.nav_grid.window_center.distance_to(init_win_center) >= 16.0:
			window_shifted = true

	var moved_dist: float = sq0.anchor_pos.length()
	_assert_true(window_shifted, "Test 3: Sliding NavGrid window did not realign during 150m march (center=%s)" % str(world.nav_grid.window_center))
	_assert_true(moved_dist > 70.0, "Test 3: Squad failed to make strong long-distance march progress (moved=%.1fm)" % moved_dist)
	_assert_true(max_astar_nodes <= 6600, "Test 3: Excessive A* node expansion spike during long march (%d nodes)" % max_astar_nodes)

	print("  StartupForts=%d (Red=%d) | WinShift=%s (%s -> %s) | Squad0Moved=%.1fm | PeakAstarNodes=%d" % [
		init_forts, init_red, str(window_shifted), str(init_win_center), str(world.nav_grid.window_center),
		moved_dist, max_astar_nodes
	])


func _run_test_4_budgeted_chunk_baking_swiss_textures_and_300_bench() -> void:
	print("\n[Test 4] Budgeted Chunk Baking (<=2/frame), Zero Idle Rebake, Swiss Textures & 300-Unit Bench")
	var world = BattleWorld.new(BATTLE_SEED)
	world.setup_infinite_world_demo(WORLD_SEED, BATTLE_SEED)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(world)

	var sel := {"selected_squad_ids": [0], "selected_soldier_ids": []}
	var view_half := Vector2(80.0, 52.0)

	# Pan camera to a fresh unexplored region (320, 260) and verify per-frame bake budget <= 2
	var new_cam := Vector2(320.0, 260.0)
	var max_bakes_per_frame: int = 0
	var bake_times: Array[float] = []
	for _f in range(25):
		view.sync(world, sel, null, new_cam, view_half)
		var baked_now: int = view.terrain_layer.last_frame_baked_count
		if baked_now > max_bakes_per_frame:
			max_bakes_per_frame = baked_now
		if baked_now > 0:
			bake_times.append(view.terrain_layer.last_chunk_bake_ms)

	_assert_true(max_bakes_per_frame > 0 and max_bakes_per_frame <= 2,
		"Test 4: Per-frame chunk bake budget violated: max=%d (expected 1..2)" % max_bakes_per_frame)

	# Keep camera stationary for 30 frames -> ZERO additional chunks baked
	var total_before_idle: int = view.terrain_layer.total_baked_chunks
	for _f in range(30):
		view.sync(world, sel, null, new_cam, view_half)
	var total_after_idle: int = view.terrain_layer.total_baked_chunks
	_assert_true(total_after_idle == total_before_idle,
		"Test 4: Stationary camera rebaked chunks (%d -> %d)" % [total_before_idle, total_after_idle])

	# Verify the RGBAF render halo and upgraded SpriteRegistry icons.
	var sample_chunk_valid: bool = false
	for node in view.terrain_layer.chunk_nodes.values():
		if node.slot != null and node.slot.tex_a != null and node.slot.tex_b != null and node.slot.mat != null:
			var img: Image = node.slot.tex_a.get_image()
			if img != null and img.get_width() == 37 and img.get_height() == 37 and img.get_format() == Image.FORMAT_RGBAF and img.get_pixel(18, 18).r > 0.0:
				sample_chunk_valid = true
				break
	_assert_true(sample_chunk_valid, "Test 4: 37x37 RGBAF halo GPU terrain chunk texture missing or invalid")

	var sprite_ok: bool = true
	for key in [SpriteRegistry.KEY_INFANTRY, SpriteRegistry.KEY_ARCHER, SpriteRegistry.KEY_ARROW]:
		var tex: Texture2D = view.sprite_registry.get_texture(key)
		var img: Image = tex.get_image() if tex != null else null
		if img == null or img.get_width() != 128 or img.get_height() != 128:
			sprite_ok = false
			break
		var opaque: int = 0
		for py in range(0, 128, 4):
			for px in range(0, 128, 4):
				if img.get_pixel(px, py).a > 0.1:
					opaque += 1
		if opaque < 40:
			sprite_ok = false
			break
	_assert_true(sprite_ok, "Test 4: Upgraded SpriteRegistry SDF icons failed pixel validation")

	# Exact 300-soldier infinite-world benchmark (fresh world: 170 Blue + ~130 Red = 300 soldiers, 120 ticks)
	var bench_w = BattleWorld.new(BATTLE_SEED)
	bench_w.setup_infinite_world_demo(WORLD_SEED, BATTLE_SEED)
	# Trim excess distant garrison soldiers beyond 300 so benchmark measures an exact 300-soldier battle
	if bench_w.alive_count > 300:
		for i in range(bench_w.squads.size() - 1, -1, -1):
			if bench_w.alive_count <= 300:
				break
			var sq_b = bench_w.squads[i]
			if sq_b.faction != 1:
				continue
			for sid in sq_b.soldier_ids:
				if bench_w.alive_count <= 300:
					break
				var sb = bench_w.soldiers[sid]
				if sb.alive:
					sb.alive = false
					sb.state = 3
					bench_w.alive_count -= 1
					bench_w.red_alive -= 1
					bench_w.dead_count += 1
		bench_w.cleanup_empty_squads()
	elif bench_w.alive_count < 300:
		bench_w.spawn_squad(1, &"infantry", 300 - bench_w.alive_count, Vector2(85.0, 10.0), PI, 8, 1.5, 1.5)

	var cam0 := Vector2.ZERO
	view.setup(bench_w)
	for _w in range(25):
		view.sync(bench_w, sel, null, cam0, view_half)

	var frame_sum_ms: float = 0.0
	var frame_peak_ms: float = 0.0
	var bench_start_alive: int = bench_w.alive_count
	for _t in range(120):
		bench_w.begin_perf_frame()
		var t0: int = Time.get_ticks_usec()
		bench_w.step(BattleWorld.FIXED_DT)
		view.sync(bench_w, sel, null, cam0, view_half)
		var dt_ms: float = float(Time.get_ticks_usec() - t0) / 1000.0
		frame_sum_ms += dt_ms
		if dt_ms > frame_peak_ms:
			frame_peak_ms = dt_ms

	var avg_bake_ms: float = 0.0
	for bt in bake_times:
		avg_bake_ms += bt
	avg_bake_ms /= float(maxi(1, bake_times.size()))

	print("  BudgetMaxBakes=%d/frame | IdleRebakes=%d | AvgChunkVisualBake=%.3f ms | SwissTex=%s | Sprites=%s" % [
		max_bakes_per_frame, total_after_idle - total_before_idle, avg_bake_ms, str(sample_chunk_valid), str(sprite_ok)
	])
	print("  Infinite-Mode 300-Soldier Bench (120 ticks, start_alive=%d -> end_alive=%d): Avg=%.3f ms | Peak=%.3f ms" % [
		bench_start_alive, bench_w.alive_count, frame_sum_ms / 120.0, frame_peak_ms
	])

	root.remove_child(view)
	view.free()
