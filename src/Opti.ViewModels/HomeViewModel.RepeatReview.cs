using System.Security.Cryptography;
using System.Text;
using Opti.Core.Json;
using Opti.Core.Strategy;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class HomeViewModel
{
    // Repeat observation is always available, but a separate new review may be
    // published only on explicit consent and exact settled saved-owner custody.
    // These are local read-only checks, not a setting write or permission to apply.
    private SettledRepeatReview? _repeatReview;

    private bool CanOfferSettledRepeat(TuneSession? owner)
    {
        if (owner is null || RequiresAttentionForNewPlan || Main.QuickMonitor.HasReviewPlan ||
            ActiveChangesText is not null || !SettledRepeatOwner(owner)) return false;
        return true;
    }

    private static bool SettledRepeatOwner(TuneSession s)
    {
        if (s.AutomaticApplyPending || s.AutoMode || s.Maximum || s.ResumeSuppressedByRollback ||
            s.Outcome is SessionOutcome.RolledBack or SessionOutcome.Worse || s.FailedFixes is not { Count:0 } ||
            s.PostReboot is { Healthy:false } || (s.RebootRequired && s.PostReboot is not { Healthy:true }) ||
            s.AbTests is null || s.AbTests.Any(a=>a.Phase!=AbPhase.Decided) ||
            s.Notes is null || s.Notes.Any(n=>n.StartsWith("Откат ",StringComparison.Ordinal))) return false;
        // A saved read-only analysis (including Brain with no surviving live review)
        // is settled for this purpose only if it never entered a chosen/action/AB path.
        if (s.Stage==SessionStage.Analyzed)
            return s.Profile is not null && s.Outcome==SessionOutcome.Unknown && !s.RebootRequired && s.AppliedAt is null &&
                s.AppliedFixIds is { Count:0 } && s.SelectedFixIds is { Count:0 } && s.FixOptions is { Count:0 } &&
                s.Before is { Count:0 } && s.After is { Count:0 } && s.AbTests.Count==0 && s.AutoFixIds is null;
        return s.Stage is SessionStage.Closed or SessionStage.Compared &&
            s.Outcome is SessionOutcome.Improved or SessionOutcome.NoEffect;
    }

    private sealed class SettledRepeatReview(TuneSession owner, long epoch, UserGoal goal, IMonitoringService source,
        TimeProvider clock, byte[] ownerDigest, byte[] historyDigest, byte[] journalDigest)
    {
        internal TuneSession Owner { get; }=owner;
        internal long Epoch { get; }=epoch;
        internal UserGoal Goal { get; }=goal;
        internal IMonitoringService Source { get; }=source;
        internal TimeProvider Clock { get; }=clock;
        internal byte[] OwnerDigest { get; }=ownerDigest;
        internal byte[] HistoryDigest { get; }=historyDigest;
        internal byte[] JournalDigest { get; }=journalDigest;
        internal bool Retired { get; private set; }
        internal void Retire()=>Retired=true;
    }

    private static byte[] RepeatDigest<T>(T value)=>SHA256.HashData(Encoding.UTF8.GetBytes(OptiJson.Serialize(value)));

    private (byte[] Owner,byte[] History,byte[] Journal)? ReadRepeatCustody(TuneSession owner)
    {
        try
        {
            var store=Main.Services.Workflow.Store;
            // Validates exact persisted original owner bytes, no unfinished publication,
            // complete saved history and its observed file identities. Not atomic across
            // files and journal: a later check must still agree before plan publication.
            var history=store.ReadCompleteHistoricalOwners(owner);
            if (history.Count>1024 || history.Any(s=>s.AutomaticApplyPending || s.Stage==SessionStage.AwaitingReboot ||
                (s.RebootRequired && s.PostReboot is not { Healthy:true }) ||
                s.AbTests.Any(a=>a.Phase!=AbPhase.Decided) ||
                (s.Stage!=SessionStage.Closed && s.Stage!=SessionStage.Compared && (s.AutoMode || s.FailedFixes.Count>0)))) return null;
            var persisted=history.Single(s=>s.Id==owner.Id && s.CreatedAt.EqualsExact(owner.CreatedAt));
            var ownerDigest=RepeatDigest(owner);
            if (!ownerDigest.AsSpan().SequenceEqual(RepeatDigest(persisted))) return null;
            // Hash every fully loaded owner, not a subset of its mutable fields.
            // Across checkpoints this is canonical serialized equivalence, not an atomic
            // raw-file/directory CAS. Only a fixed digest remains in the local permit.
            var historyDigest=RepeatDigest(history.OrderBy(s=>s.Id,StringComparer.Ordinal).Select(s=>new
                { s.Id,Digest=Convert.ToHexString(RepeatDigest(s)) }).ToArray());
            var journal=Main.Services.Journal.GetAll();
            if (journal.Count>4096 || journal.Any(r=>r is null || r.Id<=0 || !r.RolledBack ||
                !Enum.IsDefined(r.Type) || string.IsNullOrEmpty(r.SessionId) || string.IsNullOrEmpty(r.FixId) ||
                string.IsNullOrEmpty(r.Target) || r.Before is null || r.After is null) ||
                journal.Select(r=>r.Id).Distinct().Count()!=journal.Count) return null;
            var journalDigest=RepeatDigest(journal.OrderBy(r=>r.Id).ToArray());
            store.AssertCanApply(owner); // exact owner read bracket; no writes
            return (ownerDigest,historyDigest,journalDigest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
            NullReferenceException or System.Text.Json.JsonException or NotSupportedException or OverflowException) { return null; }
    }

    private SettledRepeatReview? CaptureRepeatReview(PrimaryActionCard card)
    {
        if (card.Owner is not { } owner || !ReferenceEquals(Main.Session,owner) || card.PageEpoch!=_homePageEpoch ||
            !CanOfferSettledRepeat(owner) || Main.Services.SystemMonitoring is not { } source) return null;
        var goal=Main.SelectedGoal;
        var clock=Main.Services.MonitoringClock;
        if (ReadRepeatCustody(owner) is not { } custody) return null;
        var receipt=new SettledRepeatReview(owner,card.PageEpoch,goal,source,clock,custody.Owner,custody.History,custody.Journal);
        return RepeatContextCurrent(receipt)?receipt:null;
    }

    private bool RepeatContextCurrent(SettledRepeatReview receipt)
    {
        if (receipt.Retired || receipt.Epoch!=_homePageEpoch || !ReferenceEquals(Main.CurrentPage,this) ||
            !ReferenceEquals(Main.Session,receipt.Owner) || Main.SelectedGoal!=receipt.Goal ||
            !ReferenceEquals(Main.Services.SystemMonitoring,receipt.Source) || !ReferenceEquals(Main.Services.MonitoringClock,receipt.Clock) ||
            RequiresAttentionForNewPlan || !SettledRepeatOwner(receipt.Owner))
        { receipt.Retire();return false; }
        return true;
    }

    // Reentrant observable owner/page changes are sticky, even if a callback restores
    // the same reference. No subscription survives this explicitly requested run.
    private void ObserveRepeatContext(object? sender,System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_repeatReview is { } receipt) _=RepeatContextCurrent(receipt);
    }

    internal bool RepeatConsentContextCurrent() => _repeatReview is { } receipt && RepeatContextCurrent(receipt);

    private bool RepeatPlanCustodyCurrent(TuneSession? expectedOwner)
    {
        if (_repeatReview is not { } receipt) return true;
        try
        {
            if (ReferenceEquals(expectedOwner,receipt.Owner) && RepeatContextCurrent(receipt) &&
                ReadRepeatCustody(receipt.Owner) is { } current && RepeatContextCurrent(receipt) &&
                current.Owner.AsSpan().SequenceEqual(receipt.OwnerDigest) && current.History.AsSpan().SequenceEqual(receipt.HistoryDigest) &&
                current.Journal.AsSpan().SequenceEqual(receipt.JournalDigest)) return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException) { }
        receipt.Retire();
        Main.QuickMonitor.RetireSettledRepeatPlan();
        return false;
    }
}
