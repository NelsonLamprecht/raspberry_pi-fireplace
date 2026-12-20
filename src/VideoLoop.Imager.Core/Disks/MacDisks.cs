using System.Runtime.Versioning;
using System.Xml.Linq;

namespace VideoLoop.Imager;

/// <summary>
/// macOS: disks are found and mounted with diskutil, and written through /dev/rdiskN (the "raw" device,
/// which skips the buffer cache and is many times faster than /dev/diskN). Needs root (run with sudo).
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacDisks : DiskPlatform
{
    /// <summary>diskutil mounts the new partition within a few seconds; allow 30.</summary>
    private const int MountWaitSeconds = 30;

    public override bool IsElevated => Environment.IsPrivilegedProcess;

    public override string ElevationHint => "Run the imager with sudo: only root can write a whole disk.";

    public override List<DiskInfo> List(ImagerSettings settings)
    {
        // The whole disk that holds the running system ("/"), refused whatever else is reported about it.
        var systemDisk = Info("/").GetValueOrDefault("ParentWholeDisk") as string ?? "";

        var disks = new List<DiskInfo>();
        var list = Plist(Run("diskutil", "list", "-plist", "physical"));
        foreach (var id in (list.GetValueOrDefault("WholeDisks") as List<object?> ?? []).OfType<string>())
        {
            var info = Info(id);
            var size = Convert.ToInt64(info.GetValueOrDefault("TotalSize") ?? info.GetValueOrDefault("Size") ?? 0L);
            var bus = info.GetValueOrDefault("BusProtocol") as string ?? "";
            var isInternal = info.GetValueOrDefault("Internal") as bool? ?? true;

            // RemovableMedia is true for cards in a reader. The built-in SD slot reports itself as internal,
            // so it is recognised by its "Secure Digital" bus instead. Internal disks are refused otherwise.
            var removable = (info.GetValueOrDefault("RemovableMedia") as bool? ?? false) && !isInternal ||
                            bus == "Secure Digital";

            var holdsSystem = id == systemDisk || (info.GetValueOrDefault("OSInternalMedia") as bool? ?? false);
            var mounts = MountPointsOf(list, id);

            // Identifies the device for the re-check just before erasing (DiskPlatform.Refresh). diskutil does not
            // report a hardware serial number (that would need the IORegistry), so this is what it does report:
            // the disk's UUID (DiskUUID or MediaUUID, when the media has one) and its IORegistry entry name and
            // device tree path, which change when a different reader or device appears under the same diskN.
            var serial = string.Join("|",
                info.GetValueOrDefault("DiskUUID") as string ?? info.GetValueOrDefault("MediaUUID") as string ?? "",
                info.GetValueOrDefault("IORegistryEntryName") as string ?? "",
                info.GetValueOrDefault("DeviceTreePath") as string ?? "");

            disks.Add(new DiskInfo("/dev/" + id, info.GetValueOrDefault("MediaName") as string ?? "(unknown model)", size, bus,
                mounts, DiskRules.Refuse(holdsSystem, removable, size, settings), serial));
        }

        return disks;
    }

    protected override Stream OpenForWrite(DiskInfo disk)
    {
        Run("diskutil", "unmountDisk", disk.Id);
        return new DeviceStream(new FileStream(RawPath(disk), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0), []);
    }

    protected override Stream OpenForRead(DiskInfo disk)
    {
        return new DeviceStream(new FileStream(RawPath(disk), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0), []);
    }

    public override string MountBootPartition(DiskInfo disk, ImagerSettings settings)
    {
        for (var second = 0; second < MountWaitSeconds; second++)
        {
            try
            {
                Run("diskutil", "mountDisk", disk.Id);
            }
            catch (IOException)
            {
                // The new partition table may not have been noticed yet; try again in a second.
            }

            // Slice 1 (diskNs1) is the FAT32 boot partition.
            var mount = Info(disk.Id[5..] + "s1").GetValueOrDefault("MountPoint") as string;
            if (!string.IsNullOrEmpty(mount) && BootPartition.Looks(mount))
            {
                return mount;
            }

            Thread.Sleep(1000);
        }

        throw new IOException("macOS did not mount the card's boot partition. Unplug the card, plug it back in and run the imager again.");
    }

    public override void Eject(DiskInfo disk, string bootFolder)
    {
        Run("sync");
        Run("diskutil", "eject", disk.Id);
    }

    /// <summary>/dev/disk4 → /dev/rdisk4.</summary>
    private static string RawPath(DiskInfo disk)
    {
        return "/dev/r" + disk.Id[5..];
    }

    private static Dictionary<string, object?> Info(string target)
    {
        return Plist(Run("diskutil", "info", "-plist", target));
    }

    /// <summary>Mount points of a whole disk's partitions, from the AllDisksAndPartitions part of diskutil list.</summary>
    private static List<string> MountPointsOf(Dictionary<string, object?> list, string id)
    {
        var mounts = new List<string>();
        foreach (var entry in (list.GetValueOrDefault("AllDisksAndPartitions") as List<object?> ?? []).OfType<Dictionary<string, object?>>())
        {
            if (entry.GetValueOrDefault("DeviceIdentifier") as string != id)
            {
                continue;
            }

            foreach (var partition in (entry.GetValueOrDefault("Partitions") as List<object?> ?? []).OfType<Dictionary<string, object?>>())
            {
                if (partition.GetValueOrDefault("MountPoint") is string mount && mount.Length > 0)
                {
                    mounts.Add(mount);
                }
            }
        }

        return mounts;
    }

    /// <summary>Reads an Apple XML property list into dictionaries, lists, strings, longs and bools.</summary>
    private static Dictionary<string, object?> Plist(string xml)
    {
        var root = XDocument.Parse(xml).Root!.Elements().First();
        return Value(root) as Dictionary<string, object?> ?? [];

        static object? Value(XElement e)
        {
            switch (e.Name.LocalName)
            {
                case "dict":
                    var dict = new Dictionary<string, object?>();
                    var items = e.Elements().ToList();

                    // A dict is a flat list of <key> elements, each followed by its value element.
                    for (var i = 0; i + 1 < items.Count; i += 2)
                    {
                        dict[items[i].Value] = Value(items[i + 1]);
                    }

                    return dict;
                case "array":
                    return e.Elements().Select(Value).ToList();
                case "integer":
                    return long.Parse(e.Value);
                case "true":
                    return true;
                case "false":
                    return false;
                default:
                    return e.Value;
            }
        }
    }
}
