using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Services;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;
using Opti.Workflow.Adaptive;

namespace Opti.Workflow;

/// <summary>Only fixed known Brain setting rows. This preflight is a best-effort
/// observation, not a permission, an apply receipt, or an atomic compare/exchange.</summary>
public enum BrainSettingPreflight { Current, ReviewUnavailable, GameModeUnavailable, GpuPreferenceUnavailable, BothUnavailable }

public sealed partial class TuneWorkflow
{
    private static readonly string BrainGameModeTarget = Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");

    private bool CurrentBrainSelection(TuneSession session, IReadOnlyList<IFix> selected,
        IReadOnlySet<string>? reviewedIds, DateTimeOffset now)
    {
        if (!session.BrainReviewOnly || !IsLiveBrainSession(session) || !session.MonitoringReviewOnly ||
            session.Stage >= SessionStage.Applied || session.Outcome == SessionOutcome.RolledBack ||
            session.AutomaticApplyPending || session.AutoMode || session.Maximum ||
            session.FailedFixes.Count != 0 || session.AppliedFixIds.Count != 0 ||
            session.Profile is not { } profile || !AdaptiveSettingRecheck.Fresh(profile.CollectedAt, now) ||
            selected is not { Count: > 0 and <= 2 } || selected.Any(f => f is not (GameModeOnFix or GpuPreferenceDgpuFix)) ||
            selected.Select(f => f.Id).Distinct(StringComparer.Ordinal).Count() != selected.Count || reviewedIds is null)
            return false;
        var plan = BuildPlan(session);
        return selected.All(f => reviewedIds.Contains(f.Id) &&
            plan.Fixes.Any(p => ReferenceEquals(p.Fix, f) && AutoFixPolicy.IsUnattended(p)));
    }

    private bool MatchesBrainRegistryValue(string target, StateValue expected)
    {
        // The per-game backend distinguishes a readable existing parent with no
        // value from an unavailable/opaque preference. Every error is unavailable.
        try { return _backends.Get(ChangeType.Registry).Read(target) == expected; }
        catch (Exception) { return false; }
    }

    /// <summary>Called only for an explicit local selection (not a binding getter).
    /// Inspect at most the two existing qualified registry targets without creating
    /// any approval token, journal record, or setting write. A partial result is
    /// not a reduced batch: only a new explicit selection may proceed.</summary>
    public BrainSettingPreflight CheckBrainSelectionBeforeConsent(TuneSession session, IReadOnlyList<IFix> selected,
        IReadOnlySet<string>? reviewedIds, DateTimeOffset now)
    {
        try
        {
            if (!CurrentBrainSelection(session, selected, reviewedIds, now)) return BrainSettingPreflight.ReviewUnavailable;
            Store.AssertCanApply(session);
            var profile = session.Profile!;
            var digest = AdaptiveSettingApproval.DispatchDigest(session);
            var exact = selected.ToArray();
            bool gameModeUnavailable = false, gpuUnavailable = false;
            foreach (var fix in exact)
            {
                if (fix is GameModeOnFix)
                    gameModeUnavailable = profile.Graphics.GameModeEnabled != false ||
                        !MatchesBrainRegistryValue(BrainGameModeTarget, StateValue.DWord(0));
                else if (fix is GpuPreferenceDgpuFix)
                    gpuUnavailable = BrainGpuPreferenceTarget.ReviewPath(profile, session.Goal) is not { } path ||
                        !MatchesBrainRegistryValue(Targets.Reg(GpuPreferenceDgpuFix.Key, path), StateValue.Missing);
            }
            // Revalidate the exact owner/profile, saved bytes, selection and policy
            // after the live reads. No claim of atomicity if an unobserved change/revert occurs.
            if (!ReferenceEquals(profile, session.Profile) || selected.Count != exact.Length ||
                exact.Where((fix,index) => !ReferenceEquals(fix,selected[index])).Any() ||
                !digest.AsSpan().SequenceEqual(AdaptiveSettingApproval.DispatchDigest(session)) ||
                !CurrentBrainSelection(session, exact, reviewedIds, now)) return BrainSettingPreflight.ReviewUnavailable;
            Store.AssertCanApply(session);
            return (gameModeUnavailable, gpuUnavailable) switch
            {
                (true,true) => BrainSettingPreflight.BothUnavailable,
                (true,false) => BrainSettingPreflight.GameModeUnavailable,
                (false,true) => BrainSettingPreflight.GpuPreferenceUnavailable,
                _ => BrainSettingPreflight.Current
            };
        }
        catch (Exception) { return BrainSettingPreflight.ReviewUnavailable; }
    }

