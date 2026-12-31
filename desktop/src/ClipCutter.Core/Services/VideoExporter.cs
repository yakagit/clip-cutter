using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClipCutter.Core.Models;
using ClipCutter.Core.Utils;

namespace ClipCutter.Core.Services;

public sealed partial class VideoExporter
{
    private readonly FfprobeService _probeService;
    private readonly HardwareCapabilitiesService _hwCapsService;

    public VideoExporter(FfprobeService? probeService = null, HardwareCapabilitiesService? hwCapsService = null)
    {
        _probeService = probeService ?? new FfprobeService();
        _hwCapsService = hwCapsService ?? new HardwareCapabilitiesService();
    }

    [GeneratedRegex(@"([\d.]+)x", RegexOptions.Compiled)]
    private static partial Regex SpeedRegex();

    public async Task<ExportResult> ExportAsync(
        VideoInfo source,
        ExportOptions options,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ValidateOptions(source, options);

        var fullOutput = Path.GetFullPath(options.OutputPath);
        var outDir = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        CheckDiskSpace(outDir ?? AppContext.BaseDirectory, source, options);

        var clipDuration = options.ResolveEffectiveDurationSec();
        var caps = HardwareCapabilitiesService.Cached ?? await _hwCapsService.DetectAsync(ct: ct).ConfigureAwait(false);
        var tempOutputPath = PathSafety.CreateUniqueTempOutputPath(fullOutput);
        var tempOptions = options.WithOutputPath(tempOutputPath);
        var sw = Stopwatch.StartNew();

        BuiltExportCommand built;
        bool usedGpu;
        VideoInfo outMeta;
        string publishedOutputPath;

        try
        {
            (built, usedGpu) = await ExecuteWithFallbackAsync(source, tempOptions, clipDuration, caps, progress, ct)
                .ConfigureAwait(false);

            outMeta = await _probeService.ProbeAsync(tempOutputPath, ct).ConfigureAwait(false);

            // If TargetSizeMB mode overshot the target by >2% and the target is achievable, perform one corrective pass
            if (options.OptimizeSize && options.TargetSizeMB > 0 && built.PipelineMode is not (VideoPipelineMode.StreamCopy or VideoPipelineMode.HybridCopy or VideoPipelineMode.GifPalette))
            {
                var targetBytes = (long)(options.TargetSizeMB * 1024.0 * 1024.0);
                var assessment = ExportArgumentBuilder.AssessTargetSize(source, options);
                if (assessment.IsReachable && outMeta.SizeBytes > (long)(targetBytes * 1.02))
                {
                    var overshootRatio = (targetBytes * 0.92) / Math.Max(1.0, outMeta.SizeBytes);
                    var adjustedVideoKbps = Math.Max(64, (int)Math.Floor(built.EstimatedVideoKbps * overshootRatio));
                    if (adjustedVideoKbps < built.EstimatedVideoKbps)
                    {
                        AppLogger.Info("VideoExporter", $"Target size overshoot ({outMeta.SizeMB:0.##} MiB > {options.TargetSizeMB:0.##} MiB); running corrective pass at {adjustedVideoKbps} kbps.");
                        progress?.Report(new ExportProgress("continue", 0, 0, clipDuration, 0, 0, 0, $"Коррекция битрейта под {options.TargetSizeMB:0.#} МиБ..."));
                        TryDeletePartialFile(tempOutputPath);
                        var retryOptions = options.WithOutputPath(tempOutputPath, targetVideoBitrateOverrideKbps: adjustedVideoKbps);
                        (built, usedGpu) = await ExecuteWithFallbackAsync(source, retryOptions, clipDuration, caps, progress, ct)
                            .ConfigureAwait(false);
                        outMeta = await _probeService.ProbeAsync(tempOutputPath, ct).ConfigureAwait(false);
                    }
                }
            }

            publishedOutputPath = PathSafety.MoveTempToNonOverwritingPath(tempOutputPath, fullOutput);
        }
        finally
        {
            // Always clean up only our own temporary file; never delete an existing user file at fullOutput.
            TryDeletePartialFile(tempOutputPath);
        }

        sw.Stop();
        var elapsedSec = Math.Round(sw.Elapsed.TotalSeconds, 2);

        var ratio = source.DurationSec > 0 ? Math.Clamp(clipDuration / source.DurationSec, 0.001, 1.0) : 1.0;
        var estRawCutMB = Math.Round(source.SizeMB * ratio, 2);
        var savedPercent = estRawCutMB > 0
            ? Math.Round((1.0 - outMeta.SizeMB / estRawCutMB) * 100.0, 1)
            : 0;

        progress?.Report(new ExportProgress("end", 100, clipDuration, clipDuration, 0, 0, 0, "Готово"));

        return new ExportResult(
            CreatedAt: DateTimeOffset.Now,
            SourcePath: source.FilePath,
            OutputPath: publishedOutputPath,
            StartSec: Math.Round(options.StartSec, 3),
            EndSec: Math.Round(options.EndSec, 3),
            DurationSec: outMeta.DurationSec,
            ModeLabel: built.ModeLabel,
            ElapsedSec: elapsedSec,
            SourceSizeMB: source.SizeMB,
            EstimatedRawCutMB: estRawCutMB,
            OutputSizeMB: outMeta.SizeMB,
            SavedPercent: savedPercent,
            Video: outMeta.Video,
            BitrateMbps: outMeta.BitrateMbps,
            UsedGpuPipeline: usedGpu);
    }

