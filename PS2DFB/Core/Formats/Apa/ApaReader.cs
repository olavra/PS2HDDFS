using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Models;
using System.Runtime.InteropServices;
using System.Text;

namespace PS2DFB.Core.Formats.Apa;

public class ApaReader
{
    private readonly IDiskReader _disk;

    public ApaReader(IDiskReader disk) => _disk = disk;

    /// <summary>
    /// Reads the raw 512-byte sector at <paramref name="lba"/> and returns
    /// both the marshaled header and the raw bytes for manual field access.
    /// </summary>
    public (ApaHeader header, byte[] raw) ReadHeaderRaw(uint lba)
    {
        byte[] sector = _disk.ReadSectors(lba, 1);
        return (MarshalHeader(sector), sector);
    }

    /// <summary>Walks the APA linked list and returns every non-sub partition.</summary>
    public List<Ps2Partition> ReadPartitionTable()
    {
        var partitions = new List<Ps2Partition>();
        var visited    = new HashSet<uint>();

        uint current = 0;

        while (true)
        {
            if (visited.Contains(current)) break;
            visited.Add(current);

            var (hdr, raw) = ReadHeaderRaw(current);
            if (!hdr.IsValid) break;

            // Use `current` as the definitive partition start –
            // the APA header always lives at the first sector of its own partition,
            // so the LBA we read from IS the partition start, regardless of which
            // offset inside the struct the `start` field lives at.
            partitions.Add(BuildPartition(hdr, raw, current));

            if (hdr.Next == 0) break;
            current = hdr.Next;
        }

        return partitions;
    }

    /// <summary>
    /// Reads the HDL game header at offset 0x101000 inside an HDL partition.
    /// Returns null if the partition is not a valid HDL game.
    /// </summary>
    public HdlGameHeader? TryReadHdlHeader(Ps2Partition partition)
    {
        if (partition.Type != ApaConstants.TypeHdl) return null;

        uint offsetSectors = (uint)(ApaConstants.HdlGameHeaderOffset / ApaConstants.SectorSize);
        uint sectorLba     = partition.StartLba + offsetSectors;

        byte[] data = _disk.ReadSectors(sectorLba, 2);
        int    size = Marshal.SizeOf<HdlGameHeader>();
        if (data.Length < size) return null;

        HdlGameHeader hdl = MarshalStruct<HdlGameHeader>(data, 0);
        return hdl.IsValid ? hdl : null;
    }

    // ── raw field helpers ────────────────────────────────────────────────────
    // We parse type, length, flags directly from the raw sector because the
    // struct offset depends on APA_PASSMAX (8 or 32), which differs between
    // hdl-dump and ps2sdk. We probe both known layouts.

    /// <summary>
    /// Probes two candidate layouts (PASSMAX=8 → start@0x40 and PASSMAX=32 → start@0x70)
    /// and picks the one whose `start` field matches <paramref name="headerLba"/>.
    /// Falls back to <paramref name="headerLba"/> if neither matches.
    /// </summary>
    private static (uint start, uint length, ushort type, ushort flags, uint nsub) ParseVariableFields(
        byte[] raw, uint headerLba)
    {
        // Layout A: PASSMAX=8  (hdl-dump ps2_hdd.h)
        uint startA  = ReadU32(raw, 0x040);
        uint lengthA = ReadU32(raw, 0x044);
        ushort typeA = ReadU16(raw, 0x048);
        ushort flagA = ReadU16(raw, 0x04A);
        uint nsubA   = ReadU32(raw, 0x04C);

        // Layout B: PASSMAX=32 (APA Partitioniology / ps2sdk libapa)
        uint startB  = ReadU32(raw, 0x070);
        uint lengthB = ReadU32(raw, 0x074);
        ushort typeB = ReadU16(raw, 0x078);
        ushort flagB = ReadU16(raw, 0x07A);
        uint nsubB   = ReadU32(raw, 0x07C);

        // Prefer whichever layout's `start` matches the actual header LBA.
        // For the MBR (LBA 0) both may return 0, which is still correct.
        if (startA == headerLba)
            return (startA, lengthA, typeA, flagA, nsubA);
        if (startB == headerLba)
            return (startB, lengthB, typeB, flagB, nsubB);

        // Neither matched – fall back: trust the LBA we know is right,
        // and try to salvage length/type from whichever has a plausible type.
        bool typeAValid = typeA is ApaConstants.TypeMbr or ApaConstants.TypePfs
                          or ApaConstants.TypeHdl or ApaConstants.TypeLinux or ApaConstants.TypeSwap;
        bool typeBValid = typeB is ApaConstants.TypeMbr or ApaConstants.TypePfs
                          or ApaConstants.TypeHdl or ApaConstants.TypeLinux or ApaConstants.TypeSwap;

        if (typeBValid && !typeAValid)
            return (headerLba, lengthB, typeB, flagB, nsubB);

        return (headerLba, lengthA, typeA, flagA, nsubA);
    }