    /// <summary>Capture the same exact, explicitly selected catalog group before applying. This does not
    /// authorize or perform changes and does not change the existing Strategy confirmation path.</summary>
    public AdaptiveSettingApproval? PrepareAdaptiveSettingRecheck(TuneSession session, IReadOnlyList<IFix> approved,
        IReadOnlySet<string>? reviewedIds, DateTimeOffset now)
    {
        if (!session.MonitoringReviewOnly || session.BrainReviewOnly && !IsLiveBrainSession(session) ||
            session.Stage >= SessionStage.Applied || session.AutomaticApplyPending ||
            session.AutoMode || session.Maximum || session.FailedFixes.Count != 0 || session.AppliedFixIds.Count != 0 ||
            session.Profile is not { } profile || !AdaptiveSettingRecheck.Fresh(profile.CollectedAt, now) ||
            approved is not { Count: > 0 and <= 3 } || session.BrainReviewOnly && (approved.Count > 2 || approved.Any(f => f is not (GameModeOnFix or GpuPreferenceDgpuFix))) ||
            reviewedIds is null || approved.Any(f => f is null) ||
            approved.Select(f => f.Id).Distinct(StringComparer.Ordinal).Count() != approved.Count)
            return null;
        try
        {
            Store.AssertCanApply(session);
            var plan = BuildPlan(session);
            var rows = new List<AdaptiveApprovedSetting>();
            var topology = AdaptiveSettingRecheck.Topology(profile);
            foreach (var fix in approved)
            {
                if (!reviewedIds.Contains(fix.Id) || !plan.Fixes.Any(p => ReferenceEquals(p.Fix, fix) && AutoFixPolicy.IsUnattended(p)))
                    return null;
                if (fix is DisplayMaxHzFix && topology is not null)
                {
                    var displays = profile.Displays.Where(d => (long)d.MaxHzAtCurrentResolution - d.CurrentHz >= 2).Take(2).ToArray();
                    if (displays is not [var display] || !display.HasLocalCompatibleRefreshObservation || display.CompatibleRefreshMaximumHz is not int compatibleMax) return null;
                    rows.Add(new(AdaptiveSettingKind.DisplayRefresh, FixIds.DisplayMaxHz, ChangeType.Display,
                        Targets.DisplayRefresh(display.DeviceName), new(RefreshHz: display.CurrentHz),
                        new(RefreshHz: compatibleMax), "Видеокарты и экраны", display.DeviceName));
                }
                else if (fix is GameModeOnFix && profile.Graphics.GameModeEnabled == false)
                    rows.Add(new(AdaptiveSettingKind.GameMode, FixIds.GameModeOn, ChangeType.Registry,
                        BrainGameModeTarget,
                        new(GameModeEnabled: false), new(GameModeEnabled: true), "Графические настройки Windows"));
                else if (session.BrainReviewOnly && fix is GpuPreferenceDgpuFix &&
                    BrainGpuPreferenceTarget.ReviewPath(profile, session.Goal) is { } exe)
                {
                    var target = Targets.Reg(GpuPreferenceDgpuFix.Key, exe);
                    // The exact missing setting is also checked with Game Mode
                    // immediately before this approval is issued (below).
                    rows.Add(new(AdaptiveSettingKind.SingleGameGpuPreference, FixIds.GpuPrefDgpu,
                        ChangeType.Registry, target, new(GameGpuPreference: AdaptiveGameGpuPreference.Missing),
                        new(GameGpuPreference: AdaptiveGameGpuPreference.HighPerformance), "Игры", GamePath: exe));
                }
                else if (fix is WindowedOptimizationsFix && profile.Graphics is
                    { WindowedOptimizationsEnabled: bool windowed, VrrOptimizationsEnabled: bool vrr } && (!windowed || !vrr) && profile.Os.IsWindows11)
                    rows.Add(new(AdaptiveSettingKind.WindowedOptimizations, FixIds.WindowedOptimizations, ChangeType.Registry,
                        Targets.Reg(GpuPreferenceDgpuFix.Key, WindowedOptimizationsFix.ValueName),
                        new(WindowedOptimizationsEnabled: windowed, VrrOptimizationsEnabled: vrr),
                        new(WindowedOptimizationsEnabled: true, VrrOptimizationsEnabled: true), "Графические настройки Windows"));
                else return null;
            }
            if (session.BrainReviewOnly &&
                (CheckBrainSelectionBeforeConsent(session, approved, reviewedIds, now) != BrainSettingPreflight.Current ||
                 !ReferenceEquals(profile, session.Profile))) return null;
            return new(session, now, profile.CollectedAt, Array.AsReadOnly(rows.ToArray()), topology ?? []);
        }
        catch (Exception) { return null; } // Existing manual flow remains responsible for authorization and reporting.
    }

