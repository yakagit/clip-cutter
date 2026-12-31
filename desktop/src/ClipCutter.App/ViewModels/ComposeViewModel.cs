using System.Collections.ObjectModel;
using System.Globalization;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;
using ClipCutter.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipCutter.ViewModels;

public sealed partial class MergeClipEntryViewModel : ObservableObject
{
    private readonly Action? _onChanged;
    private double _exactStartSec;
    private double? _exactEndSec;
    private bool _startTextEdited;
    private bool _endTextEdited;

    public VideoInfo Info { get; }
    public string FilePath => Info.FilePath;
    public string FileName => Info.FileName;
    public string MetaBadge => $"{Info.Video.DisplayWidth}×{Info.Video.DisplayHeight} · {Info.Video.Fps:0.#}fps · {Timecode.Format(Info.DurationSec)}" +
                               (Info.AudioTracks.Count == 0 ? " · без звука" : "");

    [ObservableProperty] private string _startText;
    [ObservableProperty] private string _endText;
    [ObservableProperty] private bool _muteAudio;
    [ObservableProperty] private bool _hasStartError;
    [ObservableProperty] private bool _hasEndError;
    [ObservableProperty] private string? _validationError;

    public bool HasValidationError => HasStartError || HasEndError || !string.IsNullOrWhiteSpace(ValidationError);

    public MergeClipEntryViewModel(VideoInfo info, double startSec = 0, double? endSec = null, Action? onChanged = null)
    {
        Info = info;
        _onChanged = onChanged;
        _exactStartSec = Math.Clamp(startSec, 0, Math.Max(0, info.EffectiveVideoDurationSec));
        _exactEndSec = endSec.HasValue && endSec.Value > 0 && endSec.Value < info.EffectiveVideoDurationSec - 0.0005
            ? endSec.Value
            : null;

        _startText = _exactStartSec > 0.0005 ? Timecode.Format(_exactStartSec, includeFraction: true) : "00:00";
        _endText = _exactEndSec.HasValue
            ? Timecode.Format(_exactEndSec.Value, includeFraction: true)
            : "";
        Validate();
    }

    partial void OnStartTextChanged(string value)
    {
        _startTextEdited = true;
        Validate();
        _onChanged?.Invoke();
    }

    partial void OnEndTextChanged(string value)
    {
        _endTextEdited = true;
        Validate();
        _onChanged?.Invoke();
    }

    partial void OnMuteAudioChanged(bool value) => _onChanged?.Invoke();

    public bool TryResolveRange(out double startSec, out double? endSec, out string? error)
    {
        startSec = 0;
        endSec = null;
        error = null;

        var maxDur = Info.EffectiveVideoDurationSec;
        var startOk = true;
        var endOk = true;

        if (!_startTextEdited)
        {
            startSec = _exactStartSec;
        }
        else if (string.IsNullOrWhiteSpace(StartText))
        {
            startSec = 0;
        }
        else if (Timecode.TryParse(StartText, out var parsedStart))
        {
            startSec = parsedStart;
        }
        else
        {
            startOk = false;
            error = $"Некорректное время «От» ({FileName}): «{StartText}»";
        }

        if (startOk && (startSec < 0 || startSec >= maxDur - 0.01))
        {
            startOk = false;
            error = $"Время «От» вне длительности клипа ({FileName})";
        }

        if (!_endTextEdited)
        {
            endSec = _exactEndSec;
        }
        else if (string.IsNullOrWhiteSpace(EndText))
        {
            endSec = null; // Explicitly means until end of file
        }
        else if (Timecode.TryParse(EndText, out var parsedEnd))
        {
            endSec = parsedEnd;
        }
        else
        {
            endOk = false;
            error ??= $"Некорректное время «До» ({FileName}): «{EndText}»";
        }

        if (startOk && endOk && endSec.HasValue)
        {
            if (endSec.Value <= startSec + 0.01)
            {
                endOk = false;
                error ??= $"Время «До» должно быть больше «От» ({FileName})";
            }
            else if (endSec.Value > Info.DurationSec + 0.05)
            {
                endOk = false;
                error ??= $"Время «До» превышает длительность клипа ({FileName})";
            }
        }

        HasStartError = !startOk;
        HasEndError = !endOk;
        ValidationError = error;
        OnPropertyChanged(nameof(HasValidationError));
        return startOk && endOk;
    }

