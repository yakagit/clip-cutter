using System.Globalization;
using System.Text;
using ClipCutter.Core.Models;
using ClipCutter.Core.Utils;

namespace ClipCutter.Core.Services;

public sealed record ExternalAudioInputSpec(
    string FilePath,
    double SeekSec,
    double DurationSec);

public sealed record AudioOutputStreamSpec(
    string MapTarget,
    string MetadataTitle,
    bool RequiresReencode);

public sealed record AudioGraphPlan(
    IReadOnlyList<ExternalAudioInputSpec> ExtraInputs,
    IReadOnlyList<string> FilterStatements,
    IReadOnlyList<AudioOutputStreamSpec> OutputStreams,
    bool HasAudio,
    bool UsesFilterGraph);

public sealed record MpvAudioPreviewPlan(
    string AidProperty,
    string LavfiComplex);

public sealed record StemTargetSpec(
    string TrackTitle,
    string FinalOutputPath,
    bool IsMix,
    string FilterOutputLabel);

public sealed record BuiltStemExportCommand(
    IReadOnlyList<string> Arguments,
    IReadOnlyList<(StemTargetSpec Spec, string TempPath)> Targets,
    double ExpectedDurationSec,
    string ModeLabel);

/// <summary>
/// Pure deterministic builder for multi-track FFmpeg audio filter graphs (per-track trim, interior mute ranges,
/// volume, fade in/out, external audio placement, separate-tracks vs mix routing, libmpv live preview, and stems export).
/// </summary>
public static class AudioTrackGraphBuilder
{
    private static string F(double val) => val.ToString("0.######", CultureInfo.InvariantCulture);

    public static string GetStemExtension(AudioStemFormat format) => format switch
    {
        AudioStemFormat.Wav => ".wav",
        AudioStemFormat.Flac => ".flac",
        AudioStemFormat.Mp3 => ".mp3",
        AudioStemFormat.M4a => ".m4a",
        AudioStemFormat.Opus => ".opus",
        _ => ".wav"
    };

    public static IReadOnlyList<string> GetStemCodecArgs(AudioStemFormat format) => format switch
    {
        AudioStemFormat.Wav => ["-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2"],
        AudioStemFormat.Flac => ["-c:a", "flac", "-ar", "48000", "-ac", "2"],
        AudioStemFormat.Mp3 => ["-c:a", "libmp3lame", "-b:a", "192k", "-ar", "48000", "-ac", "2"],
        AudioStemFormat.M4a => ["-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2", "-movflags", "+faststart"],
        AudioStemFormat.Opus => ["-c:a", "libopus", "-b:a", "160k", "-ar", "48000", "-ac", "2"],
        _ => ["-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2"]
    };

    public static IReadOnlyList<AudioTrackLayer> ResolveActiveLayers(
        VideoInfo source,
        ExportOptions options)
    {
        if (options.AudioMode == AudioExportMode.Mute)
            return Array.Empty<AudioTrackLayer>();

        if (options.AudioTracks.Count > 0)
        {
            return ResolveActiveLayersFromList(options.AudioTracks, source.AudioTracks.Count);
        }

        // Legacy fallback when AudioTracks list was not populated
        var indices = ExportArgumentBuilder.ResolveAudioIndices(source, options);
        if (indices.Count == 0)
            return Array.Empty<AudioTrackLayer>();

        var result = new List<AudioTrackLayer>(indices.Count);
        foreach (var idx in indices)
        {
            if (idx >= 0 && idx < source.AudioTracks.Count)
                result.Add(AudioTrackLayer.FromSourceTrack(source.AudioTracks[idx], source.DurationSec));
        }
        return result;
    }

    public static IReadOnlyList<AudioTrackLayer> ResolveActiveLayersFromList(
        IReadOnlyList<AudioTrackLayer> tracks,
        int sourceAudioCount)
    {
        bool IsValid(AudioTrackLayer t) => t.IsExternal
            ? !string.IsNullOrWhiteSpace(t.ExternalFilePath) && t.SourceEndSec - t.SourceStartSec >= 0.01
            : t.SourceAudioIndex >= 0 && t.SourceAudioIndex < sourceAudioCount;

        var valid = tracks.Where(IsValid).ToList();
        if (valid.Count == 0)
            return Array.Empty<AudioTrackLayer>();

        var anySolo = valid.Any(t => t.IsSolo && !t.IsMuted);
        if (anySolo)
            return valid.Where(t => t.IsSolo && !t.IsMuted).ToList();

        if (valid.Any(t => t.IsSolo))
            return Array.Empty<AudioTrackLayer>();

        return valid.Where(t => !t.IsMuted).ToList();
    }

