using System.Globalization;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public enum VideoPipelineMode
{
    StreamCopy,
    HybridCopy,
    CudaFull,
    CpuDecodeHardware,
    CpuSoftware,
    GifPalette
}

public sealed record BuiltExportCommand(
    IReadOnlyList<string> Arguments,
    VideoPipelineMode PipelineMode,
    string ModeLabel,
    int TargetHeight,
    int AudioBitrateKbps,
    int EstimatedVideoKbps,
    string VideoEncoder = "copy",
    int TargetWidth = 0);

public sealed record TargetSizeAssessment(
    bool IsReachable,
    double MinimumReachableMB,
    int TargetVideoKbps,
    int AudioKbps,
    int TotalBudgetKbps);

public static class ExportArgumentBuilder
{
    private const int MinFeasibleVideoKbps = 64;

    private static string F(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    private static readonly HashSet<string> CudaDecodableCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "h264", "hevc", "av1", "vp9", "vp8", "mpeg2video", "vc1", "mpeg4"
    };

    private static readonly HashSet<string> Standard8BitPixFmts = new(StringComparer.OrdinalIgnoreCase)
    {
        "yuv420p", "nv12", "yuvj420p", ""
    };

    public static bool CanUseCudaDecode(VideoStreamInfo video) =>
        CudaDecodableCodecs.Contains(video.Codec) &&
        Standard8BitPixFmts.Contains(video.PixFmt) &&
        video.Rotation == 0 &&
        !video.IsHdr &&
        !video.Is10Bit &&
        video.Width % 2 == 0 &&
        video.Height % 2 == 0;

