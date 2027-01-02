namespace Opti.Workflow.Monitoring;

// Exact own-process endpoint pair from the existing checkpoint reads. CPU rate is
// not PC capacity; private bytes are commit, not resident RAM. Neither isolates Brain.
internal readonly record struct BrainOwnWindowCpu(long StartTick, long EndTick, long Frequency, double CpuMillisecondsPerSecond, long FirstPrivateBytes, long LastPrivateBytes, long? OwnReadTransferBytes = null, long? OwnWriteTransferBytes = null);

/// <summary>One actually suppressed next optional observation window. Aggregate evidence
/// from the accepted preceding window only; no raw timestamps, process identity or benefit.
/// This is not permission to change settings or applications.</summary>
public sealed class BrainOwnExtensionSkipReceipt
{
    public enum TriggerKind { CpuPressure, CommitPressure, DiskReadPressure, DiskWritePressure }
    private readonly MonitoringResult _exactWindow;
    internal BrainOwnExtensionSkipReceipt(MonitoringResult exactWindow, TriggerKind trigger, int coveredSlots,
        double? minimumTailPercent, double? ownCpuMillisecondsPerSecond = null, long? ownPrivateGrowthBytes = null,
        double? minimumTailLatencyMilliseconds = null, long? ownTransferBytes = null)
        => (_exactWindow, Trigger, CoveredSlots, MinimumTailPercent, OwnCpuMillisecondsPerSecond, OwnPrivateGrowthBytes, MinimumTailLatencyMilliseconds, OwnTransferBytes)
            = (exactWindow, trigger, coveredSlots, minimumTailPercent, ownCpuMillisecondsPerSecond, ownPrivateGrowthBytes, minimumTailLatencyMilliseconds, ownTransferBytes);