    private void Validate() => TryResolveRange(out _, out _, out _);

    public MergeClipItem ToModel(IReadOnlyList<BlurRegion>? regions = null)
    {
        if (!TryResolveRange(out var start, out var end, out var err))
            throw new InvalidOperationException(err ?? $"Некорректный диапазон для {FileName}.");

        return new MergeClipItem
        {
            FilePath = FilePath,
            BlurRegions = regions ?? [],
            StartSec = start,
            EndSec = end,
            MuteAudio = MuteAudio
        };
    }
}

public sealed partial class OverlayLayerViewModel : ObservableObject
{
    public VideoInfo Info { get; }
    public string FilePath => Info.FilePath;
    public string FileName => Info.FileName;
    public string MetaBadge => $"{Info.Video.DisplayWidth}×{Info.Video.DisplayHeight} · {Timecode.Format(Info.DurationSec)}" +
                               (Info.AudioTracks.Count == 0 ? " · без звука" : "");

    public IReadOnlyList<ChoiceOption<OverlayPositionPreset>> PositionOptions { get; } =
    [
        new(OverlayPositionPreset.BottomRight, "Справа внизу"),
        new(OverlayPositionPreset.BottomLeft, "Слева внизу"),
        new(OverlayPositionPreset.TopRight, "Справа вверху"),
        new(OverlayPositionPreset.TopLeft, "Слева вверху"),
        new(OverlayPositionPreset.Center, "По центру"),
        new(OverlayPositionPreset.Custom, "Своя позиция (X/Y %)")
    ];

    [ObservableProperty] private ChoiceOption<OverlayPositionPreset> _selectedPosition;
    [ObservableProperty] private double _positionXPercent = 70;
    [ObservableProperty] private double _positionYPercent = 70;
    [ObservableProperty] private double _scalePercent = 30;
    [ObservableProperty] private double _opacityPercent = 100;
    [ObservableProperty] private string _timelineStartText = "00:00";
    [ObservableProperty] private string _timelineEndText = "";
    [ObservableProperty] private string _sourceStartText = "00:00";
    [ObservableProperty] private string _sourceEndText = "";
    [ObservableProperty] private bool _includeAudio;
    [ObservableProperty] private double _audioVolumePercent = 80;

    public bool IsCustomPosition => SelectedPosition.Value == OverlayPositionPreset.Custom;
    public bool HasAudio => Info.AudioTracks.Count > 0;

    public OverlayLayerViewModel(VideoInfo info)
    {
        Info = info;
        _selectedPosition = PositionOptions[0];
    }

    partial void OnSelectedPositionChanged(ChoiceOption<OverlayPositionPreset> value) =>
        OnPropertyChanged(nameof(IsCustomPosition));

    public OverlayClipItem ToModel(IReadOnlyList<BlurRegion>? regions = null)
    {
        var tlStart = Timecode.TryParse(TimelineStartText, out var parsedTlStart) ? Math.Max(0, parsedTlStart) : 0;
        double? tlEnd = !string.IsNullOrWhiteSpace(TimelineEndText) && Timecode.TryParse(TimelineEndText, out var parsedTlEnd) && parsedTlEnd > 0
            ? parsedTlEnd
            : null;
        var srcStart = Timecode.TryParse(SourceStartText, out var parsedSrcStart) ? Math.Max(0, parsedSrcStart) : 0;
        double? srcEnd = !string.IsNullOrWhiteSpace(SourceEndText) && Timecode.TryParse(SourceEndText, out var parsedSrcEnd) && parsedSrcEnd > 0
            ? parsedSrcEnd
            : null;

        return new OverlayClipItem
        {
            FilePath = FilePath,
            BlurRegions = regions ?? [],
            SourceStartSec = srcStart,
            SourceEndSec = srcEnd,
            TimelineStartSec = tlStart,
            TimelineEndSec = tlEnd,
            Position = SelectedPosition.Value,
            PositionXPercent = Math.Clamp(PositionXPercent, 0, 100),
            PositionYPercent = Math.Clamp(PositionYPercent, 0, 100),
            ScalePercent = Math.Clamp(ScalePercent, 5, 100),
            Opacity = Math.Clamp(OpacityPercent / 100.0, 0.05, 1.0),
            IncludeAudio = IncludeAudio && HasAudio,
            AudioVolume = Math.Clamp(AudioVolumePercent / 100.0, 0.0, 2.0)
        };
    }
}

