using System.Text;

namespace ClipCutter.Core.Utils;

/// <summary>
/// Safe filename sanitization, Windows reserved device name protection,
/// MAX_PATH guarding, path-traversal prevention, and collision-free unique output paths.
/// </summary>
public static class PathSafety
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Sanitizes an arbitrary string into a single safe Windows file name (no directory separators,
    /// no traversal, no control chars, no reserved device names).
    /// </summary>
    public static string SanitizeFileName(string? name, string fallback = "clip", int maxLength = 120)
    {
        maxLength = Math.Clamp(maxLength, 8, 200);
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        var trimmed = name.Trim();
        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (ch < 0x20 || ch == '/' || ch == '\\' || ch == ':' || Array.IndexOf(InvalidFileNameChars, ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString();

        // Neutralize path traversal tokens like ".."
        while (cleaned.Contains("..", StringComparison.Ordinal))
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);

        // Trim leading/trailing whitespace and trailing dots (Windows strips trailing dots/spaces)
        cleaned = cleaned.Trim().TrimEnd('.', ' ').TrimStart('.');

        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = fallback;

        // Guard against Windows reserved device names (including "CON.mp4", "nul.txt", etc.)
        var dotIndex = cleaned.IndexOf('.');
        var stem = dotIndex >= 0 ? cleaned[..dotIndex] : cleaned;
        if (WindowsReservedNames.Contains(stem.TrimEnd()))
        {
            cleaned = "_" + cleaned;
        }

        if (cleaned.Length > maxLength)
        {
            cleaned = cleaned[..maxLength].TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(cleaned))
                cleaned = fallback;
        }

        return cleaned;
    }

    public static string NormalizeExtension(string? extension, string fallback = ".mp4")
    {
        if (string.IsNullOrWhiteSpace(extension))
            return fallback;

        var ext = extension.Trim().TrimStart('.');
        var sb = new StringBuilder(ext.Length + 1);
        sb.Append('.');
        foreach (var ch in ext)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.Length <= 1 ? fallback : sb.ToString();
    }

    /// <summary>
    /// Generates a guaranteed-unique, MAX_PATH-safe, traversal-safe output file path inside <paramref name="directory"/>,
    /// avoiding collisions with both existing files on disk and already-queued <paramref name="reservedPaths"/>.
    /// </summary>
    public static string MakeUniqueOutputPath(
        string directory,
        string baseName,
        string extension = ".mp4",
        IEnumerable<string>? reservedPaths = null,
        int maxFullPathLength = 240)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Выходная папка не указана.", nameof(directory));

        var targetDir = Path.GetFullPath(directory);
        var ext = NormalizeExtension(extension);
        var safeBase = SanitizeFileName(baseName);

        // Strip matching extension if caller passed baseName that already ends with ext
        if (safeBase.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && safeBase.Length > ext.Length)
        {
            safeBase = SanitizeFileName(safeBase[..^ext.Length]);
        }

        // Enforce MAX_PATH headroom (reserve 12 chars for "_999" or "_HHmmss_xxxx" + separator)
        const int suffixReserve = 14;
        var dirPrefixLen = targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1;
        var maxBaseLen = maxFullPathLength - dirPrefixLen - ext.Length - suffixReserve;
        if (maxBaseLen < 4)
            maxBaseLen = 4;

        if (safeBase.Length > maxBaseLen)
        {
            safeBase = SanitizeFileName(safeBase[..maxBaseLen], fallback: "clip", maxLength: maxBaseLen);
        }

        var reservedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (reservedPaths is not null)
        {
            foreach (var p in reservedPaths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                try { reservedSet.Add(Path.GetFullPath(p)); }
                catch (Exception ex) { ClipCutter.Core.Services.AppLogger.Debug("PathSafety", $"Skipping malformed reserved path '{p}': {ex.Message}"); }
            }
        }

        bool IsAvailable(string candidate) =>
            !File.Exists(candidate) && !reservedSet.Contains(candidate);

        string VerifyAndReturn(string candidate)
        {
            var full = Path.GetFullPath(candidate);
            if (!IsPathInsideDirectory(full, targetDir))
                throw new InvalidOperationException($"Небезопасный выходной путь вне целевой папки: {full}");
            return full;
        }

        var primary = Path.Combine(targetDir, $"{safeBase}{ext}");
        if (IsAvailable(primary))
            return VerifyAndReturn(primary);

        for (var i = 2; i < 10000; i++)
        {
            var numbered = Path.Combine(targetDir, $"{safeBase}_{i}{ext}");
            if (IsAvailable(numbered))
                return VerifyAndReturn(numbered);
        }

        var fallbackUnique = Path.Combine(targetDir, $"{safeBase}_{DateTime.Now:HHmmss}_{Guid.NewGuid().ToString("N")[..4]}{ext}");
        return VerifyAndReturn(fallbackUnique);
    }

    public static bool IsPathInsideDirectory(string filePath, string directoryPath)
    {
        var fullFile = Path.GetFullPath(filePath);
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullFile.StartsWith(fullDir, comparison);
    }

    /// <summary>
    /// Creates a unique temporary output path in the same directory as <paramref name="targetOutputPath"/>
    /// while preserving the container file extension (required by FFmpeg muxer auto-detection and atomic same-volume moves).
    /// </summary>
    public static string CreateUniqueTempOutputPath(string targetOutputPath)
    {
        var fullTarget = Path.GetFullPath(targetOutputPath);
        var dir = Path.GetDirectoryName(fullTarget) ?? AppContext.BaseDirectory;
        var ext = NormalizeExtension(Path.GetExtension(fullTarget), ".mp4");
        var tempName = $".clipcutter_tmp_{Guid.NewGuid():N}{ext}";
        return Path.Combine(dir, tempName);
    }

    /// <summary>
    /// Atomically publishes <paramref name="tempFilePath"/> to <paramref name="preferredOutputPath"/>
    /// without ever overwriting an existing file. If a competing file already exists or appears concurrently,
    /// automatically chooses a collision-free numbered suffix in the same directory.
    /// </summary>
    public static string MoveTempToNonOverwritingPath(string tempFilePath, string preferredOutputPath)
    {
        var fullTemp = Path.GetFullPath(tempFilePath);
        var fullPreferred = Path.GetFullPath(preferredOutputPath);
        var dir = Path.GetDirectoryName(fullPreferred) ?? AppContext.BaseDirectory;
        var ext = Path.GetExtension(fullPreferred);
        var baseName = Path.GetFileNameWithoutExtension(fullPreferred);

        if (TryMoveNoOverwrite(fullTemp, fullPreferred))
            return fullPreferred;

        for (var i = 2; i < 10000; i++)
        {
            var candidate = Path.Combine(dir, $"{baseName}_{i}{ext}");
            if (!File.Exists(candidate) && TryMoveNoOverwrite(fullTemp, candidate))
                return candidate;
        }

        for (var attempt = 0; attempt < 20; attempt++)
        {
            var fallback = Path.Combine(dir, $"{baseName}_{DateTime.Now:HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
            if (TryMoveNoOverwrite(fullTemp, fallback))
                return fallback;
        }

        throw new IOException($"Не удалось сохранить выходной файл без перезаписи в '{dir}'.");
    }

    private static bool TryMoveNoOverwrite(string sourcePath, string destinationPath)
    {
        if (File.Exists(destinationPath))
            return false;

        try
        {
            File.Move(sourcePath, destinationPath, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(destinationPath))
        {
            return false;
        }
    }
}
