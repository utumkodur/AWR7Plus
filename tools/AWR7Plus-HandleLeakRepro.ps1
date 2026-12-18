<#
.SYNOPSIS
    Fully automated AWR7+ Event-handle leak repro. Attach to an already running
    AWR7Plus.exe, drive the UI with UIAutomation, sample per-type handle counts and
    write a self-contained report with a verdict.

.DESCRIPTION
    The operator only starts AWR7Plus normally and runs this script. It self-elevates,
    finds the process, validates the UIAutomation element names, then runs a series of
    isolated phases:

      A0  idle baseline
      A1  tab switching only (UI-only control)
      A2  settings checkbox only (SettingsFileWriter path, no profiles, no hardware)
      A3  TUNING  profile load + ACCEPT
      A6  LEDS    profile load + ACCEPT
      A7  THERMALS profile load + ACCEPT
      A4  TUNING  APPLY NOW          (only with -IncludeHardware)
      A5  PawnIO ON/OFF toggle       (only with -IncludeHardware)
      A8  idle washout

    Per phase it records handle type counts (handle64.exe -s -p), total process
    handles, GDI/USER handles, Private RAM and WmiPrvSE handles, then computes the
    delta and prints/implements the attribution rules from the diagnostic plan.

    Safety: by default NO hardware writes are performed (-IncludeHardware is OFF).
    Profile names are discovered automatically from the first item of each profile
    ComboBox; no test profiles need to be prepared.

.PARAMETER ProcessName
    Target executable name (default AWR7Plus).

.PARAMETER LogDir
    Output directory. Default: <script>\diag_logs\REPRO_AUTO\<timestamp>.

.PARAMETER HandleToolPath
    Explicit path to handle64.exe / handle.exe. Auto-resolved when omitted.

.PARAMETER SnapshotSec
    Interval between per-type handle snapshots (default 5).

.PARAMETER Rounds
    Cycles per active phase (default 60). Forced even for toggle phases.

.PARAMETER Quick
    Shorter smoke run (~15 min): fewer rounds and shorter idle phases.

.PARAMETER Order
    Normal: A0 A1 A2 A3 A6 A7 A8. Reverse: A0 A1 A7 A6 A3 A2 A8 (control run).

.PARAMETER DryRun
    Only validate that every UIAutomation element can be found. No sampling, no
    profile changes, no settings changes. Returns in ~30 seconds.

.PARAMETER IncludeHardware
    Enables A4 (APPLY NOW) and A5 (PawnIO toggle). Off by default.

.PARAMETER ProfilePrefix
    Prefer profiles whose name starts with this prefix; falls back to the first item.

.PARAMETER NoElevate
    Skip self-elevation. Intended only for automated smoke tests: handle.exe and
    UIAutomation against an elevated app will be unavailable, so results are invalid.

.PARAMETER IsolateTabs
    Isolation mode for the confirmed H4 leak. Replaces the module phases with four
    two-tab pairs (TUNING <-> LEDS / THERMALS / SENSORS / MISC), 30 cycles each by
    default, and ranks them by Event/switch. No profiles, settings or hardware writes.

.PARAMETER ProbeSensors
    Splits the confirmed SENSORS leak into two competing paths. P1 stays on SENSORS
    and clicks REFRESH NOW (Event/refresh); P2 freezes readings and switches
    TUNING <-> SENSORS (Event/activation). Takes precedence over -IsolateTabs.
    No profiles, settings or hardware writes.

.EXAMPLE
    .\AWR7Plus-HandleLeakRepro.ps1 -DryRun

.EXAMPLE
    .\AWR7Plus-HandleLeakRepro.ps1 -Quick

.EXAMPLE
    .\AWR7Plus-HandleLeakRepro.ps1 -IsolateTabs

.EXAMPLE
    .\AWR7Plus-HandleLeakRepro.ps1 -ProbeSensors

.EXAMPLE
    .\AWR7Plus-HandleLeakRepro.ps1 -Order Reverse -LogDir 'D:\diag\REPRO-R2'
#>

[CmdletBinding()]
param(
    [string]$ProcessName = 'AWR7Plus',
    [string]$LogDir = '',
    [string]$HandleToolPath = '',
    [int]$SnapshotSec = 5,
    [int]$Rounds = 60,
    [switch]$Quick,
    [ValidateSet('Normal', 'Reverse')][string]$Order = 'Normal',
    [switch]$DryRun,
    [switch]$IncludeHardware,
    [string]$ProfilePrefix = '',
    [switch]$NoElevate,
    [switch]$IsolateTabs,
    [switch]$ProbeSensors
)

