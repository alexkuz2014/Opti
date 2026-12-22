using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyCloseReceiptTests : IDisposable
{
    private const string Id = "private-review";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-close-review-");
    private readonly ViewModelTests.FakeServices _services;
    private SessionStore Store => _services.Workflow.Store;

    public ApplyCloseReceiptTests() => _services = new(_root.FullName, "desktop-rtx", _ => 8);
    public void Dispose() => _root.Delete(recursive: true);

    private ApplyViewModel Review(bool skipMeasure)
    {
        var session = new TuneSession
        {
            Id = Id, Stage = SessionStage.VerifiedAfterReboot, SkipMeasure = skipMeasure,
            PostReboot = new PostRebootReport { ReadErrors = ["Проверка недоступна"] },
        };
        if (skipMeasure) session.Before.Add(new() { Label = "до" });
        Store.Save(session);
        var main = new MainViewModel(_services) { Session = session };
        main.Navigate(main.Home);
        main.Home.ContinueSessionCommand.Execute(null);
        var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal("Открыть историю", page.ContinueText);
        return page;
    }

    private void AssertStillReviewing(ApplyViewModel page)
    {
        var main = page.Main;
        Assert.Same(page, main.CurrentPage);
        Assert.Equal(SessionStage.VerifiedAfterReboot, main.Session!.Stage);
        Assert.False(main.Session.PostReboot!.Healthy);
        Assert.Empty(main.Session.After);
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.Contains("Не удалось подтвердить завершение сессии", main.Toast);
        Assert.Contains("История", main.Toast);
        Assert.DoesNotContain(Id, main.Toast);
        Assert.DoesNotContain(_root.FullName, main.Toast);
        main.Home.Refresh();
        Assert.True(main.Home.HasOpenSession);
        Assert.Equal("Посмотреть замечания", main.Home.ContinueText);
        Assert.Empty(_services.Journal.GetAll());
        Assert.False(_services.Restarted);
        Assert.Empty(_services.Opened);
    }

    [Fact]
    public void InterruptedSaveDoesNotHideTheReviewAndANewExplicitAttemptCanComplete()
    {
        var page = Review(skipMeasure: true);
        var path = Store.PathOf(Id);
        var before = File.ReadAllBytes(path);
        File.WriteAllText(path + ".tmp", "pending fixture");

        page.ContinueCommand.Execute(null);

        AssertStillReviewing(page);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal("pending fixture", File.ReadAllText(path + ".tmp"));

        // Только сам тест снимает созданную им помеху. Для сохранения нужен новый запрос.
        File.Delete(path + ".tmp");
        Assert.Equal(SessionStage.VerifiedAfterReboot, Store.Load(Id)!.Stage);
        page.ContinueCommand.Execute(null);
        Assert.Same(page.Main.History, page.Main.CurrentPage);
        Assert.Equal(SessionStage.Closed, Store.Load(Id)!.Stage);
        Assert.Equal(SessionStage.Closed, page.Main.Session!.Stage);
        Assert.Contains("Сравнение не выполнялось", page.Main.Toast);
    }

    [Fact]
    public void StaleSessionCannotOverwriteANewerSnapshotOrReportCompletion()
    {
        var page = Review(skipMeasure: false);
        var newer = Store.Load(Id)!;
        newer.Notes.Add("newer fixture");
        Store.Save(newer);
        var before = File.ReadAllBytes(Store.PathOf(Id));

        page.ContinueCommand.Execute(null);

        AssertStillReviewing(page);
        Assert.Equal(before, File.ReadAllBytes(Store.PathOf(Id)));
        Assert.Equal("newer fixture", Assert.Single(Store.Load(Id)!.Notes));
        Assert.False(File.Exists(Store.PathOf(Id) + ".tmp"));
    }

    [Fact]
    public void UnchangedReviewCanFinishWithoutStartingAMeasurement()
    {
        var page = Review(skipMeasure: false);
        page.ContinueCommand.Execute(null);
        Assert.Same(page.Main.History, page.Main.CurrentPage);
        Assert.Equal(SessionStage.Closed, Store.Load(Id)!.Stage);
        Assert.Equal(SessionStage.Closed, page.Main.Session!.Stage);
        Assert.Empty(page.Main.Session.After);
        Assert.Equal(Palette.Accent, page.Main.ToastColor);
        Assert.Empty(_services.Journal.GetAll());
    }

    [Fact]
    public void PageWhoseSessionWasReplacedCannotCloseEitherOrPublishAReceipt()
    {
        var page = Review(skipMeasure: true);
        var current = new TuneSession { Stage = SessionStage.Applied };
        page.Main.Session = current;
        page.ContinueCommand.Execute(null);
        Assert.Equal(SessionStage.Applied, current.Stage);
        Assert.Equal(SessionStage.VerifiedAfterReboot, Store.Load(Id)!.Stage);
        Assert.Null(page.Main.Toast);
    }
}
