<#
.SYNOPSIS
    Installs, verifies, or uninstalls AutoCAD.Gateway as an Autodesk Autoloader .bundle.
.DESCRIPTION
    Builds AutoCAD.Gateway (unless -NoBuild is passed), validates target paths against symlinks
    and NTFS junctions top-down, copies runtime binaries into Contents/<timestamp>/ while
    computing SHA-256 digests in one streaming pass, and atomically writes PackageContents.xml.
.PARAMETER Configuration
    MSBuild configuration to build/stage ('Release' or 'Debug'). Defaults to 'Release'.
.PARAMETER NoBuild
    Skip running dotnet build and stage existing output assemblies directly.
.PARAMETER OutputDir
    Target .bundle directory. Defaults to '%APPDATA%\Autodesk\ApplicationPlugins\AutoCAD.Gateway.bundle'.
.PARAMETER PruneOld
    Remove older unlocked non-reparse Contents/<timestamp> subdirectories after staging.
.PARAMETER Verify
    Verify an existing installed bundle's PackageContents.xml and checksums.sha256 without modifying disk.
.PARAMETER Uninstall
    Remove the installed .bundle directory at -OutputDir when unlocked.
#>

[CmdletBinding()]
param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",

    [switch]$NoBuild,

    [ValidateNotNullOrEmpty()]
    [string]$OutputDir = $(if ($env:APPDATA) {
        Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\AutoCAD.Gateway.bundle"
    } else {
        Join-Path $HOME "Autodesk\ApplicationPlugins\AutoCAD.Gateway.bundle"
    }),

    [switch]$PruneOld,

    [switch]$Verify,

    [switch]$Uninstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "lib\ScriptCommon.psm1") -Force

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    throw "Parameter '-OutputDir' cannot be empty or whitespace."
}
if ($Verify -and $Uninstall) {
    throw "Parameters '-Verify' and '-Uninstall' are mutually exclusive."
}

$OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
Assert-NoReparsePointsTopDown -Path $OutputDir

