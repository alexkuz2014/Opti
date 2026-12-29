using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Workflow.Sessions;

namespace Opti.Workflow;

public enum CompareRollbackStatus { Unavailable, Cancelled, NoActiveRows, ScopeChanged, PausedScopeChanged, Completed }
public sealed record CompareRollbackPreview(int Count, int AbCount);
public sealed record CompareRollbackResult(CompareRollbackStatus Status, RollbackReport? Report = null);

public sealed partial class TuneWorkflow
{
    // Rows and the saved session supplying the store's exact-version proof never leave this review.
    private sealed record CompareApproval(TuneSession Saved, ChangeRecord[] Active);
    private sealed record CompareScope(CompareApproval Approval, Dictionary<long, ChangeRecord> Journal);
    private sealed record CompareAbState(string FixId, AbPhase Phase, bool KeptB, Opti.Measure.Stats.Verdict? Verdict);

    public async Task<CompareRollbackResult> ReviewCompareRollbackAsync(TuneSession session, string? fixId,
        Func<CompareRollbackPreview, Task<bool>> confirm, Func<bool> isCurrent)
    {
        if (!isCurrent()) return new(CompareRollbackStatus.Cancelled);

        CompareApproval scope;
        try { scope = await Task.Run(() => ReadCompareScope(session, fixId).Approval); }
        catch { return new(CompareRollbackStatus.Unavailable); }

        if (!isCurrent()) return new(CompareRollbackStatus.Cancelled);
        if (scope.Active.Length == 0) return new(CompareRollbackStatus.NoActiveRows);
        var preview = new CompareRollbackPreview(scope.Active.Length, scope.Active.Count(r => r.SessionId != scope.Saved.Id));
        if (!await confirm(preview) || !isCurrent()) return new(CompareRollbackStatus.Cancelled);
        return await Task.Run(() => ExecuteCompareRollback(session, fixId, scope, isCurrent));
    }

