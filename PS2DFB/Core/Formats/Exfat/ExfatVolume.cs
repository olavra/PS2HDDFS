using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Models;
using System.IO;
using System.Text;
using System.Threading;

namespace PS2DFB.Core.Formats.Exfat;

/// <summary>
/// Read-only exFAT reader for the filesystem partition of an APA-Jail disk
/// (PSBBN Definitive Project). DiscUtils cannot read exFAT, so this parses the
/// Microsoft exFAT layout directly — enough to browse the whole tree and read files.
///
///   • Boot sector (VBR) at the partition's first sector: OEM "EXFAT   " at 0x03,
///     FatOffset@0x50, ClusterHeapOffset@0x58, RootDirFirstCluster@0x60,
///     BytesPerSectorShift@0x6C, SectorsPerClusterShift@0x6D (all relative to the
///     partition start).
///   • Cluster N (N ≥ 2) → abs LBA = partStart + clusterHeapOffset + (N-2)*sectorsPerCluster.
///   • FAT is a u32-per-cluster table at partStart + fatOffset; a chain ends at ≥ 0xFFFFFFF8.
///     Files/dirs with the NoFatChain flag are contiguous and ignore the FAT entirely.
///   • A directory is a stream of 32-byte entries: 0x85 File + 0xC0 Stream-Extension +
///     N × 0xC1 File-Name form one file/dir "set"; 0x00 ends the directory.
///
/// Reference: Microsoft exFAT file system specification.
/// </summary>
public sealed class ExfatVolume
{
    // Directory entry type bytes
    private const byte EntryEnd        = 0x00;
    private const byte EntryVolumeLabel = 0x83;
    private const byte EntryFile       = 0x85;
    private const byte EntryStreamExt  = 0xC0;
    private const byte EntryFileName   = 0xC1;
    private const byte InUseBit        = 0x80;

    private const uint FatEocMin = 0xFFFFFFF8;  // end-of-chain marker range
    private const int  MaxReadClustersPerCall = 256; // coalesce up to this many clusters per read

    private readonly IDiskReader _disk;
    private readonly Ps2Partition _partition;

    private long _partStart;         // absolute LBA of the partition (exFAT PartitionOffset)
    private uint _fatOffset;         // sectors, relative to partStart
    private uint _clusterHeapOffset; // sectors, relative to partStart
    private uint _clusterCount;
    private uint _rootCluster;
    private int  _sectorsPerCluster;
    private int  _bytesPerSector = 512;
    private int  _clusterBytes;

    // Tiny one-sector cache for FAT lookups.
    private long   _fatCacheSector = -1;
    private byte[]? _fatCache;

    public bool   IsValid        { get; private set; }
    public string DiagnosticInfo { get; private set; } = string.Empty;
    public string VolumeLabel    { get; private set; } = string.Empty;

    public ExfatVolume(IDiskReader disk, Ps2Partition partition)
    {
        _disk = disk;
        _partition = partition;
    }

    /// <summary>Reads the boot sector, validates the exFAT signature and reads the volume label.</summary>
    public bool Mount()
    {
        try
        {
            _partStart = _partition.StartLba;
            byte[] vbr = _disk.ReadSectors((uint)_partStart, 1);
            string oem = vbr.Length >= 11 ? Encoding.ASCII.GetString(vbr, 3, 8) : string.Empty;
            if (!oem.StartsWith("EXFAT", StringComparison.Ordinal))
            {
                DiagnosticInfo = $"exFAT boot signature not found (OEM='{oem}') at LBA {_partStart}.";
                return IsValid = false;
            }

            int bytesPerSectorShift    = vbr[0x6C];
            int sectorsPerClusterShift = vbr[0x6D];
            _bytesPerSector    = 1 << bytesPerSectorShift;
            _sectorsPerCluster = 1 << sectorsPerClusterShift;
            _fatOffset         = ReadU32(vbr, 0x50);
            _clusterHeapOffset = ReadU32(vbr, 0x58);
            _clusterCount      = ReadU32(vbr, 0x5C);
            _rootCluster       = ReadU32(vbr, 0x60);
            _clusterBytes      = _sectorsPerCluster * _bytesPerSector;

            if (_bytesPerSector != 512)
            {
                DiagnosticInfo = $"Unsupported exFAT sector size ({_bytesPerSector}); only 512 is supported.";
                return IsValid = false;
            }
            if (_rootCluster < 2 || _clusterBytes <= 0)
            {
                DiagnosticInfo = "exFAT boot sector has implausible geometry.";
                return IsValid = false;
            }

            IsValid = true;                 // needed so ReadRoot() below can run
            VolumeLabel = ReadVolumeLabel();

            DiagnosticInfo =
                (string.IsNullOrEmpty(VolumeLabel) ? "" : $"Volume label: {VolumeLabel}\n") +
                $"  Cluster size: {_clusterBytes / 1024} KB ({_sectorsPerCluster} sectors)\n" +
                $"  Clusters:     {_clusterCount:N0}\n" +
                $"  Root cluster: {_rootCluster}";
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticInfo = $"Exception while mounting exFAT: {ex.Message}";
            return IsValid = false;
        }
    }

