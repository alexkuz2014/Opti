using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Opti.Analysis;
using Opti.Core.Json;
using Opti.Core.Strategy;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private static readonly IReadOnlySet<string> NoReviewDefaults = Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal);
    private static readonly TimeSpan ReviewAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);
    private ReviewReceipt? _reviewReceipt;
    private ReviewRunBinding? _reviewRun;
    private CancellationTokenSource? _reviewExpiry;
    private DiagnosticDecisionResult? _lastDecision;
    private bool _lastObservationOnly;
    private sealed record ReviewReceipt(TuneSession Owner, AnalysisResult Analysis,
        IMonitoringService Source, MonitoringResult Observation, ReliabilityResult? Reliability, TimeProvider Clock,
        DateTimeOffset ReviewedAtUtc, long Timestamp, byte[] InputDigest, IReadOnlySet<string> InitialIds, AdaptiveCandidateEvaluation? BrainReview);

    private sealed class ReviewRunBinding(IMonitoringService source, TimeProvider clock)
    {
        public IMonitoringService Source { get; } = source;
        public TimeProvider Clock { get; } = clock;
        private int lost, planRetired;
        public bool ObservationOnly => Volatile.Read(ref planRetired) != 0;
        public void RetirePlan() => Interlocked.Exchange(ref planRetired, 1);
        public bool Check(IMonitoringService? currentSource, TimeProvider currentClock, bool shutdown)
        {
            if (shutdown || !ReferenceEquals(Source, currentSource) || !ReferenceEquals(Clock, currentClock))
                Interlocked.Exchange(ref lost, 1);
            return Volatile.Read(ref lost) == 0;
        }
    }

    internal bool MonitoringPlanAllowed => _reviewRun?.ObservationOnly != true && !main.Home.RequiresAttentionForNewPlan;

    internal void RetireSettledRepeatPlan() => _reviewRun?.RetirePlan();

    internal void RetireAttentionReview()
    {
        if (!main.Home.RequiresAttentionForNewPlan) return;
        _reviewRun?.RetirePlan();
        if (_reviewReceipt is null) return;
        ClearReviewReceipt();
        OnPropertyChanged(nameof(HasReviewPlan));
        OnPropertyChanged(nameof(ReviewedDefaultFixIds));
        ReviewPlanCommand.NotifyCanExecuteChanged();
    }

    private bool ReviewRunCurrent(ReviewRunBinding run) => ReferenceEquals(_reviewRun, run) &&
        run.Check(main.Services.SystemMonitoring, main.Services.MonitoringClock, _shutdown);

    private void ObserveReviewRunContext()
    {
        if (_reviewRun is { } run && !ReviewRunCurrent(run)) ClearReviewReceipt();
    }

    private bool ReviewInputsCurrent(IMonitoringService source, MonitoringResult observation,
        ReliabilityResult? reliability, TimeProvider clock) =>
        ReferenceEquals(main.Services.SystemMonitoring, source) && ReferenceEquals(_lastMonitoring, observation) &&
        ReferenceEquals(_lastReliability, reliability) && ReferenceEquals(main.Services.MonitoringClock, clock);

    private bool ReviewScopeCurrent(ReviewReceipt receipt)
    {
        if (!ReferenceEquals(_reviewReceipt, receipt)) return false;
        if (ReviewInputsCurrent(receipt.Source, receipt.Observation, receipt.Reliability, receipt.Clock)) return true;
        // Once the original provider/evidence/clock is observed to have changed,
        // restoring the old references does not resurrect this review authority.
        ClearReviewReceipt();
        return false;
    }

    /// <summary>Null only for an ordinary session; empty for monitoring-owned sessions without a
    /// valid current review receipt. Returned IDs are immutable, local review defaults, never action permission.</summary>
    public IReadOnlySet<string>? ReviewedDefaultFixIds
    {
        get
        {
            ObserveReviewRunContext();
            return main.Session is { } s ? ReviewedDefaultFixIdsFor(s) : null;
        }
    }

    public IReadOnlySet<string>? ReviewedDefaultFixIdsFor(TuneSession session) => ReviewedDefaultFixIdsFor(session, out _);

    // Durable origin is a restriction only, even after restart. A restored Brain owner
    // has no live receipt and cannot fall through to arbitrary manual selections.
    internal bool IsBrainReviewOwner(TuneSession session) => session.BrainReviewOnly;

    internal IReadOnlyList<BrainBatchRow> BrainBatchRowsFor(TuneSession session)
    {
        var ids = ReviewedDefaultFixIdsFor(session, out var batch);
        return ids is null || batch is null ? [] : Array.AsReadOnly(batch.Rows.Where(r =>
            r.Disposition == BrainBatchDisposition.ExplicitBatchReview && ids.Contains(r.FixId)).ToArray());
    }

    private IReadOnlySet<string>? ReviewedDefaultFixIdsFor(TuneSession session, out BrainBatchPlan? batch)
    {
        batch = null;
        ArgumentNullException.ThrowIfNull(session);
        ObserveReviewRunContext();
        if (_reviewReceipt is { } existing) _ = ReviewScopeCurrent(existing);
        if (!session.MonitoringReviewOnly) return null;
        if (_shutdown || IsRunning || !MonitoringPlanAllowed || _reviewReceipt is not { } receipt) return NoReviewDefaults;
        if (!ReferenceEquals(session, main.Session) || !ReferenceEquals(session, receipt.Owner) ||
            !ReferenceEquals(session, _planSession)) return NoReviewDefaults;
        if (session.Stage >= SessionStage.Applied || session.Outcome == SessionOutcome.RolledBack ||
            session.AutoMode || session.Maximum || !ReferenceEquals(session.Profile, receipt.Analysis.Profile) ||
            !ReferenceEquals(session.Findings, receipt.Analysis.Findings))
        {
            _reviewReceipt = null;
            return NoReviewDefaults;
        }
        try
        {
            var clock = main.Services.MonitoringClock;
            var now = clock.GetUtcNow();
            var elapsed = receipt.Clock.GetElapsedTime(receipt.Timestamp, receipt.Clock.GetTimestamp());
            var utcElapsed = now - receipt.ReviewedAtUtc;
            if (!ReferenceEquals(clock, receipt.Clock) || elapsed < TimeSpan.Zero || elapsed > ReviewAge ||
                utcElapsed < TimeSpan.Zero || utcElapsed > ReviewAge || (utcElapsed - elapsed).Duration() > ClockTolerance ||
                !CanMatchDigest(session, receipt.InputDigest))
            {
                _reviewReceipt = null;
                return NoReviewDefaults;
            }
            // Rebuild using current catalog, exclusion policy and current immutable analysis input.
            var plan = main.Services.Workflow.BuildPlan(session);
            var input = new DiagnosticDecisionInput(receipt.Observation, receipt.Reliability, session.Profile,
                now, DiagnosticDecisionScope.CurrentLocalConfigurationReview, new(receipt.Analysis, plan, receipt.ReviewedAtUtc, receipt.BrainReview is not null));
            if (receipt.BrainReview is { } reviewed)
                batch = BrainBatchPlan.Prepare(reviewed, input, main.Services.Settings.ExcludedFixIds.ToArray());
            var current = batch is not null
                ? batch.ReviewFixIds.ToHashSet(StringComparer.Ordinal)
                : DiagnosticDecisionEngine.Evaluate(input).ReviewCandidates.Select(c => c.FixId).ToHashSet(StringComparer.Ordinal);
            var ids = plan.Fixes.Where(AutoFixPolicy.IsUnattended).Select(p => p.Fix.Id)
                .Where(id => receipt.InitialIds.Contains(id) && current.Contains(id)).ToFrozenSet(StringComparer.Ordinal);
            if (!ReviewScopeCurrent(receipt))
            {
                batch = null;
                return NoReviewDefaults;
            }
            if (ids.Count == 0) _reviewReceipt = null;
            return ids;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException
            or System.Text.Json.JsonException or NotSupportedException or OverflowException)
        {
            _reviewReceipt = null;
            batch = null;
            return NoReviewDefaults;
        }
    }

    private static byte[] InputDigest(TuneSession s) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(OptiJson.Serialize(new { s.Id, s.CreatedAt, s.Goal, s.MonitoringReviewOnly, s.BrainReviewOnly, s.Profile, s.Findings })));
    private static bool CanMatchDigest(TuneSession session, byte[] digest) =>
        InputDigest(session).AsSpan().SequenceEqual(digest);

    /// <summary>Mark the exact fresh owner before publishing it to any other page.</summary>
    internal void RegisterReviewOwner(TuneSession session)
    {
        if (!session.MonitoringReviewOnly || !IsRunning || _shutdown) return;
        ClearReviewReceipt();
        _planSession = session;
    }

    private DiagnosticDecisionResult PrepareDecision(MonitoringResult result, ReliabilityResult? reliability,
        TuneSession? owner, AnalysisResult? analysis, bool stopped, IReadOnlyList<MonitoringResult> prior,
        ReviewRunBinding run)
    {
        var source = run.Source;
        var clock = run.Clock;
        var now = clock.GetUtcNow();
        if (!stopped && MonitoringPlanAllowed && ReviewRunCurrent(run) && ReviewInputsCurrent(source, result, reliability, clock) &&
            owner is { MonitoringReviewOnly: true } && analysis is not null &&
            ReferenceEquals(main.Session, owner) && ReferenceEquals(_planSession, owner) &&
            ReferenceEquals(owner.Profile, analysis.Profile) && ReferenceEquals(owner.Findings, analysis.Findings))
        {
            try
            {
                var plan = main.Services.Workflow.BuildPlan(owner);
                var input = new DiagnosticDecisionInput(result, reliability, owner.Profile, now,
                    DiagnosticDecisionScope.CurrentLocalConfigurationReview, new(analysis, plan, now, owner.BrainReviewOnly), prior);
                DiagnosticDecisionResult decision;
                if (_brainMode)
                {
                    _brainEvaluation = AdaptiveCandidatePolicy.Evaluate(input);
                    BindBrainAdvice(input, _brainEvaluation.Decision, owner, analysis.Profile, clock, now);
                    var batch = BrainBatchPlan.Prepare(_brainEvaluation, input, main.Services.Settings.ExcludedFixIds.ToArray());
                    decision = BrainRestrictedDecision(_brainEvaluation, batch.ReviewFixIds);
                }
                else decision = DiagnosticDecisionEngine.Evaluate(input);
                var ids = decision.ReviewCandidates.Select(c => c.FixId).ToFrozenSet(StringComparer.Ordinal);
                if (MonitoringPlanAllowed && ReviewRunCurrent(run) && ReviewInputsCurrent(source, result, reliability, clock))
                {
                    if (ids.Count != 0)
                    {
                        var receipt = new ReviewReceipt(owner, analysis, source, result, reliability, clock,
                            now, clock.GetTimestamp(), InputDigest(owner), ids, _brainMode ? _brainEvaluation : null);
                        if (MonitoringPlanAllowed && ReviewRunCurrent(run) && ReviewInputsCurrent(source, result, reliability, clock))
                        {
                            _reviewReceipt = receipt;
                            return decision;
                        }
                    }
                    else return decision;
                }
                // A context change while evaluating also drops the current-setting
                // plan. Independent historical observation remains usable below.
                ClearReviewReceipt();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException
                or System.Text.Json.JsonException or NotSupportedException or OverflowException)
            { ClearReviewReceipt(); }
        }
        var fallback = new DiagnosticDecisionInput(result, reliability, analysis?.Profile, now,
            DiagnosticDecisionScope.SystemMonitorAll, IndependentPriorWindows: prior);
        if (_brainMode)
        {
            ClearBrainAdvice();
            _brainEvaluation = AdaptiveCandidatePolicy.Evaluate(fallback);
            return BrainRestrictedDecision(_brainEvaluation);
        }
        return DiagnosticDecisionEngine.Evaluate(fallback);
    }

    // All/sole stale selection: retire only the exact current, unconsumed Brain
    // review. Partial rejection leaves this receipt available for a separately
    // and explicitly selected remaining row. No session or setting is changed.
    internal bool InvalidateBrainPreflightReview(TuneSession session)
    {
        if (_shutdown || _reviewedApply is not null || !session.BrainReviewOnly ||
            !ReferenceEquals(main.CurrentPage, main.Strategy) || !ReferenceEquals(main.Session, session) ||
            !ReferenceEquals(_planSession, session) || session.Stage >= SessionStage.Applied ||
            _reviewReceipt is not { BrainReview: not null } receipt || !ReferenceEquals(receipt.Owner, session)) return false;
        ClearReviewReceipt();
        RefreshPlanState();
        return true;
    }

    private void ClearReviewReceipt()
    {
        _reviewReceipt = null;
        var timer = Interlocked.Exchange(ref _reviewExpiry, null);
        try { timer?.Cancel(); } catch (ObjectDisposedException) { /* expiry already completed */ }
    }

    // Only while fresh review defaults exist. This refreshes UI when a review expires;
    // no evidence is sampled, no settings read from Windows and no files written.
    private void StartReviewExpiry()
    {
        if (_reviewReceipt is not { } receipt || !HasReviewPlan) return;
        var cts = new CancellationTokenSource();
        _reviewExpiry = cts;
        _ = RefreshUntilExpiredAsync(receipt, cts);
    }

    private async Task RefreshUntilExpiredAsync(ReviewReceipt receipt, CancellationTokenSource cts)
    {
        try
        {
            var previous = receipt.InitialIds;
            while (!_shutdown && ReferenceEquals(_reviewExpiry, cts) && ReferenceEquals(_reviewReceipt, receipt))
            {
                // UI notification timer, independent of the source clock under evaluation.
                await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                if (_shutdown || !ReferenceEquals(_reviewExpiry, cts)) return;
                var current = ReviewedDefaultFixIds;
                if (current is not { Count: > 0 }) { RefreshPlanState(); return; }
                if (!previous.SetEquals(current)) { previous = current; RefreshPlanState(); }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_reviewExpiry, cts)) _reviewExpiry = null;
            cts.Dispose();
        }
    }

    private void RefreshReviewPlanText()
    {
        if (IsRunning || _lastDecision is not { } decision || !HasResult) return;
        // Once an actual action receipt exists, do not resurrect "nothing changed" from the before-review.
        if (_reviewedApply is not null) { PlanText = null; return; }
        if (_lastObservationOnly)
        {
            PlanText = "Проверка без изменений. Предыдущая сессия сохранена; исправления не предлагались.";
            return;
        }
        var ids = ReviewedDefaultFixIds;
        // A qualified Brain row is an observed current mismatch, not a measured benefit.
        // Never project this line from a merely retained/historical observation.
        if (!decision.StabilityStop && ids is { Count: 1 } && ids.Contains(Opti.Core.Fixes.FixIds.GameModeOn) &&
            main.Session is { BrainReviewOnly: true } owner && ReferenceEquals(owner, _planSession))
        {
            PlanText = "В параметрах Windows игровой режим выключен. Предлагаем включить; ничего не изменено.";
            return;
        }
        if (!decision.StabilityStop && ids is { Count: > 0 } && ids.Contains(Opti.Core.Fixes.FixIds.GpuPrefDgpu) &&
            main.Session is { BrainReviewOnly: true } gpuOwner && ReferenceEquals(gpuOwner, _planSession))
        {
            PlanText = $"Настройки для просмотра: {ids.Count}. Выбор GPU для одной игры ещё нужно проверить. Ничего не изменено.";
            return;
        }
        PlanText = decision.StabilityStop
            ? "Сначала проверьте стабильность. Исправления по умолчанию не предложены. Ничего не изменено."
            : ids is { Count: > 0 } && ReferenceEquals(main.Session, _planSession)
                ? $"Подтверждённые настройки для просмотра: {ids.Count}. Ничего не изменено; сначала посмотрите план."
                : "Нет свежих подтверждённых исправлений по умолчанию. Ничего не изменено. Для отдельного ручного анализа выберите «Проверить настройки», когда она доступна.";
    }
}
