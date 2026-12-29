using System.Text.Json;
using Opti.Native;

namespace Opti.Tests;

public sealed class IdleProcessAttributionTests
{
    private const long MiB=1024L*1024;
    private sealed class Clock:TimeProvider
    {
        private long _ticks;
        private readonly DateTimeOffset _start=new(2026,12,29,0,0,0,TimeSpan.Zero);
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_ticks;
        public override DateTimeOffset GetUtcNow()=>_start.AddTicks(_ticks);
        internal void Advance(TimeSpan span)=>_ticks+=span.Ticks;
        internal Task Delay(TimeSpan span,CancellationToken token){token.ThrowIfCancellationRequested();Advance(span);return Task.CompletedTask;}
    }
    private sealed class Handle(Clock clock,int pid,long birth,IdleProcessImageHint? image,Func<int,WorkloadCounters> counters):IIdleProcessReadHandle
    {
        private int _reads,_identities,_images;
        internal Func<int,WorkloadIdentity>? IdentityFixture;
        internal Func<int,IdleProcessImageHint?>? ImageFixture;
        internal bool Disposed;
        public WorkloadIdentity ReadIdentity()=>IdentityFixture?.Invoke(++_identities)??new(new(pid,birth),WorkloadPairOutcome.Paired);
        public IdleProcessImageHint? ReadImageHint()=>ImageFixture?.Invoke(++_images)??image;
        public WorkloadCounters ReadCounters(){clock.Advance(TimeSpan.FromMilliseconds(1));return counters(++_reads);}
        public void Dispose()=>Disposed=true;
    }
    private sealed class Source(Clock clock,IReadOnlyList<IdleProcessCandidate> candidates):IIdleProcessSource
    {
        internal Func<int,Handle?>? Fixture;
        internal List<int> Opened=[];
        internal List<Handle> Handles=[];
        internal int? FirstLogical=4,SecondLogical=4;
        private int _logicalReads;
        internal bool Limit,Complete=true;
        private long _birth;
        public IdleProcessEnumeration Enumerate(long before,Func<bool> stop){_birth=before-1;return new(true,Complete,Limit,before,candidates);}
        public int? ReadLogicalProcessorCount()=>++_logicalReads==1?FirstLogical:SecondLogical;
        public IdleProcessOpened Open(int pid)
        {
            Opened.Add(pid);
            var h=Fixture is not null?Fixture(pid):new Handle(clock,pid,_birth,new(candidates.First(c=>c.Pid==pid).SafeSnapshotBasename,IdleProcessPathCategory.ProgramFilesText),n=>Counter(pid,n));
            if(h is null)return new(null,WorkloadPairOutcome.AccessDenied);
            Handles.Add(h);return new(h,WorkloadPairOutcome.Paired);
        }
        internal Handle Make(int pid,string? name,Func<int,WorkloadCounters> counters,IdleProcessPathCategory category=IdleProcessPathCategory.ProgramFilesText)=>new(clock,pid,_birth,new(name,category),counters);
    }
    private static WorkloadCounters Counter(int pid,int read)=>new(new(read*100_000L+pid*100L,read*100_000L),new((ulong)(read*1000L+pid),(ulong)(read*2000L),null),new(pid*MiB+read*MiB,pid*2*MiB+read*MiB,pid*3*MiB+read*MiB));
    private static Task<IdleProcessAttributionEvidence> Run(Source source,Clock clock,CancellationToken token=default)=>IdleProcessAttributionCollector.ReadAsync(source,clock,clock.Delay,token);

