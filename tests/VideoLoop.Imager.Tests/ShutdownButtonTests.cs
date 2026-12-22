using Xunit;

namespace VideoLoop.Imager.Tests;

public class ShutdownButtonTests : IDisposable
{
    private const string DefaultBlock =
        "# videoloop: shutdown button\n[all]\ndtoverlay=gpio-shutdown,gpio_pin=3\n# videoloop: end shutdown button\n";

    private readonly string root = Directory.CreateTempSubdirectory("boot-").FullName;
    private readonly string source = Directory.CreateTempSubdirectory("src-").FullName;

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        Directory.Delete(source, recursive: true);
    }

    /// <summary>Prepares the boot partition in <see cref="root"/> and returns the resulting config.txt.</summary>
    private string Prepare(ImagerSettings settings)
    {
        var appSettings = Path.Combine(source, "appsettings.json");
        File.WriteAllText(appSettings, "{}");
        if (!File.Exists(Path.Combine(root, "cmdline.txt")))
        {
            File.WriteAllText(Path.Combine(root, "cmdline.txt"), "console=tty1 root=PARTUUID=abc rootwait\n");
        }

        BootPartition.Prepare(root, settings, new CardAnswers("pi", null, [], null), new Payload([], appSettings));
        return File.ReadAllText(Path.Combine(root, "config.txt"));
    }

    private static int Count(string text, string part)
    {
        return text.Split('\n').Count(line => line.Contains(part, StringComparison.Ordinal));
    }

    [Fact]
    public void TheShutdownButtonIsOnByDefaultOnGpioThree()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\r\ndtparam=audio=on\r\n");

        var config = Prepare(new ImagerSettings { FanControl = false });

        // 3 = the NComputing RX420 case power button, and the only pin that can also wake a halted Pi.
        Assert.EndsWith("\n\n" + DefaultBlock, config);
        Assert.StartsWith("[all]\ndtparam=audio=on\n", config);
        Assert.DoesNotContain("\r", config);
    }

    [Fact]
    public void ACustomPinIsWritten()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        var config = Prepare(new ImagerSettings { ShutdownButtonGpioPin = 21 });

        Assert.Contains("\ndtoverlay=gpio-shutdown,gpio_pin=21\n", config);
        Assert.Equal(1, Count(config, "gpio-shutdown"));
    }

    [Fact]
    public void NoShutdownButtonWritesNoOverlayAndRemovesAnEarlierBlock()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { ShutdownButton = false });

        Assert.DoesNotContain("gpio-shutdown", config);
        Assert.DoesNotContain(BootPartition.ShutdownBlockStart, config);
        Assert.DoesNotContain(BootPartition.ShutdownBlockEnd, config);
        Assert.Contains(BootPartition.FanBlockStart, config);
    }

    [Fact]
    public void NoShutdownButtonLeavesAnOverlayTheImagerDidNotWrite()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtoverlay=gpio-shutdown,gpio_pin=17\n");

        var config = Prepare(new ImagerSettings { ShutdownButton = false, FanControl = false, QuietBoot = false, DisableBluetooth = false });

        Assert.Equal("[all]\ndtoverlay=gpio-shutdown,gpio_pin=17\n\n" + AutoDetectTests.AutoDetectBlock, config);
    }

    [Fact]
    public void PreparingThreeTimesKeepsOneBlockWithTheLatestPin()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings());
        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { ShutdownButtonGpioPin = 21, FanControl = false });

        Assert.Equal(1, Count(config, BootPartition.ShutdownBlockStart));
        Assert.Equal(1, Count(config, "gpio-shutdown"));
        Assert.EndsWith("dtoverlay=gpio-shutdown,gpio_pin=21\n# videoloop: end shutdown button\n", config);
    }

    [Fact]
    public void TheShutdownAndFanBlocksCoexistInTheSameOrderOnEveryRun()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtparam=audio=on\n");

        // Everything on (the defaults), quiet boot and Bluetooth off included.
        var settings = new ImagerSettings();
        var first = Prepare(settings);
        var second = Prepare(settings);
        var third = Prepare(settings);

        Assert.Equal(first, second);
        Assert.Equal(first, third);
        Assert.EndsWith(
            "\n\n# videoloop: boot options\n[all]\ndisable_splash=1\ndtoverlay=disable-bt\n# videoloop: end boot options\n" +
            "\n" + DefaultBlock +
            "\n# videoloop: fan control\n[all]\ndtoverlay=gpio-fan,gpiopin=12,temp=70000\n# videoloop: end fan control\n",
            third);
        Assert.Equal(1, Count(third, "gpio-shutdown"));
        Assert.Equal(1, Count(third, "gpio-fan"));
    }

    [Theory]
    [InlineData("dtoverlay=gpio-shutdown")]
    [InlineData("dtoverlay=gpio-shutdown,gpio_pin=17,active_low=1")]
    [InlineData("  dtoverlay = gpio-shutdown,gpio_pin=4")]
    public void AnExistingShutdownOverlayIsReplacedNotDuplicated(string existing)
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), $"[all]\ndtparam=audio=on\n{existing}\narm_boost=1\n");

        var config = Prepare(new ImagerSettings());

        Assert.Equal(1, Count(config, "gpio-shutdown"));
        Assert.Contains("\ndtoverlay=gpio-shutdown,gpio_pin=3\n", config);
        Assert.Contains("dtparam=audio=on\narm_boost=1\n", config);
    }

    [Fact]
    public void ADifferentOverlayWithASimilarNameIsKept()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtoverlay=gpio-shutdown-led\n");

        var config = Prepare(new ImagerSettings());

        Assert.Contains("dtoverlay=gpio-shutdown-led\n", config);
    }

    [Fact]
    public void ShutdownButtonSettingsAreRecordedInProvenance()
    {
        var json = Provenance.RedactedSettings(new ImagerSettings { ShutdownButtonGpioPin = 21 });

        Assert.True((bool?)json[nameof(ImagerSettings.ShutdownButton)]);
        Assert.Equal(21, (int?)json[nameof(ImagerSettings.ShutdownButtonGpioPin)]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(28)]
    [InlineData(-3)]
    public void AShutdownPinOutOfRangeIsRefused(int pin)
    {
        var settings = new ImagerSettings { ShutdownButtonGpioPin = pin };

        var error = Assert.Throws<InvalidOperationException>(settings.Check);
        Assert.Contains("ShutdownButtonGpioPin", error.Message);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(27)]
    public void ShutdownPinsInRangeAreAllowed(int pin)
    {
        new ImagerSettings { ShutdownButtonGpioPin = pin }.Check();
    }

    [Fact]
    public void AnOutOfRangePinDoesNotMatterWithTheButtonOff()
    {
        new ImagerSettings { ShutdownButton = false, ShutdownButtonGpioPin = 99 }.Check();
    }

    [Fact]
    public void ShutdownButtonOptionsAreRead()
    {
        var parsed = ImagerArguments.Parse(["--shutdown-button", "--shutdown-pin", "21"]);

        Assert.True(parsed.ShutdownButton);
        Assert.Equal(21, parsed.ShutdownButtonGpioPin);
        Assert.False(ImagerArguments.Parse(["--no-shutdown-button"]).ShutdownButton);
        Assert.Null(ImagerArguments.Parse([]).ShutdownButton);
    }

    [Fact]
    public void ShutdownButtonAndNoShutdownButtonTogetherAreRejected()
    {
        Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--shutdown-button", "--no-shutdown-button"]));
    }

    [Theory]
    [InlineData("three")]
    [InlineData("-1")]
    public void ANonNumericShutdownPinIsRejected(string value)
    {
        var error = Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--shutdown-pin", value]));
        Assert.Contains("whole number", error.Message);
    }
}
