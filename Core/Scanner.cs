using System.Management;
using System.Security.Principal;

namespace pxdDiskHealth.Core;

/// <summary>
/// Reads every physical drive on this PC (read only): Windows' storage classes (MSFT_PhysicalDisk, reliability counters,
/// partitions and volumes), the drive's own data through DeviceIoControl (device details, NVMe health log, temperature,
/// SMART), and root\wmi's SMART classes as a fallback. Each source is optional: whatever can't be read is skipped, and
/// what needed administrator rights is listed on the drive.
/// </summary>
public static class Scanner
{
    public static bool IsElevated { get; } = CheckElevated();

    private static bool CheckElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static List<DiskInfo> Scan()
    {
        var disks = ReadPhysicalDisks();
        if (disks.Count == 0)
            disks = ReadWin32Disks();
        var counters = ReadReliability();
        var wmiSmart = IsElevated ? ReadWmiSmart() : [];
        var volumes = ReadVolumes();

        foreach (var d in disks)
        {
            if (counters.TryGetValue(d.Number, out var c)) ApplyCounters(d, c);
            ReadDevice(d);
            if (d.Smart.Count == 0 && wmiSmart.TryGetValue(d.Number, out var w))
            {
                d.Smart = Smart.Parse(w.Data, w.Thresholds);
                d.SmartHasThresholds = w.Thresholds is not null;
                d.PredictFailure ??= w.Predict;
                if (d.Smart.Count > 0) d.Sources.Add("SMART (root\\wmi)");
            }

            Smart.Apply(d);
            if (volumes.TryGetValue(d.Number, out var v)) d.Volumes = v.OrderBy(x => x.Letter.Length == 0).ThenBy(x => x.Letter).ToList();
            if (!IsElevated)
            {
                if (!d.ReadErrorsTotal.HasValue) d.NeedsAdmin.Add("Read and write error counters (Windows reliability counters)");
                if (!d.IsNvme && d.Smart.Count == 0 && d.Bus is "SATA" or "ATA" or "RAID" or "SCSI" or "SAS")
                    d.NeedsAdmin.Add("SMART attributes (reallocated, pending and uncorrectable sectors)");
                else if (!d.IsNvme && d.Smart.Count > 0 && !d.SmartHasThresholds)
                    d.NeedsAdmin.Add("SMART failure thresholds");
            }

            Health.Evaluate(d);
        }

        return disks.OrderBy(d => d.Number).ToList();
    }

    // ---------- Windows storage classes ----------

    private static ManagementObjectCollection? Query(string scope, string wql)
    {
        try
        {
            var s = new ManagementScope(scope);
            s.Connect();
            using var q = new ManagementObjectSearcher(s, new ObjectQuery(wql)) { Options = { Timeout = TimeSpan.FromSeconds(20) } };
            return q.Get();
        }
        catch
        {
            return null;
        }
    }

    private const string StorageNs = @"root\Microsoft\Windows\Storage";

    private static string Str(ManagementBaseObject o, string p)
    {
        try { return Convert.ToString(o[p])?.Trim() ?? ""; } catch { return ""; }
    }

    private static long? Num(ManagementBaseObject o, string p)
    {
        try { return o[p] is { } v ? Convert.ToInt64(v) : null; } catch { return null; }
    }

