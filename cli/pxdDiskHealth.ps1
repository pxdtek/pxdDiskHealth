#Requires -Version 5.1
<#
.SYNOPSIS
    pxd Disk Health (CLI) - every drive's health in plain English: Good, Caution or Bad, and why.

.DESCRIPTION
    The console edition of pxd Disk Health. Nothing is installed, nothing is changed and nothing is saved unless you
    save a report. Run it straight from the web:

        irm pxdtek.com/dh | iex

    (pxdtek.com serves the latest copy of
        https://raw.githubusercontent.com/pxdtek/pxdDiskHealth/main/cli/pxdDiskHealth.ps1)

    For every physical drive it shows the model, serial, bus, size, firmware, SSD or HDD, temperature, power-on hours,
    power cycles, SSD wear and spare, reallocated / pending / uncorrectable sectors, read/write and cable errors, NVMe
    critical warnings and media errors, and each volume's free space; then a verdict (Good, Caution or Bad) with the
    reasons and what to do. The rules are the same as in the pxd Disk Health app.

    Without administrator rights it reads Windows' health status and the NVMe health log (straight from the driver);
    error counters and the SMART attributes of SATA drives need an elevated prompt (A restarts it as administrator).

    With parameters through the web:
        & ([scriptblock]::Create((irm pxdtek.com/dh))) -List

.PARAMETER List
    Non-interactive: print every drive with its details and return.
.PARAMETER Disk
    With -List: only this disk number.
.PARAMETER Report
    Write a text report of every drive to this file and return.
.PARAMETER Sample
    Use made-up drives (canned SMART and NVMe data) instead of this PC's, to see what Caution and Bad look like.
.PARAMETER SelfTest
    Check the SMART / NVMe decoders and the Good / Caution / Bad rules against canned data, print PASS / FAIL, return.
#>
[CmdletBinding()]
param(
    [switch]$List,
    [int]$Disk = -1,
    [string]$Report = '',
    [switch]$Sample,
    [switch]$SelfTest
)

$script:DhVersion = '1.0.0'
$script:DhUrl = 'pxdtek.com/dh'
# In-memory mode (set by the pxd Toolkit console while it runs this script): nothing is written to the PC unless you
# save a report. This edition keeps no settings, logs, caches or temp files either way (the driver calls are compiled
# in memory, not with Add-Type).
$script:DhInMemory = $env:PXD_INMEMORY -eq '1'
$script:DhEof = $false
# Built at run time so the file stays ASCII (safe for irm | iex).
$script:DhDeg = [string][char]0xB0
$script:DhFull = [string][char]0x2588
$script:DhLight = [string][char]0x2591

# ======================================================================================
#  Helpers
# ======================================================================================

function Test-DhAdmin {
    try { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) } catch { $false }
}

# Decimal units, like drive makers: 1 TB = 1000 GB.
function Get-DhSize([double]$Bytes) {
    $u = 'B', 'KB', 'MB', 'GB', 'TB', 'PB'; $i = 0
    while ($Bytes -ge 1000 -and $i -lt $u.Count - 1) { $Bytes /= 1000; $i++ }
    if ($i -eq 0) { return ('{0:0} B' -f $Bytes) }
    if ($Bytes -ge 100) { return ('{0:0} {1}' -f $Bytes, $u[$i]) }
    ('{0:0.#} {1}' -f $Bytes, $u[$i])
}

# Binary units, like Explorer shows free space.
function Get-DhSpace([double]$Bytes) {
    $u = 'B', 'KB', 'MB', 'GB', 'TB'; $i = 0
    while ($Bytes -ge 1024 -and $i -lt $u.Count - 1) { $Bytes /= 1024; $i++ }
    if ($i -eq 0) { return ('{0:0} B' -f $Bytes) }
    if ($Bytes -ge 100) { return ('{0:0} {1}' -f $Bytes, $u[$i]) }
    ('{0:0.#} {1}' -f $Bytes, $u[$i])
}

function Get-DhHours([double]$h) {
    $s = '{0:N0} h' -f $h
    if ($h -ge 24 * 365.25) { $s += (' ({0:0.#} years)' -f ($h / 24 / 365.25)) } elseif ($h -ge 48) { $s += (' ({0:0} days)' -f ($h / 24)) }
    $s
}

function Get-DhWidth { $w = 100; try { $w = $Host.UI.RawUI.WindowSize.Width } catch { }; if ($w -lt 60) { $w = 60 }; $w }

function Get-DhCut([string]$s, [int]$n) { if (-not $s) { return '' }; if ($s.Length -le $n) { return $s }; $s.Substring(0, [Math]::Max(1, $n - 1)) + '~' }

function Read-DhKey([string]$Prompt) {
    $k = Read-Host $Prompt
    if ($null -eq $k) { $script:DhEof = $true; return 'q' }   # piped input ran out
    $k.Trim()
}

function Write-DhTitle([string]$Title) {
    Write-Host ''
    Write-Host "  $Title" -ForegroundColor Cyan
    Write-Host ('  ' + ('-' * [Math]::Min(76, $Title.Length + 2))) -ForegroundColor DarkGray
}

# Verdict and finding levels. Info and Note never change the verdict.
function Get-DhLevelName([int]$Level) { switch ($Level) { 3 { 'Bad' } 2 { 'Caution' } 1 { 'Note' } default { 'Info' } } }

function Get-DhColor([string]$Verdict) {
    switch ($Verdict) { 'Good' { 'Green' } 'Caution' { 'Yellow' } 'Bad' { 'Red' } default { 'DarkGray' } }
}

function Get-DhLevelColor([int]$Level) { switch ($Level) { 3 { 'Red' } 2 { 'Yellow' } 1 { 'Cyan' } default { 'Green' } } }

# ======================================================================================
#  Driver calls (DeviceIoControl), compiled in memory
# ======================================================================================

