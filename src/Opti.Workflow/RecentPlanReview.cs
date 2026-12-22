using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Workflow.Sessions;

namespace Opti.Workflow;

public enum PlanReviewResult { Unavailable, Cancelled, Unconfirmed, Restored }

public sealed partial class TuneWorkflow
{
    /// <summary>Снимок одной показанной строки, а не разрешение на запись.</summary>
    public sealed class RecentPlan
    {
        internal ChangeRecord Row { get; }
        internal DateOnly Through { get; }
        internal TimeProvider Clock { get; }
        public DateTimeOffset When { get; }
        public string Name => Row.After.Value == PowerGuids.HighPerformance
            ? "Высокая производительность" : "Максимальная производительность";

        internal RecentPlan(ChangeRecord r, DateOnly through, TimeProvider clock)
        {
            // В журнале в памяти Id и признаки отката изменяемы. Не держим ссылку на его строку.
            Row = new ChangeRecord
            {
                Id = r.Id, Timestamp = r.Timestamp, SessionId = r.SessionId, FixId = r.FixId, Type = r.Type,
                Target = r.Target, Before = r.Before, Previous = r.Previous, After = r.After, ParentId = r.ParentId,
                RolledBack = r.RolledBack, RolledBackAt = r.RolledBackAt,
            };
            Through = through;
            Clock = clock;
            When = TimeZoneInfo.ConvertTime(r.Timestamp, clock.LocalTimeZone);
        }
    }

    /// <summary>Только уже прочитанные строки. Ни чтения настроек, ни загрузки сессий при показе.</summary>
    public static RecentPlan? FindRecentPlan(IReadOnlyCollection<ChangeRecord> rows, DateOnly through, TimeProvider clock)
    {
        var now = clock.GetLocalNow();
        var today = DateOnly.FromDateTime(now.Date);
        if (!RecentSoftwareInventory.ValidDay(through, today)) return null;
        var active = rows.Where(r => r.Type == ChangeType.PowerSetting && !r.RolledBack).Take(2).ToArray();
        if (active is not [var row] || row.Id <= 0 || row.Timestamp == default || row.Timestamp > now ||
            row.RolledBackAt is not null || row.ParentId is not null || string.IsNullOrWhiteSpace(row.SessionId) ||
            row.Target != Targets.ActiveScheme || row.FixId != FixIds.PowerSchemePerf ||
            row.Previous != StateValue.Str(PowerSchemes.Balanced) || row.Before != row.Previous ||
            row.After != StateValue.Str(PowerGuids.HighPerformance) && row.After != StateValue.Str(PowerGuids.UltimatePerformance))
            return null;

        var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.Timestamp, clock.LocalTimeZone).Date);
        if (!RecentSoftwareInventory.ValidDay(local, today) || local > through || local < through.AddDays(-6) ||
            rows.Count(r => r.Id == row.Id) != 1 || rows.Count(r => r.SessionId == row.SessionId) != 1 ||
            rows.Any(r => r.Type == ChangeType.PowerSetting && r.Id != row.Id &&
                (r.Id > row.Id || r.Timestamp >= row.Timestamp || r.RolledBackAt is null || r.RolledBackAt >= row.Timestamp)))
            return null;
        return new(row, through, clock);
    }

    private sealed record PlanProof(RecentPlan Plan, TuneSession Owner, DateTimeOffset StartedAt, string? RegistrationNotes);

    private SessionInfo Registration(ChangeRecord row) =>
        _journal.GetSessions().Single(x => x.SessionId == row.SessionId);

    private bool MatchesPlan(PlanProof proof, IReadOnlyDictionary<string, TuneSession?> owners,
        IReadOnlyCollection<ChangeRecord> rows)
    {
        var plan = proof.Plan;
        var row = plan.Row;
        if (FindRecentPlan(rows, plan.Through, plan.Clock) is not { } current || !SameActiveChange(row, current.Row) ||
            owners[row.SessionId] is not
            {
                Stage: SessionStage.Closed, AutoMode: false, AutoFixIds: null, Maximum: false, MaxSteps: null,
                SkipMeasure: false, ResumeSuppressedByRollback: false,
                RebootRequired: false, PostReboot: null, Outcome: not SessionOutcome.RolledBack,
                AppliedAt: { } applied, AbTests.Count: 0, FailedFixes.Count: 0,
                SelectedFixIds: [FixIds.PowerSchemePerf], AppliedFixIds: [FixIds.PowerSchemePerf],
                Profile: { Power.ActiveSchemeGuid: PowerSchemes.Balanced } profile,
            } owner || owner.Id != row.SessionId || !owner.CreatedAt.EqualsExact(proof.Owner.CreatedAt) ||
            !Enum.IsDefined(owner.Outcome) || !Enum.IsDefined(owner.Goal) ||
            owner.CreatedAt > proof.StartedAt || proof.StartedAt > row.Timestamp ||
            row.Timestamp > applied || applied > plan.Clock.GetUtcNow()) return false;

        // Смена схемы должна быть единственным исправлением. Не предлагаем откат создания схемы
        // или параметров внутри неё. Обе схемы уже присутствовали при анализе настольного ПК.
        if (Catalog.Single(f => f.Id == row.FixId) is not PowerSchemePerfFix fix || !fix.IsApplicable(profile) ||
            PowerSchemePerfFix.PickScheme(profile) != row.After.Value) return false;
        var registration = Registration(row);
        if (!registration.StartedAt.EqualsExact(proof.StartedAt) || registration.Goal != owner.Goal.ToString() ||
            registration.RestorePoint != owner.RestorePoint || registration.Notes != proof.RegistrationNotes ||
            registration.Notes is not null && !owner.Notes.Contains(registration.Notes)) return false;
        // Проверяем байты именно подтверждённой версии и отсутствие незавершённых сохранений.
        Store.AssertCanApply(proof.Owner);
        return true;
    }

    private PlanProof? CheckPlan(RecentPlan plan)
    {
        try
        {
            var owners = JournalOwners([plan.Row]);
            if (owners[plan.Row.SessionId] is not { } owner) return null;
            var registration = Registration(plan.Row);
            var proof = new PlanProof(plan, owner, registration.StartedAt, registration.Notes);
            if (!MatchesPlan(proof, owners, _journal.GetAll()) ||
                _backends.Get(ChangeType.PowerSetting).Read(Targets.ActiveScheme) != plan.Row.After)
                return null;
            return proof;
        }
        catch { return null; }
    }

    /// <summary>
    /// Сначала проверка; запрос отдельного подтверждения возможен только для одного
    /// известного переключения. Прежняя схема не создаётся, её параметры не сбрасываются.
    /// </summary>
    public async Task<PlanReviewResult> ReviewRecentPlanAsync(RecentPlan plan, Func<Task<bool>> confirm)
    {
        var proof = await Task.Run(() => CheckPlan(plan));
        if (proof is null) return PlanReviewResult.Unavailable;
        if (!await confirm()) return PlanReviewResult.Cancelled;

        var report = await Task.Run(() => RollbackJournal([plan.Row], proof));
        return !report.RequiresReview && report.SkippedSupersededBy.Count == 0 &&
            report.Restored is [var restored] && restored.Id == plan.Row.Id &&
            restored.Timestamp.EqualsExact(plan.Row.Timestamp) &&
            report.RestoredValues.TryGetValue(restored.Id, out var value) && value == plan.Row.Previous
            ? PlanReviewResult.Restored : PlanReviewResult.Unconfirmed;
    }
}
