using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

/// <summary>Optional READ-ONLY capability on an already held exact background target.
/// Does not acquire a target or grant, apply or preserve a setting. No callers in current product.</summary>
public interface IHeldBackgroundCpuSource
{
    HeldBackgroundCpuSample? ReadHeldCpu(ForegroundGame expectedGame, BackgroundEfficiency expectedPolicy);
}

/// <summary>Local ephemeral counters, not a document or authority. Explicit fields are ignored by
/// serialization. Read scope includes opaque existing-handle lease and monotonic clock identity.</summary>
public sealed class HeldBackgroundCpuSample
{
    private readonly object _leaseStamp;
    private readonly TimeProvider _clock;
    internal HeldBackgroundCpuSample(object leaseStamp, TimeProvider clock, ForegroundGame game,
        BackgroundFocusProcess target, BackgroundEfficiency efficiency, int logicalProcessors, TimeSpan at,
        long total, long idle, long gameTicks, long targetTicks)
    {
        _leaseStamp = leaseStamp; _clock = clock; Game = game; Target = target; Efficiency = efficiency;
        LogicalProcessors = logicalProcessors; At = at; TotalTicks = total; IdleTicks = idle;
        GameTicks = gameTicks; TargetTicks = targetTicks;
    }

    [JsonIgnore] public ForegroundGame Game { get; }
    [JsonIgnore] public BackgroundFocusProcess Target { get; }
    [JsonIgnore] public BackgroundEfficiency Efficiency { get; }
    [JsonIgnore] public int LogicalProcessors { get; }
    [JsonIgnore] public TimeSpan At { get; }
    [JsonIgnore] public long TotalTicks { get; }
    [JsonIgnore] public long IdleTicks { get; }
    [JsonIgnore] public long GameTicks { get; }
    [JsonIgnore] public long TargetTicks { get; }

    public bool HasSameReadScope(HeldBackgroundCpuSample other) =>
        _leaseStamp is not null && _clock is not null && ReferenceEquals(_leaseStamp, other._leaseStamp) && ReferenceEquals(_clock, other._clock) &&
        Game == other.Game && Target == other.Target && LogicalProcessors == other.LogicalProcessors;
    public override string ToString() => "Ephemeral held-target CPU sample (no action authority)";
}

internal readonly record struct HeldCpuBoundary(ForegroundGame Game, BackgroundFocusProcess Target,
    BackgroundEfficiency Efficiency, int LogicalProcessors);
internal readonly record struct HeldCpuCounters(long TotalTicks, long IdleTicks, long GameTicks, long TargetTicks);

/// <summary>Read-only fakeable port. Borrowed optional handle/current query-limited game handle
/// live for both boundary checks and counter acquisition; no reopen, close, write or enumeration method.</summary>
internal interface IHeldCpuQueryPort
{
    HeldCpuBoundary? ReadBoundary();
    HeldCpuCounters? ReadCounters();
}

/// <summary>One read at a time for the existing held process object. Its private object identity
/// stamps that exact lease; it is created lazily only for the dormant read capability.</summary>
internal sealed class HeldCpuReadScope
{
    private int _reading;
    internal HeldBackgroundCpuSample? TryRead(Func<object,HeldBackgroundCpuSample?> read)
    {
        if (Interlocked.CompareExchange(ref _reading,1,0) != 0) return null;
        try { return read(this); }
        catch (Exception) { return null; }
        finally { Volatile.Write(ref _reading,0); }
    }
}

internal static class HeldCpuSampler
{
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromMilliseconds(100);

    internal static bool ValidScope(ForegroundGame game, BackgroundFocusProcess target, BackgroundEfficiency policy) =>
        policy is BackgroundEfficiency.SystemManaged or BackgroundEfficiency.EcoQoS &&
        target.IsValid && !string.IsNullOrWhiteSpace(game.Name) && game.Name.Length <= 128 &&
        game.ProcessId > 0 && game.ProcessId != Environment.ProcessId && game.ProcessId != target.ProcessId &&
        game.CreatedFileTime > 0 && game.SessionId == target.SessionId && game.SessionId != 0 &&
        game.Window != 0 && game.Window != target.Window;

    internal static HeldBackgroundCpuSample? Read(IHeldCpuQueryPort port, object leaseStamp, TimeProvider clock,
        long readStartedAt, ForegroundGame expectedGame, BackgroundFocusProcess expectedTarget, BackgroundEfficiency expectedPolicy)
    {
        if (!ValidScope(expectedGame, expectedTarget, expectedPolicy)) return null;
        bool Fresh(long end) => clock.GetElapsedTime(readStartedAt, end) is var elapsed &&
            elapsed >= TimeSpan.Zero && elapsed <= ReadBudget;
        bool Matches(HeldCpuBoundary boundary) => boundary.Game == expectedGame && boundary.Target == expectedTarget &&
            boundary.Efficiency == expectedPolicy && boundary.LogicalProcessors is >= 1 and <= 64;
        try
        {
            if (!Fresh(clock.GetTimestamp()) || port.ReadBoundary() is not { } before || !Matches(before) ||
                !Fresh(clock.GetTimestamp())) return null;
            if (port.ReadCounters() is not { } raw || raw.TotalTicks <= 0 || raw.IdleTicks < 0 ||
                raw.IdleTicks > raw.TotalTicks || raw.GameTicks < 0 || raw.TargetTicks < 0) return null;
            var at = clock.GetTimestamp();
            if (!Fresh(at) || port.ReadBoundary() is not { } after || !Matches(after) || after != before ||
                !Fresh(clock.GetTimestamp())) return null;
            var sampleAt = clock.GetElapsedTime(0, at);
            if (sampleAt < TimeSpan.Zero) return null;
            return new(leaseStamp, clock, expectedGame, expectedTarget, expectedPolicy, before.LogicalProcessors,
                sampleAt, raw.TotalTicks, raw.IdleTicks, raw.GameTicks, raw.TargetTicks);
        }
        catch (Exception) { return null; } // no native/exception data leaves the read-only seam
    }
}

