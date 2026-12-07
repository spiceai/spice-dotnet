/*
Copyright 2026 The Spice.ai OSS Authors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/

using System.Runtime.InteropServices;

namespace Spice.Adbc;

/// <summary>
/// Undoes the one change the Go runtime in the native ADBC FlightSQL driver makes to the
/// .NET runtime's signal handling, which otherwise crashes the process.
/// </summary>
/// <remarks>
/// <para>
/// The driver is a Go c-shared library. When it loads, the Go runtime adds <c>SA_ONSTACK</c>
/// to every signal handler that is already installed and that Go does not take over. One of
/// those is the .NET runtime's thread-activation handler on <c>SIGRTMIN</c>, which the GC
/// sends to a managed thread to suspend it. With <c>SA_ONSTACK</c> set, that handler runs on
/// the runtime's small (about 12 KB) alternate signal stack instead of the thread's own stack.
/// It needs more than that, so it runs into the guard page and the process dies with SIGSEGV
/// (exit code 139) and no managed exception. That only happens when the GC interrupts a thread
/// that is in managed code, so it shows up as an intermittent crash under allocation-heavy
/// work, such as reading a large Flight stream after a parameterized query.
/// </para>
/// <para>
/// The .NET runtime sends that signal only to its own managed threads with
/// <c>pthread_kill</c>, never to the Go runtime's threads, so its handler does not need
/// <c>SA_ONSTACK</c>. This clears the flag on that one signal and leaves every other handler
/// as the Go runtime set it. Only Linux uses an activation signal; Windows and macOS suspend
/// threads another way.
/// </para>
/// </remarks>
internal static class GoSignalStackFix
{
    // Linux x86-64 and arm64 (glibc and musl): struct sigaction is
    // { handler (8 bytes), sa_mask (128 bytes), int sa_flags, ..., sa_restorer }.
    private const int SigactionSize = 256;
    private const int SaFlagsOffset = 136;
    internal const int SaOnStack = 0x08000000;

    private static readonly IntPtr SigDfl = IntPtr.Zero;
    private static readonly IntPtr SigIgn = new(1);

    /// <summary>
    /// Whether this platform uses a .NET activation signal whose flags this can read and fix.
    /// </summary>
    internal static bool IsSupported =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Linux) &&
        (RuntimeInformation.ProcessArchitecture == Architecture.X64 ||
         RuntimeInformation.ProcessArchitecture == Architecture.Arm64);

    /// <summary>
    /// Clears <c>SA_ONSTACK</c> from the .NET activation signal handler if the Go runtime set
    /// it. Call this after loading the native driver. Does nothing where it does not apply,
    /// and never throws.
    /// </summary>
    internal static void Apply()
    {
        if (!IsSupported)
        {
            return;
        }

        try
        {
            ClearOnStack(NativeMethods.__libc_current_sigrtmin());
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // An unusual libc. Leave the handlers as they are.
        }
    }

    /// <summary>
    /// Reads the flags of the handler installed for the .NET activation signal, or null when
    /// they cannot be read on this platform.
    /// </summary>
    internal static int? GetActivationSignalFlags()
    {
        if (!IsSupported)
        {
            return null;
        }

        var action = Marshal.AllocHGlobal(SigactionSize);
        try
        {
            if (NativeMethods.sigaction(NativeMethods.__libc_current_sigrtmin(), IntPtr.Zero, action) != 0)
            {
                return null;
            }
            return Marshal.ReadInt32(action, SaFlagsOffset);
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    private static void ClearOnStack(int signal)
    {
        var action = Marshal.AllocHGlobal(SigactionSize);
        try
        {
            for (var i = 0; i < SigactionSize; i++)
            {
                Marshal.WriteByte(action, i, 0);
            }

            if (NativeMethods.sigaction(signal, IntPtr.Zero, action) != 0)
            {
                return;
            }

            var handler = Marshal.ReadIntPtr(action);
            var flags = Marshal.ReadInt32(action, SaFlagsOffset);
            if (handler == SigDfl || handler == SigIgn || (flags & SaOnStack) == 0)
            {
                return;
            }

            Marshal.WriteInt32(action, SaFlagsOffset, flags & ~SaOnStack);
            _ = NativeMethods.sigaction(signal, action, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    private static class NativeMethods
    {
        [DllImport("libc", EntryPoint = "sigaction")]
        internal static extern int sigaction(int signum, IntPtr act, IntPtr oldact);

        [DllImport("libc", EntryPoint = "__libc_current_sigrtmin")]
        internal static extern int __libc_current_sigrtmin();
    }
}
