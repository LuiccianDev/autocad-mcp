# AutoCAD AI Gateway — Technical Reference

**Version:** 2.7.0  
**Target Framework:** .NET 10 (`net10.0-windows`)  
**Host Platform:** Autodesk AutoCAD 2027 & Civil 3D 2027 (x64)  
**Technology:** C# / AutoCAD Managed .NET API (`acmgd`, `acdbmgd`, `accoremgd`, `AeccDbMgd`)  
**Transport:** Loopback HTTP/1.1 (`127.0.0.1:<port>`, default port `5055` or ephemeral fallback)

---

## 1. Overview

**AutoCAD AI Gateway** is an in-process managed Class Library compiling to `AutoCAD.Gateway.dll` (loaded inside `acad.exe` via `NETLOAD` or the Autoloader `.bundle`). It exposes **62 REST endpoints** over a hardened loopback `TcpListener` so MCP servers (`AutoCAD.McpPython` and `AutoCAD.McpServer`) can inspect and mutate AutoCAD 2027 and Civil 3D 2027 drawings transactionally.

---

## 2. Core Components

| Path | Responsibility |
| :--- | :--- |
| `Main.cs` | `IExtensionApplication` entry point and graceful server teardown on exit. |
| `Commands/GatewayCommands.cs` | Registers interactive console commands: `AI_START_SERVER`, `AI_STOP_SERVER`, `AI_SHOW_CONFIG`, `AI_SET_TOKEN`, `AI_GENERATE_TOKEN`, `AI_ALLOW_EDIT`, `AI_EDIT_GUARD`, `AI_RESTRICTED_MODE`. |
| `Server/HttpGatewayServer.cs` | Loopback `TcpListener` HTTP/1.1 keep-alive server with `MaxConcurrentConnections = 32`, bounded overload refusals (`_overloadGate = 8`), and write timeouts (`10s` / `1s` overload). |
| `Server/RequestRouter.cs` | Dispatches all 62 routes with standardized JSON envelopes (`status`, `ok`, `duration_ms`, `error.hint`). |
| `Core/DocumentSessionManager.cs` | Tracks managed vs. unmanaged drawings, optimistic revisions, `EditGuardEnabled`, `RestrictedExecutionEnabled`, and Windows 8.3 path canonicalization. |
| `Core/AutoCADCommandDispatcher.cs` | Serializes `SendStringToExecute` commands onto `Application.Idle` with `\x03\x03` guards and timeout-bounded `IsExecuteInFlight` tracking. |
| `Services/LispBridge.cs` | In-memory synchronous AutoLISP bridge with lexical callbacks, bounded streaming `.lsp` reads, and opt-in `(vl-load-com)`. |
| `Services/Entity*.cs`, `DraftingService.cs`, `LayerService.cs`, `BlockService.cs`, `LayoutService.cs`, `ViewportService.cs`, `TitleBlockBuilder.cs`, `PlottingService.cs`, `RasterImageService.cs`, `DocumentControlService.cs`, `Civil3DService.cs` | Native ObjectARX and Civil 3D transaction services enforcing resource budgets, reparse-point checks, and explicit `overwrite`/`create_directories` opt-ins. |

---

## 3. Security Model

- **Authentication:** Random 256-bit ephemeral `X-Gateway-Token` minted on startup and published to `%LOCALAPPDATA%\AutoCAD.Gateway\instances\{pid}.json` (owner-only DACL, required ISO-8601 `started_utc`). Verified via constant-time SHA-256 comparison (`FixedTimeEquals`). No CORS headers are emitted; `Host`, `Origin`, `Referer`, and `Sec-Fetch-*` checks block DNS rebinding and browser CSRF.
- **Edit Guard (`AUTOCAD_GATEWAY_EDIT_GUARD`, default `1`):** Protects pre-existing unmanaged drawings. Unlocking requires the local AutoCAD console command `AI_ALLOW_EDIT` (HTTP `allow=true` returns `403 edit_guard_console_only`).
- **Restricted Mode (`AUTOCAD_GATEWAY_RESTRICTED_MODE`, default `1`):** Blocks `/execute`, `/lisp/eval`, `/lisp/load`, unmanaged document close/save/open/activate/cancel, `create_directories=true` on save/PDF export, and non-allowlisted system variables.
- **Console-Only Sink Guard:** `AI_ALLOW_EDIT`, `AI_EDIT_GUARD`, `AI_RESTRICTED_MODE`, `AI_STOP_SERVER`, `AI_SET_TOKEN`, and `AI_GENERATE_TOKEN` reject invocation from scripts, AutoLISP, or in-flight `/execute` dispatches.
- **System Variables & Filesystem:** Enforces a 42-entry denylist (C# and Python), drawing-scoped allowlisting in Restricted Mode, UNC/control-character rejection, and top-down reparse-point/symlink validation.

See [SECURITY.md](../SECURITY.md) for full policy details and [docs/TOOLS_REFERENCE.md](../docs/TOOLS_REFERENCE.md) for the complete route and tool reference.

---

## 4. Build, Install & Diagnostics

```powershell
# Build the solution in Release mode
.\scripts\build.ps1

# Install, verify, or uninstall the Autoloader .bundle
.\scripts\install-bundle.ps1
.\scripts\install-bundle.ps1 -Verify
.\scripts\install-bundle.ps1 -Uninstall

# Run read-only connectivity diagnostics against the active session
.\examples\scripts\test_gateway.ps1
```

In AutoCAD 2027, run `AI_START_SERVER` (or let the Autoloader bundle load it at startup) and `AI_SHOW_CONFIG` to inspect the bound port, guard flags, and masked token.
