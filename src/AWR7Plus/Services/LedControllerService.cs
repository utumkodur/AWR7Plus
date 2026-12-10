using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// LED zone state, gamma correction, hardware master brightness and non-blocking software fades.
    ///
    /// The firmware has no readback method, so this service is the single source of truth and
    /// persists the active state in config.json / LED profiles.
    /// </summary>
    public sealed class LedControllerService
    {
        public static readonly byte[] Steps = { 0, 1, 3, 4, 6, 7, 9, 10, 12, 13, 15 };
        public const byte MaxBrightnessStep = 15;
        private static readonly byte[] StepPwm = { 0x01, 0x1A, 0x33, 0x4D, 0x66, 0x80, 0x99, 0xB3, 0xCC, 0xE6, 0xFF };

        private readonly IWmiHardwareService _hw;
        private readonly ILogService _log;
        private readonly SemaphoreSlim _fadeGate = new SemaphoreSlim(1, 1);

        public event EventHandler StateChanged;

        public List<LedZoneState> Zones { get; private set; } = new List<LedZoneState>();
        public byte GlobalBrightnessStep { get; private set; } = 15;
        public bool GammaEnabled { get; private set; } = true;
        public bool ThermalLuminanceEnabled { get; private set; }

        /// <summary>Last frame actually sent per zone; prevents redundant WMI writes in the poll loop.</summary>
        private readonly Dictionary<LedZone, (byte R, byte G, byte B)> _lastFrames =
            new Dictionary<LedZone, (byte, byte, byte)>();

        public LedControllerService(IWmiHardwareService hardware, ILogService log)
        {
            _hw = hardware;
            _log = log;
        }

        public void Initialize(AppSettings settings)
        {
            Zones = (settings.Zones ?? new List<LedZoneState>()).Select(z => z.Clone()).ToList();
            // Old/hand-edited configs may contain steps outside the firmware lookup table.
            // Coerce once at startup so every later LEDBrightness write uses a valid index.
            foreach (var state in Zones) state.BrightnessStep = NormalizeStep(state.BrightnessStep);
            foreach (var zone in Enum.GetValues<LedZone>())
            {
                if (zone == LedZone.None || zone == LedZone.All) continue;
                if (Zones.All(z => z.Zone != zone))
                    Zones.Add(new LedZoneState { Zone = zone });
            }
            GlobalBrightnessStep = NormalizeStep(settings.GlobalBrightnessStep);
            GammaEnabled = settings.GammaCorrection;
            ThermalLuminanceEnabled = settings.ThermalLuminanceEnabled;
            _log.Info($"LED controller: {Zones.Count} zones, master brightness step {GlobalBrightnessStep}, gamma {(GammaEnabled ? "2.2 ON" : "OFF")}, thermal luminance {(ThermalLuminanceEnabled ? "ON" : "OFF")}");
        }

        public static byte NormalizeStep(byte step) => Steps.Contains(step) ? step : (byte)15;

        public static int StepToPercent(byte step)
        {
            var idx = Array.IndexOf(Steps, NormalizeStep(step));
            return idx < 0 ? 100 : (int)Math.Round(StepPwm[idx] / 255.0 * 100.0);
        }

        public static int StepIndex(byte step)
        {
            var idx = Array.IndexOf(Steps, NormalizeStep(step));
            return idx < 0 ? Steps.Length - 1 : idx;
        }

        public static byte PercentToStep(int percent)
        {
            var target = Math.Clamp(percent, 0, 100) / 255.0;
            var best = Steps[Steps.Length - 1];
            var bestDelta = double.MaxValue;
            for (int i = 0; i < Steps.Length; i++)
            {
                var delta = Math.Abs(StepPwm[i] / 255.0 - target);
                if (delta < bestDelta) { bestDelta = delta; best = Steps[i]; }
            }
            return best;
        }

        public static byte GammaByte(byte value, bool enabled)
        {
            if (!enabled || value == 0) return value;
            var corrected = 255.0 * Math.Pow(value / 255.0, 2.2);
            return (byte)Math.Clamp((int)Math.Round(corrected), 0, 255);
        }

        /// <summary>
        /// Shared fallback for read-only zone lookups. Initialize guarantees every individual
        /// zone exists; this frozen default keeps a defensive read (hand-edited config) from
        /// allocating a fresh mutable dummy per call and from ever looking writable. Its
        /// values are the LedZoneState class defaults, exactly like the former per-call dummy.
        /// </summary>
        private static readonly LedZoneState DefaultZoneState = new LedZoneState { Zone = LedZone.None };

        private bool TryGetZone(LedZone zone, out LedZoneState state)
        {
            var zones = Zones;
            for (var i = 0; i < zones.Count; i++)
            {
                if (zones[i].Zone != zone) continue;
                state = zones[i];
                return true;
            }
            state = null;
            return false;
        }

        /// <summary>
        /// Mutable lookup for write paths: a change aimed at a missing zone must never
        /// disappear silently on a throwaway dummy, so it is logged and skipped instead.
        /// </summary>
        private bool TryGetZoneForWrite(LedZone zone, out LedZoneState state)
        {
            if (TryGetZone(zone, out state)) return true;
            _log.Error($"LED zone state for {zone} is missing; the change was skipped.");
            return false;
        }

        /// <summary>Zone state for display/effective-colour reads; callers must not mutate it.</summary>
        public LedZoneState StateOf(LedZone zone)
            => TryGetZone(zone, out var state) ? state : DefaultZoneState;

        public IEnumerable<LedZone> IndividualZones(LedZone mask)
            => Enum.GetValues<LedZone>().Where(z => z != LedZone.None && z != LedZone.All && (mask & z) == z);

        /// <summary>
        /// Selected colour of a zone, independent of ON/OFF state. The UI dims accents through the
        /// theme instead of replacing the colour with a neutral grey when lighting is disabled.
        /// </summary>
        public Color GetDisplayColor(LedZone zone = LedZone.AlienHead)
        {
            var s = StateOf(zone);
            return Color.FromRgb(s.R, s.G, s.B);
        }

        private double ZoneRatio(byte step)
            => StepPwm[StepIndex(step)] / 255.0;

        /// <summary>Effective hardware color after gamma and per-zone software brightness scaling.</summary>
        private (byte r, byte g, byte b) EffectiveColor(LedZoneState state)
        {
            if (!state.Enabled) return (0, 0, 0);
            var ratio = ZoneRatio(state.BrightnessStep);
            byte r = (byte)Math.Round(GammaByte(state.R, GammaEnabled) * ratio);
            byte g = (byte)Math.Round(GammaByte(state.G, GammaEnabled) * ratio);
            byte b = (byte)Math.Round(GammaByte(state.B, GammaEnabled) * ratio);
            return (r, g, b);
        }

        /// <summary>Effective hardware colour of a zone without modifying it or writing WMI.</summary>
        public (byte r, byte g, byte b) EffectiveColorFor(LedZone zone) => EffectiveColor(StateOf(zone));

        private void RememberFrame(LedZone zone, byte r, byte g, byte b)
            => _lastFrames[zone] = (r, g, b);

        /// <summary>True when the exact same RGB frame is already present in the controller cache.</summary>
        public bool MatchesLastFrame(LedZone zone, byte r, byte g, byte b)
            => _lastFrames.TryGetValue(zone, out var frame) &&
               frame.R == r && frame.G == g && frame.B == b;

        /// <summary>
        /// Writes a reactive lighting frame with the volatile latch only. A frame is skipped when
        /// the exact RGB value was already sent, so the WMI/I2C bus is never spammed.
        /// </summary>
        public void ApplyLuminanceFrame(LedZone zone, byte r, byte g, byte b)
        {
            if (!_hw.IsAvailable || MatchesLastFrame(zone, r, g, b)) return;
            _hw.SetLedColor(zone, r, g, b, persist: false);
            RememberFrame(zone, r, g, b);
        }

        public void ApplyZone(LedZone zone, bool persist = true)
        {
            var state = StateOf(zone);
            var (r, g, b) = EffectiveColor(state);
            _hw.SetLedColor(zone, r, g, b, persist);
            RememberFrame(zone, r, g, b);
        }

        public void ApplyAll(bool persist = true)
        {
            if (!_hw.IsAvailable) return;
            // Hardware master is permanently at MAX. All brightness comes from the zone steps,
            // so the global slider behaves exactly like moving every zone slider together.
            _hw.SetBrightness(MaxBrightnessStep);
            foreach (var zone in IndividualZones(LedZone.All)) ApplyZone(zone, persist);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Writes a temporary alert frame without touching LedZoneState or CMOS. Every frame uses
        /// latch 0xFF through <see cref="IWmiHardwareService.SetLedColor"/>, so a crash or power
        /// loss can never make the warning colour the persisted user lighting.
        /// </summary>
        public void ApplyAlertFrame(byte intensity, bool persist = false)
        {
            if (!_hw.IsAvailable) return;
            _hw.SetBrightness(MaxBrightnessStep);
            var r = GammaByte(intensity, GammaEnabled);
            foreach (var zone in IndividualZones(LedZone.All))
            {
                _hw.SetLedColor(zone, r, 0, 0, persist);
                RememberFrame(zone, r, 0, 0);
            }
        }

        public void SetZoneColor(LedZone zone, byte r, byte g, byte b, bool persist = true)
        {
            if (!TryGetZoneForWrite(zone, out var state)) return;
            state.R = r; state.G = g; state.B = b;
            state.Enabled = !(r == 0 && g == 0 && b == 0) || state.Enabled;
            ApplyZone(zone, persist);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Applies one colour to every zone in the mask and raises <see cref="StateChanged"/>
        /// once after the whole batch, so a three-zone change costs one UI/tray refresh
        /// instead of three.
        /// </summary>
        public void SetZoneColors(LedZone mask, byte r, byte g, byte b, bool persist = true)
        {
            var applied = false;
            foreach (var zone in IndividualZones(mask))
            {
                if (!TryGetZoneForWrite(zone, out var state)) continue;
                state.R = r; state.G = g; state.B = b;
                state.Enabled = !(r == 0 && g == 0 && b == 0) || state.Enabled;
                ApplyZone(zone, persist);
                applied = true;
            }
            if (applied) StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetZoneBrightness(LedZone zone, byte step, bool persist = true)
        {
            if (!TryGetZoneForWrite(zone, out var state)) return;
            state.BrightnessStep = NormalizeStep(step);
            ApplyZone(zone, persist);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Sets every zone slider to the same step. No extra master dimming is applied.</summary>
        public void SetGlobalBrightness(byte step)
        {
            var normalized = NormalizeStep(step);
            GlobalBrightnessStep = normalized;

            _hw.SetBrightness(MaxBrightnessStep);
            foreach (var zone in IndividualZones(LedZone.All))
            {
                if (!TryGetZoneForWrite(zone, out var state)) continue;
                state.BrightnessStep = normalized;
                ApplyZone(zone, persist: true);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetZonesEnabled(LedZone mask, bool enabled, bool persist = true)
        {
            foreach (var zone in IndividualZones(mask))
            {
                if (!TryGetZoneForWrite(zone, out var state)) continue;
                state.Enabled = enabled;
                ApplyZone(zone, persist);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Copies one zone's brightness and power state to every zone. Color is copied only for
        /// instant sync; a smooth fade leaves it to FadeAsync so intermediate frames stay volatile.
        /// </summary>
        public void SyncZoneToAll(LedZone source, bool copyColor, bool persist = true)
        {
            var src = StateOf(source);
            _hw.SetBrightness(MaxBrightnessStep);
            GlobalBrightnessStep = src.BrightnessStep;
            foreach (var zone in IndividualZones(LedZone.All))
            {
                if (!TryGetZoneForWrite(zone, out var state)) continue;
                if (copyColor)
                {
                    state.R = src.R;
                    state.G = src.G;
                    state.B = src.B;
                }
                state.BrightnessStep = src.BrightnessStep;
                state.Enabled = src.Enabled;
                ApplyZone(zone, persist);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool AllZonesEnabled => IndividualZones(LedZone.All).All(z => StateOf(z).Enabled);

        /// <summary>True when the alienhead zone itself is lit; drives the HEAD/theme brightness.</summary>
        public bool IsZoneEnabled(LedZone zone) => StateOf(zone).Enabled;

        public void ToggleAllZones()
        {
            var turnOn = !AllZonesEnabled;
            SetZonesEnabled(LedZone.All, turnOn);
            _log.Info($"All zones {(turnOn ? "ON" : "OFF")}");
        }

        public void SetGamma(bool enabled)
        {
            GammaEnabled = enabled;
            ApplyAll(true);
        }

        /// <summary>
        /// Smooth software RGB interpolation. Intermediate frames are volatile (buf[7] = 0xFF);
        /// only the final frame is written to Extended CMOS (buf[7] = 0x00).
        /// </summary>
        public async Task FadeAsync(LedZone mask, byte r, byte g, byte b, int steps = 25, int delayMs = 25,
            CancellationToken cancellationToken = default)
        {
            await _fadeGate.WaitAsync(cancellationToken);
            try
            {
                steps = Math.Clamp(steps, 2, 256);
                delayMs = Math.Clamp(delayMs, 10, 200);
                // Only zones that actually own state take part: an interpolated frame must
                // land on a real LedZoneState, never on the shared defensive default.
                var zones = new List<LedZone>();
                var starts = new Dictionary<LedZone, (byte R, byte G, byte B)>();
                foreach (var zone in IndividualZones(mask))
                {
                    if (!TryGetZone(zone, out var s)) continue;
                    zones.Add(zone);
                    starts[zone] = (s.R, s.G, s.B);
                }

                for (int i = 1; i <= steps; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var t = i / (double)steps;
                    foreach (var zone in zones)
                    {
                        var (sr, sg, sb) = starts[zone];
                        var rr = (byte)Math.Round(sr + (r - sr) * t);
                        var gg = (byte)Math.Round(sg + (g - sg) * t);
                        var bb = (byte)Math.Round(sb + (b - sb) * t);
                        var state = StateOf(zone);
                        state.R = rr; state.G = gg; state.B = bb;
                        var isLast = i == steps;
                        var (er, eg, eb) = EffectiveColor(state);
                        _hw.SetLedColor(zone, er, eg, eb, isLast);
                        RememberFrame(zone, er, eg, eb);
                    }
                    if (i < steps) await Task.Delay(delayMs, cancellationToken);
                }

                await UiDispatcher.InvokeAsync(() => StateChanged?.Invoke(this, EventArgs.Empty));
                _log.Info($"Software fade finished ({steps} frames, volatile until final CMOS frame).");
            }
            catch (OperationCanceledException)
            {
                _log.Info("Software fade cancelled.");
            }
            finally
            {
                _fadeGate.Release();
            }
        }

        /// <summary>Switches reactive brightness; disabling restores the stored static zones at once.</summary>
        public void SetThermalLuminance(bool enabled)
        {
            if (ThermalLuminanceEnabled == enabled) return;
            ThermalLuminanceEnabled = enabled;
            if (!enabled) ApplyAll(persist: true);
        }

        public LedProfile CaptureProfile(string name)
        {
            return new LedProfile
            {
                Name = name,
                SavedAt = DateTime.Now,
                Gamma = GammaEnabled,
                ThermalLuminanceEnabled = ThermalLuminanceEnabled,
                GlobalBrightnessStep = GlobalBrightnessStep,
                Zones = Zones.Select(z => z.Clone()).ToList()
            };
        }

        public void ApplyProfile(LedProfile profile)
        {
            if (profile == null) return;
            GammaEnabled = profile.Gamma;
            ThermalLuminanceEnabled = profile.ThermalLuminanceEnabled;
            GlobalBrightnessStep = NormalizeStep(profile.GlobalBrightnessStep);
            foreach (var z in profile.Zones ?? new List<LedZoneState>())
            {
                if (!TryGetZoneForWrite(z.Zone, out var current)) continue;
                current.R = z.R; current.G = z.G; current.B = z.B;
                current.BrightnessStep = NormalizeStep(z.BrightnessStep);
                current.Enabled = z.Enabled;
            }
            ApplyAll(true);
            _log.Info($"LED profile applied: {profile.Name}");
        }

        public void SyncToSettings(AppSettings settings)
        {
            settings.Zones = Zones.Select(z => z.Clone()).ToList();
            settings.GlobalBrightnessStep = GlobalBrightnessStep;
            settings.GammaCorrection = GammaEnabled;
            settings.ThermalLuminanceEnabled = ThermalLuminanceEnabled;
        }
    }
}
