using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.ViewModels;

namespace AWR7Plus.Views
{
    /// <summary>CPU stress test and benchmark window.</summary>
    public sealed partial class CpuTestWindow : Window
    {
        // Logical baseline of CpuTestWindow.xaml. The root LayoutTransform scales the whole dialog
        // to the client area, so one design reads the same on 1080p and on 4K. The lower bound is
        // 1.0 because MinWidth/MinHeight already equal the baseline.
        private const double BaselineWidth = 1040.0;
        private const double BaselineHeight = 700.0;
        private const double MinimumScale = 1.0;
        private const double MaximumScale = 1.5;

        private const double DefaultWidth = 1220.0;
        private const double DefaultHeight = 860.0;
        private const double WorkAreaFraction = 0.90;

        private readonly CpuTestViewModel _viewModel;

        private bool _appShuttingDown;
        private EventHandler _dispatcherShutdownStarted;
        private DependencyPropertyChangedEventHandler _ownerIsVisibleChanged;

        public CpuTestWindow(CpuTestViewModel viewModel)
        {
            InitializeComponent();
            _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            DataContext = _viewModel;

            ApplyStartupSize();

            Loaded += (_, _) => ApplyRootScale(ActualWidth, ActualHeight);
            SizeChanged += (_, e) => ApplyRootScale(e.NewSize.Width, e.NewSize.Height);
            Closed += CpuTestWindow_Closed;
            IsVisibleChanged += CpuTestWindow_IsVisibleChanged;

            _dispatcherShutdownStarted = (_, _) => _appShuttingDown = true;
            Dispatcher.ShutdownStarted += _dispatcherShutdownStarted;
            _ownerIsVisibleChanged = (_, _) => SyncVisibilityWithOwner();
        }

        private void CpuTestWindow_Closed(object sender, EventArgs e)
        {
            IsVisibleChanged -= CpuTestWindow_IsVisibleChanged;
            if (_ownerIsVisibleChanged != null && Owner != null)
            {
                Owner.IsVisibleChanged -= _ownerIsVisibleChanged;
            }
            if (_dispatcherShutdownStarted != null)
            {
                Dispatcher.ShutdownStarted -= _dispatcherShutdownStarted;
                _dispatcherShutdownStarted = null;
            }
            Closed -= CpuTestWindow_Closed;
            _viewModel.Dispose();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsRunning) return; // do not close during active test
            Close();
        }

        private void CpuTestWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_appShuttingDown) return;
            if (Owner == null) return;

            if (_ownerIsVisibleChanged == null)
                _ownerIsVisibleChanged = (_, _) => SyncVisibilityWithOwner();

            Owner.IsVisibleChanged -= _ownerIsVisibleChanged;
            Owner.IsVisibleChanged += _ownerIsVisibleChanged;

            if ((bool)e.NewValue)
            {
                SyncVisibilityWithOwner();
            }
        }

        private void SyncVisibilityWithOwner()
        {
            if (_appShuttingDown) return;
            if (Owner == null) return;

            if (Owner.IsVisible && !IsVisible)
            {
                Show();
            }
            else if (!Owner.IsVisible && IsVisible)
            {
                Hide();
            }
        }

        /// <summary>
        /// Opens no larger than the usable desktop: 1220x860 fits a 1440p work area untouched, and
        /// smaller screens get 90% of it. WPF still enforces the XAML MinWidth/MinHeight floor.
        /// </summary>
        private void ApplyStartupSize()
        {
            var workArea = SystemParameters.WorkArea;
            if (double.IsNaN(workArea.Width) || double.IsNaN(workArea.Height) ||
                workArea.Width <= 0 || workArea.Height <= 0)
                return;

            Width = Math.Min(DefaultWidth, workArea.Width * WorkAreaFraction);
            Height = Math.Min(DefaultHeight, workArea.Height * WorkAreaFraction);
        }

        /// <summary>
        /// Scales the whole logical dialog (1040x700 baseline) to the actual client area. The scale
        /// is computed from the Window, never from the transformed child, so the LayoutTransform
        /// cannot feed its own size back into the calculation.
        /// </summary>
        private void ApplyRootScale(double windowWidth, double windowHeight)
        {
            if (RootScale == null) return;

            var border = BorderThickness;
            var clientWidth = windowWidth - border.Left - border.Right;
            var clientHeight = windowHeight - border.Top - border.Bottom;
            if (double.IsNaN(clientWidth) || double.IsNaN(clientHeight) ||
                clientWidth <= 0 || clientHeight <= 0)
                return;

            var scale = WindowScale.Compute(clientWidth, clientHeight,
                BaselineWidth, BaselineHeight, MinimumScale, MaximumScale);
            if (Math.Abs(scale - RootScale.ScaleX) <= 0.005) return;

            RootScale.ScaleX = scale;
            RootScale.ScaleY = scale;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_viewModel.IsRunning && !_appShuttingDown)
            {
                e.Cancel = true;
                return;
            }

            base.OnClosing(e);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            try
            {
                base.OnMouseLeftButtonDown(e);
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            }
            catch
            {
                // Ignore drag errors to prevent blocking window creation
            }
        }
    }
}
