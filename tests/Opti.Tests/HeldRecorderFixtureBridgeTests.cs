using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class HeldRecorderFixtureBridgeTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(Now);
        internal Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Now += by.Ticks; return Task.CompletedTask; }
    }
    private sealed class Source : IHeldForegroundFixturePort
    {
        internal HeldGameLifetime? Held;
        internal HeldForegroundKind Kind = HeldForegroundKind.ForegroundPoint;
        internal bool Unknown, PointBeforeCallback;
        internal int Acquires, Reads, Retired;
        internal Action? OnRead;
        public HeldGameLifetime? AcquireExplicit(HeldGameSelection selection, HeldForegroundClock clock)
        {
            Acquires++;
            return Held = new(selection.Executable, clock, 7, clock.Clock.GetTimestamp(), () => Retired++);
        }
        public HeldForegroundReceipt? ReadHeld(HeldGameLifetime lifetime)
        {
            Reads++; long before = lifetime.Clock.Clock.GetTimestamp(); OnRead?.Invoke();
            if (Unknown || !ReferenceEquals(lifetime, Held)) return null;
            long at = PointBeforeCallback ? before : lifetime.Clock.Clock.GetTimestamp();
            return new(lifetime, lifetime.Clock, lifetime.CreationToken, at, at, Kind);
        }
    }
    private sealed class Fixture
    {
        internal readonly Clock Clock = new();
        internal readonly object Owner = new(), Epoch = new();
        internal readonly Source Source = new();
        internal readonly SelectedExecutableIdentity Executable = new();
        internal HeldForegroundClock Domain;
        internal MonitoringReadDomain ReadDomain;
        internal HeldGameSelection Selection;
        internal Fixture() { Domain = new(Clock); ReadDomain = new(Clock); Selection = new(Owner, Epoch, Executable, true); }
        internal HeldRecorderFixtureBridge Start() => Assert.IsType<HeldRecorderFixtureBridge>(HeldRecorderFixtureBridge.TryStart(Owner, Epoch, Selection, Domain, ReadDomain, Source));
        internal Task<MonitoringResult> Run(MonitoringReadDomain? domain = null, MonitoringTimingRunClaim? claim = null) => new MonitoringRunner(Clock, Clock.Delay, readDomain: domain ?? ReadDomain, fixtureRunClaim: claim)
            .RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(Sample()), null, default);
        internal MonitoringTimingRunClaim Claim(HeldRecorderFixtureBridge bridge, HeldRecorderFixtureBridge.Ticket ticket) =>
            Assert.IsType<MonitoringTimingRunClaim>(bridge.ClaimRun(Owner, Epoch, ticket));
        internal HeldRecorderExitSummary Exit(HeldRecorderFixtureBridge bridge)
        {
            Source.Kind = HeldForegroundKind.ExitConfirmed; Assert.False(bridge.Observe(Owner, Epoch));
            return Assert.IsType<HeldRecorderExitSummary>(bridge.TakeExitSummary(Owner, Epoch));
        }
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
    public async Task ExactOwnerClockTicketAndWindowRetainedThenOneUseExitNoPendingFallback()
    {
        var f = new Fixture(); using var bridge = f.Start();
        Assert.Null(bridge.BeginWindow(new object(), f.Epoch));
        var ticket = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        Assert.Null(bridge.BeginWindow(f.Owner, f.Epoch));
        Assert.Null(bridge.ClaimRun(f.Owner, new object(), ticket));
        var claim = f.Claim(bridge, ticket); Assert.Null(bridge.ClaimRun(f.Owner, f.Epoch, ticket));
        var result = await f.Run(claim: claim);
        Assert.False(bridge.AcceptWindow(f.Owner, new object(), ticket, result));
        Assert.True(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, result));
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, result));
        var stale = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        var duringExit = await f.Run(claim: f.Claim(bridge, stale)); f.Source.Kind = HeldForegroundKind.ExitConfirmed;
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, stale, duringExit)); // not accepted at exit
        Assert.Null(bridge.TakeExitSummary(new object(), f.Epoch));
        var report = Assert.IsType<HeldRecorderExitSummary>(bridge.TakeExitSummary(f.Owner, f.Epoch));
        Assert.Equal(HeldRecorderExitHistory.ExactLocalSystemHistory, report.HistoryState);
        var history = Assert.IsType<FlightRecorderSummary>(report.SystemHistory);
        Assert.True(history.ExactHeldGameScopeMatched); Assert.Single(history.Windows); Assert.Equal(60, history.AttemptedSlots);
        Assert.Equal(FlightRecorderCoverage.Complete, history.Windows[0].Coverage);
        Assert.False(report.HasTargetFrameEvidence); Assert.False(report.HasPerProcessMetricEvidence); Assert.False(report.CanAuthorizeAction);
        Assert.Equal(1, f.Source.Retired); Assert.Null(bridge.TakeExitSummary(f.Owner, f.Epoch));
        Assert.Null(bridge.BeginWindow(f.Owner, f.Epoch)); Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, stale, duringExit));
    }
    [Fact]
    public async Task ForeignSameFrequencyClockOwnerAndCopiedResultDoNotBecomeHistory()
    {
        var f = new Fixture(); using var bridge = f.Start();
        var ticket = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        var foreign = await f.Run(new MonitoringReadDomain(f.Clock), f.Claim(bridge, ticket));
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, foreign));
        var next = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        var exact = await f.Run(claim: f.Claim(bridge, next));
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, next, exact with { }));
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, next, exact));
        var report = f.Exit(bridge); Assert.Equal(HeldRecorderExitHistory.NoCompletedWindows, report.HistoryState); Assert.Null(report.SystemHistory);
    }
    [Fact]
    public void ForeignClockDomainAndReusedOwnerDomainRefusedBeforeAcquisition()
    {
        var f = new Fixture();
        Assert.Null(HeldRecorderFixtureBridge.TryStart(f.Owner, f.Epoch, f.Selection, f.Domain, new MonitoringReadDomain(new Clock()), f.Source));
        Assert.Equal(0, f.Source.Acquires);
        using var bridge = f.Start();
        var other = new HeldGameSelection(f.Owner, f.Epoch, f.Executable, true);
        Assert.Null(HeldRecorderFixtureBridge.TryStart(f.Owner, f.Epoch, other, f.Domain, f.ReadDomain, f.Source));
        Assert.Equal(1, f.Source.Acquires);
        var report = f.Exit(bridge); Assert.Equal(HeldRecorderExitHistory.NoCompletedWindows, report.HistoryState); Assert.Null(report.SystemHistory);
    }
    [Fact]
    public async Task ForeignScopeTicketAndUnknownReadCannotEstablishCompletedWindow()
    {
        var f = new Fixture(); var g = new Fixture(); using var bridge = f.Start(); using var other = g.Start();
        var foreign = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(other.BeginWindow(g.Owner, g.Epoch));
        f.Source.Unknown = true; Assert.Null(bridge.BeginWindow(f.Owner, f.Epoch));
        f.Source.Unknown = false;
        var ticket = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        var result = await f.Run(claim: f.Claim(bridge, ticket)); Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, foreign, result));
        f.Source.Unknown = true; Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, result));
        f.Source.Unknown = false; var report = f.Exit(bridge);
        Assert.Empty(report.SystemHistory?.Windows ?? []); Assert.Equal(HeldRecorderExitHistory.NoCompletedWindows, report.HistoryState);
    }
    [Fact]
    public async Task SameDomainSameTimeAlternateRunCannotReuseClaimOrSubstituteResult()
    {
        var f = new Fixture(); using var bridge = f.Start();
        var ticket = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        var claim = f.Claim(bridge, ticket);
        var exact = await f.Run(claim: claim);
        // Two separate fixture runners can report identical timing/domain. Only the first
        // runner entered under this exact one-use claim; the alternate result is unclaimed.
        f.Clock.Now = 0;
        var alternate = await f.Run(claim: claim);
        var firstLedger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(exact));
        var secondLedger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(alternate));
        Assert.Equal(firstLedger.StartTick, secondLedger.StartTick); Assert.Equal(firstLedger.EndTick, secondLedger.EndTick);
        Assert.True(secondLedger.MatchesClockOwner(f.ReadDomain)); Assert.True(firstLedger.MatchesFixtureRun(claim));
        Assert.False(secondLedger.MatchesFixtureRun(claim));
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, alternate));
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, exact)); // consumed ticket, no retry
        Assert.Equal(HeldRecorderExitHistory.NoCompletedWindows, f.Exit(bridge).HistoryState);
    }

    [Fact]
    public void LiveBoundaryIsActualObservedPointNotDelayedCallbackReturn()
    {
        var f = new Fixture(); using var held = Assert.IsType<HeldForegroundSession>(HeldForegroundSession.TryStart(f.Owner, f.Epoch, f.Selection, f.Domain, f.Source));
        f.Source.PointBeforeCallback = true; f.Clock.Now = 100; f.Source.OnRead = () => f.Clock.Now = 150;
        Assert.True(held.Observe(f.Owner, f.Epoch));
        Assert.True(held.TryTakeLiveBoundary(f.Owner, f.Epoch, held.Scope, f.Domain, out long boundary));
        Assert.Equal(100, boundary); Assert.False(held.TryTakeLiveBoundary(f.Owner, f.Epoch, held.Scope, f.Domain, out _));
    }

    [Fact]
    public async Task FutureWindowEndingInsideAcceptReadTailIsNotAlreadyCompleted()
    {
        var f = new Fixture(); using var bridge = f.Start();
        var ticket = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        var result = await f.Run(claim: f.Claim(bridge, ticket));
        // Result says completion a few ticks ahead of pre-read clock. A later positive
        // receipt/callback cannot make the already-submitted result valid retroactively.
        f.Clock.Now -= 10; f.Source.OnRead = () => f.Clock.Now += 20;
        Assert.False(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, result));
        f.Source.OnRead = null;
        Assert.Equal(HeldRecorderExitHistory.NoCompletedWindows, f.Exit(bridge).HistoryState);
    }

    [Fact]
    public async Task DetachedExitTextUsesOnlyCompletedSystemHistoryAndSameOneUseOwnerRoute()
    {
        var f = new Fixture(); using var bridge = f.Start();
        var ticket = Assert.IsType<HeldRecorderFixtureBridge.Ticket>(bridge.BeginWindow(f.Owner, f.Epoch));
        Assert.True(bridge.AcceptWindow(f.Owner, f.Epoch, ticket, await f.Run(claim: f.Claim(bridge, ticket))));
        f.Source.Kind = HeldForegroundKind.ExitConfirmed; Assert.False(bridge.Observe(f.Owner, f.Epoch));
        Assert.Null(bridge.TakeExitSummaryText(new object(), f.Epoch));
        Assert.Null(bridge.TakeExitSummaryText(f.Owner, new object()));
        var text = Assert.IsType<string>(bridge.TakeExitSummaryText(f.Owner, f.Epoch));
        Assert.Contains("в модели наблюдения, не на реальном ПК", text);
        Assert.Contains("Завершённых системных окон: 1", text); Assert.Contains("опросов 60/60", text);
        Assert.Contains("историческое", text); Assert.Contains("ЦП 20% (60/60)", text);
        Assert.Contains("всему ПК, не к отдельному процессу", text);
        Assert.Contains("не непрерывное измерение", text); Assert.Contains("Кадры игры и причина фризов не измерены", text);
        Assert.DoesNotContain("PID", text); Assert.DoesNotContain("CreationToken", text); Assert.DoesNotContain("FPS", text);
        Assert.Null(bridge.TakeExitSummary(f.Owner, f.Epoch)); Assert.Null(bridge.TakeExitSummaryText(f.Owner, f.Epoch));
    }

    [Fact]
    public void EmptyExitTextDoesNotSubstituteHistoryAndLossOrTypedConsumptionHasNoText()
    {
        var f = new Fixture(); using var bridge = f.Start();
        f.Source.Kind = HeldForegroundKind.ExitConfirmed; Assert.False(bridge.Observe(f.Owner, f.Epoch));
        var text = Assert.IsType<string>(bridge.TakeExitSummaryText(f.Owner, f.Epoch));
        Assert.Contains("Завершённых системных окон нет", text); Assert.DoesNotContain("Пики", text);
        var g = new Fixture(); using var second = g.Start(); _ = g.Exit(second);
        Assert.Null(second.TakeExitSummaryText(g.Owner, g.Epoch));
        var h = new Fixture(); using var lost = h.Start(); h.Source.Kind = HeldForegroundKind.HandleLost;
        Assert.False(lost.Observe(h.Owner, h.Epoch)); Assert.Null(lost.TakeExitSummaryText(h.Owner, h.Epoch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LostHandleOrReentrantCloseNeverRoutes(bool exit)
    {
        var kind = exit ? HeldForegroundKind.ExitConfirmed : HeldForegroundKind.HandleLost;
        var f = new Fixture(); using var bridge = f.Start();
        f.Source.Kind = kind;
        bool? nested = null;
        if (kind == HeldForegroundKind.ExitConfirmed) f.Source.OnRead = () => nested = bridge.Close(f.Owner, f.Epoch);
        Assert.False(bridge.Observe(f.Owner, f.Epoch));
        if (kind == HeldForegroundKind.ExitConfirmed) Assert.True(nested);
        Assert.Null(bridge.TakeExitSummary(f.Owner, f.Epoch)); Assert.Null(bridge.BeginWindow(f.Owner, f.Epoch));
        Assert.Equal(1, f.Source.Retired);
    }
}
