using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using AWR7Plus.Views;

namespace AWR7Plus
{
    public partial class App : Application
    {
        public MainWindow MainView { get; private set; }

        private readonly string _appDirectory = AppContext.BaseDirectory;
        private AppSettings _settings;
        private LogService _log;
        private WmiHardwareService _hardware;
        private GpuTemperatureService _gpuTemp;
        private PawnIoOcService _pawnIo;
        private LedControllerService _led;
        private FanCurveEngine _fans;
        // Cached once after the tray exists; reused by every fan-poll notification.
        private Action _updateTrayTelemetry;
        private SensorService _sensors;
        private StorageTemperatureService _storage;
        private ThermalAlertService _thermalAlert;
        private ThermalLuminanceService _thermalLuminance;
        private AutostartService _autostart;
        private TrayService _tray;
        private MainViewModel _mainVm;
        private LedViewModel _ledVm;
        private ThermalsViewModel _thermalVm;
        private TuningViewModel _tuningVm;
        private SensorsViewModel _sensorsVm;
        private MiscViewModel _miscVm;
        private ProfileStore _ledProfiles;
        private ProfileStore _thermalProfiles;
        private ProfileStore _tuningProfiles;
        // Boot-loop guard for the opt-in startup tuning apply (profiles\tuning\.startup-apply.state).
        private TuningStartupGuard _tuningStartupGuard;
        private DispatcherTimer _tuningStartupGuardTimer;
        private EventHandler _tuningStartupGuardTick;
        private DateTime _tuningStartupGuardStartedUtc;
        // Coalescing background writer: every settings mutation on the UI thread only
        // schedules a write; the file I/O runs off the dispatcher behind a debounce window.
        private SettingsFileWriter _settingsWriter;
        private bool _exiting;
        private bool _startInTray;

        // ---- Event handler slots (K-25) ------------------------------------------------------
        // Every subscription made by StartupCore keeps its delegate in one of these fields. Only
        // the very same delegate can be removed from an event again, so an anonymous lambda could
        // never be unsubscribed: DetachEvents() relies on these slots to take each handler off
        // during shutdown, before the publisher is disposed. Named handler methods: see the
        // "Event handlers" section further down.
        private DispatcherUnhandledExceptionEventHandler _dispatcherUnhandledException;
        private SessionEndingCancelEventHandler _sessionEnding;
        private EventHandler<ColorAcceptedEventArgs> _colorAccepted;
        private EventHandler _sensorsColumnWidthsChanged;
        private EventHandler<bool> _miscAutoStartEnabledChanged;
        private EventHandler _trayOpenRequested;
        private EventHandler _trayExitRequested;
        private EventHandler _thermalEngineModeChanged;
        private EventHandler _fansPollingUpdated;
        private EventHandler _thermalAlertStateChanged;
        private EventHandler _ledStateChanged;
        private EventHandler<string> _ledActiveProfileChanged;
        private EventHandler<string> _thermalActiveProfileChanged;
        private EventHandler<FanId> _thermalFanNameChanged;
        private EventHandler<FanId> _thermalFanNameAccepted;
        private EventHandler<string> _mainStartupTabChanged;
        private EventHandler<byte> _ledTrayBrightnessChanged;
        private EventHandler _mainMinimizeRequested;
        private EventHandler _mainCloseRequested;
        private CancelEventHandler _mainViewClosing;
        private EventHandler<string> _ledChangesAccepted;
        private EventHandler _ledGammaSettingChanged;
        private EventHandler _ledThermalLuminanceSettingChanged;
        private EventHandler<string> _thermalChangesAccepted;
        private EventHandler _thermalAlertSettingsChanged;
        private EventHandler _thermalCpuSmartSettingsChanged;
        private EventHandler _tuningSettingsChanged;

        protected override void OnStartup(StartupEventArgs e)
        {
            // Startup failures must never be silent, and background-thread faults must never
            // kill the fan engine without a trace in logs\ or the Windows Event Log.
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            try
            {
                base.OnStartup(e);
                StartupCore(e);
            }
            catch (Exception ex)
            {
                HandleFatalStartupException(ex);
            }
        }

        /// <summary>
        /// Logs the fatal exception through every available sink (in-memory console, the
        /// hardware log file and logs\startup_crash.txt) before shutting down, so a startup
        /// crash can always be diagnosed from disk even when the UI never appeared.
        /// </summary>
        private void HandleFatalStartupException(Exception ex)
        {
            try { _log?.Error($"Startup failed: {ex}"); }
            catch { /* the log service itself may be the failure point */ }
            try { WriteStartupCrashFile(ex, "startup"); }
            catch { /* never let diagnostics crash the crash handler */ }
            try { _log?.Flush(); }
            catch { /* ignored */ }
            try { Shutdown(-1); }
            catch { Environment.Exit(-1); }
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception ?? new InvalidOperationException(
                $"Unhandled non-UI exception object: {e.ExceptionObject}");
            try { _log?.Error($"Unhandled exception on a background thread: {ex}"); }
            catch { /* ignored */ }
            try { WriteStartupCrashFile(ex, e.IsTerminating ? "unhandled (terminating)" : "unhandled"); }
            catch { /* ignored */ }
            try { _log?.Flush(); }
            catch { /* ignored */ }
        }

        /// <summary>A dead poll task must never terminate the fan engine.</summary>
        private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            try
            {
                _log?.Error($"Unobserved task exception (observed and ignored): {e.Exception}");
                e.SetObserved();
            }
            catch { /* ignored */ }
        }

