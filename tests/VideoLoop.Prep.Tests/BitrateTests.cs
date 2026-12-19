using VideoLoop.Prep;
using Xunit;

namespace VideoLoop.Prep.Tests;

public class BitrateTests
{
    [Theory]
    [InlineData("10M", 10_000_000L)]
    [InlineData("8000k", 8_000_000L)]
    [InlineData("5000000", 5_000_000L)]
    [InlineData("4.5M", 4_500_000L)]
    [InlineData("16m", 16_000_000L)]
    [InlineData("8000K", 8_000_000L)]
    public void RatesAreParsed(string text, long expected)
    {
        Assert.Equal(expected, Bitrate.Parse(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("M")]
    [InlineData("fast")]
    [InlineData("10X")]
    [InlineData("-5M")]
    [InlineData("0")]
    public void BadRatesThrow(string text)
    {
        Assert.Throws<ArgumentException>(() => Bitrate.Parse(text));
    }

    [Fact]
    public void RateIsWrittenForFfmpegInKilobits()
    {
        Assert.Equal("4200k", Bitrate.ToFfmpeg(4_200_000));
        Assert.Equal("20000k", Bitrate.ToFfmpeg(20_000_000));
    }

    [Fact]
    public void UnknownSourceGetsTheDefault()
    {
        (long bps, string reason) = Bitrate.Choose(null, 1920, 1080, 30, 1920, 1080, 30, null);

        Assert.Equal(10_000_000, bps);
        Assert.Equal("default", reason);
    }

    [Fact]
    public void SameSizeSourceKeepsItsOwnRate()
    {
        // The user's case: a 6 Mbit/s 1080p clip must not get a 10 Mbit/s ceiling and come out bigger.
        (long bps, string reason) = Bitrate.Choose(6_000_000, 1920, 1080, 30, 1920, 1080, 30, null);

        Assert.Equal(6_000_000, bps);
        Assert.Equal("the clip's own rate", reason);
    }

    [Fact]
    public void FourK60To1080p30IsScaledDown()
    {
        // 1080p30 has an eighth of the pixels per second of 4K60, so 40 Mbit/s becomes 5 Mbit/s (below the 10M cap).
        (long bps, string reason) = Bitrate.Choose(40_000_000, 3840, 2160, 60, 1920, 1080, 30, null);

        Assert.Equal(5_000_000, bps);
        Assert.Equal("the clip's own rate, scaled to the new size", reason);
    }

    [Fact]
    public void HighRateSourceIsScaledThenCappedAt10M()
    {
        // 4K30 at 100 Mbit/s to 1080p30: a quarter of the pixels gives 25 Mbit/s, which the 10M cap brings down.
        (long bps, string reason) = Bitrate.Choose(100_000_000, 3840, 2160, 30, 1920, 1080, 30, null);

        Assert.Equal(10_000_000, bps);
        Assert.Equal("default", reason);
    }

    [Fact]
    public void UpscaleDoesNotRaiseTheRate()
    {
        // 720p to 1080p adds pixels but no detail, so the source rate is kept as it is.
        (long bps, _) = Bitrate.Choose(3_000_000, 1280, 720, 30, 1920, 1080, 30, null);

        Assert.Equal(3_000_000, bps);
    }

    [Fact]
    public void TinySourceGetsTheFloor()
    {
        (long bps, string reason) = Bitrate.Choose(300_000, 640, 360, 30, 1920, 1080, 30, null);

        Assert.Equal(1_000_000, bps);
        Assert.Equal("minimum", reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(6_000_000L)]
    [InlineData(300_000L)]
    [InlineData(100_000_000L)]
    public void ExplicitMaxrateWins(long? source)
    {
        (long bps, string reason) = Bitrate.Choose(source, 1920, 1080, 30, 1920, 1080, 30, 16_000_000);

        Assert.Equal(16_000_000, bps);
        Assert.Equal("from --maxrate", reason);
    }

    [Fact]
    public void MaxrateOptionIsParsed()
    {
        Opt o = Opt.Parse(new[] { "--input", "clip.mp4", "--maxrate", "8000k" });

        Assert.True(o.MaxRateGiven);
        Assert.Equal(8_000_000, o.MaxRate);
    }

    [Fact]
    public void MaxrateOptionDefaultsToAutomatic()
    {
        Opt o = Opt.Parse(new[] { "--input", "clip.mp4" });

        Assert.False(o.MaxRateGiven);
    }

    [Fact]
    public void CodecDefaultsToH264WithCrf18()
    {
        Opt o = Opt.Parse(new[] { "--input", "clip.mp4" });

        Assert.Equal("h264", o.Codec);
        Assert.Equal(18, o.EffectiveCrf);
    }

    [Fact]
    public void HevcDefaultsToCrf22()
    {
        Opt o = Opt.Parse(new[] { "--input", "clip.mp4", "--codec", "hevc" });

        Assert.Equal("hevc", o.Codec);
        Assert.Equal(22, o.EffectiveCrf);
    }

    [Fact]
    public void ExplicitCrfWinsOverTheCodecDefault()
    {
        Opt o = Opt.Parse(new[] { "--input", "clip.mp4", "--codec", "hevc", "--crf", "20" });

        Assert.Equal(20, o.EffectiveCrf);
    }

    [Fact]
    public void UnknownCodecThrows()
    {
        Assert.Throws<ArgumentException>(() => Opt.Parse(new[] { "--codec", "vp9" }));
    }
}
