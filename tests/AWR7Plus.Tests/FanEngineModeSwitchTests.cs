using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// K-22: MANUAL PWM / BIOS AUTO switches are serialized by the engine's mode gate and the
    /// asynchronous entry point never blocks its caller. Headless: FakeHardware records every
    /// hardware mode write ("unlock" = SafeEnterManualMode, i.e. the pre-load 0x32 / 0x36 / 0x3A
    /// followed by 0x00000201 inside the real service; "auto" = RestoreBiosAuto, i.e. 0x00000101).
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class FanEngineModeSwitchTests
    {
        // The caller must get its Task back long before any of these limits; the hardware work
        // itself is parked by the fake until the test releases it.
        private const int NonBlockingBudgetMs = 500;

        [Fact]
        public async Task SetBiosAutoAsync_DoesNotBlockTheCallerWhileAModeWriteIsInProgress()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                hardware.BlockModeWrites = new ManualResetEventSlim(false);

                var stopwatch = Stopwatch.StartNew();
                var switching = engine.SetBiosAutoAsync(true);

                // The calling thread was released at once (it is this test thread: had the call
                // blocked on the parked write, the 500 ms budget would be gone) ...
                Assert.True(stopwatch.ElapsedMilliseconds < NonBlockingBudgetMs,
                    $"The caller was blocked for {stopwatch.ElapsedMilliseconds} ms.");

                // ... while the switch itself is parked inside RestoreBiosAuto (0x00000101) on a
                // worker thread: nothing has been written yet and the task is still running.
                await WaitUntil(() => Volatile.Read(ref hardware.ModeWriteEntries) >= 2);
                await Task.Delay(100);
                Assert.False(switching.IsCompleted);
                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);

                hardware.BlockModeWrites.Set();
                await switching;

                Assert.True(engine.BiosAuto);
                Assert.True(engine.IsRunning);
                Assert.Equal(new[] { "unlock", "auto" }, hardware.ModeWrites);
                Assert.Equal(1, hardware.MaxConcurrentModeWrites);
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task SetBiosAutoAsync_WaitsForABlockedPollTick_WithoutBlockingTheCaller()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                await ParkWorkerInsidePollTick(engine, hardware);

                var stopwatch = Stopwatch.StartNew();
                var switching = engine.SetBiosAutoAsync(true);

                // The worker still sits in its tick, so the switch cannot have finished; the
                // caller nevertheless returned at once instead of waiting for that tick.
                Assert.False(switching.IsCompleted);
                Assert.True(stopwatch.ElapsedMilliseconds < NonBlockingBudgetMs,
                    $"The caller was blocked for {stopwatch.ElapsedMilliseconds} ms.");

                hardware.BlockPolls.Set();
                await switching;

                Assert.True(engine.BiosAuto);
                Assert.Equal(new[] { "unlock", "auto" }, hardware.ModeWrites);
            }
            finally
            {
                hardware.BlockPolls?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task SetBiosAuto_SynchronousEntryPoint_StillWaitsForTheWorker()
        {
            // The synchronous API keeps its blocking contract (tests, startup, shutdown): it does
            // not return before the parked worker tick has finished.
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                await ParkWorkerInsidePollTick(engine, hardware);

                var synchronous = Task.Run(() => engine.SetBiosAuto(true));
                await Task.Delay(150);
                Assert.False(synchronous.IsCompleted);

                hardware.BlockPolls.Set();
                await synchronous;

                Assert.True(engine.BiosAuto);
            }
            finally
            {
                hardware.BlockPolls?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task SetBiosAutoAsync_ConcurrentSwitchesAreSerialized()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                hardware.BlockModeWrites = new ManualResetEventSlim(false);

                // The first switch parks inside its mode write while two more are requested.
                var writesAfterStart = Volatile.Read(ref hardware.ModeWriteEntries);
                var first = engine.SetBiosAutoAsync(true);
                var second = engine.SetBiosAutoAsync(false);
                var third = engine.SetBiosAutoAsync(true);

                await WaitUntil(() => Volatile.Read(ref hardware.ModeWriteEntries) > writesAfterStart);
                await Task.Delay(200);

                // The queued switches wait for the gate: none of them has reached the hardware.
                Assert.Equal(writesAfterStart + 1, Volatile.Read(ref hardware.ModeWriteEntries));
                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);
                Assert.False(first.IsCompleted);

                hardware.BlockModeWrites.Set();
                await Task.WhenAll(first, second, third);

                // Only switches that really flip the mode reach the hardware, strictly one after
                // the other: the recorded writes alternate and the final mode matches the last one.
                // (The first request acquired the free gate at once, so its write is the first.)
                var switches = hardware.ModeWrites.Skip(1).ToList();
                Assert.Equal("auto", switches[0]);
                Assert.InRange(switches.Count, 1, 3);
                for (var i = 1; i < switches.Count; i++)
                    Assert.NotEqual(switches[i - 1], switches[i]);
                Assert.Equal(switches[switches.Count - 1] == "auto", engine.BiosAuto);
                Assert.Equal(1, hardware.MaxConcurrentModeWrites);
                Assert.True(engine.IsRunning);
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task ModeSwitches_KeepThePreloadUnlockAndRestoreSequence()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                // Manual start: every channel is pre-loaded first (0x32 / 0x36 / 0x3A), then the
                // 0x00000201 unlock follows inside SafeEnterManualMode.
                engine.Start();
                Assert.Equal(new[] { FanId.Cpu, FanId.Top, FanId.Front }, hardware.PreloadOrder);
                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);

                // BIOS AUTO is RestoreBiosAuto (0x00000101) - and nothing else.
                await engine.SetBiosAutoAsync(true);
                Assert.Equal(new[] { "unlock", "auto" }, hardware.ModeWrites);

                // Already in BIOS AUTO: a repeated request writes nothing.
                await engine.SetBiosAutoAsync(true);
                Assert.Equal(new[] { "unlock", "auto" }, hardware.ModeWrites);

                // Back to manual: the pre-load runs again, in order, before the unlock.
                await engine.SetBiosAutoAsync(false);
                Assert.Equal(
                    new[] { FanId.Cpu, FanId.Top, FanId.Front, FanId.Cpu, FanId.Top, FanId.Front },
                    hardware.PreloadOrder);
                Assert.Equal(new[] { "unlock", "auto", "unlock" }, hardware.ModeWrites);
                Assert.False(engine.BiosAuto);
                Assert.True(engine.ManualControlActive);

                // Shutdown with restore: BIOS AUTO (0x00000101) is the last write.
                engine.Stop(restoreAuto: true);
                Assert.Equal(new[] { "unlock", "auto", "unlock", "auto" }, hardware.ModeWrites);
                Assert.False(engine.IsRunning);
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public async Task SetBiosAutoAsync_DuringBoost_KeepsBoostOwnershipAsBefore()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                // Worker stopped so the boost poll cannot add an unlock behind the test's back.
                engine.Start();
                engine.Stop(restoreAuto: false);
                engine.SetManualBoost(true);
                // The boost request queues one poll pass; let it finish first so it cannot add
                // an unlock of its own behind the test's back.
                await WaitUntil(() => !engine.IsPollQueued);
                await Task.Delay(50);

                await engine.SetBiosAutoAsync(true);

                // A boost request outranks the switch: PWM ownership stays manual and the
                // 0x00000101 restore is deferred until the boost is released.
                Assert.True(engine.BiosAuto);
                Assert.True(engine.BiosAutoSuspendedForBoost);
                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public async Task Engine_AfterDispose_IgnoresLateStartStopAndSwitchCalls()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            engine.Start();
            engine.Dispose();

            engine.Start();
            engine.SetBiosAuto(true);
            engine.Stop(restoreAuto: true);
            await engine.SetBiosAutoAsync(false);

            Assert.False(engine.IsRunning);
            Assert.False(engine.BiosAuto);
            Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);
        }

        // ---- K-22b: every fan-mode write under the mode gate --------------------------------

        [Fact]
        public void Stop_ThenDispose_LogsFanEngineStoppedOnce()
        {
            // (a) ExitTool's Stop(restoreAuto: true) followed by Dispose() is one shutdown, so
            // "Fan engine stopped." must not appear twice.
            var log = new RecordingFakeLog();
            var engine = TestFakes.CreateFanEngine(new FakeHardware(), log);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: true);
                engine.Dispose();

                Assert.Equal(1, log.Infos.Count(m => m == "Fan engine stopped."));
            }
            finally
            {
                engine.Dispose(); // a repeated Dispose must stay harmless
                Assert.Equal(1, log.Infos.Count(m => m == "Fan engine stopped."));
            }
        }

        [Fact]
        public async Task Dispose_WhileATickIsParked_ALateModeSwitchDoesNoHardwareWork()
        {
            // (b) Dispose() holds the mode gate while it waits for the parked worker. A switch that
            // is requested meanwhile queues behind it and must end without touching the hardware.
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                await ParkWorkerInsidePollTick(engine, hardware);
                var writesBefore = hardware.ModeWrites.Count;

                var disposing = Task.Run(() => engine.Dispose());
                await Task.Delay(150); // Dispose is parked in StopWorker(), holding the gate
                var lateSwitch = engine.SetBiosAutoAsync(false);

                hardware.BlockPolls.Set();
                await Task.WhenAll(disposing, lateSwitch);

                Assert.False(engine.IsRunning);
                Assert.Equal(writesBefore, hardware.ModeWrites.Count);
                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);
            }
            finally
            {
                hardware.BlockPolls?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task BoostRequestedDuringAModeSwitch_DefersItsUnlockToTheNextPass()
        {
            // (c) The switch to BIOS AUTO is parked inside RestoreBiosAuto and holds the gate. The
            // boost request polls meanwhile and must not write the fan mode next to it.
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                hardware.BlockModeWrites = new ManualResetEventSlim(false);
                var switching = engine.SetBiosAutoAsync(true);
                await WaitUntil(() => Volatile.Read(ref hardware.ModeWriteEntries) >= 2);

                engine.SetManualBoost(true);
                await WaitUntil(() => !engine.IsPollQueued);

                // While the switch is parked: no second write, so nothing overlapped either.
                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);
                Assert.Equal(1, hardware.MaxConcurrentModeWrites);
                Assert.False(engine.BiosAutoSuspendedForBoost);

                hardware.BlockModeWrites.Set();
                await switching;

                // The next pass finds the gate free and performs the deferred transition.
                engine.PollOnce(0);
                Assert.True(engine.BiosAutoSuspendedForBoost);
                Assert.Equal(new[] { "unlock", "auto", "unlock" }, hardware.ModeWrites);
                Assert.Equal(1, hardware.MaxConcurrentModeWrites);
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task BoostReleasedDuringASwitchToManualPwm_WritesNoRestore()
        {
            // (d) BIOS AUTO is suspended by a boost; the switch back to MANUAL PWM is parked inside
            // its pre-load / unlock. Releasing the boost meanwhile must not write 0x00000101.
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                engine.SetManualBoost(true);
                await WaitUntil(() => !engine.IsPollQueued);
                engine.SetBiosAuto(true); // the boost keeps manual ownership: nothing is restored
                Assert.True(engine.BiosAutoSuspendedForBoost);
                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);

                hardware.BlockModeWrites = new ManualResetEventSlim(false);
                var switching = engine.SetBiosAutoAsync(false);
                await WaitUntil(() => Volatile.Read(ref hardware.ModeWriteEntries) >= 2);

                engine.SetManualBoost(false);
                await WaitUntil(() => !engine.IsPollQueued);

                Assert.DoesNotContain("auto", hardware.ModeWrites);
                Assert.Equal(1, hardware.MaxConcurrentModeWrites);

                hardware.BlockModeWrites.Set();
                await switching;

                Assert.True(engine.ManualControlActive);
                Assert.False(engine.BiosAutoSuspendedForBoost);
                Assert.Equal(new[] { "unlock", "unlock" }, hardware.ModeWrites);
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task BoostReleasedWhileStopWaitsForAParkedWorker_StaysSerialized()
        {
            // (e) Stop(restoreAuto: true) holds the gate while it waits for the parked worker; the
            // boost release polls meanwhile. Nothing overlaps and nothing throws.
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                engine.SetManualBoost(true);
                await WaitUntil(() => !engine.IsPollQueued);

                var readsBeforeSwap = Volatile.Read(ref hardware.PollEntryCount);
                hardware.BlockPolls = new ManualResetEventSlim(false);
                engine.PollIntervalMs = 50; // only the worker started by the switch ticks fast
                engine.SetBiosAuto(true);   // the boost keeps manual ownership: nothing is restored
                await WaitUntil(() => Volatile.Read(ref hardware.PollEntryCount) > readsBeforeSwap);

                var stopping = Task.Run(() => engine.Stop(restoreAuto: true));
                await Task.Delay(150); // Stop holds the gate, waiting for the parked worker
                engine.SetManualBoost(false);
                await Task.Delay(150);

                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites);
                Assert.Equal(1, hardware.MaxConcurrentModeWrites);

                hardware.BlockPolls.Set();
                await stopping;
                await WaitUntil(() => !engine.IsPollQueued);

                Assert.Equal(new[] { "unlock", "auto" }, hardware.ModeWrites);
                Assert.Equal(1, hardware.MaxConcurrentModeWrites);
                Assert.False(engine.IsRunning);
            }
            finally
            {
                hardware.BlockPolls?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task ResumeDuringASwitchToBiosAuto_IsDeferredAndThenDropped()
        {
            // (f) The switch to BIOS AUTO is parked in RestoreBiosAuto. The resume writes nothing
            // and is remembered; once BIOS AUTO is active there is nothing to re-arm.
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                hardware.BlockModeWrites = new ManualResetEventSlim(false);
                var switching = engine.SetBiosAutoAsync(true);
                await WaitUntil(() => Volatile.Read(ref hardware.ModeWriteEntries) >= 2);

                hardware.RaiseSessionResumed();

                Assert.Equal(new[] { "unlock" }, hardware.ModeWrites); // no hardware write
                Assert.True(engine.HasPendingResumeRearm);

                hardware.BlockModeWrites.Set();
                await switching;
                engine.TryRunPendingResumeRearm();

                Assert.False(engine.HasPendingResumeRearm);
                Assert.Equal(new[] { "unlock", "auto" }, hardware.ModeWrites);
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task ResumeDuringASwitchToManualPwm_ResultsInExactlyOneUnlock()
        {
            // (f) The switch back to MANUAL PWM is parked in its pre-load / unlock when the system
            // resumes. From that moment exactly one more unlock may reach the hardware: the switch's
            // own one, which already re-arms manual PWM.
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                engine.SetBiosAuto(true);
                hardware.BlockModeWrites = new ManualResetEventSlim(false);
                var switching = engine.SetBiosAutoAsync(false);
                await WaitUntil(() => Volatile.Read(ref hardware.ModeWriteEntries) >= 3);
                var unlocksAtResume = hardware.ModeWrites.Count(w => w == "unlock");

                hardware.RaiseSessionResumed();
                Assert.True(engine.HasPendingResumeRearm);
                Assert.Equal(unlocksAtResume, hardware.ModeWrites.Count(w => w == "unlock"));

                hardware.BlockModeWrites.Set();
                await switching;
                engine.TryRunPendingResumeRearm();

                Assert.False(engine.HasPendingResumeRearm);
                Assert.Equal(unlocksAtResume + 1, hardware.ModeWrites.Count(w => w == "unlock"));
                Assert.Equal(new[] { "unlock", "auto", "unlock" }, hardware.ModeWrites);
            }
            finally
            {
                hardware.BlockModeWrites?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public async Task Resume_WhileRunning_RearmsAtOnceInManualMode_AndNotInIdleBiosAuto()
        {
            var hardware = new FakeHardware();
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                // Manual PWM: the resume re-arms immediately, nothing is deferred.
                engine.Start();
                hardware.RaiseSessionResumed();
                Assert.False(engine.HasPendingResumeRearm);
                Assert.Equal(new[] { "unlock", "unlock" }, hardware.ModeWrites);
                await WaitUntil(() => !engine.IsPollQueued);

                // Plain BIOS AUTO owns no PWM registers: the resume writes nothing at all.
                engine.SetBiosAuto(true);
                hardware.RaiseSessionResumed();
                Assert.False(engine.HasPendingResumeRearm);
                Assert.Equal(new[] { "unlock", "unlock", "auto" }, hardware.ModeWrites);
            }
            finally
            {
                engine.Dispose();
            }
        }

        /// <summary>
        /// Starts the engine with a fast tick and waits until the poll worker is blocked inside a
        /// temperature read, i.e. in the middle of a tick. (Start() itself reads the sensors once,
        /// so the wait is relative to the read count after Start.)
        /// </summary>
        private static async Task ParkWorkerInsidePollTick(FanCurveEngine engine, FakeHardware hardware)
        {
            engine.PollIntervalMs = 50;
            engine.Start();
            var readsAfterStart = Volatile.Read(ref hardware.PollEntryCount);
            hardware.BlockPolls = new ManualResetEventSlim(false);
            await WaitUntil(() => Volatile.Read(ref hardware.PollEntryCount) > readsAfterStart);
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
