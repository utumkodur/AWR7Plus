using System;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Autostart via Scheduled Task at logon with highest privileges (no UAC prompt at logon),
    /// with an HKLM Run fallback for any user. Nothing is installed; only an entry is created.
    /// Every schtasks.exe spawn runs asynchronously so the UI thread never waits on it.
    /// </summary>
    public sealed class AutostartService : IAutostartService
    {
        private const string TaskName = "AWR7+ Autostart";
        private const string RunKeyName = "AWR7+";

        /// <summary>Launch flag used by scheduler/Run entries so only autostart goes straight to tray.</summary>
        public const string TrayArgument = "--tray";
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private readonly string _exePath;
        private readonly ILogService _log;
        private string _method = "not enabled";
        private bool _enabled;

        public AutostartService(string executablePath, ILogService log)
        {
            _exePath = executablePath;
            _log = log;
            // Startup keeps this one synchronous query: MISC reads IsEnabled right after
            // construction, so the initial toggle state must already be correct. Every later
            // schtasks.exe call from the UI goes through the async members instead.
            RefreshAsync().GetAwaiter().GetResult();
        }

        /// <summary>Re-reads both registration methods; the task may be changed outside AWR7+.</summary>
        public async Task RefreshAsync()
        {
            _enabled = await TaskExistsAsync().ConfigureAwait(false);
            if (_enabled) _method = "Task Scheduler (ONLOGON, highest privileges)";
            else if (RegistryRunValue() != null)
            {
                _enabled = true;
                _method = "HKLM Run key (all users)";
            }
            else _method = "not enabled";
        }

        public bool IsEnabled => _enabled;
        public string Details => IsEnabled ? _method : "not enabled";

        public async Task EnableAsync()
        {
            // The flag is part of the launch command: only scheduled/Run launches go straight to tray.
            var tr = $"/TR \"\\\"{_exePath}\\\" {TrayArgument}\"";
            var args = $"/Create /TN \"{TaskName}\" {tr} /SC ONLOGON /RL HIGHEST /F";
            var result = await RunSchTasksAsync(args).ConfigureAwait(false);
            if (result.Success)
            {
                _method = "Task Scheduler (ONLOGON, highest privileges, --tray)";
                _enabled = true;
                _log.User("Autostart enabled: " + _method);
                return;
            }

            _log.User($"Task Scheduler registration failed ({result.Output}); falling back to HKLM Run.");
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(RunKeyPath, writable: true)
                                ?? Registry.LocalMachine.CreateSubKey(RunKeyPath);
                key?.SetValue(RunKeyName, $"\"{_exePath}\" {TrayArgument}", RegistryValueKind.String);
                _method = "HKLM Run key (all users, --tray)";
                _enabled = true;
                _log.User("Autostart enabled: " + _method);
            }
            catch (Exception ex)
            {
                _log.User($"Autostart could not be enabled: {ex.Message}");
            }
        }

        public async Task DisableAsync()
        {
            var result = await RunSchTasksAsync($"/Delete /TN \"{TaskName}\" /F").ConfigureAwait(false);
            // Same short-circuit as the synchronous original: the extra /Query only runs
            // when the delete itself failed.
            var removed = result.Success || !await TaskExistsAsync().ConfigureAwait(false);
            _log.User(removed ? "Autostart task removed." : $"Task removal note: {result.Output}");
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(RunKeyPath, writable: true);
                key?.DeleteValue(RunKeyName, throwOnMissingValue: false);
            }
            catch (Exception ex) { _log.User($"HKLM Run cleanup note: {ex.Message}"); }
            _method = "not enabled";
            _enabled = false;
        }

        private static async Task<bool> TaskExistsAsync()
        {
            var result = await RunSchTasksAsync($"/Query /TN \"{TaskName}\"").ConfigureAwait(false);
            return result.Success;
        }

        private static string RegistryRunValue()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(RunKeyPath);
                return key?.GetValue(RunKeyName) as string;
            }
            catch { return null; }
        }

        /// <summary>
        /// One schtasks.exe call. Both redirected pipes drain concurrently: a filled stderr
        /// buffer would otherwise deadlock a sequential reader while the process keeps
        /// writing stdout. When awaited from the UI thread the continuation stays free.
        /// </summary>
        private static async Task<(bool Success, string Output)> RunSchTasksAsync(string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                using var process = Process.Start(psi);
                if (process == null) return (false, string.Empty);
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
                process.WaitForExit(5000);
                return (process.ExitCode == 0, output.Trim());
            }
            catch (Exception ex) { return (false, ex.Message); }
        }
    }
}
