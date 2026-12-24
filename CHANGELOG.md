# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [3.0.0] - 2026-12-24

> **Breaking Changes (vs. v2.5.0):** Edit Guard and Restricted Mode now default to enabled (`AI_ALLOW_EDIT` is console-only); `regen_all` moved from `autocad_measurement` to `autocad_execution` in `compound` mode; file writes require explicit `overwrite=true` / `create_directories=true` opt-ins; silent fallback to `127.0.0.1:5055` is removed (`gateway_unreachable`); `{pid}.json` requires ISO-8601 `started_utc`; `capture_screenshot`/`autocad_context` and in-place overwriters updated their MCP `ToolAnnotations`; and `scripts/set-gateway-token.ps1` / `scripts/start-mcp.ps1` no longer accept plaintext CLI token strings (`[SecureString]` / `-Prompt`).

### Added
- **Modernized MCP Output Protocol (`AUTOCAD_MCP_OUTPUT_FORMAT`):**
  - Added `AUTOCAD_MCP_OUTPUT_FORMAT` across `AutoCAD.McpServer` (.NET 10) and `AutoCAD.McpPython` supporting `compact` (default) and `json`, with fail-fast startup validation writing strictly to `stderr`.
  - Enabled native `CallToolResult` envelopes: `isError: true` (with `structuredContent: null`) on validation/Gateway/partial-batch errors, native `ImageContent` (`image/png`) in `capture_screenshot(inline=True)` without raw base64 in text or `structuredContent`, and token-saving compact tabular formatters alongside full JSON in `structuredContent`.
  - Exposed deterministic MCP `ToolAnnotations` (`readOnlyHint`, `destructiveHint`, `idempotentHint`, `openWorldHint`) across all 90 tools and dynamically aggregated compound domain routers.
- **Native CAD Drafting, Plotting, Layer, Document & AutoLISP Endpoints (62 Gateway Routes):**
  - Added native `create_layout` (`POST /plotting/layout` with `clear_default_viewport`), `configure_layout_page` (`POST /plotting/page-setup` ISO A0-A4 landscape/portrait `PlotRotation`), `insert_title_block` (`POST /plotting/title-block` with `iso_standard`, `compact`, `detailed` and optional raster logo), `insert_raster_image` (`POST /drafting/raster-image`), `load_lisp_file` (`POST /lisp/load`), `save_drawing` (`POST /documents/save` safe `Database.SaveAs` with overwrite protection and `DwgVersion` mapping), and `regen_all` (`POST /session/regen`).
  - Expanded `create_viewport` (`POST /plotting/viewport`) with 3D DCS camera controls (`center_model_z`, `view_direction`, `twist_angle`, `shade_plot`, `visual_style`, `lock_viewport`) and `create_layer` / `set_layer_state` with ACI color, on-demand `.lin` linetype loading, ISO `lineweight`, `is_plottable`, and `description`.
  - Standardized Gateway JSON responses with `ok`, `status`, and `duration_ms` (`RequestRouter`) and added structured `error.hint` diagnostics.
- **Console Commands, Cross-Runtime Parity Tests & CI Automation:**
  - Added `AI_ALLOW_EDIT` and `AI_RESTRICTED_MODE` AutoCAD console commands (and registered all 8 Gateway commands in the Autoloader `.bundle` manifest).
  - Expanded offline test suites with cross-runtime C#/Python parity checks (`CrossRuntimeParityTests`, `test_cross_runtime_parity.py`), .NET `HttpClient` transport tests (`GatewayClientHttpTests`), input/response cap tests, and a Linux offline CI job (`linux-offline-tests`) alongside weekly grouped Dependabot updates (`.github/dependabot.yml`).