    public static bool HasAnyFilterEditsForExport(
        VideoInfo source,
        ExportOptions options,
        IReadOnlyList<AudioTrackLayer>? resolvedActive = null)
    {
        var active = resolvedActive ?? ResolveActiveLayers(source, options);
        if (active.Count == 0)
            return false;

        var rangeStart = options.KeptSegments.Count > 0 ? options.KeptSegments[0].StartSec : options.StartSec;
        var rangeEnd = options.KeptSegments.Count > 0 ? options.KeptSegments[^1].EndSec : options.EndSec;

        foreach (var t in active)
        {
            if (t.HasFilterEditsInRange(rangeStart, rangeEnd))
                return true;
        }
        return false;
    }

    public static bool HasAnyTimelineAudioEditsForExport(
        VideoInfo source,
        ExportOptions options,
        IReadOnlyList<AudioTrackLayer>? resolvedActive = null)
    {
        var active = resolvedActive ?? ResolveActiveLayers(source, options);
        if (active.Count == 0)
            return false;

        var rangeStart = options.KeptSegments.Count > 0 ? options.KeptSegments[0].StartSec : options.StartSec;
        var rangeEnd = options.KeptSegments.Count > 0 ? options.KeptSegments[^1].EndSec : options.EndSec;

        foreach (var t in active)
        {
            if (t.HasTimelinePositionEdits(rangeStart, rangeEnd))
                return true;
        }
        return false;
    }

    public static int EstimateOutputAudioStreamCount(VideoInfo source, ExportOptions options)
    {
        var active = ResolveActiveLayers(source, options);
        if (active.Count == 0)
            return 0;

        return options.AudioLayout == AudioOutputLayout.PreserveSeparateTracks
            ? active.Count
            : 1;
    }

