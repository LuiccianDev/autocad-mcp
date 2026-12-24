[CmdletBinding()]
param(
    [SecureString]$Token,

    [switch]$Prompt,

    [switch]$Persist,

    [switch]$Reveal
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$plainToken = $null
$bstr = [IntPtr]::Zero

try {
    if ($null -eq $Token -and $Prompt) {
        $Token = Read-Host -Prompt "Enter AutoCAD Gateway token" -AsSecureString
    }

    if ($null -ne $Token -and $Token.Length -gt 0) {
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Token)
        $plainToken = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr).Trim()
        Write-Host ""
        Write-Host "[+] Applying user-supplied SecureString token..." -ForegroundColor Cyan
    } else {
        $plainToken = "luiccian-" + [System.Security.Cryptography.RandomNumberGenerator]::GetHexString(64, $true)
        Write-Host ""
        Write-Host "[+] Generated new cryptographically random token (256-bit)..." -ForegroundColor Cyan
    }

    if ([string]::IsNullOrWhiteSpace($plainToken) -or $plainToken.Length -lt 16) {
        throw "Gateway token must be at least 16 characters long."
    }

    # Always set for the current process; only persist to HKCU\Environment when -Persist is explicitly requested.
    $env:AUTOCAD_GATEWAY_TOKEN = $plainToken
    if ($Persist) {
        [System.Environment]::SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", $plainToken, [System.EnvironmentVariableTarget]::User)
    }

    $masked = if ($Reveal) {
        $plainToken
    } elseif ($plainToken.Length -le 12) {
        "***"
    } else {
        $plainToken.Substring(0, 8) + "..." + $plainToken.Substring($plainToken.Length - 4)
    }
}
finally {
    if ($bstr -ne [IntPtr]::Zero) {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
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
Write-Host "To supply a custom token without shell history exposure, pass -Prompt or" -ForegroundColor Gray
Write-Host "use a [SecureString] via -Token." -ForegroundColor Gray
Write-Host ""