        private void WriteStartupCrashFile(Exception ex, string reason)
        {
            var path = Path.Combine(_appDirectory, "logs", "startup_crash.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var content =
                $"AWR7+ v{AppInfo.FullVersion} ({AppInfo.VersionLevel}) - {reason} @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n" +
                $"App directory: {_appDirectory}\r\n" +
                $"OS: {Environment.OSVersion}; 64-bit process: {Environment.Is64BitProcess}\r\n\r\n" +
                $"{ex}\r\n\r\n";
            File.AppendAllText(path, content);
        }

        private void StartupCore(StartupEventArgs e)
        {
            // OnStartup has already called the base implementation; a second base call here
            // would re-run the startup pipeline twice.
            _startInTray = e.Args.Any(arg =>
                string.Equals(arg, AutostartService.TrayArgument, StringComparison.OrdinalIgnoreCase));

            Directory.CreateDirectory(Path.Combine(_appDirectory, "profiles", "leds"));
            Directory.CreateDirectory(Path.Combine(_appDirectory, "profiles", "thermals"));
            Directory.CreateDirectory(Path.Combine(_appDirectory, "logs", "sensors"));

            _settings = AppSettings.Load(Path.Combine(_appDirectory, "config.json"));
            _settings.EnsureSensorColumnDefaults();
            _log = new LogService(_appDirectory);
            // Single background writer for config.json. Serialization happens on the UI
            // thread (consistent snapshot); only the file write runs on the thread pool.
            // The 400 ms debounce matches the former column-width timer's interval.
            _settingsWriter = new SettingsFileWriter(
                Path.Combine(_appDirectory, "config.json"),
                () => _settings.ToJson(),
                AppSettings.WriteJsonFile,
                _log);
            // Every subscription stores its delegate in a field (K-25) so DetachEvents() can
            // remove exactly that delegate again during shutdown.
            DispatcherUnhandledException += (_dispatcherUnhandledException = OnDispatcherUnhandledException);
            // Windows logoff / shutdown gives no safe place for a modal prompt: restore BIOS
            // Auto and leave immediately instead of blocking the session teardown on a dialog.
            SessionEnding += (_sessionEnding = OnSessionEnding);

            _hardware = new WmiHardwareService(_log, _settings.LogHardwareCalls);
            _hardware.Initialize();

            // Real GPU core temperature through the vendor's user-mode driver API
            // (NVML, NVAPI, AMD ADL). Loaded dynamically and entirely optional: every read
            // fails silently to "--". The service itself logs the single diagnostic line.
            _gpuTemp = new GpuTemperatureService(_log);
            // Warm the probe now so the backend line lands in the startup log (NVML is scalar-
            // only and preferred; NVAPI keeps the NVAPI_THERMAL_TARGET_ALL selector 15).
            _ = _gpuTemp.IsAvailable;

            // Optional PawnIO kernel-driver bridge for the experimental TUNING backend. Purely
            // a soft dependency: it loads PawnIOLib.dll and the signed IntelMSR module lazily,
            // and every read degrades to "--" when the driver is absent. No kernel driver is
            // shipped with AWR7+; the user installs the official PawnIO package themselves.
            _pawnIo = new PawnIoOcService(_log);
            
            // The master switch is persisted in config.json (written whenever PAWNIO OC is toggled)
            // and applied before the fan engine starts, so an enabled backend also feeds the CPU die
            // telemetry the fan curves use - not just the TUNING tab.
            _pawnIo.SetEnabled(_settings.PawnIoEnabled);
            if (_settings.PawnIoEnabled)
            {
                _ = _pawnIo.IsReady; // warm probe when enabled
            }
            else
            {
                _log.Info("PawnIO support OFF (opt-in): no device opened, no module loaded.");
            }

            _led = new LedControllerService(_hardware, _log);
            _led.Initialize(_settings);

            _storage = new StorageTemperatureService();
            _fans = new FanCurveEngine(_hardware, _log, _settings.Fans, _storage, _gpuTemp, null, _pawnIo)
            {
                PollIntervalMs = Math.Clamp(_settings.PollingIntervalMs, 2000, 10000)
            };
            // CPU: Smart Zone observer tuning comes from config.json; the engine's Balanced
            // preset only stays active for a pristine config.
            _fans.SetCpuSmartTuning(_settings.GetCpuSmartTuning());
            _thermalAlert = new ThermalAlertService(_led, _fans, _storage, _settings, _log);
            // Reactive brightness reuses the fan poll; it owns no timer and opens no WMI session.
            _thermalLuminance = new ThermalLuminanceService(_led, _fans, _thermalAlert, _log, _settings);
            _ledProfiles = new ProfileStore(_appDirectory, "leds");
            _thermalProfiles = new ProfileStore(_appDirectory, "thermals");
            _tuningProfiles = new ProfileStore(_appDirectory, "tuning");
            _tuningStartupGuard = new TuningStartupGuard(_tuningProfiles.ModuleDirectory);
            _sensors = new SensorService(_hardware, _log, _appDirectory, _fans.Fans, _settings.SensorNames,
                _storage, _fans, _gpuTemp, _pawnIo);
            _autostart = new AutostartService(
                Environment.ProcessPath ?? Path.Combine(_appDirectory, "AWR7Plus.exe"),
                _log);

            _ledVm = new LedViewModel(_led, _ledProfiles, _log, _settings);
            // Both the tab picker and the tray picker raise this only after OK: history is shared.
            ColorDialogs.ColorAccepted += (_colorAccepted = OnColorAccepted);
            _thermalVm = new ThermalsViewModel(_fans, _thermalProfiles, _log, _storage, _thermalAlert, _settings);
            // TUNING (optional PawnIO overclocking): always enabled, cards disabled until the
            // driver + IntelMSR module are ready. Never applies saved OC values on startup
            // unless the user opted in via ApplyTuningProfileOnStartup.
            _tuningVm = new TuningViewModel(_pawnIo, _tuningProfiles, _log, _settings, _appDirectory);
            _sensorsVm = new SensorsViewModel(_sensors, _log, _settings.SensorColumnWidths);
            // Read-only safety lock: on unsupported hardware the LEDS / THERMALS tabs and the
            // tray write actions are disabled, and every hardware write is a no-op.
            _ledVm.SetWriteLock(!_hardware.IsHardwareSupported);
            _thermalVm.SetWriteLock(!_hardware.IsHardwareSupported);
            // Column widths are already written into the shared settings dictionary by the
            // view model when this event fires, so a plain schedule is enough: bursts of
            // width changes collapse into one debounced background write.
            _sensorsVm.ColumnWidthsChanged += (_sensorsColumnWidthsChanged = OnSensorsColumnWidthsChanged);
            _miscVm = new MiscViewModel(_log, _hardware, _autostart, _led, _fans, _thermalVm, _storage, _appDirectory);
            _miscVm.AutoStartEnabledChanged += (_miscAutoStartEnabledChanged = OnMiscAutoStartEnabledChanged);

            _mainVm = new MainViewModel(_hardware, _fans, _led, _ledVm, _thermalVm, _tuningVm, _sensorsVm, _miscVm, _settings);
            RestoreLastProfiles();
            _miscVm.SetProfiles(_mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile);
            ThemeService.Apply(_led.GetDisplayColor(LedZone.AlienHead), !_led.IsZoneEnabled(LedZone.AlienHead));

            _tray = new TrayService(_led.GetDisplayColor(LedZone.AlienHead), _led.GlobalBrightnessStep,
                _mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile,
                _ledVm.Profiles.Where(p => !LedViewModel.IsBuiltInProfile(p)),
                _thermalVm.Profiles, () => _thermalVm.BiosAutoActive,
                () =>
                {
                    // CPU slot: the fan channel actually assigned to the CPU-zone sensor
                    // (fallback CPU_FAN). GPU slot: the channel assigned to the GPU core or
                    // GPU-zone sensor (fallback FRONT_FAN).
                    var cpuFan = FanId.Cpu;
                    var gpuFan = FanId.Front;
                    foreach (var fan in _fans.Fans)
                    {
                        // The CPU slot tracks the channel actually driving the CPU reading: the
                        // real CPU die (PawnIO DTS, package or hottest core), the physical
                        // thermistor or the CPU: Smart Zone estimate built on it.
                        if (fan.Sensor == SensorId.CpuCore || fan.Sensor == SensorId.CpuCoreMax ||
                            fan.Sensor == SensorId.CpuAmbient1 ||
                            fan.Sensor == SensorId.CpuSmart) cpuFan = fan.Id;
                        else if (fan.Sensor == SensorId.GpuCore || fan.Sensor == SensorId.GpuSystem)
                            gpuFan = fan.Id;
                    }
                    // CPU line: prefer the real CPU package die (PawnIO DTS) when available,
                    // falling back to the motherboard CPU-zone thermistor when PawnIO is off.
                    var cpuTemp = -1;
                    if (!_fans.TryGetLiveCpuCoreTemperature(out cpuTemp))
                        _fans.TryGetLiveSensorTemperature(SensorId.CpuAmbient1, out cpuTemp);
                    _fans.TryGetLiveGpuCoreTemperature(out var gpuCore);
                    _fans.TryGetLiveFanTelemetry(cpuFan, out _, out _, out var cpuDuty);
                    _fans.TryGetLiveFanTelemetry(gpuFan, out _, out _, out var gpuDuty);
                    return (cpuTemp, cpuDuty, gpuCore, gpuDuty);
                },
                writeLocked: !_hardware.IsHardwareSupported);
            // "custom" is a live-state label with no JSON file; it must not appear in the tray.
            _tray.LedProfileNames = () => _ledVm.Profiles
                .Where(p => !LedViewModel.IsBuiltInProfile(p) &&
                            !string.Equals(p, "custom", StringComparison.OrdinalIgnoreCase)).ToList();
            _tray.ThermalProfileNames = () => _thermalVm.Profiles.ToList();
            _tray.OpenRequested += (_trayOpenRequested = OnTrayOpenRequested);
            _tray.ExitRequested += (_trayExitRequested = OnTrayExitRequested);
            // The tray callbacks below are plain delegate properties, not events: DetachEvents()
            // drops them by setting them back to null.
            _tray.GlobalColorChanged = OnTrayGlobalColorChanged;
            _tray.GlobalBrightnessChanged = OnTrayGlobalBrightnessChanged;
            _tray.LedProfileSelected = OnTrayLedProfileSelected;
            _tray.ThermalProfileSelected = OnTrayThermalProfileSelected;
            _tray.BiosAutoSelected = OnTrayBiosAutoSelected;
            // Rebuild the tray menu on every mode change, including the main-window button, so
            // the MANUAL/BIOS AUTO check marks and locked profile items follow the view model.
            _thermalVm.EngineModeChanged += (_thermalEngineModeChanged = OnThermalEngineModeChanged);

            // One existing fan poll drives both reactive lighting and tray telemetry, including
            // while the window is hidden. Neither subscriber starts a thread or queries WMI.
            // The tray action is cached once: the poll event fires on every single tick and a
            // fresh closure per tick would be pure allocation churn.
            _updateTrayTelemetry = () => _tray?.UpdateTelemetry();
            _fans.PollingUpdated += (_fansPollingUpdated = OnFansPollingUpdated);
            _thermalAlert.AlertStateChanged += (_thermalAlertStateChanged = OnThermalAlertStateChanged);

            _led.StateChanged += (_ledStateChanged = OnLedStateChanged);
            _ledVm.ActiveProfileChanged += (_ledActiveProfileChanged = OnLedActiveProfileChanged);
            _thermalVm.ActiveProfileChanged += (_thermalActiveProfileChanged = OnThermalActiveProfileChanged);
            _thermalVm.FanNameChanged += (_thermalFanNameChanged = OnThermalFanNameChanged);
            // Fan names persist when their ACCEPT is confirmed (the HEAD startup tab saves immediately).
            _thermalVm.FanNameAccepted += (_thermalFanNameAccepted = OnThermalFanNameAccepted);
            _mainVm.StartupTabChanged += (_mainStartupTabChanged = OnMainStartupTabChanged);
            _ledVm.TrayBrightnessChanged += (_ledTrayBrightnessChanged = OnLedTrayBrightnessChanged);

            _mainVm.MinimizeRequested += (_mainMinimizeRequested = OnMainMinimizeRequested);
            _mainVm.CloseRequested += (_mainCloseRequested = OnMainCloseRequested);

            MainView = new MainWindow(_mainVm);
            MainWindow = MainView;
            RestoreWindowPlacement();
            if (_startInTray) UiActivity.SetVisible(false);
            MainView.Closing += (_mainViewClosing = OnMainViewClosing);

            _led.ApplyAll(true);
            if (_hardware.IsAvailable && _hardware.IsHardwareSupported) _fans.Start();
            else if (!_hardware.IsHardwareSupported)
                _log.Warn("Running in read-only diagnostic mode: unsupported hardware - write controls locked.");
            else
                _log.Warn("Running in monitor-only mode: firmware WMI interface unavailable.");
            // Start() has already seeded the physical sensor cache and pump state synchronously,
            // so the tray tooltip is live at once - including --tray launches with no window.
            _tray?.UpdateTelemetry();
            _thermalAlert.Start();
            _thermalLuminance?.Refresh();

            // Snapshot only after startup profile restore and the initial hardware refresh.
            _ledVm.ResetBaseline(_mainVm.ActiveLedProfile);
            _thermalVm.ResetBaseline(_mainVm.ActiveThermalProfile);
            _thermalVm.RefreshConfig(); // sync the MANUAL / BIOS AUTO header after startup mode selection
            _ledVm.ChangesAccepted += (_ledChangesAccepted = OnLedChangesAccepted);
            _ledVm.GammaSettingChanged += (_ledGammaSettingChanged = OnLedGammaSettingChanged);
            _ledVm.ThermalLuminanceSettingChanged += (_ledThermalLuminanceSettingChanged = OnLedThermalLuminanceSettingChanged);
            _thermalVm.ChangesAccepted += (_thermalChangesAccepted = OnThermalChangesAccepted);
            _thermalVm.AlertSettingsChanged += (_thermalAlertSettingsChanged = OnThermalAlertSettingsChanged);
            // CPU: Smart Zone tuning saves immediately (like TEMP ALERT): it is a global observer
            // setting, never part of ACCEPT/DISCARD and never locked by BIOS AUTO.
            _thermalVm.CpuSmartSettingsChanged += (_thermalCpuSmartSettingsChanged = OnThermalCpuSmartSettingsChanged);
            // TUNING startup opt-in saves immediately too; applying a saved profile is deferred.
            _tuningVm.SettingsChanged += (_tuningSettingsChanged = OnTuningSettingsChanged);

            _mainVm.RefreshStatus();

            if (_startInTray)
                _log.Info("Started minimized to tray (autostart --tray flag).");
            else
            {
                MainView.Show();
                _log.Info("Window shown (normal launch).");
            }

            _log.Info($"Ready. Profiles: profiles\\leds, profiles\\thermals, profiles\\tuning. Reports: logs\\sensors.");

            // Optional, opt-in only: re-apply the last saved TUNING profile after the window is
            // up. Never runs by default, so an unstable undervolt cannot cause a boot loop.
            ApplyTuningProfileOnStartupIfRequested();
        }

        /// <summary>
        /// Applies the saved TUNING profile on startup ONLY when the user explicitly checked
        /// "Apply active tuning profile on startup", a profile is recorded, the profile consents to
        /// PawnIO (AutoEnablePawnIo) and the optional driver is installed. Every skip is logged; when
        /// the opt-in is on it is also shown in the TUNING status strip.
        /// </summary>
        private void ApplyTuningProfileOnStartupIfRequested()
        {
            try
            {
                if (_tuningVm == null || _pawnIo == null) return;

                var name = (_settings.LastTuningProfile ?? string.Empty).Trim();
                TuningProfile profile = null;
                if (!string.IsNullOrWhiteSpace(name))
                    profile = _tuningProfiles.Load<TuningProfile>(name);

                var decision = TuningStartupPolicy.Decide(
                    _settings.ApplyTuningProfileOnStartup,
                    name,
                    profile != null,
                    profile != null && profile.AutoEnablePawnIo,
                    _pawnIo.IsEnabled,
                    _pawnIo.IsReady,
                    _pawnIo.IsDriverPresent);

                if (!decision.ShouldApply)
                {
                    if (_settings.ApplyTuningProfileOnStartup)
                    {
                        _log.Warn(decision.Reason);
                        _tuningVm.ReportStartupApplySkipped(decision.Reason);
                    }
                    else
                    {
                        _log.Info(decision.Reason);
                    }
                    return;
                }

                // The policy only returns a non-Skip action for an existing profile.
                if (profile == null) return;

                // A profile that already took the machine down during a previous startup is not
                // replayed again: the opt-in is switched off and the user is told why.
                if (_tuningStartupGuard != null && _tuningStartupGuard.LimitReached)
                {
                    // Through the view-model so the checkbox, the status strip and config.json agree.
                    _tuningVm.ApplyTuningProfileOnStartup = false;
                    var reason = $"Startup tuning profile apply disabled for safety: profile \"{name}\" did not survive {TuningStartupGuard.MaxAttempts} startup attempts. Re-enable the option in TUNING after fixing the profile values.";
                    _log.Warn(reason);
                    _tuningVm.ReportStartupApplySkipped(reason);
                    return;
                }

                if (decision.Action == TuningStartupAction.EnablePawnIoThenApply)
                {
                    _pawnIo.SetEnabled(true);
                    _settings.PawnIoEnabled = true;
                    SaveSettingsOnly();
                    _tuningVm.UpdatePawnIoUiState();
                    if (!_pawnIo.IsReady)
                    {
                        var reason = $"Startup tuning profile apply skipped: PawnIO did not become ready for profile \"{name}\".";
                        _log.Warn(reason);
                        _tuningVm.ReportStartupApplySkipped(reason);
                        return;
                    }
                    _log.User(decision.Reason);
                }

                _tuningStartupGuard?.RegisterAttempt();
                TuningProfile.Normalize(profile);
                _tuningVm.LoadTuningProfileForStartup(profile);
                StartTuningStartupGuardTimer();
                _log.User($"Startup: applied tuning profile {profile.Name} (opt-in).");
            }
            catch (Exception ex)
            {
                var reason = $"Startup tuning profile apply skipped: {ex.Message}";
                _log.Warn(reason);
                _tuningVm?.ReportStartupApplySkipped(reason);
            }
        }

        /// <summary>
        /// Clears the boot-loop marker once the machine survived <see cref="TuningStartupGuard.HealthyAfter"/>
        /// after the startup apply. A crash before that (BSOD, hard reset) leaves the marker for the
        /// next launch, which is exactly what the guard counts.
        /// </summary>
        private void StartTuningStartupGuardTimer()
        {
            if (_tuningStartupGuard == null) return;

            _tuningStartupGuardTimer?.Stop();
            _tuningStartupGuardStartedUtc = DateTime.UtcNow;
            _tuningStartupGuardTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(15)
            };
            _tuningStartupGuardTimer.Tick += (_tuningStartupGuardTick = OnTuningStartupGuardTick);
            _tuningStartupGuardTimer.Start();
        }