    /// <summary>
    /// Builds the audio mapping and filter_complex statements for single-segment or multi-segment video export.
    /// </summary>
    public static AudioGraphPlan BuildForVideoExport(
        VideoInfo source,
        ExportOptions options,
        IReadOnlyList<TimeRange> segments,
        int firstMainInputIndex = 0,
        bool allowDirectStreamMapping = true,
        string prefix = "aud",
        bool isHybridKeyframeCopy = false)
    {
        var active = ResolveActiveLayers(source, options);
        if (active.Count == 0 || segments.Count == 0)
        {
            return new AudioGraphPlan(
                ExtraInputs: Array.Empty<ExternalAudioInputSpec>(),
                FilterStatements: Array.Empty<string>(),
                OutputStreams: Array.Empty<AudioOutputStreamSpec>(),
                HasAudio: false,
                UsesFilterGraph: false);
        }

        var singleSegment = segments.Count == 1;
        var overallStart = segments[0].StartSec;
        var overallEnd = segments[^1].EndSec;
        var anyEdits = active.Any(t => t.HasFilterEditsInRange(overallStart, overallEnd));
        var anyTimelineEdits = active.Any(t => t.HasTimelinePositionEdits(overallStart, overallEnd));

        // Direct mapping fast path (no filter_complex needed for audio!)
        var canMapDirectly = allowDirectStreamMapping
                             && singleSegment
                             && !anyEdits
                             && (active.Count == 1 || options.AudioLayout == AudioOutputLayout.PreserveSeparateTracks);

        if (canMapDirectly)
        {
            var directStreams = active
                .Select(t => new AudioOutputStreamSpec(
                    MapTarget: $"{firstMainInputIndex}:a:{t.SourceAudioIndex}",
                    MetadataTitle: t.MetadataTitle,
                    RequiresReencode: false))
                .ToList();

            return new AudioGraphPlan(
                ExtraInputs: Array.Empty<ExternalAudioInputSpec>(),
                FilterStatements: Array.Empty<string>(),
                OutputStreams: directStreams,
                HasAudio: true,
                UsesFilterGraph: false);
        }

        // Legacy fast amix path when single segment, MixToSingleTrack, >=2 source tracks, and zero per-track edits
        if (singleSegment && !anyEdits && options.AudioLayout == AudioOutputLayout.MixToSingleTrack && active.Count > 1)
        {
            var inputs = string.Concat(active.Select(t => $"[{firstMainInputIndex}:a:{t.SourceAudioIndex}]"));
            var outLabel = $"{prefix}_out";
            var mixStmt = $"{inputs}amix=inputs={active.Count}:duration=longest:normalize=0[{outLabel}]";
            return new AudioGraphPlan(
                ExtraInputs: Array.Empty<ExternalAudioInputSpec>(),
                FilterStatements: [mixStmt],
                OutputStreams: [new AudioOutputStreamSpec($"[{outLabel}]", "Mix", RequiresReencode: true)],
                HasAudio: true,
                UsesFilterGraph: true);
        }

        // Keyframe-synced HybridCopy path when tracks only have static volume adjustments (no timeline trims/mutes/external files)
        if (isHybridKeyframeCopy && singleSegment && !anyTimelineEdits)
        {
            var hybridFilters = new List<string>(active.Count + 1);
            var trackLabels = new List<string>(active.Count);
            for (var k = 0; k < active.Count; k++)
            {
                var t = active[k];
                var lbl = $"{prefix}_t{k}";
                var volExpr = Math.Abs(t.Volume - 1.0) > 0.001
                    ? $"volume={F(Math.Clamp(t.Volume, 0.0, 3.0))}"
                    : "anull";
                hybridFilters.Add($"[{firstMainInputIndex}:a:{t.SourceAudioIndex}]{volExpr}[{lbl}]");
                trackLabels.Add(lbl);
            }

            if (options.AudioLayout == AudioOutputLayout.PreserveSeparateTracks || active.Count == 1)
            {
                var outs = active.Select((t, k) => new AudioOutputStreamSpec($"[{trackLabels[k]}]", t.MetadataTitle, RequiresReencode: true)).ToList();
                return new AudioGraphPlan(Array.Empty<ExternalAudioInputSpec>(), hybridFilters, outs, HasAudio: true, UsesFilterGraph: true);
            }

            var outLbl = $"{prefix}_out";
            var mixIn = string.Concat(trackLabels.Select(l => $"[{l}]"));
            hybridFilters.Add($"{mixIn}amix=inputs={active.Count}:duration=longest:dropout_transition=0:normalize=0[{outLbl}]");
            return new AudioGraphPlan(
                ExtraInputs: Array.Empty<ExternalAudioInputSpec>(),
                FilterStatements: hybridFilters,
                OutputStreams: [new AudioOutputStreamSpec($"[{outLbl}]", "Mix", RequiresReencode: true)],
                HasAudio: true,
                UsesFilterGraph: true);
        }

        // General sample-accurate filter graph across 1..M segments and 1..K tracks (source + external)
        var extraInputs = new List<ExternalAudioInputSpec>();
        var filters = new List<string>();
        var nextExtraInputIndex = firstMainInputIndex + segments.Count;

        // Build per-segment, per-track normalized stereo 48kHz branches: [{prefix}_s{s}_t{k}]
        var perTrackFinalLabels = new string[active.Count];

        for (var k = 0; k < active.Count; k++)
        {
            var track = active[k];
            var segLabels = new string[segments.Count];

            for (var s = 0; s < segments.Count; s++)
            {
                var seg = segments[s];
                var segDur = Math.Max(0.02, seg.EndSec - seg.StartSec);
                var branchLabel = segments.Count == 1
                    ? $"{prefix}_t{k}"
                    : $"{prefix}_s{s}_t{k}";
                segLabels[s] = branchLabel;

                var mainInputIdx = firstMainInputIndex + s;
                var stmt = BuildSingleSegmentTrackBranch(
                    track: track,
                    segStart: seg.StartSec,
                    segEnd: seg.EndSec,
                    segDur: segDur,
                    overallStartSec: overallStart,
                    overallEndSec: overallEnd,
                    mainInputIdx: mainInputIdx,
                    extraInputs: extraInputs,
                    nextInputIndex: ref nextExtraInputIndex,
                    outLabel: branchLabel);
                filters.Add(stmt);
            }

            if (segments.Count == 1)
            {
                perTrackFinalLabels[k] = segLabels[0];
            }
            else
            {
                var concatOut = $"{prefix}_t{k}";
                var concatIn = string.Concat(segLabels.Select(l => $"[{l}]"));
                filters.Add($"{concatIn}concat=n={segments.Count}:v=0:a=1[{concatOut}]");
                perTrackFinalLabels[k] = concatOut;
            }
        }

        if (options.AudioLayout == AudioOutputLayout.PreserveSeparateTracks)
        {
            var separateOutputs = new List<AudioOutputStreamSpec>(active.Count);
            for (var k = 0; k < active.Count; k++)
            {
                separateOutputs.Add(new AudioOutputStreamSpec(
                    MapTarget: $"[{perTrackFinalLabels[k]}]",
                    MetadataTitle: active[k].MetadataTitle,
                    RequiresReencode: true));
            }

            return new AudioGraphPlan(
                ExtraInputs: extraInputs,
                FilterStatements: filters,
                OutputStreams: separateOutputs,
                HasAudio: true,
                UsesFilterGraph: true);
        }

        // MixToSingleTrack
        if (active.Count == 1)
        {
            return new AudioGraphPlan(
                ExtraInputs: extraInputs,
                FilterStatements: filters,
                OutputStreams: [new AudioOutputStreamSpec($"[{perTrackFinalLabels[0]}]", active[0].MetadataTitle, RequiresReencode: true)],
                HasAudio: true,
                UsesFilterGraph: true);
        }

        var mixLabel = $"{prefix}_out";
        var mixInputs = string.Concat(perTrackFinalLabels.Select(l => $"[{l}]"));
        filters.Add($"{mixInputs}amix=inputs={active.Count}:duration=first:dropout_transition=0:normalize=0[{mixLabel}]");

        return new AudioGraphPlan(
            ExtraInputs: extraInputs,
            FilterStatements: filters,
            OutputStreams: [new AudioOutputStreamSpec($"[{mixLabel}]", "Mix", RequiresReencode: true)],
            HasAudio: true,
            UsesFilterGraph: true);
    }

