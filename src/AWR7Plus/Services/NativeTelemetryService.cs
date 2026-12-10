using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Small native telemetry helpers used by SENSORS. Both APIs ship with Windows: no driver,
    /// no WMI query and no third-party library. Every failure is reported as NaN so the row just
    /// shows "--" without a console entry.
    /// </summary>
    internal static class NativeTelemetryService
    {
        private const int ProcessorInformationLevel = 11;
        private const uint StatusSuccess = 0;
        // Reused across refresh passes; a new array is allocated only if the CPU count changes.
        // The fan thread (SENSORS/fan poll) and the UI thread can both call the readers, so
        // every access to the shared array is serialized by this dedicated gate.
        private static readonly object ProcessorInfoGate = new object();
        private static PROCESSOR_POWER_INFORMATION[] _processors;
        // MaxMhz is a fixed hardware property: read it once and reuse it for every effective-clock sample.
        private static double _baseNominalMhz = double.NaN;

        /// <summary>
        /// Nominal maximum core clock from PROCESSOR_POWER_INFORMATION.MaxMhz, cached for the
        /// process lifetime. Falls back to the SMBIOS ~MHz registry value when the API fails.
        /// </summary>
        public static double ReadBaseNominalClockMhz()
        {
            var cached = Volatile.Read(ref _baseNominalMhz);
            if (cached > 0 && !double.IsNaN(cached)) return cached;

            var mhz = ReadMaxMhzFromPowerInformation();
            if (!(mhz > 0)) mhz = ReadMaxMhzFromRegistry();
            if (mhz > 0) Volatile.Write(ref _baseNominalMhz, mhz);
            return mhz;
        }

        private static double ReadMaxMhzFromPowerInformation()
        {
            try
            {
                lock (ProcessorInfoGate)
                {
                    var count = Environment.ProcessorCount;
                    if (count <= 0) return double.NaN;

                    var processors = _processors;
                    if (processors == null || processors.Length != count)
                        processors = _processors = new PROCESSOR_POWER_INFORMATION[count];
                    var status = CallNtPowerInformation(ProcessorInformationLevel, IntPtr.Zero, 0, processors,
                        (uint)(Marshal.SizeOf(typeof(PROCESSOR_POWER_INFORMATION)) * count));
                    if (status != StatusSuccess) return double.NaN;

                    var max = 0.0;
                    for (var i = 0; i < processors.Length; i++)
                        if (processors[i].MaxMhz > max) max = processors[i].MaxMhz;
                    return max;
                }
            }
            catch
            {
                return double.NaN;
            }
        }

        private static double ReadMaxMhzFromRegistry()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                var raw = key?.GetValue("~MHz");
                if (raw == null) return double.NaN;
                var mhz = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                return mhz > 0 ? mhz : double.NaN;
            }
            catch
            {
                return double.NaN;
            }
        }

        /// <summary>Live core clock from CallNtPowerInformation (PROCESSOR_POWER_INFORMATION.CurrentMhz).</summary>
        public static double ReadCpuClockMhz()
        {
            try
            {
                lock (ProcessorInfoGate)
                {
                    var count = Environment.ProcessorCount;
                    if (count <= 0) return double.NaN;

                    var processors = _processors;
                    if (processors == null || processors.Length != count)
                        processors = _processors = new PROCESSOR_POWER_INFORMATION[count];
                    var status = CallNtPowerInformation(ProcessorInformationLevel, IntPtr.Zero, 0, processors,
                        (uint)(Marshal.SizeOf(typeof(PROCESSOR_POWER_INFORMATION)) * count));
                    if (status != StatusSuccess) return double.NaN;

                    double total = 0;
                    var found = 0;
                    foreach (var processor in processors)
                    {
                        if (processor.CurrentMhz <= 0) continue;
                        total += processor.CurrentMhz;
                        found++;
                    }
                    return found > 0 ? total / found : double.NaN;
                }
            }
            catch
            {
                return double.NaN;
            }
        }

        // ---- Effective CPU clock via the in-box PDH counters -------------------------------
        // % Processor Performance tracks the real effective core clock - Intel Speed Shift
        // and Turbo Boost rises as well as idle dips - while CallNtPowerInformation's
        // CurrentMhz only reports coarse P-state steps. PDH is a user-mode in-box API: no
        // WMI query in the fan loop, no service dependency and no kernel driver. The rate
        // counter needs one seed collection before a value exists, and the 400 ms floor
        // below keeps rapid UI edit passes (PollAsync(0)) from destroying the two-sample
        // delta: they simply get the last good result back. Nothing here allocates.
        private static readonly object PdhGate = new object();
        private const uint PdhStatusSuccess = 0;
        private const uint PdhFmtDouble = 0x00000200;
        /// <summary>PDH_CSTATUS_VALID_DATA: the sample is valid (but not necessarily new).</summary>
        private const uint PdhCstatusValidData = 0;
        /// <summary>PDH_CSTATUS_NEW_DATA: a fresh valid sample - the normal steady-state case.</summary>
        private const uint PdhCstatusNewData = 1;
        private const double PdhMinCollectGapMs = 400.0;
        private const string PdhProcessorPerformancePath =
            @"\Processor Information(_Total)\% Processor Performance";
        private static IntPtr _pdhQuery = IntPtr.Zero;
        private static IntPtr _pdhCounter = IntPtr.Zero;
        private static bool _pdhUnavailable;
        private static bool _pdhSeeded;
        private static long _pdhLastCollectTicks;
        private static double _pdhLastMhz = double.NaN;

        /// <summary>
        /// Effective core clock in MHz from the OS perf counter: the nominal maximum clock
        /// times the percent processor performance, rounded to whole MHz. The very first call
        /// only seeds the rate counter and returns the raw CurrentMhz fallback; calls closer
        /// than 400 ms reuse the cached last good result. Any PDH failure silently falls back
        /// to <see cref="ReadCpuClockMhz"/>.
        /// </summary>
        public static double ReadEffectiveCpuClockMhz()
        {
            lock (PdhGate)
            {
                try
                {
                    if (_pdhUnavailable) return ReadCpuClockMhz();
                    if (_pdhQuery == IntPtr.Zero && !TryOpenPdhQuery()) return ReadCpuClockMhz();

                    var now = Stopwatch.GetTimestamp();
                    if (_pdhLastCollectTicks != 0 &&
                        Stopwatch.GetElapsedTime(_pdhLastCollectTicks).TotalMilliseconds < PdhMinCollectGapMs)
                    {
                        // Coalesced UI edit passes land here: serve the remembered result
                        // instead of collecting a too-close pair that would corrupt the delta.
                        return double.IsNaN(_pdhLastMhz) ? ReadCpuClockMhz() : _pdhLastMhz;
                    }

                    if (!_pdhSeeded)
                    {
                        // Rate counters deliver no value until a second raw sample exists:
                        // this collection only primes the counter, the caller gets the raw reading.
                        _pdhLastCollectTicks = now;
                        _pdhSeeded = PdhCollectQueryData(_pdhQuery) == PdhStatusSuccess;
                        return ReadCpuClockMhz();
                    }

                    if (PdhCollectQueryData(_pdhQuery) != PdhStatusSuccess)
                    {
                        _pdhLastCollectTicks = now;
                        return ReadCpuClockMhz();
                    }
                    _pdhLastCollectTicks = now;

                    if (PdhGetFormattedCounterValue(_pdhCounter, PdhFmtDouble, IntPtr.Zero,
                            out var value) != PdhStatusSuccess)
                        return ReadCpuClockMhz();

                    // Both PDH_CSTATUS_VALID_DATA (0) and PDH_CSTATUS_NEW_DATA (1) are good
                    // samples; anything else (e.g. PDH_CSTATUS_INVALID_DATA) means the rate
                    // counter is not ready yet and this call falls back.
                    if (value.CStatus != PdhCstatusValidData && value.CStatus != PdhCstatusNewData)
                        return ReadCpuClockMhz();

                    var percent = value.DoubleValue;
                    if (double.IsNaN(percent) || double.IsInfinity(percent) || percent <= 0)
                        return ReadCpuClockMhz();

                    var baseMhz = ReadBaseNominalClockMhz();
                    if (!(baseMhz > 0) || double.IsNaN(baseMhz) || double.IsInfinity(baseMhz))
                        return ReadCpuClockMhz();

                    var mhz = Math.Round(baseMhz * (percent / 100.0), 0);
                    if (double.IsNaN(mhz) || double.IsInfinity(mhz) || mhz <= 0)
                        return ReadCpuClockMhz();

                    _pdhLastMhz = mhz;
                    return mhz;
                }
                catch
                {
                    return ReadCpuClockMhz();
                }
            }
        }

        /// <summary>Opens the real-time query and adds the English-named counter once.</summary>
        private static bool TryOpenPdhQuery()
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != PdhStatusSuccess)
            {
                _pdhUnavailable = true;
                return false;
            }
            if (PdhAddEnglishCounterW(query, PdhProcessorPerformancePath, IntPtr.Zero, out var counter) !=
                PdhStatusSuccess)
            {
                PdhCloseQuery(query);
                _pdhUnavailable = true;
                return false;
            }
            _pdhQuery = query;
            _pdhCounter = counter;
            return true;
        }

        /// <summary>Physical RAM usage from GlobalMemoryStatusEx; output values are GB and percent.</summary>
        public static void ReadRam(out double usedPercent, out double usedGb, out double totalGb)
        {
            usedPercent = double.NaN;
            usedGb = double.NaN;
            totalGb = double.NaN;

            try
            {
                var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (!GlobalMemoryStatusEx(ref status)) return;

                const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;
                totalGb = status.ullTotalPhys / bytesPerGb;
                usedGb = (status.ullTotalPhys - status.ullAvailPhys) / bytesPerGb;
                usedPercent = status.ullTotalPhys > 0
                    ? (status.ullTotalPhys - status.ullAvailPhys) * 100.0 / status.ullTotalPhys
                    : double.NaN;
            }
            catch
            {
                usedPercent = double.NaN;
                usedGb = double.NaN;
                totalGb = double.NaN;
            }
        }

        // ---- CPU load via kernel32!GetSystemTimes -------------------------------------------
        // Driverless total-system load without perf counters, WMI queries or PDH. The fan
        // engine calls this once per poll tick; two consecutive reads produce the busy ratio.
        private static readonly object CpuLoadGate = new object();
        // Mirrors PdhMinCollectGapMs: SensorService.Refresh can run right after a fan poll,
        // and a too-close GetSystemTimes pair would destroy the delta window for both
        // callers. Rapid re-reads get the remembered ratio instead.
        private const double CpuLoadMinCollectGapMs = 400.0;
        private static ulong _prevIdleTicks;
        private static ulong _prevKernelTicks;
        private static ulong _prevUserTicks;
        private static bool _cpuLoadSeeded;
        private static double _lastCpuLoadRatio;
        private static long _cpuLoadLastCollectTicks;

        /// <summary>
        /// Total CPU busy ratio in [0, 1] from the deltas of two GetSystemTimes calls. Windows
        /// counts idle time inside kernel time, so busy = (kernel + user) - idle. The first
        /// call only seeds the counters and returns 0. A delta below 1 ms (rapid re-reads while
        /// the user drags UI sliders) or a call within the 400 ms sampling floor keeps the
        /// previous ratio without touching the counters, so the fan engine tick and a SENSORS
        /// refresh can never corrupt each other's delta window.
        /// </summary>
        public static double ReadCpuLoadRatio()
        {
            lock (CpuLoadGate)
            {
                try
                {
                    var now = Stopwatch.GetTimestamp();
                    if (_cpuLoadLastCollectTicks != 0 &&
                        Stopwatch.GetElapsedTime(_cpuLoadLastCollectTicks).TotalMilliseconds < CpuLoadMinCollectGapMs)
                    {
                        // Coalesced refreshes land here: serve the remembered ratio instead
                        // of collecting a too-close pair that would corrupt the delta.
                        return _lastCpuLoadRatio;
                    }
                    _cpuLoadLastCollectTicks = now;

                    if (!GetSystemTimes(out var idle, out var kernel, out var user))
                        return _lastCpuLoadRatio;

                    var idleTicks = ((ulong)idle.DwHighDateTime << 32) | idle.DwLowDateTime;
                    var kernelTicks = ((ulong)kernel.DwHighDateTime << 32) | kernel.DwLowDateTime;
                    var userTicks = ((ulong)user.DwHighDateTime << 32) | user.DwLowDateTime;

                    if (!_cpuLoadSeeded)
                    {
                        _prevIdleTicks = idleTicks;
                        _prevKernelTicks = kernelTicks;
                        _prevUserTicks = userTicks;
                        _cpuLoadSeeded = true;
                        return 0.0;
                    }

                    var dIdle = idleTicks - _prevIdleTicks;
                    var dKernel = kernelTicks - _prevKernelTicks;
                    var dUser = userTicks - _prevUserTicks;
                    var dTotal = dKernel + dUser;

                    // FILETIME is 100 ns ticks: 10,000 of them is one millisecond. Below that
                    // the sample is noise from an immediate re-read; keep the remembered value.
                    if (dTotal < 10_000) return _lastCpuLoadRatio;

                    var dBusy = dTotal > dIdle ? dTotal - dIdle : 0UL;
                    _prevIdleTicks = idleTicks;
                    _prevKernelTicks = kernelTicks;
                    _prevUserTicks = userTicks;
                    _lastCpuLoadRatio = Math.Clamp(dBusy / (double)dTotal, 0.0, 1.0);
                    return _lastCpuLoadRatio;
                }
                catch
                {
                    return _lastCpuLoadRatio;
                }
            }
        }

        // ---- GPU utilization / dedicated memory via the in-box GPU engine counters ---------
        // Replaces the Win32_PerfFormattedData_GPUPerformanceCounters_* WMI queries with the
        // same in-box performance data through PDH: no provider session in WmiPrvSE.exe, no
        // per-refresh connection and no locale dependency thanks to the English counter-name
        // variant. The wildcard counter enumerates the live pid/luid/engtype instance set on
        // every collect; every failure is silent NaN so the SENSORS rows keep showing "--"
        // exactly as before. Instance names are never marshalled to strings.
        private static readonly object GpuPdhGate = new object();
        private const uint PdhMoreData = 0x800007D2;
        private const string GpuEngineUtilizationPath =
            @"\GPU Engine(*)\Utilization Percentage";
        private const string GpuProcessMemoryPath =
            @"\GPU Process Memory(*)\Dedicated Usage";
        private static IntPtr _gpuPdhQuery;
        private static IntPtr _gpuUtilCounter;
        private static IntPtr _gpuMemoryCounter;
        private static bool _gpuPdhUnavailable;
        private static bool _gpuPdhSeeded;
        // Reused for every array read under GpuPdhGate and grown only when PDH demands more;
        // released by ClosePdhQueries. No per-refresh AllocHGlobal/FreeHGlobal pair.
        private static IntPtr _gpuPdhBuffer;
        private static uint _gpuPdhBufferBytes;
        /// <summary>Diagnostics/test hook: total PdhCollectQueryData calls on the GPU query.</summary>
        internal static long GpuPdhCollectCount;

        /// <summary>
        /// Both GPU metrics from ONE shared collect: SENSORS needs the utilization average and
        /// the dedicated-memory sum in the same pass, so the query is collected exactly once
        /// and both counters are formatted from that single snapshot.
        /// </summary>
        public static void ReadGpuPdhMetrics(out double utilizationPercent, out double dedicatedMemoryUsedGb)
        {
            utilizationPercent = double.NaN;
            dedicatedMemoryUsedGb = double.NaN;
            lock (GpuPdhGate)
            {
                try
                {
                    if (!TryCollectGpuPdh()) return;

                    var (average, utilizationItems) = AggregateGpuCounter(_gpuUtilCounter, sum: false);
                    if (utilizationItems > 0 && !double.IsNaN(average))
                        utilizationPercent = Math.Clamp(average, 0.0, 100.0);

                    var (bytes, memoryItems) = AggregateGpuCounter(_gpuMemoryCounter, sum: true);
                    if (memoryItems > 0 && !double.IsNaN(bytes))
                        dedicatedMemoryUsedGb = bytes / 1024.0 / 1024.0 / 1024.0;
                }
                catch
                {
                    // Silent NaN: the rows show "--" exactly like the removed WMI class path.
                }
            }
        }

        /// <summary>
        /// Average utilization percentage across every live GPU engine instance, clamped to
        /// [0, 100] - the same formula the GPUEngine WMI cooker produced. NaN when the machine
        /// exposes no GPU performance counters (same condition as the missing WMI class).
        /// </summary>
        public static double ReadGpuUtilizationPercent()
        {
            ReadGpuPdhMetrics(out var utilization, out _);
            return utilization;
        }

        /// <summary>
        /// Sum of the dedicated GPU memory used by all processes, in GB - the same aggregate
        /// the GPUProcessMemory WMI class reported. NaN when no counters exist.
        /// </summary>
        public static double ReadGpuDedicatedMemoryUsedGb()
        {
            ReadGpuPdhMetrics(out _, out var memoryGb);
            return memoryGb;
        }

        /// <summary>
        /// One shared query serves both counters. The first collect only primes the raw
        /// counters; formatted values exist from the second collect onwards.
        /// </summary>
        private static bool TryCollectGpuPdh()
        {
            if (_gpuPdhUnavailable) return false;
            if (_gpuPdhQuery == IntPtr.Zero && !TryOpenGpuPdhQuery()) return false;
            if (PdhCollectQueryData(_gpuPdhQuery) != PdhStatusSuccess) return false;
            GpuPdhCollectCount++;
            if (!_gpuPdhSeeded)
            {
                // Rate-style raw counters deliver nothing on their very first collection.
                _gpuPdhSeeded = true;
                return false;
            }
            return true;
        }

        /// <summary>Opens the wildcard query once; PdhCloseQuery frees both counters with it.</summary>
        private static bool TryOpenGpuPdhQuery()
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != PdhStatusSuccess)
            {
                _gpuPdhUnavailable = true;
                return false;
            }
            if (PdhAddEnglishCounterW(query, GpuEngineUtilizationPath, IntPtr.Zero, out var utilization) !=
                PdhStatusSuccess ||
                PdhAddEnglishCounterW(query, GpuProcessMemoryPath, IntPtr.Zero, out var memory) != PdhStatusSuccess)
            {
                PdhCloseQuery(query);
                _gpuPdhUnavailable = true;
                return false;
            }
            _gpuPdhQuery = query;
            _gpuUtilCounter = utilization;
            _gpuMemoryCounter = memory;
            return true;
        }

        /// <summary>
        /// Formats every live instance of one wildcard counter. The documented parameter
        /// order is (buffer size in bytes, item count); values are read directly from the
        /// item offsets (CStatus at +8, double at +16) with no per-item struct marshalling
        /// and no instance-name strings. Returns the aggregate plus the number of valid items.
        /// </summary>
        private static (double Value, uint Items) AggregateGpuCounter(IntPtr counter, bool sum)
        {
            uint bufferSize = 0;
            uint itemCount = 0;
            if (PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount,
                    IntPtr.Zero) != PdhMoreData)
                return (double.NaN, 0);

            if (bufferSize > _gpuPdhBufferBytes)
            {
                if (_gpuPdhBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_gpuPdhBuffer);
                _gpuPdhBuffer = Marshal.AllocHGlobal((int)bufferSize);
                _gpuPdhBufferBytes = bufferSize;
            }

            if (PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, _gpuPdhBuffer) !=
                PdhStatusSuccess)
                return (double.NaN, 0);

            var itemSize = (uint)Marshal.SizeOf(typeof(PDH_FMT_COUNTERVALUE_ITEM_W));
            if (bufferSize < itemCount * itemSize) return (double.NaN, itemCount);

            double total = 0;
            uint valid = 0;
            for (var i = 0u; i < itemCount; i++)
            {
                var item = _gpuPdhBuffer + (int)(i * itemSize);
                // PDH_FMT_COUNTERVALUE_ITEM_W on x64: szName at +0, CStatus at +8, double at +16.
                var status = unchecked((uint)Marshal.ReadInt32(item, 8));
                if (status != PdhCstatusValidData && status != PdhCstatusNewData) continue;
                var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) continue;
                total += value;
                valid++;
            }
            return valid == 0
                ? (double.NaN, itemCount)
                : (sum ? total : total / valid, valid);
        }

        /// <summary>
        /// Closes both long-lived PDH queries (effective CPU clock + GPU counters) and frees
        /// the reusable GPU array buffer. Idempotent; the next read reopens what it needs.
        /// </summary>
        public static void ClosePdhQueries()
        {
            lock (PdhGate)
            {
                if (_pdhQuery != IntPtr.Zero)
                {
                    PdhCloseQuery(_pdhQuery);
                    _pdhQuery = IntPtr.Zero;
                    _pdhCounter = IntPtr.Zero;
                    _pdhSeeded = false;
                    _pdhLastCollectTicks = 0;
                    _pdhLastMhz = double.NaN;
                }
            }
            lock (GpuPdhGate)
            {
                if (_gpuPdhQuery != IntPtr.Zero)
                {
                    PdhCloseQuery(_gpuPdhQuery);
                    _gpuPdhQuery = IntPtr.Zero;
                    _gpuUtilCounter = IntPtr.Zero;
                    _gpuMemoryCounter = IntPtr.Zero;
                }
                _gpuPdhSeeded = false;
                if (_gpuPdhBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_gpuPdhBuffer);
                    _gpuPdhBuffer = IntPtr.Zero;
                    _gpuPdhBufferBytes = 0;
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint DwLowDateTime;
            public uint DwHighDateTime;
        }

        /// <summary>
        /// PDH_FMT_COUNTERVALUE with the exact win-x64 layout: the DWORD CStatus sits FIRST
        /// at offset 0, then 4 bytes of alignment padding, then the 8-byte value union at
        /// offset 8 (the double member with PDH_FMT_DOUBLE). A swapped Sequential layout
        /// silently read garbage as the status and made every formatted read fail, which is
        /// why the engine kept showing the coarse P-state clock instead of the real Turbo.
        /// </summary>
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double DoubleValue;
        }

        /// <summary>
        /// PDH_FMT_COUNTERVALUE_ITEM_W on x64: the instance-name pointer at offset 0, then the
        /// 16-byte formatted value at offset 8 - 24 bytes total. The name stays an unmarshalled
        /// pointer: the aggregate never needs the string, so no per-item allocation exists.
        /// </summary>
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct PDH_FMT_COUNTERVALUE_ITEM_W
        {
            public IntPtr szName;
            public PDH_FMT_COUNTERVALUE FmtValue;
        }

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer,
            uint inputBufferSize, [Out] PROCESSOR_POWER_INFORMATION[] outputBuffer, uint outputBufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("kernel32.dll", SetLastError = false)]
        private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

        // All PDH entry points are in-box user-mode APIs (pdh.dll): no WMI provider session,
        // no driver and no locale dependency thanks to the English counter-name variant.
        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(
            [MarshalAs(UnmanagedType.LPWStr)] string dataSource, IntPtr userData, out IntPtr queryHandle);

        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr queryHandle,
            [MarshalAs(UnmanagedType.LPWStr)] string counterPath, IntPtr userData, out IntPtr counterHandle);

        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true)]
        private static extern uint PdhCollectQueryData(IntPtr queryHandle);

        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true)]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counterHandle, uint format,
            IntPtr counterType, out PDH_FMT_COUNTERVALUE value);

        // Documented order: lpdwBufferSize (bytes, in/out) FIRST, lpdwItemCount (out) SECOND.
        // A swapped pair makes PDH write past the caller's buffer and crash the process.
        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArrayW(IntPtr counterHandle, uint format,
            ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true)]
        private static extern uint PdhCloseQuery(IntPtr queryHandle);
    }
}
