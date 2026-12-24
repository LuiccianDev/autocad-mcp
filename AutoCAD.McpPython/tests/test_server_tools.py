"""Tool introspection tests and Gateway network configuration validation."""

import asyncio
import json
import os
import threading
import time

import httpx
import pytest

from autocad_mcp.client import AutoCADGatewayClient, discover_live_instance, is_pid_alive
from autocad_mcp.server import mcp

EXPECTED_TOOLS = [
    # Module 1: Inspection, Context & Vision (8)
    "get_drawing_info",
    "get_layers",
    "get_entities",
    "get_drawing_extents",
    "get_texts",
    "list_blocks",
    "get_selection_count",
    "capture_screenshot",
    # Module 2: Parametric Geometry & Drawing (8)
    "draw_batch_geometry",
    "draw_line",
    "draw_polyline",
    "draw_rectangle",
    "draw_circle",
    "draw_arc",
    "insert_text",
    "insert_block",
    # Module 3: Advanced Layer Management (3)
    "create_layer",
    "set_current_layer",
    "set_layer_state",
    # Module 4: Measurement, Computational Geometry & Audit (4)
    "measure_distance",
    "calculate_polygon_area",
    "purge_and_audit_drawing",
    "regen_all",
    # Module 5: Execution, Control & AutoLISP (8)
    "ping_gateway",
    "execute_batch_commands",
    "execute_command",
    "evaluate_lisp",
    "load_lisp_file",
    "configure_drawing_units",
    "zoom_extents",
    "save_drawing",
    # Module 6: Sheet Layouts, Title Blocks & PDF Plotting (5)
    "create_layout",
    "configure_layout_page",
    "create_viewport",
    "insert_title_block",
    "export_pdf",
    # Module 7: Autodesk Civil 3D (9)
    "check_civil3d_status",
    "list_civil3d_surfaces",
    "get_surface_elevation",
    "list_civil3d_alignments",
    "get_alignment_station_offset",
    "get_point_at_station",
    "sample_longitudinal_profile",
    "create_civil3d_alignment",
    "create_civil3d_surface",
]


EXPECTED_PHASE3_TOOLS = [
    "query_entities",
    "get_entity",
    "modify_entity",
    "transform_entities",
    "delete_entities",
    "execute_native_batch",
    "delete_layer",
    "list_documents",
    "cancel_command",
    "allow_edit_document",
    "new_drawing",
    "open_drawing",
    "activate_document",
    "close_document",
    "get_system_variable",
    "set_system_variable",
]


EXPECTED_PHASE4_TOOLS = [
    "get_gateway_tools",
    "get_gateway_guide",
]


EXPECTED_PHASE5_TOOLS = [
    "create_dimension",
    "create_mleader",
    "create_hatch",
    "create_table",
    "insert_raster_image",
    "define_block",
    "get_block_definition",
    "get_block_attributes",
    "set_block_attributes",
    "list_xrefs",
    "explode_entities",
    "get_civil3d_surface_stats",
    "sample_civil3d_cross_section",
]


EXPECTED_ALIASES = [
    "read_layers",
    "read_objects",
    "read_texts",
    "read_selection",
    "list_available_blocks",
    "capture_screen",
    "clean_and_purge_drawing",
    "ping_autocad_gateway",
    "execute_lisp",
    "configure_drawing_environment",
    "configure_layout_sheet",
    "insert_parametric_titleblock",
    "get_station_coordinate",
    "get_longitudinal_profile",
]


@pytest.mark.asyncio
async def test_tool_count_and_names():
    tools = await mcp.list_tools()
    tool_names = [t.name for t in tools]

    expected_total = (
        len(EXPECTED_TOOLS)
        + len(EXPECTED_ALIASES)
        + len(EXPECTED_PHASE3_TOOLS)
        + len(EXPECTED_PHASE4_TOOLS)
        + len(EXPECTED_PHASE5_TOOLS)
    )
    assert len(tool_names) == expected_total, (
        f"Expected {expected_total} tools, found {len(tool_names)}: {tool_names}"
    )

    for expected in EXPECTED_TOOLS:
        assert expected in tool_names, f"Missing expected tool: {expected}"

    for expected in EXPECTED_PHASE3_TOOLS:
        assert expected in tool_names, f"Missing Phase 3 tool: {expected}"

    for expected in EXPECTED_PHASE4_TOOLS:
        assert expected in tool_names, f"Missing Phase 4 tool: {expected}"

    for expected in EXPECTED_PHASE5_TOOLS:
        assert expected in tool_names, f"Missing Phase 5 tool: {expected}"

    for alias in EXPECTED_ALIASES:
        assert alias in tool_names, f"Missing expected alias tool: {alias}"


