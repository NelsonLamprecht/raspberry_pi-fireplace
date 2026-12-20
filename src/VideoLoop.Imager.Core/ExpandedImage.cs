using System.Buffers.Binary;
using System.Security.Cryptography;

namespace VideoLoop.Imager;

/// <summary>
/// Reads a Raspberry Pi OS image as it should be written to the card, with the FAT32 boot partition made
/// bigger. The stock one is only about 512 MB; the video would not fit on it, and Windows and macOS cannot
/// write the ext4 partition that follows.
///
/// How it works, in one pass and without unpacking the image to disk:
///   1. The partition table (MBR) is rewritten: the boot partition gets the new size and the root
///      partition starts later by the same amount. Both stay MiB-aligned.
///   2. The FAT32 file system is grown in place. Its data area is copied byte for byte; only the table of
///      clusters (the FAT) gets longer, with the new entries marked free, and the sizes in the boot sector
///      are updated. No file moves, so every cluster number in the file system stays valid.
///   3. The root partition is copied unchanged after it. The Pi finds it by PARTUUID (disk id + number), which
///      does not change, and grows it to fill the card on first boot as usual.
/// </summary>
public sealed class ExpandedImage : Stream
{
    private const int Sector = 512;

    /// <summary>Partitions start on whole MiB (2048 sectors), as the stock image's do.</summary>
    private const long AlignSectors = 2048;

    private readonly Stream _source;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly List<Segment> _segments = [];
    private int _index;

