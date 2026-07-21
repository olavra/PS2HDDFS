using PS2DFB.Core.DiskAccess;
using System.Text;

namespace PS2DFB.Core.Formats.Ppaa;

/// <summary>
/// One resource stored inside a partition's PPAA (icon area / "res").
/// </summary>
public class PpaaResource
{
    public int    Index      { get; init; }
    public string Name       { get; init; } = string.Empty;
    public uint   OffsetBytes{ get; init; }   // relative to the PPAA area base
    public uint   Size       { get; init; }
    public byte[] Data       { get; init; } = Array.Empty<byte>();

    public string SizeDisplay => Size switch
    {
        >= 1 << 20 => $"{Size / (double)(1 << 20):0.#} MB",
        >= 1 << 10 => $"{Size / (double)(1 << 10):0.#} KB",
        _          => $"{Size} B",
    };
}

/// <summary>
/// Reads the "Parent Partition Attribute Area" (PPAA) that PS2 HDD-OSD / Browser 2.0
/// stores inside every APA partition that shows an icon. This is what wLaunchELF
/// exposes as a "res" folder. It lives in the partition's reserved space at byte
/// offset 0x1000 (sector 8) — NOT inside the PFS filesystem.
///
/// Layout (little-endian), matching hdl-dump ps2_hdd/apa.h:
///   0x000  char  magic[9]      "PS2ICON3D"
///   0x009  char  reserved[3]
///   0x00C  int32 version       (0)
///   0x010  struct { u32 offset; u32 size; } file[62]   // 8 bytes each → header = 512 B
/// File data begins at PPAA base + offset (offset is a multiple of 512).
/// </summary>
public class PpaaReader
{
    public const long   PpaaStartBytes   = 0x1000;                 // byte offset within partition
    public const uint   PpaaStartSectors = (uint)(PpaaStartBytes / 512); // = 8
    public const int    MaxFiles         = 62;
    public static readonly byte[] Magic = Encoding.ASCII.GetBytes("PS2ICON3D");

    // Fixed index → filename mapping used by HDD-OSD.
    private static readonly string?[] KnownNames =
    {
        "system.cnf", // 0
        "icon.sys",   // 1
        "list.ico",   // 2  (3D icon shown in the Browser list — PS2 .icn format)
        "del.ico",    // 3  (3D icon shown when deleting)
        "boot.kelf",  // 4  (encrypted boot ELF)
        "boot.kirx",  // 5  (boot IOP module)
    };

    private readonly IDiskReader _disk;

    public PpaaReader(IDiskReader disk) => _disk = disk;

    /// <summary>Diagnostic text from the last <see cref="Read"/> call.</summary>
    public string DiagnosticInfo { get; private set; } = string.Empty;

    /// <summary>
    /// Reads and parses the PPAA of the partition whose header starts at
    /// <paramref name="partitionStartLba"/>. Returns an empty list if the
    /// partition has no PPAA (no icon in the Browser).
    /// </summary>
    public List<PpaaResource> Read(uint partitionStartLba)
    {
        var results = new List<PpaaResource>();
        uint baseSector = partitionStartLba + PpaaStartSectors;

        byte[] header;
        try   { header = _disk.ReadSectors(baseSector, 1); }
        catch (Exception ex) { DiagnosticInfo = $"Could not read PPAA: {ex.Message}"; return results; }

        if (header.Length < 512 || !MagicMatches(header))
        {
            DiagnosticInfo = "No PPAA (this partition has no Browser icon).";
            return results;
        }

        int version = ReadI32(header, 0x0C);
        var sb = new StringBuilder();
        sb.AppendLine($"PPAA \"res\" at sector {baseSector} (offset 0x1000 of the partition)");
        sb.AppendLine($"  Magic: PS2ICON3D · version {version}");

        for (int i = 0; i < MaxFiles; i++)
        {
            int entry     = 0x10 + i * 8;
            uint offset   = ReadU32(header, entry);
            uint size     = ReadU32(header, entry + 4);
            if (size == 0) continue;

            string name = (i < KnownNames.Length && KnownNames[i] is { } n) ? n : $"file{i}.bin";

            byte[] data = Array.Empty<byte>();
            try
            {
                uint dataSector = baseSector + offset / 512;
                int  sectors    = (int)((size + 511) / 512);
                byte[] raw      = _disk.ReadSectors(dataSector, sectors);
                data = raw.Length >= size ? raw[..(int)size] : raw;
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  [{i}] {name}: error reading data ({ex.Message})");
            }

            results.Add(new PpaaResource
            {
                Index       = i,
                Name        = name,
                OffsetBytes = offset,
                Size        = size,
                Data        = data,
            });
            sb.AppendLine($"  [{i}] {name}  ({size} B  @ 0x{offset:X})");
        }

        if (results.Count == 0)
            sb.AppendLine("  (empty table)");

        DiagnosticInfo = sb.ToString();
        return results;
    }

    private static bool MagicMatches(byte[] buf)
    {
        for (int i = 0; i < Magic.Length; i++)
            if (buf[i] != Magic[i]) return false;
        return true;
    }

    private static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
    private static int ReadI32(byte[] d, int o) => (int)ReadU32(d, o);
}
