using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using ClipCutter.Controls;
using ClipCutter.Services;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;
using ClipCutter.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipCutter.ViewModels;

public sealed partial class AudioTrackRowViewModel : ObservableObject
{
    private readonly MainWindowViewModel _owner;
    public Guid TrackId { get; }
    public string Title { get; }
    public bool IsExternal { get; }
    public bool IsMuted { get; }
    public bool IsSolo { get; }
    public bool IsAudible { get; }
    public bool IsSelected { get; }
    public string VolumeBadge { get; }
    public string DetailsBadge { get; }
    public bool HasDetails => !string.IsNullOrEmpty(DetailsBadge);
    public bool ShowResetOrRemove { get; }
    public string ResetOrRemoveGlyph => IsExternal ? "✕" : "↺";
    public string ResetOrRemoveTooltip => IsExternal ? "Удалить добавленную аудиодорожку" : "Сбросить обрезку и глушение на этой дорожке";

    public AudioTrackRowViewModel(
        MainWindowViewModel owner,
        AudioTrackLayer layer,
        bool isSelected,
        bool isAudible,
        double videoDurationSec)
    {
        _owner = owner;
        TrackId = layer.Id;
        Title = layer.Title;
        IsExternal = layer.IsExternal;
        IsMuted = layer.IsMuted;
        IsSolo = layer.IsSolo;
        IsAudible = isAudible;
        IsSelected = isSelected;
        VolumeBadge = $"{(int)Math.Round(layer.Volume * 100)}%";
        ShowResetOrRemove = layer.IsExternal || layer.HasFilterEdits(videoDurationSec);

        var parts = new List<string>(3);
        if (layer.IsExternal)
        {
            parts.Add($"с {Timecode.Format(layer.ActiveWindowStartSec, true)} ({Timecode.Format(layer.ActiveWindowDurationSec, true)})");
        }
        else if (layer.SourceStartSec > 0.01 || (videoDurationSec > 0.05 && layer.SourceEndSec < videoDurationSec - 0.01))
        {
            parts.Add($"{Timecode.Format(layer.SourceStartSec, true)} → {Timecode.Format(layer.SourceEndSec, true)}");
        }

        if (layer.MutedRanges.Count > 0)
            parts.Add($"заглушено: {layer.MutedRanges.Count}");
        if (layer.FadeInSec > 0.01 || layer.FadeOutSec > 0.01)
            parts.Add("fade");

        DetailsBadge = string.Join(" · ", parts);
    }

    [RelayCommand]
    private void Select() => _owner.SelectAudioTrack(TrackId);

    [RelayCommand]
    private void ToggleMute() => _owner.ToggleTrackMute(TrackId);

    [RelayCommand]
    private void ToggleSolo() => _owner.ToggleTrackSolo(TrackId);

    [RelayCommand]
    private void ResetOrRemove() => _owner.RemoveOrResetAudioTrack(TrackId);
}

public sealed partial class ExportQueueEntry : ObservableObject
{
    public Guid Id { get; } = Guid.NewGuid();
    public VideoInfo Source { get; }
    public ExportOptions Options { get; }
    public string DisplayName { get; }
    public string RangeText { get; }
    public string ModeText { get; }

    [ObservableProperty] private string _status = "В очереди";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private ExportResult? _result;

    public ExportQueueEntry(VideoInfo source, ExportOptions options, string modeText)
    {
        Source = source;
        Options = options;
        DisplayName = Path.GetFileName(options.OutputPath);
        RangeText = options.KeptSegments.Count >= 2
            ? $"{options.KeptSegments.Count} фрагм. ({Timecode.Format(options.ResolveEffectiveDurationSec())})"
            : options.IsFullFile(source.DurationSec)
                ? $"Весь ролик ({Timecode.Format(source.DurationSec)})"
                : $"{Timecode.Format(options.StartSec)} → {Timecode.Format(options.EndSec)}";
        ModeText = modeText;
    }
}

public sealed record FolderFilterOption(string Path, string Label)
{
    public override string ToString() => Label;
}

public sealed record SortOrderOption(RecentSortOrder Order, string Label)
{
    public override string ToString() => Label;
}

