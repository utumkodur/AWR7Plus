using System;
using System.Windows.Input;
using System.Windows.Media;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    /// <summary>
    /// One LED zone card: stored colour, per-zone brightness and power state. Extracted from
    /// LedViewModel.cs without any logic change.
    /// </summary>
    public sealed class ZoneViewModel : ObservableObject
    {
        private bool _selected;
        private bool _enabled = true;
        private byte _r = 255, _g = 90, _b = 0;
        private byte _brightnessStep;
        private string _toolTip;

        public ZoneViewModel(LedZone zone, Action<byte> setBrightness, Action<bool> toggleEnabled)
        {
            Zone = zone;
            Name = ZoneDisplayName(zone);
            SetBrightnessCommand = new RelayCommand(step => setBrightness(Convert.ToByte(step)));
            ToggleEnabledCommand = new RelayCommand(() => toggleEnabled(!Enabled));
        }

        internal static string ZoneDisplayName(LedZone zone) => zone switch
        {
            LedZone.AlienHead => "FRONT EMBLEM",
            LedZone.Left => "LEFT PANEL",
            LedZone.Right => "RIGHT PANEL",
            _ => zone.ToString().ToUpperInvariant()
        };

        public LedZone Zone { get; }
        public string Name { get; }
        /// <summary>Identifiers used only to render the glowing ribs on the side-cover drawings.</summary>
        public int[] Ribs { get; } = { 0, 1, 2 };
        public ICommand SetBrightnessCommand { get; }
        public ICommand ToggleEnabledCommand { get; }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (SetProperty(ref _selected, value))
                {
                    OnPropertyChanged(nameof(StatusText));
                    OnPropertyChanged(nameof(StatusLine));
                }
            }
        }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (!SetProperty(ref _enabled, value)) return;
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StateSummary));
                OnPropertyChanged(nameof(StatusLine));
                RefreshToolTip();
            }
        }

        public byte R
        {
            get => _r;
            set { if (SetProperty(ref _r, value)) RefreshColor(); }
        }

        public byte G
        {
            get => _g;
            set { if (SetProperty(ref _g, value)) RefreshColor(); }
        }

        public byte B
        {
            get => _b;
            set { if (SetProperty(ref _b, value)) RefreshColor(); }
        }

        public byte BrightnessStep
        {
            get => _brightnessStep;
            set
            {
                if (!SetProperty(ref _brightnessStep, value)) return;
                OnPropertyChanged(nameof(BrightnessPercentText));
                OnPropertyChanged(nameof(StateSummary));
                OnPropertyChanged(nameof(StatusLine));
                RefreshToolTip();
            }
        }

        /// <summary>Selection is an editing concern; real power loss always wins the label.</summary>
        public string StatusText => !Enabled ? "LED OFF" : Selected ? "SELECTED" : "IDLE";

        /// <summary>Second-line telemetry: stored colour and mapped hardware percentage.</summary>
        public string StateSummary => Enabled
            ? $"{Hex}  •  {LedControllerService.StepToPercent(BrightnessStep)}%"
            : $"OFF  •  {Hex}";

        /// <summary>
        /// Single status/telemetry line under the zone name: selection or real power state, the
        /// stored colour, and the mapped brightness. A powered-off zone always reports 0%.
        /// </summary>
        public string StatusLine =>
            $"{StatusText}  •  {Hex}  •  {(Enabled ? BrightnessPercentText : "0%")}";

        public string BrightnessPercentText => $"{LedControllerService.StepToPercent(BrightnessStep)}%";

        public string ToolTip
        {
            get => _toolTip;
            private set => SetProperty(ref _toolTip, value);
        }

        private SolidColorBrush _zoneBrush;

        /// <summary>
        /// Frozen zone-colour brush, rebuilt only when the colour actually changes. Every
        /// glow gradient binds <see cref="ZoneColor"/> instead, so a recolour never leaves a
        /// stale shared brush behind.
        /// </summary>
        public SolidColorBrush ZoneBrush => _zoneBrush ?? (_zoneBrush = BuildZoneBrush());

        /// <summary>Raw zone colour for GradientStop.Color bindings in the LED artwork.</summary>
        public Color ZoneColor => Color.FromRgb(R, G, B);

        /// <summary>
        /// Zone colour with zero alpha. Gradient ends fade out in the zone's own hue instead
        /// of transparent black, which smeared a dark halo into the glow borders.
        /// </summary>
        public Color TransparentZoneColor => Color.FromArgb(0, R, G, B);

        public string Hex => $"#{R:X2}{G:X2}{B:X2}";

        public void Refresh(byte r, byte g, byte b, byte step, bool enabled)
        {
            R = r; G = g; B = b; Enabled = enabled; BrightnessStep = step;
        }

        private SolidColorBrush BuildZoneBrush()
        {
            var brush = new SolidColorBrush(Color.FromRgb(R, G, B));
            brush.Freeze();
            return brush;
        }

        private void RefreshColor()
        {
            // Invalidate before notifying: the binding re-reads ZoneBrush and rebuilds lazily.
            _zoneBrush = null;
            OnPropertyChanged(nameof(Hex));
            OnPropertyChanged(nameof(ZoneBrush));
            OnPropertyChanged(nameof(ZoneColor));
            // The gradient glow ends fade in the zone hue: they must follow a recolour at once,
            // or the old TransparentZoneColor keeps tinting the artwork until the next read.
            OnPropertyChanged(nameof(TransparentZoneColor));
            OnPropertyChanged(nameof(StateSummary));
            OnPropertyChanged(nameof(StatusLine));
            RefreshToolTip();
        }

        private void RefreshToolTip()
        {
            ToolTip = $"{Name}\nColor: {Hex}\n" +
                      $"Brightness: {BrightnessPercentText}\n" +
                      $"Selection: {StatusText}\n" +
                      $"Power: {(Enabled ? "ON" : "OFF")}";
        }
    }
}
