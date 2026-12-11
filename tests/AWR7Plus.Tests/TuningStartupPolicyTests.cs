using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// The startup apply is a pure decision: opt-in checkbox, recorded profile, profile consent,
    /// driver presence and backend readiness. Every branch must name a reason and never apply
    /// without a profile.
    /// </summary>
    public sealed class TuningStartupPolicyTests
    {
        private static TuningStartupDecision Decide(
            bool applyOnStartup = true,
            string profileName = "alpha",
            bool profileExists = true,
            bool profileAllowsPawnIo = true,
            bool pawnIoEnabled = false,
            bool backendReady = false,
            bool driverPresent = true)
            => TuningStartupPolicy.Decide(applyOnStartup, profileName, profileExists,
                profileAllowsPawnIo, pawnIoEnabled, backendReady, driverPresent);

        [Fact]
        public void OptInUnchecked_SkipsWithInfoReason()
        {
            var decision = Decide(applyOnStartup: false);

            Assert.Equal(TuningStartupAction.Skip, decision.Action);
            Assert.False(decision.ShouldApply);
            Assert.Contains("unchecked", decision.Reason);
        }

        [Fact]
        public void NoRecordedProfile_Skips()
        {
            var decision = Decide(profileName: "   ");

            Assert.Equal(TuningStartupAction.Skip, decision.Action);
            Assert.Contains("no saved tuning profile", decision.Reason);
        }

        [Fact]
        public void MissingProfileFile_SkipsAndNamesIt()
        {
            var decision = Decide(profileName: "ghost", profileExists: false);

            Assert.Equal(TuningStartupAction.Skip, decision.Action);
            Assert.Contains("ghost", decision.Reason);
            Assert.Contains("not found", decision.Reason);
        }

        [Fact]
        public void DriverMissing_Skips()
        {
            var decision = Decide(driverPresent: false);

            Assert.Equal(TuningStartupAction.Skip, decision.Action);
            Assert.Contains("not installed", decision.Reason);
        }

        [Fact]
        public void EnabledAndReady_Applies()
        {
            var decision = Decide(pawnIoEnabled: true, backendReady: true);

            Assert.Equal(TuningStartupAction.Apply, decision.Action);
            Assert.True(decision.ShouldApply);
            Assert.Contains("applying tuning profile", decision.Reason);
        }

        [Fact]
        public void EnabledButNotReady_Skips()
        {
            var decision = Decide(pawnIoEnabled: true, backendReady: false);

            Assert.Equal(TuningStartupAction.Skip, decision.Action);
            Assert.Contains("enabled but not ready", decision.Reason);
        }

        [Fact]
        public void ProfileOptsOut_KeepsTheDriverClosed()
        {
            var decision = Decide(profileAllowsPawnIo: false);

            Assert.Equal(TuningStartupAction.Skip, decision.Action);
            Assert.Contains("AutoEnablePawnIo = false", decision.Reason);
        }

        [Fact]
        public void ProfileConsents_EnablesTheDriverFirst()
        {
            var decision = Decide();

            Assert.Equal(TuningStartupAction.EnablePawnIoThenApply, decision.Action);
            Assert.True(decision.ShouldApply);
            Assert.Contains("enabling PawnIO", decision.Reason);
        }

        [Fact]
        public void EveryDecisionCarriesAReason()
        {
            Assert.False(string.IsNullOrWhiteSpace(Decide(applyOnStartup: false).Reason));
            Assert.False(string.IsNullOrWhiteSpace(Decide(profileName: "").Reason));
            Assert.False(string.IsNullOrWhiteSpace(Decide(profileExists: false).Reason));
            Assert.False(string.IsNullOrWhiteSpace(Decide(driverPresent: false).Reason));
            Assert.False(string.IsNullOrWhiteSpace(Decide(pawnIoEnabled: true, backendReady: true).Reason));
            Assert.False(string.IsNullOrWhiteSpace(Decide(pawnIoEnabled: true).Reason));
            Assert.False(string.IsNullOrWhiteSpace(Decide(profileAllowsPawnIo: false).Reason));
            Assert.False(string.IsNullOrWhiteSpace(Decide().Reason));
        }

        [Fact]
        public void ViewModel_SurfacesASkippedStartupApply()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.ReportStartupApplySkipped("Startup tuning profile apply skipped: PawnIO is not installed.");

            Assert.True(vm.HasOperationStatus);
            Assert.True(vm.OperationStatusIsError);
            Assert.Contains("PawnIO is not installed", vm.OperationStatusText);
        }

        [Fact]
        public void ViewModel_IgnoresAnEmptySkipReason()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.ReportStartupApplySkipped(string.Empty);

            Assert.False(vm.HasOperationStatus);
        }
    }
}