    private static string BuildSingleSegmentTrackBranch(
        AudioTrackLayer track,
        double segStart,
        double segEnd,
        double segDur,
        double overallStartSec,
        double overallEndSec,
        int mainInputIdx,
        List<ExternalAudioInputSpec> extraInputs,
        ref int nextInputIndex,
        string outLabel)
    {
        if (!track.IsExternal)
        {
            var wStart = Math.Max(0, track.SourceStartSec);
            var wEnd = Math.Max(wStart, track.SourceEndSec);
            var ovStart = Math.Max(segStart, wStart);
            var ovEnd = Math.Min(segEnd, wEnd);

            if (ovEnd <= ovStart + 0.005 || track.Volume <= 0.0001)
            {
                return $"anullsrc=channel_layout=stereo:sample_rate=48000,atrim=0:{F(segDur)},asetpts=PTS-STARTPTS[{outLabel}]";
            }

            var locStart = Math.Max(0, ovStart - segStart);
            var locEnd = Math.Min(segDur, ovEnd - segStart);
            var effStart = Math.Max(overallStartSec, wStart);
            var effEnd = Math.Min(overallEndSec, wEnd);

            var localMutes = CollectLocalMutes(segStart, segDur, locStart, locEnd, track.MutedRanges);

            var chain = new List<string>(8)
            {
                "aresample=48000:async=1:first_pts=0",
                "aformat=sample_fmts=fltp:channel_layouts=stereo"
            };

            if (Math.Abs(track.Volume - 1.0) > 0.001)
                chain.Add($"volume={F(Math.Clamp(track.Volume, 0.0, 3.0))}");

            AppendLocalFades(chain, track, effStart, effEnd, segStart, segEnd, locStart, locEnd);

            foreach (var m in localMutes)
                chain.Add($"volume=volume=0:enable='gte(t,{F(m.StartSec)})*lt(t,{F(m.EndSec)})'");

            chain.Add("apad");
            chain.Add($"atrim=0:{F(segDur)}");
            chain.Add("asetpts=PTS-STARTPTS");

            return $"[{mainInputIdx}:a:{track.SourceAudioIndex}]{string.Join(',', chain)}[{outLabel}]";
        }
        else
        {
            var extClipDur = Math.Max(0, track.SourceEndSec - track.SourceStartSec);
            var wStart = Math.Max(0, track.TimelineStartSec);
            var wEnd = wStart + extClipDur;
            var ovStart = Math.Max(segStart, wStart);
            var ovEnd = Math.Min(segEnd, wEnd);

            if (extClipDur <= 0.005 || ovEnd <= ovStart + 0.005 || track.Volume <= 0.0001 || string.IsNullOrWhiteSpace(track.ExternalFilePath))
            {
                return $"anullsrc=channel_layout=stereo:sample_rate=48000,atrim=0:{F(segDur)},asetpts=PTS-STARTPTS[{outLabel}]";
            }

            var effStart = Math.Max(overallStartSec, wStart);
            var effEnd = Math.Min(overallEndSec, wEnd);
            var extSeek = Math.Max(0, track.SourceStartSec + (ovStart - wStart));
            var extSliceDur = Math.Max(0.02, ovEnd - ovStart);
            var extInputIdx = nextInputIndex++;
            extraInputs.Add(new ExternalAudioInputSpec(track.ExternalFilePath, extSeek, extSliceDur));

            var localDelaySec = Math.Max(0, ovStart - segStart);
            var delayMs = (long)Math.Round(localDelaySec * 1000.0);

            var chain = new List<string>(10)
            {
                "aresample=48000",
                "aformat=sample_fmts=fltp:channel_layouts=stereo",
                $"atrim=0:{F(extSliceDur)}",
                "asetpts=PTS-STARTPTS"
            };

            if (Math.Abs(track.Volume - 1.0) > 0.001)
                chain.Add($"volume={F(Math.Clamp(track.Volume, 0.0, 3.0))}");

            // Fades at the effective audible beginning/end of the external clip within the exported range
            var activeLen = extSliceDur;
            if (track.FadeInSec > 0.005 && ovStart <= effStart + 0.015)
            {
                var d = Math.Min(track.FadeInSec, activeLen);
                chain.Add($"afade=t=in:st=0:d={F(d)}");
            }
            if (track.FadeOutSec > 0.005 && ovEnd >= effEnd - 0.015)
            {
                var d = Math.Min(track.FadeOutSec, activeLen);
                chain.Add($"afade=t=out:st={F(Math.Max(0, activeLen - d))}:d={F(d)}");
            }

            if (delayMs > 0)
                chain.Add($"adelay={delayMs}|{delayMs}");

            chain.Add("apad");
            chain.Add($"atrim=0:{F(segDur)}");
            chain.Add("asetpts=PTS-STARTPTS");

            var localMutes = CollectLocalMutes(segStart, segDur, 0, segDur, track.MutedRanges);
            foreach (var m in localMutes)
                chain.Add($"volume=volume=0:enable='gte(t,{F(m.StartSec)})*lt(t,{F(m.EndSec)})'");

            return $"[{extInputIdx}:a:0]{string.Join(',', chain)}[{outLabel}]";
        }
    }

