using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using System.Windows;
using System.Windows.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.Views;
using Microsoft.Win32;
using System.IO;
using System.Text.Json;

namespace AWR7Plus.ViewModels
{
    /// <summary>
    /// TUNING tab: a strictly optional PawnIO overclocking surface. Every editable value is
    /// clamped on set, profiles are stored under profiles\tuning\ and nothing is written to the
    /// CPU until APPLY NOW is pressed. When the PawnIO driver/module is absent the whole card
    /// grid disables behind a status overlay while the top strip keeps showing live state.
    /// </summary>
    public sealed class TuningViewModel : ObservableObject, IEditableModuleViewModel, IDisposable
    {
        public string Title => "TUNING";
        public string Tagline => "FIVR / RATIOS / POWER LIMITS / HWP  (OPTIONAL PAWNIO)";

        /// <summary>The TUNING tab is independent of the Dell WMI host; it is never write-locked.</summary>
        public bool IsWriteLocked => false;

        public event EventHandler PendingChangesChanged;
        public event EventHandler<string> ChangesAccepted;
        /// <summary>Raised when the startup-apply checkbox changes; App persists config.json.</summary>
        public event EventHandler SettingsChanged;
        public event EventHandler<string> ActiveProfileChanged;

        private readonly IPawnIoOcService _pawnIo;
        private readonly IProfileStore _store;
        private readonly ILogService _log;
        private readonly AppSettings _settings;
        private readonly string _appDirectory;
        private readonly DispatcherTimer _timer;
        private CpuTestWindow _cpuTestWindow;

        // ---- PawnIO master switch state ----------------------------------------------------
        private bool _pawnIoEnabled;
        private bool _isPawnIoBusy;
        private string _pawnIoButtonText;
        private string _pawnIoButtonToolTip;
        private string _overlayTitle;
        private string _overlayText;
        private string _driverStatusText;
        private bool _canInstallDriver;
        private double _controlsOpacity;

        private const string NoneProfileName = "none";

        // ---- Status strip ----------------------------------------------------------------

        public bool IsPawnIoReady => _pawnIo != null && _pawnIo.IsReady;
        public bool IsDriverInstalled => _pawnIo != null && _pawnIo.IsDriverInstalled;
        public bool IsModuleLoaded => _pawnIo != null && _pawnIo.IsModuleLoaded;
        public bool IsOverclockingLocked => _pawnIo != null && _pawnIo.IsOverclockingLocked;
        public bool IsPowerLimitLocked => _pawnIo != null && _pawnIo.IsPowerLimitLocked;

        /// <summary>Public accessor for test purposes only. Returns the PawnIO service instance.</summary>
        public IPawnIoOcService PawnIoService => _pawnIo;

        /// <summary>
        /// False when the overclocking lock could not be verified: MSR_FLEX_RATIO (0x194) is not
        /// on the read allow-list of the official signed IntelMSR.bin module. The badge then shows
        /// N/A instead of a misleading UNLOCKED.
        /// </summary>
        public bool IsOcLockKnown => _pawnIo != null && _pawnIo.IsOverclockingLockKnown;

        /// <summary>
        /// False for the official signed IntelMSR.bin module: it rejects MSR_IA32_HWP_REQUEST
        /// (0x774) with STATUS_ACCESS_DENIED, so the EPP control is informational only and is
        /// never written or read.
        /// </summary>
        public bool IsEppSupported => _pawnIo != null && _pawnIo.SupportsSpeedShiftEpp;
        public bool IsEppUnsupported => !IsEppSupported;

        /// <summary>
        /// False for the official signed IntelMSR.bin module: it rejects MSR_POWER_CTL (0x1FC),
        /// so BD PROCHOT is informational only and is never written or read.
        /// </summary>
        public bool IsBdProchotSupported => _pawnIo != null && _pawnIo.SupportsBdProchot;
        public bool IsBdProchotUnsupported => !IsBdProchotSupported;

        /// <summary>N/A while the lock is unverified: an unreadable MSR_FLEX_RATIO is never "unlocked".</summary>
        public string OcLockText => !IsOcLockKnown ? "N/A" : IsOverclockingLocked ? "LOCKED" : "UNLOCKED";
        /// <summary>N/A until the backend is ready; MSR_PKG_POWER_LIMIT (0x610) is readable once it is.</summary>
        public string PlLockText => IsPawnIoReady ? (IsPowerLimitLocked ? "LOCKED" : "UNLOCKED") : "N/A";

        // ---- PawnIO master switch bindable properties --------------------------------------

        /// <summary>Proxy to the backend's enabled state.</summary>
        public bool PawnIoEnabled
        {
            get => _pawnIoEnabled;
            private set { SetProperty(ref _pawnIoEnabled, value); }
        }

        /// <summary>Safe presence check without probing the driver.</summary>
        public bool IsDriverPresent => _pawnIo != null && _pawnIo.IsDriverPresent;

        /// <summary>True when not busy and driver present; false when busy or driver absent. Toggle stays visible but disabled when driver not present.</summary>
        public bool CanTogglePawnIo => !IsPawnIoBusy && _pawnIo != null && IsDriverPresent;

        /// <summary>"PAWNIO OC ON" / "PAWNIO OC OFF" / "PAWNIO OC N/A".</summary>
        public string PawnIoButtonText
        {
            get
            {
                if (!_pawnIoEnabled)
                    return IsDriverPresent ? "PAWNIO OC OFF" : "PAWNIO OC N/A";
                return "PAWNIO OC ON";
            }
        }

        /// <summary>Context-aware tooltip for the toggle button.</summary>
        public string PawnIoButtonToolTip
        {
            get
            {
                if (!_pawnIoEnabled && IsDriverPresent)
                    return "PawnIO support is OFF. AWR7+ does not open the PawnIO driver or load IntelMSR.bin; CPU die telemetry and CPU-driven fan curves fall back to the motherboard sensor. Click to enable. Values already written to the CPU are not reverted.";
                if (!_pawnIoEnabled && !IsDriverPresent)
                    return "PawnIO is not installed. Use INSTALL PAWNIO first.";
                if (_pawnIo.IsReady)
                    return "PawnIO support is ON. AWR7+ opens PawnIO and loads IntelMSR.bin for TUNING and CPU die telemetry. Click to stop using the driver; values already written to the CPU are not reverted.";
                return "PawnIO backend is not ready (module not loaded or driver error).";
            }
        }

        /// <summary>"PAWNIO SUPPORT OFF" when disabled, "PAWNIO NOT READY" when enabled but not ready.</summary>
        public string OverlayTitle
        {
            get
            {
                if (_pawnIo == null) return "PAWNIO SUPPORT OFF";
                if (!_pawnIoEnabled) return "PAWNIO SUPPORT OFF";
                if (!IsPawnIoReady) return "PAWNIO NOT READY";
                return string.Empty;
            }
        }

        /// <summary>Context-aware overlay text explaining the current state.</summary>
        public string OverlayText
        {
            get
            {
                if (_pawnIo == null)
                    return "The optional PawnIO overclocking backend is not available. Install PawnIO.sys and IntelMSR.bin from C:\\Program Files\\PawnIO to enable this feature.";
                if (!_pawnIoEnabled)
                    return "PawnIO support is OFF. AWR7+ does not touch the optional PawnIO driver. Enable it with PAWNIO OC to unlock FIVR voltage, turbo ratios, power limits and CPU die telemetry.";
                if (!IsPawnIoReady)
                    return "PawnIO backend enabled but not ready (driver or module unavailable).";
                return string.Empty;
            }
        }

        /// <summary>Async toggle command for the master switch.</summary>
        public ICommand TogglePawnIoCommand { get; private set; }

        /// <summary>Busy flag for async operation.</summary>
        public bool IsPawnIoBusy => _isPawnIoBusy;

        /// <summary>"READY" / "DETECTED - OFF" / "DRIVER MISSING".</summary>
        public string DriverStatusText
        {
            get
            {
                if (_pawnIo == null) return "--";
                if (!IsDriverPresent) return "DRIVER MISSING";
                if (!_pawnIo.IsEnabled)
                    return IsPawnIoReady ? (IsOverclockingLocked ? "DETECTED - LOCKED" : "DETECTED - OFF") : "--";
                return "READY";
            }
        }

        /// <summary>True when driver is not present.</summary>
        public bool CanInstallDriver => !IsDriverPresent;

        /// <summary>Controls enabled only when PawnIO is enabled and ready.</summary>
        public bool ControlsEnabled => _pawnIo != null && IsPawnIoReady && _pawnIoEnabled;

        private bool _showNotReadyOverlay;

        /// <summary>Show not-ready overlay when controls are disabled. Uses backing field to ensure bindings refresh properly.</summary>
        public bool ShowNotReadyOverlay
        {
            get => _showNotReadyOverlay;
            set { SetProperty(ref _showNotReadyOverlay, value); }
        }

        /// <summary>1.0 when enabled, 0.45 otherwise for opacity control.</summary>
        public double ControlsOpacity => _controlsOpacity;

        public const string OcLockKnownToolTip =
            "Overclocking lock (MSR_FLEX_RATIO bit 20, NVRAM offset 0x5D6 per the AWR7_NVRAM research). " +
            "When LOCKED the BIOS firmware owns the OC ratio and the CPU ignores software changes.";
        public const string OcLockUnknownToolTip =
            "Overclocking lock: N/A (not verified). The official signed IntelMSR.bin module does not allow " +
            "reading MSR_FLEX_RATIO (0x194), so AWR7+ cannot tell whether the lock is set and refuses to " +
            "assume UNLOCKED. Verify the BIOS / NVRAM setting (offset 0x5D6) instead.";
        public string OcLockToolTip => IsOcLockKnown ? OcLockKnownToolTip : OcLockUnknownToolTip;

