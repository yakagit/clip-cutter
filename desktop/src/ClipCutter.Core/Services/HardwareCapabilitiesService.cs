using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ClipCutter.Core.Services;

public enum GpuVendor
{
    CpuOnly,
    Nvidia,
    Amd,
    Intel
}

public enum VideoCodecFamily
{
    H264,
    Hevc,
    Av1,
    Vp9,
    ProRes,
    Copy
}

public sealed record EncoderResolution(
    string EncoderName,
    GpuVendor Vendor,
    bool IsHardware);

public sealed record HardwareCapabilities(
    GpuVendor PreferredVendor,
    bool SupportsCudaPipeline,
    IReadOnlySet<string> AvailableEncoders,
    IReadOnlySet<string> VerifiedEncoders,
    string SummaryText)
{
    public bool HasNvenc => VerifiedEncoders.Contains("h264_nvenc") || VerifiedEncoders.Contains("hevc_nvenc") || VerifiedEncoders.Contains("av1_nvenc");
    public bool HasAmf => VerifiedEncoders.Contains("h264_amf") || VerifiedEncoders.Contains("hevc_amf") || VerifiedEncoders.Contains("av1_amf");
    public bool HasQsv => VerifiedEncoders.Contains("h264_qsv") || VerifiedEncoders.Contains("hevc_qsv") || VerifiedEncoders.Contains("av1_qsv");
    public bool HasAnyHardwareEncoder => HasNvenc || HasAmf || HasQsv;

    public bool SupportsEncoder(string encoderName) => VerifiedEncoders.Contains(encoderName);

    public EncoderResolution ResolveBestEncoder(VideoCodecFamily family, bool preferHardware = true)
    {
        if (family == VideoCodecFamily.Copy)
            return new EncoderResolution("copy", GpuVendor.CpuOnly, IsHardware: false);

        if (family == VideoCodecFamily.Vp9)
            return new EncoderResolution("libvpx-vp9", GpuVendor.CpuOnly, IsHardware: false);

        if (family == VideoCodecFamily.ProRes)
            return new EncoderResolution("prores_ks", GpuVendor.CpuOnly, IsHardware: false);

        string[] hwCandidates = family switch
        {
            VideoCodecFamily.H264 => ["h264_nvenc", "h264_amf", "h264_qsv"],
            VideoCodecFamily.Hevc => ["hevc_nvenc", "hevc_amf", "hevc_qsv"],
            VideoCodecFamily.Av1 => ["av1_nvenc", "av1_amf", "av1_qsv"],
            _ => []
        };

        if (preferHardware)
        {
            foreach (var enc in hwCandidates)
            {
                if (VerifiedEncoders.Contains(enc))
                {
                    var vendor = enc.EndsWith("_nvenc", StringComparison.Ordinal) ? GpuVendor.Nvidia
                        : enc.EndsWith("_amf", StringComparison.Ordinal) ? GpuVendor.Amd
                        : GpuVendor.Intel;
                    return new EncoderResolution(enc, vendor, IsHardware: true);
                }
            }
        }

        // Software fallbacks
        return family switch
        {
            VideoCodecFamily.Hevc => new EncoderResolution("libx265", GpuVendor.CpuOnly, IsHardware: false),
            VideoCodecFamily.Av1 => AvailableEncoders.Contains("libsvtav1") || VerifiedEncoders.Contains("libsvtav1")
                ? new EncoderResolution("libsvtav1", GpuVendor.CpuOnly, IsHardware: false)
                : new EncoderResolution("libaom-av1", GpuVendor.CpuOnly, IsHardware: false),
            _ => new EncoderResolution("libx264", GpuVendor.CpuOnly, IsHardware: false)
        };
    }

    public static HardwareCapabilities CpuFallback() => new(
        PreferredVendor: GpuVendor.CpuOnly,
        SupportsCudaPipeline: false,
        AvailableEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "libx264", "libx265", "libsvtav1", "libvpx-vp9", "prores_ks" },
        VerifiedEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "libx264" },
        SummaryText: "CPU (libx264 / программное кодирование)");
}

/// <summary>
/// Auto-detects and smoke-tests hardware video encoders (NVIDIA NVENC, AMD AMF, Intel QSV)
/// and software encoders available to the configured FFmpeg binary.
/// </summary>
public sealed partial class HardwareCapabilitiesService
{
    private static readonly Lock CacheLock = new();
    private static HardwareCapabilities? _cached;

