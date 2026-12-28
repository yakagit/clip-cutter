using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;
using Xunit;
using Xunit.Abstractions;

namespace ClipCutter.Tests;

public sealed class AuditRegressionTests : IClassFixture<SyntheticMediaFixture>
{
    private readonly SyntheticMediaFixture _fixture;
    private readonly ITestOutputHelper _output;

    public AuditRegressionTests(SyntheticMediaFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    // ==================== P0: FILE OVERWRITE SAFETY ====================

    [Fact]
    public async Task Export_NeverOverwritesCompetingFile_AndLeavesNoTempFiles()
    {
        if (!_fixture.HasFfmpeg) return;

        var dir = Path.Combine(_fixture.TempRoot, $"overwrite_guard_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var preferredOut = Path.Combine(dir, "clip.mp4");

        var sentinelBytes = Encoding.UTF8.GetBytes("DO-NOT-OVERWRITE-SENTINEL");
        await File.WriteAllBytesAsync(preferredOut, sentinelBytes);
        var expectedHash = Convert.ToHexString(SHA256.HashData(sentinelBytes));

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.BarcodedSourcePath);
        var exporter = new VideoExporter(probe);

        var res = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = preferredOut,
            StartSec = 0,
            EndSec = 1.0,
            OptimizeSize = true,
            Preset = ExportPreset.X264Cpu,
            PreferHardwareEncoding = false
        });

