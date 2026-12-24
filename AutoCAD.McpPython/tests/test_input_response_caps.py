"""Unit tests for shared geometry vertex caps and bounded HTTP response streaming."""

from __future__ import annotations

import json
from collections.abc import AsyncIterator

import httpx
import pytest

from autocad_mcp import cad_math, policy
from autocad_mcp.cad_math import (
    MAX_GEOMETRY_VERTICES,
    calculate_polygon_area,
    normalize_batch_element,
    parse_points,
)
from autocad_mcp.client import MAX_RESPONSE_BYTES, AutoCADGatewayClient


class _StreamingByteSource(httpx.AsyncByteStream):
    """Async byte stream yielding fixed-size chunks without a Content-Length header."""

    def __init__(self, chunk: bytes, count: int) -> None:
        self._chunk = chunk
        self._count = count
        self.chunks_yielded = 0

    async def __aiter__(self) -> AsyncIterator[bytes]:
        for _ in range(self._count):
            self.chunks_yielded += 1
            yield self._chunk


def test_max_geometry_vertices_reexported_without_circular_import():
    assert MAX_GEOMETRY_VERTICES == 10_000
    assert cad_math.MAX_GEOMETRY_VERTICES == 10_000
    assert policy.MAX_GEOMETRY_VERTICES == 10_000


def test_parse_points_enforces_vertex_cap():
    exact_2d = ";".join(f"{i},0" for i in range(MAX_GEOMETRY_VERTICES))
    parsed_exact = parse_points(exact_2d, 2)
    assert parsed_exact is not None
    assert len(parsed_exact) == MAX_GEOMETRY_VERTICES

    exact_with_trailing_seps = exact_2d + ";;;"
    parsed_trailing = parse_points(exact_with_trailing_seps, 2)
    assert parsed_trailing is not None
    assert len(parsed_trailing) == MAX_GEOMETRY_VERTICES

    oversized_2d = ";".join(f"{i},0" for i in range(MAX_GEOMETRY_VERTICES + 1))
    assert parse_points(oversized_2d, 2) is None

    oversized_3d = ";".join(f"{i},0,1" for i in range(MAX_GEOMETRY_VERTICES + 1))
    assert parse_points(oversized_3d, 3) is None


def test_calculate_polygon_area_rejects_oversized_vertices():
    oversized = ";".join(f"{i},{i % 2}" for i in range(MAX_GEOMETRY_VERTICES + 1))
    res = calculate_polygon_area(oversized)
    assert res["status"] == "error"
    assert res["ok"] is False
    assert res["error"]["code"] == "bad_argument"


def test_normalize_batch_element_enforces_vertex_cap_for_array_and_string():
    exact_array = [[float(i), 0.0] for i in range(MAX_GEOMETRY_VERTICES)]
    spec, err = normalize_batch_element(
        {"type": "polyline", "points": exact_array},
        default_layer="0",
        index=0,
    )
    assert err is None
    assert spec is not None
    assert len(spec["points"]) == MAX_GEOMETRY_VERTICES

    oversized_array = [[float(i), 0.0] for i in range(MAX_GEOMETRY_VERTICES + 1)]
    spec_over, err_over = normalize_batch_element(
        {"type": "polyline", "points": oversized_array},
        default_layer="0",
        index=0,
    )
    assert spec_over is None
    assert err_over is not None
    assert str(MAX_GEOMETRY_VERTICES) in err_over

    oversized_str = ";".join(f"{i},0" for i in range(MAX_GEOMETRY_VERTICES + 1))
    spec_str, err_str = normalize_batch_element(
        {"type": "polyline", "points": oversized_str},
        default_layer="0",
        index=0,
    )
    assert spec_str is None
    assert err_str is not None


@pytest.mark.asyncio
async def test_client_rejects_oversized_content_length_header(tmp_path, monkeypatch):
    stream_source = _StreamingByteSource(b"x" * 1024, 10)

    def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(
            200,
            headers={"Content-Length": str(MAX_RESPONSE_BYTES + 1)},
            stream=stream_source,
        )

    transport = httpx.MockTransport(handler)
    orig_async_client = httpx.AsyncClient
    monkeypatch.setattr(
        "autocad_mcp.client.httpx.AsyncClient",
        lambda *args, **kwargs: orig_async_client(transport=transport),
    )

    client = AutoCADGatewayClient(port=5055, token="tok", instance_dir=tmp_path)
    try:
        for raw_res in (
            await client.get_context("_ping"),
            await client.post_json("batch", {"operations": []}),
            await client.execute_command("REGEN"),
        ):
            payload = json.loads(raw_res)
            assert payload["status"] == "error"
            assert payload["ok"] is False
            assert payload["error"]["code"] == "response_too_large"
        assert stream_source.chunks_yielded == 0
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_client_rejects_oversized_chunked_stream_without_content_length(tmp_path, monkeypatch):
    chunk_size = 1024 * 1024  # 1 MiB
    # 100 MiB total if unbounded; client must abort at 17th chunk (> 16 MiB)
    stream_source = _StreamingByteSource(b"a" * chunk_size, 100)

    def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(200, stream=stream_source)

    transport = httpx.MockTransport(handler)
    orig_async_client = httpx.AsyncClient
    monkeypatch.setattr(
        "autocad_mcp.client.httpx.AsyncClient",
        lambda *args, **kwargs: orig_async_client(transport=transport),
    )

    client = AutoCADGatewayClient(port=5055, token="tok", instance_dir=tmp_path)
    try:
        raw_res = await client.get_context("context/layers")
        payload = json.loads(raw_res)
        assert payload["status"] == "error"
        assert payload["ok"] is False
        assert payload["error"]["code"] == "response_too_large"
        assert stream_source.chunks_yielded == 17
    finally:
        await client.aclose()


@pytest.mark.asyncio
async def test_client_accepts_response_within_cap(tmp_path, monkeypatch):
    def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(200, json={"status": "success", "ok": True, "data": "ok"})

    transport = httpx.MockTransport(handler)
    orig_async_client = httpx.AsyncClient
    monkeypatch.setattr(
        "autocad_mcp.client.httpx.AsyncClient",
        lambda *args, **kwargs: orig_async_client(transport=transport),
    )

    client = AutoCADGatewayClient(port=5055, token="tok", instance_dir=tmp_path)
    try:
        raw_res = await client.get_context("_ping")
        payload = json.loads(raw_res)
        assert payload["status"] == "success"
        assert payload["ok"] is True
    finally:
        await client.aclose()
