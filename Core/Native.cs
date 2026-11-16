using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace pxdDiskHealth.Core;

/// <summary>
/// Reads drives straight from their driver with DeviceIoControl. A handle opened with no access rights is enough for
/// IOCTL_STORAGE_QUERY_PROPERTY, so the device details, the NVMe health log and temperatures work without
/// administrator rights. SMART READ DATA / THRESHOLDS for SATA drives needs a read/write handle (administrator).
/// Nothing here writes to a drive.
/// </summary>
public static class Native
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlStoragePredictFailure = 0x002D1100;
    private const uint SmartRcvDriveData = 0x0007C088;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint ShareReadWrite = 3, OpenExisting = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? inBuf, int inLen, byte[]? outBuf, int outLen, out int returned, IntPtr overlapped);

    /// <summary>\\.\PhysicalDriveN, with no access rights (queries) or read/write (SMART commands, administrator).</summary>
    public static SafeFileHandle? Open(int number, bool readWrite = false)
    {
        var h = CreateFile($@"\\.\PhysicalDrive{number}", readWrite ? GenericRead | GenericWrite : 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (!h.IsInvalid) return h;
        h.Dispose();
        return null;
    }

    private static byte[]? Query(SafeFileHandle h, byte[] input, int outSize)
    {
        var o = new byte[outSize];
        return DeviceIoControl(h, IoctlStorageQueryProperty, input, input.Length, o, o.Length, out var got, IntPtr.Zero) && got > 0 ? o : null;
    }

    public sealed record Descriptor(string Vendor, string Product, string Revision, string Serial, int BusType, bool Removable);

    /// <summary>STORAGE_DEVICE_DESCRIPTOR (StorageDeviceProperty): vendor, model, firmware, serial and bus.</summary>
    public static Descriptor? GetDescriptor(SafeFileHandle h)
    {
        var o = Query(h, new byte[12], 1024);
        return o is null ? null : ParseDescriptor(o);
    }

    public static Descriptor ParseDescriptor(byte[] o)
    {
        string At(int field)
        {
            var off = BitConverter.ToInt32(o, field);
            if (off <= 0 || off >= o.Length) return "";
            var end = off;
            while (end < o.Length && o[end] != 0) end++;
            return Encoding.ASCII.GetString(o, off, end - off).Trim();
        }

        return new Descriptor(At(12), At(16), At(20), CleanSerial(At(24)), BitConverter.ToInt32(o, 28), o[10] != 0);
    }

    /// <summary>Serials come with padding, dots and underscores ("0025_3881_9150_8E21."); keep letters and digits readable.</summary>
    public static string CleanSerial(string s) => s.Trim().TrimEnd('.').Trim();

    /// <summary>
    /// The NVMe SMART / Health Information log (page 02h) through StorageDeviceProtocolSpecificProperty: 512 bytes, or
    /// null when the drive or its driver doesn't answer (USB bridges, older drivers).
    /// </summary>
    public static byte[]? NvmeHealthLog(SafeFileHandle h)
    {
        // STORAGE_PROPERTY_QUERY { PropertyId = 50, QueryType = 0 } + STORAGE_PROTOCOL_SPECIFIC_DATA (40 bytes) + 512 data bytes.
        var q = new byte[8 + 40 + 512];
        BitConverter.GetBytes(50).CopyTo(q, 0);
        BitConverter.GetBytes(3).CopyTo(q, 8);     // ProtocolTypeNvme
        BitConverter.GetBytes(2).CopyTo(q, 12);    // NVMeDataTypeLogPage
        BitConverter.GetBytes(2).CopyTo(q, 16);    // NVME_LOG_PAGE_HEALTH_INFO
        BitConverter.GetBytes(40).CopyTo(q, 24);   // ProtocolDataOffset
        BitConverter.GetBytes(512).CopyTo(q, 28);  // ProtocolDataLength
        var o = Query(h, q, q.Length);
        if (o is null) return null;
        // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version, Size, then the protocol data whose offset counts from itself.
        var offset = 8 + BitConverter.ToInt32(o, 8 + 16);
        var len = BitConverter.ToInt32(o, 8 + 20);
        if (len < 512 || offset + 512 > o.Length) return null;
        var log = new byte[512];
        Array.Copy(o, offset, log, 0, 512);
        return log;
    }

    /// <summary>StorageDeviceTemperatureProperty: (current, warning, critical) in °C, or null.</summary>
    public static (int Temp, int? Warn, int? Crit)? Temperature(SafeFileHandle h)
    {
        var q = new byte[12];
        BitConverter.GetBytes(51).CopyTo(q, 0);
        var o = Query(h, q, 512);
        if (o is null || BitConverter.ToUInt16(o, 12) == 0) return null;
        var crit = BitConverter.ToInt16(o, 8);
        var warn = BitConverter.ToInt16(o, 10);
        var t = BitConverter.ToInt16(o, 26);
        if (t is <= -40 or >= 150) return null;
        return (t, warn is > 0 and < 150 ? warn : null, crit is > 0 and < 150 ? crit : null);
    }

    /// <summary>IOCTL_STORAGE_PREDICT_FAILURE: the drive's failure prediction and, for ATA drives, its 512-byte SMART data.</summary>
    public static (bool Predict, byte[] Data)? PredictFailure(SafeFileHandle h)
    {
        var o = new byte[516];
        if (!DeviceIoControl(h, IoctlStoragePredictFailure, null, 0, o, o.Length, out var got, IntPtr.Zero) || got < 4)
            return null;
        var data = new byte[512];
        Array.Copy(o, 4, data, 0, 512);
        return (BitConverter.ToInt32(o, 0) != 0, data);
    }

    /// <summary>
    /// SMART READ DATA (0xD0) or READ THRESHOLDS (0xD1) through SMART_RCV_DRIVE_DATA. Needs a read/write handle
    /// (administrator). Only reads.
    /// </summary>
    public static byte[]? SmartCommand(SafeFileHandle h, byte feature)
    {
        // SENDCMDINPARAMS (packed): cBufferSize, IDEREGS[8], bDriveNumber, bReserved[3], dwReserved[4], bBuffer[1].
        var q = new byte[33];
        BitConverter.GetBytes(512).CopyTo(q, 0);
        q[4] = feature;  // features
        q[5] = 1;        // sector count
        q[6] = 1;        // sector number
        q[7] = 0x4F;     // cylinder low
        q[8] = 0xC2;     // cylinder high
        q[9] = 0xA0;     // drive/head
        q[10] = 0xB0;    // SMART
        // SENDCMDOUTPARAMS: cBufferSize, DRIVERSTATUS (12), bBuffer[512].
        var o = new byte[16 + 512];
        if (!DeviceIoControl(h, SmartRcvDriveData, q, q.Length, o, o.Length, out var got, IntPtr.Zero) || got < 16 + 362)
            return null;
        var data = new byte[512];
        Array.Copy(o, 16, data, 0, 512);
        return data;
    }

    public static string BusName(int bus) => bus switch
    {
        1 => "SCSI",
        2 => "ATAPI",
        3 => "ATA",
        4 => "FireWire",
        5 => "SSA",
        6 => "Fibre Channel",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD card",
        13 => "MMC",
        14 => "Virtual",
        15 => "Virtual (file)",
        16 => "Storage Spaces",
        17 => "NVMe",
        18 => "SCM",
        19 => "UFS",
        _ => "",
    };
}
