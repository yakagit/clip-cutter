using System.Diagnostics;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed class FfmpegMissingException : FileNotFoundException
{
    public bool MissingFfmpeg { get; }
    public bool MissingFfprobe { get; }
    public string? ConfiguredCustomFfmpegPath { get; }
    public string? ConfiguredCustomFfprobePath { get; }
    public bool BlockedBySystemOrAntivirus { get; }

    public FfmpegMissingException(
        string message,
        bool missingFfmpeg = true,
        bool missingFfprobe = true,
        string? configuredCustomFfmpegPath = null,
        string? configuredCustomFfprobePath = null,
        bool blockedBySystemOrAntivirus = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        MissingFfmpeg = missingFfmpeg;
        MissingFfprobe = missingFfprobe;
        ConfiguredCustomFfmpegPath = configuredCustomFfmpegPath;
        ConfiguredCustomFfprobePath = configuredCustomFfprobePath;
        BlockedBySystemOrAntivirus = blockedBySystemOrAntivirus;
    }
}

public sealed record ToolDiagnostics(
    ToolPaths Paths,
    string? FfmpegVersion,
    string? FfprobeVersion,
    long? LibMpvSizeBytes,
    string FfmpegSourceLabel = "",
    string? CustomPathWarning = null);

public static class FfmpegLocator
{
    private static readonly Lock SyncLock = new();
    private static ToolPaths? _cached;

    private static string? _customFfmpegPath;
    private static string? _customFfprobePath;
    private static string? _customLibMpvPath;

