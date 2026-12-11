namespace AWR7Plus.Services
{
    /// <summary>What the opt-in startup apply should do with the recorded TUNING profile.</summary>
    internal enum TuningStartupAction
    {
        /// <summary>Nothing to do: no opt-in, no profile, or the backend cannot serve it.</summary>
        Skip,
        /// <summary>Apply the profile; PawnIO is already enabled and ready.</summary>
        Apply,
        /// <summary>Switch PawnIO ON (the profile consents), then apply.</summary>
        EnablePawnIoThenApply
    }

    /// <summary>Outcome of <see cref="TuningStartupPolicy.Decide"/>: one action and one reason.</summary>
    internal readonly struct TuningStartupDecision
    {
        public TuningStartupDecision(TuningStartupAction action, string reason)
        {
            Action = action;
            Reason = reason ?? string.Empty;
        }

        public TuningStartupAction Action { get; }

        /// <summary>Human-readable explanation; always logged, shown in TUNING when opted in.</summary>
        public string Reason { get; }

        /// <summary>True when the profile must be written (with or without a prior enable).</summary>
        public bool ShouldApply => Action != TuningStartupAction.Skip;
    }

    /// <summary>
    /// Pure decision table for "Apply active tuning profile on startup". Free of WMI / service
    /// state, so the whole matrix is unit-testable without a driver or a window.
    /// </summary>
    internal static class TuningStartupPolicy
    {
        public static TuningStartupDecision Decide(
            bool applyOnStartup,
            string profileName,
            bool profileExists,
            bool profileAllowsPawnIo,
            bool pawnIoEnabled,
            bool backendReady,
            bool driverPresent)
        {
            if (!applyOnStartup)
                return new TuningStartupDecision(TuningStartupAction.Skip,
                    "Startup tuning profile apply skipped: the option is unchecked.");

            if (string.IsNullOrWhiteSpace(profileName))
                return new TuningStartupDecision(TuningStartupAction.Skip,
                    "Startup tuning profile apply skipped: no saved tuning profile is recorded.");

            if (!profileExists)
                return new TuningStartupDecision(TuningStartupAction.Skip,
                    $"Startup tuning profile apply skipped: profile \"{profileName}\" was not found.");

            if (!driverPresent)
                return new TuningStartupDecision(TuningStartupAction.Skip,
                    "Startup tuning profile apply skipped: PawnIO is not installed.");

            if (pawnIoEnabled)
            {
                return backendReady
                    ? new TuningStartupDecision(TuningStartupAction.Apply,
                        $"Startup: applying tuning profile \"{profileName}\".")
                    : new TuningStartupDecision(TuningStartupAction.Skip,
                        $"Startup tuning profile apply skipped: PawnIO is enabled but not ready for profile \"{profileName}\".");
            }

            if (!profileAllowsPawnIo)
                return new TuningStartupDecision(TuningStartupAction.Skip,
                    $"Startup tuning profile apply skipped: profile \"{profileName}\" sets AutoEnablePawnIo = false and PawnIO is OFF.");

            return new TuningStartupDecision(TuningStartupAction.EnablePawnIoThenApply,
                $"Startup: enabling PawnIO for tuning profile \"{profileName}\" (AutoEnablePawnIo).");
        }
    }
}
