using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.Views;

namespace AWR7Plus.ViewModels
{
    public sealed class MiscViewModel : ObservableObject, IModuleViewModel
    {
        public string Title => "MISC";
        public string Tagline => "CONSOLE / AUTOSTART / SYSTEM DETAILS";

        private readonly ILogService _log;
        private readonly IWmiHardwareService _hw;
        private readonly IAutostartService _autostart;
        private readonly LedControllerService _led;
        private readonly FanCurveEngine _fans;
        private readonly ThermalsViewModel _thermal;
        private readonly IStorageTemperatureService _storage;
        private readonly string _appDirectory;
        private readonly DiagnosticProbeService _probe;
        private string _profilesText = "PROFILES: LED [none]  THERMAL [none]";
        private bool _isActive;
        /// <summary>Set when a subsystem update was deferred because the tab was off screen.</summary>
        private bool _subsystemDirty = true;

        public ObservableCollection<LogEntry> Entries => _log.Entries;

        private bool _autoStartEnabled;
        public bool AutoStartEnabled
        {
            get => _autoStartEnabled;
            private set => SetProperty(ref _autoStartEnabled, value);
        }

        private bool _autoStartBusy;
        /// <summary>True while a Task Scheduler operation is in flight; the toggle greys out.</summary>
        public bool AutoStartBusy
        {
            get => _autoStartBusy;
            private set
            {
                if (SetProperty(ref _autoStartBusy, value))
                    _toggleAutoStartCommand?.NotifyCanExecuteChanged();
            }
        }

        public string AutoStartButtonText => AutoStartEnabled ? "DISABLE AUTOSTART" : "ENABLE AUTOSTART";
        public string AutoStartDetails => _autostart.Details;

