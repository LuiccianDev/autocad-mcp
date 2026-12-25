<#
.SYNOPSIS
    Generates, applies, or clears AUTOCAD_GATEWAY_TOKEN without plaintext CLI arguments.
.DESCRIPTION
    Leaves AUTOCAD_GATEWAY_TOKEN unset by default on single-user workstations so
    AutoCAD.Gateway auto-mints ephemeral 256-bit tokens in instances\{pid}.json.
    Use -Prompt or -Token ([SecureString]) to supply a custom token safely, or -Clear
    to remove AUTOCAD_GATEWAY_TOKEN from the current session (and HKCU\Environment with -Persist).
.PARAMETER Token
    Optional custom token supplied as a [SecureString] (never plaintext CLI string).
.PARAMETER Prompt
    Prompt interactively using Read-Host -AsSecureString.
.PARAMETER Persist
    Persist the configured (or cleared) token in HKCU\Environment.
.PARAMETER Clear
    Remove AUTOCAD_GATEWAY_TOKEN so auto-discovery reverts to ephemeral session tokens.
.PARAMETER Reveal
    Display the unmasked token value in the console output.
.EXAMPLE
    .\scripts\set-gateway-token.ps1
.EXAMPLE
    .\scripts\set-gateway-token.ps1 -Prompt -Persist
.EXAMPLE
    .\scripts\set-gateway-token.ps1 -Clear -Persist
#>

[CmdletBinding()]
param(
    [SecureString]$Token,

    [switch]$Prompt,

    [switch]$Persist,

    [switch]$Clear,

    [switch]$Reveal
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "lib\ScriptCommon.psm1") -Force

if ($Clear) {
    Remove-Item -Path "Env:\AUTOCAD_GATEWAY_TOKEN" -ErrorAction SilentlyContinue
    if ($Persist) {
        # PowerShell coerces $null to "" for string parameters; [NullString]::Value deletes the HKCU entry.
        [System.Environment]::SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", [NullString]::Value, [System.EnvironmentVariableTarget]::User)
    }
    $clearScope = if ($Persist) {
        "Current session + Windows User Env Var (HKCU\Environment)"
    } else {
        "Current PowerShell session only (pass -Persist to clear HKCU\Environment)"
    }
    Write-Host "[OK] AUTOCAD_GATEWAY_TOKEN cleared ($clearScope)." -ForegroundColor Green
    Write-Host "AutoCAD.Gateway will auto-mint ephemeral per-session tokens on next start." -ForegroundColor Gray
    exit 0
}

$plainToken = $null
try {
    if ($null -eq $Token -and $Prompt) {
        $Token = Read-Host -Prompt "Enter AutoCAD Gateway token (min 16 printable ASCII chars)" -AsSecureString
    }

    if ($null -ne $Token -and $Token.Length -gt 0) {
        $plainToken = ConvertFrom-SecureToken -SecureToken $Token
        Write-Host ""
        Write-Host "[+] Applying user-supplied SecureString token..." -ForegroundColor Cyan
    } else {
        $plainToken = New-CryptographicToken
        Write-Host ""
        Write-Host "[+] Generated new cryptographically random token (256-bit)..." -ForegroundColor Cyan
    }

    if (-not (Test-ValidGatewayToken -Token $plainToken -MinLength 16)) {
        throw "Gateway token must be at least 16 printable ASCII characters (0x21-0x7E) without whitespace or control characters."
    }

    # Always set for the current process; only persist to HKCU\Environment when -Persist is explicitly requested.
    $env:AUTOCAD_GATEWAY_TOKEN = $plainToken
    if ($Persist) {
        [System.Environment]::SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", $plainToken, [System.EnvironmentVariableTarget]::User)
    }

    $masked = Format-MaskedToken -Token $plainToken -Reveal:$Reveal
}
finally {
    $plainToken = $null
}

$scopeLabel = if ($Persist) {
    "Current session + Windows User Env Var (HKCU\Environment)"
} else {
    "Current PowerShell session only (pass -Persist to save to HKCU\Environment)"
}

Write-Host "=======================================================" -ForegroundColor Green
Write-Host "  AUTOCAD AI GATEWAY - TOKEN CONFIGURED" -ForegroundColor Green
Write-Host "=======================================================" -ForegroundColor Green
Write-Host "Scope                : $scopeLabel" -ForegroundColor White
Write-Host "Configured Token     : $masked (pass -Reveal to display full value)" -ForegroundColor Yellow
Write-Host ""
Write-Host "Note: Leaving AUTOCAD_GATEWAY_TOKEN unset is recommended on single-user" -ForegroundColor Gray
Write-Host "workstations so AutoCAD.Gateway auto-mints ephemeral per-session tokens." -ForegroundColor Gray
Write-Host "Use -Clear to unset, or -Prompt / [SecureString] -Token for custom values." -ForegroundColor Gray
Write-Host ""
