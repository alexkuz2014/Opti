using Opti.Workflow.Game;

namespace Opti.Workflow.Stutter.ExperimentalTrial;

/// <summary>Runs a closed, deterministic memory-only scenario. There is no native adapter or activation path.</summary>
public static class ExperimentalTrialDemo
{
    public static TrialDemoReceipt Run(TrialDemoScenario scenario)
    {
        if (!Enum.IsDefined(scenario)) return OfflineTrialRunner.Reject(TrialDemoReason.InvalidFixture);
        var target = new TrialTarget(Fixture: 1, Lifetime: 1);
        var source = scenario switch
        {
            TrialDemoScenario.ImportedReport => TrialSource.ImportedReport,
            TrialDemoScenario.MonitorAll => TrialSource.MonitorAll,
            _ => TrialSource.SyntheticTargeted,
        };
        var context = new TrialContext(source, scenario != TrialDemoScenario.IncompleteEvidence,
            scenario != TrialDemoScenario.ProtectedContext, OwnerVerified: true);
        var backend = new FakeTrialBackend(target, context)
        {
            LoseReadbackAfterApply = scenario == TrialDemoScenario.UnconfirmedReadback,
        };
        var journal = new FakeTrialJournal();
        var clock = new FakeTrialClock();
        // A demo's gate belongs to this invented world only, never blocks or shares an active Windows operation.
        using var runner = new OfflineTrialRunner(backend, journal, new BackgroundActionGate(), clock);
        var review = runner.Review(new(target, SampleId: 1, ObservedAt: clock.Now, Milliseconds: 100, Independent: true, Complete: true), 0.1);
        if (review.Plan is not { } plan) return OfflineTrialRunner.Reject(review.Reason, TrialDemoOutcome.RecommendationOnly);
        var consent = runner.Confirm(plan, explicitlyApproved: scenario != TrialDemoScenario.NoConsent);
        if (consent is null) return OfflineTrialRunner.Reject(TrialDemoReason.ConsentDeclined);
        var started = runner.Begin(consent);
        if (!started.AwaitingComparison) return started.Receipt!;
        if (scenario == TrialDemoScenario.Cancelled) return runner.Stop();
        if (scenario == TrialDemoScenario.ExternalSyntheticChange) backend.Replace(target, TrialValue.Temporary);
        clock.Advance(TimeSpan.FromSeconds(1));
        var after = new TrialAfter(runner.ActiveId!.Value, target, SampleId: 2, ObservedAt: clock.Now,
            Milliseconds: scenario == TrialDemoScenario.NoSyntheticImprovement ? 100 : 75,
            Independent: true, Complete: true, SameScenario: true, NoRegression: true);
        return runner.Complete(after);
    }
}
