using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed class FilmstripService
{
    private readonly string _cacheRoot;
    private readonly long _maxCacheBytes;

    public FilmstripService(string? cacheRoot = null, long maxCacheBytes = 250L * 1024 * 1024)
    {
        _cacheRoot = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClipCutter", "cache");
        _maxCacheBytes = maxCacheBytes;
    }

    public async Task<FilmstripResult> ExtractAsync(
        VideoInfo video,
        int count = 24,
        int height = 72,
        CancellationToken ct = default)
    {
        count = Math.Clamp(count, 4, 60);
        var key = ComputeCacheKey(video.FilePath, video.SizeBytes, $"thumbs_{count}_{height}");
        var outDir = Path.Combine(_cacheRoot, "thumbs", key);
        var intervalSec = Math.Max(0.25, video.DurationSec / count);

        if (Directory.Exists(outDir))
        {
            var existing = Directory.GetFiles(outDir, "frame_*.jpg")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (existing.Count >= Math.Max(1, count / 2))
            {
                try { Directory.SetLastWriteTimeUtc(outDir, DateTime.UtcNow); }
                catch (Exception ex) { AppLogger.Debug("Filmstrip", $"Failed to update cache mtime: {ex.Message}"); }
                return new FilmstripResult(outDir, existing, intervalSec);
            }
        }

        Directory.CreateDirectory(outDir);
        var (ffmpeg, _) = FfmpegLocator.RequireFfmpeg();

        // Fast filmstrip extraction: use hardware decode when safe, or skip_frame nokey for long videos
        var fps = (count / Math.Max(video.DurationSec, 0.5)).ToString("0.0000", CultureInfo.InvariantCulture);
        var pattern = Path.Combine(outDir, "frame_%03d.jpg");

        var args = new List<string>
        {
            "-hide_banner", "-y", "-loglevel", "error"
        };

        // For videos > 40s, skipping non-keyframes speeds up thumbnail extraction ~10x
        if (video.DurationSec > 40)
            args.AddRange(["-skip_frame", "nokey"]);

        args.AddRange([
            "-i", video.FilePath,
            "-vf", $"fps={fps},scale=-2:{height}:flags=fast_bilinear",
            "-frames:v", count.ToString(CultureInfo.InvariantCulture),
            "-q:v", "6",
            pattern
        ]);

        var ok = await RunHiddenFfmpegAsync(ffmpeg, args, ct).ConfigureAwait(false);
        if (!ok && video.DurationSec > 40)
        {
            // Retry without skip_frame if container had very sparse keyframes
            var retryArgs = new List<string>
            {
                "-hide_banner", "-y", "-loglevel", "error",
                "-i", video.FilePath,
                "-vf", $"fps={fps},scale=-2:{height}:flags=fast_bilinear",
                "-frames:v", count.ToString(CultureInfo.InvariantCulture),
                "-q:v", "6",
                pattern
            };
            await RunHiddenFfmpegAsync(ffmpeg, retryArgs, ct).ConfigureAwait(false);
        }

        var frames = Directory.Exists(outDir)
            ? Directory.GetFiles(outDir, "frame_*.jpg").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();

        _ = Task.Run(PruneCacheIfNeeded, CancellationToken.None);

        return new FilmstripResult(outDir, frames, intervalSec);
    }

    public static string ComputeCacheKey(string filePath, long sizeBytes, string tag)
    {
        var mtime = File.Exists(filePath) ? File.GetLastWriteTimeUtc(filePath).Ticks : 0L;
        var input = $"{Path.GetFullPath(filePath).ToLowerInvariant()}|{sizeBytes}|{mtime}|{tag}";
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash)[..16];
    }

    public void PruneCacheIfNeeded()
    {
        try
        {
            var thumbsRoot = Path.Combine(_cacheRoot, "thumbs");
            if (!Directory.Exists(thumbsRoot)) return;

            var dirs = Directory.GetDirectories(thumbsRoot)
                .Select(d => new DirectoryInfo(d))
                .OrderBy(d => d.LastWriteTimeUtc)
                .ToList();

            long total = 0;
            var sizes = new List<(DirectoryInfo Dir, long Size)>(dirs.Count);
            foreach (var d in dirs)
            {
                long sz = 0;
                foreach (var f in d.EnumerateFiles("*", SearchOption.AllDirectories))
                    sz += f.Length;
                total += sz;
                sizes.Add((d, sz));
            }

            foreach (var (dir, sz) in sizes)
            {
                if (total <= _maxCacheBytes) break;
                try
                {
                    dir.Delete(recursive: true);
                    total -= sz;
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("Filmstrip", $"Failed to prune cache dir '{dir.Name}': {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Filmstrip", "Cache pruning failed.", ex);
        }
    }

    private static async Task<bool> RunHiddenFfmpegAsync(string ffmpeg, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            AppLogger.Warn("Filmstrip", "Failed to start ffmpeg process for thumbnail extraction.");
            return false;
        }

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception ex) { AppLogger.Debug("Filmstrip", $"Kill on cancel failed: {ex.Message}"); }
        });

        // Drain stdout & stderr concurrently BEFORE WaitForExitAsync to prevent pipe buffer deadlock
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0 && !ct.IsCancellationRequested)
        {
            AppLogger.Warn("Filmstrip", $"FFmpeg thumbnail extraction failed (exit {proc.ExitCode}): {stderr.Trim()}");
            return false;
        }

        return proc.ExitCode == 0;
    }
}