    private static async Task<(BuiltExportCommand Built, bool UsedGpu)> ExecuteWithFallbackAsync(
        VideoInfo source,
        ExportOptions tempOptions,
        double clipDuration,
        HardwareCapabilities caps,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        var built = ExportArgumentBuilder.Build(source, tempOptions, capabilities: caps);
        var usedGpu = built.PipelineMode is VideoPipelineMode.CudaFull or VideoPipelineMode.CpuDecodeHardware;

        try
        {
            await RunFfmpegWithProgressAsync(built.Arguments, clipDuration, built.ModeLabel, progress, ct)
                .ConfigureAwait(false);
            return (built, usedGpu);
        }
        catch (FfmpegExecutionException ex) when (!ct.IsCancellationRequested && built.PipelineMode == VideoPipelineMode.CudaFull)
        {
            AppLogger.Warn("VideoExporter", $"CUDA full pipeline failed; falling back to CPU decode + HW encode: {ex.Message}");
            TryDeletePartialFile(tempOptions.OutputPath);
            progress?.Report(new ExportProgress("continue", 0, 0, clipDuration, 0, 0, 0, "Переключение на CPU-декод + аппаратный энкодер..."));
            var fallbackHw = ExportArgumentBuilder.Build(source, tempOptions, VideoPipelineMode.CpuDecodeHardware, caps);
            built = fallbackHw;
            usedGpu = fallbackHw.PipelineMode == VideoPipelineMode.CpuDecodeHardware;
            try
            {
                await RunFfmpegWithProgressAsync(fallbackHw.Arguments, clipDuration, fallbackHw.ModeLabel, progress, ct)
                    .ConfigureAwait(false);
                return (built, usedGpu);
            }
            catch (FfmpegExecutionException hwEx) when (!ct.IsCancellationRequested)
            {
                AppLogger.Warn("VideoExporter", $"Hardware encoder failed; falling back to CPU software encoder: {hwEx.Message}");
                TryDeletePartialFile(tempOptions.OutputPath);
                progress?.Report(new ExportProgress("continue", 0, 0, clipDuration, 0, 0, 0, "Переключение на программный кодер CPU..."));
                var fallbackCpu = ExportArgumentBuilder.Build(source, tempOptions, VideoPipelineMode.CpuSoftware, caps);
                await RunFfmpegWithProgressAsync(fallbackCpu.Arguments, clipDuration, fallbackCpu.ModeLabel, progress, ct)
                    .ConfigureAwait(false);
                return (fallbackCpu, false);
            }
        }
        catch (FfmpegExecutionException ex) when (!ct.IsCancellationRequested && built.PipelineMode == VideoPipelineMode.CpuDecodeHardware)
        {
            AppLogger.Warn("VideoExporter", $"Hardware encoder failed; falling back to CPU software encoder: {ex.Message}");
            TryDeletePartialFile(tempOptions.OutputPath);
            progress?.Report(new ExportProgress("continue", 0, 0, clipDuration, 0, 0, 0, "Переключение на программный кодер CPU..."));
            var fallbackCpu = ExportArgumentBuilder.Build(source, tempOptions, VideoPipelineMode.CpuSoftware, caps);
            await RunFfmpegWithProgressAsync(fallbackCpu.Arguments, clipDuration, fallbackCpu.ModeLabel, progress, ct)
                .ConfigureAwait(false);
            return (fallbackCpu, false);
        }
    }

