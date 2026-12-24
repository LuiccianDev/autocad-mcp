<#
.SYNOPSIS
    Builds the AutoCAD MCP .NET 10 solution (Gateway + MCP Server + Contracts + Tests).
.DESCRIPTION
    Compiles AutoCAD_Integration.slnx in Release (default) or Debug configuration,
    with optional --no-restore and automated offline test execution.
.PARAMETER Configuration
    MSBuild configuration ('Release' or 'Debug'). Defaults to 'Release'.
.PARAMETER NoRestore
    Pass --no-restore to dotnet build for faster incremental rebuilds.
.PARAMETER Test
    Run AutoCAD.Gateway.Tests after a successful build.
#>

[CmdletBinding()]
param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",

    [switch]$NoRestore,

    [switch]$Test
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "lib\ScriptCommon.psm1") -Force

$repoRoot = Resolve-RepoRoot -StartPath $PSScriptRoot
$solutionPath = Join-Path $repoRoot "AutoCAD_Integration.slnx"

if (-not (Test-Path -LiteralPath $solutionPath -PathType Leaf)) {
    throw "Solution file not found: '$solutionPath'."
}

$null = Assert-CommandAvailable -Name "dotnet"

Write-Host "=======================================================" -ForegroundColor Cyan
Write-Host "  Building AutoCAD MCP Solution ($Configuration)" -ForegroundColor Cyan
Write-Host "=======================================================" -ForegroundColor Cyan

$buildArgs = @("build", $solutionPath, "-c", $Configuration)
if ($NoRestore) {
    $buildArgs += "--no-restore"
}

Invoke-CheckedNative -Command "dotnet" -Arguments $buildArgs -ErrorMessage "dotnet build failed. Close AutoCAD 2027 if plugin DLLs are locked"

Write-Host "[OK] Build completed successfully." -ForegroundColor Green
Write-Host "  -> Gateway DLL : AutoCAD.Gateway\bin\$Configuration\net10.0-windows\AutoCAD.Gateway.dll" -ForegroundColor DarkGray
Write-Host "  -> MCP Server  : AutoCAD.McpServer\bin\$Configuration\net10.0\AutoCAD.McpServer.dll" -ForegroundColor DarkGray

if ($Test) {
    $testsProject = Join-Path $repoRoot "AutoCAD.Gateway.Tests\AutoCAD.Gateway.Tests.csproj"
    Write-Host "Running AutoCAD.Gateway.Tests ($Configuration)..." -ForegroundColor Yellow
    Invoke-CheckedNative -Command "dotnet" -Arguments @("run", "--project", $testsProject, "-c", $Configuration, "--no-build") -ErrorMessage "AutoCAD.Gateway.Tests failed"
}
