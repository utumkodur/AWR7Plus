using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// HWiNFO-style sensor table built exclusively from built-in Windows APIs:
    /// ACPI/WMI telemetry, Win32_PerfFormattedData counters, native CallNtPowerInformation /
    /// GlobalMemoryStatusEx and the in-box Windows Storage IOCTL for every physical drive.
    /// The Windows event log and SMART are not queried.
    /// </summary>
    public sealed class SensorService : ISensorService
    {
        private static readonly (string Key, string Label, string Unit, string Source)[] FixedRows =
        {
            ("gpu.core.temp", "GPU Core (Die)",       "°C",  "Live GPU silicon core temperature (NVAPI / AMD ADL)"),
            ("cpu.temp",      "MB: CPU Socket Zone",  "°C",  "Motherboard thermistor near the CPU socket"),
            ("ambient.temp",  "MB: Chassis Ambient", "°C",  "Internal motherboard case ambient thermistor"),
            ("gpu.zone.temp", "MB: GPU / PCIe Zone",  "°C",  "Motherboard thermistor near the graphics-card / PCIe slot"),
            ("cpu.smart.temp","CPU: Smart Zone (Est.)","°C", "Estimated CPU zone: MB CPU Zone + smoothed load/clock"),
            ("fan.cpu.rpm",   "CPU_FAN",              "RPM", "Live CPU fan speed"),
            ("fan.top.rpm",   "TOP_FAN",              "RPM", "Live top fan speed"),
            ("fan.front.rpm", "FRONT_FAN",            "RPM", "Live front fan speed"),
            ("fan.cpu.duty",  "CPU_FAN %",            "%",   "Current CPU fan speed setting"),
            ("fan.top.duty",  "TOP_FAN %",            "%",   "Current top fan speed setting"),
            ("fan.front.duty","FRONT_FAN %",          "%",   "Current front fan speed setting"),
            ("cpu.load",      "CPU Load %",           "%",   "Current processor usage"),
            ("cpu.clock",     "CPU Clock (MHz)",      "MHz", "Current processor speed"),
            ("gpu.load",      "GPU Load %",           "%",   "Current graphics card usage"),
            ("gpu.mem.used.gb", "GPU Memory Used (GB)","GB", "Memory used by graphics processes"),
            ("ram.used.pct",  "RAM Used %",           "%",   "Current system memory usage"),
            ("ram.used.gb",   "RAM Used (GB)",        "GB",  "System memory in use"),
            // Optional PawnIO kernel-driver MSR telemetry (experimental TUNING backend). Every
            // row is fixed and shows "--" until the driver + IntelMSR module is actually ready.
            ("pawnio.cpu.package.power", "CPU Package Power (W)",  "W",  "Live whole-package power via PawnIO (RAPL energy counter)"),
            ("pawnio.cpu.ia.power",      "CPU IA Cores Power (W)", "W",  "Live IA-cores power via PawnIO (RAPL PP0 energy counter)"),
            ("pawnio.cpu.uncore.power",  "CPU Uncore Power (W)",   "W",  "Package power minus IA-cores power via PawnIO (RAPL)"),
            ("pawnio.cpu.core.vid",      "CPU Core VID (V)",       "V",  "Live core voltage ID via PawnIO (MSR_PERF_STATUS)"),
            ("pawnio.cpu.effective.clock", "CPU Effective Clock (MSR) (MHz)", "MHz", "Fastest core clock via PawnIO (IA32_APERF / IA32_MPERF)"),
            ("pawnio.cpu.package.die",   "CPU Package Die (°C)",   "°C", "Live package die temperature via PawnIO (DTS digital readout)"),
            ("pawnio.cpu.core.max.temp", "CPU Core Max (°C)",      "°C", "Hottest core temperature via PawnIO (per-core DTS digital readout)"),
            ("pawnio.cpu.tjmax.distance", "CPU TjMax Distance (°C)", "°C", "Throttle headroom of the hottest core via PawnIO (TjMax - TCC offset - core max)"),
            ("pawnio.cpu.core0.temp",    "CPU Core #0 (°C)",       "°C", "Live core 0 temperature via PawnIO (DTS digital readout)"),
            ("pawnio.cpu.core1.temp",    "CPU Core #1 (°C)",       "°C", "Live core 1 temperature via PawnIO (DTS digital readout)"),
            ("pawnio.cpu.core2.temp",    "CPU Core #2 (°C)",       "°C", "Live core 2 temperature via PawnIO (DTS digital readout)"),
            ("pawnio.cpu.core3.temp",    "CPU Core #3 (°C)",       "°C", "Live core 3 temperature via PawnIO (DTS digital readout)"),
            ("pawnio.cpu.core4.temp",    "CPU Core #4 (°C)",       "°C", "Live core 4 temperature via PawnIO (DTS digital readout)"),
            ("pawnio.cpu.core5.temp",    "CPU Core #5 (°C)",       "°C", "Live core 5 temperature via PawnIO (DTS digital readout)")
        };

        /// <summary>Every PawnIO row key, so the NaN seed pass never misses a row.</summary>
        private static readonly string[] PawnIoRowKeys =
        {
            "pawnio.cpu.package.power",
            "pawnio.cpu.ia.power",
            "pawnio.cpu.uncore.power",
            "pawnio.cpu.core.vid",
            "pawnio.cpu.effective.clock",
            "pawnio.cpu.package.die",
            "pawnio.cpu.core.max.temp",
            "pawnio.cpu.tjmax.distance",
            "pawnio.cpu.core0.temp",
            "pawnio.cpu.core1.temp",
            "pawnio.cpu.core2.temp",
            "pawnio.cpu.core3.temp",
            "pawnio.cpu.core4.temp",
            "pawnio.cpu.core5.temp"
        };

        /// <summary>Physical core count for the Aurora R7 target CPU (i7-8700K).</summary>
        private const int PawnIoCoreCount = 6;

        /// <summary>
        /// User-friendly hover text for every fixed row: what the number means in plain English.
        /// Fan rows add their live THERMALS custom name on top of this base text in
        /// RefreshFanNames(). No API names, register addresses or internal jargon.
        /// </summary>
        private static readonly IReadOnlyDictionary<string, string> RowToolTips =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["gpu.core.temp"] = "Live graphics card core temperature, in degrees Celsius.",
                ["cpu.temp"] = "Motherboard temperature sensor near the processor, in degrees Celsius.\nMeasures the board area around the CPU socket, not the CPU core itself.",
                ["ambient.temp"] = "Internal case ambient temperature inside the chassis, in degrees Celsius.",
                ["gpu.zone.temp"] = "Motherboard temperature sensor near the graphics card slot, in degrees Celsius.\nMeasures the board area around the slot, not the GPU core itself.",
                ["cpu.smart.temp"] = "Estimated processor-zone temperature, in degrees Celsius.\nCombines the motherboard CPU-zone sensor with smoothed CPU load and clock speed, so it reacts to sustained CPU load faster than the board sensor alone.\nTEMP ALERT always watches the physical motherboard sensor.",
                ["fan.cpu.rpm"] = "Live CPU fan speed in RPM.",
                ["fan.top.rpm"] = "Live top fan speed in RPM.",
                ["fan.front.rpm"] = "Live front fan speed in RPM.",
                ["fan.cpu.duty"] = "Current CPU fan speed setting (%).",
                ["fan.top.duty"] = "Current top fan speed setting (%).",
                ["fan.front.duty"] = "Current front fan speed setting (%).",
                ["cpu.load"] = "Overall processor usage across all cores, in percent.",
                ["cpu.clock"] = "Current effective processor clock speed, in MHz.",
                ["gpu.load"] = "Current graphics card usage, in percent.",
                ["gpu.mem.used.gb"] = "Dedicated graphics memory (VRAM) currently in use, in GB.",
                ["ram.used.pct"] = "Percentage of physical RAM currently in use.",
                ["ram.used.gb"] = "Physical RAM currently in use, in GB.",
                ["pawnio.cpu.package.power"] = "Live whole-package CPU power draw in watts.\nRead from the processor's built-in energy counter through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.ia.power"] = "Live power draw of the CPU cores (IA domain) in watts.\nRead from the processor's built-in energy counter through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.uncore.power"] = "Live power draw of the rest of the processor package in watts: everything outside the CPU cores, such as the ring bus, the integrated graphics and the memory controller.\nPackage power minus CPU-core power, read through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core.vid"] = "Live CPU core voltage ID in volts.\nRead from the processor's performance-status register through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.effective.clock"] = "Live effective clock of the fastest CPU core, in MHz, measured from the processor's own per-core counters.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed or no core was active.",
                ["pawnio.cpu.package.die"] = "Live package die temperature in degrees Celsius, straight from the processor's own digital thermal sensor.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core.max.temp"] = "Live temperature of the hottest CPU core in degrees Celsius, straight from the processor's own digital thermal sensors.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.tjmax.distance"] = "How many degrees Celsius the hottest CPU core is still away from thermal throttling. 0 means the processor is at its throttle point.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core0.temp"] = "Live temperature of CPU core 0 in degrees Celsius, straight from the processor's own digital thermal sensor.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core1.temp"] = "Live temperature of CPU core 1 in degrees Celsius, straight from the processor's own digital thermal sensor.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core2.temp"] = "Live temperature of CPU core 2 in degrees Celsius, straight from the processor's own digital thermal sensor.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core3.temp"] = "Live temperature of CPU core 3 in degrees Celsius, straight from the processor's own digital thermal sensor.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core4.temp"] = "Live temperature of CPU core 4 in degrees Celsius, straight from the processor's own digital thermal sensor.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed.",
                ["pawnio.cpu.core5.temp"] = "Live temperature of CPU core 5 in degrees Celsius, straight from the processor's own digital thermal sensor.\nRead through the optional PawnIO driver; shows '--' when PawnIO is not installed."
            };

        private readonly IWmiHardwareService _hw;
        private readonly FanCurveEngine _fanEngine;
        private readonly IStorageTemperatureService _storage;
        private readonly IGpuTemperatureService _gpuTemp;
        // Optional PawnIO kernel-driver bridge; null means the TUNING backend is not installed.
        private readonly IPawnIoOcService _pawnIo;
        // RAPL energy-counter delta state: the 32-bit counters wrap, so every delta is taken
        // modulo 2^32 against the previous sample's timestamp.
        private ulong _prevPkgEnergy;
        private ulong _prevPp0Energy;
        private long _energyTicks;
        private bool _energySeeded;
        // IA32_APERF / IA32_MPERF delta state per physical core for the effective-clock row. The
        // first sample of a core only seeds its counters; a core whose read fails is re-seeded by
        // its next successful read, so a gap never becomes a stale interval.
        private readonly ulong[] _prevMperf = new ulong[PawnIoCoreCount];
        private readonly ulong[] _prevAperf = new ulong[PawnIoCoreCount];
        private readonly bool[] _perfCoreSeeded = new bool[PawnIoCoreCount];
        // Replaced by each background storage pass so newly supported drives can add a row.
        private IReadOnlyList<StorageTemperatureReading> _storageReadings;
        private readonly ILogService _log;
        private readonly IReadOnlyList<FanConfig> _fans;
        private readonly IDictionary<string, string> _sensorNames;
        private readonly string _reportDirectory;
        private readonly Dictionary<string, SensorRow> _index = new Dictionary<string, SensorRow>();
        // Reused every refresh; Clear keeps the buckets so no dictionary/array is allocated.
        private readonly Dictionary<string, double> _samples = new Dictionary<string, double>(StringComparer.Ordinal);
        // Reused update snapshot: the UI pass reads this buffer directly (no per-refresh copy)
        // and skips itself when a newer background pass has already superseded its version.
        // The short _uiUpdateGate makes the producer's stamp+copy and the consumer's read one
        // atomic unit each: the buffer can never be refilled underneath a running UI pass.
        private readonly object _uiUpdateGate = new object();
        private KeyValuePair<string, double>[] _uiUpdates = new KeyValuePair<string, double>[64];
        private int _uiUpdateCount;
        private int _uiUpdateVersion;

        private bool _isViewReady;
        public ObservableCollection<SensorRow> Rows { get; } = new ObservableCollection<SensorRow>();
        public bool Frozen { get; set; }
        public DateTime LastRefresh { get; private set; } = DateTime.Now;
        public string FanGroupToolTip { get; private set; } = string.Empty;
        /// <summary>True when all hardware probes have completed successfully and the view is ready for display.</summary>
        public bool IsViewReady { get => _isViewReady; set => _isViewReady = value; }
        public string MemorySummaryText { get; private set; } = "SMBIOS MEMORY: unavailable";

        public SensorService(IWmiHardwareService hardware, ILogService log, string appDirectory,
            IReadOnlyList<FanConfig> fans, IDictionary<string, string> sensorNames,
            IStorageTemperatureService storage = null, FanCurveEngine fanEngine = null,
            IGpuTemperatureService gpuTemp = null, IPawnIoOcService pawnIo = null)
        {
            _hw = hardware;
            _fanEngine = fanEngine;
            _storage = storage;
            _gpuTemp = gpuTemp;
            _pawnIo = pawnIo;
            _log = log;
            _fans = fans ?? Array.Empty<FanConfig>();
            _sensorNames = sensorNames ?? new Dictionary<string, string>();
            _reportDirectory = Path.Combine(appDirectory, "logs", "sensors");
            Directory.CreateDirectory(_reportDirectory);
            _storageReadings = _storage?.Initialize() ?? Array.Empty<StorageTemperatureReading>();
            MemorySummaryText = BuildMemorySummary();
            _isViewReady = true;
            UiDispatcher.Invoke(() =>
            {
                EnsureRows();
                RefreshFanNames();
            });
        }

        private string BuildMemorySummary()
        {
            var modules = _hw.GetMemoryModules();
            if (modules == null || modules.Count == 0) return "SMBIOS MEMORY: unavailable";

            var speeds = modules.Select(m => m.SpeedMts).Where(v => v > 0).Distinct().OrderBy(v => v);
            var voltages = modules.Select(m => m.VoltageMv).Where(v => v > 0).Distinct().OrderBy(v => v);
            var speedText = speeds.Any() ? $"{string.Join("/", speeds)} MT/s" : "N/A";
            var voltageText = voltages.Any() ? $"{string.Join("/", voltages)} mV" : "N/A";
            // InvariantCulture keeps the decimal separator consistent with the table (32.0 GB,
            // not 32,0 GB) regardless of the Windows regional format.
            var capacity = modules.Sum(m => m.CapacityGb).ToString("0.0", CultureInfo.InvariantCulture);
            return $"SMBIOS MEMORY: {capacity} GB  " +
                   $"{speedText}  {voltageText}  ({modules.Count} module{(modules.Count == 1 ? "" : "s")})";
        }

        private void EnsureRows()
        {
            foreach (var (key, label, unit, source) in FixedRows)
                EnsureRow(key, label, unit, source);
            var driveReadings = Volatile.Read(ref _storageReadings);
            for (var i = 0; i < driveReadings.Count; i++)
            {
                var reading = driveReadings[i];
                EnsureRow(reading.Key, reading.Label, "°C", reading.Source);
            }
        }

        private SensorRow EnsureRow(string key, string label, string unit, string source, bool isBinaryStatus = false)
        {
            if (_index.TryGetValue(key, out var existing)) return existing;
            var row = new SensorRow(key, label, unit, source, isBinaryStatus);
            ApplyName(row);
            // Every row gets a concrete description from creation; fan rows are enriched with
            // their THERMALS custom name by RefreshFanNames() below.
            row.SetHoverText(RowToolTips.TryGetValue(key, out var detail)
                ? detail
                : $"{label}\nLive storage drive temperature, in degrees Celsius.");
            _index[key] = row;
            Rows.Add(row);
            return row;
        }

        private double SampleValue(uint raw)
            => !_hw.IsAvailable || raw == uint.MaxValue ? double.NaN : Convert.ToDouble(raw);

        public void Refresh(bool force = false)
        {
            if (Frozen) return;
            // In the tray / minimized state the fan engine already performs the essential
            // thermal and pump reads. Skip perf counters, NVMe IOCTLs and UI dispatch entirely.
            if (!UiActivity.IsVisible && !force) return;
            var samples = _samples;
            samples.Clear();

            if (_hw.IsAvailable && _hw.IsHardwareSupported)
            {
                // While the fan engine runs, every board thermistor, fan telemetry triple and
                // the CPU estimate are already cached per poll tick: one lock-free snapshot
                // read replaces nine separate GetTemperature/GetFanRpm/GetFanPwm WMI calls.
                // When the engine is stopped the direct hardware reads below stay as before.
                var engineLive = _fanEngine != null && _fanEngine.IsRunning;
                samples["gpu.core.temp"] = ReadGpuCoreTemperature();
                samples["cpu.temp"] = ReadBoardTemperature(SensorId.CpuAmbient1);
                samples["ambient.temp"] = ReadBoardTemperature(SensorId.Ambient2);
                samples["gpu.zone.temp"] = ReadBoardTemperature(SensorId.GpuSystem);
                samples["fan.cpu.rpm"] = ReadFanRpm(FanId.Cpu, engineLive);
                samples["fan.top.rpm"] = ReadFanRpm(FanId.Top, engineLive);
                samples["fan.front.rpm"] = ReadFanRpm(FanId.Front, engineLive);
                samples["fan.cpu.duty"] = ReadFanPwm(FanId.Cpu, engineLive);
                samples["fan.top.duty"] = ReadFanPwm(FanId.Top, engineLive);
                samples["fan.front.duty"] = ReadFanPwm(FanId.Front, engineLive);
            }
            else
            {
                samples["gpu.core.temp"] = double.NaN;
                samples["cpu.temp"] = double.NaN;
                samples["ambient.temp"] = double.NaN;
                samples["gpu.zone.temp"] = double.NaN;
                samples["fan.cpu.rpm"] = double.NaN;
                samples["fan.top.rpm"] = double.NaN;
                samples["fan.front.rpm"] = double.NaN;
                samples["fan.cpu.duty"] = double.NaN;
                samples["fan.top.duty"] = double.NaN;
                samples["fan.front.duty"] = double.NaN;
            }

            samples["cpu.load"] = ReadCpuLoad();
            samples["cpu.clock"] = ReadEffectiveCpuClockMhz();
            // One shared PDH collect serves both GPU rows (utilization average + dedicated
            // memory sum); the old path collected the same query twice back to back.
            NativeTelemetryService.ReadGpuPdhMetrics(out var gpuLoad, out var gpuMemoryGb);
            samples["gpu.load"] = gpuLoad;
            samples["gpu.mem.used.gb"] = gpuMemoryGb;
            ReadRam(samples);
            ReadStorageTemperatures(samples);

            // CPU: Smart Zone estimate straight from the fan engine's per-tick observer cache:
            // no extra WMI query, no perf counter and no allocation on this path.
            samples["cpu.smart.temp"] =
                _fanEngine != null && _fanEngine.TryGetLiveCpuSmartTemperature(out var smartTemp)
                    ? smartTemp
                    : double.NaN;

            // Optional PawnIO MSR telemetry (package/IA power, VID, package + per-core DTS).
            ReadPawnIoTelmetry(samples);

            // Snapshot before handing off: a queued UI update must never read a dictionary that
            // the next background refresh has already cleared. The reused buffer carries a
            // version stamp instead: a pass superseded by a newer refresh is skipped entirely,
            // and the row lookup goes through the key index (no per-row key scan).
            int version;
            lock (_uiUpdateGate)
            {
                version = Interlocked.Increment(ref _uiUpdateVersion);
                if (samples.Count > _uiUpdates.Length)
                    Array.Resize(ref _uiUpdates, Math.Max(samples.Count, _uiUpdates.Length * 2));
                ((ICollection<KeyValuePair<string, double>>)samples).CopyTo(_uiUpdates, 0);
                Volatile.Write(ref _uiUpdateCount, samples.Count);
            }
            _ = UiDispatcher.InvokeAsync(() =>
            {
                // Consume under the same short gate: even if a newer pass starts mid-read, the
                // buffer cannot be refilled underneath this loop, and the version check (taken
                // once the gate is held) drops any pass that a newer refresh already replaced.
                lock (_uiUpdateGate)
                {
                    if (Volatile.Read(ref _uiUpdateVersion) != version) return;
                    if (!_isViewReady) return;
                    EnsureRows();
                    var count = Volatile.Read(ref _uiUpdateCount);
                    for (var j = 0; j < count; j++)
                    {
                        if (_index.TryGetValue(_uiUpdates[j].Key, out var row))
                            row.Update(_uiUpdates[j].Value);
                    }
                }
                LastRefresh = DateTime.Now;
            });
        }

        public void ResetStatistics()
        {
            UiDispatcher.Invoke(() =>
            {
                foreach (var row in Rows) row.ResetStatistics();
                LastRefresh = DateTime.Now;
            });
        }

        /// <summary>
        /// Motherboard thermistor from the fan engine's persistent per-tick cache when it is
        /// running; a direct (guarded) WMI read only when the engine is stopped.
        /// </summary>
        private double ReadBoardTemperature(SensorId id)
        {
            if (_fanEngine != null && _fanEngine.IsRunning &&
                _fanEngine.TryGetLiveSensorTemperature(id, out var cached) && cached >= 0)
                return cached;
            return SampleValue(_hw.GetTemperature(id));
        }

        /// <summary>
        /// Effective core clock from the in-box PDH counter. The native reader has its own
        /// 400 ms sampling floor, so an on-tab SENSORS refresh always gets the freshest value
        /// without disturbing the fan engine's delta window, even when the CPU: Smart Zone
        /// observer skipped its PDH read during an idle tick.
        /// </summary>
        private double ReadEffectiveCpuClockMhz() => NativeTelemetryService.ReadEffectiveCpuClockMhz();

        /// <summary>
        /// Filtered tachometer when THERMALS owns the channel; the worker snapshot while the
        /// engine runs; raw WMI otherwise. The filter is preserved exactly as before.
        /// </summary>
        private double ReadFanRpm(FanId id, bool engineLive)
        {
            if (_fanEngine != null && _fanEngine.TryGetFilteredRpm(id, out var rpm)) return rpm;
            if (engineLive && _fanEngine.TryGetLiveFanTelemetry(id, out _, out var liveRpm, out _) &&
                liveRpm >= 0)
                return liveRpm;
            return SampleValue(_hw.GetFanRpm(id));
        }

        /// <summary>Duty readback from the worker snapshot while the engine runs; WMI otherwise.</summary>
        private double ReadFanPwm(FanId id, bool engineLive)
        {
            if (engineLive && _fanEngine.TryGetLiveFanTelemetry(id, out _, out _, out var pwm) &&
                pwm >= 0)
                return pwm;
            return SampleValue(_hw.GetFanPwm(id));
        }

        /// <summary>
        /// Real GPU silicon core temperature. The fan engine already caches one driver-API read
        /// per poll tick, so that value is preferred; a direct read is the rare fallback.
        /// </summary>
        private double ReadGpuCoreTemperature()
        {
            if (_fanEngine != null && _fanEngine.TryGetLiveGpuCoreTemperature(out var cached))
                return cached;
            var value = _gpuTemp?.ReadCoreTemperatureC();
            return value.HasValue && !double.IsNaN(value.Value) ? value.Value : double.NaN;
        }

        /// <summary>
        /// CPU load from the same driverless GetSystemTimes reader the fan engine uses. The
        /// 400 ms sampling floor inside the native reader keeps the SENSORS refresh and the
        /// fan tick from corrupting each other's delta, so the active tab reads this source
        /// directly instead of relying on the observer (which may be paused off-tab/idle).
        /// </summary>
        private double ReadCpuLoad()
            => Math.Clamp(NativeTelemetryService.ReadCpuLoadRatio() * 100.0, 0.0, 100.0);

        private static void ReadRam(Dictionary<string, double> samples)
        {
            NativeTelemetryService.ReadRam(out var usedPercent, out var usedGb, out _);
            samples["ram.used.pct"] = usedPercent;
            samples["ram.used.gb"] = usedGb;
        }

        /// <summary>One cached-handle IOCTL per supported drive; unsupported devices are skipped
        /// silently and never create a dead "-- °C" row.</summary>
        private void ReadStorageTemperatures(Dictionary<string, double> samples)
        {
            if (_storage == null) return;
            var readings = _storage.Read();
            Volatile.Write(ref _storageReadings, readings);
            for (var i = 0; i < readings.Count; i++)
                samples[readings[i].Key] = readings[i].TemperatureC;
        }

        /// <summary>
        /// Live MSR telemetry via the optional PawnIO driver. Every row is seeded to NaN first so
        /// a transient read failure or an absent driver leaves a clean "--" with zero log spam.
        /// </summary>
        private void ReadPawnIoTelmetry(Dictionary<string, double> samples)
        {
            for (var i = 0; i < PawnIoRowKeys.Length; i++)
                samples[PawnIoRowKeys[i]] = double.NaN;

            var pawn = _pawnIo;
            if (pawn == null || !pawn.IsReady) return;

            // Package / IA-cores power from the RAPL energy counters. The 32-bit counters wrap,
            // so every delta is taken modulo 2^32 and divided by the elapsed wall-clock seconds.
            if (pawn.TryReadMsr(Msr.PkgEnergyStatus, out var pkgRaw) &&
                pawn.TryReadMsr(Msr.Pp0EnergyStatus, out var pp0Raw))
            {
                var energyUnitJ = pawn.RapEnergyUnitJ;
                var now = Stopwatch.GetTimestamp();
                var pkg = pkgRaw & 0xFFFFFFFF;
                var pp0 = pp0Raw & 0xFFFFFFFF;
                if (_energySeeded && energyUnitJ > 0 && !double.IsNaN(energyUnitJ))
                {
                    var seconds = Stopwatch.GetElapsedTime(_energyTicks).TotalSeconds;
                    if (seconds > 0)
                    {
                        var dPkg = (pkg - _prevPkgEnergy) & 0xFFFFFFFF;
                        var dPp0 = (pp0 - _prevPp0Energy) & 0xFFFFFFFF;
                        samples["pawnio.cpu.package.power"] = dPkg * energyUnitJ / seconds;
                        samples["pawnio.cpu.ia.power"] = dPp0 * energyUnitJ / seconds;
                    }
                }
                _prevPkgEnergy = pkg;
                _prevPp0Energy = pp0;
                _energyTicks = now;
                _energySeeded = true;
            }

            // Power drawn outside the IA cores. Both inputs come from the same tick above, so a
            // missing or not-yet-seeded energy counter leaves this row at "--" as well.
            samples["pawnio.cpu.uncore.power"] = PawnIoOcService.ComputeUncorePower(
                samples["pawnio.cpu.package.power"], samples["pawnio.cpu.ia.power"]);

            // Core VID from MSR_PERF_STATUS bits 47:32, 1/8192 V per bit.
            if (pawn.TryReadMsr(Msr.PerfStatus, out var perfStatus))
                samples["pawnio.cpu.core.vid"] = ((perfStatus >> 32) & 0xFFFF) / 8192.0;

            // Fastest effective core clock of this tick, from the per-core APERF / MPERF deltas.
            samples["pawnio.cpu.effective.clock"] = ReadPawnIoEffectiveClock(pawn);

            // DTS temperatures: TjMax minus the digital readout (bits 22:16). The package die
            // comes from the package thermal status MSR; each core is read with the calling
            // thread pinned to that physical core. The hottest of those core readings feeds the
            // CPU Core Max row and, with the TCC activation offset, the throttle headroom.
            var tjMax = pawn.TjMaxC;
            if (tjMax > 0 && !double.IsNaN(tjMax))
            {
                if (pawn.TryReadMsr(Msr.PackageThermStatus, out var pkgTherm))
                    samples["pawnio.cpu.package.die"] = tjMax - ((pkgTherm >> 16) & 0x7F);

                var coreMax = double.NaN;
                for (var core = 0; core < PawnIoCoreCount; core++)
                {
                    if (!pawn.TryReadMsrOnCore(core, Msr.ThermStatus, out var coreTherm)) continue;
                    var coreTemp = tjMax - ((coreTherm >> 16) & 0x7F);
                    samples[$"pawnio.cpu.core{core}.temp"] = coreTemp;
                    if (double.IsNaN(coreMax) || coreTemp > coreMax) coreMax = coreTemp;
                }
                samples["pawnio.cpu.core.max.temp"] = coreMax;
                samples["pawnio.cpu.tjmax.distance"] = PawnIoOcService.ComputeTjMaxDistance(
                    tjMax, pawn.TccActivationOffsetC, coreMax);
            }
        }

        /// <summary>
        /// Highest effective core clock of this refresh in MHz. IA32_MPERF and IA32_APERF are read
        /// per physical core and compared with that core's previous sample: the first sample of a
        /// core is only its seed (no value), and a core whose reference counter did not advance
        /// (idle or asleep) is skipped. NaN when the base ratio is unknown or no core produced a
        /// measurable interval; the row then shows "--".
        /// </summary>
        private double ReadPawnIoEffectiveClock(IPawnIoOcService pawn)
        {
            var ratio = pawn.MaxNonTurboRatio;
            if (ratio <= 0) return double.NaN;

            var max = double.NaN;
            for (var core = 0; core < PawnIoCoreCount; core++)
            {
                if (!pawn.TryReadCoreMperfAperf(core, out var mperf, out var aperf))
                {
                    // The next successful read of this core starts a fresh interval.
                    _perfCoreSeeded[core] = false;
                    continue;
                }

                var seeded = _perfCoreSeeded[core] && mperf >= _prevMperf[core] && aperf >= _prevAperf[core];
                var deltaMperf = mperf - _prevMperf[core];
                var deltaAperf = aperf - _prevAperf[core];
                _prevMperf[core] = mperf;
                _prevAperf[core] = aperf;
                _perfCoreSeeded[core] = true;
                // First sample, or a counter that went backwards (cleared since the last pass).
                if (!seeded) continue;

                var mhz = PawnIoOcService.ComputeEffectiveClockMhz(ratio, deltaAperf, deltaMperf);
                if (!double.IsNaN(mhz) && (double.IsNaN(max) || mhz > max)) max = mhz;
            }
            return max;
        }

        private FanConfig FindFan(FanId id)
        {
            for (var i = 0; i < _fans.Count; i++)
                if (_fans[i].Id == id) return _fans[i];
            return null;
        }

        /// <summary>Rebuilds fan hover text and applies THERMALS names to the fan rows.</summary>
        public void RefreshFanNames()
        {
            var summary = new StringBuilder("FAN GROUPS");
            for (var i = 0; i < _fans.Count; i++)
            {
                var fan = _fans[i];
                var label = string.IsNullOrWhiteSpace(fan.CustomName) ? "(not renamed)" : fan.CustomName.Trim();
                summary.AppendLine().Append(fan.Name).Append(": ").Append(label);
            }
            FanGroupToolTip = summary.ToString();

            for (var i = 0; i < Rows.Count; i++)
            {
                var row = Rows[i];
                ApplyName(row);
                if (!row.Key.StartsWith("fan.", StringComparison.OrdinalIgnoreCase)) continue;

                var detail = RowToolTips.TryGetValue(row.Key, out var text)
                    ? text
                    : $"{row.Label}\n{row.Source}";

                var id = FanIdFromKey(row.Key);
                var fan = FindFan(id);
                row.SetHoverText(string.IsNullOrWhiteSpace(row.CustomName)
                    ? $"{fan?.Name ?? id.ToString()} (custom name: not set)\n{detail}"
                    : $"CUSTOM NAME: {row.DisplayName}\nHARDWARE: {fan?.Name ?? id.ToString()}\n{detail}");
            }
        }

        /// <summary>Applies a legacy persisted label, or the live THERMALS group name for fan rows.</summary>
        private void ApplyName(SensorRow row)
        {
            if (row.IsRenameable)
            {
                row.SetCustomName(_sensorNames.TryGetValue(row.Key, out var saved) ? saved : string.Empty);
                return;
            }

            if (row.Key.StartsWith("fan.", StringComparison.OrdinalIgnoreCase) &&
                !row.Key.StartsWith("fan.pump.", StringComparison.OrdinalIgnoreCase))
            {
                var fan = FindFan(FanIdFromKey(row.Key));
                row.SetCustomName(fan?.CustomName);
                return;
            }

            // Derived counters and memory values are immutable. Hover text is assigned once in
            // EnsureRow() and refreshed for fan rows by RefreshFanNames().
            row.SetCustomName(string.Empty);
        }

        private static FanId FanIdFromKey(string key)
        {
            if (key.IndexOf(".cpu.", StringComparison.OrdinalIgnoreCase) >= 0) return FanId.Cpu;
            if (key.IndexOf(".top.", StringComparison.OrdinalIgnoreCase) >= 0) return FanId.Top;
            return FanId.Front;
        }

        public void WriteReport()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("================================================================");
                sb.AppendLine($" {AppInfo.Name} v{AppInfo.FullVersion} - SENSOR REPORT");
                sb.AppendLine($" Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($" Hardware  : {AppInfo.HardwareId}");
                sb.AppendLine($" Author    : {AppInfo.Author}");
                sb.AppendLine("================================================================");
                sb.AppendLine();
                sb.AppendLine($"{"Sensor",-38} {"Current",14} {"Min",14} {"Max",14} {"Average",14}");
                sb.AppendLine(new string('-', 96));
                foreach (var row in Rows)
                {
                    var name = string.IsNullOrWhiteSpace(row.DefaultNameSuffix)
                        ? row.DisplayName
                        : $"{row.DisplayName}{row.DefaultNameSuffix}";
                    sb.AppendLine($"{name,-38} {row.CurrentText,14} {row.MinText,14} {row.MaxText,14} {row.AverageText,14}");
                }
                sb.AppendLine();
                sb.AppendLine("--- SMBIOS MEMORY ---");
                sb.AppendLine(MemorySummaryText);
                foreach (var module in _hw.GetMemoryModules())
                    sb.AppendLine($"{module.Locator,-10} {module.CapacityGb,6:0.0} GB  {module.SpeedText,9}  {module.VoltageText,7}  {module.PartNumber}");
                sb.AppendLine();
                sb.AppendLine($"BIOS: {_hw.GetBiosVersion()}   WMI: {_hw.InstanceName}   Last refresh: {LastRefresh:HH:mm:ss}");

                var path = Path.Combine(_reportDirectory, $"sensor_report_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                File.WriteAllText(path, sb.ToString());
                _log.User($"Sensor report written: {path}");
            }
            catch (Exception ex)
            {
                _log.User($"Sensor report failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            Frozen = true;
            _storage?.Dispose();
        }
    }
}
