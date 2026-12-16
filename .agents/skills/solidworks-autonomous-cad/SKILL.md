---
name: solidworks-autonomous-cad
description: >-
  Autonomous SolidWorks CAD engineering agent for parametric 3D modeling, assemblies, and mechanisms via COM API. Automatically trigger this skill whenever asked to model parts, create mechanical assemblies, build parametric mechanisms, verify CAD rebuild trees, run kinematic interference checks, or extract engineering specs from technical documents.
---

# Autonomous SolidWorks CAD Engineering Skill

Production workflow for modeling parts, assemblies, and kinematic mechanisms in a **live local SolidWorks session** exclusively through the C# `solidworks-mcp` server (`bin\SolidWorksMcpServer.exe`).

---

## 1. Hard Architecture & Safety Rules

1. **Zero Raw `win32com` Rule:** **NEVER** write, generate, or execute Python `win32com` / COM automation scripts (`win32com.client`, `sw_inspector.py`, ad-hoc `.py` CAD runners). All SolidWorks API calls **MUST** route through the C# `solidworks-mcp` server tools (or `--cli <tool_name> '<json>'` / `--cli-file <tool_name> <json_path>`).
2. **Server Protections & Speed Optimizations (Built-In):** The C# controller automatically blocks spawning duplicate `SLDWORKS.exe` processes when ROT is unreachable (and retries ROT once on `0x800706BA`/`0x80010108` RPC disconnect), resolves localized `RefPlane` names (`Front`/`Top`/`Right`, Turkish `Ön Düzlem`/`Üst Düzlem`/`Sağ Düzlem`, `XY`/`XZ`/`YZ`), suppresses modal dimension popups (`swInputDimValOnCreate`), enables Sketch DB fast mode (`AddToDB=true`, `DisplayWhenAdded=false` in sketch tools with `finally` restore), freezes `EnableFeatureTree`/`EnableGraphicsUpdate` during heavy edits, supports cooperative `notifications/cancelled` abortion and bounded budgets (`fillet_edges_safe` defaults `max_seconds: 45`; `inspect_feature_tree` defaults `force_rebuild: false`), enforces **MMGS (`mm`, `g`, `s`)** display units, and scales `mm -> m` (`mm / 1000.0`) internally.
3. **Analytical Geometry Over Splines:** **NEVER** use `CreateSpline` (unstable, prone to self-intersection crashes). Use `create_sketch` for primitives (`rectangle`, `center_rectangle`, `circle`) and `create_polygon_sketch` for arbitrary profiles (epitrochoids, cams, rotors, chassis silhouettes). `create_polygon_sketch` uses analytical `CreateLine` segments joined by tangent `CreateArc` / `Create3PointArc` corners with an automatic **42% tangent-offset clamp** (`d <= 0.42 * min(len_in, len_out)`).
4. **Live Viewport & Safe File Saves:** Leave finished parts/assemblies **open, isometric, and zoomed to fit (`ViewZoomtofit2`)** in SolidWorks. **NEVER** close documents or call `CloseAllDocumentsAndPrepareOutput` at the end of interactive workflows unless explicitly requested. Save only with `save_document` (`overwrite: false` by default; outputs default to `output/`).

---

## 2. Document-First Spec Extraction (`verified_specs.json`)

Before modeling real-world parts or assemblies, scan the workspace for reference documentation (PDFs, CSVs, JSON, Markdown, dimensioned drawings/images) and check `references/standards.json` for ISO shaft/hole/fastener tolerances.

- **Tolerance Midpoint Rule:** Always model the exact tolerance zone midpoint so CAD geometry sits at process center ($C_p / C_{pk}$):
  $$\text{CAD}_{\text{nominal}} = \frac{\text{Limit}_{\text{Lower}} + \text{Limit}_{\text{Upper}}}{2}$$
  *(e.g., $\varnothing 40.00^{+0.035}_{+0.015}\text{ mm} \rightarrow 40.025\text{ mm}$; $\varnothing 25.00 \pm 0.05\text{ mm} \rightarrow 25.000\text{ mm}$).*
- **Spec Manifesto:** Write `verified_specs.json` before modeling with `"units": "MMGS"` and tag every parameter's provenance (`"FROM_DOCS"` vs `"ESTIMATED"` with justification).

---

