using System.Text.Json;
using Xunit;

namespace VideoLoop.Imager.Tests;

public class HashingTests
{
    [Fact]
    public void Sha512CryptMatchesTheSpecificationTestVector()
    {
        // From https://www.akkadia.org/drepper/SHA-crypt.txt, the "Hello world!" / "saltstring" example.
        Assert.Equal(
            "$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1",
            Sha512Crypt.Hash("Hello world!", "saltstring"));
    }

    [Fact]
    public void Sha512CryptUsesAFreshSaltEachTime()
    {
        Assert.NotEqual(Sha512Crypt.Hash("same"), Sha512Crypt.Hash("same"));
    }

    [Fact]
    public void WifiKeyMatchesTheIeeeTestVector()
    {
        // IEEE 802.11i-2004, annex H.4: passphrase "password", SSID "IEEE".
        Assert.Equal("f42c6fc52df0ebef9ebb4b90b38a5f902e83fe1b135a70e23aed762e9710a12e", WifiPsk.Derive("IEEE", "password"));
    }

    [Fact]
    public void WifiPasswordsOutsideEightToSixtyThreeCharactersAreRefused()
    {
        Assert.Throws<ArgumentException>(() => WifiPsk.Derive("net", "short"));
    }
}

public class BootPartitionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("boot-").FullName;
    private readonly string source = Directory.CreateTempSubdirectory("src-").FullName;

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        Directory.Delete(source, recursive: true);
    }

    [Fact]
    public void WritesCloudInitPlayerFilesAndBootOptions()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\r\ndtparam=audio=on\r\n");
        File.WriteAllText(Path.Combine(root, "cmdline.txt"), "console=tty1 root=PARTUUID=abc rootwait\n");
        Assert.True(BootPartition.Looks(root));

        var script = Path.Combine(source, "install.sh");
        File.WriteAllText(script, "#!/bin/bash\r\necho hi\r\n");
        var video = Path.Combine(source, "clip.mkv");
        File.WriteAllBytes(video, [1, 2, 3, 13, 10]);
        var appSettings = Path.Combine(source, "appsettings.json");
        File.WriteAllText(appSettings, """{ "Player": { "Volume": 100, "VideoOutput": "gpu", "ExtraArguments": ["--gpu-context=drm"] } }""");

        var settings = new ImagerSettings { WifiSsid = "Home", HdmiPort = 1, Volume = 40, Audio = false };
        var answers = new CardAnswers("living-room", null, ["ssh-ed25519 AAAAkey me@pc"], WifiPsk.Derive("Home", "password1"));
        var payload = new Payload([(script, "install.sh"), (video, "video.mkv")], appSettings);

        BootPartition.Prepare(root, settings, answers, payload);

        var folder = Path.Combine(root, "videoloop");

        // Scripts get Linux line endings; the video is copied byte for byte (its 13,10 must survive).
        Assert.Equal("#!/bin/bash\necho hi\n", File.ReadAllText(Path.Combine(folder, "install.sh")));
        Assert.Equal(new byte[] { 1, 2, 3, 13, 10 }, File.ReadAllBytes(Path.Combine(folder, "video.mkv")));

        var app = File.ReadAllText(Path.Combine(folder, "appsettings.json"));
        Assert.Contains("vc4hdmi1", app);
        Assert.Contains("\"Volume\": 40", app);
        Assert.Equal(["--gpu-context=drm", "--aid=no"], ExtraArguments(app));
        Assert.Contains("\"VideoOutput\": \"gpu\"", app);
        Assert.Contains("vc4hdmi1", File.ReadAllText(Path.Combine(folder, "asound.conf")));

        var userData = File.ReadAllText(Path.Combine(root, "user-data"));
        Assert.StartsWith("#cloud-config\n", userData);
        Assert.Contains("hostname: \"living-room\"", userData);
        Assert.Contains("lock_passwd: true", userData);
        Assert.Contains("- \"ssh-ed25519 AAAAkey me@pc\"", userData);

        // The first-boot script is the one baked into the image, given the payload folder; nothing is run from
        // the boot partition.
        Assert.Contains("exec bash /opt/videoloop/firstboot.sh /boot/firmware/videoloop", userData);
        Assert.DoesNotContain("/boot/firmware/videoloop/firstboot.sh", userData);

        // The wizard is masked on the kernel command line instead (see below); anything cloud-init does about it
        // runs too late and printed a red FAILED line on a real Pi.
        Assert.DoesNotContain("bootcmd", userData);
        Assert.DoesNotContain("userconfig", userData);

        var network = File.ReadAllText(Path.Combine(root, "network-config"));
        Assert.Contains("\"Home\":", network);
        Assert.DoesNotContain("password1", network);

        Assert.Contains("dtoverlay=disable-bt", File.ReadAllText(Path.Combine(root, "config.txt")));
        var cmdline = File.ReadAllText(Path.Combine(root, "cmdline.txt"));
        Assert.Equal("console=tty1 root=PARTUUID=abc rootwait systemd.mask=userconfig.service quiet loglevel=3 logo.nologo vt.global_cursor_default=0 consoleblank=0 splash plymouth.ignore-serial-consoles\n", cmdline);
    }

    [Fact]
    public void AudioOffWorksWithoutExtraArgumentsInTheHostSettings()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");
        File.WriteAllText(Path.Combine(root, "cmdline.txt"), "console=tty1 root=PARTUUID=abc rootwait\n");
        var appSettings = Path.Combine(source, "appsettings.json");
        File.WriteAllText(appSettings, "{}");

        BootPartition.Prepare(root, new ImagerSettings { Audio = false }, new CardAnswers("pi", null, [], null), new Payload([], appSettings));

        Assert.Equal(["--aid=no"], ExtraArguments(File.ReadAllText(Path.Combine(root, "videoloop", "appsettings.json"))));
    }

    private static string[] ExtraArguments(string appSettings)
    {
        using var json = JsonDocument.Parse(appSettings);
        return [.. json.RootElement.GetProperty("Player").GetProperty("ExtraArguments").EnumerateArray().Select(a => a.GetString()!)];
    }

    [Fact]
    public void WizardIsMaskedOnTheKernelCommandLineEvenWithoutQuietBootAndOnlyOnce()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");
        File.WriteAllText(Path.Combine(root, "cmdline.txt"), "console=tty1 root=PARTUUID=abc rootwait\r\n");
        var appSettings = Path.Combine(source, "appsettings.json");
        File.WriteAllText(appSettings, "{}");
        var settings = new ImagerSettings { QuietBoot = false };
        var answers = new CardAnswers("pi", null, [], null);
        var payload = new Payload([], appSettings);

        // Twice, as when a card is prepared again: the option must not be repeated.
        BootPartition.Prepare(root, settings, answers, payload);
        BootPartition.Prepare(root, settings, answers, payload);

        Assert.Equal(
            "console=tty1 root=PARTUUID=abc rootwait systemd.mask=userconfig.service\n",
            File.ReadAllText(Path.Combine(root, "cmdline.txt")));
    }

    [Fact]
    public void ReadOnlyOverlayIsOnByDefaultAndTheOptOutFileFollowsTheLatestChoice()
    {
        File.WriteAllText(Path.Combine(root, "config.txt"), "[all]\n");
        File.WriteAllText(Path.Combine(root, "cmdline.txt"), "console=tty1 root=PARTUUID=abc rootwait\n");
        var appSettings = Path.Combine(source, "appsettings.json");
        File.WriteAllText(appSettings, "{}");
        var answers = new CardAnswers("pi", null, [], null);
        var payload = new Payload([], appSettings);
        var marker = Path.Combine(root, "videoloop", BootPartition.NoOverlayFile);

        // Default: no marker, so firstboot.sh switches the overlay on.
        Assert.True(new ImagerSettings().ReadOnlyOverlay);
        BootPartition.Prepare(root, new ImagerSettings(), answers, payload);
        Assert.False(File.Exists(marker));

        // Opted out: the marker is written, with Linux line endings like every text file on the card.
        BootPartition.Prepare(root, new ImagerSettings { ReadOnlyOverlay = false }, answers, payload);
        Assert.True(File.Exists(marker));
        Assert.DoesNotContain("\r", File.ReadAllText(marker));

        // Prepared again with the overlay on: the old marker must not linger.
        BootPartition.Prepare(root, new ImagerSettings(), answers, payload);
        Assert.False(File.Exists(marker));
    }
}

