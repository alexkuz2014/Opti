using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // These are actual receipts from this live monitor-owned workflow, not reconstructed history.
    // Never mix a report from another session or expose raw receipt fields in HTML or DEV output.
    private ApplyReport? _reviewedApply;
    private RollbackReport? _reviewedRollback;
    private CompareOutcome? _reviewedCompare;
    private bool _receiptScopeChanged;

    private bool OwnsReviewReceipt(TuneSession session) => !_shutdown && _lastMonitoring is not null &&
        ReferenceEquals(_planSession, session) && ReferenceEquals(main.Session, session);

    private void ResetPostActionReceipts()
    {
        ResetAdaptiveRecheck();
        _reviewedApply = null;
        _reviewedRollback = null;
        _reviewedCompare = null;
        _receiptScopeChanged = false;
        OnPropertyChanged(nameof(PostActionText));
    }

    internal void CaptureReviewedApply(TuneSession session, ApplyReport report)
    {
        if (!OwnsReviewReceipt(session)) return;
        if (_reviewedApply is not null || !string.Equals(report.SessionId, session.Id, StringComparison.Ordinal))
        {
            InvalidateReviewedReceipts(session);
            return;
        }
        _reviewedApply = report.CopyForReportProjection();
        PlanText = null;
        OnPropertyChanged(nameof(PostActionText));
        RefreshPlanState();
    }

    internal void CaptureReviewedCompare(TuneSession session, CompareOutcome comparison)
    {
        if (!OwnsReviewReceipt(session) || _reviewedApply is null || _receiptScopeChanged) return;
        _reviewedCompare = comparison;
        OnPropertyChanged(nameof(PostActionText));
    }

    internal void CaptureReviewedRollback(TuneSession session, RollbackReport rollback)
    {
        if (!OwnsReviewReceipt(session) || _reviewedApply is null) return;
        ResetAdaptiveRecheck(); // A prior verification is not evidence that the post-rollback values remain.
        // Multiple or mixed-owner rollback receipts cannot be summarized as a single receipt.
        var approvedRecords = _reviewedApply.Results.SelectMany(result => result.Changes).ToArray();
        if (_reviewedRollback is not null || rollback.Restored.Concat(rollback.SkippedSupersededBy)
            .Concat(rollback.SkippedChangedExternally).Any(record => !string.Equals(record.SessionId, session.Id, StringComparison.Ordinal)
                || !approvedRecords.Any(approved => approved.Id == record.Id && approved.FixId == record.FixId && approved.SessionId == record.SessionId
                    && approved.Type == record.Type && approved.Target == record.Target && approved.Timestamp == record.Timestamp)))
        {
            InvalidateReviewedReceipts(session);
            return;
        }
        _reviewedRollback = ApplyReport.CopyRollbackForReportProjection(rollback);
        _reviewedCompare = null;
        OnPropertyChanged(nameof(PostActionText));
    }

    internal void InvalidateReviewedReceipts(TuneSession session)
    {
        if (!OwnsReviewReceipt(session) || _reviewedApply is null) return;
        ResetAdaptiveRecheck();
        _receiptScopeChanged = true;
        _reviewedCompare = null;
        OnPropertyChanged(nameof(PostActionText));
    }

    private MonitoringPostActionReport? PostActionForCurrentOwner() => _planSession is { } owner &&
        OwnsReviewReceipt(owner) && _reviewedApply is not null && !_receiptScopeChanged
            ? MonitoringPostActionReport.Capture(owner, _reviewedApply, _reviewedRollback, _reviewedCompare) : null;

    public string? PostActionText => _planSession is { } owner && OwnsReviewReceipt(owner) && _receiptScopeChanged
        ? "Состав изменений или отката изменился. Текущий эффект не подтверждён; сведения об отдельных действиях доступны в «Истории»."
        : PostActionForCurrentOwner()?.SummaryText is { } summary
            ? AdaptiveRecheckText is { } recheck ? summary + "\n" + recheck : summary
            : null;
}
