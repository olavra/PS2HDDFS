using PS2DFB.Core.DiskAccess;

namespace PS2DFB.Core.Formats.Mbr;

/// <summary>One primary MBR partition-table entry (16 bytes at 0x1BE + i*16).</summary>
public readonly record struct MbrEntry(int Index, byte Type, uint StartLba, uint SectorCount)
{
    public bool IsEmpty => Type == 0 && StartLba == 0 && SectorCount == 0;
}

/// <summary>
/// Reads the classic DOS/MBR partition table at LBA 0. On an APA-Jail disk (PSBBN
/// Definitive Project) the very first sector is BOTH a valid APA header (magic at
/// 0x04) AND a valid MBR (partition table at 0x1BE, signature 0x55AA at 0x1FE), so
/// the PS2 sees APA while the PC sees the exFAT partition described here.
///
/// This only exposes the raw table; whether an entry actually holds an exFAT volume
/// is decided by <c>ExfatVolume.Mount</c> (which checks the "EXFAT" boot signature),
/// so protective/hidden entries (type 0x17 with an empty VBR) are ignored downstream.
/// </summary>
public sealed class MbrReader
{
    private const int MbrSignatureOffset = 0x1FE;
    private const int PartitionTableOffset = 0x1BE;
    private const ushort MbrSignature = 0xAA55;

    private readonly IDiskReader _disk;

    public MbrReader(IDiskReader disk) => _disk = disk;

    /// <summary>
    /// Returns the up-to-4 primary partition entries, or an empty list if LBA 0 has
    /// no valid MBR signature.
    /// </summary>
    public List<MbrEntry> ReadPartitions()
    {
        var result = new List<MbrEntry>();

        byte[] sector = _disk.ReadSectors(0, 1);
        if (sector.Length < 512 || ReadU16(sector, MbrSignatureOffset) != MbrSignature)
            return result;

        for (int i = 0; i < 4; i++)
        {
            int o = PartitionTableOffset + i * 16;
            byte type   = sector[o + 4];
            uint start  = ReadU32(sector, o + 8);
            uint count  = ReadU32(sector, o + 12);
            var entry = new MbrEntry(i, type, start, count);
            if (!entry.IsEmpty) result.Add(entry);
        }

        return result;
    }

    private static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
    private static ushort ReadU16(byte[] d, int o) =>
        (ushort)(d[o] | d[o + 1] << 8);
}
