using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace PS2DFB.Core.DiskAccess;

public record PhysicalDiskInfo(
    string DevicePath,
    string FriendlyName,
    long   SizeBytes,
    uint   Index)
{
    public string SizeDisplay => DiskEnumerator.FormatSize(SizeBytes);
}

/// <summary>
/// Enumerates physical disks using Win32 IOCTL calls directly —
/// no WMI dependency, works reliably under UAC elevation.
/// </summary>
public static class DiskEnumerator
{
    public static List<PhysicalDiskInfo> GetPhysicalDisks()
    {
        var disks = new List<PhysicalDiskInfo>();

        for (uint i = 0; i <= 15; i++)
        {
            string path = $"\\\\.\\PhysicalDrive{i}";
            var info = TryOpenDisk(path, i);
            if (info is not null)
                disks.Add(info);
        }

        return disks;
    }

    private static PhysicalDiskInfo? TryOpenDisk(string path, uint index)
    {
        var handle = CreateFile(path,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return null;

        using (handle)
        {
            long size    = GetDiskSize(handle);
            string model = GetDiskModel(handle);

            if (string.IsNullOrWhiteSpace(model))
                model = $"PhysicalDrive{index}";

            return new PhysicalDiskInfo(path, model, size, index);
        }
    }

    // ── Win32 ─────────────────────────────────────────────────────────────

    private const uint GENERIC_READ    = 0x80000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE= 2;
    private const uint OPEN_EXISTING   = 3;

    private const uint IOCTL_DISK_GET_LENGTH_INFO     = 0x0007405C;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY   = 0x002D1400;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer,  uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    private static long GetDiskSize(SafeFileHandle h)
    {
        IntPtr buf = Marshal.AllocHGlobal(8);
        try
        {
            if (DeviceIoControl(h, IOCTL_DISK_GET_LENGTH_INFO,
                    IntPtr.Zero, 0, buf, 8, out _, IntPtr.Zero))
                return Marshal.ReadInt64(buf);
        }
        finally { Marshal.FreeHGlobal(buf); }
        return 0;
    }

    // STORAGE_PROPERTY_QUERY layout for StorageDeviceProperty
    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;   // StorageDeviceProperty = 0
        public uint QueryType;    // PropertyStandardQuery  = 0
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)]
        public byte[] AdditionalParameters;
    }

    private static string GetDiskModel(SafeFileHandle h)
    {
        const int bufSize = 512;
        IntPtr outBuf = Marshal.AllocHGlobal(bufSize);

        var query = new StoragePropertyQuery
        {
            PropertyId = 0,
            QueryType  = 0,
            AdditionalParameters = new byte[] { 0 }
        };

        int qSize = Marshal.SizeOf<StoragePropertyQuery>();
        IntPtr qBuf = Marshal.AllocHGlobal(qSize);

        try
        {
            Marshal.StructureToPtr(query, qBuf, false);

            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY,
                    qBuf, (uint)qSize, outBuf, bufSize, out uint returned, IntPtr.Zero))
                return string.Empty;

            // STORAGE_DEVICE_DESCRIPTOR field offsets (Version u32 @0x00, Size u32 @0x04,
            // DeviceType/Modifier/Removable/CommandQueueing bytes @0x08..0x0B):
            //   0x0C = VendorIdOffset  (u32)
            //   0x10 = ProductIdOffset (u32)
            //   0x14 = ProductRevisionOffset
            //   0x18 = SerialNumberOffset
            // Each *Offset is the byte offset of a null-terminated string from buffer start.
            uint vendorIdOffset  = (uint)Marshal.ReadInt32(outBuf, 0x0C);
            uint productIdOffset = (uint)Marshal.ReadInt32(outBuf, 0x10);

            string vendor  = ReadNullTermString(outBuf, vendorIdOffset,  bufSize).Trim();
            string product = ReadNullTermString(outBuf, productIdOffset, bufSize).Trim();

            return string.IsNullOrEmpty(vendor) ? product
                 : string.IsNullOrEmpty(product) ? vendor
                 : $"{vendor} {product}".Trim();
        }
        finally
        {
            Marshal.FreeHGlobal(outBuf);
            Marshal.FreeHGlobal(qBuf);
        }
    }

    private static string ReadNullTermString(IntPtr buf, uint offset, int maxBuf)
    {
        if (offset == 0 || offset >= (uint)maxBuf) return string.Empty;
        var sb = new StringBuilder();
        for (int i = (int)offset; i < maxBuf; i++)
        {
            byte b = Marshal.ReadByte(buf, i);
            if (b == 0) break;
            sb.Append((char)b);
        }
        return sb.ToString();
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0)  return "0 B";
        if (bytes >= 1L << 40) return $"{bytes / (double)(1L << 40):0.#} TB";
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.#} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.#} MB";
        return $"{bytes} B";
    }
}
