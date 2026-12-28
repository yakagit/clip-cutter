using ClipCutter.Core.Services;
using Xunit;

namespace ClipCutter.Tests;

public sealed class AppLoggerTests
{
    [Fact]
    public void AppLogger_WritesRotatesAndReadsRecentLogs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_logs_{Guid.NewGuid():N}");
        try
        {
            AppLogger.Initialize(tempDir, maxFileBytes: 4096, maxFiles: 3);

            for (var i = 0; i < 60; i++)
            {
                AppLogger.Info("UnitTest", $"Log entry number {i} with padding payload {new string('x', 80)}");
            }

            AppLogger.Error("UnitTest", "Sample error entry", new InvalidOperationException("Boom"));

            var logFiles = Directory.GetFiles(tempDir, "clipcutter-*.log");
            Assert.NotEmpty(logFiles);
            Assert.True(logFiles.Length <= 4, $"Expected rotated log count bounded, got {logFiles.Length}");

            var recent = AppLogger.GetRecentLogs(50);
            Assert.Contains("Sample error entry", recent);
            Assert.Contains("InvalidOperationException: Boom", recent);
        }
        finally
        {
            // Restore default logger directory
            AppLogger.Initialize();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
