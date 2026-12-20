using VideoLoop.Prep;
using Xunit;

namespace VideoLoop.Prep.Tests;

public class TimeTextTests
{
    [Theory]
    [InlineData("600", 600.0)]
    [InlineData("90.5", 90.5)]
    [InlineData("0", 0.0)]
    [InlineData(" 45 ", 45.0)]
    [InlineData("10m", 600.0)]
    [InlineData("10M", 600.0)]
    [InlineData("1m30s", 90.0)]
    [InlineData("1h", 3600.0)]
    [InlineData("1h5m", 3900.0)]
    [InlineData("1h2m3s", 3723.0)]
    [InlineData("2.5m", 150.0)]
    [InlineData("45s", 45.0)]
    [InlineData("10:00", 600.0)]
    [InlineData("09:05", 545.0)]
    [InlineData("9:59.5", 599.5)]
    [InlineData("1:02:03", 3723.0)]
    [InlineData("00:10:00", 600.0)]
    [InlineData("90:00", 5400.0)]
    public void TimesAreParsed(string text, double expected)
    {
        Assert.Equal(expected, TimeText.Parse(text), 6);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("1e3")]
    [InlineData("10x")]
    [InlineData("30s1m")]
    [InlineData("1m1m")]
    [InlineData("10:75")]
    [InlineData("1:75:00")]
    [InlineData("1:2:3:4")]
    [InlineData(":30")]
    [InlineData("10:")]
    [InlineData("1,5")]
    public void BadTimesThrow(string text)
    {
        Assert.Throws<ArgumentException>(() => TimeText.Parse(text));
    }

    [Fact]
    public void HugeNumberIsNotATime()
    {
        Assert.Throws<ArgumentException>(() => TimeText.Parse(new string('9', 400)));
    }

    [Theory]
    [InlineData(0.0, false, "00:00")]
    [InlineData(602.0, false, "10:02")]
    [InlineData(2352.4, false, "39:12")]
    [InlineData(59.6, false, "01:00")]
    [InlineData(4500.0, false, "75:00")]
    [InlineData(3723.0, true, "1:02:03")]
    [InlineData(600.0, true, "0:10:00")]
    public void TimesAreFormatted(double seconds, bool withHours, string expected)
    {
        Assert.Equal(expected, TimeText.Format(seconds, withHours));
    }
}
