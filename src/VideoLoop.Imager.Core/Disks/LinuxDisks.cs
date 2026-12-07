using System.Runtime.Versioning;

namespace VideoLoop.Imager;

/// <summary>
/// Linux: disks are described under /sys/block and written through /dev/sdX or /dev/mmcblkN. Needs root
/// (run with sudo). Mounting uses the standard mount/umount tools.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxDisks : DiskPlatform
{
    /// <summary>The kernel reports disk sizes in 512-byte units whatever the real sector size is.</summary>
    private const long SysfsSectorBytes = 512;

    /// <summary>Folders where desktops and people mount removable media. A partition mounted anywhere else is a system disk.</summary>
    private static readonly string[] RemovableMountRoots = ["/media/", "/run/media/", "/mnt/"];

    /// <summary>Folder we mount the boot partition on, when the desktop has not mounted it already.</summary>
    private string? ourMount;

    public override bool IsElevated => Environment.IsPrivilegedProcess;

    public override string ElevationHint => "Run the imager with sudo: only root can write a whole disk.";

    public override List<DiskInfo> List(ImagerSettings settings)
    {
        var mounts = ReadMounts();
        var swaps = File.Exists("/proc/swaps") ? File.ReadAllLines("/proc/swaps").Skip(1).Select(l => l.Split(' ')[0]).ToHashSet() : [];
        var disks = new List<DiskInfo>();

        foreach (var dir in Directory.EnumerateDirectories("/sys/block"))
        {
            var name = Path.GetFileName(dir);

            // sd* is anything on USB/SATA/SCSI (card readers and sticks included), mmcblk* a built-in SD slot.
            // Everything else (nvme, loop, ram, zram, dm, md) can never be an SD card.
            if (!name.StartsWith("sd") && !name.StartsWith("mmcblk"))
            {
                continue;
            }

            var device = "/dev/" + name;
            var size = ReadLong(Path.Combine(dir, "size")) * SysfsSectorBytes;
            var partitions = Directory.EnumerateDirectories(dir, name + "*").Select(Path.GetFileName).ToList();
            var devices = partitions.Select(p => "/dev/" + p).Append(device).ToList();
            var mountedAt = devices.SelectMany(d => mounts.TryGetValue(d, out var m) ? m : []).ToList();

            // System if any part is mounted outside the removable-media folders, is used as swap, or belongs
            // to LVM, RAID or an encrypted volume (those show up as "holders").
            var holdsSystem =
                mountedAt.Any(m => !RemovableMountRoots.Any(r => m.StartsWith(r, StringComparison.Ordinal))) ||
                devices.Any(swaps.Contains) ||
                partitions.Append(null).Any(p => HasHolders(p is null ? dir : Path.Combine(dir, p)));

            // removable=1 is set for card readers and USB sticks. A built-in SD slot (mmcblk) reports 0 but
            // its device type is "SD"; eMMC (soldered storage, often the system disk) reports "MMC" and is refused.
            var removable = ReadText(Path.Combine(dir, "removable")) == "1" ||
                            (name.StartsWith("mmcblk") && ReadText(Path.Combine(dir, "device", "type")) == "SD");

            var model = $"{ReadText(Path.Combine(dir, "device", "vendor"))} {ReadText(Path.Combine(dir, "device", "model"))}".Trim();
            var bus = name.StartsWith("mmcblk") ? "SD" : (ResolveLink(dir).Contains("/usb") ? "USB" : "SCSI");

            disks.Add(new DiskInfo(device, model.Length > 0 ? model : "(unknown model)", size, bus, mountedAt,
                DiskRules.Refuse(holdsSystem, removable, size, settings)));
        }

        return disks.OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
    }

    protected override Stream OpenForWrite(DiskInfo disk)
    {
        // Unmount every partition first; writing under a mounted file system corrupts both.
        foreach (var (device, _) in ReadMounts().Where(m => m.Key.StartsWith(disk.Id, StringComparison.Ordinal)))
        {
            Run("umount", device);
        }

        return new DeviceStream(new FileStream(disk.Id, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0), []);
    }

    protected override Stream OpenForRead(DiskInfo disk)
    {
        // Drop the kernel's cached copy of the disk first, so the read-back really comes from the card.
        TryRun("blockdev", "--flushbufs", disk.Id);
        return new DeviceStream(new FileStream(disk.Id, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0), []);
    }

    public override string MountBootPartition(DiskInfo disk, ImagerSettings settings)
    {
        // Tell the kernel to read the new partition table, then wait for udev to create /dev/sdX1.
        Run("blockdev", "--rereadpt", disk.Id);
        TryRun("udevadm", "settle");

        // Partition 1 is the FAT32 boot partition. Names ending in a digit get a "p": mmcblk0 → mmcblk0p1.
        var partition = disk.Id + (char.IsAsciiDigit(disk.Id[^1]) ? "p1" : "1");

        // A desktop may mount it by itself within a moment; use that mount if it does.
        Thread.Sleep(2000);
        if (ReadMounts().TryGetValue(partition, out var existing) && existing.Count > 0 && BootPartition.Looks(existing[0]))
        {
            return existing[0];
        }

        ourMount = Directory.CreateTempSubdirectory("videoloop-boot-").FullName;
        Run("mount", "-t", "vfat", partition, ourMount);
        return ourMount;
    }

    public override void Eject(DiskInfo disk, string bootFolder)
    {
        Run("sync");
        Run("umount", bootFolder);
        if (ourMount == bootFolder)
        {
            Directory.Delete(ourMount);
            ourMount = null;
        }
    }

    /// <summary>Device → folders it is mounted on, from /proc/mounts. Spaces in paths are written there as \040.</summary>
    private static Dictionary<string, List<string>> ReadMounts()
    {
        var mounts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines("/proc/mounts"))
        {
            var fields = line.Split(' ');
            if (fields.Length < 2 || !fields[0].StartsWith("/dev/"))
            {
                continue;
            }

            var device = fields[0];
            var target = fields[1].Replace("\\040", " ");
            if (!mounts.TryGetValue(device, out var list))
            {
                list = [];
                mounts[device] = list;
            }

            list.Add(target);
        }

        return mounts;
    }

    private static bool HasHolders(string sysDir)
    {
        var holders = Path.Combine(sysDir, "holders");
        return Directory.Exists(holders) && Directory.EnumerateFileSystemEntries(holders).Any();
    }

    private static string ReadText(string path)
    {
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    }

    private static long ReadLong(string path)
    {
        return long.TryParse(ReadText(path), out var value) ? value : 0;
    }

    private static string ResolveLink(string path)
    {
        return new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
    }

    private static void TryRun(string program, params string[] arguments)
    {
        try
        {
            Run(program, arguments);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            // Optional helper: missing or failing does no harm.
        }
    }
}
