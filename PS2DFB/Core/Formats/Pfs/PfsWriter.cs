using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Models;

namespace PS2DFB.Core.Formats.Pfs;

/// <summary>
/// Creates, deletes and renames files inside a mounted PFS directory. Bounded,
/// safety-first scope (see docs/ARCHITECTURE.md): files only — no folder create/delete/
/// rename — and no PFS "indirect segment" (SEGI) chaining, so an operation that would need
/// more than the 114 inline <c>data[]</c> slots (extreme fragmentation, or a directory
/// already full of entries, or a file that itself uses indirect segments) is rejected
/// rather than risking a subtly-wrong implementation of a part of the format this app
/// doesn't otherwise touch.
///
/// All metadata writes (bitmap chunks, inodes, the touched dentry block(s), the parent
/// directory's inode if it grew or shrank) are staged in a <see cref="PfsBitmap"/> and
/// committed as a single <see cref="PfsJournal"/> transaction, so an interrupted operation
/// can't corrupt the filesystem — the journal either finishes the job on next mount or the
/// whole metadata change never happened. Only a new file's raw content zones are written
/// directly (outside the journal), matching the real driver: unreferenced content left
/// over from an interrupted write is just leaked space, never corruption, since nothing
/// points to it until the (journalled) inode write commits. Deleted content is likewise
/// left in place on disk — only the bitmap/dentry are updated — matching how every real
/// filesystem "delete" works (space becomes reusable, bytes aren't wiped).
/// </summary>
internal sealed class PfsWriter
{
    public enum UploadStatus { Created, AlreadyExists, TooFragmented, DirectoryFull, NotADirectory, Error }
    public sealed record UploadResult(UploadStatus Status, string? Message = null);

    public enum DeleteStatus { Deleted, NotFound, NotAFile, TooFragmented, Error }
    public sealed record DeleteResult(DeleteStatus Status, string? Message = null);

    public enum RenameStatus { Renamed, NotFound, NotAFile, AlreadyExists, TooFragmented, DirectoryFull, Error }
    public sealed record RenameResult(RenameStatus Status, string? Message = null);

    private sealed class DirectoryFullException : Exception { }
    private sealed class TooFragmentedException : Exception { }

    private readonly IDiskReader _disk;
    private readonly IDiskWriter _out;
    private readonly Ps2Partition _partition;
    private readonly PfsMountInfo _mount;
    private readonly long _zoneSize;

    public PfsWriter(IDiskReader disk, IDiskWriter writer, Ps2Partition partition, PfsMountInfo mount)
    {
        _disk = disk;
        _out = writer;
        _partition = partition;
        _mount = mount;
        _zoneSize = mount.ZoneSize;
    }

