namespace ClipCutter.Core.Utils;

public sealed record TimeRange(double StartSec, double EndSec)
{
    public double DurationSec => Math.Max(0, EndSec - StartSec);
}

/// <summary>
/// Pure timeline range arithmetic for keeping or cutting out arbitrary ranges (including middle cuts)
/// without modifying the original source media.
/// </summary>
public static class TimelineRangeMath
{
    public const double MinSegmentSec = 0.05;

    public static IReadOnlyList<TimeRange> NormalizeRanges(IEnumerable<TimeRange> ranges, double totalDuration)
    {
        if (totalDuration <= 0)
            return Array.Empty<TimeRange>();

        var clamped = ranges
            .Select(r => new TimeRange(Math.Clamp(r.StartSec, 0, totalDuration), Math.Clamp(r.EndSec, 0, totalDuration)))
            .Where(r => r.EndSec - r.StartSec >= 0.01)
            .OrderBy(r => r.StartSec)
            .ToList();

        if (clamped.Count <= 1)
            return clamped;

        var merged = new List<TimeRange>(clamped.Count) { clamped[0] };
        for (var i = 1; i < clamped.Count; i++)
        {
            var prev = merged[^1];
            var cur = clamped[i];
            if (cur.StartSec <= prev.EndSec + 0.015)
            {
                merged[^1] = new TimeRange(prev.StartSec, Math.Max(prev.EndSec, cur.EndSec));
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }

    public static IReadOnlyList<TimeRange> ComputeKeptSegments(
        double totalDuration,
        double keepStart,
        double keepEnd,
        IEnumerable<TimeRange>? cutRanges)
    {
        if (totalDuration <= 0.01)
            return Array.Empty<TimeRange>();

        var start = Math.Clamp(keepStart, 0, totalDuration);
        var end = Math.Clamp(keepEnd, start, totalDuration);
        if (end - start < 0.01)
            return Array.Empty<TimeRange>();

        var cuts = cutRanges is null ? Array.Empty<TimeRange>() : NormalizeRanges(cutRanges, totalDuration);
        var result = new List<TimeRange>();
        var cursor = start;

        foreach (var cut in cuts)
        {
            if (cut.EndSec <= cursor) continue;
            if (cut.StartSec >= end) break;

            if (cut.StartSec > cursor + 0.01)
                result.Add(new TimeRange(cursor, Math.Min(cut.StartSec, end)));

            cursor = Math.Max(cursor, cut.EndSec);
            if (cursor >= end) break;
        }

        if (end - cursor > 0.01)
            result.Add(new TimeRange(cursor, end));

        return result;
    }

    public static bool TryRemoveRange(
        double totalDuration,
        double currentKeepStart,
        double currentKeepEnd,
        IReadOnlyList<TimeRange> existingCuts,
        double removeStart,
        double removeEnd,
        out double newKeepStart,
        out double newKeepEnd,
        out IReadOnlyList<TimeRange> newCuts,
        out double splicePointSec,
        out string? error)
    {
        newKeepStart = currentKeepStart;
        newKeepEnd = currentKeepEnd;
        newCuts = existingCuts;
        splicePointSec = removeStart;
        error = null;

        var rStart = Math.Clamp(removeStart, 0, totalDuration);
        var rEnd = Math.Clamp(removeEnd, 0, totalDuration);
        if (rEnd - rStart < MinSegmentSec)
        {
            error = "Выделенный участок слишком короткий для удаления.";
            return false;
        }

        var candidateCuts = new List<TimeRange>(existingCuts.Count + 1);
        candidateCuts.AddRange(existingCuts);
        candidateCuts.Add(new TimeRange(rStart, rEnd));

        var kept = ComputeKeptSegments(totalDuration, currentKeepStart, currentKeepEnd, candidateCuts);
        var totalKept = kept.Sum(s => s.DurationSec);
        if (kept.Count == 0 || totalKept < MinSegmentSec)
        {
            error = "Нельзя удалить весь ролик целиком — оставьте хотя бы один фрагмент.";
            return false;
        }

        newKeepStart = kept[0].StartSec;
        newKeepEnd = kept[^1].EndSec;

        // Keep only interior cuts strictly between newKeepStart and newKeepEnd
        var interiorCuts = new List<TimeRange>();
        for (var i = 1; i < kept.Count; i++)
        {
            interiorCuts.Add(new TimeRange(kept[i - 1].EndSec, kept[i].StartSec));
        }

        newCuts = NormalizeRanges(interiorCuts, totalDuration);
        splicePointSec = rStart;
        return true;
    }
}
