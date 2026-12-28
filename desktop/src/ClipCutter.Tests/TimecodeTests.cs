using ClipCutter.Core.Utils;
using Xunit;

namespace ClipCutter.Tests;

public sealed class TimecodeTests
{
    [Theory]
    [InlineData("0", 0)]
    [InlineData("45", 45)]
    [InlineData("205.5", 205.5)]
    [InlineData("205,25", 205.25)]
    [InlineData("3:25", 205)]
    [InlineData("03:25.5", 205.5)]
    [InlineData("1:02:15", 3735)]
    [InlineData("1:02:15.25", 3735.25)]
    public void ParseToSeconds_ValidInputs_ReturnsExpected(string input, double expected)
    {
        var actual = Timecode.ParseToSeconds(input);
        Assert.NotNull(actual);
        Assert.Equal(expected, actual.Value, precision: 3);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseToSeconds_Empty_ReturnsNull(string? input)
    {
        Assert.Null(Timecode.ParseToSeconds(input));
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("1:75")]
    [InlineData("abc")]
    [InlineData("1:2:3:4")]
    public void ParseToSeconds_Invalid_ThrowsFormatException(string input)
    {
        Assert.Throws<FormatException>(() => Timecode.ParseToSeconds(input));
    }

    [Theory]
    [InlineData(0, false, "00:00")]
    [InlineData(205, false, "03:25")]
    [InlineData(205.5, true, "03:25.50")]
    [InlineData(3735, false, "1:02:15")]
    public void Format_FormatsCorrectly(double seconds, bool frac, string expected)
    {
        Assert.Equal(expected, Timecode.Format(seconds, frac));
    }

    [Fact]
    public void SanitizeFileName_ReplacesInvalidCharacters()
    {
        var result = Timecode.SanitizeFileName("my:clip*test?.mp4");
        Assert.DoesNotContain(':', result);
        Assert.DoesNotContain('*', result);
        Assert.DoesNotContain('?', result);
    }
}
