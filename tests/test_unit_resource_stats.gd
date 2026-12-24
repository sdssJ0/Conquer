extends SceneTree

const BattleWorld = preload("res://src/sim/battle_world.gd")
const UnitDefs = preload("res://src/data/unit_defs.gd")

var _failures: int = 0


func _initialize() -> void:
	var original_infantry = UnitDefs.get_def(UnitDefs.INFANTRY)
	var original_archer = UnitDefs.get_def(UnitDefs.ARCHER)
	var original_cavalry = UnitDefs.get_def(UnitDefs.CAVALRY)
	var cavalry = original_cavalry.duplicate()
	var infantry = original_infantry.duplicate()
	var archer = original_archer.duplicate()
	infantry.max_hp = 146.0
	infantry.melee_range = 4.5
	infantry.melee_damage = 27.0
	infantry.attack_interval = 0.65
	infantry.slot_spacing = 2.7
	archer.ranged_max = 85.0
	archer.ranged_interval = 1.7
	archer.ranged_damage = 41.0
	archer.base_dispersion = 0.0
	cavalry.charge_damage_base = 19.0
	cavalry.charge_cd = 1.4
	UnitDefs.register_unit_resource(cavalry)
	UnitDefs.register_unit_resource(infantry)
	UnitDefs.register_unit_resource(archer)

	var melee_world = BattleWorld.new()
	melee_world.morale_enabled = false
	var attackers = melee_world.spawn_squad(0, UnitDefs.INFANTRY, 1, Vector2.ZERO, 0.0)
	var targets = melee_world.spawn_squad(1, UnitDefs.INFANTRY, 1, Vector2(4.0, 0.0), PI)
	var attacker = melee_world.soldiers[attackers.soldier_ids[0]]
	var target = melee_world.soldiers[targets.soldier_ids[0]]
	attacker.attack_cd = 0.0
	target.attack_cd = 1.0
	melee_world.step()
	_check(is_equal_approx(attacker.max_hp, 146.0), "Spawn must use resource HP")
	_check(is_equal_approx(attackers.spacing, 2.7), "Default formation must use resource spacing")
	_check(is_equal_approx(target.hp, 119.0), "C# must use the resource melee range and damage")
	_check(is_equal_approx(attacker.attack_cd, 0.65), "C# must use the resource melee interval")

	var ranged_world = BattleWorld.new()
	ranged_world.fog_of_war_enabled = false
	var shooters = ranged_world.spawn_squad(0, UnitDefs.ARCHER, 1, Vector2.ZERO, 0.0)
	ranged_world.spawn_squad(1, UnitDefs.INFANTRY, 1, Vector2(78.0, 0.0), PI)
	var shooter = ranged_world.soldiers[shooters.soldier_ids[0]]
	shooter.attack_cd = 0.0
	ranged_world.step()
	_check(ranged_world.projectiles.size() == 1, "A larger ranged stat must update native acquisition and squad broadphase")
	if not ranged_world.projectiles.is_empty():
		_check(is_equal_approx(ranged_world.projectiles[0].damage, 41.0), "Arrow damage must use the resource")
	_check(is_equal_approx(shooter.attack_cd, 1.7), "Ranged interval must use the resource")

	var charge_world = BattleWorld.new()
	var riders = charge_world.spawn_squad(0, UnitDefs.CAVALRY, 1, Vector2.ZERO, 0.0)
	var defenders = charge_world.spawn_squad(1, UnitDefs.INFANTRY, 1, Vector2(1.8, 0.0), 0.0)
	var rider = charge_world.soldiers[riders.soldier_ids[0]]
	var defender = charge_world.soldiers[defenders.soldier_ids[0]]
	rider.attack_cd = 0.0
	rider.charge_level = 1.0
	rider.charge_dist_accum = cavalry.charge_build_dist
	defender.attack_cd = 1.0
	charge_world.cs_bridge.step_all(charge_world, BattleWorld.FIXED_DT, false)
	_check(is_equal_approx(defender.hp, 146.0 - 19.0 * 1.9), "Charge damage must come from the resource")
	_check(is_equal_approx(rider.charge_impact_cd, 1.4), "Charge cooldown must come from the resource")

	UnitDefs.register_unit_resource(original_cavalry)
	UnitDefs.register_unit_resource(original_infantry)
	UnitDefs.register_unit_resource(original_archer)
	if _failures == 0:
		print("Unit resource integration passed")
	quit(1 if _failures else 0)


func _check(condition: bool, message: String) -> void:
	if not condition:
		_failures += 1
		printerr(message)