def test_gateway_client_default_configuration(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert client.base_url == ""
    assert client.token == ""
    get_headers = client._headers(include_content_type=False)
    assert "X-Gateway-Token" not in get_headers
    assert "Content-Type" not in get_headers
    post_headers = client._headers(include_content_type=True)
    assert post_headers["Content-Type"] == "application/json"


@pytest.mark.asyncio
async def test_gateway_client_instance_discovery_and_port_match(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    (tmp_path / "99999.json").write_text(
        json.dumps({"pid": 99999, "port": 5111, "token": "dead-tok", "started_utc": "2026-11-21T12:00:00Z"}),
        encoding="utf-8",
    )
    (tmp_path / "200.json").write_text(
        json.dumps({"pid": 200, "port": 5120, "token": "tok-200", "started_utc": "2026-11-21T10:00:00.500Z"}),
        encoding="utf-8",
    )
    (tmp_path / "300.json").write_text(
        json.dumps({"pid": 300, "port": 5130, "token": "tok-300", "started_utc": "2026-11-21T10:00:00Z"}),
        encoding="utf-8",
    )
    monkeypatch.setattr("autocad_mcp.client.is_pid_alive", lambda pid: pid in (200, 300))

    # ISO parsing must rank .500Z AFTER plain :00Z rather than failing to lexicographic '.' < 'Z'
    found = discover_live_instance(tmp_path)
    assert found is not None
    assert found["pid"] == 200

    client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert client.base_url == ""
    assert client.token == ""
    assert client._cached_conn is None

    resolved_url, resolved_token = await client._resolve_connection_async()
    assert resolved_url == "http://127.0.0.1:5120/"
    assert resolved_token == "tok-200"
    assert client.base_url == "http://127.0.0.1:5120/"
    assert client.token == "tok-200"

    # Targeting port 5130 without a token must pull tok-300, not tok-200
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "5130")
    port_client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert port_client.base_url == "http://127.0.0.1:5130/"
    assert port_client.token == ""
    await port_client._resolve_connection_async()
    assert port_client.base_url == "http://127.0.0.1:5130/"
    assert port_client.token == "tok-300"


def test_gateway_client_lazy_init_avoids_import_time_discovery(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    calls = 0

    def fail_discover(*args, **kwargs):
        nonlocal calls
        calls += 1
        raise AssertionError("discover_live_instance must not run during __init__ or module import")

    monkeypatch.setattr("autocad_mcp.client.discover_live_instance", fail_discover)

    client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert calls == 0
    assert client._cached_conn is None
    assert client.base_url == ""
    assert client.token == ""
    assert client.DISCOVERY_CACHE_TTL_SEC == 30.0


@pytest.mark.asyncio
async def test_gateway_client_async_discovery_coalesces_concurrent_requests(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    main_thread_id = threading.get_ident()
    worker_threads: list[int] = []

    def slow_discover(*args, **kwargs):
        worker_threads.append(threading.get_ident())
        time.sleep(0.05)
        return {"pid": 200, "port": 5120, "token": "tok-coalesced"}

    monkeypatch.setattr("autocad_mcp.client.discover_live_instance", slow_discover)

    client = AutoCADGatewayClient(instance_dir=tmp_path)
    results = await asyncio.gather(*(client._resolve_connection_async() for _ in range(6)))

    assert results == [("http://127.0.0.1:5120/", "tok-coalesced")] * 6
    assert len(worker_threads) == 1
    assert worker_threads[0] != main_thread_id


@pytest.mark.asyncio
async def test_dead_pid_descriptor_cache_skips_prunes_and_invalidates(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    dead_path = tmp_path / "99999.json"
    pruned_path = tmp_path / "88888.json"
    live_path = tmp_path / "200.json"

    dead_path.write_text(
        json.dumps({"pid": 99999, "port": 5111, "token": "dead-tok", "started_utc": "2026-11-21T12:00:00Z"}),
        encoding="utf-8",
    )
    pruned_path.write_text(
        json.dumps({"pid": 88888, "port": 5112, "token": "stale-tok", "started_utc": "2026-11-21T11:00:00Z"}),
        encoding="utf-8",
    )
    live_path.write_text(
        json.dumps({"pid": 200, "port": 5120, "token": "tok-200", "started_utc": "2026-11-21T10:00:00Z"}),
        encoding="utf-8",
    )

    alive_pids = {200}
    probed: list[int] = []

    def probe(pid: int) -> bool:
        probed.append(pid)
        return pid in alive_pids

    monkeypatch.setattr("autocad_mcp.client.is_pid_alive", probe)

    client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert await client._resolve_connection_async() == ("http://127.0.0.1:5120/", "tok-200")
    assert probed.count(99999) == 1
    assert probed.count(88888) == 1
    assert dead_path in client._dead_pid_cache
    assert pruned_path in client._dead_pid_cache

    # Re-resolving after cache invalidation must skip unchanged dead descriptors
    probed.clear()
    client.invalidate_discovery_cache()
    assert await client._resolve_connection_async() == ("http://127.0.0.1:5120/", "tok-200")
    assert 99999 not in probed
    assert 88888 not in probed
    assert probed == [200]

    # Removing a dead descriptor prunes its cache entry
    pruned_path.unlink()
    probed.clear()
    client.invalidate_discovery_cache()
    await client._resolve_connection_async()
    assert pruned_path not in client._dead_pid_cache
    assert 99999 not in probed

    # Rewriting a dead descriptor (PID reuse) invalidates its cache entry and re-probes
    alive_pids.add(99999)
    prev_stat = os.lstat(dead_path)
    dead_path.write_text(
        json.dumps({"pid": 99999, "port": 5199, "token": "reused-live-tok", "started_utc": "2026-11-22T12:00:00Z"}),
        encoding="utf-8",
    )
    os.utime(dead_path, ns=(prev_stat.st_atime_ns, prev_stat.st_mtime_ns + 1_000_000_000))

    probed.clear()
    client.invalidate_discovery_cache()
    assert await client._resolve_connection_async() == ("http://127.0.0.1:5199/", "reused-live-tok")
    assert 99999 in probed
    assert dead_path not in client._dead_pid_cache


def test_gateway_client_environment_overrides_and_validation(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)
    monkeypatch.setenv("AUTOCAD_GATEWAY_URL", "http://localhost:5060")
    monkeypatch.setenv("AUTOCAD_GATEWAY_TOKEN", "my-custom-token")
    client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert client.base_url == "http://127.0.0.1:5060/"
    assert client.token == "my-custom-token"
    assert client._headers()["X-Gateway-Token"] == "my-custom-token"

    # Matching port and URL are accepted without conflict
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "5060")
    matching_client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert matching_client.base_url == "http://127.0.0.1:5060/"

    # Conflicting port and URL fail closed
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "5061")
    with pytest.raises(ValueError, match="Conflicting Gateway configuration"):
        AutoCADGatewayClient(instance_dir=tmp_path)

    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "5070")
    client_port = AutoCADGatewayClient(instance_dir=tmp_path)
    assert client_port.base_url == "http://127.0.0.1:5070/"

    # Invalid port and non-HTTP URL fail closed
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "not-a-port")
    with pytest.raises(ValueError, match="AUTOCAD_GATEWAY_PORT"):
        AutoCADGatewayClient(instance_dir=tmp_path)

    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)
    monkeypatch.setenv("AUTOCAD_GATEWAY_URL", "file:///C:/secret")
    with pytest.raises(ValueError, match="AUTOCAD_GATEWAY_URL"):
        AutoCADGatewayClient(instance_dir=tmp_path)

    # Explicit constructor port/base_url validation and conflict checks
    assert AutoCADGatewayClient(port=5080, instance_dir=tmp_path).base_url == "http://127.0.0.1:5080/"
    assert AutoCADGatewayClient(port="5090", instance_dir=tmp_path).base_url == "http://127.0.0.1:5090/"
    assert AutoCADGatewayClient(port=5080, base_url="http://127.0.0.1:5080", instance_dir=tmp_path).base_url == "http://127.0.0.1:5080/"
    with pytest.raises(ValueError, match="Conflicting gateway configuration"):
        AutoCADGatewayClient(port=5080, base_url="http://127.0.0.1:5081", instance_dir=tmp_path)
    with pytest.raises(ValueError, match="Invalid gateway port"):
        AutoCADGatewayClient(port="not-a-port", instance_dir=tmp_path)

    assert is_pid_alive(True) is False
    assert is_pid_alive(-1) is False


@pytest.mark.asyncio
async def test_client_http_headers_and_ping_encoding(monkeypatch, tmp_path):
    import autocad_mcp.server as srv
    from autocad_mcp.server import get_surface_elevation, ping_gateway

    called_endpoints = []

    async def mock_get_context(endpoint: str):
        called_endpoints.append(endpoint)
        return '{"status": "success"}'

    monkeypatch.setattr(srv.gateway, "get_context", mock_get_context)

    await ping_gateway()
    await get_surface_elevation(10.0, 20.0, surface_name="EG Topo & 2")
    bad_coord = json.loads(await get_surface_elevation(float("nan"), 20.0))

    assert called_endpoints[0] == "_ping"
    assert called_endpoints[1] == "civil/surface/elevation?x=10.0&y=20.0&surface=EG%20Topo%20%26%202"
    assert bad_coord["status"] == "error"

    # Verify HTTP headers sent over httpx transport (GET omits Content-Type)
    seen = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append((request.method, dict(request.headers), str(request.url)))
        return httpx.Response(200, json={"status": "success", "alive": True})

    real_client = AutoCADGatewayClient(port=5055, token="t-123", instance_dir=tmp_path)
    transport = httpx.MockTransport(handler)
    orig_async_client = httpx.AsyncClient

    def patched_async_client(*args, **kwargs):
        assert kwargs.get("trust_env") is False
        kwargs["transport"] = transport
        return orig_async_client(*args, **kwargs)

    monkeypatch.setattr("autocad_mcp.client.httpx.AsyncClient", patched_async_client)
    await real_client.ping()
    assert seen[0][0] == "GET"
    assert "content-type" not in {k.lower() for k in seen[0][1]}
    assert seen[0][1]["x-gateway-token"] == "t-123"


