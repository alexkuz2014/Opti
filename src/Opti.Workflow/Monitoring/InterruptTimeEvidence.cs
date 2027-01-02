namespace Opti.Workflow.Monitoring;

/// <summary>Fixed, bounded aggregate of one completed system observation. These are CPU-time
/// percentages from accepted PDH reads (including only CPU bursts on the DEC route),
/// not ISR/DPC durations, event counts, frame timings or driver identity.</summary>
internal sealed record InterruptTimeSignal(MonitoringMetric Metric, int CoveredSamples, int PlannedSamples,
    int ElevatedSamples, int SeparatedHighGroups, double MaximumPercent);

// Only joint *poll* counts; interval boundaries for the counters are still unconfirmed.
// A positive coincidence never establishes a driver, elapsed interrupt latency or frame cause.
internal sealed record InterruptCpuJointSignal(MonitoringMetric Metric, int CoveredSamples, int PlannedSamples,
    int HighCpuSamples, double HighCpuInterruptMaximum, int LowCpuSamples, double LowCpuInterruptMaximum);

/// <summary>Reuses the existing exact, local, immutable timing sidecar; no new native query,
/// per-poll accumulation, retained timestamps, process identities or target frame evidence.</summary>
internal static class InterruptTimeEvidence
{
    // Same provisional review threshold as the existing mean-based DPC/ISR rule. The
    // repeated-sample gate is a conservative prompt for measurement, not a hardware limit.
    internal const double ReviewPercent = 10;
    // Same provisional criterion as the existing CPU mean rule, with an explicit
    // lower separation threshold to avoid threshold chatter becoming two groups.
    internal const double CpuReviewPercent = 85;
    internal const double CpuGroupSeparationPercent = 70;
    private const int MinimumElevatedSamples = 3;
    private const int MinimumSeparatedGroups = 2;

    internal static IReadOnlyList<InterruptTimeSignal> Assess(MonitoringResult exactSource,
        DateTimeOffset checkedThroughUtc)
    => Assess(exactSource, checkedThroughUtc, false);

    // Keep historical flight recorder semantics unchanged: only DEC consumes CPU groups.
    internal static IReadOnlyList<InterruptTimeSignal> AssessDecisionSignals(MonitoringResult exactSource,
        DateTimeOffset checkedThroughUtc) => Assess(exactSource, checkedThroughUtc, true);

    private static IReadOnlyList<InterruptTimeSignal> Assess(MonitoringResult exactSource,
        DateTimeOffset checkedThroughUtc, bool includeCpu)
    {
        try { return AssessCore(exactSource, checkedThroughUtc, includeCpu); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException or NullReferenceException)
        { return []; } // optional evidence may not erase the ordinary observation
    }

