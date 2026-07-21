using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Models;
using System.IO;
using System.Text;
using System.Threading;

namespace PS2DFB.Core.Formats.Pfs;

/// <summary>
/// Mounts a PFS partition and navigates its directory tree by resolving inodes
/// ("segment descriptors"), following the real ps2sdk libpfs layout:
///
///   • Superblock at fixed sector PFS_SUPER_SECTOR (8192) of subpart 0.
///     magic 0x50465300, zone_size @0x10, root blockinfo @0x20 (number@0x20, subpart@0x24).
///   • A zone number N in subpart S maps to LBA = subpartBase(S) + N × (zone_size/512).
///   • An inode is a 1024-byte struct (magic "SEGD" 0x53454744 @0x04) whose data[114]
///     array @0x28 lists its content zones as blockinfo {number(u32), subpart(u16), count(u16)}.
///     data[0] is the inode's own block; real content is data[1..number_data-1].
///   • A directory's content zones hold packed dentries:
///       inode(u32) sub(u8) pLen(u8) aLen(u16) name[pLen]
///     Advance by (aLen & 0x0FFF); type = (aLen & 0xF000): 0x1000 dir, 0x2000 file.
/// </summary>
public class PfsVolume
{
    private const int  SuperSector    = 8192;         // PFS_SUPER_SECTOR
    private const uint SuperMagic     = 0x50465300;   // "PFS\0"
    private const uint SegdMagic      = 0x53454744;   // "SEGD" — inode/segment descriptor
    private const int  InodeMaxBlocks = 114;
    private const int  InodeBytes     = 1024;

    private readonly IDiskReader _disk;
    private readonly Ps2Partition _partition;

    private uint _zoneSize;
    private int  _zoneSectors;
    private uint _rootNumber;
    private byte _rootSubpart;

    public bool   IsValid        { get; private set; }
    public string DiagnosticInfo { get; private set; } = string.Empty;
    public uint   RootInode      => _rootNumber;
    public byte   RootSubpart    => _rootSubpart;

    /// <summary>
    /// Mount info needed by the write path (<see cref="PfsWriter"/>/<see cref="PfsBitmap"/>/
    /// <see cref="PfsJournal"/>). Null until a successful <see cref="Mount"/>.
    /// </summary>
    internal PfsMountInfo? MountInfo { get; private set; }

    public PfsVolume(IDiskReader disk, Ps2Partition partition)
    {
        _disk = disk;
        _partition = partition;
    }

    /// <summary>Reads the superblock and locates the root directory inode.</summary>
    public bool Mount()
    {
        try
        {
            byte[] sb = _disk.ReadSectors(_partition.StartLba + SuperSector, 1);
            if (sb.Length < 0x28 || ReadU32(sb, 0) != SuperMagic)
            {
                DiagnosticInfo = $"PFS superblock not found at sector {SuperSector} of the partition.";
                return IsValid = false;
            }

            _zoneSize    = ReadU32(sb, 0x10);
            if (_zoneSize < 512 || _zoneSize > (1 << 20)) _zoneSize = 8192;
            _zoneSectors = (int)(_zoneSize / 512);
            _rootNumber  = ReadU32(sb, 0x20);
            _rootSubpart = (byte)ReadU16(sb, 0x24);

            // Log (journal) blockinfo @0x18 and mount info for the write path.
            uint logNumber   = ReadU32(sb, 0x18);
            byte logSubpart  = (byte)ReadU16(sb, 0x1C);
            ushort logCount  = ReadU16(sb, 0x1E);
            uint numSubs     = ReadU32(sb, 0x14);
            int sectorScale  = (int)Math.Round(Math.Log2(_zoneSize / 512.0));
            int inodeScale   = (int)Math.Round(Math.Log2(_zoneSize / (double)InodeBytes));

            var mountInfo = new PfsMountInfo
            {
                ZoneSize    = _zoneSize,
                SectorScale = sectorScale,
                InodeScale  = inodeScale,
                NumSubs     = numSubs,
                Root        = new PfsBlockInfo { Number = _rootNumber, Subpart = _rootSubpart, Count = 1 },
                Log         = new PfsBlockInfo { Number = logNumber, Subpart = logSubpart, Count = logCount },
            };
            MountInfo = mountInfo;

            // Replay any pending metadata journal (from this app or the real PS2) before
            // any further read/write — required for correctness, see PfsJournal.Restore.
            // Skipped when the disk was opened read-only (no IDiskWriter available).
            if (_disk is IDiskWriter writer)
            {
                try { new PfsJournal(_disk, writer, _partition, mountInfo).Restore(); }
                catch { /* best-effort: a corrupt/unreadable journal must not block mounting for reading */ }
            }

            DiagnosticInfo =
                $"PFS superblock @ sector {SuperSector}\n" +
                $"  ZoneSize:  {_zoneSize} bytes ({_zoneSectors} sectors/zone)\n" +
                $"  Root:      inode {_rootNumber} (subpart {_rootSubpart})\n" +
                $"  Sub-parts: {_partition.SubEntries.Count + 1}";
            return IsValid = true;
        }
        catch (Exception ex)
        {
            DiagnosticInfo = $"Exception while mounting PFS: {ex.Message}";
            return IsValid = false;
        }
    }

