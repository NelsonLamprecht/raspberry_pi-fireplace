using System.Runtime.Versioning;

namespace VideoLoop.Imager;

/// <summary>
/// Linux: disks are described under /sys/block and written through /dev/sdX or /dev/mmcblkN. Needs root
/// (run with sudo). Mounting uses the standard mount/umount tools.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxDisks : DiskPlatform
{
    /// <summary>
    /// Desktops (via udisks) usually automount the new boot partition within a second; wait for that rather than
    /// mount it a second time. Without a desktop it costs 2 s next to minutes of writing.
    /// </summary>
    private const int DesktopAutomountWaitMilliseconds = 2000;

    private readonly LinuxSysfs _sys = LinuxSysfs.System;

    /// <summary>Folder we mount the boot partition on, when the desktop has not mounted it already.</summary>
    private string? ourMount;

    public override bool IsElevated => Environment.IsPrivilegedProcess;

    public override string ElevationHint => "Run the imager with sudo: only root can write a whole disk.";

    public override List<DiskInfo> List(ImagerSettings settings)
    {
        return _sys.List(settings);
    }

    protected override Stream OpenForWrite(DiskInfo disk)
    {
        // Unmount the disk and its partitions first (writing under a mounted file system corrupts both). The
        // kernel's own partition list is used, so /dev/sdaa is never mistaken for a partition of /dev/sda.
        var name = Path.GetFileName(disk.Id);
        var devices = _sys.PartitionNames(name).Select(p => "/dev/" + p).Append(disk.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (device, _) in _sys.ReadMounts().Where(m => devices.Contains(m.Key)))
        {
            Run("umount", device);
        }

        return new DeviceStream(new FileStream(disk.Id, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0), []); // unbuffered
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
        Thread.Sleep(DesktopAutomountWaitMilliseconds);
        if (_sys.ReadMounts().TryGetValue(partition, out var existing) && existing.Count > 0 && BootPartition.Looks(existing[0]))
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
