namespace Opti.Workflow.Monitoring;

// Human observations from Steam's own Downloads view, never inferred from process labels or network throughput.
internal enum PassiveLatencySteamState
{
    Unknown, DownloadingDuringGame, ManualPauseOfSameUnfinishedDownload,
    AutomaticPauseOrGameLaunch, DownloadCompletedOrPatchPhaseChanged,
    NetworkDownloadDuringGame, ManualLowerLimitOfSameContinuingNetworkDownload,
}
internal enum PassiveLatencySteamOutcome { Unconfirmed, NoClearChange, FewerElevatedReadPolls, MoreElevatedReadPolls, FewerElevatedWritePolls, MoreElevatedWritePolls, ReadActivityOnly, WriteActivityOnly }
internal sealed record PassiveLatencySteamGuidance(string Title, string Instructions, Uri OfficialSupport);
internal sealed record PassiveLatencySteamComparison(PassiveLatencySteamOutcome Outcome,
    int? BeforeMeasured = null, int? BeforeElevated = null, int? AfterMeasured = null, int? AfterElevated = null,
    SteamLatencyDirection? Direction = null, SteamActivityComparison? Activity = null)
{
    public bool CanAttributeSteamCause => false;
    public bool CanAttributePauseEffect => false;
    public bool CanClaimSharedPhysicalDiskContention => false;
    public bool CanClaimFpsBenefit => false;
    public bool CanClaimProtectedQualityMeasured => false;
}

