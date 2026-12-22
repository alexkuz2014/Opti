using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyOverviewTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-apply-overview-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task ExplicitMpoChoice_SeparatesRecordedSettingsFromRestartChecksAndManualAdvice_EvenAfterDeferral()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        // Ограничиваем план двумя реальными исправлениями с разными сроками действия.
        svc.Settings.ExcludedFixIds = svc.Workflow.Catalog.Select(f => f.Id)
            .Except([FixIds.GameModeOn, FixIds.MpoReset]).ToList();
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        setup.OptionalFixes.Single(f => f.Id == FixIds.MpoReset).IsSelected = true;
        await setup.StartCommand.ExecuteAsync(null);
        var apply = await ViewModelTests.WaitForPage<ApplyViewModel>(main);
        // CurrentPage is published on entry, before OnShown completes on the async flow.
        // Wait for this test's known three rows to be fully populated, not just navigation.
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (apply.Overview.Count < 3 && wait.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);
        string Title(string id) => svc.Workflow.Catalog.Single(f => f.Id == id).Title;
        var advice = main.Session!.Findings.Where(f => f.FixIds.Count == 0 && f.ManualSteps.Count > 0)
            .OrderByDescending(f => f.Severity).First();
        Assert.Collection(apply.Overview,
            now =>
            {
                Assert.Equal("Без перезагрузки", now.Label);
                Assert.Contains(Title(FixIds.GameModeOn), now.Summary);
                Assert.DoesNotContain(Title(FixIds.MpoReset), now.Summary);
            },
            later =>
            {
                Assert.Equal("Проверим после перезагрузки", later.Label);
                Assert.Contains(Title(FixIds.MpoReset), later.Summary);
                Assert.DoesNotContain(Title(FixIds.GameModeOn), later.Summary);
            },
            manual =>
            {
                Assert.Equal("Только вручную", manual.Label);
                Assert.Contains(advice.Title, manual.Summary);
            });
        var pending = Assert.Single(apply.Log, item => item.Title == Title(FixIds.MpoReset));
        Assert.NotEqual(Palette.Good, pending.Color);
        Assert.Contains("после перезагрузки", pending.Status);
        Assert.Empty(main.Session.After);
        var journal = svc.Journal.GetAll().Select(r => r.Id).ToArray();
        apply.RebootLaterCommand.Execute(null);
        main.Home.ContinueSessionCommand.Execute(null);
        var resumed = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(apply.Overview.ToArray(), resumed.Overview.ToArray());
        Assert.Equal(journal, svc.Journal.GetAll().Select(r => r.Id).ToArray());
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task FailedExtra_SuccessfulReadbackOfOtherRecordsDoesNotEraseWarning()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        svc.Map[ChangeType.Registry].FailWriteWhen = target => target.EndsWith("|UseNexusForGameBarEnabled");
        var main = new MainViewModel(svc);
        var first = await MaximumTests.LegacyMaximumWithRestart(main);
        var s = main.Session!;
        Assert.True(first.RebootRequired);
        Assert.NotEmpty(s.FailedFixes);
        Assert.False(s.AutoMode);
        first.RebootLaterCommand.Execute(null);
        main.Home.ContinueSessionCommand.Execute(null);
        var deferred = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Contains(deferred.Log, row => row.Color == Palette.Warn && row.Details.Contains(s.FailedFixes[0]));

        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-3);
        svc.Workflow.Store.Save(s);
        var resumed = new MainViewModel(svc);
        await resumed.InitializeAsync();
        var checkedPage = Assert.IsType<ApplyViewModel>(resumed.CurrentPage);
        Assert.True(checkedPage.PostReboot is { Healthy: true, Verified: > 0 });
        Assert.DoesNotContain(checkedPage.PostRebootItems, item => item.Status == "всё в порядке");
        Assert.Contains(checkedPage.Log, row => row.Color == Palette.Warn && row.Details.Contains(s.FailedFixes[0]));
        Assert.DoesNotContain(checkedPage.Overview, row => row.Label == "Проверим после перезагрузки");
        Assert.Contains("ориентировочным", checkedPage.NextText);
        checkedPage.ContinueCommand.Execute(null);
        Assert.False(Assert.IsType<MeasureViewModel>(resumed.CurrentPage).AutoRun);
        Assert.Empty(resumed.Session!.After);
        Assert.False(svc.Restarted);
    }
}
