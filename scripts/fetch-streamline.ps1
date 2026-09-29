<#
.SYNOPSIS
    Downloads and verifies official NVIDIA Streamline SDK binaries into MinecraftPT.Streamline/binaries/x64.

.DESCRIPTION
    Pulls the pinned streamline-sdk-v<Version>.zip directly from NVIDIA-RTX/Streamline GitHub Releases,
    verifies its SHA-256 digest, extracts only the required production and development DLLs (plus
    accompanying license notices, excluding nvngx_dlssg.dll), writes binaries/x64/.version, and deletes
    the downloaded zip archive immediately after extraction.

    Compatible with both PowerShell 7 (pwsh) and Windows PowerShell 5.1 (powershell.exe).

.PARAMETER Version
    Streamline SDK version to fetch (default: 2.14.16).

.PARAMETER TargetDir
    Destination directory for production/, development/, and .version (or flat production files when -Flat is set).

.PARAMETER Flat
    Extract only production DLLs and license notice directly into TargetDir (no production/ or development/
    subdirectories). Intended for unpacked end-user release archives, where the app loads binaries from binaries/x64/.

.PARAMETER Force
    Re-download and overwrite local binaries even if .version matches.

.PARAMETER ContinueOnNetworkError
    Return exit code 3 on network/HTTP failure (for MSBuild warning + offline fallback).
    SHA-256 mismatches and archive errors always return exit code 2.

.PARAMETER DownloadUrl
    Optional override URL for the SDK archive (useful for testing).

.PARAMETER ExpectedSha256
    Expected SHA-256 hash of the downloaded zip archive.
#>
[CmdletBinding()]
param(
    [string]$Version = '2.14.16',
    [string]$TargetDir = '',
    [switch]$Flat,
    [switch]$Force,
    [switch]$ContinueOnNetworkError,
    [string]$DownloadUrl = '',
    [string]$ExpectedSha256 = '32041e51db0cab709a271b72a352281b690c2abbd669a827809401a5dd23956b'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($TargetDir)) {
    $rootDir = Split-Path -Parent $PSScriptRoot
    if ($Flat) {
        $TargetDir = Join-Path $rootDir 'binaries\x64'
    }
    else {
        $TargetDir = Join-Path $rootDir 'MinecraftPT.Streamline\binaries\x64'
    }
}
$TargetDir = [System.IO.Path]::GetFullPath($TargetDir)

if ([string]::IsNullOrWhiteSpace($DownloadUrl)) {
    $DownloadUrl = "https://github.com/NVIDIA-RTX/Streamline/releases/download/v$Version/streamline-sdk-v$Version.zip"
}

$ExpectedSha256 = $ExpectedSha256.Trim().ToUpperInvariant()

$ProductionFiles = @(
    'nvngx_dlss.dll',
    'nvngx_dlssd.dll',
    'sl.common.dll',
    'sl.dlss.dll',
    'sl.dlss_d.dll',
    'sl.interposer.dll',
    'sl.pcl.dll',
    'sl.reflex.dll',
    'nvngx_dlss.license.txt'
)

$DevelopmentFiles = @(
    'nvngx_dlss.dll',
    'nvngx_dlssd.dll',
    'sl.common.dll',
    'sl.dlss.dll',
    'sl.dlss_d.dll',
    'sl.interposer.dll',
    'sl.pcl.dll',
    'sl.reflex.dll',
    'WinPixEventRuntime.dll',
    'nvngx_dlss.license.txt',
    'winpixeventruntime-LICENSE.md'
)

$MarkerPath = Join-Path $TargetDir '.version'
$ExpectedMarker = if ($Flat) {
    "version=$Version`nsha256=$ExpectedSha256`nmode=flat"
}
else {
    "version=$Version`nsha256=$ExpectedSha256"
}

function Test-BinariesUpToDate {
    if (-not (Test-Path -LiteralPath $MarkerPath -PathType Leaf)) {
        return $false
    }

    $markerText = ([System.IO.File]::ReadAllText($MarkerPath) -replace "`r`n", "`n").Trim()
    if ($markerText -ne $ExpectedMarker) {
        return $false
    }

    if ($Flat) {
        foreach ($file in $ProductionFiles) {
            if (-not (Test-Path -LiteralPath (Join-Path $TargetDir $file) -PathType Leaf)) {
                return $false
            }
        }
        return $true
    }

    $prodDir = Join-Path $TargetDir 'production'
    foreach ($file in $ProductionFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $prodDir $file) -PathType Leaf)) {
            return $false
        }
    }

    $devDir = Join-Path $TargetDir 'development'
    foreach ($file in $DevelopmentFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $devDir $file) -PathType Leaf)) {
            return $false
        }
    }

    return $true
}

if (-not $Force -and (Test-BinariesUpToDate)) {
    Write-Host "[Streamline] Binaries v$Version are up to date in $TargetDir"
    exit 0
}

$TempRoot = [System.IO.Path]::GetTempPath()
$Token = [System.Guid]::NewGuid().ToString('N')
$TempZip = Join-Path $TempRoot "streamline-sdk-v$Version-$Token.zip"
$TempExtract = Join-Path $TempRoot "streamline-extract-v$Version-$Token"

function Remove-TempPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        return
    }
    if (Test-Path -LiteralPath $Path) {
        try {
            Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
        }
        catch {
            Write-Warning "[Streamline] Could not remove temporary path '$Path': $($_.Exception.Message)"
        }
    }
}

