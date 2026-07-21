using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace PS2DFB.Core.DiskAccess;

/// <summary>
/// Opens a physical disk (\\.\PhysicalDriveN) or a raw image file for sector-level reads
/// (and, via <see cref="IDiskWriter"/>, PFS metadata/content writes for the drag-drop
/// upload feature). Requires administrator privileges for physical drives on Windows.
/// </summary>
public sealed class RawDiskReader : IDiskReader, IDiskWriter
{
    private const int SectorSize = 512;
    private readonly SafeFileHandle _handle;
    private readonly object _ioLock = new();   // serialises seek+read (single shared handle)
    private bool _disposed;

    public string Path { get; }
    public long TotalBytes { get; }

    private RawDiskReader(string path, SafeFileHandle handle, long totalBytes)
    {
        Path = path;
        _handle = handle;
        TotalBytes = totalBytes;
    }

    public static RawDiskReader Open(string path)
    {
        // FILE_SHARE_READ | FILE_SHARE_WRITE so Windows doesn't block access to mounted drives.
        // Opened read-write (the app already requires administrator either way) so the PFS
        // drag-drop upload feature can write; opening the handle does not by itself write
        // anything — only an explicit upload does.
        var handle = CreateFile(
            path,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_NO_BUFFERING | FILE_FLAG_RANDOM_ACCESS,
            IntPtr.Zero);

        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot open disk: {path}");

        long totalBytes = GetDiskSize(handle);
        return new RawDiskReader(path, handle, totalBytes);
    }

    public byte[] ReadSectors(uint lba, int count)
    {
        long offset = (long)lba * SectorSize;
        int  length = count * SectorSize;
        return ReadBytes(offset, length);
    }

    public byte[] ReadBytes(long offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // For raw disk reads, buffer must be aligned to sector size
        int aligned = (count + SectorSize - 1) / SectorSize * SectorSize;
        byte[] buffer = new byte[aligned];

        int read;
        // Seek + read must be atomic: the seek sets a handle-global file pointer, so a
        // concurrent read (e.g. a superseded background listing still winding down) would
        // otherwise move it out from under us and return the wrong sectors.
        lock (_ioLock)
        {
            SetFilePointerEx(_handle, offset, out _, FILE_BEGIN);

            if (!ReadFile(_handle, buffer, aligned, out read, IntPtr.Zero) || read == 0)
                throw new IOException($"Failed to read {count} bytes at offset 0x{offset:X}");
        }

        if (aligned == count) return buffer;
        byte[] result = new byte[count];
        Buffer.BlockCopy(buffer, 0, result, 0, Math.Min(count, read));
        return result;
    }

    /// <summary>Writes whole 512-byte sectors starting at <paramref name="lba"/>. <paramref name="data"/>.Length must be a sector multiple.</summary>
    public void WriteSectors(uint lba, byte[] data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.Length % SectorSize != 0)
            throw new ArgumentException($"Write length {data.Length} is not a multiple of the sector size.", nameof(data));

        long offset = (long)lba * SectorSize;

        // Seek + write must be atomic for the same reason reads serialise on _ioLock:
        // the file pointer is handle-global.
        lock (_ioLock)
        {
            SetFilePointerEx(_handle, offset, out _, FILE_BEGIN);

            if (!WriteFile(_handle, data, data.Length, out int written, IntPtr.Zero) || written != data.Length)
                throw new IOException($"Failed to write {data.Length} bytes at offset 0x{offset:X}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _handle.Dispose();
    }

    // ── Win32 ────────────────────────────────────────────────────────────────

    private const uint GENERIC_READ       = 0x80000000;
    private const uint GENERIC_WRITE      = 0x40000000;
    private const uint FILE_SHARE_READ    = 1;
    private const uint FILE_SHARE_WRITE   = 2;
    private const uint OPEN_EXISTING      = 3;
    private const uint FILE_FLAG_NO_BUFFERING   = 0x20000000;
    private const uint FILE_FLAG_RANDOM_ACCESS  = 0x10000000;
    private const int  FILE_BEGIN                = 0;

    private const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle hFile, byte[] lpBuffer, int nNumberOfBytesToRead,
        out int lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle hFile, byte[] lpBuffer, int nNumberOfBytesToWrite,
        out int lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(
        SafeFileHandle hFile, long liDistanceToMove,
        out long lpNewFilePointer, int dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize,
        out long lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    private static long GetDiskSize(SafeFileHandle handle)
    {
        if (DeviceIoControl(handle, IOCTL_DISK_GET_LENGTH_INFO,
                IntPtr.Zero, 0, out long size, 8, out _, IntPtr.Zero))
            return size;
        return 0;
    }
}
