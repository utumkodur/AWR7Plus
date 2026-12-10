using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless verification that the fan engine keeps all three motherboard thermistors live
    /// without adding a timer, thread or WMI session. The fake hardware is the only provider.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class FanCurveSensorCacheTests
    {
        [Fact]
        public void Start_CachesAllThreePhysicalSensors_EvenWhenNoFanUsesTwoOfThem()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false); // deterministic: no background tick during assertions

                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.CpuAmbient1, out var cpu));
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.GpuSystem, out var gpu));
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.Ambient2, out var chassis));
                Assert.Equal(41, cpu);
                Assert.Equal(47, gpu);
                Assert.Equal(43, chassis);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void PollOnce_RefreshesUnassignedSensorsExactlyOnceEach()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                var cpuReads = hardware.CpuReads;
                var gpuReads = hardware.GpuReads;
                var chassisReads = hardware.ChassisReads;

                hardware.Cpu = 52;
                hardware.Gpu = 58;
                hardware.Chassis = 55;
                engine.PollOnce(0.016);

                // CPU is read through the shared channel cache; the two unassigned sensors are
                // read once each via the same cached WMI instance. No extra WMI work per fan.
                Assert.Equal(cpuReads + 1, hardware.CpuReads);
                Assert.Equal(gpuReads + 1, hardware.GpuReads);
                Assert.Equal(chassisReads + 1, hardware.ChassisReads);

                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.CpuAmbient1, out var cpu));
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.GpuSystem, out var gpu));
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.Ambient2, out var chassis));
                Assert.Equal(52, cpu);
                Assert.Equal(58, gpu);
                Assert.Equal(55, chassis);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void PollOnce_MaxAllCurve_DoesNotDuplicateTheThreeThermistorReads()
        {
            // A MAX-driven channel used to read all three thermistors directly and then let
            // RefreshUnassignedPhysicalSensors sample the same three sensors a second time in
            // the very same tick (6 reads). The per-tick cache now marks them sampled, so one
            // tick with three MAX channels costs exactly one read per physical sensor.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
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
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                var cpuReads = hardware.CpuReads;
                var gpuReads = hardware.GpuReads;
                var chassisReads = hardware.ChassisReads;

                hardware.Cpu = 52;
                hardware.Gpu = 58;
                hardware.Chassis = 55;
                engine.PollOnce(0.016);

                Assert.Equal(cpuReads + 1, hardware.CpuReads);
                Assert.Equal(gpuReads + 1, hardware.GpuReads);
                Assert.Equal(chassisReads + 1, hardware.ChassisReads);

                // The MAX value itself still honours the hottest source.
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var maxAll));
                Assert.Equal(58, maxAll);

                // A second tick behaves identically: no hidden duplicate reads appear later.
                engine.PollOnce(0.016);
                Assert.Equal(cpuReads + 2, hardware.CpuReads);
                Assert.Equal(gpuReads + 2, hardware.GpuReads);
                Assert.Equal(chassisReads + 2, hardware.ChassisReads);
            }
            finally { engine.Dispose(); }
        }

        /// <summary>
        /// Start() used to re-read the CPU-zone thermistor once for the smart prime, once per
        /// channel in the SafeEnterManualMode selector and once per channel in the init loop
        /// (7 reads with the default three channels), and the worker used to repeat the whole
        /// pass in the same millisecond. The shared per-tick cache plus the deferred first
        /// loop tick keep the cold-boot sequence at exactly one read per physical sensor.
        /// </summary>
        [Fact]
        public void Start_WithEveryChannelOnOneSensor_ReadsEachPhysicalSensorOncePerPass()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                // Exactly one read per physical sensor for the whole startup sequence.
                Assert.Equal(1, hardware.CpuReads);
                Assert.Equal(1, hardware.ChassisReads);
                Assert.Equal(1, hardware.GpuReads);

                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.CpuAmbient1, out var cpu));
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.GpuSystem, out var gpu));
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.Ambient2, out var chassis));
                Assert.Equal(41, cpu);
                Assert.Equal(47, gpu);
                Assert.Equal(43, chassis);

                // The first explicit poll still costs exactly one read per sensor.
                hardware.Cpu = 52;
                hardware.Gpu = 58;
                hardware.Chassis = 55;
                engine.PollOnce(0.016);
                Assert.Equal(2, hardware.CpuReads);
                Assert.Equal(2, hardware.ChassisReads);
                Assert.Equal(2, hardware.GpuReads);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void PollAsync_ForcedUiRequestIsNeverLostBehindAQueuedNonForcedPoll()
        {
            // Regression guard for the coalescing bug: PollAsync(true) that arrived while a
            // plain PollAsync(false) was already queued or running used to return without
            // queueing anything and without remembering the forced publish.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                hardware.PersistLedWrites.Clear();
                hardware.BlockPolls = new ManualResetEventSlim(false);

                // Hold one plain poll inside its first temperature read. The entry counter is
                // baselined first: Start() already performed its own reads, so waiting for a
                // NEW entry guarantees the queued task has started (and therefore already
                // consumed any pending force flag) before we request ours.
                var entryBaseline = Volatile.Read(ref hardware.PollEntryCount);
                engine.PollAsync(false);
                Assert.True(
                    SpinWait.SpinUntil(() => Volatile.Read(ref hardware.PollEntryCount) > entryBaseline, 5000),
                    "The queued poll never reached its first temperature read.");

                // The forced request arrives while the plain pass is running.
                engine.PollAsync(true);

                // Release the blocked pass and let it finish.
                hardware.BlockPolls.Set();
                Assert.True(SpinWait.SpinUntil(() => !engine.IsPollQueued, 5000),
                    "The queued poll never completed.");

                // The forced request survived: it is pending for the very next pass instead of
                // having been silently dropped by the single-slot coalescing.
                Assert.True(engine.HasPendingForceUi,
                    "PollAsync(true) must leave a pending forced request when a plain poll is already in flight.");

                // A later plain poll consumes it - dispatcher-independent, so a concurrently
                // running STA test can never stall this assertion.
                hardware.Cpu = 52;
                engine.PollAsync(false);
                Assert.True(
                    SpinWait.SpinUntil(() => !engine.IsPollQueued && !engine.HasPendingForceUi, 5000),
                    "The next plain poll must consume the still-pending forced request.");
            }
            finally
            {
                hardware.BlockPolls?.Dispose();
                engine.Dispose();
            }
        }

        [Fact]
        public void PollOnce_CachesGpuCoreTemperature_EvenWhenNoFanUsesIt()
        {
            // No fan is assigned to SensorId.GpuCore, yet the vendor-API value must be cached
            // once at startup (Start primes it synchronously) and once per poll tick for the
            // THERMALS header, SENSORS (gpu.core.temp), TEMP ALERT and the tray tooltip.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var gpu = new FakeGpuTemperatureService { TemperatureC = 62.4 };
            var engine = TestFakes.CreateFanEngine(hardware, gpu: gpu);
            try
            {
                engine.Start();
                // The loop no longer repeats Start's pass: the synchronous startup itself
                // performed the first vendor-API read, so the count captured after Stop is
                // stable for the rest of the test.
                engine.Stop(restoreAuto: false);
                var readsBefore = gpu.Reads;
                Assert.True(readsBefore >= 1,
                    "Start() must prime the GPU core cache with its own vendor-API read.");

                engine.PollOnce(0.016);

                // Exactly one vendor-API read per poll tick, rounded half-up to whole degrees.
                Assert.Equal(readsBefore + 1, gpu.Reads);
                Assert.True(engine.TryGetLiveGpuCoreTemperature(out var gpuCore));
                Assert.Equal(62, gpuCore);
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.GpuCore, out var viaSensor));
                Assert.Equal(62, viaSensor);

                // A NaN backend keeps the cache empty so the UI can fall back to "--".
                gpu.TemperatureC = double.NaN;
                engine.PollOnce(0.016);
                Assert.False(engine.TryGetLiveGpuCoreTemperature(out var invalid));
                Assert.Equal(-1, invalid);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void PollOnce_MaxAllCurve_IncludesTheLiveGpuCoreTemperature()
        {
            // A fan driven by MAX must react to the vendor-API GPU core, not only the
            // motherboard thermistors: 62 °C GPU core beats a 47 °C MB GPU-zone reading.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var gpu = new FakeGpuTemperatureService { TemperatureC = 62.0 };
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
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, gpu);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                engine.PollOnce(0.016);

                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var maxAll));
                Assert.Equal(62, maxAll);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void PollOnce_CachesCpuCoreTemperature_WhenPawnIoIsReady_AndIncludesItInMaxAll()
        {
            // A CPU die read through the optional PawnIO backend must be cached once per tick
            // (for the THERMALS header, TEMP ALERT and the tray tooltip) and count as a full
            // citizen of MAX / All: 78 °C die beats the 47 °C MB GPU-zone reading.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var pawn = new FakePawnIoOcService { IsReady = true, PackageDieTemperatureC = 78 };
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.MaxAll,
                    Points = FanConfig.DefaultCurve(SensorId.MaxAll)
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
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null, null, pawn);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                var readsBefore = pawn.PackageDieReadCalls;
                Assert.True(readsBefore >= 1, "Start() must prime the CPU core cache with its own PawnIO read.");

                engine.PollOnce(0.016);

                Assert.True(engine.TryGetLiveCpuCoreTemperature(out var cpuCore));
                Assert.Equal(78, cpuCore);
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.CpuCore, out var viaSensor));
                Assert.Equal(78, viaSensor);

                // MAX / All must react to the CPU die, not only the motherboard thermistors.
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var maxAll));
                Assert.Equal(78, maxAll);

                // A changed die propagates on the very next tick.
                pawn.PackageDieTemperatureC = 55;
                engine.PollOnce(0.016);
                Assert.True(engine.TryGetLiveCpuCoreTemperature(out var cpuCore2));
                Assert.Equal(55, cpuCore2);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CpuCore_FallsBackToMotherboardCpuZone_WhenPawnIoIsUnavailable()
        {
            // No PawnIO backend at all, yet a channel pinned to CPU Core must never read -1 °C
            // and drop to minimum duty: it safely falls back to the MB: CPU Zone thermistor.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.CpuCore,
                    Points = FanConfig.DefaultCurve(SensorId.CpuCore)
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
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null, null, null);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                engine.PollOnce(0.016);

                // The header-facing live lookup reports unavailable (so the UI shows "-- °C").
                Assert.False(engine.TryGetLiveCpuCoreTemperature(out var cpuCore));
                Assert.Equal(-1, cpuCore);

                // The CPU Core channel falls back to the MB CPU-zone thermistor (41 °C).
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var channelTemp));
                Assert.Equal(41, channelTemp);
            }
            finally { engine.Dispose(); }
        }

        // ---- CPU Core Max: the hottest core as a fan source (per-core DTS via PawnIO) ----------

        /// <summary>Three channels with the CPU fan on <paramref name="cpuSensor"/>.</summary>
        private static FanConfig[] FansWithCpuSensor(SensorId cpuSensor) => new[]
        {
            new FanConfig
            {
                Id = FanId.Cpu, Name = "CPU_FAN", Sensor = cpuSensor,
                Points = FanConfig.DefaultCurve(cpuSensor)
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

        [Fact]
        public void PollOnce_CachesCpuCoreMaxTemperature_AndIncludesItInMaxAll()
        {
            // 91 °C on the hottest core beats the 78 °C package die and the 47 °C MB GPU-zone
            // reading: MAX / All must take the hottest core, and the cache is read once per tick.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var pawn = new FakePawnIoOcService
            {
                IsReady = true, PackageDieTemperatureC = 78, CoreMaxTemperatureC = 91
            };
            var engine = new FanCurveEngine(hardware, new FakeLog(),
                FansWithCpuSensor(SensorId.MaxAll), null, null, null, pawn);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                var readsBefore = pawn.CoreMaxReadCalls;
                Assert.True(readsBefore >= 1, "Start() must prime the hottest-core cache with its own PawnIO read.");

                engine.PollOnce(0.016);
                Assert.Equal(readsBefore + 1, pawn.CoreMaxReadCalls);

                Assert.True(engine.TryGetLiveCpuCoreMaxTemperature(out var coreMax));
                Assert.Equal(91, coreMax);
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.CpuCoreMax, out var viaSensor));
                Assert.Equal(91, viaSensor);
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var maxAll));
                Assert.Equal(91, maxAll);

                // The backend goes away: the cache is invalid again and MAX / All falls back to
                // the readings that are still live, never to a stale or made-up core value.
                pawn.IsReady = false;
                pawn.PackageDieTemperatureC = -1;
                pawn.CoreMaxTemperatureC = -1;
                engine.PollOnce(0.016);

                Assert.False(engine.TryGetLiveCpuCoreMaxTemperature(out var gone));
                Assert.Equal(-1, gone);
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var maxAfter));
                Assert.Equal(47, maxAfter);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CpuCoreMax_DrivesTheFanCurve_FromTheHottestCore()
        {
            // 62 °C on the hottest core through the die-realistic default curve (60 °C -> 45 %,
            // 75 °C -> 75 %) asks for 49 %. The 8 %/s slew reaches it within three 1 s ticks.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var fans = FansWithCpuSensor(SensorId.CpuCoreMax);
            Assert.Equal(FanConfig.DefaultCurve(SensorId.CpuCore).Select(p => (p.Temperature, p.Pwm)),
                fans[0].Points.Select(p => (p.Temperature, p.Pwm)));
            Assert.Equal(49, fans[0].Evaluate(62));

            var pawn = new FakePawnIoOcService { IsReady = true, CoreMaxTemperatureC = 62 };
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null, null, pawn);
            try
            {
                engine.Start();

                // The channel evaluates the real hottest-core reading, not the MB thermistor.
                engine.PollOnce(0.016);
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var channelTemp));
                Assert.Equal(62, channelTemp);

                for (var i = 0; i < 5; i++) engine.PollOnce(1.0);
                Assert.True(hardware.LastSetPwm.TryGetValue(FanId.Cpu, out var pwm));
                Assert.Equal(49, pwm);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CpuCoreMax_FallsBackToMotherboardCpuZone_WhenPawnIoIsUnavailable()
        {
            // Without a PawnIO backend a channel pinned to CPU Core Max must never read -1 °C and
            // drop to minimum duty: it safely falls back to the MB: CPU Zone thermistor.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = new FanCurveEngine(hardware, new FakeLog(),
                FansWithCpuSensor(SensorId.CpuCoreMax), null, null, null, null);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                engine.PollOnce(0.016);

                // The header-facing live lookup reports unavailable (so the UI shows "-- °C").
                Assert.False(engine.TryGetLiveCpuCoreMaxTemperature(out var coreMax));
                Assert.Equal(-1, coreMax);

                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var channelTemp));
                Assert.Equal(41, channelTemp);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void ThermalProfile_RoundTripsTheCpuCoreMaxSource_AndStillLoadsOlderProfiles()
        {
            var directory = Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));
            var store = new ProfileStore(directory, "thermals");

            // The new source is persisted by name and comes back unchanged.
            var profile = new ThermalProfile { Name = "coremax" };
            profile.Fans.Add(FanConfig.DefaultFor(FanId.Cpu));
            profile.Fans[0].Sensor = SensorId.CpuCoreMax;
            store.Save("coremax", profile);

            var json = File.ReadAllText(Path.Combine(directory, "profiles", "thermals", "coremax.json"));
            Assert.Contains("\"Sensor\": \"CpuCoreMax\"", json);
            var loaded = store.Load<ThermalProfile>("coremax");
            Assert.NotNull(loaded);
            Assert.Equal(SensorId.CpuCoreMax, loaded.Fans[0].Sensor);

            // Profiles written before the source existed keep their meaning, by name or number.
            const string legacyJson =
                "{\"Name\":\"legacy\",\"Fans\":[" +
                "{\"Id\":50,\"Name\":\"CPU_FAN\",\"Sensor\":\"CpuCore\",\"Mode\":1,\"FixedPwm\":30,\"HysteresisC\":2," +
                "\"SmoothingStepPercent\":8,\"Points\":[{\"Temperature\":40,\"Pwm\":25},{\"Temperature\":85,\"Pwm\":100}]}," +
                "{\"Id\":54,\"Name\":\"TOP_FAN\",\"Sensor\":3,\"Mode\":1,\"FixedPwm\":30,\"HysteresisC\":2," +
                "\"SmoothingStepPercent\":8,\"Points\":[{\"Temperature\":30,\"Pwm\":25}]}]}";
            File.WriteAllText(Path.Combine(directory, "profiles", "thermals", "legacy.json"), legacyJson);

            var legacy = store.Load<ThermalProfile>("legacy");
            Assert.NotNull(legacy);
            Assert.Equal(SensorId.CpuCore, legacy.Fans[0].Sensor);
            Assert.Equal(SensorId.Ambient2, legacy.Fans[1].Sensor);

            // No existing SensorId value moved: the new source is the unused byte next to CpuCore.
            Assert.Equal(0x22, (byte)SensorId.CpuCore);
            Assert.Equal(0x23, (byte)SensorId.CpuCoreMax);
            Assert.False(SensorId.CpuCoreMax.IsDrive());
        }

        [Fact]
        public void ThermalsViewModel_CpuCoreDieShowsFallbackDash_WhenPawnIoIsUnavailable()
        {
            // The new header reading renders "-- °C" while PawnIO is absent, and the real die
            // temperature once the backend is ready.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var pawn = new FakePawnIoOcService { IsReady = true, PackageDieTemperatureC = 73 };
            var fans = new[]
            {
                new FanConfig
                {
                    Id = FanId.Cpu, Name = "CPU_FAN", Sensor = SensorId.CpuAmbient1,
                    Points = FanConfig.DefaultCurve(SensorId.CpuAmbient1)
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
            var engine = new FanCurveEngine(hardware, new FakeLog(), fans, null, null, null, pawn);
            var vm = new ViewModels.ThermalsViewModel(engine, new FakeProfileStore(), new FakeLog());
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);
                engine.PollOnce(0.016);
                vm.RefreshTelemetryForTests();

                Assert.Equal("73 °C", vm.CpuCoreDieTemperatureText);

                // PawnIO goes away: the header must fall back to "-- °C", never a stale die value.
                pawn.IsReady = false;
                pawn.PackageDieTemperatureC = -1;
                engine.PollOnce(0.016);
                vm.RefreshTelemetryForTests();
                Assert.Equal("-- °C", vm.CpuCoreDieTemperatureText);
            }
            finally { engine.Dispose(); }
        }

        /// <summary>
        /// Regression guard for the critical FIXED bug: PollConfig.Evaluate once fell through
        /// to the curve points on every channel, so the typed percentage was ignored entirely.
        /// </summary>
        [Fact]
        public void FixedMode_AppliesTheTypedPercentage_NotTheCurvePoints()
        {
            // At 41 °C the curve would command 41%; FIXED must override it with the typed value.
            // PollOnce(1.0) is a full one-second pass, so the instant FIXED rate (1000%/s)
            // lands exactly on the target and the assertion stays deterministic regardless of
            // how the coalesced force polls interleave with this explicit pass.
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();

                engine.SetMode(FanId.Cpu, FanControlMode.Fixed);
                engine.SetFixedPwm(FanId.Cpu, 75);
                engine.PollOnce(1.0);

                Assert.True(hardware.LastSetPwm.TryGetValue(FanId.Cpu, out var applied));
                Assert.Equal(75, applied);

                // Changing the value again updates the hardware write immediately as well.
                engine.SetFixedPwm(FanId.Cpu, 45);
                engine.PollOnce(1.0);

                Assert.True(hardware.LastSetPwm.TryGetValue(FanId.Cpu, out var reapplied));
                Assert.Equal(45, reapplied);
            }
            finally { engine.Dispose(); }
        }

        /// <summary>
        /// PollAsync edit passes run with deltaTime = 0; a FIXED channel must still move so the
        /// mode switch applies on the immediate pass instead of waiting for the next tick.
        /// </summary>
        [Fact]
        public void FixedMode_AppliesOnTheImmediateEditPass_WithZeroDeltaTime()
        {
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();

                engine.SetMode(FanId.Top, FanControlMode.Fixed);
                engine.SetFixedPwm(FanId.Top, 80);
                // deltaTime = 0 exactly like the coalesced UI edit pass.
                engine.PollOnce(0);

                Assert.True(hardware.LastSetPwm.TryGetValue(FanId.Top, out var applied));
                Assert.Equal(80, applied);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CurveMode_StillRamps_WithSlewRates()
        {
            // After the FIXED fix, the regular curve path keeps its slew-rate behaviour: a
            // single 16 ms tick never jumps the channel to its target (an instant-jump bug
            // would write the full curve target here instead of leaving the seeded value).
            var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
            var engine = TestFakes.CreateFanEngine(hardware);
            try
            {
                engine.Start();

                engine.PollOnce(0.016);

                Assert.False(hardware.LastSetPwm.ContainsKey(FanId.Cpu),
                    "A 16 ms curve tick must not jump the channel to its 41% target; " +
                    "the slew rate moves it gradually with write-on-change only.");
            }
            finally { engine.Dispose(); }
        }

        // ---- CPU: Smart Zone (virtual SensorId.CpuSmart observer) -----------------------------

        /// <summary>
        /// CPU channel driven by the virtual observer, the other two by the physical CPU-zone
        /// thermistor, plus an injectable deterministic load/clock source.
        /// </summary>
        private static FanCurveEngine CreateCpuSmartEngine(FakeHardware hardware, FakeCpuTelemetry telemetry)
        {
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
            return new FanCurveEngine(hardware, new FakeLog(), fans, null, null, telemetry.Read)
            {
                PollIntervalMs = 60000
            };
        }

        [Fact]
        public void CpuSmart_FiltersShortBurst_AndRampsOnSustainedLoad()
        {
            // Balanced tuning (rise 8 s / fall 24 s / lead +30 C / deadzone 12 %) on a cool
            // board (32 C CPU zone, 43 C case): idle load below the deadzone never boosts, a
            // single 1 s burst is heavily damped, and sustained load walks the Lead-Lag
            // estimate toward ~62 C - above the physical reading, never stacked on a soaked one.
            var hardware = new FakeHardware { Cpu = 32, Gpu = 47, Chassis = 43 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            var engine = CreateCpuSmartEngine(hardware, telemetry);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false); // deterministic: no background tick during assertions

                // Idle: 8 % load sits below the 12 % deadzone, so the estimate stays physical.
                for (var i = 0; i < 5; i++) engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var idleTemp));
                Assert.Equal(32, idleTemp);

                // One 1 s full-load burst: alpha = 1 - e^(-1/8) ~ 0.12, so the lead is about
                // 30 * 0.12 = 3.5 C - far away from the +30 C sustained lead.
                telemetry.LoadRatio = 1.0;
                engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var burstTemp));
                Assert.InRange(burstTemp, 33, 40);
                Assert.True(burstTemp < 32 + 30 / 2.0,
                    $"A 1 s burst must stay damped (got {burstTemp} C, half of the sustained lead would be 47 C).");

                // Sustained load: after 60 one-second ticks the RC filter is within 0.06 % of
                // its target, so the envelope reaches 32 + 30 = 62 C (anchor = mbCpu here).
                for (var i = 0; i < 59; i++) engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var sustainedTemp));
                Assert.Equal(62, sustainedTemp);

                // The virtual reading is also served through the generic sensor lookup path.
                Assert.True(engine.TryGetLiveSensorTemperature(SensorId.CpuSmart, out var viaSensor));
                Assert.Equal(62, viaSensor);

                // Snapshot diagnostics stay consistent with the published estimate, including
                // the real (non-doubled) offset above the physical MB CPU Zone reading.
                var snapshot = engine.GetCpuSmartSnapshot();
                Assert.Equal(32, snapshot.MbCpuC);
                Assert.Equal(43, snapshot.MbCaseC);
                Assert.Equal(100, snapshot.LoadPercent);
                Assert.Equal(3600, snapshot.ClockMhz);
                Assert.Equal(30, snapshot.BoostC);
                Assert.Equal(62, snapshot.SmartTempC);
                Assert.Equal(CpuSmartProfile.Balanced, snapshot.Profile);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CpuSmart_CompressesBoost_WhenMotherboardIsAlreadyHot()
        {
            // Prime95 (166 W) finding: the socket thermistor itself reaches 64 C while the case
            // stays at 31 C. The additive model stacked +30 C on top (fake ~78 C); the Lead-Lag
            // envelope anchors at case+5 = 36 C and lands at ~66 C - inside the physical reality.
            var hardware = new FakeHardware { Cpu = 64, Gpu = 47, Chassis = 31 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 1.0 };
            var engine = CreateCpuSmartEngine(hardware, telemetry);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                for (var i = 0; i < 60; i++) engine.PollOnce(1.0);

                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var hotTemp));
                Assert.InRange(hotTemp, 64, 67);
                Assert.True(hotTemp < 72,
                    $"A heat-soaked board must not get the boost stacked on top (got {hotTemp} C, " +
                    "the old additive model produced ~78 C).");

                // The published offset above the physical reading collapses to ~2 C instead
                // of the full +30 C lead.
                var snapshot = engine.GetCpuSmartSnapshot();
                Assert.Equal(64, snapshot.MbCpuC);
                Assert.Equal(31, snapshot.MbCaseC);
                Assert.InRange(snapshot.BoostC, 0, 3);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CpuSmart_LeadsTheColdBoardAtLoadStart()
        {
            // Cold start under full load (38 C CPU zone, 31 C case): the Lead-Lag estimate must
            // run ahead of the physical thermistor while the socket area is still warming up -
            // about +20...26 C after 10-15 s, which is the whole point of the virtual sensor.
            var hardware = new FakeHardware { Cpu = 38, Gpu = 47, Chassis = 31 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 1.0 };
            var engine = CreateCpuSmartEngine(hardware, telemetry);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                // After 5 s the lead is already visible (~+12 C)...
                for (var i = 0; i < 5; i++) engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var earlyTemp));
                Assert.Equal(50, earlyTemp);

                // ...and after 15 s it reaches the documented +20...26 C window
                // (anchor = case + 5 = 36 C, lead 0.847 * 30 C -> 61 C, +23 C over the board).
                for (var i = 0; i < 10; i++) engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var leadTemp));
                Assert.Equal(61, leadTemp);
                Assert.InRange(leadTemp - 38, 20, 26);

                var snapshot = engine.GetCpuSmartSnapshot();
                Assert.Equal(38, snapshot.MbCpuC);
                Assert.Equal(31, snapshot.MbCaseC);
                Assert.Equal(23, snapshot.BoostC);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CpuSmart_NeverTriggersThermalAlertBoost_WhenMbCpuIsCool()
        {
            // Sustained CPU load drives the virtual estimate to ~62 C - past a 50 C alert
            // threshold - while the physical motherboard sensor stays at 32 C. TEMP ALERT must
            // judge the physical reading, so neither the red pulse nor EMERGENCY BOOST fires.
            var hardware = new FakeHardware { Cpu = 32, Gpu = 47, Chassis = 43 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 1.0 };
            var engine = CreateCpuSmartEngine(hardware, telemetry);
            var settings = new AppSettings { ThermalAlertEnabled = true, ThermalAlertThresholdC = 50 };
            var led = new LedControllerService(hardware, new FakeLog());
            led.Initialize(settings);
            var alert = new ThermalAlertService(led, engine, null, settings, new FakeLog());
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                for (var i = 0; i < 60; i++) engine.PollOnce(1.0);

                // The synthetic lead is real and high: a regression that lets TEMP ALERT read
                // the virtual channel temperature would immediately cross the 50 C threshold.
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var smartTemp));
                Assert.True(smartTemp >= 60, $"Sustained load must boost the estimate (got {smartTemp} C).");

                alert.Refresh();

                Assert.Equal(32, alert.MaxTemperatureC);
                Assert.False(alert.AlertActive,
                    "CPU load alone must never pulse the LEDs or engage EMERGENCY BOOST.");
                Assert.False(engine.AlertBoostActive);
            }
            finally { alert.Dispose(); engine.Dispose(); }
        }

        [Fact]
        public void PollOnce_CpuSmartChannel_SeesTheFreshEstimateInTheSameTick()
        {
            // The observer must advance BEFORE the channel loop: a CPU: Smart Zone channel,
            // the tile telemetry and a fresh SetCpuSmartTuning preset all have to read the
            // estimate computed in THIS pass. The old ordering left the channel one tick
            // behind on every load jump and every preset switch.
            var hardware = new FakeHardware { Cpu = 32, Gpu = 47, Chassis = 43 };
            var telemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            var engine = CreateCpuSmartEngine(hardware, telemetry);
            try
            {
                engine.Start();
                engine.Stop(restoreAuto: false);

                // Idle: below the deadzone the estimate stays physical.
                for (var i = 0; i < 5; i++) engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var idleChannel));
                Assert.Equal(32, idleChannel);

                // Load jump: the SAME pass must publish the new estimate into the channel
                // telemetry - not the previous tick's stale value.
                telemetry.LoadRatio = 1.0;
                engine.PollOnce(1.0);
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var loadedChannel));
                Assert.True(loadedChannel > 32,
                    $"The CpuSmart channel must see the fresh estimate in the same tick (got {loadedChannel} C).");
                Assert.True(engine.TryGetLiveCpuSmartTemperature(out var smartTemp));
                Assert.Equal(smartTemp, loadedChannel);

                // The tuning path is equally immediate: switching to FAST recomputes with
                // dt = 0 and the very next pass carries it into the channel telemetry.
                for (var i = 0; i < 59; i++) engine.PollOnce(1.0);   // saturate under Balanced
                engine.SetCpuSmartTuning(CpuSmartTuning.ForPreset(CpuSmartProfile.Fast));
                engine.PollOnce(0);
                Assert.True(engine.TryGetLiveTemperature(FanId.Cpu, out var fastChannel));
                Assert.Equal(engine.GetCpuSmartSnapshot().SmartTempC, fastChannel);
                Assert.NotEqual(loadedChannel, fastChannel);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void CpuSmart_GamingPartialLoad_GetsUsefulLeadBelowFullLoad()
        {
            // A 2-4 thread game: 25 % total CPU with the cores running at 4.3 GHz against a
            // 3.6 GHz base (freq ratio ~1.19, real Turbo headroom). The old convex 1.25 curve
            // produced only ~+3 C here; the concave 0.80 curve plus the capped Turbo component
            // must deliver a clearly useful, but still sub-saturation, lead.
            var hardware = new FakeHardware { Cpu = 32, Gpu = 47, Chassis = 43 };
            var gamingTelemetry = new FakeCpuTelemetry
            {
                LoadRatio = 0.25,
                ClockMhz = 4300.0,
                BaseMhz = 3600.0
            };
            var gaming = CreateCpuSmartEngine(hardware, gamingTelemetry);
            var fullTelemetry = new FakeCpuTelemetry
            {
                LoadRatio = 1.0,
                ClockMhz = 4300.0,
                BaseMhz = 3600.0
            };
            var full = CreateCpuSmartEngine(hardware, fullTelemetry);
            try
            {
                gaming.Start();
                gaming.Stop(restoreAuto: false);
                for (var i = 0; i < 60; i++) gaming.PollOnce(1.0);
                var gamingSnapshot = gaming.GetCpuSmartSnapshot();

                full.Start();
                full.Stop(restoreAuto: false);
                for (var i = 0; i < 60; i++) full.PollOnce(1.0);
                var fullSnapshot = full.GetCpuSmartSnapshot();

                // Saturated partial load: powerProxy ~0.36 -> about +11 C, far above the old
                // curve's ~+3 C but below the +30 C full-load lead.
                Assert.InRange(gamingSnapshot.BoostC, 9, 15);
                Assert.True(gamingSnapshot.BoostC >= 9,
                    $"A 25 % / Turbo game load must produce a useful lead (got +{gamingSnapshot.BoostC} C).");
                Assert.Equal(30, fullSnapshot.BoostC);
                Assert.True(fullSnapshot.BoostC >= gamingSnapshot.BoostC + 15,
                    $"Full load ({fullSnapshot.BoostC} C) must still lead well above the game case " +
                    $"({gamingSnapshot.BoostC} C).");

                Assert.True(gaming.TryGetLiveCpuSmartTemperature(out var gamingTemp));
                Assert.Equal(32 + gamingSnapshot.BoostC, gamingTemp);
            }
            finally { gaming.Dispose(); full.Dispose(); }
        }

        [Fact]
        public void CpuSmart_ShortBackgroundSpike_CoolsFasterThanFullSoak()
        {
            // A single 2 s background burst only lightly excites the die. After it stops the
            // adaptive fall tau (35 % at heat 0 -> 100 % at heat >= 0.45) must shed the small
            // remaining lead much faster than a socket that sat at saturation for a minute.
            var hardware = new FakeHardware { Cpu = 32, Gpu = 47, Chassis = 43 };
            const int baselineC = 32;

            var spikeTelemetry = new FakeCpuTelemetry { LoadRatio = 0.08 };
            var spike = CreateCpuSmartEngine(hardware, spikeTelemetry);
            var soakTelemetry = new FakeCpuTelemetry { LoadRatio = 1.0 };
            var soak = CreateCpuSmartEngine(hardware, soakTelemetry);
            try
            {
                spike.Start();
                spike.Stop(restoreAuto: false);
                spikeTelemetry.LoadRatio = 1.0;
                spike.PollOnce(2.0);
                Assert.True(spike.TryGetLiveCpuSmartTemperature(out var spikePeakC));

                soak.Start();
                soak.Stop(restoreAuto: false);
                for (var i = 0; i < 60; i++) soak.PollOnce(1.0);
                Assert.True(soak.TryGetLiveCpuSmartTemperature(out var soakPeakC));

                // Back to idle for both: the same 10 s of cooling.
                spikeTelemetry.LoadRatio = 0.08;
                for (var i = 0; i < 10; i++) spike.PollOnce(1.0);
                Assert.True(spike.TryGetLiveCpuSmartTemperature(out var spikeAfterC));
                for (var i = 0; i < 10; i++) soak.PollOnce(1.0);
                Assert.True(soak.TryGetLiveCpuSmartTemperature(out var soakAfterC));

                var spikePeakBoost = spikePeakC - baselineC;
                var soakPeakBoost = soakPeakC - baselineC;
                var spikeRemaining = spikeAfterC - baselineC;
                var soakRemaining = soakAfterC - baselineC;

                Assert.Equal(7, spikePeakBoost);       // 2 s at full proxy -> ~0.22 heat
                Assert.Equal(30, soakPeakBoost);       // 60 s saturates the Lead-Lag envelope
                Assert.True(spikeRemaining * 2 <= spikePeakBoost,
                    $"The short spike must lose at least half of its lead in 10 s (left {spikeRemaining} C of {spikePeakBoost} C).");
                Assert.True(soakRemaining * 2 > soakPeakBoost,
                    $"The soaked socket must still hold most of its lead after 10 s (left {soakRemaining} C of {soakPeakBoost} C).");
                Assert.True(spikeAfterC <= baselineC + 4,
                    $"A background spike must return close to idle quickly (got {spikeAfterC} C after 10 s).");
                Assert.True(soakAfterC >= baselineC + 15,
                    $"A soaked socket must keep its thermal inertia (got {soakAfterC} C after 10 s).");
            }
            finally { spike.Dispose(); soak.Dispose(); }
        }

        [Fact]
        public void AppSettings_CpuSmartLoadExponent_DefaultsAndClamps()
        {
            var settings = new AppSettings();
            Assert.Equal(0.80, settings.CpuSmartLoadExponent, 3);
            Assert.Equal(CpuSmartTuning.DefaultLoadExponent, settings.GetCpuSmartTuning().LoadExponent, 3);

            settings.CpuSmartLoadExponent = 0.10;
            settings.NormalizeCpuSmart();
            Assert.Equal(0.50, settings.CpuSmartLoadExponent, 3);

            settings.CpuSmartLoadExponent = 5.0;
            settings.NormalizeCpuSmart();
            Assert.Equal(2.00, settings.CpuSmartLoadExponent, 3);

            settings.CpuSmartLoadExponent = double.NaN;
            settings.NormalizeCpuSmart();
            Assert.Equal(0.80, settings.CpuSmartLoadExponent, 3);

            // ToJson/Save normalize, and Load clamps a hand-edited config.json.
            settings.CpuSmartLoadExponent = 1.75;
            Assert.Contains("\"CpuSmartLoadExponent\": 1.75", settings.ToJson());

            var path = Path.Combine(Path.GetTempPath(),
                "awr7plus-cpusmart-exponent-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(path, "{\"CpuSmartLoadExponent\": 9.5}");
                Assert.Equal(2.00, AppSettings.Load(path).CpuSmartLoadExponent, 3);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public void ReadEffectiveCpuClockMhz_SeedsSilently_AndStaysSaneOnRapidCalls()
        {
            // The engine's default telemetry now feeds the PDH-backed effective clock. The
            // first call only seeds the in-box rate counter and returns the raw API fallback;
            // an immediate second call takes the minimum-gap guard path. On any machine both
            // must stay inside a plausible clock envelope (or NaN) without throwing, and the
            // whole path is pure user-mode: no WMI session, no driver, no locale dependency.
            // (Static PDH state is shared with other test classes, so only envelope checks
            // are deterministic here - never exact equality between the two calls.)
            var first = NativeTelemetryService.ReadEffectiveCpuClockMhz();
            Assert.True(double.IsNaN(first) || (first > 0 && first < 10000),
                $"First (seed) call returned {first} MHz.");

            var second = NativeTelemetryService.ReadEffectiveCpuClockMhz();
            Assert.True(double.IsNaN(second) || (second > 0 && second < 10000),
                $"Rapid second call returned {second} MHz.");

            // Once the 400 ms floor has passed, the full collect + format path must run on
            // the real machine without throwing and stay inside the same envelope (the real
            // Turbo-aware effective clock, or the silent raw fallback where the counter is
            // unavailable).
            Thread.Sleep(450);
            var formatted = NativeTelemetryService.ReadEffectiveCpuClockMhz();
            Assert.True(double.IsNaN(formatted) || (formatted > 0 && formatted < 10000),
                $"Post-gap formatted call returned {formatted} MHz.");
        }

        [Fact]
        public void PdhFmtCountervalue_UsesTheExactWinX64Layout()
        {
            // Regression guard for the silent PDH failure that made CPU SMART keep showing
            // the coarse base clock: the native PDH_FMT_COUNTERVALUE puts the DWORD CStatus
            // FIRST at offset 0, then 4 alignment bytes, then the 8-byte value union at
            // offset 8. A swapped Sequential layout read garbage as the status (and read the
            // status bits as part of the double), so every formatted read failed and the
            // engine fell back to ReadCpuClockMhz forever.
            Assert.True(Environment.Is64BitProcess, "The release build is win-x64 only.");

            var type = typeof(NativeTelemetryService).GetNestedType("PDH_FMT_COUNTERVALUE",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(type);
            Assert.Equal(16, Marshal.SizeOf(type));

            var fields = type.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var cStatus = Assert.Single(fields, field => field.Name == "CStatus");
            var doubleValue = Assert.Single(fields, field => field.Name == "DoubleValue");
            Assert.Equal(0, Assert.IsType<FieldOffsetAttribute>(
                cStatus.GetCustomAttribute(typeof(FieldOffsetAttribute))).Value);
            Assert.Equal(8, Assert.IsType<FieldOffsetAttribute>(
                doubleValue.GetCustomAttribute(typeof(FieldOffsetAttribute))).Value);
        }
    }
}