    private static void AppendLocalFades(
        List<string> chain,
        AudioTrackLayer track,
        double globalStart,
        double globalEnd,
        double segStart,
        double segEnd,
        double locStart,
        double locEnd)
    {
        var span = Math.Max(0.01, locEnd - locStart);
        if (track.FadeInSec > 0.005 && globalStart >= segStart - 0.01 && globalStart < segEnd)
        {
            var d = Math.Min(track.FadeInSec, span);
            chain.Add($"afade=t=in:st={F(locStart)}:d={F(d)}");
        }
        if (track.FadeOutSec > 0.005 && globalEnd > segStart && globalEnd <= segEnd + 0.01)
        {
            var d = Math.Min(track.FadeOutSec, span);
            chain.Add($"afade=t=out:st={F(Math.Max(locStart, locEnd - d))}:d={F(d)}");
        }
    }

    private static IReadOnlyList<TimeRange> CollectLocalMutes(
        double segStart,
        double segDur,
        double locActiveStart,
        double locActiveEnd,
        IReadOnlyList<TimeRange> globalMutes)
    {
        var raw = new List<TimeRange>(globalMutes.Count + 2);
        if (locActiveStart > 0.003)
            raw.Add(new TimeRange(0, locActiveStart));
        if (locActiveEnd < segDur - 0.003)
            raw.Add(new TimeRange(locActiveEnd, segDur));

        foreach (var mr in globalMutes)
        {
            var s = Math.Max(0, mr.StartSec - segStart);
            var e = Math.Min(segDur, mr.EndSec - segStart);
            if (e - s >= 0.005)
                raw.Add(new TimeRange(s, e));
        }

        return raw.Count == 0 ? Array.Empty<TimeRange>() : TimelineRangeMath.NormalizeRanges(raw, segDur);
    }

