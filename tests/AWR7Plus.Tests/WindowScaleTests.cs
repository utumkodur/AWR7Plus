using AWR7Plus.Models;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless coverage for MainWindow's universal LayoutTransform scale. The whole shell is
    /// designed against an 850-unit tall, 1460-unit wide baseline and then scaled uniformly to
    /// the client area, so 1200x760, 1080p, 1440p and 4K all stay readable edge-to-edge.
    /// </summary>
    public sealed class WindowScaleTests
    {
        [Fact]
        public void MinimumWindow_1280x760_IsWidthDrivenAndStaysAboveTheFloor()
        {
            // At the minimum window the 1460-wide baseline keeps the full logical layout:
            // 1280 / 1460 = 0.8767, above the 0.80 clamp floor, so nothing shrinks below it.
            var scale = WindowScale.Compute(1280, 760);
            Assert.Equal(1280 / WindowScale.BaselineWidth, scale, 3);
            Assert.InRange(scale, 0.87, 0.88);

            // The 1 px window border costs 2 px on each axis; the floor still holds.
            var bordered = WindowScale.Compute(1278, 758);
            Assert.InRange(bordered, 0.87, 0.88);
            Assert.True(bordered >= WindowScale.MinimumScale);
        }

        [Fact]
        public void FullHd_1920x1080_ScalesAbout127Percent()
        {
            var scale = WindowScale.Compute(1920, 1080);
            Assert.Equal(1080 / WindowScale.BaselineHeight, scale, 3);
            Assert.InRange(scale, 1.27, 1.28);
        }

        [Fact]
        public void Qhd_2560x1440_AndLeftTaskbarWorkArea_ScaleAbout169Percent()
        {
            // 2560x1440 at 100% DPI with a left-docked taskbar leaves a 2496x1440 work area.
            var expected = 1440 / WindowScale.BaselineHeight;
            Assert.Equal(expected, WindowScale.Compute(2560, 1440), 3);
            Assert.Equal(expected, WindowScale.Compute(2496, 1440), 3);
            Assert.InRange(expected, 1.69, 1.70);
        }

        [Fact]
        public void Uhd_3840x2160_IsCappedAtMaximumScale()
        {
            Assert.Equal(WindowScale.MaximumScale, WindowScale.Compute(3840, 2160));
        }

        [Fact]
        public void BaselineClient_1460x850_IsOneToOne()
        {
            Assert.Equal(1.0, WindowScale.Compute(WindowScale.BaselineWidth, WindowScale.BaselineHeight), 3);
        }

        [Fact]
        public void InvalidClientSize_KeepsIdentityScale()
        {
            Assert.Equal(1.0, WindowScale.Compute(0, 850));
            Assert.Equal(1.0, WindowScale.Compute(1460, 0));
            Assert.Equal(1.0, WindowScale.Compute(double.NaN, 850));
            Assert.Equal(1.0, WindowScale.Compute(1460, double.NaN));
            Assert.Equal(1.0, WindowScale.Compute(double.NegativeInfinity, 850));
        }

        [Fact]
        public void WidthNeverDrivesTheScale_BelowBaselineHeight()
        {
            // A very wide but short window must not upscale past what the height allows.
            var scale = WindowScale.Compute(3000, 700);
            Assert.Equal(700 / WindowScale.BaselineHeight, scale, 3);
        }

        [Fact]
        public void TinyClient_IsClampedToTheMinimumScale()
        {
            Assert.Equal(WindowScale.MinimumScale, WindowScale.Compute(900, 400));
        }

        [Fact]
        public void Overload_ScalesAgainstCustomBaselineAndClampsToItsOwnRange()
        {
            // CPU TEST dialog: 1040x700 logical baseline, 1.00..1.50 envelope.
            Assert.Equal(1.0, WindowScale.Compute(1040, 700, 1040, 700, 1.0, 1.5), 3);
            Assert.Equal(1.0, WindowScale.Compute(800, 600, 1040, 700, 1.0, 1.5), 3);
            Assert.Equal(1.25, WindowScale.Compute(2600, 875, 1040, 700, 1.0, 1.5), 3);
            Assert.Equal(1.5, WindowScale.Compute(4000, 3000, 1040, 700, 1.0, 1.5), 3);
        }

        [Fact]
        public void Overload_InvalidInputsFallBackToIdentity()
        {
            Assert.Equal(1.0, WindowScale.Compute(0, 700, 1040, 700, 1.0, 1.5), 3);
            Assert.Equal(1.0, WindowScale.Compute(1040, double.NaN, 1040, 700, 1.0, 1.5), 3);
            Assert.Equal(1.0, WindowScale.Compute(double.PositiveInfinity, 700, 1040, 700, 1.0, 1.5), 3);
            Assert.Equal(1.0, WindowScale.Compute(1040, 700, 0, 700, 1.0, 1.5), 3);
            Assert.Equal(1.0, WindowScale.Compute(1040, 700, 1040, double.NaN, 1.0, 1.5), 3);
        }
    }
}