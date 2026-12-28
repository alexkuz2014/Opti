using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Maximum;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public class MaximumTests
{
    private sealed class FakeDrivers : IDriverUpdater
    {
        public int Calls { get; private set; }
        public Task<DriverUpdateReport> UpdateAsync(IProgress<string>? progress, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new DriverUpdateReport { Installed = { "Chipset" }, RebootRequired = true });
        }
    }

    private sealed class FakeTarget : ICleanupTarget
    {
        public string Id => "fake";
        public string Title => "Временные файлы";
        public string Description => "";
        public bool DefaultSelected => true;
        public string? Caution => null;
        public string? ManualUri => null;
        public int CleanCalls { get; private set; }
        public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => Task.FromResult(new CleanupEstimate(100, 1));
        public Task<CleanupResult> CleanAsync(CancellationToken ct = default)
        {
            CleanCalls++;
            return Task.FromResult(new CleanupResult { FreedBytes = 100, Deleted = 1 });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyEntryPoint_OnlyEnablesImmediateJournaledTweaks(bool updateDrivers)
    {
        var registry = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var tweaks = new TweakService(registry, journal);
        var drivers = new FakeDrivers();
        var target = new FakeTarget();
        int lists = 0;
        var opt = new MaxOptimizer(tweaks, () => { lists++; return new[] { target }; }, drivers, 26100);
        var result = await opt.RunAsync("s", null, null, updateDrivers, CancellationToken.None);

        Assert.False(result.RebootRequired);
        Assert.False(result.Canceled);
        Assert.Equal("good", Assert.Single(result.Steps).Tone);
        Assert.Equal(0, lists);
        Assert.Equal(0, target.CleanCalls);
        Assert.Equal(0, drivers.Calls);
        Assert.True(tweaks.IsOn(TweakCatalog.Find("NO_GAMEBAR_BUTTON")!));
        Assert.False(tweaks.IsOn(TweakCatalog.Find("NO_UPDATE_SHARING")!));
        Assert.False(tweaks.IsOn(TweakCatalog.Find("FAST_MENUS")!));
        Assert.False(tweaks.IsOn(TweakCatalog.Find("MMCSS_GAMES")!));
        Assert.NotEmpty(journal.GetAll());
        Assert.All(journal.GetAll(), r =>
        {
            Assert.Equal("s", r.SessionId);
            Assert.Equal(ChangeType.Registry, r.Type);
            var t = Assert.Single(TweakCatalog.All, t => t.FixId == r.FixId);
            Assert.Equal(TweakApplyMode.Immediate, t.ApplyMode);
            Assert.NotEqual(EvidenceLevel.Hypothesis, t.Evidence);
            Assert.Contains(result.Steps[0].Details, d => d.Contains(t.Title));
        });

        var again = await opt.RunAsync("other", null, null, CancellationToken.None);
        Assert.Equal("neutral", Assert.Single(again.Steps).Tone);
        Assert.DoesNotContain(journal.GetAll(), r => r.SessionId == "other");
        var rollback = new RollbackService(registry, journal).RollbackSession("s");
        Assert.Empty(rollback.Errors);
        Assert.Empty(map[ChangeType.Registry].Snapshot());
    }

    [Fact]
    public void LegacyDriverFlag_CannotEnableUpdates_AndDisappearsOnSave()
    {
        using var dir = new TempDirectory();
        string path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, """{"maxIncludeDrivers":true,"measureRuns":4}""");
        var settings = OptiSettings.Load(path);
        Assert.Equal(4, settings.MeasureRuns);
        Assert.False(settings.MaxIncludeDrivers);
        settings.MaxIncludeDrivers = true;
        Assert.False(settings.MaxIncludeDrivers);
        settings.Save(path);
        Assert.DoesNotContain("maxIncludeDrivers", File.ReadAllText(path));
    }

    [Fact]
    public async Task FailedTweak_IsReportedAndDoesNotStopTheNextOne()
    {
        var registry = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var opt = new MaxOptimizer(new TweakService(registry, journal), 26100);
        int attempts = 0;
        map[ChangeType.Registry].FailWriteWhen = _ => ++attempts == 1;
        var result = await opt.RunAsync("s", null, null, CancellationToken.None);
        var step = Assert.Single(result.Steps);
        Assert.Equal("warn", step.Tone);
        Assert.Contains(step.Details, d => d.Contains("Отказ записи"));
        Assert.Contains(step.Details, d => d.StartsWith("включено:"));
        Assert.NotEmpty(journal.GetAll());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_StopsBeforeNextTweak_AndKeepsAnyCompletedWorkVisible(bool cancelBeforeStart)
    {
        var registry = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var drivers = new FakeDrivers();
        var target = new FakeTarget();
        var opt = new MaxOptimizer(new TweakService(registry, journal), () => new[] { target }, drivers, 26100);
        using var cts = new CancellationTokenSource();
        if (cancelBeforeStart) cts.Cancel();
        else map[ChangeType.Registry].FailWriteWhen = _ => { cts.Cancel(); return false; };
        var result = await opt.RunAsync("s", null, null, true, cts.Token);

        Assert.True(result.Canceled);
        Assert.False(result.RebootRequired);
        Assert.Equal(0, drivers.Calls);
        Assert.Equal(0, target.CleanCalls);
        if (cancelBeforeStart)
        {
            Assert.Empty(result.Steps);
            Assert.Empty(journal.GetAll());
        }
        else
        {
            var step = Assert.Single(result.Steps);
            Assert.Equal("warn", step.Tone);
            var changed = Assert.Single(journal.GetAll());
            Assert.Contains(FixIds.Title(changed.FixId), Assert.Single(step.Details));
            Assert.Single(new RollbackService(registry, journal).RollbackSession("s").Restored);
            Assert.Empty(map[ChangeType.Registry].Snapshot());
        }
    }

    // ---------- Разбор ответа Центра обновления ----------

    [Fact]
    public void DriverScriptOutput_IsParsed()
    {
        var r = WindowsUpdateDriverUpdater.Parse(true, "{\"Installed\":[\"Realtek Audio\",\"Intel Chipset\"],\"Failed\":\"Bad driver\",\"Skipped\":[\"NVIDIA GeForce\"],\"Reboot\":true}\r\n", "");
        Assert.Equal(2, r.Installed.Count);
        Assert.Equal(new[] { "Bad driver" }, r.Failed);          // единственный элемент PowerShell выводит строкой, а не массивом
        Assert.Equal(new[] { "NVIDIA GeForce" }, r.SkippedDisplay);
        Assert.True(r.RebootRequired);
        Assert.Null(r.Error);
    }

    [Theory]
    [InlineData(false, "", "Доступ запрещён", "Доступ запрещён")]
    [InlineData(true, "", "", "Центр обновления не вернул ответ")]
    [InlineData(true, "не json", "", "Не удалось разобрать")]
    public void DriverScriptOutput_ErrorsAreReadable(bool ok, string stdout, string stderr, string expected) =>
        Assert.Contains(expected, WindowsUpdateDriverUpdater.Parse(ok, stdout, stderr).Error);

    // ---------- Полный сценарий одной кнопки ----------

    [Fact]
    public void CancelExtras_DisablesRepeatRequestsButStaysBusyUntilTheStepReturns()
    {
        using var dir = new TempDirectory();
        var page = new MaxRunViewModel(new MainViewModel(new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8)));
        bool notified = false;
        page.CancelCommand.CanExecuteChanged += (_, _) => notified = true;
        Assert.True(page.CancelCommand.CanExecute(null));
        page.CancelCommand.Execute(null);
        Assert.True(notified);
        Assert.True(page.Token.IsCancellationRequested);
        Assert.False(page.CancelCommand.CanExecute(null));
        Assert.True(page.IsBusy);
        Assert.Contains("текущего шага", page.Status);
        page.Finish();
        page.CancelCommand.Execute(null);
        Assert.False(page.IsBusy);
        Assert.Equal("Остановлено", page.Status);
    }

    [Theory]
    [InlineData(Palette.Good, true, "Готово")]
    [InlineData(Palette.Warn, true, "приостановлен")]
    [InlineData(Palette.Bad, true, "приостановлен")]
    [InlineData(Palette.Good, false, "Не удалось завершить")]
    public void FinishedExtras_CannotBeCanceledOrMisreportFailure(string tone, bool saved, string status)
    {
        using var dir = new TempDirectory();
        var page = new MaxRunViewModel(new MainViewModel(new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8)));
        page.Add(new MaxStep { Tone = tone });
        page.Finish(saved);
        Assert.False(page.IsBusy);
        Assert.False(page.CancelCommand.CanExecute(null));
        page.CancelCommand.Execute(null);
        Assert.False(page.Token.IsCancellationRequested);
        Assert.Contains(status, page.Status);
    }

    [Fact]
    public void ApplyReport_UnverifiedAndIncompleteCompensationNeverLookSuccessful()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        var change = new ChangeRecord
        {
            Type = ChangeType.Registry, SessionId = "s", FixId = FixIds.MpoReset, Target = "test",
            Before = StateValue.DWord(5), Previous = StateValue.DWord(3), After = StateValue.Missing,
        };
        var report = new ApplyReport { SessionId = "s", RebootRequired = true };
        report.Results.Add(new FixApplyResult(change.FixId, FixOutcome.Unverified, [change]) { Unverified = [change] });
        var page = new ApplyViewModel(main, report);
        Assert.Equal(Palette.Warn, Assert.Single(page.Log).Color);
        Assert.Contains("проверки", page.Log[0].Status);
        Assert.Contains(page.Log[0].Details, line => line.Contains("DWord:3 → <нет>"));
        Assert.True(page.RebootRequired);
        Assert.False(svc.Restarted);

        report.Results.Add(new FixApplyResult(change.FixId, FixOutcome.Failed, [change], "конфликт"));
        page = new ApplyViewModel(main, report);
        Assert.Equal(Palette.Bad, page.Log.Last().Color);
        Assert.Contains("не завершён", page.Headline);
        Assert.Contains(page.Log.Last().Details, line => line.Contains("конфликт"));
    }

    [Fact]
    public async Task IncompleteCompensation_PausesBeforeExtrasAndLeavesManualMeasurementAvailable()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8);
        // Два независимых параметра одного исправления: сначала режим питания, затем лимит процессора от сети.
        svc.Profile.Power.AcMaxProcessorState = 80;
        string limit = Targets.PowerAc(svc.Profile.Power.ActiveSchemeGuid!,
            Opti.Fixes.Catalog.PowerGuids.SubProcessor, Opti.Fixes.Catalog.PowerGuids.ProcThrottleMax);
        var power = svc.Map[ChangeType.PowerSetting];
        power.Seed(limit, StateValue.Str("80"));
        int overlayAttempts = 0, limitAttempts = 0;
        power.FailWriteWhen = target =>
        {
            if (target == Targets.PowerOverlay) return ++overlayAttempts > 1;
            if (target != limit) return false;
            limitAttempts++;
            return true;
        };
        var main = new MainViewModel(svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        var apply = await ViewModelTests.WaitForPage<ApplyViewModel>(main);
        Assert.Contains("не завершён", apply.Headline);
        Assert.True(apply.SuggestRollback);
        Assert.False(svc.Awake);
        Assert.False(svc.Restarted);
        var saved = svc.Workflow.Store.Load(main.Session!.Id)!;
        Assert.False(saved.AutoMode);
        Assert.Null(saved.MaxSteps);
        Assert.Empty(saved.After);
        Assert.DoesNotContain(FixIds.GameDvrOff, saved.AppliedFixIds);
        Assert.DoesNotContain(FixIds.PowerAcTuning, saved.AppliedFixIds);
        Assert.Equal(2, overlayAttempts);
        Assert.Equal(1, limitAttempts);
        Assert.Contains(svc.Journal.GetAll(), r => r.FixId == FixIds.PowerAcTuning && r.Target == Targets.PowerOverlay && !r.RolledBack);
        apply.ContinueCommand.Execute(null);
        Assert.False(Assert.IsType<MeasureViewModel>(main.CurrentPage).AutoRun);
    }

    [Fact]
    public async Task HistoryRollback_PreventsCompetingNavigationAndNewAutomaticWrites()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        svc.Tweaks.Enable(TweakCatalog.Find("NO_TRANSPARENCY")!, main.Session!.Id);
        main.Navigate(main.History);
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.Confirm = (_, _) => confirm.Task;
        var rollback = main.History.RollbackAllCommand.ExecuteAsync(null);
        try
        {
            Assert.True(main.History.IsBusy);
            main.NavigateToCommand.Execute(main.Nav[0]);
            Assert.Same(main.History, main.CurrentPage);
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(main.Session));
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunMaximumExtrasAsync(main.Session));
        }
        finally
        {
            confirm.SetResult(false);
            await rollback;
        }
        Assert.False(main.History.IsBusy);
        main.NavigateToCommand.Execute(main.Nav[0]);
        Assert.Same(main.Home, main.CurrentPage);
    }

    [Fact]
    public async Task UnsupportedBenchmark_PrimaryButtonMakesNoWritesAndClearsPreviousResult()
    {
        using var dir = new TempDirectory();
        int runs = 0;
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => { runs++; return 8; });
        var main = new MainViewModel(svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        await ViewModelTests.WaitForPage<CompareViewModel>(main);
        Assert.True(main.Nav[3].IsEnabled);
        int beforeRuns = runs;
        int beforeChanges = svc.Journal.GetAll().Count;

        main.Navigate(main.Home);
        svc.ModeAvailable = mode => mode == MeasureMode.Game;
        await main.Home.MaximumCommand.ExecuteAsync(null);

        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.Contains("недоступен", main.Toast);
        Assert.False(main.Nav[3].IsEnabled);
        Assert.Null(main.Compare);
        Assert.Equal(beforeRuns, runs);
        Assert.Equal(beforeChanges, svc.Journal.GetAll().Count);
        Assert.False(svc.Awake);
    }

    [Theory]
    [InlineData(false, false)] // Нет запланированных исправлений.
    [InlineData(true, false)]  // Частоту уже изменили после составления профиля.
    [InlineData(true, true)]   // Единственная запись не удалась.
    public async Task NoAutomaticWrites_NoAfterBenchmarkOrPerformanceClaim(bool displaySelected, bool fails)
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8);
        svc.Settings.ExcludedFixIds = svc.Workflow.Catalog.Where(f => !displaySelected || f.Id != FixIds.DisplayMaxHz)
            .Select(f => f.Id).ToList();
        foreach (var id in new[] { "NO_GAMEBAR_BUTTON", "NO_TRANSPARENCY" })
        {
            var v = Assert.Single(TweakCatalog.Find(id)!.Values);
            svc.Map[ChangeType.Registry].Seed(Targets.Reg(v.Key, v.Name), new StateValue(true, v.Kind, v.On));
        }
        var display = Assert.Single(svc.Profile.Displays);
        if (fails) svc.Map[ChangeType.Display].FailWriteWhen = _ => true;
        else svc.Map[ChangeType.Display].Seed(Targets.DisplayRefresh(display.DeviceName),
            StateValue.Str(display.MaxHzAtCurrentResolution.ToString()));
        var main = new MainViewModel(svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        if (fails)
        {
            var apply = await ViewModelTests.WaitForPage<ApplyViewModel>(main);
            Assert.Contains("нет подтверждённых записей", apply.Headline);
            Assert.DoesNotContain("не изменены", apply.Headline);
            Assert.False(apply.SuggestRollback);
            Assert.Equal(Palette.Bad, Assert.Single(apply.Log, item => item.Status == "не применилось").Color);
            apply.ContinueCommand.Execute(null);
            Assert.Same(main.History, main.CurrentPage);
        }
        else
        {
            await ViewModelTests.WaitForPage<AnalysisViewModel>(main);
            Assert.Contains("не изменены", main.Toast);
        }
        var saved = svc.Workflow.Store.Load(main.Session!.Id)!;
        Assert.Equal(displaySelected ? 2 : 0, saved.Before.Count);
        Assert.Empty(saved.After);
        Assert.Empty(saved.AppliedFixIds);
        Assert.DoesNotContain(svc.Journal.GetAll(), r => !r.RolledBack);
        Assert.False(saved.AutoMode);
        Assert.Null(main.Compare);
        Assert.False(svc.Awake);
    }

    [Fact]
    public async Task EmptyFixPlan_WithPendingImmediateTweaks_StillMeasuresThoseChanges()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8);
        svc.Settings.ExcludedFixIds = svc.Workflow.Catalog.Select(f => f.Id).ToList();
        var main = new MainViewModel(svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        await ViewModelTests.WaitForPage<CompareViewModel>(main);
        Assert.Empty(main.Session!.AppliedFixIds);
        Assert.Equal(2, main.Session.After.Count);
        Assert.NotEmpty(svc.Journal.GetAll());
        Assert.All(svc.Journal.GetAll(), r => Assert.StartsWith("TWEAK_", r.FixId));
        Assert.False(svc.Awake);
    }

    [Theory]
    [InlineData("laptop-optimus", false)]
    [InlineData("desktop-rtx", true)]
    public async Task ExplicitNoTest_DoesNotStartAfterWithExistingBaseline(string profile, bool reboot)
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, profile, _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Analysis.MeasureBeforeCommand.Execute(null);
        var before = Assert.IsType<MeasureViewModel>(main.CurrentPage);
        before.SelectedMode = before.Modes.First(m => m.Mode == MeasureMode.Synthetic);
        await before.StartCommand.ExecuteAsync(null);
        await before.FinishCommand.ExecuteAsync(null);
        Assert.NotEmpty(main.Session!.Before);

        main.Navigate(main.Analysis);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        if (reboot) setup.OptionalFixes.Single(f => f.Id == FixIds.MpoReset).IsSelected = true;
        setup.SelectedLevel = setup.Levels.Single(l => l.Level == TestLevel.None);
        await setup.StartCommand.ExecuteAsync(null);
        var apply = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(reboot, apply.RebootRequired);
        if (reboot)
        {
            main.Session.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-3);
            svc.Workflow.Store.Save(main.Session);
            main = new MainViewModel(svc);
            await main.InitializeAsync();
            apply = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Contains("не будет", apply.NextText);
        }

        apply.ContinueCommand.Execute(null);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Equal(SessionStage.Closed, main.Session!.Stage);
        Assert.Empty(main.Session.After);
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task PostRebootEmptyJournal_HomeCannotResumeAComparisonWithoutChanges()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "desktop-rtx", _ => 8);
        var pending = new TuneSession
        {
            Profile = svc.Profile, AutoMode = true, Stage = SessionStage.AwaitingReboot,
            AppliedAt = RebootHelper.LastBootTime.AddMinutes(-3), Before = { new() { Label = "до" } },
        };
        svc.Workflow.Store.Save(pending);
        var main = new MainViewModel(svc);
        await main.InitializeAsync();
        var post = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(Palette.Neutral, Assert.Single(post.PostRebootItems).Color);
        var saved = svc.Workflow.Store.Load(pending.Id)!;
        Assert.False(saved.AutoMode);
        Assert.True(saved.SkipMeasure);
        main.Navigate(main.Home);
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Empty(main.Session!.After);
    }

    [Fact]
    public void PostRebootReadErrors_ReplaceEarlierSuccessAndPauseAutomaticComparison()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "desktop-rtx", _ => 8);
        var session = new TuneSession { Profile = svc.Profile, AutoMode = true, MeasureMode = MeasureMode.Synthetic,
            Before = { new() { Label = "до" } } };
        var main = new MainViewModel(svc) { Session = session };
        var apply = new ApplyViewModel(main, null);
        apply.FillPostReboot(new PostRebootReport { Verified = 1 });
        apply.FillPostReboot(new PostRebootReport { Verified = 1, ReadErrors = { "Журнал событий: нет доступа" } });
        Assert.DoesNotContain(apply.PostRebootItems, item => item.Color == Palette.Good || item.Status == "всё в порядке");
        Assert.Contains(apply.PostRebootItems, item => item.Title == "Проверка недоступна" && item.Status.Contains("нет доступа"));
        Assert.Contains("приостановлен", apply.NextText);
        main.Navigate(apply);
        apply.ContinueCommand.Execute(null);
        Assert.False(Assert.IsType<MeasureViewModel>(main.CurrentPage).AutoRun);
    }

    [Fact]
    public async Task RollbackOlderLayer_DoesNotCountNewerSettingAsRestored()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var target = Targets.Reg(@"HKCU\Software\OptiTest", "v");
        var backends = svc.Workflow.BackendsForRollback;
        new ChangeContext(backends, svc.Journal, main.Session!.Id, "old", svc.Profile)
            .Set(ChangeType.Registry, target, StateValue.DWord(1));
        new ChangeContext(backends, svc.Journal, "later", "new", svc.Profile)
            .Set(ChangeType.Registry, target, StateValue.DWord(2));
        var apply = new ApplyViewModel(main, null);
        main.Navigate(apply);
        await apply.RollbackCommand.ExecuteAsync(null);
        Assert.Contains("Восстановлено настроек: 0", main.Toast);
        Assert.Contains("Снято старых записей: 1", main.Toast);
        Assert.Equal(StateValue.DWord(2), svc.Map[ChangeType.Registry].Read(target));
    }

    [Fact]
    public async Task OneButton_MeasuresAndAppliesOnlyReversibleChanges_ThenRollbackRestoresAllBackends()
    {
        using var dir = new TempDirectory();
        var drivers = new FakeDrivers();
        var target = new FakeTarget();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", n => n < 2 ? 8.5 : 7.0) { DriverUpdater = drivers };
        svc.Settings.MaxIncludeDrivers = true;
        svc.Cleanup.Add(target);
        var main = new MainViewModel(svc);
        var before = svc.Map.ToDictionary(kv => kv.Key, kv => kv.Value.Snapshot().OrderBy(x => x.Key).ToList());

        await main.Home.MaximumCommand.ExecuteAsync(null);
        var compare = await ViewModelTests.WaitForPage<CompareViewModel>(main);
        var s = main.Session!;
        Assert.True(s.Maximum);
        Assert.Equal(UserGoal.Smoothness, s.Goal);
        Assert.Equal(2, s.Before.Count);
        Assert.Equal(2, s.After.Count);
        Assert.False(svc.Restarted);
        Assert.False(svc.Awake);
        Assert.Equal(0, target.CleanCalls);
        Assert.Equal(0, drivers.Calls);
        Assert.Contains(FixIds.DisplayMaxHz, s.AppliedFixIds);
        Assert.DoesNotContain(FixIds.ObsGameCapture, s.AppliedFixIds);
        Assert.DoesNotContain(FixIds.PowerThrottlingOff, s.AppliedFixIds);
        Assert.Equal(Assert.Single(s.MaxSteps!).Title, Assert.Single(compare.MaxSteps).Title);
        Assert.Contains(svc.Journal.GetAll(), r => r.FixId == "TWEAK_NO_TRANSPARENCY" && r.SessionId == s.Id);
        Assert.False(svc.Tweaks.IsOn(TweakCatalog.Find("NO_UPDATE_SHARING")!));

        await compare.RollbackSessionCommand.ExecuteAsync(null);
        Assert.All(svc.Journal.GetAll(), r => Assert.True(r.RolledBack));
        foreach (var (type, backend) in svc.Map)
            Assert.Equal(before[type], backend.Snapshot().OrderBy(x => x.Key).ToList());
    }

    [Fact]
    public async Task RequiredRestart_WaitsForUser_AndNeedsConfirmationEvenAfterDeferral()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "desktop-rtx", _ => 10);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        var mpo = Assert.Single(setup.OptionalFixes, f => f.Id == FixIds.MpoReset);
        Assert.False(mpo.IsSelected);
        mpo.IsSelected = true;
        await setup.StartCommand.ExecuteAsync(null);
        var apply = await ViewModelTests.WaitForPage<ApplyViewModel>(main);
        Assert.True(apply.RebootRequired);
        Assert.Equal(SessionStage.AwaitingReboot, main.Session!.Stage);
        Assert.Empty(main.Session.After);
        Assert.Contains(FixIds.MpoReset, main.Session.AppliedFixIds);
        Assert.DoesNotContain(FixIds.BcdTimersReset, main.Session.AppliedFixIds);
        Assert.False(svc.Restarted);
        Assert.False(svc.Awake);
        await main.StartAutoFlowAsync();
        Assert.Same(apply, main.CurrentPage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(main.Session));
        Assert.Equal(SessionStage.AwaitingReboot, main.Session.Stage);

        svc.ConfirmAnswer = false;
        await apply.RebootNowCommand.ExecuteAsync(null);
        Assert.False(svc.Restarted);
        apply.RebootLaterCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        svc.ConfirmAnswer = true;
        await apply.RebootNowCommand.ExecuteAsync(null);  // прежняя страница больше не активна
        Assert.False(svc.Restarted);
        main.Home.ContinueSessionCommand.Execute(null);
        var resumed = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.False(svc.Restarted);
        await resumed.RebootNowCommand.ExecuteAsync(null);
        Assert.True(svc.Restarted);
    }

    // В dev.72 максимум мог оставить ожидающую перезагрузки запись MPO. Воспроизводим
    // такую сессию напрямую, не разрешая новой кнопке повторить этот сценарий.
    internal static async Task<ApplyViewModel> LegacyMaximumWithRestart(MainViewModel main)
    {
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Analysis.MeasureBeforeCommand.Execute(null);
        var before = Assert.IsType<MeasureViewModel>(main.CurrentPage);
        await before.StartCommand.ExecuteAsync(null);
        await before.FinishCommand.ExecuteAsync(null);
        var session = main.Session!;
        session.Maximum = session.AutoMode = true;
        var report = main.Services.Workflow.Apply(session, [new Opti.Fixes.Catalog.MpoResetFix(), new Opti.Fixes.Catalog.GameModeOnFix()]);
        Assert.True(report.RebootRequired);
        await main.RunMaximumExtrasAsync(session);
        var page = new ApplyViewModel(main, report);
        main.Navigate(page);
        return page;
    }

    [Fact]
    public async Task CanceledAutoCycle_DoesNotResumeBenchmarkAfterAnIndependentRestart()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(main.CurrentPage) && main.CurrentPage is MaxRunViewModel page)
                page.CancelCommand.Execute(null);
        };
        Assert.True((await LegacyMaximumWithRestart(main)).RebootRequired);
        var s = svc.Workflow.Store.Load(main.Session!.Id)!;
        Assert.False(s.AutoMode);
        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-3);
        svc.Workflow.Store.Save(s);

        var resumed = new MainViewModel(svc);
        await resumed.InitializeAsync();
        var post = Assert.IsType<ApplyViewModel>(resumed.CurrentPage);
        Assert.Empty(resumed.Session!.After);
        post.ContinueCommand.Execute(null);
        Assert.False(Assert.IsType<MeasureViewModel>(resumed.CurrentPage).AutoRun);
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task CancelDuringExtras_PausesAutoCycleAndPersistsExistingFixesForManualRollback()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        bool preventedLeaving = false;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(main.CurrentPage) || main.CurrentPage is not MaxRunViewModel page) return;
            main.NavigateToCommand.Execute(main.Nav[0]);
            preventedLeaving = ReferenceEquals(main.CurrentPage, page);
            page.CancelCommand.Execute(null);
        };
        await main.Home.MaximumCommand.ExecuteAsync(null);
        var apply = await ViewModelTests.WaitForPage<ApplyViewModel>(main);
        Assert.True(preventedLeaving);
        Assert.True(apply.SuggestRollback);
        Assert.Contains("остановлена", apply.Headline);
        Assert.False(svc.Restarted);
        Assert.False(svc.Awake);
        var saved = svc.Workflow.Store.Load(main.Session!.Id)!;
        Assert.False(saved.AutoMode);
        Assert.Empty(saved.After);
        Assert.Contains(FixIds.DisplayMaxHz, saved.AppliedFixIds);
        Assert.DoesNotContain(svc.Journal.GetAll(), r => r.FixId.StartsWith("TWEAK_"));
        await apply.RollbackCommand.ExecuteAsync(null);
        Assert.All(svc.Journal.GetAll(), r => Assert.True(r.RolledBack));
    }

    [Fact]
    public async Task DirectMaxWithStaleIds_CannotBypassPlanExclusionsOrManualGates()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "desktop-rtx", _ => 10);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var s = main.Session!;
        s.AutoFixIds = svc.Workflow.Catalog.Select(f => f.Id).ToList();
        s.Maximum = true;
        s.SkipMeasure = true;
        svc.Settings.ExcludedFixIds.Add(FixIds.MpoReset);

        await main.RunAutoFlowAsync(s);
        Assert.NotEmpty(s.AppliedFixIds);
        Assert.DoesNotContain(FixIds.MpoReset, s.SelectedFixIds);
        Assert.DoesNotContain(FixIds.HagsAb, s.SelectedFixIds);
        Assert.DoesNotContain(FixIds.BcdTimersReset, s.SelectedFixIds);
        Assert.DoesNotContain(FixIds.StartupDisable, s.SelectedFixIds);
        Assert.False(s.RebootRequired);
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task GuidedMode_AllowsExplicitModerateChoiceButNotSecurityOrBootChanges()
    {
        using var dir = new TempDirectory();
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => 10);
        var main = new MainViewModel(svc);
        main.Home.SelectedGoal = GoalOption.All.Single(g => g.Goal == UserGoal.MaxFps);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        var moderate = Assert.Single(setup.Fixes, f => f.Id == FixIds.PowerThrottlingOff);
        Assert.False(moderate.IsSelected);
        setup.ClearAllCommand.Execute(null);
        moderate.IsSelected = true;
        setup.SelectedLevel = setup.Levels.Single(level => level.Level == TestLevel.None);
        await setup.StartCommand.ExecuteAsync(null);
        Assert.Equal(new[] { FixIds.PowerThrottlingOff }, main.Session!.AppliedFixIds);
        Assert.False(svc.Restarted);

        foreach (string profile in new[] { "desktop-rtx", "revios" })
        {
            var p = TestProfiles.Load(profile);
            var session = new TuneSession { Profile = p, Findings = TestProfiles.Findings(p).ToList() };
            Assert.DoesNotContain(AutoSetupViewModel.Candidates(main, session),
                item => item.Fix.TouchesBcd || item.Id == FixIds.RegistrySecurityDefaults);
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opti-max-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    }
}
