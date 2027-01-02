using System.Globalization;
using Opti.Core.Profile;
using Opti.Workflow.Reports;

namespace Opti.Workflow.Monitoring;

public enum BrainPageFilePressureKind { TemporaryRuntimeFile, HighRuntimeUsage }

/// <summary>Separate post-window Windows snapshot context, not a contemporaneous paging rate,
/// process attribution, cause, action permission, or proof that a configured custom size is wrong.</summary>
public sealed class BrainPageFilePressureReview
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private readonly MonitoringResult _exactWindow;
    private readonly DateTimeOffset _snapshotEndedUtc;
    public BrainPageFilePressureKind Kind { get; }
    public double WindowMeanCommitPercent { get; }
    public double SnapshotCommitPercent { get; }
    public long? AllocatedMb { get; }
    public long? UsedMb { get; }
    public int? TemporaryCount { get; }
    public bool CanAuthorizeAction => false;

    private BrainPageFilePressureReview(MonitoringResult exactWindow, DateTimeOffset snapshotEndedUtc, BrainPageFilePressureKind kind, double mean, double after,
        long? allocated, long? used, int? temporary)
        => (_exactWindow, _snapshotEndedUtc, Kind, WindowMeanCommitPercent, SnapshotCommitPercent, AllocatedMb, UsedMb, TemporaryCount) =
            (exactWindow, snapshotEndedUtc, kind, mean, after, allocated, used, temporary);

    public bool MatchesWindow(MonitoringResult exactWindow) => ReferenceEquals(_exactWindow, exactWindow);
    public bool IsFreshAt(DateTimeOffset now) => now >= _snapshotEndedUtc && now - _snapshotEndedUtc <= TimeSpan.FromMinutes(2);

    // This is invoked only by BrainHardwareReview after its exact local profile/analysis, window,
    // collector timing and decision coverage checks, and after the stability/cooling gates.
    internal static BrainPageFilePressureReview? Capture(MonitoringResult window,
        MonitoringMetricSummary? coveredCommit, DiagnosticDecisionResult decision,
        SystemProfile profile, DateTimeOffset reviewed, DateTimeOffset now,
        bool qualifiedMemoryCollector, bool qualifiedExtrasCollector, double? snapshotCommitPercent)
    {
        if (!qualifiedMemoryCollector || !qualifiedExtrasCollector || decision.StabilityStop ||
            coveredCommit is not { Metric: MonitoringMetric.CommitUsedPercent, Average: double mean } ||
            !double.IsFinite(mean) || mean < MemoryReadEvidence.CommitUsedReviewPercent || mean > 100 ||
            coveredCommit.ValidSamples < 12 || coveredCommit.CoveragePercent < 80 ||
            snapshotCommitPercent is not double after || !double.IsFinite(after) ||
            after < MemoryReadEvidence.CommitUsedReviewPercent || after > 100 ||
            profile.Memory?.PageFile is not { IsValid: true, Runtime: { RowCount: > 0 } runtime } pf ||
            pf.StartedUtc < profile.CollectedAt || pf.StartedUtc < window.EndedUtc ||
            pf.EndedUtc > reviewed || pf.EndedUtc > now || now - pf.EndedUtc > TimeSpan.FromMinutes(2)) return null;
        // A prior-window clue or different decision is insufficient; require the current
        // validated covered commit row's exact evidence and bounds, not a generic memory title.
        if (!decision.NextSteps.Any(s => s is { Step: DiagnosticDecisionStep.CheckMemoryAndCommit, Evidence: { Count: <= 128 } evidence } &&
            evidence.Any(e => e is not null && e.Reason == DiagnosticDecisionReason.NearCommitLimit &&
                e.Source == DiagnosticEvidenceSource.PassiveMonitoring &&
                e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or DiagnosticEvidenceStrength.RepeatedIndependentWindows &&
                e.Metric == MonitoringMetric.CommitUsedPercent && e.CoverageKind == DiagnosticCoverageKind.MonitoringSlots &&
                e.FromUtc == window.StartedUtc && e.ToUtc == window.EndedUtc &&
                e.Covered == coveredCommit.ValidSamples && e.Expected == window.ExpectedSamples &&
                e.WindowAverage == coveredCommit.Average && e.WindowMaximum == coveredCommit.Maximum))) return null;
        BrainPageFilePressureKind kind;
        if (runtime.TemporaryCount is > 0) kind = BrainPageFilePressureKind.TemporaryRuntimeFile;
        // A relatively full current allocation is only a review signal; Windows may grow it.
        // Microsoft sizing guidance distinguishes commit, usage and actual paging activity.
        else if (runtime.AllocatedMb is > 0 && runtime.CurrentMb is >= 0 &&
                 (decimal)runtime.CurrentMb.Value * 100 >= (decimal)runtime.AllocatedMb.Value * 90)
            kind = BrainPageFilePressureKind.HighRuntimeUsage;
        else return null;
        return new(window, pf.EndedUtc, kind, mean, after, runtime.AllocatedMb, runtime.CurrentMb, runtime.TemporaryCount);
    }

    public string Observation => Kind == BrainPageFilePressureKind.TemporaryRuntimeFile
        ? $"После окна занято {SnapshotCommitPercent.ToString("0.#", Ru)}% лимита выделяемой памяти (commit); Windows сообщила о временном файле подкачки. Это отдельные снимки, не причина фризов."
        : $"После окна занято {SnapshotCommitPercent.ToString("0.#", Ru)}% лимита выделяемой памяти (commit); в файлах подкачки занято {UsedMb!.Value.ToString("0", Ru)} из {AllocatedMb!.Value.ToString("0", Ru)} МБ текущего выделенного размера. Это отдельные снимки, не измерение I/O.";

    public string Instruction => Kind == BrainPageFilePressureKind.TemporaryRuntimeFile
        ? "Проверьте «Дополнительные параметры системы → Быстродействие → Дополнительно → Виртуальная память»: есть ли ожидаемый постоянный файл подкачки. Сохраните намеренно заданные размеры; Opti их не меняет."
        : "При той же нагрузке уточните «Выделено» в Диспетчере задач. В параметрах виртуальной памяти проверьте свободное место на выбранном томе; текущая занятость не доказывает неверный размер или невозможность роста. Opti не меняет заданные настройки.";

    /// <summary>Only enrich a memory card chosen by its caller; never create a new card or a new compact UI row.</summary>
    public PracticalResolutionCard Enrich(PracticalResolutionCard existing) => existing with
    { Observed = existing.Observed + " " + Observation, NextTest = existing.NextTest + " " + Instruction };
}
