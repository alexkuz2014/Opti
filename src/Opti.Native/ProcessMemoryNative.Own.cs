using System.Runtime.InteropServices;

namespace Opti.Native;

public static partial class ProcessMemoryNative
{
    /// <summary>Current process aggregate CPU duration and private commit only. The documented pseudo
    /// handle refers to the caller, is never inherited or closed, and is used only for the two reads.</summary>
    public static (long CpuTicks, long PrivateBytes)? ReadOwnProcessCounters()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return null;
        // No variable PID, OpenProcess, privileges or system-wide process snapshot.
        // Do not use Process.PrivateMemorySize64: its .NET Windows implementation queries
        // a system process information buffer to obtain the selected process's row.
        nint own = GetCurrentProcess();
        if (own == 0 || !GetOwnProcessTimes(own, out _, out _, out long kernel, out long user)) return null;
        uint size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>();
        var memory = SentinelEx(size); // existing EX layout; sentinel rejects unwritten PrivateUsage
        if (!GetOwnCountersEx(own, ref memory, size)) return null;
        return DecodeOwnProcessCounters(kernel, user, memory.PrivateUsage);
    }

    // FILETIME CPU durations are 100ns units, the same units as TimeSpan.Ticks.
    // No creation time, PID, memory address, individual thread or other counter is returned.
    internal static (long CpuTicks, long PrivateBytes)? DecodeOwnProcessCounters(long kernel, long user, nuint privateUsage)
    {
        if (kernel < 0 || user < 0 || user > long.MaxValue - kernel ||
            Decode(nuint.MaxValue, privateUsage, nuint.MaxValue)?.PrivateCommitBytes is not > 0) return null;
        return (kernel + user, (long)privateUsage);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", EntryPoint = "GetProcessTimes", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOwnProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOwnCountersEx(nint process, ref ProcessMemoryCountersEx counters, uint bytes);
}
