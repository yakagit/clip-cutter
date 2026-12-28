using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Services;
using ClipCutter.ViewModels;

namespace ClipCutter.Views;

public partial class SettingsWindow : Window
{
    private SettingsViewModel Vm => (SettingsViewModel)DataContext!;

    public AppSettings? ResultSettings { get; private set; }
    public bool LaunchWizardRequested { get; private set; }
    public bool AppShutdownRequested { get; private set; }

    public SettingsWindow()
        : this(AppSettings.CreateDefaults())
    {
    }

    public SettingsWindow(AppSettings currentSettings, int initialTabIndex = 0)
    {
        InitializeComponent();
        var vm = new SettingsViewModel(currentSettings, isWizard: false);
        vm.AppShutdownRequested += () =>
        {
            AppShutdownRequested = true;
            Close();
        };
        DataContext = vm;
        if (initialTabIndex is >= 0 and <= 2)
            SettingsTabs.SelectedIndex = initialTabIndex;
        Opened += (_, _) => RunSafeAsync(() => Vm.RunDiagnosticsAsync(), "Диагностика инструментов");
        Closed += (_, _) => Vm.CancelPendingOperations();
    }

    private void RunSafeAsync(Func<Task> action, string context)
    {
        _ = ExecuteSafeAsync(action, context);
    }

    private async Task ExecuteSafeAsync(Func<Task> action, string context)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            AppLogger.Error("SettingsWindow", $"{context} failed.", ex);
            Vm.SetupStatusMessage = $"Ошибка ({context}): {ex.Message}";
        }
    }

    private void OnAddFolderClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку с видеофайлами",
                AllowMultiple = true
            });
            foreach (var f in folders)
            {
                var p = f.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(p))
                    Vm.AddWatchedFolder(p);
            }
        }, "Добавление папки");

    private void OnBrowseOutputClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку сохранения видео",
                AllowMultiple = false
            });
            var p = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(p))
                Vm.OutputDirectory = p;
        }, "Выбор папки вывода");

    private void OnBrowseFfmpegClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Укажите ffmpeg.exe",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("FFmpeg") { Patterns = ["ffmpeg.exe", "*.exe"] }]
            });
            var p = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(p))
            {
                Vm.CustomFfmpegPath = p;
                var siblingProbe = Path.Combine(Path.GetDirectoryName(p)!, "ffprobe.exe");
                if (File.Exists(siblingProbe) && string.IsNullOrWhiteSpace(Vm.CustomFfprobePath))
                    Vm.CustomFfprobePath = siblingProbe;
                await Vm.RunDiagnosticsAsync();
            }
        }, "Выбор ffmpeg.exe");

    private void OnBrowseFfprobeClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Укажите ffprobe.exe",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("FFprobe") { Patterns = ["ffprobe.exe", "*.exe"] }]
            });
            var p = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(p))
            {
                Vm.CustomFfprobePath = p;
                await Vm.RunDiagnosticsAsync();
            }
        }, "Выбор ffprobe.exe");

    private void OnBrowseLibMpvClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Укажите libmpv-2.dll",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("libmpv") { Patterns = ["libmpv-2.dll", "*.dll"] }]
            });
            var p = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(p))
            {
                Vm.CustomLibMpvPath = p;
                await Vm.RunDiagnosticsAsync();
            }
        }, "Выбор libmpv-2.dll");

    private void OnOpenLogsClick(object? sender, RoutedEventArgs e)
    {
        var res = WindowsShellHelper.OpenFolder(AppLogger.LogDirectory);
        if (!res.Success)
            Vm.SetupStatusMessage = res.ErrorMessage ?? "Не удалось открыть папку логов.";
    }

    private void OnRunWizardClick(object? sender, RoutedEventArgs e)
    {
        LaunchWizardRequested = true;
        Close();
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        ResultSettings = Vm.BuildSettings(markFirstRunCompleted: true);
        Close(ResultSettings);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
