# Conqueror — Phase 1A White-Box Tactical Sandbox (`DESIGN_SPEC.md`)

## 1. Scope & Architecture Boundaries (Phase 1A)
- **Target Engine:** Godot 4.7.2 (Pure GDScript, Code-First, minimal `.tscn`)
- **Scope:** Flat-ground white-box RTwP (Real-Time with Pause) tactical sandbox.
- **Explicitly Deferred (reserved fields only):** Elevation/contours, rivers, walls, navmesh, morale routing, generals, textured sprites, and formation drag-editor UI. Reserved data hooks: `morale`, `stamina`, `veterancy`, `kills`, `formation_slots`.
- **Hard Decoupling Rule:**
  - `res://src/sim/` contains **zero** `Node` / `Node2D` / `Control` inheritance, **zero** `Input`, rendering APIs, or Godot physics engine nodes.
  - All simulation classes extend `RefCounted` and use an owned `RandomNumberGenerator` instance (never global `randf()`/`randi()`), guaranteeing deterministic results for a given seed.
  - `res://scenes/main.tscn` holds only a root `Node2D` running `res://src/main.gd`, which instantiates renderer, camera, command controller, and HUD in code.

---

## 2. Coordinate System & Time Model
- **Scale:** `PIXELS_PER_METER = 16.0` (`16.0 px = 1.0 m`). Simulation uses meters exclusively; renderer multiplies world positions/radii by `16.0`.
- **World Axes:** Standard Godot 2D orientation (`+X` = East/Right, `+Y` = South/Down). `facing` is in radians with `0.0` pointing along `+X`, so `forward = Vector2.from_angle(facing) = Vector2(cos(facing), sin(facing))`.
- **Squad Local Frame (`slot_offset`):**
  - Local `+X` = **Forward** (along `squad.anchor_facing`; front rank has largest `+x`).
  - Local `+Y` = **Right** (perpendicular 90° clockwise; columns spread along local `y`).
  - World-space slot transform:
    `world_slot = squad.anchor_pos + slot_offset.rotated(squad.anchor_facing)`
  - `generate_grid_slots(count, cols, spacing_x, spacing_y)`:
    - `cols` soldiers per rank across frontage (local `y`, spaced by `spacing_x`).
    - `rows = ceil(count / cols)` ranks deep (local `x`, spaced by `spacing_y`, row `0` at front `+x`).
- **Soldier Collision Radius:** `SOLDIER_RADIUS = 0.45 m` (`7.2 px`).
- **Fixed Timestep:** `FIXED_DT = 1.0 / 30.0 s` driven by an accumulator in `main.gd`.
- **RTwP Time Scales:** `0.0` (Paused), `0.5`, `1.0`, `2.0`. When paused, simulation ticks freeze while camera, selection, orders, and density cycling remain fully active.

---

## 3. Data Schema (`res://src/sim/` & `res://src/data/`)

### Soldier (`RefCounted`)
- `id: int`, `faction: int` (`0` = Blue Player, `1` = Red AI), `squad_id: int`, `type: StringName` (`&"infantry"` | `&"archer"`)
- `pos: Vector2`, `vel: Vector2`, `facing: float`
- `hp: float`, `max_hp: float`, `stamina: float = 100.0`, `morale: float = 100.0`
- `slot_offset: Vector2`, `attack_cd: float`, `alive: bool`, `state: int` (`IDLE=0`, `MOVING=1`, `ENGAGED=2`, `DEAD=3`)
- Reserved hooks: `veterancy: int = 0`, `kills: int = 0`

### Squad (`RefCounted`)
- `id: int`, `faction: int`, `unit_type: StringName`
- `anchor_pos: Vector2`, `anchor_facing: float`
- `target_pos: Vector2`, `target_facing: float`
- `formation_slots: Array[Vector2]`, `soldier_ids: PackedInt32Array`

### Projectile (`RefCounted`)
- `pos: Vector2`, `start_pos: Vector2`, `target_pos: Vector2`, `vel: Vector2`
- `faction: int`, `shooter_id: int`, `damage: float`, `flight_time: float`, `elapsed: float`, `active: bool`

### Unit Baseline Stats (`src/data/unit_defs.gd`)
| Type | `max_hp` | `speed` (m/s) | `melee_dmg` | `melee_range` | `atk_int` | Ranged Stats |
| :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| `infantry` | 100 | 3.2 | 14 | 1.45 m | 1.0 s | `ranged = false` |
| `archer` | 60 | 3.5 | 5 | 1.30 m | 1.2 s | `min=6.0 m`, `max=36.0 m`, `dmg=18`, `int=2.6 s`, `spd=24.0 m/s`, `base_disp=1.8 m` |

---

## 4. Core Simulation Formulas

### Spatial Hash (`src/sim/spatial_hash.gd`)
- Uniform grid with `cell_size = 3.0 m`, rebuilt every tick for all living soldiers using 64-bit integer cell keys.
- Exposes `query_radius(pos, radius)` and zero-allocation `query_radius_into(pos, radius, out_ids)` so steering, separation, melee targeting, and projectile hits avoid $O(N^2)$ scans.

### Steering & Soft-Body Separation (`src/sim/squad_system.gd`, `src/sim/steering_system.gd`)
- Squad anchor translates toward `target_pos` (throttled when heavily engaged in melee) and turns smoothly toward `target_facing`.
- Soldiers seek `world_slot`. Non-force-marching infantry within `3.5 m` of an enemy pull into melee engagement.
- Neighbors within `2 * SOLDIER_RADIUS = 0.90 m` apply soft-body separation velocity plus a bounded position-relaxation nudge (clamped per tick) to prevent overlaps and jitter.
- Finite angular turn rate: soldiers engaged with a frontal enemy hold frontal facing; turning toward flankers/rear attackers is rate-limited so enveloping maneuvers reliably trigger flank/rear damage.

