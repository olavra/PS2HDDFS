using System.Runtime.InteropServices;

namespace PS2DFB.Core.Formats.Apa;

// All fields little-endian, matching ps2sdk libapa.h / hdl-dump ps2_hdd.h

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ApaDateTime
{
    public byte Unused;
    public byte Second;
    public byte Minute;
    public byte Hour;
    public byte Day;
    public byte Month;
    public ushort Year;

    public DateTime ToDateTime()
    {
        try { return new DateTime(Year, Month, Day, Hour, Minute, Second); }
        catch { return DateTime.MinValue; }
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ApaSubEntry
{
    public uint Start;   // start LBA of sub-partition
    public uint Length;  // length in sectors
}

/// <summary>
/// 512-byte APA partition header sitting at the first sector of every partition.
/// Magic = 0x00415041 ("APA\0") at offset 0x004.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 512)]
public struct ApaHeader
{
    public uint Checksum;           // 0x000 – negated sum of all other u32 words
    public uint Magic;              // 0x004 – must be 0x00415041
    public uint Next;               // 0x008 – LBA of next partition header (0 = end)
    public uint Prev;               // 0x00C – LBA of previous partition header

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
    public byte[] Id;               // 0x010 – partition name, null-terminated

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
    public byte[] Rpwd;             // 0x030 – read password hash

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
    public byte[] Fpwd;             // 0x038 – write password hash

    public uint Start;              // 0x040 – start LBA of this partition
    public uint Length;             // 0x044 – length in 512-byte sectors
    public ushort Type;             // 0x048 – partition type code
    public ushort Flags;            // 0x04A – flags (0x01 = sub-partition)
    public uint Nsub;               // 0x04C – number of sub-partitions

    public ApaDateTime Created;     // 0x050 – creation timestamp (8 bytes)

    public uint Main;               // 0x058 – LBA of main partition (sub-parts only)
    public uint Number;             // 0x05C – sub-partition index (0 = main)

    public uint Modver;             // 0x060

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 7)]
    public uint[] Padding1;         // 0x064 – 28 bytes reserved

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
    public byte[] Padding2;         // 0x080 – 128 bytes reserved

    // Sub-partition table at 0x100: 12 entries × 8 bytes = 96 bytes → fills to 0x160
    // (Remaining 512 - 0x160 = 160 bytes stay as trailing padding)
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)]
    public ApaSubEntry[] Subs;      // 0x100

    public string GetId() => Id == null ? string.Empty
        : System.Text.Encoding.ASCII.GetString(Id).TrimEnd('\0');

    public bool IsValid => Magic == ApaConstants.Magic;
    public bool IsSub => (Flags & ApaConstants.FlagSub) != 0;
}

/// <summary>
/// HDL game data header at byte offset 0x101000 inside an HDL partition.
/// Magic = 0xDEADFEED.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct HdlGameHeader
{
    public uint Checksum;           // 0x000 – 0xDEADFEED when valid

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
    public byte[] Magic2;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 160)]
    public byte[] GameName;         // human-readable title (up to 160 bytes)

    public byte HdlCompatFlags;
    public byte OplCompatFlags;
    public byte DmaType;            // 0 = MDMA, 1 = UDMA
    public byte DmaMode;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 60)]
    public byte[] Startup;          // e.g. "cdrom0:\SCUS_123.45;1"

    public uint Layer1Start;        // DVD dual-layer break LBA
    public uint DiscType;           // 0x10=CD, 0x14=DVD, 0x15=DVD DL
    public int NumPartitions;

    public string GetGameName() => GameName == null ? string.Empty
        : System.Text.Encoding.ASCII.GetString(GameName).TrimEnd('\0');

    public string GetStartup() => Startup == null ? string.Empty
        : System.Text.Encoding.ASCII.GetString(Startup).TrimEnd('\0');

    public bool IsValid => Checksum == ApaConstants.HdlMagic;
}
