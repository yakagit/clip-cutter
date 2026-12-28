<#
.SYNOPSIS
    Downloads and verifies pinned FFmpeg & FFprobe 9.1 essentials (GyanD/codexffmpeg)
    for Windows x64 into desktop/native/win-x64/ffmpeg.exe and ffprobe.exe.
#>
[CmdletBinding()]
param(
    [switch]$Force,
    [string]$OutputDir = "",
    [string]$ReleaseTag = "9.1",
    [string]$AssetName = "ffmpeg-9.1-essentials_build.7z",
    [string]$ExpectedArchiveSha256 = "835b9a733445ba7a56a37a26cf7bde84e2f3ce7da2a8ec984276bb2abb1b922c",
    [string]$ExpectedFfmpegSha256 = "ed8f66cb877087a96f5bbb40a2944f0e764f2ad8870d5cb647360d912e62bc07",
    [string]$ExpectedFfprobeSha256 = "df0199f606faa88e9ad192732a7c3987acfb647663534c297772e17730611a08"
)

$ErrorActionPreference = 'Stop'

$desktopDir = Split-Path -Parent $PSScriptRoot
$nativeDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $desktopDir 'native\win-x64'
} else {
    $OutputDir
}
$ffmpegPath = Join-Path $nativeDir 'ffmpeg.exe'
$ffprobePath = Join-Path $nativeDir 'ffprobe.exe'

function Get-Sha256Lower([string]$path) {
    return (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

if ((Test-Path $ffmpegPath) -and (Test-Path $ffprobePath) -and -not $Force) {
    $actualFfHash = Get-Sha256Lower $ffmpegPath
    $actualProbeHash = Get-Sha256Lower $ffprobePath
    $ffOk = [string]::IsNullOrWhiteSpace($ExpectedFfmpegSha256) -or $actualFfHash -eq $ExpectedFfmpegSha256.ToLowerInvariant()
    $probeOk = [string]::IsNullOrWhiteSpace($ExpectedFfprobeSha256) -or $actualProbeHash -eq $ExpectedFfprobeSha256.ToLowerInvariant()
    if ($ffOk -and $probeOk) {
        Write-Host "Verified cached ffmpeg.exe & ffprobe.exe at $nativeDir (SHA-256: ffmpeg=$actualFfHash, ffprobe=$actualProbeHash)"
        exit 0
    }
    Write-Warning "Cached FFmpeg binaries hash mismatch; re-downloading pinned release $ReleaseTag..."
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
$downloadUrl = "https://github.com/GyanD/codexffmpeg/releases/download/$ReleaseTag/$AssetName"
$headers = @{ 'User-Agent' = 'ClipCutter-Setup' }

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("clipcutter_ffmpeg_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $archivePath = Join-Path $tempDir $AssetName
    Write-Host "Downloading pinned FFmpeg ($ReleaseTag / $AssetName)..."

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

    Write-Host "Extracting ffmpeg.exe & ffprobe.exe using $($extractor.Kind) ($($extractor.Path))..."
    if ($extractor.Kind -eq 'tar') {
        & $extractor.Path -xf $archivePath -C $tempDir
        if ($LASTEXITCODE -ne 0) {
            throw "tar extraction failed with exit code $LASTEXITCODE"
        }
    } else {
        & $extractor.Path e $archivePath "-o$tempDir" "ffmpeg.exe" "ffprobe.exe" -r -y | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "7z extraction failed with exit code $LASTEXITCODE"
        }
    }

    $extractedFf = Get-ChildItem -Path $tempDir -Recurse -Filter 'ffmpeg.exe' | Select-Object -First 1
    $extractedProbe = Get-ChildItem -Path $tempDir -Recurse -Filter 'ffprobe.exe' | Select-Object -First 1
    if (-not $extractedFf -or -not $extractedProbe) {
        throw "ffmpeg.exe or ffprobe.exe not found in extracted archive"
    }

    $actualFfHash = Get-Sha256Lower $extractedFf.FullName
    $actualProbeHash = Get-Sha256Lower $extractedProbe.FullName

    if (-not [string]::IsNullOrWhiteSpace($ExpectedFfmpegSha256) -and $actualFfHash -ne $ExpectedFfmpegSha256.ToLowerInvariant()) {
        throw "Extracted ffmpeg.exe SHA-256 mismatch! Expected: $($ExpectedFfmpegSha256.ToLowerInvariant()), Got: $actualFfHash"
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedFfprobeSha256) -and $actualProbeHash -ne $ExpectedFfprobeSha256.ToLowerInvariant()) {
        throw "Extracted ffprobe.exe SHA-256 mismatch! Expected: $($ExpectedFfprobeSha256.ToLowerInvariant()), Got: $actualProbeHash"
    }

    Copy-Item -Path $extractedFf.FullName -Destination $ffmpegPath -Force
    Copy-Item -Path $extractedProbe.FullName -Destination $ffprobePath -Force

    Write-Host "Installed verified FFmpeg ${ReleaseTag}:"
    Write-Host "  ffmpeg.exe  -> $ffmpegPath ($([Math]::Round((Get-Item $ffmpegPath).Length / 1MB, 1)) MB, SHA-256: $actualFfHash)"
    Write-Host "  ffprobe.exe -> $ffprobePath ($([Math]::Round((Get-Item $ffprobePath).Length / 1MB, 1)) MB, SHA-256: $actualProbeHash)"
}
finally {
    if (Test-Path $tempDir) {
        Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
    }
}
