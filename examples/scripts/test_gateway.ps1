<#
.SYNOPSIS
    Self-contained diagnostic script for verifying connectivity with AutoCAD AI Gateway.
.DESCRIPTION
    Discovers the active Gateway session descriptor automatically from
    %LOCALAPPDATA%\AutoCAD.Gateway\instances\{pid}.json (verifying PID liveness and started_utc),
    validates loopback-only URLs, masks token output, and runs read-only checks against /_ping
    and /context/info. Pass -TestExecute explicitly to probe POST /execute.
.PARAMETER GatewayUrl
    Optional explicit loopback Gateway URL (for example 'http://127.0.0.1:5055').
.PARAMETER Token
    Optional explicit Gateway token supplied as a [SecureString] (or set AUTOCAD_GATEWAY_TOKEN).
.PARAMETER TestExecute
    Also probe POST /execute (disabled by default because Restricted Mode blocks raw CLI execution).
#>

[CmdletBinding()]
param(
    [string]$GatewayUrl,

    [SecureString]$Token,

    [switch]$TestExecute
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Test-LoopbackUrl {
    param([Parameter(Mandatory = $true)][string]$Url)

    $parsed = $null
    if (-not [Uri]::TryCreate($Url.Trim(), [UriKind]::Absolute, [ref]$parsed)) {
        return $null
    }
    if ($parsed.Scheme -notin @("http", "https")) {
        return $null
    }
    if (-not [string]::IsNullOrEmpty($parsed.UserInfo) -or -not [string]::IsNullOrEmpty($parsed.Query) -or -not [string]::IsNullOrEmpty($parsed.Fragment)) {
        return $null
    }
    if ($parsed.Host -notin @("127.0.0.1", "localhost")) {
        return $null
    }
    return "http://127.0.0.1:$($parsed.Port)"
}

function Find-LiveGatewayDescriptor {
    $instanceDir = if (-not [string]::IsNullOrWhiteSpace($env:AUTOCAD_GATEWAY_INSTANCE_DIR)) {
        $env:AUTOCAD_GATEWAY_INSTANCE_DIR.Trim()
    } elseif ($env:LOCALAPPDATA) {
        Join-Path $env:LOCALAPPDATA "AutoCAD.Gateway\instances"
    } else {
        Join-Path $HOME ".local\share\AutoCAD.Gateway\instances"
    }

    if (-not (Test-Path -LiteralPath $instanceDir -PathType Container)) {
        return $null
    }

    $candidates = @()
    foreach ($file in @(Get-ChildItem -LiteralPath $instanceDir -Filter "*.json" -File -ErrorAction SilentlyContinue)) {
        if (($file.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            continue
        }
        $stem = [System.IO.Path]::GetFileNameWithoutExtension($file.Name)
        $pidVal = 0
        if ($stem -notmatch '^[0-9]+$' -or -not [int]::TryParse($stem, [ref]$pidVal) -or $pidVal -le 0) {
            continue
        }
        $proc = Get-Process -Id $pidVal -ErrorAction SilentlyContinue
        if ($null -eq $proc -or $proc.HasExited) {
            continue
        }

        try {
            $raw = [System.IO.File]::ReadAllText($file.FullName)
            $data = $raw | ConvertFrom-Json
            if ($null -eq $data -or $data.pid -ne $pidVal) {
                continue
            }
            $startedUtc = [DateTime]::MinValue
            if (-not [DateTime]::TryParse([string]$data.started_utc, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$startedUtc)) {
                continue
            }
            if ([int]$data.port -lt 1 -or [int]$data.port -gt 65535 -or [string]::IsNullOrWhiteSpace([string]$data.token)) {
                continue
            }
            $candidates += [pscustomobject]@{
                Started = $startedUtc
                Port    = [int]$data.port
                Token   = [string]$data.token
                Pid     = $pidVal
            }
        }
        catch {
            continue
        }
    }

    if ($candidates.Count -eq 0) {
        return $null
    }
    return ($candidates | Sort-Object Started -Descending | Select-Object -First 1)
}

$resolvedToken = $null
$resolvedUrl = $null
$bstr = [IntPtr]::Zero

try {
    if ($null -ne $Token -and $Token.Length -gt 0) {
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Token)
        $resolvedToken = ([System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)).Trim()
    } elseif (-not [string]::IsNullOrWhiteSpace($env:AUTOCAD_GATEWAY_TOKEN)) {
        $resolvedToken = $env:AUTOCAD_GATEWAY_TOKEN.Trim()
    }

    if (-not [string]::IsNullOrWhiteSpace($GatewayUrl)) {
        $resolvedUrl = Test-LoopbackUrl -Url $GatewayUrl
        if ($null -eq $resolvedUrl) {
            throw "Invalid -GatewayUrl '$GatewayUrl'. Expected an absolute loopback http://127.0.0.1:<port> or http://localhost:<port> URL."
        }
    }

    if ($null -eq $resolvedUrl -or [string]::IsNullOrWhiteSpace($resolvedToken)) {
        $live = Find-LiveGatewayDescriptor
        if ($null -eq $live) {
            throw "No live AutoCAD Gateway instance descriptor found. Open AutoCAD 2027, run AI_START_SERVER, or pass explicit -GatewayUrl and AUTOCAD_GATEWAY_TOKEN."
        }
        if ($null -eq $resolvedUrl) {
            $resolvedUrl = "http://127.0.0.1:$($live.Port)"
        }
        if ([string]::IsNullOrWhiteSpace($resolvedToken)) {
            $resolvedToken = $live.Token
        }
    }

    $masked = if ($resolvedToken.Length -le 12) { "***" } else { $resolvedToken.Substring(0, 8) + "..." + $resolvedToken.Substring($resolvedToken.Length - 4) }

    Write-Host "=================================================" -ForegroundColor Cyan
    Write-Host "  AutoCAD AI Gateway Diagnostics" -ForegroundColor Cyan
    Write-Host "=================================================" -ForegroundColor Cyan
    Write-Host "Target URL : $resolvedUrl"
    Write-Host "Token      : $masked"
    Write-Host ""

    $headers = @{
        "X-Gateway-Token" = $resolvedToken
    }

    # 1. Read-only health probe (GET /_ping)
    Write-Host "[1/2] Checking Gateway health (/_ping)..." -NoNewline
    $ping = Invoke-RestMethod -Uri "$resolvedUrl/_ping" -Method Get -Headers $headers -TimeoutSec 5 -NoProxy
    Write-Host " [OK]" -ForegroundColor Green
    Write-Host "  - PID             : $($ping.pid)" -ForegroundColor Gray
    Write-Host "  - Edit Guard      : $($ping.edit_guard)" -ForegroundColor Gray
    Write-Host "  - Restricted Mode : $($ping.restricted_mode)" -ForegroundColor Gray

    # 2. Read-only active drawing metadata (GET /context/info)
    Write-Host "[2/2] Querying active drawing (/context/info)..." -NoNewline
    $drawingInfo = Invoke-RestMethod -Uri "$resolvedUrl/context/info" -Method Get -Headers $headers -TimeoutSec 5 -NoProxy
    Write-Host " [OK]" -ForegroundColor Green
    Write-Host "  - Drawing Name : $($drawingInfo.data.name)" -ForegroundColor Gray
    Write-Host "  - Units        : $($drawingInfo.data.units)" -ForegroundColor Gray
    Write-Host "  - Read-Only    : $($drawingInfo.data.is_read_only)" -ForegroundColor Gray

    if ($TestExecute) {
        Write-Host "[OPT] Testing command injection (/execute)..." -NoNewline
        $payload = @{ command = "_.ZOOM`nE`n" } | ConvertTo-Json
        try {
            $execRes = Invoke-RestMethod -Uri "$resolvedUrl/execute" -Method Post -Headers $headers -ContentType "application/json" -Body $payload -TimeoutSec 5 -NoProxy
            Write-Host " [OK]" -ForegroundColor Green
            Write-Host "  - Status : $($execRes.status)" -ForegroundColor Gray
        }
        catch {
            Write-Host " [BLOCKED/ERROR]" -ForegroundColor Yellow
            Write-Host "  - Note: /execute returns 403 restricted_mode when Restricted Mode is enabled (default)." -ForegroundColor Gray
        }
    }

    Write-Host ""
    Write-Host "Gateway is active, authenticated, and responding properly." -ForegroundColor Green
}
finally {
    if ($bstr -ne [IntPtr]::Zero) {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
    $resolvedToken = $null
}
