using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow.Sessions;

namespace Opti.Workflow.Reports;

public enum ReportReceiptState { Missing, Accepted, InvalidOrMismatched }
public enum ReportEffectState { UnknownNoComparison, UnknownChangesNotConfirmed, UnknownRollback, UnknownNonComparable, ComparableBetter, ComparableWithinNoise, ComparableWorse }
public enum ReportEffectSource { BenchmarkSceneIntervals, PresentMonIntervals, LegacyEtwPresentIntervals }
public enum ReportEffectMetric { AverageIntervalRate, SlowestOnePercentRate, P99IntervalMilliseconds }
public enum ReportMetricVerdict { Better, WithinNoise, Worse }

/// <summary>Counts of returned fix receipts, not a count of physical settings or proof of their current state.</summary>
public sealed record ReportAppliedActions(int ReviewedFixes, int ConfirmedAtApplyFixes, int NoChangeFixes,
    int SkippedFixes, int UnverifiedFixes, int FailedFixes, int ReportedChangeRecords, int ConfirmedAtApplyChangeRecords,
    int UnverifiedChangeRecords, int RemainingRecordsAfterFailure, int UnrecordedReadbackCount,
    bool RestorePointReported, bool RestorePointWarningReported, bool RebootRequiredAtApply, ReportCompensations Compensation);
public sealed record ReportRollbackCounts(int RestoredTargets, int SupersededLayers, int ExternalConflictLayers, int ErrorEntries)
{
    public bool RequiresReview => ExternalConflictLayers > 0 || ErrorEntries > 0;
}
public sealed record ReportCompensations(int AttemptedFixes, int IncompleteFixes, ReportRollbackCounts Receipt);
/// <summary>Fixed catalog label and already validated apply outcome. No raw action ID, target, values or errors.
/// These rows describe the application receipt at its recorded time, not current state after rollback.</summary>
public sealed class ReportNamedAction
{
    internal ReportNamedAction(string title, FixOutcome outcome, int changeRecords, int unverifiedRecords, bool compensationIncomplete)
        => (Title, Outcome, ChangeRecords, UnverifiedRecords, CompensationIncomplete)
            = (title, outcome, changeRecords, unverifiedRecords, compensationIncomplete);
    public string Title { get; }
    public FixOutcome Outcome { get; }
    public int ChangeRecords { get; }
    public int UnverifiedRecords { get; }
    public bool CompensationIncomplete { get; }
}

public sealed record ReportPostReboot(int ConfirmedTargets, int NotApplied, int ReadErrors, int ReportedCrashEvents)
{
    public bool RequiresReview => NotApplied > 0 || ReadErrors > 0 || ReportedCrashEvents > 0;
}
public sealed record ReportEffectRow(ReportEffectMetric Metric, double Before, double After, ReportMetricVerdict Verdict);
public sealed record ReportEffect(ReportEffectState State, ReportEffectSource? Source = null, int? BeforeRuns = null,
    int? AfterRuns = null, IReadOnlyList<ReportEffectRow>? Metrics = null);

/// <summary>
/// Bounded, immutable projection of already completed action receipts. Caller must supply the actual current
/// session and its returned Apply/Rollback/Compare receipts (not history reconstruction, imported claims or a
/// proposed plan). No identifiers, targets, values, messages or raw runs are retained or serialized.
/// No settings, journal, Windows APIs, or new measurements are accessed here.
/// </summary>
public sealed class MonitoringPostActionReport
{
    private const int MaximumFixes = 128, MaximumRecords = 4096, MaximumRuns = 24, MaximumIntervalsPerRun = 100_000;
    public const int MaximumNamedActionRows = 32;
    private const int MaximumIntervalsTotal = 1_000_000;
    private const double MaximumMetricValue = 1e9;
    private readonly bool _stoppedForReview;
    private MonitoringPostActionReport(ReportReceiptState applyState, ReportAppliedActions? actions,
        ReportReceiptState rollbackState, ReportRollbackCounts? rollback, bool awaitingReboot,
        bool rollbackRecorded, ReportPostReboot? postReboot, bool postRebootUnconfirmed, bool requiresReview, ReportEffect effect,
        IReadOnlyList<ReportNamedAction> namedActions, int omittedNamedActionRows, bool stoppedForReview)
    {
        ApplyState = applyState; Actions = actions; RollbackState = rollbackState; Rollback = rollback;
        AwaitingReboot = awaitingReboot; RollbackRecorded = rollbackRecorded; PostReboot = postReboot;
        PostRebootUnconfirmed = postRebootUnconfirmed; RequiresReview = requiresReview; Effect = effect;
        NamedActions = Array.AsReadOnly(namedActions.ToArray()); OmittedNamedActionRows = omittedNamedActionRows;
        _stoppedForReview = stoppedForReview;
    }
    public ReportReceiptState ApplyState { get; }
    public ReportAppliedActions? Actions { get; }
    public ReportReceiptState RollbackState { get; }
    public ReportRollbackCounts? Rollback { get; }
    public bool AwaitingReboot { get; }
    public bool RollbackRecorded { get; }
    public ReportPostReboot? PostReboot { get; }
    public bool PostRebootUnconfirmed { get; }
    public bool RequiresReview { get; }
    public ReportEffect Effect { get; }
    public IReadOnlyList<ReportNamedAction> NamedActions { get; }
    public int OmittedNamedActionRows { get; }