        public const string EppSupportedToolTip =
            "Speed Shift energy-performance preference (0 = max performance, 255 = power saver).";
        /// <summary>Short note that replaces the SPEED EPP control while the module lacks MSR 0x774.</summary>
        public string EppUnsupportedNote =>
            "SPEED EPP: N/A - IntelMSR.bin (this module) does not expose MSR 0x774";
        public const string EppUnsupportedToolTip =
            "SPEED EPP is N/A: the loaded IntelMSR.bin module does not expose MSR_IA32_HWP_REQUEST (0x774) " +
            "through its allow-list, so AWR7+ can neither read nor write it. This is a limit of the signed " +
            "module, not of PawnIO; a module whose allow-list includes the register enables this control " +
            "automatically. The value is kept for the profile only and is never applied.";
        public string EppToolTip => IsEppSupported ? EppSupportedToolTip : EppUnsupportedToolTip;

        public const string BdProchotSupportedToolTip =
            "Bi-directional PROCHOT: lets the VR signal the CPU to throttle (and vice versa).";
        /// <summary>Short note that replaces the BD PROCHOT control while the module lacks MSR 0x1FC.</summary>
        public string BdProchotUnsupportedNote =>
            "BD PROCHOT: N/A - IntelMSR.bin (this module) does not expose MSR 0x1FC";
        public const string BdProchotUnsupportedToolTip =
            "BD PROCHOT is N/A: the loaded IntelMSR.bin module does not expose MSR_POWER_CTL (0x1FC) " +
            "through its allow-list, so AWR7+ can neither read nor write it. This is a limit of the signed " +
            "module, not of PawnIO; a module whose allow-list includes the register enables this control " +
            "automatically. The value is kept for the profile only and is never applied.";
        public string BdProchotToolTip => IsBdProchotSupported ? BdProchotSupportedToolTip : BdProchotUnsupportedToolTip;

        /// <summary>
        /// True while the TCC Activation Offset control can be used: PawnIO is ready, MSR 0x1A2 is
        /// readable through the loaded module and no write to it has been refused (see
        /// <see cref="IPawnIoOcService.SupportsTccActivationOffset"/>). False for a module with a
        /// read-only 0x1A2 (IntelMSR.bin before 0.2.12), a firmware lock or no backend at all.
        /// </summary>
        public bool IsTccOffsetSupported => _pawnIo != null && _pawnIo.SupportsTccActivationOffset;
        public bool IsTccOffsetUnsupported => !IsTccOffsetSupported;

        /// <summary>Short note that replaces the TCC OFFSET control while it cannot be used.</summary>
        public string TccOffsetUnsupportedNote
        {
            get
            {
                if (!IsPawnIoReady) return "TCC OFFSET: N/A - PawnIO backend is not ready";
                if (_pawnIo == null || double.IsNaN(_pawnIo.TccActivationOffsetC))
                    return "TCC OFFSET: N/A - IntelMSR.bin (this module) does not expose MSR 0x1A2";
                return "TCC OFFSET: N/A - MSR 0x1A2 cannot be written here (module allow-list or firmware lock)";
            }
        }

        public const string TccOffsetSupportedToolTip =
            "TCC Activation Offset (MSR 0x1A2 bits 27:24, 0-15 °C): the CPU starts throttling at TjMax minus " +
            "this offset. Only these four bits are written (read-modify-write); the factory TjMax itself is " +
            "never changed. Needs an IntelMSR.bin module that allows writing MSR 0x1A2 (release 0.2.12 or later).";
        public const string TccOffsetUnsupportedToolTip =
            "TCC OFFSET is N/A: AWR7+ cannot write MSR_IA32_TEMPERATURE_TARGET (0x1A2) through the loaded " +
            "backend. Either PawnIO is not ready, the loaded IntelMSR.bin module does not expose the register " +
            "or keeps it read-only (releases before 0.2.12), or the CPU did not keep a written offset " +
            "(firmware lock). The value is kept for the profile only and is never applied.";
        /// <summary>
        /// Tooltip of the TCC OFFSET label, slider and value box: the supported text while MSR 0x1A2 can be
        /// written, the N/A explanation otherwise. An instance property like EPP / BD PROCHOT, because a
        /// {Binding} cannot resolve a const.
        /// </summary>
        public string TccOffsetToolTip => IsTccOffsetSupported ? TccOffsetSupportedToolTip : TccOffsetUnsupportedToolTip;

        /// <summary>
        /// Hardware note shared by the IA / Ring / GT voltage fields. One FIVR code is 1000/1024 mV,
        /// so every requested value lands on the nearest representable step.
        /// </summary>
        public const string FivrStepToolTip =
            "FIVR step = 0.9766 mV (1000/1024). The value is rounded to the nearest representable step, " +
            "e.g. -22.0 mV reads back as -22.5 mV.";
        public string IaCoreOffsetToolTip => "IA core voltage offset in millivolts. " + FivrStepToolTip;
        public string IaCoreTargetToolTip => "Fixed voltage target used in STATIC OVERRIDE mode. " + FivrStepToolTip;
        public string RingOffsetToolTip => "Ring / cache voltage offset in millivolts. " + FivrStepToolTip;
        public string GtOffsetToolTip => "iGPU (GT) voltage offset in millivolts. " + FivrStepToolTip;

        // ---- Operation status: outcome of the last APPLY NOW / READ FROM CPU ---------------
        // Every Write*/Read* result is recorded, so a refused or unreadable section is reported
        // by name instead of hiding behind a blanket "applied" / "refreshed".
        private string _operationStatusText = string.Empty;

        /// <summary>
        /// Exact outcome of the last APPLY NOW / READ FROM CPU: which sections were written,
        /// rejected, skipped or could not be read. Empty until the first operation.
        /// </summary>
        public string OperationStatusText
        {
            get => _operationStatusText;
            private set
            {
                if (!SetProperty(ref _operationStatusText, value)) return;
                OnPropertyChanged(nameof(HasOperationStatus));
            }
        }

        /// <summary>Collapses the status line until the first APPLY / READ has produced a result.</summary>
        public bool HasOperationStatus => !string.IsNullOrEmpty(_operationStatusText);

        private bool _operationStatusIsError;
        /// <summary>
        /// True when the last operation was refused: a rejected write or a section that could not
        /// be read. Registers the module cannot reach are not part of an operation, so they never
        /// make it look failed or incomplete.
        /// </summary>
        public bool OperationStatusIsError
        {
            get => _operationStatusIsError;
            private set => SetProperty(ref _operationStatusIsError, value);
        }

        /// <summary>
        /// Shows a startup apply that did not run in the TUNING status strip, so a skipped
        /// re-apply is never silent. App calls this only when the user opted in.
        /// </summary>
        public void ReportStartupApplySkipped(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) return;
            SetOperationStatus(reason, isError: true);
        }

        private void SetOperationStatus(string text, bool isError)
        {
            OperationStatusIsError = isError;
            OperationStatusText = text;
        }

        // Live MSR readout (formatted text; updated by the timer, never marked dirty).
        private string _packagePowerText = "-- W";
        public string PackagePowerText
        {
            get => _packagePowerText;
            private set => SetProperty(ref _packagePowerText, value);
        }

        private string _coreVidText = "-- V";
        public string CoreVidText
        {
            get => _coreVidText;
            private set => SetProperty(ref _coreVidText, value);
        }

        private string _packageDieText = "-- °C";
        public string PackageDieText
        {
            get => _packageDieText;
            private set => SetProperty(ref _packageDieText, value);
        }

        private bool _thermalThrottling;
        public bool ThermalThrottling { get => _thermalThrottling; private set => SetProperty(ref _thermalThrottling, value); }

        private bool _powerLimitThrottling;
        public bool PowerLimitThrottling { get => _powerLimitThrottling; private set => SetProperty(ref _powerLimitThrottling, value); }

        private bool _currentLimitThrottling;
        public bool CurrentLimitThrottling { get => _currentLimitThrottling; private set => SetProperty(ref _currentLimitThrottling, value); }

        // Sticky (latched) state of the same three badges: a limit that hit since the last CLEAR and
        // is not active right now. Shown as a dim amber badge; the tooltip names the latched limits.

        /// <summary>True when a thermal limit latched since the last CLEAR and none is active now.</summary>
        private bool _thermalSticky;
        public bool ThermalSticky { get => _thermalSticky; private set => SetProperty(ref _thermalSticky, value); }

        /// <summary>True when a power limit (PL1 / PL2) latched since the last CLEAR and none is active now.</summary>
        private bool _powerLimitSticky;
        public bool PowerLimitSticky { get => _powerLimitSticky; private set => SetProperty(ref _powerLimitSticky, value); }

        /// <summary>True when a current / EDP limit latched since the last CLEAR and none is active now.</summary>
        private bool _currentLimitSticky;
        public bool CurrentLimitSticky { get => _currentLimitSticky; private set => SetProperty(ref _currentLimitSticky, value); }

        public const string ThermalActiveToolTip = "Thermal throttling active (PROCHOT / thermal / RATL limit).";
        public const string PowerLimitActiveToolTip = "Power-limit throttling active (PL1 / PL2).";
        public const string CurrentLimitActiveToolTip = "Current / EDP throttling active (VR TDC / EDP other).";
        public const string ThermalNeutralToolTip =
            "Thermal limit: not active, and nothing latched since the last CLEAR.";
        public const string PowerLimitNeutralToolTip =
            "Power limit (PL1 / PL2): not active, and nothing latched since the last CLEAR.";
        public const string CurrentLimitNeutralToolTip =
            "Current / EDP limit: not active, and nothing latched since the last CLEAR.";

        private string _thermalToolTip = ThermalNeutralToolTip;
        /// <summary>Explains the THERMAL badge: active limit, the limits latched since the last CLEAR, or neutral.</summary>
        public string ThermalToolTip { get => _thermalToolTip; private set => SetProperty(ref _thermalToolTip, value); }

        private string _powerLimitToolTip = PowerLimitNeutralToolTip;
        public string PowerLimitToolTip { get => _powerLimitToolTip; private set => SetProperty(ref _powerLimitToolTip, value); }

        private string _currentLimitToolTip = CurrentLimitNeutralToolTip;
        public string CurrentLimitToolTip { get => _currentLimitToolTip; private set => SetProperty(ref _currentLimitToolTip, value); }

