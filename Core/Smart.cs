namespace pxdDiskHealth.Core;

/// <summary>
/// Decodes ATA SMART data (the 512-byte READ DATA / READ THRESHOLDS sectors, also what Windows' FailurePredictData and
/// IOCTL_STORAGE_PREDICT_FAILURE return) and the NVMe health log page, and names every attribute in plain English.
/// </summary>
public static class Smart
{
    /// <summary>Attribute names and what they mean. Ids that matter for the verdict are in <see cref="Watched"/>.</summary>
    public static readonly Dictionary<byte, (string Name, string Meaning)> Names = new()
    {
        [0x01] = ("Read error rate", "Errors while reading the surface. Vendor-specific: on many drives the raw number is huge and normal."),
        [0x02] = ("Throughput performance", "Overall speed of the drive (higher is better)."),
        [0x03] = ("Spin-up time", "How long the platters take to reach full speed."),
        [0x04] = ("Start/stop count", "How many times the motor started and stopped."),
        [0x05] = ("Reallocated sectors", "Bad spots the drive found and swapped for spares. Should be 0; a rising number means the surface or flash is wearing out."),
        [0x06] = ("Read channel margin", "Margin of the read channel (rarely used)."),
        [0x07] = ("Seek error rate", "Errors while moving the heads. Vendor-specific raw value."),
        [0x08] = ("Seek time performance", "How fast the heads move (higher is better)."),
        [0x09] = ("Power-on hours", "Total hours the drive has been powered on."),
        [0x0A] = ("Spin retry count", "Times the motor needed more than one try to spin up. Should be 0."),
        [0x0B] = ("Calibration retries", "Times head calibration needed a retry."),
        [0x0C] = ("Power cycles", "How many times the drive was switched on."),
        [0x0D] = ("Soft read errors", "Read errors that were corrected."),
        [0x16] = ("Helium level", "Helium left inside a sealed drive (100 = full)."),
        [0x64] = ("Erase/program cycles", "Flash erase/program cycles (wear)."),
        [0xA8] = ("SATA PHY errors", "Errors on the SATA link."),
        [0xA9] = ("Remaining life", "Percent of rated life left (vendor-specific)."),
        [0xAA] = ("Available reserved space", "Spare flash blocks left for replacing worn ones."),
        [0xAB] = ("Program fail count", "Flash writes that failed."),
        [0xAC] = ("Erase fail count", "Flash erases that failed."),
        [0xAD] = ("Average erase count", "Average wear of the flash blocks."),
        [0xAE] = ("Unexpected power loss", "Times power was cut without a clean shutdown."),
        [0xAF] = ("Program fail count (chip)", "Flash writes that failed in the worst chip."),
        [0xB0] = ("Erase fail count (chip)", "Flash erases that failed in the worst chip."),
        [0xB1] = ("Wear leveling count", "Flash wear. The current value is the percent of life left on many SSDs."),
        [0xB2] = ("Used reserved blocks (chip)", "Spare blocks used up in the worst chip."),
        [0xB3] = ("Used reserved blocks", "Spare blocks used up so far."),
        [0xB4] = ("Unused reserved blocks", "Spare blocks still available."),
        [0xB5] = ("Program fail count (total)", "Flash writes that failed."),
        [0xB6] = ("Erase fail count (total)", "Flash erases that failed."),
        [0xB7] = ("Runtime bad blocks", "Blocks that went bad while in use (or SATA speed drops, by vendor)."),
        [0xB8] = ("End-to-end errors", "Data that got damaged inside the drive on its way to or from the cache. Should be 0."),
        [0xBB] = ("Reported uncorrectable errors", "Errors the drive could not fix with its error correction. Should be 0."),
        [0xBC] = ("Command timeouts", "Operations that timed out, often a power or cable problem."),
        [0xBD] = ("High fly writes", "Writes made while the head flew too high."),
        [0xBE] = ("Airflow temperature", "Temperature of the air inside the drive."),
        [0xBF] = ("Shock errors", "Errors caused by knocks or vibration."),
        [0xC0] = ("Emergency retracts", "Times the heads were parked because power was cut."),
        [0xC1] = ("Load/unload cycles", "Times the heads were parked and unparked."),
        [0xC2] = ("Temperature", "Current temperature of the drive."),
        [0xC3] = ("Hardware ECC recovered", "Errors fixed by error correction (vendor-specific)."),
        [0xC4] = ("Reallocation events", "Times the drive moved data off a bad spot."),
        [0xC5] = ("Pending sectors", "Spots that couldn't be read and are waiting to be replaced. Should be 0: data there may already be lost."),
        [0xC6] = ("Uncorrectable sectors", "Spots the drive's own scan couldn't read or fix. Should be 0."),
        [0xC7] = ("Cable (CRC) errors", "Data damaged on the cable between drive and PC. Usually a loose or poor SATA cable, not the drive."),
        [0xC8] = ("Write error rate", "Errors while writing."),
        [0xC9] = ("Soft read error rate", "Read errors that were corrected (or off-track errors)."),
        [0xCA] = ("Percent lifetime used", "Flash life used (Crucial / Micron), or data address mark errors on hard drives."),
        [0xCB] = ("Run out cancel", "ECC errors (vendor-specific)."),
        [0xCC] = ("Soft ECC correction", "Errors fixed by software error correction."),
        [0xCD] = ("Thermal asperity rate", "Errors caused by heat on the surface."),
        [0xCE] = ("Flying height", "How high the heads fly above the platters."),
        [0xCF] = ("Spin high current", "Current needed to spin up."),
        [0xD0] = ("Spin buzz", "Retries to spin up the motor."),
        [0xD2] = ("Vibration during write", "Vibration noticed while writing."),
        [0xD4] = ("Shock during write", "Shocks noticed while writing."),
        [0xDC] = ("Disk shift", "How far the platters have shifted (knocks, drops)."),
        [0xDD] = ("Shock errors", "Errors caused by knocks or vibration."),
        [0xDE] = ("Loaded hours", "Hours the heads were loaded."),
        [0xDF] = ("Load retries", "Times loading the heads needed a retry."),
        [0xE0] = ("Load friction", "Friction when loading the heads."),
        [0xE1] = ("Load/unload cycles", "Head load cycles (or host writes on some SSDs)."),
        [0xE2] = ("Load-in time", "Time spent loading the heads (or media wear on some SSDs)."),
        [0xE3] = ("Torque amplification", "Extra force needed to spin the platters."),
        [0xE4] = ("Power-off retracts", "Times the heads were parked at power-off."),
        [0xE6] = ("Head amplitude / life curve", "Head signal strength (or drive life curve on some SSDs)."),
        [0xE7] = ("SSD life left", "Percent of the SSD's rated life left (or temperature on some hard drives)."),
        [0xE8] = ("Endurance remaining", "Spare space or endurance left (vendor-specific)."),
        [0xE9] = ("Media wearout indicator", "Flash wear; the current value counts down from 100."),
        [0xEA] = ("Average/maximum erase count", "Flash erase counts (vendor-specific)."),
        [0xEB] = ("Good block count", "Good flash blocks (vendor-specific)."),
        [0xF0] = ("Head flying hours", "Hours the heads were flying (or transfer errors on some drives)."),
        [0xF1] = ("Total host writes", "Data written by the PC (units are vendor-specific)."),
        [0xF2] = ("Total host reads", "Data read by the PC (units are vendor-specific)."),
        [0xF3] = ("Total host writes (high)", "Upper part of the host-writes counter."),
        [0xF4] = ("Total host reads (high)", "Upper part of the host-reads counter."),
        [0xF5] = ("Remaining life", "Flash life left (vendor-specific)."),
        [0xF6] = ("Cumulative host writes", "Data written by the PC (vendor-specific)."),
        [0xF9] = ("NAND writes", "Data written to the flash, in GiB."),
        [0xFA] = ("Read error retries", "Times a read needed a retry."),
        [0xFE] = ("Free fall protection", "Times the drive parked its heads because it was falling."),
    };

