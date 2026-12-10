using System;
using System.Windows;

namespace AWR7Plus.Models
{
    /// <summary>Window rectangle in WPF device-independent pixels (DIPs).</summary>
    public readonly struct WindowBounds
    {
        public WindowBounds(double left, double top, double width, double height)
        {
            Left = left;
            Top = top;
            Width = width;
            Height = height;
        }

        public double Left { get; }
        public double Top { get; }
        public double Width { get; }
        public double Height { get; }
    }

    /// <summary>
    /// Pure window-placement math. Kept free of P/Invoke so the clamping and DPI conversion
    /// rules can be covered by headless tests (left-docked taskbars, 1080p work areas, scaling).
    /// </summary>
    public static class WindowPlacement
    {
        /// <summary>Physical pixels to WPF DIPs for the monitor that owns the work area.</summary>
        public static Rect PhysicalToDipRect(double left, double top, double width, double height,
            uint dpiX, uint dpiY)
        {
            var scaleX = 96.0 / SanitizeDpi(dpiX);
            var scaleY = 96.0 / SanitizeDpi(dpiY);
            return new Rect(left * scaleX, top * scaleY, width * scaleX, height * scaleY);
        }

        /// <summary>
        /// Fits the desired window into the (already DIP-converted) work area. The size is always
        /// clamped to the work area; the configured minimum is honoured only when the work area
        /// can actually hold it. A saved left/top keeps its position, otherwise the window is
        /// centred in the work area - which also respects a left/top docked Windows taskbar.
        /// </summary>
        public static WindowBounds FitToWorkArea(Rect workArea, double desiredWidth, double desiredHeight,
            double desiredLeft, double desiredTop, bool hasSavedPosition,
            double minWidth, double minHeight)
        {
            var maxWidth = Math.Max(0.0, workArea.Width);
            var maxHeight = Math.Max(0.0, workArea.Height);
            var effectiveMinWidth = Math.Min(Math.Max(0.0, minWidth), maxWidth);
            var effectiveMinHeight = Math.Min(Math.Max(0.0, minHeight), maxHeight);

            var width = Clamp(desiredWidth, effectiveMinWidth, maxWidth);
            var height = Clamp(desiredHeight, effectiveMinHeight, maxHeight);

            var left = hasSavedPosition
                ? desiredLeft
                : workArea.Left + (workArea.Width - width) / 2.0;
            var top = hasSavedPosition
                ? desiredTop
                : workArea.Top + (workArea.Height - height) / 2.0;

            left = Clamp(left, workArea.Left, Math.Max(workArea.Left, workArea.Right - width));
            top = Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));

            return new WindowBounds(left, top, width, height);
        }

        /// <summary>
        /// First-launch sizing for the 1860x1120 default: the window opens spaciously on 1440p,
        /// while smaller screens get 88% of the work area so the frame never feels fullscreen.
        /// The configured minimum is honoured only when the work area can actually hold it.
        /// </summary>
        public static WindowBounds FitDefaultToWorkArea(Rect workArea,
            double defaultWidth, double defaultHeight, double minWidth, double minHeight)
        {
            var width = Math.Min(defaultWidth, Math.Max(0.0, workArea.Width) * 0.88);
            var height = Math.Min(defaultHeight, Math.Max(0.0, workArea.Height) * 0.88);
            return FitToWorkArea(workArea, width, height, -1, -1, hasSavedPosition: false,
                minWidth, minHeight);
        }

        private static uint SanitizeDpi(uint dpi) => dpi < 48 ? 96 : dpi;

        private static double Clamp(double value, double min, double max)
        {
            if (double.IsNaN(value)) return min;
            if (value < min) return min;
            return value > max ? max : value;
        }
    }
}
