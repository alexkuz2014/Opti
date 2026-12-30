namespace Opti.Workflow.Monitoring;

public enum ChromeCooperativeChoice { Unknown, OwnMemorySaverChangeWithProtectedSites, NoChangeOrOtherWorkloadChange }
public sealed record ChromeCooperativeGuide(string Instructions, Uri OfficialSupport);
public sealed record ChromeCooperativeMemoryWindow(int PressurePolls, int MeasuredPolls,
    double MinimumAvailableMiB, double AverageCommitPercent, bool AcObserved);
public sealed record ChromeCooperativeComparison(ChromeCooperativeMemoryWindow? Before, ChromeCooperativeMemoryWindow? After)
{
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
    private void RetireCore() { _stage=Stage.Retired;_baseline=null; }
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
                if(MemoryReadEvidence.Pressure(ram,commit)) pressure++;
                minAvailable=Math.Min(minAvailable,available);commitSum+=commit;
            }
            return new(start,end,new(pressure,60,minAvailable,commitSum/60,counts.AcSamples==60));
        }
        catch(Exception) { return null; }
    }

    public bool CanOffer(object owner, MonitoringResult result)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Idle) || ExactLedger(result) is not { } ledger) return false;
            if(!Clock(out var now)) {RetireCore();return false;}
            // Review threshold is descriptive, not proof Chrome is running or consuming memory.
            return Measure(result,ledger,now)?.Reading.PressurePolls>=24;
        }
    }

    public ChromeCooperativeGuide? ConfirmChromeAndApprove(object owner, MonitoringResult result,
        bool userConfirmedChromeAndSameWorkloadAndProtectedApps)
    {
        lock(_gate)
        {
            if(!Current(owner,Stage.Idle))return null;
            if(!userConfirmedChromeAndSameWorkloadAndProtectedApps || ExactLedger(result) is not { } ledger ||
                !Clock(out var now) || Measure(result,ledger,now) is not { Reading.PressurePolls:>=24 } observed ||
                !Clock(out _approved) || !Aligned(observed.End,_approved,Fresh))
            { RetireCore();return null; }
            _baseline=observed;_stage=Stage.Approved;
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
            if(!Current(owner,Stage.Confirmed) || _baseline is not { } before) return null;
            if(!Clock(out var now) || !Aligned(_approved,now,MaxTrial) || !Aligned(_confirmed,now,MaxTrial))
            {RetireCore();return new(null,null);}
            if(ExactLedger(result) is not { } ledger || ledger.StartTick<=_confirmed.Tick ||
                result.StartedUtc<=_confirmed.Utc) return null;
            // Do not wait for a later favourable result after the first actual eligible
            // complete window. Missing measurements or changed power are unconfirmed.
            RetireCore();
            if(Measure(result,ledger,now) is not { } after || !Aligned(_confirmed,after.Start,MaxTrial) ||
                before.Reading.AcObserved!=after.Reading.AcObserved || !Clock(out var terminal) ||
                !Aligned(_approved,terminal,MaxTrial) || !Aligned(after.End,terminal,Fresh))
                return new(null,null);
            return new(before.Reading,after.Reading);
        }
    }
}