    /// <summary>Attributes whose raw count should be 0: any count is a Caution (CrystalDiskInfo's rule, plus 0A and BB).</summary>
    public static readonly byte[] Watched = [0x05, 0x0A, 0xBB, 0xC5, 0xC6];

    /// <summary>SSD attributes whose current (normalized) value is the percent of life left, in order of trust.</summary>
    public static readonly byte[] LifeIds = [0xE7, 0xA9, 0xE9, 0xB1, 0xCA, 0xAD];

    public static string NameOf(byte id) => Names.TryGetValue(id, out var n) ? n.Name : $"Vendor-specific ({id:X2})";

    /// <summary>
    /// Reads the 30 attribute slots of a SMART READ DATA sector (offset 2, 12 bytes each) and, when given, the matching
    /// thresholds sector. Empty slots (id 0) are skipped.
    /// </summary>
    public static List<SmartAttribute> Parse(byte[]? data, byte[]? thresholds = null)
    {
        var list = new List<SmartAttribute>();
        if (data is null || data.Length < 362)
            return list;
        var limits = new Dictionary<byte, int>();
        if (thresholds is { Length: >= 362 })
            for (var i = 0; i < 30; i++)
            {
                var o = 2 + i * 12;
                if (thresholds[o] != 0) limits[thresholds[o]] = thresholds[o + 1];
            }

        for (var i = 0; i < 30; i++)
        {
            var o = 2 + i * 12;
            var id = data[o];
            if (id == 0) continue;
            var raw = new byte[6];
            Array.Copy(data, o + 5, raw, 0, 6);
            ulong value = 0;
            for (var b = 5; b >= 0; b--) value = (value << 8) | raw[b];
            var a = new SmartAttribute
            {
                Id = id,
                Name = NameOf(id),
                Meaning = Names.TryGetValue(id, out var n) ? n.Meaning : "Specific to this drive's maker.",
                Current = data[o + 3],
                Worst = data[o + 4],
                Threshold = limits.TryGetValue(id, out var t) ? t : -1,
                Raw = value,
                RawBytes = raw,
            };
            a.Display = Display(a);
            a.Status = StatusOf(a);
            list.Add(a);
        }

        return list;
    }

