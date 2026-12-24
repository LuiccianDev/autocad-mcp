"""Cross-runtime parity and Gateway route integrity tests comparing Python FastMCP against .NET."""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path
from typing import Any

import pytest

import autocad_mcp.server  # noqa: F401 - ensures all tools are registered in catalog
from autocad_mcp.client import AutoCADGatewayClient
from autocad_mcp.tool_mode import (
    catalog,
    resolve_compound_annotations,
    resolve_tool_annotations,
)

REPO_ROOT = Path(__file__).resolve().parents[2]
DOTNET_TEST_PROJECT = REPO_ROOT / "AutoCAD.Gateway.Tests" / "AutoCAD.Gateway.Tests.csproj"
REQUEST_ROUTER_PATH = REPO_ROOT / "AutoCAD.Gateway" / "Server" / "RequestRouter.cs"
GATEWAY_CATALOG_PATH = REPO_ROOT / "AutoCAD.Gateway.Contracts" / "GatewayToolCatalog.cs"


def _load_dotnet_metadata() -> dict[str, Any]:
    """Run AutoCAD.Gateway.Tests in read-only --export-metadata mode and parse live .NET metadata."""
    proc = subprocess.run(
        [
            "dotnet",
            "run",
            "--project",
            str(DOTNET_TEST_PROJECT),
            "-c",
            "Release",
            "--",
            "--export-metadata",
        ],
        cwd=str(REPO_ROOT),
        capture_output=True,
        text=True,
        timeout=120,
    )
    assert proc.returncode == 0, (
        f"Failed to export .NET metadata (exit {proc.returncode}).\n"
        f"stdout: {proc.stdout}\nstderr: {proc.stderr}"
    )
    return json.loads(proc.stdout)


@pytest.fixture(scope="module")
def dotnet_metadata() -> dict[str, Any]:
    return _load_dotnet_metadata()


def _build_python_metadata() -> dict[str, Any]:
    domains = [
        {"key": d.key, "compound_name": d.compound_name}
        for d in catalog.domains()
    ]

    tools: list[dict[str, Any]] = []
    for entry in catalog.entries(include_aliases=True):
        schema = entry.tool_meta.parameters
        props = schema.get("properties", {}) if isinstance(schema, dict) else {}
        req_set = set(schema.get("required", [])) if isinstance(schema, dict) else set()
        params = [
            {"name": pname, "required": pname in req_set}
            for pname in props.keys()
        ]
        ann = resolve_tool_annotations(entry.alias_of or entry.name)
        tools.append(
            {
                "name": entry.name,
                "domain": entry.domain,
                "core": bool(entry.core),
                "alias_of": entry.alias_of,
                "parameters": params,
                "annotations": {
                    "readOnlyHint": bool(ann.readOnlyHint),
                    "destructiveHint": bool(ann.destructiveHint),
                    "idempotentHint": bool(ann.idempotentHint),
                    "openWorldHint": bool(ann.openWorldHint),
                },
            }
        )

    compound_annotations: dict[str, dict[str, bool]] = {}
    for d in catalog.domains():
        cann = resolve_compound_annotations(d.key, catalog)
        compound_annotations[d.compound_name] = {
            "readOnlyHint": bool(cann.readOnlyHint),
            "destructiveHint": bool(cann.destructiveHint),
            "idempotentHint": bool(cann.idempotentHint),
            "openWorldHint": bool(cann.openWorldHint),
        }

    return {
        "domains": domains,
        "tools": tools,
        "compound_annotations": compound_annotations,
        "heavy_endpoints": sorted(AutoCADGatewayClient._HEAVY_ENDPOINTS),
    }