        // Original 25-byte sentinel file must be untouched
        var actualHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(preferredOut)));
        Assert.Equal(expectedHash, actualHash);

        // Export must have published to a new suffixed path
        Assert.NotEqual(Path.GetFullPath(preferredOut), Path.GetFullPath(res.OutputPath), StringComparer.OrdinalIgnoreCase);
        Assert.True(File.Exists(res.OutputPath));
        Assert.EndsWith("_2.mp4", res.OutputPath, StringComparison.OrdinalIgnoreCase);

        // No leftover temporary files
        Assert.Empty(Directory.GetFiles(dir, "*.clipcutter_tmp_*"));
    }

    [Fact]
    public async Task ComposeMerge_NeverOverwritesCompetingFile_AndLeavesNoTempFiles()
    {
        if (!_fixture.HasFfmpeg) return;

        var dir = Path.Combine(_fixture.TempRoot, $"compose_overwrite_guard_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var preferredOut = Path.Combine(dir, "merged.mp4");

        var sentinelBytes = Encoding.UTF8.GetBytes("COMPOSE-SENTINEL-25BYTES!");
        await File.WriteAllBytesAsync(preferredOut, sentinelBytes);
        var expectedHash = Convert.ToHexString(SHA256.HashData(sentinelBytes));

        var compose = new VideoComposeService();
        var res = await compose.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 0, EndSec = 1.0 },
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 2.0, EndSec = 3.0 }
            ],
            OutputPath = preferredOut,
            PreferHardwareEncoding = false
        });

        var actualHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(preferredOut)));
        Assert.Equal(expectedHash, actualHash);
        Assert.NotEqual(Path.GetFullPath(preferredOut), Path.GetFullPath(res.OutputPath), StringComparer.OrdinalIgnoreCase);
        Assert.True(File.Exists(res.OutputPath));
        Assert.Empty(Directory.GetFiles(dir, "*.clipcutter_tmp_*"));
    }

    // ==================== P0: EMPTY CUSTOM AUDIO SELECTION ====================

    [Fact]
    public void ResolveAudioIndices_SelectedTracksEmptyOrOutOfRange_ReturnsEmptyNeverAll()
    {
        var tracks = new List<AudioTrackInfo>
        {
            new(0, 1, "aac", 2, "stereo", 48000, 128, "Game", "und"),
            new(1, 2, "aac", 2, "stereo", 48000, 128, "Mic", "und")
        };
        var info = new VideoInfo(
            @"C:\v.mp4", "v.mp4", ".mp4", "mp4", 1_000_000, 10, 1,
            new VideoStreamInfo(0, "h264", "High", "yuv420p", 1280, 720, 30, 30, "bt709", false),
            tracks);

        var emptySelection = new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = @"C:\out.mp4",
            StartSec = 0,
            EndSec = 5,
            AudioMode = AudioExportMode.SelectedTracks,
            SelectedAudioIndices = Array.Empty<int>()
        };
        Assert.Empty(ExportArgumentBuilder.ResolveAudioIndices(info, emptySelection));

        var outOfRange = new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = @"C:\out.mp4",
            StartSec = 0,
            EndSec = 5,
            AudioMode = AudioExportMode.SelectedTracks,
            SelectedAudioIndices = [5, 9]
        };
        Assert.Empty(ExportArgumentBuilder.ResolveAudioIndices(info, outOfRange));
    }

    [Fact]
    public async Task Export_SelectedTracksEmpty_ProducesSilentOutputEvenInStreamCopy()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        Assert.Equal(2, info.AudioTracks.Count);

        var outPath = Path.Combine(_fixture.TempRoot, $"empty_sel_audio_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var res = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = outPath,
            StartSec = 0,
            EndSec = 2.0,
            OptimizeSize = false,
            UseStreamCopy = true,
            AudioMode = AudioExportMode.SelectedTracks,
            SelectedAudioIndices = Array.Empty<int>()
        });

        var outInfo = await probe.ProbeAsync(res.OutputPath);
        Assert.Empty(outInfo.AudioTracks);
    }

    // ==================== P0: EXACT TAIL TRIM (0..5.8s = 174 FRAMES) ====================

    [Fact]
    public async Task Export_TrimLast02Sec_RemovesExactLast6Frames()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.BarcodedSourcePath);
        var outPath = Path.Combine(_fixture.TempRoot, $"trim_tail_02s_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);

        var res = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = outPath,
            StartSec = 0.0,
            EndSec = 5.8,
            OptimizeSize = false,
            UseStreamCopy = false,
            PreferHardwareEncoding = false
        });

        var frames = DecodeBarcodedFrames(res.OutputPath);
        _output.WriteLine($"Trim 0..5.8s: decoded {frames.Count} frames, first={frames.FirstOrDefault()}, last={frames.LastOrDefault()}");
        Assert.Equal(174, frames.Count);
        Assert.Equal(0, frames[0]);
        Assert.Equal(173, frames[^1]);
    }

    // ==================== P0: HYBRID COPY A/V SYNC ====================

    [Fact]
    public async Task Export_HybridCopyNonKeyframeStart_AudioDoesNotLagBehindVideo()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var info = await probe.ProbeAsync(_fixture.BarcodedSourcePath);
        var outPath = Path.Combine(_fixture.TempRoot, $"hybrid_sync_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);

        var res = await exporter.ExportAsync(info, new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = outPath,
            StartSec = 1.2,
            EndSec = 6.0,
            VideoCodec = OutputVideoCodec.HybridCopyVideoMixAudio,
            AudioMode = AudioExportMode.MixAll
        });

        var outInfo = await probe.ProbeAsync(res.OutputPath);
        Assert.Single(outInfo.AudioTracks);
        var avStartDelta = Math.Abs(outInfo.AudioTracks[0].StartTimeSec - outInfo.Video.StartTimeSec);
        _output.WriteLine($"Hybrid 1.2..6.0: videoStart={outInfo.Video.StartTimeSec}s, audioStart={outInfo.AudioTracks[0].StartTimeSec}s, delta={avStartDelta:0.###}s");
        Assert.True(avStartDelta < 0.2, $"Audio lagged behind video by {avStartDelta:0.###}s in Hybrid mode");
    }

    // ==================== P0: MIDDLE CUT 0..2 + 4..6 = EXACT 120 FRAMES (59 -> 120) ====================

    [Fact]
    public async Task Merge_MiddleCut02And46_EvenWithPreferFastConcat_ProducesExact120FramesWithoutDeletedMiddle()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"middle_cut_120f_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 0.0, EndSec = 2.0 },
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 4.0, EndSec = 6.0 }
            ],
            OutputPath = outPath,
            PreferFastConcat = true, // Must be automatically overridden because clips are trimmed!
            PreferHardwareEncoding = false
        });

        var frames = DecodeBarcodedFrames(res.OutputPath);
        var pts = ReadDecodedFramePts(res.OutputPath);
        _output.WriteLine($"Middle cut: {frames.Count} frames, splice {frames[59]} -> {frames[60]}, dur={res.DurationSec}s");

        Assert.Equal(120, frames.Count);
        for (var i = 0; i < 60; i++)
            Assert.Equal(i, frames[i]);
        for (var i = 0; i < 60; i++)
            Assert.Equal(120 + i, frames[60 + i]);

        AssertMonotonicCfr30(pts);
    }

    // ==================== P0: THREE 1s SEGMENTS = EXACT 90 FRAMES ====================

    [Fact]
    public async Task Merge_ThreeOneSecondSegments_ProducesExact90FramesInOrder()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"three_1s_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 0.5, EndSec = 1.5 },
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 2.5, EndSec = 3.5 },
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 4.5, EndSec = 5.5 }
            ],
            OutputPath = outPath,
            PreferFastConcat = true,
            PreferHardwareEncoding = false
        });

        var frames = DecodeBarcodedFrames(res.OutputPath);
        var pts = ReadDecodedFramePts(res.OutputPath);
        Assert.Equal(90, frames.Count);
        Assert.Equal(15, frames[0]);
        Assert.Equal(44, frames[29]);
        Assert.Equal(75, frames[30]);
        Assert.Equal(104, frames[59]);
        Assert.Equal(135, frames[60]);
        Assert.Equal(164, frames[89]);
        AssertMonotonicCfr30(pts);
    }

    // ==================== P0: DIFFERENT TIMESCALE (1/15360 vs 1/90000) -> 12s, NO 29s GAP ====================

    [Fact]
    public async Task Merge_DifferentVideoTimeBase_EvenWithPreferFastConcat_Produces12sWithoutFreezeGap()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"timescale_merge_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath },
                new MergeClipItem { FilePath = _fixture.DifferentTimescalePath }
            ],
            OutputPath = outPath,
            PreferFastConcat = true,
            PreferHardwareEncoding = false
        });

        var pts = ReadDecodedFramePts(res.OutputPath);
        _output.WriteLine($"Different timescale merge: mode='{res.ModeLabel}', dur={res.DurationSec}s, frames={pts.Count}");
        Assert.InRange(res.DurationSec, 11.8, 12.2);
        Assert.Equal(360, pts.Count);
        AssertMonotonicCfr30(pts);
    }

    // ==================== P1: SHORT VIDEO / SHORT AUDIO STREAM DURATION MISMATCH ====================

    [Fact]
    public async Task Merge_ShortVideoLongAudio_HasNoMultiSecondFreezeGap()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"short_v_merge_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.ShortVideoLongAudioPath },
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 0, EndSec = 2.0 }
            ],
            OutputPath = outPath,
            PreferFastConcat = true,
            PreferHardwareEncoding = false
        });

        var pts = ReadDecodedFramePts(res.OutputPath);
        _output.WriteLine($"Short video + 2s: dur={res.DurationSec}s, frames={pts.Count}");
        Assert.InRange(res.DurationSec, 4.8, 5.2); // 3s effective video + 2s = 5s (not 8s with 2.87s freeze!)
        AssertMonotonicCfr30(pts);
    }

    [Fact]
    public async Task Merge_ShortAudioLongVideoWithFade_PadsAudioToFullVideoLength()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"short_a_fade_{Guid.NewGuid():N}.mp4");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.ShortAudioLongVideoPath },
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 0, EndSec = 2.0 }
            ],
            OutputPath = outPath,
            Transition = MergeTransitionType.Fade,
            TransitionDurationSec = 0.5,
            PreferHardwareEncoding = false
        });

        var probe = new FfprobeService();
        var outInfo = await probe.ProbeAsync(res.OutputPath);
        Assert.Single(outInfo.AudioTracks);
        var audioDur = outInfo.AudioTracks[0].DurationSec;
        _output.WriteLine($"Short audio + Fade: videoDur={outInfo.EffectiveVideoDurationSec}s, audioDur={audioDur}s");
        Assert.InRange(outInfo.DurationSec, 7.3, 7.7); // 6 + 2 - 0.5 = 7.5s
        Assert.True(Math.Abs(audioDur - outInfo.EffectiveVideoDurationSec) < 0.25,
            $"Audio ended early: audio={audioDur}s vs video={outInfo.EffectiveVideoDurationSec}s");
    }

    // ==================== P1: MERGE HONORS REQUESTED AUDIO CODEC ====================

    [Fact]
    public async Task Merge_ExplicitFlacAudioCodecInMkv_DisablesFastConcatAndEncodesFlac()
    {
        if (!_fixture.HasFfmpeg) return;

        var outPath = Path.Combine(_fixture.TempRoot, $"merge_flac_{Guid.NewGuid():N}.mkv");
        var service = new VideoComposeService();

        var res = await service.MergeAsync(new MergeOptions
        {
            Clips =
            [
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 0, EndSec = 1.5 },
                new MergeClipItem { FilePath = _fixture.BarcodedSourcePath, StartSec = 2.0, EndSec = 3.5 }
            ],
            OutputPath = outPath,
            PreferFastConcat = true,
            Container = OutputContainer.Mkv,
            AudioCodec = OutputAudioCodec.Flac,
            PreferHardwareEncoding = false
        });

        var probe = new FfprobeService();
        var outInfo = await probe.ProbeAsync(res.OutputPath);
        Assert.Single(outInfo.AudioTracks);
        Assert.Equal("flac", outInfo.AudioTracks[0].Codec, StringComparer.OrdinalIgnoreCase);
    }

    // ==================== P1: TARGET SIZE ASSESSMENT ====================

    [Fact]
    public void TargetSizeAssessment_FlagsUnreachableTarget_AndScalesAudioForSmallBudget()
    {
        var info = new VideoInfo(
            @"C:\long.mp4", "long.mp4", ".mp4", "mp4", 50_000_000, 60.0, 6.6,
            new VideoStreamInfo(0, "h264", "High", "yuv420p", 320, 180, 30, 30, "bt709", false),
            [new AudioTrackInfo(0, 1, "aac", 2, "stereo", 48000, 128, "", "und")]);

        // 60s @ 1 MiB should be reachable now (total ~125 kbps -> 32k audio + 93k video)
        var oneMbOpts = new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = @"C:\out.mp4",
            StartSec = 0,
            EndSec = 60.0,
            OptimizeSize = true,
            TargetSizeMB = 1.0
        };
        var assess1Mb = ExportArgumentBuilder.AssessTargetSize(info, oneMbOpts);
        Assert.True(assess1Mb.IsReachable);
        Assert.Equal(32, assess1Mb.AudioKbps);
        Assert.InRange(assess1Mb.TargetVideoKbps, 70, 110);

        // 60s @ 0.2 MiB is genuinely unreachable -> flagged clearly
        var tinyOpts = new ExportOptions
        {
            InputPath = info.FilePath,
            OutputPath = @"C:\out.mp4",
            StartSec = 0,
            EndSec = 60.0,
            OptimizeSize = true,
            TargetSizeMB = 0.2
        };
        var assessTiny = ExportArgumentBuilder.AssessTargetSize(info, tinyOpts);
        Assert.False(assessTiny.IsReachable);
        Assert.True(assessTiny.MinimumReachableMB > 0.2);
    }

    // ==================== TIMELINE MIDDLE-CUT RANGE MATH ====================

    [Fact]
    public void TimelineRangeMath_MiddleCutAndBlockFullDelete_WorksAccurately()
    {
        // Cut 2..4 from 0..6 -> kept [0,2) and [4,6)
        Assert.True(TimelineRangeMath.TryRemoveRange(
            totalDuration: 6.0, currentKeepStart: 0, currentKeepEnd: 6.0, existingCuts: [],
            removeStart: 2.0, removeEnd: 4.0,
            out var kStart, out var kEnd, out var cuts, out var splice, out var err));
        Assert.Null(err);
        Assert.Equal(0, kStart, 3);
        Assert.Equal(6.0, kEnd, 3);
        Assert.Single(cuts);
        Assert.Equal(2.0, splice, 3);

        var kept = TimelineRangeMath.ComputeKeptSegments(6.0, kStart, kEnd, cuts);
        Assert.Equal(2, kept.Count);
        Assert.Equal(0.0, kept[0].StartSec, 3);
        Assert.Equal(2.0, kept[0].EndSec, 3);
        Assert.Equal(4.0, kept[1].StartSec, 3);
        Assert.Equal(6.0, kept[1].EndSec, 3);

        // Deleting entire video must be blocked
        Assert.False(TimelineRangeMath.TryRemoveRange(
            totalDuration: 6.0, currentKeepStart: 0, currentKeepEnd: 6.0, existingCuts: [],
            removeStart: 0.0, removeEnd: 6.0,
            out _, out _, out _, out _, out var fullErr));
        Assert.False(string.IsNullOrWhiteSpace(fullErr));
    }

    // ==================== HELPERS ====================

    private static List<int> DecodeBarcodedFrames(string videoPath)
    {
        var (ffmpeg, _) = FfmpegLocator.RequireFfmpeg();
        const int w = 256;
        const int h = 144;
        const int frameSize = w * h;

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-fps_mode");
        psi.ArgumentList.Add("passthrough");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("rawvideo");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("gray");
        psi.ArgumentList.Add("pipe:1");

        using var proc = Process.Start(psi)!;
        using var ms = new MemoryStream();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.StandardOutput.BaseStream.CopyTo(ms);
        proc.WaitForExit();
        var stderr = errTask.GetAwaiter().GetResult();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"DecodeBarcodedFrames ffmpeg failed ({proc.ExitCode}): {stderr}");

        var raw = ms.ToArray();
        var count = raw.Length / frameSize;
        var decoded = new List<int>(count);
        var midRow = h / 2;

        for (var f = 0; f < count; f++)
        {
            var offset = f * frameSize + midRow * w;
            var frameNum = 0;
            for (var bit = 0; bit < 8; bit++)
            {
                var x = bit * 32 + 16;
                var lum = raw[offset + x];
                if (lum >= 128)
                    frameNum |= (1 << bit);
            }
            decoded.Add(frameNum);
        }

        return decoded;
    }

    private static List<double> ReadDecodedFramePts(string videoPath)
    {
        var (_, ffprobe) = FfmpegLocator.RequireFfmpeg();
        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add("v:0");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("frame=best_effort_timestamp_time");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("csv=p=0");
        psi.ArgumentList.Add(videoPath);

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        _ = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        var pts = new List<double>();
        using var sr = new StringReader(stdout);
        while (sr.ReadLine() is { } line)
        {
            var t = line.Trim().TrimEnd(',');
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                pts.Add(val);
        }
        return pts;
    }

    private static void AssertMonotonicCfr30(List<double> pts)
    {
        Assert.True(pts.Count > 1);
        for (var i = 1; i < pts.Count; i++)
        {
            var delta = pts[i] - pts[i - 1];
            Assert.True(delta > 0.001, $"Backward/duplicate PTS at frame {i}: {pts[i - 1]} -> {pts[i]}");
            Assert.True(delta < 0.06, $"Large frame step gap at frame {i}: {delta:0.###}s ({pts[i - 1]} -> {pts[i]})");
        }
    }
}
