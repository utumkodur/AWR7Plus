using System;
using System.IO;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// config.json LastTuningProfile must always name the profile the startup apply would replay:
    /// it follows a save, follows a load, and is cleared when that profile is deleted.
    /// </summary>
    public sealed class TuningProfileLifecycleTests
    {
        private static string NewDirectory()
            => Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));

        [Fact]
        public void LoadProfile_PersistsTheLastProfileName()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            store.Save("Alpha", new TuningProfile { Name = "Alpha" });
            var settings = new AppSettings();
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog(), settings);
            var settingsChanged = 0;
            vm.SettingsChanged += (_, _) => settingsChanged++;

            vm.SelectedProfile = "Alpha";

            Assert.Equal("Alpha", settings.LastTuningProfile);
            Assert.True(settingsChanged > 0);
        }

        [Fact]
        public void SaveProfile_PersistsTheLastProfileName()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            var settings = new AppSettings();
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog(), settings);

            vm.ProfileName = "Beta";
            vm.SaveProfileCommand.Execute(null);

            Assert.Equal("Beta", settings.LastTuningProfile);
            Assert.Contains("Beta", store.List());
        }

        [Fact]
        public void LoadMissingProfile_KeepsTheRecordedName()
        {
            var settings = new AppSettings { LastTuningProfile = "Kept" };
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = false };
            using var vm = new TuningViewModel(pawn, new FakeProfileStore(), new FakeLog(), settings);

            vm.LoadProfileByName("does-not-exist");

            Assert.Equal("Kept", settings.LastTuningProfile);
        }

        [Fact]
        public void DeleteRecordedProfile_ClearsTheRecordedName()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            store.Save("Gamma", new TuningProfile { Name = "Gamma" });
            var settings = new AppSettings { LastTuningProfile = "Gamma" };
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog(), settings);

            vm.DeleteProfileCore("Gamma");

            Assert.Equal(string.Empty, settings.LastTuningProfile);
            Assert.DoesNotContain("Gamma", store.List());
        }

        [Fact]
        public void DeleteAnotherProfile_KeepsTheRecordedName()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            store.Save("Delta", new TuningProfile { Name = "Delta" });
            store.Save("Epsilon", new TuningProfile { Name = "Epsilon" });
            var settings = new AppSettings { LastTuningProfile = "Delta" };
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog(), settings);

            vm.DeleteProfileCore("Epsilon");

            Assert.Equal("Delta", settings.LastTuningProfile);
            Assert.Contains("Delta", store.List());
            Assert.DoesNotContain("Epsilon", store.List());
        }
    }
}