## 3. Complete C# MCP Tool Catalog (45 Tools, All Dimensions in `mm` / `deg`)

CLI fallback syntax (Windows PowerShell safe): `.\bin\SolidWorksMcpServer.exe --cli-file <tool_name> <args.json>` (or `--cli-b64 <tool_name> <base64_json>`, or `--cli <tool_name> '<json_args>'`).

### Session & Core Part Modeling (1–15)
| Tool Name | Required Args | Optional Args & Schema | Returns (JSON) |
|---|---|---|---|
| `detect_solidworks` | *(none)* | `connect_com` (`bool=true`), `start_if_not_running` (`bool=false`), `visible` (`bool=true`) | Process state, COM attachment, SolidWorks version, active doc |
| `get_active_document` | *(none)* | *(none)* | `has_active_document`, `title`, `path`, `document_type`, `geometry_summary` (for Part) |
| `create_part_document` | *(none)* | `template_path` (`string`, custom `.prtdot`) | New `Part` initialized to `MMGS`, `title`, `template_used` |
| `create_reference_plane` | *(none)* | `base_plane` (`"Front"\|"Top"\|"Right"\|custom`, def `"Front"`), `offset_mm` (`0`), `angle_deg` (`0`), `axis_name` (`string` axis/edge when angled), `flip` (`bool=false`), `plane_name` (`string`) | `status`, `plane_name`, `base_plane`, `offset_mm`, `angle_deg`, `rebuild_healthy` |
| `create_sketch` | `shape` | `plane` (`"Front"\|"Top"\|"Right"\|Turkish\|custom`, def `"Front"`), `shape` (`"rectangle"\|"center_rectangle"\|"circle"`), `width_mm`, `height_mm`, `diameter_mm`, `center_x_mm` (`0`), `center_y_mm` (`0`), `add_dimensions` (`bool=true`) | `sketch_name`, `plane_used`, `constraint_status`, `dimensions_added` |
| `create_polygon_sketch` | `points` | `plane` (`"Front"\|"Top"\|"Right"\|custom`, def `"Front"`), `points` (`[[x_mm, y_mm, fillet_radius_mm], ...]`, fillet optional def `0`), `closed` (`bool=true`) | `sketch_name`, `plane_used`, `line_segment_count`, `arc_segment_count`, `constraint_status` |
| `extrude_sketch` | `depth_mm` | `sketch_name` (`string`, def last sketch), `direction` (`"blind"\|"midplane"`, def `"blind"`), `reverse_direction` (`bool=false`), `merge` (`bool=true`), `draft_angle_deg` (`0`), `feature_name` (`string`), `target_body_scope` (`string`) | `status` (`"Basarili"\|"Sorunlu"`), `feature_name`, `merge`, `geometry_summary` |
| `cut_extrude_sketch` | `depth_mm` | `sketch_name` (`string`), `direction` (`"blind"\|"through_all"\|"midplane"`, def `"blind"`), `reverse_direction` (`bool=false`), `draft_angle_deg` (`0`), `feature_name` (`string`) | `status`, `feature_name`, `geometry_summary` |
| `revolve_sketch` | *(none)* | `sketch_name` (`string`, def latest/active sketch), `axis_name` (`string`, `RefAxis` or sketch line; def first centerline in sketch), `angle_deg` (`360.0`), `merge` (`bool=true`), `feature_name` (`string`) | `status`, `feature_name`, `sketch_used`, `axis_used`, `rebuild_healthy`, `geometry_summary` |
| `loft_sections` | `sketch_names` | `sketch_names` (`string[]`, `>=2`), `merge` (`bool=true`), `closed` (`bool=false`), `keep_tangency` (`bool=true`), `guide_curves` (`string[]`), `feature_name` (`string`) | `status`, `feature_name`, `sketch_names`, `merge`, `rebuild_healthy`, `geometry_summary` |
| `sweep_profile` | `profile_sketch`, `path_sketch` | `merge` (`bool=true`), `keep_tangency` (`bool=false`), `twist_angle_deg` (`0`), `feature_name` (`string`) | `status`, `feature_name`, `profile_sketch`, `path_sketch`, `rebuild_healthy`, `geometry_summary` |
| `pattern_feature` | `feature_name`, `count` | `pattern_type` (`"linear"\|"circular"`), `direction_axis` (`"X"\|"Y"\|"Z"\|RefPlane\|axis\|edge`), `spacing_mm`, `axis_name`, `angle_deg` (`360.0`), `equal_spacing` (`bool=true`), `flip_direction` (`bool=false`), `geometry_pattern` (`bool=false`) | `status`, `pattern_type`, `feature_name`, `seed_feature`, `count`, `rebuild_healthy`, `geometry_summary` |
| `add_fillet` | `radius_mm` | `edge_coordinates` (`[[x_mm, y_mm, z_mm], ...]` nearest B-Rep midpoint), `select_all_sharp_edges` (`bool=false`), `feature_name` (`string`) | `status`, `feature_name`, `edges_selected`, `matched_edges`, `rebuild_healthy`, `geometry_summary` |
| `add_chamfer` | `distance_mm` | `angle_deg` (`45.0`), `edge_coordinates` (`[[x_mm, y_mm, z_mm], ...]`), `select_all_sharp_edges` (`bool=false`), `flip_direction` (`bool=false`) | `status`, `feature_name`, `distance_mm`, `angle_deg`, `edges_selected`, `matched_edges`, `rebuild_healthy`, `geometry_summary` |
| `create_hex_bolt` | *(none)* | `nominal_diameter_mm` (`6.0`), `pitch_mm` (`1.0`), `thread_length_mm` (`50.0`), `total_length_mm` (`55.0`), `head_across_flats_mm` (`10.0`), `include_helical_thread` (`bool=true`) | 5-module ISO threaded hex bolt status, feature summary & mass props |

