using System.Diagnostics;
using System.Text;

namespace ClipCutter.Core.Services;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

/// <summary>
/// Thread-safe rotating file logger writing to %LocalAppData%\ClipCutter\logs\.
/// Never throws on I/O failures so logging cannot crash the application.
/// </summary>
public static class AppLogger
{
    private static readonly Lock SyncLock = new();
    private static string _logDirectory = GetDefaultLogDirectory();
    private static long _maxFileBytes = 5L * 1024 * 1024;
    private static int _maxFiles = 10;

    public static string LogDirectory
    {
        get
        {
            lock (SyncLock)
                return _logDirectory;
        }
    }

    public static string CurrentLogPath
    {
        get
        {
            lock (SyncLock)
                return GetDailyLogPath(_logDirectory, DateTime.Now);
        }
    }

    public static void Initialize(string? customLogDirectory = null, long maxFileBytes = 5L * 1024 * 1024, int maxFiles = 10)
    {
        lock (SyncLock)
        {
            _logDirectory = string.IsNullOrWhiteSpace(customLogDirectory)
                ? GetDefaultLogDirectory()
                : Path.GetFullPath(customLogDirectory);
            _maxFileBytes = Math.Max(4096, maxFileBytes);
            _maxFiles = Math.Max(2, maxFiles);

            try
            {
                Directory.CreateDirectory(_logDirectory);
                PruneOldLogsUnsafe();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AppLogger] Failed to initialize log dir: {ex.Message}");
            }
        }
    }

    public static void Debug(string context, string message) => Write(LogLevel.Debug, context, message, null);
    public static void Info(string context, string message) => Write(LogLevel.Info, context, message, null);
    public static void Warn(string context, string message, Exception? ex = null) => Write(LogLevel.Warn, context, message, ex);
    public static void Error(string context, string message, Exception? ex = null) => Write(LogLevel.Error, context, message, ex);

    public static void Write(LogLevel level, string context, string message, Exception? ex = null)
    {
        var now = DateTime.Now;
        var sb = new StringBuilder(256);
        sb.Append('[').Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ");
        sb.Append('[').Append(level.ToString().ToUpperInvariant()).Append("] ");
        sb.Append('[').Append(string.IsNullOrWhiteSpace(context) ? "App" : context).Append("] ");
        sb.Append(message);

        if (ex is not null)
        {
            sb.AppendLine();
            sb.Append("  Exception: ").Append(ex.GetType().FullName).Append(": ").Append(ex.Message);
            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                sb.AppendLine();
                sb.Append(ex.StackTrace);
            }
            var inner = ex.InnerException;
            while (inner is not null)
            {
                sb.AppendLine();
                sb.Append("  ---> Inner: ").Append(inner.GetType().FullName).Append(": ").Append(inner.Message);
                inner = inner.InnerException;
            }
        }

        sb.AppendLine();
        var line = sb.ToString();

        lock (SyncLock)
        {
            try
            {
                Directory.CreateDirectory(_logDirectory);
                var path = GetDailyLogPath(_logDirectory, now);
                RotateIfOversizedUnsafe(path, now);
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch (Exception ioEx)
            {
                System.Diagnostics.Debug.WriteLine($"[AppLogger] Write failed: {ioEx.Message} | Original: {line}");
            }
        }
    }

    public static string GetRecentLogs(int maxLines = 150)
    {
        maxLines = Math.Clamp(maxLines, 10, 2000);
        lock (SyncLock)
        {
            try
            {
                if (!Directory.Exists(_logDirectory))
                    return string.Empty;

                var files = Directory.GetFiles(_logDirectory, "clipcutter-*.log")
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(2)
                    .ToList();

                if (files.Count == 0)
                    return string.Empty;

                var collected = new List<string>(maxLines);
                foreach (var file in files)
                {
                    using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    var allLines = new List<string>();
                    while (sr.ReadLine() is { } l)
                        allLines.Add(l);

                    var needed = maxLines - collected.Count;
                    var slice = allLines.Count <= needed
                        ? allLines
                        : allLines.GetRange(allLines.Count - needed, needed);

                    collected.InsertRange(0, slice);
                    if (collected.Count >= maxLines)
                        break;
                }

                return string.Join(Environment.NewLine, collected);
            }
            catch (Exception ex)
            {
                return $"[Не удалось прочитать лог-файл: {ex.Message}]";
            }
        }
    }

    private static string GetDefaultLogDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : Path.Combine(localAppData, "ClipCutter", "logs");
    }

    private static string GetDailyLogPath(string dir, DateTime now) =>
        Path.Combine(dir, $"clipcutter-{now:yyyy-MM-dd}.log");

    private static void RotateIfOversizedUnsafe(string activePath, DateTime now)
    {
        if (!File.Exists(activePath)) return;
        var fi = new FileInfo(activePath);
        if (fi.Length < _maxFileBytes) return;

        var archivedName = $"clipcutter-{now:yyyy-MM-dd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.log";
        var archivedPath = Path.Combine(_logDirectory, archivedName);
        File.Move(activePath, archivedPath, overwrite: true);
        PruneOldLogsUnsafe();
    }

    private static void PruneOldLogsUnsafe()
    {
        if (!Directory.Exists(_logDirectory)) return;
        var files = Directory.GetFiles(_logDirectory, "clipcutter-*.log")
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        for (var i = _maxFiles; i < files.Count; i++)
        {
            try
            {
                files[i].Delete();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AppLogger] Failed to prune {files[i].Name}: {ex.Message}");
            }
        }
    }
}
