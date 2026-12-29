using Opti.Analysis.Collectors;
using Opti.Core.Profile;

namespace Opti.Workflow.Monitoring;

/// <summary>Separate bounded hardware follow-up. Call at most once after an accepted consented
/// observation; never in a five-second sampling loop or on passive application startup.</summary>
public interface IHardwareBehaviorSnapshotService
{
    Task<HardwareBehaviorSnapshot> ReadAsync(CancellationToken cancellationToken=default);
}

public sealed class HardwareBehaviorSnapshotService : IHardwareBehaviorSnapshotService
{
    private static int _active;
    private readonly Func<CancellationToken,HardwareBehaviorSnapshot> _read;
    private readonly TimeSpan _timeout;
    public HardwareBehaviorSnapshotService():this(ReadWindows,TimeSpan.FromSeconds(15)){}
    internal HardwareBehaviorSnapshotService(Func<CancellationToken,HardwareBehaviorSnapshot> read,TimeSpan timeout)=>(_read,_timeout)=(read,timeout);
    private static HardwareBehaviorSnapshot ReadWindows(CancellationToken token)
    {
        if(OperatingSystem.IsWindows())return WindowsHardwareBehaviorSnapshot.Read(token);
        var now=DateTimeOffset.UtcNow;
        return HardwareBehaviorSnapshot.Unavailable(now,now,HardwareSnapshotCoverage.Unavailable);
    }
    public async Task<HardwareBehaviorSnapshot> ReadAsync(CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();var start=DateTimeOffset.UtcNow;
        HardwareBehaviorSnapshot Empty(HardwareSnapshotCoverage state)=>HardwareBehaviorSnapshot.Unavailable(start,DateTimeOffset.UtcNow,state);
        if(Interlocked.CompareExchange(ref _active,1,0)!=0)return Empty(HardwareSnapshotCoverage.Busy);
        var lifetime=new CancellationTokenSource();Task<HardwareBehaviorSnapshot> worker;
        try
        {
            worker=Task.Run(()=>
            {
                try{return _read(lifetime.Token);}
                catch(OperationCanceledException)when(lifetime.IsCancellationRequested){return Empty(HardwareSnapshotCoverage.BudgetElapsed);}
                catch(Exception){return Empty(HardwareSnapshotCoverage.Failed);}
            });
        }
        catch{lifetime.Dispose();Volatile.Write(ref _active,0);throw;}
        try
        {
            var result=await worker.WaitAsync(_timeout,cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();return result;
        }
        catch(TimeoutException){return Empty(HardwareSnapshotCoverage.BudgetElapsed);}
        finally
        {
            try{lifetime.Cancel();}catch(AggregateException){}
            finally
            {
                // Late provider result is discarded, but no other native read can start until cleanup completes.
                if(worker.IsCompleted)Release();else _=worker.ContinueWith(_=>Release(),CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            }
        }
        void Release(){lifetime.Dispose();Volatile.Write(ref _active,0);}
    }
}
