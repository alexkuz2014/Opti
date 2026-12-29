using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class HeldBackgroundCpuEvidenceTests
{
    private static readonly ForegroundGame Game = new("cs2",2_000_000_012,11,1,110);
    private static readonly BackgroundFocusProcess Target = new(BackgroundFocusApp.Paint,2_000_000_013,22,1,220);
    private const int Cpus = 8;
    private static HeldCpuBoundary Boundary(BackgroundEfficiency efficiency=BackgroundEfficiency.SystemManaged) => new(Game,Target,efficiency,Cpus);

    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>Ticks;
    }

    private sealed class Port(HeldCpuBoundary? before, HeldCpuBoundary? after, HeldCpuCounters? counters) : IHeldCpuQueryPort
    {
        public List<string> Calls { get; }=[];
        public Action? OnCounters { get; init; }
        public Action? OnAfter { get; init; }
        public HeldCpuBoundary? ReadBoundary()
        {
            if(Calls.Count==0){Calls.Add("before");return before;}
            Calls.Add("after");OnAfter?.Invoke();return after;
        }
        public HeldCpuCounters? ReadCounters(){Calls.Add("counters");OnCounters?.Invoke();return counters;}
    }

    private static HeldBackgroundCpuSample? Sample(HeldCpuReadScope scope,Clock clock,BackgroundEfficiency policy,
        double seconds,long total,long idle,long game,long optional,HeldCpuBoundary? boundary=null)
    {
        clock.Ticks=TimeSpan.FromSeconds(seconds).Ticks;
        var b=boundary??Boundary(policy);
        var port=new Port(b,b,new(total,idle,game,optional));
        return scope.TryRead(stamp=>HeldCpuSampler.Read(port,stamp,clock,clock.GetTimestamp(),b.Game,b.Target,policy));
    }

    [Theory]
    [InlineData(BackgroundEfficiency.SystemManaged)]
    [InlineData(BackgroundEfficiency.EcoQoS)]
    public void SameHeldScopeReadsBeforeCountersAfterWithExactStateAndNoIdentitySerialization(BackgroundEfficiency policy)
    {
        var clock=new Clock { Ticks=TimeSpan.FromSeconds(1).Ticks };
        var scope=new HeldCpuReadScope();
        var port=new Port(Boundary(policy),Boundary(policy),new(900,100,300,200));
        var s=Assert.IsType<HeldBackgroundCpuSample>(scope.TryRead(stamp=>HeldCpuSampler.Read(port,stamp,clock,clock.GetTimestamp(),Game,Target,policy)));
        Assert.Equal(new[]{"before","counters","after"},port.Calls);
        Assert.Equal(Game,s.Game);
        Assert.Equal(Target,s.Target);
        Assert.Equal(policy,s.Efficiency);
        Assert.Equal(Cpus,s.LogicalProcessors);
        Assert.Equal(TimeSpan.FromSeconds(1),s.At);
        Assert.Equal(900,s.TotalTicks);
        Assert.Equal(100,s.IdleTicks);
        Assert.Equal(300,s.GameTicks);
        Assert.Equal(200,s.TargetTicks);
        Assert.Equal("{}",JsonSerializer.Serialize(s));
        Assert.DoesNotContain("cs2",s.ToString());
    }

    [Theory]
    [InlineData("beforeMissing")]
    [InlineData("afterMissing")]
    [InlineData("gameBirth")]
    [InlineData("gameWindow")]
    [InlineData("gameSession")]
    [InlineData("targetBirth")]
    [InlineData("targetWindow")]
    [InlineData("state")]
    [InlineData("capacity")]
    [InlineData("tooManyCpu")]
    [InlineData("counterNegative")]
    [InlineData("counterMissing")]
    [InlineData("counterDelay")]
    [InlineData("boundaryDelay")]
    [InlineData("counterException")]
    public void FailedBoundaryStateIdentityScopeOrTimingCannotProduceSample(string problem)
    {
        var clock=new Clock();
        var scope=new HeldCpuReadScope();
        HeldCpuBoundary? first=Boundary(),last=Boundary();
        HeldCpuCounters? raw=new(900,100,300,200);
        Action? onCounters=null,onAfter=null;
        switch(problem)
        {
            case "beforeMissing":first=null;break;
            case "afterMissing":last=null;break;
            case "gameBirth":last=last.Value with { Game=Game with { CreatedFileTime=99 } };break;
            case "gameWindow":last=last.Value with { Game=Game with { Window=99 } };break;
            case "gameSession":last=last.Value with { Game=Game with { SessionId=9 } };break;
            case "targetBirth":last=last.Value with { Target=Target with { CreatedFileTime=99 } };break;
            case "targetWindow":last=last.Value with { Target=Target with { Window=99 } };break;
            case "state":last=last.Value with { Efficiency=BackgroundEfficiency.EcoQoS };break;
            case "capacity":last=last.Value with { LogicalProcessors=7 };break;
            case "tooManyCpu":first=first.Value with { LogicalProcessors=65 };break;
            case "counterNegative":raw=new(900,-1,300,200);break;
            case "counterMissing":raw=null;break;
            case "counterDelay":onCounters=()=>clock.Ticks+=TimeSpan.FromMilliseconds(101).Ticks;break;
            case "boundaryDelay":onAfter=()=>clock.Ticks+=TimeSpan.FromMilliseconds(101).Ticks;break;
            case "counterException":onCounters=()=>throw new UnauthorizedAccessException();break;
        }
        var port=new Port(first,last,raw){OnCounters=onCounters,OnAfter=onAfter};
        Assert.Null(scope.TryRead(stamp=>HeldCpuSampler.Read(port,stamp,clock,0,Game,Target,BackgroundEfficiency.SystemManaged)));
        if(problem is "beforeMissing" or "tooManyCpu")Assert.Equal(new[]{"before"},port.Calls);
    }

    [Fact]
    public void PolicyUnknownAndInitialReadOverBudgetDoNotCallNativePort()
    {
        var clock=new Clock { Ticks=TimeSpan.FromMilliseconds(101).Ticks };
        var port=new Port(Boundary(),Boundary(),new(900,100,300,200));
        var scope=new HeldCpuReadScope();
        Assert.Null(scope.TryRead(stamp=>HeldCpuSampler.Read(port,stamp,clock,0,Game,Target,BackgroundEfficiency.SystemManaged)));
        Assert.Null(scope.TryRead(stamp=>HeldCpuSampler.Read(port,stamp,clock,clock.GetTimestamp(),Game,Target,BackgroundEfficiency.Unknown)));
        Assert.Empty(port.Calls);
    }

    [Fact]
    public async Task OverlappingReadOnSameHeldScopeIsRefusedUntilActualCompletion()
    {
        var scope=new HeldCpuReadScope();
        var clock=new Clock();
        using var release=new ManualResetEventSlim();
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPort=new Port(Boundary(),Boundary(),new(900,100,300,200))
        { OnCounters=()=>{started.TrySetResult();release.Wait();} };
        var task=Task.Run(()=>scope.TryRead(stamp=>HeldCpuSampler.Read(firstPort,stamp,clock,0,Game,Target,BackgroundEfficiency.SystemManaged)));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var other=new Port(Boundary(),Boundary(),new(900,100,300,200));
            Assert.Null(scope.TryRead(stamp=>HeldCpuSampler.Read(other,stamp,clock,0,Game,Target,BackgroundEfficiency.SystemManaged)));
            Assert.Empty(other.Calls);
            clock.Ticks=TimeSpan.FromMilliseconds(101).Ticks;
        }
        finally { release.Set(); }
        Assert.Null(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        var fresh=Sample(scope,clock,BackgroundEfficiency.SystemManaged,1,900,100,300,200);
        Assert.NotNull(fresh);
    }

    [Fact]
    public void DescriptivePairUsesSameHeldScopeAndStateSpecificDisjointCpuEndpointsOnly()
    {
        var c=new Clock();var scope=new HeldCpuReadScope();
        // Five seconds × eight logical CPUs = 400,000,000 system CPU ticks.
        var a=Sample(scope,c,BackgroundEfficiency.SystemManaged,1,1_000_000_000,100_000_000,200_000_000,100_000_000);
        var b=Sample(scope,c,BackgroundEfficiency.SystemManaged,6,1_400_000_000,120_000_000,360_000_000,180_000_000);
        var d=Sample(scope,c,BackgroundEfficiency.EcoQoS,8,1_560_000_000,130_000_000,424_000_000,190_000_000);
        var e=Sample(scope,c,BackgroundEfficiency.EcoQoS,13,1_960_000_000,160_000_000,604_000_000,230_000_000);
        var result=HeldBackgroundCpuComparison.Review(a,b,d,e);
        Assert.Equal(HeldCpuComparisonState.ObservedEndpointDeltas,result.State);
        Assert.Equal(BrainGameEligibilityRole.Paint,result.Role);
        Assert.Equal(95,result.Before!.SystemBusyPercent);
        Assert.Equal(40,result.Before.GameShareOfTotalCpuPercent);
        Assert.Equal(20,result.Before.OptionalShareOfTotalCpuPercent);
        Assert.Equal(92.5,result.After!.SystemBusyPercent);
        Assert.Equal(45,result.After.GameShareOfTotalCpuPercent);
        Assert.Equal(10,result.After.OptionalShareOfTotalCpuPercent);
        Assert.False(result.ContinuousForegroundActivityProven);
        Assert.False(result.ProtectedWorkloadQualityKnown);
        Assert.False(result.CanClaimPerformanceEffect);
        Assert.False(result.CanAuthorizeAction);
        Assert.DoesNotContain("cs2",JsonSerializer.Serialize(result),StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2000000013",JsonSerializer.Serialize(result));
    }

    [Fact]
    public void EvenSameScopeAndPlausibleCountersDoNotTreatAnUnrecognizedForegroundNameAsAcceptedGame()
    {
        var c=new Clock();var scope=new HeldCpuReadScope();
        var unknown=Game with { Name="chrome" };
        var original=Boundary() with { Game=unknown };
        var modified=original with { Efficiency=BackgroundEfficiency.EcoQoS };
        var a=Sample(scope,c,BackgroundEfficiency.SystemManaged,1,1_000_000_000,100_000_000,200_000_000,100_000_000,original);
        var b=Sample(scope,c,BackgroundEfficiency.SystemManaged,6,1_400_000_000,120_000_000,360_000_000,180_000_000,original);
        var d=Sample(scope,c,BackgroundEfficiency.EcoQoS,8,1_560_000_000,130_000_000,424_000_000,190_000_000,modified);
        var e=Sample(scope,c,BackgroundEfficiency.EcoQoS,13,1_960_000_000,160_000_000,604_000_000,230_000_000,modified);
        Assert.NotNull(a); // source only reads the exact current foreground identity, not name-based action authority
        Assert.Equal(HeldCpuComparisonState.Unknown,HeldBackgroundCpuComparison.Review(a,b,d,e).State);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("otherHeldLease")]
    [InlineData("otherClock")]
    [InlineData("otherTarget")]
    [InlineData("gameReuse")]
    [InlineData("capacity")]
    [InlineData("sameState")]
    [InlineData("overlap")]
    [InlineData("longGap")]
    [InlineData("mismatch")]
    [InlineData("counterReset")]
    [InlineData("gapReset")]
    [InlineData("wrongDenominator")]
    [InlineData("zeroOptional")]
    [InlineData("zeroGame")]
    [InlineData("impossibleShares")]
    public void MissingDifferentOverlappingResetOrInactivePairNeverReturnsRelief(string problem)
    {
        var c=new Clock();var scope=new HeldCpuReadScope();
        var a=Sample(scope,c,BackgroundEfficiency.SystemManaged,1,1_000_000_000,100_000_000,200_000_000,100_000_000);
        var b=Sample(scope,c,BackgroundEfficiency.SystemManaged,6,1_400_000_000,120_000_000,360_000_000,180_000_000);
        var afterScope=problem=="otherHeldLease"?new HeldCpuReadScope():scope;
        var afterClock=problem=="otherClock"?new Clock():c;
        var afterPolicy=problem=="sameState"?BackgroundEfficiency.SystemManaged:BackgroundEfficiency.EcoQoS;
        var boundary=Boundary(afterPolicy);
        if(problem=="otherTarget")boundary=boundary with { Target=Target with { CreatedFileTime=555 } };
        if(problem=="gameReuse")boundary=boundary with { Game=Game with { CreatedFileTime=555 } };
        if(problem=="capacity")boundary=boundary with { LogicalProcessors=7 };
        double startAt=problem=="overlap"?5:problem=="longGap"?18:8;
        double endAt=startAt+(problem=="mismatch"?6:5);
        var d=Sample(afterScope,afterClock,afterPolicy,startAt,1_560_000_000,130_000_000,424_000_000,
            problem=="gapReset"?150_000_000:190_000_000,boundary);
        var e=Sample(afterScope,afterClock,afterPolicy,endAt,problem=="wrongDenominator"?1_600_000_000:1_960_000_000,
            160_000_000,problem=="zeroGame"?424_000_000:problem=="impossibleShares"?900_000_000:604_000_000,
            problem=="counterReset"?100_000_000:problem=="zeroOptional"?190_000_000:230_000_000,boundary);
        var r=HeldBackgroundCpuComparison.Review(a,b,d,problem=="missing"?null:e);
        Assert.Equal(HeldCpuComparisonState.Unknown,r.State);
        Assert.Null(r.Role);
        Assert.Null(r.Before);
        Assert.Null(r.After);
        Assert.False(r.CanAuthorizeAction);
        Assert.False(r.CanClaimPerformanceEffect);
    }
}
