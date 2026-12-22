using System.ComponentModel;
using System.Security;
using Opti.Native;

namespace Opti.Workflow.Game;

public sealed class WorkingSetTrimChoice
{
    internal WorkingSetTrimChoice(BackgroundFocusProcess identity) => Identity = identity;
    internal BackgroundFocusProcess Identity { get; }
    public int ProcessId => Identity.ProcessId;
    public string Name => Identity.App == BackgroundFocusApp.Paint ? "Paint" : "Фотографии Windows";
}

public sealed class WorkingSetTrimPreview
{
    internal WorkingSetTrimPreview(WorkingSetTrimChoice choice, long bytes, DateTimeOffset observedAt) =>
        (Choice, WorkingSetBytes, ObservedAt) = (choice, bytes, observedAt);
    public WorkingSetTrimChoice Choice { get; }
    public long WorkingSetBytes { get; }
    public DateTimeOffset ObservedAt { get; }
}

public enum WorkingSetReviewOutcome { Unavailable, Empty, Ready, Busy }
public sealed record WorkingSetTrimReview(WorkingSetReviewOutcome Outcome, IReadOnlyList<WorkingSetTrimChoice> Choices);

public enum WorkingSetTrimOutcome
{
    NotStarted, Declined, Busy, RequestUnconfirmed, ReadBackUnavailable, DecreaseObserved, NoDecreaseObserved,
}

public sealed record WorkingSetTrimReceipt(WorkingSetTrimOutcome Outcome, WorkingSetTrimChoice? Choice = null,
    long? BeforeBytes = null, long? AfterBytes = null);

/// <summary>Разовый явный запрос для одного экземпляра. Без фона, настроек, возврата или повтора.</summary>
public sealed class WorkingSetTrim
{
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private readonly Func<IReadOnlyList<BackgroundFocusProcess>?> _review;
    private readonly Func<BackgroundFocusProcess, bool, IWorkingSetTrimTarget?> _open;
    private readonly BackgroundActionGate _actions;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private WorkingSetTrimChoice[] _choices = [];
    private WorkingSetTrimPreview? _preview;
    private long _reviewedAt;
    private bool _closed;

    public WorkingSetTrim(Func<IReadOnlyList<BackgroundFocusProcess>?> review,
        Func<BackgroundFocusProcess, bool, IWorkingSetTrimTarget?> open, BackgroundActionGate actions,
        TimeProvider? clock = null) =>
        (_review, _open, _actions, _clock) = (review, open, actions, clock ?? TimeProvider.System);

    public WorkingSetTrimReview Review()
    {
        lock (_gate)
        {
            Forget();
            if (_closed) return new(WorkingSetReviewOutcome.Unavailable, []);
            if (_actions.IsHeld) return new(WorkingSetReviewOutcome.Busy, []);
            try
            {
                if (_review() is not { } rows) return new(WorkingSetReviewOutcome.Unavailable, []);
                _choices = rows.GroupBy(row => row.ProcessId).Where(g => g.Count() == 1 && g.First().IsValid)
                    .Select(g => new WorkingSetTrimChoice(g.Single())).ToArray();
                _reviewedAt = _clock.GetTimestamp();
                return new(_choices.Length == 0 ? WorkingSetReviewOutcome.Empty : WorkingSetReviewOutcome.Ready,
                    Array.AsReadOnly(_choices));
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                Forget();
                return new(WorkingSetReviewOutcome.Unavailable, []);
            }
        }
    }

    /// <summary>Перед диалогом только читаем рабочий набор выбранного экземпляра.</summary>
    public WorkingSetTrimPreview? Prepare(WorkingSetTrimChoice choice)
    {
        lock (_gate)
        {
            _preview = null;
            if (_closed || _actions.IsHeld || !Fresh() || !_choices.Any(c => ReferenceEquals(c, choice))) return null;
            try
            {
                using var target = _open(choice.Identity, false);
                return Read(target, choice.Identity) is > 0 and var bytes
                    ? _preview = new(choice, bytes, _clock.GetUtcNow()) : null;
            }
            catch (Exception ex) when (Unavailable(ex)) { return null; }
        }
    }

    /// <summary>Хост передаёт согласие именно на этот предпросмотр. Отказ не запускает ничего.</summary>
    public WorkingSetTrimReceipt Execute(WorkingSetTrimPreview preview, bool confirmed)
    {
        lock (_gate)
        {
            if (_closed || !ReferenceEquals(_preview, preview) || !Fresh()) return new(WorkingSetTrimOutcome.NotStarted);
            var choice = preview.Choice;
            if (!confirmed) { Forget(); return new(WorkingSetTrimOutcome.Declined, choice); }
            Forget(); // Согласие расходуется даже если повторная проверка не дала права на запрос.
            using var approval = _actions.TryAcquire();
            if (approval is null) return new(WorkingSetTrimOutcome.Busy, choice);

            try
            {
                using var target = _open(choice.Identity, true);
                if (target is null || Read(target, choice.Identity) is not (> 0 and var before))
                    return new(WorkingSetTrimOutcome.NotStarted, choice);

                WorkingSetRequestOutcome result;
                try { result = target.RequestTrim(); }
                catch (Exception ex) when (Unavailable(ex)) { result = WorkingSetRequestOutcome.Unconfirmed; }
                if (result == WorkingSetRequestOutcome.Refused) return new(WorkingSetTrimOutcome.NotStarted, choice);
                if (result != WorkingSetRequestOutcome.Accepted)
                    return new(WorkingSetTrimOutcome.RequestUnconfirmed, choice, before);
                if (Read(target, choice.Identity) is not (>= 0 and var after))
                    return new(WorkingSetTrimOutcome.ReadBackUnavailable, choice, before);
                return new(after < before ? WorkingSetTrimOutcome.DecreaseObserved : WorkingSetTrimOutcome.NoDecreaseObserved,
                    choice, before, after);
            }
            catch (Exception ex) when (Unavailable(ex)) { return new(WorkingSetTrimOutcome.NotStarted, choice); }
        }
    }

    public void ClearReview() { lock (_gate) Forget(); }

    public void Shutdown() { lock (_gate) { _closed = true; Forget(); } }

    private void Forget() { _choices = []; _preview = null; }

    private bool Fresh() => _clock.GetElapsedTime(_reviewedAt) is var age && age >= TimeSpan.Zero && age < ReviewLifetime;

    private static long? Read(IWorkingSetTrimTarget? target, BackgroundFocusProcess identity)
    {
        try
        {
            if (target is null || target.Identity != identity) return null;
            var bytes = target.ReadWorkingSetBytes();
            return target.Identity == identity ? bytes : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static bool Unavailable(Exception ex) =>
        ex is InvalidOperationException or UnauthorizedAccessException or IOException or SecurityException or Win32Exception
            or NotSupportedException or EntryPointNotFoundException or DllNotFoundException;
}
