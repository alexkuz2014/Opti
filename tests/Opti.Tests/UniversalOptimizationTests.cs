using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class UniversalOptimizationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-universal-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData("fresh-install", "перезагрузки")]
    [InlineData("basic-gpu", "базовый видеодрайвер")]
    [InlineData("full-volume", "не осталось места")]
    public async Task PrimaryActionPausesBeforeBenchmarkAndWrites(string reason, string expected)
    {
        int runs = 0;
        var svc = new ViewModelTests.FakeServices(_dir.FullName,
            reason == "fresh-install" ? reason : "laptop-optimus", _ => { runs++; return 8; });
        if (reason == "basic-gpu") svc.Profile.Gpus.First().UsingBasicDriver = true;
        if (reason == "full-volume")
        {
            svc.Profile.SystemDisk!.FreeGb = 0;
            svc.Profile.SystemDisk.AvailableFreeBytes = 0;
        }
        var main = new MainViewModel(svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);

        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.True(main.Home.HasUniversalSummary);
        Assert.Contains(main.Home.UniversalSummary!, main.Analysis.Summary);
        Assert.Contains(expected, main.Toast);
        if (reason == "fresh-install") Assert.Contains("код 28", main.Home.UniversalSummary);
        Assert.Equal(0, runs);
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Opened);
        Assert.False(svc.Restarted);
        Assert.False(svc.Awake);
        Assert.False(main.Session!.AutoMode);
        Assert.Equal(SessionStage.Analyzed, main.Session.Stage);
    }

    [Fact]
    public async Task OneClickTiesAllFourSignalsToThisSessionAndRestoresOnRepeatableRegression()
    {
        bool after = false, closeGuarded = false;
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", n =>
        {
            after = n >= 2;
            return after ? 11 : 7;
        });
        var p = svc.Profile;
        p.CollectedAt = TestProfiles.Now;
        p.Os.LastUpdateInstalled = new DateTime(2026, 11, 6);
        p.SystemDisk!.FreeGb = 4;
        p.Background.HeavyProcesses.Add(new ProcessUsage { Name = "PrivateTool.exe", Pid = 711, CpuPercent = 25 });
        for (int i = 0; i < 3; i++)
            p.Background.StartupItems.Add(new StartupItem { Name = $"Extra-{i}", Enabled = true, Impact = StartupImpact.High });
        var main = new MainViewModel(svc);
        svc.Map[ChangeType.Registry].FailWriteWhen = _ =>
        {
            if (after && !closeGuarded) closeGuarded = main.TryDeferWindowClose();
            return false;
        };
        var original = svc.Map.ToDictionary(kv => kv.Key, kv => kv.Value.Snapshot().OrderBy(x => x.Key).ToList());

        await main.Home.MaximumCommand.ExecuteAsync(null);
        var compare = await ViewModelTests.WaitForPage<CompareViewModel>(main, 30000);
        var s = main.Session!;
        Assert.True(main.Home.HasUniversalSummary);
        Assert.True(compare.HasUniversalSummary);
        string text = Assert.IsType<string>(compare.UniversalSummary);
        Assert.Equal(text, main.Home.UniversalSummary);
        Assert.Contains(text, main.Analysis.Summary);
        Assert.Contains("Windows:", text);
        Assert.Contains("06.11.2026", text);
        Assert.Contains("4 ГБ", text);
        Assert.Contains("Удаление только с подтверждением", text);
        Assert.Contains("Проверьте автозагрузку", text);
        Assert.Contains("12 % ЦП", text);
        Assert.DoesNotContain("PrivateTool", text);
        Assert.True(compare.Result.Reliable);
        Assert.Equal(Verdict.Worse, compare.Result.Overall);
        Assert.Equal(2, s.Before.Count);
        Assert.Equal(2, s.After.Count);
        Assert.True(closeGuarded);
        Assert.False(main.TryDeferWindowClose());
        Assert.Equal(SessionOutcome.RolledBack, svc.Workflow.Store.Load(s.Id)!.Outcome);
        Assert.NotEmpty(svc.Journal.GetAll());
        Assert.All(svc.Journal.GetAll(), row =>
        {
            Assert.True(row.RolledBack);
            Assert.Equal(s.Id, row.SessionId);
            Assert.DoesNotContain(row.Type, new[] { ChangeType.File, ChangeType.Bcd, ChangeType.Service });
            Assert.DoesNotContain(row.FixId, new[] { FixIds.StartupDisable, FixIds.GameDvrOff, FixIds.ObsGameCapture });
        });
        foreach (var (type, backend) in svc.Map)
            Assert.Equal(original[type], backend.Snapshot().OrderBy(x => x.Key).ToList());
        Assert.False(svc.Restarted);

        // Переключение сессии не переносит карточку в другую проверку или чужой отчёт.
        main.Session = new TuneSession { Profile = TestProfiles.Load("desktop-rtx") };
        Assert.False(main.Home.HasUniversalSummary);
        Assert.Null(main.Home.UniversalSummary);
        Assert.False(CompareViewModel.ForSession(main, main.Session).HasUniversalSummary);
        Assert.Equal(text, compare.UniversalSummary);
    }

    [Fact]
    public async Task CheckOnlyDoesNotInventFreeSpaceOrDatesFromIncompleteEvidence()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => throw new InvalidOperationException());
        svc.Profile.CollectedAt = TestProfiles.Now;
        svc.Profile.Os.LastUpdateInstalled = TestProfiles.Now.AddDays(1).Date;
        svc.Profile.SystemDisk!.FreeGb = 0;
        svc.Profile.SystemDisk.AvailableFreeBytes = null;
        svc.Profile.Background.HeavyProcesses.Add(new ProcessUsage { Name = "Unknown", Pid = 3, CpuPercent = 130 });
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        Assert.Same(main.Analysis, main.CurrentPage);
        var text = Assert.IsType<string>(main.Home.UniversalSummary);
        Assert.Contains("место на диске Windows неизвестно", text);
        Assert.Contains("Нет надёжной даты", text);
        Assert.Contains("Влияние фона на FPS не измерено", text);
        Assert.Empty(svc.Journal.GetAll());
        main.Session = null;
        Assert.False(main.Home.HasUniversalSummary);
    }

    [Fact]
    public async Task LowLatencyOneClickKeepsNetworkMouseAndMpoManualEvenWhenAllFourAreSuggested()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var adapter = svc.Profile.Network.Single();
        adapter.RssEnabled = false;
        adapter.EnergySavingKeywords.Add("*EEE");
        svc.Profile.Input.MouseAcceleration = true;
        var main = new MainViewModel(svc);
        main.Home.SelectedGoal = main.Home.Goals.Single(g => g.Goal == UserGoal.LowLatency);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        await ViewModelTests.WaitForPage<CompareViewModel>(main, 30000);
        var s = main.Session!;
        var plan = svc.Workflow.BuildPlan(s);
        var choices = AutoSetupViewModel.Candidates(main, s);
        string[] manual = [FixIds.NetRssOn, FixIds.NetEeeOff, FixIds.MouseAccelOff, FixIds.MpoReset];
        foreach (var id in manual)
        {
            var item = Assert.Single(plan.Fixes, f => f.Fix.Id == id);
            Assert.True(AutoFixPolicy.IsCandidate(item));
            Assert.False(AutoFixPolicy.IsUnattended(item));
            Assert.False(Assert.Single(choices, f => f.Id == id).IsSelected);
            Assert.DoesNotContain(id, s.SelectedFixIds);
            Assert.DoesNotContain(id, s.AppliedFixIds);
        }
        Assert.NotEmpty(s.AppliedFixIds);
        Assert.DoesNotContain(svc.Journal.GetAll(), row => manual.Contains(row.FixId) || row.Type == ChangeType.NetAdapter);
        Assert.All(svc.Journal.GetAll().Where(row => row.FixId.StartsWith("TWEAK_")), row =>
            Assert.Contains(row.FixId, new[] { "TWEAK_NO_GAMEBAR_BUTTON", "TWEAK_NO_TRANSPARENCY" }));
        Assert.False(s.RebootRequired);
        Assert.False(svc.Restarted);
    }

    [Fact]
    public void NewSafeActionCannotSilentlyJoinUnattendedPlan()
    {
        var choice = new PlannedFix { Fix = new UnreviewedFix(), Selected = true };
        Assert.True(AutoFixPolicy.IsCandidate(choice));
        Assert.False(AutoFixPolicy.IsUnattended(choice));
    }

    private sealed class UnreviewedFix : FixBase
    {
        public override string Id => "FUTURE_ACTION";
        public override string Title => "Непроверенное действие";
        public override string Explanation => "";
        public override FixCategory Category => FixCategory.Background;
        public override bool IsAlreadyApplied(SystemProfile p) => false;
        protected override void Execute(ChangeContext ctx) => throw new InvalidOperationException();
    }
}