### Changed
- **Decomposed Gateway & MCP Architecture:**
  - Split `PlottingService.cs` into `LayoutService.cs`, `ViewportService.cs`, `TitleBlockBuilder.cs`, and `PlottingService.cs`; extracted `RasterImageService.cs` from `DraftingService.cs`; extracted `BatchElementNormalizer.cs` from `DrawingTools.cs`; and split contract policies into `LineWeightPolicy.cs`, `DwgVersionPolicy.cs`, `PlottingPolicy.cs`, `OutputFormat.cs`, `ToolAnnotationPolicy.cs`, `GatewayIoHelpers.cs`, and `WakeCoalescer.cs`.
  - Routed direct .NET MCP tools through `CatalogDirectMcpServerTool`, emitted scalar `anyOf` schemas while restricting boolean coercion in `compound` mode, and standardized timeout handling (`timeout` error code, `10s` client headroom, and single `LispBridge` deadline).
  - Fixed `create_dimension` metric scaling via `SetDimstyleData` across both `INSUNITS = 4` (mm) and `INSUNITS = 6` (m), stabilized silent synchronous `PlotEngine` PDF plotting (`BACKGROUNDPLOT=0`), and **moved `regen_all` in `compound` mode from `autocad_measurement` to `autocad_execution`** (breaking change for `autocad_measurement(action="regen_all")` callers; `granular` and `core` modes are unchanged).
- **Transport, Discovery & Batch Performance:**
  - Enabled HTTP/1.1 keep-alive (`45s` idle timeout) in `HttpGatewayServer` with pressure shedding (`KeepAliveReserveSlots = 4` under `MaxConcurrentConnections = 32`), canonicalized `localhost` to `127.0.0.1` across both clients, and made Python instance discovery lazy, async, and cached (`30s` TTL with dead-PID caching).
  - Executed `POST /batch` writes inside a single ObjectARX transaction with symbol-table caching, pre-filtered `ObjectClass` in context scans, deferred extents calculation, cached Civil 3D lookup, collapsed redundant UI hops/`Application.Idle` subscriptions/`WM_NULL` wakeups, and offloaded screenshot encoding and pre-save/pre-plot filesystem checks off the UI thread.

### Fixed
- **Live Command-Context Rejection on `regen_all`:**
  - Removed the redundant `Acad.EnsureQuiescent(doc)` call inside `DocumentControlService.RegenAllAsync`'s `ExecuteInCommandContextAsync` callback, keeping the `preflight` quiescence guard before entering AutoCAD's `EXECUTEFUNCTION` command context.
- **PDF Plotting, Lockfile & Bundle Installer Fixes:**
  - Activated inactive target layouts temporarily before `PlotInfoValidator.Validate` in `PlottingService.BuildValidatedPlotInfo` (preventing `eLayoutNotCurrent`) and restored the prior layout on Phase 1 validation or Phase 3 errors.
  - Added `PlottingPolicy.IsPdfPlotDevice` and `TryResolvePdfPlotDevice` so layouts inheriting non-PDF physical printers fall back to `DWG To PDF.pc3` with an explicit warning during PDF export.
  - Enforced `overwrite` and `create_directories` opt-ins inside `GatewayIoHelpers.PreparePlotTarget` before creating directories or probing locks, synchronized `AutoCAD.McpPython/uv.lock` to `3.0.0`, and fixed `Test-BundleUnlocked` under `Set-StrictMode` in `scripts/install-bundle.ps1`.
- **Error Envelope & Windows Test Portability:**
  - Normalized non-envelope HTTP 4xx/5xx JSON responses across Python and .NET clients, aligned document tool error codes (`invalid_path`, `forbidden`), and skipped symlink-creation assertions gracefully on Windows hosts lacking `SeCreateSymbolicLinkPrivilege`.

### Security
- **Safe-by-Default Edit Guard, Restricted Mode & Overwrite Opt-Ins:**
  - Defaulted both Edit Guard and Restricted Mode to enabled (`AUTOCAD_GATEWAY_EDIT_GUARD=0` / `AUTOCAD_GATEWAY_RESTRICTED_MODE=0` to opt out), restricted Edit Guard unlocking to the local AutoCAD console (`AI_ALLOW_EDIT`; HTTP `allow=true` returns `403 edit_guard_console_only`), blocked `AI_*` control commands on `/execute` (`403 blocked_command`), and omitted `(vl-load-com)` in `LispBridge` unless `AUTOCAD_GATEWAY_ALLOW_LISP_COM=1`.
  - Extended Edit Guard and Restricted Mode enforcement across document lifecycle endpoints (`save`, `open`, `activate`, `cancel_command`, `create_directories`) and added explicit `overwrite=false` / `create_directories=false` opt-ins synchronized across C# and Python.
