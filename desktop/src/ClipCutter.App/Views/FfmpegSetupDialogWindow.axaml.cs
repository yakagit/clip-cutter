using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClipCutter.Core.Services;

namespace ClipCutter.Views;

public sealed record FfmpegSetupResult(
    bool IsReady,
    string? CustomFfmpegPath = null,
    string? CustomFfprobePath = null);

public partial class FfmpegSetupDialogWindow : Window
{
    private CancellationTokenSource? _installCts;
    private bool _isInstalling;

    public FfmpegSetupResult? SetupResult { get; private set; }

    public FfmpegSetupDialogWindow()
        : this(null)
    {
    }

    public FfmpegSetupDialogWindow(FfmpegMissingException? missingException)
    {
        InitializeComponent();

        if (missingException is not null)
        {
            if (missingException.BlockedBySystemOrAntivirus)
            {
                TitleBlock.Text = "Не удалось запустить FFmpeg / FFprobe";
                DescriptionBlock.Text =
                    "Не удалось запустить компонент обработки видео — возможно, файл повреждён или заблокирован антивирусом. " +
                    "Вы можете скачать свежую проверенную копию FFmpeg автоматически или указать путь вручную.";
            }
            else if (!string.IsNullOrWhiteSpace(missingException.ConfiguredCustomFfmpegPath) ||
                     !string.IsNullOrWhiteSpace(missingException.ConfiguredCustomFfprobePath))
            {
                DescriptionBlock.Text =
                    "Указанный в Настройках путь к FFmpeg/FFprobe недействителен, и встроенные файлы не найдены. " +
                    "Скачайте проверенную копию автоматически в один клик или укажите актуальный ffmpeg.exe вручную.";
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = null;
        base.OnClosed(e);
    }

    private void OnInstallClick(object? sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            _installCts?.Cancel();
            return;
        }

        _ = RunInstallAsync();
    }

    private async Task RunInstallAsync()
    {
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();
        var ct = _installCts.Token;

        _isInstalling = true;
        InstallButton.Content = "✕ Отменить загрузку";
        BrowseButton.IsEnabled = false;
        CloseButton.Content = "Отмена";
        ProgressPanel.IsVisible = true;
        ErrorBlock.IsVisible = false;
        ErrorBlock.Text = string.Empty;
        InstallProgressBar.Value = 0;
        StatusBlock.Text = "Подготовка к загрузке FFmpeg...";

        try
        {
            var progress = new Progress<FfmpegInstallProgress>(p => Dispatcher.UIThread.Post(() =>
            {
                InstallProgressBar.Value = p.Percent;
                StatusBlock.Text = p.Message;
            }));

            var result = await FfmpegLocator.InstallFfmpegAsync(progress, ct);

            if (result.Success)
            {
                InstallProgressBar.Value = 100;
                StatusBlock.Text = "✓ FFmpeg успешно установлен! Открываем видео...";
                SetupResult = new FfmpegSetupResult(IsReady: true);
                Close(SetupResult);
                return;
            }

            if (result.WasCancelled)
            {
                StatusBlock.Text = "Загрузка отменена.";
            }
            else
            {
                StatusBlock.Text = "Установка не завершена.";
                ErrorBlock.Text = result.Message;
                ErrorBlock.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("FfmpegSetupDialog", "Auto-install failed.", ex);
            ErrorBlock.Text = $"Ошибка установки: {ex.Message}";
            ErrorBlock.IsVisible = true;
        }
        finally
        {
            _isInstalling = false;
            InstallButton.Content = "⬇ Скачать и установить FFmpeg";
            BrowseButton.IsEnabled = true;
            CloseButton.Content = "Позже";
        }
    }

    private void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        _ = BrowseFfmpegAsync();
    }

    private async Task BrowseFfmpegAsync()
    {
        try
        {
            ErrorBlock.IsVisible = false;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите ffmpeg.exe",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("FFmpeg") { Patterns = ["ffmpeg.exe", "*.exe"] }]
            });

            var ffmpegPath = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
                return;

            var siblingProbe = Path.Combine(Path.GetDirectoryName(ffmpegPath)!, "ffprobe.exe");
            string? ffprobePath = File.Exists(siblingProbe) ? siblingProbe : null;

            if (ffprobePath is null)
            {
                var probeFiles = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Рядом с ffmpeg.exe не найден ffprobe.exe — укажите ffprobe.exe",
                    AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("FFprobe") { Patterns = ["ffprobe.exe", "*.exe"] }]
                });
                ffprobePath = probeFiles.FirstOrDefault()?.TryGetLocalPath();
            }

            if (string.IsNullOrWhiteSpace(ffprobePath) || !File.Exists(ffprobePath))
            {
                ErrorBlock.Text = "Для работы также необходим ffprobe.exe. Положите его рядом с ffmpeg.exe или воспользуйтесь автоустановкой.";
                ErrorBlock.IsVisible = true;
                return;
            }

            SetupResult = new FfmpegSetupResult(IsReady: true, CustomFfmpegPath: ffmpegPath, CustomFfprobePath: ffprobePath);
            Close(SetupResult);
        }
        catch (Exception ex)
        {
            AppLogger.Error("FfmpegSetupDialog", "Manual browse failed.", ex);
            ErrorBlock.Text = $"Ошибка выбора файла: {ex.Message}";
            ErrorBlock.IsVisible = true;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            _installCts?.Cancel();
            return;
        }
        Close(null);
    }
}
