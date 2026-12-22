using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class WindowsSupportEvidenceTests
{
    private static SystemProfile Profile(int build, string? edition, string? version = null, string? product = null) => new()
    {
        CollectedAt = TestProfiles.Now,
        Os = { Build = build, Edition = edition, DisplayVersion = version, ProductName = product,
            LastUpdateInstalled = TestProfiles.Now.Date.AddDays(-200) },
    };

    [Theory]
    [InlineData("Core", "Windows 10 Home")]
    [InlineData("CoreSingleLanguage", "Windows 10 Home Single Language")]
    [InlineData("Professional", "Windows 10 Pro")]
    [InlineData("professionalEducation", "Windows 10 Pro Education")]
    [InlineData("ProfessionalWorkstation", "Windows 10 Pro for Workstations")]
    public void Windows10FinalRelease_StandardDateCannotEstablishEsuEnrollment(string edition, string product)
    {
        var p = Profile(19045, edition, "22h2", product);
        foreach (var hotfix in new DateTime?[] { null, p.Os.LastUpdateInstalled, TestProfiles.Now.Date })
        {
            p.Os.LastUpdateInstalled = hotfix;
            var findings = TestProfiles.Findings(p);
            var f = Assert.Single(findings, f => f.Id == "OS_END_OF_SUPPORT");
            Assert.Equal(Severity.Advice, f.Severity);
            Assert.Contains("Windows 10 22H2", f.Title);
            Assert.Contains("14.10.2025", f.Explanation);
            Assert.Contains("Opti не проверяет", f.Explanation);
            Assert.Contains("статус ESU", Assert.Single(f.ManualSteps));
            Assert.Contains("19045", Assert.Single(f.Evidence));
            Assert.Contains(Sources.Windows10EndOfSupport, f.Links);
            Assert.Contains("https://www.microsoft.com/en-us/windows/extended-security-updates", f.Links);
            Assert.Contains(Sources.WindowsUpdate, f.Links);
            Assert.Empty(f.FixIds);
            Assert.DoesNotContain(findings, other => other.Id == "OS_UPDATES_STALE");
            var text = string.Join(" ", f.ManualSteps.Prepend(f.Title).Prepend(f.Explanation));
            foreach (var claim in new[] { "не получает", "исправлений больше не будет", "бесплатно", "установите", "перезагруз" })
                Assert.DoesNotContain(claim, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(0, "Core", null, null)]
    [InlineData(19045, null, "22H2", "Windows 10")]
    [InlineData(19045, "Unknown", null, null)]
    [InlineData(19045, "Professional", "21H2", "Windows 10 Pro")]
    [InlineData(19045, "Professional", "22H2", "Windows 11 Pro")]
    [InlineData(19044, "EnterpriseS", "21H2", "Windows 10 Enterprise LTSC")]
    [InlineData(19044, "Core", "21H2", "Windows 10 IoT Enterprise")]
    [InlineData(19045, "Education", null, null)]
    [InlineData(19045, "Professional", null, "Education")]
    [InlineData(19046, "Professional", null, null)]
    [InlineData(26100, "Professional", null, "Windows Server 2025")]
    [InlineData(26100, "Enterprise", null, "Windows 11 Enterprise")]
    [InlineData(26120, "Professional", "24H2", "Windows 11 Pro")]
    public void UncertainOrDifferentLifecycle_DoesNotSuppressIndependentHotfixAdvice(
        int build, string? edition, string? version, string? product)
    {
        var p = Profile(build, edition, version, product);
        var findings = TestProfiles.Findings(p);
        Assert.DoesNotContain(findings, f => f.Id == "OS_END_OF_SUPPORT");
        var hotfix = Assert.Single(findings, f => f.Id == "OS_UPDATES_STALE");
        Assert.Equal(Severity.Advice, hotfix.Severity);
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(19044, "21H2", 2023, 6, 13)]
    [InlineData(19045, "22H2", 2025, 10, 14)]
    [InlineData(22631, "23H2", 2025, 11, 11)]
    [InlineData(26100, "24H2", 2026, 10, 13)]
    public void StandardServiceDate_IsReleaseSpecificAndInclusive(int build, string version, int year, int month, int day)
    {
        var lastDay = new DateTimeOffset(year, month, day, 23, 59, 59, TestProfiles.Now.Offset);
        var p = Profile(build, "Professional", version);
        var detector = new OsEndOfSupportDetector();
        Assert.Empty(DetectorCatalog.RunAll(p, [detector], lastDay));
        var f = Assert.Single(DetectorCatalog.RunAll(p, [detector], lastDay.AddSeconds(1)));
        Assert.Contains($"{lastDay:dd.MM.yyyy}", f.Explanation);
        Assert.Contains(version, f.Title);
        Assert.Equal(build == 19045, f.Explanation.Contains("ESU"));
        Assert.Contains(build >= 22000 ? Sources.WindowsLifecycle : Sources.Windows10EndOfSupport, f.Links);
    }
}
