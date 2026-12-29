using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class HeldForegroundSessionTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now, Frequency = 1000;
        internal bool ThrowTick, ThrowFrequency;
        public override long TimestampFrequency => ThrowFrequency ? throw new InvalidOperationException("synthetic clock") : Frequency;
        public override long GetTimestamp() => ThrowTick ? throw new InvalidOperationException("synthetic tick") : Now;
    }
    private sealed class Source : IHeldForegroundFixturePort
    {
        internal HeldGameLifetime? Held;
        internal int Acquires, Reads, Retired;
        internal Func<HeldGameSelection, HeldForegroundClock, HeldGameLifetime?>? AcquireOverride;
        internal HeldForegroundReceipt? Next;
        internal Action? OnRead;
        public HeldGameLifetime? AcquireExplicit(HeldGameSelection selection, HeldForegroundClock clock)
        {
            Acquires++;
            return Held = AcquireOverride is { } custom ? custom(selection, clock) : new(selection.Executable, clock, 7, clock.Clock.GetTimestamp(), () => Retired++);
        }
        public HeldForegroundReceipt? ReadHeld(HeldGameLifetime lifetime)
        { Assert.Same(Held, lifetime); Reads++; OnRead?.Invoke(); return Next; }
    }
    private sealed class Fixture
    {
        internal readonly Clock Clock = new();
        internal readonly object Owner = new(), Epoch = new();
        internal readonly Source Source = new();
        internal readonly SelectedExecutableIdentity Executable = new();
        internal HeldForegroundClock Domain;
        internal HeldGameSelection Selection;
        internal Fixture() { Domain = new(Clock); Selection = new(Owner, Epoch, Executable, true); }
        internal HeldForegroundSession Start() => Assert.IsType<HeldForegroundSession>(HeldForegroundSession.TryStart(Owner, Epoch, Selection, Domain, Source));
        internal void Send(long start, long end, HeldForegroundKind kind)
        { Clock.Now = end; Source.Next = new(Source.Held!, Domain, 7, start, end, kind); }
        internal HeldForegroundSummary Summary(HeldForegroundSession session) => Assert.IsType<HeldForegroundSummary>(session.Snapshot(Owner, Epoch, session.Scope));
    }

    [Fact]
    public void ExplicitSelectionAndExactExecutableRequiredNoAutomaticAcquisition()
    {
        var f = new Fixture();
        Assert.Null(HeldForegroundSession.TryStart(f.Owner, f.Epoch, new(f.Owner, f.Epoch, f.Executable, false), f.Domain, f.Source));
        Assert.Null(HeldForegroundSession.TryStart(f.Owner, new object(), f.Selection, f.Domain, f.Source));
        Assert.Equal(0, f.Source.Acquires);
        f.Source.AcquireOverride = (_, clock) => new(new SelectedExecutableIdentity(), clock, 7, 0, () => f.Source.Retired++);
        Assert.Null(HeldForegroundSession.TryStart(f.Owner, f.Epoch, f.Selection, f.Domain, f.Source));
        Assert.Equal(1, f.Source.Acquires); Assert.Equal(1, f.Source.Retired);
        Assert.Null(HeldForegroundSession.TryStart(f.Owner, f.Epoch, f.Selection, f.Domain, f.Source));
        Assert.Equal(1, f.Source.Acquires); // failed explicit authorization cannot be replayed
    }
    [Fact]
    public void ExactExitRoutesOnceAndNeverReacquiresAfterForegroundChangesOrGap()
    {
        var f = new Fixture(); using var s = f.Start();
        f.Send(0, 100, HeldForegroundKind.CoveredForeground); Assert.True(s.Observe(f.Owner, f.Epoch));
        f.Send(100, 150, HeldForegroundKind.CoveredBackground); Assert.True(s.Observe(f.Owner, f.Epoch));
        f.Send(200, 300, HeldForegroundKind.CoveredForeground); Assert.True(s.Observe(f.Owner, f.Epoch));
        f.Send(350, 350, HeldForegroundKind.BackgroundPoint); Assert.True(s.Observe(f.Owner, f.Epoch));
        f.Send(370, 370, HeldForegroundKind.ForegroundPoint); Assert.True(s.Observe(f.Owner, f.Epoch));
        Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope));
        f.Send(400, 400, HeldForegroundKind.ExitConfirmed); Assert.True(s.Observe(f.Owner, f.Epoch));
        Assert.Equal(1, f.Source.Retired); Assert.Equal(1, f.Source.Acquires);
        Assert.Null(s.TakeExitSummary(new object(), f.Epoch, s.Scope));
        Assert.Null(s.TakeExitSummary(f.Owner, new object(), s.Scope));
        Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, new HeldForegroundLocalScope()));
        var report = Assert.IsType<HeldForegroundSummary>(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope));
        Assert.Equal(HeldForegroundSessionState.Exited, report.State);
        Assert.Equal(200, report.CoveredForegroundTicks); Assert.Equal(50, report.CoveredBackgroundTicks);
        Assert.Equal(150, report.UnknownTicks); Assert.Equal(1, report.CoveredTransitions);
        Assert.Equal(1, report.ForegroundPoints); Assert.Equal(1, report.BackgroundPoints);
        Assert.False(report.HasTargetFrameEvidence); Assert.False(report.CanAuthorizeAction);
        Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope)); Assert.False(s.Observe(f.Owner, f.Epoch));
        Assert.Equal(6, f.Source.Reads); Assert.Equal(1, f.Source.Retired);
    }
    [Fact]
    public void WrongLifetimeSameCreationTokenClockOrRegressedTimelineNeverRoutes()
    {
        foreach (int kind in Enumerable.Range(0, 4))
        {
            var f = new Fixture(); using var s = f.Start();
            f.Send(0, 100, HeldForegroundKind.CoveredForeground); Assert.True(s.Observe(f.Owner, f.Epoch));
            f.Send(110, 110, HeldForegroundKind.ExitConfirmed);
            f.Source.Next = kind switch
            {
                0 => f.Source.Next! with { Lifetime = new HeldGameLifetime(f.Executable, f.Domain, 7, 0, () => {}) },
                1 => f.Source.Next! with { Clock = new HeldForegroundClock(f.Clock) },
                2 => f.Source.Next! with { CreationToken = 8 },
                _ => f.Source.Next! with { StartTick = 99, EndTick = 99 }
            };
            Assert.False(s.Observe(f.Owner, f.Epoch)); Assert.Equal(HeldForegroundSessionState.InvalidEvidence, s.State);
            Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope)); Assert.Equal(1, f.Source.Retired);
        }
    }
    [Fact]
    public void NullAndLateReadAreUnknownAndCannotBackfillOrRouteLostHandle()
    {
        var f = new Fixture(); using var s = f.Start();
        f.Clock.Now = 100; Assert.True(s.Observe(f.Owner, f.Epoch));
        f.Send(100, 100, HeldForegroundKind.ExitConfirmed); f.Source.OnRead = () => f.Clock.Now += 1001;
        Assert.True(s.Observe(f.Owner, f.Epoch)); Assert.Equal(HeldForegroundSessionState.Observing, s.State);
        Assert.Equal(1101, f.Summary(s).UnknownTicks); Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope));
        f.Source.OnRead = null; f.Send(1200, 1200, HeldForegroundKind.HandleLost);
        Assert.True(s.Observe(f.Owner, f.Epoch)); Assert.Equal(HeldForegroundSessionState.HandleLost, s.State);
        Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope)); Assert.Equal(1, f.Source.Retired);
    }
    [Fact]
    public void StaleExitPointAndUnconfirmedRetirementNeverRoute()
    {
        var f = new Fixture(); using var s = f.Start();
        f.Send(10, 10, HeldForegroundKind.ExitConfirmed); f.Clock.Now = 20;
        Assert.False(s.Observe(f.Owner, f.Epoch)); Assert.Equal(HeldForegroundSessionState.InvalidEvidence, s.State);
        Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope));
        var g = new Fixture(); g.Source.AcquireOverride = (selection, clock) =>
            new(selection.Executable, clock, 7, 0, () => throw new InvalidOperationException("synthetic close failure"));
        using var t = g.Start(); g.Send(100, 100, HeldForegroundKind.ExitConfirmed);
        Assert.True(t.Observe(g.Owner, g.Epoch)); Assert.Equal(HeldForegroundSessionState.Exited, t.State);
        Assert.Null(t.TakeExitSummary(g.Owner, g.Epoch, t.Scope));
    }

    [Fact]
    public void ActualReadHighWaterRejectsRegressionEvenPastEvidenceEndAndAcquisitionStart()
    {
        var f = new Fixture(); using var s = f.Start();
        f.Send(0, 50, HeldForegroundKind.CoveredForeground); f.Source.OnRead = () => f.Clock.Now = 150;
        Assert.True(s.Observe(f.Owner, f.Epoch));
        f.Source.OnRead = null; f.Clock.Now = 100;
        Assert.False(s.Observe(f.Owner, f.Epoch)); Assert.Equal(HeldForegroundSessionState.InvalidEvidence, s.State);
        Assert.Equal(1, f.Source.Reads); Assert.Equal(1, f.Source.Retired);
        var g = new Fixture(); g.Source.AcquireOverride = (selection, clock) =>
        { g.Clock.Now = 20; return new(selection.Executable, clock, 7, 0, () => g.Source.Retired++); };
        using var t = g.Start(); g.Clock.Now = 10;
        Assert.False(t.Observe(g.Owner, g.Epoch)); Assert.Equal(0, g.Source.Reads); Assert.Equal(1, g.Source.Retired);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AcquisitionAndObservationClockFaultsRetireFreshHeldObjectExactlyOnce(int kind)
    {
        void Fault(Clock c)
        {
            if (kind == 0) c.ThrowTick = true;
            else if (kind == 1) c.ThrowFrequency = true;
            else c.Frequency++;
        }
        var f = new Fixture(); f.Source.AcquireOverride = (selection, clock) =>
        { Fault(f.Clock); return new(selection.Executable, clock, 7, 0, () => f.Source.Retired++); };
        Assert.Null(HeldForegroundSession.TryStart(f.Owner, f.Epoch, f.Selection, f.Domain, f.Source));
        Assert.Equal(1, f.Source.Retired);
        var g = new Fixture(); using var t = g.Start(); Fault(g.Clock);
        Assert.False(t.Observe(g.Owner, g.Epoch)); Assert.Equal(1, g.Source.Retired); Assert.Equal(0, g.Source.Reads);
        var h = new Fixture(); using var u = h.Start(); h.Source.OnRead = () => Fault(h.Clock);
        Assert.False(u.Observe(h.Owner, h.Epoch)); Assert.Equal(HeldForegroundSessionState.InvalidEvidence, u.State);
        Assert.Equal(1, h.Source.Reads); Assert.Equal(1, h.Source.Retired);
    }

    [Fact]
    public void ReusedLifetimeRefusalDoesNotRetireOriginalOwnersClaim()
    {
        var f = new Fixture(); using var s = f.Start(); var exactHeld = f.Source.Held!;
        var otherOwner = new object(); var otherEpoch = new object();
        f.Source.AcquireOverride = (_, _) => exactHeld;
        Assert.Null(HeldForegroundSession.TryStart(otherOwner, otherEpoch, new(otherOwner, otherEpoch, f.Executable, true), f.Domain, f.Source));
        Assert.Equal(2, f.Source.Acquires); Assert.Equal(0, f.Source.Retired); Assert.True(exactHeld.IsHeld);
        f.Send(100, 100, HeldForegroundKind.ExitConfirmed); Assert.True(s.Observe(f.Owner, f.Epoch));
        Assert.Equal(1, f.Source.Retired); Assert.NotNull(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope));
    }

    [Fact]
    public void ReentrantCloseDuringReadCannotResurrectOrProduceExit()
    {
        var f = new Fixture(); using var s = f.Start(); bool? nested = null, closed = null;
        f.Send(100, 100, HeldForegroundKind.ExitConfirmed);
        f.Source.OnRead = () => { nested = s.Observe(f.Owner, f.Epoch); closed = s.Close(f.Owner, f.Epoch); };
        Assert.False(s.Observe(f.Owner, f.Epoch)); Assert.False(nested); Assert.True(closed);
        Assert.Equal(1, f.Source.Reads); Assert.Equal(1, f.Source.Retired); Assert.Equal(HeldForegroundSessionState.Closed, s.State);
        Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope));
    }

    [Fact]
    public async Task ConcurrentOwnersCallsSerializeReadsAndConsumeExitExactlyOnce()
    {
        var f = new Fixture(); using var s = f.Start();
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        int active = 0, overlapped = 0;
        f.Send(100, 100, HeldForegroundKind.ForegroundPoint);
        f.Source.OnRead = () =>
        {
            if (Interlocked.Increment(ref active) != 1) Interlocked.Increment(ref overlapped);
            entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); Interlocked.Decrement(ref active);
        };
        var first = Task.Run(() => s.Observe(f.Owner, f.Epoch));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var second = Task.Run(() => s.Observe(f.Owner, f.Epoch));
            release.Set(); Assert.True(await first); Assert.True(await second);
        }
        finally { release.Set(); }
        Assert.Equal(0, overlapped); Assert.Equal(2, f.Source.Reads);
        f.Source.OnRead = null; f.Send(200, 200, HeldForegroundKind.ExitConfirmed); Assert.True(s.Observe(f.Owner, f.Epoch));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => s.TakeExitSummary(f.Owner, f.Epoch, s.Scope))));
        Assert.Single(results.Where(r => r is not null)); Assert.Equal(1, f.Source.Retired);
    }

    [Fact]
    public void OwnerEpochMismatchCloseAndRetiredHandleNeverPollOrRoute()
    {
        var f = new Fixture(); using var s = f.Start();
        Assert.False(s.Observe(new object(), f.Epoch)); Assert.False(s.Close(f.Owner, new object())); Assert.Equal(0, f.Source.Reads);
        f.Source.Held!.Dispose(); Assert.False(s.Observe(f.Owner, f.Epoch)); Assert.Equal(0, f.Source.Reads);
        Assert.Equal(HeldForegroundSessionState.HandleLost, s.State); Assert.Null(s.TakeExitSummary(f.Owner, f.Epoch, s.Scope));
        Assert.Equal(1, f.Source.Retired);
        var g = new Fixture(); using var t = g.Start(); Assert.True(t.Close(g.Owner, g.Epoch));
        Assert.Equal(HeldForegroundSessionState.Closed, t.State); Assert.False(t.Observe(g.Owner, g.Epoch));
        Assert.Null(t.TakeExitSummary(g.Owner, g.Epoch, t.Scope)); Assert.Equal(1, g.Source.Retired);
    }
}
