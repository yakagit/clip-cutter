using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace ClipCutter.Core.Services;

public enum FfmpegInstallStage
{
    CheckingSpace,
    Downloading,
    VerifyingArchive,
    Extracting,
    VerifyingBinaries,
    Finalizing,
    Completed
}

public sealed record FfmpegInstallProgress(
    FfmpegInstallStage Stage,
    double Percent,
    string Message,
    long BytesDownloaded = 0,
    long? TotalBytes = null);

public sealed record FfmpegInstallResult(
    bool Success,
    string Message,
    string? FfmpegPath = null,
    string? FfprobePath = null,
    bool WasCancelled = false);

/// <summary>
/// Downloads, SHA-256 verifies, and atomically installs pinned FFmpeg &amp; FFprobe binaries
/// into the user's writable local app data directory without requiring WinGet, admin rights, or app restart.
/// </summary>
public sealed class FfmpegInstallerService : IDisposable
{
    public const string PinnedVersion = "9.1";
    public const string PinnedZipUrl = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip";
    public const string PinnedZipSha256 = "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd";
    public const string PinnedFfmpegSha256 = "ed8f66cb877087a96f5bbb40a2944f0e764f2ad8870d5cb647360d912e62bc07";
    public const string PinnedFfprobeSha256 = "df0199f606faa88e9ad192732a7c3987acfb647663534c297772e17730611a08";
    public const long DefaultMinimumRequiredDiskBytes = 380L * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _targetBinDir;
    private readonly string _downloadUrl;
    private readonly string? _expectedZipSha256;
    private readonly string? _expectedFfmpegSha256;
    private readonly string? _expectedFfprobeSha256;
    private readonly long _minimumDiskBytes;

    public FfmpegInstallerService(
        HttpMessageHandler? httpMessageHandler = null,
        string? targetBinDirectory = null,
        string? downloadUrl = null,
        string? expectedZipSha256 = PinnedZipSha256,
        string? expectedFfmpegSha256 = PinnedFfmpegSha256,
        string? expectedFfprobeSha256 = PinnedFfprobeSha256,
        long? minimumDiskBytes = null,
        TimeSpan? timeout = null)
    {
        _targetBinDir = string.IsNullOrWhiteSpace(targetBinDirectory)
            ? FfmpegLocator.ManagedBinDirectory
            : Path.GetFullPath(targetBinDirectory);
        _downloadUrl = string.IsNullOrWhiteSpace(downloadUrl) ? PinnedZipUrl : downloadUrl;
        _expectedZipSha256 = string.IsNullOrWhiteSpace(expectedZipSha256) ? null : expectedZipSha256.Trim().ToLowerInvariant();
        _expectedFfmpegSha256 = string.IsNullOrWhiteSpace(expectedFfmpegSha256) ? null : expectedFfmpegSha256.Trim().ToLowerInvariant();
        _expectedFfprobeSha256 = string.IsNullOrWhiteSpace(expectedFfprobeSha256) ? null : expectedFfprobeSha256.Trim().ToLowerInvariant();
        _minimumDiskBytes = minimumDiskBytes ?? DefaultMinimumRequiredDiskBytes;

        _ownsHttpClient = true;
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient();
        _httpClient.Timeout = timeout ?? TimeSpan.FromMinutes(10);
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClipCutter", GitHubReleaseService.ReadCurrentVersionFromAssembly()));
    }

