using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class FormatAndCodecTests : IClassFixture<SyntheticMediaFixture>
{
    private readonly SyntheticMediaFixture _fixture;

    public FormatAndCodecTests(SyntheticMediaFixture fixture) => _fixture = fixture;

    private static VideoInfo MakeVideo(
        int width = 1920,
        int height = 1080,
        int audioCount = 2,
        bool isHdr = false,
        int rotation = 0)
    {
        var tracks = Enumerable.Range(0, audioCount)
            .Select(i => new AudioTrackInfo(i, i + 1, "aac", 2, "stereo", 48000, 192, $"Track {i + 1}", "und"))
            .ToList();

        return new VideoInfo(
            @"C:\Videos\input.mp4", "input.mp4", ".mp4", "mp4", 100_000_000, 60.0, 12.0,
            new VideoStreamInfo(
                0, "hevc", "Main 10", isHdr ? "yuv420p10le" : "yuv420p",
                width, height, 60.0, 60.0,
                isHdr ? "bt2020nc" : "bt709", false,
                ColorTransfer: isHdr ? "smpte2084" : "bt709",
                ColorPrimaries: isHdr ? "bt2020" : "bt709",
                Rotation: rotation,
                BitDepth: isHdr ? 10 : 8),
            tracks);
    }

    [Fact]
    public void FormatCompatibility_DetectsIncompatiblePairsAndSuggestsFixes()
    {
        var webmH264 = FormatCompatibility.Check(OutputContainer.WebM, OutputVideoCodec.H264, OutputAudioCodec.Aac);
        Assert.False(webmH264.IsCompatible);
        Assert.Equal(OutputVideoCodec.Vp9, webmH264.SuggestedVideoCodec);
        Assert.Equal(OutputAudioCodec.Opus, webmH264.SuggestedAudioCodec);

        var mp4ProRes = FormatCompatibility.Check(OutputContainer.Mp4, OutputVideoCodec.ProRes, OutputAudioCodec.Aac);
        Assert.False(mp4ProRes.IsCompatible);

        var mkvAll = FormatCompatibility.Check(OutputContainer.Mkv, OutputVideoCodec.ProRes, OutputAudioCodec.Flac);
        Assert.True(mkvAll.IsCompatible);

        var webmVp9Opus = FormatCompatibility.Check(OutputContainer.WebM, OutputVideoCodec.Vp9, OutputAudioCodec.Opus);
        Assert.True(webmVp9Opus.IsCompatible);
    }

    [Theory]
    [InlineData(ResolutionPreset.Vertical1080x1920, ResizeFitMode.Pad, "pad=1080:1920")]
    [InlineData(ResolutionPreset.Square1080, ResizeFitMode.Crop, "crop=1080:1080")]
    [InlineData(ResolutionPreset.Hd720p, ResizeFitMode.Stretch, "scale=1280:720:flags=lanczos")]
    [InlineData(ResolutionPreset.Fhd1080p, ResizeFitMode.Fit, "force_original_aspect_ratio=decrease")]
    public void ExportBuilder_AppliesResolutionPresetsAndFitModes(ResolutionPreset preset, ResizeFitMode fit, string expectedFilter)
    {
        var video = MakeVideo(2560, 1440);
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\out.mp4",
            StartSec = 0,
            EndSec = 10,
            OptimizeSize = true,
            ResolutionPreset = preset,
            FitMode = fit,
            TargetFps = 30
        };

        var built = ExportArgumentBuilder.Build(video, opts, capabilities: HardwareCapabilities.CpuFallback());
        Assert.Contains(built.Arguments, a => a.Contains(expectedFilter, StringComparison.Ordinal));
        Assert.Contains("-r", built.Arguments);
        Assert.Contains("30", built.Arguments);
    }

    [Fact]
    public void ExportBuilder_HybridCopyVideoMixAudio_CopiesVideoAndMixesAudio()
    {
        var video = MakeVideo(audioCount: 2);
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\hybrid.mp4",
            StartSec = 5,
            EndSec = 25,
            VideoCodec = OutputVideoCodec.HybridCopyVideoMixAudio,
            AudioCodec = OutputAudioCodec.Aac,
            AudioMode = AudioExportMode.MixAll
        };

        var built = ExportArgumentBuilder.Build(video, opts);
        Assert.Equal(VideoPipelineMode.HybridCopy, built.PipelineMode);
        Assert.Contains("-c:v", built.Arguments);
        Assert.Contains("copy", built.Arguments);
        Assert.Contains("-filter_complex", built.Arguments);
        Assert.Contains(built.Arguments, a => a.Contains("amix=inputs=2", StringComparison.Ordinal));
        Assert.Contains("aac", built.Arguments);
    }

    [Fact]
    public void ExportBuilder_GifAndWebMAndProRes_BuildValidCommands()
    {
        var video = MakeVideo();

        // GIF
        var gif = ExportArgumentBuilder.Build(video, new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.gif",
            StartSec = 0,
            EndSec = 3,
            Container = OutputContainer.Gif,
            TargetFps = 15
        });
        Assert.Equal(VideoPipelineMode.GifPalette, gif.PipelineMode);
        Assert.Contains("-an", gif.Arguments);
        Assert.Contains(gif.Arguments, a => a.Contains("palettegen", StringComparison.Ordinal));

        // WebM VP9 + Opus
        var webm = ExportArgumentBuilder.Build(video, new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.webm",
            StartSec = 0,
            EndSec = 5,
            Container = OutputContainer.WebM,
            VideoCodec = OutputVideoCodec.Vp9,
            AudioCodec = OutputAudioCodec.Opus
        });
        Assert.Contains("libvpx-vp9", webm.Arguments);
        Assert.Contains("libopus", webm.Arguments);
        Assert.DoesNotContain("+faststart", webm.Arguments);

        // MOV ProRes + FLAC
        var mov = ExportArgumentBuilder.Build(video, new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.mov",
            StartSec = 0,
            EndSec = 5,
            Container = OutputContainer.Mov,
            VideoCodec = OutputVideoCodec.ProRes,
            AudioCodec = OutputAudioCodec.Flac
        });
        Assert.Contains("prores_ks", mov.Arguments);
        Assert.Contains("flac", mov.Arguments);
        Assert.Contains("yuv422p10le", mov.Arguments);
    }

    [Fact]
    public void ExportBuilder_HdrAndOddDimensions_HandledSafely()
    {
        // HDR preserve 10-bit with HEVC
        var hdr = MakeVideo(isHdr: true);
        var preserved = ExportArgumentBuilder.Build(hdr, new ExportOptions
        {
            InputPath = hdr.FilePath,
            OutputPath = @"C:\Out\hdr.mkv",
            StartSec = 0,
            EndSec = 5,
            Container = OutputContainer.Mkv,
            VideoCodec = OutputVideoCodec.Hevc,
            HdrMode = HdrHandlingMode.Preserve10Bit
        }, capabilities: HardwareCapabilities.CpuFallback());
        Assert.Contains("yuv420p10le", preserved.Arguments);
        Assert.Contains("-color_trc", preserved.Arguments);

        // HDR tonemap to SDR with H.264
        var tonemapped = ExportArgumentBuilder.Build(hdr, new ExportOptions
        {
            InputPath = hdr.FilePath,
            OutputPath = @"C:\Out\sdr.mp4",
            StartSec = 0,
            EndSec = 5,
            VideoCodec = OutputVideoCodec.H264,
            HdrMode = HdrHandlingMode.TonemapToSdr
        }, capabilities: HardwareCapabilities.CpuFallback());
        Assert.Contains(tonemapped.Arguments, a => a.Contains("tonemap=tonemap=hable", StringComparison.Ordinal));

        // Odd dimensions get even-rounding filter
        var odd = MakeVideo(width: 641, height: 361);
        var oddCmd = ExportArgumentBuilder.Build(odd, new ExportOptions
        {
            InputPath = odd.FilePath,
            OutputPath = @"C:\Out\even.mp4",
            StartSec = 0,
            EndSec = 5
        }, capabilities: HardwareCapabilities.CpuFallback());
        Assert.Contains(oddCmd.Arguments, a => a.Contains("trunc(iw/2)*2:trunc(ih/2)*2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Integration_Export_Gif_Mkv_HybridCopy_And_VerticalPad_Succeed()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        var exporter = new VideoExporter(probe);

        // 1. Hybrid Copy Video + Mix Audio (MP4)
        var hybridOut = Path.Combine(_fixture.TempRoot, $"hybrid_{Guid.NewGuid():N}.mp4");
        var hybridRes = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = hybridOut,
            StartSec = 0.5,
            EndSec = 2.5,
            VideoCodec = OutputVideoCodec.HybridCopyVideoMixAudio,
            AudioCodec = OutputAudioCodec.Aac,
            AudioMode = AudioExportMode.MixAll
        });
        Assert.True(File.Exists(hybridOut));
        var probedHybrid = await probe.ProbeAsync(hybridOut);
        Assert.Single(probedHybrid.AudioTracks);

        // 2. GIF export
        var gifOut = Path.Combine(_fixture.TempRoot, $"anim_{Guid.NewGuid():N}.gif");
        var gifRes = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = gifOut,
            StartSec = 0,
            EndSec = 1.5,
            Container = OutputContainer.Gif,
            ResolutionPreset = ResolutionPreset.Custom,
            CustomWidth = 320,
            CustomHeight = 180,
            TargetFps = 10
        });
        Assert.True(File.Exists(gifOut));
        Assert.True(gifRes.OutputSizeMB > 0);

        // 3. Vertical 720x1280 Pad MKV with Opus
        var mkvOut = Path.Combine(_fixture.TempRoot, $"vert_{Guid.NewGuid():N}.mkv");
        var mkvRes = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = mkvOut,
            StartSec = 0,
            EndSec = 1.5,
            Container = OutputContainer.Mkv,
            VideoCodec = OutputVideoCodec.H264,
            AudioCodec = OutputAudioCodec.Opus,
            ResolutionPreset = ResolutionPreset.Vertical720x1280,
            FitMode = ResizeFitMode.Pad,
            TargetFps = 24,
            PreferHardwareEncoding = false
        });
        Assert.True(File.Exists(mkvOut));
        Assert.Equal(720, mkvRes.Video.Width);
        Assert.Equal(1280, mkvRes.Video.Height);
    }
}
