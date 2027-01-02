using System.ComponentModel;
using System.Security;
using Opti.Native;

namespace Opti.Workflow.Game;

public sealed class BackgroundFocusChoice
{
    internal BackgroundFocusChoice(BackgroundFocusProcess identity) => Identity = identity;
    internal BackgroundFocusProcess Identity { get; }
    public int ProcessId => Identity.ProcessId;
    public string Name => DisplayName(Identity.App);
    internal static string DisplayName(BackgroundFocusApp app) =>
        app == BackgroundFocusApp.Paint ? "Paint" : "Фотографии Windows";
}

public enum BackgroundFocusReviewOutcome { Unavailable, Empty, Ready, LeaseInUse }
public sealed record BackgroundFocusReview(BackgroundFocusReviewOutcome Outcome, IReadOnlyList<BackgroundFocusChoice> Choices);
public enum BackgroundFocusEnd { Requested, Elapsed, NotBackground, Shutdown, LowCpuPressure, OtherOptiWork }
public enum BackgroundFocusFollowUp { None, Stop, CheckThenRestore, CheckOnly }
public enum BackgroundFocusOutcome
{
    Idle, NotStarted, LeaseInUse, Active, ApplyUnconfirmed, Exited, OriginalObserved, ExternalPolicyLeftAlone,
    Restored, RestoreUnconfirmed,
}
public sealed record BackgroundFocusReceipt(BackgroundFocusOutcome Outcome, BackgroundFocusChoice? Choice = null,
    BackgroundFocusEnd? End = null, BackgroundFocusFollowUp FollowUp = BackgroundFocusFollowUp.None)
{
    public bool CanStop => FollowUp != BackgroundFocusFollowUp.None;
}

/// <summary>Одна временная заявка. Не хранится в настройках. Наблюдение не начинает новую заявку.</summary>
public sealed class BackgroundFocus
{
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private readonly Func<IReadOnlyList<BackgroundFocusProcess>?> _review;
    private readonly Func<BackgroundFocusProcess, IBackgroundFocusTarget?> _open;
    private readonly TimeProvider _clock;
    private readonly BackgroundActionGate _actions;
    private readonly object _gate = new();
    private BackgroundFocusChoice[] _choices = [];
    private long _reviewedAt;
    private bool _closed;
    private Lease? _lease;
    private BackgroundFocusReceipt _receipt = new(BackgroundFocusOutcome.Idle);

    private sealed class Lease(BackgroundFocusChoice choice, IBackgroundFocusTarget target, long since, IDisposable approval)
    {
        public BackgroundFocusChoice Choice { get; } = choice;
        public IBackgroundFocusTarget Target { get; } = target;
        public long Since { get; } = since;
        public IDisposable Approval { get; } = approval;
        public BackgroundFocusEnd? Ending { get; set; }
        public bool RestoreAttempted { get; set; }
    }

    public BackgroundFocus(Func<IReadOnlyList<BackgroundFocusProcess>?> review,
        Func<BackgroundFocusProcess, IBackgroundFocusTarget?> open, TimeProvider? clock = null, BackgroundActionGate? actions = null)
    {
        _review = review;
        _open = open;
        _clock = clock ?? TimeProvider.System;
        _actions = actions ?? new();
    }

    /// <summary>Получить свежие варианты без прав записи. Новый обзор делает старые варианты недействительными.</summary>
    public BackgroundFocusReview Review()
    {
        lock (_gate)
        {
            _choices = [];
            if (_closed) return new(BackgroundFocusReviewOutcome.Unavailable, []);
            if (_lease is not null || _actions.IsHeld) return new(BackgroundFocusReviewOutcome.LeaseInUse, []);
            try
            {
                if (_review() is not { } rows) return new(BackgroundFocusReviewOutcome.Unavailable, []);
                _choices = rows.GroupBy(p => p.ProcessId).Where(g => g.Count() == 1 && g.First().IsValid)
                    .Select(g => new BackgroundFocusChoice(g.Single())).ToArray();
                _reviewedAt = _clock.GetTimestamp();
                return new(_choices.Length == 0 ? BackgroundFocusReviewOutcome.Empty : BackgroundFocusReviewOutcome.Ready,
                    Array.AsReadOnly(_choices));
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                _choices = [];
                return new(BackgroundFocusReviewOutcome.Unavailable, []);
            }
        }
    }