    private static void ValidateOptions(VideoInfo source, ExportOptions options)
    {
        if (options.KeptSegments.Count > 0)
        {
            foreach (var seg in options.KeptSegments)
            {
                if (seg.StartSec < 0 || seg.StartSec >= source.DurationSec)
                    throw new ArgumentOutOfRangeException(nameof(options), $"Начало фрагмента ({seg.StartSec:0.##} с) вне длительности видео ({source.DurationSec:0.##} с).");
                if (seg.EndSec <= seg.StartSec)
                    throw new ArgumentOutOfRangeException(nameof(options), "Конец фрагмента должен быть больше начала.");
            }
        }
        else
        {
            if (options.StartSec < 0 || options.StartSec >= source.DurationSec)
                throw new ArgumentOutOfRangeException(nameof(options), $"Начало отрезка ({options.StartSec:0.##} с) вне длительности видео ({source.DurationSec:0.##} с).");

            if (options.EndSec <= options.StartSec)
                throw new ArgumentOutOfRangeException(nameof(options), "Конец отрезка должен быть больше начала.");
        }

        var fullOut = Path.GetFullPath(options.OutputPath);
        if (string.Equals(Path.GetFullPath(options.InputPath), fullOut, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Выходной файл не может перезаписывать исходный видеофайл.");

        foreach (var tr in options.AudioTracks)
        {
            if (tr.IsExternal && !string.IsNullOrWhiteSpace(tr.ExternalFilePath))
            {
                var extFull = Path.GetFullPath(tr.ExternalFilePath);
                if (!File.Exists(extFull))
                    throw new FileNotFoundException($"Внешний аудиофайл не найден: {extFull}", extFull);
                if (string.Equals(extFull, fullOut, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Выходной файл не может перезаписывать подключённый аудиофайл.");
            }
        }
    }

    private static void CheckDiskSpace(string outputDir, VideoInfo source, ExportOptions options)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(outputDir));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;

            var est = SizeEstimator.Estimate(source, options);
            var requiredBytes = (long)(Math.Max(est.EstimatedMaxMB, 20.0) * 1.3 * 1024 * 1024);
            if (drive.AvailableFreeSpace < requiredBytes)
            {
                var freeMB = drive.AvailableFreeSpace / (1024.0 * 1024.0);
                throw new IOException($"Недостаточно места на диске {drive.Name}: свободно {freeMB:0.#} МБ, требуется минимум ~{requiredBytes / (1024.0 * 1024.0):0.#} МБ.");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("VideoExporter", $"DriveInfo check skipped for '{outputDir}': {ex.Message}");
        }
    }

    internal static async Task RunFfmpegWithProgressAsync(
        IReadOnlyList<string> args,
        double durationSec,
        string phaseLabel,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        var (ffmpeg, _) = FfmpegLocator.RequireFfmpeg();

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("warning");
        psi.ArgumentList.Add("-progress");
        psi.ArgumentList.Add("pipe:1");
        psi.ArgumentList.Add("-nostats");

        foreach (var a in args)
            psi.ArgumentList.Add(a);

        Process proc;
        try
        {
            proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить ffmpeg.exe.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            FfmpegLocator.InvalidateCache();
            AppLogger.Error("VideoExporter", $"Failed to start ffmpeg '{ffmpeg}' (Win32={ex.NativeErrorCode}).", ex);
            throw new FfmpegMissingException(
                $"Не удалось запустить ffmpeg.exe ({ex.Message}). Возможно, файл удалён, повреждён или заблокирован антивирусом.",
                missingFfmpeg: true,
                missingFfprobe: false,
                blockedBySystemOrAntivirus: true,
                innerException: ex);
        }

        using var procGuard = proc;

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                AppLogger.Debug("VideoExporter", $"Kill on cancel failed: {ex.Message}");
            }
        });

