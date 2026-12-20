using System.Diagnostics;
using System.Security.Cryptography;

namespace VideoLoop.Imager;

/// <summary>
/// Lists, writes and mounts disks. Each operating system does these differently (Windows: WMI and
/// \\.\PhysicalDriveN; Linux: /sys/block and /dev/sdX; macOS: diskutil and /dev/rdiskN), so each has its
/// own subclass. The copy loop and the read-back check are the same everywhere and live here.
/// </summary>
public abstract class DiskPlatform
{
    /// <summary>
    /// Disks accept writes only in whole sectors. SD cards use 512-byte sectors; 4 MiB is a multiple of
    /// every sector size in use and big enough that each write call moves a lot of data.
    /// </summary>
    protected const int ChunkBytes = 4 * 1024 * 1024;

    protected const int SectorBytes = 512;

    /// <summary>The implementation for the operating system we are running on.</summary>
    public static DiskPlatform Current { get; } = Create();

    private static DiskPlatform Create()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsDisks();
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacDisks();
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxDisks();
        }

        throw new PlatformNotSupportedException("The imager runs on Windows, macOS and Linux.");
    }

    /// <summary>True when the program has the rights to write a whole disk (administrator or root).</summary>
    public abstract bool IsElevated { get; }

    /// <summary>What to tell the user when <see cref="IsElevated"/> is false.</summary>
    public abstract string ElevationHint { get; }

    /// <summary>Every disk, with <see cref="DiskInfo.RefusedBecause"/> filled in for those that may not be written.</summary>
    public abstract List<DiskInfo> List(ImagerSettings settings);

    /// <summary>Unmounts the disk's volumes and opens the whole disk for writing.</summary>
    protected abstract Stream OpenForWrite(DiskInfo disk);

    /// <summary>Opens the whole disk for reading.</summary>
    protected abstract Stream OpenForRead(DiskInfo disk);

    /// <summary>Makes the system re-read the new partition table and mounts the boot partition. Returns its folder.</summary>
    public abstract string MountBootPartition(DiskInfo disk, ImagerSettings settings);

    /// <summary>Flushes and unmounts (or ejects) the card so it is safe to remove.</summary>
    public abstract void Eject(DiskInfo disk, string bootFolder);

    /// <summary>Re-reads one disk just before writing, refusing to go on if it changed or is no longer allowed.</summary>
    public DiskInfo Refresh(DiskInfo disk, ImagerSettings settings)
    {
        var fresh = List(settings).FirstOrDefault(d => d.Id == disk.Id)
            ?? throw new IOException($"{disk.Describe()} is no longer there.");
        return CheckUnchanged(disk, fresh);
    }

    /// <summary>
    /// The checks behind <see cref="Refresh"/>: <paramref name="fresh"/> (just listed again) must still be the disk
    /// that was chosen and confirmed as <paramref name="chosen"/>, and may still be written.
    /// </summary>
    internal static DiskInfo CheckUnchanged(DiskInfo chosen, DiskInfo fresh)
    {
        // Same name but a different size means a different card was put in: never write to it unconfirmed.
        if (fresh.SizeBytes != chosen.SizeBytes)
        {
            throw new IOException("The card changed since it was chosen. Choose it again.");
        }

        // The same for its serial number or other stable identifier (see DiskInfo.Serial). Compared whenever
        // either side has one: one empty and the other not also means the device changed. Where the platform
        // reports none at all (both empty), the size above is all there is to compare. For a USB card reader the
        // identifier usually belongs to the reader, not the card, so a card swapped within one reader is caught
        // only by its size; a built-in SD slot on Linux reports the card's own serial.
        if (fresh.Serial != chosen.Serial)
        {
            throw new IOException("The card changed since it was chosen (its serial number or identifier is different). Choose it again.");
        }

        if (!fresh.CanWrite)
        {
            throw new IOException($"Refusing to write {fresh.Describe()}: {fresh.RefusedBecause}");
        }

        return fresh;
    }

    /// <summary>SHA-256 of each 4 MiB piece of the last write, so a failed read-back can say where the card differs.</summary>
    private readonly List<byte[]> _chunkHashes = [];

    /// <summary>Writes the image to the whole disk. Returns the SHA-256 and length of what was written.</summary>
    public (string Sha256, long Length) Write(DiskInfo disk, Stream image, long expectedLength, CancellationToken cancel)
    {
        _chunkHashes.Clear();
        using var target = OpenForWrite(disk);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkBytes];
        long written = 0;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var filled = Fill(image, buffer);
            if (filled == 0)
            {
                break;
            }

            if (written + filled > disk.SizeBytes)
            {
                throw new InvalidOperationException("The image is bigger than the card.");
            }

            hash.AppendData(buffer, 0, filled);
            _chunkHashes.Add(SHA256.HashData(buffer.AsSpan(0, filled)));

            // Pad a short last piece with zeros to a whole sector. Raspberry Pi images are always a whole
            // number of sectors, so in practice this never happens.
            var toWrite = (filled + SectorBytes - 1) / SectorBytes * SectorBytes;
            Array.Clear(buffer, filled, toWrite - filled);
            target.Write(buffer, 0, toWrite);
            written += filled;
            Report.Progress("Write", written, expectedLength);
        }

        target.Flush();
        Report.ProgressDone();
        return (Convert.ToHexStringLower(hash.GetHashAndReset()), written);
    }

    /// <summary>Reads back the first <paramref name="length"/> bytes of the disk and returns their SHA-256.</summary>
    public string ReadBackSha256(DiskInfo disk, long length, CancellationToken cancel)
    {
        using var source = OpenForRead(disk);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkBytes];
        long done = 0;
        long firstBad = -1;
        while (done < length)
        {
            cancel.ThrowIfCancellationRequested();

            // Reads must be whole sectors too: round up, then hash only the part that belongs to the image.
            var want = (int)Math.Min(ChunkBytes, length - done);
            var aligned = (want + SectorBytes - 1) / SectorBytes * SectorBytes;
            var read = Fill(source, buffer.AsSpan(0, aligned));
            if (read < want)
            {
                throw new IOException("The card ended before the image did.");
            }

            hash.AppendData(buffer, 0, want);
            var index = (int)(done / ChunkBytes);
            if (index < _chunkHashes.Count && !SHA256.HashData(buffer.AsSpan(0, want)).AsSpan().SequenceEqual(_chunkHashes[index]) && firstBad < 0)
            {
                firstBad = done;
            }

            done += want;
            Report.Progress("Verify", done, length);
        }

        Report.ProgressDone();
        if (firstBad >= 0)
        {
            Report.Warning($"The card first differs from what was written in the 4 MiB piece starting {firstBad / 1_048_576} MiB into the image.");
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Reads until the span is full or the stream ends (xz streams return short reads).</summary>
    protected static int Fill(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>Runs a system tool (umount, diskutil, ...) and returns what it printed. Throws if it fails.</summary>
    protected static string Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new IOException($"Could not start {program}.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException($"{program} {string.Join(' ', arguments)} failed: {error.Trim()}");
        }

        return output;
    }

    /// <summary>A file stream on a disk device whose Flush really reaches the card.</summary>
    protected sealed class DeviceStream(FileStream inner, IEnumerable<IDisposable> owned) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
            inner.Flush(flushToDisk: true);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            return inner.Read(buffer);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            return inner.Seek(offset, origin);
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();

                // Release volume locks (Windows) only after the disk handle is closed.
                foreach (var item in owned)
                {
                    item.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
