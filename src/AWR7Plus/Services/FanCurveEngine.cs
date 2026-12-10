using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Background fan engine. WMI polling lives off the UI thread on a PeriodicTimer; real
    /// elapsed time (not the nominal interval) drives the slew-rate limiter. Every fan owns
    /// an independent <see cref="FanChannelController"/> for hysteresis and fractional PWM.
    ///
    /// The poll loop is allocation-free in steady state: config and curve points are copied
    /// into preallocated PollConfig objects, sensors are cached per tick, the pump status read
    /// reuses the cached WMI session/instance, PWM is written only on change (plus an optional
    /// Stopwatch heartbeat), and UI notifications are throttled and skipped while the main
    /// window is hidden in the tray.
    ///
    /// While the window is hidden, the fan loop keeps reading everything the tray tooltip needs
    /// (temperatures, GPU core, RPM, PWM and the binary pump state) through the same cached
    /// CimSession; only the WPF UI publishing is deferred until the window is restored.
    /// Edit-triggered polls are coalesced into at most one queued poll so rapid slider
    /// drags can never create overlapping WMI passes.
    /// </summary>
    public sealed class FanCurveEngine : IDisposable
    {
        private static readonly FanId[] AllFanIds = { FanId.Cpu, FanId.Top, FanId.Front };
        private static readonly SensorId[] PhysicalSensors =
        {
            SensorId.CpuAmbient1, SensorId.Ambient2, SensorId.GpuSystem
        };
        private const int UiPublishThrottleMs = 250;
        private static readonly long UiPublishThrottleTicks =
            Stopwatch.Frequency * UiPublishThrottleMs / 1000L;
        private const double BoostRampPercentPerSec = 25.0;
        private const int ZeroRpmResumeC = 3;

        private readonly IWmiHardwareService _hw;
        private readonly IPumpStatusReader _pumpReader;
        private readonly ISessionResumedSource _resumeSource;
        private readonly IStorageTemperatureService _storage;
        private readonly IGpuTemperatureService _gpuTemp;
        private readonly IPawnIoOcService _pawnIo;
        private readonly ILogService _log;
        private readonly object _gate = new object();
        private readonly object _stateGate = new object();
        private readonly object _timeGate = new object();
        private readonly object _smartGate = new object();
        private readonly SemaphoreSlim _pollSerial = new SemaphoreSlim(1, 1);
        // K-22: serializes Start / Stop and every MANUAL PWM <-> BIOS AUTO switch, so two of them
        // can never interleave (a half-stopped worker, a double unlock, a lost 0x00000101).
        // SemaphoreSlim is NOT reentrant: code that runs under this gate must never call a method
        // that takes it again, which is why the logic lives in the *UnderGate / *Core methods.
        private readonly SemaphoreSlim _modeGate = new SemaphoreSlim(1, 1);
        private volatile bool _disposed;
        private CancellationTokenSource _cts;
        // Volatile: the worker is started and stopped by the thread that holds _modeGate (the UI
        // thread for the synchronous API, a pool thread for SetBiosAutoAsync) and read by others.
        private volatile Task _worker;
        private long _lastTickTimestamp = Stopwatch.GetTimestamp();
        private long _lastUiPublishTicks = Stopwatch.GetTimestamp();
        // At most one UI-triggered poll may be queued behind the periodic tick.
        private int _pollRequested;
        // A forced (forceUi: true) request that arrived while a non-forced poll was already
        // queued or running. The running pass or the next tick consumes it, so the forced UI
        // publish can never be silently dropped by the coalescing above.
        private int _forceUiRequested;
        // A resume (_WAK) that arrived while a mode switch held the mode gate or was exchanging
        // the poll worker: the next tick re-runs the manual-PWM re-arm (TryRunPendingResumeRearm).
        private volatile bool _resumeRearmPending;
        private volatile bool _telemetryDirty;
        private volatile bool _biosAuto;
        private volatile bool _pumpRunning;
        private volatile bool _pumpStatusRead;
        private volatile bool _manualBoostActive;
        private volatile bool _alertBoostActive;
        private volatile bool _biosAutoSuspendedForBoost;
        private double _boostLevel;

        // ---- CPU: Smart Zone virtual observer ----------------------------------------------
        // Driverless CPU-zone estimate fed by GetSystemTimes load + CallNtPowerInformation
        // clocks. No WMI query and no allocation happen on this path; only volatile ints are
        // published for the UI, the SENSORS row and TEMP ALERT's physical fallback.
        // Null in production: the native path below reads GetSystemTimes first and only touches
        // the PDH clock when the load can actually move the estimate. Tests inject their own
        // deterministic reader and keep the original single-call contract.
        private readonly Func<(double LoadRatio, double ClockMhz, double BaseMhz)> _cpuTelemetryReader;
        private readonly bool _useNativeCpuTelemetry;
        private CpuSmartTuning _cpuSmartTuning;
        private double _smartHeatState;
        private int _cpuSmartMbCpuC = -1;
        private int _cpuSmartMbCaseC = -1;
        private int _cpuSmartLoadPercent = -1;
        private int _cpuSmartClockMhz = -1;
        private int _cpuSmartBoostC;
        private int _cpuSmartTempC = -1;

        private readonly Dictionary<FanId, FanChannelController> _channels =
            new Dictionary<FanId, FanChannelController>();

        public event EventHandler TelemetryUpdated;
        /// <summary>Live poll notification that also fires while the window is in the tray.
        /// Subscribers must stay lightweight: no new threads, timers or WMI queries.</summary>
        public event EventHandler PollingUpdated;
        public event EventHandler<FanId> FanNameChanged;
        /// <summary>Raised when a fan's persisted config changes from another tile or a profile.</summary>
        public event EventHandler<FanId> FanConfigChanged;
        /// <summary>Raised after the WMI session was rebuilt on power resume (_WAK).</summary>
        public event EventHandler SessionResumed;

        public IReadOnlyList<FanConfig> Fans => _fans;
        private readonly FanConfig[] _fans;
        private readonly PollConfig[] _poll;
        private readonly long[] _lastWriteTicks;
        private readonly Action _raiseTelemetryUi;

        // One slot per possible sensor (3 physical, virtual MAX and the reserved drive range),
        // reused every tick instead of a Dictionary.
        private readonly SensorId[] _tempCacheIds =
            new SensorId[3 + 1 + SensorIdExtensions.MaxDriveCount];
        private readonly int[] _tempCacheValues =
            new int[3 + 1 + SensorIdExtensions.MaxDriveCount];
        private readonly bool[] _tempCacheValid =
            new bool[3 + 1 + SensorIdExtensions.MaxDriveCount];

        // Persistent, allocation-free snapshot of the three motherboard thermistors. It survives
        // between ticks so the tray and THERMALS header always have live values, even when no fan
        // is currently assigned to a sensor. Volatile ints make UI reads race-free without a lock.
        private readonly int[] _physicalSensorCache = { -1, -1, -1 };

        // Same idea for the real GPU core temperature (NVAPI / AMD ADL user-mode driver API):
        // one read per poll tick, published for the header strip, TEMP ALERT, the tray tooltip
        // and any fan curve assigned to SensorId.GpuCore.
        private int _gpuCoreTempC = -1;

        // And for the real CPU package die (DTS via the optional PawnIO backend): one read per
        // poll tick, published for the THERMALS header, TEMP ALERT, the tray tooltip and any fan
        // curve assigned to SensorId.CpuCore. -1 while PawnIO is absent or the read is rejected.
        private int _cpuCoreTempC = -1;

        // Same for the hottest CPU core (per-core DTS via PawnIO): published for any fan curve
        // assigned to SensorId.CpuCoreMax and counted by MAX / All and TEMP ALERT. -1 while the
        // backend is absent or no core answered.
        private int _cpuCoreMaxTempC = -1;

        // Rounded drive temperatures from the previous storage pass, indexed by physical drive
        // number. One integer compare per reading detects a change without allocating anything
        // on the polling hot path (the readings themselves are already immutable snapshots).
        private readonly int[] _lastDriveTempsC = new int[SensorIdExtensions.MaxDriveCount];
        private bool _storagePrimed;

        // Previous pass visibility: a false -> true transition means the tachometer readback is
        // coming back after an unbounded tray period and every RPM filter buffer is stale.
        private bool _wasWindowVisible = true;

        /// <summary>Compatibility snapshot for callers that want an immutable dictionary.</summary>
        public IReadOnlyDictionary<FanId, FanTelemetry> Telemetry
        {
            get
            {
                lock (_stateGate)
                {
                    var result = new Dictionary<FanId, FanTelemetry>(_telemetry.Count);
                    foreach (var pair in _telemetry)
                    {
                        result.Add(pair.Key, new FanTelemetry
                        {
                            TemperatureC = pair.Value.TemperatureC,
                            Rpm = pair.Value.Rpm,
                            PwmPercent = pair.Value.PwmPercent
                        });
                    }
                    return result;
                }
            }
        }
        private readonly Dictionary<FanId, FanTelemetry> _telemetry =
            new Dictionary<FanId, FanTelemetry>();
        // UI reads this second, publish-only copy; the worker never exposes its live dictionary.
        private readonly Dictionary<FanId, FanTelemetry> _uiTelemetry =
            new Dictionary<FanId, FanTelemetry>();

        public int PollIntervalMs { get; set; } = 1200;

        /// <summary>
        /// Per-pass time-integration limit. The classic 2 s sleep/wake guard stays as the floor,
        /// but a configured interval above it (App allows 2000..10000 ms) must integrate in
        /// full: a 5 s tick ramps 5 s worth of slew, CpuSmart RC filtering and BOOST, while a
        /// huge post-S3/S4 jump still collapses to 125 % of the interval (never to the whole
        /// sleep duration).
        /// </summary>
        private double EffectiveMaxDeltaSeconds =>
            Math.Max(FanChannelController.MaxDeltaSeconds, (PollIntervalMs / 1000.0) * 1.25);
        /// <summary>Opt-in same-value refresh for boards that drop PWM writes; off by default.</summary>
        public bool EnableHeartbeat { get; set; }
        public int HeartbeatSeconds { get; set; } = 8;
        private long HeartbeatIntervalTicks => Stopwatch.Frequency * (long)Math.Max(1, HeartbeatSeconds);
        public bool IsRunning => _worker != null && !_worker.IsCompleted;
        /// <summary>True while every fan is released to firmware control. Telemetry still runs.</summary>
        public bool BiosAuto => _biosAuto;
        /// <summary>True only while the engine is polling and writing live PWM curves.</summary>
        public bool ManualControlActive => IsRunning && !_biosAuto;
        /// <summary>Binary PUMP_FAN state from GetThermalInfo2 opcode 0x07 / target 0x64.</summary>
        public bool PumpRunning => _pumpRunning;
        /// <summary>False until the first successful pump status read; the UI then shows OFF/N-A.</summary>
        public bool PumpStatusRead => _pumpStatusRead;
        /// <summary>True while either the manual switch or TEMP ALERT is requesting emergency cooling.</summary>
        public bool IsEffectiveBoostActive => _manualBoostActive || _alertBoostActive;
        /// <summary>Compatibility alias for the effective (manual OR alert) boost state.</summary>
        public bool BoostActive => IsEffectiveBoostActive;
        /// <summary>True only while the user's EMERGENCY BOOST switch is engaged.</summary>
        public bool ManualBoostActive => _manualBoostActive;
        /// <summary>True only while TEMP ALERT is requesting automatic emergency cooling.</summary>
        public bool AlertBoostActive => _alertBoostActive;
        /// <summary>True while boost has temporarily taken PWM ownership from BIOS AUTO.</summary>
        public bool BiosAutoSuspendedForBoost => _biosAutoSuspendedForBoost;
        /// <summary>Current BOOST floor in percent. It rises gradually instead of snapping to 100%.</summary>
        public int BoostPercent => (int)Math.Round(_boostLevel, MidpointRounding.AwayFromZero);

        public FanCurveEngine(IWmiHardwareService hardware, ILogService log, IEnumerable<FanConfig> configs,
            IStorageTemperatureService storage = null, IGpuTemperatureService gpuTemp = null,
            Func<(double LoadRatio, double ClockMhz, double BaseMhz)> cpuTelemetryReader = null,
            IPawnIoOcService pawnIo = null)
        {
            _hw = hardware;
            _pumpReader = hardware as IPumpStatusReader;
            _resumeSource = hardware as ISessionResumedSource;
            _storage = storage;
            _gpuTemp = gpuTemp;
            _pawnIo = pawnIo;
            _log = log;
            // Injectable so unit tests can simulate deterministic load and clock profiles;
            // production passes null and uses the cheap GetSystemTimes-first native path
            // (no WMI, no driver). A test reader keeps the original one-call behaviour.
            _cpuTelemetryReader = cpuTelemetryReader;
            _useNativeCpuTelemetry = cpuTelemetryReader == null;
            _cpuSmartTuning = CpuSmartTuning.ForPreset(CpuSmartProfile.Balanced);

            var list = new List<FanConfig>();
            if (configs != null)
                foreach (var config in configs)
                    if (config != null) list.Add(config.Clone());
            _fans = list.ToArray();

            _poll = new PollConfig[_fans.Length];
            _lastWriteTicks = new long[_fans.Length];
            _raiseTelemetryUi = () => TelemetryUpdated?.Invoke(this, EventArgs.Empty);
            // Drive handles are opened once here, never from the polling loop.
            _storage?.Initialize();

            for (var i = 0; i < _fans.Length; i++)
            {
                var fan = _fans[i];
                var channel = new FanChannelController(fan.Id);
                _channels[fan.Id] = channel;

                var workerTelemetry = new FanTelemetry();
                var uiTelemetry = new FanTelemetry();
                _telemetry[fan.Id] = workerTelemetry;
                _uiTelemetry[fan.Id] = uiTelemetry;

                var poll = new PollConfig
                {
                    Index = i,
                    Channel = channel,
                    WorkerTelemetry = workerTelemetry,
                    UiTelemetry = uiTelemetry
                };
                poll.CopyFrom(fan);
                _poll[i] = poll;
                _lastWriteTicks[i] = Stopwatch.GetTimestamp();
            }

            UiActivity.VisibilityChanged += OnVisibilityChanged;
            if (_resumeSource != null) _resumeSource.SessionResumed += OnSessionResumed;
        }

        /// <summary>Restoring the window forces a fresh pass and publishes the tray-live telemetry.</summary>
        private void OnVisibilityChanged(object sender, EventArgs e)
        {
            if (UiActivity.IsVisible && IsRunning) PollAsync(forceUi: true);
        }

        /// <summary>UI-safe telemetry lookup; no dictionary is created per refresh.</summary>
        public bool TryGetTelemetry(FanId id, out FanTelemetry telemetry)
        {
            lock (_stateGate) return _uiTelemetry.TryGetValue(id, out telemetry);
        }

        /// <summary>
        /// Worker telemetry snapshot for background services. Unlike the UI copy this stays live
        /// while the main window is hidden in the tray, so pump/thermal alerts keep working.
        /// Only the immutable scalar is exposed; the mutable telemetry object never leaves the lock.
        /// </summary>
        public bool TryGetLiveTemperature(FanId id, out int temperatureC)
        {
            lock (_stateGate)
            {
                if (_telemetry.TryGetValue(id, out var telemetry))
                {
                    temperatureC = telemetry.TemperatureC;
                    return true;
                }
            }
            temperatureC = -1;
            return false;
        }

        /// <summary>
        /// Full live telemetry triple (sensor °C, RPM, PWM %) from the worker snapshot under the
        /// state gate. Used by the tray tooltip, which must show live percentages and speeds even
        /// while the main window is minimized to the tray.
        /// </summary>
        public bool TryGetLiveFanTelemetry(FanId id, out int temperatureC, out int rpm, out int pwmPercent)
        {
            lock (_stateGate)
            {
                if (_telemetry.TryGetValue(id, out var telemetry))
                {
                    temperatureC = telemetry.TemperatureC;
                    rpm = telemetry.Rpm;
                    pwmPercent = telemetry.PwmPercent;
                    return true;
                }
            }
            temperatureC = -1;
            rpm = -1;
            pwmPercent = -1;
            return false;
        }

        /// <summary>
        /// Live temperature for one of the three physical motherboard sensors. Prefer the
        /// persistent per-tick cache so unassigned sensors stay readable; non-physical sources
        /// still fall back to the channel telemetry that actually sampled them.
        /// No WMI call, no allocation and no extra session on this path.
        /// </summary>
        public bool TryGetLiveSensorTemperature(SensorId sensor, out int temperatureC)
        {
            // The GPU core source is driver-API-backed, not a WMI thermistor; it has its own cache.
            if (sensor == SensorId.GpuCore) return TryGetLiveGpuCoreTemperature(out temperatureC);

            // The real CPU package die comes from the optional PawnIO DTS read; it has its own
            // per-tick cache and returns false (so the UI shows "--") while PawnIO is absent.
            if (sensor == SensorId.CpuCore) return TryGetLiveCpuCoreTemperature(out temperatureC);

            // The hottest CPU core (per-core DTS via PawnIO) has its own per-tick cache too.
            if (sensor == SensorId.CpuCoreMax) return TryGetLiveCpuCoreMaxTemperature(out temperatureC);

            // The CPU: Smart Zone source is a virtual observer, not a WMI thermistor; it also
            // has its own per-tick cache.
            if (sensor == SensorId.CpuSmart) return TryGetLiveCpuSmartTemperature(out temperatureC);

            var physicalIndex = PhysicalSensorIndex(sensor);
            if (physicalIndex >= 0)
            {
                temperatureC = Volatile.Read(ref _physicalSensorCache[physicalIndex]);
                if (temperatureC >= 0) return true;
            }

            temperatureC = -1;
            for (var i = 0; i < _fans.Length; i++)
            {
                if (_fans[i].Sensor != sensor) continue;
                if (TryGetLiveTemperature(_fans[i].Id, out temperatureC) && temperatureC >= 0) return true;
            }
            temperatureC = -1;
            return false;
        }

        /// <summary>
        /// Real GPU silicon core temperature from the last poll tick (NVAPI / AMD ADL user-mode
        /// driver API). Returns false while no vendor API is available; callers show "--".
        /// </summary>
        public bool TryGetLiveGpuCoreTemperature(out int temperatureC)
        {
            temperatureC = Volatile.Read(ref _gpuCoreTempC);
            return temperatureC >= 0;
        }

        /// <summary>
        /// Real CPU package die (DTS) temperature from the last poll tick, when PawnIO is ready.
        /// Returns false while the backend is absent or the read was rejected; callers show "--"
        /// or fall back to the motherboard CPU-zone thermistor.
        /// </summary>
        public bool TryGetLiveCpuCoreTemperature(out int temperatureC)
        {
            temperatureC = Volatile.Read(ref _cpuCoreTempC);
            return temperatureC >= 0;
        }

        /// <summary>
        /// Real temperature of the hottest CPU core from the last poll tick, when PawnIO is
        /// ready. Returns false while the backend is absent or no core could be read; callers
        /// show "--" or fall back to the motherboard CPU-zone thermistor.
        /// </summary>
        public bool TryGetLiveCpuCoreMaxTemperature(out int temperatureC)
        {
            temperatureC = Volatile.Read(ref _cpuCoreMaxTempC);
            return temperatureC >= 0;
        }

        /// <summary>
        /// Live CPU: Smart Zone estimate from the last poll tick. Returns false while no valid
        /// motherboard CPU-zone reading exists; callers show "--". No WMI call, no allocation.
        /// </summary>
        public bool TryGetLiveCpuSmartTemperature(out int temperatureC)
        {
            temperatureC = Volatile.Read(ref _cpuSmartTempC);
            return temperatureC >= 0;
        }

        /// <summary>Current CPU: Smart Zone tuning (validated struct, safe to read from any thread).</summary>
        public CpuSmartTuning CpuSmartTuning
        {
            get { lock (_smartGate) return _cpuSmartTuning; }
        }

        /// <summary>
        /// True while no fan channel is pinned to CPU: Smart Zone but the visible tab still shows
        /// the estimate (THERMALS header / SENSORS row). The dashboards set this from the active
        /// tab so the observer runs only where its value is actually displayed. Defaults to true
        /// so a standalone engine (headless harness, unit tests) keeps the original behaviour.
        /// </summary>
        internal bool TrackCpuSmartWhenUnassigned { get; set; } = true;

        /// <summary>
        /// Read-only observer state for tooltips and diagnostics. Built from the volatile
        /// per-tick cache; no hardware call and no lock is held.
        /// </summary>
        public CpuSmartSnapshot GetCpuSmartSnapshot()
        {
            return new CpuSmartSnapshot(
                Volatile.Read(ref _cpuSmartMbCpuC),
                Volatile.Read(ref _cpuSmartMbCaseC),
                Volatile.Read(ref _cpuSmartLoadPercent),
                Volatile.Read(ref _cpuSmartClockMhz),
                Volatile.Read(ref _cpuSmartBoostC),
                Volatile.Read(ref _cpuSmartTempC),
                CpuSmartTuning.Profile);
        }

        /// <summary>
        /// Applies new observer parameters. The heat state is deliberately preserved: the
        /// queued dt = 0 pass recomputes only the published output with the new tuning.
        /// </summary>
        public void SetCpuSmartTuning(CpuSmartTuning tuning)
        {
            lock (_smartGate) _cpuSmartTuning = tuning;
            _telemetryDirty = true;
            PollAsync(forceUi: true);
        }

        /// <summary>
        /// Advances the CPU: Smart Zone observer by one tick. The motherboard CPU-zone value
        /// comes from the current tick's cache: if no PWM channel sampled it yet, exactly one
        /// WMI read fetches it and marks it sampled so RefreshUnassignedPhysicalSensors never
        /// repeats the call. The case-ambient anchor reuses the per-tick sensor cache the same
        /// way. deltaTime = 0 (immediate UI recompute after a tuning edit or profile click)
        /// keeps the heat state and only refreshes the output.
        /// Returns true when the published estimate changed, or when either sampled anchor
        /// moved: the observer marks both anchors sampled for this tick, so their raw
        /// thermistor change detection cannot live in RefreshUnassignedPhysicalSensors - it
        /// belongs to this result. A physical move the Lead-Lag envelope masks in the
        /// estimate must still feed telemetryChanged for the tray tooltip and TEMP ALERT's
        /// physical fallback.
        /// </summary>
        private bool UpdateCpuSmartCache(double deltaTime, Span<bool> physicalSampled)
        {
            var physicalChanged = false;
            if (!physicalSampled[0])
            {
                // Cached read: in Start() this single sample then serves the SafeEnterManualMode
                // selector and the channel init loop as well; in PollOnce it is either a
                // channel cache hit or the one read RefreshUnassigned would have made anyway.
                if (CachePhysicalSensor(0, ReadTemperatureCached(SensorId.CpuAmbient1)))
                    physicalChanged = true;
                physicalSampled[0] = true;
            }

            // Case-ambient anchor: a channel that already sampled Ambient2 this tick makes
            // this a pure cache hit; otherwise this is the single read that
            // RefreshUnassignedPhysicalSensors would have performed anyway. The anchor counts
            // as sampled even when the read failed (-1): the failing WMI call must not be
            // repeated by RefreshUnassignedPhysicalSensors in this same tick.
            var mbCase = ReadTemperatureCached(SensorId.Ambient2);
            if (mbCase >= 0 && CachePhysicalSensor(1, mbCase)) physicalChanged = true;
            physicalSampled[1] = true;

            var mbCpu = Volatile.Read(ref _physicalSensorCache[0]);
            var previousTemp = Volatile.Read(ref _cpuSmartTempC);
            if (mbCpu < 0)
            {
                // No physical anchor yet: the virtual sensor stays invalid ("--") instead of
                // inventing a temperature without a motherboard reading.
                Volatile.Write(ref _cpuSmartTempC, -1);
                Volatile.Write(ref _cpuSmartMbCpuC, -1);
                Volatile.Write(ref _cpuSmartMbCaseC, -1);
                Volatile.Write(ref _cpuSmartBoostC, 0);
                return previousTemp != -1 || physicalChanged;
            }

            // Native production path: GetSystemTimes first (cheap) and the PDH effective clock
            // only when the load can actually move the estimate. A dt = 0 recompute (tuning
            // edit, profile click, immediate PollOnce(0)) reuses the last published load/clock
            // instead of re-reading either source. Injected test readers keep their original
            // single-call contract.
            double loadRatio;
            double clockMhz;
            double baseMhz;
            if (_useNativeCpuTelemetry)
            {
                var previousClock = Volatile.Read(ref _cpuSmartClockMhz);
                var previousLoad = Volatile.Read(ref _cpuSmartLoadPercent);
                if (deltaTime <= 0 && previousLoad >= 0)
                {
                    // Only the output is recomputed with the new tuning; the heat state and
                    // the published inputs stay exactly as they were.
                    loadRatio = previousLoad / 100.0;
                    clockMhz = previousClock;
                    baseMhz = clockMhz;
                }
                else
                {
                    CpuSmartTuning decisionTuning;
                    lock (_smartGate) decisionTuning = _cpuSmartTuning;
                    loadRatio = NativeTelemetryService.ReadCpuLoadRatio();
                    if (deltaTime > 0 && previousClock >= 0 &&
                        ComputeActiveLoad(NormalizeLoad(loadRatio), decisionTuning) <= 0)
                    {
                        // No load above the deadzone: the power proxy is 0 regardless of the
                        // clock, so the PDH query would only be multiplied by zero. Keep the
                        // last published clock; the SENSORS tab reads it directly when active.
                        clockMhz = previousClock;
                        baseMhz = clockMhz;
                    }
                    else
                    {
                        clockMhz = NativeTelemetryService.ReadEffectiveCpuClockMhz();
                        baseMhz = NativeTelemetryService.ReadBaseNominalClockMhz();
                    }
                }
            }
            else
            {
                (loadRatio, clockMhz, baseMhz) = _cpuTelemetryReader();
            }

            var load = NormalizeLoad(loadRatio);
            var freqRatio = clockMhz > 0 && baseMhz > 0 &&
                            !double.IsNaN(clockMhz) && !double.IsInfinity(clockMhz) &&
                            !double.IsNaN(baseMhz) && !double.IsInfinity(baseMhz)
                ? Math.Clamp(clockMhz / baseMhz, 0.65, 1.30)
                : 1.0;

            CpuSmartTuning tuning;
            double heatState;
            lock (_smartGate)
            {
                tuning = _cpuSmartTuning;

                // Deadzone + power curve: light background load produces no boost at all.
                // A slightly concave load term (default exponent 0.80) gives a 2-4 thread game
                // at 20-35 % total CPU a useful lead, while the small Turbo component adds the
                // real clock headroom above base. At load 1.0 / ratio 1.0 this still equals 1.0,
                // so the Lead-Lag saturation tests stay bit-for-bit identical.
                var activeLoad = ComputeActiveLoad(load, tuning);
                var loadTerm = Math.Pow(activeLoad, tuning.LoadExponent);
                var turboBonus = activeLoad > 0.0 && freqRatio > 1.02
                    ? Math.Min(0.18, (freqRatio - 1.02) * 0.60)
                    : 0.0;
                var powerProxy = Math.Clamp(loadTerm * freqRatio + turboBonus, 0.0, 1.10);

                var dt = Math.Clamp(deltaTime, 0.0, EffectiveMaxDeltaSeconds);
                if (dt > 0 && !(_smartHeatState == 0.0 && powerProxy == 0.0))
                {
                    // Asymmetric RC filter on real elapsed time: rises fast, falls slowly.
                    // The interval-derived limit keeps a slow poll honest (a 5 s tick soaks
                    // 5 s of load) while a post-resume jump cannot flush the whole sleep.
                    // A cold, zero-proxy tick is skipped: the state stays 0.0 without an Exp.
                    // Cooling is adaptive: a lightly excited die (a single 2 s background spike,
                    // heat < 0.45) sheds heat much faster than a fully soaked socket, so the
                    // fall tau scales from 35 % up to the full preset value. Heating is
                    // untouched (RiseTauSec), keeping every sustained-load test unchanged.
                    double tau;
                    if (powerProxy >= _smartHeatState)
                    {
                        tau = tuning.RiseTauSec;
                    }
                    else
                    {
                        var soakRatio = Math.Clamp(_smartHeatState / 0.45, 0.0, 1.0);
                        tau = Math.Max(2.0, tuning.FallTauSec * (0.35 + 0.65 * soakRatio));
                    }
                    var alpha = 1.0 - Math.Exp(-dt / Math.Max(0.5, tau));
                    _smartHeatState = Math.Clamp(
                        _smartHeatState + alpha * (powerProxy - _smartHeatState), 0.0, 1.0);
                }
                // dt == 0 keeps the heat state; only the output is recomputed below.

                heatState = _smartHeatState;
            }

            // Lead-Lag envelope instead of an additive offset (Prime95 166 W finding): when the
            // socket thermistor is already heat-soaked (e.g. 64 C at a 31 C case), adding the
            // full boost on top double-counted the heat. The un-soaked anchor treats only the
            // part of the board reading above case+5 as pre-heated, so the estimate keeps its
            // instant lead on a cold start but never stacks a second offset on a soaked board.
            var anchor = mbCase >= 0
                ? Math.Min((double)mbCpu, mbCase + 5.0)
                : Math.Min((double)mbCpu, 36.0);
            var headroomFactor = 1.0 - Math.Clamp((anchor - 38.0) / 35.0, 0.0, 0.40);
            var virtualTemp = anchor + heatState * tuning.MaxBoostC * headroomFactor;
            var targetTemp = (int)Math.Round(Math.Max(mbCpu, virtualTemp), MidpointRounding.AwayFromZero);
            var smartTempC = Math.Clamp(targetTemp, mbCpu, 100);
            var effectiveBoostC = smartTempC - mbCpu;

            Volatile.Write(ref _cpuSmartMbCpuC, mbCpu);
            Volatile.Write(ref _cpuSmartMbCaseC, mbCase);
            Volatile.Write(ref _cpuSmartLoadPercent,
                (int)Math.Round(load * 100.0, MidpointRounding.AwayFromZero));
            Volatile.Write(ref _cpuSmartClockMhz,
                clockMhz > 0 && !double.IsNaN(clockMhz) && !double.IsInfinity(clockMhz)
                    ? (int)Math.Round(clockMhz, MidpointRounding.AwayFromZero)
                    : -1);
            Volatile.Write(ref _cpuSmartBoostC, effectiveBoostC);
            Volatile.Write(ref _cpuSmartTempC, smartTempC);
            return smartTempC != previousTemp || physicalChanged;
        }

        /// <summary>Clamps a raw load ratio into [0, 1]; NaN / infinity become hard zero.</summary>
        private static double NormalizeLoad(double loadRatio)
            => double.IsNaN(loadRatio) || double.IsInfinity(loadRatio)
                ? 0.0
                : Math.Clamp(loadRatio, 0.0, 1.0);

        /// <summary>
        /// Deadzone + normalized active load. Shared by the pre-read decision (skip the PDH
        /// clock read when it would only be multiplied by zero) and the RC filter below, so
        /// both always use the exact same power curve.
        /// </summary>
        private static double ComputeActiveLoad(double load, CpuSmartTuning tuning)
        {
            var deadzone = tuning.DeadzonePercent / 100.0;
            return deadzone >= 0.99 ? 0.0 : Math.Max(0.0, (load - deadzone) / (1.0 - deadzone));
        }

        /// <summary>
        /// One vendor-API read per poll tick, regardless of fan assignments, so the header strip,
        /// TEMP ALERT, the SENSORS table and the tray tooltip always see the real GPU die.
        /// Returns true when the cached value changed, so a tray tick with every fan channel
        /// sitting on a stable sensor or a FIXED duty can still feed PollingUpdated.
        /// </summary>
        private bool UpdateGpuCoreCache()
        {
            if (_gpuTemp == null) return false;
            var value = _gpuTemp.ReadCoreTemperatureC();
            var rounded = double.IsNaN(value) || double.IsInfinity(value) ||
                          value < -10 || value > 130
                ? -1
                : (int)Math.Round(value, MidpointRounding.AwayFromZero);
            var changed = rounded != Volatile.Read(ref _gpuCoreTempC);
            Volatile.Write(ref _gpuCoreTempC, rounded);
            return changed;
        }

        /// <summary>
        /// One PawnIO DTS read per poll tick, so the THERMALS header, TEMP ALERT, the tray
        /// tooltip and any CPU-Core-driven fan curve all see the real CPU package die. Returns
        /// true when the cached value changed. Values are clamped to a plausible 0..125 °C
        /// envelope; anything outside it (or a rejected read) leaves the cache at -1.
        /// </summary>
        private bool UpdateCpuCoreCache()
        {
            if (_pawnIo == null) return false;

            var value = -1;
            if (_pawnIo.IsReady && _pawnIo.TryReadPackageDieTemperature(out var die) &&
                die >= 0 && die <= 125)
            {
                value = die;
            }

            var changed = value != Volatile.Read(ref _cpuCoreTempC);
            Volatile.Write(ref _cpuCoreTempC, value);
            return changed;
        }

        /// <summary>
        /// One read of the hottest CPU core (per-core DTS via PawnIO) per poll tick, with the same
        /// 0..125 °C plausibility envelope as the package die. Returns true when the cached value
        /// changed. A rejected read leaves the cache at -1 so the safe fallbacks stay in charge.
        /// </summary>
        private bool UpdateCpuCoreMaxCache()
        {
            if (_pawnIo == null) return false;

            var value = -1;
            if (_pawnIo.IsReady && _pawnIo.TryReadCoreMaxTemperature(out var coreMax) &&
                coreMax >= 0 && coreMax <= 125)
            {
                value = coreMax;
            }

            var changed = value != Volatile.Read(ref _cpuCoreMaxTempC);
            Volatile.Write(ref _cpuCoreMaxTempC, value);
            return changed;
        }

        private static int PhysicalSensorIndex(SensorId sensor)
        {
            for (var i = 0; i < PhysicalSensors.Length; i++)
                if (PhysicalSensors[i] == sensor) return i;
            return -1;
        }

        /// <summary>
        /// Publishes one thermistor into the persistent cache. Returns true when the value
        /// actually changed, so callers that keep no other telemetry can still mark the pass
        /// as changed and let PollingUpdated reach the alert services and the tray tooltip.
        /// </summary>
        private bool CachePhysicalSensor(int index, int temperatureC)
        {
            if (index < 0) return false;
            var changed = temperatureC != Volatile.Read(ref _physicalSensorCache[index]);
            if (changed) Volatile.Write(ref _physicalSensorCache[index], temperatureC);
            return changed;
        }

        /// <summary>
        /// Reads only the motherboard sensors no channel already sampled in this pass. The WMI
        /// session/instance is cached by the hardware service, so this is one light method call
        /// per unassigned sensor - no new timer, thread, session or per-tick allocation.
        /// Returns true when any of the cached thermistor values changed.
        /// </summary>
        private bool RefreshUnassignedPhysicalSensors(Span<bool> sampledByChannel)
        {
            var changed = false;
            for (var i = 0; i < PhysicalSensors.Length; i++)
            {
                if (sampledByChannel[i]) continue;
                if (CachePhysicalSensor(i, ReadTemperatureSafe(PhysicalSensors[i]))) changed = true;
            }
            return changed;
        }

        /// <summary>
        /// True when any channel is pinned to the virtual CPU: Smart Zone sensor. In tray mode
        /// the observer (GetSystemTimes + PDH clock) only has to run for those consumers.
        /// </summary>
        private bool AnyFanAssignedToCpuSmart()
        {
            for (var i = 0; i < _poll.Length; i++)
                if (_poll[i].Sensor == SensorId.CpuSmart) return true;
            return false;
        }

        /// <summary>
        /// Latest filtered tachometer value for the SENSORS tab and its TXT report. Reads the
        /// worker snapshot directly so the UI publish throttle and tray mode cannot hide it.
        /// Returns false while the filter is off or no valid sample exists; the caller then uses
        /// the raw WMI reading. No allocation and no WMI call on the SENSORS refresh path.
        /// </summary>
        public bool TryGetFilteredRpm(FanId id, out int rpm)
        {
            rpm = -1;
            // The checkbox edits _fans immediately; the worker's _poll snapshot can lag by one
            // interval. Use the authoritative config so SENSORS follows a live toggle at once.
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null || !fan.RpmFilterEnabled) return false;
            }

            lock (_stateGate)
            {
                for (var i = 0; i < _poll.Length; i++)
                {
                    var channel = _poll[i];
                    if (channel.Id != id) continue;
                    var value = channel.WorkerTelemetry.Rpm;
                    if (value < 0) return false;
                    rpm = value;
                    return true;
                }
            }
            return false;
        }

        private FanConfig FindFan(FanId id)
        {
            for (var i = 0; i < _fans.Length; i++)
                if (_fans[i].Id == id) return _fans[i];
            return null;
        }

        public FanConfig Get(FanId id)
        {
            lock (_gate) return FindFan(id);
        }

        /// <summary>
        /// Synchronous start of manual PWM control (application startup, tests). Waits for a mode
        /// switch that may still be in flight, then runs the same logic as the asynchronous path.
        /// </summary>
        public void Start()
        {
            if (!TryEnterModeGate()) return;
            try
            {
                StartUnderGate(StopWorkerSync).GetAwaiter().GetResult();
            }
            finally
            {
                ReleaseModeGate();
            }
        }

        /// <summary>
        /// The mandatory manual-PWM start sequence, unchanged: it pre-loads every channel through
        /// <c>SafeEnterManualMode</c> (which writes the targets 0x32 / 0x36 / 0x3A before the
        /// 0x00000201 unlock), seeds the channels and starts the poll worker.
        /// Caller holds <see cref="_modeGate"/>; nothing in here re-enters that gate.
        /// </summary>
        private void StartCore()
        {
            // Start re-reads everything directly: drop stale per-tick cache entries from the
            // previous session/tick so the smart prime below sees fresh case-ambient data.
            for (var i = 0; i < _tempCacheValid.Length; i++) _tempCacheValid[i] = false;

            // CPU: Smart Zone restarts cold (heat state 0) and is primed once before the
            // channels initialize, so a channel assigned to the virtual sensor evaluates from
            // a real estimate instead of a stale or invalid value. The prime samples the
            // CPU-zone thermistor once; the array (not a span) can be shared with the two
            // closures below, so the selector and the channel loop reuse that same read
            // instead of re-querying WMI per fan.
            var physicalSampled = new bool[PhysicalSensors.Length];
            lock (_smartGate) _smartHeatState = 0;
            UpdateCpuSmartCache(0, physicalSampled);

            // Mandatory sequence: pre-load all channels, then unlock manual PWM mode.
            lock (_gate)
            {
                _hw.SafeEnterManualMode(_fans, f => f.Mode == FanControlMode.Fixed
                    ? f.FixedPwm
                    : f.Evaluate(ReadTemperatureCached(f.Sensor, physicalSampled)));
            }

            // Seed each channel with the actual duty so a warm PC never ramps from 0%.
            // Reuse every channel reading for the physical-sensor cache; only sensors no fan
            // reads get an extra call before StartWorker() publishes the first telemetry.
            // (physicalSampled was primed above: sensors 0 and 1 are already marked sampled.)
            for (var i = 0; i < _fans.Length; i++)
            {
                lock (_gate) _poll[i].CopyFrom(_fans[i]);
                var fan = _poll[i];
                var temp = ReadTemperatureCached(fan.Sensor, physicalSampled);
                var physicalIndex = PhysicalSensorIndex(fan.Sensor);
                if (physicalIndex >= 0)
                {
                    CachePhysicalSensor(physicalIndex, temp);
                    physicalSampled[physicalIndex] = true;
                }
                var duty = _hw.GetFanPwm(fan.Id);
                var initial = duty == uint.MaxValue
                    ? (fan.Mode == FanControlMode.Fixed ? fan.FixedPwm : fan.EvaluateTarget(temp < 0 ? 0 : temp))
                    : (int)duty;
                fan.Channel.Initialize(initial, temp);
                _lastWriteTicks[i] = Stopwatch.GetTimestamp();

                lock (_stateGate)
                {
                    fan.WorkerTelemetry.TemperatureC = temp;
                    fan.WorkerTelemetry.PwmPercent = duty == uint.MaxValue ? -1 : (int)duty;
                }
            }
            RefreshUnassignedPhysicalSensors(physicalSampled);

            // Seed the binary pump state immediately so the header never opens on a stale OFF
            // before the first background poll (the polling interval is at least two seconds).
            if (RefreshPumpStatus())
            {
                _telemetryDirty = true;
                PublishTelemetryUi();
            }

            // One-time priming the loop's first tick used to duplicate: the real GPU core
            // cache (header strip, SENSORS, TEMP ALERT and the tray tooltip all read it from
            // the very first second) and the boost-state reconciliation with deltaTime = 0.
            // The loop now waits for the first interval, so Start() owns the complete pass.
            UpdateGpuCoreCache();
            UpdateCpuCoreCache();
            UpdateCpuCoreMaxCache();
            // StartCore() already holds the mode gate, so the boost transition below may write.
            UpdateBoost(0, modeGateHeld: true);

            StartWorker();
            // The start sequence just re-armed manual PWM (pre-load, then unlock), so a resume
            // that arrived while this start was in flight is served: nothing is left to re-run.
            // Cleared last, once the worker exists again, so no late resume can re-arm it.
            _resumeRearmPending = false;
            _log.Info($"Fan engine started ({PollIntervalMs} ms polling, {_fans.Length} channels, " +
                      "delta-time slew rate, full 0-100% PWM).");
        }

        /// <summary>
        /// S3/S4 can reset the Super I/O fan-mode register to BIOS AUTO while the engine still
        /// believes it owns manual PWM. Re-run the mandatory pre-load / unlock sequence with the
        /// current targets, then force a fresh readback so neither tab keeps a stale duty.
        /// </summary>
        private void OnSessionResumed(object sender, EventArgs e)
        {
            // Air-cooled pump guard and other subscribers re-arm their "ever seen" state after
            // _WAK: a pump that was off through sleep must not be treated as a pre-existing failure.
            SessionResumed?.Invoke(this, EventArgs.Empty);

            if (!_hw.IsAvailable) return;
            if (!IsRunning)
            {
                // No live worker: a mode switch is exchanging it (or the engine is stopped). The
                // re-arm is deferred to the next tick that runs with a worker; StartCore clears it.
                _resumeRearmPending = true;
                return;
            }
            // The pre-sleep heat estimate is stale after S3/S4: keep at most a quarter of it so
            // a resumed session does not hold CPU: Smart Zone curves high on pre-sleep load.
            lock (_smartGate) _smartHeatState = Math.Min(_smartHeatState, 0.25);
            // A plain BIOS AUTO session is intentionally idle; only live manual control (including
            // a boost that suspended BIOS AUTO) must reclaim the PWM registers.
            if (_biosAuto && !IsEffectiveBoostActive) return;

            try
            {
                if (RearmManualPwmAfterResume())
                {
                    PollAsync(forceUi: true);
                    RefreshUi();
                }
                else
                {
                    // A mode switch holds the gate: the next tick retries (TryRunPendingResumeRearm).
                    _resumeRearmPending = true;
                }
            }
            catch (Exception ex)
            {
                LogResumeRearmFailed(ex);
            }
        }

        /// <summary>
        /// Re-claims the PWM registers after S3/S4 with the mandatory pre-load / unlock sequence
        /// (the former inline body of the resume handler). It takes the mode gate without ever
        /// waiting for it - a mode switch may hold the gate while it exchanges the poll worker -
        /// and returns false when the gate is busy, so the caller can defer the work.
        /// </summary>
        private bool RearmManualPwmAfterResume()
        {
            if (!TryEnterModeGateNonBlocking()) return false;
            try
            {
                // Invalidate the cached temperatures so the re-arm uses post-resume readings.
                for (var i = 0; i < _tempCacheValid.Length; i++) _tempCacheValid[i] = false;

                var preload = new Dictionary<FanId, int>(_fans.Length);
                for (var i = 0; i < _fans.Length; i++)
                    preload[_fans[i].Id] = ResumePreloadPwm(_fans[i]);

                lock (_gate)
                    _hw.SafeEnterManualMode(_fans, f =>
                        preload.TryGetValue(f.Id, out var pwm) ? pwm : 30);

                var now = Stopwatch.GetTimestamp();
                for (var i = 0; i < _poll.Length; i++)
                {
                    if (preload.TryGetValue(_poll[i].Id, out var pwm)) _poll[i].Channel.MarkWritten(pwm);
                    _lastWriteTicks[i] = now;
                }

                _log.Info("System resume (_WAK): manual PWM re-armed - all targets pre-loaded " +
                          "before the 0x00000201 unlock, write timers reset.");
                return true;
            }
            finally
            {
                ReleaseModeGate();
            }
        }

        /// <summary>
        /// Runs the resume re-arm that had to be deferred because a mode switch held the mode gate
        /// or was exchanging the poll worker. Called by the poll tick before its pass, i.e. never
        /// while the poll semaphore or the mode gate is held.
        /// </summary>
        internal void TryRunPendingResumeRearm()
        {
            if (!_resumeRearmPending) return;

            // A plain BIOS AUTO session owns no PWM registers: there is nothing to re-arm.
            if (_biosAuto && !IsEffectiveBoostActive)
            {
                _resumeRearmPending = false;
                return;
            }

            try
            {
                // Still busy: keep the flag, the next tick retries.
                if (!RearmManualPwmAfterResume()) return;
                _resumeRearmPending = false;
                _forceUiRequested = 1;
            }
            catch (Exception ex)
            {
                _resumeRearmPending = false;
                LogResumeRearmFailed(ex);
            }
        }

        private void LogResumeRearmFailed(Exception ex)
            => _log.Error($"Resume PWM re-arm failed: {ex.Message}");

        /// <summary>Current duty used to pre-load a channel before re-entering Manual Mode.</summary>
        private int ResumePreloadPwm(FanConfig fan)
        {
            var last = _channels.TryGetValue(fan.Id, out var channel) ? channel.LastWrittenPwm : -1;
            if (last >= 0) return Math.Clamp(last, 0, 100);
            // Cached read: several channels share one sensor, so the resume sequence samples
            // each thermistor at most once instead of once per fan.
            var temperature = ReadTemperatureCached(fan.Sensor);
            return fan.Mode == FanControlMode.Fixed
                ? Math.Clamp(fan.FixedPwm, 0, 100)
                : Math.Clamp(fan.Evaluate(temperature < 0 ? 0 : temperature), 0, 100);
        }

        /// <summary>
        /// Takes the mode gate for a synchronous caller (Start / Stop / SetBiosAuto). False once the
        /// engine is disposed, which turns a late call into a harmless no-op instead of an exception.
        /// </summary>
        private bool TryEnterModeGate()
        {
            if (_disposed) return false;
            try
            {
                _modeGate.Wait();
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            // Dispose() marks the engine while it holds the gate: a caller that was already
            // waiting when the gate changed hands must not reach the hardware any more.
            if (_disposed)
            {
                ReleaseModeGate();
                return false;
            }
            return true;
        }

        /// <summary>
        /// Tries to take the mode gate without waiting. For the poll worker and the resume handler
        /// only: they must never block on the gate, because a mode switch holds it while waiting
        /// for exactly that worker to finish.
        /// </summary>
        private bool TryEnterModeGateNonBlocking()
        {
            if (_disposed) return false;
            try
            {
                if (!_modeGate.Wait(0)) return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            if (_disposed)
            {
                ReleaseModeGate();
                return false;
            }
            return true;
        }

        /// <summary>
        /// Releases the mode gate. A gate that Dispose() released in the meantime is not an error:
        /// the caller then simply held the last reference to a disposed engine.
        /// </summary>
        private void ReleaseModeGate()
        {
            try
            {
                _modeGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Dispose() ran between acquiring the gate and releasing it.
            }
        }

        /// <summary>
        /// One global switch: BIOS AUTO releases PWM control to firmware but keeps the polling
        /// worker alive, so tiles continue to show live temperature/RPM/duty values.
        /// Synchronous entry point (tests, non-UI callers): waits for a mode switch in flight and
        /// blocks until the switch, including the worker stop, is complete.
        /// </summary>
        public void SetBiosAuto(bool enabled)
        {
            if (!TryEnterModeGate()) return;
            try
            {
                SetBiosAutoUnderGate(enabled, StopWorkerSync).GetAwaiter().GetResult();
            }
            finally
            {
                ReleaseModeGate();
            }
        }

        /// <summary>
        /// The same switch for the UI thread (K-22). Waiting for the gate, waiting for the poll
        /// worker and the WMI mode writes (<c>RestoreBiosAuto</c> 0x00000101, or the manual-mode
        /// start sequence through <see cref="StartCore"/>) all happen off the caller's thread, so
        /// a click never blocks the UI. The switching logic is the one shared with the synchronous
        /// entry point (<see cref="SetBiosAutoUnderGate"/>).
        /// </summary>
        public async Task SetBiosAutoAsync(bool enabled)
        {
            if (_disposed) return;
            try
            {
                await _modeGate.WaitAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            try
            {
                // Dispose() marks the engine while it holds the gate: a switch that was queued
                // behind the shutdown ends here, without any hardware work.
                if (_disposed) return;

                // The thread-pool hop matters: WaitAsync completes synchronously when the gate is
                // free, and the hardware work must not run on the caller's (UI) thread then either.
                await Task.Run(() => SetBiosAutoUnderGate(enabled, StopWorkerAsync)).ConfigureAwait(false);
            }
            finally
            {
                ReleaseModeGate();
            }
        }

        /// <summary>
        /// Start logic including its guards, for a caller that already holds <see cref="_modeGate"/>.
        /// <paramref name="stopWorker"/> stops the poll worker the caller's way: blocking or awaited.
        /// </summary>
        private async Task StartUnderGate(Func<Task> stopWorker)
        {
            if (_biosAuto)
            {
                // Leaving BIOS AUTO is a mode switch, not a plain start.
                await SetBiosAutoUnderGate(false, stopWorker).ConfigureAwait(false);
                return;
            }
            if (IsRunning || !_hw.IsAvailable) return;
            StartCore();
        }

        /// <summary>
        /// The complete MANUAL PWM / BIOS AUTO switching logic, shared by the synchronous and the
        /// asynchronous entry point. Caller holds <see cref="_modeGate"/>.
        /// </summary>
        private async Task SetBiosAutoUnderGate(bool enabled, Func<Task> stopWorker)
        {
            if (enabled)
            {
                if (_biosAuto && IsRunning) return;
                await stopWorker().ConfigureAwait(false);
                _biosAuto = true;
                // A boost request outranks the mode switch: the Super I/O stays in Manual Mode
                // until both boost sources are released, then BIOS AUTO is restored cleanly.
                _biosAutoSuspendedForBoost = IsEffectiveBoostActive;
                if (_hw.IsAvailable && !_biosAutoSuspendedForBoost) _hw.RestoreBiosAuto(AllFanIds);
                StartWorker();
                _log.Info(_biosAutoSuspendedForBoost
                    ? "BIOS AUTO requested - live sensors continue while EMERGENCY BOOST suspends PWM ownership."
                    : "BIOS AUTO telemetry mode - live sensors without PWM writes.");
                return;
            }

            if (!_biosAuto)
            {
                await StartUnderGate(stopWorker).ConfigureAwait(false);
                return;
            }

            await stopWorker().ConfigureAwait(false);
            _biosAuto = false;
            await StartUnderGate(stopWorker).ConfigureAwait(false);
        }

        private void StartWorker()
        {
            if (IsRunning || !_hw.IsAvailable) return;
            _cts = new CancellationTokenSource();
            lock (_timeGate) _lastTickTimestamp = Stopwatch.GetTimestamp();
            _lastUiPublishTicks = Stopwatch.GetTimestamp();
            _telemetryDirty = true;
            _worker = Task.Run(() => LoopAsync(_cts.Token));
        }

        private void StopWorker()
        {
            _cts?.Cancel();
            try { _worker?.Wait(TimeSpan.FromSeconds(3)); } catch { /* ignored on shutdown */ }
            _worker = null;
            // Strictly after the worker finished: the token had to stay usable for the whole
            // loop, so the CTS can only be released here.
            _cts?.Dispose();
            _cts = null;
        }

        /// <summary>Blocking worker stop for the synchronous entry points; see <see cref="SetBiosAutoUnderGate"/>.</summary>
        private Task StopWorkerSync()
        {
            StopWorker();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Asynchronous counterpart of <see cref="StopWorker"/>: cancels the worker and awaits its
        /// completion without blocking any thread (the UI thread in particular), then releases the
        /// worker bookkeeping - also after a timeout or when the worker faulted, exactly like the
        /// blocking variant. Caller holds <see cref="_modeGate"/>.
        /// </summary>
        private async Task StopWorkerAsync()
        {
            var worker = _worker;
            var cts = _cts;
            cts?.Cancel();
            if (worker != null)
            {
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch
                {
                    // Timed out, cancelled or faulted: release the bookkeeping anyway, as StopWorker does.
                }
            }
            _worker = null;
            // Strictly after the worker finished: the token had to stay usable for the whole
            // loop, so the CTS can only be released here.
            cts?.Dispose();
            _cts = null;
        }

        /// <summary>
        /// Stops the engine. Synchronized with the mode gate (K-22), so a mode switch that is still
        /// in flight finishes first and neither the worker stop nor the BIOS AUTO restore
        /// (0x00000101) can interleave with it.
        /// </summary>
        public void Stop(bool restoreAuto = true)
        {
            if (!TryEnterModeGate()) return;
            try
            {
                StopCore(restoreAuto);
            }
            finally
            {
                ReleaseModeGate();
            }
        }

        /// <summary>
        /// The engine stop itself, for a caller that already holds <see cref="_modeGate"/>
        /// (<see cref="Stop"/> and <see cref="Dispose"/>). The "Fan engine stopped." entry is
        /// written once per shutdown: Dispose() stops again right after ExitTool's Stop().
        /// </summary>
        private void StopCore(bool restoreAuto)
        {
            var wasRunning = IsRunning;
            StopWorker();
            _manualBoostActive = false;
            _alertBoostActive = false;
            _biosAutoSuspendedForBoost = false;
            _biosAuto = false;
            // Without a worker there is no resume re-arm left to defer.
            _resumeRearmPending = false;
            if (restoreAuto && _hw.IsAvailable) _hw.RestoreBiosAuto(AllFanIds);
            if (wasRunning)
                _log.Info("Fan engine stopped.");
        }

        private async Task LoopAsync(CancellationToken token)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(1, PollIntervalMs)));
            // Start() has already performed the complete first pass synchronously (sensors,
            // channel seeding, GPU core, pump status); the loop begins at the first interval
            // instead of repeating all those reads in the same millisecond.
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(token)) break;
                    Tick();
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
            }
        }

        private void Tick()
        {
            var deltaTime = NextDelta();
            // A forced UI request that arrived mid-pass (while _pollRequested was already set)
            // is consumed here so the very next periodic pass still publishes the UI at once.
            // The deferred resume re-arm runs before the pass: it takes the mode gate (never
            // waiting for it) while no other engine lock is held.
            try
            {
                TryRunPendingResumeRearm();
                PollOnce(deltaTime, ConsumeForceUiRequest());
            }
            catch (Exception ex) { _log.Error($"Fan poll failed: {ex.Message}"); }
        }

        /// <summary>
        /// Real elapsed time between ticks, clamped so sleep/hibernation wake-up cannot skip
        /// the whole smoothing ramp. The clamp follows the configured interval: a normal tick
        /// integrates in full while a huge post-resume jump is cut to 125 % of the interval.
        /// </summary>
        private double NextDelta()
        {
            lock (_timeGate)
            {
                var deltaTime = Stopwatch.GetElapsedTime(_lastTickTimestamp).TotalSeconds;
                _lastTickTimestamp = Stopwatch.GetTimestamp();
                return Math.Clamp(deltaTime, 0, EffectiveMaxDeltaSeconds);
            }
        }

        private int ReadTemperatureSafe(SensorId id)
        {
            var value = _hw.GetTemperature(id);
            return value == uint.MaxValue ? -1 : (int)value;
        }

        /// <summary>
        /// Resolves physical WMI sensors, the virtual MAX source, the virtual CPU: Smart Zone
        /// observer, the driver-API GPU core and the reserved drive sensors. Legacy 0x01 / 0x03
        /// / 0x06 IDs always take the original WMI path; virtual IDs never reach WMI.
        /// The sampled-span overload lets the MAX source mark the three thermistors it just
        /// read so the same tick never samples them a second time.
        /// </summary>
        private int ReadTemperature(SensorId id) => ReadTemperature(id, default);

        private int ReadTemperature(SensorId id, Span<bool> physicalSampled)
        {
            if (id == SensorId.CpuSmart)
            {
                // Per-tick observer cache; refreshed by UpdateCpuSmartCache in Start/PollOnce.
                // A cold value of -1 simply means "not available yet".
                return Volatile.Read(ref _cpuSmartTempC);
            }

            if (id == SensorId.CpuCore)
            {
                // Real CPU package die (DTS via PawnIO), from the per-tick cache. A cold or
                // rejected read (-1, e.g. PawnIO stopped/uninstalled) must never drive a fan to
                // minimum duty, so a channel pinned to CPU Core safely falls back to the
                // motherboard CPU-zone thermistor until the backend is ready again.
                var cpuCore = Volatile.Read(ref _cpuCoreTempC);
                if (cpuCore >= 0) return cpuCore;
                return ReadTemperatureCached(SensorId.CpuAmbient1, physicalSampled);
            }

            if (id == SensorId.CpuCoreMax)
            {
                // Hottest CPU core (per-core DTS via PawnIO): same rule as the package die. A
                // cold or rejected read (-1) must never drive a fan to minimum duty, so the
                // channel falls back to the motherboard CPU-zone thermistor until the backend
                // is ready again.
                var cpuCoreMax = Volatile.Read(ref _cpuCoreMaxTempC);
                if (cpuCoreMax >= 0) return cpuCoreMax;
                return ReadTemperatureCached(SensorId.CpuAmbient1, physicalSampled);
            }

            if (id == SensorId.GpuCore)
            {
                // Prefer the per-tick cache; a cold start falls back to one direct read.
                var cached = Volatile.Read(ref _gpuCoreTempC);
                if (cached >= 0) return cached;
                UpdateGpuCoreCache();
                return Volatile.Read(ref _gpuCoreTempC);
            }

            if (id == SensorId.MaxAll)
            {
                var max = -1;
                for (var i = 0; i < PhysicalSensors.Length; i++)
                {
                    // Cached reads keep MAX at one WMI sample per thermistor per tick. The
                    // persistent cache and the sampled flags are updated here, so
                    // RefreshUnassignedPhysicalSensors never repeats these three reads.
                    var value = ReadTemperatureCached(PhysicalSensors[i], physicalSampled);
                    CachePhysicalSensor(i, value);
                    if (physicalSampled.Length > i) physicalSampled[i] = true;
                    if (value > max) max = value;
                }
                // The real GPU core is a full citizen of MAX: TEMP ALERT and MAX-driven curves
                // must react to the graphics die, not only to motherboard thermistors.
                if (TryGetLiveGpuCoreTemperature(out var gpuCore) && gpuCore > max) max = gpuCore;
                // The real CPU package die is a full citizen of MAX as well, but only when the
                // backend is ready (a -1 fallback must not water down the other readings).
                if (TryGetLiveCpuCoreTemperature(out var cpuCore) && cpuCore > max) max = cpuCore;
                // The hottest CPU core is a full citizen of MAX as well, only when the backend
                // is ready (a -1 fallback must not water down the other readings).
                if (TryGetLiveCpuCoreMaxTemperature(out var cpuCoreMax) && cpuCoreMax > max) max = cpuCoreMax;
                var readings = _storage?.CachedReadings;
                if (readings != null)
                {
                    for (var i = 0; i < readings.Count; i++)
                    {
                        var reading = readings[i];
                        if (reading == null || double.IsNaN(reading.TemperatureC)) continue;
                        var value = (int)Math.Round(reading.TemperatureC, MidpointRounding.AwayFromZero);
                        if (value > max) max = value;
                    }
                }
                return max;
            }

            var driveIndex = id.DriveIndex();
            if (driveIndex >= 0)
            {
                var readings = _storage?.CachedReadings;
                if (readings != null)
                {
                    for (var i = 0; i < readings.Count; i++)
                    {
                        var reading = readings[i];
                        if (reading == null || reading.Index != driveIndex ||
                            double.IsNaN(reading.TemperatureC)) continue;
                        return (int)Math.Round(reading.TemperatureC, MidpointRounding.AwayFromZero);
                    }
                }
                return -1;
            }

            return ReadTemperatureSafe(id);
        }

        /// <summary>One read per distinct sensor per poll, independent of fan count.</summary>
        private int ReadTemperatureCached(SensorId id) => ReadTemperatureCached(id, default);

        private int ReadTemperatureCached(SensorId id, Span<bool> physicalSampled)
        {
            for (var i = 0; i < _tempCacheValid.Length; i++)
                if (_tempCacheValid[i] && _tempCacheIds[i] == id) return _tempCacheValues[i];

            var value = ReadTemperature(id, physicalSampled);
            for (var i = 0; i < _tempCacheValid.Length; i++)
            {
                if (_tempCacheValid[i]) continue;
                _tempCacheValid[i] = true;
                _tempCacheIds[i] = id;
                _tempCacheValues[i] = value;
                return value;
            }
            return value;
        }

        /// <summary>
        /// One throttled storage pass per poll tick: drive-based curves, MAX / All and TEMP
        /// ALERT must see a heating NVMe drive even while the SENSORS tab is closed or the
        /// whole window sits in the tray (SensorService.Refresh is skipped in both states).
        /// StorageTemperatureService.Read() performs at most one IOCTL pass per five seconds
        /// and never issues the temperature IOCTL to rotating media, so an extra call per tick
        /// costs nothing between those windows. Returns true when any published drive value
        /// changed since the previous pass; the compare is one integer per reading and the
        /// immutable snapshots are owned by the service, so nothing is allocated here.
        /// </summary>
        private bool ReadStorageTemperatures()
        {
            var readings = _storage?.Read();
            if (readings == null) return false;

            var changed = false;
            if (!_storagePrimed)
            {
                // First pass: any published drive row is news for MAX curves, TEMP ALERT and
                // the tray tooltip, even when every slot already holds the same rounded value.
                _storagePrimed = true;
                changed = readings.Count > 0;
            }

            for (var i = 0; i < readings.Count; i++)
            {
                var reading = readings[i];
                // Physical drive numbers are stable: index the compare by the drive, not by
                // the row, so an appended or reordered snapshot still maps the same device.
                var slot = reading == null ? -1 : reading.Index;
                if (slot < 0 || slot >= _lastDriveTempsC.Length) continue;
                var value = reading.TemperatureC;
                var rounded = double.IsNaN(value) || double.IsInfinity(value)
                    ? -1
                    : (int)Math.Round(value, MidpointRounding.AwayFromZero);
                if (rounded == _lastDriveTempsC[slot]) continue;
                _lastDriveTempsC[slot] = rounded;
                changed = true;
            }
            return changed;
        }

        /// <summary>
        /// Emergency cooling is a time-based PWM floor, not an instant duty write. Manual and
        /// TEMP ALERT requests are independent, but they share one ramp. While either request is
        /// active, a logical BIOS AUTO session is temporarily suspended with the mandatory
        /// pre-load/Manual-Mode sequence so the Super I/O actually accepts the PWM writes.
        ///
        /// K-22b: the two branches that write the fan mode (suspending BIOS AUTO for a boost, and
        /// restoring it afterwards) run under the mode gate, like every other fan-mode write in
        /// this class. The poll worker takes the gate without waiting - a mode switch holds it
        /// while waiting for exactly this worker - and skips the whole transition when the gate is
        /// busy; the next tick retries, because the conditions come from the live state.
        /// </summary>
        private void UpdateBoost(double deltaTime, bool modeGateHeld = false)
        {
            var effective = IsEffectiveBoostActive;

            // Leaving BIOS AUTO intentionally while boost was overriding it keeps the existing
            // manual PWM ownership; the suspension no longer needs a restoration.
            if (_biosAutoSuspendedForBoost && !_biosAuto)
            {
                _biosAutoSuspendedForBoost = false;
                _log.Info("EMERGENCY BOOST manual ownership retained after BIOS AUTO was switched off.");
                _telemetryDirty = true;
            }

            var suspendForBoost = effective && _biosAuto && !_biosAutoSuspendedForBoost;
            var releaseFromBoost = !effective && _biosAutoSuspendedForBoost;
            if (suspendForBoost || releaseFromBoost)
            {
                if (!modeGateHeld && !TryEnterModeGateNonBlocking())
                {
                    // A mode switch holds the gate: no write and no ramp change in this pass.
                    return;
                }
                try
                {
                    if (suspendForBoost)
                    {
                        _biosAutoSuspendedForBoost = true;
                        if (_hw.IsAvailable)
                        {
                            lock (_gate)
                                _hw.SafeEnterManualMode(_fans, BoostPreloadPwm);
                        }
                        _log.Info("EMERGENCY BOOST temporarily suspended BIOS AUTO - PWM targets pre-loaded " +
                                  "before Manual Mode unlock (0x00000201).");
                    }
                    else
                    {
                        _biosAutoSuspendedForBoost = false;
                        if (_hw.IsAvailable) _hw.RestoreBiosAuto(AllFanIds);
                        _log.Info("EMERGENCY BOOST released - BIOS AUTO mode (0x00000101) restored.");
                    }
                    _telemetryDirty = true;
                }
                finally
                {
                    if (!modeGateHeld) ReleaseModeGate();
                }
            }

            var previous = _boostLevel;
            // A suspended BIOS AUTO session still accepts the ramp; a true idle BIOS AUTO
            // session never ramps and adds no extra hardware work to the poll loop.
            var target = effective && IsRunning ? 100.0 : 0.0;
            // Interval-derived limit: a 5 s poll ramps 5 s worth of boost, a post-resume jump
            // collapses to 125 % of the interval instead of skipping the ramp entirely.
            var dt = Math.Clamp(deltaTime, 0, EffectiveMaxDeltaSeconds);
            if (_boostLevel < target)
                _boostLevel = Math.Min(target, _boostLevel + BoostRampPercentPerSec * dt);
            else if (_boostLevel > target)
                _boostLevel = Math.Max(target, _boostLevel - BoostRampPercentPerSec * dt);
            if (Math.Abs(_boostLevel - previous) > 0.001) _telemetryDirty = true;
        }

        /// <summary>Safe pre-load targets for the temporary Manual Mode unlock.</summary>
        private int BoostPreloadPwm(FanConfig fan)
        {
            var temp = ReadTemperatureCached(fan.Sensor);
            return fan.Mode == FanControlMode.Fixed
                ? fan.FixedPwm
                : fan.Evaluate(temp < 0 ? 0 : temp);
        }

        /// <summary>UI refresh only, without consuming the background tick delta.</summary>
        public void PollNow() => PollAsync(forceUi: true);

        /// <summary>Publishes already-collected telemetry after the window returns from the tray.</summary>
        public void RefreshUi() => PublishTelemetryUi();

        /// <summary>
        /// Reads the binary pump state and returns true only when the published state changed.
        /// No allocation on the hot path; the first successful read is never logged as a change.
        /// </summary>
        private bool RefreshPumpStatus()
        {
            if (_pumpReader == null) return false;

            var running = _pumpReader.IsPumpRunning();
            if (_pumpStatusRead && _pumpRunning == running) return false;

            var firstRead = !_pumpStatusRead;
            _pumpRunning = running;
            _pumpStatusRead = true;
            if (!firstRead) _log.Info($"AIO PUMP status: {(running ? "ON" : "OFF")}.");
            return true;
        }

        /// <summary>Explicit delta overload, used by the deterministic headless fan harness.</summary>
        public void PollOnce(double deltaTime) => PollOnce(deltaTime, forceUi: false);

        private void PollOnce(double deltaTime, bool forceUi)
        {
            if (!_hw.IsAvailable) return;

            // One poll at a time: background ticks and rapid UI edits must never fight over
            // channel state or duplicate PWM writes.
            var notifyPolling = false;
            _pollSerial.Wait();
            try
            {
                for (var i = 0; i < _tempCacheValid.Length; i++) _tempCacheValid[i] = false;
                // Stack-only flags: a channel reading is reused for its sensor; anything left
                // unassigned is read once below. No heap allocation is added to the hot path.
                Span<bool> physicalSampled = stackalloc bool[PhysicalSensors.Length];
                physicalSampled.Clear();
                var telemetryChanged = false;

                // Pump status is binary/read-only and is essential for the active curves, so it
                // is read even while the window is in the tray. It reuses the cached WMI instance.
                if (RefreshPumpStatus()) telemetryChanged = true;

                // Short config lock only: no WMI call and no hardware write happens under it.
                lock (_gate)
                    for (var i = 0; i < _poll.Length; i++) _poll[i].CopyFrom(_fans[i]);

                // Drive temperatures refresh on the engine cycle as well: a drive-based curve,
                // MAX / All and TEMP ALERT must react to a heating NVMe drive even while the
                // SENSORS tab is closed or the whole window sits in the tray. Read() throttles
                // itself to one IOCTL pass per five seconds and never wakes rotating media, so
                // an extra call per tick costs nothing between those windows; a changed drive
                // value feeds PollingUpdated on this very tick.
                if (ReadStorageTemperatures()) telemetryChanged = true;

                // Boost mode transitions and the smooth ramp run after the config snapshot so
                // the BIOS AUTO pre-load uses exactly the targets this pass will control.
                UpdateBoost(deltaTime);

                var now = Stopwatch.GetTimestamp();
                var heartbeatTicks = HeartbeatIntervalTicks;

                // One vendor-API read per tick, even in tray mode: the THERMALS header, TEMP ALERT,
                // the SENSORS table and the tray tooltip all consume the real GPU core value.
                // A changed die temperature also feeds PollingUpdated, so the alert services
                // and the tray tooltip see it on this tick even when every fan channel sits on
                // an unrelated stable sensor or a FIXED duty.
                if (UpdateGpuCoreCache()) telemetryChanged = true;

                // Real CPU package die (PawnIO DTS): same per-tick single-read treatment as the
                // GPU core so a CPU-Core-driven channel, TEMP ALERT and the tray tooltip all see
                // the value on this tick even when every channel sits on an unrelated sensor.
                if (UpdateCpuCoreCache()) telemetryChanged = true;

                // Hottest CPU core (per-core DTS): cached on the same tick for CPU-Core-Max
                // channels, MAX / All and TEMP ALERT.
                if (UpdateCpuCoreMaxCache()) telemetryChanged = true;

                // CPU: Smart Zone FIRST: the observer advances (and samples its two physical
                // anchors through the shared per-tick cache) before any channel reads it, so a
                // CpuSmart-driven channel, the tile telemetry and a fresh SetCpuSmartTuning
                // preset all see the newly computed estimate in THIS tick instead of one tick
                // late - at no extra WMI cost (the channel loop hits the same cached reads).
                // While the window is hidden the observer only runs when a channel consumes it.
                // The observer also owns the change detection for its two anchors (it marks
                // them sampled, so RefreshUnassigned never compares them again): a raw
                // thermistor move masked by the Lead-Lag envelope feeds telemetryChanged
                // through the return value below.
                var windowVisible = UiActivity.IsVisible;
                // Returning from the tray revives the tachometer readback after an unbounded
                // hidden period. Reset every channel's median/EMA buffers before the first
                // fresh RPM sample so hours-old speeds cannot blend into the restored reading
                // (tray ticks feed FilterRpm(-1), which holds the last pre-hide smooth value).
                if (!_wasWindowVisible && windowVisible)
                {
                    for (var i = 0; i < _poll.Length; i++) _poll[i].ResetRpmFilter();
                }
                _wasWindowVisible = windowVisible;
                if (AnyFanAssignedToCpuSmart() || (windowVisible && TrackCpuSmartWhenUnassigned))
                {
                    if (UpdateCpuSmartCache(deltaTime, physicalSampled)) telemetryChanged = true;
                }

                for (var i = 0; i < _poll.Length; i++)
                {
                    var fan = _poll[i];
                    var temp = ReadTemperatureCached(fan.Sensor, physicalSampled);
                    var physicalIndex = PhysicalSensorIndex(fan.Sensor);
                    if (physicalIndex >= 0)
                    {
                        CachePhysicalSensor(physicalIndex, temp);
                        physicalSampled[physicalIndex] = true;
                    }
                    // RPM/PWM readbacks run on every pass while the window is visible: the
                    // tiles and the tray tooltip display live percentages and speeds.
                    var rpm = -1;
                    if (windowVisible)
                    {
                        var rpmRaw = _hw.GetFanRpm(fan.Id);
                        rpm = rpmRaw == uint.MaxValue ? -1 : (int)rpmRaw;
                    }
                    var dutyRaw = _hw.GetFanPwm(fan.Id);
                    var duty = dutyRaw == uint.MaxValue ? -1 : (int)dutyRaw;
                    if (fan.RpmFilterEnabled) rpm = fan.FilterRpm(rpm, duty);

                    lock (_stateGate)
                    {
                        var telemetry = fan.WorkerTelemetry;
                        if (telemetry.TemperatureC != temp ||
                            telemetry.Rpm != rpm || telemetry.PwmPercent != duty) telemetryChanged = true;
                        telemetry.TemperatureC = temp;
                        telemetry.Rpm = rpm;
                        telemetry.PwmPercent = duty;
                    }

                    // BIOS AUTO keeps polling for live telemetry. Only a boost-activated
                    // suspension may write PWM while the logical mode remains BIOS AUTO.
                    if ((_biosAuto && !_biosAutoSuspendedForBoost) || !IsRunning) continue;

                    var channel = fan.Channel;
                    // The hardware duty readback keeps the controller honest about the true state.
                    if (duty >= 0) channel.SyncFromHardware(duty);
                    // Capture the pre-evaluation state: EvaluateTarget clears ZeroRpmStopped as
                    // soon as it asks the fan to spin again.
                    var canKickstart = fan.ZeroRpmEnabled && fan.ZeroRpmStopped;

                    // FIXED mode must react immediately, not on the curve's slew rates: the
                    // typed percentage applies on this very pass, including the deltaTime = 0
                    // edit passes from PollAsync. The boost floor is still respected inside
                    // Advance, which clamps every target up to the current boost level.
                    double stepUp;
                    double stepDown;
                    var effectiveDelta = deltaTime;
                    if (fan.Mode == FanControlMode.Fixed)
                    {
                        stepUp = 1000.0;
                        stepDown = 1000.0;
                        if (effectiveDelta <= 0) effectiveDelta = 1.0;
                    }
                    else
                    {
                        stepUp = Math.Max(fan.StepUpPercentPerSec, fan.SmoothingStepPercent);
                        stepDown = fan.StepDownPercentPerSec;
                    }

                    var step = channel.Advance(
                        temp,
                        fan.HysteresisC,
                        stepUp,
                        stepDown,
                        effectiveDelta,
                        fan.EvaluateTarget,
                        (int)Math.Round(_boostLevel, MidpointRounding.AwayFromZero),
                        allowKickstart: canKickstart,
                        // The interval-derived limit lets a slow poll integrate its full
                        // configured time instead of being truncated to the legacy 2 s cap.
                        maxDeltaSeconds: EffectiveMaxDeltaSeconds);

                    // Write-on-change is the normal path. The heartbeat is a single same-value
                    // refresh after several seconds, only for boards that need it; it never
                    // runs in BIOS AUTO and never changes the controller's fractional state.
                    var heartbeatDue = EnableHeartbeat && now - _lastWriteTicks[i] >= heartbeatTicks;
                    if (step.ShouldWrite || heartbeatDue)
                    {
                        var pwm = step.ShouldWrite ? step.Pwm : channel.LastWrittenPwm;
                        if (pwm >= 0)
                        {
                            _hw.SetFanPwm(fan.Id, pwm);
                            channel.MarkWritten(pwm);
                            _lastWriteTicks[i] = now;
                        }
                    }

                    if (step.ShouldLog)
                        _log.Hardware($"{fan.Name}: {fan.Mode} target {step.Target}% -> PWM {step.Pwm}% " +
                                      $"(sensor {temp} C, effective {channel.EffectiveTemperature} C)");
                }

                // All three motherboard temperatures stay live for the tray tooltip and the
                // THERMALS header even when their sensor is not attached to a PWM channel.
                // (The CPU: Smart Zone observer already advanced before the channel loop, so
                // the unassigned refresh here only covers thermistors no one sampled.)
                // A changed unassigned thermistor feeds PollingUpdated too: with every fan on
                // a stable sensor or a FIXED duty, this compare is the only way a tray tick
                // can learn that an unobserved part of the board is heating up.
                if (RefreshUnassignedPhysicalSensors(physicalSampled)) telemetryChanged = true;

                if (telemetryChanged) _telemetryDirty = true;
                notifyPolling = telemetryChanged;
                if (_telemetryDirty && (forceUi || now - _lastUiPublishTicks >= UiPublishThrottleTicks))
                {
                    PublishTelemetryUi();
                    _telemetryDirty = false;
                    _lastUiPublishTicks = now;
                }
            }
            finally
            {
                _pollSerial.Release();
            }

            // Tray-safe hook: TelemetryUpdated is deliberately suppressed while hidden, but
            // reactive lighting and the tray tooltip must follow the same existing poll cycle.
            if (notifyPolling) PollingUpdated?.Invoke(this, EventArgs.Empty);
        }

        private void PublishTelemetryUi()
        {
            if (!UiActivity.IsVisible) return;
            lock (_stateGate)
            {
                for (var i = 0; i < _poll.Length; i++)
                {
                    var source = _poll[i].WorkerTelemetry;
                    var target = _poll[i].UiTelemetry;
                    target.TemperatureC = source.TemperatureC;
                    target.Rpm = source.Rpm;
                    target.PwmPercent = source.PwmPercent;
                }
            }
            UiDispatcher.InvokeAsync(_raiseTelemetryUi);
        }

        /// <summary>Test hook: a forced UI publish is still waiting for the next poll pass.</summary>
        internal bool HasPendingForceUi => Volatile.Read(ref _forceUiRequested) == 1;

        /// <summary>Test hook: a resume re-arm is still waiting for a free mode gate / a live worker.</summary>
        internal bool HasPendingResumeRearm => _resumeRearmPending;

        /// <summary>Test hook: true while a UI-triggered poll is queued or running.</summary>
        internal bool IsPollQueued => Volatile.Read(ref _pollRequested) == 1;

        private bool ConsumeForceUiRequest()
            => Interlocked.Exchange(ref _forceUiRequested, 0) == 1;

        /// <summary>
        /// UI-triggered edit: apply on the next pass without blocking the window. Only one extra
        /// poll can be queued at a time; rapid edits therefore cannot pile up WMI calls or race
        /// with the periodic tick. PollOnce's semaphore keeps the passes strictly non-overlapping.
        /// A forced request that arrives while a plain poll is already queued or running is
        /// remembered in _forceUiRequested instead of being dropped, and the running pass or the
        /// next periodic tick consumes it. (Internal for the headless coalescing tests.)
        /// </summary>
        internal void PollAsync(bool forceUi = false)
        {
            if (forceUi) Volatile.Write(ref _forceUiRequested, 1);
            if (Interlocked.Exchange(ref _pollRequested, 1) != 0) return;
            _ = Task.Run(() =>
            {
                // Same guard as the periodic Tick: an unhandled exception inside a
                // fire-and-forget task would only surface as an unobserved task exception.
                try { PollOnce(0, ConsumeForceUiRequest()); }
                catch (Exception ex) { _log.Error($"Fan poll failed: {ex.Message}"); }
                finally { Interlocked.Exchange(ref _pollRequested, 0); }
            });
        }

        private void ResetChannel(FanId id)
        {
            for (var i = 0; i < _poll.Length; i++)
            {
                if (_poll[i].Id != id) continue;
                _poll[i].Channel.ResetHysteresis(-1);
                _poll[i].ZeroRpmStopped = false;
            }
        }

        /// <summary>
        /// Manual EMERGENCY BOOST switch. It remains independent from the TEMP ALERT source so
        /// clearing an alert cannot cancel a switch the user deliberately engaged.
        /// </summary>
        public void SetManualBoost(bool enabled)
        {
            if (_manualBoostActive == enabled) return;
            _manualBoostActive = enabled;
            _telemetryDirty = true;
            _log.User(enabled
                ? "EMERGENCY BOOST engaged - all 3 PWM channels ramp toward full duty."
                : "EMERGENCY BOOST released - saved fan targets resume.");
            PollAsync(forceUi: true);
        }

        /// <summary>
        /// Automatic boost from TEMP ALERT. Releasing it never changes the manual switch.
        /// </summary>
        public void SetAlertBoost(bool enabled)
        {
            if (_alertBoostActive == enabled) return;
            _alertBoostActive = enabled;
            _telemetryDirty = true;
            PollAsync(forceUi: true);
        }

        /// <summary>Compatibility alias for callers still using the original switch name.</summary>
        public void SetBoost(bool enabled) => SetManualBoost(enabled);

        public void SetZeroRpm(FanId id, bool enabled)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.ZeroRpmEnabled = enabled;
            }
            ResetChannel(id);
            PollAsync();
        }

        public void SetRpmFilter(FanId id, bool enabled)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.RpmFilterEnabled = enabled;
            }
            PollAsync(forceUi: true);
        }

        public void SetMode(FanId id, FanControlMode mode)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.Mode = mode;
            }
            ResetChannel(id);
            _log.Info($"{id}: {(mode == FanControlMode.Fixed ? "fixed PWM" : "custom curve")} activated.");
            // forceUi: the mode switch must reach the hardware PWM and the tile telemetry at
            // once - the FIXED path applies the duty on this immediate pass.
            PollAsync(forceUi: true);
        }

        public void SetFixedPwm(FanId id, int percent)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.FixedPwm = Math.Clamp(percent, 0, 100);
            }
            ResetChannel(id);
            // forceUi: the typed percentage is applied immediately (FIXED ignores slew rates).
            PollAsync(forceUi: true);
        }

        public void SetSensor(FanId id, SensorId sensor)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.Sensor = sensor;
            }
            ResetChannel(id);
            _log.Info($"{id}: sensor 0x{(byte)sensor:X2} assigned.");
        }

        public void SetHysteresis(FanId id, int degrees)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.HysteresisC = Math.Clamp(degrees, 0, 15);
            }
        }

        /// <summary>Rise rate; the legacy integer slider is kept in sync for saved configs.</summary>
        public void SetSmoothing(FanId id, int percentPerSec)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null) return;
                fan.SmoothingStepPercent = Math.Clamp(percentPerSec, 0, 100);
                fan.StepUpPercentPerSec = fan.SmoothingStepPercent;
            }
        }

        public void SetStepDown(FanId id, double percentPerSec)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.StepDownPercentPerSec = Math.Clamp(percentPerSec, 0, 100);
            }
        }

        /// <summary>Changes only the user-facing label; hardware identity and fan behavior stay untouched.</summary>
        public void SetCustomName(FanId id, string name)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan != null) fan.CustomName = (name ?? string.Empty).Trim();
            }
            FanNameChanged?.Invoke(this, id);
        }

        /// <summary>Copies curve, sensor and timing settings to another channel without renaming it.</summary>
        public void CopyConfigTo(FanId source, FanId target)
        {
            if (source == target) return;
            lock (_gate)
            {
                var from = FindFan(source);
                var to = FindFan(target);
                if (from == null || to == null) return;
                to.Sensor = from.Sensor;
                to.Mode = from.Mode;
                to.FixedPwm = from.FixedPwm;
                to.HysteresisC = from.HysteresisC;
                to.SmoothingStepPercent = from.SmoothingStepPercent;
                to.StepUpPercentPerSec = from.StepUpPercentPerSec;
                to.StepDownPercentPerSec = from.StepDownPercentPerSec;
                to.ZeroRpmEnabled = from.ZeroRpmEnabled;
                to.RpmFilterEnabled = from.RpmFilterEnabled;
                to.Points = ClonePoints(from.Points);

                var poll = _poll[IndexOfFan(target)];
                poll.CopyFrom(to);
                poll.ZeroRpmStopped = false;
                var temp = ReadTemperature(to.Sensor);
                var duty = _hw.GetFanPwm(to.Id);
                var initial = duty == uint.MaxValue
                    ? (to.Mode == FanControlMode.Fixed ? to.FixedPwm : to.Evaluate(Math.Max(temp, 0)))
                    : (int)duty;
                poll.Channel.Initialize(initial, temp);
                _lastWriteTicks[poll.Index] = Stopwatch.GetTimestamp();
            }
            _log.User($"{source}: curve settings copied to {target}.");
            FanConfigChanged?.Invoke(this, target);
            PollAsync();
        }

        /// <summary>
        /// Restores one channel's control settings from a per-tile baseline, including the
        /// accepted user-defined group name so DISCARD also reverts an unaccepted rename.
        /// </summary>
        public void ApplyFanConfig(FanConfig incoming)
        {
            if (incoming == null) return;
            var id = incoming.Id;
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null) return;
                fan.CustomName = (incoming.CustomName ?? string.Empty).Trim();
                fan.Sensor = incoming.Sensor;
                fan.Mode = incoming.Mode;
                fan.FixedPwm = incoming.FixedPwm;
                fan.HysteresisC = incoming.HysteresisC;
                fan.SmoothingStepPercent = incoming.SmoothingStepPercent;
                fan.StepUpPercentPerSec = incoming.StepUpPercentPerSec;
                fan.StepDownPercentPerSec = incoming.StepDownPercentPerSec;
                fan.ZeroRpmEnabled = incoming.ZeroRpmEnabled;
                fan.RpmFilterEnabled = incoming.RpmFilterEnabled;
                fan.Points = ClonePoints(incoming.Points);

                var poll = _poll[IndexOfFan(id)];
                poll.CopyFrom(fan);
                poll.ZeroRpmStopped = false;
                poll.ResetRpmFilter();
                var temp = ReadTemperature(fan.Sensor);
                var duty = _hw.GetFanPwm(fan.Id);
                var initial = duty == uint.MaxValue
                    ? (fan.Mode == FanControlMode.Fixed ? fan.FixedPwm : fan.Evaluate(Math.Max(temp, 0)))
                    : (int)duty;
                poll.Channel.Initialize(initial, temp);
                _lastWriteTicks[poll.Index] = Stopwatch.GetTimestamp();
            }
            FanConfigChanged?.Invoke(this, id);
            FanNameChanged?.Invoke(this, id);
            PollAsync();
        }

        private static void SortPoints(List<CurvePoint> points)
        {
            // Insertion sort: at most 20 points, no LINQ / OrderedEnumerable allocations.
            for (var i = 1; i < points.Count; i++)
            {
                var current = points[i];
                var j = i - 1;
                while (j >= 0 && points[j].Temperature > current.Temperature)
                {
                    points[j + 1] = points[j];
                    j--;
                }
                points[j + 1] = current;
            }
        }

        public void MovePoint(FanId id, int index, int temperature, int pwm)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null || index < 0 || index >= fan.Points.Count) return;
                fan.Points[index].Temperature = temperature;
                fan.Points[index].Pwm = pwm;
                SortPoints(fan.Points);
            }
            ResetChannel(id);
            PollAsync();
        }

        public void AddPoint(FanId id, int temperature, int pwm)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null || fan.Points.Count >= 20) return;
                fan.Points.Add(new CurvePoint(temperature, pwm));
                SortPoints(fan.Points);
            }
            ResetChannel(id);
            PollAsync();
        }

        public void RemovePoint(FanId id, int index)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null || fan.Points.Count <= 2 || index < 0 || index >= fan.Points.Count) return;
                fan.Points.RemoveAt(index);
            }
            ResetChannel(id);
            PollAsync();
        }

        public void ResetCurve(FanId id)
        {
            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null) return;
                fan.Points = FanConfig.DefaultCurve(fan.Sensor);
                fan.HysteresisC = 2;
                fan.SmoothingStepPercent = 8;
                fan.StepUpPercentPerSec = 8.0;
                fan.StepDownPercentPerSec = 3.5;
                fan.Mode = FanControlMode.Curve;
            }
            ResetChannel(id);
            _log.Info($"{id}: curve reset to Aurora R7 defaults.");
            PollAsync();
        }

        /// <summary>Applies a three-point baseline without changing timing settings or sensor source.</summary>
        public void ApplyPreset(FanId id, CurvePreset preset)
        {
            List<CurvePoint> points;
            switch (preset)
            {
                case CurvePreset.Silent:
                    points = new List<CurvePoint>
                    {
                        new CurvePoint(30, 20), new CurvePoint(60, 45), new CurvePoint(100, 100)
                    };
                    break;
                case CurvePreset.Full:
                    points = new List<CurvePoint>
                    {
                        new CurvePoint(30, 60), new CurvePoint(60, 90), new CurvePoint(100, 100)
                    };
                    break;
                default:
                    points = new List<CurvePoint>
                    {
                        new CurvePoint(30, 30), new CurvePoint(55, 55), new CurvePoint(100, 100)
                    };
                    break;
            }

            lock (_gate)
            {
                var fan = FindFan(id);
                if (fan == null) return;
                fan.Points = points;
                fan.Mode = FanControlMode.Curve;
            }
            ResetChannel(id);
            _log.Info($"{id}: {preset.ToString().ToLowerInvariant()} curve preset applied (3 points).");
            PollAsync();
        }

        /// <summary>Captures every fan channel, including its user-defined CustomName.</summary>
        public ThermalProfile CaptureProfile(string name)
        {
            lock (_gate)
            {
                var profile = new ThermalProfile { Name = name, SavedAt = DateTime.Now };
                for (var i = 0; i < _fans.Length; i++) profile.Fans.Add(_fans[i].Clone());
                return profile;
            }
        }

        /// <summary>Restores curves and CustomName for every fan channel from a saved profile.</summary>
        public void ApplyProfile(ThermalProfile profile)
        {
            if (profile?.Fans == null) return;

            // A tray profile click can assign a channel to CPU: Smart Zone while the observer
            // was idle (the window was hidden and no previous channel consumed the virtual
            // sensor). Prime it once with dt = 0 (the heat state is kept) BEFORE the channel
            // initialization below, so a CpuSmart channel evaluates from the current estimate
            // instead of a stale or invalid -1 reading. The prime's two anchor reads run
            // through the shared per-tick cache, exactly like Start()'s smart prime.
            var smartAssigned = false;
            foreach (var incoming in profile.Fans)
                if (incoming != null && incoming.Sensor == SensorId.CpuSmart) { smartAssigned = true; break; }
            if (smartAssigned && !UiActivity.IsVisible && !AnyFanAssignedToCpuSmart())
            {
                var physicalSampled = new bool[PhysicalSensors.Length];
                UpdateCpuSmartCache(0, physicalSampled);
            }

            lock (_gate)
            {
                foreach (var incoming in profile.Fans)
                {
                    var fan = FindFan(incoming.Id);
                    if (fan == null) continue;
                    // A missing or empty saved label resets the tile to its hardware name.
                    fan.CustomName = (incoming.CustomName ?? string.Empty).Trim();
                    fan.Sensor = incoming.Sensor;
                    fan.Mode = incoming.Mode;
                    fan.FixedPwm = incoming.FixedPwm;
                    fan.HysteresisC = incoming.HysteresisC;
                    fan.SmoothingStepPercent = incoming.SmoothingStepPercent;
                    fan.StepUpPercentPerSec = incoming.StepUpPercentPerSec;
                    fan.StepDownPercentPerSec = incoming.StepDownPercentPerSec;
                    fan.ZeroRpmEnabled = incoming.ZeroRpmEnabled;
                    fan.RpmFilterEnabled = incoming.RpmFilterEnabled;
                    fan.Points = ClonePoints(incoming.Points);

                    // Re-seed from the live hardware duty so a profile switch never starts at 0%.
                    var poll = _poll[IndexOfFan(fan.Id)];
                    poll.CopyFrom(fan);
                    poll.ZeroRpmStopped = false;
                    var temp = ReadTemperature(fan.Sensor);
                    var duty = _hw.GetFanPwm(fan.Id);
                    var initial = duty == uint.MaxValue
                        ? (fan.Mode == FanControlMode.Fixed ? fan.FixedPwm : fan.Evaluate(Math.Max(temp, 0)))
                        : (int)duty;
                    poll.Channel.Initialize(initial, temp);
                    _lastWriteTicks[poll.Index] = Stopwatch.GetTimestamp();
                }
            }
            // Every channel's label may have changed: refresh SENSORS rows and fan-group
            // tooltips for all three fans, including channels with an empty saved label.
            for (var i = 0; i < AllFanIds.Length; i++)
                FanNameChanged?.Invoke(this, AllFanIds[i]);
            _log.Info($"Thermal profile applied: {profile.Name}");
            PollAsync();
        }

        private int IndexOfFan(FanId id)
        {
            for (var i = 0; i < _fans.Length; i++)
                if (_fans[i].Id == id) return i;
            return -1;
        }

        private static List<CurvePoint> ClonePoints(List<CurvePoint> source)
        {
            var result = new List<CurvePoint>();
            if (source == null) return result;
            for (var i = 0; i < source.Count; i++)
                if (source[i] != null) result.Add(source[i].Clone());
            return result;
        }

        /// <summary>Persists the accepted fan configuration so ACCEPT matters without a profile save.</summary>
        public void SyncToSettings(AppSettings settings)
        {
            if (settings?.Fans == null) return;
            lock (_gate)
            {
                foreach (var fan in _fans)
                {
                    FanConfig saved = null;
                    for (var i = 0; i < settings.Fans.Count; i++)
                        if (settings.Fans[i].Id == fan.Id) { saved = settings.Fans[i]; break; }
                    if (saved == null)
                    {
                        settings.Fans.Add(fan.Clone());
                        continue;
                    }
                    saved.CustomName = fan.CustomName;
                    saved.Sensor = fan.Sensor;
                    saved.Mode = fan.Mode;
                    saved.FixedPwm = fan.FixedPwm;
                    saved.HysteresisC = fan.HysteresisC;
                    saved.SmoothingStepPercent = fan.SmoothingStepPercent;
                    saved.StepUpPercentPerSec = fan.StepUpPercentPerSec;
                    saved.StepDownPercentPerSec = fan.StepDownPercentPerSec;
                    saved.ZeroRpmEnabled = fan.ZeroRpmEnabled;
                    saved.RpmFilterEnabled = fan.RpmFilterEnabled;
                    saved.Points = ClonePoints(fan.Points);
                }
            }
        }

        public void Dispose()
        {
            UiActivity.VisibilityChanged -= OnVisibilityChanged;
            if (_resumeSource != null) _resumeSource.SessionResumed -= OnSessionResumed;
            // Stop and mark the engine while holding the gate: every caller that acquires the gate
            // afterwards sees it as disposed and does no hardware work (a repeated Dispose simply
            // finds it already disposed and only releases the poll semaphore again).
            if (TryEnterModeGate())
            {
                try
                {
                    StopCore(restoreAuto: false);
                    _disposed = true;
                }
                finally
                {
                    ReleaseModeGate();
                }
            }
            _modeGate.Dispose();
            _pollSerial.Dispose();
        }

        /// <summary>
        /// Reused per channel: scalar config plus a preallocated point buffer. CopyFrom is the
        /// only allocation-capable step (on an edit that adds a 21st point), never a tick cost.
        /// </summary>
        private sealed class PollConfig
        {
            public PollConfig() { EvaluateTarget = Evaluate; }

            public int Index;
            public FanId Id;
            public string Name;
            public SensorId Sensor;
            public FanControlMode Mode;
            public int FixedPwm;
            public int HysteresisC;
            public int SmoothingStepPercent;
            public double StepUpPercentPerSec;
            public double StepDownPercentPerSec;
            public bool ZeroRpmEnabled;
            public bool ZeroRpmStopped;
            public bool RpmFilterEnabled;

            // Fixed-size tachometer filter state. All buffers are allocated with the poll config,
            // never inside PollOnce. The scratch buffer is sorted in place by insertion sort.
            private const int RpmSampleCount = 7;
            private const double RpmEmaAlpha = 0.25;
            // Expected speed envelope for a single 2000 RPM fan class at the current duty.
            private const double ExpectedMidBase = 320.0;
            private const double ExpectedMidPerPwm = 15.0;
            private const double ExpectedMaxBase = 450.0;
            private const double ExpectedMaxPerPwm = 16.5;
            private readonly int[] _rpmSamples = new int[RpmSampleCount];
            private readonly int[] _rpmScratch = new int[RpmSampleCount];
            private int _rpmSampleCount;
            private int _rpmSampleNext;
            private double _rpmEma = -1;

            public int FirstPointTemperature;
            public CurvePoint[] Points = new CurvePoint[20];
            public int PointCount;
            public FanChannelController Channel;
            public FanTelemetry WorkerTelemetry;
            public FanTelemetry UiTelemetry;
            public readonly Func<int, int> EvaluateTarget;

            public void CopyFrom(FanConfig source)
            {
                Id = source.Id;
                Name = source.Name;
                Sensor = source.Sensor;
                Mode = source.Mode;
                FixedPwm = source.FixedPwm;
                HysteresisC = source.HysteresisC;
                SmoothingStepPercent = source.SmoothingStepPercent;
                StepUpPercentPerSec = source.StepUpPercentPerSec;
                StepDownPercentPerSec = source.StepDownPercentPerSec;
                ZeroRpmEnabled = source.ZeroRpmEnabled;
                if (!ZeroRpmEnabled) ZeroRpmStopped = false;
                RpmFilterEnabled = source.RpmFilterEnabled;
                if (!RpmFilterEnabled) ResetRpmFilter();

                var sourcePoints = source.Points;
                PointCount = sourcePoints?.Count ?? 0;
                if (PointCount > Points.Length) Array.Resize(ref Points, PointCount);
                FirstPointTemperature = int.MaxValue;
                for (var i = 0; i < PointCount; i++)
                {
                    var point = Points[i] ?? (Points[i] = new CurvePoint());
                    point.Temperature = sourcePoints[i].Temperature;
                    point.Pwm = sourcePoints[i].Pwm;
                    if (point.Temperature < FirstPointTemperature)
                        FirstPointTemperature = point.Temperature;
                }
                if (FirstPointTemperature == int.MaxValue) FirstPointTemperature = 0;
            }

            /// <summary>Clears stale samples after the filter is disabled or a channel is re-seeded.</summary>
            public void ResetRpmFilter()
            {
                _rpmSampleCount = 0;
                _rpmSampleNext = 0;
                _rpmEma = -1;
                for (var i = 0; i < _rpmSamples.Length; i++) _rpmSamples[i] = 0;
            }

            /// <summary>
            /// UI-only tachometer cleanup for SATA-powered PWM hubs: a 7-sample rolling median
            /// removes random spikes and dropouts. If the median stays above the single-fan
            /// envelope, it is divided by the nearest 2x-5x harmonic multiplier, then smoothed
            /// with a 0.25 EMA. Sorting uses the preallocated scratch buffer, so the hot loop
            /// still allocates nothing.
            /// </summary>
            public int FilterRpm(int raw, int pwmPercent)
            {
                if (raw < 0)
                {
                    // A dropped tachometer read is not a new sample; hold the last smooth value.
                    return _rpmEma < 0 ? raw : (int)Math.Round(_rpmEma, MidpointRounding.AwayFromZero);
                }

                _rpmSamples[_rpmSampleNext] = raw;
                _rpmSampleNext = (_rpmSampleNext + 1) % RpmSampleCount;
                if (_rpmSampleCount < RpmSampleCount) _rpmSampleCount++;

                for (var i = 0; i < _rpmSampleCount; i++) _rpmScratch[i] = _rpmSamples[i];
                for (var i = 1; i < _rpmSampleCount; i++)
                {
                    var value = _rpmScratch[i];
                    var j = i - 1;
                    while (j >= 0 && _rpmScratch[j] > value)
                    {
                        _rpmScratch[j + 1] = _rpmScratch[j];
                        j--;
                    }
                    _rpmScratch[j + 1] = value;
                }

                var median = _rpmScratch[_rpmSampleCount / 2];
                var pwm = Math.Clamp(pwmPercent, 0, 100);
                var expectedMid = ExpectedMidBase + pwm * ExpectedMidPerPwm;
                var expectedMax = ExpectedMaxBase + pwm * ExpectedMaxPerPwm;
                var corrected = (double)median;
                if (pwm > 0 && median > expectedMax)
                {
                    var divisor = Math.Clamp((int)Math.Round(median / expectedMid), 2, 5);
                    corrected /= divisor;
                }

                if (_rpmEma < 0) _rpmEma = corrected;
                else _rpmEma += (corrected - _rpmEma) * RpmEmaAlpha;
                return (int)Math.Round(_rpmEma, MidpointRounding.AwayFromZero);
            }

            private int Evaluate(int temperature)
            {
                // FIXED mode must win unconditionally: the typed percentage is the whole
                // target. Falling through to EvaluatePoints made all three channels keep
                // silently following their curves instead of the entered value.
                if (Mode == FanControlMode.Fixed)
                {
                    ZeroRpmStopped = false;
                    return Math.Clamp(FixedPwm, 0, 100);
                }

                if (ZeroRpmEnabled)
                {
                    var shouldStop = ZeroRpmStopped
                        ? temperature < FirstPointTemperature + ZeroRpmResumeC
                        : temperature <= FirstPointTemperature;
                    if (shouldStop)
                    {
                        ZeroRpmStopped = true;
                        return 0;
                    }
                }
                ZeroRpmStopped = false;
                return FanConfig.EvaluatePoints(Points, PointCount, temperature, FixedPwm);
            }
        }
    }
}