    public static BuiltExportCommand Build(
        VideoInfo source,
        ExportOptions options,
        VideoPipelineMode? forcedPipeline = null,
        HardwareCapabilities? capabilities = null)
    {
        var duration = Math.Max(0.02, options.EndSec - options.StartSec);
        var isToEnd = options.EndSec >= source.DurationSec - 0.0005;
        var effContainer = FormatCompatibility.ResolveEffectiveContainer(options.Container, source.Extension);

        // 0. Animated GIF pipeline
        if (effContainer == OutputContainer.Gif)
        {
            return BuildGifCommand(source, options, duration, isToEnd);
        }

        // Validate container <-> codec compatibility when explicit codecs chosen
        var compat = FormatCompatibility.Check(options.Container, options.VideoCodec, options.AudioCodec, source.Extension);
        if (!compat.IsCompatible)
        {
            throw new InvalidOperationException(compat.WarningMessage ?? "Несовместимая комбинация контейнера и кодеков.");
        }

        // 1. Hybrid Stream Copy video + mix/encode audio
        if (options.VideoCodec == OutputVideoCodec.HybridCopyVideoMixAudio)
        {
            return BuildHybridCopy(source, options, effContainer, duration, isToEnd);
        }

        // 2. Pure Stream Copy path
        var wantsStreamCopy = options.VideoCodec == OutputVideoCodec.StreamCopy
                              || (options.VideoCodec == OutputVideoCodec.Auto && !options.OptimizeSize && options.UseStreamCopy);
        if (wantsStreamCopy)
        {
            return BuildStreamCopy(source, options, effContainer, duration, isToEnd);
        }

        // 3. Full re-encode path: resolve video codec, encoder, resolution, fit mode, FPS, HDR/10-bit
        var codecFamily = ResolveCodecFamily(options, effContainer);
        var forceCpu = !options.PreferHardwareEncoding
                       || (options.VideoCodec == OutputVideoCodec.Auto && options.OptimizeSize && options.TargetSizeMB <= 0 && options.Preset == ExportPreset.X264Cpu)
                       || codecFamily is VideoCodecFamily.Vp9 or VideoCodecFamily.ProRes
                       || forcedPipeline == VideoPipelineMode.CpuSoftware;

        var effectiveCaps = capabilities ?? HardwareCapabilitiesService.Cached ?? AssumeNvencCapabilities();
        var encoder = effectiveCaps.ResolveBestEncoder(codecFamily, preferHardware: !forceCpu);

        var (targetW, targetH, needsResize, targetVideoKbps, audioKbps) =
            ResolveDimensionsAndBitrate(source, options, duration);

        var needsOddFix = source.Video.DisplayWidth % 2 != 0 || source.Video.DisplayHeight % 2 != 0;
        var needsComplexCpuFilter = (needsResize && options.FitMode != ResizeFitMode.Fit)
                                    || options.TargetFps > 0
                                    || source.Video.IsHdr
                                    || source.Video.Is10Bit
                                    || needsOddFix;

        VideoPipelineMode pipeline;
        if (forceCpu || !encoder.IsHardware)
        {
            pipeline = VideoPipelineMode.CpuSoftware;
        }
        else if (forcedPipeline.HasValue)
        {
            pipeline = forcedPipeline.Value;
        }
        else if (encoder.Vendor == GpuVendor.Nvidia
                 && effectiveCaps.SupportsCudaPipeline
                 && CanUseCudaDecode(source.Video)
                 && !needsComplexCpuFilter)
        {
            pipeline = VideoPipelineMode.CudaFull;
        }
        else
        {
            pipeline = VideoPipelineMode.CpuDecodeHardware;
        }

        var args = new List<string>(64);

        // Input hardware accel (must precede -i)
        if (pipeline == VideoPipelineMode.CudaFull)
        {
            args.AddRange(["-threads", "4", "-hwaccel", "cuda", "-hwaccel_output_format", "cuda"]);
        }

        if (options.StartSec > 0.0005)
            args.AddRange(["-ss", F(options.StartSec)]);

        args.AddRange(["-i", options.InputPath]);

        if (!isToEnd)
            args.AddRange(["-t", F(duration)]);
        else if (source.HasStreamDurationMismatch && source.Video.DurationSec > 0.05)
            args.AddRange(["-t", F(Math.Max(0.02, source.Video.DurationSec - options.StartSec))]);

        // Audio mapping & optional amix
        var activeAudioIndices = ResolveAudioIndices(source, options);
        var hasAudio = activeAudioIndices.Count > 0;
        var useAmix = hasAudio && activeAudioIndices.Count > 1;

        if (useAmix)
        {
            var inputs = string.Concat(activeAudioIndices.Select(i => $"[0:a:{i}]"));
            args.AddRange([
                "-filter_complex",
                $"{inputs}amix=inputs={activeAudioIndices.Count}:duration=longest:normalize=0[aout]",
                "-map", "0:v:0",
                "-map", "[aout]"
            ]);
        }
        else
        {
            args.AddRange(["-map", "0:v:0"]);
            if (hasAudio)
                args.AddRange(["-map", $"0:a:{activeAudioIndices[0]}"]);
            else
                args.Add("-an");
        }

        // Video filter chain (resize / fit / pad / crop / stretch / odd-dim fix / HDR tonemap / FPS)
        var preserve10Bit = ShouldPreserve10Bit(source.Video, options.HdrMode, codecFamily);
        var vfChain = BuildVideoFilterChain(source.Video, options, pipeline, targetW, targetH, needsResize, needsOddFix, preserve10Bit);
        if (!string.IsNullOrEmpty(vfChain))
            args.AddRange(["-vf", vfChain]);

        if (options.TargetFps > 0)
            args.AddRange(["-r", options.TargetFps.ToString(CultureInfo.InvariantCulture), "-fps_mode", "cfr"]);
        else if (source.Video.IsVfr)
            args.AddRange(["-fps_mode", "vfr"]);

        // Video encoder arguments
        string modeLabel;
        if (codecFamily == VideoCodecFamily.ProRes)
        {
            modeLabel = "Apple ProRes 422";
            args.AddRange(["-c:v", "prores_ks", "-profile:v", "2", "-vendor", "apl0"]);
            targetVideoKbps = 45000;
            audioKbps = 256;
        }
        else if (codecFamily == VideoCodecFamily.Vp9)
        {
            if (options.OptimizeSize && options.TargetSizeMB > 0)
            {
                modeLabel = $"VP9 под {options.TargetSizeMB:0.#} МБ";
                args.AddRange(["-c:v", "libvpx-vp9", "-b:v", $"{targetVideoKbps}k", "-deadline", "good", "-cpu-used", "3", "-row-mt", "1"]);
            }
            else
            {
                modeLabel = "VP9 (CPU)";
                args.AddRange(["-c:v", "libvpx-vp9", "-crf", "31", "-b:v", "0", "-deadline", "good", "-cpu-used", "3", "-row-mt", "1"]);
                targetVideoKbps = 4000;
            }
        }
        else if (options.OptimizeSize && options.TargetSizeMB > 0)
        {
            modeLabel = $"Целевой размер {options.TargetSizeMB:0.#} МБ ({FormatEncoderShort(encoder)})";
            AppendTargetSizeEncoderArgs(args, encoder, targetVideoKbps);
        }
        else if (!options.OptimizeSize)
        {
            modeLabel = $"Точный рез HQ ({FormatEncoderShort(encoder)})";
            AppendHighQualityArgs(args, encoder);
            targetVideoKbps = 12000;
            audioKbps = 160;
        }
        else
        {
            (modeLabel, targetVideoKbps, audioKbps) = AppendPresetEncoderArgs(args, options.Preset, codecFamily, encoder);
        }

        // Pixel format & HDR metadata
        if (pipeline != VideoPipelineMode.CudaFull)
        {
            if (codecFamily == VideoCodecFamily.ProRes)
            {
                args.AddRange(["-pix_fmt", "yuv422p10le"]);
            }
            else if (preserve10Bit)
            {
                var pix10 = encoder.Vendor == GpuVendor.Nvidia ? "p010le" : "yuv420p10le";
                args.AddRange(["-pix_fmt", pix10]);
                if (source.Video.IsHdr)
                {
                    if (!string.IsNullOrEmpty(source.Video.ColorPrimaries))
                        args.AddRange(["-color_primaries", source.Video.ColorPrimaries]);
                    if (!string.IsNullOrEmpty(source.Video.ColorTransfer))
                        args.AddRange(["-color_trc", source.Video.ColorTransfer]);
                    if (!string.IsNullOrEmpty(source.Video.ColorSpace))
                        args.AddRange(["-colorspace", source.Video.ColorSpace]);
                }
            }
            else
            {
                args.AddRange(["-pix_fmt", "yuv420p"]);
            }
        }

        // Audio encoder arguments
        if (hasAudio)
        {
            AppendAudioEncoderArgs(args, options.AudioCodec, effContainer, useAmix, audioKbps);
        }

        if (effContainer is OutputContainer.Mp4 or OutputContainer.Mov)
            args.AddRange(["-movflags", "+faststart"]);

        args.Add(options.OutputPath);

        return new BuiltExportCommand(
            Arguments: args,
            PipelineMode: pipeline,
            ModeLabel: modeLabel,
            TargetHeight: targetH,
            AudioBitrateKbps: hasAudio ? audioKbps : 0,
            EstimatedVideoKbps: targetVideoKbps,
            VideoEncoder: encoder.EncoderName,
            TargetWidth: targetW);
    }

