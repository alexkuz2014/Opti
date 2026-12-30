using Opti.Workflow.Adaptive;

namespace Opti.Workflow.Monitoring;

/// <summary>Source-only bridge from the existing result-bound timing ledger to the
/// predictive optional-work policy. Returns a detached disposition, never raw samples,
/// task authority, or a recommendation about an external process. The future caller must
/// retain the exact worker domain and current owner. No provider, timer or queue is created.
/// Security and mandatory observations do not use this prototype.</summary>
internal static class PassiveOptimizerLedgerProjection
{
    // Freeze the pure historical evaluation to one already verified observation time. No
    // live clock reads inside the predictor can reopen a stale sample between bracketing reads.
    private sealed class SealedProjectionClock(long tick, long frequency) : TimeProvider
    {
        public override long TimestampFrequency => frequency;
        public override long GetTimestamp() => tick;
    }
    internal static PassiveOptimizerOutcome Evaluate(MonitoringResult? result, MonitoringReadDomain? exactDomain,
        PassiveOptimizerOwnWork kind)
    {
        var unknown = PassiveOptimizerOutcome.UnknownOrStale;
        if (result is null || exactDomain is null || !Enum.IsDefined(kind) || result.Cancelled ||
            result.Duration != MonitoringDuration.Minutes5 || result.ExpectedSamples != 60 ||
            result.AttemptedSamples < 3 || result.SkippedSamples < 0 ||
            result.AttemptedSamples + result.SkippedSamples != result.ExpectedSamples ||
            result.SamplingInterval != MonitoringRunner.Interval ||
            result.Elapsed < TimeSpan.FromMinutes(5) || result.Elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5)))
            return unknown;
        try
        {
            var clock = exactDomain.Clock;
            var ledger = MonitoringTimingLedger.ForExactResult(result);
            if (ledger is null || !ledger.MatchesClockOwner(exactDomain) || ledger.Slots.Count != result.ExpectedSamples ||
                ledger.Frequency <= 0 || clock.TimestampFrequency != ledger.Frequency || ledger.EndTick < ledger.StartTick)
                return unknown;
            var now = clock.GetTimestamp();
            if (now < ledger.EndTick || clock.GetElapsedTime(ledger.StartTick, ledger.EndTick) != result.Elapsed)
                return unknown;
            var utcAge = clock.GetUtcNow() - result.EndedUtc;
            var age = clock.GetElapsedTime(ledger.EndTick, now);
            if (utcAge < TimeSpan.Zero || age < TimeSpan.Zero || (utcAge - age).Duration() > TimeSpan.FromSeconds(2)) return unknown;
            var samples = new PassiveOptimizerSample[3];
            for (int i = 0; i < samples.Length; i++)
            {
                int expectedSlot = ledger.Slots.Count - samples.Length + i;
                var slot = ledger.Slots[expectedSlot];
                // Completed alone is insufficient: synthetic fallback may have only a dispatch stamp.
                if (slot.Slot != expectedSlot || slot.State != MonitoringSlotState.Completed ||
                    slot.DispatchObservation is not { } dispatch || slot.ActualRead is not { } actual ||
                    slot.ScheduledTick > dispatch.Start || actual.Start < dispatch.Start || actual.End < actual.Start ||
                    actual.End > dispatch.End || dispatch.End > ledger.EndTick || now < actual.End)
                    return unknown;
                double? Read(MonitoringMetric metric)
                {
                    MonitoringTimedMetric? match = null;
                    foreach (var m in slot.Metrics)
                    {
                        if (m.Metric != metric) continue;
                        if (match.HasValue) return null;
                        match = m;
                    }
                    return match is { Availability: MonitoringAvailability.Available, Meaning: not MonitoringTimeMeaning.Unavailable, Value: double value } &&
                        MetricAccumulator.IsValidValue(metric, value) ? value : null;
                }
                // Joint probe context only; interval-counter boundaries are still unconfirmed.
                samples[i] = new(slot.Slot, actual.End, Read(MonitoringMetric.CpuPercent),
                    Read(MonitoringMetric.CommitUsedPercent), Read(MonitoringMetric.MemoryAvailableMiB),
                    Read(MonitoringMetric.DiskQueueLength), Read(MonitoringMetric.DiskReadOperationsPerSecond),
                    Read(MonitoringMetric.DiskWriteOperationsPerSecond),
                    Read(MonitoringMetric.DiskAverageReadLatencyMilliseconds), Read(MonitoringMetric.DiskAverageWriteLatencyMilliseconds));
            }
            // Admission is advisory, never a lease. An ordinary fast final read may already
            // be stale by the UI continuation; do not extend the window or retry to get a grant.
            long evaluationAt = clock.GetTimestamp();
            if (clock.TimestampFrequency != ledger.Frequency || evaluationAt < now) return unknown;
            var disposition = new PassiveOptimizerSlotBudget(new SealedProjectionClock(evaluationAt, ledger.Frequency))
                .CanAdmitExistingQuietLease(kind, samples);
            long returnedAt = clock.GetTimestamp();
            if (clock.TimestampFrequency != ledger.Frequency || returnedAt < evaluationAt ||
                clock.GetElapsedTime(samples[^1].ObservedAt, returnedAt) > PassiveOptimizerSlotBudget.SlotCadence)
                return unknown;
            return disposition;
        }
        catch (Exception) { return unknown; } // optional prototype must never disrupt the monitoring result
    }
}
