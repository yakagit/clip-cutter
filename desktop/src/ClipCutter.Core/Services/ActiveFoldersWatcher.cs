using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

/// <summary>
/// Watches all active video folders using FileSystemWatcher with debouncing so
/// the main video list auto-refreshes when new recordings are created, renamed, or deleted.
/// </summary>
public sealed class ActiveFoldersWatcher : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private Timer? _debounceTimer;
    private readonly int _debounceMs;
    private bool _disposed;

    public event Action? FoldersChanged;

    public ActiveFoldersWatcher(int debounceMs = 700)
    {
        _debounceMs = Math.Clamp(debounceMs, 150, 5000);
    }

    public void UpdateFolders(IReadOnlyList<WatchedFolderConfig> folders, bool enabled)
    {
        lock (_lock)
        {
            if (_disposed) return;
            ClearWatchersUnsafe();

            if (!enabled || folders is null)
                return;

            foreach (var folder in folders)
            {
                if (!folder.IsEnabled || string.IsNullOrWhiteSpace(folder.Path) || !Directory.Exists(folder.Path))
                    continue;

                try
                {
                    var fsw = new FileSystemWatcher(folder.Path)
                    {
                        IncludeSubdirectories = folder.IncludeSubfolders,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.DirectoryName,
                        EnableRaisingEvents = true
                    };
                    fsw.Created += OnFileSystemEvent;
                    fsw.Deleted += OnFileSystemEvent;
                    fsw.Renamed += OnRenamedEvent;
                    fsw.Error += OnWatcherError;
                    _watchers.Add(fsw);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("FolderWatcher", $"Failed to watch folder '{folder.Path}'.", ex);
                }
            }
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (IsRelevantPath(e.FullPath))
            TriggerDebounced();
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (IsRelevantPath(e.FullPath) || IsRelevantPath(e.OldFullPath))
            TriggerDebounced();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        AppLogger.Warn("FolderWatcher", "FileSystemWatcher buffer overflow or error; scheduling full refresh.", e.GetException());
        TriggerDebounced();
    }

    private static bool IsRelevantPath(string path)
    {
        var ext = Path.GetExtension(path);
        // Either a supported video extension or a directory event (no extension)
        return string.IsNullOrEmpty(ext) || RecentClipsService.SupportedExtensions.Contains(ext);
    }

    private void TriggerDebounced()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ =>
            {
                try { FoldersChanged?.Invoke(); }
                catch (Exception ex) { AppLogger.Warn("FolderWatcher", "FoldersChanged callback error.", ex); }
            }, null, _debounceMs, Timeout.Infinite);
        }
    }

    private void ClearWatchersUnsafe()
    {
        foreach (var fsw in _watchers)
        {
            try
            {
                fsw.EnableRaisingEvents = false;
                fsw.Created -= OnFileSystemEvent;
                fsw.Deleted -= OnFileSystemEvent;
                fsw.Renamed -= OnRenamedEvent;
                fsw.Error -= OnWatcherError;
                fsw.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.Debug("FolderWatcher", $"Dispose watcher warning: {ex.Message}");
            }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            ClearWatchersUnsafe();
        }
    }
}
