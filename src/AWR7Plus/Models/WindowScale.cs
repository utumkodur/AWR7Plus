using System;

namespace AWR7Plus.Models
{
    /// <summary>
    /// Pure root-shell scale math for MainWindow's LayoutTransform. The UI keeps an 850-unit
    /// tall, 1460-unit wide baseline and is scaled uniformly to the real client area, which
    /// keeps 1200x760, 1080p, 1440p and 4K readable with no black pillars.
    /// </summary>
    public static class WindowScale
    {
        public const double BaselineWidth = 1460.0;
        public const double BaselineHeight = 850.0;
        public const double MinimumScale = 0.80;
        public const double MaximumScale = 1.75;

        /// <summary>
        /// The smaller of the width/height fit ratios, clamped to 0.90..1.75. A non-positive
        /// or NaN client size returns 1.0 so the pre-layout shell keeps its designed size.
        /// </summary>
        public static double Compute(double clientWidth, double clientHeight)
        {
            if (double.IsNaN(clientWidth) || double.IsNaN(clientHeight) ||
                double.IsInfinity(clientWidth) || double.IsInfinity(clientHeight) ||
                clientWidth <= 0 || clientHeight <= 0)
                return 1.0;

            var scale = Math.Min(clientHeight / BaselineHeight, clientWidth / BaselineWidth);
            return Math.Clamp(scale, MinimumScale, MaximumScale);
        }
    }
}
