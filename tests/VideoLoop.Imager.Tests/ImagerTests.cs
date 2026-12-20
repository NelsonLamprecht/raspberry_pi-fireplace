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

public class DebVersionTests
{
    [Theory]
    [InlineData("1.0~rc1", "1.0")]
    [InlineData("1.9", "1.10")]
    [InlineData("2.0", "1:0.1")]
    [InlineData("1.0-1", "1.0-1+rpt1")]
    [InlineData("2.41-12", "2.41-12+deb13u1")]
    [InlineData("1.0a", "1.0+")]
    [InlineData("7:7.1.1-1+b1", "7:7.1.1-1+rpt1")]
    public void OlderSortsFirst(string older, string newer)
    {
        Assert.True(DebVersion.Compare(older, newer) < 0);
        Assert.True(DebVersion.Compare(newer, older) > 0);
    }

    [Fact]
    public void EqualVersionsCompareEqual()
    {
        Assert.Equal(0, DebVersion.Compare("1:2.0-1", "1:2.0-1"));
        Assert.Equal(0, DebVersion.Compare("1.01", "1.1"));
    }
}

public class ResolverTests
{
    private const string Packages = """
        Package: mpv
        Version: 0.40.0-1
        Priority: optional
        Depends: libmpv2 (= 0.40.0-1), libc6 (>= 2.38), libasound2t64 | liboss
        Recommends: yt-dlp
        Filename: pool/main/m/mpv/mpv_0.40.0-1_arm64.deb
        Size: 100
        SHA256: aa

        Package: libmpv2
        Version: 0.40.0-1
        Priority: optional
        Depends: libavcodec61 (>= 7:7.0), libgl1
        Filename: pool/main/m/mpv/libmpv2_0.40.0-1_arm64.deb
        Size: 200
        SHA256: bb

        Package: libavcodec61
        Version: 7:7.1.1-1
        Priority: optional
        Filename: pool/main/f/ffmpeg/libavcodec61_7.1.1-1_arm64.deb
        Size: 300
        SHA256: cc

        Package: libglvnd-gl
        Version: 1.7.0-1
        Priority: optional
        Provides: libgl1
        Filename: pool/main/libg/libglvnd-gl_1.7.0-1_arm64.deb
        Size: 50
        SHA256: dd

        Package: libc6
        Version: 2.41-12
        Priority: required
        Filename: pool/main/g/glibc/libc6_2.41-12_arm64.deb
        Size: 999
        SHA256: ee

        Package: libasound2t64
        Version: 1.2.14-1
        Priority: optional
        Filename: pool/main/a/alsa-lib/libasound2t64_1.2.14-1_arm64.deb
        Size: 60
        SHA256: ff

        Package: alsa-utils
        Version: 1.2.14-1
        Priority: optional
        Depends: libasound2t64
        Filename: pool/main/a/alsa-utils/alsa-utils_1.2.14-1_arm64.deb
        Size: 70
        SHA256: 11
        """;

    // The Raspberry Pi archive's build of the same library, with a higher version: it must win.
    private const string PiPackages = """
        Package: libavcodec61
        Version: 7:7.1.1-1+rpt1
        Priority: optional
        Filename: pool/main/f/ffmpeg/libavcodec61_7.1.1-1+rpt1_arm64.deb
        Size: 310
        SHA256: 99
        """;

    [Fact]
    public void ResolvesDependenciesSkipsTheBaseSystemAndPrefersTheNewestBuild()
    {
        var index = new PackageIndex();
        index.Add("https://pi.example", PiPackages);
        index.Add("https://debian.example", Packages);

        var result = index.Resolve(["mpv", "alsa-utils"]);
        var names = result.Select(p => p.Name).ToList();

        Assert.Equal(["alsa-utils", "libasound2t64", "libavcodec61", "libglvnd-gl", "libmpv2", "mpv"], names);
        Assert.DoesNotContain("libc6", names);
        Assert.DoesNotContain("yt-dlp", names);
        Assert.Equal("7:7.1.1-1+rpt1", result.Single(p => p.Name == "libavcodec61").Version);
        Assert.Equal("https://pi.example/pool/main/f/ffmpeg/libavcodec61_7.1.1-1+rpt1_arm64.deb", result.Single(p => p.Name == "libavcodec61").Url);
    }

