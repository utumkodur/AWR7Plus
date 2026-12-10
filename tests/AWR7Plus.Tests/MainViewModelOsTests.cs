using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Windows 11 keeps reporting "Windows 10" as ProductName for compatibility, so the
    /// status bar relies on the build number (>= 22000) to correct the displayed OS name.
    /// </summary>
    public sealed class MainViewModelOsTests
    {
        [Fact]
        public void FormatOsVersion_DetectsWindows11FromBuild26300()
        {
            Assert.Equal("Windows 11 Pro (build 26300)",
                MainViewModel.FormatOsVersion("Windows 10 Pro", "26300"));
        }

        [Fact]
        public void FormatOsVersion_DetectsWindows11AtBuildBoundary()
        {
            Assert.Equal("Windows 11 Home (build 22000)",
                MainViewModel.FormatOsVersion("Windows 10 Home", "22000"));
        }

        [Fact]
        public void FormatOsVersion_KeepsWindows10BelowBuildBoundary()
        {
            Assert.Equal("Windows 10 Pro (build 19045)",
                MainViewModel.FormatOsVersion("Windows 10 Pro", "19045"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void FormatOsVersion_OmitsMissingOrEmptyBuild(string currentBuild)
        {
            Assert.Equal("Windows 10 Pro",
                MainViewModel.FormatOsVersion("Windows 10 Pro", currentBuild));
        }
    }
}