    private static BuiltExportCommand BuildHybridCopy(
        VideoInfo source,
        ExportOptions options,
        OutputContainer effContainer,
        double duration,
        bool isToEnd)
    {
        var args = new List<string>(36);
        if (options.StartSec > 0.0005)
        {
            // Keep copied video and mixed audio aligned to the same input keyframe
            // so audio never starts seconds after the first copied video frame.
            args.Add("-noaccurate_seek");
            args.AddRange(["-ss", F(options.StartSec)]);
        }

        args.AddRange(["-i", options.InputPath]);

        if (!isToEnd)
            args.AddRange(["-t", F(duration)]);

        var activeAudio = ResolveAudioIndices(source, options);
        var hasAudio = activeAudio.Count > 0;
        var useAmix = hasAudio && activeAudio.Count > 1;

        if (useAmix)
        {
            var inputs = string.Concat(activeAudio.Select(i => $"[0:a:{i}]"));
            args.AddRange([
                "-filter_complex",
                $"{inputs}amix=inputs={activeAudio.Count}:duration=longest:normalize=0[aout]",
                "-map", "0:v:0",
                "-map", "[aout]"
            ]);
        }
        else
        {
            args.AddRange(["-map", "0:v:0"]);
            if (hasAudio)
                args.AddRange(["-map", $"0:a:{activeAudio[0]}"]);
            else
                args.Add("-an");
        }

        args.AddRange(["-c:v", "copy", "-avoid_negative_ts", "make_zero"]);

        const int audioKbps = 160;
        if (hasAudio)
        {
            var resolvedAudio = options.AudioCodec == OutputAudioCodec.Copy && useAmix
                ? FormatCompatibility.GetDefaultAudioCodecForContainer(effContainer)
                : options.AudioCodec;
            AppendAudioEncoderArgs(args, resolvedAudio, effContainer, useAmix, audioKbps);
        }

        if (effContainer is OutputContainer.Mp4 or OutputContainer.Mov)
            args.AddRange(["-movflags", "+faststart"]);

        args.Add(options.OutputPath);

        return new BuiltExportCommand(
            Arguments: args,
            PipelineMode: VideoPipelineMode.HybridCopy,
            ModeLabel: "Copy видео + микс аудио",
            TargetHeight: source.Video.DisplayHeight,
            AudioBitrateKbps: hasAudio ? audioKbps : 0,
            EstimatedVideoKbps: (int)Math.Round(source.BitrateMbps * 1000),
            VideoEncoder: "copy",
            TargetWidth: source.Video.DisplayWidth);
    }