    public static MonitoringPostActionReport Capture(TuneSession session, ApplyReport? apply,
        RollbackReport? rollback = null, CompareOutcome? comparison = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        bool sessionKnown = ValidId(session.Id) && Enum.IsDefined(session.Stage) && Enum.IsDefined(session.Outcome)
            && session.Stage >= SessionStage.Applied && session.AppliedAt is { } at && SafeDate(at);
        ReportNamedAction[] named = [];
        int omitted = 0;
        var actions = sessionKnown && apply is not null ? ProjectApply(session, apply, out named, out omitted) : null;
        var applyState = apply is null ? ReportReceiptState.Missing : actions is null ? ReportReceiptState.InvalidOrMismatched : ReportReceiptState.Accepted;
        var explicitRollback = sessionKnown && rollback is not null ? ProjectRollback(session.Id, rollback) : null;
        var rollbackState = rollback is null ? ReportReceiptState.Missing : explicitRollback is null ? ReportReceiptState.InvalidOrMismatched : ReportReceiptState.Accepted;
        bool awaitingReboot = sessionKnown && session.Stage == SessionStage.AwaitingReboot;
        bool rollbackRecorded = sessionKnown && session.Outcome == SessionOutcome.RolledBack;
        var postReboot = sessionKnown && session.PostReboot is not null ? ProjectPostReboot(session) : null;
        bool postRebootUnconfirmed = sessionKnown && (session.PostReboot is not null && postReboot is null ||
            (actions?.RebootRequiredAtApply == true || session.RebootRequired) && !awaitingReboot && postReboot is null);
        bool stoppedForReview = applyState == ReportReceiptState.Accepted && apply?.StoppedForReview == true;
        bool review = applyState == ReportReceiptState.InvalidOrMismatched || rollbackState == ReportReceiptState.InvalidOrMismatched ||
            stoppedForReview ||
            actions is { UnverifiedFixes: > 0 } or { FailedFixes: > 0 } or { UnrecordedReadbackCount: > 0 } or { RestorePointWarningReported: true } ||
            explicitRollback?.RequiresReview == true || awaitingReboot || postRebootUnconfirmed || postReboot?.RequiresReview == true;
        var effect = EffectFor(session, actions, rollback is not null, rollbackRecorded, awaitingReboot, postRebootUnconfirmed, postReboot, comparison, stoppedForReview);
        return new(applyState, actions, rollbackState, explicitRollback, awaitingReboot, rollbackRecorded, postReboot,
            postRebootUnconfirmed, review, effect, named, omitted, stoppedForReview);
    }

