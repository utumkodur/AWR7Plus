using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;

namespace AWR7Plus.Views
{
    public partial class MainWindow : Window
    {
        private const int WmGetMinMaxInfo = 0x0024;
        private const uint MonitorDefaultToNearest = 2;

        private bool _suppressTabPrompt;
        private bool _resolvingTabChange;
        private bool _uiWasVisible = true;
        private HwndSource _hwndSource;

        public MainWindow(MainViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;

            _suppressTabPrompt = true;
            viewModel.SelectStartupModule();
            _suppressTabPrompt = false;

            IsVisibleChanged += (_, _) => UpdateUiVisibility();
            Loaded += (_, _) => ApplyRootScale(ActualWidth, ActualHeight);
            SizeChanged += (_, e) => ApplyRootScale(e.NewSize.Width, e.NewSize.Height);
            StateChanged += (_, _) =>
            {
                UpdateUiVisibility();
                UpdateWindowFrame();
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(WndProc);
            UpdateWindowFrame();
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource = null;
            }
            base.OnClosed(e);
        }

        /// <summary>
        /// The 6 px WindowChrome resize frame must disappear when maximized so the shell reaches
        /// the work-area edges; normal mode keeps a single crisp 1 px accent outline.
        /// </summary>
        private void UpdateWindowFrame()
            => BorderThickness = WindowState == WindowState.Maximized
                ? new Thickness(0)
                : new Thickness(1);

        /// <summary>
        /// First-launch sizing for the 1860x1120 default: 1440p opens spaciously, smaller screens
        /// get 88% of the work area (never overflowing it), and the frame is re-centred. Called
        /// by App only when no saved window geometry exists; saved placements are never touched.
        /// </summary>
        public void ApplyStartupWorkAreaClamp(double defaultWidth, double defaultHeight)
        {
            if (WindowState != WindowState.Normal) return;

            // SystemParameters.WorkArea is the primary monitor's usable area in WPF DIPs.
            var workArea = SystemParameters.WorkArea;
            var bounds = WindowPlacement.FitDefaultToWorkArea(workArea, defaultWidth, defaultHeight,
                MinWidth, MinHeight);

            Width = bounds.Width;
            Height = bounds.Height;
            Left = bounds.Left;
            Top = bounds.Top;
        }

        /// <summary>
        /// Scales the whole logical shell (850 units tall, 1460 wide) to the actual client
        /// area. The scale is computed from the Window, never from the transformed child, so
        /// the LayoutTransform cannot feed its own size back into the calculation.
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

            var scale = WindowScale.Compute(clientWidth, clientHeight);
            if (Math.Abs(scale - RootScale.ScaleX) <= 0.005) return;

            RootScale.ScaleX = scale;
            RootScale.ScaleY = scale;
        }

        /// <summary>
        /// Maximizing a WindowStyle=None + WindowChrome window lets the OS size it against the
        /// monitor, which overflows a left/top-docked taskbar. Rewriting ptMaxPosition/ptMaxSize
        /// from rcMonitor + rcWork makes the maximized frame cover exactly the usable work area.
        /// </summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmGetMinMaxInfo) ApplyWorkAreaMaximize(hwnd, lParam);
            return IntPtr.Zero;
        }

        private static void ApplyWorkAreaMaximize(IntPtr hwnd, IntPtr lParam)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return;

            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return;

            var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            // Offsets are relative to rcMonitor, so a taskbar docked on any edge is respected.
            mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
            mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
            mmi.MaxSize.X = info.Work.Right - info.Work.Left;
            mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
            mmi.MaxTrackSize.X = Math.Max(mmi.MaxTrackSize.X, mmi.MaxSize.X);
            mmi.MaxTrackSize.Y = Math.Max(mmi.MaxTrackSize.Y, mmi.MaxSize.Y);
            Marshal.StructureToPtr(mmi, lParam, true);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public NativePoint Reserved;
            public NativePoint MaxSize;
            public NativePoint MaxPosition;
            public NativePoint MinTrackSize;
            public NativePoint MaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Monitor;
            public NativeRect Work;
            public uint Flags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        /// <summary>
        /// Tray-hidden and minimized windows must stop spinner/pulse timers, animations and
        /// telemetry dispatch while the fan engine keeps controlling hardware in the background.
        /// </summary>
        private void UpdateUiVisibility()
        {
            var visible = IsVisible && WindowState != WindowState.Minimized;
            UiActivity.SetVisible(visible);
            // A taskbar restore must behave like the tray Show path: the active SENSORS / MISC
            // tab re-reads its live state immediately instead of waiting for the next interval
            // tick of its refresh timer.
            if (visible && !_uiWasVisible && DataContext is MainViewModel vm) vm.NotifyWindowRestored();
            _uiWasVisible = visible;
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Double-clicking the custom title bar must behave exactly like the maximize button:
            // toggle maximized/normal without starting a drag for the same mouse gesture.
            if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left)
            {
                ToggleMaximizeState();
                e.Handled = true;
                return;
            }

            if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
            => ToggleMaximizeState();

        private void ToggleMaximizeState()
            => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void Info_Click(object sender, RoutedEventArgs e) => InfoDialogs.ShowAppInfo();

        private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressTabPrompt || _resolvingTabChange) return;

            // A profile ComboBox inside a tab raises the same routed event. Its AddedItems are
            // strings, not modules; without this filter a LED profile change opened the dialog
            // immediately and THERMALS was never reached.
            if (e.OriginalSource is ComboBox) return;
            if (e.AddedItems.Count == 0 || e.AddedItems[0] is not IModuleViewModel target) return;

            var vm = DataContext as MainViewModel;
            if (vm == null) return;

            var pending = FindPendingModules(vm);
            if (pending.Count == 0) return;

            _resolvingTabChange = true;
            try
            {
                var previous = e.RemovedItems.Count > 0 ? e.RemovedItems[0] as IModuleViewModel : null;
                var tabs = sender as TabControl;

                // The tab is already selected at this point. Put the user back on the previous
                // tab BEFORE the dialog; otherwise ACCEPT/DISCARD can be lost when the dialog
                // changes focus or the SelectedItem binding writes back afterwards.
                SelectWithoutPrompt(vm, tabs, previous ?? target);

                foreach (var dirty in pending)
                {
                    if (!dirty.HasPendingChanges) continue;
                    var choice = PendingDialogs.Ask(dirty.Title);
                    if (choice == PendingChoice.Cancel) return; // stay on the previous tab
                    if (choice == PendingChoice.Save) dirty.AcceptChanges();
                    else dirty.RejectChanges();
                }

                // Only now, after every module is clean, open the tab the user asked for.
                SelectWithoutPrompt(vm, tabs, target);
            }
            finally { _resolvingTabChange = false; }
        }

        private void SelectWithoutPrompt(MainViewModel vm, TabControl tabs, IModuleViewModel module)
        {
            _suppressTabPrompt = true;
            try
            {
                vm.SelectedModule = module;
                if (tabs != null) tabs.SelectedItem = module;
            }
            finally { _suppressTabPrompt = false; }
        }

        private static List<IEditableModuleViewModel> FindPendingModules(MainViewModel vm)
        {
            var result = new List<IEditableModuleViewModel>();
            foreach (var module in vm.Modules)
            {
                if (module is IEditableModuleViewModel editable && editable.HasPendingChanges)
                    result.Add(editable);
            }
            return result;
        }
    }
}
