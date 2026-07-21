namespace PS2DFB.Core.Formats.Apa;

public static class ApaConstants
{
    public const uint Magic    = 0x00415041; // "APA\0"
    public const uint HdlMagic = 0xDEADFEED;

    // Partition types
    public const ushort TypeMbr   = 0x0001;
    public const ushort TypeSwap  = 0x0082;
    public const ushort TypeLinux = 0x0083;
    public const ushort TypePfs   = 0x0100;
    public const ushort TypeHdl   = 0x1337;

    // Flags
    public const ushort FlagSub = 0x0001;

    // Byte offset inside an HDL partition where HdlGameHeader lives
    public const long HdlGameHeaderOffset = 0x101000;

    // Sector size
    public const int SectorSize = 512;

    // Known system partition names
    public static readonly HashSet<string> SystemPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "__mbr", "__net", "__system", "__sysconf", "__common",
        "__common2", "__dnasave", "__.POPS",
        "__linux.1","__linux.2","__linux.3","__linux.4","__linux.5",
        "__linux.6","__linux.7","__linux.8","__linux.9",
        "__contents","__music"
    };
}
