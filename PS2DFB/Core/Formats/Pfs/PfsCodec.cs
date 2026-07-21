namespace PS2DFB.Core.Formats.Pfs;

/// <summary>
/// Binary encode/decode for the PFS on-disk structures (<see cref="PfsInode"/>,
/// <see cref="PfsDentry"/>, the journal header) plus the checksum algorithms, ported
/// byte-for-byte from ps2sdk's <c>libpfs</c> (<c>inode.c: pfsInodeCheckSum</c>,
/// <c>journal.c: pfsJournalChecksum</c>).
/// </summary>
internal static class PfsCodec
{
    // ── checksums ────────────────────────────────────────────────────────────

    /// <summary>Sum of all u32 words in the 1024-byte inode block except word[0] (the checksum itself).</summary>
    public static uint InodeChecksum(byte[] inodeBlock)
    {
        uint sum = 0;
        for (int i = 1; i < 256; i++)
            sum += ReadU32(inodeBlock, i * 4);
        return sum;
    }

    /// <summary>Sum of u32 words[2..255] of the journal header, masked to 16 bits.</summary>
    public static ushort JournalChecksum(byte[] journalBlock)
    {
        uint sum = 0;
        for (int i = 2; i < 256; i++)
            sum += ReadU32(journalBlock, i * 4);
        return (ushort)(sum & 0xFFFF);
    }

    // ── blockinfo (8 bytes) ─────────────────────────────────────────────────

    public static PfsBlockInfo ReadBlockInfo(byte[] d, int o) => new()
    {
        Number  = ReadU32(d, o),
        Subpart = ReadU16(d, o + 4),
        Count   = ReadU16(d, o + 6),
    };

    public static void WriteBlockInfo(byte[] d, int o, PfsBlockInfo bi)
    {
        WriteU32(d, o, bi.Number);
        WriteU16(d, o + 4, bi.Subpart);
        WriteU16(d, o + 6, bi.Count);
    }

    // ── inode (1024 bytes) ──────────────────────────────────────────────────

    public static PfsInode DecodeInode(byte[] d)
    {
        var inode = new PfsInode
        {
            Checksum      = ReadU32(d, 0x000),
            Magic         = ReadU32(d, 0x004),
            InodeBlock    = ReadBlockInfo(d, 0x008),
            NextSegment   = ReadBlockInfo(d, 0x010),
            LastSegment   = ReadBlockInfo(d, 0x018),
            Unused        = ReadBlockInfo(d, 0x020),
        };
        for (int i = 0; i < PfsConstants.InodeMaxBlocks; i++)
            inode.Data[i] = ReadBlockInfo(d, 0x028 + i * 8);

        inode.Mode          = ReadU16(d, 0x3B8);
        inode.Attr          = ReadU16(d, 0x3BA);
        inode.Uid           = ReadU16(d, 0x3BC);
        inode.Gid           = ReadU16(d, 0x3BE);
        Array.Copy(d, 0x3C0, inode.Atime, 0, 8);
        Array.Copy(d, 0x3C8, inode.Ctime, 0, 8);
        Array.Copy(d, 0x3D0, inode.Mtime, 0, 8);
        inode.Size          = ReadU64(d, 0x3D8);
        inode.NumberBlocks  = ReadU32(d, 0x3E0);
        inode.NumberData    = ReadU32(d, 0x3E4);
        inode.NumberSegdesc = ReadU32(d, 0x3E8);
        inode.Subpart       = ReadU32(d, 0x3EC);
        return inode;
    }