    // Explicit fixed labels rather than FixIds.Title: the latter falls back to arbitrary input.
    // Unknown/custom tweak names are intentionally suppressed; aggregate counts still include them.
    private static string SafeActionTitle(string id) => id switch
    {
        FixIds.DisplayMaxHz => "Частота обновления экрана",
        FixIds.GpuPrefDgpu => "Предпочтение GPU для игры",
        FixIds.WindowedOptimizations => "Оптимизация оконных игр и VRR",
        FixIds.GameModeOn => "Игровой режим Windows",
        FixIds.GameDvrOff => "Запись Game Bar",
        FixIds.MpoReset => "Настройка MPO",
        FixIds.HagsAb => "Планирование графики HAGS",
        FixIds.PowerSchemePerf => "Схема питания",
        FixIds.PowerAcTuning => "Питание от сети",
        FixIds.PowerThrottlingOff => "Power Throttling",
        FixIds.BcdTimersReset => "Таймеры загрузки",
        FixIds.TimerResGlobal => "Разрешение таймера",
        FixIds.ObsGameCapture => "Источник захвата OBS",
        FixIds.ObsNoAdmin => "Флаг совместимости OBS",
        FixIds.StartupDisable => "Автозагрузка",
        FixIds.NetAdapterPowerOff => "Энергосбережение сетевого адаптера",
        FixIds.MouseAccelOff => "Ускорение мыши",
        FixIds.AccessibilityHotkeysOff => "Горячие клавиши специальных возможностей",
        FixIds.PageFileAuto => "Настройка файла подкачки",
        FixIds.RegistryPerfDefaults => "Параметры реестра производительности",
        FixIds.RegistrySecurityDefaults => "Параметры реестра защиты",
        FixIds.NetNagleOff => "Алгоритм Нейгла",
        FixIds.NetEeeOff => "Энергосбережение Ethernet EEE",
        FixIds.TrimOn => "TRIM",
        FixIds.BcdBootLimitsReset => "Ограничения загрузки",
        FixIds.NetRssOn => "RSS",
        _ => "Другая настройка (название скрыто)"
    };

    public string SummaryText
    {
        get
        {
            var parts = new List<string>();
            if (Actions is { } a)
            {
                parts.Add($"Подтверждено при применении: {a.ConfirmedAtApplyFixes}. Без записи: {a.NoChangeFixes}. Пропущено: {a.SkippedFixes}. Требуют внимания: {a.UnverifiedFixes + a.FailedFixes}.");
                if (_stoppedForReview) parts.Add("Пакет остановлен для проверки; оставшиеся действия не выполнялись.");
                if (a.Compensation.AttemptedFixes > 0) parts.Add($"После ошибки: попыток восстановления {a.Compensation.AttemptedFixes}, не завершено {a.Compensation.IncompleteFixes}.");
                if (a.RemainingRecordsAfterFailure > 0) parts.Add("После ошибок остались записи изменений — проверьте историю.");
                if (a.UnrecordedReadbackCount > 0) parts.Add("Сохранение части отметок повторного чтения в журнале не подтверждено. Не повторяйте применение ради отметки.");
                if (a.RestorePointWarningReported) parts.Add("Создание точки восстановления не подтверждено.");
            }
            else parts.Add(ApplyState == ReportReceiptState.InvalidOrMismatched ? "Отчёт применения не подтверждён для этой сессии." : "Исходный отчёт применения не предоставлен.");
            if (AwaitingReboot) parts.Add("Ожидается перезагрузка и повторная проверка.");
            else if (PostRebootUnconfirmed) parts.Add("Подтверждённая проверка после перезагрузки недоступна.");
            else if (PostReboot is { } p) parts.Add($"После перезагрузки подтверждено состояний: {p.ConfirmedTargets}." + (p.RequiresReview ? " Остались замечания." : ""));
            if (Rollback is { } r) parts.Add($"Отдельный откат: восстановлено целей {r.RestoredTargets}, снято перекрытых слоёв {r.SupersededLayers}, конфликтов {r.ExternalConflictLayers}, ошибок {r.ErrorEntries}.");
            else if (RollbackState == ReportReceiptState.InvalidOrMismatched) parts.Add("Отдельный откат нельзя подтвердить по этому отчёту.");
            if (RollbackRecorded) parts.Add("В сессии отмечен откат; исходные подтверждения не означают, что изменения остаются действующими.");
            parts.Add(EffectText(Effect.State));
            return string.Join(" ", parts);
        }
    }