# --- 1. SELF-ELEVATION --------------------------------------------------------
# handle.exe and UIAutomation against an elevated WPF app both require admin.
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $NoElevate -and -not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    foreach ($key in $PSBoundParameters.Keys) {
        $value = $PSBoundParameters[$key]
        if ($value -is [System.Management.Automation.SwitchParameter]) {
            if ($value) { $argList += " -$key" }
        }
        else {
            $argList += " -$key `"$value`""
        }
    }
    $pwshPath = (Get-Process -Id $PID).Path
    Write-Warning 'Re-launching elevated (handle.exe + UIAutomation need admin).'
    Start-Process -FilePath $pwshPath -ArgumentList $argList -Verb RunAs
    exit
}

# --- 2. ASSemblies + native helpers ------------------------------------------
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$NativeSource = @"
using System;
using System.Runtime.InteropServices;

public static class Awr7ReproNative
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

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
if (-not ('Awr7ReproNative' -as [type])) {
    Add-Type -TypeDefinition $NativeSource -Language CSharp
}

# --- 3. OUTPUT ---------------------------------------------------------------
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
if ([string]::IsNullOrWhiteSpace($LogDir)) {
    $baseDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { (Get-Location).Path }
    $LogDir = Join-Path $baseDir "diag_logs\REPRO_AUTO\$stamp"
}
if (-not (Test-Path -LiteralPath $LogDir)) {
    New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
}

$script:SamplesCsv  = Join-Path $LogDir 'samples.csv'
$script:PhasesCsv   = Join-Path $LogDir 'phases.csv'
$script:ReportPath  = Join-Path $LogDir 'report.md'
$script:SessionLog  = Join-Path $LogDir 'session.log'
$script:Samples     = [System.Collections.Generic.List[object]]::new()
$script:StartedAt   = [datetime]::Now
$script:UtcStart    = [datetime]::UtcNow
$script:NextSample  = [datetime]::UtcNow
$script:Sampling    = -not $DryRun
$script:ProcessGone = $false
$script:Executed    = [System.Collections.Generic.List[object]]::new()
$script:UiFailures  = [System.Collections.Generic.List[string]]::new()
$script:Warned      = @{}
$script:ProfileCursor = @{}
$script:CurrentPhase = 'setup'
$utf8NoBom = New-Object System.Text.UTF8Encoding $false

function Warn-Once {
    param([Parameter(Mandatory)][string]$Key, [Parameter(Mandatory)][string]$Message)
    if ($script:Warned.ContainsKey($Key)) { return }
    $script:Warned[$Key] = $true
    $script:UiFailures.Add($Message)
    Write-Session "WARN: $Message"
}

Set-Content -LiteralPath $script:SamplesCsv -Value 'Timestamp,ElapsedSec,Phase,Metric,Value' -Encoding UTF8
Set-Content -LiteralPath $script:SessionLog -Value "# AWR7+ handle-leak repro session $stamp" -Encoding UTF8

function Write-Session {
    param([Parameter(Mandatory)][string]$Message)
    $line = '[{0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $Message
    Write-Host $line
    Add-Content -LiteralPath $script:SessionLog -Value $line -Encoding UTF8
}

# --- 4. TARGET PROCESS -------------------------------------------------------
$candidates = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
if ($candidates.Count -eq 0) {
    throw "No $ProcessName process found. Start the application first, then run this script."
}
$target = $candidates | Sort-Object StartTime -Descending | Select-Object -First 1
$script:TargetPid = $target.Id
if ($candidates.Count -gt 1) {
    Write-Session "WARN: multiple $ProcessName processes; using PID $script:TargetPid (newest)."
}
if ($target.MainWindowHandle -eq [IntPtr]::Zero) {
    Write-Session 'WARN: main window handle is 0 (hidden in tray?). Restore the window before -DryRun; UIAutomation needs a visible window.'
}
Write-Session "Target PID: $script:TargetPid (started $($target.StartTime.ToString('HH:mm:ss')))"

if ([string]::IsNullOrWhiteSpace($HandleToolPath)) {
    $possibilities = @(
        (Join-Path $PSScriptRoot 'handle\handle64.exe'),
        (Join-Path $PSScriptRoot 'handle\handle.exe')
    )
    $HandleToolPath = $possibilities | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($HandleToolPath)) {
        $onPath = Get-Command handle64.exe -ErrorAction SilentlyContinue
        if ($null -ne $onPath) { $HandleToolPath = $onPath.Source }
    }
}
if ([string]::IsNullOrWhiteSpace($HandleToolPath) -or -not (Test-Path -LiteralPath $HandleToolPath)) {
    throw 'handle64.exe not found. Pass -HandleToolPath with an explicit path.'
}
$script:HandleTool = $HandleToolPath
Write-Session "Handle tool: $HandleToolPath"

# --- 5. SAMPLING -------------------------------------------------------------
function Get-HandleCounts {
    param([string]$ToolPath, [int]$TargetPid)
    $counts = @{}
    $total = -1
    try {
        $output = & $ToolPath -accepteula -nobanner -s -p $TargetPid 2>&1
    }
    catch { return $null }
    foreach ($line in $output) {
        $text = [string]$line
        if ($text -match '^\s*(?<type>.+?)\s*:\s*(?<count>\d+)\s*$') {
            $type = $Matches['type'].Trim()
            $count = [int]$Matches['count']
            if ($type -eq 'Total handles') { $total = $count; continue }
            if ($counts.ContainsKey($type)) { $counts[$type] += $count }
            else { $counts[$type] = $count }
        }
    }
    if ($counts.Count -eq 0) { return $null }
    return [pscustomobject]@{ Counts = $counts; Total = $total }
}

function Add-Sample {
    param([Parameter(Mandatory)][string]$Phase)
    if (-not $script:Sampling -or $script:ProcessGone) { return }

    $proc = Get-Process -Id $script:TargetPid -ErrorAction SilentlyContinue
    if ($null -eq $proc) {
        $script:ProcessGone = $true
        Write-Session "ERROR: target PID $script:TargetPid exited. Sampling stopped."
        return
    }

    $snap = Get-HandleCounts -ToolPath $script:HandleTool -TargetPid $script:TargetPid
    $now = [datetime]::Now
    $timestamp = $now.ToString('yyyy-MM-dd HH:mm:ss')
    $elapsed = ([datetime]::UtcNow - $script:UtcStart).TotalSeconds.ToString('F1', [System.Globalization.CultureInfo]::InvariantCulture)

    $values = [ordered]@{}
    if ($null -ne $snap) {
        foreach ($key in $snap.Counts.Keys) { $values[$key] = $snap.Counts[$key] }
        $values['__TOTAL__'] = $snap.Total
    }
    $values['__HANDLES__'] = $proc.HandleCount

    $rawHandle = [IntPtr]::Zero
    try {
        $h = $proc.Handle
        if ($null -ne $h -and $h -is [IntPtr]) { $rawHandle = $h }
    }
    catch { }
    $values['__GDI__'] = [Awr7ReproNative]::GetGdiHandles($rawHandle)
    $values['__USER__'] = [Awr7ReproNative]::GetUserHandles($rawHandle)
    $values['__RAM_MB__'] = [Math]::Round($proc.PrivateMemorySize64 / 1MB, 2)
    $wmiSum = 0
    foreach ($wp in (Get-Process -Name 'WmiPrvSE' -ErrorAction SilentlyContinue)) { $wmiSum += $wp.HandleCount }
    $values['__WMI_HANDLES__'] = $wmiSum

    foreach ($key in $values.Keys) {
        $script:Samples.Add([pscustomobject]@{
            Timestamp  = $timestamp
            ElapsedSec = $elapsed
            Phase      = $Phase
            Metric     = $key
            Value      = $values[$key]
        })
    }
}

function Sync-Sample {
    param([string]$Phase)
    $now = [datetime]::UtcNow
    if ($now -ge $script:NextSample) {
        Add-Sample -Phase $Phase
        $script:NextSample = $now.AddSeconds($SnapshotSec)
    }
}

function Wait-Seconds {
    param([double]$Seconds, [string]$Phase)
    if ($Seconds -le 0) { return }
    $end = [datetime]::UtcNow.AddSeconds($Seconds)
    while ([datetime]::UtcNow -lt $end) {
        Sync-Sample -Phase $Phase
        $remaining = ($end - [datetime]::UtcNow).TotalMilliseconds
        if ($remaining -le 0) { break }
        Start-Sleep -Milliseconds ([int][Math]::Min(250, [Math]::Max(25, $remaining)))
    }
}

# --- 6. UI AUTOMATION --------------------------------------------------------
function Find-All-El {
    param(
        [Parameter(Mandatory)][string]$Name,
        [System.Windows.Automation.ControlType]$ControlType
    )
    try {
        $conditions = [System.Collections.Generic.List[System.Windows.Automation.Condition]]::new()
        $conditions.Add([System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $script:TargetPid))
        $conditions.Add([System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::NameProperty, $Name))
        if ($null -ne $ControlType) {
            $conditions.Add([System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $ControlType))
        }
        $condition = [System.Windows.Automation.AndCondition]::new($conditions.ToArray())
        $collection = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants, $condition)
        return @($collection | ForEach-Object { $_ })
    }
    catch { return @() }
}

function Find-El {
    param(
        [Parameter(Mandatory)][string]$Name,
        [System.Windows.Automation.ControlType]$ControlType,
        [int]$Retry = 2
    )
    for ($attempt = 0; $attempt -le $Retry; $attempt++) {
        $matches = @(Find-All-El -Name $Name -ControlType $ControlType)
        if ($matches.Count -gt 0) { return $matches[0] }
        Start-Sleep -Milliseconds 150
    }
    return $null
}

function Invoke-El {
    param(
        [Parameter(Mandatory)][string]$Name,
        [int]$Retry = 3,
        [switch]$Toggle
    )
    for ($attempt = 0; $attempt -lt $Retry; $attempt++) {
        foreach ($element in @(Find-All-El -Name $Name)) {
            if ($null -ne $element -and -not $element.Current.IsOffscreen -and $element.Current.IsEnabled) {
                try {
                    if ($Toggle) {
                        $element.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
                    }
                    else {
                        $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    }
                    return $true
                }
                catch { }
            }
        }
        Start-Sleep -Milliseconds 250
    }
    Warn-Once -Key "invoke:$Name" -Message "cannot invoke '$Name' (missing, offscreen or disabled)"
    return $false
}

function Invoke-DiscardIfEnabled {
    # DISCARD is disabled whenever there are no pending changes. That is the normal
    # state at phase boundaries, so it must not be reported as a UIA failure.
    param([Parameter(Mandatory)][string]$Name)
    foreach ($element in @(Find-All-El -Name $Name)) {
        if ($null -ne $element -and -not $element.Current.IsOffscreen -and $element.Current.IsEnabled) {
            try {
                $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                return $true
            }
            catch { }
        }
    }
    return $false
}

function Set-SensorsFrozen {
    # The button label follows the state (FREEZE READINGS / UNFREEZE READINGS).
    # Check the opposite label first: if it is present, the requested state is
    # already active and invoking anything would be a needless UIA failure.
    param([Parameter(Mandatory)][bool]$Frozen)

    $target = if ($Frozen) { 'FREEZE READINGS' } else { 'UNFREEZE READINGS' }
    $other = if ($Frozen) { 'UNFREEZE READINGS' } else { 'FREEZE READINGS' }
    if (@(Find-All-El -Name $other).Count -gt 0) { return $true }

    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        foreach ($element in @(Find-All-El -Name $target)) {
            if ($null -ne $element -and -not $element.Current.IsOffscreen -and $element.Current.IsEnabled) {
                try {
                    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    return $true
                }
                catch { }
            }
        }
        Start-Sleep -Milliseconds 200
    }
    Warn-Once -Key "freeze:$target" -Message "cannot set sensor freeze state via '$target'"
    return $false
}

function Select-Tab {
    param([Parameter(Mandatory)][string]$Name)
    $element = Find-El -Name $Name -ControlType ([System.Windows.Automation.ControlType]::TabItem)
    if ($null -eq $element) {
        Warn-Once -Key "tab:$Name" -Message "tab '$Name' not found"
        return $false
    }
    try {
        $pattern = $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        if (-not $pattern.Current.IsSelected) { $pattern.Select() }
        Wait-Seconds -Seconds 0.5 -Phase $script:CurrentPhase
        return $true
    }
    catch {
        Warn-Once -Key "tab:$Name" -Message "tab '$Name' not selectable: $($_.Exception.Message)"
        return $false
    }
}

function Select-Profile {
    param([Parameter(Mandatory)][string]$ComboName)
    $combo = Find-El -Name $ComboName -ControlType ([System.Windows.Automation.ControlType]::ComboBox)
    if ($null -eq $combo) {
        Warn-Once -Key "combo:$ComboName" -Message "combo '$ComboName' not found"
        return $null
    }
    try {
        $expand = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        $expand.Expand()
        Start-Sleep -Milliseconds 250
        $items = @($combo.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::ListItem)) | ForEach-Object { $_ })

        # WPF exposes the drop-down popup either under the ComboBox or as a
        # top-level ListItem, depending on the UIA view. Cover both.
        if ($items.Count -eq 0) {
            $rootCondition = [System.Windows.Automation.AndCondition]::new(@(
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $script:TargetPid),
                [System.Windows.Automation.PropertyCondition]::new(
                    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                    [System.Windows.Automation.ControlType]::ListItem)))
            $items = @([System.Windows.Automation.AutomationElement]::RootElement.FindAll(
                [System.Windows.Automation.TreeScope]::Descendants, $rootCondition) | ForEach-Object { $_ })
        }

        $pool = $items
        if (-not [string]::IsNullOrWhiteSpace($ProfilePrefix)) {
            $filtered = @($items | Where-Object { $_.Current.Name -like "$ProfilePrefix*" } | ForEach-Object { $_ })
            if ($filtered.Count -gt 0) { $pool = $filtered }
        }
        if ($pool.Count -eq 0) {
            $expand.Collapse()
            Warn-Once -Key "combo:$ComboName" -Message "combo '$ComboName' has no profiles"
            return $null
        }

        # Selecting the already-selected item fires no SelectionChanged, so the
        # profile would not reload and ACCEPT would stay disabled. Round-robin
        # between at least two entries to guarantee a real change every cycle.
        if (-not $script:ProfileCursor.ContainsKey($ComboName)) { $script:ProfileCursor[$ComboName] = -1 }
        if ($pool.Count -gt 1) {
            $index = ($script:ProfileCursor[$ComboName] + 1) % $pool.Count
            $script:ProfileCursor[$ComboName] = $index
        }
        else {
            $index = 0
            Warn-Once -Key "single:$ComboName" -Message "combo '$ComboName' has only one profile; repeated loads may be no-ops"
        }

        $candidate = $pool[$index]
        $chosen = $candidate.Current.Name
        $candidate.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $expand.Collapse()
        Wait-Seconds -Seconds 0.5 -Phase $script:CurrentPhase
        return $chosen
    }
    catch {
        Warn-Once -Key "combo:$ComboName" -Message "combo '$ComboName' selection failed: $($_.Exception.Message)"
        return $null
    }
}

function Invoke-PawnIoSwitch {
    # AutomationProperties.Name is stable even though the button Content changes
    # between "PAWNIO OC ON" and "PAWNIO OC OFF". Two instances exist in XAML
    # (status strip + overlay); Invoke-El picks the visible/enabled one.
    return Invoke-El -Name 'PAWNIO OC toggle' -Retry 3
}

# --- 7. PHASE DEFINITIONS ----------------------------------------------------
$effectiveRounds = if ($Quick) { [Math]::Min($Rounds, 20) } else { $Rounds }
if ($effectiveRounds % 2 -ne 0) { $effectiveRounds++ }
$idleA0 = if ($Quick) { 180 } else { 480 }
$idleA8 = if ($Quick) { 180 } else { 600 }
$tabRounds = if ($Quick) { 20 } else { 30 }
$settle = 1.2   # never reduce below the 400 ms settings debounce

$acceptPhases = @(
    @{ Id = 'A3'; Name = 'TUNING accept (no hardware)';   Kind = 'Accept'; Tab = 'TUNING';   Combo = 'Tuning profile list';   Accept = 'Accept tuning changes';    Discard = 'Discard tuning changes';  Rounds = $effectiveRounds },
    @{ Id = 'A6'; Name = 'LEDS accept';                   Kind = 'Accept'; Tab = 'LEDS';     Combo = 'LED profile list';      Accept = 'Accept all LED changes';   Discard = 'Discard all LED changes'; Rounds = $effectiveRounds },
    @{ Id = 'A7'; Name = 'THERMALS accept';               Kind = 'Accept'; Tab = 'THERMALS'; Combo = 'Thermal profile list';  Accept = 'Accept all thermal changes'; Discard = 'Discard all thermal changes'; Rounds = $effectiveRounds }
)

$commonStart = @(
    @{ Id = 'A0'; Name = 'Idle baseline';      Kind = 'Idle'; Seconds = $idleA0 },
    @{ Id = 'A1'; Name = 'Tab switching only'; Kind = 'Tabs'; Rounds = $tabRounds }
)
$commonEnd = @(
    @{ Id = 'A8'; Name = 'Idle washout'; Kind = 'Idle'; Seconds = $idleA8 }
)

if ($ProbeSensors) {
    if ($IsolateTabs) { Write-Warning '-ProbeSensors takes precedence over -IsolateTabs.' }
    $probeRounds = if ($Quick) { 10 } else { 30 }
    $probeIdle = if ($Quick) { 60 } else { 120 }
    $phaseList = @(
        @{ Id = 'A0'; Name = 'Idle baseline (probe)'; Kind = 'Idle'; Seconds = $probeIdle },
        @{
            Id = 'P1'; Name = 'SENSORS REFRESH NOW only'; Kind = 'RefreshOnly'
            Unit = 'refresh'; Rounds = $probeRounds; Tab = 'SENSORS'
        },
        @{
            Id = 'P2'; Name = 'SENSORS frozen, tab switching (baseline)'; Kind = 'FrozenSwitch'
            Unit = 'activation'; Rounds = $probeRounds; From = 'TUNING'; To = 'SENSORS'
        },
        @{
            Id = 'P3'; Name = 'SENSORS live, tab switching (control)'; Kind = 'LiveSwitch'
            Unit = 'activation'; Rounds = $probeRounds; From = 'TUNING'; To = 'SENSORS'
        },
        @{ Id = 'A8'; Name = 'Idle washout (probe)'; Kind = 'Idle'; Seconds = $probeIdle }
    )
}
elseif ($IsolateTabs) {
    $isolationRounds = if ($Quick) { 12 } else { 30 }
    if ($isolationRounds % 2 -ne 0) { $isolationRounds++ }
    $isolationIdle = if ($Quick) { 60 } else { 120 }
    $isolationTargets = @('LEDS', 'THERMALS', 'SENSORS', 'MISC')
    $isolationPhases = @(
        for ($i = 0; $i -lt $isolationTargets.Count; $i++) {
            $target = $isolationTargets[$i]
            @{
                Id     = 'I' + ($i + 1)
                Name   = "TUNING <-> $target"
                Kind   = 'IsolateTabs'
                From   = 'TUNING'
                To     = $target
                Rounds = $isolationRounds
            }
        }
    )
    $phaseList = @(
        @{ Id = 'A0'; Name = 'Idle baseline (isolation)'; Kind = 'Idle'; Seconds = $isolationIdle }
    ) + $isolationPhases + @(
        @{ Id = 'A8'; Name = 'Idle washout (isolation)'; Kind = 'Idle'; Seconds = $isolationIdle }
    )
}
elseif ($Order -eq 'Reverse') {
    $phaseList = @() + $commonStart + @($acceptPhases[2], $acceptPhases[1], $acceptPhases[0]) +
                 @{ Id = 'A2'; Name = 'Settings checkbox only'; Kind = 'Settings'; Rounds = $effectiveRounds } + $commonEnd
}
else {
    $phaseList = @() + $commonStart +
                 @(@{ Id = 'A2'; Name = 'Settings checkbox only'; Kind = 'Settings'; Rounds = $effectiveRounds }) +
                 $acceptPhases + $commonEnd
}

if ($IncludeHardware -and -not $IsolateTabs -and -not $ProbeSensors) {
    $hardware = @(
        @{ Id = 'A4'; Name = 'TUNING APPLY NOW (MSR writes)'; Kind = 'Apply'; Rounds = $effectiveRounds },
        @{ Id = 'A5'; Name = 'PawnIO ON/OFF toggle';          Kind = 'PawnIo'; Rounds = 10 }
    )
    $newList = [System.Collections.Generic.List[object]]::new()
    foreach ($p in $phaseList) {
        if ($p.Id -eq 'A8') { foreach ($h in $hardware) { $newList.Add($h) } }
        $newList.Add($p)
    }
    $phaseList = $newList.ToArray()
}

# --- 8. DRY RUN --------------------------------------------------------------
if ($DryRun) {
    Write-Session 'DRY RUN - validating UIAutomation names only (no changes, no sampling).'

    if ($ProbeSensors) {
        $null = Select-Tab -Name 'SENSORS'
        $probeResults = [System.Collections.Generic.List[object]]::new()
        $refresh = Find-El -Name 'REFRESH NOW' -Retry 1
        $probeResults.Add([pscustomobject]@{ Element = 'button REFRESH NOW'; Found = ($null -ne $refresh) })
        $freeze = Find-El -Name 'FREEZE READINGS' -Retry 1
        $unfreeze = Find-El -Name 'UNFREEZE READINGS' -Retry 1
        $probeResults.Add([pscustomobject]@{
            Element = 'freeze toggle (FREEZE or UNFREEZE READINGS)'
            Found   = ($null -ne $freeze -or $null -ne $unfreeze)
        })
        foreach ($tab in @('TUNING', 'SENSORS')) {
            $ok = Select-Tab -Name $tab
            $probeResults.Add([pscustomobject]@{ Element = "tab $tab"; Found = $ok })
        }
        $probeResults | Format-Table -AutoSize | Out-Host
        $probeMissing = @($probeResults | Where-Object { -not $_.Found })
        if ($probeMissing.Count -gt 0) {
            Write-Session "DRY RUN FAILED: $($probeMissing.Count) probe element(s) missing. See list above."
            exit 2
        }
        Write-Session 'DRY RUN OK - sensor probe elements found. Safe to run -ProbeSensors.'
        exit 0
    }

    if ($IsolateTabs) {
        $isoResults = [System.Collections.Generic.List[object]]::new()
        foreach ($tab in @('TUNING', 'LEDS', 'THERMALS', 'SENSORS', 'MISC')) {
            $ok = Select-Tab -Name $tab
            $isoResults.Add([pscustomobject]@{ Element = "tab $tab"; Found = $ok })
        }
        $isoResults | Format-Table -AutoSize | Out-Host
        $isoMissing = @($isoResults | Where-Object { -not $_.Found })
        if ($isoMissing.Count -gt 0) {
            Write-Session "DRY RUN FAILED: $($isoMissing.Count) isolation tab(s) missing. See list above."
            exit 2
        }
        Write-Session 'DRY RUN OK - all isolation tabs found. Safe to run -IsolateTabs.'
        exit 0
    }

    $results = [System.Collections.Generic.List[object]]::new()
    foreach ($tab in @('TUNING', 'LEDS', 'THERMALS')) {
        $ok = Select-Tab -Name $tab
        $results.Add([pscustomobject]@{ Element = "tab $tab"; Found = $ok })
        if ($ok) {
            $spec = $acceptPhases | Where-Object { $_.Tab -eq $tab } | Select-Object -First 1
            foreach ($entry in @(
                @{ Label = "combo $($spec.Combo)"; Name = $spec.Combo; Type = [System.Windows.Automation.ControlType]::ComboBox },
                @{ Label = "accept $($spec.Accept)"; Name = $spec.Accept; Type = $null },
                @{ Label = "discard $($spec.Discard)"; Name = $spec.Discard; Type = $null }
            )) {
                $el = Find-El -Name $entry.Name -ControlType $entry.Type -Retry 1
                $results.Add([pscustomobject]@{ Element = $entry.Label; Found = ($null -ne $el) })
            }
        }
    }
    $null = Select-Tab -Name 'TUNING'
    $cb = Find-El -Name 'Apply tuning profile on startup' -Retry 1
    $results.Add([pscustomobject]@{ Element = 'checkbox Apply tuning profile on startup'; Found = ($null -ne $cb) })
    $ap = Find-El -Name 'APPLY NOW' -Retry 1
    $results.Add([pscustomobject]@{ Element = 'button APPLY NOW'; Found = ($null -ne $ap) })

    $results | Format-Table -AutoSize | Out-Host
    $missing = @($results | Where-Object { -not $_.Found })
    if ($missing.Count -gt 0) {
        Write-Session "DRY RUN FAILED: $($missing.Count) element(s) missing. See list above."
        exit 2
    }
    Write-Session 'DRY RUN OK - all elements found. Safe to run the full repro.'
    exit 0
}

# --- 9. PHASE EXECUTION ------------------------------------------------------
function Run-Phase {
    param([Parameter(Mandatory)][hashtable]$Phase)

    $script:CurrentPhase = $Phase.Id
    $Phase['Cycles'] = 0
    $Phase['Switches'] = 0
    $Phase['Status'] = 'OK'
    $activeKinds = @('Tabs', 'IsolateTabs', 'RefreshOnly', 'FrozenSwitch', 'LiveSwitch', 'Settings', 'Accept', 'Apply', 'PawnIo')

    Write-Session "PHASE $($Phase.Id) START - $($Phase.Name)"
    Add-Sample -Phase $Phase.Id

    # A phase without rounds would silently finish in ~2 s and report a fake 0 delta.
    if ($Phase.Kind -in $activeKinds -and [int]$Phase['Rounds'] -lt 1) {
        $Phase['Status'] = 'SKIPPED'
        Write-Session "WARN: phase $($Phase.Id) has no rounds; marking SKIPPED"
        Add-Sample -Phase $Phase.Id
        $script:Executed.Add($Phase)
        Write-Session "PHASE $($Phase.Id) END (cycles=0, SKIPPED)"
        return
    }

    switch ($Phase.Kind) {
        'Idle' {
            Wait-Seconds -Seconds $Phase.Seconds -Phase $Phase.Id
        }
        'Tabs' {
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                foreach ($tab in @('TUNING', 'LEDS', 'THERMALS')) {
                    $null = Select-Tab -Name $tab
                    Wait-Seconds -Seconds 0.2 -Phase $Phase.Id
                }
                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
            }
            $Phase['Switches'] = [int]$Phase['Cycles'] * 3
        }
        'IsolateTabs' {
            $null = Select-Tab -Name $Phase.From
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Select-Tab -Name $Phase.To
                Wait-Seconds -Seconds 0.2 -Phase $Phase.Id
                $Phase['Switches'] = [int]$Phase['Switches'] + 1

                $null = Select-Tab -Name $Phase.From
                Wait-Seconds -Seconds 0.2 -Phase $Phase.Id
                $Phase['Switches'] = [int]$Phase['Switches'] + 1

                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
                if ($i % 10 -eq 0) { Write-Session "  $($Phase.Id): $i / $($Phase.Rounds) cycles" }
            }
        }
        'RefreshOnly' {
            # P1: stay on SENSORS and force the same Refresh() work that Activate()
            # performs, without ever recreating the view. The 3 s tab timer also
            # fires during this phase (~1 extra read per 3 s); A0 is the reference.
            $null = Select-Tab -Name $Phase.Tab
            $null = Set-SensorsFrozen -Frozen $false
            Wait-Seconds -Seconds 0.8 -Phase $Phase.Id
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Invoke-El -Name 'REFRESH NOW' -Retry 2
                Wait-Seconds -Seconds 1.0 -Phase $Phase.Id
                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
                if ($i % 10 -eq 0) { Write-Session "  $($Phase.Id): $i / $($Phase.Rounds) refreshes" }
            }
        }
        'FrozenSwitch' {
            # P2: Frozen makes Refresh() return immediately, so only view creation
            # and module activation remain. Two switches per activation cycle.
            $null = Select-Tab -Name $Phase.To
            $null = Set-SensorsFrozen -Frozen $true
            $null = Select-Tab -Name $Phase.From
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Select-Tab -Name $Phase.To
                Wait-Seconds -Seconds 0.2 -Phase $Phase.Id
                $Phase['Switches'] = [int]$Phase['Switches'] + 1

                $null = Select-Tab -Name $Phase.From
                Wait-Seconds -Seconds 0.2 -Phase $Phase.Id
                $Phase['Switches'] = [int]$Phase['Switches'] + 1

                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
                if ($i % 10 -eq 0) { Write-Session "  $($Phase.Id): $i / $($Phase.Rounds) activations" }
            }
            # Leave live readings enabled before the control phase.
            $null = Select-Tab -Name $Phase.To
            $null = Set-SensorsFrozen -Frozen $false
        }
        'LiveSwitch' {
            # P3: identical tab recreation to P2 but with live Refresh() enabled.
            # P3 - P2 isolates the leak that needs both a fresh view and a read
            # started by Activate() before that view was realised.
            $null = Select-Tab -Name $Phase.To
            $null = Set-SensorsFrozen -Frozen $false
            $null = Select-Tab -Name $Phase.From
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Select-Tab -Name $Phase.To
                Wait-Seconds -Seconds 0.2 -Phase $Phase.Id
                $Phase['Switches'] = [int]$Phase['Switches'] + 1

                $null = Select-Tab -Name $Phase.From
                Wait-Seconds -Seconds 0.2 -Phase $Phase.Id
                $Phase['Switches'] = [int]$Phase['Switches'] + 1

                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
                if ($i % 10 -eq 0) { Write-Session "  $($Phase.Id): $i / $($Phase.Rounds) activations" }
            }
        }
        'Settings' {
            $null = Select-Tab -Name 'TUNING'
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Invoke-El -Name 'Apply tuning profile on startup' -Toggle
                Wait-Seconds -Seconds $settle -Phase $Phase.Id
                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
            }
            # Even number of toggles restores the original value; make sure anyway.
            $null = Select-Tab -Name 'TUNING'
        }
        'Accept' {
            $null = Select-Tab -Name $Phase.Tab
            $null = Invoke-DiscardIfEnabled -Name $Phase.Discard
            $null = Select-Profile -ComboName $Phase.Combo
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Select-Profile -ComboName $Phase.Combo
                $null = Invoke-El -Name $Phase.Accept
                Wait-Seconds -Seconds $settle -Phase $Phase.Id
                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
                if ($i % 10 -eq 0) { Write-Session "  $($Phase.Id): $i / $($Phase.Rounds) cycles" }
            }
            $null = Invoke-DiscardIfEnabled -Name $Phase.Discard
        }
        'Apply' {
            $null = Select-Tab -Name 'TUNING'
            $null = Invoke-DiscardIfEnabled -Name 'Discard tuning changes'
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Invoke-El -Name 'APPLY NOW'
                Wait-Seconds -Seconds 2.0 -Phase $Phase.Id
                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
                if ($i % 10 -eq 0) { Write-Session "  $($Phase.Id): $i / $($Phase.Rounds) cycles" }
            }
        }
        'PawnIo' {
            $null = Select-Tab -Name 'TUNING'
            for ($i = 1; $i -le $Phase.Rounds; $i++) {
                $null = Invoke-PawnIoSwitch
                Wait-Seconds -Seconds 2.0 -Phase $Phase.Id
                Sync-Sample -Phase $Phase.Id
                $Phase['Cycles'] = [int]$Phase['Cycles'] + 1
            }
            # Restore the original state by applying one more even toggle cycle.
            $null = Invoke-PawnIoSwitch
            $null = Invoke-PawnIoSwitch
        }
    }

    if ($Phase.Kind -in $activeKinds -and [int]$Phase['Cycles'] -lt 1) {
        $Phase['Status'] = 'SKIPPED'
        Write-Session "WARN: phase $($Phase.Id) executed 0 cycles; marking SKIPPED"
    }
    Add-Sample -Phase $Phase.Id
    $script:Executed.Add($Phase)
    Write-Session "PHASE $($Phase.Id) END (cycles=$($Phase['Cycles']))"
}

$displayRounds = if ($ProbeSensors) { $probeRounds } elseif ($IsolateTabs) { $isolationRounds } else { $effectiveRounds }
Write-Session "Run mode: Order=$Order IsolateTabs=$([bool]$IsolateTabs) ProbeSensors=$([bool]$ProbeSensors) Quick=$([bool]$Quick) Rounds=$displayRounds SnapshotSec=$SnapshotSec IncludeHardware=$([bool]$IncludeHardware -and -not $IsolateTabs -and -not $ProbeSensors)"

try {
    foreach ($phase in $phaseList) {
        if ($script:ProcessGone) { break }
        Run-Phase -Phase $phase
    }
}
catch {
    Write-Session "FATAL: $($_.Exception.Message)"
}
finally {
    # Leave the UI in a clean state: discard pending edits on the last active tab.
    if ($ProbeSensors) {
        $null = Select-Tab -Name 'SENSORS'
        $null = Set-SensorsFrozen -Frozen $false
    }
    foreach ($d in @('Discard all thermal changes', 'Discard all LED changes', 'Discard tuning changes')) {
        $null = Invoke-DiscardIfEnabled -Name $d
    }
    $null = Select-Tab -Name 'TUNING'

    # Persist raw samples.
    $sampleLines = [System.Collections.Generic.List[string]]::new()
    $sampleLines.Add('Timestamp,ElapsedSec,Phase,Metric,Value')
    foreach ($s in $script:Samples) {
        $sampleLines.Add(('{0},{1},{2},{3},{4}' -f @($s.Timestamp, $s.ElapsedSec, $s.Phase, $s.Metric, $s.Value)))
    }
    [System.IO.File]::WriteAllLines($script:SamplesCsv, $sampleLines, $utf8NoBom)

    # --- 10. ANALYSIS --------------------------------------------------------
    function Get-MetricValue {
        param([string]$PhaseId, [string]$Metric, [string]$Edge)
        $rows = @($script:Samples | Where-Object { $_.Phase -eq $PhaseId -and $_.Metric -eq $Metric })
        if ($rows.Count -eq 0) { return $null }
        $pick = if ($Edge -eq 'start') { @($rows | Select-Object -First 3) } else { @($rows | Select-Object -Last 3) }
        $values = @($pick | ForEach-Object { [double]$_.Value } | Sort-Object)
        if ($values.Count -eq 0) { return $null }
        return $values[[int][Math]::Floor($values.Count / 2)]
    }

    $phaseRows = [System.Collections.Generic.List[object]]::new()
    foreach ($phase in $script:Executed) {
        $unit = if ($phase.ContainsKey('Unit')) { $phase['Unit'] } elseif ($phase.Kind -eq 'Idle') { 'min' } else { 'cycle' }
        $units = if ($phase.Kind -eq 'Idle') { [Math]::Max(1.0, $phase.Seconds / 60.0) } else { [Math]::Max(1, [double]$phase.Rounds) }
        $row = [ordered]@{
            Id       = $phase.Id
            Name     = $phase.Name
            Target   = if ($phase.ContainsKey('To')) { $phase['To'] } else { '' }
            Status   = if ($phase.ContainsKey('Status')) { $phase['Status'] } else { 'OK' }
            Cycles   = if ($phase.ContainsKey('Cycles')) { [int]$phase['Cycles'] } else { 0 }
            Switches = if ($phase.ContainsKey('Switches')) { [int]$phase['Switches'] } else { 0 }
            Unit     = $unit
            Samples  = @($script:Samples | Where-Object { $_.Phase -eq $phase.Id }).Count
        }
        foreach ($metric in @('Event', 'Key', 'Section', 'EtwRegistration', 'Thread', 'File', '__HANDLES__', '__GDI__', '__USER__', '__RAM_MB__', '__WMI_HANDLES__')) {
            $start = Get-MetricValue -PhaseId $phase.Id -Metric $metric -Edge 'start'
            $end = Get-MetricValue -PhaseId $phase.Id -Metric $metric -Edge 'end'
            if ($null -ne $start -and $null -ne $end) {
                $row[$metric] = [Math]::Round($end - $start, 2)
                $row["$metric/unit"] = [Math]::Round(($end - $start) / $units, 3)
            }
            else {
                $row[$metric] = $null
                $row["$metric/unit"] = $null
            }
        }
        $switchCount = [int]$row['Switches']
        if ($switchCount -gt 0 -and $null -ne $row['Event']) {
            $row['Event/switch'] = [Math]::Round(([double]$row['Event']) / $switchCount, 3)
        }
        else {
            $row['Event/switch'] = $null
        }
        $phaseRows.Add([pscustomobject]$row)
    }

    $csvLines = [System.Collections.Generic.List[string]]::new()
    if ($phaseRows.Count -gt 0) {
        $header = ($phaseRows[0].PSObject.Properties.Name | ForEach-Object { '"{0}"' -f $_ }) -join ','
        $csvLines.Add($header)
        foreach ($r in $phaseRows) {
            $cells = foreach ($prop in $r.PSObject.Properties) {
                if ($null -eq $prop.Value) { '' } else { '"{0}"' -f ([string]$prop.Value) }
            }
            $csvLines.Add(($cells -join ','))
        }
    }
    [System.IO.File]::WriteAllLines($script:PhasesCsv, $csvLines, $utf8NoBom)

    # --- 11. VERDICT ---------------------------------------------------------
    $byId = @{}
    foreach ($r in $phaseRows) { $byId[$r.Id] = $r }

    function Get-Rate {
        param([string]$Id)
        if (-not $byId.ContainsKey($Id)) { return 0.0 }
        $v = $byId[$Id].'Event/unit'
        if ($null -eq $v) { return 0.0 }
        return [double]$v
    }

    function Get-Absolute {
        param([string]$Id)
        if (-not $byId.ContainsKey($Id)) { return 0.0 }
        $v = $byId[$Id].Event
        if ($null -eq $v) { return 0.0 }
        return [double]$v
    }

    $invariant = [System.Globalization.CultureInfo]::InvariantCulture
    $idleRate = Get-Rate 'A0'          # Event/min - reference only, different unit from cycles
    $a1Rate = Get-Rate 'A1'            # Event/cycle - H4 candidate, NOT the noise source
    $a1Absolute = Get-Absolute 'A1'
    $h4Positive = ($a1Rate -ge 1.0 -and $a1Absolute -ge 10.0)

    # A1 is a real candidate path. Use an absolute floor, then require other phases
    # to clearly exceed it before attributing the leak to a module.
    $background = [Math]::Max(1.0, $a1Rate)
    $moduleThreshold = [Math]::Round($background * 1.5, 3)
    $minEvents = 10.0

    $positive = @{}
    foreach ($id in @('A2', 'A3', 'A6', 'A7', 'A4', 'A5')) {
        $rate = Get-Rate $id
        $absolute = Get-Absolute $id
        $positive[$id] = ($rate -ge $moduleThreshold -and $absolute -ge $minEvents)
    }

    $isolationRanked = @()
    if ($IsolateTabs) {
        $isolationRanked = @($phaseRows | Where-Object {
            $_.Id -like 'I*' -and $_.Status -eq 'OK' -and $null -ne $_.'Event/switch'
        } | Sort-Object { [double]($_.'Event/switch') } -Descending)
    }

    $probeP1 = $null
    $probeP2 = $null
    $probeP3 = $null
    if ($ProbeSensors) {
        $probeP1 = @($phaseRows | Where-Object { $_.Id -eq 'P1' } | Select-Object -First 1)[0]
        $probeP2 = @($phaseRows | Where-Object { $_.Id -eq 'P2' } | Select-Object -First 1)[0]
        $probeP3 = @($phaseRows | Where-Object { $_.Id -eq 'P3' } | Select-Object -First 1)[0]
    }

    $verdict = ''
    if ($ProbeSensors) {
        $p1Rate = if ($null -ne $probeP1 -and $null -ne $probeP1.'Event/unit') { [double]$probeP1.'Event/unit' } else { 0.0 }
        $p2Rate = if ($null -ne $probeP2 -and $null -ne $probeP2.'Event/unit') { [double]$probeP2.'Event/unit' } else { 0.0 }
        $p3Rate = if ($null -ne $probeP3 -and $null -ne $probeP3.'Event/unit') { [double]$probeP3.'Event/unit' } else { 0.0 }
        $p1Abs = if ($null -ne $probeP1 -and $null -ne $probeP1.Event) { [double]$probeP1.Event } else { 0.0 }
        $p2Abs = if ($null -ne $probeP2 -and $null -ne $probeP2.Event) { [double]$probeP2.Event } else { 0.0 }
        $p3Abs = if ($null -ne $probeP3 -and $null -ne $probeP3.Event) { [double]$probeP3.Event } else { 0.0 }
        # P2 is the generic UIA + view-recreation baseline, not a verdict by itself.
        # The SENSORS-specific leak is the extra Event count that appears only when
        # readings are live and Activate() starts a Refresh before the view is ready.
        $p1High = ($p1Rate -ge 1.0 -and $p1Abs -ge 10.0)
        $deltaRate = $p3Rate - $p2Rate
        $deltaAbs = $p3Abs - $p2Abs
        $deltaHigh = ($deltaRate -ge 1.0 -and $deltaAbs -ge 10.0)
        $p1Text = $p1Rate.ToString('F3', $invariant)
        $p2Text = $p2Rate.ToString('F3', $invariant)
        $p3Text = $p3Rate.ToString('F3', $invariant)
        $deltaText = $deltaRate.ToString('F3', $invariant)
        if (-not $p1High -and -not $deltaHigh) {
            $verdict = "PROBE CLEAN: refresh $p1Text Event/refresh, frozen $p2Text / live $p3Text Event/activation (delta $deltaText). Neither path adds a specific leak."
        }
        elseif ($p1High -and -not $deltaHigh) {
            $verdict = "PROBE: Refresh() path leaks ($p1Text Event/refresh; frozen $p2Text vs live $p3Text Event/activation, delta $deltaText). Fix inside SensorService.Refresh / WmiHardwareService.Invoke."
        }
        elseif (-not $p1High -and $deltaHigh) {
            $verdict = "PROBE: fresh view + Activate() refresh leaks ($p3Text live vs $p2Text frozen = +$deltaText Event/activation). Move the first Refresh out of the pre-Loaded Activate() path; Refresh() on a settled view is clean ($p1Text Event/refresh)."
        }
        else {
            $verdict = "PROBE: both paths leak ($p1Text Event/refresh, delta $deltaText Event/activation from frozen $p2Text to live $p3Text)."
        }
    }
    elseif ($IsolateTabs) {
        if ($isolationRanked.Count -eq 0) {
            $verdict = 'ISOLATION INCONCLUSIVE: no complete pair produced Event/switch data.'
        }
        else {
            $top = $isolationRanked[0]
            $topRate = [double]$top.'Event/switch'
            $secondRate = if ($isolationRanked.Count -gt 1) { [double]$isolationRanked[1].'Event/switch' } else { 0.0 }
            $topText = $topRate.ToString('F3', $invariant)
            $secondText = $secondRate.ToString('F3', $invariant)
            if ($topRate -lt 0.5) {
                $verdict = "ISOLATION CLEAN: worst pair $($top.Name) = $topText Event/switch. H4 not reproduced in isolation."
            }
            elseif ($topRate -ge 1.0 -and $topRate -ge ($secondRate * 1.5)) {
                $verdict = "ISOLATION: $($top.Name) is the clear winner ($topText Event/switch vs $secondText next). Focus on the '$($top.Target)' view and its Loaded/Unloaded + static subscriptions."
            }
            else {
                $verdict = "ISOLATION: all pairs leak similarly (top $($top.Name) $topText, next $secondText Event/switch). Generic tab-content recreation path, not one module."
            }
        }
    }
    elseif ($h4Positive) {
        $winner = $null
        foreach ($id in @('A2', 'A3', 'A6', 'A7', 'A4', 'A5')) {
            if ($positive[$id]) { $winner = $id; break }
        }
        if ($null -ne $winner) {
            $verdict = "H4: tab switching alone leaks ($($a1Rate.ToString('F3', $invariant)) Event/cycle); $winner is even higher and needs separate attention."
        }
        else {
            $verdict = 'H4 CONFIRMED: Event growth appears with tab switching alone -> generic WPF/dispatcher path, not profile logic or SettingsFileWriter.'
        }
    }
    elseif ($positive['A2']) {
        $verdict = 'H1/H2 CONFIRMED: the shared settings path (SettingsFileWriter CTS + cross-thread UiDispatcher.Invoke) leaks per action. TUNING/LEDS/THERMALS are only event providers.'
    }
    elseif ($positive['A4'] -or $positive['A5']) {
        $verdict = 'H3: growth appears only on the hardware/native path (APPLY NOW or PawnIO toggle). Check Key/Section deltas.'
    }
    elseif ($positive['A3'] -and -not $positive['A6'] -and -not $positive['A7']) {
        $verdict = 'TUNING-specific path (profile load / PersistLastTuningProfile), not the shared writer.'
    }
    elseif ($positive['A6'] -or $positive['A7']) {
        $verdict = 'LED/THERMALS profile path, not the shared writer. Inspect that module''s profile apply code.'
    }
    else {
        $verdict = 'INCONCLUSIVE: no phase clearly above the absolute floor. Escalate with !htrace / ETW Microsoft-Windows-Kernel-Handle.'
    }

    $report = [System.Collections.Generic.List[string]]::new()
    $report.Add('# AWR7+ automated handle-leak repro')
    $report.Add('')
    $report.Add('- Started: ' + $script:StartedAt.ToString('yyyy-MM-dd HH:mm:ss'))
    $report.Add("- PID: $script:TargetPid")
    $report.Add("- Mode: Order=$Order, IsolateTabs=$([bool]$IsolateTabs), ProbeSensors=$([bool]$ProbeSensors), Quick=$([bool]$Quick), Rounds=$displayRounds, SnapshotSec=$SnapshotSec, IncludeHardware=$([bool]$IncludeHardware -and -not $IsolateTabs -and -not $ProbeSensors)")
    $report.Add("- Samples: $($script:Samples.Count) rows")
    $report.Add("- UIAutomation warnings: $($script:UiFailures.Count)")
    $report.Add('')
    $report.Add('## Verdict')
    $report.Add('')
    $report.Add("**$verdict**")
    $report.Add('')
    if ($ProbeSensors) {
        $report.Add('Decision rule: P1 is positive at >= 1.0 Event/refresh AND >= 10 absolute Event. The SENSORS-specific activation leak is P3 - P2 (live minus frozen) at >= 1.0 Event/activation AND >= 10 absolute Event; P2 alone is the generic UIA + view-recreation baseline, not a verdict. P1 includes ~1 background timer refresh per 3 s while SENSORS is visible; A0 is the idle reference.')
    }
    elseif ($IsolateTabs) {
        $report.Add('Decision rule: rank pairs by Event/switch (2 switches per cycle). Specific leak when the top pair >= 1.0 Event/switch and >= 1.5 x the runner-up. Generic when all pairs are similar; clean when the top pair < 0.5.')
    }
    else {
        $report.Add("Decision rule: H4 when A1 >= 1.0 Event/cycle AND Event >= 10. Other phases positive when Event/unit >= $moduleThreshold (= 1.5 x max(1.0, A1)) AND Event >= 10. A0 idle = $($idleRate.ToString('F3', $invariant)) Event/min (noise reference only, different unit).")
    }
    $report.Add('')
    $report.Add('## Per-phase deltas')
    $report.Add('')
    if ($phaseRows.Count -gt 0) {
        $cols = @('Id', 'Name', 'Target', 'Status', 'Cycles', 'Switches', 'Unit', 'Samples', 'Event', 'Event/unit', 'Event/switch', 'Key', 'Section', 'EtwRegistration', 'Thread', '__HANDLES__', '__RAM_MB__')
        $report.Add('| ' + ($cols -join ' | ') + ' |')
        $report.Add('|' + (($cols | ForEach-Object { '---' }) -join '|') + '|')
        foreach ($r in $phaseRows) {
            $cells = foreach ($c in $cols) {
                $v = $r.$c
                if ($null -eq $v) { '' } else { [string]$v }
            }
            $report.Add('| ' + ($cells -join ' | ') + ' |')
        }
    }
    else {
        $report.Add('_No phases completed._')
    }
    $report.Add('')
    $report.Add('## Noise band')
    $report.Add('')
    if ($ProbeSensors) {
        $report.Add("- A0 idle Event/min: $($idleRate.ToString('F3', $invariant))")
        $report.Add("- A8 idle Event/min: $((Get-Rate 'A8').ToString('F3', $invariant))")
    }
    elseif ($IsolateTabs) {
        $report.Add("- A0 idle Event/min: $($idleRate.ToString('F3', $invariant))")
        $report.Add("- A8 idle Event/min: $((Get-Rate 'A8').ToString('F3', $invariant))")
    }
    else {
        $report.Add("- A0 idle Event/min: $($idleRate.ToString('F3', $invariant))")
        $report.Add("- A1 tab-only Event/cycle: $($a1Rate.ToString('F3', $invariant))")
        $report.Add("- H4 positive: $h4Positive")
        $report.Add("- Module threshold Event/cycle: $($moduleThreshold.ToString('F3', $invariant))")
    }
    $report.Add('')

    if ($ProbeSensors) {
        $report.Add('## Probe split')
        $report.Add('')
        $report.Add('| Phase | Path | Unit | Status | Cycles | Event | Event/unit | RAM delta |')
        $report.Add('|---|---|---|---:|---:|---:|---:|---:|')
        foreach ($r in @($phaseRows | Where-Object { $_.Id -in @('P1', 'P2', 'P3') })) {
            $rateText = if ($null -eq $r.'Event/unit') { '' } else { ([double]$r.'Event/unit').ToString('F3', $invariant) }
            $path = if ($r.Id -eq 'P1') { 'REFRESH NOW (live)' } elseif ($r.Id -eq 'P2') { 'tab switch (frozen baseline)' } else { 'tab switch (live control)' }
            $report.Add("| $($r.Id) | $path | $($r.Unit) | $($r.Status) | $($r.Cycles) | $($r.Event) | $rateText | $($r.'__RAM_MB__') |")
        }
        $p2Row = @($phaseRows | Where-Object { $_.Id -eq 'P2' } | Select-Object -First 1)[0]
        $p3Row = @($phaseRows | Where-Object { $_.Id -eq 'P3' } | Select-Object -First 1)[0]
        if ($null -ne $p2Row -and $null -ne $p3Row -and $null -ne $p2Row.'Event/unit' -and $null -ne $p3Row.'Event/unit') {
            $deltaEvent = [double]$p3Row.Event - [double]$p2Row.Event
            $deltaRate = ([double]$p3Row.'Event/unit' - [double]$p2Row.'Event/unit').ToString('F3', $invariant)
            $report.Add("| delta | P3 - P2 | activation |  | $($p3Row.Cycles) | $deltaEvent | $deltaRate |  |")
        }
        $report.Add('')
    }

    if ($IsolateTabs) {
        $report.Add('## Isolation ranking')
        $report.Add('')
        if ($isolationRanked.Count -eq 0) {
            $report.Add('_No complete pair._')
        }
        else {
            $report.Add('| Rank | Id | Pair | Event | Switches | Event/switch | RAM delta |')
            $report.Add('|---:|---|---|---:|---:|---:|---:|')
            for ($i = 0; $i -lt $isolationRanked.Count; $i++) {
                $r = $isolationRanked[$i]
                $rateText = if ($null -eq $r.'Event/switch') { '' } else { ([double]$r.'Event/switch').ToString('F3', $invariant) }
                $report.Add("| $($i + 1) | $($r.Id) | $($r.Name) | $($r.Event) | $($r.Switches) | $rateText | $($r.'__RAM_MB__') |")
            }
        }
        $report.Add('')
    }
    $report.Add('## UIAutomation warnings')
    $report.Add('')
    if ($script:UiFailures.Count -eq 0) { $report.Add('_none_') }
    else { foreach ($f in ($script:UiFailures | Select-Object -Unique)) { $report.Add("- $f") } }
    $report.Add('')
    $report.Add('## Files')
    $report.Add('')
    $report.Add("- samples.csv - raw per-type snapshots")
    $report.Add("- phases.csv - machine-readable per-phase deltas")
    $report.Add("- session.log - action trace")
    [System.IO.File]::WriteAllLines($script:ReportPath, $report, $utf8NoBom)

    Write-Host ''
    Write-Host '================ RESULT ================' -ForegroundColor Cyan
    Write-Host $verdict -ForegroundColor Yellow
    Write-Host "Report: $script:ReportPath" -ForegroundColor Cyan
    Write-Host '========================================' -ForegroundColor Cyan
}
