extends SceneTree

## Headless acceptance tests for the permanent 5-layer MultiMesh rendering pipeline.
## Run with:
##   godot --headless --path . --script res://tests/test_render_pipeline.gd

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")
const SpriteRegistry = preload("res://src/render/sprite_registry.gd")
const BattlefieldView = preload("res://src/render/battlefield_view.gd")

const TEST_SEED: int = 42

var _failures: Array[String] = []


func _initialize() -> void:
	print("=== Conqueror Layered Render Pipeline Tests (seed=%d) ===" % TEST_SEED)

	_run_test_1_sprite_registry()
	_run_test_2_static_layer_dirty_caching()
	_run_test_3_multimesh_500_batching()
	_run_test_4_gpu_idle_zero_leak_chunk_lod_and_paused_skip()

	if _failures.is_empty():
		print("\n=== ALL RENDER PIPELINE TESTS PASSED ===")
		quit(0)
	else:
		print("\n=== RENDER PIPELINE TESTS FAILED (%d failure(s)) ===" % _failures.size())
		for msg in _failures:
			printerr("  [FAIL] " + msg)
		quit(1)


func _assert_true(cond: bool, msg: String) -> void:
	if not cond:
		_failures.append(msg)
		printerr("  [ASSERT FAILED] " + msg)


func _count_opaque_pixels(tex: Texture2D) -> int:
	if tex == null:
		return 0
	var img: Image = tex.get_image()
	if img == null:
		return 0
	var count: int = 0
	var w: int = img.get_width()
	var h: int = img.get_height()
	for y in range(h):
		for x in range(w):
			if img.get_pixel(x, y).a > 0.05:
				count += 1
	return count


func _run_test_1_sprite_registry() -> void:
	print("\n[Test 1] SpriteRegistry Dual-Source SDF Pre-Bake & Cache")
	var t0: int = Time.get_ticks_usec()
	var reg = SpriteRegistry.new()

	var required_keys: Array[StringName] = [
		SpriteRegistry.KEY_INFANTRY,
		SpriteRegistry.KEY_ARCHER,
		SpriteRegistry.KEY_ARROW,
		SpriteRegistry.KEY_HP_BAR,
	]

	for key in required_keys:
		var tex1: Texture2D = reg.get_texture(key)
		var tex2: Texture2D = reg.get_texture(key)
		_assert_true(tex1 != null and tex1 is Texture2D, "Test 1: get_texture(&'%s') returned null/non-Texture2D" % String(key))
		if tex1 != null:
			var sz: Vector2 = tex1.get_size()
			var opaque_px: int = _count_opaque_pixels(tex1)
			_assert_true(sz == Vector2(128, 128), "Test 1: &'%s' expected 128x128, got %s" % [String(key), str(sz)])
			_assert_true(opaque_px > 0, "Test 1: &'%s' has zero non-transparent pixels" % String(key))
			_assert_true(tex1 == tex2, "Test 1: &'%s' second call did not hit cache (different instance)" % String(key))
			print("  Key &'%s': size=%s | non-transparent px=%d | cached=%s" % [String(key), str(sz), opaque_px, str(tex1 == tex2)])

	# Test custom procedural baker registration (e.g. future &"spearman" unit).
	var custom_baker := func() -> Image:
		var img := Image.create_empty(128, 128, false, Image.FORMAT_RGBA8)
		img.fill(Color(0, 0, 0, 0))
		for y in range(48, 80):
			for x in range(20, 108):
				img.set_pixel(x, y, Color(1.0, 1.0, 1.0, 1.0))
		return img

	reg.register_procedural_baker(&"spearman", custom_baker)
	var spear_tex1: Texture2D = reg.get_texture(&"spearman")
	var spear_tex2: Texture2D = reg.get_texture(&"spearman")
	var spear_opaque: int = _count_opaque_pixels(spear_tex1)
	_assert_true(spear_tex1 != null and spear_tex1.get_size() == Vector2(128, 128), "Test 1: Custom baker &'spearman' invalid texture")
	_assert_true(spear_opaque > 0, "Test 1: Custom baker &'spearman' has zero non-transparent pixels")
	_assert_true(spear_tex1 == spear_tex2, "Test 1: Custom baker &'spearman' did not hit cache")

	var bake_ms: float = float(Time.get_ticks_usec() - t0) / 1000.0
	print("  Custom &'spearman': opaque=%d | Total bake+verify time: %.2f ms" % [spear_opaque, bake_ms])