    internal static string EffectText(ReportEffectState effect) => effect switch
    {
        ReportEffectState.ComparableBetter => "В сопоставимой серии показатели улучшились за пределами шума. Это не доказательство причины или прироста в других условиях.",
        ReportEffectState.ComparableWithinNoise => "Различие в сопоставимой серии осталось в пределах шума. Измеримый эффект не подтверждён.",
        ReportEffectState.ComparableWorse => "В сопоставимой серии есть достоверное ухудшение. Проверьте возможность безопасного отката.",
        ReportEffectState.UnknownRollback => "Эффект текущего состояния неизвестен: был откат или его результат не подтверждён.",
        ReportEffectState.UnknownChangesNotConfirmed => "Эффект неизвестен: точный набор действующих изменений не подтверждён.",
        ReportEffectState.UnknownNonComparable => "Эффект неизвестен: сопоставимость серии «до/после» не подтверждена.",
        _ => "Эффект неизвестен: нет подтверждённого замера до и после.",
    };

    private static ReportAppliedActions? ProjectApply(TuneSession session, ApplyReport apply,
        out ReportNamedAction[] namedActions, out int omittedNamedActionRows)
    {
        namedActions = []; omittedNamedActionRows = 0;
        var named = new List<ReportNamedAction>(MaximumNamedActionRows);
        if (!string.Equals(session.Id, apply.SessionId, StringComparison.Ordinal) || apply.Results.Count > MaximumFixes ||
            !BoundedUniqueIds(session.SelectedFixIds, MaximumFixes, out var selected) || selected.Count != apply.Results.Count ||
            !BoundedUniqueIds(session.AppliedFixIds, MaximumFixes, out var claimedApplied) || apply.UnrecordedReadbackCount < 0)
            return null;
        var seenFixes = new HashSet<string>(StringComparer.Ordinal);
        var confirmedFixes = new HashSet<string>(StringComparer.Ordinal);
        var seenChanges = new HashSet<long>();
        int noChange = 0, skipped = 0, unverified = 0, failed = 0, changes = 0, confirmedRecords = 0, unverifiedRecords = 0,
            potentialVerified = 0, remaining = 0, compensationAttempts = 0, incompleteCompensations = 0;
        var compensationCounts = new ReportRollbackCounts(0, 0, 0, 0);
        foreach (var row in apply.Results)
        {
            if (row is null || !ValidId(row.FixId) || !selected.Contains(row.FixId) || !seenFixes.Add(row.FixId) || !Enum.IsDefined(row.Outcome)
                || row.Changes is null || row.Unverified is null || row.Changes.Count > MaximumRecords || row.Unverified.Count > row.Changes.Count)
                return null;
            var rowIds = new HashSet<long>();
            foreach (var record in row.Changes)
                if (!ValidRecord(record, session.Id, row.FixId, rolledBack: false) || !seenChanges.Add(record.Id) || !rowIds.Add(record.Id)) return null;
            var unknown = new HashSet<long>();
            foreach (var record in row.Unverified)
                if (!ValidRecord(record, session.Id, row.FixId, rolledBack: false) || !rowIds.Contains(record.Id) || !unknown.Add(record.Id)) return null;
            changes += rowIds.Count; unverifiedRecords += unknown.Count;
            if (changes > MaximumRecords) return null;
            if (row.Outcome != FixOutcome.Failed && row.Compensation is not null) return null;
            bool compensationIncomplete = row.CompensationIncomplete;
            switch (row.Outcome)
            {
                case FixOutcome.Applied when rowIds.Count > 0 && unknown.Count == 0 && row.Error is null:
                    confirmedFixes.Add(row.FixId); confirmedRecords += rowIds.Count; potentialVerified += rowIds.Count; break;
                case FixOutcome.NothingToChange when rowIds.Count == 0 && row.Error is null: noChange++; break;
                case FixOutcome.Skipped when rowIds.Count == 0: skipped++; break;
                case FixOutcome.Unverified when rowIds.Count > 0 && unknown.Count > 0:
                    unverified++; potentialVerified += rowIds.Count - unknown.Count; break;
                case FixOutcome.Failed:
                    failed++; remaining += rowIds.Count;
                    if (row.Compensation is { } compensation)
                    {
                        if (ProjectRollback(session.Id, compensation, row.FixId) is not { } counts ||
                            !TryAdd(compensationCounts, counts, out compensationCounts)) return null;
                        compensationAttempts++;
                    }
                    if (compensationIncomplete) incompleteCompensations++;
                    break;
                default: return null;
            }
            // Derive the names/counts from the same validated row, never re-read
            // mutable receipt records after ProjectApply accepts the batch.
            if (named.Count < MaximumNamedActionRows)
                named.Add(new(SafeActionTitle(row.FixId), row.Outcome, rowIds.Count, unknown.Count, compensationIncomplete));
        }
        if (!confirmedFixes.SetEquals(claimedApplied) || apply.UnrecordedReadbackCount > potentialVerified) return null;
        namedActions = named.ToArray();
        omittedNamedActionRows = seenFixes.Count - namedActions.Length;
        return new(selected.Count, confirmedFixes.Count, noChange, skipped, unverified, failed, changes, confirmedRecords,
            unverifiedRecords, remaining, apply.UnrecordedReadbackCount, !string.IsNullOrWhiteSpace(apply.RestorePoint),
            !string.IsNullOrWhiteSpace(apply.RestorePointWarning), apply.RebootRequired,
            new(compensationAttempts, incompleteCompensations, compensationCounts));
    }