    private static IReadOnlyList<InterruptTimeSignal> AssessCore(MonitoringResult exactSource, DateTimeOffset checkedThroughUtc, bool includeCpu)
    {
        if (MonitoringTimingLedger.ForExactResult(exactSource) is not { } ledger ||
            exactSource.Cancelled || exactSource.ExpectedSamples is < 12 or > 720 ||
            ledger.Slots.Count != exactSource.ExpectedSamples ||
            ledger.Frequency <= 0 ||
            exactSource.Elapsed < TimeSpan.FromMinutes((int)exactSource.Duration) ||
            exactSource.Elapsed > TimeSpan.FromMinutes((int)exactSource.Duration).Add(TimeSpan.FromSeconds(5)))
            return [];
        var validated = DiagnosticDecisionEngine.ValidatedDetails(exactSource, null, checkedThroughUtc);
        if (!validated.LedgerValid || !validated.ClockAligned ||
            ledger.Slots.Count(s => s.State == MonitoringSlotState.Skipped) != exactSource.SkippedSamples ||
            ledger.Slots.Count(s => s.State is MonitoringSlotState.Completed or MonitoringSlotState.Failed or MonitoringSlotState.Unknown)
                != exactSource.AttemptedSamples)
            return [];

        var signals = new List<InterruptTimeSignal>(includeCpu ? 3 : 2);
        int metricCount = Enum.GetValues<MonitoringMetric>().Length;
        foreach (var metric in includeCpu
            ? new[] { MonitoringMetric.DpcPercent, MonitoringMetric.InterruptPercent, MonitoringMetric.CpuPercent }
            : new[] { MonitoringMetric.DpcPercent, MonitoringMetric.InterruptPercent })
        {
            bool cpu = metric == MonitoringMetric.CpuPercent;
            double high = cpu ? CpuReviewPercent : ReviewPercent;
            double low = cpu ? CpuGroupSeparationPercent : ReviewPercent;
            if (validated.Metrics.SingleOrDefault(r => r.Metric == metric) is not { ValidSamples: >= 12 } aggregate ||
                aggregate.CoveragePercent < 80 || aggregate.Maximum is not double globalMax ||
                aggregate.Minimum is not double globalMin || aggregate.Average is not double globalMean ||
                cpu && (globalMean >= high || globalMax < high))
                continue;
            int valid = 0, qualified = 0, elevated = 0, groups = 0;
            double min = 0, max = 0, mean = 0, qualifiedMax = 0;
            bool knownLowAfterHigh = false, consistent = true;
            for (int i = 0; i < ledger.Slots.Count; i++)
            {
                var slot = ledger.Slots[i];
                if (slot.Slot != i) { consistent = false; break; }
                if (slot.State != MonitoringSlotState.Completed) continue;
                // The ledger projects metrics in enum order; reject unexpected shape instead of
                // accepting a duplicate/mislabeled counter. No per-slot allocation.
                if (slot.Metrics.Count != metricCount ||
                    slot.Metrics[(int)metric].Metric != metric) { consistent = false; break; }
                var row = slot.Metrics[(int)metric];
                if (row.Availability != MonitoringAvailability.Available) continue;
                if (row.Value is not double value || !MetricAccumulator.IsValidValue(metric, value) ||
                    row.Meaning != MonitoringTimeMeaning.IntervalBoundsUnconfirmed) { consistent = false; break; }
                if (++valid == 1) min = max = mean = value;
                else { min = Math.Min(min, value); max = Math.Max(max, value); mean += (value - mean) / valid; }

                // Dispatch timestamps alone are not proof that the provider read occurred. A
                // completed but unbracketed reading remains in aggregate consistency, not this cue.
                if (slot.ActualRead is not { } actual || slot.DispatchObservation is not { } dispatch ||
                    actual.Start < dispatch.Start || actual.End < actual.Start || actual.End > dispatch.End ||
                    actual.Start < ledger.StartTick || actual.End >= ledger.EndTick) continue;
                qualified++;
                qualifiedMax = Math.Max(qualifiedMax, value);
                if (value >= high)
                {
                    elevated++;
                    // Unknown/skipped samples do not establish separation. A known low read
                    // after a high group must be seen before counting the next group.
                    if (groups == 0 || knownLowAfterHigh) groups++;
                    knownLowAfterHigh = false;
                }
                else if (groups > 0 && value < low) knownLowAfterHigh = true;
            }
            // Check the existing aggregate against the same ledger's valid counter values.
            // This refuses a partial/mismatched projection without inventing a missing zero.
            if (!consistent || valid != aggregate.ValidSamples ||
                Math.Abs(min - globalMin) > 1e-8 || Math.Abs(max - globalMax) > 1e-8 || Math.Abs(mean - globalMean) > 1e-8 ||
                qualified * 100 < exactSource.ExpectedSamples * 80 ||
                elevated < MinimumElevatedSamples || groups < MinimumSeparatedGroups) continue;
            signals.Add(new(metric, qualified, exactSource.ExpectedSamples, elevated, groups, qualifiedMax));
        }
        return signals.AsReadOnly();
    }

