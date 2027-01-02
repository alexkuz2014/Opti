using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow.Sessions;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow;

public enum Recommendation { Keep, MarkNoEffect, SuggestRollback, NeedMoreData }

public sealed record CompareOutcome(ComparisonResult Result, Recommendation Recommendation, string Message);

/// <summary>Brain selection was rejected at the initial dispatch gate, before
/// the workflow creates a restore point, publishes a pending session or writes
/// any setting/journal row. Not used for errors after dispatch.</summary>
public sealed class BrainDispatchRejectedException : InvalidOperationException
{
    internal BrainDispatchRejectedException() :
        base("Пакет Brain не подтверждён в текущей проверке. Выполните новый анализ. Настройки не изменены.") { }
}

/// <summary>
/// Сценарий из §2 ТЗ: анализ → замер «до» → стратегия → применение (+ точка восстановления, журнал) →
/// перезагрузка с продолжением → самопроверка → замер «после» → честное сравнение → решение.
/// Общий для консольной программы и интерфейса.
/// </summary>
public sealed partial class TuneWorkflow
{
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;
    private readonly IRestorePointService? _restore;
    private readonly IResumeScheduler? _scheduler;
    private readonly ICrashEventSource? _crashes;
    // Intentionally not serialized or reconstructed by Store.Load. This is custody of a
    // locally started Brain session, not a permission to apply any particular fix.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TuneSession, object> _liveBrainSessions = new();
    private bool IsLiveBrainSession(TuneSession session) => session.BrainReviewOnly &&
        _liveBrainSessions.TryGetValue(session, out _);

    public TuneWorkflow(OptiSettings settings, SessionStore store, IBackendRegistry backends, IChangeJournal journal,
        IRestorePointService? restore = null, IResumeScheduler? scheduler = null, ICrashEventSource? crashes = null,
        IReadOnlyList<IFix>? catalog = null)
    {
        Settings = settings;
        Store = store;
        _backends = backends;
        _journal = journal;
        _restore = restore;
        _scheduler = scheduler;
        _crashes = crashes;
        Catalog = catalog ?? FixCatalog.All();
    }

    public OptiSettings Settings { get; }
    public SessionStore Store { get; }
    public IReadOnlyList<IFix> Catalog { get; }
    public IChangeJournal Journal => _journal;
    /// <summary>Бэкенды настроек — для полного отката вне сессий.</summary>
    public IBackendRegistry BackendsForRollback => _backends;

    public TuneSession StartSession(AnalysisResult analysis, UserGoal goal, bool monitoringReviewOnly = false, bool brainReviewOnly = false)
    {
        var s = new TuneSession { Goal = goal, Profile = analysis.Profile, Findings = analysis.Findings,
            MonitoringReviewOnly = monitoringReviewOnly || brainReviewOnly, BrainReviewOnly = brainReviewOnly };
        Store.Save(s);
        if (brainReviewOnly) _liveBrainSessions.Add(s, new object());
        return s;
    }

    public StrategyPlan BuildPlan(TuneSession s)
    {
        var plan = new StrategyEngine(Catalog).Build(s.Profile!, s.Findings, s.Goal);
        var excluded = new HashSet<string>(Settings.ExcludedFixIds, StringComparer.OrdinalIgnoreCase);
        foreach (var p in plan.Fixes.Where(p => excluded.Contains(p.Fix.Id)).ToList())
        {
            plan.Fixes.Remove(p);
            plan.Excluded.Add(new ExcludedFix(p.Fix.Id, "исключено в настройках", p.TriggeredBy));
        }
        return plan;
    }

    public void RecordBefore(TuneSession s, IEnumerable<MeasurementRun> runs)
    {
        s.Before.AddRange(runs);
        if (s.Stage < SessionStage.MeasuredBefore) s.Stage = SessionStage.MeasuredBefore;
        Store.Save(s);
    }