        /// <summary>State the badges were last built from; tooltips are rebuilt only when it changes.</summary>
        private ThrottleLimitState? _shownThrottleState;

        // ---- Card 1: FIVR voltage & current ----------------------------------------------

        private FivrMode _fivrMode = FivrMode.Adaptive;
        public bool IsAdaptiveMode => _fivrMode == FivrMode.Adaptive;
        public bool IsStaticMode => _fivrMode == FivrMode.StaticOverride;
        public bool IsStaticTargetEnabled => IsStaticMode;

        /// <summary>Active FIVR mode; setting it marks the editor dirty (same as the selector).</summary>
        public FivrMode FivrMode
        {
            get => _fivrMode;
            set => SelectFivrMode(value);
        }

        private double _iaCoreOffsetMv;
        public double IaCoreOffsetMv
        {
            get => _iaCoreOffsetMv;
            set => SetClamped(ref _iaCoreOffsetMv, value, TuningProfile.MinIaOffsetMv, TuningProfile.MaxIaOffsetMv);
        }

        private double _iaCoreTargetMv;
        public double IaCoreTargetMv
        {
            get => _iaCoreTargetMv;
            set => SetClamped(ref _iaCoreTargetMv, value, TuningProfile.MinTargetMv, TuningProfile.MaxTargetMv);
        }

        private double _ringOffsetMv;
        public double RingOffsetMv
        {
            get => _ringOffsetMv;
            set => SetClamped(ref _ringOffsetMv, value, TuningProfile.MinRingOffsetMv, TuningProfile.MaxRingOffsetMv);
        }

        private double _gtOffsetMv;
        public double GtOffsetMv
        {
            get => _gtOffsetMv;
            set => SetClamped(ref _gtOffsetMv, value, TuningProfile.MinGtOffsetMv, TuningProfile.MaxGtOffsetMv);
        }

        private double _iccmaxA = TuningProfile.DefaultIccMaxA;
        public double IccMaxA
        {
            get => _iccmaxA;
            set => SetClamped(ref _iccmaxA, value, TuningProfile.MinIccMaxA, TuningProfile.MaxIccMaxA);
        }

        // ---- Card 2: clock ratios ----------------------------------------------------------

        /// <summary>
        /// Lowest useful core turbo ratio. The CPU ignores per-core turbo ratios below its base
        /// multiplier (MSR_PLATFORM_INFO 0xCE, MaxNonTurboRatio), so the editor never offers them:
        /// the value when it lies in 8..53, otherwise 8. Ring / uncore ratios have no such limit
        /// and keep the full 8..53 range.
        /// </summary>
        public int MinCoreTurboRatio
        {
            get
            {
                var baseRatio = _pawnIo?.MaxNonTurboRatio ?? 0;
                var valid = baseRatio >= TuningProfile.MinRatio && baseRatio <= TuningProfile.MaxRatio;
                return valid ? Math.Max(TuningProfile.MinRatio, baseRatio) : TuningProfile.MinRatio;
            }
        }

        /// <summary>Explains the per-core ratio floor; names the detected base multiplier when known.</summary>
        public string CoreTurboRatioToolTip => MinCoreTurboRatio > TuningProfile.MinRatio
            ? $"Core turbo ratio. Ratios below the base multiplier ({MinCoreTurboRatio}x) are ignored by the CPU. " +
              "Ring / uncore has no such limit."
            : "Core turbo ratio. Ratios below the CPU's base multiplier are ignored by the CPU; the base " +
              "multiplier is not available yet, so the range starts at 8x. Ring / uncore has no such limit.";

        // Floor last applied to the editor; -1 until the first telemetry refresh.
        private int _appliedMinCoreTurboRatio = -1;

        /// <summary>
        /// Keeps the six editor multipliers and the slider range in step with the base-ratio floor.
        /// The floor can only appear or move when the backend probe completes (PawnIO installed or
        /// re-detected during a session), so this is a no-op on every steady tick. Raising a ratio
        /// to the floor mirrors what the CPU honours anyway and never marks the tab dirty.
        /// </summary>
        private void SyncCoreRatioFloor()
        {
            var min = MinCoreTurboRatio;
            if (min == _appliedMinCoreTurboRatio) return;
            _appliedMinCoreTurboRatio = min;

            for (var i = 0; i < _turboRatios.Length; i++)
                _turboRatios[i] = Math.Clamp(_turboRatios[i], min, TuningProfile.MaxRatio);

            OnPropertyChanged(nameof(MinCoreTurboRatio));
            OnPropertyChanged(nameof(CoreTurboRatioToolTip));
            for (var i = 0; i < _turboRatios.Length; i++) OnPropertyChanged("TurboRatio" + (i + 1));
        }

        private readonly int[] _turboRatios = TuningProfile.DefaultTurboRatios();
        public int TurboRatio1 { get => _turboRatios[0]; set => SetRatio(0, value); }
        public int TurboRatio2 { get => _turboRatios[1]; set => SetRatio(1, value); }
        public int TurboRatio3 { get => _turboRatios[2]; set => SetRatio(2, value); }
        public int TurboRatio4 { get => _turboRatios[3]; set => SetRatio(3, value); }
        public int TurboRatio5 { get => _turboRatios[4]; set => SetRatio(4, value); }
        public int TurboRatio6 { get => _turboRatios[5]; set => SetRatio(5, value); }

        private int _syncAllValue = 47;
        public int SyncAllValue
        {
            get => _syncAllValue;
            set => SetProperty(ref _syncAllValue, Math.Clamp(value, TuningProfile.MinRatio, TuningProfile.MaxRatio));
        }

        private int _ringMaxRatio = 42;
        public int RingMaxRatio
        {
            get => _ringMaxRatio;
            set => SetClamped(ref _ringMaxRatio, value, TuningProfile.MinRatio, TuningProfile.MaxRatio);
        }

        private int _ringMinRatio = 8;
        public int RingMinRatio
        {
            get => _ringMinRatio;
            set => SetClamped(ref _ringMinRatio, value, TuningProfile.MinRatio, TuningProfile.MaxRatio);
        }

        private int _avx2Offset;
        public int Avx2Offset
        {
            get => _avx2Offset;
            set => SetClamped(ref _avx2Offset, value, TuningProfile.MinAvx2Offset, TuningProfile.MaxAvx2Offset);
        }

        // ---- Card 3: power limits & HWP ----------------------------------------------------

        private double _pl1W = 95.0;
        public double Pl1W
        {
            get => _pl1W;
            set => SetClamped(ref _pl1W, value, TuningProfile.MinPl1W, TuningProfile.MaxPl1W);
        }

        private double _pl2W = 130.0;
        public double Pl2W
        {
            get => _pl2W;
            set => SetClamped(ref _pl2W, value, TuningProfile.MinPl2W, TuningProfile.MaxPl2W);
        }

        private bool _pl1Enabled = true;
        public bool Pl1Enabled { get => _pl1Enabled; set => SetDirty(ref _pl1Enabled, value); }

        private bool _pl2Enabled = true;
        public bool Pl2Enabled { get => _pl2Enabled; set => SetDirty(ref _pl2Enabled, value); }

        private int _tauSec = 28;
        public int TauSec
        {
            get => _tauSec;
            set => SetClamped(ref _tauSec, value, TuningProfile.MinTauSec, TuningProfile.MaxTauSec);
        }

        private int _tccActivationOffset;

        /// <summary>
        /// TCC Activation Offset in °C (0..15): the throttle point moves from TjMax down to
        /// TjMax minus this value. Inert while the control is unsupported (see
        /// <see cref="IsTccOffsetSupported"/>): the value cannot be applied, so an edit is ignored
        /// instead of making the tab look pending. It is still loaded from and saved with a profile.
        /// </summary>
        public int TccActivationOffset
        {
            get => _tccActivationOffset;
            set
            {
                if (!IsTccOffsetSupported) return;
                var clamped = Math.Clamp(value, TuningProfile.MinTccActivationOffset, TuningProfile.MaxTccActivationOffset);
                if (!SetProperty(ref _tccActivationOffset, clamped)) return;
                OnPropertyChanged(nameof(TjMaxLimitText));
                MarkDirty();
            }
        }

        /// <summary>
        /// Effective throttle point for the offset currently shown in the editor, e.g.
        /// "TJ MAX LIMIT: 90 °C (offset 10 °C)"; N/A while the control cannot be used.
        /// </summary>
        public string TjMaxLimitText
        {
            get
            {
                var tjMax = _pawnIo?.TjMaxC ?? double.NaN;
                if (!IsTccOffsetSupported || double.IsNaN(tjMax) || tjMax <= 0) return "TJ MAX LIMIT: N/A";
                return "TJ MAX LIMIT: " + (tjMax - _tccActivationOffset).ToString("0", CultureInfo.InvariantCulture) +
                       " °C (offset " + _tccActivationOffset.ToString(CultureInfo.InvariantCulture) + " °C)";
            }
        }

        private int _epp = 128;

        /// <summary>
        /// Speed Shift EPP. Inert while the loaded module cannot reach MSR 0x774: the value cannot
        /// be applied, so an edit is ignored instead of making the tab look pending. It is still
        /// loaded from and saved with a profile.
        /// </summary>
        public int Epp
        {
            get => _epp;
            set
            {
                if (!IsEppSupported) return;
                SetClamped(ref _epp, value, TuningProfile.MinEpp, TuningProfile.MaxEpp);
            }
        }

        private bool _bdProchot = true;

        /// <summary>
        /// BD PROCHOT. Inert while the loaded module cannot reach MSR 0x1FC; see <see cref="Epp"/>.
        /// </summary>
        public bool BdProchot
        {
            get => _bdProchot;
            set
            {
                if (!IsBdProchotSupported) return;
                SetDirty(ref _bdProchot, value);
            }
        }

        private bool _reapplyOnResume;
        public bool ReapplyOnResume { get => _reapplyOnResume; set => SetDirty(ref _reapplyOnResume, value); }

