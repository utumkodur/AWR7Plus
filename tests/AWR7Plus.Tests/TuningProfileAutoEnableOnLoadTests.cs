using System;
using System.IO;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// A loaded profile may switch PawnIO ON (AutoEnablePawnIo) but must never write MSRs itself.
    /// APPLY NOW keeps its original contract: it only writes when the backend is already ready.
    /// </summary>
    public sealed class TuningProfileAutoEnableOnLoadTests
    {
        private static string NewDirectory()
            => Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));

        [Fact]
        public void LoadProfileWithConsent_EnablesPawnIoAndPersistsTheSwitch()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            store.Save("Daily", new TuningProfile { Name = "Daily", AutoEnablePawnIo = true });
            var settings = new AppSettings { PawnIoEnabled = false };
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = true, IsEnabled = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog(), settings);

            vm.SelectedProfile = "Daily";

            Assert.True(pawn.IsEnabled);
            Assert.True(settings.PawnIoEnabled);
            Assert.True(vm.PawnIoEnabled);
            Assert.Empty(pawn.WriteCalls); // loading never writes MSRs
        }

        [Fact]
        public void LoadProfileWithoutConsent_KeepsPawnIoOff()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            store.Save("Manual", new TuningProfile { Name = "Manual", AutoEnablePawnIo = false });
            var settings = new AppSettings { PawnIoEnabled = false };
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = true, IsEnabled = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog(), settings);

            vm.SelectedProfile = "Manual";

            Assert.False(pawn.IsEnabled);
            Assert.False(settings.PawnIoEnabled);
            Assert.False(vm.PawnIoEnabled);
            Assert.Empty(pawn.WriteCalls);
        }

        [Fact]
        public void LoadProfileWithConsentButNoDriver_KeepsPawnIoOff()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            store.Save("Daily", new TuningProfile { Name = "Daily", AutoEnablePawnIo = true });
            var settings = new AppSettings { PawnIoEnabled = false };
            var pawn = new FakePawnIoOcService { IsReady = false, IsDriverPresent = false, IsEnabled = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog(), settings);

            vm.SelectedProfile = "Daily";

            Assert.False(pawn.IsEnabled);
            Assert.False(settings.PawnIoEnabled);
            Assert.False(vm.PawnIoEnabled);
        }
    }
}
