using System;
using System.Diagnostics;
using System.Threading;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Driverless TEMP ALERT: pulses the case LEDs red and requests automatic EMERGENCY BOOST
    /// while a critical temperature or an AIO pump failure is present. LED frames are volatile only
    /// (latch 0xFF), so saved CMOS colours never change; fan boost is released independently of a
    /// manually engaged safety switch.
    /// </summary>
    public sealed class ThermalAlertService : IDisposable
    {
        private static readonly FanId[] FanIds = { FanId.Cpu, FanId.Top, FanId.Front };
        private const int AlertHysteresisC = 3;
        private const int PulseHalfPeriodMs = 450;
        private const byte PulseHigh = 255;
        private const byte PulseLow = 32;

        private readonly LedControllerService _led;
        private readonly FanCurveEngine _fans;
        private readonly IStorageTemperatureService _storage;
        private readonly AppSettings _settings;
        private readonly ILogService _log;
        private readonly Timer _timer;
        private readonly EventHandler _pollingHandler;
        private readonly EventHandler _sessionResumedHandler;
        private readonly object _gate = new object();

        private int _evaluating;
        /// <summary>Set when an evaluation arrived while another one was in flight.</summary>
        private volatile bool _reevaluate;
        private bool _alerting;
        private bool _pumpFailure;
        private int _maxTemperatureC = -1;
        private long _lastPulseTicks;
        private bool _pulseHigh;
        private bool _disposed;
        private int _pulseTimerActive;
        // Air-cooled Aurora R7 guard: a pump that never reported an active state must not
        // trigger a false TEMP ALERT. Set true only after PUMP_FAN reports ON, reset on resume.
        // Accessed via Volatile.Read/Write, so the field itself is not marked volatile.
        private bool _pumpEverSeenActive;

        public event EventHandler AlertStateChanged;

        public ThermalAlertService(LedControllerService led, FanCurveEngine fans,
            IStorageTemperatureService storage, AppSettings settings, ILogService log)
        {
            _led = led;
            _fans = fans;
            _storage = storage;
            _settings = settings;
            _log = log;
            // The 450 ms timer exists ONLY for the red LED pulse while an alarm is active. The
            // evaluation itself rides FanCurveEngine.PollingUpdated: every temperature this
            // alert needs is already collected on that same cycle, so no timer runs non-stop
            // while the feature is enabled but idle.
            _timer = new Timer(_ => Evaluate(), null, Timeout.Infinite, Timeout.Infinite);
            _pollingHandler = (_, _) => OnPollingUpdated();
            _sessionResumedHandler = (_, _) => OnSessionResumed();
            if (_fans != null)
            {
                _fans.PollingUpdated += _pollingHandler;
                _fans.SessionResumed += _sessionResumedHandler;
            }
        }

        public bool AlertActive
        {
            get { lock (_gate) return _alerting; }
        }

        public bool PumpFailure
        {
            get { lock (_gate) return _pumpFailure; }
        }

        public int MaxTemperatureC => Volatile.Read(ref _maxTemperatureC);

        public bool Enabled => _settings.ThermalAlertEnabled;

        public int ThresholdC => AppSettings.ClampThermalAlertThreshold(_settings.ThermalAlertThresholdC);

        /// <summary>Test/visibility hook: true only while the pulse timer is armed.</summary>
        internal bool IsPulseTimerActive => Volatile.Read(ref _pulseTimerActive) == 1;

        /// <summary>
        /// Test/diagnostics hook: true while an evaluation (including a pending re-run) is in
        /// flight. The pulse timer makes evaluation legitimately asynchronous while an alarm
        /// is active; callers that need the settled state wait for this to return false.
        /// </summary>
        internal bool IsEvaluating => Volatile.Read(ref _evaluating) == 1;

        public void Start()
        {
            if (_disposed) return;
            // No periodic background timer is started. One synchronous evaluation primes the
            // pump state and the startup maximum; after that the fan poll drives everything.
            Evaluate();
        }

        public void Stop()
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            Volatile.Write(ref _pulseTimerActive, 0);
        }

        /// <summary>Immediate re-check after the user changes the threshold or enable flag.</summary>
        public void Refresh() => Evaluate();

        /// <summary>
        /// Event-driven background evaluation. With the feature disabled there is no work at
        /// all; the next user toggle re-enters through the explicit Refresh().
        /// </summary>
        private void OnPollingUpdated()
        {
            if (_disposed || !_settings.ThermalAlertEnabled) return;
            Evaluate();
        }

        /// <summary>After sleep/resume the pump "ever seen active" state is stale and reset.</summary>
        private void OnSessionResumed()
        {
            Volatile.Write(ref _pumpEverSeenActive, false);
        }

        private int ReadMaxTemperature()
        {
            var max = -1;
            for (var i = 0; i < FanIds.Length; i++)
            {
                var id = FanIds[i];
                // CPU: Smart Zone is a synthetic estimate on top of the motherboard sensor.
                // TEMP ALERT must judge the physical CPU-zone thermistor so CPU load alone can
                // never pulse the LEDs or engage EMERGENCY BOOST.
                if (_fans.Get(id)?.Sensor == SensorId.CpuSmart)
                {
                    if (!_fans.TryGetLiveSensorTemperature(SensorId.CpuAmbient1, out var mbCpu)) continue;
                    if (mbCpu > max) max = mbCpu;
                    continue;
                }
                if (!_fans.TryGetLiveTemperature(id, out var temperature)) continue;
                if (temperature > max) max = temperature;
            }

            // The real GPU silicon core (NVAPI / AMD ADL) is protected like any other sensor:
            // TEMP ALERT must trigger on the graphics die, not only on motherboard thermistors.
            if (_fans.TryGetLiveGpuCoreTemperature(out var gpuCore) && gpuCore > max) max = gpuCore;

            // The real CPU silicon die (PawnIO DTS) is protected directly against overheating
            // when the backend is ready; a missing PawnIO read leaves the physical fallback
            // path above in charge.
            if (_fans.TryGetLiveCpuCoreTemperature(out var cpuCore) && cpuCore > max) max = cpuCore;

            // The hottest CPU core is a real die reading too and is judged directly, with no
            // special mapping: it can only ever be at or above the package die above.
            if (_fans.TryGetLiveCpuCoreMaxTemperature(out var cpuCoreMax) && cpuCoreMax > max) max = cpuCoreMax;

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

        /// <summary>
        /// Single-flight evaluation. A request that arrives while another thread (the pulse
        /// timer or a fan-poll callback) is already evaluating is never dropped: it is
        /// remembered and the winner re-runs with the freshest sensor caches before releasing
        /// the gate, so a threshold crossing or a clear can never be lost to a race.
        /// </summary>
        private void Evaluate()
        {
            if (_disposed) return;
            if (Interlocked.Exchange(ref _evaluating, 1) != 0)
            {
                _reevaluate = true;
                return;
            }
            try
            {
                do
                {
                    _reevaluate = false;
                    EvaluateCore();
                }
                while (!_disposed && _reevaluate);
            }
            finally
            {
                Interlocked.Exchange(ref _evaluating, 0);
            }
        }

        private void EvaluateCore()
        {
            var max = ReadMaxTemperature();
            Volatile.Write(ref _maxTemperatureC, max);

            var threshold = ThresholdC;
            var pumpStatusRead = _fans.PumpStatusRead;
            var pumpRunning = _fans.PumpRunning;

            // Air-cooled Aurora R7 guard: remember that a pump has ever reported an active
            // state, and only then treat a subsequent OFF/stopped transition as a failure.
            // A pump that is OFF from boot (no AIO fitted) never triggers a false alert.
            if (pumpStatusRead && pumpRunning) Volatile.Write(ref _pumpEverSeenActive, true);
            var pumpFailure = Volatile.Read(ref _pumpEverSeenActive) && pumpStatusRead && !pumpRunning;

            var enabled = _settings.ThermalAlertEnabled;
            var shouldAlert = enabled && (pumpFailure || max >= threshold);
            var shouldClear = !enabled || (!pumpFailure && max <= threshold - AlertHysteresisC);

            bool changed;
            bool active;
            lock (_gate)
            {
                active = _alerting;
                if (shouldAlert)
                {
                    changed = !active;
                    active = true;
                }
                else if (shouldClear && active)
                {
                    changed = true;
                    active = false;
                }
                else
                {
                    changed = false;
                }
                _alerting = active;
                if (changed || active) _pumpFailure = pumpFailure;
                if (!active) _pumpFailure = false;
            }

            if (changed)
            {
                // Couple the alert to emergency cooling. Manual BOOST is a separate engine
                // source, so this only clears the automatic request when the alert ends.
                _fans.SetAlertBoost(active);
                _log.User(active
                    ? pumpFailure
                        ? "TEMP ALERT: AIO pump stopped - LEDs pulsing red and EMERGENCY BOOST engaged."
                        : $"TEMP ALERT: {max} C reached the {threshold} C limit - LEDs pulsing red and EMERGENCY BOOST engaged."
                    : "TEMP ALERT cleared - red LED pulse and automatic boost disengaged.");
                UiDispatcher.InvokeAsync(() => AlertStateChanged?.Invoke(this, EventArgs.Empty));
            }

            if (!active)
            {
                // Idle state: no timer runs. The fan poll's PollingUpdated re-evaluates.
                StopPulseTimer();
                if (changed) _led.ApplyAll(persist: false);
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (changed)
            {
                // Only the active alarm keeps the 450 ms pulse timer armed.
                StartPulseTimer();
                _pulseHigh = true;
                _lastPulseTicks = now;
            }
            else if (now - _lastPulseTicks < Stopwatch.Frequency * PulseHalfPeriodMs / 1000L)
            {
                return;
            }
            else
            {
                _pulseHigh = !_pulseHigh;
                _lastPulseTicks = now;
            }
            _led.ApplyAlertFrame(_pulseHigh ? PulseHigh : PulseLow, persist: false);
        }

        private void StartPulseTimer()
        {
            _timer.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(PulseHalfPeriodMs));
            Volatile.Write(ref _pulseTimerActive, 1);
        }

        private void StopPulseTimer()
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            Volatile.Write(ref _pulseTimerActive, 0);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_fans != null)
            {
                _fans.PollingUpdated -= _pollingHandler;
                _fans.SessionResumed -= _sessionResumedHandler;
            }
            StopPulseTimer();
            _timer.Dispose();
            var wasActive = AlertActive;
            if (wasActive)
            {
                lock (_gate)
                {
                    _alerting = false;
                    _pumpFailure = false;
                }
            }
            // Always clear the automatic request, even if the engine was stopped while armed.
            _fans.SetAlertBoost(false);
            if (wasActive) _led.ApplyAll(persist: false);
        }
    }
}
