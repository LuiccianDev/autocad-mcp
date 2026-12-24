<#
.SYNOPSIS
    Starts AutoCAD MCP Server over STDIO transport.
.DESCRIPTION
    Launches AutoCAD.McpServer.dll or AutoCAD.McpServer.exe in Release mode.
    By default, leaves AUTOCAD_GATEWAY_TOKEN unset so the server discovers the active
    AutoCAD Gateway session descriptor automatically.
    To supply an explicit token without exposing it in process command lines or shell
    history, set AUTOCAD_GATEWAY_TOKEN in the parent process environment or pass -GatewayToken
    as a [SecureString].
#>

[CmdletBinding()]
param(
    [SecureString]$GatewayToken,
    [switch]$UseExecutable
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$releaseDir = Join-Path $repoRoot "AutoCAD.McpServer\bin\Release\net10.0"
$dllPath = Join-Path $releaseDir "AutoCAD.McpServer.dll"
$exePath = Join-Path $releaseDir "AutoCAD.McpServer.exe"

if ($null -ne $GatewayToken -and $GatewayToken.Length -gt 0) {
    $bstr = [IntPtr]::Zero
    try {
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($GatewayToken)
        $plain = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr).Trim()
        if (-not [string]::IsNullOrWhiteSpace($plain)) {
            $env:AUTOCAD_GATEWAY_TOKEN = $plain
        }
        $plain = $null
    }
    finally {
        if ($bstr -ne [IntPtr]::Zero) {
            [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
        }
    }
}

if ($UseExecutable -and (Test-Path $exePath)) {
    [Console]::Error.WriteLine("Starting AutoCAD MCP Server via executable ($exePath)...")
    & "$exePath"
} elseif (Test-Path $dllPath) {
    [Console]::Error.WriteLine("Starting AutoCAD MCP Server via dotnet ($dllPath)...")
    dotnet "$dllPath"
} else {
    Write-Error "Compiled binaries not found. Run .\scripts\build.ps1 first."
}
