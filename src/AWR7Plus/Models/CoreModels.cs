using System;
using System.Collections.Generic;
using System.Linq;

namespace AWR7Plus.Models
{
    public static partial class AppInfo
    {
        public const string Name = "AWR7+";
        public const string Author = "utumkodur";
        // Version, FullVersion, VersionLevel and VersionDate live in GeneratedVersion.cs.
        public const string Product = "Driverless Hardware & LED Control Utility for Aurora R7";
        public const string Disclaimer =
            "AWR7+ is an independent, 100% driverless open-source hardware control utility for the Dell Alienware Aurora R7. " +
            "This project is not affiliated with, endorsed by, or connected to Dell Inc. or Alienware. " +
            "Hardware control is performed via standard Windows WMI/ACPI interfaces. Use at your own risk.";
        public const string License = "MIT License. " + Disclaimer;
        public const string HardwareId = @"DELL SHADOWCAT / ACPI\PNP0C14\AWCC_0";
        /// <summary>Supported baseboard product string reported by Win32_BaseBoard on the Aurora R7.</summary>
        public const string SupportedBaseBoardProduct = "0VDT73";
        /// <summary>Supported system model string reported by Win32_ComputerSystem on the Aurora R7.</summary>
        public const string SupportedSystemModel = "DELL SHADOWCAT";
        public const string WmiClass = "AWCCWmiMethodFunction";
        public const string WmiNamespace = @"root\WMI";
        public const string LedController = "RGB I2C controller via ACPI WMAX (slave 0x60/0x61) - no firmware readback";
    }

    [Flags]
    public enum LedZone : byte
    {
        None = 0,
        AlienHead = 0x01,
        Left = 0x02,
        Right = 0x04,
        All = AlienHead | Left | Right
    }

    public enum FanId : byte
    {
        Cpu = 0x32,
        Top = 0x36,
        Front = 0x3A
    }

    public enum SensorId : byte
    {
        CpuAmbient1 = 0x01,
        Ambient2 = 0x03,
        GpuSystem = 0x06,
        /// <summary>Virtual source: hottest of all motherboard and drive sensors.</summary>
        MaxAll = 0x07,
        /// <summary>
        /// Real GPU silicon core temperature from the vendor's user-mode driver API
        /// (NVIDIA NVAPI / AMD ADL). No kernel driver is involved.
        /// </summary>
        GpuCore = 0x10,
        /// <summary>
        /// Virtual source: driverless CPU-zone estimate. The motherboard CPU-zone thermistor
        /// is fused with smoothed CPU load and clock telemetry (kernel32 GetSystemTimes +
        /// CallNtPowerInformation) to compensate for the sensor's inertia and low amplitude.
        /// Never sent to WMI: the physical reading stays SensorId.CpuAmbient1 (0x01).
        /// </summary>
        CpuSmart = 0x11,
        /// <summary>
        /// Real CPU package die (DTS) temperature from the optional PawnIO backend
        /// (MSR_IA32_PACKAGE_THERM_STATUS + TjMax). Virtual, never sent to WMI; gracefully
        /// falls back to "--" / the motherboard CPU-zone thermistor when PawnIO is absent.
        /// </summary>
        CpuCore = 0x22,
        /// <summary>
        /// Real temperature of the hottest CPU core (per-core DTS) from the optional PawnIO
        /// backend (MSR_IA32_THERM_STATUS read on each core, against TjMax). Virtual, never sent
        /// to WMI; gracefully falls back to the motherboard CPU-zone thermistor when PawnIO is
        /// absent. Same family as <see cref="CpuCore"/>, which is the package die.
        /// </summary>
        CpuCoreMax = 0x23,
        /// <summary>Base of the reserved drive range (DriveBase + physical drive index).</summary>
        DriveBase = 0x40
    }

    /// <summary>Tuning presets for the virtual CPU: Smart Zone observer.</summary>
    public enum CpuSmartProfile
    {
        /// <summary>Air cooling / fast reaction: short time constants, largest boost.</summary>
        Fast,
        /// <summary>Universal default for air coolers and 120 mm AIOs.</summary>
        Balanced,
        /// <summary>High thermal mass (240-360 mm AIO): slow, heavily damped reaction.</summary>
        Damped,
        /// <summary>User-defined values persisted in config.json.</summary>
        Custom
    }