// Shares a collection with ImagerSettingsTests: loading an old settings file writes warnings through the static
// Report.Warning, which those tests capture.
[Collection(nameof(Report))]
public class ReleaseImageTests
{
    /// <summary>A SHA-256 as 64 hex digits (256 bits at 4 bits per digit).</summary>
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>One release as the GitHub API lists it, with the given attached file names.</summary>
    private static string Release(string tag, string published, bool draft = false, bool prerelease = false, params string[] assets)
    {
        var list = string.Join(",", assets.Select(a =>
            $$"""{ "name": "{{a}}", "size": 1234, "browser_download_url": "https://github.com/o/r/releases/download/{{tag}}/{{a}}" }"""));
        var publishedJson = published.Length == 0 ? "null" : $"\"{published}\"";
        return $$"""
            { "tag_name": "{{tag}}", "name": "Video Loop {{tag}}", "draft": {{(draft ? "true" : "false")}},
              "prerelease": {{(prerelease ? "true" : "false")}}, "published_at": {{publishedJson}}, "assets": [ {{list}} ] }
            """;
    }

    private static string Releases(params string[] releases)
    {
        return "[" + string.Join(",", releases) + "]";
    }

    [Fact]
    public void NewestByPublishDateWinsEvenWhenListedSecond()
    {
        var json = Releases(
            Release("image-v1.0.0", "2026-01-01T00:00:00Z", assets: ["videoloop-1.0.0.img.xz", "videoloop-1.0.0.img.xz.sha256"]),
            Release("image-v1.1.0", "2026-03-01T00:00:00Z", assets: ["videoloop-1.1.0.img.xz", "videoloop-1.1.0.img.xz.sha256"]));

        var choice = ReleaseImage.SelectNewest(json);

        Assert.NotNull(choice);
        Assert.Equal("image-v1.1.0", choice.Tag);
        Assert.Equal("Video Loop image-v1.1.0", choice.Title);
        Assert.Equal("videoloop-1.1.0.img.xz", choice.Image.Name);
        Assert.Equal(1234, choice.Image.Size);
        Assert.Equal("https://github.com/o/r/releases/download/image-v1.1.0/videoloop-1.1.0.img.xz", choice.Image.DownloadUrl);
        Assert.Equal("videoloop-1.1.0.img.xz.sha256", choice.Checksum.Name);
    }