        /// <summary>
        /// Profile-scoped consent to switch PawnIO ON when this profile is loaded or re-applied at
        /// startup. JSON-only field (no XAML control): it is captured and restored with the profile.
        /// </summary>
        private bool _autoEnablePawnIo = true;

        public bool AutoEnablePawnIo
        {
            get => _autoEnablePawnIo;
            set => SetDirty(ref _autoEnablePawnIo, value);
        }

        /// <summary>Startup opt-in mirror of config.json; saved immediately, never ACCEPT/DISCARD.</summary>
        public bool ApplyTuningProfileOnStartup
        {
            get => _settings?.ApplyTuningProfileOnStartup ?? false;
            set
            {
                if (_settings == null) return;
                if (_settings.ApplyTuningProfileOnStartup == value) return;
                _settings.ApplyTuningProfileOnStartup = value;
                OnPropertyChanged();
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        // ---- Profile bar -------------------------------------------------------------------

        public ObservableCollection<string> Profiles { get; } = new ObservableCollection<string>();

        private string _profileName = string.Empty;
        public string ProfileName
        {
            get => _profileName;
            set => SetProperty(ref _profileName, value ?? string.Empty);
        }

        private string _selectedProfile;
        public string SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                if (!SetProperty(ref _selectedProfile, value)) return;
                OnPropertyChanged(nameof(CanDeleteProfile));
                if (!_isSettingProfileProgrammatically && !string.IsNullOrWhiteSpace(value))
                    LoadProfileByName(value);
            }
        }

        /// <summary>
        /// True when a valid saved profile is selected and the PawnIO backend is ready.
        /// False when no profile is selected, the selected name is not found in storage,
        /// or the backend is not ready (controls are disabled).
        /// </summary>
        public bool CanDeleteProfile => ControlsEnabled && !string.IsNullOrWhiteSpace(SelectedProfile) && Profiles.Any(p => string.Equals(p, SelectedProfile, StringComparison.OrdinalIgnoreCase));

        private bool _isSettingProfileProgrammatically;
        private string _activeProfileName = NoneProfileName;
        private string _acceptedProfileName = NoneProfileName;
        private TuningProfile _acceptedSnapshot;
        private bool _suppressDirty;

