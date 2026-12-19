"""Tests for pass-by-reference coordinate file handoff, Windows/POSIX path validation, and context pagination."""

from __future__ import annotations

import json
import pytest

from autocad_mcp import runtime
from autocad_mcp.policy import COORDINATE_FILE_EXTENSIONS, validate_local_file_path
from autocad_mcp.tools.civil3d import create_civil3d_alignment, create_civil3d_surface
from autocad_mcp.tools.context import get_layers, get_texts, read_layers, read_texts
from autocad_mcp.tools.drawing import draw_polyline


class _MockGateway:
    def __init__(self) -> None:
        self.calls: list[tuple[str, str, dict | None]] = []

    async def get_context(self, endpoint: str) -> str:
        self.calls.append(("GET", endpoint, None))
        return json.dumps({"status": "success", "ok": True})

    async def post_json(self, endpoint: str, payload: dict, timeout: float = 15.0) -> str:
        self.calls.append(("POST", endpoint, payload))
        return json.dumps({"status": "success", "ok": True})


@pytest.fixture
def mock_gateway(monkeypatch: pytest.MonkeyPatch) -> _MockGateway:
    gw = _MockGateway()
    monkeypatch.setattr(runtime, "gateway", gw)
    return gw


def test_validate_local_file_path_windows_posix_and_wsl(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("AUTOCAD_MCP_TRANSLATE_WSL_PATHS", raising=False)

    ok, norm, err = validate_local_file_path(r"C:\survey\points.csv", COORDINATE_FILE_EXTENSIONS)
    assert ok is True
    assert norm == r"C:\survey\points.csv"
    assert err is None

    # POSIX path rejected with explicit Windows drive guidance
    ok, _, err = validate_local_file_path("/tmp/points.csv", COORDINATE_FILE_EXTENSIONS)
    assert ok is False
    assert err is not None and "Windows drive path" in err

    # WSL /mnt/<drive>/... rejected by default with conversion hint
    ok, _, err = validate_local_file_path("/mnt/c/survey/points.xyz", COORDINATE_FILE_EXTENSIONS)
    assert ok is False
    assert err is not None and r"C:\survey\points.xyz" in err

    # WSL /mnt/<drive>/... translated only when explicitly enabled
    monkeypatch.setenv("AUTOCAD_MCP_TRANSLATE_WSL_PATHS", "1")
    ok, norm, err = validate_local_file_path("/mnt/d/survey/points.json", COORDINATE_FILE_EXTENSIONS)
    assert ok is True
    assert norm == r"D:\survey\points.json"
    assert err is None

    # /tmp still rejected even when WSL translation is enabled
    ok, _, err = validate_local_file_path("/tmp/points.csv", COORDINATE_FILE_EXTENSIONS)
    assert ok is False
    assert err is not None and "POSIX" in err

    # Security rejections: UNC, traversal, ADS, reserved names, bad extension
    for bad in (
        r"\\server\share\points.csv",
        r"C:\survey\..\points.csv",
        r"C:\survey\points.csv:stream",
        r"C:\survey\CON.csv",
        r"C:\survey\points.txt",
    ):
        ok, _, _ = validate_local_file_path(bad, COORDINATE_FILE_EXTENSIONS)
        assert ok is False, f"Expected rejection for {bad}"


async def test_civil3d_alignment_and_surface_file_handoff(mock_gateway: _MockGateway) -> None:
    # Alignment via file_path
    res = json.loads(
        await create_civil3d_alignment("EJE-1", file_path=r"C:\survey\axis.csv", radius=30.0, layer="ROAD")
    )
    assert res["ok"] is True
    method, route, payload = mock_gateway.calls[-1]
    assert method == "POST"
    assert route == "civil/alignment/create"
    assert payload == {"name": "EJE-1", "file_path": r"C:\survey\axis.csv", "radius": 30.0, "layer": "ROAD"}

    # Alignment inline backward compatibility
    res = json.loads(await create_civil3d_alignment("EJE-2", "0,0;100,0"))
    assert res["ok"] is True
    assert mock_gateway.calls[-1][2]["points"] == [{"x": 0.0, "y": 0.0}, {"x": 100.0, "y": 0.0}]

    # Alignment rejects both or neither
    both_err = json.loads(await create_civil3d_alignment("EJE-3", points="0,0;10,0", file_path=r"C:\survey\axis.csv"))
    assert both_err["ok"] is False
    assert both_err["error"]["code"] == "bad_argument"

    neither_err = json.loads(await create_civil3d_alignment("EJE-4"))
    assert neither_err["ok"] is False
    assert neither_err["error"]["code"] == "bad_argument"

    # Surface via file_path
    res = json.loads(await create_civil3d_surface("EG", file_path=r"C:\survey\terrain.xyz"))
    assert res["ok"] is True
    assert mock_gateway.calls[-1][1] == "civil/surface/create"
    assert mock_gateway.calls[-1][2] == {"name": "EG", "file_path": r"C:\survey\terrain.xyz"}

    # Surface rejects POSIX path
    posix_err = json.loads(await create_civil3d_surface("EG", file_path="/tmp/terrain.xyz"))
    assert posix_err["ok"] is False
    assert posix_err["error"]["code"] == "invalid_path"


async def test_draw_polyline_file_handoff(mock_gateway: _MockGateway) -> None:
    res = json.loads(await draw_polyline(closed=True, layer="TOPO", file_path=r"C:\survey\contour.json"))
    assert res["ok"] is True
    assert mock_gateway.calls[-1][1] == "entities/create"
    assert mock_gateway.calls[-1][2] == {
        "type": "polyline",
        "file_path": r"C:\survey\contour.json",
        "closed": True,
        "layer": "TOPO",
    }

    # Inline polyline backward compatibility
    res = json.loads(await draw_polyline("0,0;10,0;10,10", closed=True))
    assert res["ok"] is True
    assert mock_gateway.calls[-1][2]["points"] == [[0.0, 0.0], [10.0, 0.0], [10.0, 10.0]]

    # Both or neither rejected
    assert json.loads(await draw_polyline())["ok"] is False
    assert json.loads(await draw_polyline("0,0;10,0", file_path=r"C:\survey\a.csv"))["ok"] is False


async def test_context_pagination_and_spill_to_file(mock_gateway: _MockGateway) -> None:
    await get_layers()
    assert mock_gateway.calls[-1][1] == "context/layers"

    await get_layers(limit=50, offset=100)
    assert mock_gateway.calls[-1][1] == "context/layers?limit=50&offset=100"

    await read_layers(spill_to_file=True)
    assert mock_gateway.calls[-1][1] == "context/layers?spill_to_file=true"

    await get_texts()
    assert mock_gateway.calls[-1][1] == "context/texts"

    await get_texts(limit=25, offset=50, spill_to_file=True)
    assert mock_gateway.calls[-1][1] == "context/texts?limit=25&offset=50&spill_to_file=true"

    await read_texts(limit=10)
    assert mock_gateway.calls[-1][1] == "context/texts?limit=10"

    # Bounds validation
    assert json.loads(await get_layers(limit=0))["ok"] is False
    assert json.loads(await get_layers(limit=501))["ok"] is False
    assert json.loads(await get_texts(offset=-1))["ok"] is False
