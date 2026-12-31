using System.Diagnostics;
using System.Globalization;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

/// <summary>
/// Renders and caches lightweight timeline-aligned 48 kHz PCM WAV preview tracks for external audio files
/// so libmpv can seek, loop, scrub, and play at variable speeds with sample accuracy while applying live volume/mute filters.
/// </summary>
public sealed class AudioPreviewCacheService
{
    private readonly string _previewDir;

    public AudioPreviewCacheService(string? cacheRoot = null)
    {
        var root = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClipCutter", "cache");
        _previewDir = Path.Combine(root, "audio_preview");
    }

    private static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    public async Task<string> EnsureAlignedPreviewWavAsync(
        AudioTrackLayer externalTrack,
        double videoDurationSec,
        CancellationToken ct = default)
    {
        if (!externalTrack.IsExternal || string.IsNullOrWhiteSpace(externalTrack.ExternalFilePath))
            throw new ArgumentException("Ожидалась внешняя аудиодорожка.", nameof(externalTrack));

        var absSource = Path.GetFullPath(externalTrack.ExternalFilePath);
        if (!File.Exists(absSource))
            throw new FileNotFoundException($"Аудиофайл не найден: {absSource}", absSource);

        var fi = new FileInfo(absSource);
        var totalDur = Math.Max(0.1, videoDurationSec);
        var srcStart = Math.Max(0, externalTrack.SourceStartSec);
        var srcEnd = Math.Max(srcStart + 0.02, externalTrack.SourceEndSec);
        var tlStart = Math.Max(0, externalTrack.TimelineStartSec);

        var tag = $"extwav_{srcStart:F3}_{srcEnd:F3}_{tlStart:F3}_{totalDur:F3}";
        var key = FilmstripService.ComputeCacheKey(absSource, fi.Length, tag);
        Directory.CreateDirectory(_previewDir);
        var targetWav = Path.Combine(_previewDir, $"{key}.wav");

        if (File.Exists(targetWav))
        {
            var existing = new FileInfo(targetWav);
            if (existing.Length > 64)
                return targetWav;
        }

        var tempWav = Path.Combine(_previewDir, $"{key}.{Guid.NewGuid():N}.tmp.wav");
        try
        {
            var (ffmpeg, _) = FfmpegLocator.RequireFfmpeg();
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");

            var sliceDur = Math.Max(0.02, srcEnd - srcStart);
            var ovEnd = Math.Min(totalDur, tlStart + sliceDur);
            var activeInVideo = ovEnd - tlStart;

            if (activeInVideo <= 0.005)
            {
                // Completely outside video duration -> pure silence of totalDur
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("lavfi");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add($"anullsrc=channel_layout=stereo:sample_rate=48000");
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(F(totalDur));
            }
            else
            {
                if (srcStart > 0.0005)
                {
                    psi.ArgumentList.Add("-ss");
                    psi.ArgumentList.Add(F(srcStart));
                }
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(F(activeInVideo));
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(absSource);

                var delayMs = (long)Math.Round(tlStart * 1000.0);
                var delayFilter = delayMs > 0 ? $",adelay={delayMs}|{delayMs}" : "";
                var filter = $"[0:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,atrim=0:{F(activeInVideo)},asetpts=PTS-STARTPTS{delayFilter},apad,atrim=0:{F(totalDur)},asetpts=PTS-STARTPTS[aout]";
                psi.ArgumentList.Add("-filter_complex");
                psi.ArgumentList.Add(filter);
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("[aout]");
            }

            psi.ArgumentList.Add("-vn");
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("pcm_s16le");
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add("48000");
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add(tempWav);

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить ffmpeg для аудиопредпросмотра.");

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch (Exception ex) { AppLogger.Debug("AudioPreviewCache", $"Kill on cancel warning: {ex.Message}"); }
            });

            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stderr = await errTask.ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Ошибка подготовки предпросмотра звука ({proc.ExitCode}): {stderr.Trim()}");

            File.Move(tempWav, targetWav, overwrite: true);
            PruneOldCacheFiles();
            return targetWav;
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); }
            catch (Exception ex) { AppLogger.Debug("AudioPreviewCache", $"Cleanup warning: {ex.Message}"); }
        }
    }

    private void PruneOldCacheFiles()
    {
        try
        {
            var files = new DirectoryInfo(_previewDir)
                .GetFiles("*.wav")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(24)
                .ToList();
            foreach (var f in files)
            {
                try { f.Delete(); }
                catch { /* may be open in libmpv */ }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("AudioPreviewCache", $"Prune skipped: {ex.Message}");
        }
    }
}
