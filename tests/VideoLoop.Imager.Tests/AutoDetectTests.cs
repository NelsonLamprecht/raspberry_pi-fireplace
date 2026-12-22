using Xunit;

namespace VideoLoop.Imager.Tests;

public class AutoDetectTests : IDisposable
{
    /// <summary>The block every prepared card's config.txt has, whatever the settings.</summary>
    internal const string AutoDetectBlock =
        "# videoloop: auto-detect off\n[all]\ncamera_auto_detect=0\ndisplay_auto_detect=0\n# videoloop: end auto-detect off\n";

    /// <summary>
    /// The config.txt Raspberry Pi OS ships, from RPi-Distro/pi-gen (arm64 branch,
    /// stage1/00-boot-files/files/config.txt).
    /// </summary>
    private const string StockConfig = """
        # For more options and information see
        # http://rptl.io/configtxt
        # Some settings may impact device functionality. See link above for details

        # Uncomment some or all of these to enable the optional hardware interfaces
        #dtparam=i2c_arm=on
        #dtparam=i2s=on
        #dtparam=spi=on

        # Enable audio (loads snd_bcm2835)
        dtparam=audio=on

        # Additional overlays and parameters are documented
        # /boot/firmware/overlays/README

        # Automatically load overlays for detected cameras
        camera_auto_detect=1

        # Automatically load overlays for detected DSI displays
        display_auto_detect=1

        # Automatically load initramfs files, if found
        auto_initramfs=1

        # Enable DRM VC4 V3D driver
        dtoverlay=vc4-kms-v3d
        max_framebuffers=2

        # Don't have the firmware create an initial video= setting in cmdline.txt.
        # Use the kernel's default instead.
        disable_fw_kms_setup=1

        # Run in 64-bit mode
        arm_64bit=1

        # Disable compensation for displays with overscan
        disable_overscan=1

        # Run as fast as firmware / board allows
        arm_boost=1

        [cm4]
        # Enable host mode on the 2711 built-in XHCI USB controller.
        # This line should be removed if the legacy DWC2 controller is required
        # (e.g. for USB device mode) or if USB support is not required.
        otg_mode=1

        [cm5]
        dtoverlay=dwc2,dr_mode=host

        [pi5]
        dtoverlay=nospi10

        [all]

        """;

    private readonly string root = Directory.CreateTempSubdirectory("boot-").FullName;
    private readonly string source = Directory.CreateTempSubdirectory("src-").FullName;

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        Directory.Delete(source, recursive: true);
    }

    /// <summary>Prepares a boot partition with this config.txt and returns the resulting config.txt.</summary>
    private string Prepare(string config, ImagerSettings? settings = null)
    {
        var appSettings = Path.Combine(source, "appsettings.json");
        File.WriteAllText(appSettings, "{}");
        File.WriteAllText(Path.Combine(root, "cmdline.txt"), "console=tty1 root=PARTUUID=abc rootwait\n");
        File.WriteAllText(Path.Combine(root, "config.txt"), config);

        BootPartition.Prepare(root, settings ?? new ImagerSettings(), new CardAnswers("pi", null, [], null), new Payload([], appSettings));
        return File.ReadAllText(Path.Combine(root, "config.txt"));
    }

    /// <summary>Every active auto-detect line with the section it is in, e.g. "[all] camera_auto_detect=0".</summary>
    private static List<string> ActiveLines(string config)
    {
        // Lines before the first section header apply to every model, like [all].
        var section = "[all]";
        var found = new List<string>();
        foreach (var line in config.Split('\n').Select(l => l.Trim()))
        {
            if (line.StartsWith('['))
            {
                section = line;
            }
            else if (!line.StartsWith('#') && line.Contains("_auto_detect", StringComparison.Ordinal))
            {
                found.Add($"{section} {line}");
            }
        }

        return found;
    }

    private static void AssertBothOffOnceForAllModels(string config)
    {
        Assert.Equal(["[all] camera_auto_detect=0", "[all] display_auto_detect=0"], ActiveLines(config));
        Assert.Contains(AutoDetectBlock, config);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void StockSettingsAreReplacedAndTheRestIsKept(string lineEnding)
    {
        var stock = StockConfig.ReplaceLineEndings("\n");
        Assert.Equal(["[all] camera_auto_detect=1", "[all] display_auto_detect=1"], ActiveLines(stock));

        var config = Prepare(stock.ReplaceLineEndings(lineEnding));

        AssertBothOffOnceForAllModels(config);
        Assert.DoesNotContain("\r", config);
        var rest = stock.Replace("camera_auto_detect=1\n", "").Replace("display_auto_detect=1\n", "");
        Assert.StartsWith(rest, config);
    }

    [Theory]
    [InlineData("dtparam=audio=on\n")]
    [InlineData("dtparam=audio=on\n[cm5]\ndtoverlay=dwc2,dr_mode=host\n")]
    [InlineData("camera_auto_detect=1\n[cm4]\notg_mode=1")]
    public void MissingSettingsAreAddedForAllModels(string existing)
    {
        AssertBothOffOnceForAllModels(Prepare(existing));
    }

    [Theory]
    [InlineData("camera_auto_detect=0\ndisplay_auto_detect=0\n")]
    [InlineData("  camera_auto_detect = 1\ndisplay_auto_detect=1\ndisplay_auto_detect=1\n")]
    [InlineData("[cm4]\ncamera_auto_detect=1\n[pi5]\ndisplay_auto_detect=1\n")]
    public void ExistingLinesAreNeverDuplicatedOrLeftInAModelSection(string existing)
    {
        AssertBothOffOnceForAllModels(Prepare(existing));
    }

    [Fact]
    public void CommentedOutLinesAreKept()
    {
        var config = Prepare("#camera_auto_detect=1\n");

        Assert.StartsWith("#camera_auto_detect=1\n", config);
        AssertBothOffOnceForAllModels(config);
    }

    [Fact]
    public void PreparingAgainGivesTheSameFile()
    {
        var first = Prepare(StockConfig);

        Assert.Equal(first, Prepare(first));
        Assert.Equal(first, Prepare(Prepare(first)));
    }

    [Fact]
    public void WrittenWithEveryOtherOptionOff()
    {
        var config = Prepare("[all]\n", new ImagerSettings { QuietBoot = false, DisableBluetooth = false, ShutdownButton = false, FanControl = false });

        Assert.Equal("[all]\n\n" + AutoDetectBlock, config);
    }
}
