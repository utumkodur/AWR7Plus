using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    public interface ILogService : IDisposable
    {
        ObservableCollection<LogEntry> Entries { get; }
        /// <summary>Explicit user action - the only messages shown in the MISC console.</summary>
        void User(string message);
        void Info(string message);
        void Hardware(string message);
        void Debug(string message);
        void Warn(string message);
        void Error(string message);
        void ClearConsole();
        void ClearLogs();
        /// <summary>Flushes buffered diagnostics to disk. Called on exit and on fatal errors.</summary>
        void Flush();
    }

    /// <summary>
    /// The only class allowed to talk to the firmware WMI interface. Everything else talks to this
    /// interface, so hardware calls can be mocked in tests.
    /// </summary>
    public interface IWmiHardwareService : IDisposable
    {
        bool IsAvailable { get; }
        /// <summary>
        /// True only when the host matches the supported Alienware Aurora R7 signature
        /// (DELL SHADOWCAT / baseboard product 0VDT73). When false, every hardware write
        /// (PWM, mode switch, LED colour/brightness) is a no-op so a sibling Alienware
        /// board can only be probed read-only.
        /// </summary>
        bool IsHardwareSupported { get; }
        /// <summary>Detected Win32_ComputerSystem.Model, or empty when unavailable.</summary>
        string SystemModel { get; }
        /// <summary>Detected Win32_BaseBoard.Product, or empty when unavailable.</summary>
        string BaseBoardProduct { get; }
        string InstanceName { get; }
        string LastError { get; }
        void Initialize();
        uint GetTopology();
        uint GetTemperature(SensorId id);
        uint GetFanRpm(FanId id);
        uint GetFanPwm(FanId id);
        void SetFanPwm(FanId id, int percent);
        void SetFanMode(bool manual);
        void SafeEnterManualMode(IReadOnlyList<FanConfig> fans, Func<FanConfig, int> initialPwmSelector);
        void RestoreBiosAuto(IReadOnlyList<FanId> fans);
        void SetLedColor(LedZone zone, byte r, byte g, byte b, bool persist);
        void SetBrightness(byte step);
        IReadOnlyList<MemoryModuleInfo> GetMemoryModules();
        string GetBiosVersion();
    }

    /// <summary>
    /// Optional extension implemented only by WmiHardwareService. Kept out of
    /// IWmiHardwareService so the existing mockable hardware contract stays unchanged.
    /// </summary>
    public interface IPumpStatusReader
    {
        uint GetPumpStatus();
        bool IsPumpRunning();
    }

    /// <summary>
    /// Optional resume notification for services that must re-arm hardware state after _WAK.
    /// Kept separate from IWmiHardwareService so existing mock hardware needs no new members.
    /// </summary>
    public interface ISessionResumedSource
    {
        event EventHandler SessionResumed;
    }

    public interface IProfileStore
    {
        string ModuleDirectory { get; }
        IReadOnlyList<string> List();
        /// <summary>Case-insensitive check against the real profile directory.</summary>
        bool Exists(string name);
        T Load<T>(string name) where T : class;
        void Save<T>(string name, T profile) where T : class;
        void Delete(string name);
    }

    public interface ISensorService : IDisposable
    {
        ObservableCollection<SensorRow> Rows { get; }
        bool Frozen { get; set; }
        DateTime LastRefresh { get; }
        string FanGroupToolTip { get; }
        /// <summary>True when all hardware probes have completed successfully and the view is ready for display.</summary>
        bool IsViewReady { get; set; }
        /// <summary>Static SMBIOS memory summary, queried once at startup and cached.</summary>
        string MemorySummaryText { get; }
        void Refresh(bool force = false);
        void ResetStatistics();
        void RefreshFanNames();
        void WriteReport();
    }

    /// <summary>
    /// Driverless physical-drive temperature reader using the in-box Windows Storage IOCTL API.
    /// This is deliberately separate from IWmiHardwareService: firmware WMI remains the only
    /// AWCC caller and storage IOCTLs never block the fan-control WMI gate.
    /// </summary>
    public interface IStorageTemperatureService : IDisposable
    {
        /// <summary>Opens/caches physical drives once and returns readings only for devices that
        /// answered StorageDeviceTemperatureProperty with a valid sample.</summary>
        IReadOnlyList<StorageTemperatureReading> Initialize();
        /// <summary>Latest published snapshot without issuing any new IOCTL. Safe for the fan loop.</summary>
        IReadOnlyList<StorageTemperatureReading> CachedReadings { get; }
        /// <summary>Reads cached handles only. Unsupported or removed drives are skipped silently.</summary>
        IReadOnlyList<StorageTemperatureReading> Read();
        /// <summary>Friendly model names for every detected physical drive, including drives that
        /// do not expose temperature, for the MISC hardware inventory.</summary>
        IReadOnlyList<string> DetectedDrives { get; }
    }

    /// <summary>
    /// Every schtasks.exe spawn is asynchronous: the UI thread must never block on a
    /// process start while a fan curve keeps polling in the background.
    /// </summary>
    public interface IAutostartService
    {
        bool IsEnabled { get; }
        string Details { get; }
        /// <summary>Re-reads Task Scheduler and the Run key so external changes are visible.</summary>
        Task RefreshAsync();
        Task EnableAsync();
        Task DisableAsync();
    }

    /// <summary>
    /// Real GPU silicon core temperature through the graphics vendor's own user-mode driver API
    /// (NVIDIA NVAPI or AMD ADL). Loaded dynamically; no NuGet package, no kernel driver.
    /// </summary>
    public interface IGpuTemperatureService : IDisposable
    {
        /// <summary>True once a vendor API answered with at least one valid core reading.</summary>
        bool IsAvailable { get; }
        /// <summary>Human-readable adapter/source label for logs and the SENSORS table.</summary>
        string AdapterDescription { get; }
        /// <summary>Latest GPU core temperature in °C, or double.NaN when unsupported.</summary>
        double ReadCoreTemperatureC();
    }

    /// <summary>
    /// Optional PawnIO kernel-driver bridge for the experimental TUNING module (local-only).
    /// Loads the official PawnIOLib.dll and signed IntelMSR.bin dynamically; every operation
    /// degrades to false/NaN when the driver, library or module is absent, so AWR7+ remains a
    /// 100% driverless utility on machines without PawnIO installed.
    /// </summary>
    public interface IPawnIoOcService : IDisposable
    {
        /// <summary>True once PawnIOLib.dll was found and the PawnIO device opened.</summary>
        bool IsDriverInstalled { get; }
        /// <summary>True once the IntelMSR.bin module was loaded.</summary>
        bool IsModuleLoaded { get; }
        /// <summary>True only when both the driver and module are ready for MSR access.</summary>
        bool IsReady { get; }
        /// <summary>Human-readable one-line state of the backend, for logs and diagnostics.</summary>
        string StatusMessage { get; }
        /// <summary>True when the overclocking lock is set (MSR_FLEX_RATIO bit 20 / NVRAM 0x5D6).</summary>
        bool IsOverclockingLocked { get; }
        /// <summary>
        /// False when the overclocking lock could not be verified. MSR_FLEX_RATIO (0x194) is not
        /// on the read allow-list of the official signed IntelMSR.bin module, so an unreadable
        /// lock is reported as unknown rather than as a misleading "unlocked".
        /// </summary>
        bool IsOverclockingLockKnown { get; }
        /// <summary>
        /// True when the backend can read and write MSR_IA32_HWP_REQUEST (0x774). The official
        /// signed IntelMSR.bin module rejects it (STATUS_ACCESS_DENIED), so this is false there.
        /// </summary>
        bool SupportsSpeedShiftEpp { get; }
        /// <summary>True when the overclocking control backend is enabled. False by default.</summary>
        bool IsEnabled { get; set; }
        /// <summary>True when the backend's kernel driver (PawnIO.sys) is present and loadable, without probing or loading any modules.</summary>
        bool IsDriverPresent { get; }
        /// <summary>Enables or disables the overclocking control backend. When disabled, all MSR operations return false/NaN.</summary>
        void SetEnabled(bool enabled);
        /// <summary>
        /// True when the backend can read and write MSR_POWER_CTL (0x1FC). The official signed
        /// IntelMSR.bin module rejects it (STATUS_ACCESS_DENIED), so this is false there.
        /// </summary>
        bool SupportsBdProchot { get; }
        /// <summary>True when the package power-limit lock is set (MSR_PKG_POWER_LIMIT bit 63).</summary>
        bool IsPowerLimitLocked { get; }
        /// <summary>Max non-turbo ratio from MSR_PLATFORM_INFO, or 0 when unavailable.</summary>
        int MaxNonTurboRatio { get; }
        /// <summary>When enabled, re-applies the active OC snapshot 1.5 s after S3/S4 resume.</summary>
        bool AutoReapplyOnResume { get; set; }

        /// <summary>RAPL power unit in watts (1 / 2^PU), or NaN when unavailable.</summary>
        double RapPowerUnitW { get; }
        /// <summary>RAPL energy unit in joules (1 / 2^ESU), or NaN when unavailable.</summary>
        double RapEnergyUnitJ { get; }
        /// <summary>RAPL time unit in seconds (1 / 2^TU), or NaN when unavailable.</summary>
        double RapTimeUnitS { get; }
        /// <summary>TjMax (TCC activation temperature) in °C, or NaN when unavailable.</summary>
        double TjMaxC { get; }
        /// <summary>
        /// TCC Activation Offset in °C (MSR 0x1A2 bits 27:24): the processor throttles this far
        /// below TjMax. NaN while PawnIO is unavailable or the register could not be read.
        /// </summary>
        double TccActivationOffsetC { get; }
        /// <summary>
        /// True while the TCC Activation Offset control can be used: the backend is ready,
        /// MSR_IA32_TEMPERATURE_TARGET (0x1A2) is readable and no write to it has been refused.
        /// False while PawnIO is unavailable, the module does not expose the register, the module
        /// refused the write (read-only allow-list, IntelMSR.bin before 0.2.12) or the CPU did not
        /// keep a written value (firmware lock).
        /// </summary>
        bool SupportsTccActivationOffset { get; }
        /// <summary>
        /// True when the loaded module can read MSR_RING_PERF_LIMIT_REASONS (0x6B1). Decided by the
        /// same one-time silent probe as <see cref="SupportsSpeedShiftEpp"/>; false when the module
        /// was built before that register joined its allow-list, in which case ring limit reasons
        /// are simply not reported.
        /// </summary>
        bool SupportsRingPerfLimitReasons { get; }

        /// <summary>
        /// Live CPU package die temperature in °C (DTS: MSR_IA32_PACKAGE_THERM_STATUS minus
        /// TjMax). Returns false when PawnIO is unavailable or the read was rejected.
        /// </summary>
        bool TryReadPackageDieTemperature(out int temperatureC);

        /// <summary>
        /// Live temperature of the hottest physical core in °C (per-core DTS, each read with the
        /// thread pinned to that core). Returns false when PawnIO is unavailable, TjMax is
        /// unknown or no core answered.
        /// </summary>
        bool TryReadCoreMaxTemperature(out int temperatureC);

        /// <summary>Installs the official PawnIO package via winget, then re-probes.</summary>
        Task InstallDriverViaWingetAsync();

        /// <summary>Raw MSR read on the current thread; false when unavailable or rejected.</summary>
        bool TryReadMsr(uint index, out ulong value);
        /// <summary>Raw MSR write; false when unavailable or rejected.</summary>
        bool TryWriteMsr(uint index, ulong value);
        /// <summary>MSR read pinned to one physical core (per-core DTS temperatures).</summary>
        bool TryReadMsrOnCore(int coreIndex, uint index, out ulong value);
        /// <summary>
        /// IA32_MPERF (0xE7) and IA32_APERF (0xE8) of one physical core, read with the thread
        /// pinned to it. False when PawnIO is unavailable or either register was rejected.
        /// </summary>
        bool TryReadCoreMperfAperf(int coreIndex, out ulong mperf, out ulong aperf);
        /// <summary>
        /// Live and latched throttle-limit reasons behind the THERMAL / PL1-PL2 / EDP-CUR badges.
        /// Returns false with a neutral state when PawnIO is unavailable.
        /// </summary>
        bool TryReadThrottleLimits(out ThrottleLimitState state);
        /// <summary>
        /// Clears the latched limit logs (0x64F / 0x6B1 bits [31:16]); when the module refuses the
        /// write, the latched bits are hidden by a software baseline instead. Never throws.
        /// </summary>
        ThrottleLogClearResult ClearThrottleLogs();

        /// <summary>Reads the TCC Activation Offset (0..15 °C) from MSR 0x1A2 bits [27:24].</summary>
        bool ReadTccActivationOffset(out int offsetC);
        /// <summary>
        /// Read-modify-write of MSR 0x1A2 that sets bits [27:24] to the clamped offset and leaves
        /// every other bit as read; the value joins the power-resume re-apply snapshot.
        /// </summary>
        bool WriteTccActivationOffset(int offsetC);

        bool ReadFivrVoltage(FivrDomain domain, out FivrVoltageState state);
        bool WriteFivrVoltage(FivrDomain domain, FivrVoltageState state);
        bool ReadTurboRatioLimits(byte[] ratios);
        bool WriteTurboRatioLimits(byte[] ratios);
        bool ReadUncoreRatio(out int maxRingRatio, out int minRingRatio);
        bool WriteUncoreRatio(int maxRingRatio, int minRingRatio);
        bool ReadPackagePowerLimits(out PackagePowerLimitState state);
        bool WritePackagePowerLimits(PackagePowerLimitState state);
        bool ReadIccMax(out double amps);
        bool WriteIccMax(double amps);
        bool ReadSpeedShiftEpp(out int epp);
        bool WriteSpeedShiftEpp(int epp);
        bool ReadBdProchot(out bool enabled);
        bool WriteBdProchot(bool enabled);
        bool ReadAvx2NegativeOffset(out int offset);
        bool WriteAvx2NegativeOffset(int offset);
        /// <summary>Clears the active OC snapshot so power-resume re-apply becomes a no-op.</summary>
        void ClearOcSnapshot();
    }

    /// <summary>
    /// Driver-agnostic Model-Specific Register transport. <see cref="PawnIoOcService"/>'s OC
    /// mailbox logic, telemetry math and the TUNING UI only talk to this interface, so the
    /// underlying kernel backend (currently PawnIO.sys + signed IntelMSR.bin) can be replaced
    /// without touching any higher layer.
    /// </summary>
    public interface IMsrTransport : IDisposable
    {
        /// <summary>True once the backend driver/library was found.</summary>
        bool IsDriverInstalled { get; }
        /// <summary>True when the backend's kernel driver (PawnIO.sys) is present and loadable, without probing or loading any modules.</summary>
        bool IsDriverPresent { get; }
        /// <summary>True once the backend's MSR module was loaded.</summary>
        bool IsModuleLoaded { get; }
        /// <summary>True only when the backend can service MSR reads and writes.</summary>
        bool IsReady { get; }
        /// <summary>Short human-readable backend label, for diagnostics and logs.</summary>
        string BackendName { get; }
        /// <summary>Human-readable one-line state of the backend.</summary>
        string StatusMessage { get; }
        /// <summary>
        /// True when the backend can service MSR_IA32_HWP_REQUEST (0x774). The default transport
        /// decides this with one silent read probe after its module loads: the official signed
        /// IntelMSR.bin module does not allow this register, so it reports false there.
        /// </summary>
        bool SupportsSpeedShiftEpp { get; }
        /// <summary>True when the backend can service MSR_POWER_CTL (0x1FC); see above.</summary>
        bool SupportsBdProchot { get; }
        /// <summary>
        /// True when the backend can read MSR_RING_PERF_LIMIT_REASONS (0x6B1); decided by the same
        /// one-time silent read probe. IntelMSR.bin releases before 0.2.12 do not allow it.
        /// </summary>
        bool SupportsRingPerfLimitReasons { get; }
        /// <summary>Reads one MSR; false when unavailable or rejected.</summary>
        bool TryReadMsr(uint register, out ulong value);
        /// <summary>Writes one MSR; false when unavailable or rejected.</summary>
        bool TryWriteMsr(uint register, ulong value);
        /// <summary>Installs the backend driver (when supported), then re-probes.</summary>
        Task<bool> InstallDriverAsync();
        /// <summary>Closes native handles and resets state; safe to call multiple times.</summary>
        void Unload();
    }
}