### Melee & Flanking (`src/sim/combat_system.gd`)
- When `attack_cd <= 0`, attacker checks nearest living enemy in `melee_range` within its forward attack arc (`dot(attacker_fwd, dir_to_defender) > 0.2`).
- Flanking multiplier using `dir_to_attacker = (attacker.pos - defender.pos).normalized()` and `defender_fwd = Vector2.from_angle(defender.facing)`:
  - `d = dir_to_attacker.dot(defender_fwd)`
  - Front (`d > 0.35`): `1.0x`
  - Flank (`-0.5 <= d <= 0.35`): `1.4x`
  - Rear (`d < -0.5`): `1.9x`

### Ranged Scatter & Physical Impact (`src/sim/combat_system.gd`)
- Archers fire when `attack_cd <= 0`, no enemy is inside `ranged_min` (`6.0 m`), and a valid target exists within `[6.0, 36.0] m`.
- Ballistic scatter uses owned `rng.randfn(0.0, sigma)` where `sigma = base_dispersion * (0.35 + dist / 25.0)` (clamped to `2.5 * sigma`).
- Upon impact (`elapsed >= flight_time`), Spatial Hash queries living enemy soldiers within `0.65 m` of `target_pos` and damages the closest hit — denser formations naturally take higher hit rates.

---

## 5. Phase 1.5 Dynamic Grouping & Mixed-Arms Rules
- **Everything Belongs to a Squad:** Every living soldier always owns a valid `squad_id` referencing an active squad in `BattleWorld` (looked up in $O(1)$ via `world.get_squad(squad_id)`). Empty squads (0 living soldiers) are automatically removed; no zombie squads or dangling IDs are retained.
- **Mixed-Arms Squads:** A single `Squad` can hold any mix of `infantry` and `archer` soldiers. Combat, steering, speed limits, and rendering all evaluate each soldier's individual `s.type`. `Squad.unit_type` serves purely as a summary label (`&"infantry"`, `&"archer"`, or `&"mixed"`), and squad anchor translation speed uses the minimum speed among living members so slower units are not left behind.
- **Mixed-Arms Formation Convention:** Because squad local coordinates use `+X = Forward` and `+Y = Right`:
  - **Left/Right Wing Split (`split_squad_half`):** Living members are sorted laterally by `slot_offset.y` ascending (tie-break `-slot_offset.x`, `id`) so left and right halves separate without crossing paths.
  - **Melee-Front / Ranged-Rear Layout:** When rebuilding slots for a mixed squad (`detach_soldiers_to_new_squad`, `merge_squads`, or density changes), all melee ranks occupy the front rows (larger `slot_offset.x`) and all ranged ranks occupy the rear rows (smaller `slot_offset.x`), assigned via rank-band local-position sorting to minimize path crossing.
- **Simulation Grouping API (`BattleWorld` / `SquadSystem`):**
  1. `split_squad_half(squad_id: int) -> Array[int]` — splits living members into left/right halves (no-op if `< 2` alive), updating anchors to wing centroids and keeping `anchor_facing` + spacing style.
  2. `detach_soldiers_to_new_squad(soldier_ids: PackedInt32Array, target_pos: Vector2, target_facing: float, has_move_order: bool = true) -> int` — detaches any valid same-faction subset (single or cross-squad) into a new squad; optimizes full-squad selection by reusing the original squad; cleans up emptied source squads and preserves remaining source squads' `target_pos`/`target_facing`.
  3. `merge_squads(squad_ids: PackedInt32Array) -> int` — merges 2+ same-faction living squads into the first valid squad ID, removes secondary squads, updates centroid, and rebuilds mixed-arms slots.
- **Dual-Level Selection & Controls (`CommandController`):**
  - Mutually exclusive `selected_squad_ids` vs `selected_soldier_ids`.
  - `Tab` toggles Squad Select / Soldier Micro mode; `Alt + LMB` (click or box-drag) also directly selects individual soldiers; `Esc` clears selection.
  - Soldier selection + RMB (click or drag) previews and executes `detach_soldiers_to_new_squad(...)`, then auto-selects the new squad.
  - Hotkeys: `G` (detach selected soldiers in place), `X` (split selected squad(s) in half), `M` (merge 2+ selected squads).

---

## 6. Phase 2A Terrain System (`src/sim/terrain_field.gd`, `terrain_generator.gd`)
- **Grid Representation (`TerrainField`, pure `RefCounted`):**
  - Default bounds: `origin = Vector2(-80.0, -55.0)`, `cell_size = 2.0 m`, `81 × 56` grid points (`160 m × 110 m`).
  - Data arrays: `height_grid: PackedFloat32Array` (elevation `0–22 m`), `water_depth_grid: PackedFloat32Array`, `water_flow_grid: PackedVector2Array`, plus pure-data metadata `river_centerline`, `river_half_widths`, `fords`.
  - Flat fast-path (`is_flat = true` by default in `BattleWorld`) ensures zero overhead and bit-exact compatibility with Phase 1A/1.5 flat-map tests.
- **Passability & Queries:**
  - Bilinear interpolation for `get_height(pos)`, `get_water_depth(pos)`, `get_water_flow(pos)`; central difference for `get_gradient(pos)`.
  - Thresholds: `CLIFF_GRADIENT = 0.85` (~40°), `DEEP_WATER_DEPTH = 1.0`, `SHALLOW_WATER_MIN = 0.05`.
  - Terrain kinds: `"land"`, `"ford"` (`0.05 < d <= 1.0`), `"deep_water"` (`d > 1.0`), `"cliff"` (`|grad| > 0.85`).
  - `is_passable(pos) = not is_cliff(pos) and not is_deep_water(pos)`.
- **Movement & Hard Blocking (No A* yet — reserved for Phase 2B):**
  - Directional slope `s = move_dir.dot(grad)`:
    `slope_factor = clamp(1.0 - 0.85 * max(0.0, s) + 0.25 * max(0.0, -s), 0.35, 1.20)`
  - Shallow water (ford): speed multiplied by `0.48`, plus drift `water_flow * 0.45`.
  - Deep water & cliffs: candidate moves into impassable cells slide along the boundary tangent via `get_impassable_normal(pos)` or halt at the passable edge; fallback push rescues any squeezed unit back to passable ground.
