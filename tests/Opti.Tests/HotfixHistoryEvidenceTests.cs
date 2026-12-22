using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HotfixHistoryEvidenceTests
{
    private static SystemProfile Snapshot(DateTime? hotfix) => new()
    {
        CollectedAt = TestProfiles.Now,
        Os = { Build = 26200, Edition = "Professional", LastUpdateInstalled = hotfix },
    };

    [Theory]
    [InlineData(75)]
    [InlineData(180)]
    [InlineData(400)]
    public void OldRecord_OnlySuggestsCheckingHistory(int days)
    {
        var last = TestProfiles.Now.Date.AddDays(-days);
        var p = Snapshot(last);
        p.Os.ModifiedBuild = "Custom";
        var f = Assert.Single(TestProfiles.Findings(p), f => f.Id == "OS_UPDATES_STALE");
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains("только часть обновлений", f.Explanation);
        Assert.Contains("Get-HotFix", Assert.Single(f.Evidence));
        Assert.Contains($"{last:dd.MM.yyyy}", f.Evidence[0]);
        Assert.Contains("журнал обновлений", f.ManualSteps[0]);
        Assert.Equal(Sources.WindowsUpdate, Assert.Single(f.Links));
        Assert.Empty(f.FixIds);
        var text = string.Join(" ", f.ManualSteps.Prepend(f.Title).Prepend(f.Explanation));
        foreach (var term in new[] { "не обновлялась", "отключены", "Установите", "перезагруз", "драйвер", "фриз" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0, 74)]
    [InlineData(250, 1)]
    public void RecentAtCapture_DoesNotBecomeStaleWhenReportIsReopened(int reportAge, int hotfixAge)
    {
        var captured = TestProfiles.Now.AddDays(-reportAge);
        var p = Snapshot(captured.Date.AddDays(-hotfixAge));
        p.CollectedAt = captured;
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "OS_UPDATES_STALE");
        Assert.Empty(p.CollectorErrors);
    }

    [Fact]
    public void AnalysisPage_LabelsPartialInventory_AndNeverTreatsUnknownAsStale()
    {
        var dir = Directory.CreateTempSubdirectory("opti-hotfix-history-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var page = new MainViewModel(svc).Analysis;
            var day = TestProfiles.Now.Date;
            foreach (var date in new DateTime?[] { null, DateTime.MinValue, DateTime.UnixEpoch, day.AddDays(1), day })
            {
                var p = Snapshot(date);
                var findings = TestProfiles.Findings(p);
                Assert.DoesNotContain(findings, f => f.Id == "OS_UPDATES_STALE");
                page.Load(new TuneSession { Profile = p, Findings = findings }, new());
                var line = Assert.Single(page.ProfileLines, l => l.Contains("Get-HotFix"));
                Assert.DoesNotContain("Последнее обновление Windows", line);
                if (date == day)
                {
                    Assert.Contains($"{day:dd.MM.yyyy}", line);
                    Assert.Contains("только часть", line);
                }
                else
                {
                    Assert.Contains("нет надёжной даты", line);
                    Assert.Contains("журнал", line);
                }
            }
            Assert.Empty(svc.Journal.GetAll());
            Assert.Empty(svc.Opened);
        }
        finally { dir.Delete(recursive: true); }
    }
}