    [Fact]
    public void DraftsPrereleasesAndUnpublishedReleasesAreSkipped()
    {
        var json = Releases(
            Release("image-v2.0.0", "2026-05-01T00:00:00Z", draft: true, assets: ["videoloop-2.0.0.img.xz", "videoloop-2.0.0.img.xz.sha256"]),
            Release("image-v2.0.0-test", "2026-04-01T00:00:00Z", prerelease: true, assets: ["videoloop-2.0.0-test.img.xz", "videoloop-2.0.0-test.img.xz.sha256"]),
            Release("image-v3.0.0", "", assets: ["videoloop-3.0.0.img.xz", "videoloop-3.0.0.img.xz.sha256"]),
            Release("image-v1.0.0", "2026-01-01T00:00:00Z", assets: ["videoloop-1.0.0.img.xz", "videoloop-1.0.0.img.xz.sha256"]));

        Assert.Equal("image-v1.0.0", ReleaseImage.SelectNewest(json)?.Tag);
    }

    [Fact]
    public void AReleaseWithoutAChecksumIsSkipped()
    {
        var json = Releases(
            Release("image-v1.1.0", "2026-03-01T00:00:00Z", assets: ["videoloop-1.1.0.img.xz"]),
            Release("image-v1.0.0", "2026-01-01T00:00:00Z", assets: ["videoloop-1.0.0.img.xz", "videoloop-1.0.0.img.xz.sha256"]));

        Assert.Equal("image-v1.0.0", ReleaseImage.SelectNewest(json)?.Tag);
    }

