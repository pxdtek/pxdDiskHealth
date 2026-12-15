# pxd Disk Health

Every drive in your PC with a clear verdict: **Good**, **Caution** or **Bad**, the reasons in plain English, and what to do about it. Like CrystalDiskInfo, without the jargon: model, serial, bus, size, firmware, SSD or HDD, temperature, power-on hours, power cycles, SSD wear and spare, reallocated / pending / uncorrectable sectors, read/write and cable errors, NVMe critical warnings and media errors, and the free space on each of the drive's volumes.

<p align="center">
  <img src="docs/screenshots/overview.png" width="760" alt="pxd Disk Health under the dark pxd title bar: five drives down the left with Good, Caution, Bad and Unknown pills, temperatures and life used; on the right an NVMe drive rated Good with 94 % life left, why, what to do, tiles for temperature, power-on hours, power cycles, life used, spare, media errors and data written, its C: volume's free space and the NVMe health log">
</p>

## Features

- **A verdict per drive, with the why:** Good, Caution, Bad, or Unknown when Windows can't read the drive (USB enclosures, card readers and some RAID controllers hide it). Every reason is a sentence, not a hex code.
- **What to do:** Caution means back up what matters now and check again soon; Bad means back up today and replace the drive (and, if it holds Windows, plan the move). Running hot gets cooling advice; cable (CRC) errors get "reseat or replace the SATA cable".
- **NVMe drives:** the full health log straight from the drive, **without administrator rights**: critical warnings, temperature and sensors, available spare and its threshold, percentage used, data written and read, power cycles, power-on hours, unsafe shutdowns, media errors, error-log entries and time spent too hot.
- **SATA / ATA drives:** every SMART attribute with its plain-English name and meaning (hover a name), current / worst / limit / raw value and a status. Reallocated, pending and uncorrectable sectors, uncorrectable errors and spin retries are flagged; an attribute at or below its limit means the drive itself says it failed.
- **Windows' own view too:** the storage health status and operational status, and (as administrator) the reliability counters: read and write errors, corrected and uncorrected, wear, highest temperature.
- **Volumes:** each volume on the drive with a bar and the free space; nearly full volumes are called out.
- **Works without administrator rights** and says exactly what it couldn't read; **Restart as administrator** reads the rest (error counters, SATA SMART attributes and thresholds).
- **Copy report / Save report:** every drive as plain text, for a ticket or a forum post.
- **Read only:** it never writes to a drive or changes a setting.
- **Send feedback** from the sidebar: report a problem, ask a question or suggest an idea without leaving the app. You get a ticket number and a page to follow it, plus an answer by email if you leave an address. Diagnostic info (app version, system, whether it runs as administrator, and its settings) is included only if you leave it ticked, and you can read it first.
- **pxd standard:** dark pxd title bar, remembers its window, one copy at a time, installed and kept up to date by **[pxd Toolkit](https://github.com/pxdtek/pxdToolkit)**.

| Caution: a worn NVMe drive | Bad: a failing hard drive |
| --- | --- |
| <img src="docs/screenshots/nvme-caution.png" width="420" alt="An NVMe drive rated Caution: spare space down to 14 %, 3 media errors and 93 % of its endurance used; back up and check again"> | <img src="docs/screenshots/bad.png" width="420" alt="A hard drive rated Bad: SMART predicts failure, Reallocated sectors failed, 48 pending and 48 uncorrectable sectors; back up now and replace it"> |
| **SMART attributes** | **Caution: reallocated sectors and cable errors** |
| <img src="docs/screenshots/smart.png" width="420" alt="The SMART attribute table of a hard drive: id, plain-English name, current, worst, limit, raw value and status, with reallocated and pending sectors marked Caution and cable errors marked Note"> | <img src="docs/screenshots/caution.png" width="420" alt="A hard drive rated Caution: 24 reallocated and 2 pending sectors, and 7 cable errors with advice to reseat the SATA cable"> |

## PowerShell edition (nothing to install)

```powershell
irm pxdtek.com/dh | iex
```

A console version in [cli/pxdDiskHealth.ps1](cli/pxdDiskHealth.ps1) that runs in memory on any PC (Windows PowerShell 5.1 or PowerShell 7, also as SYSTEM). It's also in the pxd Toolkit console (`irm pxdtek.com/tk | iex`). It follows the same rules as the app: a table of every drive with its verdict, then a number for a drive's reasons, what to do, its numbers, volumes and SMART attributes. **S** saves a text report, **A** restarts it as administrator. It saves nothing unless you save a report, and the driver calls are built in memory (no Add-Type, no temp files).

With parameters:

```powershell
& ([scriptblock]::Create((irm pxdtek.com/dh))) -List                 # every drive with its details, then exit
& ([scriptblock]::Create((irm pxdtek.com/dh))) -List -Disk 1         # one drive
& ([scriptblock]::Create((irm pxdtek.com/dh))) -Report health.txt    # save a text report, then exit
& ([scriptblock]::Create((irm pxdtek.com/dh))) -Sample               # made-up drives: see what Caution and Bad look like
& ([scriptblock]::Create((irm pxdtek.com/dh))) -SelfTest             # check the decoders and rules with canned data
```

## What needs administrator rights

| | Without | As administrator |
| --- | --- | --- |
| Model, serial, firmware, bus, size, SSD/HDD | Yes | Yes |
| Windows' health status | Yes | Yes |
| NVMe health log (wear, spare, temperature, errors, hours) | Yes | Yes |
| Volumes and free space | Yes | Yes |
| Read / write error counters (Windows reliability counters) | No | Yes |
| SATA SMART attributes and their limits | Only if the driver offers them | Yes |

## How the verdict is made

- **Bad:** the drive predicts its own failure (SMART), Windows says Unhealthy or Predictive Failure, an attribute is at or below its failure limit, an NVMe critical warning about spare space, reliability or read-only mode, spare at or below its threshold, or 100 % of the rated endurance used.
- **Caution:** reallocated, pending or uncorrectable sectors, uncorrectable errors, spin-up retries, NVMe media errors, spare within 10 points of its threshold, 90 % of the endurance used (or 10 % life left), uncorrected read/write errors, Windows says Warning or Degraded, or running hot (the drive's own limit, else 55 °C for hard drives and 70 °C for SSDs).
- **Notes** that don't change the verdict: cable (CRC) errors, NVMe error-log entries, many unsafe shutdowns.

## Supported systems

| System | Status | Notes |
| --- | --- | --- |
| Windows 11, x64 | **Tested** | NVMe drives read without administrator rights. |
| Windows 10, x64 | Should work, untested | Same storage classes and NVMe query (1607 and later). |
| Windows Server 2016 and later | Should work, untested | |

## Install

- **With [pxd Toolkit](https://github.com/pxdtek/pxdToolkit)** (recommended): pick pxd Disk Health and press Install. The Toolkit keeps it up to date.
- **By hand:** download `pxdDiskHealth-<version>-win-x64.zip` from [Releases](https://github.com/pxdtek/pxdDiskHealth/releases), unzip it anywhere and run `pxdDiskHealth.exe`. It needs the [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

The app opens without administrator rights; **Restart as administrator** reads the rest. Each time it starts, it checks for a newer release (at pxdtek.com, or GitHub when pxdtek.com can't be reached) and installs it into its own folder before opening; it just opens when offline. Set `PXD_NO_UPDATE=1` to turn that off. Its window placement is kept in `%APPDATA%\pxd\pxdDiskHealth`.

## Build and test

```powershell
dotnet build -c Release
# the exe's icon and docs\icon.png (optional; a fresh clone builds without them)
bin\Release\net10.0-windows\pxdDiskHealth.exe --write-icon Assets\pxdDiskHealth.ico
bin\Release\net10.0-windows\pxdDiskHealth.exe --write-icon docs\icon.png
```

Checks: `pxdDiskHealth.exe --self-test <folder>` decodes canned SMART sectors and NVMe health logs, runs the Good / Caution / Bad rules on good, caution and bad drives of each kind (hard drive, SATA SSD, NVMe, USB), reads this PC's drives (read only) and renders the window to PNGs off-screen (nothing appears on screen), then checks the window placement, single instance and update-before-start. The results are in `<folder>\report.txt`. Add `--sample` for the made-up drives used in the screenshots (written to `<folder>\screenshots`).

The PowerShell edition checks itself with `-SelfTest`; run it in both shells:

```powershell
powershell -NoProfile -Command "& ([scriptblock]::Create([IO.File]::ReadAllText('cli\pxdDiskHealth.ps1'))) -SelfTest"
pwsh -NoProfile -Command "& ([scriptblock]::Create([IO.File]::ReadAllText('cli\pxdDiskHealth.ps1'))) -SelfTest"
```