    /// <summary>Lists the root directory.</summary>
    public List<Ps2FileEntry> ListRoot(CancellationToken ct = default) => ParseDirectory(_rootCluster, contiguous: false, byteCount: 0, ct);

    /// <summary>
    /// Lists a directory identified by its first cluster. <paramref name="contiguous"/> is the
    /// entry's NoFatChain flag and <paramref name="byteCount"/> its declared size (from its parent).
    /// </summary>
    public List<Ps2FileEntry> ListDirectory(uint firstCluster, bool contiguous, long byteCount, CancellationToken ct = default) =>
        ParseDirectory(firstCluster, contiguous, byteCount, ct);

    /// <summary>Reads a file's bytes, truncated to its declared size.</summary>
    public byte[]? ReadFile(uint firstCluster, bool contiguous, long size)
    {
        if (!IsValid) return null;
        if (size <= 0 || firstCluster < 2) return Array.Empty<byte>();
        byte[] all = ReadChain(firstCluster, contiguous, size);
        if (all.Length > size) Array.Resize(ref all, (int)size);
        return all;
    }

    // ── directory parsing ───────────────────────────────────────────────────────

    private List<Ps2FileEntry> ParseDirectory(uint firstCluster, bool contiguous, long byteCount, CancellationToken ct = default)
    {
        var results = new List<Ps2FileEntry>();
        if (!IsValid || firstCluster < 2) return results;

        byte[] dir = ReadChain(firstCluster, contiguous, byteCount);

        int o = 0;
        while (o + 32 <= dir.Length)
        {
            ct.ThrowIfCancellationRequested();
            byte type = dir[o];
            if (type == EntryEnd) break;                 // end of directory
            if ((type & InUseBit) == 0) { o += 32; continue; }   // unused/deleted

            if (type != EntryFile) { o += 32; continue; }

            int secondaryCount = dir[o + 1];
            ushort attributes  = ReadU16(dir, o + 4);
            bool   isDirectory = (attributes & 0x10) != 0;   // ATTR_DIRECTORY
            uint   mtimeRaw    = ReadU32(dir, o + 0x0C);      // LastModifiedTimestamp

            // Stream-Extension entry immediately follows the File entry.
            int so = o + 32;
            if (so + 32 > dir.Length || dir[so] != EntryStreamExt) { o += 32; continue; }

            byte  secFlags     = dir[so + 1];
            bool  noFatChain   = (secFlags & 0x02) != 0;     // NoFatChain
            int   nameLength   = dir[so + 3];
            uint  entryCluster = ReadU32(dir, so + 0x14);    // FirstCluster
            ulong dataLength   = ReadU64(dir, so + 0x18);    // DataLength

            // File-Name entries follow the Stream-Extension entry (15 UTF-16 chars each).
            var name = new StringBuilder(nameLength);
            int need = nameLength;
            int no   = so + 32;
            while (need > 0 && no + 32 <= dir.Length && dir[no] == EntryFileName)
            {
                int take = Math.Min(15, need);
                name.Append(Encoding.Unicode.GetString(dir, no + 2, take * 2));
                need -= take;
                no   += 32;
            }

            string fileName = name.ToString().TrimEnd('\0');
            if (fileName.Length > 0 && fileName is not ("." or ".."))
            {
                results.Add(new Ps2FileEntry
                {
                    Name            = fileName,
                    IsDirectory     = isDirectory,
                    IsExfatEntry    = true,
                    InodeBlock      = entryCluster,          // reused as exFAT first cluster
                    ExfatContiguous = noFatChain,
                    Size            = (long)dataLength,
                    Modified        = DecodeTimestamp(mtimeRaw),
                });
            }

            // Skip the whole entry set (File + its secondaries).
            o += 32 * (1 + secondaryCount);
        }

        return results;
    }