try {
    Write-Host "[Streamline] Downloading v$Version from $DownloadUrl ..."
    try {
        [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
        $prevProgress = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try {
            $uri = [System.Uri]$DownloadUrl
            if ($uri.IsFile) {
                Copy-Item -LiteralPath $uri.LocalPath -Destination $TempZip -Force
            }
            else {
                Invoke-WebRequest -Uri $DownloadUrl -OutFile $TempZip -UseBasicParsing -TimeoutSec 300
            }
        }
        finally {
            $ProgressPreference = $prevProgress
        }
    }
    catch {
        $msg = "[Streamline] Failed to download $DownloadUrl : $($_.Exception.Message)"
        if ($ContinueOnNetworkError) {
            Write-Warning $msg
            exit 3
        }
        Write-Error $msg -ErrorAction Continue
        exit 1
    }

    if (-not (Test-Path -LiteralPath $TempZip -PathType Leaf)) {
        $msg = "[Streamline] Downloaded file not found: $TempZip"
        if ($ContinueOnNetworkError) {
            Write-Warning $msg
            exit 3
        }
        Write-Error $msg -ErrorAction Continue
        exit 1
    }

    Write-Host '[Streamline] Verifying SHA-256...'
    $actualSha256 = (Get-FileHash -LiteralPath $TempZip -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actualSha256 -ne $ExpectedSha256) {
        Write-Error "[Streamline] ERROR: SHA-256 mismatch! Expected $ExpectedSha256, got $actualSha256." -ErrorAction Continue
        exit 2
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stageProd = Join-Path $TempExtract 'production'
    $stageDev = Join-Path $TempExtract 'development'
    New-Item -ItemType Directory -Path $stageProd -Force | Out-Null
    if (-not $Flat) {
        New-Item -ItemType Directory -Path $stageDev -Force | Out-Null
    }

    if ($Flat) {
        Write-Host '[Streamline] Extracting required production binaries (flat layout)...'
    }
    else {
        Write-Host '[Streamline] Extracting required production and development binaries...'
    }
    $zip = $null
    try {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($TempZip)

        $entryMap = @{}
        foreach ($entry in $zip.Entries) {
            if ([string]::IsNullOrEmpty($entry.Name)) {
                continue
            }
            $normalized = $entry.FullName -replace '\\', '/'
            $entryMap[$normalized.ToLowerInvariant()] = $entry
        }

        $missing = New-Object System.Collections.Generic.List[string]

        foreach ($file in $ProductionFiles) {
            $rel = "bin/x64/$file"
            $key = $rel.ToLowerInvariant()
            if (-not $entryMap.ContainsKey($key)) {
                $missing.Add($rel)
                continue
            }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entryMap[$key], (Join-Path $stageProd $file), $true)
        }

        if (-not $Flat) {
            foreach ($file in $DevelopmentFiles) {
                $rel = "bin/x64/development/$file"
                $key = $rel.ToLowerInvariant()
                if (-not $entryMap.ContainsKey($key)) {
                    $missing.Add($rel)
                    continue
                }
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entryMap[$key], (Join-Path $stageDev $file), $true)
            }
        }

        if ($missing.Count -gt 0) {
            Write-Error "[Streamline] ERROR: Missing expected entries in archive: $($missing -join ', ')" -ErrorAction Continue
            exit 2
        }
    }
    catch {
        Write-Error "[Streamline] ERROR: Failed to extract archive: $($_.Exception.Message)" -ErrorAction Continue
        exit 2
    }
    finally {
        if ($null -ne $zip) {
            $zip.Dispose()
        }
    }

    if ($Flat) {
        New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
        foreach ($file in $ProductionFiles) {
            Copy-Item -LiteralPath (Join-Path $stageProd $file) -Destination (Join-Path $TargetDir $file) -Force
        }
        $stale = Join-Path $TargetDir 'NvLowLatencyVk.dll'
        if (Test-Path -LiteralPath $stale -PathType Leaf) {
            Remove-Item -LiteralPath $stale -Force
        }
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($MarkerPath, "$ExpectedMarker`n", $utf8NoBom)
        Write-Host "[Streamline] Ready: v$Version ($($ProductionFiles.Count) production files, flat) -> $TargetDir"
        exit 0
    }

    $destProd = Join-Path $TargetDir 'production'
    $destDev = Join-Path $TargetDir 'development'
    New-Item -ItemType Directory -Path $destProd -Force | Out-Null
    New-Item -ItemType Directory -Path $destDev -Force | Out-Null

    foreach ($file in $ProductionFiles) {
        Copy-Item -LiteralPath (Join-Path $stageProd $file) -Destination (Join-Path $destProd $file) -Force
    }
    foreach ($file in $DevelopmentFiles) {
        Copy-Item -LiteralPath (Join-Path $stageDev $file) -Destination (Join-Path $destDev $file) -Force
    }

    # Remove stale deprecated binaries if present from older SDK versions (e.g. NvLowLatencyVk.dll)
    foreach ($dir in @($destProd, $destDev)) {
        $stale = Join-Path $dir 'NvLowLatencyVk.dll'
        if (Test-Path -LiteralPath $stale -PathType Leaf) {
            Remove-Item -LiteralPath $stale -Force
        }
    }

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($MarkerPath, "$ExpectedMarker`n", $utf8NoBom)

    Write-Host "[Streamline] Ready: v$Version ($($ProductionFiles.Count) production + $($DevelopmentFiles.Count) development files) -> $TargetDir"
    exit 0
}
finally {
    Remove-TempPath $TempZip
    Remove-TempPath $TempExtract
}
