using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public UpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"clipcutter_upd_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private string NewStatePath() => Path.Combine(_tempDir, $"state_{Guid.NewGuid():N}.json");

    private static string MakeReleaseJson(
        string tag,
        bool draft = false,
        bool prerelease = false,
        string? body = "Release notes",
        params string[] assetNames)
    {
        var assets = string.Join(",", assetNames.Select(n => $$"""{"name":"{{n}}"}"""));
        return $$"""
        {
          "tag_name": "{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "body": "{{body}}",
          "assets": [{{assets}}]
        }
        """;
    }

    [Fact]
    public async Task CheckAsync_SemVerNumericComparison_190To1100_DetectsUpdateAndBuildsFixedUrl()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                MakeReleaseJson("v1.10.0", assetNames: "ClipCutter-v1.10.0-win-x64-setup.exe"),
                Encoding.UTF8, "application/json")
        });

        using var svc = new GitHubReleaseService("owner/clip-cutter", "1.9.0+abc123", handler, NewStatePath());
        var res = await svc.CheckAsync(manualCheck: true);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.Equal("1.9.0", res.CurrentVersion);
        Assert.Equal("1.10.0", res.LatestVersion);
        Assert.Equal("https://github.com/owner/clip-cutter/releases/tag/v1.10.0", res.ReleaseUrl);
    }

    [Fact]
    public async Task CheckAsync_SameOrOlderVersionOrBuildMeta_ReturnsUpToDate()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                MakeReleaseJson("v1.0.0", assetNames: "ClipCutter-v1.0.0-win-x64-portable.zip"),
                Encoding.UTF8, "application/json")
        });

        using var sameSvc = new GitHubReleaseService("owner/repo", "1.0.0+deadbeef", handler, NewStatePath());
        var sameRes = await sameSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.UpToDate, sameRes.Status);

        using var newerSvc = new GitHubReleaseService("owner/repo", "1.2.0", handler, NewStatePath());
        var olderRes = await newerSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.UpToDate, olderRes.Status);
    }

    [Fact]
    public async Task CheckAsync_PrereleaseAndMalformedTags_AreRejectedProperly()
    {
        var preHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                MakeReleaseJson("v1.1.0-rc.1", prerelease: true, assetNames: "ClipCutter-v1.1.0-rc.1-win-x64-setup.exe"),
                Encoding.UTF8, "application/json")
        });
        using var preSvc = new GitHubReleaseService("owner/repo", "1.0.0", preHandler, NewStatePath());
        var preRes = await preSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.UpToDate, preRes.Status);

        var badTagHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                MakeReleaseJson("release-2026", assetNames: "ClipCutter-v1.1.0-win-x64-setup.exe"),
                Encoding.UTF8, "application/json")
        });
        using var badSvc = new GitHubReleaseService("owner/repo", "1.0.0", badTagHandler, NewStatePath());
        var badRes = await badSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.InvalidResponse, badRes.Status);
    }

    [Fact]
    public async Task CheckAsync_MissingWinX64Asset_ReturnsIncompleteRelease()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                MakeReleaseJson("v1.1.0", assetNames: "SHA256SUMS.txt"),
                Encoding.UTF8, "application/json")
        });

        using var svc = new GitHubReleaseService("owner/repo", "1.0.0", handler, NewStatePath());
        var res = await svc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.IncompleteRelease, res.Status);
    }

    [Fact]
    public async Task CheckAsync_SkippedVersion_SkipsOnlyThatVersionOnAutoCheck_ManualBypassesSkip()
    {
        var statePath = NewStatePath();
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                MakeReleaseJson("v1.1.0", assetNames: "ClipCutter-v1.1.0-win-x64-setup.exe"),
                Encoding.UTF8, "application/json")
        });

        using var svc = new GitHubReleaseService("owner/repo", "1.0.0", handler, statePath);
        var autoSkipped = await svc.CheckAsync(skippedVersion: "1.1.0", manualCheck: false);
        Assert.Equal(UpdateCheckStatus.SkippedByUser, autoSkipped.Status);

        var manualRes = await svc.CheckAsync(skippedVersion: "1.1.0", manualCheck: true);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, manualRes.Status);

        // Skipping 1.0.5 must NOT hide 1.1.0
        var autoNewer = await svc.CheckAsync(skippedVersion: "1.0.5", manualCheck: false);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, autoNewer.Status);
    }

    [Fact]
    public async Task CheckAsync_RateLimitAndNetworkErrors_NeverReportUpToDate()
    {
        var rateHandler = new StubHttpHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(15));
            return r;
        });
        using var rateSvc = new GitHubReleaseService("owner/repo", "1.0.0", rateHandler, NewStatePath());
        var rateRes = await rateSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.RateLimited, rateRes.Status);
        Assert.NotNull(rateRes.RetryAfter);

        var netHandler = new StubHttpHandler(_ => throw new HttpRequestException("Offline"));
        using var netSvc = new GitHubReleaseService("owner/repo", "1.0.0", netHandler, NewStatePath());
        var netRes = await netSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.NetworkError, netRes.Status);
    }

    [Fact]
    public async Task CheckAsync_ETag304_AndUnconfiguredRepo_AndCancellation()
    {
        // Unconfigured repo makes zero HTTP calls
        var calls = 0;
        var countingHandler = new StubHttpHandler(req =>
        {
            calls++;
            if (req.Headers.TryGetValues("If-None-Match", out var etags) && etags.Contains("\"etag-1\""))
                return new HttpResponseMessage(HttpStatusCode.NotModified);

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    MakeReleaseJson("v1.1.0", assetNames: "ClipCutter-v1.1.0-win-x64-portable.zip"),
                    Encoding.UTF8, "application/json")
            };
            resp.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
            return resp;
        });

        using var unconfSvc = new GitHubReleaseService("", "1.0.0", countingHandler, NewStatePath());
        var unconfRes = await unconfSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.NotConfigured, unconfRes.Status);
        Assert.Equal(0, calls);

        // ETag conditional request on manual re-check returns 304 and still evaluates cached release
        var statePath = NewStatePath();
        using var etagSvc = new GitHubReleaseService("owner/repo", "1.0.0", countingHandler, statePath);
        var first = await etagSvc.CheckAsync(manualCheck: true);
        var second = await etagSvc.CheckAsync(manualCheck: true);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, first.Status);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, second.Status);
        Assert.Equal(2, calls);

        // Cancellation propagates cleanly (e.g. window closed)
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => etagSvc.CheckAsync(manualCheck: true, ct: cts.Token));
    }

    [Fact]
    public async Task CheckAsync_PrereleaseCurrentVersion_AutomaticallyTracksNewerRcAndStable()
    {
        var listJson = "[" +
            MakeReleaseJson("v1.0.0-rc.9", draft: true, prerelease: true, assetNames: ["ClipCutter-v1.0.0-rc.9-win-x64-setup.exe", "SHA256SUMS.txt"]) + "," +
            MakeReleaseJson("v1.0.0-rc.2", draft: false, prerelease: true, assetNames: ["ClipCutter-v1.0.0-rc.2-win-x64-setup.exe", "SHA256SUMS.txt"]) + "," +
            MakeReleaseJson("v1.0.0-rc.1", draft: false, prerelease: true, assetNames: ["ClipCutter-v1.0.0-rc.1-win-x64-setup.exe", "SHA256SUMS.txt"]) +
            "]";

        string? requestedUri = null;
        var handler = new StubHttpHandler(req =>
        {
            requestedUri = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(listJson, Encoding.UTF8, "application/json")
            };
        });

        using var rcSvc = new GitHubReleaseService("owner/clip-cutter", "1.0.0-rc.1", handler, NewStatePath());
        var res = await rcSvc.CheckAsync(manualCheck: true);

        Assert.Contains("/releases?per_page=", requestedUri);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.Equal("1.0.0-rc.2", res.LatestVersion);
        Assert.True(res.IsPrerelease);
        Assert.True(res.CanDownloadInstaller);
        Assert.Equal("https://github.com/owner/clip-cutter/releases/download/v1.0.0-rc.2/ClipCutter-v1.0.0-rc.2-win-x64-setup.exe", res.InstallerDownloadUrl);
        Assert.Equal("https://github.com/owner/clip-cutter/releases/download/v1.0.0-rc.2/SHA256SUMS.txt", res.ChecksumsDownloadUrl);
    }

    [Fact]
    public async Task DownloadVerifiedInstallerAsync_VerifiesSha256AndRejectsTampering()
    {
        var installerBytes = Encoding.UTF8.GetBytes("FAKE-INNO-SETUP-INSTALLER-PAYLOAD-1.0.0-RC.3");
        var realHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(installerBytes)).ToLowerInvariant();
        var goodSums = $"{realHash}  ClipCutter-v1.0.0-rc.3-win-x64-setup.exe\n";
        var badSums = $"{new string('a', 64)}  ClipCutter-v1.0.0-rc.3-win-x64-setup.exe\n";

        var update = new UpdateCheckResult(
            Status: UpdateCheckStatus.UpdateAvailable,
            CurrentVersion: "1.0.0-rc.2",
            LatestVersion: "1.0.0-rc.3",
            ReleaseTag: "v1.0.0-rc.3",
            ReleaseUrl: "https://github.com/owner/clip-cutter/releases/tag/v1.0.0-rc.3",
            InstallerDownloadUrl: "https://github.com/owner/clip-cutter/releases/download/v1.0.0-rc.3/ClipCutter-v1.0.0-rc.3-win-x64-setup.exe",
            ChecksumsDownloadUrl: "https://github.com/owner/clip-cutter/releases/download/v1.0.0-rc.3/SHA256SUMS.txt",
            IsPrerelease: true);

        var dlDir = Path.Combine(_tempDir, "dl_ok");
        var okHandler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(goodSums) };
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installerBytes) };
            resp.Content.Headers.ContentLength = installerBytes.Length;
            return resp;
        });

        using var okSvc = new GitHubReleaseService("owner/clip-cutter", "1.0.0-rc.2", okHandler, NewStatePath());
        var okRes = await okSvc.DownloadVerifiedInstallerAsync(update, downloadDirectory: dlDir);
        Assert.True(okRes.Success, okRes.Message);
        Assert.NotNull(okRes.InstallerPath);
        Assert.True(File.Exists(okRes.InstallerPath));
        Assert.Equal(installerBytes, await File.ReadAllBytesAsync(okRes.InstallerPath!));

        var badDir = Path.Combine(_tempDir, "dl_bad");
        var badHandler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(badSums) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installerBytes) };
        });

        using var badSvc = new GitHubReleaseService("owner/clip-cutter", "1.0.0-rc.2", badHandler, NewStatePath());
        var badRes = await badSvc.DownloadVerifiedInstallerAsync(update, downloadDirectory: badDir);
        Assert.False(badRes.Success);
        Assert.Contains("SHA-256", badRes.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(badDir));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }
}
