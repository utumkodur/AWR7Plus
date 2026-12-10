using System;
using System.Diagnostics;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>Result of one control tick for a single fan channel.</summary>
    public readonly struct FanControlStep
    {
        public FanControlStep(int pwm, int target, bool shouldWrite, bool shouldLog)
        {
            Pwm = pwm;
            Target = target;
            ShouldWrite = shouldWrite;
            ShouldLog = shouldLog;
        }

        /// <summary>Rounded duty actually sent to the EC/WMI layer.</summary>
        public int Pwm { get; }

        /// <summary>Duty requested by the curve or fixed mode after hysteresis.</summary>
        public int Target { get; }

        public bool ShouldWrite { get; }
        public bool ShouldLog { get; }
    }

    /// <summary>
    /// State of one PWM channel. Each fan owns its own hysteresis peak and fractional PWM
    /// accumulator, so channels can never influence each other and sub-percent slew steps
    /// survive across fast ticks instead of being truncated to integers.
    /// </summary>
    public sealed class FanChannelController
    {
        /// <summary>
        /// Default per-tick integration limit and sleep/wake guard. A single tick normally never
        /// integrates more than this many seconds; the engine may pass a wider interval-derived
        /// limit so a configured poll interval above 2 s still integrates in full.
        /// </summary>
        public const double MaxDeltaSeconds = 2.0;
        /// <summary>Brief spin-up duty used when a stopped fan is asked to turn again.</summary>
        public const int KickstartPwm = 40;
        private const double KickstartSeconds = 1.5;

        private readonly object _gate = new object();
        private double _currentPwm;
        private int _effectiveTemp = -1;
        private int _lastWrittenPwm = -1;
        private int _lastLoggedTarget = -1;
        private long _kickstartUntilTicks;

        public FanChannelController(FanId id) { Id = id; }

        public FanId Id { get; }

        /// <summary>Fractional internal duty; only the rounded value reaches hardware.</summary>
        public double CurrentPwm
        {
            get { lock (_gate) return _currentPwm; }
        }

        public int EffectiveTemperature
        {
            get { lock (_gate) return _effectiveTemp; }
        }

        /// <summary>Last rounded duty actually sent to WMI; used by the optional heartbeat.</summary>
        public int LastWrittenPwm
        {
            get { lock (_gate) return _lastWrittenPwm; }
        }

        /// <summary>
        /// Start a channel from the real hardware duty (or from the evaluated target when the
        /// firmware cannot report it). A channel never starts from an arbitrary 0%.
        /// </summary>
        public void Initialize(int currentPwm, int temperature)
        {
            lock (_gate)
            {
                _currentPwm = Math.Clamp(currentPwm, 0, 100);
                _lastWrittenPwm = Math.Clamp(currentPwm, 0, 100);
                _effectiveTemp = temperature;
                _lastLoggedTarget = -1;
                _kickstartUntilTicks = 0;
            }
        }

        /// <summary>Discard the remembered peak after a curve/sensor/mode edit.</summary>
        public void ResetHysteresis(int temperature)
        {
            lock (_gate) _effectiveTemp = temperature;
        }

        /// <summary>
        /// Adopt a genuine external duty change, but keep the fractional accumulator when the
        /// readback merely confirms the last integer value this engine wrote.
        /// </summary>
        public void SyncFromHardware(int hardwarePwm)
        {
            if (hardwarePwm < 0) return;
            var value = Math.Clamp(hardwarePwm, 0, 100);
            lock (_gate)
            {
                if (_lastWrittenPwm < 0 || Math.Abs(value - _lastWrittenPwm) > 1)
                {
                    _currentPwm = value;
                    _lastWrittenPwm = value;
                }
            }
        }

        /// <summary>
        /// Hysteresis first, then an asymmetric slew-rate limit on the double accumulator.
        /// PWM is rounded only here, immediately before the hardware write.
        /// </summary>
        public FanControlStep Advance(int temperature, int hysteresisC,
            double stepUpPercentPerSec, double stepDownPercentPerSec, double deltaTime,
            Func<int, int> targetForTemperature, int minimumPwm = 0, bool allowKickstart = false,
            double maxDeltaSeconds = MaxDeltaSeconds)
        {
            lock (_gate)
            {
                var hysteresis = Math.Max(0, hysteresisC);
                if (temperature >= 0)
                {
                    // Instant reaction to a rise; a fall is held until it exceeds the band.
                    if (_effectiveTemp < 0 || temperature >= _effectiveTemp)
                        _effectiveTemp = temperature;
                    else if (_effectiveTemp - temperature >= hysteresis)
                        _effectiveTemp = temperature;
                }

                var effective = _effectiveTemp >= 0 ? _effectiveTemp : Math.Max(temperature, 0);
                var floor = Math.Clamp(minimumPwm, 0, 100);
                var target = Math.Clamp(targetForTemperature(effective), floor, 100);

                // Guard against huge time jumps after sleep/hibernation. The engine passes its
                // interval-derived limit so a slow poll still integrates its full configured
                // time instead of silently truncating to the legacy 2 s cap.
                var dt = Math.Clamp(deltaTime, 0, Math.Max(0.0, maxDeltaSeconds));
                var previous = (int)Math.Round(_currentPwm, MidpointRounding.AwayFromZero);
                if (target > _currentPwm)
                    _currentPwm = Math.Min(target, _currentPwm + Math.Max(0, stepUpPercentPerSec) * dt);
                else if (target < _currentPwm)
                    _currentPwm = Math.Max(target, _currentPwm - Math.Max(0, stepDownPercentPerSec) * dt);

                var pwm = (int)Math.Round(_currentPwm, MidpointRounding.AwayFromZero);
                // Only fans that genuinely stop at 0% PWM need a kick. A fan whose first curve
                // point is its minimum duty already has enough torque to start on its own; pulsing
                // it to 40% would be an unnecessary spike. The accumulator keeps following the
                // real target, so the pulse only affects the emitted duty and settles by itself.
                var now = Stopwatch.GetTimestamp();
                if (allowKickstart && pwm > 0 && previous <= 0)
                    _kickstartUntilTicks = now + (long)(Stopwatch.Frequency * KickstartSeconds);
                var kickstart = _kickstartUntilTicks > 0 && now < _kickstartUntilTicks;
                if (!kickstart) _kickstartUntilTicks = 0;
                else if (pwm < KickstartPwm) pwm = KickstartPwm;

                var shouldWrite = pwm != _lastWrittenPwm;
                var shouldLog = shouldWrite && _lastLoggedTarget != target;
                if (shouldLog) _lastLoggedTarget = target;
                return new FanControlStep(pwm, target, shouldWrite, shouldLog);
            }
        }

        /// <summary>Records the duty that was actually written, preserving fractional state.</summary>
        public void MarkWritten(int pwm)
        {
            lock (_gate) _lastWrittenPwm = Math.Clamp(pwm, 0, 100);
        }
    }
}
