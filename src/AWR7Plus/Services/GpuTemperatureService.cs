using System;
using System.Runtime.InteropServices;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Real GPU core temperature, 100% driverless and user-mode only. The vendor's own graphics
    /// driver DLLs are loaded dynamically with NativeLibrary.TryLoad, in this order:
    /// - NVIDIA NVML (nvml.dll): scalar-only API (uint/IntPtr, zero structs) - immune to the
    ///   struct-version mismatches that make NVAPI thermal queries fail on newer drivers.
    /// - NVIDIA NVAPI (nvapi64.dll) fallback: NvAPI_Initialize / EnumPhysicalGPUs /
    ///   GetThermalSettings with NV_GPU_THERMAL_SETTINGS V2 (V1 fallback) and the
    ///   NVAPI_THERMAL_TARGET_ALL (15) selector before the legacy 0.
    /// - AMD ADL (atiadlxx.dll) fallback: ADL2 OverdriveN / Overdrive5, millidegrees to °C.
    /// Every failure path is silent: the reader returns double.NaN and the UI shows "--".
    /// No Ring0/kernel driver, no NuGet package, no HVCI or anti-cheat conflict.
    /// </summary>
    public sealed class GpuTemperatureService : IGpuTemperatureService
    {
        // NVAPI interface ids returned by nvapi_QueryInterface.
        private const uint NvApiInitializeId = 0x0150E828;
        private const uint NvApiEnumPhysicalGpusId = 0xE5AC921F;
        private const uint NvApiGpuGetThermalSettingsId = 0xE3640A56;
        private const uint NvApiGpuGetFullNameId = 0xCEEE8E9F;
        private const uint NvApiUnloadId = 0xD22BDD6E;

        // NV_GPU_THERMAL_SETTINGS versions: MAKE_NVAPI_VERSION = (major << 16) | sizeof = 68.
        // NVAPI_THERMAL_TARGET_ALL (15) makes newer drivers fill every sensor slot; some old
        // drivers only accept the legacy selector 0, so 0 stays as the second attempt.
        private const int NvThermalTargetAll = 15;
        private const int NvThermalTargetLegacy = 0;
        private const int NvGpuThermalTargetCore = 1;   // NV_MONITOR_GPU: GPU core sensor
        private const int MinPlausibleC = -10;
        private const int MaxPlausibleC = 130;

        private readonly ILogService _log;
        private readonly object _gate = new object();
        private IntPtr _nvmlLibrary;
        private IntPtr _nvLibrary;
        private IntPtr _adlLibrary;
        private IntPtr _adlContext;
        private bool _probed;
        private bool _available;
        private string _description = "GPU core temperature source unavailable";

        public bool IsAvailable
        {
            get { lock (_gate) { EnsureProbed(); return _available; } }
        }

        public string AdapterDescription
        {
            get { lock (_gate) { EnsureProbed(); return _description; } }
        }

        public GpuTemperatureService(ILogService log = null)
        {
            _log = log;
        }

        public double ReadCoreTemperatureC()
        {
            lock (_gate)
            {
                EnsureProbed();
                if (!_available) return double.NaN;
                if (_nvmlLibrary != IntPtr.Zero) return ReadNvmlCore();
                if (_nvLibrary != IntPtr.Zero) return ReadNvapiCore();
                return ReadAmdCore();
            }
        }

        // ---------------------------------------------------------------------------------
        // One-time silent probe: NVML, then NVAPI, then ADL. Never throws. Exactly one
        // diagnostic line is logged (Info on success, Warn with the reason when unavailable).
        // ---------------------------------------------------------------------------------

        private void EnsureProbed()
        {
            if (_probed) return;
            _probed = true;

            var detail = string.Empty;
            try
            {
                if (TryProbeNvml()) { LogProbe(true); return; }
                detail = "NVML: " + _nvmlProbeDetail;
            }
            catch (Exception ex)
            {
                detail = $"NVML failed ({ex.GetType().Name})";
            }

            try
            {
                if (TryProbeNvidia()) { LogProbe(true); return; }
                detail = string.IsNullOrEmpty(detail) ? "NVAPI: " + _nvapiProbeDetail : detail + "; NVAPI: " + _nvapiProbeDetail;
            }
            catch (Exception ex)
            {
                detail = string.IsNullOrEmpty(detail) ? $"NVAPI failed ({ex.GetType().Name})" : detail + $"; NVAPI failed ({ex.GetType().Name})";
            }

            try
            {
                if (TryProbeAmd()) { LogProbe(true); return; }
                detail = string.IsNullOrEmpty(detail) ? "ADL: " + _adlProbeDetail : detail + "; ADL: " + _adlProbeDetail;
            }
            catch (Exception ex)
            {
                detail = string.IsNullOrEmpty(detail) ? $"ADL failed ({ex.GetType().Name})" : detail + $"; ADL failed ({ex.GetType().Name})";
            }

            _available = false;
            _description = detail;
            LogProbe(false);
        }

        private void LogProbe(bool available)
        {
            if (available)
                _log?.Info($"GPU core temperature backend ready: {_description}.");
            else
                _log?.Warn($"GPU core temperature unavailable ({_description}); GPU Core readings stay '--'.");
        }

        // ---------------------------------------------------------------------------------
        // NVIDIA NVML (nvml.dll) - primary. Scalar-only API: uint and IntPtr, no structs.
        // ---------------------------------------------------------------------------------

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlInitDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlShutdownDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetCountDelegate(out uint deviceCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, uint sensorType, out uint temperatureC);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetNameDelegate(IntPtr device, [Out] byte[] name, uint length);

        private NvmlInitDelegate _nvmlInit;
        private NvmlShutdownDelegate _nvmlShutdown;
        private NvmlDeviceGetCountDelegate _nvmlGetCount;
        private NvmlDeviceGetHandleByIndexDelegate _nvmlGetHandle;
        private NvmlDeviceGetTemperatureDelegate _nvmlGetTemperature;
        private NvmlDeviceGetNameDelegate _nvmlGetName;
        private uint _nvmlDeviceCount;
        private string _nvmlProbeDetail = "not probed";

        private static bool TryLoadNvml(out IntPtr library)
        {
            // GeForce drivers install nvml.dll into System32 and/or the NVSMI folder; try the
            // plain name (default search paths) first, then the documented NVSMI location.
            if (NativeLibrary.TryLoad("nvml.dll", out library)) return true;
            return NativeLibrary.TryLoad(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) +
                @"\NVIDIA Corporation\NVSMI\nvml.dll", out library);
        }

        private bool TryProbeNvml()
        {
            if (!TryLoadNvml(out _nvmlLibrary))
            {
                _nvmlProbeDetail = "nvml.dll not found";
                return false;
            }

            // nvmlInit_v2 first; very old drivers export only nvmlInit.
            if (!BindExport("nvmlInit_v2", out _nvmlInit) &&
                !BindExport("nvmlInit", out _nvmlInit))
            {
                _nvmlProbeDetail = "nvmlInit export missing";
                return false;
            }
            BindExport("nvmlShutdown", out _nvmlShutdown);
            if (_nvmlInit() != 0)
            {
                _nvmlProbeDetail = "nvmlInit failed";
                return false;
            }

            var countBound = BindExport("nvmlDeviceGetCount_v2", out _nvmlGetCount) ||
                              BindExport("nvmlDeviceGetCount", out _nvmlGetCount);
            var handleBound = BindExport("nvmlDeviceGetHandleByIndex_v2", out _nvmlGetHandle) ||
                              BindExport("nvmlDeviceGetHandleByIndex", out _nvmlGetHandle);
            var temperatureBound = BindExport("nvmlDeviceGetTemperature", out _nvmlGetTemperature);
            if (!countBound || !handleBound || !temperatureBound)
            {
                _nvmlProbeDetail = "required NVML export missing";
                return false;
            }
            BindExport("nvmlDeviceGetName", out _nvmlGetName);

            if (_nvmlGetCount(out _nvmlDeviceCount) != 0 || _nvmlDeviceCount == 0)
            {
                _nvmlProbeDetail = "no NVML devices";
                return false;
            }

            for (uint i = 0; i < _nvmlDeviceCount; i++)
            {
                if (double.IsNaN(ReadNvmlDevice(i))) continue;
                _available = true;
                _description = $"NVIDIA ({ResolveNvmlName(i)}) via NVML";
                return true;
            }
            _nvmlProbeDetail = "NVML reported no valid GPU temperature";
            return false;
        }

        /// <summary>Binds one NVML export to its exact delegate type; never throws.</summary>
        private bool BindExport<TDelegate>(string export, out TDelegate field)
            where TDelegate : Delegate
        {
            field = null;
            try
            {
                if (!NativeLibrary.TryGetExport(_nvmlLibrary, export, out var pointer) ||
                    pointer == IntPtr.Zero) return false;
                field = Marshal.GetDelegateForFunctionPointer<TDelegate>(pointer);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private string ResolveNvmlName(uint index)
        {
            if (_nvmlGetHandle == null || _nvmlGetName == null || index >= _nvmlDeviceCount)
                return "GeForce";
            try
            {
                if (_nvmlGetHandle(index, out var device) != 0) return "GeForce";
                var name = new byte[64];
                if (_nvmlGetName(device, name, (uint)name.Length) == 0)
                {
                    var text = System.Text.Encoding.ASCII.GetString(name).TrimEnd('\0');
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
            catch { /* cosmetic only */ }
            return "GeForce";
        }

        private double ReadNvmlCore()
        {
            var best = double.NaN;
            for (uint i = 0; i < _nvmlDeviceCount; i++)
            {
                var value = ReadNvmlDevice(i);
                if (double.IsNaN(value)) continue;
                if (double.IsNaN(best) || value > best) best = value;
            }
            return best;
        }

        private double ReadNvmlDevice(uint index)
        {
            try
            {
                if (_nvmlGetHandle == null || _nvmlGetTemperature == null) return double.NaN;
                if (_nvmlGetHandle(index, out var device) != 0) return double.NaN;

                // NVML_TEMPERATURE_GPU = 0: the GPU core sensor, exactly what we want.
                if (_nvmlGetTemperature(device, 0, out var temperatureC) != 0) return double.NaN;
                var value = (double)temperatureC;
                return IsPlausible(value) ? value : double.NaN;
            }
            catch
            {
                return double.NaN;
            }
        }

        // ---------------------------------------------------------------------------------
        // NVIDIA NVAPI (nvapi64.dll) - fallback when NVML is absent.
        // ---------------------------------------------------------------------------------

        // nvapi_QueryInterface's real return type is void* (a 64-bit function pointer). Declaring
        // it as int truncated the pointer to 32 bits and made the process jump to a garbage
        // address on x64 -> AccessViolation 0xC0000005 at startup. It must be IntPtr.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr NvApiQueryInterfaceDelegate(uint interfaceId);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvApiInitializeDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvApiEnumPhysicalGpusDelegate([Out] IntPtr[] handles, out uint count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvApiGpuGetThermalSettingsDelegate(IntPtr handle, int sensorIndex,
            ref NvGpuThermalSettings settings);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvApiGpuGetFullNameDelegate(IntPtr handle, [Out] byte[] name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvApiUnloadDelegate();

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct NvGpuThermalSensor
        {
            public int Controller;
            public int Target;
            public int CurrentTemp;
            public int DefaultMaxTemp;
            public int DefaultMinTemp;
        }

        // Exact C layout: 4 (version) + 4 (count) + 3 * 20 (sensors) = 68 bytes.
        // MAKE_NVAPI_VERSION = (major << 16) | sizeof, so Version = (2 << 16) | 68.
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct NvGpuThermalSettings
        {
            public uint Version;
            public uint Count;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
            public NvGpuThermalSensor[] Sensor;
        }

        private NvApiQueryInterfaceDelegate _nvQueryInterface;
        private NvApiEnumPhysicalGpusDelegate _nvEnumGpus;
        private NvApiGpuGetThermalSettingsDelegate _nvGetThermal;
        private NvApiGpuGetFullNameDelegate _nvGetFullName;
        private IntPtr[] _nvHandles;
        private uint _nvHandleCount;
        private int _nvThermalTarget = -1;      // resolved on the first successful query
        private uint _nvThermalVersion;         // (major << 16) | 68, cached with the target
        // Single reusable query buffer: the sensor array is allocated once and re-filled by
        // every read (reads run under _gate, so there is no concurrent access); the
        // steady-state NVAPI path allocates nothing.
        private NvGpuThermalSettings _nvSettings;
        private string _nvapiProbeDetail = "not probed";

        private bool TryProbeNvidia()
        {
            if (!NativeLibrary.TryLoad("nvapi64.dll", out _nvLibrary))
            {
                _nvapiProbeDetail = "nvapi64.dll not found";
                return false;
            }

            var query = NativeLibrary.GetExport(_nvLibrary, "nvapi_QueryInterface");
            _nvQueryInterface = Marshal.GetDelegateForFunctionPointer<NvApiQueryInterfaceDelegate>(query);

            // nvapi_QueryInterface returns a function pointer per id; NvAPI_Initialize must be
            // resolved and invoked before any other interface is used.
            var initializePointer = _nvQueryInterface(NvApiInitializeId);
            if (initializePointer == IntPtr.Zero)
            {
                _nvapiProbeDetail = "NvAPI_Initialize interface unavailable";
                return false;
            }
            var initialize = Marshal.GetDelegateForFunctionPointer<NvApiInitializeDelegate>(initializePointer);
            if (initialize() != 0)
            {
                _nvapiProbeDetail = "NvAPI_Initialize failed";
                return false;
            }

            BindNvApi(ref _nvEnumGpus, NvApiEnumPhysicalGpusId);
            BindNvApi(ref _nvGetThermal, NvApiGpuGetThermalSettingsId);
            BindNvApi(ref _nvGetFullName, NvApiGpuGetFullNameId);

            // NVAPI_MAX_PHYSICAL_GPUS = 64: the buffer must be full-size, never smaller.
            var handles = new IntPtr[64];
            if (_nvEnumGpus == null || _nvEnumGpus(handles, out _nvHandleCount) != 0 || _nvHandleCount == 0)
            {
                _nvapiProbeDetail = "no physical GPUs enumerated";
                return false;
            }
            _nvHandles = handles;

            // A valid core reading must exist before the service is declared available.
            for (uint i = 0; i < _nvHandleCount; i++)
            {
                if (double.IsNaN(ReadNvapiDevice(i))) continue;
                _available = true;
                _description = $"NVIDIA ({ResolveNvidiaName(i)}) via NVAPI";
                return true;
            }
            _nvapiProbeDetail = "NVAPI thermal settings rejected for every GPU";
            return false;
        }

        private void BindNvApi<TDelegate>(ref TDelegate field, uint interfaceId) where TDelegate : Delegate
        {
            var pointer = _nvQueryInterface(interfaceId);
            if (pointer == IntPtr.Zero)
            {
                field = null;
                return;
            }
            field = Marshal.GetDelegateForFunctionPointer<TDelegate>(pointer);
        }

        private string ResolveNvidiaName(uint index)
        {
            if (_nvGetFullName == null || _nvHandles == null || index >= _nvHandleCount) return "GeForce";
            try
            {
                var name = new byte[64];
                if (_nvGetFullName(_nvHandles[index], name) == 0)
                {
                    var text = System.Text.Encoding.ASCII.GetString(name).TrimEnd('\0');
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
            catch { /* name is cosmetic; the reading still works */ }
            return "GeForce";
        }

        private double ReadNvapiCore()
        {
            var best = double.NaN;
            for (uint i = 0; i < _nvHandleCount; i++)
            {
                try
                {
                    var value = ReadNvapiDevice(i);
                    if (double.IsNaN(value)) continue;
                    if (double.IsNaN(best) || value > best) best = value;
                }
                catch
                {
                    // One uncooperative GPU handle must never poison the whole reader.
                }
            }
            return best;
        }

        private double ReadNvapiDevice(uint index)
        {
            if (_nvGetThermal == null || _nvHandles == null || index >= _nvHandleCount) return double.NaN;
            if (!TryReadThermalSettings(_nvHandles[index], out var settings)) return double.NaN;

            var best = double.NaN;
            var count = (int)Math.Min(settings.Count, 3u);
            for (var i = 0; i < count; i++)
            {
                var sensor = settings.Sensor[i];
                if (sensor.CurrentTemp < MinPlausibleC || sensor.CurrentTemp > MaxPlausibleC) continue;
                if (sensor.Target == NvGpuThermalTargetCore) return sensor.CurrentTemp;
                if (double.IsNaN(best) || sensor.CurrentTemp > best) best = sensor.CurrentTemp;
            }
            return best;
        }

        private bool TryReadThermalSettings(IntPtr handle, out NvGpuThermalSettings settings)
        {
            var size = (uint)Marshal.SizeOf<NvGpuThermalSettings>();   // 68 on x64

            if (_nvSettings.Sensor == null)
                _nvSettings.Sensor = new NvGpuThermalSensor[3];

            // Steady state: reuse the (target, version) combination the driver accepted once.
            // The out copy shares the preallocated sensor array, so the marshaled frame lands
            // in the same buffer every call - no per-read allocation.
            if (_nvThermalVersion != 0)
            {
                _nvSettings.Version = (_nvThermalVersion & 0xFFFF0000u) | (size & 0xFFFFu);
                settings = _nvSettings;
                if (_nvGetThermal(handle, _nvThermalTarget, ref settings) == 0) return true;
                _nvThermalVersion = 0;   // the driver stopped accepting it: resolve again
            }

            // Probe path (first call only): NVAPI_THERMAL_TARGET_ALL (15) before the legacy 0,
            // V2 before V1. Allocation-free hot path afterwards.
            Span<int> targets = stackalloc int[2] { NvThermalTargetAll, NvThermalTargetLegacy };
            Span<uint> versions = stackalloc uint[2] { (2u << 16) | size, (1u << 16) | size };
            for (var v = 0; v < versions.Length; v++)
            {
                for (var t = 0; t < targets.Length; t++)
                {
                    _nvSettings.Version = (versions[v] & 0xFFFF0000u) | (size & 0xFFFFu);
                    settings = _nvSettings;
                    if (_nvGetThermal(handle, targets[t], ref settings) != 0) continue;
                    _nvThermalTarget = targets[t];
                    _nvThermalVersion = versions[v];
                    return true;
                }
            }

            settings = default;
            return false;
        }

        // ---------------------------------------------------------------------------------
        // AMD Display Library (atiadlxx.dll) - last fallback.
        // ---------------------------------------------------------------------------------

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr AdlMemoryAllocDelegate(int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void AdlMemoryFreeDelegate(IntPtr buffer);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2MainControlCreateDelegate(AdlMemoryAllocDelegate alloc,
            AdlMemoryFreeDelegate free, int enumConnectedAdapters, out IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2AdapterNumberOfAdaptersGetDelegate(IntPtr context, out int count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2OverdriveNTemperatureGetDelegate(IntPtr context, int adapterIndex,
            out AdlTemperature temperature);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2Overdrive5TemperatureGetDelegate(IntPtr context, int adapterIndex,
            int thermalController, out AdlTemperature temperature);

        // Explicit Cdecl delegate for the shutdown call: Action<IntPtr> + DynamicInvoke paid a
        // reflection invocation (and a wrong-calling-convention risk) on every dispose.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Adl2MainControlDestroyDelegate(IntPtr context);

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlTemperature
        {
            public int Size;
            /// <summary>Reported in millidegrees Celsius by both Overdrive5 and OverdriveN.</summary>
            public int Temperature;
        }

        private Adl2MainControlCreateDelegate _adlCreate;
        private Adl2AdapterNumberOfAdaptersGetDelegate _adlNumberOfAdapters;
        private Adl2OverdriveNTemperatureGetDelegate _adlOverdriveN;
        private Adl2Overdrive5TemperatureGetDelegate _adlOverdrive5;
        private AdlMemoryAllocDelegate _adlAlloc;
        private AdlMemoryFreeDelegate _adlFree;
        // ADL2 requires the process to keep the allocation callbacks alive.
        private readonly AdlMemoryAllocDelegate _adlAllocKeepAlive = size => Marshal.AllocHGlobal(size);
        private readonly AdlMemoryFreeDelegate _adlFreeKeepAlive = buffer => Marshal.FreeHGlobal(buffer);
        private string _adlProbeDetail = "not probed";

        private bool TryProbeAmd()
        {
            if (!NativeLibrary.TryLoad("atiadlxx.dll", out _adlLibrary))
            {
                _adlProbeDetail = "atiadlxx.dll not found";
                return false;
            }

            _adlAlloc = _adlAllocKeepAlive;
            _adlFree = _adlFreeKeepAlive;
            _adlCreate = Marshal.GetDelegateForFunctionPointer<Adl2MainControlCreateDelegate>(
                NativeLibrary.GetExport(_adlLibrary, "ADL2_Main_Control_Create"));
            // The context handle is allocated by ADL2 itself and released with ADL2_Main_Control_Destroy.
            if (_adlCreate(_adlAlloc, _adlFree, 1, out _adlContext) != 0 || _adlContext == IntPtr.Zero)
            {
                _adlProbeDetail = "ADL2_Main_Control_Create failed";
                return false;
            }

            _adlNumberOfAdapters = Marshal.GetDelegateForFunctionPointer<Adl2AdapterNumberOfAdaptersGetDelegate>(
                NativeLibrary.GetExport(_adlLibrary, "ADL2_Adapter_NumberOfAdapters_Get"));
            if (_adlNumberOfAdapters(_adlContext, out var count) != 0 || count <= 0)
            {
                _adlProbeDetail = "no ADL adapters";
                return false;
            }

            try
            {
                _adlOverdriveN = Marshal.GetDelegateForFunctionPointer<Adl2OverdriveNTemperatureGetDelegate>(
                    NativeLibrary.GetExport(_adlLibrary, "ADL2_OverdriveN_Temperature_Get"));
            }
            catch { _adlOverdriveN = null; }
            try
            {
                _adlOverdrive5 = Marshal.GetDelegateForFunctionPointer<Adl2Overdrive5TemperatureGetDelegate>(
                    NativeLibrary.GetExport(_adlLibrary, "ADL2_Overdrive5_Temperature_Get"));
            }
            catch { _adlOverdrive5 = null; }

            for (var i = 0; i < count; i++)
            {
                if (double.IsNaN(ReadAmdCore(i))) continue;
                _available = true;
                _description = $"AMD GPU (adapter {i}) via ADL2 Overdrive";
                return true;
            }
            _adlProbeDetail = "ADL reported no valid GPU temperature";
            return false;
        }

        private double ReadAmdCore()
        {
            if (_adlNumberOfAdapters == null || _adlContext == IntPtr.Zero) return double.NaN;
            try
            {
                if (_adlNumberOfAdapters(_adlContext, out var count) != 0 || count <= 0)
                    return double.NaN;
                var total = Math.Min(count, 16);
                for (var i = 0; i < total; i++)
                {
                    var value = ReadAmdCore(i);
                    if (!double.IsNaN(value)) return value;
                }
            }
            catch
            {
                // Adapter enumeration can fail mid-call on hybrid laptops; fail silent as NaN.
            }
            return double.NaN;
        }

        private double ReadAmdCore(int adapterIndex)
        {
            var temperature = new AdlTemperature { Size = 8 };

            try
            {
                if (_adlOverdriveN != null && _adlOverdriveN(_adlContext, adapterIndex, out temperature) == 0)
                {
                    var value = temperature.Temperature / 1000.0;
                    if (IsPlausible(value)) return value;
                }

                if (_adlOverdrive5 != null &&
                    _adlOverdrive5(_adlContext, adapterIndex, 0, out temperature) == 0)
                {
                    var value = temperature.Temperature / 1000.0;
                    if (IsPlausible(value)) return value;
                }
            }
            catch
            {
                // One dead adapter index must never poison the whole reader.
            }
            return double.NaN;
        }

        private static bool IsPlausible(double value)
            => !double.IsNaN(value) && !double.IsInfinity(value) &&
               value >= MinPlausibleC && value <= MaxPlausibleC;

        public void Dispose()
        {
            lock (_gate)
            {
                // Unload in reverse order: ADL context/lib, then NVAPI, then NVML shutdown.
                if (_adlLibrary != IntPtr.Zero)
                {
                    try
                    {
                        // The context handle belongs to ADL: only ADL2_Main_Control_Destroy frees it.
                        if (_adlContext != IntPtr.Zero &&
                            NativeLibrary.TryGetExport(_adlLibrary, "ADL2_Main_Control_Destroy", out var destroyPointer))
                        {
                            var destroy = Marshal.GetDelegateForFunctionPointer<Adl2MainControlDestroyDelegate>(
                                destroyPointer);
                            destroy(_adlContext);
                        }
                    }
                    catch { /* best-effort cleanup during shutdown */ }
                    _adlContext = IntPtr.Zero;
                    NativeLibrary.Free(_adlLibrary);
                    _adlLibrary = IntPtr.Zero;
                }

                if (_nvLibrary != IntPtr.Zero)
                {
                    try
                    {
                        if (_nvQueryInterface != null)
                        {
                            var unloadPointer = _nvQueryInterface(NvApiUnloadId);
                            if (unloadPointer != IntPtr.Zero)
                                Marshal.GetDelegateForFunctionPointer<NvApiUnloadDelegate>(unloadPointer)();
                        }
                    }
                    catch { /* best-effort cleanup during shutdown */ }
                    NativeLibrary.Free(_nvLibrary);
                    _nvLibrary = IntPtr.Zero;
                }

                if (_nvmlLibrary != IntPtr.Zero)
                {
                    try { _nvmlShutdown?.Invoke(); }
                    catch { /* best-effort cleanup during shutdown */ }
                    NativeLibrary.Free(_nvmlLibrary);
                    _nvmlLibrary = IntPtr.Zero;
                }

                _available = false;
                _probed = false;

                // The ADL2 context was created with _adlAlloc/_adlFree, which are instance
                // fields on this object. Keep this instance (and therefore the delegates) alive
                // until after the destroy call above, so the native side can never invoke a
                // garbage-collected callback trampoline.
                GC.KeepAlive(this);
            }
        }
    }
}
