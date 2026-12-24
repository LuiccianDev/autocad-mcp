<#
.SYNOPSIS
    Builds and validates Python distribution packages (sdist and wheel) for PyPI.
.DESCRIPTION
    Cleans AutoCAD.McpPython/dist safely, builds wheel and sdist with uv, and runs
    twine check against the explicit generated artifact paths with strict exit-code checking.
.PARAMETER Offline
    Pass --offline to uv build and uv run (requires pre-cached dependencies).
.PARAMETER SkipLint
    Skip running ruff check before building distributions.
#>

[CmdletBinding()]
param(
    [switch]$Offline,

    [switch]$SkipLint
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "lib\ScriptCommon.psm1") -Force

$repoRoot = Resolve-RepoRoot -StartPath $PSScriptRoot
$projectDir = Join-Path $repoRoot "AutoCAD.McpPython"
$distDir = Join-Path $projectDir "dist"

if (-not (Test-Path -LiteralPath $projectDir -PathType Container)) {
    throw "Python project directory not found: '$projectDir'."
}

$null = Assert-CommandAvailable -Name "uv"

if (-not $SkipLint) {
    Write-Host "==> Running Ruff core and security checks..." -ForegroundColor Cyan
    $lintArgs = @("run", "--directory", $projectDir, "--frozen", "--all-extras")
    if ($Offline) {
        $lintArgs += "--offline"
    }
    $lintArgs += @("ruff", "check", ".")
    Invoke-CheckedNative -Command "uv" -Arguments $lintArgs -ErrorMessage "Ruff lint check failed"
}

Assert-NoReparsePointsTopDown -Path $distDir
Write-Host "==> Cleaning old distribution artifacts..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $distDir) {
    Remove-Item -LiteralPath $distDir -Recurse -Force
}

Write-Host "==> Building Python distributions with uv..." -ForegroundColor Cyan
$buildArgs = @("build", "--directory", $projectDir)
if ($Offline) {
    $buildArgs += "--offline"
}
Invoke-CheckedNative -Command "uv" -Arguments $buildArgs -ErrorMessage "uv build failed"

$artifacts = @(Get-ChildItem -LiteralPath $distDir -File | Where-Object {
    $_.Extension -eq ".whl" -or $_.Name.EndsWith(".tar.gz", [System.StringComparison]::OrdinalIgnoreCase)
} | Sort-Object Name)

if ($artifacts.Count -eq 0) {
    throw "No .whl or .tar.gz artifacts were produced in '$distDir'."
}

Write-Host "==> Running twine check on $($artifacts.Count) artifact(s)..." -ForegroundColor Cyan
$twineArgs = @("run", "--directory", $projectDir, "--frozen", "--all-extras")
if ($Offline) {
    $twineArgs += "--offline"
}
$twineArgs += @("twine", "check")
$twineArgs += ($artifacts | ForEach-Object { $_.FullName })
Invoke-CheckedNative -Command "uv" -Arguments $twineArgs -ErrorMessage "twine check failed"

Write-Host "==> Package build and validation completed successfully." -ForegroundColor Green
