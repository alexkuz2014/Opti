namespace Opti.Workflow.Adaptive;

// Source-only policy for the existing Game Mode / exact single-game GPU correction.
// A receipt is an input contract, NOT authentication, consent or setter authority by itself.
internal enum PassiveOptimizerAction { ExistingGameMode, ExistingSingleGameGpuPreference }
internal enum PassiveOptimizerActionDecision { Withhold, ReviewExistingCorrection, SettingsOnly, KeepObservedBenefit, OfferOwnedRollback }
internal readonly record struct PassiveOptimizerActionEvidence(PassiveOptimizerAction Action,
    bool ExactExistingCatalogRoute, bool ExplicitLocalConsent, bool BaselineIntentPreserved,
    bool FreshCanonicalState, bool OneExactTarget, bool ConflictingAction, bool ProtectedWorkloadKnown,
    bool OriginalStateKnown, bool ExistingChoiceAbsent);

/// <summary>One local, reference-identity comparison for one action. No serialized ID or
/// native evidence authentication. The actual owner must create it before the before-window.</summary>
internal sealed class PassiveOptimizerComparisonScope(object owner,PassiveOptimizerAction action,TimeProvider clock)
{
    internal TimeProvider Clock { get; }=clock;
    internal long Frequency { get; }=clock.TimestampFrequency;
    private int claimed;
    internal bool TryClaim(object expected,PassiveOptimizerAction requested) =>
        ReferenceEquals(owner,expected) && action==requested && Interlocked.Exchange(ref claimed,1)==0;
}

internal readonly record struct PassiveOptimizerEffectEvidence(PassiveOptimizerComparisonScope Scope,int Slots,
    long StartTick,long EndTick,long Frequency,int CadenceMilliseconds,
    bool SameSceneAndPower, bool TargetFramesQualified, bool ProtectedQualityQualified,
    double? P95FrameMs, double? AudioGlitchesPerMinute, double? ProtectedDroppedFramesPerMinute,
    double? InteractiveP95Ms, double? OwnCpuMsPerSecond);
internal readonly record struct PassiveOptimizerActionReadback(PassiveOptimizerComparisonScope Scope,long AppliedAt,
    bool ExactlyOwnedJournal, bool ReadbackMatches, bool OriginalRestorable, bool DriftObserved);
internal sealed class PassiveOptimizerActionTrial
{
    private readonly object owner;
    private readonly PassiveOptimizerAction action;
    private readonly PassiveOptimizerComparisonScope scope;
    private readonly long reviewedAt;
    private readonly PassiveOptimizerEffectEvidence? before;
    private int consumed;
    private PassiveOptimizerActionTrial(object owner,PassiveOptimizerAction action,PassiveOptimizerComparisonScope scope,
        long reviewedAt,PassiveOptimizerEffectEvidence? before)
        => (this.owner,this.action,this.scope,this.reviewedAt,this.before)=(owner,action,scope,reviewedAt,before);
    internal PassiveOptimizerAction Action=>action;

    /// <summary>Review derives from the existing route; one action only, never automatic setter
    /// authority. Caller independently binds actual catalog/owner/consent and holds prior setting.</summary>
    internal static PassiveOptimizerActionTrial? Review(object owner,PassiveOptimizerComparisonScope scope,
        PassiveOptimizerActionEvidence evidence,PassiveOptimizerEffectEvidence? before)
    {
        if (owner is null || scope is null || !Enum.IsDefined(evidence.Action) || !evidence.ExactExistingCatalogRoute ||
            !evidence.ExplicitLocalConsent || !evidence.BaselineIntentPreserved || !evidence.FreshCanonicalState ||
            !evidence.OneExactTarget || evidence.ConflictingAction || !evidence.ProtectedWorkloadKnown ||
            !evidence.OriginalStateKnown || (evidence.Action==PassiveOptimizerAction.ExistingSingleGameGpuPreference && !evidence.ExistingChoiceAbsent) ||
            !scope.TryClaim(owner,evidence.Action))
            return null;
        long now=scope.Clock.GetTimestamp();
        var acceptedBefore=before is { } b && QualifiedWindow(b,scope,now) ? before : null;
        return new(owner,evidence.Action,scope,now,acceptedBefore);
    }

    private static double? Seconds(TimeProvider clock,long start,long end)
    {
        if (end<start || clock.TimestampFrequency<=0) return null;
        try
        {
            _=checked(end-start);
            var elapsed=clock.GetElapsedTime(start,end).TotalSeconds;
            return double.IsFinite(elapsed) && elapsed>=0 ? elapsed:null;
        }
        catch(OverflowException) { return null; }
    }

