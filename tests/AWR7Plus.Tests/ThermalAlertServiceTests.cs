using System;
using System.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless verification of the event-driven TEMP ALERT redesign: no 450 ms timer runs
    /// while the alert is disabled or idle, evaluation rides the existing fan poll, and the
    /// pulse timer is armed only while an alarm is actually active.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class ThermalAlertServiceTests
    {
        private static (FanCurveEngine Engine, ThermalAlertService Alert, AppSettings Settings, FakeHardware Hardware)
            CreateAlert(FakeHardware hardware, bool enabled, int thresholdC)
        {
            var engine = TestFakes.CreateFanEngine(hardware);
            var settings = new AppSettings { ThermalAlertEnabled = enabled, ThermalAlertThresholdC = thresholdC };
            var led = new LedControllerService(hardware, new FakeLog());
            led.Initialize(settings);
            var alert = new ThermalAlertService(led, engine, null, settings, new FakeLog());
            return (engine, alert, settings, hardware);
        }

        /// <summary>
        /// While an alarm is active the 450 ms pulse timer can legitimately be mid-evaluation
        /// when the test thread finishes its poll: a request that arrived during that pass is
        /// queued, not dropped. Waiting for the gate keeps the assertions on the settled state
        /// instead of racing the in-flight pass.
        /// </summary>
        private static void WaitForEvaluationToSettle(ThermalAlertService alert)
        {
            for (var i = 0; i < 200 && alert.IsEvaluating; i++) Thread.Sleep(5);
        }

        [Fact]
        public void EnabledButIdle_StartsNoPulseTimer_AndDoesNotAlertOnCoolHardware()
        {
            var hardware = new FakeHardware { Cpu = 40, Gpu = 41, Chassis = 39 };
            var (engine, alert, _, _) = CreateAlert(hardware, enabled: true, thresholdC: 50);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                // The one synchronous startup evaluation primes the maximum, but never arms
                // the 450 ms timer while no alarm is active.
                alert.Start();
                Assert.Equal(40, alert.MaxTemperatureC);
                Assert.False(alert.AlertActive);
                Assert.False(alert.IsPulseTimerActive);
                Assert.False(engine.AlertBoostActive);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void HotSensor_TriggersTheAlertFromTheFanPoll_TimerRunsOnlyWhileActive()
        {
            var hardware = new FakeHardware { Cpu = 40, Gpu = 41, Chassis = 39 };
            var (engine, alert, _, _) = CreateAlert(hardware, enabled: true, thresholdC: 50);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                alert.Start();
                Assert.False(alert.IsPulseTimerActive);

                // Crossing the threshold on a regular fan poll (no dedicated timer of the
                // alert service) activates the red pulse and the automatic boost request.
                hardware.Cpu = 80;
                engine.PollOnce(1.0);
                WaitForEvaluationToSettle(alert);
                Assert.True(alert.AlertActive);
                Assert.True(alert.IsPulseTimerActive);
                Assert.True(engine.AlertBoostActive);

                // Cooling below threshold - hysteresis releases the alarm, stops the pulse
                // timer and clears the automatic boost request on the same poll cycle.
                hardware.Cpu = 40;
                engine.PollOnce(1.0);
                WaitForEvaluationToSettle(alert);
                Assert.False(alert.AlertActive);
                Assert.False(alert.IsPulseTimerActive);
                Assert.False(engine.AlertBoostActive);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void CpuCoreMax_IsJudgedDirectly_AndTriggersTheAlert()
        {
            // The hottest CPU core is a real die reading judged like any other sensor, with no
            // special mapping: 86 °C on one core trips an 80 °C alert although every motherboard
            // thermistor is cool and no fan channel is assigned to the core sources.
            var hardware = new FakeHardware { Cpu = 40, Gpu = 41, Chassis = 39 };
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, PackageDieTemperatureC = 70, CoreMaxTemperatureC = 86
            };
            var engine = TestFakes.CreateFanEngine(hardware, pawnIo: pawn);
            var settings = new AppSettings { ThermalAlertEnabled = true, ThermalAlertThresholdC = 80 };
            var led = new LedControllerService(hardware, new FakeLog());
            led.Initialize(settings);
            var alert = new ThermalAlertService(led, engine, null, settings, new FakeLog());
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                // Start() primed the hottest-core cache, so the synchronous evaluation sees it.
                alert.Start();
                Assert.Equal(86, alert.MaxTemperatureC);
                Assert.True(alert.AlertActive);
                Assert.True(engine.AlertBoostActive);

                // The hottest core cools down: the package die (70 °C) is now the highest reading
                // and the alarm is released on the next fan poll.
                pawn.CoreMaxTemperatureC = 60;
                engine.PollOnce(1.0);
                WaitForEvaluationToSettle(alert);
                Assert.Equal(70, alert.MaxTemperatureC);
                Assert.False(alert.AlertActive);
                Assert.False(engine.AlertBoostActive);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void DisabledAlert_PerformsNoBackgroundEvaluation()
        {
            var hardware = new FakeHardware { Cpu = 40, Gpu = 41, Chassis = 39 };
            var (engine, alert, settings, _) = CreateAlert(hardware, enabled: false, thresholdC: 50);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                alert.Start();
                Assert.Equal(40, alert.MaxTemperatureC);

                // While the feature is off, background polls never re-evaluate: the cached
                // maximum stays exactly where the explicit startup evaluation left it.
                hardware.Cpu = 90;
                engine.PollOnce(1.0);
                Assert.Equal(40, alert.MaxTemperatureC);
                Assert.False(alert.AlertActive);
                Assert.False(alert.IsPulseTimerActive);
                Assert.False(engine.AlertBoostActive);

                // Enabling the feature resumes event-driven evaluation on the next poll.
                settings.ThermalAlertEnabled = true;
                hardware.Cpu = 55;
                engine.PollOnce(1.0);
                WaitForEvaluationToSettle(alert);
                Assert.Equal(55, alert.MaxTemperatureC);
                Assert.True(alert.AlertActive);
                Assert.True(alert.IsPulseTimerActive);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void Refresh_EvaluatesImmediately_EvenWithoutAnyFanPoll()
        {
            // The explicit user path (threshold or enable toggle in the UI) still evaluates
            // synchronously and needs no timer or poll of its own.
            var hardware = new FakeHardware { Cpu = 72, Gpu = 41, Chassis = 39 };
            var (engine, alert, _, _) = CreateAlert(hardware, enabled: true, thresholdC: 50);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                alert.Refresh();
                WaitForEvaluationToSettle(alert);
                Assert.True(alert.AlertActive);
                Assert.True(alert.IsPulseTimerActive);
                Assert.Equal(72, alert.MaxTemperatureC);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void Dispose_StopsThePulseTimer_AndClearsTheAutomaticBoost()
        {
            var hardware = new FakeHardware { Cpu = 72, Gpu = 41, Chassis = 39 };
            var (engine, alert, _, _) = CreateAlert(hardware, enabled: true, thresholdC: 50);
            try
            {
                engine.Start();
                // The loop's first tick no longer duplicates Start's pass, so the alert
                // starts idle here. Stop() deliberately releases the boost flag afterwards -
                // the real shutdown order: the engine stops before the alert service disposes.
                engine.Stop(restoreAuto: false);

                // Re-arm deterministically through the event-driven path: the stopped engine
                // serves its cached telemetry, so a poll has to run for the alert to see the
                // new sensor value. Cool down first, then cross the threshold again.
                hardware.Cpu = 40;
                engine.PollOnce(1.0);
                WaitForEvaluationToSettle(alert);
                Assert.False(alert.AlertActive);

                hardware.Cpu = 72;
                engine.PollOnce(1.0);
                WaitForEvaluationToSettle(alert);
                Assert.True(alert.AlertActive);
                Assert.True(alert.IsPulseTimerActive);
                Assert.True(engine.AlertBoostActive);

                // Disposal clears the alert state, stops the pulse timer and releases the
                // automatic EMERGENCY BOOST request.
                alert.Dispose();
                Assert.False(alert.AlertActive);
                Assert.False(alert.IsPulseTimerActive);
                Assert.False(engine.AlertBoostActive);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }
    }
}