    private static readonly string[] HardwareProbeOrder =
    [
        "h264_nvenc", "hevc_nvenc", "av1_nvenc",
        "h264_amf", "hevc_amf", "av1_amf",
        "h264_qsv", "hevc_qsv", "av1_qsv"
    ];

    private static readonly string[] SoftwareEncodersToTrack =
    [
        "libx264", "libx265", "libsvtav1", "libaom-av1", "libvpx-vp9", "prores_ks"
    ];

    [GeneratedRegex(@"^\s*[VAS\.][F\.][S\.][X\.][B\.][D\.]\s+([a-zA-Z0-9_\-]+)\s", RegexOptions.Compiled)]
    private static partial Regex EncoderLineRegex();

    public static HardwareCapabilities? Cached
    {
        get
        {
            lock (CacheLock)
                return _cached;
        }
    }

    public static void InvalidateCache()
    {
        lock (CacheLock)
            _cached = null;
    }

    public async Task<HardwareCapabilities> DetectAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            lock (CacheLock)
            {
                if (_cached is not null)
                    return _cached;
            }
        }

        var tools = FfmpegLocator.Locate();
        if (!tools.HasFfmpeg)
        {
            AppLogger.Warn("HwCaps", "FFmpeg not found during hardware capability detection; using CPU fallback.");
            var fallback = HardwareCapabilities.CpuFallback();
            lock (CacheLock) _cached = fallback;
            return fallback;
        }

        var ffmpeg = tools.FfmpegPath!;
        var caps = await ProbeExecutableAsync(ffmpeg, ct).ConfigureAwait(false);

        lock (CacheLock)
            _cached = caps;

        return caps;
    }

    /// <summary>
    /// Probes encoders for an explicit FFmpeg executable without mutating the global capability cache.
    /// </summary>
    public async Task<HardwareCapabilities> DetectForExecutableAsync(string? ffmpegPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            return HardwareCapabilities.CpuFallback();

        return await ProbeExecutableAsync(ffmpegPath, ct).ConfigureAwait(false);
    }

    private async Task<HardwareCapabilities> ProbeExecutableAsync(string ffmpeg, CancellationToken ct)
    {
        var available = await QueryCompiledEncodersAsync(ffmpeg, ct).ConfigureAwait(false);
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sw in SoftwareEncodersToTrack)
        {
            if (available.Contains(sw))
                verified.Add(sw);
        }

        var hwCandidates = HardwareProbeOrder.Where(available.Contains).ToList();
        var probeTasks = hwCandidates.Select(async enc =>
        {
            var ok = await SmokeTestEncoderAsync(ffmpeg, enc, ct).ConfigureAwait(false);
            return (enc, ok);
        }).ToList();

        var results = await Task.WhenAll(probeTasks).ConfigureAwait(false);
        foreach (var (enc, ok) in results)
        {
            if (ok)
                verified.Add(enc);
        }

        var supportsCuda = false;
        if (verified.Contains("h264_nvenc") || verified.Contains("hevc_nvenc"))
        {
            supportsCuda = await SmokeTestCudaPipelineAsync(ffmpeg, ct).ConfigureAwait(false);
        }

        var caps = BuildCapabilities(available, verified, supportsCuda);
        AppLogger.Info("HwCaps", $"Detected: {caps.SummaryText} | CUDA={caps.SupportsCudaPipeline} | VerifiedHW=[{string.Join(", ", hwCandidates.Where(verified.Contains))}]");
        return caps;
    }

    public static HardwareCapabilities BuildCapabilities(
        IReadOnlySet<string> availableEncoders,
        IReadOnlySet<string> verifiedEncoders,
        bool supportsCudaPipeline)
    {
        var hasNvenc = verifiedEncoders.Contains("h264_nvenc") || verifiedEncoders.Contains("hevc_nvenc") || verifiedEncoders.Contains("av1_nvenc");
        var hasAmf = verifiedEncoders.Contains("h264_amf") || verifiedEncoders.Contains("hevc_amf") || verifiedEncoders.Contains("av1_amf");
        var hasQsv = verifiedEncoders.Contains("h264_qsv") || verifiedEncoders.Contains("hevc_qsv") || verifiedEncoders.Contains("av1_qsv");

        var vendor = hasNvenc ? GpuVendor.Nvidia
            : hasAmf ? GpuVendor.Amd
            : hasQsv ? GpuVendor.Intel
            : GpuVendor.CpuOnly;

        var parts = new List<string>();
        if (hasNvenc)
        {
            var codecs = FormatVendorCodecs(verifiedEncoders, "_nvenc");
            parts.Add($"NVIDIA NVENC ({codecs})");
        }
        if (hasAmf)
        {
            var codecs = FormatVendorCodecs(verifiedEncoders, "_amf");
            parts.Add($"AMD AMF ({codecs})");
        }
        if (hasQsv)
        {
            var codecs = FormatVendorCodecs(verifiedEncoders, "_qsv");
            parts.Add($"Intel QSV ({codecs})");
        }

        var summary = parts.Count > 0
            ? string.Join(" + ", parts)
            : "CPU (программное кодирование)";

        return new HardwareCapabilities(
            PreferredVendor: vendor,
            SupportsCudaPipeline: supportsCudaPipeline && hasNvenc,
            AvailableEncoders: availableEncoders,
            VerifiedEncoders: verifiedEncoders,
            SummaryText: summary);
    }

    public static HashSet<string> ParseEncodersOutput(string output)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var sr = new StringReader(output);
        while (sr.ReadLine() is { } line)
        {
            var m = EncoderLineRegex().Match(line);
            if (m.Success)
                set.Add(m.Groups[1].Value);
        }
        return set;
    }

    private static string FormatVendorCodecs(IReadOnlySet<string> verified, string suffix)
    {
        var list = new List<string>(3);
        if (verified.Contains("h264" + suffix)) list.Add("H.264");
        if (verified.Contains("hevc" + suffix)) list.Add("HEVC");
        if (verified.Contains("av1" + suffix)) list.Add("AV1");
        return string.Join("/", list);
    }

    private static async Task<HashSet<string>> QueryCompiledEncodersAsync(string ffmpegPath, CancellationToken ct)
    {
        var (ok, stdout, _) = await RunProbeProcessAsync(
            ffmpegPath,
            ["-hide_banner", "-encoders"],
            timeoutMs: 6000,
            ct).ConfigureAwait(false);

        return ok ? ParseEncodersOutput(stdout) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<bool> SmokeTestEncoderAsync(string ffmpegPath, string encoderName, CancellationToken ct)
    {
        // Fast 1-frame 256x144 black test frame encoded to null muxer (~150-350ms)
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=256x144:r=30:d=0.1",
            "-frames:v", "1",
            "-pix_fmt", "yuv420p",
            "-c:v", encoderName,
            "-f", "null", "-"
        };

        var (ok, _, stderr) = await RunProbeProcessAsync(ffmpegPath, args, timeoutMs: 5000, ct).ConfigureAwait(false);
        if (!ok)
            AppLogger.Debug("HwCaps", $"Encoder smoke-test '{encoderName}' unavailable: {FirstLine(stderr)}");
        return ok;
    }

    private static async Task<bool> SmokeTestCudaPipelineAsync(string ffmpegPath, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-init_hw_device", "cuda=cu:0",
            "-filter_hw_device", "cu",
            "-f", "lavfi", "-i", "color=c=black:s=256x144:r=30:d=0.1",
            "-frames:v", "1",
            "-vf", "format=nv12,hwupload_cuda,scale_cuda=128:72",
            "-c:v", "h264_nvenc",
            "-f", "null", "-"
        };

        var (ok, _, stderr) = await RunProbeProcessAsync(ffmpegPath, args, timeoutMs: 5000, ct).ConfigureAwait(false);
        if (!ok)
            AppLogger.Debug("HwCaps", $"CUDA filter pipeline smoke-test failed: {FirstLine(stderr)}");
        return ok;
    }

    private static async Task<(bool Ok, string Stdout, string Stderr)> RunProbeProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        int timeoutMs,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (false, string.Empty, "Process.Start returned null");

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeoutMs);

            using var reg = linkedCts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch (Exception ex) { AppLogger.Debug("HwCaps", $"Kill probe failed: {ex.Message}"); }
            });

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(linkedCts.Token);

            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            return (proc.ExitCode == 0, stdout, stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, string.Empty, "Timeout");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var idx = text.IndexOfAny(['\r', '\n']);
        return idx >= 0 ? text[..idx].Trim() : text.Trim();
    }
}
