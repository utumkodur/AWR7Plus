using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless verification of the derived PawnIO SENSORS metrics: the hottest-core temperature,
    /// the TjMax distance, uncore power and the APERF/MPERF effective clock, plus the service
    /// reads they are built from. No driver, DLL, module or real MSR is ever touched: the pure
    /// formulas are checked directly, the service runs over <see cref="FakeMsrTransport"/> and the
    /// SENSORS rows over <see cref="FakePawnIoOcService"/>.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class PawnIoTelemetryMetricsTests
    {
        // ---- Pure formulas (PawnIoOcService statics) ---------------------------------------

        [Theory]
        [InlineData(100.0, 0.0, 62.0, 38.0)]    // stock TjMax, no offset
        [InlineData(100.0, 10.0, 62.0, 28.0)]   // a TCC activation offset lowers the throttle point
        [InlineData(100.0, 10.0, 88.5, 1.5)]    // nearly throttling
        [InlineData(100.0, 0.0, 100.0, 0.0)]    // exactly at the throttle point
        [InlineData(100.0, 5.0, 103.0, 0.0)]    // beyond it: clamped at zero, never negative
        public void TjMaxDistance_IsTheHeadroomToTheEffectiveThrottlePoint(double tjMaxC, double tccOffsetC,
            double coreMaxC, double expectedC)
            => Assert.Equal(expectedC, PawnIoOcService.ComputeTjMaxDistance(tjMaxC, tccOffsetC, coreMaxC));

        [Theory]
        [InlineData(double.NaN, 0.0, 60.0)]     // no TjMax
        [InlineData(100.0, double.NaN, 60.0)]   // TCC offset unknown: assuming 0 would overstate the headroom
        [InlineData(100.0, 0.0, double.NaN)]    // no core reading
        public void TjMaxDistance_IsUnavailable_WhenAnyInputIsUnknown(double tjMaxC, double tccOffsetC,
            double coreMaxC)
            => Assert.True(double.IsNaN(PawnIoOcService.ComputeTjMaxDistance(tjMaxC, tccOffsetC, coreMaxC)));

        [Fact]
        public void UncorePower_IsPackageMinusIaCores_AndNeverNegative()
        {
            Assert.Equal(12.5, PawnIoOcService.ComputeUncorePower(95.0, 82.5));

            // Two separately sampled counters can put the IA reading slightly above the package
            // reading on an idle package: that is noise, not a negative consumption.
            Assert.Equal(0.0, PawnIoOcService.ComputeUncorePower(20.0, 20.4));

            Assert.True(double.IsNaN(PawnIoOcService.ComputeUncorePower(double.NaN, 20.0)));
            Assert.True(double.IsNaN(PawnIoOcService.ComputeUncorePower(40.0, double.NaN)));
        }

        [Fact]
        public void EffectiveClock_ScalesTheAperfMperfRatioByTheNonTurboBaseClock()
        {
            // i7-8700K: max non-turbo ratio 36 x 100 MHz = 3600 MHz TSC rate. APERF advancing
            // 19.44 % faster than MPERF over the interval is a 4300 MHz average core clock.
            Assert.Equal(4300.0, PawnIoOcService.ComputeEffectiveClockMhz(36, 4_300_000UL, 3_600_000UL));
            Assert.Equal(3600.0, PawnIoOcService.ComputeEffectiveClockMhz(36, 123_456UL, 123_456UL));
        }

        [Fact]
        public void EffectiveClock_IsUnavailable_WithoutAMovingReferenceCounterOrABaseRatio()
        {
            // A core that stayed asleep: MPERF did not advance, so there is no measurable interval.
            Assert.True(double.IsNaN(PawnIoOcService.ComputeEffectiveClockMhz(36, 500UL, 0UL)));

            // Without the base ratio the counter ratio cannot be turned into MHz.
            Assert.True(double.IsNaN(PawnIoOcService.ComputeEffectiveClockMhz(0, 500UL, 500UL)));
            Assert.True(double.IsNaN(PawnIoOcService.ComputeEffectiveClockMhz(-1, 500UL, 500UL)));
        }

        // ---- PawnIoOcService: TCC activation offset, hottest core, APERF / MPERF ------------

        [Fact]
        public void TccActivationOffset_IsReadTogetherWithTjMax_FromBits27To24()
        {
            var transport = new FakeMsrTransport();
            // MSR 0x1A2: TCC activation offset 10 in bits 27:24, TjMax 100 in bits 23:16.
            transport.Registers[Msr.TemperatureTarget] = (10UL << 24) | (100UL << 16);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.Equal(100.0, service.TjMaxC);
            Assert.Equal(10.0, service.TccActivationOffsetC);
        }

        [Fact]
        public void TccActivationOffset_IsUnknown_WhileTheRegisterCannotBeRead()
        {
            var transport = new FakeMsrTransport();
            transport.RejectedRegisters.Add(Msr.TemperatureTarget);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(double.IsNaN(service.TjMaxC));
            Assert.True(double.IsNaN(service.TccActivationOffsetC));
        }

        /// <summary>
        /// Per-core reads pin the calling thread to cores 0..5, which needs six logical
        /// processors; on a smaller host those tests have nothing they can verify.
        /// </summary>
        private static bool CanPinEveryCore => Environment.ProcessorCount >= PawnIoOcService.PhysicalCoreCount;

        [Fact]
        public void TryReadCoreMaxTemperature_ReturnsTheHottestCoreAgainstTjMax()
        {
            if (!CanPinEveryCore) return;

            var transport = new FakeMsrTransport();
            transport.Registers[Msr.TemperatureTarget] = 100UL << 16;
            // The service reads MSR 0x19C once per pinned core, so the queue is the per-core
            // DTS readout 38, 20, 45, 38, 38, 38, i.e. 62, 80, 55, ... °C: the hottest core wins.
            transport.ReadSequences[Msr.ThermStatus] = new Queue<ulong>(
                new ulong[] { 38, 20, 45, 38, 38, 38 }.Select(readout => readout << 16));
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.TryReadCoreMaxTemperature(out var coreMax));
            Assert.Equal(80, coreMax);
        }

        [Fact]
        public void TryReadCoreMaxTemperature_IsUnavailable_WithoutTjMaxOrWithoutAnyCoreReading()
        {
            if (!CanPinEveryCore) return;

            var noTjMax = new FakeMsrTransport();
            noTjMax.RejectedRegisters.Add(Msr.TemperatureTarget);
            using (var service = new PawnIoOcService(noTjMax, new FakeLog()))
            {
                service.SetEnabled(true);
                Assert.False(service.TryReadCoreMaxTemperature(out var temperature));
                Assert.Equal(-1, temperature);
            }

            var noCores = new FakeMsrTransport();
            noCores.Registers[Msr.TemperatureTarget] = 100UL << 16;
            noCores.RejectedRegisters.Add(Msr.ThermStatus);
            using var withoutCores = new PawnIoOcService(noCores, new FakeLog());
            withoutCores.SetEnabled(true);
            Assert.False(withoutCores.TryReadCoreMaxTemperature(out _));
        }

        [Fact]
        public void TryReadCoreMperfAperf_ReadsBothCounters_AndFailsWhenOneIsRejected()
        {
            if (!CanPinEveryCore) return;

            var transport = new FakeMsrTransport();
            transport.Registers[Msr.Mperf] = 3_600_000UL;
            transport.Registers[Msr.Aperf] = 4_300_000UL;
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.TryReadCoreMperfAperf(3, out var mperf, out var aperf));
            Assert.Equal(3_600_000UL, mperf);
            Assert.Equal(4_300_000UL, aperf);
            Assert.Equal(4300.0, PawnIoOcService.ComputeEffectiveClockMhz(36, aperf, mperf));

            // Out-of-range core, or one counter not on the module allow-list: false, never a value.
            Assert.False(service.TryReadCoreMperfAperf(PawnIoOcService.PhysicalCoreCount, out _, out _));
            transport.RejectedRegisters.Add(Msr.Aperf);
            Assert.False(service.TryReadCoreMperfAperf(0, out _, out _));
        }

        // ---- SENSORS rows (SensorService over a scripted PawnIO backend) --------------------

        private static SensorService CreateSensors(FakePawnIoOcService pawn)
        {
            var directory = Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));
            return new SensorService(new FakeHardware(), new FakeLog(), directory, Array.Empty<FanConfig>(),
                new Dictionary<string, string>(), pawnIo: pawn);
        }

        private static SensorRow Row(SensorService sensors, string key)
            => sensors.Rows.First(r => string.Equals(r.Key, key, StringComparison.Ordinal));

        private static void ScriptCoreReadout(FakePawnIoOcService pawn, int core, int dtsReadout)
            => pawn.CoreRegisterValues[(core, Msr.ThermStatus)] = (ulong)dtsReadout << 16;

        [Fact]
        public void PawnIoRows_SitInTheirRequestedPlacesInsideTheCpuHardwareSection()
        {
            using var sensors = CreateSensors(new FakePawnIoOcService());

            var pawnIoRows = sensors.Rows
                .Where(r => r.Key.StartsWith("pawnio.", StringComparison.Ordinal))
                .ToList();

            Assert.Equal(new[]
            {
                "pawnio.cpu.package.power",
                "pawnio.cpu.ia.power",
                "pawnio.cpu.uncore.power",       // right after CPU IA Cores Power
                "pawnio.cpu.core.vid",
                "pawnio.cpu.effective.clock",    // next to CPU Core VID
                "pawnio.cpu.package.die",
                "pawnio.cpu.core.max.temp",      // right before CPU Core #0
                "pawnio.cpu.tjmax.distance",     // right after CPU Core Max
                "pawnio.cpu.core0.temp",
                "pawnio.cpu.core1.temp",
                "pawnio.cpu.core2.temp",
                "pawnio.cpu.core3.temp",
                "pawnio.cpu.core4.temp",
                "pawnio.cpu.core5.temp"
            }, pawnIoRows.Select(r => r.Key));
            Assert.All(pawnIoRows, row => Assert.Equal("CPU HARDWARE (PAWNIO)", row.Subcategory));
        }

        [Fact]
        public void CoreMaxAndTjMaxDistance_FollowThePerCoreReadings_AndKeepStatistics()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, TjMaxC = 100.0, TccActivationOffsetC = 10.0 };
            // DTS readouts against TjMax 100: core 2 is the hottest at 59 °C, core 5 the coolest.
            ScriptCoreReadout(pawn, 0, 45); // 55 °C
            ScriptCoreReadout(pawn, 1, 52); // 48 °C
            ScriptCoreReadout(pawn, 2, 41); // 59 °C
            ScriptCoreReadout(pawn, 3, 58); // 42 °C
            ScriptCoreReadout(pawn, 4, 49); // 51 °C
            ScriptCoreReadout(pawn, 5, 63); // 37 °C
            using var sensors = CreateSensors(pawn);

            sensors.Refresh(force: true);

            Assert.Equal(59.0, Row(sensors, "pawnio.cpu.core2.temp").Current);
            Assert.Equal(59.0, Row(sensors, "pawnio.cpu.core.max.temp").Current);
            // Headroom to the throttle point: (100 - 10) - 59.
            Assert.Equal(31.0, Row(sensors, "pawnio.cpu.tjmax.distance").Current);

            // A hotter hottest core moves both rows and feeds min / max / average like any other.
            ScriptCoreReadout(pawn, 4, 36); // 64 °C is now the hottest
            sensors.Refresh(force: true);

            var coreMax = Row(sensors, "pawnio.cpu.core.max.temp");
            Assert.Equal(64.0, coreMax.Current);
            Assert.Equal(59.0, coreMax.Min);
            Assert.Equal(64.0, coreMax.Max);
            Assert.Equal(61.5, coreMax.Average);

            var distance = Row(sensors, "pawnio.cpu.tjmax.distance");
            Assert.Equal(26.0, distance.Current);
            Assert.Equal(26.0, distance.Min);
            Assert.Equal(31.0, distance.Max);
            Assert.Equal(28.5, distance.Average);
        }

        [Fact]
        public void CoreMax_IgnoresACoreWhoseReadWasRejected()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, TjMaxC = 100.0, TccActivationOffsetC = 0.0 };
            ScriptCoreReadout(pawn, 1, 60); // 40 °C
            ScriptCoreReadout(pawn, 2, 45); // 55 °C
            ScriptCoreReadout(pawn, 4, 70); // 30 °C
            pawn.RejectedCores.UnionWith(new[] { 0, 3, 5 });
            using var sensors = CreateSensors(pawn);

            sensors.Refresh(force: true);

            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.core0.temp").Current));
            Assert.Equal(55.0, Row(sensors, "pawnio.cpu.core.max.temp").Current);
            Assert.Equal(45.0, Row(sensors, "pawnio.cpu.tjmax.distance").Current);
        }

        [Fact]
        public void TjMaxDistance_IsNotAvailable_WhileTheTccOffsetIsUnknown()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, TjMaxC = 100.0, TccActivationOffsetC = double.NaN };
            ScriptCoreReadout(pawn, 0, 41);
            pawn.RejectedCores.UnionWith(new[] { 1, 2, 3, 4, 5 });
            using var sensors = CreateSensors(pawn);

            sensors.Refresh(force: true);

            // The hottest core is known, but without the offset the headroom would be overstated.
            Assert.Equal(59.0, Row(sensors, "pawnio.cpu.core.max.temp").Current);
            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.tjmax.distance").Current));
            Assert.StartsWith("--", Row(sensors, "pawnio.cpu.tjmax.distance").CurrentText);
        }

        [Fact]
        public void CoreMaxAndTjMaxDistance_AreNotAvailable_WithoutTjMax()
        {
            var pawn = new FakePawnIoOcService { IsReady = true }; // TjMax NaN, as before the first MSR read
            ScriptCoreReadout(pawn, 0, 41);
            using var sensors = CreateSensors(pawn);

            sensors.Refresh(force: true);

            // Without TjMax a DTS readout cannot be turned into a temperature at all.
            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.core0.temp").Current));
            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.core.max.temp").Current));
            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.tjmax.distance").Current));
        }

        [Fact]
        public void UncorePower_IsPackageMinusIaCoresPower_ClampedAtZero_OrNotAvailable()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, RapEnergyUnitJ = 1.0 / 16384 };
            pawn.RegisterValues[Msr.PkgEnergyStatus] = 1000;
            pawn.RegisterValues[Msr.Pp0EnergyStatus] = 600;
            using var sensors = CreateSensors(pawn);

            // First pass: the energy counters are only seeded, so every power row is still "--".
            sensors.Refresh(force: true);
            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.uncore.power").Current));

            // Second pass: package +1000 units, IA cores +700 units -> 300 units outside the cores.
            pawn.RegisterValues[Msr.PkgEnergyStatus] = 2000;
            pawn.RegisterValues[Msr.Pp0EnergyStatus] = 1300;
            sensors.Refresh(force: true);

            var packagePower = Row(sensors, "pawnio.cpu.package.power").Current;
            var iaPower = Row(sensors, "pawnio.cpu.ia.power").Current;
            var uncore = Row(sensors, "pawnio.cpu.uncore.power");
            Assert.True(packagePower > 0 && iaPower > 0);
            Assert.Equal(packagePower - iaPower, uncore.Current);
            Assert.True(uncore.Current > 0);

            // IA advancing faster than the package is sampling noise: clamped at 0 W.
            pawn.RegisterValues[Msr.PkgEnergyStatus] = 2600; // +600
            pawn.RegisterValues[Msr.Pp0EnergyStatus] = 2100; // +800
            sensors.Refresh(force: true);
            Assert.Equal(0.0, Row(sensors, "pawnio.cpu.uncore.power").Current);

            // A missing component (energy counters unreadable) leaves the row at "--".
            pawn.TryReadMsrResult = false;
            sensors.Refresh(force: true);
            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.uncore.power").Current));
            Assert.StartsWith("--", Row(sensors, "pawnio.cpu.uncore.power").CurrentText);
        }

        [Fact]
        public void EffectiveClock_SeedsOnTheFirstRefresh_ThenReportsTheFastestActiveCore()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 36 };
            pawn.CorePerfCounters[0] = (1_000_000UL, 1_000_000UL);
            pawn.CorePerfCounters[1] = (500_000UL, 400_000UL);
            pawn.CorePerfCounters[2] = (2_000_000UL, 1_800_000UL);
            using var sensors = CreateSensors(pawn);

            // First refresh: the counters are only seeded, there is no interval yet.
            sensors.Refresh(force: true);
            Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.effective.clock").Current));

            // Core 0 averages 4299.84 MHz, core 2 the 3600 MHz base clock, and core 1 stayed
            // asleep (its reference counter did not move): the fastest active core is reported.
            pawn.CorePerfCounters[0] = (2_000_000UL, 2_194_400UL);
            pawn.CorePerfCounters[2] = (3_000_000UL, 2_800_000UL);
            sensors.Refresh(force: true);
            Assert.Equal(4299.84, Row(sensors, "pawnio.cpu.effective.clock").Current, 6);

            // A core whose read now fails is left out; its next good read only re-seeds it.
            pawn.CorePerfCounters.Remove(0);
            pawn.CorePerfCounters[2] = (4_000_000UL, 3_400_000UL);
            sensors.Refresh(force: true);
            Assert.Equal(2160.0, Row(sensors, "pawnio.cpu.effective.clock").Current, 6);

            pawn.CorePerfCounters[0] = (5_000_000UL, 6_000_000UL); // would be 4320 MHz, but it is only a seed
            pawn.CorePerfCounters[2] = (5_000_000UL, 3_900_000UL); // half rate: 1800 MHz
            sensors.Refresh(force: true);
            Assert.Equal(1800.0, Row(sensors, "pawnio.cpu.effective.clock").Current, 6);

            pawn.CorePerfCounters[0] = (6_000_000UL, 7_200_000UL);
            sensors.Refresh(force: true);
            Assert.Equal(4320.0, Row(sensors, "pawnio.cpu.effective.clock").Current, 6);
        }

        [Fact]
        public void EffectiveClock_IsNotAvailable_WhenNoCoreMovedOrTheBaseRatioIsUnknown()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 36 };
            pawn.CorePerfCounters[0] = (1_000_000UL, 900_000UL);
            using (var sensors = CreateSensors(pawn))
            {
                sensors.Refresh(force: true); // seed
                sensors.Refresh(force: true); // counters unchanged: no measurable interval
                Assert.True(double.IsNaN(Row(sensors, "pawnio.cpu.effective.clock").Current));
                Assert.StartsWith("--", Row(sensors, "pawnio.cpu.effective.clock").CurrentText);
            }

            var noRatio = new FakePawnIoOcService { IsReady = true, MaxNonTurboRatio = 0 };
            noRatio.CorePerfCounters[0] = (1_000_000UL, 1_000_000UL);
            using var withoutRatio = CreateSensors(noRatio);
            withoutRatio.Refresh(force: true);
            noRatio.CorePerfCounters[0] = (2_000_000UL, 2_200_000UL);
            withoutRatio.Refresh(force: true);
            Assert.True(double.IsNaN(Row(withoutRatio, "pawnio.cpu.effective.clock").Current));
        }
    }
}
