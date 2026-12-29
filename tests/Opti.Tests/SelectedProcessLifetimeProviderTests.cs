using System.Reflection;
using System.Runtime.InteropServices;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class SelectedProcessLifetimeProviderTests
{
    private static readonly SelectedProcessOpenRequest Request = new(987654, new DateTime(2030, 1, 1).Ticks);
    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }
    private sealed class Handle : ISelectedProcessReadHandle
    {
        internal SelectedProcessOpenRequest? Identity = Request;
        internal HeldProcessWait Wait = HeldProcessWait.Alive;
        internal int IdReads, Waits, Closes;
        internal bool CloseSucceeds = true;
        internal Action? OnIdentity, OnWait;
        public bool IsOpen => Closes == 0;
        public bool ClosureConfirmed => Closes == 1 && CloseSucceeds;
        public SelectedProcessOpenRequest? ReadIdentity() { IdReads++; OnIdentity?.Invoke(); return Identity; }
        public HeldProcessWait PollZero() { Waits++; OnWait?.Invoke(); return Wait; }
        public void Dispose() => Closes++;
    }
    private sealed class Api : ISelectedProcessReadApi
    {
        internal Handle Held = new();
        internal int Opens, SessionReads, ForegroundReads;
        internal int OpenPid;
        internal uint OpenAccess;
        internal bool Inherit;
        internal uint? OwnSession = 2, TargetSession = 2;
        internal SelectedForegroundWindow? Foreground = new((nint)1, 2, (uint)Request.Pid);
        internal Func<SelectedForegroundWindow?>? OnForeground;
        public ISelectedProcessReadHandle? OpenOnce(int pid, uint access, bool inherit)
        { Opens++; OpenPid = pid; OpenAccess = access; Inherit = inherit; return Held; }
        public uint? ReadSessionId(int pid) { SessionReads++; return pid == Environment.ProcessId ? OwnSession : TargetSession; }
        public SelectedForegroundWindow? ReadForegroundWindow() { ForegroundReads++; return OnForeground is { } callback ? callback() : Foreground; }
    }
    private static SelectedProcessLease Open(SelectedProcessLifetimeProvider core, Clock clock) =>
        Assert.IsType<SelectedProcessLease>(core.OpenSelected(Request, clock));
    [Fact]
    public void ExactMinimalNonInheritableOpenOnceAndHeldForegroundPointThenExit()
    {
        var api = new Api(); var clock = new Clock(); var core = new SelectedProcessLifetimeProvider(api);
        using var lease = Open(core, clock);
        Assert.Equal(1, api.Opens); Assert.Equal(Request.Pid, api.OpenPid);
        Assert.Equal(0x00101000u, api.OpenAccess); Assert.False(api.Inherit);
        Assert.Equal(2, api.SessionReads); Assert.Null(core.OpenSelected(Request, clock));
        clock.Now = 100;
        var point = Assert.IsType<SelectedProcessPoint>(core.ReadHeld(lease));
        Assert.Same(lease, point.Lease); Assert.Equal(SelectedProcessPointKind.AliveForeground, point.Kind); Assert.Equal(100, point.ObservedAt);
        api.Foreground = new((nint)3, 5, 333); clock.Now = 200;
        Assert.Equal(SelectedProcessPointKind.AliveNotForeground, core.ReadHeld(lease)!.Kind);
        api.Foreground = null; clock.Now = 300;
        Assert.Equal(SelectedProcessPointKind.AliveForegroundUnknown, core.ReadHeld(lease)!.Kind);
        api.Held.Wait = HeldProcessWait.Exited; clock.Now = 400;
        int foregroundReads = api.ForegroundReads;
        var exit = Assert.IsType<SelectedProcessPoint>(core.ReadHeld(lease));
        Assert.Equal(SelectedProcessPointKind.Exited, exit.Kind); Assert.Equal(400, exit.ObservedAt);
        Assert.Equal(foregroundReads, api.ForegroundReads); Assert.Equal(2, api.SessionReads); Assert.Equal(1, api.Opens);
        lease.Dispose(); Assert.True(lease.ClosureConfirmed); Assert.Equal(1, api.Held.Closes); Assert.Null(core.ReadHeld(lease));
    }
    [Fact]
    public void CreationSessionAndInitialWaitFailuresRetireAndNeverReopen()
    {
        foreach (int kind in Enumerable.Range(0, 4))
        {
            var api = new Api(); var clock = new Clock(); var core = new SelectedProcessLifetimeProvider(api);
            if (kind == 0) api.Held.Identity = Request with { CreatedUtcTicks = Request.CreatedUtcTicks + 1 };
            if (kind == 1) api.TargetSession = 3;
            if (kind == 2) api.Held.Wait = HeldProcessWait.Exited;
            if (kind == 3) api.Held.Wait = HeldProcessWait.Unavailable;
            Assert.Null(core.OpenSelected(Request, clock)); Assert.Equal(1, api.Held.Closes);
            Assert.Null(core.OpenSelected(Request, clock)); Assert.Equal(1, api.Opens); Assert.Equal(0, api.ForegroundReads);
        }
    }
    [Fact]
    public void ChangedOrMissingWindowUnknownButExitDuringForegroundReadWins()
    {
        var api = new Api(); var clock = new Clock(); var core = new SelectedProcessLifetimeProvider(api); using var lease = Open(core, clock);
        int samples = 0;
        api.OnForeground = () => ++samples == 1 ? new((nint)1, 2, (uint)Request.Pid) : new((nint)2, 9, 123);
        Assert.Equal(SelectedProcessPointKind.AliveForegroundUnknown, core.ReadHeld(lease)!.Kind);
        api.OnForeground = () => { api.Held.Wait = HeldProcessWait.Exited; clock.Now = 100; return api.Foreground; };
        Assert.Equal(SelectedProcessPointKind.Exited, core.ReadHeld(lease)!.Kind);
    }
    [Fact]
    public void ForeignLeaseIdentityWaitOrClockFailureDoesNotReviveHeldObject()
    {
        foreach (int kind in Enumerable.Range(0, 3))
        {
            var api = new Api(); var clock = new Clock(); var core = new SelectedProcessLifetimeProvider(api); using var lease = Open(core, clock);
            using var foreign = new SelectedProcessLease(Request, clock, 0, () => { });
            Assert.Null(core.ReadHeld(foreign)); Assert.True(lease.IsHeld);
            if (kind == 0) api.Held.Identity = null;
            if (kind == 1) api.Held.Wait = HeldProcessWait.Unavailable;
            if (kind == 2) clock.Now = -1;
            Assert.Null(core.ReadHeld(lease)); Assert.False(lease.IsHeld); Assert.Equal(1, api.Held.Closes);
            Assert.Null(core.ReadHeld(lease)); Assert.Null(core.OpenSelected(Request, clock)); Assert.Equal(1, api.Opens);
        }
    }
    [Fact]
    public void ActualPointTimestampNotMetadataTailAndLateReadFailsClosed()
    {
        var api = new Api(); var clock = new Clock(); var core = new SelectedProcessLifetimeProvider(api); using var lease = Open(core, clock);
        api.OnForeground = () => { clock.Now += 10; return api.Foreground; };
        api.Held.OnIdentity = () => clock.Now += 5;
        var point = Assert.IsType<SelectedProcessPoint>(core.ReadHeld(lease));
        Assert.InRange(point.ObservedAt, 20, 40); Assert.True(clock.Now > point.ObservedAt);
        api.Held.OnIdentity = () => clock.Now += 1001;
        Assert.Null(core.ReadHeld(lease)); Assert.False(lease.IsHeld); Assert.Equal(1, api.Held.Closes);
    }
    [Fact]
    public void CloseFailureNotReportedConfirmedAndNativeFactoryRemainsHardOff()
    {
        var api = new Api(); var clock = new Clock(); var core = new SelectedProcessLifetimeProvider(api); using var lease = Open(core, clock);
        api.Held.CloseSucceeds = false; lease.Dispose();
        Assert.False(lease.ClosureConfirmed); Assert.Equal(1, api.Held.Closes);
        Assert.Null(WindowsSelectedProcessProviderFactory.TryCreate());
        var methods = typeof(WindowsSelectedProcessProviderFactory).GetNestedTypes(BindingFlags.NonPublic)
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            .Where(m => m.GetCustomAttribute<DllImportAttribute>() is not null).Select(m => m.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "CloseHandle", "GetForegroundWindow", "GetProcessId", "GetProcessTimes", "GetWindowThreadProcessId", "OpenProcess", "ProcessIdToSessionId", "WaitForSingleObject" }.OrderBy(n => n), methods);
        long file = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
        Assert.Equal(Request.CreatedUtcTicks, WindowsSelectedProcessProviderFactory.NormalizeCreationFileTime((uint)file, (uint)((ulong)file >> 32)));
        Assert.Null(WindowsSelectedProcessProviderFactory.NormalizeCreationFileTime(0, 0));
        Assert.Null(WindowsSelectedProcessProviderFactory.NormalizeCreationFileTime(uint.MaxValue, uint.MaxValue));
        Assert.Equal(HeldProcessWait.Exited, WindowsSelectedProcessProviderFactory.DecodeWait(0));
        Assert.Equal(HeldProcessWait.Alive, WindowsSelectedProcessProviderFactory.DecodeWait(258));
        Assert.Equal(HeldProcessWait.Unavailable, WindowsSelectedProcessProviderFactory.DecodeWait(uint.MaxValue));
    }
}
