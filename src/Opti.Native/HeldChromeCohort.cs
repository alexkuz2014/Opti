namespace Opti.Native;

// A source-only owned review of held, Chrome-labelled process counters. An image
// name is not publisher/installed/mapped-image proof. No public raw identity data.
internal enum HeldChromeLifeState { Unknown, Alive, Exited }
internal readonly record struct HeldChromeBoundary(HeldChromeLifeState State, ProcessMemoryLifetime? Lifetime)
{
    public override string ToString() => "Private held browser boundary";
}
internal interface IHeldChromeReadHandle : IDisposable
{
    HeldChromeBoundary ReadBoundary();
    BrowserProcessImage? ReadImageLabel();
    ProcessMemoryCounters? ReadCounters();
}
internal sealed record HeldChromeInventory(bool Complete, IReadOnlyList<int> CandidateIds)
{
    public override string ToString() => "Private browser candidate inventory";
}
internal readonly record struct HeldChromeSystemMemory(long PhysicalTotalBytes, long PhysicalAvailableBytes, long CommitLimitBytes, long CommitTotalBytes)
{
    internal bool Valid => PhysicalTotalBytes is > 0 and <= (1L<<50) && PhysicalAvailableBytes >= 0 && PhysicalAvailableBytes <= PhysicalTotalBytes &&
        CommitLimitBytes is > 0 and <= (1L<<50) && CommitTotalBytes >= 0 && CommitTotalBytes <= CommitLimitBytes;
    internal long CommitHeadroomBytes => CommitLimitBytes - CommitTotalBytes;
}
internal interface IHeldChromeCohortSource
{
    // Enumerate only current exact snapshot basename candidates, without storing path or command line.
    HeldChromeInventory? Enumerate();
    IHeldChromeReadHandle? OpenOnce(int processId);
    HeldChromeSystemMemory? ReadSystemMemory();
}
internal sealed record HeldChromeMemoryAggregate(int Members, long PrivateResidentBytes, long PrivateCommitBytes,
    long PhysicalAvailableBytes, long CommitHeadroomBytes);
internal enum HeldChromeReviewState { Unavailable, ObservedCompleteEndpoints }
internal sealed record HeldChromeCohortReceipt(HeldChromeReviewState State, HeldChromeMemoryAggregate? Before = null,
    HeldChromeMemoryAggregate? After = null, int? Retained = null, int? Exited = null, int? Joined = null,
    long? RetainedPrivateResidentDelta = null, long? RetainedPrivateCommitDelta = null)
{
    // Endpoint totals are sequential and membership churn is not a browser action receipt.
    public bool CanProveMappedChromeIdentity => false;
    public bool CanVerifySetting => false;
    public bool CanClaimCause => false;
    public bool CanClaimFpsBenefit => false;
    public bool CanModifyForeignApp => false;
}
internal sealed record HeldChromeGuide(string Instructions, Uri OfficialSupport);

/// <summary>One read-only endpoint pair, complete candidate coverage and retained baseline handles.
/// Source-only until native adapter custody, deadline preemption and actual Windows proof exist.
/// Caller must retire on cancellation/owner change; unknown never substitutes for zero.</summary>
internal sealed class HeldChromeCohort : IDisposable
{
    internal const int MaxMembers = 64;
    private const long GiB = 1L << 30;
    private static readonly TimeSpan EndpointBudget = TimeSpan.FromSeconds(2), MaxTrial = TimeSpan.FromMinutes(15), Fresh = TimeSpan.FromMinutes(2);
    private enum Stage { Baseline, Guide, Confirmed, Retired }
    private readonly record struct ClockPoint(long Timestamp, DateTimeOffset Utc);
    private sealed record HeldMember(IHeldChromeReadHandle Handle, ProcessMemoryLifetime Life, long Resident, long Commit);
    private readonly object _gate = new(), _owner;
    private readonly IHeldChromeCohortSource _source;
    private readonly TimeProvider _clock;
    private readonly long _frequency;
    private readonly Dictionary<int, HeldMember> _baseline = new();
    private readonly HashSet<IHeldChromeReadHandle> _handles = new(ReferenceEqualityComparer.Instance);
    private Stage _stage;
    private ClockPoint _baselineEnd, _guide, _confirmed;
    private ClockPoint? _lastClock;
    private HeldChromeMemoryAggregate? _before;
    private HeldChromeSystemMemory _beforeSystem;
    private readonly CancellationToken _lifetime;