public sealed partial class ComposeViewModel : ObservableObject
{
    private readonly FfprobeService _probeService = new();
    private readonly VideoComposeService _composeService = new();
    private readonly VideoInfo? _editorVideo;
    private readonly double _editorInSec;
    private readonly double _editorOutSec;
    private readonly bool _preferHardware;
    private CancellationTokenSource? _runCts;

    public string OutputDirectory { get; }
    public bool HasEditorVideo => _editorVideo is not null;
    public string EditorClipHint => _editorVideo is null
        ? ""
        : $"{_editorVideo.FileName} ({Timecode.Format(_editorInSec)} → {Timecode.Format(_editorOutSec)})";

    public ObservableCollection<MergeClipEntryViewModel> MergeClips { get; } = [];
    public ObservableCollection<OverlayLayerViewModel> OverlayLayers { get; } = [];

    [ObservableProperty] private int _selectedTabIndex;

    // Merge settings
    [ObservableProperty] private bool _preferFastConcat = false;
    [ObservableProperty] private ChoiceOption<MergeTransitionType> _selectedTransition;
    [ObservableProperty] private double _transitionDurationSec = 0.5;
    [ObservableProperty] private bool _muteMergeAudio;
    [ObservableProperty] private string _mergeCompatibilityHint = "Добавьте минимум 2 видеофайла для склейки.";
    [ObservableProperty] private string _mergeOutputFileName = "merged_video";
    [ObservableProperty] private bool _hasMergeValidationError;

    // PiP settings
    [ObservableProperty] private VideoInfo? _pipBaseVideo;
    [ObservableProperty] private string _pipBaseSummary = "Основное видео не выбрано";
    [ObservableProperty] private string _pipBaseStartText = "00:00";
    [ObservableProperty] private string _pipBaseEndText = "";
    [ObservableProperty] private bool _pipMuteBaseAudio;
    [ObservableProperty] private double _pipBaseAudioVolumePercent = 100;
    [ObservableProperty] private string _pipOutputFileName = "pip_video";

    public bool HasPipBaseVideo => PipBaseVideo is not null;

    // Shared output encoding settings
    [ObservableProperty] private ChoiceOption<OutputContainer> _selectedContainer;
    [ObservableProperty] private ChoiceOption<OutputVideoCodec> _selectedVideoCodec;
    [ObservableProperty] private ChoiceOption<OutputAudioCodec> _selectedAudioCodec;
    [ObservableProperty] private ChoiceOption<ResolutionPreset> _selectedResolution;
    [ObservableProperty] private ChoiceOption<ResizeFitMode> _selectedFitMode;
    [ObservableProperty] private ChoiceOption<int> _selectedFps;

    // Progress & result state
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusText = "Готов к сборке.";
    [ObservableProperty] private string _progressStatsText = "";
    [ObservableProperty] private ExportResult? _lastResult;
    [ObservableProperty] private bool _hasLastResult;
    [ObservableProperty] private string _lastResultSummary = "";

    public IReadOnlyList<ChoiceOption<MergeTransitionType>> TransitionOptions { get; } =
    [
        new(MergeTransitionType.None, "Без перехода (стык)"),
        new(MergeTransitionType.Fade, "Плавное растворение (Fade)"),
        new(MergeTransitionType.FadeBlack, "Через чёрный (Fade Black)"),
        new(MergeTransitionType.FadeWhite, "Через белый (Fade White)"),
        new(MergeTransitionType.Dissolve, "Растворение (Dissolve)"),
        new(MergeTransitionType.WipeLeft, "Шторка влево (Wipe Left)"),
        new(MergeTransitionType.WipeRight, "Шторка вправо (Wipe Right)"),
        new(MergeTransitionType.SlideLeft, "Слайд влево (Slide Left)"),
        new(MergeTransitionType.SlideRight, "Слайд вправо (Slide Right)"),
        new(MergeTransitionType.CircleOpen, "Круговое раскрытие (Circle)")
    ];

