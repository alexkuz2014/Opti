using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class PassiveLatencySteamReviewTests
{
    private sealed class Clock(DateTimeOffset epoch) : TimeProvider
    {
        private long _ticks;
        internal long Frequency=TimeSpan.TicksPerSecond, WallOffset;
        public override long TimestampFrequency => Frequency;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => epoch.AddTicks(GetTimestamp()+WallOffset);
        internal void Advance(TimeSpan by)=>Interlocked.Add(ref _ticks,by.Ticks);
        internal Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }
    private sealed record WindowRead(MonitoringResult Result, MonitoringReadDomain Domain);
    private sealed class Probe(Clock clock,int elevated,bool onAc,bool active): IMonitoringProbe
    {
        internal int Calls;
        public MonitoringSample Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); clock.Advance(TimeSpan.FromMilliseconds(20)); int slot=Calls++;
            var sample=MonitoringSample.Unknown();
            sample.PowerSource=onAc?PowerSourceReading.Ac:PowerSourceReading.Battery;
            sample[MonitoringMetric.CpuPercent]=MetricReading.Valid(40);
            sample[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(50);
            sample[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(50);
            sample[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(0);
            sample[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(active?10:0);
            if(active) sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(slot<elevated?40:5);
            return sample;
        }
        public void Dispose() { }
    }
    private static async Task<WindowRead> Window(Clock clock, int elevated, bool onAc=true, bool active=true, bool actualWorker=true)
    {
        var probe=new Probe(clock,elevated,onAc,active);
        if(!actualWorker)
        {
            var domain=new MonitoringReadDomain(clock);
            var dispatchOnly=await new MonitoringRunner(clock,clock.Delay,readDomain:domain).RunAsync(MonitoringDuration.Minutes5,
                ()=>Task.FromResult(probe.Read(default)),null,default);
            Assert.Equal(60,probe.Calls);probe.Dispose();return new(dispatchOnly,domain);
        }
        var released=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker=new MonitoringWorker(probe,()=>released.SetResult(),clock);
        try
        {
            var result=await new MonitoringRunner(clock,clock.Delay,readDomain:worker.ReadDomain).RunAsync(MonitoringDuration.Minutes5,
                worker.TryStart,null,default);
            Assert.Equal(60,probe.Calls);return new(result,worker.ReadDomain);
        }
        finally { worker.Finish(); await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    private static PassiveLatencySteamReview.OfferToken? Offer(PassiveLatencySteamReview review,object owner,WindowRead window,
        PassiveLatencySteamState state=PassiveLatencySteamState.DownloadingDuringGame,bool same=true)=>review.Offer(owner,window.Result,window.Domain,state,same);
    private static PassiveLatencySteamComparison Verify(PassiveLatencySteamReview review,object owner,PassiveLatencySteamReview.OfferToken token,
        WindowRead window,PassiveLatencySteamState state=PassiveLatencySteamState.ManualPauseOfSameUnfinishedDownload,bool same=true,bool protectedApps=true)=>
        review.Verify(owner,token,window.Result,window.Domain,state,same,protectedApps);
    private static Clock NewClock()=>new(new DateTimeOffset(2031,5,6,9,0,0,TimeSpan.Zero));

    [Fact]
    public async Task ActualPassiveReceiptsAndUserConfirmedClientStateOfferOneOfficialCooperativeAction()
    {
        var c=NewClock(); var owner=new object(); var review=new PassiveLatencySteamReview(c,owner);
        var before=await Window(c,48);
        Assert.Null(Offer(review,owner,before,PassiveLatencySteamState.Unknown,true));
        Assert.Null(Offer(review,new object(),before));
        Assert.Null(Offer(review,owner,before,same:false));
        var offer=Assert.IsType<PassiveLatencySteamReview.OfferToken>(Offer(review,owner,before));
        Assert.Equal(60,offer.Measured); Assert.Equal(48,offer.Elevated);
        Assert.Null(review.Approve(owner,offer with {},true,PassiveLatencySteamState.DownloadingDuringGame));
        var guidance=Assert.IsType<PassiveLatencySteamGuidance>(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
        Assert.Equal("https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C",guidance.OfficialSupport.AbsoluteUri);
        Assert.Contains("Opti самостоятельно ничего не меняет",guidance.Instructions);
        Assert.Contains("RustDesk, Spotify и OBS",guidance.Instructions);
        Assert.Contains("вручную", guidance.Instructions);
        Assert.Contains("ту же незавершённую загрузку", guidance.Instructions);
        Assert.Contains("установке, копированию либо другой фазе", guidance.Instructions);
        Assert.Null(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
        var after=await Window(c,12);
        var outcome=Verify(review,owner,offer,after);
        Assert.Equal(PassiveLatencySteamOutcome.FewerElevatedReadPolls,outcome.Outcome);
        Assert.Equal(60,outcome.AfterMeasured); Assert.Equal(12,outcome.AfterElevated);
        Assert.False(outcome.CanAttributeSteamCause); Assert.False(outcome.CanClaimFpsBenefit); Assert.False(outcome.CanClaimProtectedQualityMeasured);
        // These are actual managed worker aggregate observations, not app or physical disk data.
        Assert.False(outcome.CanAttributePauseEffect); Assert.False(outcome.CanClaimSharedPhysicalDiskContention);
        var detached=System.Text.Json.JsonSerializer.Serialize(outcome);
        Assert.DoesNotContain("DiskId",detached,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DiskName",detached,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SamePhysicalDisk",detached,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DifferentPhysicalDisk",detached,StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PassiveLatencySteamOutcome.Unconfirmed,Verify(review,owner,offer,after).Outcome);
    }

    [Theory]
    [InlineData(true,false,true,true)] // power changed
    [InlineData(true,true,false,true)] // client pause not confirmed
    [InlineData(true,true,true,false)] // protected app continuity not reported
    public async Task UnknownOrIncomparablePostStateCannotClaimChange(bool active,bool ac,bool paused,bool protectedApps)
    {
        var c=NewClock();var owner=new object();var review=new PassiveLatencySteamReview(c,owner);
        var initial=await Window(c,48);
        var offer=Offer(review,owner,initial)!;
        Assert.NotNull(offer); Assert.NotNull(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
        var after=await Window(c,0,ac,active);
        var result=Verify(review,owner,offer,after,paused?PassiveLatencySteamState.ManualPauseOfSameUnfinishedDownload:PassiveLatencySteamState.Unknown,true,protectedApps);
        Assert.Equal(PassiveLatencySteamOutcome.Unconfirmed,result.Outcome); Assert.Null(result.AfterMeasured);
    }

    [Fact]
    public async Task QualifiedIdleReadWindowReportsActivityOnlyNotZeroLatency()
    {
        var c=NewClock();var owner=new object();var review=new PassiveLatencySteamReview(c,owner);
        var before=await Window(c,48);var offer=Assert.IsType<PassiveLatencySteamReview.OfferToken>(Offer(review,owner,before));
        Assert.NotNull(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
        var after=await Window(c,0,active:false);
        var result=Verify(review,owner,offer,after);
        Assert.Equal(PassiveLatencySteamOutcome.ReadActivityOnly,result.Outcome);
        Assert.Equal(SteamLatencyDirection.Read,result.Direction);
        Assert.Null(result.BeforeMeasured);Assert.Null(result.BeforeElevated);Assert.Null(result.AfterMeasured);Assert.Null(result.AfterElevated);
        var activity=Assert.IsType<SteamActivityComparison>(result.Activity);
        Assert.True(activity.IsQualified);
        Assert.Equal(new SteamActivityWindow(60,60,60),activity.Before);
        Assert.Equal(new SteamActivityWindow(60,0,0),activity.After);
        Assert.False(result.CanAttributePauseEffect);Assert.False(result.CanClaimSharedPhysicalDiskContention);
        Assert.Equal(PassiveLatencySteamOutcome.Unconfirmed,Verify(review,owner,offer,after).Outcome);
    }

    [Fact]
    public async Task CalmOrMissingReadEvidenceAndDeclinedActionCannotOfferOrApprove()
    {
        var c=NewClock();var owner=new object();var review=new PassiveLatencySteamReview(c,owner);
        Assert.Null(Offer(review,owner,await Window(c,0)));
        Assert.Null(Offer(review,owner,await Window(c,48,active:false)));
        var baseline=await Window(c,48); var offer=Offer(review,owner,baseline)!;
        Assert.NotNull(offer); Assert.Null(review.Approve(owner,offer,false,PassiveLatencySteamState.DownloadingDuringGame));
        Assert.Null(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
    }
    [Fact]
    public async Task CopiedDispatchOnlyAndWrongDomainResultsCannotOffer()
    {
        var c=NewClock();var owner=new object();var review=new PassiveLatencySteamReview(c,owner);
        Assert.Null(Offer(review,owner,await Window(c,48,actualWorker:false)));
        var exact=await Window(c,48);
        Assert.Null(Offer(review,owner,exact with { Result=exact.Result with {} }));
        Assert.Null(Offer(review,owner,exact with { Domain=new MonitoringReadDomain(c) }));
        Assert.NotNull(Offer(review,owner,exact));
    }

    [Theory]
    [InlineData(0)] // wall-only jump
    [InlineData(1)] // monotonic and wall regression
    [InlineData(2)] // frequency change
    [InlineData(3)] // ordinary expiry
    public async Task InvalidClockOrExpiryAfterOfferIsTerminal(int fault)
    {
        var c=NewClock();var owner=new object();var review=new PassiveLatencySteamReview(c,owner);
        var offer=Offer(review,owner,await Window(c,48))!; Assert.NotNull(offer);
        if(fault==0)c.WallOffset=TimeSpan.FromSeconds(3).Ticks;
        if(fault==1)c.Advance(TimeSpan.FromSeconds(-1));
        if(fault==2)c.Frequency*=2;
        if(fault==3)c.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
        c.WallOffset=0;c.Frequency=TimeSpan.TicksPerSecond;
        if(fault==1)c.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostApprovalClockDivergenceOrCopiedAfterReceiptIsUnconfirmed(bool copied)
    {
        var c=NewClock();var owner=new object();var review=new PassiveLatencySteamReview(c,owner);
        var offer=Offer(review,owner,await Window(c,48))!; Assert.NotNull(offer);
        Assert.NotNull(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
        var exact=await Window(c,12);
        var supplied=copied?exact with { Result=exact.Result with {} }:exact;
        if(!copied)c.WallOffset=TimeSpan.FromSeconds(3).Ticks;
        Assert.Equal(PassiveLatencySteamOutcome.Unconfirmed,Verify(review,owner,offer,supplied).Outcome);
        c.WallOffset=0;
        Assert.Equal(PassiveLatencySteamOutcome.Unconfirmed,Verify(review,owner,offer,exact).Outcome);
    }


    [Theory]
    [InlineData(0)] // unknown human outcome
    [InlineData(1)] // auto/game-launch pause
    [InlineData(2)] // natural completion or changed patch/install/copy phase
    [InlineData(3)] // invalid enum
    public async Task NonManualOrUnknownPauseNeverYieldsEffectEvenWithLowerMeasuredShare(int fault)
    {
        var c=NewClock();var owner=new object();var review=new PassiveLatencySteamReview(c,owner);
        var before=await Window(c,48); var offer=Offer(review,owner,before)!;
        Assert.NotNull(offer); Assert.NotNull(review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame));
        var later=await Window(c,0);
        var state=fault switch
        {
            0 => PassiveLatencySteamState.Unknown,
            1 => PassiveLatencySteamState.AutomaticPauseOrGameLaunch,
            2 => PassiveLatencySteamState.DownloadCompletedOrPatchPhaseChanged,
            _ => (PassiveLatencySteamState)999,
        };
        var result=Verify(review,owner,offer,later,state);
        Assert.Equal(PassiveLatencySteamOutcome.Unconfirmed,result.Outcome);
        Assert.Null(result.BeforeMeasured); Assert.Null(result.BeforeElevated);
        Assert.Null(result.AfterMeasured); Assert.Null(result.AfterElevated);
        Assert.False(result.CanAttributePauseEffect); Assert.False(result.CanClaimSharedPhysicalDiskContention);
        Assert.Equal(PassiveLatencySteamOutcome.Unconfirmed,Verify(review,owner,offer,later).Outcome);
    }

}
