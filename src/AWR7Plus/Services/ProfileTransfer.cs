using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using AWR7Plus.Models;
using Microsoft.Win32;

namespace AWR7Plus.Services
{
    /// <summary>
    /// JSON export and import for saved LED / thermal profiles. The validators are pure helpers
    /// (no dialogs, no hardware) so they can be exercised by headless tests. Profile files stay
    /// UTF-8 without BOM, exactly like ProfileStore writes them.
    /// </summary>
    public static class ProfileTransfer
    {
        public const string JsonFilter = "JSON Profile (*.json)|*.json";

        private const int MaxCurvePoints = 20;
        private const int MaxProfileNameLength = 64;
        private static readonly string[] ReservedNames =
        {
            "none", "custom", "auto", "alienware default"
        };

        /// <summary>Opens the system save picker seeded with the current profile name.</summary>
        public static string PickExportPath(string module, string profileName)
        {
            var dialog = new SaveFileDialog
            {
                Title = $"Export {module} profile",
                Filter = JsonFilter,
                FilterIndex = 1,
                AddExtension = true,
                DefaultExt = ".json",
                OverwritePrompt = true,
                FileName = SafeFileName(profileName, "profile"),
                InitialDirectory = DirectoryFor(module)
            };
            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded) return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        /// <summary>Opens the system open picker rooted in the matching profile folder.</summary>
        public static string PickImportPath(string module)
        {
            var dialog = new OpenFileDialog
            {
                Title = $"Import {module} profile",
                Filter = JsonFilter,
                FilterIndex = 1,
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = DirectoryFor(module)
            };
            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded) return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        public static string DirectoryFor(string module)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "profiles", module ?? string.Empty);
            Directory.CreateDirectory(path);
            return path;
        }

        public static bool TryReadText(string path, out string json, out string error)
        {
            json = string.Empty;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(path)) { error = "no file selected"; return false; }
            try
            {
                json = File.ReadAllText(path, Encoding.UTF8);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Atomic UTF-8 (no BOM) write, matching ProfileStore exactly.</summary>
        public static bool TryWrite<T>(string path, T profile, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(path) || profile == null)
            {
                error = "nothing to export";
                return false;
            }
            try
            {
                var full = Path.GetFullPath(path);
                if (!full.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) full += ".json";
                var folder = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                var tmp = full + ".tmp";
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    writer.Write(JsonSerializer.Serialize(profile, AppSettings.JsonOptions));
                File.Move(tmp, full, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Validates and clamps a LED profile. Never touches dialogs or hardware.</summary>
        public static bool TryParseLedProfile(string json, out LedProfile profile, out string error)
        {
            profile = null;
            error = string.Empty;
            LedProfileDto dto;
            if (!TryDeserialize<LedProfileDto>(json, out dto, out error)) return false;
            if (dto.Zones == null || dto.Zones.Count == 0)
            {
                error = "no LED zones found in the file";
                return false;
            }

            var zones = new List<LedZoneState>();
            var seen = new HashSet<LedZone>();
            foreach (var item in dto.Zones)
            {
                if (item == null) continue;
                if (!TryReadEnum(item.Zone, out LedZone zone) || !IsLedZone(zone)) continue;
                if (!seen.Add(zone)) continue;
                zones.Add(new LedZoneState
                {
                    Zone = zone,
                    R = ClampByte(item.R, 255),
                    G = ClampByte(item.G, 255),
                    B = ClampByte(item.B, 255),
                    BrightnessStep = LedControllerService.NormalizeStep(ClampByte(item.BrightnessStep, 15)),
                    Enabled = item.Enabled
                });
            }
            if (zones.Count == 0)
            {
                error = "no supported LED zones (expected AlienHead, Left or Right)";
                return false;
            }

            profile = new LedProfile
            {
                Name = SafeName(dto.Name, "LED"),
                SavedAt = DateTime.Now,
                Gamma = dto.Gamma,
                ThermalLuminanceEnabled = dto.ThermalLuminanceEnabled,
                GlobalBrightnessStep = LedControllerService.NormalizeStep(ClampByte(dto.GlobalBrightnessStep, 15)),
                Zones = zones
            };
            return true;
        }

        /// <summary>Validates and clamps a thermal profile. Never touches dialogs or hardware.</summary>
        public static bool TryParseThermalProfile(string json, out ThermalProfile profile, out string error)
        {
            profile = null;
            error = string.Empty;
            ThermalProfileDto dto;
            if (!TryDeserialize<ThermalProfileDto>(json, out dto, out error)) return false;
            if (dto.Fans == null || dto.Fans.Count == 0)
            {
                error = "no fan channels found in the file";
                return false;
            }

            var fans = new List<FanConfig>();
            var seen = new HashSet<FanId>();
            foreach (var item in dto.Fans)
            {
                if (item == null) continue;
                if (!TryReadEnum(item.Id, out FanId id) || !Enum.IsDefined(typeof(FanId), id)) continue;
                if (!seen.Add(id)) continue;

                var sensor = TryReadEnum(item.Sensor, out SensorId parsedSensor) && IsSupportedSensor(parsedSensor)
                    ? parsedSensor
                    : FanConfig.DefaultFor(id).Sensor;
                var mode = TryReadEnum(item.Mode, out FanControlMode parsedMode)
                    ? parsedMode
                    : FanControlMode.Curve;

                var points = (item.Points ?? new List<CurvePointDto>())
                    .Where(p => p != null)
                    .Select(p => new CurvePoint(Clamp(p.Temperature, 0, 100), Clamp(p.Pwm, 0, 100)))
                    .OrderBy(p => p.Temperature)
                    .Take(MaxCurvePoints)
                    .ToList();
                if (points.Count == 0) points = FanConfig.DefaultCurve(sensor);

                fans.Add(new FanConfig
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(item.Name) ? id.ToString() : item.Name.Trim(),
                    CustomName = (item.CustomName ?? string.Empty).Trim(),
                    Sensor = sensor,
                    Mode = mode,
                    FixedPwm = Clamp(item.FixedPwm, 0, 100),
                    HysteresisC = Clamp(item.HysteresisC, 0, 15),
                    SmoothingStepPercent = Clamp(item.SmoothingStepPercent, 0, 100),
                    StepUpPercentPerSec = Clamp(item.StepUpPercentPerSec, 0.0, 100.0),
                    StepDownPercentPerSec = Clamp(item.StepDownPercentPerSec, 0.0, 100.0),
                    ZeroRpmEnabled = item.ZeroRpmEnabled,
                    RpmFilterEnabled = item.RpmFilterEnabled,
                    Points = points
                });
            }
            if (fans.Count == 0)
            {
                error = "no supported fan channels (expected CPU_FAN, TOP_FAN or FRONT_FAN)";
                return false;
            }

            profile = new ThermalProfile
            {
                Name = SafeName(dto.Name, "THERMAL"),
                SavedAt = DateTime.Now,
                Fans = fans
            };
            return true;
        }

        private static bool TryDeserialize<T>(string json, out T value, out string error) where T : class
        {
            value = null;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(json)) { error = "the file is empty"; return false; }
            try
            {
                value = JsonSerializer.Deserialize<T>(json, AppSettings.JsonOptions);
                if (value != null) return true;
                error = "the file does not contain a profile object";
                return false;
            }
            catch (Exception ex) when (ex is JsonException || ex is NotSupportedException || ex is ArgumentException)
            {
                error = $"invalid JSON ({ex.Message})";
                return false;
            }
        }

        private static bool TryReadEnum<T>(JsonElement element, out T value) where T : struct, Enum
        {
            if (element.ValueKind == JsonValueKind.String)
                return Enum.TryParse(element.GetString(), true, out value);
            if (element.ValueKind == JsonValueKind.Number)
                return Enum.TryParse(element.GetRawText(), true, out value);
            value = default;
            return false;
        }

        private static bool IsLedZone(LedZone zone)
            => zone == LedZone.AlienHead || zone == LedZone.Left || zone == LedZone.Right;

        private static bool IsSupportedSensor(SensorId sensor)
            => Enum.IsDefined(typeof(SensorId), sensor) ||
               ((int)sensor >= 0x40 && (int)sensor <= 0x4F);

        private static int Clamp(int value, int min, int max) => Math.Clamp(value, min, max);

        private static double Clamp(double value, double min, double max)
            => double.IsFinite(value) ? Math.Clamp(value, min, max) : min;

        private static byte ClampByte(int value, int max)
            => (byte)Math.Clamp(value, 0, max);

        private static string SafeName(string raw, string prefix)
        {
            var name = (raw ?? string.Empty).Trim();
            if (name.Length == 0 || ReservedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                name = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}";
            if (name.Length > MaxProfileNameLength) name = name.Substring(0, MaxProfileNameLength).TrimEnd();
            var builder = new StringBuilder(name.Length);
            foreach (var c in name)
                builder.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            return builder.ToString().Trim('_', ' ', '.');
        }

        private static string SafeFileName(string raw, string fallback)
        {
            var name = (raw ?? string.Empty).Trim();
            if (name.Length == 0 || ReservedNames.Contains(name, StringComparer.OrdinalIgnoreCase)) name = fallback;
            var builder = new StringBuilder(name.Length);
            foreach (var c in name)
                builder.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            return builder.ToString();
        }

        private sealed class LedProfileDto
        {
            public string Name { get; set; }
            public bool Gamma { get; set; } = true;
            public bool ThermalLuminanceEnabled { get; set; }
            public int GlobalBrightnessStep { get; set; } = 15;
            public List<LedZoneDto> Zones { get; set; }
        }

        private sealed class LedZoneDto
        {
            public JsonElement Zone { get; set; }
            public int R { get; set; } = 255;
            public int G { get; set; } = 90;
            public int B { get; set; }
            public int BrightnessStep { get; set; } = 15;
            public bool Enabled { get; set; } = true;
        }

        private sealed class ThermalProfileDto
        {
            public string Name { get; set; }
            public List<FanDto> Fans { get; set; }
        }

        private sealed class FanDto
        {
            public JsonElement Id { get; set; }
            public string Name { get; set; }
            public string CustomName { get; set; }
            public JsonElement Sensor { get; set; }
            public JsonElement Mode { get; set; }
            public int FixedPwm { get; set; } = 30;
            public int HysteresisC { get; set; } = 2;
            public int SmoothingStepPercent { get; set; } = 8;
            public double StepUpPercentPerSec { get; set; } = 8.0;
            public double StepDownPercentPerSec { get; set; } = 3.5;
            public bool ZeroRpmEnabled { get; set; }
            public bool RpmFilterEnabled { get; set; }
            public List<CurvePointDto> Points { get; set; }
        }

        private sealed class CurvePointDto
        {
            public int Temperature { get; set; }
            public int Pwm { get; set; }
        }
    }
}
