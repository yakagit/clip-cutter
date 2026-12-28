using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class FfmpegInstallerAndRecoveryTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static (byte[] ZipBytes, string ZipSha, string FfmpegSha, string FfprobeSha) BuildSyntheticFfmpegZip(
        byte[]? ffmpegBytes = null,
        byte[]? ffprobeBytes = null)
    {
        ffmpegBytes ??= Encoding.UTF8.GetBytes("FAKE-FFMPEG-BINARY-PAYLOAD-9.1");
        ffprobeBytes ??= Encoding.UTF8.GetBytes("FAKE-FFPROBE-BINARY-PAYLOAD-9.1");

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e1 = zip.CreateEntry("ffmpeg-9.1-essentials_build/bin/ffmpeg.exe");
            using (var s1 = e1.Open()) s1.Write(ffmpegBytes);

            var e2 = zip.CreateEntry("ffmpeg-9.1-essentials_build/bin/ffprobe.exe");
            using (var s2 = e2.Open()) s2.Write(ffprobeBytes);

            var e3 = zip.CreateEntry("ffmpeg-9.1-essentials_build/README.txt");
            using (var s3 = e3.Open()) s3.Write(Encoding.UTF8.GetBytes("readme"));
        }

        var zipBytes = ms.ToArray();
        return (
            zipBytes,
            Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant(),
            Convert.ToHexString(SHA256.HashData(ffmpegBytes)).ToLowerInvariant(),
            Convert.ToHexString(SHA256.HashData(ffprobeBytes)).ToLowerInvariant());
    }

    [Fact]
    public async Task FfmpegInstaller_DownloadsVerifiesAndExtractsAtomically_WithNoLeftoverTempFiles()
    {
        var tempTarget = Path.Combine(Path.GetTempPath(), $"cc_ff_inst_{Guid.NewGuid():N}");
        var (zipBytes, zipSha, ffSha, probeSha) = BuildSyntheticFfmpegZip();

        try
        {
            using var handler = new StubHttpMessageHandler((_, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zipBytes)
                };
                resp.Content.Headers.ContentLength = zipBytes.Length;
                return Task.FromResult(resp);
            });

            using var svc = new FfmpegInstallerService(
                httpMessageHandler: handler,
                targetBinDirectory: tempTarget,
                downloadUrl: "https://example.invalid/ffmpeg.zip",
                expectedZipSha256: zipSha,
                expectedFfmpegSha256: ffSha,
                expectedFfprobeSha256: probeSha,
                minimumDiskBytes: 1024);

            var stages = new List<FfmpegInstallStage>();
            var progress = new Progress<FfmpegInstallProgress>(p => stages.Add(p.Stage));

            var res = await svc.InstallAsync(progress);

            Assert.True(res.Success, res.Message);
            Assert.False(res.WasCancelled);
            Assert.NotNull(res.FfmpegPath);
            Assert.NotNull(res.FfprobePath);
            Assert.True(File.Exists(res.FfmpegPath));
            Assert.True(File.Exists(res.FfprobePath));
            Assert.Equal(ffSha, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(res.FfmpegPath!))).ToLowerInvariant());
            Assert.Equal(probeSha, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(res.FfprobePath!))).ToLowerInvariant());
            Assert.Empty(Directory.GetDirectories(tempTarget, ".tmp_install_*"));
        }
        finally
        {
            if (Directory.Exists(tempTarget))
                Directory.Delete(tempTarget, recursive: true);
        }
    }

    [Fact]
    public async Task FfmpegInstaller_RejectsCorruptArchiveSha256_WithoutWritingBinaries()
    {
        var tempTarget = Path.Combine(Path.GetTempPath(), $"cc_ff_badzip_{Guid.NewGuid():N}");
        var (zipBytes, _, ffSha, probeSha) = BuildSyntheticFfmpegZip();

        try
        {
            using var handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) }));

            using var svc = new FfmpegInstallerService(
                httpMessageHandler: handler,
                targetBinDirectory: tempTarget,
                downloadUrl: "https://example.invalid/ffmpeg.zip",
                expectedZipSha256: new string('0', 64),
                expectedFfmpegSha256: ffSha,
                expectedFfprobeSha256: probeSha,
                minimumDiskBytes: 1024);

            var res = await svc.InstallAsync();

            Assert.False(res.Success);
            Assert.Contains("Контрольная сумма", res.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(tempTarget, "ffmpeg.exe")));
            Assert.False(File.Exists(Path.Combine(tempTarget, "ffprobe.exe")));
            Assert.Empty(Directory.GetDirectories(tempTarget, ".tmp_install_*"));
        }
        finally
        {
            if (Directory.Exists(tempTarget))
                Directory.Delete(tempTarget, recursive: true);
        }
    }

    [Fact]
    public async Task FfmpegInstaller_RejectsCorruptBinarySha256_WithoutWritingBinaries()
    {
        var tempTarget = Path.Combine(Path.GetTempPath(), $"cc_ff_badbin_{Guid.NewGuid():N}");
        var (zipBytes, zipSha, _, probeSha) = BuildSyntheticFfmpegZip();

        try
        {
            using var handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) }));

            using var svc = new FfmpegInstallerService(
                httpMessageHandler: handler,
                targetBinDirectory: tempTarget,
                downloadUrl: "https://example.invalid/ffmpeg.zip",
                expectedZipSha256: zipSha,
                expectedFfmpegSha256: new string('f', 64),
                expectedFfprobeSha256: probeSha,
                minimumDiskBytes: 1024);

            var res = await svc.InstallAsync();

            Assert.False(res.Success);
            Assert.Contains("ffmpeg.exe", res.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(tempTarget, "ffmpeg.exe")));
            Assert.Empty(Directory.GetDirectories(tempTarget, ".tmp_install_*"));
        }
        finally
        {
            if (Directory.Exists(tempTarget))
                Directory.Delete(tempTarget, recursive: true);
        }
    }

    [Fact]
    public async Task FfmpegInstaller_HandlesHttpErrorAndCancellationCleanly()
    {
        var tempTarget = Path.Combine(Path.GetTempPath(), $"cc_ff_err_{Guid.NewGuid():N}");
        try
        {
            using var httpErrHandler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

            using var svcErr = new FfmpegInstallerService(
                httpMessageHandler: httpErrHandler,
                targetBinDirectory: tempTarget,
                downloadUrl: "https://example.invalid/ffmpeg.zip",
                expectedZipSha256: null,
                expectedFfmpegSha256: null,
                expectedFfprobeSha256: null,
                minimumDiskBytes: 1024);

            var errRes = await svcErr.InstallAsync();
            Assert.False(errRes.Success);
            Assert.False(errRes.WasCancelled);
            Assert.Contains("503", errRes.Message);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            using var cancelHandler = new StubHttpMessageHandler((_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });

            using var svcCancel = new FfmpegInstallerService(
                httpMessageHandler: cancelHandler,
                targetBinDirectory: tempTarget,
                downloadUrl: "https://example.invalid/ffmpeg.zip",
                expectedZipSha256: null,
                expectedFfmpegSha256: null,
                expectedFfprobeSha256: null,
                minimumDiskBytes: 1024);

            var cancelRes = await svcCancel.InstallAsync(ct: cts.Token);
            Assert.False(cancelRes.Success);
            Assert.True(cancelRes.WasCancelled);
            Assert.Empty(Directory.GetDirectories(tempTarget, ".tmp_install_*"));
        }
        finally
        {
            if (Directory.Exists(tempTarget))
                Directory.Delete(tempTarget, recursive: true);
        }
    }

    [Fact]
    public async Task FfmpegInstaller_RejectsInsufficientDiskSpaceBeforeNetwork()
    {
        var tempTarget = Path.Combine(Path.GetTempPath(), $"cc_ff_space_{Guid.NewGuid():N}");
        var networkCalled = false;
        try
        {
            using var handler = new StubHttpMessageHandler((_, _) =>
            {
                networkCalled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });

            using var svc = new FfmpegInstallerService(
                httpMessageHandler: handler,
                targetBinDirectory: tempTarget,
                downloadUrl: "https://example.invalid/ffmpeg.zip",
                minimumDiskBytes: long.MaxValue / 2);

            var res = await svc.InstallAsync();
            Assert.False(res.Success);
            Assert.False(networkCalled);
            Assert.Contains("места", res.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempTarget))
                Directory.Delete(tempTarget, recursive: true);
        }
    }

    [Fact]
    public async Task FfprobeService_ZeroByteFile_ThrowsFriendlyMessage()
    {
        var emptyFile = Path.Combine(Path.GetTempPath(), $"cc_empty_{Guid.NewGuid():N}.mp4");
        try
        {
            await File.WriteAllBytesAsync(emptyFile, Array.Empty<byte>());
            var probe = new FfprobeService();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ProbeAsync(emptyFile));
            Assert.Contains("пустой", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(emptyFile))
                File.Delete(emptyFile);
        }
    }

    [Fact]
    public void FfprobeService_FormatFriendlyProbeError_TranslatesCommonErrors()
    {
        var moov = FfprobeService.FormatFriendlyProbeError(1, "[mov,mp4] moov atom not found", @"C:\rec.mp4");
        Assert.Contains("moov", moov, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("запись", moov, StringComparison.OrdinalIgnoreCase);

        var perm = FfprobeService.FormatFriendlyProbeError(1, "C:\\rec.mp4: Permission denied", @"C:\rec.mp4");
        Assert.Contains("доступа", perm, StringComparison.OrdinalIgnoreCase);

        var invalid = FfprobeService.FormatFriendlyProbeError(1, "Invalid data found when processing input", @"C:\bad.mp4");
        Assert.Contains("повреждён", invalid, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FfmpegLocator_DiagnoseWithOverrides_WarnsOnMissingCustomPath()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"nonexistent_{Guid.NewGuid():N}", "ffmpeg.exe");
        var diag = await FfmpegLocator.DiagnoseWithOverridesAsync(missingPath, null, null);
        Assert.NotNull(diag.CustomPathWarning);
        Assert.Contains("ffmpeg.exe", diag.CustomPathWarning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FfmpegLocator_DescribeFfmpegSource_ClassifiesKnownLocations()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        Assert.Equal("встроен в Clip Cutter", FfmpegLocator.DescribeFfmpegSource(bundled));

        var managed = Path.Combine(FfmpegLocator.ManagedBinDirectory, "ffmpeg.exe");
        Assert.Equal("установлен автоматически", FfmpegLocator.DescribeFfmpegSource(managed));

        var system = @"C:\ffmpeg\bin\ffmpeg.exe";
        Assert.Equal("системный (PATH / WinGet)", FfmpegLocator.DescribeFfmpegSource(system));
    }

    [Fact]
    public void FfmpegLocator_LocateFallbackVulkanLoader_FindsBundledFallbackWhenPresent()
    {
        var found = FfmpegLocator.LocateFallbackVulkanLoader();
        Assert.NotNull(found);
        Assert.True(File.Exists(found));
        Assert.EndsWith("vulkan-1.dll", found, StringComparison.OrdinalIgnoreCase);
    }
}