func _run_test_2_static_layer_dirty_caching() -> void:
	print("\n[Test 2] Static/Semi-Static Layer Zero Redundant Redraws")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	world.fog_of_war_enabled = false # Pure MultiMesh 500-soldier batching isolation test
	world.spawn_squad(0, UnitDefs.INFANTRY, 20, Vector2(0.0, 0.0), 0.0, 5, 1.6, 1.6)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(world)

	# Sync 100 consecutive frames without marking terrain or structures dirty.
	for _f in range(100):
		view.sync(world, null, null)

	var t_before: int = view.terrain_layer.redraw_count
	var s_before: int = view.structure_layer.redraw_count
	_assert_true(t_before == 1, "Test 2: Expected terrain_layer.redraw_count == 1 after 100 frames, got %d" % t_before)
	_assert_true(s_before == 1, "Test 2: Expected structure_layer.redraw_count == 1 after 100 frames, got %d" % s_before)

	# Dirty both once, then sync 10 more frames.
	world.mark_terrain_dirty()
	world.mark_structure_dirty()
	for _f in range(10):
		view.sync(world, null, null)

	var t_after: int = view.terrain_layer.redraw_count
	var s_after: int = view.structure_layer.redraw_count
	_assert_true(t_after == 2, "Test 2: Expected terrain_layer.redraw_count == 2 after 1 dirty mark, got %d" % t_after)
	_assert_true(s_after == 2, "Test 2: Expected structure_layer.redraw_count == 2 after 1 dirty mark, got %d" % s_after)

	print("  100 idle frames -> terrain_redraws=%d, structure_redraws=%d | After dirty + 10 frames -> terrain=%d, structure=%d" % [
		t_before, s_before, t_after, s_after
	])

	view.queue_free()
	root.remove_child(view)
	view.free()


