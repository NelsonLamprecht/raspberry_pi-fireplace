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

    // ----- MBR (master boot record, sector 0) layout -----

    /// <summary>The four 16-byte partition entries start at byte 446 of the MBR (446 bytes of boot code come first).</summary>
    private const int MbrPartitionTable = 446;

    /// <summary>Each MBR partition entry is 16 bytes.</summary>
    private const int MbrEntryBytes = 16;

    /// <summary>Within an entry: byte 4 is the partition type, bytes 8-11 the first sector, bytes 12-15 the size in sectors.</summary>
    private const int MbrEntryType = 4;

    private const int MbrEntryStart = 8;

    private const int MbrEntrySize = 12;

    /// <summary>An MBR ends in the boot signature 0x55 0xAA at bytes 510 and 511; without it there is no partition table.</summary>
    private const int MbrSignatureOffset = 510;

    private const byte MbrSignature0 = 0x55;

    private const byte MbrSignature1 = 0xAA;

    /// <summary>MBR partition types for FAT32: 0x0B (CHS addressing) and 0x0C (LBA addressing); Raspberry Pi OS uses 0x0C.</summary>
    private const byte MbrTypeFat32Chs = 0x0B;

    private const byte MbrTypeFat32Lba = 0x0C;

    // ----- FAT32 boot sector (first sector of the partition) layout, from Microsoft's FAT specification -----

    /// <summary>Bytes per sector (2 bytes).</summary>
    private const int BpbBytesPerSector = 11;

    /// <summary>Sectors per cluster (1 byte).</summary>
    private const int BpbSectorsPerCluster = 13;

    /// <summary>Reserved sectors before the first FAT (2 bytes); holds the boot sector, FSInfo and the backup boot sector.</summary>
    private const int BpbReservedSectors = 14;

    /// <summary>Number of FAT copies (1 byte), normally 2.</summary>
    private const int BpbFatCount = 16;

    /// <summary>The FAT12/16 "sectors per FAT" field (2 bytes); always 0 on FAT32, which uses <see cref="BpbFatSize32"/>.</summary>
    private const int BpbFatSize16 = 22;

    /// <summary>Total sectors of the file system (4 bytes).</summary>
    private const int BpbTotalSectors32 = 32;

    /// <summary>Sectors per FAT on FAT32 (4 bytes).</summary>
    private const int BpbFatSize32 = 36;

    /// <summary>Sector number of the FSInfo sector within the reserved area (2 bytes).</summary>
    private const int BpbFsInfoSector = 48;

    /// <summary>Sector number of the backup boot sector within the reserved area (2 bytes), normally 6.</summary>
    private const int BpbBackupBootSector = 50;

    /// <summary>The file system type text, "FAT32   " (8 bytes; the first 5 are compared).</summary>
    private const int BpbFileSystemType = 82;

    /// <summary>A FAT32 FAT entry is 4 bytes, so one 512-byte sector of the FAT covers 128 clusters.</summary>
    private const int Fat32EntryBytes = 4;

    /// <summary>Cluster numbers 0 and 1 are reserved in every FAT; the data area starts at cluster 2.</summary>
    private const int FatReservedClusters = 2;

    // ----- FAT32 FSInfo sector layout -----

    /// <summary>The FSInfo sector starts with the signature "RRaA" (0x41615252 read little-endian) at byte 0.</summary>
    private const uint FsInfoLeadSignature = 0x41615252;

    /// <summary>... and has "rrAa" (0x61417272) at byte 484.</summary>
    private const int FsInfoStructSignatureOffset = 484;

    private const uint FsInfoStructSignature = 0x61417272;

    /// <summary>Bytes 488-491: the number of free clusters, or 0xFFFFFFFF for "unknown".</summary>
    private const int FsInfoFreeCount = 488;

    private const uint FsInfoUnknown = 0xFFFFFFFF;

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
        if (mbr[MbrSignatureOffset] != MbrSignature0 || mbr[MbrSignatureOffset + 1] != MbrSignature1)
        {
            PassThrough(mbr, "has no MBR partition table");
            return;
        }

        var boot = Entry(mbr, 0);
        var root = Entry(mbr, 1);
        if (boot.Type is not (MbrTypeFat32Chs or MbrTypeFat32Lba) || root.Size == 0 || boot.Start < 1 || boot.Start + boot.Size > root.Start)
        {
            PassThrough(mbr, "is not laid out as a FAT32 boot partition followed by the root partition");
            return;
        }

        // New boot size in sectors: at least the wanted size, rounded up to a whole MiB (never smaller than now).
        var newSize = (Math.Max(boot.Size, wantedBootBytes / Sector) + AlignSectors - 1) / AlignSectors * AlignSectors;
        if (newSize <= boot.Size)
        {
            PassThrough(mbr, null);
            return;
        }

        var delta = newSize - boot.Size;

        // The boot sector tells how the FAT32 file system is laid out. Sector 0 (the MBR) is already read, so
        // the bytes before the partition are sectors 1 .. boot.Start-1.
        var gap = (boot.Start - 1) * Sector;
        var before = ReadHead(gap);
        var bootSector = ReadHead(Sector);
        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(BpbBytesPerSector));
        var perCluster = bootSector[BpbSectorsPerCluster];
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(BpbReservedSectors));
        var fats = bootSector[BpbFatCount];
        var oldFatSize = BinaryPrimitives.ReadUInt32LittleEndian(bootSector.AsSpan(BpbFatSize32));

        // Only the layout this code understands is changed: 512-byte sectors, at least the boot sector and FSInfo
        // reserved (2 sectors), one or two FATs, a FAT32 size and the "FAT32" type text. Anything else passes through.
        var isFat32 = bytesPerSector == Sector && perCluster != 0 && reserved >= 2 && fats is 1 or 2 && oldFatSize != 0
            && BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(BpbFatSize16)) == 0
            && System.Text.Encoding.ASCII.GetString(bootSector, BpbFileSystemType, "FAT32".Length) == "FAT32";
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

        // The new FAT must have an entry for every cluster of the bigger data area (plus the two reserved ones),
        // rounded up to whole sectors of Sector / Fat32EntryBytes (128) entries each. Sizing it from the whole
        // partition rather than the data area alone over-counts slightly, which only leaves a few unused entries.
        var entriesPerSector = Sector / Fat32EntryBytes;
        var newFatSize = ((newSize / perCluster) + FatReservedClusters + entriesPerSector - 1) / entriesPerSector;
        var newData = newSize - reserved - fats * newFatSize;
        var oldData = boot.Size - reserved - fats * oldFatSize;
        if (newData <= oldData)
        {
            throw new InvalidDataException("The boot partition could not be made bigger.");
        }

        var newBootSector = reservedArea.AsSpan(0, Sector);
        BinaryPrimitives.WriteUInt32LittleEndian(newBootSector[BpbTotalSectors32..], checked((uint)newSize));
        BinaryPrimitives.WriteUInt32LittleEndian(newBootSector[BpbFatSize32..], checked((uint)newFatSize));
        var fsInfo = BinaryPrimitives.ReadUInt16LittleEndian(newBootSector[BpbFsInfoSector..]);
        var backup = BinaryPrimitives.ReadUInt16LittleEndian(newBootSector[BpbBackupBootSector..]);
        if (backup > 0 && backup < reserved)
        {
            newBootSector.CopyTo(reservedArea.AsSpan(backup * Sector));
        }

        // The free-cluster count grows with the new clusters. Keep it exact, not "unknown" (0xFFFFFFFF): when
        // Windows mounts a volume whose count is unknown it rewrites it, which would change the card right
        // after it was written and make the read-back check fail.
        var addedClusters = (uint)((newData / perCluster) - (oldData / perCluster));
        // The backup boot sector is followed by a backup FSInfo sector, so both copies are updated.
        foreach (var sector in new[] { fsInfo, backup + 1 })
        {
            if (sector > 0 && sector < reserved)
            {
                var info = reservedArea.AsSpan(sector * Sector, Sector);
                if (BinaryPrimitives.ReadUInt32LittleEndian(info) == FsInfoLeadSignature
                    && BinaryPrimitives.ReadUInt32LittleEndian(info[FsInfoStructSignatureOffset..]) == FsInfoStructSignature)
                {
                    var free = BinaryPrimitives.ReadUInt32LittleEndian(info[FsInfoFreeCount..]);
                    if (free != FsInfoUnknown)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(info[FsInfoFreeCount..], free + addedClusters);
                    }
                }
            }
        }

        // The old FAT followed by zeros: a zero FAT32 entry means "free cluster".
        var newFat = new byte[newFatSize * Sector];
        fat.CopyTo(newFat, 0);

        // The new partition table: bigger boot partition, root partition moved up by the same amount.
        // Entry 0 (boot) gets its new size; entry 1 (root) its new first sector.
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(MbrPartitionTable + MbrEntrySize), checked((uint)newSize));
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(MbrPartitionTable + MbrEntryBytes + MbrEntryStart), checked((uint)(root.Start + delta)));

        // Output: MBR, pre-partition gap, reserved area, the grown FAT copies, the old data area, zeros for the new
        // clusters, the original gap up to the root partition, then the rest of the image unchanged.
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
        var at = MbrPartitionTable + (MbrEntryBytes * index);
        return (mbr[at + MbrEntryType],
            BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(at + MbrEntryStart)),
            BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(at + MbrEntrySize)));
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
