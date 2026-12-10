using System;
using System.Windows;
using System.Windows.Media;
using WpfColor = System.Windows.Media.Color;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Keeps the whole UI in sync with the alienhead colour. Accent is reserved for graphics,
    /// curves, icons and borders; text stays platinum. Dark hues are perceptually compensated
    /// so red, violet and blue themes are as comfortable as cyan or green.
    /// </summary>
    public static class ThemeService
    {
        private const double FallbackHue = 195; // default cyan
        private const double MinAccentSaturation = 0.65;
        private const double MaxAccentSaturation = 0.85;
        private const double MaxDarkAccentSaturation = 0.80;
        private const double CalmAccentValue = 0.88;
        private const double DarkAccentValue = 0.94;
        private const double DimmedScale = 0.70;

        // Identical Apply requests (every ApplyAll/state write re-delivers the same head
        // colour) are skipped entirely: rebuilding eight resources for an unchanged
        // AlienHead is pure churn on the UI thread.
        private static bool _themeApplied;
        private static bool _lastDimmed;
        private static WpfColor _lastHeadColor;

        /// <summary>
        /// Applies the alienhead hue to all structural UI accents. When LEDs are OFF only the
        /// brightness drops - the selected colour itself is preserved.
        /// </summary>
        public static void Apply(WpfColor headColor, bool dimmed = false)
        {
            var app = Application.Current;
            if (app == null) return;
            if (_themeApplied && _lastHeadColor == headColor && _lastDimmed == dimmed) return;
            _themeApplied = true;
            _lastHeadColor = headColor;
            _lastDimmed = dimmed;

            var valueScale = dimmed ? DimmedScale : 1.0;
            UiDispatcher.Invoke(() =>
            {
                var (hue, saturation, value) = NormalizeAccent(headColor);

                UpdateBrush("Accent", FromHsv(hue, saturation, value * valueScale));
                UpdateBrush("AccentDim", FromHsv(hue, saturation, value * 0.49 * valueScale));
                UpdateBrush("AccentHover", FromHsv(hue, saturation, value * 0.40 * valueScale));
                UpdateBrush("AccentChecked", FromHsv(hue, saturation, value * 0.60 * valueScale));
                UpdateBrush("AccentPressed", FromHsv(hue, saturation, value * 0.32 * valueScale));
                UpdateBrush("AccentSelection", FromHsv(hue, saturation, value * 0.36 * valueScale));
                UpdateBrush("AccentSoft", FromHsv(hue, saturation, value * 0.25 * valueScale));
            });
        }

        public static WpfColor AccentColor(WpfColor headColor)
        {
            var (hue, saturation, value) = NormalizeAccent(headColor);
            return FromHsv(hue, saturation, value);
        }

        public static WpfColor DimColor(WpfColor headColor)
        {
            var (hue, saturation, value) = NormalizeAccent(headColor);
            return FromHsv(hue, saturation, value * 0.49);
        }

        /// <summary>
        /// HEAD text/logo colour: keeps the live hue but guarantees enough contrast against the
        /// dark header. Hardware colour and UI accents are never changed by this helper.
        /// </summary>
        public static WpfColor ReadableHeaderColor(WpfColor headColor)
        {
            var (hue, saturation, value) = ToHsv(headColor);
            saturation = Math.Clamp(saturation, MinAccentSaturation, MaxAccentSaturation);
            var candidate = FromHsv(hue, saturation, Math.Max(value, 0.82));

            var header = WpfColor.FromRgb(0x13, 0x18, 0x20);
            var white = WpfColor.FromRgb(0xFF, 0xFF, 0xFF);
            for (var i = 0; i < 8 && ContrastRatio(candidate, header) < 4.5; i++)
                candidate = Blend(candidate, white, 0.10);
            return candidate;
        }

        /// <summary>
        /// Optically dark hues (blue through violet and red) get a higher Value and a tighter
        /// saturation ceiling; greens/cyans stay calm at the standard matte-cyber level.
        /// </summary>
        private static (double Hue, double Saturation, double Value) NormalizeAccent(WpfColor headColor)
        {
            var (hue, saturation, _) = ToHsv(headColor);
            var darkHue = hue >= 210.0 || hue <= 25.0;
            var saturationCeiling = darkHue ? MaxDarkAccentSaturation : MaxAccentSaturation;
            saturation = Math.Clamp(saturation, MinAccentSaturation, saturationCeiling);
            var value = darkHue ? DarkAccentValue : CalmAccentValue;
            return (hue, saturation, value);
        }

        private static WpfColor Blend(WpfColor a, WpfColor b, double t)
            => WpfColor.FromRgb(
                (byte)Math.Round(a.R * (1.0 - t) + b.R * t),
                (byte)Math.Round(a.G * (1.0 - t) + b.G * t),
                (byte)Math.Round(a.B * (1.0 - t) + b.B * t));

        private static double ContrastRatio(WpfColor a, WpfColor b)
        {
            var la = RelativeLuminance(a);
            var lb = RelativeLuminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        private static double RelativeLuminance(WpfColor c)
            => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

        private static double Channel(byte value)
        {
            var s = value / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        private static void UpdateBrush(string key, WpfColor color)
        {
            var app = Application.Current;
            if (app == null) return;

            // Frozen like the XAML brushes it replaces: the render thread never clones or
            // marshals an immutable resource.
            var brush = new SolidColorBrush(color);
            brush.Freeze();

            // XAML brushes are frozen, so replace the resource instead of mutating its Color.
            var resources = app.Resources;
            if (resources.Contains(key))
            {
                resources[key] = brush;
                return;
            }

            foreach (var dictionary in resources.MergedDictionaries)
            {
                if (!dictionary.Contains(key)) continue;
                dictionary[key] = brush;
                return;
            }

            resources[key] = brush;
        }

        private static (double Hue, double Saturation, double Value) ToHsv(WpfColor color)
        {
            double r = color.R / 255.0;
            double g = color.G / 255.0;
            double b = color.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;

            if (delta < 0.055)
                return (FallbackHue, 0.0, max);

            double hue;
            if (max == r) hue = 60.0 * (((g - b) / delta) % 6.0);
            else if (max == g) hue = 60.0 * (((b - r) / delta) + 2.0);
            else hue = 60.0 * (((r - g) / delta) + 4.0);
            if (hue < 0) hue += 360.0;

            return (hue, delta / max, max);
        }

        private static WpfColor FromHsv(double hue, double saturation, double value)
        {
            hue = ((hue % 360.0) + 360.0) % 360.0;
            saturation = Math.Clamp(saturation, 0.0, 1.0);
            value = Math.Clamp(value, 0.0, 1.0);

            double c = value * saturation;
            double x = c * (1.0 - Math.Abs((hue / 60.0) % 2.0 - 1.0));
            double m = value - c;

            double r, g, b;
            if (hue < 60) { r = c; g = x; b = 0; }
            else if (hue < 120) { r = x; g = c; b = 0; }
            else if (hue < 180) { r = 0; g = c; b = x; }
            else if (hue < 240) { r = 0; g = x; b = c; }
            else if (hue < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }

            return WpfColor.FromRgb(ToByte(r + m), ToByte(g + m), ToByte(b + m));
        }

        private static byte ToByte(double value)
            => (byte)Math.Round(Math.Clamp(value, 0.0, 1.0) * 255.0);
    }
}