        /// <summary>
        /// Fires every 15 s while a startup apply is inside its proof window; once the machine
        /// survived <see cref="TuningStartupGuard.HealthyAfter"/> the marker is cleared and the
        /// timer stops. A named method with a stored delegate (K-25) so DetachEvents can remove it.
        /// </summary>
        private void OnTuningStartupGuardTick(object sender, EventArgs e)
        {
            if (_tuningStartupGuard == null) return;
            if (DateTime.UtcNow - _tuningStartupGuardStartedUtc < TuningStartupGuard.HealthyAfter) return;

            _tuningStartupGuardTimer?.Stop();
            _tuningStartupGuard.MarkHealthy();
            _log?.Info("Startup tuning profile survived 90 s: boot-loop guard marker cleared.");
        }

        // ---- Event handlers (K-25) -----------------------------------------------------------
        // One named method per subscription made in StartupCore. The delegate stored in the
        // matching field points at it, which is what lets DetachEvents() unsubscribe again.
        // The bodies are the former inline lambdas, unchanged.

        /// <summary>A fault on the UI thread is logged and swallowed: the fan engine must keep running.</summary>
        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs args)
        {
            _log.Error($"Unhandled UI exception: {args.Exception}");
            _log.Flush();
            args.Handled = true;
        }

        /// <summary>
        /// Windows logoff / shutdown gives no safe place for a modal prompt: restore BIOS Auto
        /// and leave immediately instead of blocking the session teardown on a dialog.
        /// </summary>
        private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            ExitTool(promptPending: false);
        }

        /// <summary>Both the tab picker and the tray picker raise this only after OK: history is shared.</summary>
        private void OnColorAccepted(object sender, ColorAcceptedEventArgs color)
        {
            _settings.AddRecentCustomColor(color.R, color.G, color.B);
            _ledVm.RefreshRecentColors();
            SaveSettingsOnly();
        }

        /// <summary>
        /// Column widths are already written into the shared settings dictionary by the view
        /// model when this fires, so a plain schedule is enough: bursts of width changes collapse
        /// into one debounced background write.
        /// </summary>
        private void OnSensorsColumnWidthsChanged(object sender, EventArgs e) => ScheduleSettingsSave();

        private void OnMiscAutoStartEnabledChanged(object sender, bool enabled)
        {
            // Autostart visibility is controlled by the --tray launch flag, not by a saved toggle.
            SaveSettingsNow();
        }

        private void OnTrayOpenRequested(object sender, EventArgs e) => ShowMain();

        private void OnTrayExitRequested(object sender, EventArgs e)
        {
            ExitTool();
        }

        private void OnTrayGlobalColorChanged(byte r, byte g, byte b)
            => UiDispatcher.Invoke(() => _ledVm.ApplyTrayColor(r, g, b));

        private void OnTrayGlobalBrightnessChanged(byte step)
            => UiDispatcher.Invoke(() => _ledVm.SetTrayBrightness(step));

        private void OnTrayLedProfileSelected(string name)
            => UiDispatcher.Invoke(() => _ledVm.LoadProfileByName(name));

        private void OnTrayThermalProfileSelected(string name)
            => UiDispatcher.Invoke(() => _thermalVm.LoadProfileByName(name));

        /// <summary>
        /// Tray entry point for MANUAL PWM / BIOS AUTO (K-22): the view model switches
        /// asynchronously, so this returns at once and the UI thread never waits on WMI.
        /// </summary>
        private void OnTrayBiosAutoSelected(bool enable)
            => UiDispatcher.Invoke(() => _thermalVm.SetBiosAutoFromTray(enable));

        /// <summary>Rebuild the tray menu on every mode change, including the main-window button.</summary>
        private void OnThermalEngineModeChanged(object sender, EventArgs e)
            => UiDispatcher.Invoke(() =>
                _tray?.UpdateProfiles(_mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile));

        /// <summary>One existing fan poll drives both reactive lighting and the tray telemetry.</summary>
        private void OnFansPollingUpdated(object sender, EventArgs e)
        {
            _thermalLuminance?.Refresh();
            UiDispatcher.InvokeAsync(_updateTrayTelemetry);
        }

        private void OnThermalAlertStateChanged(object sender, EventArgs e) => _thermalLuminance?.Refresh();

        private void OnLedStateChanged(object sender, EventArgs e)
        {
            var headColor = _led.GetDisplayColor(LedZone.AlienHead);
            UiDispatcher.Invoke(() =>
            {
                ThemeService.Apply(headColor, !_led.IsZoneEnabled(LedZone.AlienHead));
                _tray.UpdateColor(headColor);
                _tray.UpdateBrightness(_led.GlobalBrightnessStep);
            });
        }

        private void OnLedActiveProfileChanged(object sender, string name)
        {
            _mainVm.ActiveLedProfile = name;
            _miscVm.SetProfiles(_mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile);
            _tray?.UpdateProfiles(_mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile);
            // Profile changes must show the stored static brightness immediately; the next
            // poll re-applies luminance if the option is still on.
            _thermalLuminance?.Restore(persist: true);
            _mainVm.RefreshStatus();
        }

        private void OnThermalActiveProfileChanged(object sender, string name)
        {
            _mainVm.ActiveThermalProfile = name;
            _miscVm.SetProfiles(_mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile);
            _tray?.UpdateProfiles(_mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile);
            _mainVm.RefreshStatus();
        }

        private void OnThermalFanNameChanged(object sender, FanId id) => _sensorsVm.RefreshFanNames();

        /// <summary>Fan names persist when their ACCEPT is confirmed (the HEAD startup tab saves immediately).</summary>
        private void OnThermalFanNameAccepted(object sender, FanId id) => SaveFanNamesNow();

        private void OnMainStartupTabChanged(object sender, string tab) => SaveStartupTabNow();

        private void OnLedTrayBrightnessChanged(object sender, byte step) => _tray.UpdateBrightness(step);

        private void OnMainMinimizeRequested(object sender, EventArgs e) => MainView.Hide();

        private void OnMainCloseRequested(object sender, EventArgs e)
        {
            ExitTool();
        }

        /// <summary>The close button only hides to the tray; a real exit goes through ExitTool.</summary>
        private void OnMainViewClosing(object sender, CancelEventArgs e)
        {
            if (_exiting) return;
            e.Cancel = true;
            CaptureWindowPlacement();
            MainView.Hide();
        }

        private void OnLedChangesAccepted(object sender, string profileName)
        {
            SaveSettingsNow();
            _thermalLuminance?.Restore(persist: true);
        }

        private void OnLedGammaSettingChanged(object sender, EventArgs e) => SaveSettingsOnly();

        private void OnLedThermalLuminanceSettingChanged(object sender, EventArgs e)
        {
            SaveSettingsOnly();
            _thermalLuminance?.Refresh();
        }

        private void OnThermalChangesAccepted(object sender, string profileName) => SaveSettingsNow();

        private void OnThermalAlertSettingsChanged(object sender, EventArgs e) => SaveSettingsNow();

        private void OnThermalCpuSmartSettingsChanged(object sender, EventArgs e) => SaveSettingsOnly();

        private void OnTuningSettingsChanged(object sender, EventArgs e) => SaveSettingsOnly();

        /// <summary>
        /// Removes every event subscription made by StartupCore and drops the tray callbacks
        /// (K-25). Idempotent: each slot is cleared, so a repeated call only subtracts null. Safe
        /// at any point of a partially completed startup: every publisher may still be null.
        /// <see cref="ExitTool"/> calls it once the fan engine has stopped and before the first
        /// Dispose, so a late event - one last poll tick, a tray click, a resume notification -
        /// can never reach an object that is already being torn down.
        /// </summary>
        private void DetachEvents()
        {
            // Application and window level.
            DispatcherUnhandledException -= _dispatcherUnhandledException;
            _dispatcherUnhandledException = null;
            SessionEnding -= _sessionEnding;
            _sessionEnding = null;
            if (MainView != null) MainView.Closing -= _mainViewClosing;
            _mainViewClosing = null;

            // Static publisher: left attached, it would keep this App alive for the whole process.
            ColorDialogs.ColorAccepted -= _colorAccepted;
            _colorAccepted = null;

            if (_mainVm != null)
            {
                _mainVm.MinimizeRequested -= _mainMinimizeRequested;
                _mainVm.CloseRequested -= _mainCloseRequested;
                _mainVm.StartupTabChanged -= _mainStartupTabChanged;
            }
            _mainMinimizeRequested = null;
            _mainCloseRequested = null;
            _mainStartupTabChanged = null;

            if (_tray != null)
            {
                _tray.OpenRequested -= _trayOpenRequested;
                _tray.ExitRequested -= _trayExitRequested;
                // Plain delegate properties: dropping them is the detach. The tray invokes every
                // one of them null-safe, so a click racing the teardown is harmless.
                _tray.GlobalColorChanged = null;
                _tray.GlobalBrightnessChanged = null;
                _tray.LedProfileSelected = null;
                _tray.ThermalProfileSelected = null;
                _tray.BiosAutoSelected = null;
                _tray.LedProfileNames = null;
                _tray.ThermalProfileNames = null;
                _tray.IsBiosAutoActive = null;
                _tray.TelemetryProvider = null;
            }
            _trayOpenRequested = null;
            _trayExitRequested = null;

            if (_sensorsVm != null) _sensorsVm.ColumnWidthsChanged -= _sensorsColumnWidthsChanged;
            _sensorsColumnWidthsChanged = null;
            if (_miscVm != null) _miscVm.AutoStartEnabledChanged -= _miscAutoStartEnabledChanged;
            _miscAutoStartEnabledChanged = null;

            if (_fans != null) _fans.PollingUpdated -= _fansPollingUpdated;
            _fansPollingUpdated = null;
            if (_thermalAlert != null) _thermalAlert.AlertStateChanged -= _thermalAlertStateChanged;
            _thermalAlertStateChanged = null;
            if (_led != null) _led.StateChanged -= _ledStateChanged;
            _ledStateChanged = null;

            if (_ledVm != null)
            {
                _ledVm.ActiveProfileChanged -= _ledActiveProfileChanged;
                _ledVm.TrayBrightnessChanged -= _ledTrayBrightnessChanged;
                _ledVm.ChangesAccepted -= _ledChangesAccepted;
                _ledVm.GammaSettingChanged -= _ledGammaSettingChanged;
                _ledVm.ThermalLuminanceSettingChanged -= _ledThermalLuminanceSettingChanged;
            }
            _ledActiveProfileChanged = null;
            _ledTrayBrightnessChanged = null;
            _ledChangesAccepted = null;
            _ledGammaSettingChanged = null;
            _ledThermalLuminanceSettingChanged = null;

            if (_thermalVm != null)
            {
                _thermalVm.ActiveProfileChanged -= _thermalActiveProfileChanged;
                _thermalVm.FanNameChanged -= _thermalFanNameChanged;
                _thermalVm.FanNameAccepted -= _thermalFanNameAccepted;
                _thermalVm.EngineModeChanged -= _thermalEngineModeChanged;
                _thermalVm.ChangesAccepted -= _thermalChangesAccepted;
                _thermalVm.AlertSettingsChanged -= _thermalAlertSettingsChanged;
                _thermalVm.CpuSmartSettingsChanged -= _thermalCpuSmartSettingsChanged;
            }
            _thermalActiveProfileChanged = null;
            _thermalFanNameChanged = null;
            _thermalFanNameAccepted = null;
            _thermalEngineModeChanged = null;
            _thermalChangesAccepted = null;
            _thermalAlertSettingsChanged = null;
            _thermalCpuSmartSettingsChanged = null;

            if (_tuningVm != null) _tuningVm.SettingsChanged -= _tuningSettingsChanged;
            _tuningSettingsChanged = null;

            if (_tuningStartupGuardTimer != null)
            {
                _tuningStartupGuardTimer.Stop();
                _tuningStartupGuardTimer.Tick -= _tuningStartupGuardTick;
            }
            _tuningStartupGuardTick = null;

            // Not a subscription, but the cached poll action would otherwise keep pointing at the tray.
            _updateTrayTelemetry = null;
        }

        /// <summary>
        /// Applies the saved size/position, or centres the default on first launch. Screen.WorkingArea
        /// is reported in physical pixels on this per-monitor-DPI-aware app, so every candidate work
        /// area is converted to WPF DIPs before it is compared with the saved DIP geometry.
        /// </summary>
        private void RestoreWindowPlacement()
        {
            if (MainView == null) return;

            var hasSavedPosition = _settings.WindowLeft >= 0 && _settings.WindowTop >= 0;
            // An explicit saved size means the user resized the window once and it must be
            // honoured exactly. Only a pristine config (still at the defaults) takes the fresh
            // 1860x1120 startup default with its 88% work-area clamp: 1440p opens spaciously
            // while 1080p / 1366x768 screens scale down cleanly and never overflow. A config
            // still holding the previous 1480x900 default upgrades to the new size once.
            var hasSavedSize = (_settings.WindowWidth != AppSettings.DefaultWindowWidth ||
                                _settings.WindowHeight != AppSettings.DefaultWindowHeight) &&
                               !AppSettings.IsLegacyDefaultSize(_settings.WindowWidth, _settings.WindowHeight);
            if (!hasSavedPosition && !hasSavedSize)
            {
                MainView.ApplyStartupWorkAreaClamp(
                    AppSettings.DefaultWindowWidth, AppSettings.DefaultWindowHeight);
                MainView.WindowState = _settings.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
                return;
            }

            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            if (hasSavedPosition)
            {
                var savedPoint = new Point(_settings.WindowLeft, _settings.WindowTop);
                foreach (var candidate in System.Windows.Forms.Screen.AllScreens)
                {
                    if (!GetWorkingAreaDip(candidate).Contains(savedPoint)) continue;
                    screen = candidate;
                    break;
                }
            }

            var workArea = GetWorkingAreaDip(screen);
            var bounds = WindowPlacement.FitToWorkArea(workArea,
                _settings.WindowWidth, _settings.WindowHeight,
                _settings.WindowLeft, _settings.WindowTop, hasSavedPosition,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            MainView.Width = bounds.Width;
            MainView.Height = bounds.Height;
            MainView.Left = bounds.Left;
            MainView.Top = bounds.Top;
            MainView.WindowState = _settings.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
        }

        /// <summary>Converts one monitor's physical working rectangle into WPF DIPs.</summary>
        private static Rect GetWorkingAreaDip(System.Windows.Forms.Screen screen)
        {
            var area = screen.WorkingArea;
            var dpi = GetMonitorDpi(screen);
            return WindowPlacement.PhysicalToDipRect(area.Left, area.Top, area.Width, area.Height, dpi, dpi);
        }

        /// <summary>Effective DPI of the monitor that owns the screen; 96 when the query fails.</summary>
        private static uint GetMonitorDpi(System.Windows.Forms.Screen screen)
        {
            try
            {
                var bounds = screen.Bounds;
                var point = new NativePoint
                {
                    X = bounds.Left + bounds.Width / 2,
                    Y = bounds.Top + bounds.Height / 2
                };
                var monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
                if (monitor != IntPtr.Zero &&
                    GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpiX, out _) == 0 &&
                    dpiX >= 48)
                {
                    return dpiX;
                }
            }
            catch (Exception)
            {
                // Shcore is missing on very old systems; the 96 DPI fallback below is correct there.
            }
            return 96;
        }

        private const uint MonitorDefaultToNearest = 2;
        private const int MdtEffectiveDpi = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

        private void CaptureWindowPlacement()
        {
            if (MainView == null) return;

            _settings.WindowMaximized = MainView.WindowState == WindowState.Maximized;
            var bounds = MainView.WindowState == WindowState.Normal
                ? new Rect(MainView.Left, MainView.Top, MainView.Width, MainView.Height)
                : MainView.RestoreBounds;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) return;

            _settings.WindowWidth = Math.Max(bounds.Width, AppSettings.MinWindowWidth);
            _settings.WindowHeight = Math.Max(bounds.Height, AppSettings.MinWindowHeight);
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
        }

        private void RestoreLastProfiles()
        {
            try
            {
                // A profile name in config.json is only an active label when its JSON file
                // (or the built-in factory profile) still exists. Deleted files must not
                // reappear in the dropdown, tray or status bar after a restart.
                var lastLed = string.IsNullOrWhiteSpace(_settings.LastLedProfile)
                    ? string.Empty
                    : _settings.LastLedProfile.Trim();
                LedProfile ledProfile = null;
                if (!string.IsNullOrWhiteSpace(lastLed))
                {
                    // ALIENWARE DEFAULT is shipped in code and deliberately has no JSON file.
                    ledProfile = LedViewModel.IsBuiltInProfile(lastLed)
                        ? LedViewModel.CreateBuiltInDefaultProfile()
                        : _ledProfiles.Load<LedProfile>(lastLed);
                    if (ledProfile == null) lastLed = string.Empty;
                }
                _mainVm.ActiveLedProfile = string.IsNullOrWhiteSpace(lastLed) ? "none" : lastLed;

                // AUTO and custom are no longer profile labels. A leftover config value must
                // not resurrect a "custom" entry in THERMALS.
                var lastThermal = NormalizeSavedThermalProfile(_settings.LastThermalProfile);
                ThermalProfile thermalProfile = null;
                if (!string.IsNullOrWhiteSpace(lastThermal))
                {
                    thermalProfile = _thermalProfiles.Load<ThermalProfile>(lastThermal);
                    if (thermalProfile == null) lastThermal = string.Empty;
                }
                _mainVm.ActiveThermalProfile = string.IsNullOrWhiteSpace(lastThermal) ? "none" : lastThermal;

                if (ledProfile != null)
                {
                    _led.ApplyProfile(ledProfile);
                    _ledVm.SelectedProfile = ledProfile.Name;
                    _ledVm.Refresh();
                    _mainVm.ActiveLedProfile = ledProfile.Name;
                }

                if (thermalProfile != null)
                {
                    _fans.ApplyProfile(thermalProfile);
                    _thermalVm.SelectedProfile = thermalProfile.Name;
                    _thermalVm.RefreshConfig();
                    _mainVm.ActiveThermalProfile = thermalProfile.Name;
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not restore last profiles: {ex.Message}");
            }
        }

        /// <summary>
        /// AUTO is a button and custom is no longer a profile; neither may be restored from or
        /// written back to config.json as a thermal profile label.
        /// </summary>
        private static string NormalizeSavedThermalProfile(string value)
        {
            var label = value?.Trim();
            if (string.IsNullOrWhiteSpace(label) ||
                string.Equals(label, "AUTO", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(label, "custom", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(label, "none", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            return label;
        }

        /// <summary>
        /// Coalescing entry point for every settings write. The live object is mutated on the
        /// UI thread; the debounced background writer serializes the latest state and the
        /// file I/O never runs on the dispatcher.
        /// </summary>
        private void ScheduleSettingsSave() => _settingsWriter?.Schedule();

        /// <summary>Saves scalar settings only; live LED/fan edits stay pending until ACCEPT.</summary>
        private void SaveSettingsOnly() => ScheduleSettingsSave();

        private void SaveSettingsNow()
        {
            try
            {
                _led.SyncToSettings(_settings);
                _fans.SyncToSettings(_settings);
                _settings.LastLedProfile = _mainVm.ActiveLedProfile;
                _settings.LastThermalProfile = NormalizeSavedThermalProfile(_mainVm.ActiveThermalProfile);
                ScheduleSettingsSave();
            }
            catch (Exception ex) { _log.Warn($"Settings sync failed: {ex.Message}"); }
        }

        /// <summary>Persists a fan label immediately without syncing other unaccepted live edits.</summary>
        private void SaveFanNamesNow()
        {
            try
            {
                SyncFanNamesToSettings();
                ScheduleSettingsSave();
            }
            catch (Exception ex) { _log.Warn($"Fan name sync failed: {ex.Message}"); }
        }

        /// <summary>Persists the HEAD startup tab without syncing unrelated live edits.</summary>
        private void SaveStartupTabNow() => ScheduleSettingsSave();

        /// <summary>
        /// Exit-path synchronous flush: cancels any armed debounce, serializes the current
        /// settings on the UI thread and writes them to disk before the dispatcher and the
        /// process go away, so no last user change is lost. The writer is disposed here too:
        /// later schedules during teardown become inert no-ops.
        /// </summary>
        private void FlushPendingSettingsSync()
        {
            try { _settingsWriter?.FlushSync(); }
            catch (Exception ex) { _log.Warn($"Settings flush failed: {ex.Message}"); }
            finally
            {
                _settingsWriter?.Dispose();
                _settingsWriter = null;
            }
        }

        private void SyncFanNamesToSettings()
        {
            foreach (var fan in _fans.Fans)
            {
                var saved = _settings.Fans.FirstOrDefault(f => f.Id == fan.Id);
                if (saved != null) saved.CustomName = fan.CustomName;
            }
        }

        private void ShowMain()
        {
            if (MainView == null) return;
            if (MainView.WindowState == WindowState.Minimized) MainView.WindowState = WindowState.Normal;
            if (!MainView.IsVisible) MainView.Show();
            MainView.Activate();
            UiActivity.SetVisible(true);
            // Make a restored window deterministic: re-read the live controller/engine state
            // into both editable modules and refresh the tray checkmarks/tooltip as well.
            _ledVm.Refresh();
            _thermalVm.RefreshConfig();
            _tray?.UpdateProfiles(_mainVm.ActiveLedProfile, _mainVm.ActiveThermalProfile);
            _sensorsVm.RefreshIfActive();
            _miscVm?.RefreshIfActive();
            // Tray ticks deliberately skipped RPM/PWM readbacks; refresh them now that the
            // window is visible before publishing the cached telemetry snapshot.
            _fans.PollNow();
            _fans.RefreshUi();
            _mainVm.RefreshStatus();
        }

        private void ExitTool(bool promptPending = true)
        {
            if (_exiting) return;

            // Exiting without ACCEPT must not silently persist live edits. Windows logoff and
            // shutdown pass promptPending: false: a cancelled prompt would abort the whole
            // shutdown, so the dialog loop is skipped and BIOS Auto is restored right away.
            if (promptPending)
            {
                foreach (var module in new IEditableModuleViewModel[] { _ledVm, _thermalVm })
                {
                    if (!module.HasPendingChanges) continue;
                    var choice = PendingDialogs.Ask(module.Title);
                    if (choice == PendingChoice.Cancel) return;
                    if (choice == PendingChoice.Save) module.AcceptChanges();
                    else module.RejectChanges();
                }
            }

            _exiting = true;
            UiActivity.SetVisible(false);
            _log.Info("Shutdown requested - restoring BIOS Auto fan mode.");

            // A clean exit proves the profile did not take the machine down: clear the boot-loop
            // marker so the next launch starts with a fresh budget.
            try { _tuningStartupGuardTimer?.Stop(); } catch { /* ignored during shutdown */ }
            try { _tuningStartupGuard?.MarkHealthy(); } catch { /* ignored during shutdown */ }

            try
            {
                CaptureWindowPlacement();
                SaveSettingsNow();
                // No debounced write may be left behind: force the final state to disk
                // synchronously before any service is torn down.
                FlushPendingSettingsSync();
            }
            catch (Exception ex) { _log.Warn($"Settings save failed: {ex.Message}"); }

            try { _fans.Stop(restoreAuto: true); }
            catch (Exception ex) { _log.Error($"Fan auto restoration failed: {ex.Message}"); }

            // Deliberate: fans return to BIOS Auto, but the optional CPU undervolt / power limits
            // stay programmed until the next restart, exactly as the TUNING tooltips promise.
            _log.Info("CPU tuning values stay programmed until the next restart (fans are back in BIOS Auto).");

            // K-25: the engine is stopped, so none of its events can fire any more. Detach before
            // the first Dispose so a late notification can never reach a service that is already
            // being torn down.
            DetachEvents();

            // Stop the SENSORS refresh timer before the services it reads are disposed, then
            // release the engine's event subscriptions (static UiActivity) and poll semaphore.
            try { _sensorsVm?.Dispose(); } catch { /* ignored during shutdown */ }
            try { _tuningVm?.Dispose(); } catch { /* ignored during shutdown */ }

            try { _fans.Dispose(); }
            catch (Exception ex) { _log.Warn($"Fan engine disposal failed: {ex.Message}"); }

            try { _thermalLuminance?.Dispose(); }
            catch (Exception ex) { _log.Warn($"Thermal luminance cleanup failed: {ex.Message}"); }

            try { _thermalAlert?.Dispose(); }
            catch (Exception ex) { _log.Warn($"Thermal alert cleanup failed: {ex.Message}"); }

            try { _sensors?.Dispose(); } catch { /* ignored */ }
            try { NativeTelemetryService.ClosePdhQueries(); } catch { /* ignored during shutdown */ }
            try { _gpuTemp?.Dispose(); } catch { /* ignored */ }
            try { _pawnIo?.Dispose(); } catch { /* ignored */ }
            try { _tray?.Dispose(); } catch { /* ignored */ }
            try { _hardware?.Dispose(); } catch { /* ignored */ }
            try { _log.Dispose(); } catch { /* ignored during shutdown */ }

            foreach (Window window in Windows)
            {
                try { window.Close(); } catch { /* ignored during shutdown */ }
            }

            // The two crash handlers stay armed until everything is torn down; they go last,
            // right before the dispatcher shuts down.
            AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

            Shutdown();
        }
    }
}
