using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyNoWriteReceiptTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-no-write-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclinedThenConfirmed_ProtectedChoiceAndAlreadyMatchingValuesBothRemainNeutral(bool matching)
    {
        const string first = @"D:\Games\Example\Example.exe";
        const string second = @"D:\Games\Example\bin\Example64.exe";
        static string Target(string exe) => Targets.Reg(GpuPreferenceDgpuFix.Key, exe);
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        svc.Profile.Power.OnAcPower = true;
        svc.Profile.Games = [new GameInfo { Name = "Example", InstallDir = @"D:\Games\Example", Executables = [first, second] }];
        var main = new MainViewModel(svc);
        main.Home.SelectedGoal = GoalOption.All.First(g => g.Goal == UserGoal.MaxFps);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.NavigateToCommand.Execute(main.Nav[2]);
        var strategy = Assert.IsType<StrategyViewModel>(main.CurrentPage);
        foreach (var item in strategy.Fixes) item.IsSelected = item.Id == FixIds.GpuPrefDgpu;
        var selected = Assert.Single(strategy.SelectedFixes());
        Assert.Equal(FixIds.GpuPrefDgpu, selected.Id);

        int prompts = 0;
        svc.Confirm = (_, _) => Task.FromResult(++prompts == 2);
        var registry = svc.Map[ChangeType.Registry];
        await strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(1, prompts);
        Assert.Same(strategy, main.CurrentPage);
        Assert.Empty(registry.Writes);
        Assert.Empty(svc.Journal.GetAll());

        // Выбор появился после анализа. Даже одна настройка защищает оба файла.
        if (matching) registry.Seed(Target(first), StateValue.Str("GpuPreference=2;"));
        registry.Seed(Target(second), StateValue.Str(matching ? "GpuPreference=2;" : "GpuPreference=1;"));
        var before = registry.Snapshot().ToArray();
        await strategy.ApplyCommand.ExecuteAsync(null);

        var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(2, prompts);
        Assert.Empty(registry.Writes);
        Assert.Equal(before, registry.Snapshot().ToArray());
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(main.Session!.AppliedFixIds);
        Assert.Empty(main.Session.FailedFixes);
        Assert.Equal(0, page.PendingCount);
        Assert.False(page.RollbackCommand.CanExecute(null));
        Assert.False(page.RebootRequired);
        Assert.DoesNotContain(page.Overview, x => x.Summary.Contains(selected.Title));
        var row = Assert.Single(page.Log);
        Assert.Equal(selected.Title, row.Title);
        Assert.Equal(Palette.Neutral, row.Color);
        Assert.Equal("без записи новых значений", row.Status);
        Assert.Equal("На этом этапе Opti не менял настройки.", page.Headline);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    public void StorageNoticeIsSeparateFromObservedApplyResult(int unrecorded, bool abMode, bool showsNotice)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var session = new TuneSession();
        var main = new MainViewModel(svc) { Session = session };
        var report = new ApplyReport { SessionId = session.Id, UnrecordedReadbackCount = unrecorded };
        var change = new ChangeRecord
        {
            SessionId = session.Id, FixId = FixIds.DisplayMaxHz, Target = "fixture",
            Type = ChangeType.Display, Before = StateValue.Str("before"), After = StateValue.Str("after"),
        };
        report.Results.Add(new(FixIds.DisplayMaxHz, FixOutcome.Applied, [change]));

        var page = new ApplyViewModel(main, report, abMode);

        if (showsNotice)
        {
            Assert.Contains("отметок повторного чтения", page.ReadbackEvidenceNotice);
            Assert.Contains("Не применяйте настройки повторно", page.ReadbackEvidenceNotice);
        }
        else Assert.Null(page.ReadbackEvidenceNotice);
        Assert.Equal("Изменения записаны.", page.Headline);
        Assert.Equal(Palette.Good, Assert.Single(page.Log).Color);
        Assert.False(page.RebootRequired);
        Assert.Empty(session.FailedFixes);
        Assert.All(svc.Map.Values, backend => Assert.Empty(backend.Writes));
    }

    [Theory]
    [InlineData(FixIds.DisplayMaxHz, FixOutcome.Applied, Palette.Good, "Изменения записаны.")]
    [InlineData(FixIds.MpoReset, FixOutcome.Applied, Palette.Accent, "Изменения записаны.")]
    [InlineData(FixIds.MpoReset, FixOutcome.Unverified, Palette.Warn, "Не все изменения подтверждены. Проверьте подробности ниже.")]
    public void NeutralRowDoesNotOverrideARecordedOrUnverifiedChange(string id, FixOutcome outcome, string color, string headline)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var session = new TuneSession();
        var main = new MainViewModel(svc) { Session = session };
        var report = new ApplyReport { SessionId = session.Id, RebootRequired = id == FixIds.MpoReset };
        var change = new ChangeRecord
        {
            SessionId = session.Id, FixId = id, Target = "fixture",
            Type = report.RebootRequired ? ChangeType.Registry : ChangeType.Display,
            Before = StateValue.Str("before"), After = StateValue.Str("after"),
        };
        report.Results.Add(new(id, outcome, [change]));
        report.Results.Add(new(FixIds.GpuPrefDgpu, FixOutcome.NothingToChange, []));

        var page = new ApplyViewModel(main, report);

        Assert.Equal(headline, page.Headline);
        Assert.Equal(report.RebootRequired, page.RebootRequired);
        Assert.Equal(color, page.Log[0].Color);
        Assert.Equal(Palette.Neutral, page.Log[1].Color);
    }
}
