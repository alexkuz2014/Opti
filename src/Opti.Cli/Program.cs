using System.Text;
using Opti.Cli;

// Синтетический тест встроен: opti-cli.exe --bench …
if (Opti.Bench.BenchProgram.IsBenchInvocation(args)) return Opti.Bench.BenchProgram.Run(args);

Console.OutputEncoding = Encoding.UTF8;
// Внешние наблюдения читаются до любой миграции или создания сервисов Opti.
if (args.Length != 0 && args[0].Equals("presentmon-evidence", StringComparison.OrdinalIgnoreCase))
    return Commands.PresentMonEvidence(args);
if (args.Length != 0 && args[0].Equals("stutter-import", StringComparison.OrdinalIgnoreCase))
    return await StutterImportCommand.RunAsync(args);
if (args.Length != 0 && args[0].Equals("stutter-events", StringComparison.OrdinalIgnoreCase))
    return await StutterEventsImportCommand.RunAsync(args);
if (args.Length != 0 && args[0].Equals("stutter-demo", StringComparison.OrdinalIgnoreCase))
    return await AntiStutterDemoCommand.RunAsync(args);
if (args.Length != 0 && args[0].Equals("stutter-trial-demo", StringComparison.OrdinalIgnoreCase))
    return AntiStutterTrialDemoCommand.Run(args);
var a = new Args(args);

try
{
    Commands.PreflightLegacyEtw(a);
    // Importing historical files is a write and belongs only to stateful, explicit operations.
    if (OperatingSystem.IsWindows() &&
        (a.Command is "run" or "apply" or "measure" or "ab" or "resume" or "rollback"
         || a.Command == "verify" && a.Enabled("restore")))
        Opti.Fixes.Backends.OptiPaths.MigrateLegacyData();

    return a.Command switch
    {
        "run" => await Commands.Run(a),
        "analyze" => Commands.Analyze(a),
        "plan" => Commands.Plan(a),
        "measure" => await Commands.Measure(a),
        "apply" => Commands.Apply(a),
        "compare" => Commands.Compare(a),
        "ab" => await Commands.Ab(a),
        "resume" => await Commands.Resume(a),
        "report" => Commands.Report(a),
        "rollback" => Commands.Rollback(a),
        "history" => Commands.History(a),
        "latency" => Commands.Latency(a),
        "net" => await Commands.Net(a),
        "version" or "--version" => await Commands.Version(a),
        "verify" => Commands.Verify(a),
        "doctor" => Doctor.Run(a),
        _ => Commands.Help(),
    };
}
catch (Exception ex) when (ex is PlatformNotSupportedException or UnauthorizedAccessException or FileNotFoundException
                               or ArgumentException or InvalidOperationException or InvalidDataException or OperationCanceledException or TimeoutException)
{
    Output.Color(ConsoleColor.Red, "Ошибка: " + ex.Message + "\n");
    return 2;
}
