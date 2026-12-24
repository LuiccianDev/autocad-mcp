"""Security tests for Python Gateway instance discovery."""

from __future__ import annotations

import json
import os
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path

import pytest

from autocad_mcp.client import (
    MAX_DESCRIPTOR_BYTES,
    _read_descriptor_file,
    discover_live_instance,
)


def _write_descriptor(directory: Path, pid: int, port: int = 5155, token: str = "tok-test", started_utc: str | None = None) -> Path:
    payload: dict[str, object] = {
        "pid": pid,
        "port": port,
        "token": token,
    }
    if started_utc is not None:
        payload["started_utc"] = started_utc
    path = directory / f"{pid}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    return path


@pytest.mark.skipif(os.name == "nt", reason="POSIX FIFO test")
def test_discover_live_instance_skips_posix_fifo_without_hanging(tmp_path: Path) -> None:
    fifo_path = tmp_path / "12345.json"
    os.mkfifo(fifo_path)
    _write_descriptor(tmp_path, 12346, port=5166, token="tok-valid", started_utc="2026-12-18T12:00:00Z")

    found = discover_live_instance(tmp_path, pid_alive_fn=lambda pid: pid in (12345, 12346))
    assert found is not None
    assert found["pid"] == 12346
    assert found["token"] == "tok-valid"


def test_discover_live_instance_skips_symlinks_and_symlinked_ancestors(tmp_path: Path) -> None:
    real_dir = tmp_path / "real"
    nested_dir = real_dir / "nested"
    nested_dir.mkdir(parents=True)

    target_file = tmp_path / "outside.json"
    target_file.write_text(
        json.dumps({"pid": 500, "port": 5150, "token": "tok-link", "started_utc": "2026-12-18T12:00:00Z"}),
        encoding="utf-8",
    )

    link_dir = tmp_path / "link_dir"
    link_file = real_dir / "500.json"
    try:
        os.symlink(real_dir, link_dir, target_is_directory=True)
        os.symlink(target_file, link_file)
    except OSError:
        pytest.skip("Symlink creation requires elevated privileges on this platform")

    _write_descriptor(nested_dir, 501, port=5151, token="tok-nested", started_utc="2026-12-18T12:00:00Z")

    # Symlinked descriptor file is skipped
    assert discover_live_instance(real_dir, pid_alive_fn=lambda pid: pid == 500) is None
    # Symlinked leaf directory is skipped
    assert discover_live_instance(link_dir, pid_alive_fn=lambda _: True) is None
    # Symlinked ancestor directory is skipped
    assert discover_live_instance(link_dir / "nested", pid_alive_fn=lambda _: True) is None


@pytest.mark.skipif(os.name == "nt", reason="POSIX UID ownership check")
def test_discover_live_instance_skips_foreign_uid(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _write_descriptor(tmp_path, 600, port=5160, token="tok-foreign", started_utc="2026-12-18T12:00:00Z")
    real_uid = os.geteuid()
    monkeypatch.setattr(os, "geteuid", lambda: real_uid + 1)

    assert discover_live_instance(tmp_path, pid_alive_fn=lambda pid: pid == 600) is None


def test_discover_live_instance_enforces_streaming_byte_cap(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    oversized_path = tmp_path / "700.json"
    oversized_path.write_text(
        json.dumps({"pid": 700, "port": 5170, "token": "tok", "pad": "a" * (MAX_DESCRIPTOR_BYTES + 1)}),
        encoding="utf-8",
    )
    assert discover_live_instance(tmp_path, pid_alive_fn=lambda pid: pid == 700) is None

    # Simulate concurrent growth past MAX_DESCRIPTOR_BYTES after stat check
    real_stat = os.fstat if os.name != "nt" else os.lstat

    class _FakeStat:
        def __init__(self, inner: os.stat_result) -> None:
            self.st_mode = inner.st_mode
            self.st_uid = getattr(inner, "st_uid", 0)
            self.st_size = 128
            self.st_mtime = inner.st_mtime
            self.st_file_attributes = getattr(inner, "st_file_attributes", 0)

    if os.name != "nt":
        monkeypatch.setattr(os, "fstat", lambda fd: _FakeStat(real_stat(fd)))
    else:
        monkeypatch.setattr(os, "lstat", lambda p: _FakeStat(real_stat(p)))

    assert _read_descriptor_file(oversized_path) is None


@pytest.mark.skipif(not sys.platform.startswith("linux"), reason="Linux /proc/{pid}/stat live check")
def test_discover_live_instance_rejects_stale_reused_pid_on_linux(tmp_path: Path) -> None:
    pid = os.getpid()
    stale_started = (datetime.now(timezone.utc) - timedelta(seconds=120)).isoformat().replace("+00:00", "Z")
    _write_descriptor(tmp_path, pid, port=5180, token="tok-stale", started_utc=stale_started)

    assert discover_live_instance(tmp_path) is None

    fresh_started = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
    _write_descriptor(tmp_path, pid, port=5180, token="tok-fresh", started_utc=fresh_started)

    found = discover_live_instance(tmp_path)
    assert found is not None
    assert found["pid"] == pid
    assert found["token"] == "tok-fresh"


def test_discover_live_instance_pid_reuse_5s_threshold(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    pid = os.getpid()
    base = datetime(2026, 12, 18, 12, 0, 0, tzinfo=timezone.utc)
    _write_descriptor(tmp_path, pid, port=5190, token="tok-boundary", started_utc="2026-12-18T12:00:00Z")

    # Process started 6 seconds after descriptor -> stale reused PID (rejected)
    monkeypatch.setattr("autocad_mcp.client._get_process_start_time_utc", lambda _: base + timedelta(seconds=6))
    assert discover_live_instance(tmp_path) is None

    # Process started 5 seconds after descriptor -> within grace threshold (accepted)
    monkeypatch.setattr("autocad_mcp.client._get_process_start_time_utc", lambda _: base + timedelta(seconds=5))
    found = discover_live_instance(tmp_path)
    assert found is not None and found["token"] == "tok-boundary"

    # Process started before descriptor -> normal case (accepted)
    monkeypatch.setattr("autocad_mcp.client._get_process_start_time_utc", lambda _: base - timedelta(seconds=30))
    found = discover_live_instance(tmp_path)
    assert found is not None and found["token"] == "tok-boundary"

    # Unavailable OS process start time (e.g. macOS / restricted container) -> safe fallback (accepted)
    monkeypatch.setattr("autocad_mcp.client._get_process_start_time_utc", lambda _: None)
    found = discover_live_instance(tmp_path)
    assert found is not None and found["token"] == "tok-boundary"


def test_discover_live_instance_with_injected_pid_alive_fn_skips_proc_lookup(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _write_descriptor(tmp_path, 88888, port=5199, token="tok-injected", started_utc="2020-01-01T00:00:00Z")

    def _fail_if_called(_: int) -> datetime | None:
        raise AssertionError("_get_process_start_time_utc should not be called when pid_alive_fn is injected")

    monkeypatch.setattr("autocad_mcp.client._get_process_start_time_utc", _fail_if_called)
    found = discover_live_instance(tmp_path, pid_alive_fn=lambda pid: pid == 88888)
    assert found is not None
    assert found["token"] == "tok-injected"
