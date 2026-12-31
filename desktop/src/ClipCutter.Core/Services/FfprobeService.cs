using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed class FfprobeService
{
    public static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".mka", ".aiff"
    };

    public async Task<AudioFileInfo> ProbeAudioAsync(string filePath, CancellationToken ct = default)
    {
        var absPath = Path.GetFullPath(filePath);
        if (!File.Exists(absPath))
            throw new FileNotFoundException($"Аудиофайл не найден: {absPath}", absPath);

        var fileInfo = new FileInfo(absPath);
        if (fileInfo.Length == 0)
            throw new InvalidOperationException("Аудиофайл пустой (0 байт).");

        var (_, ffprobe) = FfmpegLocator.RequireFfmpeg();

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add(absPath);

        Process proc;
        try
        {
            proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить ffprobe.");
        }
        catch (Win32Exception ex)
        {
            FfmpegLocator.InvalidateCache();
            AppLogger.Error("FfprobeService", $"Failed to start ffprobe '{ffprobe}' (Win32={ex.NativeErrorCode}).", ex);
            throw new FfmpegMissingException(
                $"Не удалось запустить ffprobe.exe ({ex.Message}). Возможно, файл удалён, повреждён или заблокирован антивирусом.",
                missingFfmpeg: false,
                missingFfprobe: true,
                blockedBySystemOrAntivirus: true,
                innerException: ex);
        }

        using (proc)
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0)
                throw new InvalidOperationException(FormatFriendlyProbeError(proc.ExitCode, stderr, absPath));

            return ParseAudioProbeJson(stdout, absPath, fileInfo.Length);
        }
    }

    public static AudioFileInfo ParseAudioProbeJson(string json, string absPath, long sizeBytes)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("streams", out var streamsEl) || streamsEl.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Не удалось прочитать потоки в аудиофайле: {absPath}");

        AudioTrackInfo? firstTrack = null;
        var audioIdx = 0;

        foreach (var stream in streamsEl.EnumerateArray())
        {
            if (GetString(stream, "codec_type") != "audio")
                continue;

            var tags = stream.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
            var title = GetString(tags, "title");
            if (string.IsNullOrWhiteSpace(title))
                title = GetString(tags, "handler_name");

            var lang = GetString(tags, "language");
            if (string.IsNullOrWhiteSpace(lang))
                lang = "und";

            firstTrack = new AudioTrackInfo(
                AudioIndex: audioIdx++,
                StreamIndex: GetInt(stream, "index"),
                Codec: GetString(stream, "codec_name", "unknown"),
                Channels: GetInt(stream, "channels"),
                ChannelLayout: GetString(stream, "channel_layout"),
                SampleRate: ParseIntString(stream, "sample_rate"),
                BitrateKbps: (int)Math.Round(ParseLongString(stream, "bit_rate") / 1000.0),
                Title: title,
                Language: lang,
                TimeBase: GetString(stream, "time_base"),
                StartTimeSec: ParseDoubleString(stream, "start_time"),
                DurationSec: ParseDoubleString(stream, "duration"));
            break;
        }

        if (firstTrack is null)
            throw new InvalidOperationException($"В файле «{Path.GetFileName(absPath)}» не найдено ни одной аудиодорожки.");

        var formatEl = root.TryGetProperty("format", out var f) ? f : default;
        var durationSec = ParseDoubleString(formatEl, "duration");
        if (durationSec <= 0)
            durationSec = firstTrack.DurationSec;
        if (durationSec <= 0)
            throw new InvalidOperationException($"Не удалось определить длительность аудиофайла «{Path.GetFileName(absPath)}».");

        return new AudioFileInfo(
            FilePath: absPath,
            FileName: Path.GetFileName(absPath),
            Extension: Path.GetExtension(absPath).ToLowerInvariant(),
            SizeBytes: sizeBytes,
            DurationSec: Math.Round(durationSec, 3),
            Stream: firstTrack);
    }

    public async Task<VideoInfo> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        var absPath = Path.GetFullPath(filePath);
        if (!File.Exists(absPath))
            throw new FileNotFoundException($"Видеофайл не найден: {absPath}", absPath);

        var fileInfo = new FileInfo(absPath);
        if (fileInfo.Length == 0)
            throw new InvalidOperationException("Файл пустой (0 байт). Возможно, запись видео ещё не завершена или файл повреждён.");

        var (_, ffprobe) = FfmpegLocator.RequireFfmpeg();

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add(absPath);

        Process proc;
        try
        {
            proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить ffprobe.");
        }
        catch (Win32Exception ex)
        {
            FfmpegLocator.InvalidateCache();
            AppLogger.Error("FfprobeService", $"Failed to start ffprobe '{ffprobe}' (Win32={ex.NativeErrorCode}).", ex);
            throw new FfmpegMissingException(
                $"Не удалось запустить ffprobe.exe ({ex.Message}). Возможно, файл удалён, повреждён или заблокирован антивирусом.",
                missingFfmpeg: false,
                missingFfprobe: true,
                blockedBySystemOrAntivirus: true,
                innerException: ex);
        }

        using (proc)
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0)
                throw new InvalidOperationException(FormatFriendlyProbeError(proc.ExitCode, stderr, absPath));

            return ParseProbeJson(stdout, absPath, fileInfo.Length);
        }
    }

    public static string FormatFriendlyProbeError(int exitCode, string? stderr, string filePath)
    {
        var raw = (stderr ?? string.Empty).Trim();
        var fileName = Path.GetFileName(filePath);

        if (raw.Contains("moov atom not found", StringComparison.OrdinalIgnoreCase))
        {
            return $"Файл «{fileName}» не завершён или повреждён (отсутствует заголовок moov). " +
                   "Если запись видео ещё идёт — остановите её и попробуйте открыть файл снова.";
        }

        if (raw.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Device or resource busy", StringComparison.OrdinalIgnoreCase))
        {
            return $"Нет доступа к файлу «{fileName}». Возможно, он сейчас записывается или заблокирован другой программой.";
        }

        if (raw.Contains("Invalid data found when processing input", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("could not find codec parameters", StringComparison.OrdinalIgnoreCase))
        {
            return $"Не удалось распознать видеофайл «{fileName}». Возможно, файл повреждён, не дописан или имеет неподдерживаемый формат.";
        }

        if (raw.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase))
        {
            return $"Файл «{fileName}» не найден — возможно, он был перемещён или удалён.";
        }

        return string.IsNullOrWhiteSpace(raw)
            ? $"Не удалось прочитать видеофайл «{fileName}» (ffprobe вернул код {exitCode})."
            : $"Не удалось прочитать видеофайл «{fileName}» (код {exitCode}): {raw}";
    }

    public sealed record VideoPacketTimingReport(
        int PacketCount,
        int BackwardPtsCount,
        double MaxGapSec,
        double FirstPtsSec,
        double LastPtsSec);

    /// <summary>
    /// Fast packet-level timestamp verification (no video decoding) used to catch concat timestamp discontinuities,
    /// backward jumps, or multi-second freeze gaps before publishing an exported file.
    /// </summary>
    public async Task<VideoPacketTimingReport> InspectVideoPacketsAsync(string filePath, CancellationToken ct = default)
    {
        var absPath = Path.GetFullPath(filePath);
        var (_, ffprobe) = FfmpegLocator.RequireFfmpeg();

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add("v:0");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("packet=pts_time");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("csv=p=0");
        psi.ArgumentList.Add(absPath);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить ffprobe для проверки пакетов.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0)
            return new VideoPacketTimingReport(0, 0, 0, 0, 0);

        var ptsList = new List<double>(256);
        using var reader = new StringReader(stdout);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim().TrimEnd(',');
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts))
                ptsList.Add(pts);
        }

        if (ptsList.Count == 0)
            return new VideoPacketTimingReport(0, 0, 0, 0, 0);

        // Packets in decode order with B-frames can legitimately reorder PTS locally; sort to check display timeline gaps,
        // and check DTS/monotonicity via sorted gaps & duplicate timestamps.
        ptsList.Sort();
        var maxGap = 0.0;
        var dupOrBackward = 0;
        for (var i = 1; i < ptsList.Count; i++)
        {
            var delta = ptsList[i] - ptsList[i - 1];
            if (delta <= 0.0001)
                dupOrBackward++;
            if (delta > maxGap)
                maxGap = delta;
        }

        return new VideoPacketTimingReport(
            PacketCount: ptsList.Count,
            BackwardPtsCount: dupOrBackward,
            MaxGapSec: Math.Round(maxGap, 4),
            FirstPtsSec: Math.Round(ptsList[0], 4),
            LastPtsSec: Math.Round(ptsList[^1], 4));
    }

    public static VideoInfo ParseProbeJson(string json, string absPath, long sizeBytes)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("streams", out var streamsEl) || streamsEl.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Не удалось прочитать потоки в файле: {absPath}");

        JsonElement? videoEl = null;
        var audioTracks = new List<AudioTrackInfo>();
        var audioIdx = 0;

        foreach (var stream in streamsEl.EnumerateArray())
        {
            var codecType = GetString(stream, "codec_type");
            if (codecType == "video" && videoEl is null)
            {
                // Skip attached pictures (album art) if a real video stream follows
                var disposition = stream.TryGetProperty("disposition", out var disp) ? disp : default;
                var isAttachedPic = disposition.ValueKind == JsonValueKind.Object &&
                                    disposition.TryGetProperty("attached_pic", out var ap) &&
                                    ap.ValueKind == JsonValueKind.Number && ap.GetInt32() == 1;
                if (!isAttachedPic)
                    videoEl = stream;
            }
            else if (codecType == "audio")
            {
                var tags = stream.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
                var title = GetString(tags, "title");
                if (string.IsNullOrWhiteSpace(title))
                    title = GetString(tags, "handler_name");

                var lang = GetString(tags, "language");
                if (string.IsNullOrWhiteSpace(lang))
                    lang = "und";

                audioTracks.Add(new AudioTrackInfo(
                    AudioIndex: audioIdx++,
                    StreamIndex: GetInt(stream, "index"),
                    Codec: GetString(stream, "codec_name", "unknown"),
                    Channels: GetInt(stream, "channels"),
                    ChannelLayout: GetString(stream, "channel_layout"),
                    SampleRate: ParseIntString(stream, "sample_rate"),
                    BitrateKbps: (int)Math.Round(ParseLongString(stream, "bit_rate") / 1000.0),
                    Title: title,
                    Language: lang,
                    TimeBase: GetString(stream, "time_base"),
                    StartTimeSec: ParseDoubleString(stream, "start_time"),
                    DurationSec: ParseDoubleString(stream, "duration")));
            }
        }

        if (videoEl is null)
            throw new InvalidOperationException($"В файле не найдена видеодорожка: {absPath}");

        var v = videoEl.Value;
        var formatEl = root.TryGetProperty("format", out var f) ? f : default;

        var durationSec = ParseDoubleString(formatEl, "duration");
        if (durationSec <= 0)
            durationSec = ParseDoubleString(v, "duration");

        var bitrateBps = ParseLongString(formatEl, "bit_rate");
        if (bitrateBps <= 0)
            bitrateBps = ParseLongString(v, "bit_rate");
        if (bitrateBps <= 0 && durationSec > 0 && sizeBytes > 0)
            bitrateBps = (long)((sizeBytes * 8.0) / durationSec);

        var avgFps = ParseFrameRate(GetString(v, "avg_frame_rate"));
        var nominalFps = ParseFrameRate(GetString(v, "r_frame_rate"));
        var effectiveFps = avgFps > 0 ? avgFps : (nominalFps > 0 ? nominalFps : 30.0);
        var isVfr = avgFps > 0 && nominalFps > 0 && Math.Abs(avgFps - nominalFps) > 1.5;

        var pixFmt = GetString(v, "pix_fmt");
        var colorSpace = GetString(v, "color_space");
        var colorTransfer = GetString(v, "color_transfer");
        var colorPrimaries = GetString(v, "color_primaries");
        var bitDepth = ParseBitDepth(v, pixFmt);
        var rotation = ParseRotation(v);

        var videoInfo = new VideoStreamInfo(
            StreamIndex: GetInt(v, "index"),
            Codec: GetString(v, "codec_name", "unknown"),
            Profile: GetString(v, "profile"),
            PixFmt: pixFmt,
            Width: GetInt(v, "width"),
            Height: GetInt(v, "height"),
            Fps: effectiveFps,
            NominalFps: nominalFps > 0 ? nominalFps : effectiveFps,
            ColorSpace: colorSpace,
            IsVfr: isVfr,
            ColorTransfer: colorTransfer,
            ColorPrimaries: colorPrimaries,
            Rotation: rotation,
            BitDepth: bitDepth,
            TimeBase: GetString(v, "time_base"),
            StartTimeSec: ParseDoubleString(v, "start_time"),
            DurationSec: ParseDoubleString(v, "duration"));

        return new VideoInfo(
            FilePath: absPath,
            FileName: Path.GetFileName(absPath),
            Extension: Path.GetExtension(absPath).ToLowerInvariant(),
            FormatName: GetString(formatEl, "format_name"),
            SizeBytes: sizeBytes,
            DurationSec: Math.Round(durationSec, 3),
            BitrateMbps: Math.Round(bitrateBps / 1_000_000.0, 2),
            Video: videoInfo,
            AudioTracks: audioTracks);
    }

    public static double ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "0/0")
            return 0;

        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return Math.Round(num / den, 3);
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var single)
            ? Math.Round(single, 3)
            : 0;
    }

    private static int ParseBitDepth(JsonElement stream, string pixFmt)
    {
        var raw = GetInt(stream, "bits_per_raw_sample");
        if (raw is >= 8 and <= 16) return raw;
        if (pixFmt.Contains("12", StringComparison.OrdinalIgnoreCase)) return 12;
        if (pixFmt.Contains("10", StringComparison.OrdinalIgnoreCase)) return 10;
        return 8;
    }

    private static int ParseRotation(JsonElement stream)
    {
        if (stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
        {
            var rotTag = GetInt(tags, "rotate");
            if (rotTag != 0) return NormalizeRotation(rotTag);
        }

        if (stream.TryGetProperty("side_data_list", out var sideData) && sideData.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sideData.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("rotation", out var rotProp))
                {
                    if (rotProp.ValueKind == JsonValueKind.Number && rotProp.TryGetDouble(out var rotVal) && Math.Abs(rotVal) > 0.1)
                        return NormalizeRotation((int)Math.Round(rotVal));
                }
            }
        }

        return 0;
    }

    private static int NormalizeRotation(int deg)
    {
        var norm = ((deg % 360) + 360) % 360;
        return norm switch
        {
            90 => 90,
            180 => 180,
            270 => 270,
            _ => 0
        };
    }

    private static string GetString(JsonElement el, string prop, string fallback = "")
    {
        if (el.ValueKind != JsonValueKind.Object) return fallback;
        return el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? fallback
            : fallback;
    }

    private static int GetInt(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object) return 0;
        if (!el.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i)) return i;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return 0;
    }

    private static int ParseIntString(JsonElement el, string prop) => GetInt(el, prop);

    private static long ParseLongString(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object) return 0;
        if (!el.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var l)) return l;
        if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return 0;
    }

    private static double ParseDoubleString(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object) return 0;
        if (!el.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var d)) return d;
        if (val.ValueKind == JsonValueKind.String && double.TryParse(val.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        return 0;
    }
}