    [Fact]
    public void UnrelatedAssetsAreNotPicked()
    {
        var json = Releases(
            Release("v1.0.0", "2026-03-01T00:00:00Z", assets:
                ["videoloop-imager-win-x64.zip", "Source code.zip", "foo.img.xz", "foo.img.xz.sha256", "videoloop-imager-win-x64.zip.sha256"]));

        Assert.Null(ReleaseImage.SelectNewest(json));
    }

    [Fact]
    public void WithinAReleaseTheOrdinallyLastImageWithAChecksumIsTaken()
    {
        var json = Releases(
            Release("image-v1.0.0", "2026-01-01T00:00:00Z", assets:
                ["videoloop-b.img.xz", "videoloop-a.img.xz", "videoloop-a.img.xz.sha256", "videoloop-c.img.xz", "videoloop-b.img.xz.sha256"]));

        Assert.Equal("videoloop-b.img.xz", ReleaseImage.SelectNewest(json)?.Image.Name);
    }

    [Fact]
    public void NoReleasesOrNoMatchGivesNull()
    {
        Assert.Null(ReleaseImage.SelectNewest("[]"));
        Assert.Null(ReleaseImage.SelectNewest(Releases(Release("v1", "2026-01-01T00:00:00Z", assets: ["notes.txt"]))));
    }

    [Theory]
    [InlineData(Hash + "  videoloop-1.0.0.img.xz\n")]
    [InlineData(Hash + " *videoloop-1.0.0.img.xz\n")]
    [InlineData(Hash + "\n")]
    [InlineData(Hash + "  videoloop-1.0.0.img.xz\r\n")]
    public void Sha256FileFormsAreRead(string text)
    {
        Assert.Equal(Hash, ReleaseImage.ParseSha256File(text, "videoloop-1.0.0.img.xz"));
    }

    [Fact]
    public void Sha256IsReturnedInLowercase()
    {
        Assert.Equal(Hash, ReleaseImage.ParseSha256File(Hash.ToUpperInvariant() + "  x.img.xz", "x.img.xz"));
    }

    [Fact]
    public void Sha256FileWithSeveralLinesUsesTheLineNamingTheFile()
    {
        var other = new string('f', 64);
        var text = $"{other}  videoloop-0.9.0.img.xz\r\n{Hash}  videoloop-1.0.0.img.xz\r\n";

        Assert.Equal(Hash, ReleaseImage.ParseSha256File(text, "videoloop-1.0.0.img.xz"));
        Assert.Throws<InvalidDataException>(() => ReleaseImage.ParseSha256File(text, "videoloop-2.0.0.img.xz"));
    }

