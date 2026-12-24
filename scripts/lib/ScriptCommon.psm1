Set-StrictMode -Version Latest

function Resolve-RepoRoot {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$StartPath
    )

    $resolved = $StartPath
    if (Test-Path -LiteralPath $resolved -PathType Leaf) {
        $resolved = Split-Path -Parent $resolved
    }

    while (-not [string]::IsNullOrWhiteSpace($resolved)) {
        $solutionPath = Join-Path $resolved "AutoCAD_Integration.slnx"
        if (Test-Path -LiteralPath $solutionPath -PathType Leaf) {
            return (Get-Item -LiteralPath $resolved).FullName
        }

        $parent = Split-Path -Parent $resolved
        if ([string]::IsNullOrWhiteSpace($parent) -or [string]::Equals($parent, $resolved, [System.StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        $resolved = $parent
    }

    throw "Could not locate repository root containing AutoCAD_Integration.slnx starting from '$StartPath'."
}

function Assert-CommandAvailable {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name
    )

    $cmd = Get-Command -Name $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $cmd) {
        throw "Required command '$Name' was not found on PATH."
    }
    return $cmd.Source
}

function Invoke-CheckedNative {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Command,

        [Parameter(Mandatory = $false)]
        [string[]]$Arguments = @(),

        [Parameter(Mandatory = $false)]
        [string]$ErrorMessage = ""
    )

    $global:LASTEXITCODE = 0
    & $Command @Arguments
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        if ([string]::IsNullOrWhiteSpace($ErrorMessage)) {
            throw "Command '$Command' failed with exit code $exitCode."
        }
        throw "$ErrorMessage (exit code $exitCode)."
    }
}

function Test-ValidGatewayToken {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $false)]
        [string]$Token,

        [int]$MinLength = 16
    )

    if ([string]::IsNullOrWhiteSpace($Token) -or $Token.Length -lt $MinLength) {
        return $false
    }

    foreach ($ch in $Token.ToCharArray()) {
        $code = [int][char]$ch
        # Printable ASCII without whitespace or control characters (0x21..0x7E), matching GatewayProtocol.IsValidToken.
        if ($code -lt 0x21 -or $code -gt 0x7E) {
            return $false
        }
    }

    return $true
}

function ConvertFrom-SecureToken {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [SecureString]$SecureToken
    )

    $bstr = [IntPtr]::Zero
    try {
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($SecureToken)
        $value = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
        if ($null -eq $value) {
            return ""
        }
        return $value.Trim()
    }
    finally {
        if ($bstr -ne [IntPtr]::Zero) {
            [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
        }
    }
}

function Format-MaskedToken {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Token,

        [switch]$Reveal
    )

    if ($Reveal) {
        return $Token
    }
    if ($Token.Length -le 12) {
        return "***"
    }
    return $Token.Substring(0, 8) + "..." + $Token.Substring($Token.Length - 4)
}

function Assert-NoReparsePointsTopDown {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw "Path cannot be empty or whitespace."
    }

    $trimmed = $Path.Trim()
    if ($trimmed.StartsWith("\\") -or $trimmed.StartsWith("//") -or $trimmed.StartsWith("\/") -or $trimmed.StartsWith("/\")) {
        throw "UNC and Win32 device paths are not permitted: '$Path'."
    }

    $fullPath = [System.IO.Path]::GetFullPath($trimmed)
    $root = [System.IO.Path]::GetPathRoot($fullPath)

    if (-not [string]::IsNullOrWhiteSpace($root) -and $root.Length -eq 3 -and $root[1] -eq ':' -and $root[2] -eq '\') {
        try {
            $driveInfo = [System.IO.DriveInfo]::new($root)
            if ($driveInfo.DriveType -eq [System.IO.DriveType]::Network) {
                throw "Mapped network drives are not permitted: '$fullPath'."
            }
        }
        catch [System.ArgumentException] {
            # Non-standard root on POSIX or unmounted volume; continue inspecting path components.
        }
        catch [System.IO.IOException] {
            # Drive metadata unavailable; continue inspecting path components.
        }
    }

    # Collect components lexically leaf-to-root, then inspect strictly top-down
    # so descendants beneath an ancestor symlink or NTFS junction are never dereferenced.
    $components = New-Object System.Collections.Generic.List[string]
    $current = $fullPath
    if ([string]::IsNullOrWhiteSpace($root) -or -not [string]::Equals($current, $root, [System.StringComparison]::OrdinalIgnoreCase)) {
        $current = $current.TrimEnd([char[]]@('\', '/'))
    }

    while (-not [string]::IsNullOrWhiteSpace($current)) {
        $components.Add($current)
        $parent = [System.IO.Path]::GetDirectoryName($current)
        if ([string]::IsNullOrWhiteSpace($parent) -or [string]::Equals($parent, $current, [System.StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        $current = $parent
    }

    for ($i = $components.Count - 1; $i -ge 0; $i--) {
        $component = $components[$i]
        try {
            $attrs = [System.IO.File]::GetAttributes($component)
            if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Symbolic links and NTFS junctions are not permitted along path '$fullPath' (component: '$component')."
            }
        }
        catch [System.IO.FileNotFoundException] {
            # Component does not exist yet.
        }
        catch [System.IO.DirectoryNotFoundException] {
            # Ancestor directory does not exist yet.
        }
        catch [System.UnauthorizedAccessException] {
            throw "Access denied inspecting path component '$component' along '$fullPath'."
        }
    }
}

function Write-Utf8NoBom {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Content
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $parent = [System.IO.Path]::GetDirectoryName($fullPath)
    if (-not [string]::IsNullOrWhiteSpace($parent) -and -not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($fullPath, $Content, $utf8NoBom)
}

function New-CryptographicToken {
    [CmdletBinding()]
    param(
        [string]$Prefix = "luiccian-"
    )

    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    }
    finally {
        $rng.Dispose()
    }
    $hex = ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
    return "$Prefix$hex"
}

Export-ModuleMember -Function @(
    'Resolve-RepoRoot',
    'Assert-CommandAvailable',
    'Invoke-CheckedNative',
    'Test-ValidGatewayToken',
    'ConvertFrom-SecureToken',
    'Format-MaskedToken',
    'Assert-NoReparsePointsTopDown',
    'Write-Utf8NoBom',
    'New-CryptographicToken'
)
