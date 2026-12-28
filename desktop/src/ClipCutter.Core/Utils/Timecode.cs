using System.Globalization;

namespace ClipCutter.Core.Utils;

public static class Timecode
{

    /// <summary>
    /// Parses time strings like "3:25", "01:02:15.5", "205.5", "205,25" into seconds.
    /// Returns null if input is null/whitespace; throws FormatException if invalid.
    /// </summary>
    public static double? ParseToSeconds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim().Replace(',', '.');

        if (!trimmed.Contains(':'))
        {
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var rawSec) && rawSec >= 0)
                return rawSec;
            throw new FormatException($"Invalid timecode: '{value}'");
        }

        var parts = trimmed.Split(':');
        if (parts.Length is < 2 or > 3)
            throw new FormatException($"Invalid timecode: '{value}'");

        double total = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var part) || part < 0)
                throw new FormatException($"Invalid timecode segment '{parts[i]}' in '{value}'");

            if (i > 0 && part >= 60)
                throw new FormatException($"Timecode segment '{parts[i]}' must be < 60 in '{value}'");

            total = total * 60 + part;
        }

        return total;
    }

    public static bool TryParse(string? value, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            var parsed = ParseToSeconds(value);
            if (!parsed.HasValue) return false;
            seconds = parsed.Value;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Format(double seconds, bool includeFraction = false)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var totalSeconds = Math.Floor(seconds);
        var frac = seconds - totalSeconds;
        var hours = (int)(totalSeconds / 3600);
        var mins = (int)((totalSeconds % 3600) / 60);
        var secs = (int)(totalSeconds % 60);

        var fracStr = includeFraction ? $".{(int)Math.Floor(frac * 100):00}" : "";
        return hours > 0
            ? $"{hours}:{mins:00}:{secs:00}{fracStr}"
            : $"{mins:00}:{secs:00}{fracStr}";
    }

    public static string FormatTag(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        var rounded = (int)Math.Round(seconds);
        var hours = rounded / 3600;
        var mins = (rounded % 3600) / 60;
        var secs = rounded % 60;
        return hours > 0
            ? $"{hours}h{mins:00}m{secs:00}s"
            : $"{mins:00}m{secs:00}s";
    }

    public static string SanitizeFileName(string name) =>
        PathSafety.SanitizeFileName(name);
}