    /// <summary>Снять варианты при уходе с карточки или отмене подтверждения. Не касается действующей заявки.</summary>
    public void ClearReview()
    {
        lock (_gate) _choices = [];
    }

    /// <summary>Только после явного подтверждения шага. Старый, чужой или уже использованный вариант не принимается.</summary>
    public BackgroundFocusReceipt Start(BackgroundFocusChoice approved) => Start(approved, null, out _);

    // Для режима «Игра» контекст перепроверяется после открытия точного экземпляра, перед самой записью.
    // The local caller must consume a game lifetime after any actual or uncertain setter
    // path, even if a later readback or disposal throws. Refused is the only proven no-write result.
    internal BackgroundFocusReceipt Start(BackgroundFocusChoice approved, Func<bool>? stillPlaying,
        out bool mutationMayHaveStarted)
    {
        mutationMayHaveStarted = false;
        lock (_gate)
        {
            if (_closed) return _receipt;
            if (_lease is { } inUse) return new(BackgroundFocusOutcome.LeaseInUse, inUse.Choice, inUse.Ending, _receipt.FollowUp);
            bool reviewed = _choices.Any(c => ReferenceEquals(c, approved));
            _choices = [];
            if (!reviewed || _clock.GetElapsedTime(_reviewedAt) >= ReviewLifetime)
                return Set(BackgroundFocusOutcome.NotStarted, null);

            var approval = _actions.TryAcquire();
            if (approval is null) return Set(BackgroundFocusOutcome.LeaseInUse, approved);
            IBackgroundFocusTarget? target = null;
            try
            {
                target = _open(approved.Identity);
                if (target is null ||
                    Read(target, approved.Identity) is not { Efficiency: BackgroundEfficiency.SystemManaged, IsBackground: true } ||
                    stillPlaying?.Invoke() == false)
                    return Set(BackgroundFocusOutcome.NotStarted, approved);

                var since = _clock.GetTimestamp();
                mutationMayHaveStarted = true;
                var result = Write(target.EnableFromSystemManaged);
                if (result == BackgroundFocusWrite.Refused) mutationMayHaveStarted = false;
                if (result != BackgroundFocusWrite.Accepted)
                    // Нет подтверждения записи: не присваиваем внешний EcoQoS и не делаем ответную запись.
                    return Set(result == BackgroundFocusWrite.Refused
                        ? BackgroundFocusOutcome.NotStarted : BackgroundFocusOutcome.ApplyUnconfirmed, approved);

                var lease = _lease = new(approved, target, since, approval);
                approval = null;
                target = null; // Тот же дескриптор остаётся у заявки даже при ошибке повторного чтения.
                return Observe(lease, Read(lease));
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                return _lease is { } active
                    ? Set(BackgroundFocusOutcome.ApplyUnconfirmed, active.Choice, followUp: BackgroundFocusFollowUp.Stop)
                    : Set(mutationMayHaveStarted ? BackgroundFocusOutcome.ApplyUnconfirmed : BackgroundFocusOutcome.NotStarted, approved);
            }
            finally { try { target?.Dispose(); } finally { approval?.Dispose(); } }
        }
    }

