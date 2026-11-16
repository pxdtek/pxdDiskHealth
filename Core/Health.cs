namespace pxdDiskHealth.Core;

/// <summary>
/// The rules that turn what was read into Good / Caution / Bad and the reasons why. The PowerShell edition
/// (cli\pxdDiskHealth.ps1, Get-DhVerdict) follows the same rules; keep the two in step.
/// <list type="bullet">
/// <item>Bad: the drive predicts its own failure (SMART), Windows says Unhealthy or Predictive Failure, an attribute is
/// at or below its failure threshold, an NVMe critical warning about spare space, reliability or read-only, spare at
/// or below its threshold, or 100 % of the rated life used.</item>
/// <item>Caution: reallocated, pending or uncorrectable sectors, uncorrectable errors, spin retries, NVMe media errors,
/// spare close to its threshold, 90 % of life used (or 10 % left), uncorrected read/write errors, Windows says Warning
/// or Degraded, or running hot.</item>
/// <item>Notes (no change to the verdict): cable (CRC) errors, many unsafe shutdowns, error-log entries.</item>
/// </list>
/// </summary>
public static class Health
{
    public const int HddHot = 55;
    public const int SsdHot = 70;

    /// <summary>The letter Windows runs from ("C").</summary>
    public static string SystemLetter { get; set; } =
        (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\").TrimEnd('\\', ':') is { Length: 1 } l ? l : "C";

    public static void Evaluate(DiskInfo d)
    {
        var f = new List<Finding>();
        var known = false;

        if (d.PredictFailure == true)
            f.Add(new(Level.Bad, "The drive's own self-check (SMART) predicts it will fail."));
        if (d.PredictFailure.HasValue) known = true;

        switch (d.WindowsHealth)
        {
            case "Unhealthy":
                f.Add(new(Level.Bad, "Windows reports this drive as Unhealthy."));
                known = true;
                break;
            case "Warning":
                f.Add(new(Level.Caution, "Windows reports a warning for this drive."));
                known = true;
                break;
            case "Healthy":
                known = true;
                break;
        }

        foreach (var s in d.OperationalStatus)
            switch (s)
            {
                case "Predictive Failure":
                    f.Add(new(Level.Bad, "Windows reports Predictive Failure: the drive expects to fail soon."));
                    break;
                case "Non-Recoverable Error" or "Error" or "Device Hardware Error":
                    f.Add(new(Level.Bad, $"Windows reports the drive's state as \"{s}\"."));
                    break;
                case "Degraded" or "Lost Communication" or "Transient Error" or "Stressed" or "No Contact":
                    f.Add(new(Level.Caution, $"Windows reports the drive's state as \"{s}\"."));
                    break;
            }

        // NVMe health log.
        if (d.Nvme is { } n)
        {
            known = true;
            f.AddRange(Smart.CriticalWarnings(n.CriticalWarning));
            if (n.SpareThreshold > 0 && n.AvailableSpare <= n.SpareThreshold && (n.CriticalWarning & 0x01) == 0)
                f.Add(new(Level.Bad, $"Spare space is at {n.AvailableSpare} %, at or below the drive's safe level of {n.SpareThreshold} %."));
            else if (n.SpareThreshold > 0 && n.AvailableSpare <= n.SpareThreshold + 10 && n.AvailableSpare > n.SpareThreshold)
                f.Add(new(Level.Caution, $"Spare space is down to {n.AvailableSpare} %, close to the drive's safe level of {n.SpareThreshold} %."));
            if (n.MediaErrors > 0)
                f.Add(new(Level.Caution, $"{n.MediaErrors:N0} media error(s): data the drive could not read back correctly."));
            if (n.ErrorLogEntries > 0 && n.MediaErrors == 0)
                f.Add(new(Level.Note, $"{n.ErrorLogEntries:N0} entries in the drive's error log. Usually harmless (often unsupported commands from software)."));
        }

        // Rated life used (NVMe percentage used, or the reliability counters' wear).
        if (d.PercentUsed is { } used)
        {
            known = true;
            if (used >= 100)
                f.Add(new(Level.Bad, $"{used} % of the drive's rated write endurance is used up."));
            else if (used >= 90)
                f.Add(new(Level.Caution, $"{used} % of the drive's rated write endurance is used."));
        }
        else if (d.LifeLeft is { } left)
        {
            if (left <= 10)
                f.Add(new(left <= 1 ? Level.Bad : Level.Caution, $"Only {left} % of the drive's rated life is left."));
        }

        // ATA SMART attributes.
        if (d.Smart.Count > 0)
        {
            known = true;
            foreach (var a in d.Smart)
            {
                var c = Smart.Count(a);
                if (a.Status == Level.Bad)
                    f.Add(new(Level.Bad, $"\"{a.Name}\" has failed: the drive rates it {a.Current}, at or below its limit of {a.Threshold}."));
                else if (a.Status == Level.Caution)
                    f.Add(new(Level.Caution, a.Id switch
                    {
                        0x05 => $"{c:N0} reallocated sector(s): bad spots the drive has swapped for spares.",
                        0xC5 => $"{c:N0} pending sector(s): spots that couldn't be read and wait to be replaced.",
                        0xC6 => $"{c:N0} uncorrectable sector(s) found by the drive's own scan.",
                        0xBB => $"{c:N0} error(s) the drive could not correct.",
                        0x0A => $"{c:N0} spin-up retries: the motor is struggling to start.",
                        _ => $"\"{a.Name}\" is {c:N0}.",
                    }));
                else if (a.Id == 0xC7 && c > 0)
                    f.Add(new(Level.Note, $"{c:N0} cable (CRC) error(s): usually a loose or poor SATA cable, not the drive."));
            }
        }

        // Windows reliability counters (need administrator rights).
        if (d.ReadErrorsUncorrected is > 0)
            f.Add(new(Level.Caution, $"{d.ReadErrorsUncorrected:N0} uncorrected read error(s) counted by Windows."));
        if (d.WriteErrorsUncorrected is > 0)
            f.Add(new(Level.Caution, $"{d.WriteErrorsUncorrected:N0} uncorrected write error(s) counted by Windows."));
        if (d.ReadErrorsTotal.HasValue || d.WriteErrorsTotal.HasValue) known = true;

        // Heat.
        if (d.TemperatureC is { } t and > 0)
        {
            var hot = d.WarnTempC is > 30 and < 120 ? d.WarnTempC.Value : d.Media == "HDD" ? HddHot : SsdHot;
            if (t >= hot)
                f.Add(new(Level.Caution, $"Running hot: {t} °C (its limit is about {hot} °C)."));
        }

        if (d.UnsafeShutdowns is > 200 && d.PowerCycles is > 0 && d.UnsafeShutdowns > d.PowerCycles / 4)
            f.Add(new(Level.Note, $"{d.UnsafeShutdowns:N0} unsafe shutdowns (power cut or forced off). Shut down normally when you can."));

        d.Verdict = !known ? Verdict.Unknown
            : f.Any(x => x.Level == Level.Bad) ? Verdict.Bad
            : f.Any(x => x.Level == Level.Caution) ? Verdict.Caution
            : Verdict.Good;
        // Worst first; a Good or Unknown drive opens with its summary line.
        d.Findings = f.OrderByDescending(x => x.Level).ToList();
        if (d.Verdict == Verdict.Good)
            d.Findings.Insert(0, new(Level.Info, GoodLine(d)));
        if (d.Verdict == Verdict.Unknown)
            d.Findings.Insert(0, new(Level.Info, "Windows could not read this drive's health. USB enclosures, card readers and some RAID controllers hide it."));
        d.Advice = AdviceFor(d);
    }

    private static string GoodLine(DiskInfo d)
    {
        var what = new List<string>();
        if (d.Nvme is not null) what.Add("NVMe health log");
        if (d.Smart.Count > 0) what.Add("SMART attributes");
        if (d.WindowsHealth.Length > 0) what.Add("Windows' health status");
        if (d.ReadErrorsTotal.HasValue) what.Add("error counters");
        return what.Count == 0 ? "No problems found." : "No problems found in the " + Join(what) + ".";
    }

    private static string Join(List<string> s) => s.Count <= 1 ? string.Concat(s) : string.Join(", ", s.Take(s.Count - 1)) + " and " + s[^1];

    /// <summary>What to do, for the verdict and the particular findings.</summary>
    public static List<string> AdviceFor(DiskInfo d)
    {
        var a = new List<string>();
        switch (d.Verdict)
        {
            case Verdict.Bad:
                a.Add("Back up now: copy anything you can't lose to another drive or to the cloud today.");
                a.Add("Replace this drive soon, and don't store anything new on it.");
                if (d.Volumes.Any(v => v.Letter.Equals(SystemLetter, StringComparison.OrdinalIgnoreCase)))
                    a.Add("It holds Windows: plan to move Windows to the new drive (clone it or reinstall).");
                break;
            case Verdict.Caution:
                a.Add("Back up anything important on this drive now.");
                a.Add("Check it again in a week or two. If the numbers keep rising, replace the drive.");
                break;
            case Verdict.Unknown:
                a.Add("Keep a backup of anything important on it; its health can't be checked from here.");
                a.Add("Connect it directly (SATA or NVMe, not through USB) or run as administrator to see more.");
                break;
            default:
                a.Add("Nothing to do. Keep regular backups anyway: drives can fail without warning.");
                break;
        }

        if (d.Findings.Any(f => f.Text.StartsWith("Running hot", StringComparison.Ordinal)))
            a.Add("Cool it down: check the case fans and airflow, and for an M.2 drive, fit a heatsink.");
        if (d.Findings.Any(f => f.Text.Contains("cable (CRC)", StringComparison.Ordinal)))
            a.Add("Reseat or replace the SATA data cable (and try another port) to stop the cable errors.");
        return a;
    }

    public static string Word(Verdict v) => v switch
    {
        Verdict.Good => "Good",
        Verdict.Caution => "Caution",
        Verdict.Bad => "Bad",
        _ => "Unknown",
    };
}