    public async Task<FfmpegInstallResult> InstallAsync(
        IProgress<FfmpegInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        string? tempDir = null;
        try
        {
            progress?.Report(new FfmpegInstallProgress(
                FfmpegInstallStage.CheckingSpace,
                2,
                "Проверка свободного места и прав на запись..."));

            Directory.CreateDirectory(_targetBinDir);

            if (!CheckFreeDiskSpace(_targetBinDir, _minimumDiskBytes, out var freeBytes))
            {
                var freeMb = freeBytes / (1024.0 * 1024.0);
                var reqMb = _minimumDiskBytes / (1024.0 * 1024.0);
                return new FfmpegInstallResult(
                    false,
                    $"Недостаточно свободного места на диске для установки FFmpeg (доступно {freeMb:0.#} МБ, требуется ~{reqMb:0} МБ).");
            }

            tempDir = Path.Combine(_targetBinDir, $".tmp_install_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var archivePath = Path.Combine(tempDir, "ffmpeg.zip");

            progress?.Report(new FfmpegInstallProgress(
                FfmpegInstallStage.Downloading,
                5,
                $"Подключение к серверу для загрузки FFmpeg {PinnedVersion}..."));

            AppLogger.Info("ToolSetup", $"Downloading FFmpeg {PinnedVersion} from '{_downloadUrl}' into '{_targetBinDir}'...");

            string actualZipHash;
            using (var response = await _httpClient.GetAsync(_downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    return new FfmpegInstallResult(
                        false,
                        $"Сервер загрузки FFmpeg вернул ошибку HTTP {(int)response.StatusCode}. Проверьте подключение к интернету или укажите ffmpeg.exe вручную.");
                }

                var totalBytes = response.Content.Headers.ContentLength;
                await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var buffer = new byte[81920];
                long downloaded = 0;
                long lastReportTicks = 0;

                while (true)
                {
                    var read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    sha.AppendData(buffer, 0, read);
                    downloaded += read;

                    var now = Environment.TickCount64;
                    if (now - lastReportTicks >= 100 || (totalBytes.HasValue && downloaded >= totalBytes.Value))
                    {
                        lastReportTicks = now;
                        var dlMb = downloaded / (1024.0 * 1024.0);
                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            var totMb = totalBytes.Value / (1024.0 * 1024.0);
                            var ratio = Math.Clamp((double)downloaded / totalBytes.Value, 0, 1);
                            var pct = 5.0 + ratio * 75.0; // 5% .. 80%
                            progress?.Report(new FfmpegInstallProgress(
                                FfmpegInstallStage.Downloading,
                                pct,
                                $"Загрузка FFmpeg {PinnedVersion}: {dlMb:0.0} / {totMb:0.0} МБ ({ratio * 100:0}%)",
                                downloaded,
                                totalBytes));
                        }
                        else
                        {
                            progress?.Report(new FfmpegInstallProgress(
                                FfmpegInstallStage.Downloading,
                                40,
                                $"Загрузка FFmpeg {PinnedVersion}: {dlMb:0.0} МБ...",
                                downloaded,
                                null));
                        }
                    }
                }

                actualZipHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            ct.ThrowIfCancellationRequested();

            progress?.Report(new FfmpegInstallProgress(
                FfmpegInstallStage.VerifyingArchive,
                82,
                "Проверка контрольной суммы архива (SHA-256)..."));

            if (_expectedZipSha256 is not null && !string.Equals(actualZipHash, _expectedZipSha256, StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Error("ToolSetup", $"FFmpeg archive SHA-256 mismatch. Expected={_expectedZipSha256}, Actual={actualZipHash}");
                return new FfmpegInstallResult(
                    false,
                    "Контрольная сумма загруженного архива FFmpeg не совпала. Возможно, загрузка была повреждена или перехвачена. Повторите попытку.");
            }

            progress?.Report(new FfmpegInstallProgress(
                FfmpegInstallStage.Extracting,
                86,
                "Распаковка ffmpeg.exe и ffprobe.exe..."));

            var stagedFfmpeg = Path.Combine(tempDir, "ffmpeg.exe");
            var stagedFfprobe = Path.Combine(tempDir, "ffprobe.exe");

            string actualFfHash;
            string actualProbeHash;

            using (var archive = ZipFile.OpenRead(archivePath))
            {
                var ffEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase) && e.Length > 0);
                var probeEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), "ffprobe.exe", StringComparison.OrdinalIgnoreCase) && e.Length > 0);

                if (ffEntry is null || probeEntry is null)
                {
                    return new FfmpegInstallResult(
                        false,
                        "В загруженном архиве не найдены ffmpeg.exe или ffprobe.exe.");
                }

