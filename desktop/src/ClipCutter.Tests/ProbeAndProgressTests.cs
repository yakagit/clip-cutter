using System.Buffers.Binary;
using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class ProbeAndProgressTests
{
    [Fact]
    public void ParseProbeJson_ParsesVideoAndMultiTrackAudio()
    {
        const string sampleJson = """
        {
          "streams": [
            {
              "index": 0,
              "codec_type": "video",
              "codec_name": "h264",
              "profile": "High",
              "pix_fmt": "yuv420p",
              "width": 2560,
              "height": 1440,
              "avg_frame_rate": "60000/1001",
              "r_frame_rate": "60/1",
              "color_space": "bt709"
            },
            {
              "index": 1,
              "codec_type": "audio",
              "codec_name": "aac",
              "channels": 2,
              "channel_layout": "stereo",
              "sample_rate": "48000",
              "bit_rate": "192000",
              "tags": { "title": "System sounds" }
            },
            {
              "index": 2,
              "codec_type": "audio",
              "codec_name": "aac",
              "channels": 1,
              "channel_layout": "mono",
              "sample_rate": "48000",
              "bit_rate": "128000",
              "tags": { "title": "Microphone" }
            }
          ],
          "format": {
            "format_name": "mov,mp4,m4a,3gp,3g2,mj2",
            "duration": "240.500",
            "bit_rate": "20000000"
          }
        }
        """;

        var info = FfprobeService.ParseProbeJson(sampleJson, @"C:\Videos\test.mp4", 600_000_000);
        Assert.Equal(2560, info.Video.Width);
        Assert.Equal(1440, info.Video.Height);
        Assert.Equal(240.5, info.DurationSec);
        Assert.Equal(2, info.AudioTracks.Count);
        Assert.Equal("System sounds", info.AudioTracks[0].Title);
        Assert.Equal("Microphone", info.AudioTracks[1].Title);
        Assert.False(info.Video.IsVfr);
    }

    [Fact]
    public void ParseProgressBlock_ComputesPercentAndEta()
    {
        var block = new Dictionary<string, string>
        {
            ["out_time_us"] = "15000000",
            ["fps"] = "360.5",
            ["speed"] = "6.00x",
            ["progress"] = "continue"
        };

        var p = VideoExporter.ParseProgressBlock(block, durationSec: 30.0);
        Assert.Equal(50.0, p.Percent);
        Assert.Equal(360.5, p.Fps);
        Assert.Equal(6.0, p.Speed);
        Assert.Equal(2.5, p.EtaSec);
    }

    [Fact]
    public void ComputePeaksFromPcm16_NormalizesCorrectly()
    {
        var pcm = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), 16384);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2, 2), -16384);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4, 2), 32767);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(6, 2), 0);

        var peaks = WaveformService.ComputePeaksFromPcm16(pcm, buckets: 2);
        Assert.Equal(2, peaks.Length);
        Assert.InRange(peaks[0], 0.49f, 0.51f);
        Assert.InRange(peaks[1], 0.99f, 1.0f);
    }
}
