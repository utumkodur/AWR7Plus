using System.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Air-cooled Aurora R7 protection: a PUMP_FAN header that is OFF from boot (no AIO fitted)
    /// must never trigger a false TEMP ALERT. Only an ON -> OFF transition does.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class PumpGuardTests
    {
        private static (FanCurveEngine Engine, ThermalAlertService Alert) Create(FakeHardware hardware)
        {
            var engine = TestFakes.CreateFanEngine(hardware);
            var settings = new AppSettings { ThermalAlertEnabled = true, ThermalAlertThresholdC = 50 };
            var led = new LedControllerService(hardware, new FakeLog());
            led.Initialize(settings);
            var alert = new ThermalAlertService(led, engine, null, settings, new FakeLog());
            return (engine, alert);
        }

        private static void WaitForSettle(ThermalAlertService alert)
        {
            for (var i = 0; i < 200 && alert.IsEvaluating; i++) Thread.Sleep(5);
        }

        [Fact]
        public void PumpOffFromBoot_NeverTriggersPumpFailure()
        {
            var hardware = new FakeHardware { Cpu = 40, Gpu = 41, Chassis = 39, PumpRunning = false };
            var (engine, alert) = Create(hardware);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                alert.Start();
                WaitForSettle(alert);

                // OFF from boot, with no prior ON: not a failure, even though the header reads OFF.
                Assert.False(alert.PumpFailure);
                Assert.False(alert.AlertActive);

                engine.PollOnce(1.0);
                WaitForSettle(alert);
                Assert.False(alert.PumpFailure);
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
        public void PumpOnThenOff_TriggersPumpFailure()
        {
            var hardware = new FakeHardware { Cpu = 40, Gpu = 41, Chassis = 39, PumpRunning = true };
            var (engine, alert) = Create(hardware);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                alert.Start();
                WaitForSettle(alert);
                Assert.False(alert.PumpFailure);
                Assert.False(alert.AlertActive);

                // A pump that was running and then stops is a genuine failure.
                hardware.PumpRunning = false;
                engine.PollOnce(1.0);
                WaitForSettle(alert);

                Assert.True(alert.PumpFailure);
                Assert.True(alert.AlertActive);
                Assert.True(engine.AlertBoostActive);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void PhysicalThermalSensors_StillTriggerAlert_RegardlessOfPump()
        {
            // Even with the pump OFF from boot (no AIO), a physical overheat must still alert.
            var hardware = new FakeHardware { Cpu = 40, Gpu = 41, Chassis = 39, PumpRunning = false };
            var (engine, alert) = Create(hardware);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                alert.Start();
                WaitForSettle(alert);
                Assert.False(alert.AlertActive);

                hardware.Cpu = 80;
                engine.PollOnce(1.0);
                WaitForSettle(alert);

                Assert.True(alert.AlertActive);
                Assert.False(alert.PumpFailure);
                Assert.True(engine.AlertBoostActive);
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }
    }
}
