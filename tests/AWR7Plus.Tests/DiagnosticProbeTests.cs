using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// The diagnostic probe must only ever collect DSDT / SSDT ACPI tables. MSDM and SLIC carry
    /// OEM Windows product key data and are strictly excluded along with every other table.
    /// </summary>
    public sealed class DiagnosticProbeTests
    {
        [Theory]
        [InlineData("DSDT", true)]
        [InlineData("SSDT", true)]
        [InlineData("SSDT1", true)]
        [InlineData("SSDT_0", true)]
        [InlineData("MSDM", false)]
        [InlineData("SLIC", false)]
        [InlineData("FACP", false)]
        [InlineData("FACS", false)]
        [InlineData("RSDT", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsSafeAcpiTable_AcceptsDsdtAndSsdt_ExcludesMsdmAndSlic(string signature, bool expected)
        {
            Assert.Equal(expected, DiagnosticProbeService.IsSafeAcpiTable(signature));
        }
    }
}
