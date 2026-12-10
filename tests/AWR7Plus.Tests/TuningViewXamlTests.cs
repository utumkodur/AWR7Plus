using System;
using System.IO;
using System.Linq;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless TUNING view-model / profile tests. The STA XAML load test for TuningView lives
    /// in ThermalsViewXamlTests because WPF allows exactly one Application per AppDomain, so the
    /// real App.xaml DataTemplate is exercised there (both IsPawnIoReady states, 1200x760 and
    /// 1920x1080). These tests need no dispatcher, driver or window.
    /// </summary>
    public sealed class TuningViewXamlTests
    {
        [Fact]
        public void TuningProfile_Normalize_ClampsEveryOutOfRangeValue()
        {
            var profile = new TuningProfile
            {
                IaCoreOffsetMv = 999,     // -> 100
                RingOffsetMv = -999,      // -> -250
                GtOffsetMv = 999,         // -> 50
                IccMaxA = 0,              // -> 50
                Pl1W = 999,               // -> 250
                Pl2W = 999,               // -> 300
                TauSec = 0,               // -> 1
                Epp = 999,                // -> 255
                Avx2NegativeOffset = 99,  // -> 31
                TccActivationOffset = 99, // -> 15 (4-bit field, MSR 0x1A2 bits 27:24)
                TurboRatios = new[] { 0, 99, 8, 53, 0, 0 },
                RingMaxRatio = 99,        // -> 53
                RingMinRatio = 0          // -> 8
            };
            TuningProfile.Normalize(profile);

            Assert.Equal(100.0, profile.IaCoreOffsetMv);
            Assert.Equal(-250.0, profile.RingOffsetMv);
            Assert.Equal(50.0, profile.GtOffsetMv);
            Assert.Equal(50.0, profile.IccMaxA);
            Assert.Equal(250.0, profile.Pl1W);
            Assert.Equal(300.0, profile.Pl2W);
            Assert.Equal(1, profile.TauSec);
            Assert.Equal(255, profile.Epp);
            Assert.Equal(31, profile.Avx2NegativeOffset);
            Assert.Equal(15, profile.TccActivationOffset);
            Assert.Equal(new[] { 8, 53, 8, 53, 8, 8 }, profile.TurboRatios);
            Assert.Equal(53, profile.RingMaxRatio);
            Assert.Equal(8, profile.RingMinRatio);
        }

        [Fact]
        public void TuningViewModel_EditMarksDirty_AndDiscardRevertsToBaseline()
        {
            var pawn = new FakePawnIoOcService { IsReady = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            Assert.Equal("TUNING", vm.Title);
            Assert.False(vm.HasPendingChanges);

            vm.IaCoreOffsetMv = -80;
            Assert.True(vm.HasPendingChanges);
            Assert.Equal(-80.0, vm.IaCoreOffsetMv);

            vm.RejectChanges();
            Assert.False(vm.HasPendingChanges);
            Assert.Equal(0.0, vm.IaCoreOffsetMv);
        }

        [Fact]
        public void TuningViewModel_Accept_ClearsPendingWithoutLosingValues()
        {
            var pawn = new FakePawnIoOcService { IsReady = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.RingMaxRatio = 50;
            vm.AcceptChanges();

            Assert.False(vm.HasPendingChanges);
            Assert.Equal(50, vm.RingMaxRatio);

            // A later discard returns to the accepted state, not the constructor default.
            vm.RingMaxRatio = 51;
            vm.RejectChanges();
            Assert.Equal(50, vm.RingMaxRatio);
        }

        [Fact]
        public void TuningViewModel_ApplyNow_SetsResumeFlagOnlyWhenReady()
        {
            var pawn = new FakePawnIoOcService { IsReady = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            vm.ReapplyOnResume = true;
            vm.ApplyNowCommand.Execute(null);
            Assert.True(pawn.AutoReapplyOnResume);
        }

        [Fact]
        public void TuningViewModel_ApplyNow_NoOpWhenNotReady()
        {
            var pawn = new FakePawnIoOcService { IsReady = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            vm.ReapplyOnResume = true;
            vm.ApplyNowCommand.Execute(null);
            Assert.False(pawn.AutoReapplyOnResume);
        }

        [Fact]
        public void TuningViewModel_StartupApplyOptIn_PersistsToSettings()
        {
            var settings = new AppSettings();
            var pawn = new FakePawnIoOcService { IsReady = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog(), settings);

            Assert.False(vm.ApplyTuningProfileOnStartup);

            var raised = false;
            vm.SettingsChanged += (_, _) => raised = true;
            vm.ApplyTuningProfileOnStartup = true;

            Assert.True(settings.ApplyTuningProfileOnStartup);
            Assert.True(raised);
        }

        [Fact]
        public void TuningViewModel_SaveAndLoadProfile_RoundTripsThroughProfileStore()
        {
            var directory = Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));
            var store = new ProfileStore(directory, "tuning");
            var pawn = new FakePawnIoOcService { IsReady = true };
            using var vm = new TuningViewModel(pawn, store, new FakeLog());

            vm.IaCoreOffsetMv = -75;
            vm.TurboRatio1 = 50;
            vm.TccActivationOffset = 8;
            vm.FivrMode = FivrMode.StaticOverride;
            vm.ProfileName = "MyTune";
            vm.SaveProfileCommand.Execute(null);

            Assert.Contains("MyTune", store.List());
            var loaded = store.Load<TuningProfile>("MyTune");
            Assert.NotNull(loaded);
            Assert.Equal(-75.0, loaded.IaCoreOffsetMv);
            Assert.Equal(50, loaded.TurboRatios[0]);
            Assert.Equal(8, loaded.TccActivationOffset);
            Assert.Equal(FivrMode.StaticOverride, loaded.FivrMode);
        }

        // ---- TCC Activation Offset (MSR 0x1A2 bits 27:24) -----------------------------------

        [Fact]
        public void TuningProfile_TccActivationOffset_DefaultsToZero_AndRangeMatchesTheService()
        {
            // RESET DEFAULTS and a fresh profile keep the factory throttle point (offset 0).
            Assert.Equal(0, new TuningProfile().TccActivationOffset);
            Assert.Equal(0, TuningProfile.CreateDefaults().TccActivationOffset);
            Assert.Equal(PawnIoOcService.MinTccActivationOffset, TuningProfile.MinTccActivationOffset);
            Assert.Equal(PawnIoOcService.MaxTccActivationOffset, TuningProfile.MaxTccActivationOffset);
            Assert.Equal(15, TuningProfile.MaxTccActivationOffset);
        }

        [Fact]
        public void TuningProfile_JsonWithoutTheTccOffsetField_LoadsAsZero()
        {
            // A profile saved before the field existed must load unchanged.
            const string legacy = "{\"Name\":\"legacy\",\"Pl1W\":95,\"TauSec\":28}";
            var profile = System.Text.Json.JsonSerializer.Deserialize<TuningProfile>(legacy, AppSettings.JsonOptions);

            Assert.NotNull(profile);
            Assert.Equal(0, profile.TccActivationOffset);
            Assert.Equal(95.0, profile.Pl1W);
        }

        [Fact]
        public void TuningViewModel_TccActivationOffset_ClampsToTheField_MarksDirty_AndDiscardReverts()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, TjMaxC = 100 };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.TccActivationOffset = 40;
            Assert.Equal(15, vm.TccActivationOffset);
            vm.TccActivationOffset = -2;
            Assert.Equal(0, vm.TccActivationOffset);
            Assert.True(vm.HasPendingChanges);

            vm.TccActivationOffset = 10;
            vm.RejectChanges();
            Assert.Equal(0, vm.TccActivationOffset);
            Assert.False(vm.HasPendingChanges);
        }

        [Fact]
        public void TuningViewModel_ResetDefaults_ClearsTheTccOffset()
        {
            var pawn = new FakePawnIoOcService { IsReady = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.TccActivationOffset = 9;
            vm.ResetDefaultsCommand.Execute(null);

            Assert.Equal(0, vm.TccActivationOffset);
            Assert.True(vm.HasPendingChanges);
        }

        [Fact]
        public void TuningViewModel_TjMaxLimitText_FollowsTheOffsetShownInTheEditor()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, TjMaxC = 100 };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            Assert.Equal("TJ MAX LIMIT: 100 °C (offset 0 °C)", vm.TjMaxLimitText);

            vm.TccActivationOffset = 10;

            Assert.Equal("TJ MAX LIMIT: 90 °C (offset 10 °C)", vm.TjMaxLimitText);
        }

        [Fact]
        public void TuningViewModel_TccOffset_IsWrittenAndReadWhileSupported()
        {
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, WritesSucceed = true, ReadsSucceed = true, TccActivationOffsetValue = 7
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.TccActivationOffset = 12;
            vm.ApplyNowCommand.Execute(null);
            Assert.Contains(TuningSection.TccOffset, pawn.WriteCalls);
            Assert.Contains(TuningSection.TccOffset, vm.OperationStatusText);
            Assert.False(vm.OperationStatusIsError);

            vm.ReadFromCpuCommand.Execute(null);
            Assert.Contains(TuningSection.TccOffset, pawn.ReadCalls);
            Assert.Equal(7, vm.TccActivationOffset);
            Assert.False(vm.OperationStatusIsError);
        }

        [Fact]
        public void TuningViewModel_TccOffset_ARefusedWriteIsReportedLikeEveryOtherSection()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            pawn.WriteResultSelector = section => section != TuningSection.TccOffset;
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.TccActivationOffset = 12;
            vm.ApplyNowCommand.Execute(null);

            Assert.True(vm.OperationStatusIsError);
            Assert.Contains("PARTIALLY APPLIED", vm.OperationStatusText);
            Assert.Contains("REJECTED by the CPU: TCC offset", vm.OperationStatusText);
        }

        [Fact]
        public void TuningViewModel_TccOffset_Unsupported_IsInertAndLeftOutOfApplyAndRead()
        {
            // A module with a read-only MSR 0x1A2 (IntelMSR.bin before 0.2.12): the control shows
            // N/A, edits are ignored and the section takes no part in APPLY / READ at all.
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, WritesSucceed = true, ReadsSucceed = true,
                SupportsTccActivationOffset = false, TccActivationOffsetC = 0
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            Assert.True(vm.IsTccOffsetUnsupported);
            Assert.Equal("TCC OFFSET: N/A - MSR 0x1A2 cannot be written here (module allow-list or firmware lock)",
                vm.TccOffsetUnsupportedNote);
            Assert.Equal("TJ MAX LIMIT: N/A", vm.TjMaxLimitText);
            Assert.Contains("never applied", TuningViewModel.TccOffsetUnsupportedToolTip);

            vm.TccActivationOffset = 10;
            Assert.Equal(0, vm.TccActivationOffset);
            Assert.False(vm.HasPendingChanges);

            vm.ApplyNowCommand.Execute(null);
            vm.ReadFromCpuCommand.Execute(null);
            Assert.DoesNotContain(TuningSection.TccOffset, pawn.WriteCalls);
            Assert.DoesNotContain(TuningSection.TccOffset, pawn.ReadCalls);
            Assert.DoesNotContain(TuningSection.TccOffset, vm.OperationStatusText);
            Assert.False(vm.OperationStatusIsError);
        }

        [Theory]
        [InlineData(false, 0.0, "TCC OFFSET: N/A - PawnIO backend is not ready")]
        [InlineData(true, double.NaN, "TCC OFFSET: N/A - IntelMSR.bin (this module) does not expose MSR 0x1A2")]
        public void TuningViewModel_TccOffset_NoteNamesWhyTheControlIsUnavailable(
            bool ready, double offsetC, string expected)
        {
            var pawn = new FakePawnIoOcService
            {
                IsReady = ready, SupportsTccActivationOffset = false, TccActivationOffsetC = offsetC
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            Assert.Equal(expected, vm.TccOffsetUnsupportedNote);
            Assert.True(vm.IsTccOffsetUnsupported);
        }

        [Fact]
        public void TuningViewModel_TccOffsetToolTip_FollowsTheSupportedState_AndNotifiesOnRefresh()
        {
            // Regression: TccOffsetToolTip used to be a const, which the {Binding} in TuningView.xaml can
            // never resolve, so the TCC OFFSET controls had no tooltip at all.
            var pawn = new FakePawnIoOcService { IsReady = true, SupportsTccActivationOffset = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            Assert.Equal(TuningViewModel.TccOffsetSupportedToolTip, vm.TccOffsetToolTip);

            // The register becomes unwritable (refused write, re-detected module): the next telemetry pass
            // swaps the text and tells the bindings about it.
            pawn.SupportsTccActivationOffset = false;
            var raised = false;
            vm.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(TuningViewModel.TccOffsetToolTip);
            vm.RefreshTelemetryForTests();

            Assert.True(raised, "A changed TCC OFFSET support state must raise TccOffsetToolTip.");
            Assert.Equal(TuningViewModel.TccOffsetUnsupportedToolTip, vm.TccOffsetToolTip);

            // The unsupported text stays a compile-time constant for the tests that quote it.
            Assert.True(typeof(TuningViewModel).GetField(nameof(TuningViewModel.TccOffsetUnsupportedToolTip))?.IsLiteral);
        }

        // ---- Limit badges: active vs latched (sticky) + CLEAR -------------------------------

        [Fact]
        public void TuningViewModel_LimitBadges_AreBrightWhileActive_AndDimWhenOnlyLatched()
        {
            var pawn = new FakePawnIoOcService { IsReady = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            // Neutral: nothing active, nothing latched.
            Assert.False(vm.ThermalThrottling);
            Assert.False(vm.ThermalSticky);
            Assert.False(vm.PowerLimitSticky);
            Assert.False(vm.CurrentLimitSticky);
            Assert.Equal(TuningViewModel.ThermalNeutralToolTip, vm.ThermalToolTip);
            Assert.Equal(TuningViewModel.PowerLimitNeutralToolTip, vm.PowerLimitToolTip);
            Assert.Equal(TuningViewModel.CurrentLimitNeutralToolTip, vm.CurrentLimitToolTip);

            // Core PL1 active now; core thermal and ring VR TDC latched earlier, not active.
            const ulong corePl1Active = 1UL << 10;                                   // bit 10 = PL1 status
            const ulong coreThermalLatched = 1UL << 17;                               // bit 17 = THERMAL log
            const ulong ringVrTdcLatched = 1UL << 23;                                 // bit 23 = VR TDC log
            pawn.Limits = PawnIoOcService.ClassifyThrottleLimits(corePl1Active | coreThermalLatched, ringVrTdcLatched, null);
            vm.RefreshTelemetryForTests();

            Assert.True(vm.PowerLimitThrottling);
            Assert.False(vm.PowerLimitSticky);
            Assert.Equal(TuningViewModel.PowerLimitActiveToolTip, vm.PowerLimitToolTip);

            Assert.False(vm.ThermalThrottling);
            Assert.True(vm.ThermalSticky);
            Assert.Equal("No thermal limit is active right now. Latched since the last CLEAR: core thermal.",
                vm.ThermalToolTip);

            Assert.False(vm.CurrentLimitThrottling);
            Assert.True(vm.CurrentLimitSticky);
            Assert.Equal("No current / EDP limit is active right now. Latched since the last CLEAR: ring VR TDC.",
                vm.CurrentLimitToolTip);

            // The tooltip names every latched limit of a badge, core and ring apart.
            const ulong ringPl2Latched = 1UL << 27;                                   // bit 27 = PL2 log
            pawn.Limits = PawnIoOcService.ClassifyThrottleLimits(coreThermalLatched, ringPl2Latched | ringVrTdcLatched, null);
            vm.RefreshTelemetryForTests();
            Assert.False(vm.PowerLimitThrottling);
            Assert.True(vm.PowerLimitSticky);
            Assert.Equal("No power limit is active right now. Latched since the last CLEAR: ring PL2.",
                vm.PowerLimitToolTip);
        }

        [Fact]
        public void TuningViewModel_LimitBadges_BackendNotReady_AreNeutralAndNeverAskTheBackend()
        {
            var pawn = new FakePawnIoOcService
            {
                IsReady = false,
                Limits = PawnIoOcService.ClassifyThrottleLimits(1UL << 10, null, null)
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.RefreshTelemetryForTests();

            Assert.False(vm.PowerLimitThrottling);
            Assert.False(vm.PowerLimitSticky);
            Assert.Equal(TuningViewModel.PowerLimitNeutralToolTip, vm.PowerLimitToolTip);
            Assert.Equal(0, pawn.ThrottleFlagCalls);
        }

        [Theory]
        [InlineData(ThrottleLogClearResult.NothingLatched, "Throttle limit logs: nothing was latched.")]
        [InlineData(ThrottleLogClearResult.HardwareCleared, "Throttle limit logs cleared in the hardware.")]
        [InlineData(ThrottleLogClearResult.SoftwareBaseline,
            "Throttle limit logs hidden by a software baseline (the module refuses the MSR write), so a new limit hit will show up again.")]
        public void TuningViewModel_ClearThrottleLogs_ReportsTheOutcomeInTheUserLog(ThrottleLogClearResult result, string expected)
        {
            var pawn = new FakePawnIoOcService { IsReady = true, ClearResult = result };
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);
            Assert.True(vm.CanClearThrottleLogs);
            var passesBefore = pawn.ThrottleFlagCalls;

            vm.ClearThrottleLogsCommand.Execute(null);

            Assert.Equal(1, pawn.ClearThrottleLogCalls);
            Assert.Equal(expected, Assert.Single(log.Users));
            // The badges are refreshed right after the clear instead of waiting for the next tick.
            Assert.Equal(passesBefore + 1, pawn.ThrottleFlagCalls);
        }

        [Fact]
        public void TuningViewModel_ClearThrottleLogs_BackendNotReady_IsASafeNoOp()
        {
            var pawn = new FakePawnIoOcService { IsReady = false };
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);
            Assert.False(vm.CanClearThrottleLogs);

            vm.ClearThrottleLogsCommand.Execute(null);

            Assert.Equal(0, pawn.ClearThrottleLogCalls);
            Assert.Contains(log.Users, m => m.Contains("not cleared"));
        }

        [Fact]
        public void TuningViewModel_ClearThrottleLogs_AFailingBackendNeverThrowsIntoTheUi()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, ThrowOnClearThrottleLogs = true };
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);

            vm.ClearThrottleLogsCommand.Execute(null);

            Assert.Contains(log.Warnings, m => m.Contains("could not be cleared"));
            Assert.Empty(log.Users);
        }

        // ---- Defaults -----------------------------------------------------------------------

        [Fact]
        public void TuningProfile_Avx2OffsetRange_CoversTheWholeFiveBitField()
        {
            // AVX2 sits in OC Mailbox data bits [9:5]: 0..31, matching PawnIoOcService.
            Assert.Equal(0, TuningProfile.MinAvx2Offset);
            Assert.Equal(PawnIoOcService.MaxAvx2Offset, TuningProfile.MaxAvx2Offset);
            Assert.Equal(31, TuningProfile.MaxAvx2Offset);
        }

        [Fact]
        public void TuningViewModel_Avx2Offset_ClampsToTheProfileRange()
        {
            var pawn = new FakePawnIoOcService { IsReady = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.Avx2Offset = 40;
            Assert.Equal(31, vm.Avx2Offset);
            vm.Avx2Offset = -3;
            Assert.Equal(0, vm.Avx2Offset);
        }

        [Fact]
        public void TuningProfile_DefaultIccMax_IsTheFieldMaximumNotTheOldThrottlingValue()
        {
            // The old 100 A default sat far below the stock limit of 6-core parts and caused
            // premature EDP throttling; RESET DEFAULTS must never throttle below stock again.
            Assert.Equal(255.75, TuningProfile.DefaultIccMaxA);
            Assert.Equal(TuningProfile.MaxIccMaxA, TuningProfile.DefaultIccMaxA);
            Assert.Equal(TuningProfile.DefaultIccMaxA, TuningProfile.CreateDefaults().IccMaxA);
            Assert.Equal(TuningProfile.DefaultIccMaxA, new TuningProfile().IccMaxA);
        }

        [Fact]
        public void TuningViewModel_FreshEditor_StartsAtDefaultIccMax()
        {
            var pawn = new FakePawnIoOcService { IsReady = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            Assert.Equal(TuningProfile.DefaultIccMaxA, vm.IccMaxA);
        }

        // ---- OC LOCK: unknown is never presented as unlocked ---------------------------------

        [Fact]
        public void TuningViewModel_OcLock_ShowsNotAvailableWhenTheLockCannotBeVerified()
        {
            var unknown = new FakePawnIoOcService { IsReady = true, IsOverclockingLockKnown = false };
            using (var vm = new TuningViewModel(unknown, new FakeProfileStore(), new FakeLog()))
            {
                Assert.Equal("N/A", vm.OcLockText);
                Assert.Equal(TuningViewModel.OcLockUnknownToolTip, vm.OcLockToolTip);
            }

            var known = new FakePawnIoOcService { IsReady = true, IsOverclockingLockKnown = true };
            using (var vm = new TuningViewModel(known, new FakeProfileStore(), new FakeLog()))
                Assert.Equal("UNLOCKED", vm.OcLockText);

            var locked = new FakePawnIoOcService
                { IsReady = true, IsOverclockingLockKnown = true, IsOverclockingLocked = true };
            using (var vm = new TuningViewModel(locked, new FakeProfileStore(), new FakeLog()))
            {
                Assert.Equal("LOCKED", vm.OcLockText);
                Assert.Equal(TuningViewModel.OcLockKnownToolTip, vm.OcLockToolTip);
            }
        }

        // ---- APPLY NOW: every write result is checked and reported -------------------------

        [Fact]
        public void TuningViewModel_ApplyNow_AllWritesAccepted_ReportsApplied()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);

            vm.ApplyNowCommand.Execute(null);

            Assert.StartsWith("APPLIED:", vm.OperationStatusText);
            Assert.False(vm.OperationStatusIsError);
            Assert.Contains(log.Users, m => m == "TUNING values applied to the CPU.");
        }

        [Fact]
        public void TuningViewModel_ApplyNow_ReportsRejectedSectionsInsteadOfClaimingSuccess()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            pawn.WriteResultSelector = section =>
                section != TuningSection.Avx2Offset && section != TuningSection.IccMax;
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);

            vm.ApplyNowCommand.Execute(null);

            Assert.True(vm.HasOperationStatus);
            Assert.True(vm.OperationStatusIsError);
            Assert.Contains("PARTIALLY APPLIED", vm.OperationStatusText);
            Assert.Contains("written: IA core voltage", vm.OperationStatusText);
            Assert.Contains("REJECTED by the CPU: AVX2 offset, IccMax", vm.OperationStatusText);

            // No blanket success line may be logged while a write was refused.
            Assert.DoesNotContain(log.Users, m => m.Contains("applied to the CPU"));
            Assert.Contains(log.Users, m => m.Contains("PARTIALLY APPLIED"));
        }

        [Fact]
        public void TuningViewModel_ApplyNow_EveryWriteRefused_ReportsApplyRejected()
        {
            var pawn = new FakePawnIoOcService { IsReady = true }; // every Write* returns false
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);

            vm.ApplyNowCommand.Execute(null);

            Assert.True(vm.OperationStatusIsError);
            Assert.StartsWith("APPLY REJECTED", vm.OperationStatusText);
            Assert.Contains(TuningSection.PowerLimits, vm.OperationStatusText);
            Assert.DoesNotContain(log.Users, m => m.Contains("applied to the CPU"));
        }

        [Fact]
        public void TuningViewModel_ApplyNow_LeavesRegistersTheModuleCannotReachOutOfTheApply()
        {
            // The module does not expose 0x774 / 0x1FC: they are not part of APPLY at all - not
            // written, not reported as skipped, and no reason to flag the apply as incomplete.
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, WritesSucceed = true,
                SupportsSpeedShiftEpp = false, SupportsBdProchot = false
            };
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);
            Assert.False(vm.IsEppSupported);
            Assert.False(vm.IsBdProchotSupported);

            vm.ApplyNowCommand.Execute(null);

            Assert.DoesNotContain(TuningSection.SpeedEpp, pawn.WriteCalls);
            Assert.DoesNotContain(TuningSection.BdProchot, pawn.WriteCalls);
            Assert.Contains(TuningSection.IccMax, pawn.WriteCalls);
            Assert.False(vm.OperationStatusIsError);
            Assert.StartsWith("APPLIED:", vm.OperationStatusText);
            Assert.DoesNotContain(TuningSection.SpeedEpp, vm.OperationStatusText);
            Assert.Contains(log.Users, m => m == "TUNING values applied to the CPU.");
        }

        [Fact]
        public void TuningViewModel_ApplyNow_WritesEppAndBdProchotWhenTheModuleExposesThem()
        {
            // A module whose allow-list contains the registers: the probe reports support and
            // both sections become ordinary parts of APPLY.
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, WritesSucceed = true,
                SupportsSpeedShiftEpp = true, SupportsBdProchot = true
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.ApplyNowCommand.Execute(null);

            Assert.Contains(TuningSection.SpeedEpp, pawn.WriteCalls);
            Assert.Contains(TuningSection.BdProchot, pawn.WriteCalls);
            Assert.Contains(TuningSection.SpeedEpp, vm.OperationStatusText);
            Assert.False(vm.OperationStatusIsError);
        }

        [Fact]
        public void TuningViewModel_ApplyNow_WritesTheDefaultIccMaxToTheCpu()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.ResetDefaultsCommand.Execute(null);
            vm.ApplyNowCommand.Execute(null);

            Assert.Contains(TuningSection.IccMax, pawn.WriteCalls);
            Assert.Equal(TuningProfile.DefaultIccMaxA, vm.IccMaxA);
        }

        // ---- FIVR offsets: the log reports the value the hardware step really programmed ----------

        [Fact]
        public void TuningViewModel_ApplyNow_LogsTheProgrammedOffsetWhenTheFivrStepMovedIt()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);

            // -22.0 mV is not a FIVR code (step 1000/1024 mV): the CPU gets -22.4609375 mV, i.e. -22.5 mV.
            vm.IaCoreOffsetMv = -22.0;
            vm.ApplyNowCommand.Execute(null);

            const string note = "IA core voltage: -22.0 mV -> -22.5 mV (FIVR step 0.9766 mV)";
            Assert.Contains(log.Users, m => m == note);
            // The detail follows the outcome line ...
            Assert.Equal(log.Users.IndexOf("TUNING values applied to the CPU.") + 1, log.Users.IndexOf(note));
            // ... and the editor keeps the typed value.
            Assert.Equal(-22.0, vm.IaCoreOffsetMv, 9);
            // Ring / GT were left at 0 mV, an exact code: there is nothing to report for them.
            Assert.DoesNotContain(log.Users, m => m.Contains(TuningSection.RingVoltage) || m.Contains(TuningSection.GtVoltage));
        }

        [Fact]
        public void TuningViewModel_ApplyNow_ReportsEveryMovedFivrOffset()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);

            // -50 mV -> code -51 -> -49.8046875 mV; +25 mV -> code 26 -> +25.390625 mV.
            vm.RingOffsetMv = -50;
            vm.GtOffsetMv = 25;
            vm.ApplyNowCommand.Execute(null);

            Assert.Contains(log.Users, m => m == "Ring voltage: -50.0 mV -> -49.8 mV (FIVR step 0.9766 mV)");
            Assert.Contains(log.Users, m => m == "GT voltage: 25.0 mV -> 25.4 mV (FIVR step 0.9766 mV)");
        }

        [Fact]
        public void TuningViewModel_ApplyNow_NoStepNoteForExactOrRefusedOffsets()
        {
            // A refused write has no programmed value to report.
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            pawn.WriteResultSelector = section => section != TuningSection.IaCoreVoltage;
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);
            vm.IaCoreOffsetMv = -22.0;
            vm.ApplyNowCommand.Execute(null);
            Assert.DoesNotContain(log.Users, m => m.Contains("FIVR step"));

            // A value read back from the CPU already sits on the step grid and re-applies silently.
            var accepted = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            var quiet = new RecordingFakeLog();
            using var exact = new TuningViewModel(accepted, new FakeProfileStore(), quiet);
            foreach (var code in new[] { -200, -51, -23, 0, 26, 102 })
            {
                exact.IaCoreOffsetMv = TuningViewModel.RoundMillivolts(PawnIoOcService.DecodeFivrOffsetMv(code));
                exact.ApplyNowCommand.Execute(null);
            }
            Assert.Equal(6, quiet.Users.Count(m => m == "TUNING values applied to the CPU."));
            Assert.DoesNotContain(quiet.Users, m => m.Contains("FIVR step"));
        }

        // ---- READ FROM CPU: unread sections are reported, never reset to defaults ----------

        [Fact]
        public void TuningViewModel_ReadFromCpu_RoundsFivrVoltagesToOneDecimal()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, ReadsSucceed = true };
            // One FIVR code is 1000/1024 mV: code -23 decodes to -22.4609375 mV.
            pawn.IaCoreVoltage = new FivrVoltageState(PawnIoOcService.DecodeFivrOffsetMv(-23), false, 0, 0);
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            Assert.Equal(-22.4609375, pawn.IaCoreVoltage.OffsetMv, 9);

            vm.ReadFromCpuCommand.Execute(null);

            Assert.Equal(-22.5, vm.IaCoreOffsetMv, 9);
            // The rounded value re-encodes to the very same hardware code.
            Assert.Equal(-23, PawnIoOcService.EncodeFivrOffsetMv(vm.IaCoreOffsetMv));
            Assert.False(vm.OperationStatusIsError);
        }

        [Fact]
        public void TuningViewModel_ReadFromCpu_KeepsEditorValuesForUnreadableSections()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, ReadsSucceed = true };
            pawn.ReadsToFail.Add(TuningSection.IaCoreVoltage);
            pawn.ReadsToFail.Add(TuningSection.IccMax);
            var log = new RecordingFakeLog();
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), log);
            vm.IaCoreOffsetMv = -80;
            vm.IccMaxA = 123.25;

            vm.ReadFromCpuCommand.Execute(null);

            // Unread sections keep their previous editor values; read sections are refreshed.
            Assert.Equal(-80.0, vm.IaCoreOffsetMv);
            Assert.Equal(123.25, vm.IccMaxA);
            Assert.Equal(42, vm.RingMaxRatio);
            Assert.Equal(0, vm.Avx2Offset);
            Assert.True(vm.OperationStatusIsError);
            Assert.Contains("could not read: IA core voltage, IccMax", vm.OperationStatusText);
            Assert.Contains(log.Users, m => m.Contains("could not read"));
        }

        [Fact]
        public void TuningViewModel_ReadFromCpu_LeavesRegistersTheModuleCannotReachAlone()
        {
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, ReadsSucceed = true,
                SupportsSpeedShiftEpp = false, SupportsBdProchot = false
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            var eppBefore = vm.Epp;
            var bdProchotBefore = vm.BdProchot;

            vm.ReadFromCpuCommand.Execute(null);

            // Not read at all: the profile values stay exactly as they were, and the read is complete.
            Assert.DoesNotContain(TuningSection.SpeedEpp, pawn.ReadCalls);
            Assert.DoesNotContain(TuningSection.BdProchot, pawn.ReadCalls);
            Assert.Equal(eppBefore, vm.Epp);
            Assert.Equal(bdProchotBefore, vm.BdProchot);
            Assert.False(vm.OperationStatusIsError);
            Assert.Equal("READ FROM CPU: every section was refreshed.", vm.OperationStatusText);
        }

        [Fact]
        public void TuningViewModel_ReadFromCpu_ReadsEppAndBdProchotWhenTheModuleExposesThem()
        {
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, ReadsSucceed = true,
                SupportsSpeedShiftEpp = true, SupportsBdProchot = true,
                EppValue = 42, BdProchotEnabled = false
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.ReadFromCpuCommand.Execute(null);

            Assert.Contains(TuningSection.SpeedEpp, pawn.ReadCalls);
            Assert.Contains(TuningSection.BdProchot, pawn.ReadCalls);
            Assert.Equal(42, vm.Epp);
            Assert.False(vm.BdProchot);
            Assert.False(vm.OperationStatusIsError);
        }

        // ---- EPP / BD PROCHOT are inert while the module cannot reach their registers ----------

        [Fact]
        public void TuningViewModel_EppAndBdProchot_AreInertWhileTheModuleCannotReachThem()
        {
            var pawn = new FakePawnIoOcService
            {
                IsReady = true,
                SupportsSpeedShiftEpp = false, SupportsBdProchot = false
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            Assert.False(vm.HasPendingChanges);

            // An edit cannot be applied, so it is ignored and never makes the tab look pending.
            vm.Epp = 32;
            vm.BdProchot = false;

            Assert.Equal(128, vm.Epp);
            Assert.True(vm.BdProchot);
            Assert.False(vm.HasPendingChanges);
        }

        [Fact]
        public void TuningViewModel_EppAndBdProchot_AreEditableWhenTheModuleExposesThem()
        {
            var pawn = new FakePawnIoOcService
            {
                IsReady = true,
                SupportsSpeedShiftEpp = true, SupportsBdProchot = true
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.Epp = 32;
            Assert.Equal(32, vm.Epp);
            Assert.True(vm.HasPendingChanges);

            vm.AcceptChanges();
            Assert.False(vm.HasPendingChanges);

            vm.BdProchot = false;
            Assert.False(vm.BdProchot);
            Assert.True(vm.HasPendingChanges);
        }

        [Fact]
        public void TuningViewModel_NotesAndTooltips_NameTheModuleAllowListAsTheReason()
        {
            var pawn = new FakePawnIoOcService { IsReady = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            Assert.Equal("SPEED EPP: N/A - IntelMSR.bin (this module) does not expose MSR 0x774",
                vm.EppUnsupportedNote);
            Assert.Equal("BD PROCHOT: N/A - IntelMSR.bin (this module) does not expose MSR 0x1FC",
                vm.BdProchotUnsupportedNote);
            Assert.Contains("not of PawnIO", TuningViewModel.EppUnsupportedToolTip);
            Assert.Contains("not of PawnIO", TuningViewModel.BdProchotUnsupportedToolTip);

            // The FIVR step note explains the 1000/1024 mV quantisation at the voltage fields.
            Assert.Contains("1000/1024", TuningViewModel.FivrStepToolTip);
            Assert.EndsWith(TuningViewModel.FivrStepToolTip, vm.IaCoreOffsetToolTip);
            Assert.EndsWith(TuningViewModel.FivrStepToolTip, vm.RingOffsetToolTip);
            Assert.EndsWith(TuningViewModel.FivrStepToolTip, vm.GtOffsetToolTip);
        }

        [Fact]
        public void TuningViewModel_OperationStatusLine_IsHiddenUntilTheFirstOperation()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, WritesSucceed = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            Assert.False(vm.HasOperationStatus);
            vm.ApplyNowCommand.Execute(null);
            Assert.True(vm.HasOperationStatus);
        }

        // ---- Core turbo ratio floor = base multiplier (MSR_PLATFORM_INFO 0xCE) ----------------

        [Fact]
        public void TuningViewModel_CoreTurboRatio_ClampsToTheBaseMultiplier_RingIsNotClamped()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 37 };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            Assert.Equal(37, vm.MinCoreTurboRatio);
            Assert.Contains("(37x)", vm.CoreTurboRatioToolTip);

            // Below the base multiplier the CPU ignores the ratio: clamped up to it.
            vm.TurboRatio6 = 30;
            Assert.Equal(37, vm.TurboRatio6);
            vm.TurboRatio1 = 8;
            Assert.Equal(37, vm.TurboRatio1);

            // At or above the base multiplier the ratio is taken unchanged.
            vm.TurboRatio1 = 45;
            Assert.Equal(45, vm.TurboRatio1);
            vm.TurboRatio2 = 37;
            Assert.Equal(37, vm.TurboRatio2);

            // Ring / uncore has no such limit and keeps the full 8..53 range.
            vm.RingMaxRatio = 20;
            Assert.Equal(20, vm.RingMaxRatio);
            vm.RingMinRatio = 8;
            Assert.Equal(8, vm.RingMinRatio);
        }

        [Theory]
        [InlineData(0)]  // backend not ready / register unreadable
        [InlineData(7)]  // below the ratio range
        [InlineData(54)] // above the ratio range
        public void TuningViewModel_CoreTurboRatio_FallsBackTo8WithoutAValidBaseMultiplier(int baseRatio)
        {
            var pawn = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = baseRatio };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            Assert.Equal(8, vm.MinCoreTurboRatio);
            Assert.Contains("8x", vm.CoreTurboRatioToolTip);
            vm.TurboRatio3 = 9;
            Assert.Equal(9, vm.TurboRatio3);
        }

        [Fact]
        public void TuningViewModel_CoreTurboRatio_BaseMultiplierAtTheRangeEdgesIsHonoured()
        {
            var low = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 8 };
            using (var vm = new TuningViewModel(low, new FakeProfileStore(), new FakeLog()))
                Assert.Equal(8, vm.MinCoreTurboRatio);

            var high = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 53 };
            using (var vm = new TuningViewModel(high, new FakeProfileStore(), new FakeLog()))
            {
                Assert.Equal(53, vm.MinCoreTurboRatio);
                vm.TurboRatio1 = 50;
                Assert.Equal(53, vm.TurboRatio1);
            }
        }

        [Fact]
        public void TuningViewModel_SyncAllCores_RespectsTheBaseMultiplierFloor()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 37 };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.SyncAllValue = 30;
            vm.SyncAllCoresCommand.Execute(null);

            Assert.Equal(new[] { 37, 37, 37, 37, 37, 37 },
                new[] { vm.TurboRatio1, vm.TurboRatio2, vm.TurboRatio3, vm.TurboRatio4, vm.TurboRatio5, vm.TurboRatio6 });
        }

        [Fact]
        public void TuningViewModel_LoadedProfile_RaisesCoreRatiosBelowTheBaseMultiplier()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 37 };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            // A profile saved with lower ratios shows (and later applies) what the CPU honours;
            // the ring ratios in the same profile are untouched.
            vm.LoadTuningProfileForStartup(new TuningProfile
            {
                Name = "low",
                TurboRatios = new[] { 30, 30, 45, 45, 45, 45 },
                RingMaxRatio = 20,
                RingMinRatio = 8
            });

            Assert.Equal(37, vm.TurboRatio1);
            Assert.Equal(37, vm.TurboRatio2);
            Assert.Equal(45, vm.TurboRatio3);
            Assert.Equal(20, vm.RingMaxRatio);
            Assert.Equal(8, vm.RingMinRatio);
        }

        [Fact]
        public void TuningViewModel_CoreTurboRatio_FloorAppearingLaterReclampsTheEditorWithoutDirtyingIt()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 0 };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            vm.TurboRatio1 = 9;
            vm.AcceptChanges();
            Assert.False(vm.HasPendingChanges);

            // PawnIO becomes ready (or is re-detected) and the base multiplier is now known.
            pawn.MaxNonTurboRatio = 37;
            vm.RefreshTelemetryForTests();

            Assert.Equal(37, vm.MinCoreTurboRatio);
            Assert.Equal(37, vm.TurboRatio1);
            Assert.False(vm.HasPendingChanges);

            // A steady tick with an unchanged floor leaves the editor alone.
            vm.TurboRatio2 = 44;
            vm.RefreshTelemetryForTests();
            Assert.Equal(44, vm.TurboRatio2);
        }

        // ---- PawnIO master switch tests ----------------------------------------------------

        [Fact]
        public void TuningViewModel_PawnIoDefaultState_Off_WithFakeDriver()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverInstalled = true, IsDriverPresent = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            // Default state: PawnIO is OFF (IsEnabled defaults to false)
            Assert.False(vm.PawnIoEnabled);
            Assert.True(vm.IsDriverPresent);  // IsDriverInstalled = true => IsDriverPresent = true
            
            // Controls should be disabled (opacity low) since PawnIO is not enabled
            Assert.Equal(0.45, vm.ControlsOpacity);
            
            // Button text shows OFF state (toggle needed to enable)
            Assert.Equal("PAWNIO OC OFF", vm.PawnIoButtonText);
            
            // Overlay title and text for non-enabled state - shows support OFF message
            Assert.Equal("PAWNIO SUPPORT OFF", vm.OverlayTitle);
            Assert.Equal("PawnIO support is OFF. AWR7+ does not touch the optional PawnIO driver. Enable it with PAWNIO OC to unlock FIVR voltage, turbo ratios, power limits and CPU die telemetry.", vm.OverlayText);
        }

        [Fact]
        public void TuningViewModel_ToggleOn_EnablesBackendAndPersists()
        {
            var pawn = new FakePawnIoOcService 
            { 
                IsReady = true, 
                IsDriverInstalled = true,
                IsDriverPresent = true,
                IsEnabled = false  // Start OFF
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            // Initial state: OFF
            Assert.False(vm.PawnIoEnabled);
            Assert.Equal("PAWNIO OC OFF", vm.PawnIoButtonText);

            // Execute toggle command to turn ON
            vm.TogglePawnIoCommand.Execute(null);

            // Wait for async operation to complete (the fake is synchronous)
            System.Threading.Thread.Sleep(10);

            // State should be enabled now
            Assert.True(vm.PawnIoEnabled);
            Assert.Equal("PAWNIO OC ON", vm.PawnIoButtonText);
            
            // Controls should now be enabled (opacity high)
            Assert.Equal(1.0, vm.ControlsOpacity);
            
            // Overlay should disappear when enabled
            Assert.Empty(vm.OverlayTitle);
            Assert.Empty(vm.OverlayText);
        }

        [Fact]
        public void TuningViewModel_ToggleOff_KeepsEditorValuesWithoutWriteCalls()
        {
            var pawn = new FakePawnIoOcService 
            { 
                IsReady = true, 
                IsDriverInstalled = true,
                IsDriverPresent = true,
                IsEnabled = true  // Start ON
            };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            // Initial state: ON
            Assert.True(vm.PawnIoEnabled);
            
            // Set some editor values to mark as dirty
            vm.IaCoreOffsetMv = -80;
            vm.RingMaxRatio = 50;
            Assert.True(vm.HasPendingChanges);

            // Execute toggle command to turn OFF
            vm.TogglePawnIoCommand.Execute(null);
            System.Threading.Thread.Sleep(10);

            // State should be disabled now
            Assert.False(vm.PawnIoEnabled);
            
            // Editor values should be preserved (not reverted)
            Assert.Equal(-80.0, vm.IaCoreOffsetMv);
            Assert.Equal(50.0, vm.RingMaxRatio);
            
            // Pending changes ARE preserved when switching OFF (not cleared until Accept/Reject)
            Assert.True(vm.HasPendingChanges);  // Changes persist, not reverted
            Assert.Empty(pawn.WriteCalls);
        }

        [Fact]
        public void TuningViewModel_CanInstallDriver_FollowsIsDriverPresent()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverInstalled = false, IsDriverPresent = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());

            // Driver not present: CanInstallDriver should be true
            pawn.IsDriverPresent = false;
            Assert.True(vm.CanInstallDriver);
            Assert.False(vm.IsDriverPresent);
            
            // Update UI state to reflect driver absence
            Assert.Equal("PAWNIO OC N/A", vm.PawnIoButtonText);
            Assert.Contains("PawnIO is not installed. Use INSTALL PAWNIO first.", vm.PawnIoButtonToolTip);

            // Driver present: CanInstallDriver should be false
            pawn.IsDriverPresent = true;
            Assert.False(vm.CanInstallDriver);
            Assert.True(vm.IsDriverPresent);
        }
    }
}
