using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class SettingsAndScannerTests
{
    [Fact]
    public void SettingsService_SavesAtomicallyAndLoadsRoundTrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_settings_{Guid.NewGuid():N}");
        var path = Path.Combine(tempDir, "settings.json");
        try
        {
            var svc = new SettingsService(path);
            var settings = AppSettings.CreateDefaults();
            settings.FirstRunCompleted = true;
            settings.OutputDirectory = Path.Combine(tempDir, "Out");
            settings.RecentSortOrder = RecentSortOrder.SizeLargestFirst;
            settings.WatchedFolders =
            [
                new WatchedFolderConfig { Path = Path.Combine(tempDir, "FolderA"), IncludeSubfolders = true, IsEnabled = true },
                new WatchedFolderConfig { Path = Path.Combine(tempDir, "FolderB"), IncludeSubfolders = false, IsEnabled = false }
            ];

            svc.Save(settings);
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            var loaded = svc.Load();
            Assert.True(loaded.FirstRunCompleted);
            Assert.Equal(RecentSortOrder.SizeLargestFirst, loaded.RecentSortOrder);
            Assert.Equal(2, loaded.WatchedFolders.Count);
            Assert.True(loaded.WatchedFolders[0].IncludeSubfolders);
            Assert.False(loaded.WatchedFolders[1].IncludeSubfolders);
            Assert.False(loaded.WatchedFolders[1].IsEnabled);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsService_CorruptJson_BacksUpAndFallsBackToDefaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "settings.json");
        try
        {
            File.WriteAllText(path, "{ not valid json !!!");
            var svc = new SettingsService(path);
            var loaded = svc.Load();

            Assert.NotNull(loaded);
            Assert.False(loaded.FirstRunCompleted);
            Assert.NotEmpty(Directory.GetFiles(tempDir, "settings.json.corrupt_*"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RecentClipsService_ScansMultiFoldersWithSubfolderOptionExclusionAndSorting()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cc_scan_{Guid.NewGuid():N}");
        var folderA = Path.Combine(root, "GameClips");
        var folderASub = Path.Combine(folderA, "Valorant");
        var folderB = Path.Combine(root, "ScreenRec");
        var folderBSub = Path.Combine(folderB, "Archive");
        var folderDisabled = Path.Combine(root, "Disabled");
        var outDir = Path.Combine(folderA, "Output");

        Directory.CreateDirectory(folderASub);
        Directory.CreateDirectory(folderBSub);
        Directory.CreateDirectory(folderDisabled);
        Directory.CreateDirectory(outDir);

        try
        {
            void MakeStubVideo(string p, int sizeKb, DateTime mtime)
            {
                File.WriteAllBytes(p, new byte[sizeKb * 1024]);
                File.SetLastWriteTime(p, mtime);
            }

            var t0 = new DateTime(2026, 12, 1, 10, 0, 0);
            MakeStubVideo(Path.Combine(folderA, "a_root.mp4"), 20, t0.AddMinutes(10));
            MakeStubVideo(Path.Combine(folderASub, "a_sub.mkv"), 50, t0.AddMinutes(30));
            MakeStubVideo(Path.Combine(outDir, "exported.mp4"), 40, t0.AddMinutes(50)); // must be excluded
            MakeStubVideo(Path.Combine(folderB, "b_root.mov"), 10, t0.AddMinutes(20));
            MakeStubVideo(Path.Combine(folderBSub, "b_sub_ignored.mp4"), 80, t0.AddMinutes(40)); // IncludeSubfolders=false
            MakeStubVideo(Path.Combine(folderDisabled, "disabled.mp4"), 90, t0.AddMinutes(60)); // IsEnabled=false

            var configs = new List<WatchedFolderConfig>
            {
                new() { Path = folderA, IncludeSubfolders = true, IsEnabled = true },
                new() { Path = folderB, IncludeSubfolders = false, IsEnabled = true },
                new() { Path = folderDisabled, IncludeSubfolders = true, IsEnabled = false }
            };

            var svc = new RecentClipsService();

            // 1. Default newest first
            var newest = await svc.ScanFoldersAsync(configs, excludedOutputDir: outDir, maxItems: 50, RecentSortOrder.DateNewestFirst);
            Assert.Equal(3, newest.Count);
            Assert.Equal(["a_sub.mkv", "b_root.mov", "a_root.mp4"], newest.Select(x => x.FileName).ToArray());

            // 2. Size largest first
            var bySize = await svc.ScanFoldersAsync(configs, excludedOutputDir: outDir, maxItems: 50, RecentSortOrder.SizeLargestFirst);
            Assert.Equal(["a_sub.mkv", "a_root.mp4", "b_root.mov"], bySize.Select(x => x.FileName).ToArray());

            // 3. Name ascending
            var byName = await svc.ScanFoldersAsync(configs, excludedOutputDir: outDir, maxItems: 50, RecentSortOrder.NameAsc);
            Assert.Equal(["a_root.mp4", "a_sub.mkv", "b_root.mov"], byName.Select(x => x.FileName).ToArray());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
