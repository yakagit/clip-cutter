using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace ClipCutter.Tests;

public sealed class HardwareCapabilitiesTests
{
    private readonly ITestOutputHelper _output;

    public HardwareCapabilitiesTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ParseEncodersOutput_ParsesAllVendorEncoders()
    {
        const string sample = """
         Encoders:
         V..... = Video
         ------
         V....D libx264              libx264 H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10
         V....D h264_nvenc           NVIDIA NVENC H.264 encoder
         V....D hevc_amf             AMD AMF HEVC encoder
         V....D av1_qsv              AV1 (Intel Quick Sync Video acceleration)
         V....D libsvtav1            SVT-AV1(Scalable Video Technology for AV1) encoder
         A....D aac                  AAC (Advanced Audio Coding)
        """;

        var parsed = HardwareCapabilitiesService.ParseEncodersOutput(sample);
        Assert.Contains("libx264", parsed);
        Assert.Contains("h264_nvenc", parsed);
        Assert.Contains("hevc_amf", parsed);
        Assert.Contains("av1_qsv", parsed);
        Assert.Contains("libsvtav1", parsed);
        Assert.Contains("aac", parsed);
    }

    [Fact]
    public void ResolveBestEncoder_SelectsAmdQsvAndCpuGracefully()
    {
        // AMD-only machine
        var amdCaps = HardwareCapabilitiesService.BuildCapabilities(
            availableEncoders: new HashSet<string> { "h264_amf", "hevc_amf", "libx264", "libx265", "libsvtav1" },
            verifiedEncoders: new HashSet<string> { "h264_amf", "hevc_amf", "libx264", "libx265", "libsvtav1" },
            supportsCudaPipeline: false);

        Assert.Equal(GpuVendor.Amd, amdCaps.PreferredVendor);
        Assert.Equal("h264_amf", amdCaps.ResolveBestEncoder(VideoCodecFamily.H264).EncoderName);
        Assert.Equal("hevc_amf", amdCaps.ResolveBestEncoder(VideoCodecFamily.Hevc).EncoderName);
        Assert.Equal("libsvtav1", amdCaps.ResolveBestEncoder(VideoCodecFamily.Av1).EncoderName); // no av1_amf -> CPU SVT-AV1

        // Intel QSV-only machine
        var qsvCaps = HardwareCapabilitiesService.BuildCapabilities(
            availableEncoders: new HashSet<string> { "h264_qsv", "hevc_qsv", "av1_qsv", "libx264" },
            verifiedEncoders: new HashSet<string> { "h264_qsv", "hevc_qsv", "av1_qsv", "libx264" },
            supportsCudaPipeline: false);

        Assert.Equal(GpuVendor.Intel, qsvCaps.PreferredVendor);
        Assert.Equal("av1_qsv", qsvCaps.ResolveBestEncoder(VideoCodecFamily.Av1).EncoderName);

        // CPU-only machine
        var cpuCaps = HardwareCapabilities.CpuFallback();
        Assert.Equal(GpuVendor.CpuOnly, cpuCaps.PreferredVendor);
        Assert.Equal("libx264", cpuCaps.ResolveBestEncoder(VideoCodecFamily.H264).EncoderName);
        Assert.Equal("libx265", cpuCaps.ResolveBestEncoder(VideoCodecFamily.Hevc).EncoderName);
    }

    [Fact]
    public void ExportArgumentBuilder_UsesAmdOrQsvOrCpuBasedOnCapabilities()
    {
        var video = new VideoInfo(
            @"C:\Videos\clip.mp4", "clip.mp4", ".mp4", "mp4", 50_000_000, 60, 6.5,
            new VideoStreamInfo(0, "h264", "High", "yuv420p", 1920, 1080, 60, 60, "bt709", false),
            [new AudioTrackInfo(0, 1, "aac", 2, "stereo", 48000, 192, "", "und")]);

        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.mp4",
            StartSec = 0,
            EndSec = 30,
            OptimizeSize = true,
            Preset = ExportPreset.Balanced
        };

        var amdCaps = HardwareCapabilitiesService.BuildCapabilities(
            new HashSet<string> { "h264_amf", "libx264" },
            new HashSet<string> { "h264_amf", "libx264" },
            supportsCudaPipeline: false);
        var amdCmd = ExportArgumentBuilder.Build(video, opts, capabilities: amdCaps);
        Assert.Equal(VideoPipelineMode.CpuDecodeHardware, amdCmd.PipelineMode);
        Assert.Equal("h264_amf", amdCmd.VideoEncoder);
        Assert.Contains("h264_amf", amdCmd.Arguments);
        Assert.DoesNotContain("cuda", amdCmd.Arguments);

        var cpuCmd = ExportArgumentBuilder.Build(video, opts, capabilities: HardwareCapabilities.CpuFallback());
        Assert.Equal(VideoPipelineMode.CpuSoftware, cpuCmd.PipelineMode);
        Assert.Equal("libx264", cpuCmd.VideoEncoder);
        Assert.Contains("libx264", cpuCmd.Arguments);
    }

    [Fact]
    public async Task DetectAsync_RunsLiveSmokeTestOnCurrentMachine()
    {
        var tools = FfmpegLocator.Locate();
        if (!tools.HasFfmpeg) return;

        var svc = new HardwareCapabilitiesService();
        var caps = await svc.DetectAsync(forceRefresh: true);
        _output.WriteLine($"Live machine capabilities: {caps.SummaryText} | CUDA={caps.SupportsCudaPipeline} | Verified={string.Join(", ", caps.VerifiedEncoders)}");

        Assert.NotNull(caps);
        Assert.NotEmpty(caps.SummaryText);
        Assert.Contains("libx264", caps.VerifiedEncoders);
    }
}