    /// <summary>
    /// Creates a new file in the directory identified by (parentSub, parentInode) — the
    /// drag-drop upload feature. Bounded, safety-first write path; see <see cref="PfsWriter"/>
    /// for what is (and isn't) supported. Requires the mounted disk to be write-capable
    /// (<see cref="IDiskWriter"/>) and a successful <see cref="Mount"/>.
    /// </summary>
    internal PfsWriter.UploadResult TryCreateFile(byte parentSub, uint parentInode, string name, byte[] data)
    {
        if (!IsValid || MountInfo is null)
            return new PfsWriter.UploadResult(PfsWriter.UploadStatus.Error, "PFS volume is not mounted.");
        if (_disk is not IDiskWriter writer)
            return new PfsWriter.UploadResult(PfsWriter.UploadStatus.Error, "Disk was not opened for writing.");

        return new PfsWriter(_disk, writer, _partition, MountInfo).TryCreateFile(parentSub, parentInode, name, data);
    }

    /// <summary>Deletes a file (not a folder) — see <see cref="PfsWriter.TryDeleteFile"/>.</summary>
    internal PfsWriter.DeleteResult TryDeleteFile(byte parentSub, uint parentInode, string name)
    {
        if (!IsValid || MountInfo is null)
            return new PfsWriter.DeleteResult(PfsWriter.DeleteStatus.Error, "PFS volume is not mounted.");
        if (_disk is not IDiskWriter writer)
            return new PfsWriter.DeleteResult(PfsWriter.DeleteStatus.Error, "Disk was not opened for writing.");

        return new PfsWriter(_disk, writer, _partition, MountInfo).TryDeleteFile(parentSub, parentInode, name);
    }

    /// <summary>Renames a file (not a folder) — see <see cref="PfsWriter.TryRenameFile"/>.</summary>
    internal PfsWriter.RenameResult TryRenameFile(byte parentSub, uint parentInode, string oldName, string newName)
    {
        if (!IsValid || MountInfo is null)
            return new PfsWriter.RenameResult(PfsWriter.RenameStatus.Error, "PFS volume is not mounted.");
        if (_disk is not IDiskWriter writer)
            return new PfsWriter.RenameResult(PfsWriter.RenameStatus.Error, "Disk was not opened for writing.");

        return new PfsWriter(_disk, writer, _partition, MountInfo).TryRenameFile(parentSub, parentInode, oldName, newName);
    }

    /// <summary>Lists the root directory.</summary>
    public List<Ps2FileEntry> ListRoot(CancellationToken ct = default) => ListDirectory(_rootSubpart, _rootNumber, ct);

    /// <summary>
    /// Lists a directory identified by the (subpart, zone-number) of its inode.
    /// Returns files and sub-directories with sizes/dates resolved from their inodes.
    /// Reads one inode per entry, so a large directory is cancellable via <paramref name="ct"/>.
    /// </summary>
    public List<Ps2FileEntry> ListDirectory(byte sub, uint inodeNumber, CancellationToken ct = default)
    {
        var results = new List<Ps2FileEntry>();
        if (!IsValid) return results;

        byte[]? inode = ReadInode(sub, inodeNumber);
        if (inode is null) return results;

        int numberData = (int)ReadU32(inode, 0x3E4);         // entries used in data[]
        numberData = Math.Clamp(numberData, 0, InodeMaxBlocks);

        // data[0] is the inode's own block; real content starts at data[1].
        for (int i = 1; i < numberData; i++)
        {
            ct.ThrowIfCancellationRequested();
            int bi        = 0x28 + i * 8;
            uint zNumber  = ReadU32(inode, bi);
            ushort zSub   = ReadU16(inode, bi + 4);
            ushort zCount = ReadU16(inode, bi + 6);
            if (zNumber == 0 || zCount == 0) continue;

            for (uint z = 0; z < zCount; z++)
            {
                byte[] zone;
                try   { zone = ReadZone((byte)zSub, zNumber + z); }
                catch { continue; }
                ParseDentries(zone, results);
            }
        }

        // Resolve size/type/date for each entry from its own inode (one read each).
        foreach (var e in results)
        {
            ct.ThrowIfCancellationRequested();
            byte[]? child = ReadInode(e.SubPart, e.InodeBlock);
            if (child is null) continue;
            e.Size     = (long)ReadU64(child, 0x3D8);
            e.Modified = ReadPfsDate(child, 0x3D0);          // mtime
        }

        return results;
    }