                actualFfHash = await ExtractAndHashEntryAsync(ffEntry, stagedFfmpeg, ct).ConfigureAwait(false);
                progress?.Report(new FfmpegInstallProgress(
                    FfmpegInstallStage.Extracting,
                    92,
                    "Распаковка ffprobe.exe..."));
                actualProbeHash = await ExtractAndHashEntryAsync(probeEntry, stagedFfprobe, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            progress?.Report(new FfmpegInstallProgress(
                FfmpegInstallStage.VerifyingBinaries,
                95,
                "Проверка целостности ffmpeg.exe и ffprobe.exe..."));

            if (_expectedFfmpegSha256 is not null && !string.Equals(actualFfHash, _expectedFfmpegSha256, StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Error("ToolSetup", $"Extracted ffmpeg.exe SHA-256 mismatch. Expected={_expectedFfmpegSha256}, Actual={actualFfHash}");
                return new FfmpegInstallResult(false, "Контрольная сумма ffmpeg.exe не совпала. Повторите попытку.");
            }
            if (_expectedFfprobeSha256 is not null && !string.Equals(actualProbeHash, _expectedFfprobeSha256, StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Error("ToolSetup", $"Extracted ffprobe.exe SHA-256 mismatch. Expected={_expectedFfprobeSha256}, Actual={actualProbeHash}");
                return new FfmpegInstallResult(false, "Контрольная сумма ffprobe.exe не совпала. Повторите попытку.");
            }

            progress?.Report(new FfmpegInstallProgress(
                FfmpegInstallStage.Finalizing,
                98,
                "Сохранение компонентов в Clip Cutter..."));

            var finalFfmpeg = Path.Combine(_targetBinDir, "ffmpeg.exe");
            var finalFfprobe = Path.Combine(_targetBinDir, "ffprobe.exe");

            File.Move(stagedFfmpeg, finalFfmpeg, overwrite: true);
            File.Move(stagedFfprobe, finalFfprobe, overwrite: true);

            // Refresh global locator & GPU cache immediately so no restart is needed
            FfmpegLocator.Locate(forceRefresh: true);
            HardwareCapabilitiesService.InvalidateCache();

            AppLogger.Info("ToolSetup", $"FFmpeg {PinnedVersion} installed successfully to '{_targetBinDir}'.");
            progress?.Report(new FfmpegInstallProgress(
                FfmpegInstallStage.Completed,
                100,
                $"FFmpeg {PinnedVersion} успешно установлен и готов к работе!"));

            return new FfmpegInstallResult(
                true,
                $"FFmpeg {PinnedVersion} успешно установлен ({finalFfmpeg}).",
                finalFfmpeg,
                finalFfprobe);
        }
        catch (OperationCanceledException)
        {
            AppLogger.Info("ToolSetup", "FFmpeg installation cancelled by user.");
            return new FfmpegInstallResult(false, "Установка FFmpeg отменена.", WasCancelled: true);
        }
        catch (HttpRequestException ex)
        {
            AppLogger.Warn("ToolSetup", "FFmpeg download network failure.", ex);
            return new FfmpegInstallResult(
                false,
                $"Не удалось скачать FFmpeg — проверьте подключение к интернету или брандмауэр ({ex.Message}).");
        }
        catch (UnauthorizedAccessException ex)
        {
            AppLogger.Error("ToolSetup", "FFmpeg install access denied.", ex);
            return new FfmpegInstallResult(
                false,
                $"Нет прав на запись в папку установки ({_targetBinDir}). Возможно, файлы заблокированы антивирусом.");
        }
        catch (IOException ex)
        {
            AppLogger.Error("ToolSetup", "FFmpeg install I/O failure.", ex);
            return new FfmpegInstallResult(
                false,
                $"Ошибка записи файлов FFmpeg: {ex.Message}. Возможно, файл занят другим процессом или заблокирован антивирусом.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("ToolSetup", "FFmpeg install unexpected error.", ex);
            return new FfmpegInstallResult(false, $"Ошибка установки FFmpeg: {ex.Message}");
        }
        finally
        {
            if (tempDir is not null && Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); }
                catch (Exception ex) { AppLogger.Debug("ToolSetup", $"Temp dir cleanup warning: {ex.Message}"); }
            }
        }
    }

    private static async Task<string> ExtractAndHashEntryAsync(ZipArchiveEntry entry, string destPath, CancellationToken ct)
    {
        await using var src = entry.Open();
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buf = new byte[81920];
        while (true)
        {
            var read = await src.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read <= 0) break;
            await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            sha.AppendData(buf, 0, read);
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool CheckFreeDiskSpace(string path, long requiredBytes, out long availableBytes)
    {
        availableBytes = requiredBytes;
        if (requiredBytes <= 0) return true;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return true;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return true;
            availableBytes = drive.AvailableFreeSpace;
            return availableBytes >= requiredBytes;
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
