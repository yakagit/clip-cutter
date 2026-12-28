using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace ClipCutter.Core.Services;

public sealed record LibMpvInstallProgress(
    double Percent,
    string Message,
    long BytesDownloaded = 0,
    long? TotalBytes = null);

public sealed record LibMpvInstallResult(
    bool Success,
    string Message,
    string? LibMpvPath = null,
    bool WasCancelled = false);

/// <summary>
/// Downloads, SHA-256 verifies, and atomically installs pinned universal x86_64 libmpv-2.dll
/// into %LocalAppData%\ClipCutter\native\libmpv-2.dll using built-in Windows tar.exe (hidden process).
/// </summary>
public sealed class LibMpvInstallerService : IDisposable
{
    public const string PinnedReleaseTag = "20261210";
    public const string PinnedAssetUrl = "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-dev-x86_64-20261210-git-afd386480c.7z";
    public const string PinnedArchiveSha256 = "9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5";
    public const string PinnedDllSha256 = "0cdea144d82472c0fa7b74e6184d30cbea123d2bcad9f4f8dec9bded4fccb62a";

    private readonly HttpClient _httpClient;
    private readonly string _targetNativeDir;
    private readonly string _downloadUrl;
    private readonly string? _expectedArchiveSha256;
    private readonly string? _expectedDllSha256;

    public LibMpvInstallerService(
        HttpMessageHandler? httpMessageHandler = null,
        string? targetNativeDirectory = null,
        string? downloadUrl = null,
        string? expectedArchiveSha256 = PinnedArchiveSha256,
        string? expectedDllSha256 = PinnedDllSha256,
        TimeSpan? timeout = null)
    {
        _targetNativeDir = string.IsNullOrWhiteSpace(targetNativeDirectory)
            ? FfmpegLocator.ManagedNativeDirectory
            : Path.GetFullPath(targetNativeDirectory);
        _downloadUrl = string.IsNullOrWhiteSpace(downloadUrl) ? PinnedAssetUrl : downloadUrl;
        _expectedArchiveSha256 = string.IsNullOrWhiteSpace(expectedArchiveSha256) ? null : expectedArchiveSha256.Trim().ToLowerInvariant();
        _expectedDllSha256 = string.IsNullOrWhiteSpace(expectedDllSha256) ? null : expectedDllSha256.Trim().ToLowerInvariant();

        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient();
        _httpClient.Timeout = timeout ?? TimeSpan.FromMinutes(10);
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClipCutter", GitHubReleaseService.ReadCurrentVersionFromAssembly()));
    }

