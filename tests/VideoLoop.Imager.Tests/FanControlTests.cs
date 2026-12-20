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
    public void GpioFanControlIsOnByDefaultWithTheCaseFanPinAndSixtyDegrees()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\r\ndtparam=audio=on\r\n");

        var config = Prepare(new ImagerSettings());

        // 14 = the official Pi 4 case fan's pin; 60000 = 60 °C in millidegrees.
        Assert.EndsWith(
            "\n\n# videoloop: fan control\n[all]\ndtoverlay=gpio-fan,gpiopin=14,temp=60000\n# videoloop: end fan control\n",
            config);
        Assert.StartsWith("[all]\ndtparam=audio=on\n", config);
        Assert.DoesNotContain("\r", config);
    }

    [Fact]
    public void ACustomPinAndTemperatureAreWritten()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        var config = Prepare(new ImagerSettings { FanGpioPin = 18, FanOnTemperatureC = 70 });

        Assert.Contains("\ndtoverlay=gpio-fan,gpiopin=18,temp=70000\n", config);
        Assert.Equal(1, Count(config, "gpio-fan"));
    }

    [Fact]
    public void NoFanControlWritesNoOverlayAndRemovesAnEarlierBlock()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { FanMode = FanMode.Off });

        Assert.DoesNotContain("gpio-fan", config);
        Assert.DoesNotContain(BootPartition.FanBlockStart, config);
        Assert.DoesNotContain(BootPartition.FanBlockEnd, config);
    }

    [Fact]
    public void NoFanControlLeavesAFanOverlayTheImagerDidNotWrite()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtoverlay=gpio-fan,gpiopin=18\n");

        var config = Prepare(new ImagerSettings { FanMode = FanMode.Off, QuietBoot = false, DisableBluetooth = false });

        Assert.Equal("[all]\ndtoverlay=gpio-fan,gpiopin=18\n", config);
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
        Assert.EndsWith("dtoverlay=gpio-fan,gpiopin=14,temp=65000\n# videoloop: end fan control\n", config);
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
        Assert.Contains("\ndtoverlay=gpio-fan,gpiopin=14,temp=60000\n", config);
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

        Assert.Equal("Gpio", (string?)json[nameof(ImagerSettings.FanMode)]);
        Assert.Equal(18, (int?)json[nameof(ImagerSettings.FanGpioPin)]);
        Assert.Equal(60, (int?)json[nameof(ImagerSettings.FanOnTemperatureC)]);
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(28, 60)]
    [InlineData(-14, 60)]
    [InlineData(14, 39)]
    [InlineData(14, 86)]
    [InlineData(14, 60000)]
    public void AFanPinOrTemperatureOutOfRangeIsRefused(int pin, int temperature)
    {
        var settings = new ImagerSettings { FanGpioPin = pin, FanOnTemperatureC = temperature };

        var error = Assert.Throws<InvalidOperationException>(settings.Check);
        Assert.Contains(pin is < 2 or > 27 ? "FanGpioPin" : "FanOnTemperatureC", error.Message);
    }

    [Theory]
    [InlineData(2, 40)]
    [InlineData(14, 60)]
    [InlineData(27, 85)]
    public void FanPinsAndTemperaturesInRangeAreAllowed(int pin, int temperature)
    {
        new ImagerSettings { FanGpioPin = pin, FanOnTemperatureC = temperature }.Check();
    }

    [Fact]
    public void OutOfRangeFanValuesDoNotMatterWithFanControlOff()
    {
        new ImagerSettings { FanMode = FanMode.Off, FanGpioPin = 99, FanOnTemperatureC = 0 }.Check();
    }

    [Fact]
    public void FanOptionsAreRead()
    {
        var parsed = ImagerArguments.Parse(["--fan", "gpio", "--fan-pin", "18", "--fan-temp", "65"]);

        Assert.Equal(FanMode.Gpio, parsed.FanMode);
        Assert.Equal(18, parsed.FanGpioPin);
        Assert.Equal(65, parsed.FanOnTemperatureC);
        Assert.Equal(FanMode.ArgonI2c, ImagerArguments.Parse(["--fan", "argon"]).FanMode);
        Assert.Equal(FanMode.Off, ImagerArguments.Parse(["--fan", "OFF"]).FanMode);
        Assert.Null(ImagerArguments.Parse([]).FanMode);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("ArgonI2c")]
    [InlineData("14")]
    public void AnUnknownFanModeIsRejected(string mode)
    {
        var error = Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--fan", mode]));
        Assert.Contains("gpio, argon or off", error.Message);
    }

    [Fact]
    public void FanWithoutAModeIsRejected()
    {
        Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--fan"]));
        Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--fan", "--list"]));
    }

    [Fact]
    public void TheOldNoFanFlagIsRejected()
    {
        Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--no-fan"]));
    }

    [Fact]
    public void ArgonModeSwitchesOnTheI2cBusInsteadOfTheGpioFanOverlay()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtoverlay=gpio-fan,gpiopin=14\n");

        var config = Prepare(new ImagerSettings { FanMode = FanMode.ArgonI2c, QuietBoot = false, DisableBluetooth = false });

        Assert.Equal("[all]\n\n# videoloop: fan control\n[all]\ndtparam=i2c_arm=on\n# videoloop: end fan control\n", config);
    }

    [Fact]
    public void SwitchingFromGpioToArgonReplacesTheBlock()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { FanMode = FanMode.ArgonI2c });

        Assert.Equal(1, Count(config, BootPartition.FanBlockStart));
        Assert.DoesNotContain("gpio-fan", config);
        Assert.Equal(1, Count(config, "dtparam=i2c_arm=on"));
    }

    [Theory]
    [InlineData(FanMode.ArgonI2c, "ArgonI2c")]
    [InlineData(FanMode.Gpio, "Gpio")]
    [InlineData(FanMode.Off, "Off")]
    public void TheFanModeAndTemperatureGoToTheHostSettings(FanMode mode, string expected)
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings { FanMode = mode, FanOnTemperatureC = 55 });

        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(root, CloudInit.PayloadFolder, "appsettings.json")))!;
        Assert.Equal(expected, (string?)json["Fan"]!["Mode"]);
        Assert.Equal(55, (int?)json["Fan"]!["OnTemperatureC"]);
    }

    [Fact]
    public void ArgonModeChecksTheTemperatureButNotThePin()
    {
        new ImagerSettings { FanMode = FanMode.ArgonI2c, FanGpioPin = 99 }.Check();

        var error = Assert.Throws<InvalidOperationException>(new ImagerSettings { FanMode = FanMode.ArgonI2c, FanOnTemperatureC = 30 }.Check);
        Assert.Contains("FanOnTemperatureC", error.Message);
    }

    [Fact]
    public void AnUndefinedFanModeIsRefused()
    {
        var error = Assert.Throws<InvalidOperationException>(new ImagerSettings { FanMode = (FanMode)7 }.Check);
        Assert.Contains("FanMode", error.Message);
    }

    [Fact]
    public void TheFanModeIsReadByNameFromTheSettingsFile()
    {
        var file = Path.Combine(source, "imager.json");
        File.WriteAllText(file, "{ \"FanMode\": \"ArgonI2c\" }");

        Assert.Equal(FanMode.ArgonI2c, ImagerSettings.Load(file).FanMode);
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
