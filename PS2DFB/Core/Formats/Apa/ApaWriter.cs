using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Models;

namespace PS2DFB.Core.Formats.Apa;

/// <summary>
/// Removes a partition from the APA doubly-linked list: relinks the surviving neighbours'
/// <c>next</c>/<c>prev</c> fields and recomputes their checksums. The removed partition's
/// own header and content sectors are left untouched on disk -- only the two pointers that
/// used to reference it change -- matching how <see cref="Pfs.PfsWriter"/>'s file delete
/// only frees space instead of wiping it.
///
/// A main partition's sub-partitions (their own chain nodes, flag 0x01, pointing back via
/// <c>main</c>) are removed together with it, since nothing else in the app exposes them
/// individually and an orphaned sub left in the chain would be unreachable dead weight.
///
/// No journal (unlike PFS writes): APA has none in the real format either. Every step only
/// ever makes forward <c>next</c> pointers skip further ahead over the removed set, so an
/// interrupted write can leave a node orphaned (unreachable, harmless) but can never create
/// a cycle or a torn chain.
/// </summary>
internal sealed class ApaWriter
{
    public enum DeleteStatus { Deleted, NotFound, Protected, IsSubPartition, Error }
    public sealed record DeleteResult(DeleteStatus Status, int PartitionsRemoved = 0, string? Message = null);

    private readonly IDiskReader _disk;
    private readonly IDiskWriter _writer;
    private readonly ApaReader _reader;

    public ApaWriter(IDiskReader disk, IDiskWriter writer)
    {
        _disk = disk;
        _writer = writer;
        _reader = new ApaReader(disk);
    }

    public DeleteResult DeletePartition(Ps2Partition partition)
    {
        if (partition.HeaderLba == 0 || partition.Type == ApaConstants.TypeMbr)
            return new DeleteResult(DeleteStatus.Protected, Message: "The master partition table (__mbr) can't be deleted.");
        if (partition.IsSub)
            return new DeleteResult(DeleteStatus.IsSubPartition, Message: "Sub-partitions are removed together with their main partition.");

        try
        {
            // Fresh walk right before writing -- never trust a caller-held snapshot for a
            // destructive table edit.
            List<Ps2Partition> chain = _reader.ReadPartitionTable();
            if (!chain.Any(p => p.HeaderLba == partition.HeaderLba))
                return new DeleteResult(DeleteStatus.NotFound);

            var toRemove = new HashSet<uint> { partition.HeaderLba };
            foreach (var p in chain)
                if (p.IsSub && p.MainLba == partition.HeaderLba) toRemove.Add(p.HeaderLba);

            // next/prev sit at fixed offsets 0x008/0x00C, unaffected by the PASSMAX (8 vs 32)
            // layout ambiguity that only touches fields at/after 0x040 -- safe to read directly.
            var nodes = chain.Select(p =>
            {
                var (hdr, _) = _reader.ReadHeaderRaw(p.HeaderLba);
                return (Lba: p.HeaderLba, Next: hdr.Next, Prev: hdr.Prev);
            }).ToList();

            var kept = nodes.Where(n => !toRemove.Contains(n.Lba)).ToList();

            for (int i = 0; i < kept.Count; i++)
            {
                uint newNext = i + 1 < kept.Count ? kept[i + 1].Lba : 0;
                uint newPrev = i > 0 ? kept[i - 1].Lba : 0;
                if (kept[i].Next == newNext && kept[i].Prev == newPrev) continue;
                RewriteLinks(kept[i].Lba, newNext, newPrev);
            }

            return new DeleteResult(DeleteStatus.Deleted, toRemove.Count);
        }
        catch (Exception ex)
        {
            return new DeleteResult(DeleteStatus.Error, Message: ex.Message);
        }
    }

    private void RewriteLinks(uint lba, uint newNext, uint newPrev)
    {
        var (_, raw) = _reader.ReadHeaderRaw(lba);
        byte[] sector = (byte[])raw.Clone();
        WriteU32(sector, 0x008, newNext);
        WriteU32(sector, 0x00C, newPrev);
        WriteU32(sector, 0x000, 0);
        WriteU32(sector, 0x000, Checksum(sector));
        _writer.WriteSectors(lba, sector);
    }

    /// <summary>Negated sum of every u32 word except the checksum itself (hdl-dump <c>apa_checksum</c>),
    /// so the sum of all 128 words in the header totals zero.</summary>
    private static uint Checksum(byte[] sector)
    {
        uint sum = 0;
        for (int o = 4; o < sector.Length; o += 4) sum += ReadU32(sector, o);
        return unchecked(0u - sum);
    }

    private static uint ReadU32(byte[] d, int o) => (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);

    private static void WriteU32(byte[] d, int o, uint v)
    {
        d[o] = (byte)v; d[o + 1] = (byte)(v >> 8); d[o + 2] = (byte)(v >> 16); d[o + 3] = (byte)(v >> 24);
    }
}
