namespace Opti.Workflow.Monitoring;

// Exact own-process endpoint pair from the existing checkpoint reads. CPU rate is
// not PC capacity; private bytes are commit, not resident RAM. Neither isolates Brain.
internal readonly record struct BrainOwnWindowCpu(long StartTick, long EndTick, long Frequency, double CpuMillisecondsPerSecond, long FirstPrivateBytes, long LastPrivateBytes);

internal static class BrainOwnExtensionBudget
{
    // Fixed conservative policy: an optional extra window is not worth continuing
    // when the entire Opti process averaged >=100 ms CPU per wall second (one tenth
    // of one logical CPU) AND the exact accepted system window has a covered high-CPU
    // tail. This is a protection budget, not an attribution or measured game gain.
    internal const double OwnCpuBudgetMillisecondsPerSecond = 100;
    internal const double HighCpuPercent = 85;
    // Independent memory budget: avoid extending only when near the system commit
    // limit AND whole Opti process private commit grew at least 64 MiB in that window.
    // Conservative engineering thresholds, not a diagnosis of a leak or paging.
    internal const double HighCommitPercent = 90;
    internal const long OwnPrivateGrowthBudgetBytes = 64L * 1024 * 1024;
    private static readonly TimeSpan TailCadenceMin = TimeSpan.FromSeconds(4), TailCadenceMax = TimeSpan.FromSeconds(6);
    internal static bool ShouldStop(MonitoringResult window, MonitoringReadDomain? domain, BrainOwnWindowCpu? own)
    {
        if (domain is null || own is not { } pair || !double.IsFinite(pair.CpuMillisecondsPerSecond) || pair.CpuMillisecondsPerSecond < 0 ||
            window.Cancelled ||
            window.Duration != MonitoringDuration.Minutes5 || window.ExpectedSamples != 60 ||
            window.AttemptedSamples < 48 || window.SamplingInterval != MonitoringRunner.Interval ||
            MonitoringTimingLedger.ForExactResult(window) is not { } ledger || !ledger.MatchesClockOwner(domain) ||
            ledger.Slots.Count != 60 || ledger.Frequency <= 0 || pair.Frequency != ledger.Frequency) return false;
        try
        {
            var clock = domain.Clock;
            long now = clock.GetTimestamp();
            if (clock.TimestampFrequency != ledger.Frequency || pair.StartTick > ledger.StartTick ||
                pair.EndTick < ledger.EndTick || pair.EndTick > now ||
                clock.GetElapsedTime(pair.StartTick, ledger.StartTick) > TimeSpan.FromSeconds(5) ||
                clock.GetElapsedTime(ledger.EndTick, pair.EndTick) > TimeSpan.FromSeconds(2) ||
                clock.GetElapsedTime(ledger.EndTick, now) > TimeSpan.FromSeconds(2) ||
                clock.GetElapsedTime(ledger.StartTick, ledger.EndTick) != window.Elapsed) return false;
            var age = clock.GetUtcNow() - window.EndedUtc;
            if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(2) ||
                (age - clock.GetElapsedTime(ledger.EndTick, now)).Duration() > TimeSpan.FromSeconds(1)) return false;
            bool cpuOverBudget = pair.CpuMillisecondsPerSecond >= OwnCpuBudgetMillisecondsPerSecond;
            bool memoryOverBudget = pair.FirstPrivateBytes > 0 && pair.LastPrivateBytes >= pair.FirstPrivateBytes &&
                pair.LastPrivateBytes - pair.FirstPrivateBytes >= OwnPrivateGrowthBudgetBytes;
            return (cpuOverBudget && CoveredTail(MonitoringMetric.CpuPercent, MonitoringTimeMeaning.IntervalBoundsUnconfirmed, HighCpuPercent)) ||
                (memoryOverBudget && CoveredTail(MonitoringMetric.CommitUsedPercent, MonitoringTimeMeaning.InstantaneousWithinRead, HighCommitPercent));

            bool CoveredTail(MonitoringMetric metric, MonitoringTimeMeaning meaning, double threshold)
            {
                int covered = 0;
                long? previousTailRead = null;
                for (int i = 0; i < ledger.Slots.Count; i++)
                {
                    var slot = ledger.Slots[i];
                    double? value = AcceptedMetric(slot, i, ledger, metric, meaning);
                    if (value.HasValue) covered++;
                    if (i < 57) continue;
                    // Three successive actual reads near the end. No dispatch-only
                    // receipt or missing/low sample can turn unknown into pressure.
                    if (value is null || value.Value < threshold || slot.ActualRead is not { } actual) return false;
                    if (previousTailRead is long prior)
                    {
                        var cadence = clock.GetElapsedTime(prior, actual.End);
                        if (cadence < TailCadenceMin || cadence > TailCadenceMax) return false;
                    }
                    previousTailRead = actual.End;
                }
                return covered >= 48 && previousTailRead is long last && now >= last &&
                    clock.GetElapsedTime(last, now) <= TimeSpan.FromSeconds(7) && clock.TimestampFrequency == ledger.Frequency;
            }
        }
        catch (Exception) { return false; } // unknown cannot suppress an approved optional extension
    }

    private static double? AcceptedMetric(MonitoringTimedSlot slot, int index, MonitoringTimingLedger ledger, MonitoringMetric metric, MonitoringTimeMeaning meaning)
    {
        if (slot.Slot != index || slot.State != MonitoringSlotState.Completed ||
            slot.ActualRead is not { } actual || slot.DispatchObservation is not { } dispatch ||
            dispatch.Start < slot.ScheduledTick || actual.Start < dispatch.Start || actual.End < actual.Start ||
            actual.End > dispatch.End || actual.Start < ledger.StartTick || actual.End >= ledger.EndTick ||
            (decimal)actual.End >= (decimal)slot.ScheduledTick + 5m * ledger.Frequency) return null;
        MonitoringTimedMetric? match = null;
        foreach (var m in slot.Metrics)
        {
            if (m.Metric != metric) continue;
            if (match.HasValue) return null;
            match = m;
        }
        return match is { Availability: MonitoringAvailability.Available, Meaning: var actualMeaning, Value: double value } &&
            actualMeaning == meaning && MetricAccumulator.IsValidValue(metric, value) ? value : null;
    }
}
