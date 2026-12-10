using System;
using System.Windows;
using AWR7Plus.Models;
using AWR7Plus.Views;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless coverage for the shell's 1080p / left-docked-taskbar / DPI windowing rules.
    /// No window is created: the math is pure so it can run on any CI agent.
    /// </summary>
    public sealed class WindowPlacementTests
    {
        private static readonly Rect WorkAreaLeftTaskbar1080p =
            new Rect(60, 0, 1860, 1040); // 1920x1080, 60 px left taskbar, 40 px bottom taskbar

        [Fact]
        public void Defaults_AreSafeFor1080p()
        {
            Assert.Equal(1860, AppSettings.DefaultWindowWidth);
            Assert.Equal(1120, AppSettings.DefaultWindowHeight);
            Assert.Equal(1280, AppSettings.MinWindowWidth);
            Assert.Equal(760, AppSettings.MinWindowHeight);

            var bounds = WindowPlacement.FitToWorkArea(WorkAreaLeftTaskbar1080p,
                AppSettings.DefaultWindowWidth, AppSettings.DefaultWindowHeight,
                -1, -1, hasSavedPosition: false,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            // Width fits the work area; the 1120 height is clamped to the 1040 px work area.
            Assert.Equal(1860, bounds.Width);
            Assert.Equal(1040, bounds.Height);
            Assert.Equal(60 + (1860 - 1860) / 2.0, bounds.Left);
            Assert.Equal(0, bounds.Top);
        }

        [Fact]
        public void StartupDefault_OpensFull1860x1120_On1440pWorkArea()
        {
            // 2560x1440 at 100% DPI with a left-docked taskbar leaves a 2496x1440 work area:
            // 88% of it is larger than the default, so the window opens at the full 1860x1120.
            var workArea = new Rect(0, 0, 2496, 1440);
            var bounds = WindowPlacement.FitDefaultToWorkArea(workArea,
                AppSettings.DefaultWindowWidth, AppSettings.DefaultWindowHeight,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            Assert.Equal(1860, bounds.Width, 3);
            Assert.Equal(1120, bounds.Height, 3);
            Assert.Equal((2496 - 1860) / 2.0, bounds.Left, 3);
            Assert.Equal((1440 - 1120) / 2.0, bounds.Top, 3);
        }

        [Fact]
        public void StartupDefault_ScalesDownTo88Percent_On1080p()
        {
            var workArea = new Rect(0, 0, 1920, 1040);
            var bounds = WindowPlacement.FitDefaultToWorkArea(workArea,
                AppSettings.DefaultWindowWidth, AppSettings.DefaultWindowHeight,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            Assert.Equal(1920 * 0.88, bounds.Width, 3);
            Assert.Equal(1040 * 0.88, bounds.Height, 3);
            Assert.Equal((1920 - bounds.Width) / 2.0, bounds.Left, 3);
            Assert.Equal((1040 - bounds.Height) / 2.0, bounds.Top, 3);
            Assert.True(bounds.Width >= AppSettings.MinWindowWidth);
            Assert.True(bounds.Height >= AppSettings.MinWindowHeight);
        }

        [Fact]
        public void StartupDefault_RelaxesMinimum_On1366x768WorkArea()
        {
            // 88% of a small work area is below the configured minimums; the minimums are
            // relaxed to the work area so the window still fits without overflowing.
            var workArea = new Rect(0, 0, 1366, 728);
            var bounds = WindowPlacement.FitDefaultToWorkArea(workArea,
                AppSettings.DefaultWindowWidth, AppSettings.DefaultWindowHeight,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            Assert.Equal(1280, bounds.Width, 3);
            Assert.Equal(728, bounds.Height, 3);
            Assert.Equal((1366 - 1280) / 2.0, bounds.Left, 3);
            Assert.Equal(0, bounds.Top, 3);
        }

        [Fact]
        public void StartupDefault_UpgradesTheOld1480x900Default()
        {
            // A config still holding the previous 1480x900 startup size is treated as pristine:
            // the next launch takes the new 1860x1120 default instead of the stale one.
            Assert.True(AppSettings.IsLegacyDefaultSize(1480, 900));
            Assert.True(AppSettings.IsLegacyDefaultSize(1480.0, 900.0 - 1e-9));
            Assert.False(AppSettings.IsLegacyDefaultSize(1860, 1120));
            Assert.False(AppSettings.IsLegacyDefaultSize(1479, 900));
            Assert.False(AppSettings.IsLegacyDefaultSize(1480, 901));
        }

        [Fact]
        public void OversizedSavedWindow_IsClampedToWorkArea()
        {
            // The old defaults (1800x1150) used to overflow a 1080p work area.
            var bounds = WindowPlacement.FitToWorkArea(WorkAreaLeftTaskbar1080p,
                1800, 1150, 900, 600, hasSavedPosition: true,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            // Height is clamped to the 1040 px work area; the saved 900 px left is pulled back.
            Assert.Equal(1800, bounds.Width);
            Assert.Equal(1040, bounds.Height);
            Assert.Equal(60 + (1860 - 1800), bounds.Left);
            Assert.Equal(0, bounds.Top);
        }

        [Fact]
        public void SavedOffscreenPosition_IsPulledIntoWorkArea()
        {
            var bounds = WindowPlacement.FitToWorkArea(WorkAreaLeftTaskbar1080p,
                1200, 760, -5000, 5000, hasSavedPosition: true,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            Assert.Equal(60, bounds.Left);
            Assert.Equal(1040 - 760, bounds.Top);
        }

        [Fact]
        public void Minimum_IsHonouredWhenWorkAreaAllowsIt()
        {
            var bounds = WindowPlacement.FitToWorkArea(WorkAreaLeftTaskbar1080p,
                600, 400, -1, -1, hasSavedPosition: false,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            Assert.Equal(AppSettings.MinWindowWidth, bounds.Width);
            Assert.Equal(AppSettings.MinWindowHeight, bounds.Height);
        }

        [Fact]
        public void Minimum_IsRelaxedWhenWorkAreaIsSmaller()
        {
            var tinyArea = new Rect(0, 0, 1000, 600);
            var bounds = WindowPlacement.FitToWorkArea(tinyArea,
                400, 300, -1, -1, hasSavedPosition: false,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            Assert.Equal(1000, bounds.Width);
            Assert.Equal(600, bounds.Height);
            Assert.Equal(0, bounds.Left);
            Assert.Equal(0, bounds.Top);
        }

        [Fact]
        public void PhysicalWorkArea_IsConvertedToDipsAt150Percent()
        {
            // 1920x1080 physical at 150% scaling becomes 1280x720 WPF DIPs.
            var dip = WindowPlacement.PhysicalToDipRect(0, 0, 1920, 1080, 144, 144);

            Assert.Equal(1280, dip.Width, 3);
            Assert.Equal(720, dip.Height, 3);

            var bounds = WindowPlacement.FitToWorkArea(dip,
                AppSettings.DefaultWindowWidth, AppSettings.DefaultWindowHeight,
                -1, -1, hasSavedPosition: false,
                AppSettings.MinWindowWidth, AppSettings.MinWindowHeight);

            Assert.Equal(1280, bounds.Width);
            Assert.Equal(720, bounds.Height);
        }

        [Fact]
        public void DpiFallback_TreatsZeroOrBogusDpiAs96()
        {
            var dip = WindowPlacement.PhysicalToDipRect(0, 0, 1920, 1080, 0, 0);
            Assert.Equal(1920, dip.Width);
            Assert.Equal(1080, dip.Height);
        }

        [Fact]
        public void SensorColumnFill_UsesRemainingWidthAndReserve()
        {
            var fill = SensorsView.ComputeSensorFillWidth(1920, 540, System.Windows.SystemParameters.VerticalScrollBarWidth);
            var expected = 1920 - 540 - System.Windows.SystemParameters.VerticalScrollBarWidth - 6;
            Assert.Equal(expected, fill, 3);
            Assert.True(fill > 260);
        }

        [Fact]
        public void SensorColumnFill_ReturnsNaNBellowMinimum()
        {
            Assert.True(double.IsNaN(SensorsView.ComputeSensorFillWidth(800, 540, 17)));
            Assert.True(double.IsNaN(SensorsView.ComputeSensorFillWidth(double.NaN, 540, 17)));
            Assert.True(double.IsNaN(SensorsView.ComputeSensorFillWidth(0, 540, 17)));
        }

        [Fact]
        public void SensorColumnFill_NeverGoesNegative()
        {
            var fill = SensorsView.ComputeSensorFillWidth(2000, 970, 17);
            Assert.False(double.IsNaN(fill));
            Assert.Equal(2000 - 970 - 17 - 6, fill, 3);
        }
    }
}
