using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Models;

namespace PS2DFB.Core.Formats.Pfs;

/// <summary>
/// Write-ahead metadata journal, ported from ps2sdk's <c>journal.c</c>. Every real PS2
/// PFS write goes through this so an interrupted transfer (app crash, USB unplug, PC
/// sleep) doesn't leave the filesystem in a torn state: the new content of each dirty
/// metadata block (bitmap chunk / inode / dentry zone) is logged first; only after that
/// succeeds are the real locations overwritten; the log is then cleared. If the app dies
/// between those steps, the next <see cref="PfsVolume.Mount"/> replays the log via
/// <see cref="Restore"/> and finishes the transaction — exactly the real driver's
/// crash-recovery contract.
///
/// The journal always lives in sub-partition 0 (confirmed in journal.c — every
/// <c>blockDev-&gt;transfer</c> call there hardcodes <c>sub=0</c>), at
/// <c>superblock.log</c>, sized to hold a header (1024 B: magic/num/checksum + 127
/// {sector,sub,logSector} entries) plus up to 127 logged 1024-byte blocks (2 sectors each).
/// </summary>
internal sealed class PfsJournal
{
    private const int HeaderSectors = PfsConstants.MetaSize / 512; // 2
    private const int BlockSectors  = PfsConstants.MetaSize / 512; // 2

    private readonly IDiskReader _disk;
    private readonly IDiskWriter _writer;
    private readonly Ps2Partition _partition;
    private readonly PfsMountInfo _mount;

    public PfsJournal(IDiskReader disk, IDiskWriter writer, Ps2Partition partition, PfsMountInfo mount)
    {
        _disk = disk;
        _writer = writer;
        _partition = partition;
        _mount = mount;
    }

    public readonly record struct DirtyBlock(byte Sub, uint Sector, byte[] Data); // Data.Length == PfsConstants.MetaSize

    private uint JournalBaseLba() => PfsLayout.ZoneLba(_partition, _mount.SectorScale, 0, _mount.Log.Number);

    /// <summary>
    /// Replays any pending journal left by an interrupted write (from this app or the
    /// real PS2) and clears it. Cheap (2-sector read) and safe to call on every mount,
    /// even if the caller never intends to write — required for correctness before any
    /// write, since a stale pending journal could otherwise describe blocks that no
    /// longer match what a fresh bitmap scan would consider "free".
    /// </summary>
    public void Restore()
    {
        byte[] header = _disk.ReadSectors(JournalBaseLba(), HeaderSectors);
        if (header.Length < PfsConstants.MetaSize) { Reset(); return; }

        uint magic = PfsCodec.ReadU32(header, 0);
        if (magic != PfsConstants.JournalMagic) { Reset(); return; }

        ushort num = PfsCodec.ReadU16(header, 4);
        ushort storedChecksum = PfsCodec.ReadU16(header, 6);
        if (storedChecksum != PfsCodec.JournalChecksum(header)) { Reset(); return; }
        if (num == 0) { Reset(); return; }

        for (int i = 0; i < num; i++)
        {
            int o = 8 + i * 8;
            uint sector    = PfsCodec.ReadU32(header, o);
            byte sub       = (byte)PfsCodec.ReadU16(header, o + 4);
            ushort logSect = PfsCodec.ReadU16(header, o + 6);

            byte[] content = _disk.ReadSectors(JournalBaseLba() + logSect, BlockSectors);
            uint destLba = (uint)(PfsLayout.SubpartBase(_partition, sub) + sector);
            _writer.WriteSectors(destLba, content);
        }

        Reset();
    }

    /// <summary>Writes a zeroed, magic-stamped, checksummed (empty) journal header — "nothing pending".</summary>
    public void Reset()
    {
        byte[] header = new byte[PfsConstants.MetaSize];
        PfsCodec.WriteU32(header, 0, PfsConstants.JournalMagic);
        PfsCodec.WriteU16(header, 4, 0);
        PfsCodec.WriteU16(header, 6, PfsCodec.JournalChecksum(header));
        _writer.WriteSectors(JournalBaseLba(), header);
    }

    /// <summary>
    /// Commits a batch of metadata block writes atomically: logs the new content of each
    /// block, flushes the (checksummed) log header, writes every block to its real
    /// location, then clears the log. <paramref name="blocks"/> must be 1024-byte blocks
    /// (bitmap chunks, inodes, dentry zones) — file content zones are written directly by
    /// the caller beforehand and are intentionally NOT journaled (matching the real
    /// driver: unreferenced content left over from an interrupted write is just leaked
    /// space, not corruption, since nothing points to it yet).
    /// </summary>
    public void CommitTransaction(IReadOnlyList<DirtyBlock> blocks)
    {
        if (blocks.Count == 0) return;
        if (blocks.Count > PfsConstants.MaxJournalEntries)
            throw new InvalidOperationException($"Journal transaction too large ({blocks.Count} blocks, max {PfsConstants.MaxJournalEntries}).");

        byte[] header = new byte[PfsConstants.MetaSize];
        PfsCodec.WriteU32(header, 0, PfsConstants.JournalMagic);
        PfsCodec.WriteU16(header, 4, (ushort)blocks.Count);

        for (int i = 0; i < blocks.Count; i++)
        {
            int o = 8 + i * 8;
            ushort logSector = (ushort)(2 + i * 2);
            PfsCodec.WriteU32(header, o, blocks[i].Sector);
            PfsCodec.WriteU16(header, o + 4, blocks[i].Sub);
            PfsCodec.WriteU16(header, o + 6, logSector);
        }
        PfsCodec.WriteU16(header, 6, PfsCodec.JournalChecksum(header));

        // Write-ahead order matters for crash safety: the logged block *contents* must be
        // durable on disk before the checksummed header that claims them valid is written.
        // A crash between these two writes leaves the old (still-valid-or-empty) header in
        // place, so the next Restore() correctly ignores the incomplete log instead of
        // replaying possibly-torn content.
        for (int i = 0; i < blocks.Count; i++)
        {
            ushort logSector = (ushort)(2 + i * 2);
            _writer.WriteSectors(JournalBaseLba() + logSector, blocks[i].Data);
        }

        _writer.WriteSectors(JournalBaseLba(), header);

        foreach (var b in blocks)
        {
            uint destLba = (uint)(PfsLayout.SubpartBase(_partition, b.Sub) + b.Sector);
            _writer.WriteSectors(destLba, b.Data);
        }

        Reset();
    }
}
