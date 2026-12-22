using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryAutoRollbackTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-history-auto-");
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;
    private SessionStore Store => _svc.Workflow.Store;
    private HistoryViewModel History => _main.History;

    public HistoryAutoRollbackTests()
    {
        _svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        _main = new MainViewModel(_svc);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private TuneSession Pending(string id, int minute = 0)
    {
        var s = new TuneSession
        {
            Id = id, Stage = SessionStage.AwaitingReboot, CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(minute),
            AutoMode = true, Maximum = true, RebootRequired = true,
        };
        Store.Save(s);
        return s;
    }

    private ChangeRecord Set(string id, string target) =>
        new ChangeContext(_svc.Workflow.BackendsForRollback, _svc.Journal, id, "test", _svc.Profile)
            .Set(ChangeType.Registry, target, StateValue.DWord(1))!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conflict_SyncsStoppedAutoModeToTheSameSessionAndKeepsRetry(bool all)
    {
        var s = Pending("current");
        _main.Session = s;
        Set(s.Id, "changed");
        _svc.Map[ChangeType.Registry].Seed("changed", StateValue.DWord(7));
        _main.Navigate(History);

        if (all) await History.RollbackAllCommand.ExecuteAsync(null);
        else await History.RollbackSessionCommand.ExecuteAsync(Assert.Single(History.Sessions));

        Assert.Same(s, _main.Session);
        Assert.False(s.AutoMode);
        Assert.False(Store.Load(s.Id)!.AutoMode);
        Assert.Equal(SessionStage.AwaitingReboot, s.Stage);
        Assert.True(s.Maximum && s.RebootRequired && !s.SkipMeasure);
        Assert.True(_main.Home.WaitingForReboot);
        Assert.True(Assert.Single(History.Sessions).CanRollback);
        Assert.False(_svc.Restarted);
    }

    [Fact]
    public async Task All_PausesExactOwnersBeforeFirstWrite_NotUnapprovedOrLookalikeSessions()
    {
        var active = Pending("active");
        var hidden = Pending("hidden");
        var ab = new AbTestRecord { FixId = "test-ab", Phase = AbPhase.MeasureB };
        hidden.AbTests.Add(ab);
        Store.Save(hidden);
        var other = Pending("other");
        _main.Session = other;
        Set(active.Id, "first");
        Set(TuneWorkflow.AbSessionId(hidden, ab), "ab");
        Set(other.Id + "-ab-undeclared", "loose");
        _main.Navigate(History);
        History.Search = active.Id;
        Assert.Single(History.Sessions);

        _svc.ConfirmAnswer = false;
        await History.RollbackAllCommand.ExecuteAsync(null);
        Assert.All(Store.All(), s => Assert.True(s.AutoMode));
        Assert.All(_svc.Journal.GetAll(), r => Assert.False(r.RolledBack));

        bool? pausedAtFirstWrite = null;
        _svc.Confirm = (_, _) =>
        {
            Set(other.Id, "after-prompt");
            _svc.Map[ChangeType.Registry].FailWriteWhen = _ =>
            {
                pausedAtFirstWrite ??= !Store.Load(active.Id)!.AutoMode && !Store.Load(hidden.Id)!.AutoMode
                    && Store.Load(other.Id)!.AutoMode;
                return false;
            };
            return Task.FromResult(true);
        };
        await History.RollbackAllCommand.ExecuteAsync(null);

        Assert.True(pausedAtFirstWrite);
        Assert.Equal(SessionStage.Closed, Store.Load(active.Id)!.Stage);
        Assert.Equal(SessionStage.Closed, Store.Load(hidden.Id)!.Stage);
        Assert.Same(other, _main.Session);
        Assert.True(other.AutoMode && Store.Load(other.Id)!.AutoMode);
        Assert.Empty(Store.Load(other.Id)!.Notes);
        Assert.Equal("after-prompt", Assert.Single(_svc.Journal.GetAll(), r => !r.RolledBack).Target);
    }

    [Fact]
    public async Task All_SecondPauseCannotBeSaved_NoBackendWritesAndFirstLiveSessionStaysInSync()
    {
        var first = Pending("first", minute: 1);
        var blocked = Pending("blocked");
        _main.Session = first;
        Set(first.Id, "a");
        Set(blocked.Id, "b");
        var reg = _svc.Map[ChangeType.Registry];
        reg.Writes.Clear();
        Directory.CreateDirectory(Store.PathOf(blocked.Id) + ".tmp");
        _main.Navigate(History);

        await History.RollbackAllCommand.ExecuteAsync(null);

        Assert.Empty(reg.Writes);
        Assert.All(_svc.Journal.GetAll(), r => Assert.False(r.RolledBack));
        Assert.False(Store.Load(first.Id)!.AutoMode);
        Assert.False(first.AutoMode);
        Assert.True(Store.Load(blocked.Id)!.AutoMode);
        Assert.Equal(2, History.PendingCount);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Откат не начат", _main.Toast);
        Assert.Contains("автозамер", _main.Toast);
    }

    [Fact]
    public async Task All_TrackedAutomaticSessionUnreadableAfterConfirmation_StopsBeforeWriting()
    {
        var s = Pending("broken");
        Set(s.Id, "setting");
        var reg = _svc.Map[ChangeType.Registry];
        reg.Writes.Clear();
        _main.Navigate(History);
        _svc.Confirm = (_, _) =>
        {
            File.WriteAllText(Store.PathOf(s.Id), "{");
            return Task.FromResult(true);
        };

        await History.RollbackAllCommand.ExecuteAsync(null);

        Assert.Empty(reg.Writes);
        Assert.False(Assert.Single(_svc.Journal.GetAll()).RolledBack);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Откат не начат", _main.Toast);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleConsent_DoesNotPauseTheCycleOrWriteNewSettings(bool all)
    {
        var s = Pending("changed");
        var record = Set(s.Id, "approved");
        _main.Session = s;
        _main.Navigate(History);
        _svc.Confirm = (_, _) =>
        {
            if (all) _svc.Journal.MarkRolledBack(record.Id, DateTimeOffset.Now);
            else Set(s.Id, "later");
            _svc.Map[ChangeType.Registry].Writes.Clear();
            return Task.FromResult(true);
        };

        if (all) await History.RollbackAllCommand.ExecuteAsync(null);
        else await History.RollbackSessionCommand.ExecuteAsync(Assert.Single(History.Sessions));

        Assert.True(s.AutoMode && Store.Load(s.Id)!.AutoMode);
        Assert.Empty(_svc.Map[ChangeType.Registry].Writes);
        Assert.Contains("Состав записей изменился", _main.Toast);
    }
}
