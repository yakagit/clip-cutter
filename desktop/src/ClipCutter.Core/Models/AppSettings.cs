using System.Text.Json.Serialization;
using ClipCutter.Core.Services;

namespace ClipCutter.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RecentSortOrder
{
    DateNewestFirst,
    DateOldestFirst,
    NameAsc,
    SizeLargestFirst
}

public sealed class WatchedFolderConfig
{
    public string Path { get; set; } = string.Empty;
    public bool IncludeSubfolders { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public string? Label { get; set; }

    [JsonIgnore]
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

    public WatchedFolderConfig Clone() => new()
    {
        Path = Path,
        IncludeSubfolders = IncludeSubfolders,
        IsEnabled = IsEnabled,
        Label = Label
    };
}

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public bool FirstRunCompleted { get; set; }
    public List<WatchedFolderConfig> WatchedFolders { get; set; } = [];
    public string OutputDirectory { get; set; } = string.Empty;
    public bool ExcludeOutputDirectoryFromScan { get; set; } = true;
    public bool AutoRefreshFolders { get; set; } = true;
    public int MaxRecentVideos { get; set; } = 200;
    public RecentSortOrder RecentSortOrder { get; set; } = RecentSortOrder.DateNewestFirst;
    public string? CustomFfmpegPath { get; set; }
    public string? CustomFfprobePath { get; set; }
    public string? CustomLibMpvPath { get; set; }
    public bool PreferHardwareEncoding { get; set; } = true;
    public bool LoopRangeEnabled { get; set; } = true;
    public double Volume { get; set; } = 85;
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public bool IncludePrereleaseUpdates { get; set; } = false;
    public string? SkippedUpdateVersion { get; set; }

    public static AppSettings CreateDefaults()
    {
        var defaultVideos = RecentClipsService.GetDefaultVideosFolder();
        return new AppSettings
        {
            SchemaVersion = 1,
            FirstRunCompleted = false,
            WatchedFolders =
            [
                new WatchedFolderConfig
                {
                    Path = defaultVideos,
                    IncludeSubfolders = true,
                    IsEnabled = true
                }
            ],
            OutputDirectory = RecentClipsService.GetDefaultOutputFolder(),
            ExcludeOutputDirectoryFromScan = true,
            AutoRefreshFolders = true,
            MaxRecentVideos = 200,
            RecentSortOrder = RecentSortOrder.DateNewestFirst,
            PreferHardwareEncoding = true,
            LoopRangeEnabled = true,
            Volume = 85,
            CheckForUpdatesOnStartup = true,
            IncludePrereleaseUpdates = false,
            SkippedUpdateVersion = null
        };
    }

    public AppSettings Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        FirstRunCompleted = FirstRunCompleted,
        WatchedFolders = WatchedFolders.Select(f => f.Clone()).ToList(),
        OutputDirectory = OutputDirectory,
        ExcludeOutputDirectoryFromScan = ExcludeOutputDirectoryFromScan,
        AutoRefreshFolders = AutoRefreshFolders,
        MaxRecentVideos = MaxRecentVideos,
        RecentSortOrder = RecentSortOrder,
        CustomFfmpegPath = CustomFfmpegPath,
        CustomFfprobePath = CustomFfprobePath,
        CustomLibMpvPath = CustomLibMpvPath,
        PreferHardwareEncoding = PreferHardwareEncoding,
        LoopRangeEnabled = LoopRangeEnabled,
        Volume = Volume,
        CheckForUpdatesOnStartup = CheckForUpdatesOnStartup,
        IncludePrereleaseUpdates = IncludePrereleaseUpdates,
        SkippedUpdateVersion = SkippedUpdateVersion
    };
}
