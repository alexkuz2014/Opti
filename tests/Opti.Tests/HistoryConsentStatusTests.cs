using System.Xml.Linq;
using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryConsentStatusTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-history-consent-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void BusyAnnouncementDescribesPendingRequestNotAnActiveReversal()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HistoryView.xaml");
            if (File.Exists(path))
            {
                var label = Assert.Single(XElement.Load(path).Descendants(), e =>
                    e.Attribute("Visibility")?.Value == "{Binding IsBusy, Converter={StaticResource BoolToVis}}");
                Assert.Equal("Polite", label.Attribute("AutomationProperties.LiveSetting")?.Value);
                Assert.Equal("Запрос на откат ещё не завершён. Без подтверждения Opti не меняет настройки.",
                    label.Attribute("Text")?.Value);
                return;
            }
            dir = dir.Parent;
        }
        throw new FileNotFoundException("HistoryView.xaml");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyIncludesUnansweredConsent_DecliningMakesNoChanges(bool wholeJournal)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        var history = main.History;
        var session = new TuneSession { Id = "pending", Stage = SessionStage.Applied };
        svc.Workflow.Store.Save(session);
        new ChangeContext(svc.Workflow.BackendsForRollback, svc.Journal, session.Id, "test", svc.Profile)
            .Set(ChangeType.Registry, "fake-setting", StateValue.DWord(1));
        var backend = svc.Map[ChangeType.Registry];
        backend.Writes.Clear();
        main.Navigate(history);
        var row = Assert.Single(history.Sessions);
        var prompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.Confirm = (_, _) => { prompted.TrySetResult(); return answer.Task; };

        var pending = wholeJournal ? history.RollbackAllCommand.ExecuteAsync(null)
            : history.RollbackSessionCommand.ExecuteAsync(row);
        try
        {
            await prompted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(history.IsBusy);
            Assert.False(pending.IsCompleted);
            Assert.False(history.RollbackSessionCommand.CanExecute(row));
            Assert.False(history.RollbackAllCommand.CanExecute(null));
            Assert.Empty(backend.Writes);
            Assert.False(Assert.Single(svc.Journal.GetAll()).RolledBack);
        }
        finally
        {
            answer.TrySetResult(false);
            await pending;
        }

        Assert.True(history.IsIdle);
        Assert.Empty(backend.Writes);
        Assert.False(Assert.Single(svc.Journal.GetAll()).RolledBack);
        Assert.True(Assert.Single(history.Sessions).CanRollback);
    }
}
