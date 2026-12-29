using System.Xml.Linq;
using Opti.Measure.Capture;
using Opti.ViewModels;
using Opti.Workflow.Measuring;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

/// <summary>Never starts ETW: native entry points are called only in the compile-time refusal configuration.</summary>
public sealed class LegacyEtwPolicyTests
{
    [Fact]
    public void CompiledPolicyKeepsNativeLabAndLegacyCaptureDisabledForEveryVersion()
    {
        Assert.True(LegacyEtwPolicy.IsBlocked);
        Assert.Contains("В Opti", LegacyEtwPolicy.DpcUnavailableReason);
        Assert.Contains("владения сессией", LegacyEtwPolicy.PresentUnavailableReason);
        Assert.Contains("готовый CSV", LegacyEtwPolicy.PresentMonUnavailableReason);
        var row = StutterSource.DriverTrace(null, 60, LegacyEtwPolicy.DpcUnavailableReason);
        Assert.True(row.Incomplete);
        Assert.Contains("отключена", row.Detail);
        Assert.DoesNotContain("потребоваться права", row.Detail);
        Assert.False(AntiStutterOfflineLab.NativeCaptureAvailable);
    }

    [Fact]
    public async Task GuardedEntryPointsRefuseBeforeAnyNativeOrPlatformProbe()
    {
        // Refuse the test itself if the referenced assembly was built without the effective gate.
        Assert.True(LegacyEtwPolicy.IsBlocked);
        // These calls are deliberately isolated to the compiled refusal-only branch: no real ETW on Linux or Windows.
#pragma warning disable CA1416
        Assert.Equal(LegacyEtwPolicy.DpcUnavailableReason,
            Assert.Throws<InvalidOperationException>(() => EtwDpcCapture.Run(TimeSpan.FromSeconds(1))).Message);
        using var present = new EtwPresentCapture();
        Assert.Empty(present.SessionName); // blocked construction does not even resolve a PID
        Assert.Equal(LegacyEtwPolicy.PresentUnavailableReason,
            Assert.Throws<InvalidOperationException>(present.Start).Message);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(LegacyEtwPolicy.DpcUnavailableReason,
            Assert.Throws<InvalidOperationException>(() => EtwDpcCapture.Run(TimeSpan.Zero, cancelled.Token)).Message);
        // Blocking leaves no fabricated observations or successful drain, even when a caller inspects/stops the empty wrapper.
        Assert.Empty(present.GetProcesses());
        Assert.Null(present.GuessGameProcess("fixture.exe", out bool multipleStreams));
        Assert.False(multipleStreams);
        Assert.Empty(present.GetTimestamps(123));
        present.Stop();
        Assert.False(present.DrainedAfterStop);
        var runner = new EtwGameRunner();
        Assert.Equal(LegacyEtwPolicy.PresentUnavailableReason,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(new("synthetic refusal fixture", 10, 0)))).Message);
        var pm = new PresentMonRunner("unreachable-helper-fixture.exe");
        Assert.Equal(LegacyEtwPolicy.PresentMonUnavailableReason,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => pm.RunAsync(new("refusal", 10, 0), ct: cancelled.Token))).Message);
        Assert.Equal(LegacyEtwPolicy.PresentMonUnavailableReason,
            Assert.Throws<InvalidOperationException>(() => MeasureRunnerFactory.Create(Opti.Workflow.Sessions.MeasureMode.PresentMon,
                new Opti.Workflow.OptiSettings { PresentMonPath = "invalid\0path" })).Message);