    private static bool TryAdd(ReportRollbackCounts a, ReportRollbackCounts b, out ReportRollbackCounts result)
    {
        result = new(a.RestoredTargets + b.RestoredTargets, a.SupersededLayers + b.SupersededLayers,
            a.ExternalConflictLayers + b.ExternalConflictLayers, a.ErrorEntries + b.ErrorEntries);
        return result.RestoredTargets <= MaximumRecords && result.SupersededLayers <= MaximumRecords &&
            result.ExternalConflictLayers <= MaximumRecords && result.ErrorEntries <= MaximumRecords;
    }

    private static ReportRollbackCounts? ProjectRollback(string sessionId, RollbackReport report, string? fixId = null)
    {
        if ((long)report.Restored.Count + report.SkippedSupersededBy.Count + report.SkippedChangedExternally.Count > MaximumRecords ||
            report.Errors.Count > MaximumRecords || report.RestoredValues.Count != report.Restored.Count) return null;
        var seen = new HashSet<long>();
        foreach (var record in report.Restored)
            if (!ValidRecord(record, sessionId, fixId, rolledBack: true) || !seen.Add(record.Id) || (!report.RestoredValues.TryGetValue(record.Id, out var value) || value is null)) return null;
        foreach (var record in report.SkippedSupersededBy)
            if (!ValidRecord(record, sessionId, fixId, rolledBack: true) || !seen.Add(record.Id)) return null;
        foreach (var record in report.SkippedChangedExternally)
            if (!ValidRecord(record, sessionId, fixId, rolledBack: false) || !seen.Add(record.Id)) return null;
        return new(report.Restored.Count, report.SkippedSupersededBy.Count, report.SkippedChangedExternally.Count, report.Errors.Count);
    }

    private static ReportPostReboot? ProjectPostReboot(TuneSession session)
    {
        var p = session.PostReboot!;
        if (session.AppliedAt is not { } appliedAt || !SafeDate(p.CheckedAt) || p.CheckedAt < appliedAt || p.Verified is < 0 or > MaximumRecords ||
            p.NotApplied is null || p.ReadErrors is null || p.Crashes is null ||
            p.NotApplied.Count > MaximumRecords || p.ReadErrors.Count > MaximumRecords || p.Crashes.Count > MaximumRecords) return null;
        return new(p.Verified, p.NotApplied.Count, p.ReadErrors.Count, p.Crashes.Count);
    }