    public IReadOnlyList<ChoiceOption<OutputContainer>> ContainerOptions { get; } =
    [
        new(OutputContainer.Mp4, "MP4 (.mp4)"),
        new(OutputContainer.Mkv, "MKV (.mkv)"),
        new(OutputContainer.WebM, "WebM (.webm)"),
        new(OutputContainer.Mov, "MOV (.mov)"),
        new(OutputContainer.Gif, "GIF (.gif)")
    ];

    public IReadOnlyList<ChoiceOption<OutputVideoCodec>> VideoCodecOptions { get; } =
    [
        new(OutputVideoCodec.Auto, "Авто (GPU / оптимальный)"),
        new(OutputVideoCodec.H264, "H.264 (AVC)"),
        new(OutputVideoCodec.Hevc, "H.265 (HEVC)"),
        new(OutputVideoCodec.Av1, "AV1"),
        new(OutputVideoCodec.Vp9, "VP9"),
        new(OutputVideoCodec.ProRes, "Apple ProRes 422")
    ];

    public IReadOnlyList<ChoiceOption<OutputAudioCodec>> AudioCodecOptions { get; } =
    [
        new(OutputAudioCodec.Auto, "Авто"),
        new(OutputAudioCodec.Aac, "AAC"),
        new(OutputAudioCodec.Opus, "Opus"),
        new(OutputAudioCodec.Mp3, "MP3"),
        new(OutputAudioCodec.Flac, "FLAC")
    ];

    public IReadOnlyList<ChoiceOption<ResolutionPreset>> ResolutionOptions { get; } =
    [
        new(ResolutionPreset.Original, "Как у 1-го / основного"),
        new(ResolutionPreset.Uhd4K, "4K (3840×2160)"),
        new(ResolutionPreset.Qhd1440p, "1440p (2560×1440)"),
        new(ResolutionPreset.Fhd1080p, "1080p (1920×1080)"),
        new(ResolutionPreset.Hd720p, "720p (1280×720)"),
        new(ResolutionPreset.Vertical1080x1920, "Вертикальное 1080×1920"),
        new(ResolutionPreset.Vertical720x1280, "Вертикальное 720×1280"),
        new(ResolutionPreset.Square1080, "Квадрат 1080×1080")
    ];

    public IReadOnlyList<ChoiceOption<ResizeFitMode>> FitModeOptions { get; } =
    [
        new(ResizeFitMode.Pad, "Вписать с полями (Pad)"),
        new(ResizeFitMode.Crop, "Заполнить с обрезкой (Crop)"),
        new(ResizeFitMode.Stretch, "Растянуть (Stretch)")
    ];

    public IReadOnlyList<ChoiceOption<int>> FpsOptions { get; } =
    [
        new(0, "Авто (как в исходнике)"),
        new(24, "24 fps"),
        new(30, "30 fps"),
        new(60, "60 fps"),
        new(120, "120 fps")
    ];

    public bool IsTransitionEnabled => SelectedTransition.Value != MergeTransitionType.None;
    public string PrimaryActionLabel => SelectedTabIndex == 0 ? "▶ Склеить видео" : "▶ Собрать PiP видео";
    public bool CanRunPrimaryAction => !IsRunning && (SelectedTabIndex == 0
        ? MergeClips.Count >= 2 && !HasMergeValidationError
        : PipBaseVideo is not null && OverlayLayers.Count >= 1);

    private readonly IReadOnlyList<BlurRegion> _editorRegions;

    private IReadOnlyList<BlurRegion> EffectsFor(string path) =>
        string.Equals(_editorVideo?.FilePath, path, StringComparison.OrdinalIgnoreCase) ? _editorRegions : [];

    public event Action<ExportResult>? ExportCompleted;

