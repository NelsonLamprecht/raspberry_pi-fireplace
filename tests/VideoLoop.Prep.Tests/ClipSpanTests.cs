using VideoLoop.Prep;
using Xunit;

namespace VideoLoop.Prep.Tests;

public class ClipSpanTests
{
    [Fact]
    public void NoLengthUsesTheWholeClipAsBefore()
    {
        // The old rule: floor(duration x fps) - 2 frames, nothing cut, ffmpeg reads to the end.
        ClipSpan span = ClipSpan.Choose(60.0, 0, null, 30, 60);

        Assert.Equal(0, span.Start);
        Assert.Null(span.ReadSeconds);
        Assert.Equal(1798, span.Frames);
        Assert.False(span.Shortened);
    }

    [Fact]
    public void TenMinuteLoopFromA39MinuteClip()
    {
        // 39:12 at 30 fps, 2 s fade (F = 60). The loop must be 18,000 frames, so N = 18,060 and 18,062 frames are read.
        ClipSpan span = ClipSpan.Choose(2352.0, 0, 600, 30, 60);

        Assert.Equal(18_060, span.Frames);
        Assert.Equal(18_000, span.Frames - 60);
        Assert.Equal(18_062 / 30.0, span.ReadSeconds!.Value, 9);
        Assert.False(span.Shortened);
    }

    [Fact]
    public void LoopLengthIsExactAt5994()
    {
        // NTSC 59.94 fps: a 10-minute loop is round(600 x 59.94...) = 35,964 frames, whatever the fade.
        double fps = 60000.0 / 1001.0;
        int f = (int)Math.Round(2 * fps);
        ClipSpan span = ClipSpan.Choose(2352.0, 0, 600, fps, f);

        Assert.Equal(35_964, span.Frames - f);
        Assert.Equal(600.0, (span.Frames - f) / fps, 1);
    }

    [Fact]
    public void StartIsPassedThroughAndLimitsWhatIsLeft()
    {
        ClipSpan span = ClipSpan.Choose(60.0, 10, 20, 30, 60);

        Assert.Equal(10, span.Start);
        Assert.Equal(660, span.Frames);                       // 20 s x 30 + 60 fade frames
        Assert.Equal(662 / 30.0, span.ReadSeconds!.Value, 9);
        Assert.False(span.Shortened);
    }

    [Fact]
    public void TooLongALengthFallsBackToTheWholeRest()
    {
        // 50 s are left after the start, but 60 s of loop + 2 s of fade are needed.
        ClipSpan span = ClipSpan.Choose(60.0, 10, 60, 30, 60);

        Assert.True(span.Shortened);
        Assert.Null(span.ReadSeconds);
        Assert.Equal(1498, span.Frames);                      // floor(50 x 30) - 2
    }

    [Fact]
    public void LengthThatJustFitsIsNotShortened()
    {
        // Loop 20 s + fade 60 frames + 2 spare frames = 662 frames = 22.0667 s; exactly that much is left.
        ClipSpan span = ClipSpan.Choose(662 / 30.0, 0, 20, 30, 60);

        Assert.False(span.Shortened);
        Assert.Equal(660, span.Frames);
    }

    [Theory]
    [InlineData(60.0)]
    [InlineData(61.0)]
    public void StartAtOrPastTheEndThrows(double start)
    {
        Assert.Throws<ArgumentException>(() => ClipSpan.Choose(60.0, start, null, 30, 60));
    }

    [Fact]
    public void HoursAreShownOnlyForLongClips()
    {
        Assert.False(ClipSpan.HasHours(0, 2352));
        Assert.True(ClipSpan.HasHours(0, 3600));
    }
}
