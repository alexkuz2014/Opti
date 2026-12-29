using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class BrainSecurityResolutionTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    private static MonitoringResult Window => new(MonitoringDuration.Minutes5, End.AddMinutes(-5), End, TimeSpan.FromMinutes(5),
        TimeSpan.FromSeconds(5), 60, 60, 0, false, []);
    private static SecurityEvidenceReceipt Receipt(int? active = null, int? detection = null, int? failure = null,
        SecurityEvidenceCoverage eventCoverage = SecurityEvidenceCoverage.CompleteRetained) => new(End.AddSeconds(1),
        new(SecurityEvidenceCoverage.Complete, SecurityCenterAntivirusHealth.Good),
        new(SecurityEvidenceCoverage.Complete, true, true, active), new(eventCoverage, detection, 0, failure));

    [Fact]
    public void ActualProviderActiveFindingIsNotAnIdleLoadDiagnosis()
    {
        var card = BrainSecurityResolution.Project(Receipt(2, 6), Window, End.AddSeconds(2));
        Assert.NotNull(card); Assert.Contains("2", card.Observed); Assert.Contains("не вывод из загрузки", card.Observed);
        Assert.Contains("не запускал сканирование", card.Tradeoff);
    }
    [Fact]
    public void HistoricalRecordsDoNotEstablishCurrentInfectionOrRemediation()
    {
        var card = BrainSecurityResolution.Project(Receipt(0, 3), Window, End.AddSeconds(2));
        Assert.NotNull(card); Assert.Contains("3", card.Observed); Assert.Contains("не означает активное заражение", card.CheckResult);
        Assert.Contains(BrainSecurityResolution.DetailLines(Receipt(0, 3), Window, End.AddSeconds(2)), x => x.Contains("не равно успешному удалению"));
    }
    [Fact]
    public void EventLimitsAndUnknownNeverBecomeZeroOrCurrentThreat()
    {
        var partial = Receipt(null, 4, eventCoverage: SecurityEvidenceCoverage.Partial);
        Assert.Contains("неполное чтение", BrainSecurityResolution.Project(partial, Window, End.AddSeconds(2))!.Observed);
        Assert.Contains(BrainSecurityResolution.DetailLines(partial, Window, End.AddSeconds(2)), x => x.Contains("неизвестно"));
        Assert.Null(BrainSecurityResolution.Project(Receipt(null, null), Window, End.AddSeconds(2)));
        Assert.Null(BrainSecurityResolution.Project(Receipt(257, 129), Window, End.AddSeconds(2)));
    }
    [Fact]
    public void OnlyCurrentWindowReceiptCanBeDisplayed()
    {
        var receipt = Receipt(1);
        Assert.Null(BrainSecurityResolution.Project(receipt with { ReadThroughUtc = End.AddMinutes(-1) }, Window, End.AddSeconds(2)));
        Assert.Null(BrainSecurityResolution.Project(receipt, Window, End.AddMinutes(3)));
        Assert.Null(BrainSecurityResolution.Project(receipt, Window with { Cancelled = true }, End.AddSeconds(2)));
    }
    [Fact]
    public void MalformedCompleteEvidenceCannotRemainExhaustive()
    {
        var receipt = new SecurityEvidenceReceipt(End.AddSeconds(1),
            new(SecurityEvidenceCoverage.Complete, (SecurityCenterAntivirusHealth)99),
            new(SecurityEvidenceCoverage.Complete, true, null, 2),
            new(SecurityEvidenceCoverage.CompleteRetained, 3, -1, 0));
        var normalized = BrainSecurityResolution.Normalize(receipt);
        Assert.NotEqual(SecurityEvidenceCoverage.Complete, normalized.SecurityCenter.Coverage);
        Assert.Null(normalized.SecurityCenter.Health);
        Assert.NotEqual(SecurityEvidenceCoverage.Complete, normalized.Defender.Coverage);
        Assert.NotEqual(SecurityEvidenceCoverage.CompleteRetained, normalized.DefenderEvents24h.Coverage);
        Assert.Null(normalized.DefenderEvents24h.ActionRecords);
        Assert.DoesNotContain(BrainSecurityResolution.DetailLines(receipt, Window, End.AddSeconds(2)),
            line => line.Contains("обнаружения 3") && !line.Contains("неполное"));
    }

}
