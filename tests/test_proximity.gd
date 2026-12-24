extends SceneTree

const Kernel = preload("res://src/sim_cs/SimKernel.cs")

func _initialize() -> void:
	var kernel = Kernel.new()
	var rng := RandomNumberGenerator.new()
	rng.seed = 255
	for n in [64, 63, 200, 98, 0, 128]:
		var rows := PackedVector4Array()
		var expected := PackedByteArray()
		for i in n:
			var flags := rng.randi_range(0, 7)
			rows.append(Vector4(rng.randi_range(-150,150), rng.randi_range(-150,150), i % 2, flags))
			expected.append((flags >> 1) & 1)
		for i in n:
			var a := rows[i]
			if not (int(a.w) & 1):
				continue
			for j in range(i+1, n):
				var b := rows[j]
				if not (int(b.w) & 1):
					continue
				var distance := Vector2(a.x, a.y).distance_squared_to(Vector2(b.x, b.y))
				if a.z != b.z and distance <= 2500:
					var mask := 12 if distance <= 100 else 8
					expected[i] = (expected[i] & 254) | mask
					expected[j] = (expected[j] & 254) | mask
				elif a.z == b.z and distance <= 400:
					if expected[i] == 1 and expected[j] != 1 and int(b.w) & 4:
						expected[i] = 2
					elif expected[j] == 1 and expected[i] != 1 and int(a.w) & 4:
						expected[j] = 2
		if kernel.SquadProximity(rows, 100, 2500) != expected:
			push_error("Proximity mismatch for %d squads" % n)
			quit(1)
			return
	var goals := PackedVector4Array([Vector4(-5,0,0,0), Vector4(0,0,-5,0),
			Vector4(-5,0,-6,0), Vector4(1,0,1,0), Vector4(-5,0,-10,0)])
	var groups: PackedInt32Array = kernel.GroupRallies(goals, PackedInt32Array([0,0,1,0,0]))
	if groups != PackedInt32Array([3,1,0,4,1,2,1,3]):
		push_error("Rally boundary, team, distance or stable tie ordering")
		quit(1)
		return
	print("Proximity parity passed")
	quit()