public static partial class ProcessPowerNative
{
    // Do NOT call OpenBackground here. The optional target must be the borrowed, still-live
    // exact checked handle, which can read both SystemManaged and EcoQoS. No target PID reopen.
    // The independently approved foreground game identity is verified using only query/synchronize.
    private static HeldBackgroundCpuSample? ReadHeldCpuEvidence(SafeProcessHandle heldTarget, BackgroundFocusOwner leaseOwner,
        BackgroundFocusProcess target, ForegroundGame game, BackgroundEfficiency expectedPolicy, object leaseStamp)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !HeldCpuSampler.ValidScope(game, target, expectedPolicy))
            return null;
        var clock = TimeProvider.System;
        var started = clock.GetTimestamp();
        try
        {
            if (GetActiveProcessorGroupCount() != 1 || Lifecycle(heldTarget) != true ||
                GetForegroundWindow() != game.Window || !TryWindowOwner(game.Window, out int foregroundPid) ||
                foregroundPid != game.ProcessId || !IsTopLevelVisible(game.Window)) return null;

            // Both are new read-only query handles; the optional process is NEVER opened by PID here.
            using var self = OpenFocusProcess(QueryLimited, false, Environment.ProcessId);
            using var foreground = OpenFocusProcess(QueryLimited | Synchronize, false, game.ProcessId);
            return HeldCpuSampler.Read(new HeldCpuNativePort(heldTarget, foreground, self, leaseOwner, target, game),
                leaseStamp, clock, started, game, target, expectedPolicy);
        }
        catch (Exception) { return null; }
    }

    private sealed class HeldCpuNativePort(SafeProcessHandle heldTarget, SafeProcessHandle foreground,
        SafeProcessHandle self, BackgroundFocusOwner leaseOwner, BackgroundFocusProcess target, ForegroundGame game) : IHeldCpuQueryPort
    {
        public HeldCpuBoundary? ReadBoundary()
        {
            // GetSystemTimes sums only the calling thread's primary group on >64 processors.
            // Never mix processor-group or capacity scopes; read the actual active count at both ends.
            if (GetActiveProcessorGroupCount() != 1) return null;
            uint processors = GetActiveProcessorCount(0);
            if (processors is < 1 or > 64 || GetProcessId(self) != Environment.ProcessId ||
                !TryReadOwner(self, out var currentOwner) || currentOwner != leaseOwner ||
                Lifecycle(foreground) != true || GetProcessId(foreground) != game.ProcessId ||
                GetForegroundWindow() != game.Window || !IsTopLevelVisible(game.Window) ||
                !TryWindowOwner(game.Window, out int foregroundPid) || foregroundPid != game.ProcessId ||
                !TryReadOwner(foreground, out var gameOwner) || !leaseOwner.Permits(gameOwner) ||
                gameOwner.Session != game.SessionId ||
                !GetProcessTimes(foreground, out long born, out _, out _, out _) || born != game.CreatedFileTime ||
                Inspect(heldTarget, leaseOwner, target.Window) != target || !IsBackgroundWindow(target.Window, target.ProcessId))
                return null;
            var policy = ReadEfficiency(heldTarget);
            // Recheck the window owners and both held lifetimes after the slower ownership checks.
            if (Lifecycle(foreground) != true || Lifecycle(heldTarget) != true ||
                GetForegroundWindow() != game.Window || !TryWindowOwner(game.Window, out foregroundPid) ||
                foregroundPid != game.ProcessId || !IsTopLevelVisible(game.Window) ||
                !IsBackgroundWindow(target.Window, target.ProcessId) || GetActiveProcessorGroupCount() != 1 ||
                GetActiveProcessorCount(0) != processors) return null;
            return new(game, target, policy, (int)processors);
        }

        public HeldCpuCounters? ReadCounters()
        {
            // Cumulative CPU time from the two exact held processes, in FILETIME 100ns ticks.
            // Kernel system time includes idle. It is not a GPU, FPS or latency counter.
            if (!GetProcessTimes(heldTarget, out long targetBorn, out _, out long targetKernel, out long targetUser) ||
                targetBorn != target.CreatedFileTime || targetKernel < 0 || targetUser < 0 ||
                !GetProcessTimes(foreground, out long gameBorn, out _, out long gameKernel, out long gameUser) ||
                gameBorn != game.CreatedFileTime || gameKernel < 0 || gameUser < 0 ||
                !GetSystemTimes(out long idle, out long systemKernel, out long systemUser) ||
                idle < 0 || systemKernel < idle || systemUser < 0) return null;
            return new(checked(systemKernel + systemUser), idle, checked(gameKernel + gameUser), checked(targetKernel + targetUser));
        }
    }

    [DllImport("kernel32.dll")] private static extern uint GetActiveProcessorCount(ushort groupNumber);
}