### 3D World Sketching, Surfacing, Multi-Body & Tree Operations (16–29)
| Tool Name | Required Args | Optional Args & Schema | Returns (JSON) |
|---|---|---|---|
| `create_world_polygon_sketch` | *(any geometry)* | `plane` (`"Front"`), `points` (`[[x,y,z]` or `[x,y,z,r]`), `polygons` (`points[]`), `closed` (`bool=true`), `sketch_name`, `circle_center_mm`, `circle_diameter_mm`, `centerline_start_mm`, `centerline_end_mm`, `ellipse_center_mm`, `ellipse_major_point_mm`, `ellipse_minor_point_mm`, `lines`, `arcs` | `sketch_name`, segment counts, `geometry_summary` |
| `create_3d_line_sketch` | `start_mm`, `end_mm` | `construction` (`bool=false`), `sketch_name` (`string`) | `sketch_name`, 3D line length & endpoints |
| `create_plane_from_points` | `origin_mm` | `normal_target_mm` (`[x,y,z]`), `normal_dir` (`[nx,ny,nz]`), `plane_name` (`string`) | `plane_name`, plane origin & normal |
| `replace_sketch_polygon` | `sketch_name`, `points` | `closed` (`bool=true`) | Updated `sketch_name`, segment counts, `geometry_summary` |
| `mirror_features` | *(none)* | `mirror_plane` (`"Right"`), `feature_names` (`string[]`), `body_names` (`string[]`), `geometry_pattern` (`bool=false`), `merge` (`bool=true`), `feature_name` | `feature_name`, `rebuild_healthy`, `geometry_summary` |
| `rename_feature` | `current_name`, `new_name` | *(none)* | `success`, `old_name`, `new_name` |
| `delete_feature` | *(name/list)* | `feature_name`, `feature_names` (`string[]`), `delete_absorbed` (`bool=true`), `delete_children` (`bool=false`) | `deleted_count`, `deleted_features`, `geometry_summary` |
| `list_bodies` | *(none)* | *(none)* | `solid_body_count`, `surface_body_count`, per-body volume/area/face counts |
| `combine_bodies` | `main_body`, `tool_bodies` | `operation` (`"subtract"\|"add"\|"intersect"`, def `"subtract"`), `feature_name` | `status`, `operation`, `feature_name`, `geometry_summary` |
| `fillet_edges_safe` | `radius_mm` | `edge_coordinates`, `select_all_sharp_edges`, `min_xyz_mm`, `max_xyz_mm`, `min_angle_deg` (`0`), `max_angle_deg` (`180`), `min_edge_length_mm` (`0`), `fallback_radii_mm` (`number[]`), `per_edge_fallback` (`bool=true`), `max_seconds` (`45`) | `matched_count`, `succeeded_count`, `failed_count`, `timed_out`, `elapsed_ms`, `created_features` |
| `split_line_project` | `sketch_name` | `face_points_mm`, `face_indices`, `single_direction` (`bool=true`), `flip_direction` (`bool?` auto if omitted), `feature_name`, `max_face_dist_mm` (`15`) | `feature_name`, `flip_used`, `new_split_faces`, `geometry_summary` |
| `thicken_face_to_solid_body` | `thickness_mm` | `face_index`, `face_point_mm`, `feature_name_filter`, `body_name`, `offset_feature_name`, `source_body_index` (`0`), `max_face_dist_mm` (`20`) | `body_name`, `side_used`, `min_gap_to_cabin_mm`, `overlap_with_cabin_mm3`, `check3_fault_count` |
| `extrude_face_convert_entities` | `depth_mm` | `feature_name_filter`, `face_point_mm`, `max_face_area_mm2` (`15000`), `target_body_scope` (`"largest"`), `sketch_name`, `feature_name`, `ensure_positive_volume_delta` (`bool=true`) | `feature_name`, `delta_vol_mm3`, `direction_flipped`, `feature_scope_body_count` |
| `delete_face_patch` | *(indices/filter)* | `face_indices` (`int[]`), `feature_name_filter`, `target_body_scope` (`"largest"`), `option` (`0\|1\|2`, def `1` Delete & Patch), `feature_name` | `feature_name`, `faces_before`, `faces_after`, `delta_vol_mm3` |