    private static List<DiskInfo> ReadPhysicalDisks()
    {
        var list = new List<DiskInfo>();
        using var rows = Query(StorageNs, "SELECT DeviceId, FriendlyName, Model, SerialNumber, FirmwareVersion, BusType, MediaType, Size, HealthStatus, OperationalStatus, SpindleSpeed FROM MSFT_PhysicalDisk");
        if (rows is null) return list;
        try
        {
            foreach (ManagementObject o in rows)
                using (o)
                {
                    if (!int.TryParse(Str(o, "DeviceId"), out var n)) continue;
                    var d = new DiskInfo
                    {
                        Number = n,
                        Model = Str(o, "FriendlyName") is { Length: > 0 } fn ? fn : Str(o, "Model"),
                        Serial = Native.CleanSerial(Str(o, "SerialNumber")),
                        Firmware = Str(o, "FirmwareVersion"),
                        Bus = Native.BusName((int)(Num(o, "BusType") ?? 0)),
                        Media = (Num(o, "MediaType") ?? 0) switch { 3 => "HDD", 4 => "SSD", 5 => "SSD", _ => "" },
                        Size = (ulong)(Num(o, "Size") ?? 0),
                        WindowsHealth = (Num(o, "HealthStatus") ?? 5) switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "" },
                    };
                    var rpm = Num(o, "SpindleSpeed");
                    if (rpm is > 0 and < 100_000) d.SpindleRpm = (int)rpm;
                    if (rpm == 0 && d.Media.Length == 0) d.Media = "SSD";
                    if (o["OperationalStatus"] is ushort[] ops)
                        d.OperationalStatus = ops.Select(OpName).Where(x => x.Length > 0).ToList();
                    d.Sources.Add("Windows storage (MSFT_PhysicalDisk)");
                    list.Add(d);
                }
        }
        catch
        {
            /* partial list */
        }

