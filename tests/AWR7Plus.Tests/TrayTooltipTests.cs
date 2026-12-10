using System;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless checks for the tray tooltip formatter. BuildToolTip is a pure static helper,
    /// so no tray icon, message loop, WMI interface or vendor GPU driver is needed here.
    /// </summary>
    public sealed class TrayTooltipTests
    {
        [Theory]
        [InlineData("pr0_AI", "pr0_AI", 32, 31, 34, 29)]
        [InlineData("none", "none", -1, -1, -1, -1)]
        [InlineData("Balanced", "Silent", 100, 99, 98, 97)]
        [InlineData("a_very_long_led_profile_name_that_never_fits_anywhere",
            "an_even_longer_thermal_profile_name_that_never_fits", 100, 100, 100, 100)]
        [InlineData("", "", 0, 0, 0, 0)]
        public void BuildToolTip_AlwaysStaysWithin127CharactersAndCarriesNoJunk(string led, string thermal,
            int mbCpu, int cpuDuty, int gpuCore, int gpuDuty)
        {
            var tooltip = TrayService.BuildToolTip(led, thermal, mbCpu, cpuDuty, gpuCore, gpuDuty);

            Assert.True(tooltip.Length <= 127,
                $"Tooltip is {tooltip.Length} characters: [{tooltip.Replace("\n", "\\n")}]");
            Assert.Equal(4, tooltip.Split('\n').Length);
            // No app name/version and no RPM numbers anywhere.
            Assert.DoesNotContain("AWR7+", tooltip);
            Assert.DoesNotContain("rpm", tooltip, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void BuildToolTip_UsesTheExactFourLineLayout()
        {
            var tooltip = TrayService.BuildToolTip("test_test_test_test", "test_test_test_test",
                40, 31, 34, 29);

            var expected =
                "LED: test_test_test_test\n" +
                "Thermal: test_test_test_test\n" +
                "CPU: 40°C (31%)\n" +
                "GPU: 34°C (29%)";
            Assert.Equal(expected, tooltip);
            Assert.DoesNotContain("…", tooltip);
        }

        [Fact]
        public void BuildToolTip_UsesDashesForUnreadValues()
        {
            var tooltip = TrayService.BuildToolTip("none", "none", -1, -1, -1, -1);

            var expected =
                "LED: none\n" +
                "Thermal: none\n" +
                "CPU: -- (--%)\n" +
                "GPU: -- (--%)";
            Assert.Equal(expected, tooltip);
        }

        [Fact]
        public void BuildToolTip_KeepsThirtyFiveCharNamesUntruncated()
        {
            var longLed = new string('L', 35);
            var longThermal = new string('T', 35);

            var tooltip = TrayService.BuildToolTip(longLed, longThermal, 42, 40, 45, 44);

            Assert.Equal(
                $"LED: {longLed}\n" +
                $"Thermal: {longThermal}\n" +
                "CPU: 42°C (40%)\n" +
                "GPU: 45°C (44%)", tooltip);
            Assert.True(tooltip.Length <= 127, $"Tooltip is {tooltip.Length} characters.");
            Assert.DoesNotContain("…", tooltip);
        }

        [Fact]
        public void BuildToolTip_GivesBothNamesUpToTheFullBudgetBeforeTruncating()
        {
            // The two telemetry lines are only ~15 characters each: a 40-char LED name and a
            // 40-char Thermal name still fit side by side without any ellipsis.
            var longLed = new string('L', 40);
            var longThermal = new string('T', 40);

            var tooltip = TrayService.BuildToolTip(longLed, longThermal, 99, 9, 99, 9);

            Assert.Equal(
                $"LED: {longLed}\n" +
                $"Thermal: {longThermal}\n" +
                "CPU: 99°C (9%)\n" +
                "GPU: 99°C (9%)", tooltip);
            Assert.True(tooltip.Length <= 127, $"Tooltip is {tooltip.Length} characters.");
            Assert.DoesNotContain("…", tooltip);
        }

        [Fact]
        public void BuildToolTip_TruncatesFairlyOnlyWhenBothNamesCannotFit()
        {
            // Two 60-char names cannot fit in the ~80-char name budget: both are shortened and
            // the shorter name may spend the longer name's leftover before its own cut.
            var tooltip = TrayService.BuildToolTip(
                new string('L', 60), new string('T', 61), 100, 100, 100, 100);

            Assert.True(tooltip.Length <= 127);
            Assert.Contains("…", tooltip);
            Assert.StartsWith("LED: ", tooltip);
            Assert.Equal(4, tooltip.Split('\n').Length);
            Assert.EndsWith("GPU: 100°C (100%)", tooltip);
        }

        /// <summary>
        /// NOTIFYICONDATAW layout guard for the pure Win32 tooltip: the full struct (szTip 128,
        /// szInfo 256, szInfoTitle 64, guidItem, hBalloonIcon) must marshal to 976 bytes on x64
        /// or Shell_NotifyIconW would reject the update and the old cap would kick in.
        /// </summary>
        [Fact]
        public void NotifyIconDataW_MarshalsToExactly976BytesOnX64()
        {
            Assert.True(Environment.Is64BitProcess, "The release build is win-x64 only.");
            Assert.Equal(976, TrayService.NotifyIconDataWSize);
        }
    }
}