    private static BuiltExportCommand BuildGifCommand(
        VideoInfo source,
        ExportOptions options,
        double duration,
        bool isToEnd)
    {
        var fps = options.TargetFps > 0 ? Math.Clamp(options.TargetFps, 5, 30) : 15;
        var presetDims = FormatCompatibility.GetPresetDimensions(options.ResolutionPreset, options.CustomWidth, options.CustomHeight);
        var targetW = presetDims?.Width ?? Math.Min(640, source.Video.DisplayWidth);
        var targetH = presetDims?.Height ?? -1;

        var scalePart = targetH > 0
            ? $"scale={targetW}:{targetH}:force_original_aspect_ratio=decrease:flags=lanczos"
            : $"scale={targetW}:-1:flags=lanczos";

        var filterComplex = $"[0:v]fps={fps},{scalePart},split[s0][s1];[s0]palettegen=max_colors=256:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3[vout]";

        var args = new List<string>(24);
        if (options.StartSec > 0.0005)
            args.AddRange(["-ss", F(options.StartSec)]);

        args.AddRange(["-i", options.InputPath]);

        if (!isToEnd)
            args.AddRange(["-t", F(duration)]);

        args.AddRange([
            "-filter_complex", filterComplex,
            "-map", "[vout]",
            "-an",
            "-loop", "0",
            options.OutputPath
        ]);

        return new BuiltExportCommand(
            Arguments: args,
            PipelineMode: VideoPipelineMode.GifPalette,
            ModeLabel: $"GIF ({fps} fps)",
            TargetHeight: targetH > 0 ? targetH : source.Video.DisplayHeight,
            AudioBitrateKbps: 0,
            EstimatedVideoKbps: 2500,
            VideoEncoder: "gif",
            TargetWidth: targetW);
    }

    private static BuiltExportCommand BuildStreamCopy(
        VideoInfo source,
        ExportOptions options,
        OutputContainer effContainer,
        double duration,
        bool isToEnd)
    {
        var args = new List<string>(24);
        if (options.StartSec > 0.0005)
            args.AddRange(["-ss", F(options.StartSec)]);

        args.AddRange(["-i", options.InputPath]);

        if (!isToEnd)
            args.AddRange(["-t", F(duration)]);

        args.AddRange(["-map", "0:v:0"]);
        var activeAudio = ResolveAudioIndices(source, options);
        if (activeAudio.Count == 0)
        {
            args.Add("-an");
        }
        else
        {
            foreach (var idx in activeAudio)
                args.AddRange(["-map", $"0:a:{idx}"]);
        }

        args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero"]);
        if (effContainer is OutputContainer.Mp4 or OutputContainer.Mov)
            args.AddRange(["-movflags", "+faststart"]);
        args.Add(options.OutputPath);

        var estVideoKbps = (int)Math.Round(source.BitrateMbps * 1000);
        return new BuiltExportCommand(
            Arguments: args,
            PipelineMode: VideoPipelineMode.StreamCopy,
            ModeLabel: "Без сжатия (Stream Copy)",
            TargetHeight: source.Video.DisplayHeight,
            AudioBitrateKbps: 0,
            EstimatedVideoKbps: estVideoKbps,
            VideoEncoder: "copy",
            TargetWidth: source.Video.DisplayWidth);
    }

    private static (int TargetW, int TargetH, bool NeedsResize, int TargetVideoKbps, int AudioKbps)
        ResolveDimensionsAndBitrate(VideoInfo source, ExportOptions options, double durationSec)
    {
        var srcW = Math.Max(2, source.Video.DisplayWidth);
        var srcH = Math.Max(2, source.Video.DisplayHeight);

        // Compute target video/audio kbps and legacy cap height
        var capHeight = ComputeTargetHeight(srcH, options, durationSec, out var targetVideoKbps, out var audioKbps);

        var explicitDims = FormatCompatibility.GetPresetDimensions(options.ResolutionPreset, options.CustomWidth, options.CustomHeight);
        if (explicitDims.HasValue)
        {
            var (ew, eh) = explicitDims.Value;
            return (ew, eh, ew != srcW || eh != srcH || options.FitMode != ResizeFitMode.Fit, targetVideoKbps, audioKbps);
        }

        if (capHeight > 0 && capHeight < srcH)
        {
            var scaledW = FormatCompatibility.EnsureEven((int)Math.Round(srcW * ((double)capHeight / srcH)));
            return (scaledW, FormatCompatibility.EnsureEven(capHeight), true, targetVideoKbps, audioKbps);
        }

        return (FormatCompatibility.EnsureEven(srcW), FormatCompatibility.EnsureEven(srcH), false, targetVideoKbps, audioKbps);
    }

