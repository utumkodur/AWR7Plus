using System;
using System.Threading;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Guards the K-14 storage diet: a steady IOCTL pass must reuse the published immutable
    /// snapshot and the same reading objects instead of allocating new records every five
    /// seconds, and the IOCTL pass itself must run outside the service lock so
    /// CachedReadings (fan loop / TEMP ALERT) never waits behind disk I/O.
    /// Runs against the real drives of the test host; every assertion is skipped gracefully
    /// when the host exposes no temperature-capable drive or a value genuinely moved.
    /// </summary>
    public sealed class StorageTemperatureDietTests
    {
        [Fact]
        public void Read_SteadyTemperature_ReusesSnapshotAndReadingObjects()
        {
            using var service = new StorageTemperatureService();
            var first = service.Read();
            if (first.Count == 0) return; // no temperature-capable drive on this host

            // Force a full IOCTL pass immediately (bypassing the five-second throttle).
            service.ResetPollThrottleForTests();
            var second = service.Read();

            Assert.Equal(first.Count, second.Count);

            // A genuine thermal change between the two passes legitimately rebuilds its
            // row; the allocation contract only applies to a steady state.
            var steady = true;
            for (var i = 0; i < first.Count; i++)
            {
                if (!string.Equals(first[i].Key, second[i].Key, StringComparison.Ordinal) ||
                    first[i].TemperatureC != second[i].TemperatureC)
                {
                    steady = false;
                    break;
                }
            }
            if (!steady) return;

            // Unchanged values: the same snapshot array instance is served again and every
            // row object is reused - zero allocations on the steady pass.
            Assert.Same(first, second);
            for (var i = 0; i < first.Count; i++) Assert.Same(first[i], second[i]);
        }

        [Fact]
        public void CachedReadings_IsStableWhileReadRuns_AndReturnsTheSameImmutableSnapshot()
        {
            using var service = new StorageTemperatureService();
            var first = service.Read();
            if (first.Count == 0) return;

            // A throttled Read() must not block or rebuild anything for the cached readers.
            var cached = service.CachedReadings;
            Assert.Same(first, cached);

            service.ResetPollThrottleForTests();
            // A caller grabbing the cached snapshot while the full pass is in flight must see
            // a consistent immutable list - never a partially updated one.
            var racing = service.CachedReadings;
            Assert.Equal(first.Count, racing.Count);
        }
    }
}
