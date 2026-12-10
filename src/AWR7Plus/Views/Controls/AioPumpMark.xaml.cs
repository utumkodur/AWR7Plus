using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AWR7Plus.Services;

namespace AWR7Plus.Views.Controls
{
    /// <summary>
    /// Original, theme-driven AIO pump glyph. OFF is neutral and static; ON uses the live
    /// theme colour, a soft halo and a slow impeller rotation. Both animations stop while the
    /// window is hidden or minimized in the tray.
    /// </summary>
    public partial class AioPumpMark : UserControl
    {
        /// <summary>Frame cap for decorative micro-animations: identical look, ~3x less
        /// render-thread work than the default 60 FPS.</summary>
        private const int AnimationFrameRate = 18;

        public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
            nameof(IsOn), typeof(bool), typeof(AioPumpMark),
            new PropertyMetadata(false, OnIsOnChanged));

        private bool _animating;
        private readonly EventHandler _visibilityHandler;

        public AioPumpMark()
        {
            InitializeComponent();
            // VisibilityChanged is a static event and may be raised from a non-UI thread
            // (tray/tests); always hop back to this element's dispatcher before touching WPF.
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
            UpdateAnimation();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            UiActivity.VisibilityChanged -= _visibilityHandler;
            UpdateAnimation();
        }

        public bool IsOn
        {
            get => (bool)GetValue(IsOnProperty);
            set => SetValue(IsOnProperty, value);
        }

        private static void OnIsOnChanged(DependencyObject sender, DependencyPropertyChangedEventArgs _)
            => ((AioPumpMark)sender).UpdateAnimation();

        private void UpdateAnimation()
        {
            var animate = IsLoaded && IsOn && UiActivity.IsVisible;
            if (animate && !_animating)
            {
                var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(2))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                // 18 FPS is visually identical for a 20 px icon and cuts the render-thread
                // load of the default 60 FPS to less than a third.
                Timeline.SetDesiredFrameRate(spin, AnimationFrameRate);
                RotorTransform.BeginAnimation(RotateTransform.AngleProperty, spin);

                var halo = new DoubleAnimation(0.12, 0.32, TimeSpan.FromSeconds(1.6))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };
                Timeline.SetDesiredFrameRate(halo, AnimationFrameRate);
                GlowRing.BeginAnimation(OpacityProperty, halo);
                _animating = true;
            }
            else if (!animate && _animating)
            {
                RotorTransform.BeginAnimation(RotateTransform.AngleProperty, null);
                GlowRing.BeginAnimation(OpacityProperty, null);
                GlowRing.Opacity = 0;
                _animating = false;
            }
            else if (!IsOn)
            {
                GlowRing.Opacity = 0;
            }
        }
    }
}
