using System.Text.Json;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public sealed class HistoryStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly string _historyFilePath;

    public HistoryStore(string? historyFilePath = null)
    {
        _historyFilePath = historyFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClipCutter", "history.json");
    }

    public async Task<IReadOnlyList<ExportResult>> LoadAsync(CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(_historyFilePath))
                return Array.Empty<ExportResult>();

            var json = await File.ReadAllTextAsync(_historyFilePath, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<ExportResult>>(json, JsonOpts) ?? [];
        }
        catch (Exception ex)
        {
            AppLogger.Warn("HistoryStore", $"Failed to load history from '{_historyFilePath}'.", ex);
            return Array.Empty<ExportResult>();
        }
    }

    public async Task AppendAsync(ExportResult result, int maxEntries = 200, CancellationToken ct = default)
    {
        try
        {
            var list = (await LoadAsync(ct).ConfigureAwait(false)).ToList();
            list.Insert(0, result);
            if (list.Count > maxEntries)
                list.RemoveRange(maxEntries, list.Count - maxEntries);

            var dir = Path.GetDirectoryName(_historyFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(list, JsonOpts);
            await File.WriteAllTextAsync(_historyFilePath, json, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("HistoryStore", $"Failed to append history to '{_historyFilePath}'.", ex);
        }
    }
}
