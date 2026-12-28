using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;

namespace Opti.Fixes.Services;

public enum FixOutcome
{
    Applied, NothingToChange, Failed, Skipped,
    /// <summary>Вызов записи завершился, но повторное чтение подтвердило не все изменения.</summary>
    Unverified,
}

public sealed record FixApplyResult(string FixId, FixOutcome Outcome, IReadOnlyList<ChangeRecord> Changes, string? Error = null)
{
    /// <summary>Изменения, которые не подтвердились повторным чтением из системы.</summary>
    public IReadOnlyList<ChangeRecord> Unverified { get; init; } = Array.Empty<ChangeRecord>();
    /// <summary>При ошибке после записи — результат попытки отката. В Changes остаются только неснятые записи.</summary>
    public RollbackReport? Compensation { get; init; }
    /// <summary>Observed BCD failure/readback phase, never an inferred cause from localized output.</summary>
    public BcdFailureEvidence? BcdFailure { get; init; }
    public bool CompensationIncomplete => Outcome == FixOutcome.Failed && (Changes.Count > 0
        || Compensation is { Errors.Count: > 0 } or { SkippedChangedExternally.Count: > 0 });
}

public sealed class ApplyReport
{
    public required string SessionId { get; init; }
    public string? RestorePoint { get; set; }
    public string? RestorePointWarning { get; set; }
    public List<FixApplyResult> Results { get; } = new();
    public bool RebootRequired { get; set; }
    /// <summary>Чтение подтвердило значение, но сохранение этого доказательства неизвестно.</summary>
    public int UnrecordedReadbackCount { get; internal set; }
    public string? ReadbackEvidenceWarning => UnrecordedReadbackCount == 0 ? null
        : $"Журнал не подтвердил сохранение отметок повторного чтения: {UnrecordedReadbackCount}. "
        + "Их статус в журнале неизвестен. Не применяйте настройки повторно ради отметки.";
}

/// <summary>
/// При ошибке пытается снять уже записанные слои этого исправления. Конфликты и отказы отката
/// остаются в отчёте и журнале. Неподтверждённая запись сама по себе не доказывает отказ.
/// </summary>
public sealed class ApplyService
{
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;
    private readonly IRestorePointService? _restore;

    public ApplyService(IBackendRegistry backends, IChangeJournal journal, IRestorePointService? restore)
    {
        _backends = backends;
        _journal = journal;
        _restore = restore;
    }

    public ApplyReport Apply(SystemProfile profile, IEnumerable<IFix> fixes, UserGoal goal,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? options = null, string? sessionId = null,
        bool recordReadbackEvidence = false)
    {
        var evidenceJournal = recordReadbackEvidence && _backends is not Opti.Fixes.Backends.DryRunBackendRegistry
            ? _journal as SqliteChangeJournal : null;
        var list = fixes.ToList();
        var report = new ApplyReport { SessionId = sessionId ?? DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6] };
        var session = new SessionInfo { SessionId = report.SessionId, Goal = goal.ToString() };

        if (list.Count > 0 && _restore is not null)
        {
            try
            {
                var name = _restore.TryCreate($"Opti {report.SessionId}", out var warning);
                if (!string.IsNullOrWhiteSpace(warning)) report.RestorePointWarning = warning;
                else if (string.IsNullOrWhiteSpace(name)) report.RestorePointWarning = "Создание точки восстановления не подтверждено.";
                else session.RestorePoint = report.RestorePoint = name;
            }
            catch (Exception ex)
            {
                report.RestorePointWarning = $"Создание точки восстановления не подтверждено: {ex.Message}";
            }
            session.Notes = report.RestorePointWarning;
        }
        _journal.SaveSession(session);

