using System;
using System.Runtime.InteropServices;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Minimal kernel32 helper for pinning the current thread to one physical core while a
    /// per-core MSR (DTS temperature) is read. This is thread scheduling only and is unrelated
    /// to the MSR driver, so it stays separate from the PawnIO transport.
    /// </summary>
    internal static class ThreadAffinity
    {
        /// <summary>Pins the current thread to <paramref name="coreIndex"/>; returns the previous mask.</summary>
        internal static bool TryPin(int coreIndex, out UIntPtr previousMask)
        {
            previousMask = SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)(1UL << coreIndex));
            return previousMask != UIntPtr.Zero;
        }

        /// <summary>Restores the affinity mask captured by <see cref="TryPin"/>.</summary>
        internal static void Restore(UIntPtr previousMask)
        {
            if (previousMask != UIntPtr.Zero)
                SetThreadAffinityMask(GetCurrentThread(), previousMask);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);
    }
}