func _run_test_3_multimesh_500_batching() -> void:
	print("\n[Test 3] MultiMesh 500-Soldier Batching & Grow-Only Capacity Stability (60 frames)")
	var world = BattleWorld.new(TEST_SEED)
	world.ai_enabled = false
	world.fog_of_war_enabled = false # Pure MultiMesh 500-soldier batching isolation test

	# 250 Blue (4x50 infantry + 1x50 archer) vs 250 Red (4x50 infantry + 1x50 archer) = 500 soldiers.
	for i in range(4):
		var y: float = (float(i) - 1.5) * 14.0
		var b_inf = world.spawn_squad(0, UnitDefs.INFANTRY, 50, Vector2(-4.0, y), 0.0, 10, 1.3, 1.3)
		world.order_squad(b_inf.id, Vector2(3.0, y), 0.0)
		var r_inf = world.spawn_squad(1, UnitDefs.INFANTRY, 50, Vector2(4.0, y), PI, 10, 1.3, 1.3)
		world.order_squad(r_inf.id, Vector2(-3.0, y), PI)

	world.spawn_squad(0, UnitDefs.ARCHER, 50, Vector2(-20.0, 0.0), 0.0, 10, 1.4, 1.4)
	world.spawn_squad(1, UnitDefs.ARCHER, 50, Vector2(20.0, 0.0), PI, 10, 1.4, 1.4)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(world)

	var sel_state := {
		"selected_squad_ids": [0],
		"selected_soldier_ids": [],
	}

	# Initial sync at full 500 alive.
	view.sync(world, sel_state, null)
	var initial_visible: int = view.entity_batch_layer.get_total_visible_soldiers()
	_assert_true(initial_visible == 500, "Test 3: Initial visible soldiers expected 500, got %d" % initial_visible)
	_assert_true(view.entity_batch_layer.get_batch(&"selection_ring") == null,
		"Test 3: Selected squads should not allocate a ring batch")
	var manual_selection: Dictionary = {"selected_soldier_ids": [world.soldiers[0].id]}
	var uploads: int = view.entity_batch_layer.upload_count
	view.sync(world, manual_selection, null)
	_assert_true(view.formation_underlay._soldier_frames.size() == 1,
		"Test 3: Micro selection should draw one corner frame")
	_assert_true(view.entity_batch_layer.upload_count == uploads,
		"Test 3: Changing only selection should not upload unit meshes")

	var prev_caps: Dictionary = {}
	for key in view.entity_batch_layer.batches.keys():
		prev_caps[key] = view.entity_batch_layer.batches[key].multimesh.instance_count

	var total_sync_ms: float = 0.0
	var max_visible_arrows: int = 0
	var capacity_shrunk: bool = false
	var mismatch_frames: int = 0

	# Run 60 rendered frames (stepping 5 sim ticks per frame = 10s simulated combat for real casualties & volleys).
	var frames: int = 60
	for _f in range(frames):
		for _sub in range(5):
			world.step(BattleWorld.FIXED_DT)

		view.sync(world, sel_state, null)
		total_sync_ms += view.last_render_sync_ms

		var vis_soldiers: int = view.entity_batch_layer.get_total_visible_soldiers()
		if vis_soldiers != world.alive_count:
			mismatch_frames += 1

		var arrow_mmi: MultiMeshInstance2D = view.entity_batch_layer.get_batch(SpriteRegistry.KEY_ARROW)
		if arrow_mmi != null and arrow_mmi.multimesh.visible_instance_count > max_visible_arrows:
			max_visible_arrows = arrow_mmi.multimesh.visible_instance_count

		for key in view.entity_batch_layer.batches.keys():
			var cap: int = view.entity_batch_layer.batches[key].multimesh.instance_count
			if prev_caps.has(key) and cap < int(prev_caps[key]):
				capacity_shrunk = true
			prev_caps[key] = maxi(int(prev_caps.get(key, 0)), cap)

	var final_visible: int = view.entity_batch_layer.get_total_visible_soldiers()
	var avg_sync_ms: float = total_sync_ms / float(frames)

	var cap_summary: PackedStringArray = PackedStringArray()
	for key in view.entity_batch_layer.batches.keys():
		var mm: MultiMesh = view.entity_batch_layer.batches[key].multimesh
		cap_summary.append("%s(vis=%d/cap=%d)" % [String(key), mm.visible_instance_count, mm.instance_count])

	print("  Alive: 500 -> %d (dead=%d) | Final visible soldiers: %d | Peak visible arrows: %d" % [
		world.alive_count, world.dead_count, final_visible, max_visible_arrows
	])
	print("  Batches: %s" % ", ".join(cap_summary))
	print("  Avg EntityBatchLayer sync (500-scale, 60 frames): %.3f ms" % avg_sync_ms)

	_assert_true(mismatch_frames == 0, "Test 3: Visible soldier count mismatched world.alive_count on %d frame(s)" % mismatch_frames)
	_assert_true(world.dead_count > 20, "Test 3: Expected real combat casualties (>20), got %d" % world.dead_count)
	_assert_true(final_visible < initial_visible, "Test 3: Visible soldier count did not drop with casualties (%d -> %d)" % [initial_visible, final_visible])
	_assert_true(max_visible_arrows > 0, "Test 3: Expected active arrow instances during combat, got 0")
	_assert_true(not capacity_shrunk, "Test 3: MultiMesh instance_count capacity shrank during combat!")

	root.remove_child(view)
	view.free()