    /// <summary>The low 32 bits of the raw value: the count on drives that pack extra data in the upper bytes.</summary>
    public static long Count(SmartAttribute a) => (long)(a.Raw & 0xFFFFFFFF);

    public static string Display(SmartAttribute a) => a.Id switch
    {
        0x09 => $"{Count(a):N0} h",
        0xC2 or 0xBE => $"{a.RawBytes[0]} °C",
        0xE7 when a.RawBytes[0] is > 10 and < 90 && a.Current > 100 => $"{a.RawBytes[0]} °C",
        _ => Count(a).ToString("N0"),
    };

    /// <summary>
    /// An attribute at or below its failure threshold is Bad; a watched count above 0 is Caution; cable errors are a Note.
    /// </summary>
    public static Level StatusOf(SmartAttribute a)
    {
        if (a.Threshold > 0 && a.Current > 0 && a.Current <= a.Threshold)
            return Level.Bad;
        if (Watched.Contains(a.Id) && Count(a) > 0)
            return Level.Caution;
        if (a.Id is 0xC7 or 0xC4 && Count(a) > 0)
            return Level.Note;
        return Level.Info;
    }

    public static SmartAttribute? Find(IEnumerable<SmartAttribute> list, byte id) => list.FirstOrDefault(a => a.Id == id);

