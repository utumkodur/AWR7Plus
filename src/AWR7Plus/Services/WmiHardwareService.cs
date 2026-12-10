using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;
using AWR7Plus.Models;
using CimType = Microsoft.Management.Infrastructure.CimType;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Direct, 100% driverless ACPI/WMI bridge to ACPI\PNP0C14\AWCC_0 (WMAX dispatcher).
    ///
    /// Verified protocol (Aurora R7 only):
    ///   GetThermalInfo2(arg2):  arg2 = (TargetId &lt;&lt; 8) | OpCode
    ///   SetThermalControl2(arg2): arg2 = (Value &lt;&lt; 16) | (TargetId &lt;&lt; 8) | OpCode
    ///   Set24BitsLEDColor / LEDBrightness: exact byte[8] in arg2.
    ///   PUMP_FAN status: GetThermalInfo2(0x00006407) -> 0x1 ON / 0xFFFFFFFF OFF.
    ///
    /// One CimSession and one cached CimInstance serve every method call for the lifetime of the
    /// process: no per-tick WMI query, no per-tick session creation. Method results and parameter
    /// collections are disposed on every call, so neither this process nor WmiPrvSE.exe retains
    /// per-poll handles. A failed call reopens the session once (sleep/resume, _WAK), and the
    /// PowerModeChanged.Resume event proactively rebuilds it after hibernation.
    ///
    /// NEVER call GetThermalInfo2 with OpCode 0x08/0x09 and NEVER call Clear_OCFailSafeFlag
    /// (0x0F) or Set_OCUIBIOSControl (0x0E): those erase custom NVRAM OC settings.
    /// </summary>
    public sealed class WmiHardwareService : IWmiHardwareService, IPumpStatusReader, ISessionResumedSource
    {
        private const byte OpTemperature = 0x04;
        private const byte OpRpm = 0x05;
        private const byte OpDuty = 0x06;
        private const byte OpMode = 0x01;
        private const byte OpPwm = 0x02;
        private const byte OpPumpStatus = 0x07;
        private const byte PumpTargetId = 0x64;
        private const uint PumpOnRaw = 0x00000001;
        private const uint PumpStatusArg = ((uint)PumpTargetId << 8) | OpPumpStatus;
        private const string GetThermalInfoMethod = "GetThermalInfo2";
        private const string SetThermalControlMethod = "SetThermalControl2";

        private static readonly byte[] ValidBrightnessSteps = { 0, 1, 3, 4, 6, 7, 9, 10, 12, 13, 15 };

        private readonly object _gate = new object();
        private readonly ILogService _log;
        private readonly bool _trace;
        private CimSession _session;
        private CimInstance _device;
        private bool _powerHandlerAttached;
        private DateTime _lastRecoveryUtc = DateTime.MinValue;
        private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromSeconds(5);
        private static readonly FanId[] AllFanIds = { FanId.Cpu, FanId.Top, FanId.Front };
        private bool _manualMode;
        private string _lastError = string.Empty;
        private uint? _topologyCache;
        private string _biosCache;
        private IReadOnlyList<MemoryModuleInfo> _memoryCache;
        // Hardware compatibility (root\cimv2, read-only). Defaults to unsupported until the
        // detection query completes, so a write can never slip through before detection runs.
        private bool _isHardwareSupported;
        private string _systemModel = string.Empty;
        private string _baseBoardProduct = string.Empty;
        private string _baseBoardManufacturer = string.Empty;
        private int _suppressedWrites;
        // Standalone root\cimv2 session, created only when the AWCC firmware interface was
        // never found (monitor-only mode). SMBIOS/BIOS telemetry still works without it.
        private CimSession _cimv2Session;

        public WmiHardwareService(ILogService log, bool trace = true)
        {
            _log = log;
            _trace = trace;
        }

        /// <summary>Raised only after the CIM session was successfully rebuilt on power resume.</summary>
        public event EventHandler SessionResumed;

        public bool IsAvailable => _device != null && _session != null;

        /// <summary>
        /// Immutable once startup detection has run. False for any host that is not a verified
        /// Aurora R7 (DELL SHADOWCAT / baseboard 0VDT73): all hardware writes are suppressed.
        /// The internal setter exists so the write-suppression path can be exercised in tests.
        /// </summary>
        public bool IsHardwareSupported
        {
            get => _isHardwareSupported;
            internal set => _isHardwareSupported = value;
        }

        public string SystemModel => _systemModel;
        public string BaseBoardProduct => _baseBoardProduct;

        public string InstanceName { get; private set; } = "(not connected)";
        public string LastError => _lastError;

        /// <summary>Number of hardware writes suppressed because the host is unsupported. Test hook.</summary>
        internal int SuppressedWriteCount => Volatile.Read(ref _suppressedWrites);

        /// <summary>
        /// Pure, testable Aurora R7 signature match. A host is supported when its baseboard
        /// product is 0VDT73 or its system model is DELL SHADOWCAT (case-insensitive, trimmed).
        /// </summary>
        public static bool IsSupportedHardware(string systemModel, string baseBoardProduct)
        {
            var board = (baseBoardProduct ?? string.Empty).Trim();
            var model = (systemModel ?? string.Empty).Trim();
            if (string.Equals(board, AppInfo.SupportedBaseBoardProduct, StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(model, AppInfo.SupportedSystemModel, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(model, "SHADOWCAT", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        public void Initialize()
        {
            lock (_gate)
            {
                ConnectLocked();
                DetectHardwareLocked();
                if (_powerHandlerAttached) return;
                // Resume after sleep/hibernation invalidates WMI provider connections. Register
                // once; the handler rebuilds the session off the UI thread.
                try
                {
                    SystemEvents.PowerModeChanged += OnPowerModeChanged;
                    _powerHandlerAttached = true;
                }
                catch (Exception ex)
                {
                    // Resume is still handled by the failed-call recovery path.
                    _log.Warn($"Power resume notification unavailable: {ex.Message}");
                }
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume) return;
            _ = Task.Run(() =>
            {
                bool reconnected;
                lock (_gate)
                {
                    _log.Info("System resume (_WAK): reopening firmware WMI session.");
                    CloseDeviceLocked();
                    ConnectLocked();
                    reconnected = IsAvailable;
                }
                // Notify outside the firmware gate: a subscriber may re-arm PWM mode and must
                // never block or re-enter WMI calls made by the polling worker.
                if (reconnected) SessionResumed?.Invoke(this, EventArgs.Empty);
            });
        }

        /// <summary>Releases the cached instance/session while holding <see cref="_gate"/>.</summary>
        private void CloseDeviceLocked()
        {
            _device?.Dispose();
            _device = null;
            _session?.Dispose();
            _session = null;
            InstanceName = "(not connected)";
        }

        /// <summary>
        /// Creates the one long-lived local CimSession and resolves the AWCC CimInstance once.
        /// Any stale instance/session is disposed before reconnecting.
        /// </summary>
        private void ConnectLocked()
        {
            CloseDeviceLocked();
            try
            {
                var session = CimSession.Create(null);
                CimInstance found = null;
                try
                {
                    var query = $"SELECT * FROM {AppInfo.WmiClass} WHERE InstanceName LIKE '%AWCC%'";
                    foreach (var instance in session.QueryInstances(AppInfo.WmiNamespace, "WQL", query))
                    {
                        if (found == null) found = instance;
                        else instance.Dispose();
                    }
                }
                catch
                {
                    found?.Dispose();
                    session.Dispose();
                    throw;
                }

                if (found != null)
                {
                    _session = session;
                    _device = found;
                    InstanceName = found.CimInstanceProperties["InstanceName"]?.Value?.ToString()
                                   ?? "ACPI\\PNP0C14\\AWCC_0";
                    _lastError = string.Empty;
                    _log.Info($"WMI ready: {AppInfo.WmiNamespace} firmware interface ({InstanceName})");
                    return;
                }

                session.Dispose();
                InstanceName = "(not found)";
                _lastError = "Firmware WMI interface not found. Run as Administrator on an Aurora R7.";
                _log.Error(_lastError);
            }
            catch (Exception ex)
            {
                InstanceName = "(not found)";
                _lastError = ex.Message;
                _log.Error($"WMI initialization failed: {ex.Message}");
            }
        }

        private void EnsureConnectedLocked()
        {
            if (_session != null && _device != null) return;
            ConnectLocked();
        }

        /// <summary>
        /// One startup-only, read-only compatibility check against root\cimv2. A failure or an
        /// unrecognised board leaves the host unsupported: the safe default is never to write.
        /// </summary>
        private void DetectHardwareLocked()
        {
            try
            {
                var session = Cimv2SessionLocked();
                var instances = session.QueryInstances("root\\CIMV2", "WQL",
                    "SELECT Product, Manufacturer FROM Win32_BaseBoard");
                foreach (var instance in instances)
                {
                    using (instance)
                    {
                        _baseBoardProduct = instance.CimInstanceProperties["Product"]?.Value?.ToString()?.Trim() ?? string.Empty;
                        _baseBoardManufacturer = instance.CimInstanceProperties["Manufacturer"]?.Value?.ToString()?.Trim() ?? string.Empty;
                    }
                    break;
                }

                instances = session.QueryInstances("root\\CIMV2", "WQL",
                    "SELECT Model FROM Win32_ComputerSystem");
                foreach (var instance in instances)
                {
                    using (instance)
                    {
                        _systemModel = instance.CimInstanceProperties["Model"]?.Value?.ToString()?.Trim() ?? string.Empty;
                    }
                    break;
                }

                _isHardwareSupported = IsSupportedHardware(_systemModel, _baseBoardProduct);
                if (_isHardwareSupported)
                    _log.Info($"Hardware supported: {_systemModel} / {_baseBoardProduct} (Aurora R7).");
                else
                    _log.Warn($"Unsupported hardware detected ({_systemModel} / {_baseBoardProduct}) - hardware writes locked for safety.");
            }
            catch (Exception ex)
            {
                _isHardwareSupported = false;
                _log.Warn($"Hardware compatibility detection failed ({ex.Message}) - hardware writes locked for safety.");
            }
        }

        private static uint PackRead(byte targetId, byte opCode)
            => ((uint)targetId << 8) | opCode;

        private static uint PackWrite(int value, byte targetId, byte opCode)
            => ((uint)(value & 0xFF) << 16) | ((uint)targetId << 8) | opCode;

        private void Trace(string message)
        {
            if (_trace) _log.Hardware(message);
        }

        /// <summary>
        /// Invokes a firmware method on the cached CimInstance. The parameters collection and the
        /// method result are both disposed on every call. On a failed call the session is reopened
        /// once and the idempotent method is retried, which covers WmiPrvSE restarts and _WAK.
        /// Diagnostic call descriptions are formatted only on that failure path, never on the
        /// steady-state poll, so a disabled trace costs no string allocations.
        /// </summary>
        private uint Invoke(string method, object argument, CimType argumentType, bool allowRecovery)
        {
            lock (_gate)
            {
                EnsureConnectedLocked();
                if (_session == null || _device == null) return uint.MaxValue;

                try
                {
                    using var parameters = new CimMethodParametersCollection();
                    parameters.Add(CimMethodParameter.Create("arg2", argument, argumentType, CimFlags.None));
                    using var result = _session.InvokeMethod(_device, method, parameters);
                    var raw = result?.OutParameters?["argr"]?.Value;
                    return raw == null ? 0 : Convert.ToUInt32(raw);
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    var context = DescribeCall(method, argument);
                    if (allowRecovery && DateTime.UtcNow - _lastRecoveryUtc >= RecoveryCooldown)
                    {
                        _lastRecoveryUtc = DateTime.UtcNow;
                        _log.Warn($"{context} failed ({ex.Message}); reopening WMI session and retrying once.");
                        CloseDeviceLocked();
                        ConnectLocked();
                        if (_session != null && _device != null)
                            return Invoke(method, argument, argumentType, allowRecovery: false);
                    }
                    _log.Error($"{context} failed: {ex.Message}");
                    return uint.MaxValue;
                }
            }
        }

        private uint InvokeUInt32(string method, uint arg)
            => Invoke(method, arg, CimType.UInt32, allowRecovery: true);

        private uint InvokeBytes(string method, byte[] buffer)
            => Invoke(method, buffer, CimType.UInt8Array, allowRecovery: true);

        /// <summary>
        /// Call description for failure diagnostics (tracing formats its own guarded strings),
        /// built only inside the catch block so the per-tick WMI path allocates nothing.
        /// </summary>
        private static string DescribeCall(string method, object argument)
        {
            if (argument is uint number) return $"{method}(0x{number:X8})";
            if (argument is byte[] bytes) return $"{method}({BitConverter.ToString(bytes)})";
            return $"{method}({argument})";
        }

        /// <summary>
        /// Hardware writes are only allowed on a verified Aurora R7. Every write path funnels
        /// through this guard; an unsupported host never emits PWM, mode or LED writes.
        /// </summary>
        private bool CanWrite() => _isHardwareSupported;

        private void SuppressWrite() => Interlocked.Increment(ref _suppressedWrites);

        public uint GetTopology()
        {
            if (_topologyCache.HasValue) return _topologyCache.Value;
            var arg = PackRead(0x00, 0x02);
            if (_trace) Trace($"GetThermalInfo2(0x{arg:X8}) -> topology");
            var raw = InvokeUInt32(GetThermalInfoMethod, arg);
            if (raw != uint.MaxValue) _topologyCache = raw;
            return raw;
        }

        public uint GetTemperature(SensorId id)
        {
            // MAX / drive sensors are virtual and must never be packed into a WMI target id.
            if (id != SensorId.CpuAmbient1 && id != SensorId.Ambient2 && id != SensorId.GpuSystem)
                return uint.MaxValue;
            var arg = PackRead((byte)id, OpTemperature);
            var raw = InvokeUInt32(GetThermalInfoMethod, arg);
            // Firmware returns 0xFFFFFFFF for invalid targets; guard against nonsense as well.
            if (raw == uint.MaxValue || raw > 120) return uint.MaxValue;
            return raw;
        }

        public uint GetFanRpm(FanId id)
        {
            var arg = PackRead((byte)id, OpRpm);
            return InvokeUInt32(GetThermalInfoMethod, arg);
        }

        public uint GetFanPwm(FanId id)
        {
            var arg = PackRead((byte)id, OpDuty);
            var raw = InvokeUInt32(GetThermalInfoMethod, arg);
            if (raw == uint.MaxValue || raw > 100) return uint.MaxValue;
            return raw;
        }

        /// <summary>
        /// Binary PUMP_FAN state: 0x1 = ON, 0xFFFFFFFF = OFF / N/A.
        /// OpCode 0x07 with TargetId 0x64 is the only pump opcode used; no RPM/PWM channel is
        /// created for the pump. Uses the same cached session and instance as every other read.
        /// </summary>
        public uint GetPumpStatus() => InvokeUInt32(GetThermalInfoMethod, PumpStatusArg);

        public bool IsPumpRunning() => GetPumpStatus() == PumpOnRaw;

        public void SetFanPwm(FanId id, int percent)
        {
            if (!CanWrite()) { SuppressWrite(); return; }
            var value = Math.Clamp(percent, 0, 100);
            var arg = PackWrite(value, (byte)id, OpPwm);
            if (_trace) Trace($"SetThermalControl2(0x{arg:X8}) -> {(byte)id:X2} PWM {value}%");
            var result = InvokeUInt32(SetThermalControlMethod, arg);
            if (result == uint.MaxValue || result != 0)
                _log.Warn($"PWM write for {id} returned argr=0x{result:X}; expected 0x0.");
        }

        public void SetFanMode(bool manual)
        {
            if (!CanWrite()) { SuppressWrite(); return; }
            // (Mode << 8) | 0x01: 2 = Super I/O Reg | 0xE0 (manual), 1 = Reg & 0x1F (BIOS Auto).
            var arg = PackWrite(0, manual ? (byte)2 : (byte)1, OpMode);
            if (_trace) Trace($"SetThermalControl2(0x{arg:X8}) -> {(manual ? "MANUAL PWM" : "BIOS AUTO")}");
            var result = InvokeUInt32(SetThermalControlMethod, arg);
            if (result == uint.MaxValue)
                _log.Error($"Fan mode switch to {(manual ? "Manual" : "Auto")} failed.");
            else
                _manualMode = manual;
        }

        public void SafeEnterManualMode(IReadOnlyList<FanConfig> fans, Func<FanConfig, int> initialPwmSelector)
        {
            if (!CanWrite()) { SuppressWrite(); return; }
            // Cold-boot safety: SIO target registers 0x36-0x38 keep their last duty cycle.
            // Pre-load ALL channels before releasing the BIOS SmartFan bitmask.
            _log.Info("Fan safety: pre-loading PWM targets before Manual Mode unlock (0x00000201).");
            foreach (var fan in fans ?? Array.Empty<FanConfig>())
            {
                var initial = initialPwmSelector?.Invoke(fan) ?? 30;
                SetFanPwm(fan.Id, initial);
            }
            SetFanMode(true);
        }

        public void RestoreBiosAuto(IReadOnlyList<FanId> fans)
        {
            if (!CanWrite()) { SuppressWrite(); return; }
            _log.Info("Fan safety: restoring BIOS Auto mode (0x00000101).");
            var ids = fans ?? AllFanIds;
            foreach (var id in ids) SetFanPwm(id, 30);
            SetFanMode(false);
        }

        public void SetLedColor(LedZone zone, byte r, byte g, byte b, bool persist)
        {
            if (!CanWrite()) { SuppressWrite(); return; }
            // BGR layout. buf[7]: 0x00 = write to Extended CMOS, 0xFF = volatile animation frame.
            var buffer = new byte[8]
            {
                (byte)zone, 0x00, 0x00, 0x00, b, g, r, persist ? (byte)0x00 : (byte)0xFF
            };
            if (_trace) Trace($"Set24BitsLEDColor [{BitConverter.ToString(buffer)}] zone={zone} " +
                              $"R={r} G={g} B={b} {(persist ? "CMOS" : "volatile")}");
            var result = InvokeBytes("Set24BitsLEDColor", buffer);
            if (result == uint.MaxValue) _log.Error($"LED color write for {zone} failed.");
        }

        public void SetBrightness(byte step)
        {
            if (!CanWrite()) { SuppressWrite(); return; }
            var valid = false;
            for (var i = 0; i < ValidBrightnessSteps.Length; i++)
                if (ValidBrightnessSteps[i] == step) { valid = true; break; }
            byte safe = valid ? step : (byte)15;
            if (safe != step)
                _log.Warn($"Brightness step {step} is not in the SETB lookup table; coerced to 15 (100%).");
            var buffer = new byte[8] { 0, 0, 0, 0, safe, 0, 0, 0 };
            if (_trace) Trace($"LEDBrightness [{BitConverter.ToString(buffer)}] step={safe}");
            var result = InvokeBytes("LEDBrightness", buffer);
            if (result == uint.MaxValue) _log.Error($"LED brightness write (step {safe}) failed.");
        }

        private static int ReadClockSpeed(CimInstance instance)
        {
            var value = instance.CimInstanceProperties["ConfiguredClockSpeed"]?.Value;
            if (value == null || value is DBNull) return 0;
            var raw = Convert.ToInt64(value);
            return raw > 0 && raw <= int.MaxValue ? (int)raw : 0;
        }

        private static uint ReadVoltage(CimInstance instance)
        {
            var value = instance.CimInstanceProperties["ConfiguredVoltage"]?.Value;
            if (value == null || value is DBNull) return 0;
            var raw = Convert.ToInt64(value);
            return raw > 0 && raw <= uint.MaxValue ? (uint)raw : 0u;
        }

        /// <summary>
        /// The long-lived firmware session already serves root\cimv2. A standalone session is
        /// created only when the AWCC interface was never found, so monitor-only launches keep
        /// their SMBIOS summary without ever touching the firmware namespace.
        /// </summary>
        private CimSession Cimv2SessionLocked()
        {
            if (_session != null) return _session;
            return _cimv2Session ?? (_cimv2Session = CimSession.Create(null));
        }

        public IReadOnlyList<MemoryModuleInfo> GetMemoryModules()
        {
            lock (_gate)
            {
                if (_memoryCache != null) return _memoryCache;
                var result = new List<MemoryModuleInfo>();
                try
                {
                    var session = Cimv2SessionLocked();
                    // One startup-only enumeration over the same cached CIM stack as the
                    // firmware bridge. Every instance is disposed so no provider-side
                    // enumerator survives the query.
                    var instances = session.QueryInstances("root\\CIMV2", "WQL",
                        "SELECT DeviceLocator,Capacity,ConfiguredClockSpeed,ConfiguredVoltage,PartNumber FROM Win32_PhysicalMemory");
                    foreach (var instance in instances)
                    {
                        using (instance)
                        {
                            result.Add(new MemoryModuleInfo
                            {
                                Locator = instance.CimInstanceProperties["DeviceLocator"]?.Value?.ToString()?.Trim() ?? "?",
                                PartNumber = instance.CimInstanceProperties["PartNumber"]?.Value?.ToString()?.Trim() ?? "Unknown",
                                CapacityGb = Convert.ToDouble(instance.CimInstanceProperties["Capacity"]?.Value ?? 0) / (1024.0 * 1024.0 * 1024.0),
                                SpeedMts = ReadClockSpeed(instance),
                                VoltageMv = ReadVoltage(instance)
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _log.Warn($"SMBIOS memory telemetry unavailable: {ex.Message}");
                }
                _memoryCache = result;
                return result;
            }
        }

        public string GetBiosVersion()
        {
            lock (_gate)
            {
                if (_biosCache != null) return _biosCache;
                try
                {
                    var session = Cimv2SessionLocked();
                    var instances = session.QueryInstances("root\\CIMV2", "WQL",
                        "SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
                    foreach (var instance in instances)
                    {
                        using (instance)
                        {
                            _biosCache = instance.CimInstanceProperties["SMBIOSBIOSVersion"]?.Value?.ToString()?.Trim()
                                         ?? "Unknown";
                            return _biosCache;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _log.Warn($"BIOS version unavailable: {ex.Message}");
                }
                _biosCache = "Unknown";
                return _biosCache;
            }
        }

        public void Dispose()
        {
            if (_powerHandlerAttached)
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                _powerHandlerAttached = false;
            }
            try
            {
                if (_manualMode) RestoreBiosAuto(AllFanIds);
            }
            catch (Exception ex)
            {
                _log.Error($"Auto-mode restoration failed: {ex.Message}");
            }
            lock (_gate)
            {
                CloseDeviceLocked();
                _cimv2Session?.Dispose();
                _cimv2Session = null;
            }
        }
    }
}