    [Fact]
    public async Task PairedRankedRowsExposeOnlyLocalNames_SeparateMemoryAndIo_UnknownSigner()
    {
        var clock=new Clock();var source=new Source(clock,[new(1,"chrome.exe"),new(2,"my-private-helper.exe"),new(3,"tiworker.exe")]);
        var evidence=await Run(source,clock);
        Assert.Equal(WorkloadResourceState.CompleteInitialCohort,evidence.State);
        Assert.Equal(3,evidence.Coverage!.PairedProcesses);Assert.Equal(3,evidence.Coverage.CpuCovered);
        Assert.Equal(3,evidence.Coverage.PrivateCommitCovered);Assert.Equal(3,evidence.Coverage.PrivateResidentCovered);Assert.Equal(3,evidence.Coverage.BothTransferCovered);
        var chrome=Assert.Single(evidence.Rows.Where(r=>r.RoleHint==IdleProcessRoleHint.ChromeNameMatch));
        Assert.Equal("chrome.exe",chrome.LocalSafeBasename);Assert.Equal(3*MiB,chrome.PrivateResident!.LastBytes);Assert.Equal(4*MiB,chrome.PrivateCommit!.LastBytes);
        Assert.Equal(1000L,chrome.ReadTransferBytes);Assert.Equal(2000L,chrome.WriteTransferBytes);Assert.InRange(chrome.CpuCapacityPercent!.Value,0.2,0.3);
        Assert.Equal(IdleProcessSignerCategory.Unknown,chrome.SignerCategory);
        Assert.Contains(evidence.Rows,r=>r.RoleHint==IdleProcessRoleHint.WindowsMaintenanceNameMatch);
        Assert.Contains(evidence.Rows,r=>r.LocalSafeBasename=="my-private-helper.exe"&&r.RoleHint==IdleProcessRoleHint.Unknown);
        var serialized=JsonSerializer.Serialize(evidence);
        Assert.DoesNotContain("my-private-helper.exe",serialized);Assert.DoesNotContain("chrome.exe",serialized);Assert.DoesNotContain("LocalSafeBasename",serialized);Assert.DoesNotContain("Pid",serialized);
        Assert.DoesNotContain("chrome.exe",chrome.ToString());
        Assert.False(evidence.ProvesIdleOrBackgroundActivity);Assert.False(evidence.ProvesInstalledIdentityOrSigner);Assert.False(evidence.ProvesPhysicalDiskOrNetworkAttribution);Assert.False(evidence.CanAuthorizeProcessAction);
        Assert.All(source.Handles,h=>Assert.True(h.Disposed));
    }

    [Fact]
    public async Task BoundedInitialCohortInterleavesOtherAndKnown_ReportsUninspectedNotGlobal()
    {
        var clock=new Clock();var candidates=Enumerable.Range(1,100).Select(i=>new IdleProcessCandidate(i,"chrome.exe"))
            .Concat(Enumerable.Range(101,50).Select(i=>new IdleProcessCandidate(i,"ordinary.exe"))).ToArray();
        var source=new Source(clock,candidates);var result=await Run(source,clock);
        Assert.Equal(WorkloadResourceState.Partial,result.State);Assert.True(result.EnumerationComplete);Assert.True(result.LimitReached);
        Assert.Equal(150,result.Coverage!.InitialCandidates);Assert.Equal(128,result.Coverage.AttemptedHandles);Assert.Equal(128,result.Coverage.PairedProcesses);
        Assert.Equal(22,result.Coverage.Outcomes.Single(o=>o.Outcome==WorkloadPairOutcome.LimitSkipped).Processes);
        Assert.Equal(new[]{1,101,2,102},source.Opened.Take(4));Assert.Equal(50,source.Opened.Count(p=>p>=101));
        Assert.InRange(result.Rows.Count,1,12);Assert.All(result.Rows,row=>Assert.True(row.CpuRank.HasValue||row.CommitRank.HasValue||row.ResidentRank.HasValue||row.TransferRank.HasValue));
        Assert.All(source.Handles,h=>Assert.True(h.Disposed));
    }

    [Fact]
    public async Task FailedNewReusedAndUnsupportedMetricAreNotZero_AnonymousWhenImageMismatch()
    {
        var clock=new Clock();var source=new Source(clock,[new(1,"chrome.exe"),new(2,"steam.exe"),new(3,"rustdesk.exe"),new(4,"ordinary.exe"),new(5,"one.exe"),new(5,"two.exe")]);
        source.Fixture=pid=>
        {
            if(pid==1)return null;
            if(pid==2)
            {
                var h=source.Make(pid,"steam.exe",n=>Counter(pid,n));
                h.IdentityFixture=n=>new(new(pid,clock.GetUtcNow().ToFileTime()+1),WorkloadPairOutcome.Paired);return h;
            }
            if(pid==3)
            {
                var h=source.Make(pid,"not-rustdesk.exe",_=>new(null,new(null,0,null),new(null,100*MiB,200*MiB)));
                return h;
            }
            var x=source.Make(pid,"ordinary.exe",n=>new(new(n==1?10:9,10),new((ulong)(n==1?20:19),null,null),new(null,null,100*MiB)));
            return x;
        };
        var result=await Run(source,clock);var coverage=result.Coverage!;
        Assert.Equal(WorkloadResourceState.Partial,result.State);Assert.False(result.EnumerationComplete);
        Assert.Equal(5,coverage.InitialCandidates);Assert.Equal(4,coverage.AttemptedHandles);Assert.Equal(2,coverage.PairedProcesses);
        Assert.Equal(0,coverage.CpuCovered);Assert.Equal(1,coverage.PrivateCommitCovered);Assert.Equal(0,coverage.PrivateResidentCovered);Assert.Equal(0,coverage.ReadTransferCovered);Assert.Equal(1,coverage.WriteTransferCovered);Assert.Equal(0,coverage.BothTransferCovered);
        Assert.Equal(1,coverage.Outcomes.Single(o=>o.Outcome==WorkloadPairOutcome.AccessDenied).Processes);
        Assert.Equal(1,coverage.Outcomes.Single(o=>o.Outcome==WorkloadPairOutcome.LifetimeChangedOrNew).Processes);
        Assert.Equal(1,coverage.Outcomes.Single(o=>o.Outcome==WorkloadPairOutcome.AmbiguousClass).Processes);
        var row=Assert.Single(result.Rows);Assert.Null(row.LocalSafeBasename);Assert.Equal(IdleProcessRoleHint.Unknown,row.RoleHint);Assert.Equal(IdleProcessPathCategory.Unknown,row.PathCategory);
        Assert.Null(row.CpuCapacityPercent);Assert.Null(row.PrivateResident);Assert.Null(row.ReadTransferBytes);Assert.Equal(0L,row.WriteTransferBytes);Assert.Equal(100*MiB,row.PrivateCommit!.LastBytes);
        Assert.All(source.Handles,h=>Assert.True(h.Disposed));
    }

