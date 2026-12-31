using System.Globalization;
using System.Text;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public enum ComposeMode
{
    FastConcat,
    MergeFilterComplex,
    PipOverlay
}

public sealed record BuiltComposeCommand(
    IReadOnlyList<string> Arguments,
    ComposeMode Mode,
    string ModeLabel,
    double ExpectedDurationSec,
    int TargetWidth,
    int TargetHeight,
    string VideoEncoder,
    bool UsedHardwareEncoder,
    string? ConcatListContent = null);

/// <summary>
/// Pure, deterministic FFmpeg command builder for multi-clip merging (fast lossless concat demuxer
/// or heterogeneous filter_complex with xfade/acrossfade and silence synthesis) and Picture-in-Picture overlays.
/// </summary>
public static class ComposeArgumentBuilder
{
    public static bool CanUseFastConcat(
        IReadOnlyList<(MergeClipItem Item, VideoInfo Info)> clips,
        MergeOptions options)
    {
        if (clips.Count < 2) return false;
        if (!options.PreferFastConcat || clips.Any(c => c.Item.BlurRegions.Count > 0)) return false;
        if (options.Transition != MergeTransitionType.None) return false;
        if (options.ResolutionPreset != ResolutionPreset.Original) return false;
        if (options.TargetFps > 0) return false;
        if (options.VideoCodec is not (OutputVideoCodec.Auto or OutputVideoCodec.StreamCopy)) return false;

        var effContainer = FormatCompatibility.ResolveEffectiveContainer(options.Container, clips[0].Info.Extension);
        if (effContainer == OutputContainer.Gif) return false;

        // Per-clip selective mute requires re-encoding / filter graph
        if (!options.MuteAudio && clips.Any(c => c.Item.MuteAudio))
            return false;

        // Any trimmed clip must use accurate re-encoding (concat demuxer inpoint/outpoint is keyframe-only
        // and can leak deleted frames or produce backward PTS jumps).
        foreach (var (item, info) in clips)
        {
            if (item.IsTrimmed(info.EffectiveVideoDurationSec))
                return false;
            if (info.HasStreamDurationMismatch)
                return false;
        }

        var first = clips[0].Info;
        var firstVideo = first.Video;
        if (firstVideo.IsVfr)
            return false;

        // Container codec compatibility check for stream copy
        if (effContainer == OutputContainer.WebM &&
            !firstVideo.Codec.Equals("vp9", StringComparison.OrdinalIgnoreCase) &&
            !firstVideo.Codec.Equals("vp8", StringComparison.OrdinalIgnoreCase) &&
            !firstVideo.Codec.Equals("av1", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var firstHasAudio = first.AudioTracks.Count > 0;
        var firstAudio = firstHasAudio ? first.AudioTracks[0] : null;

        // If the user explicitly requested an audio codec, fast concat (-c copy) can only be used
        // when the source audio already matches that codec.
        if (!options.MuteAudio && firstHasAudio)
        {
            if (effContainer == OutputContainer.WebM &&
                !firstAudio!.Codec.Equals("opus", StringComparison.OrdinalIgnoreCase) &&
                !firstAudio.Codec.Equals("vorbis", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (options.AudioCodec is not (OutputAudioCodec.Auto or OutputAudioCodec.Copy) &&
                !AudioCodecMatchesSource(options.AudioCodec, firstAudio!.Codec))
            {
                return false;
            }
        }

        for (var i = 1; i < clips.Count; i++)
        {
            var cur = clips[i].Info;
            var v = cur.Video;

            if (v.IsVfr)
                return false;
            if (!string.Equals(v.Codec, firstVideo.Codec, StringComparison.OrdinalIgnoreCase))
                return false;
            if (v.Width != firstVideo.Width || v.Height != firstVideo.Height)
                return false;
            if (v.Rotation != firstVideo.Rotation)
                return false;
            if (!string.Equals(v.PixFmt, firstVideo.PixFmt, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.Equals(v.TimeBase, firstVideo.TimeBase, StringComparison.OrdinalIgnoreCase))
                return false;
            if (Math.Abs(v.StartTimeSec - firstVideo.StartTimeSec) > 0.05)
                return false;
            if (Math.Abs(v.Fps - firstVideo.Fps) > 0.05)
                return false;

            if (!options.MuteAudio)
            {
                if (cur.AudioTracks.Count != first.AudioTracks.Count)
                    return false;

                for (var aIdx = 0; aIdx < first.AudioTracks.Count; aIdx++)
                {
                    var refAudio = first.AudioTracks[aIdx];
                    var a = cur.AudioTracks[aIdx];
                    if (!string.Equals(a.Codec, refAudio.Codec, StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (a.Channels != refAudio.Channels || a.SampleRate != refAudio.SampleRate)
                        return false;
                    if (!string.Equals(a.TimeBase, refAudio.TimeBase, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }
        }

        return true;
    }

    private static bool AudioCodecMatchesSource(OutputAudioCodec requested, string sourceCodec) => requested switch
    {
        OutputAudioCodec.Aac => sourceCodec.Equals("aac", StringComparison.OrdinalIgnoreCase),
        OutputAudioCodec.Opus => sourceCodec.Equals("opus", StringComparison.OrdinalIgnoreCase),
        OutputAudioCodec.Mp3 => sourceCodec.Equals("mp3", StringComparison.OrdinalIgnoreCase),
        OutputAudioCodec.Flac => sourceCodec.Equals("flac", StringComparison.OrdinalIgnoreCase),
        _ => true
    };

    public static double ComputeExpectedMergeDuration(
        IReadOnlyList<(MergeClipItem Item, VideoInfo Info)> clips,
        MergeOptions options)
    {
        if (clips.Count == 0) return 0;

        var durs = clips.Select(c => c.Item.ResolveDuration(c.Info.EffectiveVideoDurationSec)).ToArray();
        var useTransition = options.Transition != MergeTransitionType.None && options.TransitionDurationSec >= 0.05;
        if (!useTransition || clips.Count < 2)
            return Math.Round(durs.Sum(), 3);

        var acc = durs[0];
        for (var i = 1; i < clips.Count; i++)
        {
            var maxAllowed = Math.Min(durs[i - 1], durs[i]) * 0.45;
            var td = Math.Clamp(options.TransitionDurationSec, 0.05, Math.Max(0.05, maxAllowed));
            acc = acc + durs[i] - td;
        }
        return Math.Round(Math.Max(0.1, acc), 3);
    }

    public static string GenerateConcatListContent(IReadOnlyList<(MergeClipItem Item, VideoInfo Info)> clips)
    {
        var sb = new StringBuilder();
        foreach (var (item, info) in clips)
        {
            var fullPath = Path.GetFullPath(item.FilePath);
            // FFmpeg concat demuxer single-quote escaping: ' -> '\''
            var escaped = fullPath.Replace("'", "'\\''");
            sb.Append("file '").Append(escaped).AppendLine("'");

            var effectiveDur = info.EffectiveVideoDurationSec;
            var start = item.ResolveEffectiveStart(effectiveDur);
            var end = item.ResolveEffectiveEnd(effectiveDur);

            if (start > 0.0005)
                sb.Append("inpoint ").AppendLine(F(start));
            if (end < effectiveDur - 0.0005)
                sb.Append("outpoint ").AppendLine(F(end));
        }

        return sb.ToString();
    }

    public static BuiltComposeCommand BuildMergeCommand(
        IReadOnlyList<(MergeClipItem Item, VideoInfo Info)> clips,
        MergeOptions options,
        string? concatListFilePath = null,
        bool forceSoftwareEncoder = false,
        HardwareCapabilities? capabilities = null)
    {
        if (clips.Count < 2)
            throw new ArgumentException("Для склейки необходимо минимум 2 видеоклипа.", nameof(clips));

        var effContainer = FormatCompatibility.ResolveEffectiveContainer(options.Container, clips[0].Info.Extension);
        var compat = FormatCompatibility.Check(options.Container, options.VideoCodec, options.AudioCodec, clips[0].Info.Extension);
        if (!compat.IsCompatible)
            throw new InvalidOperationException(compat.WarningMessage ?? "Несовместимая комбинация контейнера и кодеков.");

        // 1. Fast lossless concat demuxer path
        if (!forceSoftwareEncoder && CanUseFastConcat(clips, options))
        {
            var listContent = GenerateConcatListContent(clips);
            var listPath = concatListFilePath ?? "concat_list.txt";
            var totalDuration = clips.Sum(c => c.Item.ResolveDuration(c.Info.DurationSec));

            var fastArgs = new List<string>(24)
            {
                "-f", "concat",
                "-safe", "0",
                "-i", listPath
            };

            if (options.MuteAudio)
                fastArgs.AddRange(["-c:v", "copy", "-an"]);
            else
                fastArgs.AddRange(["-c", "copy"]);

            fastArgs.AddRange(["-avoid_negative_ts", "make_zero"]);
            if (effContainer is OutputContainer.Mp4 or OutputContainer.Mov)
                fastArgs.AddRange(["-movflags", "+faststart"]);
            fastArgs.Add(options.OutputPath);

            return new BuiltComposeCommand(
                Arguments: fastArgs,
                Mode: ComposeMode.FastConcat,
                ModeLabel: $"Быстрая склейка без перекодирования ({clips.Count} клипов)",
                ExpectedDurationSec: Math.Round(totalDuration, 3),
                TargetWidth: clips[0].Info.Video.DisplayWidth,
                TargetHeight: clips[0].Info.Video.DisplayHeight,
                VideoEncoder: "copy",
                UsedHardwareEncoder: false,
                ConcatListContent: listContent);
        }

        // 2. Universal filter_complex merge (handles heterogeneous resolution/FPS/codecs, silent clips, transitions)
        var (targetW, targetH) = ResolveMergeCanvas(clips[0].Info.Video, options);
        var targetFps = options.TargetFps > 0
            ? Math.Clamp(options.TargetFps, 10, 120)
            : (int)Math.Clamp(Math.Round(clips[0].Info.Video.Fps > 1 ? clips[0].Info.Video.Fps : 30.0), 24, 120);

        var durs = clips.Select(c => c.Item.ResolveDuration(c.Info.EffectiveVideoDurationSec)).ToArray();
        var hasAnyAudio = !options.MuteAudio &&
                          effContainer != OutputContainer.Gif &&
                          clips.Any(c => !c.Item.MuteAudio && c.Info.AudioTracks.Count > 0);

        var args = new List<string>(64);
        for (var i = 0; i < clips.Count; i++)
        {
            var (item, info) = clips[i];
            var start = item.ResolveEffectiveStart(info.EffectiveVideoDurationSec);
            if (start > 0.0005)
                args.AddRange(["-ss", F(start)]);
            args.AddRange(["-t", F(durs[i]), "-i", item.FilePath]);
        }

        var filters = new List<string>(clips.Count * 3 + 4);

        for (var i = 0; i < clips.Count; i++)
        {
            var (item, info) = clips[i];
            var scaleExpr = BuildCanvasScaleFilter(targetW, targetH, options.FitMode);
            var start = item.ResolveEffectiveStart(info.EffectiveVideoDurationSec);
            var effects = BlurFilter.Build(item.BlurRegions, info.Video, start, start + durs[i], $"merge{i}_");
            if (effects.Length > 0) scaleExpr = effects + "," + scaleExpr;
            filters.Add($"[{i}:v:0]{scaleExpr},fps={targetFps},setsar=1,format=yuv420p,trim=0:{F(durs[i])},setpts=PTS-STARTPTS[v{i}]");

            if (hasAnyAudio)
            {
                if (!item.MuteAudio && info.AudioTracks.Count > 0)
                {
                    // apad + atrim guarantees audio duration matches video even when source audio is shorter than video
                    filters.Add($"[{i}:a:0]aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo,apad,atrim=0:{F(durs[i])},asetpts=PTS-STARTPTS[a{i}]");
                }
                else
                {
                    filters.Add($"anullsrc=channel_layout=stereo:sample_rate=48000,atrim=0:{F(durs[i])},asetpts=PTS-STARTPTS[a{i}]");
                }
            }
        }

        double expectedDuration;
        var useTransition = options.Transition != MergeTransitionType.None && options.TransitionDurationSec >= 0.05;

        if (!useTransition)
        {
            var concatInputs = new StringBuilder();
            for (var i = 0; i < clips.Count; i++)
            {
                concatInputs.Append($"[v{i}]");
                if (hasAnyAudio)
                    concatInputs.Append($"[a{i}]");
            }

            if (hasAnyAudio)
                filters.Add($"{concatInputs}concat=n={clips.Count}:v=1:a=1[vout][aout]");
            else
                filters.Add($"{concatInputs}concat=n={clips.Count}:v=1:a=0[vout]");

            expectedDuration = durs.Sum();
        }
        else
        {
            var xfadeName = MapTransitionName(options.Transition);
            var acc = durs[0];
            var prevV = "v0";
            var prevA = "a0";

            for (var i = 1; i < clips.Count; i++)
            {
                var maxAllowed = Math.Min(durs[i - 1], durs[i]) * 0.45;
                var td = Math.Clamp(options.TransitionDurationSec, 0.05, Math.Max(0.05, maxAllowed));
                var offset = Math.Max(0.01, acc - td);
                var outV = i == clips.Count - 1 ? "vout" : $"vx{i}";
                filters.Add($"[{prevV}][v{i}]xfade=transition={xfadeName}:duration={F(td)}:offset={F(offset)}[{outV}]");
                prevV = outV;

                if (hasAnyAudio)
                {
                    var outA = i == clips.Count - 1 ? "aout" : $"ax{i}";
                    filters.Add($"[{prevA}][a{i}]acrossfade=d={F(td)}:c1=tri:c2=tri[{outA}]");
                    prevA = outA;
                }

                acc = acc + durs[i] - td;
            }

            expectedDuration = Math.Max(0.1, acc);
        }

        if (effContainer == OutputContainer.Gif)
        {
            filters.Add("[vout]split[s0][s1];[s0]palettegen=max_colors=256:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3[gifout]");
            args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "[gifout]", "-an", "-loop", "0", options.OutputPath]);

            return new BuiltComposeCommand(
                Arguments: args,
                Mode: ComposeMode.MergeFilterComplex,
                ModeLabel: $"Склейка {clips.Count} клипов → GIF",
                ExpectedDurationSec: Math.Round(expectedDuration, 3),
                TargetWidth: targetW,
                TargetHeight: targetH,
                VideoEncoder: "gif",
                UsedHardwareEncoder: false);
        }

        args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "[vout]"]);
        if (hasAnyAudio)
            args.AddRange(["-map", "[aout]"]);
        else
            args.Add("-an");

        var encoder = AppendComposeEncoders(
            args,
            effContainer,
            options.VideoCodec,
            options.AudioCodec,
            options.Preset,
            options.PreferHardwareEncoding && !forceSoftwareEncoder,
            hasAnyAudio,
            capabilities);

        args.Add(options.OutputPath);

        var transLabel = useTransition ? $" + переход {options.Transition}" : "";
        return new BuiltComposeCommand(
            Arguments: args,
            Mode: ComposeMode.MergeFilterComplex,
            ModeLabel: $"Склейка {clips.Count} клипов{transLabel} ({FormatEncoderShort(encoder)})",
            ExpectedDurationSec: Math.Round(expectedDuration, 3),
            TargetWidth: targetW,
            TargetHeight: targetH,
            VideoEncoder: encoder.EncoderName,
            UsedHardwareEncoder: encoder.IsHardware);
    }

    public static BuiltComposeCommand BuildPipCommand(
        VideoInfo baseInfo,
        IReadOnlyList<(OverlayClipItem Item, VideoInfo Info)> overlays,
        PipOptions options,
        bool forceSoftwareEncoder = false,
        HardwareCapabilities? capabilities = null)
    {
        if (overlays.Count == 0)
            throw new ArgumentException("Для режима наложения (PiP) добавьте хотя бы одно накладываемое видео.", nameof(overlays));

        var effContainer = FormatCompatibility.ResolveEffectiveContainer(options.Container, baseInfo.Extension);
        var compat = FormatCompatibility.Check(options.Container, options.VideoCodec, options.AudioCodec, baseInfo.Extension);
        if (!compat.IsCompatible)
            throw new InvalidOperationException(compat.WarningMessage ?? "Несовместимая комбинация контейнера и кодеков.");

        var baseStart = Math.Clamp(options.BaseStartSec, 0, Math.Max(0, baseInfo.DurationSec - 0.05));
        var baseEnd = options.BaseEndSec is > 0 && options.BaseEndSec.Value <= baseInfo.DurationSec
            ? Math.Max(baseStart + 0.05, options.BaseEndSec.Value)
            : baseInfo.DurationSec;
        var baseDur = Math.Max(0.05, baseEnd - baseStart);

        var (targetW, targetH) = ResolvePipCanvas(baseInfo.Video, options);

        var args = new List<string>(64);
        if (baseStart > 0.0005)
            args.AddRange(["-ss", F(baseStart)]);
        args.AddRange(["-t", F(baseDur), "-i", options.BaseVideoPath]);

        var overlayTimings = new List<(double TlStart, double TlEnd, double ActiveDur)>(overlays.Count);

        for (var i = 0; i < overlays.Count; i++)
        {
            var (ov, ovInfo) = overlays[i];
            var ovSrcStart = Math.Clamp(ov.SourceStartSec, 0, Math.Max(0, ovInfo.DurationSec - 0.05));
            var ovSrcEnd = ov.SourceEndSec is > 0 && ov.SourceEndSec.Value <= ovInfo.DurationSec
                ? Math.Max(ovSrcStart + 0.05, ov.SourceEndSec.Value)
                : ovInfo.DurationSec;
            var ovSrcDur = Math.Max(0.05, ovSrcEnd - ovSrcStart);

            var tlStart = Math.Clamp(ov.TimelineStartSec, 0, Math.Max(0, baseDur - 0.05));
            var tlEnd = ov.TimelineEndSec is > 0
                ? Math.Clamp(ov.TimelineEndSec.Value, tlStart + 0.05, baseDur)
                : Math.Min(baseDur, tlStart + ovSrcDur);
            var activeDur = Math.Max(0.05, Math.Min(ovSrcDur, tlEnd - tlStart));
            tlEnd = Math.Min(baseDur, tlStart + activeDur);

            overlayTimings.Add((tlStart, tlEnd, activeDur));

            if (ovSrcStart > 0.0005)
                args.AddRange(["-ss", F(ovSrcStart)]);
            args.AddRange(["-t", F(activeDur), "-i", ov.FilePath]);
        }

        var filters = new List<string>(overlays.Count * 3 + 4);

        // Base video normalization
        var needsBaseResize = options.ResolutionPreset != ResolutionPreset.Original
                              || baseInfo.Video.DisplayWidth % 2 != 0
                              || baseInfo.Video.DisplayHeight % 2 != 0;
        var baseVfParts = new List<string>();
        var baseEffects = BlurFilter.Build(options.BlurRegions, baseInfo.Video, baseStart, baseEnd);
        if (baseEffects.Length > 0) baseVfParts.Add(baseEffects);
        if (needsBaseResize)
            baseVfParts.Add(BuildCanvasScaleFilter(targetW, targetH, options.FitMode));
        if (options.TargetFps > 0)
            baseVfParts.Add($"fps={Math.Clamp(options.TargetFps, 10, 120)}");
        baseVfParts.Add("setsar=1");
        baseVfParts.Add("format=yuv420p");
        baseVfParts.Add("setpts=PTS-STARTPTS");
        filters.Add($"[0:v:0]{string.Join(',', baseVfParts)}[vbase]");

        var prevV = "vbase";
        for (var i = 0; i < overlays.Count; i++)
        {
            var inputIdx = i + 1;
            var (ov, ovInfo) = overlays[i];
            var (tlStart, tlEnd, _) = overlayTimings[i];

            var scalePct = Math.Clamp(ov.ScalePercent, 5.0, 100.0);
            var ovW = FormatCompatibility.EnsureEven(Math.Max(16, (int)Math.Round(targetW * (scalePct / 100.0))));

            var ovParts = new List<string>
            {
                $"scale={ovW}:-2:flags=lanczos",
                "setsar=1"
            };

            var start = Math.Clamp(ov.SourceStartSec, 0, Math.Max(0, ovInfo.DurationSec - 0.05));
            var effects = BlurFilter.Build(ov.BlurRegions, ovInfo.Video, start, start + overlayTimings[i].ActiveDur, $"pip{i}_");
            if (effects.Length > 0) ovParts.Insert(0, effects);

            var opacity = Math.Clamp(ov.Opacity, 0.05, 1.0);
            if (opacity < 0.99)
                ovParts.Add($"format=rgba,colorchannelmixer=aa={F(opacity)}");
            else
                ovParts.Add("format=yuv420p");

            ovParts.Add(tlStart > 0.005
                ? $"setpts=PTS-STARTPTS+{F(tlStart)}/TB"
                : "setpts=PTS-STARTPTS");

            filters.Add($"[{inputIdx}:v:0]{string.Join(',', ovParts)}[ov{inputIdx}]");

            var (xExpr, yExpr) = BuildOverlayCoordinates(ov);
            var outV = i == overlays.Count - 1 ? "vout" : $"vstage{inputIdx}";
            filters.Add($"[{prevV}][ov{inputIdx}]overlay={xExpr}:{yExpr}:enable='between(t,{F(tlStart)},{F(tlEnd)})':eof_action=pass[{outV}]");
            prevV = outV;
        }

        // Audio mixing for PiP
        var audioLabels = new List<string>();
        var hasBaseAudio = effContainer != OutputContainer.Gif
                           && !options.MuteBaseAudio
                           && baseInfo.AudioTracks.Count > 0
                           && options.BaseAudioVolume > 0.001;

        if (hasBaseAudio)
        {
            var vol = Math.Clamp(options.BaseAudioVolume, 0.0, 3.0);
            filters.Add($"[0:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,volume={F(vol)},atrim=duration={F(baseDur)},asetpts=PTS-STARTPTS[abase]");
            audioLabels.Add("abase");
        }

        if (effContainer != OutputContainer.Gif)
        {
            for (var i = 0; i < overlays.Count; i++)
            {
                var inputIdx = i + 1;
                var (ov, ovInfo) = overlays[i];
                if (!ov.IncludeAudio || ovInfo.AudioTracks.Count == 0 || ov.AudioVolume <= 0.001)
                    continue;

                var (tlStart, _, activeDur) = overlayTimings[i];
                var vol = Math.Clamp(ov.AudioVolume, 0.0, 3.0);
                var delayMs = (long)Math.Round(tlStart * 1000.0);
                var delayPart = delayMs > 0 ? $",adelay={delayMs}|{delayMs}" : "";
                filters.Add($"[{inputIdx}:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,volume={F(vol)},atrim=duration={F(activeDur)},asetpts=PTS-STARTPTS{delayPart}[aov{inputIdx}]");
                audioLabels.Add($"aov{inputIdx}");
            }
        }

        string? finalAudioLabel = null;
        if (audioLabels.Count == 1)
        {
            finalAudioLabel = audioLabels[0];
        }
        else if (audioLabels.Count > 1)
        {
            var mixInputs = string.Concat(audioLabels.Select(l => $"[{l}]"));
            var durMode = hasBaseAudio ? "first" : "longest";
            filters.Add($"{mixInputs}amix=inputs={audioLabels.Count}:duration={durMode}:dropout_transition=0:normalize=0[aout]");
            finalAudioLabel = "aout";
        }

        if (effContainer == OutputContainer.Gif)
        {
            filters.Add("[vout]split[s0][s1];[s0]palettegen=max_colors=256:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3[gifout]");
            args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "[gifout]", "-an", "-loop", "0", options.OutputPath]);

            return new BuiltComposeCommand(
                Arguments: args,
                Mode: ComposeMode.PipOverlay,
                ModeLabel: $"PiP наложение ({overlays.Count} слоёв) → GIF",
                ExpectedDurationSec: Math.Round(baseDur, 3),
                TargetWidth: targetW,
                TargetHeight: targetH,
                VideoEncoder: "gif",
                UsedHardwareEncoder: false);
        }

        args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "[vout]"]);
        if (finalAudioLabel is not null)
            args.AddRange(["-map", $"[{finalAudioLabel}]"]);
        else
            args.Add("-an");

        var encoder = AppendComposeEncoders(
            args,
            effContainer,
            options.VideoCodec,
            options.AudioCodec,
            options.Preset,
            options.PreferHardwareEncoding && !forceSoftwareEncoder,
            finalAudioLabel is not null,
            capabilities);

        args.Add(options.OutputPath);

        return new BuiltComposeCommand(
            Arguments: args,
            Mode: ComposeMode.PipOverlay,
            ModeLabel: $"Наложение PiP ({overlays.Count} {(overlays.Count == 1 ? "слой" : "слоёв")}, {FormatEncoderShort(encoder)})",
            ExpectedDurationSec: Math.Round(baseDur, 3),
            TargetWidth: targetW,
            TargetHeight: targetH,
            VideoEncoder: encoder.EncoderName,
            UsedHardwareEncoder: encoder.IsHardware);
    }

    public static string MapTransitionName(MergeTransitionType transition) => transition switch
    {
        MergeTransitionType.FadeBlack => "fadeblack",
        MergeTransitionType.FadeWhite => "fadewhite",
        MergeTransitionType.Dissolve => "dissolve",
        MergeTransitionType.WipeLeft => "wipeleft",
        MergeTransitionType.WipeRight => "wiperight",
        MergeTransitionType.SlideLeft => "slideleft",
        MergeTransitionType.SlideRight => "slideright",
        MergeTransitionType.CircleOpen => "circleopen",
        _ => "fade"
    };

    private static (string X, string Y) BuildOverlayCoordinates(OverlayClipItem ov)
    {
        var marginFrac = Math.Clamp(ov.MarginPercent, 0, 25) / 100.0;
        var m = F(marginFrac);
        return ov.Position switch
        {
            OverlayPositionPreset.TopLeft => ($"round(W*{m})", $"round(H*{m})"),
            OverlayPositionPreset.TopRight => ($"round(W-w-W*{m})", $"round(H*{m})"),
            OverlayPositionPreset.BottomLeft => ($"round(W*{m})", $"round(H-h-H*{m})"),
            OverlayPositionPreset.BottomRight => ($"round(W-w-W*{m})", $"round(H-h-H*{m})"),
            OverlayPositionPreset.Center => ("round((W-w)/2)", "round((H-h)/2)"),
            OverlayPositionPreset.Custom => (
                $"round((W-w)*{F(Math.Clamp(ov.PositionXPercent, 0, 100) / 100.0)})",
                $"round((H-h)*{F(Math.Clamp(ov.PositionYPercent, 0, 100) / 100.0)})"),
            _ => ($"round(W-w-W*{m})", $"round(H-h-H*{m})")
        };
    }

    private static (int Width, int Height) ResolveMergeCanvas(VideoStreamInfo firstVideo, MergeOptions options)
    {
        var explicitDims = FormatCompatibility.GetPresetDimensions(options.ResolutionPreset, options.CustomWidth, options.CustomHeight);
        if (explicitDims.HasValue)
            return explicitDims.Value;

        return (
            FormatCompatibility.EnsureEven(Math.Max(16, firstVideo.DisplayWidth)),
            FormatCompatibility.EnsureEven(Math.Max(16, firstVideo.DisplayHeight)));
    }

    private static (int Width, int Height) ResolvePipCanvas(VideoStreamInfo baseVideo, PipOptions options)
    {
        var explicitDims = FormatCompatibility.GetPresetDimensions(options.ResolutionPreset, options.CustomWidth, options.CustomHeight);
        if (explicitDims.HasValue)
            return explicitDims.Value;

        return (
            FormatCompatibility.EnsureEven(Math.Max(16, baseVideo.DisplayWidth)),
            FormatCompatibility.EnsureEven(Math.Max(16, baseVideo.DisplayHeight)));
    }

    private static string BuildCanvasScaleFilter(int width, int height, ResizeFitMode fitMode)
    {
        var w = FormatCompatibility.EnsureEven(width);
        var h = FormatCompatibility.EnsureEven(height);
        return fitMode switch
        {
            ResizeFitMode.Crop => $"scale={w}:{h}:force_original_aspect_ratio=increase:flags=lanczos,crop={w}:{h}",
            ResizeFitMode.Stretch => $"scale={w}:{h}:flags=lanczos",
            _ => $"scale={w}:{h}:force_original_aspect_ratio=decrease:flags=lanczos,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:black"
        };
    }

    private static EncoderResolution AppendComposeEncoders(
        List<string> args,
        OutputContainer effContainer,
        OutputVideoCodec videoCodec,
        OutputAudioCodec audioCodec,
        ExportPreset preset,
        bool preferHardware,
        bool hasAudio,
        HardwareCapabilities? capabilities)
    {
        var codecFamily = ResolveCodecFamily(videoCodec, preset, effContainer);
        var forceCpu = !preferHardware
                       || preset == ExportPreset.X264Cpu
                       || codecFamily is VideoCodecFamily.Vp9 or VideoCodecFamily.ProRes;

        var caps = capabilities ?? HardwareCapabilitiesService.Cached ?? HardwareCapabilities.CpuFallback();
        var encoder = caps.ResolveBestEncoder(codecFamily, preferHardware: !forceCpu);

        if (codecFamily == VideoCodecFamily.ProRes)
        {
            args.AddRange(["-c:v", "prores_ks", "-profile:v", "2", "-vendor", "apl0", "-pix_fmt", "yuv422p10le"]);
        }
        else if (codecFamily == VideoCodecFamily.Vp9)
        {
            args.AddRange(["-c:v", "libvpx-vp9", "-crf", "31", "-b:v", "0", "-deadline", "good", "-cpu-used", "3", "-row-mt", "1", "-pix_fmt", "yuv420p"]);
        }
        else
        {
            AppendVideoEncoderArgs(args, encoder, preset);
            args.AddRange(["-pix_fmt", "yuv420p"]);
        }

        if (hasAudio)
        {
            var effAudio = audioCodec is OutputAudioCodec.Auto or OutputAudioCodec.Copy
                ? FormatCompatibility.GetDefaultAudioCodecForContainer(effContainer)
                : audioCodec;

            switch (effAudio)
            {
                case OutputAudioCodec.Opus:
                    args.AddRange(["-c:a", "libopus", "-b:a", "128k", "-ac", "2"]);
                    break;
                case OutputAudioCodec.Mp3:
                    args.AddRange(["-c:a", "libmp3lame", "-b:a", "160k", "-ac", "2"]);
                    break;
                case OutputAudioCodec.Flac:
                    args.AddRange(["-c:a", "flac"]);
                    break;
                default:
                    args.AddRange(["-c:a", "aac", "-b:a", "160k", "-ac", "2"]);
                    break;
            }
        }

        if (effContainer is OutputContainer.Mp4 or OutputContainer.Mov)
            args.AddRange(["-movflags", "+faststart"]);

        return encoder;
    }

    private static void AppendVideoEncoderArgs(List<string> args, EncoderResolution encoder, ExportPreset preset)
    {
        var name = encoder.EncoderName;
        var isHq = preset == ExportPreset.HighQuality;
        switch (encoder.Vendor)
        {
            case GpuVendor.Nvidia:
                args.AddRange([
                    "-c:v", name,
                    "-preset", isHq ? "p5" : "p4", "-tune", "hq",
                    "-rc", "vbr", "-cq", isHq ? "21" : "25", "-b:v", "0",
                    "-maxrate", isHq ? "18M" : "10M", "-bufsize", isHq ? "36M" : "20M",
                    "-multipass", "qres", "-spatial-aq", "1", "-temporal-aq", "1"
                ]);
                if (name is "h264_nvenc" or "hevc_nvenc")
                    args.AddRange(["-bf", "3", "-b_ref_mode", "middle"]);
                if (name == "hevc_nvenc")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Amd:
                args.AddRange([
                    "-c:v", name,
                    "-quality", isHq ? "quality" : "balanced",
                    "-rc", "cqp", "-qp_i", isHq ? "20" : "24", "-qp_p", isHq ? "22" : "26"
                ]);
                if (name == "hevc_amf")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            case GpuVendor.Intel:
                args.AddRange([
                    "-c:v", name,
                    "-preset", isHq ? "slow" : "medium",
                    "-global_quality", isHq ? "21" : "25"
                ]);
                if (name == "hevc_qsv")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;

            default:
                args.AddRange(["-c:v", name]);
                if (name is "libx264" or "libx265")
                    args.AddRange(["-preset", "medium", "-crf", isHq ? "19" : "23"]);
                else if (name == "libsvtav1")
                    args.AddRange(["-preset", "6", "-crf", isHq ? "26" : "30"]);
                else
                    args.AddRange(["-crf", "24"]);
                if (name == "libx265")
                    args.AddRange(["-tag:v", "hvc1"]);
                break;
        }
    }

    private static VideoCodecFamily ResolveCodecFamily(OutputVideoCodec videoCodec, ExportPreset preset, OutputContainer effContainer)
    {
        if (videoCodec is not (OutputVideoCodec.Auto or OutputVideoCodec.StreamCopy or OutputVideoCodec.HybridCopyVideoMixAudio))
        {
            return videoCodec switch
            {
                OutputVideoCodec.Hevc => VideoCodecFamily.Hevc,
                OutputVideoCodec.Av1 => VideoCodecFamily.Av1,
                OutputVideoCodec.Vp9 => VideoCodecFamily.Vp9,
                OutputVideoCodec.ProRes => VideoCodecFamily.ProRes,
                _ => VideoCodecFamily.H264
            };
        }

        if (effContainer == OutputContainer.WebM)
            return preset == ExportPreset.Av1Nvenc ? VideoCodecFamily.Av1 : VideoCodecFamily.Vp9;

        return preset switch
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

    private static string F(double val) => val.ToString("0.######", CultureInfo.InvariantCulture);
}
