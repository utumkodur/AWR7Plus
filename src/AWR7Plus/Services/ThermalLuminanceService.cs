using System;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Optional reactive zone brightness. It scales the effective RGB of each enabled zone by a
    /// shared multiplier taken from the higher of the already-cached CPU/Amb1 and GPU/System
    /// temperatures. Hue is unchanged; only intensity moves. No threads, timers, WMI queries or
    /// CMOS writes are added: the service is driven exclusively by FanCurveEngine.PollingUpdated.
    /// The 35%/40 C/75 C ramp is configurable only through config.json (no extra UI controls).
    /// </summary>
    public sealed class ThermalLuminanceService : IDisposable
    {
        // Fallback values only; live thresholds come from config.json via AppSettings.
        public const double MinTemperatureC = AppSettings.DefaultThermalLuminanceMinTempC;
        public const double MaxTemperatureC = AppSettings.DefaultThermalLuminanceMaxTempC;
        public const double MinMultiplier = AppSettings.DefaultThermalLuminanceMinPercent / 100.0;
        public const double MaxMultiplier = 1.0;

        // One small step per poll is enough smoothing; no timers or background work.
        private const double SmoothStepPerPoll = 0.05;

        private readonly LedControllerService _led;
        private readonly FanCurveEngine _fans;
        private readonly ThermalAlertService _alert;
        private readonly ILogService _log;
        private readonly AppSettings _settings;

        private double _multiplier;
        private bool _active;
        private bool _disposed;

        public ThermalLuminanceService(LedControllerService led, FanCurveEngine fans,
            ThermalAlertService alert, ILogService log, AppSettings settings = null)
        {
            _led = led;
            _fans = fans;
            _alert = alert;
            _log = log;
            _settings = settings ?? new AppSettings();
            _multiplier = CurrentMinRatio();
        }

        /// <summary>Default 35%-100% ramp, kept for callers that do not pass a config.</summary>
        public static double TargetMultiplier(double temperatureC)
            => TargetMultiplier(temperatureC, AppSettings.DefaultThermalLuminanceMinPercent,
                AppSettings.DefaultThermalLuminanceMinTempC, AppSettings.DefaultThermalLuminanceMaxTempC);

        /// <summary>
        /// Config-driven ramp. Values are clamped again so reversed or invalid JSON can never
        /// cause a divide-by-zero or an out-of-range multiplier.
        /// </summary>
        public static double TargetMultiplier(double temperatureC, int minPercent, int minTempC, int maxTempC)
        {
            var minRatio = AppSettings.ClampThermalLuminanceValue(minPercent) / 100.0;
            var minTemp = AppSettings.ClampThermalLuminanceValue(minTempC);
            var maxTemp = AppSettings.ClampThermalLuminanceValue(maxTempC);

            if (double.IsNaN(temperatureC)) return minRatio;
            // Reversed/equal bounds are treated as "always full" by design, never as a divisor.
            if (maxTemp <= minTemp) return MaxMultiplier;
            if (temperatureC <= minTemp) return minRatio;
            if (temperatureC >= maxTemp) return MaxMultiplier;
            return minRatio + (MaxMultiplier - minRatio) *
                   ((temperatureC - minTemp) / (double)(maxTemp - minTemp));
        }

        /// <summary>Ramp for the live AppSettings values, read on every poll.</summary>
        public double TargetMultiplierFor(double temperatureC)
            => TargetMultiplier(temperatureC, _settings.ThermalLuminanceMinPercent,
                _settings.ThermalLuminanceMinTempC, _settings.ThermalLuminanceMaxTempC);

        private double CurrentMinRatio()
            => AppSettings.ClampThermalLuminanceValue(_settings.ThermalLuminanceMinPercent) / 100.0;

        public bool Enabled => !_disposed && _led.ThermalLuminanceEnabled;
        public double CurrentMultiplier => _multiplier;
        public bool FramesActive => _active;
        public int LastTemperatureC { get; private set; } = -1;

        /// <summary>Called by the existing fan poll. Does nothing unless luminance is enabled.</summary>
        public void Refresh()
        {
            if (_disposed || !_led.ThermalLuminanceEnabled) return;
            // TEMP ALERT owns the LEDs while active: never write a luminance frame over the pulse.
            if (_alert != null && _alert.AlertActive) return;

            var temperatureC = ReadTemperature();
            if (temperatureC < 0) return;
            LastTemperatureC = temperatureC;

            var target = TargetMultiplierFor(temperatureC);
            var delta = target - _multiplier;
            _multiplier = Math.Abs(delta) <= SmoothStepPerPoll
                ? target
                : _multiplier + Math.Sign(delta) * SmoothStepPerPoll;
            ApplyFrames();
        }

        /// <summary>Restores stored static zone brightness, for disable / ACCEPT / profile change.</summary>
        public void Restore(bool persist = false)
        {
            if (_disposed) return;
            _active = false;
            _multiplier = CurrentMinRatio();
            if (_alert != null && _alert.AlertActive) return;
            _led.ApplyAll(persist);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _active = false;
            _log?.Info("Thermal luminance service disposed.");
        }

        private int ReadTemperature()
        {
            var hasCpu = _fans.TryGetLiveSensorTemperature(SensorId.CpuAmbient1, out var cpu);
            var hasGpu = _fans.TryGetLiveSensorTemperature(SensorId.GpuSystem, out var gpu);
            if (!hasCpu && !hasGpu) return -1;
            return Math.Max(hasCpu ? cpu : -1, hasGpu ? gpu : -1);
        }

        private void ApplyFrames()
        {
            foreach (var zone in _led.IndividualZones(LedZone.All))
            {
                var (r, g, b) = _led.EffectiveColorFor(zone);
                // A powered-off zone (or an all-black effective colour) stays off.
                if (r == 0 && g == 0 && b == 0) continue;
                _led.ApplyLuminanceFrame(zone, Scale(r), Scale(g), Scale(b));
            }
            _active = true;
        }

        private byte Scale(byte value)
            => (byte)Math.Clamp((int)Math.Round(value * _multiplier), 0, 255);
    }
}
