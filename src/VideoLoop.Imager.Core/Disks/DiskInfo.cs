namespace VideoLoop.Imager;

/// <summary>One physical disk the computer can see.</summary>
/// <param name="Id">The operating system's name for it: "3" (Disk 3) on Windows, "/dev/sdb" on Linux, "/dev/disk4" on macOS.</param>
/// <param name="Model">Maker and model, for example "Generic- SD/MMC USB Device".</param>
/// <param name="SizeBytes">Total size in bytes.</param>
/// <param name="Bus">How it is attached: USB, SD, SCSI, ...</param>
/// <param name="Mounts">Where its volumes are mounted now: drive letters on Windows, folders elsewhere.</param>
/// <param name="RefusedBecause">Null when it may be written, otherwise why it may not.</param>
/// <param name="Serial">
/// A stable identifier of the device (serial number or similar; what each platform can see differs, see its
/// List), compared again just before erasing so a swapped card is not written. Empty when the platform has none.
/// </param>
public sealed record DiskInfo(
    string Id,
    string Model,
    long SizeBytes,
    string Bus,
    IReadOnlyList<string> Mounts,
    string? RefusedBecause,
    string Serial = "")
{
    public bool CanWrite => RefusedBecause is null;

    public string Describe()
    {
        var mounts = Mounts.Count > 0 ? string.Join(" ", Mounts) : "not mounted";
        var name = OperatingSystem.IsWindows() ? $"Disk {Id}" : Id;

        // 1e9: card makers (and the MaxDiskSizeGb setting) use decimal gigabytes.
        return $"{name}: {Model}, {SizeBytes / 1e9:0.0} GB, {Bus}, {mounts}";
    }

    public override string ToString()
    {
        return Describe();
    }
}

/// <summary>
/// The rules every platform applies before a disk may be written. They are deliberately strict: a mistake
/// wipes a disk, so a disk must pass every rule, and anything that cannot be identified is refused.
/// </summary>
internal static class DiskRules
{
    public static string? Refuse(bool holdsSystem, bool removable, long size, ImagerSettings settings)
    {
        if (holdsSystem)
        {
            return "it holds the running system or this program";
        }

        if (!removable)
        {
            return "it is not a removable SD card or USB stick";
        }

        if (size <= 0)
        {
            return "no card in the reader";
        }

        // 1e9 because card makers use decimal gigabytes: a "16 GB" card is about 15.9e9 bytes.
        if (size > settings.MaxDiskSizeGb * 1e9)
        {
            return $"bigger than {settings.MaxDiskSizeGb} GB (MaxDiskSizeGb setting)";
        }

        return null;
    }
}
