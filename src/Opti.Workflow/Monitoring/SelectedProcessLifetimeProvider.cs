using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Opti.Workflow.Monitoring;

internal enum HeldProcessWait { Unavailable, Alive, Exited }
internal readonly record struct SelectedForegroundWindow(nint Window, uint Thread, uint Process)
{
    internal bool IsValid => Window != 0 && Thread != 0 && Process != 0;
}
internal interface ISelectedProcessReadHandle : IDisposable
{
    bool IsOpen { get; }
    bool ClosureConfirmed { get; }
    SelectedProcessOpenRequest? ReadIdentity();
    HeldProcessWait PollZero();
}
internal interface ISelectedProcessReadApi
{
    ISelectedProcessReadHandle? OpenOnce(int pid, uint access, bool inherit);
    uint? ReadSessionId(int pid); // initial admission only
    SelectedForegroundWindow? ReadForegroundWindow(); // transient window owner; never open that process
}

/// <summary>One read-only held process from the explicit selected row; no path, name, setter,
/// enumeration, realtime capture or later PID reopen. Fake-port tests exercise this exact core.
/// The dormant synchronous native provider is not suitable for production blocking custody yet.</summary>
internal sealed class SelectedProcessLifetimeProvider(ISelectedProcessReadApi api) : IPassiveSelectedProcessFixturePort
{
    internal const uint QueryLimitedInformation = 0x1000, Synchronize = 0x00100000;
    internal const uint ExactAccess = QueryLimitedInformation | Synchronize;
    private readonly object _gate = new();
    private bool _opened;
    private ISelectedProcessReadHandle? _handle;
    private SelectedProcessLease? _lease;
    private long _frequency, _highWater;
    public SelectedProcessLease? OpenSelected(SelectedProcessOpenRequest request, TimeProvider clock)
    {
        lock (_gate)
        {
            if (_opened || request.Pid <= 0 || request.Pid == Environment.ProcessId || request.CreatedUtcTicks <= 0 ||
                request.CreatedUtcTicks > DateTime.MaxValue.Ticks || !SelectedProcessClick.TryClock(clock, out long first, out _frequency)) return null;
            _opened = true; _highWater = first; // even a refusal cannot reopen another PID
            ISelectedProcessReadHandle? opened = null;
            try
            {
                opened = api.OpenOnce(request.Pid, ExactAccess, false);
                if (opened is null || !ReadExact(opened, request, clock, out var before, out _) || before != HeldProcessWait.Alive) return null;
                uint? ownSession = api.ReadSessionId(Environment.ProcessId), selectedSession = api.ReadSessionId(request.Pid);
                if (ownSession is not > 0 || selectedSession != ownSession ||
                    !ReadExact(opened, request, clock, out var after, out long acquired) || after != HeldProcessWait.Alive || _highWater - first > _frequency) return null;
                _handle = opened;
                _lease = new(request, clock, acquired, CloseOwned);
                opened = null; // exact handle custody transferred to lease callback
                return _lease;
            }
            catch { return null; }
            finally { if (opened is not null) try { opened.Dispose(); } catch { } }
        }
    }
    public SelectedProcessPoint? ReadHeld(SelectedProcessLease lease)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(lease, _lease) || !lease.IsHeld || _handle is not { } held) return null;
            try
            {
                if (!Advance(lease.Clock, out long requested) || !ReadExact(held, lease.Observed, lease.Clock, out var before, out long first)) return Fail(lease);
                if (!Current(lease, held) || _highWater - requested > _frequency) return Fail(lease);
                if (before == HeldProcessWait.Exited) return Point(lease, first, SelectedProcessPointKind.Exited);
                // Observe a window owner twice. Matching snapshots are still only a point,
                // not proof of focus duration. Never inspect a foreign process, title or path.
                SelectedForegroundWindow? a = null, b = null;
                long pointAt;
                try { a = api.ReadForegroundWindow(); b = api.ReadForegroundWindow(); } catch { a = b = null; }
                if (!Advance(lease.Clock, out pointAt) || !Current(lease, held) ||
                    !ReadExact(held, lease.Observed, lease.Clock, out var after, out long last) || !Current(lease, held)) return Fail(lease);
                if (_highWater - requested > _frequency) return Fail(lease); // metadata verification tail cannot validate a late observation
                if (after == HeldProcessWait.Exited) return Point(lease, last, SelectedProcessPointKind.Exited);
                if (a is { IsValid: true } firstWindow && b == firstWindow)
                    return Point(lease, pointAt, firstWindow.Process == (uint)lease.Observed.Pid
                        ? SelectedProcessPointKind.AliveForeground : SelectedProcessPointKind.AliveNotForeground);
                return Point(lease, last, SelectedProcessPointKind.AliveForegroundUnknown);
            }
            catch { return Fail(lease); }
        }
    }
    private static SelectedProcessPoint Point(SelectedProcessLease lease, long when, SelectedProcessPointKind kind) =>
        new(lease, lease.Observed, lease.Clock, when, kind);
    private bool Current(SelectedProcessLease lease, ISelectedProcessReadHandle handle) =>
        ReferenceEquals(_lease, lease) && ReferenceEquals(_handle, handle) && lease.IsHeld && handle.IsOpen;
    private SelectedProcessPoint? Fail(SelectedProcessLease lease) { lease.Dispose(); return null; }
    private bool Advance(TimeProvider clock, out long tick)
    {
        if (!SelectedProcessClick.TryClock(clock, out tick, out long frequency) || frequency != _frequency || tick < _highWater) return false;
        _highWater = tick; return true;
    }
    private bool ReadExact(ISelectedProcessReadHandle handle, SelectedProcessOpenRequest expected, TimeProvider clock,
        out HeldProcessWait wait, out long observed)
    {
        wait = HeldProcessWait.Unavailable; observed = 0;
        if (!handle.IsOpen || handle.ReadIdentity() != expected) return false;
        wait = handle.PollZero();
        // Timestamp the actual wait observation, not the end of metadata verification.
        if (wait is not (HeldProcessWait.Alive or HeldProcessWait.Exited) || !Advance(clock, out observed) ||
            !handle.IsOpen || handle.ReadIdentity() != expected || !Advance(clock, out _)) return false;
        return true;
    }
    private void CloseOwned()
    {
        lock (_gate)
        {
            var handle = _handle; _handle = null; _lease = null;
            if (handle is null) throw new InvalidOperationException("Held process custody unavailable.");
            handle.Dispose();
            if (!handle.ClosureConfirmed) throw new InvalidOperationException("Held process close unconfirmed.");
        }
    }
}