- **Terrain Combat Modifiers:**
  - Height difference `dh = H(attacker) - H(defender)`:
    - Melee height multiplier: `clamp(1.0 + dh * 0.12, 0.75, 1.35)`
    - Ford ("半渡而击"): defender in shallow water takes `1.35x` melee damage; attacker in shallow water deals `0.80x` melee damage.
    - Archer effective max range: `base_ranged_max + clamp(dh * 1.5, -4.0, 10.0)`
    - Archer dispersion multiplier: `clamp(1.0 - dh * 0.03, 0.80, 1.15)`

---

## 7. Phase 2B Terrain-Aware A* Pathfinding & Chokepoint Passage (`src/sim/nav_grid.gd`)
- **Unified Navigation Grid (`NavGrid`, pure `RefCounted`):**
  - Matches `TerrainField` coordinates (`cell_size = 2.0 m`, `81 × 56`), rebuilt automatically when `terrain_version` or `structure_version` changes, with an `extra_blocked: PackedByteArray` hook reserved for Phase 3 walls/gates/breaches.
  - **Cell Base Costs:** flat land = `1.0`; sloped passable land = `1.0 + 1.2 * |grad|`; shallow ford = `2.4`; impassable deep water / cliff / blocked = `0` (`passable = 0`).
  - **Clearance Penalty:** cells within 1-cell Chebyshev distance of an impassable cell add `+1.8`, and within 2 cells add `+0.5`, naturally centering routes through fords and mountain passes.
- **8-Direction Binary Min-Heap A*:**
  - Deterministic binary min-heap + stamp-reset `g_score` / `came_from` / `closed` packed arrays (zero per-search allocation).
  - **No Diagonal Corner Cutting:** diagonal moves `(dx, dy)` require both cardinal neighbors `(x+dx, y)` and `(x, y+dy)` to be passable.
  - Edge cost: `step_len * base_cost[next] + 1.5 * max(0, dh) / step_len`, with admissible Octile heuristic (`base_cost >= 1.0`).
  - **Start/Goal Tolerance & Unreachable Behavior:** impassable start/goal coordinates snap via spiral search (radius 10 cells) to the nearest passable cell; if start and goal are completely disconnected, A* returns a deterministic partial path to the closest explored passable cell to the goal.
  - **Safe String-Pulling (`smooth_path`):** greedily straightens waypoints only when dense `0.5 m` samples remain 100% passable and do not cut into significantly higher-cost hazard margins.
- **Waypoint Following, Cohesion Wait & Slot Retraction:**
  - Unified entry `BattleWorld.issue_squad_move_order(squad_id, target_pos, target_facing, force_march, append)` supports `Shift + RMB` waypoint queueing and compacts dead soldiers out of formation on fresh orders.
  - Squad anchor advances waypoint-to-waypoint, faces the march direction on intermediate legs, transitions to `final_facing` near arrival, and gently throttles if stragglers lag behind in slow terrain.
  - **Chokepoint Slot Retraction:** if a soldier's ideal `world_slot` lands on impassable ground (riverbank/cliff), 5-step bisection toward `squad.anchor_pos` retracts `effective_slot` to the nearest passable point so wide formations funnel through narrow fords/gates and re-expand after clearing.
  - **Living-Only Tactical Ghosts:** `TacticalOverlayLayer` and `CommandController` previews strictly render only surviving soldiers' slots, eliminating phantom ghost dots for fallen soldiers.

---

## 8. Warm Paper Wargame Visual Palette & Phase 3 Fortress Siege System

### Warm Paper Wargame Palette (`src/render/render_constants.gd`)
- **Elevation Hypsometric Ramp:** `0 m` `#F2EFE9` → `6 m` `#E8E2D6` → `12 m` `#DDD5C5` → `18 m+` `#CFC5B2`
- **Grid & Topographic Lines:** `10 m` Grid `#DFD9CD` (45% alpha); Minor contours `#B9B0A0` (`1.0 px`); Major contours `#867C6D` (`1.8 px`); Cliff hachures `#6E5F54`
- **Water:** Deep river `#5C7C96` (bank `#466278`); Shallow ford `#9CB6C9` (flow chevrons `#E3EDF4`)
- **Fortifications:** Wall walkable top `#C7C2B8`; Outer parapet/crenellations `#464A50` + shadow `rgba(0,0,0,0.16)`; Gate wood/iron `#8A6046`; Siege ladder `#A97C50`; Rubble breach `#9E9589`
- **Armies & Tactical UI:** Blue `#2A5C8A`, Red `#B8423D`, Selection/Path Amber Gold `#D4962A`, Tactical Ghost `#3D6E96`, Impassable Alert `#C44545`

### Phase 3 Thick-Walled Fortress System (`src/sim/fortress_system.gd`)
- **World-Coordinate Structures (infinite-map ready):**
  - `WallSegment`: oriented bounding box (`center`, `half_length`, `half_thickness = 2.0 m` for walls / `2.8 m` for corner bastions, `angle`, `outward_normal`, `kind = &"wall" | &"gate" | &"tower"`, `base_height`, `wall_height = 5.5 m` / `6.2 m`, `hp`, `max_hp`, `is_breached`).
  - `WallRamp`: continuous-slope ground-to-wall-top connector (`start_pos`, `end_pos`, `half_width = 2.2 m` inner stone ramp / `1.35 m` outer siege ladder, `is_ladder`, `base_height`, `top_height`).
  - `Fortress`: rectangular castle factory (`42 m × 34 m`, 4 corner bastions, 6 m gate, 2 inner ramps, central Keep with `keep_radius = 7.0 m` and `capture_progress ∈ [0, 100]`).
- **Unified Effective Height & Step Rules (`BattleWorld`):**
  - `get_effective_height(pos)` merges terrain elevation, intact wall/tower tops (`base + wall_height`), smooth ramp/ladder interpolation, and breached rubble (`terrain + 0.35 m`).
  - `MAX_STEP_HEIGHT = 2.0 m`. `can_step_between(a, b)` blocks closed gates, deep water/cliffs, and sheer wall drops unless connected via a `WallRamp`.
