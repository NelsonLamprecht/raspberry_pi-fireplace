using Xunit;

namespace VideoLoop.Imager.Tests;

public class FanControlTests : IDisposable
{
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
    public void FanControlIsOnByDefaultWithTheCaseFanPinAndSeventyDegrees()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\r\ndtparam=audio=on\r\n");

        var config = Prepare(new ImagerSettings());

        // 12 = the NComputing RX420 case fan board's pin; 70000 = 70 °C in millidegrees.
        Assert.EndsWith(
            "\n\n# videoloop: fan control\n[all]\ndtoverlay=gpio-fan,gpiopin=12,temp=70000\n# videoloop: end fan control\n",
            config);
        Assert.StartsWith("[all]\ndtparam=audio=on\n", config);
        Assert.DoesNotContain("\r", config);
    }

    [Fact]
    public void ACustomPinAndTemperatureAreWritten()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        var config = Prepare(new ImagerSettings { FanGpioPin = 18, FanOnTemperatureC = 75 });

        Assert.Contains("\ndtoverlay=gpio-fan,gpiopin=18,temp=75000\n", config);
        Assert.Equal(1, Count(config, "gpio-fan"));
    }

    [Fact]
    public void NoFanControlWritesNoOverlayAndRemovesAnEarlierBlock()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { FanControl = false });

        Assert.DoesNotContain("gpio-fan", config);
        Assert.DoesNotContain(BootPartition.FanBlockStart, config);
        Assert.DoesNotContain(BootPartition.FanBlockEnd, config);
    }

    [Fact]
    public void NoFanControlLeavesAFanOverlayTheImagerDidNotWrite()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtoverlay=gpio-fan,gpiopin=18\n");

        var config = Prepare(new ImagerSettings { FanControl = false, ShutdownButton = false, QuietBoot = false, DisableBluetooth = false });

        Assert.Equal("[all]\ndtoverlay=gpio-fan,gpiopin=18\n\n" + AutoDetectTests.AutoDetectBlock, config);
    }

    [Fact]
    public void PreparingTwiceKeepsOneFanBlockWithTheLatestValuesAtTheEnd()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings());
        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { FanOnTemperatureC = 65 });

        Assert.Equal(1, Count(config, BootPartition.FanBlockStart));
        Assert.Equal(1, Count(config, "gpio-fan"));
        Assert.EndsWith("dtoverlay=gpio-fan,gpiopin=12,temp=65000\n# videoloop: end fan control\n", config);
    }

    [Theory]
    [InlineData("dtoverlay=gpio-fan")]
    [InlineData("dtoverlay=gpio-fan,gpiopin=18,temp=55000")]
    [InlineData("  dtoverlay = gpio-fan,gpiopin=4")]
    public void AnExistingFanOverlayIsReplacedNotDuplicated(string existing)
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), $"[all]\ndtparam=audio=on\n{existing}\narm_boost=1\n");

        var config = Prepare(new ImagerSettings());

        Assert.Equal(1, Count(config, "gpio-fan"));
        Assert.Contains("\ndtoverlay=gpio-fan,gpiopin=12,temp=70000\n", config);
        Assert.Contains("dtparam=audio=on\narm_boost=1\n", config);
    }

    [Fact]
    public void ADifferentOverlayWithASimilarNameIsKept()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtoverlay=gpio-fanless\n");

        var config = Prepare(new ImagerSettings());

        Assert.Contains("dtoverlay=gpio-fanless\n", config);
    }

    [Fact]
    public void FanSettingsAreRecordedInProvenance()
    {
        var json = Provenance.RedactedSettings(new ImagerSettings { FanGpioPin = 18 });

        Assert.True((bool?)json[nameof(ImagerSettings.FanControl)]);
        Assert.Equal(18, (int?)json[nameof(ImagerSettings.FanGpioPin)]);
        Assert.Equal(70, (int?)json[nameof(ImagerSettings.FanOnTemperatureC)]);
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(28, 60)]
    [InlineData(-12, 60)]
    [InlineData(12, 39)]
    [InlineData(12, 86)]
    [InlineData(12, 60000)]
    public void AFanPinOrTemperatureOutOfRangeIsRefused(int pin, int temperature)
    {
        var settings = new ImagerSettings { FanGpioPin = pin, FanOnTemperatureC = temperature };

        var error = Assert.Throws<InvalidOperationException>(settings.Check);
        Assert.Contains(pin is < 2 or > 27 ? "FanGpioPin" : "FanOnTemperatureC", error.Message);
    }

    [Theory]
    [InlineData(2, 40)]
    [InlineData(12, 60)]
    [InlineData(14, 60)]
    [InlineData(27, 85)]
    public void FanPinsAndTemperaturesInRangeAreAllowed(int pin, int temperature)
    {
        new ImagerSettings { FanGpioPin = pin, FanOnTemperatureC = temperature }.Check();
    }

    [Fact]
    public void OutOfRangeFanValuesDoNotMatterWithFanControlOff()
    {
        new ImagerSettings { FanControl = false, FanGpioPin = 99, FanOnTemperatureC = 0 }.Check();
    }

    [Fact]
    public void FanOptionsAreRead()
    {
        var parsed = ImagerArguments.Parse(["--fan", "--fan-pin", "18", "--fan-temp", "65"]);

        Assert.True(parsed.FanControl);
        Assert.Equal(18, parsed.FanGpioPin);
        Assert.Equal(65, parsed.FanOnTemperatureC);
        Assert.False(ImagerArguments.Parse(["--no-fan"]).FanControl);
        Assert.Null(ImagerArguments.Parse([]).FanControl);
    }

    [Fact]
    public void FanAndNoFanTogetherAreRejected()
    {
        Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--fan", "--no-fan"]));
    }

    [Theory]
    [InlineData("--fan-pin", "fourteen")]
    [InlineData("--fan-pin", "-1")]
    [InlineData("--fan-temp", "60.5")]
    public void ANonNumericFanValueIsRejected(string option, string value)
    {
        var error = Assert.Throws<ArgumentException>(() => ImagerArguments.Parse([option, value]));
        Assert.Contains("whole number", error.Message);
    }
}