    public UploadResult TryCreateFile(byte parentSub, uint parentInodeZone, string name, byte[] data)
    {
        try
        {
            byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
            if (nameBytes.Length == 0 || nameBytes.Length > 255)
                return new UploadResult(UploadStatus.Error, "Invalid file name.");

            byte[] parentBytes = _disk.ReadSectors(
                PfsLayout.ZoneLba(_partition, _mount.SectorScale, parentSub, parentInodeZone),
                PfsConstants.MetaSize / 512);
            if (parentBytes.Length < PfsConstants.MetaSize || PfsCodec.ReadU32(parentBytes, 4) != PfsConstants.SegdMagic)
                return new UploadResult(UploadStatus.Error, "Parent directory inode is not valid.");

            var parent = PfsCodec.DecodeInode(parentBytes);
            if ((parent.Mode & PfsConstants.FioSIfmt) != PfsConstants.FioSIfdir)
                return new UploadResult(UploadStatus.NotADirectory);

            var bitmap = new PfsBitmap(_disk, _partition, _mount);

            var scan = ScanDirectory(parent, nameBytes, bitmap);
            if (scan.Exists) return new UploadResult(UploadStatus.AlreadyExists);

            // 1) content zones — allocated + written directly, not journaled.
            int zonesNeeded = (int)((data.LongLength + _zoneSize - 1) / _zoneSize);
            List<PfsBlockInfo> contentRuns;
            if (zonesNeeded > 0)
            {
                var found = bitmap.SearchFreeZones(parentSub, (uint)zonesNeeded, PfsConstants.InodeMaxBlocks - 1);
                if (found is null) return new UploadResult(UploadStatus.TooFragmented, "Not enough free space (or too fragmented) for the file's content.");
                contentRuns = found;
            }
            else
            {
                contentRuns = new List<PfsBlockInfo>();
            }

            // 2) the new file's own inode zone.
            var inodeRun = bitmap.SearchFreeZones(parentSub, 1, 1);
            if (inodeRun is null)
            {
                RollbackContentAllocation(bitmap, contentRuns);
                return new UploadResult(UploadStatus.TooFragmented, "No free zone for the file's inode.");
            }
            PfsBlockInfo inodeZone = inodeRun[0];

            try
            {
                // 3) write the actual content bytes now (unjournaled, see class remarks).
                WriteContent(contentRuns, data);

                // 4) build + stage the new file's inode.
                var now = PfsCodec.EncodeDateTime(DateTime.Now);
                var newInode = new PfsInode
                {
                    Magic         = PfsConstants.SegdMagic,
                    InodeBlock    = inodeZone,
                    LastSegment   = inodeZone,
                    Mode          = PfsConstants.NewFileMode,
                    Attr          = PfsConstants.NewFileAttr,
                    Uid           = PfsConstants.PfsUid,
                    Gid           = PfsConstants.PfsGid,
                    Atime         = now,
                    Ctime         = now,
                    Mtime         = now,
                    Size          = (ulong)data.LongLength,
                    NumberSegdesc = 1,
                    Subpart       = inodeZone.Subpart,
                };
                newInode.Data[0] = inodeZone;
                for (int i = 0; i < contentRuns.Count; i++) newInode.Data[1 + i] = contentRuns[i];
                newInode.NumberData   = (uint)(1 + contentRuns.Count);
                uint totalContentZones = 0;
                foreach (var r in contentRuns) totalContentZones += r.Count;
                newInode.NumberBlocks = 1 + totalContentZones;

                StageMeta(bitmap, (byte)inodeZone.Subpart, InodeRelativeSector(inodeZone.Number), PfsCodec.EncodeInode(newInode));

                // 5) insert the dentry (reuse a gap, or grow the directory by one sector).
                InsertDentry(parent, scan, nameBytes, inodeZone, bitmap);

                // Parent directory changed (Size/NumberData/NumberBlocks) only when it grew;
                // ScanDirectory + InsertDentry mutate `parent` in place, so re-stage it whenever
                // its on-disk representation would differ from what we started with.
                if (!scan.HasGap)
                {
                    StageMeta(bitmap, parentSub, InodeRelativeSector(parentInodeZone), PfsCodec.EncodeInode(parent));
                }

                // 6) commit everything (bitmap chunks + new inode + dentry block [+ parent inode]) as one journalled transaction.
                CommitBitmap(bitmap);

                return new UploadResult(UploadStatus.Created);
            }
            catch (DirectoryFullException)
            {
                RollbackContentAllocation(bitmap, contentRuns);
                bitmap.Free(inodeZone);
                return new UploadResult(UploadStatus.DirectoryFull, "The target directory is too fragmented to grow further (114 block slots used).");
            }
            catch (TooFragmentedException)
            {
                RollbackContentAllocation(bitmap, contentRuns);
                bitmap.Free(inodeZone);
                return new UploadResult(UploadStatus.TooFragmented, "No free zone available to grow the directory.");
            }
        }
        catch (Exception ex)
        {
            return new UploadResult(UploadStatus.Error, ex.Message);
        }
    }

