# AutoCAD MCP Server (.NET 10)

**Version:** 3.0.0  
**Target Framework:** .NET 10 (`net10.0`)  
**Protocol:** Model Context Protocol (MCP v2.2)  
**Transport:** STDIO (JSON-RPC)  
**Backend:** Fail-closed HTTP/1.1 client discovering `AutoCAD.Gateway` via `%LOCALAPPDATA%\AutoCAD.Gateway\instances\{pid}.json`  
**Generated Binaries:** `AutoCAD.McpServer.dll` (portable) and `AutoCAD.McpServer.exe` (Windows apphost)

---

## 1. Overview

`AutoCAD.McpServer` exposes **90 typed MCP tools across 10 domains** (76 canonical actions + 14 legacy aliases) to AI clients such as Antigravity, Claude Desktop, Cursor, and VS Code.

- **Tool Exposure (`AUTOCAD_MCP_TOOL_MODE`):** `granular` (90 tools, default), `compound` (10 domain routers `autocad_context` through `autocad_execution`), or `core` (28 standalone tools).
- **Output Format (`AUTOCAD_MCP_OUTPUT_FORMAT`):** `compact` (default, token-reduced summaries + full `structuredContent`) or `json` (raw JSON text).
- **STDIO Safety:** Logging providers are cleared at startup (`builder.Logging.ClearProviders()`); diagnostics write strictly to `Console.Error` (`stderr`) so `stdout` stays reserved for JSON-RPC framing.
- **Fail-Closed Discovery:** Automatically resolves live descriptors matching the current user (`started_utc` required). Returns `gateway_unreachable` without falling back to an unverified listener on port `5055` when no live descriptor or explicit `AUTOCAD_GATEWAY_URL`/`AUTOCAD_GATEWAY_PORT` is configured.

For complete schemas and tool annotations (`readOnlyHint`, `destructiveHint`, `idempotentHint`, `openWorldHint`), see [docs/TOOLS_REFERENCE.md](../docs/TOOLS_REFERENCE.md).

---

## 2. Client Configuration (Zero-Config Discovery)

Leave `AUTOCAD_GATEWAY_TOKEN` unset so the server discovers each AutoCAD session's ephemeral 256-bit token automatically:

```json
{
  "mcpServers": {
    "autocad-mcp": {
      "command": "dotnet",
      "args": [
        "C:\\Path\\To\\autocad-mcp\\AutoCAD.McpServer\\bin\\Release\\net10.0\\AutoCAD.McpServer.dll"
      ],
      "env": {
        "AUTOCAD_MCP_TOOL_MODE": "compound",
        "AUTOCAD_MCP_OUTPUT_FORMAT": "compact"
      }
    }
  }
}
```

---

## 3. Build & Launch

```powershell
# Build the entire solution (Release)
.\scripts\build.ps1

# Launch STDIO server with optional tool mode / output format
.\scripts\start-mcp.ps1 -ToolMode compound -OutputFormat compact

# Optional: pass a custom token safely via [SecureString] (never plaintext CLI args)
$sec = Read-Host -AsSecureString "Gateway token"
.\scripts\start-mcp.ps1 -GatewayToken $sec
```
