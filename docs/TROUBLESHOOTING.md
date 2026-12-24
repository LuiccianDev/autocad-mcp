# Troubleshooting Guide — AutoCAD MCP (`autocad-mcp`)

This document provides direct solutions to the most frequent issues encountered when building, loading, or interacting with **AutoCAD MCP Server & Gateway** (`autocad-mcp`).

---

## 1. Issues with `NETLOAD` in AutoCAD

### Problem: "Cannot load assembly" or Windows Security Block
**Cause:** Windows automatically flags compiled or downloaded `.dll` binaries as potentially untrusted (*Zone.Identifier: 3*).  
**Solution:**
Open PowerShell as Administrator and unblock the assembly:
```powershell
Unblock-File -Path ".\AutoCAD.Gateway\bin\Release\net10.0-windows\AutoCAD.Gateway.dll"
```
Then, inside AutoCAD, run `NETLOAD` again.

---

### Problem: "File locked by another process" during rebuild (`CS2012`)
**Cause:** Once AutoCAD loads a .NET DLL with `NETLOAD`, the assembly is held locked in memory by `acad.exe` until AutoCAD exits completely.  
**Solution:**
1. Close all active AutoCAD 2027 instances before rebuilding via `.\scripts\build.ps1`.
2. Alternatively, terminate hung `acad.exe` processes from Task Manager before rebuilding.

---

## 2. Session Discovery, Ports & Authentication

### Problem: MCP client cannot find the running AutoCAD Gateway
**Cause:** `AutoCAD.Gateway.dll` was loaded via `NETLOAD` (or Autoloader `.bundle`), but `AI_START_SERVER` has not been executed in the active AutoCAD session, or an orphaned `{pid}.json` discovery file exists.  
**Diagnostics:**
Inside AutoCAD, run:
```text
AI_SHOW_CONFIG
```
**Solution:**
1. Run `AI_START_SERVER` inside AutoCAD 2027 or Civil 3D 2027.
2. Leave `AUTOCAD_GATEWAY_TOKEN` and `AUTOCAD_GATEWAY_PORT` unset in your MCP client config so the server auto-discovers the active `{pid}.json` session file.
3. If you pinned a custom port or multiple AutoCAD instances are open, verify the active port in `AI_SHOW_CONFIG` or set `AUTOCAD_GATEWAY_PORT` explicitly.

---

### Problem: HTTP `401 Unauthorized` when calling the Gateway
**Cause:** The `X-Gateway-Token` header sent by the MCP client does not match the session token active in `AutoCAD.Gateway`.  
**Solution:**
1. For zero-config auto-discovery, leave `AUTOCAD_GATEWAY_TOKEN` unset so the MCP server reads the token directly from `{pid}.json`.
2. If you pinned a custom token via `AI_SET_TOKEN` inside AutoCAD, verify the exact same value is set in `AUTOCAD_GATEWAY_TOKEN` in your AI client config (`claude_desktop_config.json` or `mcp_config.json`).
3. You can inspect or rotate the token inside AutoCAD using:
   ```text
   AI_SHOW_CONFIG
   AI_GENERATE_TOKEN
   AI_SET_TOKEN
   ```
4. Or configure/clear your local environment token safely (without plaintext CLI arguments) using:
   ```powershell
   .\scripts\set-gateway-token.ps1
   .\scripts\set-gateway-token.ps1 -Prompt -Persist
   .\scripts\set-gateway-token.ps1 -Clear -Persist
   ```

---

## 3. Edit Guard & Optimistic Concurrency Errors

### Problem: Mutations fail with `edit_guard` or `edit_guard_console_only`
**Cause:** Edit Guard is enabled by default and protects pre-existing user drawings from unintended modifications until the local AutoCAD operator explicitly unlocks them. Unlocking via HTTP (`allow_edit_document(allow=True)`) is disabled.  
**Solution:**
- Run `AI_ALLOW_EDIT` in the AutoCAD command line to unlock the active drawing for Gateway edits (or toggle global protection with `AI_EDIT_GUARD` / `AUTOCAD_GATEWAY_EDIT_GUARD=0`), or create a new Gateway-managed drawing with `new_drawing`.

