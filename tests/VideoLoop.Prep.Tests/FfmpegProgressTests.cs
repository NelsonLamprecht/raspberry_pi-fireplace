using VideoLoop.Prep;
using Xunit;

namespace VideoLoop.Prep.Tests;

public class FfmpegProgressTests
{
    // The length of the user's loop from the original report: 2322.9 s, shown as 38:42.
    private const double LoopSeconds = 2322.9;

    /// <summary>Feeds a whole report (several lines) and returns how many blocks it closed.</summary>
    private static int FeedAll(FfmpegProgress p, string text)
    {
        int blocks = 0;
        foreach (string line in text.Split('\n'))
        {
            if (p.Feed(line.TrimEnd('\r')))
            {
                blocks++;
            }
        }

        return blocks;
    }

    [Fact]
    public void FirstBlockWithNotAvailableValuesLeavesEverythingAtZero()
    {
        // What ffmpeg 6 prints before the first frame is written.
        var p = new FfmpegProgress(LoopSeconds);
        int blocks = FeedAll(p, """
            frame=0
            fps=0.00
            stream_0_0_q=0.0
            bitrate=N/A
            total_size=0
            out_time_us=N/A
            out_time_ms=N/A
            out_time=N/A
            dup_frames=0
            drop_frames=0
            speed=N/A
            progress=continue
            """);

        Assert.Equal(1, blocks);
        Assert.Equal(0, p.EncodedSeconds);
        Assert.Null(p.Speed);
        Assert.Null(p.EtaSeconds);
        Assert.Equal(0, p.Percent);
        Assert.False(p.IsEnd);
    }

    [Fact]
    public void ReadsTimeAndSpeedAndWorksOutPercentAndEta()
    {
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, """
            frame=29472
            fps=61.20
            bitrate=6702.1kbits/s
            total_size=822870064
            out_time_us=982400000
            out_time_ms=982400000
            out_time=00:16:22.400000
            dup_frames=0
            drop_frames=0
            speed=2.13x
            progress=continue
            """);

        Assert.Equal(982.4, p.EncodedSeconds, 6);
        Assert.Equal(2.13, p.Speed);
        Assert.Equal(982.4 / LoopSeconds * 100, p.Percent, 6);

        // (2322.9 - 982.4) s of output left, made at 2.13 s of output per wall-clock second.
        Assert.Equal((LoopSeconds - 982.4) / 2.13, p.EtaSeconds!.Value, 6);
    }

    [Fact]
    public void OutTimeMsIsMicrosecondsToo()
    {
        // Only the old, misnamed key: 41133333 is 41.13 s, not 41133 s.
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "out_time_ms=41133333\nprogress=continue");
        Assert.Equal(41.133333, p.EncodedSeconds, 6);
    }

    [Fact]
    public void OutTimeTextIsUsedWhenTheNumbersAreMissing()
    {
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "out_time_us=N/A\nout_time=01:02:03.500000\nprogress=continue");
        Assert.Equal(3723.5, p.EncodedSeconds, 6);
    }

    [Fact]
    public void OutTimeUsWinsOverTheOtherKeys()
    {
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "out_time=00:00:09.000000\nout_time_ms=8000000\nout_time_us=10000000\nprogress=continue");
        Assert.Equal(10, p.EncodedSeconds, 6);
    }

    [Fact]
    public void NegativeNoTimestampMarkerIsIgnored()
    {
        // ffmpeg's "no timestamp" value can appear before the first packet.
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "out_time_us=5000000\nprogress=continue");
        FeedAll(p, "out_time_us=-9223372036854775807\nout_time=-2562047788:00:54.775807\nprogress=continue");
        Assert.Equal(5, p.EncodedSeconds, 6);
    }

    [Fact]
    public void NotAvailableKeepsThePreviousValues()
    {
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "out_time_us=60000000\nspeed=1.5x\nprogress=continue");
        FeedAll(p, "out_time_us=N/A\nspeed=N/A\nprogress=continue");
        Assert.Equal(60, p.EncodedSeconds, 6);
        Assert.Equal(1.5, p.Speed);
    }

    [Fact]
    public void SpeedWithSpacesIsRead()
    {
        // ffmpeg right-aligns the speed, so it can start with spaces.
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "speed= 0.98x\nprogress=continue");
        Assert.Equal(0.98, p.Speed);
    }

    [Fact]
    public void ZeroSpeedGivesNoEstimate()
    {
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "out_time_us=0\nspeed=0x\nprogress=continue");
        Assert.Null(p.EtaSeconds);
    }

    [Fact]
    public void ProgressEndMeansFinished()
    {
        var p = new FfmpegProgress(LoopSeconds);
        int blocks = FeedAll(p, """
            out_time_us=2322866667
            out_time_ms=2322866667
            out_time=00:38:42.866667
            speed=2.20x
            progress=end
            """);

        Assert.Equal(1, blocks);
        Assert.True(p.IsEnd);

        // 2322.866667 of 2322.9 s: the last frame ends a fraction of a frame early, which still reads 100.0 %.
        Assert.Equal("100.0", p.Percent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(p.EtaSeconds < 1);
    }

    [Fact]
    public void ProgressEndAfterAFailureDoesNotPretendToBeDone()
    {
        // ffmpeg writes progress=end even when it gives up before writing anything.
        var p = new FfmpegProgress(LoopSeconds);
        FeedAll(p, "out_time_us=N/A\nspeed=N/A\nprogress=end");
        Assert.True(p.IsEnd);
        Assert.Equal(0, p.Percent);
        Assert.Null(p.EtaSeconds);
    }

    [Fact]
    public void PercentIsClampedToOneHundred()
    {
        // The last audio packet can end slightly after the computed loop length.
        var p = new FfmpegProgress(10);
        FeedAll(p, "out_time_us=10021333\nspeed=1.0x\nprogress=continue");
        Assert.Equal(100, p.Percent);
        Assert.Equal(0, p.EtaSeconds!.Value);
    }

    [Fact]
    public void ValuesOnlyChangeWhenTheBlockIsComplete()
    {
        var p = new FfmpegProgress(LoopSeconds);
        Assert.False(p.Feed("out_time_us=7000000"));
        Assert.Equal(0, p.EncodedSeconds);
        Assert.True(p.Feed("progress=continue"));
        Assert.Equal(7, p.EncodedSeconds, 6);
    }

    [Fact]
    public void GarbageLinesAreIgnored()
    {
        var p = new FfmpegProgress(LoopSeconds);
        Assert.False(p.Feed(null));
        Assert.False(p.Feed(""));
        Assert.False(p.Feed("no equals sign"));
        Assert.False(p.Feed("=value"));
        Assert.False(p.Feed("out_time_us=abc"));
        Assert.Equal(0, p.EncodedSeconds);
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(982.9, "16:22")]
    [InlineData(2322.9, "38:42")]
    [InlineData(3723.5, "1:02:03")]
    public void ClockFormat(double seconds, string expected)
    {
        Assert.Equal(expected, FfmpegProgress.FormatClock(seconds));
    }

    [Theory]
    [InlineData(45, "45s")]
    [InlineData(545, "9m 05s")]
    [InlineData(3723, "1h 02m 03s")]
    [InlineData(-3, "0s")]
    public void DurationFormat(double seconds, string expected)
    {
        Assert.Equal(expected, FfmpegProgress.FormatDuration(seconds));
    }
}

