using System.Runtime.InteropServices;

namespace Opti.Workflow.Adaptive;

/// <summary>Read only the calling thread. No process/thread opening, affinity,
/// priority, or power policy operations; the pseudo handle must not be closed.</summary>
internal sealed class PassiveCpuWindowsThreadMeter : IPassiveCpuThreadMeter
{
    public PassiveCpuThreadReading? ReadCurrent()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            uint id = GetCurrentThreadId();
            if (id == 0 || !GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user)) return null;
            ulong k = kernel.Ticks, u = user.Ticks;
            if (k > long.MaxValue || u > (ulong)long.MaxValue - k) return null;
            return new(id, (long)(k + u));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        internal uint Low, High;
        internal readonly ulong Ticks => ((ulong)High << 32) | Low;
    }
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr handle, out NativeFileTime created, out NativeFileTime exited,
        out NativeFileTime kernel, out NativeFileTime user);
}