    private static bool QualifiedWindow(PassiveOptimizerEffectEvidence e,PassiveOptimizerComparisonScope scope,long now)
    {
        if(!ReferenceEquals(e.Scope,scope) || e.Slots is <30 or >720 ||
            scope.Frequency<=0 || scope.Clock.TimestampFrequency!=scope.Frequency || e.Frequency!=scope.Frequency || e.CadenceMilliseconds!=5000 ||
            Seconds(scope.Clock,e.EndTick,now) is not double age || age>10 ||
            Seconds(scope.Clock,e.StartTick,e.EndTick) is not double duration)
            return false;
        // Exact 5s cadence windows: actual first-to-last or bracket may span one extra slot.
        return duration >= (e.Slots-1)*5-1 && duration <= (e.Slots+1)*5+1;
    }

    private static bool Valid(double? value,double max) => value is double d && double.IsFinite(d) && d>=0 && d<=max;
    private static bool ComparableProtected(PassiveOptimizerEffectEvidence e) =>
        e.SameSceneAndPower && e.ProtectedQualityQualified &&
        Valid(e.AudioGlitchesPerMinute,10000) && Valid(e.ProtectedDroppedFramesPerMinute,100000) &&
        Valid(e.InteractiveP95Ms,10000) && Valid(e.OwnCpuMsPerSecond,1000000);

    // One terminal decision, never an actual write/rollback or proof of causation.
    internal PassiveOptimizerActionDecision Resolve(object currentOwner,PassiveOptimizerActionReadback readback,
        PassiveOptimizerEffectEvidence? after)
    {
        if (!ReferenceEquals(currentOwner,owner) || Interlocked.Exchange(ref consumed,1)!=0) return PassiveOptimizerActionDecision.Withhold;
        long now=scope.Clock.GetTimestamp();
        if (!ReferenceEquals(readback.Scope,scope) || scope.Clock.TimestampFrequency!=scope.Frequency ||
            Seconds(scope.Clock,reviewedAt,readback.AppliedAt) is not double applyGap || applyGap>300 || readback.AppliedAt>now ||
            !readback.ExactlyOwnedJournal || !readback.ReadbackMatches || !readback.OriginalRestorable || readback.DriftObserved)
            return PassiveOptimizerActionDecision.Withhold;
        if (before is not { } a || after is not { } b || !QualifiedWindow(b,scope,now) ||
            b.StartTick<=a.EndTick || b.StartTick<=readback.AppliedAt ||
            Seconds(scope.Clock,readback.AppliedAt,b.StartTick) is not double afterGap || afterGap>300 ||
            !ComparableProtected(a) || !ComparableProtected(b) || a.Slots!=b.Slots ||
            a.Frequency!=b.Frequency || a.CadenceMilliseconds!=b.CadenceMilliseconds)
            return PassiveOptimizerActionDecision.SettingsOnly;

        // Never trade loss of essential protected quality for a faster game. Thresholds
        // are experimental noise floors, not guarantees/statistical proof.
        bool harmed = b.AudioGlitchesPerMinute>a.AudioGlitchesPerMinute ||
            b.ProtectedDroppedFramesPerMinute>a.ProtectedDroppedFramesPerMinute ||
            b.InteractiveP95Ms>a.InteractiveP95Ms+Math.Max(2,a.InteractiveP95Ms!.Value*.1) ||
            b.OwnCpuMsPerSecond>a.OwnCpuMsPerSecond+Math.Max(2,a.OwnCpuMsPerSecond!.Value*.1);
        if(harmed) return PassiveOptimizerActionDecision.OfferOwnedRollback;
        if(!a.TargetFramesQualified || !b.TargetFramesQualified || !Valid(a.P95FrameMs,10000) ||
            !Valid(b.P95FrameMs,10000) || a.P95FrameMs<=0 || b.P95FrameMs<=0)
            return PassiveOptimizerActionDecision.SettingsOnly;
        if(b.P95FrameMs>a.P95FrameMs+Math.Max(1,a.P95FrameMs!.Value*.05))
            return PassiveOptimizerActionDecision.OfferOwnedRollback;
        if(a.P95FrameMs-b.P95FrameMs>=Math.Max(1,a.P95FrameMs!.Value*.05))
            return PassiveOptimizerActionDecision.KeepObservedBenefit;
        return PassiveOptimizerActionDecision.SettingsOnly;
    }
}
