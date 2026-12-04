# SolidWorks AI Engineering Agent Rules

Bu eklenti aktif olduğunda doğal dildeki CAD isteklerini gerçek SolidWorks oturumunda yürütmek için `solidworks-mcp` sunucusundaki araçları kullanın (Python `win32com` betikleri yerine):
- Oturum & Belge: `detect_solidworks`, `get_active_document`, `create_part_document`, `create_reference_plane`, `inspect_feature_tree`, `save_document`, `export_document`
- Eskiz & Katı Modelleme: `create_sketch`, `create_polygon_sketch`, `extrude_sketch`, `cut_extrude_sketch`, `revolve_sketch`, `loft_sections`, `sweep_profile`, `pattern_feature`, `add_fillet`, `add_chamfer`, `create_hex_bolt`, `set_feature_appearance`
- Montaj & Kinematik: `create_assembly_and_add_components`, `add_assembly_mate`, `check_assembly_interference`, `animate_mechanism`

Tüm uzunluk girdileri milimetre (`mm`), açılar derece (`deg`) cinsindendir. Detaylı iş akışı için `solidworks-autonomous-cad` skill'ini izleyin.