- **Path, Plotting, Descriptor & Transport Hardening:**
  - Unified OS-independent Windows path and plot-style validation across C# and Python (`HasControlChars`, reserved device names with trailing spaces, dotfile rejection), enforced reparse-point/symlink ancestor checks and in-memory AutoLISP evaluation, and allowlisted `plot_device` names against installed plotters.
  - Hardened instance descriptor permissions, safe file opens, PID reuse verification, and fail-closed endpoint/token validation (`config_error`); bounded concurrent connections (`503 service_unavailable`), queue depths (`503 queue_full`), execute command length (`64 KiB`), geometry vertices (`10,000`), table bounds, JSON payload/HTTP response sizes (`16 MiB`), context scan caps, and LISP nesting depth (`64`) with lexically bound callbacks and `PrintWindow` screenshot capture.
- **CI/CD Supply-Chain Hardening:**
  - Split build and publish jobs with `permissions: {}` default-deny scoping, pinned all 22 external GitHub Action references across 4 workflows to 40-character commit SHAs, disabled checkout credential persistence (`persist-credentials: false`), added job `timeout-minutes` and release concurrency guards, defaulted manual PyPI dispatches to `testpypi`, and validated SemVer tag refs strictly.
- **Security Hardening Pass 2 (Console Guards, Sysvars, Transport, TOCTOU, Budgets & Supply Chain):**
  - Closed `/execute` and AutoLISP `AI_*` command-block bypasses (`IsBlockedExecuteCommand` scans all delimited/ESC tokens and inline LISP invocation forms) and added an interactive-console sink guard across `AI_ALLOW_EDIT`, `AI_EDIT_GUARD`, `AI_RESTRICTED_MODE`, `AI_STOP_SERVER`, `AI_SET_TOKEN`, and `AI_GENERATE_TOKEN` backed by `CMDACTIVE`, `LispBridge.IsEvaluating`, and timeout-bounded `AutoCADCommandDispatcher.IsExecuteInFlight`.
  - Expanded `BlockedSystemVariables` from 19 to 42 entries across C# and Python (blocking `MTEXTED`, `SECUREREMOTEACCESS`, `LOGFILEPATH`, `ACTPATH`, `XLOADPATH`, `FONTALT`, `FONTMAP`, `DCTCUST`, `DCTMAIN`, `SYSMON`, `HPMAXLINES`, and related Registry/path variables), added drawing-scoped allowlisting in Restricted Mode, and blocked UNC/control-character string values.
  - Enforced `RestrictedExecutionEnabled` in `CloseDocumentAsync` (plus open-document conflict checks on `save_as`) and `PlottingService.PlotPdfAsync` (`create_directories=true`), added `Acad.EnsureQuiescent` in `NewDrawingAsync`, and fixed Phase 3 in-place save checks (`!preflight.IsInPlace && existedNow && !overwrite`).
  - Bounded `HttpGatewayServer` overload refusals (`_overloadGate = 8`, 1 s write timeout without 5 s drain) and response writes (`10s` timeout); removed the silent loopback `5055` fallback (**breaking** for callers without discovery descriptors or explicit `AUTOCAD_GATEWAY_URL`/`AUTOCAD_GATEWAY_PORT`), added `AUTOCAD_GATEWAY_INSTANCE_DIR` to C# cache keys, and restricted Python `RemoteProtocolError` retries strictly to `GET`.
  - Refactored `TryEnsureNoReparsePoints` to top-down traversal, moved reparse checks before `Directory.CreateDirectory` in `PrepareSaveTarget`, added UI-thread reparse/overwrite re-checks across save/plot/open/new/raster/title-block paths, switched `LispBridge.LoadFileAsync` to bounded streaming reads, and moved `File.Exists` probes after Edit Guard / focus-guard checks.
  - Added UI-thread anti-DoS budgets (`MaxContextEntitiesScan` and `MaxQueryFilterItems = 256` in `EntityQueryService`, cumulative vertex and `MaxBlockNestingDepth = 8` expansion caps in `BlockService`, clone complexity accounting in `EntityTransformer`, finite `Round4` guards, and `ScreenshotGate`), Windows 8.3 canonicalization via `GetLongPathNameW`, required `started_utc` in `{pid}.json` descriptors (**breaking** for legacy descriptors without `started_utc`), and `PROCESS_QUERY_LIMITED_INFORMATION`-only probes in Python with duplicate helper cleanup.
  - Reclassified `capture_screenshot` / `capture_screen` (and `autocad_context`) to `readOnlyHint=false, idempotentHint=false, openWorldHint=true` and marked `modify_entity`, `set_block_attributes`, `set_layer_state`, `configure_layout_page`, and `cancel_command` as `destructiveHint=true` (**breaking** annotation hint change).
  - Hardened `release.yml` to require tag refs pointing to the exact built commit SHA under `environment: release`, bounded `hatchling>=1.25.0,<2` in `pyproject.toml`, guarded `policy.py:_lineweight_from_number` against `OverflowError`, migrated `scripts/set-gateway-token.ps1` and `scripts/start-mcp.ps1` to `[SecureString]` / `-Prompt` (**breaking** for plaintext CLI token arguments), and refreshed `SECURITY.md` for `v3.0.x`.
  - Consolidated shared PowerShell security helpers into `scripts/lib/ScriptCommon.psm1` (strict token validation, top-down reparse-point checks, native exit-code checking, UTF-8 without BOM), hardened all 7 `scripts/*.ps1` utilities (fixing missing `$LASTEXITCODE` checks in `build-python-dist.ps1`, CWD-independent matching and `-DryRun` in `bump-version.ps1`, `CHANGELOG.md` extraction in `generate-release-notes.ps1`, streaming SHA-256 + `-Verify` in `install-bundle.ps1`, `-Clear` in `set-gateway-token.ps1`, STDIO-safe errors + `-ToolMode`/`-OutputFormat` in `start-mcp.ps1`, and English output in `build.ps1`), rewrote `examples/scripts/test_gateway.{ps1,sh}` with masked tokens and read-only checks, fixed `-GenerateNew` in `docs/TROUBLESHOOTING.md`, and added `test_scripts_hygiene.py`.
  - Configured Ruff (`E`, `F`, `W`, `I`, `B`, `UP`, `S`) in `AutoCAD.McpPython/pyproject.toml`, `.github/workflows/ci.yml`, and `scripts/build-python-dist.ps1`, and resolved all baseline findings (replacing production `assert` in `client.py`, narrowing silent exception handlers to `stderr`, removing unused/deprecated imports, and sorting imports).

