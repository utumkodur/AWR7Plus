using System;
using System.Diagnostics;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Rate limiter for identical, repeating hardware failures. A register the IntelMSR.bin
    /// module rejects (or a mailbox command the CPU refuses) fails again on every poll or
    /// retry; the first occurrence is logged and exact repeats inside the window are dropped,
    /// so the log keeps the diagnostic line without being flooded. A different register,
    /// operation or status code is always a new error and is logged at once.
    ///
    /// Not thread-safe by itself: callers serialize it together with their own device I/O
    /// (both PawnIO classes call it under their gate).
    /// </summary>
    internal sealed class RepeatedErrorThrottle
    {
        private readonly long _windowTicks;
        private int _operation = -1;
        private uint _register;
        private int _status = int.MinValue;
        private long _lastTicks;

        /// <param name="windowSeconds">How long an identical failure stays suppressed.</param>
        public RepeatedErrorThrottle(double windowSeconds)
        {
            _windowTicks = Math.Max(1L, (long)(Stopwatch.Frequency * windowSeconds));
        }

        /// <summary>
        /// True when this exact failure should be logged now. The caller builds the log string
        /// only when this returns true, so a suppressed repeat never allocates.
        /// </summary>
        /// <param name="operation">Caller-defined discriminator (e.g. read vs. write).</param>
        /// <param name="register">MSR index, mailbox command or any other location key.</param>
        /// <param name="status">Native HRESULT / mailbox completion code.</param>
        /// <param name="nowTicks">Stopwatch timestamp (injected so tests need no real waiting).</param>
        public bool ShouldLog(int operation, uint register, int status, long nowTicks)
        {
            if (_status == status && _operation == operation && _register == register &&
                nowTicks - _lastTicks < _windowTicks)
                return false;

            _operation = operation;
            _register = register;
            _status = status;
            _lastTicks = nowTicks;
            return true;
        }
    }
}
