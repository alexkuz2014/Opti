using System.Text.Json;
using Opti.Workflow.Stutter;

namespace Opti.Cli;

internal static class AntiStutterDemoCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2) return Usage();
        AntiStutterLabMode? mode = args[1] switch
        {
            "game" => AntiStutterLabMode.Game,
            "app" => AntiStutterLabMode.Application,
            "pc" => AntiStutterLabMode.MonitorAll,
            _ => null,
        };
        if (mode is null) return Usage();
        var result = await new AntiStutterOfflineLab().RunDemoAsync(mode.Value, null).ConfigureAwait(false);
        // Explicit projection; never serialize process identity, native trace or action state.
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode = args[1], synthetic = true, nativeCaptureAvailable = AntiStutterOfflineLab.NativeCaptureAvailable,
            experimentalNativeControlCompiledIn = AntiStutterOfflineLab.ExperimentalNativeControlCompiledIn,
            reportedObservations = result.ReportedObservations, observedIntervals = result.ObservedIntervals,
            syntheticGpuAlignedWindows = result.SyntheticGpuAlignedWindows,
            syntheticLongEpisodeCount = result.SyntheticLongEpisodeCount,
            hasNativeEvidence = result.HasNativeEvidence, comparable = result.IsComparable,
            title = result.Title, summary = result.Summary, recommendation = result.Recommendation,
        }));
        return 0;
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Использование: opti-cli stutter-demo <game|app|pc>. Только синтетический пример.");
        return 2;
    }
}