        var stderrSb = new StringBuilder();
        var stderrTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (stderrSb.Length < 8192)
                    stderrSb.AppendLine(line);
            }
        }, CancellationToken.None);

        var state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            state[key] = val;

            if (key == "progress")
            {
                if (progress is not null)
                {
                    var parsed = ParseProgressBlock(state, durationSec, phaseLabel);
                    progress.Report(parsed);
                }
                state.Clear();
            }
        }

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        await stderrTask.ConfigureAwait(false);

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (proc.ExitCode != 0)
        {
            throw new FfmpegExecutionException(proc.ExitCode, stderrSb.ToString().Trim());
        }
    }

    public static ExportProgress ParseProgressBlock(
        IReadOnlyDictionary<string, string> state,
        double durationSec,
        string phaseMessage = "")
    {
        var status = state.TryGetValue("progress", out var st) ? st : "continue";

        long outTimeUs = 0;
        if (state.TryGetValue("out_time_us", out var usStr))
            long.TryParse(usStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out outTimeUs);
        else if (state.TryGetValue("out_time_ms", out var msStr))
            long.TryParse(msStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out outTimeUs);

        var currentSec = Math.Max(0, outTimeUs / 1_000_000.0);

        double fps = 0;
        if (state.TryGetValue("fps", out var fpsStr))
            double.TryParse(fpsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out fps);

        double speed = 0;
        if (state.TryGetValue("speed", out var speedStr))
        {
            var m = SpeedRegex().Match(speedStr);
            if (m.Success)
                double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out speed);
        }

        var percent = status == "end"
            ? 100.0
            : durationSec > 0
                ? Math.Clamp((currentSec / durationSec) * 100.0, 0, 99.9)
                : 0;

        var etaSec = speed > 0.01 && durationSec > currentSec
            ? (durationSec - currentSec) / speed
            : 0;

        return new ExportProgress(
            Status: status,
            Percent: Math.Round(percent, 1),
            CurrentSec: Math.Round(currentSec, 2),
            DurationSec: Math.Round(durationSec, 2),
            Fps: Math.Round(fps, 1),
            Speed: Math.Round(speed, 2),
            EtaSec: Math.Round(etaSec, 1),
            PhaseMessage: phaseMessage);
    }

    private static void TryDeletePartialFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("VideoExporter", $"Failed to delete partial output file '{path}'.", ex);
        }
    }
}

public sealed class FfmpegExecutionException : Exception
{
    public int ExitCode { get; }
    public string Stderr { get; }

    public FfmpegExecutionException(int exitCode, string stderr)
        : base($"FFmpeg завершился с кодом {exitCode}{(string.IsNullOrWhiteSpace(stderr) ? "" : $": {stderr}")}")
    {
        ExitCode = exitCode;
        Stderr = stderr;
    }
}
