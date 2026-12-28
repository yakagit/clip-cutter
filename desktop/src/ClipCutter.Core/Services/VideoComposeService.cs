using System.Diagnostics;
using System.Text;
using ClipCutter.Core.Models;
using ClipCutter.Core.Utils;

namespace ClipCutter.Core.Services;

/// <summary>
/// Executes multi-clip merge and Picture-in-Picture (PiP) overlay compositions using FFmpeg,
/// with automatic hardware-to-CPU encoder fallback, progress reporting, and temp file cleanup.
/// </summary>
public sealed class VideoComposeService
{
    private readonly FfprobeService _probeService;
    private readonly HardwareCapabilitiesService _hwCapsService;

    public VideoComposeService(FfprobeService? probeService = null, HardwareCapabilitiesService? hwCapsService = null)
    {
        _probeService = probeService ?? new FfprobeService();
        _hwCapsService = hwCapsService ?? new HardwareCapabilitiesService();
    }

    public async Task<ExportResult> MergeAsync(
        MergeOptions options,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (options.Clips.Count < 2)
            throw new ArgumentException("Для склейки нужно добавить минимум 2 видеоклипа.", nameof(options));

        var fullOutput = Path.GetFullPath(options.OutputPath);
        foreach (var clip in options.Clips)
        {
            if (!File.Exists(clip.FilePath))
                throw new FileNotFoundException($"Видеофайл не найден: {clip.FilePath}", clip.FilePath);
            if (string.Equals(Path.GetFullPath(clip.FilePath), fullOutput, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Выходной файл не может перезаписывать один из исходных клипов.");
        }

        EnsureOutputDirectory(fullOutput);

        progress?.Report(new ExportProgress("continue", 0, 0, 0, 0, 0, 0, "Анализ исходных видео..."));

        var probed = new List<(MergeClipItem Item, VideoInfo Info)>(options.Clips.Count);
        foreach (var clip in options.Clips)
        {
            ct.ThrowIfCancellationRequested();
            var info = await _probeService.ProbeAsync(clip.FilePath, ct).ConfigureAwait(false);
            probed.Add((clip, info));
        }

        var caps = HardwareCapabilitiesService.Cached ?? await _hwCapsService.DetectAsync(ct: ct).ConfigureAwait(false);
        string? tempConcatFile = null;
        var tempOutputPath = PathSafety.CreateUniqueTempOutputPath(fullOutput);
        var tempOptions = options.With(outputPath: tempOutputPath);
        var sw = Stopwatch.StartNew();

        try
        {
            var canFast = ComposeArgumentBuilder.CanUseFastConcat(probed, tempOptions);
            if (canFast)
            {
                tempConcatFile = Path.Combine(Path.GetTempPath(), $"clipcutter_concat_{Guid.NewGuid():N}.txt");
            }

            var built = ComposeArgumentBuilder.BuildMergeCommand(
                probed,
                tempOptions,
                concatListFilePath: tempConcatFile,
                forceSoftwareEncoder: false,
                capabilities: caps);

            if (built.ConcatListContent is not null && tempConcatFile is not null)
            {
                await File.WriteAllTextAsync(tempConcatFile, built.ConcatListContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct)
                    .ConfigureAwait(false);
            }

            try
            {
                await VideoExporter.RunFfmpegWithProgressAsync(built.Arguments, built.ExpectedDurationSec, built.ModeLabel, progress, ct)
                    .ConfigureAwait(false);
            }
            catch (FfmpegExecutionException ex) when (!ct.IsCancellationRequested && (built.UsedHardwareEncoder || built.Mode == ComposeMode.FastConcat))
            {
                AppLogger.Warn("VideoCompose", $"Merge mode '{built.Mode}' ({built.VideoEncoder}) failed; falling back to universal CPU filter_complex: {ex.Message}");
                TryDeleteFile(tempOutputPath);
                progress?.Report(new ExportProgress("continue", 0, 0, built.ExpectedDurationSec, 0, 0, 0, "Переключение на универсальный режим (CPU)..."));

                built = ComposeArgumentBuilder.BuildMergeCommand(
                    probed,
                    tempOptions.With(preferFastConcat: false),
                    concatListFilePath: null,
                    forceSoftwareEncoder: true,
                    capabilities: caps);

                await VideoExporter.RunFfmpegWithProgressAsync(built.Arguments, built.ExpectedDurationSec, built.ModeLabel, progress, ct)
                    .ConfigureAwait(false);
            }

            var outMeta = await _probeService.ProbeAsync(tempOutputPath, ct).ConfigureAwait(false);

            // Post-export integrity validation for FastConcat: catch timescale/timestamp gaps or drift before publishing
            if (built.Mode == ComposeMode.FastConcat)
            {
                var integrityIssue = await ValidateFastConcatOutputAsync(tempOutputPath, outMeta, built.ExpectedDurationSec, probed, ct)
                    .ConfigureAwait(false);
                if (integrityIssue is not null)
                {
                    AppLogger.Warn("VideoCompose", $"FastConcat failed post-export check ({integrityIssue}); rebuilding in universal mode.");
                    TryDeleteFile(tempOutputPath);
                    progress?.Report(new ExportProgress("continue", 0, 0, built.ExpectedDurationSec, 0, 0, 0, "Обнаружено расхождение стыка — пересборка в точном режиме..."));

                    var universalOptions = tempOptions.With(preferFastConcat: false);
                    built = ComposeArgumentBuilder.BuildMergeCommand(
                        probed,
                        universalOptions,
                        concatListFilePath: null,
                        forceSoftwareEncoder: false,
                        capabilities: caps);

                    try
                    {
                        await VideoExporter.RunFfmpegWithProgressAsync(built.Arguments, built.ExpectedDurationSec, built.ModeLabel, progress, ct)
                            .ConfigureAwait(false);
                    }
                    catch (FfmpegExecutionException hwEx) when (!ct.IsCancellationRequested && built.UsedHardwareEncoder)
                    {
                        AppLogger.Warn("VideoCompose", $"Universal HW fallback failed ({hwEx.Message}); retrying on CPU.");
                        TryDeleteFile(tempOutputPath);
                        built = ComposeArgumentBuilder.BuildMergeCommand(
                            probed,
                            universalOptions,
                            concatListFilePath: null,
                            forceSoftwareEncoder: true,
                            capabilities: caps);
                        await VideoExporter.RunFfmpegWithProgressAsync(built.Arguments, built.ExpectedDurationSec, built.ModeLabel, progress, ct)
                            .ConfigureAwait(false);
                    }

                    outMeta = await _probeService.ProbeAsync(tempOutputPath, ct).ConfigureAwait(false);
                }
            }

            var publishedPath = PathSafety.MoveTempToNonOverwritingPath(tempOutputPath, fullOutput);
            sw.Stop();
            return BuildFinalResult(
                outMeta: outMeta,
                publishedOutputPath: publishedPath,
                sourcePath: probed[0].Info.FilePath,
                totalSourceSizeMB: probed.Sum(p => p.Info.SizeMB),
                modeLabel: built.ModeLabel,
                elapsedSec: sw.Elapsed.TotalSeconds,
                usedGpu: built.UsedHardwareEncoder,
                progress: progress);
        }
        finally
        {
            TryDeleteFile(tempOutputPath);
            if (tempConcatFile is not null)
                TryDeleteFile(tempConcatFile);
        }
    }

    private async Task<string?> ValidateFastConcatOutputAsync(
        string outputPath,
        VideoInfo outMeta,
        double expectedDurationSec,
        IReadOnlyList<(MergeClipItem Item, VideoInfo Info)> probed,
        CancellationToken ct)
    {
        var durDrift = Math.Abs(outMeta.DurationSec - expectedDurationSec);
        if (durDrift > Math.Max(0.35, expectedDurationSec * 0.04))
            return $"container duration drift {outMeta.DurationSec:0.###}s vs expected {expectedDurationSec:0.###}s";

        if (outMeta.Video.DurationSec > 0.05 && Math.Abs(outMeta.Video.DurationSec - expectedDurationSec) > 0.5)
            return $"video stream duration {outMeta.Video.DurationSec:0.###}s vs expected {expectedDurationSec:0.###}s";

        if (outMeta.AudioTracks.Count > 0 && outMeta.AudioTracks[0].DurationSec > 0.05)
        {
            var audioDrift = Math.Abs(outMeta.AudioTracks[0].DurationSec - outMeta.EffectiveVideoDurationSec);
            if (audioDrift > 0.5)
                return $"audio/video duration mismatch ({outMeta.AudioTracks[0].DurationSec:0.###}s vs {outMeta.EffectiveVideoDurationSec:0.###}s)";
        }

        var expectedFps = Math.Max(1.0, probed[0].Info.Video.Fps);
        var timing = await _probeService.InspectVideoPacketsAsync(outputPath, ct).ConfigureAwait(false);
        if (timing.PacketCount > 2)
        {
            var maxAllowedGap = Math.Max(0.4, 8.0 / expectedFps);
            if (timing.MaxGapSec > maxAllowedGap)
                return $"timestamp gap {timing.MaxGapSec:0.###}s exceeds {maxAllowedGap:0.###}s";
            if (timing.BackwardPtsCount > 0)
                return $"detected {timing.BackwardPtsCount} non-monotonic/duplicate video PTS entries";
        }

        return null;
    }

    public async Task<ExportResult> ComposePipAsync(
        PipOptions options,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(options.BaseVideoPath))
            throw new FileNotFoundException($"Основное видео не найдено: {options.BaseVideoPath}", options.BaseVideoPath);
        if (options.Overlays.Count == 0)
            throw new ArgumentException("Добавьте хотя бы одно видео для наложения (PiP).", nameof(options));

        var fullOutput = Path.GetFullPath(options.OutputPath);
        if (string.Equals(Path.GetFullPath(options.BaseVideoPath), fullOutput, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Выходной файл не может перезаписывать основное видео.");

        foreach (var ov in options.Overlays)
        {
            if (!File.Exists(ov.FilePath))
                throw new FileNotFoundException($"Видео наложения не найдено: {ov.FilePath}", ov.FilePath);
            if (string.Equals(Path.GetFullPath(ov.FilePath), fullOutput, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Выходной файл не может перезаписывать файл наложения.");
        }

        EnsureOutputDirectory(fullOutput);

        progress?.Report(new ExportProgress("continue", 0, 0, 0, 0, 0, 0, "Анализ основного видео и слоёв..."));

        var baseInfo = await _probeService.ProbeAsync(options.BaseVideoPath, ct).ConfigureAwait(false);
        var probedOverlays = new List<(OverlayClipItem Item, VideoInfo Info)>(options.Overlays.Count);
        foreach (var ov in options.Overlays)
        {
            ct.ThrowIfCancellationRequested();
            var info = await _probeService.ProbeAsync(ov.FilePath, ct).ConfigureAwait(false);
            probedOverlays.Add((ov, info));
        }

        var caps = HardwareCapabilitiesService.Cached ?? await _hwCapsService.DetectAsync(ct: ct).ConfigureAwait(false);
        var tempOutputPath = PathSafety.CreateUniqueTempOutputPath(fullOutput);
        var tempOptions = options.WithOutputPath(tempOutputPath);
        var sw = Stopwatch.StartNew();

        try
        {
            var built = ComposeArgumentBuilder.BuildPipCommand(
                baseInfo,
                probedOverlays,
                tempOptions,
                forceSoftwareEncoder: false,
                capabilities: caps);

            try
            {
                await VideoExporter.RunFfmpegWithProgressAsync(built.Arguments, built.ExpectedDurationSec, built.ModeLabel, progress, ct)
                    .ConfigureAwait(false);
            }
            catch (FfmpegExecutionException ex) when (!ct.IsCancellationRequested && built.UsedHardwareEncoder)
            {
                AppLogger.Warn("VideoCompose", $"PiP hardware encode ({built.VideoEncoder}) failed; falling back to CPU: {ex.Message}");
                TryDeleteFile(tempOutputPath);
                progress?.Report(new ExportProgress("continue", 0, 0, built.ExpectedDurationSec, 0, 0, 0, "Переключение на программный кодер CPU..."));

                built = ComposeArgumentBuilder.BuildPipCommand(
                    baseInfo,
                    probedOverlays,
                    tempOptions,
                    forceSoftwareEncoder: true,
                    capabilities: caps);

                await VideoExporter.RunFfmpegWithProgressAsync(built.Arguments, built.ExpectedDurationSec, built.ModeLabel, progress, ct)
                    .ConfigureAwait(false);
            }

            var outMeta = await _probeService.ProbeAsync(tempOutputPath, ct).ConfigureAwait(false);
            var publishedPath = PathSafety.MoveTempToNonOverwritingPath(tempOutputPath, fullOutput);
            sw.Stop();
            var totalSrcMB = baseInfo.SizeMB + probedOverlays.Sum(o => o.Info.SizeMB);
            return BuildFinalResult(
                outMeta: outMeta,
                publishedOutputPath: publishedPath,
                sourcePath: baseInfo.FilePath,
                totalSourceSizeMB: totalSrcMB,
                modeLabel: built.ModeLabel,
                elapsedSec: sw.Elapsed.TotalSeconds,
                usedGpu: built.UsedHardwareEncoder,
                progress: progress);
        }
        finally
        {
            TryDeleteFile(tempOutputPath);
        }
    }

    private static ExportResult BuildFinalResult(
        VideoInfo outMeta,
        string publishedOutputPath,
        string sourcePath,
        double totalSourceSizeMB,
        string modeLabel,
        double elapsedSec,
        bool usedGpu,
        IProgress<ExportProgress>? progress)
    {
        var savedPct = totalSourceSizeMB > 0
            ? Math.Round((1.0 - outMeta.SizeMB / totalSourceSizeMB) * 100.0, 1)
            : 0;

        progress?.Report(new ExportProgress("end", 100, outMeta.DurationSec, outMeta.DurationSec, 0, 0, 0, "Готово"));

        return new ExportResult(
            CreatedAt: DateTimeOffset.Now,
            SourcePath: sourcePath,
            OutputPath: publishedOutputPath,
            StartSec: 0,
            EndSec: outMeta.DurationSec,
            DurationSec: outMeta.DurationSec,
            ModeLabel: modeLabel,
            ElapsedSec: Math.Round(elapsedSec, 2),
            SourceSizeMB: Math.Round(totalSourceSizeMB, 2),
            EstimatedRawCutMB: Math.Round(totalSourceSizeMB, 2),
            OutputSizeMB: outMeta.SizeMB,
            SavedPercent: savedPct,
            Video: outMeta.Video,
            BitrateMbps: outMeta.BitrateMbps,
            UsedGpuPipeline: usedGpu);
    }

    private static void EnsureOutputDirectory(string fullOutputPath)
    {
        var dir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("VideoCompose", $"Cleanup failed for '{path}': {ex.Message}");
        }
    }
}
