using System;
using System.Windows;
using System.Windows.Input;
using AWR7Plus.ViewModels;

namespace AWR7Plus.Views
{
    /// <summary>CPU stress test and benchmark window.</summary>
    public sealed partial class CpuTestWindow : Window
    {
        private readonly CpuTestViewModel _viewModel;

        public CpuTestWindow(CpuTestViewModel viewModel)
        {
            InitializeComponent();
            _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            DataContext = _viewModel;

            Closed += CpuTestWindow_Closed;
        }

        private void CpuTestWindow_Closed(object sender, EventArgs e)
        {
            Closed -= CpuTestWindow_Closed;
            _viewModel.Dispose();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsRunning) return; // do not close during active test
            Close();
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