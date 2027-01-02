using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // These are actual receipts from this live monitor-owned workflow, not reconstructed history.
    // Never mix a report from another session or expose raw receipt fields in HTML or DEV output.
    private ApplyReport? _reviewedApply;
    // Presentation proof only: the actual returned object and latest explicitly
    // reopened projection. No report supplied by another caller inherits it.
    private WeakReference<ApplyReport>? _reviewedApplySource, _homeApplyProjection;
    private bool _reviewedSingleGameGpu;
    private RollbackReport? _reviewedRollback;
    private CompareOutcome? _reviewedCompare;
    private bool _receiptScopeChanged;

    private bool OwnsReviewReceipt(TuneSession session) => !_shutdown && _lastMonitoring is not null &&
        ReferenceEquals(_planSession, session) && ReferenceEquals(main.Session, session);

    private void ResetPostActionReceipts()
    {
        ResetAdaptiveRecheck();
        _reviewedApply = null;
        _reviewedApplySource = _homeApplyProjection = null;
        _reviewedSingleGameGpu = false;
        _reviewedRollback = null;
        _reviewedCompare = null;
        _receiptScopeChanged = false;
        OnPropertyChanged(nameof(PostActionText));
    }

    internal void CaptureReviewedApply(TuneSession session, ApplyReport report, AdaptiveSettingApproval? approval)
    {
        if (!OwnsReviewReceipt(session)) return;
        if (_reviewedApply is not null || !string.Equals(report.SessionId, session.Id, StringComparison.Ordinal))
        {
            InvalidateReviewedReceipts(session);
            return;
        }
        _reviewedApply = report.CopyForReportProjection();
        _reviewedApplySource = new(report);
        _homeApplyProjection = null;
        // A live Brain application can admit this fix only as one exact game
        // preference. Require its original immutable adaptive approval as well
        // as the actual returned row; persisted IDs alone are not this proof.
        _reviewedSingleGameGpu = session.BrainReviewOnly && approval is not null &&
            _adaptiveScope is { } scope && ReferenceEquals(scope.Owner,session) &&
            ReferenceEquals(scope.Approval,approval) && report.Results.Count(r=>r.FixId==FixIds.GpuPrefDgpu)==1;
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

    internal ApplyReport? HomeAppliedReceiptFor(TuneSession owner, object? token)
    {
        if (token is null || !ReferenceEquals(token, HomeApplyReceiptToken(owner)) ||
            _reviewedApply is not { } accepted) return null;
        var copy = accepted.CopyForReportProjection();
        _homeApplyProjection = new(copy);
        return copy;
    }

    private static bool SameReport(WeakReference<ApplyReport>? reference, ApplyReport report) =>
        reference is not null && reference.TryGetTarget(out var original) && ReferenceEquals(original,report);

    // The Apply page may describe or continue only the exact live report it received
    // from Strategy or the explicit Home reopen. This token is not apply authority.
    internal object? ExactReviewedApplyToken(TuneSession? owner, ApplyReport? report) =>
        owner is not null && report is not null && HomeApplyReceiptToken(owner) is { } token &&
        (SameReport(_reviewedApplySource,report) || SameReport(_homeApplyProjection,report)) ? token : null;

    internal bool IsExactBrainSingleGameReceipt(TuneSession? owner, object? token) =>
        owner is { BrainReviewOnly:true } && _reviewedSingleGameGpu && token is not null &&
        ReferenceEquals(token,HomeApplyReceiptToken(owner));

    internal static string ReceiptFixTitle(string id, string catalogTitle, bool brainOwner, bool exactSingleGame) =>
        id==FixIds.GpuPrefDgpu && brainOwner
            ? exactSingleGame ? "Предпочтение видеокарты для одной игры" : "Предпочтение видеокарты"
            : catalogTitle;

    internal bool CanContinueAfterConfirmedBrainApply(TuneSession owner, object? token)
    {
        if (!owner.BrainReviewOnly || token is not ApplyReport accepted ||
            !ReferenceEquals(token,HomeApplyReceiptToken(owner)) || HomeApplyRequiresAttention(owner) ||
            owner.Stage!=SessionStage.Applied || owner.RebootRequired || owner.AutomaticApplyPending ||
            owner.ResumeSuppressedByRollback || owner.FailedFixes.Count!=0 || owner.AbTests.Count!=0 ||
            owner.Outcome is SessionOutcome.RolledBack or SessionOutcome.Worse ||
            owner.Notes.Any(n=>n.StartsWith("Откат ",StringComparison.Ordinal)) ||
            accepted.RebootRequired || accepted.Results.Any(r=>r.Outcome is not (FixOutcome.Applied or FixOutcome.NothingToChange) ||
                ApplyViewModel.NeedsReview(r)) || !accepted.Results.Any(r=>r.Outcome==FixOutcome.Applied && r.Changes.Count>0)) return false;
        return AdaptiveRecheckForCurrentOwner() is { State:AdaptiveRecheckState.VerifiedSettingsOnly, Settings.Count:>0 };
    }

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
            rows.Add(ReceiptFixTitle(fix.Id,fix.Title,owner.BrainReviewOnly,_reviewedSingleGameGpu) + " — " + status);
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
