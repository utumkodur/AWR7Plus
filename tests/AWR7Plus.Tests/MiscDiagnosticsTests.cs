using System;
using System.Linq;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Guards the MISC diagnostics report: no duplicated Topology/BIOS header lines, detected
    /// host metadata on non-R7 machines, clearly marked Aurora R7 reference register maps, and
    /// no redundant AWCC fan WMI reads when the host is unsupported. Fully headless.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class MiscDiagnosticsTests
    {
        private sealed class Harness : IDisposable
        {
            public FakeHardware Hardware { get; }
            public FanCurveEngine Engine { get; }
            public MiscViewModel ViewModel { get; }

            public Harness(bool supported, string model, string board)
            {
                Hardware = new FakeHardware
                {
                    IsHardwareSupported = supported,
                    SystemModel = model,
                    BaseBoardProduct = board
                };
                var log = new FakeLog();
                var led = new LedControllerService(Hardware, log);
                led.Initialize(new AppSettings());
                Engine = TestFakes.CreateFanEngine(Hardware, log);
                var thermal = new ThermalsViewModel(Engine, new FakeProfileStore(), log);
                ViewModel = new MiscViewModel(log, Hardware, new FakeAutostartService(),
                    led, Engine, thermal, null, "TEST_APPDIR");
                // Rows are intentionally not built until the MISC tab is activated.
                ViewModel.Activate();
            }

            public string Value(string key)
                => ViewModel.SubsystemRows.Single(r => r.Key == key).Value;

            public void Dispose() => Engine.Dispose();
        }

        private static int CountOccurrences(string text, string token)
            => text.Split(new[] { token }, StringSplitOptions.None).Length - 1;

        /// <summary>Counts real report lines, so "SMBIOS:" cannot masquerade as a "BIOS:" row.</summary>
        private static int CountLinesStartingWith(string text, string prefix)
            => text.Split('\n')
                   .Count(line => line.TrimStart('\r').StartsWith(prefix, StringComparison.Ordinal));

        [Fact]
        public void SupportedHost_Report_HasNoDuplicateHeaders_AndKeepsR7ReferenceMapVerbatim()
        {
            using var host = new Harness(true, "DELL SHADOWCAT", "0VDT73");

            var report = host.ViewModel.BuildDiagnosticsReportText();

            // Topology: and BIOS: live only inside the subsystem rows now; the old bare
            // "Topology  :" / "BIOS      :" duplicates must never come back.
            Assert.DoesNotContain("Topology  :", report, StringComparison.Ordinal);
            Assert.DoesNotContain("BIOS      :", report, StringComparison.Ordinal);
            Assert.Equal(1, CountLinesStartingWith(report, "Topology:"));
            Assert.Equal(1, CountLinesStartingWith(report, "BIOS:"));

            Assert.Contains($"Hardware  : {AppInfo.HardwareId}", report, StringComparison.Ordinal);
            Assert.Contains("Detected  : DELL SHADOWCAT / 0VDT73", report, StringComparison.Ordinal);

            Assert.Equal(AppInfo.HardwareId, host.Value("Device:"));
            Assert.Contains("Nuvoton NCT679x", host.Value("Super I/O:"), StringComparison.Ordinal);
            Assert.Contains("Intel Serial I/O I2C1", host.Value("I2C LED:"), StringComparison.Ordinal);
            Assert.Contains("Extended CMOS Ports 0x72 / 0x73", host.Value("CMOS Map:"), StringComparison.Ordinal);
            Assert.DoesNotContain("[R7 target reference]", report, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("Alienware Aurora R8", "0R690M", "Alienware Aurora R8 / 0R690M")]
        [InlineData("", "0R690M", "Unknown / 0R690M")]
        [InlineData("Alienware Aurora R8", "", "Alienware Aurora R8 / Unknown")]
        public void UnsupportedHost_Report_ShowsDetectedHardware_AndMarksR7ReferenceRows(
            string model, string board, string expectedDetected)
        {
            using var host = new Harness(false, model, board);

            var report = host.ViewModel.BuildDiagnosticsReportText();

            Assert.Contains($"Detected  : {expectedDetected}", report, StringComparison.Ordinal);
            Assert.Equal($"{expectedDetected} (target: {AppInfo.HardwareId})", host.Value("Device:"));

            foreach (var key in new[] { "Super I/O:", "I2C LED:", "CMOS Map:" })
                Assert.EndsWith(" [R7 target reference]", host.Value(key), StringComparison.Ordinal);

            // Exactly the three reference-map rows are marked, nothing else.
            Assert.Equal(3, CountOccurrences(report, "[R7 target reference]"));
            Assert.DoesNotContain("Topology  :", report, StringComparison.Ordinal);
            Assert.DoesNotContain("BIOS      :", report, StringComparison.Ordinal);
            Assert.Equal(1, CountLinesStartingWith(report, "Topology:"));
            Assert.Equal(1, CountLinesStartingWith(report, "BIOS:"));
        }

        [Theory]
        [InlineData(true, 3, 3)]
        [InlineData(false, 0, 0)]
        public void DiagnosticsReport_QueriesFanWmi_OnlyOnSupportedHardware(
            bool supported, int expectedRpmReads, int expectedPwmReads)
        {
            using var host = new Harness(supported,
                supported ? "DELL SHADOWCAT" : "Alienware Aurora R8",
                supported ? "0VDT73" : "0R690M");
            host.Hardware.FanRpmReads = 0;
            host.Hardware.FanPwmReads = 0;

            host.ViewModel.BuildDiagnosticsReportText();

            Assert.Equal(expectedRpmReads, host.Hardware.FanRpmReads);
            Assert.Equal(expectedPwmReads, host.Hardware.FanPwmReads);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SubsystemRows_KeepAllEighteenKeysInTheirFixedOrder(bool supported)
        {
            using var host = new Harness(supported,
                supported ? "DELL SHADOWCAT" : "Alienware Aurora R8",
                supported ? "0VDT73" : "0R690M");

            var expected = new[]
            {
                "ACPI/WMI:", "Device:", "Instance:", "GUID:", "Transport:",
                "LED ctrl:", "LED ver.:", "LED CFG:", "THERMAL:", "Fans:", "Sensors:",
                "Forbidden:", "Super I/O:", "I2C LED:", "CMOS Map:", "Topology:", "PROFILES:", "BIOS:"
            };

            Assert.Equal(expected, host.ViewModel.SubsystemRows.Select(r => r.Key).ToArray());
        }
    }
}
