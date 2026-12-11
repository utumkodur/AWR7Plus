using System.Threading;
using AWR7Plus.Models;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// The PAWNIO OC toggle is the master switch: it must persist PawnIoEnabled in config.json and
    /// route through IPawnIoOcService.SetEnabled (the hard gate), not only flip a flag in memory.
    /// </summary>
    public sealed class TuningPawnIoPersistenceTests
    {
        [Fact]
        public void ToggleOn_PersistsMasterSwitch_AndRaisesSettingsChanged()
        {
            var settings = new AppSettings();
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = true, IsEnabled = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog(), settings);
            using var persisted = new ManualResetEventSlim();
            vm.SettingsChanged += (_, _) => persisted.Set();

            vm.TogglePawnIoCommand.Execute(null);

            Assert.True(persisted.Wait(2000),
                "toggling PAWNIO OC on must persist config.json PawnIoEnabled and raise SettingsChanged");
            Assert.True(settings.PawnIoEnabled);
            Assert.True(pawn.IsEnabled);
            Assert.True(vm.PawnIoEnabled);
        }

        [Fact]
        public void ToggleOff_PersistsMasterSwitch_AndRaisesSettingsChanged()
        {
            var settings = new AppSettings { PawnIoEnabled = true };
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = true, IsEnabled = true };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog(), settings);
            using var persisted = new ManualResetEventSlim();
            vm.SettingsChanged += (_, _) => persisted.Set();

            vm.TogglePawnIoCommand.Execute(null);

            Assert.True(persisted.Wait(2000),
                "toggling PAWNIO OC off must persist config.json PawnIoEnabled = false");
            Assert.False(settings.PawnIoEnabled);
            Assert.False(pawn.IsEnabled);
            Assert.False(vm.PawnIoEnabled);
        }

        [Fact]
        public void ToggleWithoutSettings_DoesNotThrow()
        {
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = true, IsEnabled = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog());
            using var toggled = new ManualResetEventSlim();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TuningViewModel.PawnIoEnabled)) toggled.Set();
            };

            vm.TogglePawnIoCommand.Execute(null);

            Assert.True(toggled.Wait(2000));
            Assert.True(pawn.IsEnabled);
        }
    }
}