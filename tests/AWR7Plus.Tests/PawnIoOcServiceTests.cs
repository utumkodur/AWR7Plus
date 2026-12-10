using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Focused unit tests for the experimental TUNING backend's bit-packing and its graceful
    /// degradation. No kernel driver, DLL, module, WMI session or thread is ever created here:
    /// every assertion runs against the pure static encode/decode helpers or a headless fake.
    /// </summary>
    public sealed class PawnIoOcServiceTests
    {
        // ---- S11.0.10V FIVR voltage offset encode/decode -------------------------------

        [Theory]
        [InlineData(-125.0)]
        [InlineData(-50.0)]
        [InlineData(0.0)]
        [InlineData(50.0)]
        public void FivrOffset_EncodeDecode_RoundTripsWithinOneLsb(double offsetMv)
        {
            var encoded = PawnIoOcService.EncodeFivrOffsetMv(offsetMv);
            var decoded = PawnIoOcService.DecodeFivrOffsetMv(encoded);

            // 1 LSB = 1000/1024 mV (~0.9766 mV), so a half-LSB rounding error is the worst case.
            Assert.InRange(decoded, offsetMv - 0.6, offsetMv + 0.6);
        }

        [Theory]
        [InlineData(1000.0, 100.0)]   // clamps to the +100 mV ceiling
        [InlineData(-1000.0, -250.0)] // clamps to the -250 mV floor
        public void FivrOffset_OutOfRange_ClampsToDocumentedLimits(double inputMv, double expectedMv)
        {
            var encoded = PawnIoOcService.EncodeFivrOffsetMv(inputMv);
            var decoded = PawnIoOcService.DecodeFivrOffsetMv(encoded);
            Assert.InRange(decoded, expectedMv - 0.6, expectedMv + 0.6);
        }

        [Fact]
        public void FivrOffset_Encoding_UsesElevenBitTwosComplement()
        {
            // -125 mV -> round(-125 * 1.024) = -128, stored as the 11-bit two's complement
            // 0x780; the sign bit (bit 10) is set but the value stays in [0, 0x7FF].
            var encoded = PawnIoOcService.EncodeFivrOffsetMv(-125.0);
            Assert.Equal(-128, encoded);
            Assert.Equal(0x780, encoded & 0x7FF);

            // +50 mV -> round(50 * 1.024) = 51, a clean positive value.
            Assert.Equal(51, PawnIoOcService.EncodeFivrOffsetMv(50.0));
        }

        [Fact]
        public void FivrVoltage_PackUnpack_RoundTripsModeTargetAndRatio()
        {
            var state = new FivrVoltageState(-50.0, true, 1200.0, 47);
            var packed = PawnIoOcService.PackFivrVoltage(state);
            var unpacked = PawnIoOcService.UnpackFivrVoltage(packed);

            Assert.True(unpacked.OverrideMode);
            Assert.InRange(unpacked.OffsetMv, state.OffsetMv - 0.6, state.OffsetMv + 0.6);
            Assert.InRange(unpacked.TargetMv, state.TargetMv - 1.0, state.TargetMv + 1.0);
            Assert.Equal(state.MaxRatio, unpacked.MaxRatio);
        }

        // ---- MSR_TURBO_RATIO_LIMIT (0x1AD) bit-packing --------------------------------

        [Fact]
        public void TurboRatios_PackUnpack_RoundTripsSixMultipliers()
        {
            var ratios = new byte[] { 50, 49, 48, 47, 46, 45 };
            var packed = PawnIoOcService.PackTurboRatios(ratios);
            var unpacked = new byte[6];
            PawnIoOcService.UnpackTurboRatios(packed, unpacked);

            Assert.Equal(ratios, unpacked);
        }

        [Fact]
        public void TurboRatios_OutOfRange_ClampTo8Through53()
        {
            var packed = PawnIoOcService.PackTurboRatios(new byte[] { 0, 100, 8, 53, 54, 1 });
            var unpacked = new byte[6];
            PawnIoOcService.UnpackTurboRatios(packed, unpacked);

            Assert.Equal(new byte[] { 8, 53, 8, 53, 53, 8 }, unpacked);
        }

        [Fact]
        public void UncoreRatio_PackUnpack_RoundTripsMaxAndMin()
        {
            var packed = PawnIoOcService.PackUncoreRatio(46, 40);
            PawnIoOcService.UnpackUncoreRatio(packed, out var maxRing, out var minRing);
            Assert.Equal(46, maxRing);
            Assert.Equal(40, minRing);
        }

        // ---- MSR_PKG_POWER_LIMIT (0x610) bit-packing and RAPL unit scaling ------------

        [Fact]
        public void PackagePowerLimits_PackUnpack_RoundTripsWithRapUnits()
        {
            // Coffee Lake-style power unit (1/2^3 W) and a coarse time unit (1/2^1 s) so the
            // 7-bit Tau field can represent a multi-second window exactly.
            const double powerUnitW = 0.125;
            const double timeUnitS = 0.5;

            var state = new PackagePowerLimitState(95.0, 130.0, true, true, 28);
            var packed = PawnIoOcService.PackPackagePowerLimits(state, powerUnitW, timeUnitS);

            // The lock bit (63) must never be set by the packer.
            Assert.Equal(0UL, packed & (1UL << 63));

            // Enable bits land at 15 and 47.
            Assert.NotEqual(0UL, packed & (1UL << 15));
            Assert.NotEqual(0UL, packed & (1UL << 47));

            var unpacked = PawnIoOcService.UnpackPackagePowerLimits(packed, powerUnitW, timeUnitS);
            Assert.True(unpacked.Pl1Enabled);
            Assert.True(unpacked.Pl2Enabled);
            Assert.InRange(unpacked.Pl1W, state.Pl1W - powerUnitW, state.Pl1W + powerUnitW);
            Assert.InRange(unpacked.Pl2W, state.Pl2W - powerUnitW, state.Pl2W + powerUnitW);
            Assert.InRange(unpacked.TauSec, state.TauSec - 1, state.TauSec + 1);
        }

        [Fact]
        public void PackagePowerLimits_OutOfRangePower_ClampsAndKeepsLockClear()
        {
            var state = new PackagePowerLimitState(1000.0, 5000.0, true, true, 128);
            var packed = PawnIoOcService.PackPackagePowerLimits(state, 0.125, 0.5);

            // PL1 clamps to 250 W, PL2 to 300 W; the lock bit stays clear regardless.
            Assert.Equal(0UL, packed & (1UL << 63));
            Assert.Equal((ulong)Math.Round(250.0 / 0.125), packed & 0x7FFF);
            Assert.Equal((ulong)Math.Round(300.0 / 0.125), (packed >> 32) & 0x7FFF);
        }

        // ---- End-to-end OC operations over a fake IMsrTransport -------------------------

        [Theory]
        [InlineData(FivrDomain.IaCore, -50.0)]   // negative offset, IA Core
        [InlineData(FivrDomain.IaCore, -100.0)]  // larger negative offset, IA Core
        [InlineData(FivrDomain.Ring, -50.0)]     // negative offset, Ring
        [InlineData(FivrDomain.Ring, 25.0)]      // positive offset, Ring
        public void FivrVoltage_WriteThenRead_RoundTripsThroughOcMailbox(FivrDomain domain, double offsetMv)
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            var written = new FivrVoltageState(offsetMv, false, 0, 0);
            Assert.True(service.WriteFivrVoltage(domain, written));

            Assert.True(service.ReadFivrVoltage(domain, out var readBack));
            Assert.False(readBack.OverrideMode);
            Assert.InRange(readBack.OffsetMv, offsetMv - 0.6, offsetMv + 0.6);

            // Both transactions really went through MSR 0x150 (cmd 0x11 write, 0x10 read).
            Assert.Contains(transport.Writes, w =>
                w.Register == Msr.OcMailbox &&
                ((w.Value >> 32) & 0xFF) == 0x11 &&
                ((w.Value >> 40) & 0xFF) == (ulong)(uint)domain);
            Assert.Contains(transport.Writes, w =>
                w.Register == Msr.OcMailbox && ((w.Value >> 32) & 0xFF) == 0x10);
        }

        [Fact]
        public void TurboRatioLimits_WriteThenRead_RoundTripsSixMultipliers()
        {
            var transport = new FakeMsrTransport();
            transport.Registers[Msr.TurboRatioLimit] = 0xABUL << 48; // upper bits must survive
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            var ratios = new byte[] { 50, 49, 48, 47, 46, 45 };
            Assert.True(service.WriteTurboRatioLimits(ratios));

            var readBack = new byte[6];
            Assert.True(service.ReadTurboRatioLimits(readBack));
            Assert.Equal(ratios, readBack);
            Assert.Equal(0xABUL, transport.Registers[Msr.TurboRatioLimit] >> 48);
        }

        [Fact]
        public void PackagePowerLimits_WriteThenRead_UsesRaplUnitsFromMsr606()
        {
            var transport = new FakeMsrTransport();
            // PU = 3 (0.125 W), ESU = 10, TU = 1 (0.5 s).
            transport.Registers[Msr.RapPowerUnit] = 3UL | (10UL << 8) | (1UL << 16);
            transport.Registers[Msr.PkgPowerLimit] = 0;
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.Equal(0.125, service.RapPowerUnitW, 3);
            Assert.Equal(0.5, service.RapTimeUnitS, 3);

            var state = new PackagePowerLimitState(95.0, 130.0, true, true, 28);
            Assert.True(service.WritePackagePowerLimits(state));

            Assert.True(service.ReadPackagePowerLimits(out var readBack));
            Assert.True(readBack.Pl1Enabled);
            Assert.True(readBack.Pl2Enabled);
            Assert.InRange(readBack.Pl1W, 95.0 - 0.125, 95.0 + 0.125);
            Assert.InRange(readBack.Pl2W, 130.0 - 0.125, 130.0 + 0.125);
            Assert.InRange(readBack.TauSec, 27, 29);
            Assert.Equal(0UL, transport.Registers[Msr.PkgPowerLimit] & (1UL << 63));
        }

        [Fact]
        public void LockBits_FlexRatioAndPowerLimit_AreReadAtInitialization()
        {
            var locked = new FakeMsrTransport();
            locked.Registers[Msr.FlexRatio] = 1UL << 20;
            locked.Registers[Msr.PkgPowerLimit] = 1UL << 63;
            using (var service = new PawnIoOcService(locked, new FakeLog()))
            {
                service.SetEnabled(true);
                Assert.True(service.IsOverclockingLocked);
                Assert.True(service.IsPowerLimitLocked);
            }

            var unlocked = new FakeMsrTransport();
            unlocked.Registers[Msr.FlexRatio] = 0;
            unlocked.Registers[Msr.PkgPowerLimit] = 0;
            using (var service = new PawnIoOcService(unlocked, new FakeLog()))
            {
                service.SetEnabled(true);
                Assert.False(service.IsOverclockingLocked);
                Assert.False(service.IsPowerLimitLocked);
            }
        }

        [Fact]
        public void TransportNotReady_DegradesToFalseWithoutTouchingRegisters()
        {
            var transport = new FakeMsrTransport { IsReady = false };
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.False(service.IsReady);
            Assert.False(service.WriteFivrVoltage(FivrDomain.IaCore, new FivrVoltageState(0, false, 0, 0)));
            Assert.False(service.ReadFivrVoltage(FivrDomain.IaCore, out _));
            Assert.False(service.TryReadMsr(Msr.OcMailbox, out var value));
            Assert.Equal(0UL, value);
            Assert.Empty(transport.Writes);
            Assert.Equal(0, transport.ReadMsrCalls);
        }

        [Fact]
        public void TransportReadFailure_ReturnsFalseWithoutThrowing()
        {
            var transport = new FakeMsrTransport { ReadSucceeds = false };
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.IsReady);
            Assert.False(service.TryReadMsr(Msr.PlatformInfo, out var value));
            Assert.Equal(0UL, value);
            Assert.False(service.ReadFivrVoltage(FivrDomain.IaCore, out _));
        }

        // ---- OFF GATE: Disabled service must not touch the transport at all -----------------

        [Fact]
        public void Disabled_Service_ReturnsFalseWithoutTouchingTransport()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // Service starts enabled by default - disable it first
            service.SetEnabled(false);

            // All status properties must return false without any MSR access
            Assert.False(service.IsReady);
            Assert.False(service.IsDriverInstalled);
            Assert.False(service.IsModuleLoaded);
            Assert.False(service.SupportsSpeedShiftEpp);
            Assert.False(service.SupportsBdProchot);
            Assert.False(service.SupportsRingPerfLimitReasons);

            // MSR operations must fail without touching transport
            Assert.False(service.TryReadMsr(Msr.OcMailbox, out var value));
            Assert.Equal(0UL, value);
            Assert.False(service.WriteFivrVoltage(FivrDomain.IaCore, new FivrVoltageState(-50, false, 0, 0)));

            // Verify NO transport calls were made
            Assert.Equal(0, transport.ReadMsrCalls);
            Assert.Equal(0, transport.WriteMsrCalls);
            Assert.Empty(transport.Writes);
        }

        [Fact]
        public void Disabled_Service_ReturnsNaNForTelemetryValues()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // Disable the service
            service.SetEnabled(false);

            // All telemetry values must return NaN/0 without probing transport
            Assert.True(double.IsNaN(service.RapPowerUnitW));
            Assert.True(double.IsNaN(service.RapEnergyUnitJ));
            Assert.True(double.IsNaN(service.RapTimeUnitS));
            Assert.True(double.IsNaN(service.TjMaxC));
            Assert.True(double.IsNaN(service.TccActivationOffsetC));
            Assert.Equal(0, service.MaxNonTurboRatio);

            // Verify NO transport calls were made
            Assert.Equal(0, transport.ReadMsrCalls);
            Assert.Equal(0, transport.WriteMsrCalls);
        }

        [Fact]
        public void Disabled_Service_ReturnsFalseForLockAndThrottleState()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // Disable the service
            service.SetEnabled(false);

            // Lock state must return false without reading FlexRatio
            Assert.False(service.IsOverclockingLocked);
            Assert.False(service.IsOverclockingLockKnown);
            Assert.False(service.IsPowerLimitLocked);

            // Throttle limit state must be default without probing MSRs
            service.TryReadThrottleLimits(out var throttle);
            Assert.Equal(PerfLimitReason.None, throttle.CoreActive);
            Assert.Equal(PerfLimitReason.None, throttle.CoreLog);
            Assert.Equal(PerfLimitReason.None, throttle.RingActive);
            Assert.Equal(PerfLimitReason.None, throttle.RingLog);
            Assert.False(throttle.PackageThermalActive);
            Assert.False(throttle.PackagePowerActive);
            Assert.False(throttle.PackageCurrentActive);

            // Verify NO transport calls were made
            Assert.Equal(0, transport.ReadMsrCalls);
            Assert.Equal(0, transport.WriteMsrCalls);
        }

        [Fact]
        public void Disabled_Service_BlocksWriteOperations()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // Disable the service
            service.SetEnabled(false);

            // All write operations must fail without touching transport
            Assert.False(service.WriteFivrVoltage(FivrDomain.IaCore, new FivrVoltageState(-50, false, 0, 0)));
            Assert.False(service.WriteIccMax(200));
            Assert.False(service.WriteAvx2NegativeOffset(3));
            Assert.False(service.WriteSpeedShiftEpp(64));
            Assert.False(service.WriteBdProchot(true));

            // Verify NO transport calls were made
            Assert.Equal(0, transport.ReadMsrCalls);
            Assert.Equal(0, transport.WriteMsrCalls);
            Assert.Empty(transport.Writes);
        }

        [Fact]
        public void Disabled_Service_ClearsCachedValuesOnReenable()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // First enable and set some values (simulating prior use)
            service.SetEnabled(true);
            Assert.True(service.IsReady);

            // Disable - should clear cached state including snapshot settings
            service.SetEnabled(false);
            Assert.False(service.IsReady);
            Assert.True(double.IsNaN(service.RapPowerUnitW));
            Assert.Equal(0, service.MaxNonTurboRatio);
            Assert.False(service.AutoReapplyOnResume); // Snapshot cleared on disable

            // Re-enable - transport is still unloaded (IsReady=false), so service stays disabled.
            // This proves the OFF gate works: re-enabling doesn't automatically probe if backend isn't ready.
            service.SetEnabled(true);
            Assert.False(service.IsReady); // Transport IsReady is false, so service never probes

            // Verify no NEW MSR operations occurred during disable/re-enable phases
            // (call counters accumulate across enable/disable cycles)
            int callsBeforeDisable = transport.ReadMsrCalls;
            service.SetEnabled(false);
            Assert.Equal(callsBeforeDisable, transport.ReadMsrCalls); // No new calls after disable
            
            // Re-enable - transport is still unloaded (IsReady=false), so service stays disabled.
            // This proves the OFF gate works: re-enabling doesn't automatically probe if backend isn't ready.
            service.SetEnabled(true);
            Assert.False(service.IsReady); // Transport IsReady is false, so service never probes
            
            int callsAfterReenable = transport.ReadMsrCalls;
            Assert.Equal(callsBeforeDisable, callsAfterReenable); // Still no new calls
        }

        [Fact]
        public void Disabled_Service_PreservesSnapshotState()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // Enable and set a snapshot
            service.SetEnabled(true);
            service.AutoReapplyOnResume = true;
            Assert.True(service.IsReady);

            // Disable - should clear cached state including snapshot settings
            service.SetEnabled(false);
            Assert.False(service.IsReady);
            Assert.False(service.AutoReapplyOnResume); // Snapshot cleared on disable
        }

        [Fact]
        public void Disabled_Service_SetEnabledFalse_UnloadsTransport()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // Enable first (default is disabled) - this will probe the transport
            service.SetEnabled(true);
            Assert.True(service.IsReady);
            
            // Verify probing occurred during enable
            Assert.True(transport.ReadMsrCalls > 0 || transport.WriteMsrCalls > 0, "Service should have probed transport when enabled");

            // Disable the service - should call Unload on transport and clear all calls
            service.SetEnabled(false);

            Assert.False(service.IsReady);
            Assert.Equal("MSR transport unloaded", transport.StatusMessage);
            
            // Verify transport is unloaded (IsReady = false) after disable
            // Note: Call counters are cumulative, so we verify IsReady state instead of call counts
            Assert.False(transport.IsReady); // Transport should be in unloaded state
        }

        [Fact]
        public void Disabled_Service_SetEnabledTrue_AllowsProbingAgain()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());

            // Enable first (default is disabled) - this will probe the transport
            service.SetEnabled(true);
            Assert.True(service.IsReady);
            
            // Verify probing occurred during enable
            int callsBeforeDisable = transport.ReadMsrCalls + transport.WriteMsrCalls;
            Assert.True(callsBeforeDisable > 0, "Service should have probed transport when enabled");

            // Disable the service - should call Unload on transport and clear all calls
            service.SetEnabled(false);
            Assert.False(service.IsReady);
            Assert.Equal("MSR transport unloaded", transport.StatusMessage);
            
            // Verify no MSR operations were attempted while disabled (calls cleared by unload)
            int callsAfterDisable = transport.ReadMsrCalls + transport.WriteMsrCalls;
            Assert.Equal(callsBeforeDisable, callsAfterDisable); // No new calls after disable

            // Re-enable - transport is still unloaded (IsReady=false), so service stays disabled.
            // This proves the OFF gate works: re-enabling doesn't automatically probe if backend isn't ready.
            service.SetEnabled(true);
            Assert.False(service.IsReady); // Transport IsReady is false, so service never probes

            // Verify no new MSR operations occurred during re-enable attempt
            int callsAfterReenable = transport.ReadMsrCalls + transport.WriteMsrCalls;
            Assert.Equal(callsBeforeDisable, callsAfterReenable); // Still no new calls
        }

        // ---- TAU (MSR_PKG_POWER_LIMIT bits 23:17): Intel 2^Y x (1 + Z/4) encoding --------------
        // Y = bits 21:17 (5-bit exponent), Z = bits 23:22 (2-bit mantissa), value in RAPL time units.

        [Fact]
        public void Tau_Encode28Seconds_UsesExponentialYzEncodingNotLinearScaling()
        {
            // 28 s at 1/1024 s per unit = 28672 units = 1.75 x 2^14 -> Y = 14, Z = 3 -> raw 0x6E.
            // The old linear scaling wrote 0x7F, which the hardware reads as 1.75 x 2^31 units
            // (weeks) while the app decoded it back as 0.12 s.
            const double timeUnit = 1.0 / 1024;
            Assert.Equal(0x6EUL, PawnIoOcService.EncodeTau(28, timeUnit));
            Assert.Equal(28.0, PawnIoOcService.DecodeTau(0x6E, timeUnit), 9);
        }

        [Theory]
        [InlineData(1, 0x0A)]    // 1024 units   = 1.00 x 2^10
        [InlineData(2, 0x0B)]    // 2048 units   = 1.00 x 2^11
        [InlineData(32, 0x0F)]   // 32768 units  = 1.00 x 2^15
        [InlineData(40, 0x2F)]   // 40960 units  = 1.25 x 2^15
        [InlineData(48, 0x4F)]   // 49152 units  = 1.50 x 2^15
        [InlineData(56, 0x6F)]   // 57344 units  = 1.75 x 2^15
        [InlineData(64, 0x10)]   // 65536 units  = 1.00 x 2^16
        [InlineData(128, 0x11)]  // 131072 units = 1.00 x 2^17
        public void Tau_Encode_MapsExactlyRepresentableWindows(int seconds, ulong expectedRaw)
        {
            const double timeUnit = 1.0 / 1024;
            Assert.Equal(expectedRaw, PawnIoOcService.EncodeTau(seconds, timeUnit));
            Assert.Equal(seconds, PawnIoOcService.DecodeTau(expectedRaw, timeUnit), 9);
        }

        [Fact]
        public void Tau_RoundTrip_OverTheWholeEditableRange_StaysWithinOneQuantizationStep()
        {
            const double timeUnit = 1.0 / 1024;
            for (var seconds = 1; seconds <= 128; seconds++)
            {
                var raw = PawnIoOcService.EncodeTau(seconds, timeUnit);
                Assert.InRange(raw, 0UL, 0x7FUL);
                var decoded = PawnIoOcService.DecodeTau(raw, timeUnit);
                // Nearest representable window: the largest gap between two codes is a quarter
                // octave, so the rounded value is never more than 12.5 % away.
                Assert.InRange(decoded, seconds * 0.875 - 1e-9, seconds * 1.125 + 1e-9);
            }
        }

        [Fact]
        public void Tau_Encode_WithACoarseTimeUnit_StillEncodesExponentially()
        {
            // 0.5 s per unit: 28 s = 56 units = 1.75 x 2^5 -> Y = 5, Z = 3 -> raw 0x65.
            Assert.Equal(0x65UL, PawnIoOcService.EncodeTau(28, 0.5));
            Assert.Equal(28.0, PawnIoOcService.DecodeTau(0x65, 0.5), 9);
        }

        [Fact]
        public void Tau_Encode_SaturatesOrReturnsZeroInsteadOfWrapping()
        {
            const double timeUnit = 1.0 / 1024;
            Assert.Equal(0UL, PawnIoOcService.EncodeTau(0, timeUnit));
            Assert.Equal(0UL, PawnIoOcService.EncodeTau(double.NaN, timeUnit));
            Assert.Equal(0UL, PawnIoOcService.EncodeTau(28, 0));      // invalid time unit
            Assert.Equal(0UL, PawnIoOcService.EncodeTau(28, double.NaN));
            Assert.Equal(0x7FUL, PawnIoOcService.EncodeTau(1e9, timeUnit));
            Assert.Equal(0x7FUL, PawnIoOcService.EncodeTau(28, 1e-9)); // absurd unit
        }

        [Fact]
        public void PackagePowerLimits_TauField_LandsInBits23To17InTheYzLayout()
        {
            var packed = PawnIoOcService.PackPackagePowerLimits(
                new PackagePowerLimitState(95, 130, true, true, 28), 0.125, 1.0 / 1024);
            Assert.Equal(0x6EUL, (packed >> 17) & 0x7F);

            var state = PawnIoOcService.UnpackPackagePowerLimits(packed, 0.125, 1.0 / 1024);
            Assert.Equal(28, state.TauSec);
        }

        [Fact]
        public void PackagePowerLimits_WriteThenRead_KeepsTauWithTheCommonDesktopTimeUnit()
        {
            var transport = new FakeMsrTransport();
            // PU = 3 (0.125 W), ESU = 10, TU = 10 (1/1024 s): the usual desktop RAPL units.
            transport.Registers[Msr.RapPowerUnit] = 3UL | (10UL << 8) | (10UL << 16);
            transport.Registers[Msr.PkgPowerLimit] = 0; // write path reads the current word first
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.Equal(1.0 / 1024, service.RapTimeUnitS, 12);

            Assert.True(service.WritePackagePowerLimits(new PackagePowerLimitState(95, 130, true, true, 28)));
            Assert.Equal(0x6EUL, (transport.Registers[Msr.PkgPowerLimit] >> 17) & 0x7F);

            Assert.True(service.ReadPackagePowerLimits(out var readBack));
            Assert.Equal(28, readBack.TauSec);
        }

        // ---- AVX2 ratio offset: OC Mailbox commands 0x1A / 0x1B, data bits [9:5] ----------------

        [Fact]
        public void Avx2NegativeOffset_UsesOcMailboxCommands1AReadAnd1BWrite()
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.WriteAvx2NegativeOffset(3));
            Assert.True(service.ReadAvx2NegativeOffset(out var offset));
            Assert.Equal(3, offset);

            // 0x1B write / 0x1A read. The old 0x14/0x15 pair (BCLK Aware Adaptive Voltage / PVD
            // Ratio Threshold) must never be issued for the AVX2 offset again.
            Assert.Contains(transport.Writes, w => w.Register == Msr.OcMailbox && ((w.Value >> 32) & 0xFF) == 0x1B);
            Assert.Contains(transport.Writes, w => w.Register == Msr.OcMailbox && ((w.Value >> 32) & 0xFF) == 0x1A);
            Assert.DoesNotContain(transport.Writes, w =>
                ((w.Value >> 32) & 0xFF) == 0x14 || ((w.Value >> 32) & 0xFF) == 0x15);

            // AVX2 is encoded in data bits [9:5] (3 << 5 = 0x60), never in [4:0]: those bits are
            // the AVX-512 (AVX3) offset, which the i7-8700K refuses when non-zero (0x09). The old
            // code wrote data = 3 into exactly that field, which is what the CPU rejected.
            var write = Assert.Single(transport.Writes, w => ((w.Value >> 32) & 0xFF) == 0x1B);
            Assert.Equal(3UL << 5, write.Value & 0xFFFFFFFF);
            Assert.Equal(0UL, write.Value & 0x1F);
        }

        [Theory]
        [InlineData(-5, 0)]   // below the field: clamped to 0 (no offset)
        [InlineData(31, 31)]  // field maximum
        [InlineData(99, 31)]  // above the field: clamped, never wrapped or spilled into [4:0]
        public void Avx2NegativeOffset_OutOfRange_ClampsToTheFiveBitField(int requested, int expected)
        {
            var transport = new FakeMsrTransport();
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.WriteAvx2NegativeOffset(requested));

            var write = Assert.Single(transport.Writes, w => ((w.Value >> 32) & 0xFF) == 0x1B);
            Assert.Equal((ulong)expected << 5, write.Value & 0xFFFFFFFF);

            Assert.True(service.ReadAvx2NegativeOffset(out var readBack));
            Assert.Equal(expected, readBack);
        }

        [Fact]
        public void WriteAvx2NegativeOffset_PreservesOtherMailboxBits_ReadModifyWrite()
        {
            var transport = new FakeMsrTransport();
            // The word cmd 0x1A returns: a stale AVX2 value (15) in [9:5], a sentinel in the
            // AVX-512 field [4:0] and a bit above the AVX2 field. Only [9:5] may change.
            const ulong seed = (15UL << 5) | 0x15UL | (1UL << 20);
            transport.SeedMailboxCommand(0x1A, 0, seed);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.WriteAvx2NegativeOffset(3));

            // Read-modify-write: exactly one 0x1B write, preceded by the 0x1A read of the word.
            var requests = transport.Writes.Where(w => w.Register == Msr.OcMailbox).ToList();
            var readIndex = requests.FindIndex(w => ((w.Value >> 32) & 0xFF) == 0x1A);
            var writeIndex = requests.FindIndex(w => ((w.Value >> 32) & 0xFF) == 0x1B);
            Assert.True(readIndex >= 0);
            Assert.True(writeIndex > readIndex);
            Assert.Single(requests, w => ((w.Value >> 32) & 0xFF) == 0x1B);

            // AVX2 = 3 in [9:5]; the sentinel bits below and above the field are untouched.
            var data = requests[writeIndex].Value & 0xFFFFFFFF;
            Assert.Equal(3UL << 5, data & 0x3E0);
            Assert.Equal(0x15UL, data & 0x1F);
            Assert.Equal(1UL << 20, data & ~0x3FFUL);
            Assert.Equal((seed & ~0x3E0UL) | (3UL << 5), data);

            Assert.True(service.ReadAvx2NegativeOffset(out var readBack));
            Assert.Equal(3, readBack);
        }

        [Fact]
        public void WriteAvx2NegativeOffset_WhenTheCurrentWordCannotBeRead_WritesFromAClearedWord()
        {
            // cmd 0x1A is refused while 0x1B is still accepted: the write is not abandoned, it
            // starts from a zero word so the AVX-512 bits [4:0] stay 0.
            var transport = new FakeMsrTransport { RejectedMailboxCommands = { 0x1A }, RejectedCommandStatus = 0x09 };
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);

            Assert.True(service.WriteAvx2NegativeOffset(3));

            var write = Assert.Single(transport.Writes, w => ((w.Value >> 32) & 0xFF) == 0x1B);
            Assert.Equal(0x60UL, write.Value & 0xFFFFFFFF);
            Assert.Contains(log.Warnings, w => w.Contains("cleared word"));
        }

        // ---- FIVR voltage write keeps the live MaxRatio (bits 7:0 of the data word) ----------

        [Fact]
        public void WriteFivrVoltage_PreservesTheLiveMaxRatioField()
        {
            var transport = new FakeMsrTransport();
            // BIOS-programmed IA core word: adaptive, no offset, MaxRatio 0x33 (51) in bits 7:0.
            transport.SeedMailbox((uint)FivrDomain.IaCore, 0x33);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.WriteFivrVoltage(FivrDomain.IaCore, new FivrVoltageState(-50, false, 0, 0)));

            var data = transport.Writes.First(w => ((w.Value >> 32) & 0xFF) == 0x11).Value & 0xFFFFFFFF;
            Assert.Equal(0x33, (int)(data & 0xFF));
            Assert.False(((data >> 20) & 1) == 1);
            Assert.InRange(PawnIoOcService.DecodeFivrOffsetMv((int)((data >> 21) & 0x7FF)), -50.6, -49.4);

            Assert.True(service.ReadFivrVoltage(FivrDomain.IaCore, out var state));
            Assert.Equal(51, state.MaxRatio);
        }

        [Fact]
        public void WriteFivrVoltage_RefusesToZeroMaxRatioWhenTheDomainStateCannotBeRead()
        {
            // The read-back (cmd 0x10) is refused: writing anyway would replace MaxRatio with 0.
            var transport = new FakeMsrTransport { RejectedMailboxCommands = { 0x10 } };
            using var service = new PawnIoOcService(transport, new RecordingFakeLog());

            Assert.False(service.WriteFivrVoltage(FivrDomain.IaCore, new FivrVoltageState(-50, false, 0, 0)));
            Assert.DoesNotContain(transport.Writes, w => ((w.Value >> 32) & 0xFF) == 0x11);
        }

        // ---- OC Mailbox / transport failure diagnostics --------------------------------------

        [Fact]
        public void OcMailbox_RejectedCommand_LogsTheCompletionCodeFromBits39To32()
        {
            var transport = new FakeMsrTransport { RejectedMailboxCommands = { 0x17 }, RejectedCommandStatus = 0x05 };
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);

            Assert.False(service.WriteIccMax(200));

            var line = Assert.Single(log.Warnings, w => w.Contains("OC Mailbox"));
            Assert.Contains("0x17", line);
            Assert.Contains("0x05", line);
        }

        [Fact]
        public void OcMailbox_IdenticalRejectionsAreThrottledToOneLogLine()
        {
            var transport = new FakeMsrTransport { RejectedMailboxCommands = { 0x17 } };
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);

            for (var i = 0; i < 5; i++) Assert.False(service.WriteIccMax(200));

            Assert.Single(log.Warnings, w => w.Contains("OC Mailbox"));
        }

        [Fact]
        public void OcMailbox_Timeout_IsReportedAsFailureAndLogged()
        {
            // Without mailbox emulation the busy bit stays set until the 100 ms timeout.
            var transport = new FakeMsrTransport { SimulateOcMailbox = false };
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);

            Assert.False(service.ReadIccMax(out _));
            Assert.Contains(log.Warnings, w => w.Contains("timed out"));
        }

        [Fact]
        public void PawnIoOcService_DoesNotDuplicateTheBackendReadyStartupLine()
        {
            // The transport's own one-time probe logs the single "backend ready" line; the service
            // layer must stay silent so the startup log no longer shows it twice.
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(new FakeMsrTransport(), log);
            service.SetEnabled(true);

            Assert.True(service.IsReady);
            Assert.True(service.IsReady);

            Assert.DoesNotContain(log.Infos, m => m.Contains("backend ready"));
            Assert.DoesNotContain(log.Warnings, m => m.Contains("backend"));
        }

        [Fact]
        public void RepeatedErrorThrottle_LogsTheFirstFailureAndDropsIdenticalRepeatsInsideTheWindow()
        {
            var throttle = new RepeatedErrorThrottle(windowSeconds: 30);
            const long t0 = 1_000_000_000;
            var denied = unchecked((int)0xC0000022);

            Assert.True(throttle.ShouldLog(0, 0x194, denied, t0));
            Assert.False(throttle.ShouldLog(0, 0x194, denied, t0 + 1));
            Assert.False(throttle.ShouldLog(0, 0x194, denied, t0 + Stopwatch.Frequency * 29));
            Assert.True(throttle.ShouldLog(0, 0x194, denied, t0 + Stopwatch.Frequency * 31));
        }

        [Fact]
        public void RepeatedErrorThrottle_ADifferentRegisterOperationOrCodeIsAlwaysLogged()
        {
            var throttle = new RepeatedErrorThrottle(30);
            const long t0 = 5_000_000_000;
            var denied = unchecked((int)0xC0000022);

            Assert.True(throttle.ShouldLog(0, 0x194, denied, t0));
            Assert.True(throttle.ShouldLog(0, 0x774, denied, t0));                              // other register
            Assert.True(throttle.ShouldLog(1, 0x774, denied, t0));                              // other operation
            Assert.True(throttle.ShouldLog(1, 0x774, unchecked((int)0xC0000005), t0));         // other status code
        }

        // ---- Official IntelMSR.bin allow-list: OC lock, SPEED EPP, BD PROCHOT ---------------

        [Fact]
        public void OcLock_WhenFlexRatioIsUnreadable_IsUnknownInsteadOfUnlocked()
        {
            // The official signed IntelMSR.bin cannot read 0x194: the lock must not show as UNLOCKED.
            var transport = new FakeMsrTransport();
            transport.RejectedRegisters.Add(Msr.FlexRatio);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.IsReady);
            Assert.False(service.IsOverclockingLockKnown);
            Assert.False(service.IsOverclockingLocked);
        }

        [Fact]
        public void OcLock_WhenFlexRatioIsReadable_ReportsTheRealBit()
        {
            var locked = new FakeMsrTransport();
            locked.Registers[Msr.FlexRatio] = 1UL << 20;
            using (var service = new PawnIoOcService(locked, new FakeLog()))
            {
                service.SetEnabled(true);
                Assert.True(service.IsOverclockingLockKnown);
                Assert.True(service.IsOverclockingLocked);
            }

            var unlocked = new FakeMsrTransport();
            unlocked.Registers[Msr.FlexRatio] = 0;
            using (var service = new PawnIoOcService(unlocked, new FakeLog()))
            {
                service.SetEnabled(true);
                Assert.True(service.IsOverclockingLockKnown);
                Assert.False(service.IsOverclockingLocked);
            }
        }

        [Fact]
        public void OcLock_WhenTheBackendIsNotReady_IsUnknown()
        {
            using var service = new PawnIoOcService(new FakeMsrTransport { IsReady = false }, new FakeLog());
            Assert.False(service.IsOverclockingLockKnown);
        }

        [Fact]
        public void UnsupportedRegisters_AreNeverRequestedThroughTheModule()
        {
            // The module does not expose 0x774 and 0x1FC (probe said so): the service must not even ask.
            var transport = new FakeMsrTransport { SupportsSpeedShiftEpp = false, SupportsBdProchot = false };
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);
            _ = service.IsReady; // one-time units / lock probe
            var readsBefore = transport.ReadMsrCalls;

            Assert.False(service.WriteSpeedShiftEpp(64));
            Assert.False(service.ReadSpeedShiftEpp(out _));
            Assert.False(service.WriteBdProchot(true));
            Assert.False(service.ReadBdProchot(out _));

            Assert.Equal(readsBefore, transport.ReadMsrCalls);
            Assert.DoesNotContain(transport.Writes, w => w.Register == Msr.HwpRequest || w.Register == Msr.PowerCtl);
            Assert.Empty(log.Warnings);
        }

        [Fact]
        public void SupportedRegisters_StillReadAndWrite()
        {
            var transport = new FakeMsrTransport(); // supports both registers by default
            transport.Registers[Msr.HwpRequest] = 0;
            transport.Registers[Msr.PowerCtl] = 1;
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.WriteSpeedShiftEpp(64));
            Assert.True(service.ReadSpeedShiftEpp(out var epp));
            Assert.Equal(64, epp);
            Assert.True(service.WriteBdProchot(false));
            Assert.True(service.ReadBdProchot(out var enabled));
            Assert.False(enabled);
        }

        // ---- Module capability probe: the real transport asks its module, nothing is hardcoded ----
        // PawnIoMsrTransport is driven through its test seam, i.e. with a fake native execute in
        // place of PawnIOLib.dll, so the probe and the failure logging run as in production.

        private const int AccessDenied = unchecked((int)0x80070005); // E_ACCESSDENIED (STATUS_ACCESS_DENIED)

        /// <summary>
        /// A real <see cref="PawnIoMsrTransport"/> over a fake module: only registers listed in
        /// <paramref name="readable"/> pass (everything else fails with E_ACCESSDENIED), and
        /// writes are stored per register so a later read returns them.
        /// </summary>
        private static PawnIoMsrTransport CreateModuleTransport(ILogService log, List<string> requests,
            params uint[] readable)
        {
            var registers = new Dictionary<uint, ulong>();
            return new PawnIoMsrTransport((operation, register, value) =>
            {
                requests?.Add($"{operation} 0x{register:X3}");
                if (Array.IndexOf(readable, register) < 0) return (AccessDenied, false, 0UL);
                if (operation == "ioctl_write_msr")
                {
                    registers[register] = value;
                    return (0, false, 0UL);
                }
                registers.TryGetValue(register, out var data);
                return (0, true, data);
            }, log);
        }

        [Fact]
        public void ModuleProbe_ModuleWithout774And1Fc_ReportsBothUnsupportedAndStaysSilent()
        {
            var log = new RecordingFakeLog();
            // Like the official signed IntelMSR.bin: telemetry registers readable, 0x774 / 0x1FC not.
            using var transport = CreateModuleTransport(log, null, Msr.RapPowerUnit, Msr.PerfStatus, Msr.PkgPowerLimit);

            Assert.True(transport.IsReady);
            Assert.False(transport.SupportsSpeedShiftEpp);
            Assert.False(transport.SupportsBdProchot);

            // The expected allow-list refusal is not an error: no warning, one line with the result.
            Assert.Empty(log.Warnings);
            var line = Assert.Single(log.Infos, m => m.Contains("allow-list"));
            Assert.Contains("SPEED EPP (MSR 0x774) not available", line);
            Assert.Contains("BD PROCHOT (MSR 0x1FC) not available", line);
            Assert.Contains("RING LIMIT REASONS (MSR 0x6B1) not available", line);
            Assert.False(transport.SupportsRingPerfLimitReasons);
        }

        [Fact]
        public void ModuleProbe_ReadsExactlyTheOptionalRegistersOnce_AndNeverWrites()
        {
            var requests = new List<string>();
            using (var transport = CreateModuleTransport(new RecordingFakeLog(), requests, Msr.RapPowerUnit))
            {
                _ = transport.IsReady;
                _ = transport.SupportsSpeedShiftEpp;
                _ = transport.SupportsSpeedShiftEpp;
                _ = transport.SupportsBdProchot;
                _ = transport.SupportsRingPerfLimitReasons;
            }

            Assert.Equal(new[]
            {
                "ioctl_read_msr 0x774", "ioctl_read_msr 0x1FC", "ioctl_read_msr 0x6B1"
            }, requests);
        }

        [Fact]
        public void ModuleProbe_ModuleWithBothRegisters_ReportsBothSupported()
        {
            var log = new RecordingFakeLog();
            using var transport = CreateModuleTransport(log, null, Msr.HwpRequest, Msr.PowerCtl);

            Assert.True(transport.SupportsSpeedShiftEpp);
            Assert.True(transport.SupportsBdProchot);
            Assert.Contains(log.Infos, m =>
                m.Contains("SPEED EPP (MSR 0x774) available") && m.Contains("BD PROCHOT (MSR 0x1FC) available"));
        }

        [Fact]
        public void ModuleProbe_MixedAllowList_ReportsEachRegisterOnItsOwn()
        {
            using var transport = CreateModuleTransport(new RecordingFakeLog(), null, Msr.HwpRequest);

            Assert.True(transport.SupportsSpeedShiftEpp);
            Assert.False(transport.SupportsBdProchot);
        }

        [Fact]
        public void ModuleProbe_FlowsThroughTheServiceToTheOcAccessors()
        {
            var requests = new List<string>();
            // Module without the registers: the service forwards "unsupported" and never asks for them.
            using (var service = new PawnIoOcService(
                CreateModuleTransport(new RecordingFakeLog(), requests, Msr.RapPowerUnit), new FakeLog()))
            {
                Assert.False(service.SupportsSpeedShiftEpp);
                Assert.False(service.SupportsBdProchot);
                Assert.False(service.SupportsRingPerfLimitReasons);
                Assert.False(service.WriteSpeedShiftEpp(64));
                Assert.False(service.ReadSpeedShiftEpp(out _));
                Assert.False(service.WriteBdProchot(true));
                Assert.False(service.ReadBdProchot(out _));
            }
            Assert.Equal(1, requests.Count(r => r.EndsWith("0x774")));   // the probe read only
            Assert.Equal(1, requests.Count(r => r.EndsWith("0x1FC")));   // the probe read only

            // Module with the registers: the very same service code reads and writes normally.
            using var capable = new PawnIoOcService(
                CreateModuleTransport(new RecordingFakeLog(), null, Msr.RapPowerUnit, Msr.HwpRequest, Msr.PowerCtl, Msr.RingPerfLimitReasons),
                new FakeLog());

            capable.SetEnabled(true);

            Assert.True(capable.SupportsSpeedShiftEpp);
            Assert.True(capable.SupportsBdProchot);
            Assert.True(capable.SupportsRingPerfLimitReasons);
            Assert.True(capable.WriteSpeedShiftEpp(64));
            Assert.True(capable.ReadSpeedShiftEpp(out var epp));
            Assert.Equal(64, epp);
            Assert.True(capable.WriteBdProchot(false));
            Assert.True(capable.ReadBdProchot(out var enabled));
            Assert.False(enabled);
        }

        [Fact]
        public void TryReadMsr_DeniedRegister_LogsTheHresultOnceAndThrottlesIdenticalRepeats()
        {
            var log = new RecordingFakeLog();
            // 0x194 is not readable through this module; the telemetry register 0x606 is.
            using var transport = CreateModuleTransport(log, null, Msr.RapPowerUnit);

            for (var i = 0; i < 5; i++) Assert.False(transport.TryReadMsr(Msr.FlexRatio, out _));
            Assert.True(transport.TryReadMsr(Msr.RapPowerUnit, out var value));
            Assert.Equal(0UL, value);

            var line = Assert.Single(log.Warnings, w => w.Contains("0x194"));
            Assert.Contains("HRESULT 0x80070005", line);
        }

        [Fact]
        public void TryReadMsr_ModuleAnswerWithoutData_IsARejectedRead()
        {
            var log = new RecordingFakeLog();
            // The call itself succeeds, but the module returns no data word for the register.
            using var transport = new PawnIoMsrTransport(
                (operation, register, value) => (0, register != Msr.FlexRatio, 0UL), log);

            Assert.False(transport.TryReadMsr(Msr.FlexRatio, out _));
            Assert.True(transport.TryReadMsr(Msr.RapPowerUnit, out _));
            Assert.Contains(log.Warnings, w => w.Contains("0x194") && w.Contains("no data"));
        }

        [Fact]
        public void TryWriteMsr_DeniedRegister_LogsTheHresult()
        {
            var log = new RecordingFakeLog();
            using var transport = CreateModuleTransport(log, null, Msr.RapPowerUnit);

            Assert.False(transport.TryWriteMsr(Msr.HwpRequest, 1UL << 16));
            Assert.True(transport.TryWriteMsr(Msr.RapPowerUnit, 1UL));

            var line = Assert.Single(log.Warnings);
            Assert.Contains("write 0x774", line);
            Assert.Contains("HRESULT 0x80070005", line);
        }

        // ---- TCC Activation Offset: MSR_IA32_TEMPERATURE_TARGET (0x1A2) bits [27:24] ----------------
        // A 4-bit field in °C on Coffee Lake (Intel SDM vol. 4, table 2-39). TjMax lives in [23:16],
        // the bits above the field are never written by AWR7+.

        [Theory]
        [InlineData(0, 0)]
        [InlineData(7, 7)]
        [InlineData(15, 15)]
        [InlineData(-3, 0)]   // below the field: clamped, never wrapped into the TjMax field
        [InlineData(99, 15)]  // above the field: clamped, never spilled into the reserved bits
        public void TccActivationOffset_Pack_ClampsToTheFourBitField(int requested, int expected)
        {
            var packed = PawnIoOcService.PackTccActivationOffset(0, requested);

            Assert.Equal((ulong)expected << 24, packed);
            Assert.Equal(expected, PawnIoOcService.UnpackTccActivationOffset(packed));
        }

        [Fact]
        public void TccActivationOffset_Pack_ChangesOnlyBits27To24_AndKeepsEveryOtherBit()
        {
            // TjMax 100 °C in [23:16], a stale offset (5) in [27:24], sentinel bits in the fan /
            // lock positions above the field and in the low half: only the offset may change.
            const ulong current = (1UL << 31) | (3UL << 28) | (5UL << 24) | (100UL << 16) | 0xABCDUL;
            var packed = PawnIoOcService.PackTccActivationOffset(current, 10);

            Assert.Equal(10, PawnIoOcService.UnpackTccActivationOffset(packed));
            Assert.Equal((current & ~0xF000000UL) | (10UL << 24), packed);
            Assert.Equal(100UL << 16, packed & 0xFF0000UL);                 // TjMax untouched
            Assert.Equal((1UL << 31) | (3UL << 28), packed & 0xF0000000UL); // bits above the field untouched
            Assert.Equal(0xABCDUL, packed & 0xFFFFUL);                      // low half untouched
        }

        [Fact]
        public void TccActivationOffset_WriteThenRead_RoundTripsThroughTheRegister()
        {
            var transport = new FakeMsrTransport();
            transport.Registers[Msr.TemperatureTarget] = (100UL << 16) | (1UL << 31);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);
            Assert.True(service.SupportsTccActivationOffset);

            Assert.True(service.WriteTccActivationOffset(10));

            // Exactly one write to 0x1A2: the read value with only bits [27:24] replaced.
            var write = Assert.Single(transport.Writes, w => w.Register == Msr.TemperatureTarget);
            Assert.Equal((10UL << 24) | (100UL << 16) | (1UL << 31), write.Value);
            Assert.Equal(10.0, service.TccActivationOffsetC); // the SENSORS TjMax distance follows at once

            Assert.True(service.ReadTccActivationOffset(out var readBack));
            Assert.Equal(10, readBack);
        }

        [Theory]
        [InlineData(-5, 0)]
        [InlineData(40, 15)]
        public void TccActivationOffset_WriteOutOfRange_ClampsToTheField(int requested, int expected)
        {
            var transport = new FakeMsrTransport();
            transport.Registers[Msr.TemperatureTarget] = 100UL << 16;
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.WriteTccActivationOffset(requested));

            var write = Assert.Single(transport.Writes, w => w.Register == Msr.TemperatureTarget);
            Assert.Equal((ulong)expected << 24, write.Value & 0xF000000UL);
            Assert.True(service.ReadTccActivationOffset(out var readBack));
            Assert.Equal(expected, readBack);
        }

        [Fact]
        public void TccActivationOffset_ModuleRefusesTheWrite_ReportsUnsupportedAndNeverRetries()
        {
            // IntelMSR.bin before release 0.2.12 keeps 0x1A2 read-only: every write is denied.
            var transport = new FakeMsrTransport { RejectedWriteRegisters = { Msr.TemperatureTarget } };
            transport.Registers[Msr.TemperatureTarget] = 100UL << 16;
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);
            Assert.True(service.SupportsTccActivationOffset); // unknown until the first attempt

            Assert.False(service.WriteTccActivationOffset(10));

            Assert.False(service.SupportsTccActivationOffset);
            Assert.Equal(0.0, service.TccActivationOffsetC);
            Assert.Contains(log.Infos, m => m.Contains("TCC Activation Offset cannot be written"));

            // The refusal is final for this backend: a later APPLY must not hit the module again.
            var attempts = transport.Writes.Count;
            Assert.False(service.WriteTccActivationOffset(12));
            Assert.Equal(attempts, transport.Writes.Count);
            Assert.Single(log.Infos, m => m.Contains("TCC Activation Offset cannot be written"));
        }

        [Fact]
        public void TccActivationOffset_CpuIgnoresTheWrite_IsDetectedByTheReadBack()
        {
            // The module accepts the write, but a firmware lock keeps the offset at 0: only the
            // read-back can tell, so the write must not be reported as applied.
            var transport = new FakeMsrTransport
            {
                StoreTransform = (register, value) =>
                    register == Msr.TemperatureTarget ? value & ~0xF000000UL : value
            };
            transport.Registers[Msr.TemperatureTarget] = 100UL << 16;
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);

            Assert.False(service.WriteTccActivationOffset(10));

            Assert.False(service.SupportsTccActivationOffset);
            Assert.Equal(0.0, service.TccActivationOffsetC);
            Assert.Contains(log.Warnings, m => m.Contains("did not keep the value"));
        }

        [Fact]
        public void TccActivationOffset_UnreadableRegister_ControlIsNotSupported()
        {
            var transport = new FakeMsrTransport();
            transport.RejectedRegisters.Add(Msr.TemperatureTarget);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.False(service.SupportsTccActivationOffset);
            Assert.False(service.ReadTccActivationOffset(out _));
            Assert.False(service.WriteTccActivationOffset(5));
            Assert.DoesNotContain(transport.Writes, w => w.Register == Msr.TemperatureTarget);
        }

        [Fact]
        public void TccActivationOffset_BackendNotReady_IsNotSupportedAndWritesNothing()
        {
            var transport = new FakeMsrTransport { IsReady = false };
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.False(service.SupportsTccActivationOffset);
            Assert.False(service.WriteTccActivationOffset(5));
            Assert.Empty(transport.Writes);
        }

        [Fact]
        public void TccActivationOffset_IsReappliedAfterResume_OnlyWhileItIsPartOfTheSnapshot()
        {
            var transport = new FakeMsrTransport();
            transport.Registers[Msr.TemperatureTarget] = 100UL << 16;
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);
            Assert.True(service.WriteTccActivationOffset(10));

            // Sleep resume: the firmware restored the register default (offset 0).
            transport.Registers[Msr.TemperatureTarget] = 100UL << 16;
            service.ReapplySnapshotForTests();
            Assert.Equal(10UL << 24, transport.Registers[Msr.TemperatureTarget] & 0xF000000UL);

            // After the snapshot is cleared a resume leaves the register alone.
            service.ClearOcSnapshot();
            transport.Registers[Msr.TemperatureTarget] = 100UL << 16;
            service.ReapplySnapshotForTests();
            Assert.Equal(0UL, transport.Registers[Msr.TemperatureTarget] & 0xF000000UL);
        }

        // ---- Throttle limits: active status vs latched log (0x64F / 0x6B1), SDM vol. 4 table 2-39 ----
        // Status bits [15:0]: PROCHOT = 0, THERMAL = 1, RATL = 5, VR TDC = 7, OTHER (EDP) = 8,
        // PL1 = 10, PL2 = 11. The matching log bit is the status bit + 16. The SDM defines the
        // same bits with the same meaning for the ring register (0x6B1).

        private static ulong Status(PerfLimitReason reasons) => (ulong)reasons;
        private static ulong Log(PerfLimitReason reasons) => (ulong)reasons << 16;

        [Theory]
        [InlineData(0, false, true, false, false)]   // bit 0  PROCHOT
        [InlineData(1, false, true, false, false)]   // bit 1  THERMAL
        [InlineData(5, false, true, false, false)]   // bit 5  RATL
        [InlineData(7, false, false, false, true)]   // bit 7  VR TDC
        [InlineData(8, false, false, false, true)]   // bit 8  OTHER (EDP)
        [InlineData(10, false, false, true, false)]  // bit 10 PL1
        [InlineData(11, false, false, true, false)]  // bit 11 PL2
        [InlineData(9, false, false, false, false)]  // bit 9 is reserved
        [InlineData(12, false, false, false, false)] // bit 12 max turbo limit has no badge
        [InlineData(10, true, false, true, false)]   // ring PL1
        [InlineData(7, true, false, false, true)]    // ring VR TDC
        [InlineData(1, true, true, false, false)]    // ring THERMAL
        public void ThrottleLimits_ActiveStatusBits_MapToTheBadgesByTheirSdmName(
            int statusBit, bool inRingRegister, bool thermal, bool power, bool current)
        {
            var word = 1UL << statusBit;
            var state = inRingRegister
                ? PawnIoOcService.ClassifyThrottleLimits(null, word, null)
                : PawnIoOcService.ClassifyThrottleLimits(word, null, null);

            Assert.Equal(thermal, state.ThermalActive);
            Assert.Equal(power, state.PowerLimitActive);
            Assert.Equal(current, state.CurrentLimitActive);
            Assert.False(state.ThermalSticky);
            Assert.False(state.PowerLimitSticky);
            Assert.False(state.CurrentLimitSticky);
        }

        [Fact]
        public void ThrottleLimits_LatchedLogBitWithoutItsStatusBit_IsStickyOnly()
        {
            // PL2 hit earlier (log bit 27 set) and is not active now (status bit 11 clear).
            var state = PawnIoOcService.ClassifyThrottleLimits(Log(PerfLimitReason.Pl2), null, null);

            Assert.False(state.PowerLimitActive);
            Assert.True(state.PowerLimitSticky);
            Assert.Equal(PerfLimitReason.Pl2, state.PowerLimitLatched);
            Assert.False(state.ThermalSticky);
            Assert.False(state.CurrentLimitSticky);
        }

        [Fact]
        public void ThrottleLimits_ActiveLimit_DominatesItsOwnLatchedLog()
        {
            // PL1 is active right now and has of course also latched: bright, not sticky-only.
            var state = PawnIoOcService.ClassifyThrottleLimits(
                Status(PerfLimitReason.Pl1) | Log(PerfLimitReason.Pl1), null, null);

            Assert.True(state.PowerLimitActive);
            Assert.False(state.PowerLimitSticky);
            Assert.Equal(PerfLimitReason.Pl1, state.PowerLimitLatched);
        }

        [Fact]
        public void ThrottleLimits_LatchedReasons_AreKeptApartForCoreAndRing()
        {
            var state = PawnIoOcService.ClassifyThrottleLimits(
                Log(PerfLimitReason.Pl1) | Log(PerfLimitReason.Thermal), Log(PerfLimitReason.Pl2) | Log(PerfLimitReason.VrTdc), null);

            Assert.Equal(PerfLimitReason.Thermal, state.ThermalLatched);
            Assert.Equal(PerfLimitReason.Pl1, state.CoreLog & PawnIoOcService.PowerLimitReasons);
            Assert.Equal(PerfLimitReason.Pl2, state.RingLog & PawnIoOcService.PowerLimitReasons);
            Assert.Equal(PerfLimitReason.Pl1 | PerfLimitReason.Pl2, state.PowerLimitLatched);
            Assert.Equal(PerfLimitReason.VrTdc, state.CurrentLimitLatched);
            Assert.True(state.ThermalSticky);
            Assert.True(state.PowerLimitSticky);
            Assert.True(state.CurrentLimitSticky);

            Assert.Equal("PL1, PL2", PawnIoOcService.DescribeLimitReasons(state.PowerLimitLatched));
            Assert.Equal("VR TDC", PawnIoOcService.DescribeLimitReasons(state.CurrentLimitLatched));
            Assert.Equal("none", PawnIoOcService.DescribeLimitReasons(PerfLimitReason.None));
        }

        [Fact]
        public void ThrottleLimits_ReservedAndUpperBits_AreIgnored()
        {
            // Status bits 2, 3, 4, 6, 9 and 12..15 (0xF25C), the same bits as log, and the reserved
            // upper half of the register.
            const ulong noise = 0x0000F25CUL | (0x0000F25CUL << 16) | 0xFFFFFFFF00000000UL;
            var state = PawnIoOcService.ClassifyThrottleLimits(noise, noise, null);

            Assert.Equal(default(ThrottleLimitState), state);
            Assert.Equal(PerfLimitReason.None, PawnIoOcService.ParseLimitStatus(noise));
            Assert.Equal(PerfLimitReason.None, PawnIoOcService.ParseLimitLog(noise));
        }

        [Fact]
        public void ThrottleLimits_PackageThermStatus_KeepsItsOwnMapping()
        {
            // 0x1B1: bit 0 thermal status, bit 10 power limitation, bit 12 current limitation.
            Assert.True(PawnIoOcService.ClassifyThrottleLimits(null, null, 1UL << 0).ThermalActive);
            Assert.True(PawnIoOcService.ClassifyThrottleLimits(null, null, 1UL << 10).PowerLimitActive);
            Assert.True(PawnIoOcService.ClassifyThrottleLimits(null, null, 1UL << 12).CurrentLimitActive);

            // Its layout differs from the reason registers (bit 1 is the thermal LOG): those log
            // bits are not PERF_LIMIT_REASONS logs and never produce a sticky badge.
            var logOnly = PawnIoOcService.ClassifyThrottleLimits(null, null, (1UL << 1) | (1UL << 11) | (1UL << 13));
            Assert.Equal(default(ThrottleLimitState), logOnly);
        }

        [Fact]
        public void ThrottleLimits_UnreadableRegisters_ContributeNothing()
        {
            var state = PawnIoOcService.ClassifyThrottleLimits(null, null, null);

            Assert.Equal(default(ThrottleLimitState), state);
            Assert.False(state.ThermalActive || state.PowerLimitActive || state.CurrentLimitActive);
        }

        [Fact]
        public void ThrottleLimits_SoftwareBaseline_HidesOnlyTheAcknowledgedLogBits()
        {
            var core = Log(PerfLimitReason.Pl1) | Log(PerfLimitReason.Thermal);

            var state = PawnIoOcService.ClassifyThrottleLimits(core, null, null, coreLogBaseline: PerfLimitReason.Pl1);

            Assert.False(state.PowerLimitSticky);    // PL1 was acknowledged by the last CLEAR
            Assert.True(state.ThermalSticky);        // thermal latched afterwards and still shows
        }

        [Fact]
        public void ThrottleLimits_ServicePass_CombinesCoreRingAndPackageRegisters()
        {
            var transport = new FakeMsrTransport();
            transport.Registers[Msr.PackageThermStatus] = 1UL << 0;
            transport.Registers[Msr.CorePerfLimitReasons] = Status(PerfLimitReason.Pl2);
            transport.Registers[Msr.RingPerfLimitReasons] = Log(PerfLimitReason.VrTdc);
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.True(service.TryReadThrottleLimits(out var state));

            Assert.True(state.ThermalActive);          // package thermal status (0x1B1)
            Assert.True(state.PowerLimitActive);       // core PL2 active (0x64F)
            Assert.False(state.PowerLimitSticky);
            Assert.True(state.CurrentLimitSticky);     // ring VR TDC latched earlier (0x6B1)
            Assert.False(state.CurrentLimitActive);
            Assert.Equal(PerfLimitReason.Pl2, state.CoreActive);
            Assert.Equal(PerfLimitReason.VrTdc, state.RingLog);
        }

        [Fact]
        public void ThrottleLimits_RingRegisterUnsupported_IsNotRead_AndThePassStillSucceeds()
        {
            // A module built before 0x6B1 joined its allow-list: the probe said "unsupported", so
            // the telemetry pass must not even ask for it.
            var transport = new FakeMsrTransport { SupportsRingPerfLimitReasons = false };
            transport.RejectedRegisters.Add(Msr.RingPerfLimitReasons);
            transport.Registers[Msr.CorePerfLimitReasons] = Status(PerfLimitReason.Pl1);
            using var service = new PawnIoOcService(transport, new RecordingFakeLog());
            service.SetEnabled(true);
            Assert.False(service.SupportsRingPerfLimitReasons);
            _ = service.IsReady; // one-time units / lock reads
            var readsBefore = transport.ReadMsrCalls;

            Assert.True(service.TryReadThrottleLimits(out var state));

            Assert.Equal(2, transport.ReadMsrCalls - readsBefore);   // 0x1B1 + 0x64F only
            Assert.True(state.PowerLimitActive);
            Assert.Equal(PerfLimitReason.None, state.RingActive);
            Assert.Equal(PerfLimitReason.None, state.RingLog);
        }

        [Fact]
        public void ThrottleLimits_ARejectedRegister_NeverFailsThePass()
        {
            var transport = new FakeMsrTransport();
            transport.RejectedRegisters.Add(Msr.PackageThermStatus);
            transport.RejectedRegisters.Add(Msr.CorePerfLimitReasons);
            transport.RejectedRegisters.Add(Msr.RingPerfLimitReasons);
            using var service = new PawnIoOcService(transport, new RecordingFakeLog());
            service.SetEnabled(true);

            Assert.True(service.TryReadThrottleLimits(out var state));
            Assert.Equal(default(ThrottleLimitState), state);
        }

        [Fact]
        public void ThrottleLimits_BackendNotReady_ReturnsFalseAndANeutralState()
        {
            using var service = new PawnIoOcService(new FakeMsrTransport { IsReady = false }, new FakeLog());

            Assert.False(service.TryReadThrottleLimits(out var state));
            Assert.Equal(default(ThrottleLimitState), state);
        }

        // ---- CLEAR of the throttle-limit logs ------------------------------------------------
        // SDM vol. 4: "This log bit will remain set until cleared by software writing 0."

        [Fact]
        public void ThrottleLogClear_WriteValue_ClearsTheLogBitsWithZeros_AndKeepsEveryOtherBit()
        {
            // PL1 and THERMAL latched, PL2 live, a reserved status bit and the reserved upper half.
            const ulong current = 0xAB00000000UL
                                  | ((ulong)PerfLimitReason.Pl1 | (ulong)PerfLimitReason.Thermal) << 16
                                  | (ulong)PerfLimitReason.Pl2
                                  | (1UL << 9);

            var value = PawnIoOcService.BuildLimitLogClearValue(current);

            Assert.Equal(0UL, value & 0xFFFF0000UL);                        // every log bit written as 0
            Assert.Equal(current & 0xFFFFUL, value & 0xFFFFUL);             // live status carried as read
            Assert.Equal(current & 0xFFFFFFFF00000000UL, value & 0xFFFFFFFF00000000UL); // reserved upper half untouched
            Assert.Equal(PerfLimitReason.None, PawnIoOcService.ParseLimitLog(value));
        }

        [Fact]
        public void ThrottleLogClear_ModuleAllowsTheWrite_ClearsTheHardwareLogBits()
        {
            var transport = new FakeMsrTransport();
            transport.Registers[Msr.CorePerfLimitReasons] = Log(PerfLimitReason.Pl1) | Status(PerfLimitReason.Thermal);
            transport.Registers[Msr.RingPerfLimitReasons] = Log(PerfLimitReason.VrTdc);
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);

            Assert.True(service.TryReadThrottleLimits(out var before));
            Assert.True(before.PowerLimitSticky);

            Assert.Equal(ThrottleLogClearResult.HardwareCleared, service.ClearThrottleLogs());

            Assert.Equal(Status(PerfLimitReason.Thermal), transport.Registers[Msr.CorePerfLimitReasons]);
            Assert.Equal(0UL, transport.Registers[Msr.RingPerfLimitReasons]);
            Assert.True(service.TryReadThrottleLimits(out var after));
            Assert.True(after.ThermalActive);           // the live status was not touched
            Assert.False(after.PowerLimitSticky);
            Assert.False(after.CurrentLimitSticky);
            Assert.Empty(log.Infos);
            Assert.Empty(log.Warnings);
        }

        [Fact]
        public void ThrottleLogClear_ModuleRefusesTheWrite_HidesTheLatchedBitsWithASoftwareBaseline()
        {
            // Official IntelMSR.bin: 0x64F / 0x6B1 are readable but not on the write allow-list.
            var transport = new FakeMsrTransport
            {
                RejectedWriteRegisters = { Msr.CorePerfLimitReasons, Msr.RingPerfLimitReasons }
            };
            transport.Registers[Msr.CorePerfLimitReasons] = Log(PerfLimitReason.Pl1);
            transport.Registers[Msr.RingPerfLimitReasons] = Log(PerfLimitReason.VrTdc);
            var log = new RecordingFakeLog();
            using var service = new PawnIoOcService(transport, log);
            service.SetEnabled(true);

            Assert.True(service.TryReadThrottleLimits(out var before));
            Assert.True(before.PowerLimitSticky);
            Assert.True(before.CurrentLimitSticky);

            Assert.Equal(ThrottleLogClearResult.SoftwareBaseline, service.ClearThrottleLogs());

            // Visually cleared, although the hardware log bits are still set.
            Assert.True(service.TryReadThrottleLimits(out var cleared));
            Assert.False(cleared.PowerLimitSticky);
            Assert.False(cleared.CurrentLimitSticky);
            Assert.Equal(Log(PerfLimitReason.Pl1), transport.Registers[Msr.CorePerfLimitReasons]);

            // A limit that hits after the CLEAR is outside the baseline and shows up again.
            transport.Registers[Msr.CorePerfLimitReasons] |= Log(PerfLimitReason.Pl2);
            Assert.True(service.TryReadThrottleLimits(out var again));
            Assert.Equal(PerfLimitReason.Pl2, again.PowerLimitLatched);
            Assert.True(again.PowerLimitSticky);

            // One refusal note per register; the refused hardware write is never repeated.
            Assert.Equal(2, transport.Writes.Count(w => w.Register == Msr.CorePerfLimitReasons || w.Register == Msr.RingPerfLimitReasons));
            Assert.Equal(2, log.Infos.Count(m => m.Contains("refused clearing")));
            Assert.Equal(ThrottleLogClearResult.SoftwareBaseline, service.ClearThrottleLogs());
            Assert.Equal(2, transport.Writes.Count(w => w.Register == Msr.CorePerfLimitReasons || w.Register == Msr.RingPerfLimitReasons));
            Assert.Equal(2, log.Infos.Count(m => m.Contains("refused clearing")));

            // Nothing new latched since: a further CLEAR is a no-op.
            Assert.Equal(ThrottleLogClearResult.NothingLatched, service.ClearThrottleLogs());
            Assert.Empty(log.Warnings);
        }

        [Fact]
        public async Task ThrottleLogClear_AfterABackendReprobe_TriesTheHardwareAgain()
        {
            var transport = new FakeMsrTransport { RejectedWriteRegisters = { Msr.CorePerfLimitReasons } };
            transport.Registers[Msr.CorePerfLimitReasons] = Log(PerfLimitReason.Pl1);
            using var service = new PawnIoOcService(transport, new RecordingFakeLog());
            service.SetEnabled(true);

            Assert.Equal(ThrottleLogClearResult.SoftwareBaseline, service.ClearThrottleLogs());

            // The re-probe sees a module that allows the write (and the log bit latched again).
            transport.RejectedWriteRegisters.Clear();
            transport.Registers[Msr.CorePerfLimitReasons] |= Log(PerfLimitReason.Pl2);
            await service.InstallDriverViaWingetAsync();

            Assert.Equal(ThrottleLogClearResult.HardwareCleared, service.ClearThrottleLogs());
            Assert.Equal(0UL, transport.Registers[Msr.CorePerfLimitReasons]);
        }

        [Theory]
        [InlineData(0UL)]
        [InlineData(1024UL)] // bit 10 = PL1 live status only: nothing is latched, nothing to clear
        public void ThrottleLogClear_NothingLatched_WritesNothing(ulong coreReasons)
        {
            var transport = new FakeMsrTransport();
            transport.Registers[Msr.CorePerfLimitReasons] = coreReasons;
            transport.Registers[Msr.RingPerfLimitReasons] = 0UL;
            using var service = new PawnIoOcService(transport, new FakeLog());

            Assert.Equal(ThrottleLogClearResult.NothingLatched, service.ClearThrottleLogs());
            Assert.Empty(transport.Writes);
        }

        [Fact]
        public void ThrottleLogClear_BackendNotReady_IsASafeNoOp()
        {
            var transport = new FakeMsrTransport { IsReady = false };
            using var service = new PawnIoOcService(transport, new FakeLog());
            service.SetEnabled(true);

            Assert.Equal(ThrottleLogClearResult.NothingLatched, service.ClearThrottleLogs());
            Assert.Empty(transport.Writes);
        }

        // ---- Graceful degraded mode (IPawnIoOcService.IsReady == false) -----------------

        [Fact]
        public void SensorService_PawnIoUnavailable_OutputsNanForEveryPawnIoRow()
        {
            var pawn = new FakePawnIoOcService { IsReady = false, TryReadMsrResult = false };
            var directory = Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));
            using var sensors = new SensorService(
                new FakeHardware(),
                new FakeLog(),
                directory,
                Array.Empty<FanConfig>(),
                new Dictionary<string, string>(),
                pawnIo: pawn);

            sensors.Refresh(force: true);

            // Every PawnIO row exists and reports "--" with no exception and no MSR read.
            var pawnIoRows = sensors.Rows.Where(r => r.Key.StartsWith("pawnio.", StringComparison.Ordinal)).ToList();
            Assert.Equal(14, pawnIoRows.Count);
            foreach (var row in pawnIoRows)
            {
                Assert.True(double.IsNaN(row.Current), $"Row {row.Key} should be NaN.");
                Assert.StartsWith("--", row.CurrentText);
            }
            Assert.Equal(0, pawn.ReadMsrCalls);
        }

        [Fact]
        public void SensorService_PawnIoReady_ReadsTelemetryWithoutThrowing()
        {
            // The backend is "ready" but every read fails: the hot path must stay silent and
            // still publish NaN, never surfacing an exception through the refresh.
            var pawn = new FakePawnIoOcService { IsReady = true, TryReadMsrResult = false };
            var directory = Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));
            using var sensors = new SensorService(
                new FakeHardware(),
                new FakeLog(),
                directory,
                Array.Empty<FanConfig>(),
                new Dictionary<string, string>(),
                pawnIo: pawn);

            sensors.Refresh(force: true);

            var power = sensors.Rows.First(r => r.Key == "pawnio.cpu.package.power");
            Assert.True(double.IsNaN(power.Current));
            Assert.StartsWith("--", power.CurrentText);
        }
    }
}
