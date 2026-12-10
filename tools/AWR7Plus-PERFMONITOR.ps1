<#
.SYNOPSIS
    Zero-WMI background performance & leak profiler for AWR7Plus.exe (v2.2).
.DESCRIPTION
    Monitors AWR7Plus.exe and all WmiPrvSE.exe instances at BelowNormal priority without
    issuing any WMI/CIM queries in the sampling loop. Uses native Win32 API calls
    (GetProcessIoCounters) and .NET Process objects to record CPU, Private RAM,
    Working Set, OS handles, threads, disk I/O operations/throughput, and WMI host
    activity into a culture-invariant CSV and a summary report.
.PARAMETER ProcessName
    Target process name without the .exe extension (default: AWR7Plus).
.PARAMETER LogDir
    Output directory for telemetry logs (default: .\diag_logs next to this script).
.PARAMETER IntervalSeconds
    Sampling interval in seconds (default: 5).
.PARAMETER DurationMinutes
    Optional session duration limit in minutes (0 = run until Ctrl+C).
.EXAMPLE
    .\AWR7Plus-PerfMonitor.ps1
.EXAMPLE
    .\AWR7Plus-PerfMonitor.ps1 -IntervalSeconds 2 -DurationMinutes 60
#>

[CmdletBinding()]
param(
    [string]$ProcessName = "AWR7Plus",
    [string]$LogDir = "",
    [int]$IntervalSeconds = 5,
    [int]$DurationMinutes = 0
)

