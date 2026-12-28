using System.Diagnostics;
using ClipCutter.Core.Services;

namespace ClipCutter.Tests;

/// <summary>
/// Generates small, self-contained synthetic test videos via FFmpeg lavfi in a temporary folder,
/// eliminating any dependency on local user files.
/// </summary>
public sealed class SyntheticMediaFixture : IDisposable
{
    public string TempRoot { get; }
    public bool HasFfmpeg { get; }
    public string MultiTrackClipPath { get; }
    public string SilentClipPath { get; }
    public string CyrillicClipPath { get; }
    public string BarcodedSourcePath { get; }
    public string DifferentTimescalePath { get; }
    public string ShortVideoLongAudioPath { get; }
    public string ShortAudioLongVideoPath { get; }

    public SyntheticMediaFixture()
    {
        TempRoot = Path.Combine(Path.GetTempPath(), $"clipcutter_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(TempRoot);

        var tools = FfmpegLocator.Locate();
        HasFfmpeg = tools.HasFfmpeg && tools.HasFfprobe;

        var requireFfmpeg = string.Equals(Environment.GetEnvironmentVariable("CLIPCUTTER_REQUIRE_FFMPEG"), "1", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
        if (!HasFfmpeg && requireFfmpeg)
        {
            throw new InvalidOperationException("FFmpeg/FFprobe are required in CI (CLIPCUTTER_REQUIRE_FFMPEG=1) but were not found.");
        }

        MultiTrackClipPath = Path.Combine(TempRoot, "sample_multitrack.mp4");
        SilentClipPath = Path.Combine(TempRoot, "sample_silent.mp4");
        var cyrDir = Path.Combine(TempRoot, "Видео клипы с пробелами");
        Directory.CreateDirectory(cyrDir);
        CyrillicClipPath = Path.Combine(cyrDir, "Тест ролик 01.mp4");
        BarcodedSourcePath = Path.Combine(TempRoot, "barcoded_source.mp4");
        DifferentTimescalePath = Path.Combine(TempRoot, "barcoded_timescale90k.mp4");
        ShortVideoLongAudioPath = Path.Combine(TempRoot, "short_video_long_audio.mp4");
        ShortAudioLongVideoPath = Path.Combine(TempRoot, "short_audio_long_video.mp4");

        if (!HasFfmpeg)
            return;

        // 1. 4-second 1280x720 @ 30fps H.264 clip with 2 distinct audio tracks (440Hz + 880Hz)
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=4",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4",
            "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=4",
            "-map", "0:v:0", "-map", "1:a:0", "-map", "2:a:0",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-b:v", "2500k",
            "-c:a", "aac", "-b:a", "128k",
            "-metadata:s:a:0", "title=Game Audio",
            "-metadata:s:a:1", "title=Microphone",
            MultiTrackClipPath
        ]);

        // 2. 3-second 640x360 silent clip (no audio stream)
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=3",
            "-an",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            SilentClipPath
        ]);

        // 3. Copy to Cyrillic path with spaces
        File.Copy(MultiTrackClipPath, CyrillicClipPath, overwrite: true);

        // 4. 6-second 256x144 @ 30fps barcoded H.264 clip (180 frames, GOP=90, B-frames=3, tones 440/880/1320 Hz)
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "nullsrc=s=256x144:r=30:d=6,geq=lum='60+140*mod(floor(N/pow(2,floor(X/32))),2)':cb=128:cr=128",
            "-f", "lavfi", "-i", "aevalsrc=0.15*sin(2*PI*(440+440*floor(t/2))*t):s=48000:d=6",
            "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-crf", "16", "-g", "90", "-keyint_min", "90", "-sc_threshold", "0", "-bf", "3", "-x264-params", "b-adapt=0",
            "-c:a", "aac", "-b:a", "128k",
            BarcodedSourcePath
        ]);

        // 5. Same barcoded clip remuxed with 90000 timescale (used to catch FastConcat timescale bugs)
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-i", BarcodedSourcePath,
            "-c", "copy", "-video_track_timescale", "90000",
            DifferentTimescalePath
        ]);

        // 6. Short video (3s) + long audio (6s)
        var shortVideoOnly = Path.Combine(TempRoot, "short_v_only.mp4");
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-i", BarcodedSourcePath, "-t", "3", "-an", "-c:v", "copy",
            shortVideoOnly
        ]);
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-i", shortVideoOnly, "-i", BarcodedSourcePath,
            "-map", "0:v", "-map", "1:a", "-c", "copy",
            ShortVideoLongAudioPath
        ]);

        // 7. Long video (6s) + short audio (3s)
        var shortAudioOnly = Path.Combine(TempRoot, "short_a_only.m4a");
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-i", BarcodedSourcePath, "-t", "3", "-vn", "-c:a", "copy",
            shortAudioOnly
        ]);
        RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-i", BarcodedSourcePath, "-i", shortAudioOnly,
            "-map", "0:v", "-map", "1:a", "-c", "copy",
            ShortAudioLongVideoPath
        ]);
    }

    public static void RunFfmpeg(string ffmpegPath, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg for synthetic fixture.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        _ = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg fixture generation failed ({proc.ExitCode}): {stderr}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(TempRoot))
                Directory.Delete(TempRoot, recursive: true);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("SyntheticFixture", $"Cleanup warning: {ex.Message}");
        }
    }
}
