using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    /// <summary>ViewModel for the CPU stress/benchmark test dialog.</summary>
    public sealed class CpuTestViewModel : ObservableObject, IDisposable
    {
        private readonly CpuStressEngine _engine;
        private readonly CpuTestResultStore _resultStore;
        private readonly PawnIoOcService _pawnIo;
        private readonly ILogService _log;

        private bool _disposed;
        private CpuTestMode _selectedMode;
        private CpuTestInstructionSet _selectedInstructionSet;
        private CpuTestPriority _selectedPriority;
        private int _selectedThreadCount;
        private int _durationMinutes;
        private bool _isRunning;

        // Status strings (updated on UI thread)
        private string _statusText;
        private string _resultText;
        private string _errorText;
        private string _elapsedText;
        private string _remainingText;
        private string _cpuLoadText;
        private string _clockText;
        private string _tempText;
        private string _scoreText;
        private string _progressText;

        // Iterations and clock display text
        private string _iterationsText;
        private string _avgClockText;
        private readonly string _threadSummaryText;

        // Progress value for binding (0-100)
        private double _progressValue;

        // Best result display text
        private string _bestSingleText;
        private string _bestMultiText;

        public CpuTestViewModel(CpuStressEngine engine, CpuTestResultStore resultStore, PawnIoOcService pawnIo, ILogService log)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _resultStore = resultStore ?? throw new ArgumentNullException(nameof(resultStore));
            _pawnIo = pawnIo;
            _log = log ?? throw new ArgumentNullException(nameof(log));

            // Initialize defaults
            _selectedMode = CpuTestMode.BenchmarkMultiCore;
            _selectedInstructionSet = CpuTestInstructionSet.Avx2Fma3;
            _selectedPriority = CpuTestPriority.Normal;
            _selectedThreadCount = Environment.ProcessorCount;
            _durationMinutes = 5;

            _statusText = "Ready";
            _errorText = "0 errors";
            _elapsedText = "00:00:00";
            _remainingText = "--";
            _cpuLoadText = "--";
            _clockText = "--";
            _tempText = "--";
            _scoreText = "0";
            _progressValue = 0;
            _progressText = "0%";
            _resultText = "No run yet.";

            // New fields initialization
            _iterationsText = "0";
            _avgClockText = "--";
            _threadSummaryText = Math.Max(1, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture) + " LOGICAL THREADS";

            // Collections - use private setters and initialize in ctor
            Modes = Array.AsReadOnly((CpuTestMode[])Enum.GetValues(typeof(CpuTestMode)));
            InstructionSets = Array.AsReadOnly((CpuTestInstructionSet[])Enum.GetValues(typeof(CpuTestInstructionSet)));
            Priorities = Array.AsReadOnly((CpuTestPriority[])Enum.GetValues(typeof(CpuTestPriority)));
            DurationPresets = Array.AsReadOnly(new int[] { 1, 5, 15, 30, 60, 0 }); // 0 = Infinite

            // Thread options (1..ProcessorCount)
            var processorCount = Math.Max(1, Environment.ProcessorCount);
            var threadOptions = new int[processorCount];
            for (int i = 0; i < processorCount; i++) threadOptions[i] = i + 1;
            ThreadOptions = Array.AsReadOnly(threadOptions);

            // Commands
            StartCommand = new RelayCommand(Start, () => !IsRunning);
            StopCommand = new RelayCommand(Stop, () => IsRunning);
            CloseCommand = new RelayCommand(() => { }, () => !IsRunning);

            // Subscribe to engine events
            _engine.StatusChanged += OnStatusChanged;
            _engine.Completed += OnCompleted;

            // Load best results into display text
            LoadBestTexts();
        }

        #region Bindable Properties

        public CpuTestMode SelectedMode
        {
            get => _selectedMode;
            set => SetProperty(ref _selectedMode, value);
        }

        public CpuTestInstructionSet SelectedInstructionSet
        {
            get => _selectedInstructionSet;
            set => SetProperty(ref _selectedInstructionSet, value);
        }

        public CpuTestPriority SelectedPriority
        {
            get => _selectedPriority;
            set => SetProperty(ref _selectedPriority, value);
        }

        /// <summary>
        /// Logical processors used by the run. Values outside 1..ProcessorCount are clamped instead of
        /// rejected, so a stale UI value can never make the engine spawn zero or too many workers.
        /// </summary>
        public int SelectedThreadCount
        {
            get => _selectedThreadCount;
            set
            {
                var maximum = Math.Max(1, Environment.ProcessorCount);
                SetProperty(ref _selectedThreadCount, Math.Max(1, Math.Min(maximum, value)));
            }
        }

        public int DurationMinutes
        {
            get => _durationMinutes;
            set => SetProperty(ref _durationMinutes, value);
        }

        public bool IsRunning
        {
            get => _isRunning;
            private set => SetProperty(ref _isRunning, value);
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public string ResultText
        {
            get => _resultText;
            private set => SetProperty(ref _resultText, value);
        }

        public string ErrorText
        {
            get => _errorText;
            private set => SetProperty(ref _errorText, value);
        }

        public string ElapsedText
        {
            get => _elapsedText;
            private set => SetProperty(ref _elapsedText, value);
        }

        public string RemainingText
        {
            get => _remainingText;
            private set => SetProperty(ref _remainingText, value);
        }

        public string CpuLoadText
        {
            get => _cpuLoadText;
            private set => SetProperty(ref _cpuLoadText, value);
        }

        public string ClockText
        {
            get => _clockText;
            private set => SetProperty(ref _clockText, value);
        }

        public string TempText
        {
            get => _tempText;
            private set => SetProperty(ref _tempText, value);
        }

        public string ScoreText
        {
            get => _scoreText;
            private set => SetProperty(ref _scoreText, value);
        }

        public string ProgressText
        {
            get => _progressText;
            private set => SetProperty(ref _progressText, value);
        }

        public double ProgressValue
        {
            get => _progressValue;
            private set => SetProperty(ref _progressValue, value);
        }

        // Iterations and clock display text (private setters)
        public string IterationsText
        {
            get => _iterationsText;
            private set => SetProperty(ref _iterationsText, value);
        }

        public string AvgClockText
        {
            get => _avgClockText;
            private set => SetProperty(ref _avgClockText, value);
        }

        /// <summary>Static header badge: how many logical processors this machine exposes.</summary>
        public string ThreadSummaryText => _threadSummaryText;

        // Best result display text - use SetProperty for notifications
        public string BestSingleText
        {
            get => _bestSingleText ?? "No record yet";
            private set => SetProperty(ref _bestSingleText, value);
        }

        public string BestMultiText
        {
            get => _bestMultiText ?? "No record yet";
            private set => SetProperty(ref _bestMultiText, value);
        }

        #endregion

        #region Collections - Read-only properties with private setters

        public IReadOnlyList<CpuTestMode> Modes { get; private set; }
        public IReadOnlyList<CpuTestInstructionSet> InstructionSets { get; private set; }
        public IReadOnlyList<CpuTestPriority> Priorities { get; private set; }
        public IReadOnlyList<int> DurationPresets { get; private set; }
        public IReadOnlyList<int> ThreadOptions { get; private set; }

        #endregion

        #region Commands

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand CloseCommand { get; }

        #endregion

        #region Methods

        public void Start()
        {
            // Build CpuTestConfig from selected values
            var config = new CpuTestConfig
            {
                Mode = SelectedMode,
                InstructionSet = SelectedInstructionSet,
                ThreadCount = SelectedThreadCount,
                Priority = SelectedPriority,
                Duration = DurationMinutes <= 0 ? (TimeSpan?)null : TimeSpan.FromMinutes(DurationMinutes)
            };

            // If benchmarking single core, force thread count to 1
            if (config.Mode == CpuTestMode.BenchmarkSingleCore)
            {
                config.ThreadCount = 1;
            }

            // Clear error/progress/result for new run
            ErrorText = "0 errors";
            ProgressValue = 0;
            ProgressText = "0%";
            IterationsText = "0";
            AvgClockText = "--";

            // Start the engine
            _engine.Start(config);

            IsRunning = true;
            StatusText = "Running...";

            // Notify commands of state change
            (StartCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (StopCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (CloseCommand as RelayCommand)?.NotifyCanExecuteChanged();
        }

        public void Stop()
        {
            _engine.Stop();
            StatusText = "Stopping...";

            (StartCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (StopCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (CloseCommand as RelayCommand)?.NotifyCanExecuteChanged();
        }

        private void OnStatusChanged(object sender, CpuTestLiveStatus status)
        {
            UiDispatcher.Invoke(() => ApplyStatus(status));
        }

        private void OnCompleted(object sender, CpuTestRunResult result)
        {
            UiDispatcher.Invoke(() => ApplyResult(result));
        }

        private void ApplyStatus(CpuTestLiveStatus status)
        {
            IsRunning = status.IsRunning;
            StatusText = status.Phase ?? (status.IsRunning ? "Running..." : "Ready");
            ElapsedText = status.Elapsed.ToString(@"hh\:mm\:ss");
            RemainingText = status.Remaining.HasValue ? status.Remaining.Value.ToString(@"hh\:mm\:ss") : "Infinite";

            ProgressValue = Math.Max(0, Math.Min(100, status.ProgressPercent));
            ProgressText = ProgressValue.ToString("0", CultureInfo.InvariantCulture) + "%";

            CpuLoadText = double.IsNaN(status.CpuLoadPercent) ? "--" : status.CpuLoadPercent.ToString("0.0", CultureInfo.InvariantCulture) + " %";
            ClockText = double.IsNaN(status.EffectiveClockMhz) || status.EffectiveClockMhz <= 0 ? "--" : status.EffectiveClockMhz.ToString("0", CultureInfo.InvariantCulture) + " MHz";
            TempText = double.IsNaN(status.PackageTempC) ? "--" : status.PackageTempC.ToString("0.0", CultureInfo.InvariantCulture) + " \u00B0C";
            ScoreText = FormatScore(status.Score);

            // Iterations and avg clock (live status)
            IterationsText = status.CompletedIterations.ToString("N0", CultureInfo.InvariantCulture);
            AvgClockText = double.IsNaN(status.AvgClockMhz) || status.AvgClockMhz <= 0
                ? "--"
                : (status.AvgClockMhz / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " GHz";

            ErrorText = status.ErrorCount > 0 ? (status.LastError ?? "Error") : "0 errors";

            // Update command CanExecute
            (StartCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (StopCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (CloseCommand as RelayCommand)?.NotifyCanExecuteChanged();
        }

        private void ApplyResult(CpuTestRunResult result)
        {
            IsRunning = false;

            // Handle error case
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                ErrorText = result.ErrorMessage;
                StatusText = "STABILITY FAILURE";
                ResultText = result.ErrorMessage;
                _log.Error("CPU TEST: " + result.ErrorMessage);
            }
            else if (result.WasStopped)
            {
                StatusText = "Stopped by user";
                ResultText = "Stopped. Score: " + FormatScore(result.Score);
            }
            else
            {
                StatusText = "Completed";
                ResultText = "Completed. Score: " + FormatScore(result.Score) +
                    " | Avg clock: " + result.AvgClockMhz.ToString("0", CultureInfo.InvariantCulture) + " MHz" +
                    " | Max temp: " + result.MaxTempC.ToString("0.0", CultureInfo.InvariantCulture) + " \u00B0C";
            }

            // Save/merge best result ONLY for benchmark modes with success and not stopped
            if (IsBenchmarkMode(result.Mode) && result.Success && !result.WasStopped)
            {
                var systemInfo = CpuTestSystemInfoProvider.Collect(_pawnIo != null && _pawnIo.IsReady);
                var existing = _resultStore.LoadBest();

                // Detect if improved by comparing scores
                bool improved = false;
                long oldScore = 0;
                if (existing != null && existing.BenchmarkResults != null)
                {
                    if (result.Mode == CpuTestMode.BenchmarkSingleCore && existing.BenchmarkResults.SingleCore != null)
                        oldScore = existing.BenchmarkResults.SingleCore.Score;
                    else if (result.Mode == CpuTestMode.BenchmarkMultiCore && existing.BenchmarkResults.MultiCore != null)
                        oldScore = existing.BenchmarkResults.MultiCore.Score;
                }
                improved = result.Score > oldScore;

                var merged = _resultStore.MergeBenchmarkResult(existing, systemInfo, result, DateTimeOffset.Now);
                _resultStore.SaveBest(merged);
                _resultStore.AppendHistory(result, systemInfo, DateTimeOffset.Now);

                LoadBestTexts();

                // Append " | NEW PERSONAL BEST" to ResultText if improved
                if (improved)
                {
                    ResultText += " | NEW PERSONAL BEST";
                }
            }
            else
            {
                // Append history for stress runs too (best effort) using AppendHistory
                var systemInfo = CpuTestSystemInfoProvider.Collect(_pawnIo != null && _pawnIo.IsReady);
                _resultStore.AppendHistory(result, systemInfo, DateTimeOffset.Now);
            }

            LoadBestTexts();

            // Update command CanExecute
            (StartCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (StopCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (CloseCommand as RelayCommand)?.NotifyCanExecuteChanged();
        }

        /// <summary>
        /// Display-only abbreviation of benchmark work units. Raw scores reach the billions, which
        /// neither fits a telemetry tile nor the RESULTS boxes; the JSON keeps the exact number so
        /// runs stay comparable. Values below 1000 are shown as-is.
        /// </summary>
        private static string FormatScore(long score)
        {
            if (score >= 1_000_000_000L)
                return (score / 1_000_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + " G";
            if (score >= 1_000_000L)
                return (score / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + " M";
            if (score >= 1_000L)
                return (score / 1_000.0).ToString("0.##", CultureInfo.InvariantCulture) + " K";
            return score.ToString(CultureInfo.InvariantCulture);
        }

        private void LoadBestTexts()
        {
            var best = _resultStore.LoadBest();
            if (best == null || best.BenchmarkResults == null)
            {
                BestSingleText = "No record yet";
                BestMultiText = "No record yet";
                return;
            }

            // Format single core result
            if (best.BenchmarkResults.SingleCore != null)
            {
                BestSingleText = "Score: " + FormatScore(best.BenchmarkResults.SingleCore.Score) +
                    " | Clock: " + best.BenchmarkResults.SingleCore.AvgClockMhz.ToString("0", CultureInfo.InvariantCulture) + " MHz";
            }
            else
            {
                BestSingleText = "No record yet";
            }

            // Format multi core result
            if (best.BenchmarkResults.MultiCore != null)
            {
                BestMultiText = "Score: " + FormatScore(best.BenchmarkResults.MultiCore.Score) +
                    " | Clock: " + best.BenchmarkResults.MultiCore.AvgClockMhz.ToString("0", CultureInfo.InvariantCulture) + " MHz";
            }
            else
            {
                BestMultiText = "No record yet";
            }
        }

        private bool IsBenchmarkMode(CpuTestMode mode)
        {
            return mode == CpuTestMode.BenchmarkSingleCore || mode == CpuTestMode.BenchmarkMultiCore;
        }

        private void NotifyCommands()
        {
            (StartCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (StopCommand as RelayCommand)?.NotifyCanExecuteChanged();
            (CloseCommand as RelayCommand)?.NotifyCanExecuteChanged();
        }

        #endregion

        #region IDisposable

        public void Dispose()
        {
            if (_disposed) return;

            // Unsubscribe from engine events
            _engine.StatusChanged -= OnStatusChanged;
            _engine.Completed -= OnCompleted;

            try
            {
                _engine.Stop();
                _engine.Dispose();
            }
            catch { }

            _disposed = true;
        }

        #endregion
    }
}