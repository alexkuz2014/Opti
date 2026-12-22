using System.Net;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class VolumeSummaryEvidenceTests
{
    [Theory]
    [InlineData(null, 0, "свободное место не определено")]
    [InlineData(0L, 0, "доступно 0 ГБ")]
    [InlineData(1L, 0.000000001, "доступно менее 0,1 ГБ")]
    [InlineData(1_000_000_000L, 1, "доступно 1 ГБ")]
    [InlineData(5_000_000_000L, 1, "свободное место не определено")]
    public void AnalysisAndReportsUseTheSameEvidence(long? bytes, double gb, string expected)
    {
        var fake = new ViewModelTests.FakeServices(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            "desktop-rtx", _ => 8);
        fake.Profile.Disks.Clear();
        fake.Profile.Disks.Add(new DiskInfo
        {
            IsSystem = true, DriveLetter = "C:", SizeGb = 100, FreeGb = gb,
            AvailableFreeBytes = bytes, Model = "disk-fixture",
        });
        var session = new TuneSession { Profile = fake.Profile };
        var main = new MainViewModel(fake) { Session = session };
        main.Analysis.Load(session, new());
        main.Navigate(main.Analysis);
        var ui = Assert.Single(main.Analysis.ProfileLines, x => x.StartsWith("Системный диск:"));
        Assert.Contains(expected, ui);
        Assert.Contains(expected, DiagnosticCard.Build(fake.Profile, [], "test"));
        Assert.Contains(expected, WebUtility.HtmlDecode(HtmlReport.Build(new ReportData { Session = session })));
        Assert.DoesNotContain("disk-fixture", HtmlReport.Build(new ReportData { Session = session, RedactPersonalData = true }));
    }
}
