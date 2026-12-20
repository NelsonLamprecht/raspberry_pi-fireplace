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
    /// After the new partition table is read, a desktop (GNOME, KDE and others, through udisks) usually mounts the
    /// card's boot partition by itself within a second or so. Wait 2 seconds for that before mounting it ourselves:
    /// mounting it a second time would work but leave two mounts, and the desktop's may then show an error.
    /// Without a desktop nothing happens in those 2 seconds, which costs nothing next to the minutes of writing.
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
        // Unmount the disk and every one of its partitions first; writing under a mounted file system corrupts
        // both. The partitions are the kernel's own list for this disk (see LinuxSysfs.PartitionNames), so another
        // disk whose name merely starts the same way (/dev/sdaa for /dev/sda) is never touched.
        var name = Path.GetFileName(disk.Id);
        var devices = _sys.PartitionNames(name).Select(p => "/dev/" + p).Append(disk.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (device, _) in _sys.ReadMounts().Where(m => devices.Contains(m.Key)))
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
