using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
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
    TimeSpan? RetryAfter = null,
    string? InstallerDownloadUrl = null,
    string? ChecksumsDownloadUrl = null,
    bool IsPrerelease = false)
{
    public bool CanDownloadInstaller =>
        Status == UpdateCheckStatus.UpdateAvailable &&
        !string.IsNullOrWhiteSpace(InstallerDownloadUrl) &&
        !string.IsNullOrWhiteSpace(ChecksumsDownloadUrl);
}

public sealed record UpdateDownloadProgress(
    double Percent,
    string Message,
    long BytesDownloaded = 0,
    long? TotalBytes = null);

public sealed record UpdateDownloadResult(
    bool Success,
    string Message,
    string? InstallerPath = null,
    bool WasCancelled = false);

public sealed class UpdateStateCache
{
    public DateTimeOffset? LastCheckedUtc { get; set; }
    public string? ETag { get; set; }
    public string? CachedTagName { get; set; }
    public string? CachedReleaseNotes { get; set; }
    public bool CachedHasWinX64Asset { get; set; }
    public bool CachedHasSetupExe { get; set; }
    public bool CachedHasChecksums { get; set; }
    public bool CachedIsPrerelease { get; set; }
    public bool CachedIncludePrereleases { get; set; }
}

public interface IUpdateService
{
    string CurrentVersionText { get; }
    string? ConfiguredRepository { get; }
    Task<UpdateCheckResult> CheckAsync(
        string? skippedVersion = null,
        bool manualCheck = false,
        bool includePrereleases = false,
        CancellationToken ct = default);
}

