using VideoLoop.Prep;
using Xunit;

namespace VideoLoop.Prep.Tests;

public class FrameRateTests
{
    [Fact]
    public void FullHd60StaysAt60()
    {
        // The user's clip: 1920x1080 at 60 fps. It used to become 30 fps; the Pi 4 can play 1080p60, so it stays.
        (double fps, string expr) = FrameRate.Choose(60.0, "60/1", 1920, 1080, null);

        Assert.Equal(60.0, fps);
        Assert.Equal("60/1", expr);
    }

    [Fact]
    public void FullHd30StaysAt30()
    {
        (double fps, string expr) = FrameRate.Choose(30.0, "30/1", 1920, 1080, null);

        Assert.Equal(30.0, fps);
        Assert.Equal("30/1", expr);
    }

    [Fact]
    public void Ntsc5994IsKeptAsTheExactFraction()
    {
        // 59.94 is below the 60 cap, so the exact fraction goes to ffmpeg's fps filter, not a rounded number.
        (double fps, string expr) = FrameRate.Choose(60000.0 / 1001.0, "60000/1001", 1920, 1080, null);

        Assert.Equal(60000.0 / 1001.0, fps);
        Assert.Equal("60000/1001", expr);
    }

    [Fact]
    public void FourK60IsCappedAt30()
    {
        // Above 1080p the old 30 fps cap still applies.
        (double fps, string expr) = FrameRate.Choose(60.0, "60/1", 3840, 2160, null);

        Assert.Equal(30.0, fps);
        Assert.Equal("30", expr);
    }

    [Fact]
    public void HighFrameRate720pIsCappedAt60()
    {
        (double fps, string expr) = FrameRate.Choose(120.0, "120/1", 1280, 720, null);

        Assert.Equal(60.0, fps);
        Assert.Equal("60", expr);
    }

    [Fact]
    public void PortraitFullHdCountsAs1080p()
    {
        (double fps, _) = FrameRate.Choose(60.0, "60/1", 1080, 1920, null);

        Assert.Equal(60.0, fps);
    }

    [Fact]
    public void WiderThanFullHdIsCappedAt30()
    {
        // 2560x1080 (ultrawide) has a long side above 1920, so it is not "1080p or smaller".
        (double fps, _) = FrameRate.Choose(60.0, "60/1", 2560, 1080, null);

        Assert.Equal(30.0, fps);
    }

    [Fact]
    public void RateJustAboveTheCapIsKeptWithinTolerance()
    {
        // A variable frame rate clip measured at 60.2 is "60" and is not resampled.
        (double fps, string expr) = FrameRate.Choose(60.2, "301/5", 1920, 1080, null);

        Assert.Equal(60.2, fps);
        Assert.Equal("301/5", expr);
    }

    [Theory]
    [InlineData(60.0, "60/1", 1920, 1080, 30.0, "30")]
    [InlineData(30.0, "30/1", 1920, 1080, 24.0, "24")]
    [InlineData(60.0, "60/1", 3840, 2160, 60.0, "60")]
    [InlineData(120.0, "120/1", 1280, 720, 90.0, "90")]
    [InlineData(60.0, "60/1", 1920, 1080, 29.97, "29.97")]
    public void ExplicitFpsWins(double source, string sourceText, int width, int height, double requested, string expectedExpr)
    {
        (double fps, string expr) = FrameRate.Choose(source, sourceText, width, height, requested);

        Assert.Equal(requested, fps);
        Assert.Equal(expectedExpr, expr);
    }

    [Fact]
    public void FpsOptionIsParsed()
    {
        Opt o = Opt.Parse(new[] { "--input", "clip.mp4", "--fps", "24" });

        Assert.Equal(24.0, o.Fps);
    }

    [Fact]
    public void FpsOptionDefaultsToNone()
    {
        Opt o = Opt.Parse(new[] { "--input", "clip.mp4" });

        Assert.Null(o.Fps);
    }

    [Fact]
    public void FpsOptionMustBePositive()
    {
        Assert.Throws<ArgumentException>(() => Opt.Parse(new[] { "--fps", "0" }));
    }
}
