using System;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless checks for the CPU: Smart Zone CPU/PDH/UI budget: the observer only runs while
    /// a tab displays it (or a channel consumes it), and the CPU SMART tooltip ignores
    /// below-threshold clock/load drift while a main-field change or a hover refreshes it.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class CpuSmartOptimizationTests
    {
        private static FanConfig FixedFan(FanId id, string name, int fixedPwm,
            SensorId sensor = SensorId.GpuSystem)
            => new FanConfig
            {
                Id = id,
                Name = name,
                Mode = FanControlMode.Fixed,
                FixedPwm = fixedPwm,
                Sensor = sensor
            };

        [Fact]
        public void TrackCpuSmartWhenUnassigned_FalseSkipsObserver_WhenNoChannelUsesCpuSmart()
        {
            // No channel is pinned to the virtual sensor: while the THERMALS / SENSORS tab is
            // not the active one the observer must not burn GetSystemTimes (+ PDH) every tick.
            var hardware = new FakeHardware { Cpu = 32, Gpu = 47, Chassis = 43 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            var fans = new[]
            {
                FixedFan(FanId.Cpu, "CPU_FAN", 40),
                FixedFan(FanId.Top, "TOP_FAN", 40),
                FixedFan(FanId.Front, "FRONT_FAN", 40)
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null, telemetry.Read)
            {
                PollIntervalMs = 60000
            };
            try
            {
                // Standalone engines keep the historical behaviour unless the dashboard opts out.
                Assert.True(engine.TrackCpuSmartWhenUnassigned);

                engine.Start();
                engine.Stop(restoreAuto: false); // deterministic: no background tick during assertions
                Assert.Equal(8, engine.GetCpuSmartSnapshot().LoadPercent); // Start primed the observer

                // Off-tab: a full-load tick must not advance the observer at all.
                telemetry.LoadRatio = 1.0;
                engine.TrackCpuSmartWhenUnassigned = false;
                engine.PollOnce(1.0);
                Assert.Equal(8, engine.GetCpuSmartSnapshot().LoadPercent);

                // The active tab re-enables tracking: the very next tick is current again.
                engine.TrackCpuSmartWhenUnassigned = true;
                engine.PollOnce(1.0);
                Assert.Equal(100, engine.GetCpuSmartSnapshot().LoadPercent);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void SmartToolTip_IgnoresClockOnlyDrift_ButMainFieldsAndHoverRefreshIt()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            // Below the 12 % deadzone, so a clock wiggle cannot move the thermal estimate:
            // only the tooltip's ClockMhz/LoadPercent fields differ between the ticks.
            var telemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.CpuSmart,
                    Points = FanConfig.DefaultCurve(SensorId.CpuSmart)
                },
                FixedFan(FanId.Top, "TOP_FAN", 40, SensorId.CpuAmbient1),
                FixedFan(FanId.Front, "FRONT_FAN", 40, SensorId.CpuAmbient1)
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null, telemetry.Read)
            {
                PollIntervalMs = 60000
            };
            var vm = new ThermalsViewModel(engine, new FakeProfileStore(), new FakeLog());
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                engine.PollOnce(1.0);
                vm.RefreshTelemetryForTests();

                Assert.Contains("3.60 GHz", vm.SmartCpuToolTip);
                var baseline = vm.SmartCpuToolTip;

                var smartToolTipNotifications = 0;
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ThermalsViewModel.SmartCpuToolTip))
                        smartToolTipNotifications++;
                };

                // 25 MHz of drift with unchanged temperatures: below the 150 MHz / 5 % bounds,
                // so the tooltip string stays exactly as it is and no binding notify is raised.
                telemetry.ClockMhz = 3625.0;
                engine.PollOnce(1.0);
                vm.RefreshTelemetryForTests();
                Assert.Equal(0, smartToolTipNotifications);
                Assert.Equal(baseline, vm.SmartCpuToolTip);

                // Hovering the card force-refreshes the live breakdown immediately.
                vm.RefreshSmartToolTip();
                Assert.Equal(1, smartToolTipNotifications);
                Assert.Contains("3.63 GHz", vm.SmartCpuToolTip);

                // A real main-field change (MB CPU Zone / estimate) always rebuilds it.
                hardware.Cpu = 60;
                engine.PollOnce(1.0);
                vm.RefreshTelemetryForTests();
                Assert.Equal(2, smartToolTipNotifications);
                Assert.Contains("MB CPU Zone: 60", vm.SmartCpuToolTip);
            }
            finally { engine.Dispose(); }
        }
    }
}
