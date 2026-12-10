using System.Threading;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Machine-local envelope checks for the driverless native telemetry. No WMI session and
    /// no kernel driver is involved anywhere in this class.
    /// </summary>
    public sealed class NativeTelemetryTests
    {
        [Fact]
        public void ReadCpuLoadRatio_RapidReReads_ReturnTheRememberedRatio()
        {
            // SensorService.Refresh can run right after a fan engine tick. The 400 ms
            // sampling floor must serve the remembered ratio instead of collecting a
            // too-close GetSystemTimes pair, so rapid re-reads are always identical.
            var first = NativeTelemetryService.ReadCpuLoadRatio();
            var second = NativeTelemetryService.ReadCpuLoadRatio();
            var third = NativeTelemetryService.ReadCpuLoadRatio();

            Assert.Equal(first, second);
            Assert.Equal(first, third);
            Assert.InRange(first, 0.0, 1.0);
        }

        [Fact]
        public void ReadCpuLoadRatio_AfterTheSamplingGap_ProducesAValidRatio()
        {
            // Once the sampling floor has passed, a real two-sample delta is collected. Only
            // the envelope is deterministic on a shared machine: a valid [0, 1] ratio.
            Thread.Sleep(450);
            var ratio = NativeTelemetryService.ReadCpuLoadRatio();
            Assert.InRange(ratio, 0.0, 1.0);

            // The remembered-ratio guard stays armed afterwards.
            var immediate = NativeTelemetryService.ReadCpuLoadRatio();
            Assert.Equal(ratio, immediate);
        }

        [Fact]
        public void GpuPdhCounters_ReturnSaneEnvelopes_OrStaySilentlyNaN()
        {
            // The first call seeds the shared wildcard query (no formatted value yet); a
            // second call after a short gap formats the live instance set. Machines without
            // GPU performance counters silently keep NaN - exactly like the removed WMI class.
            var seedUtilization = NativeTelemetryService.ReadGpuUtilizationPercent();
            var seedMemoryGb = NativeTelemetryService.ReadGpuDedicatedMemoryUsedGb();

            Thread.Sleep(600);

            var utilization = NativeTelemetryService.ReadGpuUtilizationPercent();
            var memoryGb = NativeTelemetryService.ReadGpuDedicatedMemoryUsedGb();

            Assert.True(double.IsNaN(seedUtilization) || (seedUtilization >= 0.0 && seedUtilization <= 100.0),
                $"Seeded utilization out of range: {seedUtilization}.");
            Assert.True(double.IsNaN(utilization) || (utilization >= 0.0 && utilization <= 100.0),
                $"Utilization out of range: {utilization}.");
            Assert.True(double.IsNaN(seedMemoryGb) || (seedMemoryGb >= 0.0 && seedMemoryGb < 128.0),
                $"Seeded GPU memory out of range: {seedMemoryGb} GB.");
            Assert.True(double.IsNaN(memoryGb) || (memoryGb >= 0.0 && memoryGb < 128.0),
                $"GPU memory out of range: {memoryGb} GB.");
        }

        [Fact]
        public void ReadGpuPdhMetrics_CollectsTheSharedQueryExactlyOncePerCall()
        {
            // SENSORS needs both GPU rows in one pass: the merged call must run ONE
            // PdhCollectQueryData and format both counters from that single snapshot, not
            // two collects back to back like the two separate wrapper reads did.
            NativeTelemetryService.ReadGpuPdhMetrics(out _, out _);   // seed/open if needed
            var before = NativeTelemetryService.GpuPdhCollectCount;

            NativeTelemetryService.ReadGpuPdhMetrics(out var utilization, out var memoryGb);

            var collects = NativeTelemetryService.GpuPdhCollectCount - before;
            Assert.True(collects <= 1,
                $"ReadGpuPdhMetrics performed {collects} collects; one shared collect must serve both metrics.");
            Assert.True(double.IsNaN(utilization) || (utilization >= 0.0 && utilization <= 100.0),
                $"Utilization out of range: {utilization}.");
            Assert.True(double.IsNaN(memoryGb) || (memoryGb >= 0.0 && memoryGb < 128.0),
                $"GPU memory out of range: {memoryGb} GB.");
        }

        [Fact]
        public void ClosePdhQueries_IsIdempotent_AndKeepsTheReadersSilent()
        {
            // Closing twice and reading afterwards must neither throw nor corrupt state: a
            // machine without the counters stays NaN, one with them simply reopens lazily.
            NativeTelemetryService.ReadGpuPdhMetrics(out _, out _);
            NativeTelemetryService.ClosePdhQueries();
            NativeTelemetryService.ClosePdhQueries();

            var clock = NativeTelemetryService.ReadEffectiveCpuClockMhz();
            NativeTelemetryService.ReadGpuPdhMetrics(out var utilization, out var memoryGb);

            Assert.True(double.IsNaN(clock) || (clock > 0 && clock < 10000), $"Clock out of range: {clock}.");
            Assert.True(double.IsNaN(utilization) || (utilization >= 0.0 && utilization <= 100.0),
                $"Utilization out of range: {utilization}.");
            Assert.True(double.IsNaN(memoryGb) || (memoryGb >= 0.0 && memoryGb < 128.0),
                $"GPU memory out of range: {memoryGb} GB.");
        }
    }
}
