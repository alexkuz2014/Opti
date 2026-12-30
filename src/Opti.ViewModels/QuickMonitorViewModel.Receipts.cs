using Opti.Core.Fixes;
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

    // Home may reopen only the same actual accepted Apply receipt, never
    // reconstruct a live result from persisted history or another owner.
    internal object? HomeApplyReceiptToken(TuneSession owner) =>
        OwnsReviewReceipt(owner) && !_receiptScopeChanged && _reviewedRollback is null &&
        owner.Outcome != SessionOutcome.RolledBack &&
        PostActionForCurrentOwner()?.ApplyState == ReportReceiptState.Accepted ? _reviewedApply : null;

    internal bool HomeApplyRequiresAttention(TuneSession owner) =>
        OwnsReviewReceipt(owner) && _reviewedApply is not null &&
        (_receiptScopeChanged || _reviewedRollback is not null ||
            PostActionForCurrentOwner() is not { ApplyState:ReportReceiptState.Accepted, RequiresReview:false,
                AwaitingReboot:false, RollbackRecorded:false });

    internal ApplyReport? HomeAppliedReceiptFor(TuneSession owner, object? token) =>
        token is not null && ReferenceEquals(token, HomeApplyReceiptToken(owner))
            ? _reviewedApply?.CopyForReportProjection() : null;

    internal string? HomeNamedAppliedActions(TuneSession owner)
    {
        if (HomeApplyReceiptToken(owner) is not ApplyReport accepted) return null;
        var rows = new List<string>(3);
        foreach (var r in accepted.Results)
        {
            // Fixed catalog titles only. No raw target, value, identifier or error
            // escapes into Home summary; detailed original receipt is local on demand.
            var fix = main.Services.Workflow.Catalog.FirstOrDefault(f => f.Id == r.FixId);
            if (fix is null) continue;
            var status = r.Outcome switch
            {
                FixOutcome.Failed when r.CompensationIncomplete => "откат не завершён",
                FixOutcome.Failed => "не применилось",
                FixOutcome.Unverified => "нужна проверка",
                FixOutcome.Applied when ApplyViewModel.NeedsReview(r) => "нужна проверка",
                FixOutcome.Applied when fix.RequiresReboot => "записано; нужна перезагрузка",
                FixOutcome.Applied => "подтверждено при применении",
                FixOutcome.NothingToChange => "без новой записи",
                _ => "пропущено",
            };
            rows.Add(fix.Title + " — " + status);
            if (rows.Count == 3) break;
        }
        return (rows.Count == 0 ? "Исходный отчёт применения доступен." : string.Join("; ", rows) + ".") +
            " Это исходный результат, не подтверждение текущей настройки или прироста FPS.";
    }

    public string? PostActionText => _planSession is { } owner && OwnsReviewReceipt(owner) && _receiptScopeChanged
        ? "Состав изменений или отката изменился. Текущий эффект не подтверждён; сведения об отдельных действиях доступны в «Истории»."
        : PostActionForCurrentOwner()?.SummaryText is { } summary
            ? AdaptiveRecheckText is { } recheck ? summary + "\n" + recheck : summary
            : null;
}
