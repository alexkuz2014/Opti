using Opti.Workflow.Game;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class PassiveSelectedProcessSessionTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(Now);
        internal Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Now += by.Ticks; return Task.CompletedTask; }
    }
    private sealed class Source : IPassiveSelectedProcessFixturePort
    {
        internal SelectedProcessLease? Held;
        internal int Opens, Reads, Closed;
        internal bool WrongCreation, WrongPoint, Unknown;
        internal SelectedProcessPointKind Kind = SelectedProcessPointKind.AliveForeground;
        internal Action? OnRead, OnRetire;
        public SelectedProcessLease? OpenSelected(SelectedProcessOpenRequest request, TimeProvider clock)
        {
            Opens++;
            return Held = new(WrongCreation ? request with { CreatedUtcTicks = request.CreatedUtcTicks + 1 } : request,
                clock, clock.GetTimestamp(), () => { Closed++; OnRetire?.Invoke(); });
        }
        public SelectedProcessPoint? ReadHeld(SelectedProcessLease lease)
        {
            Reads++; OnRead?.Invoke();
            if (Unknown || !ReferenceEquals(lease, Held)) return null;
            return new(lease, WrongPoint ? lease.Observed with { CreatedUtcTicks = lease.Observed.CreatedUtcTicks + 1 } : lease.Observed,
                lease.Clock, lease.Clock.GetTimestamp(), Kind);
        }
    }
    private sealed class Fixture
    {
        internal readonly Clock Clock = new(); internal readonly Source Source = new();
        internal readonly object Owner = new(), Epoch = new();
        internal readonly ProcInfo Row = new(987654, "unverified-name", 0, ProcPriority.Normal, true) { StartedAtUtcTicks = new DateTime(2030, 1, 1).Ticks };
        internal readonly MonitoringReadDomain Domain;
        internal bool Current = true;
        internal Fixture() => Domain = new(Clock);
        internal SelectedProcessClick? Click(bool consent = true, IReadOnlyList<ProcInfo>? rows = null, ProcInfo? selected = null, CancellationToken lifetime = default) =>
            SelectedProcessClick.TryCreate(Owner, Epoch, rows ?? [Row], selected ?? Row, consent, Clock, Domain, Source, lifetime);
        internal PassiveSelectedProcessSession? Start(SelectedProcessClick click, object? owner = null, ProcInfo? row = null) =>
            PassiveSelectedProcessSession.TryStart(owner ?? Owner, Epoch, click, row ?? Row, Clock, Domain, () => Current, Source);
        internal PassiveSelectedProcessSession Open(CancellationToken lifetime = default) => Assert.IsType<PassiveSelectedProcessSession>(Start(Assert.IsType<SelectedProcessClick>(Click(lifetime: lifetime))));
        internal Task<MonitoringResult> Run(MonitoringTimingRunClaim? claim) => new MonitoringRunner(Clock, Clock.Delay, readDomain: Domain, fixtureRunClaim: claim)
            .RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(Sample()), null, default);
    }
    private static MonitoringSample Sample()
    {
        var sample = MonitoringSample.Unknown();
        sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(20);
        sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(40);
        sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(60);
        return sample;
    }
    [Fact]
    public void ExplicitClickRequiresExactCurrentRowProviderAndOwnerAndCannotReplay()
    {
        var f = new Fixture();
        Assert.Null(f.Click(false)); Assert.Null(f.Click(selected: f.Row with { }));
        Assert.Null(f.Click(rows: [f.Row, f.Row with { }]));
        Assert.Null(f.Click(rows: [f.Row with { StartedAtUtcTicks = null }], selected: f.Row));
        var click = Assert.IsType<SelectedProcessClick>(f.Click());
        Assert.Null(f.Start(click, owner: new object())); Assert.Null(f.Start(click, row: f.Row with { }));
        Assert.Equal(0, f.Source.Opens);
        Assert.Null(PassiveSelectedProcessSession.TryStart(f.Owner, f.Epoch, click, f.Row, f.Clock, new MonitoringReadDomain(f.Clock), () => true, f.Source));
        using var session = Assert.IsType<PassiveSelectedProcessSession>(f.Start(click));
        Assert.Null(f.Start(click)); Assert.Equal(1, f.Source.Opens);
        Assert.True(session.Observe(f.Owner, f.Epoch)); Assert.Equal(1, f.Source.Reads);
    }
    [Fact]
    public void StaleClickAndCreationMismatchDoNotAdmitLifetime()
    {
        var f = new Fixture(); var click = Assert.IsType<SelectedProcessClick>(f.Click());
        f.Clock.Now = TimeSpan.FromSeconds(11).Ticks; Assert.Null(f.Start(click)); Assert.Equal(0, f.Source.Opens);
        var g = new Fixture(); g.Source.WrongCreation = true;
        Assert.Null(g.Start(Assert.IsType<SelectedProcessClick>(g.Click())));
        Assert.Equal(1, g.Source.Opens); Assert.Equal(1, g.Source.Closed); Assert.Equal(0, g.Source.Reads);
    }
    [Fact]
    public async Task LifetimeOnlyRetainsExactSystemWindowAndOneUseExitWithoutGameOrImageClaim()
    {
        var f = new Fixture(); using var s = f.Open();
        f.Source.Kind = SelectedProcessPointKind.AliveForegroundUnknown;
        var ticket = Assert.IsType<PassiveSelectedProcessSession.Ticket>(s.BeginWindow(f.Owner, f.Epoch));
        var claim = Assert.IsType<MonitoringTimingRunClaim>(s.ClaimRun(f.Owner, f.Epoch, ticket));
        var result = await f.Run(claim);
        f.Source.Kind = SelectedProcessPointKind.AliveNotForeground;
        Assert.True(s.AcceptWindow(f.Owner, f.Epoch, ticket, result));
        Assert.False(s.AcceptWindow(f.Owner, f.Epoch, ticket, result));
        f.Source.Kind = SelectedProcessPointKind.Exited; Assert.False(s.Observe(f.Owner, f.Epoch));
        Assert.Null(s.TakeExit(new object(), f.Epoch));
        var exit = Assert.IsType<PassiveSelectedProcessExit>(s.TakeExit(f.Owner, f.Epoch));
        Assert.Single(exit.CompletedSystemWindows); Assert.Equal(60, exit.CompletedSystemWindows[0].AttemptedSlots);
        Assert.Equal(1, exit.UnknownForegroundPoints); Assert.Equal(1, exit.NonForegroundPoints); Assert.Equal(0, exit.ForegroundPoints);
        Assert.False(exit.ExecutableIdentityVerified); Assert.False(exit.GameClassified); Assert.False(exit.CanAuthorizeAction);
        Assert.False(exit.HasTargetFrameEvidence); Assert.False(exit.HasPerProcessMetricEvidence);
        Assert.Equal(1, f.Source.Opens); Assert.Equal(1, f.Source.Closed); Assert.Null(s.TakeExit(f.Owner, f.Epoch));
        Assert.Null(s.BeginWindow(f.Owner, f.Epoch));
    }
    [Fact]
    public async Task CompetingUnclaimedResultCannotSubstituteAndExitWithoutHistoryIsExplicit()
    {
        var f = new Fixture(); using var s = f.Open();
        var ticket = Assert.IsType<PassiveSelectedProcessSession.Ticket>(s.BeginWindow(f.Owner, f.Epoch));
        var claim = Assert.IsType<MonitoringTimingRunClaim>(s.ClaimRun(f.Owner, f.Epoch, ticket));
        var exact = await f.Run(claim); f.Clock.Now = 0;
        var alternate = await f.Run(claim); Assert.False(s.AcceptWindow(f.Owner, f.Epoch, ticket, alternate));
        Assert.False(s.AcceptWindow(f.Owner, f.Epoch, ticket, exact));
        f.Source.Kind = SelectedProcessPointKind.Exited; Assert.False(s.Observe(f.Owner, f.Epoch));
        Assert.Empty(Assert.IsType<PassiveSelectedProcessExit>(s.TakeExit(f.Owner, f.Epoch)).CompletedSystemWindows);
    }
    [Fact]
    public void LifetimeDriftConsentLossAndReentrantCloseNeverRoute()
    {
        var f = new Fixture(); using var s = f.Open(); f.Source.WrongPoint = true;
        Assert.False(s.Observe(f.Owner, f.Epoch)); Assert.Equal(PassiveSelectedProcessState.Unavailable, s.State);
        Assert.Null(s.TakeExit(f.Owner, f.Epoch)); Assert.Equal(1, f.Source.Closed);
        var g = new Fixture(); using var t = g.Open(); g.Source.Kind = SelectedProcessPointKind.Exited;
        g.Source.OnRead = () => g.Current = false;
        Assert.False(t.Observe(g.Owner, g.Epoch)); Assert.Null(t.TakeExit(g.Owner, g.Epoch)); Assert.Equal(1, g.Source.Closed);
        var h = new Fixture(); using var u = h.Open(); h.Source.Kind = SelectedProcessPointKind.Exited;
        h.Source.OnRetire = () => u.Close(h.Owner, h.Epoch);
        Assert.False(u.Observe(h.Owner, h.Epoch)); Assert.Null(u.TakeExit(h.Owner, h.Epoch)); Assert.Equal(1, h.Source.Closed);
    }
    [Fact]
    public void OwnerCancellationBeforeClaimRetiresAndPreventsNewRun()
    {
        using var cancel = new CancellationTokenSource(); var f = new Fixture(); using var s = f.Open(cancel.Token);
        var ticket = Assert.IsType<PassiveSelectedProcessSession.Ticket>(s.BeginWindow(f.Owner, f.Epoch));
        cancel.Cancel(); Assert.Null(s.ClaimRun(f.Owner, f.Epoch, ticket));
        Assert.Equal(PassiveSelectedProcessState.Unavailable, s.State); Assert.Equal(1, f.Source.Closed);
        Assert.Null(s.TakeExit(f.Owner, f.Epoch));
    }
}
