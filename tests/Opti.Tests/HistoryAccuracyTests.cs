using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryAccuracyTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-history-");
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;
    private HistoryViewModel History => _main.History;
    private SessionStore Store => _svc.Workflow.Store;

    public HistoryAccuracyTests()
    {
        _svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        _main = new MainViewModel(_svc);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private TuneSession Session(string id, SessionStage stage = SessionStage.Applied, SessionOutcome outcome = SessionOutcome.Unknown)
    {
        var s = new TuneSession { Id = id, Stage = stage, Outcome = outcome, Goal = UserGoal.Smoothness };
        Store.Save(s);
        return s;
    }

    private ChangeRecord Set(string id, string target, uint value = 1) =>
        new ChangeContext(_svc.Workflow.BackendsForRollback, _svc.Journal, id, "test-fix", _svc.Profile)
            .Set(ChangeType.Registry, target, StateValue.DWord(value))!;

    [Fact]
    public async Task RollbackAll_OnlyClosesConfirmedSessions_AndLeavesConflictsAndErrorsRetryable()
    {
        var ok = Session("success");
        var partial = Session("partial", SessionStage.AwaitingReboot);
        var scan = Session("diagnosis", SessionStage.Analyzed);
        var previous = Session("already-removed", SessionStage.Closed, SessionOutcome.NoEffect);
        var old = Set(previous.Id, "old");
        _svc.Journal.MarkRolledBack(old.Id, DateTimeOffset.Now);
        Set(ok.Id, "one");
        Set(partial.Id, "two");
        Set(partial.Id, "manual");
        Set(partial.Id, "locked");
        Set("separate-tweak", "tweak");
        var reg = _svc.Map[ChangeType.Registry];
        reg.Seed("manual", StateValue.DWord(9));
        reg.FailWriteWhen = t => t == "locked";
        _main.Session = partial;
        _main.Navigate(History);
        Assert.Equal(5, History.PendingCount);
        History.Search = "SUCCESS";
        Assert.Equal(ok.Id, Assert.Single(History.Sessions).Session.Id);

        await History.RollbackAllCommand.ExecuteAsync(null);

        Assert.Equal(SessionOutcome.RolledBack, Store.Load(ok.Id)!.Outcome);
        Assert.Equal(SessionStage.Closed, Store.Load(ok.Id)!.Stage);
        Assert.Equal(SessionStage.Analyzed, Store.Load(scan.Id)!.Stage);
        Assert.Equal(SessionOutcome.Unknown, Store.Load(scan.Id)!.Outcome);
        Assert.Equal(SessionOutcome.NoEffect, Store.Load(previous.Id)!.Outcome);
        Assert.Empty(Store.Load(previous.Id)!.Notes);
        Assert.Equal(StateValue.Missing, reg.Read("tweak")); // Фильтр только для отображения
        Assert.Equal(StateValue.DWord(9), reg.Read("manual"));
        Assert.Equal(StateValue.DWord(1), reg.Read("locked"));
        Assert.Equal(SessionOutcome.Unknown, Store.Load(partial.Id)!.Outcome);
        Assert.Equal(SessionStage.AwaitingReboot, Store.Load(partial.Id)!.Stage);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("пропущено записей: 1", _main.Toast);
        Assert.Contains("Ошибок: 1", _main.Toast);
        Assert.Equal(2, History.PendingCount);
        Assert.True(History.RollbackAllCommand.CanExecute(null));

        History.Search = null;
        History.OnlyWithChanges = true;
        var retry = Assert.Single(History.Sessions);
        Assert.Equal(partial.Id, retry.Session.Id);
        Assert.Equal(2, retry.PendingCount);
        Assert.Equal(1, retry.RemovedCount);
        Assert.Equal(Palette.Warn, retry.Color);
        Assert.Contains("пропущено: 1", retry.RollbackNote);
        Assert.True(History.RollbackSessionCommand.CanExecute(retry));

        reg.FailWriteWhen = null;
        reg.Seed("manual", StateValue.DWord(1));
        await History.RollbackSessionCommand.ExecuteAsync(retry);
        Assert.Equal(SessionStage.Closed, Store.Load(partial.Id)!.Stage);
        Assert.Equal(SessionOutcome.RolledBack, partial.Outcome);
        Assert.False(_main.Home.WaitingForReboot);
        Assert.False(History.RollbackAllCommand.CanExecute(null));
        Assert.Empty(History.Sessions);
        Assert.NotNull(History.EmptyText);
    }

    [Fact]
    public async Task SingleSessionAndReport_IncludeOnlyOwnedRecordsAndDeclaredAbTest()
    {
        var s = Session("first");
        var ab = new AbTestRecord { FixId = "test-ab", Phase = AbPhase.MeasureB };
        s.AbTests.Add(ab);
        Store.Save(s);
        Set(s.Id, "first-setting");
        Set(TuneWorkflow.AbSessionId(s, ab), "ab-setting");
        Set(s.Id + "-other", "unrelated-setting");
        Set(s.Id + "-ab-undeclared", "undeclared-setting");
        _main.Navigate(History);
        var row = Assert.Single(History.Sessions);
        Assert.Equal(2, row.PendingCount);
        Assert.Contains("A/B: завершено 0 из 1", row.Details);

        History.OpenReportCommand.Execute(row);
        string report = File.ReadAllText(Assert.Single(_svc.Opened));
        Assert.Contains("first-setting", report);
        Assert.Contains("ab-setting", report);
        Assert.DoesNotContain("unrelated-setting", report);
        Assert.DoesNotContain("undeclared-setting", report);
        Assert.Equal(SessionStage.Applied, Store.Load(s.Id)!.Stage);

        await History.RollbackSessionCommand.ExecuteAsync(row);
        Assert.Equal(new[] { "unrelated-setting", "undeclared-setting" },
            _svc.Journal.GetAll().Where(r => !r.RolledBack).Select(r => r.Target));
        Assert.False(Assert.Single(History.Sessions).CanRollback);
        Assert.Equal(2, History.PendingCount); // Отдельные записи не исчезают из общего счётчика
    }

    [Fact]
    public async Task SupersededLayer_IsNotReportedAsARestoredSetting()
    {
        var older = Session("older");
        var newer = Session("newer");
        Set(older.Id, "same", 1);
        Set(newer.Id, "same", 2);
        var reg = _svc.Map[ChangeType.Registry];
        reg.Writes.Clear();
        _main.Navigate(History);
        await History.RollbackSessionCommand.ExecuteAsync(History.Sessions.Single(r => r.Session.Id == older.Id));

        Assert.Empty(reg.Writes);
        Assert.Equal(StateValue.DWord(2), reg.Read("same"));
        Assert.Contains("Восстановлено настроек: 0", _main.Toast);
        Assert.Contains("более поздние", _main.Toast);
        Assert.False(History.Sessions.Single(r => r.Session.Id == older.Id).CanRollback);
        Assert.True(History.Sessions.Single(r => r.Session.Id == newer.Id).CanRollback);
    }

    [Fact]
    public async Task OneRestoredTargetCanRetireEntriesFromMultipleSessions()
    {
        var first = Session("older");
        var second = Session("newer");
        Set(first.Id, "same", 1);
        Set(second.Id, "same", 2);
        _main.Navigate(History);
        await History.RollbackAllCommand.ExecuteAsync(null);

        Assert.Contains("Восстановлено настроек: 1", _main.Toast);
        Assert.All(History.Sessions, row =>
        {
            Assert.Equal(SessionOutcome.RolledBack, row.Session.Outcome);
            Assert.Equal(1, row.RemovedCount);
            Assert.False(row.CanRollback);
        });
    }

    [Fact]
    public async Task LegacyRolledBackFlagCannotHideConflict_AndDecliningDoesNotChangeHistory()
    {
        var s = Session("legacy", SessionStage.Closed, SessionOutcome.RolledBack);
        Set(s.Id, "manual");
        _main.Navigate(History);
        var row = Assert.Single(History.Sessions);
        Assert.True(row.CanRollback);
        Assert.Equal(Palette.Warn, row.Color);
        Assert.Contains("не завершён", row.OutcomeText);

        _svc.ConfirmAnswer = false;
        await History.RollbackSessionCommand.ExecuteAsync(row);
        await History.RollbackAllCommand.ExecuteAsync(null);
        Assert.Empty(Store.Load(s.Id)!.Notes);
        Assert.False(Assert.Single(_svc.Journal.GetAll()).RolledBack);
        Assert.True(History.IsIdle);

        _svc.ConfirmAnswer = true;
        _svc.Map[ChangeType.Registry].Seed("manual", StateValue.DWord(7));
        await History.RollbackSessionCommand.ExecuteAsync(Assert.Single(History.Sessions));
        Assert.Equal(SessionOutcome.Unknown, Store.Load(s.Id)!.Outcome);
        Assert.Contains("пропущено: 1", Assert.Single(History.Sessions).RollbackNote);
        Assert.True(History.RollbackSessionCommand.CanExecute(Assert.Single(History.Sessions)));
    }
}
