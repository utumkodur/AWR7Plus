using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Driverless physical-drive reader. PhysicalDrive handles are opened once and reused; a
    /// one-off support probe runs at startup and ongoing temperature IOCTLs run on the caller's
    /// background thread, throttled to one pass per five seconds. Every drive gets a friendly
    /// StorageDeviceProperty model name, but only drives that actually return a valid
    /// StorageDeviceTemperatureProperty sample are published as sensor rows. Seek-penalty disks
    /// are never probed and unsupported SATA devices stay silent, so no dead "-- °C" row and no
    /// log entry is produced. Every detected drive remains visible through DetectedDrives.
    /// </summary>
    internal sealed class StorageTemperatureService : IStorageTemperatureService
    {
        private const uint IoctlStorageQueryProperty = 0x002D1400;
        private const int PropertyStandardQuery = 0;
        private const int StorageDeviceProperty = 0;
        private const int StorageDeviceSeekPenaltyProperty = 7;
        private const int StorageDeviceTemperatureProperty = 52;
        private const int BusTypeSata = 5;
        private const int BusTypeNvme = 17;
        private const uint ErrorFileNotFound = 2;
        private const int MaxPhysicalDrives = 16;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

        private readonly object _sync = new object();
        private readonly List<DriveEntry> _drives = new List<DriveEntry>();
        private readonly List<StorageTemperatureReading> _readings = new List<StorageTemperatureReading>();
        // Key -> position in _readings. Replaces the former double linear scan
        // (FindReading + _readings.IndexOf) with one dictionary lookup per drive.
        private readonly Dictionary<string, int> _readingIndex =
            new Dictionary<string, int>(StringComparer.Ordinal);
        // Immutable after startup: the IOCTL pass iterates this snapshot so it never has to
        // hold _sync (and never observes a mid-pass Dispose of the _drives list itself).
        private DriveEntry[] _pollTargets = Array.Empty<DriveEntry>();
        private int _pollInFlight;
        private bool _initialized;
        private DateTime _lastPollUtc = DateTime.MinValue;
        private IReadOnlyList<StorageTemperatureReading> _snapshot = Array.Empty<StorageTemperatureReading>();
        private IReadOnlyList<string> _detectedSnapshot = Array.Empty<string>();
        private bool _snapshotDirty = true;

        /// <summary>Every physical drive found at startup, including drives without a temperature
        /// IOCTL. Used by the MISC details panel so filtering the temperature table never hides
        /// hardware inventory.</summary>
        public IReadOnlyList<string> DetectedDrives
        {
            get
            {
                Initialize();
                lock (_sync) return _detectedSnapshot;
            }
        }

        public IReadOnlyList<StorageTemperatureReading> Initialize()
        {
            lock (_sync)
            {
                if (_initialized) return SnapshotReadings();
                _initialized = true;

                // Enumerate first: the seek-penalty descriptor decides which handles may be
                // probed at all, so a sleeping HDD is never woken by the support check below.
                for (var index = 0; index < MaxPhysicalDrives; index++)
                {
                    var handle = CreateFileW($@"\\.\PhysicalDrive{index}", FileReadAttributes,
                        FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                    if (handle.IsInvalid)
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == ErrorFileNotFound) break;
                        continue;
                    }

                    if (!TryReadDescriptor(handle, out var label, out var seekPenalty))
                    {
                        handle.Dispose();
                        continue;
                    }

                    _drives.Add(new DriveEntry
                    {
                        Index = index,
                        Handle = handle,
                        Key = $"drive{index}.temp",
                        Label = label,
                        Source = "Temperature reported by Windows",
                        SkipTemperature = seekPenalty
                    });
                }

                // Hardware inventory is immutable after startup: cache the label snapshot so
                // MISC never re-enumerates or reallocates it.
                var labels = new string[_drives.Count];
                for (var i = 0; i < _drives.Count; i++) labels[i] = _drives[i].Label;
                _detectedSnapshot = labels;

                // Publish a row only for a drive that genuinely answered the temperature
                // IOCTL. SATA SSDs / HDDs behind storahci.sys reply with no usable descriptor;
                // they are deliberately absent from the table but stay in DetectedDrives.
                foreach (var drive in _drives)
                {
                    if (drive.SkipTemperature) continue;
                    var temperature = ReadTemperature(drive.Handle);
                    if (double.IsNaN(temperature)) continue;
                    drive.Supported = true;
                    _readings.Add(new StorageTemperatureReading
                    {
                        Key = drive.Key,
                        Index = drive.Index,
                        Label = drive.Label,
                        TemperatureC = temperature,
                        Source = drive.Source
                    });
                    _readingIndex[drive.Key] = _readings.Count - 1;
                }

                // Immutable after startup: the lock-free IOCTL pass in Read() iterates this
                // snapshot of the temperature-capable drives.
                var targetCount = 0;
                for (var i = 0; i < _drives.Count; i++) if (!_drives[i].SkipTemperature) targetCount++;
                var targets = new DriveEntry[targetCount];
                var target = 0;
                for (var i = 0; i < _drives.Count; i++)
                    if (!_drives[i].SkipTemperature) targets[target++] = _drives[i];
                _pollTargets = targets;

                // The startup probe is this service's first pass; do not repeat it immediately
                // on the first throttled Read() from the background refresh timer.
                _snapshotDirty = true;
                _lastPollUtc = DateTime.UtcNow;
                return SnapshotReadings();
            }
        }

        /// <summary>Published snapshot only. The fan loop uses this so it never issues storage IOCTLs.</summary>
        public IReadOnlyList<StorageTemperatureReading> CachedReadings
        {
            get
            {
                if (!_initialized) return Array.Empty<StorageTemperatureReading>();
                lock (_sync) return SnapshotReadings();
            }
        }

        /// <summary>
        /// Returns cached values until five seconds have elapsed; never blocks the caller.
        /// The throttle slot and the drive snapshot are claimed under a short lock, then the
        /// actual DeviceIoControl pass runs OUTSIDE _sync, so CachedReadings (the fan loop
        /// and TEMP ALERT) never wait behind disk I/O. An unchanged reading reuses the stored
        /// immutable record: no allocation and no snapshot rebuild on a steady pass.
        /// </summary>
        public IReadOnlyList<StorageTemperatureReading> Read()
        {
            Initialize();

            DriveEntry[] targets;
            lock (_sync)
            {
                if (DateTime.UtcNow - _lastPollUtc < PollInterval) return SnapshotReadings();
                // One pass at a time: a caller that arrives while a pass is still in flight
                // gets the published snapshot instead of blocking behind the IOCTLs.
                if (Volatile.Read(ref _pollInFlight) != 0) return SnapshotReadings();
                Volatile.Write(ref _pollInFlight, 1);
                // Claim the slot up front: a concurrent caller cannot start a second pass
                // while this one is still running, even if the I/O outlives the interval.
                _lastPollUtc = DateTime.UtcNow;
                targets = _pollTargets;
            }

            try
            {
                for (var i = 0; i < targets.Length; i++)
                {
                    var drive = targets[i];
                    var temperature = ReadTemperature(drive.Handle);
                    // Only the short state update takes the lock; the next caller's
                    // CachedReadings sees a consistent list at every step.
                    lock (_sync) ApplyReadingLocked(drive, temperature);
                }
            }
            finally
            {
                Volatile.Write(ref _pollInFlight, 0);
            }

            lock (_sync) return SnapshotReadings();
        }

        /// <summary>
        /// Merges one freshly read drive temperature into the published state. Called under
        /// _sync. Allocation happens only on a real transition: a new row (first valid
        /// sample for the drive) or a changed temperature. A steady or transiently failed
        /// reading reuses the stored immutable record untouched.
        /// </summary>
        private void ApplyReadingLocked(DriveEntry drive, double temperature)
        {
            if (double.IsNaN(temperature))
            {
                // Still unsupported: no row, no warning. A transient failed read on a
                // previously supported drive must not turn a live row into a dead "--" row,
                // so the stored immutable record simply stays as-is.
                return;
            }

            drive.Supported = true;

            if (!_readingIndex.TryGetValue(drive.Key, out var index))
            {
                // First valid sample for this drive: the row appears.
                _readings.Add(new StorageTemperatureReading
                {
                    Key = drive.Key,
                    Index = drive.Index,
                    Label = drive.Label,
                    TemperatureC = temperature,
                    Source = drive.Source
                });
                _readingIndex[drive.Key] = _readings.Count - 1;
                _snapshotDirty = true;
                return;
            }

            var previous = _readings[index];
            if (Math.Abs(previous.TemperatureC - temperature) > 0.001)
            {
                // Only a real change allocates a replacement record and rebuilds the snapshot.
                _readings[index] = new StorageTemperatureReading
                {
                    Key = drive.Key,
                    Index = drive.Index,
                    Label = drive.Label,
                    TemperatureC = temperature,
                    Source = drive.Source
                };
                _snapshotDirty = true;
            }
        }

        /// <summary>Test hook: forces the next Read() to run a full IOCTL pass immediately.</summary>
        internal void ResetPollThrottleForTests()
        {
            lock (_sync) _lastPollUtc = DateTime.MinValue;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                // An in-flight IOCTL pass holds no lock and works on its own drive snapshot;
                // its ReadTemperature sees a closed handle and leaves the published rows as-is.
                for (var i = 0; i < _drives.Count; i++) _drives[i].Handle.Dispose();
                _drives.Clear();
            }
        }

        /// <summary>Published readings are immutable; reuse the same snapshot until a value changes.</summary>
        private IReadOnlyList<StorageTemperatureReading> SnapshotReadings()
        {
            if (!_snapshotDirty) return _snapshot;
            var result = new StorageTemperatureReading[_readings.Count];
            for (var i = 0; i < _readings.Count; i++)
            {
                var reading = _readings[i];
                result[i] = new StorageTemperatureReading
                {
                    Key = reading.Key,
                    Index = reading.Index,
                    Label = reading.Label,
                    TemperatureC = reading.TemperatureC,
                    Source = reading.Source
                };
            }
            _snapshot = result;
            _snapshotDirty = false;
            return result;
        }

        /// <summary>
        /// Reads STORAGE_DEVICE_DESCRIPTOR once. VendorIdOffset is DWORD @12, ProductIdOffset @16
        /// and BusType @28. The seek-penalty property tells us not to poke a spinning disk.
        /// </summary>
        private static bool TryReadDescriptor(SafeFileHandle handle, out string label, out bool seekPenalty)
        {
            label = string.Empty;
            seekPenalty = HasSeekPenalty(handle);

            if (!TryQuery(handle, StorageDeviceProperty, PropertyStandardQuery, 8, out var header, out _) ||
                header.Length < 8)
                return false;

            var size = BitConverter.ToInt32(header, 4);
            if (size < 32 || size > 4096) return false;
            if (!TryQuery(handle, StorageDeviceProperty, PropertyStandardQuery, size, out var descriptor, out _) ||
                descriptor.Length < 32)
                return false;

            var vendor = ReadAscii(descriptor, BitConverter.ToInt32(descriptor, 12));
            var product = ReadAscii(descriptor, BitConverter.ToInt32(descriptor, 16));
            var model = $"{vendor} {product}".Trim();
            if (string.IsNullOrEmpty(model)) model = "Physical drive";

            var bus = BitConverter.ToInt32(descriptor, 28);
            var suffix = bus == BusTypeNvme ? "NVMe" :
                bus == BusTypeSata ? (seekPenalty ? "HDD" : "SATA SSD") :
                "Storage";
            label = $"{model} ({suffix})";
            return true;
        }

        private static string ReadAscii(byte[] buffer, int offset)
        {
            if (offset <= 0 || offset >= buffer.Length) return string.Empty;
            var end = offset;
            while (end < buffer.Length && buffer[end] != 0) end++;
            return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
        }

        /// <summary>TRUE means rotating media: never issue a temperature IOCTL to it.</summary>
        private static bool HasSeekPenalty(SafeFileHandle handle)
        {
            if (!TryQuery(handle, StorageDeviceSeekPenaltyProperty, PropertyStandardQuery, 8, out var header, out _))
                return false;
            if (header.Length < 8) return false;

            var size = BitConverter.ToInt32(header, 4);
            if (size < 9 || size > 4096) return false;
            if (!TryQuery(handle, StorageDeviceSeekPenaltyProperty, PropertyStandardQuery, size, out var data, out _) ||
                data.Length < 9)
                return false;

            // DEVICE_SEEK_PENALTY_DESCRIPTOR.IncursSeekPenalty is the BOOLEAN at offset 8.
            return data[8] != 0;
        }

        private static double ReadTemperature(SafeFileHandle handle)
        {
            if (handle.IsClosed || handle.IsInvalid) return double.NaN;
            if (!TryQuery(handle, StorageDeviceTemperatureProperty, PropertyStandardQuery, 8, out var header, out _) ||
                header.Length < 8)
                return double.NaN;

            var size = BitConverter.ToInt32(header, 4);
            if (size < 28 || size > 4096) return double.NaN;
            if (!TryQuery(handle, StorageDeviceTemperatureProperty, PropertyStandardQuery, size, out var data, out var returned) ||
                returned < 28 || data.Length < 28)
                return double.NaN;

            var count = BitConverter.ToUInt16(data, 12);
            if (count == 0) return double.NaN;

            // Descriptor header is 24 bytes; STORAGE_TEMPERATURE_INFO.Temperature is SHORT at +2.
            var temperature = BitConverter.ToInt16(data, 26);
            return temperature == short.MinValue || temperature < -273 ? double.NaN : temperature;
        }

        private static bool TryQuery(SafeFileHandle handle, int propertyId, int queryType, int outputSize,
            out byte[] data, out uint bytesReturned)
        {
            data = Array.Empty<byte>();
            bytesReturned = 0;
            if (handle == null || handle.IsInvalid || handle.IsClosed || outputSize <= 0) return false;

            var input = IntPtr.Zero;
            var output = IntPtr.Zero;
            try
            {
                // STORAGE_PROPERTY_QUERY is sizeof(DWORD) * 2 plus a trailing BYTE, padded to 12
                // bytes. Windows rejects an 8-byte input with ERROR_BAD_LENGTH.
                input = Marshal.AllocHGlobal(12);
                Marshal.WriteInt32(input, 0, propertyId);
                Marshal.WriteInt32(input, 4, queryType);
                Marshal.WriteInt32(input, 8, 0);
                output = Marshal.AllocHGlobal(outputSize);

                if (!DeviceIoControl(handle, IoctlStorageQueryProperty, input, 12, output,
                        (uint)outputSize, out bytesReturned, IntPtr.Zero))
                    return false;

                data = new byte[Math.Min(outputSize, (int)bytesReturned)];
                if (data.Length > 0) Marshal.Copy(output, data, 0, data.Length);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (input != IntPtr.Zero) Marshal.FreeHGlobal(input);
                if (output != IntPtr.Zero) Marshal.FreeHGlobal(output);
            }
        }

        private const uint FileReadAttributes = 0x00000080;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, IntPtr inBuffer,
            uint inBufferSize, IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

        private sealed class DriveEntry
        {
            public int Index { get; set; }
            public SafeFileHandle Handle { get; set; }
            public string Key { get; set; }
            public string Label { get; set; }
            public string Source { get; set; }
            public bool SkipTemperature { get; set; }
            public bool Supported { get; set; }
        }
    }
}