    public async Task<LibMpvInstallResult> InstallAsync(
        IProgress<LibMpvInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var tarPath = FindSystemTar();
        if (tarPath is null)
        {
            return new LibMpvInstallResult(
                false,
                "Системная утилита tar.exe не найдена для распаковки .7z. Переустановите Clip Cutter через установщик.");
        }

        string? tempDir = null;
        try
        {
            Directory.CreateDirectory(_targetNativeDir);
            tempDir = Path.Combine(_targetNativeDir, $".tmp_mpv_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            var archivePath = Path.Combine(tempDir, "mpv.7z");
            progress?.Report(new LibMpvInstallProgress(5, "Загрузка libmpv-2.dll..."));

            string actualArchiveSha;
            using (var resp = await _httpClient.GetAsync(_downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                    return new LibMpvInstallResult(false, $"Сервер загрузки libmpv вернул HTTP {(int)resp.StatusCode}.");

                var totalBytes = resp.Content.Headers.ContentLength;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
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

                    var now = Environment.TickCount64;
                    if (now - lastReport >= 100 || (totalBytes.HasValue && downloaded >= totalBytes.Value))
                    {
                        lastReport = now;
                        var dlMb = downloaded / (1024.0 * 1024.0);
                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            var totMb = totalBytes.Value / (1024.0 * 1024.0);
                            var ratio = Math.Clamp((double)downloaded / totalBytes.Value, 0, 1);
                            progress?.Report(new LibMpvInstallProgress(
                                5.0 + ratio * 75.0,
                                $"Загрузка libmpv: {dlMb:0.0} / {totMb:0.0} МБ ({ratio * 100:0}%)",
                                downloaded,
                                totalBytes));
                        }
                        else
                        {
                            progress?.Report(new LibMpvInstallProgress(40, $"Загрузка libmpv: {dlMb:0.0} МБ...", downloaded, null));
                        }
                    }
                }

                actualArchiveSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            ct.ThrowIfCancellationRequested();

            progress?.Report(new LibMpvInstallProgress(82, "Проверка контрольной суммы архива (SHA-256)..."));
            if (_expectedArchiveSha256 is not null && !string.Equals(actualArchiveSha, _expectedArchiveSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new LibMpvInstallResult(false, "Контрольная сумма архива libmpv не совпала (SHA-256). Повторите попытку.");
            }

            progress?.Report(new LibMpvInstallProgress(88, "Распаковка libmpv-2.dll..."));
            var extracted = await ExtractLibMpvWithHiddenTarAsync(tarPath, archivePath, tempDir, ct).ConfigureAwait(false);
            if (extracted is null || !File.Exists(extracted))
            {
                return new LibMpvInstallResult(false, "Не удалось извлечь libmpv-2.dll из архива.");
            }

            progress?.Report(new LibMpvInstallProgress(95, "Проверка целостности libmpv-2.dll..."));
            var actualDllSha = await ComputeFileSha256Async(extracted, ct).ConfigureAwait(false);
            if (_expectedDllSha256 is not null && !string.Equals(actualDllSha, _expectedDllSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new LibMpvInstallResult(false, "Контрольная сумма libmpv-2.dll не совпала (SHA-256).");
            }

            var finalDllPath = Path.Combine(_targetNativeDir, "libmpv-2.dll");
            File.Move(extracted, finalDllPath, overwrite: true);

            FfmpegLocator.Locate(forceRefresh: true);
            AppLogger.Info("ToolSetup", $"libmpv-2.dll installed successfully to '{finalDllPath}'.");
            progress?.Report(new LibMpvInstallProgress(100, "libmpv-2.dll успешно установлен!"));
            return new LibMpvInstallResult(true, $"libmpv-2.dll успешно установлен ({finalDllPath}). Перезапустите Clip Cutter, если плеер ещё не активен.", finalDllPath);
        }
        catch (OperationCanceledException)
        {
            return new LibMpvInstallResult(false, "Установка libmpv отменена.", WasCancelled: true);
        }
        catch (HttpRequestException ex)
        {
            AppLogger.Warn("ToolSetup", "libmpv download network error.", ex);
            return new LibMpvInstallResult(false, $"Ошибка сети при загрузке libmpv: {ex.Message}");
        }
        catch (Exception ex)
        {
            AppLogger.Error("ToolSetup", "libmpv install error.", ex);
            return new LibMpvInstallResult(false, $"Ошибка установки libmpv: {ex.Message}");
        }
        finally
        {
            if (tempDir is not null && Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); }
                catch { }
            }
        }
    }

    private static string? FindSystemTar()
    {
        var sysTar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
        if (File.Exists(sysTar)) return sysTar;
        return null;
    }

    private static async Task<string?> ExtractLibMpvWithHiddenTarAsync(string tarPath, string archivePath, string destDir, CancellationToken ct)
    {
        async Task<bool> RunTarAsync(params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = tarPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null) return false;

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch { }
            });

            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await outTask.ConfigureAwait(false);
            _ = await errTask.ConfigureAwait(false);
            return proc.ExitCode == 0;
        }

        // First try targeted single-file extraction, fall back to full extraction if needed
        if (!await RunTarAsync("-xf", archivePath, "-C", destDir, "libmpv-2.dll").ConfigureAwait(false))
        {
            if (!await RunTarAsync("-xf", archivePath, "-C", destDir).ConfigureAwait(false))
                return null;
        }

        return Directory.EnumerateFiles(destDir, "libmpv-2.dll", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public void Dispose() => _httpClient.Dispose();
}
