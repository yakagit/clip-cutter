using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClipCutter.Core.Services;

public sealed partial record SemanticVersion(
    int Major,
    int Minor,
    int Patch,
    string? Prerelease = null) : IComparable<SemanticVersion>
{
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    [GeneratedRegex(@"^v?(?<maj>0|[1-9]\d*)\.(?<min>0|[1-9]\d*)\.(?<pat>0|[1-9]\d*)(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$", RegexOptions.Compiled)]
    private static partial Regex SemVerRegex();

    public static bool TryParse(string? raw, out SemanticVersion? version, bool allowVPrefix = true)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (!allowVPrefix && (trimmed.StartsWith('v') || trimmed.StartsWith('V')))
            return false;
        if (trimmed.StartsWith('V'))
            return false;

        var m = SemVerRegex().Match(trimmed);
        if (!m.Success)
            return false;

        if (!int.TryParse(m.Groups["maj"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var maj) ||
            !int.TryParse(m.Groups["min"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var min) ||
            !int.TryParse(m.Groups["pat"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pat))
        {
            return false;
        }

        var pre = m.Groups["pre"].Success ? m.Groups["pre"].Value : null;
        version = new SemanticVersion(maj, min, pat, pre);
        return true;
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null) return 1;
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        // Per SemVer 2.0.0: stable > prerelease
        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        var leftParts = Prerelease!.Split('.');
        var rightParts = other.Prerelease!.Split('.');
        var len = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < len; i++)
        {
            var lNumOk = int.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var lNum);
            var rNumOk = int.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var rNum);
            if (lNumOk && rNumOk)
            {
                c = lNum.CompareTo(rNum);
                if (c != 0) return c;
            }
            else if (lNumOk != rNumOk)
            {
                // Numeric identifiers always have lower precedence than non-numeric
                return lNumOk ? -1 : 1;
            }
            else
            {
                c = string.CompareOrdinal(leftParts[i], rightParts[i]);
                if (c != 0) return c;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public override string ToString() => IsPrerelease ? $"{Major}.{Minor}.{Patch}-{Prerelease}" : $"{Major}.{Minor}.{Patch}";
}

public enum UpdateCheckStatus
{
    NotConfigured,
    UpToDate,
    UpdateAvailable,
    SkippedByUser,
    IncompleteRelease,
    RateLimited,
    NetworkError,
    InvalidResponse
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    string? ReleaseTag = null,
    string? ReleaseUrl = null,
    string? ReleaseNotes = null,
    string? Message = null,
    TimeSpan? RetryAfter = null);

public sealed class UpdateStateCache
{
    public DateTimeOffset? LastCheckedUtc { get; set; }
    public string? ETag { get; set; }
    public string? CachedTagName { get; set; }
    public string? CachedReleaseNotes { get; set; }
    public bool CachedHasWinX64Asset { get; set; }
}

public interface IUpdateService
{
    string CurrentVersionText { get; }
    string? ConfiguredRepository { get; }
    Task<UpdateCheckResult> CheckAsync(
        string? skippedVersion = null,
        bool manualCheck = false,
        CancellationToken ct = default);
}

public sealed partial class GitHubReleaseService : IUpdateService, IDisposable
{
    private static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled)]
    private static partial Regex RepoSlugRegex();

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _stateFilePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemanticVersion _currentVersion;

    public string CurrentVersionText => _currentVersion.ToString();
    public string? ConfiguredRepository { get; }

    public GitHubReleaseService(
        string? repositorySlug = null,
        string? currentVersionOverride = null,
        HttpMessageHandler? httpMessageHandler = null,
        string? stateFilePath = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? timeout = null)
    {
        var rawRepo = repositorySlug ?? ReadConfiguredRepositoryFromAssembly();
        ConfiguredRepository = !string.IsNullOrWhiteSpace(rawRepo) && RepoSlugRegex().IsMatch(rawRepo.Trim())
            ? rawRepo.Trim()
            : null;

        var rawVer = currentVersionOverride ?? ReadCurrentVersionFromAssembly();
        _currentVersion = SemanticVersion.TryParse(rawVer, out var parsed) && parsed is not null
            ? parsed
            : new SemanticVersion(1, 0, 0);

        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _stateFilePath = stateFilePath ?? GetDefaultStateFilePath();

        _ownsHttpClient = true;
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient();
        _httpClient.Timeout = timeout ?? TimeSpan.FromSeconds(5);
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClipCutter", _currentVersion.ToString()));
        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
    }

    public static string ReadCurrentVersionFromAssembly()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(GitHubReleaseService).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (SemanticVersion.TryParse(infoVer, out var parsed) && parsed is not null)
            return parsed.ToString();

        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.0.0";
    }

    public static string? ReadConfiguredRepositoryFromAssembly()
    {
        var envOverride = Environment.GetEnvironmentVariable("CLIPCUTTER_GITHUB_REPO");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return envOverride.Trim();

        foreach (var asm in new[] { Assembly.GetEntryAssembly(), typeof(GitHubReleaseService).Assembly })
        {
            if (asm is null) continue;
            var meta = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => string.Equals(a.Key, "ClipCutter.GitHubRepo", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(meta?.Value))
                return meta.Value.Trim();
        }

        return null;
    }

    public async Task<UpdateCheckResult> CheckAsync(
        string? skippedVersion = null,
        bool manualCheck = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredRepository))
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.NotConfigured,
                CurrentVersion: CurrentVersionText,
                Message: "Репозиторий обновлений не задан для этой локальной сборки.");
        }

        var cache = LoadState();
        var now = _clock();

        // For automatic startup checks, respect 24h interval and remind from cached release metadata if already known
        if (!manualCheck &&
            cache.LastCheckedUtc.HasValue &&
            now - cache.LastCheckedUtc.Value < AutoCheckInterval)
        {
            return EvaluateCachedRelease(cache, skippedVersion, manualCheck: false);
        }

        var apiUrl = $"https://api.github.com/repos/{ConfiguredRepository}/releases/latest";
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        if (!string.IsNullOrWhiteSpace(cache.ETag))
            req.Headers.TryAddWithoutValidation("If-None-Match", cache.ETag);

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Updates", $"Update check network/timeout error: {ex.Message}");
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.NetworkError,
                CurrentVersion: CurrentVersionText,
                Message: "Не удалось подключиться к GitHub для проверки обновлений.");
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.NotModified && !string.IsNullOrWhiteSpace(cache.CachedTagName))
            {
                cache.LastCheckedUtc = now;
                SaveState(cache);
                return EvaluateCachedRelease(cache, skippedVersion, manualCheck);
            }

            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var retryAfter = ParseRetryAfter(resp, now);
                var waitNote = retryAfter.HasValue
                    ? $" Повторите через {Math.Max(1, (int)Math.Ceiling(retryAfter.Value.TotalMinutes))} мин."
                    : "";
                return new UpdateCheckResult(
                    Status: UpdateCheckStatus.RateLimited,
                    CurrentVersion: CurrentVersionText,
                    Message: $"Достигнут лимит запросов GitHub API ({(int)resp.StatusCode}).{waitNote}",
                    RetryAfter: retryAfter);
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    Status: UpdateCheckStatus.NetworkError,
                    CurrentVersion: CurrentVersionText,
                    Message: "Стабильные релизы в репозитории GitHub пока не опубликованы (404).");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    Status: UpdateCheckStatus.NetworkError,
                    CurrentVersion: CurrentVersionText,
                    Message: $"GitHub вернул ошибку HTTP {(int)resp.StatusCode}.");
            }

            string body;
            try
            {
                body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpdateCheckResult(
                    Status: UpdateCheckStatus.NetworkError,
                    CurrentVersion: CurrentVersionText,
                    Message: "Ошибка чтения ответа GitHub.");
            }

            return ParseAndEvaluateReleaseJson(body, resp.Headers.ETag?.Tag, now, cache, skippedVersion, manualCheck);
        }
    }

    private UpdateCheckResult ParseAndEvaluateReleaseJson(
        string json,
        string? etag,
        DateTimeOffset now,
        UpdateStateCache cache,
        string? skippedVersion,
        bool manualCheck)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return InvalidResponse("Некорректный JSON-ответ GitHub Releases API.");

            var isDraft = root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
            var isPrerelease = root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True;
            if (isDraft || isPrerelease)
            {
                return new UpdateCheckResult(
                    Status: UpdateCheckStatus.UpToDate,
                    CurrentVersion: CurrentVersionText,
                    Message: "Установлена актуальная стабильная версия.");
            }

            var tagName = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString()?.Trim()
                : null;

            if (string.IsNullOrWhiteSpace(tagName) ||
                !SemanticVersion.TryParse(tagName, out var latestVer, allowVPrefix: true) ||
                latestVer is null ||
                latestVer.IsPrerelease)
            {
                return InvalidResponse($"Некорректный тег релиза: «{tagName ?? ""}».");
            }

            var notes = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? bodyEl.GetString()?.Trim()
                : null;

            var expectedSetup = $"ClipCutter-v{latestVer}-win-x64-setup.exe";
            var expectedZip = $"ClipCutter-v{latestVer}-win-x64-portable.zip";
            var hasWinAsset = false;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var name = asset.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()
                        : null;
                    if (string.Equals(name, expectedSetup, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, expectedZip, StringComparison.OrdinalIgnoreCase))
                    {
                        hasWinAsset = true;
                        break;
                    }
                }
            }

            cache.LastCheckedUtc = now;
            cache.ETag = etag;
            cache.CachedTagName = tagName;
            cache.CachedReleaseNotes = notes;
            cache.CachedHasWinX64Asset = hasWinAsset;
            SaveState(cache);

            return BuildEvaluationResult(latestVer, tagName, notes, hasWinAsset, skippedVersion, manualCheck);
        }
        catch (JsonException)
        {
            return InvalidResponse("Не удалось разобрать ответ GitHub Releases API.");
        }
    }

    private UpdateCheckResult EvaluateCachedRelease(UpdateStateCache cache, string? skippedVersion, bool manualCheck)
    {
        if (string.IsNullOrWhiteSpace(cache.CachedTagName) ||
            !SemanticVersion.TryParse(cache.CachedTagName, out var cachedVer, allowVPrefix: true) ||
            cachedVer is null ||
            cachedVer.IsPrerelease)
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.UpToDate,
                CurrentVersion: CurrentVersionText,
                Message: "Установлена актуальная версия.");
        }

        return BuildEvaluationResult(
            cachedVer,
            cache.CachedTagName,
            cache.CachedReleaseNotes,
            cache.CachedHasWinX64Asset,
            skippedVersion,
            manualCheck);
    }

    private UpdateCheckResult BuildEvaluationResult(
        SemanticVersion latestVer,
        string tagName,
        string? notes,
        bool hasWinAsset,
        string? skippedVersion,
        bool manualCheck)
    {
        if (latestVer.CompareTo(_currentVersion) <= 0)
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.UpToDate,
                CurrentVersion: CurrentVersionText,
                LatestVersion: latestVer.ToString(),
                ReleaseTag: tagName,
                Message: $"Установлена актуальная версия Clip Cutter {CurrentVersionText}.");
        }

        if (!hasWinAsset)
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.IncompleteRelease,
                CurrentVersion: CurrentVersionText,
                LatestVersion: latestVer.ToString(),
                ReleaseTag: tagName,
                Message: $"Релиз {latestVer} ещё публикуется (пакет Windows x64 пока отсутствует).");
        }

        var canonicalTag = tagName.StartsWith('v') ? tagName : $"v{latestVer}";
        var releaseUrl = $"https://github.com/{ConfiguredRepository}/releases/tag/{canonicalTag}";

        if (!manualCheck &&
            !string.IsNullOrWhiteSpace(skippedVersion) &&
            SemanticVersion.TryParse(skippedVersion, out var skippedVer) &&
            skippedVer is not null &&
            skippedVer.CompareTo(latestVer) == 0)
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.SkippedByUser,
                CurrentVersion: CurrentVersionText,
                LatestVersion: latestVer.ToString(),
                ReleaseTag: canonicalTag,
                ReleaseUrl: releaseUrl,
                ReleaseNotes: notes,
                Message: $"Версия {latestVer} пропущена пользователем.");
        }

        return new UpdateCheckResult(
            Status: UpdateCheckStatus.UpdateAvailable,
            CurrentVersion: CurrentVersionText,
            LatestVersion: latestVer.ToString(),
            ReleaseTag: canonicalTag,
            ReleaseUrl: releaseUrl,
            ReleaseNotes: notes,
            Message: $"Доступно обновление Clip Cutter {latestVer} (установлена {CurrentVersionText}).");
    }

    private UpdateCheckResult InvalidResponse(string message) => new(
        Status: UpdateCheckStatus.InvalidResponse,
        CurrentVersion: CurrentVersionText,
        Message: message);

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage resp, DateTimeOffset now)
    {
        if (resp.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta.HasValue && ra.Delta.Value > TimeSpan.Zero)
                return ra.Delta.Value;
            if (ra.Date.HasValue && ra.Date.Value > now)
                return ra.Date.Value - now;
        }

        if (resp.Headers.TryGetValues("X-RateLimit-Reset", out var vals))
        {
            var first = vals.FirstOrDefault();
            if (long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSec))
            {
                var resetAt = DateTimeOffset.FromUnixTimeSeconds(unixSec);
                if (resetAt > now)
                    return resetAt - now;
            }
        }

        return null;
    }

    private UpdateStateCache LoadState()
    {
        try
        {
            if (!File.Exists(_stateFilePath))
                return new UpdateStateCache();

            var json = File.ReadAllText(_stateFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<UpdateStateCache>(json, JsonOpts) ?? new UpdateStateCache();
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Updates", $"Failed to read update state cache: {ex.Message}");
            return new UpdateStateCache();
        }
    }

    private void SaveState(UpdateStateCache state)
    {
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = $"{_stateFilePath}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(state, JsonOpts);
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Updates", $"Failed to save update state cache: {ex.Message}");
        }
    }

    private static string GetDefaultStateFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = string.IsNullOrWhiteSpace(localAppData)
            ? AppContext.BaseDirectory
            : Path.Combine(localAppData, "ClipCutter");
        return Path.Combine(root, "update-state.json");
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