    private static string BuildVideoFilterChain(
        VideoStreamInfo video,
        ExportOptions options,
        VideoPipelineMode pipeline,
        int targetW,
        int targetH,
        bool needsResize,
        bool needsOddFix,
        bool preserve10Bit)
    {
        var filters = new List<string>(4);

        if (pipeline == VideoPipelineMode.CudaFull)
        {
            if (needsResize)
                filters.Add($"scale_cuda=-2:{targetH}:interp_algo=lanczos:format=nv12");
            return string.Join(',', filters);
        }

        // HDR -> SDR tonemapping if source is HDR and we are NOT preserving 10-bit
        if (video.IsHdr && !preserve10Bit)
        {
            filters.Add("zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p");
        }

        if (needsResize)
        {
            var hasExplicitBox = options.ResolutionPreset != ResolutionPreset.Original;
            if (!hasExplicitBox)
            {
                // Simple height cap preserving aspect ratio
                filters.Add($"scale=-2:{targetH}:flags=lanczos");
            }
            else
            {
                var evenW = FormatCompatibility.EnsureEven(targetW);
                var evenH = FormatCompatibility.EnsureEven(targetH);
                switch (options.FitMode)
                {
                    case ResizeFitMode.Pad:
                        filters.Add($"scale={evenW}:{evenH}:force_original_aspect_ratio=decrease:flags=lanczos");
                        filters.Add($"pad={evenW}:{evenH}:(ow-iw)/2:(oh-ih)/2:black");
                        break;

                    case ResizeFitMode.Crop:
                        filters.Add($"scale={evenW}:{evenH}:force_original_aspect_ratio=increase:flags=lanczos");
                        filters.Add($"crop={evenW}:{evenH}");
                        break;

                    case ResizeFitMode.Stretch:
                        filters.Add($"scale={evenW}:{evenH}:flags=lanczos");
                        break;

                    case ResizeFitMode.Fit:
                    default:
                        filters.Add($"scale={evenW}:{evenH}:force_original_aspect_ratio=decrease:flags=lanczos");
                        filters.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
                        break;
                }
            }
        }
        else if (needsOddFix)
        {
            filters.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
        }

        return string.Join(',', filters);
    }

    private static bool ShouldPreserve10Bit(VideoStreamInfo video, HdrHandlingMode hdrMode, VideoCodecFamily codecFamily)
    {
        if (!video.Is10Bit && !video.IsHdr) return false;
        if (hdrMode == HdrHandlingMode.TonemapToSdr) return false;

        // Only HEVC, AV1, VP9, ProRes reliably support 10-bit output
        var codecSupports10Bit = codecFamily is VideoCodecFamily.Hevc or VideoCodecFamily.Av1 or VideoCodecFamily.Vp9 or VideoCodecFamily.ProRes;
        return hdrMode == HdrHandlingMode.Preserve10Bit
            ? codecSupports10Bit
            : codecSupports10Bit && video.Is10Bit;
    }

    private static void AppendAudioEncoderArgs(
        List<string> args,
        OutputAudioCodec audioCodec,
        OutputContainer effContainer,
        bool isMixed,
        int audioKbps)
    {
        var effectiveAudio = audioCodec == OutputAudioCodec.Auto
            ? FormatCompatibility.GetDefaultAudioCodecForContainer(effContainer)
            : audioCodec;

        // Cannot stream-copy audio if multiple tracks are mixed via amix
        if (effectiveAudio == OutputAudioCodec.Copy && isMixed)
            effectiveAudio = FormatCompatibility.GetDefaultAudioCodecForContainer(effContainer);

        var channels = audioKbps <= 48 ? "1" : "2";
        switch (effectiveAudio)
        {
            case OutputAudioCodec.Copy:
                args.AddRange(["-c:a", "copy"]);
                break;
            case OutputAudioCodec.Opus:
                args.AddRange(["-c:a", "libopus", "-b:a", $"{Math.Max(32, audioKbps)}k", "-ac", channels]);
                break;
            case OutputAudioCodec.Mp3:
                args.AddRange(["-c:a", "libmp3lame", "-b:a", $"{Math.Max(64, audioKbps)}k", "-ac", channels]);
                break;
            case OutputAudioCodec.Flac:
                args.AddRange(["-c:a", "flac"]);
                break;
            case OutputAudioCodec.Aac:
            default:
                args.AddRange(["-c:a", "aac", "-b:a", $"{Math.Max(32, audioKbps)}k", "-ac", channels]);
                break;
        }
    }

    private static HardwareCapabilities AssumeNvencCapabilities() => new(
        PreferredVendor: GpuVendor.Nvidia,
        SupportsCudaPipeline: true,
        AvailableEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264_nvenc", "hevc_nvenc", "av1_nvenc", "libx264", "libx265", "libsvtav1", "libvpx-vp9", "prores_ks" },
        VerifiedEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264_nvenc", "hevc_nvenc", "av1_nvenc", "libx264", "libx265", "libsvtav1", "libvpx-vp9", "prores_ks" },
        SummaryText: "NVIDIA NVENC");

