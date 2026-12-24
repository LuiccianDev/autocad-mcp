# System Architecture — AutoCAD MCP (`autocad-mcp`)

This document details the architectural principles, network topology, concurrency model, output protocol, and UI thread synchronization mechanisms powering the integration with Autodesk AutoCAD 2027 and Civil 3D 2027.

---

## 1. Topology Overview

The **AutoCAD MCP** ecosystem operates using a decoupled, two-tier architecture connected via industry-standard protocols:

```mermaid
flowchart TD
    subgraph ClientLayer["AI Client Layer"]
        AIC["AI Client\n(Antigravity / Claude / Cursor / VS Code)"]
    end

    subgraph MCPLayer["Translation & Protocol Layer (AutoCAD.McpServer / AutoCAD.McpPython)"]
        STDIO["STDIO Transport (JSON-RPC)"]
        ToolsReg["Tool Mode & Annotation Registry\n(granular: 90 | compound: 10 | core: 28)"]
        ResultAdapter["Output Protocol Adapter\n(McpResultAdapter / mcp_result.py)"]
        HTTPClient["Typed HTTP Client\n({pid}.json Discovery + X-Gateway-Token)"]
    end

    subgraph GatewayLayer["Native CAD Layer (AutoCAD.Gateway.dll)"]
        HTTPServer["HttpGatewayServer\n(Loopback 127.0.0.1 TcpListener)"]
        AuthGuard["HttpRequestGuard & HttpWireCodec\n(Token + Host + CSRF + Content-Length)"]
        Router["RequestRouter\n(62 REST Endpoints)"]
        SessionMgr["DocumentSessionManager\n(Edit Guard + Monotonic Revisions)"]
        Queue["AutoCADCommandDispatcher\n(ConcurrentQueue + Application.Idle)"]
        NativeServices["Transactional Services\n(Entity, Drafting, RasterImage, Layer, Layout, Viewport, TitleBlock, Plotting, LispBridge)"]
        CivilService["Civil3DServiceFactory\n(Dynamic Reflection over AeccDbMgd)"]
    end

    subgraph AutoCADApp["Autodesk AutoCAD 2027 / Civil 3D (acad.exe)"]
        UIThread["Main UI Thread (MdiActiveDocument)"]
        CADDatabase["DWG Database (.NET ObjectARX)"]
    end

    AIC <-->|"JSON-RPC (STDIO)"| STDIO
    STDIO --> ToolsReg
    ToolsReg --> HTTPClient
    HTTPClient --> ResultAdapter
    ResultAdapter --> STDIO
    HTTPClient <-->|"HTTP Loopback 127.0.0.1\nHeader: X-Gateway-Token"| HTTPServer
    HTTPServer --> AuthGuard
    AuthGuard --> Router
    Router --> SessionMgr
    Router -->|"Non-Modal Commands"| Queue
    Queue -->|"PostMessageW + SendStringToExecute"| UIThread
    Router -->|"Acad.Read / Acad.Write"| NativeServices
    NativeServices <-->|"ObjectARX Transactions"| CADDatabase
    Router -->|"Civil Operations"| CivilService
    CivilService <-->|"AeccDatabase"| CADDatabase
```

---

## 2. Decoupled Components & Mandatory Complementarity

| Component | Execution Environment | Critical Role |
|---|---|---|
| **AutoCAD.Gateway** | In-process within `acad.exe` (loaded via `NETLOAD` or Autoloader `.bundle`). | **Sensor & Actuator:** Direct memory access to the active AutoCAD process. Transactionally queries/mutates the drawing database (`Acad.Read` / `Acad.Write`), enforces Edit Guard, and dispatches UI-thread instructions safely. |
| **AutoCAD.McpServer / McpPython** | Independent console process (.NET 10 / Python FastMCP). | **AI Translator:** Implements Model Context Protocol (MCP v2.2). Exposes 90 tools (`granular`), 10 domain routers (`compound`), or 28 tools (`core`), validates parameters, and formats `compact` / `json` `CallToolResult` envelopes. |

> [!IMPORTANT]
> **Why neither component can be used in isolation:**
> - The **MCP Server** alone cannot access COM objects or the ObjectARX engine without the in-process Gateway.
> - The **Gateway** alone would force AI agents to improvise terminal scripts via PowerShell or cURL, burning context tokens on raw JSON dumps and losing typed schema validation and MCP `ToolAnnotations`.

---

## 3. Transport, Discovery & Security (`v2.7.0`)

