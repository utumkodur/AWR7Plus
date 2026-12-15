<#
.SYNOPSIS
    Zero-WMI background performance, handle-leak & WMI-churn profiler for AWR7Plus.exe (v2.4).
.DESCRIPTION
    Monitors AWR7Plus.exe and all WmiPrvSE.exe instances at BelowNormal priority without
    issuing any WMI/CIM queries in the sampling loop. Uses native Win32 API calls
    (GetProcessIoCounters, GetGuiResources) and .NET Process objects to record CPU, Private RAM,
    Working Set, OS handles, GDI/USER handles, threads, disk I/O activities, and WMI host activity
    into a culture-invariant CSV and a summary report.

    v2.4 fixes the leak baseline:
      * Resting-state baseline: the reference level is the MEDIAN of the QUIETEST 10-minute window
        after warm-up (sliding 10-min window, 60 s step), not the first 10 minutes. A post-launch
        handle ratchet, a profile apply or provider-host churn sitting inside that first window can
        no longer define the baseline (a 4 h run that still held a burst there reported a
        meaningless "-329 handles vs baseline"). The same window feeds the Private RAM baseline and
        the per-type handle.exe baseline.
      * The summary now also reports the first-window median with its distance above the resting
        level, so the size of the settling burst stays visible without contaminating the verdict.

    v2.3 adds leak-attribution tooling:
      * GDI_Handles / USER_Handles columns (GetGuiResources) for WPF handle tracking.
      * WmiPrvSE_Instance_Delta for correlating app handles with provider-host churn.
      * Periodic per-type handle snapshots via Sysinternals handle.exe (-s -p <pid>) written to a
        separate long-format CSV (Timestamp, Elapsed_Sec, Type, Count) plus a first/last diff in
        the summary (top gainers / losers).
      * Marker file (markers.txt) merged into the CSV Marker column and the event log, so user
        actions can be timestamped. The AWR7+ application log is optionally tailed, so every new
        non-Hardware line (User/Warn/Error/Info) becomes an event and a CSV marker automatically.
      * Warm-up aware baseline compared against a handles/min trend instead of the naive
        first-vs-last delta.
      * Sustained-rise detector (longest run of consecutive +10-handle 10-min windows) plus a
        step/jump detector (>= 15 handles in one sample) that reports the adjacent marker / app-log
        line, so event-driven WMI churn is separated from a genuine slow leak.
      * Sampling-gap detection (suspend/resume) and application-log rollover following at midnight.
.PARAMETER ProcessName
    Target process name without the .exe extension (default: AWR7Plus).
.PARAMETER LogDir
    Output directory for telemetry logs (default: .\diag_logs next to this script).
.PARAMETER IntervalSeconds
    Sampling interval in seconds (default: 5).
.PARAMETER DurationMinutes
    Optional session duration limit in minutes (0 = run until Ctrl+C). For a 4 h soak use 240.
.PARAMETER WarmupMinutes
    Samples from the first N minutes are excluded from the leak baseline / trend (default: 10).
    Use 20-25 after a fresh application start: the launch handle ratchet can last that long, and the
    baseline is taken from the quietest window that follows, not from the first one.
.PARAMETER HandleSnapshotSec
    Interval between handle.exe per-type snapshots in seconds (default: 60, 0 = disabled).
.PARAMETER HandleToolPath
    Explicit path to handle.exe / handle64.exe. By default .\handle\handle.exe next to this
    script, then ..\tools\handle\handle.exe, then PATH.
.PARAMETER AppLogPath
    AWR7+ application log to tail (awr7plus_YYYYMMDD.log). Empty = auto-detect the newest
    awr7plus_*.log in the known deployment / build log folders. 'none' = disable tailing.
.PARAMETER AppLogIncludeHardware
    Also capture 'Hardware' log lines (LED/PWM spam). Off by default.
.PARAMETER MarkerFile
    Annotation file (default: <LogDir>\markers.txt). Append a line to timestamp an action.
.PARAMETER Label
    Free-form scenario tag (e.g. A1-idle, A2-sensors, A3-ui) written to the console header,
    the event log and the summary report, so several soak runs can be told apart.
.PARAMETER NoElevate
    Do not self-elevate (used for automated smoke tests; handle.exe may then miss some handles).
.EXAMPLE
    .\AWR7Plus-PERFMONITOR.ps1 -Label A1-idle -DurationMinutes 240 -HandleSnapshotSec 60
.EXAMPLE
    .\AWR7Plus-PERFMONITOR.ps1 -Label A2-sensors -DurationMinutes 180 -LogDir .\diag_logs\A2
.EXAMPLE
    .\AWR7Plus-PERFMONITOR.ps1 -IntervalSeconds 2 -DurationMinutes 1 -WarmupMinutes 0 -HandleSnapshotSec 15
#>

[CmdletBinding()]
param(
    [string]$ProcessName = "AWR7Plus",
    [string]$LogDir = "",
    [int]$IntervalSeconds = 5,
    [int]$DurationMinutes = 0,
    [int]$WarmupMinutes = 10,
    [int]$HandleSnapshotSec = 60,
    [string]$HandleToolPath = "",
    [string]$AppLogPath = "",
    [switch]$AppLogIncludeHardware,
    [string]$MarkerFile = "",
    [string]$Label = "",
    [switch]$NoElevate
)

