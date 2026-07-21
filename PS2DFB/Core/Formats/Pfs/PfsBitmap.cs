using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Models;

namespace PS2DFB.Core.Formats.Pfs;

/// <summary>
/// Free-zone bitmap allocator, ported from ps2sdk's <c>bitmap.c</c>. One bit per zone;
/// 1 = allocated, 0 = free. Bits are packed into 1024-byte ("chunk") blocks of
/// <see cref="PfsConstants.BitsPerBitmapChunk"/> (8192) bits each.
///
/// Address derivation (cross-checked against the existing, working read path in
/// <see cref="PfsVolume"/>): a bitmap chunk's absolute sector is
/// <c>SubpartBase(sub) + ((chunk + (1&lt;&lt;inode_scale) + [0x2000&gt;&gt;pfsBlockSize if sub==0]) &lt;&lt; pfsBlockSize)</c>.
/// Substituting <c>inode_scale + pfsBlockSize == sector_scale</c> (both equal
/// <c>log2(zone_size/512)</c>) reduces the inode-address case
/// (<c>zone &lt;&lt; inode_scale &lt;&lt; pfsBlockSize</c>) to <c>zone &lt;&lt; sector_scale</c> — exactly
/// <see cref="PfsVolume"/>'s existing <c>ZoneLba</c> formula — confirming the shift math here.
///
/// Allocation/free do NOT write to disk directly: every touched chunk is staged in
/// <see cref="Dirty"/> (keyed by sub-partition + sector offset *within* that sub-partition,
/// matching <see cref="PfsJournal.DirtyBlock"/>) so the caller can commit bitmap changes in
/// the same journalled transaction as the inode/dentry writes they belong to, and can
/// discard everything (just drop the dictionary) to roll back a failed multi-step upload
/// without ever having touched the real disk.
/// </summary>
internal sealed class PfsBitmap
{
    private readonly IDiskReader _disk;
    private readonly Ps2Partition _partition;
    private readonly PfsMountInfo _mount;

    /// <summary>Chunks modified so far, keyed by (sub, sector-offset-within-subpart). Not yet written to disk.</summary>
    public Dictionary<(byte Sub, uint Sector), byte[]> Dirty { get; } = new();

    public PfsBitmap(IDiskReader disk, Ps2Partition partition, PfsMountInfo mount)
    {
        _disk = disk;
        _partition = partition;
        _mount = mount;
    }

    private struct Info
    {
        public uint Chunk, Index, Bit, PartitionChunks, PartitionRemainder;
    }

    private Info SetupInfo(byte sub, uint zoneNumber)
    {
        uint sizeZones = PfsLayout.SubpartSizeSectors(_partition, sub) >> _mount.SectorScale;
        return new Info
        {
            Chunk               = zoneNumber / PfsConstants.BitsPerBitmapChunk,
            Bit                 = zoneNumber & 31,
            Index               = (zoneNumber % PfsConstants.BitsPerBitmapChunk) / 32,
            PartitionChunks     = sizeZones / PfsConstants.BitsPerBitmapChunk,
            PartitionRemainder  = sizeZones % PfsConstants.BitsPerBitmapChunk,
        };
    }

    /// <summary>Sector offset of a bitmap chunk, relative to its sub-partition's own base (matches <see cref="PfsJournal.DirtyBlock"/>'s addressing).</summary>
    private uint ChunkRelativeSector(byte sub, uint chunk)
    {
        uint blockUnits = chunk + (1u << _mount.InodeScale);
        if (sub == 0) blockUnits += 0x2000u >> PfsConstants.PfsBlockSize;
        return blockUnits << PfsConstants.PfsBlockSize;
    }

    private byte[] ReadChunk(byte sub, uint chunk)
    {
        uint relSector = ChunkRelativeSector(sub, chunk);
        if (Dirty.TryGetValue((sub, relSector), out var cached)) return (byte[])cached.Clone();

        uint absoluteLba = (uint)(PfsLayout.SubpartBase(_partition, sub) + relSector);
        return _disk.ReadSectors(absoluteLba, PfsConstants.MetaSize / 512);
    }

    private void StageChunk(byte sub, uint chunk, byte[] data) =>
        Dirty[(sub, ChunkRelativeSector(sub, chunk))] = data;