/// <summary>One local, user-assisted, reversible action route. Existing accepted passive windows
/// may justify a user-controlled manual pause or lower bandwidth limit of the same unfinished download, not automatic process/network manipulation. No command,
/// file, launcher, account, process name, hidden API or URL from input is accepted.</summary>
internal sealed class PassiveLatencySteamReview(TimeProvider clock, object owner)
{
    internal sealed record OfferToken(int Measured, int Elevated, SteamLatencyDirection Direction);
    private readonly record struct ClockPoint(long Timestamp, DateTimeOffset Utc, long Frequency);
    private sealed record Observation(ClockPoint Start, ClockPoint End, int Measured, int Elevated, bool Ac, SteamLatencyDirection Direction, SteamActivityWindow? Activity);
    internal static readonly Uri OfficialSupport = new("https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C");
    internal static readonly Uri RateLimitSupport = new("https://help.steampowered.com/en/faqs/view/163C-7C89-406E-2F63");
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2), MaxTrial = TimeSpan.FromMinutes(15);
    private const double WriteLatencyReviewMilliseconds = 20; // review threshold, not a component fault limit
    private readonly object _gate = new();
    private OfferToken? _offer;
    private Observation? _baseline;
    private ClockPoint _offered, _approvedPoint;
    private ClockPoint? _lastClock;
    private bool _approved, _finished, _clockInvalid;
    private PassiveLatencySteamState _offeredState;

    private static bool Aligned(ClockPoint from, ClockPoint to, TimeSpan maximum)
    {
        if (from.Frequency <= 0 || from.Frequency != to.Frequency || from.Timestamp < 0 || to.Timestamp < from.Timestamp ||
            from.Utc == default || to.Utc == default || from.Utc.Offset != TimeSpan.Zero || to.Utc.Offset != TimeSpan.Zero || to.Utc < from.Utc) return false;
        // Use the pinned frequency rather than TimeProvider.GetElapsedTime, which
        // would reinterpret old timestamps if a supplied clock changed frequency.
        decimal ticks = ((decimal)to.Timestamp - from.Timestamp) * TimeSpan.TicksPerSecond / from.Frequency;
        var wall = to.Utc-from.Utc;
        return ticks <= maximum.Ticks && wall <= maximum && Math.Abs(ticks-wall.Ticks) <= TimeSpan.FromSeconds(2).Ticks;
    }
    private bool TryClock(out ClockPoint point)
    {
        point = default;
        if (_clockInvalid) return false;
        try
        {
            long frequency = clock.TimestampFrequency;
            var sample = new ClockPoint(clock.GetTimestamp(),clock.GetUtcNow(),frequency);
            if (clock.TimestampFrequency != frequency || frequency <= 0 || sample.Timestamp < 0 || sample.Utc == default ||
                sample.Utc.Offset != TimeSpan.Zero || _lastClock is { } last && !Aligned(last,sample,MaxTrial))
            { _clockInvalid = _finished = true; return false; }
            point = sample; _lastClock = sample; return true;
        }
        catch (Exception) { _clockInvalid = _finished = true; return false; }
    }

    private Observation? MeasureRead(MonitoringResult window, MonitoringReadDomain domain, ClockPoint now, bool allowActivityOnly = false)
    {
        if (!ReferenceEquals(domain.Clock,clock) || window.Duration != MonitoringDuration.Minutes5 || window.Cancelled ||
            MonitoringTimingLedger.ForExactResult(window) is not { } ledger || !ledger.MatchesClockOwner(domain) ||
            ledger.Frequency != now.Frequency || ledger.Slots.Count != 60 || window.ExpectedSamples != 60 ||
            window.AttemptedSamples != 60 || window.SkippedSamples != 0) return null;
        var start=new ClockPoint(ledger.StartTick,window.StartedUtc,ledger.Frequency);
        var end=new ClockPoint(ledger.EndTick,window.EndedUtc,ledger.Frequency);
        if (!Aligned(start,end,TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5))) || !Aligned(end,now,Fresh)) return null;
        var measurement = MemoryReadEvidence.Assess(window, now.Utc);
        var power = PowerSourceEvidence.Assess(window, now.Utc);
        if (!measurement.HasReadCoverage || measurement.ActiveReadLatencyCoveredSlots is not (>= 0 and <= 60) ||
            (!allowActivityOnly && measurement.ActiveReadLatencyCoveredSlots < 20) ||
            measurement.Rows is not { } rows || power.Coverage != PowerSourceCoverage.Complete ||
            power.Counts is not { } counts || (counts.AcSamples > 0) == (counts.BatterySamples > 0)) return null;
        // Reconstruct the existing joint polling receipt from the exact local ledger's
        // completed, actual-read bracketed metrics; dispatch-only or copied results cannot qualify.
        // Intervals preceding PDH reads are still not event timestamps or per-process activity.
        var reconstructed = new int[4,5];
        bool activityConsistent = true;
        for (int i=0;i<ledger.Slots.Count;i++)
        {
            var slot=ledger.Slots[i];
            if (slot.Slot != i || slot.State != MonitoringSlotState.Completed || slot.ActualRead is not { } actual ||
                slot.DispatchObservation is not { } dispatch || actual.Start < dispatch.Start || actual.End < actual.Start ||
                actual.End > dispatch.End || actual.Start < ledger.StartTick || actual.End >= ledger.EndTick) return null;
            bool Read(MonitoringMetric metric,out double value)
            {
                var m=slot.Metrics.Single(x=>x.Metric==metric); value=m.Value.GetValueOrDefault();
                return m.Availability==MonitoringAvailability.Available && m.Value.HasValue &&
                    MetricAccumulator.IsValidValue(metric,value) && value<=1e15;
            }
            bool hasOperations = Read(MonitoringMetric.DiskReadOperationsPerSecond,out double ops);
            bool hasLatency = Read(MonitoringMetric.DiskAverageReadLatencyMilliseconds,out double latency);
            // Idle/missing operation readings cannot carry measured active latency.
            // Keep the historical latency path intact, but do not use inconsistent
            // readings for the new activity-only evidence.
            if (hasLatency && (!hasOperations || ops == 0)) activityConsistent = false;
            if (!Read(MonitoringMetric.MemoryUsedPercent,out double ram) || !Read(MonitoringMetric.CommitUsedPercent,out double commit) ||
                !Read(MonitoringMetric.MemoryPagesInputPerSecond,out double pages)) continue;
            int pattern=(int)((MemoryReadEvidence.Pressure(ram,commit),pages>0) switch
            {
                (true,true)=>MemoryPagePattern.PressureAndInput, (true,false)=>MemoryPagePattern.PressureWithoutInput,
                (false,true)=>MemoryPagePattern.InputWithoutPressure, _=>MemoryPagePattern.NeitherAboveReviewThreshold,
            });
            int state=!hasOperations?0 : ops==0?1 :
                !hasLatency?2 :
                latency<MemoryReadEvidence.ReadLatencyReviewMilliseconds?3:4;
            reconstructed[pattern,state]++;
        }
        foreach(var row in rows)
        {
            int i=(int)row.Pattern;
            if(reconstructed[i,0]!=row.ReadActivityUnknownSlots || reconstructed[i,1]!=row.NoReadSlots ||
               reconstructed[i,2]!=row.ActiveReadLatencyUnknownSlots || reconstructed[i,3]!=row.ActiveReadBelowReviewSlots ||
               reconstructed[i,4]!=row.ActiveReadElevatedSlots) return null;
        }
        int measured = rows.Sum(r => r.ActiveReadLatencySlots), elevated = rows.Sum(r => r.ActiveReadElevatedSlots);
        if (elevated < 0 || elevated > measured) return null;
        // These are the exact reconstructed joint memory/read context polls,
        // not an assumed physical disk or process attribution.
        int active = rows.Sum(r => r.ActiveReadSlots), known = active + rows.Sum(r => r.NoReadSlots);
        var activity = new SteamActivityWindow(known,active,measured);
        return new(start,end,measured,elevated,counts.AcSamples > 0,SteamLatencyDirection.Read,
            activityConsistent && activity.IsQualified ? activity : null);
    }

    // Write latency is already supplied by the existing ordinary Windows probe.
    // The local timing ledger binds the active-operation and latency values to the
    // same completed poll; their preceding PDH intervals are not operation timestamps.
    // Unlike the historical read path, this route does not need memory-page counters.
    // Require >=80% qualified context and >=80% latency coverage among known
    // active slots, allowing the ordinary PDH warmup gap without treating it as zero.
    private Observation? MeasureWrite(MonitoringResult window, MonitoringReadDomain domain, ClockPoint now, bool allowActivityOnly = false)
    {
        if (!ReferenceEquals(domain.Clock,clock) || window.Duration != MonitoringDuration.Minutes5 || window.Cancelled ||
            MonitoringTimingLedger.ForExactResult(window) is not { } ledger || !ledger.MatchesClockOwner(domain) ||
            ledger.Frequency != now.Frequency || ledger.Slots.Count != 60 || window.ExpectedSamples != 60 ||
            window.AttemptedSamples != 60 || window.SkippedSamples != 0 ||
            window.Elapsed < TimeSpan.FromMinutes(5) || window.Elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5))) return null;
        var start = new ClockPoint(ledger.StartTick,window.StartedUtc,ledger.Frequency);
        var end = new ClockPoint(ledger.EndTick,window.EndedUtc,ledger.Frequency);
        if (!Aligned(start,end,TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5))) || !Aligned(end,now,Fresh)) return null;
        var details = DiagnosticDecisionEngine.ValidatedDetails(window,null,now.Utc);
        var power = PowerSourceEvidence.Assess(window,now.Utc);
        if (!details.LedgerValid || !details.ClockAligned || power.Coverage != PowerSourceCoverage.Complete ||
            power.Counts is not { } counts || (counts.AcSamples > 0) == (counts.BatterySamples > 0)) return null;
        var opsSummary = details.Metrics.Single(m => m.Metric == MonitoringMetric.DiskWriteOperationsPerSecond);
        var latencySummary = details.Metrics.Single(m => m.Metric == MonitoringMetric.DiskAverageWriteLatencyMilliseconds);
        int known = 0, idle = 0, active = 0, measured = 0, elevated = 0;
        for (int i=0;i<ledger.Slots.Count;i++)
        {
            var slot=ledger.Slots[i];
            if (slot.Slot != i || slot.State != MonitoringSlotState.Completed || slot.ActualRead is not { } actual ||
                slot.DispatchObservation is not { } dispatch || actual.Start < dispatch.Start || actual.End < actual.Start ||
                actual.End > dispatch.End || actual.Start < ledger.StartTick || actual.End >= ledger.EndTick) return null;
            bool Read(MonitoringMetric metric,out double value)
            {
                var m=slot.Metrics.Single(x=>x.Metric==metric); value=m.Value.GetValueOrDefault();
                return m.Availability==MonitoringAvailability.Available && m.Value.HasValue &&
                    MetricAccumulator.IsValidValue(metric,value) && value<=1e15;
            }
            bool hasLatency = Read(MonitoringMetric.DiskAverageWriteLatencyMilliseconds,out double latency);
            if (!Read(MonitoringMetric.DiskWriteOperationsPerSecond,out double ops))
            { if (hasLatency) return null; continue; }
            known++;
            if (ops == 0) { if (hasLatency) return null; idle++; continue; }
            active++;
            if (!hasLatency) continue;
            measured++;
            if (latency >= WriteLatencyReviewMilliseconds) elevated++;
        }
        // The exact aggregate must agree with the local active-slot count. A latency
        // value on an idle poll is not accepted as active-write evidence.
        if (measured is < 0 or > 60 || (!allowActivityOnly && measured < 20) || opsSummary.ValidSamples != known ||
            latencySummary.ValidSamples != measured || idle + measured < 48 ||
            measured*100 < active*80 || elevated < 0 || elevated > measured) return null;
        return new(start,end,measured,elevated,counts.AcSamples > 0,SteamLatencyDirection.Write,new(known,active,measured));
    }

    private static bool Qualifies(Observation? observed) => observed is not null &&
        observed.Elevated >= 10 && observed.Elevated*100 >= observed.Measured*40;

    // Preserve the established read route when it qualifies. A write-only offer
    // is an additional capability, not a way to switch metrics after approval.
    private Observation? SelectBaseline(MonitoringResult window, MonitoringReadDomain domain, ClockPoint now)
    {
        var read=MeasureRead(window,domain,now);
        if (Qualifies(read)) return read;
        var write=MeasureWrite(window,domain,now);
        return Qualifies(write) ? write : null;
    }

    // A pressure preview never fabricates a human Steam state or reserves an offer.
    // The local clock safety ledger still rejects regression/frequency drift.
    internal SteamLatencyDirection? PreviewPressure(object currentOwner, MonitoringResult baseline, MonitoringReadDomain domain)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(owner,currentOwner) || _offer is not null || _finished) return null;
            try
            {
                return TryClock(out var now) ? SelectBaseline(baseline,domain,now)?.Direction : null;
            }
            catch (Exception) { return null; }
        }
    }

    internal OfferToken? Offer(object currentOwner, MonitoringResult baseline, MonitoringReadDomain domain,
        PassiveLatencySteamState confirmedClientState, bool sameActiveWorkloadReported)
    {
        lock (_gate)
        {
            if (owner is null || !ReferenceEquals(owner,currentOwner) || _offer is not null || _finished ||
                confirmedClientState is not (PassiveLatencySteamState.DownloadingDuringGame or PassiveLatencySteamState.NetworkDownloadDuringGame) || !sameActiveWorkloadReported) return null;
            try
            {
                if (!TryClock(out var now)) return null; var observed = SelectBaseline(baseline,domain,now);
                // At least 10 elevated actual polls and at least 40% of measured
                // active polls in one direction. No component-fault inference.
                if (observed is null) return null;
                if (!TryClock(out _offered) || !Aligned(observed.End,_offered,Fresh)) return null; _baseline = observed;
                _offeredState = confirmedClientState;
                return _offer = new(observed.Measured, observed.Elevated, observed.Direction);
            }
            catch (Exception) { return null; }
        }
    }

    internal PassiveLatencySteamGuidance? Approve(object currentOwner, OfferToken exactOffer, bool accepted,
        PassiveLatencySteamState currentClientState)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(owner,currentOwner) || _offer is null || !ReferenceEquals(_offer,exactOffer) || _finished || _approved) return null;
            // Exactly one decision from the owner, including a declined or stale offer.
            _finished = true;
            try
            {
                if (!accepted || !TryClock(out var now) || !Aligned(_offered,now,Fresh) || currentClientState != _offeredState ||
                    _baseline is not { } b || !Aligned(b.End,now,Fresh)) return null;
                _approved = true; _finished = false; _approvedPoint = now;
                if (_offeredState == PassiveLatencySteamState.NetworkDownloadDuringGame)
                    return new("Ограничить скорость загрузки Steam вручную",
                        "Только если та же необязательная загрузка Steam ещё получает данные по сети (не установка или копирование): запомните прежний лимит, вручную задайте меньший в настройках скачивания Steam. Не останавливайте загрузку, игру, OBS, RustDesk или Spotify. Подтвердите только если загрузка продолжает получать данные с новым лимитом; если она завершилась, приостановилась или сменилась фаза, не подтверждайте. После сравнения при необходимости вручную верните запомненный лимит. Лимит действует на загрузки клиента Steam, не на игру. Opti самостоятельно ничего не меняет.", RateLimitSupport);
                return new("Приостановить текущую загрузку Steam вручную",
                    "Откройте раздел «Загрузки» в Steam, вручную поставьте на паузу ту же незавершённую загрузку и убедитесь, что она осталась незавершённой. Если Steam приостановил загрузку автоматически при запуске игры, загрузка завершилась или перешла к установке, копированию либо другой фазе, не подтверждайте проверку. Сохраните тот же игровой сценарий, RustDesk, Spotify и OBS оставьте работающими. После проверки при желании вручную возобновите загрузку. Opti самостоятельно ничего не меняет.", OfficialSupport);
            }
            catch (Exception) { return null; }
        }
    }

    internal PassiveLatencySteamComparison Verify(object currentOwner, OfferToken exactOffer, MonitoringResult after, MonitoringReadDomain domain,
        PassiveLatencySteamState confirmedClientState, bool sameActiveWorkloadReported, bool protectedAppsContinuedReported)
    {
        PassiveLatencySteamComparison Unknown() => new(PassiveLatencySteamOutcome.Unconfirmed);
        lock (_gate)
        {
            if (!ReferenceEquals(owner,currentOwner) || !ReferenceEquals(_offer,exactOffer) || !_approved || _finished) return Unknown();
            _finished = true; // one terminal readback, not a retry or a second user mode
            try
            {
                if (!TryClock(out var now) || !Aligned(_approvedPoint,now,MaxTrial) ||
                    confirmedClientState != (_offeredState == PassiveLatencySteamState.NetworkDownloadDuringGame
                        ? PassiveLatencySteamState.ManualLowerLimitOfSameContinuingNetworkDownload
                        : PassiveLatencySteamState.ManualPauseOfSameUnfinishedDownload) || !sameActiveWorkloadReported || !protectedAppsContinuedReported ||
                    _baseline is not { } b) return Unknown();
                var a = b.Direction == SteamLatencyDirection.Read ? MeasureRead(after,domain,now,allowActivityOnly:true) : MeasureWrite(after,domain,now,allowActivityOnly:true);
                if (a is null || a.Ac != b.Ac || !Aligned(_approvedPoint,a.Start,MaxTrial) || !Aligned(b.End,a.Start,MaxTrial) ||
                    !TryClock(out var terminal) || !Aligned(_approvedPoint,terminal,MaxTrial) || !Aligned(a.End,terminal,Fresh)) return Unknown();
                if (a.Measured < 20)
                {
                    if (b.Activity is not { } beforeActivity || a.Activity is not { } afterActivity) return Unknown();
                    var activity = new SteamActivityComparison(beforeActivity,afterActivity);
                    if (!activity.IsQualified) return Unknown();
                    // Zero/few active latency polls do not mean measured zero
                    // latency. Return operation-activity counts in a separate
                    // receipt; all latency comparison fields remain absent.
                    return new(b.Direction == SteamLatencyDirection.Read ? PassiveLatencySteamOutcome.ReadActivityOnly :
                        PassiveLatencySteamOutcome.WriteActivityOnly, Direction:b.Direction, Activity:activity);
                }
                // System-wide covered active poll percentages of the same direction, not per-process
                // activity, one physical disk, causal pause effect, latency p95 or game frames.
                // 20 percentage points is a conservative presentation margin, not statistical significance.
                double difference = 100d*b.Elevated/b.Measured - 100d*a.Elevated/a.Measured;
                var result = (b.Direction,difference) switch
                {
                    (SteamLatencyDirection.Read, >=20) => PassiveLatencySteamOutcome.FewerElevatedReadPolls,
                    (SteamLatencyDirection.Read, <=-20) => PassiveLatencySteamOutcome.MoreElevatedReadPolls,
                    (SteamLatencyDirection.Write, >=20) => PassiveLatencySteamOutcome.FewerElevatedWritePolls,
                    (SteamLatencyDirection.Write, <=-20) => PassiveLatencySteamOutcome.MoreElevatedWritePolls,
                    _ => PassiveLatencySteamOutcome.NoClearChange,
                };
                return new(result,b.Measured,b.Elevated,a.Measured,a.Elevated,b.Direction);
            }
            catch (Exception) { return Unknown(); }
        }
    }
}