        private bool _hasPendingChanges;
        public bool HasPendingChanges
        {
            get => _hasPendingChanges;
            private set
            {
                if (_hasPendingChanges == value) return;
                _hasPendingChanges = value;
                OnPropertyChanged();
                PendingChangesChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        // ---- Commands ----------------------------------------------------------------------

        public ICommand InstallDriverCommand { get; }
        public ICommand SelectFivrModeCommand { get; }
        public ICommand SyncAllCoresCommand { get; }
        public ICommand ReadFromCpuCommand { get; }
        public ICommand ResetDefaultsCommand { get; }
        public ICommand ApplyNowCommand { get; }
        public ICommand ClearThrottleLogsCommand { get; }
        public ICommand SaveProfileCommand { get; }
        public ICommand DeleteProfileCommand { get; }
        public ICommand AcceptChangesCommand { get; }
        public ICommand DiscardChangesCommand { get; }
        public ICommand ExportProfileCommand { get; }
        public ICommand ImportProfileCommand { get; }

        /// <summary>Command to open the CPU test window.</summary>
        public ICommand OpenCpuTestCommand { get; private set; }

        public TuningViewModel(IPawnIoOcService pawnIo, IProfileStore store, ILogService log,
            AppSettings settings = null, string appDirectory = null)
        {
            _pawnIo = pawnIo;
            _store = store;
            _log = log;
            _settings = settings;
            _appDirectory = string.IsNullOrWhiteSpace(appDirectory) ? AppContext.BaseDirectory : appDirectory;

            // Initialize PawnIO master switch state from service
            if (_pawnIo != null)
            {
                _pawnIoEnabled = _pawnIo.IsEnabled;
                UpdatePawnIoUiState();
                RefreshPawnIoState();
            }

            InstallDriverCommand = new RelayCommand(async () => await InstallDriverAsync());
            SelectFivrModeCommand = new RelayCommand(param => SelectFivrMode(ParseFivrMode(param)));
            SyncAllCoresCommand = new RelayCommand(SyncAllCores);
            ReadFromCpuCommand = new RelayCommand(ReadFromCpu);
            ResetDefaultsCommand = new RelayCommand(ResetDefaults);
            ApplyNowCommand = new RelayCommand(ApplyNow);
            ClearThrottleLogsCommand = new RelayCommand(ClearThrottleLogs);
            SaveProfileCommand = new RelayCommand(SaveProfile);
            DeleteProfileCommand = new RelayCommand(DeleteProfile, () => CanDeleteProfile);
            AcceptChangesCommand = new RelayCommand(AcceptChanges);
            DiscardChangesCommand = new RelayCommand(RejectChanges);
            ExportProfileCommand = new RelayCommand(ExportProfile);
            ImportProfileCommand = new RelayCommand(ImportProfile);

            // Initialize PawnIO master switch command and state
            TogglePawnIoCommand = new RelayCommand(async () => await SetPawnIoEnabledAsync(!_pawnIoEnabled));

            RefreshProfiles();
            ResetBaseline();
            RefreshTelemetry();

            // Initialize CPU TEST command
            OpenCpuTestCommand = new RelayCommand(OpenCpuTestWindow);

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _timer.Tick += (_, _) => RefreshTelemetry();
            _timer.Start();

            // Force binding refresh for PawnIO computed properties after DataContext is set
            OnPropertyChanged(nameof(IsPawnIoReady));
            OnPropertyChanged(nameof(IsDriverInstalled));
            OnPropertyChanged(nameof(IsModuleLoaded));
            OnPropertyChanged(nameof(IsOverclockingLocked));
            OnPropertyChanged(nameof(IsPowerLimitLocked));
            OnPropertyChanged(nameof(ControlsEnabled));
            OnPropertyChanged(nameof(ShowNotReadyOverlay));
        }

        public void Dispose() => _timer.Stop();

        /// <summary>
        /// Forces a refresh of all PawnIO-related computed properties to notify bindings.
        /// Call this after changing DataContext or when PawnIO state changes externally.
        /// </summary>
        public void RefreshPawnIoState()
        {
            OnPropertyChanged(nameof(IsPawnIoReady));
            OnPropertyChanged(nameof(IsDriverInstalled));
            OnPropertyChanged(nameof(IsModuleLoaded));
            OnPropertyChanged(nameof(IsOverclockingLocked));
            OnPropertyChanged(nameof(IsPowerLimitLocked));
            OnPropertyChanged(nameof(ControlsEnabled));
            OnPropertyChanged(nameof(ShowNotReadyOverlay));
        }

        /// <summary>
        /// Resets all PawnIO-related properties to their default values to force binding refresh.
        /// Call this before creating a new ViewModel with different PawnIO state in tests.
        /// </summary>
        public void ResetPawnIoBindings()
        {
            // Reset backing fields to defaults
            _pawnIoEnabled = false;
            _showNotReadyOverlay = true; // Default: show overlay when not ready
            
            // Force binding refresh for all PawnIO-related properties
            OnPropertyChanged(nameof(IsPawnIoReady));
            OnPropertyChanged(nameof(IsDriverInstalled));
            OnPropertyChanged(nameof(IsModuleLoaded));
            OnPropertyChanged(nameof(IsOverclockingLocked));
            OnPropertyChanged(nameof(IsPowerLimitLocked));
            OnPropertyChanged(nameof(ControlsEnabled));
            OnPropertyChanged(nameof(ShowNotReadyOverlay));
        }

        // ---- PawnIO master switch async toggle --------------------------------------------

        // ---- Dirty tracking helpers --------------------------------------------------------

        private void MarkDirty()
        {
            if (_suppressDirty) return;
            HasPendingChanges = true;
        }

        private void SetDirty<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string name = null)
        {
            if (SetProperty(ref field, value, name)) MarkDirty();
        }

        private void SetClamped(ref double field, double value, double min, double max,
            [System.Runtime.CompilerServices.CallerMemberName] string name = null)
        {
            var clamped = double.IsFinite(value) ? Math.Clamp(value, min, max) : min;
            if (SetProperty(ref field, clamped, name)) MarkDirty();
        }

        private void SetClamped(ref int field, int value, int min, int max,
            [System.Runtime.CompilerServices.CallerMemberName] string name = null)
        {
            var clamped = Math.Clamp(value, min, max);
            if (SetProperty(ref field, clamped, name)) MarkDirty();
        }

        private void SetRatio(int index, int value, [System.Runtime.CompilerServices.CallerMemberName] string name = null)
        {
            // Below the base multiplier the CPU ignores the ratio, so it is clamped to that floor.
            var clamped = Math.Clamp(value, MinCoreTurboRatio, TuningProfile.MaxRatio);
            if (_turboRatios[index] == clamped) return;
            _turboRatios[index] = clamped;
            OnPropertyChanged(name);
            MarkDirty();
        }

        private void SelectFivrMode(FivrMode mode)
        {
            if (_fivrMode == mode) return;
            _fivrMode = mode;
            OnPropertyChanged(nameof(IsAdaptiveMode));
            OnPropertyChanged(nameof(IsStaticMode));
            OnPropertyChanged(nameof(IsStaticTargetEnabled));
            MarkDirty();
        }

        private static FivrMode ParseFivrMode(object parameter)
        {
            var text = parameter?.ToString();
            if (string.Equals(text, "Static", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "StaticOverride", StringComparison.OrdinalIgnoreCase))
                return FivrMode.StaticOverride;
            return FivrMode.Adaptive;
        }

        private void SyncAllCores()
        {
            for (var i = 0; i < 6; i++) SetRatio(i, SyncAllValue, "TurboRatio" + (i + 1));
        }

        // ---- Telemetry ---------------------------------------------------------------------

        private ulong _prevPkgEnergy;
        private long _energyTicks;
        private bool _energySeeded;

        private void RefreshTelemetry()
        {
            var pawn = _pawnIo;
            if (pawn == null) return;

            // First: a base-ratio floor that just became known re-clamps the core multipliers
            // before the bindings below refresh the sliders.
            SyncCoreRatioFloor();

            OnPropertyChanged(nameof(PawnIoEnabled));
            OnPropertyChanged(nameof(IsPawnIoReady));
            OnPropertyChanged(nameof(IsDriverInstalled));
            OnPropertyChanged(nameof(IsModuleLoaded));
            OnPropertyChanged(nameof(DriverStatusText));
            OnPropertyChanged(nameof(CanInstallDriver));
            OnPropertyChanged(nameof(PawnIoButtonText));
            OnPropertyChanged(nameof(PawnIoButtonToolTip));
            OnPropertyChanged(nameof(OverlayTitle));
            OnPropertyChanged(nameof(IsPawnIoBusy));
            OnPropertyChanged(nameof(OverlayText));
            OnPropertyChanged(nameof(ControlsEnabled));
            OnPropertyChanged(nameof(ShowNotReadyOverlay));
            OnPropertyChanged(nameof(ControlsOpacity));
            OnPropertyChanged(nameof(IsOverclockingLocked));
            OnPropertyChanged(nameof(IsPowerLimitLocked));
            OnPropertyChanged(nameof(OcLockText));
            OnPropertyChanged(nameof(PlLockText));
            OnPropertyChanged(nameof(IsOcLockKnown));
            OnPropertyChanged(nameof(OcLockToolTip));
            OnPropertyChanged(nameof(IsEppSupported));
            OnPropertyChanged(nameof(IsEppUnsupported));
            OnPropertyChanged(nameof(EppToolTip));
            OnPropertyChanged(nameof(IsBdProchotSupported));
            OnPropertyChanged(nameof(IsBdProchotUnsupported));
            OnPropertyChanged(nameof(BdProchotToolTip));
            OnPropertyChanged(nameof(IsTccOffsetSupported));
            OnPropertyChanged(nameof(IsTccOffsetUnsupported));
            OnPropertyChanged(nameof(TccOffsetUnsupportedNote));
            OnPropertyChanged(nameof(TccOffsetToolTip));
            OnPropertyChanged(nameof(TjMaxLimitText));
            OnPropertyChanged(nameof(CanClearThrottleLogs));

            if (!pawn.IsReady)
            {
                PackagePowerText = "-- W";
                CoreVidText = "-- V";
                PackageDieText = "-- °C";
                ResetThrottleBadges();
                return;
            }

            if (pawn.TryReadMsr(Msr.PkgEnergyStatus, out var pkgRaw))
            {
                var energyUnitJ = pawn.RapEnergyUnitJ;
                var now = Stopwatch.GetTimestamp();
                var pkg = pkgRaw & 0xFFFFFFFF;
                if (_energySeeded && energyUnitJ > 0 && !double.IsNaN(energyUnitJ))
                {
                    var seconds = Stopwatch.GetElapsedTime(_energyTicks).TotalSeconds;
                    if (seconds > 0)
                    {
                        var dPkg = (pkg - _prevPkgEnergy) & 0xFFFFFFFF;
                        PackagePowerText = (dPkg * energyUnitJ / seconds).ToString("0.0", CultureInfo.InvariantCulture) + " W";
                    }
                }
                _prevPkgEnergy = pkg;
                _energyTicks = now;
                _energySeeded = true;
            }

            if (pawn.TryReadMsr(Msr.PerfStatus, out var perfStatus))
                CoreVidText = (((perfStatus >> 32) & 0xFFFF) / 8192.0).ToString("0.000", CultureInfo.InvariantCulture) + " V";

            var tjMax = pawn.TjMaxC;
            if (tjMax > 0 && !double.IsNaN(tjMax) && pawn.TryReadMsr(Msr.PackageThermStatus, out var therm))
                PackageDieText = (tjMax - ((therm >> 16) & 0x7F)).ToString("0", CultureInfo.InvariantCulture) + " °C";

            if (pawn.TryReadThrottleLimits(out var limits)) UpdateThrottleBadges(limits);
            else ResetThrottleBadges();
        }

        /// <summary>
        /// Drives the three limit badges from one telemetry pass: bright while a limit is active,
        /// dim amber when one only latched since the last CLEAR, neutral otherwise. The tooltips
        /// are rebuilt only when the state really changed, so a steady tick allocates nothing.
        /// </summary>
        private void UpdateThrottleBadges(ThrottleLimitState state)
        {
            if (_shownThrottleState.HasValue && _shownThrottleState.Value.Equals(state)) return;
            _shownThrottleState = state;

            ThermalThrottling = state.ThermalActive;
            PowerLimitThrottling = state.PowerLimitActive;
            CurrentLimitThrottling = state.CurrentLimitActive;
            ThermalSticky = state.ThermalSticky;
            PowerLimitSticky = state.PowerLimitSticky;
            CurrentLimitSticky = state.CurrentLimitSticky;

            ThermalToolTip = state.ThermalActive
                ? ThermalActiveToolTip
                : LatchedToolTip("thermal", state, PawnIoOcService.ThermalLimitReasons, ThermalNeutralToolTip);
            PowerLimitToolTip = state.PowerLimitActive
                ? PowerLimitActiveToolTip
                : LatchedToolTip("power", state, PawnIoOcService.PowerLimitReasons, PowerLimitNeutralToolTip);
            CurrentLimitToolTip = state.CurrentLimitActive
                ? CurrentLimitActiveToolTip
                : LatchedToolTip("current / EDP", state, PawnIoOcService.CurrentLimitReasons, CurrentLimitNeutralToolTip);
        }

        /// <summary>Neutral badges while no limit state is available (backend not ready).</summary>
        private void ResetThrottleBadges()
        {
            _shownThrottleState = null;
            ThermalThrottling = false;
            PowerLimitThrottling = false;
            CurrentLimitThrottling = false;
            ThermalSticky = false;
            PowerLimitSticky = false;
            CurrentLimitSticky = false;
            ThermalToolTip = ThermalNeutralToolTip;
            PowerLimitToolTip = PowerLimitNeutralToolTip;
            CurrentLimitToolTip = CurrentLimitNeutralToolTip;
        }

        /// <summary>
        /// Tooltip for a badge that is not active: which of its limits latched since the last
        /// CLEAR and where (core 0x64F / ring 0x6B1), or the neutral text when nothing did.
        /// </summary>
        private static string LatchedToolTip(string badge, ThrottleLimitState state,
            PerfLimitReason reasons, string neutral)
        {
            var parts = new List<string>(2);
            var core = (state.CoreLog & reasons);
            var ring = (state.RingLog & reasons);
            if (core != 0) parts.Add("core " + PawnIoOcService.DescribeLimitReasons(core));
            if (ring != 0) parts.Add("ring " + PawnIoOcService.DescribeLimitReasons(ring));
            return parts.Count == 0
                ? neutral
                : $"No {badge} limit is active right now. Latched since the last CLEAR: {string.Join("; ", parts)}.";
        }

        /// <summary>Headless test hook: one synchronous telemetry pass without any dispatcher.</summary>
        internal void RefreshTelemetryForTests() => RefreshTelemetry();

        // ---- Throttle-limit log CLEAR -------------------------------------------------------

        /// <summary>The CLEAR button only makes sense with a ready backend; it is hidden otherwise.</summary>
        public bool CanClearThrottleLogs => IsPawnIoReady;

        /// <summary>Opens the CPU stress test and benchmark window.</summary>
        public void OpenCpuTestWindow()
        {
            try
            {
                if (_cpuTestWindow != null && _cpuTestWindow.IsLoaded)
                {
                    if (_cpuTestWindow.WindowState == WindowState.Minimized)
                    {
                        _cpuTestWindow.WindowState = WindowState.Normal;
                    }
                    _cpuTestWindow.Activate();
                    return;
                }

                if (_cpuTestWindow != null)
                {
                    _cpuTestWindow = null;
                }

                var pawn = _pawnIo as PawnIoOcService;
                var telemetry = new CpuTestTelemetrySource(pawn);
                var store = new CpuTestResultStore(_appDirectory);
                var engine = new CpuStressEngine(telemetry, _log);
                var vm = new CpuTestViewModel(engine, store, pawn, _log);
                var window = new CpuTestWindow(vm);

                window.Topmost = true;

                // Set owner and center if possible
                var owner = Application.Current?.MainWindow;
                if (owner != null && owner.IsVisible && owner != window)
                {
                    window.Owner = owner;
                    window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                }
                else
                {
                    window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }

                _cpuTestWindow = window;
                _cpuTestWindow.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_cpuTestWindow, window))
                    {
                        _cpuTestWindow = null;
                    }
                };

