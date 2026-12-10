using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace AWR7Plus.Services
{
    /// <summary>
    /// The optional PawnIO-backed <see cref="IMsrTransport"/>. Loads the official PawnIOLib.dll
    /// and signed IntelMSR.bin dynamically and exposes raw MSR reads/writes. Every operation
    /// degrades to false when the driver, library or module is absent, so AWR7+ remains a
    /// 100% driverless utility on machines without PawnIO installed.
    ///
    /// This class is the only place that knows about PawnIO: <see cref="PawnIoOcService"/>
    /// (OC Mailbox, power limits, turbo ratios, telemetry math) talks exclusively through
    /// <see cref="IMsrTransport"/>.
    ///
    /// Which optional registers the loaded module allows (SPEED EPP 0x774, BD PROCHOT 0x1FC,
    /// RING LIMIT REASONS 0x6B1) is
    /// decided at runtime by a one-time read probe after the module loads, not hardcoded: the
    /// official signed IntelMSR.bin denies the first two, while a module with a wider allow-list
    /// simply enables the matching TUNING controls.
    /// </summary>
    public sealed class PawnIoMsrTransport : IMsrTransport
    {
        private readonly ILogService _log;
        private readonly object _gate = new object();
        private IntPtr _library;
        private IntPtr _handle;
        private PawnIoOpenDelegate _pawnioOpen;
        private PawnIoLoadDelegate _pawnioLoad;
        private PawnIoExecuteDelegate _pawnioExecute;
        private PawnIoCloseDelegate _pawnioClose;
        // Reused per call so the hot telemetry path never allocates.
        private readonly ulong[] _inBuffer = new ulong[2];
        private readonly ulong[] _outBuffer = new ulong[1];

        private const double ErrorRepeatWindowSeconds = 30.0;
        // Rejected registers repeat on every poll: log the first failure, drop identical repeats.
        private readonly RepeatedErrorThrottle _errorThrottle = new RepeatedErrorThrottle(ErrorRepeatWindowSeconds);
        private const int OperationRead = 0;
        private const int OperationWrite = 1;

        private bool _probed;
        private bool _isDriverInstalled;
        private bool _isDriverPresent;
        private bool _moduleLoaded;
        private bool _ready;
        private string _statusMessage = "Not initialized.";

        // Module capabilities, filled in once by ProbeModuleCapabilities() right after the module
        // loaded. The official signed IntelMSR.bin rejects both registers with
        // STATUS_ACCESS_DENIED, so they stay false there; a module whose allow-list includes
        // them turns the matching TUNING controls on without any code change.
        private bool _supportsSpeedShiftEpp;
        private bool _supportsBdProchot;
        private bool _supportsRingPerfLimitReasons;

        public PawnIoMsrTransport(ILogService log = null)
        {
            _log = log;
        }

        /// <summary>
        /// Test double for the native pawnio_execute export: (ioctl name, register, write value)
        /// to (HRESULT, data available, data word). Never used in production.
        /// </summary>
        internal delegate (int HResult, bool HasData, ulong Data) NativeStub(string operation, uint register, ulong value);

        /// <summary>
        /// Test seam: a transport that behaves as if PawnIO and a module were already loaded, with
        /// <paramref name="execute"/> standing in for the native pawnio_execute export. The module
        /// capability probe and the failure logging run exactly as in production, so both an
        /// allow-list module (reads denied) and a permissive one can be simulated without a driver.
        /// </summary>
        internal PawnIoMsrTransport(NativeStub execute, ILogService log)
        {
            _log = log;
            _probed = true;
            _isDriverInstalled = true;
            _moduleLoaded = true;
            _ready = true;
            _statusMessage = "Test module (no driver).";
            _handle = new IntPtr(1);
            _pawnioExecute = (IntPtr handle, string operation, ulong[] inBuf, UIntPtr inSize,
                                  ulong[] outBuf, UIntPtr outSize, out UIntPtr returnSize) =>
            {
                var (hresult, hasData, data) = execute(operation, (uint)inBuf[0], inSize.ToUInt32() > 1 ? inBuf[1] : 0UL);
                // A read answers one 8-byte data word when the module has one; a write answers nothing.
                returnSize = (UIntPtr)(ulong)(hresult == 0 && hasData && outSize.ToUInt64() > 0 ? 8UL : 0UL);
                if (returnSize != UIntPtr.Zero && outBuf != null && outBuf.Length > 0) outBuf[0] = data;
                return hresult;
            };
            ProbeModuleCapabilities();
        }

        // ---- Status ----------------------------------------------------------------------

        public string BackendName => "PawnIO (IntelMSR)";

        /// <summary>
        /// True when the loaded module allowed a read of MSR_IA32_HWP_REQUEST (0x774) in the
        /// one-time capability probe. The official signed IntelMSR.bin rejects it with
        /// STATUS_ACCESS_DENIED, so this is false there; a module whose allow-list includes the
        /// register enables the Speed Shift EPP control automatically.
        /// </summary>
        public bool SupportsSpeedShiftEpp
        {
            get
            {
                lock (_gate)
                {
                    EnsureLoaded();
                    return _supportsSpeedShiftEpp;
                }
            }
        }

        /// <summary>
        /// True when the loaded module allowed a read of MSR_POWER_CTL (0x1FC) in the one-time
        /// capability probe; see <see cref="SupportsSpeedShiftEpp"/>.
        /// </summary>
        public bool SupportsBdProchot
        {
            get
            {
                lock (_gate)
                {
                    EnsureLoaded();
                    return _supportsBdProchot;
                }
            }
        }

        /// <summary>
        /// True when the loaded module allowed a read of MSR_RING_PERF_LIMIT_REASONS (0x6B1) in
        /// the one-time capability probe; see <see cref="SupportsSpeedShiftEpp"/>. The probe is a
        /// read, so a module without the register never produces a repeated failure warning from
        /// the telemetry pass.
        /// </summary>
        public bool SupportsRingPerfLimitReasons
        {
            get
            {
                lock (_gate)
                {
                    EnsureLoaded();
                    return _supportsRingPerfLimitReasons;
                }
            }
        }

        public bool IsDriverInstalled
        {
            get { lock (_gate) { EnsureLoaded(); return _isDriverInstalled; } }
        }

        /// <summary>
        /// True when the backend's kernel driver (PawnIO.sys) is present and loadable, without
        /// probing or loading any modules. Checks for PawnIOLib.dll and IntelMSR.bin on candidate paths.
        /// DLL candidates: Program Files/PawnIO/, AppBase/, AppData/AWR7Plus/modules/. Module candidates:
        /// Program Files/PawnIO/modules/, AppBase/modules/, AppBase/ (IntelMSR.bin can be in AppBase).
        /// </summary>
        public bool IsDriverPresent
        {
            get { lock (_gate) { return CheckDriverPresence(); } }
        }

        private bool CheckDriverPresence()
        {
            // DLL candidates (must find at least one)
            var dllCandidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll"),
                Path.Combine(AppContext.BaseDirectory, "PawnIOLib.dll")
            };

            // Module candidates (must find at least one)
            var moduleCandidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "modules", "IntelMSR.bin"),
                Path.Combine(AppContext.BaseDirectory, "modules", "IntelMSR.bin"),
                Path.Combine(AppContext.BaseDirectory, "IntelMSR.bin")
            };

            var dllFound = false;
            foreach (var path in dllCandidates)
            {
                if (File.Exists(path))
                {
                    dllFound = true;
                    break;
                }
            }

            var moduleFound = false;
            foreach (var path in moduleCandidates)
            {
                if (File.Exists(path))
                {
                    moduleFound = true;
                    break;
                }
            }

            return dllFound && moduleFound;
        }

        /// <summary>Closes native handles, unloads the library, and resets state. Safe to call multiple times.</summary>
        public void Unload()
        {
            lock (_gate)
            {
                CloseNativeLocked();
                _ready = false;
                _moduleLoaded = false;
                _isDriverInstalled = false;
                _probed = false;
                _statusMessage = "Unloaded.";
            }
        }

        public bool IsModuleLoaded
        {
            get { lock (_gate) { EnsureLoaded(); return _moduleLoaded; } }
        }

        public bool IsReady
        {
            get { lock (_gate) { EnsureLoaded(); return _ready; } }
        }

        public string StatusMessage
        {
            get { lock (_gate) { EnsureLoaded(); return _statusMessage; } }
        }

        // ---- Raw MSR access (zero-allocation telemetry hot path) ---------------------------

        public bool TryReadMsr(uint register, out ulong value)
        {
            value = 0;
            lock (_gate)
            {
                EnsureLoaded();
                if (!_ready) return false;
                if (_pawnioExecute == null) return false;

                var outcome = ExecuteRead(register, out value, out var status);
                if (outcome == ReadOk) return true;

                // The module answered but produced no data word: treat like a rejected read.
                LogExecuteFailure(OperationRead, register, status, noData: outcome == ReadNoData);
                return false;
            }
        }

        public bool TryWriteMsr(uint register, ulong value)
        {
            lock (_gate)
            {
                EnsureLoaded();
                if (!_ready) return false;
                if (_pawnioExecute == null) return false;

                _inBuffer[0] = register;
                _inBuffer[1] = value;
                var hresult = _pawnioExecute(_handle, "ioctl_write_msr", _inBuffer, (UIntPtr)2, _outBuffer, (UIntPtr)0, out _);
                if (hresult != 0)
                {
                    LogExecuteFailure(OperationWrite, register, hresult, noData: false);
                    return false;
                }
                return true;
            }
        }

        // ---- Raw request + failure diagnostics ---------------------------------------------

        // Raw outcome of one native read, before any logging decision.
        private const int ReadOk = 0;
        private const int ReadFailed = 1;
        private const int ReadNoData = 2;

        // Synthetic status for "the module ran but returned no data" (0xC0000004 = STATUS_INFO_LENGTH_MISMATCH).
        private const int NoDataStatus = unchecked((int)0xC0000004);

        /// <summary>
        /// Runs one ioctl_read_msr and reports the raw outcome without logging; the caller decides
        /// whether a failure is an error (<see cref="TryReadMsr"/>) or an expected probe result.
        /// Caller holds <see cref="_gate"/>.
        /// </summary>
        private int ExecuteRead(uint register, out ulong value, out int status)
        {
            value = 0;
            _inBuffer[0] = register;
            var hresult = _pawnioExecute(_handle, "ioctl_read_msr", _inBuffer, (UIntPtr)1, _outBuffer, (UIntPtr)1, out var returned);
            if (hresult != 0)
            {
                status = hresult;
                return ReadFailed;
            }
            if (returned == UIntPtr.Zero)
            {
                status = NoDataStatus;
                return ReadNoData;
            }
            value = _outBuffer[0];
            status = 0;
            return ReadOk;
        }

        /// <summary>
        /// One-time capability probe, run right after the module loaded. It tries to read
        /// MSR_IA32_HWP_REQUEST (0x774) and MSR_POWER_CTL (0x1FC) through the same native path as
        /// a real read. A refusal is an expected allow-list limit of the signed module, not a
        /// fault, so the probe bypasses the failure logging and only records what was reachable;
        /// its single result line explains why EPP / BD PROCHOT show N/A.
        /// Caller holds <see cref="_gate"/>.
        /// </summary>
        private void ProbeModuleCapabilities()
        {
            _supportsSpeedShiftEpp = ExecuteRead(Msr.HwpRequest, out _, out _) == ReadOk;
            _supportsBdProchot = ExecuteRead(Msr.PowerCtl, out _, out _) == ReadOk;
            _supportsRingPerfLimitReasons = ExecuteRead(Msr.RingPerfLimitReasons, out _, out _) == ReadOk;
            _log?.Info(DescribeModuleCapabilities());
        }

        /// <summary>Single diagnostic line with the probe result (an allow-list limit is not a warning).</summary>
        private string DescribeModuleCapabilities()
            => "IntelMSR module allow-list: SPEED EPP (MSR 0x774) " +
               (_supportsSpeedShiftEpp ? "available" : "not available") +
               ", BD PROCHOT (MSR 0x1FC) " + (_supportsBdProchot ? "available" : "not available") +
               ", RING LIMIT REASONS (MSR 0x6B1) " + (_supportsRingPerfLimitReasons ? "available" : "not available") + ".";

        /// <summary>
        /// Logs a failed native request once per distinct (operation, register, status) inside
        /// the repeat window, so a register the module rejects on every poll produces a single
        /// diagnostic line instead of one per tick. The message is built only when it is really
        /// logged, so a suppressed repeat stays allocation-free.
        /// </summary>
        private void LogExecuteFailure(int operation, uint register, int status, bool noData)
        {
            if (_log == null) return;
            if (!_errorThrottle.ShouldLog(operation, register, status, Stopwatch.GetTimestamp())) return;
            var detail = noData
                ? "IntelMSR.bin returned no data (register not on the module allow-list)"
                : $"HRESULT 0x{(uint)status:X8}";
            _log.Warn($"PawnIO MSR {(operation == OperationWrite ? "write" : "read")} 0x{register:X3} failed - {detail}.");
        }

        // ---- Driver install ----------------------------------------------------------------

        /// <summary>Installs the official PawnIO package via winget, then re-probes.</summary>
        public async Task<bool> InstallDriverAsync()
        {
            await Task.Run(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo("winget")
                    {
                        Arguments = "install -e --id namazso.PawnIO --accept-source-agreements --accept-package-agreements",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var process = Process.Start(psi);
                    process?.WaitForExit();
                }
                catch (Exception ex)
                {
                    _log?.Warn($"PawnIO winget install failed: {ex.Message}");
                }
            }).ConfigureAwait(false);

            ResetForReDetection();
            return IsReady;
        }

        private void ResetForReDetection()
        {
            lock (_gate)
            {
                CloseNativeLocked();
                _probed = false;
                _isDriverInstalled = false;
                _moduleLoaded = false;
                _ready = false;
                _statusMessage = "Re-probing after driver install.";
            }
        }

        // ---- Initialization / teardown -----------------------------------------------------

        /// <summary>
        /// One-time lazy probe: loads PawnIOLib.dll, opens the device and loads IntelMSR.bin.
        /// Never throws; logs exactly once.
        /// </summary>
        private void EnsureLoaded()
        {
            if (_probed) return;
            _probed = true;

            string status;
            try
            {
                status = TryInitialize();
            }
            catch (Exception ex)
            {
                status = $"PawnIO initialization failed ({ex.GetType().Name})";
                _log?.Warn($"PawnIO OC backend unavailable: {ex.Message}");
            }

            _statusMessage = status;
            if (_ready)
                _log?.Info($"PawnIO OC backend ready ({status}).");
            else
                _log?.Warn($"PawnIO OC backend unavailable ({status}).");
        }

        private string TryInitialize()
        {
            if (!TryLoadLibrary())
                return "PawnIO not installed (PawnIOLib.dll not found).";

            _isDriverInstalled = true;
            if (_pawnioOpen(out var handle) != 0 || handle == IntPtr.Zero)
            {
                _isDriverInstalled = false;
                return "PawnIO driver not accessible (PawnIO.sys not loaded).";
            }
            _handle = handle;

            var blob = TryReadModuleBlob();
            if (blob == null || blob.Length == 0)
                return "IntelMSR.bin module not found.";

            if (_pawnioLoad(_handle, blob, (UIntPtr)blob.Length) != 0)
                return "IntelMSR.bin module failed to load.";

            _moduleLoaded = true;
            _ready = true;
            // Only now is the native path usable: ask the module which optional registers it allows.
            ProbeModuleCapabilities();
            return "PawnIO + IntelMSR ready.";
        }

        /// <summary>Locates and binds the four official PawnIOLib exports, in documented order.</summary>
        private bool TryLoadLibrary()
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll"),
                Path.Combine(AppContext.BaseDirectory, "PawnIOLib.dll")
            };

            foreach (var path in candidates)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    if (!NativeLibrary.TryLoad(path, out var lib) || lib == IntPtr.Zero) continue;

                    if (TryBind(lib, "pawnio_open", out PawnIoOpenDelegate open) &&
                        TryBind(lib, "pawnio_load", out PawnIoLoadDelegate load) &&
                        TryBind(lib, "pawnio_execute", out PawnIoExecuteDelegate execute) &&
                        TryBind(lib, "pawnio_close", out PawnIoCloseDelegate close))
                    {
                        _library = lib;
                        _pawnioOpen = open;
                        _pawnioLoad = load;
                        _pawnioExecute = execute;
                        _pawnioClose = close;
                        return true;
                    }
                    NativeLibrary.Free(lib);
                }
                catch
                {
                    // Keep trying the next candidate path.
                }
            }
            return false;
        }

        private static byte[] TryReadModuleBlob()
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "modules", "IntelMSR.bin"),
                Path.Combine(AppContext.BaseDirectory, "modules", "IntelMSR.bin"),
                Path.Combine(AppContext.BaseDirectory, "IntelMSR.bin")
            };
            foreach (var path in candidates)
            {
                try
                {
                    if (File.Exists(path)) return File.ReadAllBytes(path);
                }
                catch
                {
                    // Try the next candidate path.
                }
            }
            return null;
        }

        private static bool TryBind<TDelegate>(IntPtr library, string name, out TDelegate field)
            where TDelegate : Delegate
        {
            field = null;
            try
            {
                if (!NativeLibrary.TryGetExport(library, name, out var pointer) || pointer == IntPtr.Zero)
                    return false;
                field = Marshal.GetDelegateForFunctionPointer<TDelegate>(pointer);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void CloseNativeLocked()
        {
            if (_handle != IntPtr.Zero)
            {
                try { _pawnioClose?.Invoke(_handle); }
                catch { /* best-effort cleanup */ }
                _handle = IntPtr.Zero;
            }

            if (_library != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_library); }
                catch { /* best-effort cleanup */ }
                _library = IntPtr.Zero;
            }

            _pawnioOpen = null;
            _pawnioLoad = null;
            _pawnioExecute = null;
            _pawnioClose = null;
            // The next module load runs a fresh capability probe.
            _supportsSpeedShiftEpp = false;
            _supportsBdProchot = false;
            _supportsRingPerfLimitReasons = false;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                CloseNativeLocked();
                _ready = false;
                _moduleLoaded = false;
                _isDriverInstalled = false;
                _probed = false;
                _statusMessage = "Disposed.";
            }
        }

        // ---- Native interop (PawnIOLib.dll) -------------------------------------------------
        // PawnIOLib exports use STDAPICALLTYPE (stdcall), which is identical to cdecl on x64,
        // so the Cdecl delegates below are correct for this win-x64-only application.

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PawnIoOpenDelegate(out IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PawnIoLoadDelegate(IntPtr handle, [In] byte[] blob, UIntPtr size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PawnIoExecuteDelegate(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPStr)] string name,
            [In] ulong[] inBuf, UIntPtr inSize,
            [Out] ulong[] outBuf, UIntPtr outSize,
            out UIntPtr returnSize);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PawnIoCloseDelegate(IntPtr handle);
    }
}
