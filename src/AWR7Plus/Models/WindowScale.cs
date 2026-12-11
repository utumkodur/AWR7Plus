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
            return Compute(clientWidth, clientHeight, BaselineWidth, BaselineHeight, MinimumScale, MaximumScale);
        }

        /// <summary>
        /// Baseline-agnostic variant used by secondary windows (the CPU TEST dialog) that share the
        /// same zoom-to-fit behaviour with their own logical baseline and clamp envelope.
        /// Invalid client sizes and invalid baselines return 1.0; a reversed envelope is normalised
        /// instead of throwing, so a caller mistake can never crash a window layout pass.
        /// </summary>
        public static double Compute(double clientWidth, double clientHeight,
            double baselineWidth, double baselineHeight, double minimumScale, double maximumScale)
        {
            if (double.IsNaN(clientWidth) || double.IsNaN(clientHeight) ||
                double.IsInfinity(clientWidth) || double.IsInfinity(clientHeight) ||
                clientWidth <= 0 || clientHeight <= 0)
                return 1.0;

            if (double.IsNaN(baselineWidth) || double.IsNaN(baselineHeight) ||
                double.IsInfinity(baselineWidth) || double.IsInfinity(baselineHeight) ||
                baselineWidth <= 0 || baselineHeight <= 0)
                return 1.0;

            if (minimumScale > maximumScale)
                (minimumScale, maximumScale) = (maximumScale, minimumScale);

            var scale = Math.Min(clientHeight / baselineHeight, clientWidth / baselineWidth);
            return Math.Clamp(scale, minimumScale, maximumScale);
        }
    }
}