    private static VideoCodecFamily ResolveCodecFamily(ExportOptions options, OutputContainer effContainer)
    {
        if (options.VideoCodec != OutputVideoCodec.Auto)
        {
            return options.VideoCodec switch
            {
                OutputVideoCodec.Hevc => VideoCodecFamily.Hevc,
                OutputVideoCodec.Av1 => VideoCodecFamily.Av1,
                OutputVideoCodec.Vp9 => VideoCodecFamily.Vp9,
                OutputVideoCodec.ProRes => VideoCodecFamily.ProRes,
                _ => VideoCodecFamily.H264
            };
        }

        if (effContainer == OutputContainer.WebM)
            return options.Preset == ExportPreset.Av1Nvenc ? VideoCodecFamily.Av1 : VideoCodecFamily.Vp9;

        if (!options.OptimizeSize)
            return VideoCodecFamily.H264;

        return options.Preset switch
        {
            ExportPreset.HevcNvenc => VideoCodecFamily.Hevc,
            ExportPreset.Av1Nvenc => VideoCodecFamily.Av1,
            _ => VideoCodecFamily.H264
        };
    }

    private static string FormatEncoderShort(EncoderResolution enc) => enc.Vendor switch
    {
        GpuVendor.Nvidia => "NVENC",
        GpuVendor.Amd => "AMF",
        GpuVendor.Intel => "QSV",
        _ => "CPU"
    };

    public static TargetSizeAssessment AssessTargetSize(VideoInfo source, ExportOptions options)
    {
        var durationSec = Math.Max(0.5, options.EndSec - options.StartSec);
        var hasAudio = ResolveAudioIndices(source, options).Count > 0;
        var totalBudgetKbps = (int)Math.Floor(((options.TargetSizeMB * 0.92) * 8192.0) / durationSec);

        int audioKbps;
        if (!hasAudio)
            audioKbps = 0;
        else if (totalBudgetKbps < 180)
            audioKbps = 32;
        else if (totalBudgetKbps < 320)
            audioKbps = 48;
        else if (totalBudgetKbps < 550)
            audioKbps = 64;
        else if (totalBudgetKbps < 900)
            audioKbps = 96;
        else
            audioKbps = 128;

        var rawVideoKbps = totalBudgetKbps - audioKbps;
        var isReachable = rawVideoKbps >= MinFeasibleVideoKbps;
        var minAudioForFloor = hasAudio ? 32 : 0;
        var minReachableMB = Math.Round(((MinFeasibleVideoKbps + minAudioForFloor) * durationSec) / (0.92 * 8192.0), 2);
        var effectiveVideoKbps = options.TargetVideoBitrateOverrideKbps > 0
            ? Math.Max(MinFeasibleVideoKbps, options.TargetVideoBitrateOverrideKbps)
            : Math.Max(MinFeasibleVideoKbps, rawVideoKbps);

        return new TargetSizeAssessment(
            IsReachable: isReachable,
            MinimumReachableMB: Math.Max(0.1, minReachableMB),
            TargetVideoKbps: effectiveVideoKbps,
            AudioKbps: audioKbps,
            TotalBudgetKbps: Math.Max(MinFeasibleVideoKbps, totalBudgetKbps));
    }

