using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace pxdDiskHealth.Core;

/// <summary>Plain-text report of every drive (Copy report / Save report, and the self-test).</summary>
public static class Report
{
    public static string Size(double bytes)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB", "PB"];
        var i = 0;
        while (bytes >= 1000 && i < u.Length - 1)
        {
            bytes /= 1000;
            i++;
        }

        return i == 0 ? $"{bytes:0} B" : bytes >= 100 ? $"{bytes:0} {u[i]}" : $"{bytes:0.#} {u[i]}";
    }

    /// <summary>Free space the way Explorer shows it (binary units, labelled GB).</summary>
    public static string Space(double bytes)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (bytes >= 1024 && i < u.Length - 1)
        {
            bytes /= 1024;
            i++;
        }

        return i == 0 ? $"{bytes:0} B" : bytes >= 100 ? $"{bytes:0} {u[i]}" : $"{bytes:0.#} {u[i]}";
    }

    public static string Hours(long h) => h < 48 ? $"{h:N0} h" : $"{h:N0} h ({(h / 24.0 / 365.25 >= 1 ? $"{h / 24.0 / 365.25:0.#} years" : $"{h / 24.0:0} days")})";

    public static string Text(IReadOnlyList<DiskInfo> disks, bool elevated)
    {
        var s = new StringBuilder();
        s.AppendLine($"pxd Disk Health {typeof(Report).Assembly.GetName().Version?.ToString(3)} - {DateTime.Now:yyyy-MM-dd HH:mm}");
        s.AppendLine(elevated ? "Run as administrator: everything readable was read." : "Not run as administrator: some details could not be read (listed per drive).");
        foreach (var d in disks)
        {
            s.AppendLine();
            s.AppendLine($"== {d.Title}  [{Health.Word(d.Verdict).ToUpperInvariant()}]");
            void Row(string k, string? v)
            {
                if (!string.IsNullOrEmpty(v)) s.AppendLine($"   {k,-20} {v}");
            }

            Row("Type", string.Join(", ", new[] { d.Media, d.Bus }.Where(x => x.Length > 0)));
            Row("Size", d.Size > 0 ? Size(d.Size) : null);
            Row("Serial", d.Serial);
            Row("Firmware", d.Firmware);
            Row("Temperature", d.TemperatureC is { } t ? $"{t} °C" : null);
            Row("Power-on time", d.PowerOnHours is { } h ? Hours(h) : null);
            Row("Power cycles", d.PowerCycles?.ToString("N0"));
            Row("Life used", d.PercentUsed is { } u ? $"{u} %" : d.LifeLeft is { } l ? $"{100 - l} %" : null);
            if (d.Nvme is { } n)
            {
                Row("Available spare", $"{n.AvailableSpare} % (safe level {n.SpareThreshold} %)");
                Row("Media errors", n.MediaErrors.ToString("N0"));
                Row("Critical warning", n.CriticalWarning == 0 ? "none" : $"0x{n.CriticalWarning:X2}");
                Row("Data written", Size(n.BytesWritten));
                Row("Data read", Size(n.BytesRead));
                Row("Unsafe shutdowns", n.UnsafeShutdowns.ToString("N0"));
            }

            Row("Read errors", d.ReadErrorsTotal.HasValue ? $"{d.ReadErrorsTotal:N0} ({d.ReadErrorsUncorrected ?? 0:N0} uncorrected)" : null);
            Row("Write errors", d.WriteErrorsTotal.HasValue ? $"{d.WriteErrorsTotal:N0} ({d.WriteErrorsUncorrected ?? 0:N0} uncorrected)" : null);
            foreach (var v in d.Volumes)
                Row("Volume " + v.Name, $"{Space(v.Free)} free of {Space(v.Size)} ({v.FileSystem}{(v.Label.Length > 0 ? ", " + v.Label : "")})");
            s.AppendLine("   Why:");
            foreach (var f in d.Findings)
                s.AppendLine($"     - [{f.Level}] {f.Text}");
            s.AppendLine("   What to do:");
            foreach (var a in d.Advice)
                s.AppendLine($"     - {a}");
            if (d.NeedsAdmin.Count > 0)
                s.AppendLine("   Needs administrator: " + string.Join("; ", d.NeedsAdmin));
            if (d.Smart.Count > 0)
            {
                s.AppendLine("   SMART attributes:");
                s.AppendLine($"     {"ID",-3} {"Attribute",-30} {"Cur",4} {"Wst",4} {"Thr",4}  Raw");
                foreach (var a in d.Smart)
                    s.AppendLine($"     {a.Hex,-3} {a.Name,-30} {a.Current,4} {a.Worst,4} {(a.Threshold < 0 ? "-" : a.Threshold.ToString()),4}  {a.Display}{(a.Status >= Level.Caution ? "  <-- " + a.Status : "")}");
            }
        }

        return s.ToString();
    }
}

/// <summary>Starting an elevated copy of the app (the Windows prompt asks first).</summary>
public static class Elevation
{
    /// <summary>Null when the elevated copy started; otherwise why not ("cancelled" when the prompt was declined).</summary>
    public static string? RestartElevated()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "pxdDiskHealth.exe"),
                Arguments = "--elevated",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            });
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "cancelled";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
