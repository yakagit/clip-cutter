using ClipCutter.Core.Utils;

namespace ClipCutter.Core.Models;

public sealed record VideoStreamInfo(
    int StreamIndex,
    string Codec,
    string Profile,
    string PixFmt,
    int Width,
    int Height,
    double Fps,
    double NominalFps,
    string ColorSpace,
    bool IsVfr,
    string ColorTransfer = "",
    string ColorPrimaries = "",
    int Rotation = 0,
    int BitDepth = 8,
    string TimeBase = "",
    double StartTimeSec = 0,
    double DurationSec = 0)
{
    public bool IsHdr =>
        ColorTransfer.Equals("smpte2084", StringComparison.OrdinalIgnoreCase) ||
        ColorTransfer.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase) ||
        ColorPrimaries.Equals("bt2020", StringComparison.OrdinalIgnoreCase);

    public bool Is10Bit =>
        BitDepth >= 10 ||
        PixFmt.Contains("10", StringComparison.OrdinalIgnoreCase) ||
        PixFmt.Contains("12", StringComparison.OrdinalIgnoreCase);

    public int DisplayWidth => Math.Abs(Rotation) is 90 or 270 ? Height : Width;
    public int DisplayHeight => Math.Abs(Rotation) is 90 or 270 ? Width : Height;
}

public sealed record AudioTrackInfo(
    int AudioIndex,
    int StreamIndex,
    string Codec,
    int Channels,
    string ChannelLayout,
    int SampleRate,
    int BitrateKbps,
    string Title,
    string Language,
    string TimeBase = "",
    double StartTimeSec = 0,
    double DurationSec = 0)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Title) || Title.Equals("SoundHandler", StringComparison.OrdinalIgnoreCase)
        ? $"Дорожка {AudioIndex + 1} ({Codec.ToUpperInvariant()}, {(Channels == 2 ? "Stereo" : Channels == 1 ? "Mono" : $"{Channels}ch")})"
        : $"{AudioIndex + 1}. {Title} ({Codec.ToUpperInvariant()})";
}

public sealed record VideoInfo(
    string FilePath,
    string FileName,
    string Extension,
    string FormatName,
    long SizeBytes,
    double DurationSec,
    double BitrateMbps,
    VideoStreamInfo Video,
    IReadOnlyList<AudioTrackInfo> AudioTracks)
{
    public double SizeMB => Math.Round(SizeBytes / (1024.0 * 1024.0), 2);
    public double EffectiveVideoDurationSec => Video.DurationSec > 0.01 ? Video.DurationSec : DurationSec;
    public bool HasStreamDurationMismatch => Video.DurationSec > 0.01 && Math.Abs(Video.DurationSec - DurationSec) > 0.15;
}

public sealed record RecentClipItem(
    string FilePath,
    string FileName,
    string FolderName,
    long SizeBytes,
    DateTime LastWriteTime,
    string RootFolderPath = "",
    string RootFolderLabel = "")
{
    public double SizeMB => Math.Round(SizeBytes / (1024.0 * 1024.0), 1);
    public string SizeDisplay => SizeMB >= 1024 ? $"{SizeMB / 1024.0:F2} ГБ" : $"{SizeMB:F0} МБ";
    public string DateDisplay => LastWriteTime.ToString("dd.MM HH:mm");
}

public enum ExportPreset
{
    Balanced,
    Compact1080p,
    HighQuality,
    HevcNvenc,
    Av1Nvenc,
    X264Cpu
}

public enum ResolutionCap
{
    Original = 0,
    P1080 = 1080,
    P720 = 720
}

public enum OutputContainer
{
    Mp4,
    Mkv,
    WebM,
    Mov,
    Gif,
    SameAsSource
}

public enum OutputVideoCodec
{
    Auto,
    H264,
    Hevc,
    Av1,
    Vp9,
    ProRes,
    StreamCopy,
    HybridCopyVideoMixAudio
}

public enum OutputAudioCodec
{
    Auto,
    Aac,
    Opus,
    Mp3,
    Flac,
    Copy
}

public enum ResolutionPreset
{
    Original,
    Uhd4K,
    Qhd1440p,
    Fhd1080p,
    Hd720p,
    Sd480p,
    Vertical1080x1920,
    Vertical720x1280,
    Square1080,
    Custom
}

public enum ResizeFitMode
{
    Fit,
    Pad,
    Crop,
    Stretch
}

public enum HdrHandlingMode
{
    Auto,
    Preserve10Bit,
    TonemapToSdr
}

public enum AudioExportMode
{
    MixAll,
    SelectedTracks,
    Mute
}

public sealed class ExportOptions
{
    public IReadOnlyList<BlurRegion> BlurRegions { get; init; } = [];
    public required string InputPath { get; init; }
    public required string OutputPath { get; init; }
    public double StartSec { get; init; }
    public double EndSec { get; init; }

    /// <summary>
    /// False: no heavy compression (Stream Copy or High Quality frame-accurate cut).
    /// True: optimize file size using Preset or TargetSizeMB.
    /// </summary>
    public bool OptimizeSize { get; init; } = true;

    /// <summary>
    /// When OptimizeSize is false: true = instant Stream Copy (-c copy), false = frame-accurate High Quality encode.
    /// </summary>
    public bool UseStreamCopy { get; init; } = true;

    public ExportPreset Preset { get; init; } = ExportPreset.Balanced;
    public ResolutionCap ResolutionCap { get; init; } = ResolutionCap.Original;