    [Fact]
    public void Sha256FileForAnotherFileOrWithAShortHashIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => ReleaseImage.ParseSha256File(Hash + "  other.img.xz", "videoloop-1.0.0.img.xz"));

        // 63 hex digits: one short of a SHA-256.
        Assert.Throws<InvalidDataException>(() => ReleaseImage.ParseSha256File(Hash[..63] + "  x.img.xz", "x.img.xz"));
    }

    [Theory]
    [InlineData("a/b?x=1")]
    [InlineData("../x")]
    [InlineData("a/..")]
    [InlineData("noslash")]
    public void ReleasesUrlRefusesAnythingButOwnerSlashName(string repository)
    {
        Assert.Throws<ArgumentException>(() => ReleaseImage.ReleasesUrl(repository));
    }

    [Fact]
    public void ReleasesUrlPointsAtTheGitHubApi()
    {
        Assert.Equal(
            "https://api.github.com/repos/NelsonLamprecht/videoloop-raspberrypi/releases?per_page=30",
            ReleaseImage.ReleasesUrl(ReleaseImage.DefaultRepository));
    }

    [Fact]
    public void OldSettingsFilesWithRemovedKeysStillLoad()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("settings-").FullName, "imager.json");
        File.WriteAllText(path, """{ "BundlePackages": true, "PublishFolder": "x", "Volume": 30 }""");

        var settings = ImagerSettings.Load(path);

        Assert.Equal(30, settings.Volume);
        Assert.Equal(ReleaseImage.DefaultRepository, settings.ImageRepository);
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }
}

public class ExpandedImageTests
{
    private const int Sector = 512;

    /// <summary>A tiny image: MBR, 1 MiB gap, a FAT32 boot partition of 4096 sectors, then a "root" partition of recognisable bytes.</summary>
    private static byte[] BuildImage(out int bootStart, out int bootSize, out int rootStart, out int rootSize)
    {
        bootStart = 2048;
        bootSize = 4096;
        rootStart = bootStart + bootSize;
        rootSize = 1024;
        var image = new byte[(rootStart + rootSize) * Sector];

        // MBR signature, then entries: 0x0C = FAT32 (LBA), 0x83 = Linux.
        image[510] = 0x55;
        image[511] = 0xAA;
        WriteEntry(image, 0, 0x0C, bootStart, bootSize);
        WriteEntry(image, 1, 0x83, rootStart, rootSize);

        // FAT32 boot sector: 512-byte sectors, 1 sector per cluster, 32 reserved, 2 FATs of 32 sectors each.
        // Byte offsets are the BPB fields named in ExpandedImage (11 bytes/sector ... 82 type text).
        var b = bootStart * Sector;
        BitConverter.GetBytes((ushort)Sector).CopyTo(image, b + 11);
        image[b + 13] = 1;
        BitConverter.GetBytes((ushort)32).CopyTo(image, b + 14);
        image[b + 16] = 2;
        BitConverter.GetBytes((uint)bootSize).CopyTo(image, b + 32);
        BitConverter.GetBytes((uint)32).CopyTo(image, b + 36);
        BitConverter.GetBytes((ushort)1).CopyTo(image, b + 48);
        BitConverter.GetBytes((ushort)6).CopyTo(image, b + 50);
        "FAT32   "u8.CopyTo(image.AsSpan(b + 82));

        // Marker bytes in the FAT and the data area, to prove they survive the move.
        var fat = b + (32 * Sector);
        image[fat] = 0xF8;
        image[fat + 8] = 0x77;
        var data = b + ((32 + 64) * Sector);
        for (var i = 0; i < 100; i++)
        {
            image[data + i] = (byte)(i + 1);
        }

        for (var i = 0; i < rootSize * Sector; i++)
        {
            image[(rootStart * Sector) + i] = (byte)(i % 251); // prime period, so no sector repeats another's bytes
        }

        return image;
    }

    /// <summary>MBR entry at 446 + 16 x index: type at +4, first sector at +8, size at +12.</summary>
    private static void WriteEntry(byte[] image, int index, byte type, int start, int size)
    {
        var at = 446 + (16 * index);
        image[at + 4] = type;
        BitConverter.GetBytes((uint)start).CopyTo(image, at + 8);
        BitConverter.GetBytes((uint)size).CopyTo(image, at + 12);
    }

