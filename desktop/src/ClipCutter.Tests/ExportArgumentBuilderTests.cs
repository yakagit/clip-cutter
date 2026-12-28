using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class ExportArgumentBuilderTests
{
    private static HardwareCapabilities MakeNvidiaCapabilities() => new(
        PreferredVendor: GpuVendor.Nvidia,
        SupportsCudaPipeline: true,
        AvailableEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264_nvenc", "hevc_nvenc", "av1_nvenc", "libx264", "libx265" },
        VerifiedEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264_nvenc", "hevc_nvenc", "av1_nvenc", "libx264", "libx265" },
        SummaryText: "NVIDIA NVENC (test)");

    private static VideoInfo MakeSampleVideo(int audioCount = 2)
    {
        var tracks = Enumerable.Range(0, audioCount)
            .Select(i => new AudioTrackInfo(i, i + 1, "aac", 2, "stereo", 48000, 192, $"Track {i + 1}", "und"))
            .ToList();

        return new VideoInfo(
            FilePath: @"C:\Videos\sample.mp4",
            FileName: "sample.mp4",
            Extension: ".mp4",
            FormatName: "mov,mp4",
            SizeBytes: 550L * 1024 * 1024,
            DurationSec: 240.0,
            BitrateMbps: 19.2,
            Video: new VideoStreamInfo(0, "h264", "High", "yuv420p", 2560, 1440, 60.0, 60.0, "bt709", false),
            AudioTracks: tracks);
    }

    [Fact]
    public void Build_StreamCopy_UsesCopyAndAvoidNegativeTs()
    {
        var video = MakeSampleVideo();
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.mp4",
            StartSec = 205,
            EndSec = 240,
            OptimizeSize = false,
            UseStreamCopy = true,
            AudioMode = AudioExportMode.MixAll
        };

        var built = ExportArgumentBuilder.Build(video, opts);
        Assert.Equal(VideoPipelineMode.StreamCopy, built.PipelineMode);
        Assert.Contains("-c", built.Arguments);
        Assert.Contains("copy", built.Arguments);
        Assert.Contains("-avoid_negative_ts", built.Arguments);
        Assert.DoesNotContain("-filter_complex", built.Arguments);
        Assert.DoesNotContain("-t", built.Arguments); // EndSec == DurationSec
    }

    [Fact]
    public void Build_BalancedCuda_UsesFullGpuPipelineAndMixesAudio()
    {
        var video = MakeSampleVideo(audioCount: 2);
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.mp4",
            StartSec = 60,
            EndSec = 95,
            OptimizeSize = true,
            Preset = ExportPreset.Balanced,
            AudioMode = AudioExportMode.MixAll
        };

        var built = ExportArgumentBuilder.Build(video, opts, capabilities: MakeNvidiaCapabilities());
        Assert.Equal(VideoPipelineMode.CudaFull, built.PipelineMode);
        Assert.Contains("-hwaccel", built.Arguments);
        Assert.Contains("cuda", built.Arguments);
        Assert.Contains("-hwaccel_output_format", built.Arguments);
        Assert.Contains("h264_nvenc", built.Arguments);
        Assert.Contains("-filter_complex", built.Arguments);
        Assert.DoesNotContain("-pix_fmt", built.Arguments); // CUDA surface stays on GPU
    }

    [Fact]
    public void Build_Compact1080pCuda_UsesScaleCuda()
    {
        var video = MakeSampleVideo(audioCount: 1);
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.mp4",
            StartSec = 0,
            EndSec = 240,
            OptimizeSize = true,
            Preset = ExportPreset.Compact1080p
        };

        var built = ExportArgumentBuilder.Build(video, opts, capabilities: MakeNvidiaCapabilities());
        Assert.Equal(VideoPipelineMode.CudaFull, built.PipelineMode);
        Assert.Equal(1080, built.TargetHeight);
        Assert.Contains(built.Arguments, a => a.StartsWith("scale_cuda=-2:1080", StringComparison.Ordinal));
        Assert.DoesNotContain("-ss", built.Arguments); // Full file optimization
        Assert.DoesNotContain("-t", built.Arguments);
    }

    [Fact]
    public void Build_TargetSize10MB_ComputesBitrateAndAutoDownscales()
    {
        var video = MakeSampleVideo(audioCount: 1);
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\discord.mp4",
            StartSec = 200,
            EndSec = 240, // 40s clip -> ~1904 kbps total -> should auto-downscale to 1080p
            OptimizeSize = true,
            TargetSizeMB = 10
        };

        var built = ExportArgumentBuilder.Build(video, opts);
        Assert.Equal(1080, built.TargetHeight);
        Assert.InRange(built.EstimatedVideoKbps, 1400, 2100);
        Assert.Contains("-b:v", built.Arguments);
        Assert.Contains($"{built.EstimatedVideoKbps}k", built.Arguments);
    }

    [Fact]
    public void Build_MuteAudio_UsesAnFlag()
    {
        var video = MakeSampleVideo(audioCount: 2);
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\muted.mp4",
            StartSec = 10,
            EndSec = 20,
            OptimizeSize = true,
            AudioMode = AudioExportMode.Mute
        };

        var built = ExportArgumentBuilder.Build(video, opts);
        Assert.Contains("-an", built.Arguments);
        Assert.DoesNotContain("-c:a", built.Arguments);
    }

    [Fact]
    public void SizeEstimator_EstimatesReductionForBalancedPreset()
    {
        var video = MakeSampleVideo();
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\clip.mp4",
            StartSec = 200,
            EndSec = 240,
            OptimizeSize = true,
            Preset = ExportPreset.Balanced
        };

        var est = SizeEstimator.Estimate(video, opts);
        Assert.True(est.RawCutMB > 80);
        Assert.True(est.EstimatedMidMB < est.RawCutMB);
        Assert.True(est.EstimatedMinMB < est.EstimatedMaxMB);
    }
}
