using System.Security.Cryptography;
using Xunit;

namespace VideoLoop.Imager.Tests;

/// <summary>
/// The Linux disk listing rules, run against a fake /sys, /proc and /dev tree in a temporary folder (LinuxSysfs
/// takes every path under a root folder), so they need no real disk and run on any operating system.
/// </summary>
public class LinuxSysfsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sysfs-").FullName;

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
    }

    /// <summary>Writes a file under the fake root, creating its folders.</summary>
    private void Put(string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text + "\n");
    }

    /// <summary>A disk under sys/block: size in 512-byte units, removable flag, and its partitions.</summary>
    private void Disk(string name, long sectors, bool removable, params string[] partitions)
    {
        Put($"sys/block/{name}/size", sectors.ToString());
        Put($"sys/block/{name}/removable", removable ? "1" : "0");
        Put($"sys/block/{name}/device/vendor", "Generic");
        Put($"sys/block/{name}/device/model", "SD Reader");
        foreach (var partition in partitions)
        {
            // The kernel puts a "partition" file (the partition number) in every partition's folder.
            Put($"sys/block/{name}/{partition}/partition", "1");
        }
    }

    private void Mounts(params string[] lines)
    {
        Put("proc/mounts", string.Join("\n", lines));
    }

    /// <summary>16 GB in the kernel's 512-byte units.</summary>
    private const long SixteenGb = 16_000_000_000 / 512;

    [Fact]
    public void ARemovableUnmountedCardMayBeWritten()
    {
        Disk("sdb", SixteenGb, removable: true, "sdb1", "sdb2");
        Mounts("/dev/nvme0n1p2 / ext4 rw 0 0");

        var disk = Assert.Single(new LinuxSysfs(root).List(new ImagerSettings()));

        Assert.Equal("/dev/sdb", disk.Id);
        Assert.Equal(16_000_000_000 / 512 * 512, disk.SizeBytes);
        Assert.Equal("Generic SD Reader", disk.Model);
        Assert.True(disk.CanWrite, disk.RefusedBecause);
    }

    [Fact]
    public void OnlySdAndMmcblkDisksAreListed()
    {
        Disk("sdb", SixteenGb, removable: true);
        Disk("mmcblk0", SixteenGb, removable: false);
        Put("sys/block/mmcblk0/device/type", "SD");
        Disk("nvme0n1", SixteenGb, removable: false);
        Disk("loop0", SixteenGb, removable: false);
        Mounts();

        var ids = new LinuxSysfs(root).List(new ImagerSettings()).Select(d => d.Id).ToList();

        Assert.Equal(["/dev/mmcblk0", "/dev/sdb"], ids);
    }

    [Fact]
    public void ABuiltInSdSlotIsRemovableButEmmcIsNot()
    {
        Disk("mmcblk0", SixteenGb, removable: false);
        Put("sys/block/mmcblk0/device/type", "SD");
        Disk("mmcblk1", SixteenGb, removable: false);
        Put("sys/block/mmcblk1/device/type", "MMC");
        Mounts();

        var disks = new LinuxSysfs(root).List(new ImagerSettings());

        Assert.True(disks.Single(d => d.Id == "/dev/mmcblk0").CanWrite);
        Assert.Contains("not a removable", disks.Single(d => d.Id == "/dev/mmcblk1").RefusedBecause);
    }

    [Theory]
    [InlineData("/dev/sdb1 / ext4 rw 0 0", false)]
    [InlineData("/dev/sdb1 /home ext4 rw 0 0", false)]
    [InlineData("/dev/sdb1 /media/me/bootfs vfat rw 0 0", true)]
    [InlineData("/dev/sdb1 /run/media/me/bootfs vfat rw 0 0", true)]
    [InlineData("/dev/sdb1 /mnt/card vfat rw 0 0", true)]
    public void APartitionMountedOutsideTheMediaFoldersMarksASystemDisk(string mountLine, bool allowed)
    {
        Disk("sdb", SixteenGb, removable: true, "sdb1");
        Mounts(mountLine);

        var disk = Assert.Single(new LinuxSysfs(root).List(new ImagerSettings()));

        Assert.Equal(allowed, disk.CanWrite);
    }

    [Fact]
    public void SwapAndHoldersMarkASystemDisk()
    {
        Disk("sdb", SixteenGb, removable: true, "sdb1");
        Disk("sdc", SixteenGb, removable: true, "sdc1");
        Put("proc/swaps", "Filename Type Size Used Priority\n/dev/sdb1 partition 1000 0 -2");

        // sdc1 is part of LVM, RAID or an encrypted volume: something holds it.
        Directory.CreateDirectory(Path.Combine(root, "sys/block/sdc/sdc1/holders/dm-0"));
        Mounts();

        var disks = new LinuxSysfs(root).List(new ImagerSettings());

        Assert.All(disks, d => Assert.Contains("running system", d.RefusedBecause));
    }

    [Fact]
    public void ADiskBiggerThanMaxDiskSizeGbIsRefused()
    {
        Disk("sdb", 128_000_000_000 / 512, removable: true);
        Mounts();

        var disk = Assert.Single(new LinuxSysfs(root).List(new ImagerSettings { MaxDiskSizeGb = 64 }));

        Assert.Contains("bigger than 64 GB", disk.RefusedBecause);
    }

    [Fact]
    public void PartitionsAreTheKernelsListNotANamePrefixMatch()
    {
        // sda has partitions sda1 and sda2. sdaa (the 27th disk) is a different disk; its folder name starts with
        // "sda" too, but it is not under /sys/block/sda and must never be taken for one of sda's partitions.
        Disk("sda", SixteenGb, removable: true, "sda1", "sda2");
        Disk("sdaa", SixteenGb, removable: true, "sdaa1");

        // Folders under the disk that are not partitions (no "partition" file) are not partitions either.
        Directory.CreateDirectory(Path.Combine(root, "sys/block/sda/queue"));
        Directory.CreateDirectory(Path.Combine(root, "sys/block/sda/holders"));

        var sys = new LinuxSysfs(root);

        Assert.Equal(["sda1", "sda2"], sys.PartitionNames("sda"));
        Assert.Equal(["sdaa1"], sys.PartitionNames("sdaa"));
    }

    [Fact]
    public void AMountedPartitionOfAnotherDiskWithALongerNameDoesNotCountAsThisDisks()
    {
        Disk("sda", SixteenGb, removable: true, "sda1");
        Disk("sdaa", SixteenGb, removable: true, "sdaa1");
        Mounts("/dev/sdaa1 / ext4 rw 0 0");

        var disks = new LinuxSysfs(root).List(new ImagerSettings());

        Assert.True(disks.Single(d => d.Id == "/dev/sda").CanWrite);
        Assert.False(disks.Single(d => d.Id == "/dev/sdaa").CanWrite);
    }

    [Fact]
    public void TheSerialComesFromSysfsFirst()
    {
        Disk("mmcblk0", SixteenGb, removable: false);
        Put("sys/block/mmcblk0/device/serial", "0x1234abcd");
        Disk("sdb", SixteenGb, removable: true);
        Put("sys/block/sdb/device/wwid", "t10.Generic SD");
        Disk("sdc", SixteenGb, removable: true);

        var sys = new LinuxSysfs(root);

        Assert.Equal("serial:0x1234abcd", sys.Serial("mmcblk0"));
        Assert.Equal("wwid:t10.Generic SD", sys.Serial("sdb"));
        Assert.Equal("", sys.Serial("sdc"));
    }

    [Fact]
    public void WithoutASysfsSerialTheByIdNamesAreUsed()
    {
        // Symbolic links need no special rights on Linux and macOS; on Windows they may, so this one runs there only.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Disk("sdb", SixteenGb, removable: true, "sdb1");
        var byId = Path.Combine(root, "dev/disk/by-id");
        Directory.CreateDirectory(byId);
        File.CreateSymbolicLink(Path.Combine(byId, "usb-Generic_STORAGE_DEVICE_000000000819-0:0"), "../../sdb");
        File.CreateSymbolicLink(Path.Combine(byId, "usb-Generic_STORAGE_DEVICE_000000000819-0:0-part1"), "../../sdb1");
        File.CreateSymbolicLink(Path.Combine(byId, "usb-Other_Disk_42-0:0"), "../../sdc");

        Assert.Equal("by-id:usb-Generic_STORAGE_DEVICE_000000000819-0:0", new LinuxSysfs(root).Serial("sdb"));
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
