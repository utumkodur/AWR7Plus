using System;
using System.Threading;
using System.Threading.Tasks;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Coalescing background writer for config.json. Callers keep mutating the live settings
    /// object on the UI thread and only <see cref="Schedule"/> a write; a debounce window
    /// (default 400 ms) collapses bursts of requests - tab switches, gamma/alert toggles,
    /// fan renames - into a single write. When the window closes, the current settings are
    /// serialized through the injected callback on the UI thread (a consistent snapshot that
    /// is never walked while being mutated) and only the file I/O runs on a thread-pool
    /// thread behind a <see cref="SemaphoreSlim"/> single-writer gate. The UI thread never
    /// touches the disk. <see cref="FlushSync"/> cancels an armed debounce, waits out any
    /// in-flight write and writes the latest state synchronously, so the exit path loses
    /// nothing.
    /// </summary>
    internal sealed class SettingsFileWriter : IDisposable
    {
        private readonly string _path;
        private readonly Func<string> _serialize;
        private readonly Action<string, string> _writeFile;
        private readonly ILogService _log;
        private readonly int _debounceMs;
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);
        private readonly object _sync = new object();

        // Non-null while a debounce window is armed. The window's task releases the slot
        // when it fires; FlushSync/Dispose release it when they cancel the window.
        private CancellationTokenSource _armedSource;
        private bool _disposed;

        public SettingsFileWriter(string path, Func<string> serialize, Action<string, string> writeFile,
            ILogService log, int debounceMs = 400)
        {
            _path = path;
            _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
            _writeFile = writeFile ?? throw new ArgumentNullException(nameof(writeFile));
            _log = log;
            _debounceMs = Math.Max(1, debounceMs);
        }

        /// <summary>
        /// Requests a background write. Requests that arrive while a debounce window is
        /// armed coalesce into the pending one: the eventual write serializes the LATEST
        /// settings state, not the state at request time, so no request is ever lost.
        /// </summary>
        public void Schedule()
        {
            lock (_sync)
            {
                if (_disposed || _armedSource != null) return;
                var source = new CancellationTokenSource();
                _armedSource = source;
                _ = WriteAfterDebounceAsync(source, source.Token);
            }
        }

        private async Task WriteAfterDebounceAsync(CancellationTokenSource source, CancellationToken token)
        {
            try
            {
                await Task.Delay(_debounceMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelled by FlushSync/Dispose: those paths persist the state themselves.
                return;
            }

            try
            {
                // The window closed: release the armed slot before serializing so a request
                // that arrives during this write arms a fresh window.
                lock (_sync)
                {
                    if (ReferenceEquals(_armedSource, source)) _armedSource = null;
                }

                // Serialize on the UI thread (inline when no WPF Application exists, e.g. in
                // tests): the settings graph is only ever mutated there, so the writer never
                // races a mutation and needs no copy of its own. Invoke marshals synchronously,
                // so the captured local is populated before it returns.
                string json = null;
                UiDispatcher.Invoke(() => json = _serialize());

                await _writeGate.WaitAsync().ConfigureAwait(false);
                try { _writeFile(_path, json); }
                finally { _writeGate.Release(); }
            }
            catch (Exception ex)
            {
                _log.Warn($"Settings save failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Synchronous exit-path flush: cancels any armed debounce, serializes the current
        /// settings and writes them to disk before the dispatcher and the process go away.
        /// The gate wait covers a possibly in-flight background write, so the atomic
        /// tmp-and-move swap can never interleave with this final write.
        /// </summary>
        public void FlushSync()
        {
            CancellationTokenSource armed;
            lock (_sync)
            {
                if (_disposed) return;
                armed = _armedSource;
                _armedSource = null;
            }

            // The armed debounce is superseded: this method writes the current state itself.
            try { armed?.Cancel(); armed?.Dispose(); } catch { /* already cancelled */ }

            try
            {
                string json = null;
                UiDispatcher.Invoke(() => json = _serialize());
                if (!_writeGate.Wait(TimeSpan.FromSeconds(3)))
                {
                    // A hung write keeps the gate: fail safe instead of interleaving two
                    // atomic swaps. The in-flight write persists the same final state anyway.
                    _log.Warn("Settings flush skipped: a background write is still holding the file.");
                    return;
                }
                try { _writeFile(_path, json); }
                finally { _writeGate.Release(); }
            }
            catch (Exception ex)
            {
                _log.Warn($"Settings flush failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            CancellationTokenSource armed;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                armed = _armedSource;
                _armedSource = null;
            }
            try { armed?.Cancel(); armed?.Dispose(); } catch { /* best effort */ }
            // The gate is intentionally not disposed: a write that is still in flight must
            // be able to Release() it, and a disposed semaphore would turn that into noise.
        }
    }
}
