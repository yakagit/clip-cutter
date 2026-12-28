using System.Diagnostics;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed record ToolDiagnostics(
    ToolPaths Paths,
    string? FfmpegVersion,
    string? FfprobeVersion,
    long? LibMpvSizeBytes);

public static class FfmpegLocator
{
    private static readonly Lock SyncLock = new();
    private static ToolPaths? _cached;

    private static string? _customFfmpegPath;
    private static string? _customFfprobePath;
    private static string? _customLibMpvPath;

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
        if (!paths.HasFfmpeg || !paths.HasFfprobe)
        {
            throw new FileNotFoundException(
                "FFmpeg / FFprobe не найдены. Укажите пути в Настройках или установите через WinGet: winget install Gyan.FFmpeg");
        }
        return (paths.FfmpegPath!, paths.FfprobePath!);
    }

    public static async Task<ToolDiagnostics> DiagnoseAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var paths = Locate(forceRefresh);
        return await DiagnosePathsAsync(paths, ct).ConfigureAwait(false);
    }

    public static async Task<ToolDiagnostics> DiagnoseWithOverridesAsync(
        string? customFfmpeg,
        string? customFfprobe,
        string? customLibMpv,
        CancellationToken ct = default)
    {
        var paths = LocateWithOverrides(customFfmpeg, customFfprobe, customLibMpv);
        return await DiagnosePathsAsync(paths, ct).ConfigureAwait(false);
    }

    private static async Task<ToolDiagnostics> DiagnosePathsAsync(ToolPaths paths, CancellationToken ct)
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

        return new ToolDiagnostics(paths, ffVer, probeVer, mpvSize);
    }

    /// <summary>
    /// Installs Gyan.FFmpeg via WinGet in a strictly hidden process (no terminal window popup).
    /// </summary>
    public static async Task<(bool Success, string Message)> InstallFfmpegViaWingetAsync(CancellationToken ct = default)
    {
        var winget = FindOnPath("winget.exe");
        if (winget is null)
            return (false, "WinGet (winget.exe) не найден в системе. Скачайте FFmpeg вручную и укажите путь в Настройках.");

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
            if (refreshed.HasFfmpeg && refreshed.HasFfprobe)
            {
                HardwareCapabilitiesService.InvalidateCache();
                AppLogger.Info("ToolSetup", $"FFmpeg installed successfully: {refreshed.FfmpegPath}");
                return (true, $"FFmpeg успешно установлен: {refreshed.FfmpegPath}");
            }

            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            AppLogger.Warn("ToolSetup", $"WinGet exited with {proc.ExitCode}: {detail.Trim()}");
            return (false, $"WinGet завершился с кодом {proc.ExitCode}. Перезапустите приложение или укажите путь к ffmpeg.exe вручную.");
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

        // 2. Alongside executable
        var baseDir = AppContext.BaseDirectory;
        var localFf = Path.Combine(baseDir, "ffmpeg.exe");
        var localProbe = Path.Combine(baseDir, "ffprobe.exe");
        if (File.Exists(localFf) && File.Exists(localProbe))
            return (localFf, localProbe);

        // 3. PATH
        var pathFf = FindOnPath("ffmpeg.exe");
        var pathProbe = FindOnPath("ffprobe.exe");
        if (pathFf is not null && pathProbe is not null)
            return (pathFf, pathProbe);

        // 4. WinGet Packages (%LOCALAPPDATA%\Microsoft\WinGet\Packages) & Links
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            var wingetLinks = Path.Combine(localAppData, "Microsoft", "WinGet", "Links");
            var linkFf = Path.Combine(wingetLinks, "ffmpeg.exe");
            var linkProbe = Path.Combine(wingetLinks, "ffprobe.exe");
            if (File.Exists(linkFf) && File.Exists(linkProbe))
                return (linkFf, linkProbe);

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

        // 5. Scoop / Chocolatey / Common manual install locations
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
            var ff = Path.Combine(dir, "ffmpeg.exe");
            var pr = Path.Combine(dir, "ffprobe.exe");
            if (File.Exists(ff) && File.Exists(pr))
                return (ff, pr);
        }

        return (pathFf, pathProbe);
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
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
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
