using System;
using System.Globalization;
using System.IO;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Boot-loop guard for the opt-in startup tuning apply. A marker file records how many startups
    /// began writing the profile; it is deleted only after the machine survived
    /// <see cref="HealthyAfter"/> or the app exited gracefully. A crash or reset inside that window
    /// leaves the marker behind, so a profile that keeps taking the machine down is applied at most
    /// <see cref="MaxAttempts"/> times before the opt-in is switched off for safety.
    /// </summary>
    internal sealed class TuningStartupGuard
    {
        /// <summary>Startup writes allowed before the opt-in is disabled for safety.</summary>
        public const int MaxAttempts = 2;

        /// <summary>Uptime after the write that proves the profile is stable.</summary>
        public static readonly TimeSpan HealthyAfter = TimeSpan.FromSeconds(90);

        private readonly string _stateFile;

        public TuningStartupGuard(string moduleDirectory)
        {
            _stateFile = Path.Combine(moduleDirectory, ".startup-apply.state");
        }

        /// <summary>Path of the marker file (diagnostics and tests).</summary>
        public string StateFile => _stateFile;

        /// <summary>Startup applies recorded in the marker; 0 when it is missing or unreadable.</summary>
        public int Attempts
        {
            get
            {
                try
                {
                    if (!File.Exists(_stateFile)) return 0;
                    var text = File.ReadAllText(_stateFile).Trim();
                    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                        ? value
                        : 0;
                }
                catch
                {
                    return 0;
                }
            }
        }

        /// <summary>True when the startup apply already failed often enough to stand down.</summary>
        public bool LimitReached => Attempts >= MaxAttempts;

        /// <summary>Records one more startup apply attempt, before any MSR is written.</summary>
        public void RegisterAttempt()
        {
            try
            {
                var directory = Path.GetDirectoryName(_stateFile);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var next = Math.Min(Attempts + 1, MaxAttempts);
                File.WriteAllText(_stateFile, next.ToString(CultureInfo.InvariantCulture));
            }
            catch
            {
                // A marker that cannot be written must never block the opt-in apply.
            }
        }

        /// <summary>Deletes the marker: the machine proved stable or the app exited cleanly.</summary>
        public void MarkHealthy()
        {
            try
            {
                if (File.Exists(_stateFile)) File.Delete(_stateFile);
            }
            catch
            {
                // Best effort: a leftover marker only costs one skipped startup.
            }
        }
    }
}
