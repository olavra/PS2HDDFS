using CommunityToolkit.Mvvm.ComponentModel;
using PS2DFB.Core.Formats.Apa;

namespace PS2DFB.Core.Models;

public enum PartitionCategory { System, Game, Linux, Homebrew, ExFat, Other }

public record SubPartitionEntry(uint StartLba, uint LengthSectors);

public class Ps2Partition
{
    public string Name          { get; set; } = string.Empty;
    public uint   StartLba      { get; set; }
    public uint   LengthSectors { get; set; }
    public uint   HeaderLba     { get; set; }
    public ushort Type          { get; set; }
    public ushort Flags         { get; set; }
    public bool   IsSub         { get; set; }
    public uint   SubIndex      { get; set; }
    public uint   MainLba       { get; set; }
    public DateTime Created     { get; set; }
    public PartitionCategory Category { get; set; }
    public List<SubPartitionEntry> SubEntries { get; } = new();

    /// <summary>
    /// True for a non-APA filesystem partition (exFAT) found via the MBR/GPT table
    /// on an APA-Jail disk. <see cref="StartLba"/>/<see cref="LengthSectors"/> then
    /// describe the exFAT volume, mounted by <c>ExfatVolume</c> instead of PFS.
    /// </summary>
    public bool   IsExfat       { get; set; }

    // Populated after reading HDL header (type 0x1337)
    public string? GameTitle    { get; set; }
    public string? GameStartup  { get; set; }
    public string? DiscType     { get; set; }

    public long SizeBytes  => (long)LengthSectors * 512;
    public string SizeDisplay => FormatSize(SizeBytes);
    public string TypeDisplay => IsExfat ? "exFAT" : Type switch
    {
        ApaConstants.TypeMbr   => "MBR",
        ApaConstants.TypeSwap  => "Swap",
        ApaConstants.TypeLinux => "Linux",
        ApaConstants.TypePfs   => "PFS",
        ApaConstants.TypeHdl   => "HDL",
        _                      => $"0x{Type:X4}",
    };

    public string FilesystemHint => IsExfat ? "exFAT" : Type switch
    {
        ApaConstants.TypePfs  => "PFS",
        ApaConstants.TypeHdl  => "HDL/PFS",
        ApaConstants.TypeLinux=> "ext2",
        _ when Name.StartsWith("__linux", StringComparison.OrdinalIgnoreCase) => "ext2",
        _ when Name == "__contents" || Name == "__music" => "ext2",
        _ => "—",
    };

    public string DisplayName => GameTitle is { Length: > 0 } t ? t : Name;

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (1L << 30):0.#} GB";
        if (bytes >= 1L << 20) return $"{bytes / (1L << 20):0.#} MB";
        return $"{bytes / (1L << 10):0.#} KB";
    }
}

public partial class Ps2FileEntry : ObservableObject
{
    /// <summary>True while the row is showing an inline rename text box instead of its name label.</summary>
    [ObservableProperty] private bool _isEditing;

    public string Name        { get; set; } = string.Empty;
    public bool   IsDirectory { get; set; }
    public uint   InodeBlock  { get; set; }
    public byte   SubPart     { get; set; }
    public long   Size        { get; set; }
    public DateTime Modified  { get; set; }

    /// <summary>Raw bytes when this entry is a PPAA ("res") resource; null otherwise.</summary>
    public byte[]? ResourceData { get; set; }
    public bool    IsResource => ResourceData != null;

    /// <summary>
    /// True when this entry lives in an exFAT volume (APA-Jail disks). Then
    /// <see cref="InodeBlock"/> holds the first cluster and <see cref="ExfatContiguous"/>
    /// the NoFatChain flag, both consumed by <c>ExfatVolume</c>.
    /// </summary>
    public bool IsExfatEntry   { get; set; }

    /// <summary>exFAT NoFatChain flag: the data occupies contiguous clusters (skip the FAT).</summary>
    public bool ExfatContiguous { get; set; }

    /// <summary>True for the ".." row that navigates to the parent directory.</summary>
    public bool IsUp { get; set; }

    /// <summary>Section this row belongs to, shown as a grouped header in the list.</summary>
    public string Group { get; set; } = string.Empty;

    /// <summary>Set when this row represents a partition (disk/group view); lets double-click open it.</summary>
    public Ps2Partition? SourcePartition { get; set; }

    /// <summary>A navigable directory (a resolvable PFS inode or an exFAT directory).</summary>
    public bool IsNavigableDir => IsDirectory && !IsUp && (IsExfatEntry || InodeBlock != 0);

    /// <summary>A PFS file whose bytes can be read on demand via its inode.</summary>
    public bool IsPfsFile => !IsDirectory && !IsUp && !IsExfatEntry && InodeBlock != 0 && ResourceData == null;

    /// <summary>An exFAT file whose bytes can be read on demand via its cluster chain.</summary>
    public bool IsExfatFile => !IsDirectory && !IsUp && IsExfatEntry && ResourceData == null;

    public string SizeDisplay => IsDirectory ? "—" : FormatSize(Size);
    public string ModifiedDisplay => IsUp || Modified == DateTime.MinValue ? string.Empty : Modified.ToString("yyyy-MM-dd HH:mm");
    public string TypeDisplay => IsUp ? string.Empty
        : SourcePartition is not null ? "Partition"
        : IsDirectory ? "Folder" : System.IO.Path.GetExtension(Name).ToUpperInvariant() switch
    {
        ".ELF"  => "ELF Executable",
        ".CNF"  => "Config File",
        ".IRX"  => "IOP Module",
        ".VCD"  => "PS1 Image",
        ".ISO"  => "PS2 Image",
        ".WAV"  => "Audio",
        ".MP3"  => "Audio",
        ".ICO"  => "3D icon",
        ".ICN"  => "3D icon",
        ".SYS"  => "SYS file",
        ".CHT"  => "Cheat File",
        ".CFG"  => "Config File",
        ".LNG"  => "Language File",
        ".YAML" => "YAML File",
        ".YML"  => "YAML File",
        ".KELF" => "Boot ELF (encrypted)",
        ".KIRX" => "Boot IOP module",
        var ext => ext.Length > 1 ? ext[1..] + " File" : "File",
    };

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (1L << 30):0.#} GB";
        if (bytes >= 1L << 20) return $"{bytes / (1L << 20):0.#} MB";
        if (bytes >= 1L << 10) return $"{bytes / (1L << 10):0.#} KB";
        return $"{bytes} B";
    }
}

public class Ps2Disk
{
    public string PhysicalPath  { get; set; } = string.Empty;
    public string DisplayName   { get; set; } = string.Empty;
    public long   TotalBytes    { get; set; }
    public bool   IsApaFormatted{ get; set; }
    public List<Ps2Partition> Partitions { get; } = new();
}