---

## [2.5.0] - 2026-11-24

### Added
- **Selective MCP Tool Mode Loading (`AUTOCAD_MCP_TOOL_MODE`):**
  - Added `AUTOCAD_MCP_TOOL_MODE` across both `AutoCAD.McpPython` and `AutoCAD.McpServer` (.NET 10) supporting `granular` (default, 89 tools), `compound` (10 domain router tools `autocad_context` through `autocad_execution` with two-tier `action="help"` introspection, cross-domain hints, alias resolution, and structured JSON `anyOf` parameter schemas), and `core` (28 high-leverage standalone tools without aliases).
  - Enforced fail-fast startup validation writing configuration errors strictly to `stderr` with exit code `1` and zero `stdout` output so STDIO JSON-RPC framing stays intact.
- **Hardened Loopback Socket Transport (`AutoCAD.Gateway` & `AutoCAD.Gateway.Contracts`):**
  - Replaced `HttpListener` with a dedicated `TcpListener` loopback server paired with `HttpRequestGuard` and `HttpWireCodec`, enforcing constant-time `X-Gateway-Token` authentication, strict `Host` validation, Fetch Metadata / `Origin` / `Referer` CSRF rejection, fixed `Content-Length` framing, and per-session `{pid}.json` auto-discovery.
- **Native ObjectARX Entities, Layers, Drafting, Blocks, Xrefs & Plotting (55 Gateway Endpoints, 89 MCP Tools):**
  - Added native single-transaction entity inspection, filtered/spatial cursor pagination (`query_entities` with HMAC `QueryCursor`), property modification, transforms (`move`, `rotate`, `scale`, `copy`, `mirror`), deletion, explode (`explode_entities`), and atomic batches (`execute_native_batch`, up to 500 ops with rollback).
  - Added native layer creation/state/deletion with purge validation and multi-document lifecycle controls (`list_documents`, `new_drawing`, `open_drawing`, `activate_document`, `close_document`, `allow_edit_document`, `cancel_command`, `get_system_variable`, `set_system_variable`) protected by Edit Guard and optimistic document revisions.
  - Added native `create_dimension`, `create_mleader`, `create_hatch`, `create_table`, `define_block`, `get_block_definition`, `get_block_attributes`, `set_block_attributes`, `list_xrefs`, native PaperSpace `create_viewport`, synchronous `export_pdf` (`BACKGROUNDPLOT=0`), and `capture_screenshot(inline=True)` base64 vision support.
  - Added Civil 3D `get_civil3d_surface_stats` and `sample_civil3d_cross_section` endpoints, plus dynamic agent introspection endpoints (`GET /_tools` and `GET /_guide`) and `scripts/install-bundle.ps1` Autoloader `.bundle` staging.