                window.Show();
            }
            catch (Exception ex)
            {
                _log.Error("CPU TEST: failed to open window. " + ex.Message);
            }
        }

        /// <summary>
        /// Clears the latched limit logs behind the dim badges. Never throws and never leaves the
        /// UI in a blocking state: the backend does two MSR reads and at most two writes through
        /// the same in-memory PawnIO request the telemetry tick already issues.
        /// </summary>
        private void ClearThrottleLogs()
        {
            var pawn = _pawnIo;
            if (pawn == null || !pawn.IsReady)
            {
                _log?.User("Throttle limit logs not cleared: the PawnIO backend is not ready.");
                return;
            }

            ThrottleLogClearResult result;
            try
            {
                result = pawn.ClearThrottleLogs();
            }
            catch (Exception ex)
            {
                _log?.Warn($"Throttle limit logs could not be cleared: {ex.Message}");
                return;
            }

            RefreshTelemetry();
            _log?.User(DescribeThrottleLogClear(result));
        }

        /// <summary>One readable sentence for the user log, e.g. "Throttle limit logs hidden by a software baseline (...)".</summary>
        internal static string DescribeThrottleLogClear(ThrottleLogClearResult result)
        {
            if (result == ThrottleLogClearResult.NothingLatched)
                return "Throttle limit logs: nothing was latched.";

            var parts = new List<string>(2);
            if ((result & ThrottleLogClearResult.HardwareCleared) != 0) parts.Add("cleared in the hardware");
            if ((result & ThrottleLogClearResult.SoftwareBaseline) != 0)
                parts.Add("hidden by a software baseline (the module refuses the MSR write), so a new limit hit will show up again");
            return "Throttle limit logs " + string.Join(" and ", parts) + ".";
        }

        // ---- Actions -----------------------------------------------------------------------

        private async System.Threading.Tasks.Task InstallDriverAsync()
        {
            try
            {
                _log?.User("Installing PawnIO via winget (this may take a moment)...");
                await _pawnIo.InstallDriverViaWingetAsync().ConfigureAwait(false);
                UiDispatcher.Invoke(RefreshTelemetry);
            }
            catch (Exception ex)
            {
                _log?.Warn($"PawnIO install failed: {ex.Message}");
            }
        }

        // ---- PawnIO master switch async toggle --------------------------------------------

        /// <summary>Updates PawnIO UI state and notifies bindings. Call after changing PawnIO service or enabling/disabling.</summary>
        public void UpdatePawnIoUiState()
        {
            var log = _log;
            if (_pawnIo == null) return;

            _isPawnIoBusy = false;
            _controlsOpacity = 1.0;

            var isReady = IsPawnIoReady;
            var isEnabled = _pawnIo.IsEnabled;
            var isDriverPresent = IsDriverPresent;

            // Update enabled state proxy
            PawnIoEnabled = isEnabled;

            // Update button text and tooltip based on driver presence and current state
            if (!isDriverPresent)
            {
                _pawnIoButtonText = "PAWNIO OC N/A";
                _pawnIoButtonToolTip = "PawnIO is not installed. Use INSTALL PAWNIO first.";
                _overlayTitle = "PAWNIO SUPPORT OFF";
                _overlayText = "The optional PawnIO overclocking backend is not available. Install PawnIO.sys and IntelMSR.bin from C:\\Program Files\\PawnIO to enable this feature.";
            }
            else if (!isReady)
            {
                _pawnIoButtonText = "PAWNIO OC N/A";
                _pawnIoButtonToolTip = "PawnIO backend is not ready (module not loaded or driver error).";
                _overlayTitle = "PAWNIO NOT READY";
                _overlayText = "PawnIO backend enabled but not ready (driver or module unavailable).";
            }
            else
            {
                // Driver present and ready - show toggle button with appropriate text
                _pawnIoButtonText = isEnabled ? "PAWNIO OC OFF" : "PAWNIO OC ON";
                if (isEnabled)
                    _pawnIoButtonToolTip = "PawnIO support is ON. AWR7+ opens PawnIO and loads IntelMSR.bin for TUNING and CPU die telemetry. Click to stop using the driver; values already written to the CPU are not reverted.";
                else
                    _pawnIoButtonToolTip = "PawnIO support is OFF. AWR7+ does not open the PawnIO driver or load IntelMSR.bin; CPU die telemetry and CPU-driven fan curves fall back to the motherboard sensor. Click to enable. Values already written to the CPU are not reverted.";
                _overlayTitle = string.Empty;
                _overlayText = string.Empty;
            }

            // Update opacity for controls
            if (_pawnIoEnabled && isReady)
                _controlsOpacity = 1.0;
            else
                _controlsOpacity = 0.45;

            // Update show not ready overlay state with backing field to ensure bindings refresh properly
            var shouldShow = !_pawnIoEnabled || !isReady;
            log?.Debug($"UpdatePawnIoUiState: PawnIoEnabled={_pawnIoEnabled}, isReady={isReady} -> ShowNotReadyOverlay={shouldShow}");
            SetProperty(ref _showNotReadyOverlay, shouldShow);
            OnPropertyChanged(nameof(ShowNotReadyOverlay));
        }

        private async System.Threading.Tasks.Task SetPawnIoEnabledAsync(bool enable)
        {
            try
            {
                // Prevent concurrent operations
                if (_isPawnIoBusy) return;
                _isPawnIoBusy = true;

                var log = _log;
                var pawnIo = _pawnIo;

                if (enable && !IsDriverPresent)
                {
                    log?.User("Cannot enable PawnIO: driver not installed.");
                    UpdatePawnIoUiState();
                    return;
                }

                if (!enable && IsDriverPresent && pawnIo.IsEnabled)
                {
                    // Switching OFF: keep editor values, write nothing, do not accept/discard pending edits
                    log?.User("PawnIO overclocking control disabled. Editor values are preserved.");
                    await Task.Run(() => pawnIo.SetEnabled(false)).ConfigureAwait(false);
                    _pawnIoEnabled = false;
                }
                else if (enable && IsDriverPresent && !pawnIo.IsEnabled)
                {
                    // Switching ON: enable the backend
                    log?.User("PawnIO overclocking control enabled.");
                    await Task.Run(() => pawnIo.SetEnabled(true)).ConfigureAwait(false);
                    _pawnIoEnabled = true;
                }
                else
                {
                    // State unchanged or driver not present
                    var isEnabled = pawnIo?.IsEnabled ?? false;
                    if (log != null) log?.User($"PawnIO state is already {(isEnabled ? "enabled" : "disabled")}.");
                }

                UiDispatcher.Invoke(() =>
                {
                    // The master switch is persisted on the UI thread: config.json is only ever
                    // mutated there, so the scheduled writer always sees a consistent snapshot.
                    PersistPawnIoEnabled(pawnIo.IsEnabled);
                    UpdatePawnIoUiState();
                    RefreshTelemetry();
                });
            }
            catch (Exception ex)
            {
                _log?.Warn($"PawnIO toggle failed: {ex.Message}");
            }
            finally
            {
                _isPawnIoBusy = false;
                OnPropertyChanged(nameof(IsPawnIoBusy));
                OnPropertyChanged(nameof(CanTogglePawnIo));
                OnPropertyChanged(nameof(PawnIoButtonText));
                OnPropertyChanged(nameof(OverlayTitle));
                OnPropertyChanged(nameof(OverlayText));
                OnPropertyChanged(nameof(DriverStatusText));
            }
        }

        /// <summary>
        /// Persists the PawnIO master switch (config.json PawnIoEnabled) whenever the user toggles
        /// PAWNIO OC, so the next launch opens the backend again without a second opt-in step.
        /// </summary>
        private void PersistPawnIoEnabled(bool enabled)
        {
            if (_settings == null) return;
            if (_settings.PawnIoEnabled == enabled) return;
            _settings.PawnIoEnabled = enabled;
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ReadFromCpu()
        {
            var pawn = _pawnIo;
            if (!pawn.IsReady)
            {
                _log?.User("PawnIO driver is not ready; cannot read the CPU state.");
                SetOperationStatus("READ FROM CPU skipped: the PawnIO backend is not ready.", isError: true);
                return;
            }

            // Start from the current editor values: a section whose read fails keeps what the
            // editor already shows instead of silently falling back to a profile default.
            var profile = CaptureProfile("live");
            var unread = new List<string>();

            if (pawn.ReadFivrVoltage(FivrDomain.IaCore, out var ia))
            {
                profile.FivrMode = ia.OverrideMode ? FivrMode.StaticOverride : FivrMode.Adaptive;
                profile.IaCoreOffsetMv = RoundMillivolts(ia.OffsetMv);
                profile.IaCoreTargetMv = RoundMillivolts(ia.TargetMv);
            }
            else unread.Add(TuningSection.IaCoreVoltage);

            if (pawn.ReadFivrVoltage(FivrDomain.Ring, out var ring)) profile.RingOffsetMv = RoundMillivolts(ring.OffsetMv);
            else unread.Add(TuningSection.RingVoltage);

            if (pawn.ReadFivrVoltage(FivrDomain.Gt, out var gt)) profile.GtOffsetMv = RoundMillivolts(gt.OffsetMv);
            else unread.Add(TuningSection.GtVoltage);

            var ratios = new byte[6];
            if (pawn.ReadTurboRatioLimits(ratios))
                for (var i = 0; i < 6; i++) profile.TurboRatios[i] = ratios[i];
            else unread.Add(TuningSection.TurboRatios);

            if (pawn.ReadUncoreRatio(out var ringMax, out var ringMin))
            {
                profile.RingMaxRatio = ringMax;
                profile.RingMinRatio = ringMin;
            }
            else unread.Add(TuningSection.RingRatio);

            if (pawn.ReadAvx2NegativeOffset(out var avx2)) profile.Avx2NegativeOffset = avx2;
            else unread.Add(TuningSection.Avx2Offset);

            if (pawn.ReadIccMax(out var iccmax)) profile.IccMaxA = iccmax;
            else unread.Add(TuningSection.IccMax);

            if (pawn.ReadPackagePowerLimits(out var pl))
            {
                profile.Pl1W = pl.Pl1W;
                profile.Pl2W = pl.Pl2W;
                profile.Pl1Enabled = pl.Pl1Enabled;
                profile.Pl2Enabled = pl.Pl2Enabled;
                profile.TauSec = pl.TauSec;
            }
            else unread.Add(TuningSection.PowerLimits);

            if (IsTccOffsetSupported)
            {
                if (pawn.ReadTccActivationOffset(out var tccOffset)) profile.TccActivationOffset = tccOffset;
                else unread.Add(TuningSection.TccOffset);
            }

            // Registers the module cannot reach are simply not read: the profile value stays.
            if (IsEppSupported)
            {
                if (pawn.ReadSpeedShiftEpp(out var epp)) profile.Epp = epp;
                else unread.Add(TuningSection.SpeedEpp);
            }

            if (IsBdProchotSupported)
            {
                if (pawn.ReadBdProchot(out var prochot)) profile.BdProchot = prochot;
                else unread.Add(TuningSection.BdProchot);
            }

            TuningProfile.Normalize(profile);
            LoadIntoUi(profile);
            _acceptedSnapshot = profile.Clone();
            _activeProfileName = NoneProfileName;
            HasPendingChanges = false;

            var text = TuningApplyResult.DescribeRead(unread);
            SetOperationStatus(text, isError: unread.Count > 0);
            _log?.User(unread.Count == 0
                ? "TUNING values refreshed from the CPU."
                : "TUNING values refreshed from the CPU, but some sections could not be read: " + text);
        }

        /// <summary>
        /// FIVR voltage codes are 1000/1024 mV apart, so a decoded offset carries up to seven
        /// decimals (e.g. -22.4609375). One decimal is ten times finer than the hardware step,
        /// the rounded value re-encodes to the same code, and it fits the edit box.
        /// </summary>
        internal static double RoundMillivolts(double millivolts)
            => double.IsNaN(millivolts) || double.IsInfinity(millivolts)
                ? 0.0
                : Math.Round(millivolts, 1, MidpointRounding.AwayFromZero);

        private void ResetDefaults()
        {
            LoadIntoUi(TuningProfile.CreateDefaults());
            MarkDirty();
            _log?.User("TUNING controls reset to safe defaults (APPLY NOW to write them).");
        }

        private void ApplyNow()
        {
            if (!_pawnIo.IsReady)
            {
                _log?.User("PawnIO driver is not ready; nothing was applied.");
                SetOperationStatus("APPLY NOW skipped: the PawnIO backend is not ready - nothing was written.",
                    isError: true);
                return;
            }

            // Only sections the module can reach are written; "applied" is claimed only when the
            // CPU accepted every one of them.
            var result = ApplyProfile(CaptureProfile("live"));
            SetOperationStatus(result.DescribeApply(), isError: !result.AllAttemptedWritten);
            _log?.User(result.AllAttemptedWritten
                ? "TUNING values applied to the CPU."
                : result.DescribeApply());
            LogApplyNotes(result);
        }

        /// <summary>Detail lines (e.g. a FIVR offset moved onto the hardware step) follow the outcome.</summary>
        private void LogApplyNotes(TuningApplyResult result)
        {
            if (_log == null) return;
            foreach (var note in result.Notes) _log.User(note);
        }

        /// <summary>
        /// Writes a normalized profile straight to the CPU MSRs via PawnIO and records, section
        /// by section, whether the backend accepted the write. SPEED EPP and BD PROCHOT are written
        /// only when the loaded module exposes their registers; otherwise they take no part in the
        /// apply at all, so APPLY never looks like it changed them.
        /// </summary>
        private TuningApplyResult ApplyProfile(TuningProfile profile)
        {
            TuningProfile.Normalize(profile);
            var pawn = _pawnIo;
            var result = new TuningApplyResult();

            // The mode selector + target drive the IA core plane; ring/GT stay adaptive offsets.
            var isStatic = profile.FivrMode == FivrMode.StaticOverride;
            WriteFivrOffset(result, FivrDomain.IaCore, TuningSection.IaCoreVoltage,
                profile.IaCoreOffsetMv, isStatic, profile.IaCoreTargetMv);
            WriteFivrOffset(result, FivrDomain.Ring, TuningSection.RingVoltage, profile.RingOffsetMv, false, 0);
            WriteFivrOffset(result, FivrDomain.Gt, TuningSection.GtVoltage, profile.GtOffsetMv, false, 0);

            var ratios = new byte[6];
            for (var i = 0; i < 6; i++) ratios[i] = (byte)profile.TurboRatios[i];
            result.Add(TuningSection.TurboRatios, pawn.WriteTurboRatioLimits(ratios));
            result.Add(TuningSection.RingRatio, pawn.WriteUncoreRatio(profile.RingMaxRatio, profile.RingMinRatio));
            result.Add(TuningSection.Avx2Offset, pawn.WriteAvx2NegativeOffset(profile.Avx2NegativeOffset));
            result.Add(TuningSection.IccMax, pawn.WriteIccMax(profile.IccMaxA));
            result.Add(TuningSection.PowerLimits, pawn.WritePackagePowerLimits(new PackagePowerLimitState(
                profile.Pl1W, profile.Pl2W, profile.Pl1Enabled, profile.Pl2Enabled, profile.TauSec)));

            // The TCC offset needs a module that exposes a writable MSR 0x1A2; otherwise it is no
            // part of the apply, exactly like EPP / BD PROCHOT below.
            if (IsTccOffsetSupported)
                result.Add(TuningSection.TccOffset, pawn.WriteTccActivationOffset(profile.TccActivationOffset));

            // Registers the module cannot reach are not written: they are no part of the apply.
            if (IsEppSupported) result.Add(TuningSection.SpeedEpp, pawn.WriteSpeedShiftEpp(profile.Epp));

            if (IsBdProchotSupported) result.Add(TuningSection.BdProchot, pawn.WriteBdProchot(profile.BdProchot));

            pawn.AutoReapplyOnResume = profile.ReapplyOnResume;
            return result;
        }

        /// <summary>
        /// Writes one FIVR voltage domain and, when the CPU accepted it, notes how far the
        /// hardware step (1000/1024 mV) moved the offset. The editor keeps the typed value; the
        /// note only reports what was really programmed, e.g.
        /// "IA core voltage: -22.0 mV -> -22.5 mV (FIVR step 0.9766 mV)".
        /// </summary>
        private void WriteFivrOffset(TuningApplyResult result, FivrDomain domain, string section,
            double offsetMv, bool overrideMode, double targetMv)
        {
            var written = _pawnIo.WriteFivrVoltage(domain,
                new FivrVoltageState(offsetMv, overrideMode, targetMv, 0));
            result.Add(section, written);
            if (!written) return;

            // The same round trip the CPU applies: millivolts -> 11-bit code -> millivolts.
            var programmedMv = PawnIoOcService.DecodeFivrOffsetMv(PawnIoOcService.EncodeFivrOffsetMv(offsetMv));
            var requestedText = FormatFivrNoteMillivolts(offsetMv);
            var programmedText = FormatFivrNoteMillivolts(programmedMv);
            if (requestedText != programmedText)
                result.Notes.Add($"{section}: {requestedText} mV -> {programmedText} mV (FIVR step 0.9766 mV)");
        }

        private static string FormatFivrNoteMillivolts(double millivolts)
            => millivolts.ToString("0.0", CultureInfo.InvariantCulture);

        private TuningProfile CaptureProfile(string name)
        {
            var profile = new TuningProfile
            {
                Name = name,
                FivrMode = _fivrMode,
                IaCoreOffsetMv = _iaCoreOffsetMv,
                IaCoreTargetMv = _iaCoreTargetMv,
                RingOffsetMv = _ringOffsetMv,
                GtOffsetMv = _gtOffsetMv,
                IccMaxA = _iccmaxA,
                TurboRatios = (int[])_turboRatios.Clone(),
                RingMaxRatio = _ringMaxRatio,
                RingMinRatio = _ringMinRatio,
                Avx2NegativeOffset = _avx2Offset,
                Pl1W = _pl1W,
                Pl2W = _pl2W,
                Pl1Enabled = _pl1Enabled,
                Pl2Enabled = _pl2Enabled,
                TauSec = _tauSec,
                TccActivationOffset = _tccActivationOffset,
                Epp = _epp,
                BdProchot = _bdProchot,
                ReapplyOnResume = _reapplyOnResume,
                AutoEnablePawnIo = _autoEnablePawnIo
            };
            TuningProfile.Normalize(profile);
            return profile;
        }

        private void LoadIntoUi(TuningProfile profile)
        {
            TuningProfile.Normalize(profile);
            // Core multipliers below the CPU's base ratio are ignored by the hardware: clamp the
            // profile itself, so a later APPLY writes exactly what the editor then shows.
            for (var i = 0; i < profile.TurboRatios.Length && i < _turboRatios.Length; i++)
                profile.TurboRatios[i] = Math.Clamp(profile.TurboRatios[i], MinCoreTurboRatio, TuningProfile.MaxRatio);
            _suppressDirty = true;
            try
            {
                _fivrMode = profile.FivrMode;
                _iaCoreOffsetMv = profile.IaCoreOffsetMv;
                _iaCoreTargetMv = profile.IaCoreTargetMv;
                _ringOffsetMv = profile.RingOffsetMv;
                _gtOffsetMv = profile.GtOffsetMv;
                _iccmaxA = profile.IccMaxA;
                Array.Copy(profile.TurboRatios, _turboRatios, 6);
                _ringMaxRatio = profile.RingMaxRatio;
                _ringMinRatio = profile.RingMinRatio;
                _avx2Offset = profile.Avx2NegativeOffset;
                _pl1W = profile.Pl1W;
                _pl2W = profile.Pl2W;
                _pl1Enabled = profile.Pl1Enabled;
                _pl2Enabled = profile.Pl2Enabled;
                _tauSec = profile.TauSec;
                _tccActivationOffset = profile.TccActivationOffset;
                _epp = profile.Epp;
                _bdProchot = profile.BdProchot;
                _reapplyOnResume = profile.ReapplyOnResume;
                _autoEnablePawnIo = profile.AutoEnablePawnIo;
            }
            finally
            {
                _suppressDirty = false;
            }
            RaiseUiChanged();
        }

        private void RaiseUiChanged()
        {
            OnPropertyChanged(nameof(IsAdaptiveMode));
            OnPropertyChanged(nameof(IsStaticMode));
            OnPropertyChanged(nameof(IsStaticTargetEnabled));
            OnPropertyChanged(nameof(IaCoreOffsetMv));
            OnPropertyChanged(nameof(IaCoreTargetMv));
            OnPropertyChanged(nameof(RingOffsetMv));
            OnPropertyChanged(nameof(GtOffsetMv));
            OnPropertyChanged(nameof(IccMaxA));
            for (var i = 0; i < 6; i++) OnPropertyChanged("TurboRatio" + (i + 1));
            OnPropertyChanged(nameof(RingMaxRatio));
            OnPropertyChanged(nameof(RingMinRatio));
            OnPropertyChanged(nameof(Avx2Offset));
            OnPropertyChanged(nameof(Pl1W));
            OnPropertyChanged(nameof(Pl2W));
            OnPropertyChanged(nameof(Pl1Enabled));
            OnPropertyChanged(nameof(Pl2Enabled));
            OnPropertyChanged(nameof(TauSec));
            OnPropertyChanged(nameof(TccActivationOffset));
            OnPropertyChanged(nameof(TjMaxLimitText));
            OnPropertyChanged(nameof(Epp));
            OnPropertyChanged(nameof(BdProchot));
            OnPropertyChanged(nameof(ReapplyOnResume));
            OnPropertyChanged(nameof(AutoEnablePawnIo));
        }

        // ---- Profiles ----------------------------------------------------------------------

        private bool IsSavedProfile(string name)
            => !string.IsNullOrWhiteSpace(name) &&
               Profiles.Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));

        private void RefreshProfiles()
        {
            var selected = _selectedProfile;
            Profiles.Clear();
            foreach (var name in _store.List()) Profiles.Add(name);
            SetSelectedProfileSilently(selected);
        }

        private void SetSelectedProfileSilently(string name)
        {
            _isSettingProfileProgrammatically = true;
            try
            {
                _selectedProfile = Profiles.FirstOrDefault(p =>
                    string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
                OnPropertyChanged(nameof(SelectedProfile));
                OnPropertyChanged(nameof(CanDeleteProfile));
            }
            finally { _isSettingProfileProgrammatically = false; }
        }

        /// <summary>
        /// Loads a saved profile into the editor. An explicit load is also what "apply the active
        /// tuning profile on startup" means, so the name is recorded in config.json right away.
        /// </summary>
        internal void LoadProfileByName(string name)
        {
            var profile = _store.Load<TuningProfile>(name);
            if (profile == null)
            {
                _log?.User($"Tuning profile not found: {name}");
                RefreshProfiles();
                return;
            }
            LoadIntoUi(profile);
            ProfileName = profile.Name;
            _activeProfileName = name;
            PersistLastTuningProfile(name);
            TryAutoEnablePawnIoForProfile(profile);
            MarkDirty();
            ActiveProfileChanged?.Invoke(this, name);
            _log?.User($"Tuning profile loaded: {profile.Name}.");
        }

        /// <summary>Exports the current editor state to a JSON file via SaveFileDialog.</summary>
        private void ExportProfile()
        {
            try
            {
                var profile = CaptureProfile("export");
                var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions
                {
                    WriteIndented = true
                });

                var sfd = new SaveFileDialog
                {
                    Title = "Export Tuning Profile",
                    Filter = "JSON Profile (*.json)|*.json",
                    FileName = profile.Name + ".json",
                    DefaultExt = ".json",
                    OverwritePrompt = true,
                    CheckFileExists = true,
                    RestoreDirectory = true
                };

                if (sfd.ShowDialog() == true)
                {
                    var fullPath = System.IO.Path.GetFullPath(sfd.FileName);
                    try
                    {
                        File.WriteAllText(fullPath, json, System.Text.Encoding.UTF8);
                        _log?.User($"Tuning profile exported: {fullPath}");
                    }
                    catch (Exception ex)
                    {
                        _log?.Error($"Export failed: {ex.Message}");
                        MessageBox.Show($"Failed to export profile: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Error($"Export failed: {ex.Message}");
                MessageBox.Show($"Failed to export profile: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>Imports a tuning profile from a JSON file via OpenFileDialog. Updates the editor UI only; no hardware write is performed.</summary>
        private void ImportProfile()
        {
            try
            {
                var ofd = new OpenFileDialog
                {
                    Title = "Import Tuning Profile",
                    Filter = "JSON Profile (*.json)|*.json",
                    RestoreDirectory = true,
                    CheckPathExists = true
                };

                if (ofd.ShowDialog() != true) return;

                var fullPath = System.IO.Path.GetFullPath(ofd.FileName);

                string jsonContent;
                try
                {
                    jsonContent = File.ReadAllText(fullPath, System.Text.Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    _log?.Error($"Failed to read profile file: {ex.Message}");
                    MessageBox.Show($"Failed to read profile file: {ex.Message}", "Import Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (string.IsNullOrWhiteSpace(jsonContent.Trim()))
                {
                    _log?.Warn("Import skipped: profile file is empty.");
                    MessageBox.Show("The selected profile file is empty. Import skipped.", "Import Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                TuningProfile importedProfile;
                try
                {
                    importedProfile = JsonSerializer.Deserialize<TuningProfile>(jsonContent, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                }
                catch (JsonException ex)
                {
                    _log?.Error($"Failed to deserialize profile: {ex.Message}");
                    MessageBox.Show($"The file is not a valid JSON tuning profile.\nError: {ex.Message}", "Import Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (importedProfile == null)
                {
                    _log?.Warn("Import skipped: deserialized profile is null.");
                    MessageBox.Show("The profile file could not be parsed. Import skipped.", "Import Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // Load the profile into the editor UI only - no hardware write is performed.
                // The user must still click "APPLY NOW" to commit changes to the CPU.
                LoadIntoUi(importedProfile);
                ProfileName = importedProfile.Name;
                _activeProfileName = importedProfile.Name;
                _acceptedProfileName = importedProfile.Name;
                _acceptedSnapshot = importedProfile.Clone();
                HasPendingChanges = true;

                _log?.User($"Tuning profile imported: {importedProfile.Name}. Edit the values and click APPLY NOW to write them.");
            }
            catch (Exception ex)
            {
                _log?.Error($"Import failed: {ex.Message}");
                MessageBox.Show($"Failed to import profile: {ex.Message}", "Import Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        private void SaveProfile()
        {
            var name = string.IsNullOrWhiteSpace(ProfileName)
                ? $"TUNING_{DateTime.Now:yyyyMMdd_HHmmss}"
                : ProfileName.Trim();
            ProfileName = name;
            _store.Save(name, CaptureProfile(name));
            RefreshProfiles();
            SetSelectedProfileSilently(name);
            _activeProfileName = name;
            _acceptedProfileName = name;
            PersistLastTuningProfile(name);
            ActiveProfileChanged?.Invoke(this, name);
            AcceptChanges();
            _log?.User($"Tuning profile saved: profiles\\tuning\\{name}.json");
        }

        private void DeleteProfile()
        {
            var name = SelectedProfile;
            if (!CanDeleteProfile)
            {
                _log?.User("Select a saved tuning profile to delete.");
                return;
            }
            if (!ProfileDialogs.ConfirmDelete("tuning profile", name)) return;
            DeleteProfileCore(name);
        }

        /// <summary>
        /// Deletes a stored profile and drops every reference to it, including the config.json name
        /// the startup apply replays. Split from the confirmation dialog so it is testable.
        /// </summary>
        internal void DeleteProfileCore(string name)
        {
            _store.Delete(name);
            if (string.Equals(_activeProfileName, name, StringComparison.OrdinalIgnoreCase))
                _activeProfileName = NoneProfileName;
            if (string.Equals(_settings?.LastTuningProfile ?? string.Empty, name,
                    StringComparison.OrdinalIgnoreCase))
                PersistLastTuningProfile(string.Empty);
            RefreshProfiles();
            _log?.User($"Tuning profile deleted: {name}");
        }

        /// <summary>
        /// Records the profile the startup apply must replay after a restart. Persisted through the
        /// shared settings writer (SettingsChanged), exactly like the startup opt-in checkbox.
        /// </summary>
        private void PersistLastTuningProfile(string name)
        {
            if (_settings == null) return;
            var normalized = name ?? string.Empty;
            if (string.Equals(_settings.LastTuningProfile ?? string.Empty, normalized,
                    StringComparison.Ordinal))
                return;
            _settings.LastTuningProfile = normalized;
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// A loaded profile may explicitly consent to switching PawnIO ON (AutoEnablePawnIo). That
        /// only flips the master switch and persists it; loading a profile never writes MSRs -
        /// APPLY NOW does that.
        /// </summary>
        private void TryAutoEnablePawnIoForProfile(TuningProfile profile)
        {
            if (profile == null || !profile.AutoEnablePawnIo) return;
            if (_pawnIo == null || !_pawnIo.IsDriverPresent) return;
            if (_pawnIo.IsEnabled)
            {
                UpdatePawnIoUiState();
                return;
            }

            _pawnIo.SetEnabled(true);
            PersistPawnIoEnabled(true);
            UpdatePawnIoUiState();
            _log?.User("PawnIO OC enabled by the loaded tuning profile.");
        }

        // ---- IEditableModuleViewModel ------------------------------------------------------

        public void ResetBaseline()
        {
            _acceptedSnapshot = CaptureProfile(NoneProfileName);
            _acceptedProfileName = NoneProfileName;
            HasPendingChanges = false;
        }

        /// <summary>Applies a saved profile on startup (opt-in only): populates the UI, writes the
        /// CPU MSRs and accepts the result as the new baseline.</summary>
        public void LoadTuningProfileForStartup(TuningProfile profile)
        {
            TuningProfile.Normalize(profile);
            LoadIntoUi(profile);
            var result = ApplyProfile(profile);
            ProfileName = profile.Name;
            _activeProfileName = profile.Name;
            _acceptedSnapshot = profile.Clone();
            HasPendingChanges = false;

            // A startup apply must not look complete when the CPU refused part of it.
            SetOperationStatus(result.DescribeApply(), isError: !result.AllAttemptedWritten);
            if (!result.AllAttemptedWritten)
                _log?.Warn($"Startup tuning profile {profile.Name} was only partly applied - {result.DescribeApply()}");
            LogApplyNotes(result);
        }

        public void AcceptChanges()
        {
            _acceptedSnapshot = CaptureProfile(_acceptedProfileName);
            HasPendingChanges = false;
            ChangesAccepted?.Invoke(this, _acceptedProfileName);
            _log?.User("Tuning changes accepted.");
        }

        public void RejectChanges()
        {
            if (_acceptedSnapshot == null) return;
            LoadIntoUi(_acceptedSnapshot);
            ProfileName = _acceptedProfileName == NoneProfileName ? string.Empty : _acceptedProfileName;
            HasPendingChanges = false;
            _log?.User("Tuning changes discarded - last accepted state restored.");
        }
    }
}
