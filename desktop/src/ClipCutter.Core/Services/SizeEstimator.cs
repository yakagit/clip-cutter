using ClipCutter.Core.Models;

namespace ClipCutter.Core.Services;

public static class SizeEstimator
{
    public static SizeEstimate Estimate(VideoInfo source, ExportOptions options)
    {
        var duration = Math.Max(0.1, options.ResolveEffectiveDurationSec());
        var ratio = source.DurationSec > 0 ? Math.Clamp(duration / source.DurationSec, 0.001, 1.0) : 1.0;
        var rawCutMB = Math.Round(source.SizeMB * ratio, 1);

        if (options.Container == OutputContainer.Gif)
        {
            var estGif = Math.Max(0.3, Math.Round((2500.0 * duration) / 8192.0, 1));
            return new SizeEstimate(rawCutMB, Math.Round(estGif * 0.6, 1), Math.Round(estGif * 1.5, 1), estGif, 2500, 0, source.Video.DisplayHeight,
                $"Исходный отрезок: ~{rawCutMB:0.#} МБ → GIF (~{estGif * 0.6:0.#}–{estGif * 1.5:0.#} МБ)");
        }

        if ((!options.OptimizeSize && options.UseStreamCopy && options.VideoCodec == OutputVideoCodec.Auto)
            || options.VideoCodec is OutputVideoCodec.StreamCopy or OutputVideoCodec.HybridCopyVideoMixAudio)
        {
            var label = options.VideoCodec == OutputVideoCodec.HybridCopyVideoMixAudio ? "Copy видео + микс аудио" : "Без сжатия";
            return new SizeEstimate(
                RawCutMB: rawCutMB,
                EstimatedMinMB: Math.Round(rawCutMB * 0.96, 1),
                EstimatedMaxMB: Math.Round(rawCutMB * 1.04, 1),
                EstimatedMidMB: rawCutMB,
                TargetVideoKbps: (int)Math.Round(source.BitrateMbps * 1000),
                AudioKbps: 0,
                EffectiveHeight: source.Video.DisplayHeight,
                SummaryText: $"Исходный отрезок: ~{rawCutMB:0.#} МБ → {label} (~{rawCutMB:0.#} МБ)");
        }

        var targetH = ExportArgumentBuilder.ComputeTargetHeight(
            source.Video.Height, options, duration, out var targetVideoKbps, out var audioKbps);

        var outAudioStreams = AudioTrackGraphBuilder.EstimateOutputAudioStreamCount(source, options);
        var effAudioKbps = outAudioStreams * audioKbps;

        if (options.OptimizeSize && options.TargetSizeMB > 0)
        {
            var assessment = ExportArgumentBuilder.AssessTargetSize(source, options);
            var resNote = targetH < source.Video.Height ? $" (авто {targetH}p)" : "";
            if (!assessment.IsReachable)
            {
                var floorMB = assessment.MinimumReachableMB;
                return new SizeEstimate(
                    RawCutMB: rawCutMB,
                    EstimatedMinMB: Math.Round(floorMB * 0.9, 2),
                    EstimatedMaxMB: Math.Round(floorMB * 1.15, 2),
                    EstimatedMidMB: floorMB,
                    TargetVideoKbps: assessment.TargetVideoKbps,
                    AudioKbps: assessment.AudioKbps,
                    EffectiveHeight: targetH,
                    SummaryText: $"⚠ Цель {options.TargetSizeMB:0.#} МиБ слишком мала для {duration:0.#} с (минимум ~{floorMB:0.##} МиБ)");
            }

            var est = Math.Round(options.TargetSizeMB * 0.95, 2);
            var min = Math.Round(options.TargetSizeMB * 0.85, 2);
            var max = Math.Round(options.TargetSizeMB, 2);
            return new SizeEstimate(
                RawCutMB: rawCutMB,
                EstimatedMinMB: min,
                EstimatedMaxMB: max,
                EstimatedMidMB: est,
                TargetVideoKbps: assessment.TargetVideoKbps,
                AudioKbps: assessment.AudioKbps,
                EffectiveHeight: targetH,
                SummaryText: $"Исходный отрезок: ~{rawCutMB:0.#} МиБ → Целевой размер ~{options.TargetSizeMB:0.#} МиБ{resNote}");
        }

        // Preset-based VBR estimation scaled by resolution & framerate
        var baseVideoKbps = !options.OptimizeSize
            ? 12500.0
            : options.Preset switch
            {
                ExportPreset.Compact1080p => 3800.0,
                ExportPreset.HighQuality => 9800.0,
                ExportPreset.HevcNvenc => 4300.0,
                ExportPreset.Av1Nvenc => 3500.0,
                ExportPreset.X264Cpu => 5200.0,
                _ => 6000.0
            };

        // Adjust for resolution relative to 1440p (or 1080p for Compact1080p)
        var refHeight = options.Preset == ExportPreset.Compact1080p ? 1080.0 : 1440.0;
        var heightFactor = Math.Clamp(Math.Pow(Math.Max(targetH, 360) / refHeight, 1.45), 0.35, 1.6);
        var fpsFactor = source.Video.Fps > 45 ? 1.0 : 0.72;

        // Don't estimate higher than source bitrate * 1.1
        var sourceVideoKbps = Math.Max(400.0, source.BitrateMbps * 1000.0);
        var estVideoKbps = Math.Min(sourceVideoKbps * 1.05, baseVideoKbps * heightFactor * fpsFactor);
        var totalKbps = estVideoKbps + effAudioKbps;
        var estMidMB = Math.Round((totalKbps * duration) / 8192.0, 1);
        var estMinMB = Math.Max(0.2, Math.Round(estMidMB * 0.78, 1));
        var estMaxMB = Math.Max(estMinMB + 0.2, Math.Round(estMidMB * 1.22, 1));

        return new SizeEstimate(
            RawCutMB: rawCutMB,
            EstimatedMinMB: estMinMB,
            EstimatedMaxMB: estMaxMB,
            EstimatedMidMB: estMidMB,
            TargetVideoKbps: (int)Math.Round(estVideoKbps),
            AudioKbps: effAudioKbps,
            EffectiveHeight: targetH,
            SummaryText: $"Исходный отрезок: ~{rawCutMB:0.#} МБ → Оценка: ~{estMinMB:0.#}–{estMaxMB:0.#} МБ");
    }
}
