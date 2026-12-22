using Xunit;

namespace VideoLoop.Imager.Tests;

public class BootOptionsTests : IDisposable
{
    private const string BootOptionsBlock =
        "# videoloop: boot options\n[all]\ndisable_splash=1\ndtoverlay=disable-bt\n# videoloop: end boot options\n";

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

    private string Cmdline => File.ReadAllText(Path.Combine(root, "cmdline.txt"));

    private static int Count(string text, string part)
    {
        return text.Split('\n').Count(line => line.Contains(part, StringComparison.Ordinal));
    }

    [Fact]
    public void PreparingThreeTimesWithEverythingOnGivesTheSameFiles()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\ndtparam=audio=on\n");

        var settings = new ImagerSettings();
        var first = Prepare(settings);
        var firstCmdline = Cmdline;
        var second = Prepare(settings);
        var third = Prepare(settings);

        Assert.Equal(first, second);
        Assert.Equal(first, third);
        Assert.Equal(firstCmdline, Cmdline);
        Assert.Equal(1, Count(third, "disable_splash=1"));
        Assert.Equal(1, Count(third, "dtoverlay=disable-bt"));
        Assert.StartsWith("[all]\ndtparam=audio=on\n\n" + AutoDetectTests.AutoDetectBlock + "\n" + BootOptionsBlock + "\n# videoloop: shutdown button\n", third);
        Assert.Single(Cmdline.Split(' '), option => option.Trim() == "quiet");
    }

    [Fact]
    public void LegacySectionsFromEarlierImagersAreCleanedUp()
    {
        // What earlier imager versions left after two runs: one unmarked section per run, before the marked blocks.
        File.WriteAllText(
            Path.Combine(root, "config.txt"),
            "[all]\ndtparam=audio=on\n\n# Added by the Video Loop imager\n[all]\ndisable_splash=1\ndtoverlay=disable-bt\n" +
            "\n# Added by the Video Loop imager\n[all]\ndisable_splash=1\ndtoverlay=disable-bt\n" +
            "\n# videoloop: fan control\n[all]\ndtoverlay=gpio-fan,gpiopin=12,temp=70000\n# videoloop: end fan control\n");

        var config = Prepare(new ImagerSettings { ShutdownButton = false, FanControl = false });

        Assert.Equal("[all]\ndtparam=audio=on\n\n" + AutoDetectTests.AutoDetectBlock + "\n" + BootOptionsBlock, config);
    }

    [Fact]
    public void BothOptionsOffRemoveTheBlock()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { QuietBoot = false, DisableBluetooth = false, ShutdownButton = false, FanControl = false });

        Assert.Equal("[all]\n\n" + AutoDetectTests.AutoDetectBlock, config);
    }

    [Fact]
    public void OnlyTheChosenOptionIsWritten()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");

        var config = Prepare(new ImagerSettings { QuietBoot = false, ShutdownButton = false, FanControl = false });

        Assert.Equal("[all]\n\n" + AutoDetectTests.AutoDetectBlock + "\n# videoloop: boot options\n[all]\ndtoverlay=disable-bt\n# videoloop: end boot options\n", config);
    }

    [Fact]
    public void AHandAddedBluetoothOverlayElsewhereIsKept()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[pi4]\ndtoverlay=disable-bt\n[all]\ndisable_splash=1\n");

        Prepare(new ImagerSettings());
        var config = Prepare(new ImagerSettings { QuietBoot = false, DisableBluetooth = false, ShutdownButton = false, FanControl = false });

        Assert.Equal("[pi4]\ndtoverlay=disable-bt\n[all]\ndisable_splash=1\n\n" + AutoDetectTests.AutoDetectBlock, config);
    }
}
