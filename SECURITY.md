# Security Policy for AutoCAD MCP (`autocad-mcp`)

Workstation and CAD environment security and integrity are paramount. Because **AutoCAD AI Gateway** interacts directly with the memory and process space of `acad.exe`, and **AutoCAD.McpServer** / **AutoCAD.McpPython** communicate over loopback HTTP and STDIO, strict security controls apply by default.

---

## Supported Versions

Active security updates and bug fixes are provided for the following versions:

| Component | Version | Support Status |
|---|---|---|
| `AutoCAD.Gateway` | v2.7.x | Supported |
| `AutoCAD.McpServer` | v2.7.x | Supported |
| `AutoCAD.McpPython` | v2.7.x | Supported |
| .NET SDK | .NET 10 | Supported |
| Autodesk Platform | AutoCAD / Civil 3D 2027 | Supported |

---

## Security Model & Default Protections

1. **Loopback-Only Binding (`127.0.0.1`):**
   - `AutoCAD.Gateway` binds strictly to `http://127.0.0.1:<port>/` (default port `5055`, falling back to an ephemeral port if occupied).
   - Never expose the Gateway port to public or LAN interfaces without an authenticated encrypted tunnel (TLS/mTLS).
   - Requests are checked for `Host` loopback allowlisting, browser CSRF headers (`Origin`, `Referer`, `Sec-Fetch-*`), strict ASCII HTTP/1.1 framing, `Content-Type: application/json`, and bounded connection/body/write limits.

2. **Ephemeral Per-Session Authentication (`X-Gateway-Token`):**
   - When `AUTOCAD_GATEWAY_TOKEN` is unset (recommended for single-user workstations), `AutoCAD.Gateway` mints a random 256-bit ephemeral token per session via CSPRNG and publishes it to an owner-only descriptor at `%LOCALAPPDATA%\AutoCAD.Gateway\instances\{pid}.json` (with required ISO-8601 `started_utc` PID-reuse metadata).
   - Both MCP clients (`AutoCAD.McpServer` and `AutoCAD.McpPython`) discover live descriptors automatically and fail closed with `gateway_unreachable` when no live descriptor or explicit endpoint (`AUTOCAD_GATEWAY_URL` / `AUTOCAD_GATEWAY_PORT`) is configured, preventing silent fallback to an unverified listener on port `5055`.
   - Token comparisons use constant-time SHA-256 verification (`FixedTimeEquals`).
   - Console management commands in AutoCAD (interactive command line only):
     - `AI_SHOW_CONFIG`: Displays server status, guard state, and masked token.
     - `AI_GENERATE_TOKEN`: Mints a new 256-bit session token in memory and refreshes `{pid}.json`.
     - `AI_SET_TOKEN`: Sets a custom token in memory (minimum 16 characters; echoed in command history — prefer `AI_GENERATE_TOKEN`).
   - Optional PowerShell helper (never accepts plaintext tokens on the command line):
     ```powershell
     # Generate a new 256-bit token for the current PowerShell session:
     .\scripts\set-gateway-token.ps1

     # Supply a custom token interactively without shell history exposure:
     .\scripts\set-gateway-token.ps1 -Prompt -Persist
     ```

3. **Safe-by-Default Edit Guard & Restricted Mode:**
   - **Edit Guard (`AUTOCAD_GATEWAY_EDIT_GUARD`, default `1`):** Protects pre-existing unmanaged drawings from mutations, saving/overwriting, closing, and command cancellation. Unlock per drawing strictly from the local AutoCAD console via `AI_ALLOW_EDIT` (HTTP `allow=true` returns `403 edit_guard_console_only`). Toggle globally only from the console via `AI_EDIT_GUARD`.
   - **Restricted Mode (`AUTOCAD_GATEWAY_RESTRICTED_MODE`, default `1`):** Blocks raw CLI execution (`/execute`), AutoLISP evaluation/loading (`/lisp/eval`, `/lisp/load`), unmanaged document lifecycle actions, directory creation on save/PDF export, and non-allowlisted AutoCAD system variables. Toggle globally only from the console via `AI_RESTRICTED_MODE`.
   - Console-only `AI_*` control commands enforce both `/execute` token/LISP-form filtering and an interactive-invocation sink guard checking `CMDACTIVE`, `LispBridge.IsEvaluating`, and bounded `AutoCADCommandDispatcher.IsExecuteInFlight`.
   - System variable writes enforce an expanded 42-entry security/path/Registry denylist, reject UNC prefixes and control characters, and restrict `POST /sysvar` to drawing-scoped drafting variables while Restricted Mode is active.
   - `LispBridge` omits `(vl-load-com)` unless `AUTOCAD_GATEWAY_ALLOW_LISP_COM=1`.

4. **Filesystem, Resource & CI/CD Hardening:**
   - Local path validation enforces absolute Windows paths, blocks UNC/device prefixes, traversal, NTFS ADS colons, DOS reserved names, and performs top-down reparse-point/symlink validation before directory creation and across UI-thread re-checks.
   - Write operations enforce explicit `overwrite=false` and `create_directories=false` opt-ins.
   - Release workflows pin all external GitHub Actions to 40-character commit SHAs, enforce `permissions: {}` default-deny scoping, validate exact SemVer tag-to-commit identity, and isolate `publish-release` behind the `release` environment alongside `pypi`/`testpypi` Trusted Publishing.

---

## Reporting a Vulnerability

If you discover a security vulnerability in this project:

1. **DO NOT file a public issue on GitHub.**
2. Submit a report through **GitHub Private Vulnerability Reporting** (*Security* -> *Advisories* -> *New draft advisory*).
3. Include:
   - Clear description of the vulnerability and affected trust boundary.
   - Minimal local reproduction steps or proof-of-concept.
   - Potential impact on the workstation, credentials, or DWG files.
4. Maintainers will acknowledge your report within 48 business hours and coordinate a fix prior to any public disclosure.
