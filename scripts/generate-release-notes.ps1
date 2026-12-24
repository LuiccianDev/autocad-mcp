<#
.SYNOPSIS
    Generates a clean Markdown release notes file (without emojis) for GitHub Releases.
.DESCRIPTION
    Validates SemVer inputs strictly, extracts the matching section from CHANGELOG.md when present,
    and writes UTF-8 without BOM to -OutputPath.
.EXAMPLE
    .\scripts\generate-release-notes.ps1 -Version "2.7.0" -Tag "v2.7.0" -OutputPath "release_body.md"
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$Tag,

    [Parameter(Mandatory = $false)]
    [string]$OutputPath = "release_body.md"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "lib\ScriptCommon.psm1") -Force

$cleanVersion = $Version.Trim()
$cleanTag = $Tag.Trim()
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+([-.][0-9A-Za-z.]+)?$') {
    throw "Invalid SemVer version '$cleanVersion'."
}
if ($cleanTag -cnotmatch '^v\d+\.\d+\.\d+([-.][0-9A-Za-z.]+)?$') {
    throw "Invalid SemVer tag '$cleanTag'. Expected leading 'v' (for example 'v2.7.0')."
}
if ($cleanTag.Substring(1) -ne $cleanVersion) {
    throw "Tag '$cleanTag' does not match version '$cleanVersion'."
}

$repoRoot = Resolve-RepoRoot -StartPath $PSScriptRoot
$changelogPath = Join-Path $repoRoot "CHANGELOG.md"

$highlights = $null
if (Test-Path -LiteralPath $changelogPath -PathType Leaf) {
    $changelog = [System.IO.File]::ReadAllText($changelogPath)
    $escapedVer = [System.Text.RegularExpressions.Regex]::Escape($cleanVersion)
    $sectionPattern = "(?ms)^## \[$escapedVer\][^\r\n]*\r?\n(.*?)(?=^---\s*$|^## \[|\z)"
    $match = [System.Text.RegularExpressions.Regex]::Match($changelog, $sectionPattern)
    if ($match.Success) {
        $extracted = $match.Groups[1].Value.Trim()
        if (-not [string]::IsNullOrWhiteSpace($extracted)) {
            $highlights = $extracted
        }
    }
}

if ([string]::IsNullOrWhiteSpace($highlights)) {
    $highlights = @(
        "- 90 typed MCP tools (76 canonical + 14 aliases) with selective exposure via AUTOCAD_MCP_TOOL_MODE (granular, compound, core)."
        "- Native ObjectARX entity, layer, drafting, block, viewport, PDF plotting, screenshot, and Civil 3D transactions."
        "- Hardened loopback TcpListener server with ephemeral 256-bit X-Gateway-Token auth, fail-closed instance discovery, and safe-by-default Edit Guard and Restricted Mode."
    ) -join "`n"
}

$content = @"
# AutoCAD 2027 & Civil 3D AI Gateway and MCP Server - Version $cleanVersion

Automated release $cleanTag for the AutoCAD AI Gateway and MCP Server ecosystem.

## Artifacts Included
- AutoCAD.Gateway-Release.zip: Native .NET 10 AutoCAD extension plugin (acad.exe NETLOAD / Autoloader bundle).
- AutoCAD.McpServer-Release.zip: Standalone C# .NET 10 MCP server (STDIO).
- Python Distributions: Python FastMCP wheel and sdist packages (PyPI: luiccian-autocad-mcp).
- SHA256SUMS.txt: SHA-256 verification digests for all release assets.

## Highlights
$highlights
"@

Assert-NoReparsePointsTopDown -Path $OutputPath
Write-Utf8NoBom -Path $OutputPath -Content ($content.Replace("`r`n", "`n") + "`n")
Write-Host ">>> Generated clean release notes at $OutputPath"
