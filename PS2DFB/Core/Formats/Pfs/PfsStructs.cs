namespace PS2DFB.Core.Formats.Pfs;

/// <summary>
/// Constants and plain data holders mirroring ps2sdk's <c>libpfs.h</c>
/// (iop/hdd/libpfs/include/libpfs.h). Field names/offsets match the real driver so the
/// write path (<see cref="PfsWriter"/>, <see cref="PfsBitmap"/>, <see cref="PfsJournal"/>)
/// produces byte-identical structures to what the PS2 IOP driver itself would write.
/// </summary>
internal static class PfsConstants
{
    public const uint SuperMagic       = 0x50465300; // "PFS\0"
    public const uint JournalMagic     = 0x5046534C; // "PFSL"
    public const uint SegdMagic        = 0x53454744; // "SEGD" — direct segment descriptor (inode)
    public const uint SegiMagic        = 0x53454749; // "SEGI" — indirect segment descriptor (unsupported)

    public const int  SuperSector       = 8192; // PFS_SUPER_SECTOR
    public const int  SuperBackupSector = 8193; // PFS_SUPER_BACKUP_SECTOR

    public const int  InodeMaxBlocks = 114; // PFS_INODE_MAX_BLOCKS — data[] slots per inode
    public const int  MetaSize       = 1024; // pfsMetaSize — size of one inode/dentry-chunk/bitmap-chunk/journal-half
    public const int  PfsBlockSize   = 1;    // pfsBlockSize — block-size scale in sectors (1 => 2 sectors = 1024 B)
    public const uint BitsPerBitmapChunk = 8192; // pfsBitsPerBitmapChunk

    // File mode bits (FIO_S_IFMT family)
    public const ushort FioSIfmt = 0xF000;
    public const ushort FioSIfdir = 0x1000;
    public const ushort FioSIfreg = 0x2000;
    public const ushort FioSIflnk = 0x4000; // not produced by this app; used only for detection elsewhere

    // Default mode/attr/uid/gid used for files this app creates — matches the convention
    // ps2sdk's pfsFormat() uses for the root dir (0x11FF) but with IFREG instead of IFDIR,
    // and libpfs.h's documented "HDD Browser" UID/GID convention (0xFFFF).
    public const ushort NewFileMode = FioSIfreg | 0x1FF; // rwxrwxrwx regular file
    public const ushort NewFileAttr = 0x0007;            // READABLE | WRITEABLE | EXECUTABLE
    public const ushort PfsUid = 0xFFFF;
    public const ushort PfsGid = 0xFFFF;

    public const int  MaxJournalEntries = 127; // pfs_journal_t.log[127]
}

/// <summary>blockinfo (8 bytes): {u32 number; u16 subpart; u16 count;} — a run of `count` contiguous zones.</summary>
internal struct PfsBlockInfo
{
    public uint   Number;
    public ushort Subpart;
    public ushort Count;
}

/// <summary>
/// In-memory mount state needed by the writer/bitmap/journal, computed once in
/// <see cref="PfsVolume.Mount"/> — mirrors the fields of ps2sdk's <c>pfs_mount_t</c> that
/// the write path actually needs (no cache/free-zone bookkeeping; this app allocates via a
/// fresh bitmap scan per transaction instead of tracking free-zone counters).
/// </summary>
internal sealed class PfsMountInfo
{
    public required uint ZoneSize;      // superblock zone_size (bytes)
    public required int  SectorScale;   // log2(zoneSize/512)  — zones -> sectors
    public required int  InodeScale;    // log2(zoneSize/1024) — zones -> 1024-byte "blocks"
    public required uint NumSubs;       // superblock num_subs
    public required PfsBlockInfo Root;  // superblock root blockinfo
    public required PfsBlockInfo Log;   // superblock log (journal) blockinfo
}

/// <summary>
/// SEGD inode (1024 bytes). Field layout matches ps2sdk's <c>pfs_inode_t</c> exactly —
/// byte offsets given for reference (also enforced by <see cref="PfsInodeCodec"/>).
/// </summary>
internal sealed class PfsInode
{
    public uint Checksum;                              // 0x000 — sum of all other u32 words
    public uint Magic;                                  // 0x004 — PfsConstants.SegdMagic
    public PfsBlockInfo InodeBlock;                     // 0x008 — this inode's own block
    public PfsBlockInfo NextSegment;                    // 0x010 — next SEGI (0 = none)
    public PfsBlockInfo LastSegment;                    // 0x018 — last segment descriptor
    public PfsBlockInfo Unused;                         // 0x020
    public PfsBlockInfo[] Data = new PfsBlockInfo[PfsConstants.InodeMaxBlocks]; // 0x028 — 114 * 8 = 912 bytes, ends 0x3B8
    public ushort Mode;                                 // 0x3B8
    public ushort Attr;                                 // 0x3BA
    public ushort Uid;                                  // 0x3BC
    public ushort Gid;                                  // 0x3BE
    public byte[] Atime = new byte[8];                  // 0x3C0
    public byte[] Ctime = new byte[8];                  // 0x3C8
    public byte[] Mtime = new byte[8];                  // 0x3D0
    public ulong Size;                                  // 0x3D8
    public uint NumberBlocks;                            // 0x3E0
    public uint NumberData;                              // 0x3E4
    public uint NumberSegdesc;                           // 0x3E8
    public uint Subpart;                                  // 0x3EC
    // 0x3F0..0x3FF: reserved[4] (16 bytes) — pads to 1024
}

/// <summary>Directory entry (packed, variable length). aLen alignment: (pLen+8+3) &amp; ~3.</summary>
internal sealed class PfsDentry
{
    public uint   Inode;
    public byte   Sub;
    public byte   PLen;
    public ushort ALen; // allocated length, low 12 bits = size, high 4 bits = FIO_S_IFMT type
    public string Name = string.Empty;
}