#pragma warning restore CA1416
    }

    [Fact]
    public void MeasureAssemblyNeverReferencesLegacyTraceEvent()
    {
        // Assembly metadata only: no acquisition starts or attaches.
        var names = typeof(EtwPresentCapture).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.True(LegacyEtwPolicy.IsBlocked);
        Assert.DoesNotContain("Microsoft.Diagnostics.Tracing.TraceEvent", names);
    }

    [Fact]
    public void SharedGateAndVisibleFallbackStayBeforeLegacyOperations()
    {
        var root = Root();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var props = XElement.Load(Path.Combine(root, "Directory.Build.props"));
        var symbol = Assert.Single(props.Descendants("DefineConstants"), x => x.Value.Contains("OPTI_BLOCK_UNSAFE_LEGACY_ETW"));
        Assert.Null(symbol.Attribute("Condition"));
        var effective = Assert.Single(props.Descendants("_OptiLegacyEtwBlocked"));
        Assert.Equal("true", effective.Value);
        Assert.Null(effective.Attribute("Condition"));
        var requested = Assert.Single(props.Descendants("OptiBlockUnsafeLegacyEtw"));
        Assert.Equal("true", requested.Value);
        Assert.Null(requested.Attribute("Condition"));
        var update = Assert.Single(props.Descendants("OptiPublicUpdateChannel"));
        Assert.Equal("false", update.Value);
        Assert.Null(update.Attribute("Condition"));
        var local = ((string?)props.Attribute("TreatAsLocalProperty") ?? "").Split(';');
        Assert.All(new[] { "_OptiLegacyEtwBlocked", "OptiBlockUnsafeLegacyEtw", "OptiPublicUpdateChannel", "DefineConstants" },
            name => Assert.Contains(name, local));
        var measure = XElement.Load(Path.Combine(root, "src/Opti.Measure/Opti.Measure.csproj"));
        Assert.DoesNotContain(measure.Descendants("PackageReference"), x =>
            (string?)x.Attribute("Include") == "Microsoft.Diagnostics.Tracing.TraceEvent");
        var metadata = XElement.Load(Path.Combine(root, "Directory.Build.targets"));
        var field = Assert.Single(metadata.Descendants("AssemblyMetadata"), x => (string?)x.Attribute("Include") == "OptiLegacyEtwBlocked");
        Assert.Equal("$(_OptiLegacyEtwBlocked)", (string?)field.Attribute("Value"));
        Assert.Equal("false", (string?)Assert.Single(metadata.Descendants("AssemblyMetadata"), x =>
            (string?)x.Attribute("Include") == "OptiPublicUpdateChannel").Attribute("Value"));
        Assert.NotEmpty(Assert.Single(metadata.Descendants("Target"), x =>
            (string?)x.Attribute("Name") == "OptiPermanentGateCheck").Descendants("Error"));
        Assert.Contains("#error Opti legacy ETW capture must remain blocked", Read("src/Opti.Measure/Capture/LegacyEtwPolicy.cs"));

        var kernel = Read("src/Opti.Measure/Capture/EtwDpcCapture.cs");
        var frames = Read("src/Opti.Measure/Capture/EtwPresentCapture.cs");
        Assert.True(kernel.IndexOf("LegacyEtwPolicy.RequireDpcAllowed();", StringComparison.Ordinal) <
            kernel.IndexOf("TraceEventSession.IsElevated()", StringComparison.Ordinal));
        Assert.True(frames.IndexOf("LegacyEtwPolicy.RequirePresentAllowed();", StringComparison.Ordinal) <
            frames.IndexOf("TraceEventSession.IsElevated()", StringComparison.Ordinal));
        var pm = Read("src/Opti.Workflow/Measuring/PresentMonRunner.cs");
        Assert.True(pm.IndexOf("LegacyEtwPolicy.RequirePresentMonAllowed();", StringComparison.Ordinal) <
            pm.IndexOf("Path.GetTempPath()", StringComparison.Ordinal));
        Assert.True(pm.IndexOf("LegacyEtwPolicy.RequirePresentMonAllowed();", StringComparison.Ordinal) <
            pm.IndexOf("Process.Start", StringComparison.Ordinal));
        var factory = Read("src/Opti.Workflow/Measuring/SyntheticRunner.cs");
        Assert.True(factory.IndexOf("LegacyEtwPolicy.RequirePresentMonAllowed();", StringComparison.Ordinal) <
            factory.IndexOf("PresentMonRunner.Locate", StringComparison.Ordinal));
        var service = Read("src/Opti.App/Services/WindowsAppServices.cs");
        Assert.Contains("MeasureMode.Game => !LegacyEtwPolicy.IsBlocked", service);
        Assert.Contains("LegacyEtwPolicy.IsBlocked ? Task.FromResult<Opti.Core.Profile.DpcLatencyInfo?>(null)", service);
        Assert.Contains("DpcCaptureUnavailableReason is null ? Main.Services.CaptureDpcAsync : null", Read("src/Opti.ViewModels/StutterViewModel.cs"));
        var page = XElement.Load(Path.Combine(root, "src/Opti.App/Views/StutterView.xaml"));
        var reason = Assert.Single(page.Descendants(), x => (string?)x.Attribute("Text") == "{Binding DpcCaptureUnavailableReason}");
        Assert.Equal("{Binding DpcCaptureUnavailableReason, Converter={StaticResource StrToVis}}", (string?)reason.Attribute("Visibility"));
        Assert.Equal("True", (string?)reason.Attribute("KeyboardNavigation.IsTabStop"));

        var cli = Read("src/Opti.Cli/Program.cs");
        Assert.True(cli.IndexOf("Commands.PreflightLegacyEtw(a);", StringComparison.Ordinal) <
            cli.IndexOf("MigrateLegacyData();", StringComparison.Ordinal));
        // File imports and fixed demonstrations still dispatch separately before normal initialization.
        foreach (var command in new[] { "presentmon-evidence", "stutter-import", "stutter-events", "stutter-demo", "stutter-trial-demo" })
            Assert.True(cli.IndexOf(command, StringComparison.Ordinal) < cli.IndexOf("Commands.PreflightLegacyEtw(a);", StringComparison.Ordinal));
    }

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return dir.FullName;
        throw new DirectoryNotFoundException("Корень исходного checkout не найден.");
    }
}
