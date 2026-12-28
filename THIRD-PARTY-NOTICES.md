# Third-Party Software Notices and Licenses

Clip Cutter itself is licensed under the **MIT License** (see [LICENSE](LICENSE)).

Binary distributions of Clip Cutter (Windows Installer and Portable ZIP) include or dynamically interface with the following third-party components.

---

## 1. .NET Runtime and Libraries
- **Project:** [.NET](https://github.com/dotnet/runtime)
- **License:** MIT License
- **Copyright:** .NET Foundation and Contributors

## 2. Avalonia UI & SkiaSharp
- **Projects:** [Avalonia](https://github.com/AvaloniaUI/Avalonia), [SkiaSharp](https://github.com/mono/SkiaSharp), [HarfBuzzSharp](https://github.com/mono/SkiaSharp)
- **License:** MIT License (Skia engine: BSD-3-Clause; HarfBuzz: Old MIT)
- **Copyright:** AvaloniaUI OÜ, Microsoft Corporation, Google Inc., and respective contributors

## 3. FluentAvaloniaUI
- **Project:** [FluentAvalonia](https://github.com/amwx/FluentAvalonia)
- **License:** MIT License
- **Copyright:** amwx and Contributors

## 4. CommunityToolkit.Mvvm
- **Project:** [.NET Community Toolkit](https://github.com/CommunityToolkit/dotnet)
- **License:** MIT License
- **Copyright:** .NET Foundation and Contributors

## 5. libmpv (`libmpv-2.dll`)
- **Project:** [mpv](https://github.com/mpv-player/mpv)
- **Windows Build Source:** [shinchiro/mpv-winbuild-cmake](https://github.com/shinchiro/mpv-winbuild-cmake)
- **Pinned Release Tag:** `20261210` (`mpv-dev-x86_64-20261210-git-afd386480c.7z`)
- **License:** GPLv2+ / LGPLv2.1+ depending on build configuration and linked libraries (see [mpv Copyright](https://github.com/mpv-player/mpv/blob/master/Copyright) and [FFmpeg Legal](https://ffmpeg.org/legal.html)).
- **Source Code Availability:** Complete build scripts, configuration, and upstream source references for the bundled `libmpv-2.dll` are published at `https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210`. Clip Cutter dynamically loads `libmpv-2.dll` at runtime via its C API. Users may replace `libmpv-2.dll` with their own compatible build via **Settings → Tools & GPU → libmpv-2.dll** or in the application directory.
- **Note for Binary Distributors:** Standard `shinchiro/mpv-winbuild-cmake` builds include GPL-licensed components (e.g., FFmpeg GPL codecs/filters). When redistributing compiled Clip Cutter packages containing a GPL build of `libmpv-2.dll`, ensure compliance with the applicable GPL obligations (including providing corresponding source code and license texts) or substitute an LGPL-only build of `libmpv-2.dll`.

## 6. FFmpeg and FFprobe (`ffmpeg.exe`, `ffprobe.exe`)
- **Project:** [FFmpeg](https://ffmpeg.org/)
- **Windows Build Source:** [GyanD/codexffmpeg](https://github.com/GyanD/codexffmpeg)
- **Pinned Release Tag:** `9.1` (`ffmpeg-9.1-essentials_build.7z` / `ffmpeg-9.1-essentials_build.zip`)
- **License:** GPLv3+ / LGPLv2.1+ depending on build configuration and linked libraries (see [FFmpeg Legal](https://ffmpeg.org/legal.html)).
- **Source Code Availability:** Official build information and upstream source references for the bundled `ffmpeg.exe` and `ffprobe.exe` are published at `https://github.com/GyanD/codexffmpeg/releases/tag/9.1` and `https://ffmpeg.org/download.html`. Clip Cutter invokes `ffmpeg.exe` and `ffprobe.exe` strictly as separate external command-line processes. Users may replace `ffmpeg.exe` and `ffprobe.exe` with their own compatible builds via **Settings → Tools & GPU** or in the application directory.

## 7. Khronos Vulkan Loader (`fallback/vulkan-1.dll`)
- **Project:** [KhronosGroup/Vulkan-Loader](https://github.com/KhronosGroup/Vulkan-Loader) (via [LunarG Vulkan Runtime](https://vulkan.lunarg.com/sdk/home))
- **Pinned Version:** `1.4.370.0` (`VulkanRT-X64-1.4.370.0-Components.zip`, `x64/vulkan-1.dll`)
- **License:** Apache License 2.0
- **Usage:** Placed in `fallback/vulkan-1.dll` and loaded **only** if the operating system does not provide `C:\Windows\System32\vulkan-1.dll` (for example on virtual machines, RDP sessions, or older integrated GPUs without Vulkan drivers), ensuring `libmpv-2.dll` loads cleanly without interfering with installed GPU drivers.