    private static ReportEffect EffectFor(TuneSession session, ReportAppliedActions? actions, bool explicitRollbackReported,
        bool rollbackRecorded, bool awaitingReboot, bool postRebootUnconfirmed, ReportPostReboot? postReboot, CompareOutcome? comparison,
        bool stoppedForReview)
    {
        if (explicitRollbackReported || rollbackRecorded || session.ResumeSuppressedByRollback) return new(ReportEffectState.UnknownRollback);
        if (comparison is null) return new(ReportEffectState.UnknownNoComparison);
        if (stoppedForReview || actions is not { ConfirmedAtApplyFixes: > 0, UnverifiedFixes: 0, FailedFixes: 0, SkippedFixes: 0, UnrecordedReadbackCount: 0 }
            || awaitingReboot || postRebootUnconfirmed || postReboot?.RequiresReview == true ||
            actions.RebootRequiredAtApply && postReboot is not { ConfirmedTargets: > 0 } || session.PostReboot is not null && postReboot is not { ConfirmedTargets: > 0 } ||
            session.FailedFixes is not { Count: 0 } || session.Maximum || session.AbTests is not { Count: 0 })
            return new(ReportEffectState.UnknownChangesNotConfirmed);
        if (session.Stage != SessionStage.Compared || session.SkipMeasure || session.AppliedAt is not { } appliedAt ||
            comparison.Result is not { Reliable: true, Warnings.Count: 0 } result || result.Metrics.Count != Metrics.All.Count ||
            session.Before is not { Count: >= 2 and <= MaximumRuns } before || session.After is not { Count: >= 2 and <= MaximumRuns } after)
            return new(ReportEffectState.UnknownNonComparable);
        var source = session.MeasureMode switch
        {
            MeasureMode.Synthetic => ReportEffectSource.BenchmarkSceneIntervals,
            MeasureMode.PresentMon => ReportEffectSource.PresentMonIntervals,
            MeasureMode.Game => ReportEffectSource.LegacyEtwPresentIntervals,
            _ => (ReportEffectSource?)null,
        };
        if (source is null) return new(ReportEffectState.UnknownNonComparable);
        string expectedSource = source switch { ReportEffectSource.BenchmarkSceneIntervals => "Opti.Bench", ReportEffectSource.PresentMonIntervals => "PresentMon", _ => "ETW" };
        int frameCount = 0;
        bool ValidRun(MeasurementRun run, bool isBefore)
        {
            if (run is null || !string.Equals(run.Source, expectedSource, StringComparison.OrdinalIgnoreCase) || !SafeDate(run.StartedAt) ||
                (isBefore ? run.StartedAt >= appliedAt : run.StartedAt < appliedAt) || run.FrameTimesMs is not { Count: >= 300 and <= MaximumIntervalsPerRun } frames ||
                run.Conditions is not { } conditions || run.Warnings is not { Count: 0 } || run.ThermalThrottled ||
                !SmallText(run.Label) || !SmallText(conditions.ProcessName) || !SmallText(conditions.Scenario) ||
                !SmallText(conditions.DisplayDevice) || !SmallText(conditions.PowerScheme)) return false;
            frameCount += frames.Count;
            return frameCount <= MaximumIntervalsTotal && frames.All(ms => double.IsFinite(ms) && ms > 0 && ms <= 120_000);
        }
        if (!before.All(r => ValidRun(r, true)) || !after.All(r => ValidRun(r, false)) ||
            session.PostReboot is { } check && after.Any(r => r.StartedAt < check.CheckedAt) || Comparer.CheckConditions(before, after).Any())
            return new(ReportEffectState.UnknownNonComparable);
        // Bounded re-check of per-run aggregates against the same-session measurement series. No raw series is
        // retained; the original comparison engine owns confidence intervals and requires matched conditions.
        var beforeValues = before.Select(r => Metrics.ComputeAll(r.FrameTimesMs)).ToArray();
        var afterValues = after.Select(r => Metrics.ComputeAll(r.FrameTimesMs)).ToArray();
        var seen = new HashSet<MetricId>();
        var keyRows = new List<ReportEffectRow>(3);
        foreach (var metric in result.Metrics)
        {
            if (metric is null || metric.Metric is null || !Enum.IsDefined(metric.Metric.Id) || !seen.Add(metric.Metric.Id))
                return new(ReportEffectState.UnknownNonComparable);
            var def = Metrics.Def(metric.Metric.Id);
            if (metric.Metric.HigherIsBetter != def.HigherIsBetter || !ValidMetric(metric, def,
                beforeValues.Select(v => v[def.Id]).ToArray(), afterValues.Select(v => v[def.Id]).ToArray()))
                return new(ReportEffectState.UnknownNonComparable);
            var kind = def.Id switch { MetricId.AvgFps => ReportEffectMetric.AverageIntervalRate, MetricId.Low1Fps => ReportEffectMetric.SlowestOnePercentRate,
                MetricId.FrameTimeP99 => ReportEffectMetric.P99IntervalMilliseconds, _ => (ReportEffectMetric?)null };
            if (kind is { } key) keyRows.Add(new(key, metric.Before, metric.After, metric.Verdict switch
                { Verdict.Better => ReportMetricVerdict.Better, Verdict.Worse => ReportMetricVerdict.Worse, _ => ReportMetricVerdict.WithinNoise }));
        }
        if (keyRows.Count != 3) return new(ReportEffectState.UnknownNonComparable);
        var overall = keyRows.Any(r => r.Verdict == ReportMetricVerdict.Worse) ? Verdict.Worse :
            keyRows.Any(r => r.Verdict == ReportMetricVerdict.Better) ? Verdict.Better : Verdict.NoChange;
        bool matched = result.Overall == overall && (overall switch
        {
            Verdict.Better => session.Outcome == SessionOutcome.Improved && comparison.Recommendation == Recommendation.Keep,
            Verdict.Worse => session.Outcome == SessionOutcome.Worse && comparison.Recommendation == Recommendation.SuggestRollback,
            Verdict.NoChange => session.Outcome == SessionOutcome.NoEffect && comparison.Recommendation is Recommendation.MarkNoEffect or Recommendation.SuggestRollback,
            _ => false,
        });
        if (!matched) return new(ReportEffectState.UnknownNonComparable);
        return new(overall switch { Verdict.Better => ReportEffectState.ComparableBetter, Verdict.Worse => ReportEffectState.ComparableWorse, _ => ReportEffectState.ComparableWithinNoise },
            source, before.Count, after.Count, Array.AsReadOnly(keyRows.OrderBy(r => r.Metric).ToArray()));
    }

