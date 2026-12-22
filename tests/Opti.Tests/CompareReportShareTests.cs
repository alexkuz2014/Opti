using System.Net;
using Opti.Core.Findings;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Reports;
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
    public async Task DecliningPreviewDoesNotCreateAnything()
    {
        var (_, services, page) = OpenComparison();
        int asked = 0;
        services.Confirm = (_, _) => { asked++; return Task.FromResult(false); };

        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);

        Assert.Equal(1, asked);
        Assert.False(Directory.Exists(services.ReportsDir));
        Assert.Empty(services.Opened);
        Assert.Null(page.RevealCopyText);
    }

    [Fact]
    public async Task PreviewListsOnlyIncludedFields_SavesFrozenShortVersionAfterOneConsent()
    {
        var (main, services, page) = OpenComparison();
        const string firstModel = "Fixture Model Alpha";
        const string changedModel = "Fixture Model Beta";
        services.Profile.Device.Model = firstModel;
        var expected = HtmlReport.Build(new ReportData { Session = main.Session!, Comparison = page.Result, RedactPersonalData = true });

        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? preview = null;
        int asked = 0;
        services.Confirm = (_, message) => { asked++; preview = message; return decision.Task; };

        var pending = page.ExportRedactedHtmlCommand.ExecuteAsync(null);

        Assert.Equal(1, asked);
        Assert.False(Directory.Exists(services.ReportsDir));
        Assert.Empty(services.Opened);
        Assert.Null(page.RevealCopyText);
        Assert.Contains("Профиль ПК: Устройство", preview);
        Assert.Contains("Показатели «до / после»:", preview);
        Assert.Contains("Графики фреймтайма", preview);
        Assert.Contains("копия не анонимна", preview, StringComparison.OrdinalIgnoreCase);
        foreach (var hidden in new[] { firstModel, PrivateSession, PrivateTitle, PrivateContext, PrivateLink, "50 → 100" })
            Assert.DoesNotContain(hidden, preview, StringComparison.OrdinalIgnoreCase);

        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);
        Assert.Equal(1, asked);
        services.Profile.Device.Model = changedModel;
        decision.SetResult(true);
        await pending;

        var copy = Assert.Single(Directory.GetFiles(services.ReportsDir, "*.html", SearchOption.AllDirectories));
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), File.ReadAllBytes(copy));
        Assert.Contains(firstModel, File.ReadAllText(copy));
        Assert.DoesNotContain(changedModel, File.ReadAllText(copy));
        Assert.Empty(services.Opened);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedSessionOrPageInvalidatesConsentEvenIfRestored(bool sessionChange)
    {
        var (main, services, page) = OpenComparison();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Confirm = (_, _) => decision.Task;
        var pending = page.ExportRedactedHtmlCommand.ExecuteAsync(null);

        if (sessionChange)
        {
            var previous = main.Session;
            main.Session = new TuneSession { Profile = services.Profile };
            main.Session = previous;
        }
        else
        {
            main.Navigate(main.Home);
            main.Navigate(page);
        }
        decision.SetResult(true);
        await pending;

        Assert.False(Directory.Exists(services.ReportsDir));
        Assert.Empty(services.Opened);
        Assert.Null(page.RevealCopyText);
    }

    [Theory]
    [InlineData(false, 1, "Opti-summary.html")]
    [InlineData(true, 2, "Opti-summary-2.html")]
    public async Task OldCopyCannotBeRevealedWhileNewPreviewWaits(bool approve, int copies, string selectedName)
    {
        var (_, services, page) = OpenComparison();
        var reveal = page.RevealRedactedCopyCommand;
        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);
        Assert.True(reveal.CanExecute(null));
        var availability = new List<bool>();
        reveal.CanExecuteChanged += (_, _) => availability.Add(reveal.CanExecute(null));

        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Confirm = (_, _) => decision.Task;
        var pending = page.ExportRedactedHtmlCommand.ExecuteAsync(null);

        Assert.False(reveal.CanExecute(null));
        reveal.Execute(null);
        Assert.Empty(services.Opened);
        Assert.Equal(new[] { false }, availability);
        var folder = Path.Combine(services.ReportsDir, "share");
        Assert.Single(Directory.GetFiles(folder));

        decision.SetResult(approve);
        await pending;

        Assert.Empty(services.Opened);
        Assert.True(reveal.CanExecute(null));
        Assert.Equal(new[] { false, true }, availability);
        Assert.Equal(copies, Directory.GetFiles(folder).Length);
        Assert.Contains(selectedName, page.RevealCopyText);
        reveal.Execute(null);
        Assert.Equal(folder, Assert.Single(services.Opened));
    }

    [Fact]
    public async Task RevealRequiresThePageAndSessionContextThatSavedTheCopy()
    {
        var (main, services, page) = OpenComparison();
        // A displayed historical comparison can differ from the live session on the shell.
        main.Session = new TuneSession { Profile = services.Profile };
        var originalContext = main.Session;
        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);
        var reveal = page.RevealRedactedCopyCommand;
        Assert.True(reveal.CanExecute(null));
        var availability = new List<bool>();
        reveal.CanExecuteChanged += (_, _) => availability.Add(reveal.CanExecute(null));

        main.Navigate(main.Home);
        Assert.False(reveal.CanExecute(null));
        reveal.Execute(null);
        main.Navigate(page);
        Assert.True(reveal.CanExecute(null));
        main.Session = new TuneSession { Profile = services.Profile };
        Assert.False(reveal.CanExecute(null));
        reveal.Execute(null);
        Assert.Empty(services.Opened);

        main.Session = originalContext;
        Assert.True(reveal.CanExecute(null));
        Assert.Equal(new[] { false, true, false, true }, availability);
        reveal.Execute(null);
        Assert.Equal(Path.Combine(services.ReportsDir, "share"), Assert.Single(services.Opened));
    }

    [Fact]
    public async Task FailedConfirmationCannotCreateOrRevealAnything()
    {
        var (_, services, page) = OpenComparison();
        services.Confirm = (_, _) => Task.FromException<bool>(new InvalidOperationException("fixture confirm failure"));

        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);
        page.RevealRedactedCopyCommand.Execute(null);

        Assert.False(Directory.Exists(services.ReportsDir));
        Assert.Empty(services.Opened);
        Assert.Null(page.RevealCopyText);
    }

    [Fact]
    public async Task CompareCopiesAreShortenedAndLocalWhileDetailedReportKeepsContext()
    {
        var (main, services, page) = OpenComparison();
        page.ExportHtmlCommand.Execute(null);

        var detailed = Assert.Single(services.Opened);
        Assert.Equal(Path.Combine(services.ReportsDir, $"report-{PrivateSession}.html"), detailed);
        string detailedHtml = File.ReadAllText(detailed);
        Assert.Contains(PrivateContext, WebUtility.HtmlDecode(detailedHtml));
        Assert.Contains(PrivateTitle, WebUtility.HtmlDecode(detailedHtml));

        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);
        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);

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
    public async Task RemovedCopyDoesNotFallBackToOpeningDetailedReport()
    {
        var (main, services, page) = OpenComparison();
        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);
        var shareFolder = Path.Combine(services.ReportsDir, "share");
        File.Delete(Assert.Single(Directory.GetFiles(shareFolder)));

        page.RevealRedactedCopyCommand.Execute(null);

        Assert.Empty(services.Opened);
        Assert.Null(page.RevealCopyText);
        Assert.Contains("Копия не найдена", main.Toast);
        Assert.Empty(Directory.GetFiles(services.ReportsDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UnwritableShareDestinationPreservesDetailedReportAndDoesNotProduceARevealPath()
    {
        var (main, services, page) = OpenComparison();
        page.ExportHtmlCommand.Execute(null);
        string detailed = Assert.Single(services.Opened);
        string original = File.ReadAllText(detailed);
        var blockedFolder = Path.Combine(services.ReportsDir, "share");
        File.WriteAllText(blockedFolder, "fixture blocker");

        await page.ExportRedactedHtmlCommand.ExecuteAsync(null);
        page.RevealRedactedCopyCommand.Execute(null);

        Assert.Equal(original, File.ReadAllText(detailed));
        Assert.Equal("fixture blocker", File.ReadAllText(blockedFolder));
        Assert.Null(page.RevealCopyText);
        Assert.Equal(detailed, Assert.Single(services.Opened));
        Assert.Contains("Не удалось записать копию", main.Toast);
    }
}