### Changed
- **Main-Thread Dispatcher & Modular Architecture:**
  - Replaced `UiThreadInvoker` with `[DllImport("user32.dll")] PostMessageW` idle waking, `StartOpenCloseTransaction` for reads via `Acad.Read`, single-transaction `Acad.Write` locks, synchronous `LispBridge` with delimited `LispSyntax` pre-validation, and clean C#/Python parity modules (`EntityBuilder`/`Modifier`/`Transformer`, modular Python `tools/` packages, unified `normalize_batch_element`).
- **Civil 3D & Plotting Reliability:**
  - Routed `sample_longitudinal_profile` directly to `GET /civil/profile`, unified all Gateway responses on `GatewayProtocol.WireJsonOptions` + `AcadGatewayException`, fixed PaperSpace `_.-PLOT` prompt alignment with temporary atomic PDF staging, and bounded profile/cross-section loops upfront.
- **Metric Dimension Scaling, HTTP Client Reuse & Token Compaction:**
  - Added automatic metric calibration (`text_height`, `arrow_size`, `dim_scale`) on `create_dimension` for meter drawings (`INSUNITS = 4`) when using uncalibrated default styles.
  - Added persistent `httpx.AsyncClient` pooling in Python, 2s endpoint discovery caching, tiered timeouts (`10s` reads, `30s` writes, `60s` heavy ops), and idempotent `GET`-only retry across Python and .NET clients.
  - Removed duplicate Spanish JSON keys (`nombre`, `soloLectura`, `unidades`, `bloqueada`, `congelada`, `apagada`, `tipo`, `texto`, `capa`) from context payloads, rounded extents/text coordinates to 4 decimals, and added SHA-256 manifest verification plus `-Uninstall` to `scripts/install-bundle.ps1`.

### Security
- **Defense-in-Depth Hardening (`security-audit` Pass):**
  - Enforced loopback-only gateway URLs, disabled HTTP proxies and auto-redirects in C#/Python clients, blocked `Sec-Fetch-*` cross-site browser requests, and rejected symbolic-link/oversized discovery files.
  - Hardened local path validation against Windows DOS reserved device names, trailing dots, UNC shares, alternate data streams, NTFS junctions/symlinks (`ReparsePoint` ancestor checks), and traversal; expanded `BlockedSystemVariables` with `_`/`.` prefix normalization; added `AUTOCAD_GATEWAY_RESTRICTED_MODE=1` to optionally lock down `/execute` and `/lisp/eval`; bound `/execute` idle dispatch to verified documents; and hardened `plot_style`, `layout_name`, strict JSON parsing (`NaN`/recursion guards), geometry/batch vertex budgets, and CI/PyPI release tag alignment.

