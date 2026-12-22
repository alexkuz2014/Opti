using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Opti.Native;

// Only transient observations. A sample is not a handle or permission to write.
public readonly record struct ForegroundGame(string Name, int ProcessId, long CreatedFileTime, uint SessionId, nint Window);
public readonly record struct BackgroundCpu(BackgroundFocusProcess Identity, long CpuTicks);
public sealed record GameCpuSnapshot(ForegroundGame Game, TimeSpan At, long TotalTicks, long IdleTicks,
    long GameTicks, IReadOnlyList<BackgroundCpu> Background);

public static partial class ProcessPowerNative
{
    /// <summary>
    /// Read-only, limited-query handles. No game paths, input hooks or process names as authorization.
    /// GetSystemTimes includes idle in kernel time. Over 64 CPUs it can cover only one group, so bail out.
    /// https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getsystemtimes
    /// </summary>
    public static GameCpuSnapshot? ReadGameCpu(Func<string, bool> isGame, bool includeTargets)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || GetActiveProcessorGroupCount() != 1) return null;
        var window = GetForegroundWindow();
        if (window == 0 || !TryWindowOwner(window, out int pid) || pid == Environment.ProcessId ||
            !IsTopLevelVisible(window)) return null;

        using var game = OpenFocusProcess(QueryLimited | Synchronize, false, pid);
        if (Lifecycle(game) != true) return null;
        using var app = Process.GetProcessById(pid);
        string name = app.ProcessName;
        if (!isGame(name)) return null;
        using var self = OpenFocusProcess(QueryLimited, false, Environment.ProcessId);
        if (!TryReadOwner(self, out var owner) || !TryReadOwner(game, out var actual) || !owner.Permits(actual)) return null;

        var rows = includeTargets ? ReviewBackground() : [];
        if (rows is null || rows.Count > 32) return null;
        var candidates = new List<BackgroundCpu>();
        long started = Stopwatch.GetTimestamp();
        foreach (var target in rows)
        {
            if (target.ProcessId == pid || !IsBackgroundWindow(target.Window, target.ProcessId)) return null;
            using var handle = OpenFocusProcess(QueryLimited | Synchronize, false, target.ProcessId);
            if (Inspect(handle, owner, target.Window) != target ||
                !GetProcessTimes(handle, out var born, out _, out var kernel, out var user) ||
                born != target.CreatedFileTime || kernel < 0 || user < 0 || Lifecycle(handle) != true) return null;
            candidates.Add(new(target, checked(kernel + user)));
        }

        if (!GetProcessTimes(game, out long created, out _, out long gameKernel, out long gameUser) ||
            created <= 0 || gameKernel < 0 || gameUser < 0 ||
            !GetSystemTimes(out long idle, out long systemKernel, out long systemUser) ||
            idle < 0 || systemKernel < idle || systemUser < 0 ||
            GetForegroundWindow() != window || !TryWindowOwner(window, out int current) || current != pid ||
            Lifecycle(game) != true || Stopwatch.GetElapsedTime(started) > TimeSpan.FromMilliseconds(100)) return null;
        return new(new(name, pid, created, actual.Session, window), Stopwatch.GetElapsedTime(0),
            checked(systemKernel + systemUser), idle, checked(gameKernel + gameUser), candidates);
    }

    [DllImport("kernel32.dll")] private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