@pytest.mark.asyncio
async def test_purge_and_clean_alias_parity(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.server import clean_and_purge_drawing, purge_and_audit_drawing

    executed_commands = []

    async def mock_execute(cmd: str):
        executed_commands.append(cmd)
        return '{"status": "success"}'

    monkeypatch.setattr(srv.gateway, "execute_command", mock_execute)

    await purge_and_audit_drawing(target="all", audit=True)
    assert len(executed_commands) == 1
    assert "(vla-PurgeAll" in executed_commands[0]
    assert "_.AUDIT\n_Y\n" in executed_commands[0]

    executed_commands.clear()
    await clean_and_purge_drawing(target="all", audit=True)
    assert len(executed_commands) == 1
    assert "(vla-PurgeAll" in executed_commands[0]
    assert "_.AUDIT\n_Y\n" in executed_commands[0]


@pytest.mark.asyncio
async def test_evaluate_lisp_uses_sync_bridge_and_clamps_timeout(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.server import calculate_polygon_area, evaluate_lisp, execute_lisp

    posts = []

    async def mock_post(endpoint: str, data: dict, timeout: float | None = None):
        posts.append((endpoint, data, timeout))
        return '{"status": "success", "value": 42}'

    monkeypatch.setattr(srv.gateway, "post_json", mock_post)

    res = json.loads(await evaluate_lisp("(+ 40 2)", timeout_ms=5))
    assert res["value"] == 42
    assert posts[0] == ("lisp/eval", {"code": "(+ 40 2)", "timeout_ms": 250}, 0.25)

    await execute_lisp("(+ 1 1)", timeout_ms=999999)
    assert posts[1] == ("lisp/eval", {"code": "(+ 1 1)", "timeout_ms": 300000}, 300.0)

    empty_res = json.loads(await evaluate_lisp("   "))
    assert empty_res["status"] == "error"

    poly = json.loads(calculate_polygon_area("0,0; 10,0; 10,5; 0,5"))
    assert poly["status"] == "success"
    assert poly["area_m2"] == pytest.approx(50.0)


@pytest.mark.asyncio
async def test_phase3_native_payloads_and_security_guards(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.server import (
        activate_document,
        close_document,
        draw_batch_geometry,
        draw_line,
        get_system_variable,
        new_drawing,
        open_drawing,
        query_entities,
        set_system_variable,
    )

    posts = []

    async def mock_post(endpoint: str, data: dict, timeout: float | None = None):
        posts.append((endpoint, data))
        return json.dumps({"status": "success", "ok": True})

    monkeypatch.setattr(srv.gateway, "post_json", mock_post)

    await draw_line(0, 0, 10, 5, layer="WALLS")
    assert posts[0][0] == "entities/create"
    assert posts[0][1]["type"] == "line"
    assert posts[0][1]["layer"] == "WALLS"

    await draw_batch_geometry([{"tipo": "linea", "x1": 0, "y1": 0, "x2": 5, "y2": 0}], default_layer="AXIS")
    assert posts[1][0] == "batch"
    assert posts[1][1]["rollback_on_error"] is True
    assert posts[1][1]["operations"][0]["type"] == "line"

    await query_entities(types="LINE,CIRCLE", min_x=0, min_y=0, max_x=20, max_y=20, limit=50)
    assert posts[2][0] == "entities/query"
    assert posts[2][1]["types"] == ["LINE", "CIRCLE"]
    assert posts[2][1]["bbox"] == [0.0, 0.0, 20.0, 20.0]

    blocked_get = json.loads(await get_system_variable("TRUSTEDPATHS"))
    assert blocked_get["status"] == "error"
    assert blocked_get["error"]["code"] == "forbidden"

    blocked_get_prefixed = json.loads(await get_system_variable("_trustedpaths"))
    assert blocked_get_prefixed["status"] == "error"
    assert blocked_get_prefixed["error"]["code"] == "forbidden"

    blocked_set = json.loads(await set_system_variable("secureload", 0))
    assert blocked_set["status"] == "error"
    assert blocked_set["error"]["code"] == "forbidden"

    blocked_set_prefixed = json.loads(await set_system_variable(".SECURELOAD", 0))
    assert blocked_set_prefixed["status"] == "error"
    assert blocked_set_prefixed["error"]["code"] == "forbidden"

    bad_template = json.loads(await new_drawing(r"C:\templates\wrong.dwg"))
    assert bad_template["status"] == "error"
    assert bad_template["error"]["code"] == "invalid_path"

    bad_path = json.loads(await open_drawing(r"C:\drawings\..\secret.dwg"))
    assert bad_path["status"] == "error"
    assert bad_path["error"]["code"] == "invalid_path"

    bad_close_save_as = json.loads(await close_document(save_as="/tmp/out.dwg"))
    assert bad_close_save_as["status"] == "error"
    assert bad_close_save_as["error"]["code"] == "invalid_path"

    empty_doc = json.loads(await activate_document("   "))
    assert empty_doc["status"] == "error"
    assert empty_doc["error"]["code"] == "bad_argument"

    empty_get_name = json.loads(await get_system_variable(" "))
    assert empty_get_name["status"] == "error"
    assert empty_get_name["error"]["code"] == "bad_argument"

    empty_set_name = json.loads(await set_system_variable("", 1))
    assert empty_set_name["status"] == "error"
    assert empty_set_name["error"]["code"] == "bad_argument"

    from autocad_mcp.policy import is_valid_entity_handle, parse_string_list
    from autocad_mcp.server import export_pdf, load_lisp_file, set_system_variable, transform_entities

    assert parse_string_list("[]") is None
    assert not is_valid_entity_handle("+1")
    assert not is_valid_entity_handle("0x1A")

    await draw_batch_geometry([{"type": "polyline", "points": [[0, 0, 0.5], [10, 0, 0.0]], "closed": True}])
    assert posts[-1][1]["operations"][0]["points"] == [[0.0, 0.0, 0.5], [10.0, 0.0, 0.0]]

    await set_system_variable("CLAYER", "1")
    assert posts[-1] == ("sysvar", {"name": "CLAYER", "value": "1", "document": None})

    nan_sysvar = json.loads(await set_system_variable("DIMSCALE", float("nan")))
    assert nan_sysvar["status"] == "error"
    assert nan_sysvar["error"]["code"] == "bad_argument"

    bad_mirror = json.loads(await transform_entities("1A", "mirror", p2_x=10.0, p2_y=0.0))
    assert bad_mirror["status"] == "error"

    bad_lisp_path = json.loads(await load_lisp_file(r"\\evil\share\payload.lsp"))
    assert bad_lisp_path["status"] == "error"

    await load_lisp_file(r"C:\scripts\test.lsp")
    assert posts[-1][0] == "lisp/load"
    assert posts[-1][1] == {"file_path": r"C:\scripts\test.lsp", "timeout_ms": 60000}

    bad_pdf = json.loads(await export_pdf("Layout1\n_QUIT", r"C:\out\plan.pdf"))
    assert bad_pdf["status"] == "error"


@pytest.mark.asyncio
async def test_phase4_catalog_and_guide_tools(monkeypatch):
    import autocad_mcp.server as srv

    called = []

    async def mock_get(endpoint: str):
        called.append(endpoint)
        return json.dumps({"status": "success", "endpoint": endpoint})

    monkeypatch.setattr(srv.gateway, "get_context", mock_get)

    res_tools = await mcp.call_tool("get_gateway_tools", {})
    res_guide = await mcp.call_tool("get_gateway_guide", {})
    assert called == ["_tools", "_guide"]
    assert res_tools.isError is False
    assert res_guide.isError is False
    assert res_tools.structuredContent == {"status": "success", "endpoint": "_tools"}
    assert res_guide.structuredContent == {"status": "success", "endpoint": "_guide"}


@pytest.mark.asyncio
async def test_phase5_drafting_blocks_plotting_and_civil3d_tools(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.server import (
        capture_screenshot,
        create_dimension,
        create_table,
        create_viewport,
        define_block,
        explode_entities,
        export_pdf,
        get_civil3d_surface_stats,
        sample_civil3d_cross_section,
        set_block_attributes,
    )

    posts = []
    gets = []

    async def mock_post(endpoint: str, data: dict, timeout: float | None = None):
        posts.append((endpoint, data, timeout))
        return json.dumps({"status": "success", "ok": True})

    async def mock_get(endpoint: str):
        gets.append(endpoint)
        return json.dumps({"status": "success", "ok": True})

    monkeypatch.setattr(srv.gateway, "post_json", mock_post)
    monkeypatch.setattr(srv.gateway, "get_context", mock_get)

    await create_dimension("aligned", x1=0, y1=0, x2=10, y2=0, dim_line_x=5, dim_line_y=2, layer="ANNO")
    assert posts[-1][0] == "drafting/dimension"
    assert posts[-1][1]["type"] == "aligned"
    assert posts[-1][1]["dim_line_point"] == [5.0, 2.0, 0.0]

    await create_table(0, 0, rows=2, cols=2, cells_json=[["A", "1"], ["B", "2"]], headers_json=["Key", "Val"])
    assert posts[-1][0] == "drafting/table"
    assert posts[-1][1]["rows"] == 2
    assert posts[-1][1]["headers"] == ["Key", "Val"]

    bad_table = json.loads(await create_table(0, 0, rows=250, cols=2, cells_json=[["x"]]))
    assert bad_table["status"] == "error"

    await define_block(
        "VALVE",
        operations_json=[{"type": "circle", "center": [0, 0], "radius": 0.5}],
        attributes_json=[{"tag": "ID", "prompt": "Valve ID", "default": "V-01"}],
    )
    assert posts[-1][0] == "blocks/define"
    assert posts[-1][1]["name"] == "VALVE"
    assert len(posts[-1][1]["operations"]) == 1

    await set_block_attributes("1A", {"ID": "V-99"})
    assert posts[-1][0] == "blocks/attributes"
    assert posts[-1][1]["handle"] == "1A"

    bad_explode = json.loads(await explode_entities("ZZZZ"))
    assert bad_explode["status"] == "error"

    await explode_entities("1A,2B", erase_source=False)
    assert posts[-1][0] == "entities/explode"
    assert posts[-1][1]["handles"] == ["1A", "2B"]
    assert posts[-1][1]["erase_source"] is False

    await create_viewport(10, 10, 200, 150, 500, 1000, 2000, layout_name="SHEET-01")
    assert posts[-1][0] == "plotting/viewport"
    assert posts[-1][1]["scale"] == 500
    assert posts[-1][1]["layout_name"] == "SHEET-01"

    await export_pdf("SHEET-01", r"C:\out\sheet01.pdf")
    assert posts[-1][0] == "plotting/pdf"
    assert posts[-1][1]["pdf_path"] == r"C:\out\sheet01.pdf"
    assert posts[-1][2] == 60.0

    bad_pdf_trav = json.loads(await export_pdf("SHEET-01", r"C:\out\..\secret.pdf"))
    assert bad_pdf_trav["status"] == "error"

    await capture_screenshot(inline=True)
    assert gets[-1] == "context/screenshot?inline=true"

    await get_civil3d_surface_stats("EG Terrain")
    assert gets[-1] == "civil/surface/stats?surface=EG%20Terrain"

    await sample_civil3d_cross_section(100.0, left_width=15.0, right_width=15.0, step=3.0, alignment_name="Axis 1", surface_name="EG")
    assert gets[-1] == "civil/cross-section?station=100.0&left_width=15.0&right_width=15.0&step=3.0&alignment=Axis%201&surface=EG"

    bad_xs = json.loads(await sample_civil3d_cross_section(100.0, left_width=0.0, right_width=0.0))
    assert bad_xs["status"] == "error"

    # Thermos parity & boundary regressions
    from autocad_mcp.server import (
        configure_layout_page,
        create_hatch,
        create_layout,
        draw_batch_geometry,
        insert_title_block,
        sample_longitudinal_profile,
    )

    bad_handles_syntax = json.loads(await explode_entities("[bad"))
    assert bad_handles_syntax["status"] == "error"

    empty_hatch_handles = json.loads(await create_hatch(handles=[]))
    assert empty_hatch_handles["status"] == "error"

    both_hatch_inputs = json.loads(await create_hatch(handles=["1A"], points="0,0;5,0;5,5"))
    assert both_hatch_inputs["status"] == "error"

    partial_dim = json.loads(await create_dimension("aligned", x1=0, y1=0, x2=10, y2=0, dim_line_x=5.0))
    assert partial_dim["status"] == "error"

    await create_table(0, 0, rows=1, cols=2, cells_json=[[123, True]])
    assert posts[-1][1]["cells"] == [[123, True]]

    bad_plot_style = json.loads(await export_pdf("SHEET-01", r"C:\out\s.pdf", plot_style="~"))
    assert bad_plot_style["status"] == "error"

    bad_model_pdf = json.loads(await export_pdf("Model", r"C:\out\s.pdf"))
    assert bad_model_pdf["status"] == "error"

    bad_paper = json.loads(await configure_layout_page("SHEET-01", paper_size="LETTER"))
    assert bad_paper["status"] == "error"

    bad_layout_nl = json.loads(await create_layout("SHEET\n_.QUIT"))
    assert bad_layout_nl["status"] == "error"

    bad_title_nl = json.loads(await insert_title_block(0, 0, project_title="PROJ\n_LINE"))
    assert bad_title_nl["status"] == "error"

    await draw_batch_geometry([{"type": "polyline", "points": [{"x": 0, "y": 0}, {"x": 5, "y": 5}], "closed": "false"}])
    assert posts[-1][1]["operations"][0]["closed"] is False

    zero_line_batch = json.loads(await draw_batch_geometry([{"type": "line", "x1": 1, "y1": 1, "x2": 1, "y2": 1}]))
    assert zero_line_batch["status"] == "error"

    await sample_longitudinal_profile(interval=10.0, alignment_name="Main", surface_name="EG")
    assert gets[-1] == "civil/profile?interval=10.0&alignment=Main&surface=EG"


@pytest.mark.asyncio
async def test_phase6_security_regressions(tmp_path, monkeypatch):
    from autocad_mcp.client import MAX_DESCRIPTOR_BYTES
    from autocad_mcp.policy import is_blocked_sysvar, is_safe_plot_style_name, validate_local_file_path
    from autocad_mcp.server import execute_command

    ok_slash, norm_slash, _ = validate_local_file_path("C:/dir/./plan.dwg", (".dwg",))
    assert ok_slash is True and norm_slash == r"C:\dir\plan.dwg"
    ok_spaces, norm_spaces, _ = validate_local_file_path(r"C:\My Work\plan v2.dwg", (".dwg",))
    assert ok_spaces is True and norm_spaces == r"C:\My Work\plan v2.dwg"
    assert validate_local_file_path(r"C:\dir\plan.v1.dwg", (".dwg",))[0] is True

    assert validate_local_file_path(r"C:\out\CON.pdf", (".pdf",))[0] is False
    assert validate_local_file_path(r"C:\work\CON .dwg", (".dwg",))[0] is False
    assert validate_local_file_path(r"C:\work\NUL .lsp", (".lsp",))[0] is False
    assert validate_local_file_path(r"C:\work\folder \plan.dwg", (".dwg",))[0] is False
    assert validate_local_file_path("C:\\work\\plan\x7f.dwg", (".dwg",))[0] is False
    assert validate_local_file_path("C:\\work\\plan\x85.dwg", (".dwg",))[0] is False
    assert validate_local_file_path("C:\\work\\plan.dwg\x85", (".dwg",))[0] is False
    assert validate_local_file_path(r"C:\dir\.dwg", (".dwg",))[0] is False
    assert validate_local_file_path("C:plan.dwg", (".dwg",))[0] is False
    assert validate_local_file_path(r"C:\out\plan.dwg.", (".dwg",))[0] is False

    assert is_safe_plot_style_name("monochrome.ctb") is True
    assert is_safe_plot_style_name("site.v1.ctb") is True
    assert is_safe_plot_style_name("Screen 100.ctb", allow_spaces=True) is True
    assert is_safe_plot_style_name("Screen 100.ctb", allow_spaces=False) is False
    assert is_safe_plot_style_name("CON .ctb", allow_spaces=True) is False
    assert is_safe_plot_style_name(".ctb") is False
    assert is_safe_plot_style_name("mono\x7f.ctb") is False
    assert is_safe_plot_style_name("mono\x85.ctb") is False
    assert is_blocked_sysvar("_.secureload") is True
    assert is_blocked_sysvar("LOGFILENAME") is True

    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)
    with pytest.raises(ValueError, match="base_url"):
        AutoCADGatewayClient(base_url="http://evil.example:5055", instance_dir=tmp_path)
    with pytest.raises(ValueError, match="base_url"):
        AutoCADGatewayClient(base_url="http://127.0.0.1:99999", instance_dir=tmp_path)
    with pytest.raises(ValueError, match="base_url"):
        AutoCADGatewayClient(base_url="http://127.0.0.1:0", instance_dir=tmp_path)

    bad_nul = json.loads(await execute_command("LINE\x00"))
    assert bad_nul["status"] == "error"

    oversized_pad = "x" * (MAX_DESCRIPTOR_BYTES + 256)
    (tmp_path / "4242.json").write_text(
        json.dumps({"pid": 4242, "port": 5055, "token": "tok", "pad": oversized_pad}),
        encoding="utf-8",
    )
    monkeypatch.setattr("autocad_mcp.client.is_pid_alive", lambda _: True)
    assert discover_live_instance(tmp_path) is None


@pytest.mark.asyncio
async def test_phase6_parity_and_payload_regressions(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.cad_math import build_batch_geometry_lisp
    from autocad_mcp.server import configure_layout_page, create_dimension, export_pdf, modify_entity

    posts = []
    cmds = []

    async def mock_post(endpoint: str, data: dict, timeout: float | None = None):
        posts.append((endpoint, data))
        return '{"status": "success"}'

    async def mock_exec(cmd: str):
        cmds.append(cmd)
        return "Success"

    monkeypatch.setattr(srv.gateway, "post_json", mock_post)
    monkeypatch.setattr(srv.gateway, "execute_command", mock_exec)

    await modify_entity("1A", layer="WALLS")
    assert posts[-1][0] == "entities/modify"
    assert posts[-1][1] == {"handle": "1A", "layer": "WALLS"}

    bad_mod = json.loads(await modify_entity("1A", layer="BAD/LAYER"))
    assert bad_mod["status"] == "error"
    assert len(posts) == 1

    bad_ang = json.loads(await create_dimension("angular", x1=1, y1=0, x2=0, y2=1))
    assert bad_ang["status"] == "error"

    await export_pdf("Layout1", r"C:\Temp\out.pdf", expected_revision=3, document="Drawing1.dwg")
    assert posts[-1][0] == "plotting/pdf"
    assert posts[-1][1]["expected_revision"] == 3
    assert posts[-1][1]["document"] == "Drawing1.dwg"

    await configure_layout_page("Layout1", paper_size="A3", orientation="landscape")
    assert posts[-1][0] == "plotting/page-setup"
    assert posts[-1][1]["paper_size"] == "A3"
    assert posts[-1][1]["orientation"] == "landscape"

    lisp_code, summary = build_batch_geometry_lisp(
        [{"type": "polyline", "points": [[0, 0, 0.5], [10, 0]], "closed": False}]
    )
    assert summary["total"] == 1
    assert "(cons 42 0.5)" in lisp_code


@pytest.mark.asyncio
async def test_v250_security_hardening_regressions():
    from autocad_mcp.compound import dispatch_compound_action
    from autocad_mcp.policy import parse_json_value, parse_string_list_strict
    from autocad_mcp.server import (
        configure_layout_page,
        create_layout,
        create_table,
        execute_batch_commands,
        export_pdf,
    )
    from autocad_mcp.tool_mode import catalog

    nan_list, nan_err = parse_json_value("[NaN, Infinity]", list, "pts")
    assert nan_list is None and nan_err is not None

    mixed_list, mixed_err = parse_string_list_strict("[true, null, 123]")
    assert mixed_list is None and mixed_err is not None

    deep_json = '{"a":' * 1500 + "1" + "}" * 1500
    deep_res = json.loads(await dispatch_compound_action(catalog, "drawing", "draw_line", deep_json))
    assert deep_res["status"] == "error"

    unc_plot = json.loads(await export_pdf("Layout1", r"C:\Temp\out.pdf", plot_style=r"\\evil\share\x.ctb"))
    assert unc_plot["status"] == "error"

    pause_plot = json.loads(await export_pdf("Layout1", r"C:\Temp\out.pdf", plot_style="\\"))
    assert pause_plot["status"] == "error"

    model_layout = json.loads(await create_layout("Model"))
    assert model_layout["status"] == "error"
    assert model_layout["ok"] is False
    assert model_layout["error"]["code"] == "bad_argument"

    prompt_layout = json.loads(await configure_layout_page("?", plot_style="monochrome.ctb"))
    assert prompt_layout["status"] == "error"

    non_str_cmds = json.loads(await execute_batch_commands("[123]"))
    assert non_str_cmds["status"] == "error"

    oversized_cells = json.loads(await create_table(0, 0, rows=1, cols=1, cells_json=[["a", "b"]]))
    assert oversized_cells["status"] == "error"


@pytest.mark.asyncio
async def test_v260_native_tools_and_unified_outputs(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.server import (
        configure_layout_page,
        create_layout,
        create_viewport,
        export_pdf,
        insert_raster_image,
        insert_title_block,
        regen_all,
        save_drawing,
        set_layer_state,
    )

    posts = []

    async def mock_post(endpoint: str, data: dict, timeout: float | None = None):
        posts.append((endpoint, data, timeout))
        return json.dumps({"status": "success", "ok": True, "endpoint": endpoint})

    monkeypatch.setattr(srv.gateway, "post_json", mock_post)

    await create_layout("SHEET 01", clear_default_viewport=True, activate=False)
    assert posts[-1][0] == "plotting/layout"
    assert posts[-1][1]["layout_name"] == "SHEET 01"
    assert posts[-1][1]["clear_default_viewport"] is True
    assert posts[-1][1]["activate"] is False

    await configure_layout_page("SHEET 01", paper_size="A3", orientation="portrait")
    assert posts[-1][0] == "plotting/page-setup"
    assert posts[-1][1]["orientation"] == "portrait"

    await create_viewport(
        10, 10, 200, 150, 500, 100, 200,
        center_model_z=3200.0,
        view_direction="sw_iso",
        shade_plot="hidden",
        visual_style="Realistic",
        lock_viewport=True,
    )
    assert posts[-1][0] == "plotting/viewport"
    assert posts[-1][1]["center_model_z"] == 3200.0
    assert posts[-1][1]["view_direction"] == "sw_iso"
    assert posts[-1][1]["shade_plot"] == "hidden"

    await insert_raster_image(r"C:\assets\logo.png", 10, 20, width=25, image_frame=0, space="paper", layout_name="SHEET 01")
    assert posts[-1][0] == "drafting/raster-image"
    assert posts[-1][1]["width"] == 25
    assert posts[-1][1]["image_frame"] == 0

    await insert_title_block(400, 10, layout_name="SHEET 01", template="detailed", logo_path=r"C:\assets\logo.png")
    assert posts[-1][0] == "plotting/title-block"
    assert posts[-1][1]["template"] == "detailed"
    assert posts[-1][1]["logo_path"] == r"C:\assets\logo.png"

    await export_pdf("SHEET 01", r"C:\out\a3.pdf", paper_size="A3", orientation="landscape")
    assert posts[-1][0] == "plotting/pdf"
    assert posts[-1][1]["paper_size"] == "A3"
    assert posts[-1][1]["orientation"] == "landscape"

    await save_drawing(r"C:\out\saved.dwg", overwrite=True, dwg_version="2018")
    assert posts[-1][0] == "documents/save"
    assert posts[-1][1]["file_path"] == r"C:\out\saved.dwg"
    assert posts[-1][1]["overwrite"] is True

    await set_layer_state("AXIS", color_aci=1, linetype="DASHED", lineweight="0.35", is_plottable=False)
    assert posts[-1][0] == "layers/state"
    assert posts[-1][1]["color_index"] == 1
    assert posts[-1][1]["lineweight"] == "0.35"
    assert posts[-1][1]["is_plottable"] is False

    await regen_all(document="Plan.dwg")
    assert posts[-1][0] == "session/regen"
    assert posts[-1][1]["document"] == "Plan.dwg"

    client = AutoCADGatewayClient(port=5055, token="t")
    exec_res = json.loads(
        client._error_envelope("gateway_unreachable", "fail", hint="retry")
    )
    assert exec_res["ok"] is False
    assert exec_res["error"]["code"] == "gateway_unreachable"
    assert exec_res["error"]["hint"] == "retry"

    bad_dir = json.loads(await create_viewport(10, 10, 200, 150, 500, 100, 200, view_direction="diagonal"))
    assert bad_dir["status"] == "error"
    assert bad_dir["ok"] is False

    bad_lt = json.loads(await set_layer_state("AXIS", linetype="ByLayer"))
    assert bad_lt["status"] == "error"
    assert bad_lt["ok"] is False

    # Empty lineweight is treated as omitted rather than failing Gateway validation.
    await set_layer_state("AXIS", action="on", lineweight="")
    assert "lineweight" not in posts[-1][1]

    # Omitting space when layout_name is supplied infers paper space automatically.
    await insert_raster_image(r"C:\assets\logo.png", 10, 20, layout_name="SHEET 01")
    assert posts[-1][1]["space"] == "paper"


@pytest.mark.asyncio
async def test_plot_device_validation(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.policy import is_safe_plot_device_name
    from autocad_mcp.server import configure_layout_page, configure_layout_sheet

    for valid in (
        "DWG To PDF.pc3",
        "  DWG To PDF.pc3  ",
        "AutoCAD PDF (General Documentation).pc3",
        "Microsoft Print to PDF",
        "HP LaserJet Pro MFP M428fdw",
        "Brother HL-L2350DW series",
    ):
        assert is_safe_plot_device_name(valid) is True, f"Expected valid plot_device: {valid!r}"

    for invalid in (
        None,
        "",
        "   ",
        "A" * 256,
        ".",
        "..",
        r"..\evil.pc3",
        "../evil.pc3",
        r"dir\printer.pc3",
        "dir/printer.pc3",
        r"\\attacker\share\evil.pc3",
        "//attacker/share/evil.pc3",
        r"\/attacker\share\evil.pc3",
        r"/\attacker\share\evil.pc3",
        r"C:\evil\printer.pc3",
        "C:printer.pc3",
        "DWG To PDF.pc3:stream",
        "DWG*.pc3",
        "DWG?.pc3",
        "~",
        "printer;cmd",
        "CON",
        "con.pc3",
        "CON .pc3",
        "PRN",
        "AUX",
        "NUL",
        "nul.pc3",
        "COM1",
        "COM9.pc3",
        "LPT1",
        "lpt4.pc3",
        "DWG\nTo PDF.pc3",
        "DWG\rTo PDF.pc3",
        "DWG\tTo PDF.pc3",
        "DWG\x00To PDF.pc3",
        "DWG\x7fTo PDF.pc3",
        "DWG\x85To PDF.pc3",
    ):
        assert is_safe_plot_device_name(invalid) is False, f"Expected invalid plot_device: {invalid!r}"

    posts = []

    async def mock_post(endpoint: str, data: dict, timeout: float | None = None):
        posts.append((endpoint, data))
        return json.dumps({"status": "success", "ok": True})

    monkeypatch.setattr(srv.gateway, "post_json", mock_post)

    await configure_layout_page("SHEET-01", plot_device="AutoCAD PDF (General Documentation).pc3")
    assert posts[-1][0] == "plotting/page-setup"
    assert posts[-1][1]["plot_device"] == "AutoCAD PDF (General Documentation).pc3"

    await configure_layout_sheet("SHEET-01", plot_device="Microsoft Print to PDF")
    assert posts[-1][0] == "plotting/page-setup"
    assert posts[-1][1]["plot_device"] == "Microsoft Print to PDF"

    post_count = len(posts)
    for bad_device in (
        r"\\attacker\share\evil.pc3",
        r"C:\evil\printer.pc3",
        r"..\evil.pc3",
        "NUL.pc3",
        "DWG*.pc3",
        "DWG\nTo PDF.pc3",
    ):
        res_page = json.loads(await configure_layout_page("SHEET-01", plot_device=bad_device))
        assert res_page["status"] == "error", f"configure_layout_page should reject {bad_device!r}"
        assert res_page["ok"] is False
        res_sheet = json.loads(await configure_layout_sheet("SHEET-01", plot_device=bad_device))
        assert res_sheet["status"] == "error", f"configure_layout_sheet should reject {bad_device!r}"
        assert res_sheet["ok"] is False

    assert len(posts) == post_count


@pytest.mark.asyncio
async def test_console_only_edit_guard_and_blocked_command_responses(monkeypatch):
    import autocad_mcp.server as srv
    from autocad_mcp.server import allow_edit_document, execute_command

    async def mock_post_json(endpoint: str, payload: dict, timeout: float = 30.0):
        if endpoint == "session/allow-edit":
            if payload.get("allow", True):
                return json.dumps({
                    "status": "error",
                    "ok": False,
                    "error": {
                        "code": "edit_guard_console_only",
                        "message": "Enabling Edit Guard write access over HTTP is disabled. Run AI_ALLOW_EDIT in AutoCAD or create a new drawing with new_drawing.",
                    },
                })
            return json.dumps({
                "status": "success",
                "ok": True,
                "is_managed": False,
                "edit_guard_enabled": True,
            })
        if endpoint == "execute":
            return json.dumps({
                "status": "error",
                "ok": False,
                "error": {
                    "code": "blocked_command",
                    "message": "Gateway control commands (AI_*) cannot be executed over HTTP /execute.",
                },
            })
        return '{"status": "success", "ok": true}'

    async def mock_execute_command(command: str):
        return json.dumps({
            "status": "error",
            "ok": False,
            "error": {
                "code": "blocked_command",
                "message": "Gateway control commands (AI_*) cannot be executed over HTTP /execute.",
            },
        })

    monkeypatch.setattr(srv.gateway, "post_json", mock_post_json)
    monkeypatch.setattr(srv.gateway, "execute_command", mock_execute_command)

    denied = json.loads(await allow_edit_document(allow=True))
    assert denied["ok"] is False
    assert denied["error"]["code"] == "edit_guard_console_only"
    assert "AI_ALLOW_EDIT" in denied["error"]["message"]

    revoked = json.loads(await allow_edit_document(document="Plan.dwg", allow=False))
    assert revoked["ok"] is True
    assert revoked["is_managed"] is False

    blocked = json.loads(await execute_command("AI_EDIT_GUARD"))
    assert blocked["ok"] is False
    assert blocked["error"]["code"] == "blocked_command"


@pytest.mark.asyncio
async def test_gateway_client_fail_closed_tokens_descriptors_and_runtime_config_error(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    # Malformed descriptor tokens (CR/LF, whitespace, control chars, non-ASCII) are skipped
    (tmp_path / "101.json").write_text(
        json.dumps({"pid": 101, "port": 5101, "token": "bad\r\nX-Evil: 1", "started_utc": "2026-11-22T12:00:00Z"}),
        encoding="utf-8",
    )
    (tmp_path / "102.json").write_text(
        json.dumps({"pid": 102, "port": 5102, "token": "bad token", "started_utc": "2026-11-22T11:59:00Z"}),
        encoding="utf-8",
    )
    (tmp_path / "103.json").write_text(
        json.dumps({"pid": 103, "port": 5103, "token": "tök-non-ascii", "started_utc": "2026-11-22T11:58:00Z"}),
        encoding="utf-8",
    )
    (tmp_path / "104.json").write_text(
        json.dumps({"pid": 104, "port": 5104, "token": "valid-token-104", "started_utc": "2026-11-22T11:00:00Z"}),
        encoding="utf-8",
    )
    monkeypatch.setattr("autocad_mcp.client.is_pid_alive", lambda pid: pid in (101, 102, 103, 104))

    found = discover_live_instance(tmp_path)
    assert found is not None
    assert found["pid"] == 104
    assert found["token"] == "valid-token-104"

    # Explicit valid port without a matching descriptor does not adopt another live instance's token
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "5199")
    unmatched_port_client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert unmatched_port_client.base_url == "http://127.0.0.1:5199/"
    assert unmatched_port_client.token == ""
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    # Blank env vars preserve zero-config auto-discovery
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "   ")
    monkeypatch.setenv("AUTOCAD_GATEWAY_URL", "")
    monkeypatch.setenv("AUTOCAD_GATEWAY_TOKEN", "  ")
    blank_client = AutoCADGatewayClient(instance_dir=tmp_path)
    assert blank_client._resolve_connection() == ("http://127.0.0.1:5104/", "valid-token-104")
    assert blank_client.base_url == "http://127.0.0.1:5104/"
    assert blank_client.token == "valid-token-104"
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)

    # Invalid tokens via constructor or environment fail closed
    for bad_token in ("", "   ", "tok\r\nX-Injected: 1", "tok with space", "tok\x00nul", "tök"):
        with pytest.raises(ValueError, match="token"):
            AutoCADGatewayClient(port=5055, token=bad_token, instance_dir=tmp_path)

    for bad_env_token in ("tok\r\nX-Injected: 1", "tok with space", "tok\x07bel", "tök", " leading"):
        monkeypatch.setenv("AUTOCAD_GATEWAY_TOKEN", bad_env_token)
        with pytest.raises(ValueError, match="AUTOCAD_GATEWAY_TOKEN"):
            AutoCADGatewayClient(instance_dir=tmp_path)
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)

    # Runtime configuration errors return config_error envelope without retrying or sending HTTP traffic
    client = AutoCADGatewayClient(instance_dir=tmp_path)
    calls = 0

    def fail_if_called(*args, **kwargs):
        nonlocal calls
        calls += 1
        raise AssertionError("HTTP transport must not be called on config_error")

    monkeypatch.setattr("autocad_mcp.client.httpx.AsyncClient", fail_if_called)

    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "not-a-port")
    ping_res = json.loads(await client.ping())
    assert ping_res["status"] == "error"
    assert ping_res["ok"] is False
    assert ping_res["error"]["code"] == "config_error"

    post_res = json.loads(await client.post_json("entities/create", {"type": "line"}))
    assert post_res["ok"] is False
    assert post_res["error"]["code"] == "config_error"

    exec_res = json.loads(await client.execute_command("_.ZOOM\nE\n"))
    assert exec_res["ok"] is False
    assert exec_res["error"]["code"] == "config_error"
    assert calls == 0


def test_loopback_url_validation_rejects_ipv6_and_components(tmp_path, monkeypatch):
    from autocad_mcp.client import _normalize_http_url

    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)

    assert _normalize_http_url("http://127.0.0.1:5055") == ("http://127.0.0.1:5055/", 5055)
    assert _normalize_http_url("http://localhost:5077") == ("http://127.0.0.1:5077/", 5077)
    assert _normalize_http_url("http://[::1]:5055") is None
    assert _normalize_http_url("http://127.0.0.2:5055") is None
    assert _normalize_http_url("http://user:pass@127.0.0.1:5055") is None
    assert _normalize_http_url("http://127.0.0.1:5055?a=1") is None
    assert _normalize_http_url("http://127.0.0.1:5055#frag") is None

    with pytest.raises(ValueError, match="base_url"):
        AutoCADGatewayClient(base_url="http://[::1]:5055", instance_dir=tmp_path)


def test_discover_live_instance_stale_reused_pid_and_fallbacks(tmp_path):
    from datetime import datetime, timezone

    (tmp_path / "0.json").write_text(
        json.dumps({"pid": 0, "port": 5100, "token": "tok-zero", "started_utc": "2026-11-21T12:00:00Z"}),
        encoding="utf-8",
    )
    (tmp_path / "200.json").write_text(
        json.dumps({"pid": 200, "port": 5120, "token": "tok-stale", "started_utc": "2026-11-21T10:00:00Z"}),
        encoding="utf-8",
    )
    (tmp_path / "300.json").write_text(
        json.dumps({"pid": 300, "port": 5130, "token": "tok-fresh", "started_utc": "2026-11-21T09:59:00Z"}),
        encoding="utf-8",
    )

    # PID 200 started 10s after its descriptor (reused PID) -> skipped; PID 300 started 4s after -> kept.
    start_times = {
        200: datetime(2026, 11, 21, 10, 0, 10, tzinfo=timezone.utc),
        300: datetime(2026, 11, 21, 9, 59, 4, tzinfo=timezone.utc),
    }
    found = discover_live_instance(
        tmp_path,
        pid_alive_fn=lambda pid: pid in (0, 200, 300),
        process_start_time_fn=lambda pid: start_times.get(pid),
    )
    assert found is not None
    assert found["pid"] == 300
    assert found["token"] == "tok-fresh"

    # When start time is unavailable (None), descriptor is not dropped as stale.
    found_none = discover_live_instance(
        tmp_path,
        pid_alive_fn=lambda pid: pid == 200,
        process_start_time_fn=lambda _: None,
    )
    assert found_none is not None
    assert found_none["pid"] == 200

    # Custom pid_alive_fn without process_start_time_fn skips OS start-time lookup.
    found_custom_alive = discover_live_instance(
        tmp_path,
        pid_alive_fn=lambda pid: pid == 200,
    )
    assert found_custom_alive is not None
    assert found_custom_alive["pid"] == 200

    # Descriptor without valid started_utc is rejected so PID reuse checks cannot be bypassed.
    no_started_dir = tmp_path / "no_started"
    no_started_dir.mkdir()
    (no_started_dir / "400.json").write_text(
        json.dumps({"pid": 400, "port": 5140, "token": "tok-400"}),
        encoding="utf-8",
    )
    called_start_check = []
    found_no_started = discover_live_instance(
        no_started_dir,
        pid_alive_fn=lambda pid: pid == 400,
        process_start_time_fn=lambda pid: called_start_check.append(pid) or datetime(2099, 1, 1, tzinfo=timezone.utc),
    )
    assert found_no_started is None
    assert called_start_check == []


def test_process_start_time_helpers_windows_and_linux():
    import os
    import sys
    from datetime import datetime, timezone

    from autocad_mcp.client import (
        _filetime_to_utc,
        _get_process_start_time_utc,
        _parse_linux_proc_start_time_utc,
    )

    # Windows FILETIME: 1970-01-01T00:00:00Z = 116444736000000000 ticks = 0x019DB1DE_D53E8000
    assert _filetime_to_utc(0x019DB1DE, 0xD53E8000) == datetime(1970, 1, 1, 0, 0, 0, tzinfo=timezone.utc)
    # 2026-11-21T10:00:00Z = 1795255200 Unix seconds
    expected_dt = datetime(2026, 11, 21, 10, 0, 0, tzinfo=timezone.utc)
    ticks = int((expected_dt - datetime(1601, 1, 1, tzinfo=timezone.utc)).total_seconds() * 10_000_000)
    assert _filetime_to_utc(ticks >> 32, ticks & 0xFFFFFFFF) == expected_dt
    assert _filetime_to_utc(0, 0) is None
    assert _filetime_to_utc(-1, 0) is None

    # Linux /proc/{pid}/stat with spaces and parentheses in comm field; field 22 (index 19 after ')') = 2500 ticks
    after_comm = "S " + " ".join(["0"] * 18) + " 2500 0 0"
    proc_pid_stat = f"1234 (my (weird) proc) {after_comm}\n"
    proc_stat = "cpu 1 2 3\nbtime 1700000000\nprocesses 42\n"
    parsed = _parse_linux_proc_start_time_utc(proc_pid_stat, proc_stat, clk_tck=100)
    assert parsed == datetime.fromtimestamp(1700000025.0, tz=timezone.utc)
    assert _parse_linux_proc_start_time_utc("1234 broken", proc_stat, clk_tck=100) is None
    assert _parse_linux_proc_start_time_utc(proc_pid_stat, "cpu 1 2 3\n", clk_tck=100) is None
    assert _parse_linux_proc_start_time_utc(proc_pid_stat, proc_stat, clk_tck=0) is None

    if sys.platform.startswith("linux"):
        own_start = _get_process_start_time_utc(os.getpid())
        assert own_start is not None
        assert own_start.tzinfo == timezone.utc


def test_gateway_client_cache_invalidates_immediately_on_env_change(tmp_path, monkeypatch):
    dir_a = tmp_path / "dir_a"
    dir_b = tmp_path / "dir_b"
    dir_a.mkdir()
    dir_b.mkdir()
    (dir_a / "101.json").write_text(
        json.dumps({"pid": 101, "port": 5101, "token": "tok-a", "started_utc": "2026-11-21T10:00:00Z"}),
        encoding="utf-8",
    )
    (dir_b / "102.json").write_text(
        json.dumps({"pid": 102, "port": 5102, "token": "tok-b", "started_utc": "2026-11-21T10:00:00Z"}),
        encoding="utf-8",
    )
    monkeypatch.setattr("autocad_mcp.client.is_pid_alive", lambda pid: pid in (101, 102))
    monkeypatch.setattr("autocad_mcp.client._get_process_start_time_utc", lambda _: None)

    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_TOKEN", raising=False)
    monkeypatch.setenv("AUTOCAD_GATEWAY_INSTANCE_DIR", str(dir_a))

    client = AutoCADGatewayClient()
    assert client._resolve_connection() == ("http://127.0.0.1:5101/", "tok-a")

    # Changing AUTOCAD_GATEWAY_INSTANCE_DIR invalidates cache immediately without waiting for TTL.
    monkeypatch.setenv("AUTOCAD_GATEWAY_INSTANCE_DIR", str(dir_b))
    assert client._resolve_connection() == ("http://127.0.0.1:5102/", "tok-b")

    # Changing AUTOCAD_GATEWAY_PORT / TOKEN / URL also invalidates immediately.
    monkeypatch.setenv("AUTOCAD_GATEWAY_PORT", "5222")
    monkeypatch.setenv("AUTOCAD_GATEWAY_TOKEN", "env-tok-1")
    assert client._resolve_connection() == ("http://127.0.0.1:5222/", "env-tok-1")

    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)
    monkeypatch.setenv("AUTOCAD_GATEWAY_URL", "http://localhost:5333")
    monkeypatch.setenv("AUTOCAD_GATEWAY_TOKEN", "env-tok-2")
    assert client._resolve_connection() == ("http://127.0.0.1:5333/", "env-tok-2")


