extends SceneTree

const World = preload("res://src/sim/battle_world.gd")
const WorldClock = preload("res://src/sim/world_clock.gd")
const VisionDefs = preload("res://src/data/vision_defs.gd")

var failed := false

func check(ok: bool, msg: String) -> void:
	if not ok:
		push_error("FAIL: " + msg)
		failed = true

func _initialize() -> void:
	call_deferred("_run")

func _run() -> void:
	# 1) Night vision reduction: enemy at 28m is CLEAR during day, hidden at night!
	var w := World.new(42)
	w.ai_enabled = false
	w.fog_of_war_enabled = true
	w.spawn_squad(0, &"infantry", 6, Vector2(0, 0), 0.0, 3)
	var red = w.spawn_squad(1, &"infantry", 6, Vector2(22, 0), PI, 3)
	w.env_clock.set_time_of_day(0.48)
	w.sync_env_conditions()
	w.refresh_vision()
	var day_vis: int = w.soldiers[red.soldier_ids[0]].visibility_tier
	w.env_clock.set_time_of_day(0.04) # Deep night
	w.sync_env_conditions()
	w.refresh_vision()
	var night_vis: int = w.soldiers[red.soldier_ids[0]].visibility_tier
	print("1) Vision test at 22m: day_tier=%d night_tier=%d night_mult=%.2f" % [day_vis, night_vis, w.env_clock.get_vision_multiplier()])
	check(day_vis == VisionDefs.CLEAR, "Expected enemy at 22m visible during daytime")
	check(night_vis < VisionDefs.CLEAR, "Expected enemy at 22m reduced/hidden at night due to vision reduction")

	# 2) Winter off-road march slowdown vs Spring.
	var w_spr := World.new(42)
	w_spr.setup_river_valley_demo(101, 42)
	w_spr.soldiers.clear()
	w_spr.squads.clear()
	w_spr.squad_by_id.clear()
	w_spr.cs_bridge.clear()
	w_spr.ai_enabled = false
	w_spr.fog_of_war_enabled = false
	var sq_s = w_spr.spawn_squad(0, &"infantry", 6, Vector2(-30, 0), 0.0, 3)
	w_spr.env_clock.set_season(WorldClock.Season.SPRING)
	w_spr.sync_env_conditions()
	w_spr.issue_squad_move_order(sq_s.id, Vector2(-12, 0), 0.0)
	for _i in range(90):
		w_spr.step()
	var spr_dx: float = w_spr.soldiers[sq_s.soldier_ids[0]].pos.x - (-30.0)

	var w_win := World.new(42)
	w_win.setup_river_valley_demo(101, 42)
	w_win.soldiers.clear()
	w_win.squads.clear()
	w_win.squad_by_id.clear()
	w_win.cs_bridge.clear()
	w_win.ai_enabled = false
	w_win.fog_of_war_enabled = false
	var sq_w = w_win.spawn_squad(0, &"infantry", 6, Vector2(-30, 0), 0.0, 3)
	w_win.env_clock.set_season(WorldClock.Season.WINTER)
	w_win.sync_env_conditions()
	w_win.issue_squad_move_order(sq_w.id, Vector2(-12, 0), 0.0)
	for _i in range(90):
		w_win.step()
	var win_dx: float = w_win.soldiers[sq_w.soldier_ids[0]].pos.x - (-30.0)
	print("2) Land march 90 ticks: spring_dx=%.2fm vs winter_dx=%.2fm" % [spr_dx, win_dx])
	check(win_dx < spr_dx * 0.92 and win_dx > spr_dx * 0.72, "Expected winter land march slowdown (~84%)")

	# 3) Winter frozen river: crossing deep water is dramatically faster than spring wading!
	var w_riv_s := World.new(42)
	w_riv_s.setup_river_valley_demo(101, 42)
	w_riv_s.soldiers.clear()
	w_riv_s.squads.clear()
	w_riv_s.squad_by_id.clear()
	w_riv_s.cs_bridge.clear()
	w_riv_s.ai_enabled = false
	w_riv_s.fog_of_war_enabled = false
	var rs_s = w_riv_s.spawn_squad(0, &"infantry", 1, Vector2(-4, -18), 0.0, 1)
	w_riv_s.env_clock.set_season(WorldClock.Season.SPRING)
	w_riv_s.sync_env_conditions()
	w_riv_s.issue_squad_move_order(rs_s.id, Vector2(6, -18), 0.0)
	for _i in range(90):
		w_riv_s.step()
	var riv_spr_dx: float = w_riv_s.soldiers[rs_s.soldier_ids[0]].pos.x - (-4.0)

	var w_riv_w := World.new(42)
	w_riv_w.setup_river_valley_demo(101, 42)
	w_riv_w.soldiers.clear()
	w_riv_w.squads.clear()
	w_riv_w.squad_by_id.clear()
	w_riv_w.cs_bridge.clear()
	w_riv_w.ai_enabled = false
	w_riv_w.fog_of_war_enabled = false
	var rs_w = w_riv_w.spawn_squad(0, &"infantry", 1, Vector2(-4, -18), 0.0, 1)
	w_riv_w.env_clock.set_season(WorldClock.Season.WINTER)
	w_riv_w.sync_env_conditions()
	w_riv_w.issue_squad_move_order(rs_w.id, Vector2(6, -18), 0.0)
	for _i in range(90):
		w_riv_w.step()
	var riv_win_dx: float = w_riv_w.soldiers[rs_w.soldier_ids[0]].pos.x - (-4.0)
	print("3) River crossing 90 ticks: spring_wade=%.2fm vs winter_ice=%.2fm (frozen=%s)" % [
		riv_spr_dx, riv_win_dx, str(w_riv_w.env_clock.is_river_frozen())
	])
	check(w_riv_w.env_clock.is_river_frozen(), "Expected river frozen in Winter")
	check(riv_win_dx > riv_spr_dx * 1.45, "Expected winter frozen river crossing much faster than spring wading")

	if not failed:
		print("PASS: test_env_clock_effects")
	quit(int(failed))
