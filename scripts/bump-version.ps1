<#
.SYNOPSIS
    Synchronizes release versions across autocad-mcp manifests and fallback strings.
.DESCRIPTION
    Resolves paths from the repository root (independent of current working directory),
    validates SemVer strictly, verifies every target pattern matches exactly before writing,
    and saves files as UTF-8 without BOM.
.PARAMETER NewVersion
    Target SemVer version (for example '2.8.0' or '2.8.0-rc.1'; optional leading 'v').
.PARAMETER DryRun
    Preview planned version updates without modifying any files.
.EXAMPLE
    .\scripts\bump-version.ps1 -NewVersion "2.8.0" -DryRun
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$NewVersion,

    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "lib\ScriptCommon.psm1") -Force

$cleanVersion = $NewVersion.Trim().TrimStart('v')
if ($cleanVersion -notmatch '^(\d+\.\d+\.\d+)([-.][0-9A-Za-z.]+)?$') {
    throw "Invalid SemVer version '$cleanVersion'. Expected format such as '2.8.0' or '2.8.0-rc.1'."
}
$numericCore = $Matches[1]

$repoRoot = Resolve-RepoRoot -StartPath $PSScriptRoot

$targets = @(
    @{
        RelPath     = "AutoCAD.McpPython\pyproject.toml"
        Pattern     = '(?m)^version\s*=\s*"[^"]+"'
        Replacement = "version = `"$cleanVersion`""
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.McpPython\src\autocad_mcp\__init__.py"
        Pattern     = '(?m)^__version__\s*=\s*"[^"]+"'
        Replacement = "__version__ = `"$cleanVersion`""
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.Gateway.Contracts\AutoCAD.Gateway.Contracts.csproj"
        Pattern     = '<Version>[^<]+</Version>'
        Replacement = "<Version>$cleanVersion</Version>"
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.Gateway\AutoCAD.Gateway.csproj"
        Pattern     = '<Version>[^<]+</Version>'
        Replacement = "<Version>$cleanVersion</Version>"
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.McpServer\AutoCAD.McpServer.csproj"
        Pattern     = '<Version>[^<]+</Version>'
        Replacement = "<Version>$cleanVersion</Version>"
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.Gateway\Main.cs"
        Pattern     = 'ToString\(3\)\s*\?\?\s*"[^"]+"'
        Replacement = "ToString(3) ?? `"$cleanVersion`""
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.Gateway\Server\RequestRouter.cs"
        Pattern     = 'ToString\(3\)\s*\?\?\s*"[^"]+"'
        Replacement = "ToString(3) ?? `"$cleanVersion`""
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.McpServer\Program.cs"
        Pattern     = 'ToString\(3\)\s*\?\?\s*"[^"]+"'
        Replacement = "ToString(3) ?? `"$cleanVersion`""
        Label       = $cleanVersion
    },
    @{
        RelPath     = "scripts\install-bundle.ps1"
        Pattern     = 'else\s*\{\s*"[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+"\s*\}'
        Replacement = "else { `"$numericCore.0`" }"
        Label       = "$numericCore.0"
    },
    @{
        RelPath     = "AutoCAD.Gateway\README.md"
        Pattern     = '(?m)^\*\*Version:\*\*\s*[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.]+)?'
        Replacement = "**Version:** $cleanVersion"
        Label       = $cleanVersion
    },
    @{
        RelPath     = "AutoCAD.McpServer\README.md"
        Pattern     = '(?m)^\*\*Version:\*\*\s*[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.]+)?'
        Replacement = "**Version:** $cleanVersion"
        Label       = $cleanVersion
    }
)

Write-Host ">>> Synchronizing ecosystem version: $cleanVersion (dry-run: $([bool]$DryRun))" -ForegroundColor Cyan

# Validate every file and regex match before writing any file.
$updates = New-Object System.Collections.Generic.List[object]
foreach ($t in $targets) {
    $fullPath = Join-Path $repoRoot $t.RelPath
    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        throw "Required version target file not found: '$($t.RelPath)'."
    }

    $original = [System.IO.File]::ReadAllText($fullPath)
    $regex = [System.Text.RegularExpressions.Regex]::new($t.Pattern)
    $matches = $regex.Matches($original)
    if ($matches.Count -ne 1) {
        throw "Expected exactly 1 version match in '$($t.RelPath)' for pattern '$($t.Pattern)', found $($matches.Count)."
    }

    $updated = $regex.Replace($original, $t.Replacement, 1)
    $changed = -not [string]::Equals($original, $updated, [System.StringComparison]::Ordinal)
    $updates.Add([pscustomobject]@{
        RelPath  = $t.RelPath
        FullPath = $fullPath
        Label    = $t.Label
        Content  = $updated
        Changed  = $changed
    })
}

foreach ($u in $updates) {
    if ($DryRun) {
        $state = if ($u.Changed) { "WOULD UPDATE" } else { "UNCHANGED" }
        Write-Host "  [$state] $($u.RelPath) -> $($u.Label)" -ForegroundColor DarkGray
    } else {
        if ($u.Changed) {
            Assert-NoReparsePointsTopDown -Path $u.FullPath
            Write-Utf8NoBom -Path $u.FullPath -Content $u.Content
            Write-Host "  [UPDATED] $($u.RelPath) -> $($u.Label)" -ForegroundColor Green
        } else {
            Write-Host "  [OK] $($u.RelPath) already at $($u.Label)" -ForegroundColor DarkGray
        }
    }
}

Write-Host ""
if ($DryRun) {
    Write-Host ">>> Dry run complete. No files were modified." -ForegroundColor Cyan
} else {
    Write-Host ">>> Version $cleanVersion synchronized cleanly." -ForegroundColor Cyan
    Write-Host "Next steps before tagging:"
    Write-Host "  1. Update CHANGELOG.md with ## [$cleanVersion] - YYYY-MM-DD"
    Write-Host "  2. Run: uv lock --directory AutoCAD.McpPython --offline"
    Write-Host "  3. Stage reviewed files via git add -p / explicit paths, open a PR, and tag after merge."
}