public sealed record ChoiceOption<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly SettingsService _settingsService = new();
    private readonly FfprobeService _probeService = new();
    private readonly HardwareCapabilitiesService _hwCapsService = new();
    private readonly VideoExporter _exporter;
    private readonly VideoComposeService _composeService;
    private readonly AudioStemExporter _stemExporter = new();
    private readonly AudioPreviewCacheService _audioPreviewCache = new();
    private readonly FilmstripService _filmstripService = new();
    private readonly WaveformService _waveformService = new();
    private readonly RecentClipsService _recentClipsService = new();
    private readonly ActiveFoldersWatcher _foldersWatcher = new();
    private readonly HistoryStore _historyStore = new();
    private readonly GitHubReleaseService _updateService = new();

    private AppSettings _settings;
    private readonly List<RecentClipItem> _allRecentClips = [];
    private readonly Dictionary<string, float[]> _trackWaveformCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, string> _externalPreviewWavPaths = new();
    private CancellationTokenSource? _loadAssetsCts;
    private CancellationTokenSource? _extPreviewCts;
    private CancellationTokenSource? _exportCts;
    private bool _userEditedFileName;
    private bool _suppressTimeTextParse;
    private bool _audioDragSnapshotPushed;
    private Guid? _lastVolumeUndoTrackId;
    private long _lastVolumeUndoTicks;
    private long _lastMpvPreviewApplyTicks;
    private CancellationTokenSource? _throttledPreviewCts;
    private string _lastFormattedInText = "00:00";
    private string _lastFormattedOutText = "00:00";

    private sealed record TimelineSnapshot(
        double InSec,
        double OutSec,
        IReadOnlyList<TimeRange> CutRanges,
        IReadOnlyList<BlurRegion> Regions,
        IReadOnlyList<AudioTrackLayer> AudioLayers,
        Guid? SelectedTrackId);
    private readonly Stack<TimelineSnapshot> _undoStack = new();
    private readonly Stack<TimelineSnapshot> _redoStack = new();
    private double _lastSplicePointSec;
    private long _lastCutSkipTicks;

    public AppSettings CurrentSettings => _settings;
    public bool NeedsFirstRunWizard => !_settings.FirstRunCompleted;

    [ObservableProperty] private HardwareCapabilities _hardwareCapabilities = HardwareCapabilities.CpuFallback();

    public MpvPlayerController Player { get; } = new();
    public event Action<string, string, Exception?>? ErrorDialogRequested;
    public event Func<FfmpegMissingException, Task<bool>>? FfmpegRecoveryRequested;
    public event Action? AppShutdownRequested;

    [ObservableProperty] private bool _isFfmpegMissingBannerVisible;
    [ObservableProperty] private bool _isLibMpvMissingBannerVisible;
    [ObservableProperty] private bool _isInstallingLibMpv;
    [ObservableProperty] private double _libMpvInstallPercent;
    [ObservableProperty] private string _libMpvBannerText = "Библиотека предпросмотра libmpv-2.dll не найдена. Не переносите ClipCutter.exe отдельно от папки программы или восстановите её в 1 клик.";

    [ObservableProperty] private VideoInfo? _currentVideo;
    [ObservableProperty] private bool _hasVideo;
    [ObservableProperty] private bool _isLoadingMedia;
    [ObservableProperty] private bool _isLoadingTimelineAssets;
    [ObservableProperty] private string _windowTitle = "Clip Cutter — Видеоредактор";
    [ObservableProperty] private string _statusMessage = "Готов к работе. Выберите видео из списка или перетащите файл в окно.";
    [ObservableProperty] private string _toolStatusSummary = "";
    [ObservableProperty] private string _videoSpecsBadge = "";

    // Playback & timeline state
    [ObservableProperty] private double _durationSec;
    [ObservableProperty] private double _currentSec;
    [ObservableProperty] private double _inSec;
    [ObservableProperty] private double _outSec;
    [ObservableProperty] private double _timelineZoom = 1.0;
    [ObservableProperty] private double _timelineScrollSec;
    [ObservableProperty] private bool _isPaused = true;
    [ObservableProperty] private bool _loopRangeEnabled = true;
    [ObservableProperty] private double _volume = 85;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private double _playbackSpeed = 1.0;

    [ObservableProperty] private string _currentTimeText = "00:00.00";
    [ObservableProperty] private string _durationText = "00:00";
    [ObservableProperty] private string _inTimeText = "00:00";
    [ObservableProperty] private string _outTimeText = "00:00";
    [ObservableProperty] private string _selectionDurationText = "00:00";
    [ObservableProperty] private IReadOnlyList<TimeRange> _cutRanges = Array.Empty<TimeRange>();
    [ObservableProperty] private double _sourceFps = 30.0;

    [ObservableProperty] private IReadOnlyList<BlurRegion> _blurRegions = [];
    public bool HasBlur => BlurRegions.Count > 0;
    public bool CanUseStreamCopy => !HasBlur && !HasAudioFilterEdits && !HasCutRanges;
    public string BlurLabel => HasBlur ? $"Размытие · {BlurRegions.Count}" : "Размытие";
    public bool CanEditBlur => HasVideo && !IsLoadingMedia && !IsExporting;

    public void ApplyBlurRegions(IReadOnlyList<BlurRegion> regions)
    {
        if (!CanEditBlur || BlurRegions.SequenceEqual(regions)) return;
        PushUndoSnapshot();
        BlurRegions = regions.ToArray();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        StatusMessage = HasBlur ? "Размытие отмечено на таймлайне. Экспорт с перекодированием." : "Размытие удалено.";
    }

    partial void OnBlurRegionsChanged(IReadOnlyList<BlurRegion> value)
    {
        OnPropertyChanged(nameof(HasBlur));
        OnPropertyChanged(nameof(CanUseStreamCopy));
        OnPropertyChanged(nameof(BlurLabel));
        if (HasBlur)
        {
            UseStreamCopy = false;
            if (SelectedVideoCodecOption.Value is OutputVideoCodec.StreamCopy or OutputVideoCodec.HybridCopyVideoMixAudio)
                SelectedVideoCodecOption = VideoCodecOptions[0];
        }
        RefreshBlurPreview();
    }

    private void RefreshBlurPreview()
    {
        if (CurrentVideo is not { } source) return;
        Player.ConfigureBlurPreview(BlurFilter.ForPlayer(BlurRegions, source));
    }

    public bool HasCutRanges => CutRanges.Count > 0;
    public bool HasNonEmptySelection => !HasCutRanges || GetCurrentKeptSegments().Count > 0;
    public bool CanUndoTimeline => _undoStack.Count > 0 && HasVideo && !IsExporting;
    public bool CanRedoTimeline => _redoStack.Count > 0 && HasVideo && !IsExporting;
    public bool CanStartExport => HasVideo && !IsLoadingMedia && !IsExporting && !HasCompatibilityWarning && HasNonEmptySelection;
    public bool CanExportAudioStems => HasVideo && !IsLoadingMedia && !IsExporting && ActiveAudioTrackCount > 0 && HasNonEmptySelection;
    public bool HasEmptySelectedAudioWarning =>
        AudioTrackLayers.Count > 0 &&
        SelectedAudioMode != AudioExportMode.Mute &&
        ActiveAudioTrackCount == 0;

    [ObservableProperty] private float[]? _waveformPeaks;
    [ObservableProperty] private IReadOnlyList<string>? _filmstripPaths;
    [ObservableProperty] private IReadOnlyList<AudioTrackLayer> _audioTrackLayers = Array.Empty<AudioTrackLayer>();
    [ObservableProperty] private IReadOnlyList<TimelineAudioLane> _timelineAudioLanes = Array.Empty<TimelineAudioLane>();
    [ObservableProperty] private Guid? _selectedAudioTrackId;
    [ObservableProperty] private AudioOutputLayout _selectedAudioLayout = AudioOutputLayout.MixToSingleTrack;
    [ObservableProperty] private ChoiceOption<AudioStemFormat> _selectedStemFormatOption;
    [ObservableProperty] private bool _includeStemMixFile;

    public IReadOnlyList<ChoiceOption<AudioStemFormat>> StemFormatOptions { get; } =
    [
        new(AudioStemFormat.Wav, "WAV (PCM 48 кГц)"),
        new(AudioStemFormat.Flac, "FLAC (без потерь)"),
        new(AudioStemFormat.Mp3, "MP3 (192 kbps)"),
        new(AudioStemFormat.M4a, "M4A / AAC"),
        new(AudioStemFormat.Opus, "Opus (160 kbps)")
    ];

    // Update notification banner state
    private UpdateCheckResult? _availableUpdate;
    private CancellationTokenSource? _updateDownloadCts;
    [ObservableProperty] private bool _isUpdateBannerVisible;
    [ObservableProperty] private bool _isDownloadingUpdate;
    [ObservableProperty] private double _updateDownloadPercent;
    [ObservableProperty] private bool _canInstallUpdateInApp;
    [ObservableProperty] private string _updateBannerText = "";
    [ObservableProperty] private string? _updateReleaseUrl;
    [ObservableProperty] private string? _updateAvailableVersion;
    [ObservableProperty] private string? _updateReleaseNotesTooltip;

    // Recent clips sidebar (multi-folder + filter + sort)
    [ObservableProperty] private bool _showRecentDrawer = true;
    [ObservableProperty] private string _recentSearchQuery = "";
    [ObservableProperty] private bool _isScanningRecent;
    [ObservableProperty] private FolderFilterOption? _selectedFolderFilter;
    [ObservableProperty] private SortOrderOption _selectedSortOrder;
    public ObservableCollection<FolderFilterOption> FolderFilterOptions { get; } = [];
    public IReadOnlyList<SortOrderOption> SortOrderOptions { get; } =
    [
        new(RecentSortOrder.DateNewestFirst, "Сначала новые"),
        new(RecentSortOrder.DateOldestFirst, "Сначала старые"),
        new(RecentSortOrder.NameAsc, "По имени (А–Я)"),
        new(RecentSortOrder.SizeLargestFirst, "Сначала крупные")
    ];
    public ObservableCollection<RecentClipItem> FilteredRecentClips { get; } = [];

    // Export settings
    [ObservableProperty] private bool _optimizeSize = true;
    [ObservableProperty] private bool _useStreamCopy = false;
    [ObservableProperty] private bool _isTargetSizeMode;
    [ObservableProperty] private ExportPreset _selectedPreset = ExportPreset.Balanced;
    [ObservableProperty] private ResolutionCap _selectedResolutionCap = ResolutionCap.Original;
    [ObservableProperty] private double _targetSizeMB = 25;
    [ObservableProperty] private string _customTargetSizeText = "25";
    [ObservableProperty] private AudioExportMode _selectedAudioMode = AudioExportMode.MixAll;
    [ObservableProperty] private string _outputFileName = "";
    [ObservableProperty] private string _outputDirectory;

    // Phase 4: Container, Codecs, Flexible Resolution, Fit Mode, FPS, HDR
    public IReadOnlyList<ChoiceOption<OutputContainer>> ContainerOptions { get; } =
    [
        new(OutputContainer.Mp4, "MP4 (.mp4)"),
        new(OutputContainer.Mkv, "MKV (.mkv)"),
        new(OutputContainer.WebM, "WebM (.webm)"),
        new(OutputContainer.Mov, "MOV (.mov)"),
        new(OutputContainer.Gif, "GIF (.gif)"),
        new(OutputContainer.SameAsSource, "Как в исходнике")
    ];

    public IReadOnlyList<ChoiceOption<OutputVideoCodec>> VideoCodecOptions { get; } =
    [
        new(OutputVideoCodec.Auto, "Авто (по пресету)"),
        new(OutputVideoCodec.H264, "H.264 (AVC)"),
        new(OutputVideoCodec.Hevc, "HEVC (H.265)"),
        new(OutputVideoCodec.Av1, "AV1"),
        new(OutputVideoCodec.Vp9, "VP9"),
        new(OutputVideoCodec.ProRes, "Apple ProRes 422"),
        new(OutputVideoCodec.StreamCopy, "Stream Copy (без перекодир.)"),
        new(OutputVideoCodec.HybridCopyVideoMixAudio, "Copy видео + микс аудио")
    ];

    public IReadOnlyList<ChoiceOption<OutputAudioCodec>> AudioCodecOptions { get; } =
    [
        new(OutputAudioCodec.Auto, "Авто"),
        new(OutputAudioCodec.Aac, "AAC"),
        new(OutputAudioCodec.Opus, "Opus"),
        new(OutputAudioCodec.Mp3, "MP3"),
        new(OutputAudioCodec.Flac, "FLAC"),
        new(OutputAudioCodec.Copy, "Copy (оригинал)")
    ];

    public IReadOnlyList<ChoiceOption<ResolutionPreset>> ResolutionPresetOptions { get; } =
    [
        new(ResolutionPreset.Original, "Оригинал"),
        new(ResolutionPreset.Uhd4K, "4K (3840×2160)"),
        new(ResolutionPreset.Qhd1440p, "1440p (2560×1440)"),
        new(ResolutionPreset.Fhd1080p, "1080p (1920×1080)"),
        new(ResolutionPreset.Hd720p, "720p (1280×720)"),
        new(ResolutionPreset.Sd480p, "480p (854×480)"),
        new(ResolutionPreset.Vertical1080x1920, "Вертикаль 1080×1920 (9:16)"),
        new(ResolutionPreset.Vertical720x1280, "Вертикаль 720×1280 (9:16)"),
        new(ResolutionPreset.Square1080, "Квадрат 1080×1080 (1:1)"),
        new(ResolutionPreset.Custom, "Своё разрешение...")
    ];

    public IReadOnlyList<ChoiceOption<ResizeFitMode>> FitModeOptions { get; } =
    [
        new(ResizeFitMode.Fit, "Fit (вписать)"),
        new(ResizeFitMode.Pad, "Pad / Letterbox (поля)"),
        new(ResizeFitMode.Crop, "Crop / Fill (заполнить)"),
        new(ResizeFitMode.Stretch, "Stretch (растянуть)")
    ];

    public IReadOnlyList<ChoiceOption<int>> TargetFpsOptions { get; } =
    [
        new(0, "Оригинал"),
        new(24, "24 fps"),
        new(30, "30 fps"),
        new(60, "60 fps"),
        new(120, "120 fps")
    ];

    public IReadOnlyList<ChoiceOption<HdrHandlingMode>> HdrModeOptions { get; } =
    [
        new(HdrHandlingMode.Auto, "Авто (сохранить 10-bit если возможно)"),
        new(HdrHandlingMode.Preserve10Bit, "Сохранить 10-bit / HDR"),
        new(HdrHandlingMode.TonemapToSdr, "Тонмаппинг в SDR (BT.709)")
    ];

    [ObservableProperty] private ChoiceOption<OutputContainer> _selectedContainerOption;
    [ObservableProperty] private ChoiceOption<OutputVideoCodec> _selectedVideoCodecOption;
    [ObservableProperty] private ChoiceOption<OutputAudioCodec> _selectedAudioCodecOption;
    [ObservableProperty] private ChoiceOption<ResolutionPreset> _selectedResolutionPresetOption;
    [ObservableProperty] private ChoiceOption<ResizeFitMode> _selectedFitModeOption;
    [ObservableProperty] private ChoiceOption<int> _selectedTargetFpsOption;
    [ObservableProperty] private ChoiceOption<HdrHandlingMode> _selectedHdrModeOption;

    [ObservableProperty] private int _customWidth = 1920;
    [ObservableProperty] private int _customHeight = 1080;
    [ObservableProperty] private bool _lockAspectRatio = true;
    private bool _updatingAspectDims;

    [ObservableProperty] private string? _compatibilityWarning;
    public bool HasCompatibilityWarning => !string.IsNullOrWhiteSpace(CompatibilityWarning);
    public bool IsCustomResolutionSelected => SelectedResolutionPresetOption?.Value == ResolutionPreset.Custom;
    public bool IsFitModeVisible => SelectedResolutionPresetOption?.Value != ResolutionPreset.Original;
    public bool IsCurrentVideoHdrOr10Bit => CurrentVideo?.Video.IsHdr == true || CurrentVideo?.Video.Is10Bit == true;
    public string OutputExtensionDisplay => FormatCompatibility.GetExtension(SelectedContainerOption?.Value ?? OutputContainer.Mp4, CurrentVideo?.Extension);
    public string OutputFileNameLabel => $"Имя файла ({OutputExtensionDisplay})";

    [ObservableProperty] private string _sizeEstimateText = "Выберите видео для расчёта размера";
    [ObservableProperty] private string _modeBadgeText = "Обрезка + Оптимизация";
    [ObservableProperty] private bool _isFullFileSelected;

    public ObservableCollection<AudioTrackRowViewModel> AudioTrackRows { get; } = [];
    public bool HasMultipleAudioTracks => AudioTrackLayers.Count > 1;
    public bool HasAnyAudioTracks => AudioTrackLayers.Count > 0;
    public int ActiveAudioTrackCount => CurrentVideo is null
        ? 0
        : AudioTrackGraphBuilder.ResolveActiveLayersFromList(AudioTrackLayers, CurrentVideo.AudioTracks.Count).Count;
    public bool CanIncludeStemMix => ActiveAudioTrackCount >= 2;
    public bool HasAudioFilterEdits => CurrentVideo is not null &&
        AudioTrackLayers.Any(t => t.HasFilterEdits(CurrentVideo.DurationSec));
    public bool HasTimelineAudioEdits => CurrentVideo is not null &&
        AudioTrackLayers.Any(t => t.HasTimelinePositionEdits(0, CurrentVideo.DurationSec));

    public AudioTrackLayer? SelectedAudioTrack => SelectedAudioTrackId.HasValue
        ? AudioTrackLayers.FirstOrDefault(t => t.Id == SelectedAudioTrackId.Value)
        : null;

    public bool HasSelectedAudioTrack => SelectedAudioTrack is not null;
    public string SelectedAudioTrackTitle => SelectedAudioTrack?.Title ?? "Выберите аудиодорожку кликом на таймлайне";
    public string SelectedTrackResetLabel => SelectedAudioTrack?.IsExternal == true ? "✕ Удалить" : "↺ Сброс";
    public int SelectedTrackVolumePercent
    {
        get => SelectedAudioTrack is { } tr ? (int)Math.Round(tr.Volume * 100) : 100;
        set => SetSelectedTrackVolumePercent(value);
    }
    public string SelectedTrackVolumeText => $"{SelectedTrackVolumePercent}%";
    public bool SelectedTrackHasSmoothFade
    {
        get => SelectedAudioTrack is { } tr && (tr.FadeInSec >= 0.1 || tr.FadeOutSec >= 0.1);
        set => SetSelectedTrackSmoothFade(value);
    }
    public string SelectedTrackRangeSummary
    {
        get
        {
            if (SelectedAudioTrack is not { } tr)
                return "ПКМ или Shift+ЛКМ по волне — заглушить участок · ПКМ по заглушке — вернуть";
            var mutePart = tr.MutedRanges.Count > 0 ? $" · заглушено уч.: {tr.MutedRanges.Count}" : "";
            return tr.IsExternal
                ? $"Позиция на видео: {Timecode.Format(tr.ActiveWindowStartSec, true)} → {Timecode.Format(tr.ActiveWindowEndSec, true)} (кусок файла {Timecode.Format(tr.SourceStartSec, true)}–{Timecode.Format(tr.SourceEndSec, true)}){mutePart}"
                : $"Звук активен: {Timecode.Format(tr.SourceStartSec, true)} → {Timecode.Format(tr.SourceEndSec, true)}{mutePart}";
        }
    }

    // Convenience bools for clean radio/chip bindings
    public bool IsPresetMode => OptimizeSize && !IsTargetSizeMode;
    public bool IsTargetSizePanelVisible => OptimizeSize && IsTargetSizeMode;
    public bool IsUnoptimizedPanelVisible => !OptimizeSize;
    public bool IsFrameAccurateUnoptimized
    {
        get => !UseStreamCopy;
        set { if (value) UseStreamCopy = false; }
    }

    public bool IsPresetBalanced { get => SelectedPreset == ExportPreset.Balanced; set { if (value) SelectedPreset = ExportPreset.Balanced; } }
    public bool IsPresetCompact { get => SelectedPreset == ExportPreset.Compact1080p; set { if (value) SelectedPreset = ExportPreset.Compact1080p; } }
    public bool IsPresetHigh { get => SelectedPreset == ExportPreset.HighQuality; set { if (value) SelectedPreset = ExportPreset.HighQuality; } }
    public bool IsPresetHevc { get => SelectedPreset == ExportPreset.HevcNvenc; set { if (value) SelectedPreset = ExportPreset.HevcNvenc; } }
    public bool IsPresetAv1 { get => SelectedPreset == ExportPreset.Av1Nvenc; set { if (value) SelectedPreset = ExportPreset.Av1Nvenc; } }
    public bool IsPresetX264 { get => SelectedPreset == ExportPreset.X264Cpu; set { if (value) SelectedPreset = ExportPreset.X264Cpu; } }

    public bool IsResOriginal { get => SelectedResolutionCap == ResolutionCap.Original; set { if (value) SelectedResolutionCap = ResolutionCap.Original; } }
    public bool IsRes1080 { get => SelectedResolutionCap == ResolutionCap.P1080; set { if (value) SelectedResolutionCap = ResolutionCap.P1080; } }
    public bool IsRes720 { get => SelectedResolutionCap == ResolutionCap.P720; set { if (value) SelectedResolutionCap = ResolutionCap.P720; } }

    public bool IsAudioLayoutMix
    {
        get => SelectedAudioMode != AudioExportMode.Mute && SelectedAudioLayout == AudioOutputLayout.MixToSingleTrack;
        set
        {
            if (!value) return;
            SelectedAudioMode = AudioExportMode.MixAll;
            SelectedAudioLayout = AudioOutputLayout.MixToSingleTrack;
        }
    }

    public bool IsAudioLayoutSeparate
    {
        get => SelectedAudioMode != AudioExportMode.Mute && SelectedAudioLayout == AudioOutputLayout.PreserveSeparateTracks;
        set
        {
            if (!value) return;
            SelectedAudioMode = AudioExportMode.MixAll;
            SelectedAudioLayout = AudioOutputLayout.PreserveSeparateTracks;
        }
    }

    public bool IsAudioMute
    {
        get => SelectedAudioMode == AudioExportMode.Mute;
        set { if (value) SelectedAudioMode = AudioExportMode.Mute; }
    }

    public bool IsSpeed05 { get => Math.Abs(PlaybackSpeed - 0.5) < 0.01; set { if (value) SetPlaybackSpeed(0.5); } }
    public bool IsSpeed10 { get => Math.Abs(PlaybackSpeed - 1.0) < 0.01; set { if (value) SetPlaybackSpeed(1.0); } }
    public bool IsSpeed20 { get => Math.Abs(PlaybackSpeed - 2.0) < 0.01; set { if (value) SetPlaybackSpeed(2.0); } }

    public string PlayPauseLabel => IsPaused ? "▶ Воспр." : "⏸ Пауза";
    public string MuteLabel => IsMuted ? "🔇" : "🔊";

    // Export progress & result
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEditBlur))] private bool _isExporting;
    [ObservableProperty] private double _exportPercent;
    [ObservableProperty] private string _exportStatsText = "";
    [ObservableProperty] private string _exportPhaseText = "";

    [ObservableProperty] private ExportResult? _lastExportResult;
    [ObservableProperty] private IReadOnlyList<string> _lastExportedFilePaths = Array.Empty<string>();
    [ObservableProperty] private bool _hasLastExportResult;
    [ObservableProperty] private string _lastExportTitleText = "✓ Экспорт завершён";
    [ObservableProperty] private string _lastExportSummaryText = "";
    [ObservableProperty] private string _copyButtonText = "Копировать файл (Ctrl+V)";
    public bool CanPreviewLastExport => LastExportResult is not null && File.Exists(LastExportResult.OutputPath);

    // Batch export queue
    public ObservableCollection<ExportQueueEntry> ExportQueue { get; } = [];
    public bool HasQueueItems => ExportQueue.Count > 0;
    public string QueueHeaderText => $"Очередь экспорта ({ExportQueue.Count})";

    public MainWindowViewModel()
    {
        _settings = _settingsService.Load();
        FfmpegLocator.SetCustomPaths(_settings.CustomFfmpegPath, _settings.CustomFfprobePath, _settings.CustomLibMpvPath);

        _exporter = new VideoExporter(_probeService, _hwCapsService);
        _composeService = new VideoComposeService(_probeService, _hwCapsService);
        _outputDirectory = string.IsNullOrWhiteSpace(_settings.OutputDirectory)
            ? RecentClipsService.GetDefaultOutputFolder()
            : _settings.OutputDirectory;
        _loopRangeEnabled = _settings.LoopRangeEnabled;
        _volume = _settings.Volume;
        _selectedSortOrder = SortOrderOptions.FirstOrDefault(o => o.Order == _settings.RecentSortOrder) ?? SortOrderOptions[0];

        _selectedContainerOption = ContainerOptions[0];
        _selectedVideoCodecOption = VideoCodecOptions[0];
        _selectedAudioCodecOption = AudioCodecOptions[0];
        _selectedResolutionPresetOption = ResolutionPresetOptions[0];
        _selectedFitModeOption = FitModeOptions[0];
        _selectedTargetFpsOption = TargetFpsOptions[0];
        _selectedHdrModeOption = HdrModeOptions[0];
        _selectedStemFormatOption = StemFormatOptions[0];

        RebuildFolderFilterOptions();

        ExportQueue.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasQueueItems));
            OnPropertyChanged(nameof(QueueHeaderText));
        };

        _foldersWatcher.FoldersChanged += () => Dispatcher.UIThread.Post(() =>
        {
            _ = RefreshRecentClipsAsync();
        });
        _foldersWatcher.UpdateFolders(_settings.WatchedFolders, _settings.AutoRefreshFolders);

        RefreshToolStatusSummary();
        WirePlayerEvents();
    }

    public void ApplySettings(AppSettings updatedSettings, bool persist = true)
    {
        var prevLibMpv = _settings.CustomLibMpvPath;
        _settings = updatedSettings.Clone();
        if (persist)
        {
            try { _settingsService.Save(_settings); }
            catch (Exception ex)
            {
                AppLogger.Error("Settings", "Failed to save settings.", ex);
                ErrorDialogRequested?.Invoke("Ошибка сохранения настроек", ex.Message, ex);
            }
        }

        FfmpegLocator.SetCustomPaths(_settings.CustomFfmpegPath, _settings.CustomFfprobePath, _settings.CustomLibMpvPath);
        OutputDirectory = _settings.OutputDirectory;
        LoopRangeEnabled = _settings.LoopRangeEnabled;
        RebuildFolderFilterOptions();
        _foldersWatcher.UpdateFolders(_settings.WatchedFolders, _settings.AutoRefreshFolders);

        RefreshToolStatusSummary();
        _ = DetectHardwareAsync(forceRefresh: true);
        _ = RefreshRecentClipsAsync();

        var libMpvChanged = !string.Equals(prevLibMpv?.Trim(), _settings.CustomLibMpvPath?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (libMpvChanged && Player.IsInitialized)
        {
            StatusMessage = "Настройки сохранены. Для применения нового пути libmpv-2.dll перезапустите Clip Cutter.";
        }
    }

    public void AddQuickWatchedFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath.Trim()));
        var updated = _settings.Clone();
        if (!updated.WatchedFolders.Any(f => f.Path.Equals(norm, StringComparison.OrdinalIgnoreCase)))
        {
            updated.WatchedFolders.Add(new WatchedFolderConfig
            {
                Path = norm,
                IncludeSubfolders = true,
                IsEnabled = true
            });
            ApplySettings(updated, persist: true);
            StatusMessage = $"Добавлена активная папка: {norm}";
        }
        else
        {
            StatusMessage = $"Папка уже в списке активных: {norm}";
        }
    }

    private void RebuildFolderFilterOptions()
    {
        var previousPath = SelectedFolderFilter?.Path ?? string.Empty;
        FolderFilterOptions.Clear();
        FolderFilterOptions.Add(new FolderFilterOption(string.Empty, "Все папки"));
        foreach (var f in _settings.WatchedFolders.Where(x => x.IsEnabled))
        {
            FolderFilterOptions.Add(new FolderFilterOption(f.Path, f.DisplayLabel));
        }

        SelectedFolderFilter = FolderFilterOptions.FirstOrDefault(o =>
            o.Path.Equals(previousPath, StringComparison.OrdinalIgnoreCase)) ?? FolderFilterOptions[0];
    }

    public void RefreshToolStatusSummary()
    {
        var tools = FfmpegLocator.Locate();
        IsFfmpegMissingBannerVisible = !tools.HasFfmpegPair;
        IsLibMpvMissingBannerVisible = !tools.HasLibMpv;
        var hw = HardwareCapabilitiesService.Cached?.SummaryText ?? "проверка GPU...";
        ToolStatusSummary = $"FFmpeg: {(tools.HasFfmpegPair ? "OK" : "НЕ НАЙДЕН")} · libmpv: {(tools.HasLibMpv ? "OK" : "НЕ НАЙДЕН")} · {hw}";
    }

    public async Task CheckForUpdatesOnStartupAsync(CancellationToken ct = default)
    {
        if (!_settings.CheckForUpdatesOnStartup)
            return;

        try
        {
            var result = await _updateService.CheckAsync(
                skippedVersion: _settings.SkippedUpdateVersion,
                manualCheck: false,
                includePrereleases: _settings.IncludePrereleaseUpdates,
                ct: ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return;

            if (result.Status == UpdateCheckStatus.UpdateAvailable && !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _availableUpdate = result;
                    UpdateAvailableVersion = result.LatestVersion;
                    UpdateReleaseUrl = result.ReleaseUrl;
                    CanInstallUpdateInApp = result.CanDownloadInstaller;
                    UpdateReleaseNotesTooltip = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                        ? "Открыть страницу релиза GitHub"
                        : result.ReleaseNotes;
                    var preTag = result.IsPrerelease ? " (предрелиз)" : "";
                    UpdateBannerText = $"Доступно обновление Clip Cutter {result.LatestVersion}{preTag} (установлена {result.CurrentVersion})";
                    IsUpdateBannerVisible = true;
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Window closed during background check
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Updates", $"Background startup update check failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task InstallUpdateNowAsync()
    {
        if (IsDownloadingUpdate || _availableUpdate is null || !_availableUpdate.CanDownloadInstaller)
            return;

        _updateDownloadCts?.Cancel();
        _updateDownloadCts?.Dispose();
        _updateDownloadCts = new CancellationTokenSource();
        var ct = _updateDownloadCts.Token;

        IsDownloadingUpdate = true;
        UpdateDownloadPercent = 0;
        var originalBanner = UpdateBannerText;

        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                UpdateDownloadPercent = p.Percent;
                UpdateBannerText = p.Message;
            }));

            var dl = await _updateService.DownloadVerifiedInstallerAsync(_availableUpdate, progress, ct: ct);
            if (dl.Success && !string.IsNullOrWhiteSpace(dl.InstallerPath))
            {
                var launch = WindowsShellHelper.LaunchUpdateInstaller(dl.InstallerPath);
                if (launch.Success)
                {
                    StatusMessage = "Установщик обновления запущен. Clip Cutter перезапустится автоматически...";
                    AppShutdownRequested?.Invoke();
                    return;
                }

                UpdateBannerText = launch.ErrorMessage ?? "Не удалось запустить установщик обновления.";
                StatusMessage = UpdateBannerText;
            }
            else if (dl.WasCancelled)
            {
                UpdateBannerText = originalBanner;
                StatusMessage = "Загрузка обновления отменена.";
            }
            else
            {
                UpdateBannerText = dl.Message;
                StatusMessage = dl.Message;
            }
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    [RelayCommand]
    private void CancelUpdateDownload()
    {
        _updateDownloadCts?.Cancel();
    }

    [RelayCommand]
    private async Task InstallLibMpvFromBannerAsync()
    {
        if (IsInstallingLibMpv) return;
        IsInstallingLibMpv = true;
        LibMpvInstallPercent = 0;

        try
        {
            var progress = new Progress<LibMpvInstallProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                LibMpvInstallPercent = p.Percent;
                LibMpvBannerText = p.Message;
            }));

            var res = await FfmpegLocator.InstallLibMpvAsync(progress);
            if (res.Success)
            {
                RefreshToolStatusSummary();
                StatusMessage = res.Message;
            }
            else
            {
                LibMpvBannerText = res.Message;
                StatusMessage = res.Message;
            }
        }
        finally
        {
            IsInstallingLibMpv = false;
        }
    }

    [RelayCommand]
    private void OpenUpdateRelease()
    {
        if (string.IsNullOrWhiteSpace(UpdateReleaseUrl)) return;
        var res = WindowsShellHelper.OpenExternalUrl(UpdateReleaseUrl);
        if (!res.Success)
            StatusMessage = res.ErrorMessage ?? "Не удалось открыть страницу релиза.";
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        IsUpdateBannerVisible = false;
    }

    [RelayCommand]
    private void SkipUpdateVersion()
    {
        if (!string.IsNullOrWhiteSpace(UpdateAvailableVersion))
        {
            _settings.SkippedUpdateVersion = UpdateAvailableVersion;
            try { _settingsService.Save(_settings); }
            catch (Exception ex) { AppLogger.Debug("Updates", $"Failed to save skipped version: {ex.Message}"); }
            StatusMessage = $"Уведомление о версии {UpdateAvailableVersion} скрыто.";
        }
        IsUpdateBannerVisible = false;
    }

    public async Task InitializeAsync()
    {
        var recentTask = RefreshRecentClipsAsync();
        var hwTask = DetectHardwareAsync();

        await Task.WhenAll(recentTask, hwTask);

        if (!string.IsNullOrWhiteSpace(Program.StartupFilePath) && File.Exists(Program.StartupFilePath))
        {
            await LoadVideoAsync(Program.StartupFilePath);
        }
    }

    public async Task DetectHardwareAsync(bool forceRefresh = false)
    {
        try
        {
            var caps = await _hwCapsService.DetectAsync(forceRefresh);
            Dispatcher.UIThread.Post(() =>
            {
                HardwareCapabilities = caps;
                RefreshToolStatusSummary();
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainViewModel", "Hardware capability detection failed.", ex);
        }
    }

    private void WirePlayerEvents()
    {
        Player.TimePosChanged += pos => Dispatcher.UIThread.Post(() =>
        {
            CurrentSec = pos;
            CurrentTimeText = Timecode.Format(pos, includeFraction: true);

            // Seamlessly skip over cut-out interior ranges during live preview playback
            if (!IsPaused && CutRanges.Count > 0)
            {
                var now = Environment.TickCount64;
                if (now - _lastCutSkipTicks > 180)
                {
                    foreach (var cut in CutRanges)
                    {
                        if (pos >= cut.StartSec - 0.02 && pos < cut.EndSec - 0.02)
                        {
                            _lastCutSkipTicks = now;
                            Player.Seek(cut.EndSec, exact: true);
                            break;
                        }
                    }
                }
            }
        });

        Player.DurationChanged += dur => Dispatcher.UIThread.Post(() =>
        {
            if (DurationSec <= 0.01 && dur > 0)
            {
                DurationSec = dur;
                DurationText = Timecode.Format(dur);
                if (OutSec <= 0.01) OutSec = dur;
            }
        });

        Player.PauseChanged += paused => Dispatcher.UIThread.Post(() =>
        {
            IsPaused = paused;
            OnPropertyChanged(nameof(PlayPauseLabel));
        });

        Player.MuteChanged += muted => Dispatcher.UIThread.Post(() =>
        {
            IsMuted = muted;
            OnPropertyChanged(nameof(MuteLabel));
        });

        Player.FileLoaded += () => Dispatcher.UIThread.Post(() =>
        {
            ApplyAudioPreviewToPlayer();
            RefreshBlurPreview();
        });

        Player.ErrorOccurred += err => Dispatcher.UIThread.Post(() =>
        {
            StatusMessage = $"Ошибка плеера: {err}";
        });
    }

    public async Task LoadVideoAsync(string filePath, bool allowRecoveryRetry = true)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            StatusMessage = $"Файл не найден: {filePath}";
            return;
        }

        _loadAssetsCts?.Cancel();
        _loadAssetsCts?.Dispose();
        _loadAssetsCts = new CancellationTokenSource();
        var ct = _loadAssetsCts.Token;

        IsLoadingMedia = true;
        HasLastExportResult = false;
        _userEditedFileName = false;
        StatusMessage = $"Открытие {Path.GetFileName(filePath)}...";
        NotifyTimelineCommandStates();

        var retryAfterRecovery = false;
        try
        {
            // 1. Probe metadata FIRST so CurrentVideo and Player never diverge on corrupt/cancelled loads
            var info = await _probeService.ProbeAsync(filePath, ct);
            if (ct.IsCancellationRequested) return;

            // 2. Switch model and player together atomically
            CurrentVideo = info;
            HasVideo = true;
            DurationSec = info.DurationSec;
            SourceFps = info.Video.Fps > 1 ? info.Video.Fps : 30.0;
            CurrentSec = 0;
            InSec = 0;
            OutSec = info.DurationSec;
            CutRanges = Array.Empty<TimeRange>();
            BlurRegions = [];
            _undoStack.Clear();
            _redoStack.Clear();
            _lastSplicePointSec = 0;
            TimelineZoom = 1.0;
            TimelineScrollSec = 0;
            WaveformPeaks = null;
            FilmstripPaths = null;
            _extPreviewCts?.Cancel();
            _trackWaveformCache.Clear();
            _externalPreviewWavPaths.Clear();
            _audioDragSnapshotPushed = false;

            var initialLayers = info.AudioTracks
                .Select(tr => AudioTrackLayer.FromSourceTrack(tr, info.DurationSec))
                .ToArray();
            AudioTrackLayers = initialLayers;
            SelectedAudioTrackId = initialLayers.Length > 0 ? initialLayers[0].Id : null;

            Player.LoadFile(filePath, autoPlay: false);

            DurationText = Timecode.Format(info.DurationSec);
            CurrentTimeText = Timecode.Format(0, includeFraction: true);
            RebuildAudioUiState(refreshPlayerPreview: false);
            UpdateRangeTextsAndEstimate();

            WindowTitle = $"{info.FileName} — Clip Cutter";
            var vfrTag = info.Video.IsVfr ? " VFR" : "";
            var hdrTag = info.Video.IsHdr ? " HDR" : info.Video.Is10Bit ? " 10-bit" : "";
            var rotTag = info.Video.Rotation != 0 ? $" ↻{info.Video.Rotation}°" : "";
            var mismatchTag = info.HasStreamDurationMismatch ? " · ⚠ разная длина дорожек" : "";
            VideoSpecsBadge = $"{info.Video.DisplayWidth}×{info.Video.DisplayHeight} · {info.Video.Fps:0.#} fps{vfrTag} · {info.Video.Codec.ToUpperInvariant()}{hdrTag}{rotTag} · {info.SizeMB:0.#} МБ · {info.AudioTracks.Count} ауд.{mismatchTag}";
            _updatingAspectDims = true;
            CustomWidth = FormatCompatibility.EnsureEven(info.Video.DisplayWidth);
            CustomHeight = FormatCompatibility.EnsureEven(info.Video.DisplayHeight);
            _updatingAspectDims = false;
            OnPropertyChanged(nameof(IsCurrentVideoHdrOr10Bit));
            OnPropertyChanged(nameof(OutputExtensionDisplay));
            OnPropertyChanged(nameof(OutputFileNameLabel));
            ValidateFormatCompatibility();

            if (info.AudioTracks.Count == 0)
                SelectedAudioMode = AudioExportMode.Mute;
            else if (SelectedAudioMode == AudioExportMode.Mute)
                SelectedAudioMode = AudioExportMode.MixAll;

            RebuildAudioUiState(refreshPlayerPreview: true);
            SyncLoopToPlayer();
            UpdateAutoFileName();
            StatusMessage = $"Открыт: {info.FileName}";
            IsLoadingMedia = false;
            NotifyTimelineCommandStates();

            // 3. Background per-track waveforms & filmstrip generation
            IsLoadingTimelineAssets = true;
            var waveTask = LoadWaveformAsync(info, ct);
            var stripTask = LoadFilmstripAsync(info, ct);
            await Task.WhenAll(waveTask, stripTask);
        }
        catch (OperationCanceledException)
        {
            // Another file was opened
        }
        catch (FfmpegMissingException missingEx)
        {
            AppLogger.Warn("MainViewModel", $"FFmpeg missing while opening '{filePath}': {missingEx.Message}");
            RefreshToolStatusSummary();
            StatusMessage = "Компонент FFmpeg не найден. Установите его в один клик.";
            if (allowRecoveryRetry && FfmpegRecoveryRequested is not null)
            {
                retryAfterRecovery = await FfmpegRecoveryRequested.Invoke(missingEx);
            }
            else
            {
                ErrorDialogRequested?.Invoke("Требуется компонент FFmpeg", missingEx.Message, missingEx);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MainViewModel", $"Failed to open video '{filePath}'.", ex);
            StatusMessage = $"Ошибка открытия: {ex.Message}";
            ErrorDialogRequested?.Invoke("Не удалось открыть видео", ex.Message, ex);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsLoadingMedia = false;
                IsLoadingTimelineAssets = false;
                NotifyTimelineCommandStates();
            }
        }

        if (retryAfterRecovery)
        {
            await LoadVideoAsync(filePath, allowRecoveryRetry: false);
        }
    }

    private static string GetWaveformCacheKey(AudioTrackLayer layer) =>
        layer.IsExternal
            ? $"ext:{layer.ExternalFilePath}"
            : $"src:{layer.SourceAudioIndex}";

    private async Task LoadWaveformAsync(VideoInfo info, CancellationToken ct)
    {
        try
        {
            if (info.AudioTracks.Count == 0)
                return;

            var perTrack = await _waveformService.ExtractPerTrackAsync(info, buckets: 600, ct: ct);
            if (ct.IsCancellationRequested)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (CurrentVideo != info) return;
                for (var i = 0; i < perTrack.Count; i++)
                    _trackWaveformCache[$"src:{i}"] = perTrack[i];

                WaveformPeaks = perTrack.Count > 0 ? perTrack[0] : null;
                RebuildTimelineAudioLanes();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("MainViewModel", $"Waveform generation failed for '{info.FileName}'.", ex);
        }
    }

    private async Task LoadFilmstripAsync(VideoInfo info, CancellationToken ct)
    {
        try
        {
            var res = await _filmstripService.ExtractAsync(info, count: 24, height: 72, ct: ct);
            if (!ct.IsCancellationRequested)
                Dispatcher.UIThread.Post(() => FilmstripPaths = res.FramePaths);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("MainViewModel", $"Filmstrip generation failed for '{info.FileName}'.", ex);
        }
    }

    private void RebuildTimelineAudioLanes()
    {
        if (AudioTrackLayers.Count == 0)
        {
            TimelineAudioLanes = Array.Empty<TimelineAudioLane>();
            return;
        }

        var lanes = new TimelineAudioLane[AudioTrackLayers.Count];
        for (var i = 0; i < AudioTrackLayers.Count; i++)
        {
            var layer = AudioTrackLayers[i];
            _trackWaveformCache.TryGetValue(GetWaveformCacheKey(layer), out var peaks);
            lanes[i] = new TimelineAudioLane(layer, peaks);
        }
        TimelineAudioLanes = lanes;
    }

    private void RebuildAudioUiState(bool refreshPlayerPreview = true)
    {
        RebuildTimelineAudioLanes();

        AudioTrackRows.Clear();
        var dur = CurrentVideo?.DurationSec ?? DurationSec;
        var anySolo = AudioTrackLayers.Any(l => l.IsSolo && !l.IsMuted);
        foreach (var layer in AudioTrackLayers)
        {
            var isSel = SelectedAudioTrackId.HasValue && SelectedAudioTrackId.Value == layer.Id;
            var isAudible = SelectedAudioMode != AudioExportMode.Mute && !layer.IsMuted && (!anySolo || layer.IsSolo);
            AudioTrackRows.Add(new AudioTrackRowViewModel(this, layer, isSel, isAudible, dur));
        }

        if (HasAudioFilterEdits && !OptimizeSize && UseStreamCopy)
        {
            UseStreamCopy = false;
        }
        if (HasAudioFilterEdits && SelectedVideoCodecOption?.Value == OutputVideoCodec.StreamCopy)
        {
            SelectedVideoCodecOption = VideoCodecOptions[0];
        }
        if (HasTimelineAudioEdits && SelectedVideoCodecOption?.Value == OutputVideoCodec.HybridCopyVideoMixAudio)
        {
            SelectedVideoCodecOption = VideoCodecOptions[0];
        }

        OnPropertyChanged(nameof(HasMultipleAudioTracks));
        OnPropertyChanged(nameof(HasAnyAudioTracks));
        OnPropertyChanged(nameof(ActiveAudioTrackCount));
        OnPropertyChanged(nameof(CanIncludeStemMix));
        OnPropertyChanged(nameof(CanExportAudioStems));
        OnPropertyChanged(nameof(HasEmptySelectedAudioWarning));
        OnPropertyChanged(nameof(HasAudioFilterEdits));
        OnPropertyChanged(nameof(HasTimelineAudioEdits));
        OnPropertyChanged(nameof(CanUseStreamCopy));
        NotifySelectedTrackProperties();

        if (refreshPlayerPreview)
            ApplyAudioPreviewToPlayer();
    }

    private void NotifySelectedTrackProperties()
    {
        OnPropertyChanged(nameof(SelectedAudioTrack));
        OnPropertyChanged(nameof(HasSelectedAudioTrack));
        OnPropertyChanged(nameof(SelectedAudioTrackTitle));
        OnPropertyChanged(nameof(SelectedTrackResetLabel));
        OnPropertyChanged(nameof(SelectedTrackVolumePercent));
        OnPropertyChanged(nameof(SelectedTrackVolumeText));
        OnPropertyChanged(nameof(SelectedTrackHasSmoothFade));
        OnPropertyChanged(nameof(SelectedTrackRangeSummary));
    }

    private void ApplyAudioPreviewToPlayer(bool throttle = false)
    {
        if (CurrentVideo is null) return;

        if (throttle)
        {
            var now = Environment.TickCount64;
            var elapsed = now - _lastMpvPreviewApplyTicks;
            if (elapsed < 60)
            {
                _throttledPreviewCts?.Cancel();
                _throttledPreviewCts?.Dispose();
                var cts = new CancellationTokenSource();
                _throttledPreviewCts = cts;
                var delayMs = (int)Math.Clamp(65 - elapsed, 15, 65);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(delayMs, cts.Token);
                        if (!cts.IsCancellationRequested)
                            Dispatcher.UIThread.Post(() => ApplyAudioPreviewToPlayer(throttle: false));
                    }
                    catch (OperationCanceledException) { }
                });
                return;
            }
        }

        _throttledPreviewCts?.Cancel();
        _lastMpvPreviewApplyTicks = Environment.TickCount64;
        Player.ConfigureAudioTracksPreview(
            sourceTrackCount: CurrentVideo.AudioTracks.Count,
            mode: SelectedAudioMode,
            videoDurationSec: CurrentVideo.DurationSec,
            tracks: AudioTrackLayers,
            externalPreviewWavPaths: _externalPreviewWavPaths,
            previewInSec: InSec,
            previewOutSec: OutSec);
    }

    private async Task RefreshExternalAudioPreviewsAsync()
    {
        if (CurrentVideo is not { } video) return;

        var extTracks = AudioTrackLayers.Where(t => t.IsExternal && !string.IsNullOrWhiteSpace(t.ExternalFilePath)).ToList();
        if (extTracks.Count == 0)
        {
            _externalPreviewWavPaths.Clear();
            ApplyAudioPreviewToPlayer();
            return;
        }

        _extPreviewCts?.Cancel();
        _extPreviewCts?.Dispose();
        _extPreviewCts = new CancellationTokenSource();
        var ct = _extPreviewCts.Token;

        try
        {
            var activeIds = new HashSet<Guid>(extTracks.Select(t => t.Id));
            foreach (var staleId in _externalPreviewWavPaths.Keys.Where(id => !activeIds.Contains(id)).ToList())
                _externalPreviewWavPaths.Remove(staleId);

            foreach (var tr in extTracks)
            {
                ct.ThrowIfCancellationRequested();
                var wavPath = await _audioPreviewCache.EnsureAlignedPreviewWavAsync(tr, video.DurationSec, ct);
                if (ct.IsCancellationRequested || CurrentVideo != video)
                    return;
                _externalPreviewWavPaths[tr.Id] = wavPath;
            }

            ApplyAudioPreviewToPlayer();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("AudioPreview", $"External preview WAV sync warning: {ex.Message}");
        }
    }

    // Multi-track Audio Interactive Methods & Commands
    public void SelectAudioTrack(Guid? trackId)
    {
        SelectedAudioTrackId = trackId;
        RebuildAudioUiState(refreshPlayerPreview: false);
    }

    public void ToggleTrackMute(Guid trackId)
    {
        var idx = FindTrackIndex(trackId);
        if (idx < 0) return;

        PushUndoSnapshot();
        var cur = AudioTrackLayers[idx];
        var nextMuted = !cur.IsMuted;
        UpdateLayerAt(idx, cur with { IsMuted = nextMuted, IsSolo = nextMuted ? false : cur.IsSolo });
        if (!nextMuted && SelectedAudioMode == AudioExportMode.Mute)
            SelectedAudioMode = AudioExportMode.MixAll;

        StatusMessage = nextMuted
            ? $"Дорожка «{cur.Title}» выключена (Mute)."
            : $"Дорожка «{cur.Title}» включена.";
    }

    public void ToggleTrackSolo(Guid trackId)
    {
        var idx = FindTrackIndex(trackId);
        if (idx < 0) return;

        PushUndoSnapshot();
        var cur = AudioTrackLayers[idx];
        var nextSolo = !cur.IsSolo;
        UpdateLayerAt(idx, cur with { IsSolo = nextSolo, IsMuted = nextSolo ? false : cur.IsMuted });
        if (nextSolo && SelectedAudioMode == AudioExportMode.Mute)
            SelectedAudioMode = AudioExportMode.MixAll;

        StatusMessage = nextSolo
            ? $"Режим Solo: звучит только «{cur.Title}»."
            : $"Режим Solo выключен для «{cur.Title}».";
    }

    private void PushCoalescedVolumeUndoSnapshot(Guid trackId)
    {
        var now = Environment.TickCount64;
        if (_lastVolumeUndoTrackId != trackId || now - _lastVolumeUndoTicks > 800)
        {
            PushUndoSnapshot();
        }
        _lastVolumeUndoTrackId = trackId;
        _lastVolumeUndoTicks = now;
    }

    public void AdjustTrackVolumeDelta(Guid trackId, double delta)
    {
        var idx = FindTrackIndex(trackId);
        if (idx < 0) return;

        var cur = AudioTrackLayers[idx];
        var nextVol = Math.Round(Math.Clamp(cur.Volume + delta, 0.0, 2.0), 2);
        if (Math.Abs(nextVol - cur.Volume) < 0.001) return;

        PushCoalescedVolumeUndoSnapshot(trackId);
        SelectedAudioTrackId = trackId;
        UpdateLayerAt(idx, cur with { Volume = nextVol }, throttlePlayerPreview: true);
        StatusMessage = $"Громкость «{cur.Title}»: {(int)Math.Round(nextVol * 100)}%";
    }

    private void SetSelectedTrackVolumePercent(int percent)
    {
        if (!SelectedAudioTrackId.HasValue) return;
        var idx = FindTrackIndex(SelectedAudioTrackId.Value);
        if (idx < 0) return;

        var cur = AudioTrackLayers[idx];
        var nextVol = Math.Round(Math.Clamp(percent / 100.0, 0.0, 2.0), 2);
        if (Math.Abs(nextVol - cur.Volume) < 0.002) return;

        PushCoalescedVolumeUndoSnapshot(cur.Id);
        UpdateLayerAt(idx, cur with { Volume = nextVol }, throttlePlayerPreview: true);
    }

    private void SetSelectedTrackSmoothFade(bool enabled)
    {
        if (!SelectedAudioTrackId.HasValue) return;
        var idx = FindTrackIndex(SelectedAudioTrackId.Value);
        if (idx < 0) return;

        var cur = AudioTrackLayers[idx];
        var curEnabled = cur.FadeInSec >= 0.1 || cur.FadeOutSec >= 0.1;
        if (curEnabled == enabled) return;

        PushUndoSnapshot();
        var fadeSec = enabled ? 0.35 : 0.0;
        UpdateLayerAt(idx, cur with { FadeInSec = fadeSec, FadeOutSec = fadeSec });
        StatusMessage = enabled
            ? $"Включено плавное нарастание/затухание (0.35 с) на «{cur.Title}»."
            : $"Плавное затухание отключено на «{cur.Title}».";
    }

    public void HandleTrackTimingChanged(
        Guid trackId,
        double newSourceStart,
        double newSourceEnd,
        double newTimelineStart,
        bool isFinal)
    {
        var idx = FindTrackIndex(trackId);
        if (idx < 0) return;

        if (!_audioDragSnapshotPushed)
        {
            PushUndoSnapshot();
            _audioDragSnapshotPushed = true;
        }

        var cur = AudioTrackLayers[idx];
        var updated = cur with
        {
            SourceStartSec = Math.Round(newSourceStart, 3),
            SourceEndSec = Math.Round(newSourceEnd, 3),
            TimelineStartSec = cur.IsExternal ? Math.Round(newTimelineStart, 3) : 0
        };

        UpdateLayerAt(idx, updated, refreshExternalPreview: isFinal);

        if (isFinal)
        {
            _audioDragSnapshotPushed = false;
            StatusMessage = updated.IsExternal
                ? $"Позиция «{updated.Title}»: {Timecode.Format(updated.ActiveWindowStartSec, true)} → {Timecode.Format(updated.ActiveWindowEndSec, true)}"
                : $"Границы звука «{updated.Title}»: {Timecode.Format(updated.SourceStartSec, true)} → {Timecode.Format(updated.SourceEndSec, true)}";
        }
    }

    public void AddMuteRangeToTrack(Guid trackId, double startSec, double endSec)
    {
        if (CurrentVideo is null) return;
        var idx = FindTrackIndex(trackId);
        if (idx < 0) return;

        var cur = AudioTrackLayers[idx];
        var maxTl = Math.Max(CurrentVideo.DurationSec, cur.ActiveWindowEndSec);
        var updated = cur.WithMutedRangeAdded(startSec, endSec, maxTl);
        if (updated.Equals(cur)) return;

        PushUndoSnapshot();
        SelectedAudioTrackId = trackId;
        UpdateLayerAt(idx, updated);
        StatusMessage = $"Заглушён звук {Timecode.Format(startSec, true)} → {Timecode.Format(endSec, true)} на «{cur.Title}» (ПКМ по заглушке — вернуть).";
    }

    public void RemoveMuteRangeFromTrackAt(Guid trackId, double timeSec)
    {
        var idx = FindTrackIndex(trackId);
        if (idx < 0) return;

        var cur = AudioTrackLayers[idx];
        var updated = cur.WithMutedRangeRemovedAt(timeSec);
        if (updated.Equals(cur)) return;

        PushUndoSnapshot();
        UpdateLayerAt(idx, updated);
        StatusMessage = $"Восстановлен звук в точке {Timecode.Format(timeSec, true)} на «{cur.Title}».";
    }

    public void RemoveOrResetAudioTrack(Guid trackId)
    {
        if (CurrentVideo is null) return;
        var idx = FindTrackIndex(trackId);
        if (idx < 0) return;

        var cur = AudioTrackLayers[idx];
        PushUndoSnapshot();

        if (cur.IsExternal)
        {
            var next = AudioTrackLayers.Where(t => t.Id != trackId).ToArray();
            _externalPreviewWavPaths.Remove(trackId);
            AudioTrackLayers = next;
            if (SelectedAudioTrackId == trackId)
                SelectedAudioTrackId = next.FirstOrDefault()?.Id;

            if (next.Length == 0)
                SelectedAudioMode = AudioExportMode.Mute;

            RebuildAudioUiState(refreshPlayerPreview: true);
            UpdateRangeTextsAndEstimate();
            StatusMessage = $"Удалена дорожка «{cur.Title}».";
        }
        else
        {
            var reset = cur.WithResetEdits(CurrentVideo.DurationSec);
            UpdateLayerAt(idx, reset);
            StatusMessage = $"Сброшены правки дорожки «{cur.Title}».";
        }
    }

    [RelayCommand]
    private void MuteSelectionOnTrack()
    {
        if (CurrentVideo is null || SelectedAudioTrack is not { } tr) return;
        if (OutSec - InSec < TimelineRangeMath.MinSegmentSec)
        {
            StatusMessage = "Выделите диапазон [In..Out] или протяните Shift+ЛКМ / ПКМ по аудиодорожке.";
            return;
        }
        AddMuteRangeToTrack(tr.Id, InSec, OutSec);
    }

    [RelayCommand]
    private void KeepSelectionOnTrack()
    {
        if (CurrentVideo is null || SelectedAudioTrack is not { } tr) return;
        var idx = FindTrackIndex(tr.Id);
        if (idx < 0) return;

        var updated = tr.WithOnlyWindowKept(InSec, OutSec, CurrentVideo.DurationSec);
        if (updated.Equals(tr)) return;

        PushUndoSnapshot();
        UpdateLayerAt(idx, updated, refreshExternalPreview: tr.IsExternal);
        StatusMessage = $"На «{tr.Title}» оставлен звук только в {Timecode.Format(InSec, true)} → {Timecode.Format(OutSec, true)}.";
    }

    [RelayCommand]
    private void TrimTrackStartAtPlayhead()
    {
        if (CurrentVideo is null || SelectedAudioTrack is not { } tr) return;
        var idx = FindTrackIndex(tr.Id);
        if (idx < 0) return;

        var pos = CurrentSec;
        AudioTrackLayer updated;
        if (!tr.IsExternal)
        {
            if (pos >= tr.SourceEndSec - TimelineRangeMath.MinSegmentSec)
            {
                StatusMessage = "Ползунок правее конца этой аудиодорожки.";
                return;
            }
            updated = tr with { SourceStartSec = Math.Max(0, Math.Round(pos, 3)) };
        }
        else
        {
            var endOnTl = tr.ActiveWindowEndSec;
            if (pos >= endOnTl - TimelineRangeMath.MinSegmentSec)
            {
                updated = tr with { TimelineStartSec = Math.Max(0, Math.Round(pos, 3)) };
            }
            else if (pos > tr.TimelineStartSec)
            {
                var delta = pos - tr.TimelineStartSec;
                updated = tr with
                {
                    SourceStartSec = Math.Round(Math.Min(tr.SourceEndSec - TimelineRangeMath.MinSegmentSec, tr.SourceStartSec + delta), 3),
                    TimelineStartSec = Math.Round(pos, 3)
                };
            }
            else
            {
                updated = tr with { TimelineStartSec = Math.Max(0, Math.Round(pos, 3)) };
            }
        }

        if (updated.Equals(tr)) return;
        PushUndoSnapshot();
        UpdateLayerAt(idx, updated, refreshExternalPreview: tr.IsExternal);
        StatusMessage = $"Начало звука «{tr.Title}» установлено на {Timecode.Format(pos, true)}.";
    }

    [RelayCommand]
    private void TrimTrackEndAtPlayhead()
    {
        if (CurrentVideo is null || SelectedAudioTrack is not { } tr) return;
        var idx = FindTrackIndex(tr.Id);
        if (idx < 0) return;

        var pos = CurrentSec;
        AudioTrackLayer updated;
        if (!tr.IsExternal)
        {
            if (pos <= tr.SourceStartSec + TimelineRangeMath.MinSegmentSec)
            {
                StatusMessage = "Ползунок левее начала этой аудиодорожки.";
                return;
            }
            updated = tr with { SourceEndSec = Math.Min(CurrentVideo.DurationSec, Math.Round(pos, 3)) };
        }
        else
        {
            if (pos <= tr.TimelineStartSec + TimelineRangeMath.MinSegmentSec)
            {
                StatusMessage = "Ползунок левее начала внешнего звука.";
                return;
            }
            var desiredDur = Math.Min(tr.ExternalSourceDurationSec - tr.SourceStartSec, pos - tr.TimelineStartSec);
            if (desiredDur < TimelineRangeMath.MinSegmentSec) return;
            updated = tr with { SourceEndSec = Math.Round(tr.SourceStartSec + desiredDur, 3) };
        }

        if (updated.Equals(tr)) return;
        PushUndoSnapshot();
        UpdateLayerAt(idx, updated, refreshExternalPreview: tr.IsExternal);
        StatusMessage = $"Конец звука «{tr.Title}» установлен на {Timecode.Format(pos, true)}.";
    }

    [RelayCommand]
    private void ResetOrRemoveSelectedTrack()
    {
        if (SelectedAudioTrack is { } tr)
            RemoveOrResetAudioTrack(tr.Id);
    }

    public async Task AddExternalAudioFilesAsync(IEnumerable<string> filePaths, bool allowRecoveryRetry = true)
    {
        if (CurrentVideo is not { } video)
        {
            StatusMessage = "Сначала откройте видеофайл, чтобы добавить к нему аудиодорожку.";
            return;
        }

        var list = filePaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();
        if (list.Count == 0) return;

        var addedLayers = new List<(AudioTrackLayer Layer, AudioFileInfo File)>();
        var placementSec = (CurrentSec > 0.05 && CurrentSec < video.DurationSec - 0.1)
            ? CurrentSec
            : InSec < video.DurationSec - 0.1 ? InSec : 0;

        foreach (var path in list)
        {
            try
            {
                var audioInfo = await _probeService.ProbeAudioAsync(path);
                if (CurrentVideo != video) return;
                var layer = AudioTrackLayer.FromExternalFile(audioInfo, placementSec, video.DurationSec);
                addedLayers.Add((layer, audioInfo));
            }
            catch (FfmpegMissingException missingEx)
            {
                RefreshToolStatusSummary();
                if (allowRecoveryRetry && FfmpegRecoveryRequested is not null && await FfmpegRecoveryRequested.Invoke(missingEx))
                {
                    await AddExternalAudioFilesAsync(list, allowRecoveryRetry: false);
                }
                return;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("AudioTracks", $"Failed to probe external audio '{path}'.", ex);
                StatusMessage = $"Не удалось подключить звук «{Path.GetFileName(path)}»: {ex.Message}";
            }
        }

        if (addedLayers.Count == 0 || CurrentVideo != video)
            return;

        PushUndoSnapshot();
        var next = AudioTrackLayers.ToList();
        foreach (var (layer, _) in addedLayers)
            next.Add(layer);

        AudioTrackLayers = next;
        SelectedAudioTrackId = addedLayers[^1].Layer.Id;
        if (SelectedAudioMode == AudioExportMode.Mute)
            SelectedAudioMode = AudioExportMode.MixAll;

        RebuildAudioUiState(refreshPlayerPreview: false);
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        StatusMessage = addedLayers.Count == 1
            ? $"Добавлена аудиодорожка «{addedLayers[0].File.FileName}» с позиции {Timecode.Format(placementSec, true)} (перетаскивайте по таймлайну)."
            : $"Добавлено внешних аудиодорожек: {addedLayers.Count}.";

        foreach (var (layer, audioFile) in addedLayers)
        {
            try
            {
                var wave = await _waveformService.ExtractFromAudioFileAsync(audioFile, buckets: 600);
                if (CurrentVideo == video)
                {
                    _trackWaveformCache[GetWaveformCacheKey(layer)] = wave.Peaks;
                    RebuildTimelineAudioLanes();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("AudioTracks", $"External waveform extraction warning: {ex.Message}");
            }
        }

        await RefreshExternalAudioPreviewsAsync();
    }

    private int FindTrackIndex(Guid trackId)
    {
        for (var i = 0; i < AudioTrackLayers.Count; i++)
        {
            if (AudioTrackLayers[i].Id == trackId)
                return i;
        }
        return -1;
    }

    private void UpdateLayerAt(int index, AudioTrackLayer updated, bool refreshExternalPreview = false, bool throttlePlayerPreview = false)
    {
        var copy = AudioTrackLayers.ToArray();
        copy[index] = updated;
        AudioTrackLayers = copy;
        RebuildAudioUiState(refreshPlayerPreview: false);
        if (!refreshExternalPreview)
            ApplyAudioPreviewToPlayer(throttle: throttlePlayerPreview);
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();

        if (refreshExternalPreview)
            _ = RefreshExternalAudioPreviewsAsync();
    }

    private void SyncLoopToPlayer()
    {
        Player.LoopRangeEnabled = LoopRangeEnabled;
        Player.LoopStartSec = InSec;
        Player.LoopEndSec = OutSec;
    }

    // Timeline callbacks
    public void HandleScrub(double sec, bool isFinal)
    {
        CurrentSec = sec;
        CurrentTimeText = Timecode.Format(sec, includeFraction: true);
        Player.Seek(sec, exact: true, throttleForScrub: !isFinal);
    }

    public void HandleInChanged(double newIn)
    {
        InSec = Math.Clamp(newIn, 0, Math.Max(0, OutSec - TimelineRangeMath.MinSegmentSec));
        SyncLoopToPlayer();
        if (AudioTrackLayers.Any(t => t.FadeInSec > 0.005 || t.FadeOutSec > 0.005))
            ApplyAudioPreviewToPlayer(throttle: true);
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
    }

    public void HandleOutChanged(double newOut)
    {
        OutSec = Math.Clamp(newOut, Math.Min(DurationSec, InSec + TimelineRangeMath.MinSegmentSec), DurationSec);
        SyncLoopToPlayer();
        if (AudioTrackLayers.Any(t => t.FadeInSec > 0.005 || t.FadeOutSec > 0.005))
            ApplyAudioPreviewToPlayer(throttle: true);
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
    }

    public void CommitInTimeText(string text)
    {
        if (CurrentVideo is null) return;
        // Preserve exact underlying double when user did not modify the formatted string
        if (string.Equals(text.Trim(), _lastFormattedInText, StringComparison.Ordinal))
            return;

        try
        {
            var sec = Timecode.ParseToSeconds(text);
            if (sec.HasValue)
            {
                PushUndoSnapshot();
                HandleInChanged(sec.Value);
                Player.Seek(InSec, exact: true);
            }
        }
        catch (FormatException)
        {
            StatusMessage = $"Некорректный формат времени In: «{text}» (пример: 01:23.5)";
            UpdateRangeTextsAndEstimate();
        }
    }

    public void CommitOutTimeText(string text)
    {
        if (CurrentVideo is null) return;
        if (string.Equals(text.Trim(), _lastFormattedOutText, StringComparison.Ordinal))
            return;

        try
        {
            var sec = Timecode.ParseToSeconds(text);
            if (sec.HasValue)
            {
                PushUndoSnapshot();
                HandleOutChanged(sec.Value);
                Player.Seek(OutSec, exact: true);
            }
        }
        catch (FormatException)
        {
            StatusMessage = $"Некорректный формат времени Out: «{text}» (пример: 02:45.0)";
            UpdateRangeTextsAndEstimate();
        }
    }

    private void PushUndoSnapshot()
    {
        _undoStack.Push(new TimelineSnapshot(InSec, OutSec, CutRanges.ToList(), BlurRegions, AudioTrackLayers.ToArray(), SelectedAudioTrackId));
        _redoStack.Clear();
        NotifyTimelineCommandStates();
    }

    private void NotifyTimelineCommandStates()
    {
        OnPropertyChanged(nameof(HasCutRanges));
        OnPropertyChanged(nameof(HasNonEmptySelection));
        OnPropertyChanged(nameof(CanUseStreamCopy));
        OnPropertyChanged(nameof(CanEditBlur));
        OnPropertyChanged(nameof(CanUndoTimeline));
        OnPropertyChanged(nameof(CanRedoTimeline));
        OnPropertyChanged(nameof(CanStartExport));
        OnPropertyChanged(nameof(CanExportAudioStems));
    }

    private IReadOnlyList<TimeRange> GetCurrentKeptSegments()
    {
        if (CurrentVideo is null) return Array.Empty<TimeRange>();
        return TimelineRangeMath.ComputeKeptSegments(CurrentVideo.DurationSec, InSec, OutSec, CutRanges);
    }

    [RelayCommand]
    private void KeepOnlySelection()
    {
        if (CurrentVideo is null || IsLoadingMedia || IsExporting) return;
        PushUndoSnapshot();
        // Keep strictly [InSec, OutSec] without interior cuts, accurate mode by default
        CutRanges = Array.Empty<TimeRange>();
        if (!OptimizeSize) UseStreamCopy = false;
        SyncLoopToPlayer();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
        StatusMessage = $"Оставлен фрагмент {Timecode.Format(InSec, true)} → {Timecode.Format(OutSec, true)} ({Timecode.Format(OutSec - InSec, true)}).";
    }

    [RelayCommand]
    private void CutSelectedRange()
    {
        if (CurrentVideo is null || IsLoadingMedia || IsExporting) return;

        var keepStart = 0.0;
        var keepEnd = CurrentVideo.DurationSec;
        var existingCuts = CutRanges;

        if (!TimelineRangeMath.TryRemoveRange(
                totalDuration: CurrentVideo.DurationSec,
                currentKeepStart: keepStart,
                currentKeepEnd: keepEnd,
                existingCuts: existingCuts,
                removeStart: InSec,
                removeEnd: OutSec,
                out var newKeepStart,
                out var newKeepEnd,
                out var newCuts,
                out var splicePoint,
                out var error))
        {
            StatusMessage = error ?? "Не удалось удалить выделенный фрагмент.";
            return;
        }

        PushUndoSnapshot();
        InSec = newKeepStart;
        OutSec = newKeepEnd;
        CutRanges = newCuts;
        _lastSplicePointSec = splicePoint;
        if (!OptimizeSize) UseStreamCopy = false; // Exact mode by default for cuts
        if (newCuts.Count > 0 && SelectedVideoCodecOption.Value is OutputVideoCodec.StreamCopy or OutputVideoCodec.HybridCopyVideoMixAudio)
            SelectedVideoCodecOption = VideoCodecOptions[0];

        SyncLoopToPlayer();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();

        var keptTotal = GetCurrentKeptSegments().Sum(s => s.DurationSec);
        StatusMessage = newCuts.Count > 0
            ? $"Вырезано {newCuts.Count} уч. · Было {Timecode.Format(CurrentVideo.DurationSec, true)} → станет {Timecode.Format(keptTotal, true)}. Нажмите «Стык ±1с» для проверки."
            : $"Удалён край ролика · Осталось {Timecode.Format(keptTotal, true)}.";
    }

    [RelayCommand]
    private void PreviewSplice()
    {
        if (CurrentVideo is null || !HasCutRanges) return;
        var targetCut = CutRanges.OrderBy(c => Math.Abs(c.StartSec - _lastSplicePointSec)).First();
        var previewStart = Math.Max(InSec, targetCut.StartSec - 1.0);
        _lastCutSkipTicks = 0;
        Player.Seek(previewStart, exact: true);
        Player.Play();
        StatusMessage = $"Предпросмотр стыка {Timecode.Format(targetCut.StartSec, true)} → {Timecode.Format(targetCut.EndSec, true)} (±1 с)";
    }

    [RelayCommand]
    private void UndoTimeline()
    {
        if (_undoStack.Count == 0 || CurrentVideo is null || IsExporting) return;
        _redoStack.Push(new TimelineSnapshot(InSec, OutSec, CutRanges.ToList(), BlurRegions, AudioTrackLayers.ToArray(), SelectedAudioTrackId));
        var prev = _undoStack.Pop();
        InSec = prev.InSec;
        OutSec = prev.OutSec;
        CutRanges = prev.CutRanges;
        BlurRegions = prev.Regions;
        AudioTrackLayers = prev.AudioLayers;
        SelectedAudioTrackId = prev.SelectedTrackId;
        SyncLoopToPlayer();
        RebuildAudioUiState(refreshPlayerPreview: true);
        _ = RefreshExternalAudioPreviewsAsync();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
        StatusMessage = "Отменено последнее изменение на таймлайне.";
    }

    [RelayCommand]
    private void RedoTimeline()
    {
        if (_redoStack.Count == 0 || CurrentVideo is null || IsExporting) return;
        _undoStack.Push(new TimelineSnapshot(InSec, OutSec, CutRanges.ToList(), BlurRegions, AudioTrackLayers.ToArray(), SelectedAudioTrackId));
        var next = _redoStack.Pop();
        InSec = next.InSec;
        OutSec = next.OutSec;
        CutRanges = next.CutRanges;
        BlurRegions = next.Regions;
        AudioTrackLayers = next.AudioLayers;
        SelectedAudioTrackId = next.SelectedTrackId;
        SyncLoopToPlayer();
        RebuildAudioUiState(refreshPlayerPreview: true);
        _ = RefreshExternalAudioPreviewsAsync();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
        StatusMessage = "Повторено изменение на таймлайне.";
    }

    public void MarkOutputNameEdited() => _userEditedFileName = true;

    private void UpdateRangeTextsAndEstimate()
    {
        _suppressTimeTextParse = true;
        _lastFormattedInText = Timecode.Format(InSec, includeFraction: true);
        _lastFormattedOutText = Timecode.Format(OutSec, includeFraction: true);
        InTimeText = _lastFormattedInText;
        OutTimeText = _lastFormattedOutText;

        var keptSegments = GetCurrentKeptSegments();
        var keptDur = keptSegments.Count > 0 ? keptSegments.Sum(s => s.DurationSec) : Math.Max(0, OutSec - InSec);
        SelectionDurationText = HasCutRanges
            ? $"{Timecode.Format(keptDur, true)} (вырезано: {CutRanges.Count})"
            : Timecode.Format(Math.Max(0, OutSec - InSec), includeFraction: true);
        _suppressTimeTextParse = false;

        if (CurrentVideo is null)
        {
            SizeEstimateText = "Выберите видео для расчёта размера";
            return;
        }

        var opts = BuildCurrentExportOptions();
        IsFullFileSelected = !HasCutRanges && opts.IsFullFile(CurrentVideo.DurationSec);
        var baseBadge = HasBlur ? "С эффектами" : HasCutRanges
            ? $"Вырезка середины ({keptSegments.Count} ч.)"
            : (IsFullFileSelected, OptimizeSize) switch
            {
                (true, true) => "Сжатие всего видео",
                (true, false) => UseStreamCopy ? "Копия всего видео" : "Перекодирование HQ",
                (false, true) => "Обрезка + Оптимизация",
                (false, false) => UseStreamCopy ? "Быстрая обрезка (ключевые кадры)" : "Точная обрезка (HQ)"
            };

        var audioTag = SelectedAudioMode != AudioExportMode.Mute && SelectedAudioLayout == AudioOutputLayout.PreserveSeparateTracks && ActiveAudioTrackCount > 1
            ? $" · {ActiveAudioTrackCount} дор."
            : HasAudioFilterEdits ? " · звук" : "";
        ModeBadgeText = baseBadge + audioTag;

        var est = SizeEstimator.Estimate(CurrentVideo, opts);
        SizeEstimateText = HasCutRanges
            ? $"Длительность: {Timecode.Format(CurrentVideo.DurationSec, true)} → {Timecode.Format(keptDur, true)} · {est.SummaryText}"
            : est.SummaryText;
    }

    private void UpdateAutoFileName()
    {
        if (_userEditedFileName || CurrentVideo is null) return;

        var baseName = Path.GetFileNameWithoutExtension(CurrentVideo.FileName) + (HasBlur ? "_blur" : "");
        if (HasCutRanges)
        {
            OutputFileName = Timecode.SanitizeFileName($"{baseName}_cut");
            return;
        }

        var isFull = InSec <= 0.005 && Math.Abs(OutSec - CurrentVideo.DurationSec) <= 0.005;
        if (isFull)
        {
            var suffix = OptimizeSize
                ? (IsTargetSizeMode && TargetSizeMB > 0 ? $"{TargetSizeMB:0.#}MB" : "opt")
                : "copy";
            OutputFileName = Timecode.SanitizeFileName($"{baseName}_{suffix}");
        }
        else
        {
            var isToEnd = Math.Abs(OutSec - CurrentVideo.DurationSec) <= 0.005;
            var startTag = Timecode.FormatTag(InSec);
            var endTag = isToEnd ? "end" : Timecode.FormatTag(OutSec);
            OutputFileName = Timecode.SanitizeFileName($"{baseName}_{startTag}-{endTag}");
        }
    }

    private ExportOptions BuildCurrentExportOptions(VideoInfo? overrideSource = null, bool forceFullFile = false)
    {
        var source = overrideSource ?? CurrentVideo ?? throw new InvalidOperationException("Нет открытого видео.");
        var start = forceFullFile ? 0 : InSec;
        var end = forceFullFile ? source.DurationSec : OutSec;

        string fileBase;
        if (overrideSource is not null)
        {
            var srcBase = Path.GetFileNameWithoutExtension(source.FileName);
            var suffix = OptimizeSize
                ? (IsTargetSizeMode && TargetSizeMB > 0 ? $"{TargetSizeMB:0.#}MB" : "opt")
                : "copy";
            fileBase = Timecode.SanitizeFileName($"{srcBase}_{suffix}");
        }
        else
        {
            fileBase = Timecode.SanitizeFileName(string.IsNullOrWhiteSpace(OutputFileName) ? "clip" : OutputFileName);
        }

        var targetDir = string.IsNullOrWhiteSpace(OutputDirectory)
            ? RecentClipsService.GetDefaultOutputFolder()
            : OutputDirectory;
        var container = SelectedContainerOption?.Value ?? OutputContainer.Mp4;
        var ext = FormatCompatibility.GetExtension(container, source.Extension);
        var reservedPaths = ExportQueue.Select(q => q.Options.OutputPath);
        var outPath = PathSafety.MakeUniqueOutputPath(targetDir, fileBase, ext, reservedPaths);
        var isCurrentSource = string.Equals(CurrentVideo?.FilePath, source.FilePath, StringComparison.OrdinalIgnoreCase);
        var selectedAudio = isCurrentSource
            ? AudioTrackGraphBuilder.ResolveActiveLayersFromList(AudioTrackLayers, source.AudioTracks.Count)
                .Where(t => !t.IsExternal)
                .Select(t => t.SourceAudioIndex)
                .ToList()
            : Enumerable.Range(0, source.AudioTracks.Count).ToList();

        var rawKeptSegments = (isCurrentSource && !forceFullFile && HasCutRanges)
            ? GetCurrentKeptSegments()
            : Array.Empty<TimeRange>();

        IReadOnlyList<TimeRange> keptSegments = rawKeptSegments;
        if (rawKeptSegments.Count == 1)
        {
            start = rawKeptSegments[0].StartSec;
            end = rawKeptSegments[0].EndSec;
            keptSegments = Array.Empty<TimeRange>();
        }

        return new ExportOptions
        {
            InputPath = source.FilePath,
            BlurRegions = isCurrentSource ? BlurRegions : [],
            OutputPath = outPath,
            StartSec = start,
            EndSec = end,
            OptimizeSize = OptimizeSize,
            UseStreamCopy = UseStreamCopy,
            Preset = SelectedPreset,
            ResolutionCap = SelectedResolutionCap,
            Container = container,
            VideoCodec = SelectedVideoCodecOption?.Value ?? OutputVideoCodec.Auto,
            AudioCodec = SelectedAudioCodecOption?.Value ?? OutputAudioCodec.Auto,
            ResolutionPreset = SelectedResolutionPresetOption?.Value ?? ResolutionPreset.Original,
            CustomWidth = FormatCompatibility.EnsureEven(CustomWidth),
            CustomHeight = FormatCompatibility.EnsureEven(CustomHeight),
            FitMode = SelectedFitModeOption?.Value ?? ResizeFitMode.Fit,
            TargetFps = SelectedTargetFpsOption?.Value ?? 0,
            HdrMode = SelectedHdrModeOption?.Value ?? HdrHandlingMode.Auto,
            PreferHardwareEncoding = _settings.PreferHardwareEncoding,
            TargetSizeMB = (OptimizeSize && IsTargetSizeMode) ? TargetSizeMB : 0,
            AudioMode = SelectedAudioMode,
            SelectedAudioIndices = selectedAudio,
            KeptSegments = keptSegments,
            AudioTracks = isCurrentSource ? AudioTrackLayers.ToArray() : Array.Empty<AudioTrackLayer>(),
            AudioLayout = SelectedAudioLayout
        };
    }

    private void ValidateFormatCompatibility()
    {
        var check = FormatCompatibility.Check(
            SelectedContainerOption?.Value ?? OutputContainer.Mp4,
            SelectedVideoCodecOption?.Value ?? OutputVideoCodec.Auto,
            SelectedAudioCodecOption?.Value ?? OutputAudioCodec.Auto,
            CurrentVideo?.Extension);
        CompatibilityWarning = check.IsCompatible ? null : check.WarningMessage;
        OnPropertyChanged(nameof(HasCompatibilityWarning));
        OnPropertyChanged(nameof(CanStartExport));
    }

    [RelayCommand]
    private void AutoFixCompatibility()
    {
        var check = FormatCompatibility.Check(
            SelectedContainerOption?.Value ?? OutputContainer.Mp4,
            SelectedVideoCodecOption?.Value ?? OutputVideoCodec.Auto,
            SelectedAudioCodecOption?.Value ?? OutputAudioCodec.Auto,
            CurrentVideo?.Extension);
        if (!check.IsCompatible)
        {
            SelectedVideoCodecOption = VideoCodecOptions.FirstOrDefault(o => o.Value == check.SuggestedVideoCodec) ?? VideoCodecOptions[0];
            SelectedAudioCodecOption = AudioCodecOptions.FirstOrDefault(o => o.Value == check.SuggestedAudioCodec) ?? AudioCodecOptions[0];
            ValidateFormatCompatibility();
        }
    }

    partial void OnSelectedContainerOptionChanged(ChoiceOption<OutputContainer> value)
    {
        OnPropertyChanged(nameof(OutputExtensionDisplay));
        OnPropertyChanged(nameof(OutputFileNameLabel));
        ValidateFormatCompatibility();
        UpdateRangeTextsAndEstimate();
    }

    partial void OnSelectedVideoCodecOptionChanged(ChoiceOption<OutputVideoCodec> value)
    {
        if (HasBlur && value.Value is OutputVideoCodec.StreamCopy or OutputVideoCodec.HybridCopyVideoMixAudio)
        {
            SelectedVideoCodecOption = VideoCodecOptions[0];
            StatusMessage = "Размытие требует перекодирования. Выбран автоматический кодек.";
            return;
        }
        if (HasCutRanges && value.Value is OutputVideoCodec.StreamCopy or OutputVideoCodec.HybridCopyVideoMixAudio)
        {
            SelectedVideoCodecOption = VideoCodecOptions[0];
            StatusMessage = "Вырезка середины требует перекодирования видео. Выбран автоматический кодек.";
            return;
        }
        if (HasAudioFilterEdits && value.Value == OutputVideoCodec.StreamCopy)
        {
            SelectedVideoCodecOption = VideoCodecOptions[0];
            StatusMessage = "Обрезка аудиодорожек и внешний звук требуют перекодирования аудио.";
            return;
        }
        if (HasTimelineAudioEdits && value.Value == OutputVideoCodec.HybridCopyVideoMixAudio)
        {
            SelectedVideoCodecOption = VideoCodecOptions[0];
            StatusMessage = "Внешний звук и точечное глушение требуют точной синхронизации видео — выбран кодек с перекодированием.";
            return;
        }
        ValidateFormatCompatibility();
        UpdateRangeTextsAndEstimate();
    }

    partial void OnSelectedAudioCodecOptionChanged(ChoiceOption<OutputAudioCodec> value)
    {
        ValidateFormatCompatibility();
        UpdateRangeTextsAndEstimate();
    }

    partial void OnSelectedResolutionPresetOptionChanged(ChoiceOption<ResolutionPreset> value)
    {
        OnPropertyChanged(nameof(IsCustomResolutionSelected));
        OnPropertyChanged(nameof(IsFitModeVisible));
        UpdateRangeTextsAndEstimate();
    }

    partial void OnSelectedFitModeOptionChanged(ChoiceOption<ResizeFitMode> value) => UpdateRangeTextsAndEstimate();
    partial void OnSelectedTargetFpsOptionChanged(ChoiceOption<int> value) => UpdateRangeTextsAndEstimate();
    partial void OnSelectedHdrModeOptionChanged(ChoiceOption<HdrHandlingMode> value) => UpdateRangeTextsAndEstimate();

    partial void OnCustomWidthChanged(int value)
    {
        if (_updatingAspectDims) return;
        _updatingAspectDims = true;
        try
        {
            var evenW = FormatCompatibility.EnsureEven(value);
            if (LockAspectRatio && CurrentVideo is not null && CurrentVideo.Video.DisplayWidth > 0)
            {
                var aspect = (double)CurrentVideo.Video.DisplayHeight / CurrentVideo.Video.DisplayWidth;
                CustomHeight = FormatCompatibility.EnsureEven((int)Math.Round(evenW * aspect));
            }
        }
        finally
        {
            _updatingAspectDims = false;
        }
        UpdateRangeTextsAndEstimate();
    }

    partial void OnCustomHeightChanged(int value)
    {
        if (_updatingAspectDims) return;
        _updatingAspectDims = true;
        try
        {
            var evenH = FormatCompatibility.EnsureEven(value);
            if (LockAspectRatio && CurrentVideo is not null && CurrentVideo.Video.DisplayHeight > 0)
            {
                var aspect = (double)CurrentVideo.Video.DisplayWidth / CurrentVideo.Video.DisplayHeight;
                CustomWidth = FormatCompatibility.EnsureEven((int)Math.Round(evenH * aspect));
            }
        }
        finally
        {
            _updatingAspectDims = false;
        }
        UpdateRangeTextsAndEstimate();
    }

    // Property change hooks
    partial void OnOptimizeSizeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPresetMode));
        OnPropertyChanged(nameof(IsTargetSizePanelVisible));
        OnPropertyChanged(nameof(IsUnoptimizedPanelVisible));
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
    }

    partial void OnUseStreamCopyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFrameAccurateUnoptimized));
        UpdateRangeTextsAndEstimate();
    }

    partial void OnIsTargetSizeModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPresetMode));
        OnPropertyChanged(nameof(IsTargetSizePanelVisible));
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
    }

    partial void OnSelectedPresetChanged(ExportPreset value)
    {
        OnPropertyChanged(nameof(IsPresetBalanced));
        OnPropertyChanged(nameof(IsPresetCompact));
        OnPropertyChanged(nameof(IsPresetHigh));
        OnPropertyChanged(nameof(IsPresetHevc));
        OnPropertyChanged(nameof(IsPresetAv1));
        OnPropertyChanged(nameof(IsPresetX264));
        UpdateRangeTextsAndEstimate();
    }

    partial void OnSelectedResolutionCapChanged(ResolutionCap value)
    {
        OnPropertyChanged(nameof(IsResOriginal));
        OnPropertyChanged(nameof(IsRes1080));
        OnPropertyChanged(nameof(IsRes720));
        UpdateRangeTextsAndEstimate();
    }

    partial void OnTargetSizeMBChanged(double value)
    {
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
    }

    partial void OnCustomTargetSizeTextChanged(string value)
    {
        if (double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1 && parsed <= 10000)
        {
            TargetSizeMB = parsed;
        }
    }

    partial void OnSelectedAudioModeChanged(AudioExportMode value)
    {
        OnPropertyChanged(nameof(IsAudioLayoutMix));
        OnPropertyChanged(nameof(IsAudioLayoutSeparate));
        OnPropertyChanged(nameof(IsAudioMute));
        OnPropertyChanged(nameof(HasEmptySelectedAudioWarning));
        RebuildAudioUiState(refreshPlayerPreview: true);
        UpdateRangeTextsAndEstimate();
    }

    partial void OnSelectedAudioLayoutChanged(AudioOutputLayout value)
    {
        OnPropertyChanged(nameof(IsAudioLayoutMix));
        OnPropertyChanged(nameof(IsAudioLayoutSeparate));
        UpdateRangeTextsAndEstimate();
    }

    partial void OnVolumeChanged(double value)
    {
        Player.SetVolume(value);
        _settings.Volume = value;
    }

    partial void OnLoopRangeEnabledChanged(bool value)
    {
        SyncLoopToPlayer();
        _settings.LoopRangeEnabled = value;
    }

    partial void OnRecentSearchQueryChanged(string value) => ApplyRecentFilter();
    partial void OnSelectedFolderFilterChanged(FolderFilterOption? value) => ApplyRecentFilter();

    partial void OnSelectedSortOrderChanged(SortOrderOption value)
    {
        if (value is null) return;
        _settings.RecentSortOrder = value.Order;
        try { _settingsService.Save(_settings); }
        catch (Exception ex) { AppLogger.Debug("Settings", $"Failed to save sort order: {ex.Message}"); }
        _ = RefreshRecentClipsAsync();
    }

    partial void OnOutputDirectoryChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Equals(_settings.OutputDirectory, StringComparison.OrdinalIgnoreCase))
            return;
        _settings.OutputDirectory = value;
        try { _settingsService.Save(_settings); }
        catch (Exception ex) { AppLogger.Debug("Settings", $"Failed to save output directory: {ex.Message}"); }
    }
    partial void OnInTimeTextChanged(string value) { if (!_suppressTimeTextParse) { /* commit on Enter/LostFocus */ } }

    // Transport Commands
    [RelayCommand]
    private void TogglePlayPause()
    {
        if (!HasVideo) return;
        Player.TogglePause();
    }

    [RelayCommand]
    private void StepBackward()
    {
        if (!HasVideo) return;
        Player.StepBackward();
    }

    [RelayCommand]
    private void StepForward()
    {
        if (!HasVideo) return;
        Player.StepForward();
    }

    [RelayCommand]
    private void SeekRelative(double deltaSeconds)
    {
        if (!HasVideo) return;
        Player.SeekRelative(deltaSeconds);
    }

    [RelayCommand]
    private void SetInAtPlayhead()
    {
        if (!HasVideo) return;
        HandleInChanged(CurrentSec);
    }

    [RelayCommand]
    private void SetOutAtPlayhead()
    {
        if (!HasVideo) return;
        HandleOutChanged(CurrentSec);
    }

    [RelayCommand]
    private void SelectFullVideoForOptimization()
    {
        if (CurrentVideo is null) return;
        InSec = 0;
        OutSec = CurrentVideo.DurationSec;
        OptimizeSize = true;
        SyncLoopToPlayer();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        StatusMessage = "Режим оптимизации всего видео целиком";
    }

    [RelayCommand]
    private void ResetRange()
    {
        if (CurrentVideo is null) return;
        PushUndoSnapshot();
        InSec = 0;
        OutSec = CurrentVideo.DurationSec;
        CutRanges = Array.Empty<TimeRange>();
        SyncLoopToPlayer();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
    }

    [RelayCommand]
    private void ToggleMute() => Player.SetMuted(!IsMuted);

    [RelayCommand]
    private void ToggleLoopRange() => LoopRangeEnabled = !LoopRangeEnabled;

    [RelayCommand]
    private void ToggleRecentDrawer() => ShowRecentDrawer = !ShowRecentDrawer;

    private void SetPlaybackSpeed(double speed)
    {
        PlaybackSpeed = speed;
        Player.SetSpeed(speed);
        OnPropertyChanged(nameof(IsSpeed05));
        OnPropertyChanged(nameof(IsSpeed10));
        OnPropertyChanged(nameof(IsSpeed20));
    }

    [RelayCommand]
    private void SetTargetSizePreset(string sizeMbText)
    {
        if (double.TryParse(sizeMbText, CultureInfo.InvariantCulture, out var val))
        {
            OptimizeSize = true;
            IsTargetSizeMode = true;
            TargetSizeMB = val;
            CustomTargetSizeText = sizeMbText;
        }
    }

    [RelayCommand]
    private void ZoomIn() => TimelineZoom = Math.Min(20.0, Math.Round(TimelineZoom * 1.4, 2));

    [RelayCommand]
    private void ZoomOut() => TimelineZoom = Math.Max(1.0, Math.Round(TimelineZoom / 1.4, 2));

    [RelayCommand]
    private void ZoomFit()
    {
        TimelineZoom = 1.0;
        TimelineScrollSec = 0;
    }

    // Recent Clips Commands
    [RelayCommand]
    public async Task RefreshRecentClipsAsync()
    {
        IsScanningRecent = true;
        try
        {
            var excluded = _settings.ExcludeOutputDirectoryFromScan ? OutputDirectory : null;
            var found = await _recentClipsService.ScanFoldersAsync(
                _settings.WatchedFolders,
                excludedOutputDir: excluded,
                maxItems: _settings.MaxRecentVideos,
                sortOrder: SelectedSortOrder?.Order ?? RecentSortOrder.DateNewestFirst);

            _allRecentClips.Clear();
            _allRecentClips.AddRange(found);
            ApplyRecentFilter();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainViewModel", "Failed to scan active folders.", ex);
            StatusMessage = $"Ошибка сканирования папок: {ex.Message}";
        }
        finally
        {
            IsScanningRecent = false;
        }
    }

    private void ApplyRecentFilter()
    {
        FilteredRecentClips.Clear();
        var q = RecentSearchQuery.Trim();
        var folderFilter = SelectedFolderFilter?.Path;

        IEnumerable<RecentClipItem> matches = _allRecentClips;
        if (!string.IsNullOrWhiteSpace(folderFilter))
        {
            matches = matches.Where(c => c.RootFolderPath.Equals(folderFilter, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrEmpty(q))
        {
            matches = matches.Where(c =>
                c.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.FolderName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.RootFolderLabel.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in matches)
            FilteredRecentClips.Add(item);
    }

    // Export Commands
    [RelayCommand]
    public async Task ExportNowAsync()
    {
        if (CurrentVideo is null || IsLoadingMedia || IsExporting) return;

        var keptSegments = GetCurrentKeptSegments();
        if (keptSegments.Count == 0)
        {
            StatusMessage = "Нечего экспортировать: выделенный диапазон пуст.";
            return;
        }

        Player.Pause();
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;

        IsExporting = true;
        NotifyTimelineCommandStates();
        HasLastExportResult = false;
        ExportPercent = 0;
        ExportPhaseText = keptSegments.Count > 1
            ? $"Точная склейка {keptSegments.Count} фрагментов..."
            : "Подготовка GPU-пайплайна...";
        ExportStatsText = "";
        CopyButtonText = "Копировать файл (Ctrl+V)";

        try
        {
            var opts = BuildCurrentExportOptions();
            var progress = new Progress<ExportProgress>(p =>
            {
                ExportPercent = p.Percent;
                ExportPhaseText = string.IsNullOrEmpty(p.PhaseMessage) ? "Рендеринг..." : p.PhaseMessage;
                ExportStatsText = p.Fps > 0
                    ? $"{p.Percent:0.#}% · {p.Fps:0} fps · {p.Speed:0.0}× · осталось ~{p.EtaSec:0.#} с"
                    : $"{p.Percent:0.#}%";
            });

            if (keptSegments.Count == 1 &&
                (Math.Abs(keptSegments[0].StartSec - opts.StartSec) > 0.001 || Math.Abs(keptSegments[0].EndSec - opts.EndSec) > 0.001))
            {
                opts = new ExportOptions
                {
                    InputPath = opts.InputPath,
                    BlurRegions = opts.BlurRegions,
                    OutputPath = opts.OutputPath,
                    StartSec = keptSegments[0].StartSec,
                    EndSec = keptSegments[0].EndSec,
                    OptimizeSize = opts.OptimizeSize,
                    UseStreamCopy = opts.UseStreamCopy,
                    Preset = opts.Preset,
                    ResolutionCap = opts.ResolutionCap,
                    Container = opts.Container,
                    VideoCodec = opts.VideoCodec,
                    AudioCodec = opts.AudioCodec,
                    ResolutionPreset = opts.ResolutionPreset,
                    CustomWidth = opts.CustomWidth,
                    CustomHeight = opts.CustomHeight,
                    FitMode = opts.FitMode,
                    TargetFps = opts.TargetFps,
                    HdrMode = opts.HdrMode,
                    PreferHardwareEncoding = opts.PreferHardwareEncoding,
                    TargetSizeMB = opts.TargetSizeMB,
                    AudioMode = opts.AudioMode,
                    SelectedAudioIndices = opts.SelectedAudioIndices,
                    KeptSegments = Array.Empty<TimeRange>(),
                    AudioTracks = opts.AudioTracks,
                    AudioLayout = opts.AudioLayout
                };
            }

            var result = await _exporter.ExportAsync(CurrentVideo, opts, progress, ct);

            await _historyStore.AppendAsync(result, ct: CancellationToken.None);

            LastExportResult = result;
            LastExportedFilePaths = [result.OutputPath];
            LastExportTitleText = "✓ Экспорт завершён";
            HasLastExportResult = true;
            OnPropertyChanged(nameof(CanPreviewLastExport));
            var saveText = result.SavedPercent > 0 ? $" (−{result.SavedPercent:0.#}%)" : "";
            var gpuTag = result.UsedGpuPipeline ? "GPU" : "CPU/Copy";
            LastExportSummaryText =
                $"{Path.GetFileName(result.OutputPath)}\n" +
                $"Готово за {result.ElapsedSec:0.##} с ({gpuTag}) · {result.EstimatedRawCutMB:0.#} → {result.OutputSizeMB:0.#} МБ{saveText}";
            StatusMessage = $"Экспорт завершён: {result.OutputPath} ({result.OutputSizeMB:0.#} МБ за {result.ElapsedSec:0.##} с)";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Экспорт отменён.";
        }
        catch (FfmpegMissingException missingEx)
        {
            AppLogger.Warn("Export", $"FFmpeg missing during export: {missingEx.Message}");
            RefreshToolStatusSummary();
            StatusMessage = "Компонент FFmpeg не найден. Установите его и повторите экспорт.";
            if (FfmpegRecoveryRequested is not null)
                _ = await FfmpegRecoveryRequested.Invoke(missingEx);
            else
                ErrorDialogRequested?.Invoke("Требуется компонент FFmpeg", missingEx.Message, missingEx);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Export", "Single video export failed.", ex);
            StatusMessage = $"Ошибка экспорта: {ex.Message}";
            ErrorDialogRequested?.Invoke("Ошибка экспорта видео", ex.Message, ex);
        }
        finally
        {
            IsExporting = false;
            NotifyTimelineCommandStates();
        }
    }

    [RelayCommand]
    public async Task ExportAudioStemsAsync()
    {
        if (CurrentVideo is null || IsLoadingMedia || IsExporting) return;

        var keptSegments = GetCurrentKeptSegments();
        if (keptSegments.Count == 0)
        {
            StatusMessage = "Нечего выгружать: выделенный диапазон пуст.";
            return;
        }

        if (ActiveAudioTrackCount == 0)
        {
            StatusMessage = "Нет активных аудиодорожек — включите хотя бы одну дорожку.";
            return;
        }

        Player.Pause();
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;

        IsExporting = true;
        NotifyTimelineCommandStates();
        HasLastExportResult = false;
        ExportPercent = 0;
        ExportPhaseText = "Выгрузка аудио по дорожкам...";
        ExportStatsText = "";

        try
        {
            var targetDir = string.IsNullOrWhiteSpace(OutputDirectory)
                ? RecentClipsService.GetDefaultOutputFolder()
                : OutputDirectory;
            var baseName = Timecode.SanitizeFileName(string.IsNullOrWhiteSpace(OutputFileName) ? "clip" : OutputFileName);
            var stemOpts = new AudioStemExportOptions
            {
                VideoInputPath = CurrentVideo.FilePath,
                OutputDirectory = targetDir,
                BaseFileName = baseName,
                KeptVideoSegments = keptSegments,
                Tracks = AudioTrackLayers.ToArray(),
                Format = SelectedStemFormatOption.Value,
                IncludeMixFile = IncludeStemMixFile && ActiveAudioTrackCount >= 2
            };

            var progress = new Progress<ExportProgress>(p =>
            {
                ExportPercent = p.Percent;
                ExportPhaseText = string.IsNullOrEmpty(p.PhaseMessage) ? "Выгрузка аудиодорожек..." : p.PhaseMessage;
                ExportStatsText = p.Speed > 0
                    ? $"{p.Percent:0.#}% · {p.Speed:0.0}×"
                    : $"{p.Percent:0.#}%";
            });

            var res = await _stemExporter.ExportStemsAsync(CurrentVideo, stemOpts, progress, ct);
            var paths = res.Files.Select(f => f.OutputPath).ToArray();
            var totalMb = res.Files.Sum(f => f.SizeMB);

            LastExportResult = null;
            LastExportedFilePaths = paths;
            LastExportTitleText = $"✓ Выгружено аудиофайлов: {res.Files.Count}";
            CopyButtonText = res.Files.Count > 1
                ? $"Копировать {res.Files.Count} файла (Ctrl+V)"
                : "Копировать аудиофайл (Ctrl+V)";
            LastExportSummaryText =
                string.Join("\n", res.Files.Select(f => $"• {Path.GetFileName(f.OutputPath)} ({f.SizeMB:0.##} МБ)")) +
                $"\nГотово за {res.ElapsedSec:0.##} с · всего {totalMb:0.##} МБ";
            HasLastExportResult = true;
            OnPropertyChanged(nameof(CanPreviewLastExport));
            StatusMessage = $"Аудиодорожки сохранены ({res.Files.Count} файл., {totalMb:0.##} МБ за {res.ElapsedSec:0.##} с).";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Выгрузка аудиодорожек отменена.";
        }
        catch (FfmpegMissingException missingEx)
        {
            RefreshToolStatusSummary();
            StatusMessage = "Компонент FFmpeg не найден.";
            if (FfmpegRecoveryRequested is not null)
                _ = await FfmpegRecoveryRequested.Invoke(missingEx);
            else
                ErrorDialogRequested?.Invoke("Требуется компонент FFmpeg", missingEx.Message, missingEx);
        }
        catch (Exception ex)
        {
            AppLogger.Error("AudioStems", "Audio stems export failed.", ex);
            StatusMessage = $"Ошибка выгрузки аудио: {ex.Message}";
            ErrorDialogRequested?.Invoke("Ошибка выгрузки аудиодорожек", ex.Message, ex);
        }
        finally
        {
            IsExporting = false;
            NotifyTimelineCommandStates();
        }
    }

    [RelayCommand]
    private void CancelExport()
    {
        _exportCts?.Cancel();
    }

    [RelayCommand]
    private void RevealLastExport()
    {
        var target = LastExportResult?.OutputPath ?? LastExportedFilePaths.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(target)) return;
        var res = WindowsShellHelper.RevealInExplorer(target);
        if (!res.Success)
            StatusMessage = res.ErrorMessage ?? "Не удалось показать файл в Проводнике.";
    }

    [RelayCommand]
    private void CopyLastExportToClipboard()
    {
        var targets = LastExportedFilePaths.Count > 0
            ? LastExportedFilePaths
            : LastExportResult is not null ? [LastExportResult.OutputPath] : Array.Empty<string>();
        if (targets.Count == 0) return;

        var res = WindowsShellHelper.CopyFilesToClipboard(targets);
        if (res.Success)
        {
            CopyButtonText = targets.Count > 1
                ? $"✓ Скопировано ({targets.Count})! Жмите Ctrl+V"
                : "✓ Скопировано! Жмите Ctrl+V";
            StatusMessage = targets.Count > 1
                ? $"Скопировано {targets.Count} файла в буфер обмена — можно вставлять (Ctrl+V) на дорожки редактора или в Проводник."
                : "Файл в буфере обмена — можно вставлять (Ctrl+V) в Telegram, Discord или редактор.";
        }
        else
        {
            CopyButtonText = "⚠ Ошибка копирования";
            StatusMessage = res.ErrorMessage ?? "Не удалось скопировать файл в буфер обмена.";
        }
    }

    [RelayCommand]
    private async Task PreviewLastExportAsync()
    {
        if (LastExportResult is not null && File.Exists(LastExportResult.OutputPath))
        {
            await LoadVideoAsync(LastExportResult.OutputPath);
        }
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        var res = WindowsShellHelper.OpenFolder(OutputDirectory);
        if (!res.Success)
            StatusMessage = res.ErrorMessage ?? "Не удалось открыть папку вывода.";
    }

    // Queue Commands
    [RelayCommand]
    private void AddCurrentToQueue()
    {
        if (CurrentVideo is null || IsLoadingMedia || IsExporting) return;
        if (!HasNonEmptySelection)
        {
            StatusMessage = "Нечего добавлять в очередь: выделенный диапазон пуст.";
            return;
        }

        try
        {
            var opts = BuildCurrentExportOptions();
            var built = ExportArgumentBuilder.Build(CurrentVideo, opts);
            ExportQueue.Add(new ExportQueueEntry(CurrentVideo, opts, built.ModeLabel));
            StatusMessage = $"Добавлено в очередь: {Path.GetFileName(opts.OutputPath)} (всего: {ExportQueue.Count})";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Queue", $"Failed to add current clip to queue: {ex.Message}", ex);
            StatusMessage = $"Не удалось добавить в очередь: {ex.Message}";
        }
    }

    public async Task EnqueueBatchFilesAsync(IEnumerable<string> filePaths, bool allowRecoveryRetry = true)
    {
        var pathList = filePaths.ToList();
        var added = 0;
        var failed = 0;
        var missingAudioWarnings = 0;
        foreach (var path in pathList)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var info = await _probeService.ProbeAsync(path);
                var opts = BuildCurrentExportOptions(overrideSource: info, forceFullFile: true);
                var built = ExportArgumentBuilder.Build(info, opts);
                var label = built.ModeLabel;
                if (opts.AudioMode == AudioExportMode.SelectedTracks && info.AudioTracks.Count > 0)
                {
                    var missing = opts.SelectedAudioIndices.Where(idx => idx < 0 || idx >= info.AudioTracks.Count).ToList();
                    if (missing.Count > 0 || ExportArgumentBuilder.ResolveAudioIndices(info, opts).Count == 0)
                    {
                        missingAudioWarnings++;
                        label += " · ⚠ часть аудиодорожек отсутствует";
                    }
                }
                ExportQueue.Add(new ExportQueueEntry(info, opts, label));
                added++;
            }
            catch (FfmpegMissingException missingEx)
            {
                RefreshToolStatusSummary();
                StatusMessage = "Компонент FFmpeg не найден. Установите его в один клик.";
                if (allowRecoveryRetry && FfmpegRecoveryRequested is not null && await FfmpegRecoveryRequested.Invoke(missingEx))
                {
                    await EnqueueBatchFilesAsync(pathList, allowRecoveryRetry: false);
                }
                return;
            }
            catch (Exception ex)
            {
                failed++;
                AppLogger.Warn("Queue", $"Failed to enqueue '{path}'.", ex);
            }
        }
        if (added > 0 || failed > 0)
        {
            var audioNote = missingAudioWarnings > 0
                ? $" (в {missingAudioWarnings} файлах отсутствуют выбранные аудиодорожки)"
                : "";
            StatusMessage = failed == 0
                ? $"Добавлено файлов в пакетную очередь: {added}{audioNote}"
                : $"Добавлено в очередь: {added}, с ошибкой чтения: {failed}{audioNote}";
        }
    }

    [RelayCommand]
    private void RemoveQueueItem(ExportQueueEntry? entry)
    {
        if (entry is not null && !IsExporting)
            ExportQueue.Remove(entry);
    }

    [RelayCommand]
    private void ClearCompletedQueue()
    {
        for (var i = ExportQueue.Count - 1; i >= 0; i--)
        {
            if (ExportQueue[i].IsCompleted || ExportQueue[i].IsFailed)
                ExportQueue.RemoveAt(i);
        }
    }

    [RelayCommand]
    public async Task RunQueueAsync()
    {
        if (IsExporting || ExportQueue.Count == 0) return;

        Player.Pause();
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;

        IsExporting = true;
        var pending = ExportQueue.Where(q => !q.IsCompleted).ToList();
        var doneCount = 0;

        try
        {
            for (var i = 0; i < pending.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = pending[i];
                item.Status = "Рендеринг...";
                item.IsFailed = false;
                item.ErrorMessage = null;
                ExportPhaseText = $"Очередь {i + 1}/{pending.Count}: {item.DisplayName}";

                var progress = new Progress<ExportProgress>(p =>
                {
                    item.ProgressPercent = p.Percent;
                    ExportPercent = ((i + p.Percent / 100.0) / pending.Count) * 100.0;
                    ExportStatsText = $"{p.Percent:0.#}% · {p.Fps:0} fps · {p.Speed:0.0}×";
                });

                try
                {
                    var res = await _exporter.ExportAsync(item.Source, item.Options, progress, ct);
                    item.Result = res;
                    item.ProgressPercent = 100;
                    item.IsCompleted = true;
                    item.Status = $"Готово ({res.OutputSizeMB:0.#} МБ, {res.ElapsedSec:0.#} с)";
                    LastExportResult = res;
                    LastExportedFilePaths = [res.OutputPath];
                    LastExportTitleText = "✓ Экспорт завершён";
                    HasLastExportResult = true;
                    OnPropertyChanged(nameof(CanPreviewLastExport));
                    doneCount++;
                    await _historyStore.AppendAsync(res, ct: CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    item.Status = "Отменено";
                    throw;
                }
                catch (FfmpegMissingException missingEx)
                {
                    item.Status = "В очереди (нужен FFmpeg)";
                    RefreshToolStatusSummary();
                    StatusMessage = "Компонент FFmpeg не найден. Установите его и повторите запуск очереди.";
                    if (FfmpegRecoveryRequested is not null)
                        _ = await FfmpegRecoveryRequested.Invoke(missingEx);
                    return;
                }
                catch (Exception ex)
                {
                    item.IsFailed = true;
                    item.ErrorMessage = ex.Message;
                    item.Status = "Ошибка";
                }
            }

            StatusMessage = $"Очередь завершена: успешно {doneCount} из {pending.Count}.";
            if (LastExportResult is not null)
            {
                LastExportSummaryText = $"Пакет готов: {doneCount}/{pending.Count} файлов → {OutputDirectory}";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"Очередь остановлена (успешно: {doneCount}/{pending.Count}).";
        }
        finally
        {
            IsExporting = false;
        }
    }

    public async Task RecordComposeExportAsync(ExportResult res)
    {
        LastExportResult = res;
        LastExportedFilePaths = [res.OutputPath];
        LastExportTitleText = "✓ Экспорт завершён";
        HasLastExportResult = true;
        OnPropertyChanged(nameof(CanPreviewLastExport));
        LastExportSummaryText = $"{res.ModeLabel}: {Path.GetFileName(res.OutputPath)} ({res.OutputSizeMB:0.#} МБ · {Timecode.Format(res.DurationSec)})";
        StatusMessage = $"Композиция сохранена: {Path.GetFileName(res.OutputPath)}";
        await _historyStore.AppendAsync(res, ct: CancellationToken.None);
    }

    public void Dispose()
    {
        try { _settingsService.Save(_settings); }
        catch (Exception ex) { AppLogger.Debug("Settings", $"Save on exit warning: {ex.Message}"); }

        _foldersWatcher.Dispose();
        _updateDownloadCts?.Cancel();
        _updateDownloadCts?.Dispose();
        _updateService.Dispose();
        _loadAssetsCts?.Cancel();
        _loadAssetsCts?.Dispose();
        _extPreviewCts?.Cancel();
        _extPreviewCts?.Dispose();
        _throttledPreviewCts?.Cancel();
        _throttledPreviewCts?.Dispose();
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        Player.Dispose();
    }
}