    // If an exception escaped after the narrow setter boundary, expose only
    // uncertainty. No probing, second write, re-opening or assumed restoration.
    // Preserve the actual held lease if it exists so ordinary stop/recovery
    // can still act through its existing checked handle.
    internal BackgroundFocusReceipt InterruptedStart(BackgroundFocusChoice approved)
    {
        lock (_gate)
        {
            if (_lease is not { } held)
                return Set(BackgroundFocusOutcome.ApplyUnconfirmed, approved);
            if (!ReferenceEquals(held.Choice, approved))
                // Impossible on the normal single-lease route; if it occurs, do not
                // attach another held lease to this approval or admit another start.
                return Set(BackgroundFocusOutcome.ApplyUnconfirmed, approved);
            if (held.Ending is not { } ending)
                return Set(BackgroundFocusOutcome.ApplyUnconfirmed, held.Choice, followUp: BackgroundFocusFollowUp.Stop);

            // An ending call may itself have reached the native restore before
            // throwing. Unknown is not authority to perform a second restore.
            held.RestoreAttempted = true;
            return Set(BackgroundFocusOutcome.RestoreUnconfirmed, held.Choice, ending, BackgroundFocusFollowUp.CheckOnly);
        }
    }

    /// <summary>Проверить срок и состояние одной заявки. Никогда не начинает новую и не повторяет запись возврата.</summary>
    public BackgroundFocusReceipt Poll() => Poll(releaseForLowCpuPressure: false);

    // Only the existing automatic game lease may request this earlier end.
    // Reuse the same held target read; an unknown/external policy never authorizes a restore.
    internal BackgroundFocusReceipt Poll(bool releaseForLowCpuPressure)
    {
        lock (_gate)
        {
            if (_lease is not { } lease) return _receipt;
            var state = Read(lease);
            if (lease.Ending is not null) return ObserveEnding(lease, state);
            if (_clock.GetElapsedTime(lease.Since) >= Duration) return End(lease, BackgroundFocusEnd.Elapsed, state);
            if (releaseForLowCpuPressure && state is { Efficiency: BackgroundEfficiency.EcoQoS, IsBackground: true })
                return End(lease, BackgroundFocusEnd.LowCpuPressure, state);
            return Observe(lease, state);
        }
    }

    // The automatic game controller yields its existing lease to another Opti operation.
    // Never start or repeat a restore here. A prior uncertain ending remains read-only.
    internal BackgroundFocusReceipt YieldToOtherOptiWork()
    {
        lock (_gate)
        {
            if (_lease is not { } lease) return _receipt;
            var state = Read(lease);
            if (lease.Ending is not null) return ObserveEnding(lease, state);
            var reason = _clock.GetElapsedTime(lease.Since) >= Duration
                ? BackgroundFocusEnd.Elapsed : BackgroundFocusEnd.OtherOptiWork;
            return End(lease, reason, state);
        }
    }

    public BackgroundFocusReceipt Stop()
    {
        lock (_gate)
            return _lease is { } lease ? End(lease, BackgroundFocusEnd.Requested, Read(lease)) : _receipt;
    }

    /// <summary>Вызвать при штатном выходе. Подтверждение обязательно прочитать; сбой процесса Opti не перехватывается.</summary>
    public BackgroundFocusReceipt Shutdown()
    {
        lock (_gate)
        {
            _closed = true;
            _choices = [];
            if (_lease is not { } lease) return _receipt;
            var state = Read(lease);
            var result = lease.Ending is null
                ? End(lease, BackgroundFocusEnd.Shutdown, state)
                : ObserveEnding(lease, state); // Автоматической второй попытки при закрытии нет.
            return _lease is null ? result : Finish(lease, BackgroundFocusOutcome.RestoreUnconfirmed);
        }
    }