### Inspection, Auditing, Views, Appearance & I/O (30–41)
| Tool Name | Required Args | Optional Args & Schema | Returns (JSON) |
|---|---|---|---|
| `inspect_feature_tree` | *(none)* | `force_rebuild` (`bool=false`), `expected_width_x_mm`, `expected_height_y_mm`, `expected_depth_z_mm`, `tolerance_mm` (`0.05`), `document_path` (`string`) | `rebuild_healthy`, `status`, `features`, `geometry_summary` (`Part`), `dimension_verification`, `components` & `mates` (`Assembly`) |
| `inspect_cfd_geometry` | *(none)* | `min_edge_threshold_mm` (`5`), `min_face_area_threshold_mm2` (`25`), `acute_angle_threshold_deg` (`45`), `force_rebuild` (`bool=false`), `include_check3` (`bool=true`), `include_dihedral_angles` (`bool=true`), `max_items` (`200`), `include_planar_and_split_faces` (`bool=false`) | Short edges, sliver faces, acute edges, Check3 faults, timings |
| `inspect_faces` | *(none)* | `min_area_mm2`, `surface_type`, `feature_name_contains`, `normal_filter` (`[nx,ny,nz]`), `min_normal_dot` (`0.5`), `bbox_min_mm`, `bbox_max_mm`, `include_samples` (`bool=false`), `include_tess` (`bool=false`) | Filtered faces (`index`, `area_mm2`, `surface_type`, `feature_name`, `normal`, `center_mm`) |
| `inspect_shell_profile` | *(none)* | `face_index` (`0`), `bin_size_mm` (`100`), `body_name`, `axis` (`"x"\|"y"\|"z"`, def `"x"`), `band_min_mm`, `band_max_mm`, `crest_offset_mm` (`25`), `loft_feature_name` | Sliced min/max bounds along axis & optional Loft section coordinates |
| `inspect_sketch` | `sketch_name` | *(none)* | Sketch segments & points in 3D world `mm` |
| `check_part_body_interference` | *(none)* | `main_body_name` (`string`) | Per-body Check3, `ClosestDistance`, Parasolid overlap volume in single Part |
| `audit_cad_model` | *(none)* | `step_file_path`, `include_check3` (`bool=true`), `include_mesh_enemies` (`bool=true`), `split_feature_names` (`string[]`), `primary_body_name`, `contact_body_names` (`string[]`), `bbox_tolerance_mm` (`0.05`) | Tree errors, Check3, body contacts, optional SplitLine planarity & STEP AP214 round-trip deltas |
| `capture_views` | *(none)* | `output_dir`, `prefix` (`"view"`), `views` (`["iso","front","top","right","left","back","bottom"]`), `width` (`1400`), `height` (`950`) | Saved PNG view paths |
| `hide_ref_geometry` | *(none)* | *(none)* | Hides all reference planes & sketches for clean screenshot capture |
| `save_document` | `file_path` | `overwrite` (`bool=false`, safety guard against overwriting existing files) | `status`, `saved_path`, `file_size_bytes`, `document_title` |
| `export_document` | `output_path` | `output_path` (`.step` / `.stp` / `.x_t` / `.stl` target path), `overwrite` (`bool=false`) | `status`, `saved_path`, `export_format`, `file_size_bytes`, `document_title` |
| `set_feature_appearance` | *(depends on scope)* | `feature_names` (`string[]`), `target_scope` (`"features"\|"bodies"\|"part"`, def `"features"`), `body_names` (`string[]`), `preset`, `color_rgb` (`[r,g,b]`), `transparency` (`0..1`), `ambient`, `diffuse`, `specular`, `shininess`, `emission`, `remove_appearance` (`bool=false`), `document_path` (`string`), `save_after` (`bool=false`) | `status`, `target_scope`, `preset_used`, `matched_targets`, `updated_face_count`, `transparency`, `saved` |

