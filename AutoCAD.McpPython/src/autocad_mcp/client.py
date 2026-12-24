"""Asynchronous HTTP client for AutoCAD AI Gateway with live instance auto-discovery."""

from __future__ import annotations

import asyncio
import ctypes
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import stat as stat_mod
import sys
import time
from typing import Any
from urllib.parse import urlparse
import httpx

DEFAULT_PORT = 5055
TOKEN_HEADER = "X-Gateway-Token"
MAX_DESCRIPTOR_BYTES = 16 * 1024
PID_REUSE_GRACE_SECONDS = 5
_WINDOWS_EPOCH_OFFSET_TICKS = 116_444_736_000_000_000
MAX_RESPONSE_BYTES = 16 * 1024 * 1024
STILL_ACTIVE = 259
WAIT_TIMEOUT = 0x00000102
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
PROCESS_SYNCHRONIZE = 0x00100000

if sys.platform == "win32":
    from ctypes import wintypes

    class _FILETIME(ctypes.Structure):
        _fields_ = [
            ("dwLowDateTime", wintypes.DWORD),
            ("dwHighDateTime", wintypes.DWORD),
        ]

    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    _kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    _kernel32.OpenProcess.restype = wintypes.HANDLE
    _kernel32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
    _kernel32.GetExitCodeProcess.restype = wintypes.BOOL
    _kernel32.GetProcessTimes.argtypes = [
        wintypes.HANDLE,
        ctypes.POINTER(_FILETIME),
        ctypes.POINTER(_FILETIME),
        ctypes.POINTER(_FILETIME),
        ctypes.POINTER(_FILETIME),
    ]
    _kernel32.GetProcessTimes.restype = wintypes.BOOL
    _kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    _kernel32.WaitForSingleObject.restype = wintypes.DWORD
    _kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    _kernel32.CloseHandle.restype = wintypes.BOOL
else:
    _FILETIME = None
    _kernel32 = None


def get_instance_directory() -> Path:
    """Return the directory storing Gateway {pid}.json instance descriptors."""
    override = os.getenv("AUTOCAD_GATEWAY_INSTANCE_DIR")
    if override and override.strip():
        return Path(override.strip())

    if sys.platform == "win32":
        local_app_data = os.getenv("LOCALAPPDATA")
        if local_app_data and local_app_data.strip():
            return Path(local_app_data.strip()) / "AutoCAD.Gateway" / "instances"
        return Path.home() / "AppData" / "Local" / "AutoCAD.Gateway" / "instances"

    xdg_data = os.getenv("XDG_DATA_HOME")
    base = Path(xdg_data.strip()) if xdg_data and xdg_data.strip() else Path.home() / ".local" / "share"
    return base / "AutoCAD.Gateway" / "instances"


def is_pid_alive(pid: int) -> bool:
    """Return True if an OS process with the given PID appears alive."""
    if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
        return False

    if sys.platform == "win32" and _kernel32 is not None:
        handle = _kernel32.OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE, False, pid
        )
        if not handle:
            err = ctypes.get_last_error()
            # ERROR_ACCESS_DENIED (5) proves the process exists under another privilege level.
            return err == 5
        try:
            wait = _kernel32.WaitForSingleObject(handle, 0)
            if wait == WAIT_TIMEOUT:
                return True
            exit_code = wintypes.DWORD(0)
            if _kernel32.GetExitCodeProcess(handle, ctypes.byref(exit_code)):
                return exit_code.value == STILL_ACTIVE
            return False
        finally:
            _kernel32.CloseHandle(handle)

    try:
        os.kill(pid, 0)
        return True
    except PermissionError:
        return True
    except OSError:
        return False


_DEFAULT_IS_PID_ALIVE = is_pid_alive
_WINDOWS_EPOCH_UTC = datetime(1601, 1, 1, tzinfo=timezone.utc)
_STALE_PID_GRACE = timedelta(seconds=5)


def _filetime_to_utc(high: int, low: int) -> datetime | None:
    if high < 0 or low < 0:
        return None
    ticks = ((high & 0xFFFFFFFF) << 32) | (low & 0xFFFFFFFF)
    if ticks <= 0:
        return None
    try:
        return _WINDOWS_EPOCH_UTC + timedelta(microseconds=ticks / 10)
    except (OverflowError, OSError, ValueError):
        return None


def _parse_linux_proc_start_time_utc(
    proc_pid_stat: str,
    proc_stat: str,
    clk_tck: int | float,
) -> datetime | None:
    if clk_tck <= 0:
        return None
    rparen = proc_pid_stat.rfind(")")
    if rparen < 0:
        return None
    fields = proc_pid_stat[rparen + 1 :].split()
    if len(fields) <= 19:
        return None
    try:
        start_ticks = int(fields[19])
    except ValueError:
        return None
    if start_ticks < 0:
        return None

    btime: int | None = None
    for line in proc_stat.splitlines():
        if line.startswith("btime "):
            parts = line.split()
            if len(parts) >= 2:
                try:
                    btime = int(parts[1])
                except ValueError:
                    return None
            break
    if btime is None:
        return None

    try:
        return datetime.fromtimestamp(btime + (start_ticks / clk_tck), tz=timezone.utc)
    except (OverflowError, OSError, ValueError):
        return None