# --- 1. SELF-ELEVATION TO ADMINISTRATOR ---
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $NoElevate -and -not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Warning "Re-launching with Administrator privileges (required for full I/O, handle.exe and WmiPrvSE telemetry)..."
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -ProcessName `"$ProcessName`" -IntervalSeconds $IntervalSeconds -DurationMinutes $DurationMinutes -WarmupMinutes $WarmupMinutes -HandleSnapshotSec $HandleSnapshotSec"
    if (-not [string]::IsNullOrWhiteSpace($LogDir)) { $argList += " -LogDir `"$LogDir`"" }
    if (-not [string]::IsNullOrWhiteSpace($HandleToolPath)) { $argList += " -HandleToolPath `"$HandleToolPath`"" }
    if (-not [string]::IsNullOrWhiteSpace($AppLogPath)) { $argList += " -AppLogPath `"$AppLogPath`"" }
    if (-not [string]::IsNullOrWhiteSpace($MarkerFile)) { $argList += " -MarkerFile `"$MarkerFile`"" }
    if (-not [string]::IsNullOrWhiteSpace($Label)) { $argList += " -Label `"$Label`"" }
    if ($AppLogIncludeHardware) { $argList += " -AppLogIncludeHardware" }
    Start-Process powershell.exe -ArgumentList $argList -Verb RunAs
    exit
}

# --- 2. LOW-PRIORITY EXECUTION (ZERO IMPACT ON SYSTEM / GAMES) ---
$currentProc = [System.Diagnostics.Process]::GetCurrentProcess()
$currentProc.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::BelowNormal
try { $Host.UI.RawUI.WindowTitle = "$ProcessName PRO Diagnostics v2.4 (Zero-WMI)" } catch {}

# --- 3. NATIVE WIN32 API (Zero-WMI process I/O + GDI/USER handles) ---
$NativeSource = @"
using System;
using System.Runtime.InteropServices;

public struct Awr7IoCountersV23
{
    public ulong ReadOperationCount;
    public ulong WriteOperationCount;
    public ulong OtherOperationCount;
    public ulong ReadTransferCount;
    public ulong WriteTransferCount;
    public ulong OtherTransferCount;
}

public static class Awr7NativeApiV23
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out Awr7IoCountersV23 lpIoCounters);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    public static bool TryGetIoCounters(IntPtr handle, out Awr7IoCountersV23 counters)
    {
        counters = new Awr7IoCountersV23();
        if (handle == IntPtr.Zero) return false;
        return GetProcessIoCounters(handle, out counters);
    }

    public static uint GetGdiHandles(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return 0;
        try { return GetGuiResources(handle, 0); } catch { return 0; }
    }

    public static uint GetUserHandles(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return 0;
        try { return GetGuiResources(handle, 1); } catch { return 0; }
    }
}
"@

if (-not ("Awr7NativeApiV23" -as [type])) {
    Add-Type -TypeDefinition $NativeSource -Language CSharp
}

# --- 4. OUTPUT DIRECTORY & LOG FILE SETUP ---
if ([string]::IsNullOrWhiteSpace($LogDir)) {
    $baseDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { (Get-Location).Path }
    $LogDir = Join-Path $baseDir "diag_logs"
}
if (-not (Test-Path -LiteralPath $LogDir)) {
    New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
}

$SessionTimestamp = Get-Date -Format "yyyyMMdd_HHmmss"
$CsvPath = Join-Path $LogDir "${ProcessName}_Perf_${SessionTimestamp}.csv"
$HandleCsvPath = Join-Path $LogDir "${ProcessName}_Handles_${SessionTimestamp}.csv"
$EventLogPath = Join-Path $LogDir "${ProcessName}_Events_${SessionTimestamp}.log"
$SummaryPath = Join-Path $LogDir "${ProcessName}_Summary_${SessionTimestamp}.txt"

if ([string]::IsNullOrWhiteSpace($MarkerFile)) {
    $MarkerFile = Join-Path $LogDir "markers.txt"
}
$MarkerDir = Split-Path -Parent $MarkerFile
if ($MarkerDir -and -not (Test-Path -LiteralPath $MarkerDir)) {
    New-Item -ItemType Directory -Path $MarkerDir -Force | Out-Null
}
if (-not (Test-Path -LiteralPath $MarkerFile)) {
    Set-Content -LiteralPath $MarkerFile -Encoding UTF8 -Value @(
        "# AWR7+ marker file - dopisz linie, aby oznaczyc akcje w CSV (kolumna Marker).",
        "# Przyklad: open SENSORS tab"
    )
}

$Inv = [System.Globalization.CultureInfo]::InvariantCulture

function Write-EventLogMessage {
    param([string]$Message, [string]$Level = "INFO")
    $ts = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $line = "[$ts] [$Level] $Message"
    Add-Content -LiteralPath $EventLogPath -Value $line -Encoding UTF8
    switch ($Level) {
        "WARN"  { Write-Host $line -ForegroundColor Yellow }
        "ERROR" { Write-Host $line -ForegroundColor Red }
        "ALERT" { Write-Host $line -ForegroundColor Magenta }
        "MARK"  { Write-Host $line -ForegroundColor Cyan }
        default { Write-Host $line -ForegroundColor Gray }
    }
}

function Format-Num {
    param([double]$Value, [int]$Decimals = 2)
    return ([Math]::Round($Value, $Decimals)).ToString("0.##", $Inv)
}

function Format-CsvField {
    param([string]$Value)
    if ($null -eq $Value) { return "" }
    if ($Value -match '[",\r\n]') { return '"' + $Value.Replace('"', '""') + '"' }
    return $Value
}

function Resolve-HandleTool {
    param([string]$Explicit)
    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) { $candidates.Add($Explicit) }
    if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
        $candidates.Add((Join-Path $PSScriptRoot "handle\handle.exe"))
        $candidates.Add((Join-Path $PSScriptRoot "handle\handle64.exe"))
        $parent = Split-Path $PSScriptRoot -Parent
        if ($parent) {
            $candidates.Add((Join-Path $parent "tools\handle\handle.exe"))
            $candidates.Add((Join-Path $parent "tools\handle\handle64.exe"))
        }
    }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    foreach ($name in @("handle64.exe", "handle.exe")) {
        $cmd = Get-Command $name -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
    }
    return $null
}

function Resolve-AppLogPath {
    $dirs = New-Object System.Collections.Generic.List[string]
    $dirs.Add("D:\instal\drivers\aurora_r7\AWR7Plus\logs")
    if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
        $parent = Split-Path $PSScriptRoot -Parent
        if ($parent) {
            $dirs.Add((Join-Path $parent "src\AWR7Plus\bin\Release\net10.0-windows\win-x64\logs"))
            $dirs.Add((Join-Path $parent "logs"))
        }
    }
    $best = $null
    $bestTime = [datetime]::MinValue
    foreach ($dir in $dirs) {
        if (-not (Test-Path -LiteralPath $dir)) { continue }
        $file = Get-ChildItem -LiteralPath $dir -Filter "awr7plus_*.log" -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($file -and $file.LastWriteTime -gt $bestTime) {
            $bestTime = $file.LastWriteTime
            $best = $file.FullName
        }
    }
    return $best
}

# Reads only the bytes appended since the last call. Keeps a partial trailing line in $Buffer.
function Read-AppendedLines {
    param(
        [string]$Path,
        [ref]$Offset,
        [ref]$Buffer
    )
    $lines = New-Object System.Collections.Generic.List[string]
    if ([string]::IsNullOrWhiteSpace($Path)) { return $lines }
    if (-not (Test-Path -LiteralPath $Path)) { return $lines }
    try {
        $length = (Get-Item -LiteralPath $Path).Length
        if ($length -lt $Offset.Value) {
            $Offset.Value = [long]0
            $Buffer.Value = ""
        }
        if ($length -eq $Offset.Value) { return $lines }

        $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        try {
            $stream.Position = $Offset.Value
            $remaining = [int]($stream.Length - $stream.Position)
            if ($remaining -le 0) { return $lines }
            $bytes = New-Object byte[] $remaining
            $read = $stream.Read($bytes, 0, $remaining)
            $Offset.Value = $stream.Position
        } finally {
            $stream.Dispose()
        }

        $text = [string]$Buffer.Value + [System.Text.Encoding]::UTF8.GetString($bytes, 0, $read)
        $Buffer.Value = ""
        $split = $text -split "`r?`n"
        for ($i = 0; $i -lt ($split.Count - 1); $i++) {
            if ($split[$i].Length -gt 0) { $lines.Add($split[$i]) }
        }
        $Buffer.Value = $split[$split.Count - 1]
    } catch {
        # A locked/rotated log must never break the sampling loop.
    }
    return $lines
}

function Invoke-HandleSnapshot {
    param(
        [string]$ToolPath,
        [int]$TargetPid
    )
    $counts = @{}
    $total = -1
    try {
        $output = & $ToolPath -accepteula -nobanner -s -p $TargetPid 2>&1
    } catch {
        return $null
    }
    foreach ($line in $output) {
        $text = [string]$line
        if ($text -match '^\s*(?<type>.+?)\s*:\s*(?<count>\d+)\s*$') {
            $type = $Matches['type'].Trim()
            $count = [int]$Matches['count']
            if ($type -eq 'Total handles') { $total = $count; continue }
            if ($counts.ContainsKey($type)) { $counts[$type] = $counts[$type] + $count }
            else { $counts[$type] = $count }
        }
    }
    if ($counts.Count -eq 0) { return $null }
    return [pscustomobject]@{ Counts = $counts; Total = $total }
}

# Least-squares slope of Field vs Elapsed_Sec, expressed per minute.
function Get-TrendSlopePerMin {
    param($Rows, [string]$Field)
    $n = 0
    $sx = 0.0; $sy = 0.0; $sxy = 0.0; $sxx = 0.0
    foreach ($row in $Rows) {
        $x = [double]$row.Elapsed_Sec
        $y = [double]$row.$Field
        $n++
        $sx += $x; $sy += $y; $sxy += $x * $y; $sxx += $x * $x
    }
    if ($n -lt 3) { return 0.0 }
    $denominator = ($n * $sxx) - ($sx * $sx)
    if ($denominator -eq 0) { return 0.0 }
    return ((($n * $sxy) - ($sx * $sy)) / $denominator) * 60.0
}

# Median of a numeric field - robust baseline that ignores single-sample outliers.
function Get-MedianValue {
    param($Rows, [string]$Field)
    if ($null -eq $Rows) { return 0.0 }
    $values = @($Rows | ForEach-Object { [double]$_.$Field } | Sort-Object)
    $count = $values.Count
    if ($count -eq 0) { return 0.0 }
    if ($count % 2 -eq 1) { return [double]$values[[int](($count - 1) / 2)] }
    $mid = [int]($count / 2)
    return ([double]$values[$mid - 1] + [double]$values[$mid]) / 2.0
}

# Resting-state baseline: MEDIAN of the quietest rolling window (default 10 min, 60 s step) among the
# supplied rows, i.e. the calmest sustained state the process actually reached. A burst (post-launch
# handle ratchet, profile apply, WMI host churn) therefore cannot define the reference level.
# Sessions shorter than one window fall back to the median of all rows, so a short smoke run still
# produces a report instead of an empty baseline.
function Get-RestingBaseline {
    param($Rows, [string]$Field, [double]$WindowSec = 600.0, [double]$StepSec = 60.0)
    $empty = [pscustomobject]@{ Median = 0.0; StartRow = $null; EndRow = $null; Samples = 0; SpanSec = 0.0; Valid = $false }
    if ($null -eq $Rows) { return $empty }
    $ordered = @($Rows | Sort-Object { [double]$_.Elapsed_Sec })
    $rowCount = $ordered.Count
    if ($rowCount -eq 0) { return $empty }

    $elapsed = New-Object System.Collections.Generic.List[double]
    foreach ($row in $ordered) { $elapsed.Add([double]$row.Elapsed_Sec) }
    $firstElapsed = $elapsed[0]
    $lastElapsed = $elapsed[$rowCount - 1]

    # Whole session shorter than one window - the run itself is the only window available.
    if (($lastElapsed - $firstElapsed) -lt $WindowSec) {
        return [pscustomobject]@{
            Median   = [double](Get-MedianValue -Rows $ordered -Field $Field)
            StartRow = $ordered[0]
            EndRow   = $ordered[$rowCount - 1]
            Samples  = $rowCount
            SpanSec  = $lastElapsed - $firstElapsed
            Valid    = ($rowCount -ge 3)
        }
    }

    $best = $null
    $lo = 0
    $hi = 0
    $grid = $firstElapsed
    while ($grid -le ($lastElapsed - $WindowSec + 0.0001)) {
        while ($lo -lt $rowCount -and $elapsed[$lo] -lt $grid) { $lo++ }
        if ($hi -lt $lo) { $hi = $lo }
        while ($hi -lt $rowCount -and $elapsed[$hi] -lt ($grid + $WindowSec)) { $hi++ }
        $windowCount = $hi - $lo
        if ($windowCount -ge 3) {
            $slice = @($ordered[$lo..($hi - 1)])
            $median = [double](Get-MedianValue -Rows $slice -Field $Field)
            if ($null -eq $best -or $median -lt $best.Median) {
                $best = [pscustomobject]@{
                    Median   = $median
                    StartRow = $ordered[$lo]
                    EndRow   = $ordered[$hi - 1]
                    Samples  = $windowCount
                    SpanSec  = $elapsed[$hi - 1] - $elapsed[$lo]
                    Valid    = $true
                }
            }
        }
        $grid += $StepSec
    }
    if ($null -ne $best) { return $best }

    return [pscustomobject]@{
        Median   = [double](Get-MedianValue -Rows $ordered -Field $Field)
        StartRow = $ordered[0]
        EndRow   = $ordered[$rowCount - 1]
        Samples  = $rowCount
        SpanSec  = $lastElapsed - $firstElapsed
        Valid    = ($rowCount -ge 3)
    }
}

# Human-readable resting window: start-end clock time plus its real length, so a short smoke run
# cannot be mistaken for a full 10-minute reference window.
function Format-RestingWindow {
    param($Resting)
    if ($null -eq $Resting -or $null -eq $Resting.StartRow) { return "-" }
    return ("{0}-{1}, {2}s" -f $Resting.StartRow.Timestamp.Substring(11), $Resting.EndRow.Timestamp.Substring(11), [int]$Resting.SpanSec)
}

# --- 5. RESOLVE OPTIONAL TOOLS ---
$HandleTool = $null
if ($HandleSnapshotSec -gt 0) {
    $HandleTool = Resolve-HandleTool -Explicit $HandleToolPath
}
$HandleSnapshotsEnabled = ($HandleSnapshotSec -gt 0 -and -not [string]::IsNullOrWhiteSpace($HandleTool))

$AppLogTailed = $false
if ($AppLogPath -ne "none") {
    if ([string]::IsNullOrWhiteSpace($AppLogPath)) { $AppLogPath = Resolve-AppLogPath }
    if (-not [string]::IsNullOrWhiteSpace($AppLogPath) -and (Test-Path -LiteralPath $AppLogPath)) {
        $AppLogTailed = $true
    }
}

# --- 6. INITIALIZE TELEMETRY STATE ---
$LogicalCores = [Environment]::ProcessorCount
if ($LogicalCores -lt 1) { $LogicalCores = 1 }

$CsvFields = @(
    "Timestamp", "Elapsed_Sec", "App_Status", "PID",
    "CPU_Total_Pct", "CPU_SingleCore_Pct", "CPU_Kernel_Pct",
    "RAM_Private_MB", "RAM_WorkingSet_MB",
    "Handles_Count", "GDI_Handles", "USER_Handles", "Threads_Count",
    "IO_Read_Ops_Sec", "IO_Write_Ops_Sec", "IO_Read_KB_Sec", "IO_Write_KB_Sec",
    "WmiPrvSE_Instances_Count", "WmiPrvSE_Instance_Delta",
    "WmiPrvSE_Total_CPU_Pct", "WmiPrvSE_Total_RAM_MB", "WmiPrvSE_Total_Handles",
    "AppLog_New_Lines", "Marker"
)
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$CsvWriter = New-Object System.IO.StreamWriter($CsvPath, $false, $Utf8NoBom)
$CsvWriter.WriteLine(($CsvFields -join ","))
$CsvWriter.Flush()

$HandleCsvWriter = $null
if ($HandleSnapshotsEnabled) {
    $HandleCsvWriter = New-Object System.IO.StreamWriter($HandleCsvPath, $false, $Utf8NoBom)
    $HandleCsvWriter.WriteLine("Timestamp,Elapsed_Sec,Type,Count")
    $HandleCsvWriter.Flush()
}

$PrevTime = $null
$PrevAppPid = $null
$PrevAppTotalCpuMs = 0.0
$PrevAppPrivCpuMs = 0.0
$PrevAppReadOps = [uint64]0
$PrevAppWriteOps = [uint64]0
$PrevAppReadBytes = [uint64]0
$PrevAppWriteBytes = [uint64]0
$PrevWmiCpuMap = @{}
$PrevWmiInstances = -1

$StartTime = Get-Date
$SampleCount = 0
$OnlineSamples = 0
$CpuSamplesUsed = 0
$LastKnownPid = $null

$FirstRamMB = $null
$LastRamMB = $null
$MinRamMB = [double]::MaxValue
$MaxRamMB = 0.0
$FirstHandles = $null
$LastHandles = $null
$MaxHandles = 0
$MaxCpuSingleCore = 0.0
$SumCpuSingleCore = 0.0
$MaxCpuKernel = 0.0
$MaxWmiCpu = 0.0
$SumWmiCpu = 0.0
$WmiCpuSamples = 0
$MaxWmiRam = 0.0
$WmiInstanceChanges = New-Object System.Collections.Generic.List[object]

$Samples = New-Object System.Collections.Generic.List[object]
$HandleSnapshots = New-Object System.Collections.Generic.List[object]
$LastHandleSnapshotSec = -1.0
$LastHandleSnapshotFailures = 0

$MarkerOffset = [long](Get-Item -LiteralPath $MarkerFile).Length
$MarkerBuffer = ""
$PendingMarkers = New-Object System.Collections.Generic.List[string]
$MarkerCount = 0
$HandleAccessWarned = $false

$AppLogOffset = [long]0
$AppLogBuffer = ""
$AppLogEventCount = 0
$Timeline = New-Object System.Collections.Generic.List[string]
if ($AppLogTailed) {
    $AppLogOffset = [long](Get-Item -LiteralPath $AppLogPath).Length
}

Clear-Host
Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host "  $ProcessName.exe - BACKGROUND PERFORMANCE PROFILER (v2.4 - ZERO-WMI)" -ForegroundColor Cyan
Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host "  Output Dir      : $LogDir"
if (-not [string]::IsNullOrWhiteSpace($Label)) {
    Write-Host "  Scenario Label  : $Label" -ForegroundColor Green
}
Write-Host "  CSV File        : $(Split-Path $CsvPath -Leaf)"
if ($HandleSnapshotsEnabled) {
    Write-Host "  Handle Types    : $(Split-Path $HandleCsvPath -Leaf) (every ${HandleSnapshotSec}s via $HandleTool)"
} else {
    Write-Host "  Handle Types    : disabled (set -HandleSnapshotSec > 0 and provide handle.exe)"
}
Write-Host "  Marker File     : $MarkerFile"
if ($AppLogTailed) {
    Write-Host "  App Log (tail)  : $AppLogPath"
} else {
    Write-Host "  App Log (tail)  : disabled"
}
Write-Host "  Warm-up         : ${WarmupMinutes} min (excluded; baseline = quietest 10-min window after it)"
Write-Host "  Interval        : every ${IntervalSeconds}s | Logical Cores: $LogicalCores"
if ($DurationMinutes -gt 0) {
    Write-Host "  Duration        : $DurationMinutes min"
}
Write-Host "  Stop            : Press [Ctrl + C] to stop and generate the summary report" -ForegroundColor Green
Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host ""

Write-EventLogMessage "Started diagnostic session v2.4 (Zero-WMI) for process '$ProcessName' (Interval: ${IntervalSeconds}s, warm-up: ${WarmupMinutes} min, baseline: quietest 10-min window after warm-up)."
if (-not [string]::IsNullOrWhiteSpace($Label)) {
    Write-EventLogMessage "Scenario label: $Label"
}
if ($HandleSnapshotsEnabled) {
    Write-EventLogMessage "Per-type handle snapshots enabled every ${HandleSnapshotSec}s ($HandleTool)."
} elseif ($HandleSnapshotSec -gt 0) {
    Write-EventLogMessage "handle.exe not found - per-type handle snapshots disabled." "WARN"
}
if ($AppLogTailed) {
    Write-EventLogMessage "Tailing application log (new lines only): $AppLogPath"
}

# --- 7. MAIN SAMPLING LOOP ---
try {
    while ($true) {
        $Now = Get-Date
        $ElapsedSec = ($Now - $StartTime).TotalSeconds

        if ($DurationMinutes -gt 0 -and $ElapsedSec -ge ($DurationMinutes * 60)) {
            Write-EventLogMessage "Reached configured duration limit ($DurationMinutes min). Ending session..."
            break
        }

        $SampleCount++
        $TimeDeltaSec = if ($null -ne $PrevTime) { ($Now - $PrevTime).TotalSeconds } else { 0.0 }

        # Sampling gap = system suspend/resume or severe load. Flag it, otherwise a soak interrupted
        # by sleep would silently produce a misleading "flat" trend.
        $GapThresholdSec = [Math]::Max(30.0, ($IntervalSeconds * 5.0) + 10.0)
        if ($TimeDeltaSec -gt $GapThresholdSec) {
            $gapText = ("Sampling gap of {0}s at {1} (system suspend/resume, or the machine was under heavy load)." -f [int]$TimeDeltaSec, $Now.ToString("HH:mm:ss"))
            Write-EventLogMessage $gapText "WARN"
            $Timeline.Add("[$($Now.ToString('HH:mm:ss'))] GAP $([int]$TimeDeltaSec)s")
        }

        # The application log rolls over at midnight (awr7plus_YYYYMMDD.log). Follow the newest file
        # in the same folder when the current one goes stale, so overnight soaks keep capturing events.
        if ($AppLogTailed -and ($SampleCount % 60) -eq 0) {
            try {
                $staleMinutes = 5
                $currentAge = ((Get-Date) - (Get-Item -LiteralPath $AppLogPath).LastWriteTime).TotalMinutes
                if ($currentAge -gt $staleMinutes) {
                    $logFolder = Split-Path -Parent $AppLogPath
                    $newest = Get-ChildItem -LiteralPath $logFolder -Filter "awr7plus_*.log" -File -ErrorAction SilentlyContinue |
                        Sort-Object LastWriteTime -Descending | Select-Object -First 1
                    if ($newest -and $newest.FullName -ne $AppLogPath) {
                        Write-EventLogMessage "Application log rolled over; now tailing $($newest.FullName)" "MARK"
                        $AppLogPath = $newest.FullName
                        $AppLogOffset = [long]0
                        $AppLogBuffer = ""
                    }
                }
            } catch {}
        }

        # A. TARGET APPLICATION TELEMETRY (AWR7Plus.exe)
        $AppProcs = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
        $AppProc = if ($AppProcs.Count -gt 0) { $AppProcs[0] } else { $null }

        $AppStatus = "OFFLINE"
        $AppPid = 0
        $CpuTotalPct = 0.0
        $CpuSingleCorePct = 0.0
        $CpuKernelPct = 0.0
        $RamPrivateMB = 0.0
        $RamWorkingSetMB = 0.0
        $HandlesCount = 0
        $GdiHandles = 0
        $UserHandles = 0
        $ThreadsCount = 0
        $IoReadOpsSec = 0.0
        $IoWriteOpsSec = 0.0
        $IoReadKBSec = 0.0
        $IoWriteKBSec = 0.0

        if ($null -ne $AppProc) {
            try {
                $AppProc.Refresh()
                $AppStatus = "ONLINE"
                $AppPid = $AppProc.Id
                $OnlineSamples++

                if ($null -eq $LastKnownPid) {
                    Write-EventLogMessage "Detected active process $ProcessName.exe (PID: $AppPid)."
                } elseif ($LastKnownPid -ne $AppPid) {
                    Write-EventLogMessage "Process restart detected for $ProcessName.exe! New PID: $AppPid (previous: $LastKnownPid)." "ALERT"
                    $PrevAppPid = $null
                }
                $LastKnownPid = $AppPid

                $RamPrivateMB = $AppProc.PrivateMemorySize64 / 1MB
                $RamWorkingSetMB = $AppProc.WorkingSet64 / 1MB
                $HandlesCount = $AppProc.HandleCount
                $ThreadsCount = $AppProc.Threads.Count

                # Process.Handle can be $null (not an exception) for a higher-integrity target when
                # the profiler is not elevated - never let that abort the whole telemetry block.
                $procHandle = [IntPtr]::Zero
                try {
                    $rawHandle = $AppProc.Handle
                    if ($null -ne $rawHandle -and $rawHandle -is [IntPtr]) { $procHandle = $rawHandle }
                } catch {
                    $procHandle = [IntPtr]::Zero
                }
                if ($null -eq $procHandle -or $procHandle -isnot [IntPtr]) { $procHandle = [IntPtr]::Zero }
                if ($procHandle -ne [IntPtr]::Zero) {
                    try { $GdiHandles = [Awr7NativeApiV23]::GetGdiHandles($procHandle) } catch { $GdiHandles = 0 }
                    try { $UserHandles = [Awr7NativeApiV23]::GetUserHandles($procHandle) } catch { $UserHandles = 0 }
                } elseif (-not $HandleAccessWarned) {
                    $HandleAccessWarned = $true
                    Write-EventLogMessage "Process handle access denied for PID $AppPid - GDI/USER handles and I/O counters will stay 0. Run the profiler elevated (omit -NoElevate)." "WARN"
                }

                $CurrTotalCpuMs = $AppProc.TotalProcessorTime.TotalMilliseconds
                $CurrPrivCpuMs = $AppProc.PrivilegedProcessorTime.TotalMilliseconds

                $CurrReadOps = [uint64]0
                $CurrWriteOps = [uint64]0
                $CurrReadBytes = [uint64]0
                $CurrWriteBytes = [uint64]0

                $ioCounters = New-Object Awr7IoCountersV23
                if ($procHandle -ne [IntPtr]::Zero) {
                    try {
                        if ([Awr7NativeApiV23]::TryGetIoCounters($procHandle, [ref]$ioCounters)) {
                            $CurrReadOps = $ioCounters.ReadOperationCount
                            $CurrWriteOps = $ioCounters.WriteOperationCount
                            $CurrReadBytes = $ioCounters.ReadTransferCount
                            $CurrWriteBytes = $ioCounters.WriteTransferCount
                        }
                    } catch {}
                }

                if ($PrevAppPid -eq $AppPid -and $TimeDeltaSec -gt 0.1) {
                    $DeltaCpuMs = $CurrTotalCpuMs - $PrevAppTotalCpuMs
                    $DeltaPrivMs = $CurrPrivCpuMs - $PrevAppPrivCpuMs

                    if ($DeltaCpuMs -ge 0) {
                        $CpuSingleCorePct = ($DeltaCpuMs / ($TimeDeltaSec * 1000.0)) * 100.0
                        $CpuTotalPct = $CpuSingleCorePct / $LogicalCores
                        $CpuSamplesUsed++
                    }
                    if ($DeltaPrivMs -ge 0) {
                        $CpuKernelPct = ($DeltaPrivMs / ($TimeDeltaSec * 1000.0)) * 100.0
                    }
                    if ($CurrReadOps -ge $PrevAppReadOps) {
                        $IoReadOpsSec = ($CurrReadOps - $PrevAppReadOps) / $TimeDeltaSec
                    }
                    if ($CurrWriteOps -ge $PrevAppWriteOps) {
                        $IoWriteOpsSec = ($CurrWriteOps - $PrevAppWriteOps) / $TimeDeltaSec
                    }
                    if ($CurrReadBytes -ge $PrevAppReadBytes) {
                        $IoReadKBSec = (($CurrReadBytes - $PrevAppReadBytes) / 1024.0) / $TimeDeltaSec
                    }
                    if ($CurrWriteBytes -ge $PrevAppWriteBytes) {
                        $IoWriteKBSec = (($CurrWriteBytes - $PrevAppWriteBytes) / 1024.0) / $TimeDeltaSec
                    }
                }

                $PrevAppPid = $AppPid
                $PrevAppTotalCpuMs = $CurrTotalCpuMs
                $PrevAppPrivCpuMs = $CurrPrivCpuMs
                $PrevAppReadOps = $CurrReadOps
                $PrevAppWriteOps = $CurrWriteOps
                $PrevAppReadBytes = $CurrReadBytes
                $PrevAppWriteBytes = $CurrWriteBytes

                if ($null -eq $FirstRamMB) { $FirstRamMB = $RamPrivateMB }
                $LastRamMB = $RamPrivateMB
                if ($RamPrivateMB -lt $MinRamMB) { $MinRamMB = $RamPrivateMB }
                if ($RamPrivateMB -gt $MaxRamMB) { $MaxRamMB = $RamPrivateMB }

                if ($null -eq $FirstHandles) { $FirstHandles = $HandlesCount }
                $LastHandles = $HandlesCount
                if ($HandlesCount -gt $MaxHandles) { $MaxHandles = $HandlesCount }

                if ($TimeDeltaSec -gt 0.1) {
                    if ($CpuSingleCorePct -gt $MaxCpuSingleCore) { $MaxCpuSingleCore = $CpuSingleCorePct }
                    $SumCpuSingleCore += $CpuSingleCorePct
                    if ($CpuKernelPct -gt $MaxCpuKernel) { $MaxCpuKernel = $CpuKernelPct }
                }
            } catch {
                Write-EventLogMessage "Sampling warning for $ProcessName.exe: $($_.Exception.Message)" "WARN"
            }
        } else {
            if ($null -ne $LastKnownPid) {
                Write-EventLogMessage "Process $ProcessName.exe (PID: $LastKnownPid) exited or became unavailable." "WARN"
                $LastKnownPid = $null
                $PrevAppPid = $null
            }
        }

        foreach ($ap in $AppProcs) {
            try { $ap.Dispose() } catch {}
        }

        # B. BACKGROUND WMI PROVIDER HOST TELEMETRY (WmiPrvSE.exe)
        $WmiProcs = @(Get-Process -Name "WmiPrvSE" -ErrorAction SilentlyContinue)
        $WmiInstancesCount = $WmiProcs.Count
        $WmiInstanceDelta = if ($PrevWmiInstances -ge 0) { $WmiInstancesCount - $PrevWmiInstances } else { 0 }
        if ($PrevWmiInstances -ge 0 -and $WmiInstanceDelta -ne 0) {
            $WmiInstanceChanges.Add([pscustomobject]@{ Timestamp = $Now.ToString("HH:mm:ss"); Elapsed = [double]$ElapsedSec; From = $PrevWmiInstances; To = $WmiInstancesCount })
        }
        $PrevWmiInstances = $WmiInstancesCount
        $WmiTotalCpuPct = 0.0
        $WmiTotalRamMB = 0.0
        $WmiTotalHandles = 0
        $CurrWmiCpuMap = @{}

        foreach ($wp in $WmiProcs) {
            try {
                $wp.Refresh()
                $wPid = $wp.Id
                $WmiTotalRamMB += ($wp.PrivateMemorySize64 / 1MB)
                $WmiTotalHandles += $wp.HandleCount

                $wCurrMs = $wp.TotalProcessorTime.TotalMilliseconds
                $CurrWmiCpuMap[$wPid] = $wCurrMs

                if ($PrevWmiCpuMap.ContainsKey($wPid) -and $TimeDeltaSec -gt 0.1) {
                    $wDeltaMs = $wCurrMs - $PrevWmiCpuMap[$wPid]
                    if ($wDeltaMs -ge 0) {
                        $WmiTotalCpuPct += ($wDeltaMs / ($TimeDeltaSec * 1000.0)) * 100.0
                    }
                }
            } catch {} finally {
                try { $wp.Dispose() } catch {}
            }
        }
        $PrevWmiCpuMap = $CurrWmiCpuMap

        if ($TimeDeltaSec -gt 0.1) {
            if ($WmiTotalCpuPct -gt $MaxWmiCpu) { $MaxWmiCpu = $WmiTotalCpuPct }
            $SumWmiCpu += $WmiTotalCpuPct
            $WmiCpuSamples++
        }
        if ($WmiTotalRamMB -gt $MaxWmiRam) { $MaxWmiRam = $WmiTotalRamMB }

        # C. MARKER FILE + APPLICATION LOG TAIL
        $newMarkers = Read-AppendedLines -Path $MarkerFile -Offset ([ref]$MarkerOffset) -Buffer ([ref]$MarkerBuffer)
        foreach ($markerLine in $newMarkers) {
            $text = $markerLine.Trim().TrimStart("#").Trim()
            if ($text.Length -eq 0) { continue }
            $MarkerCount++
            $PendingMarkers.Add($text)
            Write-EventLogMessage "MARKER: $text" "MARK"
            $Timeline.Add("[$($Now.ToString('HH:mm:ss'))] MARKER $text")
        }

        $AppLogNewLines = 0
        if ($AppLogTailed) {
            $appLines = Read-AppendedLines -Path $AppLogPath -Offset ([ref]$AppLogOffset) -Buffer ([ref]$AppLogBuffer)
            foreach ($appLine in $appLines) {
                $trimmed = $appLine.Trim()
                if ($trimmed.Length -eq 0) { continue }
                if (-not $AppLogIncludeHardware -and $trimmed -match '\]\s+Hardware\s+\|') { continue }
                $AppLogNewLines++
                $AppLogEventCount++
                $PendingMarkers.Add("LOG $trimmed")
                Write-EventLogMessage "APPLOG: $trimmed" "MARK"
                $Timeline.Add("[$($Now.ToString('HH:mm:ss'))] APPLOG $trimmed")
                if ($trimmed -match 'WMI ready:') {
                    Write-EventLogMessage "Application re-initialised its WMI session (log line 'WMI ready')." "ALERT"
                }
            }
        }

        $markerText = ""
        if ($PendingMarkers.Count -gt 0) {
            $markerText = ($PendingMarkers -join " | ")
            if ($markerText.Length -gt 400) { $markerText = $markerText.Substring(0, 400) + "..." }
            $PendingMarkers.Clear()
        }

        # D. WRITE CSV TELEMETRY ROW
        $TsStr = $Now.ToString("yyyy-MM-dd HH:mm:ss")
        $CsvRow = @(
            $TsStr,
            (Format-Num $ElapsedSec 1),
            $AppStatus,
            $AppPid,
            (Format-Num $CpuTotalPct 2),
            (Format-Num $CpuSingleCorePct 2),
            (Format-Num $CpuKernelPct 2),
            (Format-Num $RamPrivateMB 2),
            (Format-Num $RamWorkingSetMB 2),
            $HandlesCount,
            $GdiHandles,
            $UserHandles,
            $ThreadsCount,
            (Format-Num $IoReadOpsSec 2),
            (Format-Num $IoWriteOpsSec 2),
            (Format-Num $IoReadKBSec 2),
            (Format-Num $IoWriteKBSec 2),
            $WmiInstancesCount,
            $WmiInstanceDelta,
            (Format-Num $WmiTotalCpuPct 2),
            (Format-Num $WmiTotalRamMB 2),
            $WmiTotalHandles,
            $AppLogNewLines,
            (Format-CsvField $markerText)
        ) -join ","

        $CsvWriter.WriteLine($CsvRow)
        if (($SampleCount % 6) -eq 0) {
            $CsvWriter.Flush()
        }

        if ($AppStatus -eq "ONLINE") {
            $Samples.Add([pscustomobject]@{
                Timestamp    = $TsStr
                Elapsed_Sec  = [double]$ElapsedSec
                Handles      = [double]$HandlesCount
                Gdi          = [double]$GdiHandles
                User         = [double]$UserHandles
                Threads      = [double]$ThreadsCount
                RamPrivate   = [double]$RamPrivateMB
                RamWorking   = [double]$RamWorkingSetMB
                Cpu          = [double]$CpuSingleCorePct
                WmiInst      = [int]$WmiInstancesCount
                Marker       = $markerText
            })
        }

        # E. PER-TYPE HANDLE SNAPSHOT (handle.exe -s -p <pid>)
        if ($HandleSnapshotsEnabled -and $AppStatus -eq "ONLINE" -and $AppPid -gt 0) {
            if ($LastHandleSnapshotSec -lt 0 -or ($ElapsedSec - $LastHandleSnapshotSec) -ge $HandleSnapshotSec) {
                $snapshot = Invoke-HandleSnapshot -ToolPath $HandleTool -TargetPid $AppPid
                $LastHandleSnapshotSec = $ElapsedSec
                if ($null -ne $snapshot) {
                    $HandleSnapshots.Add([pscustomobject]@{ Elapsed = [double]$ElapsedSec; Timestamp = $TsStr; Counts = $snapshot.Counts; Total = $snapshot.Total })
                    foreach ($typeName in $snapshot.Counts.Keys) {
                        $HandleCsvWriter.WriteLine("$TsStr,$(Format-Num $ElapsedSec 1),$(Format-CsvField $typeName),$($snapshot.Counts[$typeName])")
                    }
                    if ($snapshot.Total -ge 0) {
                        $HandleCsvWriter.WriteLine("$TsStr,$(Format-Num $ElapsedSec 1),TOTAL,$($snapshot.Total)")
                    }
                    $HandleCsvWriter.Flush()
                } elseif ($LastHandleSnapshotFailures -lt 3) {
                    $LastHandleSnapshotFailures++
                    Write-EventLogMessage "handle.exe snapshot returned no data for PID $AppPid (attempt $LastHandleSnapshotFailures)." "WARN"
                }
            }
        }

        # F. LIVE CONSOLE STATUS LINE
        $StatusDisplay = if ($AppStatus -eq "ONLINE") {
            "CPU: $(Format-Num $CpuSingleCorePct 1)% (Kernel: $(Format-Num $CpuKernelPct 1)%) | RAM: $(Format-Num $RamPrivateMB 1) MB | Handles: $HandlesCount (GDI: $GdiHandles USER: $UserHandles) | WMI($WmiInstancesCount): $(Format-Num $WmiTotalCpuPct 1)% / $(Format-Num $WmiTotalRamMB 1) MB"
        } else {
            "STATUS: OFFLINE (waiting for $ProcessName.exe...) | WMI($WmiInstancesCount): $(Format-Num $WmiTotalRamMB 1) MB"
        }
        Write-Host "`r[$TsStr] Sample #$SampleCount | $StatusDisplay          " -NoNewline -ErrorAction SilentlyContinue

        $PrevTime = $Now
        Start-Sleep -Seconds $IntervalSeconds
    }
} finally {
    if ($null -ne $CsvWriter) {
        try { $CsvWriter.Flush(); $CsvWriter.Dispose() } catch {}
    }
    if ($null -ne $HandleCsvWriter) {
        try { $HandleCsvWriter.Flush(); $HandleCsvWriter.Dispose() } catch {}
    }

    Write-Host "`n"
    Write-EventLogMessage "Stopping diagnostic session. Generating summary report..."

    $EndTime = Get-Date
    $TotalDuration = $EndTime - $StartTime
    $AvgCpuSingle = if ($CpuSamplesUsed -gt 0) { $SumCpuSingleCore / $CpuSamplesUsed } else { 0.0 }
    $AvgWmiCpu = if ($WmiCpuSamples -gt 0) { $SumWmiCpu / $WmiCpuSamples } else { 0.0 }

    $SafeFirstRam = if ($null -ne $FirstRamMB) { $FirstRamMB } else { 0.0 }
    $SafeLastRam = if ($null -ne $LastRamMB) { $LastRamMB } else { 0.0 }
    $RamDeltaMB = $SafeLastRam - $SafeFirstRam
    $SafeFirstHandles = if ($null -ne $FirstHandles) { $FirstHandles } else { 0 }
    $SafeLastHandles = if ($null -ne $LastHandles) { $LastHandles } else { 0 }
    $HandlesDelta = $SafeLastHandles - $SafeFirstHandles
    if ($MinRamMB -eq [double]::MaxValue) { $MinRamMB = 0.0 }

    # Warm-up aware resting baseline + trend analysis (v2.4).
    # Baseline = MEDIAN of the QUIETEST 10-minute window after warm-up. The first 10 minutes after
    # warm-up are deliberately NOT the reference: a post-launch handle ratchet, a profile apply or
    # provider-host churn can still sit there, and then "growth vs baseline" is pure noise.
    $WarmupSec = [Math]::Max(0, $WarmupMinutes * 60)
    $PostRows = @($Samples | Where-Object { $_.Elapsed_Sec -ge $WarmupSec })
    if ($PostRows.Count -lt 3) { $PostRows = @($Samples) }

    $HandleResting = Get-RestingBaseline -Rows $PostRows -Field "Handles"
    $RamResting = Get-RestingBaseline -Rows $PostRows -Field "RamPrivate"
    $HandleBaseline = [double]$HandleResting.Median
    $RamBaseline = [double]$RamResting.Median

    # First 10 minutes after warm-up, reported only to show how much the process was still settling.
    $FirstWindowRows = @($PostRows | Where-Object { $_.Elapsed_Sec -lt ($WarmupSec + 600) })
    if ($FirstWindowRows.Count -lt 3) { $FirstWindowRows = $PostRows }
    $HandleFirstWindow = [double](Get-MedianValue -Rows $FirstWindowRows -Field "Handles")
    $HandleSettling = $HandleFirstWindow - $HandleBaseline

    $MinHandleRow = $null
    foreach ($row in $PostRows) {
        if ($null -eq $MinHandleRow -or $row.Handles -lt $MinHandleRow.Handles) { $MinHandleRow = $row }
    }
    $HandleMinPost = if ($null -ne $MinHandleRow) { $MinHandleRow.Handles } else { $SafeFirstHandles }
    $HandleMinPostAt = if ($null -ne $MinHandleRow) { $MinHandleRow.Timestamp.Substring(11) } else { "-" }
    $HandleRestingAt = Format-RestingWindow -Resting $HandleResting
    $RamRestingAt = Format-RestingWindow -Resting $RamResting
    $HandleGrowthFromBaseline = if ($PostRows.Count -gt 0) { $PostRows[$PostRows.Count - 1].Handles - $HandleBaseline } else { 0.0 }
    $RamGrowthFromBaseline = if ($PostRows.Count -gt 0) { $PostRows[$PostRows.Count - 1].RamPrivate - $RamBaseline } else { 0.0 }

    $SlopeAllPerMin = Get-TrendSlopePerMin -Rows $PostRows -Field "Handles"
    $LastElapsed = if ($PostRows.Count -gt 0) { $PostRows[$PostRows.Count - 1].Elapsed_Sec } else { 0.0 }
    $Last30Rows = @($PostRows | Where-Object { $_.Elapsed_Sec -ge ($LastElapsed - 1800) })
    $SlopeLast30PerMin = Get-TrendSlopePerMin -Rows $Last30Rows -Field "Handles"

    $GdiStart = if ($Samples.Count -gt 0) { $Samples[0].Gdi } else { 0.0 }
    $GdiEnd = if ($Samples.Count -gt 0) { $Samples[$Samples.Count - 1].Gdi } else { 0.0 }
    $UserStart = if ($Samples.Count -gt 0) { $Samples[0].User } else { 0.0 }
    $UserEnd = if ($Samples.Count -gt 0) { $Samples[$Samples.Count - 1].User } else { 0.0 }
    $GdiMax = if ($Samples.Count -gt 0) { ($Samples | Measure-Object Gdi -Maximum).Maximum } else { 0 }
    $UserMax = if ($Samples.Count -gt 0) { ($Samples | Measure-Object User -Maximum).Maximum } else { 0 }

    # 10-minute growth windows -> used both for the report table and for the "sustained rise" test.
    $WindowLines = New-Object System.Collections.Generic.List[string]
    $WindowStats = New-Object System.Collections.Generic.List[object]
    if ($PostRows.Count -gt 0) {
        $windows = $PostRows | Group-Object { [Math]::Floor(($_.Elapsed_Sec - $WarmupSec) / 600) }
        foreach ($window in $windows) {
            $firstRow = $window.Group[0]
            $lastRow = $window.Group[$window.Group.Count - 1]
            $growth = [int]$lastRow.Handles - [int]$firstRow.Handles
            $spanSec = [double]$lastRow.Elapsed_Sec - [double]$firstRow.Elapsed_Sec
            $startMin = [int]([double]$firstRow.Elapsed_Sec / 60)
            $endMin = [int]([double]$lastRow.Elapsed_Sec / 60)
            $sign = if ($growth -ge 0) { "+" } else { "" }
            $WindowLines.Add(("     t+{0,3}-{1,3} min : {2,5} -> {3,5} handles ({4}{5}{6})" -f $startMin, $endMin, [int]$firstRow.Handles, [int]$lastRow.Handles, $sign, $growth, $(if ($spanSec -lt 240) { ", partial window" } else { "" })))
            $WindowStats.Add([pscustomobject]@{ Growth = $growth; SpanSec = $spanSec; StartMin = $startMin })
        }
    }

    # Sustained-rise detector: longest run of CONSECUTIVE full 10-min windows each gaining >= 10 handles.
    $LongestRiseWindows = 0
    $CurrentRise = 0
    $RiseTotal = 0
    foreach ($stat in $WindowStats) {
        if ($stat.SpanSec -lt 240) { continue }
        if ($stat.Growth -ge 10) {
            $CurrentRise++
            $RiseTotal += $stat.Growth
            if ($CurrentRise -gt $LongestRiseWindows) { $LongestRiseWindows = $CurrentRise }
        } else {
            $CurrentRise = 0
        }
    }

    # Step detector: sample-to-sample handle jumps (a new WMI host / UI action), with adjacent markers.
    $JumpLines = New-Object System.Collections.Generic.List[string]
    $JumpCount = 0
    $JumpTotal = 0
    $LargestJump = 0
    $LargestJumpAt = "-"
    $LargestJumpMarker = ""
    for ($i = 1; $i -lt $PostRows.Count; $i++) {
        $delta = [int]$PostRows[$i].Handles - [int]$PostRows[$i - 1].Handles
        if ($delta -lt 15) { continue }
        $JumpCount++
        $JumpTotal += $delta
        if ($delta -gt $LargestJump) {
            $LargestJump = $delta
            $LargestJumpAt = $PostRows[$i].Timestamp.Substring(11)
            $LargestJumpMarker = [string]$PostRows[$i].Marker
        }
        if ($JumpLines.Count -lt 12) {
            $markerText = [string]$PostRows[$i].Marker
            if ([string]::IsNullOrWhiteSpace($markerText)) { $markerText = "" } else { $markerText = "  <- " + $markerText }
            $JumpLines.Add(("     {0} t+{1,4} min : +{2,4} handles -> {3,6}{4}" -f $PostRows[$i].Timestamp.Substring(11), [int]($PostRows[$i].Elapsed_Sec / 60), $delta, [int]$PostRows[$i].Handles, $markerText))
        }
    }
    if ($JumpLines.Count -eq 0) {
        $JumpLines.Add("     no jumps >= 15 handles observed (smooth curve)")
    }

    $Reasons = New-Object System.Collections.Generic.List[string]
    if ($RamGrowthFromBaseline -gt 50) {
        $Reasons.Add(("private RAM grew {0} MB above the resting baseline" -f (Format-Num $RamGrowthFromBaseline 2)))
    }
    if ($GdiEnd - $GdiStart -gt 50) {
        $Reasons.Add(("GDI handles grew {0}" -f ([int]($GdiEnd - $GdiStart))))
    }
    if ($UserEnd - $UserStart -gt 50) {
        $Reasons.Add(("USER handles grew {0}" -f ([int]($UserEnd - $UserStart))))
    }
    if ($LongestRiseWindows -ge 3) {
        $Reasons.Add(("sustained handle rise in {0} consecutive 10-min windows (+{1} handles)" -f $LongestRiseWindows, $RiseTotal))
    }
    if ($HandleGrowthFromBaseline -gt 150) {
        $jumpInfo = if ($JumpCount -gt 0) { ", {0} jumps >= 15 handles (+{1} total, largest +{2} at {3})" -f $JumpCount, $JumpTotal, $LargestJump, $LargestJumpAt } else { "" }
        $Reasons.Add(("handles +{0} above baseline{1} - no release observed" -f ([int]$HandleGrowthFromBaseline), $jumpInfo))
    } elseif ($SlopeLast30PerMin -gt 1.0 -and $HandleGrowthFromBaseline -gt 80) {
        $Reasons.Add(("handle trend {0}/min (last 30 min) with +{1} from baseline" -f (Format-Num $SlopeLast30PerMin 2), [int]$HandleGrowthFromBaseline))
    }

    $LeakAssessment = if ($Reasons.Count -gt 0) {
        "WARNING: RESOURCE GROWTH DETECTED - " + ($Reasons -join "; ")
    } else {
        "NO SUSTAINED GROWTH DETECTED (stable memory / handle footprint after warm-up)"
    }
    if ($Reasons.Count -eq 0 -and $JumpCount -gt 0) {
        $LeakAssessment += (" - {0} transient jump(s) >= 15 handles returned to baseline (event-driven churn, not a leak)" -f $JumpCount)
    }

    # WMI provider-host churn vs. app handles.
    $WmiInst1 = @($Samples | Where-Object { $_.WmiInst -eq 1 })
    $WmiInstGt1 = @($Samples | Where-Object { $_.WmiInst -gt 1 })
    $WmiInst1Avg = if ($WmiInst1.Count -gt 0) { ($WmiInst1 | Measure-Object Handles -Average).Average } else { 0.0 }
    $WmiInstGt1Avg = if ($WmiInstGt1.Count -gt 0) { ($WmiInstGt1 | Measure-Object Handles -Average).Average } else { 0.0 }
    $WmiChangeSamples = New-Object System.Collections.Generic.List[string]
    $changeLimit = [Math]::Min(8, $WmiInstanceChanges.Count)
    for ($i = 0; $i -lt $changeLimit; $i++) {
        $change = $WmiInstanceChanges[$i]
        $WmiChangeSamples.Add(("     {0} (t+{1}s): {2} -> {3} hosts" -f $change.Timestamp, [int]$change.Elapsed, $change.From, $change.To))
    }
    if ($WmiChangeSamples.Count -eq 0) {
        $WmiChangeSamples.Add("     (no provider host count changes observed)")
    }

    # Per-type handle diff from handle.exe snapshots.
    $HandleTypeLines = New-Object System.Collections.Generic.List[string]
    if ($HandleSnapshots.Count -gt 0) {
        # v2.4: baseline snapshot = the first snapshot inside the quietest handle window, so the
        # per-type diff spans the resting state instead of a burst (fallback: first after warm-up).
        $snapBase = $HandleSnapshots[0]
        $snapTarget = if ($null -ne $HandleResting.StartRow) { [double]$HandleResting.StartRow.Elapsed_Sec } else { $WarmupSec }
        foreach ($snap in $HandleSnapshots) {
            if ([double]$snap.Elapsed -ge $snapTarget) { $snapBase = $snap; break }
        }
        $snapLast = $HandleSnapshots[$HandleSnapshots.Count - 1]
        $typeNames = @($snapBase.Counts.Keys + $snapLast.Counts.Keys | Sort-Object -Unique)
        $snapRows = @($HandleSnapshots | Where-Object { $_.Elapsed -ge $snapBase.Elapsed })
        $typeDeltas = foreach ($typeName in $typeNames) {
            $startCount = if ($snapBase.Counts.ContainsKey($typeName)) { [int]$snapBase.Counts[$typeName] } else { 0 }
            $endCount = if ($snapLast.Counts.ContainsKey($typeName)) { [int]$snapLast.Counts[$typeName] } else { 0 }
            $series = New-Object System.Collections.Generic.List[object]
            foreach ($snap in $snapRows) {
                $value = if ($snap.Counts.ContainsKey($typeName)) { [double]$snap.Counts[$typeName] } else { 0.0 }
                $series.Add([pscustomobject]@{ Elapsed_Sec = [double]$snap.Elapsed; Value = $value })
            }
            $slope = 0.0
            if ($series.Count -ge 5) {
                $slope = Get-TrendSlopePerMin -Rows $series -Field "Value"
            }
            [pscustomobject]@{ Type = $typeName; Start = $startCount; End = $endCount; Delta = ($endCount - $startCount); SlopePerMin = $slope }
        }
        $gainers = @($typeDeltas | Where-Object { $_.Delta -gt 0 } | Sort-Object Delta -Descending | Select-Object -First 8)
        $losers = @($typeDeltas | Where-Object { $_.Delta -lt 0 } | Sort-Object Delta | Select-Object -First 4)
        $HandleTypeLines.Add(("     snapshots: {0} (baseline {1} @ t+{2}s in the quietest window, last {3} @ t+{4}s)" -f $HandleSnapshots.Count, $snapBase.Timestamp.Substring(11), [int]$snapBase.Elapsed, $snapLast.Timestamp.Substring(11), [int]$snapLast.Elapsed))
        if ($snapBase.Total -ge 0 -and $snapLast.Total -ge 0) {
            $HandleTypeLines.Add(("     handle.exe total: {0} -> {1} ({2:+#;-#;0})" -f $snapBase.Total, $snapLast.Total, ($snapLast.Total - $snapBase.Total)))
        }
        if ($gainers.Count -eq 0) {
            $HandleTypeLines.Add("     no handle type grew")
        } else {
            foreach ($gainer in $gainers) {
                $HandleTypeLines.Add(("     +{0,-4} {1} : {2} -> {3} (trend {4}/min)" -f $gainer.Delta, $gainer.Type, $gainer.Start, $gainer.End, (Format-Num $gainer.SlopePerMin 2)))
            }
        }
        foreach ($loser in $losers) {
            $HandleTypeLines.Add(("     {0,-5} {1} : {2} -> {3}" -f $loser.Delta, $loser.Type, $loser.Start, $loser.End))
        }
    } else {
        $HandleTypeLines.Add("     (per-type snapshots disabled - set -HandleSnapshotSec and provide handle.exe)")
    }

    $TimelineLines = New-Object System.Collections.Generic.List[string]
    $timelineStart = [Math]::Max(0, $Timeline.Count - 15)
    for ($i = $timelineStart; $i -lt $Timeline.Count; $i++) {
        $TimelineLines.Add("     " + $Timeline[$i])
    }
    if ($TimelineLines.Count -eq 0) { $TimelineLines.Add("     (none captured)") }

    $SummaryReport = @"
================================================================================
  DIAGNOSTIC PERFORMANCE REPORT v2.4 - $ProcessName.exe
================================================================================
  Start Time       : $($StartTime.ToString("yyyy-MM-dd HH:mm:ss"))
  End Time         : $($EndTime.ToString("yyyy-MM-dd HH:mm:ss"))
  Duration         : $($TotalDuration.ToString("hh\:mm\:ss"))
  Scenario Label   : $(if ([string]::IsNullOrWhiteSpace($Label)) { "(none)" } else { $Label })
  Samples Collected: $SampleCount (ONLINE: $OnlineSamples)
  CSV Telemetry    : $CsvPath
  Handle Type CSV  : $(if ($HandleSnapshotsEnabled) { $HandleCsvPath } else { "disabled" })
  Event Log        : $EventLogPath
  Marker File      : $MarkerFile
  App Log (tailed) : $(if ($AppLogTailed) { $AppLogPath } else { "disabled" })
  Warm-up Window   : $WarmupMinutes min (excluded; baseline = quietest 10-min window after it)
================================================================================

1. CPU UTILIZATION ($ProcessName.exe)
   - Average CPU (1 core)          : $([Math]::Round($AvgCpuSingle, 2).ToString($Inv)) %
   - Average CPU (all cores)       : $([Math]::Round(($AvgCpuSingle / $LogicalCores), 3).ToString($Inv)) % ($LogicalCores logical cores)
   - Peak CPU (1 core)             : $([Math]::Round($MaxCpuSingleCore, 2).ToString($Inv)) %
   - Peak Kernel / Driver Time     : $([Math]::Round($MaxCpuKernel, 2).ToString($Inv)) %
   - Samples used for CPU average  : $CpuSamplesUsed

2. MEMORY, HANDLES & GDI OBJECTS ($ProcessName.exe)
   - Initial Private RAM           : $([Math]::Round($SafeFirstRam, 2).ToString($Inv)) MB
   - Final Private RAM             : $([Math]::Round($SafeLastRam, 2).ToString($Inv)) MB
   - Min / Max Private RAM         : $([Math]::Round($MinRamMB, 2).ToString($Inv)) MB / $([Math]::Round($MaxRamMB, 2).ToString($Inv)) MB
   - Net Memory Delta              : $(if ($RamDeltaMB -ge 0) {"+"})$([Math]::Round($RamDeltaMB, 2).ToString($Inv)) MB
   - RAM baseline (resting)        : $([Math]::Round($RamBaseline, 2).ToString($Inv)) MB (resting window: $RamRestingAt)
   - RAM growth vs baseline        : $(if ($RamGrowthFromBaseline -ge 0) {"+"})$([Math]::Round($RamGrowthFromBaseline, 2).ToString($Inv)) MB
   - Handles Start -> End          : $SafeFirstHandles -> $SafeLastHandles (Delta: $(if ($HandlesDelta -ge 0) {"+"})$HandlesDelta, Max: $MaxHandles)
   - Handles baseline (resting)    : $([int]$HandleBaseline) (resting window: $HandleRestingAt; min seen: $HandleMinPost @ $HandleMinPostAt)
   - Settling burst vs baseline    : first window median $([int]$HandleFirstWindow) ($(if ($HandleSettling -ge 0) {"+"})$([int]$HandleSettling) above resting)
   - Handles growth vs baseline    : $(if ($HandleGrowthFromBaseline -ge 0) {"+"})$([int]$HandleGrowthFromBaseline)
   - Handle trend (all / last 30m) : $([Math]::Round($SlopeAllPerMin, 2).ToString($Inv)) / $([Math]::Round($SlopeLast30PerMin, 2).ToString($Inv)) per minute
   - Sustained rise (full windows): $LongestRiseWindows consecutive 10-min windows with >= +10 handles
   - GDI handles Start -> End      : $([int]$GdiStart) -> $([int]$GdiEnd) (Delta: $([int]($GdiEnd - $GdiStart)), Max: $([int]$GdiMax))
   - USER handles Start -> End     : $([int]$UserStart) -> $([int]$UserEnd) (Delta: $([int]($UserEnd - $UserStart)), Max: $([int]$UserMax))
   - Stability Assessment          : $LeakAssessment
   - Handle growth per 10-min window (post warm-up):
$($WindowLines -join "`r`n")
   - Handle jump events (>= 15 handles in one sample):
$($JumpLines -join "`r`n")

3. BACKGROUND WMI ACTIVITY (WmiPrvSE.exe - all instances)
   - Average WMI CPU               : $([Math]::Round($AvgWmiCpu, 2).ToString($Inv)) %
   - Peak WMI CPU                  : $([Math]::Round($MaxWmiCpu, 2).ToString($Inv)) %
   - Peak WMI Private RAM          : $([Math]::Round($MaxWmiRam, 2).ToString($Inv)) MB
   - Provider host changes         : $($WmiInstanceChanges.Count)
$($WmiChangeSamples -join "`r`n")
   - App handles, 1 host / >1 host : $([Math]::Round($WmiInst1Avg, 1).ToString($Inv)) / $([Math]::Round($WmiInstGt1Avg, 1).ToString($Inv)) (samples: $($WmiInst1.Count) / $($WmiInstGt1.Count))

4. HANDLE TYPES (Sysinternals handle.exe -s, baseline -> last snapshot)
$($HandleTypeLines -join "`r`n")

5. ACTIVITY TIMELINE (markers + application log events)
   - Application log events        : $AppLogEventCount (Hardware lines $(if ($AppLogIncludeHardware) { "included" } else { "excluded" }))
   - Manual markers                : $MarkerCount
   - Last captured events:
$($TimelineLines -join "`r`n")

================================================================================
"@

    Set-Content -LiteralPath $SummaryPath -Value $SummaryReport -Encoding UTF8
    Write-Host $SummaryReport -ForegroundColor Cyan
    Write-Host "All diagnostic files saved to: $LogDir" -ForegroundColor Green
}