    private HeldChromeCohort(IHeldChromeCohortSource source, object owner, TimeProvider clock, CancellationToken lifetime)
    {
        _source=source; _owner=owner; _clock=clock; _lifetime=lifetime; _frequency=clock.TimestampFrequency;
    }
    internal static HeldChromeCohort? Begin(IHeldChromeCohortSource? source, object? owner, TimeProvider? clock, CancellationToken lifetime=default)
    {
        if (source is null || owner is null || clock is null || lifetime.IsCancellationRequested) return null;
        HeldChromeCohort? review=null;
        try
        {
            review=new(source,owner,clock,lifetime);
            if (review.CaptureBaseline()) return review;
        }
        catch (Exception ex) when (ExpectedFailure(ex)) { }
        review?.Dispose(); return null;
    }
    private static bool ExpectedFailure(Exception e) => e is ArgumentException or InvalidOperationException or ArithmeticException or
        NullReferenceException or NotSupportedException or IndexOutOfRangeException or System.ComponentModel.Win32Exception or
        UnauthorizedAccessException or IOException or System.Security.SecurityException;
    private bool Aligned(ClockPoint a, ClockPoint b, TimeSpan maximum)
    {
        if (_frequency <= 0 || a.Timestamp < 0 || b.Timestamp < a.Timestamp || a.Utc.Offset != TimeSpan.Zero || b.Utc.Offset != TimeSpan.Zero ||
            a.Utc==default || b.Utc<a.Utc) return false;
        decimal ticks=((decimal)b.Timestamp-a.Timestamp)*TimeSpan.TicksPerSecond/_frequency;
        var wall=b.Utc-a.Utc;
        return ticks<=maximum.Ticks && wall<=maximum && Math.Abs(ticks-wall.Ticks)<=TimeSpan.FromSeconds(1).Ticks;
    }
    private bool Point(out ClockPoint point)
    {
        point=default;
        if (_lifetime.IsCancellationRequested || _frequency<=0 || _clock.TimestampFrequency!=_frequency) return false;
        var p=new ClockPoint(_clock.GetTimestamp(),_clock.GetUtcNow());
        if (_clock.TimestampFrequency!=_frequency || p.Timestamp<0 || p.Utc.Offset!=TimeSpan.Zero || p.Utc==default ||
            (_lastClock is { } last && !Aligned(last,p,MaxTrial))) return false;
        point=p; _lastClock=p; return true;
    }
    private int[]? Inventory()
    {
        if (_lifetime.IsCancellationRequested || _source.Enumerate() is not { Complete:true, CandidateIds: { } candidates } ||
            candidates.Count is < 1 or > MaxMembers) return null;
        var ids=new int[candidates.Count];
        for(int i=0;i<ids.Length;i++) { ids[i]=candidates[i]; if(ids[i]<=0) return null; }
        return ids.Distinct().Count()==ids.Length?ids:null;
    }
    private IHeldChromeReadHandle? Open(int pid)
    {
        if (_lifetime.IsCancellationRequested) return null;
        var h=_source.OpenOnce(pid);
        if(h is null || !_handles.Add(h)) return null; // no alias ownership or double close
        return h;
    }
    private static bool ExactAlive(IHeldChromeReadHandle handle, ProcessMemoryLifetime life) =>
        handle.ReadBoundary()==new HeldChromeBoundary(HeldChromeLifeState.Alive,life);
    private static HeldMember? Read(IHeldChromeReadHandle handle,int pid,long latestBirth,ProcessMemoryLifetime? exact=null,long? birthAfter=null)
    {
        if (handle.ReadBoundary() is not { State:HeldChromeLifeState.Alive,Lifetime:{ } life } ||
            life.ProcessId!=pid || life.CreatedFileTime<=0 || life.CreatedFileTime>latestBirth ||
            (exact.HasValue && life!=exact.Value) || (birthAfter.HasValue && life.CreatedFileTime<=birthAfter.Value) ||
            handle.ReadImageLabel()!=BrowserProcessImage.Chrome || handle.ReadCounters() is not { } raw ||
            ProcessMemoryNative.Validate(raw) is not { PrivateResidentBytes:long resident,PrivateCommitBytes:long commit,WorkingSetBytes:long } ||
            !ExactAlive(handle,life) || handle.ReadImageLabel()!=BrowserProcessImage.Chrome || !ExactAlive(handle,life)) return null;
        return new(handle,life,resident,commit);
    }
    private static HeldChromeMemoryAggregate Total(IEnumerable<HeldMember> members,HeldChromeSystemMemory system)
    {
        var list=members.ToArray(); return new(list.Length,list.Sum(m=>m.Resident),list.Sum(m=>m.Commit),system.PhysicalAvailableBytes,system.CommitHeadroomBytes);
    }
    private bool CaptureBaseline()
    {
        if(!Point(out var start) || Inventory() is not { } ids) return false;
        long latestBirth=start.Utc.ToFileTime();
        foreach(int pid in ids)
        {
            if(!Point(out var now) || !Aligned(start,now,EndpointBudget) || Open(pid) is not { } h || Read(h,pid,latestBirth) is not { } m) return false;
            _baseline.Add(pid,m);
        }
        if(_source.ReadSystemMemory() is not { Valid:true } system || Inventory() is not { } finalIds ||
            !ids.ToHashSet().SetEquals(finalIds) || _baseline.Values.Any(m=>!ExactAlive(m.Handle,m.Life)) ||
            !Point(out _baselineEnd) || !Aligned(start,_baselineEnd,EndpointBudget)) return false;
        _beforeSystem=system; _before=Total(_baseline.Values,system); return true;
    }
    private bool Current(object owner,Stage stage)
    {
        if (_lifetime.IsCancellationRequested) {Retire();return false;}
        return ReferenceEquals(owner,_owner)&&_stage==stage;
    }
    internal HeldChromeGuide? ApproveGuide(object owner,bool userConfirmsChromeAndProtectedWork)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Baseline))return null;
            try
            {
                // The user identifies Chrome and protects active/unsaved sites in its own UI.
                // This is a fixed official guidance link, not proof of installed publisher.
                if(!userConfirmsChromeAndProtectedWork || _before is not { } b || !Point(out var guideStarted) ||
                    !Aligned(_baselineEnd,guideStarted,Fresh) || !_baseline.Values.All(m=>ExactAlive(m.Handle,m.Life)) ||
                    !Point(out _guide) || !Aligned(guideStarted,_guide,EndpointBudget) || !Aligned(_baselineEnd,_guide,Fresh) ||
                    !((b.PrivateResidentBytes>=2*GiB && _beforeSystem.PhysicalAvailableBytes*10<=_beforeSystem.PhysicalTotalBytes) ||
                      (b.PrivateCommitBytes>=2*GiB && _beforeSystem.CommitHeadroomBytes*100<=_beforeSystem.CommitLimitBytes*8)))
                { Retire();return null; }
                _stage=Stage.Guide;
                return new("Chrome: Настройки → Производительность. Исключите рабочие сайты из экономии памяти, сохраните незавершённую работу и при желании включите штатный сбалансированный режим. Неиспользуемые вкладки могут перезагрузиться. OBS, RustDesk и Spotify оставьте работающими. Opti не закрывает вкладки и не меняет настройки.",new("https://support.google.com/chrome/answer/12929150"));
            }
            catch(Exception ex) when(ExpectedFailure(ex)){Retire();return null;}
        }
    }
    internal bool ConfirmOwnChoice(object owner,bool ownChoiceAndSameWorkloadAndProtectedApps)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Guide))return false;
            try
            {
                if(!ownChoiceAndSameWorkloadAndProtectedApps || !Point(out _confirmed) || !Aligned(_guide,_confirmed,Fresh)) {Retire();return false;}
                _stage=Stage.Confirmed;return true;
            }
            catch(Exception ex) when(ExpectedFailure(ex)){Retire();return false;}
        }
    }
    internal HeldChromeCohortReceipt ObserveAfter(object owner)
    {
        lock(_gate)
        {
            HeldChromeCohortReceipt Unknown()=>new(HeldChromeReviewState.Unavailable);
            if(!Current(owner,Stage.Confirmed))return Unknown();
            try
            {
                if(_before is not { } before || !Point(out var start) || !Aligned(_guide,start,MaxTrial) ||
                    start.Timestamp<=_confirmed.Timestamp || start.Utc<=_confirmed.Utc || Inventory() is not { } ids) return Unknown();
                var after=new Dictionary<int,HeldMember>(); var retained=new List<int>(); int exited=0,joined=0;
                long latestBirth=start.Utc.ToFileTime(); var current=ids.ToHashSet();
                foreach(var (pid,old) in _baseline)
                {
                    if(!Point(out var now)||!Aligned(start,now,EndpointBudget))return Unknown();
                    if(!current.Contains(pid))
                    {
                        if(old.Handle.ReadBoundary()!=new HeldChromeBoundary(HeldChromeLifeState.Exited,old.Life))return Unknown();
                        exited++;continue;
                    }
                    // A listed reused PID never gets reopened, even if it is now Chrome-labelled.
                    if(Read(old.Handle,pid,latestBirth,old.Life) is not { } m)return Unknown();
                    after.Add(pid,m);retained.Add(pid);
                }
                foreach(int pid in ids.Where(pid=>!_baseline.ContainsKey(pid)))
                {
                    if(!Point(out var now)||!Aligned(start,now,EndpointBudget)||Open(pid) is not { } h||
                        Read(h,pid,latestBirth,birthAfter:_baselineEnd.Utc.ToFileTime()) is not { } m)return Unknown();
                    after.Add(pid,m);joined++;
                }
                // Do not compare a wholly replaced workload. At least one exact held lifetime remains.
                if(retained.Count==0 || _source.ReadSystemMemory() is not { Valid:true } system ||
                    system.PhysicalTotalBytes!=_beforeSystem.PhysicalTotalBytes || system.CommitLimitBytes!=_beforeSystem.CommitLimitBytes ||
                    Inventory() is not { } finalIds || !current.SetEquals(finalIds) || after.Values.Any(m=>!ExactAlive(m.Handle,m.Life)) ||
                    _baseline.Where(p=>!current.Contains(p.Key)).Any(p=>p.Value.Handle.ReadBoundary()!=new HeldChromeBoundary(HeldChromeLifeState.Exited,p.Value.Life)) ||
                    !Point(out var end)||!Aligned(start,end,EndpointBudget)||!Aligned(_guide,end,MaxTrial))return Unknown();
                var total=Total(after.Values,system);
                long resident=retained.Sum(pid=>after[pid].Resident-_baseline[pid].Resident),commit=retained.Sum(pid=>after[pid].Commit-_baseline[pid].Commit);
                return new(HeldChromeReviewState.ObservedCompleteEndpoints,before,total,retained.Count,exited,joined,resident,commit);
            }
            catch(Exception ex) when(ExpectedFailure(ex)){return Unknown();}
            finally {Retire();}
        }
    }
    private void Retire()
    {
        _stage=Stage.Retired;
        foreach(var h in _handles)try{h.Dispose();}catch(Exception ex) when(ExpectedFailure(ex)){}
        _handles.Clear();_baseline.Clear();_before=null;
    }
    public void Dispose(){lock(_gate)Retire();}
}
