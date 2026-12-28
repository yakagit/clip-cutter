using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using ClipCutter.Services;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;
using ClipCutter.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipCutter.ViewModels;

public sealed partial class AudioTrackChoice : ObservableObject
{
    public int AudioIndex { get; }
    public string Label { get; }
    private readonly Action _onChanged;

    [ObservableProperty]
    private bool _isSelected = true;

    public AudioTrackChoice(AudioTrackInfo info, Action onChanged)
    {
        AudioIndex = info.AudioIndex;
        Label = info.DisplayName;
        _onChanged = onChanged;
    }

    partial void OnIsSelectedChanged(bool value) => _onChanged();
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
        RangeText = options.IsFullFile(source.DurationSec)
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
    private readonly FilmstripService _filmstripService = new();
    private readonly WaveformService _waveformService = new();
    private readonly RecentClipsService _recentClipsService = new();
    private readonly ActiveFoldersWatcher _foldersWatcher = new();
    private readonly HistoryStore _historyStore = new();
    private readonly GitHubReleaseService _updateService = new();

    private AppSettings _settings;
    private readonly List<RecentClipItem> _allRecentClips = [];
    private CancellationTokenSource? _loadAssetsCts;
    private CancellationTokenSource? _exportCts;
    private bool _userEditedFileName;
    private bool _suppressTimeTextParse;
    private string _lastFormattedInText = "00:00";
    private string _lastFormattedOutText = "00:00";

    private sealed record TimelineSnapshot(double InSec, double OutSec, IReadOnlyList<TimeRange> CutRanges);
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

    public bool HasCutRanges => CutRanges.Count > 0;
    public bool CanUndoTimeline => _undoStack.Count > 0 && HasVideo && !IsExporting;
    public bool CanRedoTimeline => _redoStack.Count > 0 && HasVideo && !IsExporting;
    public bool CanStartExport => HasVideo && !IsLoadingMedia && !IsExporting && !HasCompatibilityWarning;
    public bool HasEmptySelectedAudioWarning =>
        HasAnyAudioTracks &&
        SelectedAudioMode == AudioExportMode.SelectedTracks &&
        !AudioTrackChoices.Any(c => c.IsSelected);

    [ObservableProperty] private float[]? _waveformPeaks;
    [ObservableProperty] private IReadOnlyList<string>? _filmstripPaths;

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

    public ObservableCollection<AudioTrackChoice> AudioTrackChoices { get; } = [];
    public bool HasMultipleAudioTracks => AudioTrackChoices.Count > 1;
    public bool HasAnyAudioTracks => AudioTrackChoices.Count > 0;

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

    public bool IsAudioMixAll { get => SelectedAudioMode == AudioExportMode.MixAll; set { if (value) SelectedAudioMode = AudioExportMode.MixAll; } }
    public bool IsAudioSelected { get => SelectedAudioMode == AudioExportMode.SelectedTracks; set { if (value) SelectedAudioMode = AudioExportMode.SelectedTracks; } }
    public bool IsAudioMute { get => SelectedAudioMode == AudioExportMode.Mute; set { if (value) SelectedAudioMode = AudioExportMode.Mute; } }

    public bool IsSpeed05 { get => Math.Abs(PlaybackSpeed - 0.5) < 0.01; set { if (value) SetPlaybackSpeed(0.5); } }
    public bool IsSpeed10 { get => Math.Abs(PlaybackSpeed - 1.0) < 0.01; set { if (value) SetPlaybackSpeed(1.0); } }
    public bool IsSpeed20 { get => Math.Abs(PlaybackSpeed - 2.0) < 0.01; set { if (value) SetPlaybackSpeed(2.0); } }

    public string PlayPauseLabel => IsPaused ? "▶ Воспр." : "⏸ Пауза";
    public string MuteLabel => IsMuted ? "🔇" : "🔊";

    // Export progress & result
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private double _exportPercent;
    [ObservableProperty] private string _exportStatsText = "";
    [ObservableProperty] private string _exportPhaseText = "";

    [ObservableProperty] private ExportResult? _lastExportResult;
    [ObservableProperty] private bool _hasLastExportResult;
    [ObservableProperty] private string _lastExportSummaryText = "";
    [ObservableProperty] private string _copyButtonText = "Копировать файл (Ctrl+V)";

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
            _undoStack.Clear();
            _redoStack.Clear();
            _lastSplicePointSec = 0;
            TimelineZoom = 1.0;
            TimelineScrollSec = 0;
            WaveformPeaks = null;
            FilmstripPaths = null;

            Player.LoadFile(filePath, autoPlay: false);

