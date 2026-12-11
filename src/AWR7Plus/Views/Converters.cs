using AWR7Plus.Models;
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AWR7Plus.Views
{
    public sealed class SensorValueConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is double d)
                return double.IsNaN(d) || double.IsInfinity(d) ? "--" : d.ToString("0.##", CultureInfo.InvariantCulture);
            return value?.ToString() ?? "--";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class StateTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b && b ? "SELECTED" : "IDLE";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b && !b;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b && !b;
    }

    public sealed class DarkTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is bool b && b ? "#0B0E13" : "#FFFFFF";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    /// <summary>
    /// Maps zone step + enabled flag to the glow opacity of zone artwork.
    /// Global brightness now moves every zone slider, so no second multiplier is applied here.
    /// </summary>
    public sealed class BrightnessOpacityConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            var step = values.Length > 0 && values[0] is byte b ? b : (byte)15;
            var enabled = values.Length > 1 && values[1] is bool on && on;

            if (!enabled)
                return 0.0;

            var zonePercent = AWR7Plus.Services.LedControllerService.StepToPercent(step) / 100.0;
            return parameter is string s && s.Equals("core", StringComparison.OrdinalIgnoreCase)
                ? 0.06 + zonePercent * 0.94
                : 0.02 + zonePercent * 0.60;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            var result = new object[targetTypes.Length];
            for (int i = 0; i < result.Length; i++) result[i] = Binding.DoNothing;
            return result;
        }
    }

    /// <summary>
    /// Display-only labels for the CPU TEST combo boxes. The bound values stay typed
    /// (<see cref="CpuTestMode"/>, <see cref="CpuTestInstructionSet"/>, <see cref="CpuTestPriority"/>, int minutes),
    /// so the view-model and the stress engine never see a display string. ConvertBack is a no-op
    /// because the combo boxes bind SelectedItem, not Text.
    /// </summary>
    public sealed class CpuTestOptionConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            switch (value)
            {
                case CpuTestMode mode:
                    switch (mode)
                    {
                        case CpuTestMode.BenchmarkSingleCore: return "Benchmark - single core";
                        case CpuTestMode.BenchmarkMultiCore: return "Benchmark - multi-core";
                        case CpuTestMode.StressCpu: return "Stress - CPU only";
                        case CpuTestMode.StressCpuMemory: return "Stress - CPU + memory";
                        default: return mode.ToString();
                    }

                case CpuTestInstructionSet instructionSet:
                    switch (instructionSet)
                    {
                        case CpuTestInstructionSet.Scalar: return "Scalar (x86)";
                        case CpuTestInstructionSet.Sse42: return "SSE4.2";
                        case CpuTestInstructionSet.Avx2Fma3: return "AVX2 + FMA3";
                        case CpuTestInstructionSet.HeavyAvx2Fma3: return "AVX2 + FMA3 (heavy)";
                        default: return instructionSet.ToString();
                    }

                case CpuTestPriority priority:
                    switch (priority)
                    {
                        case CpuTestPriority.BelowNormal: return "Below normal";
                        case CpuTestPriority.Normal: return "Normal";
                        case CpuTestPriority.AboveNormal: return "Above normal";
                        case CpuTestPriority.High: return "High";
                        default: return priority.ToString();
                    }

                // Duration presets are plain minutes; 0 means "run until the user stops it".
                case int minutes when targetType == typeof(string) || targetType == typeof(object):
                    if (minutes <= 0) return "Infinite (until stopped)";
                    if (minutes == 1) return "1 minute";
                    return minutes.ToString(CultureInfo.InvariantCulture) + " minutes";
            }

            return value?.ToString() ?? string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
