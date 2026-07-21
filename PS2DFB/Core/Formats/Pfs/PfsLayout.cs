using PS2DFB.Core.Models;

namespace PS2DFB.Core.Formats.Pfs;

/// <summary>
/// Shared zone/sector address math for the write path (bitmap, journal, writer). Mirrors
/// the read-only helpers in <see cref="PfsVolume"/> (kept separate/duplicated rather than
/// shared, so the existing, working read path is not touched by this change).
/// </summary>
internal static class PfsLayout
{
    public static long SubpartBase(Ps2Partition partition, byte sub)
    {
        if (sub == 0) return partition.StartLba;
        int idx = sub - 1;
        return idx < partition.SubEntries.Count
            ? partition.SubEntries[idx].StartLba
            : partition.StartLba;
    }

    /// <summary>Sector count of the given sub-partition (0 = main), as the real driver's blockDev->getSize would report.</summary>
    public static uint SubpartSizeSectors(Ps2Partition partition, byte sub)
    {
        if (sub == 0) return partition.LengthSectors;
        int idx = sub - 1;
        return idx < partition.SubEntries.Count
            ? partition.SubEntries[idx].LengthSectors
            : 0;
    }

    public static uint ZoneLba(Ps2Partition partition, int sectorScale, byte sub, uint zoneNumber) =>
        (uint)(SubpartBase(partition, sub) + ((long)zoneNumber << sectorScale));

    /// <summary>
    /// Zone number (at the mount's zone granularity) of the bitmap chunk covering zone
    /// <paramref name="zoneNumber"/> within sub-partition <paramref name="sub"/>. Ported
    /// from bitmap.c: <c>sector = (1&lt;&lt;inode_scale) + chunk [+ (0x2000&gt;&gt;pfsBlockSize) if sub==0]</c>.
    /// The 0x2000 (8192) constant is PFS_SUPER_SECTOR — the main partition's bitmap sits
    /// right before the fixed superblock sector.
    /// </summary>
    public static uint BitmapChunkZone(PfsMountInfo mount, byte sub, uint chunk)
    {
        uint zone = (1u << mount.InodeScale) + chunk;
        if (sub == 0)
            zone += 0x2000u >> PfsConstants.PfsBlockSize;
        return zone;
    }
}
