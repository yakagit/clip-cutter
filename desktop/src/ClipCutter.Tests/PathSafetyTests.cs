using ClipCutter.Core.Utils;
using Xunit;

namespace ClipCutter.Tests;

public sealed class PathSafetyTests
{
    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul", "_nul")]
    [InlineData("PRN.mp4", "_PRN.mp4")]
    [InlineData("COM1", "_COM1")]
    [InlineData("lpt9.mkv", "_lpt9.mkv")]
    [InlineData("aux", "_aux")]
    public void SanitizeFileName_ProtectsWindowsReservedNames(string input, string expected)
    {
        var actual = PathSafety.SanitizeFileName(input);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("../../evil/clip")]
    [InlineData(@"..\..\Windows\System32\cmd")]
    [InlineData("a/../b/../../c")]
    public void SanitizeFileName_PreventsPathTraversal(string input)
    {
        var actual = PathSafety.SanitizeFileName(input);
        Assert.DoesNotContain("..", actual);
        Assert.DoesNotContain('/', actual);
        Assert.DoesNotContain('\\', actual);
        Assert.DoesNotContain(':', actual);
    }

    [Fact]
    public void SanitizeFileName_StripsTrailingDotsAndControlChars()
    {
        var actual = PathSafety.SanitizeFileName("clip\0\n\tname...   ");
        Assert.False(actual.EndsWith('.'));
        Assert.False(actual.EndsWith(' '));
        Assert.DoesNotContain('\0', actual);
        Assert.DoesNotContain('\n', actual);
    }

    [Fact]
    public void MakeUniqueOutputPath_AvoidsBatchQueueAndDiskCollisions()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_paths_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var existingOnDisk = Path.Combine(tempDir, "highlight.mp4");
            File.WriteAllText(existingOnDisk, "stub");

            var queue = new List<string>();

            // First queued item skips highlight.mp4 (on disk) -> highlight_2.mp4
            var first = PathSafety.MakeUniqueOutputPath(tempDir, "highlight", ".mp4", queue);
            Assert.Equal("highlight_2.mp4", Path.GetFileName(first));
            queue.Add(first);

            // Second queued item skips both disk and queued highlight_2.mp4 -> highlight_3.mp4
            var second = PathSafety.MakeUniqueOutputPath(tempDir, "highlight", ".mp4", queue);
            Assert.Equal("highlight_3.mp4", Path.GetFileName(second));
            queue.Add(second);

            // Third queued item -> highlight_4.mp4
            var third = PathSafety.MakeUniqueOutputPath(tempDir, "highlight", ".mp4", queue);
            Assert.Equal("highlight_4.mp4", Path.GetFileName(third));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MakeUniqueOutputPath_EnforcesMaxPathAndStaysInsideDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_maxpath_{Guid.NewGuid():N}");
        var veryLongName = new string('a', 300);

        var path = PathSafety.MakeUniqueOutputPath(tempDir, veryLongName, ".mp4", maxFullPathLength: 240);

        Assert.True(path.Length <= 240, $"Path length {path.Length} exceeded safe cap 240");
        Assert.True(PathSafety.IsPathInsideDirectory(path, tempDir));
        Assert.EndsWith(".mp4", path, StringComparison.OrdinalIgnoreCase);
    }
}