public sealed partial class GitHubReleaseService : IUpdateService, IDisposable
{
    private static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled)]
    private static partial Regex RepoSlugRegex();

    private readonly HttpClient _httpClient;
    private readonly HttpMessageHandler? _customHandler;
    private readonly bool _ownsHttpClient;
    private readonly string _stateFilePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemanticVersion _currentVersion;

    public string CurrentVersionText => _currentVersion.ToString();
    public bool IsCurrentVersionPrerelease => _currentVersion.IsPrerelease;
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
        _customHandler = httpMessageHandler;

        _ownsHttpClient = true;
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient();
        _httpClient.Timeout = timeout ?? TimeSpan.FromSeconds(8);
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
        bool includePrereleases = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredRepository))
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.NotConfigured,
                CurrentVersion: CurrentVersionText,
                Message: "Репозиторий обновлений не задан для этой локальной сборки.");
        }

        // Users currently running a prerelease (e.g. 1.0.0-rc.2) automatically track newer RCs and final stable releases
        var allowPrereleases = includePrereleases || _currentVersion.IsPrerelease;
        var cache = LoadState();
        var now = _clock();

        // Invalidate cached metadata if channel changed (stable <-> prerelease)
        if (cache.CachedIncludePrereleases != allowPrereleases)
        {
            cache.ETag = null;
            cache.LastCheckedUtc = null;
            cache.CachedTagName = null;
        }

        // For automatic startup checks, respect 24h interval and remind from cached release metadata if already known
        if (!manualCheck &&
            cache.LastCheckedUtc.HasValue &&
            now - cache.LastCheckedUtc.Value < AutoCheckInterval)
        {
            return EvaluateCachedRelease(cache, skippedVersion, manualCheck: false, allowPrereleases);
        }

        var apiUrl = allowPrereleases
            ? $"https://api.github.com/repos/{ConfiguredRepository}/releases?per_page=15"
            : $"https://api.github.com/repos/{ConfiguredRepository}/releases/latest";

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
                return EvaluateCachedRelease(cache, skippedVersion, manualCheck, allowPrereleases);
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
                    Message: allowPrereleases
                        ? "Релизы в репозитории GitHub пока не опубликованы (404)."
                        : "Стабильные релизы в репозитории GitHub пока не опубликованы (404). Включите «Проверять предрелизы (RC)», чтобы видеть тестовые версии.");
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

            return allowPrereleases
                ? ParseAndEvaluateReleaseListJson(body, resp.Headers.ETag?.Tag, now, cache, skippedVersion, manualCheck)
                : ParseAndEvaluateSingleReleaseJson(body, resp.Headers.ETag?.Tag, now, cache, skippedVersion, manualCheck);
        }
    }

    /// <summary>
    /// Downloads the Windows x64 installer for the given update and verifies its SHA-256 checksum
    /// against SHA256SUMS.txt from the exact same GitHub release.
    /// </summary>
    public async Task<UpdateDownloadResult> DownloadVerifiedInstallerAsync(
        UpdateCheckResult update,
        IProgress<UpdateDownloadProgress>? progress = null,
        string? downloadDirectory = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredRepository))
            return new UpdateDownloadResult(false, "Репозиторий обновлений не задан.");

        if (!update.CanDownloadInstaller ||
            string.IsNullOrWhiteSpace(update.LatestVersion) ||
            string.IsNullOrWhiteSpace(update.InstallerDownloadUrl) ||
            string.IsNullOrWhiteSpace(update.ChecksumsDownloadUrl))
        {
            return new UpdateDownloadResult(false, "Для этого релиза недоступна автоматическая установка. Откройте страницу релиза вручную.");
        }

        if (!IsAllowedGitHubDownloadUrl(update.InstallerDownloadUrl, ConfiguredRepository) ||
            !IsAllowedGitHubDownloadUrl(update.ChecksumsDownloadUrl, ConfiguredRepository))
        {
            return new UpdateDownloadResult(false, "Недопустимый адрес загрузки обновления.");
        }

        var setupFileName = $"ClipCutter-v{update.LatestVersion}-win-x64-setup.exe";
        var targetDir = string.IsNullOrWhiteSpace(downloadDirectory)
            ? Path.Combine(Path.GetTempPath(), "ClipCutter-Update")
            : Path.GetFullPath(downloadDirectory);

        string? stagedPath = null;
        try
        {
            Directory.CreateDirectory(targetDir);

            using var dlClient = _customHandler is not null
                ? new HttpClient(_customHandler, disposeHandler: false)
                : new HttpClient();
            dlClient.Timeout = TimeSpan.FromMinutes(10);
            dlClient.DefaultRequestHeaders.UserAgent.Clear();
            dlClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClipCutter", _currentVersion.ToString()));

            progress?.Report(new UpdateDownloadProgress(2, "Загрузка контрольных сумм SHA256SUMS.txt..."));

            string checksumsText;
            using (var sumResp = await dlClient.GetAsync(update.ChecksumsDownloadUrl, ct).ConfigureAwait(false))
            {
                if (!sumResp.IsSuccessStatusCode)
                {
                    return new UpdateDownloadResult(
                        false,
                        $"Не удалось загрузить SHA256SUMS.txt (HTTP {(int)sumResp.StatusCode}). Откройте страницу релиза вручную.");
                }
                checksumsText = await sumResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }

            var expectedSha256 = ParseExpectedSha256(checksumsText, setupFileName);
            if (string.IsNullOrWhiteSpace(expectedSha256))
            {
                return new UpdateDownloadResult(
                    false,
                    $"В SHA256SUMS.txt не найдена контрольная сумма для {setupFileName}. Откройте страницу релиза вручную.");
            }

            stagedPath = Path.Combine(targetDir, $"{setupFileName}.{Guid.NewGuid():N}.tmp");
            var finalPath = Path.Combine(targetDir, setupFileName);

            progress?.Report(new UpdateDownloadProgress(5, $"Загрузка {setupFileName}..."));

            string actualSha256;
            using (var resp = await dlClient.GetAsync(update.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return new UpdateDownloadResult(
                        false,
                        $"Не удалось скачать установщик обновления (HTTP {(int)resp.StatusCode}).");
                }

                var totalBytes = resp.Content.Headers.ContentLength;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var buf = new byte[81920];
                long downloaded = 0;
                long lastReport = 0;

                while (true)
                {
                    var read = await netStream.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (read <= 0) break;

                    await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    sha.AppendData(buf, 0, read);
                    downloaded += read;

                    var nowTicks = Environment.TickCount64;
                    if (nowTicks - lastReport >= 100 || (totalBytes.HasValue && downloaded >= totalBytes.Value))
                    {
                        lastReport = nowTicks;
                        var dlMb = downloaded / (1024.0 * 1024.0);
                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            var totMb = totalBytes.Value / (1024.0 * 1024.0);
                            var ratio = Math.Clamp((double)downloaded / totalBytes.Value, 0, 1);
                            progress?.Report(new UpdateDownloadProgress(
                                5.0 + ratio * 90.0,
                                $"Загрузка обновления v{update.LatestVersion}: {dlMb:0.0} / {totMb:0.0} МБ ({ratio * 100:0}%)",
                                downloaded,
                                totalBytes));
                        }
                        else
                        {
                            progress?.Report(new UpdateDownloadProgress(
                                50,
                                $"Загрузка обновления v{update.LatestVersion}: {dlMb:0.0} МБ...",
                                downloaded,
                                null));
                        }
                    }
                }

                actualSha256 = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            ct.ThrowIfCancellationRequested();

            progress?.Report(new UpdateDownloadProgress(97, "Проверка контрольной суммы SHA-256..."));

            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Error("Updates", $"Installer SHA-256 mismatch! Expected={expectedSha256}, Actual={actualSha256}");
                TryDeleteFile(stagedPath);
                return new UpdateDownloadResult(
                    false,
                    "Контрольная сумма загруженного установщика не совпала (SHA-256). Установка прервана для вашей безопасности.");
            }

            File.Move(stagedPath, finalPath, overwrite: true);
            stagedPath = null;

            progress?.Report(new UpdateDownloadProgress(100, "Обновление загружено и проверено. Запуск установщика..."));
            AppLogger.Info("Updates", $"Verified update installer saved to '{finalPath}' (SHA-256: {actualSha256}).");
            return new UpdateDownloadResult(true, $"Установщик v{update.LatestVersion} проверен и готов к запуску.", finalPath);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(stagedPath);
            return new UpdateDownloadResult(false, "Загрузка обновления отменена.", WasCancelled: true);
        }
        catch (HttpRequestException ex)
        {
            TryDeleteFile(stagedPath);
            AppLogger.Warn("Updates", "Update download network error.", ex);
            return new UpdateDownloadResult(false, $"Ошибка сети при загрузке обновления: {ex.Message}");
        }
        catch (Exception ex)
        {
            TryDeleteFile(stagedPath);
            AppLogger.Error("Updates", "Unexpected error downloading update.", ex);
            return new UpdateDownloadResult(false, $"Ошибка загрузки обновления: {ex.Message}");
        }
    }

    public static string? ParseExpectedSha256(string checksumsText, string fileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(fileName))
            return null;

        using var sr = new StringReader(checksumsText);
        while (sr.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (trimmed.Length < 66) continue;
            var parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var hash = parts[0].Trim();
            var name = parts[^1].Trim().TrimStart('*');
            if (hash.Length == 64 &&
                hash.All(Uri.IsHexDigit) &&
                string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }
        return null;
    }

    private static bool IsAllowedGitHubDownloadUrl(string url, string repoSlug)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;
        return uri.AbsolutePath.StartsWith($"/{repoSlug}/releases/download/", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ParsedReleaseCandidate(
        SemanticVersion Version,
        string TagName,
        string? Notes,
        bool HasWinAsset,
        bool HasSetupExe,
        bool HasChecksums,
        bool IsPrerelease);

    private static bool TryParseReleaseObject(
        JsonElement root,
        bool allowPrerelease,
        out ParsedReleaseCandidate? candidate,
        out bool wasSkippedDraftOrPrerelease,
        out string? errorTag)
    {
        candidate = null;
        wasSkippedDraftOrPrerelease = false;
        errorTag = null;

        if (root.ValueKind != JsonValueKind.Object)
            return false;

        var isDraft = root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
        var isPrereleaseFlag = root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True;
        if (isDraft || (!allowPrerelease && isPrereleaseFlag))
        {
            wasSkippedDraftOrPrerelease = true;
            return false;
        }

        var tagName = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
            ? tagEl.GetString()?.Trim()
            : null;

        if (string.IsNullOrWhiteSpace(tagName) ||
            !SemanticVersion.TryParse(tagName, out var latestVer, allowVPrefix: true) ||
            latestVer is null ||
            (!allowPrerelease && latestVer.IsPrerelease))
        {
            errorTag = tagName ?? "";
            return false;
        }

        var notes = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
            ? bodyEl.GetString()?.Trim()
            : null;

        var expectedSetup = $"ClipCutter-v{latestVer}-win-x64-setup.exe";
        var expectedZip = $"ClipCutter-v{latestVer}-win-x64-portable.zip";
        var hasSetup = false;
        var hasZip = false;
        var hasChecksums = false;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                var name = asset.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
                if (string.Equals(name, expectedSetup, StringComparison.OrdinalIgnoreCase))
                    hasSetup = true;
                else if (string.Equals(name, expectedZip, StringComparison.OrdinalIgnoreCase))
                    hasZip = true;
                else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    hasChecksums = true;
            }
        }

        candidate = new ParsedReleaseCandidate(
            Version: latestVer,
            TagName: tagName,
            Notes: notes,
            HasWinAsset: hasSetup || hasZip,
            HasSetupExe: hasSetup,
            HasChecksums: hasChecksums,
            IsPrerelease: isPrereleaseFlag || latestVer.IsPrerelease);
        return true;
    }

    private UpdateCheckResult ParseAndEvaluateSingleReleaseJson(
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

            if (!TryParseReleaseObject(root, allowPrerelease: false, out var candidate, out var skipped, out var errorTag))
            {
                if (skipped)
                {
                    return new UpdateCheckResult(
                        Status: UpdateCheckStatus.UpToDate,
                        CurrentVersion: CurrentVersionText,
                        Message: "Установлена актуальная стабильная версия.");
                }
                return InvalidResponse($"Некорректный тег релиза: «{errorTag ?? ""}».");
            }

            SaveCandidateToCache(cache, candidate!, etag, now, includePrereleases: false);
            return BuildEvaluationResult(candidate!, skippedVersion, manualCheck);
        }
        catch (JsonException)
        {
            return InvalidResponse("Не удалось разобрать ответ GitHub Releases API.");
        }
    }

    private UpdateCheckResult ParseAndEvaluateReleaseListJson(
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
            if (root.ValueKind != JsonValueKind.Array)
                return InvalidResponse("Некорректный JSON-список релизов GitHub API.");

            ParsedReleaseCandidate? best = null;
            foreach (var item in root.EnumerateArray())
            {
                if (!TryParseReleaseObject(item, allowPrerelease: true, out var cand, out _, out _) || cand is null)
                    continue;

                if (best is null || cand.Version.CompareTo(best.Version) > 0)
                    best = cand;
            }

            if (best is null)
            {
                return new UpdateCheckResult(
                    Status: UpdateCheckStatus.UpToDate,
                    CurrentVersion: CurrentVersionText,
                    Message: $"Установлена актуальная версия Clip Cutter {CurrentVersionText}.");
            }

            SaveCandidateToCache(cache, best, etag, now, includePrereleases: true);
            return BuildEvaluationResult(best, skippedVersion, manualCheck);
        }
        catch (JsonException)
        {
            return InvalidResponse("Не удалось разобрать список релизов GitHub API.");
        }
    }

    private void SaveCandidateToCache(
        UpdateStateCache cache,
        ParsedReleaseCandidate cand,
        string? etag,
        DateTimeOffset now,
        bool includePrereleases)
    {
        cache.LastCheckedUtc = now;
        cache.ETag = etag;
        cache.CachedTagName = cand.TagName;
        cache.CachedReleaseNotes = cand.Notes;
        cache.CachedHasWinX64Asset = cand.HasWinAsset;
        cache.CachedHasSetupExe = cand.HasSetupExe;
        cache.CachedHasChecksums = cand.HasChecksums;
        cache.CachedIsPrerelease = cand.IsPrerelease;
        cache.CachedIncludePrereleases = includePrereleases;
        SaveState(cache);
    }

    private UpdateCheckResult EvaluateCachedRelease(
        UpdateStateCache cache,
        string? skippedVersion,
        bool manualCheck,
        bool allowPrereleases)
    {
        if (string.IsNullOrWhiteSpace(cache.CachedTagName) ||
            !SemanticVersion.TryParse(cache.CachedTagName, out var cachedVer, allowVPrefix: true) ||
            cachedVer is null ||
            (!allowPrereleases && (cachedVer.IsPrerelease || cache.CachedIsPrerelease)))
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.UpToDate,
                CurrentVersion: CurrentVersionText,
                Message: "Установлена актуальная версия.");
        }

        var cand = new ParsedReleaseCandidate(
            Version: cachedVer,
            TagName: cache.CachedTagName,
            Notes: cache.CachedReleaseNotes,
            HasWinAsset: cache.CachedHasWinX64Asset,
            HasSetupExe: cache.CachedHasSetupExe,
            HasChecksums: cache.CachedHasChecksums,
            IsPrerelease: cache.CachedIsPrerelease || cachedVer.IsPrerelease);

        return BuildEvaluationResult(cand, skippedVersion, manualCheck);
    }

    private UpdateCheckResult BuildEvaluationResult(
        ParsedReleaseCandidate cand,
        string? skippedVersion,
        bool manualCheck)
    {
        if (cand.Version.CompareTo(_currentVersion) <= 0)
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.UpToDate,
                CurrentVersion: CurrentVersionText,
                LatestVersion: cand.Version.ToString(),
                ReleaseTag: cand.TagName,
                Message: $"Установлена актуальная версия Clip Cutter {CurrentVersionText}.",
                IsPrerelease: cand.IsPrerelease);
        }

        if (!cand.HasWinAsset)
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.IncompleteRelease,
                CurrentVersion: CurrentVersionText,
                LatestVersion: cand.Version.ToString(),
                ReleaseTag: cand.TagName,
                Message: $"Релиз {cand.Version} ещё публикуется (пакет Windows x64 пока отсутствует).",
                IsPrerelease: cand.IsPrerelease);
        }

        var canonicalTag = cand.TagName.StartsWith('v') ? cand.TagName : $"v{cand.Version}";
        var releaseUrl = $"https://github.com/{ConfiguredRepository}/releases/tag/{canonicalTag}";
        var installerUrl = cand.HasSetupExe
            ? $"https://github.com/{ConfiguredRepository}/releases/download/{canonicalTag}/ClipCutter-v{cand.Version}-win-x64-setup.exe"
            : null;
        var checksumsUrl = cand.HasChecksums
            ? $"https://github.com/{ConfiguredRepository}/releases/download/{canonicalTag}/SHA256SUMS.txt"
            : null;

        if (!manualCheck &&
            !string.IsNullOrWhiteSpace(skippedVersion) &&
            SemanticVersion.TryParse(skippedVersion, out var skippedVer) &&
            skippedVer is not null &&
            skippedVer.CompareTo(cand.Version) == 0)
        {
            return new UpdateCheckResult(
                Status: UpdateCheckStatus.SkippedByUser,
                CurrentVersion: CurrentVersionText,
                LatestVersion: cand.Version.ToString(),
                ReleaseTag: canonicalTag,
                ReleaseUrl: releaseUrl,
                ReleaseNotes: cand.Notes,
                Message: $"Версия {cand.Version} пропущена пользователем.",
                InstallerDownloadUrl: installerUrl,
                ChecksumsDownloadUrl: checksumsUrl,
                IsPrerelease: cand.IsPrerelease);
        }

        var preTag = cand.IsPrerelease ? " (предрелиз)" : "";
        return new UpdateCheckResult(
            Status: UpdateCheckStatus.UpdateAvailable,
            CurrentVersion: CurrentVersionText,
            LatestVersion: cand.Version.ToString(),
            ReleaseTag: canonicalTag,
            ReleaseUrl: releaseUrl,
            ReleaseNotes: cand.Notes,
            Message: $"Доступно обновление Clip Cutter {cand.Version}{preTag} (установлена {CurrentVersionText}).",
            InstallerDownloadUrl: installerUrl,
            ChecksumsDownloadUrl: checksumsUrl,
            IsPrerelease: cand.IsPrerelease);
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

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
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
