using System.Globalization;
using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public static class BlurFilter
{
    private static string F(double value) => value.ToString("0.#########", CultureInfo.InvariantCulture);

    public static string ForPlayer(IReadOnlyList<BlurRegion> regions, VideoInfo source)
    {
        // mpv rotates at display time, after lavfi. FFmpeg autorotates before the export filters.
        var video = source.Video;
        if (video.Rotation == 0) return Build(regions, video, 0, source.DurationSec);
        var coded = regions.Select(r => video.Rotation switch
        {
            90 => r with { X = Math.Max(0, 1 - r.Y - r.Height), Y = r.X, Width = r.Height, Height = r.Width },
            270 => r with { X = r.Y, Y = Math.Max(0, 1 - r.X - r.Width), Width = r.Height, Height = r.Width },
            _ => r with { X = Math.Max(0, 1 - r.X - r.Width), Y = Math.Max(0, 1 - r.Y - r.Height) }
        }).ToArray();
        return Build(coded, video with { Rotation = 0 }, 0, source.DurationSec);
    }

    // Prepend before scaling, padding, cropping, FPS conversion and concatenation.
    // The returned graph has one unlabelled input and one unlabelled output.
    public static string Build(IReadOnlyList<BlurRegion> regions, VideoStreamInfo video,
        double start, double end, string prefix = "blur")
    {
        var filters = new List<string>();
        int w = video.DisplayWidth, h = video.DisplayHeight;
        foreach (var r in regions)
        {
            r.Validate();
            if (r.EndSec <= start || r.StartSec >= end) continue;
            if (w < 2 || h < 2) throw new InvalidOperationException("Неизвестны размеры кадра.");

            // Round outward to chroma boundaries, including very small rectangles.
            int x = Math.Min(w - 2, (int)Math.Floor(r.X * w)) & ~1;
            int y = Math.Min(h - 2, (int)Math.Floor(r.Y * h)) & ~1;
            int right = Math.Min(w, ((int)Math.Ceiling((r.X + r.Width) * w) + 1) & ~1);
            int bottom = Math.Min(h, ((int)Math.Ceiling((r.Y + r.Height) * h) + 1) & ~1);
            string enable = $"enable='gte(t,{F(Math.Max(0, r.StartSec - start))})*lt(t,{F(r.EndSec - start)})'";
            string blur = $"gblur=sigma={F(Math.Max(1, r.Strength * Math.Min(w, h) / 1080d))}:steps=3:{enable}";
            if (r.Opaque)
                filters.Add($"drawbox=x={x}:y={y}:w={right-x}:h={bottom-y}:color=black:t=fill:replace=1:{enable}");
            else if (r.IsFullFrame)
                filters.Add(blur);
            else
            {
                string id = prefix + filters.Count;
                filters.Add($"split[{id}base][{id}src];[{id}src]crop={right-x}:{bottom-y}:{x}:{y}:exact=1,{blur}[{id}fx];" +
                            $"[{id}base][{id}fx]overlay=x={x}:y={y}:format=auto:{enable}");
            }
        }
        return string.Join(',', filters);
    }

    public static string BuildAtTimestamp(IReadOnlyList<BlurRegion> regions, VideoStreamInfo video,
        double positionSec, string prefix = "blur")
    {
        var filters = new List<string>();
        int w = video.DisplayWidth, h = video.DisplayHeight;
        foreach (var r in regions)
        {
            r.Validate();
            if (positionSec < r.StartSec || positionSec >= r.EndSec) continue;
            if (w < 2 || h < 2) throw new InvalidOperationException("Неизвестны размеры кадра.");

            int x = Math.Min(w - 2, (int)Math.Floor(r.X * w)) & ~1;
            int y = Math.Min(h - 2, (int)Math.Floor(r.Y * h)) & ~1;
            int right = Math.Min(w, ((int)Math.Ceiling((r.X + r.Width) * w) + 1) & ~1);
            int bottom = Math.Min(h, ((int)Math.Ceiling((r.Y + r.Height) * h) + 1) & ~1);
            string blur = $"gblur=sigma={F(Math.Max(1, r.Strength * Math.Min(w, h) / 1080d))}:steps=3";
            if (r.Opaque)
                filters.Add($"drawbox=x={x}:y={y}:w={right - x}:h={bottom - y}:color=black:t=fill:replace=1");
            else if (r.IsFullFrame)
                filters.Add(blur);
            else
            {
                string id = prefix + filters.Count;
                filters.Add($"split[{id}base][{id}src];[{id}src]crop={right - x}:{bottom - y}:{x}:{y}:exact=1,{blur}[{id}fx];" +
                            $"[{id}base][{id}fx]overlay=x={x}:y={y}:format=auto");
            }
        }
        return string.Join(',', filters);
    }
}
