using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Json;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class AnalysisViewModel
{
    // Nullable card = unknown, stale or blocked. A successfully projected empty
    // list is distinct from a missing/expired Brain receipt or failed projection.
    public sealed class AnalysisPrimaryActionCard
    {
        internal AnalysisPrimaryActionCard(TuneSession owner, string digest, string[] rows, string[]? reviewedIds)
        {
            Owner = owner; Profile = owner.Profile; Findings = owner.Findings; Stage = owner.Stage;
            InputDigest = digest; Rows = rows.ToImmutableArray(); ReviewedIds = reviewedIds?.ToImmutableArray();
        }
        internal TuneSession Owner { get; }
        internal object? Profile { get; }
        internal object Findings { get; }
        internal SessionStage Stage { get; }
        internal string InputDigest { get; }
        internal ImmutableArray<string> Rows { get; }
        internal ImmutableArray<string>? ReviewedIds { get; }
        public bool IsReview => Rows.Length > 0;
        public string Title => IsReview ? "Посмотреть исправления" : "Сохранить HTML-отчёт";
        public string Hint => IsReview ? "Изменения только после подтверждения."
            : "Сокращённая копия локальная, ничего не отправится.";
    }

    private AnalysisPrimaryActionCard? _analysisPrimary;
    private bool _refreshingAnalysisPrimary, _analysisPrimarySubscribed;
    private int _analysisPrimaryGeneration;
    private int _analysisPrimaryLoadDepth;

    // Snapshot fingerprint is in-memory only, never exported. Binding and
    // CanExecute use cheap exact references/owner/policy/state guards; in-place
    // content changes are rechecked by digest only at deliberate refresh/click.
    public AnalysisPrimaryActionCard? AnalysisPrimaryAction => _analysisPrimary is { } card && IsCurrentAnalysisPrimary(card) ? card : null;

    // Secondary measurement and automatic-plan entry belongs only to a currently
    // proven nonempty review presentation; empty, stale and blocked are not plans.
    public bool ShowOptionalAnalysisRoutes => AnalysisPrimaryAction?.IsReview == true;

    private bool CanPresentAnalysisPrimary() => _analysisPrimaryLoadDepth == 0 && CanStartPlan() && Main.CanBeginMonitoring() && !Main.QuickMonitor.IsRunning &&
        !Main.QuickMonitor.HasTrialRecoveryAttention && Main.History.RecoveryNotice is null && Main.Home.HistoryIssue is null &&
        !Main.Home.HasUnresolvedDriftReview && _session is { AutomaticApplyPending: false, ResumeSuppressedByRollback: false, FailedFixes.Count: 0,
            Outcome: not (SessionOutcome.Worse or SessionOutcome.RolledBack) };

    private string? AnalysisPrimaryDigest(TuneSession owner)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OptiJson.Serialize(new
            {
                owner.Id, owner.CreatedAt, owner.Goal, owner.Stage, owner.Outcome, owner.MonitoringReviewOnly, owner.BrainReviewOnly,
                owner.AutoMode, owner.Maximum, owner.AutomaticApplyPending, owner.ResumeSuppressedByRollback,
                Ab = owner.AbTests.Select(a => new { a.FixId, a.Phase }).ToArray(), owner.Profile, owner.Findings,
                Exclusions = Main.Services.Settings.ExcludedFixIds.Order(StringComparer.Ordinal).ToArray(),
            }))));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException or NullReferenceException or OverflowException)
        { return null; }
    }

    private bool IsCurrentAnalysisPrimary(AnalysisPrimaryActionCard card) =>
        ReferenceEquals(_analysisPrimary, card) && CanPresentAnalysisPrimary() && ReferenceEquals(Main.Session, card.Owner) &&
        ReferenceEquals(card.Owner.Profile, card.Profile) && ReferenceEquals(card.Owner.Findings, card.Findings) && card.Owner.Stage == card.Stage;

    private void EnsureAnalysisPrimarySubscriptions()
    {
        if (_analysisPrimarySubscribed) return;
        _analysisPrimarySubscribed = true;
        Main.History.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HistoryViewModel.IsBusy) or nameof(HistoryViewModel.RecoveryNotice)) InvalidateAnalysisPrimary();
        };
        Main.QuickMonitor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(QuickMonitorViewModel.IsRunning) or nameof(QuickMonitorViewModel.IsTrialActive) or
                nameof(QuickMonitorViewModel.HasTrialRecoveryAttention) ||
                _session?.BrainReviewOnly == true && e.PropertyName is (nameof(QuickMonitorViewModel.HasReviewPlan) or nameof(QuickMonitorViewModel.ReviewedDefaultFixIds)))
                InvalidateAnalysisPrimary();
        };
    }

    private void NotifyAnalysisPrimary()
    {
        OnPropertyChanged(nameof(AnalysisPrimaryAction));
        OnPropertyChanged(nameof(ShowOptionalAnalysisRoutes));
        ExecuteAnalysisPrimaryCommand.NotifyCanExecuteChanged();
        SkipToStrategyCommand.NotifyCanExecuteChanged();
    }

    private void InvalidateAnalysisPrimary()
    {
        unchecked { _analysisPrimaryGeneration++; }
        if (_analysisPrimary is null) return;
        _analysisPrimary = null;
        NotifyAnalysisPrimary();
    }

    private AnalysisPrimaryActionCard? ReadAnalysisPrimary(int generation)
    {
        if (!CanPresentAnalysisPrimary() || _session is not { Profile: { } profile } owner ||
            AnalysisPrimaryDigest(owner) is not { } digest) return null;
        try
        {
            // Existing positive Windows setup blockers take precedence. This
            // reads the already loaded snapshot only, on refresh/explicit click.
            if (UniversalOptimizationReview.From(owner)?.PauseReason is not null) return null;
            // A Brain owner with no fresh defaults is unknown, not an ordinary
            // empty plan. The existing receipt validation retains its own authority.
            var brain = Main.QuickMonitor.IsBrainReviewOwner(owner);
            var defaults = brain ? Main.QuickMonitor.ReviewedDefaultFixIdsFor(owner) : null;
            if (brain && defaults is not { Count: > 0 }) return null;
            var keys = StrategyViewModel.ProjectReviewRowKeys(Main.Services.Workflow.BuildPlan(owner), profile, brain, defaults);
            if (brain && keys.Length == 0) return null;
            if (generation != _analysisPrimaryGeneration || !CanPresentAnalysisPrimary() || !ReferenceEquals(Main.Session, owner) ||
                !ReferenceEquals(owner.Profile, profile) || !string.Equals(AnalysisPrimaryDigest(owner), digest, StringComparison.Ordinal)) return null;
            return new(owner, digest, keys, defaults?.Order(StringComparer.Ordinal).ToArray());
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException or NullReferenceException or OverflowException)
        { return null; }
    }

    private void RefreshAnalysisPrimary()
    {
        if (_refreshingAnalysisPrimary) return;
        _refreshingAnalysisPrimary = true;
        try
        {
            InvalidateAnalysisPrimary();
            if (!ReferenceEquals(Main.CurrentPage, this)) return;
            EnsureAnalysisPrimarySubscriptions();
            _analysisPrimary = ReadAnalysisPrimary(_analysisPrimaryGeneration);
            NotifyAnalysisPrimary();
        }
        finally { _refreshingAnalysisPrimary = false; }
    }

    private bool CanExecuteAnalysisPrimary(AnalysisPrimaryActionCard? displayed) => displayed is not null && IsCurrentAnalysisPrimary(displayed);

    private static bool SameAnalysisPrimary(AnalysisPrimaryActionCard a, AnalysisPrimaryActionCard b) =>
        ReferenceEquals(a.Owner, b.Owner) && ReferenceEquals(a.Profile, b.Profile) && ReferenceEquals(a.Findings, b.Findings) && a.Stage == b.Stage &&
        a.InputDigest == b.InputDigest && a.Rows.SequenceEqual(b.Rows, StringComparer.Ordinal) &&
        (a.ReviewedIds is not { } ar ? b.ReviewedIds is null : b.ReviewedIds is { } br && ar.SequenceEqual(br, StringComparer.Ordinal));

    [RelayCommand(CanExecute = nameof(CanExecuteAnalysisPrimary))]
    private void ExecuteAnalysisPrimary(AnalysisPrimaryActionCard? displayed)
    {
        // Re-evaluate the exact displayed branch at the explicit click; a stale
        // report/review token never falls through to the other action.
        int generation = _analysisPrimaryGeneration;
        if (!CanExecuteAnalysisPrimary(displayed) || ReadAnalysisPrimary(generation) is not { } live ||
            !SameAnalysisPrimary(displayed!, live) || !ReferenceEquals(_analysisPrimary, displayed))
        {
            // Reject only the stale displayed token; a newer current card belongs
            // to a different presentation and must not disappear on this click.
            if (ReferenceEquals(_analysisPrimary, displayed)) InvalidateAnalysisPrimary();
            Main.ShowMessage("План изменился. Откройте «Анализ» снова; настройки не изменены.");
            return;
        }
        if (!displayed!.IsReview)
        {
            // Explicit existing local redacted-save route, no automatic open/upload.
            ExportShareHtml();
            return;
        }
        Main.Strategy.Load(displayed.Owner);
        // The real projected list must agree too. No navigation on reentrant owner,
        // policy, receipt or row drift; this is not apply authority.
        if (generation != _analysisPrimaryGeneration || !CanExecuteAnalysisPrimary(displayed) ||
            !Main.Strategy.DisplayedReviewRowKeys().SequenceEqual(displayed.Rows, StringComparer.Ordinal) ||
            ReadAnalysisPrimary(generation) is not { } after || !SameAnalysisPrimary(displayed, after))
        {
            if (ReferenceEquals(_analysisPrimary, displayed)) InvalidateAnalysisPrimary();
            Main.ShowMessage("План изменился. Откройте «Анализ» снова; настройки не изменены.");
            return;
        }
        Main.Navigate(Main.Strategy);
    }
}
