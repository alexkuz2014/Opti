using System.Text.Json;
using Opti.Workflow.Stutter.ExperimentalTrial;

namespace Opti.Cli;

internal static class AntiStutterTrialDemoCommand
{
    public static int Run(string[] args)
    {
        TrialDemoScenario? scenario = args.Length == 2 ? args[1] switch
        {
            "improved" => TrialDemoScenario.VerifiedSyntheticImprovement,
            "unchanged" => TrialDemoScenario.NoSyntheticImprovement,
            "incomplete" => TrialDemoScenario.IncompleteEvidence,
            "conflict" => TrialDemoScenario.ExternalSyntheticChange,
            "cancelled" => TrialDemoScenario.Cancelled,
            _ => null,
        } : null;
        if (scenario is null)
        {
            Console.Error.WriteLine("Использование: opti-cli stutter-trial-demo <improved|unchanged|incomplete|conflict|cancelled>. Только симуляция.");
            return 2;
        }
        var receipt = ExperimentalTrialDemo.Run(scenario.Value);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            scenario = args[1], simulated = receipt.IsSimulated, nativeEvidence = receipt.IsNativeEvidence,
            comparable = receipt.IsComparable, outcome = receipt.Outcome.ToString(), reason = receipt.Reason.ToString(),
            intentConfirmed = receipt.IntentConfirmed, applyReadbackVerified = receipt.ApplyReadbackVerified,
            comparison = receipt.Comparison.ToString(), rollbackReadbackVerified = receipt.RollbackReadbackVerified,
            journalRetired = receipt.JournalRetired,
        }));
        return 0;
    }
}