    /// <param name="source">The uncompressed image, read once from start to end.</param>
    /// <param name="wantedBootBytes">How big the boot partition should be at least. Never shrinks it.</param>
    public ExpandedImage(Stream source, long wantedBootBytes)
    {
        _source = source;

        var mbr = ReadHead(Sector);
        if (mbr[510] != 0x55 || mbr[511] != 0xAA)
        {
            PassThrough(mbr, "has no MBR partition table");
            return;
        }

        var boot = Entry(mbr, 0);
        var root = Entry(mbr, 1);
        if (boot.Type is not (0x0B or 0x0C) || root.Size == 0 || boot.Start < 1 || boot.Start + boot.Size > root.Start)
        {
            PassThrough(mbr, "is not laid out as a FAT32 boot partition followed by the root partition");
            return;
        }

        var newSize = (Math.Max(boot.Size, wantedBootBytes / Sector) + AlignSectors - 1) / AlignSectors * AlignSectors;
        if (newSize <= boot.Size)
        {
            PassThrough(mbr, null);
            return;
        }

        var delta = newSize - boot.Size;

        // The boot sector tells how the FAT32 file system is laid out.
        var gap = (boot.Start - 1) * Sector;
        var before = ReadHead(gap);
        var bootSector = ReadHead(Sector);
        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(11));
        var perCluster = bootSector[13];
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(14));
        var fats = bootSector[16];
        var oldFatSize = BinaryPrimitives.ReadUInt32LittleEndian(bootSector.AsSpan(36));
        var isFat32 = bytesPerSector == Sector && perCluster != 0 && reserved >= 2 && fats is 1 or 2 && oldFatSize != 0
            && BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(22)) == 0
            && System.Text.Encoding.ASCII.GetString(bootSector, 82, 5) == "FAT32";
        if (!isFat32)
        {
            // The bytes already read are part of the image: hand them on untouched.
            _segments.Add(Segment.Memory(mbr));
            _segments.Add(Segment.Memory(before));
            _segments.Add(Segment.Memory(bootSector));
            _segments.Add(Segment.ToEnd());
            Warn("its boot partition is not FAT32 with 512-byte sectors");
            return;
        }

        var reservedArea = new byte[reserved * Sector];
        bootSector.CopyTo(reservedArea, 0);
        ReadHead(reservedArea.AsSpan(Sector));
        var fat = ReadHead(checked((int)(oldFatSize * Sector)));
        for (var i = 1; i < fats; i++)
        {
            ReadHead(fat.Length);
        }

        // The new FAT must have an entry for every cluster of the bigger data area (plus the two reserved ones).
        var newFatSize = ((newSize / perCluster) + 2 + (Sector / 4) - 1) / (Sector / 4);
        var newData = newSize - reserved - fats * newFatSize;
        var oldData = boot.Size - reserved - fats * oldFatSize;
        if (newData <= oldData)
        {
            throw new InvalidDataException("The boot partition could not be made bigger.");
        }

        var newBootSector = reservedArea.AsSpan(0, Sector);
        BinaryPrimitives.WriteUInt32LittleEndian(newBootSector[32..], checked((uint)newSize));
        BinaryPrimitives.WriteUInt32LittleEndian(newBootSector[36..], checked((uint)newFatSize));
        var fsInfo = BinaryPrimitives.ReadUInt16LittleEndian(newBootSector[48..]);
        var backup = BinaryPrimitives.ReadUInt16LittleEndian(newBootSector[50..]);
        if (backup > 0 && backup < reserved)
        {
            newBootSector.CopyTo(reservedArea.AsSpan(backup * Sector));
        }

        // The free-cluster count grows with the new clusters. Keep it exact, not "unknown" (0xFFFFFFFF): when
        // Windows mounts a volume whose count is unknown it rewrites it, which would change the card right
        // after it was written and make the read-back check fail.
        var addedClusters = (uint)((newData / perCluster) - (oldData / perCluster));
        foreach (var sector in new[] { fsInfo, backup + 1 })
        {
            if (sector > 0 && sector < reserved)
            {
                var info = reservedArea.AsSpan(sector * Sector, Sector);
                if (BinaryPrimitives.ReadUInt32LittleEndian(info) == 0x41615252 && BinaryPrimitives.ReadUInt32LittleEndian(info[484..]) == 0x61417272)
                {
                    var free = BinaryPrimitives.ReadUInt32LittleEndian(info[488..]);
                    if (free != 0xFFFFFFFF)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(info[488..], free + addedClusters);
                    }
                }
            }
        }

        var newFat = new byte[newFatSize * Sector];
        fat.CopyTo(newFat, 0);

        // The new partition table: bigger boot partition, root partition moved up by the same amount.
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 12), checked((uint)newSize));
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 16 + 8), checked((uint)(root.Start + delta)));

        _segments.Add(Segment.Memory(mbr));
        _segments.Add(Segment.Memory(before));
        _segments.Add(Segment.Memory(reservedArea));
        for (var i = 0; i < fats; i++)
        {
            _segments.Add(Segment.Memory(newFat));
        }

        _segments.Add(Segment.Copy(oldData * Sector));
        _segments.Add(Segment.Zeros((newData - oldData) * Sector));
        _segments.Add(Segment.Copy((root.Start - boot.Start - boot.Size) * Sector));
        _segments.Add(Segment.ToEnd());
        AddedBytes = delta * Sector;
    }

    /// <summary>How many bytes longer the written image is than the one that was read. Zero when nothing changed.</summary>
    public long AddedBytes { get; }

    /// <summary>SHA-256 of the image as it was read (before any change). Only complete once everything was read.</summary>
    public string SourceSha256 => Convert.ToHexStringLower(_hash.GetCurrentHash());

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        while (_index < _segments.Count && buffer.Length > 0)
        {
            var segment = _segments[_index];
            var read = segment.Kind switch
            {
                Kind.Memory => segment.Take(buffer),
                Kind.Zeros => segment.Zero(buffer),
                _ => ReadSource(segment, buffer),
            };
            if (read > 0)
            {
                return read;
            }

            _index++;
        }

        return 0;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    private int ReadSource(Segment segment, Span<byte> buffer)
    {
        if (segment.Kind == Kind.Copy)
        {
            if (segment.Left == 0)
            {
                return 0;
            }

            buffer = buffer[..(int)Math.Min(buffer.Length, segment.Left)];
        }

        var read = _source.Read(buffer);
        if (read == 0 && segment.Kind == Kind.Copy)
        {
            throw new EndOfStreamException("The image ended before its partitions did.");
        }

        _hash.AppendData(buffer[..read]);
        segment.Left -= read;
        return read;
    }

    private void PassThrough(byte[] mbr, string? warning)
    {
        _segments.Add(Segment.Memory(mbr));
        _segments.Add(Segment.ToEnd());
        if (warning is not null)
        {
            Warn(warning);
        }
    }

    private static void Warn(string reason)
    {
        Report.Warning($"The boot partition was not enlarged because the image {reason}. The player files may not fit.");
    }

    private byte[] ReadHead(int count)
    {
        var data = new byte[count];
        ReadHead(data);
        return data;
    }

    private byte[] ReadHead(long count)
    {
        return ReadHead(checked((int)count));
    }

    private void ReadHead(Span<byte> data)
    {
        _source.ReadExactly(data);
        _hash.AppendData(data);
    }

    private static (byte Type, long Start, long Size) Entry(byte[] mbr, int index)
    {
        var at = 446 + (16 * index);
        return (mbr[at + 4], BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(at + 8)), BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(at + 12)));
    }

    private enum Kind
    {
        Memory,
        Zeros,
        Copy,
        ToEnd,
    }

    private sealed class Segment
    {
        private readonly byte[]? _data;
        private int _at;

        private Segment(Kind kind, byte[]? data, long left)
        {
            Kind = kind;
            _data = data;
            Left = left;
        }

        public Kind Kind { get; }

        public long Left { get; set; }

        public static Segment Memory(byte[] data) => new(Kind.Memory, data, data.Length);

        public static Segment Zeros(long count) => new(Kind.Zeros, null, count);

        public static Segment Copy(long count) => new(Kind.Copy, null, count);

        public static Segment ToEnd() => new(Kind.ToEnd, null, long.MaxValue);

        public int Take(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, _data!.Length - _at);
            _data.AsSpan(_at, count).CopyTo(buffer);
            _at += count;
            return count;
        }

        public int Zero(Span<byte> buffer)
        {
            var count = (int)Math.Min(buffer.Length, Left);
            buffer[..count].Clear();
            Left -= count;
            return count;
        }
    }
}