def test_normalize_http_url_canonicalizes_localhost():
    from autocad_mcp.client import _normalize_http_url

    assert _normalize_http_url("http://localhost:5055") == ("http://127.0.0.1:5055/", 5055)
    assert _normalize_http_url("http://LOCALHOST:5060/") == ("http://127.0.0.1:5060/", 5060)
    assert _normalize_http_url("http://localhost") == ("http://127.0.0.1/", 80)
    assert _normalize_http_url("http://127.0.0.1:5055") == ("http://127.0.0.1:5055/", 5055)
    assert _normalize_http_url("http://[::1]:5055") is None
    assert _normalize_http_url("http://evil.example:5055") is None


@pytest.mark.asyncio
async def test_concurrent_get_http_client_returns_single_instance(tmp_path, monkeypatch):
    import asyncio

    created_clients: list[httpx.AsyncClient] = []
    orig_async_client = httpx.AsyncClient

    def tracking_async_client(*args, **kwargs):
        instance = orig_async_client(*args, **kwargs)
        created_clients.append(instance)
        return instance

    monkeypatch.setattr("autocad_mcp.client.httpx.AsyncClient", tracking_async_client)

    client = AutoCADGatewayClient(port=5055, token="t-lock", instance_dir=tmp_path)
    try:
        results = await asyncio.gather(*(client._get_http_client() for _ in range(16)))
        assert len(created_clients) == 1
        assert all(res is created_clients[0] for res in results)
    finally:
        await client.aclose()
        assert created_clients[0].is_closed


