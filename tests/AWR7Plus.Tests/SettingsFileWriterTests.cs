using System;
using System.Threading;
using AWR7Plus.Services;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Headless checks for the coalescing config writer (K-16): a burst of save requests
    /// inside one debounce window collapses into a single write carrying the latest state,
    /// a completed cycle arms a fresh window for the next request, and the synchronous
    /// flush persists the pending state immediately without waiting out the debounce.
    /// </summary>
    public sealed class SettingsFileWriterTests
    {
        private sealed class Harness : IDisposable
        {
            public int SerializeCalls;
            public int Writes;
            public int State;
            public string LastJson;

            private readonly SettingsFileWriter _writer;

            public Harness(int debounceMs)
            {
                _writer = new SettingsFileWriter(
                    "unused-config.json",
                    () =>
                    {
                        Interlocked.Increment(ref SerializeCalls);
                        return "v" + Volatile.Read(ref State);
                    },
                    (path, json) =>
                    {
                        Interlocked.Increment(ref Writes);
                        Volatile.Write(ref LastJson, json);
                    },
                    new FakeLog(),
                    debounceMs);
            }

            public void Schedule() => _writer.Schedule();
            public void Flush() => _writer.FlushSync();
            public void Dispose() => _writer.Dispose();
        }

        [Fact]
        public void Schedule_BurstCollapsesIntoOneWriteCarryingTheLatestState()
        {
            using var harness = new Harness(debounceMs: 40);

            // Three save requests arrive inside one debounce window (tab switch, gamma
            // toggle, fan rename): the first arms the window, the rest coalesce into it.
            harness.State = 1;
            harness.Schedule();
            harness.State = 2;
            harness.Schedule();
            harness.State = 3;
            harness.Schedule();

            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref harness.Writes) >= 1, 5000),
                "The coalesced write never completed.");
            Assert.Equal(1, Volatile.Read(ref harness.SerializeCalls));
            Assert.Equal(1, Volatile.Read(ref harness.Writes));
            // The write carries the LATEST state, not the state at the first request.
            Assert.Equal("v3", Volatile.Read(ref harness.LastJson));
        }

        [Fact]
        public void Schedule_AfterACompletedWrite_ArmsAFreshCycle()
        {
            using var harness = new Harness(debounceMs: 20);

            harness.State = 1;
            harness.Schedule();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref harness.Writes) >= 1, 5000));

            // The next request after a completed cycle must not be swallowed by coalescing.
            harness.State = 2;
            harness.Schedule();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref harness.Writes) >= 2, 5000));
            Assert.Equal("v2", Volatile.Read(ref harness.LastJson));
        }

        [Fact]
        public void FlushSync_PersistsPendingStateWithoutWaitingOutTheDebounce()
        {
            // A debounce far longer than the test: the flush must cancel the armed window
            // and write synchronously instead of blocking for it.
            using var harness = new Harness(debounceMs: 10000);

            harness.State = 7;
            harness.Schedule();
            harness.State = 42;
            harness.Flush();

            Assert.Equal(1, Volatile.Read(ref harness.Writes));
            Assert.Equal("v42", Volatile.Read(ref harness.LastJson));

            // The cancelled debounce never fires afterwards.
            Thread.Sleep(150);
            Assert.Equal(1, Volatile.Read(ref harness.Writes));
            Assert.Equal("v42", Volatile.Read(ref harness.LastJson));
        }

        [Fact]
        public void Schedule_AfterDispose_IsAnInertNoOp()
        {
            using var harness = new Harness(debounceMs: 20);
            harness.Dispose();

            harness.State = 9;
            harness.Schedule();
            Thread.Sleep(120);

            Assert.Equal(0, Volatile.Read(ref harness.Writes));
        }
    }
}
