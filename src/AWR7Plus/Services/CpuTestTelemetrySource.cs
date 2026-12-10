using System;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Live telemetry sample from CPU test monitoring. Captures real-time performance metrics
    /// including load, clock speed, temperature, and throttling status.
    /// </summary>
    public sealed class CpuTestTelemetrySample
    {
        /// <summary>CPU utilization as a ratio in [0, 1].</summary>
        public double CpuLoadPercent { get; set; }

        /// <summary>Effective core clock frequency in MHz.</summary>
        public double EffectiveClockMhz { get; set; } = double.NaN;

        /// <summary>Package temperature in Celsius (NaN if unavailable).</summary>
        public double PackageTempC { get; set; } = double.NaN;

        /// <summary>Whether throttling is currently active.</summary>
        public bool ThrottlingSignal { get; set; }

        /// <summary>Reason for throttling if signal is true, otherwise empty string.</summary>
        public string ThrottlingReason { get; set; } = string.Empty;
    }

    /// <summary>
    /// Interface for CPU telemetry data sources. Provides real-time performance samples without
    /// blocking or throwing exceptions.
    /// </summary>
    public interface ICpuTestTelemetrySource
    {
        /// <summary>
        /// Reads a single telemetry sample. Must never throw - returns partial/zeroed data on failure.
        /// </summary>
        /// <returns>CpuTestTelemetrySample with current metrics or safe defaults.</returns>
        CpuTestTelemetrySample ReadSample();
    }

    /// <summary>
    /// CPU telemetry source that combines native Windows APIs (PDH, kernel32) with optional PawnIO MSR reads.
    /// PawnIO is a soft dependency - if missing or not ready, the source gracefully degrades to native-only data.
    /// </summary>
    public sealed class CpuTestTelemetrySource : ICpuTestTelemetrySource
    {
        private readonly PawnIoOcService _pawnIo;

        /// <summary>
        /// Creates a new telemetry source with optional PawnIO dependency injection.
        /// </summary>
        /// <param name="pawnIo">PawnIO service for MSR reads (may be null).</param>
        public CpuTestTelemetrySource(PawnIoOcService pawnIo)
        {
            _pawnIo = pawnIo;
        }

        /// <summary>
        /// Reads a single telemetry sample. Never throws - returns partial data on any failure.
        /// </summary>
        /// <returns>CpuTestTelemetrySample with best-effort metrics.</returns>
        public CpuTestTelemetrySample ReadSample()
        {
            var sample = new CpuTestTelemetrySample();

            // CPU load via kernel32 GetSystemTimes (driverless, no WMI)
            try
            {
                var ratio = NativeTelemetryService.ReadCpuLoadRatio();
                if (ratio > 0 && !double.IsNaN(ratio))
                    sample.CpuLoadPercent = Math.Clamp(ratio * 100.0, 0.0, 100.0);
                else
                    sample.CpuLoadPercent = 0.0;
            }
            catch
            {
                sample.CpuLoadPercent = 0.0;
            }

            // Effective clock via PDH or fallback to base nominal
            try
            {
                var mhz = NativeTelemetryService.ReadEffectiveCpuClockMhz();
                if (double.IsNaN(mhz) || mhz <= 0)
                    mhz = NativeTelemetryService.ReadBaseNominalClockMhz();
                sample.EffectiveClockMhz = mhz;
            }
            catch
            {
                sample.EffectiveClockMhz = double.NaN;
            }

            // Package temperature (PawnIO optional - NaN if not available)
            if (_pawnIo != null && _pawnIo.IsReady)
            {
                try
                {
                    if (_pawnIo.TryReadPackageDieTemperature(out int pkgTemp))
                        sample.PackageTempC = pkgTemp;
                    else if (_pawnIo.TryReadCoreMaxTemperature(out int coreMaxTemp))
                        sample.PackageTempC = coreMaxTemp;
                }
                catch
                {
                    // Temperature read failed - keep NaN
                }
            }

            // Throttling status (disabled per spec - always false)
            sample.ThrottlingSignal = false;
            sample.ThrottlingReason = string.Empty;

            return sample;
        }
    }
}