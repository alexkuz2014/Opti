using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class SteamCooperativeReviewTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        internal long Frequency = TimeSpan.TicksPerSecond, WallOffset;
        public override long TimestampFrequency => Frequency;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp() + WallOffset);
        internal void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        internal Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private sealed class Probe(Clock clock, int elevated, bool onAc = true, bool active = true, Action<int>? onRead = null, int? writeElevated = null, int writeMissing = 1, bool writeActive = true, int readActiveSlots = 60, int writeActiveSlots = 60, int readMissing = 0, bool missingActiveLatency = false, bool invalidIdleLatency = false) : IMonitoringProbe
    {
        internal int Calls, Disposals;
        public MonitoringSample Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); clock.Advance(TimeSpan.FromMilliseconds(20)); int slot = Calls++; onRead?.Invoke(slot);
            var sample = MonitoringSample.Unknown();
            sample.PowerSource = onAc ? PowerSourceReading.Ac : PowerSourceReading.Battery;
            sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(40);
            sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(50);
            sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(50);
            sample[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(0);
            if (slot >= readMissing)
            {
                bool reading = active && slot - readMissing < readActiveSlots;
                sample[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(reading ? 10 : 0);
                if ((reading && !missingActiveLatency) || (!reading && invalidIdleLatency))
                    sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(slot < elevated ? 40 : 5);
            }
            // The first PDH formatted rate is unavailable; write latency after
            // warmup exists only for a valid positive operation count.
            if (writeElevated is int w && slot >= writeMissing)
            {
                bool writing = writeActive && slot - writeMissing < writeActiveSlots;
                sample[MonitoringMetric.DiskWriteOperationsPerSecond] = MetricReading.Valid(writing ? 10 : 0);
                if ((writing && !missingActiveLatency) || (!writing && invalidIdleLatency))
                    sample[MonitoringMetric.DiskAverageWriteLatencyMilliseconds] =
                        MetricReading.Valid(slot-writeMissing < w ? 40 : 5);
            }
            return sample;
        }
        public void Dispose() => Disposals++;
    }

    private sealed record WindowRead(MonitoringResult Result, MonitoringReadDomain Domain, Probe Probe);

    // Real managed worker and actual task-bound read brackets, deterministic virtual clock.
    // No OS/Steam provider or invocation. Exactly one worker per existing observation window.
    private static async Task<WindowRead> Window(Clock clock, int elevated, WindowsMonitoringService? source = null, bool onAc = true, bool active = true,
        CancellationToken cancellationToken = default, bool dispatchOnly = false, Action<int>? onRead = null, int? writeElevated = null, int writeMissing = 1, bool writeActive = true, int readActiveSlots = 60, int writeActiveSlots = 60, int readMissing = 0, bool missingActiveLatency = false, bool invalidIdleLatency = false)
    {
        var probe = new Probe(clock, elevated, onAc, active, onRead,writeElevated,writeMissing,writeActive,readActiveSlots,writeActiveSlots,readMissing,missingActiveLatency,invalidIdleLatency);
        if (dispatchOnly)
        {
            using var holder = probe;
            var domain = new MonitoringReadDomain(clock);
            var result = await new MonitoringRunner(clock, clock.Delay, readDomain: domain).RunAsync(MonitoringDuration.Minutes5,
                () => Task.FromResult(probe.Read(cancellationToken)), null, cancellationToken);
            Assert.Equal(cancellationToken.IsCancellationRequested ? 0 : 60, probe.Calls);
            return new(result, domain, probe);
        }
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(probe, () => released.SetResult(), clock);
        try
        {
            var result = source is null
                ? await new MonitoringRunner(clock, clock.Delay, readDomain: worker.ReadDomain).RunAsync(MonitoringDuration.Minutes5,
                    worker.TryStart, null, cancellationToken)
                : await source.RunOrdinaryCoreAsync(worker, MonitoringDuration.Minutes5, null, cancellationToken, clock.Delay);
            Assert.Equal(cancellationToken.IsCancellationRequested ? 0 : 60, probe.Calls);
            return new(result, worker.ReadDomain, probe);
        }
        finally
        {
            worker.Finish(); await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, probe.Disposals);
        }
    }

    private static SteamCooperativeComparison Attest(SteamCooperativeReview review,object owner,MonitoringResult result,bool limit=false)
    {
        var pending=Assert.IsType<SteamCooperativeComparison>(review.ObserveNext(owner,result));
        Assert.Equal(SteamCooperativeOutcome.AwaitingPersistence,pending.Outcome);
        Assert.Null(pending.BeforeMeasured);Assert.Null(pending.AfterMeasured);Assert.Null(pending.Activity);Assert.Null(pending.Direction);
        Assert.Null(review.ObserveNext(owner,result)); // first qualifying window consumed, no replacement
        var observed=limit?SteamCooperativePersistenceObservation.SameContinuingNetworkDownloadStayedAtLowerLimit:
            SteamCooperativePersistenceObservation.SameUnfinishedDownloadStayedManuallyPaused;
        Assert.Null(review.ConfirmPersistence(new object(),observed,true));
        var comparison=Assert.IsType<SteamCooperativeComparison>(review.ConfirmPersistence(owner,observed,true));
        Assert.Null(review.ConfirmPersistence(owner,observed,true));
        return comparison;
    }

    [Fact]
    public async Task ProductionStampedWindowOnlyOffersHumanActionAndMeasuresNextWindowWithoutExtraPolls()
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var owner = new object();
        var review = new SteamCooperativeReview(source, c, owner);
        var baseline = await Window(c, 48, source);
        Assert.True(review.CanOffer(owner, baseline.Result));
        // Merely seeing qualified system read pressure is not proof Steam is downloading.
        Assert.Null(review.ObserveNext(owner, baseline.Result));
        Assert.False(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        Assert.Equal(60, baseline.Probe.Calls);
        var guide = Assert.IsType<SteamCooperativeGuide>(review.ConfirmDownloadingAndApprove(owner, baseline.Result));
        Assert.Equal("https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C", guide.OfficialSupport.AbsoluteUri);
        Assert.Contains("Opti самостоятельно ничего не меняет", guide.Instructions);
        Assert.Contains("RustDesk, Spotify и OBS", guide.Instructions);
        Assert.Contains("вручную", guide.Instructions);
        Assert.Contains("ту же незавершённую загрузку", guide.Instructions);
        Assert.Contains("установке, копированию либо другой фазе", guide.Instructions);
        Assert.Null(review.ConfirmDownloadingAndApprove(owner, baseline.Result));
        Assert.Equal(60, baseline.Probe.Calls);
        Assert.True(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        Assert.False(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        c.Advance(TimeSpan.FromSeconds(1)); // strict start after human confirmation, no additional dispatch
        var after = await Window(c, 12, source);
        var comparison = Attest(review,owner,after.Result);
        Assert.Equal(SteamCooperativeOutcome.FewerElevatedReadPolls, comparison.Outcome);
        Assert.Equal(SteamLatencyDirection.Read,comparison.Direction);
        Assert.Equal(60, comparison.BeforeMeasured); Assert.Equal(48, comparison.BeforeElevated);
        Assert.Equal(60, comparison.AfterMeasured); Assert.Equal(12, comparison.AfterElevated);
        Assert.False(comparison.CanAttributeSteamCause); Assert.False(comparison.CanClaimFpsBenefit);
        Assert.False(comparison.CanClaimProtectedQualityMeasured);
        // Both actual-worker fixture windows contain system aggregate counters, no physical
        // disk identity or application I/O attribution. Lower observed share is temporal only.
        Assert.False(comparison.CanAttributePauseEffect);
        Assert.False(comparison.CanClaimSharedPhysicalDiskContention);
        var detached = System.Text.Json.JsonSerializer.Serialize(comparison);
        Assert.DoesNotContain("DiskId", detached, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DiskName", detached, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SamePhysicalDisk", detached, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DifferentPhysicalDisk", detached, StringComparison.OrdinalIgnoreCase);
        Assert.Null(review.ObserveNext(owner, after.Result));
        Assert.Equal(60, baseline.Probe.Calls); Assert.Equal(60, after.Probe.Calls);
        Assert.Equal(120, baseline.Probe.Calls + after.Probe.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualRateLimitKeepsDownloadRunningAndUsesSameExactWindow(bool write)
    {
        var c=new Clock(); var source=new WindowsMonitoringService(); var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner);
        var baseline=await Window(c,48,source,active:!write,writeElevated:write?48:null);
        Assert.Null(review.ConfirmNetworkDownloadingAndApproveLimit(new object(),baseline.Result));
        Assert.Null(review.ConfirmNetworkDownloadingAndApproveLimit(owner,baseline.Result with {}));
        var guide=Assert.IsType<SteamCooperativeGuide>(review.ConfirmNetworkDownloadingAndApproveLimit(owner,baseline.Result));
        Assert.Equal("https://help.steampowered.com/en/faqs/view/163C-7C89-406E-2F63",guide.OfficialSupport.AbsoluteUri);
        Assert.Contains("ещё получает данные по сети",guide.Instructions);
        Assert.Contains("Не останавливайте загрузку",guide.Instructions);
        Assert.Contains("запомните прежний лимит",guide.Instructions);
        Assert.Null(review.ConfirmDownloadingAndApprove(owner,baseline.Result));
        Assert.True(review.ConfirmRateLimited(owner,SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,true));
        Assert.False(review.ConfirmRateLimited(owner,SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var after=await Window(c,12,source,active:!write,writeElevated:write?12:null);
        var comparison=Attest(review,owner,after.Result,limit:true);
        Assert.Equal(write?SteamCooperativeOutcome.FewerElevatedWritePolls:SteamCooperativeOutcome.FewerElevatedReadPolls,comparison.Outcome);
        Assert.False(comparison.CanAttributeSteamCause);Assert.False(comparison.CanClaimSharedPhysicalDiskContention);
        Assert.False(comparison.CanAttributeRateLimitEffect);Assert.False(comparison.CanClaimNetworkLatencyBenefit);
        Assert.False(comparison.CanClaimFpsBenefit);Assert.False(comparison.CanClaimProtectedQualityMeasured);
        Assert.Null(review.ObserveNext(owner,after.Result));
        Assert.Equal(60,baseline.Probe.Calls);Assert.Equal(60,after.Probe.Calls);
    }

    [Theory]
    [InlineData(SteamCooperativeLimitObservation.Unknown,true)]
    [InlineData(SteamCooperativeLimitObservation.AutomaticPauseOrGameLaunch,true)]
    [InlineData(SteamCooperativeLimitObservation.DownloadCompletedOrPatchPhaseChanged,true)]
    [InlineData(SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,false)]
    public async Task RateLimitRefusesUnknownChangedPhaseOrWorkload(SteamCooperativeLimitObservation observation,bool same)
    {
        var c=new Clock(); var source=new WindowsMonitoringService(); var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner); var before=await Window(c,48,source);
        Assert.NotNull(review.ConfirmNetworkDownloadingAndApproveLimit(owner,before.Result));
        Assert.False(review.ConfirmRateLimited(owner,observation,same));
        Assert.False(review.ConfirmRateLimited(owner,SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,true));
        Assert.Null(review.ObserveNext(owner,before.Result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RateLimitAndPauseApprovalsCannotBeInterchanged(bool limit)
    {
        var c=new Clock(); var source=new WindowsMonitoringService(); var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner); var before=await Window(c,48,source);
        Assert.NotNull(limit ? review.ConfirmNetworkDownloadingAndApproveLimit(owner,before.Result) : review.ConfirmDownloadingAndApprove(owner,before.Result));
        Assert.False(limit ? review.ConfirmPaused(owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,true) :
            review.ConfirmRateLimited(owner,SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,true));
        Assert.False(review.ConfirmRateLimited(owner,SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,true));
    }

    [Theory]
    [InlineData(12,SteamCooperativeOutcome.FewerElevatedWritePolls)]
    [InlineData(40,SteamCooperativeOutcome.NoClearChange)]
    [InlineData(59,SteamCooperativeOutcome.MoreElevatedWritePolls)]
    public async Task WriteOnlyActualWorkerUsesSameDirectionAndPermitsPdhWarmup(int afterElevated,SteamCooperativeOutcome expected)
    {
        var c=new Clock();var source=new WindowsMonitoringService();var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner);
        // 47/59 rather than 48/59 to make the worse-case >=20 percentage point difference explicit.
        var before=await Window(c,0,source,active:false,writeElevated:47);
        Assert.Equal(SteamLatencyDirection.Write,review.PreviewDirection(owner,before.Result));
        Assert.False(review.CanOffer(owner,before.Result with {}));
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner,before.Result));
        Assert.True(review.ConfirmPaused(owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var after=await Window(c,48,source,writeElevated:afterElevated);
        var compared=Attest(review,owner,after.Result);
        Assert.Equal(expected,compared.Outcome);Assert.Equal(SteamLatencyDirection.Write,compared.Direction);
        Assert.Equal(59,compared.BeforeMeasured);Assert.Equal(47,compared.BeforeElevated);
        Assert.Equal(59,compared.AfterMeasured);Assert.Equal(afterElevated,compared.AfterElevated);
        Assert.False(compared.CanAttributePauseEffect);Assert.False(compared.CanAttributeSteamCause);
        Assert.False(compared.CanClaimSharedPhysicalDiskContention);Assert.False(compared.CanClaimFpsBenefit);
        Assert.Null(review.ObserveNext(owner,after.Result));
        Assert.Equal(60,before.Probe.Calls);Assert.Equal(60,after.Probe.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("switched-read")]
    [InlineData("power")]
    public async Task FirstPostPauseWindowDoesNotReplaceMissingWriteEvidenceWithRead(string scenario)
    {
        var c=new Clock();var source=new WindowsMonitoringService();var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner);
        var before=await Window(c,0,source,active:false,writeElevated:48);
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner,before.Result));
        Assert.True(review.ConfirmPaused(owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var after=await Window(c,0,source,onAc:scenario!="power",writeElevated:scenario=="switched-read"?null:12,
            writeMissing:scenario=="missing"?13:1);
        var compared=Assert.IsType<SteamCooperativeComparison>(review.ObserveNext(owner,after.Result));
        Assert.Equal(SteamCooperativeOutcome.Unconfirmed,compared.Outcome);Assert.Null(compared.Direction);
        Assert.Null(compared.AfterMeasured);
        Assert.Null(review.ObserveNext(owner,after.Result));
    }

    [Theory]
    [InlineData(false,0)]
    [InlineData(false,4)]
    [InlineData(true,0)]
    [InlineData(true,4)]
    public async Task QualifiedIdleOrFewActivePollsProduceSeparateActivityReceipt(bool write,int activeSlots)
    {
        var c=new Clock();var source=new WindowsMonitoringService();var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner);
        var before=await Window(c,48,source,active:!write,writeElevated:write?48:null);
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner,before.Result));
        Assert.True(review.ConfirmPaused(owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var after=await Window(c,0,source,active:!write,writeElevated:write?0:null,
            readActiveSlots:activeSlots,writeActiveSlots:activeSlots);
        var result=Attest(review,owner,after.Result);
        Assert.Equal(write?SteamCooperativeOutcome.WriteActivityOnly:SteamCooperativeOutcome.ReadActivityOnly,result.Outcome);
        Assert.Equal(write?SteamLatencyDirection.Write:SteamLatencyDirection.Read,result.Direction);
        Assert.Null(result.BeforeMeasured);Assert.Null(result.BeforeElevated);Assert.Null(result.AfterMeasured);Assert.Null(result.AfterElevated);
        var activity=Assert.IsType<SteamActivityComparison>(result.Activity);
        int known=write?59:60;
        Assert.True(activity.IsQualified);
        Assert.Equal(new SteamActivityWindow(known,known,known),activity.Before);
        Assert.Equal(new SteamActivityWindow(known,activeSlots,activeSlots),activity.After);
        Assert.False(result.CanAttributeSteamCause);Assert.False(result.CanAttributePauseEffect);
        Assert.False(result.CanClaimSharedPhysicalDiskContention);Assert.False(result.CanClaimFpsBenefit);
        Assert.Equal(60,before.Probe.Calls);Assert.Equal(60,after.Probe.Calls);
        Assert.Null(review.ObserveNext(owner,after.Result));
    }

    [Theory]
    [InlineData(false,"missing-activity")]
    [InlineData(false,"missing-latency")]
    [InlineData(false,"invalid-idle")]
    [InlineData(true,"missing-activity")]
    [InlineData(true,"missing-latency")]
    [InlineData(true,"invalid-idle")]
    public async Task IncompleteOrContradictoryOperationContextRemainsUnconfirmed(bool write,string fault)
    {
        var c=new Clock();var source=new WindowsMonitoringService();var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner);
        var before=await Window(c,48,source,active:!write,writeElevated:write?48:null);
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner,before.Result));
        Assert.True(review.ConfirmPaused(owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var after=await Window(c,0,source,active:!write,writeElevated:write?0:null,
            readActiveSlots:4,writeActiveSlots:4,readMissing:fault=="missing-activity"?13:0,writeMissing:fault=="missing-activity"?13:1,
            missingActiveLatency:fault=="missing-latency",invalidIdleLatency:fault=="invalid-idle");
        var result=Assert.IsType<SteamCooperativeComparison>(review.ObserveNext(owner,after.Result));
        Assert.Equal(SteamCooperativeOutcome.Unconfirmed,result.Outcome);
        Assert.Null(result.Activity);Assert.Null(result.AfterMeasured);Assert.Null(result.Direction);
        Assert.Null(review.ObserveNext(owner,after.Result));
    }

    [Fact]
    public async Task WritePreviewRejectsPartialIdleCalmAndDispatchOnlyAndPreservesQualifiedReadPreference()
    {
        var c=new Clock();var source=new WindowsMonitoringService();var owner=new object();
        var review=new SteamCooperativeReview(source,c,owner);
        Assert.False(review.CanOffer(owner,(await Window(c,0,source,active:false,writeElevated:48,writeMissing:13)).Result));
        Assert.False(review.CanOffer(owner,(await Window(c,0,source,active:false,writeElevated:48,writeActive:false)).Result));
        Assert.False(review.CanOffer(owner,(await Window(c,0,source,active:false,writeElevated:0)).Result));
        Assert.False(review.CanOffer(owner,(await Window(c,0,source,active:false,dispatchOnly:true,writeElevated:48)).Result));
        Assert.Equal(SteamLatencyDirection.Read,review.PreviewDirection(owner,(await Window(c,48,source,writeElevated:48)).Result));
    }

    [Fact]
    public async Task ExactProductionSourceClockDomainAndResultCannotBeReplacedByCopiesOrForeignOwner()
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var foreign = new WindowsMonitoringService();
        var owner = new object(); var review = new SteamCooperativeReview(source, c, owner);
        var dispatch = await Window(c, 48, dispatchOnly: true);
        Assert.False(review.CanOffer(owner, dispatch.Result));
        var unstamped = await Window(c, 48);
        Assert.False(review.CanOffer(owner, unstamped.Result)); // genuine worker ledger alone is insufficient
        var fromForeign = await Window(c, 48, foreign);
        Assert.False(review.CanOffer(owner, fromForeign.Result));
        var otherClock = await Window(new Clock(), 48, source);
        Assert.False(review.CanOffer(owner, otherClock.Result));
        var exact = await Window(c, 48, source);
        Assert.False(review.CanOffer(owner, exact.Result with {}));
        Assert.False(review.CanOffer(new object(), exact.Result));
        Assert.Null(review.ConfirmDownloadingAndApprove(owner, exact.Result with {}));
        Assert.Null(review.ConfirmDownloadingAndApprove(new object(), exact.Result));
        Assert.True(review.CanOffer(owner, exact.Result));
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner, exact.Result));
        Assert.False(review.ConfirmPaused(new object(), SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true)); Assert.True(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        c.Advance(TimeSpan.FromSeconds(1)); var after = await Window(c, 12, source);
        Assert.Null(review.ObserveNext(new object(), after.Result));
        Assert.Null(review.ObserveNext(owner, after.Result with {}));
        Assert.Equal(60, exact.Probe.Calls); Assert.Equal(60, after.Probe.Calls);
    }

    [Fact]
    public async Task NoOfferOnCalmUnknownOrExpiredActualSourceWindow()
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var owner = new object();
        var review = new SteamCooperativeReview(source, c, owner);
        Assert.False(review.CanOffer(owner, (await Window(c, 0, source)).Result));
        Assert.False(review.CanOffer(owner, (await Window(c, 48, source, active:false)).Result));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var cancelled = await Window(c, 48, source, cancellationToken:cts.Token);
        Assert.True(cancelled.Result.Cancelled); Assert.Equal(0, cancelled.Probe.Calls);
        Assert.False(review.CanOffer(owner, cancelled.Result));
        var expired = await Window(c, 48, source);
        Assert.True(review.CanOffer(owner, expired.Result));
        c.Advance(TimeSpan.FromMinutes(3));
        Assert.False(review.CanOffer(owner, expired.Result));
        Assert.Null(review.ConfirmDownloadingAndApprove(owner, expired.Result));
        Assert.Equal(60, expired.Probe.Calls);
    }

    [Fact]
    public async Task WindowBeforePauseAndCancelCannotBecomeNextComparisonAndRetireIsFinal()
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var owner = new object();
        var review = new SteamCooperativeReview(source, c, owner);
        var before = await Window(c, 48, source);
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner, before.Result));
        Assert.Null(review.ObserveNext(owner, before.Result)); // no pause confirmed
        // The confirmation happens during an ordinary window, within two minutes from guide.
        // Its entire result is still ineligible because the actual window started earlier.
        c.Advance(TimeSpan.FromSeconds(1)); bool pausedDuringRead = false;
        var prePause = await Window(c, 12, source, onRead: slot =>
        { if (slot == 0) pausedDuringRead = review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true); });
        Assert.True(pausedDuringRead);
        Assert.Null(review.ObserveNext(owner, prePause.Result));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        c.Advance(TimeSpan.FromSeconds(1)); var cancelled = await Window(c, 12, source, cancellationToken:cts.Token);
        Assert.True(cancelled.Result.Cancelled); Assert.Null(review.ObserveNext(owner, cancelled.Result));
        review.Retire();
        c.Advance(TimeSpan.FromSeconds(1)); var after = await Window(c, 12, source);
        Assert.Null(review.ObserveNext(owner, after.Result)); Assert.False(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        Assert.False(review.CanOffer(owner, after.Result)); Assert.Null(review.ConfirmDownloadingAndApprove(owner, after.Result));
        Assert.Equal(60, before.Probe.Calls); Assert.Equal(60, prePause.Probe.Calls); Assert.Equal(0, cancelled.Probe.Calls); Assert.Equal(60, after.Probe.Calls);
    }

    [Fact]
    public async Task OnlyFirstCompletePostConfirmationWindowCanCompareAndChangedPowerFailsClosed()
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var owner = new object();
        var review = new SteamCooperativeReview(source, c, owner);
        var before = await Window(c, 48, source);
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner, before.Result));
        Assert.True(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true)); c.Advance(TimeSpan.FromSeconds(1));
        var changed = await Window(c, 12, source, onAc:false);
        var result = review.ObserveNext(owner, changed.Result);
        Assert.Equal(SteamCooperativeOutcome.Unconfirmed, Assert.IsType<SteamCooperativeComparison>(result).Outcome);
        Assert.Null(result.AfterMeasured);
        c.Advance(TimeSpan.FromSeconds(1)); var later = await Window(c, 12, source);
        Assert.Null(review.ObserveNext(owner, later.Result));
        Assert.Equal(60, before.Probe.Calls); Assert.Equal(60, changed.Probe.Calls); Assert.Equal(60, later.Probe.Calls);
    }


    [Fact]
    public async Task EqualTimestampStartIsNotAfterPauseAndForeignSourceCannotConsumeComparison()
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var foreign = new WindowsMonitoringService(); var owner = new object();
        var review = new SteamCooperativeReview(source, c, owner);
        var before = await Window(c, 48, source);
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner, before.Result));
        Assert.True(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        var equalStart = await Window(c, 12, source); // no clock advance after the confirmation
        Assert.Null(review.ObserveNext(owner, equalStart.Result));
        // A genuine complete foreign-source window cannot stand in for the existing source.
        var foreignWindow = await Window(c, 12, foreign);
        Assert.Null(review.ObserveNext(owner, foreignWindow.Result));
        // The trial is bounded: the two ineligible windows do not extend its budget.
        c.Advance(TimeSpan.FromMinutes(6));
        var late = await Window(c, 12, source);
        var outcome = Assert.IsType<SteamCooperativeComparison>(review.ObserveNext(owner, late.Result));
        Assert.Equal(SteamCooperativeOutcome.Unconfirmed, outcome.Outcome); Assert.Null(outcome.AfterMeasured);
        Assert.Null(review.ObserveNext(owner, late.Result));
        Assert.Equal(60, before.Probe.Calls); Assert.Equal(60,equalStart.Probe.Calls);
        Assert.Equal(60,foreignWindow.Probe.Calls); Assert.Equal(60,late.Probe.Calls);
    }


    [Fact]
    public async Task DeniedProtectedContinuityAndLatePauseAreTerminalWithoutComparison()
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var owner = new object();
        var before = await Window(c, 48, source);
        var review = new SteamCooperativeReview(source, c, owner);
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner, before.Result));
        Assert.False(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, false)); // user cannot attest same workload and required apps
        Assert.False(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        Assert.Null(review.ConfirmDownloadingAndApprove(owner, before.Result));
        var latePause = new SteamCooperativeReview(source, c, owner);
        Assert.NotNull(latePause.ConfirmDownloadingAndApprove(owner, before.Result));
        c.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(1)));
        Assert.False(latePause.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        Assert.False(latePause.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        var next = await Window(c, 12, source);
        Assert.Null(review.ObserveNext(owner, next.Result)); Assert.Null(latePause.ObserveNext(owner, next.Result));
        Assert.False(review.CanOffer(owner, next.Result)); Assert.False(latePause.CanOffer(owner,next.Result));
        Assert.Equal(60, before.Probe.Calls); Assert.Equal(60,next.Probe.Calls);
    }


    [Theory]
    [InlineData(SteamCooperativePauseObservation.Unknown)]
    [InlineData(SteamCooperativePauseObservation.AutomaticPauseOrGameLaunch)]
    [InlineData(SteamCooperativePauseObservation.DownloadCompletedOrPatchPhaseChanged)]
    [InlineData((SteamCooperativePauseObservation)999)]
    public async Task NonManualPauseStateCannotBecomeComparisonEvenWhenSystemReadShareLaterImproves(SteamCooperativePauseObservation observation)
    {
        var c = new Clock(); var source = new WindowsMonitoringService(); var owner = new object();
        var review = new SteamCooperativeReview(source, c, owner);
        var before = await Window(c, 48, source);
        Assert.True(review.CanOffer(owner, before.Result));
        Assert.NotNull(review.ConfirmDownloadingAndApprove(owner, before.Result));
        // Automatic game-launch pause, natural completion or a change to patch/install/copy
        // phase is not an intervention; unknown/undefined is also a terminal refusal.
        Assert.False(review.ConfirmPaused(owner, observation, true));
        Assert.False(review.ConfirmPaused(owner, SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload, true));
        c.Advance(TimeSpan.FromSeconds(1)); var later = await Window(c, 0, source);
        Assert.Null(review.ObserveNext(owner, later.Result)); Assert.Null(review.ObserveNext(owner, later.Result));
        Assert.False(review.CanOffer(owner, later.Result)); Assert.Null(review.ConfirmDownloadingAndApprove(owner, later.Result));
        Assert.Equal(60, before.Probe.Calls); Assert.Equal(60, later.Probe.Calls);
    }

    [Theory]
    [InlineData(false, "unknown")]
    [InlineData(false, "phase-change")]
    [InlineData(false, "resumed")]
    [InlineData(false, "wrong-mode")]
    [InlineData(true, "wrong-mode")]
    [InlineData(true, "workload-changed")]
    [InlineData(true, "late")]
    [InlineData(false, "retired")]
    public async Task ImprovedCountersNeverPublishWithoutExactPostWindowPersistence(bool limit,string scenario)
    {
        var clock=new Clock();var source=new WindowsMonitoringService();var owner=new object();
        var review=new SteamCooperativeReview(source,clock,owner);var before=await Window(clock,48,source);
        Assert.NotNull(limit?review.ConfirmNetworkDownloadingAndApproveLimit(owner,before.Result):review.ConfirmDownloadingAndApprove(owner,before.Result));
        Assert.True(limit?review.ConfirmRateLimited(owner,SteamCooperativeLimitObservation.ManualLowerLimitOfSameContinuingNetworkDownload,true):
            review.ConfirmPaused(owner,SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload,true));
        clock.Advance(TimeSpan.FromSeconds(1));var after=await Window(clock,12,source);
        var pending=Assert.IsType<SteamCooperativeComparison>(review.ObserveNext(owner,after.Result));
        Assert.Equal(SteamCooperativeOutcome.AwaitingPersistence,pending.Outcome);Assert.Null(pending.BeforeMeasured);Assert.Null(pending.AfterMeasured);
        var expected=limit?SteamCooperativePersistenceObservation.SameContinuingNetworkDownloadStayedAtLowerLimit:SteamCooperativePersistenceObservation.SameUnfinishedDownloadStayedManuallyPaused;
        var reported=scenario switch
        {
            "unknown"=>SteamCooperativePersistenceObservation.Unknown,
            "phase-change" or "resumed"=>SteamCooperativePersistenceObservation.ResumedCompletedOrPhaseChanged,
            "wrong-mode"=>limit?SteamCooperativePersistenceObservation.SameUnfinishedDownloadStayedManuallyPaused:SteamCooperativePersistenceObservation.SameContinuingNetworkDownloadStayedAtLowerLimit,
            _=>expected
        };
        if(scenario=="late")clock.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(1)));
        if(scenario=="retired")review.Retire();
        var result=review.ConfirmPersistence(owner,reported,scenario!="workload-changed");
        if(scenario=="retired")Assert.Null(result);
        else { Assert.NotNull(result);Assert.Equal(SteamCooperativeOutcome.Unconfirmed,result.Outcome);Assert.Null(result.AfterMeasured); }
        Assert.Null(review.ConfirmPersistence(owner,expected,true));Assert.Null(review.ObserveNext(owner,after.Result));
        Assert.Equal(60,before.Probe.Calls);Assert.Equal(60,after.Probe.Calls);
    }

}
