using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace VideoLoop.Imager;

/// <summary>
/// Windows: disks are found with WMI and written through \\.\PhysicalDriveN. Windows only lets you overwrite
/// a disk whose volumes have been locked and dismounted first; otherwise it silently refuses writes to the
/// areas its file systems own.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsDisks : DiskPlatform
{
    // Win32 constants, from winnt.h / fileapi.h / winioctl.h.
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;

    /// <summary>Write straight to the card instead of into Windows' cache, so "done" means on the card.</summary>
    private const uint FileFlagWriteThrough = 0x80000000;

    /// <summary>Takes a volume for ourselves; fails while any program has a file open on it.</summary>
    private const uint FsctlLockVolume = 0x00090018;

    /// <summary>Makes Windows forget the file system on the volume, so it stops guarding it.</summary>
    private const uint FsctlDismountVolume = 0x00090020;

    /// <summary>Tells Windows to re-read the partition table, so it finds the new boot partition.</summary>
    private const uint IoctlDiskUpdateProperties = 0x00070140;

    /// <summary>Locking can fail briefly while Explorer or antivirus is looking at the card, so retry: 20 × 0.5 s.</summary>
    private const int LockAttempts = 20;

    private const int LockRetryMilliseconds = 500;

    /// <summary>Windows usually mounts the new partition within a few seconds; give it up to a minute.</summary>
    private const int MountWaitSeconds = 60;

    public override bool IsElevated => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public override string ElevationHint => "Run the imager as administrator: Windows only lets administrators write a whole disk.";

    public override List<DiskInfo> List(ImagerSettings settings)
    {
        // The drive Windows runs from (normally C:) and the drive this program runs from: disks holding
        // either are refused whatever else WMI says about them.
        var protectedLetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\'),
            Path.GetPathRoot(AppContext.BaseDirectory)!.TrimEnd('\\'),
        };

        var disks = new List<DiskInfo>();
        // DeviceID must be selected: it is the class's key, and without it WMI returns objects with no path,
        // on which GetRelated (used to find the drive letters) throws "Operation is not valid due to the
        // current state of the object".
        using var search = new ManagementObjectSearcher(
            "SELECT DeviceID, Index, Model, Size, InterfaceType, MediaType, SerialNumber, PNPDeviceID FROM Win32_DiskDrive");
        foreach (ManagementObject drive in search.Get())
        {
            using (drive)
            {
                var number = Convert.ToInt32(drive["Index"]);
                var size = drive["Size"] is null ? 0 : Convert.ToInt64(drive["Size"]);
                var media = drive["MediaType"] as string ?? "";
                var letters = LettersOf(drive);

                // Disk 0 is almost always the disk Windows boots from: refusing it outright guards against
                // WMI misreporting anything else.
                var holdsSystem = number == 0 || letters.Any(protectedLetters.Contains);

                // SD card readers and USB sticks report "Removable Media". USB hard disks and SSDs report
                // "External hard disk media" and internal disks "Fixed hard disk media": all refused.
                var removable = media.Contains("Removable", StringComparison.OrdinalIgnoreCase);

                // Identifies the device for the re-check just before erasing (DiskPlatform.Refresh): the serial
                // number the drive reports (for a USB card reader usually the reader's, not the card's) and the
                // Plug and Play instance ID, which is unique per device and port. Either may be empty on some readers.
                var serial = $"{(drive["SerialNumber"] as string ?? "").Trim()}|{drive["PNPDeviceID"] as string ?? ""}";

                disks.Add(new DiskInfo(
                    number.ToString(),
                    drive["Model"] as string ?? "(unknown model)",
                    size,
                    drive["InterfaceType"] as string ?? "",
                    letters,
                    DiskRules.Refuse(holdsSystem, removable, size, settings),
                    serial));
            }
        }

        return disks.OrderBy(d => int.Parse(d.Id)).ToList();
    }

    protected override Stream OpenForWrite(DiskInfo disk)
    {
        // The volume handles stay open (and so locked) until the disk stream is closed.
        var locks = LockAndDismount(disk);
        try
        {
            var handle = Open(DevicePath(disk), GenericRead | GenericWrite);
            return new DeviceStream(new FileStream(handle, FileAccess.ReadWrite, bufferSize: 0), locks);
        }
        catch
        {
            locks.ForEach(l => l.Dispose());
            throw;
        }
    }

    protected override Stream OpenForRead(DiskInfo disk)
    {
        var handle = Open(DevicePath(disk), GenericRead);
        return new DeviceStream(new FileStream(handle, FileAccess.Read, bufferSize: 0), []);
    }

    public override string MountBootPartition(DiskInfo disk, ImagerSettings settings)
    {
        using (var handle = Open(DevicePath(disk), GenericRead | GenericWrite))
        {
            DeviceIoControl(handle, IoctlDiskUpdateProperties);
        }

        Report.Message("Waiting for Windows to mount the boot partition...");
        for (var second = 0; second < MountWaitSeconds; second++)
        {
            var fresh = List(settings).FirstOrDefault(d => d.Id == disk.Id);
            foreach (var letter in fresh?.Mounts ?? [])
            {
                if (BootPartition.Looks(letter + "\\"))
                {
                    return letter + "\\";
                }
            }

            Thread.Sleep(1000);
        }

        throw new IOException("Windows did not mount the card's boot partition. Unplug the card, plug it back in and run the imager again.");
    }

    public override void Eject(DiskInfo disk, string bootFolder)
    {
        // Lock and dismount the boot volume: that flushes it, after which the card can be pulled.
        // (A full "Safely remove" needs the Configuration Manager API; this is enough for a card reader.)
        var letter = bootFolder.TrimEnd('\\');
        using var volume = Open($@"\\.\{letter}", GenericRead | GenericWrite);
        if (DeviceIoControl(volume, FsctlLockVolume))
        {
            DeviceIoControl(volume, FsctlDismountVolume);
        }
    }

    private static string DevicePath(DiskInfo disk)
    {
        return $@"\\.\PhysicalDrive{disk.Id}";
    }

    /// <summary>Drive letters of every volume on a disk, following disk → partitions → logical disks.</summary>
    private static List<string> LettersOf(ManagementObject drive)
    {
        var letters = new List<string>();
        foreach (ManagementObject partition in drive.GetRelated("Win32_DiskPartition"))
        {
            using (partition)
            {
                foreach (ManagementObject logical in partition.GetRelated("Win32_LogicalDisk"))
                {
                    using (logical)
                    {
                        if (logical["DeviceID"] is string id)
                        {
                            letters.Add(id);
                        }
                    }
                }
            }
        }

        return letters;
    }

    private static List<IDisposable> LockAndDismount(DiskInfo disk)
    {
        var handles = new List<IDisposable>();
        try
        {
            foreach (var letter in disk.Mounts)
            {
                var volume = Open($@"\\.\{letter}", GenericRead | GenericWrite);
                handles.Add(volume);
                var locked = false;
                for (var attempt = 0; attempt < LockAttempts && !locked; attempt++)
                {
                    locked = DeviceIoControl(volume, FsctlLockVolume);
                    if (!locked)
                    {
                        Thread.Sleep(LockRetryMilliseconds);
                    }
                }

                if (!locked)
                {
                    throw new IOException($"Could not lock {letter}. Close any Explorer window or program using the card and try again.");
                }

                if (!DeviceIoControl(volume, FsctlDismountVolume))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not dismount {letter}");
                }
            }

            return handles;
        }
        catch
        {
            handles.ForEach(h => h.Dispose());
            throw;
        }
    }

    private static SafeFileHandle Open(string path, uint access)
    {
        var handle = CreateFile(path, access, FileShareRead | FileShareWrite, 0, OpenExisting, FileFlagWriteThrough, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error, $"Could not open {path} (is the imager running as administrator?)");
        }

        return handle;
    }

    /// <summary>Sends a control code that takes no input and gives no output (all the ones used here).</summary>
    private static bool DeviceIoControl(SafeFileHandle device, uint code)
    {
        return DeviceIoControl(device, code, 0, 0, 0, 0, out _, 0);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string fileName, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device, uint code, nint inBuffer, uint inSize, nint outBuffer, uint outSize, out uint returned, nint overlapped);
}