    /// <summary>
    /// Phase 4 flexible container/codec/resolution/FPS options.
    /// </summary>
    public OutputContainer Container { get; init; } = OutputContainer.Mp4;
    public OutputVideoCodec VideoCodec { get; init; } = OutputVideoCodec.Auto;
    public OutputAudioCodec AudioCodec { get; init; } = OutputAudioCodec.Auto;
    public ResolutionPreset ResolutionPreset { get; init; } = ResolutionPreset.Original;
    public int CustomWidth { get; init; }
    public int CustomHeight { get; init; }
    public ResizeFitMode FitMode { get; init; } = ResizeFitMode.Fit;
    public int TargetFps { get; init; } // 0 = Original; 24, 30, 60, 120
    public HdrHandlingMode HdrMode { get; init; } = HdrHandlingMode.Auto;
    public bool PreferHardwareEncoding { get; init; } = true;

    /// <summary>
    /// If > 0 (and OptimizeSize is true), computes bitrate budget to target this size in MiB (1 MiB = 1024*1024 bytes).
    /// </summary>
    public double TargetSizeMB { get; init; }

    /// <summary>
    /// Internal override used by corrective second pass when target size overshoots.
    /// </summary>
    public int TargetVideoBitrateOverrideKbps { get; init; }

    public AudioExportMode AudioMode { get; init; } = AudioExportMode.MixAll;
    public IReadOnlyList<int> SelectedAudioIndices { get; init; } = Array.Empty<int>();
    public IReadOnlyList<TimeRange> KeptSegments { get; init; } = Array.Empty<TimeRange>();
    public IReadOnlyList<AudioTrackLayer> AudioTracks { get; init; } = Array.Empty<AudioTrackLayer>();
    public AudioOutputLayout AudioLayout { get; init; } = AudioOutputLayout.MixToSingleTrack;

    public double ResolveEffectiveDurationSec() =>
        KeptSegments.Count > 0
            ? Math.Max(0.02, KeptSegments.Sum(s => Math.Max(0.02, s.EndSec - s.StartSec)))
            : Math.Max(0.02, EndSec - StartSec);

    public bool IsFullFile(double videoDurationSec) =>
        KeptSegments.Count <= 1 && StartSec <= 0.005 && Math.Abs(EndSec - videoDurationSec) <= 0.005;

    public ExportOptions WithOutputPath(string newOutputPath, int? targetVideoBitrateOverrideKbps = null) => new()
    {
        InputPath = InputPath,
        BlurRegions = BlurRegions,
        OutputPath = newOutputPath,
        StartSec = StartSec,
        EndSec = EndSec,
        OptimizeSize = OptimizeSize,
        UseStreamCopy = UseStreamCopy,
        Preset = Preset,
        ResolutionCap = ResolutionCap,
        Container = Container,
        VideoCodec = VideoCodec,
        AudioCodec = AudioCodec,
        ResolutionPreset = ResolutionPreset,
        CustomWidth = CustomWidth,
        CustomHeight = CustomHeight,
        FitMode = FitMode,
        TargetFps = TargetFps,
        HdrMode = HdrMode,
        PreferHardwareEncoding = PreferHardwareEncoding,
        TargetSizeMB = TargetSizeMB,
        TargetVideoBitrateOverrideKbps = targetVideoBitrateOverrideKbps ?? TargetVideoBitrateOverrideKbps,
        AudioMode = AudioMode,
        SelectedAudioIndices = SelectedAudioIndices,
        KeptSegments = KeptSegments,
        AudioTracks = AudioTracks,
        AudioLayout = AudioLayout
    };
}

public sealed record ExportProgress(
    string Status,
    double Percent,
    double CurrentSec,
    double DurationSec,
    double Fps,
    double Speed,
    double EtaSec,
    string PhaseMessage = "");

public sealed record ExportResult(
    DateTimeOffset CreatedAt,
    string SourcePath,
    string OutputPath,
    double StartSec,
    double EndSec,
    double DurationSec,
    string ModeLabel,
    double ElapsedSec,
    double SourceSizeMB,
    double EstimatedRawCutMB,
    double OutputSizeMB,
    double SavedPercent,
    VideoStreamInfo Video,
    double BitrateMbps,
    bool UsedGpuPipeline);

public sealed record SizeEstimate(
    double RawCutMB,
    double EstimatedMinMB,
    double EstimatedMaxMB,
    double EstimatedMidMB,
    int TargetVideoKbps,
    int AudioKbps,
    int EffectiveHeight,
    string SummaryText);

public sealed record FilmstripResult(
    string CacheDir,
    IReadOnlyList<string> FramePaths,
    double IntervalSec);

public sealed record WaveformResult(
    float[] Peaks,
    bool HasAudio);

public sealed record ToolPaths(
    string? FfmpegPath,
    string? FfprobePath,
    string? LibMpvPath)
{
    public bool HasFfmpeg => !string.IsNullOrWhiteSpace(FfmpegPath) && File.Exists(FfmpegPath);
    public bool HasFfprobe => !string.IsNullOrWhiteSpace(FfprobePath) && File.Exists(FfprobePath);
    public bool HasFfmpegPair => HasFfmpeg && HasFfprobe;
    public bool HasLibMpv => !string.IsNullOrWhiteSpace(LibMpvPath) && File.Exists(LibMpvPath);
}
