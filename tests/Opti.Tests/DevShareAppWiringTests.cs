namespace Opti.Tests;

public sealed class DevShareAppWiringTests
{
    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "Opti.App", "App.xaml.cs"))) return dir.FullName;
        throw new FileNotFoundException("Opti.App source");
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(Root(), path));

    [Fact]
    public void NormalStartupAndSmokeDoNotInvokeTheFormerRawDevExport()
    {
        var app = Read("src/Opti.App/App.xaml.cs");
        var services = Read("src/Opti.App/Services/WindowsAppServices.cs");
        Assert.False(File.Exists(Path.Combine(Root(), "src", "Opti.App", "Services", "DevExport.cs")));
        foreach (var forbidden in new[] { "DevExport.", "DevBundle.", "NetworkProbesRequested", "CollectProbes", ".dev-write-test" })
        {
            Assert.DoesNotContain(forbidden, app);
            Assert.DoesNotContain(forbidden, services);
        }
        var smokeUi = app.IndexOf("e.Args[0] == \"--smoke-ui\"", StringComparison.Ordinal);
        var smokeDev = app.IndexOf("e.Args[0] == \"--smoke-dev-report\"", StringComparison.Ordinal);
        var guard = app.IndexOf("GuiInstanceGuard.TryOpen", StringComparison.Ordinal);
        Assert.True(smokeUi >= 0 && smokeUi < smokeDev && smokeDev < guard);
        var devSmoke = app[smokeDev..guard];
        Assert.Contains("e.Args.Length == 1", devSmoke);
        Assert.Contains("DevShareSession.Create(Environment.ProcessPath)", devSmoke);
        Assert.Contains("#else", devSmoke);
        Assert.Contains("Shutdown(2)", devSmoke);
        Assert.DoesNotContain("e.Args[1]", devSmoke);
        var exit = app[app.IndexOf("protected override void OnExit", StringComparison.Ordinal)..app.IndexOf("private void OnUnhandled", StringComparison.Ordinal)];
        Assert.DoesNotContain("DevShare", exit);
        Assert.DoesNotContain("SavePortableSnapshot", exit);
    }

    [Fact]
    public void RedactedDevSnapshotsUseOnlyPortableExecutableAndExplicitFolderOpening()
    {
        var session = Read("src/Opti.App/Services/DevShareSession.cs");
        Assert.StartsWith("#if DEV", session);
        Assert.Contains("Path.GetFileName(executablePath)", session);
        Assert.Contains("\"Opti.Dev.exe\"", session);
        Assert.Contains("DevShareReport.Build(", session);
        Assert.Contains("DevShareReportFile.Prepare(report)", session);
        Assert.Contains("prepared.SavePortableSnapshot(_executablePath)", session);
        Assert.Contains("SnapshotFileName", session);
        Assert.Contains("if (_runtimeFailureRecorded) return", session);
        foreach (var forbidden in new[] { "AppContext.BaseDirectory", "GetTempPath", "DesktopDirectory", "DevBundle", "CollectProbes", "DispatcherTimer", "GetAll()", "File.Read", "File.Write", "Process.Start", "Exception.Message" })
            Assert.DoesNotContain(forbidden, session);
        var ui = Read("src/Opti.App/MainWindow.DevShare.cs");
        Assert.StartsWith("#if DEV", ui);
        Assert.Contains("IsReadOnly = true", ui);
        Assert.Contains("session?.PreviewText", ui);
        Assert.Contains("open.Click += (_, _) => OpenFolder()", ui);
        Assert.Contains("_session.InspectFolder()", ui);
        Assert.Contains("folder.Available", ui);
        Assert.Contains("folder.FolderPath", ui);
        Assert.DoesNotContain("SaveFileDialog", ui);
    }

    [Fact]
    public void DevUiSmokeMeasuresOnlyAnEmptyUnshownPreview()
    {
        var app = Read("src/Opti.App/App.xaml.cs");
        var smoke = app[app.IndexOf("private static int SmokeUi()", StringComparison.Ordinal)..app.IndexOf("private void ApplyBrandTheme()", StringComparison.Ordinal)];
        Assert.Contains("#if DEV", smoke);
        Assert.Contains("new DevSharePreviewWindow(null, null)", smoke);
        Assert.Contains("Layout(previewContent, viewport)", smoke);
        Assert.DoesNotContain("DevShareSession.Create", smoke);
        Assert.DoesNotContain("SavePortableSnapshot", smoke);
        Assert.DoesNotContain("ShowDialog", smoke);
        var ui = Read("src/Opti.App/MainWindow.DevShare.cs");
        Assert.Contains("if (owner is not null) Owner = owner", ui);
    }

    [Fact]
    public void DevMeasurementPublicationIsAfterTheFullSeriesRatherThanBetweenRuns()
    {
        var source = Read("src/Opti.ViewModels/MeasureViewModel.cs");
        var finished = source.IndexOf("Серия завершена:", StringComparison.Ordinal);
        var publication = source.IndexOf("DevCompletion.Measurement", StringComparison.Ordinal);
        Assert.True(finished >= 0 && publication > finished);
        Assert.Contains("no disk activity between measurement runs", source);
        Assert.DoesNotContain("DevCompletion.Measurement", source[..finished]);
    }

    [Theory]
    [InlineData("HomeViewModel.cs", "DevCompletion.Analysis")]
    [InlineData("MeasureViewModel.cs", "DevCompletion.Measurement")]
    [InlineData("MeasureViewModel.cs", "DevCompletion.Action")]
    [InlineData("MainViewModel.cs", "DevCompletion.Action")]
    [InlineData("StrategyViewModel.cs", "DevCompletion.Action")]
    [InlineData("ApplyViewModel.cs", "DevCompletion.Rollback")]
    [InlineData("HistoryViewModel.cs", "DevCompletion.Rollback")]
    [InlineData("CompareViewModel.cs", "DevCompletion.Rollback")]
    [InlineData("StutterViewModel.cs", "DevCompletion.Observation")]
    [InlineData("StutterViewModel.cs", "DevCompletion.Demo")]
    public void CompletionCallsAreCompiledOutOfTheStandardViewModels(string file, string call)
    {
        var lines = Read("src/Opti.ViewModels/" + file).Split('\n');
        var dev = false;
        int found = 0;
        foreach (var line in lines)
        {
            if (line.Trim() == "#if DEV") dev = true;
            if (line.Trim() == "#endif") dev = false;
            if (!line.Contains(call, StringComparison.Ordinal)) continue;
            Assert.True(dev, call);
            found++;
        }
        Assert.True(found > 0);
        Assert.Contains("'$(DevBuild)' == 'true'", Read("src/Opti.ViewModels/Opti.ViewModels.csproj"));
        Assert.StartsWith("#if DEV", Read("src/Opti.ViewModels/DevCompletion.cs"));
    }
}
