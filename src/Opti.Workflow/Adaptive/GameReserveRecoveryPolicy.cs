using Opti.Core.Stutter;

namespace Opti.Workflow.Adaptive;

public enum GameReserveRecoveryTrigger { ActiveForeground, FocusLost, Pause, Stop, GameExited, Deadline, Shutdown, StartupRecovery }
public enum GameReserveRecoveryDisposition
{
    NoLease, ContinueObservationOnly, OriginalObservedNoWrite, OriginalProcessEndedNoWrite, RestoreReviewRequired,
    JournalUnconfirmed, IdentityUnconfirmed, ExternalChangeDoNotOverwrite, AppliedStateUnconfirmed,
}

/// <summary>Shape of a future local journal receipt, not a writer. Actual before-write durability is not implemented here.</summary>
public sealed record GameReserveLeaseIntent(Guid Lease, Guid Session, Guid Boot, ReplayProcessIdentity Identity,
    GameReserveMechanism Mechanism, GameReserveSetting Original, GameReserveSetting Proposed,
    DateTimeOffset StartedAtUtc, DateTimeOffset DeadlineUtc, bool IntentDurable, bool AppliedReadbackConfirmed);

public sealed record GameReserveRecoveryObservation(Guid Boot, ReplayProcessIdentity? Identity, bool OriginalProcessExitConfirmed,
    bool SameOwnerConfirmed, GameReserveSetting? Current, DateTimeOffset NowUtc);

public sealed record GameReserveRecoveryReview(GameReserveRecoveryDisposition Disposition)
{
    public bool CanWrite => false;
    public bool CanRetireJournal => false; // persistence and retirement require separately verified implementation.
    public string Explanation => Disposition switch
    {
        GameReserveRecoveryDisposition.RestoreReviewRequired => "Исходный процесс и ранее подтверждённое изменённое значение совпадают. Требуется отдельная проверяемая процедура восстановления исходного состояния; эта оценка ничего не меняет.",
        GameReserveRecoveryDisposition.OriginalObservedNoWrite => "Исходное значение уже наблюдается. Повторная запись не нужна.",
        GameReserveRecoveryDisposition.OriginalProcessEndedNoWrite => "Завершение прежнего процесса подтверждено. Не переносите его настройки на новый процесс с тем же PID.",
        GameReserveRecoveryDisposition.ExternalChangeDoNotOverwrite => "Значение изменено извне. Не перезаписывать его; требуется ручная проверка.",
        GameReserveRecoveryDisposition.IdentityUnconfirmed => "Идентичность или владелец прежнего процесса не подтверждены. Не изменять новый процесс.",
        GameReserveRecoveryDisposition.JournalUnconfirmed => "Не подтверждён исходный журнал. Новые изменения не разрешены.",
        GameReserveRecoveryDisposition.AppliedStateUnconfirmed => "Результат прежней записи не подтверждён. Не угадывать восстановление.",
        _ => "Запись не выполняется.",
    };
}

/// <summary>Read-only recovery classification across focus loss/stop/exit/restart. No implicit setter, PID lookup or journal IO.</summary>
public static class GameReserveRecoveryPolicy
{
    public static GameReserveRecoveryReview Review(GameReserveLeaseIntent? lease, GameReserveRecoveryObservation? current,
        GameReserveRecoveryTrigger trigger)
    {
        if (lease is null) return new(GameReserveRecoveryDisposition.NoLease);
        if (!Enum.IsDefined(trigger) || lease.Lease == Guid.Empty || lease.Session == Guid.Empty || lease.Boot == Guid.Empty ||
            !lease.Identity.IsValid || lease.Original is null || lease.Proposed is null || !lease.IntentDurable ||
            lease.StartedAtUtc.Offset != TimeSpan.Zero || lease.DeadlineUtc.Offset != TimeSpan.Zero ||
            lease.DeadlineUtc <= lease.StartedAtUtc || lease.DeadlineUtc - lease.StartedAtUtc > TimeSpan.FromSeconds(60) ||
            lease.Original.ProposedFor(lease.Mechanism) != lease.Proposed)
            return new(GameReserveRecoveryDisposition.JournalUnconfirmed);
        if (current is null || current.Boot == Guid.Empty || current.NowUtc.Offset != TimeSpan.Zero ||
            current.NowUtc < lease.StartedAtUtc || !current.SameOwnerConfirmed)
            return new(GameReserveRecoveryDisposition.IdentityUnconfirmed);
        // Exit proof concerns the original lifetime, not a same-name or reused-PID process. Never transfer its state.
        if (current.OriginalProcessExitConfirmed && (current.Boot != lease.Boot || current.Identity != lease.Identity))
            return new(GameReserveRecoveryDisposition.OriginalProcessEndedNoWrite);
        if (current.OriginalProcessExitConfirmed || current.Boot != lease.Boot || current.Identity != lease.Identity)
            return new(GameReserveRecoveryDisposition.IdentityUnconfirmed);
        if (current.Current is not { } value || !value.IsKnownFor(lease.Mechanism))
            return new(GameReserveRecoveryDisposition.AppliedStateUnconfirmed);
        if (value == lease.Original) return new(GameReserveRecoveryDisposition.OriginalObservedNoWrite);
        if (value != lease.Proposed) return new(GameReserveRecoveryDisposition.ExternalChangeDoNotOverwrite);
        if (!lease.AppliedReadbackConfirmed) return new(GameReserveRecoveryDisposition.AppliedStateUnconfirmed);
        if (trigger == GameReserveRecoveryTrigger.ActiveForeground && current.NowUtc < lease.DeadlineUtc)
            return new(GameReserveRecoveryDisposition.ContinueObservationOnly);
        return new(GameReserveRecoveryDisposition.RestoreReviewRequired);
    }
}