    /// <summary>
    /// Deletes a file (not a folder) from a directory: frees all its zones (own inode +
    /// content) in the bitmap and removes its dentry — ported from <c>pfsInodeRemove</c> /
    /// <c>pfsBitmapFreeInodeBlocks</c> / <c>pfsDirRemoveEntry</c>. The freed bytes are left
    /// on disk untouched (only the bitmap/dentry change), matching the real driver.
    /// </summary>
    public DeleteResult TryDeleteFile(byte parentSub, uint parentInodeZone, string name)
    {
        try
        {
            byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes(name);

            byte[] parentBytes = _disk.ReadSectors(
                PfsLayout.ZoneLba(_partition, _mount.SectorScale, parentSub, parentInodeZone),
                PfsConstants.MetaSize / 512);
            if (parentBytes.Length < PfsConstants.MetaSize || PfsCodec.ReadU32(parentBytes, 4) != PfsConstants.SegdMagic)
                return new DeleteResult(DeleteStatus.Error, "Parent directory inode is not valid.");
            var parent = PfsCodec.DecodeInode(parentBytes);

            var bitmap = new PfsBitmap(_disk, _partition, _mount);

            var found = FindEntry(parent, nameBytes, bitmap);
            if (found is null) return new DeleteResult(DeleteStatus.NotFound);
            if (found.IsDirectory) return new DeleteResult(DeleteStatus.NotAFile, "Only files can be deleted (folders are not supported).");

            byte[] fileInodeBytes = _disk.ReadSectors(
                PfsLayout.ZoneLba(_partition, _mount.SectorScale, found.TargetSub, found.TargetInode),
                PfsConstants.MetaSize / 512);
            if (fileInodeBytes.Length < PfsConstants.MetaSize || PfsCodec.ReadU32(fileInodeBytes, 4) != PfsConstants.SegdMagic)
                return new DeleteResult(DeleteStatus.Error, "File inode is not valid.");
            var fileInode = PfsCodec.DecodeInode(fileInodeBytes);
            if (fileInode.NumberSegdesc != 1)
                return new DeleteResult(DeleteStatus.TooFragmented, "File uses indirect segments — not supported by this app.");

            // Free every zone the file owns (its own inode zone, data[0], plus its content runs).
            int usedSlots = (int)fileInode.NumberData;
            for (int i = 0; i < usedSlots; i++)
            {
                var bi = fileInode.Data[i];
                if (bi.Count > 0) bitmap.Free(bi);
            }

            bool dirShrunk = RemoveEntryFromDentry(parent, found, bitmap);
            if (dirShrunk)
                StageMeta(bitmap, parentSub, InodeRelativeSector(parentInodeZone), PfsCodec.EncodeInode(parent));

            CommitBitmap(bitmap);
            return new DeleteResult(DeleteStatus.Deleted);
        }
        catch (Exception ex)
        {
            return new DeleteResult(DeleteStatus.Error, ex.Message);
        }
    }

    /// <summary>
    /// Renames a file (not a folder) in place: removes its old dentry and inserts a new
    /// one with the new name pointing at the *same* inode — the file's own content/inode
    /// is never touched. Ported from the same <c>pfsDirRemoveEntry</c> / <c>pfsDirAddEntry</c>
    /// pair the create/delete paths use.
    /// </summary>
    public RenameResult TryRenameFile(byte parentSub, uint parentInodeZone, string oldName, string newName)
    {
        try
        {
            if (oldName == newName) return new RenameResult(RenameStatus.Renamed);

            byte[] newNameBytes = System.Text.Encoding.ASCII.GetBytes(newName);
            if (newNameBytes.Length == 0 || newNameBytes.Length > 255)
                return new RenameResult(RenameStatus.Error, "Invalid file name.");

            byte[] parentBytes = _disk.ReadSectors(
                PfsLayout.ZoneLba(_partition, _mount.SectorScale, parentSub, parentInodeZone),
                PfsConstants.MetaSize / 512);
            if (parentBytes.Length < PfsConstants.MetaSize || PfsCodec.ReadU32(parentBytes, 4) != PfsConstants.SegdMagic)
                return new RenameResult(RenameStatus.Error, "Parent directory inode is not valid.");
            var parent = PfsCodec.DecodeInode(parentBytes);

            var bitmap = new PfsBitmap(_disk, _partition, _mount);

            var found = FindEntry(parent, System.Text.Encoding.ASCII.GetBytes(oldName), bitmap);
            if (found is null) return new RenameResult(RenameStatus.NotFound);
            if (found.IsDirectory) return new RenameResult(RenameStatus.NotAFile, "Only files can be renamed (folders are not supported).");

            var targetInode = new PfsBlockInfo { Number = found.TargetInode, Subpart = found.TargetSub, Count = 1 };

            bool dirShrunk = RemoveEntryFromDentry(parent, found, bitmap);

            // Re-scan for the new name AFTER removing the old entry (via the same bitmap,
            // so the scan sees the just-freed/merged space) — both so a name collision check
            // is accurate and so the freed slot can be reused instead of needlessly growing
            // the directory.
            var scanForNew = ScanDirectory(parent, newNameBytes, bitmap);
            if (scanForNew.Exists) return new RenameResult(RenameStatus.AlreadyExists);

            try
            {
                InsertDentry(parent, scanForNew, newNameBytes, targetInode, bitmap);

                if (dirShrunk || !scanForNew.HasGap)
                    StageMeta(bitmap, parentSub, InodeRelativeSector(parentInodeZone), PfsCodec.EncodeInode(parent));

                CommitBitmap(bitmap);
                return new RenameResult(RenameStatus.Renamed);
            }
            catch (DirectoryFullException)
            {
                return new RenameResult(RenameStatus.DirectoryFull, "The target directory is too fragmented to grow further (114 block slots used).");
            }
            catch (TooFragmentedException)
            {
                return new RenameResult(RenameStatus.TooFragmented, "No free zone available to grow the directory.");
            }
        }
        catch (Exception ex)
        {
            return new RenameResult(RenameStatus.Error, ex.Message);
        }
    }

