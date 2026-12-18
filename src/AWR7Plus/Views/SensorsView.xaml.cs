using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.ViewModels;

namespace AWR7Plus.Views
{
    public partial class SensorsView : UserControl
    {
        /// <summary>Sensor names never collapse below this width while the table fills the window.</summary>
        public const double MinimumSensorColumnWidth = 260;

        /// <summary>Border + cell padding allowance added to the vertical scrollbar reserve.</summary>
        private const double ColumnFillAllowance = 6;

        private readonly Dictionary<GridViewColumn, string> _columnKeys = new Dictionary<GridViewColumn, string>();
        private bool _hooksAttached;
        private bool _suppressColumnPersist;
        private SensorsViewModel _viewModel;

        public SensorsView()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                // Fallback for a view instantiated before its DataContext is applied: make the
                // grouped table binding explicit and fetch the first snapshot without a timer tick.
                if (DataContext is SensorsViewModel vm)
                {
                    SensorList.ItemsSource = vm.GroupedRows;
                    vm.RefreshIfActive();
                    vm._isViewReady = true;
                    vm.Service.IsViewReady = true;
                }
                AttachColumnHooks();
                AdjustSensorColumnWidth();
            };
            // The fixed numeric columns stay put; only SENSOR absorbs/gives back the delta.
            SensorList.SizeChanged += (_, _) => AdjustSensorColumnWidth();
            Unloaded += (_, _) => DetachColumnHooks();
            DataContextChanged += (_, e) => AttachViewModel(e.NewValue as SensorsViewModel);
        }

        private void AttachViewModel(SensorsViewModel viewModel)
        {
            if (ReferenceEquals(_viewModel, viewModel)) return;
            _viewModel = viewModel;
            if (_viewModel == null) return;

            // The grouped collection view is created by the view model, so XAML's ItemsSource
            // binding is always valid before this view is instantiated.
            ApplyColumnWidths(_viewModel);
        }

        private void ApplyColumnWidths(SensorsViewModel viewModel)
        {
            SensorColumn.Width = ReadWidth(viewModel, "SENSOR");
            CurrentColumn.Width = ReadWidth(viewModel, "CURRENT");
            MinColumn.Width = ReadWidth(viewModel, "MIN");
            MaxColumn.Width = ReadWidth(viewModel, "MAX");
            AverageColumn.Width = ReadWidth(viewModel, "AVERAGE");
            AdjustSensorColumnWidth();
        }

        /// <summary>
        /// Returns the SENSOR width that consumes the remaining table width after the four
        /// right-aligned numeric columns and the vertical scrollbar, or NaN when the viewport
        /// is too narrow to grow past the minimum.
        /// </summary>
        public static double ComputeSensorFillWidth(double availableWidth, double numericWidths,
            double scrollBarWidth, double minimumWidth = MinimumSensorColumnWidth)
        {
            if (double.IsNaN(availableWidth) || availableWidth <= 0) return double.NaN;
            if (double.IsNaN(numericWidths) || numericWidths < 0) return double.NaN;

            var reserve = (scrollBarWidth > 0 ? scrollBarWidth : 0) + ColumnFillAllowance;
            var fill = availableWidth - numericWidths - reserve;
            return fill < minimumWidth ? double.NaN : fill;
        }

        /// <summary>
        /// Widens SENSOR to remove the empty band to the right of AVERAGE on wide/maximized
        /// windows. The numeric columns keep their exact widths, so DELTA=0 alignment is intact.
        /// </summary>
        private void AdjustSensorColumnWidth()
        {
            if (!IsLoaded || SensorList == null) return;

            var numeric = SafeWidth(CurrentColumn.Width) + SafeWidth(MinColumn.Width) +
                          SafeWidth(MaxColumn.Width) + SafeWidth(AverageColumn.Width);
            var fill = ComputeSensorFillWidth(SensorList.ActualWidth, numeric,
                SystemParameters.VerticalScrollBarWidth);
            if (double.IsNaN(fill)) return;
            if (!double.IsNaN(SensorColumn.Width) && Math.Abs(SensorColumn.Width - fill) < 1.0) return;

            // Programmatic fill must not masquerade as a user drag in config.json.
            _suppressColumnPersist = true;
            try { SensorColumn.Width = fill; }
            finally { _suppressColumnPersist = false; }
        }

        private static double SafeWidth(double width)
            => double.IsNaN(width) || width < 0 ? 0 : width;

        private static double ReadWidth(SensorsViewModel viewModel, string key)
        {
            if (viewModel.ColumnWidths.TryGetValue(key, out var width) && width > 0 && !double.IsNaN(width))
                return width;
            return AppSettings.DefaultSensorColumnWidths()[key];
        }

        private void AttachColumnHooks()
        {
            if (_hooksAttached) return;

            _columnKeys.Clear();
            _columnKeys[SensorColumn] = "SENSOR";
            _columnKeys[CurrentColumn] = "CURRENT";
            _columnKeys[MinColumn] = "MIN";
            _columnKeys[MaxColumn] = "MAX";
            _columnKeys[AverageColumn] = "AVERAGE";

            var descriptor = DependencyPropertyDescriptor.FromProperty(
                GridViewColumn.WidthProperty, typeof(GridViewColumn));
            foreach (var column in _columnKeys.Keys)
                descriptor.AddValueChanged(column, OnColumnWidthChanged);

            _hooksAttached = true;
        }

        private void DetachColumnHooks()
        {
            if (!_hooksAttached) return;

            var descriptor = DependencyPropertyDescriptor.FromProperty(
                GridViewColumn.WidthProperty, typeof(GridViewColumn));
            foreach (var column in _columnKeys.Keys)
                descriptor.RemoveValueChanged(column, OnColumnWidthChanged);

            _columnKeys.Clear();
            _hooksAttached = false;
        }

        private void OnColumnWidthChanged(object sender, EventArgs e)
        {
            if (_suppressColumnPersist) return;
            if (DataContext is not SensorsViewModel viewModel) return;
            if (sender is not GridViewColumn column) return;
            if (!_columnKeys.TryGetValue(column, out var key)) return;

            var width = column.Width;
            if (double.IsNaN(width) || width <= 0) return;
            if (viewModel.ColumnWidths.TryGetValue(key, out var saved) && Math.Abs(saved - width) < 0.5) return;

            viewModel.ColumnWidths[key] = width;
            viewModel.NotifyColumnWidthsChanged();
        }
    }
}
