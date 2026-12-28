using System.Collections.ObjectModel;
using Avalonia.Threading;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipCutter.ViewModels;

public sealed partial class WatchedFolderItemViewModel : ObservableObject
{
    [ObservableProperty] private string _path;
    [ObservableProperty] private bool _includeSubfolders;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private string? _label;

    public string DisplayLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Label)) return Label.Trim();
            var trimmed = Path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            var name = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? Path : name;
        }
    }

    public WatchedFolderItemViewModel(WatchedFolderConfig cfg)
    {
        _path = cfg.Path;
        _includeSubfolders = cfg.IncludeSubfolders;
        _isEnabled = cfg.IsEnabled;
        _label = cfg.Label;
    }

    public WatchedFolderConfig ToConfig() => new()
    {
        Path = Path,
        IncludeSubfolders = IncludeSubfolders,
        IsEnabled = IsEnabled,
        Label = Label
    };
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _original;
    private readonly HardwareCapabilitiesService _hwCapsService = new();

    public ObservableCollection<WatchedFolderItemViewModel> WatchedFolders { get; } = [];

    [ObservableProperty] private string _outputDirectory;
    [ObservableProperty] private bool _excludeOutputDirectoryFromScan;
    [ObservableProperty] private bool _autoRefreshFolders;
    [ObservableProperty] private bool _preferHardwareEncoding;
    [ObservableProperty] private bool _loopRangeEnabled;
    [ObservableProperty] private int _maxRecentVideos;
    [ObservableProperty] private bool _checkForUpdatesOnStartup;
    [ObservableProperty] private bool _includePrereleaseUpdates;

    // Update check state
    private UpdateCheckResult? _foundUpdateResult;
    private CancellationTokenSource? _updateDownloadCts;
    public event Action? AppShutdownRequested;

    public string CurrentVersionDisplay => $"Текущая версия: Clip Cutter v{GitHubReleaseService.ReadCurrentVersionFromAssembly()}";
    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private bool _isDownloadingUpdate;
    [ObservableProperty] private double _updateDownloadPercent;
    [ObservableProperty] private string _updateCheckStatusText = "Нажмите «Проверить сейчас» для ручной проверки релизов на GitHub.";
    [ObservableProperty] private string? _foundUpdateUrl;
    [ObservableProperty] private bool _canInstallFoundUpdate;
    public bool HasFoundUpdateUrl => !string.IsNullOrWhiteSpace(FoundUpdateUrl);
    partial void OnFoundUpdateUrlChanged(string? value) => OnPropertyChanged(nameof(HasFoundUpdateUrl));

    [ObservableProperty] private string _customFfmpegPath;
    [ObservableProperty] private string _customFfprobePath;
    [ObservableProperty] private string _customLibMpvPath;

    public bool IsLibMpvPathChanged =>
        !string.Equals(
            string.IsNullOrWhiteSpace(CustomLibMpvPath) ? null : CustomLibMpvPath.Trim(),
            string.IsNullOrWhiteSpace(_original.CustomLibMpvPath) ? null : _original.CustomLibMpvPath.Trim(),
            StringComparison.OrdinalIgnoreCase);

    partial void OnCustomLibMpvPathChanged(string value) => OnPropertyChanged(nameof(IsLibMpvPathChanged));

    // Live diagnostics state
    private CancellationTokenSource? _installCts;
    [ObservableProperty] private bool _isCheckingTools;
    [ObservableProperty] private bool _isInstallingFfmpeg;
    [ObservableProperty] private double _ffmpegInstallPercent;
    [ObservableProperty] private bool _ffmpegOk;
    [ObservableProperty] private bool _libMpvOk;
    [ObservableProperty] private string _ffmpegStatusText = "Проверка...";
    [ObservableProperty] private string _libMpvStatusText = "Проверка...";
    [ObservableProperty] private string _gpuStatusText = "Проверка...";
    [ObservableProperty] private string _setupStatusMessage = "";
    [ObservableProperty] private string? _customPathWarning;
    public bool HasCustomPathWarning => !string.IsNullOrWhiteSpace(CustomPathWarning);
    partial void OnCustomPathWarningChanged(string? value) => OnPropertyChanged(nameof(HasCustomPathWarning));

    public void CancelPendingOperations()
    {
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = null;
        _updateDownloadCts?.Cancel();
        _updateDownloadCts?.Dispose();
        _updateDownloadCts = null;
    }

    // Wizard step state (0, 1, 2)
    [ObservableProperty] private int _wizardStep;
    public bool IsStep0 => WizardStep == 0;
    public bool IsStep1 => WizardStep == 1;
    public bool IsStep2 => WizardStep == 2;
    public bool CanGoBack => WizardStep > 0;
    public bool CanGoNext => WizardStep < 2;
    public string StepIndicatorText => $"Шаг {WizardStep + 1} из 3";

    public SettingsViewModel(AppSettings currentSettings, bool isWizard = false)
    {
        _original = currentSettings.Clone();

        var initialFolders = isWizard && _original.WatchedFolders.Count == 0
            ? RecentClipsService.DiscoverSuggestedFolders()
            : _original.WatchedFolders;

        foreach (var f in initialFolders)
            WatchedFolders.Add(new WatchedFolderItemViewModel(f));

        if (WatchedFolders.Count == 0)
        {
            WatchedFolders.Add(new WatchedFolderItemViewModel(new WatchedFolderConfig
            {
                Path = RecentClipsService.GetDefaultVideosFolder(),
                IncludeSubfolders = true,
                IsEnabled = true
            }));
        }

        _outputDirectory = string.IsNullOrWhiteSpace(_original.OutputDirectory)
            ? RecentClipsService.GetDefaultOutputFolder()
            : _original.OutputDirectory;
        _excludeOutputDirectoryFromScan = _original.ExcludeOutputDirectoryFromScan;
        _autoRefreshFolders = _original.AutoRefreshFolders;
        _preferHardwareEncoding = _original.PreferHardwareEncoding;
        _loopRangeEnabled = _original.LoopRangeEnabled;
        _maxRecentVideos = _original.MaxRecentVideos;
        _checkForUpdatesOnStartup = _original.CheckForUpdatesOnStartup;
        _includePrereleaseUpdates = _original.IncludePrereleaseUpdates;

        _customFfmpegPath = _original.CustomFfmpegPath ?? string.Empty;
        _customFfprobePath = _original.CustomFfprobePath ?? string.Empty;
        _customLibMpvPath = _original.CustomLibMpvPath ?? string.Empty;
    }

    partial void OnWizardStepChanged(int value)
    {
        OnPropertyChanged(nameof(IsStep0));
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(StepIndicatorText));
    }

    public bool AddWatchedFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return false;
        var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath.Trim()));
        if (WatchedFolders.Any(f => f.Path.Equals(norm, StringComparison.OrdinalIgnoreCase)))
            return false;

        WatchedFolders.Add(new WatchedFolderItemViewModel(new WatchedFolderConfig
        {
            Path = norm,
            IncludeSubfolders = true,
            IsEnabled = true
        }));
        return true;
    }

    [RelayCommand]
    private void RemoveWatchedFolder(WatchedFolderItemViewModel? item)
    {
        if (item is not null)
            WatchedFolders.Remove(item);
    }

    [RelayCommand]
    private void ClearCustomToolPaths()
    {
        CustomFfmpegPath = string.Empty;
        CustomFfprobePath = string.Empty;
        CustomLibMpvPath = string.Empty;
        _ = RunDiagnosticsAsync();
    }

    [RelayCommand]
    public async Task RunDiagnosticsAsync()
    {
        if (IsCheckingTools) return;
        IsCheckingTools = true;
        SetupStatusMessage = "Выполняется диагностика FFmpeg, GPU и libmpv...";

        try
        {
            // Diagnose draft tool paths locally without mutating global FfmpegLocator state (so Cancel stays clean)
            var diag = await FfmpegLocator.DiagnoseWithOverridesAsync(CustomFfmpegPath, CustomFfprobePath, CustomLibMpvPath);
            var caps = await _hwCapsService.DetectForExecutableAsync(diag.Paths.FfmpegPath);

            Dispatcher.UIThread.Post(() =>
            {
                FfmpegOk = diag.Paths.HasFfmpegPair;
                LibMpvOk = diag.Paths.HasLibMpv;
                CustomPathWarning = diag.CustomPathWarning;

                var srcSuffix = string.IsNullOrWhiteSpace(diag.FfmpegSourceLabel) ? "" : $" ({diag.FfmpegSourceLabel})";
                FfmpegStatusText = FfmpegOk
                    ? $"✓ Найден{srcSuffix}: {diag.FfmpegVersion ?? diag.Paths.FfmpegPath}"
                    : "⚠ Не найден — нажмите «Скачать и установить FFmpeg» или укажите путь к ffmpeg.exe";

                LibMpvStatusText = LibMpvOk
                    ? $"✓ Найден: {diag.Paths.LibMpvPath} ({(diag.LibMpvSizeBytes ?? 0) / (1024.0 * 1024.0):0.#} МБ)"
                    : "⚠ Не найден — предпросмотр видео недоступен без libmpv-2.dll";

                GpuStatusText = caps.HasAnyHardwareEncoder
                    ? $"✓ {caps.SummaryText}{(caps.SupportsCudaPipeline ? " · Полный CUDA-пайплайн" : "")}"
                    : $"ℹ {caps.SummaryText} (аппаратный энкодер не обнаружен, будет использован CPU)";

                SetupStatusMessage = FfmpegOk && LibMpvOk
                    ? (IsLibMpvPathChanged
                        ? "Все компоненты готовы. Смена libmpv-2.dll применится после сохранения и перезапуска приложения."
                        : "Все компоненты готовы к работе.")
                    : "Требуется донастройка компонентов выше.";
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("Settings", "Diagnostics check failed.", ex);
            Dispatcher.UIThread.Post(() => SetupStatusMessage = $"Ошибка проверки: {ex.Message}");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsCheckingTools = false);
        }
    }

    [RelayCommand]
    public async Task InstallFfmpegAsync()
    {
        if (IsInstallingFfmpeg) return;
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();
        var ct = _installCts.Token;

        IsInstallingFfmpeg = true;
        FfmpegInstallPercent = 0;
        SetupStatusMessage = "Загрузка официальной сборки FFmpeg (SHA-256)...";

        try
        {
            var progress = new Progress<FfmpegInstallProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                FfmpegInstallPercent = p.Percent;
                SetupStatusMessage = p.Message;
            }));

            var res = await FfmpegLocator.InstallFfmpegAsync(progress, ct);
            Dispatcher.UIThread.Post(() => SetupStatusMessage = res.Message);
            if (res.Success)
            {
                // Clear stale broken custom paths if the user had invalid overrides
                if (!string.IsNullOrWhiteSpace(CustomFfmpegPath) && !File.Exists(CustomFfmpegPath.Trim()))
                    CustomFfmpegPath = string.Empty;
                if (!string.IsNullOrWhiteSpace(CustomFfprobePath) && !File.Exists(CustomFfprobePath.Trim()))
                    CustomFfprobePath = string.Empty;
                await RunDiagnosticsAsync();
            }
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsInstallingFfmpeg = false);
        }
    }

    [RelayCommand]
    public async Task InstallLibMpvAsync()
    {
        if (IsInstallingFfmpeg) return;
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();
        var ct = _installCts.Token;

        IsInstallingFfmpeg = true;
        FfmpegInstallPercent = 0;
        SetupStatusMessage = "Загрузка официальной библиотеки libmpv-2.dll (SHA-256)...";

        try
        {
            var progress = new Progress<LibMpvInstallProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                FfmpegInstallPercent = p.Percent;
                SetupStatusMessage = p.Message;
            }));

            var res = await FfmpegLocator.InstallLibMpvAsync(progress, ct);
            Dispatcher.UIThread.Post(() => SetupStatusMessage = res.Message);
            if (res.Success)
            {
                if (!string.IsNullOrWhiteSpace(CustomLibMpvPath) && !File.Exists(CustomLibMpvPath.Trim()))
                    CustomLibMpvPath = string.Empty;
                await RunDiagnosticsAsync();
            }
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsInstallingFfmpeg = false);
        }
    }

    [RelayCommand]
    private void CancelFfmpegInstall()
    {
        _installCts?.Cancel();
    }

    [RelayCommand]
    public async Task CheckUpdatesNowAsync()
    {
        if (IsCheckingUpdates || IsDownloadingUpdate) return;
        IsCheckingUpdates = true;
        _foundUpdateResult = null;
        FoundUpdateUrl = null;
        CanInstallFoundUpdate = false;
        UpdateCheckStatusText = "Проверка обновлений на GitHub...";

        try
        {
            using var svc = new GitHubReleaseService();
            var res = await svc.CheckAsync(
                skippedVersion: null,
                manualCheck: true,
                includePrereleases: IncludePrereleaseUpdates);
            Dispatcher.UIThread.Post(() =>
            {
                UpdateCheckStatusText = res.Message ?? "Проверка завершена.";
                _foundUpdateResult = res.Status == UpdateCheckStatus.UpdateAvailable ? res : null;
                FoundUpdateUrl = _foundUpdateResult?.ReleaseUrl;
                CanInstallFoundUpdate = _foundUpdateResult?.CanDownloadInstaller == true;
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updates", "Manual update check failed.", ex);
            Dispatcher.UIThread.Post(() => UpdateCheckStatusText = $"Не удалось проверить обновления: {ex.Message}");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsCheckingUpdates = false);
        }
    }

    [RelayCommand]
    private async Task InstallFoundUpdateAsync()
    {
        if (IsDownloadingUpdate || _foundUpdateResult is null || !_foundUpdateResult.CanDownloadInstaller)
            return;

        _updateDownloadCts?.Cancel();
        _updateDownloadCts?.Dispose();
        _updateDownloadCts = new CancellationTokenSource();
        var ct = _updateDownloadCts.Token;

        IsDownloadingUpdate = true;
        UpdateDownloadPercent = 0;

        try
        {
            using var svc = new GitHubReleaseService();
            var progress = new Progress<UpdateDownloadProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                UpdateDownloadPercent = p.Percent;
                UpdateCheckStatusText = p.Message;
            }));

            var dl = await svc.DownloadVerifiedInstallerAsync(_foundUpdateResult, progress, ct: ct);
            if (dl.Success && !string.IsNullOrWhiteSpace(dl.InstallerPath))
            {
                var launch = WindowsShellHelper.LaunchUpdateInstaller(dl.InstallerPath);
                if (launch.Success)
                {
                    Dispatcher.UIThread.Post(() => AppShutdownRequested?.Invoke());
                    return;
                }
                Dispatcher.UIThread.Post(() => UpdateCheckStatusText = launch.ErrorMessage ?? "Не удалось запустить установщик.");
            }
            else
            {
                Dispatcher.UIThread.Post(() => UpdateCheckStatusText = dl.Message);
            }
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsDownloadingUpdate = false);
        }
    }

    [RelayCommand]
    private void CancelFoundUpdateDownload()
    {
        _updateDownloadCts?.Cancel();
    }

    [RelayCommand]
    private void OpenFoundUpdateUrl()
    {
        if (string.IsNullOrWhiteSpace(FoundUpdateUrl)) return;
        var res = WindowsShellHelper.OpenExternalUrl(FoundUpdateUrl);
        if (!res.Success)
            UpdateCheckStatusText = res.ErrorMessage ?? "Не удалось открыть ссылку релиза.";
    }

    [RelayCommand]
    private void PreviousStep()
    {
        if (WizardStep > 0) WizardStep--;
    }

    [RelayCommand]
    private void NextStep()
    {
        if (WizardStep < 2)
        {
            WizardStep++;
            if (WizardStep == 2)
                _ = RunDiagnosticsAsync();
        }
    }

    public AppSettings BuildSettings(bool markFirstRunCompleted = true)
    {
        var result = _original.Clone();
        if (markFirstRunCompleted)
            result.FirstRunCompleted = true;

        result.WatchedFolders = WatchedFolders.Select(f => f.ToConfig()).ToList();
        result.OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory)
            ? RecentClipsService.GetDefaultOutputFolder()
            : OutputDirectory.Trim();
        result.ExcludeOutputDirectoryFromScan = ExcludeOutputDirectoryFromScan;
        result.AutoRefreshFolders = AutoRefreshFolders;
        result.PreferHardwareEncoding = PreferHardwareEncoding;
        result.LoopRangeEnabled = LoopRangeEnabled;
        result.MaxRecentVideos = Math.Clamp(MaxRecentVideos, 20, 2000);
        result.CheckForUpdatesOnStartup = CheckForUpdatesOnStartup;
        result.IncludePrereleaseUpdates = IncludePrereleaseUpdates;
        result.CustomFfmpegPath = string.IsNullOrWhiteSpace(CustomFfmpegPath) ? null : CustomFfmpegPath.Trim();
        result.CustomFfprobePath = string.IsNullOrWhiteSpace(CustomFfprobePath) ? null : CustomFfprobePath.Trim();
        result.CustomLibMpvPath = string.IsNullOrWhiteSpace(CustomLibMpvPath) ? null : CustomLibMpvPath.Trim();

        return result;
    }
}
