using System.Xml.Linq;
using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryRecoveryNoticeTests : IDisposable
{
    private const string Marker = "PrivateZX";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-history-recovery-");
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;
    private HistoryViewModel History => _main.History;
    private SessionStore Store => _svc.Workflow.Store;

    public HistoryRecoveryNoticeTests()
    {
        _svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        _main = new MainViewModel(_svc);
    }

    public void Dispose() => _dir.Delete(true);

    private TuneSession Add(string id)
    {
        var s = new TuneSession { Id = id, Stage = SessionStage.Compared, Outcome = SessionOutcome.Improved };
        Store.Save(s);
        new ChangeContext(_svc.Workflow.BackendsForRollback, _svc.Journal, id, "example", _svc.Profile)
            .Set(ChangeType.Registry, "setting-" + id, StateValue.DWord(1));
        _svc.Map[ChangeType.Registry].Writes.Clear();
        return s;
    }

    [Fact]
    public async Task SuspendedRowIsVisibleButCannotRollbackOrProduceAStaleReport_UnrelatedRowsStillWork()
    {
        var blocked = Add(Marker);
        var good = Add("good");
        var path = Store.PathOf(blocked.Id);
        var original = File.ReadAllBytes(path);
        var staging = path + ".tmp";
        const string partial = @"C:\Users\PrivateZX\unfinished";
        File.WriteAllText(staging, partial);
        _main.Navigate(History);
        History.OnlyWithChanges = true;

        var row = Assert.Single(History.Sessions, r => r.Session.Id == Marker);
        var other = Assert.Single(History.Sessions, r => r.Session.Id == good.Id);
        Assert.Contains("Незавершённых сохранений: 1", History.RecoveryNotice);
        Assert.Equal(2, History.PendingCount);
        Assert.Equal(Palette.Warn, row.Color);
        Assert.Contains("не подтверждено", row.OutcomeText);
        Assert.NotNull(row.RecoveryHint);
        Assert.False(row.CanRollback);
        Assert.False(History.RollbackSessionCommand.CanExecute(row));
        Assert.False(History.OpenReportCommand.CanExecute(row));
        Assert.False(History.RollbackAllCommand.CanExecute(null));
        Assert.True(History.RollbackSessionCommand.CanExecute(other));
        Assert.True(History.OpenReportCommand.CanExecute(other));
        Assert.DoesNotContain(Marker, History.RecoveryNotice + History.Summary + row.RecoveryHint + row.Details);
        int confirmations = 0;
        _svc.Confirm = (_, _) => { confirmations++; return Task.FromResult(true); };
        await History.RollbackAllCommand.ExecuteAsync(null);
        await History.RollbackSessionCommand.ExecuteAsync(row);
        History.OpenReportCommand.Execute(row);
        Assert.Equal(0, confirmations);
        Assert.Empty(_svc.Opened);
        Assert.Empty(_svc.Map[ChangeType.Registry].Writes);

        History.Search = "good";
        Assert.Single(History.Sessions);
        Assert.False(History.RollbackAllCommand.CanExecute(null));
        await History.RollbackSessionCommand.ExecuteAsync(other);
        Assert.Equal(1, confirmations);
        Assert.True(Assert.Single(_svc.Journal.GetAll(), r => r.SessionId == good.Id).RolledBack);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(partial, File.ReadAllText(staging));

        File.Delete(staging); // имитируем завершение другой копии программы
        History.Search = null;
        History.Refresh();
        Assert.Null(History.RecoveryNotice);
        Assert.True(Assert.Single(History.Sessions).CanRollback);
        Assert.True(History.RollbackAllCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"id":"PrivateZX","createdAt":"2025-01-01T10:00:00Z","stage":"Applied","notes":null}""")]
    [InlineData("""{"id":"PrivateZX","createdAt":"2025-01-01T10:00:00Z","stage":"Applied","abTests":[null]}""")]
    public void SkippedFileIsNotEmptyHistoryAndCannotTurnPendingRecordsIntoStandaloneRollback(string raw)
    {
        var s = Add(Marker);
        var path = Store.PathOf(s.Id);
        File.WriteAllText(path, raw);
        _main.Navigate(History);
        Assert.Empty(History.Sessions);
        Assert.Equal(1, History.PendingCount);
        Assert.Contains("Пропущено файлов: 1", History.RecoveryNotice);
        Assert.DoesNotContain(Marker, History.RecoveryNotice + History.EmptyText + _main.Toast);
        Assert.DoesNotContain("пока нет", History.EmptyText);
        Assert.False(History.RollbackAllCommand.CanExecute(null));
        Assert.Equal(raw, File.ReadAllText(path));
        Assert.Empty(_svc.Map[ChangeType.Registry].Writes);
    }

    [Theory]
    [InlineData(true, "temporary")]
    [InlineData(false, "temporary")]
    [InlineData(true, "malformed")]
    [InlineData(false, "malformed")]
    [InlineData(true, "removed")]
    [InlineData(false, "removed")]
    [InlineData(true, "replaced")]
    [InlineData(false, "replaced")]
    public async Task SessionChangesDuringConfirmationDoNotAuthorizeStaleRollback(bool all, string change)
    {
        var s = Add(Marker);
        var path = Store.PathOf(s.Id);
        _main.Navigate(History);
        var row = Assert.Single(History.Sessions);
        _svc.Confirm = (_, _) =>
        {
            if (change == "temporary") File.WriteAllText(path + ".tmp", Marker);
            else if (change == "malformed")
            {
                var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
                record["notes"] = null;
                File.WriteAllText(path, record.ToJsonString());
            }
            else
            {
                File.Delete(path);
                if (change == "replaced")
                    Store.Save(new TuneSession { Id = s.Id, Stage = s.Stage, CreatedAt = s.CreatedAt.AddHours(1) });
            }
            return Task.FromResult(true);
        };

        if (all) await History.RollbackAllCommand.ExecuteAsync(null);
        else await History.RollbackSessionCommand.ExecuteAsync(row);

        Assert.Empty(_svc.Map[ChangeType.Registry].Writes);
        Assert.False(Assert.Single(_svc.Journal.GetAll()).RolledBack);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.DoesNotContain(Marker, _main.Toast);
        if (change == "temporary")
        {
            Assert.NotNull(History.RecoveryNotice);
            Assert.Equal(Marker, File.ReadAllText(path + ".tmp"));
        }
    }

    [Fact]
    public void ReportAndHistoryDoNotShowRawErrorPathsOrExportAnOldSnapshotAfterInterruption()
    {
        var s = Add(Marker);
        s.Notes.Add(@"Откат C:\Users\PrivateZX\game.ini: ошибка записи.");
        Store.Save(s);
        _main.Navigate(History);
        var row = Assert.Single(History.Sessions);
        Assert.DoesNotContain(Marker, row.RollbackNote);
        File.WriteAllText(Store.PathOf(s.Id) + ".tmp", Marker);
        History.OpenReportCommand.Execute(row);

        Assert.Empty(_svc.Opened);
        Assert.False(Directory.Exists(_svc.ReportsDir));
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.NotNull(History.RecoveryNotice);
        Assert.DoesNotContain(Marker, _main.Toast + History.RecoveryNotice);
    }

    [Fact]
    public void RecoveryWarningIsNotHiddenByRowFilterAndHasLiveText()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Opti.App"))) root = root.Parent;
        Assert.NotNull(root);
        var view = XDocument.Load(Path.Combine(root.FullName, "src", "Opti.App", "Views", "HistoryView.xaml"));
        var notice = Assert.Single(view.Descendants(), e => (string?)e.Attribute("Text") == "{Binding RecoveryNotice}");
        Assert.Equal("Polite", (string?)notice.Attribute("AutomationProperties.LiveSetting"));
        Assert.DoesNotContain(notice.Ancestors(), e => e.Name.LocalName == "ItemsControl");
        Assert.Contains(view.Descendants(), e => (string?)e.Attribute("Text") == "{Binding RecoveryHint}");
    }
}
