using System;
using System.Text.Json.Serialization;

namespace AWR7Plus.Models
{
    /// <summary>CPU test execution modes.</summary>
    public enum CpuTestMode
    {
        BenchmarkSingleCore,
        BenchmarkMultiCore,
        StressCpu,
        StressCpuMemory
    }

    /// <summary>CPU instruction set families for benchmarking.</summary>
    public enum CpuTestInstructionSet
    {
        Scalar,
        Sse42,
        Avx2Fma3,
        HeavyAvx2Fma3
    }

    /// <summary>CPU test priority levels for thread scheduling.</summary>
    public enum CpuTestPriority
    {
        BelowNormal,
        Normal,
        AboveNormal,
        High
    }

    /// <summary>CPU test configuration parameters.</summary>
    public sealed class CpuTestConfig
    {
        public CpuTestMode Mode { get; set; }
        public CpuTestInstructionSet InstructionSet { get; set; }
        public int ThreadCount { get; set; }
        public TimeSpan? Duration { get; set; } // null = infinite/manual stop
        public CpuTestPriority Priority { get; set; }

        public CpuTestConfig Clone()
        {
            return new CpuTestConfig
            {
                Mode = Mode,
                InstructionSet = InstructionSet,
                ThreadCount = ThreadCount,
                Duration = Duration,
                Priority = Priority
            };
        }
    }

    /// <summary>Live status of an in-progress CPU test.</summary>
    public sealed class CpuTestLiveStatus
    {
        public bool IsRunning { get; set; }
        public CpuTestMode Mode { get; set; }
        public string Phase { get; set; }
        public TimeSpan Elapsed { get; set; }
        public TimeSpan? Remaining { get; set; }
        public double ProgressPercent { get; set; }
        public long Score { get; set; }
        public long CompletedIterations { get; set; }
        public int ActiveThreads { get; set; }
        public double CpuLoadPercent { get; set; }
        public double EffectiveClockMhz { get; set; }
        public double PackageTempC { get; set; }
        public double MaxTempC { get; set; }
        public double AvgClockMhz { get; set; }
        public int ErrorCount { get; set; }
        public string LastError { get; set; }
        public bool IsCompleted { get; set; }
        public bool WasStopped { get; set; }
    }

    /// <summary>Per-thread failure record during a CPU test.</summary>
    public sealed class CpuTestFailure
    {
        public int ThreadNumber { get; set; }
        public DateTimeOffset OccurredAt { get; set; }
        public string Message { get; set; }
    }

    /// <summary>Final result of a completed CPU test run.</summary>
    public sealed class CpuTestRunResult
    {
        public CpuTestMode Mode { get; set; }
        public CpuTestInstructionSet InstructionSet { get; set; }
        public bool Success { get; set; }
        public bool WasStopped { get; set; }
        public long Score { get; set; }
        public int DurationSec { get; set; }
        public double AvgClockMhz { get; set; }
        public double MaxTempC { get; set; }
        public string ErrorMessage { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset EndedAt { get; set; }
    }

    /// <summary>JSON classes for CPU benchmark result files.</summary>
    public sealed class CpuBenchmarkRecordFile
    {
        [JsonPropertyName("schema_version")]
        public string SchemaVersion { get; set; } = "1.0";

        [JsonPropertyName("timestamp")]
        public string Timestamp { get; set; }

        [JsonPropertyName("date")]
        public string Date { get; set; }

        [JsonPropertyName("time")]
        public string Time { get; set; }

        [JsonPropertyName("system_info")]
        public CpuBenchmarkSystemInfo SystemInfo { get; set; }

        [JsonPropertyName("benchmark_results")]
        public CpuBenchmarkResults BenchmarkResults { get; set; }
    }

    /// <summary>System information captured at benchmark time.</summary>
    public sealed class CpuBenchmarkSystemInfo
    {
        [JsonPropertyName("model_series")]
        public string ModelSeries { get; set; }

        [JsonPropertyName("cpu_name")]
        public string CpuName { get; set; }

        [JsonPropertyName("architecture")]
        public string Architecture { get; set; }

        [JsonPropertyName("physical_cores")]
        public int PhysicalCores { get; set; }

        [JsonPropertyName("logical_threads")]
        public int LogicalThreads { get; set; }

        [JsonPropertyName("ram_total_mb")]
        public int RamTotalMb { get; set; }

        [JsonPropertyName("pawnio_loaded")]
        public bool PawnIoLoaded { get; set; }
    }

    /// <summary>Benchmark scores for single and multi-core workloads.</summary>
    public sealed class CpuBenchmarkResults
    {
        [JsonPropertyName("multi_core")]
        public CpuBenchmarkScore MultiCore { get; set; }

        [JsonPropertyName("single_core")]
        public CpuBenchmarkScore SingleCore { get; set; }
    }

    /// <summary>Individual benchmark score record.</summary>
    public sealed class CpuBenchmarkScore
    {
        [JsonPropertyName("score")]
        public long Score { get; set; }

        [JsonPropertyName("duration_sec")]
        public int DurationSec { get; set; }

        [JsonPropertyName("instruction_set")]
        public string InstructionSet { get; set; }

        [JsonPropertyName("avg_clock_mhz")]
        public double AvgClockMhz { get; set; }

        [JsonPropertyName("max_temp_c")]
        public double MaxTempC { get; set; }

        [JsonPropertyName("recorded_at")]
        public string RecordedAt { get; set; }
    }
}