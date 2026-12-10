using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    public sealed class ThermalsViewModel : ObservableObject, IEditableModuleViewModel
    {
        public string Title => "THERMALS";
        public string Tagline => "FAN CURVES / PWM / SENSORS / HYSTERESIS";

        /// <summary>True when the host is not a supported Aurora R7: the tab is disabled and
        /// every hardware write is a no-op. Set once by App at startup.</summary>
        public bool IsWriteLocked { get; private set; }

        public void SetWriteLock(bool locked)
        {
            if (IsWriteLocked == locked) return;
            IsWriteLocked = locked;
            OnPropertyChanged(nameof(IsWriteLocked));
        }

        public event EventHandler<string> ActiveProfileChanged;
        public event EventHandler<FanId> FanNameChanged;
        public event EventHandler<FanId> FanNameAccepted;
        public event EventHandler PendingChangesChanged;
        public event EventHandler<string> ChangesAccepted;
        /// <summary>Raised when the global BIOS AUTO / live-curve mode changes.</summary>
        public event EventHandler EngineModeChanged;
        /// <summary>Thermal alert settings are global and save immediately, without ACCEPT.</summary>
        public event EventHandler AlertSettingsChanged;
        /// <summary>
        /// CPU: Smart Zone tuning is global and saves immediately, without ACCEPT and without
        /// the BIOS AUTO lock: the observer itself never writes PWM.
        /// </summary>
        public event EventHandler CpuSmartSettingsChanged;

        /// <summary>True while the view model is updating the profile combo programmatically.</summary>
        public bool IsSettingProfileProgrammatically { get; private set; }

        private ThermalProfile _acceptedSnapshot;
        private string _acceptedProfileName = "none";
        private bool? _lastBiosAutoActive;
        private bool _hasPendingChanges;
        public bool HasPendingChanges
        {
            get => _hasPendingChanges;
            private set
            {
                if (_hasPendingChanges == value) return;
                _hasPendingChanges = value;
                OnPropertyChanged(nameof(HasPendingChanges));
                PendingChangesChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private readonly FanCurveEngine _engine;
        private readonly IProfileStore _store;
        private readonly ILogService _log;
        private readonly ThermalAlertService _alert;
        private readonly AppSettings _settings;

        private const string NoneProfileName = "none";
        private const string CustomProfileName = "custom";
        /// <summary>Legacy config value only: no longer a profile and never shown in the UI.</summary>
        private const string LegacyAutoProfileName = "AUTO";

        public ObservableCollection<FanTileViewModel> Tiles { get; } = new ObservableCollection<FanTileViewModel>();
        public ObservableCollection<string> Profiles { get; } = new ObservableCollection<string>();
        public IReadOnlyList<ThermalSensorOption> SensorOptions { get; }

        /// <summary>
        /// Binary PUMP_FAN status (opcode 0x07 / target 0x64). No PWM channel and no RPM
        /// readback are exposed for the pump.
        /// </summary>
        public PumpTelemetry PumpStatus { get; } = new PumpTelemetry();

        // Header telemetry strip: the three motherboard thermistors plus the real GPU core,
        // already cached once per fan-engine tick. No provider, timer or extra WMI query is
        // introduced by this view model.
        private string _gpuCoreTemperatureText = "-- °C";
        public string GpuCoreTemperatureText
        {
            get => _gpuCoreTemperatureText;
            private set => SetProperty(ref _gpuCoreTemperatureText, value);
        }

        // Real CPU package die (DTS via PawnIO). Shows "-- °C" while PawnIO is absent and the
        // live die temperature once the backend is ready.
        private string _cpuCoreTemperatureText = "-- °C";
        public string CpuCoreDieTemperatureText
        {
            get => _cpuCoreTemperatureText;
            private set => SetProperty(ref _cpuCoreTemperatureText, value);
        }

        private string _cpuTemperatureText = "-- °C";
        public string CpuTemperatureText
        {
            get => _cpuTemperatureText;
            private set => SetProperty(ref _cpuTemperatureText, value);
        }

        private string _gpuTemperatureText = "-- °C";
        public string GpuTemperatureText
        {
            get => _gpuTemperatureText;
            private set => SetProperty(ref _gpuTemperatureText, value);
        }

        private string _chassisTemperatureText = "-- °C";
        public string ChassisTemperatureText
        {
            get => _chassisTemperatureText;
            private set => SetProperty(ref _chassisTemperatureText, value);
        }

        // CPU: Smart Zone live estimate (virtual, driverless). Updated by the same engine
        // telemetry tick as the four physical header readings.
        private string _smartCpuTemperatureText = "-- °C";
        public string SmartCpuTemperatureText
        {
            get => _smartCpuTemperatureText;
            private set => SetProperty(ref _smartCpuTemperatureText, value);
        }

        private string _smartCpuToolTip =
            "CPU: Smart Zone (estimated)\nAwaits the first motherboard CPU-zone reading.";
        public string SmartCpuToolTip
        {
            get => _smartCpuToolTip;
            private set => SetProperty(ref _smartCpuToolTip, value);
        }

        private string _profileName = "Balanced";
        public string ProfileName
        {
            get => _profileName;
            set
            {
                if (!SetProperty(ref _profileName, value)) return;
                _saveProfileCommand?.NotifyCanExecuteChanged();
                _exportProfileCommand?.NotifyCanExecuteChanged();
            }
        }

        /// <summary>Active saved profile; a live curve without a file is represented by "none".</summary>
        private string _activeProfileLabel = "none";

        private string _selectedProfile;
        public string SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                if (!SetProperty(ref _selectedProfile, value)) return;
                OnPropertyChanged(nameof(CanLoadProfile));
                OnPropertyChanged(nameof(CanDeleteProfile));
                _loadProfileCommand?.NotifyCanExecuteChanged();
                _deleteProfileCommand?.NotifyCanExecuteChanged();
                _exportProfileCommand?.NotifyCanExecuteChanged();
            }
        }

        /// <summary>True while every fan is released to firmware control.</summary>
        public bool BiosAutoActive => _engine.BiosAuto;

        /// <summary>Fan tiles are locked while BIOS AUTO is active; telemetry stays live.</summary>
        public bool TilesEnabled => !_engine.BiosAuto;

        /// <summary>Profiles fan-out (combo, name, SAVE, DELETE, ACCEPT/DISCARD) follows the tiles.</summary>
        public bool ProfilesEnabled => !_engine.BiosAuto;

        /// <summary>The label shows the current mode and is highlighted while BIOS AUTO is on.</summary>
        public string BiosAutoButtonText => BiosAutoActive ? "BIOS AUTO ON" : "BIOS AUTO OFF";

        /// <summary>Readable header state: explains why tiles and profiles are dimmed.</summary>
        public string BiosModeStatusText => BiosAutoActive
            ? "MODE: BIOS AUTO (LOCKED)"
            : "MODE: MANUAL PWM";

        public string BiosAutoButtonToolTip => BiosAutoActive
            ? "BIOS AUTO is ON. The motherboard controls the fans; fan tiles and profile controls are locked. Readings stay live. Click to return to manual curves."
            : "BIOS AUTO is OFF. Manual fan curves and profile controls are active. Click to let the motherboard control the fans.";

        private bool _boostActive;
        /// <summary>Compatibility mirror of the engine's effective (manual OR alert) boost.</summary>
        public bool BoostActive
        {
            get => _boostActive;
            private set
            {
                if (!SetProperty(ref _boostActive, value)) return;
                OnPropertyChanged(nameof(IsEffectiveBoostActive));
                OnPropertyChanged(nameof(ManualBoostActive));
                OnPropertyChanged(nameof(AlertBoostActive));
                OnPropertyChanged(nameof(BoostButtonText));
                OnPropertyChanged(nameof(EmergencyBoostButtonText));
                OnPropertyChanged(nameof(BoostButtonToolTip));
                OnPropertyChanged(nameof(BoostPercentText));
            }
        }

        /// <summary>Live OR of the manual safety switch and the TEMP ALERT request.</summary>
        public bool IsEffectiveBoostActive => _engine.IsEffectiveBoostActive;

        /// <summary>True only while the user's EMERGENCY BOOST switch is engaged.</summary>
        public bool ManualBoostActive => _engine.ManualBoostActive;

        /// <summary>True only while TEMP ALERT is requesting automatic cooling.</summary>
        public bool AlertBoostActive => _engine.AlertBoostActive;

        public string BoostButtonText => EmergencyBoostButtonText;

        /// <summary>Inactive stays terse; active shows the live ramp percentage within the compact switch.</summary>
        public string EmergencyBoostButtonText => IsEffectiveBoostActive
            ? $"BOOST {_engine.BoostPercent}%"
            : "BOOST";

        public const string EmergencyBoostToolTip =
            "SAFETY SWITCH — Emergency Cooling Override. Smoothly ramps all case fans to 100% " +
            "until turned off, then restores your previous mode.";

        public string BoostButtonToolTip => EmergencyBoostToolTip;

        public string BoostPercentText => $"BOOST {_engine.BoostPercent}%";

        private bool _thermalAlertEnabled;
        public bool ThermalAlertEnabled
        {
            get => _thermalAlertEnabled;
            set
            {
                if (_settings == null || !SetProperty(ref _thermalAlertEnabled, value)) return;
                _settings.ThermalAlertEnabled = value;
                _alert?.Refresh();
                OnPropertyChanged(nameof(ThermalAlertStatusText));
                AlertSettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private string _alertThresholdEdit = "85";
        /// <summary>Typed value only; the slider and OK/Enter are the only commit paths.</summary>
        public string AlertThresholdEdit
        {
            get => _alertThresholdEdit;
            set => SetProperty(ref _alertThresholdEdit, value ?? string.Empty);
        }

        private void SyncAlertThresholdEdit()
        {
            var text = ThermalAlertThresholdC.ToString(CultureInfo.InvariantCulture);
            if (string.Equals(_alertThresholdEdit, text, StringComparison.Ordinal)) return;
            _alertThresholdEdit = text;
            OnPropertyChanged(nameof(AlertThresholdEdit));
        }

        /// <summary>Slider mirror; changing it commits immediately and refreshes the edit buffer.</summary>
        public int ThermalAlertThresholdC
        {
            get => AppSettings.ClampThermalAlertThreshold(
                _settings?.ThermalAlertThresholdC ?? AppSettings.MaxThermalAlertThresholdC);
            set
            {
                var clamped = AppSettings.ClampThermalAlertThreshold(value);
                if (_settings != null && _settings.ThermalAlertThresholdC != clamped)
                {
                    _settings.ThermalAlertThresholdC = clamped;
                    _alert?.Refresh();
                    OnPropertyChanged(nameof(ThermalAlertStatusText));
                    AlertSettingsChanged?.Invoke(this, EventArgs.Empty);
                }
                SyncAlertThresholdEdit();
                OnPropertyChanged(nameof(ThermalAlertThresholdC));
            }
        }

        /// <summary>Commits the typed threshold only when OK or Enter is pressed.</summary>
        public void CommitAlertThreshold()
        {
            var text = (AlertThresholdEdit ?? string.Empty).Trim();
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                SyncAlertThresholdEdit();
                return;
            }

            var clamped = AppSettings.ClampThermalAlertThreshold(parsed);
            var previous = ThermalAlertThresholdC;
            ThermalAlertThresholdC = clamped;
            if (clamped != previous)
                _log?.User($"TEMP ALERT threshold changed from {previous} °C to {clamped} °C.");
        }

        public bool ThermalAlertActive => _alert != null && _alert.AlertActive;

        public string ThermalAlertStatusText
        {
            get
            {
                if (!ThermalAlertEnabled) return "TEMP ALERT OFF";
                if (ThermalAlertActive)
                    return _alert != null && _alert.PumpFailure
                        ? "TEMP ALERT: PUMP OFF"
                        : $"TEMP ALERT: {Math.Max(0, _alert?.MaxTemperatureC ?? -1)} C";
                var max = _alert?.MaxTemperatureC ?? -1;
                return max < 0 ? "TEMP ALERT ARMED" : $"TEMP ALERT ARMED / MAX {max} C";
            }
        }

        /// <summary>A saved profile can only be applied while manual PWM control is active.</summary>
        public bool CanLoadProfile => ProfilesEnabled && IsSavedProfile(SelectedProfile);

        /// <summary>Only a saved profile that is actually in the list can be deleted.</summary>
        public bool CanDeleteProfile => ProfilesEnabled && IsSavedProfile(SelectedProfile);

        // ---- CPU: Smart Zone observer controls ----------------------------------------------
        // Fallback profile when no AppSettings instance is wired (headless tests): the preset
        // buttons still work, they simply do not persist anywhere.
        private CpuSmartProfile _cpuSmartProfileFallback = CpuSmartProfile.Balanced;

        /// <summary>Active observer preset; mirrors config.json and never enters ACCEPT/DISCARD.</summary>
        public CpuSmartProfile CpuSmartProfile
        {
            get => _settings?.CpuSmartProfile ?? _cpuSmartProfileFallback;
            set => SelectCpuSmartProfile(value);
        }

        public bool IsCpuSmartFast => CpuSmartProfile == CpuSmartProfile.Fast;
        public bool IsCpuSmartBalanced => CpuSmartProfile == CpuSmartProfile.Balanced;
        public bool IsCpuSmartDamped => CpuSmartProfile == CpuSmartProfile.Damped;
        public bool IsCpuSmartCustom => CpuSmartProfile == CpuSmartProfile.Custom;

        private string _smartRiseEdit = "8.0";
        /// <summary>Typed CUSTOM rise tau; OK / Enter / LostFocus are the only commit paths.</summary>
        public string SmartRiseEdit
        {
            get => _smartRiseEdit;
            set => SetProperty(ref _smartRiseEdit, value ?? string.Empty);
        }

        private string _smartFallEdit = "24.0";
        /// <summary>Typed CUSTOM fall tau; OK / Enter / LostFocus are the only commit paths.</summary>
        public string SmartFallEdit
        {
            get => _smartFallEdit;
            set => SetProperty(ref _smartFallEdit, value ?? string.Empty);
        }

        private string _smartBoostEdit = "30";
        /// <summary>Typed CUSTOM maximum boost in C; OK / Enter / LostFocus commit it.</summary>
        public string SmartBoostEdit
        {
            get => _smartBoostEdit;
            set => SetProperty(ref _smartBoostEdit, value ?? string.Empty);
        }

        private string _smartDeadzoneEdit = "12";
        /// <summary>Typed CUSTOM deadzone in %; OK / Enter / LostFocus commit it.</summary>
        public string SmartDeadzoneEdit
        {
            get => _smartDeadzoneEdit;
            set => SetProperty(ref _smartDeadzoneEdit, value ?? string.Empty);
        }

        /// <summary>Applies one of the four presets; the parameter is the profile name.</summary>
        public ICommand SelectCpuSmartProfileCommand { get; }
        /// <summary>Commits the four typed CUSTOM values to config.json and the engine.</summary>
        public ICommand CommitCpuSmartCustomCommand { get; }

        private void SelectCpuSmartProfile(CpuSmartProfile profile)
        {
            if (_settings != null)
            {
                if (_settings.CpuSmartProfile == profile)
                {
                    SyncCpuSmartEdits();
                    return;
                }
                _settings.CpuSmartProfile = profile;
            }
            else
            {
                if (_cpuSmartProfileFallback == profile)
                {
                    SyncCpuSmartEdits();
                    return;
                }
                _cpuSmartProfileFallback = profile;
            }

            _engine.SetCpuSmartTuning(_settings != null
                ? _settings.GetCpuSmartTuning()
                : CpuSmartTuning.ForPreset(profile));
            SyncCpuSmartEdits();
            OnPropertyChanged(nameof(CpuSmartProfile));
            OnPropertyChanged(nameof(IsCpuSmartFast));
            OnPropertyChanged(nameof(IsCpuSmartBalanced));
            OnPropertyChanged(nameof(IsCpuSmartDamped));
            OnPropertyChanged(nameof(IsCpuSmartCustom));
            CpuSmartSettingsChanged?.Invoke(this, EventArgs.Empty);
            _log?.User($"CPU: Smart Zone profile set to {profile.ToString().ToUpperInvariant()}.");
        }

        /// <summary>
        /// Parses, clamps and applies the four typed CUSTOM values. Any unparsable field
        /// reverts all four edit boxes to the stored values, exactly like the alert threshold.
        /// </summary>
        public void CommitCpuSmartCustom()
        {
            if (_settings == null) return;

            var okRise = double.TryParse((SmartRiseEdit ?? string.Empty).Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var rise);
            var okFall = double.TryParse((SmartFallEdit ?? string.Empty).Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var fall);
            var okBoost = int.TryParse((SmartBoostEdit ?? string.Empty).Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var boost);
            var okDeadzone = int.TryParse((SmartDeadzoneEdit ?? string.Empty).Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var deadzone);
            if (!okRise || !okFall || !okBoost || !okDeadzone)
            {
                SyncCpuSmartEdits();
                return;
            }

            var previous = (_settings.CpuSmartRiseTauSec, _settings.CpuSmartFallTauSec,
                _settings.CpuSmartMaxBoostC, _settings.CpuSmartDeadzonePercent);
            _settings.CpuSmartRiseTauSec = CpuSmartTuning.ClampRise(rise);
            _settings.CpuSmartFallTauSec = CpuSmartTuning.ClampFall(fall);
            _settings.CpuSmartMaxBoostC = CpuSmartTuning.ClampBoost(boost);
            _settings.CpuSmartDeadzonePercent = CpuSmartTuning.ClampDeadzone(deadzone);

            SyncCpuSmartEdits();
            if (_settings.CpuSmartRiseTauSec == previous.Item1 &&
                _settings.CpuSmartFallTauSec == previous.Item2 &&
                _settings.CpuSmartMaxBoostC == previous.Item3 &&
                _settings.CpuSmartDeadzonePercent == previous.Item4) return;

            _engine.SetCpuSmartTuning(_settings.GetCpuSmartTuning());
            CpuSmartSettingsChanged?.Invoke(this, EventArgs.Empty);
            _log?.User($"CPU: Smart Zone custom tuning applied " +
                       $"(rise {_settings.CpuSmartRiseTauSec.ToString("0.#", CultureInfo.InvariantCulture)} s, " +
                       $"fall {_settings.CpuSmartFallTauSec.ToString("0.#", CultureInfo.InvariantCulture)} s, " +
                       $"boost +{_settings.CpuSmartMaxBoostC} C, deadzone {_settings.CpuSmartDeadzonePercent} %).");
        }

        /// <summary>Reloads the four CUSTOM edit boxes from the persisted (or default) values.</summary>
        private void SyncCpuSmartEdits()
        {
            var rise = _settings?.CpuSmartRiseTauSec ?? 8.0;
            var fall = _settings?.CpuSmartFallTauSec ?? 24.0;
            var boost = _settings?.CpuSmartMaxBoostC ?? 30;
            var deadzone = _settings?.CpuSmartDeadzonePercent ?? 12;
            SmartRiseEdit = rise.ToString("0.#", CultureInfo.InvariantCulture);
            SmartFallEdit = fall.ToString("0.#", CultureInfo.InvariantCulture);
            SmartBoostEdit = boost.ToString(CultureInfo.InvariantCulture);
            SmartDeadzoneEdit = deadzone.ToString(CultureInfo.InvariantCulture);
        }

        private readonly RelayCommand _saveProfileCommand;
        private readonly RelayCommand _loadProfileCommand;
        private readonly RelayCommand _deleteProfileCommand;
        private readonly RelayCommand _exportProfileCommand;
        private readonly RelayCommand _importProfileCommand;
        private readonly RelayCommand _toggleBoostCommand;
        private readonly RelayCommand _toggleBiosAutoCommand;

        public ICommand SaveProfileCommand { get; }
        public ICommand LoadProfileCommand { get; }
        public ICommand DeleteProfileCommand { get; }
        public ICommand ExportProfileCommand { get; }
        public ICommand ImportProfileCommand { get; }
        public ICommand RefreshProfilesCommand { get; }
        public ICommand PollNowCommand { get; }
        public ICommand ToggleBiosAutoCommand { get; }
        public ICommand ToggleBoostCommand { get; }
        public ICommand CommitAlertThresholdCommand { get; }
        public ICommand AcceptChangesCommand { get; }
        public ICommand DiscardChangesCommand { get; }

        private bool _modeSwitchBusy;

        /// <summary>
        /// True while a MANUAL PWM / BIOS AUTO switch is running on a worker thread (K-22). The
        /// switch button is disabled for that time, so a second switch cannot be requested and
        /// two hardware mode writes can never overlap.
        /// </summary>
        public bool ModeSwitchBusy
        {
            get => _modeSwitchBusy;
            private set
            {
                if (!SetProperty(ref _modeSwitchBusy, value)) return;
                _toggleBiosAutoCommand?.NotifyCanExecuteChanged();
            }
        }

        public ThermalsViewModel(FanCurveEngine engine, IProfileStore store, ILogService log,
            IStorageTemperatureService storage = null, ThermalAlertService alert = null,
            AppSettings settings = null)
        {
            if (engine == null) throw new ArgumentNullException(nameof(engine));
            _engine = engine;
            _store = store;
            _log = log;
            _alert = alert;
            _settings = settings;

            SensorOptions = BuildSensorOptionsForEditor(storage);
            _thermalAlertEnabled = settings?.ThermalAlertEnabled ?? false;
            SyncAlertThresholdEdit();

            // K-22: the switch runs asynchronously, so the UI thread never waits on WMI or on the
            // poll worker. The button is disabled while a switch is in flight.
            _toggleBiosAutoCommand = new RelayCommand(() => _ = ToggleBiosAutoAsync(), () => !ModeSwitchBusy);
            ToggleBiosAutoCommand = _toggleBiosAutoCommand;
            CommitAlertThresholdCommand = new RelayCommand(CommitAlertThreshold);
            // The observer is independent of PWM ownership: preset switches stay clickable in
            // BIOS AUTO because they never touch a fan channel.
            SelectCpuSmartProfileCommand = new RelayCommand(
                param => SelectCpuSmartProfile(ParseCpuSmartProfile(param)));
            CommitCpuSmartCustomCommand = new RelayCommand(CommitCpuSmartCustom);
            SyncCpuSmartEdits();
            // Always executable: the safety switch must stay clickable even while BIOS AUTO
            // owns PWM, because engaging boost temporarily suspends that mode.
            _toggleBoostCommand = new RelayCommand(ToggleBoost);
            ToggleBoostCommand = _toggleBoostCommand;

            foreach (var fan in engine.Fans)
            {
                var editor = new FanEditorViewModel(fan.Id, engine, log, storage);
                editor.UserEdited += () => NotifyUserEdit();
                editor.TileAccepted += id => UpdateAcceptedFan(id);
                editor.TileRejected += _ => SyncGlobalPendingState();
                Tiles.Add(new FanTileViewModel(fan, editor));
            }

            engine.FanNameChanged += (_, id) => FanNameChanged?.Invoke(this, id);
            // COPY TO edits another tile's config; refresh that tile so its sliders and curve
            // do not keep showing the pre-copy values.
            engine.FanConfigChanged += (_, id) => UiDispatcher.Invoke(() =>
            {
                for (var i = 0; i < Tiles.Count; i++)
                    if (Tiles[i].Config.Id == id)
                    {
                        Tiles[i].Editor.UpdatePendingChanges();
                        Tiles[i].RefreshConfig();
                        NotifyUserEdit();
                        break;
                    }
            });
            if (_alert != null)
                _alert.AlertStateChanged += (_, _) => UiDispatcher.InvokeAsync(() =>
                {
                    OnPropertyChanged(nameof(ThermalAlertActive));
                    OnPropertyChanged(nameof(ThermalAlertStatusText));
                    BoostActive = _engine.IsEffectiveBoostActive;
                    OnPropertyChanged(nameof(AlertBoostActive));
                    OnPropertyChanged(nameof(EmergencyBoostButtonText));
                    OnPropertyChanged(nameof(BoostButtonToolTip));
                });

            _saveProfileCommand = new RelayCommand(SaveProfile, () => ProfilesEnabled);
            _loadProfileCommand = new RelayCommand(() => LoadProfile(), () => CanLoadProfile);
            _deleteProfileCommand = new RelayCommand(DeleteProfile, () => CanDeleteProfile);
            _exportProfileCommand = new RelayCommand(ExportProfile, () => ProfilesEnabled);
            _importProfileCommand = new RelayCommand(ImportProfile, () => ProfilesEnabled);
            SaveProfileCommand = _saveProfileCommand;
            LoadProfileCommand = _loadProfileCommand;
            DeleteProfileCommand = _deleteProfileCommand;
            ExportProfileCommand = _exportProfileCommand;
            ImportProfileCommand = _importProfileCommand;
            RefreshProfilesCommand = new RelayCommand(() => UiDispatcher.Invoke(RefreshProfiles));
            PollNowCommand = new RelayCommand(() =>
            {
                engine.PollNow();
                _log.User("Manual telemetry refresh requested.");
            });
            AcceptChangesCommand = new RelayCommand(AcceptChanges);
            DiscardChangesCommand = new RelayCommand(RejectChanges);

            // The engine already marshals this event to the UI dispatcher. No second Invoke.
            engine.TelemetryUpdated += (_, _) => RefreshTelemetry();
            RefreshProfiles();
            RefreshTelemetry();
            // Publish the initial mode so an already active BIOS AUTO locks profiles at startup.
            RaiseModeChanged();
        }

        /// <summary>CommandParameter parser: accepts "Fast", "balanced", numeric or null (Balanced).</summary>
        private static CpuSmartProfile ParseCpuSmartProfile(object parameter)
        {
            if (parameter is CpuSmartProfile profile) return profile;
            var text = parameter?.ToString();
            if (string.IsNullOrWhiteSpace(text)) return CpuSmartProfile.Balanced;
            return Enum.TryParse<CpuSmartProfile>(text.Trim(), ignoreCase: true, out var parsed)
                ? parsed
                : CpuSmartProfile.Balanced;
        }

        public static IReadOnlyList<ThermalSensorOption> BuildSensorOptionsForEditor(
            IStorageTemperatureService storage)
        {
            var options = new List<ThermalSensorOption>
            {
                new ThermalSensorOption
                {
                    Id = SensorId.CpuCore, Label = "CPU Core",
                    ToolTip = "Live processor package die temperature (DTS via PawnIO). Requires PawnIO driver."
                },
                new ThermalSensorOption
                {
                    Id = SensorId.GpuCore, Label = "GPU Core",
                    ToolTip = "Live graphics card core temperature."
                },
                new ThermalSensorOption
                {
                    Id = SensorId.CpuAmbient1, Label = "MB: CPU Zone",
                    ToolTip = "Motherboard temperature near the processor socket (not CPU core temperature)."
                },
                new ThermalSensorOption
                {
                    Id = SensorId.Ambient2, Label = "MB: Case Amb",
                    ToolTip = "Internal case temperature inside the PC."
                },
                new ThermalSensorOption
                {
                    Id = SensorId.GpuSystem, Label = "MB: GPU Zone",
                    ToolTip = "Motherboard temperature near the graphics card slot (not GPU core temperature)."
                },
                new ThermalSensorOption
                {
                    Id = SensorId.MaxAll, Label = "MAX / All",
                    ToolTip = "Uses the hottest of all available temperature sensors."
                },
                new ThermalSensorOption
                {
                    Id = SensorId.CpuSmart, Label = "CPU: Smart Zone",
                    ToolTip = "Estimated processor-zone temperature: the motherboard CPU-zone sensor plus smoothed CPU load and clock (virtual, driverless).\nCompensates the board sensor's slow reaction to sustained CPU load. TEMP ALERT always watches the physical sensor."
                },
                // Appended after CPU: Smart Zone so every pre-existing option index stays valid.
                new ThermalSensorOption
                {
                    Id = SensorId.CpuCoreMax, Label = "CPU Core Max",
                    ToolTip = "Live temperature of the hottest CPU core (each core's own digital thermal sensor, read via PawnIO). Requires PawnIO driver."
                }
            };

            var readings = storage?.CachedReadings;
            if (readings != null)
            {
                for (var i = 0; i < readings.Count; i++)
                {
                    var reading = readings[i];
                    if (reading == null || reading.Index < 0 ||
                        reading.Index >= SensorIdExtensions.MaxDriveCount) continue;
                    var bus = reading.Label != null &&
                              reading.Label.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "NVMe"
                        : "DRIVE";
                    options.Add(new ThermalSensorOption
                    {
                        Id = SensorIdExtensions.ForDrive(reading.Index),
                        Label = $"{bus} {reading.Index} ({ShortDriveModel(reading.Label)})",
                        ToolTip = "Live storage drive temperature, in degrees Celsius."
                    });
                }
            }
            return options;
        }

        /// <summary>Compact model token for the sensor dropdown; the full label stays in ToolTip.</summary>
        private static string ShortDriveModel(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return "Storage";

            var raw = label;
            var paren = raw.IndexOf('(');
            if (paren > 0) raw = raw.Substring(0, paren);

            var parts = raw.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var keep = new List<string>(parts.Length);
            for (var i = 0; i < parts.Length; i++)
            {
                var token = parts[i].Trim(',', '-');
                if (token.Length == 0) continue;
                if (token.Equals("SSD", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("NVMe", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("SATA", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("HDD", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("Physical", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("drive", StringComparison.OrdinalIgnoreCase)) continue;
                if (token.EndsWith("GB", StringComparison.OrdinalIgnoreCase) ||
                    token.EndsWith("TB", StringComparison.OrdinalIgnoreCase)) continue;
                keep.Add(token);
            }

            var model = keep.Count > 0 ? string.Join(" ", keep) : "Storage";
            return model.Length <= 18 ? model : model.Substring(0, 18).TrimEnd();
        }

        public static string SensorName(SensorId id)
        {
            if (id.IsDrive()) return $"Physical drive {id.DriveIndex()}";
            return id switch
            {
                SensorId.CpuCore => "CPU Core",
                SensorId.CpuCoreMax => "CPU Core Max",
                SensorId.GpuCore => "GPU Core",
                SensorId.CpuSmart => "CPU: Smart Zone",
                SensorId.CpuAmbient1 => "MB: CPU Zone",
                SensorId.Ambient2 => "MB: Case Ambient",
                SensorId.GpuSystem => "MB: GPU Zone",
                SensorId.MaxAll => "MAX of all sensors",
                _ => id.ToString()
            };
        }

        // ---- Per-tick change detection -----------------------------------------------------
        // A steady telemetry tick (same temperatures, same boost state) must cost a few
        // compares - not a rebuilt CPU SMART tooltip, a formatted alert status string and a
        // batch of PropertyChanged calls that end in identical values.
        private CpuSmartSnapshot _lastSmartSnapshot;
        private bool _haveSmartSnapshot;
        private bool _lastEffectiveBoost;
        private bool _lastManualBoost;
        private bool _lastAlertBoost;
        private int _lastBoostPercent = -1;
        private bool _lastAlertEnabled;
        private bool _lastAlertActive;
        private bool _lastAlertPumpFailure;
        private int _lastAlertMaxC = int.MinValue;

        // Header strip formatted-text cache: the raw sensor value drives the rebuild, so a
        // steady telemetry tick formats no string at all.
        private (int Value, string Text) _gpuCoreTextCache = (-1, "-- °C");
        private (int Value, string Text) _cpuCoreTextCache = (-1, "-- °C");
        private (int Value, string Text) _cpuTextCache = (-1, "-- °C");
        private (int Value, string Text) _gpuTextCache = (-1, "-- °C");
        private (int Value, string Text) _chassisTextCache = (-1, "-- °C");
        private (int Value, string Text) _smartTextCache = (-1, "-- °C");

        private static bool SmartSnapshotMainFieldsChanged(in CpuSmartSnapshot a, in CpuSmartSnapshot b)
            => a.MbCpuC != b.MbCpuC || a.MbCaseC != b.MbCaseC || a.BoostC != b.BoostC ||
               a.SmartTempC != b.SmartTempC || a.Profile != b.Profile;

        /// <summary>
        /// Below-threshold drift the tooltip can safely ignore between rebuilds: a couple of
        /// MHz or one load step would otherwise allocate a new string and notify the binding
        /// on every poll tick. The drift is measured against the last <em>rebuilt</em> snapshot,
        /// so a slow cumulative move still refreshes once it crosses either bound.
        /// </summary>
        private static bool SmartSnapshotDriftExceeded(in CpuSmartSnapshot a, in CpuSmartSnapshot b)
            => Math.Abs(a.ClockMhz - b.ClockMhz) >= 150 || Math.Abs(a.LoadPercent - b.LoadPercent) >= 5;

        /// <summary>
        /// Rebuilds the CPU SMART tooltip and remembers the snapshot it was built from, so the
        /// steady-tick compare in <see cref="RefreshTelemetry"/> works against the visible text.
        /// </summary>
        private void PublishSmartSnapshot(in CpuSmartSnapshot snapshot)
        {
            _lastSmartSnapshot = snapshot;
            _haveSmartSnapshot = true;
            SmartCpuToolTip = BuildSmartCpuToolTip(in snapshot);
        }

        private void RefreshTelemetry()
        {
            // PumpStatus and the sensor text properties are initialized at construction, so a
            // telemetry event arriving before the first poll can never dereference null state.
            if (_engine == null || PumpStatus == null) return;
            PumpStatus.Update(_engine.PumpRunning, _engine.PumpStatusRead);
            GpuCoreTemperatureText = SensorTemperatureText(SensorId.GpuCore, ref _gpuCoreTextCache);
            CpuCoreDieTemperatureText = SensorTemperatureText(SensorId.CpuCore, ref _cpuCoreTextCache);
            CpuTemperatureText = SensorTemperatureText(SensorId.CpuAmbient1, ref _cpuTextCache);
            GpuTemperatureText = SensorTemperatureText(SensorId.GpuSystem, ref _gpuTextCache);
            ChassisTemperatureText = SensorTemperatureText(SensorId.Ambient2, ref _chassisTextCache);
            SmartCpuTemperatureText = _engine.TryGetLiveCpuSmartTemperature(out var smartTemp)
                ? CachedTemperatureText(ref _smartTextCache, smartTemp)
                : CachedTemperatureText(ref _smartTextCache, -1);

            // CPU SMART tooltip: the five main fields always rebuild it (and notify the
            // AutomationProperties.HelpText binding). A clock/load-only tick below the drift
            // bounds keeps the previous text - no allocation, no PropertyChanged - while a
            // cumulative move past 150 MHz / 5 % refreshes it once. Hovering the card always
            // force-refreshes through RefreshSmartToolTip().
            var snapshot = _engine.GetCpuSmartSnapshot();
            if (!_haveSmartSnapshot ||
                SmartSnapshotMainFieldsChanged(in snapshot, in _lastSmartSnapshot) ||
                SmartSnapshotDriftExceeded(in snapshot, in _lastSmartSnapshot))
            {
                PublishSmartSnapshot(in snapshot);
            }

            // Boost mirror: the seven notifications only fire on a real state or ramp change.
            var effective = _engine.IsEffectiveBoostActive;
            var manual = _engine.ManualBoostActive;
            var alert = _engine.AlertBoostActive;
            if (effective != _lastEffectiveBoost || manual != _lastManualBoost || alert != _lastAlertBoost)
            {
                _lastEffectiveBoost = effective;
                _lastManualBoost = manual;
                _lastAlertBoost = alert;
                // The guarded setter raises the full dependent set when the bool flipped; the
                // two extra notifications cover a source swap that left "effective" unchanged.
                BoostActive = effective;
                OnPropertyChanged(nameof(ManualBoostActive));
                OnPropertyChanged(nameof(AlertBoostActive));
                OnPropertyChanged(nameof(EmergencyBoostButtonText));
                OnPropertyChanged(nameof(BoostButtonToolTip));
            }
            var percent = _engine.BoostPercent;
            if (percent != _lastBoostPercent)
            {
                _lastBoostPercent = percent;
                OnPropertyChanged(nameof(BoostPercentText));
                OnPropertyChanged(nameof(EmergencyBoostButtonText));
            }

            // TEMP ALERT status: compared on its four raw inputs so the steady tick formats
            // no string at all.
            var alertEnabled = ThermalAlertEnabled;
            var alertActive = _alert != null && _alert.AlertActive;
            var pumpFailure = _alert != null && _alert.PumpFailure;
            var alertMax = _alert?.MaxTemperatureC ?? -1;
            if (alertEnabled != _lastAlertEnabled || alertActive != _lastAlertActive ||
                pumpFailure != _lastAlertPumpFailure || alertMax != _lastAlertMaxC)
            {
                _lastAlertEnabled = alertEnabled;
                _lastAlertActive = alertActive;
                _lastAlertPumpFailure = pumpFailure;
                _lastAlertMaxC = alertMax;
                OnPropertyChanged(nameof(ThermalAlertStatusText));
            }

            for (var i = 0; i < Tiles.Count; i++)
            {
                var tile = Tiles[i];
                if (_engine.TryGetTelemetry(tile.Config.Id, out var t)) tile.Apply(t);
            }
        }

        private string SensorTemperatureText(SensorId sensor, ref (int Value, string Text) cache)
        {
            if (!_engine.TryGetLiveSensorTemperature(sensor, out var value)) value = -1;
            return CachedTemperatureText(ref cache, value);
        }

        /// <summary>
        /// Header text cache helper: an unchanged reading reuses the remembered string, so the
        /// steady tick allocates nothing and SetProperty never even sees a new value.
        /// </summary>
        private static string CachedTemperatureText(ref (int Value, string Text) cache, int value)
        {
            if (value < 0) value = -1;
            if (cache.Value == value) return cache.Text;
            cache.Value = value;
            cache.Text = value < 0 ? "-- °C" : value.ToString(CultureInfo.InvariantCulture) + " °C";
            return cache.Text;
        }

        /// <summary>
        /// Live hover text for the CPU SMART reading. The caller supplies the observer snapshot
        /// it already fetched for the change check; no extra snapshot call or hardware access
        /// happens on this path.
        /// </summary>
        private string BuildSmartCpuToolTip(in CpuSmartSnapshot snapshot)
        {
            var sb = new System.Text.StringBuilder(224);
            sb.Append("CPU: Smart Zone (estimated)\n");
            if (snapshot.SmartTempC < 0)
            {
                sb.Append("Awaits the first motherboard CPU-zone reading.");
                return sb.ToString();
            }

            sb.Append("Estimate: ").Append(snapshot.SmartTempC).Append(" °C\n");
            sb.Append("MB CPU Zone: ").Append(snapshot.MbCpuC).Append(" °C\n");
            sb.Append("Case: ").Append(snapshot.MbCaseC < 0
                ? "--"
                : snapshot.MbCaseC.ToString(CultureInfo.InvariantCulture)).Append(" °C\n");
            sb.Append("CPU load: ").Append(snapshot.LoadPercent < 0 ? "--" : snapshot.LoadPercent.ToString(
                CultureInfo.InvariantCulture)).Append(" %\n");
            sb.Append("CPU clock: ").Append(FormatCpuClockText(snapshot.ClockMhz)).Append('\n');
            sb.Append("Boost over MB: +").Append(snapshot.BoostC).Append(" °C\n");
            sb.Append("Profile: ").Append(snapshot.Profile);
            sb.Append("\nLead-Lag envelope: the estimate leads the motherboard CPU-zone reading while load builds, but never stacks a boost on top of an already heat-soaked board. TEMP ALERT always watches the physical sensor.");
            return sb.ToString();
        }

        /// <summary>
        /// Tooltip clock formatter: MHz below 1 GHz, otherwise two-decimal GHz so the real
        /// Turbo frequency (e.g. 4688 MHz -> "4.69 GHz") reads naturally at a glance.
        /// </summary>
        private static string FormatCpuClockText(int clockMhz)
        {
            if (clockMhz < 0) return "--";
            if (clockMhz >= 1000)
                return (clockMhz / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " GHz";
            return clockMhz.ToString(CultureInfo.InvariantCulture) + " MHz";
        }

        /// <summary>
        /// Hover hook for the CPU SMART card: always rebuild the tooltip from the live observer
        /// snapshot so the exact MHz and load % are shown, even when the per-tick change
        /// detection deliberately skipped a below-threshold drift.
        /// </summary>
        public void RefreshSmartToolTip()
        {
            if (_engine == null) return;
            PublishSmartSnapshot(_engine.GetCpuSmartSnapshot());
        }

        public void RefreshConfig()
        {
            foreach (var tile in Tiles) tile.RefreshConfig();
            RaiseModeChanged();
        }

        /// <summary>Headless test hook: one synchronous telemetry pass without any dispatcher.</summary>
        internal void RefreshTelemetryForTests() => RefreshTelemetry();

        private void RaiseModeChanged()
        {
            OnPropertyChanged(nameof(BiosAutoActive));
            OnPropertyChanged(nameof(TilesEnabled));
            OnPropertyChanged(nameof(ProfilesEnabled));
            OnPropertyChanged(nameof(CanDeleteProfile));
            OnPropertyChanged(nameof(BiosAutoButtonText));
            OnPropertyChanged(nameof(BiosModeStatusText));
            OnPropertyChanged(nameof(BiosAutoButtonToolTip));
            OnPropertyChanged(nameof(BoostButtonToolTip));
            OnPropertyChanged(nameof(CanLoadProfile));
            _toggleBoostCommand?.NotifyCanExecuteChanged();
            _toggleBiosAutoCommand?.NotifyCanExecuteChanged();
            _saveProfileCommand?.NotifyCanExecuteChanged();
            _loadProfileCommand?.NotifyCanExecuteChanged();
            _deleteProfileCommand?.NotifyCanExecuteChanged();
            _exportProfileCommand?.NotifyCanExecuteChanged();
            _importProfileCommand?.NotifyCanExecuteChanged();

            var active = BiosAutoActive;
            if (_lastBiosAutoActive == active) return;
            _lastBiosAutoActive = active;
            EngineModeChanged?.Invoke(this, EventArgs.Empty);
        }

        private static bool IsNoneProfile(string name)
            => string.IsNullOrWhiteSpace(name) ||
               string.Equals(name.Trim(), "none", StringComparison.OrdinalIgnoreCase);

        /// <summary>Reserved labels and deleted files must never appear as selectable profiles.</summary>
        private bool IsSavedProfile(string name)
        {
            var label = NormalizeProfileLabel(name);
            return !IsNoneProfile(label) &&
                   Profiles.Any(p => string.Equals(p, label, StringComparison.OrdinalIgnoreCase));
        }

        private void RefreshProfiles()
        {
            // The store is the only source of dropdown items. Never re-inject an active,
            // selected or deleted label: that is how removed files stayed visible in the list.
            var selected = FindProfile(_selectedProfile);
            Profiles.Clear();
            foreach (var name in _store.List().Where(n => !IsNoneProfile(n) &&
                         !string.Equals(n, LegacyAutoProfileName, StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(n, CustomProfileName, StringComparison.OrdinalIgnoreCase)))
                Profiles.Add(name);
            SetSelectedProfileSilently(selected);
        }

        private string FindProfile(string name)
            => Profiles.FirstOrDefault(p => string.Equals(p, name?.Trim(), StringComparison.OrdinalIgnoreCase));

        private static string NormalizeProfileLabel(string label)
        {
            var trimmed = label?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) ||
                string.Equals(trimmed, LegacyAutoProfileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, CustomProfileName, StringComparison.OrdinalIgnoreCase))
                return NoneProfileName;
            return trimmed;
        }

        private void SetActiveProfile(string label)
        {
            // "none" stays in the status bar/tray only; the combo lists saved files alone.
            _activeProfileLabel = NormalizeProfileLabel(label);
        }

        /// <summary>Updates the combo without invoking the view's user-selection handler.</summary>
        private void SetSelectedProfileSilently(string name)
        {
            var visible = FindProfile(name);
            IsSettingProfileProgrammatically = true;
            try
            {
                _selectedProfile = visible;
                OnPropertyChanged(nameof(SelectedProfile));
            }
            finally { IsSettingProfileProgrammatically = false; }
            OnPropertyChanged(nameof(CanLoadProfile));
            OnPropertyChanged(nameof(CanDeleteProfile));
            _loadProfileCommand?.NotifyCanExecuteChanged();
            _deleteProfileCommand?.NotifyCanExecuteChanged();
            _exportProfileCommand?.NotifyCanExecuteChanged();
            _importProfileCommand?.NotifyCanExecuteChanged();
        }

        /// <summary>
        /// One global switch. It never enters the ACCEPT/DISCARD dirty state: the hardware mode is
        /// applied at once, while telemetry keeps updating the locked tiles. Button entry point:
        /// asynchronous (K-22), so the UI thread never waits on WMI or on the poll worker.
        /// </summary>
        private Task ToggleBiosAutoAsync() => SwitchBiosAutoAsync(!_engine.BiosAuto);

        /// <summary>
        /// Fire-and-forget wrapper for the two UI entry points (button, tray). The switch runs
        /// asynchronously, so a fault would otherwise surface only as an unobserved task exception:
        /// it is logged here instead. The busy state itself is always cleared by
        /// <see cref="SetBiosAutoAsync"/>.
        /// </summary>
        private async Task SwitchBiosAutoAsync(bool enable)
        {
            try
            {
                await SetBiosAutoAsync(enable);
            }
            catch (Exception ex)
            {
                _log?.Error($"BIOS AUTO switch failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Manual control of the safety switch. BIOS AUTO does not disable it: the engine
        /// suspends that mode with the mandatory pre-load sequence while boost is effective.
        /// </summary>
        private void ToggleBoost()
        {
            _engine.SetManualBoost(!_engine.ManualBoostActive);
            BoostActive = _engine.IsEffectiveBoostActive;
            OnPropertyChanged(nameof(ManualBoostActive));
            OnPropertyChanged(nameof(IsEffectiveBoostActive));
            OnPropertyChanged(nameof(EmergencyBoostButtonText));
            OnPropertyChanged(nameof(BoostButtonToolTip));
        }

        /// <summary>
        /// Synchronous global switch, kept for tests and non-UI callers: it blocks until the switch
        /// is complete. The button and the tray use the asynchronous <see cref="SetBiosAutoAsync"/>.
        /// </summary>
        public void SetBiosAuto(bool enable)
        {
            if (BiosAutoActive == enable) return;
            _engine.SetBiosAuto(enable);
            // Locking the tab cannot leave edits stranded behind disabled ACCEPT/DISCARD buttons.
            if (enable && HasPendingChanges) AcceptChangesCore(keepProfile: false);
            RefreshConfig();
            _log.User(enable
                ? "BIOS AUTO ON - all fans released to firmware control, tiles and profiles locked, telemetry still live."
                : "BIOS AUTO OFF - live PWM curves resumed, tiles and profiles unlocked.");
        }

        /// <summary>
        /// Asynchronous MANUAL PWM / BIOS AUTO switch for the UI (K-22). The hardware work - the
        /// WMI mode writes and waiting for the poll worker - runs off the UI thread through
        /// <see cref="FanCurveEngine.SetBiosAutoAsync"/>; this method only flips the busy state
        /// and the bindings before and after, so a click never freezes the window.
        /// </summary>
        public async Task SetBiosAutoAsync(bool enable)
        {
            if (ModeSwitchBusy || BiosAutoActive == enable) return;

            ModeSwitchBusy = true;
            try
            {
                // Awaited without ConfigureAwait(false): the engine finishes on a worker thread
                // and the view-model updates below must run back on the UI thread.
                await _engine.SetBiosAutoAsync(enable);
                // Locking the tab cannot leave edits stranded behind disabled ACCEPT/DISCARD buttons.
                if (enable && HasPendingChanges) AcceptChangesCore(keepProfile: false);
                RefreshConfig();
                _log?.User(enable
                    ? "BIOS AUTO ON - all fans released to firmware control, tiles and profiles locked, telemetry still live."
                    : "BIOS AUTO OFF - live PWM curves resumed, tiles and profiles unlocked.");
            }
            finally
            {
                ModeSwitchBusy = false;
                _toggleBiosAutoCommand.NotifyCanExecuteChanged();
            }
        }

        /// <summary>
        /// Tray entry point for MANUAL PWM / BIOS AUTO. It shares the asynchronous switch and the
        /// pending-edit handling of <see cref="SetBiosAutoAsync"/> with the main-window button, so a
        /// tray click never blocks the UI thread either.
        /// </summary>
        public void SetBiosAutoFromTray(bool enable) => _ = SwitchBiosAutoAsync(enable);

        private void SaveProfile()
        {
            if (BiosAutoActive)
            {
                _log.User("Thermal profiles are locked while BIOS AUTO is on; switch to Manual PWM first.");
                return;
            }
            var name = string.IsNullOrWhiteSpace(ProfileName) ? $"THERMAL_{DateTime.Now:yyyyMMdd_HHmmss}" : ProfileName.Trim();
            if (string.Equals(name, LegacyAutoProfileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, CustomProfileName, StringComparison.OrdinalIgnoreCase))
            {
                _log.User("AUTO and custom are reserved labels and cannot be saved over.");
                return;
            }
            ProfileName = name;
            _store.Save(name, _engine.CaptureProfile(name));
            RefreshProfiles();
            SetSelectedProfileSilently(name);
            ActiveProfileChanged?.Invoke(this, name);
            AcceptChangesCore(keepProfile: true);
            _log.User($"Thermal profile saved: profiles\\thermals\\{name}.json");
        }

        /// <summary>Writes the live engine state to a user-selected JSON file.</summary>
        private void ExportProfile()
        {
            if (BiosAutoActive)
            {
                _log.User("Thermal profiles are locked while BIOS AUTO is on; switch to Manual PWM first.");
                return;
            }
            var name = string.IsNullOrWhiteSpace(ProfileName)
                ? $"THERMAL_{DateTime.Now:yyyyMMdd_HHmmss}"
                : ProfileName.Trim();
            var path = ProfileTransfer.PickExportPath("thermals", name);
            if (string.IsNullOrWhiteSpace(path))
            {
                _log.User("Thermal profile export cancelled.");
                return;
            }
            if (!ProfileTransfer.TryWrite(path, _engine.CaptureProfile(name), out var error))
            {
                _log.User($"Thermal profile export failed: {error}");
                return;
            }
            _log.User($"Thermal profile exported: {path}");
        }

        /// <summary>Validates, stores and immediately activates an imported JSON profile.</summary>
        private void ImportProfile()
        {
            if (BiosAutoActive)
            {
                _log.User("Thermal profiles are locked while BIOS AUTO is on; switch to Manual PWM first.");
                return;
            }
            var path = ProfileTransfer.PickImportPath("thermals");
            if (string.IsNullOrWhiteSpace(path))
            {
                _log.User("Thermal profile import cancelled.");
                return;
            }
            if (!ProfileTransfer.TryReadText(path, out var json, out var error) ||
                !ProfileTransfer.TryParseThermalProfile(json, out var profile, out error))
            {
                _log.User($"Thermal profile import failed: {error}");
                return;
            }

            _store.Save(profile.Name, profile);
            RefreshProfiles();
            SetSelectedProfileSilently(profile.Name);
            _engine.ApplyProfile(profile);
            RefreshConfig();
            ProfileName = profile.Name;
            SetActiveProfile(profile.Name);
            ActiveProfileChanged?.Invoke(this, profile.Name);
            AcceptChangesCore(keepProfile: true);
            _log.User($"Thermal profile imported: {profile.Name}.");
        }

        /// <summary>
        /// Tray entry point: selects, activates and immediately accepts a saved thermal profile.
        /// Tray choices never leave the THERMALS tab dirty or hold the ACCEPT button active.
        /// </summary>
        public void LoadProfileByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || BiosAutoActive || FindProfile(name) == null) return;
            SetSelectedProfileSilently(name.Trim());
            LoadProfile(acceptImmediately: true);
        }

        private void LoadProfile(bool acceptImmediately = false)
        {
            if (BiosAutoActive)
            {
                _log.User("Thermal profiles are locked while BIOS AUTO is on; switch to Manual PWM first.");
                return;
            }
            var name = SelectedProfile;
            if (string.IsNullOrWhiteSpace(name) || FindProfile(name) == null) return;

            var profile = _store.Load<ThermalProfile>(name);
            if (profile == null)
            {
                _log.User($"Thermal profile not found: {name}");
                RefreshProfiles();
                return;
            }

            _engine.ApplyProfile(profile);
            RefreshConfig();
            ProfileName = profile.Name;
            SetActiveProfile(profile.Name);
            ActiveProfileChanged?.Invoke(this, profile.Name);
            if (acceptImmediately)
            {
                // Accept the loaded curve as the new baseline and persist its name; no ACCEPT
                // prompt may remain pending after a tray selection.
                AcceptChangesCore(keepProfile: true);
                _log.User($"Tray: thermal profile {profile.Name} applied and accepted.");
            }
            else
            {
                NotifyUserEdit();
                _log.User($"Thermal profile loaded: {profile.Name}.");
            }
        }

        /// <summary>Captures the state restored from config at startup.</summary>
        public void ResetBaseline() => ResetBaselineCore(null);

        /// <summary>Captures a known profile label as the accepted baseline.</summary>
        public void ResetBaseline(string acceptedProfileName) => ResetBaselineCore(acceptedProfileName);

        private void ResetBaselineCore(string acceptedProfileName)
        {
            _acceptedProfileName = NormalizeProfileLabel(acceptedProfileName);
            SetActiveProfile(_acceptedProfileName);
            SetSelectedProfileSilently(_acceptedProfileName);
            _acceptedSnapshot = _engine.CaptureProfile(_acceptedProfileName);
            for (var i = 0; i < Tiles.Count; i++) Tiles[i].Editor.ResetBaseline();
            HasPendingChanges = false;
        }

        private void NotifyUserEdit() => SyncGlobalPendingState();

        private bool AnyTileDirty()
        {
            for (var i = 0; i < Tiles.Count; i++)
                if (Tiles[i].HasPendingChanges) return true;
            return false;
        }

        private void SyncGlobalPendingState() => HasPendingChanges = AnyTileDirty();

        /// <summary>
        /// Global ACCEPT folds each accepted tile into the module baseline for future DISCARDs,
        /// including the accepted CustomName, and persists that label to config.json.
        /// </summary>
        private void UpdateAcceptedFan(FanId id)
        {
            if (_acceptedSnapshot?.Fans == null) return;
            var accepted = _engine.Get(id)?.Clone();
            if (accepted == null) return;
            for (var i = 0; i < _acceptedSnapshot.Fans.Count; i++)
                if (_acceptedSnapshot.Fans[i].Id == id)
                {
                    _acceptedSnapshot.Fans[i] = accepted;
                    break;
                }
            FanNameAccepted?.Invoke(this, id);
            SyncGlobalPendingState();
        }

        public void AcceptChanges() => AcceptChangesCore(keepProfile: false);

        private void AcceptChangesCore(bool keepProfile)
        {
            var wasDirty = HasPendingChanges;
            var acceptedTiles = 0;
            for (var i = 0; i < Tiles.Count; i++)
                if (Tiles[i].HasPendingChanges)
                {
                    Tiles[i].Editor.AcceptChanges();
                    acceptedTiles++;
                }
            string label;
            if (keepProfile && !string.IsNullOrWhiteSpace(ProfileName))
            {
                label = ProfileName.Trim();
            }
            else if (!wasDirty)
            {
                label = _acceptedProfileName;
            }
            else if (!IsNoneProfile(_activeProfileLabel))
            {
                // Selecting a saved profile loads it live; ACCEPT must keep that name
                // instead of inventing a "custom" profile.
                label = _activeProfileLabel;
            }
            else
            {
                // An accepted live curve has no saved profile. "none" belongs to the status
                // bar only, so the combo stays empty.
                label = NoneProfileName;
            }

            ResetBaselineCore(label);
            // Tray/profile accept may apply names without an intermediate dirty tile; persist
            // those labels too. Normal accepts already persisted them from UpdateAcceptedFan.
            if (acceptedTiles == 0)
                for (var i = 0; i < Tiles.Count; i++) FanNameAccepted?.Invoke(this, Tiles[i].Config.Id);
            if (!wasDirty && !keepProfile) return;

            SetSelectedProfileSilently(label);
            ActiveProfileChanged?.Invoke(this, label);
            ChangesAccepted?.Invoke(this, label);
            _log.User($"Thermal changes accepted ({label}).");
        }

        public void RejectChanges()
        {
            if (_acceptedSnapshot == null) return;

            // BIOS AUTO is an immediate switch, never part of ACCEPT/DISCARD. Restore only the
            // fan configuration and keep whichever global mode the user selected with the toggle.
            _engine.ApplyProfile(_acceptedSnapshot);
            foreach (var tile in Tiles) tile.Editor.ResetBaseline();
            RefreshConfig();
            ProfileName = _acceptedProfileName == "none" ? string.Empty : _acceptedProfileName;
            SetSelectedProfileSilently(_acceptedProfileName);
            ActiveProfileChanged?.Invoke(this, _acceptedProfileName);
            // FanCurveEngine.ApplyProfile raised FanNameChanged for all three channels, so
            // SENSORS labels and fan-group tooltips already show the restored accepted names.
            HasPendingChanges = false;
            _log.User("Thermal changes discarded - last accepted state restored.");
        }

        private void DeleteProfile()
        {
            var name = SelectedProfile;
            if (!CanDeleteProfile)
            {
                _log.User("Select a saved thermal profile to delete; the list cannot be changed while BIOS AUTO is on.");
                return;
            }
            if (!ProfileDialogs.ConfirmDelete("thermal profile", name)) return;

            _store.Delete(name);
            UiDispatcher.Invoke(() =>
            {
                var wasActive = string.Equals(_activeProfileLabel, name, StringComparison.OrdinalIgnoreCase);
                if (wasActive) SetActiveProfile(NoneProfileName);
                if (string.Equals(_acceptedProfileName, name, StringComparison.OrdinalIgnoreCase))
                    _acceptedProfileName = NoneProfileName;
                if (string.Equals(ProfileName, name, StringComparison.OrdinalIgnoreCase)) ProfileName = string.Empty;

                // Refresh from the store only: a deleted file must not be resurrected by the old
                // selection or active label, and clearing the combo never applies a profile.
                RefreshProfiles();
                if (wasActive) ActiveProfileChanged?.Invoke(this, NoneProfileName);
            });
            _log.User($"Thermal profile deleted: {name}");
        }
    }

}
