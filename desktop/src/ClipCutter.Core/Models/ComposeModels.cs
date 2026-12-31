namespace ClipCutter.Core.Models;

public enum MergeTransitionType
{
    None,
    Fade,
    FadeBlack,
    FadeWhite,
    Dissolve,
    WipeLeft,
    WipeRight,
    SlideLeft,
    SlideRight,
    CircleOpen
}

public sealed class MergeClipItem
{
    public IReadOnlyList<BlurRegion> BlurRegions { get; init; } = [];
    public required string FilePath { get; init; }
    public double StartSec { get; init; }
    /// <summary>
    /// End time in seconds. Null or &lt;= 0 means until the end of the clip.
    /// </summary>
    public double? EndSec { get; init; }
    public bool MuteAudio { get; init; }

    public double ResolveEffectiveStart(double clipDurationSec) =>
        Math.Clamp(StartSec, 0, Math.Max(0, clipDurationSec - 0.02));

    public double ResolveEffectiveEnd(double clipDurationSec)
    {
        var start = ResolveEffectiveStart(clipDurationSec);
        if (!EndSec.HasValue || EndSec.Value <= 0 || EndSec.Value >= clipDurationSec - 0.0005)
            return clipDurationSec;
        return Math.Max(start + 0.02, EndSec.Value);
    }

    public double ResolveDuration(double clipDurationSec) =>
        Math.Max(0.02, ResolveEffectiveEnd(clipDurationSec) - ResolveEffectiveStart(clipDurationSec));

    public bool IsTrimmed(double clipDurationSec)
    {
        var start = ResolveEffectiveStart(clipDurationSec);
        var end = ResolveEffectiveEnd(clipDurationSec);
        return start > 0.0005 || end < clipDurationSec - 0.0005;
    }
}

public sealed class MergeOptions
{
    public required IReadOnlyList<MergeClipItem> Clips { get; init; }
    public required string OutputPath { get; init; }

    /// <summary>
    /// When true and all clips are compatible with no transitions/resize/FPS changes, uses lossless concat demuxer.
    /// </summary>
    public bool PreferFastConcat { get; init; } = true;

    public MergeTransitionType Transition { get; init; } = MergeTransitionType.None;
    public double TransitionDurationSec { get; init; } = 0.5;

    public OutputContainer Container { get; init; } = OutputContainer.Mp4;
    public OutputVideoCodec VideoCodec { get; init; } = OutputVideoCodec.Auto;
    public OutputAudioCodec AudioCodec { get; init; } = OutputAudioCodec.Auto;
    public ExportPreset Preset { get; init; } = ExportPreset.Balanced;
    public ResolutionPreset ResolutionPreset { get; init; } = ResolutionPreset.Original;
    public int CustomWidth { get; init; }
    public int CustomHeight { get; init; }
    public ResizeFitMode FitMode { get; init; } = ResizeFitMode.Pad;
    public int TargetFps { get; init; }
    public bool MuteAudio { get; init; }
    public bool PreferHardwareEncoding { get; init; } = true;

    public MergeOptions With(string? outputPath = null, bool? preferFastConcat = null) => new()
    {
        Clips = Clips,
        OutputPath = outputPath ?? OutputPath,
        PreferFastConcat = preferFastConcat ?? PreferFastConcat,
        Transition = Transition,
        TransitionDurationSec = TransitionDurationSec,
        Container = Container,
        VideoCodec = VideoCodec,
        AudioCodec = AudioCodec,
        Preset = Preset,
        ResolutionPreset = ResolutionPreset,
        CustomWidth = CustomWidth,
        CustomHeight = CustomHeight,
        FitMode = FitMode,
        TargetFps = TargetFps,
        MuteAudio = MuteAudio,
        PreferHardwareEncoding = PreferHardwareEncoding
    };
}

public enum OverlayPositionPreset
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    Center,
    Custom
}

public sealed class OverlayClipItem
{
    public IReadOnlyList<BlurRegion> BlurRegions { get; init; } = [];
    public required string FilePath { get; init; }

    /// <summary>
    /// Trim start inside the overlay source video (seconds).
    /// </summary>
    public double SourceStartSec { get; init; }

    /// <summary>
    /// Optional trim end inside the overlay source video (seconds). Null or &lt;= 0 means full source clip.
    /// </summary>
    public double? SourceEndSec { get; init; }

    /// <summary>
    /// When the overlay appears on the main video timeline (seconds, relative to base clip start).
    /// </summary>
    public double TimelineStartSec { get; init; }

    /// <summary>
    /// Optional time on the main video timeline when the overlay disappears. Null or &lt;= 0 means until overlay clip ends.
    /// </summary>
    public double? TimelineEndSec { get; init; }

    public OverlayPositionPreset Position { get; init; } = OverlayPositionPreset.BottomRight;

    /// <summary>
    /// Horizontal position in percent (0..100) when Position == Custom.
    /// </summary>
    public double PositionXPercent { get; init; } = 70;

    /// <summary>
    /// Vertical position in percent (0..100) when Position == Custom.
    /// </summary>
    public double PositionYPercent { get; init; } = 70;

    /// <summary>
    /// Corner margin in percent of main video dimensions for preset positions.
    /// </summary>
    public double MarginPercent { get; init; } = 3.0;

    /// <summary>
    /// Overlay width as percentage of main video width (5..100).
    /// </summary>
    public double ScalePercent { get; init; } = 30.0;

    /// <summary>
    /// Overlay opacity (0.1..1.0).
    /// </summary>
    public double Opacity { get; init; } = 1.0;

    public bool IncludeAudio { get; init; }
    public double AudioVolume { get; init; } = 0.8;
}

public sealed class PipOptions
{
    public IReadOnlyList<BlurRegion> BlurRegions { get; init; } = [];
    public required string BaseVideoPath { get; init; }
    public double BaseStartSec { get; init; }
    public double? BaseEndSec { get; init; }
    public bool MuteBaseAudio { get; init; }
    public double BaseAudioVolume { get; init; } = 1.0;

    public required IReadOnlyList<OverlayClipItem> Overlays { get; init; }
    public required string OutputPath { get; init; }

    public OutputContainer Container { get; init; } = OutputContainer.Mp4;
    public OutputVideoCodec VideoCodec { get; init; } = OutputVideoCodec.Auto;
    public OutputAudioCodec AudioCodec { get; init; } = OutputAudioCodec.Auto;
    public ExportPreset Preset { get; init; } = ExportPreset.Balanced;
    public ResolutionPreset ResolutionPreset { get; init; } = ResolutionPreset.Original;
    public int CustomWidth { get; init; }
    public int CustomHeight { get; init; }
    public ResizeFitMode FitMode { get; init; } = ResizeFitMode.Fit;
    public int TargetFps { get; init; }
    public bool PreferHardwareEncoding { get; init; } = true;

    public PipOptions WithOutputPath(string newOutputPath) => new()
    {
        BaseVideoPath = BaseVideoPath,
        BlurRegions = BlurRegions,
        BaseStartSec = BaseStartSec,
        BaseEndSec = BaseEndSec,
        MuteBaseAudio = MuteBaseAudio,
        BaseAudioVolume = BaseAudioVolume,
        Overlays = Overlays,
        OutputPath = newOutputPath,
        Container = Container,
        VideoCodec = VideoCodec,
        AudioCodec = AudioCodec,
        Preset = Preset,
        ResolutionPreset = ResolutionPreset,
        CustomWidth = CustomWidth,
        CustomHeight = CustomHeight,
        FitMode = FitMode,
        TargetFps = TargetFps,
        PreferHardwareEncoding = PreferHardwareEncoding
    };
}