/// <summary>Source-only dormant Win32 adapter. No runtime, environment, CLI, build flag, UI or
/// automatic foreground activation. A separate exact hosted own-process proof is required.</summary>
internal static class WindowsSelectedProcessProviderFactory
{
    private static bool NativeApproval => false;
    internal static IPassiveSelectedProcessFixturePort? TryCreate() => NativeApproval &&
        OperatingSystem.IsWindowsVersionAtLeast(10) && RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? new SelectedProcessLifetimeProvider(new WindowsReadApi()) : null;

    private sealed class WindowsReadApi : ISelectedProcessReadApi
    {
        public ISelectedProcessReadHandle? OpenOnce(int pid, uint access, bool inherit)
        {
            if (access != SelectedProcessLifetimeProvider.ExactAccess || inherit || pid <= 0) return null;
            var handle = NativeMethods.OpenProcess(access, false, (uint)pid);
            if (handle.IsInvalid || handle.IsClosed) { handle.Dispose(); return null; }
            return new WindowsReadHandle(handle);
        }
        public uint? ReadSessionId(int pid) => pid > 0 && NativeMethods.ProcessIdToSessionId((uint)pid, out uint value) ? value : null;
        public SelectedForegroundWindow? ReadForegroundWindow()
        {
            nint window = NativeMethods.GetForegroundWindow();
            if (window == 0) return null;
            uint thread = NativeMethods.GetWindowThreadProcessId(window, out uint process);
            if (thread == 0 || process == 0 || NativeMethods.GetForegroundWindow() != window) return null;
            return new(window, thread, process);
        }
    }
    private sealed class WindowsReadHandle(SelectedReadSafeHandle handle) : ISelectedProcessReadHandle
    {
        public bool IsOpen => !handle.IsInvalid && !handle.IsClosed;
        public bool ClosureConfirmed => handle.ClosureConfirmed;
        public SelectedProcessOpenRequest? ReadIdentity()
        {
            if (!IsOpen) return null;
            uint pid = NativeMethods.GetProcessId(handle);
            if (pid == 0 || pid > int.MaxValue || !NativeMethods.GetProcessTimes(handle, out var created, out _, out _, out _)) return null;
            var normalized = NormalizeCreationFileTime(created.Low, created.High);
            return normalized is long ticks ? new((int)pid, ticks) : null;
        }
        public HeldProcessWait PollZero() => IsOpen ? DecodeWait(NativeMethods.WaitForSingleObject(handle, 0)) : HeldProcessWait.Unavailable;
        public void Dispose() => handle.Dispose();
    }
    // These are pure ABI/value decoders; all native calls remain dormant above.
    internal static long? NormalizeCreationFileTime(uint low, uint high)
    {
        ulong value = ((ulong)high << 32) | low;
        if (value == 0 || value > long.MaxValue) return null;
        try { return DateTime.FromFileTimeUtc((long)value).Ticks; } catch (ArgumentOutOfRangeException) { return null; }
    }
    internal static HeldProcessWait DecodeWait(uint result) => result switch { 0 => HeldProcessWait.Exited, 258 => HeldProcessWait.Alive, _ => HeldProcessWait.Unavailable };
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime { public uint Low, High; }
    private sealed class SelectedReadSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private int _closeStatus;
        public SelectedReadSafeHandle() : base(true) { }
        internal bool ClosureConfirmed => Volatile.Read(ref _closeStatus) == 1;
        protected override bool ReleaseHandle()
        {
            bool closed = NativeMethods.CloseHandle(handle);
            Volatile.Write(ref _closeStatus, closed ? 1 : -1); return closed;
        }
    }
    private static class NativeMethods
    {
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern SelectedReadSafeHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern uint GetProcessId(SelectedReadSafeHandle process);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetProcessTimes(SelectedReadSafeHandle process, out NativeFileTime created, out NativeFileTime exited, out NativeFileTime kernel, out NativeFileTime user);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern uint WaitForSingleObject(SelectedReadSafeHandle process, uint milliseconds);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
        [DllImport("user32.dll", ExactSpelling = true)] internal static extern nint GetForegroundWindow();
        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)] internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(nint handle);
    }
}
