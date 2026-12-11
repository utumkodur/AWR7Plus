using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AWR7Plus.Models
{
    /// <summary>config.json, always written next to the executable.</summary>
    public sealed class AppSettings
    {
        // Default/minimum window size: safe on a 1080p work area even with a left-docked taskbar.
        public const double DefaultWindowWidth = 1860;
        public const double DefaultWindowHeight = 1120;
        public const double MinWindowWidth = 1280;
        public const double MinWindowHeight = 760;

        // Previous 1480x900 startup default. A config still holding exactly that size was never
        // a deliberate user resize, so it upgrades to the new 1860x1120 default on next start.
        public const double LegacyDefaultWindowWidth = 1480;
        public const double LegacyDefaultWindowHeight = 900;

        /// <summary>True when a saved window size is exactly the previous startup default.</summary>
        public static bool IsLegacyDefaultSize(double width, double height)
            => Math.Abs(width - LegacyDefaultWindowWidth) < 1.0 &&
               Math.Abs(height - LegacyDefaultWindowHeight) < 1.0;

        /// <summary>Maximum number of recent custom LED colours kept in config and shown as swatches.</summary>
        public const int MaxRecentCustomColors = 5;

        /// <summary>Thermal alert threshold range; values outside are coerced on load and edit.</summary>
        public const int MinThermalAlertThresholdC = 0;
        public const int MaxThermalAlertThresholdC = 100;
        public static int ClampThermalAlertThreshold(int value)
            => Math.Clamp(value, MinThermalAlertThresholdC, MaxThermalAlertThresholdC);

        /// <summary>
        /// Thermal Luminance tuning. These are config.json-only values: no GUI controls are added.
        /// Missing keys keep the defaults; out-of-range values are clamped on both Load and Save.
        /// </summary>
        public const int DefaultThermalLuminanceMinPercent = 35;
        public const int DefaultThermalLuminanceMinTempC = 40;
        public const int DefaultThermalLuminanceMaxTempC = 75;
        public static int ClampThermalLuminanceValue(int value) => Math.Clamp(value, 0, 100);

        public bool GammaCorrection { get; set; } = true;

        /// <summary>
        /// Optional reactive lighting: scale zone brightness with CPU/GPU temperature without
        /// changing the user's chosen RGB hue. Off by default for existing configs.
        /// </summary>
        public bool ThermalLuminanceEnabled { get; set; }
        /// <summary>Brightness floor in percent, applied at and below ThermalLuminanceMinTempC.</summary>
        public int ThermalLuminanceMinPercent { get; set; } = DefaultThermalLuminanceMinPercent;
        /// <summary>Lower interpolation bound in C (0-100).</summary>
        public int ThermalLuminanceMinTempC { get; set; } = DefaultThermalLuminanceMinTempC;
        /// <summary>Upper interpolation bound in C (0-100); at or above it brightness is 100%.</summary>
        public int ThermalLuminanceMaxTempC { get; set; } = DefaultThermalLuminanceMaxTempC;

        /// <summary>Up to five recently confirmed custom LED colours, stored as #RRGGBB.</summary>
        public List<string> RecentCustomColors { get; set; } = new List<string>();

        /// <summary>Legacy field kept for config compatibility; visibility is now decided by the --tray launch flag.</summary>
        public bool StartMinimized { get; set; } = true;
        /// <summary>
        /// Fan engine polling interval in milliseconds. App clamps the live engine to
        /// 2000..10000, so the default matches that floor exactly and a fresh config.json
        /// never shows an interval the running engine would silently raise.
        /// </summary>
        public int PollingIntervalMs { get; set; } = 2000;

        /// <summary>Tab activated when the main window is created (LEDS / THERMALS / SENSORS / MISC).</summary>
        public string StartupTab { get; set; } = "LEDS";

        /// <summary>
        /// THERMALS pump card placement: PROPOSAL (bottom-right card) or HEADER_STRIP (previous layout).
        /// Missing/old configs use the proposed layout; the THERMALS card can switch back instantly.
        /// </summary>
        public string PumpCardStyle { get; set; } = "PROPOSAL";

        /// <summary>Last global brightness command. The hardware master stays at MAX; this mirrors all zone sliders.</summary>
        public byte GlobalBrightnessStep { get; set; } = 15;

        public string LastLedProfile { get; set; } = string.Empty;
        public string LastThermalProfile { get; set; } = string.Empty;
        public bool LogHardwareCalls { get; set; } = true;

        /// <summary>
        /// TUNING (optional PawnIO overclocking). Off by default: a saved OC profile is only
        /// re-applied on startup when this is explicitly checked, so an unstable undervolt can
        /// never cause a boot loop.
        /// </summary>
        public bool ApplyTuningProfileOnStartup { get; set; }
        /// <summary>
        /// PawnIO kernel-driver support: explicit opt-in AND the persisted master switch. Written
        /// whenever PAWNIO OC is toggled in the TUNING tab, applied through
        /// <see cref="Services.PawnIoOcService.SetEnabled"/> before the fan engine starts, and
        /// honoured again on the next launch. When OFF AWR7+ will not use PawnIO at all: no device
        /// opened, no module loaded, CPU die telemetry unavailable. Existing config.json files
        /// without this field migrate to false (default).
        /// </summary>
        public bool PawnIoEnabled { get; set; }
        /// <summary>Last saved/loaded tuning profile name; applied on startup only when opted in.</summary>
        public string LastTuningProfile { get; set; } = string.Empty;

        /// <summary>THERMAL ALERT: pulse case LEDs red on overheating or AIO pump failure.</summary>
        public bool ThermalAlertEnabled { get; set; }
        /// <summary>Critical temperature in C; valid range 0-100.</summary>
        public int ThermalAlertThresholdC { get; set; } = 85;

        /// <summary>
        /// CPU: Smart Zone observer preset (Fast / Balanced / Damped / Custom). Saved
        /// immediately when changed in the THERMALS header; never part of ACCEPT/DISCARD.
        /// </summary>
        public CpuSmartProfile CpuSmartProfile { get; set; } = CpuSmartProfile.Balanced;
        /// <summary>
        /// Custom rise time constant in seconds [1..60]; used while the profile is Custom.
        /// </summary>
        public double CpuSmartRiseTauSec { get; set; } = 8.0;
        /// <summary>Custom fall time constant in seconds [2..120]; used while the profile is Custom.</summary>
        public double CpuSmartFallTauSec { get; set; } = 24.0;
        /// <summary>
        /// Custom maximum Lead-Lag lead in C [0..55]; used while the profile is Custom.
        /// Old configs saved with the previous 34 default are harmless: the Balanced /
        /// Damped / Fast presets always take their values from CpuSmartTuning.ForPreset.
        /// </summary>
        public int CpuSmartMaxBoostC { get; set; } = 30;
        /// <summary>Custom idle deadzone in percent [0..40]; used while the profile is Custom.</summary>
        public int CpuSmartDeadzonePercent { get; set; } = 12;
        /// <summary>
        /// CPU: Smart Zone load-curve exponent [0.50..2.00], config-only (no UI control).
        /// 0.80 is slightly concave: a 2-4 thread game at 20-35 % total CPU already gets a
        /// useful Lead-Lag boost, while 1.25 (the old convex curve) suppressed it. Clamped on
        /// Load and ToJson/Save only, so old config.json files simply inherit the default.
        /// </summary>
        public double CpuSmartLoadExponent { get; set; } = CpuSmartTuning.DefaultLoadExponent;

        // Window geometry. -1 means "not saved yet" and centers the window on first launch.
        public double WindowWidth { get; set; } = DefaultWindowWidth;
        public double WindowHeight { get; set; } = DefaultWindowHeight;
        public double WindowLeft { get; set; } = -1;
        public double WindowTop { get; set; } = -1;
        public bool WindowMaximized { get; set; }

        /// <summary>Sensor table column widths. Users can resize them by dragging header grips.</summary>
        public Dictionary<string, double> SensorColumnWidths { get; set; } = DefaultSensorColumnWidths();

        /// <summary>Legacy labels from the removed SENSORS rename UI; still displayed when present in config.</summary>
        public Dictionary<string, string> SensorNames { get; set; } = new Dictionary<string, string>();
        public List<LedZoneState> Zones { get; set; } = new List<LedZoneState>
        {
            new LedZoneState { Zone = LedZone.AlienHead },
            new LedZoneState { Zone = LedZone.Left },
            new LedZoneState { Zone = LedZone.Right }
        };
        public List<FanConfig> Fans { get; set; } = new List<FanConfig>
        {
            FanConfig.DefaultFor(FanId.Cpu),
            FanConfig.DefaultFor(FanId.Top),
            FanConfig.DefaultFor(FanId.Front)
        };

        public static Dictionary<string, double> DefaultSensorColumnWidths() => new Dictionary<string, double>
        {
            ["SENSOR"] = 430,
            ["CURRENT"] = 140,
            ["MIN"] = 130,
            ["MAX"] = 130,
            ["AVERAGE"] = 140
        };

        public void EnsureSensorColumnDefaults()
        {
            SensorColumnWidths ??= DefaultSensorColumnWidths();
            SensorNames ??= new Dictionary<string, string>();

            // The CATEGORY column was removed; migrate its old default width into SENSOR once.
            if (SensorColumnWidths.Remove("CATEGORY") &&
                SensorColumnWidths.TryGetValue("SENSOR", out var oldSensorWidth) &&
                Math.Abs(oldSensorWidth - 320.0) < 1.0)
            {
                SensorColumnWidths["SENSOR"] = DefaultSensorColumnWidths()["SENSOR"];
            }

            foreach (var pair in DefaultSensorColumnWidths())
            {
                if (!SensorColumnWidths.TryGetValue(pair.Key, out var width) || width <= 0 || double.IsNaN(width))
                    SensorColumnWidths[pair.Key] = pair.Value;
            }
        }

        /// <summary>Strict #RRGGBB parser shared by config sanitizing and the LED recent swatches.</summary>
        public static bool TryParseHexColor(string value, out byte r, out byte g, out byte b)
        {
            r = g = b = 0;
            var text = value?.Trim();
            if (text == null || text.Length != 7 || text[0] != '#') return false;
            if (!byte.TryParse(text.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)) return false;
            if (!byte.TryParse(text.Substring(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)) return false;
            return byte.TryParse(text.Substring(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
        }

        public void SanitizeRecentCustomColors()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var clean = new List<string>();
            foreach (var entry in RecentCustomColors ?? new List<string>())
            {
                if (!TryParseHexColor(entry, out var r, out var g, out var b)) continue;
                var hex = $"#{r:X2}{g:X2}{b:X2}";
                if (!seen.Add(hex)) continue;
                clean.Add(hex);
                if (clean.Count == MaxRecentCustomColors) break;
            }
            RecentCustomColors = clean;
        }

        /// <summary>Prepends a confirmed picker colour, deduplicates and keeps only five entries.</summary>
        public void AddRecentCustomColor(byte r, byte g, byte b)
        {
            var hex = $"#{r:X2}{g:X2}{b:X2}";
            RecentCustomColors ??= new List<string>();
            RecentCustomColors.RemoveAll(c => string.Equals(c, hex, StringComparison.OrdinalIgnoreCase));
            RecentCustomColors.Insert(0, hex);
            if (RecentCustomColors.Count > MaxRecentCustomColors)
                RecentCustomColors.RemoveRange(MaxRecentCustomColors,
                    RecentCustomColors.Count - MaxRecentCustomColors);
        }

        /// <summary>Clamps every config-only luminance tuning value before it is used or saved.</summary>
        public void NormalizeThermalLuminance()
        {
            ThermalLuminanceMinPercent = ClampThermalLuminanceValue(ThermalLuminanceMinPercent);
            ThermalLuminanceMinTempC = ClampThermalLuminanceValue(ThermalLuminanceMinTempC);
            ThermalLuminanceMaxTempC = ClampThermalLuminanceValue(ThermalLuminanceMaxTempC);
        }

        /// <summary>Clamps the CPU: Smart Zone custom values; missing keys keep the defaults.</summary>
        public void NormalizeCpuSmart()
        {
            CpuSmartRiseTauSec = CpuSmartTuning.ClampRise(CpuSmartRiseTauSec);
            CpuSmartFallTauSec = CpuSmartTuning.ClampFall(CpuSmartFallTauSec);
            CpuSmartMaxBoostC = CpuSmartTuning.ClampBoost(CpuSmartMaxBoostC);
            CpuSmartDeadzonePercent = CpuSmartTuning.ClampDeadzone(CpuSmartDeadzonePercent);
            CpuSmartLoadExponent = CpuSmartTuning.ClampLoadExponent(CpuSmartLoadExponent);
        }

        /// <summary>
        /// Tuning handed to the fan engine. Presets come from CpuSmartTuning.ForPreset; the
        /// Custom profile uses exactly the four persisted config.json values. The load-curve
        /// exponent is config-only and applies to every profile.
        /// </summary>
        public CpuSmartTuning GetCpuSmartTuning()
        {
            var exponent = CpuSmartLoadExponent;
            return CpuSmartProfile == CpuSmartProfile.Custom
                ? new CpuSmartTuning(CpuSmartProfile.Custom, CpuSmartRiseTauSec, CpuSmartFallTauSec,
                    CpuSmartMaxBoostC, CpuSmartDeadzonePercent, exponent)
                : CpuSmartTuning.ForPreset(CpuSmartProfile, exponent);
        }

        public static JsonSerializerOptions JsonOptions { get; } = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public static AppSettings Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return new AppSettings();
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions) ?? new AppSettings();
                loaded.ThermalAlertThresholdC = ClampThermalAlertThreshold(loaded.ThermalAlertThresholdC);
                loaded.NormalizeThermalLuminance();
                loaded.NormalizeCpuSmart();
                loaded.SanitizeRecentCustomColors(); // old configs have no field; null/junk entries are dropped
                return loaded;
            }
            catch
            {
                return new AppSettings();
            }
        }

        /// <summary>
        /// Normalizes the live values and serializes them on the caller's thread. The
        /// background settings writer only performs file I/O with this string, so it never
        /// walks a settings object the UI might be mutating at the same moment.
        /// </summary>
        public string ToJson()
        {
            ThermalAlertThresholdC = ClampThermalAlertThreshold(ThermalAlertThresholdC);
            NormalizeThermalLuminance();
            NormalizeCpuSmart();
            SanitizeRecentCustomColors();
            return JsonSerializer.Serialize(this, JsonOptions);
        }

        /// <summary>Atomic config write: the temp file receives the full content first, then
        /// a single File.Move swaps it into place, so a crash can never truncate config.json.</summary>
        public static void WriteJsonFile(string path, string json)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }

        public void Save(string path) => WriteJsonFile(path, ToJson());
    }
}
