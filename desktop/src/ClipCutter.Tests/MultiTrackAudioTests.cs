using ClipCutter.Core.Models;
using ClipCutter.Core.Services;
using ClipCutter.Core.Utils;
using Xunit;

namespace ClipCutter.Tests;

public sealed class MultiTrackAudioTests : IClassFixture<SyntheticMediaFixture>
{
    private readonly SyntheticMediaFixture _fixture;

    public MultiTrackAudioTests(SyntheticMediaFixture fixture)
    {
        _fixture = fixture;
    }

    private static HardwareCapabilities MakeNvidiaCapabilities() => new(
        PreferredVendor: GpuVendor.Nvidia,
        SupportsCudaPipeline: true,
        AvailableEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264_nvenc", "hevc_nvenc", "libx264" },
        VerifiedEncoders: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264_nvenc", "hevc_nvenc", "libx264" },
        SummaryText: "NVIDIA NVENC (test)");

    private static VideoInfo MakeTwoTrackVideo()
    {
        var tracks = new List<AudioTrackInfo>
        {
            new(0, 1, "aac", 2, "stereo", 48000, 192, "Game Audio", "und"),
            new(1, 2, "aac", 2, "stereo", 48000, 192, "Microphone", "und")
        };

        return new VideoInfo(
            FilePath: @"C:\Videos\shadowplay.mp4",
            FileName: "shadowplay.mp4",
            Extension: ".mp4",
            FormatName: "mov,mp4",
            SizeBytes: 120L * 1024 * 1024,
            DurationSec: 60.0,
            BitrateMbps: 16.0,
            Video: new VideoStreamInfo(0, "h264", "High", "yuv420p", 1920, 1080, 60.0, 60.0, "bt709", false),
            AudioTracks: tracks);
    }

    [Fact]
    public void AudioTrackLayer_MuteRangeOperations_And_StructuralEquality_Work()
    {
        var info = new AudioTrackInfo(1, 2, "aac", 2, "stereo", 48000, 160, "Microphone", "ru");
        var layer = AudioTrackLayer.FromSourceTrack(info, 60.0);

        Assert.False(layer.HasFilterEdits(60.0));

        var muted1 = layer.WithMutedRangeAdded(10.0, 14.0, 60.0);
        var muted2 = muted1.WithMutedRangeAdded(13.5, 18.0, 60.0); // Overlaps -> merges into [10..18]
        Assert.Single(muted2.MutedRanges);
        Assert.Equal(10.0, muted2.MutedRanges[0].StartSec, 3);
        Assert.Equal(18.0, muted2.MutedRanges[0].EndSec, 3);
        Assert.True(muted2.HasFilterEdits(60.0));

        // Clone with separate array instance compares equal by value
        var clone = muted2 with { MutedRanges = [new TimeRange(10.0, 18.0)] };
        Assert.Equal(muted2, clone);

        // Removing at 12.0s clears the merged range
        var restored = muted2.WithMutedRangeRemovedAt(12.0);
        Assert.Empty(restored.MutedRanges);
        Assert.False(restored.HasFilterEdits(60.0));
    }

    [Fact]
    public void ResolveActiveLayersFromList_RespectsSoloAndMute()
    {
        var video = MakeTwoTrackVideo();
        var t0 = AudioTrackLayer.FromSourceTrack(video.AudioTracks[0], 60.0);
        var t1 = AudioTrackLayer.FromSourceTrack(video.AudioTracks[1], 60.0);

        // Default: both active
        var both = AudioTrackGraphBuilder.ResolveActiveLayersFromList([t0, t1], 2);
        Assert.Equal(2, both.Count);

        // Solo on Track 2 -> only Track 2 plays
        var soloMic = AudioTrackGraphBuilder.ResolveActiveLayersFromList([t0, t1 with { IsSolo = true }], 2);
        Assert.Single(soloMic);
        Assert.Equal(1, soloMic[0].SourceAudioIndex);

        // Mute on Track 1 -> only Track 2 plays
        var muteGame = AudioTrackGraphBuilder.ResolveActiveLayersFromList([t0 with { IsMuted = true }, t1], 2);
        Assert.Single(muteGame);
        Assert.Equal(1, muteGame[0].SourceAudioIndex);
    }

    [Fact]
    public void Build_PreserveSeparateTracks_Unedited_StaysOnCudaAndMapsSeparateStreamsDirectly()
    {
        var video = MakeTwoTrackVideo();
        var layers = video.AudioTracks.Select(t => AudioTrackLayer.FromSourceTrack(t, video.DurationSec)).ToArray();

        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\separate.mp4",
            StartSec = 5,
            EndSec = 25,
            OptimizeSize = true,
            Preset = ExportPreset.Balanced,
            AudioTracks = layers,
            AudioLayout = AudioOutputLayout.PreserveSeparateTracks
        };

