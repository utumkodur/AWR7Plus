using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// K-22 in the view model: the MANUAL PWM / BIOS AUTO switch runs asynchronously, the command
    /// is disabled while it is in flight, and the busy state is always cleared - also when the
    /// switch fails. The switch is parked by FakeHardware (BlockedModeWrites) so the "in flight"
    /// state can be observed deterministically.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class ThermalsModeSwitchTests
    {
        private const int NonBlockingBudgetMs = 500;

        [Fact]
        public async Task SetBiosAutoAsync_ReportsBusyAndDisablesTheCommand_UntilTheSwitchIsDone()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            var log = new RecordingFakeLog();
            var vm = new ThermalsViewModel(engine, new FakeProfileStore(), log);
            try
            {
                engine.Start();
                hardware.BlockModeWrites = new ManualResetEventSlim(false);

                var switching = vm.SetBiosAutoAsync(true);
                Assert.False(switching.IsCompleted);
                // Start() already produced one unlock; wait for the switch to reach its own write.
                await WaitUntil(() => Volatile.Read(ref hardware.ModeWriteEntries) >= 2);

                // Mid-switch: busy, the button is disabled, and a second request is a safe no-op.
                Assert.True(vm.ModeSwitchBusy);
                Assert.False(vm.ToggleBiosAutoCommand.CanExecute(null));
                var ignored = vm.SetBiosAutoAsync(false);
                Assert.True(ignored.IsCompletedSuccessfully);

                hardware.BlockModeWrites.Set();
                await switching;

                // Done: idle again, the mode and the locked tab are published, the user was told.
                Assert.False(vm.ModeSwitchBusy);
                Assert.True(vm.ToggleBiosAutoCommand.CanExecute(null));
                Assert.True(vm.BiosAutoActive);
                Assert.False(vm.TilesEnabled);
                Assert.Contains(log.Users, m => m.StartsWith("BIOS AUTO ON", StringComparison.Ordinal));
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task SetBiosAutoAsync_AcceptsPendingEditsWhenSwitchingToBiosAuto()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            var vm = new ThermalsViewModel(engine, new FakeProfileStore(), new FakeLog());
            try
            {
                vm.Tiles[0].Editor.Hysteresis = 5;
                Assert.True(vm.HasPendingChanges);

                await vm.SetBiosAutoAsync(true);

                // Locking the tab cannot strand edits behind disabled ACCEPT/DISCARD buttons.
                Assert.True(vm.BiosAutoActive);
                Assert.False(vm.HasPendingChanges);
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public async Task SetBiosAutoAsync_ClearsBusyStateWhenTheSwitchFails()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            var log = new RecordingFakeLog();
            var vm = new ThermalsViewModel(engine, new FakeProfileStore(), log);
            try
            {
                engine.Start();
                hardware.ThrowOnModeWrite = true;

                // The public method reports the failure to its caller (the UI entry points log it) ...
                await Assert.ThrowsAnyAsync<Exception>(() => vm.SetBiosAutoAsync(true));

                // ... and never leaves the view model stuck in the busy state.
                Assert.False(vm.ModeSwitchBusy);
                Assert.True(vm.ToggleBiosAutoCommand.CanExecute(null));
                Assert.Empty(log.Errors);

                // Once the hardware answers again, the switch works normally.
                hardware.ThrowOnModeWrite = false;
                await vm.SetBiosAutoAsync(false);
                Assert.False(vm.BiosAutoActive);
                Assert.False(vm.ModeSwitchBusy);
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public async Task ToggleBiosAutoCommand_WhenTheSwitchFails_LogsTheErrorAndRecovers()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            var log = new RecordingFakeLog();
            var vm = new ThermalsViewModel(engine, new FakeProfileStore(), log);
            try
            {
                engine.Start();
                hardware.ThrowOnModeWrite = true;

                vm.ToggleBiosAutoCommand.Execute(null);

                // The failed switch is logged instead of escaping as an unobserved task exception.
                // (How fast it fails is not observable here: the command returns at once and the
                // hardware may throw within microseconds; the busy state itself is covered by the
                // blocked-write tests above.)
                await WaitUntil(() => log.Errors.Count == 1);
                await WaitUntil(() => !vm.ModeSwitchBusy);

                Assert.Contains("BIOS AUTO switch failed", log.Errors[0]);
                Assert.False(vm.ModeSwitchBusy);
                Assert.True(vm.ToggleBiosAutoCommand.CanExecute(null));
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public async Task SetBiosAutoFromTray_SwitchesAsynchronously_WithoutBlockingItsCaller()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            var log = new RecordingFakeLog();
            var vm = new ThermalsViewModel(engine, new FakeProfileStore(), log);
            try
            {
                engine.Start();
                hardware.BlockModeWrites = new ManualResetEventSlim(false);

                var stopwatch = Stopwatch.StartNew();
                vm.SetBiosAutoFromTray(true);

                Assert.True(stopwatch.ElapsedMilliseconds < NonBlockingBudgetMs,
                    $"The tray handler was blocked for {stopwatch.ElapsedMilliseconds} ms.");
                Assert.True(vm.ModeSwitchBusy);

                hardware.BlockModeWrites.Set();
                await WaitUntil(() => !vm.ModeSwitchBusy);

                Assert.True(vm.BiosAutoActive);
                Assert.Equal(new[] { "unlock", "auto" }, hardware.ModeWrites);
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void SetBiosAuto_Synchronous_StaysCompatibleWithExistingCallers()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            var vm = new ThermalsViewModel(engine, new FakeProfileStore(), new FakeLog());
            try
            {
                vm.SetBiosAuto(true);
                Assert.True(vm.BiosAutoActive);
                Assert.False(vm.ModeSwitchBusy);
                Assert.True(vm.ToggleBiosAutoCommand.CanExecute(null));

                vm.SetBiosAuto(false);
                Assert.False(vm.BiosAutoActive);

                // RestoreBiosAuto (0x00000101) on the way out, pre-load + unlock on the way back.
                Assert.Equal(new[] { "auto", "unlock" }, hardware.ModeWrites);
            }
            finally
            {
                engine.Dispose();
            }
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            var deadline = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(deadline.ElapsedMilliseconds < 5000, "The condition was not met in time.");
                await Task.Delay(10);
            }
        }
    }
}
