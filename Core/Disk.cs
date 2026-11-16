namespace pxdDiskHealth.Core;

/// <summary>The overall verdict for a drive.</summary>
public enum Verdict { Good, Caution, Bad, Unknown }

/// <summary>How much a finding matters. Info and Note never change the verdict.</summary>
public enum Level { Info, Note, Caution, Bad }

/// <summary>One reason behind a verdict, in plain English.</summary>
public sealed record Finding(Level Level, string Text);

/// <summary>A volume (drive letter or mount) on a drive, with its free space.</summary>
public sealed class VolumeInfo
{
    public string Letter { get; set; } = "";
    public string Label { get; set; } = "";
    public string FileSystem { get; set; } = "";
    public ulong Size { get; set; }
    public ulong Free { get; set; }
    public double UsedFraction => Size == 0 ? 0 : 1 - (double)Free / Size;
    public string Name => Letter.Length > 0 ? Letter + ":" : Label.Length > 0 ? Label : "(no letter)";
}

/// <summary>Everything read about one physical drive, and the verdict made from it (see <see cref="Health"/>).</summary>
public sealed class DiskInfo
{
    public int Number { get; set; }
    public string Model { get; set; } = "";
    public string Serial { get; set; } = "";
    public string Firmware { get; set; } = "";
    public string Bus { get; set; } = "";
    /// <summary>"SSD", "HDD" or "" when Windows can't tell.</summary>
    public string Media { get; set; } = "";
    public ulong Size { get; set; }
    public int? SpindleRpm { get; set; }

    /// <summary>MSFT_PhysicalDisk.HealthStatus: Healthy, Warning, Unhealthy or Unknown ("" when not read).</summary>
    public string WindowsHealth { get; set; } = "";
    public List<string> OperationalStatus { get; set; } = [];

    public int? TemperatureC { get; set; }
    public int? TemperatureMaxC { get; set; }
    /// <summary>The drive's own warning / critical temperatures, when it reports them.</summary>
    public int? WarnTempC { get; set; }
    public int? CritTempC { get; set; }
    public long? PowerOnHours { get; set; }
    public long? PowerCycles { get; set; }
    public long? UnsafeShutdowns { get; set; }
    /// <summary>Percent of the rated life used (NVMe "percentage used", reliability counter "wear").</summary>
    public int? PercentUsed { get; set; }
    /// <summary>Percent of rated life left, from an ATA SSD attribute (E7, E9, B1, A9, CA).</summary>
    public int? LifeLeft { get; set; }
    public double? BytesRead { get; set; }
    public double? BytesWritten { get; set; }

    public NvmeHealth? Nvme { get; set; }
    public List<SmartAttribute> Smart { get; set; } = [];
    public bool SmartHasThresholds { get; set; }
    public bool? PredictFailure { get; set; }

    public long? ReadErrorsTotal { get; set; }
    public long? ReadErrorsUncorrected { get; set; }
    public long? WriteErrorsTotal { get; set; }
    public long? WriteErrorsUncorrected { get; set; }
    public long? LoadUnloadCycles { get; set; }

    public List<VolumeInfo> Volumes { get; set; } = [];
    /// <summary>What couldn't be read without administrator rights (empty when elevated or nothing was missing).</summary>
    public List<string> NeedsAdmin { get; set; } = [];
    /// <summary>Where the numbers came from (for the details).</summary>
    public List<string> Sources { get; set; } = [];

    // Filled by Health.Evaluate.
    public Verdict Verdict { get; set; } = Verdict.Unknown;
    public List<Finding> Findings { get; set; } = [];
    public List<string> Advice { get; set; } = [];

    public bool IsNvme => Bus.Equals("NVMe", StringComparison.OrdinalIgnoreCase) || Nvme is not null;
    public string Title => $"Disk {Number}: {(Model.Length > 0 ? Model : "Unknown drive")}";
}

/// <summary>NVMe SMART / Health Information log (log page 02h), decoded.</summary>
public sealed class NvmeHealth
{
    public byte CriticalWarning { get; set; }
    public int TemperatureC { get; set; }
    public int AvailableSpare { get; set; }
    public int SpareThreshold { get; set; }
    public int PercentUsed { get; set; }
    public double DataUnitsRead { get; set; }
    public double DataUnitsWritten { get; set; }
    public double HostReads { get; set; }
    public double HostWrites { get; set; }
    public double BusyMinutes { get; set; }
    public double PowerCycles { get; set; }
    public double PowerOnHours { get; set; }
    public double UnsafeShutdowns { get; set; }
    public double MediaErrors { get; set; }
    public double ErrorLogEntries { get; set; }
    public uint WarningTempMinutes { get; set; }
    public uint CriticalTempMinutes { get; set; }
    public List<int> Sensors { get; set; } = [];

    /// <summary>One data unit is 1000 blocks of 512 bytes.</summary>
    public double BytesRead => DataUnitsRead * 512_000;
    public double BytesWritten => DataUnitsWritten * 512_000;
}

/// <summary>One ATA SMART attribute with its plain-English name.</summary>
public sealed class SmartAttribute
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Meaning { get; set; } = "";
    public int Current { get; set; }
    public int Worst { get; set; }
    /// <summary>-1 when the thresholds couldn't be read (they need administrator rights).</summary>
    public int Threshold { get; set; } = -1;
    public ulong Raw { get; set; }
    public byte[] RawBytes { get; set; } = new byte[6];
    public Level Status { get; set; }
    /// <summary>The raw value as people read it (hours, °C, a count).</summary>
    public string Display { get; set; } = "";
    public string Hex => Id.ToString("X2");
}