func _run_test_4_gpu_idle_zero_leak_chunk_lod_and_paused_skip() -> void:
	print("\n[Test 4] GPU Stationary 60-Frame Zero-Leak, Chunk Draw Batching, Mipmaps, Zoom LOD & Paused Skip")
	var world = BattleWorld.new(TEST_SEED)
	world.setup_infinite_world_demo(303, TEST_SEED)

	var view = BattlefieldView.new()
	root.add_child(view)
	view.setup(world)

	var cam_center := Vector2.ZERO
	var view_half := Vector2(64.0, 42.0)
	var sel_a := {"selected_squad_ids": [0], "selected_soldier_ids": []}
	var sel_b := {"selected_squad_ids": [1], "selected_soldier_ids": []}

	# Warm up all chunks around (0, 0) until pending queue drains completely.
	for _w in range(40):
		view.sync(world, sel_a, null, cam_center, view_half, 0.70, true)
		if view.terrain_layer.pending_chunks.is_empty():
			break
	# One baseline paused sync to prime TacticalOverlayLayer & EntityBatchLayer state.
	view.sync(world, sel_a, null, cam_center, view_half, 0.70, true)

	var c_redraw_0: int = view.terrain_layer.chunk_redraw_count
	var tex_cnt_0: int = view.terrain_layer.texture_create_count
	var s_redraw_0: int = view.structure_layer.redraw_count
	var t_redraw_0: int = view.tactical_overlay_layer.redraw_count
	var i_redraw_0: int = view.interaction_overlay.redraw_count
	var mm_up_0: int = view.entity_batch_layer.upload_count
	var mm_skip_0: int = view.entity_batch_layer.skipped_paused_syncs

	# 60 consecutive stationary paused frames: MUST trigger ZERO redraws, ZERO new textures, ZERO MultiMesh uploads.
	for _f in range(60):
		view.sync(world, sel_a, null, cam_center, view_half, 0.70, true)

	var d_chunk_redraw: int = view.terrain_layer.chunk_redraw_count - c_redraw_0
	var d_tex_create: int = view.terrain_layer.texture_create_count - tex_cnt_0
	var d_struct_redraw: int = view.structure_layer.redraw_count - s_redraw_0
	var d_tact_redraw: int = view.tactical_overlay_layer.redraw_count - t_redraw_0
	var d_inter_redraw: int = view.interaction_overlay.redraw_count - i_redraw_0
	var d_mm_uploads: int = view.entity_batch_layer.upload_count - mm_up_0
	var d_mm_skips: int = view.entity_batch_layer.skipped_paused_syncs - mm_skip_0

	_assert_true(d_chunk_redraw == 0, "Test 4: Stationary 60f leaked %d chunk redraw(s)" % d_chunk_redraw)
	_assert_true(d_tex_create == 0, "Test 4: Stationary 60f created %d new ImageTexture(s)" % d_tex_create)
	_assert_true(d_struct_redraw == 0, "Test 4: Stationary 60f leaked %d StructureLayer redraw(s)" % d_struct_redraw)
	_assert_true(d_tact_redraw == 0, "Test 4: Stationary 60f leaked %d TacticalOverlayLayer redraw(s)" % d_tact_redraw)
	_assert_true(d_inter_redraw == 0, "Test 4: Stationary 60f leaked %d InteractionOverlay redraw(s)" % d_inter_redraw)
	_assert_true(d_mm_uploads == 0 and d_mm_skips == 60, "Test 4: Paused 60f uploaded MultiMesh %d times (skips=%d)" % [d_mm_uploads, d_mm_skips])

	# Verify height, light, and river halos keep their separate formats.
	var halo_tex_ok: bool = true
	var detail_max_dc: int = 0
	var detail_sum_dc: int = 0
	var chunk_cnt: int = view.terrain_layer.chunk_nodes.size()
	var vis_cnt: int = view.terrain_layer.get_visible_chunk_count()
	for node in view.terrain_layer.chunk_nodes.values():
		for tex in [node.slot.tex_a, node.slot.tex_river]:
			var img: Image = tex.get_image()
			if img == null or img.get_width() != 37 or img.get_height() != 37 or img.get_format() != Image.FORMAT_RGBAF:
				halo_tex_ok = false
		var light_img: Image = node.slot.tex_b.get_image()
		if (light_img == null or light_img.get_width() != 37 or light_img.get_height() != 37
				or light_img.get_format() != Image.FORMAT_RGBA8 or light_img.has_mipmaps()):
			halo_tex_ok = false
		var profile_img: Image = node.slot.tex_profile.get_image()
		if profile_img == null or profile_img.get_width() != 37 or profile_img.get_height() != 37 or profile_img.get_format() != Image.FORMAT_RGBAH:
			halo_tex_ok = false
		var dc: int = node.estimate_draw_calls()
		detail_sum_dc += dc
		if dc > detail_max_dc:
			detail_max_dc = dc

	_assert_true(halo_tex_ok, "Test 4: Invalid 37x37 terrain, relief, or river texture")
	_assert_true(vis_cnt > 0 and vis_cnt < chunk_cnt, "Test 4: Frustum culling did not hide preload chunks (vis=%d, total=%d)" % [vis_cnt, chunk_cnt])
	_assert_true(detail_max_dc <= 2, "Test 4: Detail chunks should draw only land and optional roads (max=%d)" % detail_max_dc)

	# Switch to zoomed-out Overview LOD (zoom = 0.35 < 0.45): verify LOD switch & reduced draw calls, then 20 idle frames.
	view.sync(world, sel_a, null, cam_center, view_half, 0.35, true)
	_assert_true(view.terrain_layer.current_lod == 1, "Test 4: Expected Overview LOD=1 at zoom=0.35, got %d" % view.terrain_layer.current_lod)
	var overview_max_dc: int = 0
	var overview_sum_dc: int = 0
	for node in view.terrain_layer.chunk_nodes.values():
		var dc2: int = node.estimate_draw_calls()
		overview_sum_dc += dc2
		if dc2 > overview_max_dc:
			overview_max_dc = dc2
	_assert_true(overview_max_dc == 1 and overview_sum_dc <= detail_sum_dc,
		"Test 4: Overview should draw only the land pass (detail_sum=%d -> overview_sum=%d, max=%d)" % [detail_sum_dc, overview_sum_dc, overview_max_dc])

	var lod_redraw_before: int = view.terrain_layer.chunk_redraw_count
	for _f2 in range(20):
		view.sync(world, sel_a, null, cam_center, view_half, 0.35, true)
	_assert_true(view.terrain_layer.chunk_redraw_count == lod_redraw_before,
		"Test 4: Overview LOD leaked redraws while stationary")

	# Verify paused selection refreshes the guides without reuploading soldier meshes.
	var up_before_sel: int = view.entity_batch_layer.upload_count
	var tact_before_sel: int = view.tactical_overlay_layer.redraw_count
	view.sync(world, sel_b, null, cam_center, view_half, 0.35, true)
	_assert_true(view.entity_batch_layer.upload_count == up_before_sel, "Test 4: Selection change while paused reuploaded unit meshes")
	_assert_true(view.tactical_overlay_layer.redraw_count == tact_before_sel + 1, "Test 4: Selection change while paused did not refresh TacticalOverlay")

	print("  60f Stationary Paused: chunk_redraw=%d, tex_create=%d, struct=%d, tactical=%d, inter=%d, mm_upload=%d (skips=%d)" % [
		d_chunk_redraw, d_tex_create, d_struct_redraw, d_tact_redraw, d_inter_redraw, d_mm_uploads, d_mm_skips
	])
	print("  Chunks(vis=%d/%d) | Halo37x37=%s | AvgDrawCalls/Chunk: Detail=%.2f (max=%d) -> Overview=%.2f (max=%d)" % [
		vis_cnt, chunk_cnt, str(halo_tex_ok),
		float(detail_sum_dc) / float(maxi(1, chunk_cnt)), detail_max_dc,
		float(overview_sum_dc) / float(maxi(1, chunk_cnt)), overview_max_dc
	])

	root.remove_child(view)
	view.free()
