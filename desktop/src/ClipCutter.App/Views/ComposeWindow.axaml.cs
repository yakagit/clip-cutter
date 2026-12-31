using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.ViewModels;

namespace ClipCutter.Views;

public partial class ComposeWindow : Window
{
    private ComposeViewModel Vm => (ComposeViewModel)DataContext!;

    private static readonly FilePickerFileType VideoFileType = new("Видеофайлы")
    {
        Patterns = ["*.mp4", "*.mkv", "*.mov", "*.avi", "*.webm", "*.ts", "*.m4v", "*.flv", "*.wmv", "*.mts", "*.m2ts"]
    };

    public ComposeWindow()
        : this(RecentClipsService.GetDefaultOutputFolder(), true, null, 0, 0)
    {
    }

    public ComposeWindow(
        string outputDirectory,
        bool preferHardware,
        VideoInfo? currentEditorVideo,
        double editorInSec,
        double editorOutSec,
        Action<ExportResult>? onExportCompleted = null,
        IReadOnlyList<BlurRegion>? regions = null)
    {
        InitializeComponent();
        var vm = new ComposeViewModel(outputDirectory, preferHardware, currentEditorVideo, editorInSec, editorOutSec, regions);
        if (onExportCompleted is not null)
            vm.ExportCompleted += onExportCompleted;
        DataContext = vm;
    }

    private void OnAddMergeFilesClick(object? sender, RoutedEventArgs e) =>
        _ = RunSafeAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите видеофайлы для склейки",
                AllowMultiple = true,
                FileTypeFilter = [VideoFileType, FilePickerFileTypes.All]
            });

            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
            if (paths.Count > 0)
                await Vm.AddMergeFilesAsync(paths);
        });

    private void OnSelectPipBaseClick(object? sender, RoutedEventArgs e) =>
        _ = RunSafeAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите основное видео (фон)",
                AllowMultiple = false,
                FileTypeFilter = [VideoFileType, FilePickerFileTypes.All]
            });

            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                await Vm.SetPipBaseFileAsync(path);
        });

    private void OnAddOverlayFilesClick(object? sender, RoutedEventArgs e) =>
        _ = RunSafeAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите видео для наложения (PiP)",
                AllowMultiple = true,
                FileTypeFilter = [VideoFileType, FilePickerFileTypes.All]
            });

            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
            if (paths.Count > 0)
                await Vm.AddOverlayFilesAsync(paths);
        });

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private async Task RunSafeAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            AppLogger.Error("ComposeWindow", "UI action failed.", ex);
            Vm.StatusText = $"Ошибка: {ex.Message}";
        }
    }
}