    private void CommitBitmap(PfsBitmap bitmap)
    {
        var journal = new PfsJournal(_disk, _out, _partition, _mount);
        var blocks = new List<PfsJournal.DirtyBlock>(bitmap.Dirty.Count);
        foreach (var kv in bitmap.Dirty)
            blocks.Add(new PfsJournal.DirtyBlock(kv.Key.Sub, kv.Key.Sector, kv.Value));
        journal.CommitTransaction(blocks);
    }

    private static void RollbackContentAllocation(PfsBitmap bitmap, List<PfsBlockInfo> runs)
    {
        foreach (var r in runs) bitmap.Free(r);
    }

    private void WriteContent(List<PfsBlockInfo> fragments, byte[] data)
    {
        long offset = 0;
        foreach (var frag in fragments)
        {
            long runBytes = (long)frag.Count * _zoneSize;
            byte[] buffer = new byte[runBytes]; // zero-padded tail is fine — bounded by inode.Size on read
            long toCopy = Math.Max(0, Math.Min(runBytes, data.LongLength - offset));
            if (toCopy > 0) Array.Copy(data, offset, buffer, 0, (int)toCopy);
            uint lba = PfsLayout.ZoneLba(_partition, _mount.SectorScale, (byte)frag.Subpart, frag.Number);
            _out.WriteSectors(lba, buffer);
            offset += runBytes;
        }
    }

    private uint InodeRelativeSector(uint zoneNumber) => zoneNumber << _mount.SectorScale;

    private uint DirRelativeSector(uint zoneNumber, int offsetInZoneBytes) =>
        (zoneNumber << _mount.SectorScale) + (uint)(offsetInZoneBytes / 512);

    private byte[] ReadMeta(PfsBitmap bitmap, byte sub, uint relSector)
    {
        if (bitmap.Dirty.TryGetValue((sub, relSector), out var cached)) return (byte[])cached.Clone();
        uint absLba = (uint)(PfsLayout.SubpartBase(_partition, sub) + relSector);
        return _disk.ReadSectors(absLba, PfsConstants.MetaSize / 512);
    }

    private static void StageMeta(PfsBitmap bitmap, byte sub, uint relSector, byte[] data) =>
        bitmap.Dirty[(sub, relSector)] = data;

