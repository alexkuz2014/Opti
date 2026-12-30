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
    private AdaptiveRecheckScope? _adaptiveScope;

    // Exact local context captured with the approved settings. Once a replacement is
    // observed, returning the old references does not resurrect its readback receipt.
    private sealed class AdaptiveRecheckScope(TuneSession owner, AdaptiveSettingApproval approval,
        MonitoringResult observation, IMonitoringService source, TimeProvider clock)
    {
        internal TuneSession Owner { get; } = owner;
        internal AdaptiveSettingApproval Approval { get; } = approval;
        internal TimeProvider Clock { get; } = clock;
        private int invalidated;
        internal bool Invalidated => Volatile.Read(ref invalidated) != 0;
        internal bool Check(TuneSession? currentOwner, MonitoringResult? currentObservation,
            IMonitoringService? currentSource, TimeProvider currentClock)
        {
            if (!ReferenceEquals(Owner,currentOwner) || !ReferenceEquals(observation,currentObservation) ||
                !ReferenceEquals(source,currentSource) || !ReferenceEquals(Clock,currentClock))
                Interlocked.Exchange(ref invalidated,1);
            return !Invalidated;
        }
    }

    private bool AdaptiveScopeCurrent(AdaptiveRecheckScope scope) =>
        ReferenceEquals(scope,_adaptiveScope) && scope.Check(main.Session,_lastMonitoring,
            main.Services.SystemMonitoring,main.Services.MonitoringClock);

    public bool IsAdaptiveRechecking => _adaptiveRead is not null && _adaptiveOwner is { } s &&
        OwnsReviewReceipt(s) && _adaptiveScope is { } scope && AdaptiveScopeCurrent(scope);

    /// <summary>Capture only the actual explicit approved selection of fresh known reviewed defaults.
    /// The caller still uses the existing immutable approval and Workflow.Apply; this is not authority.</summary>
    internal AdaptiveSettingApproval? CaptureAdaptiveApproval(TuneSession session, IReadOnlyList<IFix> approved)
    {
        if (!OwnsReviewReceipt(session) || _reviewedApply is not null || _receiptScopeChanged || _adaptiveRead is not null)
            return null;
        if (_reviewReceipt is not { } review || !ReviewScopeCurrent(review)) return null;
        if (ReviewedDefaultFixIdsFor(session) is not { Count: > 0 } ids || !ReviewScopeCurrent(review)) return null;
        // The approved readback must stay on the original review provider, not a
        // current provider that happens to be present after the consent dialog.
        var approval=main.Services.Workflow.PrepareAdaptiveSettingRecheck(session, approved, ids, review.Clock.GetUtcNow());
        if (approval is null || !OwnsReviewReceipt(session) || !ReviewScopeCurrent(review)) return null;
        var scope=new AdaptiveRecheckScope(session,approval,review.Observation,review.Source,review.Clock);
        if (!scope.Check(main.Session,_lastMonitoring,main.Services.SystemMonitoring,main.Services.MonitoringClock))
            return null;
        _adaptiveScope=scope;
        return approval;
    }

    /// <summary>One read-only follow-up on the exact live owner and returned Apply receipt, no new tuning session.
    /// Do not change the original profile, owner, plan, measurements, journal or history.</summary>
    internal async Task CompleteAdaptiveRecheckAsync(TuneSession session, AdaptiveSettingApproval? approval, ApplyReport report)
    {
        if (approval is null || !OwnsReviewReceipt(session) || _reviewedApply is not { } captured ||
            _receiptScopeChanged || _adaptiveRead is not null || _adaptiveRecheck is not null ||
            _adaptiveScope is not { } scope || !ReferenceEquals(scope.Owner,session) ||
            !ReferenceEquals(scope.Approval,approval)) return;
        if (!AdaptiveScopeCurrent(scope))
        {
            NotifyAdaptiveRecheck();
            return;
        }
        using var cts = new CancellationTokenSource();
        _adaptiveOwner = session;
        _adaptiveRead = cts;
        NotifyAdaptiveRecheck();
        bool SameOwner() => OwnsReviewReceipt(session) && ReferenceEquals(_adaptiveOwner, session) &&
            ReferenceEquals(_adaptiveRead, cts) && ReferenceEquals(_reviewedApply, captured) &&
            !_receiptScopeChanged && AdaptiveScopeCurrent(scope);
        try
        {
            if (!SameOwner()) return;
            var receipt = await main.Services.Workflow.RecheckAdaptiveSettingsAsync(approval, report,
                ct => main.Services.AnalyzeForMonitoringAsync(new Progress<string>(_ => { }), ct),
                scope.Clock, SameOwner, cts.Token);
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
        OwnsReviewReceipt(owner) && !_receiptScopeChanged && _reviewedRollback is null &&
        _adaptiveScope is { } scope && AdaptiveScopeCurrent(scope) ? _adaptiveRecheck : null;

    public string? AdaptiveRecheckText
    {
        get
        {
            if (IsAdaptiveRechecking) return "Независимо проверяю записанные настройки…";
            if (AdaptiveRecheckForCurrentOwner() is { } receipt) return receipt.SummaryText;
            if (_adaptiveScope is { } scope && OwnsReviewReceipt(scope.Owner) &&
                _reviewedApply is not null && !_receiptScopeChanged && _reviewedRollback is null &&
                !AdaptiveScopeCurrent(scope))
                return "Источник наблюдения или часы изменились. Повторная проверка не подтверждена; записи применения в «Истории» сохранены. Повторных изменений нет.";
            return null;
        }
    }

    public string? PersonalMemoryText => Opti.Workflow.Reports.AdaptiveFeedbackReport.Capture(AdaptiveRecheckForCurrentOwner())?.MemoryText;

    private void ResetAdaptiveRecheck()
    {
        var active = _adaptiveRead;
        _adaptiveRead = null;
        _adaptiveOwner = null;
        _adaptiveRecheck = null;
        _adaptiveScope = null;
        try { active?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { /* cancellation still requested; do not corrupt apply/rollback state */ }
        NotifyAdaptiveRecheck();
    }

    private void RefreshAdaptiveRecheckOwnership()
    {
        if (_adaptiveScope is not { } scope) return;
        if (!OwnsReviewReceipt(scope.Owner))
        {
            ResetAdaptiveRecheck();
            return;
        }
        bool wasCurrent=!scope.Invalidated;
        if (!AdaptiveScopeCurrent(scope))
        {
            // Cancellation is only of this read. Keep actual apply/rollback custody.
            try { _adaptiveRead?.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { /* cancellation still requested; do not turn readback drift into apply failure */ }
            if (wasCurrent) NotifyAdaptiveRecheck();
        }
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
