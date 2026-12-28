<#
.SYNOPSIS
    Creates Desktop & Start Menu shortcuts for Clip Cutter and optionally registers
    "Открыть в Clip Cutter" in the Windows Explorer context menu for video files (HKCU, no admin needed).
#>
[CmdletBinding()]
param(
    [string]$ExePath = "",
    [switch]$RegisterContextMenu,
    [switch]$UnregisterContextMenu
)

$ErrorActionPreference = 'Stop'

$desktopDir = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $desktopDir 'publish\win-x64\ClipCutter.exe'
}
$ExePath = [System.IO.Path]::GetFullPath($ExePath)

if (-not (Test-Path $ExePath)) {
    throw "ClipCutter.exe not found at $ExePath. Run publish first."
}

$wsh = New-Object -ComObject WScript.Shell

function New-AppShortcut([string]$ShortcutPath) {
    $sc = $wsh.CreateShortcut($ShortcutPath)
    $sc.TargetPath = $ExePath
    $sc.WorkingDirectory = Split-Path -Parent $ExePath
    $sc.Description = "Clip Cutter — быстрая обрезка и GPU-оптимизация видео"
    $sc.IconLocation = "$ExePath,0"
    $sc.Save()
    Write-Host "Created shortcut: $ShortcutPath"
}

$desktopShortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Clip Cutter.lnk'
$startMenuDir = Join-Path ([Environment]::GetFolderPath('Programs')) 'Clip Cutter'
New-Item -ItemType Directory -Force -Path $startMenuDir | Out-Null
$startMenuShortcut = Join-Path $startMenuDir 'Clip Cutter.lnk'

New-AppShortcut $desktopShortcut
New-AppShortcut $startMenuShortcut

$videoExts = @('.mp4', '.mkv', '.mov', '.avi', '.webm', '.ts', '.m4v')

if ($UnregisterContextMenu) {
    foreach ($ext in $videoExts) {
        $key = "HKCU:\Software\Classes\SystemFileAssociations\$ext\shell\ClipCutter"
        if (Test-Path $key) {
            Remove-Item -Path $key -Recurse -Force
        }
    }
    Write-Host "Removed Explorer context menu entries."
}
elseif ($RegisterContextMenu) {
    foreach ($ext in $videoExts) {
        $shellKey = "HKCU:\Software\Classes\SystemFileAssociations\$ext\shell\ClipCutter"
        $cmdKey = "$shellKey\command"
        New-Item -Path $cmdKey -Force | Out-Null
        Set-ItemProperty -Path $shellKey -Name '(Default)' -Value 'Открыть в Clip Cutter'
        Set-ItemProperty -Path $shellKey -Name 'Icon' -Value "`"$ExePath`",0"
        Set-ItemProperty -Path $cmdKey -Name '(Default)' -Value "`"$ExePath`" `"%1`""
    }
    Write-Host "Registered 'Открыть в Clip Cutter' in Explorer context menu (HKCU)."
}