    /// <summary>Maps a byte position within a directory's (or file's) data[] zone list to (sub, zone, offsetInZone).</summary>
    private static (byte Sub, uint Zone, int OffsetInZone) ResolvePos(PfsInode inode, long pos, long zoneSize)
    {
        long walked = 0;
        int numberData = (int)inode.NumberData;
        for (int i = 1; i < numberData; i++)
        {
            var bi = inode.Data[i];
            long runBytes = (long)bi.Count * zoneSize;
            if (pos < walked + runBytes)
            {
                long offsetInRun = pos - walked;
                uint zoneOffset = (uint)(offsetInRun / zoneSize);
                int offsetInZone = (int)(offsetInRun % zoneSize);
                return ((byte)bi.Subpart, bi.Number + zoneOffset, offsetInZone);
            }
            walked += runBytes;
        }
        throw new InvalidOperationException("Directory position out of range.");
    }

    private sealed class DentryScan
    {
        public bool Exists;
        public bool HasGap;
        public byte   GapSub;
        public uint   GapZone;
        public int    GapOffsetInZone;   // start of the 1024-byte block containing the gap, within its zone
        public int    GapEntryOffset;    // offset of the gap entry within that 1024-byte block (0..1023)
        public int    GapEntryAllocLen;  // its current aLen (low 12 bits)
        public ushort GapEntryModeBits;  // its current aLen high nibble (FIO_S_IFMT), preserved when shrinking
        public bool   GapEntryUsed;      // Inode != 0
        public int    GapEntryNaturalSize;
    }

    /// <summary>
    /// Walks every currently-valid 512-byte dentry sector of <paramref name="dir"/> once,
    /// checking for a name collision and, simultaneously, the first slot with enough slack
    /// to hold the new entry — ported from <c>pfsGetDentry</c> (options 0 and 1 combined).
    /// </summary>
    private DentryScan ScanDirectory(PfsInode dir, byte[] newNameBytes, PfsBitmap bitmap)
    {
        var result = new DentryScan();
        int newLen = PfsCodec.DentryAllocLength(newNameBytes.Length);
        long pos = 0;

        while (pos < (long)dir.Size)
        {
            long blockStart = (pos / 1024) * 1024;
            var (sub, zone, offsetInZone) = ResolvePos(dir, blockStart, _zoneSize);
            uint relSector = DirRelativeSector(zone, offsetInZone);
            byte[] block = ReadMeta(bitmap, sub, relSector);

            int sectorHalf = (int)(pos - blockStart); // 0 or 512
            int o = sectorHalf;
            int sectorEnd = sectorHalf + 512;

            while (o < sectorEnd)
            {
                uint entryInode  = PfsCodec.ReadU32(block, o);
                byte pLen        = block[o + 5];
                ushort aLenRaw   = PfsCodec.ReadU16(block, o + 6);
                int allocLen     = aLenRaw & 0xFFF;
                if (allocLen < 8) break; // shouldn't happen given the format's invariants

                if (entryInode != 0 && pLen == newNameBytes.Length && o + 8 + pLen <= block.Length)
                {
                    bool same = true;
                    for (int k = 0; k < pLen; k++)
                        if (block[o + 8 + k] != newNameBytes[k]) { same = false; break; }
                    if (same) { result.Exists = true; return result; }
                }

                if (!result.HasGap)
                {
                    int naturalSize = PfsCodec.DentryAllocLength(pLen);
                    int available = entryInode != 0 ? allocLen - naturalSize : allocLen;
                    if (available >= newLen)
                    {
                        result.HasGap = true;
                        result.GapSub = sub;
                        result.GapZone = zone;
                        result.GapOffsetInZone = offsetInZone;
                        result.GapEntryOffset = o;
                        result.GapEntryAllocLen = allocLen;
                        result.GapEntryModeBits = (ushort)(aLenRaw & 0xF000);
                        result.GapEntryUsed = entryInode != 0;
                        result.GapEntryNaturalSize = naturalSize;
                    }
                }

                o += allocLen;
            }

            pos += 512;
        }

        return result;
    }