function Test-BundleUnlocked {
    param([Parameter(Mandatory = $true)][string]$BundlePath)

    if (-not (Test-Path -LiteralPath $BundlePath)) {
        return $true
    }

    $lockedFiles = @()
    $dllFiles = @(Get-ChildItem -LiteralPath $BundlePath -Filter "*.dll" -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($dll in $dllFiles) {
        if ($null -eq $dll) {
            continue
        }
        try {
            $fs = [System.IO.File]::Open($dll.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
            $fs.Dispose()
        }
        catch {
            $lockedFiles += $dll.FullName
        }
    }

    return ($lockedFiles.Count -eq 0)
}

function Copy-FileWithSha256 {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath
    )

    $hasher = [System.Security.Cryptography.IncrementalHash]::CreateHash([System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $buffer = New-Object byte[] (64 * 1024)
    $inStream = $null
    $outStream = $null
    try {
        $inStream = [System.IO.File]::Open($SourcePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
        $outStream = [System.IO.File]::Open($DestinationPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        while (($read = $inStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $hasher.AppendData($buffer, 0, $read)
            $outStream.Write($buffer, 0, $read)
        }
        return ([System.BitConverter]::ToString($hasher.GetHashAndReset()) -replace '-', '').ToLowerInvariant()
    }
    finally {
        if ($null -ne $outStream) { $outStream.Dispose() }
        if ($null -ne $inStream) { $inStream.Dispose() }
        $hasher.Dispose()
    }
}

function Get-FileSha256Lower {
    param([Parameter(Mandatory = $true)][string]$FilePath)

    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = $null
    try {
        $stream = [System.IO.File]::Open($FilePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
        $bytes = $sha.ComputeHash($stream)
        return ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
    }
    finally {
        if ($null -ne $stream) { $stream.Dispose() }
        $sha.Dispose()
    }
}

if ($Verify) {
    $manifestPath = Join-Path $OutputDir "PackageContents.xml"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Bundle manifest not found at: '$manifestPath'."
    }
    Assert-NoReparsePointsTopDown -Path $manifestPath

    [xml]$manifest = [System.IO.File]::ReadAllText($manifestPath)
    $moduleRel = $manifest.ApplicationPackage.Components.ComponentEntry.ModuleName
    if ([string]::IsNullOrWhiteSpace($moduleRel)) {
        throw "PackageContents.xml does not specify a ModuleName."
    }

    $modulePath = [System.IO.Path]::GetFullPath((Join-Path $OutputDir $moduleRel))
    $bundlePrefix = $OutputDir.TrimEnd([char[]]@('\', '/')) + [System.IO.Path]::DirectorySeparatorChar
    if (-not $modulePath.StartsWith($bundlePrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Manifest ModuleName escapes bundle root: '$moduleRel'."
    }
    Assert-NoReparsePointsTopDown -Path $modulePath
    if (-not (Test-Path -LiteralPath $modulePath -PathType Leaf)) {
        throw "Referenced module DLL not found: '$modulePath'."
    }

    $payloadDir = Split-Path -Parent $modulePath
    $checksumPath = Join-Path $payloadDir "checksums.sha256"
    if (-not (Test-Path -LiteralPath $checksumPath -PathType Leaf)) {
        throw "Checksum manifest not found: '$checksumPath'."
    }
    Assert-NoReparsePointsTopDown -Path $checksumPath

    $verifiedCount = 0
    foreach ($line in [System.IO.File]::ReadAllLines($checksumPath)) {
        if ([string]::IsNullOrWhiteSpace($line)) {
            continue
        }
        if ($line -notmatch '^([0-9a-fA-F]{64})\s{2}(.+)$') {
            throw "Malformed checksum entry: '$line'."
        }
        $expectedHash = $Matches[1].ToLowerInvariant()
        $fileName = $Matches[2]
        if ($fileName.Contains("/") -or $fileName.Contains("\") -or $fileName -eq ".." -or $fileName -eq ".") {
            throw "Unsafe filename in checksum manifest: '$fileName'."
        }
        $targetFile = Join-Path $payloadDir $fileName
        Assert-NoReparsePointsTopDown -Path $targetFile
        if (-not (Test-Path -LiteralPath $targetFile -PathType Leaf)) {
            throw "Missing bundle payload file: '$targetFile'."
        }
        $actualHash = Get-FileSha256Lower -FilePath $targetFile
        if ($actualHash -ne $expectedHash) {
            throw "SHA-256 mismatch for '$fileName': expected $expectedHash, got $actualHash."
        }
        $verifiedCount++
    }

    Write-Host "[OK] Verified AutoCAD.Gateway.bundle at '$OutputDir' ($verifiedCount payload files intact)." -ForegroundColor Green
    exit 0
}

if ($Uninstall) {
    if (-not (Test-Path -LiteralPath $OutputDir)) {
        Write-Host "[OK] AutoCAD.Gateway.bundle is not installed at: $OutputDir" -ForegroundColor Green
        exit 0
    }

    if (-not (Test-BundleUnlocked -BundlePath $OutputDir)) {
        throw "Cannot uninstall '$OutputDir' because one or more plugin DLLs are locked. Close AutoCAD 2027 first and retry."
    }

    Remove-Item -LiteralPath $OutputDir -Recurse -Force
    Write-Host "[OK] AutoCAD.Gateway.bundle uninstalled from: $OutputDir" -ForegroundColor Green
    exit 0
}

$repoRoot = Resolve-RepoRoot -StartPath $PSScriptRoot
$gatewayProject = Join-Path $repoRoot "AutoCAD.Gateway\AutoCAD.Gateway.csproj"

if (-not (Test-Path -LiteralPath $gatewayProject -PathType Leaf)) {
    throw "Gateway project not found at: $gatewayProject"
}

if (-not $NoBuild) {
    $null = Assert-CommandAvailable -Name "dotnet"
    Write-Host "Building AutoCAD.Gateway ($Configuration)..." -ForegroundColor Yellow
    Invoke-CheckedNative -Command "dotnet" -Arguments @("build", $gatewayProject, "-c", $Configuration) -ErrorMessage "Build failed"
}

$binDir = Join-Path $repoRoot "AutoCAD.Gateway\bin\$Configuration\net10.0-windows"
$gatewayDll = Join-Path $binDir "AutoCAD.Gateway.dll"
$contractsDll = Join-Path $binDir "AutoCAD.Gateway.Contracts.dll"

if (-not (Test-Path -LiteralPath $gatewayDll -PathType Leaf)) {
    throw "Compiled assembly not found: $gatewayDll"
}
if (-not (Test-Path -LiteralPath $contractsDll -PathType Leaf)) {
    throw "Contracts assembly not found: $contractsDll"
}

$versionInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($gatewayDll)
$appVersion = if ($versionInfo.FileVersion) { $versionInfo.FileVersion } else { "3.0.0.0" }
$contentsRoot = Join-Path $OutputDir "Contents"

$versionTag = (Get-Date).ToUniversalTime().ToString("yyyyMMdd-HHmmss-fff")
$stageDir = Join-Path $contentsRoot $versionTag
$suffix = 1
while (Test-Path -LiteralPath $stageDir) {
    $stageDir = Join-Path $contentsRoot "$versionTag-$suffix"
    $suffix++
}
$finalTag = Split-Path -Leaf $stageDir

Assert-NoReparsePointsTopDown -Path $stageDir
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
Assert-NoReparsePointsTopDown -Path $stageDir

$upgradeCode = "{A4E7B6D0-4A3F-4D8C-9F6A-202700000002}"
$productCode = "{" + ([Guid]::NewGuid().ToString().ToUpperInvariant()) + "}"

$manifestPath = Join-Path $OutputDir "PackageContents.xml"
$tmpManifestPath = Join-Path $OutputDir "PackageContents.xml.tmp"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$writerSettings = [System.Xml.XmlWriterSettings]::new()
$writerSettings.Encoding = $utf8NoBom
$writerSettings.Indent = $true

$commandNames = @(
    "AI_START_SERVER",
    "AI_STOP_SERVER",
    "AI_SHOW_CONFIG",
    "AI_SET_TOKEN",
    "AI_GENERATE_TOKEN",
    "AI_ALLOW_EDIT",
    "AI_EDIT_GUARD",
    "AI_RESTRICTED_MODE"
)

try {
    # Single-pass streaming copy + SHA-256 computation, followed by destination integrity verification.
    $srcHashes = @{}
    $payloadFiles = @(Get-ChildItem -LiteralPath $binDir -File | Where-Object {
        $_.Extension -in @(".dll", ".json", ".pdb") -and -not $_.Name.EndsWith(".runtimeconfig.json", [System.StringComparison]::OrdinalIgnoreCase)
    })
    foreach ($file in $payloadFiles) {
        $destPath = Join-Path $stageDir $file.Name
        $srcHash = Copy-FileWithSha256 -SourcePath $file.FullName -DestinationPath $destPath
        $destHash = Get-FileSha256Lower -FilePath $destPath
        if ($srcHash -ne $destHash) {
            throw "SHA-256 verification failed for staged file '$($file.Name)'."
        }
        $srcHashes[$file.Name] = $destHash
    }

    $checksumPath = Join-Path $stageDir "checksums.sha256"
    $checksumLines = @($srcHashes.Keys | Sort-Object | ForEach-Object { "$($srcHashes[$_])  $_" })
    [System.IO.File]::WriteAllLines($checksumPath, $checksumLines, $utf8NoBom)

    $writer = [System.Xml.XmlWriter]::Create($tmpManifestPath, $writerSettings)
    try {
        $writer.WriteStartDocument()
        $writer.WriteStartElement("ApplicationPackage")
        $writer.WriteAttributeString("SchemaVersion", "1.0")
        $writer.WriteAttributeString("AutodeskProduct", "AutoCAD")
        $writer.WriteAttributeString("ProductType", "Application")
        $writer.WriteAttributeString("Name", "AutoCAD AI Gateway")
        $writer.WriteAttributeString("Description", "Loopback HTTP Gateway and native ObjectARX bridge for AI coding agents.")
        $writer.WriteAttributeString("AppVersion", $appVersion)
        $writer.WriteAttributeString("Author", "Luiccian (@LuiccianDev)")
        $writer.WriteAttributeString("ProductCode", $productCode)
        $writer.WriteAttributeString("UpgradeCode", $upgradeCode)

        $writer.WriteStartElement("CompanyDetails")
        $writer.WriteAttributeString("Name", "LuiccianDev")
        $writer.WriteAttributeString("Url", "https://github.com/LuiccianDev/autocad-mcp")
        $writer.WriteEndElement()

        $writer.WriteStartElement("Components")
        $writer.WriteAttributeString("Description", "AutoCAD 2027 & Civil 3D 2027 (.NET 10 / R26.x) Managed Gateway")

        $writer.WriteStartElement("RuntimeRequirements")
        $writer.WriteAttributeString("OS", "Win64")
        $writer.WriteAttributeString("Platform", "AutoCAD*|Civil3D")
        $writer.WriteAttributeString("SeriesMin", "R26.0")
        $writer.WriteAttributeString("SeriesMax", "R26.9")
        $writer.WriteEndElement()

        $writer.WriteStartElement("ComponentEntry")
        $writer.WriteAttributeString("AppName", "AutoCAD.Gateway")
        $writer.WriteAttributeString("AppType", ".Net")
        $writer.WriteAttributeString("Version", $appVersion)
        $writer.WriteAttributeString("ModuleName", "./Contents/$finalTag/AutoCAD.Gateway.dll")
        $writer.WriteAttributeString("AppDescription", "AutoCAD AI Gateway")
        $writer.WriteAttributeString("LoadOnAutoCADStartup", "True")

        $writer.WriteStartElement("Commands")
        $writer.WriteAttributeString("GroupName", "AUTOCAD_AI_GATEWAY")
        foreach ($cmdName in $commandNames) {
            $writer.WriteStartElement("Command")
            $writer.WriteAttributeString("Local", $cmdName)
            $writer.WriteAttributeString("Global", $cmdName)
            $writer.WriteEndElement()
        }
        $writer.WriteEndElement() # Commands
        $writer.WriteEndElement() # ComponentEntry
        $writer.WriteEndElement() # Components
        $writer.WriteEndElement() # ApplicationPackage
        $writer.WriteEndDocument()
    }
    finally {
        $writer.Dispose()
    }
    Assert-NoReparsePointsTopDown -Path $manifestPath
    Move-Item -LiteralPath $tmpManifestPath -Destination $manifestPath -Force
}
catch {
    if (Test-Path -LiteralPath $tmpManifestPath) {
        Remove-Item -LiteralPath $tmpManifestPath -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    throw
}

if ($PruneOld) {
    $oldDirs = @(Get-ChildItem -LiteralPath $contentsRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne $finalTag })
    foreach ($dir in $oldDirs) {
        if (($dir.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            continue
        }
        if (Test-BundleUnlocked -BundlePath $dir.FullName) {
            Remove-Item -LiteralPath $dir.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host "[OK] AutoCAD.Gateway.bundle staged at: $OutputDir" -ForegroundColor Green
Write-Host "  -> Manifest : $manifestPath" -ForegroundColor DarkGray
Write-Host "  -> Payload  : $stageDir" -ForegroundColor DarkGray
