using Opti.Core.Findings;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AnalysisReportShareTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-analysis-share-");
    public void Dispose() => _root.Delete(true);

    private (MainViewModel Main, ViewModelTests.FakeServices Services, TuneSession Session) Show()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        var session = new TuneSession
        {
            Profile = services.Profile,
            Findings = [new Finding
            {
                Id = "REVIEW", Title = "local-details-17", Severity = Severity.Advice,
                Explanation = "local-path-only-22", Links = ["https://support.example.invalid/topic"],
            }],
        };
        main.Session = session;
        main.Navigate(main.Analysis);
        return (main, services, session);
    }

    [Fact]
    public void ShareExport_SavesDistinctShortenedLocalFilesWithoutOpeningOrSendingThem()
    {
        var (main, services, session) = Show();
        var page = main.Analysis;
        Assert.True(page.ExportShareHtmlCommand.CanExecute(null));
        page.ExportShareHtmlCommand.Execute(null);
        page.ExportShareHtmlCommand.Execute(null);

        var share = Path.Combine(services.ReportsDir, "share");
        Assert.Empty(services.Opened);
        var files = Directory.GetFiles(share);
        Assert.Equal(2, files.Length);
        Assert.All(files, file =>
        {
            var html = File.ReadAllText(file);
            Assert.Contains("сокращённая версия", html);
            Assert.Contains("Профиль ПК", html);
            foreach (var privateValue in new[] { session.Id, "local-details-17", "local-path-only-22", "support.example.invalid" })
            {
                Assert.DoesNotContain(privateValue, html);
                Assert.DoesNotContain(privateValue, Path.GetFileName(file));
            }
        });
        Assert.Contains("Ничего не отправлено", main.Toast);
        Assert.Contains("Opti-summary-2.html", page.RevealShareCopyText);
        page.RevealShareCopyCommand.Execute(null);
        Assert.Equal(share, Assert.Single(services.Opened));

        page.ExportReportCommand.Execute(null);
        string detailed = services.Opened.Last();
        Assert.Equal(services.ReportsDir, Path.GetDirectoryName(detailed));
        Assert.Contains("local-path-only-22", File.ReadAllText(detailed));
    }

    [Fact]
    public void StaleAnalysisAndMissingCopyDoNotOpenAnything()
    {
        var (main, services, _) = Show();
        var page = main.Analysis;
        page.ExportShareHtmlCommand.Execute(null);
        string share = Path.Combine(services.ReportsDir, "share");
        File.Delete(Assert.Single(Directory.GetFiles(share)));
        page.RevealShareCopyCommand.Execute(null);
        Assert.Null(page.RevealShareCopyText);
        Assert.Contains("не найдена", main.Toast);

        main.Session = new TuneSession { Profile = services.Profile };
        page.ExportShareHtmlCommand.Execute(null);
        page.ExportReportCommand.Execute(null);
        page.RevealShareCopyCommand.Execute(null);
        Assert.Empty(Directory.GetFiles(services.ReportsDir, "*", SearchOption.AllDirectories));
        Assert.Empty(services.Opened);
    }

    [Fact]
    public void MissingWritableDirectoryDoesNotProduceAnOpenOrRevealAction()
    {
        var (main, services, _) = Show();
        File.WriteAllText(services.ReportsDir, "not a directory");
        main.Analysis.ExportShareHtmlCommand.Execute(null);
        Assert.Contains("Не удалось записать копию", main.Toast);
        Assert.Null(main.Analysis.RevealShareCopyText);
        Assert.Empty(services.Opened);
    }
}
