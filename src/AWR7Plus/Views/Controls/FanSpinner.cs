using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AWR7Plus.Services;

namespace AWR7Plus.Views.Controls
{
    /// <summary>
    /// Small fan icon whose rotation speed follows live RPM telemetry.
    /// No RPM (or zero RPM) leaves the blades still; higher RPM spins them faster.
    ///
    /// Rendering is deliberately event-driven and allocation-free: the five blades are one
    /// frozen geometry rebuilt only on a size change, the ring/hub pens are rebuilt only
    /// when the accent colour changes, and the rotation itself runs on the compositor via
    /// a RenderTransform animation capped at 18 FPS. No DispatcherTimer and no
    /// InvalidateVisual() per frame: an open THERMALS tab costs almost no CPU between real
    /// telemetry changes, and RPM wobble inside one speed tier never touches the clock.
    /// </summary>
    public sealed class FanSpinner : FrameworkElement
    {
        /// <summary>
        /// Discrete speed tiers. RPM jitter inside one tier (871 -> 875) must never restart
        /// the animation clock - that is what kept the render thread busy on every poll.
        /// </summary>
        private enum SpinTier { Stopped = 0, Low = 1, Medium = 2, High = 3 }

        private static SpinTier TierFor(int rpm)
        {
            if (rpm <= 0) return SpinTier.Stopped;
            if (rpm < 1000) return SpinTier.Low;
            if (rpm < 1600) return SpinTier.Medium;
            return SpinTier.High;
        }

        private static TimeSpan TierPeriod(SpinTier tier) => tier switch
        {
            SpinTier.Medium => TimeSpan.FromSeconds(1.2),
            SpinTier.High => TimeSpan.FromSeconds(0.65),
            _ => TimeSpan.FromSeconds(2.2)
        };

        /// <summary>Frame cap for a small decorative icon: visually identical to 60 FPS
        /// while cutting the WPF render-thread load by more than half.</summary>
        private const int AnimationFrameRate = 18;

        /// <summary>Frozen default accent for the spinner; the render thread never clones it.</summary>
        private static readonly Brush FrozenAccentDefault = CreateFrozenAccent();

        private static Brush CreateFrozenAccent()
        {
            var brush = new SolidColorBrush(Color.FromRgb(0, 210, 255));
            brush.Freeze();
            return brush;
        }

        public static readonly DependencyProperty RpmProperty =
            DependencyProperty.Register(nameof(Rpm), typeof(int), typeof(FanSpinner),
                new PropertyMetadata(-1, OnRpmChanged));

        public static readonly DependencyProperty AccentProperty =
            DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(FanSpinner),
                new FrameworkPropertyMetadata(FrozenAccentDefault,
                    FrameworkPropertyMetadataOptions.AffectsRender));

        private readonly RotateTransform _spinTransform = new RotateTransform(0);
        private readonly EventHandler _visibilityHandler;
        private readonly SolidColorBrush _hubBrush = FrozenBrush(Color.FromRgb(13, 16, 21));
        private GeometryGroup _blades;
        private double _bladeRadius = -1.0;
        private Color _renderedAccent = Color.FromArgb(0, 0, 0, 0);
        private Pen _ringPen;
        private Pen _hubPen;
        private SolidColorBrush _bladeBrush;
        private int _rpm = -1;
        private bool _isLoaded;
        private bool _animating;
        private SpinTier _animatedTier = SpinTier.Stopped;

        public int Rpm
        {
            get => (int)GetValue(RpmProperty);
            set => SetValue(RpmProperty, value);
        }

        public Brush Accent
        {
            get => (Brush)GetValue(AccentProperty);
            set => SetValue(AccentProperty, value);
        }

        private Color AccentColorValue => (Accent as SolidColorBrush)?.Color ?? Color.FromRgb(0, 210, 255);

