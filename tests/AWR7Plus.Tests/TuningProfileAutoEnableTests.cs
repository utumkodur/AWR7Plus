using System;
using System.IO;
using System.Text.Json;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// AutoEnablePawnIo is profile-scoped consent: true by default (and for legacy JSON without the
    /// field), false when the user opts out, and it survives every save / load / store round trip.
    /// </summary>
    public sealed class TuningProfileAutoEnableTests
    {
        private static string NewDirectory()
            => Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));

        [Fact]
        public void NewProfile_AllowsPawnIoAutoEnableByDefault()
        {
            Assert.True(new TuningProfile().AutoEnablePawnIo);
            Assert.True(TuningProfile.CreateDefaults().AutoEnablePawnIo);
        }

        [Fact]
        public void LegacyJsonWithoutTheField_DefaultsToTrue()
        {
            var profile = JsonSerializer.Deserialize<TuningProfile>(
                "{\"Name\":\"legacy\"}", AppSettings.JsonOptions);

            Assert.NotNull(profile);
            Assert.True(profile.AutoEnablePawnIo);
        }

        [Fact]
        public void JsonRoundTrip_KeepsAutoEnableFalse()
        {
            var json = JsonSerializer.Serialize(
                new TuningProfile { Name = "manual", AutoEnablePawnIo = false }, AppSettings.JsonOptions);
            var loaded = JsonSerializer.Deserialize<TuningProfile>(json, AppSettings.JsonOptions);

            Assert.NotNull(loaded);
            Assert.False(loaded.AutoEnablePawnIo);
        }

        [Fact]
        public void ProfileStore_RoundTripsAutoEnable()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            store.Save("Manual", new TuningProfile { Name = "Manual", AutoEnablePawnIo = false });

            var loaded = store.Load<TuningProfile>("Manual");

            Assert.NotNull(loaded);
            Assert.False(loaded.AutoEnablePawnIo);
        }

        [Fact]
        public void ViewModel_RoundTripsTheFlagThroughSaveAndLoad()
        {
            var store = new ProfileStore(NewDirectory(), "tuning");
            var pawn = new FakePawnIoOcService { IsReady = true, IsDriverPresent = false };
            using var vm = new TuningViewModel(pawn, store, new FakeLog());

            vm.AutoEnablePawnIo = false;
            vm.ProfileName = "ManualOnly";
            vm.SaveProfileCommand.Execute(null);

            var saved = store.Load<TuningProfile>("ManualOnly");
            Assert.NotNull(saved);
            Assert.False(saved.AutoEnablePawnIo);

            vm.AutoEnablePawnIo = true;
            vm.LoadProfileByName("ManualOnly");
            Assert.False(vm.AutoEnablePawnIo);
        }
    }
}
