using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private CancellationTokenSource? _adaptiveRead;
    private TuneSession? _adaptiveOwner;
    private AdaptiveRecheckReceipt? _adaptiveRecheck;
    public bool IsAdaptiveRechecking => _adaptiveRead is not null && _adaptiveOwner is { } s && OwnsReviewReceipt(s);

    /// <summary>Capture only the actual explicit approved selection of fresh known reviewed defaults.
    /// The caller still uses the existing immutable approval and Workflow.Apply; this is not authority.</summary>
    internal AdaptiveSettingApproval? CaptureAdaptiveApproval(TuneSession session, IReadOnlyList<IFix> approved)
    {
        if (!OwnsReviewReceipt(session) || _reviewedApply is not null || _receiptScopeChanged || _adaptiveRead is not null)
            return null;
        return main.Services.Workflow.PrepareAdaptiveSettingRecheck(session, approved, ReviewedDefaultFixIdsFor(session),
            main.Services.MonitoringClock.GetUtcNow());
    }

    /// <summary>One read-only follow-up on the exact live owner and returned Apply receipt, no new tuning session.
    /// Do not change the original profile, owner, plan, measurements, journal or history.</summary>
    internal async Task CompleteAdaptiveRecheckAsync(TuneSession session, AdaptiveSettingApproval? approval, ApplyReport report)
    {
        if (approval is null || !OwnsReviewReceipt(session) || _reviewedApply is not { } captured ||
            _receiptScopeChanged || _adaptiveRead is not null || _adaptiveRecheck is not null) return;
        using var cts = new CancellationTokenSource();
        _adaptiveOwner = session;
        _adaptiveRead = cts;
        NotifyAdaptiveRecheck();
        bool SameOwner() => OwnsReviewReceipt(session) && ReferenceEquals(_adaptiveOwner, session) &&
            ReferenceEquals(_adaptiveRead, cts) && ReferenceEquals(_reviewedApply, captured) && !_receiptScopeChanged;
        try
        {
            if (!SameOwner()) return;
            var receipt = await main.Services.Workflow.RecheckAdaptiveSettingsAsync(approval, report,
                ct => main.Services.AnalyzeForMonitoringAsync(new Progress<string>(_ => { }), ct),
                main.Services.MonitoringClock, SameOwner, cts.Token);
            if (SameOwner()) _adaptiveRecheck = receipt;
        }
        catch (Exception)
        {
            // The apply receipt has already returned and was captured. A verification failure
            // must not be surfaced as an apply failure or invite another write.
            if (SameOwner())
                main.ShowMessage("Изменения уже обработаны. Повторная проверка не подтверждена. Не повторяйте применение; проверьте историю.", error: true);
        }
        finally
        {
            if (ReferenceEquals(_adaptiveRead, cts)) _adaptiveRead = null;
            NotifyAdaptiveRecheck();
        }
    }

    public AdaptiveRecheckReceipt? AdaptiveRecheckForCurrentOwner() => _adaptiveOwner is { } owner &&
        OwnsReviewReceipt(owner) && !_receiptScopeChanged && _reviewedRollback is null ? _adaptiveRecheck : null;

    public string? AdaptiveRecheckText => IsAdaptiveRechecking ? "Независимо проверяю записанные настройки…" :
        AdaptiveRecheckForCurrentOwner()?.SummaryText;

    public string? PersonalMemoryText => Opti.Workflow.Reports.AdaptiveFeedbackReport.Capture(AdaptiveRecheckForCurrentOwner())?.MemoryText;

    private void ResetAdaptiveRecheck()
    {
        var active = _adaptiveRead;
        _adaptiveRead = null;
        _adaptiveOwner = null;
        _adaptiveRecheck = null;
        try { active?.Cancel(); } catch (ObjectDisposedException) { }
        NotifyAdaptiveRecheck();
    }

    private void RefreshAdaptiveRecheckOwnership()
    {
        if (_adaptiveOwner is { } owner && !OwnsReviewReceipt(owner)) ResetAdaptiveRecheck();
    }

    private void NotifyAdaptiveRecheck()
    {
        OnPropertyChanged(nameof(IsAdaptiveRechecking));
        OnPropertyChanged(nameof(AdaptiveRecheckText));
        OnPropertyChanged(nameof(PersonalMemoryText));
        OnPropertyChanged(nameof(PostActionText));
        main.Strategy.RefreshAdaptiveRecheckStatus();
    }
}