    // This guard only narrows the existing explicit review path; it does not confer
    // permission or perform a write. Rehydrated sessions have no live custody, and the
    // existing setting recheck receipt is consumed independently after the actual Apply.
    private static bool SameFixOrder(IReadOnlyList<IFix> current, IReadOnlyList<IFix> exact) =>
        current.Count == exact.Count &&
        !exact.Where((fix,index) => !ReferenceEquals(fix,current[index])).Any();

    private bool ValidateBrainDispatch(TuneSession session, IReadOnlyList<IFix> callerFixes,
        IReadOnlyList<IFix> fixes, AdaptiveSettingApproval? approval)
    {
        if (!SameFixOrder(callerFixes, fixes) || !IsLiveBrainSession(session) || !session.MonitoringReviewOnly || session.AutoMode || session.Maximum ||
            session.Stage >= SessionStage.Applied || session.AutomaticApplyPending || session.Outcome == SessionOutcome.RolledBack ||
            session.FailedFixes.Count != 0 || session.AppliedFixIds.Count != 0 ||
            session.Profile is not { } profile || approval is null || !ReferenceEquals(approval.Owner, session) ||
            approval.OwnerId != session.Id || !approval.CreatedAt.EqualsExact(session.CreatedAt) ||
            !ReferenceEquals(approval.OriginalProfile, profile) || approval.BeforeCollectedUtc != profile.CollectedAt ||
            fixes is not { Count: > 0 and <= 2 } || approval.Settings.Count != fixes.Count ||
            fixes.Select(f => f.Id).Distinct(StringComparer.Ordinal).Count() != fixes.Count)
            return false; // No display changes, broad GPU assignment or process actions.
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!AdaptiveSettingRecheck.Fresh(profile.CollectedAt, now) || !AdaptiveSettingRecheck.Fresh(approval.ApprovedAtUtc, now) ||
                approval.ApprovedAtUtc < profile.CollectedAt || approval.BrainDispatchDigest is not { } digest ||
                !digest.AsSpan().SequenceEqual(AdaptiveSettingApproval.DispatchDigest(session)))
                return false;
            var plan = BuildPlan(session);
            foreach (var (fix, setting) in fixes.Zip(approval.Settings))
            {
                if (!plan.Fixes.Any(p => ReferenceEquals(p.Fix, fix) && AutoFixPolicy.IsUnattended(p)) ||
                    setting.FixId != fix.Id) return false;
                if (fix is GameModeOnFix && setting.Kind == AdaptiveSettingKind.GameMode &&
                    setting.Target == BrainGameModeTarget && profile.Graphics.GameModeEnabled == false &&
                    MatchesBrainRegistryValue(setting.Target, StateValue.DWord(0))) continue;
                if (fix is GpuPreferenceDgpuFix && setting.Kind == AdaptiveSettingKind.SingleGameGpuPreference &&
                    BrainGpuPreferenceTarget.ReviewPath(profile, session.Goal) is { } target &&
                    string.Equals(target, setting.GamePath, StringComparison.Ordinal) &&
                    setting.Target == Targets.Reg(GpuPreferenceDgpuFix.Key, target) &&
                    MatchesBrainRegistryValue(setting.Target, StateValue.Missing)) continue;
                return false;
            }
            Store.AssertCanApply(session);
            if (!ReferenceEquals(profile, session.Profile) ||
                !digest.AsSpan().SequenceEqual(AdaptiveSettingApproval.DispatchDigest(session))) return false;
            // Do not admit a newly excluded row, changed stage or expired owner
            // during the final reads. A setting is still checked again by its setter.
            if (!CurrentBrainSelection(session, fixes,
                approval.Settings.Select(s => s.FixId).ToHashSet(StringComparer.Ordinal), DateTimeOffset.UtcNow) ||
                !AdaptiveSettingRecheck.Fresh(approval.ApprovedAtUtc, DateTimeOffset.UtcNow) ||
                !SameFixOrder(callerFixes, fixes) ||
                !fixes.Select(f=>f.Id).SequenceEqual(approval.Settings.Select(s=>s.FixId),StringComparer.Ordinal)) return false;
            return approval.TryBeginBrainDispatch();
        }
        catch (Exception) { return false; }
    }

    private sealed record AdaptiveApplied(AdaptiveApprovedSetting Setting, ChangeRecord Record);

    private bool OwnerMatches(AdaptiveSettingApproval approval, DateTimeOffset appliedAt)
    {
        var s = approval.Owner;
        return s.Id == approval.OwnerId && s.CreatedAt.EqualsExact(approval.CreatedAt) &&
            ReferenceEquals(s.Profile, approval.OriginalProfile) && s.MonitoringReviewOnly && !s.AutoMode && !s.Maximum &&
            !s.AutomaticApplyPending && s.Stage == SessionStage.Applied && s.Outcome != SessionOutcome.RolledBack &&
            !s.RebootRequired && s.FailedFixes.Count == 0 && s.AppliedAt == appliedAt &&
            s.SelectedFixIds.SequenceEqual(approval.Settings.Select(r => r.FixId), StringComparer.Ordinal) &&
            s.AppliedFixIds.Count == approval.Settings.Count && s.AppliedFixIds.ToHashSet(StringComparer.Ordinal).SetEquals(approval.Settings.Select(r => r.FixId));
    }

    private static bool ReceiptValueMatches(AdaptiveApprovedSetting setting, ChangeRecord r)
    {
        if (r.Previous is not { } previous || r.After is not { } after || previous == after) return false;
        return setting.Kind switch
        {
            AdaptiveSettingKind.DisplayRefresh => previous == StateValue.Str(setting.Before.RefreshHz!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) &&
                after == StateValue.Str(setting.Expected.RefreshHz!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            AdaptiveSettingKind.GameMode => previous == StateValue.DWord(0) && after == StateValue.DWord(1),
            AdaptiveSettingKind.SingleGameGpuPreference => previous == StateValue.Missing && after == StateValue.Str("GpuPreference=2;"),
            // Canonical WindowedOptimizationsFix checks and changes the exact two flags without
            // rewriting unrelated settings. Verify the entire exact recorded value at recheck.
            AdaptiveSettingKind.WindowedOptimizations =>
                previous is { Exists: true, Kind: "String", Value.Length: > 0 and <= 65536 } &&
                after is { Exists: true, Kind: "String", Value.Length: > 0 and <= 65536 },
            _ => false,
        };
    }

    private bool ExactBrainOwner(AdaptiveSettingApproval approval)
    {
        var owner = approval.Owner;
        return IsLiveBrainSession(owner) && owner.MonitoringReviewOnly && !owner.AutoMode && !owner.Maximum &&
            owner.Id == approval.OwnerId && owner.CreatedAt.EqualsExact(approval.CreatedAt) &&
            ReferenceEquals(owner.Profile, approval.OriginalProfile) && owner.Profile!.CollectedAt == approval.BeforeCollectedUtc &&
            approval.BrainDispatchDigest is { } digest && digest.AsSpan().SequenceEqual(AdaptiveSettingApproval.DispatchDigest(owner));
    }

    private ChangeRecord? ExactActiveBrainWrite(AdaptiveSettingApproval approval, AdaptiveApprovedSetting setting,
        FixApplyResult row, DateTimeOffset? applied = null)
    {
        if (row.FixId != setting.FixId || row.Outcome != FixOutcome.Applied || row.Unverified.Count != 0 ||
            row.Error is not null || row.Compensation is not null || row.BcdFailure is not null ||
            row.Changes is not [var change] || change.SessionId != approval.OwnerId || change.FixId != setting.FixId ||
            change.Type != setting.Type || change.Target != setting.Target || !SameActiveChange(change, change) ||
            !AdaptiveSettingRecheck.SafeDate(change.Timestamp) || change.Timestamp < approval.ApprovedAtUtc ||
            applied is { } end && change.Timestamp > end || !ReceiptValueMatches(setting, change)) return null;
        return _journal.GetActiveLatest(change.Type, change.Target) is { } saved && SameActiveChange(change, saved)
            ? change : null;
    }

    // Called after each actual backend result, before any subsequent Brain row.
    // Confirm exact row, journal custody and the remaining approved plan. If
    // another setting is about to be written, also observe the completed row's
    // exact current value: a journal receipt alone does not establish that the
    // user or Windows has not changed it since the first readback.
    private bool ExactBrainApplyRow(AdaptiveSettingApproval approval, IReadOnlyList<IFix> fixes, FixApplyResult row)
    {
        var owner = approval.Owner;
        if (!ExactBrainOwner(approval) || !AdaptiveSettingRecheck.Fresh(approval.ApprovedAtUtc, DateTimeOffset.UtcNow) ||
            !AdaptiveSettingRecheck.Fresh(approval.BeforeCollectedUtc, DateTimeOffset.UtcNow) ||
            !owner.AutomaticApplyPending || owner.Stage >= SessionStage.Applied || owner.Outcome == SessionOutcome.RolledBack || owner.FailedFixes.Count != 0 || owner.AppliedFixIds.Count != 0 ||
            approval.Settings.SingleOrDefault(s => s.FixId == row.FixId) is not { } setting ||
            ExactActiveBrainWrite(approval, setting, row) is not { } change ||
            !fixes.Select(f => f.Id).SequenceEqual(approval.Settings.Select(s => s.FixId), StringComparer.Ordinal)) return false;
        // Brain currently admits at most two known registry rows. The last row
        // still uses the existing independent post-apply check; only the earlier
        // one gets a bounded inter-row observation. No rescan, retry, or rollback
        // is performed here. Both snapshots are best effort, not atomic custody.
        if (approval.Settings.Count == 2 && setting == approval.Settings[0] &&
            (setting.Type != ChangeType.Registry || !MatchesBrainRegistryValue(setting.Target, change.After) ||
             ExactActiveBrainWrite(approval, setting, row) is null)) return false;
        Store.AssertCanApply(owner);
        var plan = BuildPlan(owner);
        return fixes.All(f => plan.Fixes.Any(p => ReferenceEquals(p.Fix, f) && AutoFixPolicy.IsUnattended(p))) &&
            ExactBrainOwner(approval) && owner.AutomaticApplyPending &&
            AdaptiveSettingRecheck.Fresh(approval.ApprovedAtUtc, DateTimeOffset.UtcNow) &&
            AdaptiveSettingRecheck.Fresh(approval.BeforeCollectedUtc, DateTimeOffset.UtcNow);
    }

    // For a stopped group, a confirmed earlier row is an apply-time receipt,
    // never an independent verification or current value. Unknown custody loses
    // that credit; a skipped row is unconfirmed, not inferred to have run.
    private HashSet<string> ConfirmedPartialBrainWrites(AdaptiveSettingApproval approval, ApplyReport report, DateTimeOffset applied)
    {
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        var owner = approval.Owner;
        if (!owner.BrainReviewOnly || !report.StoppedForReview || report.RebootRequired || report.UnrecordedReadbackCount != 0 ||
            !ExactBrainOwner(approval) || owner.AutomaticApplyPending || owner.Stage != SessionStage.Applied || owner.RebootRequired ||
            owner.Outcome == SessionOutcome.RolledBack || owner.AppliedAt != applied || !AdaptiveSettingRecheck.SafeDate(applied) ||
            applied < approval.ApprovedAtUtc || report.SessionId != approval.OwnerId || report.Results.Count != approval.Settings.Count ||
            !owner.SelectedFixIds.SequenceEqual(approval.Settings.Select(s => s.FixId), StringComparer.Ordinal) ||
            !report.Results.Select(r => r.FixId).SequenceEqual(approval.Settings.Select(s => s.FixId), StringComparer.Ordinal)) return confirmed;
        Store.AssertCanApply(owner);
        // This is a prefix of successfully applied rows only; once a non-exact
        // or unverified row is encountered, nothing after it is credited.
        foreach (var (setting, row) in approval.Settings.Zip(report.Results))
        {
            if (!owner.AppliedFixIds.Contains(setting.FixId, StringComparer.Ordinal) ||
                ExactActiveBrainWrite(approval, setting, row, applied) is null) break;
            confirmed.Add(setting.FixId);
        }
        Store.AssertCanApply(owner);
        return ExactBrainOwner(approval) && !owner.AutomaticApplyPending ? confirmed : new(StringComparer.Ordinal);
    }

    private AdaptiveApplied[]? QualifyAdaptiveApply(AdaptiveSettingApproval approval, ApplyReport report, DateTimeOffset applied)
    {
        if (!OwnerMatches(approval, applied) || !AdaptiveSettingRecheck.SafeDate(applied) || applied < approval.ApprovedAtUtc ||
            !string.Equals(report.SessionId, approval.OwnerId, StringComparison.Ordinal) || report.RebootRequired ||
            report.RequiresAutomaticReview || report.StoppedForReview || report.Results.Count != approval.Settings.Count)
            return null;
        var result = new List<AdaptiveApplied>();
        foreach (var (setting, row) in approval.Settings.Zip(report.Results))
        {
            if (row.FixId != setting.FixId || row.Outcome != FixOutcome.Applied || row.Unverified.Count != 0 ||
                row.Error is not null || row.Compensation is not null || row.BcdFailure is not null ||
                row.Changes is not [var change] || change.SessionId != approval.OwnerId || change.FixId != setting.FixId ||
                change.Type != setting.Type || change.Target != setting.Target || !SameActiveChange(change, change) ||
                !AdaptiveSettingRecheck.SafeDate(change.Timestamp) || change.Timestamp > applied || !ReceiptValueMatches(setting, change))
                return null;
            result.Add(new(setting, CopyCompareRow(change)));
        }
        return result.Select(r => r.Record.Id).Distinct().Count() == result.Count ? result.ToArray() : null;
    }

    private bool AdaptiveCustody(AdaptiveSettingApproval approval, DateTimeOffset applied, IReadOnlyList<AdaptiveApplied> records)
    {
        if (!OwnerMatches(approval, applied)) return false;
        try
        {
            // The same exact owner/active-record custody already used by rollback, with no writes:
            // a new layer, externally retired row, unresolved store publication or changed owner stops the recheck.
            Store.AssertCanApply(approval.Owner);
            foreach (var row in records)
                if (_journal.GetActiveLatest(row.Record.Type, row.Record.Target) is not { } saved || !SameActiveChange(row.Record, saved))
                    return false;
            return OwnerMatches(approval, applied);
        }
        catch (Exception) { return false; }
    }

    /// <summary>One bounded, independent read-only verification after an actual persisted safe reviewed group.
    /// No new session, action, retry, rollback, profile replacement, or performance trial.</summary>
    public async Task<AdaptiveRecheckReceipt> RecheckAdaptiveSettingsAsync(AdaptiveSettingApproval approval, ApplyReport report,
        Func<CancellationToken, Task<AnalysisResult?>> collect, TimeProvider clock, Func<bool> sameOwner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(collect);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(sameOwner);
        bool warning = !string.IsNullOrWhiteSpace(report.RestorePointWarning);
        AdaptiveSettingCheck Empty(AdaptiveApprovedSetting s, AdaptiveSettingApplyState applyState) =>
            new(s.Kind, s.Before, s.Expected, null, applyState, AdaptiveSettingReadbackState.NotChecked);
        AdaptiveRecheckReceipt Stop(AdaptiveRecheckState state, AdaptiveRecheckReason reason, bool applied = false) =>
            new(state, reason, approval.BeforeCollectedUtc, null,
                approval.Settings.Select(s => Empty(s, applied ? AdaptiveSettingApplyState.ConfirmedWrite : AdaptiveSettingApplyState.Unconfirmed)), warning);

        if (!approval.TryConsume() || !sameOwner()) return Stop(AdaptiveRecheckState.OwnerOrJournalChanged, AdaptiveRecheckReason.OwnerOrJournalChanged);
        if (cancellationToken.IsCancellationRequested) return Stop(AdaptiveRecheckState.RecheckCancelled, AdaptiveRecheckReason.Cancelled);
        var owner = approval.Owner;
        var appliedAt = owner.AppliedAt.GetValueOrDefault();
        AdaptiveApplied[]? records = null;
        try { if (owner.AppliedAt.HasValue) records = QualifyAdaptiveApply(approval, report, appliedAt); }
        catch (Exception) { return Stop(AdaptiveRecheckState.ApplyUnconfirmed, AdaptiveRecheckReason.ApplyReceiptNotConfirmed); }
        if (records is null)
        {
            var reason = report.UnrecordedReadbackCount > 0 ? AdaptiveRecheckReason.ReadbackMarkerUnavailable : AdaptiveRecheckReason.ApplyReceiptNotConfirmed;
            HashSet<string> confirmed;
            try { confirmed = ConfirmedPartialBrainWrites(approval, report, appliedAt); }
            catch (Exception) { confirmed = new(StringComparer.Ordinal); }
            if (cancellationToken.IsCancellationRequested) return Stop(AdaptiveRecheckState.RecheckCancelled, AdaptiveRecheckReason.Cancelled);
            if (!sameOwner()) return Stop(AdaptiveRecheckState.OwnerOrJournalChanged, AdaptiveRecheckReason.OwnerOrJournalChanged);
            return new(AdaptiveRecheckState.ApplyUnconfirmed, reason, approval.BeforeCollectedUtc, null,
                approval.Settings.Select(s => Empty(s, confirmed.Contains(s.FixId) ? AdaptiveSettingApplyState.ConfirmedWrite :
                    report.SessionId == approval.OwnerId && report.Results.Count == approval.Settings.Count &&
                    report.Results.Count(r => r.FixId == s.FixId && r.Outcome == FixOutcome.NothingToChange && r.Changes.Count == 0) == 1
                        ? AdaptiveSettingApplyState.NoWrite : AdaptiveSettingApplyState.Unconfirmed)), warning);
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var worker = Task.Run(async () =>
        {
            var ct = cts.Token;
            ct.ThrowIfCancellationRequested();
            if (!AdaptiveCustody(approval, appliedAt, records))
                return Stop(AdaptiveRecheckState.OwnerOrJournalChanged, AdaptiveRecheckReason.OwnerOrJournalChanged, true);
            var started = clock.GetUtcNow();
            var ticks = clock.GetTimestamp();
            if (!AdaptiveSettingRecheck.SafeDate(started) || started < appliedAt)
                return Stop(AdaptiveRecheckState.RecheckUnavailable, AdaptiveRecheckReason.MissingOrStaleCollector, true);
            ct.ThrowIfCancellationRequested();
            var fresh = await collect(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var collected = clock.GetUtcNow();
            if (!AdaptiveSettingRecheck.WithinReadWindow(approval, fresh, appliedAt, started, collected, clock.GetElapsedTime(ticks)))
                return Stop(AdaptiveRecheckState.RecheckUnavailable, AdaptiveRecheckReason.MissingOrStaleCollector, true);

            var checks = new List<AdaptiveSettingCheck>();
            foreach (var row in records)
            {
                ct.ThrowIfCancellationRequested();
                if (!AdaptiveCustody(approval, appliedAt, records))
                    return Stop(AdaptiveRecheckState.OwnerOrJournalChanged, AdaptiveRecheckReason.OwnerOrJournalChanged, true);
                var setting = row.Setting;
                var value = AdaptiveSettingRecheck.Observed(approval, setting, fresh!);
                AdaptiveSettingReadbackState state = AdaptiveSettingReadbackState.Unavailable;
                if (value is not null)
                {
                    StateValue? explicitValue = null;
                    try { explicitValue = _backends.Get(setting.Type).Read(setting.Target); }
                    catch (Exception) { /* missing/failed exact readback is not a match */ }
                    ct.ThrowIfCancellationRequested();
                    if (explicitValue is not null && AdaptiveSettingRecheck.ExplicitObservedMatches(setting, value, explicitValue))
                    {
                        state = explicitValue == row.Record.After && value == setting.Expected
                            ? AdaptiveSettingReadbackState.Desired : AdaptiveSettingReadbackState.Different;
                        if (setting.Kind == AdaptiveSettingKind.WindowedOptimizations && state != AdaptiveSettingReadbackState.Desired)
                            value = null; // full raw flags record differs or collector conflicts; do not infer its explicit flags
                    }
                    else value = null;
                }
                checks.Add(new(setting.Kind, setting.Before, setting.Expected, value, AdaptiveSettingApplyState.ConfirmedWrite, state));
            }
            ct.ThrowIfCancellationRequested();
            if (!AdaptiveCustody(approval, appliedAt, records))
                return Stop(AdaptiveRecheckState.OwnerOrJournalChanged, AdaptiveRecheckReason.OwnerOrJournalChanged, true);
            var end = clock.GetUtcNow();
            if (!AdaptiveSettingRecheck.WithinReadWindow(approval, fresh, appliedAt, started, end, clock.GetElapsedTime(ticks)))
                return Stop(AdaptiveRecheckState.RecheckUnavailable, AdaptiveRecheckReason.MissingOrStaleCollector, true);
            var stateFinal = checks.All(r => r.ReadbackState == AdaptiveSettingReadbackState.Desired) ? AdaptiveRecheckState.VerifiedSettingsOnly
                : checks.Any(r => r.ReadbackState == AdaptiveSettingReadbackState.Different) ? AdaptiveRecheckState.SettingsDiffer : AdaptiveRecheckState.RecheckUnavailable;
            var reasonFinal = stateFinal == AdaptiveRecheckState.VerifiedSettingsOnly ? AdaptiveRecheckReason.None
                : stateFinal == AdaptiveRecheckState.SettingsDiffer ? AdaptiveRecheckReason.DifferentSetting : AdaptiveRecheckReason.UnknownSetting;
            return new AdaptiveRecheckReceipt(stateFinal, reasonFinal, approval.BeforeCollectedUtc, end, checks, warning);
        }, CancellationToken.None);
        try
        {
            var result = await worker.WaitAsync(AdaptiveSettingRecheck.ReadBudget, clock, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return Stop(AdaptiveRecheckState.RecheckCancelled, AdaptiveRecheckReason.Cancelled, true);
            return sameOwner() ? result : Stop(AdaptiveRecheckState.OwnerOrJournalChanged, AdaptiveRecheckReason.OwnerOrJournalChanged, true);
        }
        catch (TimeoutException) { cts.Cancel(); return Stop(AdaptiveRecheckState.RecheckTimedOut, AdaptiveRecheckReason.TimedOut, true); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        { return Stop(AdaptiveRecheckState.RecheckCancelled, AdaptiveRecheckReason.Cancelled, true); }
        catch (Exception) { return Stop(AdaptiveRecheckState.RecheckUnavailable, AdaptiveRecheckReason.MissingOrStaleCollector, true); }
        finally
        {
            // A blocked collector may finish later. It cannot publish a result or start another readback
            // after cancellation, and no new worker or retry is scheduled.
            _ = worker.ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
