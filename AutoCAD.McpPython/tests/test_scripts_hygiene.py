"""Static security/hygiene and optional functional tests for repository scripts."""

from __future__ import annotations

import re
import shutil
import subprocess
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPTS_DIR = REPO_ROOT / "scripts"
EXAMPLE_SCRIPTS_DIR = REPO_ROOT / "examples" / "scripts"
TROUBLESHOOTING_MD = REPO_ROOT / "docs" / "TROUBLESHOOTING.md"
SECURITY_MD = REPO_ROOT / "SECURITY.md"

CORE_PS_SCRIPTS = (
    "build.ps1",
    "build-python-dist.ps1",
    "bump-version.ps1",
    "generate-release-notes.ps1",
    "install-bundle.ps1",
    "set-gateway-token.ps1",
    "start-mcp.ps1",
)

FORBIDDEN_TOKENS = (
    "autocad-gateway-token-2027",
    "luiccian-autocad-token-2027",
)


def _all_ps_files() -> list[Path]:
    files = list(SCRIPTS_DIR.rglob("*.ps1")) + list(SCRIPTS_DIR.rglob("*.psm1"))
    files += list(EXAMPLE_SCRIPTS_DIR.rglob("*.ps1"))
    return sorted(files)


def test_powershell_scripts_enforce_strict_mode_and_safe_token_params() -> None:
    for path in _all_ps_files():
        text = path.read_text(encoding="utf-8")
        assert "Set-StrictMode -Version Latest" in text, f"Missing Set-StrictMode in {path}"
        if path.suffix == ".ps1":
            assert '$ErrorActionPreference = "Stop"' in text, f"Missing ErrorActionPreference=Stop in {path}"
            assert not re.search(r"\[string\]\s*\$(?:Gateway)?Token\b", text, re.IGNORECASE), (
                f"Plaintext [string] token parameter found in {path}"
            )
        for bad_tok in FORBIDDEN_TOKENS:
            assert bad_tok not in text, f"Hardcoded token '{bad_tok}' found in {path}"


def test_core_scripts_import_shared_module_and_avoid_stale_flags() -> None:
    for name in CORE_PS_SCRIPTS:
        path = SCRIPTS_DIR / name
        assert path.is_file(), f"Missing core script: {path}"
        text = path.read_text(encoding="utf-8")
        assert r"lib\ScriptCommon.psm1" in text, f"{name} must import scripts/lib/ScriptCommon.psm1"

    build_py = (SCRIPTS_DIR / "build-python-dist.ps1").read_text(encoding="utf-8")
    assert "Invoke-CheckedNative" in build_py, "build-python-dist.ps1 must check native exit codes"
    assert '"$DistDir/*"' not in build_py, "build-python-dist.ps1 must pass explicit artifact paths"

    build_dotnet = (SCRIPTS_DIR / "build.ps1").read_text(encoding="utf-8")
    assert "Invoke-CheckedNative" in build_dotnet, "build.ps1 must check dotnet exit code"
    assert "Compilando Solución" not in build_dotnet, "build.ps1 must use technical English"

    install_ps = (SCRIPTS_DIR / "install-bundle.ps1").read_text(encoding="utf-8")
    assert "Assert-NoReparsePointsTopDown" in install_ps
    assert 'else { "2.5.0.0" }' not in install_ps

    gen_notes = (SCRIPTS_DIR / "generate-release-notes.ps1").read_text(encoding="utf-8")
    assert "89 typed MCP tools" not in gen_notes

    token_ps = (SCRIPTS_DIR / "set-gateway-token.ps1").read_text(encoding="utf-8")
    assert "[NullString]::Value" in token_ps, "set-gateway-token.ps1 must use [NullString]::Value to delete HKCU env var"
    assert 'SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", $null,' not in token_ps

    for doc_path in (TROUBLESHOOTING_MD, SECURITY_MD):
        doc_text = doc_path.read_text(encoding="utf-8")
        assert "-GenerateNew" not in doc_text, f"Obsolete flag -GenerateNew found in {doc_path}"
        assert "-UpdateExampleConfigs" not in doc_text, f"Obsolete flag -UpdateExampleConfigs found in {doc_path}"


