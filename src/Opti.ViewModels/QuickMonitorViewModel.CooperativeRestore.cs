using CommunityToolkit.Mvvm.Input;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // One bounded, in-memory reminder for human-attested temporary changes.
    // No target identity, old value, evidence or authority survives retirement.
    [Flags]
    internal enum CooperativeRestoreKind { None = 0, SteamPause = 1, SteamLimit = 2, RustDeskCap = 4 }

    public sealed class CooperativeRestoreNotice
    {
        internal CooperativeRestoreKind Kinds { get; }
        internal CooperativeRestoreNotice(CooperativeRestoreKind kinds) => Kinds = kinds;
        public string Text
        {
            get
            {
                var steps = new List<string>(3);
                if (Kinds.HasFlag(CooperativeRestoreKind.SteamPause)) steps.Add("Steam: если та же загрузка на паузе, возобновите её, когда она нужна.");
                if (Kinds.HasFlag(CooperativeRestoreKind.SteamLimit)) steps.Add("Steam: при необходимости верните прежний лимит той же загрузки.");
                if (Kinds.HasFlag(CooperativeRestoreKind.RustDeskCap)) steps.Add("RustDesk: при необходимости верните прежний FPS той же сессии.");
                return "Проверьте ручные изменения; Opti ничего не возвращает автоматически. " + string.Join(" ", steps);
            }
        }
    }

    private CooperativeRestoreNotice? _cooperativeRestoreReminder;
    public CooperativeRestoreNotice? CooperativeRestoreReminder => _cooperativeRestoreReminder;
    private bool HasPendingSteamRestore => (_cooperativeRestoreReminder?.Kinds & (CooperativeRestoreKind.SteamPause | CooperativeRestoreKind.SteamLimit)) is { } kinds && kinds != CooperativeRestoreKind.None;
    private bool HasPendingRustDeskRestore => (_cooperativeRestoreReminder?.Kinds & CooperativeRestoreKind.RustDeskCap) is { } kinds && kinds != CooperativeRestoreKind.None;

    private bool RememberCooperativeRestore(CooperativeRestoreKind kind)
    {
        if (_shutdown || kind == CooperativeRestoreKind.None) return false;
        var old = _cooperativeRestoreReminder?.Kinds ?? CooperativeRestoreKind.None;
        var next = old | kind;
        if (next == old) return false;
        // Replace rather than mutate the token, so a displayed old notice can
        // never acknowledge a new manual action hidden by notification churn.
        _cooperativeRestoreReminder = new(next);
        return true;
    }

    private void NotifyCooperativeRestore()
    {
        OnPropertyChanged(nameof(CooperativeRestoreReminder));
        AcknowledgeCooperativeRestoreCommand.NotifyCanExecuteChanged();
    }

    private bool CanAcknowledgeCooperativeRestore(CooperativeRestoreNotice? shown) =>
        !_shutdown && shown is not null && ReferenceEquals(_cooperativeRestoreReminder, shown);

    [RelayCommand(CanExecute = nameof(CanAcknowledgeCooperativeRestore))]
    private void AcknowledgeCooperativeRestore(CooperativeRestoreNotice? shown)
    {
        if (!CanAcknowledgeCooperativeRestore(shown)) return;
        // Acknowledgment means the user reviewed the manual choice, not proof
        // that any app has actually returned to its original state.
        _cooperativeRestoreReminder = null;
        NotifyCooperativeRestore();
    }
}
