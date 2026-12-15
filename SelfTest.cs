using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using pxdDiskHealth.Core;
using pxdDiskHealth.Views;

namespace pxdDiskHealth;

/// <summary>
/// --self-test DIR [--sample]: checks the SMART and NVMe decoders and the Good / Caution / Bad rules with canned data
/// (good, caution and bad drives of each kind), reads this PC's drives (read only; skipped with --sample), renders the
/// window to PNGs on the headless platform (nothing on screen), and checks the window placement, single instance and
/// update-before-start. --sample = README screenshots from made-up drives. Exit code 0 = all passed.
/// </summary>
internal static class SelfTest
{
    public static string? Dir { get; set; }
    public static bool Sample { get; set; }
    public static int ExitCode { get; private set; } = 1;

    private static readonly StringBuilder R = new();
    private static int _failed;

    private static void Check(string name, bool ok, string? detail = null)
    {
        R.AppendLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail is null ? "" : ": " + detail)}");
        if (!ok) _failed++;
    }

    public static async Task RunAsync()
    {
        R.AppendLine($"pxd Disk Health {typeof(SelfTest).Assembly.GetName().Version?.ToString(3)} self-test, {DateTime.Now:yyyy-MM-dd HH:mm}");
        R.AppendLine($"Elevated: {Scanner.IsElevated}");
        R.AppendLine();
        try
        {
            Decoders();
            Rules();
            if (!Sample) RealScan();
            await Render();
            await Placement();
            var feedback = Feedback.SelfTest(Dir!);
            Check("Send feedback: window drawn, ticket sent to a stand-in desk", feedback.Ok, feedback.Detail);
            SingleInstanceCheck();
            await UpdateChecks();
        }
        catch (Exception ex)
        {
            Check("no crash", false, ex.ToString());
        }

        R.AppendLine();
        R.AppendLine(_failed == 0 ? "RESULT: all checks passed" : $"RESULT: {_failed} check(s) FAILED");
        ExitCode = _failed == 0 ? 0 : 1;
        await File.WriteAllTextAsync(Path.Combine(Dir!, "report.txt"), R.ToString());
    }

    // ---------- Canned data ----------

    /// <summary>A SMART READ DATA sector: (id, current, worst, raw) in the 30 slots.</summary>
    internal static byte[] SmartSector(params (byte Id, int Cur, int Worst, ulong Raw)[] attrs)
    {
        var b = new byte[512];
        b[0] = 0x10;
        for (var i = 0; i < attrs.Length; i++)
        {
            var o = 2 + i * 12;
            b[o] = attrs[i].Id;
            b[o + 1] = 0x33;
            b[o + 3] = (byte)attrs[i].Cur;
            b[o + 4] = (byte)attrs[i].Worst;
            for (var k = 0; k < 6; k++) b[o + 5 + k] = (byte)(attrs[i].Raw >> (8 * k));
        }

        return b;
    }

    /// <summary>A SMART READ THRESHOLDS sector.</summary>
    internal static byte[] ThresholdSector(params (byte Id, int Thr)[] t)
    {
        var b = new byte[512];
        b[0] = 0x10;
        for (var i = 0; i < t.Length; i++)
        {
            b[2 + i * 12] = t[i].Id;
            b[2 + i * 12 + 1] = (byte)t[i].Thr;
        }

        return b;
    }

    /// <summary>An NVMe health log page.</summary>
    internal static byte[] NvmeLog(byte warning = 0, int tempC = 38, int spare = 100, int spareThr = 10, int used = 3, ulong unitsWritten = 41_000_000, ulong unitsRead = 52_000_000,
        ulong cycles = 812, ulong hours = 6_120, ulong unsafeOff = 41, ulong media = 0, ulong errLog = 0, uint warnMin = 0)
    {
        var b = new byte[512];
        b[0] = warning;
        BitConverter.GetBytes((ushort)(tempC + 273)).CopyTo(b, 1);
        b[3] = (byte)spare;
        b[4] = (byte)spareThr;
        b[5] = (byte)used;
        BitConverter.GetBytes(unitsRead).CopyTo(b, 32);
        BitConverter.GetBytes(unitsWritten).CopyTo(b, 48);
        BitConverter.GetBytes(unitsRead * 9).CopyTo(b, 64);
        BitConverter.GetBytes(unitsWritten * 7).CopyTo(b, 80);
        BitConverter.GetBytes(hours / 3).CopyTo(b, 96);
        BitConverter.GetBytes(cycles).CopyTo(b, 112);
        BitConverter.GetBytes(hours).CopyTo(b, 128);
        BitConverter.GetBytes(unsafeOff).CopyTo(b, 144);
        BitConverter.GetBytes(media).CopyTo(b, 160);
        BitConverter.GetBytes(errLog).CopyTo(b, 176);
        BitConverter.GetBytes(warnMin).CopyTo(b, 192);
        BitConverter.GetBytes((ushort)(tempC + 273)).CopyTo(b, 200);
        BitConverter.GetBytes((ushort)(tempC + 273 + 6)).CopyTo(b, 202);
        return b;
    }

    private static byte[] HddThresholds() => ThresholdSector((0x01, 6), (0x03, 0), (0x05, 36), (0x07, 30), (0x0A, 97), (0xBB, 0), (0xC5, 0), (0xC6, 0), (0xC7, 0));

    private static byte[] HddData(ulong realloc = 0, ulong pending = 0, ulong offline = 0, ulong crc = 0, int reallocCur = 100, int temp = 34, ulong hours = 21_400) => SmartSector(
        (0x01, 117, 99, 158_331_664), (0x03, 92, 91, 0), (0x04, 100, 100, 1_204), (0x05, reallocCur, reallocCur, realloc), (0x07, 83, 60, 214_558_103), (0x09, 76, 76, hours),
        (0x0A, 100, 100, 0), (0x0C, 100, 100, 1_198), (0xBB, 100, 100, 0), (0xBC, 100, 100, 0), (0xBE, 100 - temp, 55, (ulong)temp | (24UL << 16) | (41UL << 24)), (0xC1, 91, 91, 18_220),
        (0xC2, temp, 45, (ulong)temp), (0xC5, 100, 100, pending), (0xC6, 100, 100, offline), (0xC7, 200, 200, crc), (0xF0, 100, 253, 20_100), (0xF1, 100, 253, 61_224_330_112), (0xF2, 100, 253, 98_336_101_220));

    private static byte[] SsdData(int lifeLeft = 97, ulong realloc = 0) => SmartSector(
        (0x05, 100, 100, realloc), (0x09, 99, 99, 9_820), (0x0C, 99, 99, 1_402), (0xAB, 100, 100, 0), (0xAC, 100, 100, 0), (0xAD, lifeLeft, lifeLeft, 45),
        (0xAE, 100, 100, 77), (0xB4, 100, 100, 2_401), (0xBB, 100, 100, 0), (0xC2, 66, 52, 34), (0xC4, 100, 100, 0), (0xC5, 100, 100, 0), (0xC6, 100, 100, 0),
        (0xC7, 100, 100, 0), (0xCA, lifeLeft, lifeLeft, (ulong)(100 - lifeLeft)), (0xE9, lifeLeft, lifeLeft, 0), (0xF1, 100, 100, 18_331_220_118));

    private static DiskInfo Drive(int n, string model, string media, string bus, ulong size, string serial, string fw) => new()
    {
        Number = n, Model = model, Media = media, Bus = bus, Size = size, Serial = serial, Firmware = fw, WindowsHealth = "Healthy", OperationalStatus = ["OK"],
    };

    private static DiskInfo WithSmart(DiskInfo d, byte[] data, byte[]? thr, bool? predict = false)
    {
        d.Smart = Smart.Parse(data, thr);
        d.SmartHasThresholds = thr is not null;
        d.PredictFailure = predict;
        d.Sources.Add("SMART (drive)");
        Smart.Apply(d);
        return d;
    }

    private static DiskInfo WithNvme(DiskInfo d, byte[] log)
    {
        Smart.Apply(d, Smart.ParseNvme(log)!);
        d.Sources.Add("NVMe health log");
        return d;
    }

    private static VolumeInfo Vol(string letter, string label, double sizeGb, double freeGb) => new()
    {
        Letter = letter, Label = label, FileSystem = "NTFS", Size = (ulong)(sizeGb * 1024 * 1024 * 1024), Free = (ulong)(freeGb * 1024 * 1024 * 1024),
    };

    /// <summary>Made-up drives for the window and the README screenshots (no real models or serials).</summary>
    internal static List<DiskInfo> SampleDisks()
    {
        const ulong tb = 1_000_000_000_000;
        var nvme = WithNvme(Drive(0, "Fakeco NX900 1TB", "SSD", "NVMe", tb, "FKNX0000A1B2C3", "FK10B12"), NvmeLog(tempC: 41, used: 6, hours: 7_412, cycles: 1_380, unsafeOff: 63, unitsWritten: 62_100_000, unitsRead: 81_300_000, errLog: 1_204));
        nvme.Volumes = [Vol("C", "Windows", 930, 412.6)];
        var games = WithNvme(Drive(1, "Fakeco NX500 2TB", "SSD", "NVMe", 2 * tb, "FKNX0000D4E5F6", "FK21A04"), NvmeLog(tempC: 52, used: 93, spare: 14, spareThr: 10, hours: 19_880, cycles: 3_904, unsafeOff: 212, media: 3, unitsWritten: 1_610_000_000, unitsRead: 2_020_000_000, warnMin: 37));
        games.Volumes = [Vol("D", "Games", 1863, 191.2)];
        var hdd = WithSmart(Drive(2, "Fakeco Archive 4TB", "HDD", "SATA", 4 * tb, "FKAR00004G7H8J", "CC43"), HddData(realloc: 24, pending: 2, crc: 7, temp: 39, hours: 31_220), HddThresholds());
        hdd.SpindleRpm = 5_400;
        hdd.Volumes = [Vol("E", "Backup", 3726, 1210.4)];
        var old = WithSmart(Drive(3, "Fakeco Classic 1TB", "HDD", "SATA", tb, "FKCL0000K9L0M1", "SN04"), HddData(realloc: 2_816, pending: 48, offline: 48, reallocCur: 30, hours: 52_904), HddThresholds(), predict: true);
        old.SpindleRpm = 7_200;
        old.WindowsHealth = "Warning";
        old.Volumes = [Vol("F", "Old data", 931, 85.0)];
        var usb = Drive(4, "USB Flash Drive", "", "USB", 64_000_000_000, "", "1.00");
        usb.WindowsHealth = "";
        usb.OperationalStatus = [];
        usb.Volumes = [Vol("G", "STICK", 57.6, 41.1)];
        usb.Sources.Add("Windows storage (MSFT_PhysicalDisk)");
        var all = new List<DiskInfo> { nvme, games, hdd, old, usb };
        foreach (var d in all) Health.Evaluate(d);
        return all;
    }

    // ---------- Decoders ----------

    private static void Decoders()
    {
        R.AppendLine("== SMART and NVMe decoders ==");
        var a = Smart.Parse(HddData(realloc: 24, pending: 2, crc: 7, temp: 39), HddThresholds());
        Check("SMART: 19 attributes read, empty slots skipped", a.Count == 19, a.Count.ToString());
        var re = Smart.Find(a, 0x05)!;
        Check("SMART: 05 named, raw and threshold read", re is { Name: "Reallocated sectors", Raw: 24, Threshold: 36, Current: 100 } && re.Status == Level.Caution, $"{re.Name} {re.Raw} thr {re.Threshold} {re.Status}");
        Check("SMART: C5 pending is Caution, C7 cable errors a Note", Smart.Find(a, 0xC5)!.Status == Level.Caution && Smart.Find(a, 0xC7)!.Status == Level.Note);
        Check("SMART: temperature shows the low byte only", Smart.Find(a, 0xBE)!.Display == "39 °C" && Smart.Find(a, 0xC2)!.Display == "39 °C", Smart.Find(a, 0xBE)!.Display);
        Check("SMART: 48-bit raw value", Smart.Find(a, 0xF1)!.Raw == 61_224_330_112UL);
        Check("SMART: huge vendor raw (01) stays OK", Smart.Find(a, 0x01)!.Status == Level.Info);
        Check("SMART: every attribute has a plain-English name", a.All(x => !x.Name.StartsWith("Vendor", StringComparison.Ordinal) && x.Meaning.Length > 10));
        Check("SMART: unknown id named as vendor-specific", Smart.NameOf(0x99) == "Vendor-specific (99)");
        var failed = Smart.Parse(HddData(realloc: 2_816, reallocCur: 30), HddThresholds());
        Check("SMART: current at or below its threshold is Bad", Smart.Find(failed, 0x05)!.Status == Level.Bad);
        var noThr = Smart.Parse(HddData(realloc: 0));
        Check("SMART: no thresholds sector = threshold unknown (-1), nothing Bad", noThr.All(x => x.Threshold == -1 && x.Status != Level.Bad));
        Check("SMART: short buffer gives no attributes", Smart.Parse(new byte[100]).Count == 0 && Smart.Parse(null).Count == 0);

        var n = Smart.ParseNvme(NvmeLog(warning: 0x04, tempC: 47, spare: 4, spareThr: 10, used: 101, hours: 26_001, cycles: 5_005, media: 12, unitsWritten: 2_000_000_000))!;
        Check("NVMe: temperature from Kelvin", n.TemperatureC == 47 && n.Sensors.SequenceEqual([47, 53]), $"{n.TemperatureC} [{string.Join(",", n.Sensors)}]");
        Check("NVMe: spare, threshold, percentage used", n is { AvailableSpare: 4, SpareThreshold: 10, PercentUsed: 101 });
        Check("NVMe: 128-bit counters", n.PowerOnHours == 26_001 && n.PowerCycles == 5_005 && n.MediaErrors == 12 && Math.Abs(n.BytesWritten - 2_000_000_000d * 512_000) < 1);
        var big = NvmeLog();
        BitConverter.GetBytes(1UL).CopyTo(big, 128 + 8);
        Check("NVMe: upper 64 bits counted", Smart.ParseNvme(big)!.PowerOnHours > 1.8e19);
        Check("NVMe: all-zero or short log is ignored", Smart.ParseNvme(new byte[512]) is null && Smart.ParseNvme(new byte[64]) is null);
        Check("NVMe: critical-warning bits named", Smart.CriticalWarnings(0x3F).Count() == 6 && Smart.CriticalWarnings(0x08).Single().Text.Contains("read-only"));

        var desc = new byte[1024];
        BitConverter.GetBytes(57).CopyTo(desc, 16);
        BitConverter.GetBytes(80).CopyTo(desc, 20);
        BitConverter.GetBytes(90).CopyTo(desc, 24);
        BitConverter.GetBytes(17).CopyTo(desc, 28);
        Encoding.ASCII.GetBytes("Fakeco NX900 1TB").CopyTo(desc, 57);
        Encoding.ASCII.GetBytes("4B2QJXD7").CopyTo(desc, 80);
        Encoding.ASCII.GetBytes("0000_0000_0000_0001.").CopyTo(desc, 90);
        var dd = Native.ParseDescriptor(desc);
        Check("Device descriptor: model, firmware, serial, bus", dd is { Vendor: "", Product: "Fakeco NX900 1TB", Revision: "4B2QJXD7", Serial: "0000_0000_0000_0001", BusType: 17 } && Native.BusName(dd.BusType) == "NVMe",
            $"{dd.Product}|{dd.Revision}|{dd.Serial}|{dd.BusType}");
        Check("Operational status names", Scanner.OpName(5) == "Predictive Failure" && Scanner.OpName(0xD012) == "Transient Error");
        R.AppendLine();
    }

    // ---------- Rules ----------

    private static void Rules()
    {
        R.AppendLine("== Good / Caution / Bad ==");
        DiskInfo E(DiskInfo d)
        {
            Health.Evaluate(d);
            return d;
        }

        string Why(DiskInfo d) => d.Verdict + ": " + string.Join(" | ", d.Findings.Select(f => f.Level + " " + f.Text));
        const ulong tb = 1_000_000_000_000;

        var good = E(WithSmart(Drive(0, "HDD", "HDD", "SATA", tb, "", ""), HddData(), HddThresholds()));
        Check("HDD, clean SMART: Good", good.Verdict == Verdict.Good && good.Findings[0].Text.Contains("SMART attributes"), Why(good));
        Check("HDD: power-on hours and cycles from SMART", good is { PowerOnHours: 21_400, PowerCycles: 1_198, TemperatureC: 34 }, $"{good.PowerOnHours} {good.PowerCycles} {good.TemperatureC}");
        var crc = E(WithSmart(Drive(0, "HDD", "HDD", "SATA", tb, "", ""), HddData(crc: 40), HddThresholds()));
        Check("HDD, cable errors only: Good, with a note and cable advice", crc.Verdict == Verdict.Good && crc.Findings.Any(f => f.Level == Level.Note && f.Text.Contains("cable")) && crc.Advice.Any(a => a.Contains("SATA data cable")), Why(crc));
        var caution = E(WithSmart(Drive(0, "HDD", "HDD", "SATA", tb, "", ""), HddData(realloc: 8, pending: 1), HddThresholds()));
        Check("HDD, reallocated + pending sectors: Caution", caution.Verdict == Verdict.Caution && caution.Findings.Count(f => f.Level == Level.Caution) == 2 && caution.Advice[0].StartsWith("Back up"), Why(caution));
        var bad = E(WithSmart(Drive(0, "HDD", "HDD", "SATA", tb, "", ""), HddData(realloc: 3000, pending: 40, offline: 40, reallocCur: 20), HddThresholds(), predict: true));
        Check("HDD, failed attribute + failure predicted: Bad, back up and replace", bad.Verdict == Verdict.Bad && bad.Findings[0].Level == Level.Bad && bad.Advice.Any(a => a.StartsWith("Replace")), Why(bad));
        var predicted = E(WithSmart(Drive(0, "HDD", "HDD", "SATA", tb, "", ""), HddData(), null, predict: true));
        Check("Failure predicted alone: Bad", predicted.Verdict == Verdict.Bad);
        var hot = E(WithSmart(Drive(0, "HDD", "HDD", "SATA", tb, "", ""), HddData(temp: 58), HddThresholds()));
        Check("HDD at 58 °C: Caution, cooling advice", hot.Verdict == Verdict.Caution && hot.Advice.Any(a => a.StartsWith("Cool it down")), Why(hot));
        var ssdOk = E(WithSmart(Drive(0, "SSD", "SSD", "SATA", tb, "", ""), SsdData(), null));
        Check("SATA SSD, 97 % life left: Good", ssdOk.Verdict == Verdict.Good && ssdOk.LifeLeft == 97, Why(ssdOk));
        var ssdWorn = E(WithSmart(Drive(0, "SSD", "SSD", "SATA", tb, "", ""), SsdData(lifeLeft: 8), null));
        Check("SATA SSD, 8 % life left: Caution", ssdWorn.Verdict == Verdict.Caution && ssdWorn.Findings.Any(f => f.Text.Contains("8 %")), Why(ssdWorn));

        var nGood = E(WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog()));
        Check("NVMe, clean log: Good", nGood.Verdict == Verdict.Good && nGood is { TemperatureC: 38, PowerOnHours: 6_120, PercentUsed: 3 }, Why(nGood));
        var nErrLog = E(WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog(errLog: 900)));
        Check("NVMe, error-log entries only: Good with a note", nErrLog.Verdict == Verdict.Good && nErrLog.Findings.Any(f => f.Level == Level.Note), Why(nErrLog));
        var nCaution = E(WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog(used: 92, media: 3, spare: 18, spareThr: 10)));
        Check("NVMe, 92 % used + media errors + low spare: Caution", nCaution.Verdict == Verdict.Caution && nCaution.Findings.Count(f => f.Level == Level.Caution) == 3, Why(nCaution));
        var nBad = E(WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog(warning: 0x04, spare: 4, spareThr: 10)));
        Check("NVMe, reliability warning + spare below threshold: Bad", nBad.Verdict == Verdict.Bad && nBad.Findings.Count(f => f.Level == Level.Bad) == 2, Why(nBad));
        var nRo = E(WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog(warning: 0x08)));
        Check("NVMe, read-only: Bad", nRo.Verdict == Verdict.Bad);
        var nWorn = E(WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog(used: 100)));
        Check("NVMe, 100 % used: Bad", nWorn.Verdict == Verdict.Bad);
        var nHot = E(WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog(warning: 0x02, tempC: 79)));
        Check("NVMe, over temperature: Caution (not Bad)", nHot.Verdict == Verdict.Caution, Why(nHot));

        var unhealthy = E(new DiskInfo { Number = 1, Model = "X", WindowsHealth = "Unhealthy" });
        Check("Windows says Unhealthy: Bad", unhealthy.Verdict == Verdict.Bad);
        var warnOnly = E(new DiskInfo { Number = 1, Model = "X", WindowsHealth = "Warning" });
        Check("Windows says Warning: Caution", warnOnly.Verdict == Verdict.Caution);
        var pf = E(new DiskInfo { Number = 1, Model = "X", WindowsHealth = "Healthy", OperationalStatus = ["Predictive Failure"] });
        Check("Predictive Failure status: Bad", pf.Verdict == Verdict.Bad);
        var counters = E(new DiskInfo { Number = 1, Model = "X", WindowsHealth = "Healthy", ReadErrorsTotal = 10, ReadErrorsUncorrected = 2, WriteErrorsTotal = 0, WriteErrorsUncorrected = 0 });
        Check("Uncorrected read errors (reliability counters): Caution", counters.Verdict == Verdict.Caution);
        var unknown = E(new DiskInfo { Number = 4, Model = "USB Flash Drive", Bus = "USB" });
        Check("Nothing readable (USB stick): Unknown, with advice", unknown.Verdict == Verdict.Unknown && unknown.Advice.Any(a => a.Contains("USB")), Why(unknown));
        var winHealthy = E(new DiskInfo { Number = 1, Model = "X", WindowsHealth = "Healthy" });
        Check("Only Windows' Healthy: Good", winHealthy.Verdict == Verdict.Good);
        var sys = WithNvme(Drive(0, "NVMe", "SSD", "NVMe", tb, "", ""), NvmeLog(warning: 0x01));
        sys.Volumes = [Vol(Health.SystemLetter, "Windows", 900, 100)];
        E(sys);
        Check("Bad drive holding Windows: advice says so", sys.Advice.Any(a => a.Contains("holds Windows")));

        var text = Report.Text(SampleDisks(), false);
        Check("Text report: every drive, verdicts, SMART table, admin note", text.Contains("[GOOD]") && text.Contains("[CAUTION]") && text.Contains("[BAD]") && text.Contains("[UNKNOWN]")
                                                                             && text.Contains("Reallocated sectors") && text.Contains("Not run as administrator"));
        File.WriteAllText(Path.Combine(Dir!, "sample-report.txt"), text);
        R.AppendLine();
    }

    // ---------- This PC ----------

    private static void RealScan()
    {
        R.AppendLine("== This PC's drives (read only) ==");
        var sw = Stopwatch.StartNew();
        var disks = Scanner.Scan();
        Check("Drives found", disks.Count > 0, $"{disks.Count} in {sw.Elapsed.TotalSeconds:0.00} s");
        foreach (var d in disks)
        {
            // No serials in the report.
            R.AppendLine($"   Disk {d.Number}: {d.Model} | {d.Media} {d.Bus} | {Report.Size(d.Size)} | {Health.Word(d.Verdict)} | temp {d.TemperatureC?.ToString() ?? "-"} | used {d.PercentUsed?.ToString() ?? "-"} % | " +
                         $"SMART {d.Smart.Count} | NVMe {(d.Nvme is null ? "no" : "yes")} | volumes {string.Join(",", d.Volumes.Select(v => v.Name))} | needs admin: {d.NeedsAdmin.Count}");
            Check($"Disk {d.Number}: has a model, size and verdict with reasons", d.Model.Length > 0 && d.Size > 0 && d.Findings.Count > 0 && d.Advice.Count > 0);
            if (d.Bus == "NVMe")
                Check($"Disk {d.Number}: NVMe health log read (works without administrator rights)", d.Nvme is not null && d.PowerOnHours > 0 && d.TemperatureC is > 0 and < 100);
        }

        Check("Volumes matched to drives", disks.Any(d => d.Volumes.Any(v => v.Letter.Equals(Health.SystemLetter, StringComparison.OrdinalIgnoreCase))));
        if (!Scanner.IsElevated)
            Check("Not elevated: says what needs administrator rights", disks.All(d => d.NeedsAdmin.Count > 0));
        File.WriteAllText(Path.Combine(Dir!, "this-pc-report.txt"), Report.Text(disks, Scanner.IsElevated));
        R.AppendLine();
    }

    // ---------- Window ----------

    private static MainWindow OffScreen(List<DiskInfo>? disks = null, bool elevated = false) => new(disks ?? SampleDisks(), elevated)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Position = new PixelPoint(-30000, -30000),
        ShowActivated = false,
        ShowInTaskbar = false,
    };

    private static async Task Shot(Window w, string file, int? height = null, Action? before = null)
    {
        if (height is { } h && Math.Abs(w.Height - h) > 0.5)
        {
            w.Height = h;
            await Task.Delay(60);
        }

        w.UpdateLayout();
        if (before is not null)
        {
            before();
            await Task.Delay(30);
            w.UpdateLayout();
        }

        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var bmp = new RenderTargetBitmap(new PixelSize((int)w.Width, (int)w.Height));
        bmp.Render(w);
        var dir = Sample ? Path.Combine(Dir!, "screenshots") : Dir!;
        Directory.CreateDirectory(dir);
        bmp.Save(Path.Combine(dir, file), PngBitmapEncoderOptions.Default);
    }

    private static async Task Render()
    {
        R.AppendLine("== Window ==");
        var disks = SampleDisks();
        var w = OffScreen(disks);
        w.Show();
        await Task.Delay(100);
        Check("Lists every drive, opens on the worst one", w.Disks.Count == 5 && w.Selected?.Verdict == Verdict.Bad, w.Selected?.Title);
        Check("Not elevated: the notice offers to restart as administrator", w.NoticeShowing && w.NoticeText.Contains("administrator"));
        await Shot(w, "bad.png", 900);
        w.Select(0);
        await Task.Delay(30);
        Check("Selecting a drive shows it", w.Selected == disks[0]);
        await Shot(w, "overview.png", 900);
        w.Select(1);
        await Task.Delay(30);
        await Shot(w, "nvme-caution.png", 900);
        w.Select(2);
        await Task.Delay(30);
        await Shot(w, "caution.png", 900);
        await Shot(w, "smart.png", 900, w.ScrollToEnd);
        w.Select(4);
        await Task.Delay(30);
        await Shot(w, "unknown.png", 800);
        w.Close();

        var e = OffScreen(SampleDisks(), elevated: true);
        e.Show();
        await Task.Delay(50);
        Check("Elevated: no administrator notice", !e.NoticeShowing);
        e.Close();

        if (!Sample)
        {
            var real = Scanner.Scan();
            var r = OffScreen(real, Scanner.IsElevated);
            r.Show();
            await Task.Delay(50);
            Check("This PC's drives render", r.Disks.Count == real.Count);
            await Shot(r, "this-pc.png", 900);
            r.Close();
        }

        R.AppendLine();
    }

    private static async Task Placement()
    {
        R.AppendLine("== Window placement ==");
        const string key = "selftest";
        var file = Path.Combine(Program.DataFolder, "windows.json");
        if (File.Exists(file)) File.Delete(file);
        var a = OffScreen();
        pxdStandard.pxdChrome.RememberPlacement(a, key);
        a.Show();
        await Task.Delay(50);
        a.Width = 1100;
        a.Height = 700;
        a.Position = new PixelPoint(-29000, -29000);
        a.UpdateLayout();
        await Task.Delay(50);
        a.Close();
        var json = File.Exists(file) ? await File.ReadAllTextAsync(file) : "";
        Check("Placement saved", json.Contains("\"selftest\"") && json.Contains("\"Width\":1100") && json.Contains("\"Height\":700"), json);
        var b = OffScreen();
        pxdStandard.pxdChrome.RememberPlacement(b, key);
        Check("Placement restored (size), off-screen spot ignored", b.Width == 1100 && b.Height == 700 && b.Position == new PixelPoint(-30000, -30000), $"{b.Width}x{b.Height} at {b.Position}");
        Check("Settings live under %APPDATA%\\pxd\\pxdDiskHealth by default", Environment.GetEnvironmentVariable("PXDDH_DATA") is { Length: > 0 }
                                                                              && Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "pxd", Program.AppId).EndsWith(@"pxd\pxdDiskHealth"));
        R.AppendLine();
    }

    private static void SingleInstanceCheck()
    {
        R.AppendLine("== Single instance ==");
        var name = "pxdDiskHealth-selftest-" + Guid.NewGuid().ToString("N")[..8];
        string[]? got = null;
        using var done = new ManualResetEventSlim();
        using (SingleInstance.Listen(name, args => { got = args; done.Set(); }))
        {
            var sent = SingleInstance.Send(name, ["--from-second-start"]);
            done.Wait(3000);
            Check("Second start reaches the running copy", sent && got is ["--from-second-start"], got is null ? "nothing received" : string.Join("|", got));
        }

        R.AppendLine();
    }

    private static async Task UpdateChecks()
    {
        R.AppendLine("== Update before start (local fake release, temp folders) ==");
        foreach (var (name, ok, detail) in await SelfTestUpdate.RunAsync(Dir!))
            Check(name, ok, detail.Length > 0 ? detail : null);
        R.AppendLine();
    }
}