- **Siege Navigation, Combat, Ladders & Capture:**
  - `NavGrid.rebuild(terrain, fortresses)` encodes `eff_height`, `is_ramp`, `is_ladder`, `is_rubble` and enforces height-step connectivity on every A* edge and `smooth_path` sample (costs: wall top `1.0`, inner ramp `1.8`, siege ladder `3.2`, rubble `1.9`).
  - Melee requires `|eff_h(a) - eff_h(b)| <= 2.2 m`; archers use `get_effective_height` so wall-top defenders enjoy `+5.5 m` high-ground range & accuracy bonuses.
  - Infantry adjacent (`<= 2.2 m`) to an enemy gate deal `12.0` siege damage (or `6.0` to targeted enemy walls); breaching triggers `mark_structure_dirty()`, Layer 1 redraw, `NavGrid` rebuild, and automatic attacker repathing.
  - `deploy_ladder_for_squad(squad_id)` (`L` key) erects an outer siege ladder (`0.45x` climbing speed) against an adjacent intact enemy wall.
  - Keep capture progresses at `min(20.0, 6.0 + 0.6 * net_advantage) / s` until `capture_progress >= 100.0` (`captured = true`).

---

## 9. Layered Rendering Architecture (`res://src/render/`)
To support terrain, walls, and character overlays without re-architecting, dynamic per-frame vector redrawing is replaced by a permanent **5-layer pipeline** coordinated by `BattlefieldView`:

| Layer | Script | `z_index` | Update Cadence | Responsibility |
| :---: | :--- | :---: | :--- | :--- |
| **0** | `terrain_layer.gd` + `contour_builder.gd` | `0` | On `world.terrain_version` change only | Warm-paper hypsometric texture, Marching Squares minor (`2 m`) / major (`6 m`) contours, rivers, ford markers & flow chevrons, cliff hachures, and `10 m` grid |
| **1** | `structure_layer.gd` | `10` | On `world.structure_version` change only | Thick walls, corner bastions, crenellations, shadows, wooden gates, stone ramps, siege ladders, rubble breaches, and Keep pedestal |
| **2** | `tactical_overlay_layer.gd` | `20` | Only when tactical overlays or siege HP/capture bars are active | Selected squad A* paths, living-only ghost dots, final facing arrows, damaged gate/wall HP bars, and Keep capture progress rings |
| **3** | `entity_batch_layer.gd` | `30` | Every frame (`MultiMeshInstance2D`) | GPU-instanced soldiers (bucketed dynamically by `soldier.type`), selection rings, damaged-only HP bars, and flying arrows |
| **4** | `interaction_overlay.gd` | `40` | Only during active drag/box interaction | Left-click selection box & right-click move/detach facing + slot previews (red warning cue if target lands on deep water/cliff/closed gate) |

### Version-Based Dirty Sync Contract
- `BattleWorld` exposes pure integer counters `terrain_version: int = 1` and `structure_version: int = 1` along with `mark_terrain_dirty()` and `mark_structure_dirty()` (also incremented on `reset()`, `set_terrain()`, ladder deployment, and wall/gate breaches).
- `TerrainLayer` and `StructureLayer` compare against their `last_*_version` and return immediately on unchanged frames (zero redundant redraws during normal combat).

### Dual-Source Sprite Registry (`sprite_registry.gd`)
- Lookup priority for `get_texture(key: StringName) -> Texture2D`:
  1. In-memory `_cache[key]`;
  2. External asset override: automatically loads `res://assets/sprites/<key>.svg` or `res://assets/sprites/<key>.png` if present;
  3. One-time startup CPU SDF pre-bake (`128x128`, `FORMAT_RGBA8`, 1.5 px `smoothstep` anti-aliasing + `generate_mipmaps()`).
- **Orientation Convention:** All directional sprites face **`+X` (right)** at `facing = 0.0`, aligning directly with `Transform2D(soldier.facing, soldier.pos * PIXELS_PER_METER)`.
- **Pre-baked Keys:** `&"infantry"`, `&"archer"`, `&"arrow"`, `&"hp_bar"` (bright/white body + dark outline for `MultiMesh` `instance_color` tinting), plus `register_procedural_baker(key, callable)` for future unit/badge extensions.
- **MultiMesh Capacity Rule:** Every `MultiMesh` sets `transform_format = TRANSFORM_2D` and `use_colors = true` before `instance_count`, uses power-of-2 grow-only capacity (never shrinks per frame), and sets `visible_instance_count = active_count` each frame.

---

## 10. Phase 3.5 Infinite Streaming World & Swiss Relief Wargame Upgrade

### Stateless Infinite Terrain Generator (`src/sim/world_gen.gd`)
- Pure `RefCounted` using deterministic `FastNoiseLite` channels to evaluate any world coordinate `(x, y)` in meters in $O(1)$:
  - **Erosion / Plain Mask `E(p)`**: ultra-low-frequency smooth Simplex (`smoothstep(0.45, 0.72, E)`) keeps ~50–55% open maneuverable plains/valleys and raises mountains elsewhere.
  - **Domain-Warped Ridged Mountains `M(p)`**: warped `1.0 - abs(noise)` shaped by `pow(ridge, 1.55)` produces meandering ridges, passes, and local cliffs (`0–22 m`).
  - **Zero-Contour Infinite Continuous Rivers `R(p)`**: warped smooth scalar field with Euclidean distance approximation `river_dist = abs(R) / max(|grad(R)|, 0.0014)` enforcing uniform river half-width (`5.2–7.3 m`), smooth valley carving so contours curve into valleys, natural downstream flow tangent (`grad(R)` rotated 90° CCW), and mid-frequency periodic ford modulation (`~65–100 m` interval, `16–22 m` shallow crossings at depth `0.50–0.65`).
  - **Woodland Decorative Weight `F(p)`**: filters dry gentle slopes (`h ∈ [1.5, 11.5] m`, slope `< 0.35`, away from water/camp/fortresses) for pure-visual stippled tree clusters.
  - **Spawn Safe Zone & Fortress Plateaus**: `(0, 0)` within `45 m` is smoothed into open dry camp ground; `fill_chunk` queries the `3×3` macro neighborhood and flattens each fortress footprint (`+4 m` margin) into a level plateau with a `10 m` transition skirt.

