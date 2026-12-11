using System;
using System.IO;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// The boot-loop guard counts startup applies in a marker file, stands down after two, and
    /// clears the marker only when the machine or the app proved healthy.
    /// </summary>
    public sealed class TuningStartupGuardTests
    {
        private static string NewDirectory()
        {
            var directory = Path.Combine(Path.GetTempPath(), "AWR7Plus.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }

        [Fact]
        public void MissingMarker_ReadsZeroAttempts()
        {
            var guard = new TuningStartupGuard(NewDirectory());

            Assert.Equal(0, guard.Attempts);
            Assert.False(guard.LimitReached);
        }

        [Fact]
        public void RegisterAttempt_CreatesAndIncrementsTheMarker()
        {
            var directory = NewDirectory();
            var guard = new TuningStartupGuard(directory);

            guard.RegisterAttempt();
            Assert.Equal(1, guard.Attempts);
            Assert.True(File.Exists(guard.StateFile));

            guard.RegisterAttempt();
            Assert.Equal(TuningStartupGuard.MaxAttempts, guard.Attempts);
            Assert.True(guard.LimitReached);
        }

        [Fact]
        public void AttemptsAreCappedAtTheLimit()
        {
            var guard = new TuningStartupGuard(NewDirectory());

            for (var i = 0; i < 5; i++) guard.RegisterAttempt();

            Assert.Equal(TuningStartupGuard.MaxAttempts, guard.Attempts);
        }

        [Fact]
        public void MarkHealthy_DeletesTheMarker()
        {
            var guard = new TuningStartupGuard(NewDirectory());
            guard.RegisterAttempt();

            guard.MarkHealthy();

            Assert.Equal(0, guard.Attempts);
            Assert.False(File.Exists(guard.StateFile));
            Assert.False(guard.LimitReached);
        }

        [Fact]
        public void CorruptMarker_ReadsZeroAttempts()
        {
            var guard = new TuningStartupGuard(NewDirectory());
            File.WriteAllText(guard.StateFile, "not-a-number");

            Assert.Equal(0, guard.Attempts);
            Assert.False(guard.LimitReached);
        }

        [Fact]
        public void MarkerIsNotOfferedAsAProfile()
        {
            var root = NewDirectory();
            var guard = new TuningStartupGuard(Path.Combine(root, "profiles", "tuning"));
            guard.RegisterAttempt();
            var store = new ProfileStore(root, "tuning");

            Assert.Empty(store.List());
        }
    }
}
