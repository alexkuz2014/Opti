using Opti.Native;

namespace Opti.Tests;

public sealed class HeldChromeCohortTests
{
    private const long GiB=1L<<30;
    private sealed class Clock:TimeProvider
    {
        internal DateTimeOffset Epoch=new(2031,5,6,9,0,0,TimeSpan.Zero);
        internal long Ticks,Frequency=TimeSpan.TicksPerSecond,WallOffset;
        public override long TimestampFrequency=>Frequency;
        public override long GetTimestamp()=>Ticks;
        public override DateTimeOffset GetUtcNow()=>Epoch.AddTicks(Ticks+WallOffset);
        internal void Advance(TimeSpan by)=>Ticks+=by.Ticks;
    }
    private sealed class Handle(int pid,long born,long resident,long commit):IHeldChromeReadHandle
    {
        internal ProcessMemoryLifetime Life=new(pid,born);
        internal HeldChromeLifeState State=HeldChromeLifeState.Alive;
        internal BrowserProcessImage? Label=BrowserProcessImage.Chrome;
        internal ProcessMemoryCounters? Counters=new(resident,commit,resident+GiB);
        internal int Reads,Disposals,Boundaries;
        internal bool DriftAfterRead;
        internal Action? OnBoundary;
        public HeldChromeBoundary ReadBoundary(){Boundaries++;OnBoundary?.Invoke();return new(State,Life);}
        public BrowserProcessImage? ReadImageLabel()=>Label;
        public ProcessMemoryCounters? ReadCounters(){Reads++;if(DriftAfterRead)Life=Life with{CreatedFileTime=Life.CreatedFileTime+1};return Counters;}
        public void Dispose()=>Disposals++;
    }
    private sealed class Source(Clock clock):IHeldChromeCohortSource
    {
        internal int[] Ids=[10,20];
        internal Dictionary<int,Handle> Members=new(){[10]=new(10,clock.GetUtcNow().ToFileTime()-100,3*GiB,4*GiB),[20]=new(20,clock.GetUtcNow().ToFileTime()-100,2*GiB,3*GiB)};
        internal List<int> Opens=[];
        internal HeldChromeSystemMemory? System=new(32*GiB,GiB,40*GiB,38*GiB);
        internal bool Complete=true;
        internal int Reads,Enumerations;
        internal Action? OnEnumerate;
        public HeldChromeInventory? Enumerate(){Enumerations++;OnEnumerate?.Invoke();return new(Complete,Ids);}
        public IHeldChromeReadHandle? OpenOnce(int pid){Opens.Add(pid);return Members.GetValueOrDefault(pid);}
        public HeldChromeSystemMemory? ReadSystemMemory(){Reads++;return System;}
    }
    private static HeldChromeCohort Begin(Source source,Clock clock,object owner,CancellationToken token=default)=>
        Assert.IsType<HeldChromeCohort>(HeldChromeCohort.Begin(source,owner,clock,token));
    private static void Approve(HeldChromeCohort cohort,Clock clock,object owner)
    {
        var guide=Assert.IsType<HeldChromeGuide>(cohort.ApproveGuide(owner,true));
        Assert.Equal("https://support.google.com/chrome/answer/12929150",guide.OfficialSupport.AbsoluteUri);
        Assert.Contains("вкладки могут перезагрузиться",guide.Instructions);Assert.Contains("Opti не закрывает вкладки",guide.Instructions);
        Assert.Null(cohort.ApproveGuide(owner,true));
        Assert.True(cohort.ConfirmOwnChoice(owner,true));Assert.False(cohort.ConfirmOwnChoice(owner,true));
        clock.Advance(TimeSpan.FromSeconds(5));
    }
    [Fact]
    public void ActualHeldImageLeafClassifierNeverGuessesOrUsesReportedPartialPath()
    {
        static BrowserProcessImage? Leaf(string s)=>ProcessMemoryNative.ClassifyHeldImagePath(s,(uint)s.Length);
        Assert.Equal(BrowserProcessImage.Chrome,Leaf(@"C:\Program Files\Google\Chrome\Application\Chrome.EXE"));
        Assert.Equal(BrowserProcessImage.Chrome,Leaf(@"\\?\C:\Chrome\chrome.exe")); // label only, not installation trust
        Assert.Equal(BrowserProcessImage.Edge,Leaf(@"C:\Apps\msedge.exe"));
        Assert.Equal(BrowserProcessImage.Other,Leaf(@"C:\Apps\chrome.exe.fake"));
        Assert.Null(Leaf(@"chrome.exe"));Assert.Null(Leaf(@"Apps\chrome.exe"));Assert.Null(Leaf(@"C:\Apps\"));
        Assert.Null(Leaf("C:\\Apps\\chrome.exe\0"));Assert.Null(Leaf("C:/Apps/chrome.exe"));
        Assert.Null(ProcessMemoryNative.ClassifyHeldImagePath(@"C:\Apps\chrome.exe",2));
        Assert.Null(ProcessMemoryNative.ClassifyHeldImagePath(new string('a',4096),4096));
    }
    [Fact]
    public void CompleteCohortUsesOriginalHeldHandleAndSeparatesExitedJoinedAndRetained()
    {
        var c=new Clock();var s=new Source(c);var owner=new object();using var cohort=Begin(s,c,owner);
        var anchor=s.Members[10];var exited=s.Members[20];Assert.Equal(new[]{10,20},s.Opens);
        Approve(cohort,c,owner);
        anchor.Counters=new(2*GiB,3*GiB,3*GiB);exited.State=HeldChromeLifeState.Exited;
        var joined=new Handle(30,c.GetUtcNow().ToFileTime()-1,GiB,GiB);s.Members.Add(30,joined);s.Ids=[10,30];
        s.System=new(32*GiB,3*GiB,40*GiB,35*GiB);
        var r=cohort.ObserveAfter(owner);
        Assert.Equal(HeldChromeReviewState.ObservedCompleteEndpoints,r.State);
        Assert.Equal(new HeldChromeMemoryAggregate(2,5*GiB,7*GiB,GiB,2*GiB),r.Before);
        Assert.Equal(new HeldChromeMemoryAggregate(2,3*GiB,4*GiB,3*GiB,5*GiB),r.After);
        Assert.Equal(1,r.Retained);Assert.Equal(1,r.Exited);Assert.Equal(1,r.Joined);
        Assert.Equal(-GiB,r.RetainedPrivateResidentDelta);Assert.Equal(-GiB,r.RetainedPrivateCommitDelta);
        Assert.False(r.CanProveMappedChromeIdentity);Assert.False(r.CanVerifySetting);Assert.False(r.CanClaimCause);Assert.False(r.CanClaimFpsBenefit);Assert.False(r.CanModifyForeignApp);
        Assert.Equal(new[]{10,20,30},s.Opens);Assert.Equal(2,anchor.Reads);Assert.Equal(1,exited.Reads);Assert.Equal(1,joined.Reads);
        Assert.Equal(2,s.Reads);Assert.Equal(4,s.Enumerations);Assert.Equal(1,anchor.Disposals);Assert.Equal(1,exited.Disposals);Assert.Equal(1,joined.Disposals);
        Assert.Equal(HeldChromeReviewState.Unavailable,cohort.ObserveAfter(owner).State);
    }
    [Fact]
    public void ReusedPidUnknownExitMissingPrivateCounterOrLateJoinNeverProducePartialTotal()
    {
        foreach(int fault in Enumerable.Range(0,5))
        {
            var c=new Clock();var s=new Source(c);var owner=new object();using var cohort=Begin(s,c,owner);Approve(cohort,c,owner);
            var old=s.Members[20];
            switch(fault)
            {
                case 0:old.State=HeldChromeLifeState.Exited;s.Members[20]=new(20,c.GetUtcNow().ToFileTime()-1,GiB,GiB);break;
                case 1:old.State=HeldChromeLifeState.Unknown;s.Ids=[10];break;
                case 2:s.Members[10].Counters=new(null,GiB,2*GiB);break;
                case 3:s.Ids=[10,20,30];s.Members[30]=new(30,c.Epoch.ToFileTime()-1,GiB,GiB);break;
                case 4:s.Members[10].DriftAfterRead=true;break;
            }
            var r=cohort.ObserveAfter(owner);Assert.Equal(HeldChromeReviewState.Unavailable,r.State);Assert.Null(r.After);Assert.Null(r.Before);
            Assert.Equal(1,s.Opens.Count(id=>id==20));Assert.Equal(1,old.Disposals);
        }
    }
    [Fact]
    public void IncompleteBadCoverageOrDuplicateBaselineNeverOpensArbitraryCandidates()
    {
        var c=new Clock();var owner=new object();
        foreach(int fault in Enumerable.Range(0,6))
        {
            var s=new Source(c);
            switch(fault)
            {
                case 0:s.Complete=false;break;
                case 1:s.Ids=[10,10];break;
                case 2:s.Ids=Enumerable.Range(1,65).ToArray();break;
                case 3:s.Members[10].Label=BrowserProcessImage.Edge;break;
                case 4:s.Members[10].Counters=new(GiB,GiB,GiB-1);break;
                case 5:s.Members[10].DriftAfterRead=true;break;
            }
            Assert.Null(HeldChromeCohort.Begin(s,owner,c));
            if(fault<3)Assert.Empty(s.Opens);
            else {Assert.Equal(new[]{10},s.Opens);Assert.Equal(1,s.Members[10].Disposals);}
        }
    }
    [Fact]
    public void WrongOwnerRefusalExpiryCancellationAndClockDriftFailClosedWithCleanup()
    {
        foreach(int fault in Enumerable.Range(0,6))
        {
            var c=new Clock();var s=new Source(c);var owner=new object();using var cts=new CancellationTokenSource();using var cohort=Begin(s,c,owner,cts.Token);
            Assert.Null(cohort.ApproveGuide(new object(),true));
            if(fault==0){Assert.Null(cohort.ApproveGuide(owner,false));Assert.Null(cohort.ApproveGuide(owner,true));}
            else
            {
                Assert.NotNull(cohort.ApproveGuide(owner,true));
                if(fault==1){Assert.False(cohort.ConfirmOwnChoice(owner,false));Assert.False(cohort.ConfirmOwnChoice(owner,true));}
                else
                {
                    Assert.True(cohort.ConfirmOwnChoice(owner,true));c.Advance(TimeSpan.FromSeconds(5));
                    if(fault==2)cts.Cancel();
                    if(fault==3)c.Advance(TimeSpan.FromMinutes(16));
                    if(fault==4)c.Frequency*=2;
                    if(fault==5)c.WallOffset=TimeSpan.FromSeconds(4).Ticks;
                }
            }
            Assert.Equal(HeldChromeReviewState.Unavailable,cohort.ObserveAfter(owner).State);
            Assert.Equal(new[]{10,20},s.Opens);Assert.All(s.Members.Values,m=>Assert.Equal(1,m.Disposals));
        }
    }
    [Fact]
    public void FullReplacementAndChangedSystemCapacityAreNotComparable()
    {
        foreach(bool replace in new[]{false,true})
        {
            var c=new Clock();var s=new Source(c);var owner=new object();using var cohort=Begin(s,c,owner);Approve(cohort,c,owner);
            if(replace)
            {
                foreach(var m in s.Members.Values)m.State=HeldChromeLifeState.Exited;
                s.Ids=[30];s.Members[30]=new(30,c.GetUtcNow().ToFileTime()-1,GiB,GiB);
            }
            else s.System=new(32*GiB,2*GiB,41*GiB,38*GiB);
            var r=cohort.ObserveAfter(owner);Assert.Equal(HeldChromeReviewState.Unavailable,r.State);Assert.Null(r.After);
        }
    }
    [Fact]
    public void InventoryDriftAndEndpointBudgetDoNotProduceCompleteEvidence()
    {
        foreach(bool slow in new[]{false,true})
        {
            var c=new Clock();var s=new Source(c);var owner=new object();using var cohort=Begin(s,c,owner);Approve(cohort,c,owner);
            s.OnEnumerate=()=>{if(slow)c.Advance(TimeSpan.FromSeconds(3));else if(s.Enumerations==4)s.Ids=[10];};
            var r=cohort.ObserveAfter(owner);Assert.Equal(HeldChromeReviewState.Unavailable,r.State);Assert.Null(r.After);
            Assert.All(s.Members.Values,m=>Assert.Equal(1,m.Disposals));
        }
    }
    [Fact]
    public void OwnTestHostNativeQualificationIsExplicitlyNotEnabled()
    {
        Assert.False(ProcessMemoryNative.NativeOwnHeldImageQualificationApproved);
        // No native Windows call. Separate hosted approval would exercise the exact
        // current testhost's held image query, counters not needed, no child or PID list.
    }

    [Fact]
    public void GuideCannotEscapeAfterSlowOrCancelledLastHeldBoundary()
    {
        foreach(bool cancel in new[]{false,true})
        {
            var c=new Clock();var s=new Source(c);var owner=new object();using var cts=new CancellationTokenSource();using var cohort=Begin(s,c,owner,cts.Token);
            s.Members[20].OnBoundary=()=>{if(cancel)cts.Cancel();else c.Advance(TimeSpan.FromSeconds(3));};
            Assert.Null(cohort.ApproveGuide(owner,true));Assert.Null(cohort.ApproveGuide(owner,true));
            Assert.All(s.Members.Values,m=>Assert.Equal(1,m.Disposals));
        }
    }

}
