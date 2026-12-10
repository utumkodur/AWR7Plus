using System;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Shared "main window is actually visible" flag. Background fan control continues while
    /// the tool is in the tray, but WPF telemetry events, spinner timers and animations stop.
    /// </summary>
    public static class UiActivity
    {
        private static volatile bool _isVisible = true;

        public static bool IsVisible
        {
            get => _isVisible;
            set => _isVisible = value;
        }

        public static event EventHandler VisibilityChanged;

        public static void SetVisible(bool visible)
        {
            if (_isVisible == visible) return;
            _isVisible = visible;
            VisibilityChanged?.Invoke(null, EventArgs.Empty);
        }
    }
}
