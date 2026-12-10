using System;
using System.Globalization;
using Microsoft.Management.Infrastructure;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Driverless system information provider for CPU benchmarking. Collects hardware telemetry
    /// using CIM WMI queries (root\CIMV2) without any kernel drivers or external dependencies.
    /// PawnIO is optional and only enhances the data; all fallbacks ensure graceful degradation.
    /// </summary>
    public static class CpuTestSystemInfoProvider
    {
        /// <summary>
        /// Collects system information for CPU benchmarking. Never throws - wraps everything in try/catch
        /// and returns safe defaults on any failure.
        /// </summary>
        /// <param name="pawnIoLoaded">Whether PawnIO driver/module is detected and loaded.</param>
        /// <returns>CpuBenchmarkSystemInfo with best-effort hardware data or safe fallbacks.</returns>
        public static CpuBenchmarkSystemInfo Collect(bool pawnIoLoaded)
        {
            string modelSeries = "Alienware Aurora R5-R8";
            string cpuName = "Unknown";
            int physicalCores = Environment.ProcessorCount;
            int logicalThreads = Environment.ProcessorCount;
            int ramTotalMb = 0;
            string architecture = "Intel 6th-9th Gen (Skylake/Kaby/Coffee Lake)";

            try
            {
                // Best-effort read using CIM WMI (read-only, no writes)
                try
                {
                    using (var session = CimSession.Create(null))
                    {
                        // Query Win32_Processor for CPU name and core counts
                        var processorQuery = "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor";
                        foreach (var instance in session.QueryInstances("root\\CIMV2", "WQL", processorQuery))
                        {
                            using (instance)
                            {
                                // CPU name
                                var cpuNameProp = instance.CimInstanceProperties["Name"]?.Value;
                                if (cpuNameProp != null && !string.IsNullOrEmpty(cpuNameProp.ToString()))
                                    cpuName = cpuNameProp.ToString().Trim();

                                // Physical cores
                                var coresProp = instance.CimInstanceProperties["NumberOfCores"]?.Value;
                                if (coresProp != null)
                                    physicalCores = Convert.ToInt32(coresProp, CultureInfo.InvariantCulture);

                                // Logical threads
                                var threadsProp = instance.CimInstanceProperties["NumberOfLogicalProcessors"]?.Value;
                                if (threadsProp != null)
                                    logicalThreads = Convert.ToInt32(threadsProp, CultureInfo.InvariantCulture);

                                // Optional: detect architecture from CPU name string
                                var arch = DetectArchitectureFromCpuName(cpuName);
                                if (!string.IsNullOrEmpty(arch))
                                    architecture = arch;
                            }

                            // Only use the first processor instance for consistency
                            break;
                        }
                    }
                }
                catch { }

                // Query Win32_ComputerSystem for RAM (optional, best-effort)
                try
                {
                    using (var session = CimSession.Create(null))
                    {
                        var ramQuery = "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem";
                        foreach (var instance in session.QueryInstances("root\\CIMV2", "WQL", ramQuery))
                        {
                            using (instance)
                            {
                                var ramProp = instance.CimInstanceProperties["TotalPhysicalMemory"]?.Value;
                                if (ramProp != null)
                                {
                                    long bytes = Convert.ToInt64(ramProp, CultureInfo.InvariantCulture);
                                    ramTotalMb = (int)(bytes / (1024 * 1024));
                                }
                            }

                            break;
                        }
                    }
                }
                catch { }
            }
            catch { }

            // Return result with collected data or safe defaults
            return new CpuBenchmarkSystemInfo
            {
                ModelSeries = modelSeries,
                CpuName = cpuName,
                Architecture = architecture,
                PhysicalCores = physicalCores,
                LogicalThreads = logicalThreads,
                RamTotalMb = ramTotalMb,
                PawnIoLoaded = pawnIoLoaded
            };
        }

        /// <summary>
        /// Best-effort architecture detection from CPU name string. Only attempts simple substring matches
        /// for common Intel microarchitectures in Aurora R5-R8 era CPUs. Returns empty string if no match found.
        /// </summary>
        private static string DetectArchitectureFromCpuName(string cpuName)
        {
            if (string.IsNullOrEmpty(cpuName)) return "";

            var lower = cpuName.ToLowerInvariant();

            // Coffee Lake: 9th Gen (i9-9xxx, i7-9xxx), some 8th Gen (i7-8xxx with "Coffee" in name)
            if (lower.Contains("coffee lake") ||
                (lower.StartsWith("intel core") && lower.Contains("i9-")) ||
                (lower.StartsWith("intel core") && lower.Contains("i7-") && !lower.Contains("kaby")))
            {
                return "Coffee Lake";
            }

            // Kaby Lake: 7th Gen, some 8th Gen
            if (lower.Contains("kaby lake"))
            {
                return "Kaby Lake";
            }

            // Skylake: 6th Gen, some 7th Gen
            if (lower.Contains("skylake"))
            {
                return "Skylake";
            }

            return "";
        }
    }
}