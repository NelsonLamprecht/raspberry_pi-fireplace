using VideoLoop.Host;
using Xunit;

namespace VideoLoop.Host.Tests;

public class ScreenModeTests
{
    private const string Header = "Available modes for drm-connector=1.HDMI-A-1\n";
    private const string Uhd30 = "  Mode 0: 3840x2160 (3840x2160@30.00Hz)\n";
    private const string FullHd60 = "  Mode 5: 1920x1080 (1920x1080@60.00Hz)\n";
    private const string FullHd5994 = "  Mode 6: 1920x1080 (1920x1080@59.94Hz)\n";
    private const string Interlaced60 = "  Mode 9: 1920x1080i (1920x1080@60.00Hz)\n";
    private const string Hd60 = "  Mode 12: 1280x720 (1280x720@60.00Hz)\n";

    private static string? Choose(string output)
    {
        return ScreenMode.Choose(ScreenMode.ParseFirstScreen(output));
    }

    [Fact]
    public void A4KScreenGets1080pAt60()
    {
        Assert.Equal("1920x1080@60.00", Choose("some other text\n" + Header + Uhd30 + FullHd5994 + FullHd60 + Interlaced60));
    }

    [Fact]
    public void A4KScreenWithout60Gets5994()
    {
        Assert.Equal("1920x1080@59.94", Choose(Header + Uhd30 + FullHd5994 + Interlaced60));
    }

    [Theory]
    [InlineData(Header + Uhd30 + Interlaced60 + Hd60)]   // 4K, but 1080 only interlaced
    [InlineData(Header + FullHd60 + Interlaced60 + Hd60)]   // a 1080p screen
    [InlineData(Header + Hd60)]   // a small screen
    [InlineData("")]
    [InlineData("garbage\nMode x: 1 (2x3@Hz)\n")]
    [InlineData(Uhd30 + FullHd60)]   // no screen header
    public void OtherwiseTheChoiceIsLeftToMpv(string output)
    {
        Assert.Null(Choose(output));
    }

    [Fact]
    public void OnlyTheFirstScreenCounts()
    {
        const string second = "\nAvailable modes for drm-connector=1.HDMI-A-2\n";

        Assert.Null(Choose(Header + FullHd60 + second + Uhd30 + FullHd60));
        Assert.Null(Choose(Header + Uhd30 + second + FullHd60));
    }

    [Theory]
    [InlineData("gpu", "--gpu-context=drm", true)]
    [InlineData("drm", "--profile=fast", true)]
    [InlineData("gpu", "--profile=fast", false)]   // on a desktop
    [InlineData("drm", "--drm-mode=preferred", false)]   // the user chose
    public void MpvIsAskedOnlyWhenItDrawsToTheScreenAndNoModeIsSet(string videoOutput, string extra, bool expected)
    {
        Assert.Equal(expected, ScreenMode.ShouldQuery(new PlayerOptions { VideoOutput = videoOutput, ExtraArguments = [extra] }));
    }
}