# A type with CreateFileW / DeviceIoControl / CloseHandle, built with Reflection.Emit (no Add-Type, so no temp files
# and no compiler). Defined once per PowerShell process and found again on later runs; $null if it can't be built.
function Get-DhNative {
    $name = 'pxdDiskHealthNative'
    try {
        foreach ($a in [AppDomain]::CurrentDomain.GetAssemblies()) {
            if ($a.FullName -like "$name,*") { $t = $a.GetType("$name.N"); if ($t) { return $t } }
        }
        $ab = [Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly((New-Object Reflection.AssemblyName $name), [Reflection.Emit.AssemblyBuilderAccess]::Run)
        $mb = $ab.DefineDynamicModule($name)
        $tb = $mb.DefineType("$name.N", 'Public, Class')
        $m = $tb.DefinePInvokeMethod('CreateFileW', 'kernel32.dll', 'Public, Static, PinvokeImpl', 'Standard', [IntPtr],
            [Type[]]@([string], [uint32], [uint32], [IntPtr], [uint32], [uint32], [IntPtr]), 'Winapi', 'Unicode')
        $m.SetImplementationFlags('PreserveSig')
        $m = $tb.DefinePInvokeMethod('DeviceIoControl', 'kernel32.dll', 'Public, Static, PinvokeImpl', 'Standard', [bool],
            [Type[]]@([IntPtr], [uint32], [byte[]], [int], [byte[]], [int], [int].MakeByRefType(), [IntPtr]), 'Winapi', 'Auto')
        $m.SetImplementationFlags('PreserveSig')
        $m = $tb.DefinePInvokeMethod('CloseHandle', 'kernel32.dll', 'Public, Static, PinvokeImpl', 'Standard', [bool], [Type[]]@([IntPtr]), 'Winapi', 'Auto')
        $m.SetImplementationFlags('PreserveSig')
        return $tb.CreateType()
    } catch { return $null }
}

function ConvertFrom-DhDescriptor([byte[]]$o) {
    $at = {
        param([int]$field)
        $off = [BitConverter]::ToInt32($o, $field)
        if ($off -le 0 -or $off -ge $o.Length) { return '' }
        $end = $off; while ($end -lt $o.Length -and $o[$end] -ne 0) { $end++ }
        [Text.Encoding]::ASCII.GetString($o, $off, $end - $off).Trim()
    }
    [pscustomobject]@{ Vendor = (& $at 12); Product = (& $at 16); Revision = (& $at 20); Serial = ((& $at 24).TrimEnd('.').Trim()); BusType = [BitConverter]::ToInt32($o, 28) }
}

# Reads one drive with a handle opened with no access rights (enough for these queries, no administrator needed):
# device details, the NVMe health log (page 02h), temperature, and the failure prediction with its SMART data.
function Read-DhDevice($Native, [int]$Number, [bool]$IsNvme) {
    $r = @{ Descriptor = $null; NvmeLog = $null; Temp = $null; Predict = $null; PredictData = $null }
    if (-not $Native) { return $r }
    $h = [IntPtr]::Zero
    try { $h = $Native::CreateFileW("\\.\PhysicalDrive$Number", [uint32]0, [uint32]3, [IntPtr]::Zero, [uint32]3, [uint32]0, [IntPtr]::Zero) } catch { return $r }
    if ($h -eq [IntPtr]::Zero -or $h.ToInt64() -eq -1) { return $r }
    try {
        $got = 0
        $o = New-Object byte[] 1024
        if ($Native::DeviceIoControl($h, [uint32]0x2D1400, (New-Object byte[] 12), 12, $o, 1024, [ref]$got, [IntPtr]::Zero)) { $r.Descriptor = ConvertFrom-DhDescriptor $o }

        if ($IsNvme) {
            # STORAGE_PROPERTY_QUERY (StorageDeviceProtocolSpecificProperty) + STORAGE_PROTOCOL_SPECIFIC_DATA + 512 bytes
            $q = New-Object byte[] 560
            [BitConverter]::GetBytes([int]50).CopyTo($q, 0)
            [BitConverter]::GetBytes([int]3).CopyTo($q, 8)      # NVMe
            [BitConverter]::GetBytes([int]2).CopyTo($q, 12)     # log page
            [BitConverter]::GetBytes([int]2).CopyTo($q, 16)     # health information
            [BitConverter]::GetBytes([int]40).CopyTo($q, 24)
            [BitConverter]::GetBytes([int]512).CopyTo($q, 28)
            $o = New-Object byte[] 560
            if ($Native::DeviceIoControl($h, [uint32]0x2D1400, $q, 560, $o, 560, [ref]$got, [IntPtr]::Zero)) {
                $off = 8 + [BitConverter]::ToInt32($o, 24); $len = [BitConverter]::ToInt32($o, 28)
                if ($len -ge 512 -and $off + 512 -le $o.Length) { $log = New-Object byte[] 512; [Array]::Copy($o, $off, $log, 0, 512); $r.NvmeLog = $log }
            }
        }

        $q = New-Object byte[] 12; [BitConverter]::GetBytes([int]51).CopyTo($q, 0)
        $o = New-Object byte[] 512
        if ($Native::DeviceIoControl($h, [uint32]0x2D1400, $q, 12, $o, 512, [ref]$got, [IntPtr]::Zero) -and [BitConverter]::ToUInt16($o, 12) -gt 0) {
            $t = [BitConverter]::ToInt16($o, 26); $w = [BitConverter]::ToInt16($o, 10)
            if ($t -gt -40 -and $t -lt 150) { $r.Temp = @{ Temp = [int]$t; Warn = $(if ($w -gt 0 -and $w -lt 150) { [int]$w } else { $null }) } }
        }

        if (-not $r.NvmeLog) {
            $o = New-Object byte[] 516
            if ($Native::DeviceIoControl($h, [uint32]0x2D1100, $null, 0, $o, 516, [ref]$got, [IntPtr]::Zero) -and $got -ge 4) {
                $r.Predict = [BitConverter]::ToInt32($o, 0) -ne 0
                $d = New-Object byte[] 512; [Array]::Copy($o, 4, $d, 0, 512); $r.PredictData = $d
            }
        }
    } catch {
    } finally { [void]$Native::CloseHandle($h) }
    $r
}

# ======================================================================================
#  SMART and NVMe decoding
# ======================================================================================

function Get-DhSmartNames {
    @{
        0x01 = 'Read error rate|Errors while reading the surface. Vendor-specific: on many drives the raw number is huge and normal.'
        0x02 = 'Throughput performance|Overall speed of the drive (higher is better).'
        0x03 = 'Spin-up time|How long the platters take to reach full speed.'
        0x04 = 'Start/stop count|How many times the motor started and stopped.'
        0x05 = 'Reallocated sectors|Bad spots the drive found and swapped for spares. Should be 0.'
        0x06 = 'Read channel margin|Margin of the read channel (rarely used).'
        0x07 = 'Seek error rate|Errors while moving the heads. Vendor-specific raw value.'
        0x08 = 'Seek time performance|How fast the heads move (higher is better).'
        0x09 = 'Power-on hours|Total hours the drive has been powered on.'
        0x0A = 'Spin retry count|Times the motor needed more than one try to spin up. Should be 0.'
        0x0B = 'Calibration retries|Times head calibration needed a retry.'
        0x0C = 'Power cycles|How many times the drive was switched on.'
        0x0D = 'Soft read errors|Read errors that were corrected.'
        0x16 = 'Helium level|Helium left inside a sealed drive (100 = full).'
        0x64 = 'Erase/program cycles|Flash erase/program cycles (wear).'
        0xA8 = 'SATA PHY errors|Errors on the SATA link.'
        0xA9 = 'Remaining life|Percent of rated life left (vendor-specific).'
        0xAA = 'Available reserved space|Spare flash blocks left for replacing worn ones.'
        0xAB = 'Program fail count|Flash writes that failed.'
        0xAC = 'Erase fail count|Flash erases that failed.'
        0xAD = 'Average erase count|Average wear of the flash blocks.'
        0xAE = 'Unexpected power loss|Times power was cut without a clean shutdown.'
        0xAF = 'Program fail count (chip)|Flash writes that failed in the worst chip.'
        0xB0 = 'Erase fail count (chip)|Flash erases that failed in the worst chip.'
        0xB1 = 'Wear leveling count|Flash wear. The current value is the percent of life left on many SSDs.'
        0xB2 = 'Used reserved blocks (chip)|Spare blocks used up in the worst chip.'
        0xB3 = 'Used reserved blocks|Spare blocks used up so far.'
        0xB4 = 'Unused reserved blocks|Spare blocks still available.'
        0xB5 = 'Program fail count (total)|Flash writes that failed.'
        0xB6 = 'Erase fail count (total)|Flash erases that failed.'
        0xB7 = 'Runtime bad blocks|Blocks that went bad while in use (or SATA speed drops, by vendor).'
        0xB8 = 'End-to-end errors|Data damaged inside the drive on its way to or from the cache. Should be 0.'
        0xBB = 'Reported uncorrectable errors|Errors the drive could not fix with its error correction. Should be 0.'
        0xBC = 'Command timeouts|Operations that timed out, often a power or cable problem.'
        0xBD = 'High fly writes|Writes made while the head flew too high.'
        0xBE = 'Airflow temperature|Temperature of the air inside the drive.'
        0xBF = 'Shock errors|Errors caused by knocks or vibration.'
        0xC0 = 'Emergency retracts|Times the heads were parked because power was cut.'
        0xC1 = 'Load/unload cycles|Times the heads were parked and unparked.'
        0xC2 = 'Temperature|Current temperature of the drive.'
        0xC3 = 'Hardware ECC recovered|Errors fixed by error correction (vendor-specific).'
        0xC4 = 'Reallocation events|Times the drive moved data off a bad spot.'
        0xC5 = 'Pending sectors|Spots that could not be read and wait to be replaced. Should be 0.'
        0xC6 = 'Uncorrectable sectors|Spots the drive''s own scan could not read or fix. Should be 0.'
        0xC7 = 'Cable (CRC) errors|Data damaged on the cable. Usually a loose or poor SATA cable, not the drive.'
        0xC8 = 'Write error rate|Errors while writing.'
        0xC9 = 'Soft read error rate|Read errors that were corrected (or off-track errors).'
        0xCA = 'Percent lifetime used|Flash life used (Crucial / Micron), or data address mark errors on hard drives.'
        0xCB = 'Run out cancel|ECC errors (vendor-specific).'
        0xCC = 'Soft ECC correction|Errors fixed by software error correction.'
        0xCD = 'Thermal asperity rate|Errors caused by heat on the surface.'
        0xCE = 'Flying height|How high the heads fly above the platters.'
        0xCF = 'Spin high current|Current needed to spin up.'
        0xD0 = 'Spin buzz|Retries to spin up the motor.'
        0xD2 = 'Vibration during write|Vibration noticed while writing.'
        0xD4 = 'Shock during write|Shocks noticed while writing.'
        0xDC = 'Disk shift|How far the platters have shifted (knocks, drops).'
        0xDD = 'Shock errors|Errors caused by knocks or vibration.'
        0xDE = 'Loaded hours|Hours the heads were loaded.'
        0xDF = 'Load retries|Times loading the heads needed a retry.'
        0xE0 = 'Load friction|Friction when loading the heads.'
        0xE1 = 'Load/unload cycles|Head load cycles (or host writes on some SSDs).'
        0xE2 = 'Load-in time|Time spent loading the heads (or media wear on some SSDs).'
        0xE3 = 'Torque amplification|Extra force needed to spin the platters.'
        0xE4 = 'Power-off retracts|Times the heads were parked at power-off.'
        0xE6 = 'Head amplitude / life curve|Head signal strength (or drive life curve on some SSDs).'
        0xE7 = 'SSD life left|Percent of the SSD''s rated life left (or temperature on some hard drives).'
        0xE8 = 'Endurance remaining|Spare space or endurance left (vendor-specific).'
        0xE9 = 'Media wearout indicator|Flash wear; the current value counts down from 100.'
        0xEA = 'Average/maximum erase count|Flash erase counts (vendor-specific).'
        0xEB = 'Good block count|Good flash blocks (vendor-specific).'
        0xF0 = 'Head flying hours|Hours the heads were flying (or transfer errors on some drives).'
        0xF1 = 'Total host writes|Data written by the PC (units are vendor-specific).'
        0xF2 = 'Total host reads|Data read by the PC (units are vendor-specific).'
        0xF3 = 'Total host writes (high)|Upper part of the host-writes counter.'
        0xF4 = 'Total host reads (high)|Upper part of the host-reads counter.'
        0xF5 = 'Remaining life|Flash life left (vendor-specific).'
        0xF6 = 'Cumulative host writes|Data written by the PC (vendor-specific).'
        0xF9 = 'NAND writes|Data written to the flash, in GiB.'
        0xFA = 'Read error retries|Times a read needed a retry.'
        0xFE = 'Free fall protection|Times the drive parked its heads because it was falling.'
    }
}

# Attributes whose raw count should be 0 (any count is a Caution), and the SSD life attributes in order of trust.
function Get-DhWatched { @(0x05, 0x0A, 0xBB, 0xC5, 0xC6) }
function Get-DhLifeIds { @(0xE7, 0xA9, 0xE9, 0xB1, 0xCA, 0xAD) }

# The 30 attribute slots of a SMART READ DATA sector (offset 2, 12 bytes each), with the thresholds sector if given.
function ConvertFrom-DhSmart([byte[]]$Data, [byte[]]$Thresholds) {
    $list = New-Object System.Collections.Generic.List[object]
    if (-not $Data -or $Data.Length -lt 362) { return , $list }
    $names = Get-DhSmartNames
    $watched = Get-DhWatched
    $limits = @{}
    if ($Thresholds -and $Thresholds.Length -ge 362) {
        for ($i = 0; $i -lt 30; $i++) { $o = 2 + $i * 12; if ($Thresholds[$o] -ne 0) { $limits[[int]$Thresholds[$o]] = [int]$Thresholds[($o + 1)] } }
    }
    for ($i = 0; $i -lt 30; $i++) {
        $o = 2 + $i * 12
        $id = [int]$Data[$o]
        if ($id -eq 0) { continue }
        [uint64]$raw = 0
        for ($b = 5; $b -ge 0; $b--) { $raw = ($raw * 256) + [uint64]$Data[($o + 5 + $b)] }
        $count = [int64]($raw % 4294967296)
        $nm = if ($names.ContainsKey($id)) { $names[$id] -split '\|', 2 } else { @(('Vendor-specific ({0:X2})' -f $id), 'Specific to this drive''s maker.') }
        $cur = [int]$Data[($o + 3)]
        $thr = if ($limits.ContainsKey($id)) { $limits[$id] } else { -1 }
        $low = [int]$Data[($o + 5)]
        $display = switch ($id) {
            0x09 { '{0:N0} h' -f $count }
            { $_ -eq 0xC2 -or $_ -eq 0xBE } { "$low $($script:DhDeg)C" }
            default { '{0:N0}' -f $count }
        }
        $status = 0
        if ($thr -gt 0 -and $cur -gt 0 -and $cur -le $thr) { $status = 3 }
        elseif ($watched -contains $id -and $count -gt 0) { $status = 2 }
        elseif (($id -eq 0xC7 -or $id -eq 0xC4) -and $count -gt 0) { $status = 1 }
        $list.Add([pscustomobject]@{
                Id = $id; Hex = ('{0:X2}' -f $id); Name = $nm[0]; Meaning = $nm[1]; Current = $cur; Worst = [int]$Data[($o + 4)]
                Threshold = $thr; Raw = $raw; Count = $count; Low = $low; Display = $display; Status = $status
            })
    }
    , $list
}

function Find-DhAttr($Smart, [int]$Id) { foreach ($a in $Smart) { if ($a.Id -eq $Id) { return $a } }; $null }

# The 512-byte NVMe SMART / Health Information log (page 02h). $null when short or all zero.
function ConvertFrom-DhNvme([byte[]]$Log) {
    if (-not $Log -or $Log.Length -lt 512) { return $null }
    $any = $false; foreach ($x in $Log) { if ($x -ne 0) { $any = $true; break } }
    if (-not $any) { return $null }
    $u128 = { param([int]$o) [double][BitConverter]::ToUInt64($Log, $o) + [double][BitConverter]::ToUInt64($Log, $o + 8) * 18446744073709551616.0 }
    $k = [int][BitConverter]::ToUInt16($Log, 1)
    $sensors = @()
    for ($i = 0; $i -lt 8; $i++) { $s = [int][BitConverter]::ToUInt16($Log, 200 + $i * 2); if ($s -gt 0) { $sensors += ($s - 273) } }
    [pscustomobject]@{
        CriticalWarning = [int]$Log[0]
        TemperatureC = $(if ($k -gt 0) { $k - 273 } else { 0 })
        AvailableSpare = [int]$Log[3]
        SpareThreshold = [int]$Log[4]
        PercentUsed = [int]$Log[5]
        DataUnitsRead = (& $u128 32)
        DataUnitsWritten = (& $u128 48)
        PowerCycles = (& $u128 112)
        PowerOnHours = (& $u128 128)
        UnsafeShutdowns = (& $u128 144)
        MediaErrors = (& $u128 160)
        ErrorLogEntries = (& $u128 176)
        WarningTempMinutes = [BitConverter]::ToUInt32($Log, 192)
        CriticalTempMinutes = [BitConverter]::ToUInt32($Log, 196)
        Sensors = $sensors
    }
}

# The NVMe critical-warning bits in plain English: @(level, text) pairs.
function Get-DhCriticalWarnings([int]$w) {
    $out = @()
    if ($w -band 0x01) { $out += , @(3, 'The drive''s spare space has dropped below its safe level (NVMe critical warning).') }
    if ($w -band 0x02) { $out += , @(2, 'The drive is past its temperature limit (NVMe critical warning).') }
    if ($w -band 0x04) { $out += , @(3, 'The drive reports its reliability is degraded by media or internal errors (NVMe critical warning).') }
    if ($w -band 0x08) { $out += , @(3, 'The drive has switched itself to read-only to protect your data (NVMe critical warning).') }
    if ($w -band 0x10) { $out += , @(2, 'The drive''s power-loss backup has failed (NVMe critical warning).') }
    if ($w -band 0x20) { $out += , @(3, 'The drive''s persistent memory has become read-only (NVMe critical warning).') }
    , $out
}

# ======================================================================================
#  Drives
# ======================================================================================

function New-DhDisk {
    [pscustomobject]@{
        Number = 0; Model = ''; Serial = ''; Firmware = ''; Bus = ''; Media = ''; Size = [double]0; Rpm = $null
        WindowsHealth = ''; OpStatus = @(); TempC = $null; TempMaxC = $null; WarnTempC = $null
        PowerOnHours = $null; PowerCycles = $null; UnsafeShutdowns = $null; PercentUsed = $null; LifeLeft = $null
        Nvme = $null; Smart = @(); SmartThresholds = $false; PredictFailure = $null
        ReadErrors = $null; ReadUncorrected = $null; WriteErrors = $null; WriteUncorrected = $null; LoadUnload = $null
        Volumes = @(); NeedsAdmin = @(); Sources = @()
        Verdict = 'Unknown'; Findings = @(); Advice = @()
    }
}

function Get-DhBusName([int]$b) {
    switch ($b) {
        1 { 'SCSI' } 2 { 'ATAPI' } 3 { 'ATA' } 4 { 'FireWire' } 5 { 'SSA' } 6 { 'Fibre Channel' } 7 { 'USB' } 8 { 'RAID' } 9 { 'iSCSI' }
        10 { 'SAS' } 11 { 'SATA' } 12 { 'SD card' } 13 { 'MMC' } 14 { 'Virtual' } 15 { 'Virtual (file)' } 16 { 'Storage Spaces' } 17 { 'NVMe' } 18 { 'SCM' } 19 { 'UFS' }
        default { '' }
    }
}

function Get-DhOpName([int]$v) {
    switch ($v) {
        2 { 'OK' } 3 { 'Degraded' } 4 { 'Stressed' } 5 { 'Predictive Failure' } 6 { 'Error' } 7 { 'Non-Recoverable Error' } 10 { 'Stopped' }
        11 { 'In Service' } 12 { 'No Contact' } 13 { 'Lost Communication' } 15 { 'Dormant' } 0xD010 { 'In Maintenance' } 0xD011 { 'Not Usable' }
        0xD012 { 'Transient Error' } 0xD013 { 'Updating Firmware' } 0xD014 { 'Device Hardware Error' } 0xD016 { 'Starting' }
        default { '' }
    }
}

# Copies the NVMe log's numbers onto the drive.
function Set-DhNvme($d, $n) {
    $d.Nvme = $n
    if ($n.TemperatureC -gt -40 -and $n.TemperatureC -lt 150) { $d.TempC = $n.TemperatureC }
    $d.PowerOnHours = [double]$n.PowerOnHours
    $d.PowerCycles = [double]$n.PowerCycles
    $d.UnsafeShutdowns = [double]$n.UnsafeShutdowns
    $d.PercentUsed = $n.PercentUsed
    if (-not $d.Media) { $d.Media = 'SSD' }
}

# Power-on hours, cycles, temperature and SSD life from the SMART attributes (where not already known).
function Set-DhFromSmart($d) {
    $s = $d.Smart
    if (-not $s -or @($s).Count -eq 0) { return }
    $a = Find-DhAttr $s 0x09; if ($a -and $null -eq $d.PowerOnHours) { $d.PowerOnHours = [double]$a.Count }
    $a = Find-DhAttr $s 0x0C; if ($a -and $null -eq $d.PowerCycles) { $d.PowerCycles = [double]$a.Count }
    $a = Find-DhAttr $s 0xAE; if ($a -and $null -eq $d.UnsafeShutdowns) { $d.UnsafeShutdowns = [double]$a.Count }
    $a = Find-DhAttr $s 0xC1; if ($a -and $null -eq $d.LoadUnload) { $d.LoadUnload = [double]$a.Count }
    $t = Find-DhAttr $s 0xC2; if (-not $t) { $t = Find-DhAttr $s 0xBE }
    if ($t -and $t.Low -gt 0 -and $t.Low -lt 120 -and $null -eq $d.TempC) { $d.TempC = $t.Low }
    if ($d.Media -ne 'HDD') {
        foreach ($id in (Get-DhLifeIds)) {
            $a = Find-DhAttr $s $id
            if ($a -and $a.Current -gt 0 -and $a.Current -le 100) { $d.LifeLeft = $a.Current; break }
        }
    }
}

function Get-DhCim([string]$Namespace, [string]$Class) {
    try { @(Get-CimInstance -Namespace $Namespace -ClassName $Class -ErrorAction Stop -OperationTimeoutSec 20) } catch { @() }
}

# Every physical drive on this PC, read only. Each source is optional; what needed administrator rights is listed.
function Get-DhDisks {
    $admin = Test-DhAdmin
    $ns = 'root\Microsoft\Windows\Storage'
    $disks = New-Object System.Collections.Generic.List[object]
    foreach ($p in (Get-DhCim $ns 'MSFT_PhysicalDisk')) {
        $n = 0; if (-not [int]::TryParse([string]$p.DeviceId, [ref]$n)) { continue }
        $d = New-DhDisk
        $d.Number = $n
        $d.Model = if ($p.FriendlyName) { ([string]$p.FriendlyName).Trim() } else { ([string]$p.Model).Trim() }
        $d.Serial = ([string]$p.SerialNumber).Trim().TrimEnd('.').Trim()
        $d.Firmware = ([string]$p.FirmwareVersion).Trim()
        $d.Bus = Get-DhBusName ([int]$p.BusType)
        $d.Media = switch ([int]$p.MediaType) { 3 { 'HDD' } 4 { 'SSD' } 5 { 'SSD' } default { '' } }
        $d.Size = [double]$p.Size
        $d.WindowsHealth = switch ([int]$p.HealthStatus) { 0 { 'Healthy' } 1 { 'Warning' } 2 { 'Unhealthy' } default { '' } }
        $d.OpStatus = @(@($p.OperationalStatus) | ForEach-Object { Get-DhOpName ([int]$_) } | Where-Object { $_ })
        $rpm = [int64]$p.SpindleSpeed
        if ($rpm -gt 0 -and $rpm -lt 100000) { $d.Rpm = $rpm } elseif ($rpm -eq 0 -and -not $d.Media) { $d.Media = 'SSD' }
        $d.Sources += 'Windows storage'
        $disks.Add($d)
    }
    if ($disks.Count -eq 0) {
        foreach ($p in (Get-DhCim 'root\cimv2' 'Win32_DiskDrive')) {
            $d = New-DhDisk
            $d.Number = [int]$p.Index; $d.Model = ([string]$p.Model).Trim(); $d.Serial = ([string]$p.SerialNumber).Trim()
            $d.Firmware = ([string]$p.FirmwareRevision).Trim(); $d.Bus = if ($p.InterfaceType -eq 'IDE') { 'ATA' } else { [string]$p.InterfaceType }
            $d.Size = [double]$p.Size; $d.Sources += 'Win32_DiskDrive'
            $disks.Add($d)
        }
    }

    # Windows reliability counters (administrator).
    $counters = @{}
    foreach ($c in (Get-DhCim $ns 'MSFT_StorageReliabilityCounter')) { $n = 0; if ([int]::TryParse([string]$c.DeviceId, [ref]$n)) { $counters[$n] = $c } }

    # root\wmi SMART (administrator), matched to disk numbers through Win32_DiskDrive.
    $wmi = @{}
    if ($admin) {
        $pnp = @{}
        foreach ($w in (Get-DhCim 'root\cimv2' 'Win32_DiskDrive')) { $pnp[([string]$w.PNPDeviceID).ToUpperInvariant()] = [int]$w.Index }
        $num = { param($o) $i = ([string]$o.InstanceName).ToUpperInvariant(); if ($i.EndsWith('_0')) { $i = $i.Substring(0, $i.Length - 2) }; if ($pnp.ContainsKey($i)) { $pnp[$i] } else { $null } }
        foreach ($o in (Get-DhCim 'root\wmi' 'MSStorageDriver_FailurePredictStatus')) { $n = & $num $o; if ($null -ne $n) { if (-not $wmi[$n]) { $wmi[$n] = @{} }; $wmi[$n].Predict = [bool]$o.PredictFailure } }
        foreach ($o in (Get-DhCim 'root\wmi' 'MSStorageDriver_FailurePredictData')) { $n = & $num $o; if ($null -ne $n) { if (-not $wmi[$n]) { $wmi[$n] = @{} }; $wmi[$n].Data = [byte[]]$o.VendorSpecific } }
        foreach ($o in (Get-DhCim 'root\wmi' 'MSStorageDriver_FailurePredictThresholds')) { $n = & $num $o; if ($null -ne $n) { if (-not $wmi[$n]) { $wmi[$n] = @{} }; $wmi[$n].Thr = [byte[]]$o.VendorSpecific } }
    }

    # Volumes and their free space, by disk number. Small hidden partitions (recovery, EFI) are left out.
    $vols = @{}
    foreach ($v in (Get-DhCim $ns 'MSFT_Volume')) { if ($v.Path) { $vols[[string]$v.Path] = $v } }
    $byDisk = @{}
    foreach ($p in (Get-DhCim $ns 'MSFT_Partition')) {
        foreach ($ap in @($p.AccessPaths)) {
            if (-not $ap -or -not $vols.ContainsKey([string]$ap)) { continue }
            $v = $vols[[string]$ap]
            $letter = ''
            try { if ($v.DriveLetter -and [int][char]$v.DriveLetter -ne 0) { $letter = ([string]$v.DriveLetter).ToUpperInvariant() } } catch { }
            if (-not $v.FileSystem -or [double]$v.Size -le 0 -or (-not $letter -and [double]$v.Size -lt 2GB)) { continue }
            $k = [int]$p.DiskNumber
            if (-not $byDisk[$k]) { $byDisk[$k] = New-Object System.Collections.Generic.List[object] }
            if (-not ($byDisk[$k] | Where-Object { $_.Path -eq $v.Path })) {
                $byDisk[$k].Add([pscustomobject]@{ Path = [string]$v.Path; Letter = $letter; Label = [string]$v.FileSystemLabel; FileSystem = [string]$v.FileSystem; Size = [double]$v.Size; Free = [double]$v.SizeRemaining })
            }
        }
    }

    $native = Get-DhNative
    foreach ($d in $disks) {
        if ($counters.ContainsKey($d.Number)) {
            $c = $counters[$d.Number]
            if ($c.Temperature -gt 0 -and $c.Temperature -lt 150) { $d.TempC = [int]$c.Temperature }
            if ($c.TemperatureMax -gt 0 -and $c.TemperatureMax -lt 150) { $d.TempMaxC = [int]$c.TemperatureMax }
            if ($c.Wear -gt 0 -and $c.Wear -le 255) { $d.PercentUsed = [int]$c.Wear }
            if ($c.PowerOnHours -gt 0) { $d.PowerOnHours = [double]$c.PowerOnHours }
            if ($c.StartStopCycleCount -gt 0) { $d.PowerCycles = [double]$c.StartStopCycleCount }
            if ($c.LoadUnloadCycleCount -gt 0) { $d.LoadUnload = [double]$c.LoadUnloadCycleCount }
            $d.ReadErrors = $c.ReadErrorsTotal; $d.ReadUncorrected = $c.ReadErrorsUncorrected
            $d.WriteErrors = $c.WriteErrorsTotal; $d.WriteUncorrected = $c.WriteErrorsUncorrected
            $d.Sources += 'Windows reliability counters'
        }

        $r = Read-DhDevice $native $d.Number ($d.Bus -eq 'NVMe')
        if ($r.Descriptor) {
            if (-not $d.Serial) { $d.Serial = $r.Descriptor.Serial }
            if (-not $d.Firmware) { $d.Firmware = $r.Descriptor.Revision }
            if (-not $d.Model) { $d.Model = ($r.Descriptor.Vendor + ' ' + $r.Descriptor.Product).Trim() }
            if (-not $d.Bus) { $d.Bus = Get-DhBusName $r.Descriptor.BusType }
        }
        $nv = ConvertFrom-DhNvme $r.NvmeLog
        if ($nv) { Set-DhNvme $d $nv; $d.Sources += 'NVMe health log' }
        if ($r.Temp) { if ($null -eq $d.TempC -or -not $nv) { $d.TempC = $r.Temp.Temp }; $d.WarnTempC = $r.Temp.Warn }
        if (-not $nv -and $null -ne $r.Predict) {
            $d.PredictFailure = $r.Predict
            $s = ConvertFrom-DhSmart $r.PredictData $null
            if ($s.Count -gt 0) { $d.Smart = $s.ToArray(); $d.Sources += 'SMART (drive)' }
        }
        if (-not $nv -and $wmi.ContainsKey($d.Number)) {
            $w = $wmi[$d.Number]
            if ($null -eq $d.PredictFailure -and $null -ne $w.Predict) { $d.PredictFailure = $w.Predict }
            if ($w.Data) {
                $s = ConvertFrom-DhSmart $w.Data $w.Thr
                if ($s.Count -gt 0) { $d.Smart = $s.ToArray(); $d.SmartThresholds = ($null -ne $w.Thr); $d.Sources += 'SMART (root\wmi)' }
            }
        }
        Set-DhFromSmart $d
        if ($byDisk.ContainsKey($d.Number)) { $d.Volumes = @($byDisk[$d.Number] | Sort-Object @{ Expression = { -not $_.Letter } }, Letter) }
        if (-not $admin) {
            if ($null -eq $d.ReadErrors) { $d.NeedsAdmin += 'Read and write error counters (Windows reliability counters)' }
            $nonNvme = -not $d.Nvme -and $d.Bus -ne 'NVMe'
            if ($nonNvme -and @($d.Smart).Count -eq 0 -and @('SATA', 'ATA', 'RAID', 'SCSI', 'SAS') -contains $d.Bus) { $d.NeedsAdmin += 'SMART attributes (reallocated, pending and uncorrectable sectors)' }
            elseif ($nonNvme -and @($d.Smart).Count -gt 0 -and -not $d.SmartThresholds) { $d.NeedsAdmin += 'SMART failure thresholds' }
        }
        Set-DhVerdict $d
    }
    @($disks | Sort-Object Number)
}

# ======================================================================================
#  Good / Caution / Bad (the same rules as the app's Core\Health.cs)
# ======================================================================================

function Set-DhVerdict($d) {
    $f = New-Object System.Collections.Generic.List[object]
    $add = { param([int]$l, [string]$t) $f.Add([pscustomobject]@{ Level = $l; Text = $t }) }
    $known = $false

    if ($d.PredictFailure -eq $true) { & $add 3 'The drive''s own self-check (SMART) predicts it will fail.' }
    if ($null -ne $d.PredictFailure) { $known = $true }
    switch ($d.WindowsHealth) {
        'Unhealthy' { & $add 3 'Windows reports this drive as Unhealthy.'; $known = $true }
        'Warning' { & $add 2 'Windows reports a warning for this drive.'; $known = $true }
        'Healthy' { $known = $true }
    }
    foreach ($s in @($d.OpStatus)) {
        if ($s -eq 'Predictive Failure') { & $add 3 'Windows reports Predictive Failure: the drive expects to fail soon.' }
        elseif (@('Non-Recoverable Error', 'Error', 'Device Hardware Error') -contains $s) { & $add 3 "Windows reports the drive's state as `"$s`"." }
        elseif (@('Degraded', 'Lost Communication', 'Transient Error', 'Stressed', 'No Contact') -contains $s) { & $add 2 "Windows reports the drive's state as `"$s`"." }
    }

    $n = $d.Nvme
    if ($n) {
        $known = $true
        foreach ($w in (Get-DhCriticalWarnings $n.CriticalWarning)) { & $add $w[0] $w[1] }
        if ($n.SpareThreshold -gt 0 -and $n.AvailableSpare -le $n.SpareThreshold -and -not ($n.CriticalWarning -band 1)) {
            & $add 3 "Spare space is at $($n.AvailableSpare) %, at or below the drive's safe level of $($n.SpareThreshold) %."
        } elseif ($n.SpareThreshold -gt 0 -and $n.AvailableSpare -gt $n.SpareThreshold -and $n.AvailableSpare -le $n.SpareThreshold + 10) {
            & $add 2 "Spare space is down to $($n.AvailableSpare) %, close to the drive's safe level of $($n.SpareThreshold) %."
        }
        if ($n.MediaErrors -gt 0) { & $add 2 ('{0:N0} media error(s): data the drive could not read back correctly.' -f $n.MediaErrors) }
        if ($n.ErrorLogEntries -gt 0 -and $n.MediaErrors -eq 0) { & $add 1 ('{0:N0} entries in the drive''s error log. Usually harmless (often unsupported commands from software).' -f $n.ErrorLogEntries) }
    }

    if ($null -ne $d.PercentUsed) {
        $known = $true
        if ($d.PercentUsed -ge 100) { & $add 3 "$($d.PercentUsed) % of the drive's rated write endurance is used up." }
        elseif ($d.PercentUsed -ge 90) { & $add 2 "$($d.PercentUsed) % of the drive's rated write endurance is used." }
    } elseif ($null -ne $d.LifeLeft -and $d.LifeLeft -le 10) {
        & $add $(if ($d.LifeLeft -le 1) { 3 } else { 2 }) "Only $($d.LifeLeft) % of the drive's rated life is left."
    }

    if (@($d.Smart).Count -gt 0) {
        $known = $true
        foreach ($a in $d.Smart) {
            $c = '{0:N0}' -f $a.Count
            if ($a.Status -eq 3) { & $add 3 "`"$($a.Name)`" has failed: the drive rates it $($a.Current), at or below its limit of $($a.Threshold)." }
            elseif ($a.Status -eq 2) {
                $t = switch ($a.Id) {
                    0x05 { "$c reallocated sector(s): bad spots the drive has swapped for spares." }
                    0xC5 { "$c pending sector(s): spots that couldn't be read and wait to be replaced." }
                    0xC6 { "$c uncorrectable sector(s) found by the drive's own scan." }
                    0xBB { "$c error(s) the drive could not correct." }
                    0x0A { "$c spin-up retries: the motor is struggling to start." }
                    default { "`"$($a.Name)`" is $c." }
                }
                & $add 2 $t
            } elseif ($a.Id -eq 0xC7 -and $a.Count -gt 0) { & $add 1 "$c cable (CRC) error(s): usually a loose or poor SATA cable, not the drive." }
        }
    }

    if ($d.ReadUncorrected -gt 0) { & $add 2 ('{0:N0} uncorrected read error(s) counted by Windows.' -f $d.ReadUncorrected) }
    if ($d.WriteUncorrected -gt 0) { & $add 2 ('{0:N0} uncorrected write error(s) counted by Windows.' -f $d.WriteUncorrected) }
    if ($null -ne $d.ReadErrors -or $null -ne $d.WriteErrors) { $known = $true }

    if ($null -ne $d.TempC -and $d.TempC -gt 0) {
        $hot = if ($d.WarnTempC -gt 30 -and $d.WarnTempC -lt 120) { $d.WarnTempC } elseif ($d.Media -eq 'HDD') { 55 } else { 70 }
        if ($d.TempC -ge $hot) { & $add 2 "Running hot: $($d.TempC) $($script:DhDeg)C (its limit is about $hot $($script:DhDeg)C)." }
    }
    if ($d.UnsafeShutdowns -gt 200 -and $d.PowerCycles -gt 0 -and $d.UnsafeShutdowns -gt $d.PowerCycles / 4) {
        & $add 1 ('{0:N0} unsafe shutdowns (power cut or forced off). Shut down normally when you can.' -f $d.UnsafeShutdowns)
    }

    $levels = @($f | ForEach-Object { $_.Level })
    $d.Verdict = if (-not $known) { 'Unknown' } elseif ($levels -contains 3) { 'Bad' } elseif ($levels -contains 2) { 'Caution' } else { 'Good' }
    # Worst first, keeping the order within a level.
    $sorted = @(for ($l = 3; $l -ge 0; $l--) { foreach ($x in $f) { if ($x.Level -eq $l) { $x } } })
    if ($d.Verdict -eq 'Good') {
        $what = @()
        if ($d.Nvme) { $what += 'NVMe health log' }
        if (@($d.Smart).Count -gt 0) { $what += 'SMART attributes' }
        if ($d.WindowsHealth) { $what += 'Windows'' health status' }
        if ($null -ne $d.ReadErrors) { $what += 'error counters' }
        $line = if ($what.Count -eq 0) { 'No problems found.' } elseif ($what.Count -eq 1) { "No problems found in the $($what[0])." } else { 'No problems found in the ' + (($what[0..($what.Count - 2)]) -join ', ') + ' and ' + $what[-1] + '.' }
        $sorted = @([pscustomobject]@{ Level = 0; Text = $line }) + $sorted
    }
    if ($d.Verdict -eq 'Unknown') { $sorted = @([pscustomobject]@{ Level = 0; Text = 'Windows could not read this drive''s health. USB enclosures, card readers and some RAID controllers hide it.' }) + $sorted }
    $d.Findings = $sorted

    $adv = @()
    switch ($d.Verdict) {
        'Bad' {
            $adv += 'Back up now: copy anything you can''t lose to another drive or to the cloud today.'
            $adv += 'Replace this drive soon, and don''t store anything new on it.'
            $sys = ([string]$env:SystemDrive).TrimEnd(':')
            if (@($d.Volumes | Where-Object { $_.Letter -eq $sys }).Count -gt 0) { $adv += 'It holds Windows: plan to move Windows to the new drive (clone it or reinstall).' }
        }
        'Caution' { $adv += 'Back up anything important on this drive now.'; $adv += 'Check it again in a week or two. If the numbers keep rising, replace the drive.' }
        'Unknown' { $adv += 'Keep a backup of anything important on it; its health can''t be checked from here.'; $adv += 'Connect it directly (SATA or NVMe, not through USB) or run as administrator to see more.' }
        default { $adv += 'Nothing to do. Keep regular backups anyway: drives can fail without warning.' }
    }
    if (@($sorted | Where-Object { $_.Text -like 'Running hot*' }).Count) { $adv += 'Cool it down: check the case fans and airflow, and for an M.2 drive, fit a heatsink.' }
    if (@($sorted | Where-Object { $_.Text -like '*cable (CRC)*' }).Count) { $adv += 'Reseat or replace the SATA data cable (and try another port) to stop the cable errors.' }
    $d.Advice = $adv
}

# ======================================================================================
#  Made-up drives (-Sample, -SelfTest): canned SMART and NVMe data
# ======================================================================================

function New-DhSmartSector([object[]]$Attrs) {
    $b = New-Object byte[] 512; $b[0] = 0x10
    for ($i = 0; $i -lt $Attrs.Count; $i++) {
        $o = 2 + $i * 12; $a = $Attrs[$i]
        $b[$o] = [byte]$a[0]; $b[($o + 1)] = 0x33; $b[($o + 3)] = [byte]$a[1]; $b[($o + 4)] = [byte]$a[2]
        [uint64]$raw = $a[3]
        for ($k = 0; $k -lt 6; $k++) { $b[($o + 5 + $k)] = [byte]($raw % 256); $raw = [uint64][Math]::Floor($raw / 256) }
    }
    , $b
}

function New-DhThresholdSector([object[]]$Pairs) {
    $b = New-Object byte[] 512; $b[0] = 0x10
    for ($i = 0; $i -lt $Pairs.Count; $i++) { $b[(2 + $i * 12)] = [byte]$Pairs[$i][0]; $b[(3 + $i * 12)] = [byte]$Pairs[$i][1] }
    , $b
}

function New-DhNvmeLog([int]$Warning = 0, [int]$TempC = 38, [int]$Spare = 100, [int]$SpareThr = 10, [int]$Used = 3, [uint64]$Written = 41000000, [uint64]$Read = 52000000,
    [uint64]$Cycles = 812, [uint64]$Hours = 6120, [uint64]$Unsafe = 41, [uint64]$Media = 0, [uint64]$ErrLog = 0) {
    $b = New-Object byte[] 512
    $b[0] = [byte]$Warning
    [BitConverter]::GetBytes([uint16]($TempC + 273)).CopyTo($b, 1)
    $b[3] = [byte]$Spare; $b[4] = [byte]$SpareThr; $b[5] = [byte]$Used
    [BitConverter]::GetBytes($Read).CopyTo($b, 32); [BitConverter]::GetBytes($Written).CopyTo($b, 48)
    [BitConverter]::GetBytes($Cycles).CopyTo($b, 112); [BitConverter]::GetBytes($Hours).CopyTo($b, 128)
    [BitConverter]::GetBytes($Unsafe).CopyTo($b, 144); [BitConverter]::GetBytes($Media).CopyTo($b, 160)
    [BitConverter]::GetBytes($ErrLog).CopyTo($b, 176); [BitConverter]::GetBytes([uint16]($TempC + 273)).CopyTo($b, 200)
    , $b
}

function Get-DhHddThresholds { New-DhThresholdSector @(@(0x01, 6), @(0x03, 0), @(0x05, 36), @(0x07, 30), @(0x0A, 97), @(0xBB, 0), @(0xC5, 0), @(0xC6, 0), @(0xC7, 0)) }

function Get-DhHddData([uint64]$Realloc = 0, [uint64]$Pending = 0, [uint64]$Offline = 0, [uint64]$Crc = 0, [int]$ReallocCur = 100, [int]$Temp = 34, [uint64]$Hours = 21400) {
    New-DhSmartSector @(
        @(0x01, 117, 99, [uint64]158331664), @(0x03, 92, 91, [uint64]0), @(0x04, 100, 100, [uint64]1204), @(0x05, $ReallocCur, $ReallocCur, $Realloc),
        @(0x07, 83, 60, [uint64]214558103), @(0x09, 76, 76, $Hours), @(0x0A, 100, 100, [uint64]0), @(0x0C, 100, 100, [uint64]1198), @(0xBB, 100, 100, [uint64]0),
        @(0xBE, (100 - $Temp), 55, [uint64]$Temp), @(0xC1, 91, 91, [uint64]18220), @(0xC2, $Temp, 45, [uint64]$Temp), @(0xC5, 100, 100, $Pending),
        @(0xC6, 100, 100, $Offline), @(0xC7, 200, 200, $Crc), @(0xF1, 100, 253, [uint64]61224330112))
}

function Get-DhSsdData([int]$Life = 97) {
    New-DhSmartSector @(@(0x05, 100, 100, [uint64]0), @(0x09, 99, 99, [uint64]9820), @(0x0C, 99, 99, [uint64]1402), @(0xAD, $Life, $Life, [uint64]45),
        @(0xBB, 100, 100, [uint64]0), @(0xC2, 66, 52, [uint64]34), @(0xC5, 100, 100, [uint64]0), @(0xC6, 100, 100, [uint64]0), @(0xE9, $Life, $Life, [uint64]0))
}

function New-DhSampleDisk([int]$Number, [string]$Model, [string]$Media, [string]$Bus, [double]$Size, [string]$Serial) {
    $d = New-DhDisk
    $d.Number = $Number; $d.Model = $Model; $d.Media = $Media; $d.Bus = $Bus; $d.Size = $Size; $d.Serial = $Serial; $d.Firmware = '1.0'
    $d.WindowsHealth = 'Healthy'; $d.OpStatus = @('OK'); $d.Sources = @('made-up sample')
    $d
}

function Add-DhSampleSmart($d, [byte[]]$Data, [byte[]]$Thr, $Predict = $false) {
    $s = ConvertFrom-DhSmart $Data $Thr
    $d.Smart = $s.ToArray(); $d.SmartThresholds = ($null -ne $Thr -and $Thr.Length -gt 0); $d.PredictFailure = $Predict
    Set-DhFromSmart $d
    $d
}

function New-DhSampleVolume([string]$Letter, [string]$Label, [double]$SizeGb, [double]$FreeGb) {
    [pscustomobject]@{ Path = $Letter; Letter = $Letter; Label = $Label; FileSystem = 'NTFS'; Size = $SizeGb * 1GB; Free = $FreeGb * 1GB }
}

function Get-DhSampleDisks {
    $tb = 1000000000000
    $a = New-DhSampleDisk 0 'Fakeco NX900 1TB' 'SSD' 'NVMe' $tb 'FKNX0000A1B2C3'
    Set-DhNvme $a (ConvertFrom-DhNvme (New-DhNvmeLog -TempC 41 -Used 6 -Hours 7412 -Cycles 1380 -Unsafe 63 -Written 62100000 -Read 81300000 -ErrLog 1204))
    $a.Volumes = @(New-DhSampleVolume 'C' 'Windows' 930 412.6)
    $b = New-DhSampleDisk 1 'Fakeco NX500 2TB' 'SSD' 'NVMe' (2 * $tb) 'FKNX0000D4E5F6'
    Set-DhNvme $b (ConvertFrom-DhNvme (New-DhNvmeLog -TempC 52 -Used 93 -Spare 14 -SpareThr 10 -Hours 19880 -Cycles 3904 -Unsafe 212 -Media 3 -Written 1610000000 -Read 2020000000))
    $b.Volumes = @(New-DhSampleVolume 'D' 'Games' 1863 191.2)
    $c = Add-DhSampleSmart (New-DhSampleDisk 2 'Fakeco Archive 4TB' 'HDD' 'SATA' (4 * $tb) 'FKAR00004G7H8J') (Get-DhHddData -Realloc 24 -Pending 2 -Crc 7 -Temp 39 -Hours 31220) (Get-DhHddThresholds)
    $c.Rpm = 5400; $c.Volumes = @(New-DhSampleVolume 'E' 'Backup' 3726 1210.4)
    $e = Add-DhSampleSmart (New-DhSampleDisk 3 'Fakeco Classic 1TB' 'HDD' 'SATA' $tb 'FKCL0000K9L0M1') (Get-DhHddData -Realloc 2816 -Pending 48 -Offline 48 -ReallocCur 30 -Hours 52904) (Get-DhHddThresholds) $true
    $e.Rpm = 7200; $e.WindowsHealth = 'Warning'; $e.Volumes = @(New-DhSampleVolume 'F' 'Old data' 931 85)
    $u = New-DhSampleDisk 4 'USB Flash Drive' '' 'USB' 64000000000 ''
    $u.WindowsHealth = ''; $u.OpStatus = @(); $u.Volumes = @(New-DhSampleVolume 'G' 'STICK' 57.6 41.1)
    $all = @($a, $b, $c, $e, $u)
    foreach ($d in $all) { Set-DhVerdict $d }
    $all
}

# ======================================================================================
#  Output
# ======================================================================================

function Show-DhSummary($Disks) {
    $w = Get-DhWidth
    $modelW = [Math]::Max(18, [Math]::Min(40, $w - 60))
    Write-Host ('  {0,3}  {1}  {2}  {3}  {4}  {5}' -f '#', 'Drive'.PadRight($modelW), 'Type'.PadRight(10), 'Size'.PadLeft(7), 'Temp'.PadLeft(6), 'Health') -ForegroundColor DarkGray
    $i = 0
    foreach ($d in $Disks) {
        $i++
        Write-Host ('  {0,3}  ' -f $i) -NoNewline -ForegroundColor DarkGray
        Write-Host (Get-DhCut $d.Model $modelW).PadRight($modelW) -NoNewline -ForegroundColor White
        Write-Host ('  ' + (Get-DhCut ((@($d.Media, $d.Bus) | Where-Object { $_ }) -join ' ') 10).PadRight(10)) -NoNewline -ForegroundColor Gray
        Write-Host ('  ' + (Get-DhSize $d.Size).PadLeft(7)) -NoNewline -ForegroundColor Gray
        $t = if ($null -ne $d.TempC) { "$($d.TempC) $($script:DhDeg)C" } else { '-' }
        Write-Host ('  ' + $t.PadLeft(6)) -NoNewline -ForegroundColor Gray
        Write-Host ('  ' + $d.Verdict.ToUpperInvariant()) -NoNewline -ForegroundColor (Get-DhColor $d.Verdict)
        $first = @($d.Findings | Where-Object { $_.Level -ge 2 } | Select-Object -First 1)
        if ($first.Count) { Write-Host ('  ' + (Get-DhCut $first[0].Text ([Math]::Max(10, $w - $modelW - 50)))) -ForegroundColor DarkGray } else { Write-Host '' }
    }
}

function Write-DhRow([string]$Key, [string]$Value, [string]$Color = 'White') {
    if (-not $Value) { return }
    Write-Host ('    ' + $Key.PadRight(21) + ' ') -NoNewline -ForegroundColor DarkGray
    Write-Host $Value -ForegroundColor $Color
}

function Show-DhDetails($d) {
    Write-Host ''
    Write-Host "  Disk $($d.Number): $($d.Model)" -NoNewline -ForegroundColor White
    Write-Host "   $($d.Verdict.ToUpperInvariant())" -ForegroundColor (Get-DhColor $d.Verdict)
    $facts = @($d.Media, $d.Bus, $(if ($d.Size -gt 0) { Get-DhSize $d.Size }), $(if ($d.Rpm) { '{0:N0} rpm' -f $d.Rpm }), $(if ($d.Firmware) { "firmware $($d.Firmware)" }), $(if ($d.Serial) { "serial $($d.Serial)" })) | Where-Object { $_ }
    Write-Host ('  ' + ($facts -join '  -  ')) -ForegroundColor DarkGray

    Write-Host ''
    Write-Host '    Why' -ForegroundColor Cyan
    foreach ($f in $d.Findings) {
        $c = if ($f.Level -eq 0 -and $d.Verdict -eq 'Unknown') { 'DarkGray' } else { Get-DhLevelColor $f.Level }
        Write-Host '      * ' -NoNewline -ForegroundColor $c; Write-Host $f.Text
    }
    Write-Host '    What to do' -ForegroundColor Cyan
    foreach ($a in $d.Advice) { Write-Host '      > ' -NoNewline -ForegroundColor (Get-DhColor $d.Verdict); Write-Host $a }
    if (@($d.NeedsAdmin).Count) {
        Write-Host '    Needs administrator rights (not read)' -ForegroundColor Cyan
        foreach ($n in $d.NeedsAdmin) { Write-Host "      - $n" -ForegroundColor DarkGray }
    }

    Write-Host ''
    if ($null -ne $d.TempC) {
        $hot = if ($d.WarnTempC -gt 30 -and $d.WarnTempC -lt 120) { $d.WarnTempC } elseif ($d.Media -eq 'HDD') { 55 } else { 70 }
        Write-DhRow 'Temperature' ("$($d.TempC) $($script:DhDeg)C" + $(if ($d.TempMaxC) { " (highest $($d.TempMaxC) $($script:DhDeg)C)" } else { '' })) $(if ($d.TempC -ge $hot) { 'Yellow' } else { 'Green' })
    }
    if ($null -ne $d.PowerOnHours) { Write-DhRow 'Powered on' (Get-DhHours $d.PowerOnHours) }
    if ($null -ne $d.PowerCycles) { Write-DhRow 'Power cycles' ('{0:N0}' -f $d.PowerCycles) }
    if ($null -ne $d.UnsafeShutdowns) { Write-DhRow 'Unsafe shutdowns' ('{0:N0}' -f $d.UnsafeShutdowns) }
    if ($null -ne $d.PercentUsed) { Write-DhRow 'Life used' "$($d.PercentUsed) % of rated endurance" $(if ($d.PercentUsed -ge 100) { 'Red' } elseif ($d.PercentUsed -ge 90) { 'Yellow' } else { 'White' }) }
    elseif ($null -ne $d.LifeLeft) { Write-DhRow 'Life left' "$($d.LifeLeft) %" $(if ($d.LifeLeft -le 10) { 'Yellow' } else { 'White' }) }
    if ($d.Nvme) {
        $n = $d.Nvme
        Write-DhRow 'Available spare' "$($n.AvailableSpare) % (safe level $($n.SpareThreshold) %)" $(if ($n.AvailableSpare -le $n.SpareThreshold) { 'Red' } elseif ($n.AvailableSpare -le $n.SpareThreshold + 10) { 'Yellow' } else { 'White' })
        Write-DhRow 'Critical warning' $(if ($n.CriticalWarning -eq 0) { 'none' } else { '0x{0:X2}' -f $n.CriticalWarning }) $(if ($n.CriticalWarning -eq 0) { 'Green' } else { 'Red' })
        Write-DhRow 'Media errors' ('{0:N0}' -f $n.MediaErrors) $(if ($n.MediaErrors -gt 0) { 'Yellow' } else { 'Green' })
        Write-DhRow 'Error log entries' ('{0:N0}' -f $n.ErrorLogEntries)
        Write-DhRow 'Data written' (Get-DhSize ($n.DataUnitsWritten * 512000))
        Write-DhRow 'Data read' (Get-DhSize ($n.DataUnitsRead * 512000))
        if ($n.WarningTempMinutes -gt 0 -or $n.CriticalTempMinutes -gt 0) { Write-DhRow 'Time too hot' ('{0:N0} min warning, {1:N0} min critical' -f $n.WarningTempMinutes, $n.CriticalTempMinutes) 'Yellow' }
    }
    if ($null -ne $d.ReadErrors) { Write-DhRow 'Read errors' ('{0:N0} ({1:N0} uncorrected)' -f $d.ReadErrors, [double]$d.ReadUncorrected) $(if ($d.ReadUncorrected -gt 0) { 'Yellow' } else { 'White' }) }
    if ($null -ne $d.WriteErrors) { Write-DhRow 'Write errors' ('{0:N0} ({1:N0} uncorrected)' -f $d.WriteErrors, [double]$d.WriteUncorrected) $(if ($d.WriteUncorrected -gt 0) { 'Yellow' } else { 'White' }) }
    $s = @($d.Smart)
    foreach ($id in 0x05, 0xC5, 0xC6, 0xC7) {
        $a = Find-DhAttr $s $id
        if ($a) { Write-DhRow $a.Name ('{0:N0}' -f $a.Count) $(if ($a.Count -gt 0) { if ($id -eq 0xC7) { 'Cyan' } else { 'Yellow' } } else { 'Green' }) }
    }

    if (@($d.Volumes).Count) {
        Write-Host ''
        Write-Host '    Volumes' -ForegroundColor Cyan
        foreach ($v in $d.Volumes) {
            $used = if ($v.Size -gt 0) { 1 - $v.Free / $v.Size } else { 0 }
            $cells = 20; $fill = [int][Math]::Round($used * $cells)
            $name = if ($v.Letter) { "$($v.Letter):" } else { '(no letter)' }
            Write-Host ('      ' + $name.PadRight(12)) -NoNewline -ForegroundColor White
            $bc = if ($used -ge 0.95) { 'Red' } elseif ($used -ge 0.85) { 'Yellow' } else { 'Cyan' }
            Write-Host ($script:DhFull * $fill) -NoNewline -ForegroundColor $bc
            Write-Host ($script:DhLight * ($cells - $fill)) -NoNewline -ForegroundColor DarkGray
            Write-Host ('  {0} free of {1}' -f (Get-DhSpace $v.Free), (Get-DhSpace $v.Size)) -NoNewline -ForegroundColor $(if ($used -ge 0.95) { 'Red' } else { 'White' })
            Write-Host ('  ' + ((@($v.Label, $v.FileSystem) | Where-Object { $_ }) -join ', ')) -ForegroundColor DarkGray
        }
    }

    if ($s.Count) {
        Write-Host ''
        Write-Host '    SMART attributes' -ForegroundColor Cyan
        Write-Host ('      {0,-3} {1,-30} {2,4} {3,4} {4,4}  {5}' -f 'ID', 'Attribute', 'Cur', 'Wst', 'Thr', 'Raw') -ForegroundColor DarkGray
        foreach ($a in $s) {
            $c = switch ($a.Status) { 3 { 'Red' } 2 { 'Yellow' } 1 { 'Cyan' } default { 'Gray' } }
            $thr = if ($a.Threshold -lt 0) { '-' } else { [string]$a.Threshold }
            $tag = switch ($a.Status) { 3 { '  FAILED' } 2 { '  caution' } 1 { '  note' } default { '' } }
            Write-Host ('      {0,-3} {1,-30} {2,4} {3,4} {4,4}  {5}{6}' -f $a.Hex, (Get-DhCut $a.Name 30), $a.Current, $a.Worst, $thr, $a.Display, $tag) -ForegroundColor $c
        }
        if (-not $d.SmartThresholds) { Write-Host '      Thr - : the failure thresholds need administrator rights.' -ForegroundColor DarkGray }
    }
    Write-Host ''
}

function Get-DhReportText($Disks) {
    $sb = New-Object System.Text.StringBuilder
    $line = { param($s) [void]$sb.AppendLine($s) }
    & $line ("pxd Disk Health (CLI) $($script:DhVersion) - " + (Get-Date -Format 'yyyy-MM-dd HH:mm'))
    & $line $(if (Test-DhAdmin) { 'Run as administrator: everything readable was read.' } else { 'Not run as administrator: some details could not be read (listed per drive).' })
    foreach ($d in $Disks) {
        & $line ''
        & $line ("== Disk $($d.Number): $($d.Model)  [$($d.Verdict.ToUpperInvariant())]")
        $row = { param($k, $v) if ($v) { & $line ('   ' + $k.PadRight(20) + ' ' + $v) } }
        & $row 'Type' ((@($d.Media, $d.Bus) | Where-Object { $_ }) -join ', ')
        & $row 'Size' $(if ($d.Size -gt 0) { Get-DhSize $d.Size })
        & $row 'Serial' $d.Serial
        & $row 'Firmware' $d.Firmware
        & $row 'Temperature' $(if ($null -ne $d.TempC) { "$($d.TempC) C" })
        & $row 'Power-on time' $(if ($null -ne $d.PowerOnHours) { Get-DhHours $d.PowerOnHours })
        & $row 'Power cycles' $(if ($null -ne $d.PowerCycles) { '{0:N0}' -f $d.PowerCycles })
        & $row 'Life used' $(if ($null -ne $d.PercentUsed) { "$($d.PercentUsed) %" } elseif ($null -ne $d.LifeLeft) { "$(100 - $d.LifeLeft) %" })
        if ($d.Nvme) {
            & $row 'Available spare' "$($d.Nvme.AvailableSpare) % (safe level $($d.Nvme.SpareThreshold) %)"
            & $row 'Media errors' ('{0:N0}' -f $d.Nvme.MediaErrors)
            & $row 'Critical warning' $(if ($d.Nvme.CriticalWarning -eq 0) { 'none' } else { '0x{0:X2}' -f $d.Nvme.CriticalWarning })
            & $row 'Data written' (Get-DhSize ($d.Nvme.DataUnitsWritten * 512000))
        }
        & $row 'Read errors' $(if ($null -ne $d.ReadErrors) { '{0:N0} ({1:N0} uncorrected)' -f $d.ReadErrors, [double]$d.ReadUncorrected })
        & $row 'Write errors' $(if ($null -ne $d.WriteErrors) { '{0:N0} ({1:N0} uncorrected)' -f $d.WriteErrors, [double]$d.WriteUncorrected })
        foreach ($v in $d.Volumes) { & $row ('Volume ' + $(if ($v.Letter) { "$($v.Letter):" } else { '(no letter)' })) ('{0} free of {1} ({2})' -f (Get-DhSpace $v.Free), (Get-DhSpace $v.Size), $v.FileSystem) }
        & $line '   Why:'
        foreach ($f in $d.Findings) { & $line ("     - [$(Get-DhLevelName $f.Level)] $($f.Text)") }
        & $line '   What to do:'
        foreach ($a in $d.Advice) { & $line "     - $a" }
        if (@($d.NeedsAdmin).Count) { & $line ('   Needs administrator: ' + ($d.NeedsAdmin -join '; ')) }
        if (@($d.Smart).Count) {
            & $line '   SMART attributes:'
            foreach ($a in $d.Smart) { & $line ('     {0,-3} {1,-30} {2,4} {3,4} {4,4}  {5}' -f $a.Hex, $a.Name, $a.Current, $a.Worst, $(if ($a.Threshold -lt 0) { '-' } else { $a.Threshold }), ($a.Display -replace [char]0xB0, '')) }
        }
    }
    $sb.ToString()
}

function Save-DhReport($Disks, [string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    [IO.File]::WriteAllText($full, (Get-DhReportText $Disks), (New-Object Text.UTF8Encoding $false))
    $full
}

function Restart-DhElevated {
    $self = $PSCommandPath
    $exe = (Get-Process -Id $PID).Path
    $set = if ($script:DhInMemory) { "`$env:PXD_INMEMORY='1'; " } else { '' }   # the elevated window doesn't inherit this environment
    $arg = if ($self) { "-NoExit -ExecutionPolicy Bypass -Command `"$set& '$self'`"" }
    else { "-NoExit -ExecutionPolicy Bypass -Command `"$set& ([scriptblock]::Create((irm $($script:DhUrl))))`"" }
    try { Start-Process -FilePath $exe -ArgumentList $arg -Verb RunAs -ErrorAction Stop; $true } catch { Write-Host '  Not elevated (the prompt was cancelled).' -ForegroundColor Yellow; $false }
}

# ======================================================================================
#  Self-test (canned data; reads nothing from this PC)
# ======================================================================================

function Invoke-DhSelfTest {
    $fails = 0
    $check = { param([string]$Name, [bool]$Ok, [string]$Detail = '') if ($Ok) { Write-Host "  [PASS] $Name" -ForegroundColor Green } else { Write-Host "  [FAIL] $Name $Detail" -ForegroundColor Red; $script:DhFails++ } }
    $script:DhFails = 0

    $a = ConvertFrom-DhSmart (Get-DhHddData -Realloc 24 -Pending 2 -Crc 7 -Temp 39) (Get-DhHddThresholds)
    & $check 'SMART: 16 attributes read' ($a.Count -eq 16) $a.Count
    $re = Find-DhAttr $a 0x05
    & $check 'SMART: 05 named, raw and threshold read, Caution' ($re.Name -eq 'Reallocated sectors' -and $re.Count -eq 24 -and $re.Threshold -eq 36 -and $re.Status -eq 2) "$($re.Name) $($re.Count) $($re.Threshold) $($re.Status)"
    & $check 'SMART: C5 Caution, C7 Note, 01 OK' ((Find-DhAttr $a 0xC5).Status -eq 2 -and (Find-DhAttr $a 0xC7).Status -eq 1 -and (Find-DhAttr $a 0x01).Status -eq 0)
    & $check 'SMART: temperature low byte' ((Find-DhAttr $a 0xC2).Low -eq 39)
    & $check 'SMART: 48-bit raw value' ((Find-DhAttr $a 0xF1).Raw -eq [uint64]61224330112) (Find-DhAttr $a 0xF1).Raw
    & $check 'SMART: every attribute named' (@($a | Where-Object { $_.Name -like 'Vendor*' }).Count -eq 0)
    $f = ConvertFrom-DhSmart (Get-DhHddData -Realloc 2816 -ReallocCur 30) (Get-DhHddThresholds)
    & $check 'SMART: at or below threshold = Bad' ((Find-DhAttr $f 0x05).Status -eq 3)
    $nt = ConvertFrom-DhSmart (Get-DhHddData -Realloc 2816 -ReallocCur 30) $null
    & $check 'SMART: no thresholds = unknown, nothing Bad' ($nt.Count -eq 16 -and @($nt | Where-Object { $_.Threshold -ne -1 -or $_.Status -eq 3 }).Count -eq 0)
    $n = ConvertFrom-DhNvme (New-DhNvmeLog -Warning 4 -TempC 47 -Spare 4 -SpareThr 10 -Used 101 -Hours 26001 -Cycles 5005 -Media 12)
    & $check 'NVMe: decoded' ($n.TemperatureC -eq 47 -and $n.AvailableSpare -eq 4 -and $n.PercentUsed -eq 101 -and $n.PowerOnHours -eq 26001 -and $n.PowerCycles -eq 5005 -and $n.MediaErrors -eq 12)
    $big = New-DhNvmeLog; [BitConverter]::GetBytes([uint64]1).CopyTo($big, 136)
    & $check 'NVMe: upper 64 bits counted' ((ConvertFrom-DhNvme $big).PowerOnHours -gt 1.8e19)
    & $check 'NVMe: all-zero log ignored' ($null -eq (ConvertFrom-DhNvme (New-Object byte[] 512)))
    & $check 'NVMe: 6 critical-warning bits named' ((Get-DhCriticalWarnings 0x3F).Count -eq 6)

    $v = { param($d) Set-DhVerdict $d; $d }
    $hdd = { param([byte[]]$data, [byte[]]$thr, $pf = $false) Add-DhSampleSmart (New-DhSampleDisk 0 'HDD' 'HDD' 'SATA' 1e12 '') $data $thr $pf }
    $nv = { param([byte[]]$log) $d = New-DhSampleDisk 0 'NVMe' 'SSD' 'NVMe' 1e12 ''; Set-DhNvme $d (ConvertFrom-DhNvme $log); $d }
    $r = & $v (& $hdd (Get-DhHddData) (Get-DhHddThresholds)); & $check 'HDD clean: Good' ($r.Verdict -eq 'Good' -and $r.PowerOnHours -eq 21400) $r.Verdict
    $r = & $v (& $hdd (Get-DhHddData -Crc 40) (Get-DhHddThresholds)); & $check 'HDD cable errors only: Good + note + cable advice' ($r.Verdict -eq 'Good' -and @($r.Findings | Where-Object { $_.Level -eq 1 }).Count -eq 1 -and ($r.Advice -join ' ') -like '*SATA data cable*')
    $r = & $v (& $hdd (Get-DhHddData -Realloc 8 -Pending 1) (Get-DhHddThresholds)); & $check 'HDD reallocated + pending: Caution' ($r.Verdict -eq 'Caution' -and @($r.Findings | Where-Object { $_.Level -eq 2 }).Count -eq 2)
    $r = & $v (& $hdd (Get-DhHddData -Realloc 3000 -Pending 40 -Offline 40 -ReallocCur 20) (Get-DhHddThresholds) $true); & $check 'HDD failed attribute + predicted: Bad' ($r.Verdict -eq 'Bad' -and $r.Findings[0].Level -eq 3 -and ($r.Advice -join ' ') -like '*Replace this drive*')
    $r = & $v (& $hdd (Get-DhHddData -Temp 58) (Get-DhHddThresholds)); & $check 'HDD at 58 C: Caution + cooling advice' ($r.Verdict -eq 'Caution' -and ($r.Advice -join ' ') -like '*Cool it down*')
    $r = & $v (Add-DhSampleSmart (New-DhSampleDisk 0 'SSD' 'SSD' 'SATA' 1e12 '') (Get-DhSsdData -Life 8) $null); & $check 'SATA SSD 8 % life left: Caution' ($r.Verdict -eq 'Caution' -and $r.LifeLeft -eq 8)
    $r = & $v (& $nv (New-DhNvmeLog)); & $check 'NVMe clean: Good' ($r.Verdict -eq 'Good' -and $r.TempC -eq 38)
    $r = & $v (& $nv (New-DhNvmeLog -Used 92 -Media 3 -Spare 18 -SpareThr 10)); & $check 'NVMe worn + media errors + low spare: Caution (3 reasons)' ($r.Verdict -eq 'Caution' -and @($r.Findings | Where-Object { $_.Level -eq 2 }).Count -eq 3)
    $r = & $v (& $nv (New-DhNvmeLog -Warning 4 -Spare 4 -SpareThr 10)); & $check 'NVMe reliability + spare below threshold: Bad (2 reasons)' ($r.Verdict -eq 'Bad' -and @($r.Findings | Where-Object { $_.Level -eq 3 }).Count -eq 2)
    $r = & $v (& $nv (New-DhNvmeLog -Used 100)); & $check 'NVMe 100 % used: Bad' ($r.Verdict -eq 'Bad')
    $r = & $v (& $nv (New-DhNvmeLog -Warning 2 -TempC 79)); & $check 'NVMe over temperature: Caution' ($r.Verdict -eq 'Caution')
    $d = New-DhDisk; $d.WindowsHealth = 'Unhealthy'; $r = & $v $d; & $check 'Windows Unhealthy: Bad' ($r.Verdict -eq 'Bad')
    $d = New-DhDisk; $d.WindowsHealth = 'Healthy'; $d.OpStatus = @('Predictive Failure'); $r = & $v $d; & $check 'Predictive Failure: Bad' ($r.Verdict -eq 'Bad')
    $d = New-DhDisk; $d.WindowsHealth = 'Healthy'; $d.ReadErrors = 10; $d.ReadUncorrected = 2; $r = & $v $d; & $check 'Uncorrected read errors: Caution' ($r.Verdict -eq 'Caution')
    $d = New-DhDisk; $d.Bus = 'USB'; $r = & $v $d; & $check 'Nothing readable: Unknown' ($r.Verdict -eq 'Unknown' -and ($r.Advice -join ' ') -like '*USB*')
    $s = Get-DhSampleDisks
    & $check 'Sample drives: Good, Caution, Caution, Bad, Unknown' ((($s | ForEach-Object { $_.Verdict }) -join ',') -eq 'Good,Caution,Caution,Bad,Unknown') (($s | ForEach-Object { $_.Verdict }) -join ',')
    $txt = Get-DhReportText $s
    & $check 'Report text has every verdict and the SMART table' ($txt -like '*`[GOOD`]*' -and $txt -like '*`[BAD`]*' -and $txt -like '*`[UNKNOWN`]*' -and $txt -like '*Reallocated sectors*')
    $native = Get-DhNative
    & $check 'Driver calls compile in memory' ($null -ne $native)
    & $check 'Driver calls found again on a second run (no second definition)' ([object]::ReferenceEquals($native, (Get-DhNative)))

    Write-Host ''
    if ($script:DhFails -eq 0) { Write-Host '  RESULT: all checks passed' -ForegroundColor Green } else { Write-Host "  RESULT: $($script:DhFails) check(s) FAILED" -ForegroundColor Red }
    $script:DhFails
}

# ======================================================================================
#  Console
# ======================================================================================

function Read-DhAll([bool]$Made) {
    if ($Made) { return @(Get-DhSampleDisks) }
    Write-Host '  Reading your drives...' -ForegroundColor DarkCyan
    @(Get-DhDisks)
}

function Show-DhOverview($Disks, [bool]$Admin) {
    Write-DhTitle "Drives ($(@($Disks).Count))"
    if (-not @($Disks).Count) { Write-Host '  No drives found: Windows did not list any physical drives.' -ForegroundColor Yellow; return }
    Show-DhSummary $Disks
    $bad = @($Disks | Where-Object { $_.Verdict -eq 'Bad' }).Count; $cau = @($Disks | Where-Object { $_.Verdict -eq 'Caution' }).Count
    Write-Host ''
    if ($bad) { Write-Host "  $bad drive(s) need replacing: back up now. Open them for what to do." -ForegroundColor Red }
    if ($cau) { Write-Host "  $cau drive(s) need watching: back up what matters. Open them for why." -ForegroundColor Yellow }
    if (-not $bad -and -not $cau) { Write-Host '  No problems found.' -ForegroundColor Green }
    if (-not $Admin) { Write-Host '  Not administrator: error counters and SATA SMART attributes need an elevated prompt (A).' -ForegroundColor DarkGray }
}

function Start-DhConsole([bool]$Made) {
    Show-PdHeader -Name 'Disk Health' -Version '1.0.0' -Command 'irm pxdtek.com/dh|iex'
    if ($script:DhInMemory) { Write-Host '  In-memory: nothing is saved on this PC unless you save a report.' -ForegroundColor DarkGray }
    if ($Made) { Write-Host '  Sample: made-up drives, not this PC''s.' -ForegroundColor DarkYellow }
    $admin = Test-DhAdmin
    $disks = Read-DhAll $Made
    $show = $true
    while (-not $script:DhEof) {
        if ($show) { Show-DhOverview $disks $admin }
        $show = $true
        Write-Host ''
        Write-Host "  Number for details   R read again   S save a report   $(if (-not $admin) { 'A restart as administrator   ' })Q quit" -ForegroundColor DarkGray
        $k = Read-DhKey '  Choose'
        $n = 0
        if ([int]::TryParse($k, [ref]$n)) {
            if ($n -ge 1 -and $n -le @($disks).Count) { Show-DhDetails $disks[$n - 1]; [void](Read-DhKey '  Enter for the list') } else { Write-Host "  There's no $n." -ForegroundColor Yellow }
            continue
        }
        switch -Regex ($k) {
            '^(?i)q$' { return }
            '^$' { return }
            '^(?i)r$' { $disks = Read-DhAll $Made; break }
            '^(?i)s$' {
                $desk = [Environment]::GetFolderPath('Desktop')
                if (-not $desk -or -not (Test-Path -LiteralPath $desk)) { $desk = [IO.Path]::GetTempPath() }   # SYSTEM has no desktop
                $default = Join-Path $desk ("disk-health-$(Get-Date -Format 'yyyyMMdd-HHmm').txt")
                $p = Read-DhKey "  Save the report as (Enter = $default)"
                if ($script:DhEof) { break }
                if (-not $p) { $p = $default }
                try { Write-Host "  Saved $(Save-DhReport $disks $p)" -ForegroundColor Green } catch { Write-Host "  Couldn't save: $($_.Exception.Message)" -ForegroundColor Yellow }
                $show = $false
                break
            }
            '^(?i)a$' { if (-not $admin -and (Restart-DhElevated)) { Write-Host '  Opened an elevated window; this one can be closed.' -ForegroundColor Green }; $show = $false; break }
            default { Write-Host '  Type a number, R, S or Q.' -ForegroundColor Yellow; $show = $false }
        }
    }
}

# ---- PD header ---------------------------------------------------------------------------------------------------
# The pxd logo beside the tool's name, shown when a pxdtek CLI tool starts. The master copy is cli/PdHeader.ps1 in the
# pxdtek repo; each tool carries a copy (they run through irm | iex, so they can't load it). tools/sync-header.ps1
# copies it into them.
# Ten drawings of the logo, from tools/pdlogos.mjs: solid blocks, braille dots, shades and plain ASCII, tilted like the
# logo or upright, the pxd in white and the ring in cyan. They're stored as gzip + base64 so this stays ASCII and
# irm | iex never trips on encoding. Each time, one is picked at random from those that fit the window (braille only
# in Windows Terminal or VS Code, whose fonts have the dots); a window too narrow for any gets a one-line header.
# Nothing is kept between runs: under irm | iex the script scope is the caller's own session.

# A random logo no wider than $Room (@{ Style; Width; Text = lines; Color = lines }), or $null if none fits.
function Get-PdLogo([int]$Room = [int]::MaxValue) {
    $logos = @(
        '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'
    ) -join ''
    $all = @()
    try {
        $gz = New-Object IO.Compression.GZipStream((New-Object IO.MemoryStream(, [Convert]::FromBase64String($logos))), ([IO.Compression.CompressionMode]::Decompress))
        $body = (New-Object IO.StreamReader($gz, [Text.Encoding]::UTF8)).ReadToEnd()
        foreach ($chunk in ($body -split "`n~`n")) {
            $l = $chunk -split "`n"
            $head = $l[0] -split ' '
            $n = [int]$head[2]
            $all += @{ Style = $head[0]; Width = [int]$head[1]; Text = $l[1..$n]; Color = $l[($n + 1)..(2 * $n)] }
        }
    } catch { return $null }
    $dots = [bool]($env:WT_SESSION -or $env:TERM_PROGRAM -eq 'vscode')
    $fit = @($all | Where-Object { ($dots -or $_.Style -ne 'd') -and $_.Width -le $Room })
    if (-not $fit.Count) { return $null }
    $fit[(Get-Random -Maximum $fit.Count)]
}

# Line $Row of a logo in its colours (W the pxd, C the ring, D its faint edge), no newline; -Pad fills it to the
# logo's width. A row past the logo's end writes only the padding.
function Write-PdLogoLine($Logo, [int]$Row, [switch]$Pad) {
    $line = ''; $mask = ''
    if ($Row -ge 0 -and $Row -lt $Logo.Text.Count) { $line = [string]$Logo.Text[$Row]; $mask = [string]$Logo.Color[$Row] }
    $colors = @{ 'W' = 'White'; 'C' = 'Cyan'; 'D' = 'DarkCyan' }
    # one colour run at a time; spaces join whichever run they're in
    $run = ''; $col = 'Cyan'
    for ($k = 0; $k -lt $line.Length; $k++) {
        $c = $col
        if ($line[$k] -ne ' ' -and $k -lt $mask.Length -and $colors.ContainsKey([string]$mask[$k])) { $c = $colors[[string]$mask[$k]] }
        if ($c -ne $col -and $run) { Write-Host $run -NoNewline -ForegroundColor $col; $run = '' }
        $col = $c; $run += $line[$k]
    }
    if ($run) { Write-Host $run -NoNewline -ForegroundColor $col }
    if ($Pad -and $line.Length -lt $Logo.Width) { Write-Host (' ' * ($Logo.Width - $line.Length)) -NoNewline }
}

function Show-PdHeader {
    param([string]$Name, [string]$Version = '', [string[]]$About = @(), [string]$Command = '')
    $text = New-Object System.Collections.Generic.List[object]
    $text.Add(@($Name, 'White'))
    $text.Add(@(((@($Version, 'pxdtek.com') | Where-Object { $_ }) -join '  -  '), 'DarkGray'))
    if ($About) { $text.Add(@('', 'Gray')); foreach ($a in $About) { $text.Add(@($a, 'Gray')) } }
    if ($Command) { $text.Add(@('', 'Gray')); $text.Add(@($Command, 'DarkCyan')) }
    $textWidth = ($text | ForEach-Object { $_[0].Length } | Measure-Object -Maximum).Maximum

    $w = 0
    try { $w = $Host.UI.RawUI.WindowSize.Width } catch {}
    $logo = Get-PdLogo $(if ($w -gt 0) { $w - $textWidth - 7 } else { [int]::MaxValue })

    Write-Host ''
    if (-not $logo) {
        Write-Host '  (pd) ' -NoNewline -ForegroundColor Cyan
        Write-Host $Name -NoNewline -ForegroundColor White
        Write-Host $(if ($Version) { "  $Version" } else { '' }) -ForegroundColor DarkGray
        Write-Host ''
        return
    }
    $rows = $logo.Text.Count
    $top = [Math]::Max(0, [Math]::Floor(($rows - $text.Count) / 2))
    for ($i = 0; $i -lt [Math]::Max($rows, $top + $text.Count); $i++) {
        $j = $i - $top
        $say = $j -ge 0 -and $j -lt $text.Count -and $text[$j][0]
        Write-Host '  ' -NoNewline
        Write-PdLogoLine $logo $i -Pad:$say
        if ($say) { Write-Host ('    ' + $text[$j][0]) -NoNewline -ForegroundColor $text[$j][1] }
        Write-Host ''
    }
    Write-Host ''
}
# ---- end of PD header --------------------------------------------------------------------------------------------

# ======================================================================================
#  Entry
# ======================================================================================

if ($env:OS -ne 'Windows_NT') { Write-Host 'pxd Disk Health reads Windows drives, so it runs on Windows only.' -ForegroundColor Yellow; return }

if ($SelfTest) {
    Write-Host ''
    Write-Host "  pxd Disk Health (CLI) $($script:DhVersion) self-test, PowerShell $($PSVersionTable.PSVersion)" -ForegroundColor Cyan
    [void](Invoke-DhSelfTest)
    return
}

if ($List -or $Report) {
    $disks = if ($Sample) { @(Get-DhSampleDisks) } else { @(Get-DhDisks) }
    if ($List) {
        $shown = if ($Disk -ge 0) { @($disks | Where-Object { $_.Number -eq $Disk }) } else { $disks }
        Show-DhOverview $disks (Test-DhAdmin)
        foreach ($d in $shown) { Show-DhDetails $d }
    }
    if ($Report) { Write-Host "  Saved $(Save-DhReport $disks $Report)" -ForegroundColor Green }
    return
}

Start-DhConsole ([bool]$Sample)
