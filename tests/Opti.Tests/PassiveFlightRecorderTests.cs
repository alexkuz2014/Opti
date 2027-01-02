using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class PassiveFlightRecorderTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private TimeSpan _utcOffset;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(_ticks).Add(_utcOffset);
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public void ShiftUtc(TimeSpan by) => _utcOffset += by;
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private static MonitoringResult Complete(Clock clock, int attempted = 60, int valid = 60)
    {
        var start = clock.GetUtcNow(); clock.Advance(TimeSpan.FromMinutes(5));
        var metrics = new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent }
            .Select(m => new MonitoringMetricSummary(m, valid == 60 ? MonitoringAvailability.Available : valid > 0 ? MonitoringAvailability.Partial : MonitoringAvailability.Unknown,
                valid, 0, attempted-valid, 0, valid > 0 ? 20d : null, valid > 0 ? 40d : null, valid > 0 ? 60d : null, 100d*valid/60)).ToArray();
        return new(MonitoringDuration.Minutes5, start, clock.GetUtcNow(), TimeSpan.FromMinutes(5),
            TimeSpan.FromSeconds(5), 60, attempted, 60-attempted, false, metrics);
    }

    [Fact]
    public void SystemSummaryReusesOnlyUnchangedExactHistoryAndStillPrunesOnEveryRead()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        Assert.True(recorder.Start(owner));
        var empty = recorder.Snapshot(owner)!;
        Assert.Same(empty, recorder.Snapshot(owner));
        var first = recorder.BeginWindow(owner)!;
        Assert.Same(empty, recorder.Snapshot(owner)); // no completed history change
        Assert.True(recorder.AcceptWindow(owner, first, Complete(clock)));
        var observed = recorder.Snapshot(owner)!;
        Assert.NotSame(empty, observed);
        Assert.Same(observed, recorder.Snapshot(owner));
        Assert.Null(recorder.Snapshot(new object()));
        Assert.Empty(empty.Windows); // earlier immutable view never changes
        Assert.Single(observed.Windows);

        using var scope = new FlightRecorderHeldGameScope();
        Assert.True(recorder.AcceptWindow(owner, recorder.BeginWindow(owner, scope)!, Complete(clock), scope));
        var next = recorder.Snapshot(owner)!;
        Assert.NotSame(observed, next);
        Assert.Single(observed.Windows);
        Assert.Equal(2, next.Windows.Count);
        Assert.Equal(120, next.PlannedSlots);
        Assert.Single(recorder.Snapshot(owner, scope)!.Windows);
        Assert.True(recorder.Snapshot(owner, scope)!.ExactHeldGameScopeMatched);
        Assert.Same(next, recorder.Snapshot(owner));
        scope.Dispose();
        Assert.Null(recorder.Snapshot(owner, scope));
        Assert.Same(next, recorder.Snapshot(owner)); // unscoped remains historical only

        Assert.True(recorder.Pause(owner)); var paused = recorder.Snapshot(owner)!;
        Assert.NotSame(next, paused); Assert.Same(paused, recorder.Snapshot(owner));
        Assert.Equal(PassiveFlightRecorderState.Paused, paused.State);
        Assert.True(recorder.Resume(owner)); var resumed = recorder.Snapshot(owner)!;
        Assert.NotSame(paused, resumed); Assert.Same(resumed, recorder.Snapshot(owner));
        Assert.Null(recorder.LatestForBrain(owner));
        clock.ShiftUtc(TimeSpan.FromSeconds(6)); // UTC/monotonic disagreement outside tolerance
        var pruned = recorder.Snapshot(owner)!;
        Assert.Empty(pruned.Windows); Assert.NotSame(resumed, pruned);
        clock.ShiftUtc(TimeSpan.FromSeconds(-6)); // pruned history cannot resurrect
        Assert.Same(pruned, recorder.Snapshot(owner));
        Assert.Empty(recorder.Snapshot(owner)!.Windows);
        Assert.True(recorder.Close(owner)); Assert.Null(recorder.Snapshot(owner));
        var other = new object(); Assert.True(recorder.Start(other));
        Assert.Null(recorder.Snapshot(owner)); Assert.NotSame(pruned, recorder.Snapshot(other));
    }

    [Fact]
    public void RepeatedStableSystemProjectionReadHasNoOwnAllocation()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        recorder.Start(owner);
        for (int i = 0; i < PassiveFlightRecorder.MaximumWindows; i++)
            Assert.True(recorder.AcceptWindow(owner, recorder.BeginWindow(owner)!, Complete(clock)));
        var warm = recorder.Snapshot(owner)!;
        // Warm the actual route before counting thread-local managed allocations. The same
        // 12 completed windows, clocks and caller are used in prior/candidate control runs.
        for (int i = 0; i < 200; i++) _ = recorder.Snapshot(owner);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int observed = 0;
        for (int i = 0; i < 10_000; i++) observed += recorder.Snapshot(owner)!.Windows.Count;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"OWN_FLIGHT_STABLE_PROJECTION_BYTES={bytes};reads=10000;windows={warm.Windows.Count}");
        Assert.Equal(120_000, observed);
        Assert.InRange(bytes, 0, 2048); // tolerates incidental runtime JIT allocations, not per-read copies
    }

    [Fact]
    public void StartPauseResumeExitAndReopenNeverReviveOldTickets()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        Assert.Null(recorder.BeginWindow(owner)); Assert.True(recorder.Start(owner)); Assert.False(recorder.Start(owner));
        var pending = recorder.BeginWindow(owner)!; Assert.NotNull(pending); Assert.Null(recorder.BeginWindow(owner));
        Assert.True(recorder.Pause(owner)); var result = Complete(clock); Assert.False(recorder.AcceptWindow(owner, pending, result));
        Assert.Null(recorder.LatestForBrain(owner)); Assert.True(recorder.Resume(owner));
        var fresh = recorder.BeginWindow(owner)!; Assert.True(recorder.AcceptWindow(owner, fresh, Complete(clock)));
        Assert.NotNull(recorder.LatestForBrain(owner)); Assert.True(recorder.Close(owner)); Assert.Null(recorder.Snapshot(owner));
        Assert.True(recorder.Start(owner)); Assert.Empty(recorder.Snapshot(owner)!.Windows);
        Assert.False(recorder.AcceptWindow(owner, fresh, result));
    }

    [Fact]
    public void ExactOwnerAndScopeRequired_NoGameInferenceFromUnknownOrRetiredScope()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        using var a = new FlightRecorderHeldGameScope(); using var b = new FlightRecorderHeldGameScope();
        recorder.Start(owner); var ticket = recorder.BeginWindow(owner, a)!; var result = Complete(clock);
        Assert.False(recorder.AcceptWindow(new object(), ticket, result, a));
        Assert.False(recorder.AcceptWindow(owner, ticket, result, b)); Assert.False(recorder.AcceptWindow(owner, ticket, result, a));
        ticket = recorder.BeginWindow(owner, a)!; Assert.True(recorder.AcceptWindow(owner, ticket, Complete(clock), a));
        Assert.True(recorder.Snapshot(owner, a)!.ExactHeldGameScopeMatched); Assert.Empty(recorder.Snapshot(owner, b)!.Windows);
        Assert.False(recorder.Snapshot(owner)!.ExactHeldGameScopeMatched);
        Assert.Null(recorder.LatestForBrain(owner, b)); Assert.False(recorder.LatestForBrain(owner, a)!.HasTargetFrameEvidence);
        a.Dispose(); Assert.Null(recorder.Snapshot(owner, a)); Assert.Null(recorder.LatestForBrain(owner, a));
    }

    [Fact]
    public void RolloverAndGapDoNotInventSlots_UnknownLatestDoesNotResurrectEarlierFact()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object(); recorder.Start(owner);
        for (int i = 0; i < 13; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(5)); var ticket = recorder.BeginWindow(owner)!;
            Assert.True(recorder.AcceptWindow(owner, ticket, Complete(clock, 50, 20)));
        }
        var summary = recorder.Snapshot(owner)!;
        Assert.Equal(12, summary.Windows.Count); Assert.Equal(720, summary.PlannedSlots); Assert.Equal(600, summary.AttemptedSlots);
        Assert.Equal(120, summary.SkippedSlots); Assert.Equal(TimeSpan.FromSeconds(55), summary.UnobservedHandoffTime);
        Assert.All(summary.Windows, w => Assert.Equal(FlightRecorderCoverage.Partial, w.Coverage));
        Assert.NotNull(recorder.LatestForBrain(owner));
        var unknown = recorder.BeginWindow(owner)!; Assert.True(recorder.AcceptWindow(owner, unknown, Complete(clock, 0, 0)));
        Assert.Null(recorder.LatestForBrain(owner)); Assert.Equal(FlightRecorderCoverage.Unknown, recorder.Snapshot(owner)!.Windows[^1].Coverage);
        clock.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(1))); Assert.Empty(recorder.Snapshot(owner)!.Windows);
    }

    [Fact]
    public void FreshnessAndInvalidLedgerAreFailClosed()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object(); recorder.Start(owner);
        var ticket = recorder.BeginWindow(owner)!; var result = Complete(clock);
        Assert.False(recorder.AcceptWindow(owner, ticket, result with { SkippedSamples = 1 }));
        Assert.Empty(recorder.Snapshot(owner)!.Windows);
        ticket = recorder.BeginWindow(owner)!; Assert.True(recorder.AcceptWindow(owner, ticket, Complete(clock)));
        Assert.Equal(FlightRecorderCoverage.Complete, recorder.LatestForBrain(owner)!.Coverage);
        clock.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(1)));
        Assert.Null(recorder.LatestForBrain(owner)); Assert.Single(recorder.Snapshot(owner)!.Windows);
    }

    [Fact]
    public void ReadPresentationUsesExistingHistoryAndLabelsFreshnessAtOpening()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object(); recorder.Start(owner);
        var ticket = recorder.BeginWindow(owner)!; Assert.True(recorder.AcceptWindow(owner, ticket, Complete(clock, 50, 20)));
        var text = FlightRecorderSummaryPresentation.Format(recorder.Snapshot(owner)!, clock.GetUtcNow(), recorder.LatestForBrain(owner));
        Assert.Contains("50/60", text); Assert.Contains("пропущено 10", text); Assert.Contains("свежее", text);
        Assert.Contains("частичные", text); Assert.Contains("Без кадров игры", text);
        Assert.Contains("ЦП 60% (20/60)", text); Assert.Contains("ОЗУ 60% (20/60)", text);
        Assert.Contains("выделенная память 60% (20/60)", text); Assert.DoesNotContain("диска", text);
        clock.Advance(TimeSpan.FromMinutes(3));
        text = FlightRecorderSummaryPresentation.Format(recorder.Snapshot(owner)!, clock.GetUtcNow(), recorder.LatestForBrain(owner));
        Assert.Contains("историческое", text); Assert.Contains("3 мин назад", text);
        Assert.DoesNotContain("свежее", text);
        Assert.True(recorder.Pause(owner));
        Assert.Null(recorder.LatestForBrain(owner)); Assert.Single(recorder.Snapshot(owner)!.Windows);
        Assert.True(recorder.Resume(owner));
        Assert.Null(recorder.LatestForBrain(owner));
        Assert.Single(recorder.Snapshot(owner)!.Windows);
        text = FlightRecorderSummaryPresentation.Format(recorder.Snapshot(owner)!, clock.GetUtcNow(), recorder.LatestForBrain(owner));
        Assert.Contains("историческое", text);
        Assert.DoesNotContain("свежее", text);
    }


    // Real managed monitoring runner with a virtual clock and deterministic in-process provider;
    // no Windows counters or target frames are claimed by these tests.
    private static async Task<MonitoringResult> Observe(Clock clock, bool pressure, bool partial = false)
    {
        int slot = 0;
        return await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5, () =>
        {
            int i = slot++;
            var sample = MonitoringSample.Unknown();
            bool high = pressure && i >= 36;
            sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(high ? 89 : 45);
            sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(high ? 94 : 55);
            sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(high ? 93 : 55);
            if (!partial || i < 48) sample[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(high ? 24 : 0);
            sample[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(high ? 21 : 0);
            if (high) sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(28);
            return Task.FromResult(sample);
        }, null, CancellationToken.None);
    }

    [Fact]
    public async Task RecurringPressureUsesOnlyLatestAdjacentAcceptedCoveredWindows()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        recorder.Start(owner);
        async Task Window(bool pressure, bool partial = false)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            var ticket = Assert.IsType<PassiveFlightRecorder.Ticket>(recorder.BeginWindow(owner));
            Assert.True(recorder.AcceptWindow(owner, ticket, await Observe(clock, pressure, partial)));
        }
        await Window(true); Assert.Null(recorder.RecentRecurrence(owner));
        await Window(true);
        var repeated = Assert.IsType<PassivePressureRecurrence>(recorder.RecentRecurrence(owner));
        Assert.Equal(PassivePressureRecurrenceState.RepeatedAcrossWindows, repeated.State);
        Assert.Equal(CongestionSignalKind.RepeatedReadMemoryPressure, repeated.Kind);
        Assert.Equal(2, repeated.ConsecutiveWindows); Assert.False(repeated.CanAuthorizeAction);
        Assert.False(repeated.CanClaimCause); Assert.False(repeated.HasTargetFrameEvidence);
        Assert.Equal(recorder.LatestForBrain(owner)!.EndedUtc, repeated.LatestWindowEndedUtc);
        await Window(true); Assert.Equal(3, recorder.RecentRecurrence(owner)!.ConsecutiveWindows);
        await Window(true); Assert.Equal(3, recorder.RecentRecurrence(owner)!.ConsecutiveWindows); // trailing bound
        await Window(false);
        var calm = Assert.IsType<PassivePressureRecurrence>(recorder.RecentRecurrence(owner));
        Assert.Equal(PassivePressureRecurrenceState.LastCoveredWindowNotConfirmed, calm.State);
        Assert.Contains("не доказательство улучшения", calm.Summary);
        await Window(false); Assert.Null(recorder.RecentRecurrence(owner));
        await Window(true); await Window(true); Assert.NotNull(recorder.RecentRecurrence(owner));
        await Window(false, partial:true); Assert.Null(recorder.RecentRecurrence(owner)); // missing isn't calm
        await Window(true); Assert.Null(recorder.RecentRecurrence(owner));
        await Window(true); Assert.NotNull(recorder.RecentRecurrence(owner));
        clock.Advance(PassiveFlightRecorder.BrainFreshness + TimeSpan.FromSeconds(1));
        Assert.Null(recorder.RecentRecurrence(owner)); Assert.Null(recorder.RecentRecurrence(new object()));
        Assert.NotEmpty(recorder.Snapshot(owner)!.Windows); // history remains available
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("abandoned")]
    [InlineData("invalid")]
    [InlineData("hold")]
    [InlineData("gap")]
    [InlineData("new-owner")]
    public async Task RecurrenceNeverBridgesBreakOrRevokedOwner(string change)
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); object owner = new();
        recorder.Start(owner);
        async Task Pressure()
        {
            var ticket = recorder.BeginWindow(owner)!;
            Assert.True(recorder.AcceptWindow(owner, ticket, await Observe(clock, true)));
            clock.Advance(TimeSpan.FromSeconds(5));
        }
        await Pressure(); await Pressure(); Assert.NotNull(recorder.RecentRecurrence(owner));
        switch (change)
        {
            case "pause": Assert.True(recorder.Pause(owner)); Assert.True(recorder.Resume(owner)); break;
            case "abandoned": Assert.True(recorder.AbandonWindow(owner, recorder.BeginWindow(owner)!)); break;
            case "invalid":
                var pending=recorder.BeginWindow(owner)!;var invalid=await Observe(clock,true);
                Assert.False(recorder.AcceptWindow(owner,pending,invalid with { SkippedSamples=1 }));break;
            case "hold": recorder.BreakRecurrence(owner); break;
            case "gap": clock.Advance(TimeSpan.FromSeconds(31)); break;
            case "new-owner": Assert.True(recorder.Close(owner));owner=new object();Assert.True(recorder.Start(owner));break;
        }
        if(change!="gap")Assert.Null(recorder.RecentRecurrence(owner));
        await Pressure(); Assert.Null(recorder.RecentRecurrence(owner));
        await Pressure(); Assert.Equal(2, recorder.RecentRecurrence(owner)!.ConsecutiveWindows);
    }

    [Fact]
    public async Task ResumePreservesPressureOnlyAsHistoryAndRecordsUnobservedGap()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        recorder.Start(owner);
        var first = recorder.BeginWindow(owner)!;
        Assert.True(recorder.AcceptWindow(owner, first, await Observe(clock, true)));
        // Pause inside the freshness limit. Resume must not relabel the old receipt fresh.
        var abandoned = recorder.BeginWindow(owner)!;
        Assert.True(recorder.Pause(owner));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(recorder.Resume(owner));
        Assert.Null(recorder.LatestForBrain(owner));
        var retained = recorder.Snapshot(owner)!;
        Assert.Single(retained.Windows);
        Assert.Contains("Последний признак нагрузки в фоне", FlightRecorderSummaryPresentation.Format(retained, clock.GetUtcNow(), null));
        Assert.Contains("историческое", FlightRecorderSummaryPresentation.Format(retained, clock.GetUtcNow(), null));

        // Even a result from a previously issued ticket cannot cross the pause boundary.
        var fresh = recorder.BeginWindow(owner)!;
        var calm = await Observe(clock, false);
        Assert.False(recorder.AcceptWindow(owner, abandoned, calm));
        Assert.Null(recorder.LatestForBrain(owner));
        Assert.True(recorder.AcceptWindow(owner, fresh, calm));
        var history = recorder.Snapshot(owner)!;
        Assert.Equal(2, history.Windows.Count);
        Assert.Equal(TimeSpan.FromSeconds(30), history.UnobservedHandoffTime);
        Assert.Equal(120, history.PlannedSlots);
        Assert.Same(history.Windows[^1], recorder.LatestForBrain(owner));
        var text = FlightRecorderSummaryPresentation.Format(history, clock.GetUtcNow(), recorder.LatestForBrain(owner));
        Assert.Contains("Последний признак нагрузки в фоне", text);
        Assert.Contains("новые признаки по этим порогам не подтверждены", text);
        Assert.False(history.CanAuthorizeAction);
        Assert.False(history.HasTargetFrameEvidence);

        recorder.Pause(owner);
        clock.Advance(PassiveFlightRecorder.MaxHistoryAge + TimeSpan.FromSeconds(1));
        Assert.True(recorder.Resume(owner));
        Assert.Empty(recorder.Snapshot(owner)!.Windows);
        Assert.Null(recorder.LatestForBrain(owner));
        recorder.Close(owner);
        Assert.True(recorder.Start(new object()));
        Assert.Null(recorder.Snapshot(owner));
    }

    [Fact]
    public async Task EarlierQualifiedSystemPressureRemainsVisibleAfterLatestCalmWindow()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        recorder.Start(owner);
        var firstTicket = recorder.BeginWindow(owner)!;
        Assert.True(recorder.AcceptWindow(owner, firstTicket, await Observe(clock, true)));
        clock.Advance(TimeSpan.FromSeconds(5));
        var secondTicket = recorder.BeginWindow(owner)!;
        Assert.True(recorder.AcceptWindow(owner, secondTicket, await Observe(clock, false)));
        var history = recorder.Snapshot(owner)!;
        var previous = history.Windows[0].Congestion!;
        Assert.Equal(CongestionCoverage.Covered, previous.Coverage);
        Assert.Equal(5, previous.Minutes!.Count);
        Assert.All(previous.Minutes, m => Assert.Equal(12, m.JointCoveredSlots));
        Assert.Contains(previous.Signals, s => s.Kind == CongestionSignalKind.RepeatedReadMemoryPressure && s.LastPatternSlots == 12);
        var latest = recorder.LatestForBrain(owner)!;
        Assert.Same(history.Windows[^1], latest);
        Assert.Empty(latest.Congestion!.Signals);
        Assert.False(latest.CanAuthorizeAction); Assert.False(previous.CanActAutomatically); Assert.False(previous.HasNativeTargetEvidence);
        string? text = FlightRecorderSummaryPresentation.Format(history, clock.GetUtcNow(), latest);
        Assert.Contains("Последний признак нагрузки в фоне (история всего ПК)", text);
        Assert.Contains("мин. 4–5: высокая занятость ОЗУ или выделенной памяти, чтение страниц и задержка активного чтения с диска", text);
        Assert.Contains("совместное покрытие 12/12 и 12/12", text);
        Assert.Contains("подходящие опросы 12 и 12", text);
        Assert.Contains("Причина рывков не доказана", text);
        Assert.Contains("новые признаки по этим порогам не подтверждены", text);
        Assert.Contains("Без кадров игры", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownOrInconsistentOptionalEvidenceDoesNotEraseEarlierObservationOrClaimCurrentPressure(bool invalid)
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object();
        recorder.Start(owner);
        var ticket = recorder.BeginWindow(owner)!;
        Assert.True(recorder.AcceptWindow(owner, ticket, await Observe(clock, true)));
        ticket = recorder.BeginWindow(owner)!;
        var window = await Observe(clock, true, partial: !invalid);
        if (invalid) window = window with { CongestionRadar = new([]) };
        Assert.True(recorder.AcceptWindow(owner, ticket, window));
        var summary = recorder.Snapshot(owner)!;
        var latest = summary.Windows[^1];
        Assert.Equal(FlightRecorderCoverage.Complete, latest.Coverage);
        Assert.Equal(invalid ? CongestionCoverage.Invalid : CongestionCoverage.Partial, latest.Congestion!.Coverage);
        Assert.Empty(latest.Congestion.Signals);
        string? text = FlightRecorderSummaryPresentation.Format(summary, clock.GetUtcNow(), recorder.LatestForBrain(owner));
        Assert.Contains("Последний признак нагрузки в фоне (история всего ПК)", text);
        Assert.Contains(invalid ? "Сводка совместных опросов последнего окна не подтверждена" : "недостаточно совместных опросов", text);
        Assert.DoesNotContain("новые признаки по этим порогам не подтверждены", text);
        Assert.False(latest.HasTargetFrameEvidence);
    }

    [Fact]
    public async Task PriorSignalExpiresWithRetainedWindowAndCannotCrossOwnerLifecycle()
    {
        var clock = new Clock(); var recorder = new PassiveFlightRecorder(clock); var owner = new object(); recorder.Start(owner);
        var first = recorder.BeginWindow(owner)!;
        Assert.True(recorder.AcceptWindow(owner, first, await Observe(clock, true)));
        for (int i = 0; i < PassiveFlightRecorder.MaximumWindows; i++)
        {
            var ticket = recorder.BeginWindow(owner)!;
            Assert.True(recorder.AcceptWindow(owner, ticket, await Observe(clock, false)));
        }
        var history = recorder.Snapshot(owner)!;
        Assert.Equal(PassiveFlightRecorder.MaximumWindows, history.Windows.Count);
        Assert.Equal(60, history.Windows.Sum(w => w.Congestion!.Minutes!.Count));
        Assert.All(history.Windows, w => Assert.Empty(w.Congestion!.Signals));
        Assert.DoesNotContain("Последний признак нагрузки в фоне (история всего ПК)", FlightRecorderSummaryPresentation.Format(history, clock.GetUtcNow(), recorder.LatestForBrain(owner)));
        Assert.Null(recorder.Snapshot(new object()));
        Assert.True(recorder.Close(owner)); Assert.Null(recorder.Snapshot(owner));
    }
}
