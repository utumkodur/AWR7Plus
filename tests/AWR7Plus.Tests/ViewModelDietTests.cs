using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless checks for the view-model diet: SMOOTH FADE cancellation on rapid clicks and
    /// the per-tick change detection in the THERMALS telemetry mirror.
    /// </summary>
    public sealed class ViewModelDietTests
    {
        [Fact]
        public void ApplyColor_WithSmoothFade_RapidClicksCancelThePreviousTransition()
        {
            var hardware = new FakeHardware();
            var led = new LedControllerService(hardware, new FakeLog());
            var settings = new AppSettings();
            led.Initialize(settings);
            var vm = new LedViewModel(led, new FakeProfileStore(), new FakeLog(), settings);
            vm.FadeEnabled = true;   // 25 frames x 25 ms ~= 600 ms per transition

            var red = ColorPalette.Colors.First(c => c.Name == "Red");
            var green = ColorPalette.Colors.First(c => c.Name == "Green");

            // Drop the Initialize writes so only the fade transitions are counted.
            hardware.PersistLedWrites.Clear();

            vm.PickColorCommand.Execute(red);
            // Let the red transition run a few frames...
            Thread.Sleep(150);
            // ...then click green: the red fade must be cancelled, not queued behind it.
            vm.PickColorCommand.Execute(green);

            Assert.True(SpinWait.SpinUntil(() =>
            {
                var state = led.StateOf(LedZone.AlienHead);
                return state.R == green.R && state.G == green.G && state.B == green.B;
            }, 10000), "The newest fade never completed.");

            // Exactly ONE persisted (Extended CMOS) colour write: the cancelled red transition
            // never reached its final frame, so the queued-fade double write is gone. The
            // unselected zones were never touched at all.
            hardware.PersistLedWrites.TryGetValue(LedZone.AlienHead, out var headWrites);
            Assert.Equal(1, headWrites);
            Assert.False(hardware.PersistLedWrites.TryGetValue(LedZone.Left, out var leftWrites) && leftWrites > 0,
                "LEFT PANEL must stay untouched when only FRONT EMBLEM is selected.");
            Assert.False(hardware.PersistLedWrites.TryGetValue(LedZone.Right, out var rightWrites) && rightWrites > 0,
                "RIGHT PANEL must stay untouched when only FRONT EMBLEM is selected.");
        }

        [Fact]
        public void RefreshTelemetry_SteadyTickIsSilent_AndRealChangesStillNotify()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.CpuSmart,
                    Points = FanConfig.DefaultCurve(SensorId.CpuSmart)
                },
                new FanConfig
                {
                    Id = FanId.Top, Name = "TOP_FAN", Sensor = SensorId.CpuAmbient1,
                    Points = FanConfig.DefaultCurve(SensorId.CpuAmbient1)
                },
                new FanConfig
                {
                    Id = FanId.Front, Name = "FRONT_FAN", Sensor = SensorId.CpuAmbient1,
                    Points = FanConfig.DefaultCurve(SensorId.CpuAmbient1)
                }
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
                // settle every cache once
                engine.PollOnce(1.0);
                vm.RefreshTelemetryForTests();

                var watched = new HashSet<string>(StringComparer.Ordinal)
                {
                    nameof(ThermalsViewModel.IsEffectiveBoostActive),
                    nameof(ThermalsViewModel.ManualBoostActive),
                    nameof(ThermalsViewModel.AlertBoostActive),
                    nameof(ThermalsViewModel.EmergencyBoostButtonText),
                    nameof(ThermalsViewModel.BoostPercentText),
                    nameof(ThermalsViewModel.BoostButtonToolTip),
                    nameof(ThermalsViewModel.ThermalAlertStatusText),
                    nameof(ThermalsViewModel.SmartCpuToolTip)
                };
                var notifications = 0;
                vm.PropertyChanged += (_, e) =>
                {
                    if (watched.Contains(e.PropertyName)) notifications++;
                };

                // Identical tick, identical snapshot: not one watched notification.
                engine.PollOnce(1.0);
                vm.RefreshTelemetryForTests();
                Assert.Equal(0, notifications);

                // A real change still notifies: the CPU SMART snapshot moved with the sensor.
                hardware.Cpu = 60;
                engine.PollOnce(1.0);
                vm.RefreshTelemetryForTests();
                Assert.True(notifications > 0,
                    "A changed CPU SMART snapshot must raise its tooltip update.");

                // A boost engagement raises the boost mirror notifications as well.
                var before = notifications;
                engine.SetManualBoost(true);
                engine.PollOnce(1.0);
                vm.RefreshTelemetryForTests();
                Assert.True(notifications > before,
                    "Engaging EMERGENCY BOOST must raise the boost notifications.");
            }
            finally
            {
                engine.Dispose();
            }
        }
    }
}