    // ── build ────────────────────────────────────────────────────────────────

    private static Ps2Partition BuildPartition(ApaHeader hdr, byte[] raw, uint headerLba)
    {
        string id = hdr.GetId();

        var (start, length, type, flags, nsub) = ParseVariableFields(raw, headerLba);

        // Always trust the LBA we actually read from as the true start.
        // `start` from the struct is used only to validate the layout above.
        var partition = new Ps2Partition
        {
            Name          = id,
            StartLba      = headerLba,
            LengthSectors = length,
            HeaderLba     = headerLba,
            Type          = type,
            Flags         = flags,
            IsSub         = (flags & ApaConstants.FlagSub) != 0,
        };

        // Dates: try both layout offsets for the timestamp
        try { partition.Created = ParseDateTime(raw, 0x050); } catch { }

        partition.MainLba  = ReadU32(raw, (uint)(start == headerLba ? 0x058 : 0x088));
        partition.Category = ClassifyPartition(id, type);

        // Sub-partition entries embedded in main header (offset varies by layout)
        uint subsOffset = (start == headerLba && ReadU32(raw, 0x040) == headerLba) ? 0x100u : 0x128u;
        for (int i = 0; i < nsub && i < 12; i++)
        {
            uint off = subsOffset + (uint)(i * 8);
            if (off + 8 > raw.Length) break;
            uint subStart  = ReadU32(raw, off);
            uint subLength = ReadU32(raw, off + 4);
            if (subStart == 0 && subLength == 0) break;
            partition.SubEntries.Add(new SubPartitionEntry(subStart, subLength));
        }

        return partition;
    }

    private static PartitionCategory ClassifyPartition(string id, ushort type)
    {
        if (type == ApaConstants.TypeHdl) return PartitionCategory.Game;
        if (id.StartsWith("PP.", StringComparison.OrdinalIgnoreCase)) return PartitionCategory.Game;
        if (id.StartsWith("+"))           return PartitionCategory.Homebrew;
        if (id.StartsWith("__linux", StringComparison.OrdinalIgnoreCase)) return PartitionCategory.Linux;
        if (id.StartsWith("__"))          return PartitionCategory.System;
        return PartitionCategory.Other;
    }

    private static DateTime ParseDateTime(byte[] raw, uint offset)
    {
        // ApaDateTime: unused(1), sec(1), min(1), hour(1), day(1), month(1), year(2)
        byte sec   = raw[offset + 1];
        byte min   = raw[offset + 2];
        byte hour  = raw[offset + 3];
        byte day   = raw[offset + 4];
        byte month = raw[offset + 5];
        ushort yr  = (ushort)(raw[offset + 6] | (raw[offset + 7] << 8));
        if (yr < 1990 || yr > 2100 || month == 0 || day == 0) return DateTime.MinValue;
        return new DateTime(yr, month, day, hour, min, sec);
    }

    // ── marshal helpers ──────────────────────────────────────────────────────

    private static ApaHeader MarshalHeader(byte[] data)
    {
        if (data.Length < 64) return default;
        return MarshalStruct<ApaHeader>(data, 0);
    }

    private static T MarshalStruct<T>(byte[] data, int offset) where T : struct
    {
        GCHandle h = GCHandle.Alloc(data, GCHandleType.Pinned);
        try   { return Marshal.PtrToStructure<T>(h.AddrOfPinnedObject() + offset); }
        finally { h.Free(); }
    }

    private static uint   ReadU32(byte[] d, uint o) =>
        (uint)(d[o] | d[o+1] << 8 | d[o+2] << 16 | d[o+3] << 24);
    private static ushort ReadU16(byte[] d, uint o) =>
        (ushort)(d[o] | d[o+1] << 8);
}
