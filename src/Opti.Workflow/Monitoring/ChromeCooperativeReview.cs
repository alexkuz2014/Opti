namespace Opti.Workflow.Monitoring;

public enum ChromeCooperativeChoice { Unknown, OwnMemorySaverChangeWithProtectedSites, NoChangeOrOtherWorkloadChange }
public sealed record ChromeCooperativeGuide(string Instructions, Uri OfficialSupport);
public enum ChromeCooperativeOfferKind { SustainedPressure, RepeatedPressurePageInput }
/// <summary>Separate runs of at least three adjacent accepted polls, not continuous event durations.
/// Page input includes file-backed pages; it is not attribution to pagefile or any process.</summary>
public sealed record ChromePageBurstWindow(int QualifiedRuns, int CoupledPolls, int MeasuredPolls);
public sealed record ChromeCooperativeMemoryWindow(int PressurePolls, int MeasuredPolls,
    double MinimumAvailableMiB, double AverageCommitPercent, bool AcObserved)
{
    public ChromePageBurstWindow? PageBursts { get; init; }
}
public sealed record ChromeCooperativeComparison(ChromeCooperativeMemoryWindow? Before, ChromeCooperativeMemoryWindow? After)
{
    public ChromeCooperativeOfferKind? Kind { get; init; }
    public bool Comparable => Before is not null && After is not null;
    public bool CanAttributeBrowserCause => false;
    public bool CanAttributeSettingEffect => false;
    public bool CanVerifyChromeSetting => false;
    public bool CanClaimBrowserMemorySaved => false;
    public bool CanClaimProtectedQualityMeasured => false;
    public bool CanClaimFpsBenefit => false;
}

