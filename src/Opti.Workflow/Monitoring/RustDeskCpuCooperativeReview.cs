namespace Opti.Workflow.Monitoring;

public enum RustDeskFpsChoice { Unknown, ManuallyLoweredExistingCustomPeerCap, ChangedPeerOrWorkloadOrNoChange }
public enum RustDeskPersistenceObservation { Unknown, SamePeerCustomCapAndProtectedWorkloadThroughoutWindow }
public sealed record RustDeskCpuWindow(int CoveredPolls, int HighCpuPolls, double MeanCpuPercent, bool AcObserved);
public sealed record RustDeskCpuGuide(string Instructions, Uri OfficialSupport);
public sealed record RustDeskCpuComparison(RustDeskCpuWindow? Before, RustDeskCpuWindow? After)
{
    public bool AwaitingPersistence { get; init; }
    public bool Comparable => !AwaitingPersistence && Before is not null && After is not null;
    public bool CanAttributeRustDeskCause => false;
    public bool CanVerifyPeerOrFpsSetting => false;
    public bool CanAttributeSettingEffect => false;
    public bool CanClaimRemoteQualityMeasured => false;
    public bool CanClaimGpuOrGameFpsBenefit => false;
}

/// <summary>One human-owned per-peer RustDesk cap review. No RustDesk process, configuration,
/// remote ID, session traffic, extra scan or setting operation. Exact ordinary system CPU only.</summary>
public sealed class RustDeskCpuCooperativeReview
{
    private enum Stage { Idle, Approved, Confirmed, AwaitingPersistence, Retired }
    private readonly record struct Point(long Tick, DateTimeOffset Utc);
    private sealed record Observation(Point Start, Point End, RustDeskCpuWindow Reading);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2), MaxTrial = TimeSpan.FromMinutes(15);
    private readonly object _gate = new(), _owner;
    private readonly IMonitoringService _source;
    private readonly TimeProvider _clock;
    private readonly long _frequency;
    private Stage _stage;
    private Point? _lastClock;
    private Point _approved, _confirmed, _observed;
    private RustDeskCpuComparison? _pending;
    private Observation? _baseline;
    public RustDeskCpuCooperativeReview(IMonitoringService source, TimeProvider clock, object owner)
    {
        _source=source??throw new ArgumentNullException(nameof(source));
        _clock=clock??throw new ArgumentNullException(nameof(clock));
        _owner=owner??throw new ArgumentNullException(nameof(owner));
        try { _frequency=clock.TimestampFrequency; } catch { _frequency=0; }
    }
    private bool Aligned(Point a, Point b, TimeSpan maximum)
    {
        if(_frequency<=0 || a.Tick<0 || b.Tick<a.Tick || a.Utc==default || b.Utc==default ||
            a.Utc.Offset!=TimeSpan.Zero || b.Utc.Offset!=TimeSpan.Zero || b.Utc<a.Utc) return false;
        decimal ticks=((decimal)b.Tick-a.Tick)*TimeSpan.TicksPerSecond/_frequency;
        var wall=b.Utc-a.Utc;
        return ticks<=maximum.Ticks && wall<=maximum && Math.Abs(ticks-wall.Ticks)<=TimeSpan.FromSeconds(2).Ticks;
    }
    private bool TryClock(out Point point)
    {
        point=default;
        try
        {
            if(_frequency<=0 || _clock.TimestampFrequency!=_frequency) return false;
            var p=new Point(_clock.GetTimestamp(),_clock.GetUtcNow());
            if(_clock.TimestampFrequency!=_frequency || p.Tick<0 || p.Utc.Offset!=TimeSpan.Zero || p.Utc==default ||
                (_lastClock is { } last && !Aligned(last,p,MaxTrial)))return false;
            _lastClock=point=p;return true;
        }
        catch(Exception){return false;}
    }
    private bool Current(object owner,Stage stage)=>ReferenceEquals(owner,_owner)&&_stage==stage;
    private void RetireCore(){_stage=Stage.Retired;_baseline=null;_pending=null;_observed=default;}
    public void Retire(){lock(_gate)RetireCore();}
    private MonitoringTimingLedger? ExactLedger(MonitoringResult result)
    {
        if(result is null || _source is not WindowsMonitoringService windows ||
            windows.OrdinaryReadDomainFor(result,_clock) is not { } domain ||
            MonitoringTimingLedger.ForExactResult(result) is not { } ledger || !ledger.MatchesClockOwner(domain) ||
            ledger.Frequency!=_frequency || result.Duration!=MonitoringDuration.Minutes5 || result.Cancelled ||
            result.ExpectedSamples!=60 || result.AttemptedSamples!=60 || result.SkippedSamples!=0 || ledger.Slots.Count!=60)
            return null;
        return ledger;
    }
    private Observation? Measure(MonitoringResult result,MonitoringTimingLedger ledger,Point now)
    {
        try
        {
            var start=new Point(ledger.StartTick,result.StartedUtc);var end=new Point(ledger.EndTick,result.EndedUtc);
            if(result.Elapsed<TimeSpan.FromMinutes(5) || !Aligned(start,end,TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5))) || !Aligned(end,now,Fresh))return null;
            var details=DiagnosticDecisionEngine.ValidatedDetails(result,null,now.Utc);
            var power=PowerSourceEvidence.Assess(result,now.Utc);
            if(!details.LedgerValid || !details.ClockAligned || power.Coverage!=PowerSourceCoverage.Complete || power.Counts is not { } counts ||
                (counts.AcSamples==60)==(counts.BatterySamples==60))return null;
            // Fixed covered slots 1..59. Native PDH warmup at slot 0 is not zero,
            // and cannot change the denominator across windows. Never bridge a late/missing read.
            int high=0;double sum=0;long? previousStart=null;
            for(int i=0;i<60;i++)
            {
                var slot=ledger.Slots[i];
                if(slot.Slot!=i || slot.State!=MonitoringSlotState.Completed || slot.ActualRead is not { } read ||
                    slot.DispatchObservation is not { } dispatch || read.Start<dispatch.Start || read.End<read.Start ||
                    read.End>dispatch.End || read.Start<ledger.StartTick || read.End>=ledger.EndTick ||
                    read.Start<slot.ScheduledTick || (decimal)read.End >= (decimal)slot.ScheduledTick+5m*_frequency ||
                    (previousStart is long prev && ((decimal)read.Start-prev<0 || (decimal)read.Start-prev>6m*_frequency)))return null;
                previousStart=read.Start;
                if(i==0)continue;
                var m=slot.Metrics.Single(x=>x.Metric==MonitoringMetric.CpuPercent);
                if(m.Availability!=MonitoringAvailability.Available || m.Value is not double cpu || !MetricAccumulator.IsValidValue(MonitoringMetric.CpuPercent,cpu))return null;
                sum+=cpu;if(cpu>=85)high++;
            }
            return new(start,end,new(59,high,sum/59,counts.AcSamples==60));
        }
        catch(Exception){return null;}
    }
    private static bool Qualifies(Observation? row)=>row?.Reading is { MeanCpuPercent:>=85, HighCpuPolls:>=30 };
    public RustDeskCpuWindow? Preview(object owner,MonitoringResult result)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Idle)||ExactLedger(result) is not { } ledger)return null;
            if(!TryClock(out var now)||!Current(owner,Stage.Idle)){RetireCore();return null;}
            var measured=Measure(result,ledger,now);return Qualifies(measured)?measured!.Reading:null;
        }
    }
    public RustDeskCpuGuide? ConfirmSameCustomPeerAndApprove(object owner,MonitoringResult result,bool userConfirmedSameActivePeerCustomModeAndWorkload)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Idle))return null;
            if(!userConfirmedSameActivePeerCustomModeAndWorkload || ExactLedger(result) is not { } ledger || !TryClock(out var now) ||
                Measure(result,ledger,now) is not { } measured || !Qualifies(measured) || !TryClock(out _approved) || !Aligned(measured.End,_approved,Fresh)||!Current(owner,Stage.Idle))
            {RetireCore();return null;}
            _baseline=measured;_stage=Stage.Approved;
            return new("Только для этой активной сессии RustDesk, если уже выбран режим качества Custom: запомните исходный FPS и вручную задайте меньший в настройках изображения именно этого пира (допустимый диапазон 5–120). Не переключайте режим качества, кодек, звук, не меняйте глобальные настройки и не разрывайте соединение. Если управление, читаемость или отклик хуже, сразу верните исходный FPS. Сохраните тот же игровой и рабочий сценарий, запись OBS и музыку. Opti откроет только официальную инструкцию, не меняет RustDesk.",
                new("https://rustdesk.com/docs/en/self-host/client-configuration/advanced-settings/#custom-fps"));
        }
    }
    public bool ConfirmOwnChoice(object owner,RustDeskFpsChoice choice,bool samePeerCustomModeWorkloadAndProtectedApps)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Approved))return false;
            if(choice!=RustDeskFpsChoice.ManuallyLoweredExistingCustomPeerCap || !samePeerCustomModeWorkloadAndProtectedApps ||
                !TryClock(out _confirmed)||!Aligned(_approved,_confirmed,Fresh)||!Current(owner,Stage.Approved)){RetireCore();return false;}
            _stage=Stage.Confirmed;return true;
        }
    }
    public RustDeskCpuComparison? ObserveNext(object owner,MonitoringResult result)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Confirmed)||_baseline is not { } before)return null;
            if(!TryClock(out var now)||!Current(owner,Stage.Confirmed)||!Aligned(_approved,now,MaxTrial)||!Aligned(_confirmed,now,MaxTrial))
            {RetireCore();return new(null,null);}
            if(ExactLedger(result) is not { } ledger || ledger.StartTick<=_confirmed.Tick || result.StartedUtc<=_confirmed.Utc)return null;
            // The first complete subsequent exact window consumes the measurement even if unknown.
            // Its aggregate is private until the user confirms the same conditions throughout.
            _baseline=null;
            if(Measure(result,ledger,now) is not { } after || !Aligned(_confirmed,after.Start,MaxTrial) ||
                before.Reading.AcObserved!=after.Reading.AcObserved || !TryClock(out var terminal) ||
                !Current(owner,Stage.Confirmed)||!Aligned(_approved,terminal,MaxTrial)||!Aligned(after.End,terminal,Fresh))
            {RetireCore();return new(null,null);}
            _observed=after.End;_pending=new(before.Reading,after.Reading);_stage=Stage.AwaitingPersistence;
            return new(null,null){AwaitingPersistence=true};
        }
    }

    /// <summary>One-use user attestation over the already completed window, not a verified app state or effect.</summary>
    public RustDeskCpuComparison? ConfirmPersistence(object owner,RustDeskPersistenceObservation observation)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.AwaitingPersistence)||_pending is not { } pending)return null;
            if(observation!=RustDeskPersistenceObservation.SamePeerCustomCapAndProtectedWorkloadThroughoutWindow||
                !TryClock(out var now)||!Current(owner,Stage.AwaitingPersistence)||!Aligned(_approved,now,MaxTrial)||
                !Aligned(_confirmed,now,MaxTrial)||!Aligned(_observed,now,Fresh))
            {RetireCore();return new(null,null);}
            RetireCore();return pending;
        }
    }

}
