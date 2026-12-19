[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Token,

    [switch]$Persist,

    [switch]$Reveal
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Token)) {
    $Token = "luiccian-" + [System.Security.Cryptography.RandomNumberGenerator]::GetHexString(64, $true)
    Write-Host ""
    Write-Host "[+] Generated new cryptographically random token (256-bit)..." -ForegroundColor Cyan
} else {
    $Token = $Token.Trim()
    Write-Host ""
    Write-Host "[+] Applying user-supplied token..." -ForegroundColor Cyan
}

# Always set for the current process; only persist to HKCU\Environment when -Persist is explicitly requested.
$env:AUTOCAD_GATEWAY_TOKEN = $Token
if ($Persist) {
    [System.Environment]::SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", $Token, [System.EnvironmentVariableTarget]::User)
}

$masked = if ($Reveal) {
    $Token
} elseif ($Token.Length -le 12) {
    "***"
} else {
    $Token.Substring(0, 8) + "..." + $Token.Substring($Token.Length - 4)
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
Write-Host ""
