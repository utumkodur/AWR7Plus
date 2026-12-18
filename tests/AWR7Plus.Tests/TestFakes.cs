using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Shared headless fakes. No WMI session, timer, thread, drive or real log file is created.
    /// </summary>
    internal sealed class FakeHardware : IWmiHardwareService, IPumpStatusReader, ISessionResumedSource
    {
        /// <summary>
        /// Test hook for K-22b: raises the engine's SessionResumed exactly like the real hardware
        /// service does after S3/S4 (_WAK).
        /// </summary>
        public event EventHandler SessionResumed;
        public void RaiseSessionResumed() => SessionResumed?.Invoke(this, EventArgs.Empty);

        public int Cpu = -1, Gpu = -1, Chassis = -1;
        /// <summary>Tachometer value returned by GetFanRpm; tests change it to simulate a
        /// physical speed change while the window is hidden.</summary>
        public int Rpm = 1200;
        public int CpuReads, GpuReads, ChassisReads;
        /// <summary>Fan WMI reads, so diagnostics tests can prove unsupported hosts skip them.</summary>
        public int FanRpmReads, FanPwmReads;
        /// <summary>Last PWM percent written per fan channel - asserts what the engine really sends.</summary>
        public readonly Dictionary<FanId, int> LastSetPwm = new Dictionary<FanId, int>();
        public int SetPwmWrites;

        /// <summary>
        /// Test gate: when set, every GetTemperature blocks until released. Used to hold a
        /// poll pass open at a deterministic point (forceUi coalescing checks).
        /// </summary>
        public ManualResetEventSlim BlockPolls;
        /// <summary>Number of times a temperature read has been entered (blocking point).</summary>
        public int PollEntryCount;
        /// <summary>Persisted (Extended CMOS) LED colour writes per zone.</summary>
        public readonly Dictionary<LedZone, int> PersistLedWrites = new Dictionary<LedZone, int>();

        public bool IsAvailable => true;
        public bool IsHardwareSupported { get; set; } = true;
        public string SystemModel { get; set; } = "DELL SHADOWCAT";
        public string BaseBoardProduct { get; set; } = "0VDT73";
        public string InstanceName => "FAKE AWCC_0";
        public string LastError => string.Empty;

        /// <summary>Binary pump state the fake reports; tests flip it to simulate ON->OFF.</summary>
        public bool PumpRunning = true;

        public void Initialize() { }
        public uint GetTopology() => 0;

        public uint GetTemperature(SensorId id)
        {
            Interlocked.Increment(ref PollEntryCount);
            BlockPolls?.Wait(5000);
            switch (id)
            {
                case SensorId.CpuAmbient1: CpuReads++; return (uint)Math.Max(0, Cpu);
                case SensorId.GpuSystem: GpuReads++; return (uint)Math.Max(0, Gpu);
                case SensorId.Ambient2: ChassisReads++; return (uint)Math.Max(0, Chassis);
                default: return uint.MaxValue;
            }
        }

        public uint GetFanRpm(FanId id)
        {
            FanRpmReads++;
            return (uint)Math.Max(0, Rpm);
        }

        public uint GetFanPwm(FanId id)
        {
            FanPwmReads++;
            return uint.MaxValue;
        }
        public void SetFanPwm(FanId id, int percent)
        {
            LastSetPwm[id] = percent;
            SetPwmWrites++;
        }
        public void SetFanMode(bool manual) { }

        public void SafeEnterManualMode(IReadOnlyList<FanConfig> fans, Func<FanConfig, int> initialPwmSelector)
        {
            EnterModeWrite();
            try
            {
                // Same calls in the same order as before: the selector runs once per channel.
                for (var i = 0; i < fans.Count; i++) PreloadOrder.Add(fans[i].Id);
                for (var i = 0; i < fans.Count; i++) initialPwmSelector(fans[i]);
                ModeWrites.Add("unlock");
            }
            finally
            {
                ExitModeWrite();
            }
        }

        public void RestoreBiosAuto(IReadOnlyList<FanId> fans)
        {
            EnterModeWrite();
            try
            {
                ModeWrites.Add("auto");
            }
            finally
            {
                ExitModeWrite();
            }
        }

        // ---- Mode writes (K-22 tests) -------------------------------------------------------
        // "unlock" = SafeEnterManualMode: the real service writes the pre-load targets
        //           0x32 / 0x36 / 0x3A and only then unlocks with 0x00000201.
        // "auto"   = RestoreBiosAuto, i.e. 0x00000101.

        /// <summary>Hardware mode writes in call order; see the table above.</summary>
        public readonly List<string> ModeWrites = new List<string>();
        /// <summary>Channels in the order the SafeEnterManualMode selector pre-loaded them.</summary>
        public readonly List<FanId> PreloadOrder = new List<FanId>();
        /// <summary>Mode writes entered so far (incremented before any blocking or throwing).</summary>
        public int ModeWriteEntries;
        /// <summary>Largest number of mode writes that overlapped in time; the engine must keep it at 1.</summary>
        public int MaxConcurrentModeWrites;
        /// <summary>When set, every mode write throws (simulated WMI failure).</summary>
        public bool ThrowOnModeWrite { get; set; }
        /// <summary>When set, a mode write blocks on its caller's thread until released.</summary>
        public ManualResetEventSlim BlockModeWrites;
        private int _concurrentModeWrites;

        private void EnterModeWrite()
        {
            Interlocked.Increment(ref ModeWriteEntries);
            var concurrent = Interlocked.Increment(ref _concurrentModeWrites);
            if (concurrent > MaxConcurrentModeWrites) MaxConcurrentModeWrites = concurrent;
            BlockModeWrites?.Wait(TimeSpan.FromSeconds(5));
        }

        private void ExitModeWrite()
        {
            Interlocked.Decrement(ref _concurrentModeWrites);
            if (ThrowOnModeWrite) throw new InvalidOperationException("Simulated WMI failure.");
        }
        public void SetLedColor(LedZone zone, byte r, byte g, byte b, bool persist)
        {
            if (!persist) return;
            PersistLedWrites.TryGetValue(zone, out var count);
            PersistLedWrites[zone] = count + 1;
        }
        public void SetBrightness(byte step) { }
        public IReadOnlyList<MemoryModuleInfo> GetMemoryModules() => Array.Empty<MemoryModuleInfo>();
        public string GetBiosVersion() => "FAKE";
        public uint GetPumpStatus() => PumpRunning ? 1u : uint.MaxValue;
        public bool IsPumpRunning() => PumpRunning;
        public void Dispose() { }
    }

    internal sealed class FakeLog : ILogService
    {
        public ObservableCollection<LogEntry> Entries { get; } = new ObservableCollection<LogEntry>();
        public void User(string message) { }
        public void Info(string message) { }
        public void Hardware(string message) { }
        public void Debug(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void ClearConsole() { }
        public void ClearLogs() { }
        public void Flush() { }
        public void Dispose() { }
    }

    internal sealed class FakeProfileStore : IProfileStore
    {
        public string ModuleDirectory => "thermals";
        public IReadOnlyList<string> List() => Array.Empty<string>();
        public bool Exists(string name) => false;
        public T Load<T>(string name) where T : class => null;
        public void Save<T>(string name, T profile) where T : class { }
        public void Delete(string name) { }
    }

    /// <summary>Empty, fully headless SENSORS backend for view-model tests.</summary>
    internal sealed class FakeSensorService : ISensorService
    {
        public System.Collections.ObjectModel.ObservableCollection<SensorRow> Rows { get; }
            = new System.Collections.ObjectModel.ObservableCollection<SensorRow>();
        public bool Frozen { get; set; }
        public DateTime LastRefresh { get; private set; } = DateTime.Now;
        public string FanGroupToolTip => "FAN GROUPS (fake)";
        /// <summary>True when all hardware probes have completed successfully and the view is ready for display.</summary>
        public bool IsViewReady { get; set; } = false;
        public string MemorySummaryText => "SMBIOS MEMORY: fake";
        public void Refresh(bool force = false) { }
        public void ResetStatistics() { }
        public void RefreshFanNames() { }
        public void WriteReport() { }
        public void Dispose() { }
    }

    /// <summary>Headless autostart stub for the MISC view model.</summary>
    internal sealed class FakeAutostartService : IAutostartService
    {
        public bool IsEnabled => false;
        public string Details => "Fake autostart (disabled)";
        public Task RefreshAsync() => Task.CompletedTask;
        public Task EnableAsync() => Task.CompletedTask;
        public Task DisableAsync() => Task.CompletedTask;
    }

    /// <summary>Headless GPU temperature backend: returns whatever the test injects.</summary>
    internal sealed class FakeGpuTemperatureService : IGpuTemperatureService
    {
        public double TemperatureC = double.NaN;
        public int Reads;
        public bool IsAvailable => !double.IsNaN(TemperatureC);
        public string AdapterDescription => "Fake GPU (NVML-like)";
        public double ReadCoreTemperatureC()
        {
            Reads++;
            return TemperatureC;
        }
        public void Dispose() { }
    }

    /// <summary>
    /// Headless PawnIO OC backend: reports the injected ready state and returns a fixed MSR
    /// value on every read. No driver, DLL, module or thread is ever created.
    /// </summary>
    internal sealed class FakePawnIoOcService : IPawnIoOcService
    {
        public bool IsDriverInstalled { get; set; }
        public bool IsModuleLoaded { get; set; }
        public bool IsReady { get; set; }
        public string StatusMessage { get; set; } = "fake";
        public bool IsOverclockingLocked { get; set; }
        public bool IsOverclockingLockKnown { get; set; } = true;
        public bool IsPowerLimitLocked { get; set; }
        public int MaxNonTurboRatio { get; set; }
        public bool AutoReapplyOnResume { get; set; }
        /// <summary>Capability flags a real transport reports (official IntelMSR.bin: both false).</summary>
        public bool SupportsSpeedShiftEpp { get; set; } = true;
        public bool SupportsBdProchot { get; set; } = true;
        /// <summary>True for IntelMSR.bin 0.2.12 and later, which read MSR 0x6B1.</summary>
        public bool SupportsRingPerfLimitReasons { get; set; } = true;
        /// <summary>False once a write to MSR 0x1A2 was refused or the register is unreadable.</summary>
        public bool SupportsTccActivationOffset { get; set; } = true;

        // ---- Configurable write / read outcomes (TuningViewModel APPLY / READ tests) ----------
        /// <summary>Section name of every Write* call, in call order (see TuningSection).</summary>
        public readonly List<string> WriteCalls = new List<string>();
        /// <summary>Section name of every Read* call, in call order (see TuningSection).</summary>
        public readonly List<string> ReadCalls = new List<string>();
        /// <summary>Result of every Write* call unless WriteResultSelector overrides it.</summary>
        public bool WritesSucceed { get; set; }
        /// <summary>Optional per-section write verdict: receives the TuningSection name.</summary>
        public Func<string, bool> WriteResultSelector { get; set; }
        /// <summary>Result of every Read* call for sections not listed in ReadsToFail.</summary>
        public bool ReadsSucceed { get; set; }
        /// <summary>Sections (TuningSection names) whose Read* call fails.</summary>
        public readonly HashSet<string> ReadsToFail = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Canned values returned by the Read* calls.
        public FivrVoltageState IaCoreVoltage { get; set; } = new FivrVoltageState(0, false, 0, 0);
        public FivrVoltageState RingVoltage { get; set; } = new FivrVoltageState(0, false, 0, 0);
        public FivrVoltageState GtVoltage { get; set; } = new FivrVoltageState(0, false, 0, 0);
        public byte[] TurboRatios { get; set; } = { 47, 47, 46, 46, 45, 45 };
        public int UncoreMaxRatio { get; set; } = 42;
        public int UncoreMinRatio { get; set; } = 8;
        public int Avx2NegativeOffsetValue { get; set; }
        public double IccMaxAmps { get; set; } = 255.75;
        public PackagePowerLimitState PowerLimits { get; set; } = new PackagePowerLimitState(95, 130, true, true, 28);
        public int EppValue { get; set; } = 128;
        public bool BdProchotEnabled { get; set; } = true;
        public int TccActivationOffsetValue { get; set; }

        private bool RecordWrite(string section)
        {
            WriteCalls.Add(section);
            return WriteResultSelector != null ? WriteResultSelector(section) : WritesSucceed;
        }

        private bool RecordRead(string section)
        {
            ReadCalls.Add(section);
            return ReadsSucceed && !ReadsToFail.Contains(section);
        }

        public double RapPowerUnitW { get; set; } = double.NaN;
        public double RapEnergyUnitJ { get; set; } = double.NaN;
        public double RapTimeUnitS { get; set; } = double.NaN;
        public double TjMaxC { get; set; } = double.NaN;
        public double TccActivationOffsetC { get; set; } = double.NaN;

        /// <summary>CPU package die temperature the fake reports, or -1 for "unavailable".</summary>
        public int PackageDieTemperatureC = -1;
        public int PackageDieReadCalls;

        public bool TryReadMsrResult = true;
        public ulong NextReadValue = 0;
        public int ReadMsrCalls;
        public int WriteMsrCalls;
        public int ThrottleFlagCalls;

        /// <summary>Limit state <see cref="TryReadThrottleLimits"/> reports; all-neutral by default.</summary>
        public ThrottleLimitState Limits { get; set; } = default;
        /// <summary>Result <see cref="ClearThrottleLogs"/> returns; tests flip it to script an outcome.</summary>
        public ThrottleLogClearResult ClearResult { get; set; } = ThrottleLogClearResult.NothingLatched;
        public int ClearThrottleLogCalls;
        /// <summary>When set, <see cref="ClearThrottleLogs"/> throws, like a failing backend call.</summary>
        public bool ThrowOnClearThrottleLogs;

        // ---- Scripted MSR data for the PawnIO telemetry rows --------------------------------
        /// <summary>Per-register values consulted before <see cref="NextReadValue"/>, so one
        /// test can serve different registers (RAPL counters, PERF_STATUS, ...) at once.</summary>
        public readonly Dictionary<uint, ulong> RegisterValues = new Dictionary<uint, ulong>();
        /// <summary>Per-core register values (core index, register), e.g. individual core DTS readouts.</summary>
        public readonly Dictionary<(int Core, uint Register), ulong> CoreRegisterValues =
            new Dictionary<(int Core, uint Register), ulong>();
        /// <summary>Scripted IA32_MPERF / IA32_APERF pairs per core; a core without an entry
        /// answers <c>TryReadCoreMperfAperf</c> with false, like a rejected register.</summary>
        public readonly Dictionary<int, (ulong Mperf, ulong Aperf)> CorePerfCounters =
            new Dictionary<int, (ulong Mperf, ulong Aperf)>();

        /// <summary>Temperature the hottest core reports, or -1 for "no reading".</summary>
        public int CoreMaxTemperatureC = -1;
        public int CoreMaxReadCalls;

        /// <summary>Core indices whose per-core reads fail, like a rejected pin or register.</summary>
        public readonly HashSet<int> RejectedCores = new HashSet<int>();

        public Task InstallDriverViaWingetAsync() => Task.CompletedTask;

        public bool TryReadMsr(uint index, out ulong value)
        {
            ReadMsrCalls++;
            value = RegisterValues.TryGetValue(index, out var scripted) ? scripted : NextReadValue;
            return TryReadMsrResult;
        }

        public bool TryWriteMsr(uint index, ulong value)
        {
            WriteMsrCalls++;
            return true;
        }

        public bool TryReadMsrOnCore(int coreIndex, uint index, out ulong value)
        {
            ReadMsrCalls++;
            value = CoreRegisterValues.TryGetValue((coreIndex, index), out var scripted)
                ? scripted
                : NextReadValue;
            return TryReadMsrResult && !RejectedCores.Contains(coreIndex);
        }

        public bool TryReadCoreMaxTemperature(out int temperatureC)
        {
            CoreMaxReadCalls++;
            temperatureC = CoreMaxTemperatureC;
            return CoreMaxTemperatureC >= 0;
        }

        public bool TryReadCoreMperfAperf(int coreIndex, out ulong mperf, out ulong aperf)
        {
            ReadMsrCalls++;
            if (CorePerfCounters.TryGetValue(coreIndex, out var counters))
            {
                mperf = counters.Mperf;
                aperf = counters.Aperf;
                return true;
            }
            mperf = 0;
            aperf = 0;
            return false;
        }

        public bool TryReadThrottleLimits(out ThrottleLimitState state)
        {
            ThrottleFlagCalls++;
            state = Limits;
            return IsReady;
        }

        public ThrottleLogClearResult ClearThrottleLogs()
        {
            ClearThrottleLogCalls++;
            if (ThrowOnClearThrottleLogs) throw new InvalidOperationException("Simulated backend failure.");
            return ClearResult;
        }

        public bool ReadTccActivationOffset(out int offsetC)
        {
            offsetC = TccActivationOffsetValue;
            return RecordRead(TuningSection.TccOffset);
        }

        public bool WriteTccActivationOffset(int offsetC) => RecordWrite(TuningSection.TccOffset);

        public bool TryReadPackageDieTemperature(out int temperatureC)
        {
            PackageDieReadCalls++;
            temperatureC = PackageDieTemperatureC;
            return IsReady && PackageDieTemperatureC >= 0;
        }

        public bool ReadFivrVoltage(FivrDomain domain, out FivrVoltageState state)
        {
            var section = domain == FivrDomain.IaCore ? TuningSection.IaCoreVoltage
                : domain == FivrDomain.Ring ? TuningSection.RingVoltage
                : TuningSection.GtVoltage;
            var ok = RecordRead(section);
            state = domain == FivrDomain.IaCore ? IaCoreVoltage
                : domain == FivrDomain.Ring ? RingVoltage
                : GtVoltage;
            return ok;
        }

        public bool WriteFivrVoltage(FivrDomain domain, FivrVoltageState state)
            => RecordWrite(domain == FivrDomain.IaCore ? TuningSection.IaCoreVoltage
                : domain == FivrDomain.Ring ? TuningSection.RingVoltage
                : TuningSection.GtVoltage);

        public bool ReadTurboRatioLimits(byte[] ratios)
        {
            var ok = RecordRead(TuningSection.TurboRatios);
            if (ok) Array.Copy(TurboRatios, ratios, 6);
            return ok;
        }

        public bool WriteTurboRatioLimits(byte[] ratios) => RecordWrite(TuningSection.TurboRatios);

        public bool ReadUncoreRatio(out int maxRingRatio, out int minRingRatio)
        {
            var ok = RecordRead(TuningSection.RingRatio);
            maxRingRatio = UncoreMaxRatio;
            minRingRatio = UncoreMinRatio;
            return ok;
        }

        public bool WriteUncoreRatio(int maxRingRatio, int minRingRatio) => RecordWrite(TuningSection.RingRatio);

        public bool ReadPackagePowerLimits(out PackagePowerLimitState state)
        {
            state = PowerLimits;
            return RecordRead(TuningSection.PowerLimits);
        }

        public bool WritePackagePowerLimits(PackagePowerLimitState state) => RecordWrite(TuningSection.PowerLimits);

        public bool ReadIccMax(out double amps)
        {
            amps = IccMaxAmps;
            return RecordRead(TuningSection.IccMax);
        }

        public bool WriteIccMax(double amps) => RecordWrite(TuningSection.IccMax);

        public bool ReadSpeedShiftEpp(out int epp)
        {
            epp = EppValue;
            return RecordRead(TuningSection.SpeedEpp);
        }

        public bool WriteSpeedShiftEpp(int epp) => RecordWrite(TuningSection.SpeedEpp);

        public bool ReadBdProchot(out bool enabled)
        {
            enabled = BdProchotEnabled;
            return RecordRead(TuningSection.BdProchot);
        }

        public bool WriteBdProchot(bool enabled) => RecordWrite(TuningSection.BdProchot);

        public bool ReadAvx2NegativeOffset(out int offset)
        {
            offset = Avx2NegativeOffsetValue;
            return RecordRead(TuningSection.Avx2Offset);
        }

        public bool WriteAvx2NegativeOffset(int offset) => RecordWrite(TuningSection.Avx2Offset);

        /// <summary>True when the overclocking control backend is enabled. False by default.</summary>
        public bool IsEnabled { get; set; }
        /// <summary>True when the backend's kernel driver (PawnIO.sys) is present and loadable, without probing or loading any modules.</summary>
        public bool IsDriverPresent { get; set; }
        /// <summary>Enables or disables the overclocking control backend. When disabled, all MSR operations return false/NaN.</summary>
        public void SetEnabled(bool enabled) => IsEnabled = enabled;

        public void ClearOcSnapshot() { }
        public void Dispose() { }
    }

    /// <summary>
    /// Headless, in-memory <see cref="IMsrTransport"/>. No driver, DLL, module or native handle is
    /// ever created. The dictionary is the "silicon": tests seed the registers they need. When
    /// <see cref="SimulateOcMailbox"/> is enabled, writes to MSR 0x150 complete the Intel OC
    /// Mailbox transaction (busy bit cleared, completion byte zero) and read commands return the
    /// value most recently written for that FIVR domain.
    /// </summary>
    internal sealed class FakeMsrTransport : IMsrTransport
    {
        public readonly Dictionary<uint, ulong> Registers = new Dictionary<uint, ulong>();

        public bool IsDriverInstalled { get; set; } = true;
        public bool IsModuleLoaded { get; set; } = true;
        public bool IsReady { get; set; } = true;
        public string BackendName => "Fake MSR transport";
        public string StatusMessage { get; set; } = "Fake MSR transport ready";

        /// <summary>Capability flags; the official signed IntelMSR.bin reports false for both.</summary>
        public bool SupportsSpeedShiftEpp { get; set; } = true;
        public bool SupportsBdProchot { get; set; } = true;
        /// <summary>IntelMSR.bin 0.2.12 and later also read MSR_RING_PERF_LIMIT_REASONS (0x6B1).</summary>
        public bool SupportsRingPerfLimitReasons { get; set; } = true;

        /// <summary>When false every register read fails, like a rejected module request.</summary>
        public bool ReadSucceeds { get; set; } = true;

        /// <summary>Registers the module refuses to read (allow-list rejection, e.g. 0x194).</summary>
        public readonly HashSet<uint> RejectedRegisters = new HashSet<uint>();

        /// <summary>
        /// Scripted consecutive read results per register, e.g. the per-core values of one MSR
        /// (the service reads it once per pinned core). Each read dequeues the next value; an
        /// empty queue falls back to <see cref="Registers"/>.
        /// </summary>
        public readonly Dictionary<uint, Queue<ulong>> ReadSequences = new Dictionary<uint, Queue<ulong>>();

        public int ReadMsrCalls;
        public int WriteMsrCalls;
        public readonly List<(uint Register, ulong Value)> Writes = new List<(uint Register, ulong Value)>();

        /// <summary>Optional hook that may reject (false) or rewrite a write before it is stored.</summary>
        public Func<uint, ulong, bool> WriteHook { get; set; }

        /// <summary>Registers the module refuses to write (allow-list), like the official IntelMSR.bin for 0x64F / 0x6B1.</summary>
        public readonly HashSet<uint> RejectedWriteRegisters = new HashSet<uint>();

        /// <summary>
        /// Optional hook that rewrites the value the "silicon" keeps after an accepted write, e.g.
        /// to simulate a register that ignores part of a write (firmware lock).
        /// </summary>
        public Func<uint, ulong, ulong> StoreTransform { get; set; }

        /// <summary>Simulates the Intel OC Mailbox transaction protocol on MSR 0x150.</summary>
        public bool SimulateOcMailbox { get; set; } = true;

        /// <summary>Completion code (bits 39:32) every mailbox command returns; 0 = success.</summary>
        public byte MailboxCompletionStatus { get; set; }

        /// <summary>Mailbox commands that complete with <see cref="RejectedCommandStatus"/> instead of succeeding.</summary>
        public readonly HashSet<uint> RejectedMailboxCommands = new HashSet<uint>();
        public byte RejectedCommandStatus { get; set; } = 0x01;

        // Stored data words per (command family, domain), like the real per-domain registers.
        private readonly Dictionary<ulong, ulong> _mailboxData = new Dictionary<ulong, ulong>();

        /// <summary>Pre-seeds a FIVR domain's data word, as if the BIOS had programmed it.</summary>
        public void SeedMailbox(uint domain, ulong data) => SeedMailboxCommand(0x10, domain, data);

        /// <summary>
        /// Pre-seeds the data word a read command returns (0x10 = FIVR voltage, 0x1A = AVX2 ratio
        /// offset, ...), as if the BIOS or the CPU had programmed it.
        /// </summary>
        public void SeedMailboxCommand(uint readCommand, uint domain, ulong data)
            => _mailboxData[MailboxKey(readCommand, domain)] = data & 0xFFFFFFFF;

        public bool TryReadMsr(uint register, out ulong value)
        {
            ReadMsrCalls++;
            value = 0;
            if (!IsReady || !ReadSucceeds || RejectedRegisters.Contains(register)) return false;
            if (ReadSequences.TryGetValue(register, out var sequence) && sequence.Count > 0)
            {
                value = sequence.Dequeue();
                return true;
            }
            return Registers.TryGetValue(register, out value);
        }

        public bool TryWriteMsr(uint register, ulong value)
        {
            WriteMsrCalls++;
            Writes.Add((register, value));
            if (!IsReady) return false;
            if (RejectedWriteRegisters.Contains(register)) return false;
            if (WriteHook != null && !WriteHook(register, value)) return false;

            var stored = register == Msr.OcMailbox && SimulateOcMailbox ? CompleteMailbox(value) : value;
            Registers[register] = StoreTransform != null ? StoreTransform(register, stored) : stored;
            return true;
        }

        public Task<bool> InstallDriverAsync()
        {
            IsDriverInstalled = true;
            IsModuleLoaded = true;
            IsReady = true;
            return Task.FromResult(true);
        }

        /// <summary>True when the backend's kernel driver (PawnIO.sys) is present and loadable, without probing or loading any modules.</summary>
        public bool IsDriverPresent { get; set; } = true;

        /// <summary>Unloads the MSR transport module and resets all state. Stub implementation for testing.</summary>
        public void Unload()
        {
            IsReady = false;
            StatusMessage = "MSR transport unloaded";
        }

        public void Dispose() { }

        /// <summary>
        /// Emulates one OC Mailbox transaction: the busy bit never stays set, the completion
        /// byte (bits 39:32) reads back as zero (or the configured rejection code), and FIVR /
        /// IccMax / AVX2 read commands return the data word stored by the matching write command.
        /// Command families: FIVR voltage 0x10/0x11, IccMax 0x16/0x17, AVX2 offset 0x1A/0x1B.
        /// </summary>
        private ulong CompleteMailbox(ulong request)
        {
            var cmd = (request >> 32) & 0xFF;
            var domain = (uint)((request >> 40) & 0xFF);
            var data = request & 0xFFFFFFFF;
            var rejected = MailboxCompletionStatus != 0 || RejectedMailboxCommands.Contains((uint)cmd);
            var completion = (ulong)(MailboxCompletionStatus != 0 ? MailboxCompletionStatus : RejectedCommandStatus);
            var completed = request & ~(1UL << 63) & ~(0xFFUL << 32);
            if (rejected) return completed | (completion << 32);

            switch (cmd)
            {
                case 0x11: // FIVR voltage write
                case 0x1B: // AVX2 offset write
                case 0x17: // IccMax write
                    _mailboxData[MailboxKey((uint)cmd - 1, domain)] = data;
                    return completed;
                case 0x10: // FIVR voltage read
                case 0x1A: // AVX2 offset read
                case 0x16: // IccMax read
                    _mailboxData.TryGetValue(MailboxKey((uint)cmd, domain), out var stored);
                    return completed | (stored & 0xFFFFFFFF);
                default:
                    return completed;
            }
        }

        private static ulong MailboxKey(uint readCommand, uint domain) => ((ulong)readCommand << 32) | domain;
    }

    /// <summary>
    /// Headless log that keeps every message per level, so tests can assert which diagnostics
    /// a failure produced (and that repeats were throttled).
    /// </summary>
    internal sealed class RecordingFakeLog : ILogService
    {
        public readonly List<string> Users = new List<string>();
        public readonly List<string> Infos = new List<string>();
        public readonly List<string> Debugs = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Errors = new List<string>();
        public ObservableCollection<LogEntry> Entries { get; } = new ObservableCollection<LogEntry>();
        public void User(string message) => Users.Add(message);
        public void Info(string message) => Infos.Add(message);
        public void Hardware(string message) { }
        public void Debug(string message) => Debugs.Add(message);
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message) => Errors.Add(message);
        public void ClearConsole() { }
        public void ClearLogs() { }
        public void Flush() { }
        public void Dispose() { }
    }

    /// <summary>
    /// Deterministic CPU telemetry for the CPU: Smart Zone observer: the test sets load and
    /// clock values instead of touching GetSystemTimes / CallNtPowerInformation.
    /// </summary>
    internal sealed class FakeCpuTelemetry
    {
        public double LoadRatio;
        /// <summary>Equal clock and base values keep the frequency ratio at exactly 1.0.</summary>
        public double ClockMhz = 3600.0;
        public double BaseMhz = 3600.0;

        public (double LoadRatio, double ClockMhz, double BaseMhz) Read() => (LoadRatio, ClockMhz, BaseMhz);
    }

    /// <summary>
    /// Headless storage backend: the test injects per-drive temperatures and counts how often
    /// the fan engine asks for a fresh (throttled) pass. No handle, thread or IOCTL exists.
    /// </summary>
    internal sealed class FakeStorageTemperatureService : IStorageTemperatureService
    {
        private readonly List<StorageTemperatureReading> _readings =
            new List<StorageTemperatureReading>();

        public int Reads;
        public int InitializeCalls;

        /// <summary>Upserts one drive row by physical drive index, like a real IOCTL pass would.</summary>
        public void SetReading(int driveIndex, double temperatureC)
        {
            for (var i = 0; i < _readings.Count; i++)
            {
                if (_readings[i].Index != driveIndex) continue;
                _readings[i].TemperatureC = temperatureC;
                return;
            }
            _readings.Add(new StorageTemperatureReading
            {
                Key = $"drive{driveIndex}.temp",
                Index = driveIndex,
                Label = $"PhysicalDrive{driveIndex} (NVMe)",
                TemperatureC = temperatureC,
                Source = "Fake storage backend"
            });
        }

        public IReadOnlyList<StorageTemperatureReading> Initialize()
        {
            InitializeCalls++;
            return Snapshot();
        }

        public IReadOnlyList<StorageTemperatureReading> CachedReadings => Snapshot();

        public IReadOnlyList<StorageTemperatureReading> Read()
        {
            Reads++;
            return Snapshot();
        }

        public IReadOnlyList<string> DetectedDrives => Array.Empty<string>();

        public void Dispose() { }

        private IReadOnlyList<StorageTemperatureReading> Snapshot()
        {
            // A fresh immutable list per call mirrors the real service contract: published
            // rows are copies, so consumers never observe mid-pass mutation.
            return _readings.Select(r => new StorageTemperatureReading
            {
                Key = r.Key,
                Index = r.Index,
                Label = r.Label,
                TemperatureC = r.TemperatureC,
                Source = r.Source
            }).ToList();
        }
    }

    internal static class TestFakes
    {
        /// <summary>
        /// All three channels deliberately use CPU/Amb1 so the other two physical sensors must
        /// be cached independently for the tray tooltip and the THERMALS header strip.
        /// </summary>
        internal static FanCurveEngine CreateFanEngine(FakeHardware hardware, ILogService log = null,
            IGpuTemperatureService gpu = null, IPawnIoOcService pawnIo = null)
        {
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.CpuAmbient1,
                    Points = FanConfig.DefaultCurve(SensorId.CpuAmbient1)
                },
                new FanConfig
                {
                    Id = FanId.Top, Name = "TOP_FAN", Sensor = SensorId.CpuAmbient1,
                    Points = FanConfig.DefaultCurve(SensorId.CpuAmbient1)
                },
                new FanConfig
                {
                    Id = FanId.Front, Name = "FRONT_FAN", Sensor = SensorId.CpuAmbient1,
                    Points = FanConfig.DefaultCurve(SensorId.CpuAmbient1)
                }
            };
            return new FanCurveEngine(hardware, log ?? new FakeLog(), fans, null, gpu, pawnIo: pawnIo)
            {
                PollIntervalMs = 60000
            };
        }
    }
}
