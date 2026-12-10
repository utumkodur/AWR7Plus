using System;
using System.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless verification of the tray / background-window polling fixes:
    /// 1. drive temperatures refresh on the fan-engine cycle even while the SENSORS tab is
    ///    closed or the whole window is hidden in the tray, so drive-based curves and
    ///    MAX / All react without any UI involvement;
    /// 2. PollingUpdated fires in the tray when only the GPU core, an unassigned motherboard
    ///    thermistor or a drive temperature changed, so TEMP ALERT / thermal luminance and
    ///    the tray tooltip stay live even with every fan channel on a stable FIXED input;
    /// 3. a configured poll interval above the legacy 2 s guard integrates in full (slew rate,
    ///    CPU: Smart Zone RC filter and BOOST), while a huge post-resume jump stays bounded;
    /// 4. a tray profile switch that assigns CPU: Smart Zone primes the observer before the
    ///    channels initialize, and returning from the tray resets the RPM filter instead of
    ///    blending hours-old speeds into the first fresh reading.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class TrayBackgroundPollingTests
    {
        /// <summary>
        /// Forces the shared visibility flag for a tray simulation and always restores the
        /// normal visible state on dispose, mirroring a real tray-hide / tray-restore cycle.
        /// </summary>
        private sealed class TrayScope : IDisposable
        {
            public TrayScope() => UiActivity.SetVisible(false);
            public void Dispose() => UiActivity.SetVisible(true);
        }

        /// <summary>
        /// While an alarm is active the 450 ms pulse timer can legitimately be mid-evaluation
        /// when the test thread finishes its poll; waiting for the gate keeps the assertions
        /// on the settled state (same contract as the alert service suite).
        /// </summary>
        private static void WaitForEvaluationToSettle(ThermalAlertService alert)
        {
            for (var i = 0; i < 200 && alert.IsEvaluating; i++) Thread.Sleep(5);
        }

        private static FanConfig FixedFan(FanId id, string name, int fixedPwm, SensorId sensor = SensorId.CpuAmbient1)
            => new FanConfig
            {
                Id = id,
                Name = name,
                Sensor = sensor,
                Mode = FanControlMode.Fixed,
                FixedPwm = fixedPwm,
                Points = FanConfig.DefaultCurve(sensor)
            };

        // ---- 1. Drive temperatures on the engine cycle, tray included -------------------------

        /// <summary>
        /// SensorService.Refresh used to be the only caller of IStorageTemperatureService.Read(),
        /// so in the tray (and on every tab except SENSORS) _storage.CachedReadings froze and a
        /// channel assigned to a drive sensor kept controlling from hours-old data. PollOnce now
        /// performs the throttled storage pass itself on every tick.
        /// </summary>
        [Fact]
        public void PollOnce_InTray_RefreshesDriveTemperatures_ForDriveBasedCurves()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var storage = new FakeStorageTemperatureService();
            storage.SetReading(0, 41.0);
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorIdExtensions.ForDrive(0),
                    Points = FanConfig.DefaultCurve(SensorIdExtensions.ForDrive(0))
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
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, storage, null)
            {
                PollIntervalMs = 60000
            };
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false); // deterministic: no background tick during assertions

                using (new TrayScope())
                {
                    var polls = 0;
                    engine.PollingUpdated += (_, _) => polls++;

                    // The drive heats up while the window is hidden.
                    storage.SetReading(0, 62.0);
                    engine.PollOnce(0.016);

                    // The engine asked the storage service for a fresh throttled pass itself -
                    // SensorService.Refresh is not involved at all in the tray.
                    Assert.Equal(1, storage.Reads);
                    // The drive-based channel sees the new value without opening SENSORS.
                    Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var driveTemp));
                    Assert.Equal(62, driveTemp);
                    // The changed drive value also reached the background poll notification.
                    Assert.Equal(1, polls);

                    // A frozen drive value keeps the next tray tick silent: no extra notify.
                    engine.PollOnce(0.016);
                    Assert.Equal(2, storage.Reads); // Read() runs per tick; the real service throttles internally
                    Assert.Equal(1, polls);
                }
            }
            finally { engine.Dispose(); }
        }

        /// <summary>
        /// MAX / All must include the fresh drive temperature even while the window is hidden:
        /// the storage pass now runs before the channel loop in the very same tick.
        /// </summary>
        [Fact]
        public void PollOnce_InTray_MaxAllCurve_ReactsToDriveHeating()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var storage = new FakeStorageTemperatureService();
            storage.SetReading(0, 41.0);
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.MaxAll,
                    Points = FanConfig.DefaultCurve(SensorId.MaxAll)
                },
                new FanConfig
                {
                    Id = FanId.Top, Name = "TOP_FAN", Sensor = SensorId.MaxAll,
                    Points = FanConfig.DefaultCurve(SensorId.MaxAll)
                },
                new FanConfig
                {
                    Id = FanId.Front, Name = "FRONT_FAN", Sensor = SensorId.MaxAll,
                    Points = FanConfig.DefaultCurve(SensorId.MaxAll)
                }
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, storage, null)
            {
                PollIntervalMs = 60000
            };
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                // Startup MAX: board 41/47/43, drive 41 - the MB GPU zone wins with 47.
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var startupMax));
                Assert.Equal(47, startupMax);

                using (new TrayScope())
                {
                    storage.SetReading(0, 70.0);
                    engine.PollOnce(0.016);

                    Assert.Equal(1, storage.Reads);
                    Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var trayMax));
                    Assert.Equal(70, trayMax);
                }
            }
            finally { engine.Dispose(); }
        }

        // ---- 2. PollingUpdated in the tray on GPU-core / unassigned sensor / drive changes ----

        /// <summary>
        /// With every fan channel on a FIXED duty and stable board sensors, a GPU-core rise
        /// used to leave telemetryChanged false, so PollingUpdated never fired in the tray and
        /// TEMP ALERT could sleep through a graphics-die overheat. The vendor-API cache compare
        /// now feeds the same tick's notification, and TEMP ALERT judges the real GPU core.
        /// </summary>
        [Fact]
        public void TrayTick_GpuCoreRiseAlone_TriggersPollingUpdatedAndThermalAlertBoost()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var gpu = new FakeGpuTemperatureService { TemperatureC = 40.0 };
            var fans = new[]
            {
                FixedFan(FanId.Cpu, "CPU_FAN", 40),
                FixedFan(FanId.Top, "TOP_FAN", 40),
                FixedFan(FanId.Front, "FRONT_FAN", 40)
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, gpu)
            {
                PollIntervalMs = 60000
            };
            var settings = new AppSettings { ThermalAlertEnabled = true, ThermalAlertThresholdC = 75 };
            var led = new LedControllerService(hardware, new FakeLog());
            led.Initialize(settings);
            var alert = new ThermalAlertService(led, engine, null, settings, new FakeLog());
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                alert.Start();
                WaitForEvaluationToSettle(alert);
                Assert.False(alert.AlertActive);
                Assert.False(engine.AlertBoostActive);

                using (new TrayScope())
                {
                    var polls = 0;
                    engine.PollingUpdated += (_, _) => polls++;

                    // Steady tray tick: nothing changed anywhere, no notification.
                    engine.PollOnce(0.016);
                    Assert.Equal(0, polls);

                    // Only the graphics die crosses the threshold; every channel input is
                    // still a stable 41 C board sensor behind a FIXED 40 % duty.
                    gpu.TemperatureC = 82.0;
                    engine.PollOnce(0.016);

                    Assert.Equal(1, polls);
                    WaitForEvaluationToSettle(alert);
                    Assert.True(alert.AlertActive);
                    Assert.True(engine.AlertBoostActive);
                    Assert.Equal(82, alert.MaxTemperatureC);
                }
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        /// <summary>
        /// An unassigned motherboard thermistor (no fan channel consumes it) used to update the
        /// persistent cache silently: with stable FIXED channels the tray tick never raised
        /// PollingUpdated, so reactive luminance and the tray tooltip froze on the pre-hide
        /// value. The cache compare now marks the pass changed. (TEMP ALERT by design judges
        /// channel sensors, the GPU core and drives - it is asserted in the GPU-core and drive
        /// tests; here the unassigned sensor drives ThermalLuminanceService, a real background
        /// consumer of the same notification that reads the unassigned thermistor directly.)
        /// </summary>
        [Fact]
        public void TrayTick_UnassignedBoardSensorRise_TriggersPollingUpdatedAndLuminance()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var fans = new[]
            {
                FixedFan(FanId.Cpu, "CPU_FAN", 40),
                FixedFan(FanId.Top, "TOP_FAN", 40),
                FixedFan(FanId.Front, "FRONT_FAN", 40)
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null)
            {
                PollIntervalMs = 60000
            };
            var settings = new AppSettings { ThermalLuminanceEnabled = true };
            var led = new LedControllerService(hardware, new FakeLog());
            led.Initialize(settings);
            var luminance = new ThermalLuminanceService(led, engine, null, new FakeLog(), settings);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                using (new TrayScope())
                {
                    var polls = 0;
                    // The same wiring App uses: one existing poll drives reactive lighting,
                    // plus the local counter for the notification assertions.
                    engine.PollingUpdated += (_, _) =>
                    {
                        polls++;
                        luminance.Refresh();
                    };

                    // Steady tray tick: silent, luminance untouched.
                    engine.PollOnce(0.016);
                    Assert.Equal(0, polls);
                    Assert.Equal(-1, luminance.LastTemperatureC);

                    // The MB GPU-zone thermistor is not assigned to any channel; it heats up.
                    hardware.Gpu = 84;
                    engine.PollOnce(0.016);

                    Assert.Equal(1, polls);
                    // The persistent cache publishes the fresh unassigned value at once.
                    Assert.True(engine.TryGetLiveSensorTemperature(SensorId.GpuSystem, out var mbGpu));
                    Assert.Equal(84, mbGpu);
                    // And the real background consumer followed it on the very same tick.
                    Assert.Equal(84, luminance.LastTemperatureC);
                    Assert.True(luminance.CurrentMultiplier > 0.35,
                        "The luminance ramp must have moved off its idle floor after the rise.");
                }
            }
            finally
            {
                luminance.Dispose();
                engine.Dispose();
            }
        }

        /// <summary>
        /// TEMP ALERT judges drive temperatures directly from the storage service, but it only
        /// re-evaluates on PollingUpdated: with every channel on a stable FIXED input, the
        /// drive-change compare inside PollOnce is what wakes the alert while the window is
        /// hidden in the tray.
        /// </summary>
        [Fact]
        public void TrayTick_DriveTemperatureRise_TriggersPollingUpdatedAndThermalAlertBoost()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var storage = new FakeStorageTemperatureService();
            storage.SetReading(0, 41.0);
            var fans = new[]
            {
                FixedFan(FanId.Cpu, "CPU_FAN", 40),
                FixedFan(FanId.Top, "TOP_FAN", 40),
                FixedFan(FanId.Front, "FRONT_FAN", 40)
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, storage, null)
            {
                PollIntervalMs = 60000
            };
            var settings = new AppSettings { ThermalAlertEnabled = true, ThermalAlertThresholdC = 60 };
            var led = new LedControllerService(hardware, new FakeLog());
            led.Initialize(settings);
            var alert = new ThermalAlertService(led, engine, storage, settings, new FakeLog());
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                alert.Start();
                WaitForEvaluationToSettle(alert);
                Assert.False(alert.AlertActive);

                using (new TrayScope())
                {
                    var polls = 0;
                    engine.PollingUpdated += (_, _) => polls++;

                    // First tray pass publishes the initial drive rows: exactly one notify.
                    engine.PollOnce(0.016);
                    Assert.Equal(1, polls);

                    // Frozen drive value: the next tray tick stays silent.
                    engine.PollOnce(0.016);
                    Assert.Equal(1, polls);

                    // The NVMe drive crosses the alert threshold while the window is hidden.
                    storage.SetReading(0, 82.0);
                    engine.PollOnce(0.016);
                    Assert.Equal(2, polls);

                    WaitForEvaluationToSettle(alert);
                    Assert.True(alert.AlertActive);
                    Assert.True(engine.AlertBoostActive);
                    Assert.Equal(82, alert.MaxTemperatureC);
                }
            }
            finally
            {
                alert.Dispose();
                engine.Dispose();
            }
        }

        /// <summary>
        /// The observer samples its two anchors (CPU-zone and case-ambient) and marks them
        /// sampled, so RefreshUnassignedPhysicalSensors skips both for the rest of the tick.
        /// The raw compare therefore has to ride UpdateCpuSmartCache's result: a case-ambient
        /// rise the Lead-Lag envelope masks (case still below the CPU reading) and a socket dip
        /// under saturated heat both leave the published estimate untouched, yet the tray
        /// tooltip and TEMP ALERT's physical fallback must still see the raw thermistor move
        /// on this very tick.
        /// </summary>
        [Fact]
        public void ObserverSampledAnchors_RawThermistorChanges_StillFeedPollingUpdated()
        {
            var hardware = new FakeHardware { Cpu = 64, Gpu = 47, Chassis = 31 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            // No channel consumes CPU-zone or case-ambient: with the window visible the
            // observer is the ONLY reader of both anchors, and it marks them sampled.
            var fans = new[]
            {
                FixedFan(FanId.Cpu, "CPU_FAN", 40, SensorId.GpuSystem),
                FixedFan(FanId.Top, "TOP_FAN", 40, SensorId.GpuSystem),
                FixedFan(FanId.Front, "FRONT_FAN", 40, SensorId.GpuSystem)
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null, telemetry.Read)
            {
                PollIntervalMs = 60000
            };
            try
            {
                UiActivity.SetVisible(true);
                engine.Start();
                engine.Stop(restoreAuto: false); // deterministic ticks; the observer runs per pass

                // Warm-up pass: the first visible tick also publishes the RPM readback that
                // Start leaves at -1 (1200 on the fake). Prime everything before the counter
                // so the steady tick below is genuinely silent.
                engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var smart));
                Assert.Equal(64, smart);

                var polls = 0;
                engine.PollingUpdated += (_, _) => polls++;

                // Steady visible tick: idle load keeps the estimate physical, nothing changed.
                engine.PollOnce(1.0);
                Assert.Equal(0, polls);

                // A: the case-ambient anchor rises, but the envelope keeps the estimate pinned
                // to the hotter CPU reading: max(64, min(64, 55 + 5)) = 64. Only the raw
                // Ambient2 cache moved - and that must still notify.
                hardware.Chassis = 55;
                engine.PollOnce(1.0);
                Assert.Equal(1, polls);
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.Ambient2, out var mbCase));
                Assert.Equal(55, mbCase);
                Assert.Equal(64, engine.GetCpuSmartSnapshot().SmartTempC);

                // B: saturate the heat state so the estimate runs ahead of the socket
                // (anchor 36 C + 30 C lead = 66 C), then dip the socket thermistor: the
                // estimate must hold, but the raw move still notifies.
                hardware.Chassis = 31;
                telemetry.LoadRatio = 1.0;
                for (var i = 0; i < 60; i++) engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var saturated));
                Assert.Equal(66, saturated);
                var baseline = polls;

                hardware.Cpu = 63;
                engine.PollOnce(1.0);
                Assert.Equal(baseline + 1, polls);
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.CpuAmbient1, out var mbCpu));
                Assert.Equal(63, mbCpu);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var stillSmart));
                Assert.Equal(66, stillSmart); // the envelope masked the socket dip completely
            }
            finally { engine.Dispose(); }
        }

        // ---- 3. MaxDeltaSeconds vs PollingIntervalMs -----------------------------------------

        /// <summary>
        /// The channel controller integrates the caller-supplied limit: a full 5 s tick with the
        /// engine's interval-derived cap moves the duty 5 s worth, while the legacy default
        /// (no limit argument) still truncates a long jump to 2 s.
        /// </summary>
        [Fact]
        public void Advance_IntegratesTheFullInterval_BeyondTheLegacyTwoSecondCap()
        {
            var channel = new FanChannelController(FanId.Cpu);
            channel.Initialize(0, 40);
            var step = channel.Advance(90, 2, 10.0, 10.0, 5.0, _ => 100, 0, false, 6.25);
            Assert.Equal(50, step.Pwm);

            // Default parameter keeps the documented 2 s sleep/wake guard for all
            // existing callers.
            var legacy = new FanChannelController(FanId.Top);
            legacy.Initialize(0, 40);
            var legacyStep = legacy.Advance(90, 2, 10.0, 10.0, 5.0, _ => 100);
            Assert.Equal(20, legacyStep.Pwm);
        }

        /// <summary>
        /// PollingIntervalMs accepts 2000..10000 ms, but every ramp used to hard-clamp deltaTime
        /// to 2.0 s: at 5000 ms the PWM slew ran 2.5x slower than configured. With the
        /// interval-derived limit (5000 * 1.25 = 6.25 s) one 5 s tick advances 8 %/s * 5 s = 40
        /// points of duty instead of the old 16.
        /// </summary>
        [Fact]
        public void PollOnce_FiveSecondInterval_SlewRateIntegratesTheFullTick()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            engine.PollIntervalMs = 5000;
            try
            {
                UiActivity.SetVisible(true);
                engine.Start();
                // Start() seeds the CPU channel at its 41 C curve target: 41 %.

                // The sensor jumps to 100 C, so the curve target becomes 100 %.
                hardware.Cpu = 100;
                engine.PollOnce(5.0);

                Assert.True(hardware.LastSetPwm.TryGetValue(FanId.Cpu, out var pwm));
                Assert.Equal(81, pwm); // 41 + 8 %/s * 5 s, not the legacy 41 + 16
            }
            finally { engine.Dispose(); }
        }

        /// <summary>
        /// The CPU: Smart Zone RC filter honors the full interval: with PollIntervalMs = 5000 a
        /// 5 s tick soaks 5 s of load (estimate 46 C, not the 39 C the 2 s cap produced), while
        /// a 120 s post-resume jump is still safely bounded to 125 % of the interval (6.25 s)
        /// instead of flushing the whole sleep into the heat state.
        /// </summary>
        [Fact]
        public void PollOnce_FiveSecondInterval_CpuSmartSoaksFully_PostResumeJumpStaysBounded()
        {
            var hardware = new FakeHardware { Cpu = 32, Gpu = 47, Chassis = 43 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 1.0 };
            var engine = CreateSmartEngine(hardware, telemetry, pollIntervalMs: 5000);
            try
            {
                UiActivity.SetVisible(true);
                engine.Start();
                engine.Stop(restoreAuto: false); // deterministic ticks; the observer runs per pass

                // Full 5 s of sustained load: alpha = 1 - e^(-5/8) = 0.465 -> 32 + 13.9 = 46 C.
                engine.PollOnce(5.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var soaked));
                Assert.Equal(46, soaked);

                // A 120 s wake-from-S4 jump collapses to 6.25 s: the heat state lands at
                // ~0.755 -> 32 + 22.6 = 55 C, NOT the fully soaked 62 C.
                engine.PollOnce(120.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var resumed));
                Assert.Equal(55, resumed);
                Assert.True(resumed < 62,
                    $"A post-resume jump must stay bounded (got {resumed} C; an unclamped " +
                    "120 s pass would saturate the estimate at 62 C).");
            }
            finally { engine.Dispose(); }
        }

        /// <summary>
        /// EMERGENCY BOOST ramps 25 %/s: at a 5000 ms interval one tick must reach the full
        /// 100 % floor (25 %/s * 5 s), not the 50 % the legacy 2 s clamp allowed.
        /// </summary>
        [Fact]
        public void PollOnce_FiveSecondInterval_BoostRampIntegratesTheFullTick()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            engine.PollIntervalMs = 5000;
            try
            {
                UiActivity.SetVisible(true);
                engine.Start();

                engine.SetManualBoost(true);
                engine.PollOnce(5.0);

                Assert.Equal(100, engine.BoostPercent);
            }
            finally { engine.Dispose(); }
        }

        // ---- 4. CpuSmart profile switch in the tray + RPM filter reset on restore -----------

        /// <summary>
        /// A tray profile click that assigns a channel to CPU: Smart Zone used to initialize the
        /// channel from a stale observer value (the observer does not run while the window is
        /// hidden and no channel consumes it). ApplyProfile now primes it synchronously with
        /// dt = 0 first, so the channel starts from the current estimate. The queued follow-up
        /// poll is pinned on a blocked WMI read, proving the fresh value came from the prime
        /// inside ApplyProfile itself, not from the background pass.
        /// </summary>
        [Fact]
        public void ApplyProfile_InTray_PrimesCpuSmartBeforeInitializingChannels()
        {
            var hardware = new FakeHardware { Cpu = 38, Gpu = 47, Chassis = 31 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            var engine = CreateSmartEngine(hardware, telemetry, pollIntervalMs: 60000,
                cpuFanSensor: SensorId.CpuAmbient1);
            try
            {
                UiActivity.SetVisible(true);
                engine.Start();
                engine.Stop(restoreAuto: false);

                using (new TrayScope())
                {
                    // The board heats up while the window is hidden; the observer stays idle
                    // because no channel consumes CPU: Smart Zone in the tray.
                    hardware.Cpu = 64;
                    engine.PollOnce(0.016);

                    Assert.True(engine.TryGetLiveCpuSmartTemperature(out var stale));
                    Assert.Equal(38, stale); // still the startup value: the observer was idle

                    // Pin any follow-up poll inside its first WMI read: the profile switch
                    // itself must not need the hardware, and the value asserted below must
                    // provably come from the synchronous prime inside ApplyProfile.
                    hardware.BlockPolls = new ManualResetEventSlim(false);

                    var profile = new ThermalProfile { Name = "smart-in-tray", SavedAt = DateTime.Now };
                    var profileIds = new[] { FanId.Cpu, FanId.Top, FanId.Front };
                    for (var i = 0; i < profileIds.Length; i++)
                    {
                        profile.Fans.Add(new FanConfig
                        {
                            Id = profileIds[i],
                            Name = $"FAN{i}",
                            Sensor = SensorId.CpuSmart,
                            Mode = FanControlMode.Curve,
                            Points = FanConfig.DefaultCurve(SensorId.CpuSmart)
                        });
                    }
                    engine.ApplyProfile(profile);

                    // The prime ran synchronously: the observer publishes the CURRENT
                    // motherboard value, not the stale startup reading.
                    Assert.True(engine.TryGetLiveCpuSmartTemperature(out var primed));
                    Assert.Equal(64, primed);

                    // Release the pinned follow-up poll and let it drain before disposal.
                    hardware.BlockPolls.Set();
                    Assert.True(SpinWait.SpinUntil(() => !engine.IsPollQueued, 5000),
                        "The queued follow-up poll never completed after the release.");
                }
            }
            finally
            {
                hardware.BlockPolls?.Dispose();
                engine.Dispose();
            }
        }

        /// <summary>
        /// Tray ticks feed FilterRpm(-1), which holds the last pre-hide smooth value. Without a
        /// reset, the first restored reading blended with samples from before the window was
        /// hidden (the median of one stale 1200 sample plus the fresh 700 still published
        /// 1200). The restore transition resets the buffers, so the first visible sample passes
        /// through clean.
        /// </summary>
        [Fact]
        public void TrayReturn_ResetsTheRpmFilter_InsteadOfBlendingPreHideSpeeds()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.CpuAmbient1,
                    RpmFilterEnabled = true, Points = FanConfig.DefaultCurve(SensorId.CpuAmbient1)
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
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null)
            {
                PollIntervalMs = 60000
            };
            try
            {
                UiActivity.SetVisible(true);
                engine.Start();
                engine.Stop(restoreAuto: false);

                // Visible pass: the tachometer reads 1200 RPM and the EMA locks onto it.
                engine.PollOnce(0.016);
                Assert.True(engine.TryGetFilteredRpm(FanId.Cpu, out var liveRpm));
                Assert.Equal(1200, liveRpm);

                using (new TrayScope())
                {
                    // Tray pass: rpm = -1, the filter holds the pre-hide smooth value.
                    engine.PollOnce(0.016);
                    Assert.True(engine.TryGetFilteredRpm(FanId.Cpu, out var held));
                    Assert.Equal(1200, held);

                    // The fan physically slows down while the window is hidden.
                    hardware.Rpm = 700;
                }

                // Restore from the tray: the first visible reading must be the fresh speed,
                // not a median blend with the hours-old 1200 RPM sample.
                engine.PollOnce(0.016);
                Assert.True(engine.TryGetFilteredRpm(FanId.Cpu, out var restored));
                Assert.Equal(700, restored);
            }
            finally { engine.Dispose(); }
        }

        // ---- helpers --------------------------------------------------------------------------

        /// <summary>
        /// Deterministic CPU: Smart Zone harness: the CPU channel follows the virtual sensor
        /// (or a caller-chosen physical sensor), the other two stay on the CPU-zone
        /// thermistor, and load/clock come from the fake telemetry source.
        /// </summary>
        private static FanCurveEngine CreateSmartEngine(FakeHardware hardware, FakeCpuTelemetry telemetry,
            int pollIntervalMs, SensorId? cpuFanSensor = null)
        {
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN",
                    Sensor = cpuFanSensor ?? SensorId.CpuSmart,
                    Points = FanConfig.DefaultCurve(cpuFanSensor ?? SensorId.CpuSmart)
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
            return new FanCurveEngine(hardware, new FakeLog(), fans, null, null, telemetry.Read)
            {
                PollIntervalMs = pollIntervalMs
            };
        }
    }
}