def _get_process_start_time_utc(pid: int) -> datetime | None:
    """Return the UTC start time of the OS process with the given PID, or None if unavailable."""
    if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
        return None

    if sys.platform == "win32" and _kernel32 is not None:
        handle = _kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not handle:
            return None
        try:
            creation = _FILETIME()
            exit_time = _FILETIME()
            kernel_time = _FILETIME()
            user_time = _FILETIME()
            if not _kernel32.GetProcessTimes(
                handle,
                ctypes.byref(creation),
                ctypes.byref(exit_time),
                ctypes.byref(kernel_time),
                ctypes.byref(user_time),
            ):
                return None
            return _filetime_to_utc(creation.dwHighDateTime, creation.dwLowDateTime)
        finally:
            _kernel32.CloseHandle(handle)

    if sys.platform.startswith("linux"):
        try:
            clk_tck = os.sysconf("SC_CLK_TCK")
            proc_pid_stat = Path(f"/proc/{pid}/stat").read_text(encoding="utf-8", errors="replace")
            proc_stat = Path("/proc/stat").read_text(encoding="utf-8", errors="replace")
            return _parse_linux_proc_start_time_utc(proc_pid_stat, proc_stat, clk_tck)
        except (OSError, ValueError, AttributeError):
            return None

    return None


def _try_parse_started_utc(raw: Any) -> datetime | None:
    if isinstance(raw, str) and raw.strip():
        text = raw.strip()
        if text.endswith("Z"):
            text = text[:-1] + "+00:00"
        try:
            parsed = datetime.fromisoformat(text)
            if parsed.tzinfo is None:
                parsed = parsed.replace(tzinfo=timezone.utc)
            return parsed.astimezone(timezone.utc)
        except ValueError:
            return None
    return None


def _parse_started_utc(raw: Any, fallback_mtime: float) -> datetime:
    parsed = _try_parse_started_utc(raw)
    if parsed is not None:
        return parsed
    return datetime.fromtimestamp(fallback_mtime, tz=timezone.utc)


def _get_process_start_time_utc(pid: int) -> datetime | None:
    """Return the live process start time in UTC when supported by the OS, else None."""
    if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
        return None

    if sys.platform == "win32" and _kernel32 is not None and _FILETIME is not None:
        handle = _kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not handle:
            return None
        try:
            creation = _FILETIME()
            exit_t = _FILETIME()
            kernel_t = _FILETIME()
            user_t = _FILETIME()
            if not _kernel32.GetProcessTimes(
                handle,
                ctypes.byref(creation),
                ctypes.byref(exit_t),
                ctypes.byref(kernel_t),
                ctypes.byref(user_t),
            ):
                return None
            ticks = (creation.dwHighDateTime << 32) | creation.dwLowDateTime
            unix_seconds = (ticks - _WINDOWS_EPOCH_OFFSET_TICKS) / 10_000_000
            return datetime.fromtimestamp(unix_seconds, tz=timezone.utc)
        except (OSError, OverflowError, ValueError):
            return None
        finally:
            _kernel32.CloseHandle(handle)

    if sys.platform.startswith("linux"):
        try:
            clk_tck = os.sysconf("SC_CLK_TCK")
            if clk_tck <= 0:
                return None
            with open(f"/proc/{pid}/stat", "r", encoding="utf-8") as stat_fh:
                stat_text = stat_fh.read()
            rparen = stat_text.rfind(")")
            if rparen == -1:
                return None
            fields = stat_text[rparen + 2 :].split()
            if len(fields) <= 19:
                return None
            start_ticks = int(fields[19])
            btime: int | None = None
            with open("/proc/stat", "r", encoding="utf-8") as proc_stat_fh:
                for line in proc_stat_fh:
                    if line.startswith("btime "):
                        btime = int(line.split()[1])
                        break
            if btime is None:
                return None
            return datetime.fromtimestamp(btime + (start_ticks / clk_tck), tz=timezone.utc)
        except (OSError, ValueError, OverflowError):
            return None

    return None


def _is_stale_reused_pid(pid: int, descriptor_started_utc: datetime) -> bool:
    """Return True if the live process started more than 5 seconds after started_utc."""
    proc_start = _get_process_start_time_utc(pid)
    if proc_start is None:
        return False
    return proc_start > descriptor_started_utc + timedelta(seconds=PID_REUSE_GRACE_SECONDS)


def _valid_port(value: Any) -> int | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value if 1 <= value <= 65535 else None
    if isinstance(value, str):
        text = value.strip()
        if text.isascii() and text.isdigit():
            parsed = int(text)
            return parsed if 1 <= parsed <= 65535 else None
    return None