- **Loopback `TcpListener`, HTTP/1.1 Keep-Alive & `{pid}.json` Discovery:** `HttpGatewayServer` binds strictly to `127.0.0.1` on an ephemeral or configured port and writes an owner-only `{pid}.json` discovery file verified against reparse points and OS process start time (PID reuse protection). Both `AutoCADGatewayClient` (.NET) and `client.py` (Python) canonicalize `localhost` to `127.0.0.1`, fail closed on invalid endpoint/token configuration (`config_error`), and use HTTP/1.1 keep-alive (`45s` idle timeout). Python discovery is lazy, async, and cached (`30s` TTL with dead-PID caching).
- **Concurrency Caps & Pressure Shedding:** `HttpGatewayServer` bounds concurrent sockets (`MaxConcurrentConnections = 32`, returning `503 service_unavailable` when saturated) and sheds idle keep-alive sockets once fewer than `KeepAliveReserveSlots = 4` slots remain so idle pools cannot starve active callers.
- **`HttpRequestGuard`, `HttpWireCodec` & Shared Budgets:** Enforces constant-time `X-Gateway-Token` comparison, strict `Host` validation, `Origin`/`Referer`/`Sec-Fetch-*` CSRF rejection, fixed `Content-Length` framing, non-ASCII head rejection (`400`), queue caps (`MaxMainThreadQueueDepth = 256`, `MaxCommandQueueDepth = 64`, `503 queue_full`), execute command cap (`64 KiB`), geometry vertex cap (`10,000`), table bounds, `16 MiB` JSON/HTTP response caps, context scan caps (`50,000` entities; `2,000` layers/texts/blocks), and LISP nesting depth limit (`64`) with lexically bound callbacks.
- **`DocumentSessionManager` (Edit Guard, Restricted Mode & Optimistic Concurrency):** Tracks per-document session IDs, monotonic database mutation revisions, and `IsManaged` flags. Both Edit Guard and Restricted Mode default to **enabled** (`AUTOCAD_GATEWAY_EDIT_GUARD=0` / `AUTOCAD_GATEWAY_RESTRICTED_MODE=0` to opt out). Pre-existing drawings are protected until the local AutoCAD operator unlocks them via `AI_ALLOW_EDIT` (or creates a managed drawing with `new_drawing`); `POST /session/allow-edit` only permits revocation (`allow=false`) over HTTP and rejects `allow=true` with `403 edit_guard_console_only`. Document lifecycle mutations enforce Edit Guard, Restricted Mode, and explicit `overwrite` / `create_directories` opt-ins. Raw `/execute` blocks `AI_*` Gateway control commands with `403 blocked_command` even when Restricted Mode is disabled, and `LispBridge` omits `(vl-load-com)` unless `AUTOCAD_GATEWAY_ALLOW_LISP_COM=1`.
- **Standardized Gateway Envelope & Timeouts:** `RequestRouter` wraps responses with `ok`, `status`, and `duration_ms`, plus structured `error.hint` diagnostics. Clients apply a `10s` headroom over Gateway deadlines and normalize request timeouts to `timeout`.

---

## 4. Concurrency Model & Thread Safety

Automating AutoCAD from external network services presents a major challenge: **AutoCAD is a Single-Threaded Apartment (STA) application** across its graphic viewport and document object model.

### The Risk
If a background worker thread directly invokes `Document.SendStringToExecute()` or starts a transaction on `Database`, AutoCAD throws a fatal exception (`InvalidOperationException: Drawing is busy` or an unhandled Access Violation).

### The Architecture Solution
1. **Asynchronous Background Ingestion:** Incoming HTTP requests are handled by `HttpGatewayServer` (`TcpListener`).
2. **Direct Main-Thread Marshaling (`Acad.Read` / `Acad.Write` / `Acad.RunOnDocumentAsync`):** Transactional ObjectARX operations marshal onto AutoCAD's main thread using `StartOpenCloseTransaction` for reads and single-transaction `Acad.Write` locks for atomic mutations, plus synchronous `LispBridge` execution on the command loop.
3. **Command Queue & `Application.Idle` (`AutoCADCommandDispatcher`):** Queued command strings are placed onto a `ConcurrentQueue<string>` and woken via `[DllImport("user32.dll")] PostMessageW` so the `Application.Idle` handler drains them on the UI thread and detaches immediately once empty.