    private static bool ValidMetric(MetricComparison m, MetricDef def, double[] before, double[] after)
    {
        bool ValidValue(double n) => double.IsFinite(n) && n <= MaximumMetricValue && (def.Id == MetricId.FrameTimeStdDev ? n >= 0 : n > 0);
        bool Same(double a, double b) => ValidValue(a) && ValidValue(b) && Math.Abs(a - b) <= 1e-8 * Math.Max(1, Math.Abs(b));
        if (m.BeforeRuns is null || m.AfterRuns is null || m.BeforeRuns.Length != before.Length || m.AfterRuns.Length != after.Length ||
            !m.BeforeRuns.Zip(before).All(p => Same(p.First, p.Second)) || !m.AfterRuns.Zip(after).All(p => Same(p.First, p.Second)) ||
            !Same(m.Before, before.Average()) || !Same(m.After, after.Average()) || m.BeforeCi is null || m.AfterCi is null ||
            !ValidValue(m.BeforeCi.Low) || !ValidValue(m.BeforeCi.High) || !ValidValue(m.AfterCi.Low) || !ValidValue(m.AfterCi.High) ||
            m.BeforeCi.Low > m.BeforeCi.High || m.AfterCi.Low > m.AfterCi.High) return false;
        double spread = Math.Max(before.Max() - before.Min(), after.Max() - after.Min());
        if (!double.IsFinite(m.RunSpread) || m.RunSpread < 0 || Math.Abs(m.RunSpread - spread) > 1e-8 * Math.Max(1, spread)) return false;
        double diff = m.After - m.Before;
        bool significant = !m.BeforeCi.Overlaps(m.AfterCi) && Math.Abs(diff) > m.RunSpread;
        if (def.Id is MetricId.AvgFps or MetricId.Low1Fps or MetricId.FrameTimeP99 && significant &&
            (diff > 0 && m.AfterCi.High < m.BeforeCi.Low || diff < 0 && m.BeforeCi.High < m.AfterCi.Low)) return false;
        var verdict = !significant ? Verdict.NoChange : (def.HigherIsBetter ? diff > 0 : diff < 0) ? Verdict.Better : Verdict.Worse;
        return m.Verdict == verdict;
    }

    private static bool BoundedUniqueIds(IReadOnlyList<string>? ids, int max, out HashSet<string> set)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        set = unique;
        return ids is not null && ids.Count <= max && ids.All(id => ValidId(id) && unique.Add(id));
    }
    private static bool SmallText(string? value) => value is null || value.Length <= 512;
    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(value);
    private static bool SafeDate(DateTimeOffset value) => value.UtcDateTime.Year is >= 2000 and <= 2100;
    private static bool ValidRecord(ChangeRecord? record, string sessionId, string? fixId, bool rolledBack) =>
        record is not null && record.Id > 0 && record.SessionId == sessionId && ValidId(record.FixId) &&
        (fixId is null || record.FixId == fixId) && record.RolledBack == rolledBack && (record.RolledBackAt is not null) == rolledBack;
}
