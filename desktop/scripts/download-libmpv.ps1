<#
.SYNOPSIS
    Downloads and verifies pinned universal x86_64 libmpv-2.dll (shinchiro/mpv-winbuild-cmake)
    compatible with all 64-bit x86 CPUs (does not require AVX2 / x86-64-v3)
    into desktop/native/win-x64/libmpv-2.dll.
#>
[CmdletBinding()]
param(
    [switch]$Force,
    [string]$OutputDir = "",
    [string]$ReleaseTag = "20261210",
    [string]$AssetName = "mpv-dev-x86_64-20261210-git-afd386480c.7z",
    [string]$ExpectedArchiveSha256 = "9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5",
    [string]$ExpectedDllSha256 = "0cdea144d82472c0fa7b74e6184d30cbea123d2bcad9f4f8dec9bded4fccb62a"
)

$ErrorActionPreference = 'Stop'

$desktopDir = Split-Path -Parent $PSScriptRoot
$nativeDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $desktopDir 'native\win-x64'
} else {
    $OutputDir
}
$dllPath = Join-Path $nativeDir 'libmpv-2.dll'

function Get-Sha256Lower([string]$path) {
    return (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

if ((Test-Path $dllPath) -and -not $Force) {
    $actualDllHash = Get-Sha256Lower $dllPath
    if ([string]::IsNullOrWhiteSpace($ExpectedDllSha256) -or $actualDllHash -eq $ExpectedDllSha256.ToLowerInvariant()) {
        Write-Host "Verified cached libmpv-2.dll at $dllPath (SHA-256: $actualDllHash)"
        exit 0
    }
    Write-Warning "Cached libmpv-2.dll hash mismatch (got $actualDllHash, expected $($ExpectedDllSha256.ToLowerInvariant())); re-downloading pinned release $ReleaseTag..."
}

New-Item -ItemType Directory -Force -Path $nativeDir | Out-Null

function Resolve-Extractor {
    $tarCmd = Get-Command 'tar.exe' -ErrorAction SilentlyContinue
    if ($tarCmd) {
        return @{ Kind = 'tar'; Path = $tarCmd.Source }
    }
    $sysTar = Join-Path $env:SystemRoot 'System32\tar.exe'
    if (Test-Path $sysTar) {
        return @{ Kind = 'tar'; Path = $sysTar }
    }
    $sevenZip = Get-Command '7z.exe' -ErrorAction SilentlyContinue
    if ($sevenZip) {
        return @{ Kind = '7z'; Path = $sevenZip.Source }
    }
    $pf7z = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
    if (Test-Path $pf7z) {
        return @{ Kind = '7z'; Path = $pf7z }
    }
    throw "Neither tar.exe nor 7z.exe was found on this system to extract .7z archive."
}

$extractor = Resolve-Extractor
$downloadUrl = "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/$ReleaseTag/$AssetName"
$headers = @{ 'User-Agent' = 'ClipCutter-Setup' }

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("clipcutter_libmpv_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $archivePath = Join-Path $tempDir $AssetName
    Write-Host "Downloading pinned libmpv ($ReleaseTag / $AssetName)..."

    $curlCmd = Get-Command 'curl.exe' -ErrorAction SilentlyContinue
    if ($curlCmd) {
        & $curlCmd.Source -fSL --retry 3 --retry-delay 2 -o $archivePath $downloadUrl
        if ($LASTEXITCODE -ne 0) {
            throw "curl failed with exit code $LASTEXITCODE"
        }
    } else {
        Invoke-WebRequest -Uri $downloadUrl -OutFile $archivePath -Headers $headers -UseBasicParsing
    }

    if (-not [string]::IsNullOrWhiteSpace($ExpectedArchiveSha256)) {
        $actualArchiveHash = Get-Sha256Lower $archivePath
        if ($actualArchiveHash -ne $ExpectedArchiveSha256.ToLowerInvariant()) {
            throw "Archive SHA-256 verification failed! Expected: $($ExpectedArchiveSha256.ToLowerInvariant()), Got: $actualArchiveHash"
        }
        Write-Host "Archive SHA-256 verified: $actualArchiveHash"
    }

    Write-Host "Extracting libmpv-2.dll using $($extractor.Kind) ($($extractor.Path))..."
    if ($extractor.Kind -eq 'tar') {
        & $extractor.Path -xf $archivePath -C $tempDir "libmpv-2.dll" 2>$null
        if ($LASTEXITCODE -ne 0) {
            & $extractor.Path -xf $archivePath -C $tempDir
            if ($LASTEXITCODE -ne 0) {
                throw "tar extraction failed with exit code $LASTEXITCODE"
            }
        }
    } else {
        & $extractor.Path e $archivePath "-o$tempDir" "libmpv-2.dll" -r -y | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "7z extraction failed with exit code $LASTEXITCODE"
        }
    }

    $extractedDll = Get-ChildItem -Path $tempDir -Recurse -Filter 'libmpv-2.dll' | Select-Object -First 1
    if (-not $extractedDll) {
        throw "libmpv-2.dll not found in extracted archive"
    }

    $actualDllHash = Get-Sha256Lower $extractedDll.FullName
    if (-not [string]::IsNullOrWhiteSpace($ExpectedDllSha256) -and $actualDllHash -ne $ExpectedDllSha256.ToLowerInvariant()) {
        throw "Extracted libmpv-2.dll SHA-256 mismatch! Expected: $($ExpectedDllSha256.ToLowerInvariant()), Got: $actualDllHash"
    }

    Copy-Item -Path $extractedDll.FullName -Destination $dllPath -Force
    Write-Host "Installed verified universal x86_64 libmpv-2.dll ($ReleaseTag) -> $dllPath ($([Math]::Round((Get-Item $dllPath).Length / 1MB, 1)) MB, SHA-256: $actualDllHash)"
}
finally {
    if (Test-Path $tempDir) {
        Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
    }
}