@pytest.mark.asyncio
async def test_post_retries_once_on_stale_keepalive_disconnect_only(tmp_path, monkeypatch):
    # 1. Stale keep-alive disconnect before response delivery retries once and succeeds.
    stale_calls = 0

    def stale_handler(request: httpx.Request) -> httpx.Response:
        nonlocal stale_calls
        stale_calls += 1
        if stale_calls == 1:
            raise httpx.RemoteProtocolError("Server disconnected without sending a response.")
        return httpx.Response(200, json={"status": "success", "ok": True, "attempt": stale_calls})

    orig_async_client = httpx.AsyncClient

    def make_patched_client(handler):
        transport = httpx.MockTransport(handler)

        def _factory(*args, **kwargs):
            kwargs["transport"] = transport
            return orig_async_client(*args, **kwargs)

        return _factory

    monkeypatch.setattr("autocad_mcp.client.httpx.AsyncClient", make_patched_client(stale_handler))
    client = AutoCADGatewayClient(port=5055, token="t-retry", instance_dir=tmp_path)
    try:
        # POST must never retry on RemoteProtocolError to avoid replaying non-idempotent mutations.
        res = json.loads(await client.post_json("entities/create", {"type": "line"}))
        assert res["ok"] is False
        assert stale_calls == 1

        # GET retries once on stale keep-alive disconnect and succeeds.
        stale_calls = 0
        get_res = json.loads(await client.get_context("_ping"))
        assert get_res["ok"] is True
        assert stale_calls == 2
    finally:
        await client.aclose()

    # 2. TimeoutException on POST must NEVER retry.
    timeout_calls = 0

    def timeout_handler(request: httpx.Request) -> httpx.Response:
        nonlocal timeout_calls
        timeout_calls += 1
        raise httpx.ReadTimeout("timed out")

    monkeypatch.setattr("autocad_mcp.client.httpx.AsyncClient", make_patched_client(timeout_handler))
    client_timeout = AutoCADGatewayClient(port=5055, token="t-timeout", instance_dir=tmp_path)
    try:
        res = json.loads(await client_timeout.post_json("entities/create", {"type": "line"}))
        assert res["ok"] is False
        assert timeout_calls == 1
    finally:
        await client_timeout.aclose()

    # 3. Partial-response RemoteProtocolError on POST must NEVER retry.
    partial_calls = 0

    def partial_handler(request: httpx.Request) -> httpx.Response:
        nonlocal partial_calls
        partial_calls += 1
        raise httpx.RemoteProtocolError("peer closed connection without sending complete message body")

    monkeypatch.setattr("autocad_mcp.client.httpx.AsyncClient", make_patched_client(partial_handler))
    client_partial = AutoCADGatewayClient(port=5055, token="t-partial", instance_dir=tmp_path)
    try:
        res = json.loads(await client_partial.post_json("entities/create", {"type": "line"}))
        assert res["ok"] is False
        assert partial_calls == 1
    finally:
        await client_partial.aclose()