# --- 1. SELF-ELEVATION TO ADMINISTRATOR ---
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Warning "Re-launching with Administrator privileges (required for full I/O and WmiPrvSE telemetry)..."
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -ProcessName `"$ProcessName`" -IntervalSeconds $IntervalSeconds -DurationMinutes $DurationMinutes"
    if (-not [string]::IsNullOrWhiteSpace($LogDir)) {
        $argList += " -LogDir `"$LogDir`""
    }
    Start-Process powershell.exe -ArgumentList $argList -Verb RunAs
    exit
}

# --- 2. LOW-PRIORITY EXECUTION (ZERO IMPACT ON SYSTEM / GAMES) ---
$currentProc = [System.Diagnostics.Process]::GetCurrentProcess()
$currentProc.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::BelowNormal
$Host.UI.RawUI.WindowTitle = "$ProcessName PRO Diagnostics v2.2 (Zero-WMI)"

# --- 3. NATIVE WIN32 API FOR ZERO-WMI PROCESS I/O COUNTERS ---
$NativeIoSource = @"
using System;
using System.Runtime.InteropServices;

public struct Awr7IoCounters
{
    public ulong ReadOperationCount;
    public ulong WriteOperationCount;
    public ulong OtherOperationCount;
    public ulong ReadTransferCount;
    public ulong WriteTransferCount;
    public ulong OtherTransferCount;
}

public static class Awr7NativeIo
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out Awr7IoCounters lpIoCounters);

    public static bool TryGetCounters(IntPtr handle, out Awr7IoCounters counters)
    {
        counters = new Awr7IoCounters();
        if (handle == IntPtr.Zero) return false;
        return GetProcessIoCounters(handle, out counters);
    }
}
"@

if (-not ("Awr7NativeIo" -as [type])) {
    Add-Type -TypeDefinition $NativeIoSource -Language CSharp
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
$EventLogPath = Join-Path $LogDir "${ProcessName}_Events_${SessionTimestamp}.log"
$SummaryPath = Join-Path $LogDir "${ProcessName}_Summary_${SessionTimestamp}.txt"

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
        default { Write-Host $line -ForegroundColor Gray }
    }
}

function Format-Num {
    param([double]$Value, [int]$Decimals = 2)
    return ([Math]::Round($Value, $Decimals)).ToString("0.##", $Inv)
}

# --- 5. INITIALIZE TELEMETRY STATE ---
$LogicalCores = [Environment]::ProcessorCount
if ($LogicalCores -lt 1) { $LogicalCores = 1 }

$CsvHeader = @(
    "Timestamp",
    "Elapsed_Sec",
    "App_Status",
    "PID",
    "CPU_Total_Pct",
    "CPU_SingleCore_Pct",
    "CPU_Kernel_Pct",
    "RAM_Private_MB",
    "RAM_WorkingSet_MB",
    "Handles_Count",
    "Threads_Count",
    "IO_Read_Ops_Sec",
    "IO_Write_Ops_Sec",
    "IO_Read_KB_Sec",
    "IO_Write_KB_Sec",
    "WmiPrvSE_Instances_Count",
    "WmiPrvSE_Total_CPU_Pct",
    "WmiPrvSE_Total_RAM_MB",
    "WmiPrvSE_Total_Handles"
) -join ","

$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$CsvWriter = New-Object System.IO.StreamWriter($CsvPath, $false, $Utf8NoBom)
$CsvWriter.WriteLine($CsvHeader)
$CsvWriter.Flush()

$PrevTime = $null
$PrevAppPid = $null
$PrevAppTotalCpuMs = 0.0
$PrevAppPrivCpuMs = 0.0
$PrevAppReadOps = [uint64]0
$PrevAppWriteOps = [uint64]0
$PrevAppReadBytes = [uint64]0
$PrevAppWriteBytes = [uint64]0

$PrevWmiCpuMap = @{}

$StartTime = Get-Date
$SampleCount = 0
$OnlineSamples = 0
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
$MaxWmiRam = 0.0

Clear-Host
Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host "  $ProcessName.exe - BACKGROUND PERFORMANCE PROFILER (v2.2 - ZERO-WMI)" -ForegroundColor Cyan
Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host "  Output Dir    : $LogDir"
Write-Host "  CSV File      : $(Split-Path $CsvPath -Leaf)"
Write-Host "  Interval      : every ${IntervalSeconds}s | Logical Cores: $LogicalCores"
if ($DurationMinutes -gt 0) {
    Write-Host "  Duration      : $DurationMinutes min"
}
Write-Host "  Stop          : Press [Ctrl + C] to stop and generate the summary report" -ForegroundColor Green
Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host ""

Write-EventLogMessage "Started diagnostic session v2.2 (Zero-WMI) for process '$ProcessName' (Interval: ${IntervalSeconds}s)."

# --- 6. MAIN SAMPLING LOOP ---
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

                $CurrTotalCpuMs = $AppProc.TotalProcessorTime.TotalMilliseconds
                $CurrPrivCpuMs = $AppProc.PrivilegedProcessorTime.TotalMilliseconds

                $CurrReadOps = [uint64]0
                $CurrWriteOps = [uint64]0
                $CurrReadBytes = [uint64]0
                $CurrWriteBytes = [uint64]0

                $ioCounters = New-Object Awr7IoCounters
                if ([Awr7NativeIo]::TryGetCounters($AppProc.Handle, [ref]$ioCounters)) {
                    $CurrReadOps = $ioCounters.ReadOperationCount
                    $CurrWriteOps = $ioCounters.WriteOperationCount
                    $CurrReadBytes = $ioCounters.ReadTransferCount
                    $CurrWriteBytes = $ioCounters.WriteTransferCount
                }

                if ($PrevAppPid -eq $AppPid -and $TimeDeltaSec -gt 0.1) {
                    $DeltaCpuMs = $CurrTotalCpuMs - $PrevAppTotalCpuMs
                    $DeltaPrivMs = $CurrPrivCpuMs - $PrevAppPrivCpuMs

                    if ($DeltaCpuMs -ge 0) {
                        $CpuSingleCorePct = ($DeltaCpuMs / ($TimeDeltaSec * 1000.0)) * 100.0
                        $CpuTotalPct = $CpuSingleCorePct / $LogicalCores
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
        }
        if ($WmiTotalRamMB -gt $MaxWmiRam) { $MaxWmiRam = $WmiTotalRamMB }

        # C. WRITE CSV TELEMETRY ROW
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
            $ThreadsCount,
            (Format-Num $IoReadOpsSec 2),
            (Format-Num $IoWriteOpsSec 2),
            (Format-Num $IoReadKBSec 2),
            (Format-Num $IoWriteKBSec 2),
            $WmiInstancesCount,
            (Format-Num $WmiTotalCpuPct 2),
            (Format-Num $WmiTotalRamMB 2),
            $WmiTotalHandles
        ) -join ","

        $CsvWriter.WriteLine($CsvRow)
        if (($SampleCount % 6) -eq 0) {
            $CsvWriter.Flush()
        }

        # D. LIVE CONSOLE STATUS LINE
        $StatusDisplay = if ($AppStatus -eq "ONLINE") {
            "CPU: $(Format-Num $CpuSingleCorePct 1)% (Kernel: $(Format-Num $CpuKernelPct 1)%) | RAM: $(Format-Num $RamPrivateMB 1) MB | Handles: $HandlesCount | WMI($WmiInstancesCount): $(Format-Num $WmiTotalCpuPct 1)% / $(Format-Num $WmiTotalRamMB 1) MB"
        } else {
            "STATUS: OFFLINE (waiting for $ProcessName.exe...) | WMI($WmiInstancesCount): $(Format-Num $WmiTotalRamMB 1) MB"
        }
        Write-Host "`r[$TsStr] Sample #$SampleCount | $StatusDisplay          " -NoNewline

        $PrevTime = $Now
        Start-Sleep -Seconds $IntervalSeconds
    }
}
finally {
    if ($null -ne $CsvWriter) {
        try {
            $CsvWriter.Flush()
            $CsvWriter.Dispose()
        } catch {}
    }

    Write-Host "`n"
    Write-EventLogMessage "Stopping diagnostic session. Generating summary report..."

    $EndTime = Get-Date
    $TotalDuration = $EndTime - $StartTime
    $CalcSamples = [Math]::Max(1, ($OnlineSamples - 1))
    $AvgCpuSingle = if ($OnlineSamples -gt 1) { $SumCpuSingleCore / $CalcSamples } else { 0.0 }
    $AvgWmiCpu = if ($SampleCount -gt 1) { $SumWmiCpu / ($SampleCount - 1) } else { 0.0 }

    $SafeFirstRam = if ($null -ne $FirstRamMB) { $FirstRamMB } else { 0.0 }
    $SafeLastRam = if ($null -ne $LastRamMB) { $LastRamMB } else { 0.0 }
    $RamDeltaMB = $SafeLastRam - $SafeFirstRam

    $SafeFirstHandles = if ($null -ne $FirstHandles) { $FirstHandles } else { 0 }
    $SafeLastHandles = if ($null -ne $LastHandles) { $LastHandles } else { 0 }
    $HandlesDelta = $SafeLastHandles - $SafeFirstHandles

    if ($MinRamMB -eq [double]::MaxValue) { $MinRamMB = 0.0 }

    $LeakAssessment = "NO LEAK DETECTED (stable memory and handle footprint)"
    if ($RamDeltaMB -gt 50 -or $HandlesDelta -gt 150) {
        $LeakAssessment = "WARNING: RESOURCE GROWTH DETECTED (inspect trend in CSV telemetry!)"
    }

    $SummaryReport = @"
================================================================================
  DIAGNOSTIC PERFORMANCE REPORT v2.2 (ZERO-WMI) - $ProcessName.exe
================================================================================
  Start Time       : $($StartTime.ToString("yyyy-MM-dd HH:mm:ss"))
  End Time         : $($EndTime.ToString("yyyy-MM-dd HH:mm:ss"))
  Duration         : $($TotalDuration.ToString("hh\:mm\:ss"))
  Samples Collected: $SampleCount (ONLINE: $OnlineSamples)
  CSV Telemetry    : $CsvPath
  Event Log        : $EventLogPath
================================================================================

1. CPU UTILIZATION ($ProcessName.exe)
   - Average CPU (1 core)          : $([Math]::Round($AvgCpuSingle, 2).ToString($Inv)) %
   - Peak CPU (1 core)             : $([Math]::Round($MaxCpuSingleCore, 2).ToString($Inv)) %
   - Peak Kernel / Driver Time     : $([Math]::Round($MaxCpuKernel, 2).ToString($Inv)) %

2. MEMORY & SYSTEM HANDLES ($ProcessName.exe)
   - Initial Private RAM           : $([Math]::Round($SafeFirstRam, 2).ToString($Inv)) MB
   - Final Private RAM             : $([Math]::Round($SafeLastRam, 2).ToString($Inv)) MB
   - Min / Max Private RAM         : $([Math]::Round($MinRamMB, 2).ToString($Inv)) MB / $([Math]::Round($MaxRamMB, 2).ToString($Inv)) MB
   - Net Memory Delta              : $(if ($RamDeltaMB -ge 0) {"+"})$([Math]::Round($RamDeltaMB, 2).ToString($Inv)) MB
   - Handles Start -> End          : $SafeFirstHandles -> $SafeLastHandles (Delta: $(if ($HandlesDelta -ge 0) {"+"})$HandlesDelta, Max: $MaxHandles)
   - Stability Assessment          : $LeakAssessment

3. BACKGROUND WMI ACTIVITY (WmiPrvSE.exe - all instances)
   - Average WMI CPU               : $([Math]::Round($AvgWmiCpu, 2).ToString($Inv)) %
   - Peak WMI CPU                  : $([Math]::Round($MaxWmiCpu, 2).ToString($Inv)) %
   - Peak WMI Private RAM          : $([Math]::Round($MaxWmiRam, 2).ToString($Inv)) MB

================================================================================
"@

    Set-Content -LiteralPath $SummaryPath -Value $SummaryReport -Encoding UTF8
    Write-Host $SummaryReport -ForegroundColor Cyan
    Write-Host "All diagnostic files saved to: $LogDir" -ForegroundColor Green
}