        return list;
    }

    public static string OpName(ushort v) => v switch
    {
        2 => "OK",
        3 => "Degraded",
        4 => "Stressed",
        5 => "Predictive Failure",
        6 => "Error",
        7 => "Non-Recoverable Error",
        10 => "Stopped",
        11 => "In Service",
        12 => "No Contact",
        13 => "Lost Communication",
        15 => "Dormant",
        0xD010 => "In Maintenance",
        0xD011 => "Not Usable",
        0xD012 => "Transient Error",
        0xD013 => "Updating Firmware",
        0xD014 => "Device Hardware Error",
        0xD016 => "Starting",
        _ => "",
    };

    /// <summary>Older systems without the storage classes: Win32_DiskDrive.</summary>
    private static List<DiskInfo> ReadWin32Disks()
    {
        var list = new List<DiskInfo>();
        using var rows = Query(@"root\cimv2", "SELECT Index, Model, SerialNumber, FirmwareRevision, InterfaceType, Size FROM Win32_DiskDrive");
        if (rows is null) return list;
        try
        {
            foreach (ManagementObject o in rows)
                using (o)
                    list.Add(new DiskInfo
                    {
                        Number = (int)(Num(o, "Index") ?? 0),
                        Model = Str(o, "Model"),
                        Serial = Native.CleanSerial(Str(o, "SerialNumber")),
                        Firmware = Str(o, "FirmwareRevision"),
                        Bus = Str(o, "InterfaceType") switch { "IDE" => "ATA", var x => x },
                        Size = (ulong)(Num(o, "Size") ?? 0),
                        Sources = { "Win32_DiskDrive" },
                    });
        }
        catch
        {
            /* partial list */
        }

        return list;
    }

    private sealed record Counters(long? Temp, long? TempMax, long? Wear, long? Poh, long? Starts, long? LoadUnload, long? ReadTotal, long? ReadUnc, long? WriteTotal, long? WriteUnc);

    /// <summary>MSFT_StorageReliabilityCounter by disk number (administrator rights; empty without them).</summary>
    private static Dictionary<int, Counters> ReadReliability()
    {
        var map = new Dictionary<int, Counters>();
        using var rows = Query(StorageNs, "SELECT * FROM MSFT_StorageReliabilityCounter");
        if (rows is null) return map;
        try
        {
            foreach (ManagementObject o in rows)
                using (o)
                    if (int.TryParse(Str(o, "DeviceId"), out var n))
                        map[n] = new Counters(Num(o, "Temperature"), Num(o, "TemperatureMax"), Num(o, "Wear"), Num(o, "PowerOnHours"), Num(o, "StartStopCycleCount"),
                            Num(o, "LoadUnloadCycleCount"), Num(o, "ReadErrorsTotal"), Num(o, "ReadErrorsUncorrected"), Num(o, "WriteErrorsTotal"), Num(o, "WriteErrorsUncorrected"));
        }
        catch
        {
            /* access denied without administrator rights */
        }

        return map;
    }

    private static void ApplyCounters(DiskInfo d, Counters c)
    {
        if (c.Temp is > 0 and < 150) d.TemperatureC ??= (int)c.Temp;
        if (c.TempMax is > 0 and < 150) d.TemperatureMaxC = (int)c.TempMax;
        if (c.Wear is > 0 and <= 255) d.PercentUsed ??= (int)c.Wear;
        if (c.Poh is > 0) d.PowerOnHours ??= c.Poh;
        if (c.Starts is > 0) d.PowerCycles ??= c.Starts;
        if (c.LoadUnload is > 0) d.LoadUnloadCycles = c.LoadUnload;
        d.ReadErrorsTotal = c.ReadTotal;
        d.ReadErrorsUncorrected = c.ReadUnc;
        d.WriteErrorsTotal = c.WriteTotal;
        d.WriteErrorsUncorrected = c.WriteUnc;
        d.Sources.Add("Windows reliability counters");
    }

    // ---------- The drive itself ----------

    private static void ReadDevice(DiskInfo d)
    {
        try
        {
            using var h = Native.Open(d.Number);
            if (h is null) return;
            if (Native.GetDescriptor(h) is { } desc)
            {
                if (d.Serial.Length == 0) d.Serial = desc.Serial;
                if (d.Firmware.Length == 0) d.Firmware = desc.Revision;
                if (d.Model.Length == 0) d.Model = (desc.Vendor + " " + desc.Product).Trim();
                if (d.Bus.Length == 0 || d.Bus is "SCSI" && desc.BusType != 1) d.Bus = Native.BusName(desc.BusType);
            }

            var nvme = d.Bus == "NVMe" ? Smart.ParseNvme(Native.NvmeHealthLog(h)) : null;
            if (nvme is not null)
            {
                Smart.Apply(d, nvme);
                d.Sources.Add("NVMe health log");
            }

            if (Native.Temperature(h) is { } t)
            {
                if (d.TemperatureC is null || nvme is null) d.TemperatureC = t.Temp;
                d.WarnTempC = t.Warn;
                d.CritTempC = t.Crit;
            }

            if (nvme is null && Native.PredictFailure(h) is { } pf)
            {
                d.PredictFailure = pf.Predict;
                var attrs = Smart.Parse(pf.Data);
                if (attrs.Count > 0)
                {
                    d.Smart = attrs;
                    d.Sources.Add("SMART (drive)");
                }
            }

            // With administrator rights: SMART data with its thresholds, straight from a SATA drive.
            if (nvme is null && IsElevated && d.Bus is "SATA" or "ATA" or "RAID" or "SCSI" or "")
            {
                using var rw = Native.Open(d.Number, readWrite: true);
                if (rw is not null && Native.SmartCommand(rw, 0xD0) is { } data)
                {
                    var thr = Native.SmartCommand(rw, 0xD1);
                    var attrs = Smart.Parse(data, thr);
                    if (attrs.Count > 0)
                    {
                        d.Smart = attrs;
                        d.SmartHasThresholds = thr is not null;
                        if (!d.Sources.Contains("SMART (drive)")) d.Sources.Add("SMART (drive)");
                    }
                }
            }
        }
        catch
        {
            /* the drive didn't answer: use what Windows said */
        }
    }

    private sealed record WmiSmart(bool? Predict, byte[]? Data, byte[]? Thresholds);

    /// <summary>root\wmi MSStorageDriver_FailurePredict* (administrator), by disk number (matched through Win32_DiskDrive).</summary>
    private static Dictionary<int, WmiSmart> ReadWmiSmart()
    {
        var map = new Dictionary<int, WmiSmart>();
        try
        {
            var pnp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var rows = Query(@"root\cimv2", "SELECT Index, PNPDeviceID FROM Win32_DiskDrive"))
                if (rows is not null)
                    foreach (ManagementObject o in rows)
                        using (o)
                            pnp[Str(o, "PNPDeviceID")] = (int)(Num(o, "Index") ?? -1);

            int? Number(ManagementBaseObject o)
            {
                var inst = Str(o, "InstanceName");
                if (inst.EndsWith("_0", StringComparison.Ordinal)) inst = inst[..^2];
                return pnp.TryGetValue(inst, out var n) ? n : null;
            }

            var status = new Dictionary<int, bool>();
            var data = new Dictionary<int, byte[]>();
            var thr = new Dictionary<int, byte[]>();
            using (var rows = Query(@"root\wmi", "SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus"))
                if (rows is not null)
                    foreach (ManagementObject o in rows)
                        using (o)
                            if (Number(o) is { } n) status[n] = o["PredictFailure"] is true;
            using (var rows = Query(@"root\wmi", "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData"))
                if (rows is not null)
                    foreach (ManagementObject o in rows)
                        using (o)
                            if (Number(o) is { } n && o["VendorSpecific"] is byte[] b) data[n] = b;
            using (var rows = Query(@"root\wmi", "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictThresholds"))
                if (rows is not null)
                    foreach (ManagementObject o in rows)
                        using (o)
                            if (Number(o) is { } n && o["VendorSpecific"] is byte[] b) thr[n] = b;
            foreach (var n in status.Keys.Union(data.Keys))
                map[n] = new WmiSmart(status.TryGetValue(n, out var p) ? p : null, data.GetValueOrDefault(n), thr.GetValueOrDefault(n));
        }
        catch
        {
            /* not supported (NVMe) or no rights */
        }

        return map;
    }

    // ---------- Volumes ----------

    /// <summary>Each disk's volumes with their free space (MSFT_Partition + MSFT_Volume), by disk number.</summary>
    private static Dictionary<int, List<VolumeInfo>> ReadVolumes()
    {
        var map = new Dictionary<int, List<VolumeInfo>>();
        try
        {
            var vols = new Dictionary<string, VolumeInfo>(StringComparer.OrdinalIgnoreCase);
            using (var rows = Query(StorageNs, "SELECT Path, DriveLetter, FileSystemLabel, FileSystem, Size, SizeRemaining FROM MSFT_Volume"))
                if (rows is not null)
                    foreach (ManagementObject o in rows)
                        using (o)
                        {
                            var letter = o["DriveLetter"] is char ch && ch != '\0' ? ch.ToString() : o["DriveLetter"] is ushort us && us != 0 ? ((char)us).ToString() : "";
                            vols[Str(o, "Path")] = new VolumeInfo
                            {
                                Letter = letter.ToUpperInvariant(),
                                Label = Str(o, "FileSystemLabel"),
                                FileSystem = Str(o, "FileSystem"),
                                Size = (ulong)(Num(o, "Size") ?? 0),
                                Free = (ulong)(Num(o, "SizeRemaining") ?? 0),
                            };
                        }

            using var parts = Query(StorageNs, "SELECT DiskNumber, AccessPaths FROM MSFT_Partition");
            if (parts is null) return map;
            foreach (ManagementObject o in parts)
                using (o)
                {
                    var n = (int)(Num(o, "DiskNumber") ?? -1);
                    if (n < 0 || o["AccessPaths"] is not string[] paths) continue;
                    foreach (var p in paths)
                        // Small hidden partitions (recovery, EFI) are left out: no letter and under 2 GB.
                        if (vols.TryGetValue(p, out var v) && v.Size > 0 && v.FileSystem.Length > 0 && (v.Letter.Length > 0 || v.Size >= 2UL << 30))
                        {
                            if (!map.TryGetValue(n, out var l)) map[n] = l = [];
                            if (!l.Contains(v)) l.Add(v);
                        }
                }
        }
        catch
        {
            /* no volumes shown */
        }

        return map;
    }
}
