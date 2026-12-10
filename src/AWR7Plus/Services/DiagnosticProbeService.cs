using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Self-contained, read-only hardware probe bundle used by the MISC tab's EXPORT DIAGNOSTICS.
    ///
    /// It produces one timestamped .zip holding:
    ///   - the existing plain-text diagnostics report,
    ///   - a WMI / SMBIOS / PnP inventory (root\WMI + root\cimv2, read-only),
    ///   - raw ACPI DSDT / SSDT tables dumped through kernel32 GetSystemFirmwareTable and the
    ///     kernel ACPI registry cache (no external tool, no kernel driver).
    ///
    /// MSDM and SLIC (OEM Windows licensing) tables are strictly excluded, as are serial numbers
    /// and other identifying values, matching the existing diagnostics disclaimer.
    /// </summary>
    public sealed class DiagnosticProbeService
    {
        // 'ACPI' firmware table provider signature.
        private const uint AcpiProvider = 0x41435049;
        // 'DSDT' and 'SSDT' table identifiers in little-endian byte order.
        private const uint DsdtTableId = 0x54445344;
        private const uint SsdtTableId = 0x54445353;

        private readonly ILogService _log;

        public DiagnosticProbeService(ILogService log)
        {
            _log = log;
        }

        /// <summary>
        /// Pure, testable ACPI table filter: only DSDT and SSDT* are safe to collect. MSDM and
        /// SLIC (OEM Windows product key tables) and every other table are strictly excluded.
        /// </summary>
        public static bool IsSafeAcpiTable(string signature)
        {
            var s = (signature ?? string.Empty).Trim().ToUpperInvariant();
            if (s == "DSDT") return true;
            if (s.StartsWith("SSDT", StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>
        /// Builds and writes the diagnostic .zip. Returns the full path of the created archive,
        /// or null when the export failed. Runs on a background thread; never touches the UI.
        /// </summary>
        public string ExportBundle(string appDirectory, string diagnosticsReportText, string systemModel)
        {
            var directory = Path.Combine(appDirectory, "logs", "diagnostics");
            Directory.CreateDirectory(directory);

            var probeText = BuildWmiSmbiosProbe();
            var acpiTables = DumpAcpiTables();

            var modelPart = SanitizeFileName(systemModel);
            if (string.IsNullOrWhiteSpace(modelPart)) modelPart = "UnknownModel";
            var zipName = $"AWR7Plus_Diagnostics_{modelPart}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
            var zipPath = Path.Combine(directory, zipName);

            using (var stream = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteTextEntry(archive, "diagnostics.txt", diagnosticsReportText);
                WriteTextEntry(archive, "wmi_smbios_probe.txt", probeText);
                foreach (var table in acpiTables)
                    WriteBinaryEntry(archive, table.Name, table.Data);
                WriteTextEntry(archive, "EXCLUDED.txt",
                    "MSDM / SLIC OEM licensing tables and serial numbers were intentionally excluded from this bundle.\r\n");
            }

            return zipPath;
        }

        // ---------------------------------------------------------------------------------
        // Native ACPI firmware table dump (kernel32.dll, user-mode only).
        // ---------------------------------------------------------------------------------

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetSystemFirmwareTable(
            uint firmwareTableProviderSignature, uint firmwareTableID, [Out] byte[] firmwareTableBuffer, uint bufferSize);

        private readonly struct AcpiTableFile
        {
            public AcpiTableFile(string name, byte[] data) { Name = name; Data = data; }
            public string Name { get; }
            public byte[] Data { get; }
        }

        private IReadOnlyList<AcpiTableFile> DumpAcpiTables()
        {
            var result = new List<AcpiTableFile>();
            try
            {
                // EnumSystemFirmwareTables does not list DSDT, so read it explicitly by ID.
                var dsdt = ReadTable(DsdtTableId);
                if (dsdt != null && dsdt.Length > 0 && HasSignature(dsdt, "DSDT"))
                    result.Add(new AcpiTableFile("DSDT.aml", dsdt));
                else
                    _log?.Warn("DSDT table could not be read from firmware.");

                // GetSystemFirmwareTable('SSDT') always returns the first SSDT instance, which
                // produced duplicates. Read every distinct SSDT from the kernel's ACPI registry
                // cache (HKLM\HARDWARE\ACPI\SSDT) so each file holds a unique table.
                var ssdtTables = ReadSsdtTablesFromRegistry();
                if (ssdtTables.Count == 0)
                {
                    // Registry cache unavailable: fall back to the single SSPT the firmware API
                    // can return. Duplicates cannot occur because only one table is read.
                    var single = ReadTable(SsdtTableId);
                    if (single != null && single.Length > 0 && HasSignature(single, "SSDT"))
                        ssdtTables.Add(single);
                }

                var index = 0;
                foreach (var table in ssdtTables)
                    result.Add(new AcpiTableFile($"SSDT_{index++}.aml", table));
            }
            catch (Exception ex)
            {
                // The bundle is still produced without the AML files.
                _log?.Warn($"ACPI table dump failed: {ex.Message}");
            }
            return result;
        }

        /// <summary>
        /// Reads every distinct SSDT table from the Windows ACPI registry cache. The ACPI driver
        /// stores each table instance as a REG_BINARY value under HKLM\HARDWARE\ACPI\SSDT, which
        /// (unlike GetSystemFirmwareTable) exposes more than the first instance.
        /// </summary>
        private static List<byte[]> ReadSsdtTablesFromRegistry()
        {
            var tables = new List<byte[]>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                using var root = Registry.LocalMachine.OpenSubKey(@"HARDWARE\ACPI\SSDT");
                if (root != null) CollectSsdtValues(root, tables, seen);
            }
            catch
            {
                // Access to HKLM\HARDWARE may be denied in some environments; fall back upstream.
            }
            return tables;
        }

        private static void CollectSsdtValues(RegistryKey key, List<byte[]> tables, HashSet<string> seen)
        {
            foreach (var valueName in key.GetValueNames())
            {
                try
                {
                    if (key.GetValueKind(valueName) != RegistryValueKind.Binary) continue;
                    if (!(key.GetValue(valueName) is byte[] data) || data.Length == 0) continue;
                    if (!HasSignature(data, "SSDT")) continue;

                    // Deduplicate identical tables by content hash, never by name.
                    var hash = Convert.ToHexString(SHA256.HashData(data));
                    if (!seen.Add(hash)) continue;
                    tables.Add(data);
                }
                catch
                {
                    // Skip unreadable values; the rest of the tables are still collected.
                }
            }

            foreach (var subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(subName);
                    if (sub != null) CollectSsdtValues(sub, tables, seen);
                }
                catch
                {
                    // Skip inaccessible subkeys.
                }
            }
        }

        private static bool HasSignature(byte[] data, string signature)
        {
            if (data == null || data.Length < 4 || signature == null || signature.Length < 4) return false;
            for (var i = 0; i < 4; i++)
                if (data[i] != (byte)signature[i]) return false;
            return true;
        }

        private static byte[] ReadTable(uint tableId)
        {
            var size = GetSystemFirmwareTable(AcpiProvider, tableId, null, 0);
            if (size == 0) return null;

            var buffer = new byte[size];
            var written = GetSystemFirmwareTable(AcpiProvider, tableId, buffer, (uint)buffer.Length);
            if (written == 0 || written > buffer.Length) return null;
            if (written < buffer.Length) Array.Resize(ref buffer, (int)written);
            return buffer;
        }

        // ---------------------------------------------------------------------------------
        // WMI / SMBIOS / PnP inventory (root\WMI + root\cimv2, read-only).
        // ---------------------------------------------------------------------------------

        private string BuildWmiSmbiosProbe()
        {
            var sb = new StringBuilder();
            sb.AppendLine("========================================================================");
            sb.AppendLine($" {AppInfo.Name} v{AppInfo.FullVersion} - WMI / SMBIOS / PnP HARDWARE PROBE");
            sb.AppendLine($" Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine(" Read-only probe: no write opcode, no mode switch and no 0x00000201 is invoked.");
            sb.AppendLine(" MSDM / SLIC OEM licensing tables and serial numbers are never read or exported.");
            sb.AppendLine("========================================================================");
            sb.AppendLine();

            using var session = CimSession.Create(null);

            EnumerateFirmwareClasses(session, sb);
            ProbeAwccReadOnly(session, sb);

            sb.AppendLine();
            sb.AppendLine("=== SMBIOS (root\\cimv2) ===");
            foreach (var className in new[] { "Win32_ComputerSystem", "Win32_BaseBoard", "Win32_BIOS", "Win32_SystemEnclosure" })
                DumpClassInstances(session, @"root\cimv2", className, sb);

            sb.AppendLine();
            sb.AppendLine("=== PnP controllers (Win32_PnPEntity) ===");
            DumpPnP(session, sb);

            return sb.ToString();
        }

        /// <summary>Enumerates root\WMI classes whose names match Alienware/Dell/ACPI prefixes.</summary>
        private static void EnumerateFirmwareClasses(CimSession session, StringBuilder sb)
        {
            var prefixes = new[] { "AWCC", "WmiMonitor", "MSAcpi", "Dell", "Alienware" };
            sb.AppendLine("=== root\\WMI class enumeration (Alienware / Dell / ACPI) ===");
            try
            {
                var any = false;
                foreach (var cls in session.EnumerateClasses(@"root\WMI"))
                {
                    using (cls)
                    {
                        var name = cls.CimSystemProperties.ClassName ?? string.Empty;
                        var matches = false;
                        for (var i = 0; i < prefixes.Length; i++)
                            if (name.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase)) { matches = true; break; }
                        if (!matches) continue;
                        any = true;
                        DumpClass(cls, sb);
                    }
                }
                if (!any) sb.AppendLine("(no matching classes found)");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"(root\\WMI enumeration failed: {ex.Message})");
            }
        }

        private static void DumpClass(CimClass cls, StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine($"Class: {cls.CimSystemProperties.ClassName}");
            var methods = cls.CimClassMethods;
            if (methods.Count == 0)
            {
                sb.AppendLine("  (no methods)");
                return;
            }

            foreach (var method in methods)
            {
                sb.AppendLine($"  Method: {method.Name} (return {method.ReturnType})");
                foreach (var qualifier in method.Qualifiers)
                    sb.AppendLine($"    qualifier {qualifier.Name} = {FormatValue(qualifier.Value)}");
                foreach (var parameter in method.Parameters)
                {
                    var qualifiers = parameter.Qualifiers.Count > 0
                        ? " [" + string.Join(", ", parameter.Qualifiers.Select(q => $"{q.Name}={FormatValue(q.Value)}")) + "]"
                        : string.Empty;
                    sb.AppendLine($"    param {parameter.Name}: {parameter.CimType}{qualifiers}");
                }
            }
        }

        /// <summary>Read-only AWCC probing: only GetThermalInfo2 read opcodes are ever invoked.</summary>
        private static void ProbeAwccReadOnly(CimSession session, StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("=== AWCCWmiMethodFunction read-only probing ===");
            try
            {
                var instances = session.QueryInstances(@"root\WMI", "WQL",
                    $"SELECT * FROM {AppInfo.WmiClass} WHERE InstanceName LIKE '%AWCC%'");
                CimInstance found = null;
                foreach (var instance in instances)
                {
                    if (found == null) found = instance;
                    else instance.Dispose();
                }

                if (found == null)
                {
                    sb.AppendLine("AWCCWmiMethodFunction instance not found (monitor-only / unsupported).");
                    return;
                }

                using (found)
                {
                    sb.AppendLine($"Instance: {found.CimInstanceProperties["InstanceName"]?.Value ?? "?"}");
                    sb.AppendLine("Read-only GetThermalInfo2 samples:");
                    sb.AppendLine($"  topology (0x00000002)     -> {TryReadOnlyInvoke(session, found, 0x00000002u)}");
                    sb.AppendLine($"  pump status (0x00006407)  -> {TryReadOnlyInvoke(session, found, 0x00006407u)}");
                    sb.AppendLine($"  CPU/Amb1 temp (0x00000104) -> {TryReadOnlyInvoke(session, found, 0x00000104u)}");
                    sb.AppendLine($"  Amb2 temp (0x00000304)    -> {TryReadOnlyInvoke(session, found, 0x00000304u)}");
                    sb.AppendLine($"  GPU/System temp (0x00000604) -> {TryReadOnlyInvoke(session, found, 0x00000604u)}");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"AWCC read-only probe failed: {ex.Message}");
            }
        }

        private static string TryReadOnlyInvoke(CimSession session, CimInstance instance, uint arg)
        {
            try
            {
                using var parameters = new CimMethodParametersCollection();
                parameters.Add(CimMethodParameter.Create("arg2", arg, CimType.UInt32, CimFlags.None));
                using var result = session.InvokeMethod(instance, "GetThermalInfo2", parameters);
                var raw = result?.OutParameters?["argr"]?.Value;
                return raw == null ? "(no argr)" : $"0x{Convert.ToUInt32(raw):X8}";
            }
            catch (Exception ex)
            {
                return $"(invoke failed: {ex.Message})";
            }
        }

        private static readonly string[] SensitiveFields =
        {
            "SerialNumber", "IdentifyingNumber", "UUID", "SMBIOSAssetTag", "AssetTag"
        };

        // PII is shown as [REDACTED] rather than omitted so the bundle still documents which
        // properties were present. Win32_ComputerSystem carries the OS registered owner/user.
        private static readonly string[] RedactedFields =
        {
            "PrimaryOwnerName", "UserName"
        };

        private static void DumpClassInstances(CimSession session, string ns, string className, StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine($"--- {className} ---");
            try
            {
                var instances = session.QueryInstances(ns, "WQL", $"SELECT * FROM {className}");
                var any = false;
                foreach (var instance in instances)
                {
                    any = true;
                    using (instance)
                    {
                        foreach (var property in instance.CimInstanceProperties)
                        {
                            if (IsSensitive(property.Name)) continue;
                            if (IsRedacted(property.Name))
                            {
                                sb.AppendLine($"  {property.Name}: [REDACTED]");
                                continue;
                            }
                            var value = property.Value;
                            if (value == null || value is DBNull) continue;
                            var text = value is Array array ? $"[array of {array.Length}]" : value.ToString();
                            sb.AppendLine($"  {property.Name}: {text}");
                        }
                    }
                }
                if (!any) sb.AppendLine("  (no instances)");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  (query failed: {ex.Message})");
            }
        }

        private static bool IsSensitive(string propertyName)
        {
            for (var i = 0; i < SensitiveFields.Length; i++)
                if (string.Equals(propertyName, SensitiveFields[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static bool IsRedacted(string propertyName)
        {
            for (var i = 0; i < RedactedFields.Length; i++)
                if (string.Equals(propertyName, RedactedFields[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static void DumpPnP(CimSession session, StringBuilder sb)
        {
            try
            {
                var instances = session.QueryInstances(@"root\cimv2", "WQL",
                    "SELECT DeviceID, Name, Status FROM Win32_PnPEntity");
                var any = false;
                foreach (var instance in instances)
                {
                    using (instance)
                    {
                        var deviceId = instance.CimInstanceProperties["DeviceID"]?.Value?.ToString() ?? string.Empty;
                        if (!IsRelevantPnP(deviceId)) continue;
                        any = true;
                        var name = instance.CimInstanceProperties["Name"]?.Value?.ToString() ?? "(unnamed)";
                        var status = instance.CimInstanceProperties["Status"]?.Value?.ToString() ?? string.Empty;
                        sb.AppendLine($"  {deviceId,-48} {name} {(string.IsNullOrWhiteSpace(status) ? string.Empty : $"[{status}]")}".TrimEnd());
                    }
                }
                if (!any) sb.AppendLine("  (no matching PnP devices)");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  (query failed: {ex.Message})");
            }
        }

        /// <summary>ACPI, SMBus, I2C and Super I/O (PNP0C02) devices only.</summary>
        private static bool IsRelevantPnP(string deviceId)
        {
            var id = deviceId ?? string.Empty;
            if (id.StartsWith("ACPI\\", StringComparison.OrdinalIgnoreCase)) return true;
            if (id.IndexOf("PNP0C02", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (id.IndexOf("SMBUS", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (id.IndexOf("I2C", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (id.IndexOf("NCT6", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static string FormatValue(object value)
        {
            if (value == null) return "null";
            if (value is Array array) return $"[{string.Join(",", array.Cast<object>().Select(o => o?.ToString() ?? "null"))}]";
            return value.ToString();
        }

        private static void WriteTextEntry(ZipArchive archive, string name, string content)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content ?? string.Empty);
        }

        private static void WriteBinaryEntry(ZipArchive archive, string name, byte[] data)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(data, 0, data.Length);
        }

        private static string SanitizeFileName(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (var ch in value ?? string.Empty)
                sb.Append(Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch) ? '_' : ch);
            var result = sb.ToString().Trim('_');
            return string.IsNullOrWhiteSpace(result) ? "UnknownModel" : result;
        }
    }
}