def test_diagnostic_shell_script_hardening() -> None:
    sh_path = EXAMPLE_SCRIPTS_DIR / "test_gateway.sh"
    text = sh_path.read_text(encoding="utf-8")
    assert "set -euo pipefail" in text
    assert "--noproxy" in text
    assert "--config -" in text
    assert "--max-time" in text
    for bad_tok in FORBIDDEN_TOKENS:
        assert bad_tok not in text
    assert "Diagnóstico de Conexión" not in text
    assert "/context/info" in text
    assert "/context/drawing" not in text

    ps_text = (EXAMPLE_SCRIPTS_DIR / "test_gateway.ps1").read_text(encoding="utf-8")
    assert "/context/info" in ps_text
    assert "/context/drawing" not in ps_text


def _find_pwsh() -> str | None:
    return shutil.which("pwsh")


@pytest.mark.skipif(shutil.which("pwsh") is None, reason="pwsh is not installed")
def test_powershell_ast_parse_and_safe_functional_smoke(tmp_path: Path) -> None:
    pwsh = _find_pwsh()
    assert pwsh is not None

    # 1. Strict AST parsing across all .ps1 and .psm1 files
    file_list = ",".join(f"'{p}'" for p in _all_ps_files())
    ast_cmd = (
        f"@({file_list}) | ForEach-Object {{ "
        "$e = $null; "
        "[System.Management.Automation.Language.Parser]::ParseFile($_, [ref]$null, [ref]$e) | Out-Null; "
        "if ($e) { throw ($_.ToString() + ': ' + ($e | Out-String)) } }"
    )
    res_ast = subprocess.run([pwsh, "-NoProfile", "-Command", ast_cmd], capture_output=True, text=True, timeout=30)
    assert res_ast.returncode == 0, f"AST parse failed:\n{res_ast.stderr}\n{res_ast.stdout}"

    # 2. bump-version.ps1 -DryRun works from an unrelated working directory
    res_bump = subprocess.run(
        [pwsh, "-NoProfile", "-File", str(SCRIPTS_DIR / "bump-version.ps1"), "-NewVersion", "3.0.0", "-DryRun"],
        cwd=str(tmp_path),
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert res_bump.returncode == 0, f"bump-version -DryRun failed:\n{res_bump.stderr}\n{res_bump.stdout}"
    assert "Dry run complete" in res_bump.stdout

    # 3. generate-release-notes.ps1 validates SemVer and outputs UTF-8 without BOM
    out_notes = tmp_path / "release_body.md"
    res_notes = subprocess.run(
        [
            pwsh,
            "-NoProfile",
            "-File",
            str(SCRIPTS_DIR / "generate-release-notes.ps1"),
            "-Version",
            "3.0.0",
            "-Tag",
            "v3.0.0",
            "-OutputPath",
            str(out_notes),
        ],
        cwd=str(tmp_path),
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert res_notes.returncode == 0, f"generate-release-notes failed:\n{res_notes.stderr}\n{res_notes.stdout}"
    raw_bytes = out_notes.read_bytes()
    assert not raw_bytes.startswith(b"\xef\xbb\xbf"), "release_body.md must be UTF-8 without BOM"
    assert "Version 3.0.0" in raw_bytes.decode("utf-8")

    # 4. install-bundle.ps1 -NoBuild -> -Verify -> -Uninstall in isolated temp dir
    bundle_dir = tmp_path / "AutoCAD.Gateway.bundle"
    gateway_dll = REPO_ROOT / "AutoCAD.Gateway" / "bin" / "Release" / "net10.0-windows" / "AutoCAD.Gateway.dll"
    if gateway_dll.is_file():
        for extra_args in (
            ["-NoBuild", "-OutputDir", str(bundle_dir)],
            ["-Verify", "-OutputDir", str(bundle_dir)],
            ["-Uninstall", "-OutputDir", str(bundle_dir)],
        ):
            proc = subprocess.run(
                [pwsh, "-NoProfile", "-File", str(SCRIPTS_DIR / "install-bundle.ps1"), *extra_args],
                cwd=str(tmp_path),
                capture_output=True,
                text=True,
                timeout=30,
            )
            assert proc.returncode == 0, (
                f"install-bundle.ps1 {extra_args} failed:\n{proc.stderr}\n{proc.stdout}"
            )
        assert not bundle_dir.exists()