def _is_stat_reparse_point(st: os.stat_result) -> bool:
    if stat_mod.S_ISLNK(st.st_mode):
        return True
    attrs = getattr(st, "st_file_attributes", 0)
    reparse_flag = getattr(stat_mod, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    return bool(attrs & reparse_flag)


def _is_valid_token(value: Any) -> bool:
    return (
        isinstance(value, str)
        and len(value) > 0
        and all(0x21 <= ord(ch) <= 0x7E for ch in value)
    )


def _is_reparse_point(path: Path) -> bool:
    try:
        st = os.lstat(path)
        return _is_stat_reparse_point(st)
    except OSError:
        return True


def _has_reparse_point_in_path(path: Path) -> bool:
    try:
        current = Path(os.path.abspath(path))
    except OSError:
        return True

    while True:
        parent = current.parent
        if parent == current:
            break
        try:
            st = os.lstat(current)
            if _is_stat_reparse_point(st):
                return True
        except FileNotFoundError:
            pass
        except OSError:
            return True
        current = parent

    return False


def _read_descriptor_file(path: Path) -> tuple[str, float] | None:
    """Safely open and read a bounded descriptor file without following links or blocking on FIFOs."""
    if os.name != "nt":
        flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
        try:
            fd = os.open(path, flags)
        except OSError:
            return None

        try:
            st = os.fstat(fd)
            if (
                not stat_mod.S_ISREG(st.st_mode)
                or st.st_uid != os.geteuid()
                or st.st_size > MAX_DESCRIPTOR_BYTES
            ):
                os.close(fd)
                return None
            fh = os.fdopen(fd, "rb")
        except Exception:
            os.close(fd)
            return None

        try:
            with fh:
                raw_bytes = fh.read(MAX_DESCRIPTOR_BYTES + 1)
            if len(raw_bytes) > MAX_DESCRIPTOR_BYTES:
                return None
            return raw_bytes.decode("utf-8-sig"), st.st_mtime
        except (OSError, UnicodeDecodeError):
            return None

    if _is_reparse_point(path):
        return None
    try:
        st = os.lstat(path)
        if not stat_mod.S_ISREG(st.st_mode) or st.st_size > MAX_DESCRIPTOR_BYTES:
            return None
        with path.open("rb") as fh:
            raw_bytes = fh.read(MAX_DESCRIPTOR_BYTES + 1)
        if len(raw_bytes) > MAX_DESCRIPTOR_BYTES:
            return None
        return raw_bytes.decode("utf-8-sig"), st.st_mtime
    except (OSError, UnicodeDecodeError):
        return None


def _normalize_http_url(raw: str | None) -> tuple[str, int | None] | None:
    if not raw or not raw.strip():
        return None
    candidate = raw.strip()
    try:
        parsed = urlparse(candidate)
        port = parsed.port
        host = (parsed.hostname or "").lower()
    except ValueError:
        return None
    scheme = parsed.scheme.lower()
    if scheme not in ("http", "https") or not parsed.netloc:
        return None
    if parsed.params or parsed.query or parsed.fragment or parsed.username or parsed.password:
        return None
    if host not in ("127.0.0.1", "localhost"):
        return None
    default_port = 443 if scheme == "https" else 80
    if port is None:
        port = default_port
    elif not (1 <= port <= 65535):
        return None
    canonical_host = "127.0.0.1" if host == "localhost" else (f"[{host}]" if ":" in host else host)
    netloc = canonical_host if parsed.port is None and port == default_port else f"{canonical_host}:{port}"
    path = parsed.path.rstrip("/")
    return f"{scheme}://{netloc}{path}/", port


def discover_live_instance(
    instance_dir: str | Path | None = None,
    pid_alive_fn: Any = None,
    target_port: int | None = None,
    process_start_time_fn: Any = None,
    dead_pid_cache: dict[Path, tuple[int, int]] | None = None,
) -> dict[str, Any] | None:
    """Return the newest valid live Gateway instance descriptor (optionally filtered by port)."""
    directory = Path(instance_dir) if instance_dir is not None else get_instance_directory()
    try:
        if not directory.exists() or not directory.is_dir():
            if dead_pid_cache is not None:
                dead_pid_cache.clear()
            return None
        if _has_reparse_point_in_path(directory):
            return None
        entries = list(directory.glob("*.json"))
    except OSError:
        return None

    probe = pid_alive_fn or is_pid_alive
    check_pid_reuse = pid_alive_fn is None and probe is _DEFAULT_IS_PID_ALIVE
    start_time_probe = (
        process_start_time_fn
        if process_start_time_fn is not None
        else (_get_process_start_time_utc if check_pid_reuse else None)
    )
    candidates: list[tuple[datetime, dict[str, Any]]] = []
    seen_paths: set[Path] = set()

    for path in entries:
        if not (path.stem.isascii() and path.stem.isdigit()):
            continue
        try:
            stat_res = os.lstat(path)
        except OSError:
            continue
        if _is_stat_reparse_point(stat_res):
            continue

        seen_paths.add(path)
        file_sig = (stat_res.st_mtime_ns, stat_res.st_size)
        if dead_pid_cache is not None and dead_pid_cache.get(path) == file_sig:
            continue

        pid = int(path.stem)
        if pid <= 0 or not probe(pid):
            if dead_pid_cache is not None:
                dead_pid_cache[path] = file_sig
            continue
        if dead_pid_cache is not None:
            dead_pid_cache.pop(path, None)

        read_result = _read_descriptor_file(path)
        if read_result is None:
            continue
        raw_text, mtime = read_result

        try:
            data = json.loads(raw_text)
        except json.JSONDecodeError:
            continue

        if not isinstance(data, dict):
            continue
        raw_pid = data.get("pid")
        if isinstance(raw_pid, bool) or raw_pid != pid:
            continue
        port = _valid_port(data.get("port"))
        token = data.get("token")
        if port is None or not _is_valid_token(token):
            continue

        parsed_started = _try_parse_started_utc(data.get("started_utc"))
        if check_pid_reuse and parsed_started is not None and _is_stale_reused_pid(pid, parsed_started):
            continue
        if start_time_probe is not None and parsed_started is not None:
            proc_start = start_time_probe(pid)
            if proc_start is not None:
                if proc_start.tzinfo is None:
                    proc_start = proc_start.replace(tzinfo=timezone.utc)
                else:
                    proc_start = proc_start.astimezone(timezone.utc)
                if proc_start > parsed_started + _STALE_PID_GRACE:
                    continue

        started = parsed_started if parsed_started is not None else datetime.fromtimestamp(mtime, tz=timezone.utc)
        candidates.append((started, data))

    if dead_pid_cache is not None:
        stale_keys = [cached_path for cached_path in dead_pid_cache if cached_path not in seen_paths]
        for cached_path in stale_keys:
            del dead_pid_cache[cached_path]

    if not candidates:
        return None

    candidates.sort(key=lambda item: item[0], reverse=True)
    if target_port is not None:
        for _, desc in candidates:
            if _valid_port(desc.get("port")) == target_port:
                return desc
        return None

    return candidates[0][1]


class AutoCADGatewayClient:
    """Typed HTTP client for AutoCAD AI Gateway."""

    FAST_READ_TIMEOUT = 10.0
    DEFAULT_WRITE_TIMEOUT = 30.0
    HEAVY_OPERATION_TIMEOUT = 60.0
    CLIENT_HEADROOM_SEC = 10.0
    DISCOVERY_CACHE_TTL_SEC = 30.0
    _TIMEOUT_SENTINEL_PREFIX = "__timeout__:"

    _HEAVY_ENDPOINTS = frozenset(
        {
            "batch",
            "plotting/layout",
            "plotting/page-setup",
            "plotting/title-block",
            "plotting/pdf",
            "documents/open",
            "documents/new",
            "documents/save",
            "lisp/load",
        }
    )

    def __init__(
        self,
        port: int | str | None = None,
        base_url: str | None = None,
        token: str | None = None,
        timeout: float = 30.0,
        instance_dir: str | Path | None = None,
    ) -> None:
        self._arg_port = port
        self._arg_base_url = base_url
        self._arg_token = token
        self.timeout = timeout
        self.instance_dir = instance_dir
        self._cached_conn: tuple[str, str] | None = None
        self._cached_conn_at: float = 0.0
        self._cached_env_key: tuple[str, str, str, str] | None = None
        self._http_client: httpx.AsyncClient | None = None
        self._http_client_loop: asyncio.AbstractEventLoop | None = None
        self._http_client_lock: asyncio.Lock | None = None
        self._http_client_lock_loop: asyncio.AbstractEventLoop | None = None
        self._discovery_lock: asyncio.Lock | None = None
        self._discovery_lock_loop: Any = None
        self._dead_pid_cache: dict[Path, tuple[int, int]] = {}

        explicit_url, _ = self._explicit_url_and_port()
        explicit_token = self._explicit_token()
        self.base_url = explicit_url if explicit_url is not None else ""
        self.token = explicit_token if explicit_token is not None else ""

    def invalidate_discovery_cache(self) -> None:
        """Clear cached Gateway endpoint and token so the next request re-discovers."""
        self._cached_conn = None
        self._cached_conn_at = 0.0
        self._cached_env_key = None

    def _get_client_lock(self, loop: asyncio.AbstractEventLoop | None) -> asyncio.Lock:
        if self._http_client_lock is None or self._http_client_lock_loop is not loop:
            self._http_client_lock = asyncio.Lock()
            self._http_client_lock_loop = loop
        return self._http_client_lock

    async def aclose(self) -> None:
        """Close the persistent underlying HTTP client if open."""
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            loop = None

        async with self._get_client_lock(loop):
            old_client = self._http_client
            self._http_client = None
            self._http_client_loop = None
            if old_client is not None and not old_client.is_closed:
                await old_client.aclose()

    async def _get_http_client(self) -> httpx.AsyncClient:
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            loop = None

        if (
            self._http_client is not None
            and not self._http_client.is_closed
            and self._http_client_loop is loop
        ):
            return self._http_client

        async with self._get_client_lock(loop):
            if (
                self._http_client is None
                or self._http_client.is_closed
                or self._http_client_loop is not loop
            ):
                old_client = self._http_client
                self._http_client = None
                self._http_client_loop = None
                if old_client is not None and not old_client.is_closed:
                    try:
                        await old_client.aclose()
                    except Exception:
                        pass

                self._http_client = httpx.AsyncClient(
                    timeout=self.timeout,
                    trust_env=False,
                    follow_redirects=False,
                    limits=httpx.Limits(
                        max_keepalive_connections=8,
                        max_connections=16,
                        keepalive_expiry=30.0,
                    ),
                )
                self._http_client_loop = loop
            return self._http_client

    def resolve_timeout(
        self,
        method: str,
        endpoint: str,
        explicit_timeout: float | None = None,
    ) -> float:
        """Return tiered timeout based on explicit override or operation category."""
        if explicit_timeout is not None:
            return max(
                self.DEFAULT_WRITE_TIMEOUT + self.CLIENT_HEADROOM_SEC,
                float(explicit_timeout) + self.CLIENT_HEADROOM_SEC,
            )

        ep = endpoint.strip("/").lower().split("?", 1)[0]
        if ep in self._HEAVY_ENDPOINTS:
            return max(self.timeout, self.HEAVY_OPERATION_TIMEOUT) + self.CLIENT_HEADROOM_SEC
        if method.upper() == "GET":
            return min(self.timeout, self.FAST_READ_TIMEOUT)
        return max(self.timeout, self.DEFAULT_WRITE_TIMEOUT) + self.CLIENT_HEADROOM_SEC

    @staticmethod
    def _build_env_cache_key() -> tuple[str | None, str | None, str | None]:
        return (
            os.getenv("AUTOCAD_GATEWAY_URL"),
            os.getenv("AUTOCAD_GATEWAY_PORT"),
            os.getenv("AUTOCAD_GATEWAY_TOKEN"),
        )

    def _explicit_url_and_port(self) -> tuple[str | None, int | None]:
        if self._arg_base_url is not None or self._arg_port is not None:
            normalized_arg_url: tuple[str, int | None] | None = None
            if self._arg_base_url is not None:
                normalized_arg_url = _normalize_http_url(self._arg_base_url)
                if normalized_arg_url is None:
                    raise ValueError(
                        f"Invalid gateway base_url {self._arg_base_url!r}. "
                        "Expected an absolute loopback http:// or https:// URL."
                    )

            arg_port: int | None = None
            if self._arg_port is not None:
                arg_port = _valid_port(self._arg_port)
                if arg_port is None:
                    raise ValueError(
                        f"Invalid gateway port {self._arg_port!r}. "
                        "Expected an integer between 1 and 65535."
                    )

            if normalized_arg_url is not None and arg_port is not None:
                if normalized_arg_url[1] != arg_port:
                    raise ValueError(
                        f"Conflicting gateway configuration: port ({arg_port}) "
                        f"does not match base_url port ({normalized_arg_url[1]})."
                    )
                return normalized_arg_url
            if normalized_arg_url is not None:
                return normalized_arg_url
            assert arg_port is not None
            return f"http://127.0.0.1:{arg_port}/", arg_port

        raw_env_port = os.getenv("AUTOCAD_GATEWAY_PORT")
        raw_env_url = os.getenv("AUTOCAD_GATEWAY_URL")

        env_port: int | None = None
        if raw_env_port is not None and raw_env_port.strip():
            env_port = _valid_port(raw_env_port)
            if env_port is None:
                raise ValueError(
                    f"Invalid AUTOCAD_GATEWAY_PORT value {raw_env_port.strip()!r}. "
                    "Expected an integer between 1 and 65535."
                )

        normalized_env_url: tuple[str, int | None] | None = None
        if raw_env_url is not None and raw_env_url.strip():
            normalized_env_url = _normalize_http_url(raw_env_url)
            if normalized_env_url is None:
                raise ValueError(
                    f"Invalid AUTOCAD_GATEWAY_URL value {raw_env_url.strip()!r}. "
                    "Expected an absolute loopback http:// or https:// URL."
                )

        if env_port is not None and normalized_env_url is not None:
            if normalized_env_url[1] != env_port:
                raise ValueError(
                    f"Conflicting Gateway configuration: AUTOCAD_GATEWAY_PORT ({env_port}) "
                    f"does not match AUTOCAD_GATEWAY_URL port ({normalized_env_url[1]})."
                )
            return normalized_env_url

        if normalized_env_url is not None:
            return normalized_env_url

        if env_port is not None:
            return f"http://127.0.0.1:{env_port}/", env_port

        return None, None

    def _explicit_token(self) -> str | None:
        if self._arg_token is not None:
            if not _is_valid_token(self._arg_token):
                raise ValueError(
                    "Invalid gateway token. Token must contain only printable ASCII characters "
                    "(0x21-0x7E) without whitespace or control characters."
                )
            return self._arg_token
        env_tok = os.getenv("AUTOCAD_GATEWAY_TOKEN")
        if env_tok is not None and env_tok.strip():
            if not _is_valid_token(env_tok):
                raise ValueError(
                    "Invalid AUTOCAD_GATEWAY_TOKEN value. Token must contain only printable ASCII "
                    "characters (0x21-0x7E) without whitespace or control characters."
                )
            return env_tok
        return None

    @staticmethod
    def _build_env_cache_key() -> tuple[str, str, str, str]:
        return (
            os.getenv("AUTOCAD_GATEWAY_URL") or "",
            os.getenv("AUTOCAD_GATEWAY_PORT") or "",
            os.getenv("AUTOCAD_GATEWAY_TOKEN") or "",
            os.getenv("AUTOCAD_GATEWAY_INSTANCE_DIR") or "",
        )

    def _get_discovery_lock(self) -> asyncio.Lock:
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            loop = None

        if self._discovery_lock is None or self._discovery_lock_loop is not loop:
            self._discovery_lock = asyncio.Lock()
            self._discovery_lock_loop = loop
        return self._discovery_lock

    def _resolve_connection(self, force_refresh: bool = False) -> tuple[str, str]:
        now = time.monotonic()
        env_key = self._build_env_cache_key()
        if (
            not force_refresh
            and self._cached_conn is not None
            and self._cached_env_key == env_key
            and (now - self._cached_conn_at) < self.DISCOVERY_CACHE_TTL_SEC
        ):
            return self._cached_conn

        url, target_port = self._explicit_url_and_port()
        token = self._explicit_token()

        if url is None or token is None:
            live = discover_live_instance(
                self.instance_dir,
                target_port=target_port,
                dead_pid_cache=self._dead_pid_cache,
            )
            if url is None:
                if live is None:
                    self._cached_conn = None
                    self._cached_conn_at = 0.0
                    self._cached_env_key = None
                    self.base_url = ""
                    self.token = ""
                    return "", ""
                url = f"http://127.0.0.1:{live['port']}/"
            if token is None:
                token = str(live["token"]) if live else ""

        self._cached_conn = (url, token)
        self._cached_conn_at = time.monotonic()
        self._cached_env_key = env_key
        self.base_url = url
        self.token = token
        return url, token

    async def _resolve_connection_async(self, force_refresh: bool = False) -> tuple[str, str]:
        now = time.monotonic()
        env_key = self._build_env_cache_key()
        if (
            not force_refresh
            and self._cached_conn is not None
            and self._cached_env_key == env_key
            and (now - self._cached_conn_at) < self.DISCOVERY_CACHE_TTL_SEC
        ):
            return self._cached_conn

        async with self._get_discovery_lock():
            now = time.monotonic()
            env_key = self._build_env_cache_key()
            if (
                not force_refresh
                and self._cached_conn is not None
                and self._cached_env_key == env_key
                and (now - self._cached_conn_at) < self.DISCOVERY_CACHE_TTL_SEC
            ):
                return self._cached_conn

            url, target_port = self._explicit_url_and_port()
            token = self._explicit_token()

            if url is None or token is None:
                live = await asyncio.to_thread(
                    discover_live_instance,
                    self.instance_dir,
                    target_port=target_port,
                    dead_pid_cache=self._dead_pid_cache,
                )
                if url is None:
                    if live is None:
                        self._cached_conn = None
                        self._cached_conn_at = 0.0
                        self._cached_env_key = None
                        self.base_url = ""
                        self.token = ""
                        return "", ""
                    url = f"http://127.0.0.1:{live['port']}/"
                if token is None:
                    token = str(live["token"]) if live else ""

            self._cached_conn = (url, token)
            self._cached_conn_at = time.monotonic()
            self._cached_env_key = env_key
            self.base_url = url
            self.token = token
            return url, token

    def _headers(self, token: str | None = None, include_content_type: bool = True) -> dict[str, str]:
        resolved_token = self.token if token is None else token
        headers: dict[str, str] = {}
        if include_content_type:
            headers["Content-Type"] = "application/json"
        if resolved_token:
            if not _is_valid_token(resolved_token):
                raise ValueError(
                    "Invalid gateway token. Token must contain only printable ASCII characters "
                    "(0x21-0x7E) without whitespace or control characters."
                )
            headers[TOKEN_HEADER] = resolved_token
        return headers

    @staticmethod
    def _is_stale_keepalive_disconnect(ex: httpx.RemoteProtocolError) -> bool:
        """Return True when the peer closed an idle keep-alive socket before accepting the request."""
        return "server disconnected without sending a response" in str(ex).lower()

    async def _request(
        self,
        method: str,
        endpoint: str,
        json_body: dict[str, Any] | None = None,
        timeout: float | None = None,
    ) -> tuple[bool, int | None, str, str]:
        is_post = method.upper() == "POST"
        effective_timeout = self.resolve_timeout(method, endpoint, timeout)
        max_attempts = 2
        base_url = self.base_url

        for attempt in range(max_attempts):
            force_refresh = attempt > 0
            try:
                base_url, token = await self._resolve_connection_async(force_refresh=force_refresh)
                if not base_url:
                    return False, None, "no_live_instance", "no_live_instance"
                headers = self._headers(token, include_content_type=is_post)
            except ValueError as ex:
                self.invalidate_discovery_cache()
                return False, None, self._error_envelope("config_error", str(ex)), "config_error"
            url = base_url + endpoint.lstrip("/")
            client = await self._get_http_client()

            try:
                request_kwargs: dict[str, Any] = {"headers": headers, "timeout": effective_timeout}
                if is_post:
                    request_kwargs["json"] = json_body

                async with client.stream(method.upper(), url, **request_kwargs) as res:
                    if res.status_code in (401, 403):
                        self.invalidate_discovery_cache()
                        if not is_post and attempt + 1 < max_attempts:
                            continue

                    content_length_raw = res.headers.get("content-length")
                    if content_length_raw is not None:
                        try:
                            if int(content_length_raw.strip()) > MAX_RESPONSE_BYTES:
                                return False, None, "response_too_large", base_url
                        except ValueError:
                            pass

                    chunks = bytearray()
                    async for chunk in res.aiter_bytes():
                        if len(chunks) + len(chunk) > MAX_RESPONSE_BYTES:
                            return False, None, "response_too_large", base_url
                        chunks.extend(chunk)

                    encoding = res.encoding or "utf-8"
                    try:
                        text = chunks.decode(encoding, errors="replace")
                    except LookupError:
                        text = chunks.decode("utf-8", errors="replace")

                    return True, res.status_code, text, base_url
            except httpx.ConnectError:
                self.invalidate_discovery_cache()
                if not is_post and attempt + 1 < max_attempts:
                    continue
                return False, None, "connect_error", base_url
            except httpx.RemoteProtocolError as ex:
                self.invalidate_discovery_cache()
                can_retry = attempt + 1 < max_attempts and not is_post
                if can_retry:
                    continue
                return False, None, str(ex) or type(ex).__name__, base_url
            except httpx.TimeoutException:
                if not is_post:
                    self.invalidate_discovery_cache()
                return (
                    False,
                    None,
                    f"{self._TIMEOUT_SENTINEL_PREFIX}Gateway request timed out after {effective_timeout:g}s.",
                    base_url,
                )
            except httpx.HTTPError as ex:
                return False, None, str(ex) or type(ex).__name__, base_url

        return False, None, "connect_error", base_url

    @staticmethod
    def _error_envelope(
        code: str,
        message: str,
        detail: str | None = None,
        hint: str | None = None,
    ) -> str:
        err: dict[str, Any] = {"code": code, "message": message}
        if detail:
            err["detail"] = detail
        if hint:
            err["hint"] = hint
        return json.dumps({"status": "error", "ok": False, "message": message, "error": err})

    @staticmethod
    def _is_error_envelope(payload: dict[str, Any]) -> bool:
        if payload.get("ok") is False:
            return True
        status_val = payload.get("status")
        return isinstance(status_val, str) and status_val.lower() in ("error", "partial_error")

    def _normalize_response(self, endpoint: str, status_code: int | None, text: str) -> str:
        if status_code is not None and status_code >= 400:
            if text and text.strip():
                try:
                    parsed = json.loads(text)
                    if isinstance(parsed, dict) and self._is_error_envelope(parsed):
                        return text
                except json.JSONDecodeError:
                    pass
            clipped = text if len(text) <= 4096 else text[:4096]
            return self._error_envelope(
                "http_error",
                f"Gateway error ({status_code}) on {endpoint}.",
                detail=clipped if clipped.strip() else f"status={status_code}",
            )

        if text and text.strip():
            return text
        return self._error_envelope("http_error", f"Gateway returned HTTP {status_code}.", detail=f"status={status_code}")

    async def get_context(self, endpoint: str) -> str:
        """Query a Gateway GET endpoint (for example, 'context/layers' or '_ping')."""
        ok, status_code, text, base_url = await self._request("GET", endpoint)
        if not ok:
            if base_url == "config_error":
                return text
            if text == "no_live_instance":
                return self._error_envelope(
                    "gateway_unreachable",
                    "No live AutoCAD Gateway instance discovered. Start AutoCAD and run AI_START_SERVER, or set AUTOCAD_GATEWAY_URL / AUTOCAD_GATEWAY_PORT explicitly.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry ping_gateway.",
                )
            if text == "connect_error":
                return self._error_envelope(
                    "gateway_unreachable",
                    f"Could not connect to AutoCAD Gateway at {base_url}. Ensure AutoCAD is open and AI_START_SERVER has been started.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry ping_gateway.",
                )
            if text.startswith(self._TIMEOUT_SENTINEL_PREFIX):
                return self._error_envelope(
                    "timeout",
                    text[len(self._TIMEOUT_SENTINEL_PREFIX) :],
                )
            if text == "response_too_large":
                return self._error_envelope(
                    "response_too_large",
                    f"Gateway response exceeded maximum allowed size of {MAX_RESPONSE_BYTES} bytes.",
                )
            return self._error_envelope("gateway_error", f"Gateway communication error: {text}")

        return self._normalize_response(endpoint, status_code, text)

    async def execute_command(self, command: str) -> str:
        """Send a command or AutoLISP macro to AutoCAD via POST /execute."""
        ok, status_code, text, base_url = await self._request("POST", "execute", {"command": command})
        if not ok:
            if base_url == "config_error":
                return text
            if text == "no_live_instance":
                return self._error_envelope(
                    "gateway_unreachable",
                    "No live AutoCAD Gateway instance discovered. Start AutoCAD and run AI_START_SERVER, or set AUTOCAD_GATEWAY_URL / AUTOCAD_GATEWAY_PORT explicitly.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry.",
                )
            if text == "connect_error":
                return self._error_envelope(
                    "gateway_unreachable",
                    f"Connection failed to AutoCAD Gateway at {base_url}. Ensure AutoCAD is open and AI_START_SERVER is active.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry.",
                )
            if text.startswith(self._TIMEOUT_SENTINEL_PREFIX):
                return self._error_envelope(
                    "timeout",
                    text[len(self._TIMEOUT_SENTINEL_PREFIX) :],
                )
            if text == "response_too_large":
                return self._error_envelope(
                    "response_too_large",
                    f"Gateway response exceeded maximum allowed size of {MAX_RESPONSE_BYTES} bytes.",
                )
            return self._error_envelope("gateway_error", f"Error executing AutoCAD command: {text}")

        if status_code is not None and 200 <= status_code < 300:
            if not text or not text.strip():
                return self._error_envelope(
                    "http_error",
                    f"Gateway returned HTTP {status_code}.",
                    detail=f"status={status_code}",
                )
            try:
                parsed = json.loads(text)
            except json.JSONDecodeError:
                clipped = text if len(text) <= 4096 else text[:4096]
                return self._error_envelope(
                    "gateway_error",
                    "Gateway returned a malformed JSON response on execute.",
                    detail=clipped,
                )
            if not isinstance(parsed, dict):
                clipped = text if len(text) <= 4096 else text[:4096]
                return self._error_envelope(
                    "gateway_error",
                    "Gateway returned a non-object JSON response on execute.",
                    detail=clipped,
                )
            if self._is_error_envelope(parsed):
                return text
            parsed.setdefault("status", "success")
            parsed.setdefault("ok", True)
            parsed["message"] = "Success: Command enqueued in AutoCAD."
            return json.dumps(parsed)

        return self._normalize_response("execute", status_code, text)

    async def post_json(
        self,
        endpoint: str,
        data: dict[str, Any],
        timeout: float | None = None,
    ) -> str:
        """Send a JSON POST request to a Gateway endpoint."""
        ok, status_code, text, base_url = await self._request("POST", endpoint, data, timeout=timeout)
        if not ok:
            if base_url == "config_error":
                return text
            if text == "no_live_instance":
                return self._error_envelope(
                    "gateway_unreachable",
                    "No live AutoCAD Gateway instance discovered. Start AutoCAD and run AI_START_SERVER, or set AUTOCAD_GATEWAY_URL / AUTOCAD_GATEWAY_PORT explicitly.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry.",
                )
            if text == "connect_error":
                return self._error_envelope(
                    "gateway_unreachable",
                    f"Could not connect to AutoCAD Gateway at {base_url}.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry.",
                )
            if text.startswith(self._TIMEOUT_SENTINEL_PREFIX):
                return self._error_envelope(
                    "timeout",
                    text[len(self._TIMEOUT_SENTINEL_PREFIX) :],
                )
            if text == "response_too_large":
                return self._error_envelope(
                    "response_too_large",
                    f"Gateway response exceeded maximum allowed size of {MAX_RESPONSE_BYTES} bytes.",
                )
            return self._error_envelope("gateway_error", f"Request to {endpoint} failed: {text}")

        return self._normalize_response(endpoint, status_code, text)

    async def ping(self) -> str:
        """Check Gateway connectivity and active session status via GET /_ping."""
        return await self.get_context("_ping")
