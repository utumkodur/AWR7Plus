using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// CPU stress and benchmark engine. Runs deterministic compute workloads in user-mode threads
    /// without kernel drivers, WMI writes, or MSR modifications.
    /// </summary>
    public sealed class CpuStressEngine : IDisposable
    {
        private readonly ICpuTestTelemetrySource _telemetry;
        private readonly ILogService _log;
        private readonly object _gate = new object();

        private volatile bool _stopRequested;
        private volatile bool _isRunning;
        private Thread[] _workers;
        private Thread _monitorThread;
        private CpuTestConfig _config;
        private DateTimeOffset _startedAt;
        private Stopwatch _stopwatch;
        private long _completedIterations;
        private long _scoreValue;
        private int _activeWorkers;
        private int _errorCount;
        private string _lastError;
        private double _maxTempC;
        private double _clockSum;
        private int _clockSamples;
        private CpuTestInstructionSet _actualInstructionSet;

        public event EventHandler<CpuTestLiveStatus> StatusChanged;
        public event EventHandler<CpuTestRunResult> Completed;

        public bool IsRunning => _isRunning;

        public CpuStressEngine(ICpuTestTelemetrySource telemetry, ILogService log)
        {
            _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public void Start(CpuTestConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));

            lock (_gate)
            {
                if (_isRunning)
                    throw new InvalidOperationException("CPU test is already running.");

                // Reset state
                _stopRequested = false;
                _completedIterations = 0;
                _scoreValue = 0;
                _activeWorkers = 0;
                _errorCount = 0;
                _lastError = string.Empty;
                _maxTempC = double.NaN;
                _clockSum = 0;
                _clockSamples = 0;

                // Clone and normalize config
                _config = config.Clone();

                // Normalize thread count
                int workerCount;
                if (_config.Mode == CpuTestMode.BenchmarkSingleCore)
                {
                    workerCount = 1;
                }
                else
                {
                    workerCount = Math.Max(1, _config.ThreadCount <= 0 ? Environment.ProcessorCount : _config.ThreadCount);
                }

                // Determine actual instruction set support
                CpuTestInstructionSet requested = _config.InstructionSet;
                if ((requested == CpuTestInstructionSet.Avx2Fma3 || requested == CpuTestInstructionSet.HeavyAvx2Fma3) && 
                    !(Avx2.IsSupported && Fma.IsSupported))
                {
                    _actualInstructionSet = CpuTestInstructionSet.Scalar;
                }
                else
                {
                    _actualInstructionSet = requested;
                }

                _startedAt = DateTimeOffset.Now;
                _stopwatch = Stopwatch.StartNew();
                _isRunning = true;

                // Create and start worker threads
                _workers = new Thread[workerCount];
                for (int i = 0; i < workerCount; i++)
                {
                    int workerIndex = i;
                    _workers[i] = new Thread(() => WorkerLoop(workerIndex, _config, workerCount));
                    _workers[i].IsBackground = true;
                    _workers[i].Name = "AWR7Plus.CpuTest.Worker" + (i + 1).ToString(CultureInfo.InvariantCulture);
                    _workers[i].Priority = MapPriority(_config.Priority);
                    _workers[i].Start();
                }

                // Create and start monitor thread
                _monitorThread = new Thread(() => MonitorLoop());
                _monitorThread.IsBackground = true;
                _monitorThread.Name = "AWR7Plus.CpuTest.Monitor";
                _monitorThread.Start();
            }
        }

        public void Stop()
        {
            _stopRequested = true;
        }

        public void Dispose()
        {
            Stop();

            try
            {
                if (_monitorThread != null && _monitorThread.IsAlive)
                {
                    _monitorThread.Join(2000);
                }
            }
            catch { }

            try
            {
                if (_workers != null)
                {
                    for (int i = 0; i < _workers.Length; i++)
                    {
                        if (_workers[i] != null && _workers[i].IsAlive)
                        {
                            _workers[i].Join(2000);
                        }
                    }
                }
            }
            catch { }

            _isRunning = false;
        }

        private void WorkerLoop(int workerIndex, CpuTestConfig config, int totalWorkers)
        {
            Interlocked.Increment(ref _activeWorkers);

            try
            {
                // Deterministic integrity check state
                ulong state = (ulong)(workerIndex + 1) * 6364136223846793005UL + 1442695040888963407UL;

                // Memory buffer for StressCpuMemory mode
                long localIterations = 0;
                byte[] memoryBuffer = null;

                if (config.Mode == CpuTestMode.StressCpuMemory)
                {
                    int baseSize = config.ThreadCount > 8 ? 32 * 1024 * 1024 : 64 * 1024 * 1024;
                    memoryBuffer = new byte[baseSize];
                }

                // Main compute loop
                while (!_stopRequested)
                {
                    bool shouldStop = false;

                    if (config.Duration.HasValue)
                    {
                        if (_stopwatch.Elapsed >= config.Duration.Value)
                            shouldStop = true;
                    }

                    if (!shouldStop && _errorCount > 0)
                        shouldStop = true;

                    if (!shouldStop)
                    {
                        // Deterministic integrity check - compute state twice and compare
                        ulong nextState1 = ComputeNextState(state);
                        ulong mixed1 = nextState1 ^ (nextState1 >> 33);
                        mixed1 *= 0xff51afd7ed558ccdUL;
                        mixed1 ^= mixed1 >> 33;

                        ulong nextState2 = ComputeNextState(state);
                        ulong mixed2 = nextState2 ^ (nextState2 >> 33);
                        mixed2 *= 0xff51afd7ed558ccdUL;
                        mixed2 ^= mixed2 >> 33;

                        if (mixed1 != mixed2)
                        {
                            RecordFailure(workerIndex + 1, "Deterministic integrity check failed");
                            _stopRequested = true;
                            break;
                        }

                        state = nextState1;

                        // Memory stress operations for StressCpuMemory mode
                        if (memoryBuffer != null)
                        {
                            long index = (long)(mixed1 % (ulong)memoryBuffer.Length);
                            byte writeValue = (byte)((int)state & 0xFF);
                            memoryBuffer[(int)index] = writeValue;
                            byte readValue = memoryBuffer[(int)index];

                            if (readValue != writeValue)
                            {
                                RecordFailure(workerIndex + 1, "Memory integrity check failed");
                                _stopRequested = true;
                                break;
                            }
                        }

                        localIterations++;

                        // Report progress every 4096 iterations
                        if (localIterations % 4096 == 0)
                        {
                            Interlocked.Add(ref _completedIterations, 4096);
                            Interlocked.Add(ref _scoreValue, 4096);

                            if (_stopRequested || (config.Duration.HasValue && _stopwatch.Elapsed >= config.Duration.Value))
                                break;
                        }
                    }
                    else
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                RecordFailure(workerIndex + 1, ex.Message);
                _stopRequested = true;
            }
            finally
            {
                Interlocked.Decrement(ref _activeWorkers);
            }
        }

        private ulong ComputeNextState(ulong state)
        {
            return state * 6364136223846793005UL + 1442695040888963407UL;
        }

        private void MonitorLoop()
        {
            const int monitorIntervalMs = 500;

            while (_isRunning)
            {
                // Read telemetry sample
                CpuTestTelemetrySample sample = null;
                try
                {
                    sample = _telemetry.ReadSample();
                }
                catch
                {
                    // Ignore telemetry errors
                }

                if (sample != null)
                {
                    if (!double.IsNaN(sample.PackageTempC) && sample.PackageTempC > 0)
                    {
                        if (double.IsNaN(_maxTempC) || sample.PackageTempC > _maxTempC)
                            _maxTempC = sample.PackageTempC;
                    }
                    
                    if (!double.IsNaN(sample.EffectiveClockMhz) && sample.EffectiveClockMhz > 0)
                    {
                        _clockSum += sample.EffectiveClockMhz;
                        _clockSamples++;
                    }
                }

                // Update status even when telemetry is unavailable
                CpuTestLiveStatus status = new CpuTestLiveStatus
                {
                    IsRunning = true,
                    Mode = _config.Mode,
                    Phase = GetPhase(),
                    Elapsed = _stopwatch.Elapsed,
                    Remaining = CalculateRemaining(),
                    ProgressPercent = CalculateProgress(),
                    Score = Interlocked.Read(ref _scoreValue),
                    CompletedIterations = Interlocked.Read(ref _completedIterations),
                    ActiveThreads = Volatile.Read(ref _activeWorkers),
                    CpuLoadPercent = sample?.CpuLoadPercent ?? 0.0,
                    EffectiveClockMhz = sample != null && !double.IsNaN(sample.EffectiveClockMhz) ? sample.EffectiveClockMhz : double.NaN,
                    PackageTempC = double.IsNaN(_maxTempC) ? double.NaN : _maxTempC,
                    MaxTempC = double.IsNaN(_maxTempC) ? double.NaN : _maxTempC,
                    AvgClockMhz = CalculateAvgClock(),
                    ErrorCount = _errorCount,
                    LastError = _lastError,
                    IsCompleted = false,
                    WasStopped = false
                };

                EventHandler<CpuTestLiveStatus> handler = StatusChanged;
                if (handler != null)
                {
                    try
                    {
                        handler(this, status);
                    }
                    catch
                    {
                        // Ignore subscriber errors
                    }
                }

                // Check if all workers are done
                bool workersDone = true;
                if (_workers != null)
                {
                    for (int i = 0; i < _workers.Length; i++)
                    {
                        var w = _workers[i];
                        if (w != null && w.IsAlive) 
                        { 
                            workersDone = false; 
                            break; 
                        }
                    }
                }

                if (workersDone) 
                { 
                    break; 
                }

                Thread.Sleep(monitorIntervalMs);
            }

            // All workers done or stop requested - build final result
            CpuTestRunResult result = BuildFinalResult();

            EventHandler<CpuTestRunResult> completedHandler = Completed;
            if (completedHandler != null)
            {
                try
                {
                    completedHandler(this, result);
                }
                catch
                {
                    // Ignore subscriber errors
                }
            }

            _isRunning = false;
        }

        private string GetPhase()
        {
            int active = Volatile.Read(ref _activeWorkers);
            if (active == 0) return "Idle";

            long completed = Interlocked.Read(ref _completedIterations);
            long totalExpected = CalculateTotalIterations();

            if (_stopRequested || _errorCount > 0)
                return "Stopping";

            if (totalExpected > 0 && completed >= totalExpected)
                return "Complete";

            return "Running";
        }

        private int CalculateTotalIterations()
        {
            // For infinite runs, return a large number to indicate no limit
            if (_config.Duration == null)
                return -1;

            // Estimate iterations based on duration (rough estimate for reporting)
            return 4096 * 100; // Placeholder for progress calculation
        }

        private TimeSpan? CalculateRemaining()
        {
            if (_config.Duration == null || _stopRequested || _errorCount > 0)
                return null;

            if (_stopwatch.Elapsed >= _config.Duration.Value)
                return TimeSpan.Zero;

            // Simple linear projection based on completed iterations
            long completed = Interlocked.Read(ref _completedIterations);
            double elapsedSec = _stopwatch.Elapsed.TotalSeconds;

            if (elapsedSec <= 0 || completed == 0)
                return null;

            double rate = completed / elapsedSec;
            double remainingDuration = _config.Duration.Value.TotalSeconds - elapsedSec;

            if (remainingDuration <= 0)
                return TimeSpan.Zero;

            // This is a rough estimate, not used for actual timing
            return TimeSpan.FromSeconds(remainingDuration);
        }

        private double CalculateProgress()
        {
            if (_config == null) return 0.0;
            
            if (!_config.Duration.HasValue) return 0.0; // infinite mode = no percent

            var totalMs = _config.Duration.Value.TotalMilliseconds;
            if (totalMs <= 0) return 100.0;

            return Math.Max(0, Math.Min(100, (_stopwatch.Elapsed.TotalMilliseconds / totalMs) * 100.0));
        }

        private double CalculateAvgClock()
        {
            if (_clockSamples == 0 || _clockSum == 0)
                return double.NaN;

            return _clockSum / _clockSamples;
        }

        private CpuTestRunResult BuildFinalResult()
        {
            bool wasStopped = _stopRequested && _errorCount == 0; // user stop
            bool success = _errorCount == 0 && !_stopRequested;

            // Calculate final metrics
            double avgClockMhz = CalculateAvgClock();
            double maxTempC = double.IsNaN(_maxTempC) ? double.NaN : _maxTempC;

            CpuTestRunResult result = new CpuTestRunResult
            {
                Mode = _config.Mode,
                InstructionSet = _actualInstructionSet,
                Success = success,
                WasStopped = wasStopped,
                Score = Interlocked.Read(ref _scoreValue),
                DurationSec = (int)Math.Round(_stopwatch.Elapsed.TotalSeconds),
                AvgClockMhz = avgClockMhz,
                MaxTempC = maxTempC,
                ErrorMessage = wasStopped ? string.Empty : (_errorCount > 0 ? _lastError : string.Empty),
                StartedAt = _startedAt,
                EndedAt = DateTimeOffset.Now
            };

            return result;
        }

        private void RecordFailure(int workerNumber, string detail)
        {
            lock (_gate)
            {
                _errorCount = 1;
                _lastError = string.Format(CultureInfo.InvariantCulture, "Stability check failed on worker #{0} at {1:O}: {2}", workerNumber, DateTimeOffset.Now, detail);

                _log.Error(_lastError);
                _stopRequested = true;
            }
        }

        private static ThreadPriority MapPriority(CpuTestPriority p)
        {
            return p switch
            {
                CpuTestPriority.BelowNormal => ThreadPriority.BelowNormal,
                CpuTestPriority.AboveNormal => ThreadPriority.AboveNormal,
                CpuTestPriority.High => ThreadPriority.Highest,
                _ => ThreadPriority.Normal
            };
        }
    }
}