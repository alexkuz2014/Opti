using System.Reflection;
using System.Text.Json;
using Opti.Workflow.Game;
using Opti.Workflow.Stutter.ExperimentalTrial;

namespace Opti.Tests;

public sealed class ExperimentalTrialTests
{
    private static readonly TrialTarget Target = new(7, 42);
    private static readonly TrialContext Safe = new(TrialSource.SyntheticTargeted, true, true, true);

    private sealed class Fixture : IDisposable
    {
        internal readonly FakeTrialBackend Backend;
        internal readonly FakeTrialJournal Journal = new();
        internal readonly FakeTrialClock Clock = new();
        internal readonly BackgroundActionGate Gate;
        internal readonly OfflineTrialRunner Runner;
        internal Fixture(TrialContext? context = null, BackgroundActionGate? gate = null)
        {
            Gate = gate ?? new();
            Backend = new(Target, context ?? Safe);
            Runner = new(Backend, Journal, Gate, Clock);
        }
        internal TrialBaseline Baseline => new(Target, 1, Clock.Now, 100, true, true);
        internal OfflineTrialPlan Plan() => Assert.IsType<OfflineTrialPlan>(Runner.Review(Baseline, 0.1).Plan);
        internal OfflineTrialConsent Approve() => Assert.IsType<OfflineTrialConsent>(Runner.Confirm(Plan(), true));
        internal void Start()
        {
            var started = Runner.Begin(Approve());
            Assert.True(started.AwaitingComparison);
            Assert.Null(started.Receipt);
            Assert.True(Gate.IsHeld);
            Assert.Equal(TrialValue.Temporary, Backend.Read()!.Value.Value);
        }
        internal TrialAfter After(double ms = 75)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            return new(Runner.ActiveId!.Value, Target, 2, Clock.Now, ms, true, true, true, true);
        }
        internal void NoTrialOperations()
        {
            Assert.Equal(0, Journal.AppendAttempts);
            Assert.Equal(0, Journal.MarkAttempts);
            Assert.Equal(0, Journal.RetireAttempts);
            Assert.Equal(0, Backend.ApplyAttempts);
            Assert.Equal(0, Backend.RestoreAttempts);
        }
        internal void Restored(TrialDemoReceipt receipt)
        {
            Assert.True(receipt.IntentConfirmed);
            Assert.True(receipt.RollbackReadbackVerified);
            Assert.True(receipt.JournalRetired);
            Assert.Equal(TrialValue.Original, Backend.Read()!.Value.Value);
            Assert.Null(Backend.Read()!.Value.Owner);
            Assert.False(Gate.IsHeld);
            Assert.True(Journal.Read().CanStart);
            Assert.Equal(1, Backend.ApplyAttempts);
            Assert.Equal(1, Backend.RestoreAttempts);
        }
        public void Dispose() => Runner.Dispose();
    }

    [Theory]
    [InlineData(TrialDemoScenario.VerifiedSyntheticImprovement, TrialDemoOutcome.TrialEffectObservedAndReverted, TrialDemoComparison.HypotheticalImprovement, true)]
    [InlineData(TrialDemoScenario.NoSyntheticImprovement, TrialDemoOutcome.TrialReverted, TrialDemoComparison.NoVerifiedImprovement, true)]
    [InlineData(TrialDemoScenario.Cancelled, TrialDemoOutcome.TrialReverted, TrialDemoComparison.NotRun, true)]
    [InlineData(TrialDemoScenario.IncompleteEvidence, TrialDemoOutcome.RecommendationOnly, TrialDemoComparison.NotRun, false)]
    [InlineData(TrialDemoScenario.ImportedReport, TrialDemoOutcome.RecommendationOnly, TrialDemoComparison.NotRun, false)]
    [InlineData(TrialDemoScenario.MonitorAll, TrialDemoOutcome.RecommendationOnly, TrialDemoComparison.NotRun, false)]
    [InlineData(TrialDemoScenario.ProtectedContext, TrialDemoOutcome.RecommendationOnly, TrialDemoComparison.NotRun, false)]
    [InlineData(TrialDemoScenario.NoConsent, TrialDemoOutcome.NoAction, TrialDemoComparison.NotRun, false)]
    [InlineData(TrialDemoScenario.ExternalSyntheticChange, TrialDemoOutcome.RecoveryReviewRequired, TrialDemoComparison.NotRun, false)]
    [InlineData(TrialDemoScenario.UnconfirmedReadback, TrialDemoOutcome.RecoveryReviewRequired, TrialDemoComparison.NotRun, false)]
    public void PublicFacadeIsSyntheticAndNeverRetainsAnyTrial(TrialDemoScenario scenario, TrialDemoOutcome outcome,
        TrialDemoComparison comparison, bool restored)
    {
        var receipt = ExperimentalTrialDemo.Run(scenario);
        Assert.Equal(outcome, receipt.Outcome);
        Assert.Equal(comparison, receipt.Comparison);
        Assert.Equal(restored, receipt.RollbackReadbackVerified);
        Assert.Equal(restored, receipt.JournalRetired);
        Assert.True(receipt.IsSimulated);
        Assert.False(receipt.IsNativeEvidence);
        Assert.False(receipt.IsComparable);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(receipt));
        Assert.Equal(new[] { "ApplyReadbackVerified", "Comparison", "IntentConfirmed", "IsComparable", "IsNativeEvidence",
            "IsSimulated", "JournalRetired", "Outcome", "Reason", "RollbackReadbackVerified" },
            json.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DefaultOrUnknownPublicScenarioNeverStartsTrial()
    {
        var receipt = ExperimentalTrialDemo.Run(default);
        Assert.Equal(TrialDemoOutcome.NoAction, receipt.Outcome);
        Assert.Equal(TrialDemoReason.InvalidFixture, receipt.Reason);
        Assert.False(receipt.IntentConfirmed);
    }

    [Theory]
    [InlineData("imported", TrialDemoReason.UnsupportedSource)]
    [InlineData("monitorall", TrialDemoReason.UnsupportedSource)]
    [InlineData("unknown", TrialDemoReason.UnsupportedSource)]
    [InlineData("native", TrialDemoReason.UnsupportedSource)]
    [InlineData("partial", TrialDemoReason.IncompleteEvidence)]
    [InlineData("protected", TrialDemoReason.ProtectedContext)]
    [InlineData("owner", TrialDemoReason.OwnershipUnconfirmed)]
    public void UnsafeContextNeverReachesIntentOrWrite(string problem, TrialDemoReason reason)
    {
        var context = problem switch
        {
            "imported" => Safe with { Source = TrialSource.ImportedReport },
            "monitorall" => Safe with { Source = TrialSource.MonitorAll },
            "unknown" => Safe with { Source = TrialSource.Unknown },
            "native" => Safe with { Source = TrialSource.NativeUnspecified },
            "partial" => Safe with { Complete = false },
            "protected" => Safe with { Eligible = false },
            _ => Safe with { OwnerVerified = false },
        };
        using var f = new Fixture(context);
        var review = f.Runner.Review(f.Baseline, 0.1);
        Assert.Null(review.Plan);
        Assert.Equal(reason, review.Reason);
        Assert.Equal(TrialDemoOutcome.NoAction, f.Runner.Begin(null).Receipt!.Outcome);
        f.NoTrialOperations();
        Assert.Equal(0, f.Backend.Reads);
    }

    [Fact]
    public void DeclineAndExpiredOrReplacedApprovalCannotBeReused()
    {
        using var f = new Fixture();
        var plan = f.Plan();
        Assert.Null(f.Runner.Confirm(plan, false));
        Assert.Null(f.Runner.Confirm(plan, true));
        var approved = f.Approve();
        f.Clock.Advance(OfflineTrialRunner.ConsentLifetime);
        Assert.Equal(TrialDemoReason.ConsentExpired, f.Runner.Begin(approved).Receipt!.Reason);
        Assert.Equal(TrialDemoReason.ConsentNotCurrent, f.Runner.Begin(approved).Receipt!.Reason);
        var old = f.Approve();
        var replacement = f.Approve();
        Assert.Equal(TrialDemoReason.ConsentNotCurrent, f.Runner.Begin(old).Receipt!.Reason);
        Assert.Equal(TrialDemoReason.Cancelled, f.Runner.Begin(replacement, new CancellationToken(true)).Receipt!.Reason);
        f.NoTrialOperations();
    }

    [Theory]
    [InlineData("stale-lifetime")]
    [InlineData("other-policy")]
    [InlineData("unknown-state")]
    [InlineData("owner-unverified")]
    [InlineData("partial")]
    public void RecheckAfterConsentNeverUsesStaleSelection(string change)
    {
        using var f = new Fixture();
        var approved = f.Approve();
        if (change == "stale-lifetime") f.Backend.Replace(Target with { Lifetime = 43 }, TrialValue.Original);
        if (change == "other-policy") f.Backend.Replace(Target, TrialValue.Temporary);
        if (change == "unknown-state") f.Backend.Readable = false;
        if (change == "owner-unverified") f.Backend.Context = Safe with { OwnerVerified = false };
        if (change == "partial") f.Backend.Context = Safe with { Complete = false };
        Assert.False(f.Runner.Begin(approved).AwaitingComparison);
        f.NoTrialOperations();
    }

    [Fact]
    public void ForeignGateAndOutstandingIntentDenyANewAttempt()
    {
        using var f = new Fixture();
        var approved = f.Approve();
        using (var competing = f.Gate.TryAcquire())
        {
            Assert.NotNull(competing);
            Assert.Equal(TrialDemoReason.Busy, f.Runner.Begin(approved).Receipt!.Reason);
            f.NoTrialOperations();
        }
        Assert.Equal(TrialDemoReason.ConsentNotCurrent, f.Runner.Begin(approved).Receipt!.Reason);
        f.Journal.Readable = false;
        Assert.Null(f.Runner.Review(f.Baseline, 0.1).Plan);
        f.NoTrialOperations();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalMustConfirmIntentBeforeAttempt(bool losesAcknowledgement)
    {
        using var f = new Fixture();
        var approved = f.Approve();
        f.Journal.AllowAppend = losesAcknowledgement;
        f.Journal.LoseAppendAcknowledgement = losesAcknowledgement;
        var receipt = f.Runner.Begin(approved).Receipt!;
        Assert.Equal(TrialDemoOutcome.RecoveryReviewRequired, receipt.Outcome);
        Assert.False(receipt.IntentConfirmed);
        Assert.Equal(1, f.Journal.AppendAttempts);
        Assert.Equal(0, f.Backend.ApplyAttempts);
        Assert.Equal(0, f.Backend.RestoreAttempts);
        Assert.False(f.Gate.IsHeld);
        Assert.Equal(!losesAcknowledgement, f.Journal.Read().CanStart);
    }

    [Fact]
    public void IndependentSyntheticEffectAndBothReceiptsAreKeptSeparate()
    {
        using var f = new Fixture();
        f.Start();
        Assert.Equal(1, f.Journal.MarkAttempts);
        Assert.True(f.Journal.Read().Row!.ApplyReadback);
        var receipt = f.Runner.Complete(f.After());
        Assert.Equal(TrialDemoOutcome.TrialEffectObservedAndReverted, receipt.Outcome);
        Assert.True(receipt.ApplyReadbackVerified);
        Assert.Equal(TrialDemoComparison.HypotheticalImprovement, receipt.Comparison);
        f.Restored(receipt);
        Assert.Equal(TrialDemoReason.TrialNotActive, f.Runner.Complete(default).Reason);
        Assert.Equal(1, f.Backend.RestoreAttempts);
    }

    [Theory]
    [InlineData("same-sample")]
    [InlineData("same-time")]
    [InlineData("different-target")]
    [InlineData("different-trial")]
    [InlineData("partial")]
    [InlineData("not-independent")]
    [InlineData("different-scene")]
    [InlineData("unknown-metric")]
    public void UnusableComparisonNeverConfirmsEffectAndRestoresOwnedValue(string defect)
    {
        using var f = new Fixture();
        f.Start();
        var after = f.After();
        after = defect switch
        {
            "same-sample" => after with { SampleId = 1 },
            "same-time" => after with { ObservedAt = 1 },
            "different-target" => after with { Target = Target with { Lifetime = 43 } },
            "different-trial" => after with { TrialId = Guid.Empty },
            "partial" => after with { Complete = false },
            "not-independent" => after with { Independent = false },
            "different-scene" => after with { SameScenario = false },
            _ => after with { Milliseconds = double.NaN },
        };
        var receipt = f.Runner.Complete(after);
        Assert.Equal(TrialDemoOutcome.TrialReverted, receipt.Outcome);
        Assert.Equal(TrialDemoComparison.Insufficient, receipt.Comparison);
        f.Restored(receipt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TimeoutAndCancellationRestoreWithoutComparing(bool timeout)
    {
        using var f = new Fixture();
        f.Start();
        if (timeout) f.Clock.Advance(OfflineTrialRunner.TrialLifetime);
        var receipt = f.Runner.Complete(f.After(), new CancellationToken(!timeout));
        Assert.Equal(timeout ? TrialDemoReason.TimedOut : TrialDemoReason.Cancelled, receipt.Reason);
        Assert.Equal(TrialDemoComparison.NotRun, receipt.Comparison);
        f.Restored(receipt);
    }

    [Theory]
    [InlineData("replaced-lifetime")]
    [InlineData("same-value-new-owner")]
    [InlineData("external-original")]
    [InlineData("lost-owner")]
    [InlineData("journal-missing")]
    public void UnresolvedCustodyNeverRestoresAnotherOwnersStateOrRetries(string change)
    {
        using var f = new Fixture();
        f.Start();
        if (change == "replaced-lifetime") f.Backend.Replace(Target with { Lifetime = 43 }, TrialValue.Temporary);
        if (change == "same-value-new-owner") f.Backend.Replace(Target, TrialValue.Temporary);
        if (change == "external-original") f.Backend.Replace(Target, TrialValue.Original);
        if (change == "lost-owner") f.Backend.Context = Safe with { OwnerVerified = false };
        if (change == "journal-missing") f.Journal.Readable = false;
        var external = f.Backend.Read();
        var receipt = f.Runner.Complete(f.After());
        Assert.Equal(TrialDemoOutcome.RecoveryReviewRequired, receipt.Outcome);
        Assert.False(receipt.RollbackReadbackVerified);
        Assert.False(receipt.JournalRetired);
        Assert.Equal(external, f.Backend.Read());
        Assert.Equal(0, f.Backend.RestoreAttempts);
        Assert.False(f.Gate.IsHeld);
        f.Runner.Stop();
        Assert.Null(f.Runner.Review(f.Baseline, 0.1).Plan);
        Assert.Equal(1, f.Backend.ApplyAttempts);
        Assert.Equal(0, f.Backend.RestoreAttempts);
    }

    [Fact]
    public void ApplyReadbackUnknownBlocksFurtherTrialAndBlindRestore()
    {
        using var f = new Fixture();
        f.Backend.LoseReadbackAfterApply = true;
        var receipt = f.Runner.Begin(f.Approve()).Receipt!;
        Assert.Equal(TrialDemoOutcome.RecoveryReviewRequired, receipt.Outcome);
        Assert.True(receipt.IntentConfirmed);
        Assert.False(receipt.ApplyReadbackVerified);
        Assert.False(receipt.JournalRetired);
        Assert.Equal(0, f.Backend.RestoreAttempts);
        f.Backend.Readable = true;
        Assert.Null(f.Runner.Review(f.Baseline, 0.1).Plan);
        f.Runner.Stop();
        Assert.Equal(0, f.Backend.RestoreAttempts);
    }

    [Fact]
    public void UnrecordedApplicationReadbackRestoresOnlyExactKnownIntentButDoesNotCompare()
    {
        using var f = new Fixture();
        f.Journal.AllowMarkApplied = false;
        var receipt = f.Runner.Begin(f.Approve()).Receipt!;
        Assert.Equal(TrialDemoReason.JournalUnconfirmed, receipt.Reason);
        Assert.True(receipt.ApplyReadbackVerified);
        Assert.Equal(TrialDemoComparison.NotRun, receipt.Comparison);
        f.Restored(receipt);
    }

    [Theory]
    [InlineData("no-effect")]
    [InlineData("readback-lost")]
    [InlineData("journal-retirement-lost")]
    public void RestoreVerificationIsSeparateAndFailureStopsFurtherWrites(string fault)
    {
        using var f = new Fixture();
        f.Start();
        if (fault == "no-effect") f.Backend.RestoreBehavior = FakeWriteBehavior.AcceptedWithoutChange;
        if (fault == "readback-lost") f.Backend.LoseReadbackAfterRestore = true;
        if (fault == "journal-retirement-lost") f.Journal.AllowRetire = false;
        var receipt = f.Runner.Complete(f.After());
        Assert.Equal(TrialDemoOutcome.RecoveryReviewRequired, receipt.Outcome);
        Assert.Equal(fault == "journal-retirement-lost", receipt.RollbackReadbackVerified);
        Assert.False(receipt.JournalRetired);
        Assert.Equal(1, f.Backend.RestoreAttempts);
        f.Runner.Stop();
        Assert.Equal(1, f.Backend.RestoreAttempts);
        Assert.Null(f.Runner.Review(f.Baseline, 0.1).Plan);
    }
    [Fact]
    public void PublicSurfaceCannotAcceptBackendsTargetsReportsOrMeasurementActions()
    {
        var entry = typeof(ExperimentalTrialDemo);
        var exported = entry.Assembly.GetExportedTypes().Where(t => t.Namespace == entry.Namespace).Select(t => t.Name);
        Assert.Equal(new[] { "ExperimentalTrialDemo", "TrialDemoComparison", "TrialDemoOutcome", "TrialDemoReason",
            "TrialDemoReceipt", "TrialDemoScenario" }, exported.Order(StringComparer.Ordinal));
        var method = Assert.Single(entry.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Equal("Run", method.Name);
        Assert.Equal(typeof(TrialDemoReceipt), method.ReturnType);
        Assert.Equal(typeof(TrialDemoScenario), Assert.Single(method.GetParameters()).ParameterType);
    }

    [Fact]
    public void APlanOrConsentCopyCannotStandInForTheOneReviewedInstance()
    {
        using var f = new Fixture();
        var plan = f.Plan();
        Assert.Null(f.Runner.Confirm(plan with { }, true));
        var approved = Assert.IsType<OfflineTrialConsent>(f.Runner.Confirm(plan, true));
        Assert.Equal(TrialDemoReason.ConsentNotCurrent, f.Runner.Begin(approved with { }).Receipt!.Reason);
        f.NoTrialOperations();
    }

    [Fact]
    public void OldBaselineOrInvalidMetricCannotCreateReview()
    {
        using var f = new Fixture();
        var original = f.Baseline;
        f.Clock.Advance(OfflineTrialRunner.ReviewLifetime);
        Assert.Equal(TrialDemoReason.IncompleteEvidence, f.Runner.Review(original, 0.1).Reason);
        Assert.Null(f.Runner.Review(f.Baseline with { Milliseconds = double.PositiveInfinity }, 0.1).Plan);
        Assert.Null(f.Runner.Review(f.Baseline, double.NaN).Plan);
        f.NoTrialOperations();
    }

    [Fact]
    public void CompetingRunnerCannotReviewWhileTheSameSimulatedLeaseIsHeld()
    {
        using var f = new Fixture();
        using var other = new Fixture(gate: f.Gate);
        var approval = other.Approve();
        f.Start();
        Assert.Equal(TrialDemoReason.Busy, other.Runner.Begin(approval).Receipt!.Reason);
        Assert.Equal(TrialDemoReason.Busy, other.Runner.Review(other.Baseline, 0.1).Reason);
        other.NoTrialOperations();
        f.Restored(f.Runner.Stop());
    }

    [Fact]
    public void ExplicitRefusalClosesOnlyTheConfirmedUnusedIntent()
    {
        using var f = new Fixture();
        f.Backend.ApplyBehavior = FakeWriteBehavior.Refused;
        var receipt = f.Runner.Begin(f.Approve()).Receipt!;
        Assert.Equal(TrialDemoOutcome.NoAction, receipt.Outcome);
        Assert.Equal(TrialDemoReason.ApplyRefused, receipt.Reason);
        Assert.True(receipt.IntentConfirmed);
        Assert.True(receipt.JournalRetired);
        Assert.False(receipt.ApplyReadbackVerified);
        Assert.Equal(0, f.Backend.RestoreAttempts);
        Assert.Equal(TrialValue.Original, f.Backend.Read()!.Value.Value);
    }

    [Fact]
    public void UncertainApplyAcknowledgementCanOnlyRestoreAnIndependentlyObservedOwnedValue()
    {
        using var f = new Fixture();
        f.Backend.ApplyBehavior = FakeWriteBehavior.Unconfirmed;
        var receipt = f.Runner.Begin(f.Approve()).Receipt!;
        Assert.Equal(TrialDemoReason.ApplyUnconfirmed, receipt.Reason);
        Assert.True(receipt.ApplyReadbackVerified);
        Assert.Equal(TrialDemoComparison.NotRun, receipt.Comparison);
        Assert.Equal(0, f.Journal.MarkAttempts);
        f.Restored(receipt);
    }

    [Fact]
    public void ChangedEligibilityEndsTrialButDoesNotPreventExactOwnedRestore()
    {
        using var f = new Fixture();
        f.Start();
        f.Backend.Context = Safe with { Eligible = false };
        var receipt = f.Runner.Complete(f.After());
        Assert.Equal(TrialDemoReason.SnapshotChanged, receipt.Reason);
        Assert.Equal(TrialDemoComparison.Insufficient, receipt.Comparison);
        f.Restored(receipt);
    }

    [Fact]
    public void AnotherMetricRegressionCannotBePresentedAsConfirmedImprovement()
    {
        using var f = new Fixture();
        f.Start();
        var receipt = f.Runner.Complete(f.After() with { NoRegression = false });
        Assert.Equal(TrialDemoComparison.NoVerifiedImprovement, receipt.Comparison);
        Assert.Equal(TrialDemoOutcome.TrialReverted, receipt.Outcome);
        f.Restored(receipt);
    }
}