    /// <summary>
    /// Reads the full contents of a file identified by the (subpart, zone-number)
    /// of its inode. Returns the bytes truncated to the inode's declared size.
    /// Only inline data[] blocks are followed (no indirect segments).
    /// </summary>
    public byte[]? ReadFile(byte sub, uint inodeNumber)
    {
        if (!IsValid) return null;

        byte[]? inode = ReadInode(sub, inodeNumber);
        if (inode is null) return null;

        long size       = (long)ReadU64(inode, 0x3D8);
        int  numberData = Math.Clamp((int)ReadU32(inode, 0x3E4), 0, InodeMaxBlocks);

        using var ms = new MemoryStream();
        for (int i = 1; i < numberData && ms.Length < size; i++)
        {
            int bi        = 0x28 + i * 8;
            uint zNumber  = ReadU32(inode, bi);
            ushort zSub   = ReadU16(inode, bi + 4);
            ushort zCount = ReadU16(inode, bi + 6);
            if (zNumber == 0 || zCount == 0) continue;

            for (uint z = 0; z < zCount && ms.Length < size; z++)
            {
                byte[] zone;
                try   { zone = ReadZone((byte)zSub, zNumber + z); }
                catch { return ms.ToArray(); }
                ms.Write(zone, 0, zone.Length);
            }
        }

        byte[] all = ms.ToArray();
        if (size > 0 && size < all.Length) Array.Resize(ref all, (int)size);
        return all;
    }

    // ── inode / zone access ────────────────────────────────────────────────────

    private long SubpartBase(byte sub)
    {
        if (sub == 0) return _partition.StartLba;
        int idx = sub - 1;
        return idx < _partition.SubEntries.Count
            ? _partition.SubEntries[idx].StartLba
            : _partition.StartLba;
    }

    private uint ZoneLba(byte sub, uint number) =>
        (uint)(SubpartBase(sub) + (long)number * _zoneSectors);

    private byte[] ReadZone(byte sub, uint number) =>
        _disk.ReadSectors(ZoneLba(sub, number), _zoneSectors);

    private byte[]? ReadInode(byte sub, uint number)
    {
        byte[] data = _disk.ReadSectors(ZoneLba(sub, number), InodeBytes / 512);
        if (data.Length < 0x3E8 || ReadU32(data, 0x04) != SegdMagic) return null;
        return data;
    }

    private static void ParseDentries(byte[] data, List<Ps2FileEntry> results)
    {
        int o = 0;
        while (o + 8 <= data.Length)
        {
            uint inode  = ReadU32(data, o);
            byte sub    = data[o + 4];
            byte pLen   = data[o + 5];
            ushort aLen = ReadU16(data, o + 6);

            int alloc = aLen & 0x0FFF;
            if (alloc < 8) break;                        // malformed / end of packed area

            if (inode != 0 && pLen > 0 && o + 8 + pLen <= data.Length)
            {
                string name = Encoding.ASCII.GetString(data, o + 8, pLen).TrimEnd('\0');
                if (name is not ("." or ".."))
                {
                    int type = aLen & 0xF000;
                    results.Add(new Ps2FileEntry
                    {
                        Name        = name,
                        IsDirectory = type == 0x1000,     // FIO_S_IFDIR
                        InodeBlock  = inode,
                        SubPart     = sub,
                    });
                }
            }

            o += alloc;
        }
    }

    private static DateTime ReadPfsDate(byte[] d, int o)
    {
        // pfs_datetime: unused(1) sec(1) min(1) hour(1) day(1) month(1) year(2, LE)
        try
        {
            int sec = d[o + 1], min = d[o + 2], hour = d[o + 3];
            int day = d[o + 4], month = d[o + 5];
            int year = d[o + 6] | (d[o + 7] << 8);
            if (year < 1990 || year > 2100 || month is < 1 or > 12 || day is < 1 or > 31)
                return DateTime.MinValue;
            return new DateTime(year, month, day, hour, min, sec);
        }
        catch { return DateTime.MinValue; }
    }

    private static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
    private static ushort ReadU16(byte[] d, int o) =>
        (ushort)(d[o] | d[o + 1] << 8);
    private static ulong ReadU64(byte[] d, int o) =>
        ReadU32(d, o) | ((ulong)ReadU32(d, o + 4) << 32);
}
