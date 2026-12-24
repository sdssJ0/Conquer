extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const Gen = preload("res://src/sim/world_gen.gd")

func _initialize() -> void:
	var scale := OS.get_environment("CONQUERER_SCALE_TEST")
	if scale in ["1", "wide"]:
		for rows in [5, 25, 50]:
			if not run_battle(rows, true, scale == "1"):
				quit(1)
				return
		quit(0)
		return
	if not check_refresh():
		quit(1)
		return
	for rows in [6,10]:
		if not run_battle(rows):
			quit(1)
			return
	quit(0 if run_battle(10,true) else 1)

func run_battle(rows: int, ai := false, dense := false) -> bool:
	var w := World.new(42)
	w.terrain.setup_infinite_stream(Gen.new(303))
	w.is_infinite_world = true
	w.ensure_nav_grid_ready()
	var blue := []
	# Keep larger forces within a single 200 m navigation window for the dense case.
	var files := mini(rows, 10) if dense else rows
	print("Starting ", rows * 200, " soldiers, frontages ", files)
	for side in 2:
		var sign_x := 1.0 if side == 0 else -1.0
		for row in rows:
			for line in 2:
				var depth := 6 + line * 12
				if dense and rows > 10:
					depth = 6 + (row / files * 2 + line) * 8
				var p := Vector2(-sign_x * depth, (row % files - (files - 1) * 0.5) * 15.0)
				var sq = w.spawn_squad(side, &"infantry" if line == 0 else &"archer",50,p,0 if side == 0 else PI,8 if dense and rows > 10 else 5)
				if side == 0:
					blue.append(sq)
	w.ai_enabled = ai
	if rows > 10:
		print("Spawn complete")
	w.refresh_vision()
	var elapsed := []
	var timings := []
	var steer := 0.0
	var combat := 0.0
	var nav := 0.0
	var pack := 0.0
	var copy := 0.0
	var uploads := 0
	var downloads := 0
	var detail_rows := 0
	var snapshot_bytes := 0
	var previous_capacity := 0
	var previous_bytes := 0
	var fingerprint := 0
	var initial: int = w.alive_count
	for tick in 180:
		if rows > 10 and tick % 30 == 0:
			print("Tick ", tick, " survivors ", w.alive_count)
		w.begin_perf_frame()
		if tick in [0,15,30,45]:
			var start := Time.get_ticks_usec()
			for sq in blue:
				w.issue_squad_move_order(sq.id,Vector2(14 if sq.unit_type == &"infantry" else -5,sq.anchor_pos.y),0.0)
			elapsed.append((Time.get_ticks_usec()-start)*0.001)
		var t := Time.get_ticks_usec()
		w.step()
		timings.append((Time.get_ticks_usec()-t)*0.001)
		steer += w.perf_stats.steering_ms
		combat += w.perf_stats.combat_ms
		nav += w.perf_stats.astar_ms
		uploads += int(w.perf_stats.get("soldier_uploads",0))
		downloads += int(w.perf_stats.get("soldier_downloads",0))
		pack += w.perf_stats.pack_ms
		copy += w.perf_stats.copy_ms
		var kernel = w.cs_bridge.kernel
		var changed: int = kernel.ChangedSoldierCount
		if changed > 0:
			if previous_capacity < changed or previous_capacity > changed * 3:
				previous_capacity = nearest_po2(changed)
			previous_bytes += previous_capacity * 80
			detail_rows += kernel.DetailCount
			snapshot_bytes += kernel.SnapshotBytes
		if (tick + 1) % 30 == 0:
			for unit in w.soldiers:
				fingerprint = hash([fingerprint, unit.id, unit.faction, unit.squad_id, unit.alive,
					unit.pos, unit.vel, unit.facing, unit.hp, unit.engaged_target_id, unit.kills, unit.attack_cd])
	print("Snapshot bytes avg old/new ",previous_bytes/180.0," / ",snapshot_bytes/180.0," detail rows ",detail_rows/180.0)
	print("Battle fingerprint ", fingerprint, " avg uploads/downloads ",uploads/180.0," ",downloads/180.0)
	var participants := 0
	var active := 0
	for unit in w.soldiers:
		if unit.last_combat_time >= 0 or unit.last_ranged_fire_time >= 0 or unit.kills > 0 or unit.hp < unit.max_hp:
			participants += 1
	for squad in w.squads:
		if squad.sim_active:
			active += 1
	print("Fog ", w.fog_of_war_enabled, " participants with activity ", participants, " active squads at end ", active)
	timings.sort()
	print("AI ",ai," Battle ",initial," survivors ",w.alive_count," orders ",elapsed," tick median/p95/peak ",timings[90]," ",timings[171]," ",timings[-1]," steer/combat/paths avg ",steer/180," ",combat/180," ",nav/180," pack/copy ",pack/180," ",copy/180)
	# Optional exact comparison for the original local Godot .NET build and seed.
	if rows in [6, 10] and OS.get_environment("CONQUERER_VERIFY_BATTLE") == "1":
		var baseline := 3844269054 if ai else (4170426478 if rows == 6 else 1484517789)
		if fingerprint != baseline:
			push_error("Battle fingerprint deviated from pre-migration baseline")
			return false
	return initial == rows * 200 and w.alive_count < initial and w.alive_count > 0 and w.tick_count == 180

# Simulate one complete road-cost refresh with many distinct destinations.
func check_refresh() -> bool:
	var w := World.new(42)
	w.terrain.setup_infinite_stream(Gen.new(303))
	w.is_infinite_world = true
	w.fog_of_war_enabled = false
	w.ensure_nav_grid_ready()
	for row in 12:
		var y := float(row-6)*3.0
		var sq = w.spawn_squad(0,&"infantry",1,Vector2(-10,y),0,1)
		w.issue_squad_move_order(sq.id, Vector2(26,y),0.0)
		if sq.flow_field == null:
			return false
	var first = w.squads[0]
	var previous = first.flow_field
	w.issue_squad_move_order(first.id, Vector2(26,-18),0.0)
	if first.flow_field != previous:
		push_error("Unchanged local goal recomputed")
		return false
	w.mark_terrain_dirty()
	w.ensure_nav_grid_ready()
	for tick in 3:
		w.step()
		var ready := 0
		for sq in w.squads:
			if sq.flow_field != null and sq.flow_field.is_valid_for(w.nav_grid):
				ready += 1
		if ready != (tick+1)*4:
			push_error("Unexpected refresh count %s" % ready)
			return false
	print("Reused repeated order and refreshed 12 formations in three ticks")
	return true