    /// <summary>Encodes an inode into a fresh 1024-byte (PfsConstants.MetaSize) block and fills the checksum.</summary>
    public static byte[] EncodeInode(PfsInode inode)
    {
        byte[] d = new byte[PfsConstants.MetaSize];

        WriteU32(d, 0x004, inode.Magic);
        WriteBlockInfo(d, 0x008, inode.InodeBlock);
        WriteBlockInfo(d, 0x010, inode.NextSegment);
        WriteBlockInfo(d, 0x018, inode.LastSegment);
        WriteBlockInfo(d, 0x020, inode.Unused);
        for (int i = 0; i < PfsConstants.InodeMaxBlocks; i++)
            WriteBlockInfo(d, 0x028 + i * 8, inode.Data[i]);

        WriteU16(d, 0x3B8, inode.Mode);
        WriteU16(d, 0x3BA, inode.Attr);
        WriteU16(d, 0x3BC, inode.Uid);
        WriteU16(d, 0x3BE, inode.Gid);
        Array.Copy(inode.Atime, 0, d, 0x3C0, 8);
        Array.Copy(inode.Ctime, 0, d, 0x3C8, 8);
        Array.Copy(inode.Mtime, 0, d, 0x3D0, 8);
        WriteU64(d, 0x3D8, inode.Size);
        WriteU32(d, 0x3E0, inode.NumberBlocks);
        WriteU32(d, 0x3E4, inode.NumberData);
        WriteU32(d, 0x3E8, inode.NumberSegdesc);
        WriteU32(d, 0x3EC, inode.Subpart);

        WriteU32(d, 0x000, InodeChecksum(d));
        return d;
    }

    // ── pfs_datetime_t (8 bytes): unused(1) sec(1) min(1) hour(1) day(1) month(1) year(2 LE) ──

    public static byte[] EncodeDateTime(DateTime dt) => new byte[]
    {
        0,
        (byte)dt.Second, (byte)dt.Minute, (byte)dt.Hour,
        (byte)dt.Day, (byte)dt.Month,
        (byte)(dt.Year & 0xFF), (byte)((dt.Year >> 8) & 0xFF),
    };

    // ── dentry (variable length, packed within a 1024-byte chunk) ───────────

    /// <summary>Allocated length for a dentry with a name of <paramref name="nameLen"/> bytes: (nameLen+8+3) &amp; ~3.</summary>
    public static int DentryAllocLength(int nameLen) => (nameLen + 8 + 3) & ~3;

    public static PfsDentry DecodeDentry(byte[] d, int o)
    {
        byte pLen = d[o + 5];
        ushort aLenRaw = ReadU16(d, o + 6);
        var dentry = new PfsDentry
        {
            Inode = ReadU32(d, o),
            Sub   = d[o + 4],
            PLen  = pLen,
            ALen  = aLenRaw,
        };
        if (pLen > 0 && o + 8 + pLen <= d.Length)
            dentry.Name = System.Text.Encoding.ASCII.GetString(d, o + 8, pLen);
        return dentry;
    }

    /// <summary>
    /// Writes a dentry at offset <paramref name="o"/>, preserving the allocated-length
    /// field's low 12 bits at <paramref name="allocLen"/> (may be larger than the entry's
    /// own natural size when reusing a freed/oversized slot) and setting the type bits
    /// from <paramref name="mode"/>'s FIO_S_IFMT nibble.
    /// </summary>
    public static void WriteDentry(byte[] d, int o, uint inode, byte sub, string name, int allocLen, ushort mode)
    {
        byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
        WriteU32(d, o, inode);
        d[o + 4] = sub;
        d[o + 5] = (byte)nameBytes.Length;
        WriteU16(d, o + 6, (ushort)(allocLen | (mode & PfsConstants.FioSIfmt)));
        Array.Copy(nameBytes, 0, d, o + 8, nameBytes.Length);
    }

    // ── journal header (first 8 bytes of the 2-sector log area; log[] entries follow) ──

    public const int JournalLogEntrySize = 8; // {u32 sector; u16 sub; u16 logSector;}
    public const int JournalHeaderSize   = 8; // {u32 magic; u16 num; u16 checksum;}

    // ── little-endian primitives ──────────────────────────────────────────

    public static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
    public static ushort ReadU16(byte[] d, int o) =>
        (ushort)(d[o] | d[o + 1] << 8);
    public static ulong ReadU64(byte[] d, int o) =>
        ReadU32(d, o) | ((ulong)ReadU32(d, o + 4) << 32);

    public static void WriteU32(byte[] d, int o, uint v)
    {
        d[o] = (byte)v; d[o + 1] = (byte)(v >> 8); d[o + 2] = (byte)(v >> 16); d[o + 3] = (byte)(v >> 24);
    }
    public static void WriteU16(byte[] d, int o, ushort v)
    {
        d[o] = (byte)v; d[o + 1] = (byte)(v >> 8);
    }
    public static void WriteU64(byte[] d, int o, ulong v)
    {
        WriteU32(d, o, (uint)v);
        WriteU32(d, o + 4, (uint)(v >> 32));
    }
}