            DurationText = Timecode.Format(info.DurationSec);
            CurrentTimeText = Timecode.Format(0, includeFraction: true);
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

            // Populate audio track list
            AudioTrackChoices.Clear();
            foreach (var tr in info.AudioTracks)
                AudioTrackChoices.Add(new AudioTrackChoice(tr, OnAudioSelectionChanged));
            OnPropertyChanged(nameof(HasMultipleAudioTracks));
            OnPropertyChanged(nameof(HasAnyAudioTracks));
            OnPropertyChanged(nameof(HasEmptySelectedAudioWarning));

            if (info.AudioTracks.Count == 0)
                SelectedAudioMode = AudioExportMode.Mute;
            else if (SelectedAudioMode == AudioExportMode.Mute)
                SelectedAudioMode = AudioExportMode.MixAll;

            SyncLoopToPlayer();
            ApplyAudioPreviewToPlayer();
            UpdateAutoFileName();
            StatusMessage = $"Открыт: {info.FileName}";
            IsLoadingMedia = false;
            NotifyTimelineCommandStates();

            // 3. Background waveform & filmstrip generation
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

    private async Task LoadWaveformAsync(VideoInfo info, CancellationToken ct)
    {
        try
        {
            var res = await _waveformService.ExtractAsync(info, buckets: 600, ct: ct);
            if (!ct.IsCancellationRequested)
                Dispatcher.UIThread.Post(() => WaveformPeaks = res.Peaks);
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

    private void OnAudioSelectionChanged()
    {
        if (SelectedAudioMode != AudioExportMode.SelectedTracks)
            SelectedAudioMode = AudioExportMode.SelectedTracks;

        OnPropertyChanged(nameof(HasEmptySelectedAudioWarning));
        ApplyAudioPreviewToPlayer();
        UpdateRangeTextsAndEstimate();
    }

    private void ApplyAudioPreviewToPlayer()
    {
        if (CurrentVideo is null) return;
        var selected = AudioTrackChoices.Where(c => c.IsSelected).Select(c => c.AudioIndex).ToList();
        Player.ConfigureAudioPreview(CurrentVideo.AudioTracks.Count, SelectedAudioMode, selected);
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
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
    }

    public void HandleOutChanged(double newOut)
    {
        OutSec = Math.Clamp(newOut, Math.Min(DurationSec, InSec + TimelineRangeMath.MinSegmentSec), DurationSec);
        SyncLoopToPlayer();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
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
        _undoStack.Push(new TimelineSnapshot(InSec, OutSec, CutRanges.ToList()));
        _redoStack.Clear();
        NotifyTimelineCommandStates();
    }

    private void NotifyTimelineCommandStates()
    {
        OnPropertyChanged(nameof(HasCutRanges));
        OnPropertyChanged(nameof(CanUndoTimeline));
        OnPropertyChanged(nameof(CanRedoTimeline));
        OnPropertyChanged(nameof(CanStartExport));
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
        _redoStack.Push(new TimelineSnapshot(InSec, OutSec, CutRanges.ToList()));
        var prev = _undoStack.Pop();
        InSec = prev.InSec;
        OutSec = prev.OutSec;
        CutRanges = prev.CutRanges;
        SyncLoopToPlayer();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
        StatusMessage = "Отменено последнее изменение границ/выреза.";
    }

    [RelayCommand]
    private void RedoTimeline()
    {
        if (_redoStack.Count == 0 || CurrentVideo is null || IsExporting) return;
        _undoStack.Push(new TimelineSnapshot(InSec, OutSec, CutRanges.ToList()));
        var next = _redoStack.Pop();
        InSec = next.InSec;
        OutSec = next.OutSec;
        CutRanges = next.CutRanges;
        SyncLoopToPlayer();
        UpdateRangeTextsAndEstimate();
        UpdateAutoFileName();
        NotifyTimelineCommandStates();
        StatusMessage = "Повторено изменение границ/выреза.";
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
        ModeBadgeText = HasCutRanges
            ? $"Вырезка середины ({keptSegments.Count} части, точно)"
            : (IsFullFileSelected, OptimizeSize) switch
            {
                (true, true) => "Сжатие всего видео",
                (true, false) => "Копия всего видео",
                (false, true) => "Обрезка + Оптимизация",
                (false, false) => UseStreamCopy ? "Быстрая обрезка (ключевые кадры)" : "Точная обрезка (HQ)"
            };

        var est = SizeEstimator.Estimate(CurrentVideo, opts);
        SizeEstimateText = HasCutRanges
            ? $"Итоговая длительность: {Timecode.Format(CurrentVideo.DurationSec, true)} → {Timecode.Format(keptDur, true)} (точное перекодирование)"
            : est.SummaryText;
    }

    private void UpdateAutoFileName()
    {
        if (_userEditedFileName || CurrentVideo is null) return;

        var baseName = Path.GetFileNameWithoutExtension(CurrentVideo.FileName);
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
        var selectedAudio = AudioTrackChoices.Where(c => c.IsSelected).Select(c => c.AudioIndex).ToList();

        return new ExportOptions
        {
            InputPath = source.FilePath,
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
            SelectedAudioIndices = selectedAudio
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
        OnPropertyChanged(nameof(IsAudioMixAll));
        OnPropertyChanged(nameof(IsAudioSelected));
        OnPropertyChanged(nameof(IsAudioMute));
        OnPropertyChanged(nameof(HasEmptySelectedAudioWarning));
        ApplyAudioPreviewToPlayer();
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

            ExportResult result;
            if (keptSegments.Count >= 2)
            {
                var muteAllAudio = ExportArgumentBuilder.ResolveAudioIndices(CurrentVideo, opts).Count == 0;
                var mergeOpts = new MergeOptions
                {
                    Clips = keptSegments.Select(seg => new MergeClipItem
                    {
                        FilePath = CurrentVideo.FilePath,
                        StartSec = seg.StartSec,
                        EndSec = seg.EndSec,
                        MuteAudio = muteAllAudio
                    }).ToList(),
                    OutputPath = opts.OutputPath,
                    PreferFastConcat = false, // Always exact universal mode when cutting out middle ranges
                    Transition = MergeTransitionType.None,
                    Container = opts.Container,
                    VideoCodec = opts.VideoCodec is OutputVideoCodec.StreamCopy or OutputVideoCodec.HybridCopyVideoMixAudio
                        ? OutputVideoCodec.Auto
                        : opts.VideoCodec,
                    AudioCodec = opts.AudioCodec,
                    Preset = opts.OptimizeSize ? opts.Preset : ExportPreset.HighQuality,
                    ResolutionPreset = opts.ResolutionPreset,
                    CustomWidth = opts.CustomWidth,
                    CustomHeight = opts.CustomHeight,
                    FitMode = opts.FitMode,
                    TargetFps = opts.TargetFps,
                    MuteAudio = muteAllAudio,
                    PreferHardwareEncoding = opts.PreferHardwareEncoding
                };
                result = await _composeService.MergeAsync(mergeOpts, progress, ct);
            }
            else
            {
                var singleOpts = opts;
                if (Math.Abs(keptSegments[0].StartSec - opts.StartSec) > 0.001 || Math.Abs(keptSegments[0].EndSec - opts.EndSec) > 0.001)
                {
                    singleOpts = new ExportOptions
                    {
                        InputPath = opts.InputPath,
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
                        SelectedAudioIndices = opts.SelectedAudioIndices
                    };
                }
                result = await _exporter.ExportAsync(CurrentVideo, singleOpts, progress, ct);
            }

            await _historyStore.AppendAsync(result, ct: CancellationToken.None);

            LastExportResult = result;
            HasLastExportResult = true;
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
    private void CancelExport()
    {
        _exportCts?.Cancel();
    }

    [RelayCommand]
    private void RevealLastExport()
    {
        if (LastExportResult is null) return;
        var res = WindowsShellHelper.RevealInExplorer(LastExportResult.OutputPath);
        if (!res.Success)
            StatusMessage = res.ErrorMessage ?? "Не удалось показать файл в Проводнике.";
    }

    [RelayCommand]
    private void CopyLastExportToClipboard()
    {
        if (LastExportResult is null) return;
        var res = WindowsShellHelper.CopyFileToClipboard(LastExportResult.OutputPath);
        if (res.Success)
        {
            CopyButtonText = "✓ Скопировано! Жмите Ctrl+V";
            StatusMessage = "Файл в буфере обмена — можно вставлять (Ctrl+V) в Telegram или Discord.";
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
        if (HasCutRanges)
        {
            StatusMessage = "Для вырезки середины используйте прямой экспорт (Ctrl+E) — очередь поддерживает одиночные отрезки.";
            return;
        }
        var opts = BuildCurrentExportOptions();
        var built = ExportArgumentBuilder.Build(CurrentVideo, opts);
        ExportQueue.Add(new ExportQueueEntry(CurrentVideo, opts, built.ModeLabel));
        StatusMessage = $"Добавлено в очередь: {Path.GetFileName(opts.OutputPath)} (всего: {ExportQueue.Count})";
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
                    HasLastExportResult = true;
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
        HasLastExportResult = true;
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
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        Player.Dispose();
    }
}