    /// <summary>
    /// Scans sub-partition <paramref name="sub"/> starting at zone 0 for the first
    /// contiguous free run, up to <paramref name="maxCount"/> zones long. Returns a run of
    /// at least 1 zone, or null if the sub-partition is completely full.
    /// Does not mark anything used — call <see cref="Allocate"/> with the result.
    /// </summary>
    public PfsBlockInfo? FindFreeRun(byte sub, uint maxCount)
    {
        var info = SetupInfo(sub, 0);
        uint startChunk = 0, startIndex = 0, startBit = 0, count = 0;
        bool haveStart = false;

        for (uint chunk = 0; ChunkInRange(info, chunk); chunk++)
        {
            byte[] data = ReadChunk(sub, chunk);
            uint wordsInChunk = PfsConstants.MetaSize / 4;
            uint bitsInChunk  = chunk == info.PartitionChunks ? info.PartitionRemainder : PfsConstants.BitsPerBitmapChunk;

            for (uint wi = 0; wi < wordsInChunk; wi++)
            {
                uint word = PfsCodec.ReadU32(data, (int)wi * 4);
                for (int b = 0; b < 32; b++)
                {
                    uint bitIndex = wi * 32 + (uint)b;
                    if (bitIndex >= bitsInChunk) goto doneChunk;

                    bool used = (word & (1u << b)) != 0;
                    if (!used)
                    {
                        if (!haveStart)
                        {
                            haveStart = true;
                            startChunk = chunk; startIndex = wi; startBit = (uint)b;
                        }
                        count++;
                        if (count == maxCount) goto found;
                    }
                    else
                    {
                        haveStart = false;
                        count = 0;
                    }
                }
            }
            doneChunk: ;
        }

        found:
        if (count == 0) return null;
        uint startZone = startChunk * PfsConstants.BitsPerBitmapChunk + startIndex * 32 + startBit;
        return new PfsBlockInfo { Number = startZone, Subpart = sub, Count = (ushort)count };
    }

    private static bool ChunkInRange(Info info, uint chunk) =>
        (info.PartitionRemainder == 0 && chunk < info.PartitionChunks) ||
        (info.PartitionRemainder != 0 && chunk < info.PartitionChunks + 1);

    /// <summary>Marks a previously-found run as allocated (bit=1), staged in <see cref="Dirty"/>.</summary>
    public void Allocate(PfsBlockInfo run) => SetRange(run, used: true);

    /// <summary>Marks a run as free (bit=0), staged in <see cref="Dirty"/> — used to roll back a partially-completed upload before anything is committed.</summary>
    public void Free(PfsBlockInfo run) => SetRange(run, used: false);

    private void SetRange(PfsBlockInfo run, bool used)
    {
        var info = SetupInfo((byte)run.Subpart, run.Number);
        uint remaining = run.Count;
        uint chunk = info.Chunk, index = info.Index, bit = info.Bit;

        while (remaining > 0)
        {
            byte[] data = ReadChunk((byte)run.Subpart, chunk);

            for (; index < PfsConstants.MetaSize / 4 && remaining > 0; index++, bit = 0)
            {
                uint word = PfsCodec.ReadU32(data, (int)index * 4);
                for (; bit < 32 && remaining > 0; bit++, remaining--)
                {
                    if (used) word |= 1u << (int)bit;
                    else      word &= ~(1u << (int)bit);
                }
                PfsCodec.WriteU32(data, (int)index * 4, word);
            }

            StageChunk((byte)run.Subpart, chunk, data);

            index = 0;
            chunk++;
        }
    }

    /// <summary>
    /// Allocates <paramref name="needed"/> zones total, preferring <paramref name="preferredSub"/>
    /// first and then the other sub-partitions, as one or more contiguous fragments (first-fit).
    /// Mirrors <c>pfsBitmapSearchFreeZone</c>'s subpart fallback, simplified: no load-balancing
    /// heuristic, just "try preferred, then everything else". Returns null (after freeing
    /// anything it already staged) if <paramref name="needed"/> can't be satisfied within
    /// <paramref name="maxFragments"/> runs — the inline data[] slot budget enforced by the caller.
    /// </summary>
    public List<PfsBlockInfo>? SearchFreeZones(byte preferredSub, uint needed, int maxFragments)
    {
        if (needed == 0) return new List<PfsBlockInfo>();

        var fragments = new List<PfsBlockInfo>();
        var subs = new List<byte> { preferredSub };
        for (byte s = 0; s <= _mount.NumSubs; s++)
            if (s != preferredSub) subs.Add(s);

        uint remaining = needed;
        foreach (byte sub in subs)
        {
            while (remaining > 0 && fragments.Count < maxFragments)
            {
                var run = FindFreeRun(sub, remaining);
                if (run is null) break;
                Allocate(run.Value);
                fragments.Add(run.Value);
                remaining -= run.Value.Count;
            }
            if (remaining == 0) break;
        }

        if (remaining > 0)
        {
            foreach (var f in fragments) Free(f);
            return null;
        }
        return fragments;
    }
}
