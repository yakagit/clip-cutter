using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace ClipCutter.Tests;

public sealed class IntegrationTests : IClassFixture<SyntheticMediaFixture>
{
    private readonly SyntheticMediaFixture _fixture;
    private readonly ITestOutputHelper _output;

    public IntegrationTests(SyntheticMediaFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    public async Task Export_MultiTrackClip_WithAudioMix_CompletesAndProbesCleanly()
    {
        if (!_fixture.HasFfmpeg)
        {
            _output.WriteLine("Skipping integration test: FFmpeg not found on machine.");
            return;
        }

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        Assert.Equal(1280, info.Video.Width);
        Assert.Equal(720, info.Video.Height);
        Assert.Equal(2, info.AudioTracks.Count);

        var outPath = Path.Combine(_fixture.TempRoot, $"export_mix_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var progressReports = 0;
        var progress = new Progress<ExportProgress>(_ => Interlocked.Increment(ref progressReports));

        var result = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = _fixture.MultiTrackClipPath,
            OutputPath = outPath,
            StartSec = 0.5,
            EndSec = 3.5,
            OptimizeSize = true,
            Preset = ExportPreset.Balanced,
            AudioMode = AudioExportMode.MixAll
        }, progress);

        _output.WriteLine($"Exported in {result.ElapsedSec}s (GPU={result.UsedGpuPipeline}): {result.OutputSizeMB} MB, {result.DurationSec}s, reports={progressReports}");
        Assert.True(File.Exists(outPath));
        Assert.InRange(result.DurationSec, 2.5, 3.6);
        Assert.Equal(1280, result.Video.Width);
        Assert.Equal(720, result.Video.Height);

        var outInfo = await probe.ProbeAsync(outPath);
        Assert.Single(outInfo.AudioTracks); // 2 tracks mixed into 1 stereo track
    }

    [Fact]
    public async Task Export_StreamCopy_And_TargetSize_WorkOnSyntheticClip()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        var exporter = new VideoExporter(probe);

        var copyOut = Path.Combine(_fixture.TempRoot, $"copy_{Guid.NewGuid():N}.mp4");
        var targetOut = Path.Combine(_fixture.TempRoot, $"target_{Guid.NewGuid():N}.mp4");

        // 1. Stream Copy
        var copyRes = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = _fixture.MultiTrackClipPath,
            OutputPath = copyOut,
            StartSec = 0.0,
            EndSec = 2.5,
            OptimizeSize = false,
            UseStreamCopy = true,
            AudioMode = AudioExportMode.MixAll
        });
        Assert.True(File.Exists(copyOut));
        Assert.False(copyRes.UsedGpuPipeline);

        // 2. Target size (1 MB)
        var targetRes = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = _fixture.MultiTrackClipPath,
            OutputPath = targetOut,
            StartSec = 0.0,
            EndSec = 4.0,
            OptimizeSize = true,
            TargetSizeMB = 1.0,
            AudioMode = AudioExportMode.MixAll
        });
        Assert.True(File.Exists(targetOut));
        Assert.True(targetRes.OutputSizeMB <= 1.25, $"Expected ~<=1 MB, got {targetRes.OutputSizeMB} MB");
    }

    [Fact]
    public async Task Export_SilentClip_And_CyrillicPath_SucceedCleanly()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var exporter = new VideoExporter(probe);

        // Silent clip
        var silentInfo = await probe.ProbeAsync(_fixture.SilentClipPath);
        Assert.Empty(silentInfo.AudioTracks);

        var silentOut = Path.Combine(_fixture.TempRoot, $"silent_out_{Guid.NewGuid():N}.mp4");
        var silentRes = await exporter.ExportAsync(silentInfo, new ExportOptions
        {
            InputPath = _fixture.SilentClipPath,
            OutputPath = silentOut,
            StartSec = 0.2,
            EndSec = 2.5,
            OptimizeSize = true,
            Preset = ExportPreset.X264Cpu,
            AudioMode = AudioExportMode.MixAll
        });
        Assert.True(File.Exists(silentOut));
        var probedSilentOut = await probe.ProbeAsync(silentOut);
        Assert.Empty(probedSilentOut.AudioTracks);

        // Cyrillic path with spaces
        var cyrInfo = await probe.ProbeAsync(_fixture.CyrillicClipPath);
        var cyrOut = Path.Combine(Path.GetDirectoryName(_fixture.CyrillicClipPath)!, "Готовый клип тест.mp4");
        var cyrRes = await exporter.ExportAsync(cyrInfo, new ExportOptions
        {
            InputPath = _fixture.CyrillicClipPath,
            OutputPath = cyrOut,
            StartSec = 0.5,
            EndSec = 2.5,
            OptimizeSize = false,
            UseStreamCopy = true
        });
        Assert.True(File.Exists(cyrOut));
        Assert.True(cyrRes.OutputSizeMB > 0);
    }

    [Fact]
    public async Task FilmstripAndWaveform_ExtractAndCacheWithoutDeadlock()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        var silentInfo = await probe.ProbeAsync(_fixture.SilentClipPath);
        var tempCache = Path.Combine(_fixture.TempRoot, $"cache_{Guid.NewGuid():N}");

        var filmstrip = new FilmstripService(tempCache);
        var waveform = new WaveformService(tempCache);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var stripRes = await filmstrip.ExtractAsync(info, count: 8, height: 64, ct: cts.Token);
        var waveRes = await waveform.ExtractAsync(info, buckets: 120, ct: cts.Token);
        var silentWaveRes = await waveform.ExtractAsync(silentInfo, buckets: 120, ct: cts.Token);

        _output.WriteLine($"Filmstrip: {stripRes.FramePaths.Count} frames, Waveform max={waveRes.Peaks.Max():0.00}");
        Assert.True(stripRes.FramePaths.Count >= 4);
        Assert.Equal(120, waveRes.Peaks.Length);
        Assert.True(waveRes.HasAudio);
        Assert.True(waveRes.Peaks.Max() > 0.1f);
        Assert.False(silentWaveRes.HasAudio);
    }
}