---

## [2.4.0] - 2026-11-07

### Added
- **Atomic Longitudinal Profile Endpoint (`GET /civil/profile`):**
  - Added native Civil 3D profile extraction endpoint in `AutoCAD.Gateway` that samples station coordinates and terrain elevations across an entire alignment in a single atomic transaction, reducing profile sampling latency from 25 seconds down to ~5ms.
  - Added transparent fast-path optimization in `sample_longitudinal_profile` (and alias `get_longitudinal_profile`) in both Python and C# MCP servers with graceful fallback.
- **Bidirectional Tool Aliases (14 Aliases for Complete Parity):**
  - Implemented 14 bidirectional tool aliases across Python and C# MCP servers (`clean_and_purge_drawing`, `get_longitudinal_profile`, `read_layers`, `read_objects`, `read_texts`, `read_selection`, `list_available_blocks`, `capture_screen`, `ping_autocad_gateway`, `execute_lisp`, `configure_drawing_environment`, `configure_layout_sheet`, `insert_parametric_titleblock`, `get_station_coordinate`), bringing total available tool entries to 59 and ensuring prompt synonyms resolve without friction.
- **Atomic Batch Drafting Engine (45 Tools Parity):**
  - Added `draw_batch_geometry`: Atomic batch drafting tool consolidating lines, polylines, rectangles, circles, arcs, and text into a single AutoLISP evaluation `(progn (entmake ...) ...)`, reducing execution latency by ~99% and token usage by ~95%.
  - Added `execute_batch_commands`: Atomic command sequencing without intermediate client roundtrips.
- **PyPI Trusted Publishing (OIDC):** Automated provenance and cryptographic attestations via GitHub Actions workflow `publish-pypi.yml`.
- **Zero-Install Deployment via `uvx luiccian-autocad-mcp`:** Formalized as the primary Tier 1 setup for Claude Desktop, Antigravity, and Cursor.

### Fixed & Security
- **Civil 3D & AutoCAD Crash Prevention on Purge/Audit:**
  - Replaced fragile multi-pass console command sequences (`_.-PURGE\n_A\n*\n_N...`) with safe, non-modal ActiveX AutoLISP symbol table purge `(progn (vl-load-com) (vla-PurgeAll (vla-get-ActiveDocument (vlax-get-acad-object))) (princ))\n`.
  - Guarded drawing database audit against `AccessViolationException` in Civil 3D `AeccDbMgd.dll`, eliminating `acad.exe` fatal errors and subsequent `WinError 1450` transport exhaustion crashes in `uvx`.
- **Security Remediation (CWE-209):** Sanitized HTTP 500 error responses in `HttpGatewayServer.cs` to eliminate exception information exposure, verified and closed as `Fixed` in GitHub CodeQL scanning.
- **GitHub Actions Quota Optimization:** Implemented comprehensive `paths-ignore` exclusions (`.agents/**`, `examples/**`, templates, git configs) and `concurrency: cancel-in-progress` in `ci.yml` and `codeql.yml` to prevent billable runner waste.
- **YAML Workflow Validation:** Resolved multiline indentation syntax error in release notes generation by decoupling logic into `scripts/generate-release-notes.ps1`.
- **Release Asset Sanitation:** Fixed asset globbing to exclude unintended files (`.gitignore`) from GitHub Releases.

