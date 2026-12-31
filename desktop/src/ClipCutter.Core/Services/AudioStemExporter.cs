using System.Diagnostics;
using ClipCutter.Core.Models;
using ClipCutter.Core.Utils;

namespace ClipCutter.Core.Services;

/// <summary>
/// Exports active audio tracks (and optional stereo mix) as separate audio files (stems) in a single FFmpeg pass.
/// </summary>
public sealed class AudioStemExporter
{
    public async Task<AudioStemExportResult> ExportStemsAsync(
        VideoInfo source,
        AudioStemExportOptions options,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var fullDir = Path.GetFullPath(options.OutputDirectory);
        Directory.CreateDirectory(fullDir);

        var built = AudioTrackGraphBuilder.BuildStemExportCommand(source, options);
        var sw = Stopwatch.StartNew();
        var published = new List<AudioStemFileItem>(built.Targets.Count);

        try
        {
            await VideoExporter.RunFfmpegWithProgressAsync(
                    built.Arguments,
                    built.ExpectedDurationSec,
                    built.ModeLabel,
                    progress,
                    ct)
                .ConfigureAwait(false);

            foreach (var (spec, tempPath) in built.Targets)
            {
                var finalPath = PathSafety.MoveTempToNonOverwritingPath(tempPath, spec.FinalOutputPath);
                var fi = new FileInfo(finalPath);
                var sizeMb = fi.Exists ? Math.Round(fi.Length / (1024.0 * 1024.0), 2) : 0;
                published.Add(new AudioStemFileItem(spec.TrackTitle, finalPath, sizeMb, spec.IsMix));
            }

            sw.Stop();
            progress?.Report(new ExportProgress("end", 100, built.ExpectedDurationSec, built.ExpectedDurationSec, 0, 0, 0, "Готово"));

            return new AudioStemExportResult(
                CreatedAt: DateTimeOffset.Now,
                SourcePath: source.FilePath,
                Files: published,
                DurationSec: built.ExpectedDurationSec,
                ElapsedSec: Math.Round(sw.Elapsed.TotalSeconds, 2),
                Format: options.Format);
        }
        finally
        {
            foreach (var (_, tempPath) in built.Targets)
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("AudioStemExporter", $"Temp cleanup warning for '{tempPath}': {ex.Message}");
                }
            }
        }
    }
}
