namespace PS2DFB.Core.DiskAccess;

public interface IDiskReader : IDisposable
{
    string Path { get; }
    long TotalBytes { get; }

    /// <summary>Reads <paramref name="count"/> 512-byte sectors starting at <paramref name="lba"/>.</summary>
    byte[] ReadSectors(uint lba, int count);

    /// <summary>Reads raw bytes at an absolute byte offset.</summary>
    byte[] ReadBytes(long offset, int count);
}
