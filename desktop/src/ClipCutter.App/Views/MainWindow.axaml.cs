using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.ViewModels;

namespace ClipCutter.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;
    private CancellationTokenSource? _updateCheckCts;

    public MainWindow()
    {
        InitializeComponent();

        Timeline.ScrubRequested += (sec, isFinal) => Vm?.HandleScrub(sec, isFinal);
        Timeline.InChanged += sec => Vm?.HandleInChanged(sec);
        Timeline.OutChanged += sec => Vm?.HandleOutChanged(sec);
        Timeline.SelectedTrackChanged += id => Vm?.SelectAudioTrack(id);
        Timeline.TrackMuteToggled += id => Vm?.ToggleTrackMute(id);
        Timeline.TrackSoloToggled += id => Vm?.ToggleTrackSolo(id);
        Timeline.TrackRemoveOrResetRequested += id => Vm?.RemoveOrResetAudioTrack(id);
        Timeline.TrackVolumeDeltaRequested += (id, delta) => Vm?.AdjustTrackVolumeDelta(id, delta);
        Timeline.TrackTimingChanged += (id, sStart, sEnd, tlStart, isFinal) => Vm?.HandleTrackTimingChanged(id, sStart, sEnd, tlStart, isFinal);
        Timeline.TrackMuteRangeAdded += (id, s1, s2) => Vm?.AddMuteRangeToTrack(id, s1, s2);
        Timeline.TrackMuteRangeRemovedAt += (id, sec) => Vm?.RemoveMuteRangeFromTrackAt(id, sec);

        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        Opened += OnWindowOpened;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (Vm is null) return;
        Vm.ErrorDialogRequested += ShowError;
        Vm.FfmpegRecoveryRequested += HandleFfmpegRecoveryAsync;
        Vm.AppShutdownRequested += OnAppShutdownRequested;
        RunSafeAsync(async () =>
        {
            if (Vm.NeedsFirstRunWizard)
                await OpenFirstRunWizardAsync();

            _updateCheckCts?.Cancel();
            _updateCheckCts?.Dispose();
            _updateCheckCts = new CancellationTokenSource();
            var updateTask = Vm.CheckForUpdatesOnStartupAsync(_updateCheckCts.Token);

            await Vm.InitializeAsync();
            await updateTask;
        }, "Инициализация приложения");
    }

    private async Task<bool> HandleFfmpegRecoveryAsync(FfmpegMissingException? missingEx)
    {
        if (Vm is null) return false;
        var dlg = new FfmpegSetupDialogWindow(missingEx);
        var result = await dlg.ShowDialog<FfmpegSetupResult?>(this);
        if (result?.IsReady != true)
            return false;

        if (!string.IsNullOrWhiteSpace(result.CustomFfmpegPath) || !string.IsNullOrWhiteSpace(result.CustomFfprobePath))
        {
            var updated = Vm.CurrentSettings.Clone();
            updated.CustomFfmpegPath = result.CustomFfmpegPath;
            updated.CustomFfprobePath = result.CustomFfprobePath;
            Vm.ApplySettings(updated, persist: true);
        }
        else
        {
            FfmpegLocator.Locate(forceRefresh: true);
            Vm.RefreshToolStatusSummary();
            await Vm.DetectHardwareAsync(forceRefresh: true);
        }

        Vm.StatusMessage = "FFmpeg готов к работе.";
        return FfmpegLocator.Locate(forceRefresh: true).HasFfmpegPair;
    }

    private void OnInstallFfmpegBannerClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            await HandleFfmpegRecoveryAsync(null);
        }, "Установка FFmpeg");

    private void OnOpenToolsSettingsClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(() => OpenSettingsDialogAsync(initialTabIndex: 2), "Настройки инструментов");

    private async Task OpenFirstRunWizardAsync()
    {
        if (Vm is null) return;
        var wizard = new FirstRunWizardWindow(Vm.CurrentSettings);
        var updated = await wizard.ShowDialog<AppSettings?>(this);
        if (updated is not null)
            Vm.ApplySettings(updated, persist: true);
    }

    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(() => OpenSettingsDialogAsync(initialTabIndex: 0), "Настройки приложения");

    private async Task OpenSettingsDialogAsync(int initialTabIndex)
    {
        if (Vm is null) return;
        var dlg = new SettingsWindow(Vm.CurrentSettings, initialTabIndex);
        var updated = await dlg.ShowDialog<AppSettings?>(this);
        if (dlg.AppShutdownRequested)
        {
            Close();
            return;
        }
        if (updated is not null)
        {
            Vm.ApplySettings(updated, persist: true);
            Vm.StatusMessage = "Настройки сохранены.";
        }
        else if (dlg.LaunchWizardRequested)
        {
            await OpenFirstRunWizardAsync();
        }
    }

    private void OnAppShutdownRequested() => Close();

    private void OnEditBlurClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            if (Vm is not { CanEditBlur: true, CurrentVideo: { } source } vm) return;
            if (!FfmpegLocator.Locate().HasFfmpegPair && !await HandleFfmpegRecoveryAsync(null)) return;
            vm.Player.Pause();
            var dialog = new BlurWindow(source, vm.BlurRegions, vm.CurrentSec, vm.InSec, vm.OutSec);
            var result = await dialog.ShowDialog<BlurRegion[]?>(this);
            if (result is not null && vm.CurrentVideo == source) vm.ApplyBlurRegions(result);
        }, "Размытие");

    private void OnOpenComposeClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            if (!FfmpegLocator.Locate().HasFfmpegPair)
            {
                var recovered = await HandleFfmpegRecoveryAsync(null);
                if (!recovered) return;
            }
            Vm.Player.Pause();
            var dlg = new ComposeWindow(
                outputDirectory: Vm.OutputDirectory,
                preferHardware: Vm.CurrentSettings.PreferHardwareEncoding,
                currentEditorVideo: Vm.CurrentVideo,
                editorInSec: Vm.InSec,
                editorOutSec: Vm.OutSec,
                regions: Vm.BlurRegions,
                onExportCompleted: res => RunSafeAsync(() => Vm.RecordComposeExportAsync(res), "Сохранение истории композиции"));
            await dlg.ShowDialog(this);
        }, "Склейка и наложение видео");

    private void OnAddExternalAudioClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            if (!Vm.HasVideo)
            {
                Vm.StatusMessage = "Сначала откройте видеофайл, затем добавляйте аудиодорожки.";
                return;
            }

            if (!FfmpegLocator.Locate().HasFfmpegPair && !await HandleFfmpegRecoveryAsync(null))
                return;

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите аудиофайлы для добавления на дорожки",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("Аудиофайлы")
                    {
                        Patterns = ["*.mp3", "*.wav", "*.flac", "*.m4a", "*.aac", "*.ogg", "*.opus", "*.wma", "*.mka", "*.aiff"]
                    },
                    new FilePickerFileType("Видеофайлы (извлечь звук)")
                    {
                        Patterns = ["*.mp4", "*.mkv", "*.mov", "*.webm", "*.avi", "*.ts"]
                    },
                    FilePickerFileTypes.All
                ]
            });

            var paths = files
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToList();

            if (paths.Count > 0)
                await Vm.AddExternalAudioFilesAsync(paths);
        }, "Добавление аудиодорожки");

    private void OnAddActiveFolderClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Добавить активную папку с видеофайлами",
                AllowMultiple = true
            });
            foreach (var f in folders)
            {
                var path = f.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                    Vm.AddQuickWatchedFolder(path);
            }
        }, "Добавление активной папки");

    protected override void OnClosed(EventArgs e)
    {
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
        if (Vm is not null)
        {
            Vm.ErrorDialogRequested -= ShowError;
            Vm.FfmpegRecoveryRequested -= HandleFfmpegRecoveryAsync;
            Vm.AppShutdownRequested -= OnAppShutdownRequested;
        }
        base.OnClosed(e);
    }

    private void RunSafeAsync(Func<Task> action, string context)
    {
        _ = RunSafeCoreAsync(action, context);
    }

    private async Task RunSafeCoreAsync(Func<Task> action, string context)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation
        }
        catch (Exception ex)
        {
            AppLogger.Error("MainWindow", $"{context} failed.", ex);
            if (Vm is not null)
                Vm.StatusMessage = $"Ошибка ({context}): {ex.Message}";
            ShowError($"Ошибка: {context}", ex.Message, ex);
        }
    }

    private void ShowError(string title, string summary, Exception? ex)
    {
        if (Application.Current is App app)
        {
            app.ShowErrorDialog(title, summary, ex);
            return;
        }

        var dlg = new ErrorDialogWindow(title, summary, ex);
        _ = dlg.ShowDialog(this);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm is null) return;
        var items = e.DataTransfer.TryGetFiles();
        if (items is null) return;

        var allPaths = items
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        var videoPaths = allPaths
            .Where(p => File.Exists(p) &&
                        RecentClipsService.SupportedExtensions.Contains(Path.GetExtension(p)))
            .ToList();

        var audioPaths = allPaths
            .Where(p => File.Exists(p) &&
                        FfprobeService.SupportedAudioExtensions.Contains(Path.GetExtension(p)))
            .ToList();

        if (videoPaths.Count == 1)
        {
            RunSafeAsync(async () =>
            {
                await Vm.LoadVideoAsync(videoPaths[0]);
                if (audioPaths.Count > 0)
                    await Vm.AddExternalAudioFilesAsync(audioPaths);
            }, "Открытие перетащенного файла");
        }
        else if (videoPaths.Count > 1)
        {
            RunSafeAsync(async () =>
            {
                await Vm.LoadVideoAsync(videoPaths[0]);
                await Vm.EnqueueBatchFilesAsync(videoPaths);
            }, "Добавление перетащенных файлов");
        }
        else if (audioPaths.Count > 0)
        {
            if (Vm.HasVideo)
            {
                RunSafeAsync(() => Vm.AddExternalAudioFilesAsync(audioPaths), "Добавление аудиодорожек");
            }
            else
            {
                Vm.StatusMessage = "Сначала откройте видеофайл, затем перетащите аудио (.mp3, .wav, .flac, .m4a, .opus) для добавления на дорожку.";
            }
        }
        else
        {
            var droppedFolders = allPaths.Where(Directory.Exists).ToList();
            if (droppedFolders.Count > 0)
            {
                foreach (var folder in droppedFolders)
                    Vm.AddQuickWatchedFolder(folder);
            }
            else if (allPaths.Count > 0)
            {
                Vm.StatusMessage = "Неподдерживаемый формат. Перетащите видео (.mp4, .mkv, .mov, .webm), аудио (.mp3, .wav, .flac, .m4a) или папку.";
            }
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;

        // Global shortcuts with Ctrl work even when typing in a TextBox
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.O)
            {
                e.Handled = true;
                RunSafeAsync(OpenFileDialogAsync, "Открытие файла");
                return;
            }
            if (e.Key == Key.E)
            {
                e.Handled = true;
                // Commit any pending edits in In/Out time fields before exporting
                if (InTimeBox is not null) Vm.CommitInTimeText(InTimeBox.Text ?? "");
                if (OutTimeBox is not null) Vm.CommitOutTimeText(OutTimeBox.Text ?? "");
                if (Vm.CanStartExport)
                    RunSafeAsync(() => Vm.ExportNowAsync(), "Экспорт видео");
                return;
            }
            if (e.Key == Key.Z && FocusManager?.GetFocusedElement() is not TextBox)
            {
                e.Handled = true;
                Vm.UndoTimelineCommand.Execute(null);
                return;
            }
            if (e.Key == Key.Y && FocusManager?.GetFocusedElement() is not TextBox)
            {
                e.Handled = true;
                Vm.RedoTimelineCommand.Execute(null);
                return;
            }
        }

        // Ignore single-key transport shortcuts when user is typing in a TextBox
        if (FocusManager?.GetFocusedElement() is TextBox)
            return;

        switch (e.Key)
        {
            case Key.Space:
                Vm.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Left:
                Vm.SeekRelativeCommand.Execute(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -5.0 : -1.0);
                e.Handled = true;
                break;

            case Key.Right:
                Vm.SeekRelativeCommand.Execute(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 5.0 : 1.0);
                e.Handled = true;
                break;

            case Key.OemComma:
                Vm.StepBackwardCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.OemPeriod:
                Vm.StepForwardCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.I:
                Vm.SetInAtPlayheadCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.O:
                Vm.SetOutAtPlayheadCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.L:
                Vm.ToggleLoopRangeCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.M:
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && Vm.SelectedAudioTrackId is { } selId)
                {
                    Vm.ToggleTrackMute(selId);
                    e.Handled = true;
                }
                else if (Vm.HasSelectedAudioTrack)
                {
                    Vm.MuteSelectionOnTrackCommand.Execute(null);
                    e.Handled = true;
                }
                break;
        }
    }

    private void OnOpenFileClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(OpenFileDialogAsync, "Открытие файла");

    private async Task OpenFileDialogAsync()
    {
        if (Vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите видеофайл",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Видеофайлы")
                {
                    Patterns = ["*.mp4", "*.mkv", "*.mov", "*.avi", "*.webm", "*.ts", "*.m4v", "*.flv", "*.wmv", "*.mts", "*.m2ts"]
                },
                FilePickerFileTypes.All
            ]
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            await Vm.LoadVideoAsync(path);
    }

    private void OnBatchAddFilesClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите видеофайлы для пакетного сжатия",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("Видеофайлы")
                    {
                        Patterns = ["*.mp4", "*.mkv", "*.mov", "*.avi", "*.webm", "*.ts", "*.m4v", "*.flv", "*.wmv", "*.mts"]
                    },
                    FilePickerFileTypes.All
                ]
            });

            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
            if (paths.Count > 0)
                await Vm.EnqueueBatchFilesAsync(paths);
        }, "Добавление файлов в пакетную очередь");

    private void OnPickOutputFolderClick(object? sender, RoutedEventArgs e) =>
        RunSafeAsync(async () =>
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку сохранения видео",
                AllowMultiple = false
            });
            var path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                Vm.OutputDirectory = path;
        }, "Выбор папки вывода");

    private void OnRecentClipSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (Vm is null) return;
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is RecentClipItem clip)
        {
            RunSafeAsync(() => Vm.LoadVideoAsync(clip.FilePath), $"Открытие {clip.FileName}");
        }
    }

    private void OnOutputNameKeyDown(object? sender, KeyEventArgs e) => Vm?.MarkOutputNameEdited();

    private void OnInTimeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox tb)
        {
            Vm?.CommitInTimeText(tb.Text ?? "");
            Focus();
        }
    }

    private void OnInTimeLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
            Vm?.CommitInTimeText(tb.Text ?? "");
    }

    private void OnOutTimeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox tb)
        {
            Vm?.CommitOutTimeText(tb.Text ?? "");
            Focus();
        }
    }

    private void OnOutTimeLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
            Vm?.CommitOutTimeText(tb.Text ?? "");
    }
}
