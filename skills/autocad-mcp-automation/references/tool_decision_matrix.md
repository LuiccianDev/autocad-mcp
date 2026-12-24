# Tool Decision Matrix — AutoCAD & Civil 3D MCP

This matrix maps high-level engineering and drafting objectives to the optimal canonical tool sequence in `luiccian-autocad-mcp` (compatible with `granular`, `compound`, and `core` modes).

---

| User / Workflow Objective | Primary Tool Sequence | Key Parameters / Notes |
|---|---|---|
| **Start any session / Verify setup** | `ping_gateway` -> `get_drawing_info` -> `configure_drawing_units` | Mandatory pre-flight. Sets `INSUNITS = 4` (meters). |
| **Draw architectural floor plan / room** | `create_layer` -> `draw_batch_geometry` -> `zoom_extents` -> `capture_screenshot` | **Do not loop single tools.** Pass arrays of lines, rects, polylines, and text in one atomic call. |
| **Inspect existing drawing layers & objects** | `get_layers` -> `query_entities` -> `get_drawing_extents` | Non-destructive database reads via transactions. |
| **Read texts / annotations in drawing** | `get_texts` | Returns text strings, styles, coordinates, and layer. |
| **Query ground elevation at coordinates** | `get_surface_elevation` | Parameters: `surface_name`, `x`, `y`. Returns exact Z elevation. |
| **Sample longitudinal profile along road/axis** | `list_civil3d_alignments` -> `sample_longitudinal_profile` | Parameters: `alignment_name`, `surface_name`, `station_interval`. |
| **Calculate polygon area or boundary** | `calculate_polygon_area` | Returns area in m^2 and hectares, perimeter, and centroid (Gauss algorithm). |
| **Measure distance, slope and azimuth** | `measure_distance` | Local analytical calculation: 2D/3D distance, delta X/Y/Z, azimuth, slope %. |
| **Purge drawing and audit database** | `purge_and_audit_drawing` | Runs two passes of `_.-PURGE` and `_.AUDIT` to fix errors and reduce file size. |
| **Evaluate custom AutoLISP code** | `evaluate_lisp` (in-memory) or `load_lisp_file` (from disk) | Requires Restricted Mode disabled (`AI_RESTRICTED_MODE` in AutoCAD console or `AUTOCAD_GATEWAY_RESTRICTED_MODE=0`). |
| **Save drawing safely** | `save_drawing` | Defaults to `overwrite=false` and `create_directories=false`; unmanaged drawings require `AI_ALLOW_EDIT`. |
| **Plot layout to physical PDF file** | `create_layout` -> `configure_layout_page` -> `create_viewport` -> `insert_title_block` -> `export_pdf` | Defaults to `overwrite=false` and `create_directories=false`; calibrated metric scale (`1000 / Scale XP`). |
| **Unlock pre-existing drawing** | Local AutoCAD console: `AI_ALLOW_EDIT` | HTTP `allow_edit_document(allow=true)` is blocked (`403 edit_guard_console_only`); `allow=false` revokes permission. |
