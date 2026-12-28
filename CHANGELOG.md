# Changelog

All notable changes to **Clip Cutter** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0-rc.2] - 2026-12-28

### Added
- **Bundled FFmpeg & FFprobe 9.1 Out-of-the-Box:**
  - Both the Windows Installer and Portable ZIP now include SHA-256 verified `ffmpeg.exe` and `ffprobe.exe` (FFmpeg 9.1 essentials) right alongside `ClipCutter.exe` — zero console commands or external setup required.
  - Added `desktop/scripts/download-ffmpeg.ps1` with pinned SHA-256 verification for archive and extracted binaries.
- **One-Click Auto-Recovery & Edge-Case Protection (`FfmpegInstallerService` + `FfmpegSetupDialogWindow`):**
  - If `ffmpeg.exe` / `ffprobe.exe` are ever missing, quarantined by antivirus, or a user extracts only `ClipCutter.exe`, Clip Cutter now shows a friendly one-click recovery dialog (with live download progress, SHA-256 verification, and cancellation) instead of a raw `FileNotFoundException` stack trace, and automatically retries opening the selected video immediately after installation.
  - Added non-blocking warning banners in `MainWindow` when `FFmpeg` or `libmpv-2.dll` is missing, plus direct jump to **Settings → Tools & GPU**.
  - Added direct in-app FFmpeg download with progress bar in Settings and First-Run Wizard (no WinGet, no admin rights, no app restart required), plus warnings for broken custom paths.
  - Dragging a folder onto the main window now adds it as an active watched folder; dragging unsupported files shows a clear status message.

### Improved
- **Zero-Restart External PATH & Antivirus Recovery:**
  - `FfmpegLocator` now checks `%LocalAppData%\ClipCutter\bin` and fresh Windows User/Machine registry `PATH`, and handles `Win32Exception` launch failures (e.g. antivirus block) cleanly via `FfmpegMissingException`.
- **Human-Friendly Video Read Errors:**
  - `FfprobeService` now detects 0-byte files and translates common FFmpeg errors (`moov atom not found`, `Permission denied`, `Invalid data`) into plain-language messages (for example, when a recording is still in progress).

## [1.0.0-rc.1] - 2026-12-28

### Added
- **Middle-Cut Timeline Editing & Undo/Redo:**
  - Direct **Keep selection** / **Cut selected range** ("Удалить выделенное") actions on the main timeline with live cut-skipping playback, **±1s Splice Preview** ("Стык ±1с"), and `Ctrl+Z` / `Ctrl+Y` undo/redo.
  - Boundary frame preview while dragging `[In]` / `[Out]` markers and accurate encoding by default.
- **GitHub Releases Update Checker:**
  - Background startup check via GitHub Releases API (`GitHubReleaseService` with SemVer comparison, `ETag`/`304`, rate-limit handling, Windows x64 asset verification, and separate `update-state.json` cache).
  - Non-blocking notification banner (*Open release*, *Later*, *Skip this version*) plus manual *Check now* and auto-check toggle in Settings.
- **Desktop Video Editor (Avalonia 12 + FluentAvalonia 3 + .NET 10 LTS):**
  - Built-in `libmpv` playback with automatic renderer fallback (`gpu-next/d3d11` → `gpu/d3d11` → `gpu/opengl` → `opengl/cpu`), frame-stepping, speed controls, and `[In..Out]` loop mode.
  - Custom Skia timeline control (60–144 FPS) with cached filmstrip thumbnails, audio waveform visualization, zoom, and draggable `[In]` / `[Out]` handles.
- **Multi-Vendor Hardware Acceleration & Fallback:**
  - `HardwareCapabilitiesService` with automatic detection and 1-frame smoke-testing for NVIDIA NVENC, AMD AMF, Intel QSV, CUDA pipeline, and CPU software encoders.
  - Cascading runtime fallback from CUDA Full → CPU decode + HW encode → CPU software encoding.
- **Flexible Export Formats, Codecs, Resolution & HDR:**
  - Containers: `MP4`, `MKV`, `WebM`, `MOV`, `GIF`, and `Same as source` with live compatibility checks (`FormatCompatibility`).
  - Video codecs: `H.264`, `HEVC (H.265)`, `AV1`, `VP9`, `Apple ProRes 422`, `Stream Copy`, and `Hybrid Copy (video copy + audio mix)`.
  - Audio codecs: `AAC`, `Opus`, `MP3`, `FLAC`, `Copy`, plus multi-track selection and mixing.
  - Resolution presets (`Original`, `4K`, `1440p`, `1080p`, `720p`, `480p`, `1080×1920`, `720×1280`, `1080×1080`, `Custom W×H` with aspect ratio lock), `Fit` / `Pad` / `Crop` / `Stretch` modes, FPS selection, target file size (MiB) with reachability assessment and corrective pass, and HDR 10-bit preservation / SDR tonemapping.
- **Multi-Clip Merge & Picture-in-Picture (PiP / Overlay):**
  - Dedicated Merge & PiP window (`ComposeWindow`) with strict timecode/range validation and live transition-aware duration calculation.
  - Safe lossless `concat` demuxer strictly for untrimmed compatible clips (verified post-export with automatic universal fallback) and universal `filter_complex` normalization with `apad`/`atrim` duration alignment, `anullsrc` silence synthesis, and smooth `xfade` / `acrossfade` transitions.
  - Multi-layer PiP overlay (1..N overlays) with corner/custom positioning, scaling, opacity, appearance intervals (`between(t,...)`), and audio mixing (`adelay` + `amix`).
- **Multi-Folder Library, First-Run Wizard & Settings:**
  - Multi-folder watching (`ActiveFoldersWatcher` with debounced `FileSystemWatcher`), per-folder subfolder toggle, output directory exclusion, folder filter, search, and sorting.
  - 3-step First-Run Wizard and Settings window with isolated draft GPU/tool diagnostics, custom tool paths, and hidden one-click FFmpeg installation via WinGet.
- **Reliability, Safety & Release Tooling:**
  - Atomic non-overwriting output publishing via unique temp files (`File.Move(..., overwrite: false)`), frame-accurate trim boundaries, strict custom audio track selection, and sanitized error log export (`ErrorDialogWindow`).
  - Pinned SHA-256 verified `libmpv-2.dll` download, `THIRD-PARTY-NOTICES.md`, PDB-free portable ZIP and per-user Inno Setup installer, and 90-test CI & Release GitHub Actions workflows.