    [Fact]
    public void MissingDependencyIsAnError()
    {
        var index = new PackageIndex();
        index.Add("https://debian.example", "Package: mpv\nVersion: 1\nDepends: nothere\nFilename: a.deb\nSize: 1\nSHA256: 00\n");
        Assert.Throws<InvalidOperationException>(() => index.Resolve(["mpv"]));
    }

    // A trimmed-down image: libc6 and systemd's libraries are installed at older versions than the repository
    // has, and an "important" package (libasound2t64 is marked important here) is not installed at all.
    private const string UpgradePackages = """
        Package: player
        Version: 1.0-1
        Priority: optional
        Depends: libc6 (>= 2.36), libsystemd0 (>= 257.9), libasound2t64
        Filename: pool/main/p/player/player_1.0-1_arm64.deb
        Size: 10
        SHA256: 01

        Package: libc6
        Version: 2.41-12
        Priority: required
        Source: glibc
        Filename: pool/main/g/glibc/libc6_2.41-12_arm64.deb
        Size: 20
        SHA256: 02

        Package: libsystemd0
        Version: 257.9-1
        Priority: optional
        Source: systemd
        Depends: libc6 (>= 2.38)
        Filename: pool/main/s/systemd/libsystemd0_257.9-1_arm64.deb
        Size: 30
        SHA256: 03

        Package: systemd
        Version: 257.9-1
        Priority: important
        Depends: libsystemd0 (= 257.9-1)
        Filename: pool/main/s/systemd/systemd_257.9-1_arm64.deb
        Size: 40
        SHA256: 04

        Package: libudev1
        Version: 257.9-1
        Priority: optional
        Source: systemd (257.9-1)
        Filename: pool/main/s/systemd/libudev1_257.9-1_arm64.deb
        Size: 50
        SHA256: 05

        Package: libasound2t64
        Version: 1.2.14-1
        Priority: important
        Source: alsa-lib
        Filename: pool/main/a/alsa-lib/libasound2t64_1.2.14-1_arm64.deb
        Size: 60
        SHA256: 06
        """;

    private static readonly Dictionary<string, string> Installed = new()
    {
        ["libc6"] = "2.41-12",
        ["libsystemd0"] = "257.8-1",
        ["systemd"] = "257.8-1",

        // Installed and already at the repository's version: an unrelated same-source sibling that needs nothing.
        ["libudev1"] = "257.9-1",
    };

    private static List<string> ResolveUpgrade()
    {
        var index = new PackageIndex();
        index.Add("https://debian.example", UpgradePackages);
        return index.Resolve(["player"], Installed).Select(p => p.Name).ToList();
    }

    [Fact]
    public void DependencySatisfiedByTheInstalledVersionIsNotBundled()
    {
        Assert.DoesNotContain("libc6", ResolveUpgrade());
        Assert.DoesNotContain("libudev1", ResolveUpgrade());
    }

    [Fact]
    public void DependencyNeedingANewerVersionIsBundledWithItsInstalledSameSourceSiblings()
    {
        var names = ResolveUpgrade();

        Assert.Contains("libsystemd0", names);

        // systemd is installed and "important", so the old heuristic skipped it, but it depends on exactly the
        // libsystemd0 being installed and has to be upgraded with it.
        Assert.Contains("systemd", names);
    }

    [Fact]
    public void ImportantPackageThatIsNotInstalledIsBundled()
    {
        Assert.Equal(["libasound2t64", "libsystemd0", "player", "systemd"], ResolveUpgrade());
    }
}

public class InstalledPackagesTests
{
    private const string Manifest = """
        Desired=Unknown/Install/Remove/Purge/Hold
        | Status=Not/Inst/Conf-files/Unpacked/halF-conf/Half-inst/trig-aWait/Trig-pend
        |/ Err?=(none)/Reinst-required (Status,Err: uppercase=bad)
        ||/ Name                 Version            Architecture Description
        +++-====================-==================-============-=================================
        ii  adduser              3.152              all          add and remove users and groups
        ii  libc6:arm64          2.41-12+rpt1       arm64        GNU C Library: Shared libraries
        rc  libold1:arm64        1.0-1              arm64        a removed library with config left
        ii  systemd              257.8-1~deb13u2    arm64        system and service manager

        """;