public class EncodeProgressDisplayTests
{
    [Fact]
    public void DescribeShowsPercentTimesSpeedAndEta()
    {
        var p = new FfmpegProgress(2322.9);
        p.Feed("out_time_us=982400000");
        p.Feed("speed=2.13x");
        p.Feed("progress=continue");
        var display = new EncodeProgressDisplay(p, TextWriter.Null, interactive: true);

        // 982.4 / 2322.9 = 42.29 %; (2322.9 - 982.4) / 2.13 = 629.3 s = 10m 29s.
        Assert.Equal("Encoding: 42.3%  16:22 / 38:42  speed 2.1x  ETA 10m 29s", display.Describe());
    }

    [Fact]
    public void DescribeShowsQuestionMarksBeforeTheSpeedIsKnown()
    {
        var p = new FfmpegProgress(60);
        p.Feed("speed=N/A");
        p.Feed("progress=continue");
        var display = new EncodeProgressDisplay(p, TextWriter.Null, interactive: true);
        Assert.Equal("Encoding: 0.0%  0:00 / 1:00  speed ?  ETA ?", display.Describe());
    }

    [Fact]
    public void RedirectedOutputPrintsOneLinePerFivePercent()
    {
        var p = new FfmpegProgress(100);
        var writer = new StringWriter();
        var display = new EncodeProgressDisplay(p, writer, interactive: false);

        // One block per output second: 0, 1, 2 ... 100 s of a 100 s encode.
        for (int s = 0; s <= 100; s++)
        {
            p.Feed($"out_time_us={s * 1_000_000L}");
            p.Feed("speed=1.0x");
            p.Feed(s == 100 ? "progress=end" : "progress=continue");
            display.Update();
        }

        display.Finish(succeeded: true);
        string[] lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        // 5 %, 10 % ... 100 % is 20 lines, then "Encoded in ...". No '\r' redraws in redirected output (the
        // line endings themselves are "\r\n" on Windows, so they are removed before checking).
        Assert.Equal(21, lines.Length);
        Assert.StartsWith("Encoding: 5.0%", lines[0]);
        Assert.StartsWith("Encoding: 100.0%", lines[19]);
        Assert.StartsWith("Encoded in ", lines[20]);
        Assert.DoesNotContain('\r', writer.ToString().Replace(Environment.NewLine, "\n"));
    }

    [Fact]
    public void InteractiveOutputRewritesOneLineAndEndsItWithANewline()
    {
        var p = new FfmpegProgress(100);
        var writer = new StringWriter();
        var display = new EncodeProgressDisplay(p, writer, interactive: true);

        p.Feed("out_time_us=50000000");
        p.Feed("speed=1.0x");
        p.Feed("progress=continue");
        display.Update();
        p.Feed("out_time_us=100000000");
        p.Feed("progress=end");
        display.Update();
        display.Finish(succeeded: true);

        string text = writer.ToString();
        Assert.StartsWith("\rEncoding: 50.0%", text);
        Assert.Contains("\rEncoding: 100.0%", text);
        Assert.Contains(Environment.NewLine + "Encoded in ", text);
    }

    [Fact]
    public void FailedEncodePrintsNoSummary()
    {
        var p = new FfmpegProgress(100);
        var writer = new StringWriter();
        var display = new EncodeProgressDisplay(p, writer, interactive: false);
        display.Finish(succeeded: false);
        Assert.Equal("", writer.ToString());
    }
}
