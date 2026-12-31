# Changelog

All notable changes to **Clip Cutter** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0-rc.4] - 2026-12-31

### Added
- **Multi-Track Audio Timeline, Live Preview & Stems Export (`AudioTrackGraphBuilder` + `AudioStemExporter` + `AudioPreviewCacheService`):**
  - Separate per-track audio waveforms on `TimelineControl` (e.g. Game + Microphone from ShadowPlay / OBS) with track headers, `Mute` / `Solo` toggles, `0–200%` volume control, smooth `Fade 0.35s` at effective clip boundaries, independent track edge trimming, and `Right-Drag` / `Shift+Drag` (or `M`) interval muting without cutting video.
  - External audio overlay (`.mp3`, `.wav`, `.flac`, `.m4a`, `.aac`, `.ogg`, `.opus`, `.wma`, `.mka`, `.aiff`) via `+ Добавить звук` or drag-and-drop onto the window, with free timeline placement, edge slip-trimming, and sample-accurate cached WAV alignment for live `libmpv` preview.
  - Flexible output routing: **«Свести в микс»** (single stereo mix), **«По дорожкам»** (preserve separate edited audio streams with track titles inside `MP4`/`MKV`/`MOV`/`WebM` for Premiere / DaVinci / Vegas, including across middle cuts and GPU video pipelines), or **«Без звука»**.
  - Single-pass **Audio Stems Export** (**«🎵 Сохранить дорожки в аудиофайлы»**) into separate `WAV`, `FLAC`, `MP3`, `M4A`, or `Opus` files (plus optional combined mix) with multi-file `CF_HDROP` clipboard copy (`Ctrl+V`).
- **Video Region Blur & Redaction (`BlurWindow` + `RegionCanvas` + `BlurFilter` + `BlurPreview`):**
  - Multi-region Gaussian blur (`1–100`) and opaque black redaction fill (`drawbox`) over custom rectangles or full screen across arbitrary `[От..До)` source-time intervals, marked directly on the video timeline and integrated with `Ctrl+Z` / `Ctrl+Y`.
  - In-memory-only frame preview in `BlurWindow` (no unredacted frames written to disk cache), live `libmpv` preview with automatic coordinate mapping for rotated (`90°`/`180°`/`270°`) videos, HDR10/HLG preservation & SDR tonemapping support, and full support across single-clip, middle-cut, `GIF`, `Merge`, and `PiP` exports.

## [1.0.0-rc.3] - 2026-12-28

### Added
- **In-App 1-Click Updater & Prerelease (RC) Channel:**
  - `GitHubReleaseService` now automatically tracks newer RC builds and final releases when running a prerelease (e.g. `rc.2 → rc.3 → 1.0.0`), plus an optional **«Проверять предрелизы (RC / beta)»** toggle in Settings for stable users.
  - Added **«⬇ Обновить сейчас»** / **«⬇ Скачать и обновить»** directly in the update banner and Settings: downloads `ClipCutter-vX.Y.Z-win-x64-setup.exe` with live progress, verifies SHA-256 against `SHA256SUMS.txt` from the same GitHub Release, launches Inno Setup in-place (`/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS`), and automatically restarts Clip Cutter.
- **Fallback Khronos Vulkan Loader (`fallback/vulkan-1.dll`) for Zero-Driver PCs:**
  - Bundled official Apache-2.0 Khronos/LunarG `vulkan-1.dll` (`1.4.370.0`) inside `fallback/vulkan-1.dll` and loaded **only** if `C:\Windows\System32\vulkan-1.dll` is absent — zero conflict with GPU drivers while guaranteeing `libmpv-2.dll` loads cleanly on VMs, RDP, fresh Windows installs, and older Intel GPUs.
- **1-Click `libmpv-2.dll` Auto-Recovery (`LibMpvInstallerService`):**
  - Added SHA-256 verified 1-click download & recovery for `libmpv-2.dll` right from the missing-libmpv banner, Settings, and First-Run Wizard.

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
