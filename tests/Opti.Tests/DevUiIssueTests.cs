using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Opti.Analysis;
using Opti.Core.Profile;
using Opti.Workflow.Dev;

namespace Opti.Tests;

public sealed class DevUiIssueTests
{
    private static readonly DateTimeOffset Now = new(2031, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static DevShareBuildIdentity Identity(bool dev)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("fixture" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
        assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!,
            ["OptiDevBuild", dev ? "true" : "false"]));
        return DevShareBuildIdentity.FromAssembly(assembly);
    }

    [Fact]
    public void FixedIssueCategoriesBoundImmediateSnapshotsAndFreezeCounts()
    {
        var ledger = new DevUiIssueLedger();
        Assert.Null(ledger.Snapshot());
        Assert.True(ledger.Record(DevUiRoute.Home, DevUiIssueCode.ConfirmationDialogFailed));
        var frozen = ledger.Snapshot()!;
        for (int i = 0; i < 2000; i++) Assert.False(ledger.Record(DevUiRoute.Home, DevUiIssueCode.ConfirmationDialogFailed));
        Assert.Single(frozen.Rows);
        Assert.Equal(1, frozen.Rows[0].Count);
        Assert.Equal(1000, ledger.Snapshot()!.Rows[0].Count);
        Assert.True(ledger.Snapshot()!.CountsCapped);
        Assert.True(ledger.Record(DevUiRoute.Home, DevUiIssueCode.ContextChanged));
        Assert.True(ledger.Record(DevUiRoute.Analysis, DevUiIssueCode.NavigationBusy, DevUiRoute.Compare));
        Assert.True(ledger.Record(DevUiRoute.Home, DevUiIssueCode.HtmlSaveFailed));
        Assert.False(ledger.Record(DevUiRoute.Home, DevUiIssueCode.HtmlOpenFailed)); // fifth distinct has no extra file
        Assert.False(ledger.Record(DevUiRoute.Home, (DevUiIssueCode)999));
        Assert.False(ledger.Record((DevUiRoute)999, DevUiIssueCode.UiError));
        Assert.False(ledger.Record(DevUiRoute.Home, DevUiIssueCode.UiError, DevUiRoute.Settings));
        Assert.Equal(5, ledger.Snapshot()!.Rows.Count);
        foreach (var route in Enum.GetValues<DevUiRoute>())
            Assert.False(ledger.Record(route, DevUiIssueCode.RecoveryUnconfirmed));
        Assert.Equal(DevUiIssueLedger.MaximumDistinct, ledger.Snapshot()!.Rows.Count);
        Assert.True(ledger.Snapshot()!.Omitted > 0);
        Assert.False(ledger.Snapshot()!.CauseEstablished || ledger.Snapshot()!.AllClicksRecorded);
    }

    [Fact]
    public void ImportFailureReasonsUseTheExistingFourImmediateSlotsAndSafeCumulativeJson()
    {
        var ledger = new DevUiIssueLedger();
        var expected = new (DevUiIssueCode Code, string Json)[]
        {
            (DevUiIssueCode.StuttometerImportInvalidJson, "stuttometerImportInvalidJson"),
            (DevUiIssueCode.StuttometerImportUnsupportedSchema, "stuttometerImportUnsupportedSchema"),
            (DevUiIssueCode.StuttometerImportInvalidShape, "stuttometerImportInvalidShape"),
            (DevUiIssueCode.StuttometerImportTooLarge, "stuttometerImportTooLarge"),
            (DevUiIssueCode.StuttometerImportTooManyReports, "stuttometerImportTooManyReports"),
            (DevUiIssueCode.StuttometerImportTokenTooLarge, "stuttometerImportTokenTooLarge"),
            (DevUiIssueCode.StuttometerImportTooManyTokens, "stuttometerImportTooManyTokens"),
            (DevUiIssueCode.StuttometerImportSourceChanged, "stuttometerImportSourceChanged"),
            (DevUiIssueCode.StuttometerImportUnreadable, "stuttometerImportUnreadable"),
        };
        Assert.Equal(4, DevUiIssueLedger.MaximumImmediateSnapshots);
        Assert.Equal(16, DevUiIssueLedger.MaximumDistinct);
        // Other UI errors and import failures share the same four-slot budget.
        Assert.True(ledger.Record(DevUiRoute.Home, DevUiIssueCode.ContextChanged));
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(i < 3, ledger.Record(DevUiRoute.Stutter, expected[i].Code));
            Assert.False(ledger.Record(DevUiRoute.Stutter, expected[i].Code));
        }
        var snapshot = ledger.Snapshot();
        var report = DevShareReport.Build(null, Identity(true), Now, stage: DevShareStage.ActionCompleted, uiIssues: snapshot);
        using var root = JsonDocument.Parse(report.ToJson());
        var rows = root.RootElement.GetProperty("uiIssues").GetProperty("rows");
        Assert.Equal(expected.Length + 1, rows.GetArrayLength());
        for (int i = 0; i < expected.Length; i++)
        {
            var row = rows[i + 1];
            Assert.Equal(new[]{"code","count","route","target"}, row.EnumerateObject().Select(v=>v.Name).OrderBy(n=>n,StringComparer.Ordinal));
            Assert.Equal("stutter", row.GetProperty("route").GetString());
            Assert.Equal(expected[i].Json, row.GetProperty("code").GetString());
            Assert.Equal("unknown", row.GetProperty("target").GetString());
            Assert.Equal(2, row.GetProperty("count").GetInt32());
        }
        Assert.True(DevShareReportFile.Prepare(report).IsReady);
        Assert.DoesNotContain("uiIssues", DevShareReport.Build(null, Identity(false), Now,
            stage: DevShareStage.ActionCompleted, uiIssues: snapshot).ToJson());
    }

    [Fact]
    public void StandaloneIssueHasNoStaleContextAndOrdinaryOrStartupNeverIncludesIt()
    {
        var ledger = new DevUiIssueLedger();
        ledger.Record(DevUiRoute.Home, DevUiIssueCode.NavigationUnavailable, DevUiRoute.Compare);
        ledger.Record(DevUiRoute.Home, DevUiIssueCode.HtmlOpenFailed);
        var analysis = new AnalysisResult { Profile = new SystemProfile { Label = "PRIVATE_NOT_ALLOWED", CollectedAt = Now }, Findings = [] };
        var report = DevShareReport.Build(analysis, Identity(true), Now, Now, stage: DevShareStage.UiIssueObserved, uiIssues: ledger.Snapshot());
        Assert.DoesNotContain("PRIVATE_NOT_ALLOWED", report.ToJson());
        using var root = JsonDocument.Parse(report.ToJson());
        Assert.Equal("uiIssueObserved", root.RootElement.GetProperty("stage").GetString());
        foreach (var key in new[]{"analysisCollectedAtUtc","hardware","collectorStatus","diagnostics","measurements","actions","syntheticDemo","systemObservation"})
            Assert.Equal(JsonValueKind.Null, root.RootElement.GetProperty(key).ValueKind);
        var issues = root.RootElement.GetProperty("uiIssues");
        Assert.Equal("uiErrorsAndBlockedNavigationOnly", issues.GetProperty("scope").GetString());
        Assert.Equal("visiblePageAtNotification", issues.GetProperty("routeMeaning").GetString());
        Assert.False(issues.GetProperty("causeEstablished").GetBoolean());
        Assert.False(issues.GetProperty("allClicksRecorded").GetBoolean());
        var row = issues.GetProperty("rows")[0];
        Assert.Equal("home", row.GetProperty("route").GetString());
        Assert.Equal("navigationUnavailable", row.GetProperty("code").GetString());
        Assert.Equal("compare", row.GetProperty("target").GetString());
        Assert.Equal(1, row.GetProperty("count").GetInt32());
        Assert.True(DevShareReportFile.Prepare(report).IsReady);
        string Json(DevShareBuildIdentity build, DevShareStage stage, DevShareSections sections) =>
            DevShareReport.Build(null,build,Now,sections:sections,stage:stage,uiIssues:ledger.Snapshot()).ToJson();
        Assert.DoesNotContain("uiIssues",Json(Identity(false),DevShareStage.UiIssueObserved,DevShareSections.All));
        Assert.DoesNotContain("uiIssues",Json(Identity(true),DevShareStage.Startup,DevShareSections.All));
        Assert.DoesNotContain("uiIssues",Json(Identity(true),DevShareStage.ActionCompleted,DevShareSections.None));
        Assert.Contains("uiIssues",Json(Identity(true),DevShareStage.ActionCompleted,DevShareSections.All));
    }

    [Fact]
    public void ActualDevWiringReportsClosedCodesNotRawMessagesOrExitWrites()
    {
        var p = new DirectoryInfo(AppContext.BaseDirectory);
        while (p is not null && !File.Exists(Path.Combine(p.FullName,"src/Opti.App/App.xaml.cs"))) p = p.Parent;
        Assert.NotNull(p);
        string Read(string rel) => File.ReadAllText(Path.Combine(p!.FullName, rel));
        var main = Read("src/Opti.ViewModels/MainViewModel.cs");
        Assert.Contains("if (error) RecordUiIssue(issue);", main);
        Assert.DoesNotContain("RecordUiIssue(text", main);
        var routes = Read("src/Opti.ViewModels/MainViewModel.UiDiagnostics.cs");
        Assert.Contains("#if DEV", routes);
        Assert.Contains("DevCompletion.UiIssue(Services, RouteOf(CurrentPage), code, target)", routes);
        Assert.DoesNotContain("page.Title", routes);
        var session = Read("src/Opti.App/Services/DevShareSession.cs");
        Assert.Contains("if (_uiIssues.Record(route, code, target)) Publish(DevShareStage.UiIssueObserved, includeContext: false);", session);
        Assert.Contains("uiIssues: _uiIssues.Snapshot()", session);
        var app = Read("src/Opti.App/App.xaml.cs");
        var exit = app[app.IndexOf("protected override void OnExit", StringComparison.Ordinal)..app.IndexOf("private void OnUnhandled", StringComparison.Ordinal)];
        Assert.DoesNotContain("UiIssueObserved", exit);
    }
#if DEV
    [Fact]
    public void ActualMainViewModelDevNotificationsCarryOnlyFixedCategories()
    {
        var dir = Directory.CreateTempSubdirectory("opti-ui-issue-route-");
        try
        {
            var host = new ViewModelTests.FakeServices(dir.FullName,"desktop-rtx",_=>16);
            var main = new Opti.ViewModels.MainViewModel(host);
            main.ShowMessage("PRIVATE_MESSAGE_NOT_COLLECTED",error:true);
            main.NavigateToCommand.Execute(main.Nav[3]); // disabled comparison before actual measurement
            main.ShowMessage("normal info"); // not recorded
            Assert.Equal(new[]{(DevUiRoute.Home,DevUiIssueCode.UiError,DevUiRoute.Unknown),
                (DevUiRoute.Home,DevUiIssueCode.NavigationUnavailable,DevUiRoute.Compare)},host.DevUiIssues);
            Assert.Empty(host.Journal.GetAll());
        }
        finally { dir.Delete(true); }
    }
#endif

}