def test_main_closes_gateway_on_exit(monkeypatch):
    import autocad_mcp.server as srv

    closed_count = 0

    async def fake_aclose() -> None:
        nonlocal closed_count
        closed_count += 1

    monkeypatch.setattr(srv.gateway, "aclose", fake_aclose)
    monkeypatch.setattr(srv.mcp, "run", lambda transport="stdio": None)
    srv.main()
    assert closed_count == 1

    def failing_run(transport: str = "stdio") -> None:
        raise RuntimeError("stdio stopped")

    monkeypatch.setattr(srv.mcp, "run", failing_run)
    with pytest.raises(RuntimeError, match="stdio stopped"):
        srv.main()
    assert closed_count == 2


@pytest.mark.asyncio
async def test_python_client_reuses_single_keepalive_tcp_connection(tmp_path):
    import asyncio

    connections_accepted = 0
    requests_served = 0

    async def handle_conn(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        nonlocal connections_accepted, requests_served
        connections_accepted += 1
        try:
            while True:
                head = await reader.readuntil(b"\r\n\r\n")
                content_length = 0
                for line in head.decode("ascii").split("\r\n"):
                    if line.lower().startswith("content-length:"):
                        content_length = int(line.split(":", 1)[1].strip())
                if content_length > 0:
                    await reader.readexactly(content_length)
                requests_served += 1
                body = json.dumps({"status": "success", "ok": True, "seq": requests_served}).encode("utf-8")
                response = (
                    b"HTTP/1.1 200 OK\r\n"
                    b"Content-Type: application/json; charset=utf-8\r\n"
                    + f"Content-Length: {len(body)}\r\n".encode("ascii")
                    + b"Connection: keep-alive\r\n"
                    b"Keep-Alive: timeout=45\r\n\r\n"
                    + body
                )
                writer.write(response)
                await writer.drain()
        except (asyncio.IncompleteReadError, ConnectionError):
            pass
        finally:
            writer.close()
            await writer.wait_closed()

    server = await asyncio.start_server(handle_conn, "127.0.0.1", 0)
    port = server.sockets[0].getsockname()[1]
    client = AutoCADGatewayClient(base_url=f"http://localhost:{port}", token="tok", instance_dir=tmp_path)
    try:
        assert client.base_url == f"http://127.0.0.1:{port}/"
        for i in range(4):
            res = json.loads(await client.ping())
            assert res["ok"] is True
            assert res["seq"] == i + 1
        post_res = json.loads(await client.post_json("entities/create", {"type": "line"}))
        assert post_res["ok"] is True
        assert post_res["seq"] == 5
        assert connections_accepted == 1
    finally:
        await client.aclose()
        server.close()
        await server.wait_closed()


def test_expanded_blocked_system_variables():
    from autocad_mcp.policy import is_blocked_sysvar

    for name in (
        "MTEXTED",
        "SECUREREMOTEACCESS",
        "LOGFILEPATH",
        "ACTPATH",
        "ACTRECPATH",
        "XLOADPATH",
        "FONTALT",
        "FONTMAP",
        "DCTCUST",
        "DCTMAIN",
        "TOOLPALETTEPATH",
        "INETLOCATION",
        "SYSMON",
        "HPMAXLINES",
        "PROXYNOTICE",
        "DWGCHECK",
        "SDI",
        "STARTUP",
        "NOMUTT",
        "XLOADCTL",
        "LISPSYS",
        "REMEMBERFOLDERS",
        "HYPERLINKBASE",
    ):
        assert is_blocked_sysvar(name), f"Expected {name} to be blocked"
        assert is_blocked_sysvar(f"_.{name.lower()}"), f"Expected prefixed {name} to be blocked"


@pytest.mark.asyncio
async def test_no_fallback_to_default_port_5055_when_no_live_instance(tmp_path, monkeypatch):
    monkeypatch.delenv("AUTOCAD_GATEWAY_URL", raising=False)
    monkeypatch.delenv("AUTOCAD_GATEWAY_PORT", raising=False)
    monkeypatch.setenv("AUTOCAD_GATEWAY_TOKEN", "static-secret-token")

    called = False

    def fail_transport(request: httpx.Request) -> httpx.Response:
        nonlocal called
        called = True
        raise AssertionError("Must not connect to default port 5055 without a discovered instance")

    orig_async_client = httpx.AsyncClient
    transport = httpx.MockTransport(fail_transport)
    monkeypatch.setattr(
        "autocad_mcp.client.httpx.AsyncClient",
        lambda *args, **kwargs: orig_async_client(*args, transport=transport, **kwargs),
    )

    client = AutoCADGatewayClient(instance_dir=tmp_path)
    try:
        res = json.loads(await client.ping())
        assert res["ok"] is False
        assert res["error"]["code"] == "gateway_unreachable"
        assert called is False
        post_res = json.loads(await client.post_json("execute", {"command": "_.REGEN\n"}))
        assert post_res["ok"] is False
        assert post_res["error"]["code"] == "gateway_unreachable"
        assert called is False
    finally:
        await client.aclose()


def test_parse_lineweight_arg_handles_extreme_float_without_overflow():
    from autocad_mcp.policy import parse_lineweight_arg

    val, err = parse_lineweight_arg(1e308)
    assert val is None
    assert err is not None and "Unsupported numeric lineweight" in err



