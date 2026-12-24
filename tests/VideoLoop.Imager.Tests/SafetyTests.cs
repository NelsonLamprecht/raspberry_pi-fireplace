using System.Security.Cryptography;
using Xunit;

namespace VideoLoop.Imager.Tests;

/// <summary>The rules that keep the imager from wiping the wrong disk.</summary>
public class DiskRulesTests
{
    [Theory]
    [InlineData(true, true, 16_000_000_000, "running system")]
    [InlineData(false, false, 16_000_000_000, "not a removable")]
    [InlineData(false, true, 0, "no card")]
    [InlineData(false, true, 64_000_000_001, "bigger than 64 GB")]
    [InlineData(false, true, 64_000_000_000, null)]
    public void OnlyARemovableCardOfAllowedSizeMayBeWritten(bool holdsSystem, bool removable, long size, string? refusal)
    {
        var refused = DiskRules.Refuse(holdsSystem, removable, size, new ImagerSettings { MaxDiskSizeGb = 64 });

        if (refusal is null)
        {
            Assert.Null(refused);
        }
        else
        {
            Assert.Contains(refusal, refused);
        }
    }
}

public class DiskRecheckTests
{
    private static DiskInfo Card(long size = 16_000_000_000, string serial = "serial:0x1234") =>
        new("/dev/sdb", "Generic SD Reader", size, "USB", [], null, serial);

    [Fact]
    public void TheSameCardPasses()
    {
        var fresh = Card();

        Assert.Same(fresh, DiskPlatform.CheckUnchanged(Card(), fresh));
    }

    [Fact]
    public void ADifferentSizeIsRefused()
    {
        Assert.Throws<IOException>(() => DiskPlatform.CheckUnchanged(Card(), Card(size: 32_000_000_000)));
    }

    [Theory]
    [InlineData("serial:0x9999")]
    [InlineData("")]
    public void ADifferentOrMissingSerialIsRefused(string freshSerial)
    {
        var error = Assert.Throws<IOException>(() => DiskPlatform.CheckUnchanged(Card(), Card(serial: freshSerial)));

        Assert.Contains("serial", error.Message);
    }

    [Fact]
    public void WithoutAnySerialTheSizeDecides()
    {
        Assert.NotNull(DiskPlatform.CheckUnchanged(Card(serial: ""), Card(serial: "")));
    }

    [Fact]
    public void ACardThatIsNoLongerAllowedIsRefused()
    {
        var fresh = Card() with { RefusedBecause = "it holds the running system or this program" };

        Assert.Throws<IOException>(() => DiskPlatform.CheckUnchanged(Card(), fresh));
    }
}

// Shares a collection with ImagerSettingsTests: these write warnings through the static Report.Warning, which
// those tests capture, so the two must never run at the same time.
[Collection(nameof(Report))]
public class OsImageSourceTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("osimage-").FullName;

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    private string Image()
    {
        var path = Path.Combine(folder, "videoloop-1.0.0.img");
        File.WriteAllBytes(path, new byte[1024]);
        return path;
    }

    [Theory]
    [InlineData("http://example.com/videoloop.img.xz")]
    [InlineData("HTTP://example.com/videoloop.img.xz")]
    public async Task PlainHttpUrlsAreRefusedBeforeAnyDownload(string url)
    {
        var settings = new ImagerSettings { ImagePath = url, AllowUnverifiedImage = true };

        var error = await Assert.ThrowsAsync<ArgumentException>(() => OsImage.GetAsync(settings, CancellationToken.None));

        Assert.Contains("https://", error.Message);
    }

    [Fact]
    public void OnlyHttpsCountsAsAnAcceptedUrl()
    {
        Assert.True(OsImage.IsHttpsUrl("https://example.com/a.img.xz"));
        Assert.False(OsImage.IsHttpsUrl("http://example.com/a.img.xz"));
        Assert.False(OsImage.IsHttpsUrl("a.img.xz"));
        Assert.True(OsImage.IsHttpUrl("http://example.com/a.img.xz"));
    }

    [Fact]
    public async Task ALocalImageWithoutASha256FileIsRefused()
    {
        var settings = new ImagerSettings { ImagePath = Image() };

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OsImage.GetAsync(settings, CancellationToken.None));

        Assert.Contains("--allow-unverified", error.Message);
    }

    [Fact]
    public async Task AllowUnverifiedWritesItAndSaysItWasNotChecked()
    {
        var settings = new ImagerSettings { ImagePath = Image(), AllowUnverifiedImage = true };

        var info = await OsImage.GetAsync(settings, CancellationToken.None);

        Assert.False(info.Sha256Verified);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(new byte[1024])), info.CompressedSha256);
    }

    [Fact]
    public async Task ALocalImageWithItsSha256FileIsChecked()
    {
        var image = Image();
        var sha = Convert.ToHexStringLower(SHA256.HashData(new byte[1024]));
        File.WriteAllText(image + ".sha256", $"{sha}  {Path.GetFileName(image)}\n");

        var info = await OsImage.GetAsync(new ImagerSettings { ImagePath = image }, CancellationToken.None);

        Assert.True(info.Sha256Verified);
    }

    [Fact]
    public void AllowUnverifiedIsACommandLineFlagOnly()
    {
        Assert.True(ImagerArguments.Parse(["--os-image", "x.img", "--allow-unverified"]).AllowUnverified);
        Assert.False(ImagerArguments.Parse([]).AllowUnverified);

        // Never read from imager.json: a key with its name is reported as unknown and ignored.
        Assert.Equal(["AllowUnverifiedImage"], ImagerSettings.UnknownKeys("""{ "AllowUnverifiedImage": true }"""));
    }

    [Fact]
    public void ProvenanceRecordsWhetherTheImageWasChecked()
    {
        var settings = new ImagerSettings { AllowUnverifiedImage = true };
        var image = new OsImageInfo("x", "x.img", 0, null, "local file", "cloudinit-rpi", Sha256Verified: false);
        var video = new VideoFile("/v/loop.mkv", "loop.mkv", 1, new string('c', 64));

        var json = Provenance.Build(DateTimeOffset.UnixEpoch, settings, new CardAnswers("h", null, [], null), image, video, new Provenance.WriteChecks(null, true, 0));

        Assert.False((bool?)json["checks"]?["imageSha256Checked"]);
        Assert.True((bool?)json["checks"]?["unverifiedImageAllowed"]);
        Assert.Null(json["settings"]?["AllowUnverifiedImage"]);
    }
}

public class SettingsCheckTests
{
    [Fact]
    public void AutoUpdatesWithTheReadOnlyOverlayIsRefused()
    {
        var settings = new ImagerSettings { AutoUpdates = true };

        var error = Assert.Throws<InvalidOperationException>(settings.Check);

        Assert.Contains("ReadOnlyOverlay", error.Message);
    }

    [Fact]
    public void AutoUpdatesWithoutTheOverlayIsAllowed()
    {
        new ImagerSettings { AutoUpdates = true, ReadOnlyOverlay = false }.Check();
        new ImagerSettings().Check();
    }
}