    /// <summary>
    /// Inserts the new dentry: reuses the gap found by <see cref="ScanDirectory"/> if any,
    /// otherwise grows the directory by exactly one 512-byte sector (allocating a new zone
    /// via the bitmap only once the directory's already-reserved capacity is exhausted) —
    /// ported from <c>pfsDirAddEntry</c>. Mutates <paramref name="dir"/> in place when it grows.
    /// </summary>
    private void InsertDentry(PfsInode dir, DentryScan scan, byte[] nameBytes, PfsBlockInfo newFileInode, PfsBitmap bitmap)
    {
        string name = System.Text.Encoding.ASCII.GetString(nameBytes);

        if (scan.HasGap)
        {
            uint relSector = DirRelativeSector(scan.GapZone, scan.GapOffsetInZone);
            byte[] block = ReadMeta(bitmap, scan.GapSub, relSector);

            int newEntryOffset;
            int newEntryAlloc;

            if (scan.GapEntryUsed)
            {
                // Shrink the existing entry to its natural size; the new entry takes the remainder.
                PfsCodec.WriteU16(block, scan.GapEntryOffset + 6, (ushort)(scan.GapEntryNaturalSize | scan.GapEntryModeBits));
                newEntryOffset = scan.GapEntryOffset + scan.GapEntryNaturalSize;
                newEntryAlloc  = scan.GapEntryAllocLen - scan.GapEntryNaturalSize;
            }
            else
            {
                // Fully-free slot: the new entry takes the whole thing (matches pfsDirAddEntry: pLen==0 → no shrink).
                newEntryOffset = scan.GapEntryOffset;
                newEntryAlloc  = scan.GapEntryAllocLen;
            }

            PfsCodec.WriteDentry(block, newEntryOffset, newFileInode.Number, (byte)newFileInode.Subpart,
                name, newEntryAlloc, PfsConstants.NewFileMode);

            StageMeta(bitmap, scan.GapSub, relSector, block);
            return;
        }

        // No gap anywhere in the directory's current content: grow by one 512-byte sector.
        long capacityBytes = (long)(dir.NumberBlocks - dir.NumberSegdesc) * _zoneSize;
        long newPos = (long)dir.Size;

        if (newPos + 512 > capacityBytes)
        {
            if (dir.NumberData >= PfsConstants.InodeMaxBlocks)
                throw new DirectoryFullException();

            var run = bitmap.SearchFreeZones((byte)dir.Data[dir.NumberData - 1].Subpart, 1, 1);
            if (run is null) throw new TooFragmentedException();

            dir.Data[dir.NumberData] = run[0];
            dir.NumberData += 1;
            dir.NumberBlocks += run[0].Count;
        }

        // Meta blocks (bitmap/inode/dentry chunks alike) are always read/written as
        // 1024-byte units aligned to a 1024-byte boundary — resolve the *aligned* block
        // start, not the raw (possibly mid-block) newPos, or the write lands at the wrong
        // offset within a block that itself starts at the wrong zone offset.
        long blockStart = (newPos / 1024) * 1024;
        var (sub, zone, offsetInZone) = ResolvePos(dir, blockStart, _zoneSize);
        uint newRelSector = DirRelativeSector(zone, offsetInZone);
        byte[] newBlock = ReadMeta(bitmap, sub, newRelSector);
        int blockOffset = (int)(newPos - blockStart);

        PfsCodec.WriteDentry(newBlock, blockOffset, newFileInode.Number, (byte)newFileInode.Subpart,
            name, 512, PfsConstants.NewFileMode);

        StageMeta(bitmap, sub, newRelSector, newBlock);
        dir.Size += 512;
    }

    private sealed class FoundEntry
    {
        public byte   Sub;             // subpart of the 1024-byte block this entry lives in (I/O address)
        public uint   Zone;
        public int    OffsetInZone;    // start of that 1024-byte block within its zone
        public int    SectorHalf;      // 0 or 512 — which half of the block this entry's 512-byte sector is
        public int    EntryOffset;     // offset of the entry within the 1024-byte block
        public int    PrevEntryOffset; // offset of the previous entry in the *same 512-byte sector*, or -1
        public int    ALen;            // current aLen (low 12 bits)
        public uint   TargetInode;     // dentry.Inode — the target's own zone number
        public byte   TargetSub;       // dentry.Sub — the target's own subpart
        public bool   IsDirectory;
        public long   Pos;             // absolute byte offset of this entry within the directory's content
    }

