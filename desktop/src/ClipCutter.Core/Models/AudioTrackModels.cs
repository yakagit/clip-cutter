using ClipCutter.Core.Utils;

namespace ClipCutter.Core.Models;

public enum AudioOutputLayout
{
    MixToSingleTrack,
    PreserveSeparateTracks
}

public enum AudioStemFormat
{
    Wav,
    Flac,
    Mp3,
    M4a,
    Opus
}

public sealed record AudioFileInfo(
    string FilePath,
    string FileName,
    string Extension,
    long SizeBytes,
    double DurationSec,
    AudioTrackInfo Stream)
{
    public double SizeMB => Math.Round(SizeBytes / (1024.0 * 1024.0), 2);
}

/// <summary>
/// Immutable representation of a single audio lane on the timeline — either an embedded source audio stream
/// from the open video or an added external audio file positioned and trimmed on the timeline.
/// </summary>
public sealed record AudioTrackLayer
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public bool IsExternal { get; init; }
    public int SourceAudioIndex { get; init; } = -1;
    public string? ExternalFilePath { get; init; }
    public double ExternalSourceDurationSec { get; init; }
    public required string Title { get; init; }
    public string MetadataTitle { get; init; } = "";

    /// <summary>
    /// For source tracks: start time (seconds) on the main video timeline before which this track is silent.
    /// For external tracks: trim start (seconds) inside the external audio file.
    /// </summary>
    public double SourceStartSec { get; init; }

    /// <summary>
    /// For source tracks: end time (seconds) on the main video timeline after which this track is silent.
    /// For external tracks: trim end (seconds) inside the external audio file.
    /// </summary>
    public double SourceEndSec { get; init; }

    /// <summary>
    /// Placement start offset (seconds) on the main video timeline. Always 0 for embedded source tracks.
    /// </summary>
    public double TimelineStartSec { get; init; }

    /// <summary>
    /// Linear gain multiplier (0.0 .. 2.0, where 1.0 = 100%).
    /// </summary>
    public double Volume { get; init; } = 1.0;

    public bool IsMuted { get; init; }
    public bool IsSolo { get; init; }
    public double FadeInSec { get; init; }
    public double FadeOutSec { get; init; }

    /// <summary>
    /// Silenced intervals in main video timeline coordinates [StartSec .. EndSec].
    /// </summary>
    public IReadOnlyList<TimeRange> MutedRanges { get; init; } = Array.Empty<TimeRange>();

    public double ActiveWindowStartSec => IsExternal ? Math.Max(0, TimelineStartSec) : Math.Max(0, SourceStartSec);

    public double ActiveWindowEndSec => IsExternal
        ? Math.Max(ActiveWindowStartSec, TimelineStartSec + Math.Max(0, SourceEndSec - SourceStartSec))
        : Math.Max(ActiveWindowStartSec, SourceEndSec);

    public double ActiveWindowDurationSec => Math.Max(0, ActiveWindowEndSec - ActiveWindowStartSec);

    public bool HasFilterEdits(double videoDurationSec)
    {
        if (IsExternal) return true;
        if (Math.Abs(Volume - 1.0) > 0.002) return true;
        if (FadeInSec > 0.005 || FadeOutSec > 0.005) return true;
        if (SourceStartSec > 0.005) return true;
        if (videoDurationSec > 0.02 && SourceEndSec < videoDurationSec - 0.005) return true;
        if (MutedRanges.Count > 0) return true;
        return false;
    }

    public bool HasTimelinePositionEdits(double rangeStartSec, double rangeEndSec)
    {
        if (IsExternal) return true;
        if (FadeInSec > 0.005 || FadeOutSec > 0.005) return true;
        if (SourceStartSec > rangeStartSec + 0.005) return true;
        if (SourceEndSec < rangeEndSec - 0.005) return true;
        foreach (var mr in MutedRanges)
        {
            if (mr.EndSec > rangeStartSec + 0.005 && mr.StartSec < rangeEndSec - 0.005)
                return true;
        }
        return false;
    }

    public bool HasFilterEditsInRange(double rangeStartSec, double rangeEndSec)
    {
        if (Math.Abs(Volume - 1.0) > 0.002) return true;
        return HasTimelinePositionEdits(rangeStartSec, rangeEndSec);
    }

    public static AudioTrackLayer FromSourceTrack(AudioTrackInfo info, double videoDurationSec)
    {
        var rawTitle = string.IsNullOrWhiteSpace(info.Title) || info.Title.Equals("SoundHandler", StringComparison.OrdinalIgnoreCase)
            ? $"Дорожка {info.AudioIndex + 1}"
            : info.Title.Trim();
        var channelTag = info.Channels == 1 ? "Mono" : info.Channels == 2 ? "Stereo" : $"{info.Channels}ch";
        var display = string.IsNullOrWhiteSpace(info.Title) || info.Title.Equals("SoundHandler", StringComparison.OrdinalIgnoreCase)
            ? $"Дорожка {info.AudioIndex + 1} ({info.Codec.ToUpperInvariant()}, {channelTag})"
            : $"{info.AudioIndex + 1}. {rawTitle}";

        return new AudioTrackLayer
        {
            Id = Guid.NewGuid(),
            IsExternal = false,
            SourceAudioIndex = info.AudioIndex,
            Title = display,
            MetadataTitle = rawTitle,
            SourceStartSec = 0,
            SourceEndSec = Math.Max(0.05, videoDurationSec),
            TimelineStartSec = 0,
            Volume = 1.0
        };
    }

    public static AudioTrackLayer FromExternalFile(AudioFileInfo file, double timelineStartSec, double videoDurationSec)
    {
        var baseTitle = Path.GetFileNameWithoutExtension(file.FileName);
        if (string.IsNullOrWhiteSpace(baseTitle))
            baseTitle = "Внешний звук";

        var clampedTlStart = videoDurationSec > 0.1
            ? Math.Clamp(timelineStartSec, 0, Math.Max(0, videoDurationSec - TimelineRangeMath.MinSegmentSec))
            : Math.Max(0, timelineStartSec);

        var maxUsefulDur = videoDurationSec > 0.1
            ? Math.Max(TimelineRangeMath.MinSegmentSec, videoDurationSec - clampedTlStart)
            : file.DurationSec;

        var initialEnd = Math.Max(TimelineRangeMath.MinSegmentSec, Math.Min(file.DurationSec, maxUsefulDur));

        return new AudioTrackLayer
        {
            Id = Guid.NewGuid(),
            IsExternal = true,
            SourceAudioIndex = -1,
            ExternalFilePath = file.FilePath,
            ExternalSourceDurationSec = Math.Max(0.05, file.DurationSec),
            Title = $"+ {file.FileName}",
            MetadataTitle = baseTitle,
            SourceStartSec = 0,
            SourceEndSec = Math.Min(file.DurationSec, initialEnd),
            TimelineStartSec = clampedTlStart,
            Volume = 1.0
        };
    }

    public AudioTrackLayer WithMutedRangeAdded(double startSec, double endSec, double maxTimelineDurationSec)
    {
        var s = Math.Clamp(Math.Min(startSec, endSec), 0, maxTimelineDurationSec);
        var e = Math.Clamp(Math.Max(startSec, endSec), 0, maxTimelineDurationSec);
        if (e - s < 0.02)
            return this;

        var next = new List<TimeRange>(MutedRanges.Count + 1);
        next.AddRange(MutedRanges);
        next.Add(new TimeRange(s, e));
        return this with
        {
            MutedRanges = TimelineRangeMath.NormalizeRanges(next, maxTimelineDurationSec)
        };
    }

    public AudioTrackLayer WithMutedRangeRemovedAt(double timeSec, double toleranceSec = 0.02)
    {
        if (MutedRanges.Count == 0)
            return this;

        var remaining = MutedRanges
            .Where(r => !(timeSec >= r.StartSec - toleranceSec && timeSec <= r.EndSec + toleranceSec))
            .ToArray();

        return remaining.Length == MutedRanges.Count
            ? this
            : this with { MutedRanges = remaining };
    }

    public AudioTrackLayer WithOnlyWindowKept(double keepStartSec, double keepEndSec, double maxVideoDurationSec)
    {
        var ks = Math.Clamp(Math.Min(keepStartSec, keepEndSec), 0, maxVideoDurationSec);
        var ke = Math.Clamp(Math.Max(keepStartSec, keepEndSec), 0, maxVideoDurationSec);
        if (ke - ks < TimelineRangeMath.MinSegmentSec)
            return this;

        if (!IsExternal)
        {
            return this with
            {
                SourceStartSec = ks,
                SourceEndSec = ke
            };
        }

        var ovStart = Math.Max(ks, ActiveWindowStartSec);
        var ovEnd = Math.Min(ke, ActiveWindowEndSec);
        if (ovEnd - ovStart < TimelineRangeMath.MinSegmentSec)
            return this;

        var deltaStart = ovStart - ActiveWindowStartSec;
        var newSrcStart = Math.Clamp(SourceStartSec + deltaStart, 0, ExternalSourceDurationSec - TimelineRangeMath.MinSegmentSec);
        var newSrcEnd = Math.Clamp(newSrcStart + (ovEnd - ovStart), newSrcStart + TimelineRangeMath.MinSegmentSec, ExternalSourceDurationSec);
        return this with
        {
            SourceStartSec = newSrcStart,
            SourceEndSec = newSrcEnd,
            TimelineStartSec = ovStart
        };
    }

    public AudioTrackLayer WithResetEdits(double videoDurationSec)
    {
        if (!IsExternal)
        {
            return this with
            {
                SourceStartSec = 0,
                SourceEndSec = Math.Max(0.05, videoDurationSec),
                TimelineStartSec = 0,
                Volume = 1.0,
                IsMuted = false,
                IsSolo = false,
                FadeInSec = 0,
                FadeOutSec = 0,
                MutedRanges = Array.Empty<TimeRange>()
            };
        }

        var fitEnd = videoDurationSec > 0.1
            ? Math.Min(ExternalSourceDurationSec, videoDurationSec)
            : ExternalSourceDurationSec;

        return this with
        {
            SourceStartSec = 0,
            SourceEndSec = Math.Max(TimelineRangeMath.MinSegmentSec, fitEnd),
            TimelineStartSec = 0,
            Volume = 1.0,
            IsMuted = false,
            IsSolo = false,
            FadeInSec = 0,
            FadeOutSec = 0,
            MutedRanges = Array.Empty<TimeRange>()
        };
    }

    public bool Equals(AudioTrackLayer? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;

        return Id == other.Id
               && IsExternal == other.IsExternal
               && SourceAudioIndex == other.SourceAudioIndex
               && string.Equals(ExternalFilePath, other.ExternalFilePath, StringComparison.OrdinalIgnoreCase)
               && Math.Abs(ExternalSourceDurationSec - other.ExternalSourceDurationSec) < 1e-6
               && string.Equals(Title, other.Title, StringComparison.Ordinal)
               && string.Equals(MetadataTitle, other.MetadataTitle, StringComparison.Ordinal)
               && Math.Abs(SourceStartSec - other.SourceStartSec) < 1e-6
               && Math.Abs(SourceEndSec - other.SourceEndSec) < 1e-6
               && Math.Abs(TimelineStartSec - other.TimelineStartSec) < 1e-6
               && Math.Abs(Volume - other.Volume) < 1e-6
               && IsMuted == other.IsMuted
               && IsSolo == other.IsSolo
               && Math.Abs(FadeInSec - other.FadeInSec) < 1e-6
               && Math.Abs(FadeOutSec - other.FadeOutSec) < 1e-6
               && MutedRanges.SequenceEqual(other.MutedRanges);
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Id);
        hc.Add(IsExternal);
        hc.Add(SourceAudioIndex);
        hc.Add(SourceStartSec);
        hc.Add(SourceEndSec);
        hc.Add(TimelineStartSec);
        hc.Add(Volume);
        hc.Add(IsMuted);
        hc.Add(IsSolo);
        hc.Add(MutedRanges.Count);
        return hc.ToHashCode();
    }
}

public sealed class AudioStemExportOptions
{
    public required string VideoInputPath { get; init; }
    public required string OutputDirectory { get; init; }
    public required string BaseFileName { get; init; }
    public required IReadOnlyList<TimeRange> KeptVideoSegments { get; init; }
    public required IReadOnlyList<AudioTrackLayer> Tracks { get; init; }
    public AudioStemFormat Format { get; init; } = AudioStemFormat.Wav;
    public bool IncludeMixFile { get; init; }
}

public sealed record AudioStemFileItem(
    string TrackTitle,
    string OutputPath,
    double SizeMB,
    bool IsMix);

public sealed record AudioStemExportResult(
    DateTimeOffset CreatedAt,
    string SourcePath,
    IReadOnlyList<AudioStemFileItem> Files,
    double DurationSec,
    double ElapsedSec,
    AudioStemFormat Format);