### Assembly, Mating & Kinematic Simulation (42–45)
| Tool Name | Required Args | Optional Args & Schema | Returns (JSON) |
|---|---|---|---|
| `create_assembly_and_add_components` | `components` | `create_new` (`bool=false`), `template_path` (`.asmdot`), `components`: `[{path*, x_mm, y_mm, z_mm, visible, transparent, fixed, configuration}]` | `assembly_title`, `added_component_count`, `added_components` (with `select_id`, `bounds_mm`, `is_fixed`) |
| `add_assembly_mate` | `mate_type`, `entity_1`, `entity_2` | `mate_type` (`"concentric"\|"coincident"\|"distance"\|"angle"\|"gear"` — **`CamFollower` strictly forbidden**), `alignment` (`"closest"\|"aligned"\|"anti_aligned"`), `flip` (`bool=false`), `distance_mm` (`0`), `angle_deg` (`0`), `lock_rotation` (`bool=false`), `ratio_num` (`1`), `ratio_den` (`1`), `replace_existing` (`bool=false`), `mate_name` (`string`), `assembly_path` (`string`) | `status`, `mate_name`, `mate_status_detail`, `ratio_num`, `ratio_den`, `gear_reverse`, `bounds_valid`, `bounds_before_mm`, `bounds_after_mm` |
| `check_assembly_interference` | *(none)* | `drive_mate_name` (`string` angle mate for 0–360° sweep), `angle_step_deg` (`number`, e.g. `30`), `treat_coincidence_as_interference` (`bool=false`), `ignore_hidden_bodies` (`bool=true`), `assembly_path` (`string`) | `passed` (`bool`), `interfering_pair_count`, `total_overlap_volume_mm3`, `pairs` (`[{part_a, part_b, volume_mm3}]`), optional `step_results` & `worst_angle_deg` |
| `animate_mechanism` | `drive_mate_name` | `total_angle_deg` (`number=1080` for 1 full 3:1 Wankel cycle; use `360` for standard cranks/gears), `step_deg` (`number=5`), `frame_delay_ms` (`number=25`), `export_frames_dir` (`string`), `assembly_path` (`string`) | `status`, `drive_mate_name`, `frames_rendered`, `total_angle_deg`, `step_deg`, `frame_delay_ms`, `elapsed_ms`, `exported_frames_dir` |

### Selector Formats for `add_assembly_mate` (`entity_1` / `entity_2`)
- **Topological face object (preferred over fragile coordinates):**
  - Cylindrical face: `{"component": "Rotor-1", "face_type": "cylinder", "diameter_mm": 25.0, "axis": [0, 0, 1], "point_mm": [0, 0, 10]}`
  - Planar face: `{"component": "Housing-1", "face_type": "planar", "normal": [0, 0, 1], "point_mm": [0, 0, 0]}`
- **Reference plane / origin object:**
  - Component plane: `{"component": "Rotor-1", "plane": "Front"}` (accepts English/Turkish/custom `RefPlane`)
  - Assembly plane/origin: `{"component": "assembly", "plane": "Front"}` or `{"component": "Rotor-1", "origin": true}`