    /// <summary>
    /// Finds a named entry (file or directory) and everything needed to remove it —
    /// ported from the option-0 (exact match) half of <c>pfsGetDentry</c>, plus the
    /// same-512-byte-sector predecessor tracking <c>pfsDirRemoveEntry</c> needs.
    /// </summary>
    private FoundEntry? FindEntry(PfsInode dir, byte[] nameBytes, PfsBitmap bitmap)
    {
        long pos = 0;

        while (pos < (long)dir.Size)
        {
            long blockStart = (pos / 1024) * 1024;
            var (sub, zone, offsetInZone) = ResolvePos(dir, blockStart, _zoneSize);
            uint relSector = DirRelativeSector(zone, offsetInZone);
            byte[] block = ReadMeta(bitmap, sub, relSector);

            int sectorHalf = (int)(pos - blockStart);
            int o = sectorHalf;
            int sectorEnd = sectorHalf + 512;
            int prevOffset = -1;

            while (o < sectorEnd)
            {
                uint entryInode = PfsCodec.ReadU32(block, o);
                byte pLen       = block[o + 5];
                ushort aLenRaw  = PfsCodec.ReadU16(block, o + 6);
                int allocLen    = aLenRaw & 0xFFF;
                if (allocLen < 8) break;

                if (entryInode != 0 && pLen == nameBytes.Length && o + 8 + pLen <= block.Length)
                {
                    bool same = true;
                    for (int k = 0; k < pLen; k++)
                        if (block[o + 8 + k] != nameBytes[k]) { same = false; break; }

                    if (same)
                    {
                        return new FoundEntry
                        {
                            Sub = sub, Zone = zone, OffsetInZone = offsetInZone,
                            SectorHalf = sectorHalf, EntryOffset = o, PrevEntryOffset = prevOffset,
                            ALen = allocLen,
                            TargetInode = entryInode, TargetSub = block[o + 4],
                            IsDirectory = (aLenRaw & 0xF000) == PfsConstants.FioSIfdir,
                            Pos = pos + (o - sectorHalf),
                        };
                    }
                }

                prevOffset = o;
                o += allocLen;
            }

            pos += 512;
        }

        return null;
    }

    /// <summary>
    /// Removes a found entry from its directory: if it has a predecessor in the same
    /// 512-byte sector, that predecessor's aLen absorbs the freed space (matching
    /// <c>pfsDirRemoveEntry</c>'s merge); otherwise the entry is marked free in place
    /// (inode=0, pLen=0, aLen unchanged — it still claims the whole sector, now as one
    /// free slot) and, only if it was also the very last entry in the directory, the
    /// directory's <c>Size</c> shrinks by its aLen. Returns whether <paramref name="dir"/>
    /// (its <c>Size</c>) changed, so the caller knows whether to re-stage the parent inode.
    /// </summary>
    private bool RemoveEntryFromDentry(PfsInode dir, FoundEntry found, PfsBitmap bitmap)
    {
        uint relSector = DirRelativeSector(found.Zone, found.OffsetInZone);
        byte[] block = ReadMeta(bitmap, found.Sub, relSector);
        bool dirChanged = false;

        if (found.PrevEntryOffset >= 0)
        {
            ushort prevALenRaw = PfsCodec.ReadU16(block, found.PrevEntryOffset + 6);
            int prevAlloc = prevALenRaw & 0xFFF;
            ushort prevModeBits = (ushort)(prevALenRaw & 0xF000);
            PfsCodec.WriteU16(block, found.PrevEntryOffset + 6, (ushort)((prevAlloc + found.ALen) | prevModeBits));
        }
        else
        {
            PfsCodec.WriteU32(block, found.EntryOffset, 0);      // inode = 0 (free)
            block[found.EntryOffset + 5] = 0;                    // pLen = 0

            if (found.Pos + found.ALen >= (long)dir.Size)
            {
                dir.Size -= (ulong)found.ALen;
                dirChanged = true;
            }
        }

        StageMeta(bitmap, found.Sub, relSector, block);
        return dirChanged;
    }
}