def test_cross_runtime_tool_catalog_parity(dotnet_metadata: dict[str, Any]) -> None:
    """Verify exact parity of all 90 tools, 10 domains, 28 core tools, 14 aliases, schemas, and annotations."""
    py_meta = _build_python_metadata()
    diffs: list[str] = []

    net_domains = {d["key"]: d["compound_name"] for d in dotnet_metadata["domains"]}
    py_domains = {d["key"]: d["compound_name"] for d in py_meta["domains"]}
    assert len(net_domains) == 10
    assert len(py_domains) == 10
    if net_domains != py_domains:
        diffs.append(f"Domain mismatch: .NET={net_domains}, Python={py_domains}")

    net_tools = {t["name"]: t for t in dotnet_metadata["tools"]}
    py_tools = {t["name"]: t for t in py_meta["tools"]}

    assert len(net_tools) == 90
    assert len(py_tools) == 90
    assert sum(1 for t in net_tools.values() if t["core"]) == 28
    assert sum(1 for t in py_tools.values() if t["core"]) == 28
    assert sum(1 for t in net_tools.values() if t["alias_of"] is not None) == 14
    assert sum(1 for t in py_tools.values() if t["alias_of"] is not None) == 14

    for only_net in sorted(set(net_tools) - set(py_tools)):
        diffs.append(f"Tool '{only_net}' exists in .NET but is missing in Python.")
    for only_py in sorted(set(py_tools) - set(net_tools)):
        diffs.append(f"Tool '{only_py}' exists in Python but is missing in .NET.")

    for name in sorted(set(net_tools) & set(py_tools)):
        net_t = net_tools[name]
        py_t = py_tools[name]

        if net_t["domain"] != py_t["domain"]:
            diffs.append(f"Tool '{name}' domain mismatch: .NET={net_t['domain']!r}, Python={py_t['domain']!r}")
        if net_t["core"] != py_t["core"]:
            diffs.append(f"Tool '{name}' core mismatch: .NET={net_t['core']}, Python={py_t['core']}")
        if net_t["alias_of"] != py_t["alias_of"]:
            diffs.append(f"Tool '{name}' alias_of mismatch: .NET={net_t['alias_of']!r}, Python={py_t['alias_of']!r}")
        if net_t["annotations"] != py_t["annotations"]:
            diffs.append(
                f"Tool '{name}' annotations mismatch: .NET={net_t['annotations']}, Python={py_t['annotations']}"
            )

        net_params = {p["name"]: p["required"] for p in net_t["parameters"]}
        py_params = {p["name"]: p["required"] for p in py_t["parameters"]}
        for only_net_p in sorted(set(net_params) - set(py_params)):
            diffs.append(f"Tool '{name}' parameter '{only_net_p}' exists in .NET but is missing in Python.")
        for only_py_p in sorted(set(py_params) - set(net_params)):
            diffs.append(f"Tool '{name}' parameter '{only_py_p}' exists in Python but is missing in .NET.")
        for pname in sorted(set(net_params) & set(py_params)):
            if net_params[pname] != py_params[pname]:
                diffs.append(
                    f"Tool '{name}' parameter '{pname}' required mismatch: "
                    f".NET={net_params[pname]}, Python={py_params[pname]}"
                )

    net_compound = dotnet_metadata["compound_annotations"]
    py_compound = py_meta["compound_annotations"]
    for cname in sorted(set(net_compound) | set(py_compound)):
        if net_compound.get(cname) != py_compound.get(cname):
            diffs.append(
                f"Compound tool '{cname}' annotations mismatch: "
                f".NET={net_compound.get(cname)}, Python={py_compound.get(cname)}"
            )

    assert not diffs, "Cross-runtime tool parity failed:\n- " + "\n- ".join(diffs)


def test_gateway_route_and_heavy_endpoint_integrity(dotnet_metadata: dict[str, Any]) -> None:
    """Verify heavy endpoints exist in GatewayToolCatalog, match across runtimes, and align with RequestRouter."""
    catalog_routes = {
        (item["method"].upper(), item["route"].lower())
        for item in dotnet_metadata["gateway_routes"]
    }
    catalog_paths = {route.strip("/").lower() for _, route in catalog_routes}

    net_heavy = {ep.strip("/").lower() for ep in dotnet_metadata["heavy_endpoints"]}
    py_heavy = {ep.strip("/").lower() for ep in AutoCADGatewayClient._HEAVY_ENDPOINTS}

    assert "documents/purge-audit" not in net_heavy
    assert "documents/purge-audit" not in py_heavy
    assert net_heavy == py_heavy, (
        f"Heavy-endpoint allowlist drift between .NET and Python. "
        f"Only in .NET: {sorted(net_heavy - py_heavy)}; Only in Python: {sorted(py_heavy - net_heavy)}"
    )
    assert net_heavy <= catalog_paths, (
        f"Heavy endpoints missing from GatewayToolCatalog.All: {sorted(net_heavy - catalog_paths)}"
    )

    # Cross-check RequestRouter.cs route registrations against GatewayToolCatalog.cs constants.
    catalog_src = GATEWAY_CATALOG_PATH.read_text(encoding="utf-8")
    const_map: dict[str, str] = {}
    for m in re.finditer(r'public const string (\w+)\s*=\s*"([^"]+)";', catalog_src):
        const_map[m.group(1)] = m.group(2)
    # Include interpolated GatewayProtocol route constants
    const_map.setdefault("Ping", "/_ping")
    const_map.setdefault("Tools", "/_tools")
    const_map.setdefault("Guide", "/_guide")

    router_src = REQUEST_ROUTER_PATH.read_text(encoding="utf-8")
    router_routes: set[tuple[str, str]] = set()
    for m in re.finditer(r'\b(?:add|RegisterCivil)\(\s*"(GET|POST)"\s*,\s*GatewayRoutes\.(\w+)', router_src):
        method = m.group(1).upper()
        const_name = m.group(2)
        assert const_name in const_map, f"Unknown GatewayRoutes.{const_name} in RequestRouter.cs"
        router_routes.add((method, const_map[const_name].lower()))

    assert router_routes == catalog_routes, (
        f"RequestRouter.cs vs GatewayToolCatalog.All mismatch. "
        f"Missing in router: {sorted(catalog_routes - router_routes)}; "
        f"Extra in router: {sorted(router_routes - catalog_routes)}"
    )