    [Fact]
    public void BootPartitionGrowsAndTheRootPartitionMovesUp()
    {
        var image = BuildImage(out var bootStart, out var bootSize, out var rootStart, out var rootSize);
        using var expanded = new ExpandedImage(new MemoryStream(image), 8192L * Sector);
        var output = new MemoryStream();
        expanded.CopyTo(output);
        var result = output.ToArray();

        // 8192 sectors wanted, rounded to a MiB: the boot partition gains 4096 sectors.
        Assert.Equal(4096L * Sector, expanded.AddedBytes);
        Assert.Equal(image.Length + expanded.AddedBytes, result.Length);

        // Partition table.
        Assert.Equal(8192u, BitConverter.ToUInt32(result, 446 + 12));
        Assert.Equal((uint)(rootStart + 4096), BitConverter.ToUInt32(result, 446 + 16 + 8));
        Assert.Equal((uint)rootSize, BitConverter.ToUInt32(result, 446 + 16 + 12));

        // Boot sector: new total, and a FAT big enough for ~8160 clusters (+2 entries) at 128 entries a sector.
        var b = bootStart * Sector;
        Assert.Equal(8192u, BitConverter.ToUInt32(result, b + 32));
        var fatSize = BitConverter.ToUInt32(result, b + 36);
        Assert.True(fatSize * 128 >= 8192 - 32 - (2 * fatSize) + 2);
        Assert.Equal(result.Skip(b).Take(Sector), result.Skip(b + (6 * Sector)).Take(Sector));

        // FAT 1 and FAT 2 both keep their old entries, with the new ones free.
        foreach (var n in new[] { 0, 1 })
        {
            var fat = b + ((int)(32 + (n * fatSize)) * Sector);
            Assert.Equal(0xF8, result[fat]);
            Assert.Equal(0x77, result[fat + 8]);
            Assert.All(result.Skip(fat + 1000).Take((int)(fatSize * Sector) - 1000), x => Assert.Equal(0, x));
        }

        // Data area: the old bytes sit at the start of the new one, the rest is empty.
        var data = b + ((int)(32 + (2 * fatSize)) * Sector);
        Assert.Equal(Enumerable.Range(1, 100).Select(i => (byte)i), result.Skip(data).Take(100));
        Assert.All(result.Skip(data + ((bootSize - 96) * Sector)).Take((int)(8192 - 32 - (2 * fatSize) - (bootSize - 96)) * Sector), x => Assert.Equal(0, x));

        // Root partition: same bytes, new place.
        var oldRoot = image.Skip(rootStart * Sector).Take(rootSize * Sector);
        var newRoot = result.Skip((rootStart + 4096) * Sector).Take(rootSize * Sector);
        Assert.Equal(oldRoot, newRoot);

        // The hash is of the image as read, not as written.
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(image)), expanded.SourceSha256);
    }

    [Fact]
    public void AnImageThatAlreadyFitsComesThroughUnchanged()
    {
        var image = BuildImage(out _, out _, out _, out _);
        using var expanded = new ExpandedImage(new MemoryStream(image), 1000);
        var output = new MemoryStream();
        expanded.CopyTo(output);

        Assert.Equal(0, expanded.AddedBytes);
        Assert.Equal(image, output.ToArray());
    }

    [Fact]
    public void RandomHostnameTokenGivesFourLowercaseAlphanumerics()
    {
        var name = VideoLoop.Imager.ImagerJob.ExpandHostname("videoloop-{rand}", 1);
        Assert.Matches("^videoloop-[a-z0-9]{4}$", name);
        Assert.True(VideoLoop.Imager.ImagerJob.IsValidHostname(name));

        var distinct = Enumerable.Range(0, 20)
            .Select(_ => VideoLoop.Imager.ImagerJob.ExpandHostname("videoloop-{rand}", 1))
            .Distinct().Count();
        Assert.True(distinct > 1);
    }

    [Fact]
    public void CardNumberTokenStillWorks()
    {
        Assert.Equal("box-7", VideoLoop.Imager.ImagerJob.ExpandHostname("box-{n}", 7));
    }
}