    /// <summary>
    /// Применяет исправления. Если нужна перезагрузка — ставит задачу продолжения при входе
    /// (resumeCommand — «"путь к exe" аргументы»).
    /// </summary>
    public ApplyReport Apply(TuneSession s, IReadOnlyList<IFix> fixes, string? resumeExe = null, string resumeArgs = "resume",
        AdaptiveSettingApproval? brainApproval = null)
    {
        if (s.BrainReviewOnly)
        {
            if (fixes is not { Count: > 0 and <= 2 })
                throw new BrainDispatchRejectedException();
            var exact = fixes.ToArray();
            if (!ValidateBrainDispatch(s, fixes, exact, brainApproval))
                throw new BrainDispatchRejectedException();
            // Execute the private validated ordering only, never re-enumerate a
            // caller's mutable collection after the final dispatch check.
            fixes = Array.AsReadOnly(exact);
        }
        bool automatic = s.AutoMode;
        if (s.MonitoringReviewOnly && automatic)
            throw new InvalidOperationException("После наблюдения разрешён только явный просмотр и подтверждение исправлений.");
        bool guardedBatch = automatic || s.MonitoringReviewOnly;
        if (s.AutomaticApplyPending || guardedBatch && s.FailedFixes.Count > 0)
        {
            s.AutoMode = false;
            throw new InvalidOperationException("Предыдущее автоприменение требует проверки. Проверьте «Историю» и выполните новый анализ.");
        }
        Store.AssertCanApply(s);
        var options = s.FixOptions.ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)kv.Value, StringComparer.OrdinalIgnoreCase);
        if (s.BrainReviewOnly && brainApproval!.Settings.SingleOrDefault(r =>
            r.Kind == AdaptiveSettingKind.SingleGameGpuPreference) is { GamePath: { } exactGpuPath })
        {
            // Only the already validated, explicitly approved path reaches the
            // one-target executor. Do not persist it as a new session option.
            options[FixIds.GpuPrefDgpu] = new Dictionary<string, string>(StringComparer.Ordinal)
                { [GpuPreferenceDgpuFix.BrainExactTargetOption] = exactGpuPath };
        }
        if (guardedBatch)
        {
            // Publication before the first backend operation. Losing the process or a
            // subsequent journal/session receipt cannot leave an auto-resumable execution.
            s.AutoMode = false;
            s.AutomaticApplyPending = true;
            Store.Save(s);
        }
        var report = new ApplyService(_backends, _journal, _restore).Apply(s.Profile!, fixes, s.Goal, options, s.Id,
            recordReadbackEvidence: !automatic && !s.Maximum, stopAutomaticBatchOnReview: guardedBatch,
            exactReviewedRow: s.BrainReviewOnly ? row => ExactBrainApplyRow(brainApproval!, fixes, row) : null);
        s.SelectedFixIds = fixes.Select(f => f.Id).ToList();
        foreach (var r in report.Results)
        {
            if (r.Outcome == FixOutcome.Applied && r.Unverified.Count == 0) s.AppliedFixIds.Add(r.FixId);
            else if (r.Outcome is FixOutcome.Failed or FixOutcome.Unverified || r.Unverified.Count > 0)
            {
                string problem = $"{r.FixId}: {r.Error ?? "применение не подтверждено"}";
                s.FailedFixes.Add(problem);
                s.Notes.Add(problem);
            }
            else if (guardedBatch && r.Outcome == FixOutcome.Skipped)
                s.Notes.Add($"{r.FixId}: {r.Error ?? "не выполнялось"}");
        }
        if (guardedBatch && report.RequiresAutomaticReview)
        {
            s.Notes.Add(s.MonitoringReviewOnly
                ? "Подтверждённый пакет остановлен: результат не подтверждён. Повтор не запускается."
                : "Автоплан остановлен: результат не подтверждён. Автоматический повтор не запускается.");
            if (report.ReadbackEvidenceWarning is { } custodyWarning) s.FailedFixes.Add(custodyWarning);
            // A stopped Brain row may correctly report no new write rather than
            // a failed setter. Persist the group-level review requirement so an
            // application restart cannot turn it into a success continuation.
            if (s.BrainReviewOnly && report.StoppedForReview && s.FailedFixes.Count == 0)
                s.FailedFixes.Add("Пакет Brain изменился при применении. Продолжение остановлено; проверьте историю.");
            // No new remaining rows in this stopped batch: do not offer a comparison
            // purporting to measure the effect of this batch.
            if (!report.RebootRequired && report.Results.All(r => r.Changes.Count == 0 && !r.CompensationIncomplete))
                s.SkipMeasure = true;
        }
        s.AppliedAt = DateTimeOffset.Now;
        s.RestorePoint ??= report.RestorePoint;
        if (report.RestorePointWarning is not null) s.Notes.Add(report.RestorePointWarning);
        if (report.ReadbackEvidenceWarning is { } evidenceWarning) s.Notes.Add(evidenceWarning);
        s.RebootRequired = report.RebootRequired;
        s.Stage = report.RebootRequired ? SessionStage.AwaitingReboot : SessionStage.Applied;
        if (guardedBatch)
        {
            s.AutomaticApplyPending = false;
            s.AutoMode = automatic && !report.RequiresAutomaticReview;
        }
        if (report.RebootRequired) PrepareResumeReceipt(s, resumeExe);
        bool published = false;
        try { Store.Save(s); published = true; }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or InvalidDataException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
            && report.Results.Any(r => r.Changes.Any(c => !c.RolledBack)))
        {
            // Сбой публикации не отменяет записи этого запуска, даже если чтение их не подтвердило.
            throw new InvalidOperationException("Не удалось сохранить результат сессии. Настройки могли измениться. " +
                "Не повторяйте применение до проверки записей в «Истории».", ex);
        }
        finally
        {
            if (guardedBatch && !published)
            {
                s.AutoMode = false;
                s.AutomaticApplyPending = true;
            }
        }
        if (report.RebootRequired) ScheduleDurableResume(s, resumeExe, resumeArgs);
        return report;
    }

    /// <summary>
    /// Explicit History recovery only. No setting writes, rollback, comparison or auto continuation.
    /// A zero active owned-row check retires an interrupted plan, not an assertion that Windows never changed.
    /// </summary>
    public TuneSession? ResolveInterruptedAutomaticApply(TuneSession owner)
    {
        if (!owner.AutomaticApplyPending || owner.AutoMode) return null;
        Store.AssertCanApply(owner);
        var saved = Store.Load(owner.Id);
        if (saved is not { AutomaticApplyPending: true, AutoMode: false } ||
            saved.CreatedAt != owner.CreatedAt || saved.BrainReviewOnly != owner.BrainReviewOnly ||
            saved.MonitoringReviewOnly != owner.MonitoringReviewOnly || saved.Stage == SessionStage.AwaitingReboot ||
            saved.AbTests.Any(a => a.Phase != AbPhase.Decided)) return null;

        var records = _journal.GetAll();
        // An unrecognized owner could be one of this session's rows; do not infer absence.
        if (records.Any(r => r is null || string.IsNullOrWhiteSpace(r.SessionId)) ||
            records.Any(r => !r.RolledBack && OwnsChange(saved, r))) return null;
        Store.AssertCanApply(owner);
        Store.AssertCanApply(saved);

        // Only publish the exact re-read owner, never the caller's possibly edited profile.
        saved.AutoMode = false;
        saved.AutomaticApplyPending = false;
        saved.SkipMeasure = true;
        saved.Stage = SessionStage.Closed;
        if (saved.Outcome != SessionOutcome.RolledBack) saved.Outcome = SessionOutcome.Unknown;
        saved.Notes.Add("Проверка истории: активных записей этой сессии не обнаружено. Итог прерванного автоплана неизвестен; автоматический повтор и сравнение не запускаются.");
        Store.Save(saved);
        return saved;
    }

    /// <summary>Перезагрузка понадобилась уже после применения (например, из-за драйверов): ставим продолжение на вход пользователя.</summary>
    public void RequireReboot(TuneSession s, string? resumeExe)
    {
        if (s.RebootRequired) return;
        s.RebootRequired = true;
        s.Stage = SessionStage.AwaitingReboot;
        PrepareResumeReceipt(s, resumeExe);
        Store.Save(s);
        ScheduleDurableResume(s, resumeExe, "resume");
    }

    // Before creating a possible next-logon action, prove that the exact pending state is
    // already durable. A later receipt write failure cannot erase this initial pending state.
    private void PrepareResumeReceipt(TuneSession s, string? exe)
    {
        s.ResumeTaskCleanupReceipt = null;
        // A crash between this saved receipt and registration leaves an unknown attempt, not a proven task.
        s.ResumeTaskScheduleReceipt = new(ResumeTaskOperation.Schedule,
            _scheduler is null || exe is null ? ResumeTaskOutcome.NotRequested : ResumeTaskOutcome.Unknown, ResumeTaskPhase.Input);
    }

    private void ScheduleDurableResume(TuneSession s, string? exe, string args)
    {
        if (_scheduler is null || exe is null) return;
        try
        {
            ValidateResumeOwner(s, ResumeTaskOperation.Schedule);
            _scheduler.ScheduleOnLogon(exe, args);
            s.ResumeTaskScheduleReceipt = (_scheduler as IResumeSchedulerReceipts)?.LastReceipt;
        }
        catch (Exception ex)
        {
            s.ResumeTaskScheduleReceipt = ex is ResumeSchedulerException typed ? typed.Receipt :
                new(ResumeTaskOperation.Schedule, ResumeTaskOutcome.Unknown, ResumeTaskPhase.Register);
            s.Notes.Add("Не удалось создать или подтвердить задачу продолжения. " +
                (ex is ResumeSchedulerException ? ex.Message : "Итог планировщика неизвестен.") +
                " После перезагрузки запустите Opti вручную.");
        }
        try { Store.Save(s); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            InvalidDataException or System.Security.SecurityException or System.Text.Json.JsonException)
        {
            // The pending state was published first. No additional application/registration/overwrite.
            s.Notes.Add("Не удалось сохранить подтверждение планировщика. Состояние продолжения проверьте в «Истории».");
        }
    }

    private void ValidateResumeOwner(TuneSession s, ResumeTaskOperation operation)
    {
        try
        {
            Store.AssertCanApply(s);
            var saved = Store.Load(s.Id);
            var pendingAb = s.AbTests.Where(a => a.Phase == AbPhase.AwaitRebootB).Select(a => a.FixId).ToArray();
            if (saved is not null && saved.CreatedAt == s.CreatedAt && s.AppliedAt is not null &&
                saved.AppliedAt == s.AppliedAt && saved.Stage == s.Stage && saved.RebootRequired == s.RebootRequired &&
                saved.AbTests.Where(a => a.Phase == AbPhase.AwaitRebootB).Select(a => a.FixId).SequenceEqual(pendingAb) &&
                (s.Stage == SessionStage.AwaitingReboot && pendingAb.Length == 0 || pendingAb.Length == 1 && s.Stage != SessionStage.AwaitingReboot))
            {
                Store.AssertCanApply(s);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            InvalidDataException or System.Security.SecurityException or System.Text.Json.JsonException) { }
        throw new ResumeSchedulerException(new(operation, ResumeTaskOutcome.PendingStateMismatch, ResumeTaskPhase.Input));
    }

    private const string ResumeCleanupWarning = "Не удалось подтвердить отмену задачи продолжения.";

    public static string? ResumeWarningSince(TuneSession s, int priorNoteCount) =>
        s.Notes.Skip(Math.Clamp(priorNoteCount, 0, s.Notes.Count))
            .FirstOrDefault(note => note.StartsWith(ResumeCleanupWarning, StringComparison.Ordinal));

    private void TryCancelResume(TuneSession s)
    {
        try
        {
            if (_scheduler is IResumeSchedulerReceipts) ValidateResumeOwner(s, ResumeTaskOperation.Cancel);
            _scheduler?.Cancel();
            s.ResumeTaskCleanupReceipt = (_scheduler as IResumeSchedulerReceipts)?.LastReceipt;
        }
        catch (Exception ex)
        {
            // Ошибка планировщика не говорит о состоянии применённых настроек.
            s.ResumeTaskCleanupReceipt = ex is ResumeSchedulerException typed ? typed.Receipt :
                new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.Unknown, ResumeTaskPhase.Delete);
            s.Notes.Add(ResumeCleanupWarning + " При следующем входе Opti может запуститься снова. " +
                (ex is ResumeSchedulerException ? ex.Message : "Итог планировщика неизвестен."));
        }
    }

    /// <summary>Вызывается при запуске программы: если сессия ждала перезагрузку и она была — самопроверка.</summary>
    public PostRebootReport? ResumeIfRebooted(TuneSession s)
    {
        if (s.BrainReviewOnly) return null;
        if (s.Stage != SessionStage.AwaitingReboot || s.AppliedAt is null) return null;
        if (!RebootHelper.RebootedSince(s.AppliedAt.Value)) return null;
        TryCancelResume(s);
        var report = new PostRebootCheck(_backends, _journal, _crashes).Run(s.Id, s.AppliedAt.Value);
        s.PostReboot = report;
        s.Stage = SessionStage.VerifiedAfterReboot;
        if (report.SuggestRollback) s.Notes.Add("После применения были сбои системы — рекомендуется откат.");
        Store.Save(s);
        return report;
    }

    public void RecordAfter(TuneSession s, IEnumerable<MeasurementRun> runs)
    {
        s.After.AddRange(runs);
        s.Stage = SessionStage.MeasuredAfter;
        Store.Save(s);
    }

    /// <summary>Тот же расчёт для истории и отчёта, но без перезаписи этапа и результата сессии.</summary>
    public static ComparisonResult CompareMeasurements(TuneSession s)
        => new Comparer().Compare(s.Before, s.After, ValidationWarning(s));

    private static string? ValidationWarning(TuneSession s) => s.PostReboot switch
    {
        _ when s.Stage == SessionStage.AwaitingReboot || s.RebootRequired && s.PostReboot is null
            => "Проверка после перезагрузки не завершена. Замеры показаны только для справки.",
        { SuggestRollback: true } => "После изменений были сбои системы. Рекомендуется откат.",
        { NotApplied.Count: > 0 } or { ReadErrors.Count: > 0 } => "После перезагрузки не удалось подтвердить все изменения.",
        { Verified: <= 0 } => "После перезагрузки нет подтверждённых изменений. Замеры показаны только для справки.",
        { } check when check.CheckedAt < s.AppliedAt
            => "Проверка предшествует применению изменений. Эффект не подтверждён.",
        _ when s.FailedFixes.Count > 0 => "Не все исправления применены и подтверждены. По этим замерам нельзя оценить эффект всего набора.",
        // Ручной план мог целиком оказаться уже выполненным. Без сведений о выборе
        // нельзя делать такой вывод, а у «Максимума» есть отдельные шаги вне AppliedFixIds.
        _ when s is { AutoMode: false, Maximum: false, AppliedAt: { } applied,
            SelectedFixIds.Count: > 0, AppliedFixIds.Count: 0 } && applied != default
            => "Нет подтверждённых изменений выбранных настроек. Замеры показаны только для справки.",
        _ => null,
    };

    public CompareOutcome Compare(TuneSession s)
    {
        var result = CompareMeasurements(s);
        var (rec, outcome, msg) = result.Overall switch
        {
            Verdict.Better => (Recommendation.Keep, SessionOutcome.Improved, "Стало лучше: улучшение больше шума измерений. Изменения сохранены."),
            Verdict.Worse => (Recommendation.SuggestRollback, SessionOutcome.Worse, "Стало хуже. Рекомендуется откатить изменения этой сессии."),
            Verdict.NoChange => (Settings.RollbackWhenNoEffect ? Recommendation.SuggestRollback : Recommendation.MarkNoEffect, SessionOutcome.NoEffect,
                                 "Без изменений: разница в пределах шума. Изменения помечены как «не дали эффекта»" +
                                 (Settings.RollbackWhenNoEffect ? ". Рекомендуется откат." : ".")),
            _ => (Recommendation.NeedMoreData, SessionOutcome.Unknown, ValidationWarning(s) ??
                 "Недостаточно надёжных данных. Повторите замер в одинаковых условиях: не менее двух надёжных прогонов «до» и «после»."),
        };
        s.Outcome = outcome;
        s.Stage = SessionStage.Compared;
        Store.Save(s);
        return new CompareOutcome(result, rec, msg);
    }

    /// <summary>Только сама сессия и её записанные A/B-проверки. Совпадения префикса недостаточно.</summary>
    public static bool OwnsChange(TuneSession s, ChangeRecord change) =>
        string.Equals(change.SessionId, s.Id, StringComparison.Ordinal) ||
        s.AbTests.Any(ab => string.Equals(change.SessionId, AbSessionId(s, ab), StringComparison.Ordinal));

    private static bool ShouldPauseForRollback(TuneSession s) =>
        s.AutoMode && s.Stage is SessionStage.Applied or SessionStage.AwaitingReboot or SessionStage.VerifiedAfterReboot;

    /// <summary>
    /// После подтверждения отката и до первой записи сохраняет остановку автоцикла.
    /// Проверка после перезагрузки остаётся доступна. При ошибке сохранения возвращает флаг
    /// в исходное состояние и пробрасывает исключение: начинать откат в этом случае нельзя.
    /// </summary>
    public void PauseForRollback(TuneSession s) => PauseForRollbackIfNeeded(s);

    private bool PauseForRollbackIfNeeded(TuneSession s)
    {
        if (!ShouldPauseForRollback(s)) return false;
        s.AutoMode = false;
        try { Store.Save(s); }
        catch
        {
            s.AutoMode = true;
            throw;
        }
        return true;
    }

    /// <summary>
    /// Откат точно выбранных действующих записей, в том числе вне одной сессии. Передать снимок
    /// до подтверждения, не новый запрос по фильтру. Пустой набор не означает «откатить всё».
    /// </summary>
    public RollbackReport RollbackJournal(IReadOnlyList<ChangeRecord> approved) => RollbackJournal(approved, null);

    private RollbackReport RollbackJournal(IReadOnlyList<ChangeRecord> approved, PlanProof? plan)
    {
        ArgumentNullException.ThrowIfNull(approved);
        var selected = approved.ToArray();
        if (selected.Length == 0) return new RollbackReport();
        static RollbackReport Blocked(string reason) => new() { Errors = { "Откат не начат: " + reason } };
        try
        {
            var owners = JournalOwners(selected);
            var current = _journal.GetAll().ToDictionary(r => r.Id);
            if (selected.DistinctBy(r => r.Id).Count() != selected.Length ||
                selected.Any(r => !current.TryGetValue(r.Id, out var saved) || !SameActiveChange(r, saved)))
                return Blocked("выбранные записи изменились. Проверьте журнал заново.");

            // Точечный возврат схемы не может останавливать автоцикл или быть откатом без владельца.
            if (plan is not null && !MatchesPlan(plan, owners, current.Values))
                return Blocked("запись схемы питания или её владелец изменились.");

            // Одна сессия может владеть и обычными строками, и несколькими подсессиями A/B.
            var affected = owners.Values.OfType<TuneSession>().Distinct().Where(s => s.Stage != SessionStage.Closed)
                .Select(s => (Session: s, Children: s.AbTests.Where(a => a.Phase != AbPhase.Decided &&
                    owners.ContainsKey(AbSessionId(s, a))).ToList())).ToList();
            if (affected.Any(x => x.Children.Any(a => a.Phase is not (AbPhase.AwaitRebootB or AbPhase.MeasureB)) ||
                x.Children.GroupBy(a => a.FixId).Any(g => g.Count() > 1)))
                return Blocked("не удалось установить этап затронутой A/B-проверки.");

            foreach (var (s, children) in affected)
            {
                if (s.ResumeSuppressedByRollback && !s.AutoMode && children.Count == 0) continue;
                s.ResumeSuppressedByRollback = true;
                s.AutoMode = false;
                foreach (var ab in children)
                {
                    ab.Phase = AbPhase.Decided;
                    ab.Verdict = Verdict.Insufficient;
                    ab.KeptB = false;
                    ab.Summary = "Проверка остановлена по запросу отката. Результат отката смотрите в журнале.";
                }
                Store.Save(s);
            }

            // Перечитываем всех владельцев до первого обращения к настройкам. Уже выполненные
            // остановки не отменяем при конфликте с другой копией программы.
            var confirmed = JournalOwners(selected);
            foreach (var (id, prior) in owners)
            {
                var saved = confirmed[id];
                if (prior?.Id != saved?.Id || prior?.CreatedAt != saved?.CreatedAt || prior?.Stage != saved?.Stage ||
                    saved is { Stage: not SessionStage.Closed } && (saved.AutoMode || !saved.ResumeSuppressedByRollback ||
                        saved.AbTests.Any(a => a.Phase != AbPhase.Decided && AbSessionId(saved, a) == id)))
                    return Blocked("состав сессий или состояние продолжения изменились. Проверьте историю.");
            }
            if (plan is not null && !MatchesPlan(plan, confirmed, _journal.GetAll()))
                return Blocked("не удалось подтвердить прежнюю схему и закрытую сессию.");
        }
        catch
        {
            return Blocked("не удалось проверить журнал, историю или остановку автоцикла. Проверьте затронутые сессии.");
        }
        return new RollbackService(_backends, _journal).RollbackRecords(selected);
    }

    private Dictionary<string, TuneSession?> JournalOwners(ChangeRecord[] selected)
    {
        var sessions = Store.CompleteForRollback();
        if (sessions.Any(s => s.Notes is null || s.Notes.Any(n => n is null) ||
                s.AbTests is null || s.AbTests.Any(a => a is null ||
                string.IsNullOrWhiteSpace(a.FixId) || !Enum.IsDefined(a.Phase))))
            throw new InvalidDataException("Неполная история сессий.");
        // Два разных владельца одного ID неоднозначны. Отсутствие владельца допустимо для отдельных твиков.
        return selected.DistinctBy(r => r.SessionId).ToDictionary(r => r.SessionId,
            r => sessions.SingleOrDefault(s => OwnsChange(s, r)), StringComparer.Ordinal);
    }

    private static bool SameActiveChange(ChangeRecord expected, ChangeRecord saved) =>
        !expected.RolledBack && !saved.RolledBack && expected.RolledBackAt is null && saved.RolledBackAt is null &&
        !string.IsNullOrWhiteSpace(saved.SessionId) && !string.IsNullOrWhiteSpace(saved.FixId) &&
        !string.IsNullOrWhiteSpace(saved.Target) && saved.Before is not null && saved.After is not null &&
        expected.Id > 0 && expected.Id == saved.Id && expected.Timestamp.EqualsExact(saved.Timestamp) &&
        expected.SessionId == saved.SessionId && expected.FixId == saved.FixId && expected.Type == saved.Type &&
        expected.Target == saved.Target && expected.ParentId == saved.ParentId && expected.Before == saved.Before &&
        expected.Previous == saved.Previous && expected.After == saved.After;

    public RollbackReport RollbackSession(TuneSession s) => RollbackSelected(s, null);

    public RollbackReport RollbackFix(TuneSession s, string fixId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fixId);
        return RollbackSelected(s, fixId);
    }

    private RollbackReport RollbackSelected(TuneSession s, string? fixId)
    {
        var r = new RollbackReport();
        try { PauseForRollback(s); }
        catch (Exception ex)
        {
            r.Errors.Add($"Откат не начат: не удалось сохранить остановку автоцикла сессии {s.Id}. После перезагрузки возможен автозамер. {ex.Message}");
            return r;
        }

        try
        {
            var selected = _journal.GetAll().Where(x => OwnsChange(s, x) &&
                (fixId is null || string.Equals(x.FixId, fixId, StringComparison.OrdinalIgnoreCase)));
            r = new RollbackService(_backends, _journal).RollbackRecords(selected);
        }
        catch (Exception ex) { r.Errors.Add("Не удалось подтвердить откат по журналу: " + ex.Message); }

        return SaveSelectedRollbackResult(s, fixId, r);
    }

    private RollbackReport SaveSelectedRollbackResult(TuneSession s, string? fixId, RollbackReport r)
    {
        if (fixId is null)
        {
            if (r.Errors.Count > 0 || r.SkippedChangedExternally.Count > 0)
                s.Outcome = SessionOutcome.Unknown;
            else if (r.Restored.Count > 0 || r.SkippedSupersededBy.Count > 0)
                s.Outcome = SessionOutcome.RolledBack;
        }
        var label = fixId ?? DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm");
        s.Notes.Add($"Откат {label}: {RollbackSummary(r)}");
        try { Store.Save(s); }
        catch (Exception ex) { r.Errors.Add($"Не удалось сохранить результат отката сессии {s.Id}: {ex.Message}"); }
        return r;
    }

    private static string RollbackSummary(RollbackReport r) =>
        $"восстановлено: {r.Restored.Count}." +
        (r.SkippedChangedExternally.Count > 0 ? $" Текущее значение отличается, пропущено: {r.SkippedChangedExternally.Count}." : "") +
        (r.SkippedSupersededBy.Count > 0 ? $" Действуют более поздние изменения: {r.SkippedSupersededBy.Count}." : "") +
        (r.Errors.Count > 0 ? $" Ошибки отката: {string.Join("; ", r.Errors)}." : "");

    public void Close(TuneSession s)
    {
        s.Stage = SessionStage.Closed;
        Store.Save(s);
    }

    // ---------------- A/B спорных настроек ----------------

    /// <summary>Начало A/B: вариант A — текущее состояние системы.</summary>
    public AbTestRecord StartAb(TuneSession s, string fixId, string? variantB = null)
    {
        if (s.BrainReviewOnly) throw new InvalidOperationException("Для отдельной A/B-проверки выполните новый ручной анализ.");
        var fix = FindFix(fixId);
        if (!fix.RequiresAbTest && fix.Risk == RiskLevel.Safe)
            throw new ArgumentException($"{fixId} не требует A/B-проверки.");
        var ab = new AbTestRecord { FixId = fix.Id, VariantA = "как сейчас", VariantB = variantB ?? fix.Title };
        EnsureAbIsolation(s, ab);
        s.AbTests.RemoveAll(a => a.FixId.Equals(fixId, StringComparison.OrdinalIgnoreCase) && a.Phase != AbPhase.Decided);
        if (variantB is not null)
        {
            if (!s.FixOptions.TryGetValue(fix.Id, out var o)) s.FixOptions[fix.Id] = o = new();
            o["variant"] = variantB;
        }
        else if (s.FixOptions.TryGetValue(fix.Id, out var options)) options.Remove("variant");
        s.AbTests.Add(ab);
        Store.Save(s);
        return ab;
    }

    public AbTestRecord CurrentAb(TuneSession s) =>
        s.AbTests.LastOrDefault(a => a.Phase != AbPhase.Decided) ?? throw new InvalidOperationException("Нет незавершённой A/B-проверки.");

    private void EnsureAbIsolation(TuneSession s, AbTestRecord ab)
    {
        // На сессию один момент применения и одна задача продолжения. Нельзя смешать две активные проверки
        // или повторно использовать подсессию журнала, где ещё есть изменения этой же настройки.
        var ids = s.AbTests.Where(a => a.Phase is AbPhase.AwaitRebootB or AbPhase.MeasureB)
            .Select(a => AbSessionId(s, a)).Append(AbSessionId(s, ab)).ToHashSet(StringComparer.Ordinal);
        if (_journal.GetAll().Any(r => !r.RolledBack && ids.Contains(r.SessionId)))
            throw new InvalidOperationException("Сначала завершите предыдущую A/B-проверку или откатите её изменения.");
    }

    public void RecordAbA(TuneSession s, IEnumerable<MeasurementRun> runs)
    {
        var ab = CurrentAb(s);
        if (ab.Phase != AbPhase.MeasureA) throw new InvalidOperationException("Замер варианта A уже завершён.");
        var series = runs.ToList();
        if (series.Any(r => !double.IsFinite(r.DurationSec)))
            throw new InvalidOperationException("В замере A некорректные интервалы между кадрами. Повторите замер.");
        ab.RunsA = series;
        ab.Summary = null;
        ab.Phase = AbPhase.ApplyB;
        Store.Save(s);
    }

    /// <summary>Применяет вариант B отдельной подсессией журнала («{id}-ab-{fix}»), чтобы откатывать его независимо.</summary>
    public ApplyReport ApplyAbB(TuneSession s, string? resumeExe = null)
    {
        if (s.BrainReviewOnly) throw new InvalidOperationException("Для отдельной A/B-проверки выполните новый ручной анализ.");
        var ab = CurrentAb(s);
        if (ab.Phase != AbPhase.ApplyB) throw new InvalidOperationException("Сейчас нельзя применять вариант B.");
        Store.AssertCanApply(s);
        EnsureAbIsolation(s, ab);
        // Перепроверяем непосредственно перед записью, в том числе при продолжении старой сессии.
        var issues = Comparer.CheckSeries(ab.RunsA, "A");
        if (issues.Count > 0)
        {
            ab.Phase = AbPhase.MeasureA;
            ab.Summary = "Вариант B не применяли. Повторите замер A: " + string.Join(" ", issues);
            Store.Save(s);
            throw new InvalidOperationException(ab.Summary);
        }
        var fix = FindFix(ab.FixId);
        var options = s.FixOptions.ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)kv.Value, StringComparer.OrdinalIgnoreCase);
        var report = new ApplyService(_backends, _journal, _restore).Apply(s.Profile!, new[] { fix }, s.Goal, options, AbSessionId(s, ab));
        s.RestorePoint ??= report.RestorePoint;
        if (report.RestorePointWarning is not null) s.Notes.Add(report.RestorePointWarning);
        var res = report.Results.Single();
        if (res.Outcome != FixOutcome.Applied || res.Unverified.Count > 0)
        {
            ab.Verdict = Verdict.Insufficient;
            ab.Phase = AbPhase.Decided;
            if (res.Outcome == FixOutcome.NothingToChange)
                ab.Summary = "Вариант B уже установлен. Сравнить разные настройки невозможно.";
            else if (res.Outcome == FixOutcome.Skipped)
                ab.Summary = $"Применение варианта B ({ab.FixId}) пропущено.";
            else if (res.Outcome == FixOutcome.Failed)
                ab.Summary = $"Ошибка применения варианта B ({ab.FixId}): {res.Error}" +
                    (res.CompensationIncomplete ? " Откат не завершён. Проверьте журнал изменений." : "");
            else
            {
                // Неподтверждённая запись могла сработать. Снять только B, не перезаписывая чужое значение.
                var rb = RollbackAb(s, ab);
                ab.Summary = $"Применение варианта B ({ab.FixId}) не подтверждено." + AbRollbackSummary(rb, fix.RequiresReboot);
            }
            Store.Save(s);
            throw new InvalidOperationException(ab.Summary);
        }
        s.AppliedAt = DateTimeOffset.Now;
        ab.Phase = report.RebootRequired ? AbPhase.AwaitRebootB : AbPhase.MeasureB;
        if (report.RebootRequired) PrepareResumeReceipt(s, resumeExe);
        Store.Save(s);
        if (report.RebootRequired) ScheduleDurableResume(s, resumeExe, "resume");
        return report;
    }

    /// <summary>После перезагрузки в A/B: переводит в фазу замера B.</summary>
    public bool ResumeAbIfRebooted(TuneSession s)
    {
        if (s.BrainReviewOnly) return false;
        var ab = s.AbTests.LastOrDefault(a => a.Phase == AbPhase.AwaitRebootB);
        if (ab is null || s.AppliedAt is null || !RebootHelper.RebootedSince(s.AppliedAt.Value)) return false;
        TryCancelResume(s);
        ab.Phase = AbPhase.MeasureB;
        Store.Save(s);
        return true;
    }

    /// <summary>Решение A/B: вариант B остаётся только при достоверном улучшении, иначе откатывается.</summary>
    public (AbTestRecord Ab, ComparisonResult Result, RollbackReport? Rollback) DecideAb(TuneSession s, IEnumerable<MeasurementRun> runsB)
    {
        var ab = CurrentAb(s);
        if (ab.Phase is not (AbPhase.MeasureB or AbPhase.AwaitRebootB))
            throw new InvalidOperationException("Вариант B ещё не применён.");
        var series = runsB.ToList();
        // JSON с NaN/Infinity записать нельзя. Не теряем решение об откате из-за повреждённого прогона.
        ab.RunsB = series.Where(r => double.IsFinite(r.DurationSec)).ToList();
        var warning = ValidateAbB(s, ab);
        if (ab.RunsB.Count != series.Count) warning ??= "В замере B некорректные интервалы между кадрами.";
        var result = new Comparer().Compare(ab.RunsA, ab.RunsB, warning);
        ab.Verdict = result.Overall;
        RollbackReport? rb = null;
        if (result.Reliable && result.Overall == Verdict.Better)
        {
            ab.KeptB = true;
            ab.Summary = $"«{ab.VariantB}» лучше — оставлено.";
            if (!s.AppliedFixIds.Contains(ab.FixId)) s.AppliedFixIds.Add(ab.FixId);
        }
        else
        {
            ab.KeptB = false;
            rb = RollbackAb(s, ab);
            var reason = warning ?? result.Overall switch
            {
                Verdict.Worse => $"«{ab.VariantB}» хуже.",
                Verdict.NoChange => $"«{ab.VariantB}»: разница в пределах шума.",
                _ => "Недостаточно надёжных данных для выбора варианта B.",
            };
            ab.Summary = reason + AbRollbackSummary(rb, FindFix(ab.FixId).RequiresReboot);
            if (ab.Phase == AbPhase.AwaitRebootB) TryCancelResume(s);
        }
        ab.Phase = AbPhase.Decided;
        Store.Save(s);
        return (ab, result, rb);
    }

    private RollbackReport RollbackAb(TuneSession s, AbTestRecord ab)
    {
        try { return new RollbackService(_backends, _journal).RollbackSession(AbSessionId(s, ab)); }
        catch (Exception ex)
        {
            var report = new RollbackReport();
            report.Errors.Add("Не удалось выполнить откат по журналу: " + ex.Message);
            return report;
        }
    }

    private static string AbRollbackSummary(RollbackReport rb, bool requiresReboot)
    {
        bool restored = rb.Restored.Count > 0 && rb.Errors.Count == 0 &&
            rb.SkippedChangedExternally.Count == 0 && rb.SkippedSupersededBy.Count == 0;
        return (restored
            ? " После отката возвращено исходное состояние."
            : $" Возврат к варианту A не подтверждён: {RollbackSummary(rb)}")
            + (rb.Restored.Count > 0 && requiresReboot ? " Перезагрузите компьютер, чтобы возврат вступил в силу." : "");
    }

    private string? ValidateAbB(TuneSession s, AbTestRecord ab)
    {
        if (ab.Phase == AbPhase.AwaitRebootB) return "Вариант B измерен до обязательной перезагрузки.";
        if (s.AppliedAt is null) return "Время применения варианта B неизвестно.";
        PostRebootReport check;
        try { check = new PostRebootCheck(_backends, _journal, _crashes).Run(AbSessionId(s, ab), s.AppliedAt.Value); }
        catch (Exception ex) { return $"Не удалось проверить вариант B по журналу: {ex.Message}"; }
        if (check.SuggestRollback) return "После применения варианта B были сбои системы.";
        if (check.Verified == 0 || !check.Healthy || check.ReadErrors.Count != 0)
            return "Не удалось подтвердить, что вариант B действует.";
        // Сравниваем только известные моменты с учётом смещений часовых поясов.
        // По длительности записи не восстанавливаем начало или конец прогона.
        if (ab.RunsB.Any(r => r.StartedAt != default && r.StartedAt < s.AppliedAt.Value))
            return "Хотя бы один прогон B отмечен раньше применения варианта. Эффект изменения не подтверждён.";
        return null;
    }

    public static string AbSessionId(TuneSession s, AbTestRecord ab) => $"{s.Id}-ab-{ab.FixId}";

    private IFix FindFix(string id) =>
        Catalog.FirstOrDefault(f => f.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Неизвестное исправление {id}");
}