### Changed
- **English-First Standardization Across MCP Tools, Gateway and Documentation:**
  - Standardized all 45 MCP tools in both C# .NET 10 (`AutoCAD.McpServer`) and Python FastMCP (`AutoCAD.McpPython`) to canonical Technical English names (`get_drawing_info`, `draw_batch_geometry`, `draw_line`, `create_layer`, `measure_distance`, `execute_command`, `create_layout`, `check_civil3d_status`, `list_civil3d_alignments`, `create_civil3d_surface`, etc.).
  - Standardized all tool input parameters, XML docstrings, and analytical math utilities (`calculate_distance`, `calculate_polygon_area`, `build_batch_geometry_lisp`) to English signatures.
  - Standardized Gateway REST models, endpoints, and JSON serialization keys to English while maintaining backward-compatibility aliases for existing clients.
  - Synchronized documentation across `README.md`, `docs/TOOLS_REFERENCE.md`, `docs/TOOLS_CHEAT_SHEET.md`, `docs/GETTING_STARTED.md`, `docs/TROUBLESHOOTING.md`, and agent skills.
- Standardized tool count to 45 across `README.md`, `docs/GETTING_STARTED.md`, `AutoCAD.McpPython/README.md`, and example configs.
- Modernized root `README.md` with centered HTML hero section, badges, and quick navigation breadcrumbs.

---

## [2.3.0] - 2026-11-07

### Added
- **Python MCP Server (`AutoCAD.McpPython/`) with Instant `uvx` Support:**
  - Complete implementation based on FastMCP providing 100% functional parity across all 43 tools.
  - Packaged with Hatchling and `uv` for zero-install execution via `uvx luiccian-autocad-mcp`.
  - Modules `cad_math.py` (pure analytical geometry) and `client.py` (asynchronous HTTP client with `httpx`).
  - Automated test suite with `pytest` and `pytest-asyncio` (9 passing unit tests).
- **Dynamic Network Support & Simplified Port Configuration:**
  - Simplified port configuration using `AUTOCAD_GATEWAY_PORT: "5055"` instead of full URLs, automatically constructing local endpoints in C# and Python.
  - Dynamic resolution of `AUTOCAD_GATEWAY_PORT` in native AutoCAD command `AI_START_SERVER` and both MCP clients.
- **Dynamic Token Management in AutoCAD:**
  - New native AutoCAD commands: `AI_SHOW_CONFIG` (status & token inspection), `AI_SET_TOKEN` (hot-reloading token in memory), and `AI_GENERATE_TOKEN` (cryptographic random token generator with Windows environment variable persistence).
  - PowerShell utility script `scripts/set-gateway-token.ps1` for automatic synchronization between Windows user variables and AI client configs.
- **MCP Catalog Expansion to 43 Specialized Tools:**
  - **`DrawingTools` Module (7 tools):** Strongly-typed parametric geometry (`dibujar_linea`, `dibujar_polilinea`, `dibujar_rectangulo`, `dibujar_circulo`, `dibujar_arco`, `insertar_texto`, `insertar_bloque`) implemented with metric `entmake`, independent of OSNAP and preserving active layers.
  - **`LayerTools` Module (3 tools):** Layer management and state control (`crear_capa`, `establecer_capa_actual`, `establecer_estado_capa` for visibility, freeze/thaw, and lock/unlock).
  - **`MeasurementTools` Module (4 tools):** Local analytical computational geometry (`medir_distancia` 2D/3D with azimuth and slope, `calcular_area_poligono` using Gauss algorithm and centroid, `limpiar_y_purgar_dibujo` with `AUDIT`, and `regenerar_todo` with `REGENALL`).
  - **`Civil3DTools` Module:** Added `consultar_perfil_longitudinal` for parametric ground profile sampling along alignments with slope and extreme elevation analysis.
- **CI/CD Hardening & GitHub Governance:**
  - Headless CI compilation via fallback NuGet packages (`AutoCAD.NET 26.0.0` and `Speckle.Civil3D.API 2027.0.1`).
  - Node 24 runner opt-in (`FORCE_JAVASCRIPT_ACTIONS_TO_NODE24: true`).
  - Automated release pipeline (`release.yml`) and PyPI publication chain.