    /// <summary>
    /// Builds live preview audio routing for libmpv (supports per-track volume, mute ranges, trim boundaries,
    /// fades, Solo/Mute, and timeline-aligned external audio preview tracks).
    /// </summary>
    public static MpvAudioPreviewPlan BuildMpvPreviewPlan(
        IReadOnlyList<AudioTrackLayer> tracks,
        int sourceTrackCount,
        AudioExportMode mode,
        double videoDurationSec,
        IReadOnlyDictionary<Guid, int>? externalMpvTrackIds = null,
        double? previewInSec = null,
        double? previewOutSec = null)
    {
        if (mode == AudioExportMode.Mute)
            return new MpvAudioPreviewPlan(AidProperty: "no", LavfiComplex: "");

        var active = ResolveActiveLayersFromList(tracks, sourceTrackCount);
        if (active.Count == 0)
            return new MpvAudioPreviewPlan(AidProperty: "no", LavfiComplex: "");

        // Resolve each active layer to its mpv [aidN] id
        var resolved = new List<(AudioTrackLayer Track, int MpvAid)>(active.Count);
        foreach (var t in active)
        {
            if (!t.IsExternal)
            {
                resolved.Add((t, t.SourceAudioIndex + 1));
            }
            else if (externalMpvTrackIds is not null && externalMpvTrackIds.TryGetValue(t.Id, out var extAid) && extAid > 0)
            {
                resolved.Add((t, extAid));
            }
        }

        if (resolved.Count == 0)
            return new MpvAudioPreviewPlan(AidProperty: "no", LavfiComplex: "");

        // Fast zero-filter path if there is only 1 source track with zero filter edits
        if (resolved.Count == 1 && !resolved[0].Track.IsExternal && !resolved[0].Track.HasFilterEdits(videoDurationSec))
        {
            return new MpvAudioPreviewPlan(
                AidProperty: resolved[0].MpvAid.ToString(CultureInfo.InvariantCulture),
                LavfiComplex: "");
        }

        var stmts = new List<string>(resolved.Count + 2);
        var mixLabels = new List<string>(resolved.Count);
        var upperBoundSec = Math.Max(videoDurationSec + 120.0, 36000.0);
        var pIn = Math.Max(0, previewInSec ?? 0);
        var pOut = previewOutSec is > 0 ? Math.Min(videoDurationSec, previewOutSec.Value) : videoDurationSec;
        var hasPreviewTrim = pOut > pIn + 0.05;

        // Split any mpv [aidN] pad referenced by multiple active layers (e.g. duplicate external SFX clips)
        var aidCounts = new Dictionary<int, int>();
        foreach (var (_, aid) in resolved)
            aidCounts[aid] = aidCounts.GetValueOrDefault(aid) + 1;

        var aidSplitCursor = new Dictionary<int, int>();
        foreach (var (aid, count) in aidCounts)
        {
            if (count > 1)
            {
                var splitOuts = string.Concat(Enumerable.Range(0, count).Select(idx => $"[aid{aid}_s{idx}]"));
                stmts.Add($"[aid{aid}]asplit={count}{splitOuts}");
                aidSplitCursor[aid] = 0;
            }
        }

        for (var i = 0; i < resolved.Count; i++)
        {
            var (t, aid) = resolved[i];
            var chain = new List<string>(6);

            if (Math.Abs(t.Volume - 1.0) > 0.001)
                chain.Add($"volume={F(Math.Clamp(t.Volume, 0.0, 3.0))}");

            var wStart = t.ActiveWindowStartSec;
            var wEnd = t.ActiveWindowEndSec;
            var effStart = hasPreviewTrim && wStart < pOut && wEnd > pIn ? Math.Max(pIn, wStart) : wStart;
            var effEnd = hasPreviewTrim && wStart < pOut && wEnd > pIn ? Math.Min(pOut, wEnd) : wEnd;
            var span = Math.Max(0.02, effEnd - effStart);

            if (t.FadeInSec > 0.005)
                chain.Add($"afade=t=in:st={F(effStart)}:d={F(Math.Min(t.FadeInSec, span))}");
            if (t.FadeOutSec > 0.005)
            {
                var d = Math.Min(t.FadeOutSec, span);
                chain.Add($"afade=t=out:st={F(Math.Max(effStart, effEnd - d))}:d={F(d)}");
            }

            if (!t.IsExternal)
            {
                if (t.SourceStartSec > 0.005)
                    chain.Add($"volume=volume=0:enable='lt(t,{F(t.SourceStartSec)})'");
                if (videoDurationSec > 0.05 && t.SourceEndSec < videoDurationSec - 0.005)
                    chain.Add($"volume=volume=0:enable='gte(t,{F(t.SourceEndSec)})'");
            }

            if (t.MutedRanges.Count > 0)
            {
                var normMutes = TimelineRangeMath.NormalizeRanges(t.MutedRanges, upperBoundSec);
                foreach (var m in normMutes)
                    chain.Add($"volume=volume=0:enable='gte(t,{F(m.StartSec)})*lt(t,{F(m.EndSec)})'");
            }

            if (chain.Count == 0)
                chain.Add("anull");

            string inPad;
            if (aidSplitCursor.TryGetValue(aid, out var splitIdx))
            {
                inPad = $"[aid{aid}_s{splitIdx}]";
                aidSplitCursor[aid] = splitIdx + 1;
            }
            else
            {
                inPad = $"[aid{aid}]";
            }

            var outLabel = resolved.Count == 1 ? "ao" : $"ap{i}";
            stmts.Add($"{inPad}{string.Join(',', chain)}[{outLabel}]");
            mixLabels.Add(outLabel);
        }

        if (resolved.Count > 1)
        {
            var inputs = string.Concat(mixLabels.Select(l => $"[{l}]"));
            stmts.Add($"{inputs}amix=inputs={resolved.Count}:duration=longest:dropout_transition=0:normalize=0[ao]");
        }

        return new MpvAudioPreviewPlan(
            AidProperty: "auto",
            LavfiComplex: string.Join(';', stmts));
    }

