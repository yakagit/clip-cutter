<#
.SYNOPSIS
    Downloads and verifies pinned official Khronos/LunarG Vulkan Loader (vulkan-1.dll, x64, Apache-2.0)
    into desktop/native/win-x64/fallback/vulkan-1.dll.
    Loaded ONLY as a fallback when C:\Windows\System32\vulkan-1.dll is absent (e.g. VMs, RDP, old Intel GPUs).
#>
[CmdletBinding()]
param(
    [switch]$Force,
    [string]$OutputDir = "",
    [string]$VulkanVersion = "1.4.370.0",
    [string]$ExpectedArchiveSha256 = "c6da9e9a9cd77302e93fa4d1c5e1bbe7587abad80108d5dbebebe0d9ee9dd82f",
    [string]$ExpectedDllSha256 = "9498883131ff5cf0519700bdcda52713c917b2355cc277af8fade5fd2fe45969"
)

$ErrorActionPreference = 'Stop'

$desktopDir = Split-Path -Parent $PSScriptRoot
$fallbackDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $desktopDir 'native\win-x64\fallback'
} else {
    $OutputDir
}
$dllPath = Join-Path $fallbackDir 'vulkan-1.dll'

function Get-Sha256Lower([string]$path) {
    return (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

if ((Test-Path $dllPath) -and -not $Force) {
    $actualDllHash = Get-Sha256Lower $dllPath
    if ([string]::IsNullOrWhiteSpace($ExpectedDllSha256) -or $actualDllHash -eq $ExpectedDllSha256.ToLowerInvariant()) {
        Write-Host "Verified cached fallback vulkan-1.dll at $dllPath (SHA-256: $actualDllHash)"
        exit 0
    }
    Write-Warning "Cached fallback vulkan-1.dll hash mismatch; re-downloading pinned VulkanRT $VulkanVersion..."
}

New-Item -ItemType Directory -Force -Path $fallbackDir | Out-Null

$assetName = "VulkanRT-X64-$VulkanVersion-Components.zip"
$downloadUrl = "https://sdk.lunarg.com/sdk/download/$VulkanVersion/windows/$assetName"
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("clipcutter_vulkan_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $archivePath = Join-Path $tempDir $assetName
    Write-Host "Downloading official Khronos/LunarG VulkanRT ($VulkanVersion / $assetName)..."

    $curlCmd = Get-Command 'curl.exe' -ErrorAction SilentlyContinue
    if ($curlCmd) {
        & $curlCmd.Source -fSL --retry 3 --retry-delay 2 -o $archivePath $downloadUrl
        if ($LASTEXITCODE -ne 0) {
            throw "curl failed with exit code $LASTEXITCODE"
        }
    } else {
        Invoke-WebRequest -Uri $downloadUrl -OutFile $archivePath -UseBasicParsing
    }

    $actualArchiveHash = Get-Sha256Lower $archivePath
    if (-not [string]::IsNullOrWhiteSpace($ExpectedArchiveSha256) -and $actualArchiveHash -ne $ExpectedArchiveSha256.ToLowerInvariant()) {
        throw "VulkanRT archive SHA-256 mismatch! Expected: $($ExpectedArchiveSha256.ToLowerInvariant()), Got: $actualArchiveHash"
    }
    Write-Host "Archive SHA-256: $actualArchiveHash"

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        # Pick specifically the 64-bit x64/vulkan-1.dll (avoid x86/32-bit copy if present)
        $entry = $zip.Entries | Where-Object {
            $_.FullName -match '(^|/|\\)x64(/|\\)vulkan-1\.dll$'
        } | Select-Object -First 1

        if (-not $entry) {
            $entry = $zip.Entries | Where-Object {
                $_.Name -ieq 'vulkan-1.dll' -and $_.FullName -notmatch 'x86|Win32|32'
            } | Select-Object -First 1
        }

        if (-not $entry) {
            $names = ($zip.Entries | Select-Object -ExpandProperty FullName) -join ', '
            throw "x64 vulkan-1.dll not found inside $assetName. Entries: $names"
        }

        Write-Host "Extracting $($entry.FullName)..."
        $extractedPath = Join-Path $tempDir 'vulkan-1.dll'
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $extractedPath, $true)
    }
    finally {
        $zip.Dispose()
    }

    $actualDllHash = Get-Sha256Lower $extractedPath
    if (-not [string]::IsNullOrWhiteSpace($ExpectedDllSha256) -and $actualDllHash -ne $ExpectedDllSha256.ToLowerInvariant()) {
        throw "Extracted vulkan-1.dll SHA-256 mismatch! Expected: $($ExpectedDllSha256.ToLowerInvariant()), Got: $actualDllHash"
    }

    Copy-Item -Path $extractedPath -Destination $dllPath -Force
    Write-Host "Installed verified fallback vulkan-1.dll ($VulkanVersion) -> $dllPath ($([Math]::Round((Get-Item $dllPath).Length / 1MB, 2)) MB, SHA-256: $actualDllHash)"
}
finally {
    if (Test-Path $tempDir) {
        Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
    }
}
