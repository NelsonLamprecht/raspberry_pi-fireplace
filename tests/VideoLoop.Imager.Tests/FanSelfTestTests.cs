using Xunit;

namespace VideoLoop.Imager.Tests;

public class FanSelfTestTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("boot-").FullName;
    private readonly string source = Directory.CreateTempSubdirectory("src-").FullName;

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        Directory.Delete(source, recursive: true);
    }

    private string Marker => Path.Combine(root, "videoloop", BootPartition.NoFanSelfTestFile);

    /// <summary>Prepares the boot partition in <see cref="root"/>.</summary>
    private void Prepare(ImagerSettings settings)
    {
        var appSettings = Path.Combine(source, "appsettings.json");
        File.WriteAllText(appSettings, "{}");
        if (!File.Exists(Path.Combine(root, "config.txt")))
        {
            File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");
        }

        if (!File.Exists(Path.Combine(root, "cmdline.txt")))
        {
            File.WriteAllText(Path.Combine(root, "cmdline.txt"), "console=tty1 root=PARTUUID=abc rootwait\n");
        }

        BootPartition.Prepare(root, settings, new CardAnswers("pi", null, [], null), new Payload([], appSettings));
    }

    [Fact]
    public void TheFanSelfTestIsOnByDefaultAndTheOptOutFileFollowsTheLatestChoice()
    {
        // Default: no marker, so fan-selftest.sh spins the fan at boot.
        Assert.True(new ImagerSettings().FanSelfTest);
        Prepare(new ImagerSettings());
        Assert.False(File.Exists(Marker));

        // Opted out: the marker is written, with Linux line endings like every text file on the card.
        Prepare(new ImagerSettings { FanSelfTest = false });
        Assert.True(File.Exists(Marker));
        Assert.DoesNotContain("\r", File.ReadAllText(Marker));

        // Prepared again with the test on: the old marker must not linger.
        Prepare(new ImagerSettings());
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void TheFanSelfTestMarkerDoesNotTouchTheOverlayMarker()
    {
        Prepare(new ImagerSettings { FanSelfTest = false });

        Assert.True(File.Exists(Marker));
        Assert.False(File.Exists(Path.Combine(root, "videoloop", BootPartition.NoOverlayFile)));
    }

    [Fact]
    public void TheFanSelfTestSettingIsRecordedInProvenance()
    {
        var json = Provenance.RedactedSettings(new ImagerSettings { FanSelfTest = false });

        Assert.False((bool?)json[nameof(ImagerSettings.FanSelfTest)]);
    }

    [Fact]
    public void FanSelfTestOptionsAreRead()
    {
        Assert.True(ImagerArguments.Parse(["--fan-self-test"]).FanSelfTest);
        Assert.False(ImagerArguments.Parse(["--no-fan-self-test"]).FanSelfTest);
        Assert.Null(ImagerArguments.Parse([]).FanSelfTest);
    }

    [Fact]
    public void FanSelfTestAndNoFanSelfTestTogetherAreRejected()
    {
        Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--fan-self-test", "--no-fan-self-test"]));
    }

    [Fact]
    public void TheUsageListsTheFanSelfTestOptions()
    {
        Assert.Contains("--fan-self-test / --no-fan-self-test", ImagerArguments.Usage);
    }
}
