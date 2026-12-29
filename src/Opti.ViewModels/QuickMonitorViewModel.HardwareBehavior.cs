using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private async Task<BrainHardwareBehaviorResolution?> ReadHardwareBehaviorAsync(IHardwareBehaviorSnapshotService source,
        MonitoringResult result, CancellationToken token)
    {
        var clock=main.Services.MonitoringClock;var requested=clock.GetUtcNow();var stamp=clock.GetTimestamp();
        if(requested<result.EndedUtc||requested-result.EndedUtc>TimeSpan.FromMinutes(2))return null;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);limit.CancelAfter(TimeSpan.FromSeconds(16));
        Opti.Core.Profile.HardwareBehaviorSnapshot? raw=null;bool timedOut=false;
        try{raw=await source.ReadAsync(limit.Token).WaitAsync(limit.Token);}
        catch(OperationCanceledException)when(!token.IsCancellationRequested){timedOut=true;}
        catch(Exception){return null;}
        if(token.IsCancellationRequested||!ReferenceEquals(clock,main.Services.MonitoringClock))return null;
        timedOut |= limit.IsCancellationRequested || raw is { CpuCoverage:Opti.Core.Profile.HardwareSnapshotCoverage.BudgetElapsed,DiskCoverage:Opti.Core.Profile.HardwareSnapshotCoverage.BudgetElapsed,MemoryCoverage:Opti.Core.Profile.HardwareSnapshotCoverage.BudgetElapsed,PowerCoverage:Opti.Core.Profile.HardwareSnapshotCoverage.BudgetElapsed,AcpiCoverage:Opti.Core.Profile.HardwareSnapshotCoverage.BudgetElapsed };
        var end=clock.GetUtcNow();var elapsed=clock.GetElapsedTime(stamp,clock.GetTimestamp());
        return BrainHardwareBehaviorResolution.Capture(raw,result,requested,end,timedOut,
            elapsed<TimeSpan.Zero||end<requested||(end-requested-elapsed).Duration()>TimeSpan.FromSeconds(1));
    }

    private async Task<BrainIdleProcessResolution?> ReadIdleProcessesAsync(IIdleProcessObservationService source, MonitoringResult result,
        ReliabilityResult? reliability,int osBuild,int osRevision,CancellationToken token)
    {
        var clock=main.Services.MonitoringClock;var requested=clock.GetUtcNow();var stamp=clock.GetTimestamp();
        if(requested<result.EndedUtc||requested-result.EndedUtc>TimeSpan.FromMinutes(2))return null;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);limit.CancelAfter(TimeSpan.FromSeconds(9));
        Opti.Native.IdleProcessAttributionEvidence? raw=null;bool timedOut=false;
        try{raw=await source.ReadAsync(osBuild,osRevision,limit.Token).WaitAsync(limit.Token);}
        catch(OperationCanceledException)when(!token.IsCancellationRequested){timedOut=true;}
        catch(Exception){return null;}
        if(token.IsCancellationRequested||limit.IsCancellationRequested||!ReferenceEquals(clock,main.Services.MonitoringClock))return null;
        var end=clock.GetUtcNow();var elapsed=clock.GetElapsedTime(stamp,clock.GetTimestamp());
        return BrainIdleProcessResolution.Capture(raw,result,requested,end,reliability,timedOut,
            elapsed<TimeSpan.Zero||end<requested||(end-requested-elapsed).Duration()>TimeSpan.FromSeconds(1));
    }
}