    // The DEC only requests this after independent covered CPU and interrupt cues exist.
    // Reuse the exact accepted ledger: no extra query, metric acquisition or per-poll work.
    // Never use subtraction or add DPC to ISR; all are separately measured system counters.
    internal static InterruptCpuJointSignal? AssessJoint(MonitoringResult exactSource,
        MonitoringMetric interrupt, DateTimeOffset checkedThroughUtc)
    {
        try
        {
            if (interrupt is not (MonitoringMetric.DpcPercent or MonitoringMetric.InterruptPercent) ||
                MonitoringTimingLedger.ForExactResult(exactSource) is not { } ledger || exactSource.Cancelled ||
                exactSource.ExpectedSamples is < 12 or > 720 || ledger.Slots.Count != exactSource.ExpectedSamples ||
                ledger.Frequency <= 0 || exactSource.Elapsed < TimeSpan.FromMinutes((int)exactSource.Duration) ||
                exactSource.Elapsed > TimeSpan.FromMinutes((int)exactSource.Duration).Add(TimeSpan.FromSeconds(5))) return null;
            var validated = DiagnosticDecisionEngine.ValidatedDetails(exactSource, null, checkedThroughUtc);
            if (!validated.LedgerValid || !validated.ClockAligned ||
                ledger.Slots.Count(s => s.State == MonitoringSlotState.Skipped) != exactSource.SkippedSamples ||
                ledger.Slots.Count(s => s.State is MonitoringSlotState.Completed or MonitoringSlotState.Failed or MonitoringSlotState.Unknown)
                    != exactSource.AttemptedSamples ||
                validated.Metrics.SingleOrDefault(r => r.Metric == MonitoringMetric.CpuPercent) is not { ValidSamples: >= 12, CoveragePercent: >= 80 } cpuAggregate ||
                validated.Metrics.SingleOrDefault(r => r.Metric == interrupt) is not { ValidSamples: >= 12, CoveragePercent: >= 80 } interruptAggregate)
                return null;

            var cpu = new JointAggregate(); var irq = new JointAggregate();
            int covered = 0, highCpu = 0, lowCpu = 0;
            double highMaximum = 0, lowMaximum = 0;
            int metrics = Enum.GetValues<MonitoringMetric>().Length;
            for (int i = 0; i < ledger.Slots.Count; i++)
            {
                var slot = ledger.Slots[i];
                if (slot.Slot != i) return null;
                if (slot.State != MonitoringSlotState.Completed) continue;
                if (slot.Metrics.Count != metrics ||
                    !cpu.TryAccept(slot.Metrics[(int)MonitoringMetric.CpuPercent], MonitoringMetric.CpuPercent, out var cpuValue) ||
                    !irq.TryAccept(slot.Metrics[(int)interrupt], interrupt, out var interruptValue)) return null;
                if (cpuValue is not double c || interruptValue is not double d ||
                    slot.ActualRead is not { } actual || slot.DispatchObservation is not { } dispatch ||
                    actual.Start < dispatch.Start || actual.End < actual.Start || actual.End > dispatch.End ||
                    actual.Start < ledger.StartTick || actual.End >= ledger.EndTick) continue;
                covered++;
                if (d < ReviewPercent) continue;
                if (c >= CpuReviewPercent) { highCpu++; highMaximum = Math.Max(highMaximum, d); }
                else if (c < CpuGroupSeparationPercent) { lowCpu++; lowMaximum = Math.Max(lowMaximum, d); }
            }
            if (!cpu.Matches(cpuAggregate) || !irq.Matches(interruptAggregate) ||
                covered * 100 < exactSource.ExpectedSamples * 80 ||
                highCpu < MinimumElevatedSamples && lowCpu < MinimumElevatedSamples) return null;
            return new(interrupt, covered, exactSource.ExpectedSamples, highCpu, highMaximum, lowCpu, lowMaximum);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException or NullReferenceException)
        { return null; }
    }

    private struct JointAggregate
    {
        private int _valid;
        private double _min, _max, _mean;
        internal bool TryAccept(MonitoringTimedMetric row, MonitoringMetric metric, out double? value)
        {
            value = null;
            if (row.Metric != metric) return false;
            if (row.Availability != MonitoringAvailability.Available) return true;
            if (row.Value is not double d || !MetricAccumulator.IsValidValue(metric, d) ||
                row.Meaning != MonitoringTimeMeaning.IntervalBoundsUnconfirmed) return false;
            value = d;
            if (++_valid == 1) _min = _max = _mean = d;
            else { _min = Math.Min(_min, d); _max = Math.Max(_max, d); _mean += (d - _mean) / _valid; }
            return true;
        }
        internal bool Matches(MonitoringMetricSummary summary) => _valid == summary.ValidSamples &&
            summary.Minimum is double min && summary.Maximum is double max && summary.Average is double mean &&
            Math.Abs(_min - min) <= 1e-8 && Math.Abs(_max - max) <= 1e-8 && Math.Abs(_mean - mean) <= 1e-8;
    }

    // Only the report's bounded copy may carry the original exact source along. A clone alone
    // has no ledger. Scalar chronology and the validated metric row must still agree.
    internal static bool SameWindow(MonitoringResult a, MonitoringResult b) =>
        a.Duration == b.Duration && a.StartedUtc == b.StartedUtc && a.EndedUtc == b.EndedUtc &&
        a.Elapsed == b.Elapsed && a.SamplingInterval == b.SamplingInterval &&
        a.ExpectedSamples == b.ExpectedSamples && a.AttemptedSamples == b.AttemptedSamples &&
        a.SkippedSamples == b.SkippedSamples && a.Cancelled == b.Cancelled;

    internal static bool MatchesBoundedMetric(MonitoringResult exactSource, MonitoringMetricSummary bounded)
    {
        if (exactSource.Metrics.Count is < 1 or > 18) return false;
        int matches = 0;
        for (int i = 0; i < exactSource.Metrics.Count; i++)
            if (exactSource.Metrics[i] is { } row && row.Metric == bounded.Metric)
            { if (row != bounded) return false; matches++; }
        return matches == 1;
    }

    internal static string Label(MonitoringMetric metric) => metric == MonitoringMetric.DpcPercent ? "DPC" : "ISR";
}
