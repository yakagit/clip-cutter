using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace ClipCutter.Tests;

public sealed class ComposeTests : IClassFixture<SyntheticMediaFixture>
{
    private readonly SyntheticMediaFixture _fixture;
    private readonly ITestOutputHelper _output;

    public ComposeTests(SyntheticMediaFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private static VideoInfo MakeVideo(
        string path,
        int width = 1920,
        int height = 1080,
        double fps = 60,
        double duration = 10,
        string codec = "h264",
        bool hasAudio = true)
    {
        var audio = hasAudio
            ? new List<AudioTrackInfo> { new(0, 1, "aac", 2, "stereo", 48000, 128, "", "") }
            : new List<AudioTrackInfo>();

        return new VideoInfo(
            FilePath: path,
            FileName: Path.GetFileName(path),
            Extension: Path.GetExtension(path),
            FormatName: "mp4",
            SizeBytes: 10_000_000,
            DurationSec: duration,
            BitrateMbps: 8,
            Video: new VideoStreamInfo(0, codec, "High", "yuv420p", width, height, fps, fps, "bt709", false),
            AudioTracks: audio);
    }

    [Fact]
    public void CanUseFastConcat_ReturnsTrue_ForCompatibleClips_AndFalse_OnMismatchOrTransition()
    {
        var a = MakeVideo(@"C:\clips\a.mp4", 1920, 1080, 60, 10, "h264", true);
        var b = MakeVideo(@"C:\clips\b.mp4", 1920, 1080, 60, 8, "h264", true);
        var c720 = MakeVideo(@"C:\clips\c.mp4", 1280, 720, 60, 8, "h264", true);
        var silent = MakeVideo(@"C:\clips\s.mp4", 1920, 1080, 60, 8, "h264", false);

        var baseOpts = new MergeOptions
        {
            Clips = [new MergeClipItem { FilePath = a.FilePath }, new MergeClipItem { FilePath = b.FilePath }],
            OutputPath = @"C:\out\merged.mp4",
            PreferFastConcat = true,
            Transition = MergeTransitionType.None
        };

        Assert.True(ComposeArgumentBuilder.CanUseFastConcat(
            [(baseOpts.Clips[0], a), (baseOpts.Clips[1], b)], baseOpts));

        // Transition disables fast concat
        var withTrans = new MergeOptions
        {
            Clips = baseOpts.Clips,
            OutputPath = baseOpts.OutputPath,
            PreferFastConcat = true,
            Transition = MergeTransitionType.Fade
        };
        Assert.False(ComposeArgumentBuilder.CanUseFastConcat(
            [(baseOpts.Clips[0], a), (baseOpts.Clips[1], b)], withTrans));

        // Different resolution disables fast concat
        Assert.False(ComposeArgumentBuilder.CanUseFastConcat(
            [(baseOpts.Clips[0], a), (new MergeClipItem { FilePath = c720.FilePath }, c720)], baseOpts));

        // Audio + silent mismatch disables fast concat
        Assert.False(ComposeArgumentBuilder.CanUseFastConcat(
            [(baseOpts.Clips[0], a), (new MergeClipItem { FilePath = silent.FilePath }, silent)], baseOpts));
    }

    [Fact]
    public void GenerateConcatListContent_EscapesQuotes_AndIncludesTrimPoints()
    {
        var v1 = MakeVideo(@"C:\clips\it's clip 1.mp4", duration: 10);
        var v2 = MakeVideo(@"C:\clips\clip2.mp4", duration: 6);
        var item1 = new MergeClipItem { FilePath = v1.FilePath, StartSec = 1.5, EndSec = 4.25 };
        var item2 = new MergeClipItem { FilePath = v2.FilePath };

        var content = ComposeArgumentBuilder.GenerateConcatListContent([(item1, v1), (item2, v2)]);

        Assert.Contains(@"it'\''s clip 1.mp4", content);
        Assert.Contains("inpoint 1.5", content);
        Assert.Contains("outpoint 4.25", content);
        Assert.DoesNotContain("inpoint 0", content);
    }

    [Fact]
    public void BuildMergeCommand_HeterogeneousWithSilentAndXfade_GeneratesAnullsrcAndXfade()
    {
        var a = MakeVideo(@"C:\clips\a.mp4", 1920, 1080, 60, 5, "h264", hasAudio: true);
        var b = MakeVideo(@"C:\clips\b.mp4", 1280, 720, 30, 4, "hevc", hasAudio: false);

        var opts = new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = a.FilePath, StartSec = 0, EndSec = 4 },
                new MergeClipItem { FilePath = b.FilePath, StartSec = 0, EndSec = 3 }
            ],
            OutputPath = @"C:\out\merged.mp4",
            Transition = MergeTransitionType.FadeBlack,
            TransitionDurationSec = 0.5,
            PreferHardwareEncoding = false
        };

        var built = ComposeArgumentBuilder.BuildMergeCommand(
            [(opts.Clips[0], a), (opts.Clips[1], b)],
            opts,
            capabilities: HardwareCapabilities.CpuFallback());

        Assert.Equal(ComposeMode.MergeFilterComplex, built.Mode);
        Assert.Equal(6.5, built.ExpectedDurationSec, 2);
        var fcIdx = built.Arguments.ToList().IndexOf("-filter_complex");
        Assert.True(fcIdx >= 0);
        var fc = built.Arguments[fcIdx + 1];

        Assert.Contains("anullsrc=channel_layout=stereo:sample_rate=48000", fc);
        Assert.Contains("xfade=transition=fadeblack:duration=0.5:offset=3.5", fc);
        Assert.Contains("acrossfade=d=0.5", fc);
    }

    [Fact]
    public void BuildPipCommand_MultiOverlayWithTimingOpacityAndAudio_GeneratesValidFilterGraph()
    {
        var main = MakeVideo(@"C:\clips\main.mp4", 1920, 1080, 60, 10, hasAudio: true);
        var ov1 = MakeVideo(@"C:\clips\cam.mp4", 1280, 720, 30, 6, hasAudio: true);
        var ov2 = MakeVideo(@"C:\clips\badge.mp4", 640, 360, 30, 3, hasAudio: false);

        var opts = new PipOptions
        {
            BaseVideoPath = main.FilePath,
            BaseStartSec = 0,
            BaseEndSec = 8,
            BaseAudioVolume = 1.0,
            Overlays =
            [
                new OverlayClipItem
                {
                    FilePath = ov1.FilePath,
                    Position = OverlayPositionPreset.BottomRight,
                    ScalePercent = 25,
                    TimelineStartSec = 1.0,
                    TimelineEndSec = 5.0,
                    IncludeAudio = true,
                    AudioVolume = 0.6
                },
                new OverlayClipItem
                {
                    FilePath = ov2.FilePath,
                    Position = OverlayPositionPreset.Custom,
                    PositionXPercent = 10,
                    PositionYPercent = 15,
                    ScalePercent = 20,
                    Opacity = 0.75,
                    TimelineStartSec = 2.0,
                    TimelineEndSec = 4.5,
                    IncludeAudio = false
                }
            ],
            OutputPath = @"C:\out\pip.mp4",
            PreferHardwareEncoding = false
        };

        var built = ComposeArgumentBuilder.BuildPipCommand(
            main,
            [(opts.Overlays[0], ov1), (opts.Overlays[1], ov2)],
            opts,
            capabilities: HardwareCapabilities.CpuFallback());

        Assert.Equal(ComposeMode.PipOverlay, built.Mode);
        Assert.Equal(8.0, built.ExpectedDurationSec, 2);

        var fcIdx = built.Arguments.ToList().IndexOf("-filter_complex");
        Assert.True(fcIdx >= 0);
        var fc = built.Arguments[fcIdx + 1];

        Assert.Contains("scale=480:-2:flags=lanczos", fc);
        Assert.Contains("enable='between(t,1,5)'", fc);
        Assert.Contains("colorchannelmixer=aa=0.75", fc);
        Assert.Contains("enable='between(t,2,4.5)'", fc);
        Assert.Contains("adelay=1000|1000", fc);
        Assert.Contains("amix=inputs=2:duration=first", fc);
    }

    [Fact]
    public async Task Integration_Merge_FastConcat_ProducesValidOutput()
    {
        if (!_fixture.HasFfmpeg)
        {
            _output.WriteLine("Skipping integration test: FFmpeg not found.");
            return;
        }

        var outPath = Path.Combine(_fixture.TempRoot, $"fast_merge_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.MultiTrackClipPath },
                new MergeClipItem { FilePath = _fixture.CyrillicClipPath }
            ],
            OutputPath = outPath,
            PreferFastConcat = true,
            Transition = MergeTransitionType.None
        });

        _output.WriteLine($"Fast concat merge: {res.ModeLabel}, dur={res.DurationSec}s, size={res.OutputSizeMB} MB");
        Assert.True(File.Exists(outPath));
        Assert.Contains("Быстрая склейка", res.ModeLabel);
        Assert.Equal(1280, res.Video.Width);
        Assert.Equal(720, res.Video.Height);
        Assert.InRange(res.DurationSec, 7.8, 8.2);
    }

    [Fact]
    public async Task Integration_Merge_HeterogeneousWithSilentClipAndXfade_SucceedsCleanly()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"hetero_xfade_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.MultiTrackClipPath, StartSec = 0, EndSec = 2.5 },
                new MergeClipItem { FilePath = _fixture.SilentClipPath, StartSec = 0, EndSec = 2.0 }
            ],
            OutputPath = outPath,
            PreferFastConcat = true,
            Transition = MergeTransitionType.Fade,
            TransitionDurationSec = 0.5,
            PreferHardwareEncoding = false
        });

        _output.WriteLine($"Heterogeneous xfade merge: {res.ModeLabel}, dur={res.DurationSec}s, {res.Video.Width}x{res.Video.Height}");
        Assert.True(File.Exists(outPath));
        Assert.Equal(1280, res.Video.Width);
        Assert.Equal(720, res.Video.Height);
        Assert.InRange(res.DurationSec, 3.4, 4.6); // ~2.5 + 2.0 - 0.5 = 4.0s

        var probe = new FfprobeService();
        var outInfo = await probe.ProbeAsync(outPath);
        Assert.Single(outInfo.AudioTracks);
    }

    [Fact]
    public async Task Integration_PipOverlay_WithTimingOpacityAndAudioMix_SucceedsCleanly()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"pip_out_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.ComposePipAsync(new PipOptions
        {
            BaseVideoPath = _fixture.MultiTrackClipPath,
            BaseStartSec = 0,
            BaseEndSec = 3.5,
            BaseAudioVolume = 1.0,
            Overlays =
            [
                new OverlayClipItem
                {
                    FilePath = _fixture.SilentClipPath,
                    Position = OverlayPositionPreset.BottomRight,
                    ScalePercent = 30,
                    Opacity = 0.85,
                    TimelineStartSec = 0.5,
                    TimelineEndSec = 2.5,
                    IncludeAudio = false
                },
                new OverlayClipItem
                {
                    FilePath = _fixture.CyrillicClipPath,
                    SourceStartSec = 0.5,
                    SourceEndSec = 2.0,
                    Position = OverlayPositionPreset.TopLeft,
                    ScalePercent = 20,
                    Opacity = 1.0,
                    TimelineStartSec = 1.0,
                    TimelineEndSec = 2.5,
                    IncludeAudio = true,
                    AudioVolume = 0.5
                }
            ],
            OutputPath = outPath,
            PreferHardwareEncoding = false
        });

        _output.WriteLine($"PiP compose: {res.ModeLabel}, dur={res.DurationSec}s, size={res.OutputSizeMB} MB");
        Assert.True(File.Exists(outPath));
        Assert.Equal(1280, res.Video.Width);
        Assert.Equal(720, res.Video.Height);
        Assert.InRange(res.DurationSec, 3.0, 4.0);

        var probe = new FfprobeService();
        var outInfo = await probe.ProbeAsync(outPath);
        Assert.Single(outInfo.AudioTracks);
    }
}