### Macro-Grid Fortress Placement Planner (`src/sim/macro_world_planner.gd`)
- Divides the infinite plane into `MACRO_CELL_SIZE = 220.0 m` cells (cell `(0, 0)` centered on `(0, 0)` reserved for player camp; `(1, 0)` prioritizes a Tier 1 frontier outpost `~104–134 m` East).
- Ordinary cells sample `7 × 7` candidates inset by `38 m` (guaranteeing `>= 76 m` center spacing between any two fortresses) and score military-geographic suitability:
  - Hard reject (`-INF`) on deep water, cliff, or `< 19 m` from river center;
  - **Ford Control Bonus** (up to `+42`) when a shallow ford lies within `24–58 m` (`&"ford_bastion"`, gate oriented toward the ford);
  - **Gentle High-Ground Bonus** (`+25` for `h ∈ [2.5, 9.0] m`, slope `< 0.28`), with steep-slope penalty and wilderness breathing room when no strong candidate exists.
- **Distance-Scaled Tiers (`tier = clamp(1 + int(dist / 260), 1, 3)`):**
  - Tier 1 (`36×30 m`, gate HP `550`, ~90 defenders) → Tier 2 (`44×36 m`, gate HP `850`, ~148 defenders) → Tier 3 (`52×42 m`, gate HP `1200`, ~200 defenders), with archetype variants `&"ford_bastion"`, `&"ridge_citadel"` (thicker walls, more archers), and `&"plains_fortress"` (larger footprint, heavier infantry) plus deterministic double-dashed `approach_road`.

### Streaming TerrainField, Sliding-Window NavGrid & Lazy Activation
- `TerrainField` supports dual `Mode.FIXED_GRID` (100% legacy compatible) and `Mode.INFINITE_STREAM` (`64 m × 64 m`, `33 × 33` vertex `TerrainChunk`s with shared edges for C0 cross-chunk continuity and `MAX_CACHED_CHUNKS = 120` LRU eviction).
- `NavGrid` maintains a `200 m × 200 m` (`101 × 101`, `16 m`-aligned) sliding window in streaming mode, realigning automatically when focus drifts `> 48 m`; out-of-window goals clamp along the ray onto the safe inner border while `Squad.long_goal_pos` seamlessly chains multi-window marches.
- `BattleWorld.update_infinite_streaming(focus_points)` lazily instantiates fortresses & tiered garrisons within `240 m` of camera/armies and preserves player-captured fortresses permanently.

### Swiss Relief Wargame Visual Upgrade (Zero External Assets)
- **Layer 0 (`terrain_layer.gd` + `contour_builder.gd`)**: in infinite mode manages chunked `ChunkVisualNode` children with a strict **per-frame bake budget (`MAX_BAKES_PER_FRAME = 2`)** and 4-ring eviction. Each `128 × 128` chunk texture is baked purely via bilinear interpolation of its `33 × 33` simulation grid (zero per-pixel noise): NW Swiss sunlight hillshading (`normalize(-0.65, -0.65, 0.42)`, `#FFF6DE` sunlit cream / `#6C7D94` slate shade), `±2.5%` deterministic parchment grain, 3-band water (`#D9D2C4` shore → `#8EAAC0` shallow → `#51708A` deep + inner water ripple), Marching Squares contours, cliff hachures, ford chevrons, woodland stippling, and double-dashed ancient roads.
- **Layer 1 (`structure_layer.gd`)**: unified SE shadows, inner parapet lines, masonry seam ticks, octagonal stepped corner bastions, and deterministic courtyard miniature pitched-roof cottages (`#A67563` terracotta / `#7F868C` slate, pure visual).
- **Layer 3 (`sprite_registry.gd`)**: upgraded `128 × 128` chess-piece SDF sprites with soft ground contact shadows, infantry helmet dome highlight & curved rimmed shield, hooded archer cloak with curved bow/string/quiver, and feathered iron-head arrows.

---

## 11. Phase 3.8 Sustainable Campaign Logistics, Economy & Unified Fortress Queue

### Data-Driven Configuration (`src/data/logistics_defs.gd`)
- **Global Economy & Army Cap:** `INITIAL_COIN = 180.0`, `BASE_ARMY_CAP = 180`, `CAP_PER_TIER = {0: 0, 1: 35, 2: 50, 3: 65}`, hard ceiling `MAX_ARMY_CAP = 420`, and one-time capture bounties `CAPTURE_BOUNTY_BY_TIER = {1: 140, 2: 240, 3: 380}`.
- **Unit Recruitment Table (`UNIT_RECRUIT_DEFS`):**
  - `&"infantry"`: `4.0` coin, `1.0` manpower, batch `25` (`4.5 s`);
  - `&"archer"`: `5.0` coin, `1.0` manpower, batch `20` (`5.0 s`).
- **Archetype Specialization (`get_fortress_profile(archetype, tier)`):**
  - `&"camp"` (Tier 0 player forward supply camp at `(0, 0)`, wall-less, `supply_radius = 24 m`, `1.2 coin/s`, `30` manpower, `0.35/s`): guarantees startup healing & reinforcement fallback.
  - `&"ford_bastion"` (渡口关城): `1.40x` coin income, `+4.0 m` supply radius.
  - `&"plains_fortress"` (平原重镇): `1.50x` max manpower & regen, `0.85x` infantry coin cost.
  - `&"ridge_citadel"` (山隘堡垒): `1.40x` garrison heal speed, `0.85x` archer coin cost.

### Simulation Hooks & Unified Logistics System (`src/sim/logistics_system.gd`)
- **`Soldier.last_combat_time`**: stamped on melee attack, arrow shot, siege attack, and any damage taken.
- **`Squad.target_composition` & `get_reinforce_deficits(world)`**: tracks expected full-strength unit mix across spawn, split, detach, and merge; supports partial or full one-click reinforcement while preserving every surviving veteran's `id`, `slot_offset`, `veterancy`, and `kills`.
- **Unified Fortress Task Queue (`Fortress.task_queue`, cap 3):** advances head task deterministically per `FIXED_DT` (`&"raise_squad"` spawns new squad on safe ground near `keep_pos`; `&"repair_fortress"` restores breached/damaged walls & gates, strips enemy ladders, and emits exactly one `world.mark_structure_dirty()` + `NavGrid` rebuild); `cancel_last_task()` refunds 100%.
- **Dual-Layer Out-of-Combat Healing (batched every 5 ticks, `OUT_OF_COMBAT_DELAY = 8.0 s`):**
  - **Garrison Supply Ring**: heals at `9.0 * heal_mult / s` up to `100%` HP and restores stamina at `18.0 / s` (suppressed if Keep is actively contested).
  - **Field Rest**: stationary (`|vel| <= 0.25 m/s`), zero living enemies within `16 m`, heals at `0.9 / s` capped at `60%` HP.