    [Fact]
    public void ParsesInstalledLinesStripsTheArchitectureAndSkipsEverythingElse()
    {
        var installed = InstalledPackages.Parse(Manifest);

        Assert.Equal(3, installed.Count);
        Assert.Equal("3.152", installed["adduser"]);
        Assert.Equal("2.41-12+rpt1", installed["libc6"]);
        Assert.Equal("257.8-1~deb13u2", installed["systemd"]);
        Assert.False(installed.ContainsKey("libold1"));
    }

    [Fact]
    public void LocalImageManifestIsLookedForBesideTheImage()
    {
        var folder = Path.Combine("cards", "images");
        var candidates = InstalledPackages.LocalCandidates(Path.Combine(folder, "2025-12-04-raspios-trixie-arm64-lite.img.xz")).ToList();

        Assert.Equal(Path.Combine(folder, "2025-12-04-raspios-trixie-arm64-lite.info"), candidates[0]);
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
        File.WriteAllText(appSettings, """{ "Player": { "Volume": 100, "VideoOutput": "drm" } }""");

        var settings = new ImagerSettings { WifiSsid = "Home", HdmiPort = 1, Volume = 40, Audio = false };
        var answers = new CardAnswers("living-room", null, ["ssh-ed25519 AAAAkey me@pc"], WifiPsk.Derive("Home", "password1"));
        var payload = new Payload([(script, "install.sh"), (video, "video.mkv")], appSettings, null);

        BootPartition.Prepare(root, settings, answers, payload);

        var folder = Path.Combine(root, "videoloop");

        // Scripts get Linux line endings; the video is copied byte for byte (its 13,10 must survive).
        Assert.Equal("#!/bin/bash\necho hi\n", File.ReadAllText(Path.Combine(folder, "install.sh")));
        Assert.Equal(new byte[] { 1, 2, 3, 13, 10 }, File.ReadAllBytes(Path.Combine(folder, "video.mkv")));

        var app = File.ReadAllText(Path.Combine(folder, "appsettings.json"));
        Assert.Contains("vc4hdmi1", app);
        Assert.Contains("\"Volume\": 40", app);
        Assert.Contains("--aid=no", app);
        Assert.Contains("\"VideoOutput\": \"drm\"", app);
        Assert.Contains("vc4hdmi1", File.ReadAllText(Path.Combine(folder, "asound.conf")));

        var userData = File.ReadAllText(Path.Combine(root, "user-data"));
        Assert.StartsWith("#cloud-config\n", userData);
        Assert.Contains("hostname: \"living-room\"", userData);
        Assert.Contains("lock_passwd: true", userData);
        Assert.Contains("- \"ssh-ed25519 AAAAkey me@pc\"", userData);
        Assert.Contains("/boot/firmware/videoloop/firstboot.sh", userData);
        Assert.Contains("userconfig.service", userData);

        // The wizard is skipped with a runtime drop-in (shows as "skipped"), not cancelled with
        // "mask --now" (which printed a red FAILED line on the console).
        Assert.Contains("bootcmd:\n  - |\n    mkdir -p /run/systemd/system/userconfig.service.d\n", userData);
        Assert.Contains("printf '[Unit]\\nConditionPathExists=/nonexistent-videoloop-skip\\n' > /run/systemd/system/userconfig.service.d/videoloop-skip.conf", userData);
        Assert.Contains("ConditionPathExists=", userData);
        Assert.Contains("    systemctl daemon-reload || true\n", userData);
        Assert.DoesNotContain("mask --now", userData);

        var network = File.ReadAllText(Path.Combine(root, "network-config"));
        Assert.Contains("\"Home\":", network);
        Assert.DoesNotContain("password1", network);

        Assert.Contains("dtoverlay=disable-bt", File.ReadAllText(Path.Combine(root, "config.txt")));
        var cmdline = File.ReadAllText(Path.Combine(root, "cmdline.txt"));
        Assert.Equal("console=tty1 root=PARTUUID=abc rootwait quiet loglevel=3 logo.nologo vt.global_cursor_default=0 consoleblank=0\n", cmdline);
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

        image[510] = 0x55;
        image[511] = 0xAA;
        WriteEntry(image, 0, 0x0C, bootStart, bootSize);
        WriteEntry(image, 1, 0x83, rootStart, rootSize);

        // FAT32 boot sector: 512-byte sectors, 1 sector per cluster, 32 reserved, 2 FATs of 32 sectors each.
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
            image[(rootStart * Sector) + i] = (byte)(i % 251);
        }

        return image;
    }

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
