using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class BlurTests : IClassFixture<SyntheticMediaFixture>
{
    private readonly SyntheticMediaFixture _media;
    public BlurTests(SyntheticMediaFixture media) => _media = media;

    private static readonly VideoInfo Source = new("input.mp4", "input.mp4", ".mp4", "mp4", 1000000, 10, 4,
        new VideoStreamInfo(0, "h264", "High", "yuv420p", 1280, 720, 30, 30, "bt709", false), []);

    [Fact]
    public void EffectsAreRelativeToSeekAndRunBeforeResize()
    {
        BlurRegion[] masks = [new(0, 1), new(1, 4.5), new(4, 6, .25, .25, .5, .5), new(8, 9)];
        var options = new ExportOptions
        {
            InputPath = Source.FilePath, OutputPath = "out.mp4", StartSec = 3, EndSec = 8,
            OptimizeSize = false, UseStreamCopy = true, BlurRegions = masks,
            ResolutionPreset = ResolutionPreset.Sd480p
        };
        var cmd = ExportArgumentBuilder.Build(Source, options.WithOutputPath("retry.mp4", 900), VideoPipelineMode.CudaFull);
        Assert.True(cmd.PipelineMode is VideoPipelineMode.CpuDecodeHardware or VideoPipelineMode.CpuSoftware);
        var graph = cmd.Arguments[cmd.Arguments.ToList().IndexOf("-vf") + 1];
        Assert.Contains("gte(t,0)*lt(t,1.5)", graph);
        Assert.Contains("gte(t,1)*lt(t,3)", graph);
        Assert.Equal(2, graph.Split("gblur=").Length - 1);
        Assert.True(graph.IndexOf("crop=640:360:320:180", StringComparison.Ordinal) < graph.IndexOf("scale=", StringComparison.Ordinal));
        Assert.Contains("crop=640:360:320:180", graph);
    }

    [Theory]
    [InlineData(OutputVideoCodec.StreamCopy)]
    [InlineData(OutputVideoCodec.HybridCopyVideoMixAudio)]
    public void ExplicitCopyCannotBypassRedaction(OutputVideoCodec codec)
    {
        Assert.Throws<InvalidOperationException>(() => ExportArgumentBuilder.Build(Source, new ExportOptions
        {
            InputPath = Source.FilePath, OutputPath = "out.mp4", EndSec = 10,
            VideoCodec = codec, BlurRegions = [new(1, 2, Opaque: true)]
        }));
    }

    [Fact]
    public void RejectsInvalidInputAndRoundsOutward()
    {
        Assert.Throws<ArgumentException>(() => BlurFilter.Build([new(0, 1, double.NaN)], Source.Video, 0, 5));
        Assert.Throws<ArgumentException>(() => BlurFilter.Build([new(1, 1)], Source.Video, 0, 5));
        Assert.Contains("crop=2:2:1278:718", BlurFilter.Build([new(0, 1, .999, .999, .001, .001)], Source.Video, 0, 5));
        Assert.Empty(BlurFilter.Build([new(0, 1), new(2, 3)], Source.Video, 1, 2));
    }

    [Fact]
    public void MergeKeepsEachMaskInItsOwnSourceTime()
    {
        MergeClipItem Item(double start) => new()
        {
            FilePath = Source.FilePath, StartSec = start, EndSec = start + 2,
            BlurRegions = [new(.5, 6, .2, .2, .4, .4)]
        };
        var a = Item(0);
        var b = Item(5);
        var options = new MergeOptions { Clips = [a, b], OutputPath = "out.mp4" };
        var cmd = ComposeArgumentBuilder.BuildMergeCommand([(a, Source), (b, Source)], options);
        var graph = string.Join(" ", cmd.Arguments);
        Assert.Contains("merge0_0base", graph);
        Assert.Contains("merge1_0base", graph);
        Assert.Contains("gte(t,0)*lt(t,1)", graph);
        Assert.Contains("gte(t,0.5)*lt(t,6)", graph);
        var whole = new MergeClipItem { FilePath = Source.FilePath, BlurRegions = [new(1, 2)] };
        Assert.False(ComposeArgumentBuilder.CanUseFastConcat([(whole, Source), (whole, Source)], options));
    }

    [Fact]
    public async Task ActualExportMasksOnlyTheSelectedPixelsAndFrames()
    {
        if (!_media.HasFfmpeg) return;
        var tools = FfmpegLocator.RequireFfmpeg();
        var info = await new FfprobeService().ProbeAsync(_media.BarcodedSourcePath);
        var file = Path.Combine(_media.TempRoot, "masked.mp4");
        var masks = new BlurRegion[]
        {
            new(1.5, 2, 0, 0, .5, 1, Opaque: true),
            new(2, 2.5, 0, 0, .5, 1, Strength: 100),
            new(2.5, 3, Strength: 100)
        };
        var options = new ExportOptions
        {
            InputPath = info.FilePath, OutputPath = file, StartSec = 1, EndSec = 3.5,
            BlurRegions = masks, PreferHardwareEncoding = false, OptimizeSize = false
        };
        var cmd = ExportArgumentBuilder.Build(info, options);
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, ["-v", "error", .. cmd.Arguments]);
        var raw = Path.Combine(_media.TempRoot, "frames.y");
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, ["-v", "error", "-i", file, "-an", "-vf", "extractplanes=y", "-f", "rawvideo", raw]);
        var bytes = await File.ReadAllBytesAsync(raw);
        int Y(int n, int x) => bytes[256 * (144 * n + 70) + x];
        Assert.True(Y(14, 12) > 40);
        Assert.InRange(Y(15, 12), 10, 22);
        Assert.InRange(Y(29, 100), 10, 22);
        Assert.True(Y(29, 160) > 40);
        Assert.True(Y(30, 12) > 40);
        // Original frame 65 has a hard boundary at x=32, and another at x=192.
        Assert.InRange(Math.Abs(Y(35, 29) - Y(35, 34)), 0, 55);
        Assert.True(Math.Abs(Y(35, 189) - Y(35, 194)) > 95);
        Assert.InRange(Math.Abs(Y(50, 189) - Y(50, 194)), 0, 55);
        Assert.True(Math.Abs(Y(60, 189) - Y(60, 194)) > 95);
        var png = await BlurPreview.ReadFrameAsync(info, 1.65, masks, CancellationToken.None);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, png[..4]);
    }

    [Fact]
    public async Task RenderMergeAndPipWithIndependentLocalFilters()
    {
        if (!_media.HasFfmpeg) return;
        var info = await new FfprobeService().ProbeAsync(_media.SilentClipPath);
        var tools = FfmpegLocator.RequireFfmpeg();
        BlurRegion[] regions = [new(.25, 2.5, .2, .1, .6, .5), new(.4, 2, .5, .2, .2, .1, Opaque: true)];
        var a = new MergeClipItem { FilePath = info.FilePath, EndSec = .8, BlurRegions = regions };
        var b = new MergeClipItem { FilePath = info.FilePath, StartSec = 1.5, EndSec = 2.7, BlurRegions = regions };
        var merge = new MergeOptions { Clips = [a, b], OutputPath = Path.Combine(_media.TempRoot, "merge-blur.mp4") };
        var merged = ComposeArgumentBuilder.BuildMergeCommand([(a, info), (b, info)], merge, forceSoftwareEncoder: true);
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, ["-v", "error", .. merged.Arguments]);
        var probe = new FfprobeService();
        Assert.InRange((await probe.ProbeAsync(merge.OutputPath)).DurationSec, 1.95, 2.05);

        var overlay = new OverlayClipItem { FilePath = info.FilePath, SourceStartSec = .5, BlurRegions = regions };
        var pip = new PipOptions
        {
            BaseVideoPath = info.FilePath, BaseEndSec = 1, Overlays = [overlay],
            OutputPath = Path.Combine(_media.TempRoot, "pip-blur.mp4"), BlurRegions = regions
        };
        var composed = ComposeArgumentBuilder.BuildPipCommand(info, [(overlay, info)], pip, forceSoftwareEncoder: true);
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, ["-v", "error", .. composed.Arguments]);
        Assert.InRange((await probe.ProbeAsync(pip.OutputPath)).DurationSec, .95, 1.05);
    }

    [Fact]
    public async Task OverlappingRegionsRenderWithAudioMixAndGif()
    {
        if (!_media.HasFfmpeg) return;
        var info = await new FfprobeService().ProbeAsync(_media.MultiTrackClipPath);
        foreach (var container in new[] { OutputContainer.Mp4, OutputContainer.Gif })
        {
            var options = new ExportOptions
            {
                InputPath = info.FilePath, OutputPath = Path.Combine(_media.TempRoot, $"blur.{container}"),
                StartSec = .5, EndSec = 1.25, PreferHardwareEncoding = false, Container = container,
                BlurRegions = [new(.4, 1, .2, .2, .5, .5), new(.7, 1.2, .4, .4, .6, .6), new(.6, 1.1, Opaque: true)]
            };
            var cmd = ExportArgumentBuilder.Build(info, options);
            SyntheticMediaFixture.RunFfmpeg(FfmpegLocator.RequireFfmpeg().Ffmpeg, ["-v", "error", .. cmd.Arguments]);
            Assert.True(new FileInfo(options.OutputPath).Length > 100);
        }
    }

    [Fact]
    public void BuildAtTimestamp_IncludesOnlyHalfOpenActiveRegionsWithoutTimeExpressions()
    {
        BlurRegion[] regions =
        [
            new(1.0, 2.0, 0.1, 0.1, 0.3, 0.3),
            new(2.0, 4.0, 0.5, 0.5, 0.4, 0.4, Opaque: true)
        ];

        Assert.Empty(BlurFilter.BuildAtTimestamp(regions, Source.Video, 0.999));

        var atStart = BlurFilter.BuildAtTimestamp(regions, Source.Video, 1.0);
        Assert.Contains("gblur=", atStart);
        Assert.DoesNotContain("enable=", atStart);
        Assert.DoesNotContain("drawbox=", atStart);

        // At 2.0s, region 0 [1..2) has ended and region 1 [2..4) has started
        var atBoundary = BlurFilter.BuildAtTimestamp(regions, Source.Video, 2.0);
        Assert.Contains("drawbox=", atBoundary);
        Assert.DoesNotContain("gblur=", atBoundary);
        Assert.DoesNotContain("enable=", atBoundary);

        Assert.Empty(BlurFilter.BuildAtTimestamp(regions, Source.Video, 4.0));
    }

    [Theory]
    [InlineData(90, 0.0, 0.5, 0.5, 0.5)]   // Display rotation +90 (CCW): coded TL moves to upright BL
    [InlineData(-90, 0.5, 0.0, 0.5, 0.5)]  // Display rotation -90 (CW, 270): coded TL moves to upright TR
    [InlineData(180, 0.5, 0.5, 0.5, 0.5)]  // Display rotation 180: coded TL moves to upright BR
    public async Task RotatedVideos_AlignUprightMaskInExportPreviewAndPlayerLavfi(
        int displayRotationArg,
        double uprightX,
        double uprightY,
        double uprightW,
        double uprightH)
    {
        if (!_media.HasFfmpeg) return;
        var tools = FfmpegLocator.RequireFfmpeg();
        var probe = new FfprobeService();

        var codedBase = Path.Combine(_media.TempRoot, $"rot_base_{Guid.NewGuid():N}.mp4");
        var rotatedIn = Path.Combine(_media.TempRoot, $"rot_{displayRotationArg}_{Guid.NewGuid():N}.mp4");

        // Coded 200x100 with bright white top-left quadrant (X<100, Y<50 => Y_luma=235) and dark elsewhere (Y_luma=40)
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, [
            "-hide_banner", "-y", "-v", "error",
            "-f", "lavfi", "-i", "nullsrc=s=200x100:r=10:d=1,geq=lum='if(lt(X,100)*lt(Y,50),235,40)':cb=128:cr=128",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", codedBase
        ]);
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, [
            "-hide_banner", "-y", "-v", "error",
            "-display_rotation:v:0", displayRotationArg.ToString(),
            "-i", codedBase, "-c", "copy", rotatedIn
        ]);

        var info = await probe.ProbeAsync(rotatedIn);
        var mask = new BlurRegion(0, 1.0, uprightX, uprightY, uprightW, uprightH, Opaque: true);

        // 1. Verify FFmpeg export (autorotated before export filter chain) redacts the bright upright quadrant
        var exportedPath = Path.Combine(_media.TempRoot, $"rot_exp_{displayRotationArg}_{Guid.NewGuid():N}.mp4");
        var exportCmd = ExportArgumentBuilder.Build(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = exportedPath,
            StartSec = 0,
            EndSec = 1.0,
            BlurRegions = [mask],
            PreferHardwareEncoding = false,
            OptimizeSize = false,
            UseStreamCopy = false
        });
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, ["-v", "error", .. exportCmd.Arguments]);

        var expRaw = Path.Combine(_media.TempRoot, $"rot_exp_{displayRotationArg}.gray");
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, ["-v", "error", "-i", exportedPath, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", expRaw]);
        var expPixels = await File.ReadAllBytesAsync(expRaw);
        Assert.All(expPixels, px => Assert.True(px < 80, $"Expected bright quadrant to be masked black in export, found luma={px}"));

        // 2. Verify BlurFilter.ForPlayer on unrotated coded frames (simulating libmpv lavfi before display rotation)
        var playerGraph = BlurFilter.ForPlayer([mask], info);
        var playerRaw = Path.Combine(_media.TempRoot, $"rot_mpv_{displayRotationArg}.gray");
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, [
            "-v", "error", "-noautorotate", "-i", rotatedIn,
            "-vf", playerGraph, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", playerRaw
        ]);
        var mpvPixels = await File.ReadAllBytesAsync(playerRaw);
        Assert.All(mpvPixels, px => Assert.True(px < 80, $"Expected bright quadrant to be masked black in player lavfi, found luma={px}"));

        // 3. Verify BlurPreview single-frame PNG extraction on rotated clip
        var png = await BlurPreview.ReadFrameAsync(info, 0.2, [mask], CancellationToken.None);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, png[..4]);
    }

    [Fact]
    public async Task Hdr10PartialMetadata_WithBlur_TonemapsToSdrAndPreserves10BitWithoutCrash()
    {
        if (!_media.HasFfmpeg) return;
        var tools = FfmpegLocator.RequireFfmpeg();
        var probe = new FfprobeService();

        // Stream tagged bt2020/smpte2084 with unknown colorspace matrix (triggers zscale code 3074 unless setparams normalizes it)
        var hdrIn = Path.Combine(_media.TempRoot, $"hdr_partial_{Guid.NewGuid():N}.mkv");
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, [
            "-hide_banner", "-y", "-v", "error",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=1,format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=unknown",
            "-c:v", "libx265", hdrIn
        ]);

        var hdrInfo = await probe.ProbeAsync(hdrIn);
        Assert.True(hdrInfo.Video.IsHdr);
        Assert.True(hdrInfo.Video.Is10Bit);

        BlurRegion[] regions =
        [
            new(0.0, 1.0, 0.1, 0.1, 0.5, 0.5, Strength: 40),
            new(0.2, 0.8, 0.6, 0.6, 0.3, 0.3, Opaque: true)
        ];

        // 1. Default H.264 MP4 SDR tonemap + Blur
        var sdrOut = Path.Combine(_media.TempRoot, $"hdr_to_sdr_blur_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var sdrRes = await exporter.ExportAsync(hdrInfo, new ExportOptions
        {
            InputPath = hdrInfo.FilePath,
            OutputPath = sdrOut,
            StartSec = 0,
            EndSec = 1.0,
            BlurRegions = regions,
            VideoCodec = OutputVideoCodec.H264,
            HdrMode = HdrHandlingMode.TonemapToSdr,
            PreferHardwareEncoding = false
        });
        Assert.True(File.Exists(sdrRes.OutputPath));
        Assert.Equal("yuv420p", sdrRes.Video.PixFmt);

        // 2. 10-bit HEVC MKV Preserve10Bit + Blur
        var hdr10Out = Path.Combine(_media.TempRoot, $"hdr_preserve10_blur_{Guid.NewGuid():N}.mkv");
        var hdr10Res = await exporter.ExportAsync(hdrInfo, new ExportOptions
        {
            InputPath = hdrInfo.FilePath,
            OutputPath = hdr10Out,
            StartSec = 0,
            EndSec = 1.0,
            BlurRegions = regions,
            Container = OutputContainer.Mkv,
            VideoCodec = OutputVideoCodec.Hevc,
            HdrMode = HdrHandlingMode.Preserve10Bit,
            PreferHardwareEncoding = false
        });
        Assert.True(File.Exists(hdr10Res.OutputPath));
        Assert.True(hdr10Res.Video.Is10Bit);

        // 3. Still preview on 10-bit HDR clip
        var previewPng = await BlurPreview.ReadFrameAsync(hdrInfo, 0.3, regions, CancellationToken.None);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, previewPng[..4]);
    }

    [Fact]
    public async Task MiddleCutMultiSegment_WithBlurRegion_MasksExactKeptSegmentFrames()
    {
        if (!_media.HasFfmpeg) return;
        var tools = FfmpegLocator.RequireFfmpeg();
        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_media.BarcodedSourcePath);

        // Keep [0.5..1.5] (30 frames) and [2.5..3.5] (30 frames), with opaque mask on left half during [2.8..3.3]
        var outPath = Path.Combine(_media.TempRoot, $"midcut_blur_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var res = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = outPath,
            StartSec = 0.5,
            EndSec = 3.5,
            KeptSegments = [new(0.5, 1.5), new(2.5, 3.5)],
            BlurRegions = [new(2.8, 3.3, 0, 0, 0.5, 1.0, Opaque: true)],
            PreferHardwareEncoding = false,
            OptimizeSize = false,
            UseStreamCopy = false
        });

        var raw = Path.Combine(_media.TempRoot, $"midcut_blur_{Guid.NewGuid():N}.y");
        SyntheticMediaFixture.RunFfmpeg(tools.Ffmpeg, ["-v", "error", "-i", res.OutputPath, "-an", "-vf", "extractplanes=y", "-f", "rawvideo", raw]);
        var bytes = await File.ReadAllBytesAsync(raw);
        int Y(int n, int x) => bytes[256 * (144 * n + 70) + x];

        // Segment 0 (frames 0..29): unmasked
        Assert.True(Y(10, 12) > 40);
        // Segment 1 starts at frame 30 (=2.5s). Mask [2.8..3.3] corresponds to frames 39..53!
        Assert.True(Y(35, 12) > 40);
        Assert.InRange(Y(42, 12), 10, 22);  // Left half masked black
        Assert.True(Y(42, 180) > 40);       // Right half untouched
        Assert.True(Y(56, 12) > 40);        // After 3.3s unmasked again
    }

    [Theory]
    [InlineData(-0.1, 1.0, 0, 0, 1, 1, 36)]
    [InlineData(2.0, 1.0, 0, 0, 1, 1, 36)]
    [InlineData(0.0, double.PositiveInfinity, 0, 0, 1, 1, 36)]
    [InlineData(0.0, 1.0, -0.01, 0, 0.5, 0.5, 36)]
    [InlineData(0.0, 1.0, 0.6, 0, 0.5, 0.5, 36)]
    [InlineData(0.0, 1.0, 0, 0.7, 0.5, 0.4, 36)]
    [InlineData(0.0, 1.0, 0, 0, 0, 0.5, 36)]
    [InlineData(0.0, 1.0, 0, 0, 0.5, 0.5, 0)]
    [InlineData(0.0, 1.0, 0, 0, 0.5, 0.5, 101)]
    public void BlurRegion_Validate_RejectsAllOutOfBoundsParameters(
        double start, double end, double x, double y, double w, double h, int strength)
    {
        var region = new BlurRegion(start, end, x, y, w, h, strength);
        Assert.Throws<ArgumentException>(() => region.Validate());
    }
}