### Layer 2 Fortress Overlays & UI (`tactical_overlay_layer.gd`, `fortress_panel.gd`, `hud_overlay.gd`)
- Layer 2 renders faction pennants, selected friendly supply rings, and active queue progress bars under strict dirty-fingerprint gating (zero idle redraws).
- Clicking a friendly fortress/camp (when not hitting units) or pressing `F` opens the compact bottom-right `FortressPanel` (`B` quick-reinforces nearby depleted squads, `Esc` closes); top-left HUD displays live coin, income rate, and army cap.

---

## 12. Verification Tests
- [test_phase1_sim.gd](res://tests/test_phase1_sim.gd) (`seed = 42`): 500-soldier scale & stability, formation density vs. ranged lethality, flanking/rear envelopment, determinism.
- [test_phase1_5_grouping.gd](res://tests/test_phase1_5_grouping.gd) (`seed = 42`): `split_squad_half`, cross-squad mixed detach, full-detach optimization & empty cleanup, mixed `merge_squads`.
- [test_render_pipeline.gd](res://tests/test_render_pipeline.gd) (`seed = 42`): `SpriteRegistry` SDF pre-bake & caching, static/semi-static zero redundant redraws, 500-soldier `MultiMesh` batching & grow-only capacity, stationary 60-frame GPU zero-leak & Zoom LOD checks.
- [test_phase2_terrain.gd](res://tests/test_phase2_terrain.gd) (`seed = 42` / `101`): deterministic river-valley generation & gradient query, slope speeds & deep-water/cliff blocking, high-ground melee/archer & ford combat modifiers, Marching Squares contours & Layer 0 zero redundant redraws.
- [test_phase2b_pathfinding.gd](res://tests/test_phase2b_pathfinding.gd) (`seed = 42` / `101`): cross-river automatic ford routing & 90%+ crossing, cliff detour with zero diagonal corner cutting & 0.5 m passable verification, impassable goal snapping & 50-query A* benchmark, living-only ghost slot consistency.
- [test_phase3_siege.gd](res://tests/test_phase3_siege.gd) (`seed = 42` / `202`): wall height isolation & ramp ascent, gate breach -> dirty version -> NavGrid rebuild -> 80%+ entry, outer siege ladder deployment & 70%+ wall-top ascent, Keep capture & Layer 1 zero redundant redraws, 300-soldier siege benchmark.
- [test_perf_spikes.gd](res://tests/test_perf_spikes.gd) (`seed = 42` / `202`): 600-tick 300-soldier siege frame-spike stress test with unreachable-fortress order floods, simultaneous ladder deploy + gate breach, and Layer 0/1 zero-leak redraw checks.
- [test_phase3_5_infinite.gd](res://tests/test_phase3_5_infinite.gd) (`seed = 303` / `42`): stateless terrain determinism & cross-chunk seam continuity, macro fortress geographic suitability/spacing/plateau flatness/tier scaling, sliding-window A* long-range march & lazy streaming, per-frame chunk bake budget (`<= 2`), zero idle rebake, Swiss texture & SDF sprite validation, and 300-soldier infinite-mode benchmark.
- [test_phase3_8_logistics.gd](res://tests/test_phase3_8_logistics.gd) (`seed = 42` / `303`): 8s combat lock & dual-layer field/garrison healing, archetype economy & one-time capture bounty + army cap ceiling, unified recruitment queue & veteran-preserving reinforcement, fortress repair + ladder cleanup + Layer 1/2 zero-leak redraw checks, and 300-unit infinite telemetry check.
- [test_phase4a_cavalry_morale.gd](res://tests/test_phase4a_cavalry_morale.gd) (`seed = 42` / `202`): cavalry inertia/charge build-up & terrain suppression, wall/ramp/ladder prohibition & `ground_region_id` O(1) fast rejection, braced shieldwall frontal counter vs. rear breakthrough, local morale contagion & 4-state hysteresis + `SHATTERED` garrison recovery, cavalry recruitment + 128×128 SDF sprite + 300-unit paused zero-leak benchmark.
- [test_phase4b_fog_of_war.gd](res://tests/test_phase4b_fog_of_war.gd) (`seed = 42` / `101`): unexplored parchment & persistent chunked exploration memory, captured friendly gate passage (player inf/cav passable, enemy blocked), two-tier visibility (`CLEAR`/`OBSCURED`/`HIDDEN`) + dense forest attenuation + ranged fire exposure, mountain ridge blind spot vs. flat fortress wall occlusion vs. `+15 m` mountain direct courtyard overlook, cavalry close-range fortress recon (`0% -> 40% OBSCURED -> 100% CLEAR -> 30s fresh -> 3.5%/s decay`), and `FogOfWarLayer` 60-frame paused zero-upload GPU hygiene + 300-unit 5Hz benchmark.

---

## 13. Phase 4A: Shock Cavalry Kinematics & Local Morale Contagion Field

### Cavalry Kinematics, Charge & Anti-Cavalry Bracing (`unit_defs.gd`, `SteeringKernelCs.cs`, `CombatKernelCs.cs`, `NavGridCs.cs`)
- **Unified Kinematics**: `UnitDefs` defines `radius`, `mass`, `turn_rate`, `accel`, `is_mounted`, `can_climb_walls`, `can_brace`, `brace_reflect_ratio`, and charge parameters (`cavalry`: `max_hp=135`, `radius=0.62`, `mass=2.6`, `speed=7.4`, `turn_rate=2.6`, `accel=5.6`, `melee_damage=13.0`, `charge_damage_base=34.0`, `charge_knockback=2.6`, `charge_morale_shock=24.0`, `charge_cd=4.0`).
- **Mass/Radius Separation & Inertia**: Spatial separation scales push displacement by `other_mass / (my_mass + other_mass)`. Cavalry turns at finite `turn_rate = 2.6 rad/s` with sharp-turn (`> 45°`) speed attenuation.
- **Charge Build-Up**: Straight galloping at `speed >= 0.68 * max_speed` accumulates `charge_dist_accum` over `13.0 m` (`+25%` downhill); shallow water (`0.40x` speed), breached rubble, and steep uphill (`dot > 0.18`) immediately suppress charge to `0`.
- **Infantry Bracing & Charge Impact**: Stationary `STEADY` infantry with `>= 1` ally within `2.2 m` builds `brace_factor` (`+1.5/s`, decays `-3.0/s`). Frontal cavalry impact (`d > 0.35`) against `brace_factor >= 0.60` infantry deals `0.30x` chip damage and reflects `charge_damage_base * charge_level * 0.55` back onto the cavalry (`vel *= 0.2`, `BRACED_COUNTER_CAV_SHOCK = 12.0`). Non-braced/flank/rear impacts deal `charge_damage_base * charge_level * slope_mult * flank_mult * water_mult`, apply mass-scaled `knockback_vel` (`exp(-7.5*dt)` decay), deflect target facing, and inflict `24.0 * charge_level * flank_mult` morale shock.
- **Fortress Wall Prohibition & `ground_region_id`**: `NavGrid` & `NavGridCs` compute `is_wall_top` and `ground_region_id` (excluding wall tops, ramps, and ladders, while keeping breached gates/walls passable) so mounted cavalry targeting walls or closed fortresses are rejected in O(1) without full-map A\* flooding.

### Local Morale Contagion Field & 4-State Hysteresis (`morale_defs.gd`, `morale_system.gd`)
- **4 States**: `STEADY (0)`, `SHAKEN (1)`, `ROUTING (2)`, `SHATTERED (3)` with hysteresis (`SHAKEN < 50 / >= 56`, `ROUT < 18 / RALLY >= 45`, 2nd rout or `<= 3` -> `SHATTERED`, garrison recover `>= 60` or field `> 65m` & `>= 75`).
- **Instant Shocks**: melee front/flank/rear (`1.2 / 4.5 / 8.5`), arrow (`3.5`), ally death within `4.5m` (`5.5`), wall/gate breach within `30m` (`12.0`), braced counter (`12.0`).
- **5-Tick Spatial Field**: routing ally contagion (`5.5m`, `-2.2/ally`, cap `-9.0/s`), squad collapse (`>= 60%` routing -> `-3.5/s`), surrounded (`-4.5/s`), outnumbered (`-2.2/s`), wall/high-ground (`+2.5/s`), shallow-water combat (`-3.5/s`), out-of-combat field (`+3.5/s`, capped `80` after rout) and garrison (`+14.0/s`) recovery. Reserved Phase 4B/4C hooks: `routed_count`, `engaged_steady_time`, `command_morale_regen`, `command_shock_mult`, `veteran_aura_bonus`.

---

## 14. Phase 4B: 2.5D Fog of War, Optical Attenuation, Cavalry Recon & Friendly Gate Passage

### Friendly Gate Passage (`fortress_system.gd`, `FortressFieldCs.cs`, `NavGridCs.cs`, `SteeringKernelCs.cs`)
- `is_blocked_by_closed_gate(pos, mover_faction = 0)` and `SampleEffectiveHeightAndFlags(..., moverFaction = 0)` allow units to pass freely through intact gates owned by their own faction (`seg.faction == mover_faction`), while intact enemy gates remain closed and impassable.
- Upon fortress capture (`owner_faction = 0`, `seg.faction = 0`), `mark_structure_dirty()` triggers `NavGrid` rebuild so both player infantry and cavalry can enter and exit captured player fortresses seamlessly through intact gates while enemies remain blocked.

### 2.5D Elevation LOS & Forest Optical Attenuation (`vision_defs.gd`, `vision_system.gd`, `VisionKernelCs.cs`)
- **4 Visibility States**: `UNEXPLORED (0)` (unmapped parchment), `HIDDEN (1)` (explored blind spot), `OBSCURED (2)` (`0.12 <= clarity < 0.48`, fuzzy contact marker), `CLEAR (3)` (`clarity >= 0.48`, exact unit rendering).
- **Persistent Exploration Memory**: Chunked `64 m × 64 m` (`16 × 16` cells @ `4.0 m`, `256 B/chunk`) `explored_chunks` dictionary shared across `INFINITE_STREAM` and `FIXED_GRID`.
- **5Hz Representative-Observer 128-Ray Scan**: Collects ~10–25 viewpoints (squad centroids + 2 flank endpoints if span `> 14 m` + friendly camp/fortress keep & corner towers) and marches 128 polar rays (`2.0 m` step) over flat cached `eff_height_buf`, `wall_block_buf` (including intact closed gates), and `forest_buf` (accelerated in C# via `VisionKernelCs.cs`):
  - Geometric LOS: `target_slope = (h_cell + 1.7 - obs_eye_z) / s >= max_slope`, with high-ground horizon bonus `min(40.0, max(0, obs_gnd - h_cell) * 2.2)` allowing mountain summits (`+15 m`) to directly overlook fortress courtyards without cavalry recon.
  - Canopy-aware forest attenuation: `ray_z <= h_cell + 4.5` and `f_cell > 0.30` accumulates `step * 0.062 * f_cell` with early exit; targets inside dense forest suffer `-0.22` concealment, while recent ranged fire (`<= 3.0 s`), full cavalry charge dust (`+0.20`), and `< 7.0 m` same-tier proximity expose hidden units.
- **Cavalry Close-Range Fortress Recon**: Friendly non-routing cavalry within `20 m` of an enemy fortress wall accumulate `intel_progress` (`19.0%/s` moving, `10.5%/s` idle, up to `1.5x` cooperative bonus): `>= 40%` unlocks `OBSCURED` interior contact markers & explores the interior; `100%` unlocks `CLEAR` visibility with `30 s` freshness (`intel_fresh_timer`), decaying at `3.5%/s` once cavalry withdraw beyond `28 m`.
- **Symmetric Fair AI & Render Layer (`fog_of_war_layer.gd`, `entity_batch_layer.gd`, `tactical_overlay_layer.gd`, `hud_overlay.gd`)**:
  - Player units do not auto-target `HIDDEN` enemies; enemy AI checks `evaluate_point_los(...) >= OBSCURED_THRESHOLD` (or recent `6 s` combat) before intercepting hidden Blue flankers.
  - `FogOfWarLayer` (`z_index = 15`) uses **1 Draw Call** (single reused `96 × 64` `RG8` `ImageTexture` updated in-place + 25-line 2D parchment/grid/fog shader), guaranteeing **0 texture uploads** when paused & stationary. Hotkey `V` toggles `world.fog_of_war_enabled`.


---

## C# + GDScript Hybrid Architecture & Multithreading Policy (Active)

Starting from Godot 4.7.2 Mono (`.NET 8/9` SDK, `Conquerer.csproj` / `Conquerer.sln`), the project enforces a **Hybrid C# Compute Core + GDScript Orchestration** split:

1. **All multithreaded & high-complexity computation lives in `src/sim_cs/` (namespace `Conquerer.Sim`)**:
   - [SimKernel.cs](res://src/sim_cs/SimKernel.cs): Single-boundary-call tick orchestrator exposing `StepAll`, `QueryProjectileHit`, `QueryRadiusIds`, `HasEnemyNear`, and version-gated environment sync (`0 ms` on steady ticks).
   - [FlatSpatialHash.cs](res://src/sim_cs/FlatSpatialHash.cs): Zero-allocation 4096-bucket flat SoA linked-list spatial hash with lock-free read-only queries (`stackalloc Span<int>`) and uncapped native `FindEngagementTargets`.
   - [TerrainFieldCs.cs](res://src/sim_cs/TerrainFieldCs.cs) & [FortressFieldCs.cs](res://src/sim_cs/FortressFieldCs.cs) & [NavGridCs.cs](res://src/sim_cs/NavGridCs.cs): Immutable thread-safe SoA/struct mirrors of terrain grids/chunks, fortress OBB walls/gates/ramps (with `inner_clear_rect` courtyard fast-reject), and per-squad FlowFields.
   - [SteeringKernelCs.cs](res://src/sim_cs/SteeringKernelCs.cs) & [CombatKernelCs.cs](res://src/sim_cs/CombatKernelCs.cs): Multi-threaded `Parallel.ForEach(Partitioner.Create(...))` simulation passes with strict **read-input / write-own-index** separation and deterministic sequential resolution (`0..n-1`), guaranteeing bit-exact determinism across any CPU core count.
2. **GDScript Bridge & Required C# Runtime**:
   - [cs_sim_bridge.gd](res://src/sim/cs_sim_bridge.gd) bridges `BattleWorld` to `SimKernel.cs` with pre-allocated `Packed*Array` staging buffers. Godot .NET and a built C# assembly are required to start a battle.
   - `src/sim_cs/` strictly follows the same simulation decoupling boundary: **zero** `Node`, `Control`, `Input`, or rendering APIs.
3. **Future Rule**:
   - Any new multithreaded, O(N×K), graph-search (A\*/FlowField/AI planner), procedural chunk baking, or heavy physics/morale/formation math module MUST be implemented in C# under `src/sim_cs/`.
   - UI panels (`src/ui/`), camera/input orchestration (`src/input/`), and high-level scene wiring (`src/main.gd`) remain concise GDScript.

### Build and run

Use Godot 4.7.2 .NET with a .NET SDK capable of building `net8.0` and the .NET 8 runtime. Run these commands from the project directory. Set `$godot` to the path of the Godot .NET console executable on Windows.

```powershell
dotnet build Conquerer.csproj
& $godot --headless --path . --editor --import
& $godot --headless --path . --quit-after 4
& $godot --headless --path . --script res://tests/test_unit_resource_stats.gd
& $godot --headless --path . --script res://tests/test_infinite_terrain_residency.gd
& $godot --headless --path . --script res://tests/test_infinite_terrain_residency.gd -- --campaign
```

The project uses the standard NuGet feed. If package restore requires the bundles included with your Godot .NET installation, register its `GodotSharp/Tools/nupkgs` directory as a NuGet source in your user configuration.

```powershell
dotnet nuget add source "<Godot .NET installation>/GodotSharp/Tools/nupkgs" --name GodotLocalNupkgs
```

The unit resources in `assets/data/units/` define unit stats. Each battle reset loads their movement and combat values into the native kernel. Spawn rules and vision use the same resources in GDScript. Formation spacing can still be specified by a scenario when it needs a custom deployment.

### Infinite-world residency

- Terrain and site layout are regenerated from the seed. GDScript terrain and the site planner each keep at most 256 entries, and hydrology keeps at most 16 basins. Rendering maintains its own view-based chunk pool.
- The native terrain mirror holds the current navigation window with a sampling margin and the 3×3 chunk neighborhoods of active squads and their living soldiers. A camera-only chunk stays in the rendering and GDScript caches. Updating the working set drops obsolete chunks before loading missing ones. Its size depends on concurrent troop spread and the current window, independent of travel history.
- Squad IDs remain stable while the native tick buffers are packed by the number of current squads. Replacing the navigation window releases obsolete flow fields. Distant enemy garrisons continue to use the existing virtual-garrison counts.
- Captured forts, damaged walls, remaining garrisons and explored fog remain in the live campaign on revisit. Campaign state therefore grows with recorded activity. For campaigns intended to span arbitrarily many sectors, the next persistence layer should write changed sector state to disk and load it around active armies. Seed-derived terrain should continue to be generated locally.
- The residency test visits distant checkpoints on the seeded map, checks eviction and regeneration after a return, verifies a detached soldier retains terrain beyond the navigation window, and records chunk counts and native terrain payload size. Pass the campaign option to include fortress activation, garrison virtualization, and retained gate damage.
