<#
.SYNOPSIS
    Starts AutoCAD MCP Server (.NET 10) over STDIO transport.
.DESCRIPTION
    Launches AutoCAD.McpServer.dll or AutoCAD.McpServer.exe in Release mode without writing
    diagnostics to stdout (preserving JSON-RPC framing). Leaves AUTOCAD_GATEWAY_TOKEN unset
    by default so the server discovers the active AutoCAD Gateway session descriptor automatically.
.PARAMETER GatewayToken
    Optional explicit token supplied as a [SecureString] (never plaintext CLI string).
.PARAMETER ToolMode
    Optional MCP tool exposure mode ('granular', 'compound', or 'core').
.PARAMETER OutputFormat
    Optional MCP output format ('compact' or 'json').
.PARAMETER UseExecutable
    Launch AutoCAD.McpServer.exe directly when present instead of 'dotnet AutoCAD.McpServer.dll'.
#>

[CmdletBinding()]
param(
    [SecureString]$GatewayToken,

    [ValidateSet("granular", "compound", "core")]
    [string]$ToolMode,

    [ValidateSet("compact", "json")]
    [string]$OutputFormat,

    [switch]$UseExecutable
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "lib\ScriptCommon.psm1") -Force

$repoRoot = Resolve-RepoRoot -StartPath $PSScriptRoot
$releaseDir = Join-Path $repoRoot "AutoCAD.McpServer\bin\Release\net10.0"
$dllPath = Join-Path $releaseDir "AutoCAD.McpServer.dll"
$exePath = Join-Path $releaseDir "AutoCAD.McpServer.exe"

if ($null -ne $GatewayToken -and $GatewayToken.Length -gt 0) {
    $plain = $null
    try {
        $plain = ConvertFrom-SecureToken -SecureToken $GatewayToken
        if (-not (Test-ValidGatewayToken -Token $plain -MinLength 1)) {
            [Console]::Error.WriteLine("ERROR: Invalid GatewayToken. Expected printable ASCII characters (0x21-0x7E) without whitespace or control characters.")
            exit 1
        }
        $env:AUTOCAD_GATEWAY_TOKEN = $plain
    }
    finally {
        $plain = $null
    }
}

if (-not [string]::IsNullOrWhiteSpace($ToolMode)) {
    $env:AUTOCAD_MCP_TOOL_MODE = $ToolMode
}
if (-not [string]::IsNullOrWhiteSpace($OutputFormat)) {
    $env:AUTOCAD_MCP_OUTPUT_FORMAT = $OutputFormat
}

if ($UseExecutable -and (Test-Path -LiteralPath $exePath -PathType Leaf)) {
    [Console]::Error.WriteLine("Starting AutoCAD MCP Server via executable ($exePath)...")
    & $exePath
    exit $LASTEXITCODE
}
if (Test-Path -LiteralPath $dllPath -PathType Leaf) {
    $null = Assert-CommandAvailable -Name "dotnet"
    [Console]::Error.WriteLine("Starting AutoCAD MCP Server via dotnet ($dllPath)...")
    & dotnet $dllPath
    exit $LASTEXITCODE
}

[Console]::Error.WriteLine("ERROR: Compiled binaries not found in '$releaseDir'. Run .\scripts\build.ps1 first.")
exit 1