    public static int ComputeTargetHeight(
        int sourceHeight,
        ExportOptions options,
        double durationSec,
        out int targetVideoKbps,
        out int audioKbps)
    {
        audioKbps = 128;
        targetVideoKbps = 5500;

        int capHeight = options.ResolutionCap switch
        {
            ResolutionCap.P1080 => 1080,
            ResolutionCap.P720 => 720,
            _ => 0
        };

        if (options.ResolutionPreset != ResolutionPreset.Original)
        {
            var dims = FormatCompatibility.GetPresetDimensions(options.ResolutionPreset, options.CustomWidth, options.CustomHeight);
            if (dims.HasValue)
                capHeight = dims.Value.Height;
        }

        if (options.OptimizeSize && options.TargetSizeMB > 0)
        {
            var totalKbps = ((options.TargetSizeMB * 0.92) * 8192.0) / Math.Max(durationSec, 0.5);
            var wantsAudio = options.AudioMode != AudioExportMode.Mute &&
                             !(options.AudioMode == AudioExportMode.SelectedTracks && options.SelectedAudioIndices.Count == 0);
            if (!wantsAudio)
                audioKbps = 0;
            else if (totalKbps < 180)
                audioKbps = 32;
            else if (totalKbps < 320)
                audioKbps = 48;
            else if (totalKbps < 550)
                audioKbps = 64;
            else if (totalKbps < 900)
                audioKbps = 96;
            else
                audioKbps = 128;

            targetVideoKbps = options.TargetVideoBitrateOverrideKbps > 0
                ? Math.Max(MinFeasibleVideoKbps, options.TargetVideoBitrateOverrideKbps)
                : Math.Max(MinFeasibleVideoKbps, (int)Math.Floor(totalKbps - audioKbps));

            if (options.ResolutionPreset == ResolutionPreset.Original)
            {
                var autoCap = targetVideoKbps < 1500 ? 720 : targetVideoKbps < 3500 ? 1080 : 0;
                if (autoCap > 0 && (capHeight == 0 || autoCap < capHeight))
                    capHeight = autoCap;
            }
        }
        else if (options.OptimizeSize && options.Preset == ExportPreset.Compact1080p && options.ResolutionPreset == ResolutionPreset.Original)
        {
            if (capHeight == 0 || capHeight > 1080)
                capHeight = 1080;
        }

        if (options.ResolutionPreset != ResolutionPreset.Original && capHeight > 0)
            return capHeight;

        if (capHeight > 0 && sourceHeight > capHeight)
            return capHeight;

        return sourceHeight;
    }

    public static IReadOnlyList<int> ResolveAudioIndices(VideoInfo source, ExportOptions options)
    {
        if (options.AudioMode == AudioExportMode.Mute || source.AudioTracks.Count == 0)
            return Array.Empty<int>();

        if (options.AudioMode == AudioExportMode.SelectedTracks)
        {
            if (options.SelectedAudioIndices.Count == 0)
                return Array.Empty<int>();

            return options.SelectedAudioIndices
                .Where(i => i >= 0 && i < source.AudioTracks.Count)
                .Distinct()
                .OrderBy(i => i)
                .ToList();
        }

        return Enumerable.Range(0, source.AudioTracks.Count).ToList();
    }

    private static void AppendTargetSizeEncoderArgs(List<string> args, EncoderResolution encoder, int videoKbps)
    {
        var maxRateKbps = (int)Math.Floor(videoKbps * 1.12);
        var bufSizeKbps = (int)Math.Floor(videoKbps * 1.8);
        var name = encoder.EncoderName;

        switch (encoder.Vendor)
        {
            case GpuVendor.Nvidia:
                args.AddRange([
                    "-c:v", name,
                    "-preset", "p4", "-tune", "hq",
                    "-rc", "vbr",
                    "-b:v", $"{videoKbps}k",
                    "-maxrate", $"{maxRateKbps}k",
                    "-bufsize", $"{bufSizeKbps}k",
                    "-multipass", "qres",
                    "-spatial-aq", "1", "-temporal-aq", "1"
                ]);
                if (name is "h264_nvenc" or "hevc_nvenc")
                    args.AddRange(["-bf", "3", "-b_ref_mode", "middle"]);
                if (name == "hevc_nvenc")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Amd:
                args.AddRange([
                    "-c:v", name,
                    "-quality", "balanced",
                    "-rc", "vbr_peak",
                    "-b:v", $"{videoKbps}k",
                    "-maxrate", $"{maxRateKbps}k",
                    "-bufsize", $"{bufSizeKbps}k"
                ]);
                if (name == "hevc_amf")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Intel:
                args.AddRange([
                    "-c:v", name,
                    "-preset", "medium",
                    "-b:v", $"{videoKbps}k",
                    "-maxrate", $"{maxRateKbps}k",
                    "-bufsize", $"{bufSizeKbps}k"
                ]);
                if (name == "hevc_qsv")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            default:
                args.AddRange(["-c:v", name]);
                if (name is "libx264" or "libx265")
                    args.AddRange(["-preset", "medium"]);
                else if (name == "libsvtav1")
                    args.AddRange(["-preset", "6"]);
                args.AddRange([
                    "-b:v", $"{videoKbps}k",
                    "-maxrate", $"{maxRateKbps}k",
                    "-bufsize", $"{bufSizeKbps}k"
                ]);
                if (name == "libx265")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;
        }
    }

