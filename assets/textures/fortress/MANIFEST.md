# Modular Fortress Texture Kit (`res://assets/textures/fortress/`)

Reference assembled layout: `fortress_assembly_ref.jpg`

## Part Inventory
| Filename | Role | Assembly & Alignment Rules |
| :--- | :--- | :--- |
| `wall_curtain_tile.png` | Seamlessly tileable straight stone curtain wall (2 outer merlons at `-Y`, inner parapet bevel at `+Y`) | Tile along wall length (`local +X`) with `angle = seg.outward_normal.angle() + PI * 0.5` so merlons always face outward (`seg.outward_normal`). |
| `tower_square_bastion.png` | Square corner bastion tower (4 protruding mini-turrets) | Anchor at polygon/rectangle fortress outer vertices; overlaps curtain wall endpoints cleanly with SE drop shadow. |
| `tower_octagonal.png` | Octagonal bastion tower (center ring) | Alternate vertex tower for octagonal / curved / Citadel-tier fortresses; centered on vertex. |
| `gate_intact.png` | Intact double wooden gate + flanking stone piers | Centered on gate wall segment; local `+X` along wall run, `+Y` outward; doors open/passable for owning faction, blocked for enemies. |
| `wall_breach_rubble.png` | Fractured wall/gate breach + scattered stone rubble | Replaces intact wall or gate segment on `is_breached = true`; aligns with segment `angle` & `half_length`. |
| `siege_ladder.png` | Wooden assault ladder with top iron parapet hooks | Hooks end (`-Y`) anchored onto outer wall parapet edge; stretches along `WallRamp` from `start_pos` (ground) to `end_pos` (wall top). |
| `ramp_stone_stairs.png` | Inner stone stairway ramp + top landing | Tucked flush along the **inner** face of curtain walls; aligns along `WallRamp` direction from courtyard ground up onto wall walkway. |
| `keep_plinth.png` | Central Keep square stone plinth with shield recess | Centered at `fortress.keep_pos` in open courtyard. |
| `keep_emblem_shield.png` | Quartered heraldic shield emblem overlay | Overlaid centered on `keep_plinth.png`, modulated by owning faction color (Blue/Red) & capture progress. |
| `house_roof_terracotta.png` | Courtyard pitched terracotta roof | Clustered inside interior corners along walls (orthogonal) and at `45°` facing courtyard; avoids `inner_clear_rect` Keep & ramps. |
| `house_roof_slate.png` | Courtyard pitched slate-blue roof | Mixed with `house_roof_terracotta.png` in interior corner housing clusters for visual variety. |
| `fortress_assembly_ref.jpg` | Reference assembled fortress blueprint | Full target visual reference showing outer crenellated merlons, 4 corner square bastions, gatehouse piers, inner ramps, central keep plinth+shield, and 4 corner house clusters. |
