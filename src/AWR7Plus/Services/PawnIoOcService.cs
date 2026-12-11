using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Intel Model-Specific Register (MSR) addresses used by the experimental TUNING backend.
    /// The telemetry MSRs are whitelisted by the official signed IntelMSR.bin module. Two
    /// registers are NOT reachable through it: MSR_IA32_HWP_REQUEST (0x774) and MSR_POWER_CTL
    /// (0x1FC) are rejected with STATUS_ACCESS_DENIED, and MSR_FLEX_RATIO (0x194) is not on its
    /// read allow-list, so the overclocking lock can only be reported as unknown there.
    /// The write allow-list is narrower than the read one: MSR_IA32_TEMPERATURE_TARGET (0x1A2)
    /// is writable since module release 0.2.12, while both PERF_LIMIT_REASONS registers
    /// (0x64F / 0x6B1) are read-only there, so their log bits can only be hidden in software.
    /// </summary>
    public static class Msr
    {
        public const uint OcMailbox = 0x150;            // Intel OC Mailbox
        public const uint PlatformInfo = 0xCE;          // MSR_PLATFORM_INFO (base ratio)
        public const uint FlexRatio = 0x194;            // MSR_FLEX_RATIO (OC lock, bit 20)
        public const uint PerfStatus = 0x198;           // MSR_PERF_STATUS (core VID, bits 47:32)
        public const uint PowerCtl = 0x1FC;             // MSR_POWER_CTL (BD PROCHOT, bit 0)
        public const uint TurboRatioLimit = 0x1AD;      // MSR_TURBO_RATIO_LIMIT
        public const uint TemperatureTarget = 0x1A2;    // MSR_IA32_TEMPERATURE_TARGET (TjMax)
        public const uint ThermStatus = 0x19C;          // MSR_IA32_THERM_STATUS (per-core DTS)
        public const uint PackageThermStatus = 0x1B1;   // MSR_IA32_PACKAGE_THERM_STATUS
        public const uint RapPowerUnit = 0x606;         // MSR_RAPL_POWER_UNIT
        public const uint PkgPowerLimit = 0x610;        // MSR_PKG_POWER_LIMIT (PL1/PL2/Tau)
        public const uint PkgEnergyStatus = 0x611;      // MSR_PKG_ENERGY_STATUS
        public const uint UncoreRatioLimit = 0x620;     // MSR_UNCORE_RATIO_LIMIT (ring ratio)
        public const uint Pp0EnergyStatus = 0x639;      // MSR_PP0_ENERGY_STATUS (IA cores)
        public const uint CorePerfLimitReasons = 0x64F; // MSR_CORE_PERF_LIMIT_REASONS
        public const uint RingPerfLimitReasons = 0x6B1; // MSR_RING_PERF_LIMIT_REASONS (ring / uncore)
        public const uint HwpRequest = 0x774;           // MSR_IA32_HWP_REQUEST (EPP, bits 23:16)
        public const uint Mperf = 0xE7;                // IA32_MPERF (fixed-rate reference counter, C0 only)
        public const uint Aperf = 0xE8;                // IA32_APERF (actual core clock counter, C0 only)
    }

    /// <summary>
    /// Reason bits of IA32_CORE_PERF_LIMIT_REASONS (0x64F) and IA32_RING_PERF_LIMIT_REASONS
    /// (0x6B1), per Intel SDM vol. 4 table 2-39 (6th-13th generation Core, i.e. Coffee Lake).
    /// In the register, bits [15:0] are the live status and bits [31:16] the matching latched
    /// log bits; this enum always uses the status-bit positions (log bit = status bit + 16).
    /// The SDM defines the same bits with the same meaning for the ring register, so one enum
    /// serves both. Only the bits behind the three TUNING limit badges are named; reserved bits
    /// and bits without a badge (residency regulation, VR therm alert, max turbo, turbo
    /// attenuation) are ignored and never shown.
    /// </summary>
    [Flags]
    public enum PerfLimitReason : ushort
    {
        None = 0,
        /// <summary>Bit 0: PROCHOT asserted externally.</summary>
        Prochot = 1 << 0,
        /// <summary>Bit 1: thermal event (temperature above the TCC activation point).</summary>
        Thermal = 1 << 1,
        /// <summary>Bit 5: running average thermal limit (RATL).</summary>
        Ratl = 1 << 5,
        /// <summary>Bit 7: VR thermal design current limit (VR TDC).</summary>
        VrTdc = 1 << 7,
        /// <summary>Bit 8: other / electrical design point constraints (EDP).</summary>
        EdpOther = 1 << 8,
        /// <summary>Bit 10: package / platform-level power limit PL1.</summary>
        Pl1 = 1 << 10,
        /// <summary>Bit 11: package / platform-level power limit PL2.</summary>
        Pl2 = 1 << 11,
    }

    /// <summary>
    /// Throttle-limit state of one telemetry pass, split into which limits clip the CPU right
    /// now and which limits have latched since the last clear. "Latched" means the hardware
    /// log bit is set; "sticky" means latched but not active at the moment, which the TUNING
    /// header shows as a dim amber badge. Every flag is false when the backend is unavailable.
    /// </summary>
    public readonly struct ThrottleLimitState : IEquatable<ThrottleLimitState>
    {
        /// <summary>Live core reasons (0x64F bits [15:0]) that have a badge.</summary>
        public PerfLimitReason CoreActive { get; }
        /// <summary>Core log bits (0x64F bits [31:16]) latched since the last clear, minus the software baseline.</summary>
        public PerfLimitReason CoreLog { get; }
        /// <summary>Live ring / uncore reasons (0x6B1 bits [15:0]); None when the register is not readable.</summary>
        public PerfLimitReason RingActive { get; }
        /// <summary>Ring log bits (0x6B1 bits [31:16]) latched since the last clear, minus the software baseline.</summary>
        public PerfLimitReason RingLog { get; }
        /// <summary>MSR_IA32_PACKAGE_THERM_STATUS bit 0: package thermal status.</summary>
        public bool PackageThermalActive { get; }
        /// <summary>MSR_IA32_PACKAGE_THERM_STATUS bit 10: power limitation status.</summary>
        public bool PackagePowerActive { get; }
        /// <summary>MSR_IA32_PACKAGE_THERM_STATUS bit 12: current limitation status.</summary>
        public bool PackageCurrentActive { get; }

        public ThrottleLimitState(PerfLimitReason coreActive, PerfLimitReason coreLog,
            PerfLimitReason ringActive, PerfLimitReason ringLog,
            bool packageThermalActive, bool packagePowerActive, bool packageCurrentActive)
        {
            CoreActive = coreActive;
            CoreLog = coreLog;
            RingActive = ringActive;
            RingLog = ringLog;
            PackageThermalActive = packageThermalActive;
            PackagePowerActive = packagePowerActive;
            PackageCurrentActive = packageCurrentActive;
        }

        /// <summary>THERMAL badge: a thermal limit (PROCHOT / thermal / RATL) clips the CPU right now.</summary>
        public bool ThermalActive => PackageThermalActive ||
                                     ((CoreActive | RingActive) & PawnIoOcService.ThermalLimitReasons) != 0;
        /// <summary>PL1/PL2 badge: a package power limit clips the CPU right now.</summary>
        public bool PowerLimitActive => PackagePowerActive ||
                                        ((CoreActive | RingActive) & PawnIoOcService.PowerLimitReasons) != 0;
        /// <summary>EDP/CUR badge: a current / electrical design point limit clips the CPU right now.</summary>
        public bool CurrentLimitActive => PackageCurrentActive ||
                                          ((CoreActive | RingActive) & PawnIoOcService.CurrentLimitReasons) != 0;

        /// <summary>Thermal limits whose log bit latched since the last clear, active or not.</summary>
        public PerfLimitReason ThermalLatched => (CoreLog | RingLog) & PawnIoOcService.ThermalLimitReasons;
        /// <summary>Power limits whose log bit latched since the last clear, active or not.</summary>
        public PerfLimitReason PowerLimitLatched => (CoreLog | RingLog) & PawnIoOcService.PowerLimitReasons;
        /// <summary>Current / EDP limits whose log bit latched since the last clear, active or not.</summary>
        public PerfLimitReason CurrentLimitLatched => (CoreLog | RingLog) & PawnIoOcService.CurrentLimitReasons;

        /// <summary>THERMAL badge dim state: a thermal limit latched earlier, none active now.</summary>
        public bool ThermalSticky => !ThermalActive && ThermalLatched != 0;
        /// <summary>PL1/PL2 badge dim state: a power limit latched earlier, none active now.</summary>
        public bool PowerLimitSticky => !PowerLimitActive && PowerLimitLatched != 0;
        /// <summary>EDP/CUR badge dim state: a current / EDP limit latched earlier, none active now.</summary>
        public bool CurrentLimitSticky => !CurrentLimitActive && CurrentLimitLatched != 0;

        public bool Equals(ThrottleLimitState other)
            => CoreActive == other.CoreActive && CoreLog == other.CoreLog &&
               RingActive == other.RingActive && RingLog == other.RingLog &&
               PackageThermalActive == other.PackageThermalActive &&
               PackagePowerActive == other.PackagePowerActive &&
               PackageCurrentActive == other.PackageCurrentActive;

        public override bool Equals(object obj) => obj is ThrottleLimitState other && Equals(other);

        public override int GetHashCode()
            => (int)CoreActive ^ ((int)CoreLog << 8) ^ ((int)RingActive << 12) ^ ((int)RingLog << 16) ^
               (PackageThermalActive ? 1 << 20 : 0) ^ (PackagePowerActive ? 1 << 21 : 0) ^
               (PackageCurrentActive ? 1 << 22 : 0);

        public override string ToString()
            => $"thermal {(ThermalActive ? "active" : ThermalSticky ? "latched" : "-")}, " +
               $"power {(PowerLimitActive ? "active" : PowerLimitSticky ? "latched" : "-")}, " +
               $"current {(CurrentLimitActive ? "active" : CurrentLimitSticky ? "latched" : "-")}";
    }

    /// <summary>Outcome of a CLEAR of the throttle-limit logs (see PawnIoOcService.ClearThrottleLogs).</summary>
    [Flags]
    public enum ThrottleLogClearResult
    {
        /// <summary>No badge-relevant log bit was latched, or the backend is not ready: nothing was written.</summary>
        NothingLatched = 0,
        /// <summary>Log bits were cleared in the hardware: the module accepted the write.</summary>
        HardwareCleared = 1,
        /// <summary>The module refused the write (allow-list): the latched bits are hidden by an in-memory
        /// baseline instead, until a limit latches that is not part of the baseline.</summary>
        SoftwareBaseline = 2,
    }

    /// <summary>
    /// FIVR voltage domains accepted by the Intel OC Mailbox (MSR 0x150).
    /// </summary>
    public enum FivrDomain : uint
    {
        /// <summary>IA Core voltage plane.</summary>
        IaCore = 0x00,
        /// <summary>GT / integrated graphics voltage plane.</summary>
        Gt = 0x01,
        /// <summary>Ring / cache (uncore) voltage plane.</summary>
        Ring = 0x02
    }

    /// <summary>
    /// FIVR voltage offset/mode/target state for one domain, decoded from or encoded into the
    /// mailbox data word (offset bits 31:21, mode bit 20, target bits 19:8, max-ratio bits 7:0).
    /// </summary>
    public readonly struct FivrVoltageState : IEquatable<FivrVoltageState>
    {
        /// <summary>Voltage offset in millivolts (clamped to [-250, +100] when encoded).</summary>
        public double OffsetMv { get; }
        /// <summary>True = Override/Static, false = Adaptive.</summary>
        public bool OverrideMode { get; }
        /// <summary>Voltage target in millivolts (U12.2.10V).</summary>
        public double TargetMv { get; }
        /// <summary>Max OC ratio (bits 7:0), clamped to 0..255 when encoded.</summary>
        public int MaxRatio { get; }

        public FivrVoltageState(double offsetMv, bool overrideMode, double targetMv, int maxRatio)
        {
            OffsetMv = offsetMv;
            OverrideMode = overrideMode;
            TargetMv = targetMv;
            MaxRatio = maxRatio;
        }

        public bool Equals(FivrVoltageState other)
            => OffsetMv.Equals(other.OffsetMv) && OverrideMode == other.OverrideMode &&
               TargetMv.Equals(other.TargetMv) && MaxRatio == other.MaxRatio;

        public override bool Equals(object obj) => obj is FivrVoltageState other && Equals(other);

        public override int GetHashCode()
            => (OffsetMv.GetHashCode() * 397) ^ (OverrideMode ? 1 : 0) ^
               (TargetMv.GetHashCode() * 31) ^ MaxRatio;

        public override string ToString()
            => $"offset {OffsetMv:0.#} mV, {(OverrideMode ? "Override" : "Adaptive")}, " +
               $"target {TargetMv:0.#} mV, max ratio {MaxRatio}";
    }

    /// <summary>
    /// Package power-limit state (PL1/PL2/Tau and their enable bits), decoded from or encoded
    /// into MSR_PKG_POWER_LIMIT (0x610).
    /// </summary>
    public readonly struct PackagePowerLimitState : IEquatable<PackagePowerLimitState>
    {
        /// <summary>Long-term power limit in watts (clamped to 25..250 when encoded).</summary>
        public double Pl1W { get; }
        /// <summary>Short-term power limit in watts (clamped to 25..300 when encoded).</summary>
        public double Pl2W { get; }
        public bool Pl1Enabled { get; }
        public bool Pl2Enabled { get; }
        /// <summary>Turbo time window in seconds (clamped to 1..128 when encoded).</summary>
        public int TauSec { get; }

        public PackagePowerLimitState(double pl1W, double pl2W, bool pl1Enabled, bool pl2Enabled, int tauSec)
        {
            Pl1W = pl1W;
            Pl2W = pl2W;
            Pl1Enabled = pl1Enabled;
            Pl2Enabled = pl2Enabled;
            TauSec = tauSec;
        }

        public bool Equals(PackagePowerLimitState other)
            => Pl1W.Equals(other.Pl1W) && Pl2W.Equals(other.Pl2W) &&
               Pl1Enabled == other.Pl1Enabled && Pl2Enabled == other.Pl2Enabled && TauSec == other.TauSec;

        public override bool Equals(object obj) => obj is PackagePowerLimitState other && Equals(other);

        public override int GetHashCode()
            => (Pl1W.GetHashCode() * 397) ^ (Pl2W.GetHashCode() * 31) ^
               (Pl1Enabled ? 1 : 0) ^ (Pl2Enabled ? 2 : 0) ^ TauSec;

        public override string ToString()
            => $"PL1 {Pl1W:0.#} W ({OnOff(Pl1Enabled)}), PL2 {Pl2W:0.#} W ({OnOff(Pl2Enabled)}), Tau {TauSec} s";

        private static string OnOff(bool value) => value ? "on" : "off";
    }

    /// <summary>
    /// Intel OC Mailbox / telemetry layer over a driver-agnostic <see cref="IMsrTransport"/>.
    /// The default transport is <see cref="PawnIoMsrTransport"/> (optional PawnIO.sys + signed
    /// IntelMSR.bin), but every register access goes through <see cref="IMsrTransport"/>, so the
    /// kernel backend can be swapped without changing any OC or telemetry logic here.
    ///
    /// Everything degrades to false/NaN when the transport is unavailable, so AWR7+ remains a
    /// 100% driverless utility on machines without PawnIO installed. This layer never touches
    /// the Dell WMI OC methods (Clear_OCFailSafeFlag 0x0F / Set_OCUIBIOSControl 0x0E) so custom
    /// NVRAM/setup_var OC settings are never disturbed.
    /// </summary>
    public sealed class PawnIoOcService : IPawnIoOcService
    {
        // OC Mailbox (MSR 0x150) command codes.
        private const uint FivrCmdRead = 0x10;
        private const uint FivrCmdWrite = 0x11;
        private const uint FivrCmdReadIccMax = 0x16;
        private const uint FivrCmdWriteIccMax = 0x17;
        // AVX2 negative ratio offset: 0x1A (read) / 0x1B (write). The former 0x14/0x15 pair is
        // the BCLK Aware Adaptive Voltage / PVD Ratio Threshold command, not the AVX2 offset.
        // Data word on SKL/CFL: bits [9:5] = AVX2 ratio offset (0..31), bits [4:0] = AVX-512
        // (AVX3) ratio offset. Desktop Coffee Lake (i7-8700K) has no AVX-512, so [4:0] must stay
        // 0: PCODE refuses any non-zero value there with completion code 0x09. A CPU or module
        // that refuses the command simply makes these return false.
        private const uint FivrCmdReadAvx2 = 0x1A;
        private const uint FivrCmdWriteAvx2 = 0x1B;

        // Mailbox transaction bounds.
        private const ulong OcMailboxBusyBit = 1UL << 63;
        private const int OcMailboxTimeoutMs = 100;

        // FIVR S11.0.10V voltage offset: 11-bit two's complement, 1 LSB = 1000/1024 mV.
        // The 1.024 factor converts millivolts into the 10-fractional-bit representation.
        private const double FivrVoltLsbToMv = 1.024;
        public const double MinFivrOffsetMv = -250.0;
        public const double MaxFivrOffsetMv = 100.0;

        // Package power limits.
        public const double MinPl1W = 25.0;
        public const double MaxPl1W = 250.0;
        public const double MinPl2W = 25.0;
        public const double MaxPl2W = 300.0;
        public const int MinTauSec = 1;
        public const int MaxTauSec = 128;
        private const ulong PkgPowerWritableMask =
            0x00007FFFUL |          // PL1 raw (bits 14:0)
            (1UL << 15) |           // PL1 enable
            (0x7FUL << 17) |        // Tau (bits 23:17)
            (0x7FFFUL << 32) |      // PL2 raw (bits 46:32)
            (1UL << 47);            // PL2 enable

        // Turbo ratio limits (MSR 0x1AD): 1..6 core multipliers, bytes 0..5.
        public const int TurboRatioCount = 6;
        public const int MinTurboRatio = 8;
        public const int MaxTurboRatio = 53;

        // AVX2 negative ratio offset (OC Mailbox 0x1A / 0x1B): a 5-bit field in data bits [9:5].
        public const int MinAvx2Offset = 0;
        public const int MaxAvx2Offset = 31;
        private const int Avx2OffsetShift = 5;
        private const ulong Avx2OffsetMask = 0x1FUL << Avx2OffsetShift;

        // IccMax is written in 0.25 A steps, up to 255.75 A (0x3FF).
        private const double IccMaxStepA = 0.25;
        private const ulong IccMaxMask = 0x3FF;

        // i7-8700K physical core count (the Aurora R7 target CPU).
        public const int PhysicalCoreCount = 6;

        // TCC Activation Offset (MSR 0x1A2 bits 27:24): a 4-bit field in degrees C on Coffee Lake
        // (Intel SDM vol. 4, table 2-39). Throttling starts at TjMax minus this offset. Every other
        // bit of the register (TjMax in 23:16, the fan / lock bits in 31:28) is left untouched.
        public const int MinTccActivationOffset = 0;
        public const int MaxTccActivationOffset = 15;
        private const int TccActivationOffsetShift = 24;
        private const ulong TccActivationOffsetMask = 0xFUL << TccActivationOffsetShift;

        // IA32_CORE_PERF_LIMIT_REASONS (0x64F) / IA32_RING_PERF_LIMIT_REASONS (0x6B1): bits [15:0]
        // are the live status, bits [31:16] the matching latched log bits.
        private const ulong LimitStatusMask = 0xFFFFUL;
        private const ulong LimitLogMask = LimitStatusMask << 16;
        private const PerfLimitReason KnownLimitReasons =
            PerfLimitReason.Prochot | PerfLimitReason.Thermal | PerfLimitReason.Ratl |
            PerfLimitReason.VrTdc | PerfLimitReason.EdpOther | PerfLimitReason.Pl1 | PerfLimitReason.Pl2;

        /// <summary>Reasons behind the THERMAL badge: every limit with a thermal cause.</summary>
        public const PerfLimitReason ThermalLimitReasons =
            PerfLimitReason.Prochot | PerfLimitReason.Thermal | PerfLimitReason.Ratl;
        /// <summary>Reasons behind the PL1/PL2 badge.</summary>
        public const PerfLimitReason PowerLimitReasons = PerfLimitReason.Pl1 | PerfLimitReason.Pl2;
        /// <summary>Reasons behind the EDP/CUR badge: VR thermal design current and electrical design point.</summary>
        public const PerfLimitReason CurrentLimitReasons = PerfLimitReason.VrTdc | PerfLimitReason.EdpOther;

        private readonly ILogService _log;
        private readonly IMsrTransport _transport;
        private readonly object _gate = new object();

        // Backend enable/disable state.
        private volatile bool _enabled;

        private bool _unitsLoaded;
        private bool _powerHandlerAttached;

        // Cached pre-flight / telemetry constants read once after the module loads.
        private double _rapPowerUnitW = double.NaN;
        private double _rapEnergyUnitJ = double.NaN;
        private double _rapTimeUnitS = double.NaN;
        private double _tjMaxC = double.NaN;
        // TCC Activation Offset (MSR 0x1A2 bits 27:24) in °C: throttling starts this far below
        // TjMax. NaN until the same register has been read successfully.
        private double _tccActivationOffsetC = double.NaN;
        private int _maxNonTurboRatio;
        private bool _isOverclockingLocked;
        // False until MSR_FLEX_RATIO (0x194) has actually been read: the official IntelMSR.bin
        // cannot read it, and an unreadable lock must be reported as unknown, not as unlocked.
        private bool _isOverclockingLockKnown;
        private bool _isPowerLimitLocked;

        // A refused mailbox command that is retried must not flood the log: the first
        // rejection is logged, identical repeats inside the window are dropped.
        private const double MailboxErrorRepeatWindowSeconds = 2.0;
        private readonly RepeatedErrorThrottle _mailboxErrorThrottle =
            new RepeatedErrorThrottle(MailboxErrorRepeatWindowSeconds);

        // Active OC snapshot for power-resume re-apply (Step 2 wires the UI to this).
        private volatile bool _autoReapplyOnResume;
        private volatile bool _snapshotActive;
        private FivrVoltageState? _fivrIaCore;
        private FivrVoltageState? _fivrRing;
        private FivrVoltageState? _fivrGt;
        private byte[] _turboRatios;
        private bool _hasUncore;
        private int _uncoreMax;
        private int _uncoreMin;
        private PackagePowerLimitState? _powerLimits;
        private double? _iccmaxA;
        private int _epp = -1;
        private bool? _bdProchot;
        private int _avx2Offset = -1;
        // TCC Activation Offset (MSR 0x1A2) of the active OC snapshot; -1 until the first accepted write.
        private int _tccActivationOffset = -1;
        // Set when the backend refused a write to MSR 0x1A2 or the CPU did not keep it: the control
        // then reports N/A instead of a REJECTED on every APPLY. Cleared when the backend is re-probed.
        private bool _tccOffsetWriteRefused;
        private bool _tccOffsetRefusalNoted;

        // Throttle-limit logs. The official IntelMSR.bin cannot write 0x64F / 0x6B1, so after a
        // refused hardware clear the latched bits are hidden by an in-memory baseline instead of
        // being retried: a retry would fail identically and only repeat the transport's warning.
        private PerfLimitReason _coreLogBaseline;
        private PerfLimitReason _ringLogBaseline;
        private bool _coreLogClearRefused;
        private bool _ringLogClearRefused;
        private bool _coreLogClearNoted;
        private bool _ringLogClearNoted;

        /// <summary>Creates the service over the default PawnIO (IntelMSR) transport.</summary>
        public PawnIoOcService(ILogService log)
            : this(new PawnIoMsrTransport(log), log)
        {
        }

        /// <summary>Creates the service over an injected, driver-agnostic MSR transport.</summary>
        public PawnIoOcService(IMsrTransport transport, ILogService log)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _log = log;
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _powerHandlerAttached = true;
            }
            catch (Exception ex)
            {
                _log?.Warn($"PawnIO resume notification unavailable: {ex.Message}");
            }
        }

        // ---- Status ----------------------------------------------------------------------

        /// <summary>True when the driver is installed and loadable. Returns false when disabled.</summary>
        public bool IsDriverInstalled
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _transport.IsDriverInstalled; } }
        }

        /// <summary>True when the module is loaded and ready. Returns false when disabled.</summary>
        public bool IsModuleLoaded
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _transport.IsModuleLoaded; } }
        }

        /// <summary>True when the backend is enabled and ready. Returns false when disabled.</summary>
        public bool IsReady
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _transport.IsReady; } }
        }

        /// <summary>Status message. Returns "Disabled (opt-in OFF)." when disabled without probing.</summary>
        public string StatusMessage
        {
            get { lock (_gate) { if (!_enabled) return "Disabled (opt-in OFF)."; EnsureLoadedLocked(); return _transport.StatusMessage; } }
        }

        /// <summary>True when the backend's kernel driver is present and loadable. Delegates directly to transport without probing.</summary>
        public bool IsDriverPresent
        {
            get { lock (_gate) { return _transport.IsDriverPresent; } }
        }

        /// <summary>
        /// True when the overclocking control backend is enabled. False by default. The setter
        /// routes through <see cref="SetEnabled"/> so switching OFF always unloads the transport
        /// and resets the cached telemetry / OC snapshot instead of only flipping the flag.
        /// </summary>
        public bool IsEnabled
        {
            get { return _enabled; }
            set { SetEnabled(value); }
        }

        /// <summary>Enables or disables the overclocking control backend. When disabled, all MSR operations return false/NaN.</summary>
        public void SetEnabled(bool enabled)
        {
            lock (_gate)
            {
                if (_enabled == enabled) return; // Idempotent: no log for redundant calls
                _enabled = enabled;

                if (enabled && !_transport.IsReady)
                {
                    // Enable request but backend not ready yet
                    _log?.Info("PawnIO OC backend enable requested; waiting for initialization...");
                }
                else if (!enabled)
                {
                    // HARD GATE: Disable all MSR access, reset cached telemetry state.
                    // Keep OC snapshot values but never reapply while disabled.
                    _transport.Unload();

                    // Reset all cached telemetry and lock state to NaN/false/zero.
                    _unitsLoaded = false;
                    _rapPowerUnitW = double.NaN;
                    _rapEnergyUnitJ = double.NaN;
                    _rapTimeUnitS = double.NaN;
                    _tjMaxC = double.NaN;
                    _tccActivationOffsetC = double.NaN;
                    _maxNonTurboRatio = 0;
                    _isOverclockingLocked = false;
                    _isOverclockingLockKnown = false;
                    _isPowerLimitLocked = false;

                    // Reset TCC offset write refusal state.
                    _tccOffsetWriteRefused = false;
                    _tccOffsetRefusalNoted = false;

                    // Reset throttle-limit log baselines and refusal tracking.
                    _coreLogBaseline = PerfLimitReason.None;
                    _ringLogBaseline = PerfLimitReason.None;
                    _coreLogClearRefused = false;
                    _ringLogClearRefused = false;
                    _coreLogClearNoted = false;
                    _ringLogClearNoted = false;

                    // Clear write-refused flags for MSR writes.
                    _fivrIaCore = null;
                    _fivrRing = null;
                    _fivrGt = null;
                    _turboRatios = null;
                    _hasUncore = false;
                    _uncoreMax = 0;
                    _uncoreMin = 0;
                    _powerLimits = null;
                    _iccmaxA = null;
                    _epp = -1;
                    _bdProchot = null;
                    _avx2Offset = -1;
                    _tccActivationOffset = -1;

                    // Clear snapshot state but KEEP OC snapshot values for future re-apply.
                    _snapshotActive = false;

                    // Reset auto-reapply flag on disable.
                    _autoReapplyOnResume = false;

                    _log?.Info("PawnIO OC backend disabled: all MSR access blocked, telemetry reset.");
                }
            }
        }

        /// <summary>True when overclocking is locked by hardware. Returns false when disabled.</summary>
        public bool IsOverclockingLocked
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _isOverclockingLocked; } }
        }

        /// <inheritdoc />
        /// <summary>True when the overclocking lock has been read. Returns false when disabled.</summary>
        public bool IsOverclockingLockKnown
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _isOverclockingLockKnown; } }
        }

        /// <inheritdoc />
        /// <summary>True when SpeedShift EPP is supported. Returns false when disabled.</summary>
        public bool SupportsSpeedShiftEpp
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _transport.SupportsSpeedShiftEpp; } }
        }

        /// <inheritdoc />
        /// <summary>True when BD Prochot is supported. Returns false when disabled.</summary>
        public bool SupportsBdProchot
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _transport.SupportsBdProchot; } }
        }

        /// <summary>True when power limit is locked by hardware. Returns false when disabled.</summary>
        public bool IsPowerLimitLocked
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _isPowerLimitLocked; } }
        }

        /// <summary>Maximum non-turbo ratio. Returns 0 when disabled.</summary>
        public int MaxNonTurboRatio
        {
            get { lock (_gate) { if (!_enabled) return 0; EnsureLoadedLocked(); return _maxNonTurboRatio; } }
        }

        /// <summary>True when auto-reapply on resume is enabled.</summary>
        public bool AutoReapplyOnResume
        {
            get => _autoReapplyOnResume;
            set => _autoReapplyOnResume = value;
        }

        /// <summary>RAPL power unit in watts. Returns NaN when disabled.</summary>
        public double RapPowerUnitW
        {
            get { lock (_gate) { if (!_enabled) return double.NaN; EnsureLoadedLocked(); return _rapPowerUnitW; } }
        }

        /// <summary>RAPL energy unit in joules. Returns NaN when disabled.</summary>
        public double RapEnergyUnitJ
        {
            get { lock (_gate) { if (!_enabled) return double.NaN; EnsureLoadedLocked(); return _rapEnergyUnitJ; } }
        }

        /// <summary>RAPL time unit in seconds. Returns NaN when disabled.</summary>
        public double RapTimeUnitS
        {
            get { lock (_gate) { if (!_enabled) return double.NaN; EnsureLoadedLocked(); return _rapTimeUnitS; } }
        }

        /// <summary>Maximum TjMax temperature in °C. Returns NaN when disabled.</summary>
        public double TjMaxC
        {
            get { lock (_gate) { if (!_enabled) return double.NaN; EnsureLoadedLocked(); return _tjMaxC; } }
        }

        /// <summary>TCC Activation Offset in °C. Returns NaN when disabled.</summary>
        public double TccActivationOffsetC
        {
            get { lock (_gate) { if (!_enabled) return double.NaN; EnsureLoadedLocked(); return _tccActivationOffsetC; } }
        }

        /// <inheritdoc />
        /// <summary>True when TCC Activation Offset is supported. Returns false when disabled.</summary>
        public bool SupportsTccActivationOffset
        {
            get
            {
                lock (_gate)
                {
                    if (!_enabled) return false;
                    // The register must be readable (the editor needs TjMax and the current offset) and
                    // no write to it may have been refused so far.
                    return EnsureLoadedLocked() && !double.IsNaN(_tccActivationOffsetC) && !_tccOffsetWriteRefused;
                }
            }
        }

        /// <inheritdoc />
        /// <summary>True when ring performance limit reasons are supported. Returns false when disabled.</summary>
        public bool SupportsRingPerfLimitReasons
        {
            get { lock (_gate) { if (!_enabled) return false; EnsureLoadedLocked(); return _transport.SupportsRingPerfLimitReasons; } }
        }

        // ---- Driver install ----------------------------------------------------------------

        /// <summary>Installs the optional driver via the transport, then re-reads its constants.</summary>
        public async Task InstallDriverViaWingetAsync()
        {
            // Winget install may run while disabled; only skip post-install telemetry probing/reset when disabled.
            await _transport.InstallDriverAsync().ConfigureAwait(false);

            lock (_gate)
            {
                if (!_enabled) return;  // Skip telemetry refresh/reset when disabled

                _unitsLoaded = false;
                _rapPowerUnitW = double.NaN;
                _rapEnergyUnitJ = double.NaN;
                _rapTimeUnitS = double.NaN;
                _tjMaxC = double.NaN;
                _tccActivationOffsetC = double.NaN;
                _maxNonTurboRatio = 0;
                _isOverclockingLocked = false;
                _isOverclockingLockKnown = false;
                _isPowerLimitLocked = false;
                // A re-probed backend may be a different module: earlier write refusals no longer apply.
                _tccOffsetWriteRefused = false;
                _tccOffsetRefusalNoted = false;
                _coreLogClearRefused = false;
                _ringLogClearRefused = false;
                _coreLogClearNoted = false;
                _ringLogClearNoted = false;
            }
        }

        // ---- Raw MSR access (zero-allocation telemetry hot path) ---------------------------

        public bool TryReadMsr(uint index, out ulong value)
        {
            value = 0;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                return TryReadMsrLocked(index, out value);
            }
        }

        public bool TryWriteMsr(uint index, ulong value)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                return TryWriteMsrLocked(index, value);
            }
        }

        /// <summary>
        /// Reads an MSR on a specific physical core by temporarily pinning the calling thread's
        /// affinity to that core, then restoring it. Used for per-core DTS temperature reads.
        /// </summary>
        public bool TryReadMsrOnCore(int coreIndex, uint index, out ulong value)
        {
            value = 0;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                return TryReadMsrOnCoreLocked(coreIndex, index, out value);
            }
        }

        /// <summary>
        /// Live temperature of the hottest physical core in °C: every core's digital thermal
        /// sensor (MSR_IA32_THERM_STATUS 0x19C) is read with the thread pinned to that core and
        /// evaluated as TjMax minus the readout, exactly like the per-core SENSORS rows. Returns
        /// false when PawnIO is unavailable, TjMax is unknown or no core answered, so callers
        /// never see a made-up value.
        /// </summary>
        public bool TryReadCoreMaxTemperature(out int temperatureC)
        {
            temperatureC = -1;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                var tjMax = _tjMaxC;
                if (double.IsNaN(tjMax) || tjMax <= 0) return false;

                var max = double.NaN;
                for (var core = 0; core < PhysicalCoreCount; core++)
                {
                    if (!TryReadMsrOnCoreLocked(core, Msr.ThermStatus, out var coreTherm)) continue;
                    var temperature = tjMax - ((coreTherm >> 16) & 0x7F);
                    if (double.IsNaN(max) || temperature > max) max = temperature;
                }

                if (double.IsNaN(max)) return false;
                temperatureC = (int)Math.Round(max, MidpointRounding.AwayFromZero);
                return true;
            }
        }

        /// <summary>
        /// Reads IA32_MPERF (0xE7) and IA32_APERF (0xE8) of one physical core with the thread
        /// pinned to it, one affinity switch for the pair. Both counters only advance in C0:
        /// MPERF at the constant TSC rate and APERF at the real core clock, so their ratio over
        /// an interval is the average frequency ratio. Returns false when PawnIO is unavailable
        /// or either register was rejected.
        /// </summary>
        public bool TryReadCoreMperfAperf(int coreIndex, out ulong mperf, out ulong aperf)
        {
            mperf = 0;
            aperf = 0;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (coreIndex < 0 || coreIndex >= PhysicalCoreCount) return false;

                if (!ThreadAffinity.TryPin(coreIndex, out var previous)) return false;
                try
                {
                    // Both reads run: a rejected pair must not leave a half-updated caller.
                    var gotMperf = TryReadMsrLocked(Msr.Mperf, out mperf);
                    var gotAperf = TryReadMsrLocked(Msr.Aperf, out aperf);
                    return gotMperf && gotAperf;
                }
                finally
                {
                    ThreadAffinity.Restore(previous);
                }
            }
        }

        /// <summary>
        /// Reads the live and the latched throttle-limit reasons from the package thermal status
        /// (0x1B1), the core perf-limit-reasons (0x64F) and, when the module exposes it, the ring
        /// perf-limit-reasons (0x6B1) MSRs. Returns false (and a neutral state) when PawnIO is
        /// unavailable; a register the module refuses is simply left out of the state, so one
        /// unreadable register never fails the whole pass.
        /// </summary>
        public bool TryReadThrottleLimits(out ThrottleLimitState state)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked())
                {
                    state = default;
                    return false;
                }

                ulong? package = TryReadMsrLocked(Msr.PackageThermStatus, out var pkgTherm) ? pkgTherm : null;
                ulong? core = TryReadMsrLocked(Msr.CorePerfLimitReasons, out var coreReasons) ? coreReasons : null;
                ulong? ring = null;
                if (_transport.SupportsRingPerfLimitReasons &&
                    TryReadMsrLocked(Msr.RingPerfLimitReasons, out var ringReasons))
                    ring = ringReasons;

                state = ClassifyThrottleLimits(core, ring, package, _coreLogBaseline, _ringLogBaseline);
                return true;
            }
        }

        /// <summary>
        /// Clears the latched limit logs (0x64F / 0x6B1 bits [31:16]) for the three TUNING limit
        /// badges. The log bits are cleared by writing 0 to them (Intel SDM vol. 4: "This log bit
        /// will remain set until cleared by software writing 0"), so the register is read and
        /// written back with only its log bits cleared. When the module refuses the write (the
        /// official IntelMSR.bin has no write entry for these registers) the latched bits are
        /// hidden by a software baseline instead, the refusal is noted once, and the hardware is
        /// not asked again until the backend is re-probed. Never throws.
        /// </summary>
        public ThrottleLogClearResult ClearThrottleLogs()
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return ThrottleLogClearResult.NothingLatched;

                var result = ThrottleLogClearResult.NothingLatched;
                if (TryReadMsrLocked(Msr.CorePerfLimitReasons, out var core))
                    result |= ClearLimitLogLocked(Msr.CorePerfLimitReasons, core, "core",
                        ref _coreLogBaseline, ref _coreLogClearRefused, ref _coreLogClearNoted);
                if (_transport.SupportsRingPerfLimitReasons &&
                    TryReadMsrLocked(Msr.RingPerfLimitReasons, out var ring))
                    result |= ClearLimitLogLocked(Msr.RingPerfLimitReasons, ring, "ring",
                        ref _ringLogBaseline, ref _ringLogClearRefused, ref _ringLogClearNoted);
                return result;
            }
        }

        /// <summary>Clears one register's log bits; caller holds <see cref="_gate"/>.</summary>
        private ThrottleLogClearResult ClearLimitLogLocked(uint register, ulong current, string domain,
            ref PerfLimitReason baseline, ref bool refused, ref bool noted)
        {
            var latched = ParseLimitLog(current);
            if (latched == PerfLimitReason.None) return ThrottleLogClearResult.NothingLatched;

            if (refused)
            {
                // Everything already in the baseline is hidden anyway: only a newly latched bit
                // counts as something to clear.
                if ((latched & ~baseline) == PerfLimitReason.None) return ThrottleLogClearResult.NothingLatched;
                baseline |= latched;
                return ThrottleLogClearResult.SoftwareBaseline;
            }

            if (TryWriteMsrLocked(register, BuildLimitLogClearValue(current)))
            {
                baseline = PerfLimitReason.None;
                return ThrottleLogClearResult.HardwareCleared;
            }
            refused = true;
            if (!noted)
            {
                noted = true;
                _log?.Info($"PawnIO: the loaded module refused clearing the {domain} limit log " +
                           $"(MSR 0x{register:X3} is read-only there) - latched limits are hidden in " +
                           "software instead, and a new limit hit will show up again.");
            }

            // Software clear: everything latched right now counts as acknowledged; only bits that
            // latch afterwards are reported again.
            baseline |= latched;
            return ThrottleLogClearResult.SoftwareBaseline;
        }

        /// <summary>
        /// Live CPU package die temperature (°C) from the package thermal-status DTS reading
        /// (bits 22:16 of MSR_IA32_PACKAGE_THERM_STATUS, i.e. TjMax - digital reading). Returns
        /// false when PawnIO is unavailable, the read is rejected, or TjMax is invalid.
        /// </summary>
        public bool TryReadPackageDieTemperature(out int temperatureC)
        {
            temperatureC = -1;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;

                var tjMax = _tjMaxC;
                if (double.IsNaN(tjMax) || tjMax <= 0) return false;
                if (!TryReadMsrLocked(Msr.PackageThermStatus, out var therm)) return false;

                var dts = (int)((therm >> 16) & 0x7F);
                temperatureC = (int)Math.Round(tjMax) - dts;
                return true;
            }
        }

        // ---- OC operations -----------------------------------------------------------------

        public bool ReadFivrVoltage(FivrDomain domain, out FivrVoltageState state)
        {
            state = default;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!OcMailboxLocked(FivrCmdRead, (uint)domain, 0, 0, out var result)) return false;
                state = UnpackFivrVoltage(result & 0xFFFFFFFF);
                return true;
            }
        }

        public bool WriteFivrVoltage(FivrDomain domain, FivrVoltageState state)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!WriteFivrVoltageLocked(domain, state, out var applied)) return false;
                SnapshotFivr(domain, applied);
                return true;
            }
        }

        public bool ReadTurboRatioLimits(byte[] ratios)
        {
            if (ratios == null || ratios.Length < TurboRatioCount) return false;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!TryReadMsrLocked(Msr.TurboRatioLimit, out var value)) return false;
                UnpackTurboRatios(value, ratios);
                return true;
            }
        }

        public bool WriteTurboRatioLimits(byte[] ratios)
        {
            if (ratios == null || ratios.Length < TurboRatioCount) return false;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!TryReadMsrLocked(Msr.TurboRatioLimit, out var current)) return false;
                var value = (current & ~0xFFFFFFFFFFFFUL) | PackTurboRatios(ratios);
                if (!TryWriteMsrLocked(Msr.TurboRatioLimit, value)) return false;
                _turboRatios = new byte[TurboRatioCount];
                Array.Copy(ratios, _turboRatios, TurboRatioCount);
                _snapshotActive = true;
                return true;
            }
        }

        public bool ReadUncoreRatio(out int maxRingRatio, out int minRingRatio)
        {
            maxRingRatio = 0;
            minRingRatio = 0;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!TryReadMsrLocked(Msr.UncoreRatioLimit, out var value)) return false;
                UnpackUncoreRatio(value, out maxRingRatio, out minRingRatio);
                return true;
            }
        }

        public bool WriteUncoreRatio(int maxRingRatio, int minRingRatio)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!TryReadMsrLocked(Msr.UncoreRatioLimit, out var current)) return false;
                var value = (current & ~0x7FFFUL) | PackUncoreRatio(maxRingRatio, minRingRatio);
                if (!TryWriteMsrLocked(Msr.UncoreRatioLimit, value)) return false;
                _hasUncore = true;
                _uncoreMax = maxRingRatio;
                _uncoreMin = minRingRatio;
                _snapshotActive = true;
                return true;
            }
        }

        public bool ReadPackagePowerLimits(out PackagePowerLimitState state)
        {
            state = default;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!TryReadMsrLocked(Msr.PkgPowerLimit, out var value)) return false;
                state = UnpackPackagePowerLimits(value, _rapPowerUnitW, _rapTimeUnitS);
                return true;
            }
        }

        public bool WritePackagePowerLimits(PackagePowerLimitState state)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!(_rapPowerUnitW > 0) || !(_rapTimeUnitS > 0)) return false;
                if (!TryReadMsrLocked(Msr.PkgPowerLimit, out var current)) return false;
                var packed = PackPackagePowerLimits(state, _rapPowerUnitW, _rapTimeUnitS);
                var value = (current & ~PkgPowerWritableMask) | (packed & PkgPowerWritableMask);
                value &= ~(1UL << 63); // never set the lock bit
                if (!TryWriteMsrLocked(Msr.PkgPowerLimit, value)) return false;
                _powerLimits = state;
                _snapshotActive = true;
                return true;
            }
        }

        public bool ReadIccMax(out double amps)
        {
            amps = double.NaN;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!OcMailboxLocked(FivrCmdReadIccMax, (uint)FivrDomain.IaCore, 0, 0, out var result))
                    return false;
                amps = (result & IccMaxMask) * IccMaxStepA;
                return true;
            }
        }

        public bool WriteIccMax(double amps)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                var raw = (ulong)Math.Clamp((int)Math.Round(amps / IccMaxStepA), 0, (int)IccMaxMask);
                if (!OcMailboxLocked(FivrCmdWriteIccMax, (uint)FivrDomain.IaCore, raw, 0, out _))
                    return false;
                _iccmaxA = amps;
                _snapshotActive = true;
                return true;
            }
        }

        public bool ReadSpeedShiftEpp(out int epp)
        {
            epp = -1;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                // The official IntelMSR.bin rejects 0x774: do not even ask unless supported.
                if (!SupportsSpeedShiftEpp) return false;
                if (!TryReadMsrLocked(Msr.HwpRequest, out var value)) return false;
                epp = (int)((value >> 16) & 0xFF);
                return true;
            }
        }

        public bool WriteSpeedShiftEpp(int epp)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!SupportsSpeedShiftEpp) return false;
                if (!TryReadMsrLocked(Msr.HwpRequest, out var current)) return false;
                var value = (current & ~(0xFFUL << 16)) | ((ulong)(epp & 0xFF) << 16);
                if (!TryWriteMsrLocked(Msr.HwpRequest, value)) return false;
                _epp = epp & 0xFF;
                _snapshotActive = true;
                return true;
            }
        }

        public bool ReadBdProchot(out bool enabled)
        {
            enabled = false;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                // The official IntelMSR.bin rejects 0x1FC: do not even ask unless supported.
                if (!SupportsBdProchot) return false;
                if (!TryReadMsrLocked(Msr.PowerCtl, out var value)) return false;
                enabled = (value & 1) == 1;
                return true;
            }
        }

        public bool WriteBdProchot(bool enabled)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!SupportsBdProchot) return false;
                if (!TryReadMsrLocked(Msr.PowerCtl, out var current)) return false;
                var value = enabled ? (current | 1UL) : (current & ~1UL);
                if (!TryWriteMsrLocked(Msr.PowerCtl, value)) return false;
                _bdProchot = enabled;
                _snapshotActive = true;
                return true;
            }
        }

        /// <summary>
        /// Reads the TCC Activation Offset (0..15 °C) straight from MSR 0x1A2 bits [27:24] and
        /// refreshes the cached value the SENSORS TjMax distance uses. Returns false when PawnIO
        /// is unavailable or the register is rejected.
        /// </summary>
        public bool ReadTccActivationOffset(out int offsetC)
        {
            offsetC = 0;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!TryReadMsrLocked(Msr.TemperatureTarget, out var target)) return false;
                offsetC = UnpackTccActivationOffset(target);
                _tccActivationOffsetC = offsetC;
                return true;
            }
        }

        /// <summary>
        /// Lowers the throttle point to TjMax minus <paramref name="offsetC"/> (clamped to 0..15)
        /// through a read-modify-write of MSR 0x1A2 that changes bits [27:24] only, and adds the
        /// value to the active OC snapshot for the power-resume re-apply. Returns false when
        /// PawnIO is unavailable, the register cannot be read, the module refuses the write, or
        /// the CPU did not keep the value (firmware lock / not programmable).
        /// </summary>
        public bool WriteTccActivationOffset(int offsetC)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!WriteTccActivationOffsetLocked(offsetC, out var applied)) return false;
                _tccActivationOffset = applied;
                _snapshotActive = true;
                return true;
            }
        }

        /// <summary>Caller holds <see cref="_gate"/>.</summary>
        private bool WriteTccActivationOffsetLocked(int offsetC, out int applied)
        {
            applied = Math.Clamp(offsetC, MinTccActivationOffset, MaxTccActivationOffset);
            // A refusal is final for this backend: asking again would only repeat its warning.
            if (_tccOffsetWriteRefused) return false;
            if (!TryReadMsrLocked(Msr.TemperatureTarget, out var current)) return false;

            if (!TryWriteMsrLocked(Msr.TemperatureTarget, PackTccActivationOffset(current, applied)))
            {
                RefuseTccOffsetWrite("the loaded module refused the write to MSR 0x1A2 (read-only " +
                                     "allow-list; IntelMSR.bin 0.2.12 and later allow it)", warn: false);
                return false;
            }

            // A firmware lock or a CPU without a programmable offset ignores the write without an
            // error: only the read-back tells whether the value really landed.
            if (TryReadMsrLocked(Msr.TemperatureTarget, out var readBack) &&
                UnpackTccActivationOffset(readBack) != applied)
            {
                RefuseTccOffsetWrite("the CPU did not keep the value (locked by the firmware or not " +
                                     "programmable on this model)", warn: true);
                return false;
            }

            _tccActivationOffsetC = applied;
            return true;
        }

        /// <summary>
        /// Marks the TCC offset as not writable and explains why, once per backend probe: the
        /// control then shows N/A instead of a REJECTED line on every APPLY. Caller holds the gate.
        /// </summary>
        private void RefuseTccOffsetWrite(string reason, bool warn)
        {
            _tccOffsetWriteRefused = true;
            if (_tccOffsetRefusalNoted) return;
            _tccOffsetRefusalNoted = true;
            var message = "PawnIO OC: TCC Activation Offset cannot be written - " + reason +
                          ". The TCC OFFSET control stays N/A until the backend is re-probed.";
            // A module refusal already produced the transport's own HRESULT warning.
            if (warn) _log?.Warn(message);
            else _log?.Info(message);
        }

        /// <summary>
        /// Reads the AVX2 negative ratio offset (0..31) from data bits [9:5] of the cmd 0x1A
        /// word. Bits [4:0] of that word are the AVX-512 (AVX3) offset and are not part of it.
        /// </summary>
        public bool ReadAvx2NegativeOffset(out int offset)
        {
            offset = 0;
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                if (!OcMailboxLocked(FivrCmdReadAvx2, 0, 0, 0, out var result)) return false;
                offset = (int)((result >> Avx2OffsetShift) & 0x1F);
                return true;
            }
        }

        /// <inheritdoc cref="WriteAvx2NegativeOffsetLocked" />
        public bool WriteAvx2NegativeOffset(int offset)
        {
            lock (_gate)
            {
                if (!EnsureLoadedLocked()) return false;
                var clamped = Math.Clamp(offset, MinAvx2Offset, MaxAvx2Offset);
                if (!WriteAvx2NegativeOffsetLocked(clamped)) return false;
                _avx2Offset = clamped;
                _snapshotActive = true;
                return true;
            }
        }

        /// <summary>Clears the active OC snapshot so power-resume re-apply becomes a no-op.</summary>
        public void ClearOcSnapshot()
        {
            lock (_gate)
            {
                _fivrIaCore = null;
                _fivrRing = null;
                _fivrGt = null;
                _turboRatios = null;
                _hasUncore = false;
                _uncoreMax = 0;
                _uncoreMin = 0;
                _powerLimits = null;
                _iccmaxA = null;
                _epp = -1;
                _bdProchot = null;
                _avx2Offset = -1;
                _tccActivationOffset = -1;
                _snapshotActive = false;
            }
        }

        // ---- Bit-packing helpers (pure, fully unit-tested) ---------------------------------

        /// <summary>
        /// Returns MSR_IA32_TEMPERATURE_TARGET (0x1A2) with the TCC Activation Offset (bits
        /// [27:24]) set to <paramref name="offsetC"/>, clamped to 0..15. Every other bit of
        /// <paramref name="current"/> - TjMax in [23:16] and the bits above the field - is kept
        /// exactly as read.
        /// </summary>
        public static ulong PackTccActivationOffset(ulong current, int offsetC)
        {
            var clamped = (ulong)(uint)Math.Clamp(offsetC, MinTccActivationOffset, MaxTccActivationOffset);
            return (current & ~TccActivationOffsetMask) | (clamped << TccActivationOffsetShift);
        }

        /// <summary>Decodes the TCC Activation Offset from MSR 0x1A2 bits [27:24] (0..15).</summary>
        public static int UnpackTccActivationOffset(ulong value)
            => (int)((value >> TccActivationOffsetShift) & 0xF);

        /// <summary>
        /// Live limit reasons of one IA32_*_PERF_LIMIT_REASONS register: the badge-relevant part of
        /// bits [15:0].
        /// </summary>
        public static PerfLimitReason ParseLimitStatus(ulong reasons)
            => (PerfLimitReason)(ushort)(reasons & LimitStatusMask) & KnownLimitReasons;

        /// <summary>
        /// Latched limit reasons of one IA32_*_PERF_LIMIT_REASONS register: bits [31:16] moved to
        /// the status-bit positions, without the bits hidden by the software <paramref name="baseline"/>.
        /// </summary>
        public static PerfLimitReason ParseLimitLog(ulong reasons, PerfLimitReason baseline = PerfLimitReason.None)
            => (PerfLimitReason)(ushort)((reasons >> 16) & LimitStatusMask) & KnownLimitReasons & ~baseline;

        /// <summary>
        /// Value that clears every log bit of a PERF_LIMIT_REASONS register when written back: the
        /// log bits [31:16] are cleared by writing 0 (Intel SDM vol. 4), while the live status bits
        /// [15:0] and the reserved upper bits are carried over exactly as read.
        /// </summary>
        public static ulong BuildLimitLogClearValue(ulong current) => current & ~LimitLogMask;

        /// <summary>
        /// Combines the raw registers of one telemetry pass into badge state. A null register
        /// (unreadable, unsupported or not read) contributes nothing; the package thermal status
        /// (0x1B1) only has live status bits here, its layout differs from the reason registers.
        /// </summary>
        public static ThrottleLimitState ClassifyThrottleLimits(ulong? coreReasons, ulong? ringReasons,
            ulong? packageThermStatus = null,
            PerfLimitReason coreLogBaseline = PerfLimitReason.None,
            PerfLimitReason ringLogBaseline = PerfLimitReason.None)
        {
            var coreActive = coreReasons.HasValue ? ParseLimitStatus(coreReasons.Value) : PerfLimitReason.None;
            var coreLog = coreReasons.HasValue ? ParseLimitLog(coreReasons.Value, coreLogBaseline) : PerfLimitReason.None;
            var ringActive = ringReasons.HasValue ? ParseLimitStatus(ringReasons.Value) : PerfLimitReason.None;
            var ringLog = ringReasons.HasValue ? ParseLimitLog(ringReasons.Value, ringLogBaseline) : PerfLimitReason.None;
            var package = packageThermStatus ?? 0UL;
            return new ThrottleLimitState(coreActive, coreLog, ringActive, ringLog,
                (package & (1UL << 0)) != 0,      // bit 0: thermal status
                (package & (1UL << 10)) != 0,     // bit 10: power limitation
                (package & (1UL << 12)) != 0);    // bit 12: current limitation
        }

        /// <summary>
        /// One readable list of the named limits in <paramref name="reasons"/>, e.g.
        /// "PL1, VR TDC"; "none" when no bit is set.
        /// </summary>
        public static string DescribeLimitReasons(PerfLimitReason reasons)
        {
            var parts = new List<string>(4);
            if ((reasons & PerfLimitReason.Prochot) != 0) parts.Add("PROCHOT");
            if ((reasons & PerfLimitReason.Thermal) != 0) parts.Add("thermal");
            if ((reasons & PerfLimitReason.Ratl) != 0) parts.Add("RATL");
            if ((reasons & PerfLimitReason.VrTdc) != 0) parts.Add("VR TDC");
            if ((reasons & PerfLimitReason.EdpOther) != 0) parts.Add("EDP/other");
            if ((reasons & PerfLimitReason.Pl1) != 0) parts.Add("PL1");
            if ((reasons & PerfLimitReason.Pl2) != 0) parts.Add("PL2");
            return parts.Count == 0 ? "none" : string.Join(", ", parts);
        }

        /// <summary>
        /// Encodes a millivolt offset into the 11-bit two's complement S11.0.10V representation,
        /// clamped to [-250, +100] mV. 1 LSB = 1000/1024 mV.
        /// </summary>
        public static int EncodeFivrOffsetMv(double offsetMv)
        {
            var clamped = Math.Clamp(double.IsNaN(offsetMv) ? 0.0 : offsetMv, MinFivrOffsetMv, MaxFivrOffsetMv);
            return (int)Math.Round(clamped * FivrVoltLsbToMv);
        }

        /// <summary>Decodes the 11-bit two's complement S11.0.10V representation back to millivolts.</summary>
        public static double DecodeFivrOffsetMv(int encoded)
        {
            var value = encoded & 0x7FF;
            if ((value & 0x400) != 0) value -= 0x800; // sign-extend 11 bits
            return value / FivrVoltLsbToMv;
        }

        /// <summary>Packs a FIVR voltage state into the 32-bit mailbox data word.</summary>
        public static ulong PackFivrVoltage(FivrVoltageState state)
        {
            var offsetInt = EncodeFivrOffsetMv(state.OffsetMv);
            var targetInt = (int)Math.Round((double.IsNaN(state.TargetMv) ? 0.0 : state.TargetMv) * FivrVoltLsbToMv);
            targetInt = Math.Clamp(targetInt, 0, 0xFFF);
            var ratio = Math.Clamp(state.MaxRatio, 0, 0xFF);
            return ((ulong)(uint)(offsetInt & 0x7FF) << 21)
                 | ((ulong)(state.OverrideMode ? 1 : 0) << 20)
                 | ((ulong)(uint)targetInt << 8)
                 | (ulong)(uint)ratio;
        }

        /// <summary>Decodes the 32-bit mailbox data word back into a FIVR voltage state.</summary>
        public static FivrVoltageState UnpackFivrVoltage(ulong data)
        {
            var offsetMv = DecodeFivrOffsetMv((int)((data >> 21) & 0x7FF));
            var overrideMode = ((data >> 20) & 1) == 1;
            var targetMv = ((data >> 8) & 0xFFF) / FivrVoltLsbToMv;
            var maxRatio = (int)(data & 0xFF);
            return new FivrVoltageState(offsetMv, overrideMode, targetMv, maxRatio);
        }

        /// <summary>Packs six 1..6-core turbo multipliers (clamped 8..53) into the low 48 bits of 0x1AD.</summary>
        public static ulong PackTurboRatios(byte[] ratios)
        {
            ulong packed = 0;
            for (var i = 0; i < TurboRatioCount; i++)
            {
                var ratio = i < (ratios?.Length ?? 0) ? ratios[i] : MinTurboRatio;
                packed |= (ulong)Math.Clamp(ratio, MinTurboRatio, MaxTurboRatio) << (i * 8);
            }
            return packed;
        }

        /// <summary>Decodes the low 48 bits of 0x1AD into six per-core multipliers.</summary>
        public static void UnpackTurboRatios(ulong value, byte[] ratios)
        {
            for (var i = 0; i < TurboRatioCount; i++)
                ratios[i] = (byte)((value >> (i * 8)) & 0xFF);
        }

        /// <summary>Packs max/min ring ratio into the low 15 bits of MSR_UNCORE_RATIO_LIMIT (0x620).</summary>
        public static ulong PackUncoreRatio(int maxRingRatio, int minRingRatio)
        {
            var max = (uint)(Math.Clamp(maxRingRatio, MinTurboRatio, MaxTurboRatio) & 0x7F);
            var min = (uint)(Math.Clamp(minRingRatio, MinTurboRatio, MaxTurboRatio) & 0x7F);
            return max | ((ulong)min << 8);
        }

        /// <summary>Decodes max/min ring ratio from MSR_UNCORE_RATIO_LIMIT (0x620).</summary>
        public static void UnpackUncoreRatio(ulong value, out int maxRingRatio, out int minRingRatio)
        {
            maxRingRatio = (int)(value & 0x7F);
            minRingRatio = (int)((value >> 8) & 0x7F);
        }

        /// <summary>Packs PL1/PL2/Tau and enable bits into MSR_PKG_POWER_LIMIT (0x610), lock bit clear.</summary>
        public static ulong PackPackagePowerLimits(PackagePowerLimitState state, double powerUnitW, double timeUnitS)
        {
            var pl1 = ScalePower(state.Pl1W, MinPl1W, MaxPl1W, powerUnitW, 0x7FFF);
            var pl2 = ScalePower(state.Pl2W, MinPl2W, MaxPl2W, powerUnitW, 0x7FFF);
            var tau = EncodeTau(Math.Clamp(state.TauSec, MinTauSec, MaxTauSec), timeUnitS);
            var packed = pl1
                       | ((ulong)tau << 17)
                       | (pl2 << 32)
                       | (state.Pl1Enabled ? (1UL << 15) : 0)
                       | (state.Pl2Enabled ? (1UL << 47) : 0);
            return packed & ~(1UL << 63); // never set the lock bit
        }

        /// <summary>Decodes PL1/PL2/Tau and enable bits from MSR_PKG_POWER_LIMIT (0x610).</summary>
        public static PackagePowerLimitState UnpackPackagePowerLimits(ulong value, double powerUnitW, double timeUnitS)
        {
            var pl1W = (value & 0x7FFF) * powerUnitW;
            var pl2W = ((value >> 32) & 0x7FFF) * powerUnitW;
            var tauSeconds = DecodeTau((value >> 17) & 0x7F, timeUnitS);
            var pl1Enabled = ((value >> 15) & 1) == 1;
            var pl2Enabled = ((value >> 47) & 1) == 1;
            var tauSec = double.IsNaN(tauSeconds) || double.IsInfinity(tauSeconds)
                ? 0
                : (int)Math.Round(tauSeconds, MidpointRounding.AwayFromZero);
            return new PackagePowerLimitState(pl1W, pl2W, pl1Enabled, pl2Enabled, tauSec);
        }

        /// <summary>
        /// Encodes the turbo time window (Tau) into the 7-bit field of MSR_PKG_POWER_LIMIT
        /// bits 23:17 using the Intel representation 2^Y x (1 + Z/4): Y is the unsigned 5-bit
        /// exponent (bits 21:17) and Z the 2-bit mantissa (bits 23:22). The value is the closest
        /// representable window to <paramref name="tauSeconds"/>; a request beyond the largest
        /// encodable window saturates at Y = 31 / Z = 3 (0x7F) instead of aliasing.
        /// Example: 28 s with a 1/1024 s time unit is 1.75 x 2^14 units, i.e. Y = 14, Z = 3,
        /// raw 0x6E - not the 0x7F a linear seconds / time-unit scaling would produce.
        /// </summary>
        public static ulong EncodeTau(double tauSeconds, double timeUnitS)
        {
            if (!(timeUnitS > 0) || double.IsNaN(timeUnitS) || double.IsInfinity(timeUnitS)) return 0;
            if (!(tauSeconds > 0) || double.IsNaN(tauSeconds) || double.IsInfinity(tauSeconds)) return 0;

            // Everything is expressed in whole RAPL time units; the unit itself is not stored.
            var units = tauSeconds / timeUnitS;
            if (double.IsInfinity(units)) return 0x7F;

            // Exponent: the largest Y whose 2^Y does not exceed the requested window.
            var y = 0;
            while (y < 31 && Math.Pow(2, y + 1) <= units) y++;
            var octave = Math.Pow(2, y);

            // Mantissa: quarter steps 1.00 / 1.25 / 1.50 / 1.75 of the octave.
            var z = Math.Clamp((int)Math.Round((units / octave - 1.0) * 4.0, MidpointRounding.AwayFromZero), 0, 3);
            var below = (1.0 + z / 4.0) * octave;
            // Between 1.75 x 2^Y and 2^(Y+1) the next octave's 1.0 (Z = 0) can be the closer value.
            if (y < 31 && Math.Abs(units - 2.0 * octave) < Math.Abs(units - below))
                return (ulong)(y + 1);

            // (uint) first: the codebase convention that keeps CS0675 away from sign-extended operands.
            return (ulong)(uint)y | ((ulong)(uint)z << 5);
        }

        /// <summary>
        /// Decodes the 7-bit Tau field (MSR_PKG_POWER_LIMIT bits 23:17) back to seconds:
        /// (1 + Z / 4) x 2^Y x time unit, with Y = bits 21:17 and Z = bits 23:22.
        /// </summary>
        public static double DecodeTau(ulong raw, double timeUnitS)
        {
            var y = (int)(raw & 0x1F);
            var z = (int)((raw >> 5) & 0x3);
            return (1.0 + z / 4.0) * Math.Pow(2, y) * timeUnitS;
        }

        private static ulong ScalePower(double watts, double minW, double maxW, double powerUnitW, ulong mask)
        {
            if (!(powerUnitW > 0) || double.IsNaN(powerUnitW)) return 0;
            var clamped = Math.Clamp(double.IsNaN(watts) ? minW : watts, minW, maxW);
            var raw = Math.Round(clamped / powerUnitW);
            if (raw <= 0) return 0;
            // Saturate to the field width instead of wrapping so an absurd unit never aliases.
            return raw >= (double)mask ? mask : (ulong)raw;
        }

        // ---- Derived telemetry (pure, fully unit-tested) -------------------------------------
        // Every helper returns NaN for a missing input, which the SENSORS table shows as "--".

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        /// <summary>
        /// How many °C the hottest CPU core is still away from thermal throttling: the effective
        /// TCC activation temperature (TjMax minus the TCC activation offset) minus the hottest
        /// core temperature. Never negative; NaN when any input is unknown.
        /// </summary>
        public static double ComputeTjMaxDistance(double tjMaxRawC, double tccActivationOffsetC, double coreMaxC)
        {
            if (!IsFinite(tjMaxRawC) || !IsFinite(tccActivationOffsetC) || !IsFinite(coreMaxC))
                return double.NaN;
            var effectiveTjMax = tjMaxRawC - tccActivationOffsetC;
            return effectiveTjMax <= coreMaxC ? 0.0 : effectiveTjMax - coreMaxC;
        }

        /// <summary>
        /// Power the package draws outside the IA cores (ring / uncore, graphics, memory
        /// controller and the other blocks RAPL's PP0 domain does not cover): package power minus
        /// IA-cores power. Clamped at zero, because two separately sampled counters can make the
        /// difference flicker slightly negative on an idle package. NaN when either input is
        /// unavailable.
        /// </summary>
        public static double ComputeUncorePower(double packagePowerW, double iaCoresPowerW)
        {
            if (!IsFinite(packagePowerW) || !IsFinite(iaCoresPowerW)) return double.NaN;
            return Math.Max(0.0, packagePowerW - iaCoresPowerW);
        }

        /// <summary>
        /// Effective core clock in MHz from one IA32_APERF / IA32_MPERF sample interval. Both
        /// counters advance only in C0: MPERF at the constant TSC rate, APERF at the real core
        /// clock, so deltaA / deltaM is the average frequency ratio of the interval. On this
        /// platform (Aurora R7 / Coffee Lake, 100 MHz bus clock) the TSC rate is the max non-turbo
        /// ratio times 100 MHz. NaN when the ratio is unknown or the reference counter did not
        /// move (an idle or sleeping core has no measurable interval).
        /// </summary>
        public static double ComputeEffectiveClockMhz(int maxNonTurboRatio, ulong deltaAperf, ulong deltaMperf)
        {
            if (maxNonTurboRatio <= 0 || deltaMperf == 0) return double.NaN;
            return maxNonTurboRatio * 100.0 * deltaAperf / deltaMperf;
        }

        // ---- Initialization / teardown -----------------------------------------------------

        /// <summary>
        /// Ensures the transport has been probed and, once it is ready, caches the RAPL units,
        /// TjMax and hardware-lock bits. Never throws; the transport's own one-time probe logs the
        /// single backend availability line.
        /// Caller holds <see cref="_gate"/>.
        /// </summary>
        private bool EnsureLoadedLocked()
        {
            // HARD GATE: If disabled, never probe or load anything. All MSR access is blocked.
            if (!_enabled) return false;

            bool ready;
            try
            {
                ready = _transport.IsReady;
            }
            catch (Exception ex)
            {
                _log?.Warn($"PawnIO OC backend probe failed: {ex.Message}");
                ready = false;
            }

            // The transport's own one-time probe already logs the single "PawnIO OC backend
            // ready/unavailable" startup line; repeating it here would duplicate it.

            if (ready && !_unitsLoaded)
            {
                _unitsLoaded = true;
                ReadUnitsAndLocks();
            }

            return ready;
        }

        private void ReadUnitsAndLocks()
        {
            if (TryReadMsrLocked(Msr.RapPowerUnit, out var rap))
            {
                _rapPowerUnitW = Math.Pow(0.5, (int)(rap & 0xF));
                _rapEnergyUnitJ = Math.Pow(0.5, (int)((rap >> 8) & 0x1F));
                _rapTimeUnitS = Math.Pow(0.5, (int)((rap >> 16) & 0xF));
            }

            if (TryReadMsrLocked(Msr.TemperatureTarget, out var target))
            {
                _tjMaxC = (target >> 16) & 0xFF;
                // Bits 27:24 are the TCC Activation Offset on Coffee Lake. It only lowers the
                // throttle point; the core/package temperatures themselves keep using the raw
                // TjMax above, exactly as before.
                _tccActivationOffsetC = (target >> 24) & 0xF;
            }

            if (TryReadMsrLocked(Msr.PlatformInfo, out var platform))
                _maxNonTurboRatio = (int)((platform >> 8) & 0xFF);

            // MSR_FLEX_RATIO (0x194) is not on the official IntelMSR.bin read allow-list. When the
            // read is rejected the lock state is UNKNOWN; it must never be reported as unlocked.
            _isOverclockingLockKnown = TryReadMsrLocked(Msr.FlexRatio, out var flex);
            if (_isOverclockingLockKnown)
                _isOverclockingLocked = ((flex >> 20) & 1) == 1;

            if (TryReadMsrLocked(Msr.PkgPowerLimit, out var pkg))
                _isPowerLimitLocked = ((pkg >> 63) & 1) == 1;
        }

        // ---- Internal raw I/O (caller holds _gate) ----------------------------------------

        private bool TryReadMsrLocked(uint index, out ulong value)
            => _transport.TryReadMsr(index, out value);

        /// <summary>
        /// Per-core MSR read: the calling thread is pinned to <paramref name="coreIndex"/> for the
        /// duration of the read and its affinity restored afterwards, so a core-scoped register
        /// (DTS, APERF/MPERF) is really sampled on that core. Caller holds <see cref="_gate"/>.
        /// </summary>
        private bool TryReadMsrOnCoreLocked(int coreIndex, uint index, out ulong value)
        {
            value = 0;
            if (coreIndex < 0 || coreIndex >= PhysicalCoreCount) return false;
            if (!ThreadAffinity.TryPin(coreIndex, out var previous)) return false;
            try
            {
                return TryReadMsrLocked(index, out value);
            }
            finally
            {
                ThreadAffinity.Restore(previous);
            }
        }

        private bool TryWriteMsrLocked(uint index, ulong value)
            => _transport.TryWriteMsr(index, value);

        /// <summary>
        /// Intel OC Mailbox (MSR 0x150) transaction: writes (busy | param2 | domain | cmd | data),
        /// polls until the busy bit clears, and verifies the completion byte reads zero. A refused
        /// command is logged with the completion code the CPU returned in bits 39:32.
        /// </summary>
        private bool OcMailboxLocked(uint cmd, uint domain, ulong data, uint param2, out ulong result)
        {
            result = 0;
            var request = OcMailboxBusyBit | ((ulong)param2 << 48) | ((ulong)domain << 40) |
                          ((ulong)cmd << 32) | data;
            if (!TryWriteMsrLocked(Msr.OcMailbox, request)) return false;

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < OcMailboxTimeoutMs)
            {
                if (!TryReadMsrLocked(Msr.OcMailbox, out var raw)) return false;
                if ((raw & OcMailboxBusyBit) == 0)
                {
                    result = raw;
                    var completion = (uint)((raw >> 32) & 0xFF);
                    if (completion == 0) return true;
                    LogMailboxRejection(cmd, domain, completion, timedOut: false);
                    return false;
                }
                Thread.Sleep(1);
            }
            LogMailboxRejection(cmd, domain, 0, timedOut: true);
            return false;
        }

        /// <summary>
        /// Logs a refused OC Mailbox command once per distinct (command, domain, code) inside the
        /// repeat window, so a retried rejection cannot flood the log.
        /// </summary>
        private void LogMailboxRejection(uint cmd, uint domain, uint completion, bool timedOut)
        {
            if (_log == null) return;
            // Timeouts share one throttle key (-1) that no real completion byte can produce.
            if (!_mailboxErrorThrottle.ShouldLog((int)cmd, domain, timedOut ? -1 : (int)completion,
                    Stopwatch.GetTimestamp())) return;
            if (timedOut)
                _log.Warn($"PawnIO OC Mailbox: command 0x{cmd:X2} (domain 0x{domain:X2}) timed out - " +
                          $"the busy bit never cleared within {OcMailboxTimeoutMs} ms.");
            else
                _log.Warn($"PawnIO OC Mailbox: command 0x{cmd:X2} (domain 0x{domain:X2}) was rejected by the CPU - " +
                          $"error code 0x{completion:X2} in bits [39:32].");
        }

        /// <summary>
        /// Writes one FIVR domain's offset / mode / target while keeping its live MaxRatio. The
        /// cmd 0x11 data word replaces the whole 32-bit field, including the max OC ratio in bits
        /// 7:0, so the current word is read back first (cmd 0x10) and only the voltage fields
        /// change. If that read-back is refused the caller's own <see cref="FivrVoltageState.MaxRatio"/>
        /// is used, and a write that would zero the ratio (no read-back, no explicit ratio) is refused.
        /// </summary>
        private bool WriteFivrVoltageLocked(FivrDomain domain, FivrVoltageState requested, out FivrVoltageState applied)
        {
            applied = requested;
            var maxRatio = requested.MaxRatio;
            if (OcMailboxLocked(FivrCmdRead, (uint)domain, 0, 0, out var current))
            {
                maxRatio = (int)(current & 0xFF);
            }
            else if (maxRatio <= 0)
            {
                _log?.Warn($"PawnIO OC: FIVR {domain} voltage write refused - the current domain state " +
                           "(cmd 0x10) could not be read, so the MaxRatio field could not be preserved.");
                return false;
            }

            applied = new FivrVoltageState(requested.OffsetMv, requested.OverrideMode, requested.TargetMv, maxRatio);
            return OcMailboxLocked(FivrCmdWrite, (uint)domain, PackFivrVoltage(applied), 0, out _);
        }

        /// <summary>
        /// Writes the AVX2 ratio offset (0..31) into data bits [9:5] of the cmd 0x1B word and
        /// leaves every other bit exactly as the CPU holds it (read-modify-write, the same safety
        /// pattern as <see cref="WriteFivrVoltageLocked"/>). Bits [4:0] of the same word are the
        /// AVX-512 (AVX3) ratio offset; they are never written non-zero here, only kept as read.
        /// The former code stored the AVX2 value in [3:0], i.e. in that AVX-512 field, which is why
        /// the i7-8700K rejected every non-zero offset with completion code 0x09 while 0 passed.
        /// When the current word cannot be read (cmd 0x1A refused or timed out) the write proceeds
        /// from a cleared word instead of being abandoned: [4:0] and the reserved bits are then 0,
        /// which is the only value this CPU accepts there anyway, and which the old code already
        /// wrote successfully for offset 0. The CPU still validates the write, so a refused one is
        /// reported as false like any other. Caller holds <see cref="_gate"/>.
        /// </summary>
        private bool WriteAvx2NegativeOffsetLocked(int offset)
        {
            var current = 0UL;
            if (OcMailboxLocked(FivrCmdReadAvx2, 0, 0, 0, out var readBack))
            {
                current = readBack & 0xFFFFFFFF;
            }
            else
            {
                _log?.Warn("PawnIO OC: AVX2 offset write could not read the current mailbox word " +
                           "(cmd 0x1A) - writing from a cleared word, so the AVX-512 bits [4:0] stay 0.");
            }

            var clamped = Math.Clamp(offset, MinAvx2Offset, MaxAvx2Offset);
            var data = (current & ~Avx2OffsetMask) | ((ulong)clamped << Avx2OffsetShift);
            return OcMailboxLocked(FivrCmdWriteAvx2, 0, data, 0, out _);
        }

        private void SnapshotFivr(FivrDomain domain, FivrVoltageState state)
        {
            switch (domain)
            {
                case FivrDomain.IaCore: _fivrIaCore = state; break;
                case FivrDomain.Gt: _fivrGt = state; break;
                case FivrDomain.Ring: _fivrRing = state; break;
            }
            _snapshotActive = true;
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume) return;
            if (!_enabled) return;  // prevent resume re-apply while OFF
            if (!_autoReapplyOnResume || !_snapshotActive) return;
            _ = ReapplyAfterResumeAsync();
        }

        private async Task ReapplyAfterResumeAsync()
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!_enabled) return;  // prevent re-apply while OFF
                    if (!_autoReapplyOnResume || !_snapshotActive || !_transport.IsReady) return;
                    ReapplySnapshotLocked();
                    _log?.Info("PawnIO OC snapshot re-applied after system resume.");
                }
            }
            catch (Exception ex)
            {
                _log?.Warn($"PawnIO OC re-apply after resume failed: {ex.Message}");
            }
        }

        private void ReapplySnapshotLocked()
        {
            // Same MaxRatio-preserving path as the interactive write: the live ratio is re-read
            // on resume, so the snapshot only carries the offset / mode / target it applied.
            if (_fivrIaCore.HasValue) WriteFivrVoltageLocked(FivrDomain.IaCore, _fivrIaCore.Value, out _);
            if (_fivrRing.HasValue) WriteFivrVoltageLocked(FivrDomain.Ring, _fivrRing.Value, out _);
            if (_fivrGt.HasValue) WriteFivrVoltageLocked(FivrDomain.Gt, _fivrGt.Value, out _);

            if (_turboRatios != null && TryReadMsrLocked(Msr.TurboRatioLimit, out var turbo))
                TryWriteMsrLocked(Msr.TurboRatioLimit, (turbo & ~0xFFFFFFFFFFFFUL) | PackTurboRatios(_turboRatios));

            if (_hasUncore && TryReadMsrLocked(Msr.UncoreRatioLimit, out var uncore))
                TryWriteMsrLocked(Msr.UncoreRatioLimit, (uncore & ~0x7FFFUL) | PackUncoreRatio(_uncoreMax, _uncoreMin));

            if (_powerLimits.HasValue && TryReadMsrLocked(Msr.PkgPowerLimit, out var pkg))
            {
                var packed = PackPackagePowerLimits(_powerLimits.Value, _rapPowerUnitW, _rapTimeUnitS);
                var value = (pkg & ~PkgPowerWritableMask) | (packed & PkgPowerWritableMask);
                TryWriteMsrLocked(Msr.PkgPowerLimit, value & ~(1UL << 63));
            }

            if (_iccmaxA.HasValue)
                OcMailboxLocked(FivrCmdWriteIccMax, (uint)FivrDomain.IaCore,
                    (ulong)Math.Clamp((int)Math.Round(_iccmaxA.Value / IccMaxStepA), 0, (int)IccMaxMask), 0, out _);

            if (_epp >= 0 && TryReadMsrLocked(Msr.HwpRequest, out var hwp))
                TryWriteMsrLocked(Msr.HwpRequest, (hwp & ~(0xFFUL << 16)) | ((ulong)_epp << 16));

            if (_bdProchot.HasValue && TryReadMsrLocked(Msr.PowerCtl, out var ctl))
                TryWriteMsrLocked(Msr.PowerCtl, _bdProchot.Value ? (ctl | 1UL) : (ctl & ~1UL));

            // Same read-modify-write path as the interactive write: AVX2 goes to bits [9:5].
            if (_avx2Offset >= 0)
                WriteAvx2NegativeOffsetLocked(_avx2Offset);

            // Same read-modify-write path as the interactive write: only bits [27:24] of 0x1A2 change.
            if (_tccActivationOffset >= 0)
                WriteTccActivationOffsetLocked(_tccActivationOffset, out _);
        }

        /// <summary>Headless test hook: re-applies the active snapshot exactly like a power resume.</summary>
        internal void ReapplySnapshotForTests()
        {
            lock (_gate)
            {
                if (!_transport.IsReady || !_snapshotActive) return;
                ReapplySnapshotLocked();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_powerHandlerAttached)
                {
                    try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
                    catch { /* best-effort cleanup */ }
                    _powerHandlerAttached = false;
                }

                try { _transport.Dispose(); }
                catch { /* best-effort cleanup */ }

                _unitsLoaded = false;
                _isOverclockingLockKnown = false;
            }
        }
    }
}