    /// <summary>Fills power-on hours, cycles, temperature and SSD life from the attributes (where not already known).</summary>
    public static void Apply(DiskInfo d)
    {
        var s = d.Smart;
        if (s.Count == 0) return;
        if (Find(s, 0x09) is { } poh) d.PowerOnHours ??= Count(poh);
        if (Find(s, 0x0C) is { } pc) d.PowerCycles ??= Count(pc);
        if (Find(s, 0xC0) is { } ret && d.Media != "SSD") d.UnsafeShutdowns ??= Count(ret);
        if (Find(s, 0xAE) is { } upl) d.UnsafeShutdowns ??= Count(upl);
        if (Find(s, 0xC1) is { } lu) d.LoadUnloadCycles ??= Count(lu);
        var temp = Find(s, 0xC2) ?? Find(s, 0xBE);
        if (temp is not null && temp.RawBytes[0] is > 0 and < 120) d.TemperatureC ??= temp.RawBytes[0];
        if (d.Media != "HDD")
            foreach (var id in LifeIds)
                if (Find(s, id) is { Current: > 0 and <= 100 } life)
                {
                    d.LifeLeft = life.Current;
                    break;
                }
    }

    // ---------- NVMe ----------

    /// <summary>Decodes the 512-byte NVMe SMART / Health Information log (log page 02h). Null when too short or empty.</summary>
    public static NvmeHealth? ParseNvme(byte[]? log)
    {
        if (log is null || log.Length < 512 || log.All(b => b == 0))
            return null;
        double U128(int o) => BitConverter.ToUInt64(log, o) + BitConverter.ToUInt64(log, o + 8) * 18446744073709551616.0;
        var kelvin = BitConverter.ToUInt16(log, 1);
        var h = new NvmeHealth
        {
            CriticalWarning = log[0],
            TemperatureC = kelvin > 0 ? kelvin - 273 : 0,
            AvailableSpare = log[3],
            SpareThreshold = log[4],
            PercentUsed = log[5],
            DataUnitsRead = U128(32),
            DataUnitsWritten = U128(48),
            HostReads = U128(64),
            HostWrites = U128(80),
            BusyMinutes = U128(96),
            PowerCycles = U128(112),
            PowerOnHours = U128(128),
            UnsafeShutdowns = U128(144),
            MediaErrors = U128(160),
            ErrorLogEntries = U128(176),
            WarningTempMinutes = BitConverter.ToUInt32(log, 192),
            CriticalTempMinutes = BitConverter.ToUInt32(log, 196),
        };
        for (var i = 0; i < 8; i++)
        {
            var k = BitConverter.ToUInt16(log, 200 + i * 2);
            if (k > 0) h.Sensors.Add(k - 273);
        }

        return h;
    }

    /// <summary>Copies the NVMe log's numbers onto the drive.</summary>
    public static void Apply(DiskInfo d, NvmeHealth h)
    {
        d.Nvme = h;
        if (h.TemperatureC is > -40 and < 150) d.TemperatureC = h.TemperatureC;
        d.PowerOnHours = (long)h.PowerOnHours;
        d.PowerCycles = (long)h.PowerCycles;
        d.UnsafeShutdowns = (long)h.UnsafeShutdowns;
        d.PercentUsed = h.PercentUsed;
        d.BytesRead = h.BytesRead;
        d.BytesWritten = h.BytesWritten;
        if (d.Media.Length == 0) d.Media = "SSD";
    }

    /// <summary>The NVMe critical-warning bits in plain English, with how much each matters.</summary>
    public static IEnumerable<Finding> CriticalWarnings(byte w)
    {
        if ((w & 0x01) != 0) yield return new(Level.Bad, "The drive's spare space has dropped below its safe level (NVMe critical warning).");
        if ((w & 0x02) != 0) yield return new(Level.Caution, "The drive is past its temperature limit (NVMe critical warning).");
        if ((w & 0x04) != 0) yield return new(Level.Bad, "The drive reports its reliability is degraded by media or internal errors (NVMe critical warning).");
        if ((w & 0x08) != 0) yield return new(Level.Bad, "The drive has switched itself to read-only to protect your data (NVMe critical warning).");
        if ((w & 0x10) != 0) yield return new(Level.Caution, "The drive's power-loss backup has failed (NVMe critical warning).");
        if ((w & 0x20) != 0) yield return new(Level.Bad, "The drive's persistent memory has become read-only (NVMe critical warning).");
    }
}