    /// <summary>
    /// Builds a single-pass multi-output FFmpeg command that extracts all active audio tracks (and optional mix)
    /// into separate audio files (stems) respecting [In..Out], middle video cuts, per-track trims, mute ranges, and volumes.
    /// </summary>
    public static BuiltStemExportCommand BuildStemExportCommand(
        VideoInfo source,
        AudioStemExportOptions options,
        Func<string, string>? tempPathFactory = null)
    {
        if (options.KeptVideoSegments.Count == 0)
            throw new ArgumentException("Не выбран диапазон для экспорта аудиодорожек.", nameof(options));

        var active = ResolveActiveLayersFromList(options.Tracks, source.AudioTracks.Count);
        if (active.Count == 0)
            throw new InvalidOperationException("Нет активных (невключённых в Mute) аудиодорожек для выгрузки.");

        var segments = options.KeptVideoSegments;
        var totalDuration = Math.Max(0.02, segments.Sum(s => Math.Max(0.02, s.EndSec - s.StartSec)));
        var ext = GetStemExtension(options.Format);
        var codecArgs = GetStemCodecArgs(options.Format);
        var baseClean = Timecode.SanitizeFileName(string.IsNullOrWhiteSpace(options.BaseFileName) ? "audio" : options.BaseFileName);

        var args = new List<string>(64);

        // 1. Add main video input(s) (only needed if at least one active track is an embedded source track)
        var hasEmbeddedActive = active.Any(t => !t.IsExternal);
        var firstMainIdx = 0;
        var nextExtraInputIndex = 0;

        if (hasEmbeddedActive)
        {
            foreach (var seg in segments)
            {
                var dur = Math.Max(0.02, seg.EndSec - seg.StartSec);
                if (seg.StartSec > 0.0005)
                    args.AddRange(["-ss", F(seg.StartSec)]);
                args.AddRange(["-t", F(dur), "-i", options.VideoInputPath]);
                nextExtraInputIndex++;
            }
        }

        // 2. Build filter graph for every active track
        var overallStart = segments[0].StartSec;
        var overallEnd = segments[^1].EndSec;
        var extraInputs = new List<ExternalAudioInputSpec>();
        var filters = new List<string>(active.Count * segments.Count + 4);
        var perTrackLabels = new string[active.Count];

        for (var k = 0; k < active.Count; k++)
        {
            var track = active[k];
            var segLabels = new string[segments.Count];

            for (var s = 0; s < segments.Count; s++)
            {
                var seg = segments[s];
                var segDur = Math.Max(0.02, seg.EndSec - seg.StartSec);
                var lbl = segments.Count == 1 ? $"stem_t{k}" : $"stem_s{s}_t{k}";
                segLabels[s] = lbl;

                filters.Add(BuildSingleSegmentTrackBranch(
                    track: track,
                    segStart: seg.StartSec,
                    segEnd: seg.EndSec,
                    segDur: segDur,
                    overallStartSec: overallStart,
                    overallEndSec: overallEnd,
                    mainInputIdx: firstMainIdx + s,
                    extraInputs: extraInputs,
                    nextInputIndex: ref nextExtraInputIndex,
                    outLabel: lbl));
            }

            if (segments.Count == 1)
            {
                perTrackLabels[k] = segLabels[0];
            }
            else
            {
                var concatOut = $"stem_t{k}";
                var concatIn = string.Concat(segLabels.Select(l => $"[{l}]"));
                filters.Add($"{concatIn}concat=n={segments.Count}:v=0:a=1[{concatOut}]");
                perTrackLabels[k] = concatOut;
            }
        }

        // Append extra inputs discovered while building external track branches
        foreach (var ex in extraInputs)
        {
            if (ex.SeekSec > 0.0005)
                args.AddRange(["-ss", F(ex.SeekSec)]);
            args.AddRange(["-t", F(ex.DurationSec), "-i", ex.FilePath]);
        }

        var includeMix = options.IncludeMixFile && active.Count >= 2;
        if (includeMix)
        {
            // Split each track label into two outputs: one for individual stem file, one for mix
            var mixInputs = new StringBuilder();
            for (var k = 0; k < active.Count; k++)
            {
                var srcLbl = perTrackLabels[k];
                var fileLbl = $"{srcLbl}_file";
                var mixInLbl = $"{srcLbl}_mix";
                filters.Add($"[{srcLbl}]asplit=2[{fileLbl}][{mixInLbl}]");
                perTrackLabels[k] = fileLbl;
                mixInputs.Append($"[{mixInLbl}]");
            }
            filters.Add($"{mixInputs}amix=inputs={active.Count}:duration=first:dropout_transition=0:normalize=0[stem_mix]");
        }

        args.AddRange(["-filter_complex", string.Join(';', filters)]);

        // 3. Reserve unique output paths and map each stem output
        var reserved = new List<string>(active.Count + 1);
        var targets = new List<(StemTargetSpec Spec, string TempPath)>(active.Count + 1);
        var makeTemp = tempPathFactory ?? PathSafety.CreateUniqueTempOutputPath;

        for (var k = 0; k < active.Count; k++)
        {
            var track = active[k];
            var rawTag = string.IsNullOrWhiteSpace(track.MetadataTitle) ? $"track{k + 1}" : track.MetadataTitle;
            var safeTag = SanitizeTrackSlug(rawTag, fallback: $"track{k + 1}");
            var stemBase = $"{baseClean}_{k + 1:00}_{safeTag}";
            var finalPath = PathSafety.MakeUniqueOutputPath(options.OutputDirectory, stemBase, ext, reserved);
            reserved.Add(finalPath);

            var tempPath = makeTemp(finalPath);
            var spec = new StemTargetSpec(track.Title, finalPath, IsMix: false, perTrackLabels[k]);
            targets.Add((spec, tempPath));

            args.AddRange(["-map", $"[{perTrackLabels[k]}]", "-vn"]);
            args.AddRange(codecArgs);
            args.Add(tempPath);
        }

        if (includeMix)
        {
            var finalMixPath = PathSafety.MakeUniqueOutputPath(options.OutputDirectory, $"{baseClean}_mix", ext, reserved);
            reserved.Add(finalMixPath);
            var tempMixPath = makeTemp(finalMixPath);
            var mixSpec = new StemTargetSpec("Общий микс", finalMixPath, IsMix: true, "stem_mix");
            targets.Add((mixSpec, tempMixPath));

            args.AddRange(["-map", "[stem_mix]", "-vn"]);
            args.AddRange(codecArgs);
            args.Add(tempMixPath);
        }

        var fmtLabel = options.Format.ToString().ToUpperInvariant();
        return new BuiltStemExportCommand(
            Arguments: args,
            Targets: targets,
            ExpectedDurationSec: Math.Round(totalDuration, 3),
            ModeLabel: $"Выгрузка аудио по дорожкам ({targets.Count} {fmtLabel})");
    }

    private static string SanitizeTrackSlug(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch))
                continue;
            sb.Append(ch == ' ' ? '_' : ch);
        }

        var cleaned = sb.ToString().Trim('_', '.', ' ');
        if (cleaned.Length > 28)
            cleaned = cleaned[..28].TrimEnd('_', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }
}