    private static void AppendHighQualityArgs(List<string> args, EncoderResolution encoder)
    {
        var name = encoder.EncoderName;
        switch (encoder.Vendor)
        {
            case GpuVendor.Nvidia:
                args.AddRange([
                    "-c:v", name,
                    "-preset", "p5", "-tune", "hq",
                    "-rc", "vbr", "-cq", "21", "-b:v", "0",
                    "-maxrate", "18M", "-bufsize", "36M",
                    "-multipass", "qres", "-spatial-aq", "1", "-temporal-aq", "1",
                    "-bf", "3", "-b_ref_mode", "middle"
                ]);
                if (name == "hevc_nvenc")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Amd:
                args.AddRange([
                    "-c:v", name,
                    "-quality", "quality",
                    "-rc", "cqp", "-qp_i", "20", "-qp_p", "22"
                ]);
                if (name == "hevc_amf")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Intel:
                args.AddRange([
                    "-c:v", name,
                    "-preset", "slow",
                    "-global_quality", "21"
                ]);
                if (name == "hevc_qsv")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            default:
                args.AddRange(["-c:v", name, "-preset", "medium", "-crf", "19", "-maxrate", "18M", "-bufsize", "36M"]);
                if (name == "libx265")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;
        }
    }

    private static (string Label, int EstVideoKbps, int AudioKbps) AppendPresetEncoderArgs(
        List<string> args,
        ExportPreset preset,
        VideoCodecFamily codecFamily,
        EncoderResolution encoder)
    {
        var name = encoder.EncoderName;
        var vendorTag = FormatEncoderShort(encoder);

        var (cq, maxRate, bufSize, estKbps, audioKbps, baseLabel) = (preset, codecFamily) switch
        {
            (_, VideoCodecFamily.Hevc) => (28, "6M", "12M", 4200, 128, "HEVC (H.265)"),
            (_, VideoCodecFamily.Av1) => (30, "5M", "10M", 3400, 128, "AV1"),
            (ExportPreset.Compact1080p, _) => (28, "5M", "10M", 3800, 128, "Компактный 1080p"),
            (ExportPreset.HighQuality, _) => (23, "14M", "28M", 9500, 160, "Высокое качество"),
            (ExportPreset.X264Cpu, _) => (24, "8M", "16M", 5200, 128, "x264"),
            _ => (27, "8M", "16M", 5800, 128, "Сбалансированный")
        };

        switch (encoder.Vendor)
        {
            case GpuVendor.Nvidia:
                args.AddRange([
                    "-c:v", name,
                    "-preset", preset == ExportPreset.HighQuality ? "p5" : "p4",
                    "-tune", "hq",
                    "-rc", "vbr",
                    "-cq", cq.ToString(CultureInfo.InvariantCulture),
                    "-b:v", "0",
                    "-maxrate", maxRate,
                    "-bufsize", bufSize,
                    "-spatial-aq", "1", "-temporal-aq", "1"
                ]);
                if (preset != ExportPreset.Balanced)
                    args.AddRange(["-multipass", "qres"]);
                if (name is "h264_nvenc" or "hevc_nvenc")
                    args.AddRange(["-bf", "3", "-b_ref_mode", "middle"]);
                if (name == "hevc_nvenc")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Amd:
                args.AddRange([
                    "-c:v", name,
                    "-quality", preset == ExportPreset.HighQuality ? "quality" : "balanced",
                    "-rc", "cqp",
                    "-qp_i", Math.Max(18, cq - 2).ToString(CultureInfo.InvariantCulture),
                    "-qp_p", cq.ToString(CultureInfo.InvariantCulture)
                ]);
                if (name == "hevc_amf")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Intel:
                args.AddRange([
                    "-c:v", name,
                    "-preset", preset == ExportPreset.HighQuality ? "slow" : "medium",
                    "-global_quality", cq.ToString(CultureInfo.InvariantCulture)
                ]);
                if (name == "hevc_qsv")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            default:
                var crf = (preset, codecFamily) switch
                {
                    (_, VideoCodecFamily.Hevc) => 26,
                    (_, VideoCodecFamily.Av1) => 30,
                    (ExportPreset.HighQuality, _) => 20,
                    (ExportPreset.Compact1080p, _) => 25,
                    _ => 24
                };
                args.AddRange(["-c:v", name]);
                if (name is "libx264" or "libx265")
                    args.AddRange(["-preset", preset == ExportPreset.X264Cpu ? "slow" : "medium", "-crf", crf.ToString(CultureInfo.InvariantCulture)]);
                else if (name == "libsvtav1")
                    args.AddRange(["-preset", "6", "-crf", crf.ToString(CultureInfo.InvariantCulture)]);
                else
                    args.AddRange(["-crf", crf.ToString(CultureInfo.InvariantCulture), "-b:v", "0"]);

                if (name is "libx264" or "libx265")
                    args.AddRange(["-maxrate", maxRate, "-bufsize", bufSize]);
                if (name == "libx265")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;
        }

        return ($"{baseLabel} ({vendorTag})", estKbps, audioKbps);
    }
}