        // Только в пределах этого запуска. Снимок профиля должен остаться исходным.
        FixApplyResult? powerSwitch = null;
        foreach (var fix in list)
        {
            var opts = options?.GetValueOrDefault(fix.Id);
            var ctx = new ChangeContext(_backends, _journal, report.SessionId, fix.Id, profile, opts);
            var readbacks = evidenceJournal is null ? null : ctx.TrackVerifiedReadbacks();
            FixApplyResult result;
            try
            {
                if (fix is PowerAcTuningFix tuning && powerSwitch is not null)
                    tuning.Tune(ctx, powerSwitch);
                else fix.Apply(ctx);
                var changes = ctx.Records.ToArray();
                // Запись могла вступить в силу не сразу. Не повторяем её и не откатываем вслепую.
                result = ctx.Unverified.Count > 0
                    ? new FixApplyResult(fix.Id, FixOutcome.Unverified, changes,
                        $"Не подтверждено повторным чтением: {ctx.Unverified.Count} из {changes.Length}.")
                        { Unverified = ctx.Unverified.ToArray(), BcdFailure = ctx.BcdFailure }
                    : new FixApplyResult(fix.Id, changes.Length > 0 ? FixOutcome.Applied : FixOutcome.NothingToChange, changes);
            }
            catch (Exception ex)
            {
                result = Compensate(ctx, ex);
            }
            // Отметка чтения не часть первоначальной записи настройки и не повод для компенсации.
            if (evidenceJournal is not null && readbacks is not null && result.Outcome is (FixOutcome.Applied or FixOutcome.Unverified))
                foreach (var readback in readbacks)
                    if (!TryRecordReadback(evidenceJournal, readback)) report.UnrecordedReadbackCount++;
            if (fix is PowerSchemePerfFix) powerSwitch = result;
            report.Results.Add(result);
            if (result.Changes.Count > 0 && fix.RequiresReboot) report.RebootRequired = true;
        }

        var notes = new List<string>();
        if (report.RebootRequired) notes.Add("pending-reboot");
        if (report.RestorePointWarning is not null) notes.Add(report.RestorePointWarning);
        if (report.ReadbackEvidenceWarning is { } evidenceWarning) notes.Add(evidenceWarning);
        notes.AddRange(report.Results.Where(r => r.Outcome == FixOutcome.Unverified || r.CompensationIncomplete)
            .Select(r => $"{r.FixId}: {r.Error}"));
        session.Notes = notes.Count == 0 ? null : string.Join(Environment.NewLine, notes);
        try { _journal.SaveSession(session); }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or InvalidDataException or System.Data.Common.DbException)
            && report.Results.Any(r => r.CompensationIncomplete || r.Changes.Any(c => !c.RolledBack)))
        {
            // Сбой записи итогов не отменяет изменения. Не обращаемся к журналу повторно.
            string rollback = report.Results.Any(r => r.CompensationIncomplete) ? "Откат после ошибки не подтверждён. " : "";
            throw new InvalidOperationException("Не удалось подтвердить итоговую запись в журнале. Настройки могли измениться. "
                + rollback + "Не повторяйте применение до проверки записей в «Истории».", ex);
        }
        return report;
    }

    private static bool TryRecordReadback(SqliteChangeJournal journal, VerifiedPostWriteReadback readback)
    {
        try { return journal.TryMarkVerifiedReadback(readback); }
        catch { return false; } // Не повторяем сохранение или запись настройки и не выдаём отказ за успех.
    }

    private FixApplyResult Compensate(ChangeContext ctx, Exception failure)
    {
        var bcdFailure = ctx.BcdFailure ?? (failure as ChangeAbortedException)?.BcdFailure ??
            (ctx.FixId is FixIds.BcdTimersReset or FixIds.BcdBootLimitsReset ? new(BcdFailurePhase.Unknown, BcdFailureReason.Unknown) : null);
        if (ctx.Records.Count == 0) return new FixApplyResult(ctx.FixId, FixOutcome.Failed, [], failure.Message) { BcdFailure = bcdFailure };

        var partial = new RollbackReport();
        var remaining = ctx.Records.ToArray();
        try
        {
            partial = new RollbackService(_backends, _journal).RollbackRecords(ctx.Records);
            if (partial.Errors.Count == 0)
                remaining = partial.SkippedChangedExternally.ToArray();
            else
            {
                // SQLite возвращает новые объекты: флаги RolledBack у ctx.Records могли устареть.
                var ids = ctx.Records.Select(r => r.Id).ToHashSet();
                remaining = _journal.GetAll().Where(r => !r.RolledBack && ids.Contains(r.Id)).ToArray();
            }
        }
        catch (Exception ex)
        {
            // Если сам журнал недоступен, не обещаем, что изменения сняты.
            partial.Errors.Add($"Не удалось проверить журнал: {ex.Message}");
        }

        var message = failure.Message;
        if (partial.SkippedChangedExternally.Count > 0)
            message += " | Откат пропущен: значение отличается от записанного Opti: " +
                       string.Join("; ", partial.SkippedChangedExternally.Select(r => $"{r.Type} {r.Target}"));
        if (partial.Errors.Count > 0) message += " | Ошибки отката: " + string.Join("; ", partial.Errors);
        return new FixApplyResult(ctx.FixId, FixOutcome.Failed, remaining, message)
        {
            Compensation = partial,
            BcdFailure = bcdFailure,
            Unverified = ctx.Unverified.Where(r => remaining.Any(left => left.Id == r.Id)).ToArray(),
        };
    }
}