/// <summary>One human-owned Chrome Memory Saver guide and a temporal comparison of
/// exact existing system polling windows. No browser process, tabs, profile or
/// settings inspection; no settings write; no extra monitoring request.
/// </summary>
public sealed class ChromeCooperativeReview
{
    private enum Stage { Idle, Approved, Confirmed, Retired }
    private readonly record struct Point(long Tick, DateTimeOffset Utc);
    private sealed record Observation(Point Start, Point End, ChromeCooperativeMemoryWindow Reading);
    private readonly object _gate = new(), _owner;
    private readonly IMonitoringService _source;
    private readonly TimeProvider _clock;
    private readonly long _frequency;
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2), MaxTrial = TimeSpan.FromMinutes(15);
    private Stage _stage;
    private Point? _lastClock;
    private Point _approved, _confirmed;
    private Observation? _baseline;
    private ChromeCooperativeOfferKind? _baselineKind;

    public ChromeCooperativeReview(IMonitoringService source, TimeProvider clock, object owner)
    {
        _source=source??throw new ArgumentNullException(nameof(source));
        _clock=clock??throw new ArgumentNullException(nameof(clock));
        _owner=owner??throw new ArgumentNullException(nameof(owner));
        try { _frequency=clock.TimestampFrequency; } catch { _frequency=0; }
    }

    private bool Aligned(Point a, Point b, TimeSpan maximum)
    {
        if (_frequency<=0 || a.Tick<0 || b.Tick<a.Tick || a.Utc==default || b.Utc==default ||
            a.Utc.Offset!=TimeSpan.Zero || b.Utc.Offset!=TimeSpan.Zero || b.Utc<a.Utc) return false;
        decimal ticks=((decimal)b.Tick-a.Tick)*TimeSpan.TicksPerSecond/_frequency;
        var wall=b.Utc-a.Utc;
        return ticks<=maximum.Ticks && wall<=maximum && Math.Abs(ticks-wall.Ticks)<=TimeSpan.FromSeconds(2).Ticks;
    }

    private bool Clock(out Point point)
    {
        point=default;
        try
        {
            if (_frequency<=0 || _clock.TimestampFrequency!=_frequency) return false;
            var p=new Point(_clock.GetTimestamp(),_clock.GetUtcNow());
            if (_clock.TimestampFrequency!=_frequency || p.Tick<0 || p.Utc.Offset!=TimeSpan.Zero || p.Utc==default ||
                (_lastClock is { } last && !Aligned(last,p,MaxTrial))) return false;
            _lastClock=point=p;return true;
        }
        catch(Exception) { return false; }
    }

    private bool Current(object owner, Stage stage) => ReferenceEquals(owner,_owner) && _stage==stage;
    private void RetireCore() { _stage=Stage.Retired;_baseline=null;_baselineKind=null; }
    public void Retire() { lock(_gate) RetireCore(); }

    private MonitoringTimingLedger? ExactLedger(MonitoringResult result)
    {
        if (result is null || _source is not WindowsMonitoringService windows ||
            windows.OrdinaryReadDomainFor(result,_clock) is not { } domain ||
            MonitoringTimingLedger.ForExactResult(result) is not { } ledger || !ledger.MatchesClockOwner(domain) ||
            ledger.Frequency!=_frequency || result.Duration!=MonitoringDuration.Minutes5 || result.Cancelled ||
            result.ExpectedSamples!=60 || result.AttemptedSamples!=60 || result.SkippedSamples!=0 || ledger.Slots.Count!=60)
            return null;
        return ledger;
    }

    private Observation? Measure(MonitoringResult result, MonitoringTimingLedger ledger, Point now)
    {
        try
        {
            var start=new Point(ledger.StartTick,result.StartedUtc);
            var end=new Point(ledger.EndTick,result.EndedUtc);
            if (!Aligned(start,end,TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5))) ||
                result.Elapsed<TimeSpan.FromMinutes(5) || !Aligned(end,now,Fresh)) return null;
            var power=PowerSourceEvidence.Assess(result,now.Utc);
            if(power.Coverage!=PowerSourceCoverage.Complete || power.Counts is not { } counts ||
                (counts.AcSamples==60)==(counts.BatterySamples==60)) return null;
            int pressure=0;
            // Fixed 59-slot secondary denominator: always omit slot 0 (PDH warmup),
            // never bridge unknown readings or late actual read intervals. This is
            // optional additional qualification, not a change to the original rule.
            bool burstCoverage=true;
            int run=0,qualifiedRuns=0,coupledPolls=0;
            long? previousStart=null;
            double minAvailable=double.MaxValue,commitSum=0;
            for(int i=0;i<60;i++)
            {
                var slot=ledger.Slots[i];
                if(slot.Slot!=i || slot.State!=MonitoringSlotState.Completed || slot.ActualRead is not { } read ||
                    slot.DispatchObservation is not { } dispatch || read.Start<dispatch.Start || read.End<read.Start ||
                    read.End>dispatch.End || read.Start<ledger.StartTick || read.End>=ledger.EndTick) return null;
                bool Read(MonitoringMetric metric,out double value)
                {
                    var m=slot.Metrics.Single(x=>x.Metric==metric);value=m.Value.GetValueOrDefault();
                    return m.Availability==MonitoringAvailability.Available && m.Value.HasValue &&
                        MetricAccumulator.IsValidValue(metric,value) && value<=1e12;
                }
                if(!Read(MonitoringMetric.MemoryUsedPercent,out double ram) ||
                    !Read(MonitoringMetric.CommitUsedPercent,out double commit) ||
                    !Read(MonitoringMetric.MemoryAvailableMiB,out double available)) return null;
                bool pressured=MemoryReadEvidence.Pressure(ram,commit);
                if(pressured) pressure++;
                minAvailable=Math.Min(minAvailable,available);commitSum+=commit;
                if(i==0) continue;
                if(!Read(MonitoringMetric.MemoryPagesInputPerSecond,out double input) ||
                    read.Start<slot.ScheduledTick || (decimal)read.End >= (decimal)slot.ScheduledTick+5m*_frequency ||
                    (previousStart is long prev && ((decimal)read.Start-prev<0 || (decimal)read.Start-prev>6m*_frequency)))
                { burstCoverage=false; run=0; previousStart=read.Start; continue; }
                previousStart=read.Start;
                // A known nonmatching poll separates runs. An unknown poll invalidates
                // this entire optional receipt, rather than fabricating a calm gap.
                if(pressured && input>0)
                {
                    coupledPolls++;
                    if(++run==3) qualifiedRuns++;
                }
                else run=0;
            }
            return new(start,end,new(pressure,60,minAvailable,commitSum/60,counts.AcSamples==60)
            { PageBursts=burstCoverage ? new(qualifiedRuns,coupledPolls,59) : null });
        }
        catch(Exception) { return null; }
    }

    private static ChromeCooperativeOfferKind? Qualify(Observation? observed)
    {
        // Existing sustained qualification retains priority and boundaries.
        if(observed?.Reading.PressurePolls>=24) return ChromeCooperativeOfferKind.SustainedPressure;
        // Two separate known runs have a stronger same-poll signal than an isolated
        // peak. Neither route proves Chrome was running, or that it caused pressure.
        return observed?.Reading.PageBursts is { QualifiedRuns:>=2, MeasuredPolls:59 }
            ? ChromeCooperativeOfferKind.RepeatedPressurePageInput : null;
    }

    public bool CanOffer(object owner, MonitoringResult result) => PreviewOffer(owner,result) is not null;

    public ChromeCooperativeOfferKind? PreviewOffer(object owner, MonitoringResult result)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Idle) || ExactLedger(result) is not { } ledger) return null;
            if(!Clock(out var now)) {RetireCore();return null;}
            return Qualify(Measure(result,ledger,now));
        }
    }

    public ChromeCooperativeGuide? ConfirmChromeAndApprove(object owner, MonitoringResult result,
        bool userConfirmedChromeAndSameWorkloadAndProtectedApps)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Idle))return null;
            if(!userConfirmedChromeAndSameWorkloadAndProtectedApps || ExactLedger(result) is not { } ledger ||
                !Clock(out var now) || Measure(result,ledger,now) is not { } observed || Qualify(observed) is not { } kind ||
                !Clock(out _approved) || !Aligned(observed.End,_approved,Fresh))
            { RetireCore();return null; }
            _baseline=observed;_baselineKind=kind;_stage=Stage.Approved;
            return new("Chrome: откройте «Настройки → Производительность». Сохраните незавершённую работу и добавьте рабочие сайты в список «Всегда оставлять эти сайты активными». Только если подходит, вручную выберите штатный режим экономии памяти для неиспользуемых вкладок; они могут перезагрузиться. OBS, RustDesk, Spotify и игру оставьте работающими. Opti открывает только эту инструкцию по вашему запросу, не читает и не закрывает рабочие вкладки, не меняет режим и не закрывает приложения.",
                new("https://support.google.com/chrome/answer/12929150"));
        }
    }

    public bool ConfirmOwnChoice(object owner,ChromeCooperativeChoice choice,bool sameWorkloadAndProtectedApps)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Approved)) return false;
            if(choice!=ChromeCooperativeChoice.OwnMemorySaverChangeWithProtectedSites || !sameWorkloadAndProtectedApps ||
                !Clock(out _confirmed) || !Aligned(_approved,_confirmed,Fresh))
            {RetireCore();return false;}
            _stage=Stage.Confirmed;return true;
        }
    }

    public ChromeCooperativeComparison? ObserveNext(object owner,MonitoringResult result)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Confirmed) || _baseline is not { } before || _baselineKind is not { } kind) return null;
            if(!Clock(out var now) || !Aligned(_approved,now,MaxTrial) || !Aligned(_confirmed,now,MaxTrial))
            {RetireCore();return new(null,null);}
            if(ExactLedger(result) is not { } ledger || ledger.StartTick<=_confirmed.Tick ||
                result.StartedUtc<=_confirmed.Utc) return null;
            // Do not wait for a later favourable result after the first actual eligible
            // complete window. Missing measurements or changed power are unconfirmed.
            RetireCore();
            if(Measure(result,ledger,now) is not { } after || !Aligned(_confirmed,after.Start,MaxTrial) ||
                (kind==ChromeCooperativeOfferKind.RepeatedPressurePageInput && after.Reading.PageBursts is not { MeasuredPolls:59 }) ||
                before.Reading.AcObserved!=after.Reading.AcObserved || !Clock(out var terminal) ||
                !Aligned(_approved,terminal,MaxTrial) || !Aligned(after.End,terminal,Fresh))
                return new(null,null);
            return new(before.Reading,after.Reading) { Kind=kind };
        }
    }
}
