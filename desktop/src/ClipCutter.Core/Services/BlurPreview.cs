using System.Diagnostics;
using System.Globalization;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public static class BlurPreview
{
    // One still in memory only. Do not write unredacted frames to the filmstrip cache.
    public static async Task<byte[]> ReadFrameAsync(VideoInfo source, double position,
        IReadOnlyList<BlurRegion> regions, CancellationToken token)
    {
        var filters = BlurFilter.BuildAtTimestamp(regions, source.Video, position);
        if (filters.Length > 0) filters += ",";
        filters += "scale=1440:900:force_original_aspect_ratio=decrease:flags=bilinear,setsar=1";
        var start = new ProcessStartInfo(FfmpegLocator.RequireFfmpeg().Ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] {
            "-nostdin", "-v", "error", "-ss", position.ToString("0.#########", CultureInfo.InvariantCulture),
            "-threads", "4", "-i", source.FilePath, "-map", "0:v:0", "-an", "-frames:v", "1",
            "-vf", filters, "-c:v", "png", "-compression_level", "1", "-f", "image2pipe", "pipe:1" })
            start.ArgumentList.Add(arg);

        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg не запустился.");
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        using var output = new MemoryStream();
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(output, token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { _ = await errors.ConfigureAwait(false); } catch { }
            throw;
        }
        var message = await errors.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 || output.Length == 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "Нет кадра. Сдвиньте курсор назад." : message);
        return output.ToArray();
    }
}