### Problem: Raw `/execute` or `/lisp/*` calls fail with `restricted_mode` or `blocked_command`
**Cause:** Restricted Mode is enabled by default to block arbitrary CLI and AutoLISP execution. Even when disabled, `/execute` blocks `AI_*` Gateway control commands with `blocked_command`.  
**Solution:**
- Prefer native transactional MCP tools whenever possible.
- To enable raw CLI/AutoLISP for a trusted local session, run `AI_RESTRICTED_MODE` in the AutoCAD command line or set `AUTOCAD_GATEWAY_RESTRICTED_MODE=0` in AutoCAD's environment. To also pre-load ActiveX COM (`(vl-load-com)`) in `LispBridge`, set `AUTOCAD_GATEWAY_ALLOW_LISP_COM=1`.

### Problem: File operations fail with `already_exists` or `not_found`
**Cause:** `save_drawing`, `close_document(save_as=...)`, and `export_pdf` require explicit opt-ins before replacing existing files or creating missing parent directories.  
**Solution:**
- Pass `overwrite=true` to intentionally replace an existing `.dwg` or `.pdf`.
- Pass `create_directories=true` to create missing parent folders (while Restricted Mode is active, directory creation on save is blocked until unlocked via `AI_RESTRICTED_MODE` or `AUTOCAD_GATEWAY_RESTRICTED_MODE=0`).

### Problem: Requests fail with `503 queue_full`, `503 service_unavailable`, or `response_too_large`
**Cause:** Gateway concurrency/queue budgets or the `16 MiB` response cap was exceeded.  
**Solution:**
- Wait for in-flight operations to drain and retry with exponential backoff; prefer `execute_native_batch` (up to 500 ops in one transaction) over bursts of individual HTTP calls.
- For large drawings, paginate with `query_entities(limit=..., cursor=...)` instead of pulling unbounded payloads.

### Problem: `export_pdf` logs a warning falling back to `DWG To PDF.pc3`
**Cause:** The target layout had `PlotConfigurationName` set to `None`, empty, an uninstalled plotter, or a non-PDF physical printer (commonly inherited from the Windows default printer on newly created layouts).  
**Solution:**
- This fallback is intentional so PDF exports do not fail on incompatible media sizes. To eliminate the warning and persist a PDF page setup on the tab, run `configure_layout_page(layout_name, plot_device="DWG To PDF.pc3", paper_size="A3")`.

### Problem: Mutations or pagination fail with `revision_conflict`
**Cause:** The drawing database changed between reading entity handles/cursors and submitting a mutation.  
**Solution:**
- Re-run `query_entities` or `get_entity` to obtain the current handles, coordinates, and `revision` before retrying.

---

## 4. Hanging Commands or UI Lockout in AutoCAD

### Problem: AutoCAD does not respond to injected commands or hangs in "waiting" prompt
**Cause:** A prior command triggered a Windows modal popup dialog (e.g. `LAYER` or `INSERT` instead of text-mode equivalents `_.-LAYER` or `_.-INSERT`), blocking text input.  
**Solution:**
1. Press `ESC` twice in AutoCAD or call `cancel_command`.
2. Prefer native transactional tools (`create_layer`, `insert_block`, `execute_native_batch`) over raw `execute_command`.
3. When using `execute_command`, strictly use the non-modal prefix `_.-` and end each parameter with newline `\n`.

---

## 5. MCP Server & STDIO Transport Integrity

### Problem: AI client (Claude / Antigravity) disconnects or reports "JSON-RPC parse error"
**Cause:** A component printed raw diagnostic text to `stdout`, or an invalid `AUTOCAD_MCP_TOOL_MODE` / `AUTOCAD_MCP_OUTPUT_FORMAT` value was passed. Under STDIO transport, `stdout` is strictly reserved for JSON-RPC framing.  
**Solution:**
- Never call `Console.WriteLine` inside `AutoCAD.McpServer`; write diagnostics strictly to `Console.Error.WriteLine` (`stderr`).
- Verify `AUTOCAD_MCP_TOOL_MODE` is one of `granular`, `compound`, or `core`, and `AUTOCAD_MCP_OUTPUT_FORMAT` is `compact` or `json` (invalid values fail fast to `stderr` with exit code `1`).

---

## 6. Autodesk Civil 3D Detection

### Problem: `check_civil3d_status` returns `civil_available: false` despite Civil 3D being installed
**Cause:** You launched AutoCAD using the *"Civil 3D 2027 as AutoCAD"* shortcut (vanilla AutoCAD profile without `AeccDbMgd.dll` loaded) instead of the primary metric Civil 3D profile.  
**Solution:**
Launch Civil 3D from the official shortcut: **Civil 3D 2027 Metric**. Open a drawing using a metric civil template (`_AutoCAD Civil 3D (Metric) NCS.dwt`) and run `NETLOAD` + `AI_START_SERVER` again.
