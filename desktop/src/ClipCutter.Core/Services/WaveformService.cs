using System.Buffers.Binary;
using System.Diagnostics;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed class WaveformService
{
    private readonly string _cacheRoot;

    public WaveformService(string? cacheRoot = null)
    {
        _cacheRoot = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClipCutter", "cache");
    }

    public async Task<WaveformResult> ExtractAsync(
        VideoInfo video,
        int buckets = 600,
        int? audioTrackIndex = null,
        CancellationToken ct = default)
    {
        buckets = Math.Clamp(buckets, 64, 2400);

        if (video.AudioTracks.Count == 0)
            return new WaveformResult(new float[buckets], HasAudio: false);

        var trackTag = audioTrackIndex.HasValue ? $"t{audioTrackIndex.Value}" : "mix";
        var key = FilmstripService.ComputeCacheKey(video.FilePath, video.SizeBytes, $"wave_{buckets}_{trackTag}");
        var waveDir = Path.Combine(_cacheRoot, "waves");
        var cachePath = Path.Combine(waveDir, $"{key}.bin");

        if (File.Exists(cachePath))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false);
                if (bytes.Length == buckets * sizeof(float))
                {
                    var cached = new float[buckets];
                    Buffer.BlockCopy(bytes, 0, cached, 0, bytes.Length);
                    return new WaveformResult(cached, HasAudio: true);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("Waveform", $"Cache read failed for '{cachePath}': {ex.Message}");
            }
        }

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
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(video.FilePath);

        if (audioTrackIndex.HasValue && audioTrackIndex.Value >= 0 && audioTrackIndex.Value < video.AudioTracks.Count)
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add($"0:a:{audioTrackIndex.Value}");
        }
        else if (video.AudioTracks.Count > 1)
        {
            var inputs = string.Concat(Enumerable.Range(0, video.AudioTracks.Count).Select(i => $"[0:a:{i}]"));
            psi.ArgumentList.Add("-filter_complex");
            psi.ArgumentList.Add($"{inputs}amix=inputs={video.AudioTracks.Count}:duration=longest:normalize=0[aout]");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("[aout]");
        }
        else
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:a:0");
        }

        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("2000");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("pipe:1");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить ffmpeg для waveform.");

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception ex) { AppLogger.Debug("Waveform", $"Kill on cancel failed: {ex.Message}"); }
        });

        using var ms = new MemoryStream(256 * 1024);
        var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);

        await copyTask.ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stderr = await errTask.ConfigureAwait(false);

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (proc.ExitCode != 0)
            AppLogger.Warn("Waveform", $"FFmpeg waveform returned exit {proc.ExitCode}: {stderr.Trim()}");

        var peaks = ComputePeaksFromPcm16(ms.GetBuffer().AsSpan(0, (int)ms.Length), buckets);

        try
        {
            Directory.CreateDirectory(waveDir);
            var outBytes = new byte[peaks.Length * sizeof(float)];
            Buffer.BlockCopy(peaks, 0, outBytes, 0, outBytes.Length);
            await File.WriteAllBytesAsync(cachePath, outBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Waveform", $"Failed to write waveform cache '{cachePath}': {ex.Message}");
        }

        return new WaveformResult(peaks, HasAudio: true);
    }

    public async Task<IReadOnlyList<float[]>> ExtractPerTrackAsync(
        VideoInfo video,
        int buckets = 600,
        CancellationToken ct = default)
    {
        if (video.AudioTracks.Count == 0)
            return Array.Empty<float[]>();

        var tasks = new Task<WaveformResult>[video.AudioTracks.Count];
        for (var i = 0; i < video.AudioTracks.Count; i++)
        {
            var trackIdx = i;
            tasks[i] = ExtractAsync(video, buckets, audioTrackIndex: trackIdx, ct: ct);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Select(r => r.Peaks).ToArray();
    }

    public async Task<WaveformResult> ExtractFromAudioFileAsync(
        AudioFileInfo audioFile,
        int buckets = 600,
        CancellationToken ct = default)
    {
        buckets = Math.Clamp(buckets, 64, 2400);
        var key = FilmstripService.ComputeCacheKey(audioFile.FilePath, audioFile.SizeBytes, $"wave_{buckets}_ext0");
        var waveDir = Path.Combine(_cacheRoot, "waves");
        var cachePath = Path.Combine(waveDir, $"{key}.bin");

        if (File.Exists(cachePath))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false);
                if (bytes.Length == buckets * sizeof(float))
                {
                    var cached = new float[buckets];
                    Buffer.BlockCopy(bytes, 0, cached, 0, bytes.Length);
                    return new WaveformResult(cached, HasAudio: true);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("Waveform", $"Cache read failed for '{cachePath}': {ex.Message}");
            }
        }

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
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(audioFile.FilePath);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0");
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("2000");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("pipe:1");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить ffmpeg для waveform внешнего аудио.");

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception ex) { AppLogger.Debug("Waveform", $"Kill on cancel failed: {ex.Message}"); }
        });

        using var ms = new MemoryStream(256 * 1024);
        var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);

        await copyTask.ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stderr = await errTask.ConfigureAwait(false);

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (proc.ExitCode != 0)
            AppLogger.Warn("Waveform", $"FFmpeg external waveform returned exit {proc.ExitCode}: {stderr.Trim()}");

        var peaks = ComputePeaksFromPcm16(ms.GetBuffer().AsSpan(0, (int)ms.Length), buckets);

        try
        {
            Directory.CreateDirectory(waveDir);
            var outBytes = new byte[peaks.Length * sizeof(float)];
            Buffer.BlockCopy(peaks, 0, outBytes, 0, outBytes.Length);
            await File.WriteAllBytesAsync(cachePath, outBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Waveform", $"Failed to write external waveform cache '{cachePath}': {ex.Message}");
        }

        return new WaveformResult(peaks, HasAudio: true);
    }

    public static float[] ComputePeaksFromPcm16(ReadOnlySpan<byte> pcmBytes, int buckets)
    {
        var peaks = new float[buckets];
        var totalSamples = pcmBytes.Length / 2;
        if (totalSamples == 0) return peaks;

        var samplesPerBucket = Math.Max(1.0, (double)totalSamples / buckets);
        for (var b = 0; b < buckets; b++)
        {
            var start = (int)(b * samplesPerBucket);
            var end = Math.Min(totalSamples, Math.Max(start + 1, (int)((b + 1) * samplesPerBucket)));
            int maxAbs = 0;
            for (var i = start; i < end; i++)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 2, 2));
                var abs = sample == short.MinValue ? 32768 : Math.Abs((int)sample);
                if (abs > maxAbs) maxAbs = abs;
            }
            peaks[b] = MathF.Min(1f, maxAbs / 32768f);
        }

        return peaks;
    }
}