```mermaid
sequenceDiagram
    participant IA as AI Client (MCP)
    participant GW as Gateway (TcpListener)
    participant Q as ConcurrentQueue
    participant CAD as AutoCAD UI Thread (Application.Idle)

    IA->>GW: POST /execute {"command": "_.LINE\n0,0\n10,0\n\n"}
    GW->>Q: Enqueue(command)
    GW-->>IA: HTTP 200 OK {"ok": true, "status": "enqueued"}
    Note over CAD: PostMessageW wakes AutoCAD UI loop...
    CAD->>CAD: Fires Application.Idle event
    CAD->>Q: TryDequeue(out command)
    CAD->>CAD: SendStringToExecute(command)
    Note over CAD: Geometry rendered on screen
```

---

## 5. Modular Gateway Services & MCP Output Protocol (`v2.7.0`)

### Decomposed Gateway Services (`AutoCAD.Gateway/Services/`)
- **Context & Entity CRUD:** `AutoCADContextReader`, `EntityQueryService`, `EntityService`, `EntityBuilder`, `EntityModifier`, `EntityTransformer`.
- **Drafting, Blocks & Layers:** `DraftingService`, `RasterImageService`, `BlockService`, `LayerService`.
- **Plotting & Layouts:** `LayoutService`, `ViewportService`, `TitleBlockBuilder`, `PlottingService` (silent synchronous `PlotEngine` with `BACKGROUNDPLOT=0`).
- **Documents & AutoLISP:** `DocumentControlService`, `LispBridge`.
- **Shared Contracts (`AutoCAD.Gateway.Contracts`):** `GatewayProtocol`, `GatewayToolCatalog`, `LineWeightPolicy`, `DwgVersionPolicy`, `PlottingPolicy`, `OutputFormat`, `ToolAnnotationPolicy`, `GatewayIoHelpers`, `WakeCoalescer`, `CommandLineState`, `SecurityPolicy`.
- **Off-UI-Thread I/O & Batch Efficiency:** `POST /batch` executes inside a single ObjectARX transaction with symbol-table caching; context scans pre-filter by `RXClass`/`ObjectClass` and defer extents computation; `GatewayIoHelpers` offloads screenshot encoding (`PrintWindow`) and pre-save/pre-plot filesystem probes (`overwrite`, `create_directories`, reparse checks, lock probes) off the AutoCAD UI thread; and `PlottingService` temporarily activates inactive layouts before `PlotInfoValidator.Validate` and falls back to `DWG To PDF.pc3` on non-PDF printers.
- **Direct .NET MCP Adapter:** `CatalogDirectMcpServerTool` routes direct `core`/`granular` tools through the shared catalog with scalar `anyOf` schema precision.

### MCP Output Protocol (`McpResultAdapter` / `mcp_result.py`)
- **`AUTOCAD_MCP_OUTPUT_FORMAT=compact` (default):** Emits token-reduced tabular/key-value summaries in `content[0].text` paired with full JSON in `structuredContent`.
- **`AUTOCAD_MCP_OUTPUT_FORMAT=json`:** Emits legacy raw JSON strings in `content[0].text` alongside `structuredContent`.
- **Native Protocol Semantics:** Validation, Gateway, and partial-batch errors set `CallToolResult.isError = true` (omitting `structuredContent`); `capture_screenshot(inline=true)` returns native `ImageContent` (`image/png`) without raw base64 in text or `structuredContent`; all tools advertise deterministic `ToolAnnotations`.

---

## 6. Command Robustness: Auto-Cancellation & Non-Modal Execution

### Escape Sequence Injection (`\x03\x03`)
Every command dispatched by `AutoCADCommandDispatcher` automatically prepends and appends `\x03\x03` (equivalent to double `Ctrl+C` / `ESC`). This resets AutoCAD to a clean command prompt if a prior routine left an uncommitted prompt open.

### Text-Mode Interactive Commands (`_.-`)
To prevent Windows modal dialogs from halting remote execution, command-line fallbacks strictly use text-mode variants:
- `_.-LAYER` instead of `LAYER`.
- `_.-INSERT` instead of `INSERT`.
- `_.-PLOT` instead of `PLOT`.

---

## 7. Autodesk Civil 3D Dynamic Integration

To ensure `AutoCAD.Gateway` does not crash on machines running vanilla AutoCAD:
- `Civil3DServiceFactory` dynamically inspects process memory at runtime to detect `AeccDbMgd.dll`.
- If present, it initializes `Civil3DService` enabling TIN surface inspection/creation, longitudinal profiles, cross-sections, and alignment operations.
- If absent, it initializes `NullCivil3DService`, returning structured metadata indicating Civil 3D is inactive without throwing exceptions.
