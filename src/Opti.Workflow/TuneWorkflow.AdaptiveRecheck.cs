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

public sealed partial class TuneWorkflow
{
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
                        Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled"),
                        new(GameModeEnabled: false), new(GameModeEnabled: true), "Графические настройки Windows"));
                else if (session.BrainReviewOnly && fix is GpuPreferenceDgpuFix &&
                    BrainGpuPreferenceTarget.ReviewPath(profile, session.Goal) is { } exe)
                {
                    var target = Targets.Reg(GpuPreferenceDgpuFix.Key, exe);
                    // The launcher scan cannot attest absence: an opaque preference is
                    // deliberately preserved. Require an actual exact read before approval is issued.
                    if (_backends.Get(ChangeType.Registry).Read(target) != StateValue.Missing) return null;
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
            return new(session, now, profile.CollectedAt, Array.AsReadOnly(rows.ToArray()), topology ?? []);
        }
        catch (Exception) { return null; } // Existing manual flow remains responsible for authorization and reporting.
    }

    // This guard only narrows the existing explicit review path; it does not confer
    // permission or perform a write. Rehydrated sessions have no live custody, and the
    // existing setting recheck receipt is consumed independently after the actual Apply.
    private bool ValidateBrainDispatch(TuneSession session, IReadOnlyList<IFix> fixes, AdaptiveSettingApproval? approval)
    {
        if (!IsLiveBrainSession(session) || !session.MonitoringReviewOnly || session.AutoMode || session.Maximum ||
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
                    profile.Graphics.GameModeEnabled == false) continue;
                if (fix is GpuPreferenceDgpuFix && setting.Kind == AdaptiveSettingKind.SingleGameGpuPreference &&
                    BrainGpuPreferenceTarget.ReviewPath(profile, session.Goal) is { } target &&
                    string.Equals(target, setting.GamePath, StringComparison.Ordinal) &&
                    setting.Target == Targets.Reg(GpuPreferenceDgpuFix.Key, target) &&
                    _backends.Get(ChangeType.Registry).Read(setting.Target) == StateValue.Missing) continue;
                return false;
            }
            Store.AssertCanApply(session);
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
            return new(AdaptiveRecheckState.ApplyUnconfirmed, reason, approval.BeforeCollectedUtc, null,
                approval.Settings.Select(s => Empty(s, report.SessionId == approval.OwnerId &&
                    report.Results.Count == approval.Settings.Count &&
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