### Changed
- **Folder and Project Standard Re-architecture:**
  - Standardized all projects to Microsoft guidelines: `AutoCAD.Gateway`, `AutoCAD.McpServer`, and `AutoCAD.McpPython`.
  - Flattened redundant `src/` hierarchy within `AutoCAD.Gateway`.
  - Renamed scripts to kebab-case: `build.ps1`, `start-mcp.ps1`, `set-gateway-token.ps1`.
- **License Switch to Apache License 2.0:**
  - Transitioned repository licensing from MIT to Apache License Version 2.0 (Copyright 2026 LuiccianDev).
- **Official Branding & Attribution (Luiccian):**
  - Attribution and creator credits to **Luiccian** (`LuiccianDev`) across assemblies, packages, and AutoCAD welcome banners.
  - Standardized default security token to `luiccian-autocad-token-2027`.

---

## [2.2.0] - 2026-11-06

### Added
- **Full Open-Source Documentation Suite:**
  - `docs/ARCHITECTURE.md`: Architecture document with Mermaid C4 diagrams and UI thread concurrency lifecycle.
  - `docs/GETTING_STARTED.md`: 5-minute quickstart guide for developers and end users.
  - `docs/TOOLS_REFERENCE.md`: Technical reference manual for MCP tools.
  - `docs/TROUBLESHOOTING.md`: Common issue resolution guide (NETLOAD, file locking, ports, and tokens).
  - `ROADMAP.md`: Strategic roadmap and future project milestones.
  - `SECURITY.md`, `SUPPORT.md`, `CODE_OF_CONDUCT.md`: Open-source community governance standards.
- **Community Templates (.github/):**
  - Issue templates for bug reports (`bug_report.md`) and feature requests (`feature_request.md`).
  - Standardized pull request template (`PULL_REQUEST_TEMPLATE.md`).
  - Continuous Integration (CI) GitHub Actions workflow (`ci.yml`) for .NET 10 on Windows.
- **Practical Examples Directory (`examples/`):**
  - Ready-to-use configurations for Claude Desktop and Antigravity / Cursor / VS Code.
  - Diagnostic scripts in PowerShell and Bash.
  - Sample metric parametric AutoLISP routine (`sample_metro_tunnel.lsp`).

---

## [2.1.0] - 2026-11-05

### Added
- **Sheet Layouts, Title Blocks & PDF Plotting Tools (5 tools):**
  - `crear_layout`: Programmatic paper space layout creation.
  - `configurar_hoja_layout`: Metric paper sizing (A0 to A4), virtual plotter `DWG To PDF.pc3`, and plot style `monochrome.ctb`.
  - `crear_viewport`: Viewport creation with metric scale (`1000/Scale XP`) centered on model coordinates.
  - `insertar_cajetin_parametrico`: Standardized technical title blocks with dynamic fields.
  - `exportar_pdf`: Physical PDF plotting from layout.
- **Vision Tool `capturar_pantalla_autocad`:** Active viewport screenshot export for multimodal AI feedback.
- **Dynamic AutoLISP Support:** Tools `ejecutar_lisp` and `cargar_archivo_lisp` for evaluating routines and manipulating `entmake` lists.

---

## [2.0.0] - 2026-11-04

### Added
- **Native Autodesk Civil 3D 2027 Integration:**
  - `Civil3DService` and `NullCivil3DService` loaded conditionally via reflection to maintain AutoCAD compatibility.
  - Specialized MCP tools: TIN surface inspection (`listar_superficies_civil3d`), elevation queries (`consultar_elevacion_terreno`), horizontal alignments (`listar_alineamientos_civil3d`), station/offset calculations, and alignment/surface generation.
- **.NET 10 & C# 13 Migration:** Complete migration to .NET 10 SDK with strict nullable reference types (`#nullable enable`).

---

## [1.0.0] - 2026-11-01

### Added
- **Initial Ecosystem Release:**
  - Native `AutoCAD.Gateway` plugin with thread-safe UI injection via `Application.Idle` and `ConcurrentQueue`.
  - `AutoCAD.McpServer` implementing MCP v2.2 over STDIO transport.
