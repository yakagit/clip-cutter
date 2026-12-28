using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed class RecentClipsService
{
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".ts", ".m4v", ".flv", ".wmv", ".mts", ".m2ts", ".mpg", ".mpeg", ".ogv", ".3gp"
    };

    private static readonly HashSet<string> IgnoredFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cache", ".git", "node_modules", "$RECYCLE.BIN", "System Volume Information"
    };

    public static string GetDefaultVideosFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!string.IsNullOrWhiteSpace(videos) && Directory.Exists(videos))
            return videos;

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrWhiteSpace(profile) ? profile : AppContext.BaseDirectory;
    }

    public static string GetDefaultOutputFolder()
    {
        var videos = GetDefaultVideosFolder();
        return Path.Combine(videos, "ClipCutter Output");
    }

    /// <summary>
    /// Discovers existing common Windows video folders (Videos, Captures, Downloads, etc.) for First-Run Wizard suggestions.
    /// </summary>
    public static IReadOnlyList<WatchedFolderConfig> DiscoverSuggestedFolders()
    {
        var list = new List<WatchedFolderConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path, string? label = null, bool enabled = true)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (seen.Add(full))
            {
                list.Add(new WatchedFolderConfig
                {
                    Path = full,
                    IncludeSubfolders = true,
                    IsEnabled = enabled,
                    Label = label
                });
            }
        }

        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        TryAdd(videos, "Видео", enabled: true);

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        TryAdd(desktop, "Рабочий стол", enabled: false);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
            TryAdd(Path.Combine(profile, "Downloads"), "Загрузки", enabled: false);

        return list;
    }

    public Task<IReadOnlyList<RecentClipItem>> ScanAsync(
        string? rootDir = null,
        int maxItems = 60,
        string? excludedOutputDir = null,
        bool includeSubfolders = true,
        CancellationToken ct = default)
    {
        var folder = new WatchedFolderConfig
        {
            Path = rootDir ?? GetDefaultVideosFolder(),
            IncludeSubfolders = includeSubfolders,
            IsEnabled = true
        };

        return ScanFoldersAsync([folder], excludedOutputDir, maxItems, RecentSortOrder.DateNewestFirst, ct);
    }

    public Task<IReadOnlyList<RecentClipItem>> ScanFoldersAsync(
        IReadOnlyList<WatchedFolderConfig> folders,
        string? excludedOutputDir = null,
        int maxItems = 200,
        RecentSortOrder sortOrder = RecentSortOrder.DateNewestFirst,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<RecentClipItem>>(() =>
        {
            if (folders is null || folders.Count == 0)
                return Array.Empty<RecentClipItem>();

            string? normalizedExcluded = null;
            if (!string.IsNullOrWhiteSpace(excludedOutputDir))
            {
                try { normalizedExcluded = Path.TrimEndingDirectorySeparator(Path.GetFullPath(excludedOutputDir)); }
                catch (Exception ex) { AppLogger.Debug("RecentClips", $"Invalid excluded path '{excludedOutputDir}': {ex.Message}"); }
            }

            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<RecentClipItem>();

            foreach (var cfg in folders)
            {
                ct.ThrowIfCancellationRequested();
                if (!cfg.IsEnabled || string.IsNullOrWhiteSpace(cfg.Path) || !Directory.Exists(cfg.Path))
                    continue;

                ScanSingleRoot(cfg, normalizedExcluded, seenFiles, items, ct);
            }

            IEnumerable<RecentClipItem> sorted = sortOrder switch
            {
                RecentSortOrder.DateOldestFirst => items.OrderBy(i => i.LastWriteTime),
                RecentSortOrder.NameAsc => items.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase),
                RecentSortOrder.SizeLargestFirst => items.OrderByDescending(i => i.SizeBytes),
                _ => items.OrderByDescending(i => i.LastWriteTime)
            };

            return sorted.Take(Math.Max(1, maxItems)).ToList();
        }, ct);
    }

    private static void ScanSingleRoot(
        WatchedFolderConfig cfg,
        string? normalizedExcluded,
        HashSet<string> seenFiles,
        List<RecentClipItem> items,
        CancellationToken ct)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cfg.Path));
        var rootLabel = cfg.DisplayLabel;

        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((rootFull, 0));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = stack.Pop();

            if (!visitedDirs.Add(dir))
                continue;

            if (normalizedExcluded is not null &&
                (dir.Equals(normalizedExcluded, StringComparison.OrdinalIgnoreCase) ||
                 dir.StartsWith(normalizedExcluded + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch (Exception ex)
            {
                AppLogger.Debug("RecentClips", $"Cannot enumerate files in '{dir}': {ex.Message}");
                continue;
            }

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!SupportedExtensions.Contains(ext)) continue;

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length < 4096) continue;
                    if (!seenFiles.Add(fi.FullName)) continue;

                    var folder = Path.GetFileName(dir);
                    items.Add(new RecentClipItem(
                        FilePath: fi.FullName,
                        FileName: fi.Name,
                        FolderName: string.Equals(dir, rootFull, StringComparison.OrdinalIgnoreCase) ? rootLabel : folder,
                        SizeBytes: fi.Length,
                        LastWriteTime: fi.LastWriteTime,
                        RootFolderPath: rootFull,
                        RootFolderLabel: rootLabel));
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("RecentClips", $"Skipping file '{file}': {ex.Message}");
                }
            }

            if (!cfg.IncludeSubfolders || depth >= 6) continue;

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var di = new DirectoryInfo(sub);
                    // Protect against reparse point / symlink / junction cycles
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    if (IgnoredFolderNames.Contains(di.Name))
                        continue;

                    // Resolve link target safety just in case
                    var fullSub = Path.TrimEndingDirectorySeparator(di.FullName);
                    if (!visitedDirs.Contains(fullSub))
                        stack.Push((fullSub, depth + 1));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("RecentClips", $"Cannot enumerate subdirs in '{dir}': {ex.Message}");
            }
        }
    }
}
