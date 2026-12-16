# SolidWorks AI Engineering Agent Rules

Bu eklenti aktif olduğunda doğal dildeki CAD isteklerini gerçek SolidWorks oturumunda yürütmek için `solidworks-mcp` sunucusundaki araçları kullanın (Python `win32com` betikleri yerine):
- Oturum, Belge & İnceleme: `detect_solidworks`, `get_active_document`, `create_part_document`, `inspect_feature_tree`, `inspect_cfd_geometry`, `inspect_faces`, `inspect_shell_profile`, `inspect_sketch`, `list_bodies`, `check_part_body_interference`, `audit_cad_model`, `capture_views`, `hide_ref_geometry`, `save_document`, `export_document`
- Eskiz, Yüzey & Katı Modelleme: `create_sketch`, `create_polygon_sketch`, `create_world_polygon_sketch`, `create_3d_line_sketch`, `replace_sketch_polygon`, `create_reference_plane`, `create_plane_from_points`, `extrude_sketch`, `cut_extrude_sketch`, `extrude_face_convert_entities`, `revolve_sketch`, `loft_sections`, `sweep_profile`, `pattern_feature`, `mirror_features`, `rename_feature`, `delete_feature`, `combine_bodies`, `split_line_project`, `thicken_face_to_solid_body`, `delete_face_patch`, `add_fillet`, `fillet_edges_safe`, `add_chamfer`, `create_hex_bolt`, `set_feature_appearance`
- Montaj & Kinematik: `create_assembly_and_add_components`, `add_assembly_mate`, `check_assembly_interference`, `animate_mechanism`

Tüm uzunluk girdileri milimetre (`mm`), açılar derece (`deg`) cinsindendir. Detaylı iş akışı için `solidworks-autonomous-cad` skill'ini izleyin.