- **Direct ID fallback:** `{"select_id": "Front Plane@Part-1@Assem1"}` or string `"Front@Part-1"`.

---

## 4. Chronological Feature Tree & Zero-Thickness Prevention

Follow this deterministic build hierarchy for every Part and Assembly:

1. **Units & Setup:** Create document (`MMGS`), verify active doc before sketching.
2. **Base Feature:** Sketch primary silhouette centered or cleanly referenced to `Front`/`Top`/`Right`, then `extrude_sketch` (use `midplane` for symmetric parts).
3. **Reference Planes:** Use existing or custom `RefPlane` targets as needed.
4. **Secondary Bosses & Cuts (Zero-Thickness Rule):** Any secondary boss (`merge: true`) sharing a tangent/coplanar seam with the base **MUST overlap into the parent body by `0.5–1.0 mm`** before extruding to eliminate non-manifold zero-thickness errors.
5. **Bores, Keyways & Mounting Holes:** Apply `cut_extrude_sketch` (`through_all` for through holes, `blind` for pockets).
6. **Edge Finishing Strictly Last:** Apply rounds/fillets in `create_polygon_sketch` using radii strictly smaller than the shortest adjacent edge (42% clamp handles corner safety). Keep tiny chamfers/fillets at the end of the feature tree so downstream references never break.
7. **Assemblies:** Insert grounded base first (`fixed: true`), float moving parts (`fixed: false` or `x_mm`/`y_mm`/`z_mm` offset), set `transparent: true` on outer housings when inspecting internal kinematics, then add `concentric` -> `coincident`/`distance` -> named `angle` mate (`mate_name: "DriveAngle"`).
8. **Epicyclic / Wankel Gear Mates (`swMateGEAR`):** SolidWorks `swMateGEAR` evaluates angular velocity **relative to the line of centers (the eccentric carrier)**, not in global assembly coordinates. Couple the **stationary housing/phasing gear bore** (e.g., `13B_Side_Housing-1`) to the **orbiting rotor bore** (`13B_Triangular_Rotor-1`) using `ratio_num: 2`, `ratio_den: 3` (`60:90`), and verify/flip `flip` via `check_assembly_interference` (`flip: true` / `gear_reverse: true` yields the true $\theta / 3$ Wankel rotor motion with `0 mm³` overlap, whereas `flip: false` yields $5\theta / 3$ spin). Do **not** gear-mate the rotating eccentric shaft/carrier (`13B_Eccentric_Shaft-1`) to the orbiting rotor: because the shaft rotates with the line of centers, its relative spin is zero and SolidWorks locks the rotor 1:1 to the shaft in both `flip` directions.

---

## 5. Closed-Loop Verification & Self-Healing (Max 3 Iterations)

Run verification gates continuously rather than assuming success:

1. **After Sketches & Extrudes:** Verify `constraint_status` and `status == "Basarili"`. If `Sorunlu` or empty geometry, repair the sketch overlap/dimensions immediately.
2. **After Every Mate:** Inspect `bounds_valid`, `bounds_before_mm`, and `bounds_after_mm` returned by `add_assembly_mate`. If a part flipped to the wrong side (`center_mm` moved unexpectedly or `mate_status_detail != "NoError"`), delete/redo with flipped `alignment` (`"aligned"` vs `"anti_aligned"`) or `flip: true`.
3. **Part Gate:** Call `inspect_feature_tree` with `expected_width_x_mm`, `expected_height_y_mm`, `expected_depth_z_mm` against `verified_specs.json` (default `tolerance_mm: 0.05`). Confirm `rebuild_healthy == true` and `dimensions_verified == true`.
4. **Assembly Kinematic Gate:** Run `check_assembly_interference` with `drive_mate_name` and `angle_step_deg` (e.g., `15`–`30`°). Require `passed == true`, `interfering_pair_count == 0`, `total_overlap_volume_mm3 == 0`.
5. **Bounded Self-Healing (Max 3 Attempts):** On any rebuild failure, dimensional deviation, mate flip, or interference pair (`part_a`, `part_b`, `volume_mm3`), adjust the offending clearance/overlap/alignment and re-verify (up to 3 repair cycles). Save finished verified models with `save_document`, leaving them visible, isometric, and zoomed to fit (`ViewZoomtofit2`).