        var built = ExportArgumentBuilder.Build(video, opts, capabilities: MakeNvidiaCapabilities());
        Assert.Equal(VideoPipelineMode.CudaFull, built.PipelineMode);
        Assert.DoesNotContain("-filter_complex", built.Arguments);
        Assert.Contains("0:a:0", built.Arguments);
        Assert.Contains("0:a:1", built.Arguments);
        Assert.Contains("title=Game Audio", built.Arguments);
        Assert.Contains("title=Microphone", built.Arguments);
    }

    [Fact]
    public void Build_WithTrackEditsAndExternalAudio_StaysOnCudaForVideoAndBuildsAudioGraph()
    {
        var video = MakeTwoTrackVideo();
        var game = AudioTrackLayer.FromSourceTrack(video.AudioTracks[0], video.DurationSec) with { Volume = 0.75 };
        var mic = AudioTrackLayer.FromSourceTrack(video.AudioTracks[1], video.DurationSec).WithMutedRangeAdded(12, 15, 60);
        var extInfo = new AudioFileInfo(@"C:\Music\bgm.mp3", "bgm.mp3", ".mp3", 2_000_000, 120.0,
            new AudioTrackInfo(0, 0, "mp3", 2, "stereo", 44100, 192, "BGM", "und"));
        var ext = AudioTrackLayer.FromExternalFile(extInfo, timelineStartSec: 10.0, videoDurationSec: 60.0) with
        {
            SourceStartSec = 30.0,
            SourceEndSec = 42.0
        };

        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\edited_tracks.mp4",
            StartSec = 5,
            EndSec = 25,
            OptimizeSize = true,
            Preset = ExportPreset.Balanced,
            AudioTracks = [game, mic, ext],
            AudioLayout = AudioOutputLayout.PreserveSeparateTracks
        };

        var built = ExportArgumentBuilder.Build(video, opts, capabilities: MakeNvidiaCapabilities());
        Assert.Equal(VideoPipelineMode.CudaFull, built.PipelineMode);
        Assert.Contains("-filter_complex", built.Arguments);
        Assert.Contains(@"C:\Music\bgm.mp3", built.Arguments);
        Assert.Contains("[aud_t0]", built.Arguments);
        Assert.Contains("[aud_t1]", built.Arguments);
        Assert.Contains("[aud_t2]", built.Arguments);

        // StreamCopy explicitly requested with audio filter edits must fail closed
        Assert.Throws<InvalidOperationException>(() => ExportArgumentBuilder.Build(video, new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\fail.mp4",
            StartSec = 5,
            EndSec = 25,
            VideoCodec = OutputVideoCodec.StreamCopy,
            AudioTracks = [game, mic]
        }));
    }

    [Fact]
    public void BuildMpvPreviewPlan_UsesDirectAidForSingleUneditedAndLavfiForEditedTracks()
    {
        var video = MakeTwoTrackVideo();
        var t0 = AudioTrackLayer.FromSourceTrack(video.AudioTracks[0], 60.0);
        var t1 = AudioTrackLayer.FromSourceTrack(video.AudioTracks[1], 60.0);

        // Track 2 muted, Track 1 unedited -> direct aid=1
        var singlePlan = AudioTrackGraphBuilder.BuildMpvPreviewPlan([t0, t1 with { IsMuted = true }], 2, AudioExportMode.MixAll, 60.0);
        Assert.Equal("1", singlePlan.AidProperty);
        Assert.Equal("", singlePlan.LavfiComplex);

        // Track 1 + edited Track 2 + external track aid=3 -> lavfi-complex ending in [ao]
        var extId = Guid.NewGuid();
        var extLayer = new AudioTrackLayer
        {
            Id = extId,
            IsExternal = true,
            ExternalFilePath = @"C:\Music\sfx.wav",
            ExternalSourceDurationSec = 4.0,
            Title = "+ sfx.wav",
            SourceStartSec = 0,
            SourceEndSec = 2.0,
            TimelineStartSec = 8.0,
            Volume = 1.4
        };
        var map = new Dictionary<Guid, int> { [extId] = 3 };
        var multiPlan = AudioTrackGraphBuilder.BuildMpvPreviewPlan(
            [t0, t1.WithMutedRangeAdded(4, 6, 60), extLayer],
            sourceTrackCount: 2,
            mode: AudioExportMode.MixAll,
            videoDurationSec: 60.0,
            externalMpvTrackIds: map);

        Assert.Contains("[aid1]", multiPlan.LavfiComplex);
        Assert.Contains("[aid2]", multiPlan.LavfiComplex);
        Assert.Contains("[aid3]", multiPlan.LavfiComplex);
        Assert.Contains("[ao]", multiPlan.LavfiComplex);
    }

    [Fact]
    public async Task Export_SeparateTracks_WithPerTrackMuteAndExternalAudio_VerifiesWaveformsEndToEnd()
    {
        if (!_fixture.HasFfmpeg) return;

        var tools = FfmpegLocator.Locate();
        var extWavPath = Path.Combine(_fixture.TempRoot, $"ext_550hz_{Guid.NewGuid():N}.wav");
        SyntheticMediaFixture.RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=frequency=550:sample_rate=48000:duration=3",
            "-c:a", "pcm_s16le",
            extWavPath
        ]);

        var probe = new FfprobeService();
        var videoInfo = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        var extInfo = await probe.ProbeAudioAsync(extWavPath);
        Assert.InRange(extInfo.DurationSec, 2.9, 3.1);

        // Video clip is 4.0s; we export [0.5s .. 3.5s] => 3.0s output
        var trackGame = AudioTrackLayer.FromSourceTrack(videoInfo.AudioTracks[0], videoInfo.DurationSec);
        // Mute Microphone on [1.5s .. 2.5s] of source => [1.0s .. 2.0s] in exported clip!
        var trackMic = AudioTrackLayer.FromSourceTrack(videoInfo.AudioTracks[1], videoInfo.DurationSec)
            .WithMutedRangeAdded(1.5, 2.5, videoInfo.DurationSec);
        // Place 1.2s slice of external audio at TimelineStartSec = 1.7s of source => [1.2s .. 2.4s] in exported clip!
        var trackExt = AudioTrackLayer.FromExternalFile(extInfo, timelineStartSec: 1.7, videoDurationSec: videoInfo.DurationSec) with
        {
            SourceStartSec = 0.2,
            SourceEndSec = 1.4
        };

        var outPath = Path.Combine(_fixture.TempRoot, $"multitrack_sep_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var result = await exporter.ExportAsync(videoInfo, new ExportOptions
        {
            InputPath = videoInfo.FilePath,
            OutputPath = outPath,
            StartSec = 0.5,
            EndSec = 3.5,
            OptimizeSize = true,
            Preset = ExportPreset.X264Cpu,
            PreferHardwareEncoding = false,
            AudioTracks = [trackGame, trackMic, trackExt],
            AudioLayout = AudioOutputLayout.PreserveSeparateTracks
        });

        Assert.True(File.Exists(result.OutputPath));
        var outInfo = await probe.ProbeAsync(result.OutputPath);
        Assert.Equal(3, outInfo.AudioTracks.Count);

        var waveService = new WaveformService(Path.Combine(_fixture.TempRoot, $"wcache_{Guid.NewGuid():N}"));
        var outWaves = await waveService.ExtractPerTrackAsync(outInfo, buckets: 60); // 60 buckets over 3.0s => 20 buckets/sec
        Assert.Equal(3, outWaves.Count);

        // Track 0 (Game, lavfi sine default amplitude is 0.125): continuous signal across clip
        var gameAvg = outWaves[0].Skip(5).Take(50).Average();
        Assert.True(gameAvg > 0.08f, $"Expected Game active across clip, got {gameAvg}");

        // Track 1 (Mic): loud at [0.2s..0.7s] (buckets 4..14), silent in muted [1.15s..1.85s] (buckets 24..36), loud at [2.2s..2.7s] (buckets 44..54)
        var micStartAvg = outWaves[1].Skip(4).Take(10).Average();
        var micMutedMax = outWaves[1].Skip(24).Take(12).Max();
        var micEndAvg = outWaves[1].Skip(44).Take(10).Average();
        Assert.True(micStartAvg > 0.08f, $"Expected Mic active at start, got {micStartAvg}");
        Assert.True(micMutedMax < 0.02f, $"Expected Mic muted in middle, got max {micMutedMax}");
        Assert.True(micEndAvg > 0.08f, $"Expected Mic active at end, got {micEndAvg}");

        // Track 2 (External): silent before 1.2s (buckets 2..18), active inside [1.35s..2.25s] (buckets 28..42)
        var extBeforeMax = outWaves[2].Skip(2).Take(16).Max();
        var extActiveAvg = outWaves[2].Skip(28).Take(14).Average();
        Assert.True(extBeforeMax < 0.02f, $"Expected External silent before offset, got max {extBeforeMax}");
        Assert.True(extActiveAvg > 0.08f, $"Expected External active in placed window, got avg {extActiveAvg}");
    }

    [Fact]
    public async Task Export_MiddleCutMultiSegment_PreservesSeparateAudioTracks()
    {
        if (!_fixture.HasFfmpeg) return;

        var probe = new FfprobeService();
        var videoInfo = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        var layers = videoInfo.AudioTracks.Select(t => AudioTrackLayer.FromSourceTrack(t, videoInfo.DurationSec)).ToArray();

        // Cut out [1.5 .. 2.5] from 4.0s video => two kept segments totaling 3.0s
        var kept = new[] { new TimeRange(0.0, 1.5), new TimeRange(2.5, 4.0) };
        var outPath = Path.Combine(_fixture.TempRoot, $"midcut_sep_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);

        var res = await exporter.ExportAsync(videoInfo, new ExportOptions
        {
            InputPath = videoInfo.FilePath,
            OutputPath = outPath,
            StartSec = 0,
            EndSec = 4.0,
            OptimizeSize = true,
            Preset = ExportPreset.X264Cpu,
            PreferHardwareEncoding = false,
            KeptSegments = kept,
            AudioTracks = layers,
            AudioLayout = AudioOutputLayout.PreserveSeparateTracks
        });

        var outInfo = await probe.ProbeAsync(res.OutputPath);
        Assert.InRange(outInfo.DurationSec, 2.8, 3.2);
        Assert.Equal(2, outInfo.AudioTracks.Count);
    }

    [Fact]
    public async Task AudioStemExporter_And_PreviewCache_GenerateValidAudioFiles()
    {
        if (!_fixture.HasFfmpeg) return;

        var tools = FfmpegLocator.Locate();
        var extMp3Path = Path.Combine(_fixture.TempRoot, $"sfx_{Guid.NewGuid():N}.wav");
        SyntheticMediaFixture.RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=2",
            "-c:a", "pcm_s16le",
            extMp3Path
        ]);

        var probe = new FfprobeService();
        var videoInfo = await probe.ProbeAsync(_fixture.MultiTrackClipPath);
        var extInfo = await probe.ProbeAudioAsync(extMp3Path);

        var t0 = AudioTrackLayer.FromSourceTrack(videoInfo.AudioTracks[0], videoInfo.DurationSec);
        var t1 = AudioTrackLayer.FromSourceTrack(videoInfo.AudioTracks[1], videoInfo.DurationSec);
        var tExt = AudioTrackLayer.FromExternalFile(extInfo, timelineStartSec: 1.0, videoDurationSec: videoInfo.DurationSec);

        // 1. Test AudioPreviewCacheService
        var previewCache = new AudioPreviewCacheService(Path.Combine(_fixture.TempRoot, $"pcache_{Guid.NewGuid():N}"));
        var alignedWav = await previewCache.EnsureAlignedPreviewWavAsync(tExt, videoInfo.DurationSec);
        Assert.True(File.Exists(alignedWav));
        var alignedInfo = await probe.ProbeAudioAsync(alignedWav);
        Assert.InRange(alignedInfo.DurationSec, 3.9, 4.1);

        // 2. Test AudioStemExporter (3 individual stems + 1 mix = 4 WAV files in one FFmpeg pass)
        var stemDir = Path.Combine(_fixture.TempRoot, $"stems_{Guid.NewGuid():N}");
        var stemExporter = new AudioStemExporter();
        var stemRes = await stemExporter.ExportStemsAsync(videoInfo, new AudioStemExportOptions
        {
            VideoInputPath = videoInfo.FilePath,
            OutputDirectory = stemDir,
            BaseFileName = "highlight",
            KeptVideoSegments = [new TimeRange(0.5, 3.0)],
            Tracks = [t0, t1, tExt],
            Format = AudioStemFormat.Wav,
            IncludeMixFile = true
        });

        Assert.Equal(4, stemRes.Files.Count);
        Assert.Contains(stemRes.Files, f => f.IsMix);
        foreach (var file in stemRes.Files)
        {
            Assert.True(File.Exists(file.OutputPath));
            var stemProbe = await probe.ProbeAudioAsync(file.OutputPath);
            Assert.InRange(stemProbe.DurationSec, 2.4, 2.6);
        }
    }

    [Fact]
    public void BuildMpvPreviewPlan_SplitsDuplicateExternalAid_AndAlignsFadesToPreviewRange()
    {
        var video = MakeTwoTrackVideo();
        var t0 = AudioTrackLayer.FromSourceTrack(video.AudioTracks[0], 60.0) with { FadeInSec = 0.35, FadeOutSec = 0.35 };
        var ext1 = new AudioTrackLayer
        {
            Id = Guid.NewGuid(),
            IsExternal = true,
            ExternalFilePath = @"C:\Music\sfx.wav",
            ExternalSourceDurationSec = 3.0,
            Title = "+ sfx.wav #1",
            SourceStartSec = 0,
            SourceEndSec = 2.0,
            TimelineStartSec = 12.0,
            Volume = 1.0
        };
        var ext2 = ext1 with { Id = Guid.NewGuid(), Title = "+ sfx.wav #2", Volume = 0.6 };

        // Both external tracks temporarily point to the same mpv aid=3
        var aidMap = new Dictionary<Guid, int>
        {
            [ext1.Id] = 3,
            [ext2.Id] = 3
        };

        var plan = AudioTrackGraphBuilder.BuildMpvPreviewPlan(
            tracks: [t0, ext1, ext2],
            sourceTrackCount: 2,
            mode: AudioExportMode.MixAll,
            videoDurationSec: 60.0,
            externalMpvTrackIds: aidMap,
            previewInSec: 10.0,
            previewOutSec: 25.0);

        Assert.Contains("[aid3]asplit=2[aid3_s0][aid3_s1]", plan.LavfiComplex);
        Assert.Contains("[aid3_s0]", plan.LavfiComplex);
        Assert.Contains("[aid3_s1]", plan.LavfiComplex);
        Assert.Contains("afade=t=in:st=10:d=0.35", plan.LavfiComplex);
        Assert.Contains("afade=t=out:st=24.65:d=0.35", plan.LavfiComplex);
    }

    [Fact]
    public void SingleElementKeptSegment_UsesSegmentBoundsInsteadOfStaleOptionsStartEnd()
    {
        var video = MakeTwoTrackVideo();
        var opts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\single_kept.mp4",
            StartSec = 2.0,
            EndSec = 20.0,
            KeptSegments = [new TimeRange(6.5, 18.5)],
            OptimizeSize = false,
            UseStreamCopy = true
        };

        var built = ExportArgumentBuilder.Build(video, opts);
        var ssIdx = built.Arguments.ToList().IndexOf("-ss");
        var tIdx = built.Arguments.ToList().IndexOf("-t");
        Assert.True(ssIdx >= 0);
        Assert.True(tIdx >= 0);
        Assert.Equal("6.5", built.Arguments[ssIdx + 1]);
        Assert.Equal("12", built.Arguments[tIdx + 1]);
    }

    [Fact]
    public async Task HybridCopy_AllowsStaticVolumeGain_AndRejectsTimelinePositionedAudioEdits()
    {
        var video = MakeTwoTrackVideo();
        var t0Gain = AudioTrackLayer.FromSourceTrack(video.AudioTracks[0], 60.0) with { Volume = 0.5 };
        var t1Gain = AudioTrackLayer.FromSourceTrack(video.AudioTracks[1], 60.0) with { Volume = 1.4 };

        // Static volume gain without timeline trims/mutes/external audio stays keyframe-synced in HybridCopy
        var gainCmd = ExportArgumentBuilder.Build(video, new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\hybrid_gain.mp4",
            StartSec = 5,
            EndSec = 20,
            VideoCodec = OutputVideoCodec.HybridCopyVideoMixAudio,
            AudioTracks = [t0Gain, t1Gain],
            AudioLayout = AudioOutputLayout.MixToSingleTrack
        });
        Assert.Equal(VideoPipelineMode.HybridCopy, gainCmd.PipelineMode);
        var fc = gainCmd.Arguments[gainCmd.Arguments.ToList().IndexOf("-filter_complex") + 1];
        Assert.Contains("volume=0.5", fc);
        Assert.Contains("volume=1.4", fc);
        Assert.DoesNotContain("atrim=", fc);

        // Timeline-positioned mute range or external track must fail closed in HybridCopy
        var t1MutedRange = t1Gain.WithMutedRangeAdded(8, 10, 60);
        Assert.Throws<InvalidOperationException>(() => ExportArgumentBuilder.Build(video, new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\hybrid_desync.mp4",
            StartSec = 5,
            EndSec = 20,
            VideoCodec = OutputVideoCodec.HybridCopyVideoMixAudio,
            AudioTracks = [t0Gain, t1MutedRange]
        }));

        if (!_fixture.HasFfmpeg) return;

        // End-to-end FFmpeg verification of HybridCopy with static volume gain at non-keyframe StartSec=1.2s
        var probe = new FfprobeService();
        var barcoded = await probe.ProbeAsync(_fixture.BarcodedSourcePath);
        var barLayer = AudioTrackLayer.FromSourceTrack(barcoded.AudioTracks[0], barcoded.DurationSec) with { Volume = 0.65 };
        var outPath = Path.Combine(_fixture.TempRoot, $"hybrid_vol_sync_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var res = await exporter.ExportAsync(barcoded, new ExportOptions
        {
            InputPath = barcoded.FilePath,
            OutputPath = outPath,
            StartSec = 1.2,
            EndSec = 5.5,
            VideoCodec = OutputVideoCodec.HybridCopyVideoMixAudio,
            AudioTracks = [barLayer]
        });
        var outInfo = await probe.ProbeAsync(res.OutputPath);
        Assert.Single(outInfo.AudioTracks);
        Assert.True(Math.Abs(outInfo.AudioTracks[0].StartTimeSec - outInfo.Video.StartTimeSec) < 0.2);
    }

    [Fact]
    public async Task Export_TrimmedSubclipWithFades_AppliesFadeInAndFadeOutAtClipBoundaries()
    {
        if (!_fixture.HasFfmpeg) return;

        var tools = FfmpegLocator.Locate();
        var extWav = Path.Combine(_fixture.TempRoot, $"bgm_fade_{Guid.NewGuid():N}.wav");
        SyntheticMediaFixture.RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=frequency=500:sample_rate=48000:duration=4",
            "-c:a", "pcm_s16le", extWav
        ]);

        var probe = new FfprobeService();
        var videoInfo = await probe.ProbeAsync(_fixture.MultiTrackClipPath); // 4.0s
        var extInfo = await probe.ProbeAudioAsync(extWav);

        // Both embedded and external tracks span [0..4s], while user exports subclip [0.8s .. 3.2s] (2.4s) with 0.5s fades
        var t0 = AudioTrackLayer.FromSourceTrack(videoInfo.AudioTracks[0], videoInfo.DurationSec) with
        {
            FadeInSec = 0.5,
            FadeOutSec = 0.5
        };
        var tExt = AudioTrackLayer.FromExternalFile(extInfo, timelineStartSec: 0, videoDurationSec: videoInfo.DurationSec) with
        {
            FadeInSec = 0.5,
            FadeOutSec = 0.5
        };

        var outPath = Path.Combine(_fixture.TempRoot, $"subclip_fades_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var res = await exporter.ExportAsync(videoInfo, new ExportOptions
        {
            InputPath = videoInfo.FilePath,
            OutputPath = outPath,
            StartSec = 0.8,
            EndSec = 3.2,
            OptimizeSize = true,
            Preset = ExportPreset.X264Cpu,
            PreferHardwareEncoding = false,
            AudioTracks = [t0, tExt],
            AudioLayout = AudioOutputLayout.PreserveSeparateTracks
        });

        var outInfo = await probe.ProbeAsync(res.OutputPath);
        Assert.Equal(2, outInfo.AudioTracks.Count);

        var waveService = new WaveformService(Path.Combine(_fixture.TempRoot, $"wcache_fade_{Guid.NewGuid():N}"));
        var waves = await waveService.ExtractPerTrackAsync(outInfo, buckets: 48); // 20 buckets/sec over 2.4s

        for (var k = 0; k < 2; k++)
        {
            var firstBucket = waves[k][0];
            var midAvg = waves[k].Skip(16).Take(16).Average();
            var lastBucket = waves[k][^1];
            Assert.True(midAvg > 0.08f, $"Track {k} middle should be audible, got {midAvg}");
            Assert.True(firstBucket < midAvg * 0.55f, $"Track {k} start should fade in, got first={firstBucket} vs mid={midAvg}");
            Assert.True(lastBucket < midAvg * 0.55f, $"Track {k} end should fade out, got last={lastBucket} vs mid={midAvg}");
        }
    }

    [Fact]
    public async Task SilentVideo_WithExternalAudioAndMuteRange_ExportsVideoAndFlacStemsCleanly()
    {
        if (!_fixture.HasFfmpeg) return;

        var tools = FfmpegLocator.Locate();
        var extWav = Path.Combine(_fixture.TempRoot, $"voiceover_{Guid.NewGuid():N}.wav");
        SyntheticMediaFixture.RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=frequency=600:sample_rate=48000:duration=3",
            "-c:a", "pcm_s16le", extWav
        ]);

        var probe = new FfprobeService();
        var silentVideo = await probe.ProbeAsync(_fixture.SilentClipPath); // 3.0s, 0 audio tracks
        Assert.Empty(silentVideo.AudioTracks);

        var extInfo = await probe.ProbeAudioAsync(extWav);
        var extLayer = AudioTrackLayer.FromExternalFile(extInfo, timelineStartSec: 0.4, videoDurationSec: silentVideo.DurationSec)
            .WithMutedRangeAdded(1.2, 1.8, silentVideo.DurationSec);

        // 1. Video export on originally silent video now includes the external audio track
        var outVideoPath = Path.Combine(_fixture.TempRoot, $"silent_with_vo_{Guid.NewGuid():N}.mp4");
        var exporter = new VideoExporter(probe);
        var videoRes = await exporter.ExportAsync(silentVideo, new ExportOptions
        {
            InputPath = silentVideo.FilePath,
            OutputPath = outVideoPath,
            StartSec = 0,
            EndSec = 2.8,
            OptimizeSize = true,
            Preset = ExportPreset.X264Cpu,
            PreferHardwareEncoding = false,
            AudioMode = AudioExportMode.MixAll,
            AudioTracks = [extLayer]
        });

        var probedOut = await probe.ProbeAsync(videoRes.OutputPath);
        Assert.Single(probedOut.AudioTracks);

        // 2. Stem export when hasEmbeddedActive == false (only external track active) in FLAC format
        var stemDir = Path.Combine(_fixture.TempRoot, $"silent_stems_{Guid.NewGuid():N}");
        var stemExporter = new AudioStemExporter();
        var stemRes = await stemExporter.ExportStemsAsync(silentVideo, new AudioStemExportOptions
        {
            VideoInputPath = silentVideo.FilePath,
            OutputDirectory = stemDir,
            BaseFileName = "voiceover_only",
            KeptVideoSegments = [new TimeRange(0, 2.8)],
            Tracks = [extLayer],
            Format = AudioStemFormat.Flac,
            IncludeMixFile = true // Must be ignored cleanly since only 1 track is active
        });

        Assert.Single(stemRes.Files);
        Assert.EndsWith(".flac", stemRes.Files[0].OutputPath, StringComparison.OrdinalIgnoreCase);
        var stemInfo = await probe.ProbeAudioAsync(stemRes.Files[0].OutputPath);
        Assert.InRange(stemInfo.DurationSec, 2.65, 2.95);
    }

    [Fact]
    public void AudioTrackLayer_WindowKeep_ResetEdits_SoloMutedConsistency_And_SizeEstimatorScaling()
    {
        var video = MakeTwoTrackVideo();
        var srcLayer = AudioTrackLayer.FromSourceTrack(video.AudioTracks[0], 60.0);
        var keptSrc = srcLayer.WithOnlyWindowKept(12.0, 28.0, 60.0)
            .WithMutedRangeAdded(15.0, 17.0, 60.0) with { Volume = 1.3, IsSolo = true, FadeInSec = 0.35 };
        Assert.Equal(12.0, keptSrc.SourceStartSec, 3);
        Assert.Equal(28.0, keptSrc.SourceEndSec, 3);
        Assert.True(keptSrc.HasFilterEdits(60.0));

        var resetSrc = keptSrc.WithResetEdits(60.0);
        Assert.False(resetSrc.HasFilterEdits(60.0));
        Assert.False(resetSrc.IsSolo);
        Assert.Empty(resetSrc.MutedRanges);

        // External track placed at [10..30s] (Source [5..25s] of 40s file), keep only [15..22s] => TimelineStart=15, Source=[10..17s]
        var extFile = new AudioFileInfo(@"C:\Audio\music.mp3", "music.mp3", ".mp3", 1_500_000, 40.0,
            new AudioTrackInfo(0, 0, "mp3", 2, "stereo", 48000, 192, "Music", "und"));
        var extLayer = AudioTrackLayer.FromExternalFile(extFile, timelineStartSec: 10.0, videoDurationSec: 60.0) with
        {
            SourceStartSec = 5.0,
            SourceEndSec = 25.0
        };
        var keptExt = extLayer.WithOnlyWindowKept(15.0, 22.0, 60.0);
        Assert.Equal(15.0, keptExt.TimelineStartSec, 3);
        Assert.Equal(10.0, keptExt.SourceStartSec, 3);
        Assert.Equal(17.0, keptExt.SourceEndSec, 3);

        // Non-overlapping keep window leaves external track unchanged
        var unchangedExt = keptExt.WithOnlyWindowKept(30.0, 40.0, 60.0);
        Assert.Equal(keptExt, unchangedExt);

        var resetExt = keptExt.WithResetEdits(60.0);
        Assert.Equal(0.0, resetExt.TimelineStartSec, 3);
        Assert.Equal(0.0, resetExt.SourceStartSec, 3);
        Assert.Equal(40.0, resetExt.SourceEndSec, 3);

        // If the only Solo track is also Muted, active count must be 0 everywhere
        var soloButMuted = srcLayer with { IsSolo = true, IsMuted = true };
        var otherUnmuted = AudioTrackLayer.FromSourceTrack(video.AudioTracks[1], 60.0);
        Assert.Empty(AudioTrackGraphBuilder.ResolveActiveLayersFromList([soloButMuted, otherUnmuted], 2));

        var zeroOpts = new ExportOptions
        {
            InputPath = video.FilePath,
            OutputPath = @"C:\Out\zero.mp4",
            StartSec = 0,
            EndSec = 30,
            OptimizeSize = true,
            TargetSizeMB = 5.0,
            AudioTracks = [soloButMuted, otherUnmuted],
            AudioLayout = AudioOutputLayout.PreserveSeparateTracks
        };
        Assert.Equal(0, AudioTrackGraphBuilder.EstimateOutputAudioStreamCount(video, zeroOpts));
        ExportArgumentBuilder.ComputeTargetHeight(1080, zeroOpts, 30.0, out _, out var zeroAudioKbps);
        Assert.Equal(0, zeroAudioKbps);

        // SizeEstimator accounts for multi-stream audio bitrate in PreserveSeparateTracks vs MixToSingleTrack
        var t0 = AudioTrackLayer.FromSourceTrack(video.AudioTracks[0], 60.0);
        var t1 = AudioTrackLayer.FromSourceTrack(video.AudioTracks[1], 60.0);
        var mixEst = SizeEstimator.Estimate(video, new ExportOptions
        {
            InputPath = video.FilePath, OutputPath = @"C:\Out\m.mp4", StartSec = 0, EndSec = 40,
            AudioTracks = [t0, t1, resetExt], AudioLayout = AudioOutputLayout.MixToSingleTrack
        });
        var sepEst = SizeEstimator.Estimate(video, new ExportOptions
        {
            InputPath = video.FilePath, OutputPath = @"C:\Out\s.mp4", StartSec = 0, EndSec = 40,
            AudioTracks = [t0, t1, resetExt], AudioLayout = AudioOutputLayout.PreserveSeparateTracks
        });
        Assert.Equal(mixEst.AudioKbps * 3, sepEst.AudioKbps);
    }

    [Fact]
    public async Task AudioPreviewCache_OutOfRangeSilence_CacheReuse_And_MultiSegmentM4aStems_WorkCleanly()
    {
        if (!_fixture.HasFfmpeg) return;

        var tools = FfmpegLocator.Locate();
        var extWav = Path.Combine(_fixture.TempRoot, $"cache_sfx_{Guid.NewGuid():N}.wav");
        SyntheticMediaFixture.RunFfmpeg(tools.FfmpegPath!, [
            "-hide_banner", "-y", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=frequency=700:sample_rate=48000:duration=1.5",
            "-c:a", "pcm_s16le", extWav
        ]);

        var probe = new FfprobeService();
        var videoInfo = await probe.ProbeAsync(_fixture.MultiTrackClipPath); // 4.0s
        var extInfo = await probe.ProbeAudioAsync(extWav);

        // 1. Out-of-range external track (TimelineStartSec = 10s on 4s video) -> renders 4s silence WAV & reuses cache
        var cacheSvc = new AudioPreviewCacheService(Path.Combine(_fixture.TempRoot, $"pcache_edge_{Guid.NewGuid():N}"));
        var outOfBoundsLayer = AudioTrackLayer.FromExternalFile(extInfo, timelineStartSec: 1.0, videoDurationSec: 4.0) with
        {
            TimelineStartSec = 10.0
        };
        var wav1 = await cacheSvc.EnsureAlignedPreviewWavAsync(outOfBoundsLayer, videoInfo.DurationSec);
        var mtime1 = File.GetLastWriteTimeUtc(wav1);
        var wav2 = await cacheSvc.EnsureAlignedPreviewWavAsync(outOfBoundsLayer, videoInfo.DurationSec);
        Assert.Equal(wav1, wav2);
        Assert.Equal(mtime1, File.GetLastWriteTimeUtc(wav2));

        // 2. Multi-segment stem export in M4A format with Cyrillic/special-character metadata titles
        var t0 = AudioTrackLayer.FromSourceTrack(videoInfo.AudioTracks[0], videoInfo.DurationSec) with
        {
            MetadataTitle = "Игра: Звук / Эффекты *?*"
        };
        var tExt = AudioTrackLayer.FromExternalFile(extInfo, timelineStartSec: 0.3, videoDurationSec: videoInfo.DurationSec) with
        {
            MetadataTitle = "Музыка (Фон)"
        };

        var stemDir = Path.Combine(_fixture.TempRoot, $"m4a_stems_{Guid.NewGuid():N}");
        var stemExporter = new AudioStemExporter();
        var res = await stemExporter.ExportStemsAsync(videoInfo, new AudioStemExportOptions
        {
            VideoInputPath = videoInfo.FilePath,
            OutputDirectory = stemDir,
            BaseFileName = "Клип Финал",
            KeptVideoSegments = [new TimeRange(0.2, 1.4), new TimeRange(2.2, 3.4)], // 2.4s total
            Tracks = [t0, tExt],
            Format = AudioStemFormat.M4a,
            IncludeMixFile = true
        });

        Assert.Equal(3, res.Files.Count);
        foreach (var item in res.Files)
        {
            Assert.EndsWith(".m4a", item.OutputPath, StringComparison.OrdinalIgnoreCase);
            var probed = await probe.ProbeAudioAsync(item.OutputPath);
            Assert.InRange(probed.DurationSec, 2.25, 2.55);
        }
    }
}
