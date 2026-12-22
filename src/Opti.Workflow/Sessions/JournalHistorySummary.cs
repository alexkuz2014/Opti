using Opti.Core.Fixes;

namespace Opti.Workflow.Sessions;

/// <summary>Сводка сохранённой сессии по переданному снимку журнала, без чтения настроек.</summary>
public sealed record JournalHistorySummary(string Status, IReadOnlyList<ChangeRecord> Entries)
{
    public static JournalHistorySummary From(TuneSession session, IEnumerable<ChangeRecord> journal)
    {
        var entries = journal.Where(entry => TuneWorkflow.OwnsChange(session, entry)).ToArray();
        var pending = entries.Count(entry => !entry.RolledBack);
        var status = session.Outcome switch
        {
            _ when entries.Length > 0 && pending == 0 => "записи сняты с учёта",
            SessionOutcome.RolledBack when pending > 0 => "откат не завершён",
            SessionOutcome.RolledBack => "откат не подтверждён",
            _ when session.ResumeSuppressedByRollback && pending > 0 => "откат запрошен; записи ещё в журнале",
            _ when session.ResumeSuppressedByRollback => "откат запрошен; результат не подтверждён",
            SessionOutcome.Improved => "стало лучше",
            SessionOutcome.Worse => "стало хуже",
            SessionOutcome.NoEffect => "без эффекта",
            _ => "без вердикта",
        };
        return new(status, Array.AsReadOnly(entries));
    }
}