    private BackgroundFocusReceipt Observe(Lease lease, BackgroundFocusRead state) => state switch
    {
        { Efficiency: BackgroundEfficiency.Exited } => Finish(lease, BackgroundFocusOutcome.Exited),
        { Efficiency: BackgroundEfficiency.SystemManaged } => Finish(lease, BackgroundFocusOutcome.OriginalObserved),
        { Efficiency: BackgroundEfficiency.Other } => Finish(lease, BackgroundFocusOutcome.ExternalPolicyLeftAlone),
        { Efficiency: BackgroundEfficiency.EcoQoS, IsBackground: true } =>
            Set(BackgroundFocusOutcome.Active, lease.Choice, followUp: BackgroundFocusFollowUp.Stop),
        { Efficiency: BackgroundEfficiency.EcoQoS } => End(lease, BackgroundFocusEnd.NotBackground, state),
        _ => Set(BackgroundFocusOutcome.ApplyUnconfirmed, lease.Choice, followUp: BackgroundFocusFollowUp.Stop),
    };

    private BackgroundFocusReceipt End(Lease lease, BackgroundFocusEnd reason, BackgroundFocusRead state)
    {
        lease.Ending ??= reason;
        if (state.Efficiency != BackgroundEfficiency.EcoQoS || lease.RestoreAttempted)
            return ObserveEnding(lease, state);

        // Mark uncertainty before entering the native setter: an unexpected exception
        // must never let a caller's catch/cleanup path dispatch a second restore.
        lease.RestoreAttempted = true;
        var write = Write(lease.Target.RestoreSystemManaged);
        // Refused — новая проверка остановила вызов до записи. Можно только явно перепроверить позднее.
        lease.RestoreAttempted = write != BackgroundFocusWrite.Refused;
        var readback = Read(lease);
        return write == BackgroundFocusWrite.Accepted && readback.Efficiency == BackgroundEfficiency.SystemManaged
            ? Finish(lease, BackgroundFocusOutcome.Restored) : ObserveEnding(lease, readback);
    }

    private BackgroundFocusReceipt ObserveEnding(Lease lease, BackgroundFocusRead state) => state.Efficiency switch
    {
        BackgroundEfficiency.Exited => Finish(lease, BackgroundFocusOutcome.Exited),
        BackgroundEfficiency.SystemManaged => Finish(lease, BackgroundFocusOutcome.OriginalObserved),
        BackgroundEfficiency.Other => Finish(lease, BackgroundFocusOutcome.ExternalPolicyLeftAlone),
        _ => Set(BackgroundFocusOutcome.RestoreUnconfirmed, lease.Choice, lease.Ending, lease.RestoreAttempted
            ? BackgroundFocusFollowUp.CheckOnly : BackgroundFocusFollowUp.CheckThenRestore),
    };

    private BackgroundFocusReceipt Finish(Lease lease, BackgroundFocusOutcome outcome)
    {
        _lease = null;
        try { lease.Target.Dispose(); } finally { lease.Approval.Dispose(); }
        return Set(outcome, lease.Choice, lease.Ending);
    }

    private BackgroundFocusReceipt Set(BackgroundFocusOutcome outcome, BackgroundFocusChoice? choice,
        BackgroundFocusEnd? reason = null, BackgroundFocusFollowUp followUp = BackgroundFocusFollowUp.None) =>
        _receipt = new(outcome, choice, reason, followUp);

    private static BackgroundFocusRead Read(Lease lease) => Read(lease.Target, lease.Choice.Identity);

    private static BackgroundFocusRead Read(IBackgroundFocusTarget target, BackgroundFocusProcess identity)
    {
        try
        {
            if (target.Identity != identity) return default;
            var state = target.Read();
            return target.Identity == identity ? state : default;
        }
        catch (Exception ex) when (Unavailable(ex)) { return default; }
    }

    private static BackgroundFocusWrite Write(Func<BackgroundFocusWrite> change)
    {
        try { return change(); }
        catch (Exception ex) when (Unavailable(ex)) { return BackgroundFocusWrite.Unconfirmed; }
    }

    private static bool Unavailable(Exception ex) =>
        ex is InvalidOperationException or UnauthorizedAccessException or IOException or SecurityException or Win32Exception
            or NotSupportedException or EntryPointNotFoundException or DllNotFoundException;
}
