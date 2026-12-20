namespace VideoLoop.Imager;

/// <summary>
/// Reads what Linux says about its disks: /sys/block (one folder per disk, with a sub-folder per partition),
/// /proc/mounts, /proc/swaps and /dev/disk/by-id. Every path is taken under <see cref="Root"/>, "/" on a real
/// system, so the tests can point it at a fake folder tree and check the rules without any real disk. Device
/// names returned are always the real ones ("/dev/sdb"), whatever the root.
/// </summary>
internal sealed class LinuxSysfs(string root)
{
    /// <summary>The kernel reports disk sizes in 512-byte units whatever the real sector size is.</summary>
    private const long SysfsSectorBytes = 512;

    /// <summary>Folders where desktops and people mount removable media. A partition mounted anywhere else is a system disk.</summary>
    private static readonly string[] RemovableMountRoots = ["/media/", "/run/media/", "/mnt/"];

    /// <summary>The real system.</summary>
    public static LinuxSysfs System { get; } = new("/");

    /// <summary>The folder every path is taken under ("/" on a real system).</summary>
    public string Root { get; } = root;

    private string SysBlock => Path.Combine(Root, "sys", "block");

    /// <summary>Every sd* and mmcblk* disk, with <see cref="DiskInfo.RefusedBecause"/> filled in.</summary>
    public List<DiskInfo> List(ImagerSettings settings)
    {
        var mounts = ReadMounts();
        var swapsFile = Path.Combine(Root, "proc", "swaps");
        var swaps = File.Exists(swapsFile) ? File.ReadAllLines(swapsFile).Skip(1).Select(l => l.Split(' ')[0]).ToHashSet() : [];
        var disks = new List<DiskInfo>();
        if (!Directory.Exists(SysBlock))
        {
            return disks;
        }

        foreach (var dir in Directory.EnumerateDirectories(SysBlock))
        {
            var name = Path.GetFileName(dir);

            // sd* is anything on USB/SATA/SCSI (card readers and sticks included), mmcblk* a built-in SD slot.
            // Everything else (nvme, loop, ram, zram, dm, md) can never be an SD card.
            if (!name.StartsWith("sd", StringComparison.Ordinal) && !name.StartsWith("mmcblk", StringComparison.Ordinal))
            {
                continue;
            }

            var device = "/dev/" + name;
            var size = ReadLong(Path.Combine(dir, "size")) * SysfsSectorBytes;
            var partitions = PartitionNames(name);
            var devices = partitions.Select(p => "/dev/" + p).Append(device).ToList();
            var mountedAt = devices.SelectMany(d => mounts.TryGetValue(d, out var m) ? m : []).ToList();

            // System if any part is mounted outside the removable-media folders, is used as swap, or belongs
            // to LVM, RAID or an encrypted volume (those show up as "holders").
            var holdsSystem =
                mountedAt.Any(m => !RemovableMountRoots.Any(r => m.StartsWith(r, StringComparison.Ordinal))) ||
                devices.Any(swaps.Contains) ||
                partitions.Select(p => Path.Combine(dir, p)).Append(dir).Any(HasHolders);

            // removable=1 is set for card readers and USB sticks. A built-in SD slot (mmcblk) reports 0 but
            // its device type is "SD"; eMMC (soldered storage, often the system disk) reports "MMC" and is refused.
            var removable = ReadText(Path.Combine(dir, "removable")) == "1" ||
                            (name.StartsWith("mmcblk", StringComparison.Ordinal) && ReadText(Path.Combine(dir, "device", "type")) == "SD");

            var model = $"{ReadText(Path.Combine(dir, "device", "vendor"))} {ReadText(Path.Combine(dir, "device", "model"))}".Trim();
            var bus = name.StartsWith("mmcblk", StringComparison.Ordinal) ? "SD" : (ResolveLink(dir).Contains("/usb") ? "USB" : "SCSI");

            disks.Add(new DiskInfo(device, model.Length > 0 ? model : "(unknown model)", size, bus, mountedAt,
                DiskRules.Refuse(holdsSystem, removable, size, settings), Serial(name)));
        }

        return disks.OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The disk's partitions, exactly as the kernel lists them: the sub-folders of /sys/block/&lt;disk&gt; that
    /// hold a "partition" file (sdb1, sdb2; mmcblk0p1). Never a name-prefix match, which for /dev/sda would also
    /// catch /dev/sdaa, a different disk once more than 26 are attached.
    /// </summary>
    public List<string> PartitionNames(string diskName)
    {
        var dir = Path.Combine(SysBlock, diskName);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        return Directory.EnumerateDirectories(dir)
            .Where(d => File.Exists(Path.Combine(d, "partition")))
            .Select(d => Path.GetFileName(d))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Something that tells this card (or at least this reader) apart from another of the same size, compared
    /// again just before erasing (see <see cref="DiskPlatform.Refresh"/>). In order of preference:
    ///   - /sys/block/&lt;disk&gt;/device/serial: an SD card in a built-in slot reports the card's own serial number;
    ///   - /sys/block/&lt;disk&gt;/device/wwid: the world-wide identifier some USB and SCSI devices report;
    ///   - the names in /dev/disk/by-id that point at the disk (for a USB reader: maker, model and the reader's
    ///     serial, so a card swapped within the same reader is only caught by its size).
    /// Empty when none is there.
    /// </summary>
    public string Serial(string diskName)
    {
        var device = Path.Combine(SysBlock, diskName, "device");
        foreach (var file in new[] { "serial", "wwid" })
        {
            var value = ReadText(Path.Combine(device, file));
            if (value.Length > 0)
            {
                return $"{file}:{value}";
            }
        }

        var byId = Path.Combine(Root, "dev", "disk", "by-id");
        if (!Directory.Exists(byId))
        {
            return "";
        }

        // Each entry is a symbolic link such as usb-Generic_STORAGE_DEVICE_000000000819-0:0 -> ../../sdb; the
        // partitions have their own links (...-part1 -> ../../sdb1), which point at other names and are skipped.
        var names = Directory.EnumerateFileSystemEntries(byId)
            .Where(entry => Path.GetFileName(new FileInfo(entry).LinkTarget ?? "") == diskName)
            .Select(entry => Path.GetFileName(entry))
            .Order(StringComparer.Ordinal)
            .ToList();
        return names.Count == 0 ? "" : "by-id:" + string.Join(",", names);
    }

    /// <summary>Device → folders it is mounted on, from /proc/mounts. Spaces in paths are written there as \040.</summary>
    public Dictionary<string, List<string>> ReadMounts()
    {
        var mounts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var file = Path.Combine(Root, "proc", "mounts");
        if (!File.Exists(file))
        {
            return mounts;
        }

        foreach (var line in File.ReadAllLines(file))
        {
            var fields = line.Split(' ');
            if (fields.Length < 2 || !fields[0].StartsWith("/dev/", StringComparison.Ordinal))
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
}