    private string ReadVolumeLabel()
    {
        try
        {
            byte[] dir = ReadChain(_rootCluster, contiguous: false, byteCount: 0);
            for (int o = 0; o + 32 <= dir.Length; o += 32)
            {
                byte type = dir[o];
                if (type == EntryEnd) break;
                if (type == EntryVolumeLabel)
                {
                    int len = Math.Min((int)dir[o + 1], 11);
                    return Encoding.Unicode.GetString(dir, o + 2, len * 2).TrimEnd('\0');
                }
            }
        }
        catch { /* label is optional */ }
        return string.Empty;
    }

    // ── cluster / FAT access ────────────────────────────────────────────────────

    /// <summary>
    /// Reads a cluster chain into a byte buffer. Contiguous data (NoFatChain) is read
    /// as consecutive clusters; otherwise the FAT chain is followed. <paramref name="byteCount"/>
    /// caps the read (0 = until the FAT end-of-chain, used for directories/root).
    /// </summary>
    private byte[] ReadChain(uint firstCluster, bool contiguous, long byteCount)
    {
        using var ms = new MemoryStream();
        long remaining = byteCount > 0 ? byteCount : long.MaxValue;
        long guard = 0;
        long maxClusters = (long)_clusterCount + 2;

        if (contiguous && byteCount > 0)
        {
            long clustersNeeded = (byteCount + _clusterBytes - 1) / _clusterBytes;
            uint cluster = firstCluster;
            long done = 0;
            while (done < clustersNeeded)
            {
                int run = (int)Math.Min(clustersNeeded - done, MaxReadClustersPerCall);
                byte[] buf = ReadClusters(cluster, run);
                ms.Write(buf, 0, buf.Length);
                cluster += (uint)run;
                done    += run;
            }
        }
        else
        {
            uint cluster = firstCluster;
            while (cluster >= 2 && cluster < FatEocMin && remaining > 0 && guard++ < maxClusters)
            {
                byte[] buf = ReadClusters(cluster, 1);
                int toWrite = (int)Math.Min(buf.Length, remaining);
                ms.Write(buf, 0, toWrite);
                remaining -= toWrite;
                cluster = FatNext(cluster);
            }
        }

        return ms.ToArray();
    }

    private byte[] ReadClusters(uint firstCluster, int count)
    {
        if (firstCluster < 2 || firstCluster - 1 > _clusterCount)
            return Array.Empty<byte>();
        long lba = _partStart + _clusterHeapOffset + (long)(firstCluster - 2) * _sectorsPerCluster;
        return _disk.ReadSectors((uint)lba, count * _sectorsPerCluster);
    }

    private uint FatNext(uint cluster)
    {
        long byteOffset = (_partStart + _fatOffset) * 512L + (long)cluster * 4;
        long sector = byteOffset / 512;
        int  within = (int)(byteOffset % 512);   // multiple of 4 → never straddles a sector
        if (sector != _fatCacheSector)
        {
            _fatCache = _disk.ReadSectors((uint)sector, 1);
            _fatCacheSector = sector;
        }
        return ReadU32(_fatCache!, within);
    }

    // ── timestamp ───────────────────────────────────────────────────────────────

    private static DateTime DecodeTimestamp(uint t)
    {
        // exFAT timestamp: sec/2 [0-4], min [5-10], hour [11-15], day [16-20], month [21-24], year-1980 [25-31]
        int sec   = (int)((t & 0x1F) * 2);
        int min   = (int)((t >> 5)  & 0x3F);
        int hour  = (int)((t >> 11) & 0x1F);
        int day   = (int)((t >> 16) & 0x1F);
        int month = (int)((t >> 21) & 0x0F);
        int year  = (int)((t >> 25) & 0x7F) + 1980;
        if (month is < 1 or > 12 || day is < 1 or > 31) return DateTime.MinValue;
        try   { return new DateTime(year, month, day, hour, min, Math.Min(sec, 59)); }
        catch { return DateTime.MinValue; }
    }

    // ── little-endian helpers ────────────────────────────────────────────────────

    private static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
    private static ushort ReadU16(byte[] d, int o) =>
        (ushort)(d[o] | d[o + 1] << 8);
    private static ulong ReadU64(byte[] d, int o) =>
        ReadU32(d, o) | ((ulong)ReadU32(d, o + 4) << 32);
}
