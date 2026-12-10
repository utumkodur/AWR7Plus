using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Media;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    public sealed class MainViewModel : ObservableObject
    {
        public event EventHandler MinimizeRequested;
        public event EventHandler CloseRequested;
        public event EventHandler<string> StartupTabChanged;

        public ObservableCollection<IModuleViewModel> Modules { get; } = new ObservableCollection<IModuleViewModel>();
        public ObservableCollection<string> StartupTabs { get; } = new ObservableCollection<string>();

        private IModuleViewModel _selectedModule;
        public IModuleViewModel SelectedModule
        {
            get => _selectedModule;
            set
            {
                if (!SetProperty(ref _selectedModule, value)) return;
                // SENSORS stops its background refresh off-tab; MISC defers its subsystem
                // rebuilds the same way, so per-poll LED/mode events stop touching an
                // invisible collection.
                if (_sensorsModule != null)
                {
                    if (ReferenceEquals(value, _sensorsModule)) _sensorsModule.Activate();
                    else _sensorsModule.Deactivate();
                }
                if (_miscModule != null)
                {
                    if (ReferenceEquals(value, _miscModule)) _miscModule.Activate();
                    else _miscModule.Deactivate();
                }
                // CPU: Smart Zone only has to advance while a tab displays it (THERMALS header,
                // SENSORS row) or a fan channel is pinned to the virtual sensor. LEDS / MISC
                // therefore stop the GetSystemTimes + PDH observer completely; switching back
                // refreshes it immediately instead of waiting for the next poll tick.
                if (_fanEngine != null)
                {
                    var trackCpuSmart = value is ThermalsViewModel || value is SensorsViewModel;
                    _fanEngine.TrackCpuSmartWhenUnassigned = trackCpuSmart;
                    // A running engine primes the tile at once when no channel consumes the
                    // virtual sensor; before Start() its own first pass already does that, so
                    // no second (concurrent) hardware pass is queued here.
                    if (trackCpuSmart && _fanEngine.IsRunning &&
                        !_fanEngine.Fans.Any(f => f != null && f.Sensor == SensorId.CpuSmart))
                        _fanEngine.PollNow();
                }
            }
        }

        private SolidColorBrush _headBrush = new SolidColorBrush(Color.FromRgb(0, 210, 255));
        public SolidColorBrush HeadBrush
        {
            get => _headBrush;
            set => SetProperty(ref _headBrush, value);
        }

        public string VersionStatus => $"AWR7+ v{AppInfo.FullVersion} ({AppInfo.VersionLevel})  |  {OsText}  |  BIOS {BiosText}";
        public string AuthorStatus => $"AUTHOR: {AppInfo.Author}";
        public string OsText { get; }
        public string BiosText { get; private set; }

        private string _activeLedProfile = "none";
        /// <summary>Name of the loaded LED profile, mirrored into the status bar.</summary>
        public string ActiveLedProfile
        {
            get => _activeLedProfile;
            set
            {
                if (!SetProperty(ref _activeLedProfile, NormalizeProfileName(value))) return;
                OnPropertyChanged(nameof(ProfileStatus));
            }
        }

        private string _activeThermalProfile = "none";
        /// <summary>Name of the loaded thermal profile, mirrored into the status bar.</summary>
        public string ActiveThermalProfile
        {
            get => _activeThermalProfile;
            set
            {
                if (!SetProperty(ref _activeThermalProfile, NormalizeProfileName(value))) return;
                OnPropertyChanged(nameof(ProfileStatus));
            }
        }

        /// <summary>Live status-bar line: the active LED and thermal profiles.</summary>
        public string ProfileStatus => $"| LED: {ActiveLedProfile}  |  THERMAL: {ActiveThermalProfile}";

        private static string NormalizeProfileName(string name)
            => string.IsNullOrWhiteSpace(name) ? "none" : name.Trim();

        /// <summary>True only on a verified Aurora R7; false locks all hardware writes.</summary>
        public bool IsHardwareSupported => _hw.IsHardwareSupported;
        /// <summary>Inverse of <see cref="IsHardwareSupported"/>; drives the warning banner and tab lock.</summary>
        public bool IsWriteLocked => !_hw.IsHardwareSupported;

        private readonly AppSettings _settings;
        private string _startupTab = "LEDS";
        /// <summary>Shown in the HEAD bar; changing it is saved immediately, without ACCEPT.</summary>
        public string StartupTab
        {
            get => _startupTab;
            set
            {
                if (!SetProperty(ref _startupTab, value)) return;
                _settings.StartupTab = value;
                StartupTabChanged?.Invoke(this, value);
            }
        }

        public RelayCommand MinimizeToTrayCommand { get; }
        public RelayCommand CloseCommand { get; }

        private readonly IWmiHardwareService _hw;
        private readonly LedControllerService _led;
        private readonly FanCurveEngine _fanEngine;
        private readonly SensorsViewModel _sensorsModule;
        private readonly MiscViewModel _miscModule;

        public MainViewModel(IWmiHardwareService hw, FanCurveEngine fans, LedControllerService led,
            LedViewModel ledModule, ThermalsViewModel thermalsModule, TuningViewModel tuningModule,
            SensorsViewModel sensorsModule, MiscViewModel miscModule, AppSettings settings)
        {
            _hw = hw;
            _led = led;
            _fanEngine = fans;
            _sensorsModule = sensorsModule;
            _miscModule = miscModule;
            _settings = settings ?? new AppSettings();

            Modules.Add(ledModule);
            Modules.Add(thermalsModule);
            Modules.Add(tuningModule);
            Modules.Add(sensorsModule);
            Modules.Add(miscModule);
            thermalsModule.EngineModeChanged += (_, _) => RefreshStatus();

            foreach (var module in Modules) StartupTabs.Add(module.Title);
            if (!StartupTabs.Contains(_settings.StartupTab, StringComparer.OrdinalIgnoreCase))
                _settings.StartupTab = StartupTabs[0];
            _startupTab = StartupTabs.First(t =>
                string.Equals(t, _settings.StartupTab, StringComparison.OrdinalIgnoreCase));

            SelectStartupModule();

            MinimizeToTrayCommand = new RelayCommand(() => MinimizeRequested?.Invoke(this, EventArgs.Empty));
            CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));

            OsText = ReadOsVersion();
            BiosText = hw.GetBiosVersion();
            led.StateChanged += (_, _) => UiDispatcher.Invoke(UpdateHeadColor);
            UpdateHeadColor();
            RefreshStatus();
        }

        /// <summary>Applies the configured startup tab without running the unsaved-changes prompt.</summary>
        public void SelectStartupModule()
        {
            // On unsupported hardware the window always opens on MISC so the user immediately
            // sees the read-only warning and the diagnostic export path.
            IModuleViewModel module;
            if (!_hw.IsHardwareSupported)
            {
                module = _miscModule;
            }
            else
            {
                module = Modules.FirstOrDefault(m =>
                    string.Equals(m.Title, StartupTab, StringComparison.OrdinalIgnoreCase)) ?? Modules.First();
            }
            SelectedModule = module;
        }

        /// <summary>
        /// A taskbar restore (StateChanged -> UiActivity visible again) mirrors the tray Show
        /// path: the currently active SENSORS / MISC modules re-read their live state at once
        /// instead of waiting for their next interval tick.
        /// </summary>
        public void NotifyWindowRestored()
        {
            _sensorsModule?.RefreshIfActive();
            _miscModule?.RefreshIfActive();
        }

        // Change detection: every LED state write re-delivers the same head colour, and the
        // header never needs a new brush (let alone an unfrozen one) for an unchanged hue.
        private bool _headColorCached;
        private System.Windows.Media.Color _cachedHeadColor;

        private void UpdateHeadColor()
        {
            var color = _led.GetDisplayColor(LedZone.AlienHead);
            // Same live hue, guaranteed readable on the dark header for every zone colour.
            var readable = ThemeService.ReadableHeaderColor(color);
            if (_headColorCached && _cachedHeadColor == readable) return;
            _headColorCached = true;
            _cachedHeadColor = readable;

            var brush = new SolidColorBrush(readable);
            brush.Freeze();
            HeadBrush = brush;
        }

        public void RefreshStatus()
        {
            // Only the version/system/BIOS line remains in the status bar; all other live state
            // is now shown in MISC. Retry the BIOS read here in case it was unavailable at startup.
            BiosText = string.IsNullOrWhiteSpace(BiosText) || BiosText == "Unknown" ? _hw.GetBiosVersion() : BiosText;
            OnPropertyChanged(nameof(VersionStatus));
            OnPropertyChanged(nameof(AuthorStatus));
            OnPropertyChanged(nameof(BiosText));
        }

        private static string ReadOsVersion()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                var name = key?.GetValue("ProductName")?.ToString() ?? Environment.OSVersion.VersionString;
                var build = key?.GetValue("CurrentBuild")?.ToString();
                return FormatOsVersion(name, build);
            }
            catch { return Environment.OSVersion.VersionString; }
        }

        /// <summary>
        /// Windows 11 still reports "Windows 10" as ProductName for compatibility, so the
        /// display name is corrected from the build number while keeping the edition suffix.
        /// </summary>
        internal static string FormatOsVersion(string productName, string currentBuild)
        {
            var name = productName ?? string.Empty;
            if (int.TryParse(currentBuild, out var buildNumber) && buildNumber >= 22000)
                name = name.Replace("Windows 10", "Windows 11");

            return string.IsNullOrWhiteSpace(currentBuild) ? name : $"{name} (build {currentBuild})";
        }
    }
}