        /// <summary>Re-syncs the toggle label from the live Task Scheduler / Run key state.</summary>
        private async Task RefreshAutoStartStateAsync()
        {
            // schtasks.exe never runs on the UI thread; the labels update once it answers.
            try
            {
                await Task.Run(() => _autostart.RefreshAsync());
                AutoStartEnabled = _autostart.IsEnabled;
                OnPropertyChanged(nameof(AutoStartButtonText));
                OnPropertyChanged(nameof(AutoStartDetails));
            }
            catch (Exception ex)
            {
                _log.User($"Autostart state refresh failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Refresh, toggle, refresh - all off the UI thread. The busy flag keeps a second
        /// click from queueing another schtasks spawn while the first is still running.
        /// </summary>
        private async Task ToggleAutoStartAsync()
        {
            if (AutoStartBusy) return;
            AutoStartBusy = true;
            try
            {
                await RefreshAutoStartStateAsync();
                var disable = AutoStartEnabled;
                await Task.Run(() => disable ? _autostart.DisableAsync() : _autostart.EnableAsync());
                await RefreshAutoStartStateAsync();
                AutoStartEnabledChanged?.Invoke(this, AutoStartEnabled);
            }
            catch (Exception ex)
            {
                _log.User($"Autostart operation failed: {ex.Message}");
            }
            finally
            {
                AutoStartBusy = false;
            }
        }

        /// <summary>
        /// True while the MISC tab is the selected module. Rebuild-heavy state changes are
        /// deferred while another tab is on screen and replayed on activation.
        /// </summary>
        public bool IsActive => _isActive;

        /// <summary>Called by MainViewModel when MISC becomes the selected module.</summary>
        public void Activate()
        {
            if (_isActive) return;
            _isActive = true;
            OnPropertyChanged(nameof(IsActive));
            // Rebuild regardless of the dirty flag: the rows may never have been built.
            if (UiActivity.IsVisible) RefreshSubsystemText();
        }

        public void Deactivate()
        {
            if (!_isActive) return;
            _isActive = false;
            OnPropertyChanged(nameof(IsActive));
        }

        /// <summary>Replays a deferred subsystem rebuild when the window returns from the tray.</summary>
        public void RefreshIfActive()
        {
            if (!_isActive || !UiActivity.IsVisible || !_subsystemDirty) return;
            RefreshSubsystemText();
        }

        /// <summary>Raised after enabling/disabling autostart so App can persist settings immediately.</summary>
        public event EventHandler<bool> AutoStartEnabledChanged;
        public string WmiInstance
        {
            get
            {
                var detected = $"Detected: {_hw.SystemModel} / {_hw.BaseBoardProduct}";
                if (!_hw.IsHardwareSupported)
                    return $"ACPI/WMI: READ-ONLY (unsupported hardware)\n{detected}";
                if (_hw.IsAvailable)
                    return $"ACPI/WMI: ONLINE\nInstance: {_hw.InstanceName}\n{detected}";
                return $"ACPI/WMI: OFFLINE\nError: {_hw.LastError}\n{detected}";
            }
        }
        public string TopologyText { get; private set; }
        public string TopologyDetail { get; private set; }
        public string MemoryText { get; private set; }
        public string PathsText =>
            $"config: {Path.Combine(_appDirectory, "config.json")}\n" +
            $"profiles: {Path.Combine(_appDirectory, "profiles")}\n" +
            $"logs: {Path.Combine(_appDirectory, "logs")}\n" +
            $"diagnostics: {Path.Combine(_appDirectory, "logs", "diagnostics")}";

        public ObservableCollection<MiscInfoRow> SubsystemRows { get; } = new ObservableCollection<MiscInfoRow>();
        public ObservableCollection<MiscInfoRow> MemoryRows { get; } = new ObservableCollection<MiscInfoRow>();
        public ObservableCollection<MiscInfoRow> DriveRows { get; } = new ObservableCollection<MiscInfoRow>();
        public ObservableCollection<MiscInfoRow> PathRows { get; } = new ObservableCollection<MiscInfoRow>();

        public string FullLogHint => $"Full hardware log: logs\\awr7plus_{DateTime.Now:yyyyMMdd}.log";

        private string _logStatusText = string.Empty;
        public string LogStatusText
        {
            get => _logStatusText;
            private set => SetProperty(ref _logStatusText, value);
        }

        private bool _autoScroll = true;
        /// <summary>Event-driven console follow mode; no timer or background work is involved.</summary>
        public bool AutoScroll
        {
            get => _autoScroll;
            set => SetProperty(ref _autoScroll, value);
        }

        /// <summary>Clipboard/diagnostics text only: keys are padded here, never in <see cref="MiscInfoRow.Key"/>.</summary>
        public string SubsystemText => FormatSubsystemPlainText();

        private string ThermalMode => !_hw.IsHardwareSupported ? "READ-ONLY (unsupported hardware)"
            : !_hw.IsAvailable ? "MONITOR ONLY"
            : _fans.BiosAuto ? "BIOS AUTO" : "MANUAL PWM ACTIVE";

        /// <summary>Keeps the active LED/thermal profile names visible after removing them from the status bar.</summary>
        public void SetProfiles(string led, string thermal)
        {
            _profilesText = $"PROFILES: LED [{led ?? "none"}]  THERMAL [{thermal ?? "none"}]";
            RefreshSubsystemText();
        }

        public string AboutText =>
            $"{AppInfo.Name} v{AppInfo.FullVersion}\n" +
            $"Author: {AppInfo.Author}\n" +
            $"Target: {AppInfo.HardwareId}\n\n" +
            AppInfo.License;

        private RelayCommand _toggleAutoStartCommand;
        public ICommand ToggleAutoStartCommand { get; private set; }
        public ICommand RefreshInfoCommand { get; }
        public ICommand CopySubsystemCommand { get; }
        public ICommand ClearConsoleCommand { get; }
        public ICommand ClearLogsCommand { get; }
        public ICommand ExportDiagnosticsCommand { get; }

        public MiscViewModel(ILogService log, IWmiHardwareService hw, IAutostartService autostart,
            LedControllerService led, FanCurveEngine fans, ThermalsViewModel thermal,
            IStorageTemperatureService storage, string appDirectory)
        {
            _log = log;
            _hw = hw;
            _autostart = autostart;
            _led = led;
            _fans = fans;
            _thermal = thermal;
            _storage = storage;
            _appDirectory = appDirectory;
            _probe = new DiagnosticProbeService(log);
            AutoStartEnabled = autostart.IsEnabled;

            RebuildPathRows();
            led.StateChanged += (_, _) => UiDispatcher.Invoke(RefreshSubsystemText);
            thermal.EngineModeChanged += (_, _) => UiDispatcher.Invoke(RefreshSubsystemText);

            _toggleAutoStartCommand = new RelayCommand(
                async () => await ToggleAutoStartAsync(),
                () => !AutoStartBusy);
            ToggleAutoStartCommand = _toggleAutoStartCommand;
            RefreshInfoCommand = new RelayCommand(() => RefreshInfo());
            CopySubsystemCommand = new RelayCommand(CopySubsystem);
            ClearConsoleCommand = new RelayCommand(() =>
            {
                _log.ClearConsole();
                LogStatusText = "Console cleared.";
                OnPropertyChanged(nameof(FullLogHint));
            });
            ClearLogsCommand = new RelayCommand(ClearLogs);
            ExportDiagnosticsCommand = new RelayCommand(() => Task.Run(ExportDiagnostics));
            // The AutostartService constructor has already refreshed the schtasks state once;
            // re-querying it here would only add a second synchronous schtasks.exe /Query to
            // startup. The state is already reflected through AutoStartEnabled above.
            RefreshInfo(refreshAutostart: false);
        }

        private void ClearLogs()
        {
            var dialog = new ConfirmDialogWindow(
                "AWR7+ - delete logs",
                "Delete every file in logs (including logs\\sensors and logs\\diagnostics reports)?\n\nThis cannot be undone.");
            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded && owner.IsVisible) dialog.Owner = owner;
            if (dialog.ShowDialog() != true) return;

            _log.ClearLogs();
            LogStatusText = "All files under logs deleted.";
        }

        /// <summary>
        /// Read-only diagnostics export. Never reads ACPI MSDM tables, OEM product keys or
        /// serial numbers; only the already-sanitised register/telemetry strings are written.
        /// </summary>
        private void ExportDiagnostics()
        {
            try
            {
                var report = BuildDiagnosticsReportText();

                var directory = Path.Combine(_appDirectory, "logs", "diagnostics");
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, $"diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                File.WriteAllText(path, report);

                // Self-contained .zip probe bundle: diagnostics.txt + wmi_smbios_probe.txt +
                // DSDT/SSDT AML tables. MSDM / SLIC and serial numbers are excluded.
                var bundlePath = _probe.ExportBundle(_appDirectory, report, _hw.SystemModel);

                UiDispatcher.Invoke(() =>
                {
                    var message = bundlePath == null
                        ? $"Diagnostics written: {path}"
                        : $"Diagnostic bundle written: {bundlePath}";
                    LogStatusText = message;
                    _log.User(message + "  (OEM license keys MSDM/SLIC and serial numbers excluded)");
                });
            }
            catch (Exception ex)
            {
                UiDispatcher.Invoke(() =>
                {
                    LogStatusText = $"Diagnostics failed: {ex.Message}";
                    _log.User($"Diagnostics failed: {ex.Message}");
                });
            }
        }

        /// <summary>
        /// Builds the plain-text diagnostics report body (no file or probe I/O) so the
        /// register-map header, detected-host metadata and fan queries are unit-testable.
        /// </summary>
        internal string BuildDiagnosticsReportText()
        {
            string subsystem = string.Empty;
            string memory = string.Empty;
            // The rows already carry Topology: and BIOS: — never emit a second copy here.
            UiDispatcher.Invoke(() =>
            {
                subsystem = SubsystemText;
                memory = MemoryText;
            });

            var sb = new StringBuilder();
            sb.AppendLine("================================================================");
            sb.AppendLine($" {AppInfo.Name} v{AppInfo.FullVersion} - DIAGNOSTICS REPORT");
            sb.AppendLine($" Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($" Hardware  : {AppInfo.HardwareId}");
            sb.AppendLine($" Detected  : {DetectedHostText}");
            sb.AppendLine($" Author    : {AppInfo.Author}");
            sb.AppendLine("================================================================");
            sb.AppendLine();
            sb.AppendLine("--- WMI TOPOLOGY / REGISTER MAP ---");
            sb.AppendLine(subsystem);
            sb.AppendLine();
            sb.AppendLine("--- FAN / SENSOR STATE (read-only) ---");
            sb.AppendLine($"Control   : {ThermalMode}   Manual active: {_fans.ManualControlActive}");
            sb.AppendLine($"Pump      : {(_fans.PumpStatusRead ? (_fans.PumpRunning ? "ON" : "OFF") : "N/A")}" +
                          " (binary opcode 0x07 / target 0x64; no PWM or RPM channel)");
            var telemetry = _fans.Telemetry;
            foreach (var id in new[] { FanId.Cpu, FanId.Top, FanId.Front })
            {
                var fan = _fans.Get(id);
                telemetry.TryGetValue(id, out var live);
                var name = fan == null ? id.ToString() : fan.Name;
                var custom = fan == null ? string.Empty : fan.CustomName;
                var sensor = fan == null ? "N/A" : ThermalsViewModel.SensorName(fan.Sensor);
                var mode = fan == null ? "N/A" : fan.Mode.ToString();
                // Use the engine's resolved sensor value: MAX / drive sources are virtual and
                // must never be sent to WMI as a raw target id in a diagnostics report.
                var temp = live == null ? -1 : live.TemperatureC;
                // On a non-R7 host the AWCC instance is not usable, so skip the six redundant
                // fan WMI reads instead of logging six expected failures on every export.
                var rpm = _hw.IsHardwareSupported ? _hw.GetFanRpm(id) : uint.MaxValue;
                var duty = _hw.IsHardwareSupported ? _hw.GetFanPwm(id) : uint.MaxValue;
                sb.AppendLine($"{name,-10} sensor={sensor,-14} mode={mode,-6} " +
                              $"name={(string.IsNullOrWhiteSpace(custom) ? "-" : custom),-16} " +
                              $"live={temp:0}C/{(live == null ? -1 : live.Rpm):0}RPM/" +
                              $"{(live == null ? -1 : live.PwmPercent):0}% " +
                              $"src={(temp < 0 ? "N/A" : temp.ToString()):4}C/" +
                              $"{(rpm == uint.MaxValue ? "N/A" : rpm.ToString()),5}RPM/" +
                              $"{(duty == uint.MaxValue ? "N/A" : duty.ToString()),3}%");
            }
            sb.AppendLine();
            sb.AppendLine("--- SMBIOS MEMORY ---");
            sb.AppendLine(memory);
            sb.AppendLine();
            sb.AppendLine("MSDM / OEM product key data intentionally excluded.");
            sb.AppendLine("No firmware key table, serial number or licensing data is queried.");
            sb.AppendLine();
            return sb.ToString();
        }

        /// <summary>Pads keys to one column for readable plain-text copy/export only.</summary>
        private string FormatSubsystemPlainText()
        {
            if (SubsystemRows.Count == 0) return string.Empty;
            var keyWidth = SubsystemRows.Max(r => (r.Key ?? string.Empty).Length);
            return string.Join(Environment.NewLine,
                SubsystemRows.Select(r => $"{(r.Key ?? string.Empty).PadRight(keyWidth)} {r.Value}".TrimEnd()));
        }

        /// <summary>Copies every subsystem key/value pair as clean plain text and logs the action.</summary>
        private void CopySubsystem()
        {
            var text = SubsystemText;
            try
            {
                Clipboard.SetText(text);
                LogStatusText = "Hardware subsystem details copied to clipboard.";
                _log.User("Hardware subsystem details copied to clipboard.");
            }
            catch (Exception ex)
            {
                LogStatusText = $"Clipboard copy failed: {ex.Message}";
                _log.Warn($"Subsystem clipboard copy failed: {ex.Message}");
            }
        }

        private void RefreshInfo(bool refreshAutostart = true)
        {
            var topology = _hw.IsAvailable ? _hw.GetTopology() : uint.MaxValue;
            TopologyText = topology == uint.MaxValue ? "0xFFFFFFFF (unavailable)" : $"0x{topology:X6}";
            TopologyDetail = topology == uint.MaxValue ? TopologyText : $"{TopologyText} ({DescribeTopology(topology)})";
            RebuildMemoryRows();
            RebuildDriveRows();
            RefreshSubsystemText();
            OnPropertyChanged(nameof(TopologyText));
            OnPropertyChanged(nameof(TopologyDetail));
            OnPropertyChanged(nameof(MemoryText));
            OnPropertyChanged(nameof(WmiInstance));
            // The scheduled task or HKLM Run value can be changed from outside AWR7+.
            // Startup passes false: the AutostartService constructor already did this query.
            if (refreshAutostart) _ = RefreshAutoStartStateAsync();
        }

        private static string DescribeTopology(uint topology)
        {
            var pump = (topology >> 16) & 0xFF;
            var sensors = (topology >> 8) & 0xFF;
            var fans = topology & 0xFF;
            return "GetThermalInfo2 OpCode 0x02 — " +
                   $"AIO Pump supported [0x{pump:X2}], " +
                   $"{sensors} Thermal Sensors [0x{sensors:X2}], " +
                   $"{fans} Fan Channels [0x{fans:X2}]";
        }

        // Fixed 18-line layout: only the values (and the one availability-dependent key) ever
        // change, so the rows are built once and updated in place, in this order forever.
        private static string SubsystemInstanceKey(bool wmiAvailable)
            => wmiAvailable ? "Instance:" : "Error:";

        /// <summary>Actual host model / board, with a plain Unknown fallback for WMI gaps.</summary>
        private string DetectedHostText
            => $"{UnknownIfBlank(_hw.SystemModel)} / {UnknownIfBlank(_hw.BaseBoardProduct)}";

        private static string UnknownIfBlank(string value)
            => string.IsNullOrWhiteSpace(value) ? "Unknown" : value;

        private (string[] Keys, string[] Values) BuildSubsystemRows()
        {
            var available = _hw.IsAvailable;
            var supported = _hw.IsHardwareSupported;
            // On a non-R7 host the Super I/O, I2C and CMOS rows still describe the Aurora R7
            // target reference map; mark them so copied/exported reports cannot be misread.
            var referenceSuffix = supported ? string.Empty : " [R7 target reference]";
            return (
                new[]
                {
                    "ACPI/WMI:", "Device:", SubsystemInstanceKey(available), "GUID:", "Transport:",
                    "LED ctrl:", "LED ver.:", "LED CFG:", "THERMAL:", "Fans:", "Sensors:",
                    "Forbidden:", "Super I/O:", "I2C LED:", "CMOS Map:", "Topology:", "PROFILES:", "BIOS:"
                },
                new[]
                {
                    $"{AppInfo.WmiNamespace} -> {AppInfo.WmiClass}",
                    supported ? AppInfo.HardwareId : $"{DetectedHostText} (target: {AppInfo.HardwareId})",
                    available ? _hw.InstanceName : _hw.LastError,
                    "{A70591CE-A997-11DA-B012-B622A1EF5492}",
                    "native wmiacpi.sys - no third-party kernel driver",
                    AppInfo.LedController,
                    "no firmware readback opcode - protocol version WMAX/I2C 0x60-0x61 (vendor RGB compatible)",
                    $"{_led.Zones.Count} zones / master step {_led.GlobalBrightnessStep} / gamma {(_led.GammaEnabled ? "2.2" : "off")}",
                    $"{ThermalMode} / 3 channels",
                    "CPU_FAN (0x32) | TOP_FAN (0x36) | FRONT_FAN (0x3A)",
                    "0x01 (CPU/Amb1) | 0x03 (Amb2) | 0x06 (GPU/System)",
                    "GetThermalInfo2 OpCodes 0x08/0x09 (Hardware RPM ceilings — throws WMI error); OC CMOS methods 0x0E/0x0F (Clear/Set OC flags)",
                    "Nuvoton NCT679x (SIO1 / PNP0C02, Indexed I/O 0x0A05 / 0x0A06, Mode Regs 0x80–0x82, PWM Regs 0x36–0x38)" + referenceSuffix,
                    "Intel Serial I/O I2C1 (MMIO 0xF00A9000, Slave 0x60 / 0x61, Brightness Reg 0x0412)" + referenceSuffix,
                    "Extended CMOS Ports 0x72 / 0x73 (Zones: 0x85–0x8D, Brightness: 0x9F / 0x8E, Wake Restore: GPE _L0B)" + referenceSuffix,
                    TopologyDetail ?? TopologyText ?? "0xFFFFFFFF (unavailable)",
                    _profilesText,
                    _hw.GetBiosVersion()
                });
        }

        /// <summary>
        /// Rebuilds the subsystem card. The rows are created once; afterwards only the cells
        /// that actually changed are updated in place, and while the MISC tab (or the window)
        /// is off screen the work is deferred until the tab is activated again.
        /// </summary>
        private void RebuildSubsystemRows()
        {
            var (keys, values) = BuildSubsystemRows();

            // First build: create the fixed row set once, exactly like the old Clear+Add path.
            if (SubsystemRows.Count == 0)
            {
                for (var i = 0; i < keys.Length; i++)
                    SubsystemRows.Add(new MiscInfoRow(keys[i], values[i]));
                _subsystemDirty = false;
                return;
            }

            // Off-screen rebuilds are deferred; Activate()/RefreshIfActive() replay them.
            if (!UiActivity.IsVisible || !_isActive)
            {
                _subsystemDirty = true;
                return;
            }

            for (var i = 0; i < keys.Length && i < SubsystemRows.Count; i++)
            {
                SubsystemRows[i].SetKey(keys[i]);
                SubsystemRows[i].SetValue(values[i]);
            }
            _subsystemDirty = false;
        }

        /// <summary>Rebuild + single SubsystemText notification for event-driven callers.</summary>
        private void RefreshSubsystemText()
        {
            RebuildSubsystemRows();
            OnPropertyChanged(nameof(SubsystemText));
        }

        private void RebuildMemoryRows()
        {
            MemoryRows.Clear();
            var modules = _hw.GetMemoryModules();
            if (modules.Count == 0)
            {
                AddRow(MemoryRows, "SMBIOS:", "No physical memory modules reported.");
                MemoryText = "SMBIOS: No physical memory modules reported.";
                return;
            }

            foreach (var module in modules)
            {
                AddRow(MemoryRows, module.Locator,
                    $"{module.CapacityGb.ToString("0.0", CultureInfo.InvariantCulture)} GB  " +
                    $"{module.SpeedText}  {module.VoltageText}  {module.PartNumber}");
            }
            MemoryText = string.Join("\n", MemoryRows.Select(r => $"{r.Key,-8} {r.Value}"));
        }

        /// <summary>Full physical-drive inventory, including devices that do not expose a
        /// temperature IOCTL and are therefore filtered out of the SENSORS temperature table.</summary>
        private void RebuildDriveRows()
        {
            DriveRows.Clear();
            var drives = _storage?.DetectedDrives ?? Array.Empty<string>();
            if (drives.Count == 0)
            {
                AddRow(DriveRows, "Drives:", "No physical drives reported.");
                return;
            }
            for (var i = 0; i < drives.Count; i++)
                AddRow(DriveRows, $"Drive {i}:", drives[i]);
        }

        private void RebuildPathRows()
        {
            PathRows.Clear();
            AddRow(PathRows, "config:", System.IO.Path.Combine(_appDirectory, "config.json"));
            AddRow(PathRows, "profiles:", System.IO.Path.Combine(_appDirectory, "profiles"));
            AddRow(PathRows, "logs:", Path.Combine(_appDirectory, "logs"));
            AddRow(PathRows, "diagnostics:", Path.Combine(_appDirectory, "logs", "diagnostics"));
        }

        private static void AddRow(ObservableCollection<MiscInfoRow> rows, string key, string value)
            => rows.Add(new MiscInfoRow(key, value));
    }
}
