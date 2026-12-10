using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>Stores and manages CPU benchmark results in JSON files.</summary>
    public sealed class CpuTestResultStore
    {
        private readonly object _gate = new object();

        public string ResultsDirectory { get; }
        public string BestResultPath { get; }
        public string HistoryPath { get; }

        public CpuTestResultStore(string appDirectory)
        {
            ResultsDirectory = Path.Combine(appDirectory, "results");
            BestResultPath = Path.Combine(ResultsDirectory, "best_benchmark.json");
            HistoryPath = Path.Combine(ResultsDirectory, "benchmark_history.json");
        }

        /// <summary>Loads the best benchmark record or null if missing/invalid.</summary>
        public CpuBenchmarkRecordFile LoadBest()
        {
            try
            {
                if (!File.Exists(BestResultPath)) return null;

                var utf8NoBom = new UTF8Encoding(false);
                using (var stream = new FileStream(BestResultPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, utf8NoBom))
                {
                    return JsonSerializer.Deserialize<CpuBenchmarkRecordFile>(reader.ReadToEnd(), AppSettings.JsonOptions);
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Saves a benchmark record atomically.</summary>
        public void SaveBest(CpuBenchmarkRecordFile record)
        {
            lock (_gate)
            {
                Directory.CreateDirectory(ResultsDirectory);
                var tmp = BestResultPath + ".tmp";
                var utf8NoBom = new UTF8Encoding(false);

                try
                {
                    using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(stream, utf8NoBom))
                    {
                        writer.Write(JsonSerializer.Serialize(record, AppSettings.JsonOptions));
                    }
                    File.Move(tmp, BestResultPath, overwrite: true);
                }
                catch
                {
                    TryDelete(tmp);
                    throw;
                }
            }
        }

        /// <summary>
        /// Merges a benchmark run result into the best record, updating scores only if better.
        /// </summary>
        public CpuBenchmarkRecordFile MergeBenchmarkResult(CpuBenchmarkRecordFile existing, CpuBenchmarkSystemInfo systemInfo, CpuTestRunResult run, DateTimeOffset now)
        {
            // Create or return existing record with updated metadata
            var record = existing ?? new CpuBenchmarkRecordFile
            {
                SchemaVersion = "1.0",
                Timestamp = now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                Date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Time = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                SystemInfo = systemInfo,
                BenchmarkResults = existing?.BenchmarkResults ?? new CpuBenchmarkResults { MultiCore = null, SingleCore = null }
            };

            // Only update scores for successful benchmark modes (not stress tests)
            if (!IsBenchmarkMode(run.Mode) || !run.Success || run.WasStopped)
            {
                return record;
            }

            // Check if this run is better than existing score for the same mode
            var shouldUpdate = IsBetterScore(record.BenchmarkResults, run);

            if (shouldUpdate)
            {
                UpdateScoreForMode(record.BenchmarkResults, run, now);
            }

            return record;
        }

        /// <summary>Appends a test result to the history file (keeps last 100 entries).</summary>
        public void AppendHistory(CpuTestRunResult run, CpuBenchmarkSystemInfo systemInfo, DateTimeOffset now)
        {
            try
            {
                lock (_gate)
                {
                    Directory.CreateDirectory(ResultsDirectory);

                    var history = LoadHistory();
                    var entry = CreateHistoryEntry(run, systemInfo, now);
                    history.Add(entry);

                    // Keep only last 100 entries
                    if (history.Count > 100)
                    {
                        history = history.GetRange(history.Count - 100, 100);
                    }

                    SaveHistory(history);
                }
            }
            catch
            {
                // Best effort: swallow exceptions so history never crashes a test run
            }
        }

        private static bool IsBenchmarkMode(CpuTestMode mode)
        {
            return mode == CpuTestMode.BenchmarkSingleCore || mode == CpuTestMode.BenchmarkMultiCore;
        }

        private static bool IsBetterScore(CpuBenchmarkResults existing, CpuTestRunResult run)
        {
            if (existing.MultiCore == null && existing.SingleCore == null) return true;

            var isMulti = run.Mode == CpuTestMode.BenchmarkMultiCore;
            var score = isMulti ? existing.MultiCore : existing.SingleCore;

            // Update if no existing score or new score is higher
            return score == null || run.Score > score.Score;
        }

        private static void UpdateScoreForMode(CpuBenchmarkResults results, CpuTestRunResult run, DateTimeOffset now)
        {
            var isMulti = run.Mode == CpuTestMode.BenchmarkMultiCore;

            if (isMulti)
            {
                if (results.MultiCore == null)
                {
                    results.MultiCore = new CpuBenchmarkScore
                    {
                        Score = run.Score,
                        DurationSec = run.DurationSec,
                        InstructionSet = run.InstructionSet.ToString(),
                        AvgClockMhz = Math.Round(run.AvgClockMhz, 1),
                        MaxTempC = Math.Round(run.MaxTempC, 1),
                        RecordedAt = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    };
                }
                else
                {
                    results.MultiCore.Score = run.Score;
                    results.MultiCore.DurationSec = run.DurationSec;
                    results.MultiCore.InstructionSet = run.InstructionSet.ToString();
                    results.MultiCore.AvgClockMhz = Math.Round(run.AvgClockMhz, 1);
                    results.MultiCore.MaxTempC = Math.Round(run.MaxTempC, 1);
                    results.MultiCore.RecordedAt = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }
            else
            {
                if (results.SingleCore == null)
                {
                    results.SingleCore = new CpuBenchmarkScore
                    {
                        Score = run.Score,
                        DurationSec = run.DurationSec,
                        InstructionSet = run.InstructionSet.ToString(),
                        AvgClockMhz = Math.Round(run.AvgClockMhz, 1),
                        MaxTempC = Math.Round(run.MaxTempC, 1),
                        RecordedAt = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    };
                }
                else
                {
                    results.SingleCore.Score = run.Score;
                    results.SingleCore.DurationSec = run.DurationSec;
                    results.SingleCore.InstructionSet = run.InstructionSet.ToString();
                    results.SingleCore.AvgClockMhz = Math.Round(run.AvgClockMhz, 1);
                    results.SingleCore.MaxTempC = Math.Round(run.MaxTempC, 1);
                    results.SingleCore.RecordedAt = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }
        }

        private List<object> LoadHistory()
        {
            try
            {
                if (!File.Exists(HistoryPath)) return new List<object>();

                var utf8NoBom = new UTF8Encoding(false);
                using (var stream = new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, utf8NoBom))
                {
                    var json = reader.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(json)) return new List<object>();

                    return JsonSerializer.Deserialize<List<object>>(json, AppSettings.JsonOptions) ?? new List<object>();
                }
            }
            catch
            {
                return new List<object>();
            }
        }

        private void SaveHistory(List<object> history)
        {
            var tmpPath = HistoryPath + ".tmp";
            try
            {
                lock (_gate)
                {
                    Directory.CreateDirectory(ResultsDirectory);
                    var utf8NoBom = new UTF8Encoding(false);

                    using (var stream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(stream, utf8NoBom))
                    {
                        writer.Write(JsonSerializer.Serialize(history, AppSettings.JsonOptions));
                    }
                    File.Move(tmpPath, HistoryPath, overwrite: true);
                }
            }
            catch
            {
                TryDelete(tmpPath);
                throw;
            }
        }

        private static object CreateHistoryEntry(CpuTestRunResult run, CpuBenchmarkSystemInfo systemInfo, DateTimeOffset now)
        {
            var entry = new Dictionary<string, object>
            {
                { "timestamp", now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) },
                { "date", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                { "time", now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
                { "mode", run.Mode },
                { "instruction_set", run.InstructionSet.ToString() },
                { "success", run.Success },
                { "was_stopped", run.WasStopped },
                { "score", run.Score },
                { "duration_sec", run.DurationSec },
                { "avg_clock_mhz", Math.Round(run.AvgClockMhz, 1) },
                { "max_temp_c", Math.Round(run.MaxTempC, 1) },
                { "error_message", string.IsNullOrEmpty(run.ErrorMessage) ? null : run.ErrorMessage },
                { "cpu_name", systemInfo.CpuName },
                { "physical_cores", systemInfo.PhysicalCores },
                { "logical_threads", systemInfo.LogicalThreads }
            };

            return entry;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { /* best-effort cleanup */ }
        }
    }
}