    public ComposeViewModel(
        string outputDirectory,
        bool preferHardware,
        VideoInfo? currentEditorVideo,
        double editorInSec,
        double editorOutSec, IReadOnlyList<BlurRegion>? regions = null)
    {
        OutputDirectory = string.IsNullOrWhiteSpace(outputDirectory)
            ? RecentClipsService.GetDefaultOutputFolder()
            : outputDirectory;
        _preferHardware = preferHardware;
        _editorVideo = currentEditorVideo;
        _editorRegions = regions ?? [];
        _editorInSec = editorInSec;
        _editorOutSec = editorOutSec;

        _selectedTransition = TransitionOptions[0];
        _selectedContainer = ContainerOptions[0];
        _selectedVideoCodec = VideoCodecOptions[0];
        _selectedAudioCodec = AudioCodecOptions[0];
        _selectedResolution = ResolutionOptions[0];
        _selectedFitMode = FitModeOptions[0];
        _selectedFps = FpsOptions[0];

        MergeClips.CollectionChanged += (_, _) => UpdateMergeHints();
        OverlayLayers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(CanRunPrimaryAction));

        // Pre-fill PiP base video from editor if open
        if (_editorVideo is not null)
        {
            SetPipBaseVideo(_editorVideo, _editorInSec, _editorOutSec);
        }
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(PrimaryActionLabel));
        OnPropertyChanged(nameof(CanRunPrimaryAction));
    }

    partial void OnSelectedTransitionChanged(ChoiceOption<MergeTransitionType> value)
    {
        OnPropertyChanged(nameof(IsTransitionEnabled));
        UpdateMergeHints();
    }

    partial void OnPreferFastConcatChanged(bool value) => UpdateMergeHints();
    partial void OnTransitionDurationSecChanged(double value) => UpdateMergeHints();
    partial void OnMuteMergeAudioChanged(bool value) => UpdateMergeHints();
    partial void OnSelectedResolutionChanged(ChoiceOption<ResolutionPreset> value) => UpdateMergeHints();
    partial void OnSelectedFpsChanged(ChoiceOption<int> value) => UpdateMergeHints();
    partial void OnSelectedContainerChanged(ChoiceOption<OutputContainer> value) => UpdateMergeHints();
    partial void OnSelectedVideoCodecChanged(ChoiceOption<OutputVideoCodec> value) => UpdateMergeHints();
    partial void OnSelectedAudioCodecChanged(ChoiceOption<OutputAudioCodec> value) => UpdateMergeHints();
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(CanRunPrimaryAction));
    partial void OnPipBaseVideoChanged(VideoInfo? value)
    {
        OnPropertyChanged(nameof(HasPipBaseVideo));
        OnPropertyChanged(nameof(CanRunPrimaryAction));
    }

    public async Task AddMergeFilesAsync(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var p in paths)
        {
            if (!File.Exists(p)) continue;
            try
            {
                var info = await _probeService.ProbeAsync(p);
                MergeClips.Add(new MergeClipEntryViewModel(info, onChanged: UpdateMergeHints));
                added++;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ComposeVM", $"Failed to probe merge file '{p}'.", ex);
                StatusText = $"Не удалось прочитать {Path.GetFileName(p)}: {ex.Message}";
            }
        }

        if (added > 0)
        {
            if (MergeOutputFileName == "merged_video" && MergeClips.Count > 0)
            {
                var stem = Path.GetFileNameWithoutExtension(MergeClips[0].FileName);
                MergeOutputFileName = PathSafety.SanitizeFileName($"{stem}_merged");
            }
            StatusText = $"Добавлено клипов в склейку: {added} (всего: {MergeClips.Count}).";
        }
        UpdateMergeHints();
    }

    [RelayCommand]
    private void AddEditorClipToMerge()
    {
        if (_editorVideo is null) return;
        MergeClips.Add(new MergeClipEntryViewModel(_editorVideo, _editorInSec, _editorOutSec, onChanged: UpdateMergeHints));
        if (MergeOutputFileName == "merged_video")
        {
            var stem = Path.GetFileNameWithoutExtension(_editorVideo.FileName);
            MergeOutputFileName = PathSafety.SanitizeFileName($"{stem}_merged");
        }
        StatusText = $"Добавлен отрезок из редактора: {EditorClipHint}";
        UpdateMergeHints();
    }

    [RelayCommand]
    private void MoveMergeClipUp(MergeClipEntryViewModel? item)
    {
        if (item is null) return;
        var idx = MergeClips.IndexOf(item);
        if (idx > 0)
            MergeClips.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveMergeClipDown(MergeClipEntryViewModel? item)
    {
        if (item is null) return;
        var idx = MergeClips.IndexOf(item);
        if (idx >= 0 && idx < MergeClips.Count - 1)
            MergeClips.Move(idx, idx + 1);
    }

    [RelayCommand]
    private void RemoveMergeClip(MergeClipEntryViewModel? item)
    {
        if (item is not null)
            MergeClips.Remove(item);
    }

    [RelayCommand]
    private void ClearMergeClips()
    {
        MergeClips.Clear();
        UpdateMergeHints();
    }

    public async Task SetPipBaseFileAsync(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var info = await _probeService.ProbeAsync(path);
            SetPipBaseVideo(info, 0, info.DurationSec);
            StatusText = $"Основное видео: {info.FileName}";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ComposeVM", $"Failed to probe PiP base '{path}'.", ex);
            StatusText = $"Ошибка чтения основного видео: {ex.Message}";
        }
    }

    [RelayCommand]
    private void UseEditorVideoAsPipBase()
    {
        if (_editorVideo is null) return;
        SetPipBaseVideo(_editorVideo, _editorInSec, _editorOutSec);
        StatusText = $"Основное видео из редактора: {EditorClipHint}";
    }

    private void SetPipBaseVideo(VideoInfo info, double startSec, double endSec)
    {
        PipBaseVideo = info;
        PipBaseSummary = $"{info.FileName} ({info.Video.DisplayWidth}×{info.Video.DisplayHeight}, {info.Video.Fps:0.#}fps, {Timecode.Format(info.DurationSec)})";
        PipBaseStartText = startSec > 0.01 ? Timecode.Format(startSec, includeFraction: true) : "00:00";
        PipBaseEndText = Timecode.Format(Math.Clamp(endSec > 0 ? endSec : info.DurationSec, 0.1, info.DurationSec), includeFraction: true);
        var stem = Path.GetFileNameWithoutExtension(info.FileName);
        PipOutputFileName = PathSafety.SanitizeFileName($"{stem}_pip");
    }

    public async Task AddOverlayFilesAsync(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var p in paths)
        {
            if (!File.Exists(p)) continue;
            try
            {
                var info = await _probeService.ProbeAsync(p);
                OverlayLayers.Add(new OverlayLayerViewModel(info));
                added++;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ComposeVM", $"Failed to probe overlay file '{p}'.", ex);
                StatusText = $"Ошибка чтения слоя {Path.GetFileName(p)}: {ex.Message}";
            }
        }
        if (added > 0)
            StatusText = $"Добавлено слоёв наложения: {added} (всего: {OverlayLayers.Count}).";
    }

    [RelayCommand]
    private void MoveOverlayUp(OverlayLayerViewModel? item)
    {
        if (item is null) return;
        var idx = OverlayLayers.IndexOf(item);
        if (idx > 0)
            OverlayLayers.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveOverlayDown(OverlayLayerViewModel? item)
    {
        if (item is null) return;
        var idx = OverlayLayers.IndexOf(item);
        if (idx >= 0 && idx < OverlayLayers.Count - 1)
            OverlayLayers.Move(idx, idx + 1);
    }

    [RelayCommand]
    private void RemoveOverlay(OverlayLayerViewModel? item)
    {
        if (item is not null)
            OverlayLayers.Remove(item);
    }

    [RelayCommand]
    public async Task RunPrimaryActionAsync()
    {
        if (IsRunning) return;
        if (SelectedTabIndex == 0)
            await RunMergeAsync();
        else
            await RunPipAsync();
    }

    [RelayCommand]
    private void CancelRun()
    {
        _runCts?.Cancel();
        StatusText = "Отмена операции...";
    }

    [RelayCommand]
    private void RevealLastOutput()
    {
        if (LastResult is null) return;
        var res = WindowsShellHelper.RevealInExplorer(LastResult.OutputPath);
        if (!res.Success && !string.IsNullOrWhiteSpace(res.ErrorMessage))
            StatusText = res.ErrorMessage;
    }

    private async Task RunMergeAsync()
    {
        if (MergeClips.Count < 2)
        {
            StatusText = "Добавьте минимум 2 видеоклипа для склейки.";
            return;
        }

        UpdateMergeHints();
        if (HasMergeValidationError)
        {
            StatusText = MergeCompatibilityHint;
            return;
        }

        var compat = FormatCompatibility.Check(SelectedContainer.Value, SelectedVideoCodec.Value, SelectedAudioCodec.Value);
        if (!compat.IsCompatible)
        {
            StatusText = compat.WarningMessage ?? "Несовместимая комбинация контейнера и кодеков.";
            return;
        }

        var ext = FormatCompatibility.GetExtension(SelectedContainer.Value);
        var outPath = PathSafety.MakeUniqueOutputPath(OutputDirectory, MergeOutputFileName, ext);

        var options = new MergeOptions
        {
            Clips = MergeClips.Select(c => c.ToModel(EffectsFor(c.FilePath))).ToList(),
            OutputPath = outPath,
            PreferFastConcat = PreferFastConcat,
            Transition = SelectedTransition.Value,
            TransitionDurationSec = Math.Clamp(TransitionDurationSec, 0.1, 3.0),
            Container = SelectedContainer.Value,
            VideoCodec = SelectedVideoCodec.Value,
            AudioCodec = SelectedAudioCodec.Value,
            ResolutionPreset = SelectedResolution.Value,
            FitMode = SelectedFitMode.Value,
            TargetFps = SelectedFps.Value,
            MuteAudio = MuteMergeAudio,
            PreferHardwareEncoding = _preferHardware
        };

        await ExecuteComposeAsync(ct => _composeService.MergeAsync(options, CreateProgress(), ct));
    }

    private async Task RunPipAsync()
    {
        if (PipBaseVideo is null || OverlayLayers.Count == 0)
        {
            StatusText = "Выберите основное видео и добавьте хотя бы один слой наложения.";
            return;
        }

        var compat = FormatCompatibility.Check(SelectedContainer.Value, SelectedVideoCodec.Value, SelectedAudioCodec.Value);
        if (!compat.IsCompatible)
        {
            StatusText = compat.WarningMessage ?? "Несовместимая комбинация контейнера и кодеков.";
            return;
        }

        var ext = FormatCompatibility.GetExtension(SelectedContainer.Value);
        var outPath = PathSafety.MakeUniqueOutputPath(OutputDirectory, PipOutputFileName, ext);

        var baseStart = Timecode.TryParse(PipBaseStartText, out var parsedStart) ? Math.Max(0, parsedStart) : 0;
        double? baseEnd = !string.IsNullOrWhiteSpace(PipBaseEndText) && Timecode.TryParse(PipBaseEndText, out var parsedEnd) && parsedEnd > 0
            ? parsedEnd
            : null;

        var options = new PipOptions
        {
            BaseVideoPath = PipBaseVideo.FilePath,
            BlurRegions = EffectsFor(PipBaseVideo.FilePath),
            BaseStartSec = baseStart,
            BaseEndSec = baseEnd,
            MuteBaseAudio = PipMuteBaseAudio,
            BaseAudioVolume = Math.Clamp(PipBaseAudioVolumePercent / 100.0, 0.0, 2.0),
            Overlays = OverlayLayers.Select(o => o.ToModel(EffectsFor(o.FilePath))).ToList(),
            OutputPath = outPath,
            Container = SelectedContainer.Value,
            VideoCodec = SelectedVideoCodec.Value,
            AudioCodec = SelectedAudioCodec.Value,
            ResolutionPreset = SelectedResolution.Value,
            FitMode = SelectedFitMode.Value,
            TargetFps = SelectedFps.Value,
            PreferHardwareEncoding = _preferHardware
        };

        await ExecuteComposeAsync(ct => _composeService.ComposePipAsync(options, CreateProgress(), ct));
    }

    private async Task ExecuteComposeAsync(Func<CancellationToken, Task<ExportResult>> run)
    {
        _runCts?.Cancel();
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();

        IsRunning = true;
        ProgressPercent = 0;
        ProgressStatsText = "";
        StatusText = "Подготовка и рендеринг...";

        try
        {
            var result = await run(_runCts.Token);
            LastResult = result;
            HasLastResult = true;
            LastResultSummary = $"Готово: {Path.GetFileName(result.OutputPath)} ({result.OutputSizeMB:0.#} МБ · {Timecode.Format(result.DurationSec)} · за {result.ElapsedSec:0.#} с)";
            StatusText = result.ModeLabel;
            ExportCompleted?.Invoke(result);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Операция отменена.";
        }
        catch (Exception ex)
        {
            AppLogger.Error("ComposeVM", "Composition export failed.", ex);
            StatusText = $"Ошибка: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private IProgress<ExportProgress> CreateProgress() => new Progress<ExportProgress>(p =>
    {
        ProgressPercent = p.Percent;
        if (!string.IsNullOrWhiteSpace(p.PhaseMessage))
            StatusText = p.PhaseMessage;

        var speedPart = p.Speed > 0 ? $" · {p.Speed:0.0}×" : "";
        var fpsPart = p.Fps > 0 ? $" · {p.Fps:0} fps" : "";
        var etaPart = p.EtaSec > 0 ? $" · осталось ~{p.EtaSec:0} с" : "";
        ProgressStatsText = $"{p.Percent:0.#}%{fpsPart}{speedPart}{etaPart}";
    });

    private void UpdateMergeHints()
    {
        if (MergeClips.Count < 2)
        {
            HasMergeValidationError = MergeClips.Any(c => c.HasValidationError);
            var singleErr = MergeClips.FirstOrDefault(c => c.HasValidationError)?.ValidationError;
            MergeCompatibilityHint = singleErr ?? "Добавьте минимум 2 видеоклипа для склейки.";
            OnPropertyChanged(nameof(CanRunPrimaryAction));
            return;
        }

        var invalidClip = MergeClips.FirstOrDefault(c => !c.TryResolveRange(out _, out _, out _));
        if (invalidClip is not null)
        {
            HasMergeValidationError = true;
            MergeCompatibilityHint = $"⚠ {invalidClip.ValidationError}";
            OnPropertyChanged(nameof(CanRunPrimaryAction));
            return;
        }

        HasMergeValidationError = false;
        var pairs = MergeClips.Select(c => (c.ToModel(EffectsFor(c.FilePath)), c.Info)).ToList();
        var dummyOptions = new MergeOptions
        {
            Clips = pairs.Select(p => p.Item1).ToList(),
            OutputPath = "out.mp4",
            PreferFastConcat = PreferFastConcat,
            Transition = SelectedTransition.Value,
            TransitionDurationSec = TransitionDurationSec,
            Container = SelectedContainer.Value,
            VideoCodec = SelectedVideoCodec.Value,
            AudioCodec = SelectedAudioCodec.Value,
            ResolutionPreset = SelectedResolution.Value,
            FitMode = SelectedFitMode.Value,
            TargetFps = SelectedFps.Value,
            MuteAudio = MuteMergeAudio
        };

        var canFast = ComposeArgumentBuilder.CanUseFastConcat(pairs, dummyOptions);
        var totalDur = ComposeArgumentBuilder.ComputeExpectedMergeDuration(pairs, dummyOptions);
        MergeCompatibilityHint = canFast
            ? $"⚡ Совместимые целые клипы: быстрая склейка без перекодирования (~{Timecode.Format(totalDur, includeFraction: true)})."
            : $"🎬 Точная склейка (filter_complex): автовыравнивание границ/FPS/звука (~{Timecode.Format(totalDur, includeFraction: true)}).";
        OnPropertyChanged(nameof(CanRunPrimaryAction));
    }
}
