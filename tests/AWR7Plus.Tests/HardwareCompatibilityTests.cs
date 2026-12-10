using System;
using AWR7Plus.Models;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Read-only hardware safety lock: the Aurora R7 signature match and the write suppression
    /// applied when a host is not recognised. No WMI session is ever created by these tests.
    /// </summary>
    public sealed class HardwareCompatibilityTests
    {
        [Theory]
        [InlineData("DELL SHADOWCAT", "0VDT73", true)]
        [InlineData("Alienware Aurora R7", "0VDT73", true)]
        [InlineData("", "0VDT73", true)]
        [InlineData("DELL SHADOWCAT", "", true)]
        [InlineData("shadowcat", "0vdT73", true)]
        [InlineData("Alienware Aurora R8", "0R690M", false)]
        [InlineData("", "0R690M", false)]
        [InlineData("Alienware Aurora R8", "", false)]
        [InlineData("", "", false)]
        public void IsSupportedHardware_MatchesAuroraR7Signature(string model, string board, bool expected)
        {
            Assert.Equal(expected, WmiHardwareService.IsSupportedHardware(model, board));
        }

        [Fact]
        public void UnsupportedHardware_SuppressesEveryHardwareWrite()
        {
            var hw = new WmiHardwareService(new FakeLog(), trace: false);
            hw.IsHardwareSupported = false;

            hw.SetFanPwm(FanId.Cpu, 50);
            hw.SetFanMode(true);
            hw.SafeEnterManualMode(Array.Empty<FanConfig>(), _ => 30);
            hw.RestoreBiosAuto(Array.Empty<FanId>());
            hw.SetLedColor(LedZone.AlienHead, 255, 0, 0, true);
            hw.SetBrightness(15);

            Assert.Equal(6, hw.SuppressedWriteCount);
        }
    }
}