    public TriggerKind Trigger { get; }
    public int CoveredSlots { get; }
    public int ExpectedSlots => 60;
    public int ConsecutiveTailSlots => 3;
    public double? MinimumTailPercent { get; }
    public double? MinimumTailLatencyMilliseconds { get; }
    public long? OwnTransferBytes { get; }
    public double? OwnCpuMillisecondsPerSecond { get; }
    public long? OwnPrivateGrowthBytes { get; }
    public int NextWindowsSkipped => 1;
    public int NextScheduledSlotsNotRun => 60;
    internal bool Matches(MonitoringResult? window) => ReferenceEquals(_exactWindow, window);
    internal string ShortText => Trigger switch
    {
        TriggerKind.CpuPressure => "Opti не запустил следующее окно: высокая нагрузка ЦП и бюджет собственного процесса.",
        TriggerKind.CommitPressure => "Opti не запустил следующее окно: высокий commit и рост частной памяти собственного процесса.",
        _ => "Opti не запустил следующее окно: высокая задержка дисковых операций и бюджет ввода-вывода собственного процесса."
    };
}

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
    // Optional stop threshold, not a diagnosis of a slow/failing disk. Whole-process
    // I/O is not physical-disk attribution (may include cached, network or device I/O).
    internal const long OwnTransferBudgetBytes = 64L * 1024 * 1024;
    internal const double ElevatedDiskLatencyMilliseconds = 25;
    private static readonly TimeSpan TailCadenceMin = TimeSpan.FromSeconds(4), TailCadenceMax = TimeSpan.FromSeconds(6);
    internal static BrainOwnExtensionSkipReceipt? Evaluate(MonitoringResult window, MonitoringReadDomain? domain, BrainOwnWindowCpu? own)
    {
        if (domain is null || own is not { } pair || !double.IsFinite(pair.CpuMillisecondsPerSecond) || pair.CpuMillisecondsPerSecond < 0 ||
            window.Cancelled ||
            window.Duration != MonitoringDuration.Minutes5 || window.ExpectedSamples != 60 ||
            window.AttemptedSamples < 48 || window.SamplingInterval != MonitoringRunner.Interval ||
            MonitoringTimingLedger.ForExactResult(window) is not { } ledger || !ledger.MatchesClockOwner(domain) ||
            ledger.Slots.Count != 60 || ledger.Frequency <= 0 || pair.Frequency != ledger.Frequency) return null;
        try
        {
            var clock = domain.Clock;
            long now = clock.GetTimestamp();
            if (clock.TimestampFrequency != ledger.Frequency || pair.StartTick > ledger.StartTick ||
                pair.EndTick < ledger.EndTick || pair.EndTick > now ||
                clock.GetElapsedTime(pair.StartTick, ledger.StartTick) > TimeSpan.FromSeconds(5) ||
                clock.GetElapsedTime(ledger.EndTick, pair.EndTick) > TimeSpan.FromSeconds(2) ||
                clock.GetElapsedTime(ledger.EndTick, now) > TimeSpan.FromSeconds(2) ||
                clock.GetElapsedTime(ledger.StartTick, ledger.EndTick) != window.Elapsed) return null;
            var age = clock.GetUtcNow() - window.EndedUtc;
            if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(2) ||
                (age - clock.GetElapsedTime(ledger.EndTick, now)).Duration() > TimeSpan.FromSeconds(1)) return null;
            bool cpuOverBudget = pair.CpuMillisecondsPerSecond >= OwnCpuBudgetMillisecondsPerSecond;
            bool memoryOverBudget = pair.FirstPrivateBytes > 0 && pair.LastPrivateBytes >= pair.FirstPrivateBytes &&
                pair.LastPrivateBytes - pair.FirstPrivateBytes >= OwnPrivateGrowthBudgetBytes;
            // Preserve the existing short-circuit decision order. Only the branch that
            // actually authorized suppression is retained; no inferred second trigger.
            if (cpuOverBudget && CoveredTail(MonitoringMetric.CpuPercent,
                    MonitoringTimeMeaning.IntervalBoundsUnconfirmed, HighCpuPercent) is { } cpu)
                return new(window, BrainOwnExtensionSkipReceipt.TriggerKind.CpuPressure, cpu.Covered,
                    cpu.Minimum, ownCpuMillisecondsPerSecond: pair.CpuMillisecondsPerSecond);
            if (memoryOverBudget && CoveredTail(MonitoringMetric.CommitUsedPercent,
                    MonitoringTimeMeaning.InstantaneousWithinRead, HighCommitPercent) is { } memory)
                return new(window, BrainOwnExtensionSkipReceipt.TriggerKind.CommitPressure, memory.Covered,
                    memory.Minimum, ownPrivateGrowthBytes: pair.LastPrivateBytes - pair.FirstPrivateBytes);
            if (pair.OwnReadTransferBytes is long read && read >= OwnTransferBudgetBytes &&
                CoveredTail(MonitoringMetric.DiskAverageReadLatencyMilliseconds, MonitoringTimeMeaning.IntervalBoundsUnconfirmed,
                    ElevatedDiskLatencyMilliseconds, MonitoringMetric.DiskReadOperationsPerSecond) is { } readTail)
                return new(window, BrainOwnExtensionSkipReceipt.TriggerKind.DiskReadPressure, readTail.Covered, null,
                    minimumTailLatencyMilliseconds: readTail.Minimum, ownTransferBytes: read);
            if (pair.OwnWriteTransferBytes is long write && write >= OwnTransferBudgetBytes &&
                CoveredTail(MonitoringMetric.DiskAverageWriteLatencyMilliseconds, MonitoringTimeMeaning.IntervalBoundsUnconfirmed,
                    ElevatedDiskLatencyMilliseconds, MonitoringMetric.DiskWriteOperationsPerSecond) is { } writeTail)
                return new(window, BrainOwnExtensionSkipReceipt.TriggerKind.DiskWritePressure, writeTail.Covered, null,
                    minimumTailLatencyMilliseconds: writeTail.Minimum, ownTransferBytes: write);
            return null;

            (int Covered, double Minimum)? CoveredTail(MonitoringMetric metric, MonitoringTimeMeaning meaning, double threshold, MonitoringMetric? operations = null)
            {
                int covered = 0;
                double minimum = double.MaxValue;
                long? previousTailRead = null;
                for (int i = 0; i < ledger.Slots.Count; i++)
                {
                    var slot = ledger.Slots[i];
                    double? value = AcceptedMetric(slot, i, ledger, metric, meaning);
                    if (operations is { } operationMetric && !(AcceptedMetric(slot, i, ledger, operationMetric, meaning) > 0))
                        value = null; // latency with no matching operations is not observed pressure
                    if (value.HasValue) covered++;
                    if (i < 57) continue;
                    // Three successive actual reads near the end. No dispatch-only
                    // receipt or missing/low sample can turn unknown into pressure.
                    if (value is null || value.Value < threshold || slot.ActualRead is not { } actual) return null;
                    if (previousTailRead is long prior)
                    {
                        var cadence = clock.GetElapsedTime(prior, actual.End);
                        if (cadence < TailCadenceMin || cadence > TailCadenceMax) return null;
                    }
                    minimum = Math.Min(minimum, value.Value);
                    previousTailRead = actual.End;
                }
                return covered >= 48 && previousTailRead is long last && now >= last &&
                    clock.GetElapsedTime(last, now) <= TimeSpan.FromSeconds(7) && clock.TimestampFrequency == ledger.Frequency
                    ? (covered, minimum) : null;
            }
        }
        catch (Exception) { return null; } // unknown cannot suppress an approved optional extension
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