    private CompareScope ReadCompareScope(TuneSession session, string? fixId)
    {
        if (fixId is not null && string.IsNullOrWhiteSpace(fixId)) throw new InvalidDataException("Пустой выбор.");
        var owners = Store.CompleteForRollback();
        var saved = owners.Single(s => s.Id == session.Id);
        if (!SameCompareOwner(saved, session)) throw new InvalidDataException("Владелец изменился.");
        Store.AssertCanApply(saved);
        Store.AssertCanApply(session);

        // A journal implementation may return live mutable objects. Copy values immediately,
        // including the mutable id/retirement flags; StateValue is itself an immutable record.
        var journal = _journal.GetAll().Select(r => CopyCompareRow(r)).ToDictionary(r => r.Id);
        var selected = journal.Values.Where(r => !r.RolledBack && OwnsChange(saved, r) &&
            (fixId is null || string.Equals(r.FixId, fixId, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(r => r.Id).ToArray();
        if (selected.Any(r => !Enum.IsDefined(r.Type) || r.Timestamp == default || !SameActiveChange(r, r) ||
            !CompareChildIsDecided(saved, r) || owners.Count(s => OwnsChange(s, r)) != 1))
            throw new InvalidDataException("Владение выбранными записями не подтверждено.");
        return new(new(saved, selected), journal);
    }

    private CompareRollbackResult ExecuteCompareRollback(TuneSession session, string? fixId, CompareApproval approved,
        Func<bool> isCurrent)
    {
        try
        {
            if (!isCurrent()) return new(CompareRollbackStatus.Cancelled);
            var checkedScope = ReadCompareScope(session, fixId);
            var current = checkedScope.Approval;
            // The object read for the dialog keeps its own digest even if the live object
            // was subsequently saved in the same process or another one.
            Store.AssertCanApply(approved.Saved);
            if (!SameCompareOwner(approved.Saved, current.Saved))
                return new(CompareRollbackStatus.ScopeChanged);

            if (current.Active.Length == 0 && approved.Active.All(r => RetiredUnchanged(r, checkedScope.Journal)))
                return new(CompareRollbackStatus.NoActiveRows);
            if (!SameSelection(approved, current))
                return new(CompareRollbackStatus.ScopeChanged);
            if (!isCurrent()) return new(CompareRollbackStatus.Cancelled);
        }
        catch { return new(CompareRollbackStatus.ScopeChanged); }

        // No persistence or backend operation precedes the final owner and exact-set check.
        bool paused = false;
        try
        {
            if (!SameCompareOwner(approved.Saved, session)) return new(CompareRollbackStatus.ScopeChanged);
            if (!isCurrent()) return new(CompareRollbackStatus.Cancelled);
            if (ShouldPauseForRollback(approved.Saved))
            {
                paused = PauseForRollbackIfNeeded(session);
                if (!paused) return new(CompareRollbackStatus.ScopeChanged);
                var stopped = ReadCompareScope(session, fixId).Approval;
                if (!SameCompareOwner(approved.Saved, stopped.Saved, requireStopped: true) || !SameSelection(approved, stopped))
                    return new(CompareRollbackStatus.PausedScopeChanged);
            }
            else Store.AssertCanApply(approved.Saved);
            Store.AssertCanApply(session);
            if (!isCurrent())
                return new(paused ? CompareRollbackStatus.PausedScopeChanged : CompareRollbackStatus.Cancelled);
        }
        catch { return new(paused ? CompareRollbackStatus.PausedScopeChanged : CompareRollbackStatus.ScopeChanged); }

        RollbackReport report;
        try { report = new RollbackService(_backends, _journal).RollbackRecords(approved.Active); }
        catch (Exception ex) { report = new RollbackReport { Errors = { "Не удалось подтвердить откат по журналу: " + ex.Message } }; }
        return new(CompareRollbackStatus.Completed, SaveSelectedRollbackResult(session, fixId, report));
    }

    private static bool CompareChildIsDecided(TuneSession owner, ChangeRecord row)
    {
        if (row.SessionId == owner.Id) return true;
        var children = owner.AbTests.Where(a => a.FixId == row.FixId && AbSessionId(owner, a) == row.SessionId).ToArray();
        // Compare only pauses the main auto-cycle. An unfinished A/B may resume independently,
        // including a newer attempt sharing the id of a previously decided attempt.
        return children.Length != 0 && children.All(a => a.Phase == AbPhase.Decided);
    }

    private static bool SameSelection(CompareApproval expected, CompareApproval actual) =>
        expected.Active.Length == actual.Active.Length && expected.Active.Zip(actual.Active, SameActiveChange).All(equal => equal);

    private static bool SameCompareOwner(TuneSession a, TuneSession b, bool requireStopped = false)
    {
        static CompareAbState[]? Children(TuneSession s)
        {
            var list = s.AbTests;
            if (list is null || list.Any(x => x is null || string.IsNullOrWhiteSpace(x.FixId) ||
                    !Enum.IsDefined(x.Phase) || x.Verdict is { } verdict && !Enum.IsDefined(verdict)) ||
                list.Where(x => x.Phase != AbPhase.Decided).GroupBy(x => x.FixId, StringComparer.Ordinal).Any(g => g.Count() > 1))
                return null;
            return list.Select(x => new CompareAbState(x.FixId, x.Phase, x.KeptB, x.Verdict)).ToArray();
        }

        return a.Id == b.Id && a.CreatedAt.EqualsExact(b.CreatedAt) &&
            a.Notes is not null && b.Notes is not null &&
            a.Notes.All(n => n is not null) && b.Notes.All(n => n is not null) &&
            Enum.IsDefined(a.Stage) && a.Stage == b.Stage && Enum.IsDefined(a.Outcome) && a.Outcome == b.Outcome &&
            (requireStopped ? !b.AutoMode : a.AutoMode == b.AutoMode) &&
            a.MonitoringReviewOnly == b.MonitoringReviewOnly && a.BrainReviewOnly == b.BrainReviewOnly && a.AutomaticApplyPending == b.AutomaticApplyPending &&
            a.ResumeSuppressedByRollback == b.ResumeSuppressedByRollback && a.Maximum == b.Maximum &&
            a.SkipMeasure == b.SkipMeasure && a.Goal == b.Goal && a.MeasureMode == b.MeasureMode &&
            a.RebootRequired == b.RebootRequired && a.AppliedAt == b.AppliedAt &&
            Children(a) is { } left && Children(b) is { } right && left.SequenceEqual(right);
    }

    private static bool RetiredUnchanged(ChangeRecord row, IReadOnlyDictionary<long, ChangeRecord> journal) =>
        journal.TryGetValue(row.Id, out var saved) && saved.RolledBack && saved.RolledBackAt is not null &&
        SameActiveChange(row, CopyCompareRow(saved, active: true));

    private static ChangeRecord CopyCompareRow(ChangeRecord r, bool active = false) => new()
    {
        Id = r.Id, SessionId = r.SessionId, FixId = r.FixId, Type = r.Type, Target = r.Target,
        Timestamp = r.Timestamp, ParentId = r.ParentId, Before = r.Before, Previous = r.Previous, After = r.After,
        RolledBack = !active && r.RolledBack, RolledBackAt = active ? null : r.RolledBackAt,
    };
}