    [Fact]
    public async Task SameHandleLifetimeChangesDuringSecondBracket_AndCancellationClosesHandles()
    {
        var clock=new Clock();var source=new Source(clock,[new(1,"spotify.exe")]);
        source.Fixture=pid=>
        {
            var h=source.Make(pid,"spotify.exe",n=>Counter(pid,n));
            long birth=clock.GetUtcNow().ToFileTime()-1;
            h.IdentityFixture=n=>new(new(pid,n<=3?birth:birth-1),WorkloadPairOutcome.Paired);return h;
        };
        var failed=await Run(source,clock);
        Assert.Equal(0,failed.Coverage!.PairedProcesses);Assert.Empty(failed.Rows);Assert.All(source.Handles,h=>Assert.True(h.Disposed));
        var secondClock=new Clock();var second=new Source(secondClock,[new(2,"steam.exe")]);using var stop=new CancellationTokenSource();
        var cancelled=await IdleProcessAttributionCollector.ReadAsync(second,secondClock,(_,token)=>{stop.Cancel();token.ThrowIfCancellationRequested();return Task.CompletedTask;},stop.Token);
        Assert.Equal(WorkloadResourceState.Cancelled,cancelled.State);Assert.Null(cancelled.Coverage);Assert.Empty(cancelled.Rows);Assert.All(second.Handles,h=>Assert.True(h.Disposed));
    }

    [Fact]
    public async Task MeasuredZeroIsCoveredButNotAHighResourceCandidate()
    {
        var clock=new Clock();var source=new Source(clock,[new(1,"chrome.exe")]);
        source.Fixture=pid=>source.Make(pid,"chrome.exe",_=>new(new(0,0),new(0,0,null),new(0,0,0)));
        var result=await Run(source,clock);
        Assert.Equal(1,result.Coverage!.CpuCovered);Assert.Equal(1,result.Coverage.PrivateCommitCovered);
        Assert.Equal(1,result.Coverage.PrivateResidentCovered);Assert.Equal(1,result.Coverage.BothTransferCovered);
        Assert.Empty(result.Rows);Assert.False(result.ProvesIdleOrBackgroundActivity);
    }

    [Fact]
    public async Task IdleLeaseBarrierHonorsPreCancellationWithoutStartingNativeProvider()
    {
        using var stop=new CancellationTokenSource();stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>IdleProcessAttributionNative.WaitUntilIdleAsync(stop.Token));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\tiworker.exe",IdleProcessPathCategory.WindowsDirectoryText,"tiworker.exe")]
    [InlineData(@"C:\WindowsFake\tiworker.exe",IdleProcessPathCategory.Unknown,"tiworker.exe")]
    [InlineData(@"C:\Program Files\Chrome\chrome.exe",IdleProcessPathCategory.ProgramFilesText,"chrome.exe")]
    [InlineData(@"C:\Users\fixture\AppData\Local\Temp\helper.exe",IdleProcessPathCategory.UserTempText,"helper.exe")]
    [InlineData(@"C:\Windows\..\helper.exe",IdleProcessPathCategory.Unknown,null)]
    [InlineData(@"C:\Windows\helper.exe:relative",IdleProcessPathCategory.Unknown,null)]
    [InlineData(@"\\server\share\helper.exe",IdleProcessPathCategory.Unknown,null)]
    [InlineData(@"C:\Windows\helper name.exe",IdleProcessPathCategory.Unknown,null)]
    public void PathTextCategoriesAreAnchoredAndUnsafeBasenamesUnknown(string path,IdleProcessPathCategory expected,string? name)
    {
        var hint=IdleProcessImageHints.FromPath(path,@"C:\Windows",@"C:\Program Files",@"C:\Program Files (x86)",@"C:\Users\fixture\AppData\Local\Temp");
        Assert.Equal(expected,hint.PathCategory);Assert.Equal(name,hint.SafeBasename);
    }
}
