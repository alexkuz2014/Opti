using Opti.Core.Findings;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ReportSupportLinksTests
{
    private static ReportData Report(params string[] references) => new()
    {
        Session = new TuneSession
        {
            Findings = [new Finding
            {
                Id = "REVIEW", Title = "Проверка", Severity = Severity.Advice, Explanation = "Справочные материалы", Links = references.ToList(),
            }],
        },
    };

    [Fact]
    public void FullReportLinksToHttpsAndRetainsOtherReferencesAsText()
    {
        var html = HtmlReport.Build(Report("https://support.example.invalid/topic?lang=ru&version=2",
            "support.example.invalid/topic", "http://legacy.example.invalid/help", "local-notes.txt"));
        Assert.Contains("href=\"https://support.example.invalid/topic?lang=ru&amp;version=2\" rel=\"noopener noreferrer\"", html);
        Assert.Equal(1, html.Split("href=", StringSplitOptions.None).Length - 1);
        Assert.Contains("Справочная запись (не ссылка): support.example.invalid/topic", html);
        Assert.Contains(">Справочная запись (не ссылка): http://legacy.example.invalid/help", html);
        Assert.Contains(">Справочная запись (не ссылка): local-notes.txt", html);
    }

    [Fact]
    public void ShareReportStillOmitsEverySupportReference()
    {
        var full = Report("https://support.example.invalid/topic", "local-notes.txt");
        var html = HtmlReport.Build(new ReportData { Session = full.Session, RedactPersonalData = true });
        Assert.DoesNotContain("support.example.invalid", html);
        Assert.DoesNotContain("local-notes.txt", html);
        Assert.DoesNotContain("href=", html);
    }
}