        public FanSpinner()
        {
            // The whole drawing is radially symmetric except the blades, so rotating the
            // element around its centre is indistinguishable from rotating the blades alone.
            RenderTransformOrigin = new Point(0.5, 0.5);
            RenderTransform = _spinTransform;
            _visibilityHandler = (_, _) =>
            {
                if (!Dispatcher.CheckAccess())
                {
                    if (!Dispatcher.HasShutdownStarted)
                        Dispatcher.BeginInvoke(new Action(UpdateAnimation));
                    return;
                }
                UpdateAnimation();
            };
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Static event: always remove first so a repeat Loaded cannot double-subscribe.
            UiActivity.VisibilityChanged -= _visibilityHandler;
            UiActivity.VisibilityChanged += _visibilityHandler;
            _isLoaded = true;
            UpdateAnimation();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            UiActivity.VisibilityChanged -= _visibilityHandler;
            _isLoaded = false;
            UpdateAnimation();
        }

        private static void OnRpmChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            // Deliberately no InvalidateVisual: nothing drawable depends on RPM, only the
            // spin animation does, and it restarts on a tier transition alone.
            var fan = (FanSpinner)d;
            fan._rpm = (int)e.NewValue;
            fan.UpdateAnimation();
        }

        /// <summary>
        /// Starts, stops or re-times the compositor-driven spin. The animation is touched
        /// only on a tier change, a visibility change or a load/unload transition; every
        /// other RPM update is a pure field compare.
        /// </summary>
        private void UpdateAnimation()
        {
            var tier = TierFor(_rpm);
            var shouldAnimate = _isLoaded && UiActivity.IsVisible && tier != SpinTier.Stopped;
            if (shouldAnimate && (!_animating || tier != _animatedTier))
            {
                var spin = new DoubleAnimation(0, 360, TierPeriod(tier))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                Timeline.SetDesiredFrameRate(spin, AnimationFrameRate);
                _spinTransform.BeginAnimation(RotateTransform.AngleProperty, spin);
                _animating = true;
                _animatedTier = tier;
            }
            else if (!shouldAnimate && _animating)
            {
                _spinTransform.BeginAnimation(RotateTransform.AngleProperty, null);
                _animating = false;
                _animatedTier = SpinTier.Stopped;
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var w = ActualWidth;
            var h = ActualHeight;
            if (w <= 2 || h <= 2) return;

            var cx = w / 2.0;
            var cy = h / 2.0;
            var radius = Math.Min(w, h) / 2.0 - 1.0;
            if (radius <= 2) return;

            var accent = AccentColorValue;
            if (accent != _renderedAccent)
            {
                // Accent-dependent pens and the blade fill are rebuilt ONLY when the colour
                // actually changes; everything is frozen so the render thread never clones.
                _ringPen = FrozenPen(Color.FromArgb(90, accent.R, accent.G, accent.B), 1.0);
                _hubPen = FrozenPen(accent, 1.0);
                _bladeBrush = FrozenBrush(accent);
                _renderedAccent = accent;
            }

            if (_blades == null || radius != _bladeRadius)
            {
                // One frozen geometry holding all five blades, rebuilt only on a size change.
                var group = new GeometryGroup();
                for (var i = 0; i < 5; i++)
                {
                    var blade = new EllipseGeometry(
                        new Point(cx, cy - radius * 0.50), radius * 0.19, radius * 0.33)
                    {
                        Transform = new RotateTransform(i * 72.0, cx, cy)
                    };
                    group.Children.Add(blade);
                }
                group.Freeze();
                _blades = group;
                _bladeRadius = radius;
            }

            dc.DrawEllipse(null, _ringPen, new Point(cx, cy), radius, radius);
            dc.DrawGeometry(_bladeBrush, null, _blades);
            dc.DrawEllipse(_hubBrush, _hubPen, new Point(cx, cy), radius * 0.17, radius * 0.17);
        }

        private static SolidColorBrush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Pen FrozenPen(Color color, double thickness)
        {
            var pen = new Pen(new SolidColorBrush(color), thickness);
            pen.Freeze();
            return pen;
        }
    }
}