    /// <summary>
    /// Writable per-user directory where Clip Cutter stores auto-downloaded FFmpeg/FFprobe binaries.
    /// </summary>
    public static string ManagedBinDirectory
    {
        get
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(AppContext.BaseDirectory, "bin")
                : Path.Combine(localAppData, "ClipCutter", "bin");
        }
    }

    /// <summary>
    /// Writable per-user directory where Clip Cutter stores auto-downloaded native libraries (libmpv-2.dll).
    /// </summary>
    public static string ManagedNativeDirectory
    {
        get
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(AppContext.BaseDirectory, "native")
                : Path.Combine(localAppData, "ClipCutter", "native");
        }
    }

    /// <summary>
    /// Locates the bundled fallback Khronos vulkan-1.dll (used ONLY when System32\vulkan-1.dll is absent).
    /// </summary>
    public static string? LocateFallbackVulkanLoader()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "fallback", "vulkan-1.dll"),
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "fallback", "vulkan-1.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "native", "win-x64", "fallback", "vulkan-1.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "native", "win-x64", "fallback", "vulkan-1.dll")),
            Path.Combine(ManagedNativeDirectory, "fallback", "vulkan-1.dll")
        };

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }

        return null;
    }

    public static void SetCustomPaths(string? ffmpegPath, string? ffprobePath, string? libMpvPath)
    {
        lock (SyncLock)
        {
            _customFfmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? null : ffmpegPath.Trim();
            _customFfprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? null : ffprobePath.Trim();
            _customLibMpvPath = string.IsNullOrWhiteSpace(libMpvPath) ? null : libMpvPath.Trim();
            _cached = null;
        }
        HardwareCapabilitiesService.InvalidateCache();
    }

    public static void InvalidateCache()
    {
        lock (SyncLock)
        {
            _cached = null;
        }
    }

    public static ToolPaths Locate(bool forceRefresh = false)
    {
        lock (SyncLock)
        {
            if (_cached is not null && !forceRefresh)
                return _cached;

            var (ffmpeg, ffprobe) = LocateFfmpegPair(_customFfmpegPath, _customFfprobePath);
            var libMpv = LocateLibMpv(_customLibMpvPath);
            _cached = new ToolPaths(ffmpeg, ffprobe, libMpv);
            return _cached;
        }
    }

    /// <summary>
    /// Locates tool binaries using temporary draft overrides without mutating global locator state.
    /// </summary>
    public static ToolPaths LocateWithOverrides(string? customFfmpeg, string? customFfprobe, string? customLibMpv)
    {
        var ff = string.IsNullOrWhiteSpace(customFfmpeg) ? null : customFfmpeg.Trim();
        var pr = string.IsNullOrWhiteSpace(customFfprobe) ? null : customFfprobe.Trim();
        var mpv = string.IsNullOrWhiteSpace(customLibMpv) ? null : customLibMpv.Trim();

        var (ffmpeg, ffprobe) = LocateFfmpegPair(ff, pr);
        var libMpv = LocateLibMpv(mpv);
        return new ToolPaths(ffmpeg, ffprobe, libMpv);
    }

    public static (string Ffmpeg, string Ffprobe) RequireFfmpeg()
    {
        var paths = Locate();
        if (!paths.HasFfmpegPair)
        {
            // Re-scan once (picks up binaries installed externally or restored by antivirus without requiring restart)
            paths = Locate(forceRefresh: true);
        }

        if (!paths.HasFfmpegPair)
        {
            string? customFf;
            string? customPr;
            lock (SyncLock)
            {
                customFf = _customFfmpegPath;
                customPr = _customFfprobePath;
            }

            var missingDetail = (!paths.HasFfmpeg, !paths.HasFfprobe) switch
            {
                (true, true) => "Компоненты FFmpeg и FFprobe не найдены.",
                (true, false) => "Компонент FFmpeg (ffmpeg.exe) не найден.",
                (false, true) => "Компонент FFprobe (ffprobe.exe) не найден.",
                _ => "Компоненты FFmpeg / FFprobe не найдены."
            };

            throw new FfmpegMissingException(
                $"{missingDetail} Установите их в один клик прямо из Clip Cutter или укажите путь в Настройках.",
                missingFfmpeg: !paths.HasFfmpeg,
                missingFfprobe: !paths.HasFfprobe,
                configuredCustomFfmpegPath: customFf,
                configuredCustomFfprobePath: customPr);
        }

        return (paths.FfmpegPath!, paths.FfprobePath!);
    }

    public static async Task<ToolDiagnostics> DiagnoseAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        string? customFf;
        string? customPr;
        string? customMpv;
        lock (SyncLock)
        {
            customFf = _customFfmpegPath;
            customPr = _customFfprobePath;
            customMpv = _customLibMpvPath;
        }
        var paths = Locate(forceRefresh);
        return await DiagnosePathsAsync(paths, customFf, customPr, customMpv, ct).ConfigureAwait(false);
    }

    public static async Task<ToolDiagnostics> DiagnoseWithOverridesAsync(
        string? customFfmpeg,
        string? customFfprobe,
        string? customLibMpv,
        CancellationToken ct = default)
    {
        var paths = LocateWithOverrides(customFfmpeg, customFfprobe, customLibMpv);
        return await DiagnosePathsAsync(paths, customFfmpeg, customFfprobe, customLibMpv, ct).ConfigureAwait(false);
    }

    private static async Task<ToolDiagnostics> DiagnosePathsAsync(
        ToolPaths paths,
        string? customFfmpeg,
        string? customFfprobe,
        string? customLibMpv,
        CancellationToken ct)
    {
        string? ffVer = null;
        string? probeVer = null;

        if (paths.HasFfmpeg)
            ffVer = await ReadFirstLineVersionAsync(paths.FfmpegPath!, ct).ConfigureAwait(false);
        if (paths.HasFfprobe)
            probeVer = await ReadFirstLineVersionAsync(paths.FfprobePath!, ct).ConfigureAwait(false);

        long? mpvSize = null;
        if (paths.HasLibMpv)
        {
            try { mpvSize = new FileInfo(paths.LibMpvPath!).Length; }
            catch (Exception ex) { AppLogger.Debug("FfmpegLocator", $"Failed to stat libmpv: {ex.Message}"); }
        }

        var sourceLabel = DescribeFfmpegSource(paths.FfmpegPath, customFfmpeg);
        var customWarning = BuildCustomPathWarning(customFfmpeg, customFfprobe, customLibMpv);

        return new ToolDiagnostics(paths, ffVer, probeVer, mpvSize, sourceLabel, customWarning);
    }

    public static string DescribeFfmpegSource(string? resolvedFfmpegPath, string? customFfmpegPath = null)
    {
        if (string.IsNullOrWhiteSpace(resolvedFfmpegPath))
            return string.Empty;

        try
        {
            var fullResolved = Path.GetFullPath(resolvedFfmpegPath);
            if (!string.IsNullOrWhiteSpace(customFfmpegPath) &&
                File.Exists(customFfmpegPath) &&
                string.Equals(fullResolved, Path.GetFullPath(customFfmpegPath.Trim()), StringComparison.OrdinalIgnoreCase))
            {
                return "указан вручную";
            }

            var appDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            var resolvedDir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(fullResolved) ?? "");
            if (string.Equals(resolvedDir, appDir, StringComparison.OrdinalIgnoreCase))
                return "встроен в Clip Cutter";

            var managedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ManagedBinDirectory));
            if (string.Equals(resolvedDir, managedDir, StringComparison.OrdinalIgnoreCase))
                return "установлен автоматически";

            return "системный (PATH / WinGet)";
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? BuildCustomPathWarning(string? customFfmpeg, string? customFfprobe, string? customLibMpv)
    {
        var missing = new List<string>();
        if (!string.IsNullOrWhiteSpace(customFfmpeg) && !File.Exists(customFfmpeg.Trim()))
            missing.Add($"ffmpeg.exe ({customFfmpeg.Trim()})");
        if (!string.IsNullOrWhiteSpace(customFfprobe) && !File.Exists(customFfprobe.Trim()))
            missing.Add($"ffprobe.exe ({customFfprobe.Trim()})");
        if (!string.IsNullOrWhiteSpace(customLibMpv) && !File.Exists(customLibMpv.Trim()))
            missing.Add($"libmpv-2.dll ({customLibMpv.Trim()})");

        return missing.Count == 0
            ? null
            : $"⚠ Указанный вручную путь не найден: {string.Join(", ", missing)}. Используется автопоиск.";
    }

    /// <summary>
    /// Downloads and installs verified FFmpeg &amp; FFprobe directly into per-user AppData
    /// without requiring WinGet, administrator privileges, or restarting Clip Cutter.
    /// </summary>
    public static async Task<FfmpegInstallResult> InstallFfmpegAsync(
        IProgress<FfmpegInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        using var installer = new FfmpegInstallerService();
        return await installer.InstallAsync(progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads and installs verified universal x86_64 libmpv-2.dll directly into per-user AppData.
    /// </summary>
    public static async Task<LibMpvInstallResult> InstallLibMpvAsync(
        IProgress<LibMpvInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        using var installer = new LibMpvInstallerService();
        return await installer.InstallAsync(progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Legacy fallback: installs Gyan.FFmpeg via WinGet in a strictly hidden process (no terminal window popup).
    /// </summary>
    public static async Task<(bool Success, string Message)> InstallFfmpegViaWingetAsync(CancellationToken ct = default)
    {
        var winget = FindOnPath("winget.exe");
        if (winget is null)
            return (false, "WinGet (winget.exe) не найден в системе. Используйте встроенную автоустановку FFmpeg или укажите путь в Настройках.");

        var psi = new ProcessStartInfo
        {
            FileName = winget,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--id");
        psi.ArgumentList.Add("Gyan.FFmpeg");
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("--accept-package-agreements");
        psi.ArgumentList.Add("--accept-source-agreements");
        psi.ArgumentList.Add("--disable-interactivity");

        try
        {
            AppLogger.Info("ToolSetup", "Starting hidden WinGet install of Gyan.FFmpeg...");
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "Не удалось запустить winget.exe.");

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch (Exception ex) { AppLogger.Debug("ToolSetup", $"Kill winget failed: {ex.Message}"); }
            });

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            var refreshed = Locate(forceRefresh: true);
            if (refreshed.HasFfmpegPair)
            {
                HardwareCapabilitiesService.InvalidateCache();
                AppLogger.Info("ToolSetup", $"FFmpeg installed successfully via WinGet: {refreshed.FfmpegPath}");
                return (true, $"FFmpeg успешно установлен: {refreshed.FfmpegPath}");
            }

            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            AppLogger.Warn("ToolSetup", $"WinGet exited with {proc.ExitCode}: {detail.Trim()}");
            return (false, $"WinGet завершился с кодом {proc.ExitCode}. Попробуйте прямую загрузку FFmpeg или укажите путь к ffmpeg.exe вручную.");
        }
        catch (OperationCanceledException)
        {
            return (false, "Установка FFmpeg отменена.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("ToolSetup", "WinGet FFmpeg install failed.", ex);
            return (false, $"Ошибка установки FFmpeg: {ex.Message}");
        }
    }

    private static async Task<string?> ReadFirstLineVersionAsync(string exePath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-version");

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(4000);

            var outTask = proc.StandardOutput.ReadToEndAsync(linked.Token);
            var errTask = proc.StandardError.ReadToEndAsync(linked.Token);
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            var stdout = await outTask.ConfigureAwait(false);
            _ = await errTask.ConfigureAwait(false);

            var idx = stdout.IndexOfAny(['\r', '\n']);
            return idx > 0 ? stdout[..idx].Trim() : stdout.Trim();
        }
        catch (Exception ex)
        {
            AppLogger.Debug("FfmpegLocator", $"Version query failed for '{exePath}': {ex.Message}");
            return null;
        }
    }

    private static (string? Ffmpeg, string? Ffprobe) LocateFfmpegPair(string? customFfmpegPath, string? customFfprobePath)
    {
        // 0. User-configured custom paths from Settings
        if (!string.IsNullOrWhiteSpace(customFfmpegPath) && File.Exists(customFfmpegPath))
        {
            var probe = !string.IsNullOrWhiteSpace(customFfprobePath) && File.Exists(customFfprobePath)
                ? customFfprobePath
                : Path.Combine(Path.GetDirectoryName(customFfmpegPath)!, "ffprobe.exe");
            if (File.Exists(probe))
                return (customFfmpegPath, probe);
        }

        // 1. Environment variables
        var envFf = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        var envProbe = Environment.GetEnvironmentVariable("FFPROBE_PATH");
        if (!string.IsNullOrWhiteSpace(envFf) && File.Exists(envFf))
        {
            var probe = !string.IsNullOrWhiteSpace(envProbe) && File.Exists(envProbe)
                ? envProbe
                : Path.Combine(Path.GetDirectoryName(envFf)!, "ffprobe.exe");
            if (File.Exists(probe))
                return (envFf, probe);
        }

        // 2. Alongside executable (bundled in Installer & Portable ZIP)
        var baseDir = AppContext.BaseDirectory;
        var localPair = TryPairInDirectory(baseDir);
        if (localPair is not null)
            return localPair.Value;

        // 2b. Development tree native folder (desktop/native/win-x64)
        var devCandidates = new[]
        {
            Path.Combine(baseDir, "runtimes", "win-x64", "native"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "native", "win-x64")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "native", "win-x64"))
        };
        foreach (var devDir in devCandidates)
        {
            var devPair = TryPairInDirectory(devDir);
            if (devPair is not null)
                return devPair.Value;
        }

        // 3. Managed per-user auto-installed bin directory (%LocalAppData%\ClipCutter\bin)
        var managedPair = TryPairInDirectory(ManagedBinDirectory);
        if (managedPair is not null)
            return managedPair.Value;

        // 4. Process PATH + fresh User/Machine Windows registry PATH (detects installs without restart)
        var pathFf = FindOnPath("ffmpeg.exe");
        var pathProbe = FindOnPath("ffprobe.exe");
        if (pathFf is not null && pathProbe is not null)
            return (pathFf, pathProbe);

        // 5. WinGet Packages (%LOCALAPPDATA%\Microsoft\WinGet\Packages) & Links
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            var linkPair = TryPairInDirectory(Path.Combine(localAppData, "Microsoft", "WinGet", "Links"));
            if (linkPair is not null)
                return linkPair.Value;

            var wingetRoot = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetRoot))
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(wingetRoot, "*ffmpeg*", SearchOption.TopDirectoryOnly))
                    {
                        var found = SearchForFile(dir, "ffmpeg.exe", maxDepth: 4);
                        if (found is not null)
                        {
                            var siblingProbe = Path.Combine(Path.GetDirectoryName(found)!, "ffprobe.exe");
                            if (File.Exists(siblingProbe))
                                return (found, siblingProbe);
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("FfmpegLocator", $"WinGet directory scan error: {ex.Message}");
                }
            }
        }

        // 6. Scoop / Chocolatey / Common manual install locations
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var commonDirs = new List<string>
        {
            @"C:\ffmpeg\bin",
            @"C:\Program Files\ffmpeg\bin",
            @"C:\ProgramData\chocolatey\bin"
        };
        if (!string.IsNullOrWhiteSpace(userProfile))
            commonDirs.Add(Path.Combine(userProfile, "scoop", "shims"));

        foreach (var dir in commonDirs)
        {
            var pair = TryPairInDirectory(dir);
            if (pair is not null)
                return pair.Value;
        }

        return (pathFf, pathProbe);
    }

    private static (string Ffmpeg, string Ffprobe)? TryPairInDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try
        {
            var ff = Path.Combine(dir, "ffmpeg.exe");
            var pr = Path.Combine(dir, "ffprobe.exe");
            if (File.Exists(ff) && File.Exists(pr))
                return (ff, pr);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("FfmpegLocator", $"Failed probing dir '{dir}': {ex.Message}");
        }
        return null;
    }

    private static string? LocateLibMpv(string? customLibMpvPath)
    {
        if (!string.IsNullOrWhiteSpace(customLibMpvPath) && File.Exists(customLibMpvPath))
            return customLibMpvPath;

        var baseDir = AppContext.BaseDirectory;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "libmpv-2.dll"),
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "libmpv-2.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "native", "win-x64", "libmpv-2.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "native", "win-x64", "libmpv-2.dll")),
        };

        if (!string.IsNullOrWhiteSpace(localAppData))
            candidates.Add(Path.Combine(localAppData, "ClipCutter", "native", "libmpv-2.dll"));

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return FindOnPath("libmpv-2.dll");
    }

    private static string? FindOnPath(string fileName)
    {
        var found = FindInPathString(Environment.GetEnvironmentVariable("PATH"), fileName);
        if (found is not null)
            return found;

        // Also check fresh Windows User & Machine registry PATH so external installs work without app restart
        if (OperatingSystem.IsWindows())
        {
            try
            {
                found = FindInPathString(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User), fileName);
                if (found is not null)
                    return found;

                found = FindInPathString(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine), fileName);
                if (found is not null)
                    return found;
            }
            catch (Exception ex)
            {
                AppLogger.Debug("FfmpegLocator", $"Registry PATH lookup warning: {ex.Message}");
            }
        }

        return null;
    }

    private static string? FindInPathString(string? pathEnv, string fileName)
    {
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var trimmed = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(trimmed)) continue;
                var full = Path.Combine(trimmed, fileName);
                if (File.Exists(full))
                    return full;
            }
            catch (Exception ex)
            {
                AppLogger.Debug("FfmpegLocator", $"Skipping invalid PATH entry '{dir}': {ex.Message}");
            }
        }
        return null;
    }

    private static string? SearchForFile(string rootDir, string fileName, int maxDepth)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            try
            {
                var match = Path.Combine(dir, fileName);
                if (File.Exists(match))
                    return match;

                if (depth >= maxDepth) continue;

                foreach (var sub in Directory.EnumerateDirectories(dir))
                    queue.Enqueue((sub, depth + 1));
            }
            catch (Exception ex)
            {
                AppLogger.Debug("FfmpegLocator", $"Skipping inaccessible directory '{dir}': {ex.Message}");
            }
        }

        return null;
    }
}