    /// <summary>
    /// Validated parameters for the CPU: Smart Zone observer. Every constructor argument is
    /// clamped into its documented range so a hand-edited config.json can never destabilize
    /// the filter (negative tau, absurd boost, deadzone over 100%).
    /// </summary>
    public readonly struct CpuSmartTuning : IEquatable<CpuSmartTuning>
    {
        /// <summary>Rise time constant in seconds [1..60]: how fast sustained load heats up.</summary>
        public double RiseTauSec { get; }
        /// <summary>Fall time constant in seconds [2..120]: cooling is always slower than heating.</summary>
        public double FallTauSec { get; }
        /// <summary>
        /// Maximum synthetic lead in degrees Celsius [0..55] above the un-soaked anchor. The
        /// Lead-Lag envelope takes Max(mbCpu, anchor + lead), so the lead never doubles on a
        /// board whose thermistor has already physically heated up.
        /// </summary>
        public int MaxBoostC { get; }
        /// <summary>Idle deadzone in percent [0..40]: load below it produces no boost at all.</summary>
        public int DeadzonePercent { get; }
        /// <summary>
        /// Exponent of the load term in the power proxy [0.50..2.00]. 0.80 is slightly
        /// concave so a 2-4 thread game at 20-35 % total CPU already produces a useful lead;
        /// 1.25 (the old convex curve) suppressed exactly that partial-load case.
        /// </summary>
        public double LoadExponent { get; }
        /// <summary>Preset the values came from; Custom marks the config.json-backed set.</summary>
        public CpuSmartProfile Profile { get; }

        /// <summary>Default load-curve exponent shared by the presets and config.json.</summary>
        public const double DefaultLoadExponent = 0.80;

        public CpuSmartTuning(CpuSmartProfile profile, double riseTauSec, double fallTauSec,
            int maxBoostC, int deadzonePercent, double loadExponent = DefaultLoadExponent)
        {
            Profile = profile;
            RiseTauSec = ClampRise(riseTauSec);
            FallTauSec = ClampFall(fallTauSec);
            MaxBoostC = ClampBoost(maxBoostC);
            DeadzonePercent = ClampDeadzone(deadzonePercent);
            LoadExponent = ClampLoadExponent(loadExponent);
        }

        public static double ClampRise(double value)
            => double.IsNaN(value) || double.IsInfinity(value) ? 8.0 : Math.Clamp(value, 1.0, 60.0);

        public static double ClampFall(double value)
            => double.IsNaN(value) || double.IsInfinity(value) ? 24.0 : Math.Clamp(value, 2.0, 120.0);

        public static int ClampBoost(int value) => Math.Clamp(value, 0, 55);

        public static int ClampDeadzone(int value) => Math.Clamp(value, 0, 40);

        public static double ClampLoadExponent(double value)
            => double.IsNaN(value) || double.IsInfinity(value)
                ? DefaultLoadExponent
                : Math.Clamp(value, 0.50, 2.00);

        /// <summary>
        /// Factory preset values. Custom has no preset of its own: the caller supplies the
        /// config.json values, so the Balanced set is returned as a safe fallback.
        /// Prime95 (166 W) tuning: the boost is the Lead-Lag envelope lead above the un-soaked
        /// anchor, so a heat-soaked motherboard reading is never stacked with the full offset.
        /// </summary>
        public static CpuSmartTuning ForPreset(CpuSmartProfile profile,
            double loadExponent = DefaultLoadExponent)
        {
            switch (profile)
            {
                case CpuSmartProfile.Fast:
                    return new CpuSmartTuning(CpuSmartProfile.Fast, 4.5, 14.0, 32, 10, loadExponent);
                case CpuSmartProfile.Damped:
                    return new CpuSmartTuning(CpuSmartProfile.Damped, 14.0, 38.0, 28, 15, loadExponent);
                default:
                    return new CpuSmartTuning(CpuSmartProfile.Balanced, 8.0, 24.0, 30, 12, loadExponent);
            }
        }

        public bool Equals(CpuSmartTuning other)
            => Profile == other.Profile &&
               RiseTauSec.Equals(other.RiseTauSec) &&
               FallTauSec.Equals(other.FallTauSec) &&
               MaxBoostC == other.MaxBoostC &&
               DeadzonePercent == other.DeadzonePercent &&
               LoadExponent.Equals(other.LoadExponent);

        public override bool Equals(object obj) => obj is CpuSmartTuning other && Equals(other);

        public override int GetHashCode()
            => unchecked((int)RiseTauSec * 397 ^ (int)FallTauSec ^ (MaxBoostC * 31) ^
                         (DeadzonePercent * 17) ^ (int)Profile ^ (int)(LoadExponent * 1000));

        public override string ToString()
            => $"{Profile}: rise {RiseTauSec.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} s, " +
               $"fall {FallTauSec.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} s, " +
               $"boost +{MaxBoostC} C, deadzone {DeadzonePercent} %, " +
               $"load curve {LoadExponent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Read-only snapshot of the CPU: Smart Zone observer for tooltips and diagnostics.
    /// Built from the engine's volatile per-tick cache without any hardware call.
    /// </summary>
    public readonly struct CpuSmartSnapshot
    {
        /// <summary>Physical motherboard CPU-zone reading the estimate is anchored to.</summary>
        public int MbCpuC { get; }
        /// <summary>Physical motherboard case-ambient reading used for the un-soaked anchor, or -1.</summary>
        public int MbCaseC { get; }
        /// <summary>Raw smoothed CPU load in percent [0..100], or -1 before the first sample.</summary>
        public int LoadPercent { get; }
        /// <summary>Average effective core clock in MHz, or -1 when unavailable.</summary>
        public int ClockMhz { get; }
        /// <summary>
        /// Real published offset above the physical MB CPU Zone reading after the Lead-Lag
        /// envelope (never the raw additive boost, which would double-count a soaked board).
        /// </summary>
        public int BoostC { get; }
        /// <summary>Published virtual temperature: never below MbCpuC, never above 100.</summary>
        public int SmartTempC { get; }
        /// <summary>Active tuning preset.</summary>
        public CpuSmartProfile Profile { get; }

        public CpuSmartSnapshot(int mbCpuC, int mbCaseC, int loadPercent, int clockMhz,
            int boostC, int smartTempC, CpuSmartProfile profile)
        {
            MbCpuC = mbCpuC;
            MbCaseC = mbCaseC;
            LoadPercent = loadPercent;
            ClockMhz = clockMhz;
            BoostC = boostC;
            SmartTempC = smartTempC;
            Profile = profile;
        }
    }

    /// <summary>Helpers for the reserved drive-sensor range. Values 0x01/0x03/0x06 stay unchanged.</summary>
    public static class SensorIdExtensions
    {
        public const int MaxDriveCount = 16;

        public static bool IsDrive(this SensorId id)
            => id >= SensorId.DriveBase && (byte)id < (byte)SensorId.DriveBase + MaxDriveCount;

        public static int DriveIndex(this SensorId id)
            => id.IsDrive() ? (byte)id - (byte)SensorId.DriveBase : -1;

        public static SensorId ForDrive(int index)
            => index >= 0 && index < MaxDriveCount ? (SensorId)((byte)SensorId.DriveBase + index) : SensorId.CpuAmbient1;
    }

    public enum LogLevel { User, Info, Hardware, Debug, Warn, Error }

    public enum FanControlMode { Fixed, Curve }

    /// <summary>Three-point baseline curves offered on every thermal tile.</summary>
    public enum CurvePreset { Silent, Balanced, Full }

    public sealed class CurvePoint : ObservableObject
    {
        private int _temperature;
        private int _pwm;

        public CurvePoint() { }

        public CurvePoint(int temperature, int pwm)
        {
            _temperature = Math.Clamp(temperature, 0, 100);
            _pwm = Math.Clamp(pwm, 0, 100);
        }

        public int Temperature
        {
            get => _temperature;
            set => SetProperty(ref _temperature, Math.Clamp(value, 0, 100));
        }

        public int Pwm
        {
            get => _pwm;
            set => SetProperty(ref _pwm, Math.Clamp(value, 0, 100));
        }

        public CurvePoint Clone() => new CurvePoint(Temperature, Pwm);
    }

    /// <summary>Hardware-side configuration of one PWM fan channel. Persisted in thermal profiles.</summary>
    public sealed class FanConfig
    {
        public FanId Id { get; set; }
        public string Name { get; set; }
        /// <summary>User-defined label shown in THERMALS and as a hover popup in SENSORS.</summary>
        public string CustomName { get; set; } = string.Empty;
        public SensorId Sensor { get; set; }
        public FanControlMode Mode { get; set; } = FanControlMode.Curve;
        public int FixedPwm { get; set; } = 30;
        public int HysteresisC { get; set; } = 2;
        /// <summary>UI-facing rise rate; kept in sync with StepUpPercentPerSec for older configs.</summary>
        public int SmoothingStepPercent { get; set; } = 8;
        /// <summary>Asymmetric slew rate used by the controller, in percent of PWM per second.</summary>
        public double StepUpPercentPerSec { get; set; } = 8.0;
        public double StepDownPercentPerSec { get; set; } = 3.5;
        /// <summary>Curve mode only: allow the curve to command a true 0% (fan stop) below its first point.</summary>
        public bool ZeroRpmEnabled { get; set; }
        /// <summary>Reject tachometer crosstalk spikes from SATA-powered PWM hubs before publishing RPM.</summary>
        public bool RpmFilterEnabled { get; set; }
        public List<CurvePoint> Points { get; set; } = new List<CurvePoint>();

        public static FanConfig DefaultFor(FanId id)
        {
            var name = id switch
            {
                FanId.Cpu => "CPU_FAN",
                FanId.Top => "TOP_FAN",
                FanId.Front => "FRONT_FAN",
                _ => id.ToString()
            };
            var sensor = id switch
            {
                FanId.Cpu => SensorId.CpuAmbient1,
                FanId.Top => SensorId.Ambient2,
                _ => SensorId.GpuSystem
            };
            return new FanConfig
            {
                Id = id,
                Name = name,
                Sensor = sensor,
                Mode = FanControlMode.Curve,
                FixedPwm = 30,
                HysteresisC = 2,
                SmoothingStepPercent = 8,
                StepUpPercentPerSec = 8.0,
                StepDownPercentPerSec = 3.5,
                ZeroRpmEnabled = false,
                RpmFilterEnabled = id == FanId.Cpu,
                Points = DefaultCurve(sensor)
            };
        }

        public static List<CurvePoint> DefaultCurve(SensorId sensor)
        {
            // CPU Core (package die) and CPU Core Max (hottest core) are real die temperatures:
            // they need a hotter, die-realistic curve than the motherboard thermistor thresholds
            // (a die idles higher and ramps to 100 C under load). Everything else keeps the
            // quiet-idle conservative default.
            if (sensor == SensorId.CpuCore || sensor == SensorId.CpuCoreMax)
                return new List<CurvePoint>
                {
                    new CurvePoint(40, 25),
                    new CurvePoint(60, 45),
                    new CurvePoint(75, 75),
                    new CurvePoint(85, 100)
                };

            // Conservative default: quiet at idle, never an arbitrary PWM cap - full 0-100% range remains available.
            return new List<CurvePoint>
            {
                new CurvePoint(30, sensor == SensorId.Ambient2 ? 25 : 30),
                new CurvePoint(55, 55),
                new CurvePoint(75, 85),
                new CurvePoint(100, 100)
            };
        }

        public FanConfig Clone() => new FanConfig
        {
            Id = Id,
            Name = Name,
            CustomName = CustomName,
            Sensor = Sensor,
            Mode = Mode,
            FixedPwm = FixedPwm,
            HysteresisC = HysteresisC,
            SmoothingStepPercent = SmoothingStepPercent,
            StepUpPercentPerSec = StepUpPercentPerSec,
            StepDownPercentPerSec = StepDownPercentPerSec,
            ZeroRpmEnabled = ZeroRpmEnabled,
            RpmFilterEnabled = RpmFilterEnabled,
            Points = Points.Select(p => p.Clone()).ToList()
        };

        /// <summary>Linear interpolation across up to 20 points. No Apply button: evaluated on every poll.</summary>
        public int Evaluate(int temperature) => EvaluatePoints(Points, temperature, FixedPwm);

        /// <summary>
        /// Allocation-free curve interpolation shared by FanConfig and the fan engine's
        /// preallocated poll snapshot. The list does not have to be sorted; at most 20 items
        /// are scanned directly, so no LINQ, sort buffer, list or enumerator is created per tick.
        /// </summary>
        public static int EvaluatePoints(IReadOnlyList<CurvePoint> points, int temperature, int fallbackPwm)
        {
            if (points == null || points.Count == 0) return fallbackPwm;

            CurvePoint first = null;
            CurvePoint last = null;
            for (var i = 0; i < points.Count; i++)
            {
                var p = points[i];
                if (p == null) continue;
                if (first == null || p.Temperature < first.Temperature) first = p;
                if (last == null || p.Temperature > last.Temperature) last = p;
            }
            if (first == null) return fallbackPwm;
            if (temperature <= first.Temperature) return first.Pwm;
            if (temperature >= last.Temperature) return last.Pwm;

            CurvePoint lower = null;
            CurvePoint upper = null;
            for (var i = 0; i < points.Count; i++)
            {
                var p = points[i];
                if (p == null) continue;
                if (p.Temperature <= temperature && (lower == null || p.Temperature > lower.Temperature)) lower = p;
                if (p.Temperature >= temperature && (upper == null || p.Temperature < upper.Temperature)) upper = p;
            }
            if (lower == null || upper == null) return last.Pwm;

            var span = upper.Temperature - lower.Temperature;
            if (span <= 0) return lower.Pwm;
            var t = (temperature - lower.Temperature) / (double)span;
            return (int)Math.Round(lower.Pwm + t * (upper.Pwm - lower.Pwm));
        }

        /// <summary>Overload for the engine's preallocated point buffer (only count items are live).</summary>
        public static int EvaluatePoints(CurvePoint[] points, int count, int temperature, int fallbackPwm)
        {
            if (points == null || count <= 0) return fallbackPwm;

            CurvePoint first = null;
            CurvePoint last = null;
            for (var i = 0; i < count; i++)
            {
                var p = points[i];
                if (p == null) continue;
                if (first == null || p.Temperature < first.Temperature) first = p;
                if (last == null || p.Temperature > last.Temperature) last = p;
            }
            if (first == null) return fallbackPwm;
            if (temperature <= first.Temperature) return first.Pwm;
            if (temperature >= last.Temperature) return last.Pwm;

            CurvePoint lower = null;
            CurvePoint upper = null;
            for (var i = 0; i < count; i++)
            {
                var p = points[i];
                if (p == null) continue;
                if (p.Temperature <= temperature && (lower == null || p.Temperature > lower.Temperature)) lower = p;
                if (p.Temperature >= temperature && (upper == null || p.Temperature < upper.Temperature)) upper = p;
            }
            if (lower == null || upper == null) return last.Pwm;

            var span = upper.Temperature - lower.Temperature;
            if (span <= 0) return lower.Pwm;
            var t = (temperature - lower.Temperature) / (double)span;
            return (int)Math.Round(lower.Pwm + t * (upper.Pwm - lower.Pwm));
        }
    }

    public sealed class FanTelemetry
    {
        public int TemperatureC { get; set; } = -1;
        public int Rpm { get; set; } = -1;
        public int PwmPercent { get; set; } = -1;
    }

    /// <summary>
    /// Binary PUMP_FAN state from GetThermalInfo2 opcode 0x07 / target 0x64. The header is
    /// hardware-autonomous at a fixed duty; there is no PWM write or RPM readback for it.
    /// </summary>
    public sealed class PumpTelemetry : ObservableObject
    {
        private bool _isRunning;
        private bool _hasReading;

        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (!SetProperty(ref _isRunning, value)) return;
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(ToolTip));
            }
        }

        public bool HasReading
        {
            get => _hasReading;
            private set
            {
                if (!SetProperty(ref _hasReading, value)) return;
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(ToolTip));
            }
        }

        public string HeaderText => "PUMP";
        public string StateText => IsRunning ? "ON" : "OFF";

        public string ToolTip =>
            "AIO pump\n" +
            $"State: {StateText}\n" +
            "The pump runs at its own fixed speed. It has no speed control or speed readout.";

        public void Update(bool isRunning, bool hasReading)
        {
            HasReading = hasReading;
            IsRunning = hasReading && isRunning;
        }
    }

    public sealed class LedZoneState
    {
        public LedZone Zone { get; set; }
        public byte R { get; set; } = 255;
        public byte G { get; set; } = 90;
        public byte B { get; set; } = 0;
        public byte BrightnessStep { get; set; } = 15;
        public bool Enabled { get; set; } = true;

        public LedZoneState Clone() => new LedZoneState
        {
            Zone = Zone, R = R, G = G, B = B, BrightnessStep = BrightnessStep, Enabled = Enabled
        };
    }

    public sealed class LedProfile
    {
        public string Name { get; set; } = "New LED profile";
        public DateTime SavedAt { get; set; } = DateTime.Now;
        public bool Gamma { get; set; } = true;
        public bool ThermalLuminanceEnabled { get; set; }
        public byte GlobalBrightnessStep { get; set; } = 15;
        public List<LedZoneState> Zones { get; set; } = new List<LedZoneState>();
    }

    public sealed class ThermalProfile
    {
        public string Name { get; set; } = "New thermal profile";
        public DateTime SavedAt { get; set; } = DateTime.Now;
        public List<FanConfig> Fans { get; set; } = new List<FanConfig>();
    }

    public sealed class LogEntry
    {
        public DateTime Time { get; set; } = DateTime.Now;
        public LogLevel Level { get; set; } = LogLevel.Info;
        public string Message { get; set; } = string.Empty;

        public string Display => $"[{Time:HH:mm:ss}] {Level,-8} | {Message}";
    }

    public sealed class MemoryModuleInfo
    {
        public string Locator { get; set; } = "?";
        public string PartNumber { get; set; } = "Unknown";
        public double CapacityGb { get; set; }
        public int SpeedMts { get; set; }
        public uint VoltageMv { get; set; }

        // SMBIOS reports null/zero when a module does not expose speed or voltage.
        public string SpeedText => SpeedMts > 0 ? $"{SpeedMts} MT/s" : "N/A";
        public string VoltageText => VoltageMv > 0 ? $"{VoltageMv} mV" : "N/A";
    }

    /// <summary>One cached physical drive and its latest driverless temperature sample.</summary>
    public sealed class StorageTemperatureReading
    {
        public string Key { get; set; } = "drive.temp";
        /// <summary>Physical drive index; used to map a reserved SensorId to this reading.</summary>
        public int Index { get; set; } = -1;
        public string Label { get; set; } = "Physical drive";
        public double TemperatureC { get; set; } = double.NaN;
        public string Source { get; set; } = "Windows Storage API / StorageDeviceTemperatureProperty";
    }

    /// <summary>One selectable temperature source for a fan channel. Built on the UI edit path.</summary>
    public sealed class ThermalSensorOption
    {
        public SensorId Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public string ToolTip { get; set; } = string.Empty;
    }

    /// <summary>One row in the SENSORS table. Aggregates are computed only when not frozen.</summary>
    public sealed class SensorRow : ObservableObject
    {
        private static int _nextRowOrder;

        private double _current = double.NaN;
        private double _min = double.NaN;
        private double _max = double.NaN;
        private double _sum;
        private int _count;
        private bool _hasValue;
        private bool _needStatisticsSample = true;
        private string _currentText = "--";
        private string _minText = "--";
        private string _maxText = "--";
        private string _averageText = "--";

        public SensorRow(string key, string label, string unit, string source, bool isBinaryStatus = false)
        {
            Key = key;
            Label = label;
            Unit = unit;
            Source = source;
            IsBinaryStatus = isBinaryStatus;
            // AIO PUMP is a state, not a measurement: reserve an em dash for all three stat cells.
            if (isBinaryStatus) _minText = _maxText = _averageText = "—";
            RowOrder = System.Threading.Interlocked.Increment(ref _nextRowOrder);
            _displayName = label;
        }

        public string Key { get; }
        /// <summary>Default hardware label; kept as the parenthesized suffix after a rename.</summary>
        public string Label { get; }
        public string Unit { get; }
        public string Source { get; }
        /// <summary>Binary ON/OFF rows keep numeric samples internally but display text.</summary>
        public bool IsBinaryStatus { get; }

        private string _customName = string.Empty;
        private string _displayName;
        private string _defaultNameSuffix = string.Empty;
        /// <summary>User label for renameable sensors, or the THERMALS fan-group name for fan rows.</summary>
        public string CustomName => _customName;
        public string DisplayName => _displayName;
        public string DefaultNameSuffix => _defaultNameSuffix;

        /// <summary>Legacy label keys from the removed SENSORS rename UI; fan names come from THERMALS.</summary>
        public bool IsRenameable =>
            string.Equals(Key, "cpu.temp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Key, "ambient.temp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Key, "gpu.zone.temp", StringComparison.OrdinalIgnoreCase);

        public void SetCustomName(string name)
        {
            var value = name ?? string.Empty;
            if (!SetProperty(ref _customName, value)) return;
            SetText(ref _displayName, string.IsNullOrWhiteSpace(value) ? Label : value.Trim(), nameof(DisplayName));
            SetText(ref _defaultNameSuffix, string.IsNullOrWhiteSpace(value) ? string.Empty : $" ({Label})",
                nameof(DefaultNameSuffix));
        }

        private string _hoverText = string.Empty;
        /// <summary>Popup content; fan rows receive the user-defined group name from THERMALS.</summary>
        public string HoverText
        {
            get => _hoverText;
            private set => SetProperty(ref _hoverText, value);
        }

        public void SetHoverText(string text) => HoverText = text ?? string.Empty;

        /// <summary>
        /// Top-level table sections. Every row also carries a Subcategory for the indented header.
        /// </summary>
        public string Category
        {
            get
            {
                // PawnIO MSR telemetry is CPU hardware, not board thermistors, so its rows
                // (including the core/package temperature keys) belong under COMPUTE & MEMORY.
                if (Key.StartsWith("pawnio.", StringComparison.OrdinalIgnoreCase)) return "COMPUTE & MEMORY";
                if (Key.EndsWith(".temp", StringComparison.OrdinalIgnoreCase)) return "TEMPERATURES";
                if (Key.StartsWith("fan.", StringComparison.OrdinalIgnoreCase)) return "COOLING / FANS";
                if (string.Equals(Key, "cpu.load", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Key, "cpu.clock", StringComparison.OrdinalIgnoreCase) ||
                    Key.StartsWith("gpu.", StringComparison.OrdinalIgnoreCase) ||
                    Key.StartsWith("ram.", StringComparison.OrdinalIgnoreCase))
                    return "COMPUTE & MEMORY";
                return "MISC";
            }
        }

        /// <summary>Keeps the sections in the order used by the driverless hardware reference.</summary>
        public int CategoryOrder =>
            Category == "TEMPERATURES" ? 0 :
            Category == "COOLING / FANS" ? 1 :
            Category == "COMPUTE & MEMORY" ? 2 :
            99;

        public string Subcategory
        {
            get
            {
                if (Key.StartsWith("pawnio.", StringComparison.OrdinalIgnoreCase))
                    return "CPU HARDWARE (PAWNIO)";
                if (string.Equals(Key, "gpu.core.temp", StringComparison.OrdinalIgnoreCase))
                    return "GPU Core";
                if (string.Equals(Key, "cpu.smart.temp", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Key, "cpu.temp", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Key, "ambient.temp", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Key, "gpu.zone.temp", StringComparison.OrdinalIgnoreCase))
                    return "Motherboard Sensors";
                if (Category == "TEMPERATURES") return "Storage / Drives";
                if (Key.EndsWith(".rpm", StringComparison.OrdinalIgnoreCase)) return "Fan Speeds (RPM)";
                if (Key.EndsWith(".duty", StringComparison.OrdinalIgnoreCase)) return "Duty Cycle (PWM %)";
                if (Key.StartsWith("fan.pump.", StringComparison.OrdinalIgnoreCase)) return "Liquid Cooling";
                if (string.Equals(Key, "cpu.load", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Key, "cpu.clock", StringComparison.OrdinalIgnoreCase))
                    return "Processor (CPU)";
                if (Key.StartsWith("gpu.", StringComparison.OrdinalIgnoreCase)) return "Graphics (GPU)";
                if (Key.StartsWith("ram.", StringComparison.OrdinalIgnoreCase)) return "Memory (RAM)";
                return "MISC";
            }
        }

        public int SubcategoryOrder =>
            Subcategory == "GPU Core" ? 0 :
            Subcategory == "Motherboard Sensors" ? 1 :
            Subcategory == "Storage / Drives" ? 2 :
            Subcategory == "Fan Speeds (RPM)" ? 0 :
            Subcategory == "Duty Cycle (PWM %)" ? 1 :
            Subcategory == "Liquid Cooling" ? 2 :
            Subcategory == "Processor (CPU)" ? 0 :
            Subcategory == "Graphics (GPU)" ? 1 :
            Subcategory == "Memory (RAM)" ? 2 :
            Subcategory == "CPU HARDWARE (PAWNIO)" ? 3 :
            50;

        /// <summary>Stable insertion order inside one subcategory.</summary>
        public int RowOrder { get; }

        public double Current
        {
            get => _current;
            set => SetCurrent(value);
        }

        /// <summary>No valid sample yet: show "--" instead of the initialised current value (0).</summary>
        public double Min => _min;
        public double Max => _max;
        public double Average => _count == 0 ? double.NaN : _sum / _count;
        public bool HasValue => _hasValue;

        public string CurrentText => _currentText;
        public string MinText => _minText;
        public string MaxText => _maxText;
        public string AverageText => _averageText;

        private static string Format(double value) => double.IsNaN(value) || double.IsInfinity(value)
            ? "--"
            : value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        private string WithUnit(double value)
        {
            if (IsBinaryStatus)
                return double.IsNaN(value) || double.IsInfinity(value) ? "--" : value >= 1 ? "ON" : "OFF";
            return string.IsNullOrWhiteSpace(Unit) ? Format(value) : $"{Format(value)} {Unit}";
        }

        /// <summary>Binary status rows have no statistics: show an em dash instead of an empty cell.</summary>
        private string StatText(double value) => IsBinaryStatus ? "—" : WithUnit(value);

        /// <summary>
        /// RPM averages are whole numbers; PWM/percentage averages keep at most one decimal place.
        /// All formatting is invariant so the SENSORS table stays culture-independent.
        /// </summary>
        private string FormatAverage(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return StatText(value);
            if (IsBinaryStatus) return "—";
            if (string.Equals(Unit, "RPM", StringComparison.Ordinal))
                return $"{value.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} {Unit}";
            if (string.Equals(Unit, "%", StringComparison.Ordinal))
                return $"{value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} {Unit}";
            return WithUnit(value);
        }

        private void SetText(ref string field, string value, string name)
        {
            if (string.Equals(field, value, StringComparison.Ordinal)) return;
            field = value;
            OnPropertyChanged(name);
        }

        private void SetCurrent(double value)
        {
            // double.Equals treats NaN as equal to NaN, unlike ==, so invalid samples do not
            // raise a notification on every refresh.
            if (_current.Equals(value)) return;
            _current = value;
            OnPropertyChanged(nameof(Current));
        }

        public void Update(double value)
        {
            // Repeated identical samples are the normal case in the background; skip all
            // formatting and notifications when neither the value nor the displayed text changes.
            if (_current.Equals(value) && !_needStatisticsSample) return;
            _needStatisticsSample = false;

            SetCurrent(value);
            SetText(ref _currentText, WithUnit(value), nameof(CurrentText));
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                if (_hasValue)
                {
                    _hasValue = false;
                    OnPropertyChanged(nameof(HasValue));
                }
                return;
            }

            // ON/OFF is a state, not a measurement: min/max/average stay blank.
            if (IsBinaryStatus)
            {
                if (!_hasValue)
                {
                    _hasValue = true;
                    OnPropertyChanged(nameof(HasValue));
                }
                return;
            }

            var oldMin = _min;
            var oldMax = _max;
            var oldAverage = Average;
            if (double.IsNaN(_min)) _min = value; else _min = Math.Min(_min, value);
            if (double.IsNaN(_max)) _max = value; else _max = Math.Max(_max, value);
            _sum += value;
            _count++;
            if (!oldMin.Equals(_min)) OnPropertyChanged(nameof(Min));
            if (!oldMax.Equals(_max)) OnPropertyChanged(nameof(Max));
            if (!oldAverage.Equals(Average)) OnPropertyChanged(nameof(Average));
            if (!_hasValue)
            {
                _hasValue = true;
                OnPropertyChanged(nameof(HasValue));
            }
            SetText(ref _minText, StatText(_min), nameof(MinText));
            SetText(ref _maxText, StatText(_max), nameof(MaxText));
            SetText(ref _averageText, FormatAverage(Average), nameof(AverageText));
        }

        public void ResetStatistics()
        {
            var oldAverage = Average;
            _min = double.NaN;
            _max = double.NaN;
            _sum = 0;
            _count = 0;
            // The next refresh must feed the reset aggregator even when the live value is unchanged.
            _needStatisticsSample = true;
            OnPropertyChanged(nameof(Min));
            OnPropertyChanged(nameof(Max));
            if (!oldAverage.Equals(Average)) OnPropertyChanged(nameof(Average));
            SetText(ref _minText, StatText(_min), nameof(MinText));
            SetText(ref _maxText, StatText(_max), nameof(MaxText));
            SetText(ref _averageText, FormatAverage(Average), nameof(AverageText));
        }
    }
}
