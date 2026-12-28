using System.Text;
using System.Text.Json;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

/// <summary>
/// Persists application settings atomically in %LocalAppData%\ClipCutter\settings.json.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly Lock _ioLock = new();
    public string SettingsFilePath { get; }

    public SettingsService(string? customSettingsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customSettingsPath))
        {
            SettingsFilePath = Path.GetFullPath(customSettingsPath);
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = string.IsNullOrWhiteSpace(localAppData)
                ? AppContext.BaseDirectory
                : Path.Combine(localAppData, "ClipCutter");
            SettingsFilePath = Path.Combine(root, "settings.json");
        }
    }

    public AppSettings Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(SettingsFilePath))
                return AppSettings.CreateDefaults();

            try
            {
                var json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (parsed is null)
                    return AppSettings.CreateDefaults();

                Normalize(parsed);
                return parsed;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Settings", $"Failed to parse settings file '{SettingsFilePath}'; backing up and resetting to defaults.", ex);
                TryBackupCorruptFileUnsafe();
                return AppSettings.CreateDefaults();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Normalize(settings);

        lock (_ioLock)
        {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tempPath = $"{SettingsFilePath}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(settings, JsonOpts);

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, SettingsFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Settings", $"Atomic save failed for '{SettingsFilePath}'.", ex);
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (Exception delEx) { AppLogger.Debug("Settings", $"Temp cleanup failed: {delEx.Message}"); }
                throw;
            }
        }
    }

    private static void Normalize(AppSettings s)
    {
        s.WatchedFolders ??= [];
        s.WatchedFolders = s.WatchedFolders
            .Where(f => f is not null && !string.IsNullOrWhiteSpace(f.Path))
            .GroupBy(f => Path.TrimEndingDirectorySeparator(f.Path.Trim()), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                first.Path = Path.TrimEndingDirectorySeparator(first.Path.Trim());
                return first;
            })
            .ToList();

        if (string.IsNullOrWhiteSpace(s.OutputDirectory))
            s.OutputDirectory = RecentClipsService.GetDefaultOutputFolder();

        s.MaxRecentVideos = Math.Clamp(s.MaxRecentVideos, 20, 2000);
        s.Volume = Math.Clamp(s.Volume, 0, 100);
    }

    private void TryBackupCorruptFileUnsafe()
    {
        try
        {
            var backupPath = $"{SettingsFilePath}.corrupt_{DateTime.Now:yyyyMMdd_HHmmss}";
            File.Copy(SettingsFilePath, backupPath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Settings", $"Backup of corrupt settings failed: {ex.Message}");
        }
    }
}
