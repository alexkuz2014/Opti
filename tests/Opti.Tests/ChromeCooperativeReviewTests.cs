using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class ChromeCooperativeReviewTests
{
    private sealed class Clock:TimeProvider
    {
        private long ticks;
        internal long Frequency=TimeSpan.TicksPerSecond,WallOffset;
        public override long TimestampFrequency=>Frequency;
        public override long GetTimestamp()=>Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow()=>new DateTimeOffset(2031,5,6,9,0,0,TimeSpan.Zero).AddTicks(GetTimestamp()+WallOffset);
        internal void Advance(TimeSpan by)=>Interlocked.Add(ref ticks,by.Ticks);
        internal Task Delay(TimeSpan by,CancellationToken token){token.ThrowIfCancellationRequested();Advance(by);return Task.CompletedTask;}
    }
    private sealed class Probe(Clock clock,int pressure,bool ac,bool missing,Func<int,bool>? pattern=null,Func<int,double?>? pages=null,int? delayed=null):IMonitoringProbe
    {
        internal int Calls;
        public MonitoringSample Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();clock.Advance(TimeSpan.FromMilliseconds(20));int i=Calls++;
            if(i==delayed) clock.Advance(TimeSpan.FromSeconds(11));
            bool high=pattern?.Invoke(i)??i<pressure;
            var s=MonitoringSample.Unknown();s.PowerSource=ac?PowerSourceReading.Ac:PowerSourceReading.Battery;
            s[MonitoringMetric.CpuPercent]=MetricReading.Valid(40);
            s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(high?95:55);
            s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(high?90:50);
            if(!missing||i!=10)s[MonitoringMetric.MemoryAvailableMiB]=MetricReading.Valid(high?1024:8192);
            if(pages?.Invoke(i) is double input)s[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(input);
            return s;
        }
        public void Dispose(){}
    }
    private static async Task<(MonitoringResult Result,int Calls)> Window(Clock clock,WindowsMonitoringService source,int pressure,bool ac=true,bool missing=false,
        Func<int,bool>? pattern=null,Func<int,double?>? pages=null,int? delayed=null)
    {
        var p=new Probe(clock,pressure,ac,missing,pattern,pages,delayed);
        var released=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker=new MonitoringWorker(p,()=>released.SetResult(),clock);
        try
        {
            var result=await source.RunOrdinaryCoreAsync(worker,MonitoringDuration.Minutes5,null,CancellationToken.None,clock.Delay);
            if(delayed is null) Assert.Equal(60,p.Calls);
            else Assert.True(result.SkippedSamples>0);
            return(result,p.Calls);
        }
        finally{worker.Finish();await released.Task.WaitAsync(TimeSpan.FromSeconds(5));}
    }

    [Fact]
    public async Task GenuineWindowsWorkerFixtureSuppliesOnlyTemporalWholeSystemComparison()
    {
        var c=new Clock();var source=new WindowsMonitoringService();object owner=new();
        var r=new ChromeCooperativeReview(source,c,owner);
        var (before,bc)=await Window(c,source,48);
        Assert.True(r.CanOffer(owner,before));
        Assert.False(r.ConfirmOwnChoice(owner,ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites,true));
        var guide=Assert.IsType<ChromeCooperativeGuide>(r.ConfirmChromeAndApprove(owner,before,true));
        Assert.Equal("https://support.google.com/chrome/answer/12929150",guide.OfficialSupport.AbsoluteUri);
        Assert.Contains("Сохраните незавершённую работу",guide.Instructions);
        Assert.Contains("могут перезагрузиться",guide.Instructions);
        Assert.Contains("OBS, RustDesk, Spotify",guide.Instructions);
        Assert.True(r.ConfirmOwnChoice(owner,ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites,true));
        Assert.Null(r.ObserveNext(owner,before));
        c.Advance(TimeSpan.FromSeconds(1));
        var (after,ac)=await Window(c,source,0);
        var comparison=Assert.IsType<ChromeCooperativeComparison>(r.ObserveNext(owner,after));
        Assert.True(comparison.Comparable);
        Assert.Equal(ChromeCooperativeOfferKind.SustainedPressure,comparison.Kind);
        Assert.Equal(48,comparison.Before!.PressurePolls);Assert.Equal(0,comparison.After!.PressurePolls);
        Assert.Equal(1024,comparison.Before.MinimumAvailableMiB);Assert.Equal(8192,comparison.After.MinimumAvailableMiB);
        Assert.Equal(82,comparison.Before.AverageCommitPercent);Assert.Equal(50,comparison.After.AverageCommitPercent);
        Assert.False(comparison.CanAttributeBrowserCause);Assert.False(comparison.CanAttributeSettingEffect);
        Assert.False(comparison.CanVerifyChromeSetting);Assert.False(comparison.CanClaimBrowserMemorySaved);
        Assert.False(comparison.CanClaimProtectedQualityMeasured);Assert.False(comparison.CanClaimFpsBenefit);
        Assert.Null(r.ObserveNext(owner,after));Assert.Equal(120,bc+ac);
    }

    private static bool TwoRuns(int i)=>i is >=5 and <=7 or >=20 and <=22;
    private static double? KnownPages(int i)=>i==0 ? null : TwoRuns(i) ? 250 : 0;

    [Theory]
    [InlineData("known")]
    [InlineData("unknown-after")]
    public async Task RepeatedPageInputEpisodeUsesSameExactCoveredMetricAfterChoice(string scenario)
    {
        var c=new Clock();var source=new WindowsMonitoringService();object owner=new();
        var r=new ChromeCooperativeReview(source,c,owner);
        var (before,bc)=await Window(c,source,0,pattern:TwoRuns,pages:KnownPages);
        Assert.Equal(ChromeCooperativeOfferKind.RepeatedPressurePageInput,r.PreviewOffer(owner,before));
        Assert.False(r.CanOffer(owner,before with {}));
        Assert.NotNull(r.ConfirmChromeAndApprove(owner,before,true));
        Assert.True(r.ConfirmOwnChoice(owner,ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var (after,ac)=await Window(c,source,0,pattern:i=>i is >=5 and <=7,
            pages:i=>i==0 || scenario=="unknown-after" && i==19 ? null : i is >=5 and <=7 ? 250 : 0);
        var comparison=Assert.IsType<ChromeCooperativeComparison>(r.ObserveNext(owner,after));
        if(scenario=="known")
        {
            Assert.True(comparison.Comparable);Assert.Equal(ChromeCooperativeOfferKind.RepeatedPressurePageInput,comparison.Kind);
            Assert.Equal(6,comparison.Before!.PressurePolls);Assert.Equal(3,comparison.After!.PressurePolls);
            Assert.Equal(new ChromePageBurstWindow(2,6,59),comparison.Before.PageBursts);
            Assert.Equal(new ChromePageBurstWindow(1,3,59),comparison.After.PageBursts);
        }
        else { Assert.False(comparison.Comparable);Assert.Null(comparison.Before);Assert.Null(comparison.After); }
        Assert.False(comparison.CanAttributeBrowserCause);Assert.False(comparison.CanAttributeSettingEffect);Assert.False(comparison.CanClaimFpsBenefit);
        Assert.Null(r.ObserveNext(owner,after));Assert.Equal(120,bc+ac);
    }

    [Theory]
    [InlineData("single-run")]
    [InlineData("isolated")]
    [InlineData("no-page-input")]
    [InlineData("unknown-separator")]
    [InlineData("unknown-unrelated")]
    [InlineData("actual-gap")]
    public async Task BurstAlternativeRequiresSeparatedAdjacentKnownRunsAndNoUnknownCoverage(string scenario)
    {
        var c=new Clock();var source=new WindowsMonitoringService();object owner=new();var r=new ChromeCooperativeReview(source,c,owner);
        bool High(int i)=>scenario=="single-run" ? i is >=5 and <=10
            : scenario=="isolated" ? i is 5 or 7 or 9 or 20 or 22 or 24 : TwoRuns(i);
        double? Pages(int i)=>i==0 || scenario=="unknown-separator" && i==8 || scenario=="unknown-unrelated" && i==50
            ? null : scenario!="no-page-input" && High(i) ? 250 : 0;
        var (window,_)=await Window(c,source,0,pattern:High,pages:Pages,delayed:scenario=="actual-gap"?6:null);
        Assert.Null(r.PreviewOffer(owner,window));
        Assert.False(r.CanOffer(owner,window));
        Assert.Null(r.ConfirmChromeAndApprove(owner,window,true));
    }

    [Fact]
    public async Task ForeignSourceCopyInvalidMetricsOrCalmWindowNeverOffers()
    {
        var c=new Clock();var source=new WindowsMonitoringService();object owner=new();
        var r=new ChromeCooperativeReview(source,c,owner);
        var (foreign,_)=await Window(c,source:new WindowsMonitoringService(),pressure:48);
        Assert.False(r.CanOffer(owner,foreign));
        var (calm,_2)=await Window(c,source,23);
        Assert.False(r.CanOffer(owner,calm));
        var (missing,_3)=await Window(c,source,48,missing:true);
        Assert.False(r.CanOffer(owner,missing));
        var (exact,_4)=await Window(c,source,48);
        Assert.False(r.CanOffer(owner,exact with {}));
        Assert.False(r.CanOffer(new object(),exact));
        Assert.True(r.CanOffer(owner,exact));
    }

    [Theory]
    [InlineData(0,true)]
    [InlineData(2,true)]
    [InlineData(1,false)]
    public async Task NoAttestedManualChoiceOrChangedWorkloadIsTerminal(int choice,bool same)
    {
        var c=new Clock();var source=new WindowsMonitoringService();object owner=new();
        var r=new ChromeCooperativeReview(source,c,owner);
        var (before,_)=await Window(c,source,48);
        Assert.NotNull(r.ConfirmChromeAndApprove(owner,before,true));
        Assert.False(r.ConfirmOwnChoice(owner,(ChromeCooperativeChoice)choice,same));
        Assert.False(r.ConfirmOwnChoice(owner,ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var (after,_2)=await Window(c,source,0);
        Assert.Null(r.ObserveNext(owner,after));
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,true)]
    public async Task FirstEligibleWindowWithChangedPowerOrMissingMetricIsUnconfirmed(bool ac,bool missing)
    {
        var c=new Clock();var source=new WindowsMonitoringService();object owner=new();
        var r=new ChromeCooperativeReview(source,c,owner);
        var (before,_)=await Window(c,source,48);
        Assert.NotNull(r.ConfirmChromeAndApprove(owner,before,true));
        Assert.True(r.ConfirmOwnChoice(owner,ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites,true));
        c.Advance(TimeSpan.FromSeconds(1));
        var (after,_2)=await Window(c,source,0,ac,missing);
        var receipt=Assert.IsType<ChromeCooperativeComparison>(r.ObserveNext(owner,after));
        Assert.False(receipt.Comparable);
        Assert.Null(receipt.Before);Assert.Null(receipt.After);Assert.Null(r.ObserveNext(owner,after));
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("frequency")]
    [InlineData("wall")]
    public async Task ClockOrExpiryFailureCannotMintGuide(string change)
    {
        var c=new Clock();var source=new WindowsMonitoringService();object owner=new();
        var r=new ChromeCooperativeReview(source,c,owner);
        var (before,_)=await Window(c,source,48);
        Assert.True(r.CanOffer(owner,before));
        if(change=="expiry")c.Advance(TimeSpan.FromMinutes(3));
        if(change=="frequency")c.Frequency*=2;
        if(change=="wall")c.WallOffset+=TimeSpan.FromSeconds(10).Ticks;
        Assert.Null(r.ConfirmChromeAndApprove(owner,before,true));
        Assert.False(r.ConfirmOwnChoice(owner,ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites,true));
    }
}
