using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    /// <summary>
    /// One fixed RECENT swatch slot. Empty slots are real UI rows so the grid never reflows when
    /// the history grows from zero to five colours.
    /// </summary>
    public sealed class RecentColorSlot
    {
        public RecentColorSlot(PaletteColor color) => Color = color;

        public PaletteColor Color { get; }
        public bool IsFilled => Color != null;
        public Brush Brush => Color?.Brush ?? Brushes.Transparent;
        public string Hex => Color?.Hex ?? "Empty recent color slot";
    }

    public sealed class LedViewModel : ObservableObject, IEditableModuleViewModel
    {
        public string Title => "LEDS";
        public string Tagline => "ZONE LIGHTING / COLOR / MASTER BRIGHTNESS";

        /// <summary>True when the host is not a supported Aurora R7: the tab is disabled and
        /// every hardware write is a no-op. Set once by App at startup.</summary>
        public bool IsWriteLocked { get; private set; }

        public void SetWriteLock(bool locked)
        {
            if (IsWriteLocked == locked) return;
            IsWriteLocked = locked;
            OnPropertyChanged(nameof(IsWriteLocked));
        }

        /// <summary>Shipped profile with no JSON file. It cannot be overwritten or deleted.</summary>
        public const string BuiltInDefaultProfileName = "ALIENWARE DEFAULT";

        public event EventHandler<string> ActiveProfileChanged;
        public event EventHandler<byte> TrayBrightnessChanged;
        public event EventHandler PendingChangesChanged;
        public event EventHandler<string> ChangesAccepted;
        /// <summary>Raised when the live gamma toggle must be persisted without accepting zone edits.</summary>
        public event EventHandler GammaSettingChanged;
        /// <summary>Raised when the reactive brightness toggle must be applied and persisted at once.</summary>
        public event EventHandler ThermalLuminanceSettingChanged;

        /// <summary>True while the view model is updating the profile combo programmatically.</summary>
        public bool IsSettingProfileProgrammatically { get; private set; }

        private LedProfile _acceptedSnapshot;
        private string _acceptedFingerprint = string.Empty;
        private string _acceptedProfileName = "none";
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

        private readonly LedControllerService _led;
        private readonly IProfileStore _store;
        private readonly ILogService _log;
        private readonly AppSettings _settings;
        private LedZone _selectedMask = LedZone.AlienHead;

        public ObservableCollection<ZoneViewModel> Zones { get; } = new ObservableCollection<ZoneViewModel>();
        public IReadOnlyList<PaletteColor> Palette => ColorPalette.Colors;
        public ObservableCollection<RecentColorSlot> RecentColors { get; } = new ObservableCollection<RecentColorSlot>();
        public ObservableCollection<string> Profiles { get; } = new ObservableCollection<string>();

        private string _profileName = "Aurora Warm";
        public string ProfileName
        {
            get => _profileName;
            set
            {
                if (!SetProperty(ref _profileName, value)) return;
                OnPropertyChanged(nameof(CanDeleteProfile));
                _saveProfileCommand?.NotifyCanExecuteChanged();
                _exportProfileCommand?.NotifyCanExecuteChanged();
            }
        }

        /// <summary>Saved profiles and the code-only factory profile can be applied.</summary>
        public bool CanLoadProfile => IsSavedProfile(SelectedProfile) || IsBuiltInProfile(SelectedProfile);

        /// <summary>Only a saved profile that is still in the list can be deleted.</summary>
        public bool CanDeleteProfile => IsSavedProfile(SelectedProfile);

        private readonly RelayCommand _saveProfileCommand;
        private readonly RelayCommand _loadProfileCommand;
        private readonly RelayCommand _deleteProfileCommand;
        private readonly RelayCommand _exportProfileCommand;
        private readonly RelayCommand _importProfileCommand;

        public string DeleteProfileToolTip => CanDeleteProfile
            ? "Delete the selected saved LED profile."
            : "Select a saved LED profile. ALIENWARE DEFAULT is built in and cannot be deleted.";

        public static bool IsBuiltInProfile(string name)
            => string.Equals((name ?? string.Empty).Trim(), BuiltInDefaultProfileName, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Built-in classic cyan lighting theme with full brightness and no color correction.
        /// </summary>
        public static LedProfile CreateBuiltInDefaultProfile() => new LedProfile
        {
            Name = BuiltInDefaultProfileName,
            SavedAt = DateTime.Now,
            Gamma = false,
            ThermalLuminanceEnabled = false,
            GlobalBrightnessStep = LedControllerService.MaxBrightnessStep,
            Zones = new List<LedZoneState>
            {
                new LedZoneState { Zone = LedZone.AlienHead, R = 0, G = 255, B = 255,
                    BrightnessStep = LedControllerService.MaxBrightnessStep, Enabled = true },
                new LedZoneState { Zone = LedZone.Left, R = 0, G = 255, B = 255,
                    BrightnessStep = LedControllerService.MaxBrightnessStep, Enabled = true },
                new LedZoneState { Zone = LedZone.Right, R = 0, G = 255, B = 255,
                    BrightnessStep = LedControllerService.MaxBrightnessStep, Enabled = true }
            }
        };

        /// <summary>Active profile shown directly in the dropdown, including live "custom" state.</summary>
        private string _activeProfileLabel = "none";

        private string _selectedProfile;
        public string SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                if (!SetProperty(ref _selectedProfile, value))
                {
                    // Re-picking the already selected profile after a live colour edit must apply it
                    // again. The view also handles this on DropDownClosed for user clicks.
                    if (!IsSettingProfileProgrammatically && !string.IsNullOrWhiteSpace(value) && HasPendingChanges)
                        LoadProfile();
                    return;
                }
                if (string.IsNullOrWhiteSpace(value)) return;
                // The view applies the profile on selection; this only keeps the name field in sync.
                ProfileName = value;
                OnPropertyChanged(nameof(CanLoadProfile));
                OnPropertyChanged(nameof(CanDeleteProfile));
                OnPropertyChanged(nameof(DeleteProfileToolTip));
                _loadProfileCommand?.NotifyCanExecuteChanged();
                _deleteProfileCommand?.NotifyCanExecuteChanged();
                _exportProfileCommand?.NotifyCanExecuteChanged();
                _log?.Info($"LED profile selected: {value}");
            }
        }

        private byte _globalBrightnessStep = 15;
        public byte GlobalBrightnessStep
        {
            get => _globalBrightnessStep;
            set
            {
                if (SetProperty(ref _globalBrightnessStep, value))
                    OnPropertyChanged(nameof(GlobalBrightnessPercentText));
            }
        }

        public string GlobalBrightnessPercentText => $"{LedControllerService.StepToPercent(GlobalBrightnessStep)}%";

        public string GlobalBrightnessToolTip =>
            $"ALL ZONES - ~{LedControllerService.StepToPercent(GlobalBrightnessStep)}%\n" +
            "Sets every LED zone to this brightness.";

        private bool _fadeEnabled;
        public bool FadeEnabled
        {
            get => _fadeEnabled;
            set => SetProperty(ref _fadeEnabled, value);
        }

        private int _fadeSteps = 25;
        public int FadeSteps
        {
            get => _fadeSteps;
            set => SetProperty(ref _fadeSteps, value);
        }

        /// <summary>Live gamma toggle: re-sends zone colours immediately and saves only this setting.</summary>
        public bool GammaCorrection
        {
            get => _settings.GammaCorrection;
            set
            {
                if (value == _settings.GammaCorrection) return;
                _settings.GammaCorrection = value;
                _led.SetGamma(value);
                OnPropertyChanged(nameof(GammaCorrection));
                NotifyUserEdit();
                GammaSettingChanged?.Invoke(this, EventArgs.Empty);
                _log.User($"Gamma 2.2 {(value ? "enabled" : "disabled")} and reapplied to LEDs.");
            }
        }

        /// <summary>
        /// Reactive brightness toggle: keeps the chosen RGB hue and scales intensity with the
        /// hotter of CPU/Amb1 and GPU/System. Persists immediately like GAMMA 2.2. TEMP ALERT
        /// overrides it while active.
        /// </summary>
        public bool ThermalLuminanceEnabled
        {
            get => _settings.ThermalLuminanceEnabled;
            set
            {
                if (value == _settings.ThermalLuminanceEnabled) return;
                _settings.ThermalLuminanceEnabled = value;
                _led.SetThermalLuminance(value);
                OnPropertyChanged(nameof(ThermalLuminanceEnabled));
                NotifyUserEdit();
                ThermalLuminanceSettingChanged?.Invoke(this, EventArgs.Empty);
                _log.User($"Thermal luminance {(value ? "enabled" : "disabled")}.");
            }
        }

        public string SelectionSummary => $"SELECTED: {DescribeSelection(_selectedMask)}";

        private static string DescribeSelection(LedZone mask)
        {
            if (mask == LedZone.None) return "NONE";
            if (mask == LedZone.All) return "ALL ZONES";
            return string.Join(" + ", Enum.GetValues<LedZone>()
                .Where(z => z != LedZone.None && z != LedZone.All && (mask & z) == z)
                .Select(ZoneViewModel.ZoneDisplayName));
        }

        /// <summary>True only when exactly all three zones are selected.</summary>
        public bool AllSelected => _selectedMask == LedZone.All;

        /// <summary>True only when Left + Right are selected and AlienHead is not.</summary>
        public bool LeftRightSelected => _selectedMask == (LedZone.Left | LedZone.Right);

        private bool _allZonesOn;
        /// <summary>True only when every physical zone is enabled; drives the ON/OFF indicator.</summary>
        public bool AllZonesOn
        {
            get => _allZonesOn;
            private set => SetProperty(ref _allZonesOn, value);
        }

        public ICommand SelectZoneCommand { get; }
        public ICommand PickColorCommand { get; }
        public ICommand CustomColorCommand { get; }
        public ICommand PickRecentColorCommand { get; }
        public ICommand SelectAllCommand { get; }
        public ICommand SelectLeftRightCommand { get; }
        public ICommand SyncToAllCommand { get; }
        public ICommand ToggleAllCommand { get; }
        public ICommand FadeLastColorCommand { get; }
        public ICommand SaveProfileCommand { get; }
        public ICommand LoadProfileCommand { get; }
        public ICommand DeleteProfileCommand { get; }
        public ICommand ExportProfileCommand { get; }
        public ICommand ImportProfileCommand { get; }
        public ICommand RefreshProfilesCommand { get; }
        public ICommand SetGlobalBrightnessCommand { get; }
        public ICommand AcceptChangesCommand { get; }
        public ICommand DiscardChangesCommand { get; }

        private byte _lastR = 255, _lastG = 90, _lastB = 0;

        /// <summary>
        /// Cancels the previous SMOOTH FADE whenever a new colour request arrives, so rapid
        /// clicks interrupt the running transition instead of queueing one fade per click (each
        /// of which would end with its own Extended-CMOS write). Only the newest, completed
        /// fade refreshes the UI.
        /// </summary>
        private CancellationTokenSource _fadeCancellation;

        private CancellationToken BeginFadeSequence()
        {
            _fadeCancellation?.Cancel();
            _fadeCancellation?.Dispose();
            _fadeCancellation = new CancellationTokenSource();
            return _fadeCancellation.Token;
        }

        /// <summary>
        /// Runs one smooth fade and refreshes the UI only when it completed (a superseded fade
        /// is cancelled mid-transition; the newer request owns both the final CMOS frame and
        /// the UI refresh). LedControllerService.FadeAsync swallows its own cancellation and
        /// returns normally, so the token state decides whether this task still owns the UI.
        /// </summary>
        private async Task FadeAndRefreshAsync(LedZone mask, byte r, byte g, byte b, CancellationToken token)
        {
            await _led.FadeAsync(mask, r, g, b, FadeSteps, 25, token);
            if (token.IsCancellationRequested) return;
            await UiDispatcher.InvokeAsync(() =>
            {
                Refresh();
                NotifyUserEdit();
            });
        }

        public LedViewModel(LedControllerService led, IProfileStore store, ILogService log, AppSettings settings)
        {
            _led = led;
            _store = store;
            _log = log;
            _settings = settings ?? new AppSettings();

            foreach (var zone in Enum.GetValues<LedZone>().Where(z => z != LedZone.None && z != LedZone.All))
            {
                var z = zone;
                Zones.Add(new ZoneViewModel(z, step => SetZoneBrightness(z, step), enabled => SetZoneEnabled(z, enabled)));
            }

            SelectZoneCommand = new RelayCommand(param =>
            {
                var zone = (LedZone)Convert.ToByte(param);
                var additive = System.Windows.Forms.Control.ModifierKeys.HasFlag(System.Windows.Forms.Keys.Control);
                SelectZone(zone, additive);
            });
            PickColorCommand = new RelayCommand(param =>
            {
                var color = (PaletteColor)param;
                if (color.IsCustom) { CustomColorCommand.Execute(null); return; }
                _lastR = color.R; _lastG = color.G; _lastB = color.B;
                ApplyColor(color.R, color.G, color.B);
            });
            CustomColorCommand = new RelayCommand(() =>
            {
                if (!ColorDialogs.Pick(_lastR, _lastG, _lastB, out var r, out var g, out var b)) return;
                _lastR = r; _lastG = g; _lastB = b;
                ApplyColor(r, g, b);
            });
            // Recent swatches skip the picker entirely and reuse the current zone selection.
            PickRecentColorCommand = new RelayCommand(param =>
            {
                if (param is not PaletteColor color) return;
                _lastR = color.R; _lastG = color.G; _lastB = color.B;
                ApplyColor(color.R, color.G, color.B);
                _log.User($"Recent color {color.Hex} applied to {EffectiveMask()}.");
            });
            SelectAllCommand = new RelayCommand(() => SelectMask(AllSelected ? LedZone.None : LedZone.All));
            SelectLeftRightCommand = new RelayCommand(() => SelectMask(LeftRightSelected ? LedZone.None : LedZone.Left | LedZone.Right));
            SyncToAllCommand = new RelayCommand(SyncToAll);
            ToggleAllCommand = new RelayCommand(() =>
            {
                var turnOn = !_led.AllZonesEnabled;
                _led.ToggleAllZones();
                Refresh();
                NotifyUserEdit();
                _log.User($"All zones turned {(turnOn ? "ON" : "OFF")}.");
            });
            FadeLastColorCommand = new RelayCommand(async () =>
            {
                FadeEnabled = true;
                await FadeAndRefreshAsync(EffectiveMask(), _lastR, _lastG, _lastB, BeginFadeSequence());
            });
            SetGlobalBrightnessCommand = new RelayCommand(param =>
            {
                var step = Convert.ToByte(param);
                SetGlobalBrightness(step);
            });
            _saveProfileCommand = new RelayCommand(SaveProfile, () => !IsBuiltInProfile(ProfileName));
            _loadProfileCommand = new RelayCommand(() => LoadProfile(), () => CanLoadProfile);
            _deleteProfileCommand = new RelayCommand(DeleteProfile, () => CanDeleteProfile);
            _exportProfileCommand = new RelayCommand(ExportProfile);
            _importProfileCommand = new RelayCommand(ImportProfile);
            SaveProfileCommand = _saveProfileCommand;
            LoadProfileCommand = _loadProfileCommand;
            DeleteProfileCommand = _deleteProfileCommand;
            ExportProfileCommand = _exportProfileCommand;
            ImportProfileCommand = _importProfileCommand;
            RefreshProfilesCommand = new RelayCommand(() => UiDispatcher.Invoke(RefreshProfiles));
            AcceptChangesCommand = new RelayCommand(AcceptChanges);
            DiscardChangesCommand = new RelayCommand(RejectChanges);

            RefreshProfiles();
            RefreshRecentColors();
            Refresh();
        }

        private LedZone EffectiveMask() => _selectedMask == LedZone.None ? LedZone.All : _selectedMask;

        /// <summary>Reloads the five-swatch history after config changes or a new picker confirmation.</summary>
        public void RefreshRecentColors()
        {
            RecentColors.Clear();
            foreach (var hex in _settings.RecentCustomColors ?? new List<string>())
            {
                if (!AppSettings.TryParseHexColor(hex, out var r, out var g, out var b)) continue;
                RecentColors.Add(new RecentColorSlot(new PaletteColor { Name = hex, R = r, G = g, B = b }));
                if (RecentColors.Count == AppSettings.MaxRecentCustomColors) break;
            }
            while (RecentColors.Count < AppSettings.MaxRecentCustomColors)
                RecentColors.Add(new RecentColorSlot(null));
        }

        /// <summary>First selected zone in hardware order; FRONT EMBLEM is the safe fallback.</summary>
        private LedZone SyncSourceZone()
        {
            var mask = _selectedMask == LedZone.None ? LedZone.AlienHead : _selectedMask;
            return _led.IndividualZones(mask).FirstOrDefault();
        }

        private void SyncToAll()
        {
            var source = SyncSourceZone();
            var src = _led.StateOf(source);
            if (FadeEnabled)
            {
                // Parameters land immediately; only the colour transition is interpolated.
                // A rapid second request cancels this fade: no queued duplicate CMOS write.
                _led.SyncZoneToAll(source, copyColor: false, persist: true);
                _ = FadeAndRefreshAsync(LedZone.All, src.R, src.G, src.B, BeginFadeSequence());
                _log.User($"Smooth fade queued: {source} synced to all zones.");
            }
            else
            {
                _led.SyncZoneToAll(source, copyColor: true, persist: true);
                Refresh();
                NotifyUserEdit();
                _log.User($"{source} color, brightness and power synced to all zones.");
            }
        }

        public void SelectZone(LedZone zone, bool additive)
        {
            if (additive) _selectedMask ^= zone;
            else _selectedMask = zone;
            foreach (var vm in Zones) vm.Selected = (_selectedMask & vm.Zone) == vm.Zone;
            NotifySelection();
        }

        public void SelectMask(LedZone mask)
        {
            _selectedMask = mask;
            foreach (var vm in Zones) vm.Selected = (mask & vm.Zone) == vm.Zone;
            NotifySelection();
            _log.User($"LED zones selected: {mask}");
        }

        private void NotifySelection()
        {
            OnPropertyChanged(nameof(SelectionSummary));
            OnPropertyChanged(nameof(AllSelected));
            OnPropertyChanged(nameof(LeftRightSelected));
        }

        private void ApplyColor(byte r, byte g, byte b)
        {
            var mask = EffectiveMask();
            if (FadeEnabled)
            {
                // The previous transition (if any) is cancelled by BeginFadeSequence: rapid
                // colour clicks never queue one fade per click with its own final CMOS write.
                _ = FadeAndRefreshAsync(mask, r, g, b, BeginFadeSequence());
                _log.User($"Smooth fade queued for {mask} -> #{r:X2}{g:X2}{b:X2}");
            }
            else
            {
                _led.SetZoneColors(mask, r, g, b, persist: true);
                Refresh();
                NotifyUserEdit();
                _log.User($"Color #{r:X2}{g:X2}{b:X2} applied to {mask}.");
            }
        }

        public void ApplyGlobalColor(byte r, byte g, byte b)
        {
            _selectedMask = LedZone.All;
            _led.SetZoneColors(LedZone.All, r, g, b, persist: true);
            Refresh();
            NotifyUserEdit();
            _log.User($"Tray: global color #{r:X2}{g:X2}{b:X2} applied to all zones.");
        }

        public void SetZoneBrightness(LedZone zone, byte step)
        {
            _led.SetZoneBrightness(zone, step, persist: true);
            Refresh();
            NotifyUserEdit();
        }

        public void SetZoneEnabled(LedZone zone, bool enabled)
        {
            _led.SetZonesEnabled(zone, enabled, true);
            Refresh();
            NotifyUserEdit();
            _log.User($"{zone} turned {(enabled ? "ON" : "OFF")}.");
        }

        public void SetGlobalBrightness(byte step)
        {
            _led.SetGlobalBrightness(step);
            Refresh();
            NotifyUserEdit();
            _log.User($"Global brightness -> all zones step {step} (~{LedControllerService.StepToPercent(step)}%).");
            TrayBrightnessChanged?.Invoke(this, GlobalBrightnessStep);
        }

        public void Refresh()
        {
            foreach (var vm in Zones)
            {
                var s = _led.StateOf(vm.Zone);
                vm.Refresh(s.R, s.G, s.B, s.BrightnessStep, s.Enabled);
                vm.Selected = (_selectedMask & vm.Zone) == vm.Zone;
            }
            GlobalBrightnessStep = _led.GlobalBrightnessStep;
            // Saved profiles carry their own gamma flag; keep the AppSettings-backed checkbox in
            // sync with the controller so the toggle never contradicts what was just applied.
            if (_settings.GammaCorrection != _led.GammaEnabled)
            {
                _settings.GammaCorrection = _led.GammaEnabled;
                OnPropertyChanged(nameof(GammaCorrection));
            }
            if (_settings.ThermalLuminanceEnabled != _led.ThermalLuminanceEnabled)
            {
                _settings.ThermalLuminanceEnabled = _led.ThermalLuminanceEnabled;
                OnPropertyChanged(nameof(ThermalLuminanceEnabled));
            }
            OnPropertyChanged(nameof(GlobalBrightnessToolTip));
            NotifySelection();
            // No OnPropertyChanged(nameof(Zones)) here: the collection itself never changes,
            // and each ZoneViewModel already raises its own property notifications. A whole-
            // collection reset would rebuild every zone card for nothing on each refresh.
            AllZonesOn = _led.AllZonesEnabled;
        }

        private static bool IsNoneProfile(string name)
            => string.IsNullOrWhiteSpace(name) ||
               string.Equals(name.Trim(), "none", StringComparison.OrdinalIgnoreCase);

        /// <summary>Reserved labels, live labels and deleted files must never be selectable.</summary>
        private bool IsSavedProfile(string name)
            => !IsNoneProfile(name) && !IsBuiltInProfile(name) && FindProfile(name) != null;

        private void RefreshProfiles()
        {
            // The store (plus the code-only factory profile) is the only source of list items.
            // Active/live labels belong in the status bar and tray, not in this collection.
            var selected = FindProfile(_selectedProfile);
            Profiles.Clear();
            // ALIENWARE DEFAULT is supplied in code only; a stale file with that name is never used.
            foreach (var name in _store.List().Where(n => !IsNoneProfile(n) && !IsBuiltInProfile(n)))
                Profiles.Add(name);
            if (!Profiles.Contains(BuiltInDefaultProfileName)) Profiles.Add(BuiltInDefaultProfileName);
            SetSelectedProfileSilently(selected);
        }

        private string FindProfile(string name)
            => Profiles.FirstOrDefault(p => string.Equals(p, name?.Trim(), StringComparison.OrdinalIgnoreCase));

        private void SetActiveProfile(string label)
        {
            // "none"/"custom" are status-bar labels only; the combo lists saved profiles alone.
            _activeProfileLabel = string.IsNullOrWhiteSpace(label) ? "none" : label.Trim();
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
                OnPropertyChanged(nameof(CanLoadProfile));
                OnPropertyChanged(nameof(CanDeleteProfile));
                OnPropertyChanged(nameof(DeleteProfileToolTip));
                _loadProfileCommand?.NotifyCanExecuteChanged();
                _deleteProfileCommand?.NotifyCanExecuteChanged();
                _exportProfileCommand?.NotifyCanExecuteChanged();
            }
            finally { IsSettingProfileProgrammatically = false; }
        }

        private void SaveProfile()
        {
            var name = string.IsNullOrWhiteSpace(ProfileName) ? $"LED_{DateTime.Now:yyyyMMdd_HHmmss}" : ProfileName.Trim();
            if (IsBuiltInProfile(name))
            {
                _log.User($"{BuiltInDefaultProfileName} is built in and cannot be saved over; no JSON file is created.");
                return;
            }
            ProfileName = name;
            _store.Save(name, _led.CaptureProfile(name));
            RefreshProfiles();
            SetSelectedProfileSilently(name);
            ActiveProfileChanged?.Invoke(this, name);
            AcceptChangesCore(keepProfile: true);
            _log.User($"LED profile saved: profiles\\leds\\{name}.json");
        }

        /// <summary>Writes the live controller state to a user-selected JSON file.</summary>
        private void ExportProfile()
        {
            var name = string.IsNullOrWhiteSpace(ProfileName)
                ? $"LED_{DateTime.Now:yyyyMMdd_HHmmss}"
                : ProfileName.Trim();
            var path = ProfileTransfer.PickExportPath("leds", name);
            if (string.IsNullOrWhiteSpace(path))
            {
                _log.User("LED profile export cancelled.");
                return;
            }
            if (!ProfileTransfer.TryWrite(path, _led.CaptureProfile(name), out var error))
            {
                _log.User($"LED profile export failed: {error}");
                return;
            }
            _log.User($"LED profile exported: {path}");
        }

        /// <summary>Validates, stores and immediately activates an imported JSON profile.</summary>
        private void ImportProfile()
        {
            var path = ProfileTransfer.PickImportPath("leds");
            if (string.IsNullOrWhiteSpace(path))
            {
                _log.User("LED profile import cancelled.");
                return;
            }
            if (!ProfileTransfer.TryReadText(path, out var json, out var error) ||
                !ProfileTransfer.TryParseLedProfile(json, out var profile, out error))
            {
                _log.User($"LED profile import failed: {error}");
                return;
            }

            _store.Save(profile.Name, profile);
            RefreshProfiles();
            SetSelectedProfileSilently(profile.Name);
            _led.ApplyProfile(profile);
            Refresh();
            ProfileName = profile.Name;
            SetActiveProfile(profile.Name);
            ActiveProfileChanged?.Invoke(this, profile.Name);
            AcceptChangesCore(keepProfile: true);
            _log.User($"LED profile imported: {profile.Name}.");
        }

        /// <summary>
        /// Tray entry point: selects, applies and immediately accepts a saved profile on the UI
        /// thread. Tray choices never leave the LEDS tab dirty or hold the ACCEPT button active.
        /// </summary>
        public void LoadProfileByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || FindProfile(name) == null) return;
            SetSelectedProfileSilently(name.Trim());
            LoadProfile(acceptImmediately: true);
        }

        private void LoadProfile(bool acceptImmediately = false)
        {
            var name = SelectedProfile;
            if (string.IsNullOrWhiteSpace(name) || FindProfile(name) == null) return;
            var profile = IsBuiltInProfile(name) ? CreateBuiltInDefaultProfile() : _store.Load<LedProfile>(name);
            if (profile == null)
            {
                _log.User($"LED profile not found: {name}");
                RefreshProfiles();
                return;
            }
            _led.ApplyProfile(profile);
            Refresh();
            ProfileName = profile.Name;
            SetActiveProfile(profile.Name);
            ActiveProfileChanged?.Invoke(this, profile.Name);
            if (acceptImmediately)
            {
                // Baseline and persist the tray selection so ACCEPT stays quiet and tab
                // switching is never blocked when the main window is restored later.
                AcceptChangesCore(keepProfile: true);
                _log.User($"Tray: LED profile {profile.Name} applied and accepted.");
            }
            else
            {
                NotifyUserEdit();
                _log.User($"LED profile loaded: {profile.Name}.");
            }
        }

        /// <summary>Captures the state restored from config at startup.</summary>
        public void ResetBaseline() => ResetBaselineCore(null);

        /// <summary>Captures a known profile label as the accepted baseline.</summary>
        public void ResetBaseline(string acceptedProfileName) => ResetBaselineCore(acceptedProfileName);

        private void ResetBaselineCore(string acceptedProfileName)
        {
            _acceptedProfileName = string.IsNullOrWhiteSpace(acceptedProfileName) ? "none" : acceptedProfileName.Trim();
            SetActiveProfile(_acceptedProfileName);
            SetSelectedProfileSilently(_acceptedProfileName);
            _acceptedSnapshot = _led.CaptureProfile(_acceptedProfileName);
            _acceptedFingerprint = Fingerprint(_acceptedSnapshot);
            HasPendingChanges = false;
        }

        /// <summary>Live edits are visible at once; ACCEPT is what makes them persistent.</summary>
        private void NotifyUserEdit()
        {
            HasPendingChanges = Fingerprint(_led.CaptureProfile("live")) != _acceptedFingerprint;
        }

        public void AcceptChanges() => AcceptChangesCore(keepProfile: false);

        private void AcceptChangesCore(bool keepProfile)
        {
            var wasDirty = HasPendingChanges;
            string label;
            if (keepProfile && !string.IsNullOrWhiteSpace(ProfileName))
            {
                label = ProfileName.Trim();
            }
            else if (!wasDirty)
            {
                label = _acceptedProfileName;
            }
            else if (!string.IsNullOrWhiteSpace(_activeProfileLabel) &&
                     !string.Equals(_activeProfileLabel, "none", StringComparison.OrdinalIgnoreCase))
            {
                // Selecting a saved profile loads it live; ACCEPT must keep that name
                // instead of rewriting the active label to "custom".
                label = _activeProfileLabel;
            }
            else
            {
                label = "custom";
            }

            ResetBaselineCore(label);
            if (!wasDirty && !keepProfile) return;

            SetSelectedProfileSilently(label);
            ActiveProfileChanged?.Invoke(this, label);
            ChangesAccepted?.Invoke(this, label);
            _log.User($"LED changes accepted ({label}).");
        }

        public void RejectChanges()
        {
            if (_acceptedSnapshot == null) return;
            _led.ApplyProfile(_acceptedSnapshot);
            ProfileName = _acceptedProfileName == "none" ? string.Empty : _acceptedProfileName;
            SetSelectedProfileSilently(_acceptedProfileName);
            ActiveProfileChanged?.Invoke(this, _acceptedProfileName);
            Refresh();
            HasPendingChanges = false;
            _log.User("LED changes discarded - last accepted state restored.");
        }

        /// <summary>Tray changes bypass the pending workflow: they are applied and persisted at once.</summary>
        public void ApplyTrayColor(byte r, byte g, byte b)
        {
            _led.SetZoneColors(LedZone.All, r, g, b, persist: true);
            Refresh();
            AcceptExternalChange();
            _log.User($"Tray: global color #{r:X2}{g:X2}{b:X2} applied and accepted.");
        }

        /// <summary>Tray brightness bypasses the pending workflow: it is applied and persisted at once.</summary>
        public void SetTrayBrightness(byte step)
        {
            _led.SetGlobalBrightness(step);
            Refresh();
            AcceptExternalChange();
            TrayBrightnessChanged?.Invoke(this, step);
            _log.User($"Tray: global brightness step {step} applied and accepted.");
        }

        private void AcceptExternalChange()
        {
            const string label = "custom";
            ResetBaselineCore(label);
            SetSelectedProfileSilently(label);
            ActiveProfileChanged?.Invoke(this, label);
            ChangesAccepted?.Invoke(this, label);
        }

        private static string Fingerprint(LedProfile profile)
        {
            return JsonSerializer.Serialize(new
            {
                profile.Gamma,
                profile.ThermalLuminanceEnabled,
                profile.GlobalBrightnessStep,
                Zones = (profile.Zones ?? new List<LedZoneState>())
                    .OrderBy(z => z.Zone)
                    .Select(z => new { z.Zone, z.R, z.G, z.B, z.BrightnessStep, z.Enabled })
                    .ToList()
            });
        }

        private void DeleteProfile()
        {
            var name = SelectedProfile;
            if (!CanDeleteProfile)
            {
                _log.User("Select a saved LED profile to delete; ALIENWARE DEFAULT is built in.");
                return;
            }
            if (!ProfileDialogs.ConfirmDelete("LED profile", name)) return;

            _store.Delete(name);
            UiDispatcher.Invoke(() =>
            {
                var wasActive = string.Equals(_activeProfileLabel, name, StringComparison.OrdinalIgnoreCase);
                if (wasActive) SetActiveProfile("none");
                if (string.Equals(_acceptedProfileName, name, StringComparison.OrdinalIgnoreCase))
                    _acceptedProfileName = "none";
                if (string.Equals(ProfileName, name, StringComparison.OrdinalIgnoreCase)) ProfileName = string.Empty;

                // Rebuild from disk only: a deleted file must not be resurrected by the previous
                // selection or active label, and clearing the combo never applies a profile.
                RefreshProfiles();
                if (wasActive) ActiveProfileChanged?.Invoke(this, "none");
            });
            _log.User($"LED profile deleted: {name}");
        }
    }
}
