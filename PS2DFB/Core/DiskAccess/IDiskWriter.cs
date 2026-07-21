namespace PS2DFB.Core.DiskAccess;

/// <summary>
/// Write-capable extension of <see cref="IDiskReader"/>. Kept as a separate interface
/// (rather than adding write methods to <see cref="IDiskReader"/>) so read-only consumers
/// (exFAT, PPAA, most of PFS) are unaffected; only the PFS write path depends on this.
/// </summary>
public interface IDiskWriter
{
    /// <summary>Writes <paramref name="data"/> as whole 512-byte sectors starting at <paramref name="lba"/>.
    /// <paramref name="data"/>.Length must be a multiple of 512.</summary>
    void WriteSectors(uint lba, byte[] data);
}
