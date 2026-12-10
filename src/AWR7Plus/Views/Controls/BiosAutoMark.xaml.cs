using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AWR7Plus.Services;

namespace AWR7Plus.Views.Controls
{
    /// <summary>
    /// Icon-only BIOS AUTO switch content: a slowly rotating fan followed by a padlock.
    /// Closed/accented means firmware owns the fans; open/neutral means manual PWM is active.
    /// The rotation is decorative only and matches the AIO pump impeller's two-second turn.
    /// </summary>
    public partial class BiosAutoMark : UserControl
    {
        /// <summary>Frame cap for decorative micro-animations: identical look, ~3x less
        /// render-thread work than the default 60 FPS.</summary>
        private const int AnimationFrameRate = 18;

        public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
            nameof(IsActive), typeof(bool), typeof(BiosAutoMark),
            new PropertyMetadata(false, OnIsActiveChanged));

        private bool _animating;
        private readonly EventHandler _visibilityHandler;

        public BiosAutoMark()
        {
            InitializeComponent();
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

        public bool IsActive
        {
            get => (bool)GetValue(IsActiveProperty);
            set => SetValue(IsActiveProperty, value);
        }

        private static void OnIsActiveChanged(DependencyObject sender, DependencyPropertyChangedEventArgs _)
            => ((BiosAutoMark)sender).UpdateAnimation();

        private void UpdateAnimation()
        {
            var animate = IsLoaded && UiActivity.IsVisible;
            if (animate && !_animating)
            {
                var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(2))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                // 18 FPS is visually identical for a 34 px icon and cuts the render-thread
                // load of the default 60 FPS to less than a third.
                Timeline.SetDesiredFrameRate(spin, AnimationFrameRate);
                FanRotor.BeginAnimation(RotateTransform.AngleProperty, spin);
                _animating = true;
            }
            else if (!animate && _animating)
            {
                FanRotor.BeginAnimation(RotateTransform.AngleProperty, null);
                _animating = false;
            }
        }
    }
}
