using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    public sealed class SensorsViewModel : ObservableObject, IModuleViewModel, IDisposable
    {
        public string Title => "SENSORS";
        public string Tagline => "LIVE / MIN / MAX / AVERAGE / REPORT";

        private readonly ISensorService _service;
        private readonly ILogService _log;
        private readonly DispatcherTimer _timer;
        private bool _busy;
        private bool _refreshQueued;
        private bool _isActive;
        internal bool _isViewReady;

        /// <summary>Background WMI reads only run while the SENSORS tab is visible.</summary>
        public bool IsActive => _isActive;

        /// <summary>True once the view has been fully realized and can safely display sensor data.</summary>
        public bool IsViewReady => _isViewReady;

        public ObservableCollection<SensorRow> Rows => _service.Rows;

        /// <summary>Exposed for view access to signal view readiness.</summary>
        public ISensorService Service => _service;

        /// <summary>
        /// Grouped view created here, before any view exists. Binding the ListView straight to
        /// this property avoids the DataContext/CollectionViewSource timing that left SENSORS empty.
        /// </summary>
        public ICollectionView GroupedRows { get; }

        private bool _frozen;
        public bool Frozen
        {
            get => _frozen;
            set
            {
                if (!SetProperty(ref _frozen, value)) return;
                _service.Frozen = value;
                OnPropertyChanged(nameof(FreezeButtonText));
                _log.User($"Sensor readings {(value ? "FROZEN" : "UNFROZEN")}.");
            }
        }

        public string FreezeButtonText => Frozen ? "UNFREEZE READINGS" : "FREEZE READINGS";
        private string _lastRefreshText = "LAST REFRESH: --:--:--  |  0 SENSORS";
        public string LastRefreshText => _lastRefreshText;
        public string FanGroupToolTip => _service.FanGroupToolTip;
        /// <summary>Static SMBIOS speed/voltage summary queried once at startup.</summary>
        public string MemorySummaryText => _service.MemorySummaryText;

        private void RefreshLastRefreshText()
            => SetProperty(ref _lastRefreshText,
                $"LAST REFRESH: {_service.LastRefresh:HH:mm:ss}  |  {Rows.Count} SENSORS");

        /// <summary>Fills the table immediately on first activation instead of waiting for a timer tick.</summary>
        public void Activate()
        {
            if (_isActive) return;
            _isActive = true;
            OnPropertyChanged(nameof(IsActive));
            _isViewReady = false;
            // Do not call Refresh() immediately here to avoid race conditions 
            // where a background refresh starts before the view is fully realized.
        }

        public void Deactivate()
        {
            if (!_isActive) return;
            _isActive = false;
            OnPropertyChanged(nameof(IsActive));
            _isViewReady = false;
            _service.IsViewReady = false;
        }

        /// <summary>Live column widths, persisted by App when the user resizes a header.</summary>
        public IDictionary<string, double> ColumnWidths { get; }
        public event EventHandler ColumnWidthsChanged;

        public void NotifyColumnWidthsChanged() => ColumnWidthsChanged?.Invoke(this, EventArgs.Empty);

        public void RefreshFanNames()
        {
            _service.RefreshFanNames();
            OnPropertyChanged(nameof(FanGroupToolTip));
        }

        /// <summary>Used when the window returns from tray after SENSORS was activated while hidden.</summary>
        public void RefreshIfActive()
        {
            _isViewReady = true;
            _service.IsViewReady = true;
            if (_isActive) Refresh(force: true);
        }

        public ICommand RefreshCommand { get; }
        public ICommand ResetStatsCommand { get; }
        public ICommand ToggleFreezeCommand { get; }
        public ICommand ReportCommand { get; }

        public SensorsViewModel(ISensorService service, ILogService log, IDictionary<string, double> columnWidths)
        {
            _service = service;
            _log = log;
            ColumnWidths = columnWidths ?? AppSettings.DefaultSensorColumnWidths();

            var source = new CollectionViewSource { Source = Rows };
            source.SortDescriptions.Add(
                new SortDescription(nameof(SensorRow.CategoryOrder), ListSortDirection.Ascending));
            source.SortDescriptions.Add(
                new SortDescription(nameof(SensorRow.SubcategoryOrder), ListSortDirection.Ascending));
            source.SortDescriptions.Add(
                new SortDescription(nameof(SensorRow.RowOrder), ListSortDirection.Ascending));
            source.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SensorRow.Category)));
            source.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SensorRow.Subcategory)));
            GroupedRows = source.View;

            RefreshCommand = new RelayCommand(() => Refresh(force: true));
            ResetStatsCommand = new RelayCommand(() =>
            {
                _service.ResetStatistics();
                RefreshLastRefreshText();
                _log.User("Sensor min / max / average values reset.");
            });
            ToggleFreezeCommand = new RelayCommand(() => Frozen = !Frozen);
            ReportCommand = new RelayCommand(() => Task.Run(() => _service.WriteReport()));

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            // No WMI work and no UI text updates while the window is hidden in the tray.
            _timer.Tick += (_, _) => { if (IsActive && UiActivity.IsVisible) Refresh(); };
            _timer.Start();
            RefreshLastRefreshText();
        }

        private void Refresh(bool force = false)
        {
            if (Frozen) return;
            if (_busy)
            {
                // A manual REFRESH NOW during a background read must not be silently lost.
                if (force) _refreshQueued = true;
                return;
            }

            _busy = true;
            Task.Run(() =>
            {
                try { _service.Refresh(force); }
                finally
                {
                    _ = UiDispatcher.InvokeAsync(() =>
                    {
                        _busy = false;
                        if (!_isActive)
                        {
                            _refreshQueued = false;
                            return;
                        }
                        RefreshLastRefreshText();
                        if (!_refreshQueued) return;
                        _refreshQueued = false;
                        Refresh();
                    });
                }
            });
        }

        public void Dispose()
        {
            _timer.Stop();
        }
    }
}
