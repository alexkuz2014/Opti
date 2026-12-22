using System.Net;
using Opti.Core.Findings;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareReportShareTests : IDisposable
{
    private const string PrivateSession = "demo-comparison-session";
    private const string PrivateTitle = "demo-local-finding";
    private const string PrivateContext = "demo-operator-note";
    private const string PrivateLink = "https://comparison-fixture.invalid/topic";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-compare-share-");

    public void Dispose() => _root.Delete(true);

    private (MainViewModel Main, ViewModelTests.FakeServices Services, CompareViewModel Page) OpenComparison()
    {
        static MeasurementRun Run(double milliseconds) => new()
        {
            Label = "demo-local-capture",
            Source = "Opti.Bench",
            Conditions = new() { Scenario = "fixture-scene", OnAcPower = true },
            FrameTimesMs = Enumerable.Repeat(milliseconds, 400).ToList(),
        };

        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services);
        var session = new TuneSession
        {
            Id = PrivateSession,
            Stage = SessionStage.Closed,
            Profile = services.Profile,
            Findings = [new Finding
            {
                Id = "REVIEW", Title = PrivateTitle, Severity = Severity.Advice,
                Explanation = PrivateContext, Links = [PrivateLink],
            }],
            Before = [Run(20), Run(20)],
            After = [Run(10), Run(10)],
        };

        main.Session = session;
        var page = CompareViewModel.ForSession(main, session);
        main.Navigate(page);
        return (main, services, page);
    }

    [Fact]
    public void CompareCopiesAreShortenedAndLocalWhileDetailedReportKeepsContext()
    {
        var (main, services, page) = OpenComparison();
        page.ExportHtmlCommand.Execute(null);

        var detailed = Assert.Single(services.Opened);
        Assert.Equal(Path.Combine(services.ReportsDir, $"report-{PrivateSession}.html"), detailed);
        string detailedHtml = File.ReadAllText(detailed);
        Assert.Contains(PrivateContext, WebUtility.HtmlDecode(detailedHtml));
        Assert.Contains(PrivateTitle, WebUtility.HtmlDecode(detailedHtml));

        page.ExportRedactedHtmlCommand.Execute(null);
        page.ExportRedactedHtmlCommand.Execute(null);

        Assert.Single(services.Opened);
        Assert.Equal(detailedHtml, File.ReadAllText(detailed));
        var folder = Path.Combine(services.ReportsDir, "share");
        var copies = Directory.GetFiles(folder).OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "Opti-summary-2.html", "Opti-summary.html" }, copies.Select(Path.GetFileName));
        Assert.All(copies, copy =>
        {
            string html = WebUtility.HtmlDecode(File.ReadAllText(copy));
            Assert.Contains("сокращённая версия", html);
            Assert.Contains("Профиль ПК", html);
            foreach (string local in new[] { PrivateSession, PrivateTitle, PrivateContext, PrivateLink, "demo-local-capture" })
            {
                Assert.DoesNotContain(local, html, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(local, Path.GetFileName(copy), StringComparison.OrdinalIgnoreCase);
            }
        });
        Assert.Contains("Ничего не отправлено", main.Toast);
        Assert.Contains("Opti-summary-2.html", page.RevealCopyText);

        page.RevealRedactedCopyCommand.Execute(null);
        Assert.Equal(new[] { detailed, folder }, services.Opened);
    }

    [Fact]
    public void RemovedCopyDoesNotFallBackToOpeningDetailedReport()
    {
        var (main, services, page) = OpenComparison();
        page.ExportRedactedHtmlCommand.Execute(null);
        var shareFolder = Path.Combine(services.ReportsDir, "share");
        File.Delete(Assert.Single(Directory.GetFiles(shareFolder)));

        page.RevealRedactedCopyCommand.Execute(null);

        Assert.Empty(services.Opened);
        Assert.Null(page.RevealCopyText);
        Assert.Contains("Копия не найдена", main.Toast);
        Assert.Empty(Directory.GetFiles(services.ReportsDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void UnwritableShareDestinationPreservesDetailedReportAndDoesNotProduceARevealPath()
    {
        var (main, services, page) = OpenComparison();
        page.ExportHtmlCommand.Execute(null);
        string detailed = Assert.Single(services.Opened);
        string original = File.ReadAllText(detailed);
        var blockedFolder = Path.Combine(services.ReportsDir, "share");
        File.WriteAllText(blockedFolder, "fixture blocker");

        page.ExportRedactedHtmlCommand.Execute(null);
        page.RevealRedactedCopyCommand.Execute(null);

        Assert.Equal(original, File.ReadAllText(detailed));
        Assert.Equal("fixture blocker", File.ReadAllText(blockedFolder));
        Assert.Null(page.RevealCopyText);
        Assert.Equal(detailed, Assert.Single(services.Opened));
        Assert.Contains("Не удалось записать копию", main.Toast);
    }
}
