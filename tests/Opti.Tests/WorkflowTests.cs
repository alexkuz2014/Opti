using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class WorkflowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-wf-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class FakeScheduler : IResumeScheduler
    {
        public string? Scheduled;
        public void ScheduleOnLogon(string exePath, string arguments) => Scheduled = exePath + " " + arguments;
        public void Cancel() => Scheduled = null;
        public bool IsScheduled() => Scheduled is not null;
    }

    private sealed class FakeCrashes : IResumeScheduler, ICrashEventSource
    {
        public List<CrashEvent> Events { get; } = new();
        public IReadOnlyList<CrashEvent> Since(DateTimeOffset time) => Events.Where(e => e.Time >= time).ToList();
        public void ScheduleOnLogon(string exePath, string arguments) { }
        public void Cancel() { }
        public bool IsScheduled() => false;
    }

    // Запись состоялась, но первая проверка недоступна. До следующей проверки возможна и ручная правка.
    private sealed class UnverifiedRegistry(InMemoryBackend registry, string target, bool conflict) : IStateBackend
    {
        private bool _written;
        private bool _failNextRead;
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string key)
        {
            if (key == target && _failNextRead)
            {
                _failNextRead = false;
                throw new IOException("Повторное чтение недоступно");
            }
            return registry.Read(key);
        }

        public void Write(string key, StateValue value)
        {
            registry.Write(key, value);
            if (key != target || _written) return;
            _written = _failNextRead = true;
            if (conflict) registry.Seed(key, StateValue.DWord(9));
        }
    }

    private (TuneWorkflow Wf, Dictionary<ChangeType, InMemoryBackend> Map, FakeScheduler Sched, FakeCrashes Crashes, TuneSession Session) Create(string profileName, UserGoal goal, OptiSettings? settings = null)
    {
        var profile = TestProfiles.Load(profileName);
        var reg = ProfileSeeder.CreateEmulation(profile, out var map);
        var sched = new FakeScheduler();
        var crashes = new FakeCrashes();
        var wf = new TuneWorkflow(settings ?? new OptiSettings(), new SessionStore(Path.Combine(_dir, "sessions")), reg, new InMemoryChangeJournal(), null, sched, crashes);
        var s = wf.StartSession(SystemAnalyzer.FromProfile(profile), goal);
        return (wf, map, sched, crashes, s);
    }

    private static List<MeasurementRun> Runs(double baseMs, double spikeMs, int seed, int n = 3, int frames = 6000) =>
        Enumerable.Range(0, n).Select(i =>
        {
            var rng = new Random(seed + i);
            var ft = Enumerable.Range(0, frames).Select(_ => baseMs + (rng.NextDouble() - 0.5) * 2 + (rng.NextDouble() < 0.02 ? spikeMs : 0)).ToList();
            return new MeasurementRun { Label = $"r{seed + i}", FrameTimesMs = ft, Conditions = new RunConditions { ProcessName = "bench", OnAcPower = true } };
        }).ToList();

    [Fact]
    public void FullScenario_RebootContinuation_SelfCheck_Compare()
    {
        var (wf, map, sched, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        wf.RecordBefore(s, Runs(8.5, 25, 1));
        var plan = wf.BuildPlan(s);
        // The user explicitly opts into MPO after reviewing the observed value.
        Assert.False(plan.Fixes.Single(f => f.Fix.Id == FixIds.MpoReset).Selected);
        var fixes = plan.Fixes.Where(f => (f.Selected || f.Fix.Id == FixIds.MpoReset) && !f.ApplySeparately).Select(f => f.Fix).ToList();
        var report = wf.Apply(s, fixes, resumeExe: @"C:\Program Files\Opti\Opti.exe");

        Assert.True(report.RebootRequired);                    // MPO / BCD требуют перезагрузки
        Assert.Equal(SessionStage.AwaitingReboot, s.Stage);
        Assert.NotNull(sched.Scheduled);
        Assert.Contains(FixIds.MpoReset, s.AppliedFixIds);

        // «Перезагрузка»: момент применения раньше последней загрузки
        Assert.Null(wf.ResumeIfRebooted(s));                    // перезагрузки ещё не было
        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5);
        var check = wf.ResumeIfRebooted(s);
        Assert.NotNull(check);
        Assert.True(check!.Healthy);
        Assert.True(check.Verified > 0);
        Assert.Null(sched.Scheduled);                           // задача продолжения снята
        Assert.Equal(SessionStage.VerifiedAfterReboot, s.Stage);

        wf.RecordAfter(s, Runs(7.0, 8, 100));
        var cmp = wf.Compare(s);
        Assert.Equal(Recommendation.Keep, cmp.Recommendation);
        Assert.Equal(SessionOutcome.Improved, s.Outcome);

        // Сессия сохраняется и читается обратно
        var loaded = wf.Store.Load(s.Id)!;
        Assert.Equal(SessionStage.Compared, loaded.Stage);
        Assert.Equal(3, loaded.Before.Count);
        Assert.Equal(s.AppliedFixIds, loaded.AppliedFixIds);
    }

    [Fact]
    public void SelfCheck_DetectsNotAppliedAndCrashes()
    {
        var (wf, map, _, crashes, s) = Create("desktop-rtx", UserGoal.MaxFps);
        wf.Apply(s, new IFix[] { new MpoResetFix(), new GameModeOnFix() });
        s.Stage = SessionStage.AwaitingReboot;
        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5);
        // Кто-то вернул ключ MPO, и был синий экран
        map[ChangeType.Registry].Seed(Targets.Reg(MpoResetFix.Key, "OverlayTestMode"), StateValue.DWord(5));
        crashes.Events.Add(new CrashEvent(DateTimeOffset.Now, 1001, "BugCheck", "0x0000009f"));

        var check = wf.ResumeIfRebooted(s)!;
        Assert.Contains(check.NotApplied, x => x.Contains("OverlayTestMode"));
        Assert.True(check.SuggestRollback);
        Assert.False(check.Healthy);
    }

    [Fact]
    public void WorseResult_SuggestsRollback_AndRollbackRestores()
    {
        var (wf, map, _, _, s) = Create("desktop-rtx", UserGoal.MaxFps);
        var before = map[ChangeType.Registry].Snapshot();
        wf.RecordBefore(s, Runs(7.0, 8, 1));
        var report = wf.Apply(s, new IFix[] { new GameModeOnFix(), new MpoResetFix() });
        Assert.True(report.RebootRequired);
        // Same fake backend/restart evidence as FullScenario_RebootContinuation:
        // the compared state must have been checked after the required reboot.
        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5);
        var verification = wf.ResumeIfRebooted(s);
        Assert.NotNull(verification);
        Assert.True(verification.Healthy);
        Assert.True(verification.Verified > 0);
        wf.RecordAfter(s, Runs(8.5, 25, 50));
        var cmp = wf.Compare(s);
        Assert.Equal(Recommendation.SuggestRollback, cmp.Recommendation);

        var rb = wf.RollbackSession(s);
        Assert.Empty(rb.Errors);
        Assert.Equal(SessionOutcome.RolledBack, s.Outcome);
        Assert.Equal(before.OrderBy(k => k.Key), map[ChangeType.Registry].Snapshot().OrderBy(k => k.Key));
    }

    [Fact]
    public void NoEffect_RespectsSetting()
    {
        var (wf, _, _, _, s) = Create("desktop-rtx", UserGoal.MaxFps, new OptiSettings { RollbackWhenNoEffect = true });
        wf.RecordBefore(s, Runs(8.0, 10, 1));
        wf.RecordAfter(s, Runs(8.0, 10, 1000));
        Assert.Equal(Recommendation.SuggestRollback, wf.Compare(s).Recommendation);
        Assert.Equal(SessionOutcome.NoEffect, s.Outcome);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(24)]
    public void OneValidRun_DoesNotRecommendKeepingOrRollingBack(double afterMs)
    {
        var (wf, _, _, _, s) = Create("desktop-rtx", UserGoal.MaxFps, new OptiSettings { RollbackWhenNoEffect = true });
        wf.RecordBefore(s, Runs(12, 0, 1, 2, 400));
        var after = Runs(afterMs, 0, 3, 2, 400);
        after[1].ThermalThrottled = true;
        wf.RecordAfter(s, after);

        var comparison = wf.Compare(s);
        Assert.False(comparison.Result.Reliable);
        Assert.Equal(Recommendation.NeedMoreData, comparison.Recommendation);
        Assert.Equal(SessionOutcome.Unknown, wf.Store.Load(s.Id)!.Outcome);
        Assert.Contains("двух", comparison.Message);
        Assert.Single(comparison.Result.Metrics.First().AfterRuns);
    }

    [Fact]
    public void PostRebootFailure_PreventsKeepingEvenAFasterMeasurement()
    {
        var (wf, _, _, crashes, s) = Create("desktop-rtx", UserGoal.MaxFps);
        wf.RecordBefore(s, Runs(12, 0, 1, 2, 400));
        wf.Apply(s, [new MpoResetFix()]);
        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1);
        crashes.Events.Add(new CrashEvent(DateTimeOffset.Now, 1001, "BugCheck", "тест"));
        Assert.True(wf.ResumeIfRebooted(s)!.SuggestRollback);
        wf.RecordAfter(s, Runs(6, 0, 3, 2, 400));

        var comparison = wf.Compare(s);
        Assert.Equal(Recommendation.NeedMoreData, comparison.Recommendation);
        Assert.Equal(SessionOutcome.Unknown, s.Outcome);
        Assert.Contains("сбои", comparison.Message);
        Assert.All(comparison.Result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));

        s.Outcome = SessionOutcome.RolledBack;
        s.Stage = SessionStage.Closed;
        var history = TuneWorkflow.CompareMeasurements(s);
        Assert.Equal(Verdict.Insufficient, history.Overall);
        Assert.Equal(comparison.Result.Warnings, history.Warnings);
        Assert.Equal(SessionOutcome.RolledBack, s.Outcome);
        Assert.Equal(SessionStage.Closed, s.Stage);
    }

    [Fact]
    public void UnverifiedWrite_IsNotCountedOrAttributedToAFullSetOfFixes()
    {
        var (baseWf, map, scheduler, _, s) = Create("desktop-rtx", UserGoal.MaxFps);
        var target = Targets.Reg(MpoResetFix.Key, "OverlayTestMode");
        var backends = new BackendRegistry([new UnverifiedRegistry(map[ChangeType.Registry], target, false)]);
        var wf = new TuneWorkflow(baseWf.Settings, baseWf.Store, backends, baseWf.Journal, scheduler: scheduler);
        wf.RecordBefore(s, Runs(12, 0, 1, 2, 400));
        var report = wf.Apply(s, [new GameModeOnFix(), new MpoResetFix()], "Opti.exe");
        Assert.Equal(FixOutcome.Unverified, report.Results.Single(r => r.FixId == FixIds.MpoReset).Outcome);

        var loaded = wf.Store.Load(s.Id)!;
        Assert.Equal(FixIds.GameModeOn, Assert.Single(loaded.AppliedFixIds));
        Assert.Contains(FixIds.MpoReset, Assert.Single(loaded.FailedFixes));
        Assert.Contains(loaded.Notes, n => n.Contains(FixIds.MpoReset) && n.Contains("подтверждено"));
        Assert.Equal(SessionStage.AwaitingReboot, loaded.Stage);
        loaded.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1);
        Assert.True(wf.ResumeIfRebooted(loaded)!.Healthy);
        wf.RecordAfter(loaded, Runs(6, 0, 3, 2, 400));
        var comparison = wf.Compare(loaded);
        Assert.Equal(Recommendation.NeedMoreData, comparison.Recommendation);
        Assert.Equal(SessionOutcome.Unknown, loaded.Outcome);
        Assert.False(comparison.Result.Reliable);
        Assert.Contains("подтверждены", comparison.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_OnlyTouchesExactSessionAndDeclaredAb(bool byFix)
    {
        var (wf, map, _, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        var ab = wf.StartAb(s, FixIds.HagsAb);
        string abId = TuneWorkflow.AbSessionId(s, ab);
        string[] ids = [s.Id, abId, s.Id + "-other", s.Id + "-ab-UNDECLARED", abId + "-other"];
        var changes = ids.Select((id, i) =>
            new ChangeContext(wf.BackendsForRollback, wf.Journal, id, FixIds.HagsAb, s.Profile!)
                .Set(ChangeType.Registry, Targets.Reg(HagsAbFix.Key, $"Test{i}"), StateValue.DWord(2))!).ToList();

        var r = byFix ? wf.RollbackFix(s, FixIds.HagsAb) : wf.RollbackSession(s);
        Assert.Empty(r.Errors);
        Assert.Equal(2, r.Restored.Count);
        Assert.All(changes.Take(2), c =>
        {
            Assert.True(TuneWorkflow.OwnsChange(s, c));
            Assert.Equal(StateValue.Missing, map[ChangeType.Registry].Read(c.Target));
        });
        Assert.All(changes.Skip(2), c =>
        {
            Assert.False(TuneWorkflow.OwnsChange(s, c));
            Assert.Equal(StateValue.DWord(2), map[ChangeType.Registry].Read(c.Target));
        });
    }

    [Fact]
    public void ExcludedInSettings_RemovedFromPlan()
    {
        var (wf, _, _, _, s) = Create("desktop-rtx", UserGoal.MaxFps, new OptiSettings { ExcludedFixIds = { FixIds.MpoReset } });
        var plan = wf.BuildPlan(s);
        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.MpoReset);
        Assert.Contains(plan.Excluded, e => e.FixId == FixIds.MpoReset && e.Reason.Contains("настройках"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbTest_KeepsOnlyProvenImprovement(bool bIsBetter)
    {
        var (wf, map, sched, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        var target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
        var original = map[ChangeType.Registry].Read(target);   // HAGS выключен (1)

        wf.StartAb(s, FixIds.HagsAb);
        wf.RecordAbA(s, Runs(8.0, 20, 1));
        var rep = wf.ApplyAbB(s, resumeExe: "Opti.exe");
        Assert.True(rep.RebootRequired);
        Assert.Equal(AbPhase.AwaitRebootB, wf.CurrentAb(s).Phase);
        Assert.Equal(StateValue.DWord(2), map[ChangeType.Registry].Read(target));
        Assert.NotNull(sched.Scheduled);

        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1);
        Assert.True(wf.ResumeAbIfRebooted(s));
        var (ab, _, rb) = wf.DecideAb(s, bIsBetter ? Runs(7.0, 6, 200) : Runs(8.0, 20, 300));

        Assert.Equal(AbPhase.Decided, ab.Phase);
        Assert.Equal(bIsBetter, ab.KeptB);
        if (bIsBetter)
        {
            Assert.Equal(StateValue.DWord(2), map[ChangeType.Registry].Read(target));
            Assert.Null(rb);
        }
        else
        {
            Assert.Equal(original, map[ChangeType.Registry].Read(target));
            Assert.Contains("Перезагрузите", ab.Summary);
        }
    }

    private static void StartHags(TuneWorkflow wf, TuneSession s, bool reboot = true)
    {
        wf.StartAb(s, FixIds.HagsAb);
        wf.RecordAbA(s, Runs(12, 0, 1, 2, 400));
        wf.ApplyAbB(s, "Opti.exe");
        if (!reboot) return;
        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1);
        Assert.True(wf.ResumeAbIfRebooted(s));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public void AbTest_IncompleteOrPreRebootB_IsNotKept(bool reboot, int bCount)
    {
        var (wf, map, scheduler, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        var target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
        var original = map[ChangeType.Registry].Read(target);
        StartHags(wf, s, reboot);
        var (ab, result, rb) = wf.DecideAb(s, Runs(6, 0, 3, bCount, 400));

        Assert.False(ab.KeptB);
        Assert.Equal(Verdict.Insufficient, ab.Verdict);
        Assert.False(result.Reliable);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        Assert.NotEmpty(rb!.Restored);
        Assert.Equal(original, map[ChangeType.Registry].Read(target));
        Assert.DoesNotContain(FixIds.HagsAb, s.AppliedFixIds);
        Assert.Contains(reboot ? "Недостаточно" : "до обязательной перезагрузки", ab.Summary);
        Assert.Null(scheduler.Scheduled);
    }

    [Fact]
    public void AbTest_ExternallyChangedB_IsNotAttributedOrClaimedRestored()
    {
        var (wf, map, _, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        var target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
        StartHags(wf, s);
        map[ChangeType.Registry].Seed(target, StateValue.DWord(9));
        var (ab, result, rb) = wf.DecideAb(s, Runs(6, 0, 3, 2, 400));

        Assert.False(ab.KeptB);
        Assert.False(result.Reliable);
        Assert.Single(rb!.SkippedChangedExternally);
        Assert.Equal(StateValue.DWord(9), map[ChangeType.Registry].Read(target));
        Assert.Contains("подтвердить", ab.Summary);
        Assert.Contains("пропущено", ab.Summary);
        Assert.DoesNotContain("возвращено исходное", ab.Summary);
    }

    [Fact]
    public void AbTest_RollbackFailure_RemainsVisibleAndRetryable()
    {
        var (wf, map, _, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        var target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
        var original = map[ChangeType.Registry].Read(target);
        StartHags(wf, s);
        map[ChangeType.Registry].FailWriteWhen = t => t == target;
        var (ab, _, rb) = wf.DecideAb(s, Runs(6, 0, 3, 1, 400));

        Assert.False(ab.KeptB);
        Assert.NotEmpty(rb!.Errors);
        Assert.Contains("Ошибки отката", ab.Summary);
        Assert.DoesNotContain("возвращено исходное", ab.Summary);
        Assert.Equal(ab.Summary, wf.Store.Load(s.Id)!.AbTests.Single().Summary);
        Assert.NotEmpty(wf.RollbackFix(s, FixIds.HagsAb).Errors);
        Assert.Contains("Ошибки отката", s.Notes.Last());
        Assert.NotEmpty(wf.RollbackSession(s).Errors);
        Assert.Equal(SessionOutcome.Unknown, wf.Store.Load(s.Id)!.Outcome);

        map[ChangeType.Registry].FailWriteWhen = null;
        Assert.NotEmpty(wf.RollbackSession(s).Restored);
        Assert.Equal(SessionOutcome.RolledBack, s.Outcome);
        Assert.Equal(original, map[ChangeType.Registry].Read(target));
    }

    [Fact]
    public void AbTest_AlreadySelectedVariant_IsNotTreatedAsAnAppliedChange()
    {
        var (wf, _, _, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        wf.StartAb(s, FixIds.HagsAb, variantB: "off");
        wf.RecordAbA(s, Runs(12, 0, 1, 2, 400));
        Assert.Throws<InvalidOperationException>(() => wf.ApplyAbB(s));
        var ab = Assert.Single(wf.Store.Load(s.Id)!.AbTests);
        Assert.False(ab.KeptB);
        Assert.Equal(AbPhase.Decided, ab.Phase);
        Assert.Equal(Verdict.Insufficient, ab.Verdict);
        Assert.Contains("уже установлен", ab.Summary);
        Assert.Empty(wf.Journal.GetAll());

        // Явный «off» из прошлой попытки не должен отменять новый выбор по умолчанию.
        StartHags(wf, s, reboot: false);
        Assert.Equal(AbPhase.AwaitRebootB, wf.CurrentAb(s).Phase);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void AbTest_UnreliableBaseline_NeverWritesBAndCanBeRetried(int count, bool throttle)
    {
        var (wf, map, scheduler, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        wf.StartAb(s, FixIds.HagsAb);
        var baseline = Runs(12, 0, 1, count, 400);
        if (throttle) baseline[1].ThermalThrottled = true;
        wf.RecordAbA(s, baseline);
        var loaded = wf.Store.Load(s.Id)!;
        var error = Assert.Throws<InvalidOperationException>(() => wf.ApplyAbB(loaded, "Opti.exe"));
        Assert.Contains("Повторите замер A", error.Message);
        Assert.Equal(AbPhase.MeasureA, wf.CurrentAb(loaded).Phase);
        Assert.Empty(map[ChangeType.Registry].Writes);
        Assert.Empty(wf.Journal.GetAll());
        Assert.Empty(wf.Journal.GetSessions());
        Assert.Null(scheduler.Scheduled);

        wf.RecordAbA(loaded, Runs(12, 0, 11, 2, 400));
        wf.ApplyAbB(loaded, "Opti.exe");
        Assert.Equal(2, wf.CurrentAb(loaded).RunsA.Count);
        Assert.Single(map[ChangeType.Registry].Writes);
        Assert.NotNull(scheduler.Scheduled);
        Assert.Throws<InvalidOperationException>(() => wf.StartAb(loaded, FixIds.TimerResGlobal));
        Assert.Equal(FixIds.HagsAb, wf.CurrentAb(loaded).FixId);
    }

    [Fact]
    public void AbTest_CorruptBRun_CannotPreventSavingTheRollback()
    {
        var (wf, _, _, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        StartHags(wf, s);
        var runs = Runs(6, 0, 3, 3, 400);
        runs[2].FrameTimesMs[0] = double.NaN;
        var (_, result, rb) = wf.DecideAb(s, runs);
        Assert.False(result.Reliable);
        Assert.NotEmpty(rb!.Restored);
        var saved = Assert.Single(wf.Store.Load(s.Id)!.AbTests);
        Assert.Equal(AbPhase.Decided, saved.Phase);
        Assert.Equal(Verdict.Insufficient, saved.Verdict);
        Assert.Equal(2, saved.RunsB.Count);
        Assert.Contains("некорректные", saved.Summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbTest_UnverifiedB_StopsTestAndReportsRollbackAccurately(bool conflict)
    {
        var (baseWf, map, scheduler, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        var target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
        var registry = map[ChangeType.Registry];
        var original = registry.Read(target);
        var backends = new BackendRegistry([new UnverifiedRegistry(registry, target, conflict)]);
        var wf = new TuneWorkflow(baseWf.Settings, baseWf.Store, backends, baseWf.Journal, scheduler: scheduler);
        wf.StartAb(s, FixIds.HagsAb);
        wf.RecordAbA(s, Runs(12, 0, 1, 2, 400));
        var error = Assert.Throws<InvalidOperationException>(() => wf.ApplyAbB(s, "Opti.exe"));
        var ab = Assert.Single(wf.Store.Load(s.Id)!.AbTests);
        Assert.Equal(AbPhase.Decided, ab.Phase);
        Assert.Equal(Verdict.Insufficient, ab.Verdict);
        Assert.False(ab.KeptB);
        Assert.Empty(s.AppliedFixIds);
        Assert.Null(scheduler.Scheduled);
        Assert.Contains("не подтверждено", error.Message);
        Assert.Equal(error.Message, ab.Summary);
        Assert.Equal(!conflict, Assert.Single(wf.Journal.GetAll()).RolledBack);
        Assert.Equal(conflict ? StateValue.DWord(9) : original, registry.Read(target));
        Assert.Equal(!conflict, error.Message.Contains("возвращено исходное"));
        Assert.Throws<InvalidOperationException>(() => wf.DecideAb(s, Runs(6, 0, 3, 2, 400)));
    }

    [Fact]
    public void AbTest_PartialFailureWithConflict_DoesNotClaimNothingChanged()
    {
        var (wf, map, scheduler, _, s) = Create("desktop-rtx", UserGoal.LowLatency);
        var bcd = map[ChangeType.Bcd];
        var first = Targets.Bcd("useplatformclock");
        bcd.FailWriteWhen = t =>
        {
            if (t != Targets.Bcd("useplatformtick")) return false;
            bcd.Seed(first, StateValue.Str("external"));
            return true;
        };
        wf.StartAb(s, FixIds.BcdTimersReset);
        wf.RecordAbA(s, Runs(12, 0, 1, 2, 400));
        var error = Assert.Throws<InvalidOperationException>(() => wf.ApplyAbB(s, "Opti.exe"));
        Assert.Contains("Откат не завершён", error.Message);
        Assert.DoesNotContain("возвращено исходное", error.Message);
        Assert.Equal(StateValue.Str("external"), bcd.Read(first));
        Assert.False(Assert.Single(wf.Journal.GetAll()).RolledBack);
        Assert.Equal(error.Message, wf.Store.Load(s.Id)!.AbTests.Single().Summary);
        Assert.Null(scheduler.Scheduled);
    }

    [Fact]
    public void Settings_RoundTrip()
    {
        var path = Path.Combine(_dir, "settings.json");
        new OptiSettings { DefaultGoal = UserGoal.LowLatency, ExcludedFixIds = { "HAGS_AB" }, MeasureRuns = 5 }.Save(path);
        var s = OptiSettings.Load(path);
        Assert.Equal(UserGoal.LowLatency, s.DefaultGoal);
        Assert.Equal(5, s.MeasureRuns);
        Assert.Contains("HAGS_AB", s.ExcludedFixIds);
        Assert.Equal(3, OptiSettings.Load(Path.Combine(_dir, "missing.json")).MeasureRuns);
    }
}

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("2.1.0")]
    [InlineData("2.2.0")]
    [InlineData("2.4.0")]
    [InlineData("2.4.1")]
    [InlineData("2.4.0-preview.4")]
    public async Task PrivateNumberedDistributionDoesNotConsultAnUpstreamFeed(string version)
    {
        Assert.False(AppInfo.AllowsPublicUpdates(version));
        Assert.False(AppInfo.AllowsPublicUpdates("1.2.3-dev.8"));
        Assert.Null(await UpdateChecker.CheckAsync(version));
    }

    [Theory]
    [InlineData("v1.1.0", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("v1.0.0", "1.0.0-beta", true)]
    [InlineData("v1.0.0-beta", "1.0.0", false)]
    [InlineData("v0.9.9", "1.0.0", false)]
    [InlineData("v2.0", "1.9.9", true)]
    public void ComparesVersions(string candidate, string current, bool newer) =>
        Assert.Equal(newer, UpdateChecker.IsNewer(candidate, current));
}
