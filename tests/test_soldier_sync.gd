extends SceneTree

const World = preload("res://src/sim/battle_world.gd")

func _initialize() -> void:
	var w := World.new(42)
	w.ai_enabled = false
	w.fog_of_war_enabled = false
	w.ensure_nav_grid_ready()
	var team = w.spawn_squad(0, &"infantry", 2, Vector2.ZERO, 0, 2)
	var first = w.soldiers[0]
	first.kills = 12
	first.hp = 43.0
	sync(w)
	if not check(w.perf_stats.soldier_uploads == 1 and w.cs_bridge.kernel.SoldierSlots == 2, "only edited spawn"): return
	sync(w)
	if not check(w.perf_stats.soldier_uploads == 0, "no echo"): return
	first.hp = 42.0
	first.hp = 41.0
	sync(w)
	if not check(w.perf_stats.soldier_uploads == 1 and first.hp == 41, "coalesced edit"): return
	w.spawn_squad(0, &"archer", 90, Vector2(30, 0), 0, 10)
	sync(w)
	var stats = w.cs_bridge.kernel.ReadMarchStats(team.soldier_ids, team.anchor_pos, 0, true)
	if not check(stats[0] == 2 and stats[2] < 0.01 and first.kills == 12, "growth preserves rows"): return
	var enemy = w.spawn_squad(1, &"infantry", 1, Vector2(-45, 0), PI, 1)
	var old = w.soldiers[enemy.soldier_ids[0]]
	var archived_handle: int = old.native_handle
	old.kills = 7
	old.hp = 15
	sync(w)
	var old_pos: Vector2 = old.pos
	first.engaged_target_id = old.id
	w.spawn_projectile(old_pos, first.pos, Vector2.RIGHT, 1, old.id, 999, 0.09)
	w._archive_field_encounter(Vector2i(8, 8), enemy)
	if not check(first.engaged_target_id == -1 and w.cs_bridge.kernel.QueryRadiusIds(old_pos, 1.0).is_empty(), "detach before reuse"): return
	var replacement = w.spawn_squad(0, &"archer", 1, Vector2(20, 20), 0, 1)
	var fresh = w.soldiers[replacement.soldier_ids[0]]
	sync(w)
	if not check(fresh.id == old.id and fresh.alive and fresh.kills == 0 and fresh.hp == fresh.max_hp, "recycle"): return
	if not check(not w.cs_bridge.kernel.KillSoldier(archived_handle) and w.cs_bridge.kernel.IsCurrentSoldier(fresh.native_handle), "stale kill rejected"): return
	if not check(w.alive_count == 93 and w.dead_count == 0 and w.red_alive == 0, "archive is not death"): return
	old.hp = 1
	sync(w)
	if not check(fresh.hp == fresh.max_hp and w.perf_stats.soldier_uploads == 0, "retired handle"): return
	w.combat_system.step_projectiles_cs(w, 0.1, w.cs_bridge.kernel)
	if not check(not first.alive and fresh.kills == 0 and w.dead_count == 1 and w.blue_alive == 92, "archived shooter and casualty counts"): return
	if not check(not w.cs_bridge.kernel.KillSoldier(first.native_handle), "duplicate casualty"): return
	var original_handle: int = first.native_handle
	w.reset(17)
	if not check(w.cs_bridge.kernel.QueryRadiusIds(fresh.pos, 1.0).is_empty(), "reset spatial index"): return
	w.ensure_nav_grid_ready()
	w.spawn_squad(0, &"infantry", 1, Vector2.ZERO, 0, 1)
	if not check(not w.cs_bridge.kernel.IsCurrentSoldier(original_handle), "old world handle"): return
	first.kills = 99
	sync(w)
	if not check(w.perf_stats.soldier_uploads == 0 and w.soldiers[0].kills == 0, "world reset"): return
	# Both candidates occupy a single spatial bucket. The last inserted is checked
	# first and is behind a height break. Traversal must reach the second entry.
	w.soldiers[0].pos = Vector2(1, 1)
	w.spawn_squad(0, &"infantry", 1, Vector2(2, 1), 0, 1)
	sync(w)
	var heights := PackedFloat32Array()
	heights.resize(64)
	heights[10] = 5
	var forest := PackedFloat32Array()
	forest.resize(64)
	var kernel = w.cs_bridge.kernel
	kernel.SyncVisionGeometry(8, 8, Vector2.ZERO, 1.0, heights, heights, forest, 0.5)
	if not check(kernel.HasVisibleEnemyNear(Vector2(1, 2), 4, 1), "skip blocked bucket head"): return
	if not check(not kernel.HasVisibleEnemyNear(Vector2(-1, 2), 4, 1), "all candidates blocked"): return
	var bounds := Rect2(-10, -10, 20, 20)
	kernel.BeginRecruitProbe(Vector2.ZERO, PackedVector2Array([Vector2.ZERO]), 0.5,
			PackedInt32Array([0, 1, 2]), PackedVector2Array([Vector2(4, 4), Vector2.INF, Vector2(6, 6)]))
	if not check(kernel.RecruitSiteFree(Vector2(1, 1), bounds) and kernel.RecruitSiteFree(Vector2(2, 1), bounds), "old and dead positions"): return
	if not check(not kernel.RecruitSiteFree(Vector2(4, 4), bounds) and not kernel.RecruitSiteFree(Vector2(6, 6), bounds), "moved and new positions"): return
	print("Soldier synchronization and occluded proximity checks passed")
	quit(0)

func sync(w) -> void:
	w.begin_perf_frame()
	w.cs_bridge.step_all(w, World.FIXED_DT, false)

func check(ok: bool, label: String) -> bool:
	if not ok:
		push_error(label)
		quit(1)
	return ok
