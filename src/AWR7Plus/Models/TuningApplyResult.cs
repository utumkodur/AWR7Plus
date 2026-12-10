using System.Collections.Generic;

namespace AWR7Plus.Models
{
    /// <summary>
    /// Stable TUNING section names shared by the apply / read bookkeeping, the operation status
    /// line, the user log and the unit tests.
    /// </summary>
    public static class TuningSection
    {
        public const string IaCoreVoltage = "IA core voltage";
        public const string RingVoltage = "Ring voltage";
        public const string GtVoltage = "GT voltage";
        public const string TurboRatios = "Turbo ratios";
        public const string RingRatio = "Ring ratio";
        public const string Avx2Offset = "AVX2 offset";
        public const string IccMax = "IccMax";
        public const string PowerLimits = "Power limits";
        public const string TccOffset = "TCC offset";
        public const string SpeedEpp = "SPEED EPP";
        public const string BdProchot = "BD PROCHOT";
    }

    /// <summary>
    /// Outcome of one TUNING hardware pass: which sections the CPU accepted, which it rejected
    /// and which could not be read. The view model records the result of every Write*/Read*
    /// call it makes, so a partially refused APPLY or READ is reported section by section
    /// instead of as a blanket "applied" / "refreshed".
    ///
    /// Sections the MSR module cannot reach are not part of a pass at all: they are never
    /// written or read, so they appear in none of these lists.
    /// </summary>
    public sealed class TuningApplyResult
    {
        public List<string> Written { get; } = new List<string>();
        public List<string> Rejected { get; } = new List<string>();

        /// <summary>
        /// Informational lines collected while a section was written, e.g. the value the hardware
        /// step really programmed when it differs from the typed one. Logged after the outcome.
        /// </summary>
        public List<string> Notes { get; } = new List<string>();

        /// <summary>True when every section that was attempted was accepted.</summary>
        public bool AllAttemptedWritten => Rejected.Count == 0;

        /// <summary>True when the CPU refused every write that was attempted.</summary>
        public bool NothingWritten => Written.Count == 0;

        /// <summary>Records one write attempt: ok = the backend reported success.</summary>
        public void Add(string section, bool ok)
        {
            if (ok) Written.Add(section);
            else Rejected.Add(section);
        }

        /// <summary>One readable sentence for the UI status line and the user log.</summary>
        public string DescribeApply()
        {
            if (NothingWritten)
                return "APPLY REJECTED - the CPU refused every write: " + Join(Rejected) + ".";
            if (!AllAttemptedWritten)
                return "PARTIALLY APPLIED - written: " + Join(Written) +
                       "; REJECTED by the CPU: " + Join(Rejected) + ".";
            return "APPLIED: " + Join(Written) + ".";
        }

        /// <summary>
        /// One readable sentence for READ FROM CPU. Sections listed in <paramref name="unread"/>
        /// could not be read and keep their previous editor values.
        /// </summary>
        public static string DescribeRead(IReadOnlyList<string> unread)
        {
            return unread == null || unread.Count == 0
                ? "READ FROM CPU: every section was refreshed."
                : "READ FROM CPU - could not read: " + Join(unread) +
                  "; these fields keep their previous values.";
        }

        private static string Join(IReadOnlyList<string> items)
            => items == null || items.Count == 0 ? "none" : string.Join(", ", items);
    }
}
