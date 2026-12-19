"""Asynchronous HTTP client for AutoCAD AI Gateway with live instance auto-discovery."""

from __future__ import annotations

import asyncio
import ctypes
from datetime import datetime, timezone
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
STILL_ACTIVE = 259
WAIT_TIMEOUT = 0x00000102
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
PROCESS_SYNCHRONIZE = 0x00100000

if sys.platform == "win32":
    from ctypes import wintypes

    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    _kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    _kernel32.OpenProcess.restype = wintypes.HANDLE
    _kernel32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
    _kernel32.GetExitCodeProcess.restype = wintypes.BOOL
    _kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    _kernel32.WaitForSingleObject.restype = wintypes.DWORD
    _kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    _kernel32.CloseHandle.restype = wintypes.BOOL
else:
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


def _parse_started_utc(raw: Any, fallback_mtime: float) -> datetime:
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
            pass
    return datetime.fromtimestamp(fallback_mtime, tz=timezone.utc)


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


def _is_valid_token(value: Any) -> bool:
    return (
        isinstance(value, str)
        and len(value) > 0
        and all(0x21 <= ord(ch) <= 0x7E for ch in value)
    )


def _is_reparse_point(path: Path) -> bool:
    try:
        if path.is_symlink():
            return True
        st = os.lstat(path)
        attrs = getattr(st, "st_file_attributes", 0)
        reparse_flag = getattr(stat_mod, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
        return bool(attrs & reparse_flag)
    except OSError:
        return True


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
    if parsed.scheme.lower() not in ("http", "https") or not parsed.netloc:
        return None
    if parsed.params or parsed.query or parsed.fragment or parsed.username or parsed.password:
        return None
    if host not in ("127.0.0.1", "localhost", "::1"):
        return None
    if port is None:
        port = 443 if parsed.scheme.lower() == "https" else 80
    elif not (1 <= port <= 65535):
        return None
    return candidate.rstrip("/") + "/", port


def discover_live_instance(
    instance_dir: str | Path | None = None,
    pid_alive_fn: Any = None,
    target_port: int | None = None,
) -> dict[str, Any] | None:
    """Return the newest valid live Gateway instance descriptor (optionally filtered by port)."""
    directory = Path(instance_dir) if instance_dir is not None else get_instance_directory()
    try:
        if not directory.exists() or not directory.is_dir() or _is_reparse_point(directory):
            return None
        entries = list(directory.glob("*.json"))
    except OSError:
        return None

    probe = pid_alive_fn or is_pid_alive
    candidates: list[tuple[datetime, dict[str, Any]]] = []

    for path in entries:
        if not (path.stem.isascii() and path.stem.isdigit()) or _is_reparse_point(path):
            continue
        pid = int(path.stem)
        if not probe(pid):
            continue

        try:
            stat_res = os.lstat(path)
            if stat_res.st_size > MAX_DESCRIPTOR_BYTES:
                continue
            with path.open("r", encoding="utf-8") as fh:
                raw_text = fh.read(MAX_DESCRIPTOR_BYTES + 1)
            if len(raw_text.encode("utf-8")) > MAX_DESCRIPTOR_BYTES:
                continue
            data = json.loads(raw_text)
        except (OSError, UnicodeDecodeError, json.JSONDecodeError):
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

        started = _parse_started_utc(data.get("started_utc"), stat_res.st_mtime)
        candidates.append((started, data))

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
    DISCOVERY_CACHE_TTL_SEC = 2.0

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
            "documents/purge-audit",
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
        self._cached_env_key: tuple[str | None, str | None, str | None] | None = None
        self._http_client: httpx.AsyncClient | None = None
        self._http_client_loop: Any = None

        resolved_url, resolved_token = self._resolve_connection(force_refresh=True)
        self.base_url = resolved_url
        self.token = resolved_token

    def invalidate_discovery_cache(self) -> None:
        """Clear cached Gateway endpoint and token so the next request re-discovers."""
        self._cached_conn = None
        self._cached_conn_at = 0.0
        self._cached_env_key = None

    async def aclose(self) -> None:
        """Close the persistent underlying HTTP client if open."""
        if self._http_client is not None and not self._http_client.is_closed:
            await self._http_client.aclose()
        self._http_client = None
        self._http_client_loop = None

    async def _get_http_client(self) -> httpx.AsyncClient:
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            loop = None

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
            return float(explicit_timeout)

        ep = endpoint.strip("/").lower().split("?", 1)[0]
        if ep in self._HEAVY_ENDPOINTS:
            return max(self.timeout, self.HEAVY_OPERATION_TIMEOUT)
        if method.upper() == "GET":
            return min(self.timeout, self.FAST_READ_TIMEOUT)
        return self.timeout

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
            live = discover_live_instance(self.instance_dir, target_port=target_port)
            if url is None:
                url = f"http://127.0.0.1:{live['port']}/" if live else f"http://127.0.0.1:{DEFAULT_PORT}/"
            if token is None:
                token = str(live["token"]) if live else ""

        self._cached_conn = (url, token)
        self._cached_conn_at = now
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

    async def _request(
        self,
        method: str,
        endpoint: str,
        json_body: dict[str, Any] | None = None,
        timeout: float | None = None,
    ) -> tuple[bool, int | None, str, str]:
        is_post = method.upper() == "POST"
        effective_timeout = self.resolve_timeout(method, endpoint, timeout)
        max_attempts = 1 if is_post else 2
        base_url = self.base_url

        for attempt in range(max_attempts):
            force_refresh = attempt > 0
            try:
                base_url, token = self._resolve_connection(force_refresh=force_refresh)
                headers = self._headers(token, include_content_type=is_post)
            except ValueError as ex:
                self.invalidate_discovery_cache()
                return False, None, self._error_envelope("config_error", str(ex)), "config_error"

            url = base_url + endpoint.lstrip("/")
            client = await self._get_http_client()

            try:
                if is_post:
                    res = await client.post(url, headers=headers, json=json_body, timeout=effective_timeout)
                else:
                    res = await client.get(url, headers=headers, timeout=effective_timeout)

                if res.status_code in (401, 403):
                    self.invalidate_discovery_cache()
                    if not is_post and attempt + 1 < max_attempts:
                        continue

                return True, res.status_code, res.text, base_url
            except httpx.ConnectError:
                self.invalidate_discovery_cache()
                if not is_post and attempt + 1 < max_attempts:
                    continue
                return False, None, "connect_error", base_url
            except httpx.RemoteProtocolError as ex:
                self.invalidate_discovery_cache()
                if not is_post and attempt + 1 < max_attempts:
                    continue
                return False, None, str(ex) or type(ex).__name__, base_url
            except httpx.TimeoutException:
                if not is_post:
                    self.invalidate_discovery_cache()
                return False, None, f"Gateway request timed out after {effective_timeout:g}s.", base_url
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

    def _normalize_response(self, endpoint: str, status_code: int | None, text: str) -> str:
        if status_code is not None and status_code >= 400:
            if text:
                try:
                    parsed = json.loads(text)
                    if isinstance(parsed, dict):
                        return text
                except json.JSONDecodeError:
                    pass
            clipped = text if len(text) <= 4096 else text[:4096]
            return self._error_envelope(
                "http_error",
                f"Gateway error ({status_code}) on {endpoint}.",
                detail=clipped or f"status={status_code}",
            )

        if text:
            return text
        return self._error_envelope("http_error", f"Gateway returned HTTP {status_code}.", detail=f"status={status_code}")

    async def get_context(self, endpoint: str) -> str:
        """Query a Gateway GET endpoint (for example, 'context/layers' or '_ping')."""
        ok, status_code, text, base_url = await self._request("GET", endpoint)
        if not ok:
            if base_url == "config_error":
                return text
            if text == "connect_error":
                return self._error_envelope(
                    "gateway_unreachable",
                    f"Could not connect to AutoCAD Gateway at {base_url}. Ensure AutoCAD is open and AI_START_SERVER has been started.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry ping_gateway.",
                )
            return self._error_envelope("gateway_error", f"Gateway communication error: {text}")

        return self._normalize_response(endpoint, status_code, text)

    async def execute_command(self, command: str) -> str:
        """Send a command or AutoLISP macro to AutoCAD via POST /execute."""
        ok, status_code, text, base_url = await self._request("POST", "execute", {"command": command})
        if not ok:
            if base_url == "config_error":
                return text
            if text == "connect_error":
                return self._error_envelope(
                    "gateway_unreachable",
                    f"Connection failed to AutoCAD Gateway at {base_url}. Ensure AutoCAD is open and AI_START_SERVER is active.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry.",
                )
            return self._error_envelope("gateway_error", f"Error executing AutoCAD command: {text}")

        if status_code is not None and 200 <= status_code < 300:
            if text:
                try:
                    parsed = json.loads(text)
                    if isinstance(parsed, dict):
                        status_val = parsed.get("status")
                        is_err = parsed.get("ok") is False or (
                            isinstance(status_val, str) and status_val.lower() == "error"
                        )
                        if is_err:
                            return text
                        parsed.setdefault("status", "success")
                        parsed.setdefault("ok", True)
                        parsed["message"] = "Success: Command enqueued in AutoCAD."
                        return json.dumps(parsed)
                except json.JSONDecodeError:
                    pass
            return json.dumps({"status": "success", "ok": True, "message": "Success: Command enqueued in AutoCAD."})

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
            if text == "connect_error":
                return self._error_envelope(
                    "gateway_unreachable",
                    f"Could not connect to AutoCAD Gateway at {base_url}.",
                    hint="Start AutoCAD and run AI_START_SERVER, then retry.",
                )
            return self._error_envelope("gateway_error", f"Request to {endpoint} failed: {text}")

        return self._normalize_response(endpoint, status_code, text)

    async def ping(self) -> str:
        """Check Gateway connectivity and active session status via GET /_ping."""
        return await self.get_context("_ping")
